// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using SteamKit2;

namespace BuildArchiver.Core;

public sealed class ArchiverOptions
{
    public uint AppId { get; init; } = 553850;
    /// <summary>Chunks downloaded at once.</summary>
    public int MaxDownloads { get; init; } = 16;
    /// <summary>Tries per chunk before the build stops.</summary>
    public int ChunkAttempts { get; init; } = 6;
    /// <summary>Stop when the store's drive has less free space than this.</summary>
    public double MinFreeGB { get; init; } = 20;
    /// <summary>Stop after this many builds (0: all).</summary>
    public int StopAfter { get; init; }
    /// <summary>Self-test: download only this many random missing chunks per build (0: all).</summary>
    public int SampleChunks { get; init; }
}

public sealed record ArchiveProgress(
    int BuildNumber, int BuildCount, PlannedBuild Build, string Stage,
    long ChunksDone, long ChunksTotal, long BytesDone, long BytesTotal, double BytesPerSecond);

/// <summary>
/// Archives builds straight from Steam's content servers: for each build it fetches the
/// manifests and only the chunks the store does not have yet. Nothing is laid out as game
/// files, so there is no working folder and nothing is written twice.
/// </summary>
public sealed class Archiver
{
    const double GB = 1024d * 1024 * 1024;

    readonly SteamSession steam;
    readonly ChunkStore store;
    readonly ArchiverOptions opt;
    readonly Dictionary<uint, byte[]> depotKeys = new();

    public event Action<string>? Log;
    public event Action<ArchiveProgress>? Progress;

    public Archiver(SteamSession steam, ChunkStore store, ArchiverOptions opt)
    {
        this.steam = steam;
        this.store = store;
        this.opt = opt;
    }

    void Say(string msg)
    {
        store.Log(msg);
        Log?.Invoke(msg);
    }

    /// <summary>Archives one build regardless of the store's state (for the self-test).</summary>
    public Task ArchiveOneAsync(PlannedBuild build, CancellationToken ct) => ArchiveBuildAsync(build, 1, 1, ct);

    /// <summary>Archives every build of the plan the store does not have yet. Returns false if it stopped early.</summary>
    public async Task<bool> RunAsync(IReadOnlyList<PlannedBuild> plan, CancellationToken ct)
    {
        store.SavePlan(plan);
        var todo = plan.Where(b => !store.IsDone(b)).ToList();
        Say($"{plan.Count} builds in the plan, {plan.Count - todo.Count} done, {todo.Count} to go. Store holds {store.ChunkCount:N0} chunks.");
        int count = 0;
        foreach (var build in todo)
        {
            if (opt.StopAfter > 0 && count >= opt.StopAfter)
            {
                Say($"Stopping after {count} builds as asked.");
                return false;
            }
            var free = FreeGB(store.Root);
            if (free < opt.MinFreeGB)
            {
                Say($"STOP: only {free:F0} GB free on the store drive (limit {opt.MinFreeGB:F0}).");
                return false;
            }
            Say($"=== {build.Date}  {build.Branch}  {build.Title}");
            await ArchiveBuildAsync(build, count + 1, todo.Count, ct);
            count++;
        }
        Say("ALL DONE: every build in the plan is archived.");
        return true;
    }

    async Task<byte[]> DepotKeyAsync(uint depot)
    {
        if (depotKeys.TryGetValue(depot, out var key))
            return key;
        var cb = await steam.Apps.GetDepotDecryptionKey(depot, opt.AppId);
        if (cb.Result != EResult.OK)
            throw new SteamException($"Steam gave no key for depot {depot} ({cb.Result}). Does this account own the game?");
        return depotKeys[depot] = cb.DepotKey;
    }

    async Task<DepotManifest> ManifestAsync(PlannedBuild build, DepotManifestId pair, CdnPool cdn, SteamKit2.CDN.Client client, CancellationToken ct)
    {
        var path = store.ManifestPath(pair.Depot, pair.Manifest);
        if (File.Exists(path))
        {
            var saved = DepotManifest.LoadFromFile(path);
            if (saved != null && !saved.FilenamesEncrypted)
                return saved;
        }
        var key = await DepotKeyAsync(pair.DepotId);
        Exception? last = null;
        for (int attempt = 1; attempt <= opt.ChunkAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var server = cdn.Pick();
            try
            {
                await steam.EnsureLoggedOnAsync(ct);
                // Request codes are short-lived: get a fresh one for every try.
                var code = await steam.Content.GetManifestRequestCode(pair.DepotId, opt.AppId, pair.ManifestId, build.SteamBranch, null);
                if (code == 0)
                    throw new SteamException($"Steam refused manifest {pair.Manifest} of depot {pair.Depot} (no request code). Old manifests can be blocked by the developer.");
                var manifest = await client.DownloadManifestAsync(pair.DepotId, pair.ManifestId, code, server, key, null, null);
                if (manifest.FilenamesEncrypted)
                    manifest.DecryptFilenames(key);
                var tmp = path + ".tmp";
                manifest.SaveToFile(tmp);
                File.Move(tmp, path, overwrite: true);
                return manifest;
            }
            catch (Exception e) when (e is not OperationCanceledException && e is not SteamException)
            {
                last = e;
                cdn.Failed(server);
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 2 << attempt)), ct);
            }
        }
        throw new SteamException($"Could not download manifest {pair.Manifest} of depot {pair.Depot}: {last?.Message}");
    }

    async Task ArchiveBuildAsync(PlannedBuild build, int number, int total, CancellationToken ct)
    {
        await steam.EnsureLoggedOnAsync(ct);
        var cdn = new CdnPool(await steam.Content.GetServersForSteamPipe(steam.CellId, 20), opt.AppId);
        using var client = new SteamKit2.CDN.Client(steam.Client);
        Progress?.Invoke(new ArchiveProgress(number, total, build, "manifests", 0, 0, 0, 0, 0));

        var files = new List<IndexFile>();
        var missing = new Dictionary<string, (uint Depot, DepotManifest.ChunkData Chunk)>(StringComparer.Ordinal);
        foreach (var pair in build.Pairs)
        {
            var manifest = await ManifestAsync(build, pair, cdn, client, ct);
            files.AddRange(ManifestIndex.Files(manifest));
            foreach (var f in manifest.Files!.Where(f => ManifestIndex.IsArchived(f)))
                foreach (var c in f.Chunks)
                {
                    var sha = ManifestIndex.Hex(c.ChunkID);
                    if (!store.Has(sha))
                        missing.TryAdd(sha, (pair.DepotId, c));
                }
        }

        if (opt.SampleChunks > 0 && missing.Count > opt.SampleChunks)
        {
            var rng = new Random();
            missing = missing.OrderBy(_ => rng.Next()).Take(opt.SampleChunks).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        }
        long bytesTotal = missing.Values.Sum(m => (long)m.Chunk.UncompressedLength);
        long bytesDone = 0, chunksDone = 0;
        var watch = Stopwatch.StartNew();
        var keys = new Dictionary<uint, byte[]>();
        foreach (var depot in missing.Values.Select(m => m.Depot).Distinct())
            keys[depot] = await DepotKeyAsync(depot);

        using var reporter = new Timer(_ => Progress?.Invoke(new ArchiveProgress(number, total, build, "chunks",
            Interlocked.Read(ref chunksDone), missing.Count, Interlocked.Read(ref bytesDone), bytesTotal,
            Interlocked.Read(ref bytesDone) / Math.Max(1, watch.Elapsed.TotalSeconds))), null, 0, 1000);

        await Parallel.ForEachAsync(missing, new ParallelOptions { MaxDegreeOfParallelism = opt.MaxDownloads, CancellationToken = ct }, async (item, token) =>
        {
            var (sha, (depot, chunk)) = (item.Key, item.Value);
            int n = await DownloadChunkAsync(cdn, client, depot, chunk, sha, keys[depot], token);
            Interlocked.Add(ref bytesDone, n);
            Interlocked.Increment(ref chunksDone);
        });

        store.FinishBuild(build, files);
        Progress?.Invoke(new ArchiveProgress(number, total, build, "done", chunksDone, missing.Count, bytesDone, bytesTotal,
            bytesDone / Math.Max(1, watch.Elapsed.TotalSeconds)));
        Say($"done: {files.Count:N0} files, {chunksDone:N0} new chunks, {bytesDone / GB:F2} GB new, " +
            $"store now {store.StoredBytes / GB:F1} GB on disk ({store.RawBytes / GB:F1} GB of data). " +
            $"Free: store {FreeGB(store.Root):F0} GB. {watch.Elapsed:hh\\:mm\\:ss}, {bytesDone / Math.Max(1, watch.Elapsed.TotalSeconds) / (1 << 20):F1} MB/s.");
    }

    /// <summary>
    /// Opens a lean download: fetches the manifests of the given builds (or reads them from the
    /// store), writes each build's index without marking it archived, and returns a session that
    /// downloads single chunks of those builds on request.
    /// </summary>
    public async Task<LeanSession> OpenLeanAsync(IReadOnlyList<PlannedBuild> builds, CancellationToken ct)
    {
        await steam.EnsureLoggedOnAsync(ct);
        var cdn = new CdnPool(await steam.Content.GetServersForSteamPipe(steam.CellId, 20), opt.AppId);
        var client = new SteamKit2.CDN.Client(steam.Client);
        var chunks = new Dictionary<string, (uint Depot, DepotManifest.ChunkData Chunk)>(StringComparer.Ordinal);
        try
        {
            foreach (var build in builds)
            {
                var files = new List<IndexFile>();
                foreach (var pair in build.Pairs)
                {
                    var manifest = await ManifestAsync(build, pair, cdn, client, ct);
                    files.AddRange(ManifestIndex.Files(manifest));
                    foreach (var f in manifest.Files!.Where(f => ManifestIndex.IsArchived(f)))
                        foreach (var c in f.Chunks)
                            chunks.TryAdd(ManifestIndex.Hex(c.ChunkID), (pair.DepotId, c));
                }
                if (store.IsDone(build))
                    Say($"{build.Date} {build.Branch} is already fully archived in this store.");
                else
                {
                    store.WriteLeanIndex(build, files);
                    Say($"{build.Date} {build.Branch}: file list written ({files.Count:N0} files); chunks come on request.");
                }
            }
            var keys = new Dictionary<uint, byte[]>();
            foreach (var depot in chunks.Values.Select(c => c.Depot).Distinct())
                keys[depot] = await DepotKeyAsync(depot);
            return new LeanSession(this, cdn, client, chunks, keys);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>Downloads single chunks of the builds a lean download opened.</summary>
    public sealed class LeanSession : ILeanChunkSource
    {
        readonly Archiver a;
        readonly CdnPool cdn;
        readonly SteamKit2.CDN.Client client;
        readonly Dictionary<string, (uint Depot, DepotManifest.ChunkData Chunk)> chunks;
        readonly Dictionary<uint, byte[]> keys;

        long chunksDownloaded, bytesDownloaded;
        public long ChunksDownloaded => Interlocked.Read(ref chunksDownloaded);
        public long BytesDownloaded => Interlocked.Read(ref bytesDownloaded);

        internal LeanSession(Archiver a, CdnPool cdn, SteamKit2.CDN.Client client,
            Dictionary<string, (uint, DepotManifest.ChunkData)> chunks, Dictionary<uint, byte[]> keys)
        {
            this.a = a;
            this.cdn = cdn;
            this.client = client;
            this.chunks = chunks;
            this.keys = keys;
        }

        /// <summary>Downloads the listed chunks the store does not have yet (in parallel).</summary>
        public async Task FetchAsync(IReadOnlyCollection<string> shas, CancellationToken ct)
        {
            var todo = new List<(string Sha, uint Depot, DepotManifest.ChunkData Chunk)>();
            foreach (var sha in shas)
            {
                if (a.store.Has(sha))
                    continue;
                if (!chunks.TryGetValue(sha, out var c))
                    throw new InvalidDataException($"chunk {sha} is not in the manifests of the builds being downloaded");
                todo.Add((sha, c.Depot, c.Chunk));
            }
            await Parallel.ForEachAsync(todo, new ParallelOptions { MaxDegreeOfParallelism = a.opt.MaxDownloads, CancellationToken = ct }, async (item, token) =>
            {
                var n = await a.DownloadChunkAsync(cdn, client, item.Depot, item.Chunk, item.Sha, keys[item.Depot], token);
                Interlocked.Add(ref bytesDownloaded, n);
                Interlocked.Increment(ref chunksDownloaded);
            });
        }

        public void Dispose() => client.Dispose();
    }

    /// <summary>Downloads one chunk (with retries), checks it and stores it. Returns its size.</summary>
    async Task<int> DownloadChunkAsync(CdnPool cdn, SteamKit2.CDN.Client client, uint depot, DepotManifest.ChunkData chunk, string sha, byte[] key, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent((int)chunk.UncompressedLength);
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                var server = cdn.Pick();
                try
                {
                    int n = await client.DownloadDepotChunkAsync(depot, chunk, server, buffer, key, null, null);
                    CheckAndStore(sha, buffer, n, chunk.UncompressedLength);
                    return n;
                }
                catch (Exception e) when (e is not OperationCanceledException && attempt < opt.ChunkAttempts)
                {
                    cdn.Failed(server);
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 1 << attempt)), token);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Stores a downloaded chunk after checking it against its name (the SHA-1 of its contents).</summary>
    void CheckAndStore(string sha, byte[] buffer, int n, uint expectedLength)
    {
        var data = buffer.AsSpan(0, n);
        if (n != expectedLength || ManifestIndex.Hex(SHA1.HashData(data)) != sha)
            throw new InvalidDataException($"chunk {sha} does not match its SHA-1");
        store.Put(sha, data);
    }

    static double FreeGB(string path) => new DriveInfo(Path.GetFullPath(path)).AvailableFreeSpace / GB;
}

// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using SteamKit2.Authentication;

namespace BuildArchiver.Core;

/// <summary>Where a lean download gets its chunks: Steam, or (for tests) another store.</summary>
public interface ILeanChunkSource : IDisposable
{
    Task FetchAsync(IReadOnlyCollection<string> shas, CancellationToken ct);
    long ChunksDownloaded { get; }
    long BytesDownloaded { get; }
}

/// <summary>
/// Test stand-in for Steam: takes build indexes and chunks from a full store (a game version
/// archive), checking every chunk's SHA-1. Lets the whole lean download run without signing in.
/// </summary>
public sealed class StoreChunkSource : ILeanChunkSource
{
    readonly ChunkStore from, to;
    long chunks, bytes;

    public StoreChunkSource(ChunkStore from, ChunkStore to, IEnumerable<PlannedBuild> builds)
    {
        this.from = from;
        this.to = to;
        foreach (var b in builds)
        {
            if (to.IsDone(b))
                continue;
            var src = from.IndexPath(b);
            if (!File.Exists(src))
                throw new ArgumentException($"{src} does not exist: the source store has not archived {b.Date} {b.Branch}");
            File.Copy(src, to.IndexPath(b), overwrite: true);
            if (!to.Lean.Contains(b.Key))
                to.Lean.Add(b.Key);
        }
        to.SaveState();
    }

    public long ChunksDownloaded => Interlocked.Read(ref chunks);
    public long BytesDownloaded => Interlocked.Read(ref bytes);

    public Task FetchAsync(IReadOnlyCollection<string> shas, CancellationToken ct) =>
        Parallel.ForEachAsync(shas.Where(s => !to.Has(s)), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, (sha, _) =>
        {
            byte[] data = Array.Empty<byte>();
            for (int attempt = 1; attempt <= 4; attempt++)
            {
                try
                {
                    data = from.Get(sha);
                    if (Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(data)).ToLowerInvariant() == sha)
                        break;
                }
                catch (Exception e) when (e is IOException or InvalidDataException && attempt < 4)
                {
                }
                if (attempt == 4)
                    throw new InvalidDataException($"chunk {sha} in the source store is damaged or missing");
                Thread.Sleep(250 << attempt);
            }
            to.Put(sha, data);
            Interlocked.Increment(ref chunks);
            Interlocked.Add(ref bytes, data.Length);
            return ValueTask.CompletedTask;
        });

    public void Dispose() { }
}

/// <summary>What a lean download takes. Defaults: the build's cut content, with dependencies.</summary>
public sealed class LeanSettings
{
    /// <summary>The build to take files from, as the build list shows it ("2024-02-08", "2025-12-02 prod_slim").
    /// "all": the cut content of every build of the list, one after another (see <see cref="LeanJob.IsAll"/>).</summary>
    public string Build { get; set; } = "";
    /// <summary>Take the build's cut content: every file the <see cref="Against"/> build does not have.</summary>
    public bool Cut { get; set; } = true;
    /// <summary>The build that defines cut content (empty: the newest build of the plan).</summary>
    public string Against { get; set; } = "";
    /// <summary>A list of files (one per line: type:hash, a name hash, or a cut-content list); with Cut, only those that are cut.</summary>
    public string? ListFile { get; set; }
    /// <summary>How far to follow references: none, direct or full.</summary>
    public string Deps { get; set; } = "full";
    /// <summary>patch-exporter(.exe); empty: next to BuildArchiver, then on PATH.</summary>
    public string? PatchExporter { get; set; }
    /// <summary>When set, also write the files as a patch archive into this folder ("Download as patch").</summary>
    public string? PatchOut { get; set; }
    /// <summary>Patch number N in 9ba626afa44a3aa3.patch_N.</summary>
    public int PatchNumber { get; set; }
    /// <summary>Write a plain archive (opens in Filediver as a data folder) instead of a .patch_N.</summary>
    public bool Loose { get; set; }
    /// <summary>Test only: take chunks from this full store instead of Steam (no sign-in).</summary>
    public string? FromStore { get; set; }
}

/// <summary>
/// A lean download: only the Steam chunks that hold some files of one build (by default its cut
/// content) and what those files reference, instead of the whole build.
/// <para>
/// BuildArchiver knows Steam (manifests, chunks); Norftech HD2 Patch Exporter knows the game's
/// archive format. BuildArchiver writes the build's index from its manifests, then starts
/// "patch-exporter lean ... -fetch stdio". The exporter reads the archives' tables of contents and
/// the files' references through the store; whenever it needs chunks the store lacks, it prints
/// {"need":[sha,...]} and waits; BuildArchiver downloads them and answers {"ok":true}.
/// </para>
/// </summary>
public sealed class LeanJob
{
    readonly JobSettings s;
    readonly LeanSettings l;
    public event Action<string>? Log;
    public event Action<long, long>? Progress; // chunks, bytes downloaded so far

    public LeanJob(JobSettings settings, LeanSettings lean)
    {
        s = settings;
        l = lean;
    }

    void Say(string msg) => Log?.Invoke(msg);

    /// <summary>The build label patch-exporter uses for a planned build.</summary>
    public static string Label(PlannedBuild b) => b.Branch == BuildList.MainBranch ? b.Date : $"{b.Date} {b.Branch}";

    /// <summary>Whether a build box means every build: "all" (blank is an error, so an empty box never starts every build).</summary>
    public static bool IsAll(string? build) => build != null && build.Trim().Equals("all", StringComparison.OrdinalIgnoreCase);

    /// <summary>Finds one build of the plan by its label or the start of it ("2024-02-08", "2025-12").</summary>
    public static PlannedBuild Find(IReadOnlyList<PlannedBuild> plan, string want)
    {
        static string Norm(string x) => x.Trim().ToLowerInvariant().Replace('_', ' ');
        var exact = plan.Where(b => Norm(Label(b)) == Norm(want) || Norm(b.Date) == Norm(want)).ToList();
        if (exact.Count == 1)
            return exact[0];
        var hits = plan.Where(b => Norm(Label(b)).StartsWith(Norm(want), StringComparison.Ordinal)).ToList();
        if (hits.Count == 1)
            return hits[0];
        throw new ArgumentException(hits.Count == 0
            ? $"no build in the list matches \"{want}\" (see \"builds\")"
            : $"{hits.Count} builds match \"{want}\": {string.Join(", ", hits.Take(5).Select(Label))}");
    }

    /// <summary>Finds patch-exporter: the given path, else next to this program, else on PATH.</summary>
    public static string FindPatchExporter(string? given)
    {
        if (!string.IsNullOrWhiteSpace(given))
        {
            if (File.Exists(given))
                return Path.GetFullPath(given);
            throw new ArgumentException($"patch-exporter not found at {given}");
        }
        var names = OperatingSystem.IsWindows() ? new[] { "patch-exporter.exe" } : new[] { "patch-exporter" };
        foreach (var dir in new[] { AppContext.BaseDirectory }.Concat(
                     (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)))
            foreach (var n in names)
            {
                var p = Path.Combine(dir, n);
                if (File.Exists(p))
                    return p;
            }
        throw new ArgumentException("patch-exporter.exe (Norftech HD2 Patch Exporter) was not found next to BuildArchiver or on PATH. " +
                                    "Put it in the same folder, or give its path.");
    }

    public async Task<bool> RunAsync(Func<string> getPassword, IAuthenticator authenticator, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(s.Store))
            throw new ArgumentException("No store folder given.");
        if (string.IsNullOrWhiteSpace(l.Build))
            throw new ArgumentException("No build given: type a build (as Show builds lists it), or all for every build.");
        bool all = IsAll(l.Build);
        if (all && !l.Cut)
            throw new ArgumentException("All builds takes each build's cut content: tick \"Cut content only\" or name one build.");
        if (all && !string.IsNullOrWhiteSpace(l.PatchOut))
            throw new ArgumentException("All builds downloads only; to write a patch, name one build (or use Filediver's cut content downloads).");
        if (!l.Cut && string.IsNullOrWhiteSpace(l.ListFile))
            throw new ArgumentException("Nothing to download: choose cut content and/or give a list of files.");
        if (l.ListFile != null && !File.Exists(l.ListFile))
            throw new ArgumentException($"list file not found: {l.ListFile}");
        var exporter = FindPatchExporter(l.PatchExporter);

        var job = new ArchiveJob(s);
        job.Log += Say;
        var plan = job.Plan(job.LoadList());
        if (plan.Count == 0)
            throw new ArgumentException("The build list is empty. Import a TimediversV2 manifests file first.");
        PlannedBuild? against = null;
        if (l.Cut)
            against = string.IsNullOrWhiteSpace(l.Against) ? plan[^1] : Find(plan, l.Against);
        List<PlannedBuild> targets;
        if (all)
        {
            // only builds older than the one cut content is measured against
            int ai = plan.FindIndex(b => b.Key == against!.Key);
            targets = plan.Take(Math.Max(ai, 0)).ToList();
        }
        else
        {
            var one = Find(plan, l.Build);
            if (against != null && against.Key == one.Key)
                throw new ArgumentException($"{Label(one)} is the build cut content is measured against; pick an older build.");
            targets = new List<PlannedBuild> { one };
        }
        if (targets.Count == 0)
            throw new ArgumentException("The list has no build older than the one cut content is measured against.");
        var builds = new List<PlannedBuild>(targets);
        if (against != null)
            builds.Add(against);

        var store = ChunkStore.Open(s.Store);
        Say($"Lean download of {(all ? $"all {targets.Count} builds" : Label(targets[0]))}" + (against != null ? $": cut content (files {Label(against)} does not have)" : "") +
            (l.ListFile != null ? $", files listed in {Path.GetFileName(l.ListFile)}" : "") + $", dependencies: {l.Deps}.");
        if (LeanSizes.LoadShipped()?.Estimate(Label(targets[0]), all, l.Cut, l.ListFile != null) is { } estimate)
            Say("Size table: " + estimate);
        SteamSession? steam = null;
        ILeanChunkSource lean;
        if (!string.IsNullOrWhiteSpace(l.FromStore))
        {
            if (Path.GetFullPath(l.FromStore) == Path.GetFullPath(s.Store))
                throw new ArgumentException("the test source store must not be the store itself");
            Say($"TEST: chunks come from {l.FromStore}, not from Steam.");
            lean = new StoreChunkSource(ChunkStore.OpenForReading(l.FromStore), store, builds);
        }
        else
        {
            steam = new SteamSession(new CredentialStore(), Say, s.RememberSignIn);
            await steam.LogOnAsync(s.User, getPassword, authenticator, ct);
            var archiver = new Archiver(steam, store, new ArchiverOptions { AppId = s.AppId, MaxDownloads = s.MaxDownloads, MinFreeGB = 1 });
            archiver.Log += Say;
            lean = await archiver.OpenLeanAsync(builds, ct);
        }
        try
        {
            if (!all)
                return await RunWithAsync(store, exporter, targets[0], against, null, lean, ct);
            return await RunAllAsync(store, exporter, targets, against!, lean, ct);
        }
        finally
        {
            lean.Dispose();
            if (steam != null)
                await steam.DisposeAsync();
        }
    }

    static string Stem(PlannedBuild b) => Label(b).Replace(' ', '_').Replace(':', '-');

    /// <summary>
    /// Every build's cut content, oldest first, in one sign-in. The first run reads the newest
    /// build's tables of contents and keeps its file list in the store (lean\files-of-BUILD.ids.gz);
    /// the others take it from there, so those are read once (and not again on a later run).
    /// A build that fails is reported and the rest go on.
    /// </summary>
    async Task<bool> RunAllAsync(ChunkStore store, string exporter, List<PlannedBuild> targets, PlannedBuild against, ILeanChunkSource lean, CancellationToken ct)
    {
        var outDir = Path.Combine(s.Store, "lean");
        Directory.CreateDirectory(outDir);
        var ids = Path.Combine(outDir, $"files-of-{Stem(against)}.ids.gz");
        var watch = Stopwatch.StartNew();
        var failed = new List<string>();
        for (int i = 0; i < targets.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var b = targets[i];
            Say($"Build {i + 1} of {targets.Count}: {Label(b)}");
            var extra = File.Exists(ids)
                ? new List<string> { "-against-ids", ids, "-empty-ok" }
                : new List<string> { "-against-ids-out", ids, "-empty-ok" };
            bool writesIds = !File.Exists(ids);
            bool ok;
            try
            {
                ok = await RunWithAsync(store, exporter, b, against, extra, lean, ct);
            }
            catch (OperationCanceledException)
            {
                if (writesIds)
                    File.Delete(ids); // may be half written
                throw;
            }
            catch (Exception e)
            {
                Say($"{Label(b)} failed: {e.Message}");
                ok = false;
            }
            if (!ok)
            {
                failed.Add(Label(b));
                if (writesIds && File.Exists(ids))
                    File.Delete(ids); // may be half written: the next build writes it again
            }
        }
        Say($"All builds done in {watch.Elapsed:hh\\:mm\\:ss}: downloaded {lean.ChunksDownloaded:N0} chunks, {lean.BytesDownloaded / 1048576.0:F1} MiB; " +
            $"{targets.Count - failed.Count} of {targets.Count} builds." + (failed.Count > 0 ? $" Failed: {string.Join(", ", failed)} (run again to retry them)." : ""));
        return failed.Count == 0;
    }

    async Task<bool> RunWithAsync(ChunkStore store, string exporter, PlannedBuild build, PlannedBuild? against, List<string>? extraArgs, ILeanChunkSource lean, CancellationToken ct)
    {
        var outDir = Path.Combine(s.Store, "lean");
        Directory.CreateDirectory(outDir);
        var stem = Stem(build);
        var listOut = Path.Combine(outDir, stem + "-files.txt");
        var args = new List<string> { "lean", "-source", s.Store, "-build", Label(build), "-deps", l.Deps, "-fetch", "stdio", "-list-out", listOut };
        if (against != null)
            args.AddRange(new[] { "-cut", "-against", Label(against) });
        if (extraArgs != null)
            args.AddRange(extraArgs);
        if (l.ListFile != null)
            args.AddRange(new[] { "-list", Path.GetFullPath(l.ListFile) });

        var watch = Stopwatch.StartNew();
        long chunks0 = lean.ChunksDownloaded, bytes0 = lean.BytesDownloaded;
        var result = await RunExporterAsync(exporter, args, lean, ct);
        if (result == null)
            return false;
        Say($"Lean download done in {watch.Elapsed:hh\\:mm\\:ss}: downloaded {lean.ChunksDownloaded - chunks0:N0} chunks, " +
            $"{(lean.BytesDownloaded - bytes0) / 1048576.0:F1} MiB (the whole build is {result["build_bytes"]?.GetValue<long>() / 1073741824.0:F1} GiB).");
        Say($"{result["files"]} files ({result["asked_files"]} asked for, the rest referenced), " +
            $"{result["file_bytes"]?.GetValue<long>() / 1048576.0:F1} MiB of game files. List: {listOut}");
        if (result["missing"] is JsonArray missing && missing.Count > 0)
            Say($"{missing.Count} listed files are not in {Label(build)}.");
        if (result["notes"] is JsonArray notes && notes.Count > 0)
            Say($"{notes.Count} references could not be followed (files the build does not have).");

        if (!string.IsNullOrWhiteSpace(l.PatchOut))
        {
            var exportArgs = new List<string> { "export", "-source", s.Store, "-build", Label(build), "-list", listOut, "-deps", "none", "-out", l.PatchOut, "-q" };
            if (l.Loose)
                exportArgs.Add("-loose");
            else
                exportArgs.AddRange(new[] { "-patch", l.PatchNumber.ToString() });
            Say($"Writing the files as a {(l.Loose ? "plain archive" : $"patch_{l.PatchNumber}")} into {l.PatchOut} ...");
            if (await RunPlainAsync(exporter, exportArgs, ct) != 0)
            {
                Say("FAILED: the patch could not be written (see the messages above).");
                return false;
            }
        }
        return true;
    }

    /// <summary>Runs patch-exporter lean, answering its chunk requests. Returns its result, or null if it failed.</summary>
    async Task<JsonObject?> RunExporterAsync(string exe, List<string> args, ILeanChunkSource lean, CancellationToken ct)
    {
        using var p = Start(exe, args, redirectInput: true);
        var errTask = PumpErrorsAsync(p);
        JsonObject? result = null;
        try
        {
            while (await p.StandardOutput.ReadLineAsync(ct) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                JsonObject msg;
                try
                {
                    msg = JsonNode.Parse(line) as JsonObject ?? throw new FormatException();
                }
                catch (Exception e) when (e is JsonException or FormatException)
                {
                    Say(line);
                    continue;
                }
                if (msg["need"] is JsonArray need)
                {
                    var shas = need.Select(n => n!.GetValue<string>()).ToList();
                    var why = msg["why"]?.GetValue<string>() ?? "";
                    Say($"  {shas.Count} chunk{(shas.Count == 1 ? "" : "s")}: {why}");
                    string answer;
                    try
                    {
                        await lean.FetchAsync(shas, ct);
                        Progress?.Invoke(lean.ChunksDownloaded, lean.BytesDownloaded);
                        answer = """{"ok":true}""";
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        answer = new JsonObject { ["ok"] = false, ["error"] = SteamSession.Explain(e) }.ToJsonString();
                    }
                    await p.StandardInput.WriteLineAsync(answer.AsMemory(), ct);
                    await p.StandardInput.FlushAsync(ct);
                }
                else if (msg["result"] is JsonObject r)
                    result = r;
            }
            await p.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch (InvalidOperationException) { }
            throw;
        }
        await errTask;
        if (p.ExitCode != 0 || result == null)
        {
            Say($"FAILED: patch-exporter stopped (exit code {p.ExitCode}).");
            return null;
        }
        return result;
    }

    async Task<int> RunPlainAsync(string exe, List<string> args, CancellationToken ct)
    {
        using var p = Start(exe, args, redirectInput: false);
        var errTask = PumpErrorsAsync(p);
        while (await p.StandardOutput.ReadLineAsync(ct) is { } line)
            if (!string.IsNullOrWhiteSpace(line))
                Say("  " + line);
        await p.WaitForExitAsync(ct);
        await errTask;
        return p.ExitCode;
    }

    static Process Start(string exe, List<string> args, bool redirectInput)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = redirectInput,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        return Process.Start(psi) ?? throw new InvalidOperationException($"could not start {exe}");
    }

    async Task PumpErrorsAsync(Process p)
    {
        while (await p.StandardError.ReadLineAsync() is { } line)
            if (!string.IsNullOrWhiteSpace(line))
                Say("  " + line.Trim());
    }
}

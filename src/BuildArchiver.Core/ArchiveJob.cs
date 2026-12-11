// SPDX-License-Identifier: GPL-3.0-or-later
using SteamKit2.Authentication;

namespace BuildArchiver.Core;

/// <summary>Settings shared by the command line and the GUI. Defaults are for Helldivers 2.</summary>
public sealed class JobSettings
{
    public string Store { get; set; } = "";
    /// <summary>A TimediversV2 manifests file (manifests/&lt;appid&gt;.json) to merge into the store's list.</summary>
    public string? Import { get; set; }
    public string User { get; set; } = "";
    public uint AppId { get; set; } = 553850;
    public List<string> Depots { get; set; } = new() { "553853", "553854" };
    /// <summary>Branch whose build replaces the main one on the same date (null: main only).</summary>
    public string? SlimBranch { get; set; } = "prod_slim";
    /// <summary>Steam branches checked for new builds ("public" is the main branch).</summary>
    public List<string> CheckBranches { get; set; } = new() { "public", "prod_slim" };
    /// <summary>Pre-launch builds Steam refuses to hand out.</summary>
    public HashSet<string> SkipDates { get; set; } = new() { "2024-02-06", "2024-02-07" };
    public bool CheckForNewBuilds { get; set; } = true;
    public bool FetchTitles { get; set; } = true;
    public int MaxDownloads { get; set; } = 16;
    public int StopAfter { get; set; }
    public double MinFreeGB { get; set; } = 20;
    /// <summary>Keep the Steam sign-in (a token, never the password) for the next run.</summary>
    public bool RememberSignIn { get; set; } = true;
}

/// <summary>One run: update the build list, then (optionally) archive what is missing.</summary>
public sealed class ArchiveJob
{
    public const string ListFileName = "builds.json";

    readonly JobSettings s;
    public event Action<string>? Log;
    public event Action<ArchiveProgress>? Progress;

    public ArchiveJob(JobSettings settings) => s = settings;

    void Say(string msg) => Log?.Invoke(msg);

    public string ListPath => Path.Combine(s.Store, ListFileName);

    /// <summary>The store's own build list, with the import file merged in (and saved).</summary>
    public BuildList LoadList()
    {
        Directory.CreateDirectory(s.Store);
        var list = File.Exists(ListPath) ? BuildList.Load(ListPath) : new BuildList();
        if (!string.IsNullOrEmpty(s.Import))
        {
            var imported = BuildList.Load(s.Import);
            int n = 0;
            foreach (var branch in imported.Branches)
                foreach (var (date, entry) in imported.Builds(branch))
                {
                    list.Set(branch, date, new SortedDictionary<string, string>(entry, StringComparer.Ordinal));
                    n++;
                }
            list.Save(ListPath);
            Say($"Imported {n} builds from {Path.GetFileName(s.Import)}.");
        }
        return list;
    }

    public List<PlannedBuild> Plan(BuildList list)
    {
        var plan = list.Plan(s.Depots, s.SkipDates, s.SlimBranch, out var rejected);
        foreach (var r in rejected)
            Say($"Left out build {r}: its date, branch or a depot/manifest id is not well formed.");
        return plan;
    }

    /// <summary>
    /// Self-test against an existing store: downloads the newest archived build's manifests and
    /// <paramref name="sample"/> random chunks from Steam into a temporary folder and checks they are
    /// identical to what the store holds. Changes nothing in the store.
    /// </summary>
    public async Task<bool> SelfTestAsync(int sample, Func<string> getPassword, IAuthenticator authenticator, CancellationToken ct)
    {
        var store = ChunkStore.Open(s.Store);
        var build = Plan(LoadList()).LastOrDefault(store.IsDone)
            ?? throw new ArgumentException("The store has no archived build to compare with.");
        var temp = Path.Combine(Path.GetTempPath(), "BuildArchiver-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            await using var steam = new SteamSession(new CredentialStore(), Say, s.RememberSignIn);
            await steam.LogOnAsync(s.User, getPassword, authenticator, ct);
            var test = ChunkStore.Open(temp);
            var archiver = new Archiver(steam, test, new ArchiverOptions { AppId = s.AppId, MaxDownloads = s.MaxDownloads, SampleChunks = sample, MinFreeGB = 1 });
            archiver.Log += Say;
            archiver.Progress += p => Progress?.Invoke(p);
            Say($"Self-test with build {build.Date} {build.Branch}: manifests and {sample} random chunks from Steam.");
            await archiver.ArchiveOneAsync(build, ct);

            bool ok = true;
            var want = Path.Combine(store.IndexDir, build.IndexFileName);
            var got = Path.Combine(test.IndexDir, build.IndexFileName);
            if (IndexCompare.SameFiles(want, got, out var why))
                Say("Manifests: the build's file list is identical to the archived one.");
            else
            {
                ok = false;
                Say($"FAIL manifests: {why}");
            }
            var reopened = ChunkStore.Open(temp);
            int same = 0;
            foreach (var dir in Directory.EnumerateDirectories(reopened.ChunksDir))
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    var sha = Path.GetFileName(file).Split('.')[0];
                    if (store.Has(sha) && store.Get(sha).AsSpan().SequenceEqual(reopened.Get(sha)))
                        same++;
                    else
                    {
                        ok = false;
                        Say($"FAIL chunk {sha}: differs from the archive or is not in it.");
                    }
                }
            Say($"Chunks: {same} downloaded, {same} identical to the archive.");
            Say(ok ? "SELF-TEST PASSED." : "SELF-TEST FAILED.");
            return ok;
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (IOException) { }
        }
    }

    /// <summary>Signs in, checks for new builds and, if <paramref name="archive"/>, archives every missing build.</summary>
    public async Task<bool> RunAsync(bool archive, Func<string> getPassword, IAuthenticator authenticator, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(s.Store))
            throw new ArgumentException("No store folder given.");
        if (string.IsNullOrWhiteSpace(s.User))
            throw new ArgumentException("No Steam account name given.");
        var list = LoadList();
        await using var steam = new SteamSession(new CredentialStore(), Say, s.RememberSignIn);
        await steam.LogOnAsync(s.User, getPassword, authenticator, ct);

        if (s.CheckForNewBuilds)
        {
            var live = await NewBuilds.LiveAsync(steam, s.AppId, s.Depots, s.CheckBranches);
            PatchTitles? titles = null;
            if (s.FetchTitles)
            {
                try
                {
                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                    titles = await PatchTitles.LoadAsync(http, s.AppId, ct);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    Say($"Patch titles not available ({e.Message}); new builds get no title.");
                }
            }
            var added = NewBuilds.Merge(list, live, d => titles?.For(d));
            if (added.Count > 0)
            {
                list.Save(ListPath);
                Say($"New on Steam: {string.Join(", ", added)}.");
            }
            else
                Say("No new builds on Steam.");
        }

        var plan = Plan(list);
        if (plan.Count == 0)
        {
            Say("The build list is empty. Import a TimediversV2 manifests file first.");
            return false;
        }
        if (!archive)
            return true;
        var store = ChunkStore.Open(s.Store);
        var archiver = new Archiver(steam, store, new ArchiverOptions
        {
            AppId = s.AppId,
            MaxDownloads = s.MaxDownloads,
            StopAfter = s.StopAfter,
            MinFreeGB = s.MinFreeGB,
        });
        archiver.Log += Say;
        archiver.Progress += p => Progress?.Invoke(p);
        try
        {
            return await archiver.RunAsync(plan, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            store.Log($"STOP: {e.Message}");
            throw;
        }
    }
}

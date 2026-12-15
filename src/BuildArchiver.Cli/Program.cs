// SPDX-License-Identifier: GPL-3.0-or-later
using BuildArchiver.Core;
using SteamKit2.Authentication;

const string Usage = """
BuildArchiver: keep every build of a Steam game's depots in one deduplicating chunk store,
downloading only the chunks the store does not have yet. Uses your own Steam account;
you must own the game. Defaults are for Helldivers 2 (app 553850).

Usage:
  BuildArchiver.Cli builds  --store DIR [--import FILE]
  BuildArchiver.Cli check   --store DIR --user NAME [--import FILE]
  BuildArchiver.Cli archive --store DIR --user NAME [--import FILE] [--max-downloads N] [--stop-after N] [--no-check]
  BuildArchiver.Cli verify  --store DIR [--build DATE] [--deep]
  BuildArchiver.Cli selftest --store DIR --user NAME [--import FILE] [--sample N]
  BuildArchiver.Cli lean    --store DIR --user NAME --build DATE|all [--list FILE] [--no-cut] [--against DATE]
                            [--deps full|direct|none] [--patch-out DIR [--patch N | --loose]] [--patch-exporter EXE]

  builds   list the builds the store knows and which are archived
  check    sign in and add any new build that is live on Steam to the list
  archive  check, then archive every build not in the store yet (stop with Ctrl+C, rerun to continue)
  verify   check archived builds against the store, without Steam (--deep reads every chunk back)
  selftest download the newest archived build's manifests and N random chunks (default 50) from Steam
           into a temporary folder and check they are identical to the store's; changes nothing
  lean     download only the chunks that hold one build's cut content (files the newest build, or
           --against, does not have) and everything those files reference, not the whole build.
           --list FILE narrows it to the listed files (type:hash, a hash, or a cut-content list);
           --no-cut takes the listed files whether cut or not. --patch-out also writes them as
           9ba626afa44a3aa3.patch_N (or a plain archive with --loose) for Filediver or modding.
           --build all (or "") takes the cut content of every build in one run, reading the newest
           build's tables of contents only once (not with --patch-out).
           Needs patch-exporter.exe (Norftech HD2 Patch Exporter) next to BuildArchiver.
           The build's file list goes into the store; a later "archive" run fetches the rest.
           With lean-sizes.tsv.gz next to BuildArchiver it first says about how much it takes.

  --import FILE      a TimediversV2 manifests file (manifests\553850.json) to merge into the list
  --app ID           Steam app id (default 553850)
  --depots A,B       depots to archive (default 553853,553854)
  --slim-branch B    branch that replaces the main build on the same date (default prod_slim, "" for none)
  --no-titles        do not look up patch titles in the game's Steam news
  --no-remember      do not keep the Steam sign-in for next time (also forgets a kept one)
""";

var a = args.ToList();
if (a.Count == 0 || a[0] is "-h" or "--help" or "help")
{
    Console.WriteLine(Usage);
    return 0;
}
var command = a[0];
a.RemoveAt(0);

string? Opt(string name)
{
    int i = a.IndexOf(name);
    if (i < 0)
        return null;
    if (i + 1 >= a.Count)
        throw new ArgumentException($"{name} needs a value");
    var v = a[i + 1];
    a.RemoveRange(i, 2);
    return v;
}
bool Flag(string name) => a.Remove(name);

var s = new JobSettings();
try
{
    s.Store = Opt("--store") ?? throw new ArgumentException("--store is required");
    s.Import = Opt("--import");
    s.User = Opt("--user") ?? "";
    if (Opt("--app") is { } app) s.AppId = uint.Parse(app);
    if (Opt("--depots") is { } depots) s.Depots = depots.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    if (Opt("--slim-branch") is { } slim) s.SlimBranch = slim == "" ? null : slim;
    if (Opt("--max-downloads") is { } md) s.MaxDownloads = int.Parse(md);
    if (Opt("--stop-after") is { } sa) s.StopAfter = int.Parse(sa);
    var build = Opt("--build");
    var leanSet = new LeanSettings
    {
        ListFile = Opt("--list"),
        Against = Opt("--against") ?? "",
        Deps = Opt("--deps") ?? "full",
        PatchOut = Opt("--patch-out"),
        PatchExporter = Opt("--patch-exporter"),
        FromStore = Opt("--test-from-store"),
    };
    if (Opt("--patch") is { } pn) leanSet.PatchNumber = int.Parse(pn);
    leanSet.Loose = Flag("--loose");
    leanSet.Cut = !Flag("--no-cut");
    int sample = int.Parse(Opt("--sample") ?? "50");
    bool deep = Flag("--deep");
    if (Flag("--no-check")) s.CheckForNewBuilds = false;
    if (Flag("--no-titles")) s.FetchTitles = false;
    if (Flag("--no-remember")) s.RememberSignIn = false;
    if (a.Count > 0)
        throw new ArgumentException($"unknown argument {a[0]}");

    var job = new ArchiveJob(s);
    job.Log += m => Console.WriteLine($"{DateTime.Now:HH:mm:ss}  {m}");
    switch (command)
    {
        case "builds":
        {
            var plan = job.Plan(job.LoadList());
            var store = ChunkStore.Open(s.Store);
            foreach (var b in plan)
                Console.WriteLine($"{(store.IsDone(b) ? "archived" : store.IsLean(b) ? "lean" : "missing "),-9} {b.Date,-19} {b.Branch,-10} {b.Title}");
            Console.WriteLine($"{plan.Count} builds, {plan.Count(store.IsDone)} archived. Store holds {store.ChunkCount:N0} chunks.");
            return 0;
        }
        case "check":
        case "archive":
        case "selftest":
        {
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                Console.WriteLine("Stopping... (what is stored is kept; rerun to continue)");
                cts.Cancel();
            };
            DateTime lastLine = DateTime.MinValue;
            job.Progress += p =>
            {
                if (p.Stage != "chunks" || DateTime.UtcNow - lastLine < TimeSpan.FromSeconds(10))
                    return;
                lastLine = DateTime.UtcNow;
                Console.WriteLine($"          build {p.BuildNumber}/{p.BuildCount}: {p.ChunksDone:N0}/{p.ChunksTotal:N0} chunks, " +
                                  $"{p.BytesDone / 1e9:F2}/{p.BytesTotal / 1e9:F2} GB, {p.BytesPerSecond / (1 << 20):F1} MB/s");
            };
            var ok = command == "selftest"
                ? await job.SelfTestAsync(sample, ReadPassword, new UserConsoleAuthenticator(), cts.Token)
                : await job.RunAsync(command == "archive", ReadPassword, new UserConsoleAuthenticator(), cts.Token);
            return ok ? 0 : 2;
        }
        case "lean":
        {
            leanSet.Build = build ?? throw new ArgumentException("lean needs --build (a build, or all)");
            if (string.IsNullOrWhiteSpace(s.User) && leanSet.FromStore == null)
                throw new ArgumentException("lean needs --user");
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                Console.WriteLine("Stopping... (downloaded chunks are kept; rerun to continue)");
                cts.Cancel();
            };
            var lean = new LeanJob(s, leanSet);
            lean.Log += m => Console.WriteLine($"{DateTime.Now:HH:mm:ss}  {m}");
            return await lean.RunAsync(ReadPassword, new UserConsoleAuthenticator(), cts.Token) ? 0 : 2;
        }
        case "verify":
        {
            var store = ChunkStore.Open(s.Store);
            var indexes = Directory.GetFiles(store.IndexDir, "*.json.gz").OrderBy(p => p, StringComparer.Ordinal)
                .Where(p => build == null || Path.GetFileName(p).StartsWith(build.Replace(" ", "_").Replace(":", "-"), StringComparison.Ordinal))
                .ToList();
            if (indexes.Count == 0)
                throw new ArgumentException("no archived build matches");
            int failed = 0;
            var leanFiles = store.Lean.Select(PlannedBuild.IndexFileNameFor).ToHashSet(StringComparer.Ordinal);
            foreach (var idx in indexes)
            {
                bool isLean = leanFiles.Contains(Path.GetFileName(idx));
                // A lean build holds only some chunks: missing ones are expected, damaged ones are not.
                var r = Verify.Build(store, idx, deep, isLean ? msg => { if (msg.StartsWith("damaged", StringComparison.Ordinal)) Console.WriteLine("    " + msg); } : msg => Console.WriteLine("    " + msg));
                if (isLean)
                    Console.WriteLine($"{(r.Bad == 0 ? "LEAN" : "FAIL")} {r.Index}: {r.Files:N0} files, {r.Chunks - r.Missing:N0} of {r.Chunks:N0} chunks here (lean download), {r.Bad} damaged");
                else
                    Console.WriteLine($"{(r.Missing + r.Bad == 0 ? "OK  " : "FAIL")} {r.Index}: {r.Files:N0} files, {r.Chunks:N0} chunks, {r.Missing} missing, {r.Bad} damaged");
                if (r.Bad > 0 || (!isLean && r.Missing > 0))
                    failed++;
            }
            return failed == 0 ? 0 : 1;
        }
        default:
            throw new ArgumentException($"unknown command {command}");
    }
}
catch (ArgumentException e)
{
    Console.Error.WriteLine($"{e.Message}\n\n{Usage}");
    return 64;
}
catch (OperationCanceledException)
{
    Console.WriteLine("Stopped.");
    return 130;
}
catch (Exception e)
{
    Console.Error.WriteLine($"STOP: {SteamSession.Explain(e)}");
    return 1;
}

static string ReadPassword()
{
    Console.Write("Steam password: ");
    var pw = new System.Text.StringBuilder();
    while (true)
    {
        var k = Console.ReadKey(intercept: true);
        if (k.Key == ConsoleKey.Enter)
            break;
        if (k.Key == ConsoleKey.Backspace)
        {
            if (pw.Length > 0) pw.Length--;
            continue;
        }
        pw.Append(k.KeyChar);
    }
    Console.WriteLine();
    return pw.ToString();
}

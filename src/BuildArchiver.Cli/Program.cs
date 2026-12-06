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

  builds   list the builds the store knows and which are archived
  check    sign in and add any new build that is live on Steam to the list
  archive  check, then archive every build not in the store yet (stop with Ctrl+C, rerun to continue)
  verify   check archived builds against the store, without Steam (--deep reads every chunk back)
  selftest download the newest archived build's manifests and N random chunks (default 50) from Steam
           into a temporary folder and check they are identical to the store's; changes nothing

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
                Console.WriteLine($"{(store.IsDone(b) ? "archived" : "missing "),-9} {b.Date,-19} {b.Branch,-10} {b.Title}");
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
        case "verify":
        {
            var store = ChunkStore.Open(s.Store);
            var indexes = Directory.GetFiles(store.IndexDir, "*.json.gz").OrderBy(p => p, StringComparer.Ordinal)
                .Where(p => build == null || Path.GetFileName(p).StartsWith(build.Replace(" ", "_").Replace(":", "-"), StringComparison.Ordinal))
                .ToList();
            if (indexes.Count == 0)
                throw new ArgumentException("no archived build matches");
            int failed = 0;
            foreach (var idx in indexes)
            {
                var r = Verify.Build(store, idx, deep, msg => Console.WriteLine("    " + msg));
                Console.WriteLine($"{(r.Missing + r.Bad == 0 ? "OK  " : "FAIL")} {r.Index}: {r.Files:N0} files, {r.Chunks:N0} chunks, {r.Missing} missing, {r.Bad} damaged");
                if (r.Missing + r.Bad > 0)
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

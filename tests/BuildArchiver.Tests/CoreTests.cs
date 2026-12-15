// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using BuildArchiver.Core;
using SteamKit2;

namespace BuildArchiver.Tests;

public class CoreTests
{
    static readonly string[] Depots = { "553853", "553854" };
    static readonly HashSet<string> Skip = new() { "2024-02-06", "2024-02-07" };

    const string SampleList = """
    {
      "None": {
        "2024-02-06": {"553853": "1", "553854": "2", "patch_title": "prelaunch"},
        "2024-02-08": {"553851": "9", "553853": "3", "553854": "4", "patch_title": "launch"},
        "2025-12-05": {"553853": "5", "553854": "6", "patch_title": "main"},
        "2026-01-01 10:00:00": {"553853": "7", "patch_title": "second same-day"}
      },
      "prod_slim": {
        "2025-12-05": {"553853": "15", "patch_title": "slim"}
      },
      "prod_legacy": {
        "2026-01-22": {"553853": "99"}
      }
    }
    """;

    static BuildList Sample() => BuildList.Parse(new MemoryStream(Encoding.UTF8.GetBytes(SampleList)));

    [Fact]
    public void PlanFollowsTheWalkRules()
    {
        var plan = Sample().Plan(Depots, Skip, "prod_slim");
        Assert.Equal(new[] { "2024-02-08|None", "2025-12-05|prod_slim", "2026-01-01 10:00:00|None" }, plan.Select(p => p.Key));
        Assert.Equal(new[] { new DepotManifestId("553853", "3"), new DepotManifestId("553854", "4") }, plan[0].Pairs);
        Assert.Equal("launch", plan[0].Title);
        Assert.Equal("prod_slim", plan[1].SteamBranch);
        Assert.Equal("public", plan[0].SteamBranch);
        Assert.Equal("2026-01-01_10-00-00_None.json.gz", plan[2].IndexFileName);
    }

    [Fact]
    public void ListRoundTrips()
    {
        var path = Path.GetTempFileName();
        try
        {
            Sample().Save(path);
            var again = BuildList.Load(path);
            static IEnumerable<string> Flat(IEnumerable<PlannedBuild> plan) => plan.Select(p => $"{p.Key} {p.Title} {string.Join(",", p.Pairs)}");
            Assert.Equal(Flat(Sample().Plan(Depots, Skip, "prod_slim")), Flat(again.Plan(Depots, Skip, "prod_slim")));
            Assert.Equal("99", again.Builds("prod_legacy")["2026-01-22"]["553853"]);
        }
        finally { File.Delete(path); }
    }

    static KeyValue AppInfo(string publicGid, bool nestedGid, bool slimPassword)
    {
        string Manifest(string gid) => nestedGid ? $"{{ \"gid\" \"{gid}\" \"size\" \"1\" }}" : $"\"{gid}\"";
        var text = $$"""
        "appinfo"
        {
          "depots"
          {
            "553853" { "manifests" { "public" {{Manifest(publicGid)}} "prod_slim" {{Manifest("77")}} } }
            "553854" { "manifests" { "public" {{Manifest("44")}} } }
            "branches"
            {
              "public" { "buildid" "1" "timeupdated" "1764806400" }
              "prod_slim" { "buildid" "2" "timeupdated" "1764892800" "pwdrequired" "{{(slimPassword ? 1 : 0)}}" }
            }
          }
        }
        """;
        return KeyValue.LoadFromString(text)!;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LiveBuildsAreReadFromProductInfo(bool nested)
    {
        var live = NewBuilds.Parse(AppInfo("5", nested, false), Depots, new[] { "public", "prod_slim" });
        Assert.Equal(2, live.Count);
        Assert.Equal("None", live[0].Branch);
        Assert.Equal("5", live[0].Manifests["553853"]);
        Assert.Equal("44", live[0].Manifests["553854"]);
        Assert.Equal(new DateTime(2025, 12, 4, 0, 0, 0, DateTimeKind.Utc), live[0].UpdatedUtc);
        Assert.Equal("prod_slim", live[1].Branch);
        Assert.Single(live[1].Manifests);
        Assert.Empty(NewBuilds.Parse(AppInfo("5", nested, true), Depots, new[] { "prod_slim" }));
    }

    [Fact]
    public void MergeAddsOnlyUnknownBuilds()
    {
        var list = Sample();
        // the known 2025-12-05 main build, and a new one
        var known = new LiveBuild("None", new DateTime(2025, 12, 5, 9, 0, 0, DateTimeKind.Utc), new Dictionary<string, string> { ["553853"] = "5", ["553854"] = "6" });
        var fresh = new LiveBuild("None", new DateTime(2025, 12, 5, 18, 30, 0, DateTimeKind.Utc), new Dictionary<string, string> { ["553853"] = "8", ["553854"] = "6" });
        var added = NewBuilds.Merge(list, new[] { known, fresh }, _ => "Hotfix 1.2.3");
        Assert.Equal(new[] { "2025-12-05 18:30:00 None" }, added);
        var entry = list.Builds("None")["2025-12-05 18:30:00"];
        Assert.Equal("8", entry["553853"]);
        Assert.Equal("Hotfix 1.2.3", entry["patch_title"]);
        Assert.Empty(NewBuilds.Merge(list, new[] { fresh }));
    }

    [Fact]
    public void PatchTitleNeedsAFittingAnnouncement()
    {
        var day = new DateTime(2025, 12, 4, 0, 0, 0, DateTimeKind.Utc);
        long Unix(DateTime d) => new DateTimeOffset(d).ToUnixTimeSeconds();
        var json = JsonNode.Parse($$$"""
        {"appnews": {"newsitems": [
          {"title": "Community spotlight", "date": {{{Unix(day.AddHours(2))}}}},
          {"title": "Patch 7.2.3", "date": {{{Unix(day.AddHours(5))}}}},
          {"title": "Patch 7.2.2", "date": {{{Unix(day.AddDays(-9))}}}}
        ]}}
        """);
        var titles = PatchTitles.Parse(json);
        Assert.Equal("Patch 7.2.3", titles.For(day));
        Assert.Null(titles.For(day.AddDays(20)));
    }

    [Fact]
    public void StoreWritesTheWalkLayout()
    {
        var root = Path.Combine(Path.GetTempPath(), "ba-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = ChunkStore.Open(root);
            var compressible = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("helldivers ", 10000)));
            var random = RandomNumberGenerator.GetBytes(5000);
            string Sha(byte[] b) => Convert.ToHexString(SHA1.HashData(b)).ToLowerInvariant();
            store.Put(Sha(compressible), compressible);
            store.Put(Sha(random), random);
            Assert.True(File.Exists(Path.Combine(root, "chunks", Sha(compressible)[..2], Sha(compressible) + ".z")));
            Assert.True(File.Exists(Path.Combine(root, "chunks", Sha(random)[..2], Sha(random) + ".raw")));
            Assert.Equal(compressible, store.Get(Sha(compressible)));
            Assert.Equal(random, store.Get(Sha(random)));

            var build = new PlannedBuild("2024-02-08", "None", "launch", new[] { new DepotManifestId("553853", "3") });
            var files = new[] { new IndexFile("data/abc", 55000, 0, "ff", new[] { new IndexChunk(Sha(compressible), 0, compressible.Length), new IndexChunk(Sha(random), compressible.Length, random.Length) }) };
            store.FinishBuild(build, files);

            var reopened = ChunkStore.Open(root);
            Assert.True(reopened.Has(Sha(random)));
            Assert.True(reopened.IsDone(build));
            Assert.Equal(compressible.Length + random.Length, reopened.RawBytes);
            JsonObject idx;
            using (var gz = new GZipStream(File.OpenRead(Path.Combine(root, "index", "2024-02-08_None.json.gz")), CompressionMode.Decompress))
                idx = JsonNode.Parse(gz)!.AsObject();
            Assert.Equal("launch", idx["title"]!.GetValue<string>());
            Assert.Equal("553853", idx["pairs"]![0]![0]!.GetValue<string>());
            Assert.Equal(compressible.Length, idx["files"]![0]!["chunks"]![1]![1]!.GetValue<long>());
        }
        finally { Directory.Delete(root, true); }
    }
}

public class FixtureListTests
{
    /// <summary>The real Timedivers list must give exactly the plan the original walk archived.</summary>
    [Fact]
    public void PlanMatchesTheOriginalWalk()
    {
        var dir = Environment.GetEnvironmentVariable("BA_FIXTURES");
        if (dir == null || !File.Exists(Path.Combine(dir, "553850.json")))
            return;
        var plan = BuildList.Load(Path.Combine(dir, "553850.json")).Plan(new[] { "553853", "553854" }, new HashSet<string> { "2024-02-06", "2024-02-07" }, "prod_slim");
        var walked = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "plan.json")))!.AsArray();
        Assert.Equal(walked.Select(b => b!["key"]!.GetValue<string>()), plan.Select(p => p.Key));
        for (int i = 0; i < plan.Count; i++)
        {
            Assert.Equal(walked[i]!["title"]!.GetValue<string>(), plan[i].Title);
            Assert.Equal(walked[i]!["pairs"]!.AsArray().Select(p => $"{p![0]}:{p[1]}"), plan[i].Pairs.Select(p => $"{p.Depot}:{p.Manifest}"));
        }
    }
}

public class SafetyAndLeanTests
{
    static readonly string[] Depots = { "553853", "553854" };

    static BuildList Parse(string json) => BuildList.Parse(new MemoryStream(Encoding.UTF8.GetBytes(json)));

    [Fact]
    public void PlanRejectsDatesBranchesAndIdsThatWouldBecomeBadFileNames()
    {
        var list = Parse("""
        {
          "None": {
            "2024-02-08": {"553853": "3"},
            "../../evil": {"553853": "4"},
            "2024-02-09/x": {"553853": "5"},
            "2024-02-10": {"553853": "12ab"},
            "2024-02-11": {"553853": "../6"},
            "2024-02-12 10:00:00": {"553853": "7"}
          },
          "prod_slim": { "2024-02-08": {"553853": "8"} },
          "../up": { "2024-02-12 10:00:00": {"553853": "9"} }
        }
        """);
        var plan = list.Plan(Depots, new HashSet<string>(), "prod_slim", out var rejected);
        Assert.Equal(new[] { "2024-02-08|prod_slim", "2024-02-12 10:00:00|None" }, plan.Select(p => p.Key));
        Assert.Equal(4, rejected.Count);
        var bad = list.Plan(Depots, new HashSet<string>(), "../up", out var rejected2);
        Assert.DoesNotContain(bad, p => p.Branch == "../up");
        Assert.Contains("../up 2024-02-12 10:00:00", rejected2);
    }

    [Fact]
    public void StorePathsStayInsideTheStore()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ba-test-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = ChunkStore.Open(dir);
            Assert.Throws<ArgumentException>(() => store.ManifestPath("553853", "../1"));
            Assert.Throws<ArgumentException>(() => store.ManifestPath("55a", "1"));
            var evil = new PlannedBuild("../../x", "None", "", new[] { new DepotManifestId("553853", "1") });
            Assert.Throws<ArgumentException>(() => store.IndexPath(evil));
            Assert.Throws<ArgumentException>(() => store.FinishBuild(evil, Array.Empty<IndexFile>()));
            Assert.False(File.Exists(Path.Combine(dir, "x_None.json.gz")));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void LeanBuildsAreNotMarkedArchived()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ba-test-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = ChunkStore.Open(dir);
            var b = new PlannedBuild("2024-02-08", "None", "launch", new[] { new DepotManifestId("553853", "1") });
            store.WriteLeanIndex(b, new[] { new IndexFile("data/x", 3, 0, "", new[] { new IndexChunk(new string('a', 40), 0, 3) }) });
            Assert.True(File.Exists(Path.Combine(dir, "index", "2024-02-08_None.json.gz")));
            var again = ChunkStore.Open(dir);
            Assert.True(again.IsLean(b));
            Assert.False(again.IsDone(b));
            again.FinishBuild(b, Array.Empty<IndexFile>());
            var third = ChunkStore.Open(dir);
            Assert.True(third.IsDone(b));
            Assert.False(third.IsLean(b));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void LeanFindsBuildsByLabel()
    {
        var plan = new List<PlannedBuild>
        {
            new("2024-02-08", "None", "", Array.Empty<DepotManifestId>()),
            new("2024-02-09", "None", "", Array.Empty<DepotManifestId>()),
            new("2025-12-02", "prod_slim", "", Array.Empty<DepotManifestId>()),
        };
        Assert.Equal("2024-02-08", LeanJob.Find(plan, "2024-02-08").Date);
        Assert.Equal("prod_slim", LeanJob.Find(plan, "2025-12").Branch);
        Assert.Equal("prod_slim", LeanJob.Find(plan, "2025-12-02 prod_slim").Branch);
        Assert.Equal("2025-12-02 prod_slim", LeanJob.Label(plan[2]));
        Assert.Throws<ArgumentException>(() => LeanJob.Find(plan, "2024-02"));
        Assert.Throws<ArgumentException>(() => LeanJob.Find(plan, "2023"));
    }

    [Fact]
    public void OnlyAllMeansEveryBuild()
    {
        Assert.False(LeanJob.IsAll(""));
        Assert.False(LeanJob.IsAll("  "));
        Assert.False(LeanJob.IsAll(null));
        Assert.True(LeanJob.IsAll("ALL"));
        Assert.False(LeanJob.IsAll("2024-02-08"));
    }

    [Fact]
    public void SizeTableGivesEstimates()
    {
        var t = LeanSizes.Parse(new StringReader(
            "# comment\n" +
            "against\t2026-12-08\t1677721600\n" +
            "build\t2024-02-08\t706740224\t37748736\t10587\t419430400\t75484122931\n" +
            "file\t2024-02-08\t7b4ef100dd15330e\te0a48d0be9a7453f\t21600000\t100000\n" +
            "build\t2025-12-05 prod_slim\t1677721600\t36700160\t618\t52428800\t80000000000\n" +
            "all\t3\t3000000000\t70000000\t900000000\n"));
        Assert.Equal("2026-12-08", t.Against);
        Assert.Equal(2, t.Builds.Count);
        Assert.Equal(10587, t.Builds["2024-02-08"].CutFiles);
        var one = t.Estimate("2024-02-08", all: false, cut: true, list: false)!;
        Assert.Contains("about 2.6 GiB", one); // 674 + 36 + 400 + 1600 MiB
        Assert.Contains("10,587 cut files", one.Replace('\u00a0', ','));
        Assert.Contains("prod_slim", t.Estimate("2025-12-05_prod_slim", false, true, false));
        Assert.Contains("prod_slim", t.Estimate("2025-12", false, true, false));
        Assert.Null(t.Estimate("2023-01-01", false, true, false));
        Assert.Contains("at least", t.Estimate("2024-02-08", false, true, list: true));
        Assert.Contains("All builds: about 3.7 GiB", t.Estimate("", all: true, cut: true, list: false));
    }
}

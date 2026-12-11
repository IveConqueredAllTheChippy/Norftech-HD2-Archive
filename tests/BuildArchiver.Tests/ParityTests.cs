// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO.Compression;
using System.Text.Json.Nodes;
using BuildArchiver.Core;
using SteamKit2;

namespace BuildArchiver.Tests;

/// <summary>
/// Checks against a real archive made by the original walk. Opt-in: set
/// BA_FIXTURES to a folder holding manifests/ and index/ copied from such a store.
/// (Steam manifests must never be committed to the repository.)
/// </summary>
public class ParityTests
{
    static string? Fixtures => Environment.GetEnvironmentVariable("BA_FIXTURES");

    [Theory]
    [InlineData("2024-02-08_None.json.gz")]
    [InlineData("2026-11-11_None.json.gz")]
    public void IndexMatchesOriginalWalk(string indexName)
    {
        if (Fixtures == null)
            return;
        JsonObject want;
        using (var gz = new GZipStream(File.OpenRead(Path.Combine(Fixtures, "index", indexName)), CompressionMode.Decompress))
            want = JsonNode.Parse(gz)!.AsObject();

        var got = new List<IndexFile>();
        foreach (var pair in want["pairs"]!.AsArray())
        {
            var path = Path.Combine(Fixtures, "manifests", $"{pair![0]}_{pair[1]}.manifest");
            var manifest = DepotManifest.LoadFromFile(path)!;
            got.AddRange(ManifestIndex.Files(manifest));
        }

        var wantFiles = want["files"]!.AsArray().ToDictionary(f => f!["name"]!.GetValue<string>());
        Assert.Equal(wantFiles.Count, got.Count);
        foreach (var f in got)
        {
            var w = wantFiles[f.Name]!;
            Assert.Equal(w["size"]!.GetValue<long>(), f.Size);
            Assert.Equal(w["flags"]!.GetValue<int>(), f.Flags);
            Assert.Equal(w["sha"]!.GetValue<string>(), f.Sha);
            var wc = w["chunks"]!.AsArray();
            Assert.Equal(wc.Count, f.Chunks.Count);
            for (int i = 0; i < wc.Count; i++)
            {
                Assert.Equal(wc[i]![0]!.GetValue<string>(), f.Chunks[i].Sha);
                Assert.Equal(wc[i]![1]!.GetValue<long>(), f.Chunks[i].Offset);
                Assert.Equal(wc[i]![2]!.GetValue<long>(), f.Chunks[i].Length);
            }
        }
    }
}

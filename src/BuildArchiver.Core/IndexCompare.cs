// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO.Compression;
using System.Text.Json.Nodes;

namespace BuildArchiver.Core;

public static class IndexCompare
{
    /// <summary>True if two build indexes list the same files with the same chunks.</summary>
    public static bool SameFiles(string a, string b, out string why)
    {
        static Dictionary<string, string> Load(string path)
        {
            using var gz = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
            var idx = JsonNode.Parse(gz)!.AsObject();
            return idx["files"]!.AsArray().ToDictionary(
                f => f!["name"]!.GetValue<string>(),
                f => $"{f!["size"]}|{f["sha"]}|{f["chunks"]!.ToJsonString()}");
        }
        var x = Load(a);
        var y = Load(b);
        if (x.Count != y.Count)
        {
            why = $"{x.Count} files vs {y.Count}";
            return false;
        }
        foreach (var (name, v) in x)
            if (!y.TryGetValue(name, out var w) || w != v)
            {
                why = $"{name} differs";
                return false;
            }
        why = "";
        return true;
    }
}

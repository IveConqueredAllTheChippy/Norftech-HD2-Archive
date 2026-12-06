// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace BuildArchiver.Core;

/// <summary>Checks archived builds against the store, without Steam.</summary>
public static class Verify
{
    public sealed record Result(string Index, int Files, int Chunks, int Missing, int Bad);

    /// <summary>
    /// Checks that every chunk an index needs is in the store; with <paramref name="deep"/>,
    /// also reads each one back and checks its SHA-1.
    /// </summary>
    public static Result Build(ChunkStore store, string indexFile, bool deep, Action<string>? problem = null)
    {
        JsonObject idx;
        using (var gz = new GZipStream(File.OpenRead(indexFile), CompressionMode.Decompress))
            idx = JsonNode.Parse(gz)!.AsObject();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int files = 0, missing = 0, bad = 0;
        foreach (var f in idx["files"]!.AsArray())
        {
            files++;
            foreach (var c in f!["chunks"]!.AsArray())
            {
                var sha = c![0]!.GetValue<string>();
                if (!seen.Add(sha))
                    continue;
                if (!store.Has(sha))
                {
                    missing++;
                    problem?.Invoke($"missing chunk {sha} ({f["name"]})");
                    continue;
                }
                if (deep)
                {
                    var data = store.Get(sha);
                    if (Convert.ToHexString(SHA1.HashData(data)).ToLowerInvariant() != sha)
                    {
                        bad++;
                        problem?.Invoke($"damaged chunk {sha} ({f["name"]})");
                    }
                }
            }
        }
        return new Result(Path.GetFileName(indexFile), files, seen.Count, missing, bad);
    }
}

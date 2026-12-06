// SPDX-License-Identifier: GPL-3.0-or-later
using SteamKit2;

namespace BuildArchiver.Core;

/// <summary>Turns Steam depot manifests into the store's index entries.</summary>
public static class ManifestIndex
{
    /// <summary>Only files under this folder are archived (the game data).</summary>
    public const string DataPrefix = "data/";

    public static string Hex(byte[]? b) => b == null ? "" : Convert.ToHexString(b).ToLowerInvariant();

    public static string NormalizeName(string name) => name.Replace('\\', '/');

    public static bool IsArchived(DepotManifest.FileData f, string prefix = DataPrefix) =>
        (f.Flags & EDepotFileFlag.Directory) == 0 &&
        NormalizeName(f.FileName).StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>The archived files of a manifest, chunks in file order.</summary>
    public static List<IndexFile> Files(DepotManifest manifest, string prefix = DataPrefix)
    {
        if (manifest.FilenamesEncrypted)
            throw new InvalidOperationException("manifest file names are still encrypted");
        var files = new List<IndexFile>();
        foreach (var f in manifest.Files ?? new List<DepotManifest.FileData>())
        {
            if (!IsArchived(f, prefix))
                continue;
            var chunks = f.Chunks
                .OrderBy(c => c.Offset)
                .Select(c => new IndexChunk(Hex(c.ChunkID), (long)c.Offset, c.UncompressedLength))
                .ToList();
            files.Add(new IndexFile(NormalizeName(f.FileName), (long)f.TotalSize, (int)f.Flags, Hex(f.FileHash), chunks));
        }
        return files;
    }
}

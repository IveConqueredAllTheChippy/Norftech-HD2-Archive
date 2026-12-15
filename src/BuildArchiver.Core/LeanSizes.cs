// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.IO.Compression;

namespace BuildArchiver.Core;

/// <summary>
/// The lean download size table (lean-sizes.tsv.gz, written by "patch-exporter sizes" on a full
/// game version archive and shipped next to BuildArchiver): about how much a lean download takes,
/// before it starts. Sizes and build labels only; no game data.
/// </summary>
public sealed class LeanSizes
{
    public const string FileName = "lean-sizes.tsv.gz";

    public sealed record Build(string Label, long TocBytes, long TablesBytes, int CutFiles, long CutBytes, long BuildBytes);

    public string Against { get; private set; } = "";
    public long AgainstTocBytes { get; private set; }
    public Dictionary<string, Build> Builds { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int AllBuilds { get; private set; }
    public long AllTocBytes { get; private set; }
    public long AllTablesBytes { get; private set; }
    public long AllCutBytes { get; private set; }

    /// <summary>Reads the table next to BuildArchiver (null if it is not there or unreadable).</summary>
    public static LeanSizes? LoadShipped()
    {
        var p = Path.Combine(AppContext.BaseDirectory, FileName);
        if (!File.Exists(p))
            return null;
        try
        {
            return Load(p);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or FormatException or OverflowException or UnauthorizedAccessException or IndexOutOfRangeException or ArgumentException)
        {
            return null;
        }
    }

    public static LeanSizes Load(string path)
    {
        using var f = File.OpenRead(path);
        Stream s = f;
        var head = new byte[2];
        int n = f.Read(head, 0, 2);
        f.Position = 0;
        if (n == 2 && head[0] == 0x1f && head[1] == 0x8b)
            s = new GZipStream(f, CompressionMode.Decompress);
        using var r = new StreamReader(s);
        return Parse(r);
    }

    public static LeanSizes Parse(TextReader r)
    {
        var t = new LeanSizes();
        static long N(string x) => long.Parse(x, NumberStyles.Integer, CultureInfo.InvariantCulture);
        while (r.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] == '#')
                continue;
            var p = line.Split('\t');
            switch (p[0])
            {
                case "against" when p.Length >= 3:
                    t.Against = p[1];
                    t.AgainstTocBytes = N(p[2]);
                    break;
                case "build" when p.Length >= 7:
                    t.Builds[p[1]] = new Build(p[1], N(p[2]), N(p[3]), (int)N(p[4]), N(p[5]), N(p[6]));
                    break;
                case "all" when p.Length >= 5:
                    t.AllBuilds = (int)N(p[1]);
                    t.AllTocBytes = N(p[2]);
                    t.AllTablesBytes = N(p[3]);
                    t.AllCutBytes = N(p[4]);
                    break;
            }
        }
        return t;
    }

    static string Size(long bytes) => bytes >= 10L << 30
        ? $"{bytes / 1073741824.0:F0} GiB"
        : bytes >= 1L << 30 ? $"{bytes / 1073741824.0:F1} GiB" : $"{Math.Max(1, (bytes + (1 << 19)) >> 20):N0} MiB";

    /// <summary>
    /// One line on what a lean download takes: of one build (label), or of every build (all).
    /// cut: cut content (else only a list of files: then only the fixed part is known).
    /// Null when the table does not know the build.
    /// </summary>
    public string? Estimate(string label, bool all, bool cut, bool list)
    {
        if (all)
        {
            if (AllBuilds == 0)
                return null;
            var total = AllTocBytes + AllTablesBytes + (cut && !list ? AllCutBytes : 0);
            return cut && !list
                ? $"All builds: about {Size(total)} (tables of contents {Size(AllTocBytes)}, cut content {Size(AllCutBytes)}; measured against {Against})."
                : $"All builds: at least {Size(total)} (tables of contents and viewing tables), plus the listed files.";
        }
        static string Norm(string x) => x.Trim().Replace('_', ' ');
        var key = Norm(label);
        var b = Builds.Values.FirstOrDefault(x => Norm(x.Label).Equals(key, StringComparison.OrdinalIgnoreCase));
        if (b == null)
        {
            var hits = Builds.Values.Where(x => Norm(x.Label).StartsWith(key, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hits.Count != 1)
                return null;
            b = hits[0];
        }
        var fixedPart = b.TocBytes + b.TablesBytes;
        if (cut && !list)
            return $"{b.Label}: about {Size(fixedPart + b.CutBytes + AgainstTocBytes)} ({b.CutFiles:N0} cut files {Size(b.CutBytes)}, " +
                   $"tables of contents {Size(b.TocBytes)} + {Against}'s {Size(AgainstTocBytes)}); the whole build is {Size(b.BuildBytes)}.";
        return $"{b.Label}: at least {Size(fixedPart + (cut ? AgainstTocBytes : 0))} (tables of contents), plus the listed files; the whole build is {Size(b.BuildBytes)}.";
    }
}

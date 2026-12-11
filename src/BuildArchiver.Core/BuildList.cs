// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BuildArchiver.Core;

/// <summary>
/// The list of known builds, in the JSON format TimediversV2 writes
/// (manifests/&lt;appid&gt;.json): branch -> date -> { depot id: manifest id, "patch_title": title }.
/// The main branch is called "None".
/// </summary>
public sealed class BuildList
{
    public const string MainBranch = "None";
    public const string TitleKey = "patch_title";

    // branch -> date -> entry (depot id or "patch_title" -> value)
    readonly SortedDictionary<string, SortedDictionary<string, SortedDictionary<string, string>>> branches = new(StringComparer.Ordinal);

    public IEnumerable<string> Branches => branches.Keys;

    public IReadOnlyDictionary<string, SortedDictionary<string, string>> Builds(string branch) =>
        branches.TryGetValue(branch, out var b) ? b : new SortedDictionary<string, SortedDictionary<string, string>>();

    public static BuildList Load(string path)
    {
        using var f = File.OpenRead(path);
        return Parse(f);
    }

    public static BuildList Parse(Stream json)
    {
        var list = new BuildList();
        var root = JsonNode.Parse(json) as JsonObject ?? throw new FormatException("build list is not a JSON object");
        foreach (var (branch, dates) in root)
        {
            if (dates is not JsonObject dateObj)
                continue;
            foreach (var (date, entry) in dateObj)
            {
                if (entry is not JsonObject e)
                    continue;
                var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
                foreach (var (k, v) in e)
                    if (v != null)
                        values[k] = v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : v.ToJsonString();
                list.Set(branch, date, values);
            }
        }
        return list;
    }

    public void Save(string path)
    {
        var root = new JsonObject();
        foreach (var (branch, dates) in branches)
        {
            var d = new JsonObject();
            foreach (var (date, entry) in dates)
            {
                var e = new JsonObject();
                foreach (var (k, v) in entry)
                    e[k] = v;
                d[date] = e;
            }
            root[branch] = d;
        }
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, path, overwrite: true);
    }

    public void Set(string branch, string date, SortedDictionary<string, string> entry)
    {
        if (!branches.TryGetValue(branch, out var dates))
            branches[branch] = dates = new(StringComparer.Ordinal);
        dates[date] = entry;
    }

    /// <summary>Finds the date under which branch has exactly these manifests, if any.</summary>
    public string? FindByManifests(string branch, IReadOnlyDictionary<string, string> manifests)
    {
        foreach (var (date, entry) in Builds(branch))
            if (manifests.All(m => entry.TryGetValue(m.Key, out var v) && v == m.Value))
                return date;
        return null;
    }

    /// <summary>
    /// The builds to archive, oldest first: every main-branch build, except that where
    /// <paramref name="slimBranch"/> has a build on the same date, that one is taken instead.
    /// The same rules as the original archive walk, so existing stores continue seamlessly.
    /// </summary>
    public List<PlannedBuild> Plan(IReadOnlyList<string> depots, ISet<string> skipDates, string? slimBranch) =>
        Plan(depots, skipDates, slimBranch, out _);

    /// <summary>
    /// As <see cref="Plan(IReadOnlyList{string}, ISet{string}, string?)"/>; entries whose date, branch,
    /// depot or manifest id is not well formed are left out and listed in <paramref name="rejected"/>
    /// (they would otherwise become file names in the store).
    /// </summary>
    public List<PlannedBuild> Plan(IReadOnlyList<string> depots, ISet<string> skipDates, string? slimBranch, out List<string> rejected)
    {
        rejected = new List<string>();
        var slim = slimBranch != null ? Builds(slimBranch) : new Dictionary<string, SortedDictionary<string, string>>();
        var plan = new List<PlannedBuild>();
        foreach (var (date, mainEntry) in Builds(MainBranch))
        {
            if (skipDates.Contains(date.Length >= 10 ? date[..10] : date))
                continue;
            var (branch, entry) = (MainBranch, mainEntry);
            if (slimBranch != null && slim.TryGetValue(date, out var slimEntry))
                (branch, entry) = (slimBranch, slimEntry);
            var pairs = depots.Where(entry.ContainsKey).Select(d => new DepotManifestId(d, entry[d])).ToList();
            if (pairs.Count == 0)
                continue;
            if (!IsValidDate(date) || !IsValidBranch(branch) || pairs.Any(p => !IsValidId(p.Depot, 32) || !IsValidId(p.Manifest, 64)))
            {
                rejected.Add($"{branch} {date}");
                continue;
            }
            plan.Add(new PlannedBuild(date, branch, entry.GetValueOrDefault(TitleKey, ""), pairs));
        }
        return plan;
    }

    static readonly Regex DateRe = new(@"^\d{4}-\d{2}-\d{2}( \d{2}:\d{2}(:\d{2})?)?$", RegexOptions.CultureInvariant);
    static readonly Regex BranchRe = new(@"^[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}$", RegexOptions.CultureInvariant);

    /// <summary>A build date as the list writes it: yyyy-MM-dd, optionally followed by " HH:mm" or " HH:mm:ss".</summary>
    public static bool IsValidDate(string date) => DateRe.IsMatch(date);

    /// <summary>A Steam branch name: letters, digits, '_', '.', '-', not starting with '.' or '-'.</summary>
    public static bool IsValidBranch(string branch) => BranchRe.IsMatch(branch) && !branch.Contains("..");

    /// <summary>A depot or manifest id: a decimal number that fits the given width.</summary>
    public static bool IsValidId(string id, int bits) =>
        id.Length > 0 && id.All(char.IsAsciiDigit) &&
        (bits == 32 ? uint.TryParse(id, out _) : ulong.TryParse(id, out _));
}

public sealed record DepotManifestId(string Depot, string Manifest)
{
    public uint DepotId => uint.Parse(Depot);
    public ulong ManifestId => ulong.Parse(Manifest);
}

public sealed record PlannedBuild(string Date, string Branch, string Title, IReadOnlyList<DepotManifestId> Pairs)
{
    /// <summary>The key under which the store records the build as done ("date|branch").</summary>
    public string Key => $"{Date}|{Branch}";

    /// <summary>The build's index file name in the store.</summary>
    public string IndexFileName => IndexFileNameFor(Key);

    /// <summary>The index file name for a build key ("date|branch").</summary>
    public static string IndexFileNameFor(string key) => key.Replace("|", "_").Replace(":", "-").Replace(" ", "_") + ".json.gz";

    /// <summary>The branch name Steam uses ("public" for the main branch).</summary>
    public string SteamBranch => Branch == BuildList.MainBranch ? "public" : Branch;
}

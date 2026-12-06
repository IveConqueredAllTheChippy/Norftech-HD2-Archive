// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SteamKit2;

namespace BuildArchiver.Core;

/// <summary>A build that is live on a Steam branch right now.</summary>
public sealed record LiveBuild(string Branch, DateTime UpdatedUtc, IReadOnlyDictionary<string, string> Manifests);

/// <summary>
/// Finds the builds that are live on Steam now and adds the ones the list does not know.
/// Steam only tells the current manifest of each branch, never the history: builds that
/// came and went between two checks still have to come from an imported list.
/// </summary>
public static class NewBuilds
{
    /// <summary>Asks Steam for the current manifests of the given branches ("public" = main).</summary>
    public static async Task<List<LiveBuild>> LiveAsync(SteamSession steam, uint appId, IReadOnlyList<string> depots, IReadOnlyList<string> steamBranches)
    {
        var tokens = await steam.Apps.PICSGetAccessTokens(appId, null);
        ulong token = tokens.AppTokens.TryGetValue(appId, out var t) ? t : 0;
        var result = await steam.Apps.PICSGetProductInfo(new SteamApps.PICSRequest(appId, token), null, false);
        var info = result.Results?.SelectMany(r => r.Apps).FirstOrDefault(a => a.Key == appId).Value
            ?? throw new SteamException($"Steam returned no information for app {appId}.");
        return Parse(info.KeyValues, depots, steamBranches);
    }

    /// <summary>Reads current manifests out of an app's product info (split out for tests).</summary>
    public static List<LiveBuild> Parse(KeyValue app, IReadOnlyList<string> depots, IReadOnlyList<string> steamBranches)
    {
        var builds = new List<LiveBuild>();
        var depotsKv = app["depots"];
        foreach (var branch in steamBranches)
        {
            var b = depotsKv["branches"][branch];
            if (b == KeyValue.Invalid || b["pwdrequired"].AsBoolean(false))
                continue;
            var manifests = new Dictionary<string, string>();
            foreach (var depot in depots)
            {
                var m = depotsKv[depot]["manifests"][branch];
                // newer product info nests the id as "gid", older has it as the value itself
                var gid = m["gid"] != KeyValue.Invalid ? m["gid"].Value : m.Value;
                if (!string.IsNullOrEmpty(gid))
                    manifests[depot] = gid;
            }
            if (manifests.Count == 0)
                continue;
            var updated = DateTimeOffset.FromUnixTimeSeconds(b["timeupdated"].AsLong(0)).UtcDateTime;
            builds.Add(new LiveBuild(branch == "public" ? BuildList.MainBranch : branch, updated, manifests));
        }
        return builds;
    }

    /// <summary>
    /// Adds live builds the list does not have yet. Returns the dates they were added under.
    /// </summary>
    public static List<string> Merge(BuildList list, IEnumerable<LiveBuild> live, Func<DateTime, string?>? titleFor = null)
    {
        var added = new List<string>();
        foreach (var b in live)
        {
            if (list.FindByManifests(b.Branch, b.Manifests) != null)
                continue;
            var date = b.UpdatedUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (list.Builds(b.Branch).ContainsKey(date))
                date = b.UpdatedUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            var entry = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var (depot, manifest) in b.Manifests)
                entry[depot] = manifest;
            entry[BuildList.TitleKey] = titleFor?.Invoke(b.UpdatedUtc) ?? "";
            list.Set(b.Branch, date, entry);
            added.Add($"{date} {b.Branch}");
        }
        return added;
    }
}

/// <summary>
/// Patch titles from the game's public Steam news (announcements). Best effort: a title is
/// only given when one announcement fits the build's date.
/// </summary>
public sealed class PatchTitles
{
    readonly List<(DateTime Date, string Title)> items = new();

    public static async Task<PatchTitles> LoadAsync(HttpClient http, uint appId, CancellationToken ct)
    {
        var url = $"https://api.steampowered.com/ISteamNews/GetNewsForApp/v2/?appid={appId}&count=100&feeds=steam_community_announcements";
        var json = JsonNode.Parse(await http.GetStringAsync(url, ct));
        return Parse(json);
    }

    public static PatchTitles Parse(JsonNode? json)
    {
        var p = new PatchTitles();
        foreach (var item in json?["appnews"]?["newsitems"]?.AsArray() ?? new JsonArray())
        {
            var title = item?["title"]?.GetValue<string>();
            var date = item?["date"]?.GetValue<long>();
            if (title != null && date != null)
                p.items.Add((DateTimeOffset.FromUnixTimeSeconds(date.Value).UtcDateTime, title));
        }
        return p;
    }

    static readonly Regex PatchLike = new(@"\bpatch\b|\bhotfix\b|\d+\.\d+\.\d+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The patch-like announcement closest to the build's update time, within a day before to three days after.</summary>
    public string? For(DateTime buildUtc) =>
        items.Where(i => PatchLike.IsMatch(i.Title) && i.Date >= buildUtc.AddDays(-1) && i.Date <= buildUtc.AddDays(3))
             .OrderBy(i => Math.Abs((i.Date - buildUtc).TotalSeconds))
             .Select(i => i.Title)
             .FirstOrDefault();
}

// SPDX-License-Identifier: GPL-3.0-or-later
using SteamKit2.CDN;

namespace BuildArchiver.Core;

/// <summary>
/// The content servers Steam offers for this location. Requests are spread over the
/// least loaded ones; a server that fails is rested for a while.
/// </summary>
public sealed class CdnPool
{
    readonly List<Server> servers;
    readonly Dictionary<Server, DateTime> restingUntil = new();
    readonly object sync = new();
    int next;

    public CdnPool(IEnumerable<Server> offered, uint appId)
    {
        servers = offered
            .Where(s => s.Type is "SteamCache" or "CDN")
            .Where(s => s.AllowedAppIds == null || s.AllowedAppIds.Length == 0 || s.AllowedAppIds.Contains(appId))
            .Where(s => !s.SteamChinaOnly)
            .OrderBy(s => s.WeightedLoad)
            .Take(8)
            .ToList();
        if (servers.Count == 0)
            throw new SteamException("Steam offered no content servers.");
    }

    public int Count => servers.Count;

    public Server Pick()
    {
        lock (sync)
        {
            var now = DateTime.UtcNow;
            for (int i = 0; i < servers.Count; i++)
            {
                var s = servers[next++ % servers.Count];
                if (!restingUntil.TryGetValue(s, out var until) || until <= now)
                    return s;
            }
            // all resting: use the one that recovers first
            return restingUntil.MinBy(kv => kv.Value).Key;
        }
    }

    public void Failed(Server s)
    {
        lock (sync)
            restingUntil[s] = DateTime.UtcNow.AddSeconds(30);
    }
}

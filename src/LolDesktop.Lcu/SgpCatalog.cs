namespace LolDesktop.Lcu;

/// <summary>
/// Tencent SGP sub-server catalog, probe ordering, and endpoint URL builders.
/// </summary>
public static class SgpCatalog
{
    public static readonly IReadOnlyList<string> SubServers =
    [
        "TJ101",
        "TJ100",
        "CQ100",
        "GZ100",
        "NJ100",
        "HN1",
        "HN10",
        "BGP2"
    ];

    private static readonly Dictionary<string, string> HostMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["HN1"] = "hn1-k8s-sgp.lol.qq.com:21019",
        ["HN10"] = "hn10-k8s-sgp.lol.qq.com:21019",
        ["NJ100"] = "nj100-sgp.lol.qq.com:21019",
        ["GZ100"] = "gz100-sgp.lol.qq.com:21019",
        ["CQ100"] = "cq100-sgp.lol.qq.com:21019",
        ["TJ100"] = "tj100-sgp.lol.qq.com:21019",
        ["TJ101"] = "tj101-sgp.lol.qq.com:21019",
        ["BGP2"] = "bgp2-k8s-sgp.lol.qq.com:21019"
    };

    /// <summary>Uppercases a platform/region ID and strips any leading <c>TENCENT_</c> or <c>TENCENT-</c> prefix.</summary>
    public static string StripTencentPrefix(string? platformId)
    {
        if (string.IsNullOrWhiteSpace(platformId)) return "";
        string value = platformId.Trim().ToUpperInvariant();
        if (value.StartsWith("TENCENT_", StringComparison.Ordinal) || value.StartsWith("TENCENT-", StringComparison.Ordinal))
            value = value[8..];
        return value;
    }

    public static bool IsKnownSubServer(string? subId)
    {
        string normalized = StripTencentPrefix(subId);
        return normalized.Length > 0 && HostMap.ContainsKey(normalized);
    }

    /// <summary>Returns the exact <c>host:21019</c> SGP endpoint for a Tencent sub-server, or <c>null</c> if unknown.</summary>
    public static string? GetHost(string? subId)
    {
        string normalized = StripTencentPrefix(subId);
        return HostMap.TryGetValue(normalized, out string? host) ? host : null;
    }

    /// <summary>
    /// Returns all 8 Tencent sub-servers, rotating <paramref name="currentSubId"/> to index 0 when recognized.
    /// </summary>
    public static IReadOnlyList<string> ProbeOrder(string? currentSubId)
    {
        string normalized = StripTencentPrefix(currentSubId);
        int startIndex = -1;
        for (int i = 0; i < SubServers.Count; i++)
        {
            if (string.Equals(SubServers[i], normalized, StringComparison.OrdinalIgnoreCase))
            {
                startIndex = i;
                break;
            }
        }

        if (startIndex <= 0)
            return SubServers;

        var ordered = new string[SubServers.Count];
        for (int i = 0; i < SubServers.Count; i++)
            ordered[i] = SubServers[(startIndex + i) % SubServers.Count];
        return ordered;
    }

    /// <summary>Returns <paramref name="locatedSubId"/> if recognized, otherwise <paramref name="fallbackSubId"/> if recognized, else <c>null</c>.</summary>
    public static string? ResolveSubServer(string? locatedSubId, string? fallbackSubId)
    {
        string located = StripTencentPrefix(locatedSubId);
        if (located.Length > 0 && HostMap.ContainsKey(located))
            return located;

        string fallback = StripTencentPrefix(fallbackSubId);
        return fallback.Length > 0 && HostMap.ContainsKey(fallback) ? fallback : null;
    }

    /// <summary>
    /// Returns all 8 Tencent sub-servers, prioritizing <paramref name="locatedSubId"/>, then
    /// <paramref name="currentSubId"/>, then the remaining servers in default probe order.
    /// </summary>
    public static IReadOnlyList<string> FallbackProbeOrder(string? locatedSubId, string? currentSubId)
    {
        string located = StripTencentPrefix(locatedSubId);
        string current = StripTencentPrefix(currentSubId);
        bool hasLocated = located.Length > 0 && HostMap.ContainsKey(located);
        bool hasCurrent = current.Length > 0 && HostMap.ContainsKey(current) &&
                          !string.Equals(current, located, StringComparison.OrdinalIgnoreCase);

        if (!hasLocated)
            return ProbeOrder(currentSubId);

        var ordered = new List<string>(SubServers.Count) { located };
        if (hasCurrent)
            ordered.Add(current);

        foreach (string sub in SubServers)
        {
            if (string.Equals(sub, located, StringComparison.OrdinalIgnoreCase) ||
                (hasCurrent && string.Equals(sub, current, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            ordered.Add(sub);
        }

        return ordered;
    }

    public static string? BuildPlayerMatchHistoryUrl(string? subId, string puuid, int startIndex = 0, int count = 20)
    {
        if (string.IsNullOrWhiteSpace(puuid)) return null;
        string normalized = StripTencentPrefix(subId);
        if (!HostMap.TryGetValue(normalized, out string? host)) return null;
        int safeStart = Math.Max(0, startIndex);
        int safeCount = Math.Clamp(count, 1, 100);
        return $"https://{host}/match-history-query/v1/products/lol/player/{Uri.EscapeDataString(puuid.Trim())}/SUMMARY?startIndex={safeStart}&count={safeCount}";
    }

    public static string? BuildMatchSummaryUrl(string? subId, long gameId)
    {
        if (gameId <= 0) return null;
        string normalized = StripTencentPrefix(subId);
        if (!HostMap.TryGetValue(normalized, out string? host)) return null;
        return $"https://{host}/match-history-query/v1/products/lol/{normalized}_{gameId}/SUMMARY";
    }

    public static string? BuildMatchDetailsUrl(string? subId, long gameId)
    {
        if (gameId <= 0) return null;
        string normalized = StripTencentPrefix(subId);
        if (!HostMap.TryGetValue(normalized, out string? host)) return null;
        return $"https://{host}/match-history-query/v1/products/lol/{normalized}_{gameId}/DETAILS";
    }

    public static string? BuildSummonerPuuidsUrl(string? subId)
    {
        string normalized = StripTencentPrefix(subId);
        if (!HostMap.TryGetValue(normalized, out string? host)) return null;
        return $"https://{host}/summoner-ledge/v1/regions/{normalized}/summoners/puuids";
    }
}

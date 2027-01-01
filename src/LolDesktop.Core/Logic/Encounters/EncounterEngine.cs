using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Encounters;

public static class EncounterEngine
{
    public const int DefaultLimitGames = 40;

    public static IReadOnlyList<EncounterRelationship> AggregateRelationships(
        IReadOnlyList<EncounterRecord> encounters,
        DateTimeOffset? now = null)
    {
        DateTimeOffset clock = now ?? DateTimeOffset.UtcNow;
        var valid = encounters.Where(e => !e.LiveSnapshot && !string.IsNullOrWhiteSpace(e.Puuid)).ToList();
        var grouped = valid.GroupBy(e => e.Puuid, StringComparer.OrdinalIgnoreCase);

        var result = new List<EncounterRelationship>();
        foreach (var g in grouped)
        {
            var records = g
                .GroupBy(r => r.GameId)
                .Select(gg => gg.FirstOrDefault(r => r.Win is not null) ?? gg.First())
                .OrderByDescending(r => r.EncounteredAt)
                .ThenByDescending(r => r.GameId)
                .ToList();
            if (records.Count == 0) continue;

            EncounterRecord latest = records[0];
            int allyGames = 0, enemyGames = 0, allyWins = 0, enemyWins = 0;
            int decidedGames = 0, totalWins = 0, totalLosses = 0;
            foreach (EncounterRecord r in records)
            {
                bool? win = r.SelfWin ?? (r.Result == "胜利" ? true : r.Result == "失败" ? false : null);
                if (win is true)
                {
                    decidedGames++;
                    totalWins++;
                }
                else if (win is false)
                {
                    decidedGames++;
                    totalLosses++;
                }

                if (string.Equals(r.Side, "enemy", StringComparison.OrdinalIgnoreCase))
                {
                    enemyGames++;
                    if (win == true) enemyWins++;
                }
                else
                {
                    allyGames++;
                    if (win == true) allyWins++;
                }
            }

            DateTimeOffset? lastTime = FormatUtils.ParseTimestamp(latest.EncounteredAt);
            int daysSince = lastTime is null ? 0 : Math.Max(0, (int)Math.Floor((clock - lastTime.Value).TotalDays));
            result.Add(new EncounterRelationship(
                latest.Puuid,
                latest.GameName,
                latest.TagLine ?? "",
                records.Count,
                allyGames,
                enemyGames,
                allyWins,
                enemyWins,
                latest.EncounteredAt,
                daysSince,
                records,
                decidedGames,
                totalWins,
                totalLosses));
        }

        return result
            .OrderByDescending(r => r.TotalGames)
            .ThenByDescending(r => r.LastEncounteredAt)
            .ToList();
    }

    public static string FormatLastSeenLabel(int daysSince, string? encounteredAt = null)
    {
        if (string.IsNullOrWhiteSpace(encounteredAt)) return "—";
        if (daysSince <= 0) return "今天";
        if (daysSince == 1) return "昨天";
        if (daysSince < 30) return $"{daysSince} 天前";
        return $"{Math.Max(1, daysSince / 30)} 个月前";
    }

    public static string FormatRelationBreakdown(EncounterRelationship rel)
    {
        if (rel.AllyGames > 0 && rel.EnemyGames > 0) return $"队友 {rel.AllyGames} · 对手 {rel.EnemyGames}";
        if (rel.AllyGames > 0) return $"队友 {rel.AllyGames}";
        if (rel.EnemyGames > 0) return $"对手 {rel.EnemyGames}";
        return "—";
    }

    public static int ScorePlayerName(string query, string gameName, string? tagLine)
    {
        string q = (query ?? "").Trim();
        if (q.Length == 0) return 0;

        string name = (gameName ?? "").Trim();
        string tag = (tagLine ?? "").Trim();
        string riotId = tag.Length > 0 ? $"{name}#{tag}" : name;

        if (string.Equals(riotId, q, StringComparison.OrdinalIgnoreCase)) return 100;
        if (string.Equals(name, q, StringComparison.OrdinalIgnoreCase)) return 90;
        if (riotId.StartsWith(q, StringComparison.OrdinalIgnoreCase)) return 70;
        if (riotId.Contains(q, StringComparison.OrdinalIgnoreCase)) return 50;
        return IsOrderedSubsequence(q, riotId) ? 25 : 0;
    }

    private static bool IsOrderedSubsequence(string needle, string haystack)
    {
        int ni = 0;
        for (int hi = 0; hi < haystack.Length && ni < needle.Length; hi++)
        {
            if (char.ToUpperInvariant(needle[ni]) == char.ToUpperInvariant(haystack[hi]))
                ni++;
        }

        return ni == needle.Length;
    }

    public static string? RelationLabel(IReadOnlyList<EncounterRecord> encounters, string puuid, long? latestSelfGameId = null)
    {
        var matches = encounters
            .Where(e => !e.LiveSnapshot && string.Equals(e.Puuid, puuid, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.EncounteredAt)
            .ThenByDescending(e => e.GameId)
            .ToList();
        if (matches.Count == 0) return null;

        EncounterRecord latest = matches[0];
        if (latestSelfGameId is > 0 && latest.GameId == latestSelfGameId.Value)
            return string.Equals(latest.Side, "enemy", StringComparison.OrdinalIgnoreCase) ? "上局对手" : "上局队友";
        return matches.Select(m => m.GameId).Distinct().Count() > 1
            ? $"遇到过 {matches.Select(m => m.GameId).Distinct().Count()}"
            : "遇到过";
    }
}

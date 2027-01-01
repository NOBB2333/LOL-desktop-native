using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Live;

/// <summary>
/// Generates high-signal pre-game / in-game alert banners for marked/blacklisted players
/// and frequent negative encounters. Strictly skips the current user.
/// </summary>
public static class LobbyAlertEngine
{
    public static readonly string[] BlacklistKeywords =
    [
        "演员", "黑名单", "挂机", "送头", "摆烂", "嘴臭", "喷子", "脚本", "外挂", "开挂", "拉黑", "避雷", "故意送"
    ];

    public static IReadOnlyList<LobbyAlertBanner> Evaluate(
        LiveLobby lobby,
        string? selfPuuid,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? notesByPuuid,
        IReadOnlyList<EncounterRelationship>? relationships = null)
    {
        ArgumentNullException.ThrowIfNull(lobby);

        var relByPuuid = new Dictionary<string, EncounterRelationship>(StringComparer.OrdinalIgnoreCase);
        if (relationships is not null)
        {
            foreach (EncounterRelationship rel in relationships)
            {
                if (!string.IsNullOrWhiteSpace(rel.Puuid))
                    relByPuuid[rel.Puuid] = rel;
            }
        }

        var banners = new List<LobbyAlertBanner>();
        var seenPuuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void ScanSide(IReadOnlyList<PlayerProfile> players, string side)
        {
            foreach (PlayerProfile p in players)
            {
                if (p.IsBot || string.IsNullOrWhiteSpace(p.Puuid)) continue;
                if (!string.IsNullOrWhiteSpace(selfPuuid) &&
                    string.Equals(p.Puuid, selfPuuid, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!seenPuuids.Add(p.Puuid)) continue;

                EncounterRelationship? rel = relByPuuid.GetValueOrDefault(p.Puuid);
                int encCount = rel?.TotalGames ?? p.EncounterCount;
                string? lastSeen = rel?.LastEncounteredAt ?? p.LastEncounteredAt;

                if (notesByPuuid is not null &&
                    notesByPuuid.TryGetValue(p.Puuid, out IReadOnlyList<string>? notes) &&
                    notes is { Count: > 0 })
                {
                    bool isBlacklist = notes.Any(ContainsBlacklistKeyword);
                    string joinedNotes = string.Join(" · ", notes);
                    string kind = isBlacklist ? "blacklist" : "marked";
                    string severity = isBlacklist ? "danger" : "warning";
                    string summary = isBlacklist
                        ? $"{(side == "ally" ? "我方" : "敌方")}存在黑名单标记：{p.RiotId}"
                        : $"{(side == "ally" ? "我方" : "敌方")}有自定义备注：{p.RiotId}";

                    banners.Add(new LobbyAlertBanner(
                        kind,
                        severity,
                        p.Puuid,
                        p.RiotId,
                        p.ChampionId,
                        side,
                        summary,
                        joinedNotes,
                        encCount,
                        lastSeen));
                    continue;
                }

                if (rel is not null)
                {
                    bool negativeRepeat = rel.TotalGames >= 2 && rel.DecidedGames >= 2 && rel.WinRate is { } wr && wr < 0.45;
                    bool frequentRepeat = rel.TotalGames >= 3;
                    if (negativeRepeat || frequentRepeat)
                    {
                        string wrText = rel.WinRate.HasValue ? $"胜率 {rel.WinRate.Value * 100:0}%" : "胜率待定";
                        string severity = negativeRepeat && rel.WinRate < 0.40 ? "warning" : "info";
                        string summary = $"{(side == "ally" ? "我方" : "敌方")}高频相遇 {rel.TotalGames} 局：{p.RiotId}";
                        string detail = $"同队 {rel.AllyGames} / 对面 {rel.EnemyGames} · {wrText}";
                        banners.Add(new LobbyAlertBanner(
                            "encounter",
                            severity,
                            p.Puuid,
                            p.RiotId,
                            p.ChampionId,
                            side,
                            summary,
                            detail,
                            rel.TotalGames,
                            rel.LastEncounteredAt));
                    }
                }
            }
        }

        ScanSide(lobby.Ally, "ally");
        ScanSide(lobby.Enemy, "enemy");

        return banners
            .OrderBy(b => SeverityRank(b.Severity))
            .ThenBy(b => KindRank(b.Kind))
            .ThenByDescending(b => b.EncounterCount)
            .ThenBy(b => b.Side, StringComparer.Ordinal)
            .ToList();
    }

    public static bool ContainsBlacklistKeyword(string? note)
    {
        if (string.IsNullOrWhiteSpace(note)) return false;
        foreach (string kw in BlacklistKeywords)
        {
            if (note.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static int SeverityRank(string severity) => severity switch
    {
        "danger" => 0,
        "warning" => 1,
        "info" => 2,
        _ => 3
    };

    private static int KindRank(string kind) => kind switch
    {
        "blacklist" => 0,
        "marked" => 1,
        "encounter" => 2,
        _ => 3
    };
}

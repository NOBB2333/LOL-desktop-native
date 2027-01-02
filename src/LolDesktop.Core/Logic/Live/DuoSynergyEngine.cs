using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Live;

/// <summary>
/// Analyzes historical same-team encounters with current lobby allies to surface duo/mid-jungle
/// champion pair synergies and win rates.
/// </summary>
public static class DuoSynergyEngine
{
    public static IReadOnlyList<DuoSynergyHint> Analyze(
        IReadOnlyList<EncounterRecord> encounters,
        IReadOnlyList<PlayerProfile> allyPlayers,
        string? selfPuuid = null)
    {
        ArgumentNullException.ThrowIfNull(encounters);
        ArgumentNullException.ThrowIfNull(allyPlayers);

        var allyMap = new Dictionary<string, PlayerProfile>(StringComparer.OrdinalIgnoreCase);
        foreach (PlayerProfile ally in allyPlayers)
        {
            if (ally.IsBot || string.IsNullOrWhiteSpace(ally.Puuid)) continue;
            if (!string.IsNullOrWhiteSpace(selfPuuid) &&
                string.Equals(ally.Puuid, selfPuuid, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            allyMap.TryAdd(ally.Puuid, ally);
        }

        if (allyMap.Count == 0 || encounters.Count == 0)
            return [];

        var byPartner = new Dictionary<string, Dictionary<long, EncounterRecord>>(StringComparer.OrdinalIgnoreCase);
        foreach (EncounterRecord rec in encounters)
        {
            if (rec.LiveSnapshot || string.IsNullOrWhiteSpace(rec.Puuid)) continue;
            if (!string.Equals(rec.Side, "ally", StringComparison.OrdinalIgnoreCase)) continue;
            if (!allyMap.ContainsKey(rec.Puuid)) continue;
            if (!string.IsNullOrWhiteSpace(selfPuuid) &&
                !string.IsNullOrWhiteSpace(rec.SelfPuuid) &&
                !string.Equals(rec.SelfPuuid, selfPuuid, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!byPartner.TryGetValue(rec.Puuid, out var games))
                byPartner[rec.Puuid] = games = [];

            if (!games.TryGetValue(rec.GameId, out EncounterRecord? existing) ||
                (ResolveWin(existing) is null && ResolveWin(rec) is not null))
            {
                games[rec.GameId] = rec;
            }
        }

        var hints = new List<DuoSynergyHint>(byPartner.Count);
        foreach (var (partnerPuuid, gamesMap) in byPartner)
        {
            if (gamesMap.Count == 0) continue;
            PlayerProfile ally = allyMap[partnerPuuid];
            string riotId = !string.IsNullOrWhiteSpace(ally.RiotId) ? ally.RiotId : partnerPuuid;

            int sharedGames = gamesMap.Count;
            int decided = 0;
            int wins = 0;
            var pairAcc = new Dictionary<(int SelfCid, int PartnerCid), PairStats>();

            foreach (EncounterRecord rec in gamesMap.Values)
            {
                bool? win = ResolveWin(rec);
                if (win.HasValue)
                {
                    decided++;
                    if (win.Value) wins++;
                }

                if (rec.SelfChampionId is > 0 && rec.ChampionId > 0)
                {
                    var key = (rec.SelfChampionId.Value, rec.ChampionId);
                    if (!pairAcc.TryGetValue(key, out PairStats? stats))
                    {
                        stats = new PairStats(
                            rec.SelfChampionId.Value,
                            string.IsNullOrWhiteSpace(rec.SelfChampionName) ? $"#{rec.SelfChampionId.Value}" : rec.SelfChampionName,
                            rec.ChampionId,
                            string.IsNullOrWhiteSpace(rec.ChampionName) ? $"#{rec.ChampionId}" : rec.ChampionName);
                        pairAcc[key] = stats;
                    }

                    stats.Games++;
                    if (win.HasValue)
                    {
                        stats.Decided++;
                        if (win.Value) stats.Wins++;
                    }
                }
            }

            double winRate = decided > 0 ? Math.Round(wins / (double)decided, 4) : 0.0;
            List<DuoChampPair> topPairs = pairAcc.Values
                .Select(s => new DuoChampPair(
                    s.SelfCid,
                    s.SelfName,
                    s.PartnerCid,
                    s.PartnerName,
                    s.Games,
                    s.Wins,
                    s.Decided > 0 ? Math.Round(s.Wins / (double)s.Decided, 4) : 0.0))
                .OrderByDescending(p => p.Games)
                .ThenByDescending(p => p.WinRate)
                .ThenBy(p => p.SelfChampionId)
                .ThenBy(p => p.PartnerChampionId)
                .Take(3)
                .ToList();

            string pairNote = topPairs.Count > 0
                ? $" · 常见组合：{topPairs[0].SelfChampionName}+{topPairs[0].PartnerChampionName}（{topPairs[0].Games}局）"
                : "";
            string wrText = decided > 0 ? $"{Math.Round(winRate * 100):0}%" : "—";
            string summary = $"与 {riotId} 同队 {sharedGames} 局，{wins} 胜（胜率 {wrText}）{pairNote}";

            hints.Add(new DuoSynergyHint(partnerPuuid, riotId, sharedGames, wins, winRate, topPairs, summary));
        }

        return hints
            .OrderByDescending(h => h.SharedGames)
            .ThenByDescending(h => h.WinRate)
            .ThenBy(h => h.PartnerRiotId, StringComparer.Ordinal)
            .ToList();
    }

    private static bool? ResolveWin(EncounterRecord rec) =>
        rec.SelfWin ?? rec.Result switch
        {
            "胜利" => true,
            "失败" => false,
            _ => null
        };

    private sealed class PairStats(int selfCid, string selfName, int partnerCid, string partnerName)
    {
        public int SelfCid { get; } = selfCid;
        public string SelfName { get; } = selfName;
        public int PartnerCid { get; } = partnerCid;
        public string PartnerName { get; } = partnerName;
        public int Games { get; set; }
        public int Decided { get; set; }
        public int Wins { get; set; }
    }
}

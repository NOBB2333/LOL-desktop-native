using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Matches;

/// <summary>
/// Computes recent co-players (frequent teammates and opponents) from a player's match history.
/// Ported from LeagueAkari <c>analysis/relationship/index.ts</c>.
/// </summary>
public static class RecentCoplayersEngine
{
    public static IReadOnlyList<RecentCoplayerEntry> Compute(
        IReadOnlyList<MatchSummary> matches,
        string subjectPuuid,
        int minGames = 2,
        IReadOnlyDictionary<string, int>? profileIconsByPuuid = null)
    {
        if (matches.Count == 0 || string.IsNullOrWhiteSpace(subjectPuuid))
            return [];

        int threshold = Math.Max(1, minGames);
        var buckets = new Dictionary<string, CoplayerAcc>(StringComparer.OrdinalIgnoreCase);

        foreach (MatchSummary match in matches)
        {
            if (match.Participants.Count < 2) continue;
            MatchParticipant? self = match.Participants.FirstOrDefault(p =>
                string.Equals(p.Puuid, subjectPuuid, StringComparison.OrdinalIgnoreCase));
            if (self is null) continue;

            foreach (MatchParticipant p in match.Participants)
            {
                if (p.IsBot || string.IsNullOrWhiteSpace(p.Puuid)) continue;
                if (string.Equals(p.Puuid, self.Puuid, StringComparison.OrdinalIgnoreCase)) continue;

                bool sameTeam = AreSameTeam(self, p);
                if (!buckets.TryGetValue(p.Puuid, out CoplayerAcc? acc))
                {
                    acc = new CoplayerAcc(p.Puuid, p.GameName, p.TagLine ?? "", p.ChampionId, p.ChampionName, match.PlayedAt);
                    buckets[p.Puuid] = acc;
                }

                if (!acc.SeenGameIds.Add(match.GameId)) continue;

                if (sameTeam)
                {
                    acc.AllyGames++;
                    if (self.Win) acc.AllyWins++;
                }
                else
                {
                    acc.EnemyGames++;
                    if (self.Win) acc.EnemyWins++;
                }

                if (string.CompareOrdinal(match.PlayedAt, acc.LastPlayedAt) > 0)
                {
                    acc.LastPlayedAt = match.PlayedAt;
                    acc.LastChampionId = p.ChampionId;
                    acc.LastChampionName = p.ChampionName;
                    if (!string.IsNullOrWhiteSpace(p.GameName)) acc.GameName = p.GameName;
                    if (!string.IsNullOrWhiteSpace(p.TagLine)) acc.TagLine = p.TagLine;
                }
            }
        }

        var result = new List<RecentCoplayerEntry>();
        foreach (CoplayerAcc acc in buckets.Values)
        {
            int total = acc.AllyGames + acc.EnemyGames;
            if (total < threshold) continue;
            int iconId = profileIconsByPuuid is not null && profileIconsByPuuid.TryGetValue(acc.Puuid, out int id) ? id : 0;
            result.Add(new RecentCoplayerEntry(
                acc.Puuid,
                acc.GameName,
                acc.TagLine,
                iconId,
                total,
                acc.AllyGames,
                acc.AllyWins,
                acc.EnemyGames,
                acc.EnemyWins,
                acc.LastChampionId,
                acc.LastChampionName,
                acc.LastPlayedAt));
        }

        return result
            .OrderByDescending(e => e.TotalGames)
            .ThenByDescending(e => e.LastPlayedAt, StringComparer.Ordinal)
            .ToList();
    }

    private static bool AreSameTeam(MatchParticipant a, MatchParticipant b)
    {
        if (a.Team is > 0 && b.Team is > 0)
            return a.Team.Value == b.Team.Value;
        return string.Equals(a.Side, b.Side, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class CoplayerAcc(
        string puuid,
        string gameName,
        string tagLine,
        int lastChampionId,
        string lastChampionName,
        string lastPlayedAt)
    {
        public string Puuid { get; } = puuid;
        public string GameName { get; set; } = gameName;
        public string TagLine { get; set; } = tagLine;
        public int AllyGames { get; set; }
        public int AllyWins { get; set; }
        public int EnemyGames { get; set; }
        public int EnemyWins { get; set; }
        public int LastChampionId { get; set; } = lastChampionId;
        public string LastChampionName { get; set; } = lastChampionName;
        public string LastPlayedAt { get; set; } = lastPlayedAt;
        public HashSet<long> SeenGameIds { get; } = [];
    }
}

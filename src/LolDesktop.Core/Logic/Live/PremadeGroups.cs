using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Live;

public static class PremadeGroups
{
    public const int PremadeToneCount = 12;
    public const int PremadeInferenceMatchThreshold = 5;

    private static readonly string[] Letters = ["A", "B", "C", "D", "E", "F", "G", "H", "I", "J", "K", "L"];

    public static string LetterForIndex(int index) =>
        index >= 0 && index < Letters.Length ? Letters[index] : (index + 1).ToString();

    public static Dictionary<string, int> AssignPremadeTones(IReadOnlyList<PlayerProfile> players)
    {
        int n = players.Count;
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (n == 0) return result;

        int[] parent = Enumerable.Range(0, n).ToArray();
        int Find(int x)
        {
            while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
            return x;
        }
        void Union(int a, int b)
        {
            int ra = Find(a), rb = Find(b);
            if (ra != rb) parent[rb] = ra;
        }

        // 0. Official Riot GSM/ChampSelect teamParticipantId groups (same team scope only)
        for (int i = 0; i < n; i++)
        {
            int? tpid = players[i].OfficialTeamParticipantId;
            if (tpid is not > 0) continue;
            string scopeI = TeamScope(players[i]);
            for (int j = i + 1; j < n; j++)
            {
                if (players[j].OfficialTeamParticipantId == tpid &&
                    string.Equals(scopeI, TeamScope(players[j]), StringComparison.Ordinal))
                {
                    Union(i, j);
                }
            }
        }

        // 1. Explicit shared premadeGroup
        for (int i = 0; i < n; i++)
        {
            string g = players[i].PremadeGroup ?? "";
            if (g.Length == 0) continue;
            for (int j = i + 1; j < n; j++)
                if (string.Equals(players[j].PremadeGroup, g, StringComparison.OrdinalIgnoreCase))
                    Union(i, j);
        }

        // 2. Unique-name premadeWith links
        var byName = players
            .Select((p, idx) => (p.GameName.Trim(), idx))
            .Where(x => x.Item1.Length > 0)
            .GroupBy(x => x.Item1, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.First().idx, StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < n; i++)
        {
            foreach (string mate in players[i].PremadeWith)
            {
                if (byName.TryGetValue(mate.Trim(), out int j) && j != i)
                    Union(i, j);
            }
        }

        // 3. Shared recent matchIds >= 5
        var gameSets = players
            .Select(p => p.RecentMatches.Where(m => m.GameId > 0).Select(m => m.GameId).ToHashSet())
            .ToArray();

        for (int i = 0; i < n; i++)
        {
            if (gameSets[i].Count < PremadeInferenceMatchThreshold) continue;
            for (int j = i + 1; j < n; j++)
            {
                if (gameSets[j].Count < PremadeInferenceMatchThreshold) continue;
                int shared = 0;
                foreach (long gid in gameSets[i])
                {
                    if (gameSets[j].Contains(gid) && ++shared >= PremadeInferenceMatchThreshold)
                    {
                        Union(i, j);
                        break;
                    }
                }
            }
        }

        // Group roots with size >= 2
        var groups = new Dictionary<int, List<int>>();
        for (int i = 0; i < n; i++)
        {
            int r = Find(i);
            if (!groups.TryGetValue(r, out var list)) groups[r] = list = [];
            list.Add(i);
        }

        int tone = 0;
        foreach (var list in groups.Values.Where(l => l.Count >= 2).OrderBy(l => l[0]))
        {
            int assigned = tone++ % PremadeToneCount;
            foreach (int idx in list)
                result[players[idx].EffectiveRosterKey] = assigned;
        }
        return result;
    }

    private static string TeamScope(PlayerProfile p)
    {
        string key = p.EffectiveRosterKey;
        if (key.StartsWith("ally-", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("fixture-ally-", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("teamOne-", StringComparison.OrdinalIgnoreCase))
            return "A";
        if (key.StartsWith("enemy-", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("fixture-enemy-", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("teamTwo-", StringComparison.OrdinalIgnoreCase))
            return "B";
        return "";
    }
}

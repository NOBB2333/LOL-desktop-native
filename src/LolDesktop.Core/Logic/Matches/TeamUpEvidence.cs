using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Live;

namespace LolDesktop.Core.Logic.Matches;

/// <summary>
/// Computes exact shared-match gameId evidence per premade cluster.
/// Ported from LeagueAkari <c>src/shared/utils/team-up-calc.ts</c>.
/// </summary>
public static class TeamUpEvidence
{
    public const int DefaultThreshold = 3;
    private const int MaxCombinationPlayers = 10;

    public static IReadOnlyList<TeamUpEvidenceGroup> ComputeEvidenceGroups(
        IReadOnlyList<(long GameId, IReadOnlyList<string> Puuids)> matches,
        IReadOnlyList<string> players,
        int threshold = DefaultThreshold)
    {
        if (matches.Count == 0 || players.Count < 2 || threshold <= 0)
            return [];

        var distinctPlayers = players
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .Take(MaxCombinationPlayers)
            .ToList();

        if (distinctPlayers.Count < 2) return [];

        var playerSet = new HashSet<string>(distinctPlayers, StringComparer.OrdinalIgnoreCase);
        var adjacency = new Dictionary<string, Dictionary<string, HashSet<long>>>(StringComparer.OrdinalIgnoreCase);

        void AddEdge(string a, string b, long gameId)
        {
            if (!adjacency.TryGetValue(a, out var mapA))
                adjacency[a] = mapA = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
            if (!mapA.TryGetValue(b, out var idsA))
                mapA[b] = idsA = [];
            idsA.Add(gameId);

            if (!adjacency.TryGetValue(b, out var mapB))
                adjacency[b] = mapB = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
            if (!mapB.TryGetValue(a, out var idsB))
                mapB[a] = idsB = [];
            idsB.Add(gameId);
        }

        foreach (var (gameId, matchPuuids) in matches)
        {
            if (gameId <= 0) continue;
            var filtered = matchPuuids
                .Where(p => !string.IsNullOrWhiteSpace(p) && playerSet.Contains(p.Trim()))
                .Select(p => p.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            for (int i = 0; i < filtered.Count - 1; i++)
                for (int j = i + 1; j < filtered.Count; j++)
                    AddEdge(filtered[i], filtered[j], gameId);
        }

        // Only consider vertices that have at least one edge meeting threshold.
        var activePlayers = distinctPlayers
            .Where(p => adjacency.TryGetValue(p, out var edges) && edges.Values.Any(ids => ids.Count >= threshold))
            .ToList();

        if (activePlayers.Count < 2) return [];

        var byIdKey = new Dictionary<string, (List<string> Puuids, int MinShared, List<long> GameIds)>(StringComparer.Ordinal);
        var current = new List<string>(activePlayers.Count);

        void Search(int startIndex)
        {
            if (current.Count >= 2)
            {
                int minShared = int.MaxValue;
                HashSet<long>? minIds = null;
                for (int i = 0; i < current.Count; i++)
                {
                    var mapI = adjacency[current[i]];
                    for (int j = i + 1; j < current.Count; j++)
                    {
                        var ids = mapI[current[j]];
                        if (ids.Count < minShared)
                        {
                            minShared = ids.Count;
                            minIds = ids;
                        }
                    }
                }

                if (minIds is not null && minShared >= threshold)
                {
                    var sortedIds = minIds.Order().ToList();
                    string key = string.Join('|', sortedIds);
                    if (byIdKey.TryGetValue(key, out var existing))
                    {
                        if (current.Count > existing.Puuids.Count &&
                            existing.Puuids.All(p => current.Contains(p, StringComparer.OrdinalIgnoreCase)))
                        {
                            byIdKey[key] = ([.. current], minShared, sortedIds);
                        }
                    }
                    else
                    {
                        byIdKey[key] = ([.. current], minShared, sortedIds);
                    }
                }
            }

            for (int i = startIndex; i < activePlayers.Count; i++)
            {
                string next = activePlayers[i];
                bool connectsAll = true;
                var nextEdges = adjacency[next];
                for (int j = 0; j < current.Count; j++)
                {
                    if (!nextEdges.TryGetValue(current[j], out var ids) || ids.Count < threshold)
                    {
                        connectsAll = false;
                        break;
                    }
                }
                if (!connectsAll) continue;

                current.Add(next);
                Search(i + 1);
                current.RemoveAt(current.Count - 1);
            }
        }

        Search(0);

        var ordered = byIdKey.Values
            .OrderByDescending(g => g.Puuids.Count)
            .ThenByDescending(g => g.MinShared)
            .ThenBy(g => g.Puuids[0], StringComparer.OrdinalIgnoreCase)
            .ToList();

        var result = new List<TeamUpEvidenceGroup>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            result.Add(new TeamUpEvidenceGroup(
                i,
                ordered[i].Puuids,
                ordered[i].MinShared,
                ordered[i].GameIds));
        }

        return result;
    }

    public static IReadOnlyList<TeamUpEvidenceGroup> ComputeFromProfiles(
        IReadOnlyList<PlayerProfile> players,
        int threshold = PremadeGroups.PremadeInferenceMatchThreshold)
    {
        if (players.Count < 2) return [];
        var byGameId = new Dictionary<long, List<string>>();
        var puuids = new List<string>(players.Count);

        foreach (PlayerProfile p in players)
        {
            string id = p.Puuid;
            if (string.IsNullOrWhiteSpace(id)) continue;
            puuids.Add(id);
            foreach (RecentMatch m in p.RecentMatches)
            {
                if (m.GameId <= 0) continue;
                if (!byGameId.TryGetValue(m.GameId, out var list))
                    byGameId[m.GameId] = list = [];
                list.Add(id);
            }
        }

        var matches = byGameId
            .Where(kv => kv.Value.Count >= 2)
            .Select(kv => (kv.Key, (IReadOnlyList<string>)kv.Value))
            .ToList();

        return ComputeEvidenceGroups(matches, puuids, threshold);
    }
}

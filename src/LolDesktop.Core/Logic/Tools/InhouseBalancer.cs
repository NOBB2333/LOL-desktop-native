using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Tools;

/// <summary>
/// Exact 2..10 player inhouse team partition balancer and LeagueAkari-aligned ARAM trade evaluator.
/// </summary>
public static class InhouseBalancer
{
    public const int MaxPlayers = 10;
    public const double DefaultRoleConflictPenalty = 85.0;
    public const double DefaultWinRateEdgeThreshold = 0.01;

    /// <summary>
    /// Enumerates all unique partitions for 2..10 players (e.g. 126 splits for 10 players)
    /// minimizing <c>|BlueAvg - RedAvg| + RoleConflicts * roleConflictPenalty</c>.
    /// Returns up to <paramref name="topCount"/> distinct balanced options.
    /// </summary>
    public static IReadOnlyList<InhouseBalanceOption> Balance(
        IReadOnlyList<InhousePlayerEntry> players,
        int topCount = 3,
        double roleConflictPenalty = DefaultRoleConflictPenalty)
    {
        ArgumentNullException.ThrowIfNull(players);
        if (players.Count < 2) return [];

        int n = Math.Min(players.Count, MaxPlayers);
        int blueSize = n / 2;
        bool isEven = (n & 1) == 0;
        int limit = Math.Max(1, topCount);

        var roster = new InhousePlayerEntry[n];
        string[] normRoles = new string[n];
        for (int i = 0; i < n; i++)
        {
            roster[i] = players[i];
            string role = FormatUtils.NormalizePosition(players[i].PrimaryRole);
            normRoles[i] = role == "FILL" ? "" : role;
        }

        var scored = new List<(double Score, double Diff, int Conflicts, int Mask)>();

        void EvaluateMask(int blueMask)
        {
            double blueSum = 0.0, redSum = 0.0;
            int blueCount = 0, redCount = 0;
            for (int i = 0; i < n; i++)
            {
                if ((blueMask & (1 << i)) != 0)
                {
                    blueSum += roster[i].Rating;
                    blueCount++;
                }
                else
                {
                    redSum += roster[i].Rating;
                    redCount++;
                }
            }

            double blueAvg = blueSum / blueCount;
            double redAvg = redSum / redCount;
            double diff = Math.Abs(blueAvg - redAvg);
            int conflicts = CountTeamRoleConflicts(normRoles, n, blueMask, isBlue: true) +
                            CountTeamRoleConflicts(normRoles, n, blueMask, isBlue: false);
            double score = diff + conflicts * roleConflictPenalty;
            scored.Add((score, diff, conflicts, blueMask));
        }

        void Recurse(int startIdx, int chosenCount, int mask)
        {
            if (chosenCount == blueSize)
            {
                EvaluateMask(mask);
                return;
            }

            int needed = blueSize - chosenCount;
            for (int i = startIdx; i <= n - needed; i++)
                Recurse(i + 1, chosenCount + 1, mask | (1 << i));
        }

        if (isEven)
        {
            // Symmetry breaking: pin player 0 to Blue team so we enumerate exact C(2k,k)/2 splits.
            Recurse(1, 1, 1);
        }
        else
        {
            Recurse(0, 0, 0);
        }

        scored.Sort((a, b) =>
        {
            int cmp = a.Score.CompareTo(b.Score);
            if (cmp != 0) return cmp;
            cmp = a.Diff.CompareTo(b.Diff);
            if (cmp != 0) return cmp;
            cmp = a.Conflicts.CompareTo(b.Conflicts);
            return cmp != 0 ? cmp : a.Mask.CompareTo(b.Mask);
        });

        var options = new List<InhouseBalanceOption>(Math.Min(limit, scored.Count));
        foreach (var (score, diff, conflicts, mask) in scored)
        {
            if (options.Count >= limit) break;

            var blue = new List<InhousePlayerEntry>(blueSize);
            var red = new List<InhousePlayerEntry>(n - blueSize);
            double blueSum = 0.0, redSum = 0.0;
            for (int i = 0; i < n; i++)
            {
                if ((mask & (1 << i)) != 0)
                {
                    blue.Add(roster[i]);
                    blueSum += roster[i].Rating;
                }
                else
                {
                    red.Add(roster[i]);
                    redSum += roster[i].Rating;
                }
            }

            options.Add(new InhouseBalanceOption(
                blue,
                red,
                Math.Round(blueSum / blue.Count, 2),
                Math.Round(redSum / red.Count, 2),
                Math.Round(diff, 2),
                conflicts,
                Math.Round(score, 2)));
        }

        return options;
    }

    /// <summary>
    /// Evaluates an incoming ARAM champion swap offer against the player's priority pool
    /// (aligned with LeagueAkari <c>trade-controller.ts</c>) and optional win-rate map.
    /// </summary>
    public static AramTradeDecision EvaluateAramTrade(
        int myChampionId,
        int offeredChampionId,
        IReadOnlyList<int> priorityPool,
        IReadOnlyDictionary<int, double>? winRates = null)
    {
        if (offeredChampionId <= 0 || offeredChampionId == myChampionId)
            return new AramTradeDecision("ignore", "无效或相同英雄，忽略交换", myChampionId, offeredChampionId);

        int myIdx = -1;
        int offeredIdx = -1;
        for (int i = 0; i < priorityPool.Count; i++)
        {
            int cid = priorityPool[i];
            if (cid == myChampionId && myIdx < 0) myIdx = i;
            if (cid == offeredChampionId && offeredIdx < 0) offeredIdx = i;
        }

        if (offeredIdx >= 0 && myIdx < 0)
            return new AramTradeDecision("accept", "对方英雄在心愿池中，当前英雄不在", myChampionId, offeredChampionId);

        if (offeredIdx >= 0 && myIdx >= 0 && offeredIdx < myIdx)
            return new AramTradeDecision("accept", $"对方英雄优先级更高（#{offeredIdx + 1} 优于 #{myIdx + 1}）", myChampionId, offeredChampionId);

        if (offeredIdx < 0 && myIdx >= 0)
            return new AramTradeDecision("decline", "当前英雄在心愿池中，对方英雄不在", myChampionId, offeredChampionId);

        if (offeredIdx >= 0 && myIdx >= 0)
            return new AramTradeDecision("decline", $"当前英雄优先级不低于对方（#{myIdx + 1} ≤ #{offeredIdx + 1}）", myChampionId, offeredChampionId);

        if (winRates is not null &&
            winRates.TryGetValue(myChampionId, out double myWr) &&
            winRates.TryGetValue(offeredChampionId, out double offeredWr))
        {
            if (offeredWr >= myWr + DefaultWinRateEdgeThreshold)
                return new AramTradeDecision("accept", $"对方大乱斗胜率更高（{offeredWr * 100:F1}% vs {myWr * 100:F1}%）", myChampionId, offeredChampionId);
            if (myWr >= offeredWr + DefaultWinRateEdgeThreshold)
                return new AramTradeDecision("decline", $"当前英雄胜率更高（{myWr * 100:F1}% vs {offeredWr * 100:F1}%）", myChampionId, offeredChampionId);
            return new AramTradeDecision("ignore", "双方胜率接近，建议手动决定", myChampionId, offeredChampionId);
        }

        return new AramTradeDecision("ignore", "双方均不在心愿池且无胜率对比，建议手动决定", myChampionId, offeredChampionId);
    }

    private static int CountTeamRoleConflicts(string[] normRoles, int n, int blueMask, bool isBlue)
    {
        int top = 0, jg = 0, mid = 0, bot = 0, sup = 0;
        for (int i = 0; i < n; i++)
        {
            bool memberOfTeam = (blueMask & (1 << i)) != 0;
            if (memberOfTeam != isBlue) continue;

            switch (normRoles[i])
            {
                case "TOP": top++; break;
                case "JUNGLE": jg++; break;
                case "MIDDLE": mid++; break;
                case "BOTTOM": bot++; break;
                case "UTILITY": sup++; break;
            }
        }

        return Math.Max(0, top - 1) +
               Math.Max(0, jg - 1) +
               Math.Max(0, mid - 1) +
               Math.Max(0, bot - 1) +
               Math.Max(0, sup - 1);
    }
}

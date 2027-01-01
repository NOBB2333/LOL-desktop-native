using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Analytics;

/// <summary>
/// Estimates hidden MMR offset from recent LP win/loss asymmetry, including CN double-LP card
/// anomaly detection and lobby-average fallback when samples are sparse or one-sided.
/// Ported from rank-analysis <c>hidden_mmr/estimate.rs</c>.
/// </summary>
public static class HiddenMmrEstimator
{
    public const int Window = 10;
    public const int MinRecords = 3;
    public const int FlatThreshold = 50;
    public const double OffsetPerLpGap = 10.0;
    public const double DoubleMinRatio = 1.6;
    public const double DoubleToleranceLp = 4.0;
    public const double DoubleToleranceRatio = 0.15;

    private static readonly Dictionary<string, int> TierScoreBase = new(StringComparer.OrdinalIgnoreCase)
    {
        ["IRON"] = 0,
        ["BRONZE"] = 400,
        ["SILVER"] = 800,
        ["GOLD"] = 1200,
        ["PLATINUM"] = 1600,
        ["EMERALD"] = 2000,
        ["DIAMOND"] = 2400,
        ["MASTER"] = 2800,
        ["GRANDMASTER"] = 2800,
        ["CHALLENGER"] = 2800
    };

    private static readonly Dictionary<string, int> DivisionScoreOffset = new(StringComparer.OrdinalIgnoreCase)
    {
        ["IV"] = 0,
        ["III"] = 100,
        ["II"] = 200,
        ["I"] = 300
    };

    /// <summary>Converts a ranked queue summary into a continuous numeric score (400 per tier, 100 per division).</summary>
    public static int? RankScore(RankQueueSummary? rank)
    {
        if (rank is null || string.IsNullOrWhiteSpace(rank.Tier)) return null;
        string tier = rank.Tier.Trim();
        if (!TierScoreBase.TryGetValue(tier, out int baseScore)) return null;
        if (baseScore >= 2800) return baseScore + rank.LeaguePoints;
        int divOffset = DivisionScoreOffset.GetValueOrDefault(rank.Division.Trim(), 0);
        return baseScore + divOffset + rank.LeaguePoints;
    }

    public static string DirectionLabel(int offset) =>
        offset > FlatThreshold ? "偏高" :
        offset < -FlatThreshold ? "偏低" :
        "持平";

    /// <summary>
    /// Detects wins likely boosted by a CN double-LP card:
    /// win LP &gt;= 1.6 × median(other wins) and within max(4, 0.15 × 2 × median) of 2 × median.
    /// </summary>
    public static bool[] DetectDoubled(IReadOnlyList<int> deltas)
    {
        bool[] flags = new bool[deltas.Count];
        var others = new List<int>(deltas.Count);

        for (int i = 0; i < deltas.Count; i++)
        {
            int d = deltas[i];
            if (d <= 0) continue;

            others.Clear();
            for (int j = 0; j < deltas.Count; j++)
            {
                if (j != i && deltas[j] > 0)
                    others.Add(deltas[j]);
            }

            if (others.Count == 0) continue;

            double baseMedian = MedianInPlace(others);
            double expected = baseMedian * 2.0;
            double tolerance = Math.Max(DoubleToleranceLp, expected * DoubleToleranceRatio);
            flags[i] = d >= baseMedian * DoubleMinRatio && Math.Abs(d - expected) <= tolerance;
        }

        return flags;
    }

    /// <summary>
    /// Estimates hidden MMR from chronologically ordered (oldest → newest) LP deltas.
    /// Returned <see cref="HiddenMmrEstimate.RecentLpDeltas"/> is ordered newest → oldest.
    /// </summary>
    public static HiddenMmrEstimate Estimate(
        IReadOnlyList<int> lpDeltasOldToNew,
        int? currentRankScore,
        bool provisional = false,
        int? lobbyAverageScore = null)
    {
        if (currentRankScore is null || provisional)
            return new HiddenMmrEstimate(0, 0, "隐藏", 0, 0, false, []);

        int current = currentRankScore.Value;
        int start = Math.Max(0, lpDeltasOldToNew.Count - Window);
        int windowLen = lpDeltasOldToNew.Count - start;
        int[] window = new int[windowLen];
        for (int i = 0; i < windowLen; i++)
            window[i] = lpDeltasOldToNew[start + i];

        int[] recentNewestFirst = new int[windowLen];
        for (int i = 0; i < windowLen; i++)
            recentNewestFirst[i] = window[windowLen - 1 - i];

        if (windowLen < MinRecords)
            return FallbackOrCollecting(current, lobbyAverageScore, windowLen, recentNewestFirst);

        bool[] doubled = DetectDoubled(window);
        int doubledCount = 0;
        long winSum = 0, lossSum = 0;
        int winCount = 0, lossCount = 0;

        for (int i = 0; i < windowLen; i++)
        {
            int raw = window[i];
            int effective;
            if (doubled[i])
            {
                doubledCount++;
                effective = (int)Math.Round(raw / 2.0, MidpointRounding.AwayFromZero);
            }
            else
            {
                effective = raw;
            }

            if (effective > 0)
            {
                winSum += effective;
                winCount++;
            }
            else if (effective < 0)
            {
                lossSum += Math.Abs(effective);
                lossCount++;
            }
        }

        if (winCount == 0 || lossCount == 0)
            return FallbackOrCollecting(current, lobbyAverageScore, windowLen, recentNewestFirst, doubledCount);

        double avgWin = winSum / (double)winCount;
        double avgLoss = lossSum / (double)lossCount;
        int offset = (int)Math.Round((avgWin - avgLoss) * OffsetPerLpGap, MidpointRounding.AwayFromZero);
        int estimated = Math.Max(0, current + offset);

        return new HiddenMmrEstimate(
            estimated,
            offset,
            DirectionLabel(offset),
            windowLen,
            doubledCount,
            false,
            recentNewestFirst);
    }

    private static HiddenMmrEstimate FallbackOrCollecting(
        int current,
        int? lobbyAverageScore,
        int sampleCount,
        int[] recentNewestFirst,
        int doubledCount = 0)
    {
        if (lobbyAverageScore.HasValue)
        {
            int offset = lobbyAverageScore.Value - current;
            int estimated = Math.Max(0, lobbyAverageScore.Value);
            return new HiddenMmrEstimate(
                estimated,
                offset,
                DirectionLabel(offset),
                sampleCount,
                doubledCount,
                true,
                recentNewestFirst);
        }

        return new HiddenMmrEstimate(current, 0, "数据收集中", sampleCount, doubledCount, false, recentNewestFirst);
    }

    private static double MedianInPlace(List<int> values)
    {
        values.Sort();
        int n = values.Count;
        return (n & 1) == 1
            ? values[n / 2]
            : (values[n / 2 - 1] + values[n / 2]) / 2.0;
    }
}

using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Tags;

namespace LolDesktop.Core.Logic.Live;

public sealed record LaneMatchup(string Position, PlayerProfile? Ally, PlayerProfile? Enemy, double AllyScore, double EnemyScore, double Edge);

public sealed record FocusPoint(string Label, string Detail, string Side, int Severity);

public sealed record MatchupReport(
    double AllyWinProbability,
    double RedWinProbability,
    double OverallEdge,
    bool HasLaneCoverage,
    IReadOnlyList<LaneMatchup> Lanes,
    IReadOnlyList<FocusPoint> FocusPoints);

public static class MatchupAnalyzer
{
    public const double MasterBase = 28.0;
    public const double RankScaleMax = 38.0;
    public const double EvenBand = 0.03;
    public const double EdgeScale = 2.2;
    public const double MinProbability = 0.12;

    private static readonly Dictionary<string, double> TierBase = new(StringComparer.OrdinalIgnoreCase)
    {
        ["IRON"] = 0, ["BRONZE"] = 4, ["SILVER"] = 8, ["GOLD"] = 12,
        ["PLATINUM"] = 16, ["EMERALD"] = 20, ["DIAMOND"] = 24,
        ["MASTER"] = 28, ["GRANDMASTER"] = 32, ["CHALLENGER"] = 36
    };

    private static readonly Dictionary<string, double> DivisionOffset = new(StringComparer.OrdinalIgnoreCase)
    {
        ["IV"] = 0, ["III"] = 1, ["II"] = 2, ["I"] = 3
    };

    private static readonly string[] LaneOrder = ["TOP", "JUNGLE", "MIDDLE", "BOTTOM", "UTILITY"];

    public static double? RankValue(RankQueueSummary? rank)
    {
        if (rank is null || !TierBase.TryGetValue(rank.Tier.Trim(), out double baseVal)) return null;
        if (baseVal >= MasterBase) return baseVal + rank.LeaguePoints / 100.0;
        double div = DivisionOffset.GetValueOrDefault(rank.Division.Trim(), 0);
        return baseVal + div + rank.LeaguePoints / 400.0;
    }

    public static double ShrinkRate(double rate, int sample, double priorWeight = 6.0) =>
        (rate * sample + 0.5 * priorWeight) / (sample + priorWeight);

    public static double PlayerStrength(PlayerProfile p)
    {
        double weighted = 0, totalW = 0;

        double? rv = RankValue(p.SoloRank ?? p.FlexRank);
        if (rv is not null)
        {
            weighted += Math.Clamp(rv.Value / RankScaleMax, 0, 1) * 0.34;
            totalW += 0.34;
        }

        if (p.RecentMatches.Count > 0)
        {
            int wins = p.RecentMatches.Count(m => m.Win);
            double wr = ShrinkRate(wins / (double)p.RecentMatches.Count, p.RecentMatches.Count);
            weighted += wr * 0.22;
            totalW += 0.22;

            var facts = PlayerTagEngine.ComputeFacts(p);
            double form = Math.Clamp(0.5 + (facts.WinningStreak - facts.LosingStreak) * 0.06, 0, 1);
            weighted += form * 0.06;
            totalW += 0.06;

            if (facts.Akari.SampleCount > 0)
            {
                weighted += Math.Clamp(facts.Akari.Total / PlayerTagEngine.AkariMaxScore, 0, 1) * 0.10;
                totalW += 0.10;
            }
        }

        if (p.PositionGames > 0)
        {
            weighted += ShrinkRate(p.PositionWinRate, p.PositionGames) * 0.16;
            totalW += 0.16;
        }

        if (p.CurrentChampionGames > 0)
        {
            weighted += ShrinkRate(p.CurrentChampionWinRate, p.CurrentChampionGames) * 0.12;
            totalW += 0.12;
        }

        return totalW > 0 ? weighted / totalW : 0.5;
    }

    public static MatchupReport Analyze(IReadOnlyList<PlayerProfile> ally, IReadOnlyList<PlayerProfile> enemy)
    {
        var lanes = new List<LaneMatchup>(5);
        int decided = 0;
        double laneEdgeSum = 0;

        foreach (string pos in LaneOrder)
        {
            PlayerProfile? a = ally.FirstOrDefault(p => FormatUtils.NormalizePosition(p.AssignedPosition) == pos);
            PlayerProfile? e = enemy.FirstOrDefault(p => FormatUtils.NormalizePosition(p.AssignedPosition) == pos);
            if (a is null && e is null) continue;
            double sa = a is not null ? PlayerStrength(a) : 0.5;
            double se = e is not null ? PlayerStrength(e) : 0.5;
            double edge = sa - se;
            lanes.Add(new LaneMatchup(pos, a, e, sa, se, edge));
            if (Math.Abs(edge) > EvenBand && a is not null && e is not null) { decided++; laneEdgeSum += edge; }
        }

        double allyAvg = ally.Count > 0 ? ally.Average(PlayerStrength) : 0.5;
        double enemyAvg = enemy.Count > 0 ? enemy.Average(PlayerStrength) : 0.5;
        double overallEdge = allyAvg - enemyAvg;
        bool hasCoverage = decided >= 3;
        double rawProb = 1.0 / (1.0 + Math.Exp(-EdgeScale * (overallEdge * 3.0 + laneEdgeSum * 0.5)));
        double allyProb = Math.Clamp(rawProb, MinProbability, 1.0 - MinProbability);

        var focus = BuildFocusPoints(ally, enemy, lanes);
        return new MatchupReport(allyProb, 1.0 - allyProb, overallEdge, hasCoverage, lanes, focus);
    }

    private static List<FocusPoint> BuildFocusPoints(
        IReadOnlyList<PlayerProfile> ally,
        IReadOnlyList<PlayerProfile> enemy,
        IReadOnlyList<LaneMatchup> lanes)
    {
        var list = new List<FocusPoint>();
        void ScanSide(IReadOnlyList<PlayerProfile> team, string side, string label)
        {
            foreach (PlayerProfile p in team)
            {
                var f = PlayerTagEngine.ComputeFacts(p);
                if (f.Akari.Extraordinary)
                    list.Add(new("通天代", $"{label} {p.GameName} Akari {f.Akari.Total:F1}", side, 100));
                else if (f.FinishedCount >= 16 && f.WinRate >= 0.85)
                    list.Add(new("极高胜率", $"{label} {p.GameName} 胜率 {f.WinRate * 100:0}%", side, 90));
                else if (f.Akari.Outstanding)
                    list.Add(new("优异表现", $"{label} {p.GameName} Akari {f.Akari.Total:F1}", side, 70));

                if (f.FlashOnD > 0 && f.FlashOnF > 0)
                    list.Add(new("闪现异位", $"{label} {p.GameName} 闪现 D/F 混用", side, 60));
                if (f.WinningStreak >= 3)
                    list.Add(new("火热连胜", $"{label} {p.GameName} {f.WinningStreak} 连胜", side, 55));
                if (!JungleCampCatalog.IsCurrentJungler(p) && f.AvgEarlyDeathsWithEnemyJungler is > 2.0)
                    list.Add(new("非常好抓", $"{label} {p.GameName} 15分前均死 {f.AvgEarlyDeathsWithEnemyJungler:F1}", side, 50));
                if (f.LosingStreak >= 3)
                    list.Add(new("连败低迷", $"{label} {p.GameName} {f.LosingStreak} 连败", side, 40));
            }
        }

        ScanSide(enemy, "enemy", "敌方");
        ScanSide(ally, "ally", "我方");

        var worst = lanes.Where(l => l.Ally is not null && l.Enemy is not null).OrderBy(l => l.Edge).FirstOrDefault();
        if (worst is not null && worst.Edge < -EvenBand)
            list.Add(new("劣势对位", $"{FormatUtils.PositionLabel(worst.Position)} 承压较重", "enemy", 80));

        var best = lanes.Where(l => l.Ally is not null && l.Enemy is not null).OrderByDescending(l => l.Edge).FirstOrDefault();
        if (best is not null && best.Edge > EvenBand)
            list.Add(new("优势对位", $"{FormatUtils.PositionLabel(best.Position)} 占明显上风", "ally", 45));

        if (list.Count == 0)
            list.Add(new("势均力敌", "双方账面实力接近，重点关注打野节奏与团战配合", "neutral", 10));

        return list.OrderByDescending(x => x.Severity).Take(6).ToList();
    }
}

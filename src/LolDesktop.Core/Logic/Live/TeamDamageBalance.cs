using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Live;

/// <summary>
/// Evaluates team physical/magic/mixed damage balance from LCU champion tacticalInfo damageType.
/// Ported from rank-analysis <c>bp_decision/damage.rs</c>.
/// </summary>
public static class TeamDamageBalance
{
    public const double PhysicalShareValue = 0.9;
    public const double MagicShareValue = 0.1;
    public const double MixedShareValue = 0.5;
    public const double SkewThreshold = 0.72;

    /// <summary>Maps LCU <c>tacticalInfo.damageType</c> to physical damage share; unknown returns null.</summary>
    public static double? PhysicalShareOf(string? damageType) => damageType switch
    {
        "kPhysical" => PhysicalShareValue,
        "kMagic" => MagicShareValue,
        "kMixed" => MixedShareValue,
        _ => null
    };

    public static TeamDamageSummary Evaluate(
        IReadOnlyList<int> championIds,
        IReadOnlyDictionary<int, double> physicalShareByChampion)
    {
        int total = 0;
        int known = 0;
        int mixedCount = 0;
        double physicalSum = 0;

        foreach (int champId in championIds)
        {
            if (champId <= 0) continue;
            total++;
            if (!physicalShareByChampion.TryGetValue(champId, out double share) || !double.IsFinite(share))
                continue;

            double clamped = Math.Clamp(share, 0.0, 1.0);
            physicalSum += clamped;
            if (Math.Abs(clamped - MixedShareValue) < 1e-6)
                mixedCount++;
            known++;
        }

        return BuildSummary(physicalSum, mixedCount, known, total);
    }

    public static TeamDamageSummary EvaluateByDamageTypes(IReadOnlyList<string?> damageTypes)
    {
        int total = 0;
        int known = 0;
        int mixedCount = 0;
        double physicalSum = 0;

        foreach (string? dt in damageTypes)
        {
            total++;
            double? share = PhysicalShareOf(dt);
            if (share is null) continue;

            physicalSum += share.Value;
            if (Math.Abs(share.Value - MixedShareValue) < 1e-6)
                mixedCount++;
            known++;
        }

        return BuildSummary(physicalSum, mixedCount, known, total);
    }

    public static string Assess(double physicalShare, int knownCount)
    {
        if (knownCount <= 0) return "未知";
        if (physicalShare >= SkewThreshold) return "偏物理";
        if (physicalShare <= 1.0 - SkewThreshold) return "偏魔法";
        return "均衡";
    }

    private static TeamDamageSummary BuildSummary(double physicalSum, int mixedCount, int known, int total)
    {
        if (known == 0)
            return new TeamDamageSummary(0, 0, 0, 0, total, "未知");

        double avgPhysical = Math.Round(physicalSum / known, 4);
        double avgMagic = Math.Round(1.0 - avgPhysical, 4);
        double mixedShare = Math.Round(mixedCount / (double)known, 4);
        return new TeamDamageSummary(avgPhysical, avgMagic, mixedShare, known, total, Assess(avgPhysical, known));
    }
}

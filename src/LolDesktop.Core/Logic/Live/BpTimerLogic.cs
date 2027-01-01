namespace LolDesktop.Core.Logic.Live;

public sealed record BpTimerSnapshot(
    double RemainingSeconds,
    bool CountdownActive,
    bool IsActionablePhase);

/// <summary>
/// Corrects LCU's frozen <c>adjustedTimeLeftInPhase</c> snapshot using <c>internalNowInEpochMs</c>
/// and guards against showing or triggering countdowns during <c>PLANNING</c>.
/// Ported from rank-analysis <c>bp_decision/evaluate.rs</c>.
/// </summary>
public static class BpTimerLogic
{
    public const string ActionablePhase = "BAN_PICK";
    public const string PlanningPhase = "PLANNING";

    /// <summary>
    /// Returns true when LCU timer phase permits real ban/pick execution.
    /// Empty/missing phase falls back to allowed for legacy client payloads.
    /// </summary>
    public static bool IsActionablePhase(string? timerPhase) =>
        string.IsNullOrWhiteSpace(timerPhase) ||
        string.Equals(timerPhase.Trim(), ActionablePhase, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Computes elapsed-adjusted remaining seconds from a frozen LCU timer snapshot.
    /// Never subtracts zero when <paramref name="internalNowInEpochMs"/> is missing.
    /// </summary>
    public static double RemainingSecondsAt(
        long adjustedTimeLeftMs,
        long internalNowInEpochMs,
        long nowEpochMs)
    {
        if (internalNowInEpochMs <= 0)
            return Math.Max(0, adjustedTimeLeftMs) / 1000.0;

        long ageMs = Math.Max(0, nowEpochMs - internalNowInEpochMs);
        return Math.Max(0, adjustedTimeLeftMs - ageMs) / 1000.0;
    }

    /// <summary>
    /// Returns corrected remaining seconds together with whether countdown is genuinely active.
    /// Never fakes a countdown during <c>PLANNING</c>.
    /// </summary>
    public static BpTimerSnapshot ComputeRemainingSeconds(
        long adjustedTimeLeftMs,
        long internalNowInEpochMs,
        long nowEpochMs,
        string? timerPhase)
    {
        double remaining = RemainingSecondsAt(adjustedTimeLeftMs, internalNowInEpochMs, nowEpochMs);
        bool actionable = IsActionablePhase(timerPhase);
        bool active = actionable && remaining > 0;
        return new BpTimerSnapshot(remaining, active, actionable);
    }
}

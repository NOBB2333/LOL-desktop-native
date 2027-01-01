using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Matches;

/// <summary>
/// Estimated dead interval <c>[StartMs, EndMs)</c> for a participant in a timeline.
/// </summary>
public readonly record struct DeadInterval(int ParticipantId, long StartMs, double EndMs);

/// <summary>
/// Pure level × game-time respawn estimator ported from rank-analysis <c>timeline/respawn.rs</c>.
/// Since Riot timelines omit respawn events and freeze corpses at their death coordinates,
/// downstream engines use these intervals to avoid treating dead teammates as alive nearby allies.
/// </summary>
public static class TimelineRespawnEstimator
{
    /// <summary>Base respawn duration in seconds, indexed by <c>level - 1</c> (levels 1..18).</summary>
    public static readonly double[] BaseRespawnSeconds =
    [
        6.0, 6.0, 8.0, 8.0, 10.0, 12.0, 16.0, 21.0, 26.0, 32.5, 35.0, 37.5, 40.0, 42.5, 45.0, 47.5,
        50.0, 52.5
    ];

    /// <summary>
    /// Time impact factor by game minute:
    /// &lt;15m = 0; 15–30m = ceil(2*(m-15))*0.425%; 30–45m = 12.75% + ceil(2*(m-30))*0.30%;
    /// 45–55m = 21.75% + ceil(2*(m-45))*1.45%; capped at 50%.
    /// </summary>
    public static double TimeImpactFactor(double minutes)
    {
        double tif;
        if (minutes < 15.0)
            tif = 0.0;
        else if (minutes < 30.0)
            tif = Math.Ceiling(2.0 * (minutes - 15.0)) * 0.00425;
        else if (minutes < 45.0)
            tif = 0.1275 + Math.Ceiling(2.0 * (minutes - 30.0)) * 0.003;
        else if (minutes < 55.0)
            tif = 0.2175 + Math.Ceiling(2.0 * (minutes - 45.0)) * 0.0145;
        else
            tif = 0.5;

        return Math.Min(tif, 0.5);
    }

    /// <summary>Estimated respawn wait in seconds for a death at <paramref name="deathMinute"/> at <paramref name="level"/>.</summary>
    public static double EstimateRespawnSeconds(int level, double deathMinute)
    {
        int idx = Math.Clamp(level, 1, 18) - 1;
        return BaseRespawnSeconds[idx] * (1.0 + TimeImpactFactor(Math.Max(0.0, deathMinute)));
    }

    /// <summary>Estimated respawn wait in milliseconds for a death at <paramref name="atMs"/>.</summary>
    public static double EstimateRespawnMs(int level, long atMs) =>
        EstimateRespawnSeconds(level, atMs / 60_000.0) * 1000.0;

    /// <summary>
    /// Reads the participant's level from the last frame at or before <paramref name="atMs"/>; returns 1 when unavailable.
    /// </summary>
    public static int LevelAt(MatchTimeline timeline, int participantId, long atMs)
    {
        int seatIdx = participantId - 1;
        if (seatIdx < 0) return 1;

        for (int i = timeline.Frames.Count - 1; i >= 0; i--)
        {
            MatchTimelineFrame frame = timeline.Frames[i];
            long frameMs = frame.Minute * 60_000L;
            if (frameMs > atMs) continue;
            if (seatIdx < frame.Level.Count && frame.Level[seatIdx] > 0)
                return frame.Level[seatIdx];
        }

        return 1;
    }

    /// <summary>Builds estimated dead intervals for every champion kill event with <c>VictimId &gt; 0</c>.</summary>
    public static IReadOnlyList<DeadInterval> BuildDeadIntervals(MatchTimeline timeline)
    {
        var intervals = new List<DeadInterval>();
        foreach (MatchTimelineEvent ev in timeline.Events)
        {
            if (ev.Type != "CHAMPION_KILL" || ev.VictimId <= 0) continue;
            long startMs = ev.Seconds * 1000L;
            int level = LevelAt(timeline, ev.VictimId, startMs);
            double endMs = startMs + EstimateRespawnMs(level, startMs);
            intervals.Add(new DeadInterval(ev.VictimId, startMs, endMs));
        }

        return intervals;
    }

    /// <summary>Returns true if <paramref name="participantId"/> is inside any estimated dead interval <c>[StartMs, EndMs)</c>.</summary>
    public static bool IsDeadAt(IReadOnlyList<DeadInterval> intervals, int participantId, long timestampMs)
    {
        for (int i = 0; i < intervals.Count; i++)
        {
            DeadInterval d = intervals[i];
            if (d.ParticipantId == participantId && d.StartMs <= timestampMs && timestampMs < d.EndMs)
                return true;
        }

        return false;
    }
}

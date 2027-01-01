using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Matches;

public sealed record MapStructure(
    string Id,
    int Team,
    string Tier,
    string Lane,
    double X,
    double Y);

public sealed record StructureState(MapStructure Structure, bool IsDown, int? DownSinceSeconds);

/// <summary>Exact Riot map11 coordinates for all 22 turrets + 6 inhibitors.</summary>
public static class StructuresMap
{
    public const int InhibitorRespawnSeconds = 300;
    public const double Map11MaxX = 14820.0;
    public const double Map11MaxY = 14881.0;

    public static readonly IReadOnlyList<MapStructure> All =
    [
        // Blue (100)
        new("blue-OUTER_TURRET-TOP_LANE", 100, "OUTER_TURRET", "TOP_LANE", 981, 10441),
        new("blue-INNER_TURRET-TOP_LANE", 100, "INNER_TURRET", "TOP_LANE", 1512, 6699),
        new("blue-BASE_TURRET-TOP_LANE", 100, "BASE_TURRET", "TOP_LANE", 1169, 4287),
        new("blue-INHIBITOR_BUILDING-TOP_LANE", 100, "INHIBITOR_BUILDING", "TOP_LANE", 1171, 3571),

        new("blue-OUTER_TURRET-MID_LANE", 100, "OUTER_TURRET", "MID_LANE", 5846, 6396),
        new("blue-INNER_TURRET-MID_LANE", 100, "INNER_TURRET", "MID_LANE", 5048, 4812),
        new("blue-BASE_TURRET-MID_LANE", 100, "BASE_TURRET", "MID_LANE", 3651, 3696),
        new("blue-INHIBITOR_BUILDING-MID_LANE", 100, "INHIBITOR_BUILDING", "MID_LANE", 3203, 3208),

        new("blue-OUTER_TURRET-BOT_LANE", 100, "OUTER_TURRET", "BOT_LANE", 10504, 1029),
        new("blue-INNER_TURRET-BOT_LANE", 100, "INNER_TURRET", "BOT_LANE", 6919, 1483),
        new("blue-BASE_TURRET-BOT_LANE", 100, "BASE_TURRET", "BOT_LANE", 4281, 1253),
        new("blue-INHIBITOR_BUILDING-BOT_LANE", 100, "INHIBITOR_BUILDING", "BOT_LANE", 3452, 1236),

        new("blue-NEXUS_TURRET-MID_LANE-1", 100, "NEXUS_TURRET", "MID_LANE", 1748, 2270),
        new("blue-NEXUS_TURRET-MID_LANE-2", 100, "NEXUS_TURRET", "MID_LANE", 2177, 1807),

        // Red (200)
        new("red-OUTER_TURRET-TOP_LANE", 200, "OUTER_TURRET", "TOP_LANE", 4318, 13875),
        new("red-INNER_TURRET-TOP_LANE", 200, "INNER_TURRET", "TOP_LANE", 7943, 13411),
        new("red-BASE_TURRET-TOP_LANE", 200, "BASE_TURRET", "TOP_LANE", 10481, 13650),
        new("red-INHIBITOR_BUILDING-TOP_LANE", 200, "INHIBITOR_BUILDING", "TOP_LANE", 11261, 13676),

        new("red-OUTER_TURRET-MID_LANE", 200, "OUTER_TURRET", "MID_LANE", 8955, 8510),
        new("red-INNER_TURRET-MID_LANE", 200, "INNER_TURRET", "MID_LANE", 9767, 10113),
        new("red-BASE_TURRET-MID_LANE", 200, "BASE_TURRET", "MID_LANE", 11134, 11207),
        new("red-INHIBITOR_BUILDING-MID_LANE", 200, "INHIBITOR_BUILDING", "MID_LANE", 11598, 11667),

        new("red-OUTER_TURRET-BOT_LANE", 200, "OUTER_TURRET", "BOT_LANE", 13866, 4505),
        new("red-INNER_TURRET-BOT_LANE", 200, "INNER_TURRET", "BOT_LANE", 13327, 8226),
        new("red-BASE_TURRET-BOT_LANE", 200, "BASE_TURRET", "BOT_LANE", 13624, 10572),
        new("red-INHIBITOR_BUILDING-BOT_LANE", 200, "INHIBITOR_BUILDING", "BOT_LANE", 13604, 11316),

        new("red-NEXUS_TURRET-MID_LANE-1", 200, "NEXUS_TURRET", "MID_LANE", 12611, 13084),
        new("red-NEXUS_TURRET-MID_LANE-2", 200, "NEXUS_TURRET", "MID_LANE", 13052, 12612)
    ];

    public static (double Left, double Top) ToImageCoords(double x, double y, double width, double height)
    {
        double left = Math.Clamp(x / Map11MaxX * width, 0, width);
        double top = Math.Clamp((Map11MaxY - y) / Map11MaxY * height, 0, height);
        return (left, top);
    }

    /// <summary>
    /// Zero-allocation structure state evaluator filling <paramref name="destroyedAtSecondsOut"/> (length &gt;= <see cref="All"/>.Count):
    /// <c>-1</c> means standing; <c>&gt;= 0</c> is the destroyed timestamp in seconds for currently-down structures
    /// (respecting the 300s inhibitor respawn rule).
    /// </summary>
    public static void FillStatesAt(IReadOnlyList<MatchTimelineEvent> events, double seconds, Span<int> destroyedAtSecondsOut)
    {
        int totalStructures = All.Count;
        if (destroyedAtSecondsOut.Length < totalStructures)
            throw new ArgumentException($"Destination span must have length >= {totalStructures}.", nameof(destroyedAtSecondsOut));

        destroyedAtSecondsOut[..totalStructures].Fill(-1);

        int eventCount = events.Count;
        bool sorted = true;
        int prevSec = int.MinValue;
        int buildingCount = 0;
        for (int i = 0; i < eventCount; i++)
        {
            MatchTimelineEvent ev = events[i];
            if (ev.Seconds > seconds || !string.Equals(ev.Type, "BUILDING_KILL", StringComparison.Ordinal))
                continue;
            buildingCount++;
            if (ev.Seconds < prevSec) sorted = false;
            prevSec = ev.Seconds;
        }

        if (buildingCount == 0) return;

        if (sorted)
        {
            for (int i = 0; i < eventCount; i++)
            {
                MatchTimelineEvent ev = events[i];
                if (ev.Seconds > seconds || !string.Equals(ev.Type, "BUILDING_KILL", StringComparison.Ordinal))
                    continue;
                ApplyBuildingKill(ev, destroyedAtSecondsOut);
            }
        }
        else
        {
            int[]? rented = null;
            Span<int> indices = buildingCount <= 64
                ? stackalloc int[buildingCount]
                : (rented = System.Buffers.ArrayPool<int>.Shared.Rent(buildingCount)).AsSpan(0, buildingCount);
            try
            {
                int pos = 0;
                for (int i = 0; i < eventCount; i++)
                {
                    MatchTimelineEvent ev = events[i];
                    if (ev.Seconds > seconds || !string.Equals(ev.Type, "BUILDING_KILL", StringComparison.Ordinal))
                        continue;
                    indices[pos++] = i;
                }

                // Stable insertion sort by event timestamp (typically <= 28 building kills per game)
                for (int i = 1; i < pos; i++)
                {
                    int curIdx = indices[i];
                    int curSec = events[curIdx].Seconds;
                    int j = i - 1;
                    while (j >= 0 && events[indices[j]].Seconds > curSec)
                    {
                        indices[j + 1] = indices[j];
                        j--;
                    }
                    indices[j + 1] = curIdx;
                }

                for (int i = 0; i < pos; i++)
                    ApplyBuildingKill(events[indices[i]], destroyedAtSecondsOut);
            }
            finally
            {
                if (rented is not null)
                    System.Buffers.ArrayPool<int>.Shared.Return(rented);
            }
        }

        for (int s = 0; s < totalStructures; s++)
        {
            int since = destroyedAtSecondsOut[s];
            if (since >= 0 && string.Equals(All[s].Tier, "INHIBITOR_BUILDING", StringComparison.Ordinal) && seconds - since >= InhibitorRespawnSeconds)
                destroyedAtSecondsOut[s] = -1;
        }
    }

    private static void ApplyBuildingKill(MatchTimelineEvent ev, Span<int> destroyedAtSecondsOut)
    {
        int victimTeam = ev.Team == DomainConstants.TeamBlue ? DomainConstants.TeamRed
            : ev.Team == DomainConstants.TeamRed ? DomainConstants.TeamBlue : 0;
        if (victimTeam == 0) return;

        bool isInhib = string.Equals(ev.BuildingType, "INHIBITOR_BUILDING", StringComparison.Ordinal);
        string tier = isInhib ? "INHIBITOR_BUILDING" : ev.TowerType;
        bool isNexusTurret = string.Equals(tier, "NEXUS_TURRET", StringComparison.Ordinal);

        int totalStructures = All.Count;
        for (int s = 0; s < totalStructures; s++)
        {
            MapStructure candidate = All[s];
            if (candidate.Team != victimTeam || !string.Equals(candidate.Tier, tier, StringComparison.Ordinal))
                continue;
            if (!isNexusTurret && !string.Equals(candidate.Lane, ev.LaneType, StringComparison.Ordinal))
                continue;
            int since = destroyedAtSecondsOut[s];
            if (since >= 0)
            {
                bool currentlyDown = !isInhib || ev.Seconds - since < InhibitorRespawnSeconds;
                if (currentlyDown) continue;
            }
            destroyedAtSecondsOut[s] = ev.Seconds;
            break;
        }
    }

    public static IReadOnlyList<StructureState> StatesAt(IReadOnlyList<MatchTimelineEvent> events, double seconds)
    {
        Span<int> destroyedAt = stackalloc int[All.Count];
        FillStatesAt(events, seconds, destroyedAt);

        var result = new List<StructureState>(All.Count);
        for (int i = 0; i < All.Count; i++)
        {
            int since = destroyedAt[i];
            bool isDown = since >= 0;
            result.Add(new StructureState(All[i], isDown, isDown ? since : null));
        }
        return result;
    }
}

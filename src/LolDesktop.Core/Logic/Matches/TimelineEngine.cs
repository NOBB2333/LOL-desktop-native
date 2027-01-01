using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Matches;

public readonly record struct FramePair(MatchTimelineFrame Left, MatchTimelineFrame Right, double Fraction);

public sealed record ObjectiveCounts(
    int Towers,
    int Dragons,
    IReadOnlyList<string> DragonTypes,
    int Barons,
    int Heralds,
    int VoidGrubs);

public sealed record SignPoint(double X, double Y);

public sealed record SignRun(bool Positive, IReadOnlyList<SignPoint> Points);

public static class TimelineEngine
{
    public const double InstantMoveDistance = 3200.0;
    public const double InstantMoveShare = 0.12;
    public const string MapGranularityNote = "位置为每分钟采样点，两点间为平滑过渡动画（非真实轨迹）";

    private static readonly Dictionary<string, string> MonsterLabels = new(StringComparer.Ordinal)
    {
        ["DRAGON"] = "小龙",
        ["BARON_NASHOR"] = "大龙",
        ["RIFTHERALD"] = "峡谷先锋",
        ["HORDE"] = "虚空巢虫"
    };

    private static readonly Dictionary<string, string> DragonLabels = new(StringComparer.Ordinal)
    {
        ["FIRE_DRAGON"] = "火龙",
        ["OCEAN_DRAGON"] = "海龙",
        ["EARTH_DRAGON"] = "土龙",
        ["AIR_DRAGON"] = "风龙",
        ["HEXTECH_DRAGON"] = "海克斯龙",
        ["CHEMTECH_DRAGON"] = "化工龙",
        ["ELDER_DRAGON"] = "远古龙"
    };

    private static readonly Dictionary<string, string> TowerLabels = new(StringComparer.Ordinal)
    {
        ["OUTER_TURRET"] = "一塔",
        ["INNER_TURRET"] = "二塔",
        ["BASE_TURRET"] = "高地塔",
        ["NEXUS_TURRET"] = "门牙塔"
    };

    private static readonly Dictionary<string, string> LaneLabels = new(StringComparer.Ordinal)
    {
        ["TOP_LANE"] = "上路",
        ["MID_LANE"] = "中路",
        ["BOT_LANE"] = "下路"
    };

    public static string MonsterLabel(string? monsterType, string? subType = null)
    {
        if (string.Equals(monsterType, "DRAGON", StringComparison.Ordinal) &&
            !string.IsNullOrEmpty(subType) && DragonLabels.TryGetValue(subType, out string? dl))
            return dl;
        return !string.IsNullOrEmpty(monsterType) && MonsterLabels.TryGetValue(monsterType, out string? ml)
            ? ml : (monsterType ?? "野怪");
    }

    public static string EventTitle(MatchTimelineEvent ev) => ev.Type switch
    {
        "CHAMPION_KILL" => "击杀",
        "ELITE_MONSTER_KILL" => MonsterLabel(ev.MonsterType, ev.MonsterSubType),
        "BUILDING_KILL" => ev.BuildingType == "INHIBITOR_BUILDING"
            ? $"{LaneLabel(ev.LaneType)}水晶"
            : $"{LaneLabel(ev.LaneType)}{TowerLabel(ev.TowerType)}",
        "TURRET_PLATE_DESTROYED" => $"{LaneLabel(ev.LaneType)}镀层",
        _ => ev.Type
    };

    public static string EventDetail(MatchTimelineEvent ev)
    {
        string side = FormatUtils.TeamLabel(ev.Team);
        if (ev.Type == "CHAMPION_KILL")
            return ev.AssistCount == 0 ? $"{side} · 单杀" : $"{side} · {ev.AssistCount} 助攻";
        return side;
    }

    public static string LaneLabel(string? lane) =>
        !string.IsNullOrEmpty(lane) && LaneLabels.TryGetValue(lane, out string? l) ? l : "";

    public static string TowerLabel(string? tower) =>
        !string.IsNullOrEmpty(tower) && TowerLabels.TryGetValue(tower, out string? t) ? t : "防御塔";

    public static bool FramesHaveDamage(IReadOnlyList<MatchTimelineFrame> frames)
    {
        foreach (MatchTimelineFrame frame in frames)
        {
            for (int i = 0; i < frame.Damage.Count; i++)
                if (frame.Damage[i] > 0) return true;
            for (int i = 0; i < frame.Taken.Count; i++)
                if (frame.Taken[i] > 0) return true;
        }
        return false;
    }

    public static FramePair? FramePairAt(IReadOnlyList<MatchTimelineFrame> frames, double seconds)
    {
        if (frames.Count == 0) return null;
        double exact = Math.Max(0, seconds) / 60.0;
        int floorMin = (int)Math.Floor(exact);

        int lo = 0;
        if (floorMin >= frames[0].Minute)
        {
            int hi = frames.Count - 1;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) >> 1;
                if (frames[mid].Minute <= floorMin) lo = mid;
                else hi = mid - 1;
            }
        }

        MatchTimelineFrame left = frames[lo];
        MatchTimelineFrame right = lo + 1 < frames.Count && frames[lo + 1].Minute == left.Minute + 1
            ? frames[lo + 1]
            : left;
        double fraction = right.Minute > left.Minute ? Math.Clamp(exact - left.Minute, 0.0, 1.0) : 0.0;
        return new FramePair(left, right, fraction);
    }

    public static int InterpolatedGold(IReadOnlyList<MatchTimelineFrame> frames, double seconds, int index)
    {
        if (FramePairAt(frames, seconds) is not { } pair) return 0;
        int a = index >= 0 && index < pair.Left.Gold.Count ? pair.Left.Gold[index] : 0;
        int b = index >= 0 && index < pair.Right.Gold.Count ? pair.Right.Gold[index] : a;
        return (int)Math.Round(a + (b - a) * pair.Fraction);
    }

    public static int InterpolatedDamage(IReadOnlyList<MatchTimelineFrame> frames, double seconds, int index)
    {
        if (FramePairAt(frames, seconds) is not { } pair) return 0;
        int a = index >= 0 && index < pair.Left.Damage.Count ? pair.Left.Damage[index] : 0;
        int b = index >= 0 && index < pair.Right.Damage.Count ? pair.Right.Damage[index] : a;
        return (int)Math.Round(a + (b - a) * pair.Fraction);
    }

    public static int InterpolatedTaken(IReadOnlyList<MatchTimelineFrame> frames, double seconds, int index)
    {
        if (FramePairAt(frames, seconds) is not { } pair) return 0;
        int a = index >= 0 && index < pair.Left.Taken.Count ? pair.Left.Taken[index] : 0;
        int b = index >= 0 && index < pair.Right.Taken.Count ? pair.Right.Taken[index] : a;
        return (int)Math.Round(a + (b - a) * pair.Fraction);
    }

    public static int InterpolatedLevel(IReadOnlyList<MatchTimelineFrame> frames, double seconds, int index)
    {
        if (FramePairAt(frames, seconds) is not { } pair) return 1;
        int a = index >= 0 && index < pair.Left.Level.Count ? pair.Left.Level[index] : 1;
        int b = index >= 0 && index < pair.Right.Level.Count ? pair.Right.Level[index] : a;
        return Math.Max(1, (int)Math.Round(a + (b - a) * pair.Fraction));
    }

    /// <summary>Non-uniform easing: short walks stay linear; TP/Flash/Recall (>3200 units) snap over first 12%.</summary>
    public static double EasedFraction(double fraction, double distance)
    {
        if (fraction <= 0 || fraction >= 1) return Math.Clamp(fraction, 0, 1);
        if (distance <= InstantMoveDistance) return fraction;
        return Math.Min(1.0, fraction / InstantMoveShare);
    }

    /// <summary>
    /// Zero-allocation variant of <see cref="AnimatedPositions"/> writing 10 seat coordinates into <paramref name="destination"/>.
    /// </summary>
    public static void FillAnimatedPositions(IReadOnlyList<MatchTimelineFrame> frames, double seconds, Span<MapPoint> destination)
    {
        if (destination.Length < 10)
            throw new ArgumentException("Destination span must hold at least 10 seat positions.", nameof(destination));

        if (FramePairAt(frames, seconds) is not { } pair)
        {
            destination[..10].Fill(new MapPoint(0, 0));
            return;
        }

        IReadOnlyList<MapPoint> leftPos = pair.Left.Positions;
        IReadOnlyList<MapPoint> rightPos = pair.Right.Positions;
        for (int i = 0; i < 10; i++)
        {
            MapPoint a = i < leftPos.Count ? leftPos[i] : new MapPoint(0, 0);
            MapPoint b = i < rightPos.Count ? rightPos[i] : a;
            if (!a.IsKnown && !b.IsKnown) { destination[i] = new MapPoint(0, 0); continue; }
            if (!a.IsKnown) { destination[i] = b; continue; }
            if (!b.IsKnown) { destination[i] = a; continue; }

            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            double dist = Math.Sqrt(dx * dx + dy * dy);
            double f = EasedFraction(pair.Fraction, dist);
            destination[i] = new MapPoint(a.X + dx * f, a.Y + dy * f);
        }
    }

    /// <summary>
    /// Smoothly interpolates seat positions between per-minute samples without EVER interpolating
    /// toward an unknown (0,0) coordinate.
    /// </summary>
    public static MapPoint[] AnimatedPositions(IReadOnlyList<MatchTimelineFrame> frames, double seconds)
    {
        var result = new MapPoint[10];
        FillAnimatedPositions(frames, seconds, result);
        return result;
    }

    public static MapPoint LastKnownPositionBefore(IReadOnlyList<MatchTimelineFrame> frames, double seconds, int index)
    {
        int floorMin = (int)Math.Floor(Math.Max(0, seconds) / 60.0);
        MapPoint last = new(0, 0);
        foreach (MatchTimelineFrame frame in frames)
        {
            if (frame.Minute > floorMin) break;
            if (index >= 0 && index < frame.Positions.Count && frame.Positions[index].IsKnown)
                last = frame.Positions[index];
        }
        return last;
    }

    public static MapPoint FreezePositionWhileDead(
        IReadOnlyList<MapPoint> positions,
        IReadOnlyList<MatchTimelineFrame> frames,
        double seconds,
        int index,
        bool dead)
    {
        if (dead)
        {
            MapPoint pinned = LastKnownPositionBefore(frames, seconds, index);
            if (pinned.IsKnown) return pinned;
        }
        return index >= 0 && index < positions.Count ? positions[index] : new MapPoint(0, 0);
    }

    /// <summary>
    /// Zero-allocation variant of <see cref="PositionHistory"/> clearing and refilling <paramref name="destination"/>.
    /// </summary>
    public static void FillPositionHistory(IReadOnlyList<MatchTimelineFrame> frames, double seconds, int participantIndex, List<MapPoint> destination)
    {
        destination.Clear();
        if (participantIndex < 0) return;
        int floorMin = (int)Math.Floor(Math.Max(0, seconds) / 60.0);
        for (int i = 0; i < frames.Count; i++)
        {
            MatchTimelineFrame frame = frames[i];
            if (frame.Minute > floorMin) break;
            if (participantIndex < frame.Positions.Count)
            {
                MapPoint pt = frame.Positions[participantIndex];
                if (pt.IsKnown) destination.Add(pt);
            }
        }
    }

    public static IReadOnlyList<MapPoint> PositionHistory(IReadOnlyList<MatchTimelineFrame> frames, double seconds, int index)
    {
        var dots = new List<MapPoint>();
        FillPositionHistory(frames, seconds, index, dots);
        return dots;
    }

    public static (int BlueKills, int RedKills, ObjectiveCounts BlueObj, ObjectiveCounts RedObj, int BlueGold, int RedGold)
        SnapshotAt(MatchTimeline timeline, double seconds)
    {
        int blueKills = 0, redKills = 0;
        int bTowers = 0, rTowers = 0, bDrag = 0, rDrag = 0, bBaron = 0, rBaron = 0, bHerald = 0, rHerald = 0, bGrub = 0, rGrub = 0;
        var bDragonTypes = new List<string>();
        var rDragonTypes = new List<string>();

        foreach (MatchTimelineEvent ev in timeline.Events)
        {
            if (ev.Seconds > seconds) continue;
            if (ev.Type == "CHAMPION_KILL")
            {
                if (ev.Team == DomainConstants.TeamBlue) blueKills++;
                else if (ev.Team == DomainConstants.TeamRed) redKills++;
            }
            else if (ev.Type == "BUILDING_KILL" && ev.BuildingType == "TOWER_BUILDING")
            {
                if (ev.Team == DomainConstants.TeamBlue) bTowers++;
                else if (ev.Team == DomainConstants.TeamRed) rTowers++;
            }
            else if (ev.Type == "ELITE_MONSTER_KILL")
            {
                if (ev.Team == DomainConstants.TeamBlue)
                {
                    if (ev.MonsterType == "DRAGON") { bDrag++; if (!string.IsNullOrEmpty(ev.MonsterSubType)) bDragonTypes.Add(ev.MonsterSubType); }
                    else if (ev.MonsterType == "BARON_NASHOR") bBaron++;
                    else if (ev.MonsterType == "RIFTHERALD") bHerald++;
                    else if (ev.MonsterType == "HORDE") bGrub++;
                }
                else if (ev.Team == DomainConstants.TeamRed)
                {
                    if (ev.MonsterType == "DRAGON") { rDrag++; if (!string.IsNullOrEmpty(ev.MonsterSubType)) rDragonTypes.Add(ev.MonsterSubType); }
                    else if (ev.MonsterType == "BARON_NASHOR") rBaron++;
                    else if (ev.MonsterType == "RIFTHERALD") rHerald++;
                    else if (ev.MonsterType == "HORDE") rGrub++;
                }
            }
        }

        int blueGold = 0, redGold = 0;
        if (FramePairAt(timeline.Frames, seconds) is { } pair)
        {
            blueGold = (int)Math.Round(pair.Left.BlueGold + (pair.Right.BlueGold - pair.Left.BlueGold) * pair.Fraction);
            redGold = (int)Math.Round(pair.Left.RedGold + (pair.Right.RedGold - pair.Left.RedGold) * pair.Fraction);
        }

        return (
            blueKills,
            redKills,
            new ObjectiveCounts(bTowers, bDrag, bDragonTypes, bBaron, bHerald, bGrub),
            new ObjectiveCounts(rTowers, rDrag, rDragonTypes, rBaron, rHerald, rGrub),
            blueGold,
            redGold);
    }

    public static IReadOnlyList<SignRun> SplitBySign(IReadOnlyList<SignPoint> points, double zeroY)
    {
        if (points.Count == 0) return [];
        var runs = new List<SignRun>();
        bool currentPos = points[0].Y <= zeroY; // screen coords: smaller Y = higher (positive gold diff)
        var current = new List<SignPoint> { points[0] };

        for (int i = 1; i < points.Count; i++)
        {
            SignPoint prev = points[i - 1];
            SignPoint curr = points[i];
            bool pos = curr.Y <= zeroY;
            if (pos != currentPos)
            {
                double dy = curr.Y - prev.Y;
                double t = Math.Abs(dy) > 1e-6 ? (zeroY - prev.Y) / dy : 0.5;
                var cross = new SignPoint(prev.X + (curr.X - prev.X) * t, zeroY);
                current.Add(cross);
                runs.Add(new SignRun(currentPos, current));
                currentPos = pos;
                current = [cross, curr];
            }
            else
            {
                current.Add(curr);
            }
        }
        runs.Add(new SignRun(currentPos, current));
        return runs;
    }
}

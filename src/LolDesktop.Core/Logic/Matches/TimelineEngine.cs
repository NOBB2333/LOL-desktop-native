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

/// <summary>Inventory replayed from timeline item events: up to 6 main slots + optional trinket.</summary>
public sealed record TimelineInventory(IReadOnlyList<int> Items, int? Trinket);

public static class TimelineEngine
{
    public const double InstantMoveDistance = 3200.0;
    public const double InstantMoveShare = 0.12;
    public const string MapGranularityNote = "位置为每分钟采样点 + 击杀/野怪/推塔事件秒级坐标；阵亡者冻结在阵亡点，回城/传送不再拖拽穿图";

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

    /// <summary>
    /// Real per-frame CS (minions + jungle) linearly interpolated between adjacent real minute frames;
    /// <c>null</c> when the timeline carries no CS arrays.
    /// </summary>
    public static int? InterpolatedCs(IReadOnlyList<MatchTimelineFrame> frames, double seconds, int index)
    {
        if (FramePairAt(frames, seconds) is not { } pair) return null;
        if (pair.Left.Cs is not { } left || index < 0 || index >= left.Count) return null;
        int a = left[index];
        int b = pair.Right.Cs is { } right && index < right.Count ? Math.Max(a, right[index]) : a;
        return (int)Math.Floor(a + (b - a) * pair.Fraction);
    }

    /// <summary>Damage to champions from real frames, monotonically clamped (a cumulative stat never decreases).</summary>
    public static int InterpolatedDamage(IReadOnlyList<MatchTimelineFrame> frames, double seconds, int index)
    {
        if (FramePairAt(frames, seconds) is not { } pair) return 0;
        int a = index >= 0 && index < pair.Left.Damage.Count ? pair.Left.Damage[index] : 0;
        int b = index >= 0 && index < pair.Right.Damage.Count ? Math.Max(a, pair.Right.Damage[index]) : a;
        return (int)Math.Round(a + (b - a) * pair.Fraction);
    }

    /// <summary>Damage taken from real frames, monotonically clamped.</summary>
    public static int InterpolatedTaken(IReadOnlyList<MatchTimelineFrame> frames, double seconds, int index)
    {
        if (FramePairAt(frames, seconds) is not { } pair) return 0;
        int a = index >= 0 && index < pair.Left.Taken.Count ? pair.Left.Taken[index] : 0;
        int b = index >= 0 && index < pair.Right.Taken.Count ? Math.Max(a, pair.Right.Taken[index]) : a;
        return (int)Math.Round(a + (b - a) * pair.Fraction);
    }

    /// <summary>True only when at least one real frame carries per-player damage to buildings.</summary>
    public static bool FramesHaveBuildingDamage(IReadOnlyList<MatchTimelineFrame> frames)
    {
        foreach (MatchTimelineFrame frame in frames)
        {
            if (frame.BuildingDamage is not { } arr) continue;
            for (int i = 0; i < arr.Count; i++)
                if (arr[i] > 0) return true;
        }
        return false;
    }

    /// <summary>Real per-frame damage to buildings (monotonic interpolation); <c>null</c> when frames lack it.</summary>
    public static int? InterpolatedBuildingDamage(IReadOnlyList<MatchTimelineFrame> frames, double seconds, int index)
    {
        if (FramePairAt(frames, seconds) is not { } pair) return null;
        if (pair.Left.BuildingDamage is not { } left || index < 0 || index >= left.Count) return null;
        int a = left[index];
        int b = pair.Right.BuildingDamage is { } right && index < right.Count ? Math.Max(a, right[index]) : a;
        return (int)Math.Round(a + (b - a) * pair.Fraction);
    }

    public static int InterpolatedLevel(IReadOnlyList<MatchTimelineFrame> frames, double seconds, int index)
    {
        if (FramePairAt(frames, seconds) is not { } pair) return 1;
        int a = index >= 0 && index < pair.Left.Level.Count ? pair.Left.Level[index] : 1;
        int b = index >= 0 && index < pair.Right.Level.Count ? pair.Right.Level[index] : a;
        return Math.Max(1, (int)Math.Round(a + (b - a) * pair.Fraction));
    }

    /// <summary>
    /// Exact champion level at <paramref name="seconds"/>: a step function (never a rounded lerp) taken from the
    /// last real frame at or before the cursor, refined by <c>SKILL_LEVEL_UP</c> events (each NORMAL skill point
    /// equals one champion level) and capped by the next real frame's level.
    /// </summary>
    public static int StepLevel(MatchTimeline timeline, double seconds, int index)
    {
        IReadOnlyList<MatchTimelineFrame> frames = timeline.Frames;
        int frameLevel = 1;
        int cap = 18;
        for (int i = 0; i < frames.Count; i++)
        {
            MatchTimelineFrame f = frames[i];
            int lvl = index >= 0 && index < f.Level.Count ? f.Level[index] : 0;
            if (f.SampleSeconds <= seconds + 1e-6)
            {
                if (lvl > 0) frameLevel = lvl;
            }
            else
            {
                if (lvl > 0) cap = Math.Max(frameLevel, lvl);
                break;
            }
        }

        int pid = index + 1;
        int skillPoints = 0;
        foreach (MatchTimelineEvent ev in timeline.Events)
        {
            if (ev.Seconds > seconds) continue;
            if (ev.Type != "SKILL_LEVEL_UP" || ev.KillerId != pid) continue;
            if (string.Equals(ev.LevelUpType, "EVOLVE", StringComparison.OrdinalIgnoreCase)) continue;
            skillPoints++;
        }

        return Math.Clamp(Math.Max(frameLevel, skillPoints), 1, Math.Clamp(cap, 1, 18));
    }

    public static bool HasChampionKillEvents(IReadOnlyList<MatchTimelineEvent> events)
    {
        foreach (MatchTimelineEvent ev in events)
            if (ev.Type == "CHAMPION_KILL") return true;
        return false;
    }

    /// <summary>K / D / A replayed strictly from <c>CHAMPION_KILL</c> events with <c>Seconds &lt;= seconds</c>.</summary>
    public static (int Kills, int Deaths, int Assists) KdaAt(IReadOnlyList<MatchTimelineEvent> events, int participantId, double seconds)
    {
        int k = 0, d = 0, a = 0;
        if (participantId <= 0) return (0, 0, 0);
        foreach (MatchTimelineEvent ev in events)
        {
            if (ev.Seconds > seconds || ev.Type != "CHAMPION_KILL") continue;
            if (ev.KillerId == participantId && ev.VictimId != participantId) k++;
            if (ev.VictimId == participantId) d++;
            for (int i = 0; i < ev.AssistIds.Count; i++)
            {
                if (ev.AssistIds[i] == participantId) { a++; break; }
            }
        }
        return (k, d, a);
    }

    /// <summary>Turret takedowns replayed from <c>BUILDING_KILL</c> (TOWER_BUILDING) events up to the cursor.</summary>
    public static (int Kills, int Assists) TowerTakedownsAt(IReadOnlyList<MatchTimelineEvent> events, int participantId, double seconds)
    {
        int kills = 0, assists = 0;
        if (participantId <= 0) return (0, 0);
        foreach (MatchTimelineEvent ev in events)
        {
            if (ev.Seconds > seconds || ev.Type != "BUILDING_KILL" || ev.BuildingType != "TOWER_BUILDING") continue;
            if (ev.KillerId == participantId) { kills++; continue; }
            for (int i = 0; i < ev.AssistIds.Count; i++)
            {
                if (ev.AssistIds[i] == participantId) { assists++; break; }
            }
        }
        return (kills, assists);
    }

    /// <summary>Trinket item ids (yellow / red / blue trinkets, scarecrow, ARAM poro-snax).</summary>
    public static readonly IReadOnlySet<int> TrinketItemIds = new HashSet<int> { 3340, 3363, 3364, 3330, 2052 };

    /// <summary>Stackable consumables that occupy one inventory slot however many are held.</summary>
    public static readonly IReadOnlySet<int> StackableItemIds = new HashSet<int>
    {
        2003, 2010, 2031, 2033, 2055, 2138, 2139, 2140, 2150, 2151, 2152, 2047, 2419
    };

    private static bool IsItemEvent(string type) =>
        type is "ITEM_PURCHASED" or "ITEM_SOLD" or "ITEM_UNDO" or "ITEM_DESTROYED";

    public static bool ParticipantHasItemEvents(IReadOnlyList<MatchTimelineEvent> events, int participantId)
    {
        foreach (MatchTimelineEvent ev in events)
            if (ev.KillerId == participantId && IsItemEvent(ev.Type)) return true;
        return false;
    }

    /// <summary>
    /// Replays the real inventory at <paramref name="seconds"/> from <c>ITEM_PURCHASED</c> / <c>ITEM_SOLD</c> /
    /// <c>ITEM_DESTROYED</c> / <c>ITEM_UNDO</c> events. Undoing a purchase restores the components that the
    /// purchase consumed (the same-second <c>ITEM_DESTROYED</c> events). Stackable consumables collapse to one slot,
    /// trinkets live in their own slot. Returns <c>null</c> when this participant has no item events at all
    /// (e.g. Tencent LCU-only timelines), so callers can fall back honestly to labeled final items.
    /// </summary>
    public static TimelineInventory? InventoryAt(IReadOnlyList<MatchTimelineEvent> events, int participantId, double seconds)
    {
        if (participantId <= 0 || !ParticipantHasItemEvents(events, participantId)) return null;

        var bag = new List<int>(8);
        int? trinket = null;
        var purchases = new List<PurchaseRecord>();
        var looseDestroys = new List<(int Seconds, int ItemId)>();

        foreach (MatchTimelineEvent ev in events)
        {
            if (ev.KillerId != participantId || !IsItemEvent(ev.Type) || ev.Seconds > seconds) continue;
            int id = ev.ItemId ?? 0;
            switch (ev.Type)
            {
                case "ITEM_PURCHASED" when id > 0:
                {
                    var record = new PurchaseRecord(id, ev.Seconds, trinket);
                    if (TrinketItemIds.Contains(id)) trinket = id;
                    else bag.Add(id);
                    // Components destroyed in the same second just before the purchase were consumed by it.
                    for (int i = looseDestroys.Count - 1; i >= 0; i--)
                    {
                        if (Math.Abs(looseDestroys[i].Seconds - ev.Seconds) <= 1)
                        {
                            record.Consumed.Add(looseDestroys[i].ItemId);
                            looseDestroys.RemoveAt(i);
                        }
                    }
                    looseDestroys.Clear();
                    purchases.Add(record);
                    break;
                }
                case "ITEM_DESTROYED" when id > 0:
                {
                    bool removed;
                    if (trinket == id) { trinket = null; removed = true; }
                    else removed = bag.Remove(id);
                    if (!removed) break;
                    if (purchases.Count > 0 && Math.Abs(purchases[^1].Seconds - ev.Seconds) <= 1 &&
                        !TrinketItemIds.Contains(purchases[^1].ItemId))
                        purchases[^1].Consumed.Add(id);
                    else
                        looseDestroys.Add((ev.Seconds, id));
                    break;
                }
                case "ITEM_SOLD" when id > 0:
                    if (trinket == id) trinket = null;
                    else bag.Remove(id);
                    break;
                case "ITEM_UNDO":
                {
                    if (ev.BeforeItemId is { } before and > 0)
                    {
                        int pi = purchases.FindLastIndex(p => p.ItemId == before);
                        if (TrinketItemIds.Contains(before))
                        {
                            if (trinket == before) trinket = pi >= 0 ? purchases[pi].PreviousTrinket : null;
                        }
                        else
                        {
                            bag.Remove(before);
                        }
                        if (pi >= 0)
                        {
                            bag.AddRange(purchases[pi].Consumed);
                            purchases.RemoveAt(pi);
                        }
                    }
                    if (ev.AfterItemId is { } after and > 0)
                    {
                        if (TrinketItemIds.Contains(after)) trinket = after;
                        else bag.Add(after);
                    }
                    break;
                }
            }
        }

        var items = new List<int>(6);
        foreach (int id in bag)
        {
            if (StackableItemIds.Contains(id) && items.Contains(id)) continue;
            items.Add(id);
        }
        if (items.Count > 6) items = items.GetRange(items.Count - 6, 6);
        return new TimelineInventory(items, trinket);
    }

    private sealed class PurchaseRecord(int itemId, int seconds, int? previousTrinket)
    {
        public int ItemId { get; } = itemId;
        public int Seconds { get; } = seconds;
        public int? PreviousTrinket { get; } = previousTrinket;
        public List<int> Consumed { get; } = [];
    }

    /// <summary>
    /// Legacy easing kept for API compatibility. The minimap no longer uses it: snapping any &gt;3200-unit move over
    /// the first 12% of a 60-second gap made champions fly across walls at 1000+ u/s (the "map drift" bug).
    /// Position interpolation now goes through <see cref="MinimapMotion.Interpolate"/>.
    /// </summary>
    public static double EasedFraction(double fraction, double distance)
    {
        if (fraction <= 0 || fraction >= 1) return Math.Clamp(fraction, 0, 1);
        if (distance <= InstantMoveDistance) return fraction;
        return Math.Min(1.0, fraction / InstantMoveShare);
    }

    /// <summary>
    /// Zero-allocation variant of <see cref="AnimatedPositions"/> writing 10 seat coordinates into <paramref name="destination"/>.
    /// Frame-only (no event anchors / dead intervals); the minimap uses <see cref="PositionTrack"/> instead.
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
        double ta = pair.Left.Minute * 60.0;
        double tb = pair.Right.Minute * 60.0;
        double t = ta + (tb - ta) * pair.Fraction;
        for (int i = 0; i < 10; i++)
        {
            MapPoint a = i < leftPos.Count ? leftPos[i] : new MapPoint(0, 0);
            MapPoint b = i < rightPos.Count ? rightPos[i] : a;
            int team = i < 5 ? DomainConstants.TeamBlue : DomainConstants.TeamRed;
            destination[i] = MinimapMotion.Interpolate(a, ta, b, tb, t, team);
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

/// <summary>
/// First-principles champion movement model between two known samples (minute frames or event anchors).
/// Riot only gives 60-second position samples, so the in-between path is unknown; the model picks the most
/// plausible honest motion instead of dragging markers across walls:
/// <list type="bullet">
/// <item>Short / walkable moves: constant-speed linear motion.</item>
/// <item>Leaving base: wait in fountain, then walk out at champion speed so the marker arrives exactly on time.</item>
/// <item>Recall into base: hold the last field position, then snap into the fountain (no 60-second slide).</item>
/// <item>Long cross-map jumps reachable via base: hold → recall snap to fountain → walk out to the next sample.</item>
/// <item>Physically impossible speeds (TP / respawn / revive): hold, then snap at the midpoint.</item>
/// </list>
/// Never interpolates toward an unknown (0,0) endpoint.
/// </summary>
public static class MinimapMotion
{
    /// <summary>Typical champion move speed with boots (map units / second).</summary>
    public const double WalkSpeed = 360.0;
    /// <summary>Anything faster than this between two samples cannot be walked (TP, recall, respawn, revive).</summary>
    public const double MaxPlausibleSpeed = 950.0;
    /// <summary>Straight-line jumps longer than this are candidates for a recall + walk-out path.</summary>
    public const double RecallJumpDistance = 4800.0;
    public const double RecallChannelSeconds = 8.0;
    /// <summary>Moves into / out of the fountain shorter than this are treated as plain walking.</summary>
    public const double BaseMoveDistance = 3200.0;

    public static readonly MapPoint BlueFountain = new(400, 420);
    public static readonly MapPoint RedFountain = new(14320, 14390);

    public static bool IsInFountain(MapPoint p) => p.IsKnown && (p.X + p.Y < 2800 || p.X + p.Y > 26800);

    public static MapPoint FountainOf(int team) => team == DomainConstants.TeamRed ? RedFountain : BlueFountain;

    public static double Distance(MapPoint a, MapPoint b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static MapPoint Lerp(MapPoint a, MapPoint b, double f)
    {
        f = Math.Clamp(f, 0.0, 1.0);
        return new MapPoint(a.X + (b.X - a.X) * f, a.Y + (b.Y - a.Y) * f);
    }

    public static MapPoint Interpolate(MapPoint a, double ta, MapPoint b, double tb, double t, int team)
    {
        if (!a.IsKnown && !b.IsKnown) return new MapPoint(0, 0);
        if (!a.IsKnown) return b;
        if (!b.IsKnown) return a;
        if (t <= ta) return a;
        if (t >= tb) return b;

        double dt = tb - ta;
        double d = Distance(a, b);
        if (d < 1.0) return a;

        bool aBase = IsInFountain(a);
        bool bBase = IsInFountain(b);

        // Leaving base (game start, after recall or respawn): wait in fountain, then walk out and arrive on time.
        if (aBase && !bBase && d > BaseMoveDistance)
        {
            double depart = tb - d / WalkSpeed;
            if (depart > ta)
                return t < depart ? a : Lerp(a, b, (t - depart) / (tb - depart));
            return Lerp(a, b, (t - ta) / dt);
        }

        // Recalled into base: hold the field position, then snap into fountain (never slide for 60s).
        if (bBase && !aBase && d > BaseMoveDistance)
            return t < ta + dt * 0.5 ? a : b;

        // Long cross-map jump that fits "recall → walk out from own fountain": hold, snap home, walk out.
        if (d > RecallJumpDistance)
        {
            MapPoint fountain = FountainOf(team);
            double fromBase = Distance(fountain, b);
            double walkFromBase = fromBase / WalkSpeed;
            if (fromBase < d && walkFromBase + RecallChannelSeconds <= dt)
            {
                double tBase = tb - walkFromBase;
                return t < tBase ? a : Lerp(fountain, b, (t - tBase) / Math.Max(1e-6, walkFromBase));
            }
        }

        // Teleport / flash chains / revives: impossible to walk → hold then snap at midpoint.
        if (d / dt > MaxPlausibleSpeed)
            return t < ta + dt * 0.5 ? a : b;

        return Lerp(a, b, (t - ta) / dt);
    }
}

/// <summary>Dead interval <c>[Start, End)</c> in seconds with the frozen death position.</summary>
public readonly record struct DeadSpan(double Start, double End, MapPoint Position);

/// <summary>
/// Per-seat minimap position track built once per <see cref="MatchTimeline"/> from:
/// real minute-frame samples, exact second-precision event coordinates (victim death spot; killer near
/// CHAMPION_KILL / ELITE_MONSTER_KILL / BUILDING_KILL), dead intervals (<see cref="TimelineRespawnEstimator"/>,
/// corrected by real frames that prove a player already respawned) and fountain respawn anchors.
/// While dead a player is frozen at the death spot (Riot frames also report the corpse there); on respawn
/// the marker restarts from its own fountain — it never slides from the corpse across the map.
/// </summary>
public sealed class PositionTrack
{
    /// <summary>A killer is anchored at most this far from the victim's exact kill coordinate (toward its own path).</summary>
    public const double KillerAnchorReach = 500.0;
    /// <summary>Speed used to reject event anchors that the killer could not have reached (global ults, long executes).</summary>
    public const double AnchorReachSpeed = 575.0;
    public const double AnchorReachSlack = 1500.0;
    /// <summary>A real frame this far from the corpse inside an estimated dead window proves the player already respawned.</summary>
    public const double AliveEvidenceDistance = 1500.0;

    private enum AnchorKind { Start = 0, Respawn = 1, Event = 2, Frame = 3, Death = 4 }

    private readonly record struct Anchor(double T, MapPoint P, AnchorKind Kind);

    private readonly Anchor[][] _anchors = new Anchor[10][];
    private readonly DeadSpan[][] _dead = new DeadSpan[10][];
    private readonly int[] _teams = new int[10];

    public MatchTimeline Timeline { get; }

    private PositionTrack(MatchTimeline timeline) => Timeline = timeline;

    public static PositionTrack Build(MatchTimeline timeline)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        var track = new PositionTrack(timeline);
        for (int seat = 0; seat < 10; seat++)
            track.BuildSeat(seat);
        return track;
    }

    public IReadOnlyList<DeadSpan> DeadSpans(int seatIndex) =>
        seatIndex is >= 0 and < 10 ? _dead[seatIndex] : [];

    public bool IsDeadAt(int seatIndex, double seconds)
    {
        if (seatIndex is < 0 or >= 10) return false;
        foreach (DeadSpan s in _dead[seatIndex])
            if (s.Start <= seconds && seconds < s.End) return true;
        return false;
    }

    public MapPoint PositionAt(int seatIndex, double seconds) => PositionAt(seatIndex, seconds, out _, out _);

    public MapPoint PositionAt(int seatIndex, double seconds, out bool dead, out double respawnInSeconds)
    {
        dead = false;
        respawnInSeconds = 0;
        if (seatIndex is < 0 or >= 10) return new MapPoint(0, 0);

        Anchor[] arr = _anchors[seatIndex];
        foreach (DeadSpan s in _dead[seatIndex])
        {
            if (s.Start <= seconds && seconds < s.End)
            {
                dead = true;
                respawnInSeconds = s.End - seconds;
                return s.Position.IsKnown ? s.Position : LastAnchorAtOrBefore(arr, s.Start);
            }
        }

        if (arr.Length == 0) return new MapPoint(0, 0);
        int lo = -1, l = 0, h = arr.Length - 1;
        while (l <= h)
        {
            int m = (l + h) >> 1;
            if (arr[m].T <= seconds) { lo = m; l = m + 1; }
            else h = m - 1;
        }
        if (lo < 0) return arr[0].P;
        if (lo == arr.Length - 1) return arr[lo].P;
        Anchor a = arr[lo];
        Anchor b = arr[lo + 1];
        return MinimapMotion.Interpolate(a.P, a.T, b.P, b.T, seconds, _teams[seatIndex]);
    }

    /// <summary>Zero-allocation fill of all 10 seats (positions, dead flags, estimated respawn countdowns).</summary>
    public void Fill(double seconds, Span<MapPoint> positions, Span<bool> dead, Span<double> respawnIn)
    {
        if (positions.Length < 10 || dead.Length < 10 || respawnIn.Length < 10)
            throw new ArgumentException("Destination spans must hold at least 10 seats.");
        for (int i = 0; i < 10; i++)
        {
            positions[i] = PositionAt(i, seconds, out bool d, out double r);
            dead[i] = d;
            respawnIn[i] = r;
        }
    }

    private static MapPoint LastAnchorAtOrBefore(Anchor[] arr, double t)
    {
        MapPoint last = new(0, 0);
        foreach (Anchor a in arr)
        {
            if (a.T > t) break;
            if (a.P.IsKnown) last = a.P;
        }
        return last;
    }

    private static MapPoint InterpolateAnchors(List<Anchor> sorted, double t, int team)
    {
        if (sorted.Count == 0) return new MapPoint(0, 0);
        if (t <= sorted[0].T) return sorted[0].P;
        for (int i = 1; i < sorted.Count; i++)
        {
            if (sorted[i].T >= t)
                return MinimapMotion.Interpolate(sorted[i - 1].P, sorted[i - 1].T, sorted[i].P, sorted[i].T, t, team);
        }
        return sorted[^1].P;
    }

    private void BuildSeat(int seat)
    {
        int pid = seat + 1;
        int team = 0;
        foreach (MatchTimelineParticipant p in Timeline.Participants)
        {
            if (p.ParticipantId == pid) { team = p.Team; break; }
        }
        if (team is not (DomainConstants.TeamBlue or DomainConstants.TeamRed))
            team = pid <= 5 ? DomainConstants.TeamBlue : DomainConstants.TeamRed;
        _teams[seat] = team;
        MapPoint fountain = MinimapMotion.FountainOf(team);

        // 1. Real minute-frame samples (exact frame timestamp when known).
        var frameAnchors = new List<Anchor>();
        foreach (MatchTimelineFrame f in Timeline.Frames)
        {
            if (seat < f.Positions.Count && f.Positions[seat] is { IsKnown: true } pos)
                frameAnchors.Add(new Anchor(f.SampleSeconds, pos, AnchorKind.Frame));
        }
        frameAnchors.Sort((x, y) => x.T.CompareTo(y.T));

        // 2. Dead intervals from CHAMPION_KILL victims (estimated respawn, corrected by real frame evidence).
        var spans = new List<DeadSpan>();
        foreach (MatchTimelineEvent ev in Timeline.Events.Where(e => e.Type == "CHAMPION_KILL" && e.VictimId == pid).OrderBy(e => e.Seconds))
        {
            double start = ev.Seconds;
            if (spans.Count > 0)
            {
                if (start <= spans[^1].Start) continue; // duplicate death at the same second
                if (spans[^1].End > start) spans[^1] = spans[^1] with { End = start };
            }

            MapPoint deathPos = ev.HasPosition
                ? new MapPoint(ev.PosX, ev.PosY)
                : InterpolateAnchors(frameAnchors, start, team);
            int level = TimelineRespawnEstimator.LevelAt(Timeline, pid, (long)(start * 1000));
            double end = start + TimelineRespawnEstimator.EstimateRespawnSeconds(level, start / 60.0);

            if (deathPos.IsKnown)
            {
                foreach (Anchor fa in frameAnchors)
                {
                    if (fa.T <= start || fa.T >= end) continue;
                    if (MinimapMotion.Distance(fa.P, deathPos) <= AliveEvidenceDistance) continue;
                    double walk = MinimapMotion.IsInFountain(fa.P) ? 0 : MinimapMotion.Distance(fountain, fa.P) / MinimapMotion.WalkSpeed;
                    end = Math.Clamp(fa.T - walk, start + 1, end);
                    break;
                }
            }
            spans.Add(new DeadSpan(start, Math.Max(start + 1, end), deathPos));
        }
        _dead[seat] = [.. spans];

        bool InDead(double t)
        {
            foreach (DeadSpan s in spans)
                if (s.Start <= t && t < s.End) return true;
            return false;
        }

        // 3. Base anchors: fountain start, alive frames, death spots, fountain respawns.
        var anchors = new List<Anchor>();
        if (frameAnchors.Count > 0)
        {
            anchors.Add(new Anchor(0, fountain, AnchorKind.Start));
            foreach (Anchor fa in frameAnchors)
                if (!InDead(fa.T)) anchors.Add(fa);
            foreach (DeadSpan s in spans)
            {
                if (s.Position.IsKnown) anchors.Add(new Anchor(s.Start, s.Position, AnchorKind.Death));
                anchors.Add(new Anchor(s.End, fountain, AnchorKind.Respawn));
            }
        }
        anchors.Sort((x, y) => x.T.CompareTo(y.T));

        // 4. Exact event anchors for the acting participant (killer / objective taker), validated for reachability.
        if (anchors.Count > 0)
        {
            var eventAnchors = new List<Anchor>();
            foreach (MatchTimelineEvent ev in Timeline.Events)
            {
                if (!ev.HasPosition || ev.KillerId != pid) continue;
                if (ev.Type is not ("CHAMPION_KILL" or "ELITE_MONSTER_KILL" or "BUILDING_KILL")) continue;
                if (ev.Type == "CHAMPION_KILL" && ev.VictimId == pid) continue;
                double t = ev.Seconds;
                if (InDead(t)) continue;

                var evPos = new MapPoint(ev.PosX, ev.PosY);
                if (!IsReachable(anchors, t, evPos)) continue;

                MapPoint baseline = InterpolateAnchors(anchors, t, team);
                MapPoint anchorPos = evPos;
                double dd = baseline.IsKnown ? MinimapMotion.Distance(evPos, baseline) : 0;
                if (dd > 1.0)
                {
                    double reach = Math.Min(KillerAnchorReach, dd) / dd;
                    anchorPos = new MapPoint(evPos.X + (baseline.X - evPos.X) * reach, evPos.Y + (baseline.Y - evPos.Y) * reach);
                }
                eventAnchors.Add(new Anchor(t, anchorPos, AnchorKind.Event));
            }
            anchors.AddRange(eventAnchors);
        }

        // 5. Sort and collapse near-simultaneous anchors, keeping the most authoritative one.
        anchors.Sort((x, y) => x.T != y.T ? x.T.CompareTo(y.T) : ((int)y.Kind).CompareTo((int)x.Kind));
        var merged = new List<Anchor>(anchors.Count);
        foreach (Anchor a in anchors)
        {
            if (merged.Count > 0 && Math.Abs(a.T - merged[^1].T) < 0.25)
            {
                if (a.Kind > merged[^1].Kind) merged[^1] = a;
                continue;
            }
            merged.Add(a);
        }
        _anchors[seat] = [.. merged];
    }

    private static bool IsReachable(List<Anchor> sortedBase, double t, MapPoint p)
    {
        Anchor? prev = null, next = null;
        foreach (Anchor a in sortedBase)
        {
            if (a.T <= t) prev = a;
            else { next = a; break; }
        }
        if (prev is { } pa && pa.Kind != AnchorKind.Start &&
            MinimapMotion.Distance(pa.P, p) > AnchorReachSpeed * (t - pa.T) + AnchorReachSlack)
            return false;
        if (next is { } na &&
            MinimapMotion.Distance(p, na.P) > AnchorReachSpeed * (na.T - t) + AnchorReachSlack)
            return false;
        return true;
    }
}

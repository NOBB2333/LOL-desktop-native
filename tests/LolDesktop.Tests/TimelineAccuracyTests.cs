using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Matches;
using LolDesktop.Services;
using Xunit;

namespace LolDesktop.Tests;

/// <summary>
/// Accuracy regressions for the spectate HUD + minimap (real-game bug reports:
/// "stats are guessed" and "champions drift all over the map").
/// </summary>
public sealed class TimelineAccuracyTests
{
    private static readonly MapPoint Unknown = new(0, 0);

    private static MatchTimelineFrame Frame(
        int minute,
        Func<int, MapPoint> pos,
        int[]? level = null,
        int[]? damage = null,
        int[]? cs = null,
        int[]? gold = null) =>
        new(minute, 0, 0, 0, 0, 0,
            gold ?? new int[10],
            level ?? Enumerable.Repeat(Math.Min(18, minute + 1), 10).ToArray(),
            damage ?? new int[10],
            new int[10],
            Enumerable.Range(0, 10).Select(pos).ToArray(),
            Cs: cs);

    private static MatchTimeline Timeline(IReadOnlyList<MatchTimelineFrame> frames, IReadOnlyList<MatchTimelineEvent> events, int duration = 1800) =>
        new(1, duration,
            Enumerable.Range(1, 10).Select(pid => new MatchTimelineParticipant(pid, pid <= 5 ? DomainConstants.TeamBlue : DomainConstants.TeamRed, 100 + pid)).ToList(),
            frames,
            events.OrderBy(e => e.Seconds).ToList());

    private static MatchTimelineEvent Kill(int seconds, int killer, int victim, double x, double y, params int[] assists) =>
        new("CHAMPION_KILL", seconds, killer <= 5 ? DomainConstants.TeamBlue : DomainConstants.TeamRed, killer, victim,
            assists.Length, assists, 0, 0, x, y);

    private static MatchTimelineEvent Item(string type, int seconds, int pid, int itemId = 0, int? before = null, int? after = null) =>
        new(type, seconds, pid <= 5 ? DomainConstants.TeamBlue : DomainConstants.TeamRed, pid, 0, 0, [], 0, 0, 0, 0,
            ItemId: itemId > 0 ? itemId : null, BeforeItemId: before, AfterItemId: after);

    private static double Dist(MapPoint a, MapPoint b) => MinimapMotion.Distance(a, b);

    // ───────────────────────── Minimap: dead players never drift ─────────────────────────

    [Fact]
    public void PositionTrack_DeadPlayer_IsFrozenAtExactDeathSpot_ThenRestartsFromOwnFountain()
    {
        // Seat 1 (blue) walks (7000,7000) -> dies at 330s at (8000,8000) [lvl 6 => 12s respawn] -> alive at (3000,3000) @ 6:00.
        var frames = new List<MatchTimelineFrame>
        {
            Frame(5, i => i == 0 ? new MapPoint(7000, 7000) : new MapPoint(7400, 7400), level: Enumerable.Repeat(6, 10).ToArray()),
            Frame(6, i => i == 0 ? new MapPoint(3000, 3000) : new MapPoint(7400, 7400), level: Enumerable.Repeat(6, 10).ToArray())
        };
        var tl = Timeline(frames, [Kill(330, 6, 1, 8000, 8000)]);
        var track = PositionTrack.Build(tl);

        DeadSpan span = Assert.Single(track.DeadSpans(0));
        Assert.Equal(330, span.Start);
        Assert.Equal(342, span.End, 3);

        foreach (double t in new[] { 330.0, 331, 336, 341.9 })
        {
            MapPoint p = track.PositionAt(0, t, out bool dead, out double respawn);
            Assert.True(dead);
            Assert.True(respawn > 0);
            Assert.Equal(8000, p.X);
            Assert.Equal(8000, p.Y);
        }

        // Before death: walking along its own path INTO the exact death spot (arrives at 330s).
        MapPoint before = track.PositionAt(0, 329, out bool deadBefore, out _);
        Assert.False(deadBefore);
        Assert.True(Dist(before, new MapPoint(8000, 8000)) < 60);

        // Right after respawn: in own (blue) fountain — never somewhere between corpse and the next frame.
        MapPoint respawned = track.PositionAt(0, 343, out bool deadAfter, out _);
        Assert.False(deadAfter);
        Assert.True(Dist(respawned, MinimapMotion.BlueFountain) < 1);
        Assert.True(Dist(track.PositionAt(0, 360), new MapPoint(3000, 3000)) < 1);
    }

    [Fact]
    public void PositionTrack_CorpseFrameInsideDeadWindow_DoesNotDragTheBody()
    {
        // Riot frames report the corpse at the death spot while dead (verified on 83/83 real Tencent samples).
        var frames = new List<MatchTimelineFrame>
        {
            Frame(3, i => i == 2 ? new MapPoint(6500, 7800) : new MapPoint(7400, 7400), level: Enumerable.Repeat(4, 10).ToArray()),
            Frame(4, i => i == 2 ? new MapPoint(6715, 7931) : new MapPoint(7400, 7400), level: Enumerable.Repeat(4, 10).ToArray()),
            Frame(5, i => i == 2 ? new MapPoint(1800, 11500) : new MapPoint(7400, 7400), level: Enumerable.Repeat(5, 10).ToArray())
        };
        var tl = Timeline(frames, [Kill(236, 8, 3, 6715, 7931)]); // lvl 4 => 8s => dead until 244
        var track = PositionTrack.Build(tl);

        MapPoint atFrame = track.PositionAt(2, 240, out bool dead, out _);
        Assert.True(dead);
        Assert.Equal(new MapPoint(6715, 7931), atFrame);
        // After respawn the player starts from the blue fountain, not from the corpse.
        MapPoint afterRespawn = track.PositionAt(2, 246);
        Assert.True(Dist(afterRespawn, MinimapMotion.BlueFountain) < 1);
    }

    [Fact]
    public void PositionTrack_RealFrameAwayFromCorpse_ProvesEarlyRespawn()
    {
        // lvl 18 death at 24:10 => estimate ~56.7s, but the 25:00 frame already shows the player in fountain.
        var frames = new List<MatchTimelineFrame>
        {
            Frame(24, i => new MapPoint(8000, 8000), level: Enumerable.Repeat(18, 10).ToArray()),
            Frame(25, i => i == 0 ? new MapPoint(1000, 1000) : new MapPoint(8000, 8000), level: Enumerable.Repeat(18, 10).ToArray())
        };
        var tl = Timeline(frames, [Kill(1450, 7, 1, 8200, 8100)]);
        var track = PositionTrack.Build(tl);

        Assert.True(track.IsDeadAt(0, 1499));
        Assert.False(track.IsDeadAt(0, 1502));
        Assert.True(track.DeadSpans(0)[0].End <= 1500);
    }

    [Fact]
    public void PositionTrack_NeverReturnsUnknownZeroForKnownSeats_AndSeatsWithoutFramesStayHidden()
    {
        var frames = new List<MatchTimelineFrame>
        {
            Frame(1, i => i == 9 ? Unknown : new MapPoint(5000 + i * 10, 5000)),
            Frame(2, i => i == 9 ? Unknown : new MapPoint(5600 + i * 10, 5600))
        };
        var tl = Timeline(frames, []);
        var track = PositionTrack.Build(tl);
        for (double t = 0; t <= 200; t += 7.5)
        {
            for (int seat = 0; seat < 9; seat++)
                Assert.True(track.PositionAt(seat, t).IsKnown);
            Assert.False(track.PositionAt(9, t).IsKnown);
        }
    }

    // ───────────────────────── Minimap: recall / TP guard ─────────────────────────

    [Fact]
    public void MinimapMotion_RecallIntoFountain_HoldsThenSnaps_NeverSlidesAcrossMap()
    {
        var lane = new MapPoint(12000, 2500);
        var home = new MapPoint(600, 600);
        for (double t = 600; t < 630; t += 2)
            Assert.Equal(lane, MinimapMotion.Interpolate(lane, 600, home, 660, t, DomainConstants.TeamBlue));
        for (double t = 630; t <= 660; t += 2)
            Assert.Equal(home, MinimapMotion.Interpolate(lane, 600, home, 660, t, DomainConstants.TeamBlue));
    }

    [Fact]
    public void MinimapMotion_LeavingBase_WaitsInFountainThenWalksAtChampionSpeed()
    {
        var home = new MapPoint(500, 500);
        var lane = new MapPoint(5000, 5000);
        double d = Dist(home, lane);
        double depart = 60 - d / MinimapMotion.WalkSpeed;

        Assert.Equal(home, MinimapMotion.Interpolate(home, 0, lane, 60, depart - 1, DomainConstants.TeamBlue));
        MapPoint half = MinimapMotion.Interpolate(home, 0, lane, 60, (depart + 60) / 2, DomainConstants.TeamBlue);
        Assert.Equal(2750, half.X, 3);
        Assert.Equal(lane, MinimapMotion.Interpolate(home, 0, lane, 60, 60, DomainConstants.TeamBlue));
    }

    [Fact]
    public void MinimapMotion_CrossMapJump_GoesViaRecallInsteadOfCuttingThroughWalls()
    {
        var top = new MapPoint(1500, 11000);
        var bot = new MapPoint(11000, 1500);
        var straightMid = new MapPoint(6250, 6250);

        MapPoint early = MinimapMotion.Interpolate(top, 600, bot, 660, 620, DomainConstants.TeamBlue);
        Assert.Equal(top, early);
        MapPoint late = MinimapMotion.Interpolate(top, 600, bot, 660, 645, DomainConstants.TeamBlue);
        Assert.True(Dist(late, straightMid) > 3000, $"marker cut straight through the map: {late}");
        // It is on the fountain -> bot walking segment.
        double viaBase = Dist(MinimapMotion.BlueFountain, late) + Dist(late, bot);
        Assert.Equal(Dist(MinimapMotion.BlueFountain, bot), viaBase, 1);
    }

    [Fact]
    public void MinimapMotion_ImpossibleSpeed_SnapsAtMidpointInsteadOfFlying()
    {
        var a = new MapPoint(7000, 7000);
        var b = new MapPoint(12000, 2000);
        Assert.Equal(a, MinimapMotion.Interpolate(a, 100, b, 105, 102, DomainConstants.TeamBlue));
        Assert.Equal(b, MinimapMotion.Interpolate(a, 100, b, 105, 103, DomainConstants.TeamBlue));
        // Walkable short move stays linear.
        MapPoint mid = MinimapMotion.Interpolate(new MapPoint(7000, 7000), 0, new MapPoint(8000, 7000), 60, 30, DomainConstants.TeamBlue);
        Assert.Equal(7500, mid.X, 6);
        // Unknown endpoints are never interpolated toward (0,0).
        Assert.Equal(a, MinimapMotion.Interpolate(a, 0, Unknown, 60, 30, DomainConstants.TeamBlue));
        Assert.Equal(a, MinimapMotion.Interpolate(Unknown, 0, a, 60, 30, DomainConstants.TeamBlue));
    }

    [Fact]
    public void AnimatedPositions_NoLongerFliesAcrossMapInFirstTwelvePercent()
    {
        // Old EasedFraction snapped any >3200 move over the first 7.2s of a minute (1500+ u/s across walls).
        var frames = new List<MatchTimelineFrame>
        {
            Frame(10, i => new MapPoint(7000, 7000)),
            Frame(11, i => new MapPoint(11000, 1800))
        };
        MapPoint[] at8s = TimelineEngine.AnimatedPositions(frames, 608);
        // 6560 units in 60s is walkable => linear: after 8s only ~13% of the way.
        Assert.True(Dist(at8s[0], new MapPoint(7000, 7000)) < 1000);
    }

    // ───────────────────────── Minimap: exact event anchors ─────────────────────────

    [Fact]
    public void PositionTrack_KillerAnchoredNearExactKillCoordinate()
    {
        var frames = new List<MatchTimelineFrame>
        {
            Frame(10, i => i == 5 ? new MapPoint(9000, 9000) : new MapPoint(7400, 7400)),
            Frame(11, i => i == 5 ? new MapPoint(9200, 9200) : new MapPoint(7400, 7400))
        };
        var kill = Kill(630, 6, 2, 5000, 9900);
        var tl = Timeline(frames, [kill]);
        var track = PositionTrack.Build(tl);

        MapPoint killer = track.PositionAt(5, 630);
        Assert.True(Dist(killer, new MapPoint(5000, 9900)) <= PositionTrack.KillerAnchorReach + 1);
        // Victim is frozen exactly at the kill coordinate.
        Assert.Equal(new MapPoint(5000, 9900), track.PositionAt(1, 631));
    }

    [Fact]
    public void PositionTrack_RejectsUnreachableKillerAnchor_LikeGlobalUltimates()
    {
        var frames = new List<MatchTimelineFrame>
        {
            Frame(10, i => i == 5 ? new MapPoint(13000, 3000) : new MapPoint(7400, 7400)),
            Frame(11, i => i == 5 ? new MapPoint(13100, 3100) : new MapPoint(7400, 7400))
        };
        var tl = Timeline(frames, [Kill(605, 6, 1, 2000, 12000)]);
        var track = PositionTrack.Build(tl);

        MapPoint killer = track.PositionAt(5, 605);
        Assert.True(Dist(killer, new MapPoint(13000, 3000)) < 200);
    }

    [Fact]
    public void PositionTrack_ObjectiveKillerAnchoredAtPit()
    {
        var frames = new List<MatchTimelineFrame>
        {
            Frame(10, i => i == 1 ? new MapPoint(7000, 6000) : new MapPoint(7400, 7400)),
            Frame(11, i => i == 1 ? new MapPoint(7500, 6500) : new MapPoint(7400, 7400))
        };
        var drake = new MatchTimelineEvent("ELITE_MONSTER_KILL", 640, DomainConstants.TeamBlue, 2, 0, 0, [], 0, 0, 9866, 4410, "DRAGON", "FIRE_DRAGON");
        var track = PositionTrack.Build(Timeline(frames, [drake]));
        Assert.True(Dist(track.PositionAt(1, 640), new MapPoint(9866, 4410)) <= PositionTrack.KillerAnchorReach + 1);
    }

    // ───────────────────────── Stats: exact replay, no guesses ─────────────────────────

    [Fact]
    public void KdaAt_ReplaysOnlyKillsUpToCursor()
    {
        MatchTimelineEvent[] events =
        [
            Kill(100, 1, 6, 5000, 5000, 2),
            Kill(200, 6, 1, 5000, 5000, 7, 8),
            Kill(300, 2, 7, 5000, 5000, 1)
        ];
        Assert.Equal((1, 0, 0), TimelineEngine.KdaAt(events, 1, 150));
        Assert.Equal((1, 1, 0), TimelineEngine.KdaAt(events, 1, 250));
        Assert.Equal((1, 1, 1), TimelineEngine.KdaAt(events, 1, 300));
        Assert.Equal((0, 0, 0), TimelineEngine.KdaAt(events, 1, 99));
        Assert.Equal((1, 0, 1), TimelineEngine.KdaAt(events, 2, 1800));
        Assert.True(TimelineEngine.HasChampionKillEvents(events));
        Assert.False(TimelineEngine.HasChampionKillEvents([]));
    }

    [Fact]
    public void TowerTakedownsAt_CountsOnlyTowersDestroyedBeforeCursor()
    {
        MatchTimelineEvent[] events =
        [
            new("BUILDING_KILL", 600, DomainConstants.TeamBlue, 3, 0, 1, [4], 0, 0, 5846, 6396, BuildingType: "TOWER_BUILDING", TowerType: "OUTER_TURRET", LaneType: "MID_LANE"),
            new("BUILDING_KILL", 900, DomainConstants.TeamBlue, 4, 0, 1, [3], 0, 0, 10504, 1029, BuildingType: "TOWER_BUILDING", TowerType: "OUTER_TURRET", LaneType: "BOT_LANE"),
            new("BUILDING_KILL", 950, DomainConstants.TeamBlue, 3, 0, 0, [], 0, 0, 11598, 11667, BuildingType: "INHIBITOR_BUILDING", LaneType: "MID_LANE")
        ];
        Assert.Equal((0, 0), TimelineEngine.TowerTakedownsAt(events, 3, 300));
        Assert.Equal((1, 0), TimelineEngine.TowerTakedownsAt(events, 3, 600));
        Assert.Equal((1, 1), TimelineEngine.TowerTakedownsAt(events, 3, 1000)); // inhibitor is not a tower
    }

    [Fact]
    public void StepLevel_IsAStepFunction_RefinedBySkillUps_AndCappedByNextFrame()
    {
        var frames = new List<MatchTimelineFrame>
        {
            Frame(1, i => new MapPoint(5000, 5000), level: Enumerable.Repeat(2, 10).ToArray()),
            Frame(2, i => new MapPoint(5000, 5000), level: Enumerable.Repeat(4, 10).ToArray())
        };
        var noSkills = Timeline(frames, []);
        // Old rounded lerp reported 4 at 1:59 (2 + 2*0.98); the player is really still 2 (or 3).
        Assert.Equal(2, TimelineEngine.StepLevel(noSkills, 119, 0));
        Assert.Equal(4, TimelineEngine.StepLevel(noSkills, 120, 0));
        Assert.Equal(1, TimelineEngine.StepLevel(noSkills, 30, 0));

        MatchTimelineEvent Skill(int s, int pid) => new("SKILL_LEVEL_UP", s, 100, pid, 0, 0, [], 0, 0, 0, 0, SkillSlot: 1, LevelUpType: "NORMAL");
        var withSkills = Timeline(frames, [Skill(5, 1), Skill(50, 1), Skill(95, 1), Skill(118, 1), Skill(119, 1)]);
        Assert.Equal(3, TimelineEngine.StepLevel(withSkills, 100, 0));
        Assert.Equal(4, TimelineEngine.StepLevel(withSkills, 119, 0)); // 5 skill points but capped by next frame (4)
    }

    [Fact]
    public void FrameStats_CsInterpolatesFromRealFrames_DamageIsMonotonic()
    {
        var frames = new List<MatchTimelineFrame>
        {
            Frame(1, i => new MapPoint(5000, 5000), damage: Enumerable.Repeat(1000, 10).ToArray(), cs: Enumerable.Repeat(6, 10).ToArray()),
            Frame(2, i => new MapPoint(5000, 5000), damage: Enumerable.Repeat(800, 10).ToArray(), cs: Enumerable.Repeat(14, 10).ToArray())
        };
        Assert.Equal(10, TimelineEngine.InterpolatedCs(frames, 90, 0));
        Assert.Equal(1000, TimelineEngine.InterpolatedDamage(frames, 90, 0)); // never drops on a glitching frame
        var noCs = new List<MatchTimelineFrame> { Frame(1, i => new MapPoint(5000, 5000)) with { Cs = null } };
        Assert.Null(TimelineEngine.InterpolatedCs(noCs, 60, 0));
        Assert.False(TimelineEngine.FramesHaveBuildingDamage(frames));
        Assert.Null(TimelineEngine.InterpolatedBuildingDamage(frames, 60, 0));
    }

    [Fact]
    public void InventoryAt_ReplaysPurchasesSellsUndoDestroyAndTrinkets()
    {
        MatchTimelineEvent[] events =
        [
            Item("ITEM_PURCHASED", 10, 3, 1055),
            Item("ITEM_PURCHASED", 10, 3, 2003),
            Item("ITEM_PURCHASED", 10, 3, 2003),
            Item("ITEM_PURCHASED", 11, 3, 3340),
            Item("ITEM_PURCHASED", 400, 3, 1036),
            // Component consumed BEFORE purchase event in the same second, then undone.
            Item("ITEM_DESTROYED", 600, 3, 1036),
            Item("ITEM_PURCHASED", 600, 3, 3133),
            Item("ITEM_UNDO", 601, 3, before: 3133, after: null),
            // Re-buy with purchase-first ordering.
            Item("ITEM_PURCHASED", 700, 3, 3133),
            Item("ITEM_DESTROYED", 700, 3, 1036),
            Item("ITEM_SOLD", 800, 3, 1055),
            Item("ITEM_UNDO", 805, 3, before: null, after: 1055), // undo the sale
            Item("ITEM_SOLD", 806, 3, 1055),
            Item("ITEM_DESTROYED", 900, 3, 2003),
            Item("ITEM_DESTROYED", 901, 3, 2003),
            Item("ITEM_PURCHASED", 1000, 3, 3363),
            Item("ITEM_DESTROYED", 1000, 3, 3340)
        ];

        TimelineInventory? at20 = TimelineEngine.InventoryAt(events, 3, 20);
        Assert.NotNull(at20);
        Assert.Equal([1055, 2003], at20!.Items); // stacked potions collapse to one slot
        Assert.Equal(3340, at20.Trinket);

        Assert.Equal([1055, 2003, 3133], TimelineEngine.InventoryAt(events, 3, 600)!.Items);
        Assert.Equal([1055, 2003, 1036], TimelineEngine.InventoryAt(events, 3, 601)!.Items); // undo restores component
        Assert.Equal([1055, 2003, 3133], TimelineEngine.InventoryAt(events, 3, 700)!.Items);
        Assert.Equal([2003, 3133], TimelineEngine.InventoryAt(events, 3, 800)!.Items);
        Assert.Equal([2003, 3133, 1055], TimelineEngine.InventoryAt(events, 3, 805)!.Items);
        Assert.Equal([2003, 3133], TimelineEngine.InventoryAt(events, 3, 806)!.Items);
        Assert.Equal([3133], TimelineEngine.InventoryAt(events, 3, 901)!.Items);
        TimelineInventory end = TimelineEngine.InventoryAt(events, 3, 1800)!;
        Assert.Equal(3363, end.Trinket);

        // No item events for this participant -> null so the UI falls back to an explicitly labeled "终局装备".
        Assert.Null(TimelineEngine.InventoryAt(events, 4, 1800));
    }

    // ───────────────────────── Builder: real payload shapes ─────────────────────────

    private const string LcuGame = """
        {
          "gameDuration": 1500,
          "participants": [
            { "participantId": 1, "teamId": 100, "championId": 64 },
            { "participantId": 6, "teamId": 200, "championId": 164 }
          ]
        }
        """;

    [Fact]
    public void TimelineBuilder_SgpFramesWithDifferentMillisecondTimestamps_StillMergeDamage()
    {
        // Real LCU frame stamps (60012) never equal SGP stamps (60022): exact-ms matching silently dropped all damage.
        const string lcu = """
            { "frames": [
              { "timestamp": 0, "participantFrames": {} },
              { "timestamp": 60012, "participantFrames": {
                  "1": { "participantId": 1, "totalGold": 1200, "minionsKilled": 10, "jungleMinionsKilled": 0, "level": 2, "position": { "x": 3000, "y": 4000 } },
                  "6": { "participantId": 6, "totalGold": 1100, "minionsKilled": 9, "jungleMinionsKilled": 0, "level": 2, "position": { "x": 11000, "y": 11000 } } },
                "events": [ { "type": "CHAMPION_KILL", "timestamp": 55000, "killerId": 1, "victimId": 6, "assistingParticipantIds": [], "position": { "x": 7000, "y": 7100 } } ] },
              { "timestamp": 120031, "participantFrames": {
                  "1": { "participantId": 1, "totalGold": 1900, "level": 3, "position": { "x": 3200, "y": 4200 } },
                  "6": { "participantId": 6, "totalGold": 1500, "level": 3, "position": { "x": 11200, "y": 11200 } } },
                "events": [] }
            ] }
            """;
        const string sgp = """
            { "json": { "info": { "frames": [
              { "timestamp": 60022, "participantFrames": {
                  "1": { "participantId": 1, "damageStats": { "physicalDamageDoneToChampions": 300, "magicDamageDoneToChampions": 200, "trueDamageDoneToChampions": 55, "totalDamageTaken": 321, "totalDamageDoneToBuildings": 40 } },
                  "6": { "participantId": 6, "damageStats": { "totalDamageDoneToChampions": 222, "totalDamageTaken": 444 } } },
                "events": [
                  { "type": "CHAMPION_KILL", "timestamp": 55000, "killerId": 1, "victimId": 6, "assistingParticipantIds": [], "position": { "x": 7000, "y": 7100 } },
                  { "type": "ITEM_PURCHASED", "timestamp": 20000, "participantId": 1, "itemId": 1055 },
                  { "type": "ITEM_PURCHASED", "timestamp": 20000, "participantId": 1, "itemId": 2003 },
                  { "type": "ITEM_PURCHASED", "timestamp": 20000, "participantId": 1, "itemId": 2003 },
                  { "type": "ITEM_UNDO", "timestamp": 21000, "participantId": 1, "beforeId": 2003, "afterId": 0, "goldGain": 50 },
                  { "type": "ITEM_SOLD", "timestamp": 50000, "participantId": 6, "itemId": 1054 },
                  { "type": "ITEM_DESTROYED", "timestamp": 52000, "participantId": 6, "itemId": 2003 }
                ] },
              { "timestamp": 120040, "participantFrames": {
                  "1": { "participantId": 1, "damageStats": { "totalDamageDoneToChampions": 900, "totalDamageTaken": 700 } },
                  "6": { "participantId": 6, "damageStats": { "totalDamageDoneToChampions": 600, "totalDamageTaken": 1100 } } },
                "events": [] },
              { "timestamp": 180050, "participantFrames": {
                  "1": { "participantId": 1, "totalGold": 2500, "level": 4, "damageStats": { "totalDamageDoneToChampions": 1300 } } },
                "events": [] }
            ] } } }
            """;

        MatchTimeline tl = TimelineBuilder.ParseAndMerge(77, lcu, LcuGame, sgp);

        Assert.Equal([1, 2, 3], tl.Frames.Select(f => f.Minute));
        MatchTimelineFrame m1 = tl.Frames[0];
        Assert.Equal(555, m1.Damage[0]);   // physical + magic + true fallback
        Assert.Equal(321, m1.Taken[0]);
        Assert.Equal(222, m1.Damage[5]);
        Assert.Equal(40, m1.BuildingDamage![0]);
        Assert.Equal(60012, m1.TimestampMs); // LCU's real frame time is kept
        Assert.Equal(60.012, m1.SampleSeconds, 3);
        Assert.Equal(900, tl.Frames[1].Damage[0]);
        Assert.Equal(1300, tl.Frames[2].Damage[0]); // SGP-only minute is added, not dropped
        Assert.Equal(2500, tl.Frames[2].Gold[0]);
        Assert.True(TimelineEngine.FramesHaveDamage(tl.Frames));

        // LCU kill + SGP copy of the same kill -> exactly one; SGP item events are merged, not discarded.
        Assert.Single(tl.Events, e => e.Type == "CHAMPION_KILL");
        Assert.Equal(3, tl.Events.Count(e => e.Type == "ITEM_PURCHASED")); // both same-second potions kept
        MatchTimelineEvent undo = Assert.Single(tl.Events, e => e.Type == "ITEM_UNDO");
        Assert.Equal(1, undo.KillerId);
        Assert.Equal(2003, undo.BeforeItemId);
        Assert.Null(undo.AfterItemId);
        MatchTimelineEvent sold = Assert.Single(tl.Events, e => e.Type == "ITEM_SOLD");
        Assert.Equal(6, sold.KillerId);
        Assert.Equal(1054, sold.ItemId);
        Assert.Equal(DomainConstants.TeamRed, sold.Team);
        Assert.Single(tl.Events, e => e.Type == "ITEM_DESTROYED" && e.KillerId == 6 && e.ItemId == 2003);

        // Stable order: same-second purchases keep Riot order, then undo removes one potion.
        TimelineInventory inv = TimelineEngine.InventoryAt(tl.Events, 1, 30)!;
        Assert.Equal([1055, 2003], inv.Items);
    }

    [Fact]
    public void TimelineBuilder_TencentLcuOnlyTimeline_HasNoFrameDamage_AndNoItemReplay()
    {
        // Real Tencent LCU shape: participantFrames have NO damageStats; events are kills/objectives/buildings only.
        const string lcu = """
            { "frames": [
              { "timestamp": 60012, "participantFrames": {
                  "1": { "currentGold": 0, "dominionScore": 0, "jungleMinionsKilled": 0, "level": 1, "minionsKilled": 0, "participantId": 1, "position": { "x": 1532, "y": 11543 }, "teamScore": 0, "totalGold": 500, "xp": 0 },
                  "6": { "currentGold": 0, "dominionScore": 0, "jungleMinionsKilled": 0, "level": 1, "minionsKilled": 0, "participantId": 6, "position": { "x": 1598, "y": 12278 }, "teamScore": 0, "totalGold": 500, "xp": 0 } },
                "events": [ { "assistingParticipantIds": [], "buildingType": "", "itemId": 0, "killerId": 6, "laneType": "", "monsterSubType": "", "monsterType": "", "participantId": 0, "position": { "x": 784, "y": 10729 }, "skillSlot": 0, "teamId": 0, "timestamp": 99744, "towerType": "", "type": "CHAMPION_KILL", "victimId": 1 } ] }
            ] }
            """;
        MatchTimeline tl = TimelineBuilder.ParseAndMerge(78, lcu, LcuGame);
        Assert.False(TimelineEngine.FramesHaveDamage(tl.Frames));
        Assert.Null(tl.Frames[0].BuildingDamage);
        MatchTimelineEvent kill = Assert.Single(tl.Events);
        Assert.Null(kill.ItemId); // itemId 0 on kills is not an item
        Assert.Null(TimelineEngine.InventoryAt(tl.Events, 1, 1500));
        Assert.Equal((0, 1, 0), TimelineEngine.KdaAt(tl.Events, 1, 1500));
    }
}

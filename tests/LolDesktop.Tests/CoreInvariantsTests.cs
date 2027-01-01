using LolDesktop.Core.Domain;
using LolDesktop.Core.Fixtures;
using LolDesktop.Core.Logic;
using LolDesktop.Core.Logic.Champions;
using LolDesktop.Core.Logic.Encounters;
using LolDesktop.Core.Logic.Live;
using LolDesktop.Core.Logic.Matches;
using LolDesktop.Core.Logic.Shortcuts;
using LolDesktop.Core.Logic.Tags;
using LolDesktop.Core.Storage;
using Xunit;

namespace LolDesktop.Tests;

public sealed class CoreInvariantsTests
{
    [Fact]
    public void LineupPairing_RedSideSelf_UsesAbsoluteTeamNotRelativeSide()
    {
        // Self is on Red (200), so player.Side == "ally" yet player.Team == 200!
        var redSelfOpts = new FixturePreviewOptions(SelfSideRed: true);
        var match = FixtureDataProvider.CreateMatches(redSelfOpts)[0];
        var timeline = FixtureDataProvider.CreateTimeline(match.GameId, redSelfOpts);

        var paired = LineupPairing.PairSeatsWithPlayers(timeline.Participants, match.Participants);
        Assert.Equal(10, paired.Count);

        // Seat 1..5 are Blue (100), so they MUST pair with participants whose Team == 100 ("enemy" relative to red self)
        for (int sid = 1; sid <= 5; sid++)
            Assert.Equal(DomainConstants.TeamBlue, paired[sid].Team);
        for (int sid = 6; sid <= 10; sid++)
            Assert.Equal(DomainConstants.TeamRed, paired[sid].Team);
    }

    [Fact]
    public void LineupPairing_LegacyCacheWithoutTeam_FallsBackToRelativeSide()
    {
        var p = new MatchParticipant("p1", "Blue", null, false, 103, "Ahri", "ally", null, "MIDDLE", 1, 0, 1, 100, 100, 500, 10, true);
        Assert.True(LineupPairing.SameTeamAsSeat(p, DomainConstants.TeamBlue));
        Assert.False(LineupPairing.SameTeamAsSeat(p, DomainConstants.TeamRed));
    }

    [Fact]
    public void LineupPairing_ItemsWithSlots_PreservesEmptyMiddleSlotAndTrinket()
    {
        var items = new List<ItemSummary>
        {
            new(6655, "Luden", "", Slot: 0),
            new(3089, "Rabadon", "", Slot: 2), // slot 1 sold/empty!
            new(3364, "Oracle", "", Slot: 6)
        };
        var slots = LineupPairing.ItemsWithSlots(items, 7);
        Assert.Equal(6655, slots[0]?.Id);
        Assert.Null(slots[1]);
        Assert.Equal(3089, slots[2]?.Id);
        Assert.Equal(3364, slots[6]?.Id);
    }

    [Fact]
    public void FormatUtils_MissingTeamRatio_PrintsDash_AndCompactGoldKeepsTwoDigitDecimals()
    {
        Assert.Equal("—", FormatUtils.PercentOrDash(null));
        Assert.Equal("68%", FormatUtils.PercentOrDash(0.68));
        Assert.Equal("10.4k", FormatUtils.CompactGold(10420));
        Assert.Equal("99.5k", FormatUtils.CompactGold(99500));
        Assert.Equal("104k", FormatUtils.CompactGold(104200));
        Assert.Equal("+2.5k", FormatUtils.SignedGold(2500));
    }

    [Fact]
    public void TimelineEngine_FramesHaveDamage_DetectsStrippedFrames()
    {
        var withDmg = FixtureDataProvider.CreateTimeline(880210, new FixturePreviewOptions(FrameDamage: true));
        var noDmg = FixtureDataProvider.CreateTimeline(880210, new FixturePreviewOptions(FrameDamage: false));
        Assert.True(TimelineEngine.FramesHaveDamage(withDmg.Frames));
        Assert.False(TimelineEngine.FramesHaveDamage(noDmg.Frames));
    }

    [Fact]
    public void TimelineEngine_EasedFraction_IsLinearForShortWalkAndSnapsForInstantMove()
    {
        Assert.Equal(0.5, TimelineEngine.EasedFraction(0.5, 1200), 6);
        Assert.Equal(0.5, TimelineEngine.EasedFraction(0.5, 3200), 6);
        // Flash/TP (>3200) completes over first 12%
        Assert.Equal(1.0, TimelineEngine.EasedFraction(0.20, 5000), 6);
        Assert.Equal(0.5, TimelineEngine.EasedFraction(0.06, 5000), 6);
    }

    [Fact]
    public void TimelineEngine_AnimatedPositions_NeverInterpolatesTowardUnknownZero()
    {
        var pts1 = Enumerable.Range(0, 10).Select(i => i == 0 ? new MapPoint(5000, 6000) : new MapPoint(1000, 1000)).ToArray();
        var pts2 = Enumerable.Range(0, 10).Select(i => i == 0 ? new MapPoint(0, 0) : new MapPoint(2000, 2000)).ToArray();
        var frames = new List<MatchTimelineFrame>
        {
            new(1, 1000, 1000, 0, 10, 10, new int[10], new int[10], new int[10], new int[10], pts1),
            new(2, 2000, 2000, 0, 20, 20, new int[10], new int[10], new int[10], new int[10], pts2)
        };

        MapPoint[] mid = TimelineEngine.AnimatedPositions(frames, 90);
        // Unknown endpoint MUST hold known point (5000, 6000) — never drift toward (0,0)!
        Assert.Equal(5000, mid[0].X);
        Assert.Equal(6000, mid[0].Y);
        // Other seats still interpolate normally
        Assert.Equal(1500, mid[1].X);
        Assert.Equal(1500, mid[1].Y);
    }

    [Fact]
    public void TimelineEngine_FreezePositionWhileDead_PinsOnlyDeadPlayer()
    {
        var frames = new List<MatchTimelineFrame>
        {
            new(1, 1000, 1000, 0, 10, 10, new int[10], new int[10], new int[10], new int[10],
                [new(4000, 4000), new(5000, 5000), ..Enumerable.Repeat(new MapPoint(0, 0), 8)]),
            new(2, 2000, 2000, 0, 20, 20, new int[10], new int[10], new int[10], new int[10],
                [new(6000, 6000), new(7000, 7000), ..Enumerable.Repeat(new MapPoint(0, 0), 8)])
        };
        MapPoint[] animated = TimelineEngine.AnimatedPositions(frames, 90);
        MapPoint deadPos = TimelineEngine.FreezePositionWhileDead(animated, frames, 90, 0, dead: true);
        MapPoint alivePos = TimelineEngine.FreezePositionWhileDead(animated, frames, 90, 1, dead: false);

        Assert.Equal(4000, deadPos.X);
        Assert.Equal(6000, alivePos.X);
    }

    [Fact]
    public void StructuresMap_Contains22TurretsAnd6Inhibitors_AndRespawnsInhibitorAfter300s()
    {
        Assert.Equal(28, StructuresMap.All.Count);
        Assert.Equal(22, StructuresMap.All.Count(s => s.Tier != "INHIBITOR_BUILDING"));
        Assert.Equal(6, StructuresMap.All.Count(s => s.Tier == "INHIBITOR_BUILDING"));

        var events = new List<MatchTimelineEvent>
        {
            new("BUILDING_KILL", 1000, DomainConstants.TeamBlue, 1, 0, 0, [], 266, 0, 11598, 11667, BuildingType: "INHIBITOR_BUILDING", LaneType: "MID_LANE")
        };

        var at1100 = StructuresMap.StatesAt(events, 1100).Single(s => s.Structure.Id == "red-INHIBITOR_BUILDING-MID_LANE");
        var at1300 = StructuresMap.StatesAt(events, 1300).Single(s => s.Structure.Id == "red-INHIBITOR_BUILDING-MID_LANE");
        Assert.True(at1100.IsDown);
        Assert.False(at1300.IsDown);
    }

    [Fact]
    public void TeamfightAnalyzer_ExcludesSoloKill_DetectsScriptedFightsAndMultiKills()
    {
        var timeline = FixtureDataProvider.CreateTimeline(880210);
        var fights = TeamfightAnalyzer.DetectTeamfights(timeline);
        Assert.Equal(3, fights.Count);
        Assert.DoesNotContain(fights, f => f.StartSeconds == 232); // solo kill counterexample
        Assert.Contains(fights[0].MultiKills, mk => mk.Label == "三杀");
        Assert.Contains(fights[2].MultiKills, mk => mk.Label == "双杀");
        // Verify original indexes preserved
        Assert.Equal([0, 1, 2], fights.Select(f => f.Index).ToArray());
    }

    [Fact]
    public void RecordingLineup_MatchesByRidAndNameWhenPuuidIsEmpty_WithClaimedSet()
    {
        var seat = new MatchTimelineParticipant(3, DomainConstants.TeamBlue, 103);
        var participant = new MatchParticipant("lcu-puuid", "第七码头", null, false, 103, "Ahri", "ally", 100, "MIDDLE", 5, 1, 3, 12000, 8000, 9000, 140, true);
        var framePlayers = new List<GameRecordingPlayer>
        {
            new("", "第七码头#MID", "ORDER", "Ahri", 103, "MIDDLE", 11, 4, 1, 2, 120, 12, false, 0, false, [6655], ["Flash", "Ignite"])
        };

        var claimed = new HashSet<int>();
        var first = RecordingLineup.RecordedPlayerForSeat(framePlayers, seat, participant, claimed);
        var second = RecordingLineup.RecordedPlayerForSeat(framePlayers, seat, participant, claimed);
        Assert.NotNull(first);
        Assert.Equal("第七码头#MID", first!.Rid);
        Assert.Null(second); // prevented duplicate claiming!
    }

    [Fact]
    public void RosterMerge_AuthoritativeRoomSnapshot_NeverMergesOldTenPlayerMatch()
    {
        var oldMatch = FixtureDataProvider.CreateLobby(new FixturePreviewOptions(PhaseRoom: false));
        var newRoom = FixtureDataProvider.CreateLobby(new FixturePreviewOptions(PhaseRoom: true));
        Assert.False(RosterMerge.IdentitiesCompatible(oldMatch, newRoom));
        Assert.False(RosterMerge.IdentitiesCompatible(newRoom, oldMatch));
    }

    [Fact]
    public void ConfigMigration_MissingRetentionDaysDefaultsTo30_AndPreservesExplicitZero()
    {
        var legacy = new AppConfig { Version = 24 };
        legacy.Providers.Recording.RetentionDays = null;
        Assert.True(AppConfigDefaults.MigrateInPlace(legacy));
        Assert.Equal(25, legacy.Version);
        Assert.Equal(30, legacy.Providers.Recording.RetentionDays);
        Assert.False(AppConfigDefaults.MigrateInPlace(legacy)); // idempotent!

        var forever = new AppConfig { Version = 25 };
        forever.Providers.Recording.RetentionDays = 0;
        AppConfigDefaults.MigrateInPlace(forever);
        Assert.Equal(0, forever.Providers.Recording.RetentionDays);
    }

    [Fact]
    public void Database_GameRecordingPruning_RespectsKeepForeverAndUnreliableClock()
    {
        using var db = new LolDatabase(":memory:");
        long now = 1_750_000_000;
        long oldTs = now - 60 * 86_400; // 60 days ago

        var frame = new GameRecordingFrame(10, 1001, "2026-01-01T00:00:00Z", [], null);
        db.AppendGameRecordingFrame(frame, 5, "CLASSIC", retentionDays: 0, nowSeconds: oldTs, region: "CQ100", ownerPuuid: "me");

        // Clock unreliable (now=0): MUST NOT prune!
        Assert.Equal(0, db.PruneGameRecordings(retentionDays: 3, nowSeconds: 0, region: "CQ100", ownerPuuid: "me"));
        Assert.Single(db.GetGameRecording(1001, "CQ100", "me").Frames);

        // Keep forever (retentionDays=0): MUST NOT prune!
        Assert.Equal(0, db.PruneGameRecordings(retentionDays: 0, nowSeconds: now, region: "CQ100", ownerPuuid: "me"));
        Assert.Single(db.GetGameRecording(1001, "CQ100", "me").Frames);

        // 30-day retention with reliable clock: prunes the 60-day-old recording
        Assert.Equal(1, db.PruneGameRecordings(retentionDays: 30, nowSeconds: now, region: "CQ100", ownerPuuid: "me"));
        Assert.Empty(db.GetGameRecording(1001, "CQ100", "me").Frames);
    }

    [Fact]
    public void ChampionNicknames_HasFullRosterNormalizedUniqueKeys_AndMatchesNicknames()
    {
        Assert.True(ChampionNicknames.Count >= 170);
        foreach (string key in ChampionNicknames.ByAlias.Keys)
            Assert.Equal(ChampionNicknames.NormalizeKey(key), key);

        Assert.True(ChampionNicknames.Matches("盲僧", "LeeSin", "李青"));
        Assert.True(ChampionNicknames.Matches("牛头酋长", "Alistar", "老牛"));
        Assert.True(ChampionNicknames.Matches("深渊巨口", "Kog'Maw", "kog maw"));
    }

    [Fact]
    public void PlayerTagEngine_AkariMaxIs17_AndFlashDFDetected()
    {
        Assert.Equal(17.0, PlayerTagEngine.AkariMaxScore);
        var lobby = FixtureDataProvider.CreateLobby();
        var enemyTop = lobby.Enemy[0]; // seed=5 has 3-loss streak and flash swapped on match 2
        var facts = PlayerTagEngine.ComputeFacts(enemyTop);
        Assert.True(facts.LosingStreak >= 3);
        Assert.True(facts.FlashOnD > 0 && facts.FlashOnF > 0);
        var signals = PlayerTagEngine.EvaluateSignals(enemyTop, facts);
        Assert.Contains(signals, s => s.Id == "flash");
        Assert.Contains(signals, s => s.Id == "loss-streak");
    }

    [Fact]
    public void ShortcutEngine_ValidatesAndRejectsUnknownPlaceholders()
    {
        var ok = ShortcutEngine.Validate("{team}{position} {current_champion}：{rank}");
        Assert.True(ok.Valid);
        var bad = ShortcutEngine.Validate("{name} {not_a_real_field}");
        Assert.False(bad.Valid);
        Assert.Contains(bad.Errors, e => e.Contains("not_a_real_field"));
        var unclosed = ShortcutEngine.Validate("{name");
        Assert.False(unclosed.Valid);
    }

    [Fact]
    public void AbilityTextFormatter_ReplacesKnownValuesAndKeepsUnresolvedPlaceholders()
    {
        var vals = new Dictionary<string, ChampionAbilityValueEntry>
        {
            ["BaseDamage"] = new([40, 65, 90, 115, 140], 0.5, null, "AP"),
            ["SlowPercent"] = new([0.4, 0.4, 0.4, 0.4, 0.4], Percent: true)
        };
        var res = AbilityTextFormatter.Format(
            "造成 <magicDamage>@BaseDamage@ 伤害</magicDamage> 并减速 @SlowPercent*100@%，附带 @MinimumMoveSpeed@ @SpellModifierDescriptionAppend@。",
            vals);
        Assert.Contains("40 / 65 / 90 / 115 / 140 + 50% 法强", res.PlainText);
        Assert.Contains("[40]%", res.PlainText);
        Assert.True(res.HasModifierAppend);
        Assert.Contains("@MinimumMoveSpeed@", res.UnresolvedPlaceholders);
        Assert.DoesNotContain("@SpellModifierDescriptionAppend@", res.PlainText);
    }

    [Fact]
    public void LocalPlayerSearch_RanksDirectMatchAboveSubsequence()
    {
        var enc = FixtureDataProvider.CreateEncounters();
        var friends = FixtureDataProvider.CreateFriends().Friends;
        var hits = LocalPlayerSearch.Search("今晚", enc, friends);
        Assert.NotEmpty(hits);
        Assert.Equal("今晚不空大", hits[0].GameName);
        Assert.True(hits[0].IsFriend);
    }

    [Fact]
    public void QueueCatalog_ResolvesKiwiAndRankedQueues()
    {
        Assert.Equal("海克斯大乱斗", QueueCatalog.ResolveLabel(450, "KIWI"));
        Assert.Equal("单双排", QueueCatalog.ResolveLabel(420, "CLASSIC"));
        Assert.Equal("极地大乱斗", QueueCatalog.ResolveLabel(450, "ARAM"));
    }
}

using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Live;
using LolDesktop.Core.Storage;
using LolDesktop.Services;
using Xunit;

namespace LolDesktop.Tests;

public sealed class ServicesTier12Tests
{
    [Fact]
    public void DomainConstants_TimelineCachePrefix_IsV4()
    {
        // Bumped v3 -> v4: frames gained TimestampMs / BuildingDamage, events gained ITEM_SOLD/UNDO/DESTROYED + Before/AfterItemId.
        Assert.Equal("v4:", DomainConstants.TimelineCachePrefix);
    }

    [Fact]
    public void TimelineBuilder_ParsesItemSkillWardEventsAndFrameCsGold()
    {
        const string lcuTimeline = """
            {
              "frames": [
                {
                  "timestamp": 840000,
                  "participantFrames": {
                    "3": { "participantId": 3, "totalGold": 5420, "minionsKilled": 112, "jungleMinionsKilled": 8, "level": 10 },
                    "8": { "participantId": 8, "totalGold": 4890, "minionsKilled": 101, "jungleMinionsKilled": 2, "level": 9 }
                  },
                  "events": [
                    { "type": "ITEM_PURCHASED", "timestamp": 640000, "participantId": 3, "itemId": 6655 },
                    { "type": "SKILL_LEVEL_UP", "timestamp": 360000, "participantId": 3, "skillSlot": 4, "levelUpType": "NORMAL" },
                    { "type": "WARD_PLACED", "timestamp": 410000, "creatorId": 3, "wardType": "CONTROL_WARD" },
                    { "type": "WARD_PLACED", "timestamp": 420000, "participantId": 8, "wardType": "UNDEFINED" },
                    { "type": "WARD_KILL", "timestamp": 480000, "killerId": 3, "wardType": "YELLOW_TRINKET" },
                    { "type": "WARD_KILL", "timestamp": 510000, "participantId": 8, "wardType": "CONTROL_WARD" }
                  ]
                }
              ]
            }
            """;
        const string lcuGame = """
            {
              "gameDuration": 1600,
              "participants": [
                { "participantId": 3, "teamId": 100, "championId": 103 },
                { "participantId": 8, "teamId": 200, "championId": 7 }
              ]
            }
            """;

        MatchTimeline tl = TimelineBuilder.ParseAndMerge(12345, lcuTimeline, lcuGame);

        Assert.Single(tl.Frames);
        MatchTimelineFrame frame = tl.Frames[0];
        Assert.Equal(14, frame.Minute);
        Assert.Equal(5420, frame.Gold[2]);
        Assert.Equal(4890, frame.Gold[7]);
        Assert.NotNull(frame.Cs);
        Assert.Equal(120, frame.Cs![2]); // 112 + 8
        Assert.Equal(103, frame.Cs[7]);  // 101 + 2

        Assert.Equal(6, tl.Events.Count);

        MatchTimelineEvent skill = Assert.Single(tl.Events, e => e.Type == "SKILL_LEVEL_UP");
        Assert.Equal(3, skill.KillerId);
        Assert.Equal(4, skill.SkillSlot);
        Assert.Equal("NORMAL", skill.LevelUpType);
        Assert.Equal(DomainConstants.TeamBlue, skill.Team);

        MatchTimelineEvent wardPlacedPrimary = Assert.Single(tl.Events, e => e.Type == "WARD_PLACED" && e.Seconds == 410);
        Assert.Equal(3, wardPlacedPrimary.CreatorId);
        Assert.Equal("CONTROL_WARD", wardPlacedPrimary.WardType);
        Assert.Equal(DomainConstants.TeamBlue, wardPlacedPrimary.Team);

        MatchTimelineEvent wardPlacedFallback = Assert.Single(tl.Events, e => e.Type == "WARD_PLACED" && e.Seconds == 420);
        Assert.Equal(8, wardPlacedFallback.CreatorId);
        Assert.Equal("UNDEFINED", wardPlacedFallback.WardType);
        Assert.Equal(DomainConstants.TeamRed, wardPlacedFallback.Team);

        MatchTimelineEvent wardKillPrimary = Assert.Single(tl.Events, e => e.Type == "WARD_KILL" && e.Seconds == 480);
        Assert.Equal(3, wardKillPrimary.KillerId);
        Assert.Equal("YELLOW_TRINKET", wardKillPrimary.WardType);
        Assert.Equal(DomainConstants.TeamBlue, wardKillPrimary.Team);

        MatchTimelineEvent wardKillFallback = Assert.Single(tl.Events, e => e.Type == "WARD_KILL" && e.Seconds == 510);
        Assert.Equal(8, wardKillFallback.KillerId);
        Assert.Equal("CONTROL_WARD", wardKillFallback.WardType);
        Assert.Equal(DomainConstants.TeamRed, wardKillFallback.Team);

        MatchTimelineEvent item = Assert.Single(tl.Events, e => e.Type == "ITEM_PURCHASED");
        Assert.Equal(3, item.KillerId);
        Assert.Equal(6655, item.ItemId);
        Assert.Equal(DomainConstants.TeamBlue, item.Team);
    }

    [Fact]
    public void PremadeGroups_HonorsOfficialTeamParticipantId_WithinTeamScope()
    {
        static PlayerProfile MakePlayer(string rosterKey, string puuid, string name, int? officialTpid) => new(
            rosterKey, puuid, name, "TAG", false, 103, "九尾妖狐", 29, 100, "MIDDLE", [],
            "GOLD", "I", 50, 10, 10, null, null, [], [],
            new ScoreBreakdown(0, 0, []), null, 0, null, null, null, [], [],
            0, 0, 0, 0, 0, null, true, [], DataStatus.Empty("test"),
            OfficialTeamParticipantId: officialTpid);

        var players = new[]
        {
            MakePlayer("ally-slot-1", "p1", "甲", 7),
            MakePlayer("ally-slot-2", "p2", "乙", 7),
            MakePlayer("ally-slot-3", "p3", "丙", 9),
            MakePlayer("enemy-slot-1", "p4", "丁", 7),
            MakePlayer("enemy-slot-2", "p5", "戊", 9)
        };

        var tones = PremadeGroups.AssignPremadeTones(players);

        Assert.True(tones.TryGetValue("ally-slot-1", out int t1));
        Assert.True(tones.TryGetValue("ally-slot-2", out int t2));
        Assert.Equal(t1, t2);
        Assert.False(tones.ContainsKey("ally-slot-3"));
        Assert.False(tones.ContainsKey("enemy-slot-1"));
        Assert.False(tones.ContainsKey("enemy-slot-2"));
    }

    [Fact]
    public async Task FixtureBackend_ImplementsAllTier12Methods()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var db = new LolDatabase(":memory:");
        ILolBackend backend = new FixtureBackendService(db, new AppPaths("tmp", "tmp/c.json", ":memory:"));

        // 1. GetChampionBuildGuideAsync for all 4 modes
        var ranked = await backend.GetChampionBuildGuideAsync(103, "ranked", "MIDDLE", "auto", ct);
        Assert.NotNull(ranked);
        Assert.Equal("ranked", ranked!.Mode);
        Assert.Equal("MIDDLE", ranked.Position);
        Assert.NotEmpty(ranked.Runes);
        Assert.NotEmpty(ranked.CoreItems);

        var aram = await backend.GetChampionBuildGuideAsync(103, "aram", null, "auto", ct);
        Assert.NotNull(aram);
        Assert.Equal("aram", aram!.Mode);
        Assert.Equal("ALL", aram.Position);

        var arena = await backend.GetChampionBuildGuideAsync(103, "arena", null, "auto", ct);
        Assert.NotNull(arena);
        Assert.Equal("arena", arena!.Mode);
        Assert.NotEmpty(arena.Augments);
        Assert.NotNull(arena.AveragePlace);
        Assert.NotNull(arena.FirstPlaceRate);

        var mayhem = await backend.GetChampionBuildGuideAsync(103, "mayhem", null, "auto", ct);
        Assert.NotNull(mayhem);
        Assert.Equal("mayhem", mayhem!.Mode);
        Assert.NotEmpty(mayhem.Augments);

        // 2. GetMayhemAugmentRankingsAsync
        var rankings = await backend.GetMayhemAugmentRankingsAsync(ct);
        Assert.NotEmpty(rankings);

        // 3. GetTwoSidedMatchupAsync
        var midMatchup = await backend.GetTwoSidedMatchupAsync(103, 7, "MIDDLE", ct);
        Assert.NotNull(midMatchup);
        Assert.True(midMatchup!.TwoSidedVerified);
        Assert.NotNull(midMatchup.EnemyWinRate);
        Assert.NotNull(midMatchup.LaneKillRate);
        Assert.NotNull(midMatchup.EnemyLaneKillRate);

        var jgMatchup = await backend.GetTwoSidedMatchupAsync(64, 76, "JUNGLE", ct);
        Assert.NotNull(jgMatchup);
        Assert.Null(jgMatchup!.LaneKillRate);
        Assert.Null(jgMatchup.EnemyLaneKillRate);
        Assert.Null(await backend.GetTwoSidedMatchupAsync(103, 103, "MIDDLE", ct));

        // 4. GetMatchReviewAsync
        var review = await backend.GetMatchReviewAsync(880210, "fixture-ally-2", ct);
        Assert.NotNull(review);
        Assert.Equal(880210, review!.GameId);
        Assert.NotEmpty(review.LaneMatchups);
        Assert.NotEmpty(review.ItemTimeline);
        Assert.NotNull(review.SkillOrder);
        Assert.NotEmpty(review.VisionBuckets);
        Assert.NotEmpty(review.RoleBenchmarks);
        Assert.Null(await backend.GetMatchReviewAsync(99999999, "fixture-ally-2", ct));

        // 5. GetPostGameRecapAsync (strictly self-only, includes LP delta + MMR)
        var recap = await backend.GetPostGameRecapAsync(880210, "fixture-ally-2", null, ct);
        Assert.NotNull(recap);
        Assert.Equal(24, recap!.LpDelta);
        Assert.NotNull(recap.EstimatedMmr);
        Assert.NotEmpty(recap.DivergingBars);
        Assert.NotEmpty(recap.FactHeadlines);
        Assert.Contains("第七码头", recap.PlayerRiotId);
        foreach (string line in recap.FactHeadlines)
        {
            Assert.DoesNotContain("松间照", line);
            Assert.DoesNotContain("一剑霜寒", line);
        }

        // 6. GetRecentCoplayersAsync
        var coplayers = await backend.GetRecentCoplayersAsync("fixture-ally-2", 20, ct);
        Assert.NotEmpty(coplayers);
        Assert.All(coplayers, c => Assert.True(c.TotalGames >= 2));

        // 7. GetJungleAggregateAsync
        var jgAgg = await backend.GetJungleAggregateAsync("fixture-ally-1", 64, ct);
        Assert.NotNull(jgAgg);
        Assert.True(jgAgg!.SampleGames > 0);
        Assert.NotEmpty(jgAgg.StartCampCounts);

        // 8. GetSelfRespawnStatusAsync
        var respawn = await backend.GetSelfRespawnStatusAsync(ct);
        Assert.NotNull(respawn);
        Assert.False(string.IsNullOrWhiteSpace(respawn!.ChampionName));

        // 9. GetChampionMasteriesAsync
        var masteries = await backend.GetChampionMasteriesAsync("fixture-ally-2", topN: 2, ct: ct);
        Assert.Equal(2, masteries.Count);
        Assert.True(masteries[0].ChampionPoints >= masteries[1].ChampionPoints);
    }
}

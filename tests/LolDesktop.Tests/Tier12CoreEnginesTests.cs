using System.Text.Json;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Fixtures;
using LolDesktop.Core.Logic.Analytics;
using LolDesktop.Core.Logic.Live;
using LolDesktop.Core.Logic.Matches;
using LolDesktop.Core.Logic.Tags;
using LolDesktop.Core.Serialization;
using Xunit;

namespace LolDesktop.Tests;

public sealed class Tier12CoreEnginesTests
{
    private const long MinMs = 60_000L;

    [Fact]
    public void TimelineRespawnEstimator_MatchesBaseAndTimeImpactFormula()
    {
        Assert.Equal(6.0, TimelineRespawnEstimator.EstimateRespawnSeconds(1, 0.0), 6);
        Assert.Equal(12.0, TimelineRespawnEstimator.EstimateRespawnSeconds(6, 10.0), 6);
        Assert.Equal(52.5, TimelineRespawnEstimator.EstimateRespawnSeconds(18, 14.0), 6);
        Assert.Equal(6.0, TimelineRespawnEstimator.EstimateRespawnSeconds(0, 0.0), 6);
        Assert.Equal(52.5, TimelineRespawnEstimator.EstimateRespawnSeconds(30, 0.0), 6);

        Assert.Equal(0.0, TimelineRespawnEstimator.TimeImpactFactor(14.99), 6);
        Assert.Equal(0.0, TimelineRespawnEstimator.TimeImpactFactor(15.0), 6);
        Assert.Equal(0.00425, TimelineRespawnEstimator.TimeImpactFactor(15.01), 6);
        Assert.Equal(0.1275, TimelineRespawnEstimator.TimeImpactFactor(30.0), 6);
        Assert.Equal(0.1305, TimelineRespawnEstimator.TimeImpactFactor(30.2), 6);
        Assert.Equal(0.2175, TimelineRespawnEstimator.TimeImpactFactor(45.0), 6);
        Assert.Equal(0.5, TimelineRespawnEstimator.TimeImpactFactor(54.9), 6);
        Assert.Equal(0.5, TimelineRespawnEstimator.TimeImpactFactor(70.0), 6);
        Assert.InRange(TimelineRespawnEstimator.EstimateRespawnMs(16, 30 * MinMs), 47_500 * 1.1275 - 0.1, 47_500 * 1.1275 + 0.1);
    }

    [Fact]
    public void DeathAttributionEngine_SkipsDeadTeammatesAsNearbyAliveAllies()
    {
        // Ally #2 died at 19m50s (lvl 12 => respawn ~37.5 * 1.0425 = 39.1s) right at (7000, 7000).
        // Victim #3 dies at 20m00s at (7000, 7000) while alive ally #4 is 4000 units away at (11000, 7000).
        var pts = Enumerable.Range(0, 10).Select(i => i switch
        {
            1 => new MapPoint(7000, 7000),  // dead ally #2 corpse
            2 => new MapPoint(7000, 7000),  // victim #3
            3 => new MapPoint(11000, 7000), // alive ally #4 far away
            _ => new MapPoint(0, 0)
        }).ToArray();

        int[] lvls = [12, 12, 12, 12, 12, 12, 12, 12, 12, 12];
        var frames = new List<MatchTimelineFrame>
        {
            new(19, 10000, 10000, 0, 100, 100, new int[10], lvls, new int[10], new int[10], pts),
            new(20, 10500, 10500, 0, 105, 105, new int[10], lvls, new int[10], new int[10], pts)
        };
        var participants = Enumerable.Range(1, 10)
            .Select(i => new MatchTimelineParticipant(i, i <= 5 ? DomainConstants.TeamBlue : DomainConstants.TeamRed, 100 + i))
            .ToList();
        var events = new List<MatchTimelineEvent>
        {
            new("CHAMPION_KILL", 19 * 60 + 50, DomainConstants.TeamRed, 7, 2, 0, [], 107, 102, 7000, 7000),
            new("CHAMPION_KILL", 20 * 60, DomainConstants.TeamRed, 8, 3, 1, [7], 108, 103, 7000, 7000)
        };

        var tl = new MatchTimeline(999, 25 * 60, participants, frames, events);
        var intervals = TimelineRespawnEstimator.BuildDeadIntervals(tl);
        Assert.True(TimelineRespawnEstimator.IsDeadAt(intervals, 2, 20 * MinMs));
        Assert.False(TimelineRespawnEstimator.IsDeadAt(intervals, 4, 20 * MinMs));

        var pos = new Dictionary<int, string>
        {
            [2] = "JUNGLE", [3] = "MIDDLE", [4] = "BOTTOM", [7] = "JUNGLE", [8] = "MIDDLE"
        };
        var deaths = DeathAttributionEngine.AnalyzeDeaths(tl, victimParticipantId: 3, pos, hasLanes: true);
        DeathAttributionEntry entry = Assert.Single(deaths);
        Assert.Equal("Isolated", entry.Kind);
    }

    [Fact]
    public void MatchReviewAnalyzer_ProducesFullReportOnEnrichedFixture()
    {
        MatchSummary match = FixtureDataProvider.CreateMatches()[0];
        MatchTimeline tl = FixtureDataProvider.CreateTimeline(match.GameId);
        string subjectPuuid = match.Participants[2].Puuid;

        MatchReviewReport report = MatchReviewAnalyzer.Analyze(match, tl, subjectPuuid);

        Assert.Equal(match.GameId, report.GameId);
        Assert.Equal(5, report.LaneMatchups.Count);
        Assert.All(report.LaneMatchups, row =>
        {
            Assert.NotNull(row.GoldAt14Blue);
            Assert.NotNull(row.GoldAt14Red);
            Assert.NotNull(row.GoldDiff14);
            Assert.NotNull(row.CsDiff14);
        });

        Assert.NotEmpty(report.ItemTimeline);
        Assert.Contains(report.ItemTimeline, it => it.IsBoots && it.ItemId == 3020);
        Assert.Contains(report.ItemTimeline, it => it.IsLegendary && it.ItemId == 6655);

        Assert.NotNull(report.SkillOrder);
        Assert.Equal("Q", report.SkillOrder!.MaxPriority[0]);
        Assert.Equal("E", report.SkillOrder.MaxPriority[1]);
        Assert.False(report.SkillOrder.HasLateUlt);
        Assert.Empty(report.SkillOrder.MissedUltLevels);
        Assert.False(report.SkillOrder.IsSingleRankUltChamp);

        // Vision buckets must exclude UNDEFINED ward at 410s in 0-10m bucket (placed = 2, not 3!)
        Assert.True(report.VisionBuckets.Count >= 3);
        Assert.Equal(2, report.VisionBuckets[0].WardsPlaced);
        Assert.Equal(1, report.VisionBuckets[0].WardsKilled);
        Assert.Equal(1, report.VisionBuckets[0].ControlWardsBought);

        Assert.NotEmpty(report.TurnSwings);
        Assert.All(report.TurnSwings, w => Assert.True(Math.Abs(w.GoldSwing) >= MatchReviewAnalyzer.TurnMinSwingGold));
        Assert.NotEmpty(report.RoleBenchmarks);
    }

    [Fact]
    public void MatchReviewAnalyzer_SkipsUltCheckForTransformChampsAndPenalizesSupportFairly()
    {
        MatchSummary baseMatch = FixtureDataProvider.CreateMatches()[0];
        var sup = baseMatch.Participants[4] with { ChampionId = 126, Position = "UTILITY", DamageShare = 0.08, Cs = 22 };
        var adc = baseMatch.Participants[3] with { ChampionId = 222, Position = "BOTTOM", DamageShare = 0.08 };
        var modified = baseMatch with
        {
            Participants = baseMatch.Participants.Select((p, i) => i == 4 ? sup : i == 3 ? adc : p).ToList()
        };

        var tl = new MatchTimeline(
            modified.GameId, 1200,
            [new(5, DomainConstants.TeamBlue, 126)],
            [],
            Enumerable.Range(0, 8).Select(i => new MatchTimelineEvent(
                "SKILL_LEVEL_UP", i * 60, DomainConstants.TeamBlue, 5, 0, 0, [], 126, 0, 0, 0,
                SkillSlot: (i % 3) + 1, LevelUpType: "NORMAL")).ToList());

        MatchReviewReport supReport = MatchReviewAnalyzer.Analyze(modified, tl, sup.Puuid);
        Assert.NotNull(supReport.SkillOrder);
        Assert.True(supReport.SkillOrder!.IsSingleRankUltChamp);
        Assert.Empty(supReport.SkillOrder.MissedUltLevels);
        Assert.Equal("normal", supReport.RoleBenchmarks.Single(b => b.MetricKey == "damageShare").Status);

        MatchReviewReport adcReport = MatchReviewAnalyzer.Analyze(modified, null, adc.Puuid);
        Assert.Equal("below", adcReport.RoleBenchmarks.Single(b => b.MetricKey == "damageShare").Status);
    }

    [Fact]
    public void PostGameRecapEngine_IsStrictlySelfOnlyWith7CenteredDivergingBars()
    {
        MatchSummary match = FixtureDataProvider.CreateMatches()[0];
        MatchParticipant self = match.Participants[2];
        var mmr = new HiddenMmrEstimate(2620, 40, "持平", 10, 0, false, [20, -18]);

        PostGameRecapModel recap = PostGameRecapEngine.BuildRecap(match, self.Puuid, lpDelta: 22, rankText: "钻石 III", mmr: mmr);

        Assert.Equal(7, recap.DivergingBars.Count);
        Assert.All(recap.DivergingBars, b => Assert.InRange(b.NormalizedDelta, -1.0, 1.0));
        Assert.InRange(recap.FactHeadlines.Count, 2, 3);
        Assert.Equal(22, recap.LpDelta);
        Assert.Equal(2620, recap.EstimatedMmr);

        // Strictly self-only: no other participant names appear anywhere in headlines
        string joinedHeadlines = string.Join(" ", recap.FactHeadlines);
        foreach (MatchParticipant other in match.Participants)
        {
            if (other.Puuid == self.Puuid) continue;
            Assert.DoesNotContain(other.GameName, joinedHeadlines, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PlayerTagEngine_DetectsSurrenderRateTagAboveThreshold()
    {
        var lobby = FixtureDataProvider.CreateLobby();
        PlayerProfile enemyTop = lobby.Enemy[0]; // seed=5 has 4 surrender losses out of 10 games (40%)
        PlayerFacts facts = PlayerTagEngine.ComputeFacts(enemyTop);

        Assert.Equal(10, facts.SurrenderSample);
        Assert.NotNull(facts.SurrenderRate);
        Assert.True(facts.SurrenderRate!.Value >= 0.30);

        var signals = PlayerTagEngine.EvaluateSignals(enemyTop, facts);
        Assert.Contains(signals, s => s.Id == "surrender-rate" && s.Label == "易投降");

        var settings = new PlayerTagSettings { ShowSurrenderRateTag = true };
        var chips = PlayerTagEngine.BuildTagChips(enemyTop, settings, isSelf: false, premadeToneIndex: null, notes: null, encounterRelationLabel: null, isDark: false);
        Assert.Contains(chips, c => c.Id == "surrender" && c.Label == "易投降" && c.Tone == "negative");

        settings.ShowSurrenderRateTag = false;
        var mutedChips = PlayerTagEngine.BuildTagChips(enemyTop, settings, isSelf: false, premadeToneIndex: null, notes: null, encounterRelationLabel: null, isDark: false);
        Assert.DoesNotContain(mutedChips, c => c.Id == "surrender");
    }

    [Fact]
    public void RecentCoplayersEngine_SplitsAllyAndEnemyWithMinGamesFilter()
    {
        var matches = FixtureDataProvider.CreateMatches();
        string selfPuuid = matches[0].Participants[2].Puuid;

        IReadOnlyList<RecentCoplayerEntry> coplayers = RecentCoplayersEngine.Compute(matches, selfPuuid, minGames: 2);
        Assert.NotEmpty(coplayers);
        Assert.All(coplayers, c =>
        {
            Assert.True(c.TotalGames >= 2);
            Assert.Equal(c.TotalGames, c.AllyGames + c.EnemyGames);
            Assert.NotEqual(selfPuuid, c.Puuid);
        });
        Assert.Contains(coplayers, c => c.AllyGames == 10);
        Assert.Contains(coplayers, c => c.EnemyGames == 10);
    }

    [Fact]
    public void JungleAggregateEngine_ComputesSideRatesAndObjectiveTimings()
    {
        JunglePathMap pathMap = FixtureDataProvider.CreateJunglePath(64);
        MatchSummary match = FixtureDataProvider.CreateMatches()[0];
        MatchTimeline tl = FixtureDataProvider.CreateTimeline(match.GameId);
        string selfPuuid = match.Participants[2].Puuid;

        JungleAggregateReport report = JungleAggregateEngine.Compute(pathMap, [(match, tl, selfPuuid)]);

        Assert.Equal(14, report.SampleGames);
        Assert.Equal(8, report.BlueSideGames);
        Assert.Equal(6, report.RedSideGames);
        Assert.InRange(report.BlueLv3GankRate, 0.0, 1.0);
        Assert.InRange(report.TopGankWeight + report.MidGankWeight + report.BotGankWeight, 0.99, 1.01);
        Assert.Equal(5, report.StartCampCounts["blue"]);
        Assert.Equal(6, report.StartCampCounts["red"]);
        Assert.Equal(1, report.InvadeCampCounts["red"]);
        Assert.Equal(1, report.InvadeCampCounts["blue"]);
        Assert.Equal(1.0, report.FirstDragonRate);
        Assert.NotNull(report.AvgFirstDragonMin);
        Assert.Equal(1.0, report.FirstHeraldRate);
        Assert.Equal(1.0, report.FirstBaronRate);
    }

    [Fact]
    public void FriendPresenceParser_DecodesJsonIntoChineseSummary()
    {
        DateTimeOffset now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        long startMs = now.AddMinutes(-18).ToUnixTimeMilliseconds();
        string json = $$"""
        {"gameQueueType":"RANKED_SOLO_5x5","championId":"157","timeStamp":"{{startMs}}","rankedLeagueTier":"DIAMOND","rankedLeagueDivision":"II","skinname":"亚索","gameStatus":"inGame"}
        """;

        ParsedFriendPresence parsed = FriendPresenceParser.ParseJson(
            json,
            gameStatus: "inGame",
            championNameResolver: id => id == 157 ? "亚索" : null,
            now: now);

        Assert.Equal("单双排", parsed.Queue);
        Assert.Equal(157, parsed.ChampionId);
        Assert.Equal("亚索", parsed.ChampionName);
        Assert.Equal(startMs, parsed.GameStartMs);
        Assert.Equal("DIAMOND", parsed.RankTier);
        Assert.Equal("II", parsed.RankDivision);
        Assert.Equal("单双排 · 亚索 · 18分钟", parsed.Summary);
    }

    [Fact]
    public void ChampSelectHandoffStore_MergesAndEnforcesRingBoundAndTtl()
    {
        var store = new ChampSelectHandoffStore();
        DateTimeOffset t0 = new(2026, 12, 31, 10, 0, 0, TimeSpan.Zero);

        store.Capture(new ChampSelectHandoffSnapshot(
            1001, 420, 11, t0.ToString("O"),
            [new ChampSelectHandoffSlot("p1", 10, 103, "MIDDLE", 14, 4, 100, 3)]), t0);

        var gsm = new GsmMatchSnapshot(1001, 420, 11,
            [new GsmParticipantInfo("p1", 100, 103, null, "", "", false, 0, 0)]);

        GsmMatchSnapshot merged = store.MergeInto(gsm, t0.AddMinutes(5));
        Assert.Equal("MIDDLE", merged.Participants[0].AssignedPosition);
        Assert.Equal(14, merged.Participants[0].Spell1Id);
        Assert.Equal(4, merged.Participants[0].Spell2Id);
        Assert.Equal(3, merged.Participants[0].TeamParticipantId);

        // Expired after 20 minutes
        Assert.Null(store.TryGet(1001, t0.AddMinutes(21)));

        // Ring bound: max 8 entries
        for (int i = 0; i < 12; i++)
            store.Capture(new ChampSelectHandoffSnapshot(2000 + i, 420, 11, t0.ToString("O"), []), t0.AddSeconds(i));
        Assert.Null(store.TryGet(2000, t0.AddMinutes(1)));
        Assert.NotNull(store.TryGet(2011, t0.AddMinutes(1)));
    }

    [Fact]
    public void LobbyAlertEngine_PrioritizesBlacklistMarkedAndEncounterAndSkipsSelf()
    {
        LiveLobby lobby = FixtureDataProvider.CreateLobby();
        string selfPuuid = lobby.Ally[2].Puuid;
        string allyBlacklist = lobby.Ally[0].Puuid;
        string enemyMarked = lobby.Enemy[0].Puuid;
        string enemyRepeat = lobby.Enemy[1].Puuid;

        var notes = new Dictionary<string, IReadOnlyList<string>>
        {
            [selfPuuid] = ["演员"], // must be skipped!
            [allyBlacklist] = ["演员，故意送"],
            [enemyMarked] = ["会抓上"]
        };
        var rels = new List<EncounterRelationship>
        {
            new(enemyRepeat, "河道观察者", "233", 4, 2, 2, 1, 0, "2026-12-30T10:00:00Z", 1, [], DecidedGames: 4, TotalWins: 1, TotalLosses: 3)
        };

        IReadOnlyList<LobbyAlertBanner> alerts = LobbyAlertEngine.Evaluate(lobby, selfPuuid, notes, rels);
        Assert.DoesNotContain(alerts, a => a.PlayerPuuid == selfPuuid);
        Assert.Equal(3, alerts.Count);
        Assert.Equal("blacklist", alerts[0].Kind);
        Assert.Equal("danger", alerts[0].Severity);
        Assert.Equal("marked", alerts[1].Kind);
        Assert.Equal("warning", alerts[1].Severity);
        Assert.Equal("encounter", alerts[2].Kind);
        Assert.Equal("warning", alerts[2].Severity);
    }

    [Fact]
    public void ExtendedModels_RoundTripViaNativeAotJsonContext()
    {
        ChampionBuildGuide mayhem = FixtureDataProvider.CreateChampionBuildGuide(103, "mayhem");
        Assert.Equal("mayhem", mayhem.Mode);
        Assert.NotEmpty(mayhem.Augments);
        Assert.Contains(mayhem.Augments, a => a.Rarity == "weapon");

        string json = JsonSerializer.Serialize(mayhem, LolJsonContext.Default.ChampionBuildGuide);
        ChampionBuildGuide? back = JsonSerializer.Deserialize(json, LolJsonContext.Default.ChampionBuildGuide);
        Assert.NotNull(back);
        Assert.Equal(mayhem.ChampionId, back!.ChampionId);
        Assert.Equal(mayhem.Augments.Count, back.Augments.Count);

        ChampionBuildGuide arena = FixtureDataProvider.CreateChampionBuildGuide(103, "arena");
        Assert.NotNull(arena.AveragePlace);
        Assert.NotEmpty(arena.Synergies);

        IReadOnlyList<MayhemAugmentRankItem> ranks = FixtureDataProvider.CreateMayhemAugmentRankings();
        Assert.NotEmpty(ranks);

        LiveLobby lobby = FixtureDataProvider.CreateLobby();
        Assert.Null(lobby.BenchChampions);
        Assert.NotNull(lobby.SelfRespawn);
        Assert.True(lobby.IsGsmEnriched);
        Assert.Contains(lobby.Ally.Concat(lobby.Enemy), p => p.IsAutofill);
        Assert.All(lobby.Ally.Concat(lobby.Enemy), p =>
        {
            Assert.NotNull(p.TopMasteries);
            Assert.NotEmpty(p.TopMasteries!);
            Assert.NotNull(p.OfficialTeamParticipantId);
        });

        LiveLobby aramLobby = FixtureDataProvider.CreateLobby(new FixturePreviewOptions(QueueId: 450));
        Assert.NotNull(aramLobby.BenchChampions);
        Assert.NotEmpty(aramLobby.BenchChampions!);
    }
}

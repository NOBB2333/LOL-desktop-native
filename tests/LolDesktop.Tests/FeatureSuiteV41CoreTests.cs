using System.Text.Json;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Fixtures;
using LolDesktop.Core.Logic.Analytics;
using LolDesktop.Core.Logic.Live;
using LolDesktop.Core.Logic.Matches;
using LolDesktop.Core.Logic.Tools;
using LolDesktop.Core.Serialization;
using Xunit;

namespace LolDesktop.Tests;

public sealed class FeatureSuiteV41CoreTests
{
    [Fact]
    public void LootAndStoreOptimizer_DisenchantPlan_RespectsNoDisenchantWhitelistAndKeepOneUnowned()
    {
        IReadOnlyList<LootItemSummary> items =
        [
            new("CHAMP_OWNED", "CHAMP_OWNED", "", "Owned", "阿狸", "CHAMPION_RENTAL", "CHAMPION", 2, 630, "CHAMPION_RENTAL_disenchant", true, false),
            new("CHAMP_UNOWNED_DUP", "CHAMP_UNOWNED_DUP", "", "Unowned dup", "劫", "CHAMPION_RENTAL", "CHAMPION", 3, 960, "CHAMPION_RENTAL_disenchant", false, false),
            new("CHAMP_UNOWNED_SINGLE", "CHAMP_UNOWNED_SINGLE", "", "Unowned single", "亚索", "CHAMPION_RENTAL", "CHAMPION", 1, 630, "CHAMPION_RENTAL_disenchant", false, false),
            new("CHAMP_NO_DE", "CHAMP_NO_DE", "", "Locked", "限定", "CHAMPION_RENTAL", "CHAMPION", 2, 999, "CHAMPION_RENTAL_disenchant", true, true),
            new("CHAMP_WHITE", "CHAMP_WHITE", "", "Whitelisted", "发条", "CHAMPION_RENTAL", "CHAMPION", 2, 630, "CHAMPION_RENTAL_disenchant", true, false),
            new("SKIN_SHARD", "SKIN_SHARD", "", "Skin", "灵魂莲华", "SKIN_RENTAL", "SKIN", 1, 364, "SKIN_RENTAL_disenchant", false, false)
        ];

        LootDisenchantPlan plan = LootAndStoreOptimizer.BuildDisenchantPlan(
            items,
            whitelist: ["发条"],
            keepOneUnowned: true,
            onlyChampionShards: false);

        Assert.Equal(5, plan.TotalUnits); // 2 owned Ahri + 2 dup Zed + 1 skin
        Assert.Equal(2 * 630 + 2 * 960, plan.TotalBlueEssence);
        Assert.Equal(364, plan.TotalOrangeEssence);
        Assert.Equal(3, plan.SkippedCount); // single unowned Yasuo + locked + whitelisted Orianna
        Assert.DoesNotContain(plan.Items, i => i.LootId is "CHAMP_NO_DE" or "CHAMP_WHITE" or "CHAMP_UNOWNED_SINGLE");

        LootDisenchantPlan champsOnly = LootAndStoreOptimizer.BuildDisenchantPlan(
            items,
            whitelist: ["CHAMP_WHITE"],
            keepOneUnowned: false,
            onlyChampionShards: true);

        Assert.Equal(0, champsOnly.TotalOrangeEssence);
        Assert.Equal(6, champsOnly.TotalUnits); // 2 Ahri + 3 Zed + 1 Yasuo
        Assert.DoesNotContain(champsOnly.Items, i => i.LootId == "SKIN_SHARD");
    }

    [Fact]
    public void LootAndStoreOptimizer_BeShop_MaxCountVsExactKnapsackMaxBe()
    {
        IReadOnlyList<StoreChampionOffer> offers =
        [
            new(1, "A", 4800, false),
            new(2, "B", 3150, false),
            new(3, "C", 3150, false),
            new(4, "D", 1350, false),
            new(5, "Owned", 450, true),
            new(6, "Loyalty", 450, false, IsFreeOrLoyalty: true)
        ];

        BeShopPlan maxCount = LootAndStoreOptimizer.SolveMaxChampions(offers, 6300);
        Assert.Equal("max-count", maxCount.Strategy);
        Assert.Equal(2, maxCount.SelectedChampions.Count);
        Assert.Equal(4500, maxCount.SpentBe); // 1350 + 3150
        Assert.Equal(1800, maxCount.RemainingBe);

        BeShopPlan maxBe = LootAndStoreOptimizer.SolveMaxBeUtilization(offers, 6300);
        Assert.Equal("max-be", maxBe.Strategy);
        Assert.Equal(6300, maxBe.SpentBe); // 3150 + 3150 exact fit!
        Assert.Equal(0, maxBe.RemainingBe);
        Assert.Equal(2, maxBe.SelectedChampions.Count);

        // Tie-breaker: spending 3000 with two 1500s beats one 3000.
        BeShopPlan tie = LootAndStoreOptimizer.SolveMaxBeUtilization(
            [new(10, "Big", 3000, false), new(11, "S1", 1500, false), new(12, "S2", 1500, false)],
            3000);
        Assert.Equal(3000, tie.SpentBe);
        Assert.Equal(2, tie.SelectedChampions.Count);
    }

    [Fact]
    public void LootAndStoreOptimizer_BeShop_HandlesHugeBudgetFastPath()
    {
        IReadOnlyList<StoreChampionOffer> offers = FixtureDataProvider.CreateStoreChampionOffers();
        BeShopPlan plan = LootAndStoreOptimizer.SolveMaxBeUtilization(offers, 1_000_000);
        int expectedEligibleCost = offers.Where(o => !o.IsOwned && !o.IsFreeOrLoyalty && o.BlueEssenceCost > 0).Sum(o => o.BlueEssenceCost);
        Assert.Equal(expectedEligibleCost, plan.SpentBe);
        Assert.Equal(1_000_000 - expectedEligibleCost, plan.RemainingBe);
    }

    [Fact]
    public void InhouseBalancer_ExactPartitions10Players_MinimizesDiffAndConflicts()
    {
        IReadOnlyList<InhousePlayerEntry> roster = FixtureDataProvider.CreateInhouseRoster();
        IReadOnlyList<InhouseBalanceOption> options = InhouseBalancer.Balance(roster, topCount: 3);

        Assert.Equal(3, options.Count);
        Assert.All(options, opt =>
        {
            Assert.Equal(5, opt.BlueTeam.Count);
            Assert.Equal(5, opt.RedTeam.Count);
            var ids = opt.BlueTeam.Concat(opt.RedTeam).Select(p => p.Puuid).Distinct().ToList();
            Assert.Equal(10, ids.Count);
        });

        // Options must be sorted ascending by BalanceScore and have distinct partitions.
        Assert.True(options[0].BalanceScore <= options[1].BalanceScore);
        Assert.True(options[1].BalanceScore <= options[2].BalanceScore);
        Assert.Equal(0, options[0].RoleConflicts);

        string Key(InhouseBalanceOption o) =>
            string.Join(",", o.BlueTeam.Select(p => p.Puuid).OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(3, options.Select(Key).Distinct().Count());
    }

    [Fact]
    public void InhouseBalancer_AramTrade_HonorsPriorityPoolAndWinRateFallback()
    {
        int[] pool = [103, 61, 81];

        Assert.Equal("accept", InhouseBalancer.EvaluateAramTrade(222, 61, pool).Action);   // offered in pool, mine not
        Assert.Equal("accept", InhouseBalancer.EvaluateAramTrade(81, 103, pool).Action);   // higher priority
        Assert.Equal("decline", InhouseBalancer.EvaluateAramTrade(103, 222, pool).Action); // mine in pool, offered not
        Assert.Equal("decline", InhouseBalancer.EvaluateAramTrade(103, 61, pool).Action);  // lower priority
        Assert.Equal("ignore", InhouseBalancer.EvaluateAramTrade(103, 103, pool).Action);  // same champion

        var wr = new Dictionary<int, double> { [54] = 0.54, [238] = 0.48, [122] = 0.535 };
        Assert.Equal("accept", InhouseBalancer.EvaluateAramTrade(238, 54, [], wr).Action);
        Assert.Equal("decline", InhouseBalancer.EvaluateAramTrade(54, 238, [], wr).Action);
        Assert.Equal("ignore", InhouseBalancer.EvaluateAramTrade(54, 122, [], wr).Action);
        Assert.Equal("ignore", InhouseBalancer.EvaluateAramTrade(54, 238, []).Action);
    }

    [Fact]
    public void PrivacyMasker_MasksDeterministicallyWithoutLeakingRiotId()
    {
        Assert.Equal("Faker#KR1", PrivacyMasker.MaskName("Faker#KR1", "MIDDLE", 2, enabled: false));
        Assert.Equal("Faker#KR1", PrivacyMasker.MaskName("Faker#KR1", "MIDDLE", 2, enabled: true, isSelf: true, maskSelf: false));
        Assert.Equal("我（已隐藏）", PrivacyMasker.MaskName("Faker#KR1", "MIDDLE", 2, enabled: true, isSelf: true, maskSelf: true));

        string maskedLane = PrivacyMasker.MaskName("Faker#KR1", "MIDDLE", 2, enabled: true);
        Assert.DoesNotContain("Faker", maskedLane, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("中路", maskedLane, StringComparison.Ordinal);

        string maskedUnknown = PrivacyMasker.MaskName("Hidden#001", "", 0, enabled: true);
        Assert.DoesNotContain("Hidden", maskedUnknown, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("匿名召唤师", maskedUnknown, StringComparison.Ordinal);
    }

    [Fact]
    public void AiCoachPromptBuilder_ConstructiveAndCompactWithinLimit()
    {
        string sys = AiCoachPromptBuilder.BuildSystemPrompt();
        Assert.Contains("建设性", sys, StringComparison.Ordinal);
        Assert.Contains("禁止指责队友", sys, StringComparison.Ordinal);
        Assert.Contains("## 本局总评", sys, StringComparison.Ordinal);

        MatchSummary match = FixtureDataProvider.CreateMatches()[0];
        MatchTimeline tl = FixtureDataProvider.CreateTimeline(match.GameId);
        string puuid = match.Participants[2].Puuid;
        MatchReviewReport review = MatchReviewAnalyzer.Analyze(match, tl, puuid);
        PostGameRecapModel recap = PostGameRecapEngine.BuildRecap(match, puuid, lpDelta: 21, rankText: "钻石 III", timeline: tl);

        string brief = AiCoachPromptBuilder.BuildCompactMatchBrief(match, review, recap, tl);
        Assert.InRange(brief.Length, 100, AiCoachPromptBuilder.MaxBriefChars);
        Assert.Contains(match.ChampionName, brief, StringComparison.Ordinal);
        Assert.DoesNotContain("狐狸收藏家", brief, StringComparison.Ordinal); // no enemy player name leak!
    }

    [Fact]
    public void AiCoachPromptBuilder_ReportDeskGentleAndRandomTrio()
    {
        Assert.Equal(3, AiCoachPromptBuilder.Styles.Count);
        Assert.Equal("report", AiCoachPromptBuilder.NormalizeStyle("pro"));
        Assert.Equal("report", AiCoachPromptBuilder.NormalizeStyle("blame"));
        Assert.Equal("desk", AiCoachPromptBuilder.NormalizeStyle("comedy"));
        Assert.Equal("desk", AiCoachPromptBuilder.NormalizeStyle("lpl"));

        string reportPrompt = AiCoachPromptBuilder.BuildSystemPrompt("report");
        Assert.Contains("## 1. 对局综述", reportPrompt, StringComparison.Ordinal);
        Assert.Contains("## 2. 对线与前期格局", reportPrompt, StringComparison.Ordinal);
        Assert.Contains("## 6. 下一局行动建议", reportPrompt, StringComparison.Ordinal);

        IReadOnlyList<DeskPersona> trio = AiCoachPromptBuilder.PickRandomDeskTrio(seed: 42);
        Assert.Equal(3, trio.Count);
        Assert.Equal(3, trio.Select(p => p.Id).Distinct().Count());
        string deskPrompt = AiCoachPromptBuilder.BuildSystemPrompt("desk", trio);
        Assert.All(trio, p => Assert.Contains(p.Name, deskPrompt, StringComparison.Ordinal));
        Assert.Contains("关键团战回放拆解", deskPrompt, StringComparison.Ordinal);

        Assert.Contains("禁止指责队友", AiCoachPromptBuilder.BuildSystemPrompt("gentle"), StringComparison.Ordinal);

        MatchSummary match = FixtureDataProvider.CreateMatches()[0];
        MatchTimeline tl = FixtureDataProvider.CreateTimeline(match.GameId);
        string puuid = match.Participants[2].Puuid;
        MatchReviewReport review = MatchReviewAnalyzer.Analyze(match, tl, puuid);
        PostGameRecapModel recap = PostGameRecapEngine.BuildRecap(match, puuid, lpDelta: 21, rankText: "钻石 III", timeline: tl);

        string full = AiCoachPromptBuilder.BuildFullMatchBrief(match, review, recap, tl, puuid);
        Assert.InRange(full.Length, 400, AiCoachPromptBuilder.MaxFullBriefChars);
        Assert.Contains("十人完整数据", full, StringComparison.Ordinal);
        Assert.Contains("五路 14 分钟对线差", full, StringComparison.Ordinal);
        Assert.Contains("盲僧", full, StringComparison.Ordinal);
        Assert.Contains("青钢影", full, StringComparison.Ordinal);
        Assert.DoesNotContain("狐狸收藏家", full, StringComparison.Ordinal); // anonymized by role+champion!
        Assert.DoesNotContain("松间照", full, StringComparison.Ordinal);
    }

    [Fact]
    public void ClimbTrajectoryEngine_ComputesHeatmapTiltAndLobbyBaselineRule()
    {
        IReadOnlyList<MatchSummary> matches = FixtureDataProvider.CreateClimbTrajectoryMatches();
        var mmr = new HiddenMmrEstimate(2620, 120, "偏高", 4, 0, false, [22, -16, 20, 18]);
        ClimbTrajectoryReport report = ClimbTrajectoryEngine.Compute(
            matches,
            mmr,
            currentRankScore: 2564,
            lobbyBaselineMmr: 2510,
            localOffset: TimeSpan.FromHours(8));

        Assert.Equal(matches.Count, report.Points.Count);
        Assert.Equal(56, report.Heatmap.Count); // 7 days × 8 buckets
        Assert.NotEqual("暂无数据", report.BestWindowLabel);
        Assert.NotEqual("暂无数据", report.WorstWindowLabel);
        Assert.Equal(2510, report.LobbyBaselineMmr);
        Assert.Contains("周一 18-21", report.BestWindowLabel, StringComparison.Ordinal);

        // 3 consecutive losses trigger tilt hint
        MatchSummary baseM = matches[0];
        IReadOnlyList<MatchSummary> lossStreak =
        [
            baseM with { GameId = 1, Result = "胜利", PlayedAt = "2026-12-28T18:00:00+08:00" },
            baseM with { GameId = 2, Result = "失败", PlayedAt = "2026-12-28T19:00:00+08:00" },
            baseM with { GameId = 3, Result = "失败", PlayedAt = "2026-12-28T20:00:00+08:00" },
            baseM with { GameId = 4, Result = "失败", PlayedAt = "2026-12-28T21:00:00+08:00" }
        ];
        Assert.NotNull(ClimbTrajectoryEngine.Compute(lossStreak).TiltHint);

        // Lobby baseline rule: strictly requires >= 5 ranked players
        MatchSummary sample = matches[0];
        var fourScores = sample.Participants.Take(4).ToDictionary(p => p.Puuid, _ => 2400);
        Assert.Null(ClimbTrajectoryEngine.ComputeLobbyAverageRankScore(sample, fourScores));

        var fiveScores = sample.Participants.Take(5).Select((p, idx) => (p.Puuid, Score: 2000 + idx * 100))
            .ToDictionary(x => x.Puuid, x => x.Score);
        Assert.Equal(2200.0, ClimbTrajectoryEngine.ComputeLobbyAverageRankScore(sample, fiveScores));
    }

    [Fact]
    public void MatchFilterEngine_FiltersAllComposableFacets()
    {
        IReadOnlyList<MatchSummary> matches = FixtureDataProvider.CreateMatches();

        var filtered = MatchFilterEngine.Apply(matches, new MatchFilterQuery(
            ChampionId: 103,
            Position: "MIDDLE",
            QueueId: 420,
            Result: "win",
            ItemId: 6655,
            RuneId: 8112,
            TeammateQuery: "野区巡视员",
            MinDurationMin: 20,
            MaxDurationMin: 35,
            MinDamageShare: 0.15));

        Assert.NotEmpty(filtered);
        Assert.All(filtered, m =>
        {
            Assert.Equal(103, m.ChampionId);
            Assert.Equal(420, m.QueueId);
            Assert.Equal("胜利", m.Result);
            Assert.Contains(m.Items, i => i.Id == 6655);
            Assert.Contains(m.Runes, r => r.Id == 8112);
        });

        // Teammate filter must not match self name alone.
        Assert.Empty(MatchFilterEngine.Apply(matches, new MatchFilterQuery(TeammateQuery: "第七码头")));
        // Enemy name must not match teammate filter.
        Assert.Empty(MatchFilterEngine.Apply(matches, new MatchFilterQuery(TeammateQuery: "狐狸收藏家")));

        // Multi-kill filter backed by timeline events
        MatchSummary target = matches[0];
        var tl = new MatchTimeline(
            target.GameId, 1500,
            [new(3, DomainConstants.TeamBlue, target.ChampionId), new(6, DomainConstants.TeamRed, 164), new(7, DomainConstants.TeamRed, 76)],
            [],
            [
                new("CHAMPION_KILL", 600, DomainConstants.TeamBlue, 3, 6, 0, [], target.ChampionId, 164, 7000, 7000),
                new("CHAMPION_KILL", 604, DomainConstants.TeamBlue, 3, 7, 0, [], target.ChampionId, 76, 7100, 7100)
            ]);
        var mk = MatchFilterEngine.Apply(matches, new MatchFilterQuery(OnlyMultiKill: true), new Dictionary<long, MatchTimeline> { [target.GameId] = tl });
        Assert.Single(mk);
        Assert.Equal(target.GameId, mk[0].GameId);
    }

    [Fact]
    public void HighlightBookmarkEngine_ExtractsMultiKillSoloStealTeamfightAndTurnSwing()
    {
        MatchSummary match = FixtureDataProvider.CreateMatches()[0];
        var participants = Enumerable.Range(1, 10)
            .Select(i => new MatchTimelineParticipant(
                i,
                i <= 5 ? DomainConstants.TeamBlue : DomainConstants.TeamRed,
                match.Participants[i - 1].ChampionId))
            .ToList();

        var events = new List<MatchTimelineEvent>
        {
            // Solo kill at 300s by participant 3
            new("CHAMPION_KILL", 300, DomainConstants.TeamBlue, 3, 8, 0, [], 103, 7, 7400, 7400),
            // Pentakill + teamfight at 1100..1120s
            new("CHAMPION_KILL", 1100, DomainConstants.TeamBlue, 3, 6, 1, [2], 103, 164, 7400, 7400),
            new("CHAMPION_KILL", 1104, DomainConstants.TeamBlue, 3, 7, 1, [2], 103, 76, 7400, 7400),
            new("CHAMPION_KILL", 1108, DomainConstants.TeamBlue, 3, 8, 1, [2], 103, 7, 7400, 7400),
            new("CHAMPION_KILL", 1112, DomainConstants.TeamBlue, 3, 9, 1, [2], 103, 145, 7400, 7400),
            new("CHAMPION_KILL", 1116, DomainConstants.TeamBlue, 3, 10, 1, [2], 103, 111, 7400, 7400),
            // Contested baron steal at 1300s (blue jungler takes baron then dies right after)
            new("ELITE_MONSTER_KILL", 1300, DomainConstants.TeamBlue, 2, 0, 0, [], 64, 0, 5000, 9900, MonsterType: "BARON_NASHOR"),
            new("CHAMPION_KILL", 1302, DomainConstants.TeamRed, 7, 2, 1, [8], 76, 64, 5050, 9950)
        };

        var tl = new MatchTimeline(match.GameId, 1500, participants, [], events);
        var review = new MatchReviewReport(
            match.GameId,
            match.Participants[2].Puuid,
            [], [], null, [],
            [new TurnSwingWindow(18, 20, 3200, 5, 0, ["蓝方团战"], "18:00-20:00 蓝方 +3200 经济")],
            []);

        IReadOnlyList<HighlightBookmark> bookmarks = HighlightBookmarkEngine.Extract(match, tl, review, match.Participants[2].Puuid);

        Assert.Contains(bookmarks, b => b.Kind == "solokill");
        Assert.Contains(bookmarks, b => b.Kind == "pentakill" && b.Importance == 5);
        Assert.Contains(bookmarks, b => b.Kind == "steal" && b.Importance == 5);
        Assert.Contains(bookmarks, b => b.Kind == "teamfight");
        Assert.Contains(bookmarks, b => b.Kind == "turnswing");

        // Sorted ascending by timestamp.
        for (int i = 1; i < bookmarks.Count; i++)
            Assert.True(bookmarks[i - 1].TimestampSeconds <= bookmarks[i].TimestampSeconds);
    }

    [Fact]
    public void DuoSynergyEngine_AggregatesSameTeamPairsAndIgnoresEnemiesAndLiveSnapshots()
    {
        LiveLobby lobby = FixtureDataProvider.CreateLobby();
        string selfPuuid = lobby.Ally[2].Puuid;
        string jgPuuid = lobby.Ally[1].Puuid;
        string enemyPuuid = lobby.Enemy[0].Puuid;

        IReadOnlyList<EncounterRecord> encounters =
        [
            new(101, jgPuuid, "野区巡视员", "JG", 64, "盲僧", "ally", "胜利", "2026-12-28T12:00:00+08:00",
                SelfPuuid: selfPuuid, SelfChampionId: 103, SelfChampionName: "九尾妖狐", SelfWin: true),
            new(102, jgPuuid, "野区巡视员", "JG", 64, "盲僧", "ally", "胜利", "2026-12-28T13:00:00+08:00",
                SelfPuuid: selfPuuid, SelfChampionId: 103, SelfChampionName: "九尾妖狐", SelfWin: true),
            new(103, jgPuuid, "野区巡视员", "JG", 76, "狂野女猎手", "ally", "失败", "2026-12-28T14:00:00+08:00",
                SelfPuuid: selfPuuid, SelfChampionId: 61, SelfChampionName: "发条魔灵", SelfWin: false),
            new(104, jgPuuid, "野区巡视员", "JG", 64, "盲僧", "enemy", "失败", "2026-12-28T15:00:00+08:00",
                SelfPuuid: selfPuuid, SelfChampionId: 103, SelfChampionName: "九尾妖狐", SelfWin: false),
            new(105, jgPuuid, "野区巡视员", "JG", 64, "盲僧", "ally", "胜利", "2026-12-28T16:00:00+08:00",
                SelfPuuid: selfPuuid, SelfChampionId: 103, SelfChampionName: "九尾妖狐", SelfWin: true, LiveSnapshot: true),
            new(106, enemyPuuid, "一剑霜寒", "TOP", 164, "青钢影", "ally", "胜利", "2026-12-28T16:00:00+08:00",
                SelfPuuid: selfPuuid, SelfChampionId: 103, SelfChampionName: "九尾妖狐", SelfWin: true)
        ];

        IReadOnlyList<DuoSynergyHint> hints = DuoSynergyEngine.Analyze(encounters, lobby.Ally, selfPuuid);
        DuoSynergyHint hint = Assert.Single(hints);
        Assert.Equal(jgPuuid, hint.PartnerPuuid);
        Assert.Equal(3, hint.SharedGames);
        Assert.Equal(2, hint.Wins);
        Assert.Equal(0.6667, hint.WinRate, 4);
        Assert.Equal(2, hint.TopPairs.Count);
        Assert.Equal(103, hint.TopPairs[0].SelfChampionId);
        Assert.Equal(64, hint.TopPairs[0].PartnerChampionId);
        Assert.Equal(1.0, hint.TopPairs[0].WinRate, 4);
    }

    [Fact]
    public void NativeAotJson_RoundTripsAllV41DtosAndBackwardCompatibleAppConfig()
    {
        AppConfig legacy = JsonSerializer.Deserialize("""{"version":25}""", LolJsonContext.Default.AppConfig)!;
        Assert.NotNull(legacy.Privacy);
        Assert.NotNull(legacy.AiCoach);
        Assert.False(legacy.Automation.AramAutoTrade);
        Assert.True(legacy.Automation.AramShowTeamSide);
        Assert.True(legacy.Automation.FlashOnD);
        Assert.NotEmpty(legacy.StatusMessagePresets);
        Assert.Empty(legacy.LootDisenchantWhitelist);
        Assert.Empty(legacy.MatchFilterPresets);
        Assert.False(AppConfigDefaults.MigrateInPlace(legacy)); // idempotent!

        // Round-trip every v4.1 DTO via source-generated LolJsonContext.
        void RoundTrip<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info)
        {
            string json = JsonSerializer.Serialize(value, info);
            T back = JsonSerializer.Deserialize(json, info)!;
            Assert.NotNull(back);
        }

        RoundTrip(FixtureDataProvider.CreateChampionSkins(), LolJsonContext.Default.IReadOnlyListChampionSkinEntry);
        RoundTrip(FixtureDataProvider.CreateChatPresence(), LolJsonContext.Default.ChatPresenceState);
        RoundTrip(new ProfileCustomizeRequest(103001, 29, true, [1, 2, 3], "1001", "DIAMOND", "III"), LolJsonContext.Default.ProfileCustomizeRequest);
        RoundTrip(new ClientActionResult(true, "已应用", "OK"), LolJsonContext.Default.ClientActionResult);
        RoundTrip(FixtureDataProvider.CreateLootItems(), LolJsonContext.Default.IReadOnlyListLootItemSummary);
        RoundTrip(LootAndStoreOptimizer.BuildDisenchantPlan(FixtureDataProvider.CreateLootItems()), LolJsonContext.Default.LootDisenchantPlan);
        RoundTrip(FixtureDataProvider.CreateStoreChampionOffers(), LolJsonContext.Default.IReadOnlyListStoreChampionOffer);
        RoundTrip(LootAndStoreOptimizer.SolveMaxBeUtilization(FixtureDataProvider.CreateStoreChampionOffers(), 9000), LolJsonContext.Default.BeShopPlan);
        RoundTrip(FixtureDataProvider.CreateInhouseRoster(), LolJsonContext.Default.IReadOnlyListInhousePlayerEntry);
        RoundTrip(InhouseBalancer.Balance(FixtureDataProvider.CreateInhouseRoster()).ToList(), LolJsonContext.Default.ListInhouseBalanceOption);
        RoundTrip(new AramTradeDecision("accept", "test", 103, 61), LolJsonContext.Default.AramTradeDecision);
        RoundTrip(FixtureDataProvider.CreateSampleAiCoachReport(), LolJsonContext.Default.AiCoachReport);
        RoundTrip(ClimbTrajectoryEngine.Compute(FixtureDataProvider.CreateClimbTrajectoryMatches()), LolJsonContext.Default.ClimbTrajectoryReport);
        RoundTrip(new MatchFilterPreset("p1", "中路阿狸", new MatchFilterQuery(ChampionId: 103, Position: "MIDDLE", OnlyMultiKill: true)), LolJsonContext.Default.MatchFilterPreset);
        RoundTrip(FixtureDataProvider.CreateHighlightBookmarks().ToList(), LolJsonContext.Default.ListHighlightBookmark);
        RoundTrip(FixtureDataProvider.CreateDuoSynergies().ToList(), LolJsonContext.Default.ListDuoSynergyHint);
    }
}

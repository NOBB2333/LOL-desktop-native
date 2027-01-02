using System.Net;
using System.Text.Json;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Fixtures;
using LolDesktop.Core.Logic;
using LolDesktop.Core.Logic.Analytics;
using LolDesktop.Core.Logic.Champions;
using LolDesktop.Core.Logic.Encounters;
using LolDesktop.Core.Logic.Live;
using LolDesktop.Core.Logic.Matches;
using LolDesktop.Core.Logic.Shortcuts;
using LolDesktop.Core.Logic.Tags;
using LolDesktop.Core.Storage;
using LolDesktop.Lcu;
using LolDesktop.Services;
using Xunit;

namespace LolDesktop.Tests;

public sealed class ParityAndReferenceTests
{
    [Fact]
    public void BpTimerLogic_FreezesDuringPlanningAndSubtractsElapsedDuringBanPick()
    {
        var planning = BpTimerLogic.ComputeRemainingSeconds(
            adjustedTimeLeftMs: 25_000,
            internalNowInEpochMs: 1_000_000,
            nowEpochMs: 1_005_000,
            timerPhase: "PLANNING");
        Assert.False(planning.CountdownActive);
        Assert.False(planning.IsActionablePhase);

        var banPick = BpTimerLogic.ComputeRemainingSeconds(
            adjustedTimeLeftMs: 25_000,
            internalNowInEpochMs: 1_000_000,
            nowEpochMs: 1_005_000,
            timerPhase: "BAN_PICK");
        Assert.True(banPick.CountdownActive);
        Assert.True(banPick.IsActionablePhase);
        Assert.InRange(banPick.RemainingSeconds, 19.9, 20.1);
    }

    [Fact]
    public void TeamDamageBalance_ClassifiesPhysicalMagicAndBalanced()
    {
        var phys = TeamDamageBalance.EvaluateByDamageTypes(["kPhysical", "kPhysical", "kPhysical", "kMixed", "kPhysical"]);
        Assert.Equal("偏物理", phys.Assessment);
        Assert.True(phys.PhysicalShare > 0.7);

        var mag = TeamDamageBalance.EvaluateByDamageTypes(["kMagic", "kMagic", "kMagic", "kMagic"]);
        Assert.Equal("偏魔法", mag.Assessment);
        Assert.True(mag.MagicShare > 0.7);

        var bal = TeamDamageBalance.EvaluateByDamageTypes(["kPhysical", "kMagic", "kPhysical", "kMagic"]);
        Assert.Equal("均衡", bal.Assessment);
    }

    [Fact]
    public void HiddenMmrEstimator_DetectsAndHalvesDoubleLpCards()
    {
        // Median win = 20, one doubled win = 40 (should be halved to 20 -> avgWin=20, avgLoss=20 -> offset=0)
        var deltas = new[] { 20, -20, 21, -19, 40, -21, 19, -20 };
        HiddenMmrEstimate est = HiddenMmrEstimator.Estimate(deltas, currentRankScore: 1600);
        Assert.Equal(1, est.DoubledGamesDetected);
        Assert.InRange(est.OffsetFromRank, -50, 50);
        Assert.Equal("持平", est.Label);

        // Fallback to lobby average when samples < MinRecords
        HiddenMmrEstimate fallback = HiddenMmrEstimator.Estimate([25, -18], currentRankScore: 1600, lobbyAverageScore: 1750);
        Assert.True(fallback.FallbackToLobby);
        Assert.Equal(1750, fallback.EstimatedMmr);
    }

    [Fact]
    public void TeamStatsLogic_ComputeBsiRewardsEvenTeamsOverHighVariance()
    {
        double? even = TeamStatsLogic.ComputeBsi([70, 70, 70, 70, 70]);
        double? spiky = TeamStatsLogic.ComputeBsi([100, 62.5, 62.5, 62.5, 62.5]);
        Assert.NotNull(even);
        Assert.NotNull(spiky);
        Assert.True(even!.Value > spiky!.Value);
    }

    [Fact]
    public void WinProbAndDeathAttribution_RunDeterministicallyOnFixtureTimeline()
    {
        MatchTimeline tl = FixtureDataProvider.CreateTimeline(90001001, new FixturePreviewOptions(FrameDamage: true));
        var curve = WinProbEngine.ComputeCurve(tl);
        Assert.NotEmpty(curve);
        Assert.All(curve, pt => Assert.InRange(pt.BlueWinProb, 0.0, 1.0));

        var turns = WinProbEngine.FindTurningPoints(tl, curve);
        Assert.True(turns.Count <= 3);

        var deaths = DeathAttributionEngine.AnalyzeDeaths(tl, victimParticipantId: 1);
        Assert.All(deaths, d =>
        {
            Assert.InRange(d.OutnumberedFactor, 0.5, 1.0);
            Assert.False(string.IsNullOrWhiteSpace(d.Kind));
        });

        var sub = DeathAttributionEngine.ComputeRoleSubScores("MIDDLE", hasLanes: true, new Dictionary<string, double?>
        {
            ["gpm"] = 0.8,
            ["csm"] = 0.9,
            ["deathCostPerMin"] = -0.5,
            ["objectiveDamagePerMin"] = 0.6,
            ["visionPerMin"] = 0.3,
            ["roamKills"] = 0.4
        });
        Assert.True(sub.Overall > 0);
    }

    [Fact]
    public void MatchExportFormatter_ProducesValidJsonAndBomCsv()
    {
        MatchSummary m = FixtureDataProvider.CreateMatches().First();
        string json = MatchExportFormatter.FormatJson(m);
        using (JsonDocument doc = JsonDocument.Parse(json))
        {
            Assert.Equal(m.GameId, doc.RootElement.GetProperty("gameId").GetInt64());
        }

        string csv = MatchExportFormatter.FormatCsv(m);
        Assert.StartsWith("\uFEFF", csv);
        Assert.Contains(m.ChampionName, csv);
        Assert.True(csv.Split('\n').Length >= m.Participants.Count + 1);
    }

    [Fact]
    public void TagExportService_ValidatesTypeAndVersionGuard()
    {
        string json = TagExportService.Export([new TaggedPlayerExportItem("puuid-1", ["稳健", "别抓下"], 1700000000)]);
        TagImportResult ok = TagExportService.ParseAndValidate(json);
        Assert.True(ok.Ok);
        Assert.Single(ok.Entries);

        string badVersion = json.Replace("\"databaseVersion\":1", "\"databaseVersion\":99")
            .Replace("\"databaseVersion\": 1", "\"databaseVersion\": 99");
        TagImportResult rejected = TagExportService.ParseAndValidate(badVersion);
        Assert.False(rejected.Ok);
    }

    [Fact]
    public void TeamUpEvidence_CapturesExactSharedGameIds()
    {
        var groups = TeamUpEvidence.ComputeEvidenceGroups(
            [
                (101, ["a", "b", "c"]),
                (102, ["a", "b"]),
                (103, ["a", "b", "d"]),
                (104, ["a", "c"])
            ],
            ["a", "b", "c", "d"],
            threshold: 3);

        TeamUpEvidenceGroup ab = Assert.Single(groups);
        Assert.Contains("a", ab.Puuids);
        Assert.Contains("b", ab.Puuids);
        Assert.Equal([101L, 102L, 103L], ab.SharedGameIds.OrderBy(x => x).ToArray());
    }

    [Fact]
    public void LolDatabase_SaveMatchSummarySafe_NeverOverwritesFullDetailWithHistoryRow()
    {
        string path = Path.Combine(Path.GetTempPath(), $"lol-test-{Guid.NewGuid():N}.sqlite3");
        try
        {
            using (var db = new LolDatabase(path))
            {
                MatchSummary full = FixtureDataProvider.CreateMatches().First();
                Assert.True(full.Participants.Count >= 2);
                Assert.True(db.SaveMatchSummarySafe(full));

                MatchSummary slim = full with { Participants = [full.Participants[0]] };
                Assert.False(db.SaveMatchSummarySafe(slim));

                string? reloadedJson = db.Get("matchCache", full.GameId.ToString());
                Assert.NotNull(reloadedJson);
                MatchSummary? reloaded = JsonSerializer.Deserialize(reloadedJson!, LolDesktop.Core.Serialization.LolJsonContext.Default.MatchSummary);
                Assert.NotNull(reloaded);
                Assert.True(reloaded!.Participants.Count >= 2);

                var prefs = new UiPreferences(RailCollapsed: true, RecentLimit: 9, RecentColumns: 2, MatchViewMode: "index", SeenAnnouncementId: "2026-12-01-test");
                db.SaveUiPreferences(prefs);
                Assert.Equal(prefs, db.GetUiPreferences());

                db.SaveFriendLastGame("f1", "2026-12-30T10:00:00Z", nowSeconds: 1000);
                var hit = db.GetFriendLastGame("f1", nowSeconds: 1000 + 3600);
                Assert.True(hit.Found);
                Assert.Equal("2026-12-30T10:00:00Z", hit.LastGameAt);
                var expired = db.GetFriendLastGame("f1", nowSeconds: 1000 + 25_000);
                Assert.False(expired.Found);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void LcuRemoteParsers_HandleAramBalanceMatchupsHeroListPatchFreshnessAnd404Rule()
    {
        Assert.True(LcuHttpClient.IsSummonerNotFound(HttpStatusCode.NotFound, "{\"errorCode\":\"RPC_ERROR\",\"message\":\"SummonerNotFound\"}"));
        Assert.False(LcuHttpClient.IsSummonerNotFound(HttpStatusCode.InternalServerError, "SummonerNotFound"));

        string aramJson = """
        {"data":[{"champion_id":103,"damage_dealt":105,"damage_taken":95,"attack_speed":100,"cooldown_reduction":0,"healing":100,"tenacity":0,"shield_amount":100,"energy_regen":100,"area_of_effect_damage":100}]}
        """;
        var aram = OpggClient.ParseAramBalance(aramJson);
        Assert.Single(aram);
        Assert.Equal("buffed", aram[0].OverallStatus);
        Assert.Equal(105, aram[0].DamageDealt);
        Assert.Equal(95, aram[0].DamageTaken);
        Assert.Null(aram[0].AttackSpeed);

        string matchupJson = """
        {"meta":{"version":"15.24"},"data":[{"champion_id":64,"play":200,"win":110,"lane_kill_rate":0.54}]}
        """;
        var counters = OpggClient.ParseMatchupCounters(matchupJson, championId: 103);
        Assert.Single(counters);
        Assert.Equal(64, counters[0].OpponentChampionId);
        Assert.InRange(counters[0].WinRate, 0.54, 0.56);

        string heroJs = """
        {"hero":[{"heroId":"64","alias":"LeeSin","keywords":"李青,盲僧,瞎子,LeeSin"}]}
        """;
        var heroes = HeroListClient.ParseHeroList(heroJs);
        Assert.True(heroes.TryGetValue(64, out var entry));
        Assert.Equal("LeeSin", entry.Alias);
        Assert.Contains("瞎子", entry.Keywords);

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Assert.True(CnPatchNotesClient.IsFresh(now - 3600, now));
        Assert.False(CnPatchNotesClient.IsFresh(now - 30 * 86400, now));
    }

    [Fact]
    public async Task FixtureBackend_SupportsNewParityContracts()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"lol-fix-{Guid.NewGuid():N}.sqlite3");
        string appDir = Path.Combine(Path.GetTempPath(), $"lol-dir-{Guid.NewGuid():N}");
        Directory.CreateDirectory(appDir);
        try
        {
            using (var db = new LolDatabase(dbPath))
            {
                var paths = new AppPaths(appDir, Path.Combine(appDir, "config.json"), dbPath);
                using var backend = new FixtureBackendService(db, paths, new FixturePreviewOptions());

                CancellationToken ct = TestContext.Current.CancellationToken;
                var aram = await backend.GetAramBalanceAsync(ct: ct);
                Assert.NotEmpty(aram);

                var champs = await backend.GetModeChampionsAsync("ranked", ct: ct);
                Assert.NotEmpty(champs);
                Assert.All(champs, c => Assert.StartsWith("T", c.Tier));

                var patch = await backend.GetLatestPatchNoteAsync(ct);
                Assert.NotNull(patch);

                var replay = await backend.GetReplayStatusAsync(90001001, ct: ct);
                Assert.True(replay.Available);

                var filtered = await backend.GetMatchHistoryFilteredAsync(null, 1, 5, new MatchFilterOptions(ResultFilter: "win"), ct);
                Assert.All(filtered.Matches, m => Assert.Equal("胜利", m.Result));

                string exported = backend.ExportPlayerTagsJson();
                Assert.True(backend.ImportPlayerTagsJson(exported).Ok);

                DashboardSnapshot dash = await backend.GetDashboardAsync(ct);
                Assert.NotNull(dash.HiddenMmr);
                Assert.True(dash.HiddenMmr!.SampleCount >= 10);
                Assert.Equal(1, dash.HiddenMmr.DoubledGamesDetected);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(appDir)) Directory.Delete(appDir, recursive: true);
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public void Version4_CoreHelpers_NicknamesRoleSortRegionsAndEncounterPlaceholder()
    {
        Assert.Equal("4.1.0", DomainConstants.AppVersion);

        Assert.Equal("已连接", FormatUtils.ConnectionStatusLabel(ConnectionStatus.Connected));
        Assert.Equal("连接中…", FormatUtils.ConnectionStatusLabel(ConnectionStatus.Connecting));
        Assert.Equal("连接异常", FormatUtils.ConnectionStatusLabel(ConnectionStatus.Error));
        Assert.Equal("未连接", FormatUtils.ConnectionStatusLabel(ConnectionStatus.Disconnected));

        Assert.Equal("自动接受", FormatUtils.AutomationActionLabel("accept"));
        Assert.Equal("自动接受", FormatUtils.AutomationActionLabel("ready-check"));
        Assert.Equal("自动选人", FormatUtils.AutomationActionLabel("pick"));
        Assert.Equal("自动禁人", FormatUtils.AutomationActionLabel("ban"));
        Assert.Equal("预选英雄", FormatUtils.AutomationActionLabel("hover"));
        Assert.Equal("大乱斗换人", FormatUtils.AutomationActionLabel("aram-swap"));

        Assert.Equal(8, FormatUtils.CnRegionOverview.Count);
        Assert.Contains(FormatUtils.CnRegionOverview, g => g.Code == "NJ100" && g.LegacyServers.Contains("祖安"));
        Assert.Contains(FormatUtils.CnRegionOverview, g => g.Code == "BGP2" && g.Name == "峡谷之巅");

        var dynamicEntries = new Dictionary<int, (string Alias, IReadOnlyList<string> Keywords)>
        {
            [64] = ("LeeSin", ["动态测试瞎子", "盲僧"])
        };
        Assert.Equal(1, ChampionNicknames.MergeDynamicKeywords(dynamicEntries));
        Assert.Contains("动态测试瞎子", ChampionNicknames.GetNicknames("LeeSin"));
        Assert.True(ChampionNicknames.Matches("盲僧", "LeeSin", "动态测试瞎子"));

        // SortByRoleOrder: keeps order during ChampSelect/ReadyCheck, sorts TOP->JG->MID->BOT->SUP (with Smite fallback) outside
        var baseLobby = FixtureDataProvider.CreateLobby();
        PlayerProfile MakePlayer(string id, string pos, int spellId = 14) =>
            baseLobby.Ally[0] with { Puuid = id, RosterKey = id, AssignedPosition = pos, SummonerSpells = [new(spellId), new(4)] };

        IReadOnlyList<PlayerProfile> unsorted =
        [
            MakePlayer("sup", "UTILITY"),
            MakePlayer("jg-smite", "", spellId: DomainConstants.SmiteSpellId),
            MakePlayer("mid", "MIDDLE"),
            MakePlayer("top", "TOP"),
            MakePlayer("bot", "BOTTOM")
        ];

        var inBp = LivePanelLogic.SortByRoleOrder(unsorted, "ChampSelect");
        Assert.Equal(["sup", "jg-smite", "mid", "top", "bot"], inBp.Select(p => p.Puuid).ToArray());

        var inReady = LivePanelLogic.SortByRoleOrder(unsorted, "ReadyCheck");
        Assert.Equal(["sup", "jg-smite", "mid", "top", "bot"], inReady.Select(p => p.Puuid).ToArray());

        var inGame = LivePanelLogic.SortByRoleOrder(unsorted, "InProgress");
        Assert.Equal(["top", "jg-smite", "mid", "bot", "sup"], inGame.Select(p => p.Puuid).ToArray());

        // ShortcutEngine {encounter} resolves real summary when provided
        var encMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [baseLobby.Ally[0].Puuid] = "共 3 局（同队 2 / 对面 1）"
        };
        string rendered = ShortcutEngine.RenderForPlayer("{name}: {encounter}", baseLobby.Ally[0], "我方", encounterSummaryByPuuid: encMap);
        Assert.Contains("共 3 局（同队 2 / 对面 1）", rendered);
        string fallbackRendered = ShortcutEngine.RenderForPlayer("{name}: {encounter}", baseLobby.Ally[0], "我方");
        Assert.Contains("暂无本地遇到记录", fallbackRendered);
    }

    [Fact]
    public void EncounterEngine_DecidedWinRateAndFormattingAndFuzzyScore()
    {
        var clock = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        IReadOnlyList<EncounterRecord> undecidedOnly =
        [
            new(1001, "p-undecided", "Ghost", "CN1", 103, "阿狸", "ally", null, clock.ToString("O"), SelfWin: null),
            new(1002, "p-undecided", "Ghost", "CN1", 61, "发条", "enemy", null, clock.AddDays(-2).ToString("O"), SelfWin: null)
        ];
        IReadOnlyList<EncounterRecord> mixed =
        [
            new(2001, "p-mixed", "Faker", "KR1", 103, "阿狸", "ally", "胜利", clock.ToString("O"), SelfWin: true),
            new(2002, "p-mixed", "Faker", "KR1", 61, "发条", "enemy", "失败", clock.AddDays(-1).ToString("O"), SelfWin: false),
            new(2003, "p-mixed", "Faker", "KR1", 7, "乐芙兰", "ally", null, clock.AddDays(-5).ToString("O"), SelfWin: null)
        ];

        var relationships = EncounterEngine.AggregateRelationships([.. undecidedOnly, .. mixed], now: clock);
        var relUndecided = Assert.Single(relationships, r => r.Puuid == "p-undecided");
        Assert.Equal(2, relUndecided.TotalGames);
        Assert.Equal(0, relUndecided.DecidedGames);
        Assert.Equal(0, relUndecided.TotalWins);
        Assert.Equal(0, relUndecided.TotalLosses);
        Assert.Null(relUndecided.WinRate);
        Assert.Equal("队友 1 · 对手 1", EncounterEngine.FormatRelationBreakdown(relUndecided));

        var relMixed = Assert.Single(relationships, r => r.Puuid == "p-mixed");
        Assert.Equal(3, relMixed.TotalGames);
        Assert.Equal(2, relMixed.DecidedGames);
        Assert.Equal(1, relMixed.TotalWins);
        Assert.Equal(1, relMixed.TotalLosses);
        Assert.Equal(0.5, relMixed.WinRate);
        Assert.Equal("队友 2 · 对手 1", EncounterEngine.FormatRelationBreakdown(relMixed));

        // FormatLastSeenLabel
        Assert.Equal("今天", EncounterEngine.FormatLastSeenLabel(0, clock.ToString("O")));
        Assert.Equal("昨天", EncounterEngine.FormatLastSeenLabel(1, clock.ToString("O")));
        Assert.Equal("5 天前", EncounterEngine.FormatLastSeenLabel(5, clock.ToString("O")));
        Assert.Equal("2 个月前", EncounterEngine.FormatLastSeenLabel(60, clock.ToString("O")));
        Assert.Equal("—", EncounterEngine.FormatLastSeenLabel(0, null));
        Assert.Equal("—", EncounterEngine.FormatLastSeenLabel(5, "  "));

        // ShortDateTime / FullDateTime (including legacy .+123Z format)
        Assert.Equal("—", FormatUtils.ShortDateTime(null));
        Assert.Equal("—", FormatUtils.FullDateTime("  "));
        Assert.NotEqual("—", FormatUtils.ShortDateTime("2026-12-30T13:00:00.+123Z"));
        Assert.Matches(@"^\d{2}-\d{2} \d{2}:\d{2}$", FormatUtils.ShortDateTime(clock.ToString("O")));
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}$", FormatUtils.FullDateTime(clock.ToString("O")));

        // RelationLabel honors latestSelfGameId when it matches the latest encounter
        Assert.Equal("上局队友", EncounterEngine.RelationLabel(mixed, "p-mixed", latestSelfGameId: 2001));
        Assert.Equal("遇到过 3", EncounterEngine.RelationLabel(mixed, "p-mixed", latestSelfGameId: 2002));
        Assert.Equal("上局对手", EncounterEngine.RelationLabel([mixed[1], mixed[2]], "p-mixed", latestSelfGameId: 2002));
        Assert.Equal("遇到过 3", EncounterEngine.RelationLabel(mixed, "p-mixed", latestSelfGameId: 9999));

        // Fixture player EncounterCount / LastEncounteredAt stay coherent with CreateEncounters()
        var fixLobby = FixtureDataProvider.CreateLobby();
        var fixEnc = FixtureDataProvider.CreateEncounters();
        var fixCounts = fixEnc.GroupBy(e => e.Puuid, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(x => x.GameId).Distinct().Count(), StringComparer.OrdinalIgnoreCase);
        foreach (PlayerProfile fp in fixLobby.Ally.Concat(fixLobby.Enemy))
        {
            int expected = fixCounts.TryGetValue(fp.Puuid, out int c) ? c : 0;
            Assert.Equal(expected, fp.EncounterCount);
            if (expected > 0)
                Assert.False(string.IsNullOrWhiteSpace(fp.LastEncounteredAt));
            else
                Assert.Null(fp.LastEncounteredAt);
        }

        // ScorePlayerName: exact > prefix > contains > subsequence > miss
        int exactRiotId = EncounterEngine.ScorePlayerName(" Faker#KR1 ", "Faker", "KR1");
        int exactName = EncounterEngine.ScorePlayerName("faker", "Faker", "KR1");
        int prefix = EncounterEngine.ScorePlayerName("fak", "Faker", "KR1");
        int contains = EncounterEngine.ScorePlayerName("ker", "Faker", "KR1");
        int subsequence = EncounterEngine.ScorePlayerName("fkr", "Faker", "KR1");
        int miss = EncounterEngine.ScorePlayerName("zzz", "Faker", "KR1");
        int empty = EncounterEngine.ScorePlayerName("   ", "Faker", "KR1");

        Assert.Equal(100, exactRiotId);
        Assert.Equal(90, exactName);
        Assert.Equal(70, prefix);
        Assert.Equal(50, contains);
        Assert.Equal(25, subsequence);
        Assert.Equal(0, miss);
        Assert.Equal(0, empty);
        Assert.True(exactRiotId > exactName && exactName > prefix && prefix > contains && contains > subsequence && subsequence > miss);
    }

    [Fact]
    public void ChampionNicknames_MatchesChinesePinyinInitialsAndNewChampions()
    {
        string[] malphiteQueries = ["石头人", "shitouren", "str", "mofeite", "mft", "ryjs", "malphite", "Shi Tou Ren"];
        foreach (string q in malphiteQueries)
            Assert.True(ChampionNicknames.Matches("熔岩巨兽", "Malphite", q), $"Malphite failed query: {q}");

        string[] leeSinQueries = ["瞎子", "xiazi", "xz", "mangseng", "ms", "盲僧", "李青"];
        foreach (string q in leeSinQueries)
            Assert.True(ChampionNicknames.Matches("盲僧", "LeeSin", q), $"LeeSin failed query: {q}");

        string[] yasuoQueries = ["ys", "yasuo", "亚索", "jfjh", "疾风剑豪", "风男", "托儿索"];
        foreach (string q in yasuoQueries)
            Assert.True(ChampionNicknames.Matches("疾风剑豪", "Yasuo", q), $"Yasuo failed query: {q}");

        // Popular classics & newer champions
        Assert.True(ChampionNicknames.Matches("探险家", "Ezreal", "ez"));
        Assert.True(ChampionNicknames.Matches("牛头酋长", "Alistar", "nt"));
        Assert.True(ChampionNicknames.Matches("蒸汽机器人", "Blitzcrank", "jqr"));
        Assert.True(ChampionNicknames.Matches("无极剑圣", "MasterYi", "js"));
        Assert.True(ChampionNicknames.Matches("诺克萨斯之手", "Darius", "ns"));
        Assert.True(ChampionNicknames.Matches("影流之主", "Zed", "etj"));
        Assert.True(ChampionNicknames.Matches("双界灵兔", "Aurora", "all"));
        Assert.True(ChampionNicknames.Matches("铁血狼母", "Ambessa", "lm"));
        Assert.True(ChampionNicknames.Matches("炽炎雏龙", "Smolder", "xnl"));
        Assert.True(ChampionNicknames.Matches("灵罗娃娃", "Gwen", "gw"));
        Assert.True(ChampionNicknames.Matches("虚空女皇", "Belveth", "bews"));
        Assert.True(ChampionNicknames.Matches("铁铠冥魂", "Mordekaiser", "tn"));
        Assert.True(ChampionNicknames.Matches("祖安狂人", "DrMundo", "md"));
        Assert.True(ChampionNicknames.Matches("虚空之眼", "Velkoz", "dy"));
        Assert.True(ChampionNicknames.Matches("德邦总管", "XinZhao", "zx"));
        Assert.True(ChampionNicknames.Matches("生化魔人", "Zac", "zk"));
        Assert.True(ChampionNicknames.Matches("祖安花火", "Zeri", "zl"));

        // Fixture includes the added classic champions without shifting existing 14
        Assert.Contains(FixtureDataProvider.Champions, c => c.Id == 54 && c.Alias == "Malphite");
        Assert.Contains(FixtureDataProvider.Champions, c => c.Id == 157 && c.Alias == "Yasuo");
        Assert.Contains(FixtureDataProvider.Champions, c => c.Id == 86 && c.Alias == "Garen");
        Assert.Equal(24, FixtureDataProvider.Champions.Count);

        // Dynamic unindexed champion name still supports pinyin & initials
        Assert.True(ChampionNicknames.Matches("熔岩巨兽", "CustomUnindexed", "rongyanjushou"));
        Assert.True(ChampionNicknames.Matches("熔岩巨兽", "CustomUnindexed", "ryjs"));
        Assert.False(ChampionNicknames.Matches("熔岩巨兽", "Malphite", "zzznomatch"));
    }

    [Fact]
    public void TimelineEngineAndStructuresMap_ZeroAllocFillMethodsMatchAllocatingApis()
    {
        MatchTimeline tl = FixtureDataProvider.CreateTimeline(880210);
        double[] timestamps = [0, 30, 60, 90, 612, 1195, 1455, tl.DurationSeconds + 120];
        MapPoint[] posBuf = new MapPoint[10];
        var historyBuf = new List<MapPoint>(32);

        foreach (double t in timestamps)
        {
            MapPoint[] expectedPos = TimelineEngine.AnimatedPositions(tl.Frames, t);
            TimelineEngine.FillAnimatedPositions(tl.Frames, t, posBuf);
            Assert.Equal(expectedPos, posBuf);

            for (int seat = 0; seat < 10; seat++)
            {
                IReadOnlyList<MapPoint> expectedHist = TimelineEngine.PositionHistory(tl.Frames, t, seat);
                TimelineEngine.FillPositionHistory(tl.Frames, t, seat, historyBuf);
                Assert.Equal(expectedHist, historyBuf);
            }
        }

        // Empty frames fallback
        TimelineEngine.FillAnimatedPositions([], 45, posBuf);
        Assert.All(posBuf, p => Assert.False(p.IsKnown));
        Assert.Null(TimelineEngine.FramePairAt([], 45));

        // Unsorted building kill events including inhibitor respawn + re-destroy
        List<MatchTimelineEvent> events =
        [
            new("BUILDING_KILL", 1400, DomainConstants.TeamBlue, 1, 0, 0, [], 266, 0, 11598, 11667, BuildingType: "INHIBITOR_BUILDING", LaneType: "MID_LANE"),
            new("BUILDING_KILL", 1000, DomainConstants.TeamBlue, 1, 0, 0, [], 266, 0, 11598, 11667, BuildingType: "INHIBITOR_BUILDING", LaneType: "MID_LANE"),
            new("BUILDING_KILL", 1220, DomainConstants.TeamBlue, 2, 0, 0, [], 64, 0, 13052, 12612, BuildingType: "TOWER_BUILDING", TowerType: "NEXUS_TURRET", LaneType: "MID_LANE"),
            new("BUILDING_KILL", 1200, DomainConstants.TeamBlue, 2, 0, 0, [], 64, 0, 12611, 13084, BuildingType: "TOWER_BUILDING", TowerType: "NEXUS_TURRET", LaneType: "MID_LANE"),
            new("BUILDING_KILL", 560, DomainConstants.TeamRed, 6, 0, 0, [], 164, 0, 981, 10441, BuildingType: "TOWER_BUILDING", TowerType: "OUTER_TURRET", LaneType: "TOP_LANE")
        ];

        int[] stateBuf = new int[StructuresMap.All.Count];
        foreach (double t in new[] { 0.0, 560.0, 1100.0, 1210.0, 1300.0, 1450.0, 1700.0 })
        {
            IReadOnlyList<StructureState> expected = StructuresMap.StatesAt(events, t);
            StructuresMap.FillStatesAt(events, t, stateBuf);
            Assert.Equal(expected.Count, stateBuf.Length);
            for (int i = 0; i < expected.Count; i++)
            {
                if (expected[i].IsDown)
                    Assert.Equal(expected[i].DownSinceSeconds!.Value, stateBuf[i]);
                else
                    Assert.Equal(-1, stateBuf[i]);
            }
        }
    }
}

using System.Net;
using System.Text;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Storage;
using LolDesktop.Lcu;
using Xunit;

namespace LolDesktop.Tests;

public sealed class LcuClientsTier12Tests
{
    private static readonly IReadOnlyDictionary<int, string> SampleNames = new Dictionary<int, string>
    {
        [64] = "盲僧",
        [103] = "阿狸",
        [142] = "佐伊",
        [157] = "亚索",
        [238] = "劫",
        [901] = "斯莫德"
    };

    private static string QqEnvelope(string innerJson, int code = 0, string msg = "")
    {
        string serializedInner = System.Text.Json.JsonSerializer.Serialize(
            innerJson, LolDesktop.Core.Serialization.LolJsonContext.Default.String);
        return "{\"code\":" + code + ",\"msg\":\"" + msg + "\",\"data\":{\"_fieldValues\":{},\"result\":" + serializedInner + "}}";
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    // ---- #1 QQ101 Rift & Mayhem ----

    [Fact]
    public void Qq101_ParseLatestPatch_PrefersMajorMinor()
    {
        const string json = """
            {"code":0,"msg":"","data":[{"id":"1","name":"16.24-hotfix"},{"id":"2","name":"16.24"},{"id":"3","name":"16.23"}]}
            """;
        Assert.Equal("16.24", Qq101Client.ParseLatestPatch(json));
        Assert.Null(Qq101Client.ParseLatestPatch("""{"code":1,"msg":"err","data":[]}"""));
    }

    [Fact]
    public void Qq101_ParseRiftGuide_DecodesKeystonesFlashSpellsAndLowSample()
    {
        string runes = QqEnvelope("""
            {"dtstatdate":"20261220","rune_top_details":"2_8992_zj_8992,8226,8210,8237,8106,8139,5005,5008,5001_5.61_49.74_100#1_9923_ws_9923,8139,8140,8106,8210,8226,5008,5008,5001_1.08_54.34_50"}
            """);
        string build = QqEnvelope("""
            {"starting_details":"1056,2003_1_60.5_51.2","shoes_details":"3020_1_72.0_52.1","core_details":"6655,4645,3089_1_35.0_54.8"}
            """);
        string skills = QqEnvelope("""
            {"detaildetails":"1,3,2:68.0:52.3@1,3,2,1,1,4,1,3,1,3,4,3,3,2,2_55.0_53.1"}
            """);
        string spells = QqEnvelope("""
            {"data_details":"14_4_52.4_62.1#12_4_51.2_33.5"}
            """);
        string partners = QqEnvelope("""
            {"data_details":"1_64_55.2_420"}
            """);
        string matchups = QqEnvelope("""
            {"high_op_details":"1_901_64.16_6.56","low_op_details":"1_142_43.92_-1"}
            """);
        string lanes = QqEnvelope("""
            {"lane_details":"MIDDLE：12.5_52.15_23.19_T1_1_91.2#TOP：1.2_48.0_1.0_T4_20_8.8"}
            """);

        ChampionBuildGuide? guide = Qq101Client.ParseRiftGuide(
            103, "middle", "16.24", runes, build, skills, spells, partners, matchups, lanes, SampleNames);

        Assert.NotNull(guide);
        Assert.Equal("qq101", guide!.Source);
        Assert.Equal("ranked", guide.Mode);
        Assert.Equal("MIDDLE", guide.Position);
        Assert.Equal("16.24", guide.Patch);
        Assert.Equal(150, guide.SampleGames);
        Assert.True(guide.LowSample); // 150 < 200!
        Assert.Equal(0.5215, guide.WinRate, 4);
        Assert.Equal(0.125, guide.PickRate, 4);
        Assert.Equal(0.2319, guide.BanRate, 4);

        // Rank sorted; non-range keystones 9923 -> 8100, 8992 -> 8200.
        Assert.Equal(2, guide.Runes.Count);
        Assert.Equal(8100, guide.Runes[0].PrimaryStyleId);
        Assert.Equal(8200, guide.Runes[0].SubStyleId);
        Assert.Equal(8200, guide.Runes[1].PrimaryStyleId);
        Assert.Equal(8100, guide.Runes[1].SubStyleId);

        Assert.Equal([4, 14], guide.Spells[0].SpellIds); // Flash normalized first!
        Assert.Equal(["Q", "E", "W"], guide.SkillOrders[0].MaxPriority);
        Assert.Equal("Q", guide.SkillOrders[0].Sequence[0]);
        Assert.Equal("R", guide.SkillOrders[0].Sequence[5]);
        Assert.Equal("盲僧", guide.Synergies[0].ChampionName);
        Assert.Equal(2, guide.Matchups.Count);
        Assert.Equal("斯莫德", guide.Matchups[0].OpponentName);
        Assert.Equal("佐伊", guide.Matchups[1].OpponentName);
        Assert.False(guide.Matchups[0].TwoSidedVerified);
    }

    [Fact]
    public void Qq101_ParseMayhemGuideAndRankings_MapsRaritiesWeaponsAndFilters()
    {
        string overview = QqEnvelope("""{"datadetails":"103_S_54.2_1200_14.5_2214_1"}""");
        string augments = QqEnvelope("""{"data_details":"1_1134_3_1.2_5000_58.9_4.1_7.2_8.0_S#2_2200_2_0.9_1800_54.1_1.8_3.0_4.0_A#3_3300_1_0.5_900_51.0_-0.5_1.0_2.0_B"}""");
        string weapons = QqEnvelope("""{"data_details":"1_99001_1400_840_60.0_12.5#2_99002_20_10_50.0_0.5"}""");
        string combos = QqEnvelope("""
            {"shoes_details":"3020_1_55.0_2.0_40.0_1200","triple_details":"6655,4645,3089_1_59.2_4.5_18.0_800#3003,3157,3089_2_62.0_6.0_5.0_100"}
            """);
        // Includes both 6-column (no fit) and 7-column (with fit) rows from real QQ101 data.
        string items = QqEnvelope("""{"datadetails":"123430_56.94_1.0_31074_17695_高样本#3003_53.7_3.1_2.0_600_322_高样本"}""");
        string spells = QqEnvelope("""{"datadetails":"32,4_1_55.1_1.2_61.0_1800#1,2_2_40.0_-1.0_0.4_20"}""");
        string relations = QqEnvelope("""{"ally_details":"64_1_60.1_5.2_450","counter_details":"238_1_58.0_3.0_300","countered_details":"142_1_44.0_-4.0_280"}""");

        ChampionBuildGuide? guide = Qq101Client.ParseMayhemGuide(
            103, "16.24", overview, augments, weapons, combos, items, spells, relations, SampleNames);

        Assert.NotNull(guide);
        Assert.Equal("mayhem", guide!.Mode);
        Assert.Equal("qq101", guide.Source);
        Assert.Equal("ALL", guide.Position);
        Assert.Equal(2214, guide.SampleGames);
        Assert.False(guide.LowSample);

        Assert.Equal(3, guide.Augments.Count);
        Assert.Equal("prismatic", guide.Augments[0].Rarity);
        Assert.Equal("gold", guide.Augments[1].Rarity);
        Assert.Equal("silver", guide.Augments[2].Rarity);
        Assert.Equal("S", guide.Augments[0].Grade);

        // Weapon with pickRate 0.5% filtered out; triple with games 100 filtered out.
        Assert.Equal(2, guide.CoreItems.Count);
        Assert.Equal("weapon", guide.CoreItems[0].Label);
        Assert.Equal([99001], guide.CoreItems[0].ItemIds);
        Assert.Equal("core", guide.CoreItems[1].Label);
        Assert.Equal([6655, 4645, 3089], guide.CoreItems[1].ItemIds);

        Assert.Single(guide.Spells); // 0.4% pickRate filtered out!
        Assert.Equal("盲僧", guide.Synergies[0].ChampionName);
        Assert.Equal(2, guide.Matchups.Count);

        // Test fallback to individual hero items (with & without fit column) when triples are empty.
        ChampionBuildGuide? fallbackGuide = Qq101Client.ParseMayhemGuide(
            103, "16.24", overview, null, null, null, items, null, null, SampleNames);
        Assert.NotNull(fallbackGuide);
        Assert.Equal(2, fallbackGuide!.CoreItems.Count);
        Assert.Equal(0.01, fallbackGuide.CoreItems[0].PickRate, 4);
        Assert.Equal(31074, fallbackGuide.CoreItems[0].Games);
        Assert.Equal(0.02, fallbackGuide.CoreItems[1].PickRate, 4);
        Assert.Equal(600, fallbackGuide.CoreItems[1].Games);

        string rankEnv = QqEnvelope("""
            {"datadetails":"1_0_-1_0_0_0_0_0_0#2_1134_3_8.22_57.91_4.5_1.47_7097617_31#3_3173_1_4.29_55.79_-1.5_0.8_500_2"}
            """);
        var rankings = Qq101Client.ParseMayhemAugmentRankings(rankEnv);
        Assert.Equal(2, rankings.Count); // id=0 skipped!
        Assert.Equal(1134, rankings[0].AugmentId);
        Assert.Equal("prismatic", rankings[0].Rarity);
        Assert.Equal("S", rankings[0].Tier);
        Assert.Equal("silver", rankings[1].Rarity);
        Assert.Equal("C", rankings[1].Tier);
    }

    // ---- #1 OP.GG Detail / Arena / Two-Sided Matchups ----

    [Fact]
    public void Opgg_ParseRankedAndArenaDetails_NormalizesStyleIdsAndFiltersMalformed()
    {
        const string rankedJson = """
            {
              "meta": { "version": "16.24" },
              "data": {
                "summary": {
                  "average_stats": { "play": 99999, "win_rate": 0.50, "pick_rate": 0.10, "ban_rate": 0.05 },
                  "positions": [
                    { "name": "MID", "stats": { "play": 180, "win_rate": 0.512, "pick_rate": 0.064, "ban_rate": 0.041 } }
                  ]
                },
                "runes": [
                  { "primary_page_id": 8000, "primary_rune_ids": [8008, 9101, 9104], "secondary_page_id": 8400, "secondary_rune_ids": [8444, 8451], "stat_mod_ids": [5005, 5008, 5001], "play": 100, "win": 55, "pick_rate": 0.99 },
                  { "primary_page_id": 8000, "primary_rune_ids": [8008, 9101, 9104, 8299], "secondary_page_id": 8400, "secondary_rune_ids": [8444, 8451], "stat_mod_ids": [5005, 5008, 5001], "play": 120, "win": 66, "pick_rate": 0.42 }
                ],
                "summoner_spells": [{ "ids": [14, 4], "play": 150, "win": 80, "pick_rate": 0.7 }],
                "starter_items": [{ "ids": [1055, 2003], "play": 150, "win": 78, "pick_rate": 0.8 }],
                "boots": [{ "ids": [3006], "play": 140, "win": 75, "pick_rate": 0.65 }],
                "core_items": [
                  { "ids": [3153, 6673, 3031], "play": 90, "win": 50, "pick_rate": 0.1 },
                  { "ids": [6672, 3031, 3036], "play": 110, "win": 61, "pick_rate": 0.35 }
                ],
                "skills": [{ "order": ["Q","E","W","Q","Q","R","Q","E","Q","E","R","E","E","W","W"], "play": 160, "win": 88, "pick_rate": 0.72 }]
              }
            }
            """;

        ChampionBuildGuide? ranked = OpggClient.ParseChampionDetailJson(rankedJson, 157, "ranked", "MIDDLE", SampleNames);
        Assert.NotNull(ranked);
        Assert.Equal("opgg", ranked!.Source);
        Assert.Equal("16.24", ranked.Patch);
        Assert.Equal(180, ranked.SampleGames); // Prefers MID position stats over average_stats!
        Assert.True(ranked.LowSample); // 180 < 200!
        Assert.Single(ranked.Runes); // Malformed 3-perk primary rune dropped!
        Assert.Equal(8000, ranked.Runes[0].PrimaryStyleId);
        Assert.Equal(8400, ranked.Runes[0].SubStyleId);
        Assert.Equal([6672, 3031, 3036], ranked.CoreItems[0].ItemIds); // Sorted by pick_rate desc!
        Assert.Equal(["Q", "E", "W"], ranked.SkillOrders[0].MaxPriority);

        Assert.Equal(
            "https://lol-api-champion.op.gg/api/kr/champions/aram/157/none?tier=all",
            OpggClient.BuildDetailGuideUrl(157, "aram", "middle", "kr"));

        const string arenaJson = """
            {
              "meta": { "version": "16.24" },
              "data": {
                "summary": {
                  "average_stats": { "play": 4000, "win": 2200, "total_place": 14400, "first_place": 680, "pick_rate": 0.08, "ban_rate": 0.03 }
                },
                "augment_group": [
                  { "rarity": 8, "augments": [{ "id": 501, "play": 1000, "win": 600, "win_rate": 0.60, "pick_rate": 0.25, "total_place": 3100, "first_place": 220 }] },
                  { "rarity": 4, "augments": [{ "id": 502, "play": 800, "win": 440, "win_rate": 0.55, "pick_rate": 0.20, "total_place": 2960, "first_place": 120 }] },
                  { "rarity": 1, "augments": [{ "id": 503, "play": 600, "win": 300, "win_rate": 0.50, "pick_rate": 0.15, "total_place": 2520, "first_place": 70 }] }
                ],
                "synergies": [{ "champion_id": 64, "play": 500, "win": 310, "total_place": 1650, "first_place": 100 }],
                "prism_items": [{ "ids": [447110], "play": 900, "win": 540, "pick_rate": 0.30 }],
                "core_items": [{ "ids": [3153, 3031], "play": 1200, "win": 680, "pick_rate": 0.40 }]
              }
            }
            """;

        ChampionBuildGuide? arena = OpggClient.ParseChampionDetailJson(arenaJson, 157, "arena", "ALL", SampleNames);
        Assert.NotNull(arena);
        Assert.Equal("arena", arena!.Mode);
        Assert.Equal(3.6, arena.AveragePlace!.Value, 3);
        Assert.Equal(0.17, arena.FirstPlaceRate!.Value, 4);
        Assert.Equal(3, arena.Augments.Count);
        Assert.Equal("prismatic", arena.Augments[0].Rarity);
        Assert.Equal(3.1, arena.Augments[0].AveragePlace!.Value, 3);
        Assert.Equal(0.22, arena.Augments[0].FirstPlaceRate!.Value, 4);
        Assert.Equal("gold", arena.Augments[1].Rarity);
        Assert.Equal("silver", arena.Augments[2].Rarity);
        Assert.Equal("盲僧", arena.Synergies[0].ChampionName);
        Assert.Equal("prismatic", arena.CoreItems[0].Label);
    }

    [Fact]
    public void Opgg_ParseTwoSidedMatchup_AndCoalescesConcurrentRequests()
    {
        const string sideA = """
            {"meta":{"version":"16.24"},"data":[{"version":"16.24","champion_id":103,"play":1000,"win":530,"lane_kill":60},{"version":"16.24","champion_id":238,"play":1000,"win":470,"lane_kill":40}]}
            """;
        const string sideB = """
            {"meta":{"version":"16.24"},"data":[{"version":"16.24","champion_id":238,"play":980,"win":460,"lane_kill":42},{"version":"16.24","champion_id":103,"play":980,"win":520,"lane_kill":58}]}
            """;

        ChampionMatchupDetail? both = OpggClient.ParseTwoSidedMatchupJson(103, 238, "MIDDLE", sideA, sideB, SampleNames);
        Assert.NotNull(both);
        Assert.True(both!.TwoSidedVerified);
        Assert.Equal(0.53, both.WinRate, 4);
        Assert.Equal(0.60, both.LaneKillRate!.Value, 4);
        Assert.Equal(460.0 / 980.0, both.EnemyWinRate!.Value, 4);
        Assert.Equal(0.42, both.EnemyLaneKillRate!.Value, 4);

        // Missing opponent side -> honestly unverified, never fabricates complement!
        ChampionMatchupDetail? oneSided = OpggClient.ParseTwoSidedMatchupJson(103, 238, "MIDDLE", sideA, null, SampleNames);
        Assert.NotNull(oneSided);
        Assert.False(oneSided!.TwoSidedVerified);
        Assert.Null(oneSided.EnemyWinRate);
        Assert.Null(oneSided.EnemyLaneKillRate);

        // Jungle keeps lane kill rates null.
        ChampionMatchupDetail? jg = OpggClient.ParseTwoSidedMatchupJson(103, 238, "JUNGLE", sideA, sideB, SampleNames);
        Assert.NotNull(jg);
        Assert.Null(jg!.LaneKillRate);
        Assert.Null(jg.EnemyLaneKillRate);

        // Version mismatch rejected.
        const string badVer = """{"meta":{"version":"16.24"},"data":[{"version":"16.23","champion_id":103,"play":100,"win":50},{"version":"16.23","champion_id":238,"play":100,"win":50}]}""";
        Assert.Null(OpggClient.ParseTwoSidedMatchupJson(103, 238, "MIDDLE", badVer, sideB, SampleNames));
    }

    [Fact]
    public async Task Opgg_GetTwoSidedMatchupAsync_CoalescesInFlightCallsAndCaches()
    {
        int calls = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publicHandler = new StubHandler(async (req, ct) =>
        {
            Interlocked.Increment(ref calls);
            await gate.Task.WaitAsync(ct);
            bool isSideA = req.RequestUri!.AbsolutePath.Contains("/238/mid/counters/103", StringComparison.Ordinal);
            string json = isSideA
                ? """{"meta":{"version":"16.24"},"data":[{"champion_id":103,"play":500,"win":270,"lane_kill":55},{"champion_id":238,"play":500,"win":230,"lane_kill":45}]}"""
                : """{"meta":{"version":"16.24"},"data":[{"champion_id":238,"play":500,"win":235,"lane_kill":44},{"champion_id":103,"play":500,"win":265,"lane_kill":56}]}""";
            return JsonResponse(json);
        });

        using var http = new LcuHttpClient(publicHandler: publicHandler);
        using var db = new LolDatabase(":memory:");
        var client = new OpggClient(http, db);

        Task<ChampionMatchupDetail?> t1 = client.GetTwoSidedMatchupAsync(103, 238, "middle", "kr", SampleNames, TestContext.Current.CancellationToken);
        Task<ChampionMatchupDetail?> t2 = client.GetTwoSidedMatchupAsync(103, 238, "middle", "kr", SampleNames, TestContext.Current.CancellationToken);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        gate.SetResult();

        ChampionMatchupDetail?[] results = await Task.WhenAll(t1, t2);
        Assert.Equal(2, calls); // Coalesced: 1 request per side total, not 4!
        Assert.True(results[0]!.TwoSidedVerified);
        Assert.Equal(results[0]!.WinRate, results[1]!.WinRate);

        // Subsequent call hits SQLite cache (0 extra HTTP calls).
        ChampionMatchupDetail? cached = await client.GetTwoSidedMatchupAsync(103, 238, "middle", "kr", SampleNames, TestContext.Current.CancellationToken);
        Assert.Equal(2, calls);
        Assert.True(cached!.TwoSidedVerified);
    }

    // ---- #3 SGP GSM & Leagues-Ledge ----

    [Fact]
    public void SgpGsm_ParseGsmSnapshot_AndLeaguesLedge()
    {
        Assert.Equal("eyJhbGciOiJSUzI1NiJ9.payload.sig", SgpGsmClient.UnquoteToken("\"eyJhbGciOiJSUzI1NiJ9.payload.sig\""));
        Assert.Equal("raw.jwt.token", SgpGsmClient.UnquoteToken("raw.jwt.token"));

        const string byPuuidJson = """
            {
              "game": {
                "id": 777001,
                "gameQueueConfigId": 420,
                "mapId": 11,
                "teamOne": [
                  { "puuid": "p1", "championId": 103, "teamParticipantId": 1, "selectedRole": "MIDDLE.PRIMARY.MIDDLE.TOP", "selectedPosition": "MIDDLE" },
                  { "puuid": "p2", "championId": 64, "teamParticipantId": 1, "selectedRole": "JUNGLE.AUTOFILL.TOP.MIDDLE", "selectedPosition": "JUNGLE" }
                ],
                "teamTwo": [
                  { "puuid": "p3", "championId": 238, "teamParticipantId": 2, "selectedRole": "MIDDLE.SECONDARY.TOP.MIDDLE", "selectedPosition": "MIDDLE" }
                ],
                "playerChampionSelections": [
                  { "puuid": "p1", "spell1Id": 4, "spell2Id": 14 },
                  { "puuid": "p2", "spell1Id": 4, "spell2Id": 11 }
                ]
              }
            }
            """;

        GsmMatchSnapshot? live = SgpGsmClient.ParseGsmSnapshot(byPuuidJson);
        Assert.NotNull(live);
        Assert.Equal(777001, live!.GameId);
        Assert.Equal(420, live.QueueId);
        Assert.Equal(3, live.Participants.Count);
        var p1 = live.Participants.Single(p => p.Puuid == "p1");
        var p2 = live.Participants.Single(p => p.Puuid == "p2");
        Assert.Equal(1, p1.TeamParticipantId);
        Assert.False(p1.IsAutofill);
        Assert.Equal(4, p1.Spell1Id);
        Assert.Equal(14, p1.Spell2Id);
        Assert.True(p2.IsAutofill);
        Assert.Equal("JUNGLE", p2.AssignedPosition);

        const string byGameIdJson = """
            {
              "gameId": 777002,
              "queueId": 420,
              "teamPlayerParticipantStats": [
                { "puuid": "g1", "teamId": 100, "championId": 157, "spell1Id": 4, "spell2Id": 14, "selectedPosition": "", "detectedTeamPosition": "TOP", "selectedRole": "TOP.AUTOFILL.BOTTOM.UTILITY" }
              ],
              "otherTeamPlayerParticipantStats": [
                { "puuid": "g2", "teamId": 200, "championId": 103, "spell1Id": 4, "spell2Id": 12, "selectedPosition": "MIDDLE", "detectedTeamPosition": "MIDDLE" }
              ]
            }
            """;
        GsmMatchSnapshot? post = SgpGsmClient.ParseGsmSnapshot(byGameIdJson);
        Assert.NotNull(post);
        Assert.Equal(2, post!.Participants.Count);
        Assert.Equal("TOP", post.Participants[0].AssignedPosition);
        Assert.True(post.Participants[0].IsAutofill);

        const string leaguesJson = """
            {
              "queues": [
                { "queueType": "RANKED_SOLO_5x5", "tier": "DIAMOND", "rank": "II", "leaguePoints": 72, "wins": 50, "losses": 40 },
                { "queueType": "RANKED_FLEX_SR", "tier": "NA", "rank": "", "leaguePoints": 0, "wins": 0, "losses": 0 },
                { "queueType": "CHERRY", "tier": "GOLD", "rank": "I", "leaguePoints": 10, "wins": 5, "losses": 5 }
              ]
            }
            """;
        var ranked = SgpGsmClient.ParseLeaguesLedge(leaguesJson);
        Assert.NotNull(ranked);
        Assert.NotNull(ranked!.Value.Solo);
        Assert.Equal("DIAMOND", ranked.Value.Solo!.Tier);
        Assert.Equal("II", ranked.Value.Solo.Division);
        Assert.Equal(72, ranked.Value.Solo.LeaguePoints);
        Assert.Null(ranked.Value.Flex);
    }

    [Fact]
    public async Task SgpGsm_RetriesOnceOn401AfterRefreshingLeagueSessionToken()
    {
        int tokenReads = 0;
        int sgpCalls = 0;

        var loopback = new StubHandler((_, _) =>
        {
            int n = Interlocked.Increment(ref tokenReads);
            return Task.FromResult(JsonResponse(n == 1 ? "\"stale-jwt\"" : "\"fresh-jwt\""));
        });
        var publicHandler = new StubHandler((req, _) =>
        {
            int n = Interlocked.Increment(ref sgpCalls);
            string? auth = req.Headers.Authorization?.Parameter;
            if (n == 1)
            {
                Assert.Equal("stale-jwt", auth);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            Assert.Equal("fresh-jwt", auth);
            return Task.FromResult(JsonResponse("""
                {"queues":[{"queueType":"RANKED_SOLO_5x5","tier":"MASTER","rank":"I","leaguePoints":120,"wins":60,"losses":35}]}
                """));
        });

        using var http = new LcuHttpClient(loopbackHandler: loopback, publicHandler: publicHandler);
        http.SetCredentials(new LockfileCredentials(1234, "pw", "https", 5678, null, null, null, "CQ100"));

        var client = new SgpGsmClient();
        var ranked = await client.GetLeaguesLedgeRankedAsync(http, "TENCENT_CQ100", "puuid-1", TestContext.Current.CancellationToken);

        Assert.Equal(2, tokenReads);
        Assert.Equal(2, sgpCalls);
        Assert.NotNull(ranked?.Solo);
        Assert.Equal("MASTER", ranked!.Value.Solo!.Tier);
    }

    // ---- #10 Live Client Data Respawn ----

    [Fact]
    public async Task LiveClientDataRespawn_TracksTotalRespawnAcrossTicksAndDoesNotThrowWhenOffline()
    {
        using var offlineHttp = new LcuHttpClient(liveClientHandler: new StubHandler((_, _) =>
            throw new HttpRequestException("Connection refused")));
        var poller = new LiveClientDataRespawnClient(offlineHttp);

        Assert.Null(await poller.GetSelfRespawnStatusAsync(TestContext.Current.CancellationToken));

        const string nameJson = "\"第七码头#MID\"";
        // Tick 1: alive
        LiveRespawnStatus? t1 = poller.UpdateFromPayloads(
            """[{"riotId":"第七码头#MID","championName":"Ahri","level":10,"isDead":false,"respawnTimer":0}]""",
            nameJson,
            """{"gameTime":600.0}""");
        Assert.NotNull(t1);
        Assert.False(t1!.IsDead);
        Assert.Equal(0, t1.TotalRespawnSeconds);

        // Tick 2: just died with 28.5s remaining
        LiveRespawnStatus? t2 = poller.UpdateFromPayloads(
            """[{"riotId":"第七码头#MID","championName":"Ahri","level":10,"isDead":true,"respawnTimer":28.5}]""",
            nameJson,
            """{"gameTime":601.0}""");
        Assert.True(t2!.IsDead);
        Assert.Equal(28.5, t2.RespawnRemainingSeconds, 2);
        Assert.Equal(28.5, t2.TotalRespawnSeconds, 2);

        // Tick 3: timer counts down -> total stays anchored at 28.5
        LiveRespawnStatus? t3 = poller.UpdateFromPayloads(
            """[{"riotId":"第七码头#MID","championName":"Ahri","level":10,"isDead":true,"respawnTimer":14.2}]""",
            nameJson,
            """{"gameTime":615.3}""");
        Assert.Equal(14.2, t3!.RespawnRemainingSeconds, 2);
        Assert.Equal(28.5, t3.TotalRespawnSeconds, 2);

        // Tick 4: respawned -> resets to 0
        LiveRespawnStatus? t4 = poller.UpdateFromPayloads(
            """[{"riotId":"第七码头#MID","championName":"Ahri","level":10,"isDead":false,"respawnTimer":0}]""",
            nameJson,
            """{"gameTime":630.0}""");
        Assert.False(t4!.IsDead);
        Assert.Equal(0, t4.TotalRespawnSeconds);
    }

    // ---- #2 LCU Champion Mastery ----

    [Fact]
    public async Task LcuMasteryHelper_SortsTopNAndFallsBackToInventoryEndpoint()
    {
        var entries = LcuMasteryHelper.ParseMasteryList("""
            [
              { "championId": 157, "championLevel": 10, "championPoints": 120000, "lastPlayTime": 1000, "highestGrade": "S", "tokensEarned": 2 },
              { "championId": 103, "championLevel": 18, "championPoints": 340000, "lastPlayTime": 2000, "highestGrade": "S+", "tokensEarned": 3 },
              { "championId": 64, "championLevel": 7, "championPoints": 80000, "lastPlayTime": 3000, "highestGrade": "A", "tokensEarned": 0 }
            ]
            """, topN: 2, champNames: SampleNames);
        Assert.Equal(2, entries.Count);
        Assert.Equal("阿狸", entries[0].ChampionName);
        Assert.Equal("亚索", entries[1].ChampionName);

        var loopback = new StubHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.StartsWith("/lol-champion-mastery/", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(JsonResponse("""
                [{"championId":64,"championLevel":12,"championPoints":210000,"lastPlayTime":5000,"highestGrade":"S-","tokensEarned":1}]
                """));
        });
        using var http = new LcuHttpClient(loopbackHandler: loopback);
        http.SetCredentials(new LockfileCredentials(1234, "pw", "https", 5678, null, null, null, "CQ100"));

        var fallback = await LcuMasteryHelper.GetTopMasteriesAsync(http, "p-1", summonerId: 42, topN: 3, champNames: SampleNames, ct: TestContext.Current.CancellationToken);
        Assert.Single(fallback);
        Assert.Equal("盲僧", fallback[0].ChampionName);
        Assert.Equal(210000, fallback[0].ChampionPoints);
    }
}

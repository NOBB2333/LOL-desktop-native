using System.Net;
using System.Text;
using System.Text.Json;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Fixtures;
using LolDesktop.Core.Logic.Tools;
using LolDesktop.Core.Storage;
using LolDesktop.Lcu;
using LolDesktop.Services;
using Xunit;

namespace LolDesktop.Tests;

public sealed class FeatureSuiteV41ServicesTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static LcuHttpClient CreateMockLcu(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
    {
        var lcu = new LcuHttpClient(loopbackHandler: new StubHandler(handler));
        lcu.SetCredentials(new LockfileCredentials(29999, "pw", "https", 1234, null, null, null, "CQ100"));
        return lcu;
    }

    private static FixtureBackendService CreateFixtureBackend(FixturePreviewOptions? opts = null)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"loldesktop-v41-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var paths = new AppPaths(tempDir, Path.Combine(tempDir, "config.json"), ":memory:");
        var db = new LolDatabase(":memory:");
        return new FixtureBackendService(db, paths, opts);
    }

    // ---- A1–A4 LcuPersonalizeClient ----

    [Fact]
    public void Personalize_ParseChampionSkins_ResolvesOwnershipAndSplashFallback()
    {
        const string champJson = """
            {
              "skins": [
                { "id": 103000, "name": "经典造型", "isBase": true, "splashPath": "/base.jpg", "rarity": "kNoRarity" },
                { "id": 103001, "name": "灵魂莲华", "isBase": false, "uncenteredSplashPath": "/spirit.jpg", "rarity": "kLegendary" },
                { "id": 103002, "name": "星之守护者", "isBase": false, "tilePath": "/star.jpg", "rarity": "kEpic" }
              ]
            }
            """;
        var owned = new HashSet<int> { 103001 };

        IReadOnlyList<ChampionSkinEntry> skins = LcuPersonalizeClient.ParseChampionSkins(champJson, owned, 103);
        Assert.Equal(3, skins.Count);
        Assert.True(skins[0].IsBase && skins[0].Owned);
        Assert.Equal("/base.jpg", skins[0].SplashPath);
        Assert.True(skins[1].Owned);
        Assert.Equal("/spirit.jpg", skins[1].SplashPath);
        Assert.False(skins[2].Owned);
        Assert.Equal("/star.jpg", skins[2].SplashPath);
    }

    [Fact]
    public void Personalize_Payloads_MatchLcuSchema()
    {
        string bg = LcuPersonalizeClient.BuildProfileBackgroundPayload(103015);
        using (var doc = JsonDocument.Parse(bg))
        {
            Assert.Equal("backgroundSkinId", doc.RootElement.GetProperty("key").GetString());
            Assert.Equal(103015, doc.RootElement.GetProperty("value").GetInt32());
        }

        string presence = LcuPersonalizeClient.BuildPresencePayload(new ChatPresenceState("INVALID", "冲分中", "DIAMOND", "II"));
        using (var doc = JsonDocument.Parse(presence))
        {
            Assert.Equal("chat", doc.RootElement.GetProperty("availability").GetString());
            Assert.Equal("冲分中", doc.RootElement.GetProperty("statusMessage").GetString());
            Assert.Equal("DIAMOND", doc.RootElement.GetProperty("lol").GetProperty("rankedLeagueTier").GetString());
            Assert.Equal("II", doc.RootElement.GetProperty("lol").GetProperty("rankedLeagueDivision").GetString());
        }

        string clearPrefs = LcuPersonalizeClient.BuildChallengePreferencesPayload(
            new ProfileCustomizeRequest(ClearChallengeTokens: true),
            bannerAccent: "1");
        using (var doc = JsonDocument.Parse(clearPrefs))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("challengeIds").GetArrayLength());
            Assert.Equal("", doc.RootElement.GetProperty("title").GetString());
            Assert.Equal("1", doc.RootElement.GetProperty("bannerAccent").GetString());
        }
    }

    [Fact]
    public void Personalize_SelectLastEditableDeletablePage_IgnoresPresetsAndTempPages()
    {
        const string pagesJson = """
            [
              { "id": 10, "name": "Preset", "isEditable": false, "isDeletable": false, "isTemporary": false, "order": 99 },
              { "id": 11, "name": "LockedEdit", "isEditable": true, "isDeletable": false, "isTemporary": false, "order": 50 },
              { "id": 12, "name": "Temp", "isEditable": true, "isDeletable": true, "isTemporary": true, "order": 60 },
              { "id": 13, "name": "User1", "isEditable": true, "isDeletable": true, "isTemporary": false, "order": 1 },
              { "id": 14, "name": "User2", "isEditable": true, "isDeletable": true, "isTemporary": false, "order": 2 }
            ]
            """;

        long? selected = LcuPersonalizeClient.SelectLastEditableDeletablePage(pagesJson, null, out int? order);
        Assert.Equal(14, selected);
        Assert.Equal(2, order);

        long? excluded = LcuPersonalizeClient.SelectLastEditableDeletablePage(pagesJson, excludePageId: 14, out int? order2);
        Assert.Equal(13, excluded);
        Assert.Equal(1, order2);
    }

    [Fact]
    public async Task Personalize_ApplyRunePage_ReplacesLastEditablePageWhenMaxPagesReached()
    {
        var requests = new List<string>();
        string? postedBody = null;
        int postCount = 0;

        using LcuHttpClient lcu = CreateMockLcu(async (req, ct) =>
        {
            string key = $"{req.Method.Method} {req.RequestUri!.AbsolutePath}";
            requests.Add(key);

            if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath == "/lol-perks/v1/pages")
            {
                return JsonResponse("""
                    [
                      { "id": 1, "name": "Preset", "isEditable": false, "isDeletable": false, "isTemporary": false, "order": 10 },
                      { "id": 2, "name": "MyPage1", "isEditable": true, "isDeletable": true, "isTemporary": false, "order": 1 },
                      { "id": 3, "name": "MyPage2", "isEditable": true, "isDeletable": true, "isTemporary": false, "order": 2 }
                    ]
                    """);
            }

            if (req.Method == HttpMethod.Post && req.RequestUri.AbsolutePath == "/lol-perks/v1/pages")
            {
                postCount++;
                postedBody = await req.Content!.ReadAsStringAsync(ct);
                if (postCount == 1)
                    return JsonResponse("""{"errorCode":"RPC_ERROR","httpStatus":400,"message":"Max pages reached"}""", HttpStatusCode.BadRequest);
                return JsonResponse("""{"id": 99}""");
            }

            if (req.Method == HttpMethod.Delete && req.RequestUri.AbsolutePath == "/lol-perks/v1/pages/3")
                return JsonResponse("");

            return JsonResponse("{}", HttpStatusCode.NotFound);
        });

        var runes = new BuildRuneSet(8100, 8200, [8112, 8139, 8138, 8135], [8226, 8210], [5005, 5008, 5001], 1000, 0.54, 0.42);
        ClientActionResult res = await LcuPersonalizeClient.ApplyRunePageAsync(lcu, runes, "九尾妖狐", TestContext.Current.CancellationToken);

        Assert.True(res.Ok);
        Assert.Contains("DELETE /lol-perks/v1/pages/3", requests);
        Assert.Equal(2, postCount);
        Assert.NotNull(postedBody);
        using var doc = JsonDocument.Parse(postedBody!);
        Assert.Equal("LolDesktop · 九尾妖狐", doc.RootElement.GetProperty("name").GetString());
        Assert.True(doc.RootElement.GetProperty("current").GetBoolean());
        Assert.Equal(9, doc.RootElement.GetProperty("selectedPerkIds").GetArrayLength());
    }

    [Fact]
    public void Personalize_NormalizeSpellSlots_RespectsFlashOnD()
    {
        Assert.Equal((4, 14), LcuPersonalizeClient.NormalizeSpellSlots(14, 4, flashOnD: true));
        Assert.Equal((14, 4), LcuPersonalizeClient.NormalizeSpellSlots(4, 14, flashOnD: false));
        Assert.Equal((12, 14), LcuPersonalizeClient.NormalizeSpellSlots(12, 14, flashOnD: true));
    }

    // ---- B5–B6 LcuLootAndLobbyClient & Automation ARAM Trade ----

    [Fact]
    public void Loot_ParseLootItems_MapsSafeRecipeAndHonorsNoDisenchant()
    {
        const string json = """
            [
              {
                "lootId": "CHAMPION_RENTAL_103",
                "lootName": "CHAMPION_RENTAL_103",
                "asset": "champ_103",
                "itemDesc": "九尾妖狐碎片",
                "localizedName": "九尾妖狐",
                "type": "CHAMPION_RENTAL",
                "displayCategories": "CHAMPION",
                "count": 2,
                "disenchantValue": 630,
                "disenchantLootName": "CURRENCY_champion",
                "disenchantRecipeName": "",
                "itemStatus": "FREE",
                "storeItemId": 103,
                "tags": ""
              },
              {
                "lootId": "LOCKED_1",
                "lootName": "LOCKED_1",
                "type": "SKIN_RENTAL",
                "count": 1,
                "disenchantValue": 300,
                "disenchantLootName": "CURRENCY_cosmetic",
                "disenchantRecipeName": "SKIN_RENTAL_disenchant",
                "tags": "special, nodisenchant"
              },
              {
                "lootId": "EMPTY_1",
                "count": 0,
                "type": "CHAMPION_RENTAL"
              }
            ]
            """;

        IReadOnlyList<LootItemSummary> items = LcuLootAndLobbyClient.ParseLootItems(json, new HashSet<int> { 103 });
        Assert.Equal(2, items.Count);
        Assert.Equal("CHAMPION_RENTAL_disenchant", items[0].DisenchantRecipeName);
        Assert.True(items[0].IsOwnedChampion);
        Assert.False(items[0].IsNoDisenchant);
        Assert.True(items[1].IsNoDisenchant);
    }

    [Fact]
    public void Lobby_Build5v5PracticeToolAndParseCustomPuuids()
    {
        string payload = LcuLootAndLobbyClient.Build5v5PracticeToolPayload("内战测试");
        using (var doc = JsonDocument.Parse(payload))
        {
            Assert.True(doc.RootElement.GetProperty("isCustom").GetBoolean());
            JsonElement cfg = doc.RootElement.GetProperty("customGameLobby").GetProperty("configuration");
            Assert.Equal("PRACTICETOOL", cfg.GetProperty("gameMode").GetString());
            Assert.Equal(11, cfg.GetProperty("mapId").GetInt32());
            Assert.Equal(5, cfg.GetProperty("teamSize").GetInt32());
            Assert.Equal(1, cfg.GetProperty("mutators").GetProperty("id").GetInt32());
        }

        const string lobbyJson = """
            {
              "gameConfig": {
                "customTeam100": [
                  { "puuid": "p1", "gameName": "Alice", "gameTag": "CN1", "isBot": false },
                  { "puuid": "bot1", "gameName": "Bot", "isBot": true }
                ],
                "customTeam200": [
                  { "puuid": "p2", "gameName": "Bob", "gameTag": "CN2", "isBot": false }
                ]
              },
              "members": [
                { "puuid": "p1", "gameName": "Alice", "gameTag": "CN1" },
                { "puuid": "p3", "summonerName": "Carol" }
              ]
            }
            """;

        var roster = LcuLootAndLobbyClient.ParseCustomLobbyPuuids(lobbyJson);
        Assert.Equal(3, roster.Count);
        Assert.Equal(("p1", "Alice#CN1", 100), roster[0]);
        Assert.Equal(("p2", "Bob#CN2", 200), roster[1]);
        Assert.Equal(("p3", "Carol", 0), roster[2]);
    }

    [Fact]
    public async Task Loot_StoreCatalogAndAramTradeAndReplaysPath()
    {
        var seenPaths = new List<string>();
        using LcuHttpClient lcu = CreateMockLcu((req, _) =>
        {
            string p = req.RequestUri!.AbsolutePath;
            seenPaths.Add($"{req.Method.Method} {p}");
            return Task.FromResult(p switch
            {
                "/lol-inventory/v1/wallet/lol_blue_essence" => JsonResponse("""{"lol_blue_essence": 6300}"""),
                "/lol-champions/v1/owned-champions-minimal" => JsonResponse("""[{"id":103,"name":"九尾妖狐","ownership":{"owned":true,"loyaltyReward":false}}]"""),
                "/lol-inventory/v2/inventory/CHAMPION" => JsonResponse("""[{"itemId":103,"owned":true}]"""),
                "/lol-store/v1/catalog" => JsonResponse("""[{"itemId":103,"inventoryType":"CHAMPION","prices":[{"currency":"IP","cost":3150}],"localizations":{"zh_CN":{"name":"九尾妖狐"}}},{"itemId":238,"inventoryType":"CHAMPION","prices":[{"currency":"IP","cost":4800}],"localizations":{"en_US":{"name":"Zed"}}}]"""),
                "/lol-champ-select/v1/session/trades/42/accept" => JsonResponse(""),
                "/lol-champ-select/v1/ongoing-trade/42/clear" => JsonResponse(""),
                "/lol-replays/v1/rofls/path" => JsonResponse("\"C:\\\\Replays\""),
                _ => JsonResponse("{}", HttpStatusCode.NotFound)
            });
        });

        var (be, offers) = await LcuLootAndLobbyClient.GetStoreChampionOffersAsync(lcu, TestContext.Current.CancellationToken);
        Assert.Equal(6300, be);
        Assert.Equal(2, offers.Count);
        Assert.True(offers[0].IsOwned);
        Assert.Equal(4800, offers[1].BlueEssenceCost);
        Assert.Equal("Zed", offers[1].Name);

        ClientActionResult tradeRes = await LcuLootAndLobbyClient.RespondAramTradeAsync(lcu, 42, accept: true, TestContext.Current.CancellationToken);
        Assert.True(tradeRes.Ok);
        Assert.Contains("POST /lol-champ-select/v1/session/trades/42/accept", seenPaths);
        Assert.Contains("POST /lol-champ-select/v1/ongoing-trade/42/clear", seenPaths);

        string? replayDir = await LcuLootAndLobbyClient.GetReplaysDirectoryAsync(lcu, TestContext.Current.CancellationToken);
        Assert.Equal(@"C:\Replays", replayDir);
    }

    [Fact]
    public async Task AutomationEngine_AramAutoTrade_StrictlyBlockedInAdvisoryMode()
    {
        var requests = new List<string>();
        using LcuHttpClient lcu = CreateMockLcu((req, _) =>
        {
            requests.Add($"{req.Method.Method} {req.RequestUri!.AbsolutePath}");
            return Task.FromResult(req.RequestUri.AbsolutePath switch
            {
                "/lol-champ-select/v1/session" => JsonResponse("""
                    {
                      "localPlayerCellId": 1,
                      "benchEnabled": true,
                      "myTeam": [
                        { "cellId": 1, "championId": 157 },
                        { "cellId": 2, "championId": 103 }
                      ],
                      "trades": [{ "id": 77, "cellId": 2, "state": "RECEIVED" }]
                    }
                    """),
                "/lol-champ-select/v1/ongoing-trade" => JsonResponse("""
                    { "id": 77, "state": "RECEIVED", "initiatedByLocalPlayer": false, "requesterChampionId": 103 }
                    """),
                "/lol-champ-select/v1/session/trades/77/accept" => JsonResponse(""),
                "/lol-champ-select/v1/ongoing-trade/77/clear" => JsonResponse(""),
                _ => JsonResponse("{}", HttpStatusCode.NotFound)
            });
        });

        var engine = new AutomationEngine();
        var advisoryCfg = new AutomationConfig
        {
            Enabled = true,
            AdvisoryMode = true,
            AramAutoTrade = true,
            AramChampionIds = [103, 64]
        };

        IReadOnlyList<AutomationActionResult> advResults = await engine.TickAsync(advisoryCfg, "ChampSelect", lcu, TestContext.Current.CancellationToken);
        Assert.Empty(advResults);
        Assert.DoesNotContain(requests, r => r.Contains("/trades/", StringComparison.Ordinal));

        var liveCfg = new AutomationConfig
        {
            Enabled = true,
            AdvisoryMode = false,
            AramAutoTrade = true,
            AramChampionIds = [103, 64]
        };
        IReadOnlyList<AutomationActionResult> liveResults = await engine.TickAsync(liveCfg, "ChampSelect", lcu, TestContext.Current.CancellationToken);
        Assert.Single(liveResults);
        Assert.Equal("aram-trade", liveResults[0].ActionType);
        Assert.True(liveResults[0].Executed);
        Assert.Contains("POST /lol-champ-select/v1/session/trades/77/accept", requests);
    }

    // ---- C8 AiCoachClient ----

    [Fact]
    public void AiCoach_ParsersAndUrlNormalization()
    {
        Assert.Equal("https://api.deepseek.com/v1/chat/completions", AiCoachClient.ResolveChatCompletionsUrl("https://api.deepseek.com"));
        Assert.Equal("https://api.openai.com/v1/chat/completions", AiCoachClient.ResolveChatCompletionsUrl("https://api.openai.com/v1/"));
        Assert.Equal(
            "https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:generateContent?key=abc",
            AiCoachClient.ResolveGeminiUrl("https://generativelanguage.googleapis.com", "gemini-2.5-flash", "abc"));

        Assert.Null(AiCoachClient.TryParseOpenAiSseLine(": keep-alive"));
        Assert.Equal("你好", AiCoachClient.TryParseOpenAiSseLine("""data: {"choices":[{"delta":{"content":"你好"}}]}"""));
        Assert.Equal("", AiCoachClient.TryParseOpenAiSseLine("data: [DONE]"));

        Assert.Equal(
            "复盘结论",
            AiCoachClient.ParseGeminiResponse("""{"candidates":[{"content":{"parts":[{"text":"复盘"},{"text":"结论"}]}}]}"""));
    }

    [Fact]
    public async Task AiCoach_GenerateStreamingSseAndGeminiAndCacheRoundTrip()
    {
        const string sse = """
            data: {"choices":[{"delta":{"content":"## 本局"}}]}

            data: {"choices":[{"delta":{"content":"总评\n打得不错。"}}]}

            data: [DONE]
            """;

        using var sseClient = new AiCoachClient(new StubHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
            return Task.FromResult(resp);
        }));

        var deltas = new List<string>();
        var cfg = new AiCoachConfig
        {
            Enabled = true,
            Provider = "deepseek",
            BaseUrl = "https://api.deepseek.com",
            ApiKey = "sk-test",
            Model = "deepseek-flash"
        };

        AiCoachReport report = await sseClient.GenerateAsync(cfg, "sys", "brief", 880210, "p-self", deltas.Add, TestContext.Current.CancellationToken);
        Assert.Equal(["## 本局", "总评\n打得不错。"], deltas);
        Assert.Equal("## 本局总评\n打得不错。", report.MarkdownBody);

        using var db = new LolDatabase(":memory:");
        AiCoachClient.SaveCache(db, report);
        AiCoachReport? cached = AiCoachClient.GetCached(db, 880210, "p-self");
        Assert.NotNull(cached);
        Assert.Equal(report.MarkdownBody, cached!.MarkdownBody);

        // Gemini non-streaming response
        using var geminiClient = new AiCoachClient(new StubHandler((_, _) =>
            Task.FromResult(JsonResponse("""{"candidates":[{"content":{"parts":[{"text":"Gemini 复盘"}]}}]}"""))));
        var gemCfg = new AiCoachConfig { Enabled = true, Provider = "gemini", ApiKey = "gem-key", Model = "gemini-2.5-flash" };
        AiCoachReport gemReport = await geminiClient.GenerateAsync(gemCfg, "sys", "brief", 880211, "p-self", ct: TestContext.Current.CancellationToken);
        Assert.Equal("Gemini 复盘", gemReport.MarkdownBody);

        // Cloud provider missing key yields clear Chinese error
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            geminiClient.GenerateAsync(new AiCoachConfig { Provider = "openai", ApiKey = "" }, "sys", "brief", 1, "p", ct: TestContext.Current.CancellationToken));
    }

    // ---- FixtureBackendService End-to-End ----

    [Fact]
    public async Task FixtureBackend_AllV41MethodsWorkStatefullyOffline()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using FixtureBackendService backend = CreateFixtureBackend(new FixturePreviewOptions(SelfSideRed: true));

        LiveLobby lobby = await backend.GetLiveLobbyAsync(ct);
        Assert.Equal(DomainConstants.TeamRed, lobby.AramTeamSide);

        var skins = await backend.GetChampionSkinsAsync(103, ct);
        Assert.NotEmpty(skins);
        Assert.True((await backend.SetProfileBackgroundAsync(skins[1].SkinId, ct)).Ok);

        ChatPresenceState? initialPresence = await backend.GetMyPresenceAsync(ct);
        Assert.NotNull(initialPresence);
        Assert.True((await backend.UpdateMyPresenceAsync(new ChatPresenceState("away", "吃饭去", "MASTER", ""), ct)).Ok);
        Assert.Equal("away", (await backend.GetMyPresenceAsync(ct))!.Availability);
        Assert.True((await backend.CustomizeProfileAsync(new ProfileCustomizeRequest(ProfileIconId: 29, ClearChallengeTokens: true), ct)).Ok);

        var runes = new BuildRuneSet(8100, 8200, [8112, 8139, 8138, 8135], [8226, 8210], [5005, 5008, 5001], 100, 0.52, 0.30);
        Assert.True((await backend.ApplyRunePageAsync(runes, "九尾妖狐", ct)).Ok);
        ClientActionResult spellRes = await backend.ApplySummonerSpellsAsync(14, 4, flashOnD: true, ct);
        Assert.True(spellRes.Ok);
        Assert.Contains("spell1Id=4", spellRes.Detail);

        var (beBefore, offers) = await backend.GetStoreChampionOffersAsync(ct);
        Assert.NotEmpty(offers);
        var loot = await backend.GetLootItemsAsync(ct);
        LootDisenchantPlan plan = LootAndStoreOptimizer.BuildDisenchantPlan(loot, keepOneUnowned: true);
        Assert.True(plan.Items.Count > 0);
        Assert.True((await backend.ExecuteDisenchantPlanAsync(plan, ct)).Ok);
        var (beAfter, _) = await backend.GetStoreChampionOffersAsync(ct);
        Assert.Equal(beBefore + plan.TotalBlueEssence, beAfter);
        Assert.True((await backend.OpenLootBoxAsync("MATERIAL_key", "CHEST_open", 1, ct)).Ok);

        Assert.True((await backend.Create5v5PracticeToolAsync("测试房间", ct)).Ok);
        Assert.Equal(10, (await backend.GetInhouseRosterAsync(ct)).Count);
        _ = backend.IsStreamingAppRunning();

        // Simulated streaming AI coach + cache hit
        var chunks = new List<string>();
        Assert.Null(backend.GetCachedAiCoachReport(880210));
        AiCoachReport coach = await backend.GenerateAiCoachReportAsync(880210, onDelta: chunks.Add, ct: ct);
        Assert.True(chunks.Count >= 2);
        Assert.Equal(coach.MarkdownBody, string.Concat(chunks));
        Assert.NotNull(backend.GetCachedAiCoachReport(880210));

        ClimbTrajectoryReport trajectory = await backend.GetClimbTrajectoryAsync(ct: ct);
        Assert.NotEmpty(trajectory.Points);
        Assert.NotEmpty(trajectory.Heatmap);

        IReadOnlyList<HighlightBookmark> bookmarks = await backend.GetHighlightBookmarksAsync(880210, ct: ct);
        Assert.NotEmpty(bookmarks);

        Assert.False(string.IsNullOrWhiteSpace(await backend.GetReplaysDirectoryAsync(ct)));

        IReadOnlyList<DuoSynergyHint> synergies = await backend.GetDuoSynergiesAsync(lobby.Ally, ct: ct);
        Assert.NotEmpty(synergies);
    }
}

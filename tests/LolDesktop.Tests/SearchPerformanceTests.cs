using System.Collections.Concurrent;
using System.Net;
using System.Text;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Storage;
using LolDesktop.Lcu;
using LolDesktop.Platform.Common;
using LolDesktop.Services;
using Xunit;

namespace LolDesktop.Tests;

public sealed class SearchPerformanceTests
{
    private const string SelfPuuid = "00000000-0000-0000-0000-000000000001";
    private const string TargetPuuid = "00000000-0000-0000-0000-000000000099";

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class FakeLockfileProbe(ProcessProbeInfo info) : IProcessLockfileProbe
    {
        public ProcessProbeInfo? ProbeLeagueClient() => info;
    }

    private sealed class FakeInputSender : IInputSender
    {
        public Task<(bool Ok, string? Error)> SendLinesAsync(IReadOnlyList<string> lines, int intervalMs, CancellationToken ct = default) =>
            Task.FromResult<(bool, string?)>((true, null));
    }

    private sealed class FakeHotkeys : IGlobalHotkeyService
    {
        public event Action<string>? HotkeyTriggered
        {
            add { }
            remove { }
        }
        public void SetBindings(IReadOnlyList<(string Id, string Key)> bindings) { }
        public void SetCaptureMode(bool active) { }
        public void BeginSend(string id) { }
        public void EndSend() { }
        public IReadOnlyList<string> DrainEvents() => [];
        public void Dispose() { }
    }

    private sealed class FakeLauncher : IClientLauncher
    {
        public IReadOnlyList<ClientLaunchEntry> DiscoverInstallations() => [];
        public ClientLaunchResult Launch(string? id) => new(true, "stub", id ?? "", "stub");
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static string BuildSgpParticipantsJson(string focusPuuid, int count = 10)
    {
        var sb = new StringBuilder("[");
        for (int i = 1; i <= count; i++)
        {
            if (i > 1) sb.Append(',');
            int team = i <= 5 ? 100 : 200;
            bool win = team == 100;
            string puuid = i == 1 ? focusPuuid : $"00000000-0000-0000-0000-0000000010{i:D2}";
            sb.Append($$"""
                {
                  "participantId": {{i}},
                  "teamId": {{team}},
                  "championId": {{100 + i}},
                  "spell1Id": 4,
                  "spell2Id": 14,
                  "puuid": "{{puuid}}",
                  "riotIdGameName": "Player{{i}}",
                  "riotIdTagline": "00{{i}}",
                  "teamPosition": "MIDDLE",
                  "win": {{(win ? "true" : "false")}},
                  "kills": 5,
                  "deaths": 2,
                  "assists": 6,
                  "goldEarned": 12000,
                  "totalDamageDealtToChampions": 20000,
                  "totalDamageTaken": 15000,
                  "totalHeal": 3000,
                  "totalMinionsKilled": 150,
                  "neutralMinionsKilled": 10,
                  "item0": 3157
                }
                """);
        }
        sb.Append(']');
        return sb.ToString();
    }

    private static string BuildSgpHistoryJson(string focusPuuid, params long[] gameIds)
    {
        var sb = new StringBuilder("{\"games\":[");
        for (int i = 0; i < gameIds.Length; i++)
        {
            if (i > 0) sb.Append(',');
            long gid = gameIds[i];
            sb.Append($$"""
                {
                  "json": {
                    "gameId": {{gid}},
                    "queueId": 420,
                    "gameMode": "CLASSIC",
                    "gameDuration": 1800,
                    "gameCreation": 1700000000000,
                    "platformId": "HN10",
                    "participants": {{BuildSgpParticipantsJson(focusPuuid)}},
                    "teams": [
                      { "teamId": 100, "bans": [ { "championId": 157, "pickTurn": 1 } ] },
                      { "teamId": 200, "bans": [ { "championId": 238, "pickTurn": 2 } ] }
                    ]
                  }
                }
                """);
        }
        sb.Append("]}");
        return sb.ToString();
    }

    private static string BuildLcuThinHistoryJson(params long[] gameIds)
    {
        var sb = new StringBuilder("{\"games\":{\"games\":[");
        for (int i = 0; i < gameIds.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append($$"""
                {
                  "gameId": {{gameIds[i]}},
                  "queueId": 420,
                  "gameMode": "CLASSIC",
                  "gameDuration": 1800,
                  "gameCreation": 1700000000000,
                  "participantIdentities": [
                    { "participantId": 1, "player": { "puuid": "{{SelfPuuid}}", "gameName": "Self", "tagLine": "0001" } }
                  ],
                  "participants": [
                    {
                      "participantId": 1,
                      "teamId": 100,
                      "championId": 103,
                      "spell1Id": 4,
                      "spell2Id": 14,
                      "stats": { "win": true, "kills": 7, "deaths": 2, "assists": 9, "goldEarned": 13000, "totalDamageDealtToChampions": 24000, "totalDamageTaken": 12000, "totalHeal": 3200, "totalMinionsKilled": 170, "neutralMinionsKilled": 0 }
                    }
                  ]
                }
                """);
        }
        sb.Append("]}}");
        return sb.ToString();
    }

    private static string BuildLcuFullGameJson(long gameId)
    {
        var identities = new StringBuilder("[");
        var parts = new StringBuilder("[");
        for (int i = 1; i <= 10; i++)
        {
            if (i > 1)
            {
                identities.Append(',');
                parts.Append(',');
            }
            int team = i <= 5 ? 100 : 200;
            string puuid = i == 1 ? SelfPuuid : $"00000000-0000-0000-0000-0000000020{i:D2}";
            identities.Append($$"""{"participantId":{{i}},"player":{"puuid":"{{puuid}}","gameName":"P{{i}}","tagLine":"00{{i}}" } }""");
            parts.Append($$"""{"participantId":{{i}},"teamId":{{team}},"championId":{{100 + i}},"spell1Id":4,"spell2Id":14,"stats":{"win":{{(team == 100 ? "true" : "false")}},"kills":5,"deaths":2,"assists":6,"goldEarned":12000,"totalDamageDealtToChampions":20000,"totalDamageTaken":15000,"totalHeal":3000,"totalMinionsKilled":150,"neutralMinionsKilled":5 } }""");
        }
        identities.Append(']');
        parts.Append(']');
        return $$"""{"gameId":{{gameId}},"queueId":420,"gameMode":"CLASSIC","gameDuration":1800,"gameCreation":1700000000000,"participantIdentities":{{identities}},"participants":{{parts}} }""";
    }

    private static (string Dir, string DbPath, LolDatabase Db, AppPaths Paths) CreateTempEnv()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"lol-perf-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string dbPath = Path.Combine(dir, "state.sqlite3");
        var db = new LolDatabase(dbPath);
        var paths = new AppPaths(dir, Path.Combine(dir, "config.json"), dbPath);
        return (dir, dbPath, db, paths);
    }

    private static void CleanupTempEnv(string dir, LolDatabase db)
    {
        db.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    private static LiveBackendService CreateService(
        LolDatabase db,
        AppPaths paths,
        StubHandler loopback,
        StubHandler pub)
    {
        var http = new LcuHttpClient(loopbackHandler: loopback, publicHandler: pub);
        var probe = new FakeLockfileProbe(new ProcessProbeInfo(12345, "pw", 23456, "rcpw", "TJ100", null));
        return new LiveBackendService(db, paths, http: http, processProbe: probe, inputSender: new FakeInputSender(), hotkeys: new FakeHotkeys(), launcher: new FakeLauncher());
    }

    [Fact]
    public async Task SgpRequestCoalescer_SharesSingleExecutionAcrossConcurrentWaiters()
    {
        var coalescer = new SgpRequestCoalescer<string, string>(StringComparer.OrdinalIgnoreCase);
        int executions = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        CancellationToken ct = TestContext.Current.CancellationToken;
        Task<string> t1 = coalescer.RunAsync("alpha#1234", async _ =>
        {
            Interlocked.Increment(ref executions);
            await gate.Task;
            return "hit";
        }, ct);
        Task<string> t2 = coalescer.RunAsync("ALPHA#1234", async _ =>
        {
            Interlocked.Increment(ref executions);
            await gate.Task;
            return "should-not-run";
        }, ct);
        Task<string> t3 = coalescer.RunAsync("alpha#1234", async _ =>
        {
            Interlocked.Increment(ref executions);
            await gate.Task;
            return "should-not-run";
        }, ct);

        gate.SetResult();
        string[] results = await Task.WhenAll(t1, t2, t3);

        Assert.Equal(1, executions);
        Assert.All(results, r => Assert.Equal("hit", r));
        Assert.Equal(0, coalescer.InFlightCount);
    }

    [Fact]
    public async Task SgpRequestCoalescer_CancelingOneWaiterKeepsSiblingAlive_CancelingLastCancelsFactory()
    {
        var coalescer = new SgpRequestCoalescer<string, int>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool factoryCanceled = false;

        using var cts1 = new CancellationTokenSource();
        using var cts2 = new CancellationTokenSource();

        Task<int> t1 = coalescer.RunAsync("k1", async token =>
        {
            started.TrySetResult();
            try
            {
                await release.Task.WaitAsync(token);
                return 42;
            }
            catch (OperationCanceledException)
            {
                factoryCanceled = true;
                throw;
            }
        }, cts1.Token);

        await started.Task;
        Task<int> t2 = coalescer.RunAsync("k1", _ => Task.FromResult(99), cts2.Token);

        cts1.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t1);
        Assert.False(factoryCanceled);

        release.SetResult();
        Assert.Equal(42, await t2);
        Assert.False(factoryCanceled);

        // Now test canceling the sole waiter cancels the factory token immediately.
        var startedSolo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var soloCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var soloCts = new CancellationTokenSource();

        Task<int> soloTask = coalescer.RunAsync("k2", async token =>
        {
            startedSolo.TrySetResult();
            await using var reg = token.Register(() => soloCanceled.TrySetResult());
            await Task.Delay(TimeSpan.FromSeconds(10), token);
            return 1;
        }, soloCts.Token);

        await startedSolo.Task;
        soloCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => soloTask);
        await soloCanceled.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.Equal(0, coalescer.InFlightCount);
    }

    [Fact]
    public void SgpTtlCache_RespectsExpirationAndEvictsOldestEntries()
    {
        long nowMs = 1_000;
        var cache = new SgpTtlCache<string, int>(TimeSpan.FromSeconds(30), maxEntries: 2, clockMs: () => nowMs);

        cache.Set("a", 1);
        cache.Set("b", 2);
        Assert.True(cache.TryGet("a", out int va) && va == 1); // touches "a" so "b" is oldest
        cache.Set("c", 3);

        Assert.True(cache.TryGet("a", out _));
        Assert.False(cache.TryGet("b", out _));
        Assert.True(cache.TryGet("c", out _));

        nowMs += 31_000;
        Assert.False(cache.TryGet("a", out _));
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public async Task SgpClient_ProbeServers_HitsPriorityServerFirstWithoutFanOut()
    {
        var called = new ConcurrentBag<string>();
        SgpProbeResult<string> result = await SgpClient.ProbeServersAsync(
            ["TJ100", "HN1", "HN10", "CQ100"],
            (serverId, _) =>
            {
                called.Add(serverId);
                return Task.FromResult((serverId == "TJ100", (string?)"ok"));
            },
            maxConcurrency: 4,
            perProbeTimeout: TimeSpan.FromSeconds(1),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("TJ100", result.LocatedServerId);
        Assert.Equal("ok", result.Value);
        Assert.False(result.EarlyWon);
        Assert.Single(called);
        Assert.Single(result.ProbedSteps);
    }

    [Fact]
    public async Task SgpClient_ProbeServers_FansOutInParallelAndCancelsRemainingOnEarlyWin()
    {
        var canceledServers = new ConcurrentBag<string>();
        var started = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        SgpProbeResult<string> result = await SgpClient.ProbeServersAsync(
            ["TJ100", "HN1", "HN10", "CQ100", "GZ100"],
            async (serverId, ct) =>
            {
                started[serverId] = 1;
                if (serverId == "TJ100")
                    return (false, (string?)null);

                if (serverId == "CQ100")
                {
                    await Task.Delay(40, ct);
                    return (true, "found-cq100");
                }

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                    return (false, (string?)null);
                }
                catch (OperationCanceledException)
                {
                    canceledServers.Add(serverId);
                    throw;
                }
            },
            maxConcurrency: 4,
            perProbeTimeout: TimeSpan.FromSeconds(5),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("CQ100", result.LocatedServerId);
        Assert.Equal("found-cq100", result.Value);
        Assert.True(result.EarlyWon);
        Assert.NotEmpty(canceledServers);
        Assert.Contains(result.ProbedSteps, s => s.ServerId == "TJ100" && !s.Found);
        Assert.Contains(result.ProbedSteps, s => s.ServerId == "CQ100" && s.Found);
    }

    [Fact]
    public async Task SgpClient_ProbeServers_TimesOutSlowShardWithoutBlockingWinner()
    {
        SgpProbeResult<string> result = await SgpClient.ProbeServersAsync(
            ["DEAD1", "SLOW2", "FAST3"],
            async (serverId, ct) =>
            {
                if (serverId is "DEAD1" or "SLOW2")
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                    return (false, (string?)null);
                }
                await Task.Delay(25, ct);
                return (true, "fast-hit");
            },
            maxConcurrency: 2,
            perProbeTimeout: TimeSpan.FromMilliseconds(120),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("FAST3", result.LocatedServerId);
        Assert.Equal("fast-hit", result.Value);
        Assert.True(result.EarlyWon);
    }

    [Fact]
    public async Task SgpClient_RunBoundedAsync_CapsConcurrencyAndPreservesOrder()
    {
        int active = 0;
        int peak = 0;
        int[] input = Enumerable.Range(1, 12).ToArray();

        int[] output = await SgpClient.RunBoundedAsync(
            input,
            maxConcurrency: 4,
            async (item, ct) =>
            {
                int cur = Interlocked.Increment(ref active);
                while (true)
                {
                    int observed = Volatile.Read(ref peak);
                    if (cur <= observed || Interlocked.CompareExchange(ref peak, cur, observed) == observed)
                        break;
                }
                await Task.Delay(20, ct);
                Interlocked.Decrement(ref active);
                return item * 10;
            },
            TestContext.Current.CancellationToken);

        Assert.InRange(peak, 2, 4);
        Assert.Equal(input.Select(x => x * 10).ToArray(), output);
    }

    [Fact]
    public async Task LiveBackendService_SgpFullSummary_NeverRefetchesGameDetail()
    {
        var (dir, _, db, paths) = CreateTempEnv();
        int detailRequests = 0;
        int sgpSingleMatchRequests = 0;
        int sgpHistoryRequests = 0;

        var loopback = new StubHandler((req, _) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? "";
            if (path == "/lol-gameflow/v1/gameflow-phase")
                return Task.FromResult(JsonResponse("\"None\""));
            if (path == "/lol-summoner/v1/current-summoner")
                return Task.FromResult(JsonResponse($$"""{"puuid":"{{SelfPuuid}}","gameName":"Self","tagLine":"0001","summonerLevel":120,"profileIconId":29}"""));
            if (path == "/lol-rso-auth/v1/authorization/access-token")
                return Task.FromResult(JsonResponse("""{"token":"rso-test-token"}"""));
            if (path.StartsWith("/lol-match-history/v1/products/lol/", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse("{\"games\":{\"games\":[]}}"));
            if (path.StartsWith("/lol-match-history/v1/games/", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref detailRequests);
                return Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound));
            }
            if (path.StartsWith("/lol-summoner/v1/summoners-by-puuid-cached/", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse($$"""{"puuid":"{{SelfPuuid}}","summonerLevel":120}"""));
            if (path.StartsWith("/lol-ranked/v1/ranked-stats/", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse("""{"queues":[]}"""));
            if (path == "/lol-chat/v1/me")
                return Task.FromResult(JsonResponse("""{"availability":"chat"}"""));
            return Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound));
        });

        var pub = new StubHandler((req, _) =>
        {
            string url = req.RequestUri?.ToString() ?? "";
            if (url.Contains("/player/", StringComparison.Ordinal) && url.Contains("/SUMMARY", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref sgpHistoryRequests);
                if (url.Contains("tj100-sgp", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(JsonResponse(BuildSgpHistoryJson(SelfPuuid, 88001, 88002, 88003)));
                return Task.FromResult(JsonResponse("", HttpStatusCode.NotFound));
            }
            if (url.Contains("_8800", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref sgpSingleMatchRequests);
                return Task.FromResult(JsonResponse("", HttpStatusCode.NotFound));
            }
            return Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound));
        });

        using LiveBackendService service = CreateService(db, paths, loopback, pub);
        try
        {
            CancellationToken ct = TestContext.Current.CancellationToken;
            MatchHistoryPage page = await service.GetMatchHistoryAsync(null, 1, 10, ct);
            Assert.Equal("sgp", page.Source);
            Assert.Equal(3, page.Matches.Count);
            Assert.All(page.Matches, m => Assert.Equal(10, m.Participants.Count));

            MatchSummary? detail = await service.GetMatchDetailAsync(88001, SelfPuuid, ct);
            Assert.NotNull(detail);
            Assert.Equal(10, detail!.Participants.Count);

            // Second page request hits hot in-memory page cache (0 extra SGP calls).
            MatchHistoryPage cachedPage = await service.GetMatchHistoryAsync(null, 1, 10, ct);
            Assert.Equal(3, cachedPage.Matches.Count);

            Assert.Equal(1, sgpHistoryRequests);
            Assert.Equal(0, detailRequests);
            Assert.Equal(0, sgpSingleMatchRequests);
        }
        finally
        {
            CleanupTempEnv(dir, db);
        }
    }

    [Fact]
    public async Task LiveBackendService_LcuThinRows_HydratesOnlyUncachedInParallelAndCachesWindow()
    {
        var (dir, _, db, paths) = CreateTempEnv();
        int historyCalls = 0;
        var detailCalls = new ConcurrentDictionary<long, int>();
        int activeDetails = 0;
        int peakDetails = 0;

        // Pre-seed game 70001 with full 10 participants so it MUST NOT be re-fetched.
        var seededParticipants = Enumerable.Range(1, 10).Select(i => new MatchParticipant(
            i == 1 ? SelfPuuid : $"00000000-0000-0000-0000-0000000030{i:D2}",
            $"Seed{i}", "001", false, 100 + i, $"C{i}", i <= 5 ? "ally" : "enemy", i <= 5 ? 100 : 200,
            "MIDDLE", 5, 2, 6, 20000, 15000, 12000, 150, i <= 5, [], [], [])).ToList();
        var seededMatch = new MatchSummary(
            70001, 101, "C1", "MIDDLE", 420, "单双排", "胜利", "5.5", 5, 2, 6, 30,
            [], [], [], 20000, 15000, 0.2, 3000, 12000, 150, 1000, 1, false, 0.2, 0.5, "solid", null, 25,
            seededParticipants, [], [], DateTimeOffset.UtcNow.ToString("O"), DataStatus.Empty("lcu"));
        db.SaveMatchSummarySafe(seededMatch, "TJ100", SelfPuuid);

        long[] allIds = Enumerable.Range(70001, 15).Select(x => (long)x).ToArray();
        var loopback = new StubHandler(async (req, ct) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? "";
            if (path == "/lol-gameflow/v1/gameflow-phase")
                return JsonResponse("\"None\"");
            if (path == "/lol-summoner/v1/current-summoner")
                return JsonResponse($$"""{"puuid":"{{SelfPuuid}}","gameName":"Self","tagLine":"0001","summonerLevel":120,"profileIconId":29}""");
            if (path == "/lol-chat/v1/me")
                return JsonResponse("""{"availability":"chat"}""");
            if (path.StartsWith("/lol-summoner/v1/summoners-by-puuid-cached/", StringComparison.Ordinal))
                return JsonResponse($$"""{"puuid":"{{SelfPuuid}}","summonerLevel":120}""");
            if (path.StartsWith("/lol-ranked/v1/ranked-stats/", StringComparison.Ordinal))
                return JsonResponse("""{"queues":[]}""");
            if (path.StartsWith("/lol-match-history/v1/products/lol/", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref historyCalls);
                Assert.Contains("begIndex=0&endIndex=49", req.RequestUri?.Query ?? "", StringComparison.Ordinal);
                return JsonResponse(BuildLcuThinHistoryJson(allIds));
            }
            if (path.StartsWith("/lol-match-history/v1/games/", StringComparison.Ordinal))
            {
                long gid = long.Parse(path["/lol-match-history/v1/games/".Length..], System.Globalization.CultureInfo.InvariantCulture);
                detailCalls.AddOrUpdate(gid, 1, static (_, c) => c + 1);
                int cur = Interlocked.Increment(ref activeDetails);
                while (true)
                {
                    int observed = Volatile.Read(ref peakDetails);
                    if (cur <= observed || Interlocked.CompareExchange(ref peakDetails, cur, observed) == observed)
                        break;
                }
                await Task.Delay(25, ct);
                Interlocked.Decrement(ref activeDetails);
                return JsonResponse(BuildLcuFullGameJson(gid));
            }
            return JsonResponse("{}", HttpStatusCode.NotFound);
        });

        var pub = new StubHandler((_, _) => Task.FromResult(JsonResponse("", HttpStatusCode.NotFound)));
        using LiveBackendService service = CreateService(db, paths, loopback, pub);
        try
        {
            CancellationToken ct = TestContext.Current.CancellationToken;
            MatchHistoryPage page1 = await service.GetMatchHistoryAsync(null, 1, 10, ct);
            Assert.Equal(10, page1.Matches.Count);
            Assert.True(page1.HasMore);
            Assert.All(page1.Matches, m => Assert.Equal(10, m.Participants.Count));
            Assert.False(detailCalls.ContainsKey(70001)); // cached row MUST NOT be re-fetched
            Assert.InRange(peakDetails, 2, SgpClient.DefaultMaxHydrateConcurrency);

            // Page 2 slices the cached 0..49 LCU window with ZERO extra history requests!
            MatchHistoryPage page2 = await service.GetMatchHistoryAsync(null, 2, 10, ct);
            Assert.Equal(5, page2.Matches.Count);
            Assert.False(page2.HasMore);
            Assert.Equal(1, historyCalls);
        }
        finally
        {
            CleanupTempEnv(dir, db);
        }
    }

    [Fact]
    public async Task LiveBackendService_SearchSummoner_CoalescesConcurrentAndCachesHotResultAndEarlyWinsSgp()
    {
        var (dir, _, db, paths) = CreateTempEnv();
        int aliasCalls = 0;
        int friendsCalls = 0;
        var canceledProbes = new ConcurrentBag<string>();

        var loopback = new StubHandler(async (req, ct) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? "";
            if (path == "/lol-gameflow/v1/gameflow-phase")
                return JsonResponse("\"None\"");
            if (path == "/lol-summoner/v1/current-summoner")
                return JsonResponse($$"""{"puuid":"{{SelfPuuid}}","gameName":"Self","tagLine":"0001","summonerLevel":120,"profileIconId":29}""");
            if (path == "/lol-chat/v1/me")
                return JsonResponse("""{"availability":"chat"}""");
            if (path == "/lol-rso-auth/v1/authorization/access-token")
                return JsonResponse("""{"token":"rso-test-token"}""");
            if (path == "/player-account/aliases/v1/lookup")
            {
                Interlocked.Increment(ref aliasCalls);
                await Task.Delay(30, ct);
                return JsonResponse($$"""[{"puuid":"{{TargetPuuid}}","alias":{"game_name":"Faker","tag_line":"KR1"} }]""");
            }
            if (path.StartsWith("/lol-chat/v1/friend", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref friendsCalls);
                return JsonResponse("[]");
            }
            return JsonResponse("{}", HttpStatusCode.NotFound);
        });

        var pub = new StubHandler(async (req, ct) =>
        {
            string host = req.RequestUri?.Host ?? "";
            if (host.StartsWith("tj100-", StringComparison.OrdinalIgnoreCase))
                return JsonResponse("[]");
            // In SgpCatalog.ProbeOrder("TJ100"), CQ100 and GZ100 enter the first concurrent Remote wave together.
            if (host.StartsWith("cq100-", StringComparison.OrdinalIgnoreCase))
            {
                await Task.Delay(40, ct);
                return JsonResponse($$"""[{"puuid":"{{TargetPuuid}}"}]""");
            }
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                return JsonResponse("[]");
            }
            catch (OperationCanceledException)
            {
                canceledProbes.Add(host);
                throw;
            }
        });

        using LiveBackendService service = CreateService(db, paths, loopback, pub);
        try
        {
            CancellationToken ct = TestContext.Current.CancellationToken;
            Task<SummonerSearchResult> s1 = service.SearchSummonerAsync("Faker#KR1", ct);
            Task<SummonerSearchResult> s2 = service.SearchSummonerAsync("faker#kr1", ct);
            SummonerSearchResult[] both = await Task.WhenAll(s1, s2);

            Assert.Equal(1, aliasCalls);
            Assert.Equal(0, friendsCalls); // Exact Name#Tag skips GetFriendsAsync (3 LCU requests)!
            Assert.All(both, r =>
            {
                Assert.Single(r.Candidates);
                Assert.Equal("CQ100", r.Regions?.Located);
                Assert.Equal("CQ100", r.Candidates[0].SgpServerId);
            });
            Assert.NotEmpty(canceledProbes);

            // Repeat search hits hot in-memory cache with 0 extra HTTP requests.
            SummonerSearchResult hot = await service.SearchSummonerAsync("Faker#KR1", ct);
            Assert.Equal("CQ100", hot.Regions?.Located);
            Assert.Equal(1, aliasCalls);
        }
        finally
        {
            CleanupTempEnv(dir, db);
        }
    }
}

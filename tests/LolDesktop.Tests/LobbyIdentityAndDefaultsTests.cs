using System.Net;
using System.Text;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Storage;
using LolDesktop.Lcu;
using LolDesktop.Platform.Common;
using LolDesktop.Services;
using Xunit;

namespace LolDesktop.Tests;

public sealed class LobbyIdentityAndDefaultsTests
{
    private const string SelfPuuid = "11111111-1111-1111-1111-111111111111";
    private const string AllyPuuid = "22222222-2222-2222-2222-222222222222";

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
        public event Action<string>? HotkeyTriggered { add { } remove { } }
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
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public void UiPreferences_DefaultRecentLimit_IsTen()
    {
        var prefs = new UiPreferences();
        Assert.Equal(10, prefs.RecentLimit);
    }

    [Fact]
    public async Task LiveBackendService_LobbyMembers_BackfillsMissingNamesFromConnectionSummonerAndNameset()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"lol-desktop-lobby-id-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string dbPath = Path.Combine(dir, "state.sqlite3");
        var db = new LolDatabase(dbPath);
        var paths = new AppPaths(dir, Path.Combine(dir, "config.json"), dbPath);
        var loopback = new StubHandler((req, _) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? "";
            if (path == "/lol-gameflow/v1/gameflow-phase")
                return Task.FromResult(JsonResponse("\"Lobby\""));
            if (path == "/lol-summoner/v1/current-summoner")
                return Task.FromResult(JsonResponse($$"""{"puuid":"{{SelfPuuid}}","gameName":"我的真名","tagLine":"CN1","summonerLevel":288,"profileIconId":4568}"""));
            if (path == "/lol-chat/v1/me")
                return Task.FromResult(JsonResponse("""{"availability":"chat"}"""));
            if (path == "/lol-lobby/v2/lobby")
            {
                // Self member omits gameName/summonerName/tagLine; ally omits gameName/summonerName and carries only summonerInternalName.
                return Task.FromResult(JsonResponse($$"""
                    {
                      "gameConfig": { "queueId": 420, "gameMode": "CLASSIC" },
                      "members": [
                        { "puuid": "{{SelfPuuid}}", "gameName": "", "summonerName": "", "summonerIconId": 0, "firstPositionPreference": "MIDDLE" },
                        { "puuid": "{{AllyPuuid}}", "gameName": "", "summonerName": "", "summonerInternalName": "老队友内部名", "summonerIconId": 0, "firstPositionPreference": "JUNGLE" }
                      ]
                    }
                    """));
            }
            if (path.EndsWith($"/summoners-by-puuid-cached/{AllyPuuid}", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(JsonResponse($$"""{"puuid":"{{AllyPuuid}}","gameName":"老队友真名","tagLine":"2333","summonerLevel":199,"profileIconId":5555}"""));
            if (path.EndsWith($"/summoners-by-puuid-cached/{SelfPuuid}", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(JsonResponse($$"""{"puuid":"{{SelfPuuid}}","summonerLevel":288,"profileIconId":4568}"""));
            if (path.StartsWith("/lol-ranked/v1/ranked-stats/", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse("""{"queues":[]}"""));
            if (path.StartsWith("/lol-match-history/v1/products/lol/", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse("""{"games":{"games":[]}}"""));
            if (path.StartsWith("/lol-champion-mastery/", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse("[]"));
            return Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound));
        });
        var pub = new StubHandler((_, _) => Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound)));

        var http = new LcuHttpClient(loopbackHandler: loopback, publicHandler: pub);
        var probe = new FakeLockfileProbe(new ProcessProbeInfo(12345, "pw", 23456, "rcpw", "TJ100", null));
        using var service = new LiveBackendService(db, paths, http: http, processProbe: probe, inputSender: new FakeInputSender(), hotkeys: new FakeHotkeys(), launcher: new FakeLauncher());
        try
        {
            CancellationToken ct = TestContext.Current.CancellationToken;
            await service.RefreshConnectionAsync(ct);
            LiveLobby lobby = await service.GetLiveLobbyAsync(ct);

            Assert.Equal(2, lobby.Ally.Count);
            PlayerProfile self = Assert.Single(lobby.Ally, p => p.Puuid == SelfPuuid);
            Assert.Equal("我的真名", self.GameName);
            Assert.Equal("CN1", self.TagLine);
            Assert.Equal(4568, self.ProfileIconId);
            Assert.Equal(288, self.SummonerLevel);

            PlayerProfile ally = Assert.Single(lobby.Ally, p => p.Puuid == AllyPuuid);
            Assert.Equal("老队友真名", ally.GameName);
            Assert.Equal("2333", ally.TagLine);
            Assert.Equal(5555, ally.ProfileIconId);
            Assert.Equal(199, ally.SummonerLevel);
        }
        finally
        {
            db.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task LiveBackendService_LobbyEnrichment_PopulatesSharesAndRealisticAkariScore()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"lol-desktop-score-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string dbPath = Path.Combine(dir, "state.sqlite3");
        var db = new LolDatabase(dbPath);
        var paths = new AppPaths(dir, Path.Combine(dir, "config.json"), dbPath);

        static string Build10PlayerMatch(long gameId, string selfPuuid)
        {
            var sb = new StringBuilder();
            sb.Append($$"""{"gameId":{{gameId}},"gameDuration":1500,"queueId":420,"gameMode":"CLASSIC","gameCreation":1735689600000,"participants":[""");
            for (int i = 1; i <= 10; i++)
            {
                if (i > 1) sb.Append(',');
                int team = i <= 5 ? 100 : 200;
                bool win = i <= 5;
                string puuid = i == 1 ? selfPuuid : $"00000000-0000-0000-0000-0000000090{i:D2}";
                sb.Append($$"""
                    {"participantId":{{i}},"teamId":{{team}},"championId":{{100 + i}},"spell1Id":4,"spell2Id":14,"puuid":"{{puuid}}","riotIdGameName":"P{{i}}","riotIdTagline":"01","teamPosition":"MIDDLE","stats":{"win":{{(win ? "true" : "false")}},"kills":6,"deaths":3,"assists":8,"goldEarned":12000,"totalDamageDealtToChampions":22000,"totalDamageTaken":18000,"totalHeal":4000,"totalMinionsKilled":180,"neutralMinionsKilled":10,"visionScore":28} }
                    """);
            }
            sb.Append("],\"participantIdentities\":[");
            for (int i = 1; i <= 10; i++)
            {
                if (i > 1) sb.Append(',');
                string puuid = i == 1 ? selfPuuid : $"00000000-0000-0000-0000-0000000090{i:D2}";
                sb.Append($$"""{"participantId":{{i}},"player":{"puuid":"{{puuid}}","gameName":"P{{i}}","tagLine":"01"} }""");
            }
            sb.Append("]}");
            return sb.ToString();
        }

        string matchJson = Build10PlayerMatch(991001, SelfPuuid);
        var loopback = new StubHandler((req, _) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? "";
            if (path == "/lol-gameflow/v1/gameflow-phase")
                return Task.FromResult(JsonResponse("\"Lobby\""));
            if (path == "/lol-summoner/v1/current-summoner")
                return Task.FromResult(JsonResponse($$"""{"puuid":"{{SelfPuuid}}","gameName":"Self","tagLine":"001","summonerLevel":200,"profileIconId":4568}"""));
            if (path == "/lol-chat/v1/me")
                return Task.FromResult(JsonResponse("""{"availability":"chat"}"""));
            if (path == "/lol-lobby/v2/lobby")
                return Task.FromResult(JsonResponse($$"""{"gameConfig":{"queueId":420,"gameMode":"CLASSIC"},"members":[{"puuid":"{{SelfPuuid}}","summonerIconId":4568,"firstPositionPreference":"MIDDLE"}] }"""));
            if (path.EndsWith($"/summoners-by-puuid-cached/{SelfPuuid}", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(JsonResponse($$"""{"puuid":"{{SelfPuuid}}","summonerLevel":200,"profileIconId":4568}"""));
            if (path.StartsWith("/lol-ranked/v1/ranked-stats/", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse("""{"queues":[]}"""));
            if (path.StartsWith("/lol-match-history/v1/products/lol/", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse($$"""{"games":{"games":[{{matchJson}}]} }"""));
            if (path.StartsWith("/lol-champion-mastery/", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse("[]"));
            return Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound));
        });
        var pub = new StubHandler((_, _) => Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound)));
        var http = new LcuHttpClient(loopbackHandler: loopback, publicHandler: pub);
        var probe = new FakeLockfileProbe(new ProcessProbeInfo(12345, "pw", 23456, "rcpw", "TJ100", null));
        using var service = new LiveBackendService(db, paths, http: http, processProbe: probe, inputSender: new FakeInputSender(), hotkeys: new FakeHotkeys(), launcher: new FakeLauncher());
        try
        {
            CancellationToken ct = TestContext.Current.CancellationToken;
            await service.RefreshConnectionAsync(ct);
            LiveLobby lobby = await service.GetLiveLobbyAsync(ct);
            PlayerProfile self = Assert.Single(lobby.Ally, p => p.Puuid == SelfPuuid);
            RecentMatch rm = Assert.Single(self.RecentMatches);
            Assert.NotNull(rm.GoldShare);
            Assert.NotNull(rm.CsShare);
            Assert.NotNull(rm.VisionScoreShare);
            Assert.NotNull(rm.TeamDamageTaken);
            Assert.Equal(5, rm.TeamSize);
            Assert.True(self.Score.Total > 15.0, $"Expected realistic Akari-normalized score > 15, got {self.Score.Total}");
        }
        finally
        {
            db.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}

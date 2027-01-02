using LolDesktop.Core.Domain;
using LolDesktop.Core.Fixtures;
using LolDesktop.Lcu;
using Xunit;

namespace LolDesktop.Tests;

public sealed class LiveInGameSnapshotTests
{
    [Fact]
    public void UpdateSnapshotFromAllGameData_ParsesItemsEventsAndWinProbCurve()
    {
        using var http = new LcuHttpClient();
        var client = new LiveClientDataRespawnClient(http);
        var champs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["Ahri"] = 103,
            ["LeeSin"] = 64,
            ["Jinx"] = 222,
            ["LeBlanc"] = 7
        };
        var fallbackPrices = new Dictionary<int, int> { [3020] = 1100 };

        string tick1 = """
            {
              "gameData": { "gameTime": 600.0 },
              "activePlayer": { "riotId": "Self#MID", "currentGold": 850.5 },
              "allPlayers": [
                {
                  "riotId": "Self#MID", "team": "ORDER", "championName": "Ahri", "position": "MIDDLE",
                  "level": 9, "isDead": false, "respawnTimer": 0,
                  "scores": { "kills": 2, "deaths": 0, "assists": 1, "creepScore": 84, "wardScore": 6.5 },
                  "items": [ { "itemID": 6655, "count": 1, "price": 2800 }, { "itemID": 3020, "count": 1, "price": 0 } ]
                },
                {
                  "riotId": "Enemy#MID", "team": "CHAOS", "championName": "LeBlanc", "position": "MIDDLE",
                  "level": 8, "isDead": true, "respawnTimer": 12.5,
                  "scores": { "kills": 0, "deaths": 2, "assists": 0, "creepScore": 66, "wardScore": 3.0 },
                  "items": [ { "itemID": 3802, "count": 1, "price": 1200 }, { "itemID": 2003, "count": 2, "price": 50 } ]
                }
              ],
              "events": {
                "Events": [
                  { "EventName": "FirstBlood", "EventTime": 210.0, "Recipient": "Self#MID" },
                  { "EventName": "ChampionKill", "EventTime": 210.0, "KillerName": "Self#MID", "VictimName": "Enemy#MID" },
                  { "EventName": "TurretKilled", "EventTime": 580.0, "KillerName": "Self#MID", "TurretKilled": "Turret_T2_M_03_A" },
                  { "EventName": "DragonKill", "EventTime": 540.0, "KillerName": "Self#MID", "DragonType": "Fire" }
                ]
              }
            }
            """;

        LiveInGameSnapshot? s1 = client.UpdateSnapshotFromAllGameData(tick1, champs, fallbackPrices);
        Assert.NotNull(s1);
        Assert.Equal(2, s1.BlueKills);
        Assert.Equal(0, s1.RedKills);
        Assert.Equal(1, s1.BlueTowers);
        Assert.Equal(1, s1.BlueDragons);
        Assert.Equal(3900, s1.BlueItemGold); // 2800 + fallback 1100
        Assert.Equal(1300, s1.RedItemGold);  // 1200 + 2 * 50
        Assert.Equal(850.5, s1.SelfCurrentGold);
        Assert.Single(s1.Curve);
        Assert.True(s1.Curve[0].BlueWinProb > 0.55);
        Assert.Equal(4, s1.RecentEvents.Count);

        LiveInGamePlayer self = Assert.Single(s1.Players, p => p.IsSelf);
        Assert.Equal(103, self.ChampionId);
        Assert.Equal([6655, 3020], self.ItemIds);

        LiveInGamePlayer enemy = Assert.Single(s1.Players, p => !p.IsSelf);
        Assert.True(enemy.IsDead);
        Assert.Equal(12.5, enemy.RespawnRemaining);

        // Second tick 15s later appends to the curve; backward clock jump resets it cleanly.
        string tick2 = tick1.Replace("\"gameTime\": 600.0", "\"gameTime\": 615.0");
        LiveInGameSnapshot? s2 = client.UpdateSnapshotFromAllGameData(tick2, champs, fallbackPrices);
        Assert.NotNull(s2);
        Assert.Equal(2, s2.Curve.Count);

        string newGame = tick1.Replace("\"gameTime\": 600.0", "\"gameTime\": 15.0");
        LiveInGameSnapshot? s3 = client.UpdateSnapshotFromAllGameData(newGame, champs, fallbackPrices);
        Assert.NotNull(s3);
        Assert.Single(s3.Curve);
    }

    [Fact]
    public void FixtureLiveInGameSnapshot_MatchesLobbyPlayersAndHasRealisticCurve()
    {
        LiveInGameSnapshot snap = FixtureDataProvider.CreateLiveInGameSnapshot();
        Assert.Equal(10, snap.Players.Count);
        Assert.Equal(5, snap.Players.Count(p => p.Team == "ORDER"));
        Assert.Equal(5, snap.Players.Count(p => p.Team == "CHAOS"));
        Assert.Contains(snap.Players, p => p.IsSelf && p.ChampionId == 103);
        Assert.True(snap.BlueItemGold > snap.RedItemGold);
        Assert.True(snap.Curve.Count >= 8);
        Assert.All(snap.Curve, pt => Assert.InRange(pt.BlueWinProb, 0.01, 0.99));
        Assert.True(snap.RecentEvents.Count >= 5);
    }
}

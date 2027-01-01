using LolDesktop.Core.Domain;
using LolDesktop.Core.Storage;
using LolDesktop.Lcu;
using LolDesktop.Services;
using Xunit;

namespace LolDesktop.Tests;

public sealed class ServicesAndLcuTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TimelineBuilder_MergesSgpDamageForBothObjectAndStringJsonShapes(bool stringWrapped)
    {
        const string lcuTimeline = """
            {
              "frames": [
                { "timestamp": 0, "participantFrames": {} },
                {
                  "timestamp": 60022,
                  "participantFrames": {
                    "1": { "participantId": 1, "totalGold": 1200, "minionsKilled": 10, "jungleMinionsKilled": 4, "level": 2, "position": { "x": 3000, "y": 4000 } },
                    "6": { "participantId": 6, "totalGold": 1100, "minionsKilled": 9, "jungleMinionsKilled": 0, "level": 2, "position": { "x": 11000, "y": 11000 } }
                  },
                  "events": [
                    { "type": "BUILDING_KILL", "timestamp": 60000, "teamId": 200, "buildingType": "TOWER_BUILDING", "towerType": "OUTER_TURRET", "laneType": "TOP_LANE" }
                  ]
                }
              ]
            }
            """;
        const string lcuGame = """
            {
              "gameDuration": 1200,
              "participants": [
                { "participantId": 1, "teamId": 100, "championId": 64 },
                { "participantId": 6, "teamId": 200, "championId": 164 }
              ]
            }
            """;
        const string inner = """
            {"frames":[{"timestamp":60022,"participantFrames":{"1":{"damageStats":{"totalDamageDoneToChampions":555,"totalDamageTaken":321}},"6":{"damageStats":{"totalDamageDoneToChampions":222,"totalDamageTaken":444}}}}]}
            """;
        string sgp = stringWrapped
            ? $"{{\"json\":\"{inner.Trim().Replace("\"", "\\\"")}\",\"metadata\":{{}}}}"
            : $"{{\"json\":{inner.Trim()},\"metadata\":{{}}}}";

        MatchTimeline tl = TimelineBuilder.ParseAndMerge(999, lcuTimeline, lcuGame, sgp);
        Assert.Single(tl.Frames);
        Assert.Equal(555, tl.Frames[0].Damage[0]);
        Assert.Equal(321, tl.Frames[0].Taken[0]);
        Assert.Equal(222, tl.Frames[0].Damage[5]);
        Assert.Equal(444, tl.Frames[0].Taken[5]);
        Assert.Equal(14, tl.Frames[0].BlueCs); // minionsKilled + jungleMinionsKilled!
        // Building owner 200 -> acting destroyer team MUST be 100 (300 - 200)
        Assert.Single(tl.Events);
        Assert.Equal(DomainConstants.TeamBlue, tl.Events[0].Team);
    }

    [Fact]
    public void GameRecordingEngine_RealAllGameDataWithoutGameId_ParsesAndPersistsWithEmptyPuuid()
    {
        // Note: real Live Client Data gameData has NO gameId!
        const string allGameData = """
            {
              "gameData": { "gameMode": "CLASSIC", "gameTime": 125.5, "mapName": "Map11", "mapNumber": 11 },
              "activePlayer": {
                "riotId": "第七码头#MID",
                "currentGold": 1450.2,
                "level": 5,
                "championStats": { "attackDamage": 68, "abilityPower": 42, "armor": 38, "magicResist": 32, "moveSpeed": 345, "currentHealth": 800, "maxHealth": 920 }
              },
              "allPlayers": [
                {
                  "riotId": "第七码头#MID",
                  "championName": "Ahri",
                  "team": "ORDER",
                  "position": "MIDDLE",
                  "level": 5,
                  "isDead": false,
                  "respawnTimer": 0,
                  "isBot": false,
                  "scores": { "kills": 1, "deaths": 0, "assists": 2, "creepScore": 36, "wardScore": 4.5 },
                  "items": [
                    { "itemID": 1056, "count": 1 },
                    { "itemID": 0, "count": 0 }
                  ],
                  "summonerSpells": { "summonerSpellOne": { "displayName": "Flash" }, "summonerSpellTwo": { "displayName": "Ignite" } }
                }
              ]
            }
            """;

        GameRecordingFrame? frame = GameRecordingEngine.ParseFrame(88888, allGameData);
        Assert.NotNull(frame);
        Assert.Equal(88888, frame!.GameId);
        Assert.Single(frame.Players);
        Assert.Equal("", frame.Players[0].Puuid); // Honest real shape!
        Assert.Single(frame.Players[0].Items); // Empty itemID=0 filtered out!
        Assert.Equal(1056, frame.Players[0].Items[0]);
        Assert.NotNull(frame.Me);

        using var db = new LolDatabase(":memory:");
        Assert.True(db.AppendGameRecordingFrame(frame, 5, "CLASSIC", 30, 1_750_000_000, "CQ100", "me"));
        var loaded = db.GetGameRecording(88888, "CQ100", "me");
        Assert.Single(loaded.Frames);
        Assert.Equal(1, loaded.RecordedGames);
    }

    [Fact]
    public void ChampionAbilityServices_ParsesLcuSpellKeysAndCDragonSentinelAndPercent()
    {
        const string lcuJson = """
            {
              "id": 157, "alias": "Yasuo", "name": "疾风剑豪", "title": "亚索",
              "passive": { "name": "浪客之道", "description": "暴击翻倍", "iconPath": "/p.png" },
              "spells": [
                { "spellKey": "e", "name": "踏前斩", "description": "突进", "dynamicDescription": "@Damage@", "cooldownCoefficients": [0.5, 0.4, 0.3, 0.2, 0.1], "costCoefficients": [0, 0, 0, 0, 0], "range": [475, 475, 475, 475, 475] }
              ]
            }
            """;
        ChampionAbilities? ab = ChampionAbilityServices.ParseLcuAbilities(157, lcuJson);
        Assert.NotNull(ab);
        Assert.Equal("e", ab!.Spells[0].Slot);
        Assert.Equal(0.5, ab.Spells[0].Cooldown[0]); // Decimal preserved!

        const string binJson = """
            {
              "Characters/Ahri/CharacterRecords/Root": {
                "spells": ["Characters/Ahri/Spells/AhriQ"]
              },
              "Characters/Ahri/Spells/AhriQ": {
                "mSpell": {
                  "DataValues": [
                    { "name": "BaseDamage", "values": [-5, 40, 65, 90, 115, 140] },
                    { "name": "SlowPercent", "values": [0.4, 0.4, 0.4, 0.4, 0.4] },
                    { "name": "StunDuration", "values": [0.5, 0.75, 1.0] }
                  ],
                  "mSpellCalculations": {
                    "QDamage": {
                      "mFormulaParts": [
                        { "__type": "NamedDataValueCalculationPart", "mDataValue": "BaseDamage" },
                        { "__type": "StatByCoefficientCalculationPart", "mCoefficient": 0.5, "mStat": 0 }
                      ]
                    }
                  }
                }
              }
            }
            """;
        ChampionAbilityValues? vals = ChampionAbilityServices.ParseCDragonAbilityValues(103, "Ahri", binJson);
        Assert.NotNull(vals);
        var q = vals!.Spells.Single(s => s.Slot == "q").Values;
        Assert.Equal([40, 65, 90, 115, 140], q["BaseDamage"].Values); // Leading negative sentinel stripped!
        Assert.True(q["SlowPercent"].Percent);
        Assert.False(q["StunDuration"].Percent); // Duration name excluded from fraction->percent!
        Assert.Equal(0.5, q["QDamage"].Ratio);
        Assert.Equal("AP", q["QDamage"].RatioStat);
    }

    [Fact]
    public void SgpCatalog_ProbeOrderRotatesCurrentServerFirst()
    {
        var order = SgpCatalog.ProbeOrder("CQ100");
        Assert.Equal("CQ100", order[0]);
        Assert.Equal(8, order.Count);
        Assert.Equal("cq100-sgp.lol.qq.com:21019", SgpCatalog.GetHost("TENCENT_CQ100"));
    }

    [Fact]
    public void UpdateCheckService_ComparesSemVerProperly()
    {
        Assert.True(UpdateCheckService.CompareVersions("3.3.0", "3.2.0") > 0);
        Assert.Equal(0, UpdateCheckService.CompareVersions("3.2.0", "3.2.0"));
        Assert.True(UpdateCheckService.CompareVersions("2.9.9", "3.2.0") < 0);
    }

    [Fact]
    public async Task FixtureBackend_HonorsPreviewOptionsForRedSideRoomAndNoFrameDamage()
    {
        using var db = new LolDatabase(":memory:");
        var svc = new FixtureBackendService(db, new AppPaths("tmp", "tmp/c.json", ":memory:"));
        svc.SetPreviewOptions(new FixturePreviewOptions(SelfSideRed: true, PhaseRoom: true, FrameDamage: false, HasRecording: true, RecordedGames: 1));

        var lobby = await svc.GetLiveLobbyAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Lobby", lobby.Phase);
        Assert.Empty(lobby.Enemy);

        var tl = await svc.GetMatchTimelineAsync(880210, ct: TestContext.Current.CancellationToken);
        Assert.NotNull(tl);
        Assert.False(LolDesktop.Core.Logic.Matches.TimelineEngine.FramesHaveDamage(tl!.Frames));

        var rec = await svc.GetGameRecordingAsync(880210, TestContext.Current.CancellationToken);
        Assert.NotEmpty(rec.Frames);
    }

    [Fact]
    public void AssetService_SniffsMimeAndBuildsCDragonFallbackWithoutCaching()
    {
        Assert.Equal("image/png", AssetService.SniffImageMimeType([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]));
        Assert.Equal("image/jpeg", AssetService.SniffImageMimeType([0xFF, 0xD8, 0xFF, 0xE0]));
        Assert.Contains("champion-icons/103.png", AssetService.BuildCommunityDragonUrl("champion", 103));
    }
}

using LolDesktop.Core.Domain;
using LolDesktop.Core.Fixtures;
using LolDesktop.Core.Logic.Analytics;
using LolDesktop.Core.Storage;
using LolDesktop.Services;
using Xunit;

namespace LolDesktop.Tests;

public sealed class FixtureRealismTests
{
    [Fact]
    public void LobbyAndMatches_NeverDuplicateSummonerSpells_AndMatchRoleNorms()
    {
        LiveLobby lobby = FixtureDataProvider.CreateLobby();
        foreach (PlayerProfile p in lobby.Ally.Concat(lobby.Enemy))
        {
            Assert.Equal(2, p.SummonerSpells.Count);
            Assert.NotEqual(p.SummonerSpells[0].Id, p.SummonerSpells[1].Id);

            if (p.AssignedPosition == "JUNGLE")
                Assert.Contains(p.SummonerSpells, s => s.Id == DomainConstants.SmiteSpellId);
            if (p.AssignedPosition == "TOP")
                Assert.Contains(p.SummonerSpells, s => s.Id == 12);
            Assert.Contains(p.SummonerSpells, s => s.Id == DomainConstants.FlashSpellId);

            foreach (RecentMatch rm in p.RecentMatches)
            {
                Assert.Equal(2, rm.SummonerSpells.Count);
                Assert.NotEqual(rm.SummonerSpells[0].Id, rm.SummonerSpells[1].Id);
            }
        }

        IReadOnlyList<MatchSummary> matches = FixtureDataProvider.CreateMatches();
        foreach (MatchSummary m in matches)
        {
            foreach (MatchParticipant p in m.Participants)
            {
                Assert.NotNull(p.SummonerSpells);
                Assert.Equal(2, p.SummonerSpells!.Count);
                Assert.NotEqual(p.SummonerSpells[0].Id, p.SummonerSpells[1].Id);

                if (p.Position == "JUNGLE" && m.QueueId == 420)
                    Assert.Contains(p.SummonerSpells, s => s.Id == DomainConstants.SmiteSpellId);
                if (p.Position == "TOP" && m.QueueId == 420)
                    Assert.Contains(p.SummonerSpells, s => s.Id == 12);
            }
        }
    }

    [Fact]
    public async Task FixtureBackend_MapsEverySpellIdToDistinctCommunityDragonUrl()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var db = new LolDatabase(":memory:");
        using var backend = new FixtureBackendService(db, new AppPaths("tmp", "tmp/c.json", ":memory:"));

        int[] spellIds = [1, 3, 4, 6, 7, 11, 12, 13, 14, 21, 32];
        var urls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (int id in spellIds)
        {
            AssetPayload asset = await backend.GetAssetAsync("spell", id, ct: ct);
            Assert.False(string.IsNullOrWhiteSpace(asset.FallbackUrl));
            Assert.Contains($"summoner-spells/{id}.png", asset.FallbackUrl, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("summoner_flash.png", asset.FallbackUrl, StringComparison.OrdinalIgnoreCase);
            Assert.True(urls.Add(asset.FallbackUrl!), $"Duplicate spell icon URL for id={id}: {asset.FallbackUrl}");
        }
    }

    [Fact]
    public void MatchesAndRecents_UseRoleRealisticSupportStatsAndItems()
    {
        IReadOnlyList<MatchSummary> matches = FixtureDataProvider.CreateMatches();
        foreach (MatchSummary m in matches.Where(x => x.QueueId == 420))
        {
            foreach (MatchParticipant sup in m.Participants.Where(p => p.Position == "UTILITY"))
            {
                Assert.InRange(sup.Cs, 1, 79);
                Assert.InRange(sup.GoldEarned, 6500, 10000);
                Assert.InRange(sup.DamageShare, 0.05, 0.16);
                Assert.True(sup.VisionScore >= 50, $"Support vision too low: {sup.VisionScore}");
                Assert.Contains(sup.Items ?? [], it => it.Id == 3877);
                Assert.DoesNotContain(sup.Items ?? [], it => it.Id is 6692 or 3071);
            }

            foreach (MatchParticipant laner in m.Participants.Where(p => p.Position is "TOP" or "MIDDLE" or "BOTTOM"))
            {
                Assert.InRange(laner.Cs, 150, 260);
            }
        }

        LiveLobby lobby = FixtureDataProvider.CreateLobby();
        foreach (PlayerProfile sup in lobby.Ally.Concat(lobby.Enemy).Where(p => p.AssignedPosition == "UTILITY"))
        {
            Assert.All(sup.RecentMatches, rm =>
            {
                Assert.InRange(rm.Cs, 1, 79);
                Assert.InRange(rm.DamageShare, 0.04, 0.16);
            });
        }
    }

    [Fact]
    public void LobbyPlayers_HaveDistinctTopChampionsMasteriesAndVariedRecentChampions()
    {
        LiveLobby lobby = FixtureDataProvider.CreateLobby();
        var players = lobby.Ally.Concat(lobby.Enemy).ToList();

        var topChampSignatures = new HashSet<string>(StringComparer.Ordinal);
        var masterySignatures = new HashSet<string>(StringComparer.Ordinal);

        foreach (PlayerProfile p in players)
        {
            Assert.Equal(3, p.TopChampions.Count);
            Assert.Equal(3, p.TopChampions.Select(c => c.ChampionId).Distinct().Count());
            topChampSignatures.Add(string.Join(",", p.TopChampions.Select(c => $"{c.ChampionId}:{c.Games}:{c.Wins}")));

            Assert.NotNull(p.TopMasteries);
            Assert.Equal(3, p.TopMasteries.Count);
            Assert.Equal(3, p.TopMasteries.Select(m => m.ChampionId).Distinct().Count());
            Assert.True(p.TopMasteries[0].ChampionPoints > p.TopMasteries[1].ChampionPoints);
            Assert.True(p.TopMasteries[1].ChampionPoints > p.TopMasteries[2].ChampionPoints);
            masterySignatures.Add(string.Join(",", p.TopMasteries.Select(m => $"{m.ChampionId}:L{m.ChampionLevel}:{m.ChampionPoints}")));

            int distinctRecentChamps = p.RecentMatches.Select(r => r.ChampionId).Distinct().Count();
            Assert.True(distinctRecentChamps >= 3, $"{p.GameName} played only {distinctRecentChamps} distinct champion(s) in 10 recent matches.");
        }

        Assert.Equal(players.Count, topChampSignatures.Count);
        Assert.Equal(players.Count, masterySignatures.Count);
    }

    [Fact]
    public void ClimbTrajectoryMatches_ShowClearStrongAndWeakWindowsAcrossMultipleDays()
    {
        IReadOnlyList<MatchSummary> matches = FixtureDataProvider.CreateClimbTrajectoryMatches();
        Assert.True(matches.Count >= 16);
        Assert.All(matches, m => Assert.Equal(420, m.QueueId));

        ClimbTrajectoryReport report = ClimbTrajectoryEngine.Compute(matches, localOffset: TimeSpan.FromHours(8));
        Assert.Contains("周一 18-21", report.BestWindowLabel, StringComparison.Ordinal);

        var multiGameCells = report.Heatmap.Where(c => c.Games >= 2).ToList();
        Assert.Contains(multiGameCells, c => c.WinRate >= 0.65);
        Assert.Contains(multiGameCells, c => c.WinRate <= 0.35);
        Assert.True(report.Heatmap.Where(c => c.Games > 0).Select(c => c.DayOfWeek).Distinct().Count() >= 6);
        Assert.True(report.Heatmap.Where(c => c.Games > 0).Select(c => c.HourBucket).Distinct().Count() >= 4);
    }
}

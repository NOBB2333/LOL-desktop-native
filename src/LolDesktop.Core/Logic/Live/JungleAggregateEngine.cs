using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Matches;

namespace LolDesktop.Core.Logic.Live;

/// <summary>
/// Aggregates multi-game jungle tendencies (side-split Lv3/Lv4 gank rates, camp starts, invades,
/// lane weights, and objective timings). Ported from LeagueAkari <c>analysis/player/aggregate/jungle.ts</c>.
/// </summary>
public static class JungleAggregateEngine
{
    public static JungleAggregateReport Compute(
        JunglePathMap pathMap,
        IReadOnlyList<(MatchSummary Match, MatchTimeline Timeline, string SubjectPuuid)>? objectiveSamples = null) =>
        Compute([pathMap], objectiveSamples);

    public static JungleAggregateReport Compute(
        IReadOnlyList<JunglePathMap> maps,
        IReadOnlyList<(MatchSummary Match, MatchTimeline Timeline, string SubjectPuuid)>? objectiveSamples = null)
    {
        int sampleGames = 0;
        int blueGames = 0;
        int redGames = 0;
        double blueLv3Weighted = 0, blueLv4Weighted = 0;
        double redLv3Weighted = 0, redLv4Weighted = 0;
        double topSum = 0, midSum = 0, botSum = 0;

        var startCounts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["blue"] = 0,
            ["red"] = 0,
            ["wolves"] = 0,
            ["raptors"] = 0
        };
        var invadeCounts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["blue"] = 0,
            ["red"] = 0,
            ["wolves"] = 0,
            ["raptors"] = 0
        };

        foreach (JunglePathMap map in maps)
        {
            if (map.Games <= 0) continue;
            sampleGames += map.Games;
            blueGames += map.BlueGames;
            redGames += map.RedGames;

            int sideTotal = map.BlueGames + map.RedGames;
            if (sideTotal > 0)
            {
                double bShare = map.BlueGames / (double)sideTotal;
                double rShare = map.RedGames / (double)sideTotal;
                blueLv3Weighted += map.Level3 * bShare;
                blueLv4Weighted += map.Level4 * bShare;
                redLv3Weighted += map.Level3 * rShare;
                redLv4Weighted += map.Level4 * rShare;
            }

            topSum += map.Zone.Top * map.Games;
            midSum += map.Zone.Mid * map.Games;
            botSum += map.Zone.Bot * map.Games;

            foreach (string camp in JungleCampCatalog.CampOrder)
            {
                startCounts[camp] += map.Camps.BlueOwn.Get(camp) + map.Camps.RedOwn.Get(camp);
                invadeCounts[camp] += map.Camps.BlueInvade.Get(camp) + map.Camps.RedInvade.Get(camp);
            }
        }

        double zoneTotal = topSum + midSum + botSum;
        double topWeight = zoneTotal > 0 ? Math.Round(topSum / zoneTotal, 4) : 0.0;
        double midWeight = zoneTotal > 0 ? Math.Round(midSum / zoneTotal, 4) : 0.0;
        double botWeight = zoneTotal > 0 ? Math.Round(botSum / zoneTotal, 4) : 0.0;

        // Objective timing aggregation from optional match+timeline samples.
        int firstDragonGames = 0, firstDragonWins = 0;
        int totalAllyDragons = 0, soloAllyDragons = 0;
        int firstGrubsGames = 0, firstGrubsWins = 0;
        int firstHeraldGames = 0, firstHeraldWins = 0;
        int firstBaronGames = 0, firstBaronWins = 0;
        var dragonMins = new List<double>();
        var grubsMins = new List<double>();
        var heraldMins = new List<double>();
        var baronMins = new List<double>();

        if (objectiveSamples is { Count: > 0 })
        {
            foreach (var (match, timeline, subjectPuuid) in objectiveSamples)
            {
                MatchParticipant? subject = match.Participants.FirstOrDefault(p =>
                    !string.IsNullOrWhiteSpace(subjectPuuid) &&
                    string.Equals(p.Puuid, subjectPuuid, StringComparison.OrdinalIgnoreCase));
                if (subject is null) continue;

                int subjectTeam = LineupPairing.SameTeamAsSeat(subject, DomainConstants.TeamBlue)
                    ? DomainConstants.TeamBlue
                    : DomainConstants.TeamRed;

                var teamByPid = new Dictionary<int, int>();
                foreach (MatchTimelineParticipant tp in timeline.Participants)
                {
                    if (tp.ParticipantId > 0 && tp.Team > 0)
                        teamByPid[tp.ParticipantId] = tp.Team;
                }

                int EventTeam(MatchTimelineEvent ev)
                {
                    if (ev.KillerId > 0 && teamByPid.TryGetValue(ev.KillerId, out int t)) return t;
                    if (ev.Team is DomainConstants.TeamBlue or DomainConstants.TeamRed) return ev.Team;
                    return ev.KillerId switch
                    {
                        >= 1 and <= 5 => DomainConstants.TeamBlue,
                        >= 6 and <= 10 => DomainConstants.TeamRed,
                        _ => 0
                    };
                }

                bool sawDragon = false, sawGrubs = false, sawHerald = false, sawBaron = false;
                foreach (MatchTimelineEvent ev in timeline.Events.OrderBy(e => e.Seconds))
                {
                    if (ev.Type != "ELITE_MONSTER_KILL") continue;
                    int actorTeam = EventTeam(ev);
                    if (actorTeam == 0) continue;
                    bool isAlly = actorTeam == subjectTeam;
                    double min = ev.Seconds / 60.0;

                    switch (ev.MonsterType)
                    {
                        case "DRAGON":
                            if (!sawDragon)
                            {
                                sawDragon = true;
                                firstDragonGames++;
                                if (isAlly)
                                {
                                    firstDragonWins++;
                                    dragonMins.Add(min);
                                }
                            }
                            if (isAlly)
                            {
                                totalAllyDragons++;
                                if (ev.AssistCount == 0)
                                    soloAllyDragons++;
                            }
                            break;
                        case "HORDE":
                            if (!sawGrubs)
                            {
                                sawGrubs = true;
                                firstGrubsGames++;
                                if (isAlly)
                                {
                                    firstGrubsWins++;
                                    grubsMins.Add(min);
                                }
                            }
                            break;
                        case "RIFTHERALD":
                            if (!sawHerald)
                            {
                                sawHerald = true;
                                firstHeraldGames++;
                                if (isAlly)
                                {
                                    firstHeraldWins++;
                                    heraldMins.Add(min);
                                }
                            }
                            break;
                        case "BARON_NASHOR":
                            if (!sawBaron)
                            {
                                sawBaron = true;
                                firstBaronGames++;
                                if (isAlly)
                                {
                                    firstBaronWins++;
                                    baronMins.Add(min);
                                }
                            }
                            break;
                    }
                }
            }
        }

        static double? Avg(List<double> values) =>
            values.Count > 0 ? Math.Round(values.Average(), 2) : null;

        return new JungleAggregateReport(
            sampleGames,
            blueGames,
            redGames,
            blueGames > 0 ? Math.Round(Math.Clamp(blueLv3Weighted / blueGames, 0.0, 1.0), 4) : 0.0,
            blueGames > 0 ? Math.Round(Math.Clamp(blueLv4Weighted / blueGames, 0.0, 1.0), 4) : 0.0,
            redGames > 0 ? Math.Round(Math.Clamp(redLv3Weighted / redGames, 0.0, 1.0), 4) : 0.0,
            redGames > 0 ? Math.Round(Math.Clamp(redLv4Weighted / redGames, 0.0, 1.0), 4) : 0.0,
            topWeight,
            midWeight,
            botWeight,
            startCounts,
            invadeCounts,
            firstDragonGames > 0 ? Math.Round(firstDragonWins / (double)firstDragonGames, 4) : 0.0,
            totalAllyDragons > 0 ? Math.Round(soloAllyDragons / (double)totalAllyDragons, 4) : 0.0,
            Avg(dragonMins),
            firstGrubsGames > 0 ? Math.Round(firstGrubsWins / (double)firstGrubsGames, 4) : 0.0,
            Avg(grubsMins),
            firstHeraldGames > 0 ? Math.Round(firstHeraldWins / (double)firstHeraldGames, 4) : 0.0,
            Avg(heraldMins),
            firstBaronGames > 0 ? Math.Round(firstBaronWins / (double)firstBaronGames, 4) : 0.0,
            Avg(baronMins));
    }
}

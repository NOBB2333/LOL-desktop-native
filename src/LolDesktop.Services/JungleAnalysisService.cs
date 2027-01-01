using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Live;

namespace LolDesktop.Services;

public sealed record JungleGameInput(
    long GameId,
    int ParticipantId,
    int SelfTeam,
    MatchTimeline Timeline);

/// <summary>
/// Builds jungle start-camp heatmaps, early gank zones, level 3/4 checkpoints,
/// and playstyle preference summaries using <see cref="JungleCampCatalog"/> as single source of truth.
/// </summary>
public static class JungleAnalysisService
{
    public const int MaxAnalyzedGames = 20;
    public const int EarlyGankCutoffSeconds = 900;
    public const int EarlyPathMaxMinute = 6;

    public static JunglePathMap? AnalyzePaths(int championId, IReadOnlyList<JungleGameInput> games)
    {
        if (games.Count == 0) return null;

        int blueOwnBlue = 0, blueOwnRed = 0, blueOwnWolves = 0, blueOwnRaptors = 0;
        int blueInvBlue = 0, blueInvRed = 0, blueInvWolves = 0, blueInvRaptors = 0;
        int redOwnBlue = 0, redOwnRed = 0, redOwnWolves = 0, redOwnRaptors = 0;
        int redInvBlue = 0, redInvRed = 0, redInvWolves = 0, redInvRaptors = 0;

        int blueGames = 0, redGames = 0, level3 = 0, level4 = 0;
        int zoneTop = 0, zoneMid = 0, zoneBot = 0;

        var minutePoints = new List<JunglePathPoint>();
        var gankPoints = new List<JunglePathPoint>();
        var level3Points = new List<JunglePathPoint>();
        var level4Points = new List<JunglePathPoint>();

        int analyzed = 0;
        foreach (JungleGameInput game in games)
        {
            if (analyzed >= MaxAnalyzedGames) break;
            if (game.ParticipantId is < 1 or > 10 || game.Timeline.Frames.Count == 0) continue;

            analyzed++;
            int seatIdx = game.ParticipantId - 1;
            bool isRed = game.SelfTeam == DomainConstants.TeamRed;
            if (isRed) redGames++; else blueGames++;

            // Start camp detection from earliest known position (minute 1..2).
            MapPoint startPos = new(0, 0);
            foreach (MatchTimelineFrame frame in game.Timeline.Frames)
            {
                if (frame.Minute > 2) break;
                if (seatIdx < frame.Positions.Count && frame.Positions[seatIdx].IsKnown)
                {
                    startPos = frame.Positions[seatIdx];
                    break;
                }
            }

            if (startPos.IsKnown)
            {
                (int campSide, string camp) = JungleCampCatalog.DetectStartCamp(startPos.X, startPos.Y);
                bool invade = campSide != game.SelfTeam;
                IncrementCamp(
                    isRed, invade, camp,
                    ref blueOwnBlue, ref blueOwnRed, ref blueOwnWolves, ref blueOwnRaptors,
                    ref blueInvBlue, ref blueInvRed, ref blueInvWolves, ref blueInvRaptors,
                    ref redOwnBlue, ref redOwnRed, ref redOwnWolves, ref redOwnRaptors,
                    ref redInvBlue, ref redInvRed, ref redInvWolves, ref redInvRaptors);
            }

            bool seenL3 = false, seenL4 = false;
            foreach (MatchTimelineFrame frame in game.Timeline.Frames)
            {
                if (seatIdx >= frame.Positions.Count) continue;
                MapPoint pos = frame.Positions[seatIdx];
                if (!pos.IsKnown) continue;

                string zone = JungleCampCatalog.ClassifyZone(pos.X, pos.Y);
                if (frame.Minute <= EarlyPathMaxMinute)
                    minutePoints.Add(new JunglePathPoint(pos.X, pos.Y, zone));

                int lvl = seatIdx < frame.Level.Count ? frame.Level[seatIdx] : 1;
                if (!seenL3 && lvl >= 3)
                {
                    seenL3 = true;
                    level3++;
                    level3Points.Add(new JunglePathPoint(pos.X, pos.Y, zone));
                }
                if (!seenL4 && lvl >= 4)
                {
                    seenL4 = true;
                    level4++;
                    level4Points.Add(new JunglePathPoint(pos.X, pos.Y, zone));
                }
            }

            foreach (MatchTimelineEvent ev in game.Timeline.Events)
            {
                if (ev.Type != "CHAMPION_KILL" || ev.Seconds > EarlyGankCutoffSeconds || !ev.HasPosition)
                    continue;
                if (ev.KillerId != game.ParticipantId && !ev.AssistIds.Contains(game.ParticipantId))
                    continue;

                string? gz = JungleCampCatalog.ClassifyGankZone(ev.PosX, ev.PosY);
                if (gz is null) continue;
                gankPoints.Add(new JunglePathPoint(ev.PosX, ev.PosY, gz));
                switch (gz)
                {
                    case "top": zoneTop++; break;
                    case "mid": zoneMid++; break;
                    case "bot": zoneBot++; break;
                }
            }
        }

        if (analyzed == 0) return null;

        int zoneTotal = zoneTop + zoneMid + zoneBot;
        var zoneRatios = zoneTotal > 0
            ? new JungleZoneRatios(
                zoneTop / (double)zoneTotal,
                zoneMid / (double)zoneTotal,
                zoneBot / (double)zoneTotal)
            : new JungleZoneRatios(0, 0, 0);

        var camps = new JungleCampGroups(
            new JungleCampCounts(blueOwnBlue, blueOwnRed, blueOwnWolves, blueOwnRaptors),
            new JungleCampCounts(blueInvBlue, blueInvRed, blueInvWolves, blueInvRaptors),
            new JungleCampCounts(redOwnBlue, redOwnRed, redOwnWolves, redOwnRaptors),
            new JungleCampCounts(redInvBlue, redInvRed, redInvWolves, redInvRaptors));

        return new JunglePathMap(
            analyzed,
            championId,
            zoneRatios,
            camps,
            level3,
            level4,
            blueGames,
            redGames,
            minutePoints,
            gankPoints,
            level3Points,
            level4Points);
    }

    public static JunglePreference? SummarizePreference(IReadOnlyList<RecentMatch> matches, int currentChampionId = 0)
    {
        var jungleMatches = matches
            .Where(m => m.DurationMinutes > 0 &&
                        (JungleCampCatalog.IsJunglePosition(m.Position) || JungleCampCatalog.HasSmite(m.SummonerSpells)))
            .Take(MaxAnalyzedGames)
            .ToList();

        if (jungleMatches.Count == 0) return null;

        int wins = jungleMatches.Count(m => m.Win);
        double winRate = wins / (double)jungleMatches.Count;
        double avgKda = jungleMatches.Average(m => (m.Kills + m.Assists) / (double)Math.Max(1, m.Deaths));
        var kpVals = jungleMatches.Where(m => m.KillParticipation is not null).Select(m => m.KillParticipation!.Value).ToList();
        double avgKp = kpVals.Count > 0 ? kpVals.Average() : 0;
        double avgCsm = jungleMatches.Average(m => m.Cs / Math.Max(1.0, m.DurationMinutes));

        var earlyVals = jungleMatches.Where(m => m.TakedownsFirstXMinutes is not null).Select(m => (double)m.TakedownsFirstXMinutes!.Value).ToList();
        double? avgEarly = earlyVals.Count > 0 ? earlyVals.Average() : null;

        var objVals = jungleMatches
            .Where(m => m.DragonTakedowns is not null || m.BaronTakedowns is not null || m.RiftHeraldTakedowns is not null)
            .Select(m => (double)((m.DragonTakedowns ?? 0) + (m.BaronTakedowns ?? 0) + (m.RiftHeraldTakedowns ?? 0)))
            .ToList();
        double? avgObj = objVals.Count > 0 ? objVals.Average() : null;

        var enemyJgVals = jungleMatches.Where(m => m.EnemyJungleMonsterKills is not null).Select(m => (double)m.EnemyJungleMonsterKills!.Value).ToList();
        double? avgEnemyJg = enemyJgVals.Count > 0 ? enemyJgVals.Average() : null;

        string style;
        string label;
        string evidence;
        if (avgKp >= 0.56 || (avgEarly is >= 2.2))
        {
            style = "tempo";
            label = "节奏型";
            evidence = $"参团 {avgKp * 100:0}% · 分均补刀 {avgCsm:F1}";
        }
        else if (avgCsm >= 6.4 && avgKp <= 0.48)
        {
            style = "farm";
            label = "刷野发育";
            evidence = $"分均补刀 {avgCsm:F1} · 参团 {avgKp * 100:0}%";
        }
        else
        {
            style = "balanced";
            label = "均衡型";
            evidence = $"参团 {avgKp * 100:0}% · 分均补刀 {avgCsm:F1}";
        }

        var mainChampions = jungleMatches
            .GroupBy(m => m.ChampionId)
            .Select(g =>
            {
                int w = g.Count(x => x.Win);
                int cnt = g.Count();
                return new ChampionUsage(g.Key, g.First().ChampionName, cnt, w, w / (double)cnt);
            })
            .OrderByDescending(u => u.Games)
            .ThenByDescending(u => u.WinRate)
            .Take(5)
            .ToList();

        int currentChampGames = currentChampionId > 0
            ? jungleMatches.Count(m => m.ChampionId == currentChampionId)
            : 0;

        return new JunglePreference(
            jungleMatches.Count,
            wins,
            winRate,
            style,
            label,
            evidence,
            avgKda,
            avgKp,
            avgCsm,
            avgEarly,
            avgObj,
            avgEnemyJg,
            mainChampions,
            currentChampGames);
    }

    private static void IncrementCamp(
        bool isRed, bool invade, string camp,
        ref int blueOwnBlue, ref int blueOwnRed, ref int blueOwnWolves, ref int blueOwnRaptors,
        ref int blueInvBlue, ref int blueInvRed, ref int blueInvWolves, ref int blueInvRaptors,
        ref int redOwnBlue, ref int redOwnRed, ref int redOwnWolves, ref int redOwnRaptors,
        ref int redInvBlue, ref int redInvRed, ref int redInvWolves, ref int redInvRaptors)
    {
        switch (isRed, invade, camp)
        {
            case (false, false, "blue"): blueOwnBlue++; break;
            case (false, false, "red"): blueOwnRed++; break;
            case (false, false, "wolves"): blueOwnWolves++; break;
            case (false, false, "raptors"): blueOwnRaptors++; break;
            case (false, true, "blue"): blueInvBlue++; break;
            case (false, true, "red"): blueInvRed++; break;
            case (false, true, "wolves"): blueInvWolves++; break;
            case (false, true, "raptors"): blueInvRaptors++; break;
            case (true, false, "blue"): redOwnBlue++; break;
            case (true, false, "red"): redOwnRed++; break;
            case (true, false, "wolves"): redOwnWolves++; break;
            case (true, false, "raptors"): redOwnRaptors++; break;
            case (true, true, "blue"): redInvBlue++; break;
            case (true, true, "red"): redInvRed++; break;
            case (true, true, "wolves"): redInvWolves++; break;
            case (true, true, "raptors"): redInvRaptors++; break;
        }
    }
}

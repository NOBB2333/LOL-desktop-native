using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Matches;

public sealed record MultiKillInfo(int KillerId, int KillerChampionId, int Count, string Label, int Seconds);

public sealed record TeamfightSummary(
    int Index,
    int StartSeconds,
    int EndSeconds,
    int BlueKills,
    int RedKills,
    int WinningTeam,
    string Location,
    MapPoint? Center,
    IReadOnlyList<int> ParticipantIds,
    IReadOnlyList<MatchTimelineEvent> Kills,
    IReadOnlyList<MultiKillInfo> MultiKills,
    int BlueGoldDelta,
    int RedGoldDelta,
    int[] DamageDelta,
    int[] TakenDelta);

public static class TeamfightAnalyzer
{
    public const int DefaultGapSeconds = 12;
    public const int DefaultMinKills = 2;
    public const int DefaultMinParticipants = 3;
    public const int MultiKillWindowSeconds = 10;
    public const int FightObjectivePadSeconds = 15;

    private static readonly (string Label, double X, double Y)[] LocationAnchors =
    [
        ("大龙坑", 5000, 9900),
        ("小龙坑", 9866, 4410),
        ("中路", 7400, 7400),
        ("蓝方下路", 1200, 3600),
        ("红方下路", 13200, 3400),
        ("蓝方上路", 1600, 11300),
        ("红方上路", 13600, 11200),
        ("蓝方野区", 3830, 7880),
        ("红方野区", 10990, 7000)
    ];

    public static string MultiKillLabel(int count) => count switch
    {
        2 => "双杀",
        3 => "三杀",
        4 => "四杀",
        >= 5 => "五杀",
        _ => ""
    };

    public static string NearestLocation(MapPoint? center)
    {
        if (center is null || !center.IsKnown) return "地图未知";
        string best = "中路";
        double bestDist = double.MaxValue;
        foreach (var (label, x, y) in LocationAnchors)
        {
            double dx = center.X - x;
            double dy = center.Y - y;
            double d = dx * dx + dy * dy;
            if (d < bestDist) { bestDist = d; best = label; }
        }
        return best;
    }

    public static IReadOnlyList<TeamfightSummary> DetectTeamfights(
        MatchTimeline timeline,
        int gapSeconds = DefaultGapSeconds,
        int minKills = DefaultMinKills,
        int minParticipants = DefaultMinParticipants)
    {
        var kills = timeline.Events
            .Where(e => e.Type == "CHAMPION_KILL")
            .OrderBy(e => e.Seconds)
            .ToList();
        if (kills.Count == 0) return [];

        var teamById = new Dictionary<int, int>();
        foreach (MatchTimelineParticipant p in timeline.Participants)
            if (p.ParticipantId > 0 && p.Team > 0) teamById[p.ParticipantId] = p.Team;

        int ResolveTeam(int pid, int fallback) =>
            teamById.TryGetValue(pid, out int t) ? t :
            fallback > 0 ? fallback :
            pid is >= 1 and <= 5 ? DomainConstants.TeamBlue :
            pid is >= 6 and <= 10 ? DomainConstants.TeamRed : 0;

        var clusters = new List<List<MatchTimelineEvent>>();
        var current = new List<MatchTimelineEvent> { kills[0] };
        for (int i = 1; i < kills.Count; i++)
        {
            if (kills[i].Seconds - kills[i - 1].Seconds <= gapSeconds)
                current.Add(kills[i]);
            else
            {
                clusters.Add(current);
                current = [kills[i]];
            }
        }
        clusters.Add(current);

        var fights = new List<TeamfightSummary>();
        foreach (List<MatchTimelineEvent> cluster in clusters)
        {
            if (cluster.Count < minKills) continue;
            var parts = new HashSet<int>();
            int blueKills = 0, redKills = 0;
            double sumX = 0, sumY = 0;
            int locCount = 0;

            foreach (MatchTimelineEvent k in cluster)
            {
                if (k.KillerId > 0) parts.Add(k.KillerId);
                if (k.VictimId > 0) parts.Add(k.VictimId);
                foreach (int a in k.AssistIds) if (a > 0) parts.Add(a);

                int kt = ResolveTeam(k.KillerId, k.Team);
                if (kt == DomainConstants.TeamBlue) blueKills++;
                else if (kt == DomainConstants.TeamRed) redKills++;

                if (k.HasPosition) { sumX += k.PosX; sumY += k.PosY; locCount++; }
            }

            if (parts.Count < minParticipants) continue;

            int start = cluster[0].Seconds;
            int end = cluster[^1].Seconds;
            MapPoint? center = locCount > 0
                ? new MapPoint(Math.Round(sumX / locCount), Math.Round(sumY / locCount))
                : null;
            int winningTeam = blueKills > redKills ? DomainConstants.TeamBlue
                : redKills > blueKills ? DomainConstants.TeamRed : 0;

            // Compute gold & damage deltas using frames bracketing the fight
            var (dmgDelta, takenDelta, bGoldDelta, rGoldDelta) = ComputeDeltas(timeline.Frames, start, end);
            var multiKills = DetectMultiKills(cluster);

            fights.Add(new TeamfightSummary(
                fights.Count,
                start,
                end,
                blueKills,
                redKills,
                winningTeam,
                NearestLocation(center),
                center,
                [..parts.Order()],
                cluster,
                multiKills,
                bGoldDelta,
                rGoldDelta,
                dmgDelta,
                takenDelta));
        }
        return fights;
    }

    public static IReadOnlyList<MultiKillInfo> DetectMultiKills(IReadOnlyList<MatchTimelineEvent> kills)
    {
        var result = new List<MultiKillInfo>();
        var grouped = kills.Where(k => k.KillerId > 0).GroupBy(k => k.KillerId);
        foreach (var grp in grouped)
        {
            var ordered = grp.OrderBy(k => k.Seconds).ToList();
            int streak = 1;
            int champId = ordered[0].KillerChampionId;
            int lastSec = ordered[0].Seconds;
            for (int i = 1; i < ordered.Count; i++)
            {
                if (ordered[i].Seconds - ordered[i - 1].Seconds <= MultiKillWindowSeconds)
                {
                    streak++;
                    lastSec = ordered[i].Seconds;
                }
                else
                {
                    if (streak >= 2) result.Add(new MultiKillInfo(grp.Key, champId, streak, MultiKillLabel(streak), lastSec));
                    streak = 1;
                    lastSec = ordered[i].Seconds;
                }
            }
            if (streak >= 2) result.Add(new MultiKillInfo(grp.Key, champId, streak, MultiKillLabel(streak), lastSec));
        }
        return result.OrderByDescending(m => m.Count).ThenBy(m => m.Seconds).ToList();
    }

    public static IReadOnlyList<MatchTimelineEvent> EventsForFight(
        IReadOnlyList<MatchTimelineEvent> allEvents,
        TeamfightSummary? fight)
    {
        if (fight is null) return allEvents;
        return allEvents
            .Where(e => e.Type == "CHAMPION_KILL"
                ? e.Seconds >= fight.StartSeconds && e.Seconds <= fight.EndSeconds
                : e.Seconds >= fight.StartSeconds - FightObjectivePadSeconds && e.Seconds <= fight.EndSeconds + FightObjectivePadSeconds)
            .OrderBy(e => e.Seconds)
            .ToList();
    }

    private static (int[] Dmg, int[] Taken, int BGold, int RGold) ComputeDeltas(
        IReadOnlyList<MatchTimelineFrame> frames,
        int startSeconds,
        int endSeconds)
    {
        int[] dmg = new int[10];
        int[] taken = new int[10];
        if (frames.Count == 0) return (dmg, taken, 0, 0);

        int startMin = Math.Max(0, (int)Math.Floor(startSeconds / 60.0));
        int endMin = (int)Math.Ceiling(Math.Max(startSeconds, endSeconds) / 60.0);

        MatchTimelineFrame before = frames.LastOrDefault(f => f.Minute <= startMin) ?? frames[0];
        MatchTimelineFrame after = frames.FirstOrDefault(f => f.Minute >= endMin) ?? frames[^1];

        for (int i = 0; i < 10; i++)
        {
            int d0 = i < before.Damage.Count ? before.Damage[i] : 0;
            int d1 = i < after.Damage.Count ? after.Damage[i] : 0;
            int t0 = i < before.Taken.Count ? before.Taken[i] : 0;
            int t1 = i < after.Taken.Count ? after.Taken[i] : 0;
            dmg[i] = Math.Max(0, d1 - d0);
            taken[i] = Math.Max(0, t1 - t0);
        }

        return (dmg, taken, after.BlueGold - before.BlueGold, after.RedGold - before.RedGold);
    }
}

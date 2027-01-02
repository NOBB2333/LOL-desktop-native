using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Matches;

/// <summary>
/// Extracts sorted timestamped highlight bookmarks from match timelines and review reports.
/// Supported kinds: <c>pentakill</c>, <c>quadrakill</c>, <c>triplekill</c>, <c>solokill</c>,
/// <c>steal</c>, <c>turnswing</c>, <c>teamfight</c>.
/// </summary>
public static class HighlightBookmarkEngine
{
    private const double StealRadius = 2200.0;

    public static IReadOnlyList<HighlightBookmark> Extract(
        MatchSummary match,
        MatchTimeline? timeline = null,
        MatchReviewReport? review = null,
        string? subjectPuuid = null)
    {
        ArgumentNullException.ThrowIfNull(match);
        var bookmarks = new List<HighlightBookmark>();

        if (timeline is not null)
        {
            Dictionary<int, MatchParticipant> paired = LineupPairing.PairSeatsWithPlayers(timeline.Participants, match.Participants);
            var champNames = new Dictionary<int, string>();
            var teamByPid = new Dictionary<int, int>();

            foreach (MatchTimelineParticipant tp in timeline.Participants)
            {
                if (tp.ParticipantId > 0 && tp.Team > 0)
                    teamByPid[tp.ParticipantId] = tp.Team;
            }
            foreach (var (pid, mp) in paired)
            {
                champNames[pid] = mp.ChampionName;
                if (mp.Team is DomainConstants.TeamBlue or DomainConstants.TeamRed)
                    teamByPid[pid] = mp.Team.Value;
            }

            string ChampLabel(int pid, int champId)
            {
                if (champNames.TryGetValue(pid, out string? n) && !string.IsNullOrWhiteSpace(n)) return n;
                MatchParticipant? byId = match.Participants.FirstOrDefault(p => p.ChampionId == champId);
                return byId is not null ? byId.ChampionName : $"英雄#{champId}";
            }

            int ResolveTeam(int pid, int fallback) =>
                teamByPid.TryGetValue(pid, out int t) ? t :
                fallback is DomainConstants.TeamBlue or DomainConstants.TeamRed ? fallback :
                pid is >= 1 and <= 5 ? DomainConstants.TeamBlue :
                pid is >= 6 and <= 10 ? DomainConstants.TeamRed : 0;

            int subjectPid = 0;
            if (!string.IsNullOrWhiteSpace(subjectPuuid))
            {
                foreach (var (pid, mp) in paired)
                {
                    if (string.Equals(mp.Puuid, subjectPuuid, StringComparison.OrdinalIgnoreCase))
                    {
                        subjectPid = pid;
                        break;
                    }
                }
            }

            var kills = timeline.Events
                .Where(e => e.Type == "CHAMPION_KILL")
                .OrderBy(e => e.Seconds)
                .ToList();

            // 1. Multi-kills (triple / quadra / penta)
            foreach (MultiKillInfo mk in TeamfightAnalyzer.DetectMultiKills(kills))
            {
                if (mk.Count < 3) continue;
                (string kind, int importance, string title) = mk.Count switch
                {
                    >= 5 => ("pentakill", 5, $"{ChampLabel(mk.KillerId, mk.KillerChampionId)} 五杀"),
                    4 => ("quadrakill", 4, $"{ChampLabel(mk.KillerId, mk.KillerChampionId)} 四杀"),
                    _ => ("triplekill", 3, $"{ChampLabel(mk.KillerId, mk.KillerChampionId)} 三杀")
                };

                bookmarks.Add(new HighlightBookmark(
                    match.GameId,
                    mk.Seconds,
                    kind,
                    title,
                    $"{FormatUtils.ClockOf(mk.Seconds)} 达成连续击杀",
                    importance));
            }

            // 2. Solo kills
            var soloCandidates = kills
                .Where(k => k.KillerId > 0 && k.VictimId > 0 && k.AssistCount == 0 && k.AssistIds.Count == 0)
                .ToList();
            IEnumerable<MatchTimelineEvent> pickedSolos = subjectPid > 0
                ? soloCandidates.Where(k => k.KillerId == subjectPid)
                : soloCandidates.Take(3);
            foreach (MatchTimelineEvent k in pickedSolos)
            {
                bookmarks.Add(new HighlightBookmark(
                    match.GameId,
                    k.Seconds,
                    "solokill",
                    $"{ChampLabel(k.KillerId, k.KillerChampionId)} 单杀 {ChampLabel(k.VictimId, k.VictimChampionId)}",
                    $"{FormatUtils.ClockOf(k.Seconds)} 无助攻独立击杀",
                    2));
            }

            // 3. Probable objective steals (major monster contested by kills in the pit window)
            foreach (MatchTimelineEvent ev in timeline.Events.Where(e => e.Type == "ELITE_MONSTER_KILL"))
            {
                if (ev.MonsterType is not ("BARON_NASHOR" or "DRAGON" or "RIFTHERALD" or "ATAKHAN"))
                    continue;

                int killerTeam = ResolveTeam(ev.KillerId, ev.Team);
                if (killerTeam == 0) continue;

                int nearbyEnemyKills = 0;
                int nearbyAllyKills = 0;
                bool killerDiedShortly = false;

                foreach (MatchTimelineEvent k in kills)
                {
                    if (k.Seconds < ev.Seconds - 10 || k.Seconds > ev.Seconds + 8) continue;
                    bool nearPit = !ev.HasPosition || !k.HasPosition || Distance(ev.PosX, ev.PosY, k.PosX, k.PosY) <= StealRadius;
                    if (!nearPit) continue;

                    int kt = ResolveTeam(k.KillerId, k.Team);
                    if (kt == killerTeam) nearbyAllyKills++;
                    else if (kt != 0) nearbyEnemyKills++;

                    if (k.VictimId == ev.KillerId && k.Seconds >= ev.Seconds)
                        killerDiedShortly = true;
                }

                bool contestedSteal = killerDiedShortly || (nearbyEnemyKills >= 1 && nearbyAllyKills <= nearbyEnemyKills);
                if (contestedSteal)
                {
                    string monster = TimelineEngine.MonsterLabel(ev.MonsterType, ev.MonsterSubType);
                    bookmarks.Add(new HighlightBookmark(
                        match.GameId,
                        ev.Seconds,
                        "steal",
                        $"{ChampLabel(ev.KillerId, ev.KillerChampionId)} 抢下{monster}",
                        $"{FormatUtils.ClockOf(ev.Seconds)} 龙坑混战中夺取关键资源",
                        5));
                }
            }

            // 4. Notable teamfights
            IReadOnlyList<TeamfightSummary> fights = TeamfightAnalyzer.DetectTeamfights(timeline);
            foreach (TeamfightSummary f in fights
                .OrderByDescending(x => (x.BlueKills + x.RedKills) * 1000 + Math.Abs(x.BlueGoldDelta - x.RedGoldDelta))
                .Take(4))
            {
                int totalKills = f.BlueKills + f.RedKills;
                int importance = totalKills >= 5 ? 4 : 3;
                bookmarks.Add(new HighlightBookmark(
                    match.GameId,
                    f.StartSeconds,
                    "teamfight",
                    $"{f.Location}团战（蓝{f.BlueKills}:{f.RedKills}红）",
                    $"{FormatUtils.ClockOf(f.StartSeconds)}–{FormatUtils.ClockOf(f.EndSeconds)} 持续 {Math.Max(1, f.EndSeconds - f.StartSeconds)} 秒",
                    importance));
            }
        }

        // 5. Turn swings (from provided review or derived when timeline is available)
        IReadOnlyList<TurnSwingWindow> swings = review?.TurnSwings
            ?? (timeline is not null ? MatchReviewAnalyzer.Analyze(match, timeline, subjectPuuid).TurnSwings : []);

        foreach (TurnSwingWindow w in swings)
        {
            int importance = Math.Abs(w.GoldSwing) >= 3000 ? 4 : 3;
            bookmarks.Add(new HighlightBookmark(
                match.GameId,
                w.StartMinute * 60.0,
                "turnswing",
                $"转折窗口 {w.StartMinute}:00–{w.EndMinute}:00",
                w.Summary,
                importance));
        }

        return DeduplicateAndSort(bookmarks);
    }

    private static List<HighlightBookmark> DeduplicateAndSort(List<HighlightBookmark> raw)
    {
        raw.Sort((a, b) =>
        {
            int cmp = a.TimestampSeconds.CompareTo(b.TimestampSeconds);
            if (cmp != 0) return cmp;
            cmp = b.Importance.CompareTo(a.Importance);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Kind, b.Kind);
        });

        var result = new List<HighlightBookmark>(raw.Count);
        foreach (HighlightBookmark bm in raw)
        {
            bool dup = result.Any(prev =>
                string.Equals(prev.Kind, bm.Kind, StringComparison.Ordinal) &&
                Math.Abs(prev.TimestampSeconds - bm.TimestampSeconds) <= 5.0);
            if (!dup) result.Add(bm);
        }

        return result;
    }

    private static double Distance(double x1, double y1, double x2, double y2)
    {
        double dx = x1 - x2;
        double dy = y1 - y2;
        return Math.Sqrt(dx * dx + dy * dy);
    }
}

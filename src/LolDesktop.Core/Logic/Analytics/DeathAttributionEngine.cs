using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Matches;

namespace LolDesktop.Core.Logic.Analytics;

/// <summary>
/// Attributes individual deaths (Solo / Isolated / Ganked / Fight / Collapse / Other) with
/// outnumbered attenuation, support→ADC lane-partner duty relief, and 60s trade consequence,
/// plus 7-dimension role-weighted sub-scores.
/// Ported from rank-analysis <c>match_analysis/scoring/{death_attribution,sub_scores}.rs</c>.
/// </summary>
public static class DeathAttributionEngine
{
    public const int LanePhaseSeconds = 14 * 60;
    public const double IsolatedDistance = 2000.0;
    public const int CollapseWindowSeconds = 30;
    public const int CollapseMinTeammates = 2;
    public const double CollapseDistance = 3000.0;
    public const double ShutdownUnit = 300.0;
    public const int AllyPresentWindowSeconds = 30;
    public const double AllyPresentDistance = 3000.0;
    public const double PartnerAbsentDistance = 3000.0;
    public const double PartnerRelief = 0.7;
    public const int PartnerMinEnemies = 2;
    public const int TradeMinGap = 3;
    public const int ConsequenceWindowSeconds = 60;
    public const double LaneDeathPenalty = 0.5;
    public const double SupportDeathFactor = 0.8;
    public const int SummonersRiftMapId = 11;

    /// <summary>
    /// Indexed by <c>enemies - allies + 1</c> (clamped). 4v1 → 4 (0.6), 4v2 → 3 (0.75), even → 1.0.
    /// </summary>
    public static readonly double[] OutnumberedFactor = [1.0, 1.0, 1.0, 0.75, 0.6, 0.5];

    private static readonly (double X, double Y) DragonPit = (9866.0, 4414.0);
    private static readonly (double X, double Y) BaronPit = (5007.0, 10471.0);
    private const double RiverSum = 14800.0;

    public static double BaseResponsibility(string kind) => kind switch
    {
        "Solo" => 1.0,
        "Isolated" => 1.0,
        "Ganked" => 0.5,
        "Fight" => 0.6,
        "Collapse" => 0.3,
        _ => 0.8
    };

    public static string KindLabel(string kind) => kind switch
    {
        "Solo" => "单杀",
        "Isolated" => "孤立阵亡",
        "Ganked" => "被抓",
        "Fight" => "团战阵亡",
        "Collapse" => "队友先崩",
        _ => "其他阵亡"
    };

    public static double GetOutnumberedFactor(int enemies, int allies)
    {
        int gap = Math.Max(0, enemies - allies + 1);
        return OutnumberedFactor[Math.Min(gap, OutnumberedFactor.Length - 1)];
    }

    public static IReadOnlyList<DeathAttributionEntry> AnalyzeDeaths(
        MatchTimeline timeline,
        int victimParticipantId,
        IReadOnlyDictionary<int, string>? positionsByPid = null,
        bool hasLanes = true,
        int mapId = SummonersRiftMapId) =>
        AnalyzeInternal(timeline, victimParticipantId, positionsByPid, hasLanes, mapId);

    public static IReadOnlyList<DeathAttributionEntry> AnalyzeAllDeaths(
        MatchTimeline timeline,
        IReadOnlyDictionary<int, string>? positionsByPid = null,
        bool hasLanes = true,
        int mapId = SummonersRiftMapId) =>
        AnalyzeInternal(timeline, null, positionsByPid, hasLanes, mapId);

    private static List<DeathAttributionEntry> AnalyzeInternal(
        MatchTimeline timeline,
        int? onlyVictimPid,
        IReadOnlyDictionary<int, string>? positionsByPid,
        bool hasLanes,
        int mapId)
    {
        var kills = timeline.Events
            .Select((ev, idx) => (Event: ev, Index: idx))
            .Where(x => x.Event.Type == "CHAMPION_KILL")
            .OrderBy(x => x.Event.Seconds)
            .ToList();

        if (kills.Count == 0) return [];

        var teamByPid = new Dictionary<int, int>();
        var posByPid = new Dictionary<int, string>();
        foreach (MatchTimelineParticipant p in timeline.Participants)
        {
            if (p.ParticipantId > 0)
            {
                if (p.Team > 0) teamByPid[p.ParticipantId] = p.Team;
                posByPid[p.ParticipantId] = "";
            }
        }
        if (positionsByPid is not null)
        {
            foreach (var (pid, pos) in positionsByPid)
                posByPid[pid] = FormatUtils.NormalizePosition(pos);
        }

        int TeamOf(int pid)
        {
            if (teamByPid.TryGetValue(pid, out int t)) return t;
            return pid switch
            {
                >= 1 and <= 5 => DomainConstants.TeamBlue,
                >= 6 and <= 10 => DomainConstants.TeamRed,
                _ => 0
            };
        }

        string PosOf(int pid) => posByPid.TryGetValue(pid, out string? p) ? p : "";

        // Mark kills that belong to clustered teamfights and estimate dead intervals so corpses are skipped.
        var fights = TeamfightAnalyzer.DetectTeamfights(timeline);
        var deadIntervals = TimelineRespawnEstimator.BuildDeadIntervals(timeline);
        var inFightKeys = new HashSet<(int Seconds, int VictimId, int KillerId)>();
        foreach (TeamfightSummary fight in fights)
        {
            foreach (MatchTimelineEvent k in fight.Kills)
                inFightKeys.Add((k.Seconds, k.VictimId, k.KillerId));
        }

        var entries = new List<DeathAttributionEntry>();
        foreach (var (ev, _) in kills)
        {
            if (onlyVictimPid.HasValue && ev.VictimId != onlyVictimPid.Value) continue;
            int victimTeam = TeamOf(ev.VictimId);
            if (victimTeam == 0) continue;

            string victimPos = PosOf(ev.VictimId);
            var attackers = new HashSet<int>();
            if (ev.KillerId > 0 && TeamOf(ev.KillerId) != victimTeam)
                attackers.Add(ev.KillerId);
            foreach (int a in ev.AssistIds)
            {
                if (a > 0 && TeamOf(a) != victimTeam)
                    attackers.Add(a);
            }
            int enemies = attackers.Count;

            int allies = CountAlliesPresent(kills, ev.VictimId, victimTeam, ev.Seconds, ev.PosX, ev.PosY, TeamOf);
            string kind = Classify(
                timeline, kills, inFightKeys, deadIntervals, ev, victimTeam, victimPos,
                hasLanes, mapId, TeamOf, PosOf);

            double factor = GetOutnumberedFactor(enemies, allies);
            double pool = BaseResponsibility(kind) * factor;
            if (hasLanes && kind != "Solo" && victimPos == "UTILITY")
                pool *= SupportDeathFactor;
            pool = Round2(pool);

            bool partnerDuty = hasLanes && IsPartnerAbsent(
                timeline, kills, ev, victimTeam, victimPos, enemies, mapId, TeamOf, PosOf);
            double responsibility = partnerDuty ? Round2(pool * PartnerRelief) : pool;

            int gap = Math.Max(0, enemies - allies + 1);
            int losses = CountLossesAfter(timeline.Events, victimTeam, ev.Seconds, TeamOf);
            int gains = gap >= TradeMinGap ? CountGainsAfter(timeline.Events, victimTeam, ev.Seconds, TeamOf) : 0;
            bool traded = gains > 0;
            double consequence = 1.0 + Math.Max(0, losses - gains) + ev.ShutdownBounty / ShutdownUnit;
            double penaltyScore = Round2(responsibility * consequence);

            string summary = BuildSummary(kind, enemies, allies, traded, partnerDuty, losses, gains, ev.ShutdownBounty);
            entries.Add(new DeathAttributionEntry(
                ev.Seconds,
                kind,
                enemies,
                allies,
                factor,
                traded,
                partnerDuty,
                penaltyScore,
                summary));
        }

        return entries;
    }

    public static RoleSubScores ComputeRoleSubScores(
        string position,
        bool hasLanes,
        IReadOnlyDictionary<string, double?> zScores)
    {
        double? Get(string key) => zScores.TryGetValue(key, out double? v) && v.HasValue && double.IsFinite(v.Value) ? v : null;
        double? Neg(string key) => Get(key) is double v ? -v : null;

        double? diffs = hasLanes
            ? Mean(Get("goldDiff14"), Get("xpDiff14"), Get("csDiff14"))
            : null;
        double? lane = diffs.HasValue
            ? diffs.Value + LaneDeathPenalty * (Neg("laneDeathResponsibility") ?? 0.0)
            : null;

        double? teamfight = Mean(
            Get("killParticipation"),
            Neg("fightAbsenceRate"),
            Neg("fightFirstDeathRate"),
            Get("damagePerGold"));
        double? deathQuality = Neg("deathCostPerMin") ?? Neg("deathsPerMin");
        double? growth = hasLanes
            ? Mean(Get("gpm"), Get("csm"))
            : Get("damagePerGold");
        double? resources = Mean(Get("objectiveDamagePerMin"), Get("objectiveParticipation"));
        double? vision = Mean(Get("visionPerMin"), Get("controlWardsPerMin"));

        string normPos = FormatUtils.NormalizePosition(position);
        double? duty = hasLanes ? normPos switch
        {
            "JUNGLE" => Get("gankKills"),
            "MIDDLE" => Get("roamKills"),
            "UTILITY" => Get("roamKills"),
            _ => null
        } : null;

        var weights = GetWeightProfile(normPos, hasLanes);
        double totalWeight = 0;
        double weightedSum = 0;
        Accumulate(weights, "lane", lane, ref weightedSum, ref totalWeight);
        Accumulate(weights, "teamfight", teamfight, ref weightedSum, ref totalWeight);
        Accumulate(weights, "deathQuality", deathQuality, ref weightedSum, ref totalWeight);
        Accumulate(weights, "growth", growth, ref weightedSum, ref totalWeight);
        Accumulate(weights, "resources", resources, ref weightedSum, ref totalWeight);
        Accumulate(weights, "vision", vision, ref weightedSum, ref totalWeight);
        Accumulate(weights, "duty", duty, ref weightedSum, ref totalWeight);

        double overall = totalWeight > 0 ? weightedSum / totalWeight : 0.0;

        return new RoleSubScores(
            hasLanes ? (string.IsNullOrEmpty(normPos) ? "MIDDLE" : normPos) : "NO_LANES",
            Round2(lane ?? 0),
            Round2(teamfight ?? 0),
            Round2(deathQuality ?? 0),
            Round2(growth ?? 0),
            Round2(resources ?? 0),
            Round2(vision ?? 0),
            Round2(duty ?? 0),
            Round2(overall));
    }

    public static double CombineSubScores(RoleSubScores scores, string position, bool hasLanes = true)
    {
        var weights = GetWeightProfile(FormatUtils.NormalizePosition(position), hasLanes);
        double totalWeight = 0;
        double weightedSum = 0;
        AccumulateAll(weights, "lane", scores.Lane, ref weightedSum, ref totalWeight);
        AccumulateAll(weights, "teamfight", scores.Teamfight, ref weightedSum, ref totalWeight);
        AccumulateAll(weights, "deathQuality", scores.DeathQuality, ref weightedSum, ref totalWeight);
        AccumulateAll(weights, "growth", scores.Growth, ref weightedSum, ref totalWeight);
        AccumulateAll(weights, "resources", scores.Resources, ref weightedSum, ref totalWeight);
        AccumulateAll(weights, "vision", scores.Vision, ref weightedSum, ref totalWeight);
        AccumulateAll(weights, "duty", scores.Duty, ref weightedSum, ref totalWeight);
        return totalWeight > 0 ? Round2(weightedSum / totalWeight) : 0.0;
    }

    private static string Classify(
        MatchTimeline timeline,
        List<(MatchTimelineEvent Event, int Index)> kills,
        HashSet<(int Seconds, int VictimId, int KillerId)> inFightKeys,
        IReadOnlyList<DeadInterval> deadIntervals,
        MatchTimelineEvent ev,
        int victimTeam,
        string victimPos,
        bool hasLanes,
        int mapId,
        Func<int, int> teamOf,
        Func<int, string> posOf)
    {
        // 1. Solo kill by lane opponent (no assists)
        if (hasLanes && victimPos.Length > 0 && ev.AssistIds.Count == 0 && ev.KillerId > 0)
        {
            if (teamOf(ev.KillerId) != victimTeam && string.Equals(posOf(ev.KillerId), victimPos, StringComparison.Ordinal))
                return "Solo";
        }

        // 2. Ganked during lane phase inside own lane area
        if (hasLanes && ev.Seconds < LanePhaseSeconds && InOwnLaneArea(victimTeam, victimPos, ev.PosX, ev.PosY, mapId))
        {
            bool hasRoamer = false;
            if (ev.KillerId > 0 && IsRoamerGanking(ev.KillerId, victimTeam, victimPos, teamOf, posOf))
                hasRoamer = true;
            if (!hasRoamer)
            {
                foreach (int a in ev.AssistIds)
                {
                    if (a > 0 && IsRoamerGanking(a, victimTeam, victimPos, teamOf, posOf))
                    {
                        hasRoamer = true;
                        break;
                    }
                }
            }
            if (hasRoamer) return "Ganked";
        }

        // 3. Isolated death (nearest ALIVE ally > 2000 units; skip teammates estimated dead at deathTimestampMs)
        double? nearestAlly = NearestAllyDistance(timeline.Frames, deadIntervals, ev.VictimId, victimTeam, ev.Seconds, ev.PosX, ev.PosY, teamOf);
        if (nearestAlly.HasValue && nearestAlly.Value > IsolatedDistance)
            return "Isolated";

        // 4. Fight vs Collapse (>= 2 teammates died within 30s & 3000 units)
        int downNearby = CountTeammatesDown(kills, ev.VictimId, victimTeam, ev.Seconds, ev.PosX, ev.PosY, teamOf);
        bool collapsed = downNearby >= CollapseMinTeammates;
        if (inFightKeys.Contains((ev.Seconds, ev.VictimId, ev.KillerId)) && !collapsed)
            return "Fight";
        if (collapsed)
            return "Collapse";

        return "Other";
    }

    private static bool IsRoamerGanking(int pid, int victimTeam, string victimPos, Func<int, int> teamOf, Func<int, string> posOf)
    {
        if (teamOf(pid) == victimTeam) return false;
        string p = posOf(pid);
        if (p is not ("JUNGLE" or "MIDDLE" or "UTILITY")) return false;
        return LaneGroup(p) != LaneGroup(victimPos);
    }

    private static string LaneGroup(string pos) => pos is "BOTTOM" or "UTILITY" ? "BOTTOM" : pos;

    private static bool InOwnLaneArea(int team, string pos, double x, double y, int mapId)
    {
        if (mapId != SummonersRiftMapId || (x == 0 && y == 0)) return false;
        if (Dist(x, y, DragonPit.X, DragonPit.Y) <= 1000.0) return false;
        if (Dist(x, y, BaronPit.X, BaronPit.Y) <= 1000.0) return false;
        if ((x <= 3000.0 && y <= 3000.0) || (x >= 11800.0 && y >= 11800.0)) return false;

        bool topZone = x <= 2000.0 || y >= 12800.0;
        bool botZone = y <= 2000.0 || x >= 12800.0;
        bool midZone = !topZone && !botZone && Math.Abs(x - y) <= 1300.0;
        bool riverZone = !topZone && !botZone && !midZone && Math.Abs(x + y - RiverSum) <= 1300.0;
        bool blueHalf = x + y < RiverSum;

        return pos switch
        {
            "TOP" => topZone,
            "MIDDLE" => midZone,
            "BOTTOM" or "UTILITY" => botZone,
            "JUNGLE" => !topZone && !botZone && !midZone && !riverZone &&
                ((team == DomainConstants.TeamBlue && blueHalf) || (team == DomainConstants.TeamRed && !blueHalf)),
            _ => false
        };
    }

    private static bool IsPartnerAbsent(
        MatchTimeline timeline,
        List<(MatchTimelineEvent Event, int Index)> kills,
        MatchTimelineEvent ev,
        int victimTeam,
        string victimPos,
        int enemies,
        int mapId,
        Func<int, int> teamOf,
        Func<int, string> posOf)
    {
        if (victimPos != "BOTTOM" || enemies < PartnerMinEnemies || ev.Seconds >= LanePhaseSeconds)
            return false;
        if (!InOwnLaneArea(victimTeam, victimPos, ev.PosX, ev.PosY, mapId))
            return false;

        int guardianPid = 0;
        for (int pid = 1; pid <= 10; pid++)
        {
            if (teamOf(pid) == victimTeam && posOf(pid) == "UTILITY")
            {
                guardianPid = pid;
                break;
            }
        }
        if (guardianPid == 0) return false;

        // If support also died within 30s, they fought together rather than roaming away.
        foreach (var (k, _) in kills)
        {
            if (k.VictimId == guardianPid && Math.Abs(k.Seconds - ev.Seconds) <= CollapseWindowSeconds)
                return false;
        }

        MapPoint[] positions = TimelineEngine.AnimatedPositions(timeline.Frames, ev.Seconds);
        int idx = guardianPid - 1;
        if (idx < 0 || idx >= positions.Length || !positions[idx].IsKnown)
            return false;

        return Dist(positions[idx].X, positions[idx].Y, ev.PosX, ev.PosY) > PartnerAbsentDistance;
    }

    private static int CountAlliesPresent(
        List<(MatchTimelineEvent Event, int Index)> kills,
        int victimId,
        int victimTeam,
        int seconds,
        double x,
        double y,
        Func<int, int> teamOf)
    {
        var present = new HashSet<int> { victimId };
        foreach (var (k, _) in kills)
        {
            if (Math.Abs(k.Seconds - seconds) > AllyPresentWindowSeconds) continue;
            if (Dist(k.PosX, k.PosY, x, y) > AllyPresentDistance) continue;

            if (k.VictimId > 0 && teamOf(k.VictimId) == victimTeam) present.Add(k.VictimId);
            if (k.KillerId > 0 && teamOf(k.KillerId) == victimTeam) present.Add(k.KillerId);
            foreach (int a in k.AssistIds)
                if (a > 0 && teamOf(a) == victimTeam) present.Add(a);
        }
        return present.Count;
    }

    private static int CountTeammatesDown(
        List<(MatchTimelineEvent Event, int Index)> kills,
        int victimId,
        int victimTeam,
        int seconds,
        double x,
        double y,
        Func<int, int> teamOf)
    {
        var down = new HashSet<int>();
        foreach (var (k, _) in kills)
        {
            if (k.VictimId == victimId || teamOf(k.VictimId) != victimTeam) continue;
            if (k.Seconds < seconds - CollapseWindowSeconds || k.Seconds > seconds) continue;
            if (Dist(k.PosX, k.PosY, x, y) <= CollapseDistance)
                down.Add(k.VictimId);
        }
        return down.Count;
    }

    private static double? NearestAllyDistance(
        IReadOnlyList<MatchTimelineFrame> frames,
        IReadOnlyList<DeadInterval> deadIntervals,
        int victimId,
        int victimTeam,
        int seconds,
        double x,
        double y,
        Func<int, int> teamOf)
    {
        if (frames.Count == 0) return null;
        long deathTimestampMs = seconds * 1000L;
        MapPoint[] positions = TimelineEngine.AnimatedPositions(frames, seconds);
        double? nearest = null;
        for (int pid = 1; pid <= Math.Min(10, positions.Length); pid++)
        {
            if (pid == victimId || teamOf(pid) != victimTeam) continue;
            if (TimelineRespawnEstimator.IsDeadAt(deadIntervals, pid, deathTimestampMs)) continue;
            MapPoint pt = positions[pid - 1];
            if (!pt.IsKnown) continue;
            double d = Dist(pt.X, pt.Y, x, y);
            if (nearest is null || d < nearest.Value)
                nearest = d;
        }
        return nearest;
    }

    private static int CountLossesAfter(
        IReadOnlyList<MatchTimelineEvent> events,
        int victimTeam,
        int seconds,
        Func<int, int> teamOf)
    {
        int count = 0;
        foreach (MatchTimelineEvent e in events)
        {
            if (e.Seconds <= seconds || e.Seconds > seconds + ConsequenceWindowSeconds) continue;
            if (e.Type == "ELITE_MONSTER_KILL")
            {
                int kt = e.KillerId > 0 ? teamOf(e.KillerId) : e.Team;
                if (kt != victimTeam) count++;
            }
            else if (e.Type == "BUILDING_KILL")
            {
                int actorTeam = e.KillerId > 0 ? teamOf(e.KillerId) : e.Team;
                if (actorTeam != 0 && actorTeam != victimTeam) count++;
            }
        }
        return count;
    }

    private static int CountGainsAfter(
        IReadOnlyList<MatchTimelineEvent> events,
        int victimTeam,
        int seconds,
        Func<int, int> teamOf)
    {
        int count = 0;
        foreach (MatchTimelineEvent e in events)
        {
            if (e.Seconds <= seconds || e.Seconds > seconds + ConsequenceWindowSeconds) continue;
            if (e.Type == "ELITE_MONSTER_KILL")
            {
                int kt = e.KillerId > 0 ? teamOf(e.KillerId) : e.Team;
                if (kt == victimTeam) count++;
            }
            else if (e.Type == "BUILDING_KILL")
            {
                int actorTeam = e.KillerId > 0 ? teamOf(e.KillerId) : e.Team;
                if (actorTeam == victimTeam) count++;
            }
        }
        return count;
    }

    private static string BuildSummary(
        string kind,
        int enemies,
        int allies,
        bool traded,
        bool partnerDuty,
        int losses,
        int gains,
        int shutdownBounty)
    {
        var parts = new List<string> { KindLabel(kind) };
        if (enemies >= 2)
            parts.Add($"{enemies}打{allies}");
        if (partnerDuty)
            parts.Add("辅助缺位分责");
        if (traded)
            parts.Add($"换回{gains}资源");
        if (losses > 0)
            parts.Add($"失{losses}资源/塔");
        if (shutdownBounty > 0)
            parts.Add($"终结赏金{shutdownBounty}");
        return string.Join(" · ", parts);
    }

    private static (string Key, double Weight)[] GetWeightProfile(string normPos, bool hasLanes)
    {
        if (!hasLanes)
        {
            return
            [
                ("teamfight", 0.5),
                ("deathQuality", 0.3),
                ("growth", 0.2)
            ];
        }

        return normPos switch
        {
            "TOP" =>
            [
                ("lane", 0.3),
                ("teamfight", 0.2),
                ("deathQuality", 0.25),
                ("growth", 0.15),
                ("resources", 0.1)
            ],
            "JUNGLE" =>
            [
                ("lane", 0.1),
                ("teamfight", 0.2),
                ("deathQuality", 0.2),
                ("growth", 0.1),
                ("resources", 0.25),
                ("duty", 0.15)
            ],
            "BOTTOM" =>
            [
                ("lane", 0.2),
                ("teamfight", 0.35),
                ("deathQuality", 0.2),
                ("growth", 0.15),
                ("resources", 0.1)
            ],
            "UTILITY" =>
            [
                ("lane", 0.13),
                ("teamfight", 0.22),
                ("deathQuality", 0.17),
                ("growth", 0.13),
                ("resources", 0.09),
                ("vision", 0.13),
                ("duty", 0.13)
            ],
            _ =>
            [
                ("lane", 0.25),
                ("teamfight", 0.2),
                ("deathQuality", 0.2),
                ("growth", 0.15),
                ("resources", 0.1),
                ("duty", 0.1)
            ]
        };
    }

    private static void Accumulate(
        (string Key, double Weight)[] profile,
        string key,
        double? value,
        ref double weightedSum,
        ref double totalWeight)
    {
        if (!value.HasValue || !double.IsFinite(value.Value)) return;
        AccumulateAll(profile, key, value.Value, ref weightedSum, ref totalWeight);
    }

    private static void AccumulateAll(
        (string Key, double Weight)[] profile,
        string key,
        double value,
        ref double weightedSum,
        ref double totalWeight)
    {
        if (!double.IsFinite(value)) return;
        foreach (var (k, w) in profile)
        {
            if (k == key && w > 0)
            {
                weightedSum += w * value;
                totalWeight += w;
                return;
            }
        }
    }

    private static double? Mean(params ReadOnlySpan<double?> values)
    {
        double sum = 0;
        int count = 0;
        foreach (double? v in values)
        {
            if (v.HasValue && double.IsFinite(v.Value))
            {
                sum += v.Value;
                count++;
            }
        }
        return count > 0 ? sum / count : null;
    }

    private static double Dist(double x1, double y1, double x2, double y2) =>
        Math.Sqrt((x1 - x2) * (x1 - x2) + (y1 - y2) * (y1 - y2));

    private static double Round2(double value) =>
        Math.Round(value, 2, MidpointRounding.AwayFromZero);
}

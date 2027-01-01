using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Analytics;

/// <summary>
/// 16-feature logistic regression win-probability curve and debounced turning-point extractor.
/// Model weights trained on 9,216 games (AUC 0.893–0.924) ported verbatim from
/// rank-analysis <c>win_prob/{features,model,turning}.rs</c> and <c>model.json</c>.
/// </summary>
public static class WinProbEngine
{
    public const int FeatureCount = 16;
    public const int DesignCols = 2 + 2 * FeatureCount;
    public const double TimeScale = 30.0;
    public const int BaronBuffSeconds = 180;
    public const int ElderBuffSeconds = 150;
    public const double TurningMinDelta = 0.10;
    public const int TurningMinGapMinutes = 2;
    public const int TurningMaxPoints = 3;
    public const int TeamfightKillsThreshold = 3;

    // Cumulative Summoner's Rift XP required for levels 1..18 (used when frame.Xp is absent).
    private static readonly int[] LevelCumulativeXp =
    [
        0, 0, 280, 660, 1140, 1720, 2400, 3180, 4060, 5040,
        6120, 7300, 8580, 9960, 11440, 13020, 14700, 16480, 18360
    ];

    private static readonly double[] Mu =
    [
        0.0,
        0.5041643730626797,
        0.11206047807639279,
        0.05306102302047791,
        -0.021147899708204864,
        -0.051700851840485534,
        -0.008848359078531081,
        -0.03604824606271426,
        0.2207023543338156,
        0.10606144747930771,
        0.08154188648730278,
        0.0612503511446908,
        0.009966825960512663,
        0.0088291983508784,
        0.3493650167331609,
        0.24308939128966006,
        -0.08967707678742796,
        -0.06528254766231009,
        -0.000974274287440143,
        -0.0011090488972026941,
        -0.00865155567246847,
        -0.008674288739175369,
        0.054583716953834016,
        0.04432558298137751,
        0.16780900326869022,
        0.11042684580323224,
        0.0,
        0.0,
        -0.0030056361767528414,
        -0.0027839887763601986,
        -0.00047252302940846934,
        -0.000510519726618635,
        -0.023187728041075405,
        -0.021309814352034436
    ];

    private static readonly double[] Sd =
    [
        1.0,
        0.30601120952271244,
        4.353642627456944,
        3.3491424945596733,
        4.654908777597183,
        3.9723845718402853,
        5.322714224296707,
        4.059676257005759,
        7.699001104506534,
        5.911945260405384,
        2.3751240164814895,
        2.0442364633718646,
        0.5978219857705842,
        0.6210751470833862,
        10.073173138766071,
        8.29729231358497,
        1.4178191177558768,
        1.1279611899229656,
        0.077337538844311,
        0.09723421043987154,
        0.4988216142036946,
        0.5032969944664806,
        0.6238824780091559,
        0.5140485651598422,
        2.195752576026447,
        1.5352793388772645,
        1.0,
        1.0,
        0.3206871236965895,
        0.2944676680710938,
        0.05793230223474613,
        0.07045905732661926,
        0.5381913468110945,
        0.5320446545301535
    ];

    private static readonly double[] Weights =
    [
        0.11417889031549398,
        0.0030892081434977627,
        1.480294161891243,
        -0.4905747436457292,
        0.638431931502515,
        -0.04419245387319224,
        0.5011839600659612,
        -0.49429768795627255,
        0.42797545037978024,
        -0.5223815727384341,
        -0.5181737106950832,
        0.6676471443227685,
        0.529187243842416,
        -0.398246257935693,
        0.07053157325582908,
        -0.1975227946722203,
        0.5496085428311647,
        -0.3061073438694548,
        0.05937285415484982,
        -0.09844453071298932,
        0.15914584420292027,
        -0.2804165351639051,
        0.037008980121096456,
        -0.002028790195710624,
        0.1759232123376557,
        -0.12513178876344566,
        0.0,
        0.0,
        -0.13695104903925318,
        0.18662682868254032,
        -0.06694074184423092,
        0.09631534639045453,
        0.011246404632243419,
        0.14492244604171883
    ];

    public static double PredictBlueWinProb(int minute, ReadOnlySpan<double> features16)
    {
        if (features16.Length != FeatureCount)
            throw new ArgumentException($"Expected {FeatureCount} features, got {features16.Length}.", nameof(features16));

        double m = minute / TimeScale;
        double z = Weights[0] + Weights[1] * ((m - Mu[1]) / Sd[1]);
        for (int i = 0; i < FeatureCount; i++)
        {
            int col = 2 + 2 * i;
            double v = features16[i];
            z += Weights[col] * ((v - Mu[col]) / Sd[col]);
            z += Weights[col + 1] * ((v * m - Mu[col + 1]) / Sd[col + 1]);
        }
        return 1.0 / (1.0 + Math.Exp(-z));
    }

    public static IReadOnlyList<WinProbPoint> ComputeCurve(MatchTimeline timeline)
    {
        if (timeline.Frames.Count == 0) return [];

        var teamByPid = BuildTeamMap(timeline.Participants);
        var orderedFrames = timeline.Frames.OrderBy(f => f.Minute).ToList();
        var orderedEvents = timeline.Events.OrderBy(e => e.Seconds).ToList();

        var state = new CumulativeState();
        int nextEvent = 0;
        var points = new List<WinProbPoint>(orderedFrames.Count);
        Span<double> features = stackalloc double[FeatureCount];

        foreach (MatchTimelineFrame frame in orderedFrames)
        {
            int frameSec = frame.Minute * 60;
            while (nextEvent < orderedEvents.Count && orderedEvents[nextEvent].Seconds <= frameSec)
            {
                state.Apply(orderedEvents[nextEvent], teamByPid);
                nextEvent++;
            }

            if (frame.Minute < 1) continue;

            int goldDiff = frame.BlueGold - frame.RedGold;
            int xpDiff = ResolveXpDiff(frame, teamByPid);
            int csDiff = ResolveCsDiff(frame, teamByPid);

            features[0] = goldDiff / 1000.0;
            features[1] = xpDiff / 1000.0;
            features[2] = csDiff / 10.0;
            features[3] = state.Kills;
            features[4] = state.Towers;
            features[5] = state.Inhibs;
            features[6] = state.Plates;
            features[7] = state.Dragons;
            features[8] = state.Elders;
            features[9] = state.Barons;
            features[10] = state.Heralds;
            features[11] = state.Grubs;
            features[12] = state.Atakhan;
            features[13] = ActiveFlag(state.BaronUntilBlue, frameSec) - ActiveFlag(state.BaronUntilRed, frameSec);
            features[14] = ActiveFlag(state.ElderUntilBlue, frameSec) - ActiveFlag(state.ElderUntilRed, frameSec);
            features[15] = SoulPoint(state.BlueDragons) - SoulPoint(state.RedDragons);

            double prob = PredictBlueWinProb(frame.Minute, features);
            var point = new WinProbPoint(
                frame.Minute,
                Math.Round(prob, 4),
                goldDiff,
                xpDiff,
                state.Kills,
                state.Towers,
                state.Dragons,
                state.Barons);

            if (points.Count > 0 && points[^1].Minute == frame.Minute)
                points[^1] = point;
            else
                points.Add(point);
        }

        return points;
    }

    public static IReadOnlyList<TurningPoint> FindTurningPoints(
        MatchTimeline timeline,
        IReadOnlyList<WinProbPoint> curve)
    {
        if (curve.Count < 2) return [];

        var teamByPid = BuildTeamMap(timeline.Participants);
        var candidates = new List<(int Index, double Delta)>();
        for (int i = 1; i < curve.Count; i++)
        {
            double delta = curve[i].BlueWinProb - curve[i - 1].BlueWinProb;
            if (Math.Abs(delta) < TurningMinDelta) continue;

            if (i + 1 < curve.Count)
            {
                double back = curve[i + 1].BlueWinProb - curve[i].BlueWinProb;
                bool opposite = (back > 0 && delta < 0) || (back < 0 && delta > 0);
                if (opposite && Math.Abs(back) > Math.Abs(delta) / 2.0)
                    continue;
            }
            candidates.Add((i, delta));
        }

        candidates = candidates
            .OrderByDescending(c => Math.Abs(c.Delta))
            .ThenBy(c => c.Index)
            .ToList();

        var picked = new List<(int Index, double Delta)>();
        foreach (var cand in candidates)
        {
            if (picked.Count == TurningMaxPoints) break;
            if (picked.All(p => Math.Abs(curve[p.Index].Minute - curve[cand.Index].Minute) >= TurningMinGapMinutes))
                picked.Add(cand);
        }

        picked.Sort((a, b) => a.Index.CompareTo(b.Index));

        var result = new List<TurningPoint>(picked.Count);
        foreach (var (idx, delta) in picked)
        {
            int fromSec = curve[idx - 1].Minute * 60;
            int toSec = curve[idx].Minute * 60;
            var (desc, kind) = DescribeWindow(timeline.Events, teamByPid, fromSec, toSec);
            result.Add(new TurningPoint(
                curve[idx].Minute,
                Math.Round(delta, 4),
                curve[idx - 1].BlueWinProb,
                curve[idx].BlueWinProb,
                desc,
                kind));
        }

        return result;
    }

    private static (string Description, string Kind) DescribeWindow(
        IReadOnlyList<MatchTimelineEvent> events,
        Dictionary<int, int> teamByPid,
        int fromSec,
        int toSec)
    {
        int blueKills = 0, redKills = 0;
        var buildings = new List<(bool Blue, string Name, int Count)>();
        var monsters = new List<(bool Blue, string Name, int Count)>();

        foreach (MatchTimelineEvent e in events)
        {
            if (e.Seconds <= fromSec || e.Seconds > toSec) continue;

            if (e.Type == "CHAMPION_KILL")
            {
                int victimSide = SideOfTeam(ResolveTeam(e.VictimId, 0, teamByPid));
                if (victimSide < 0) blueKills++;
                else if (victimSide > 0) redKills++;
            }
            else if (e.Type == "BUILDING_KILL")
            {
                string? name = e.BuildingType switch
                {
                    "TOWER_BUILDING" => "塔",
                    "INHIBITOR_BUILDING" => "水晶",
                    _ => null
                };
                if (name is null) continue;
                int killerSide = ResolveBuildingDestroyerSide(e, teamByPid);
                if (killerSide != 0) Bump(buildings, killerSide > 0, name);
            }
            else if (e.Type == "ELITE_MONSTER_KILL")
            {
                string? name = MonsterCn(e.MonsterType, e.MonsterSubType);
                int killerSide = SideOfTeam(ResolveTeam(e.KillerId, e.Team, teamByPid));
                if (name is not null && killerSide != 0)
                    Bump(monsters, killerSide > 0, name);
            }
        }

        var parts = new List<string>();
        string kind = "swing";
        if (blueKills + redKills >= TeamfightKillsThreshold)
        {
            parts.Add(blueKills >= redKills
                ? $"团战蓝方 {blueKills} 换 {redKills}"
                : $"团战红方 {redKills} 换 {blueKills}");
            kind = "teamfight";
        }
        else
        {
            if (blueKills > 0) parts.Add($"蓝方击杀 {blueKills}");
            if (redKills > 0) parts.Add($"红方击杀 {redKills}");
        }

        foreach (var (blue, name, n) in buildings)
        {
            parts.Add($"{(blue ? "蓝方" : "红方")}推掉 {n} 座{name}");
            if (kind == "swing") kind = "tower";
        }

        foreach (var (blue, name, n) in monsters)
        {
            string times = n > 1 ? $"×{n}" : "";
            parts.Add($"{(blue ? "蓝方" : "红方")}拿下{name}{times}");
            if (kind is "swing" or "tower") kind = "objective";
        }

        return parts.Count == 0
            ? ("经济差拉开", kind)
            : (string.Join("，", parts), kind);
    }

    private static void Bump(List<(bool Blue, string Name, int Count)> list, bool blue, string name)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Blue == blue && list[i].Name == name)
            {
                list[i] = (blue, name, list[i].Count + 1);
                return;
            }
        }
        list.Add((blue, name, 1));
    }

    private static string? MonsterCn(string monsterType, string monsterSubType) => monsterType switch
    {
        "DRAGON" when monsterSubType == "ELDER_DRAGON" => "远古龙",
        "DRAGON" => "小龙",
        "BARON_NASHOR" => "大龙",
        "RIFTHERALD" => "先锋",
        "HORDE" => "虚空巢虫",
        "ATAKHAN" => "阿塔坎",
        _ => null
    };

    private static int ResolveXpDiff(MatchTimelineFrame frame, Dictionary<int, int> teamByPid)
    {
        if (frame.BlueXp.HasValue && frame.RedXp.HasValue)
            return frame.BlueXp.Value - frame.RedXp.Value;

        if (frame.Xp is { Count: >= 10 })
        {
            int diff = 0;
            for (int i = 0; i < 10; i++)
                diff += SideOfTeam(ResolveTeam(i + 1, 0, teamByPid)) * frame.Xp[i];
            return diff;
        }

        int estDiff = 0;
        for (int i = 0; i < Math.Min(10, frame.Level.Count); i++)
        {
            int lvl = Math.Clamp(frame.Level[i], 1, 18);
            estDiff += SideOfTeam(ResolveTeam(i + 1, 0, teamByPid)) * LevelCumulativeXp[lvl];
        }
        return estDiff;
    }

    private static int ResolveCsDiff(MatchTimelineFrame frame, Dictionary<int, int> teamByPid)
    {
        if (frame.BlueCs != 0 || frame.RedCs != 0)
            return frame.BlueCs - frame.RedCs;

        if (frame.Cs is { Count: >= 10 })
        {
            int diff = 0;
            for (int i = 0; i < 10; i++)
                diff += SideOfTeam(ResolveTeam(i + 1, 0, teamByPid)) * frame.Cs[i];
            return diff;
        }

        return 0;
    }

    private static Dictionary<int, int> BuildTeamMap(IReadOnlyList<MatchTimelineParticipant> participants)
    {
        var map = new Dictionary<int, int>(participants.Count);
        foreach (MatchTimelineParticipant p in participants)
        {
            if (p.ParticipantId > 0 && p.Team > 0)
                map[p.ParticipantId] = p.Team;
        }
        return map;
    }

    private static int ResolveTeam(int pid, int fallbackTeam, Dictionary<int, int> teamByPid)
    {
        if (pid > 0 && teamByPid.TryGetValue(pid, out int t)) return t;
        if (fallbackTeam is DomainConstants.TeamBlue or DomainConstants.TeamRed) return fallbackTeam;
        return pid switch
        {
            >= 1 and <= 5 => DomainConstants.TeamBlue,
            >= 6 and <= 10 => DomainConstants.TeamRed,
            _ => 0
        };
    }

    /// <summary>
    /// In normalized <see cref="MatchTimelineEvent"/>, <c>Team</c> may carry the killer's team (when KillerId is set)
    /// or the destroyed building's owner team (raw Riot schema when KillerId == 0). Prefer killer's team when known.
    /// </summary>
    private static int ResolveBuildingDestroyerSide(MatchTimelineEvent e, Dictionary<int, int> teamByPid)
    {
        if (e.KillerId > 0 && teamByPid.TryGetValue(e.KillerId, out int kt))
            return SideOfTeam(kt);
        if (e.KillerId is >= 1 and <= 5) return 1;
        if (e.KillerId is >= 6 and <= 10) return -1;
        // Fallback: event.Team is treated as acting/killer team when already normalized, mirroring TimelineEngine.SnapshotAt.
        return SideOfTeam(e.Team);
    }

    private static int SideOfTeam(int team) => team switch
    {
        DomainConstants.TeamBlue => 1,
        DomainConstants.TeamRed => -1,
        _ => 0
    };

    private static double SoulPoint(int dragons) => dragons switch
    {
        <= 2 => 0.0,
        3 => 1.0,
        _ => 2.0
    };

    private static double ActiveFlag(int untilSec, int nowSec) => untilSec > nowSec ? 1.0 : 0.0;

    private struct CumulativeState
    {
        public int Kills;
        public int Towers;
        public int Inhibs;
        public int Plates;
        public int Dragons;
        public int Elders;
        public int Barons;
        public int Heralds;
        public int Grubs;
        public int Atakhan;
        public int BlueDragons;
        public int RedDragons;
        public int BaronUntilBlue;
        public int BaronUntilRed;
        public int ElderUntilBlue;
        public int ElderUntilRed;

        public void Apply(MatchTimelineEvent e, Dictionary<int, int> teamByPid)
        {
            switch (e.Type)
            {
                case "CHAMPION_KILL":
                    Kills -= SideOfTeam(ResolveTeam(e.VictimId, 0, teamByPid));
                    break;
                case "BUILDING_KILL":
                {
                    int side = ResolveBuildingDestroyerSide(e, teamByPid);
                    if (e.BuildingType == "TOWER_BUILDING") Towers += side;
                    else if (e.BuildingType == "INHIBITOR_BUILDING") Inhibs += side;
                    break;
                }
                case "TURRET_PLATE_DESTROYED":
                    Plates += ResolveBuildingDestroyerSide(e, teamByPid);
                    break;
                case "ELITE_MONSTER_KILL":
                {
                    int s = SideOfTeam(ResolveTeam(e.KillerId, e.Team, teamByPid));
                    switch (e.MonsterType)
                    {
                        case "DRAGON" when e.MonsterSubType == "ELDER_DRAGON":
                            Elders += s;
                            if (s > 0) ElderUntilBlue = e.Seconds + ElderBuffSeconds;
                            else if (s < 0) ElderUntilRed = e.Seconds + ElderBuffSeconds;
                            break;
                        case "DRAGON":
                            Dragons += s;
                            if (s > 0) BlueDragons++;
                            else if (s < 0) RedDragons++;
                            break;
                        case "BARON_NASHOR":
                            Barons += s;
                            if (s > 0) BaronUntilBlue = e.Seconds + BaronBuffSeconds;
                            else if (s < 0) BaronUntilRed = e.Seconds + BaronBuffSeconds;
                            break;
                        case "RIFTHERALD":
                            Heralds += s;
                            break;
                        case "HORDE":
                            Grubs += s;
                            break;
                        case "ATAKHAN":
                            Atakhan += s;
                            break;
                    }
                    break;
                }
            }
        }
    }
}

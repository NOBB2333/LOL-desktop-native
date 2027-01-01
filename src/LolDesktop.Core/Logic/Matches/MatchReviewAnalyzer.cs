using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Matches;

/// <summary>
/// Pure deep match review analyzer ported from rank-analysis
/// <c>match_analysis/{lane_facts,timeline/item,timeline/skill,timeline/vision,timeline/turn}.rs</c>.
/// Produces 14-min lane matchups, completed-item spike timings, skill order checks,
/// 10-min vision buckets, non-overlapping 2-min gold swings, and role-aware benchmarks.
/// </summary>
public static class MatchReviewAnalyzer
{
    public const int ControlWardItemId = 2055;
    public const double LateSpikeThresholdMinutes = 2.0;
    public const int TurnWindowMinutes = 2;
    public const int TurnMinSwingGold = 1500;
    public const int TurnMaxWindows = 3;
    public const int VisionBucketMinutes = 10;

    private static readonly string[] RoleOrder = ["TOP", "JUNGLE", "MIDDLE", "BOTTOM", "UTILITY"];
    private static readonly string[] SlotKeys = ["", "Q", "W", "E", "R"];
    private static readonly int[] UltExpectedLevels = [6, 11, 16];

    /// <summary>Champions that unlock R at level 1 or do not follow standard 6/11/16 rank checks.</summary>
    public static readonly IReadOnlySet<int> SingleRankUltChampions = new HashSet<int>
    {
        126, // Jayce
        76,  // Nidalee
        60,  // Elise
        77,  // Udyr
        43,  // Karma
        102  // Shyvana
    };

    /// <summary>Completed tier-2 boots.</summary>
    public static readonly IReadOnlySet<int> BootsItemIds = new HashSet<int>
    {
        3006, // Berserker's Greaves
        3009, // Boots of Swiftness
        3010, // Symbiotic Soles
        3020, // Sorcerer's Shoes
        3047, // Plated Steelcaps
        3111, // Mercury's Treads
        3117, // Mobility Boots
        3158  // Ionian Boots of Lucidity
    };

    /// <summary>Known completed legendary/core items across Seasons 14–16.</summary>
    public static readonly IReadOnlySet<int> LegendaryItemIds = new HashSet<int>
    {
        2501, 2502, 2503, 2504,
        3003, 3004, 3026, 3031, 3032, 3033, 3036, 3040, 3042, 3046, 3050, 3053, 3065, 3068,
        3071, 3072, 3073, 3074, 3075, 3078, 3083, 3084, 3085, 3087, 3089, 3091, 3094,
        3100, 3102, 3107, 3109, 3110, 3115, 3116, 3118, 3119, 3121, 3124, 3135, 3137, 3139,
        3142, 3143, 3146, 3152, 3153, 3156, 3157, 3161, 3165, 3179, 3181, 3190, 3193,
        3222, 3302, 3504, 3508, 3742, 3748, 3814, 3869, 3870, 3871, 3876, 3877,
        4005, 4401, 4628, 4629, 4633, 4645, 4646,
        6333, 6609, 6610, 6616, 6617, 6620, 6621, 6630, 6631, 6653, 6655, 6657,
        6662, 6664, 6665, 6672, 6673, 6675, 6676, 6692, 6694, 6695, 6696, 6697, 6698, 6699, 6701,
        8001, 8020
    };

    /// <summary>Consumables, trinkets, starter items, and ward items that must never count as legendaries.</summary>
    private static readonly IReadOnlySet<int> NonLegendaryIds = new HashSet<int>
    {
        1001, 1054, 1055, 1056, 1082, 1083, 1101, 1102, 1103,
        2003, 2031, 2055, 2138, 2139, 2140, 2403, 2420, 2421,
        3340, 3363, 3364, 3513, 3865, 3866, 3867
    };

    public readonly record struct RoleRangeSet(
        (double Low, double High) DamageSharePct,
        (double Low, double High) GoldSharePct,
        (double Low, double High) KillParticipationPct,
        (double Low, double High) DamageTakenSharePct,
        (double Low, double High) CsPerMin,
        (double Low, double High) VisionPerMin,
        (double Low, double High) DeathsPerGame);

    public static bool IsBoots(int itemId) => BootsItemIds.Contains(itemId);

    public static bool IsLegendary(int itemId) =>
        itemId > 0 && !IsBoots(itemId) && !NonLegendaryIds.Contains(itemId) && LegendaryItemIds.Contains(itemId);

    /// <summary>Empirical role benchmark ranges aligned with rank-analysis <c>ROLE_BENCHMARKS</c>.</summary>
    public static RoleRangeSet? GetRoleRanges(string? position) => FormatUtils.NormalizePosition(position) switch
    {
        "TOP" => new((18.0, 30.0), (19.0, 25.0), (35.0, 65.0), (20.0, 34.0), (6.0, 9.0), (0.6, 1.4), (2.0, 6.0)),
        "JUNGLE" => new((13.0, 24.0), (17.0, 23.0), (50.0, 80.0), (18.0, 32.0), (4.3, 6.8), (0.8, 1.8), (2.0, 6.0)),
        "MIDDLE" => new((22.0, 34.0), (19.0, 25.0), (45.0, 75.0), (12.0, 24.0), (6.5, 9.5), (0.6, 1.5), (2.0, 5.5)),
        "BOTTOM" => new((22.0, 34.0), (22.0, 28.0), (45.0, 75.0), (10.0, 22.0), (7.0, 10.0), (0.5, 1.3), (1.5, 5.5)),
        "UTILITY" => new((5.0, 15.0), (10.0, 16.0), (55.0, 85.0), (12.0, 26.0), (0.0, 2.5), (1.6, 3.6), (2.0, 6.5)),
        _ => null
    };

    public static MatchReviewReport Analyze(
        MatchSummary match,
        MatchTimeline? timeline,
        string? subjectPuuid,
        IReadOnlyDictionary<int, string>? itemNames = null)
    {
        MatchParticipant? subject = ResolveSubject(match, subjectPuuid);
        string resolvedPuuid = subject?.Puuid ?? subjectPuuid ?? "";

        Dictionary<int, MatchParticipant> paired = timeline is { Participants.Count: > 0 }
            ? LineupPairing.PairSeatsWithPlayers(timeline.Participants, match.Participants)
            : [];

        int subjectPid = 0;
        if (subject is not null)
        {
            foreach (var (pid, p) in paired)
            {
                if (string.Equals(p.Puuid, subject.Puuid, StringComparison.OrdinalIgnoreCase) &&
                    p.ChampionId == subject.ChampionId)
                {
                    subjectPid = pid;
                    break;
                }
            }
        }

        var laneMatchups = BuildLaneMatchups(match, timeline, paired);
        var itemTimeline = BuildItemTimeline(match, timeline, subject, subjectPid, paired, itemNames);
        SkillOrderAnalysis? skillOrder = timeline is not null && subjectPid > 0 && subject is not null
            ? BuildSkillOrder(timeline, subjectPid, subject.ChampionId)
            : null;
        var visionBuckets = timeline is not null && subjectPid > 0
            ? BuildVisionBuckets(timeline, subjectPid, match.DurationMinutes)
            : [];
        var turnSwings = timeline is not null
            ? BuildTurnSwings(timeline, paired)
            : [];
        var benchmarks = subject is not null
            ? BuildRoleBenchmarks(match, subject)
            : [];

        return new MatchReviewReport(
            match.GameId,
            resolvedPuuid,
            laneMatchups,
            itemTimeline,
            skillOrder,
            visionBuckets,
            turnSwings,
            benchmarks);
    }

    private static MatchParticipant? ResolveSubject(MatchSummary match, string? subjectPuuid)
    {
        if (!string.IsNullOrWhiteSpace(subjectPuuid))
        {
            MatchParticipant? hit = match.Participants.FirstOrDefault(p =>
                string.Equals(p.Puuid, subjectPuuid, StringComparison.OrdinalIgnoreCase));
            if (hit is not null) return hit;
        }

        return match.Participants.FirstOrDefault(p =>
                   string.Equals(p.Side, "ally", StringComparison.OrdinalIgnoreCase) &&
                   p.ChampionId == match.ChampionId)
               ?? match.Participants.FirstOrDefault();
    }

    private static IReadOnlyList<LaneMatchupRow> BuildLaneMatchups(
        MatchSummary match,
        MatchTimeline? timeline,
        Dictionary<int, MatchParticipant> paired)
    {
        if (match.Participants.Count < 2) return [];

        MatchTimelineFrame? frame14 = null;
        if (timeline is { Frames.Count: > 0 })
        {
            frame14 = timeline.Frames.LastOrDefault(f => f.Minute <= 14) ?? timeline.Frames[^1];
        }

        var pidByParticipant = new Dictionary<MatchParticipant, int>();
        foreach (var (pid, p) in paired)
            pidByParticipant.TryAdd(p, pid);

        var rows = new List<LaneMatchupRow>(5);
        foreach (string role in RoleOrder)
        {
            MatchParticipant? blue = FindByTeamAndRole(match.Participants, DomainConstants.TeamBlue, role);
            MatchParticipant? red = FindByTeamAndRole(match.Participants, DomainConstants.TeamRed, role);
            if (blue is null || red is null) continue;

            int? gBlue = null, gRed = null, csDiff = null;
            if (frame14 is not null &&
                pidByParticipant.TryGetValue(blue, out int bPid) &&
                pidByParticipant.TryGetValue(red, out int rPid))
            {
                int bIdx = bPid - 1;
                int rIdx = rPid - 1;
                if (bIdx >= 0 && bIdx < frame14.Gold.Count && rIdx >= 0 && rIdx < frame14.Gold.Count)
                {
                    gBlue = frame14.Gold[bIdx];
                    gRed = frame14.Gold[rIdx];
                }
                if (frame14.Cs is not null && bIdx >= 0 && bIdx < frame14.Cs.Count && rIdx >= 0 && rIdx < frame14.Cs.Count)
                {
                    csDiff = frame14.Cs[bIdx] - frame14.Cs[rIdx];
                }
            }

            int? goldDiff = gBlue.HasValue && gRed.HasValue ? gBlue.Value - gRed.Value : null;
            string verdict = goldDiff switch
            {
                >= 1000 => "蓝方压制",
                >= 400 => "蓝方小优",
                <= -1000 => "红方压制",
                <= -400 => "红方小优",
                null => "无对线帧",
                _ => "均势"
            };

            rows.Add(new LaneMatchupRow(
                role,
                blue.Puuid, blue.DisplayRiotId, blue.ChampionId, blue.ChampionName,
                red.Puuid, red.DisplayRiotId, red.ChampionId, red.ChampionName,
                gBlue, gRed, goldDiff, csDiff,
                Math.Round(blue.DamageShare, 4),
                Math.Round(red.DamageShare, 4),
                $"{blue.Kills}/{blue.Deaths}/{blue.Assists}",
                $"{red.Kills}/{red.Deaths}/{red.Assists}",
                verdict));
        }

        return rows;
    }

    private static MatchParticipant? FindByTeamAndRole(
        IReadOnlyList<MatchParticipant> participants,
        int targetTeam,
        string role)
    {
        return participants.FirstOrDefault(p =>
            LineupPairing.SameTeamAsSeat(p, targetTeam) &&
            string.Equals(FormatUtils.NormalizePosition(p.Position), role, StringComparison.Ordinal));
    }

    private static IReadOnlyList<ItemCompletionEntry> BuildItemTimeline(
        MatchSummary match,
        MatchTimeline? timeline,
        MatchParticipant? subject,
        int subjectPid,
        Dictionary<int, MatchParticipant> paired,
        IReadOnlyDictionary<int, string>? itemNames)
    {
        if (subject is null) return [];

        string ResolveName(int itemId) =>
            itemNames is not null && itemNames.TryGetValue(itemId, out string? n) && !string.IsNullOrWhiteSpace(n)
                ? n
                : $"装备 {itemId}";

        if (timeline is not null && subjectPid > 0)
        {
            var byPlayer = new Dictionary<int, List<(int ItemId, double Minute)>>();
            var seenByPlayer = new Dictionary<int, HashSet<int>>();

            foreach (MatchTimelineEvent ev in timeline.Events)
            {
                if (ev.Type != "ITEM_PURCHASED" || ev.ItemId is not { } itemId || ev.KillerId <= 0)
                    continue;
                if (!IsBoots(itemId) && !IsLegendary(itemId))
                    continue;

                if (!seenByPlayer.TryGetValue(ev.KillerId, out HashSet<int>? seen))
                    seenByPlayer[ev.KillerId] = seen = [];
                if (!seen.Add(itemId)) continue;

                if (!byPlayer.TryGetValue(ev.KillerId, out List<(int ItemId, double Minute)>? list))
                    byPlayer[ev.KillerId] = list = [];
                list.Add((itemId, Math.Round(ev.Seconds / 60.0, 2)));
            }

            if (byPlayer.TryGetValue(subjectPid, out var mine) && mine.Count > 0)
            {
                int subjectTeam = LineupPairing.SameTeamAsSeat(subject, DomainConstants.TeamBlue)
                    ? DomainConstants.TeamBlue
                    : DomainConstants.TeamRed;
                string subjectRole = FormatUtils.NormalizePosition(subject.Position);

                int oppPid = 0;
                if (!string.IsNullOrEmpty(subjectRole))
                {
                    foreach (var (pid, p) in paired)
                    {
                        if (!LineupPairing.SameTeamAsSeat(p, subjectTeam) &&
                            string.Equals(FormatUtils.NormalizePosition(p.Position), subjectRole, StringComparison.Ordinal))
                        {
                            oppPid = pid;
                            break;
                        }
                    }
                }

                double? oppFirstLegendary = null;
                if (oppPid > 0 && byPlayer.TryGetValue(oppPid, out var oppItems))
                {
                    foreach (var (id, min) in oppItems)
                    {
                        if (IsLegendary(id)) { oppFirstLegendary = min; break; }
                    }
                }

                var allFirstLegendaries = new List<double>();
                foreach (var (_, list) in byPlayer)
                {
                    foreach (var (id, min) in list)
                    {
                        if (IsLegendary(id)) { allFirstLegendaries.Add(min); break; }
                    }
                }
                double? medianFirstLegendary = allFirstLegendaries.Count >= 2 ? Median(allFirstLegendaries) : null;

                var entries = new List<ItemCompletionEntry>(mine.Count);
                bool firstLegendarySeen = false;
                foreach (var (itemId, min) in mine.OrderBy(x => x.Minute))
                {
                    bool boots = IsBoots(itemId);
                    bool legendary = IsLegendary(itemId);
                    double? oppMin = null;
                    double? medMin = null;
                    double? delta = null;
                    bool late = false;

                    if (legendary && !firstLegendarySeen)
                    {
                        firstLegendarySeen = true;
                        oppMin = oppFirstLegendary;
                        medMin = medianFirstLegendary;
                        double? reference = oppMin ?? medMin;
                        if (reference.HasValue)
                        {
                            delta = Math.Round(min - reference.Value, 2);
                            late = delta.Value >= LateSpikeThresholdMinutes;
                        }
                    }

                    entries.Add(new ItemCompletionEntry(
                        itemId, ResolveName(itemId), min, boots, legendary, oppMin, medMin, delta, late));
                }

                return entries;
            }
        }

        // Honest fallback when timeline lacks ITEM_PURCHASED events: show final completed items at match duration.
        if (subject.Items is { Count: > 0 })
        {
            double endMin = Math.Round(Math.Max(0.0, match.DurationMinutes), 2);
            var fallback = new List<ItemCompletionEntry>();
            var seen = new HashSet<int>();
            foreach (ItemSummary it in subject.Items)
            {
                if ((!IsBoots(it.Id) && !IsLegendary(it.Id)) || !seen.Add(it.Id)) continue;
                string name = !string.IsNullOrWhiteSpace(it.Name) ? it.Name : ResolveName(it.Id);
                fallback.Add(new ItemCompletionEntry(it.Id, name, endMin, IsBoots(it.Id), IsLegendary(it.Id)));
            }
            return fallback;
        }

        return [];
    }

    private static SkillOrderAnalysis? BuildSkillOrder(MatchTimeline timeline, int subjectPid, int championId)
    {
        var slots = new List<int>(18);
        foreach (MatchTimelineEvent ev in timeline.Events.OrderBy(e => e.Seconds))
        {
            if (ev.Type != "SKILL_LEVEL_UP" || ev.KillerId != subjectPid || ev.SkillSlot is not { } slot)
                continue;
            if (slot is < 1 or > 4) continue;
            if (!string.IsNullOrEmpty(ev.LevelUpType) &&
                !string.Equals(ev.LevelUpType, "NORMAL", StringComparison.OrdinalIgnoreCase))
                continue;
            slots.Add(slot);
        }

        if (slots.Count == 0) return null;

        int[] counts = new int[4];
        double[] maxedAt = [double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity];
        for (int i = 0; i < slots.Count; i++)
        {
            int s = slots[i];
            if (s is >= 1 and <= 3)
            {
                counts[s]++;
                if (counts[s] == 5 && double.IsInfinity(maxedAt[s]))
                    maxedAt[s] = i + 1;
            }
        }

        int[] order = [1, 2, 3];
        Array.Sort(order, (a, b) =>
        {
            int cmpMax = maxedAt[a].CompareTo(maxedAt[b]);
            if (cmpMax != 0) return cmpMax;
            int cmpCnt = counts[b].CompareTo(counts[a]);
            if (cmpCnt != 0) return cmpCnt;
            return a.CompareTo(b);
        });

        bool provisional = double.IsInfinity(maxedAt[1]) && double.IsInfinity(maxedAt[2]) && double.IsInfinity(maxedAt[3]);
        string[] maxPriority = [SlotKeys[order[0]], SlotKeys[order[1]], SlotKeys[order[2]]];
        string[] levelOrder = slots.Select(s => SlotKeys[s]).ToArray();

        var ultLevels = new List<int>(4);
        for (int i = 0; i < slots.Count; i++)
        {
            if (slots[i] == 4)
                ultLevels.Add(i + 1);
        }

        bool isSingleRank = SingleRankUltChampions.Contains(championId) || (ultLevels.Count > 0 && ultLevels[0] < UltExpectedLevels[0]);
        var missedUltLevels = new List<int>();
        bool hasLateUlt = false;
        string ultSummary;

        if (isSingleRank)
        {
            ultSummary = "变身/特殊大招，跳过等级检查";
        }
        else
        {
            var reached = UltExpectedLevels.Where(lv => lv <= slots.Count).ToList();
            if (reached.Count == 0)
            {
                ultSummary = "未到 6 级";
            }
            else
            {
                var notes = new List<string>();
                for (int k = 0; k < reached.Count; k++)
                {
                    int expected = reached[k];
                    if (k >= ultLevels.Count)
                    {
                        missedUltLevels.Add(expected);
                        notes.Add($"{expected}级未学");
                    }
                    else if (ultLevels[k] > expected)
                    {
                        hasLateUlt = true;
                        missedUltLevels.Add(expected);
                        notes.Add($"{expected}级晚点({ultLevels[k]}级)");
                    }
                }
                ultSummary = notes.Count > 0
                    ? $"大招 {string.Join("、", notes)}"
                    : $"大招按时({string.Join("/", reached)}级)";
            }
        }

        string label = $"主{maxPriority[0]}副{maxPriority[1]}{(provisional ? "（未满级）" : "")} · {ultSummary}";
        return new SkillOrderAnalysis(levelOrder, maxPriority, label, missedUltLevels, hasLateUlt, isSingleRank);
    }

    private static IReadOnlyList<VisionBucket> BuildVisionBuckets(
        MatchTimeline timeline,
        int subjectPid,
        double durationMinutes)
    {
        int maxMinute = Math.Max(
            (int)Math.Ceiling(Math.Max(0.0, durationMinutes)),
            timeline.Frames.Count > 0 ? timeline.Frames[^1].Minute : 0);
        int bucketCount = Math.Max(1, (int)Math.Ceiling(Math.Max(1, maxMinute) / (double)VisionBucketMinutes));

        int[] placed = new int[bucketCount];
        int[] killed = new int[bucketCount];
        int[] controlBought = new int[bucketCount];
        int[] controlPlacedFallback = new int[bucketCount];
        bool anyControlPurchase = false;

        foreach (MatchTimelineEvent ev in timeline.Events)
        {
            if (ev.Seconds < 0) continue;
            int idx = Math.Clamp(ev.Seconds / (VisionBucketMinutes * 60), 0, bucketCount - 1);

            if (ev.Type == "WARD_PLACED")
            {
                int actor = ev.CreatorId ?? ev.KillerId;
                if (actor != subjectPid) continue;
                if (string.Equals(ev.WardType, "UNDEFINED", StringComparison.OrdinalIgnoreCase)) continue;
                placed[idx]++;
                if (string.Equals(ev.WardType, "CONTROL_WARD", StringComparison.OrdinalIgnoreCase))
                    controlPlacedFallback[idx]++;
            }
            else if (ev.Type == "WARD_KILL")
            {
                if (ev.KillerId == subjectPid)
                    killed[idx]++;
            }
            else if (ev.Type == "ITEM_PURCHASED" && ev.ItemId == ControlWardItemId)
            {
                anyControlPurchase = true;
                if (ev.KillerId == subjectPid)
                    controlBought[idx]++;
            }
        }

        var buckets = new List<VisionBucket>(bucketCount);
        for (int i = 0; i < bucketCount; i++)
        {
            buckets.Add(new VisionBucket(
                i * VisionBucketMinutes,
                (i + 1) * VisionBucketMinutes,
                placed[i],
                killed[i],
                anyControlPurchase ? controlBought[i] : controlPlacedFallback[i]));
        }

        return buckets;
    }

    private static IReadOnlyList<TurnSwingWindow> BuildTurnSwings(
        MatchTimeline timeline,
        Dictionary<int, MatchParticipant> paired)
    {
        if (timeline.Frames.Count <= TurnWindowMinutes) return [];

        var teamByPid = new Dictionary<int, int>();
        foreach (MatchTimelineParticipant p in timeline.Participants)
        {
            if (p.ParticipantId > 0 && p.Team > 0)
                teamByPid[p.ParticipantId] = p.Team;
        }
        foreach (var (pid, mp) in paired)
        {
            if (mp.Team is DomainConstants.TeamBlue or DomainConstants.TeamRed)
                teamByPid[pid] = mp.Team.Value;
        }

        int TeamOf(int pid, int fallback = 0)
        {
            if (pid > 0 && teamByPid.TryGetValue(pid, out int t)) return t;
            if (fallback is DomainConstants.TeamBlue or DomainConstants.TeamRed) return fallback;
            return pid switch
            {
                >= 1 and <= 5 => DomainConstants.TeamBlue,
                >= 6 and <= 10 => DomainConstants.TeamRed,
                _ => 0
            };
        }

        var frames = timeline.Frames.OrderBy(f => f.Minute).ToList();
        int[] diffs = new int[frames.Count];
        for (int i = 0; i < frames.Count; i++)
        {
            MatchTimelineFrame f = frames[i];
            if (f.Gold.Count >= 10 && teamByPid.Count > 0)
            {
                int sum = 0;
                for (int s = 0; s < f.Gold.Count; s++)
                {
                    int t = teamByPid.GetValueOrDefault(s + 1, 0);
                    if (t == DomainConstants.TeamBlue) sum += f.Gold[s];
                    else if (t == DomainConstants.TeamRed) sum -= f.Gold[s];
                }
                diffs[i] = sum;
            }
            else
            {
                diffs[i] = f.BlueGold - f.RedGold;
            }
        }

        var candidates = new List<(int StartIdx, int Delta)>();
        for (int i = 0; i + TurnWindowMinutes < frames.Count; i++)
        {
            int delta = diffs[i + TurnWindowMinutes] - diffs[i];
            if (Math.Abs(delta) >= TurnMinSwingGold)
                candidates.Add((i, delta));
        }

        candidates.Sort((a, b) =>
        {
            int cmp = Math.Abs(b.Delta).CompareTo(Math.Abs(a.Delta));
            return cmp != 0 ? cmp : a.StartIdx.CompareTo(b.StartIdx);
        });

        var picked = new List<(int StartIdx, int Delta)>();
        foreach (var cand in candidates)
        {
            if (picked.Count >= TurnMaxWindows) break;
            if (picked.Any(p => cand.StartIdx < p.StartIdx + TurnWindowMinutes && p.StartIdx < cand.StartIdx + TurnWindowMinutes))
                continue;
            picked.Add(cand);
        }

        picked.Sort((a, b) => a.StartIdx.CompareTo(b.StartIdx));

        var windows = new List<TurnSwingWindow>(picked.Count);
        foreach (var (startIdx, delta) in picked)
        {
            int startMin = frames[startIdx].Minute;
            int endMin = frames[startIdx + TurnWindowMinutes].Minute;
            int fromSec = startMin * 60;
            int toSec = endMin * 60;

            int blueKills = 0, redKills = 0;
            var objectives = new List<string>();
            foreach (MatchTimelineEvent ev in timeline.Events)
            {
                if (ev.Seconds < fromSec || ev.Seconds > toSec) continue;
                if (ev.Type == "CHAMPION_KILL")
                {
                    int vt = TeamOf(ev.VictimId);
                    if (vt == DomainConstants.TeamRed) blueKills++;
                    else if (vt == DomainConstants.TeamBlue) redKills++;
                }
                else if (ev.Type == "ELITE_MONSTER_KILL")
                {
                    int kt = TeamOf(ev.KillerId, ev.Team);
                    objectives.Add($"{FormatUtils.TeamLabel(kt)}拿下{TimelineEngine.MonsterLabel(ev.MonsterType, ev.MonsterSubType)}");
                }
                else if (ev.Type == "BUILDING_KILL")
                {
                    int actor = TeamOf(ev.KillerId, ev.Team);
                    string structName = ev.BuildingType == "INHIBITOR_BUILDING"
                        ? $"{TimelineEngine.LaneLabel(ev.LaneType)}水晶"
                        : $"{TimelineEngine.LaneLabel(ev.LaneType)}{TimelineEngine.TowerLabel(ev.TowerType)}";
                    objectives.Add($"{FormatUtils.TeamLabel(actor)}推掉{structName}");
                }
            }

            string leaderSide = delta > 0 ? "蓝方" : "红方";
            string objPart = objectives.Count > 0 ? $"；{string.Join("；", objectives)}" : "";
            string summary = $"{startMin}:00-{endMin}:00 {leaderSide} +{Math.Abs(delta)} 经济｜击杀 {blueKills}:{redKills}{objPart}";
            windows.Add(new TurnSwingWindow(startMin, endMin, delta, blueKills, redKills, objectives, summary));
        }

        return windows;
    }

    private static IReadOnlyList<RoleBenchmarkComparison> BuildRoleBenchmarks(MatchSummary match, MatchParticipant subject)
    {
        string role = FormatUtils.NormalizePosition(subject.Position);
        if (GetRoleRanges(role) is not { } r) return [];

        double dur = Math.Max(1.0, match.DurationMinutes);
        double csPerMin = Math.Round(subject.Cs / dur, 2);
        double dmgSharePct = Math.Round(subject.DamageShare * 100.0, 1);
        double visPerMin = Math.Round(subject.VisionScore / dur, 2);
        double deaths = subject.Deaths;

        var list = new List<RoleBenchmarkComparison>(5)
        {
            Compare(role, "csm", "分均补刀", csPerMin, r.CsPerMin, "刀/分"),
            Compare(role, "damageShare", "伤害占比", dmgSharePct, r.DamageSharePct, "%"),
            Compare(role, "visionPerMin", "分均视野", visPerMin, r.VisionPerMin, "分/分"),
            Compare(role, "deaths", "阵亡数", deaths, r.DeathsPerGame, "次")
        };

        if (subject.KillParticipation.HasValue)
        {
            double kpPct = Math.Round(subject.KillParticipation.Value * 100.0, 1);
            list.Insert(2, Compare(role, "kp", "参团率", kpPct, r.KillParticipationPct, "%"));
        }

        return list;
    }

    private static RoleBenchmarkComparison Compare(
        string role,
        string key,
        string label,
        double actual,
        (double Low, double High) range,
        string unit)
    {
        string status = actual > range.High ? "above" : actual < range.Low ? "below" : "normal";
        return new RoleBenchmarkComparison(role, key, label, actual, range.Low, range.High, status, unit);
    }

    private static double Median(List<double> values)
    {
        values.Sort();
        int n = values.Count;
        return (n & 1) == 1
            ? values[n / 2]
            : (values[n / 2 - 1] + values[n / 2]) / 2.0;
    }
}

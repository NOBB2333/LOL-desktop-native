using System.Globalization;
using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Analytics;

/// <summary>
/// Computes ranked/match climb trajectories, 7×8 time-of-day win-rate heatmaps,
/// tilt hints, and lobby-average rank baselines (requiring &gt;= 5 ranked players,
/// matching rank-analysis <c>hidden_mmr/lobby.rs</c>).
/// </summary>
public static class ClimbTrajectoryEngine
{
    public const int MinLobbyRankedPlayers = 5;
    public const int TiltLossStreakThreshold = 3;

    private static readonly string[] DayLabels = ["周一", "周二", "周三", "周四", "周五", "周六", "周日"];
    private static readonly string[] HourBucketLabels =
    [
        "00-03", "03-06", "06-09", "09-12",
        "12-15", "15-18", "18-21", "21-24"
    ];

    /// <summary>
    /// Computes average rank score across participants with known scores; returns null when fewer than 5 ranked players exist.
    /// </summary>
    public static double? ComputeLobbyAverageRankScore(
        MatchSummary match,
        IReadOnlyDictionary<string, int> playerRankScores)
    {
        ArgumentNullException.ThrowIfNull(match);
        ArgumentNullException.ThrowIfNull(playerRankScores);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long sum = 0;
        int count = 0;

        foreach (MatchParticipant p in match.Participants)
        {
            if (p.IsBot || string.IsNullOrWhiteSpace(p.Puuid)) continue;
            if (!seen.Add(p.Puuid)) continue;
            if (playerRankScores.TryGetValue(p.Puuid, out int score) && score >= 0)
            {
                sum += score;
                count++;
            }
        }

        if (count < MinLobbyRankedPlayers) return null;
        return Math.Round(sum / (double)count, 1);
    }

    public static ClimbTrajectoryReport Compute(
        IReadOnlyList<MatchSummary> matches,
        HiddenMmrEstimate? mmr = null,
        int? currentRankScore = null,
        IReadOnlyList<LpSnapshotEntry>? lpSnapshots = null,
        double? lobbyBaselineMmr = null,
        TimeSpan? localOffset = null)
    {
        ArgumentNullException.ThrowIfNull(matches);

        var completed = new List<(MatchSummary Match, DateTimeOffset? LocalTime, long TimestampMs)>(matches.Count);
        foreach (MatchSummary m in matches)
        {
            if (m.IsUnfinished || m.DurationMinutes <= 0 || m.Result is "未完成" or "待定")
                continue;
            DateTimeOffset? local = ParseLocalTime(m.PlayedAt, localOffset);
            long ts = local?.ToUnixTimeMilliseconds() ?? 0;
            completed.Add((m, local, ts));
        }

        completed.Sort((a, b) =>
        {
            int cmp = a.TimestampMs.CompareTo(b.TimestampMs);
            return cmp != 0 ? cmp : a.Match.GameId.CompareTo(b.Match.GameId);
        });

        int n = completed.Count;
        double[] scores = new double[n];
        int?[] deltas = new int?[n];
        double anchorScore = currentRankScore ?? mmr?.EstimatedMmr ?? lobbyBaselineMmr ?? 0.0;

        if (lpSnapshots is { Count: >= 2 } && n > 0)
        {
            var orderedSnaps = lpSnapshots.OrderBy(s => s.ObservedAt).ToList();
            for (int i = 0; i < n; i++)
            {
                long ts = completed[i].TimestampMs;
                int snapIdx = -1;
                for (int j = orderedSnaps.Count - 1; j >= 0; j--)
                {
                    if (orderedSnaps[j].ObservedAt <= ts || (ts == 0 && j == orderedSnaps.Count - 1))
                    {
                        snapIdx = j;
                        break;
                    }
                }
                if (snapIdx >= 0)
                {
                    scores[i] = orderedSnaps[snapIdx].RankScore;
                    if (snapIdx > 0)
                        deltas[i] = orderedSnaps[snapIdx].RankScore - orderedSnaps[snapIdx - 1].RankScore;
                }
                else
                {
                    scores[i] = orderedSnaps[0].RankScore;
                }
            }
        }
        else if (n > 0)
        {
            double running = anchorScore;
            int deltaCursor = 0;
            IReadOnlyList<int> recentDeltas = mmr?.RecentLpDeltas ?? [];
            for (int i = n - 1; i >= 0; i--)
            {
                scores[i] = Math.Round(running, 1);
                if (deltaCursor < recentDeltas.Count && completed[i].Match.QueueId is 420 or 440)
                {
                    int d = recentDeltas[deltaCursor++];
                    deltas[i] = d;
                    running -= d;
                }
            }
        }

        int? pointMmr = mmr?.EstimatedMmr ?? (lobbyBaselineMmr.HasValue ? (int)Math.Round(lobbyBaselineMmr.Value) : null);
        var points = new List<ClimbTrendPoint>(n);
        int[,] cellGames = new int[7, 8];
        int[,] cellWins = new int[7, 8];

        for (int i = 0; i < n; i++)
        {
            var (m, local, ts) = completed[i];
            bool win = string.Equals(m.Result, "胜利", StringComparison.Ordinal);
            string label = local.HasValue
                ? local.Value.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
                : $"#{m.GameId}";

            points.Add(new ClimbTrendPoint(ts, label, scores[i], pointMmr, deltas[i], win, m.QueueName));

            if (local.HasValue)
            {
                int dow = ((int)local.Value.DayOfWeek + 6) % 7; // 0=Mon..6=Sun
                int bucket = Math.Clamp(local.Value.Hour / 3, 0, 7);
                cellGames[dow, bucket]++;
                if (win) cellWins[dow, bucket]++;
            }
        }

        var heatmap = new List<HeatmapCell>(56);
        for (int dow = 0; dow < 7; dow++)
        {
            for (int bucket = 0; bucket < 8; bucket++)
            {
                int g = cellGames[dow, bucket];
                int w = cellWins[dow, bucket];
                double wr = g > 0 ? Math.Round(w / (double)g, 4) : 0.0;
                heatmap.Add(new HeatmapCell(dow, bucket, g, w, wr));
            }
        }

        var activeCells = heatmap.Where(c => c.Games >= 2).ToList();
        if (activeCells.Count == 0)
            activeCells = heatmap.Where(c => c.Games >= 1).ToList();

        string bestLabel = "暂无数据";
        string worstLabel = "暂无数据";
        if (activeCells.Count > 0)
        {
            HeatmapCell best = activeCells
                .OrderByDescending(c => c.WinRate)
                .ThenByDescending(c => c.Games)
                .ThenBy(c => c.DayOfWeek)
                .ThenBy(c => c.HourBucket)
                .First();
            HeatmapCell worst = activeCells
                .OrderBy(c => c.WinRate)
                .ThenByDescending(c => c.Games)
                .ThenBy(c => c.DayOfWeek)
                .ThenBy(c => c.HourBucket)
                .First();

            bestLabel = FormatWindowLabel(best);
            worstLabel = FormatWindowLabel(worst);
        }

        string? tiltHint = EvaluateTiltHint(completed);
        return new ClimbTrajectoryReport(points, heatmap, bestLabel, worstLabel, tiltHint, lobbyBaselineMmr);
    }

    private static string FormatWindowLabel(HeatmapCell cell) =>
        $"{DayLabels[cell.DayOfWeek]} {HourBucketLabels[cell.HourBucket]} ({Math.Round(cell.WinRate * 100):0}% · {cell.Games}局)";

    private static string? EvaluateTiltHint(List<(MatchSummary Match, DateTimeOffset? LocalTime, long TimestampMs)> completedAsc)
    {
        if (completedAsc.Count == 0) return null;

        int lossStreak = 0;
        for (int i = completedAsc.Count - 1; i >= 0; i--)
        {
            if (string.Equals(completedAsc[i].Match.Result, "失败", StringComparison.Ordinal))
                lossStreak++;
            else
                break;
        }

        if (lossStreak >= TiltLossStreakThreshold)
            return $"当前已 {lossStreak} 连败，建议短暂休息、复盘关键节点后再继续排位。";

        if (completedAsc.Count >= 5)
        {
            int winsInLast5 = 0;
            bool rapidQueue = true;
            for (int i = completedAsc.Count - 5; i < completedAsc.Count; i++)
            {
                if (string.Equals(completedAsc[i].Match.Result, "胜利", StringComparison.Ordinal))
                    winsInLast5++;
                if (i > completedAsc.Count - 5)
                {
                    var prev = completedAsc[i - 1];
                    var cur = completedAsc[i];
                    if (prev.LocalTime is null || cur.LocalTime is null)
                    {
                        rapidQueue = false;
                    }
                    else
                    {
                        double gapMinutes = (cur.LocalTime.Value - prev.LocalTime.Value).TotalMinutes;
                        if (gapMinutes > prev.Match.DurationMinutes + 25.0)
                            rapidQueue = false;
                    }
                }
            }

            if (rapidQueue && winsInLast5 <= 1)
                return "近期连战频率较高且胜率偏低，建议拉长对局间隔调整状态。";
            if (winsInLast5 <= 1)
                return "近 5 局至少 4 负，建议先切换轻松模式或休息后再开排。";
        }

        return null;
    }

    private static DateTimeOffset? ParseLocalTime(string? raw, TimeSpan? overrideOffset)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim();
        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset dto))
        {
            if (overrideOffset.HasValue)
                return dto.ToOffset(overrideOffset.Value);
            return trimmed.EndsWith('Z') || trimmed.EndsWith('z') ? dto.ToLocalTime() : dto;
        }

        DateTimeOffset? parsed = FormatUtils.ParseTimestamp(trimmed);
        if (parsed is null) return null;
        return overrideOffset.HasValue ? parsed.Value.ToOffset(overrideOffset.Value) : parsed.Value.ToLocalTime();
    }
}

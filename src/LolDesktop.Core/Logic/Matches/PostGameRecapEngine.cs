using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Matches;

/// <summary>
/// Strictly self-only post-game recap builder inspired by rank-analysis
/// <c>PostGameReport.vue</c> / <c>ShareCard.vue</c>.
/// Never includes teammate or opponent names anywhere in the emitted model.
/// </summary>
public static class PostGameRecapEngine
{
    public static PostGameRecapModel BuildRecap(
        MatchSummary match,
        string subjectPuuid,
        int? lpDelta = null,
        string? rankText = null,
        HiddenMmrEstimate? mmr = null,
        MatchTimeline? timeline = null)
    {
        MatchParticipant? me = match.Participants.FirstOrDefault(p =>
                                   !string.IsNullOrWhiteSpace(subjectPuuid) &&
                                   string.Equals(p.Puuid, subjectPuuid, StringComparison.OrdinalIgnoreCase))
                               ?? match.Participants.FirstOrDefault(p =>
                                   string.Equals(p.Side, "ally", StringComparison.OrdinalIgnoreCase) &&
                                   p.ChampionId == match.ChampionId)
                               ?? match.Participants.FirstOrDefault();

        int champId = me?.ChampionId ?? match.ChampionId;
        string champName = me?.ChampionName ?? match.ChampionName;
        string pos = FormatUtils.NormalizePosition(me?.Position ?? match.Position);
        bool win = me?.Win ?? string.Equals(match.Result, "胜利", StringComparison.Ordinal);
        int kills = me?.Kills ?? match.Kills;
        int deaths = me?.Deaths ?? match.Deaths;
        int assists = me?.Assists ?? match.Assists;
        int gold = me?.GoldEarned ?? match.GoldEarned;
        int cs = me?.Cs ?? match.Cs;
        int vision = me?.VisionScore ?? 0;
        double dmgShare = me?.DamageShare ?? match.DamageShare;
        double? kp = me?.KillParticipation ?? match.KillParticipation;
        double durMin = Math.Max(1.0, match.DurationMinutes);
        int durSec = timeline is { DurationSeconds: > 0 } ? timeline.DurationSeconds : (int)Math.Round(durMin * 60.0);
        double csPerMin = cs / durMin;
        double goldPerMin = gold / durMin;
        double visPerMin = vision / durMin;
        double kda = (kills + assists) / (double)Math.Max(1, deaths);

        var r = MatchReviewAnalyzer.GetRoleRanges(pos) ?? new MatchReviewAnalyzer.RoleRangeSet(
            (18.0, 30.0), (18.0, 24.0), (45.0, 75.0), (14.0, 26.0), (5.5, 8.5), (0.6, 1.6), (2.0, 6.0));

        var bars = new List<DivergingMetricBar>(7)
        {
            BuildBar("kda", "KDA", kda, 2.0, 4.5, $"{kda:F2}", "均值 3.2"),
            BuildBar("damageShare", "伤害占比", dmgShare * 100.0, r.DamageSharePct.Low, r.DamageSharePct.High,
                $"{dmgShare * 100.0:0}%", $"{r.DamageSharePct.Low:0}-{r.DamageSharePct.High:0}%"),
            kp.HasValue
                ? BuildBar("kp", "参团率", kp.Value * 100.0, r.KillParticipationPct.Low, r.KillParticipationPct.High,
                    $"{kp.Value * 100.0:0}%", $"{r.KillParticipationPct.Low:0}-{r.KillParticipationPct.High:0}%")
                : new DivergingMetricBar("kp", "参团率", 0.0, "—", $"{r.KillParticipationPct.Low:0}-{r.KillParticipationPct.High:0}%", "neutral"),
            BuildBar("csPerMin", "分均补刀", csPerMin, r.CsPerMin.Low, r.CsPerMin.High,
                $"{csPerMin:F1}", $"{r.CsPerMin.Low:F1}-{r.CsPerMin.High:F1}"),
            BuildBar("goldPerMin", "分均经济", goldPerMin, 330.0, 470.0,
                $"{goldPerMin:0}", "330-470"),
            BuildBar("vision", "分均视野", visPerMin, r.VisionPerMin.Low, r.VisionPerMin.High,
                $"{visPerMin:F2}", $"{r.VisionPerMin.Low:F1}-{r.VisionPerMin.High:F1}"),
            BuildInvertedBar("deaths", "阵亡控制", deaths, r.DeathsPerGame.Low, r.DeathsPerGame.High,
                $"{deaths} 次", $"{r.DeathsPerGame.Low:0}-{r.DeathsPerGame.High:0} 次")
        };

        double avgDelta = bars.Average(b => b.NormalizedDelta);
        double perfScore = Math.Clamp(Math.Round(55.0 + avgDelta * 35.0, 1), 10.0, 99.0);

        var headlines = BuildSelfOnlyHeadlines(win, pos, kills, deaths, assists, kda, dmgShare, kp, csPerMin, visPerMin, r, bars);
        string playerRiotId = me?.DisplayRiotId ?? "";

        return new PostGameRecapModel(
            match.GameId,
            match.QueueName,
            champId,
            champName,
            pos,
            win,
            durSec,
            kills,
            deaths,
            assists,
            Math.Round(kda, 2),
            Math.Round(dmgShare, 4),
            gold,
            cs,
            Math.Round(csPerMin, 2),
            vision,
            lpDelta,
            rankText,
            mmr?.EstimatedMmr,
            mmr?.OffsetFromRank,
            perfScore,
            bars,
            headlines,
            match.PlayedAt,
            playerRiotId);
    }

    private static DivergingMetricBar BuildBar(
        string key,
        string label,
        double value,
        double low,
        double high,
        string valueText,
        string benchText)
    {
        double mid = (low + high) / 2.0;
        double halfSpan = Math.Max(0.01, (high - low) / 2.0);
        double normalized = Math.Clamp((value - mid) / (halfSpan * 1.5), -1.0, 1.0);
        string tone = normalized >= 0.2 ? "positive" : normalized <= -0.2 ? "negative" : "neutral";
        return new DivergingMetricBar(key, label, Math.Round(normalized, 3), valueText, benchText, tone);
    }

    private static DivergingMetricBar BuildInvertedBar(
        string key,
        string label,
        double value,
        double low,
        double high,
        string valueText,
        string benchText)
    {
        double mid = (low + high) / 2.0;
        double halfSpan = Math.Max(0.01, (high - low) / 2.0);
        double normalized = Math.Clamp((mid - value) / (halfSpan * 1.5), -1.0, 1.0);
        string tone = normalized >= 0.2 ? "positive" : normalized <= -0.2 ? "negative" : "neutral";
        return new DivergingMetricBar(key, label, Math.Round(normalized, 3), valueText, benchText, tone);
    }

    private static IReadOnlyList<string> BuildSelfOnlyHeadlines(
        bool win,
        string pos,
        int kills,
        int deaths,
        int assists,
        double kda,
        double dmgShare,
        double? kp,
        double csPerMin,
        double visPerMin,
        MatchReviewAnalyzer.RoleRangeSet ranges,
        IReadOnlyList<DivergingMetricBar> bars)
    {
        var list = new List<string>(3);
        string posLabel = FormatUtils.PositionLabel(pos);

        if (dmgShare * 100.0 > ranges.DamageSharePct.High)
            list.Add($"本局伤害占比 {dmgShare * 100.0:0}%，高于{posLabel}常见水平");
        if (kp.HasValue && kp.Value * 100.0 >= ranges.KillParticipationPct.High)
            list.Add($"参团率 {kp.Value * 100.0:0}%，主动参与节奏非常积极");
        if (csPerMin >= ranges.CsPerMin.High && pos != "UTILITY")
            list.Add($"分均补刀 {csPerMin:F1}，对线与刷经济效率出色");
        if (visPerMin >= ranges.VisionPerMin.High)
            list.Add($"分均视野 {visPerMin:F2}，地图控图意识领先");
        if (deaths <= Math.Max(2, (int)Math.Floor(ranges.DeathsPerGame.Low)) && kda >= 3.5)
            list.Add($"全场仅阵亡 {deaths} 次（KDA {kda:F2}），存活率表现稳健");

        if (list.Count < 2)
        {
            DivergingMetricBar best = bars.OrderByDescending(b => b.NormalizedDelta).First();
            list.Add(win
                ? $"本局最亮眼项：{best.Label}（{best.ValueText}），稳步拿下胜利"
                : $"本局亮点项：{best.Label}（{best.ValueText}），保持个人节奏");
        }

        if (list.Count < 2)
        {
            list.Add($"个人战绩 {kills}/{deaths}/{assists}，仅基于本人数据评估");
        }

        return list.Take(3).ToList();
    }
}

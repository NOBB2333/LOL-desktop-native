using System.Globalization;
using System.Text;
using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Analytics;

/// <summary>
/// Builds constructive, strictly self-focused prompts and compact factual match briefs
/// (&lt;= 2800 chars) suitable for OpenAI / DeepSeek / Gemini / Ollama compatible endpoints.
/// </summary>
public static class AiCoachPromptBuilder
{
    public const int MaxBriefChars = 2800;

    public static string BuildSystemPrompt() =>
        """
        你是《英雄联盟》个人复盘教练。请严格遵守以下原则：
        1. 建设性、客观、零攻击性：禁止指责队友、嘲讽或使用“坑”“送”等情绪化措辞，只聚焦于玩家本人可控的决策与操作。
        2. 严格基于事实数据：所有击杀、补刀、装备、视野与经济波动均必须来自用户提供的战绩简报，不得虚构未给出的事件或数值。
        3. 时间点具体：引用对线 14 分钟节点、成装时间、转折窗口与团战时间戳（mm:ss）。
        4. 输出精炼中文 Markdown，包含三节：
           - ## 本局总评（2-3 句，肯定亮点并点明核心短板）
           - ## 关键节点复盘（2-4 条，引用具体时间与数据）
           - ## 下局可执行改进（严格 3 条，具体到动作与判断标准）
        """;

    public static string BuildCompactMatchBrief(
        MatchSummary match,
        MatchReviewReport? review = null,
        PostGameRecapModel? recap = null,
        MatchTimeline? timeline = null)
    {
        ArgumentNullException.ThrowIfNull(match);

        var sb = new StringBuilder(1400);
        string posLabel = FormatUtils.PositionLabel(match.Position);
        double durMin = Math.Max(0.1, match.DurationMinutes);
        double csm = match.Cs / durMin;
        string kpText = FormatUtils.PercentOrDash(match.KillParticipation);
        string dmgShareText = FormatUtils.PercentOrDash(match.DamageShare);

        sb.AppendLine(CultureInfo.InvariantCulture, $"# 对局简报 #{match.GameId}");
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"模式: {match.QueueName} | 英雄: {match.ChampionName} | 位置: {posLabel} | 结果: {match.Result} | 时长: {FormatUtils.DurationLabel(match.DurationMinutes)}");
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"战绩: {match.Kills}/{match.Deaths}/{match.Assists} (KDA {FormatUtils.KdaRatioText(match.Kills, match.Deaths, match.Assists)}) | 补刀: {match.Cs} ({csm:F1}/分) | 经济: {match.GoldEarned}");
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"输出: {match.DamageDealt} ({dmgShareText}) | 承伤: {match.DamageTaken} | 参团率: {kpText} | 推塔伤害: {match.TowerDamage}");

        if (recap is not null)
        {
            sb.AppendLine();
            sb.AppendLine("## 个人表现概览");
            if (recap.PerformanceScore.HasValue)
                sb.AppendLine(CultureInfo.InvariantCulture, $"评分: {recap.PerformanceScore.Value:F1}/100 | 视野分: {recap.VisionScore}");
            if (recap.LpDelta.HasValue || !string.IsNullOrWhiteSpace(recap.RankText))
            {
                string lpPart = recap.LpDelta.HasValue ? $"{(recap.LpDelta.Value >= 0 ? "+" : "")}{recap.LpDelta.Value} LP" : "—";
                sb.AppendLine($"段位变化: {recap.RankText ?? "—"} ({lpPart})");
            }
            if (recap.FactHeadlines.Count > 0)
                sb.AppendLine($"亮点: {string.Join("；", recap.FactHeadlines)}");
            var weakBars = recap.DivergingBars.Where(b => b.Tone == "negative").Take(3).ToList();
            if (weakBars.Count > 0)
                sb.AppendLine($"待提升项: {string.Join("；", weakBars.Select(b => $"{b.Label} {b.ValueText}（基准 {b.BenchmarkText}）"))}");
        }

        if (review is not null)
        {
            string subjectPuuid = review.SubjectPuuid;
            LaneMatchupRow? myLane = review.LaneMatchups.FirstOrDefault(r =>
                (!string.IsNullOrWhiteSpace(subjectPuuid) &&
                 (string.Equals(r.BluePuuid, subjectPuuid, StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(r.RedPuuid, subjectPuuid, StringComparison.OrdinalIgnoreCase))) ||
                string.Equals(r.Role, FormatUtils.NormalizePosition(match.Position), StringComparison.Ordinal));

            if (myLane is not null)
            {
                bool isBlue = !string.IsNullOrWhiteSpace(subjectPuuid)
                    ? string.Equals(myLane.BluePuuid, subjectPuuid, StringComparison.OrdinalIgnoreCase)
                    : myLane.BlueChampionId == match.ChampionId;
                int? selfDiff = isBlue ? myLane.GoldDiff14 : -myLane.GoldDiff14;
                int? selfCsDiff = isBlue ? myLane.CsDiff14 : -myLane.CsDiff14;
                string oppChamp = isBlue ? myLane.RedChampionName : myLane.BlueChampionName;
                sb.AppendLine();
                sb.AppendLine("## 14分钟对线（本人视角）");
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"对手英雄: {oppChamp} | 14m经济差: {(selfDiff.HasValue ? $"{(selfDiff >= 0 ? "+" : "")}{selfDiff}" : "—")} | 补刀差: {(selfCsDiff.HasValue ? $"{(selfCsDiff >= 0 ? "+" : "")}{selfCsDiff}" : "—")} | 局势: {myLane.Verdict}");
            }

            if (review.ItemTimeline.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## 成装节奏");
                foreach (ItemCompletionEntry item in review.ItemTimeline.Take(4))
                {
                    string delta = item.DeltaMinutes.HasValue
                        ? $" (相对基准 {(item.DeltaMinutes.Value >= 0 ? "+" : "")}{item.DeltaMinutes.Value:F1}m{(item.IsLateSpike ? " 偏慢" : "")})"
                        : "";
                    sb.AppendLine(CultureInfo.InvariantCulture, $"- {item.Minute:F1}m {item.ItemName}{delta}");
                }
            }

            if (review.SkillOrder is not null)
            {
                sb.AppendLine();
                sb.AppendLine($"## 技能加点: {review.SkillOrder.SummaryLabel}");
            }

            if (review.VisionBuckets.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## 视野分段");
                sb.AppendLine(string.Join(" | ", review.VisionBuckets.Take(5).Select(v =>
                    $"{v.StartMinute}-{v.EndMinute}m: 放{v.WardsPlaced}/排{v.WardsKilled}/真眼{v.ControlWardsBought}")));
            }

            if (review.TurnSwings.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## 经济转折窗口");
                foreach (TurnSwingWindow w in review.TurnSwings.Take(3))
                    sb.AppendLine($"- {w.Summary}");
            }

            if (review.RoleBenchmarks.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## 分路基准对比");
                sb.AppendLine(string.Join(" | ", review.RoleBenchmarks.Take(5).Select(b =>
                    $"{b.Label} {b.ActualValue:0.##}{b.Unit}({b.Status})")));
            }
        }
        else if (timeline is { Events.Count: > 0 })
        {
            var notable = timeline.Events
                .Where(e => e.Type == "ELITE_MONSTER_KILL")
                .OrderBy(e => e.Seconds)
                .Take(6)
                .ToList();
            if (notable.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## 关键资源节点");
                foreach (MatchTimelineEvent ev in notable)
                    sb.AppendLine($"- {FormatUtils.ClockOf(ev.Seconds)} {FormatUtils.TeamLabel(ev.Team)}拿下{ev.MonsterType}");
            }
        }

        string text = sb.ToString().TrimEnd();
        return TruncateCleanly(text, MaxBriefChars);
    }

    private static string TruncateCleanly(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;
        const string suffix = "\n…(已精简)";
        int budget = Math.Max(0, maxChars - suffix.Length);
        int cut = text.LastIndexOf('\n', budget);
        if (cut < budget / 2) cut = budget;
        return string.Concat(text.AsSpan(0, cut).TrimEnd(), suffix);
    }
}

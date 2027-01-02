using System.Globalization;
using System.Text;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Matches;

namespace LolDesktop.Core.Logic.Analytics;

public sealed record AiCoachStyleOption(string Id, string Label, string Description);

public sealed record DeskPersona(string Id, string Name, string RoleTag, string VoiceCue);

/// <summary>
/// Report-grade AI post-game prompt builder grounded in the 6-chapter neutral analysis blueprint
/// reviewed with Codex (gpt-6.2-sol), plus an authentic 3-person LPL post-game desk roundtable
/// that randomly drafts 3 commentary personas each time.
/// </summary>
public static class AiCoachPromptBuilder
{
    public const int MaxBriefChars = 2800;
    public const int MaxFullBriefChars = 4200;

    public const string DefaultStyle = "report";

    public static readonly IReadOnlyList<AiCoachStyleOption> Styles =
    [
        new("report", "赛后深度报告", "默认中性专业：六章结构化表格报告（综述/14m对位/经济转折/团战/团队评估/个人复盘与建议），胜败皆自然"),
        new("desk", "赛后解说席", "每次从 9 位热门解说/退役选手风格池随机抽 3 人，圆桌对话逐波解说每场关键团战"),
        new("gentle", "个人精简教练", "简明 3 段本人视角：聚焦可控操作、节奏与下局 3 条可执行动作")
    ];

    /// <summary>
    /// 9 iconic LPL caster &amp; ex-pro commentary style personas; 3 are randomly drafted per roundtable.
    /// Outputs are explicitly styled commentaries grounded strictly in match telemetry (not real quotes).
    /// </summary>
    public static readonly IReadOnlyList<DeskPersona> DeskRoster =
    [
        new("miller", "米勒", "激情控场", "擅长在高能团战里一锤定音、情绪递进但逻辑清晰，善于抓住决定胜负的那一秒。"),
        new("wawa", "娃娃", "气氛担当", "语言直白热血、擅长替普通观众问出最关心的疑问，用画面感带起圆桌节奏。"),
        new("guan", "管泽元", "节奏数据流", "语速快、视角锐利，盯紧经济曲线、阵容发力期、成装节点与小龙大龙博弈。"),
        new("remember", "记得", "细腻叙事", "善于共情双方处境与心理博弈，把一波团战的来龙去脉讲得有故事感。"),
        new("957", "957", "上单兵线视角", "老辣沉稳，专看边线兵线处理、传送落位时机、防抓意识与正面承伤价值。"),
        new("letme", "Letme", "团战蓝领视角", "注重团队容错、前排抗压、开团角度与“这波到底该不该接”的理性判断。"),
        new("zitai", "姿态", "中单锐评", "反应快、略带轻松调侃，擅长抓中路对线细节、技能交换与进场时机。"),
        new("tongxi", "瞳夕", "战术复盘流", "温和但极度专业，擅长梳理视野铺垫、资源交换逻辑与阵容团战配合。"),
        new("ning", "宁王", "打野直觉流", "直爽犀利，专看前 14 分钟打野节奏、河道掌控、控图效率与团战找机会能力。")
    ];

    public static string NormalizeStyle(string? style) =>
        (style ?? "").Trim().ToLowerInvariant() switch
        {
            "desk" or "lpl" or "comedy" => "desk",
            "gentle" => "gentle",
            _ => DefaultStyle // "report", legacy "pro", "blame", etc.
        };

    public static AiCoachStyleOption GetStyleOption(string? style)
    {
        string norm = NormalizeStyle(style);
        return Styles.FirstOrDefault(s => s.Id == norm) ?? Styles[0];
    }

    public static IReadOnlyList<DeskPersona> PickRandomDeskTrio(int? seed = null)
    {
        var rng = seed.HasValue ? new Random(seed.Value) : Random.Shared;
        var pool = DeskRoster.ToList();
        for (int i = pool.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (pool[i], pool[j]) = (pool[j], pool[i]);
        }
        return [pool[0], pool[1], pool[2]];
    }

    /// <summary>
    /// Parameterless overload preserves the constructive, strictly self-focused baseline prompt.
    /// </summary>
    public static string BuildSystemPrompt() => BuildSystemPrompt("gentle");

    public static string BuildSystemPrompt(string? style) => BuildSystemPrompt(style, null);

    public static string BuildSystemPrompt(string? style, IReadOnlyList<DeskPersona>? deskTrio) =>
        NormalizeStyle(style) switch
        {
            "report" =>
                """
                你是《英雄联盟》顶级数据分析师与战队赛训总监。请基于用户提供的匿名对局简报，输出一份**中性、专业、胜败皆适用**的 Markdown 深度分析报告。

                ## 分析与表述纪律
                1. **客观中性**：避免归责排名、情绪化评价、“背锅/定责”或无依据评分。胜局分析成功经验与可提升空间，败局分析有效表现与局势受限的原因。
                2. **严守事实**：所有数据、时间点与首死事件必须来自简报；缺失数据标 `—`，绝不虚构技能命中、操作细节、资源归属或玩家意图。
                3. **区分层级**：严格区分客观事实（如 14 分钟领先 620 金币）、综合评价（多项指标印证）、战术推断（标注“可能/有待结合回放确认”）与行动建议。
                4. **简洁有密度**：正文约 600–1000 字（表格另计），避免重复复述整张十人记分板，只提取有分析价值的结论。统一使用「阵营+位置+英雄名」称呼（如 `我方中单·九尾妖狐`）。

                ## 必须严格遵循以下 6 章 Markdown 报告模板
                ```markdown
                # 对局深度分析报告
                > 模式 · 对局时长 · 结果 · 本人位置与英雄

                ## 1. 对局综述
                - 对局类型与整体走势（如前期建立优势稳步滚雪球 / 均势拉锯靠中期团战分胜负 / 前期受限后寻找反击窗口）
                - 决定比赛走势的核心因素
                - 本人在团队中的实际作用

                ## 2. 对线与前期格局
                | 位置 | 我方 / 敌方英雄 | 14m 经济差 | 补刀差 | 对位评价 |
                |---|---|---:|---:|---|
                （1-2 句总结前期优势与压力集中处及其对中期格局的影响）

                ## 3. 比赛走势与关键胜负手
                ### 经济转折
                | 时间窗口 | 经济差变化 | 局势变化与影响 |
                |---|---:|---|

                ### 关键团战
                | 时间 | 地点 | 击杀比分 | 经济波动 | 首死事件 | 战术影响 |
                |---|---|---|---:|---|---|
                （说明优势如何建立/扩大/缩小/逆转，并提醒首死需结合回放站位与视野综合判断）

                ## 4. 团队表现评估
                | 维度 | 核心发现 |
                |---|---|
                | 输出分布 | ... |
                | 团战参与 | ... |
                | 承伤与分工 | ... |
                | 经济与资源转化 | ... |
                | 视野与推塔 | ... |

                ## 5. 个人专项复盘
                ### 综合表现
                | 评估维度 | 数据依据 | 表现评价 |
                |---|---|---|

                ### 成装节奏
                | 装备阶段 | 完成时间 | 较基准偏差 | 节奏评价 |
                |---|---|---:|---|

                ### 视野管理
                | 阶段 | 放眼 | 排眼 | 真眼 |
                |---|---:|---:|---:|
                （总结 1-2 条值得延续的表现 + 1-2 条有数据支撑的提升空间）

                ## 6. 下一局行动建议
                1. （按潜在收益排序，给出 2–3 条具备明确场景与动作的建议）
                ```
                """,

            "desk" => BuildDeskSystemPrompt(deskTrio is { Count: >= 3 } ? deskTrio : PickRandomDeskTrio()),

            _ =>
                """
                你是《英雄联盟》个人复盘教练。请严格遵守以下原则：
                1. 建设性、客观、零攻击性：禁止指责队友、嘲讽或使用“坑”“送”等情绪化措辞，只聚焦于玩家本人可控的决策与操作。
                2. 严格基于事实数据：所有击杀、补刀、装备、视野与经济波动均必须来自用户提供的战绩简报，不得虚构未给出的事件或数值。
                3. 时间点具体：引用对线 14 分钟节点、成装时间、转折窗口与团战时间戳（mm:ss）。
                4. 输出精炼中文 Markdown，包含三节：
                   - ## 本局总评（2-3 句，肯定亮点并点明核心短板）
                   - ## 关键节点复盘（2-4 条，引用具体时间与数据）
                   - ## 下局可执行改进（严格 3 条，具体到动作与判断标准）
                """
        };

    private static string BuildDeskSystemPrompt(IReadOnlyList<DeskPersona> trio)
    {
        DeskPersona p1 = trio[0];
        DeskPersona p2 = trio[1];
        DeskPersona p3 = trio[2];
        return $"""
            你现在负责撰写一段极具现场感的《英雄联盟》**赛后解说席三人圆桌复盘**（中文 Markdown）。

            ## 本场随机抽到的 3 位解说嘉宾（风格模拟，并非本人真实发言）
            1. **{p1.Name}（风格：{p1.RoleTag}，本场主持/主控）**：{p1.VoiceCue}
            2. **{p2.Name}（风格：{p2.RoleTag}）**：{p2.VoiceCue}
            3. **{p3.Name}（风格：{p3.RoleTag}）**：{p3.VoiceCue}

            ## 硬性纪律
            1. **像真正的赛后解说台聊天**：三人之间要接话、追问、补充、偶尔轻微不同意见或共鸣，口语自然流畅，不要写成三段互不相干的作文！**每位嘉宾每次发言必须单独成段（中间空一行）**，便于快速阅读。
            2. **逐波复盘每一场关键团战**：必须覆盖简报里的每一波关键团战（严格引用 `mm:ss`、地点、击杀交换、经济波动、首死是谁被谁击杀），像导播回放慢镜头一样讲清“这波为什么打起来、谁被先开、后续怎么滚雪球/止损”。
            3. **严格基于数据，零编造、零脏话**：所有数据必须与简报一致；称呼英雄统一用「阵营+位置+英雄名」（可用“本人/中单狐狸”等自然简称），保持专业、有趣、尊重选手与玩家。
            4. 开头用一行引用注明本场解说阵容：`> 本场为 AI 风格模拟，非嘉宾本人发言 · 阵容：{p1.Name} / {p2.Name} / {p3.Name}`。

            ## 强制输出结构
            - `# 赛后解说席 · 本场复盘` + 引用行注明阵容
            - `## 开场定调`（三人快速轮流点出这把比赛的核心看点与整体节奏）
            - `## 关键团战回放拆解`（为简报中的**每一波**关键团战单开小节 `### mm:ss 地点 · 蓝X:红Y`，用 `**{p1.Name}：**` / `**{p2.Name}：**` / `**{p3.Name}：**` 对话格式逐波拆解！）
            - `## 分路与本局亮点总结`（三人顺带点评 14m 对线格局、团队分工与本人的高光/细节）
            - `## 一句话收尾`（每人一句干脆利落的总结）
            """;
    }

    public static string BuildFullMatchBrief(
        MatchSummary match,
        MatchReviewReport? review = null,
        PostGameRecapModel? recap = null,
        MatchTimeline? timeline = null,
        string? subjectPuuid = null)
    {
        ArgumentNullException.ThrowIfNull(match);
        string focus = !string.IsNullOrWhiteSpace(subjectPuuid) ? subjectPuuid.Trim() : (review?.SubjectPuuid ?? "");

        var sb = new StringBuilder(2600);
        double durMin = Math.Max(0.1, match.DurationMinutes);
        string selfPosLabel = FormatUtils.PositionLabel(match.Position);

        sb.AppendLine(CultureInfo.InvariantCulture, $"# 对局全维简报 #{match.GameId}");
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"模式: {match.QueueName} | 时长: {FormatUtils.DurationLabel(match.DurationMinutes)} | 本人视角: {selfPosLabel}·{match.ChampionName} | 结果: {match.Result}");
        if (recap is not null && recap.PerformanceScore.HasValue)
            sb.AppendLine(CultureInfo.InvariantCulture, $"本人综合评分: {recap.PerformanceScore.Value:F1}/100 | 视野分: {recap.VisionScore}");

        var pidLabel = new Dictionary<int, string>();
        int myTeam = DomainConstants.TeamBlue;
        static int ResolveParticipantTeam(MatchParticipant p) => p.Team is DomainConstants.TeamBlue or DomainConstants.TeamRed
            ? p.Team.Value
            : string.Equals(p.Side, "enemy", StringComparison.OrdinalIgnoreCase)
                ? DomainConstants.TeamRed
                : DomainConstants.TeamBlue;

        MatchParticipant? selfPart = null;
        if (match.Participants.Count > 0)
        {
            selfPart = match.Participants.FirstOrDefault(p =>
                (!string.IsNullOrWhiteSpace(focus) && string.Equals(p.Puuid, focus, StringComparison.OrdinalIgnoreCase)) ||
                (p.ChampionId == match.ChampionId && p.Kills == match.Kills && p.Deaths == match.Deaths));
            if (selfPart is not null)
                myTeam = ResolveParticipantTeam(selfPart);

            sb.AppendLine();
            sb.AppendLine("## 十人完整数据（已按阵营+位置+英雄匿名）");
            foreach (int teamId in new[] { DomainConstants.TeamBlue, DomainConstants.TeamRed })
            {
                string sideLbl = teamId == myTeam ? "我方" : "敌方";
                string colorLbl = teamId == DomainConstants.TeamBlue ? "蓝方" : "红方";
                var teamParts = match.Participants
                    .Where(p => ResolveParticipantTeam(p) == teamId)
                    .OrderBy(p => RoleSortOrder(p.Position))
                    .ToList();
                if (teamParts.Count == 0) continue;

                int teamKills = teamParts.Sum(p => p.Kills);
                int teamDmg = Math.Max(1, teamParts.Sum(p => p.DamageDealt));
                int teamGold = teamParts.Sum(p => p.GoldEarned);
                sb.AppendLine(CultureInfo.InvariantCulture, $"### {sideLbl}（{colorLbl} · 总击杀 {teamKills} · 总经济 {teamGold / 1000.0:F1}k）");

                foreach (MatchParticipant p in teamParts)
                {
                    bool isSelf = selfPart is not null && ReferenceEquals(p, selfPart);
                    string posCn = FormatUtils.PositionLabel(p.Position);
                    string tag = isSelf ? "（本人）" : "";
                    string label = $"{sideLbl}{posCn}·{p.ChampionName}{tag}";
                    int dmgPct = (int)Math.Round(p.DamageDealt / (double)teamDmg * 100.0);
                    int kpPct = teamKills > 0 ? (int)Math.Round((p.Kills + p.Assists) / (double)teamKills * 100.0) : 0;
                    double csm = p.Cs / durMin;
                    sb.AppendLine(CultureInfo.InvariantCulture,
                        $"- {label}: {p.Kills}/{p.Deaths}/{p.Assists} (参团{kpPct}%) | 伤害{p.DamageDealt / 1000.0:F1}k({dmgPct}%) | 承伤{p.DamageTaken / 1000.0:F1}k | 经济{p.GoldEarned / 1000.0:F1}k | 补刀{p.Cs}({csm:F1}/m) | 视野{p.VisionScore} | 推塔{p.TowerDamage}");
                }
            }
        }

        if (timeline is { Participants.Count: > 0 })
        {
            foreach (MatchTimelineParticipant tp in timeline.Participants)
            {
                MatchParticipant? matched = match.Participants.FirstOrDefault(mp =>
                    mp.ChampionId == tp.ChampionId && ResolveParticipantTeam(mp) == tp.Team)
                    ?? match.Participants.FirstOrDefault(mp => mp.ChampionId == tp.ChampionId);
                string sideLbl = tp.Team == myTeam ? "我方" : "敌方";
                string champ = matched?.ChampionName ?? $"#{tp.ChampionId}";
                string posCn = matched is not null ? FormatUtils.PositionLabel(matched.Position) : "未知位";
                bool isSelf = selfPart is not null && matched is not null && ReferenceEquals(selfPart, matched);
                pidLabel[tp.ParticipantId] = $"{sideLbl}{posCn}·{champ}{(isSelf ? "(本人)" : "")}";
            }
        }

        if (review is { LaneMatchups.Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("## 五路 14 分钟对线差（蓝方视角）");
            foreach (LaneMatchupRow r in review.LaneMatchups.Take(5))
            {
                string gd = r.GoldDiff14.HasValue ? $"{(r.GoldDiff14 >= 0 ? "+" : "")}{r.GoldDiff14}" : "—";
                string cd = r.CsDiff14.HasValue ? $"{(r.CsDiff14 >= 0 ? "+" : "")}{r.CsDiff14}" : "—";
                sb.AppendLine($"- {FormatUtils.PositionLabel(r.Role)}: 蓝{r.BlueChampionName} vs 红{r.RedChampionName} | 14m经济差 {gd} | 补刀差 {cd} | {r.Verdict}");
            }
        }

        if (timeline is { Events.Count: > 0 })
        {
            var fights = TeamfightAnalyzer.DetectTeamfights(timeline);
            if (fights.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## 关键团战明细（含首死）");
                foreach (TeamfightSummary f in fights.OrderByDescending(x => x.BlueKills + x.RedKills + Math.Abs(x.BlueGoldDelta - x.RedGoldDelta) / 500).Take(5).OrderBy(x => x.StartSeconds))
                {
                    string firstKiller = "—", firstVictim = "—";
                    if (f.Kills.Count > 0)
                    {
                        MatchTimelineEvent fk = f.Kills[0];
                        firstKiller = pidLabel.TryGetValue(fk.KillerId, out string? kl) ? kl : $"P{fk.KillerId}";
                        firstVictim = pidLabel.TryGetValue(fk.VictimId, out string? vl) ? vl : $"P{fk.VictimId}";
                    }
                    int gSwing = f.BlueGoldDelta - f.RedGoldDelta;
                    string multi = f.MultiKills.Count > 0 ? $" | 多杀:{string.Join(",", f.MultiKills.Select(m => m.Label))}" : "";
                    sb.AppendLine(CultureInfo.InvariantCulture,
                        $"- {FormatUtils.ClockOf(f.StartSeconds)}-{FormatUtils.ClockOf(f.EndSeconds)} @{f.Location}: 蓝{f.BlueKills}换红{f.RedKills} | 经济波动 {(gSwing >= 0 ? "+" : "")}{gSwing} | 首死:{firstVictim}(被{firstKiller}击杀){multi}");
                }
            }
        }

        if (review is not null)
        {
            if (review.TurnSwings.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## 经济转折窗口");
                foreach (TurnSwingWindow w in review.TurnSwings.Take(3))
                    sb.AppendLine($"- {w.Summary}");
            }

            if (review.ItemTimeline.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## 本人成装节奏");
                foreach (ItemCompletionEntry item in review.ItemTimeline.Take(4))
                {
                    string delta = item.DeltaMinutes.HasValue
                        ? $" (相对基准 {(item.DeltaMinutes.Value >= 0 ? "+" : "")}{item.DeltaMinutes.Value:F1}m{(item.IsLateSpike ? " 偏慢" : "")})"
                        : "";
                    sb.AppendLine(CultureInfo.InvariantCulture, $"- {item.Minute:F1}m {item.ItemName}{delta}");
                }
            }

            if (review.VisionBuckets.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## 本人视野分段");
                sb.AppendLine(string.Join(" | ", review.VisionBuckets.Take(5).Select(v =>
                    $"{v.StartMinute}-{v.EndMinute}m:放{v.WardsPlaced}/排{v.WardsKilled}/真眼{v.ControlWardsBought}")));
            }
        }

        return TruncateCleanly(sb.ToString().TrimEnd(), MaxFullBriefChars);
    }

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

    private static int RoleSortOrder(string? position) => FormatUtils.NormalizePosition(position) switch
    {
        "TOP" => 0,
        "JUNGLE" => 1,
        "MIDDLE" => 2,
        "BOTTOM" => 3,
        "UTILITY" => 4,
        _ => 5
    };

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

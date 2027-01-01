using System.Text.RegularExpressions;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Encounters;
using LolDesktop.Core.Logic.Live;
using LolDesktop.Core.Logic.Tags;

namespace LolDesktop.Core.Logic.Shortcuts;

public sealed record ShortcutTargetOption(string Value, string Label);
public sealed record ShortcutFieldDoc(string Key, string Description);

public static partial class ShortcutEngine
{
    public const int MaxChatLineChars = 120;
    public const int MaxSendQueueDepth = 4;
    public const int SendQueueStalenessMs = 10_000;
    public const string ChatPlayerDivider = "----------";

    public static readonly IReadOnlyList<ShortcutTargetOption> Targets =
    [
        new("ally", "我方每位玩家"),
        new("enemy", "敌方每位玩家"),
        new("jungle", "双方打野"),
        new("premade", "已知组队汇总"),
        new("encounter", "发送遇到记录"),
        new("lobby", "本局所有玩家"),
        new("custom", "仅发送一次")
    ];

    public static readonly IReadOnlyList<ShortcutFieldDoc> Fields =
    [
        new("name", "召唤师名"),
        new("tag", "首条标签"),
        new("position", "当前分路"),
        new("main_position", "主玩位置（前 2）"),
        new("rank", "段位"),
        new("lp", "胜点"),
        new("score", "综合评分"),
        new("recent_wins", "近期胜场"),
        new("recent_losses", "近期负场"),
        new("recent_win_rate", "近期胜率"),
        new("recent_games", "近期对局明细"),
        new("streak", "连胜/连败状态"),
        new("kda", "场均 KDA"),
        new("current_champion", "当前英雄"),
        new("champion_games", "当前英雄场次"),
        new("champion_win_rate", "当前英雄胜率"),
        new("top_champions", "常用英雄"),
        new("premade", "开黑情况"),
        new("risk", "风险提示"),
        new("jungle_preference", "打野偏好"),
        new("team", "阵营（我方/敌方）"),
        new("horse", "上/中/下等马"),
        new("encounter", "遇到记录")
    ];

    private static readonly HashSet<string> ValidFieldSet =
        Fields.Select(f => f.Key).ToHashSet(StringComparer.Ordinal);

    private static readonly string[] PositionTieOrder = ["上路", "打野", "中路", "下路", "辅助"];

    public static ShortcutValidation Validate(string template, PlayerProfile? samplePlayer = null)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(template))
        {
            errors.Add("模板不能为空");
            return new ShortcutValidation(false, errors, "");
        }

        // Check balanced braces
        int depth = 0;
        foreach (char ch in template)
        {
            if (ch == '{') depth++;
            else if (ch == '}')
            {
                depth--;
                if (depth < 0) { errors.Add("占位符括号没有闭合"); break; }
            }
        }
        if (depth > 0 && !errors.Contains("占位符括号没有闭合"))
            errors.Add("占位符括号没有闭合");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in PlaceholderRegex().Matches(template))
        {
            string key = m.Groups[1].Value.Trim();
            if (!ValidFieldSet.Contains(key) && seen.Add(key))
            {
                errors.Add($"未知占位符：{key}");
                if (errors.Count >= 32) break;
            }
        }

        bool valid = errors.Count == 0;
        string preview = valid && samplePlayer is not null
            ? RenderForPlayer(template, samplePlayer, "我方", 5, chatExpanded: false)
            : "";
        return new ShortcutValidation(valid, errors, preview);
    }

    public static string HorseLabel(PlayerProfile player, PlayerFacts facts)
    {
        if (facts.FinishedCount < 3) return "中等马";
        if (player.Score.Total >= 75 || (player.Score.Total == 0 && facts.WinRate >= 0.65 && facts.AverageKda >= 3.0))
            return "上等马";
        if ((player.Score.Total > 0 && player.Score.Total < 55) || (player.Score.Total == 0 && facts.WinRate <= 0.35 && facts.AverageKda < 2.0))
            return "下等马";
        return "中等马";
    }

    public static string MainPositionLabel(PlayerProfile player)
    {
        if (player.RecentMatches.Count == 0) return "待定";
        var top = player.RecentMatches
            .Where(m => !string.IsNullOrWhiteSpace(m.Position))
            .Select(m => FormatUtils.PositionLabel(m.Position))
            .Where(p => p != "未知")
            .GroupBy(p => p, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count())
            .ThenBy(g =>
            {
                int idx = Array.IndexOf(PositionTieOrder, g.Key);
                return idx < 0 ? 99 : idx;
            })
            .Take(2)
            .Select(g => g.Key)
            .ToList();
        return top.Count > 0 ? string.Join("，", top) : "待定";
    }

    public static string RenderForPlayer(
        string template,
        PlayerProfile player,
        string teamLabel,
        int recentGameCount = 5,
        bool chatExpanded = false,
        IReadOnlyDictionary<string, string>? encounterSummaryByPuuid = null)
    {
        var facts = PlayerTagEngine.ComputeFacts(player);
        var signals = PlayerTagEngine.EvaluateSignals(player, facts);
        string firstTag = signals.Count > 0 ? signals[0].Label : "均衡";
        string risks = string.Join("、", signals.Where(s => s.Tone == "negative").Select(s => s.Label));
        string champ = player.ChampionId <= 0 || player.ChampionName == "等待选择" ? "" : player.ChampionName;
        string pos = FormatUtils.PositionLabel(player.AssignedPosition);
        string rank = FormatUtils.RankShort(player.RankTier, player.RankDivision);
        string topChamps = string.Join("/", player.TopChampions.Take(3).Select(c => c.ChampionName));
        string premade = player.IsPremade == true
            ? (player.PremadeWith.Count > 0 ? string.Join("、", player.PremadeWith) : "疑似组队")
            : "单排";
        string jgPref = player.JunglePreference?.Label ?? "无打野样本";

        var recent = player.RecentMatches.Where(m => m.DurationMinutes > 0).Take(AppConfigDefaults.ClampShortcutRecentGames(recentGameCount)).ToList();
        string recentGames = chatExpanded
            ? "近" + recent.Count + "场：\n" + string.Join("\n", recent.Select(m => $"{(m.Win ? "胜" : "负")} {m.ChampionName} {m.Kills}/{m.Deaths}/{m.Assists}"))
            : "近" + recent.Count + "场：" + string.Join("；", recent.Select(m => $"{(m.Win ? "胜" : "负")} {m.ChampionName} {m.Kills}/{m.Deaths}/{m.Assists}"));

        string working = template;
        if (string.IsNullOrEmpty(champ))
            working = working.Replace("{position}-{current_champion}", "{position}", StringComparison.Ordinal);

        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["name"] = player.GameName,
            ["tag"] = firstTag,
            ["position"] = pos,
            ["main_position"] = MainPositionLabel(player),
            ["rank"] = rank,
            ["lp"] = $"{player.LeaguePoints}LP",
            ["score"] = $"{player.Score.Total:0}",
            ["recent_wins"] = facts.Wins.ToString(),
            ["recent_losses"] = facts.Losses.ToString(),
            ["recent_win_rate"] = $"{facts.WinRate * 100:0}%",
            ["recent_games"] = recentGames,
            ["streak"] = PlayerTagEngine.StreakLabel(facts),
            ["kda"] = facts.AverageKda.ToString("F1"),
            ["current_champion"] = string.IsNullOrEmpty(champ) ? "未选" : champ,
            ["champion_games"] = player.CurrentChampionGames.ToString(),
            ["champion_win_rate"] = $"{player.CurrentChampionWinRate * 100:0}%",
            ["top_champions"] = topChamps,
            ["premade"] = premade,
            ["risk"] = string.IsNullOrEmpty(risks) ? "无明显风险" : risks,
            ["jungle_preference"] = jgPref,
            ["team"] = teamLabel,
            ["horse"] = HorseLabel(player, facts),
            ["encounter"] = encounterSummaryByPuuid is not null &&
                            !string.IsNullOrWhiteSpace(player.Puuid) &&
                            encounterSummaryByPuuid.TryGetValue(player.Puuid, out string? encText) &&
                            !string.IsNullOrWhiteSpace(encText)
                ? encText
                : "暂无本地遇到记录"
        };

        return PlaceholderRegex().Replace(working, m =>
        {
            string key = m.Groups[1].Value.Trim();
            return values.TryGetValue(key, out string? v) ? v : m.Value;
        });
    }

    public static IReadOnlyList<string> BuildLines(
        ShortcutDefinition shortcut,
        LiveLobby lobby,
        IReadOnlyList<EncounterRecord> encounters,
        int recentGameCount = 5,
        bool chatExpanded = false)
    {
        string target = shortcut.Target;
        if (shortcut.Id == "jungle-preference" || (target == "custom" && shortcut.Template.Contains("{jungle_preference}", StringComparison.Ordinal)))
            target = "jungle";

        var lines = new List<string>();
        if (target == "premade")
        {
            AppendPremade(lobby.Enemy, "敌方", lines);
            AppendPremade(lobby.Ally, "我方", lines);
            if (lines.Count == 0) lines.Add("未检测到已知开黑组队");
            return lines;
        }
        if (target == "encounter")
        {
            var rels = EncounterEngine.AggregateRelationships(encounters);
            var lobbyPuuids = lobby.Ally.Concat(lobby.Enemy).Select(p => p.Puuid).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var r in rels.Where(r => lobbyPuuids.Contains(r.Puuid)).Take(20))
                lines.Add($"遇到过 {r.GameName}：共 {r.TotalGames} 局（同队 {r.AllyGames} / 对面 {r.EnemyGames}）");
            if (lines.Count == 0) lines.Add("本局未命中历史遇到记录");
            return lines;
        }

        IReadOnlyList<(PlayerProfile Player, string Team)> targets = target switch
        {
            "ally" => lobby.Ally.Select(p => (p, "我方")).ToList(),
            "enemy" => lobby.Enemy.Select(p => (p, "敌方")).ToList(),
            "jungle" => PickJunglers(lobby.Enemy, "敌方").Concat(PickJunglers(lobby.Ally, "我方")).ToList(),
            "lobby" => lobby.Ally.Select(p => (p, "我方")).Concat(lobby.Enemy.Select(p => (p, "敌方"))).ToList(),
            _ => lobby.Ally.Take(1).Select(p => (p, "我方")).ToList()
        };

        IReadOnlyDictionary<string, string>? encounterSummaryByPuuid = null;
        if (encounters.Count > 0 && shortcut.Template.Contains("{encounter}", StringComparison.Ordinal))
        {
            var rels = EncounterEngine.AggregateRelationships(encounters);
            var map = new Dictionary<string, string>(rels.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var r in rels)
                map[r.Puuid] = $"共 {r.TotalGames} 局（同队 {r.AllyGames} / 对面 {r.EnemyGames}）";
            encounterSummaryByPuuid = map;
        }

        for (int i = 0; i < targets.Count; i++)
        {
            var (p, t) = targets[i];
            if (chatExpanded && i > 0) lines.Add(ChatPlayerDivider);
            string rendered = RenderForPlayer(shortcut.Template, p, t, recentGameCount, chatExpanded, encounterSummaryByPuuid);
            foreach (string sub in rendered.Split('\n'))
            {
                if (target == "jungle")
                    lines.Add(sub.Trim());
                else
                    lines.AddRange(ChunkLine(sub.Trim(), MaxChatLineChars));
            }
        }
        return lines.Where(l => l.Length > 0).ToList();
    }

    private static IEnumerable<(PlayerProfile, string)> PickJunglers(IReadOnlyList<PlayerProfile> team, string label)
    {
        bool anySmite = team.Any(p => JungleCampCatalog.HasSmite(p.SummonerSpells));
        var chosen = anySmite
            ? team.Where(p => JungleCampCatalog.HasSmite(p.SummonerSpells))
            : team.Where(p => JungleCampCatalog.IsJunglePosition(p.AssignedPosition));
        return chosen.Select(p => (p, label));
    }

    private static void AppendPremade(IReadOnlyList<PlayerProfile> team, string label, List<string> lines)
    {
        var tones = PremadeGroups.AssignPremadeTones(team);
        var groups = team.Where(p => tones.ContainsKey(p.EffectiveRosterKey))
            .GroupBy(p => tones[p.EffectiveRosterKey]);
        foreach (var g in groups)
            lines.Add($"{label}开黑：[{string.Join(" / ", g.Select(p => p.GameName))}]");
    }

    public static IEnumerable<string> ChunkLine(string line, int maxChars)
    {
        if (string.IsNullOrEmpty(line)) yield break;
        for (int i = 0; i < line.Length; i += maxChars)
            yield return line.Substring(i, Math.Min(maxChars, line.Length - i));
    }

    [GeneratedRegex(@"\{([^{}]+)\}", RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderRegex();
}

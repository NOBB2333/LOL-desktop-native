using System.Globalization;
using System.Text;
using System.Text.Json;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Serialization;

namespace LolDesktop.Core.Logic.Matches;

/// <summary>
/// Exports match details to NativeAOT-safe indented JSON and UTF-8 BOM RFC-4180 CSV
/// matching LOL-desktop-native's 29-column MatchHistoryDetail schema.
/// </summary>
public static class MatchExportFormatter
{
    private static readonly string[] CsvHeaders =
    [
        "比赛ID", "日期", "结果", "模式", "时长", "阵营", "玩家", "PUUID", "英雄", "位置",
        "K/D/A", "伤害", "伤害占比", "承伤", "承伤占比", "经济", "补刀", "参团", "治疗",
        "推塔伤害", "推塔数", "插眼", "排眼", "视野分", "真眼", "装备", "召唤师技能", "符文", "人机"
    ];

    public static string FormatJson(MatchSummary match) =>
        JsonSerializer.Serialize(match, LolPrettyJsonContext.Default.MatchSummary);

    public static string FormatCsv(MatchSummary match)
    {
        var sb = new StringBuilder(1024);
        sb.Append('\uFEFF');
        AppendCsvRow(sb, CsvHeaders);

        string resultLabel = !string.IsNullOrWhiteSpace(match.OutcomeLabel)
            ? match.OutcomeLabel
            : match.IsUnfinished ? "未完成" : match.Result;

        foreach (MatchParticipant p in match.Participants)
        {
            sb.Append('\n');
            string side = string.Equals(p.Side, "enemy", StringComparison.OrdinalIgnoreCase) ? "敌方" : "我方";
            string items = p.Items is null ? "" : string.Join(" / ", p.Items.Select(i => i.Name));
            string spells = p.SummonerSpells is null ? "" : string.Join(" / ", p.SummonerSpells.Select(s => s.Name));
            string runes = p.Runes is null ? "" : string.Join(" / ", p.Runes.Select(r => r.Name));

            string[] row =
            [
                match.GameId.ToString(CultureInfo.InvariantCulture),
                match.PlayedAt,
                resultLabel,
                match.QueueName,
                match.DurationMinutes.ToString(CultureInfo.InvariantCulture),
                side,
                p.GameName,
                p.Puuid,
                p.ChampionName,
                FormatUtils.PositionLabel(p.Position),
                $"{p.Kills}/{p.Deaths}/{p.Assists}",
                p.DamageDealt.ToString(CultureInfo.InvariantCulture),
                $"{Math.Round(p.DamageShare * 100):0}%",
                p.DamageTaken.ToString(CultureInfo.InvariantCulture),
                $"{Math.Round(p.DamageTakenShare * 100):0}%",
                p.GoldEarned.ToString(CultureInfo.InvariantCulture),
                p.Cs.ToString(CultureInfo.InvariantCulture),
                FormatUtils.PercentOrDash(p.KillParticipation),
                p.Heal.ToString(CultureInfo.InvariantCulture),
                p.TowerDamage.ToString(CultureInfo.InvariantCulture),
                p.TurretKills.ToString(CultureInfo.InvariantCulture),
                p.WardsPlaced.ToString(CultureInfo.InvariantCulture),
                p.WardsKilled.ToString(CultureInfo.InvariantCulture),
                p.VisionScore.ToString(CultureInfo.InvariantCulture),
                p.VisionWardsBought.ToString(CultureInfo.InvariantCulture),
                items,
                spells,
                runes,
                p.IsBot ? "是" : "否"
            ];
            AppendCsvRow(sb, row);
        }

        return sb.ToString();
    }

    private static void AppendCsvRow(StringBuilder sb, IReadOnlyList<string> cells)
    {
        for (int i = 0; i < cells.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('"');
            sb.Append((cells[i] ?? "").Replace("\"", "\"\""));
            sb.Append('"');
        }
    }
}

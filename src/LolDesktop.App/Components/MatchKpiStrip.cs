using System.Globalization;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Aggregate KPI strip for match lists. Automatically excludes unfinished games from win/loss/KDA/KP
/// stats, preserves honest "—" when team kill participation data is missing, and optionally shows
/// a 10-game W/L/U form trend strip.
/// </summary>
public sealed partial class MatchKpiStrip : Component
{
    public IReadOnlyList<MatchSummary> Matches { get; set; } = [];
    public bool Compact { get; set; }
    public bool ShowFormTrend { get; set; }
    public string? WindowNote { get; set; }

    protected override bool PropsEqual(Component other) => other is MatchKpiStrip o
        && Compact == o.Compact
        && ShowFormTrend == o.ShowFormTrend
        && string.Equals(WindowNote, o.WindowNote, StringComparison.Ordinal)
        && SameMatches(Matches, o.Matches);

    protected override void AdoptProps(Component other)
    {
        var o = (MatchKpiStrip)other;
        Matches = o.Matches;
        Compact = o.Compact;
        ShowFormTrend = o.ShowFormTrend;
        WindowNote = o.WindowNote;
    }

    private static bool SameMatches(IReadOnlyList<MatchSummary> a, IReadOnlyList<MatchSummary> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].GameId != b[i].GameId
                || a[i].IsUnfinished != b[i].IsUnfinished
                || a[i].Kills != b[i].Kills
                || a[i].Deaths != b[i].Deaths
                || a[i].Assists != b[i].Assists
                || !string.Equals(a[i].Result, b[i].Result, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static bool IsUnfinishedMatch(MatchSummary m) =>
        m.IsUnfinished
        || m.DurationMinutes <= 0
        || m.Result is "未完成" or "待定";

    private static (string Label, string Sub, string ValueClass) ComputeStreak(IReadOnlyList<MatchSummary> finished)
    {
        if (finished.Count == 0) return ("—", "暂无完结样本", "lol-kpi-value lol-mono");
        string first = finished[0].Result;
        if (first is not ("胜利" or "失败"))
            return ("—", "近期无胜负定论", "lol-kpi-value lol-mono");

        int count = 0;
        foreach (MatchSummary m in finished)
        {
            if (m.Result == first) count++;
            else break;
        }

        if (first == "胜利")
            return ($"{count} 连胜", "近期状态火热", count >= 3 ? "lol-kpi-value lol-win lol-mono" : "lol-kpi-value lol-mono");
        return ($"{count} 连败", "留意调整节奏", count >= 3 ? "lol-kpi-value lol-red lol-mono" : "lol-kpi-value lol-mono");
    }

    protected override Node Build()
    {
        var finished = Matches.Where(m => !IsUnfinishedMatch(m)).ToList();
        int unfinishedCount = Matches.Count - finished.Count;

        int wins = finished.Count(m => m.Result == "胜利");
        int losses = finished.Count(m => m.Result == "失败");
        int decided = wins + losses;
        string wrText = decided > 0 ? $"{wins / (double)decided * 100.0:0}%" : "—";
        string wlText = decided > 0 ? $"{wins}胜 {losses}负" : "暂无完结局";
        string wrCls = decided > 0 && wins * 2 >= decided ? "lol-kpi-value lol-win lol-mono" : decided > 0 ? "lol-kpi-value lol-red lol-mono" : "lol-kpi-value lol-mono";

        string kdaText = "—";
        string kdaSub = "暂无完结局";
        string avgDmgText = "—";
        string avgKpText = "—";
        string kpSub = "缺失队伍数据时显示 —";

        if (finished.Count > 0)
        {
            int sumK = finished.Sum(m => m.Kills);
            int sumD = finished.Sum(m => m.Deaths);
            int sumA = finished.Sum(m => m.Assists);
            kdaText = FormatUtils.KdaRatioText(sumK, sumD, sumA);
            kdaSub = $"{sumK / (double)finished.Count:F1} / {sumD / (double)finished.Count:F1} / {sumA / (double)finished.Count:F1}";

            double avgDmg = finished.Average(m => (double)m.DamageDealt);
            avgDmgText = FormatUtils.CompactNumber((int)Math.Round(avgDmg));

            var kpSamples = finished
                .Where(m => m.KillParticipation is { } kp && double.IsFinite(kp))
                .Select(m => m.KillParticipation!.Value)
                .ToList();
            if (kpSamples.Count > 0)
            {
                avgKpText = FormatUtils.PercentOrDash(kpSamples.Average());
                kpSub = kpSamples.Count == finished.Count
                    ? $"采样 {kpSamples.Count} 局"
                    : $"采样 {kpSamples.Count}/{finished.Count} 局";
            }
        }

        var (streakText, streakSub, streakCls) = ComputeStreak(finished);

        Node Tile(string key, string label, string value, string sub, string valCls = "lol-kpi-value lol-mono") => new Div
        {
            Key = key,
            Class = Compact ? "lol-kpi py-2 px-2.5" : "lol-kpi",
            Children =
            [
                new Text(label) { Class = "lol-kpi-label" },
                new Text(value) { Class = valCls },
                Compact ? new Div() : new Text(sub) { Class = "lol-kpi-sub lol-truncate" }
            ]
        };

        var grid = new Div
        {
            Class = "lol-kpi-grid",
            Children =
            [
                Tile("kpi-wr", "胜率 / 战绩", wrText, wlText, wrCls),
                Tile("kpi-kda", "场均 KDA", kdaText, kdaSub),
                Tile("kpi-dmg", "场均输出", avgDmgText, finished.Count > 0 ? $"共 {finished.Count} 局完结" : "—"),
                Tile("kpi-kp", "场均参团", avgKpText, kpSub),
                Tile("kpi-streak", "当前连势", streakText, streakSub, streakCls)
            ]
        };

        bool hasFooter = ShowFormTrend || !string.IsNullOrWhiteSpace(WindowNote) || unfinishedCount > 0;
        if (!hasFooter)
            return grid;

        var footerLeft = new List<Node>();
        if (ShowFormTrend && Matches.Count > 0)
        {
            footerLeft.Add(new Text("近 10 局走势") { Class = "lol-caption lol-nowrap" });
            var badges = Matches.Take(10).Select((m, idx) =>
            {
                bool unf = IsUnfinishedMatch(m);
                bool win = !unf && m.Result == "胜利";
                string code = unf ? "U" : win ? "W" : "L";
                string cls = unf ? "lol-form-badge lol-form-u" : win ? "lol-form-badge lol-form-w" : "lol-form-badge lol-form-l";
                return (Node)new Div
                {
                    Key = $"fm-{idx}-{m.GameId}",
                    Class = cls,
                    Children = [new Text(code)]
                };
            }).ToList();
            footerLeft.Add(new Div { Key = "fm-strip", Class = "lol-form-strip", Children = new NodeList(badges) });
        }

        var footerRight = new List<Node>();
        if (unfinishedCount > 0)
            footerRight.Add(new Div { Key = "kpi-unf", Class = "lol-tag lol-tag-warning", Children = [new Text($"已排除 {unfinishedCount} 局未完成")] });
        if (!string.IsNullOrWhiteSpace(WindowNote))
            footerRight.Add(new Text(WindowNote) { Key = "kpi-note", Class = "lol-caption" });

        return new Div
        {
            Class = "lol-col gap-2",
            Children =
            [
                grid,
                new Div
                {
                    Class = "lol-row-between flex-wrap",
                    Children =
                    [
                        new Div { Class = "lol-row-wrap", Children = new NodeList(footerLeft) },
                        new Div { Class = "lol-row-wrap", Children = new NodeList(footerRight) }
                    ]
                }
            ]
        };
    }
}

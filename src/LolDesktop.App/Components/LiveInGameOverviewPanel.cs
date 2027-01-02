using System.Globalization;
using AwA.Arc;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Graphics.Text;
using AwAUI.Text;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Core.Logic.Matches;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Screen 3 of LivePage: scrollable in-game overall match telemetry panel powered by
/// local Live Client Data (127.0.0.1:2999) in memory (works even with disk recording OFF).
/// Displays live scoreboard, equipped-item gold diff curve overlaid with real-time 16-feature
/// win-probability estimate, 5v5 KDA/CS/items/respawn table, and recent match events.
/// </summary>
public sealed partial class LiveInGameOverviewPanel : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public LiveInGameSnapshot Snapshot { get; set; } = null!;
    public bool IsDark { get; set; }
    public bool PrivacyActive { get; set; }
    public bool MaskSelfName { get; set; }

    protected override bool PropsEqual(Component other) => other is LiveInGameOverviewPanel o
        && ReferenceEquals(Backend, o.Backend)
        && ReferenceEquals(Snapshot, o.Snapshot)
        && IsDark == o.IsDark
        && PrivacyActive == o.PrivacyActive
        && MaskSelfName == o.MaskSelfName;

    protected override void AdoptProps(Component other)
    {
        var o = (LiveInGameOverviewPanel)other;
        Backend = o.Backend;
        Snapshot = o.Snapshot;
        IsDark = o.IsDark;
        PrivacyActive = o.PrivacyActive;
        MaskSelfName = o.MaskSelfName;
    }

    private string DisplayPlayerName(LiveInGamePlayer p, int index)
    {
        if (p.IsSelf && MaskSelfName) return "我";
        if (PrivacyActive && !p.IsSelf) return p.Team == "ORDER" ? $"蓝方{index + 1}" : $"红方{index + 1}";
        int hash = p.RiotId.IndexOf('#');
        string shortName = hash > 0 ? p.RiotId[..hash].Trim() : p.RiotId;
        return string.IsNullOrWhiteSpace(shortName) ? p.ChampionName : shortName;
    }

    private static string FormatCompactGold(int value)
    {
        double abs = Math.Abs(value);
        if (abs >= 1000)
            return string.Create(CultureInfo.InvariantCulture, $"{value / 1000.0:0.0}k");
        return value.ToString(CultureInfo.InvariantCulture);
    }

    private Node BuildObjectiveChip(string label, int count, bool highlight = false) => new Div
    {
        Class = highlight ? "lol-ingame-obj lol-ingame-obj-hi" : "lol-ingame-obj",
        Children =
        [
            new Text(label) { Class = "lol-caption" },
            new Text(count.ToString(CultureInfo.InvariantCulture)) { Class = "lol-caption lol-mono font-semibold" }
        ]
    };

    private Node BuildTeamColumn(string teamTitle, bool isBlue, IReadOnlyList<LiveInGamePlayer> players)
    {
        return new Div
        {
            Class = "lol-ingame-team-box",
            Children =
            [
                new Div
                {
                    Class = isBlue ? "lol-ingame-team-head lol-ingame-team-head-blue" : "lol-ingame-team-head lol-ingame-team-head-red",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-row-tight",
                            Children =
                            [
                                new Div { Class = isBlue ? "lol-team-dot lol-team-dot-blue" : "lol-team-dot lol-team-dot-red" },
                                new Text(teamTitle) { Class = "lol-caption font-semibold" }
                            ]
                        },
                        new Text("K/D/A · 补刀 · 已出装") { Class = "lol-caption" }
                    ]
                },
                new Div
                {
                    Class = "lol-col-tight p-1.5",
                    Children = [.. players.Select((p, idx) => BuildPlayerRow(p, idx, isBlue))]
                }
            ]
        };
    }

    private Node BuildPlayerRow(LiveInGamePlayer p, int index, bool isBlue)
    {
        string name = DisplayPlayerName(p, index);
        string champLabel = string.IsNullOrWhiteSpace(p.ChampionName) ? name : p.ChampionName;
        string itemGoldText = FormatCompactGold(p.EquippedItemGold);
        string kdaText = $"{p.Kills}/{p.Deaths}/{p.Assists}";

        var itemNodes = new List<Node>(7);
        int maxItems = Math.Min(6, p.ItemIds.Count);
        for (int i = 0; i < maxItems; i++)
        {
            int iid = p.ItemIds[i];
            itemNodes.Add(new AssetIcon
            {
                Key = $"ig-item-{p.Team}-{index}-{i}-{iid}",
                Backend = Backend,
                Kind = "item",
                AssetId = iid,
                Label = $"#{iid}",
                Size = "2xs"
            });
        }

        string rowCls = p.IsSelf
            ? "lol-ingame-player-row lol-ingame-player-self"
            : p.IsDead
                ? "lol-ingame-player-row lol-ingame-player-dead"
                : "lol-ingame-player-row";

        return new Div
        {
            Key = $"ig-p-{p.Team}-{index}-{p.ChampionId}-{p.RiotId}",
            Class = rowCls,
            Children =
            [
                new Div
                {
                    Class = "lol-row-tight min-w-0 flex-1",
                    Children =
                    [
                        new AssetIcon
                        {
                            Backend = Backend,
                            Kind = "champion",
                            AssetId = p.ChampionId,
                            Label = champLabel,
                            Size = "sm",
                            Dimmed = p.IsDead
                        },
                        new Div
                        {
                            Class = "lol-col-tight min-w-0 flex-1",
                            Children =
                            [
                                new Div
                                {
                                    Class = "lol-row-tight min-w-0",
                                    Children =
                                    [
                                        new Text($"Lv.{p.Level}") { Class = "lol-ingame-lvl lol-mono" },
                                        new Text(name) { Class = "lol-caption font-semibold lol-truncate" },
                                        p.IsSelf
                                            ? new Div { Class = "lol-tag lol-tag-accent", Children = [new Text("自己") { Class = "lol-caption" }] }
                                            : new Div(),
                                        p.IsDead
                                            ? new Div
                                            {
                                                Class = "lol-tag lol-tag-loss",
                                                Children = [new Text($"阵亡 {Math.Ceiling(Math.Max(0, p.RespawnRemaining)):0}s") { Class = "lol-caption lol-mono" }]
                                            }
                                            : new Div()
                                    ]
                                },
                                new Div
                                {
                                    Class = "lol-row-tight flex-wrap",
                                    Children = [.. itemNodes]
                                }
                            ]
                        }
                    ]
                },
                new Div
                {
                    Class = "lol-ingame-stats shrink-0",
                    Children =
                    [
                        new Text(kdaText) { Class = isBlue ? "lol-caption lol-mono font-bold lol-blue" : "lol-caption lol-mono font-bold lol-red" },
                        new Text($"CS {p.Cs}") { Class = "lol-caption lol-mono" },
                        new Text(itemGoldText) { Class = "lol-caption lol-mono font-semibold lol-gold" }
                    ]
                }
            ]
        };
    }

    protected override Node Build()
    {
        LiveInGameSnapshot snap = Snapshot;
        bool isFixture = string.Equals(snap.Source, "fixture", StringComparison.OrdinalIgnoreCase);
        int itemGoldDiff = snap.BlueItemGold - snap.RedItemGold;
        double currentBlueProb = snap.Curve.Count > 0 ? snap.Curve[^1].BlueWinProb : 0.5;
        double bluePct = Math.Clamp(currentBlueProb * 100.0, 0.0, 100.0);
        double redPct = 100.0 - bluePct;
        bool blueFavored = bluePct >= 50.0;

        var bluePlayers = snap.Players.Where(p => string.Equals(p.Team, "ORDER", StringComparison.OrdinalIgnoreCase)).ToList();
        var redPlayers = snap.Players.Where(p => string.Equals(p.Team, "CHAOS", StringComparison.OrdinalIgnoreCase)).ToList();

        return new Div
        {
            Class = "lol-panel lol-ingame-panel gap-3",
            Children =
            [
                // Section Header
                new Div
                {
                    Class = "lol-row-between flex-wrap gap-2",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-row flex-wrap",
                            Children =
                            [
                                new StatusDot
                                {
                                    Tone = isFixture ? StatusDotTone.Info : StatusDotTone.Success,
                                    Pulse = !isFixture,
                                    Size = StatusDotSize.Sm,
                                    ShowLabel = false
                                },
                                new Text("局中整体实况 · 第三屏") { Class = "lol-h2" },
                                new Div
                                {
                                    Class = "lol-pill",
                                    Children = [new Text(FormatUtils.ClockOf(snap.GameTimeSeconds)) { Class = "lol-caption lol-mono font-semibold" }]
                                },
                                new Div
                                {
                                    Class = isFixture ? "lol-pill lol-pill-accent" : "lol-pill lol-pill-win",
                                    Children = [new Text(isFixture ? "演示模拟 · 已出装装备价值" : "官方 2999 实时 · 已出装装备价值") { Class = "lol-caption" }]
                                }
                            ]
                        },
                        new Div
                        {
                            Class = "lol-row-tight flex-wrap",
                            Children =
                            [
                                snap.SelfCurrentGold is { } selfGold
                                    ? new Div
                                    {
                                        Class = "lol-pill lol-pill-amber",
                                        Children = [new Text($"本人可用金币 {Math.Floor(selfGold):0}g") { Class = "lol-caption lol-mono font-semibold" }]
                                    }
                                    : new Div(),
                                new Div
                                {
                                    Class = blueFavored ? "lol-pill lol-pill-blue" : "lol-pill lol-pill-red",
                                    Children = [new Text(blueFavored ? $"实时估算 蓝方 {bluePct:0.0}%" : $"实时估算 红方 {redPct:0.0}%") { Class = "lol-caption lol-mono font-bold" }]
                                }
                            ]
                        }
                    ]
                },

                // 3-Part Scoreboard Strip
                new Div
                {
                    Class = "lol-ingame-scoreboard",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-ingame-score-side lol-ingame-score-blue",
                            Children =
                            [
                                new Div
                                {
                                    Class = "lol-row-between",
                                    Children =
                                    [
                                        new Div
                                        {
                                            Class = "lol-row-tight",
                                            Children =
                                            [
                                                new Div { Class = "lol-team-dot lol-team-dot-blue" },
                                                new Text("蓝方") { Class = "lol-caption font-semibold lol-blue" }
                                            ]
                                        },
                                        new Text($"已出装 {FormatCompactGold(snap.BlueItemGold)}") { Class = "lol-caption lol-mono lol-gold font-semibold" }
                                    ]
                                },
                                new Div
                                {
                                    Class = "lol-row-between items-baseline",
                                    Children =
                                    [
                                        new Text(snap.BlueKills.ToString(CultureInfo.InvariantCulture)) { Class = "lol-ingame-kill lol-mono lol-blue" },
                                        new Div
                                        {
                                            Class = "lol-row-tight flex-wrap justify-end",
                                            Children =
                                            [
                                                BuildObjectiveChip("塔", snap.BlueTowers),
                                                BuildObjectiveChip("龙", snap.BlueDragons),
                                                BuildObjectiveChip("先锋", snap.BlueHeralds),
                                                snap.BlueGrubs > 0 ? BuildObjectiveChip("巢虫", snap.BlueGrubs) : new Div(),
                                                snap.BlueBarons > 0 ? BuildObjectiveChip("大龙", snap.BlueBarons, highlight: true) : new Div()
                                            ]
                                        }
                                    ]
                                }
                            ]
                        },

                        new Div
                        {
                            Class = "lol-ingame-score-center",
                            Children =
                            [
                                new Text("已出装装备价值差") { Class = "lol-caption" },
                                new Text(FormatUtils.SignedGold(itemGoldDiff))
                                {
                                    Class = itemGoldDiff > 200 ? "lol-ingame-diff lol-mono lol-blue"
                                        : itemGoldDiff < -200 ? "lol-ingame-diff lol-mono lol-red"
                                        : "lol-ingame-diff lol-mono"
                                },
                                new Div
                                {
                                    Class = "lol-ingame-prob-track",
                                    Children =
                                    [
                                        new Div
                                        {
                                            Class = "lol-ingame-prob-blue",
                                            Style = string.Create(CultureInfo.InvariantCulture, $"width:{bluePct:F1}%;")
                                        },
                                        new Div
                                        {
                                            Class = "lol-ingame-prob-red",
                                            Style = string.Create(CultureInfo.InvariantCulture, $"width:{redPct:F1}%;")
                                        }
                                    ]
                                },
                                new Div
                                {
                                    Class = "lol-row-between w-full",
                                    Children =
                                    [
                                        new Text($"蓝 {bluePct:0.0}%") { Class = "lol-caption lol-mono lol-blue font-semibold" },
                                        new Text($"红 {redPct:0.0}%") { Class = "lol-caption lol-mono lol-red font-semibold" }
                                    ]
                                }
                            ]
                        },

                        new Div
                        {
                            Class = "lol-ingame-score-side lol-ingame-score-red",
                            Children =
                            [
                                new Div
                                {
                                    Class = "lol-row-between",
                                    Children =
                                    [
                                        new Text($"已出装 {FormatCompactGold(snap.RedItemGold)}") { Class = "lol-caption lol-mono lol-gold font-semibold" },
                                        new Div
                                        {
                                            Class = "lol-row-tight",
                                            Children =
                                            [
                                                new Text("红方") { Class = "lol-caption font-semibold lol-red" },
                                                new Div { Class = "lol-team-dot lol-team-dot-red" }
                                            ]
                                        }
                                    ]
                                },
                                new Div
                                {
                                    Class = "lol-row-between items-baseline",
                                    Children =
                                    [
                                        new Div
                                        {
                                            Class = "lol-row-tight flex-wrap",
                                            Children =
                                            [
                                                snap.RedBarons > 0 ? BuildObjectiveChip("大龙", snap.RedBarons, highlight: true) : new Div(),
                                                snap.RedGrubs > 0 ? BuildObjectiveChip("巢虫", snap.RedGrubs) : new Div(),
                                                BuildObjectiveChip("先锋", snap.RedHeralds),
                                                BuildObjectiveChip("龙", snap.RedDragons),
                                                BuildObjectiveChip("塔", snap.RedTowers)
                                            ]
                                        },
                                        new Text(snap.RedKills.ToString(CultureInfo.InvariantCulture)) { Class = "lol-ingame-kill lol-mono lol-red" }
                                    ]
                                }
                            ]
                        }
                    ]
                },

                // Dual-Track Real-Time Win-Prob & Equipped-Item Gold Diff Curve
                new Div
                {
                    Class = "lol-col gap-1.5",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-row-between flex-wrap gap-2",
                            Children =
                            [
                                new Text("已出装装备价值差 · 实时估算胜率曲线") { Class = "lol-h3" },
                                new Div
                                {
                                    Class = "lol-winprob-legend",
                                    Children =
                                    [
                                        new Div { Class = "lol-row-tight", Children = [new Div { Class = "lol-winprob-swatch lol-winprob-swatch-blue" }, new Text("蓝方占优") { Class = "lol-caption" }] },
                                        new Div { Class = "lol-row-tight", Children = [new Div { Class = "lol-winprob-swatch lol-winprob-swatch-red" }, new Text("红方占优") { Class = "lol-caption" }] },
                                        new Div { Class = "lol-row-tight", Children = [new Div { Class = "lol-winprob-swatch lol-winprob-swatch-gold" }, new Text("装备价值差") { Class = "lol-caption" }] }
                                    ]
                                }
                            ]
                        },
                        new LiveInGameCurveLeaf
                        {
                            Curve = snap.Curve,
                            IsDark = IsDark
                        },
                        new Text("口径：官方 2999 仅暴露已出装总价与本人可用金币，不含对手未花金币/镀层/坐标/伤害；胜率由 16 特征模型实时估算。")
                        {
                            Class = "lol-caption"
                        }
                    ]
                },

                // Compact 5v5 Table
                new Div
                {
                    Class = "lol-ingame-teams",
                    Children =
                    [
                        BuildTeamColumn("蓝方实时阵容", isBlue: true, bluePlayers),
                        BuildTeamColumn("红方实时阵容", isBlue: false, redPlayers)
                    ]
                },

                // Recent Live Events Strip
                snap.RecentEvents.Count > 0
                    ? new Div
                    {
                        Class = "lol-col gap-1.5",
                        Children =
                        [
                            new Text($"最近关键事件（{snap.RecentEvents.Count} 条）") { Class = "lol-h3" },
                            new Div
                            {
                                Class = "lol-row-wrap gap-1.5",
                                Children = [.. snap.RecentEvents.Take(10).Select((ev, i) => new Div
                                {
                                    Key = $"ig-ev-{i}-{(int)ev.EventTimeSeconds}-{ev.EventName}",
                                    Class = "lol-ingame-event-chip",
                                    Children =
                                    [
                                        new Div
                                        {
                                            Class = ev.Team == DomainConstants.TeamBlue
                                                ? "lol-team-dot lol-team-dot-blue"
                                                : ev.Team == DomainConstants.TeamRed
                                                    ? "lol-team-dot lol-team-dot-red"
                                                    : "lol-team-dot"
                                        },
                                        new Text(FormatUtils.ClockOf(ev.EventTimeSeconds)) { Class = "lol-caption lol-mono font-semibold" },
                                        new Text(ev.Summary) { Class = "lol-caption" }
                                    ]
                                })]
                            }
                        ]
                    }
                    : new Div()
            ]
        };
    }
}

/// <summary>
/// Isolated GPU DrawingSurface rendering the live dual-track equipped-item gold diff polyline
/// over the split-at-50% real-time win-probability area chart.
/// </summary>
internal sealed partial class LiveInGameCurveLeaf : Component
{
    public IReadOnlyList<LiveInGamePoint> Curve { get; set; } = [];
    public bool IsDark { get; set; }

    protected override bool PropsEqual(Component other) => other is LiveInGameCurveLeaf o
        && ReferenceEquals(Curve, o.Curve)
        && IsDark == o.IsDark;

    protected override void AdoptProps(Component other)
    {
        var o = (LiveInGameCurveLeaf)other;
        Curve = o.Curve;
        IsDark = o.IsDark;
    }

    private readonly Ref<Element> _surfaceRef = new();
    private readonly State<int?> _hoverIndex = new((int?)null);

    private void OnDraw(DrawingSurfacePaintContext ctx)
    {
        Rect box = ctx.ContentBox;
        if (box.Width < 80 || box.Height < 60) return;
        DrawingContext dc = ctx.DrawingContext;

        const float padLeft = 42f;
        const float padRight = 44f;
        const float padTop = 12f;
        const float padBottom = 22f;

        var plot = new Rect(
            box.Left + padLeft,
            box.Top + padTop,
            Math.Max(20f, box.Width - padLeft - padRight),
            Math.Max(20f, box.Height - padTop - padBottom));
        float midY = plot.Top + plot.Height * 0.5f;

        Color cardBg = IsDark ? Color.FromRgba(24, 28, 36, 255) : Color.FromRgba(250, 251, 253, 255);
        Color blueTint = IsDark ? Color.FromRgba(59, 130, 246, 15) : Color.FromRgba(37, 99, 235, 10);
        Color redTint = IsDark ? Color.FromRgba(239, 68, 68, 15) : Color.FromRgba(220, 38, 38, 10);
        Color grid = IsDark ? Color.FromRgba(148, 163, 184, 38) : Color.FromRgba(100, 116, 139, 42);
        Color axisMid = IsDark ? Color.FromRgba(148, 163, 184, 135) : Color.FromRgba(100, 116, 139, 135);
        Color labelMuted = IsDark ? Color.FromRgba(148, 163, 184, 220) : Color.FromRgba(71, 85, 105, 225);
        Color border = IsDark ? Color.FromRgba(148, 163, 184, 48) : Color.FromRgba(148, 163, 184, 72);
        Color blueFill = IsDark ? Color.FromRgba(96, 165, 250, 62) : Color.FromRgba(37, 99, 235, 48);
        Color blueStroke = IsDark ? Color.FromRgba(96, 165, 250, 245) : Color.FromRgba(37, 99, 235, 245);
        Color redFill = IsDark ? Color.FromRgba(248, 113, 113, 62) : Color.FromRgba(220, 38, 38, 48);
        Color redStroke = IsDark ? Color.FromRgba(248, 113, 113, 245) : Color.FromRgba(220, 38, 38, 245);
        Color goldStroke = IsDark ? Color.FromRgba(250, 204, 21, 235) : Color.FromRgba(180, 120, 8, 240);
        Color ringBg = IsDark ? Color.FromRgba(15, 23, 42, 245) : Color.FromRgba(255, 255, 255, 250);

        var outerRr = new RoundRect(box, 8f);
        dc.FillRoundRect(in outerRr, cardBg);
        dc.Save();
        dc.ClipRoundRect(in outerRr, antiAlias: true);

        dc.FillRect(new Rect(plot.Left, plot.Top, plot.Width, plot.Height * 0.5f), blueTint);
        dc.FillRect(new Rect(plot.Left, midY, plot.Width, plot.Height * 0.5f), redTint);

        TextEngine? engine = AppHost.Host?.Root?.TextEngine;
        IReadOnlyList<string> families = engine is { DefaultFontFamilies.Count: > 0 }
            ? ["Segoe UI", "Microsoft YaHei UI", .. engine.DefaultFontFamilies]
            : ["Segoe UI", "Microsoft YaHei UI"];

        void DrawText(string text, float x, float y, float maxW, float size, Color color,
            FontWeight? weight = null, TextAlign align = TextAlign.Left)
        {
            if (engine is null || string.IsNullOrEmpty(text)) return;
            var ps = new ParagraphStyle
            {
                TextAlign = align,
                TextStyle = new TextStyle
                {
                    FontFamilies = families,
                    FontSize = size,
                    FontWeight = weight ?? FontWeight.Normal,
                    Color = color
                }
            };
            TextLayout layout = engine.CreateLayout(text, ps, maxW);
            layout.Paint(dc, new Point(x, y), null);
        }

        float[] yFracs = [0f, 0.25f, 0.5f, 0.75f, 1f];
        string[] yLabels = ["100%", "75%", "50%", "25%", "0%"];
        for (int g = 0; g < yFracs.Length; g++)
        {
            float gy = plot.Top + plot.Height * yFracs[g];
            if (g == 2)
            {
                for (float x = plot.Left; x < plot.Right; x += 8f)
                    dc.DrawLine(new Point(x, gy), new Point(Math.Min(x + 4.5f, plot.Right), gy), axisMid, new Stroke(1.1f));
            }
            else
            {
                dc.DrawLine(new Point(plot.Left, gy), new Point(plot.Right, gy), grid, new Stroke(0.9f));
            }
            DrawText(yLabels[g], box.Left + 2f, gy - 6.5f, padLeft - 8f, 10f,
                g == 2 ? (IsDark ? Color.FromRgba(226, 232, 240, 235) : Color.FromRgba(30, 41, 59, 235)) : labelMuted,
                g == 2 ? FontWeight.SemiBold : FontWeight.Normal, TextAlign.Right);
        }

        if (Curve.Count == 0)
        {
            DrawText("等待采集局中实时数据…", plot.Left, midY - 8f, plot.Width, 11f, labelMuted, FontWeight.Normal, TextAlign.Center);
            dc.Restore();
            dc.StrokeRoundRect(in outerRr, border, new Stroke(1f));
            return;
        }

        double minSec = Math.Min(0, Curve[0].GameTimeSeconds);
        double maxSec = Math.Max(minSec + 60.0, Curve[^1].GameTimeSeconds);
        double secSpan = maxSec - minSec;
        float MapX(double sec) => plot.Left + (float)Math.Clamp((sec - minSec) / secSpan, 0.0, 1.0) * plot.Width;

        double maxAbsGold = 1000.0;
        for (int i = 0; i < Curve.Count; i++)
        {
            double absG = Math.Abs(Curve[i].ItemGoldDiff);
            if (absG > maxAbsGold) maxAbsGold = absG;
        }
        maxAbsGold = Math.Ceiling(maxAbsGold / 500.0) * 500.0;

        // Right-side gold axis labels
        DrawText($"+{maxAbsGold / 1000.0:0.0}k", plot.Right + 4f, plot.Top - 5f, padRight - 6f, 9.5f, goldStroke, FontWeight.SemiBold, TextAlign.Left);
        DrawText("0", plot.Right + 4f, midY - 6f, padRight - 6f, 9.5f, labelMuted, FontWeight.Normal, TextAlign.Left);
        DrawText($"-{maxAbsGold / 1000.0:0.0}k", plot.Right + 4f, plot.Bottom - 8f, padRight - 6f, 9.5f, goldStroke, FontWeight.SemiBold, TextAlign.Left);

        // Vertical time ticks
        int maxMin = Math.Max(1, (int)Math.Ceiling(maxSec / 60.0));
        int stepMin = maxMin <= 8 ? 2 : maxMin <= 20 ? 4 : maxMin <= 36 ? 5 : 10;
        for (int m = 0; m <= maxMin; m += stepMin)
        {
            float gx = MapX(m * 60.0);
            if (gx > plot.Right + 1f) break;
            dc.DrawLine(new Point(gx, plot.Top), new Point(gx, plot.Bottom), grid, new Stroke(0.8f));
            DrawText($"{m}m", gx - 14f, plot.Bottom + 5f, 28f, 9.5f, labelMuted, FontWeight.Normal, TextAlign.Center);
        }

        if (Curve.Count >= 2)
        {
            var rawProb = new List<SignPoint>(Curve.Count + 1);
            var goldLine = new List<Point>(Curve.Count + 1);
            if (Curve[0].GameTimeSeconds > 15.0)
            {
                rawProb.Add(new SignPoint(plot.Left, midY));
                goldLine.Add(new Point(plot.Left, midY));
            }
            for (int i = 0; i < Curve.Count; i++)
            {
                LiveInGamePoint pt = Curve[i];
                float x = MapX(pt.GameTimeSeconds);
                float py = plot.Top + (float)(1.0 - Math.Clamp(pt.BlueWinProb, 0.0, 1.0)) * plot.Height;
                float gy = midY - (float)Math.Clamp(pt.ItemGoldDiff / maxAbsGold, -1.0, 1.0) * (plot.Height * 0.45f);
                rawProb.Add(new SignPoint(x, py));
                goldLine.Add(new Point(x, gy));
            }

            var split = TimelineEngine.SplitBySign(rawProb, midY);
            for (int i = 0; i < split.Count; i++)
            {
                SignRun run = split[i];
                if (run.Points.Count < 2) continue;
                var pts = new Point[run.Points.Count];
                for (int j = 0; j < run.Points.Count; j++)
                    pts[j] = new Point((float)run.Points[j].X, (float)run.Points[j].Y);
                dc.FillArea(pts, midY, new Paint(run.Positive ? blueFill : redFill), smooth: false);
                dc.DrawPolyline(pts, new Paint(run.Positive ? blueStroke : redStroke), new Stroke(2f));
            }

            dc.DrawPolyline(goldLine.ToArray(), new Paint(goldStroke), new Stroke(1.8f));
        }

        LiveInGamePoint last = Curve[^1];
        float endX = MapX(last.GameTimeSeconds);
        float endPy = plot.Top + (float)(1.0 - Math.Clamp(last.BlueWinProb, 0.0, 1.0)) * plot.Height;
        dc.FillCircle(new Point(endX, endPy), 4.5f, ringBg);
        dc.FillCircle(new Point(endX, endPy), 3f, last.BlueWinProb >= 0.5 ? blueStroke : redStroke);

        if (_hoverIndex.Peek() is { } hi && hi >= 0 && hi < Curve.Count)
        {
            LiveInGamePoint hp = Curve[hi];
            float hx = MapX(hp.GameTimeSeconds);
            float hy = plot.Top + (float)(1.0 - Math.Clamp(hp.BlueWinProb, 0.0, 1.0)) * plot.Height;
            Color crossCol = IsDark ? Color.FromRgba(248, 250, 252, 130) : Color.FromRgba(15, 23, 42, 110);
            dc.DrawLine(new Point(hx, plot.Top), new Point(hx, plot.Bottom), crossCol, new Stroke(1f));
            dc.FillCircle(new Point(hx, hy), 5.2f, ringBg);
            dc.FillCircle(new Point(hx, hy), 3.6f, hp.BlueWinProb >= 0.5 ? blueStroke : redStroke);
        }

        dc.Restore();
        dc.StrokeRoundRect(in outerRr, border, new Stroke(1f));
    }

    private void UpdateHover(PointerEvent e)
    {
        if (_surfaceRef.Current is not { } el || Curve.Count == 0) return;
        Rect bounds = el.GetBoundingClientRect();
        const float padLeft = 42f;
        const float padRight = 44f;
        float plotW = Math.Max(20f, bounds.Width - padLeft - padRight);
        double ratio = Math.Clamp((e.Position.X - bounds.Left - padLeft) / plotW, 0.0, 1.0);
        double minSec = Math.Min(0, Curve[0].GameTimeSeconds);
        double maxSec = Math.Max(minSec + 60.0, Curve[^1].GameTimeSeconds);
        double targetSec = minSec + ratio * (maxSec - minSec);

        int bestIdx = 0;
        double bestDist = double.MaxValue;
        for (int i = 0; i < Curve.Count; i++)
        {
            double dist = Math.Abs(Curve[i].GameTimeSeconds - targetSec);
            if (dist < bestDist) { bestDist = dist; bestIdx = i; }
        }
        if (_hoverIndex.Peek() != bestIdx)
            _hoverIndex.Value = bestIdx;
    }

    protected override Node Build()
    {
        int? hoverIdx = _hoverIndex.Value;
        int idx = hoverIdx is { } h && h >= 0 && h < Curve.Count ? h : Curve.Count - 1;
        Node readout = new Div();
        if (idx >= 0 && idx < Curve.Count)
        {
            LiveInGamePoint pt = Curve[idx];
            double bPct = Math.Clamp(pt.BlueWinProb * 100.0, 0.0, 100.0);
            double rPct = 100.0 - bPct;
            readout = new Div
            {
                Class = "lol-winprob-readout",
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-wrap gap-2",
                        Children =
                        [
                            new Text(hoverIdx.HasValue ? FormatUtils.ClockOf(pt.GameTimeSeconds) : $"最新 {FormatUtils.ClockOf(pt.GameTimeSeconds)}")
                                { Class = "lol-caption lol-mono font-bold" },
                            new Text($"蓝方估算 {bPct:0.0}%")
                                { Class = bPct >= 50 ? "lol-blue text-xs lol-mono font-bold" : "lol-blue text-xs lol-mono" },
                            new Text($"红方估算 {rPct:0.0}%")
                                { Class = rPct > 50 ? "lol-red text-xs lol-mono font-bold" : "lol-red text-xs lol-mono" }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-row-wrap gap-2",
                        Children =
                        [
                            new Text($"装备价值差 {FormatUtils.SignedGold(pt.ItemGoldDiff)}")
                                { Class = pt.ItemGoldDiff >= 0 ? "lol-caption lol-mono lol-blue font-semibold" : "lol-caption lol-mono lol-red font-semibold" },
                            new Text($"击杀差 {(pt.KillDiff >= 0 ? "+" : "")}{pt.KillDiff}") { Class = "lol-caption lol-mono" },
                            new Text($"塔 {(pt.TowerDiff >= 0 ? "+" : "")}{pt.TowerDiff}") { Class = "lol-caption lol-mono" },
                            new Text($"龙 {(pt.DragonDiff >= 0 ? "+" : "")}{pt.DragonDiff}") { Class = "lol-caption lol-mono" },
                            pt.BaronDiff != 0
                                ? new Text($"大龙 {(pt.BaronDiff >= 0 ? "+" : "")}{pt.BaronDiff}") { Class = "lol-caption lol-mono lol-gold" }
                                : new Div()
                        ]
                    }
                ]
            };
        }

        int lastGold = Curve.Count > 0 ? Curve[^1].ItemGoldDiff : 0;
        double lastProb = Curve.Count > 0 ? Curve[^1].BlueWinProb : 0.5;
        int pv = HashCode.Combine(Curve.Count, lastGold, Math.Round(lastProb * 1000), IsDark, hoverIdx);

        return new Div
        {
            Class = "lol-col gap-1.5",
            Children =
            [
                readout,
                new DrawingSurface(OnDraw)
                {
                    Ref = _surfaceRef,
                    Class = "lol-ingame-curve-surface",
                    ClipToBounds = true,
                    PaintVersion = pv,
                    OnPointerMove = UpdateHover,
                    OnPointerLeave = _ => { if (_hoverIndex.Peek() is not null) _hoverIndex.Value = null; }
                }
            ]
        };
    }
}

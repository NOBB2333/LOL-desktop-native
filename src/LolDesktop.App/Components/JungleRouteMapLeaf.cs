using System.Globalization;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Live;
using LolDesktop.Core.Logic.Matches;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// GPU-rendered jungle route map over map11.png driven by JungleCampCatalog:
/// - Diagonal blue/red half-court tint, dashed guide line, and corner side labels
/// - Zone-colored minute sample dots (top/mid/bot)
/// - Sized camp start markers (amber outer ring when invade &gt; 0) with short-name chips
/// - Level 3 (orange) and Level 4 (purple) early gank crosses + general kill crosses
/// - Legend strip, clear-text summary, and L3 / L4 / zone weight footer
/// </summary>
public sealed partial class JungleRouteMapLeaf : Component
{
    public JunglePathMap PathMap { get; set; } = null!;
    public bool Full { get; set; }

    protected override bool PropsEqual(Component other) => other is JungleRouteMapLeaf o
        && ReferenceEquals(PathMap, o.PathMap)
        && Full == o.Full;

    protected override void AdoptProps(Component other)
    {
        var o = (JungleRouteMapLeaf)other;
        PathMap = o.PathMap;
        Full = o.Full;
    }

    private static Color ZoneColor(string? zone, byte alpha) => zone switch
    {
        "top" => Color.FromRgba(239, 68, 68, alpha),
        "mid" => Color.FromRgba(245, 158, 11, alpha),
        _ => Color.FromRgba(59, 130, 246, alpha)
    };

    private static void DrawCross(DrawingContext dc, float cx, float cy, float half, Color color, float width)
    {
        // Subtle dark halo keeps colored crosses legible over bright terrain on map11.png
        var halo = Color.FromRgba(10, 14, 22, 195);
        dc.DrawLine(new Point(cx - half, cy - half), new Point(cx + half, cy + half), halo, new Stroke(width + 1.4f));
        dc.DrawLine(new Point(cx - half, cy + half), new Point(cx + half, cy - half), halo, new Stroke(width + 1.4f));
        dc.DrawLine(new Point(cx - half, cy - half), new Point(cx + half, cy + half), color, new Stroke(width));
        dc.DrawLine(new Point(cx - half, cy + half), new Point(cx + half, cy - half), color, new Stroke(width));
    }

    private static string ShortCampName(JungleCampSpot spot) =>
        !string.IsNullOrWhiteSpace(spot.ShortLabel) ? spot.ShortLabel : spot.Camp switch
        {
            "blue" => "蓝",
            "red" => "红",
            "wolves" => "三狼",
            "raptors" => "F6",
            "gromp" => "蛤蟆",
            "krugs" => "石甲虫",
            _ => spot.Label
        };

    private readonly PathBuilder _triBuilder = new();
    private float _triLeft = float.NaN;
    private float _triTop = float.NaN;
    private float _triWidth = float.NaN;
    private float _triHeight = float.NaN;
    private VectorPath? _blueTriPath;
    private VectorPath? _redTriPath;

    private void EnsureHalfCourtPaths(Rect box)
    {
        if (_blueTriPath is not null && _redTriPath is not null
            && Math.Abs(_triLeft - box.Left) < 0.01f
            && Math.Abs(_triTop - box.Top) < 0.01f
            && Math.Abs(_triWidth - box.Width) < 0.01f
            && Math.Abs(_triHeight - box.Height) < 0.01f)
            return;

        _triLeft = box.Left;
        _triTop = box.Top;
        _triWidth = box.Width;
        _triHeight = box.Height;

        _triBuilder.Clear();
        _triBuilder.MoveTo(box.Left, box.Top);
        _triBuilder.LineTo(box.Right, box.Bottom);
        _triBuilder.LineTo(box.Left, box.Bottom);
        _triBuilder.Close();
        _blueTriPath = _triBuilder.ToPath();

        _triBuilder.Clear();
        _triBuilder.MoveTo(box.Left, box.Top);
        _triBuilder.LineTo(box.Right, box.Bottom);
        _triBuilder.LineTo(box.Right, box.Top);
        _triBuilder.Close();
        _redTriPath = _triBuilder.ToPath();
    }

    private void OnDraw(DrawingSurfacePaintContext ctx)
    {
        Rect box = ctx.ContentBox;
        if (box.Width < 12 || box.Height < 12) return;
        DrawingContext dc = ctx.DrawingContext;

        if (AppIconHelper.Map11Bitmap is { } bmp)
            dc.DrawImage(bmp, box, ImageSampling.Linear, 1f);
        else
            dc.FillRect(box, Color.FromRgba(18, 24, 34, 255));

        // Subtle diagonal blue (bottom-left) / red (top-right) half-court tint (cached)
        EnsureHalfCourtPaths(box);
        dc.FillPath(_blueTriPath!, Color.FromRgba(59, 130, 246, 26));
        dc.FillPath(_redTriPath!, Color.FromRgba(239, 68, 68, 26));

        // Dashed diagonal half-court guide line (0,0 -> W,H)
        const int dashCount = 18;
        var guideColor = Color.FromRgba(255, 255, 255, 128);
        var guideStroke = new Stroke(1.0f);
        for (int i = 0; i < dashCount; i++)
        {
            float t0 = i / (float)dashCount;
            float t1 = Math.Min(1f, (i + 0.56f) / dashCount);
            dc.DrawLine(
                new Point(box.Left + box.Width * t0, box.Top + box.Height * t0),
                new Point(box.Left + box.Width * t1, box.Top + box.Height * t1),
                guideColor,
                guideStroke);
        }

        // Minute sample dots colored by lane zone
        foreach (JunglePathPoint p in PathMap.MinutePoints)
        {
            var (lx, ly) = JungleCampCatalog.ToMapImage(p.X, p.Y, box.Width, box.Height);
            dc.FillCircle(new Point(box.Left + (float)lx, box.Top + (float)ly), Full ? 2.8f : 2.3f, ZoneColor(p.Zone, 175));
        }

        // Sized camp start markers (amber outer ring when invade > 0)
        int maxCount = 0;
        var spots = JungleCampCatalog.Spots;
        for (int i = 0; i < spots.Count; i++)
        {
            JungleCampSpot s = spots[i];
            var (own, invade) = JungleCampCatalog.ClearCountsAt(PathMap.Camps, s.Team, s.Camp);
            int total = own + invade;
            if (total > maxCount) maxCount = total;
        }

        foreach (JungleCampSpot spot in JungleCampCatalog.Spots)
        {
            var (own, invade) = JungleCampCatalog.ClearCountsAt(PathMap.Camps, spot.Team, spot.Camp);
            int total = own + invade;
            if (total <= 0) continue;

            var (lx, ly) = JungleCampCatalog.ToMapImage(spot.X, spot.Y, box.Width, box.Height);
            float r = JungleCampCatalog.CampMarkerSize(total, maxCount, min: Full ? 6 : 5, span: Full ? 6 : 4);
            Color fill = spot.Camp switch
            {
                "blue" => Color.FromRgba(59, 130, 246, 240),
                "red" => Color.FromRgba(239, 68, 68, 240),
                "gromp" => Color.FromRgba(34, 197, 94, 235),
                "krugs" => Color.FromRgba(214, 211, 209, 235),
                _ => Color.FromRgba(163, 163, 163, 235)
            };
            var center = new Point(box.Left + (float)lx, box.Top + (float)ly);
            dc.FillCircle(center, r, fill);
            Color ring = invade > 0 ? Color.FromRgba(251, 191, 36, 255) : Color.FromRgba(255, 255, 255, 215);
            var rr = new RoundRect(new Rect(center.X - r, center.Y - r, r * 2, r * 2), r);
            dc.StrokeRoundRect(in rr, ring, new Stroke(invade > 0 ? 2.1f : 1.1f));
        }

        // Level 3 early gank crosses (orange)
        var l3Color = Color.FromRgba(249, 115, 22, 245);
        float lHalf = Full ? 4.8f : 4.0f;
        foreach (JunglePathPoint p in PathMap.Level3Points)
        {
            var (lx, ly) = JungleCampCatalog.ToMapImage(p.X, p.Y, box.Width, box.Height);
            DrawCross(dc, box.Left + (float)lx, box.Top + (float)ly, lHalf, l3Color, Full ? 2.0f : 1.7f);
        }

        // Level 4 early gank crosses (purple)
        var l4Color = Color.FromRgba(168, 85, 247, 245);
        foreach (JunglePathPoint p in PathMap.Level4Points)
        {
            var (lx, ly) = JungleCampCatalog.ToMapImage(p.X, p.Y, box.Width, box.Height);
            DrawCross(dc, box.Left + (float)lx, box.Top + (float)ly, lHalf, l4Color, Full ? 2.0f : 1.7f);
        }

        // General pre-14m kill participation crosses (zone-colored)
        float gHalf = Full ? 3.8f : 3.2f;
        foreach (JunglePathPoint p in PathMap.GankPoints)
        {
            var (lx, ly) = JungleCampCatalog.ToMapImage(p.X, p.Y, box.Width, box.Height);
            DrawCross(dc, box.Left + (float)lx, box.Top + (float)ly, gHalf, ZoneColor(p.Zone, 235), 1.5f);
        }
    }

    private static string PctStyle(double x, double y)
    {
        double left = Math.Clamp(x / StructuresMap.Map11MaxX * 100.0, 4.0, 96.0);
        double top = Math.Clamp((StructuresMap.Map11MaxY - y) / StructuresMap.Map11MaxY * 100.0, 4.0, 96.0);
        return string.Create(CultureInfo.InvariantCulture, $"left:{left:F2}%;top:{top:F2}%;");
    }

    private static string PctText(double ratio) =>
        $"{Math.Round(Math.Clamp(ratio, 0, 1) * 100.0):0}%";

    protected override Node Build()
    {
        int pv = HashCode.Combine(
            HashCode.Combine(PathMap.Games, PathMap.ChampionId, Full, PathMap.Level3, PathMap.Level4),
            HashCode.Combine(PathMap.MinutePoints.Count, PathMap.GankPoints.Count, PathMap.Level3Points.Count, PathMap.Level4Points.Count),
            HashCode.Combine(PathMap.Camps.BlueOwn.Total, PathMap.Camps.BlueInvade.Total, PathMap.Camps.RedOwn.Total, PathMap.Camps.RedInvade.Total));

        // Build crisp DOM overlays for half-court corner labels + camp short-name chips
        var overlays = new List<Node>
        {
            new DrawingSurface(OnDraw)
            {
                Key = "jr-surface",
                Class = "w-full h-full",
                ClipToBounds = true,
                PaintVersion = pv
            },
            new Div
            {
                Key = "jr-side-blue",
                Class = "lol-jungle-side-label lol-jungle-side-blue",
                Children = [new Text("蓝方半区")]
            },
            new Div
            {
                Key = "jr-side-red",
                Class = "lol-jungle-side-label lol-jungle-side-red",
                Children = [new Text("红方半区")]
            }
        };

        foreach (JungleCampSpot spot in JungleCampCatalog.Spots)
        {
            var (own, invade) = JungleCampCatalog.ClearCountsAt(PathMap.Camps, spot.Team, spot.Camp);
            if (own + invade <= 0) continue;
            overlays.Add(new Div
            {
                Key = $"jr-chip-{spot.Team}-{spot.Camp}",
                Class = invade > 0 ? "lol-jungle-camp-chip lol-jungle-camp-chip-invade" : "lol-jungle-camp-chip",
                Style = PctStyle(spot.X, spot.Y),
                Children = [new Text(ShortCampName(spot))]
            });
        }

        var mapStage = new Div
        {
            Class = Full ? "lol-jungle-surface-full lol-jungle-stage" : "lol-jungle-surface-inline lol-jungle-stage",
            Children = new NodeList(overlays)
        };

        // Build clear-text summaries
        var clearLines = new List<(string Key, string Label, string Text, bool Invade)>();
        if (PathMap.Camps.BlueOwn.Total > 0)
            clearLines.Add(("bo", "蓝方常规", JungleCampCatalog.DescribeCamps(PathMap.Camps.BlueOwn, 2), false));
        if (PathMap.Camps.BlueInvade.Total > 0)
            clearLines.Add(("bi", "蓝方入侵", JungleCampCatalog.DescribeCamps(PathMap.Camps.BlueInvade, 2), true));
        if (PathMap.Camps.RedOwn.Total > 0)
            clearLines.Add(("ro", "红方常规", JungleCampCatalog.DescribeCamps(PathMap.Camps.RedOwn, 2), false));
        if (PathMap.Camps.RedInvade.Total > 0)
            clearLines.Add(("ri", "红方入侵", JungleCampCatalog.DescribeCamps(PathMap.Camps.RedInvade, 2), true));

        var legendStrip = new Div
        {
            Class = "lol-jungle-legend",
            Children =
            [
                new Div { Key = "lg-min", Class = "lol-jungle-legend-item", Children = [new Div { Class = "lol-jungle-dot-swatch" }, new Text("每分钟") { Class = "lol-caption" }] },
                new Div { Key = "lg-l3", Class = "lol-jungle-legend-item", Children = [new Text("×") { Class = "lol-jungle-cross-l3" }, new Text("3级") { Class = "lol-caption" }] },
                new Div { Key = "lg-l4", Class = "lol-jungle-legend-item", Children = [new Text("×") { Class = "lol-jungle-cross-l4" }, new Text("4级") { Class = "lol-caption" }] },
                new Div { Key = "lg-g", Class = "lol-jungle-legend-item", Children = [new Text("×") { Class = "lol-jungle-cross-gank" }, new Text("参战") { Class = "lol-caption" }] },
                new Div { Key = "lg-own", Class = "lol-jungle-legend-item", Children = [new Div { Class = "lol-jungle-camp-swatch" }, new Text("常规") { Class = "lol-caption" }] },
                new Div { Key = "lg-inv", Class = "lol-jungle-legend-item", Children = [new Div { Class = "lol-jungle-camp-swatch lol-jungle-camp-swatch-invade" }, new Text("入侵") { Class = "lol-caption" }] }
            ]
        };

        int games = Math.Max(0, PathMap.Games);
        double l3Ratio = games > 0 ? PathMap.Level3 / (double)games : 0;
        double l4Ratio = games > 0 ? PathMap.Level4 / (double)games : 0;

        if (!Full)
        {
            string briefClear = clearLines.Count > 0
                ? string.Join(" · ", clearLines.Take(2).Select(c => $"{c.Label}: {c.Text}"))
                : "首清样本不足";

            return new Div
            {
                Class = "lol-jungle-wrap-inline",
                Children =
                [
                    mapStage,
                    legendStrip,
                    new Text(briefClear) { Class = "lol-jungle-brief-text" },
                    new Div
                    {
                        Class = "lol-jungle-footer",
                        Children =
                        [
                            new Text($"L3 {PathMap.Level3}") { Class = "lol-jungle-stat-l3 lol-mono" },
                            new Text($"L4 {PathMap.Level4}") { Class = "lol-jungle-stat-l4 lol-mono" },
                            new Text($"上 {PctText(PathMap.Zone.Top)}") { Class = "lol-caption lol-mono" },
                            new Text($"中 {PctText(PathMap.Zone.Mid)}") { Class = "lol-caption lol-mono" },
                            new Text($"下 {PctText(PathMap.Zone.Bot)}") { Class = "lol-caption lol-mono" }
                        ]
                    }
                ]
            };
        }

        // Full side-panel layout (for PlayerDetailDrawer)
        var zoneRows = new (string Key, string Label, double Ratio, string ColorVar)[]
        {
            ("top", "上路", PathMap.Zone.Top, "var(--lol-red)"),
            ("mid", "中路", PathMap.Zone.Mid, "var(--lol-amber)"),
            ("bot", "下路", PathMap.Zone.Bot, "var(--lol-blue)")
        };

        var zoneNodes = zoneRows.Select(z => new Div
        {
            Key = $"jz-{z.Key}",
            Class = "lol-jungle-zone-row",
            Children =
            [
                new Text(z.Label) { Class = "lol-caption w-8" },
                new Div
                {
                    Class = "lol-jungle-zone-track",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-jungle-zone-fill",
                            Style = string.Create(CultureInfo.InvariantCulture, $"width:{Math.Clamp(z.Ratio, 0, 1) * 100.0:F1}%;background:{z.ColorVar};")
                        }
                    ]
                },
                new Text(PctText(z.Ratio)) { Class = "lol-caption lol-mono w-9 text-right" }
            ]
        }).Cast<Node>().ToList();

        var clearNodes = clearLines.Count > 0
            ? clearLines.Select(c => new Div
            {
                Key = $"jc-{c.Key}",
                Class = "lol-row-between gap-2",
                Children =
                [
                    new Text(c.Label) { Class = c.Invade ? "lol-amber text-xs lol-nowrap" : "lol-caption lol-nowrap" },
                    new Text(c.Text) { Class = "lol-caption lol-mono lol-truncate" }
                ]
            }).Cast<Node>().ToList()
            : [new Text("暂无首清营地样本") { Class = "lol-caption" }];

        var sidePanel = new Div
        {
            Class = "lol-jungle-side-panel",
            Children =
            [
                legendStrip,
                new Div
                {
                    Class = "lol-jungle-section",
                    Children = [new Text("分区权重") { Class = "lol-h3" }, ..zoneNodes]
                },
                new Div
                {
                    Class = "lol-jungle-section",
                    Children = [new Text("首清营地") { Class = "lol-h3" }, ..clearNodes]
                },
                new Div
                {
                    Class = "lol-jungle-section",
                    Children =
                    [
                        new Text($"前期抓人（{games} 场样本 · 蓝 {PathMap.BlueGames} / 红 {PathMap.RedGames}）") { Class = "lol-h3" },
                        new Div
                        {
                            Class = "lol-row-wrap",
                            Children =
                            [
                                new Div { Class = "lol-pill", Children = [new Text($"3级抓 {PathMap.Level3} 场 · {PctText(l3Ratio)}") { Class = "lol-jungle-stat-l3 lol-mono" }] },
                                new Div { Class = "lol-pill", Children = [new Text($"4级抓 {PathMap.Level4} 场 · {PctText(l4Ratio)}") { Class = "lol-jungle-stat-l4 lol-mono" }] },
                                new Div { Class = "lol-pill", Children = [new Text($"打点 {PathMap.GankPoints.Count} · 轨迹 {PathMap.MinutePoints.Count}") { Class = "lol-caption lol-mono" }] }
                            ]
                        }
                    ]
                }
            ]
        };

        return new Div
        {
            Class = "lol-jungle-wrap-full",
            Children = [mapStage, sidePanel]
        };
    }
}

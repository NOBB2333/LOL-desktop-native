using System.Globalization;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Graphics.Text;
using AwAUI.Text;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Core.Logic.Matches;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Interactive GPU win-probability chart with three switchable views:
/// - "curve": smooth 0%–100% area chart split at the 50% equilibrium line
/// - "dual": win-probability backdrop overlaid with normalized team gold diff
/// - "momentum": per-minute win-probability swing bars centered at 0%
/// Includes Y/X axis labels, numbered turning-point pins, hover readout strip,
/// playhead cursor, and pointer-captured drag-to-scrub synced to the timeline.
/// </summary>
public sealed partial class WinProbChartLeaf : Component
{
    public MatchTimeline Timeline { get; set; } = null!;
    public IReadOnlyList<WinProbPoint> Curve { get; set; } = [];
    public IReadOnlyList<TurningPoint> TurningPoints { get; set; } = [];
    public string Mode { get; set; } = "curve";
    public double? SeekSeconds { get; set; }
    public bool IsDark { get; set; }
    public Action<double>? OnSeek { get; set; }

    protected override bool PropsEqual(Component other) => other is WinProbChartLeaf o
        && ReferenceEquals(Timeline, o.Timeline)
        && ReferenceEquals(Curve, o.Curve)
        && ReferenceEquals(TurningPoints, o.TurningPoints)
        && string.Equals(Mode, o.Mode, StringComparison.Ordinal)
        && Nullable.Equals(SeekSeconds, o.SeekSeconds)
        && IsDark == o.IsDark;

    protected override void AdoptProps(Component other)
    {
        var o = (WinProbChartLeaf)other;
        Timeline = o.Timeline;
        Curve = o.Curve;
        TurningPoints = o.TurningPoints;
        Mode = o.Mode;
        SeekSeconds = o.SeekSeconds;
        IsDark = o.IsDark;
        OnSeek = o.OnSeek;
    }

    private readonly Ref<Element> _surfaceRef = new();
    private readonly State<int?> _hoverIndex = new((int?)null);
    private bool _dragging;

    private sealed record CachedRun(bool Positive, Point[] Points);

    private IReadOnlyList<WinProbPoint>? _cachedCurve;
    private float _cachedLeft = float.NaN;
    private float _cachedTop = float.NaN;
    private float _cachedWidth = float.NaN;
    private float _cachedHeight = float.NaN;
    private CachedRun[] _cachedRuns = [];
    private Point[] _cachedGoldLine = [];
    private double _cachedMaxAbsGold = 1000.0;

    private static List<SignPoint> SmoothCatmullRom(IReadOnlyList<SignPoint> raw, double minY, double maxY)
    {
        if (raw.Count < 3) return [.. raw];
        var result = new List<SignPoint>((raw.Count - 1) * 4 + 1);
        for (int i = 0; i < raw.Count - 1; i++)
        {
            SignPoint p0 = i > 0 ? raw[i - 1] : raw[i];
            SignPoint p1 = raw[i];
            SignPoint p2 = raw[i + 1];
            SignPoint p3 = i + 2 < raw.Count ? raw[i + 2] : raw[i + 1];

            result.Add(p1);
            const int steps = 4;
            for (int s = 1; s < steps; s++)
            {
                double t = s / (double)steps;
                double t2 = t * t;
                double t3 = t2 * t;
                // Strictly monotone-ish X interpolation avoids loops.
                double x = p1.X + (p2.X - p1.X) * t;
                double y = 0.5 * (
                    (2.0 * p1.Y)
                    + (-p0.Y + p2.Y) * t
                    + (2.0 * p0.Y - 5.0 * p1.Y + 4.0 * p2.Y - p3.Y) * t2
                    + (-p0.Y + 3.0 * p1.Y - 3.0 * p2.Y + p3.Y) * t3);
                y = Math.Clamp(y, minY, maxY);
                result.Add(new SignPoint(x, y));
            }
        }
        result.Add(raw[^1]);
        return result;
    }

    private void EnsureGeometry(Rect plot, float midY)
    {
        if (ReferenceEquals(_cachedCurve, Curve)
            && Math.Abs(_cachedLeft - plot.Left) < 0.01f
            && Math.Abs(_cachedTop - plot.Top) < 0.01f
            && Math.Abs(_cachedWidth - plot.Width) < 0.01f
            && Math.Abs(_cachedHeight - plot.Height) < 0.01f)
            return;

        _cachedCurve = Curve;
        _cachedLeft = plot.Left;
        _cachedTop = plot.Top;
        _cachedWidth = plot.Width;
        _cachedHeight = plot.Height;

        if (Curve.Count < 2)
        {
            _cachedRuns = [];
            _cachedGoldLine = [];
            _cachedMaxAbsGold = 1000.0;
            return;
        }

        int minMin = Math.Min(0, Curve[0].Minute);
        int maxMin = Math.Max(minMin + 1, Curve[^1].Minute);
        double minSpan = maxMin - minMin;

        var rawPts = new List<SignPoint>(Curve.Count + 1);
        if (Curve[0].Minute > 0)
            rawPts.Add(new SignPoint(plot.Left, midY));

        double maxAbsGold = 1000.0;
        for (int i = 0; i < Curve.Count; i++)
        {
            WinProbPoint pt = Curve[i];
            double rx = (pt.Minute - minMin) / minSpan;
            double x = plot.Left + Math.Clamp(rx, 0.0, 1.0) * plot.Width;
            double y = plot.Top + (1.0 - Math.Clamp(pt.BlueWinProb, 0.0, 1.0)) * plot.Height;
            rawPts.Add(new SignPoint(x, y));
            double absG = Math.Abs(pt.GoldDiff);
            if (absG > maxAbsGold) maxAbsGold = absG;
        }

        var smooth = SmoothCatmullRom(rawPts, plot.Top, plot.Bottom);
        var split = TimelineEngine.SplitBySign(smooth, midY);
        var runs = new List<CachedRun>(split.Count);
        for (int i = 0; i < split.Count; i++)
        {
            SignRun run = split[i];
            if (run.Points.Count < 2) continue;
            var arr = new Point[run.Points.Count];
            for (int j = 0; j < run.Points.Count; j++)
                arr[j] = new Point((float)run.Points[j].X, (float)run.Points[j].Y);
            runs.Add(new CachedRun(run.Positive, arr));
        }
        _cachedRuns = runs.ToArray();

        _cachedMaxAbsGold = maxAbsGold;
        var goldPts = new List<Point>(Curve.Count + 1);
        if (Curve[0].Minute > 0)
            goldPts.Add(new Point(plot.Left, midY));
        for (int i = 0; i < Curve.Count; i++)
        {
            WinProbPoint pt = Curve[i];
            double rx = (pt.Minute - minMin) / minSpan;
            float x = plot.Left + (float)Math.Clamp(rx, 0.0, 1.0) * plot.Width;
            float y = midY - (float)Math.Clamp(pt.GoldDiff / maxAbsGold, -1.0, 1.0) * (plot.Height * 0.46f);
            goldPts.Add(new Point(x, y));
        }
        _cachedGoldLine = goldPts.ToArray();
    }

    private static double ResolveMinuteRatio(float localX, float width)
    {
        const float padLeft = 42f;
        const float padRight = 14f;
        float plotW = Math.Max(20f, width - padLeft - padRight);
        return Math.Clamp((localX - padLeft) / plotW, 0.0, 1.0);
    }

    private void OnDraw(DrawingSurfacePaintContext ctx)
    {
        Rect box = ctx.ContentBox;
        if (box.Width < 80 || box.Height < 60) return;
        DrawingContext dc = ctx.DrawingContext;

        const float padLeft = 42f;
        const float padRight = 14f;
        const float padTop = 14f;
        const float padBottom = 24f;

        var plot = new Rect(
            box.Left + padLeft,
            box.Top + padTop,
            Math.Max(20f, box.Width - padLeft - padRight),
            Math.Max(20f, box.Height - padTop - padBottom));

        float midY = plot.Top + plot.Height * 0.5f;
        string mode = string.IsNullOrWhiteSpace(Mode) ? "curve" : Mode;
        bool isMomentum = mode == "momentum";
        bool isDual = mode == "dual";

        // Background & subtle side territory bands
        Color cardBg = IsDark ? Color.FromRgba(24, 28, 36, 255) : Color.FromRgba(250, 251, 253, 255);
        Color blueTint = IsDark ? Color.FromRgba(59, 130, 246, 16) : Color.FromRgba(37, 99, 235, 11);
        Color redTint = IsDark ? Color.FromRgba(239, 68, 68, 16) : Color.FromRgba(220, 38, 38, 11);
        Color grid = IsDark ? Color.FromRgba(148, 163, 184, 38) : Color.FromRgba(100, 116, 139, 42);
        Color axisMid = IsDark ? Color.FromRgba(148, 163, 184, 135) : Color.FromRgba(100, 116, 139, 135);
        Color labelMuted = IsDark ? Color.FromRgba(148, 163, 184, 220) : Color.FromRgba(71, 85, 105, 225);
        Color border = IsDark ? Color.FromRgba(148, 163, 184, 48) : Color.FromRgba(148, 163, 184, 72);

        var outerRr = new RoundRect(box, 8f);
        dc.FillRoundRect(in outerRr, cardBg);
        dc.Save();
        dc.ClipRoundRect(in outerRr, antiAlias: true);

        dc.FillRect(new Rect(plot.Left, plot.Top, plot.Width, plot.Height * 0.5f), blueTint);
        dc.FillRect(new Rect(plot.Left, midY, plot.Width, plot.Height * 0.5f), redTint);

        // Text helper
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

        if (Curve.Count < 2)
        {
            dc.Restore();
            return;
        }

        int minMin = Math.Min(0, Curve[0].Minute);
        int maxMin = Math.Max(minMin + 1, Curve[^1].Minute);
        double minSpan = maxMin - minMin;
        float MapX(double minute) => plot.Left + (float)Math.Clamp((minute - minMin) / minSpan, 0.0, 1.0) * plot.Width;

        // Horizontal Y-axis grid & labels
        double maxAbsDelta = 0.15;
        if (isMomentum)
        {
            for (int i = 1; i < Curve.Count; i++)
            {
                double d = Math.Abs(Curve[i].BlueWinProb - Curve[i - 1].BlueWinProb);
                if (d > maxAbsDelta) maxAbsDelta = d;
            }
            maxAbsDelta = Math.Ceiling(maxAbsDelta * 20.0) / 20.0; // round up to nearest 5%
            maxAbsDelta = Math.Max(0.15, Math.Min(0.60, maxAbsDelta));
        }

        float[] yFracs = [0f, 0.25f, 0.5f, 0.75f, 1f];
        string[] yLabels = isMomentum
            ? [
                $"+{maxAbsDelta * 100:0}%",
                $"+{maxAbsDelta * 50:0}%",
                "0%",
                $"-{maxAbsDelta * 50:0}%",
                $"-{maxAbsDelta * 100:0}%"
            ]
            : ["100%", "75%", "50%", "25%", "0%"];

        for (int g = 0; g < yFracs.Length; g++)
        {
            float gy = plot.Top + plot.Height * yFracs[g];
            bool isMid = g == 2;
            if (isMid)
            {
                // Crisp dashed equilibrium line at 50% (or 0% for momentum)
                for (float x = plot.Left; x < plot.Right; x += 8f)
                {
                    float x2 = Math.Min(x + 4.5f, plot.Right);
                    dc.DrawLine(new Point(x, gy), new Point(x2, gy), axisMid, new Stroke(1.1f));
                }
            }
            else
            {
                dc.DrawLine(new Point(plot.Left, gy), new Point(plot.Right, gy), grid, new Stroke(1f));
            }
            DrawText(yLabels[g], box.Left + 2f, gy - 6.5f, padLeft - 8f, 10f, isMid ? (IsDark ? Color.FromRgba(226, 232, 240, 235) : Color.FromRgba(30, 41, 59, 235)) : labelMuted,
                isMid ? FontWeight.SemiBold : FontWeight.Normal, TextAlign.Right);
        }

        // Vertical X-axis grid ticks & minute labels
        int stepMin = maxMin <= 14 ? 2 : maxMin <= 26 ? 5 : maxMin <= 42 ? 5 : 10;
        for (int m = 0; m <= maxMin; m += stepMin)
        {
            float gx = MapX(m);
            dc.DrawLine(new Point(gx, plot.Top), new Point(gx, plot.Bottom), grid, new Stroke(0.9f));
            if (gx <= plot.Right - 14f || m == maxMin)
                DrawText($"{m}m", gx - 14f, plot.Bottom + 6f, 28f, 10f, labelMuted, FontWeight.Normal, TextAlign.Center);
        }
        if (maxMin % stepMin >= 2)
        {
            float ex = MapX(maxMin);
            DrawText($"{maxMin}m", ex - 30f, plot.Bottom + 6f, 30f, 10f, labelMuted, FontWeight.Normal, TextAlign.Right);
        }

        Color blueFill = IsDark
            ? Color.FromRgba(96, 165, 250, (byte)(isDual ? 60 : 92))
            : Color.FromRgba(37, 99, 235, (byte)(isDual ? 46 : 74));
        Color blueStroke = IsDark ? Color.FromRgba(96, 165, 250, 245) : Color.FromRgba(37, 99, 235, 245);
        Color redFill = IsDark
            ? Color.FromRgba(248, 113, 113, (byte)(isDual ? 60 : 92))
            : Color.FromRgba(220, 38, 38, (byte)(isDual ? 46 : 74));
        Color redStroke = IsDark ? Color.FromRgba(248, 113, 113, 245) : Color.FromRgba(220, 38, 38, 245);
        Color amber = IsDark ? Color.FromRgba(251, 191, 36, 255) : Color.FromRgba(217, 119, 6, 255);
        Color goldStroke = IsDark ? Color.FromRgba(250, 204, 21, 230) : Color.FromRgba(180, 120, 8, 235);
        Color ringBg = IsDark ? Color.FromRgba(15, 23, 42, 245) : Color.FromRgba(255, 255, 255, 250);

        var turnIndexByMinute = new Dictionary<int, int>();
        for (int t = 0; t < TurningPoints.Count; t++)
            turnIndexByMinute.TryAdd(TurningPoints[t].Minute, t);

        if (isMomentum)
        {
            float slotW = plot.Width / Math.Max(1f, (float)minSpan);
            float barW = Math.Clamp(slotW * 0.72f, 4f, 18f);
            float halfH = plot.Height * 0.5f - 2f;

            for (int i = 1; i < Curve.Count; i++)
            {
                double delta = Curve[i].BlueWinProb - Curve[i - 1].BlueWinProb;
                float bx = MapX(Curve[i].Minute);
                float bh = (float)Math.Clamp(Math.Abs(delta) / maxAbsDelta * halfH, 2.0, halfH);
                bool up = delta >= 0;
                float topY = up ? midY - bh : midY;
                bool isTurn = turnIndexByMinute.TryGetValue(Curve[i].Minute, out int tIdx);
                var barRect = new Rect(bx - barW * 0.5f, topY, barW, bh);
                var barRr = new RoundRect(barRect, Math.Min(3f, barW * 0.35f));

                Color fill = up ? blueStroke : redStroke;
                if (_hoverIndex.Peek() == i)
                    fill = up ? Color.FromRgba(59, 130, 246, 255) : Color.FromRgba(239, 68, 68, 255);
                dc.FillRoundRect(in barRr, fill);
                if (isTurn)
                {
                    dc.StrokeRoundRect(in barRr, amber, new Stroke(1.6f));
                    float badgeY = up ? Math.Max(plot.Top + 8f, topY - 9f) : Math.Min(plot.Bottom - 8f, topY + bh + 9f);
                    var bc = new Point(bx, badgeY);
                    dc.FillCircle(bc, 7.5f, amber);
                    DrawText((tIdx + 1).ToString(CultureInfo.InvariantCulture), bx - 7.5f, badgeY - 6f, 15f, 9.5f,
                        Color.FromRgba(24, 24, 27, 255), FontWeight.Bold, TextAlign.Center);
                }
            }
        }
        else
        {
            EnsureGeometry(plot, midY);

            // Split-at-50% filled area chart
            for (int i = 0; i < _cachedRuns.Length; i++)
            {
                CachedRun run = _cachedRuns[i];
                dc.FillArea(run.Points, midY, new Paint(run.Positive ? blueFill : redFill), smooth: false);
                dc.DrawPolyline(run.Points, new Paint(run.Positive ? blueStroke : redStroke), new Stroke(isDual ? 1.8f : 2.1f));
            }

            // Optional gold-diff overlay polyline in dual mode
            if (isDual && _cachedGoldLine.Length >= 2)
            {
                dc.DrawPolyline(_cachedGoldLine, new Paint(goldStroke), new Stroke(1.8f));
                // Right-side gold axis labels (subtle, inside plot edge)
                string topGold = $"+{_cachedMaxAbsGold / 1000.0:0.0}k";
                string botGold = $"-{_cachedMaxAbsGold / 1000.0:0.0}k";
                DrawText(topGold, plot.Right - 46f, plot.Top + 2f, 44f, 9.5f, goldStroke, FontWeight.SemiBold, TextAlign.Right);
                DrawText(botGold, plot.Right - 46f, plot.Bottom - 13f, 44f, 9.5f, goldStroke, FontWeight.SemiBold, TextAlign.Right);
            }

            // Subtle start & end dots
            WinProbPoint endPt = Curve[^1];
            var endPos = new Point(MapX(endPt.Minute), plot.Top + (float)(1.0 - Math.Clamp(endPt.BlueWinProb, 0.0, 1.0)) * plot.Height);
            dc.FillCircle(endPos, 4.2f, ringBg);
            dc.FillCircle(endPos, 2.8f, endPt.BlueWinProb >= 0.5 ? blueStroke : redStroke);

            // Numbered turning-point pins directly on the curve
            for (int t = 0; t < TurningPoints.Count; t++)
            {
                TurningPoint tp = TurningPoints[t];
                WinProbPoint? match = Curve.FirstOrDefault(c => c.Minute == tp.Minute);
                if (match is null) continue;
                float tx = MapX(match.Minute);
                float ty = plot.Top + (float)(1.0 - Math.Clamp(match.BlueWinProb, 0.0, 1.0)) * plot.Height;
                var center = new Point(tx, ty);
                Color pinFill = tp.DeltaBlue >= 0 ? blueStroke : redStroke;
                dc.FillCircle(center, 9f, ringBg);
                dc.FillCircle(center, 7.6f, pinFill);
                var prr = new RoundRect(new Rect(tx - 8f, ty - 8f, 16f, 16f), 8f);
                dc.StrokeRoundRect(in prr, amber, new Stroke(1.3f));
                DrawText((t + 1).ToString(CultureInfo.InvariantCulture), tx - 7f, ty - 6f, 14f, 9.5f,
                    Color.FromRgba(255, 255, 255, 255), FontWeight.Bold, TextAlign.Center);
            }
        }

        // Playhead vertical line synced with SeekSeconds
        if (SeekSeconds is { } seekSec && seekSec >= 0)
        {
            double seekMin = seekSec / 60.0;
            float sx = MapX(seekMin);
            dc.DrawLine(new Point(sx, plot.Top), new Point(sx, plot.Bottom), amber, new Stroke(1.6f));
            dc.FillCircle(new Point(sx, plot.Top + 3f), 3.2f, amber);
        }

        // Hover crosshair & dot
        if (_hoverIndex.Peek() is { } hi && hi >= 0 && hi < Curve.Count)
        {
            WinProbPoint hp = Curve[hi];
            float hx = MapX(hp.Minute);
            Color crossCol = IsDark ? Color.FromRgba(248, 250, 252, 130) : Color.FromRgba(15, 23, 42, 110);
            dc.DrawLine(new Point(hx, plot.Top), new Point(hx, plot.Bottom), crossCol, new Stroke(1f));
            if (!isMomentum)
            {
                float hy = plot.Top + (float)(1.0 - Math.Clamp(hp.BlueWinProb, 0.0, 1.0)) * plot.Height;
                dc.FillCircle(new Point(hx, hy), 5.5f, ringBg);
                dc.FillCircle(new Point(hx, hy), 3.8f, hp.BlueWinProb >= 0.5 ? blueStroke : redStroke);
            }
        }

        dc.Restore();
        dc.StrokeRoundRect(in outerRr, border, new Stroke(1f));
    }

    private void SeekAt(PointerEvent e)
    {
        if (_surfaceRef.Current is not { } el || Curve.Count == 0) return;
        Rect bounds = el.GetBoundingClientRect();
        double ratio = ResolveMinuteRatio(e.Position.X - bounds.Left, bounds.Width);
        int minMin = Math.Min(0, Curve[0].Minute);
        int maxMin = Math.Max(minMin + 1, Curve[^1].Minute);
        double minute = minMin + ratio * (maxMin - minMin);
        OnSeek?.Invoke(Math.Max(0, minute * 60.0));
    }

    private void UpdateHover(PointerEvent e)
    {
        if (_surfaceRef.Current is not { } el || Curve.Count == 0) return;
        Rect bounds = el.GetBoundingClientRect();
        double ratio = ResolveMinuteRatio(e.Position.X - bounds.Left, bounds.Width);
        int minMin = Math.Min(0, Curve[0].Minute);
        int maxMin = Math.Max(minMin + 1, Curve[^1].Minute);
        double targetMin = minMin + ratio * (maxMin - minMin);

        int bestIdx = 0;
        double bestDist = double.MaxValue;
        for (int i = 0; i < Curve.Count; i++)
        {
            double dist = Math.Abs(Curve[i].Minute - targetMin);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestIdx = i;
            }
        }
        if (_hoverIndex.Peek() != bestIdx)
            _hoverIndex.Value = bestIdx;
    }

    private Node BuildReadout(int? hoverIdx)
    {
        if (Curve.Count == 0) return new Div();
        int idx;
        bool isHovered = false;
        if (hoverIdx is { } h && h >= 0 && h < Curve.Count)
        {
            idx = h;
            isHovered = true;
        }
        else if (SeekSeconds is { } seek)
        {
            double seekMin = seek / 60.0;
            idx = 0;
            double best = double.MaxValue;
            for (int i = 0; i < Curve.Count; i++)
            {
                double d = Math.Abs(Curve[i].Minute - seekMin);
                if (d < best) { best = d; idx = i; }
            }
        }
        else
        {
            idx = Curve.Count - 1;
        }

        WinProbPoint pt = Curve[idx];
        double bluePct = pt.BlueWinProb * 100.0;
        double redPct = 100.0 - bluePct;
        double deltaPts = idx > 0 ? (pt.BlueWinProb - Curve[idx - 1].BlueWinProb) * 100.0 : 0.0;
        string dSign = deltaPts >= 0 ? "+" : "";

        return new Div
        {
            Class = "lol-winprob-readout",
            Children =
            [
                new Div
                {
                    Class = "lol-row-wrap gap-2",
                    Children =
                    [
                        new Text(isHovered ? $"{pt.Minute:D2}:00" : SeekSeconds.HasValue ? $"游标 {pt.Minute:D2}:00" : $"终局 {pt.Minute:D2}:00")
                            { Class = "lol-caption lol-mono font-bold" },
                        new Text($"蓝方 {bluePct:0.0}%")
                            { Class = bluePct >= 50 ? "lol-blue text-xs lol-mono font-bold" : "lol-blue text-xs lol-mono" },
                        new Text($"红方 {redPct:0.0}%")
                            { Class = redPct > 50 ? "lol-red text-xs lol-mono font-bold" : "lol-red text-xs lol-mono" },
                        idx > 0
                            ? new Text($"Δ {dSign}{deltaPts:0.0}%")
                                { Class = deltaPts >= 0 ? "lol-caption lol-mono lol-blue" : "lol-caption lol-mono lol-red" }
                            : new Div()
                    ]
                },
                new Div
                {
                    Class = "lol-row-wrap gap-2",
                    Children =
                    [
                        new Text($"经济 {FormatUtils.SignedGold(pt.GoldDiff)}")
                            { Class = pt.GoldDiff >= 0 ? "lol-caption lol-mono lol-blue" : "lol-caption lol-mono lol-red" },
                        new Text($"经验 {(pt.XpDiff >= 0 ? "+" : "")}{pt.XpDiff / 1000.0:0.0}k") { Class = "lol-caption lol-mono" },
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

    protected override Node Build()
    {
        int? hoverIdx = _hoverIndex.Value;
        int pv = HashCode.Combine(
            Curve.Count,
            TurningPoints.Count,
            Mode,
            IsDark,
            hoverIdx,
            SeekSeconds.HasValue ? Math.Round(SeekSeconds.Value / 5.0) : -1.0);

        return new Div
        {
            Class = "lol-col gap-1.5",
            Children =
            [
                BuildReadout(hoverIdx),
                new DrawingSurface(OnDraw)
                {
                    Ref = _surfaceRef,
                    Class = "lol-winprob-surface",
                    ClipToBounds = true,
                    PaintVersion = pv,
                    OnPointerDown = e =>
                    {
                        if (_surfaceRef.Current is { } el)
                        {
                            _dragging = true;
                            el.SetPointerCapture(e.PointerId);
                            UpdateHover(e);
                            SeekAt(e);
                        }
                    },
                    OnPointerMove = e =>
                    {
                        UpdateHover(e);
                        if (_dragging) SeekAt(e);
                    },
                    OnPointerLeave = _ =>
                    {
                        if (!_dragging) _hoverIndex.Value = null;
                    },
                    OnPointerUp = e =>
                    {
                        if (!_dragging) return;
                        _dragging = false;
                        _surfaceRef.Current?.ReleasePointerCapture(e.PointerId);
                        SeekAt(e);
                    },
                    OnPointerCancel = _ =>
                    {
                        _dragging = false;
                        _surfaceRef.Current?.ReleasePointerCapture(0);
                    }
                }
            ]
        };
    }
}

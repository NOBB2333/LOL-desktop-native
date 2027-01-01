using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Matches;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Interactive GPU gold-difference area chart with blue/red zero-crossing split fill,
/// playhead cursor, and pointer-captured drag-to-scrub synced to the timeline slider.
/// </summary>
public sealed partial class GoldDiffChartLeaf : Component
{
    public MatchTimeline Timeline { get; set; } = null!;
    public double Seconds { get; set; }
    public bool IsDark { get; set; }
    public Action<double>? OnSeek { get; set; }

    protected override bool PropsEqual(Component other) => other is GoldDiffChartLeaf o
        && ReferenceEquals(Timeline, o.Timeline)
        && Math.Abs(Seconds - o.Seconds) < 0.05
        && IsDark == o.IsDark;

    protected override void AdoptProps(Component other)
    {
        var o = (GoldDiffChartLeaf)other;
        Timeline = o.Timeline;
        Seconds = o.Seconds;
        IsDark = o.IsDark;
        OnSeek = o.OnSeek;
    }

    private readonly Ref<Element> _surfaceRef = new();
    private bool _dragging;

    private sealed record CachedRun(bool Positive, Point[] Points);

    private MatchTimeline? _cachedTimeline;
    private int _cachedFrameCount;
    private float _cachedLeft = float.NaN;
    private float _cachedTop = float.NaN;
    private float _cachedWidth = float.NaN;
    private float _cachedHeight = float.NaN;
    private CachedRun[] _cachedRuns = [];

    private void EnsureRuns(Rect box, float midY)
    {
        var frames = Timeline.Frames;
        if (ReferenceEquals(_cachedTimeline, Timeline)
            && _cachedFrameCount == frames.Count
            && Math.Abs(_cachedLeft - box.Left) < 0.01f
            && Math.Abs(_cachedTop - box.Top) < 0.01f
            && Math.Abs(_cachedWidth - box.Width) < 0.01f
            && Math.Abs(_cachedHeight - box.Height) < 0.01f)
            return;

        _cachedTimeline = Timeline;
        _cachedFrameCount = frames.Count;
        _cachedLeft = box.Left;
        _cachedTop = box.Top;
        _cachedWidth = box.Width;
        _cachedHeight = box.Height;

        if (frames.Count < 2 || Timeline.DurationSeconds <= 0)
        {
            _cachedRuns = [];
            return;
        }

        double maxAbs = 1000.0;
        for (int i = 0; i < frames.Count; i++)
        {
            double abs = Math.Abs(frames[i].GoldDiff);
            if (abs > maxAbs) maxAbs = abs;
        }

        float amp = Math.Max(4f, box.Height * 0.5f - 6f);
        var pts = new List<SignPoint>(frames.Count + 1) { new(box.Left, midY) };
        for (int i = 0; i < frames.Count; i++)
        {
            MatchTimelineFrame f = frames[i];
            double x = box.Left + Math.Clamp(f.Minute * 60.0 / Timeline.DurationSeconds, 0, 1) * box.Width;
            double y = midY - Math.Clamp(f.GoldDiff / maxAbs, -1, 1) * amp;
            pts.Add(new SignPoint(x, y));
        }

        var split = TimelineEngine.SplitBySign(pts, midY);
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
    }

    private void OnDraw(DrawingSurfacePaintContext ctx)
    {
        Rect box = ctx.ContentBox;
        if (box.Width < 10 || box.Height < 10) return;
        DrawingContext dc = ctx.DrawingContext;

        Color bg = IsDark ? Color.FromRgba(30, 34, 42, 255) : Color.FromRgba(246, 248, 250, 255);
        Color grid = IsDark ? Color.FromRgba(148, 163, 184, 52) : Color.FromRgba(100, 116, 139, 55);
        dc.FillRect(box, bg);

        float midY = box.Top + box.Height * 0.5f;
        dc.DrawLine(new Point(box.Left, midY), new Point(box.Right, midY), grid, new Stroke(1f));

        if (Timeline.Frames.Count < 2 || Timeline.DurationSeconds <= 0) return;

        EnsureRuns(box, midY);

        Color blueFill = IsDark ? Color.FromRgba(96, 165, 250, 88) : Color.FromRgba(37, 99, 235, 72);
        Color blueStroke = IsDark ? Color.FromRgba(96, 165, 250, 235) : Color.FromRgba(37, 99, 235, 235);
        Color redFill = IsDark ? Color.FromRgba(248, 113, 113, 88) : Color.FromRgba(220, 38, 38, 72);
        Color redStroke = IsDark ? Color.FromRgba(248, 113, 113, 235) : Color.FromRgba(220, 38, 38, 235);

        for (int i = 0; i < _cachedRuns.Length; i++)
        {
            CachedRun run = _cachedRuns[i];
            dc.FillArea(run.Points, midY, new Paint(run.Positive ? blueFill : redFill), smooth: false);
            dc.DrawPolyline(run.Points, new Paint(run.Positive ? blueStroke : redStroke), new Stroke(1.6f));
        }

        // Playhead vertical line
        float px = box.Left + (float)Math.Clamp(Seconds / Timeline.DurationSeconds, 0, 1) * box.Width;
        Color needle = IsDark ? Color.FromRgba(251, 191, 36, 255) : Color.FromRgba(217, 119, 6, 255);
        dc.FillRect(new Rect(Math.Clamp(px - 1f, box.Left, box.Right - 2f), box.Top, 2f, box.Height), needle);
    }

    private void Scrub(PointerEvent e)
    {
        if (_surfaceRef.Current is not { } el || Timeline.DurationSeconds <= 0) return;
        Rect bounds = el.GetBoundingClientRect();
        if (bounds.Width <= 2) return;
        double ratio = Math.Clamp((e.Position.X - bounds.Left) / bounds.Width, 0, 1);
        OnSeek?.Invoke(ratio * Timeline.DurationSeconds);
    }

    protected override Node Build()
    {
        int pv = HashCode.Combine(Math.Round(Seconds * 2), IsDark, Timeline.Frames.Count);
        return new DrawingSurface(OnDraw)
        {
            Ref = _surfaceRef,
            Class = "lol-spark-surface",
            ClipToBounds = true,
            PaintVersion = pv,
            OnPointerDown = e =>
            {
                if (_surfaceRef.Current is { } el)
                {
                    _dragging = true;
                    el.SetPointerCapture(e.PointerId);
                    Scrub(e);
                }
            },
            OnPointerMove = e => { if (_dragging) Scrub(e); },
            OnPointerUp = e =>
            {
                if (!_dragging) return;
                _dragging = false;
                _surfaceRef.Current?.ReleasePointerCapture(e.PointerId);
                Scrub(e);
            },
            OnPointerCancel = _ =>
            {
                _dragging = false;
                _surfaceRef.Current?.ReleasePointerCapture(0);
            }
        };
    }
}

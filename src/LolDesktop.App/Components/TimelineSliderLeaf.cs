using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Matches;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Interactive GPU timeline scrubber honoring the 3-shape event marker invariant:
/// - Kills: thin vertical tick (2×12)
/// - Elite monsters (Dragon/Baron/Herald): solid amber rotated diamond (7×7)
/// - Towers/Inhibitors: hollow circle ring (8×8)
/// Plus highlighted teamfight segments and playhead needle.
/// </summary>
public sealed partial class TimelineSliderLeaf : Component
{
    public MatchTimeline Timeline { get; set; } = null!;
    public IReadOnlyList<TeamfightSummary> Fights { get; set; } = [];
    public double Seconds { get; set; }
    public int? SelectedFightIndex { get; set; }
    public bool IsDark { get; set; }
    public Action<double>? OnSeek { get; set; }

    protected override bool PropsEqual(Component other) => other is TimelineSliderLeaf o
        && ReferenceEquals(Timeline, o.Timeline)
        && ReferenceEquals(Fights, o.Fights)
        && Math.Abs(Seconds - o.Seconds) < 0.05
        && SelectedFightIndex == o.SelectedFightIndex
        && IsDark == o.IsDark;

    protected override void AdoptProps(Component other)
    {
        var o = (TimelineSliderLeaf)other;
        Timeline = o.Timeline;
        Fights = o.Fights;
        Seconds = o.Seconds;
        SelectedFightIndex = o.SelectedFightIndex;
        IsDark = o.IsDark;
        OnSeek = o.OnSeek;
    }

    private readonly Ref<Element> _surfaceRef = new();
    private readonly PathBuilder _diamondBuilder = new();
    private bool _dragging;

    private MatchTimeline? _cachedTimeline;
    private int _cachedEventCount;
    private float _cachedLeft = float.NaN;
    private float _cachedTop = float.NaN;
    private float _cachedWidth = float.NaN;
    private float _cachedHeight = float.NaN;
    private Rect[] _blueKillRects = [];
    private Rect[] _redKillRects = [];
    private Point[] _blueBuildingCenters = [];
    private Point[] _redBuildingCenters = [];
    private VectorPath? _diamondsPath;

    private void EnsureMarkerGeometry(Rect box, float trackY, double dur)
    {
        var events = Timeline.Events;
        if (ReferenceEquals(_cachedTimeline, Timeline)
            && _cachedEventCount == events.Count
            && Math.Abs(_cachedLeft - box.Left) < 0.01f
            && Math.Abs(_cachedTop - box.Top) < 0.01f
            && Math.Abs(_cachedWidth - box.Width) < 0.01f
            && Math.Abs(_cachedHeight - box.Height) < 0.01f)
            return;

        _cachedTimeline = Timeline;
        _cachedEventCount = events.Count;
        _cachedLeft = box.Left;
        _cachedTop = box.Top;
        _cachedWidth = box.Width;
        _cachedHeight = box.Height;

        var blueKills = new List<Rect>();
        var redKills = new List<Rect>();
        var blueBuildings = new List<Point>();
        var redBuildings = new List<Point>();
        int diamondCount = 0;
        _diamondBuilder.Clear();

        for (int i = 0; i < events.Count; i++)
        {
            MatchTimelineEvent ev = events[i];
            float ex = box.Left + (float)Math.Clamp(ev.Seconds / dur, 0, 1) * box.Width;
            bool isBlue = ev.Team == DomainConstants.TeamBlue;

            if (ev.Type == "CHAMPION_KILL")
            {
                var r = new Rect(ex - 1f, trackY - 14f, 2f, 10f);
                if (isBlue) blueKills.Add(r);
                else redKills.Add(r);
            }
            else if (ev.Type == "ELITE_MONSTER_KILL")
            {
                float cy = trackY - 16f;
                _diamondBuilder.MoveTo(ex, cy - 4.5f);
                _diamondBuilder.LineTo(ex + 4.5f, cy);
                _diamondBuilder.LineTo(ex, cy + 4.5f);
                _diamondBuilder.LineTo(ex - 4.5f, cy);
                _diamondBuilder.Close();
                diamondCount++;
            }
            else if (ev.Type == "BUILDING_KILL")
            {
                var center = new Point(ex, trackY - 14f);
                if (isBlue) blueBuildings.Add(center);
                else redBuildings.Add(center);
            }
        }

        _blueKillRects = blueKills.ToArray();
        _redKillRects = redKills.ToArray();
        _blueBuildingCenters = blueBuildings.ToArray();
        _redBuildingCenters = redBuildings.ToArray();
        _diamondsPath = diamondCount > 0 ? _diamondBuilder.ToPath() : null;
    }

    private void OnDraw(DrawingSurfacePaintContext ctx)
    {
        Rect box = ctx.ContentBox;
        if (box.Width < 10 || box.Height < 10) return;
        DrawingContext dc = ctx.DrawingContext;
        double dur = Math.Max(1.0, Timeline.DurationSeconds);

        float trackY = box.Top + box.Height * 0.56f;
        float trackH = 6f;
        var trackRect = new RoundRect(new Rect(box.Left, trackY - trackH * 0.5f, box.Width, trackH), 3f);
        dc.FillRoundRect(in trackRect, IsDark ? Color.FromRgba(71, 85, 105, 160) : Color.FromRgba(203, 213, 225, 220));

        // 1. Fight highlight bands
        for (int i = 0; i < Fights.Count; i++)
        {
            TeamfightSummary f = Fights[i];
            float x0 = box.Left + (float)Math.Clamp(f.StartSeconds / dur, 0, 1) * box.Width;
            float x1 = box.Left + (float)Math.Clamp(f.EndSeconds / dur, 0, 1) * box.Width;
            float w = Math.Max(box.Width * 0.008f, x1 - x0);
            bool active = SelectedFightIndex == f.Index;
            Color band = active
                ? Color.FromRgba(245, 158, 11, 225)
                : f.WinningTeam == DomainConstants.TeamBlue
                    ? Color.FromRgba(59, 130, 246, 150)
                    : Color.FromRgba(239, 68, 68, 150);
            var br = new RoundRect(new Rect(x0, trackY - 7f, w, 14f), 2f);
            dc.FillRoundRect(in br, band);
        }

        // 2. Progress fill
        float ratio = (float)Math.Clamp(Seconds / dur, 0, 1);
        float px = box.Left + ratio * box.Width;
        if (px > box.Left + 1)
        {
            var prog = new RoundRect(new Rect(box.Left, trackY - trackH * 0.5f, px - box.Left, trackH), 3f);
            dc.FillRoundRect(in prog, IsDark ? Color.FromRgba(45, 212, 191, 220) : Color.FromRgba(15, 118, 110, 220));
        }

        // 3. Cached three-shape event markers (zero PathBuilder allocs during scrub)
        EnsureMarkerGeometry(box, trackY, dur);
        Color blueColor = IsDark ? Color.FromRgba(96, 165, 250, 230) : Color.FromRgba(37, 99, 235, 225);
        Color redColor = IsDark ? Color.FromRgba(248, 113, 113, 230) : Color.FromRgba(220, 38, 38, 225);
        Color bgFill = IsDark ? Color.FromRgba(30, 34, 42, 255) : Color.FromRgba(255, 255, 255, 255);

        if (_blueKillRects.Length > 0)
            dc.FillRects(_blueKillRects, new Paint(blueColor));
        if (_redKillRects.Length > 0)
            dc.FillRects(_redKillRects, new Paint(redColor));
        if (_diamondsPath is not null)
            dc.FillPath(_diamondsPath, Color.FromRgba(245, 158, 11, 255));

        if (_blueBuildingCenters.Length > 0)
        {
            dc.FillCircles(_blueBuildingCenters, 4f, new Paint(bgFill));
            var ringStroke = new Stroke(1.6f);
            for (int i = 0; i < _blueBuildingCenters.Length; i++)
            {
                Point c = _blueBuildingCenters[i];
                var rr = new RoundRect(new Rect(c.X - 4f, c.Y - 4f, 8f, 8f), 4f);
                dc.StrokeRoundRect(in rr, blueColor, ringStroke);
            }
        }
        if (_redBuildingCenters.Length > 0)
        {
            dc.FillCircles(_redBuildingCenters, 4f, new Paint(bgFill));
            var ringStroke = new Stroke(1.6f);
            for (int i = 0; i < _redBuildingCenters.Length; i++)
            {
                Point c = _redBuildingCenters[i];
                var rr = new RoundRect(new Rect(c.X - 4f, c.Y - 4f, 8f, 8f), 4f);
                dc.StrokeRoundRect(in rr, redColor, ringStroke);
            }
        }

        // 4. Playhead handle
        var knob = new Point(px, trackY);
        dc.FillCircle(knob, 7f, IsDark ? Color.FromRgba(248, 250, 252, 255) : Color.FromRgba(15, 23, 42, 255));
        dc.FillCircle(knob, 4f, IsDark ? Color.FromRgba(45, 212, 191, 255) : Color.FromRgba(20, 184, 166, 255));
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
        int pv = HashCode.Combine(Math.Round(Seconds * 4), SelectedFightIndex, IsDark, Timeline.Events.Count, Fights.Count);
        return new DrawingSurface(OnDraw)
        {
            Ref = _surfaceRef,
            Class = "lol-timeline-surface",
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

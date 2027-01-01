using System.Globalization;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Matches;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Persistent map11 minimap combining a GPU DrawingSurface with crisp DOM overlays:
/// - 28 Riot structures: solid standing, hollow gray destroyed turrets, and arc-progress respawning inhibitors
/// - Hover trail dots ONLY (never connected with lines)
/// - Smooth eased champion movement (never interpolates toward (0,0)), asynchronously loading champion portraits into UiAssetCache
/// - Dead players frozen at last known position before death + grayscale ring + DOM red respawn countdown seconds pill
/// - Clickable DOM numbered fight pins (1, 2, ... preserving original fight.Index)
/// </summary>
public sealed partial class MinimapSurfaceLeaf : Component
{
    public ILolBackend? Backend { get; set; }
    public MatchTimeline Timeline { get; set; } = null!;
    public IReadOnlyList<TeamfightSummary> Fights { get; set; } = [];
    public double Seconds { get; set; }
    public int? SelectedFightIndex { get; set; }
    public int? HoveredSeatId { get; set; }
    public IReadOnlyDictionary<int, GameRecordingPlayer>? RecordingPlayers { get; set; }
    public Action<int>? OnSelectFight { get; set; }

    protected override bool PropsEqual(Component other) => other is MinimapSurfaceLeaf o
        && ReferenceEquals(Backend, o.Backend)
        && ReferenceEquals(Timeline, o.Timeline)
        && ReferenceEquals(Fights, o.Fights)
        && Math.Abs(Seconds - o.Seconds) < 0.05
        && SelectedFightIndex == o.SelectedFightIndex
        && HoveredSeatId == o.HoveredSeatId
        && ReferenceEquals(RecordingPlayers, o.RecordingPlayers);

    protected override void AdoptProps(Component other)
    {
        var o = (MinimapSurfaceLeaf)other;
        Backend = o.Backend;
        Timeline = o.Timeline;
        Fights = o.Fights;
        Seconds = o.Seconds;
        SelectedFightIndex = o.SelectedFightIndex;
        HoveredSeatId = o.HoveredSeatId;
        RecordingPlayers = o.RecordingPlayers;
        OnSelectFight = o.OnSelectFight;
        TriggerChampionLoads();
    }

    private readonly Ref<Element> _surfaceRef = new();
    private readonly State<int> _bitmapEpoch = new(0);
    private readonly HashSet<string> _requestedKeys = new(StringComparer.Ordinal);
    private readonly MapPoint[] _posBuf = new MapPoint[10];
    private readonly int[] _structDownBuf = new int[StructuresMap.All.Count];
    private readonly List<MapPoint> _trailBuf = new(40);
    private readonly Point[] _arcPts = new Point[17];
    private MatchTimeline? _realSeatsTimeline;
    private MatchTimelineParticipant[] _realSeats = [];
    private MatchTimeline? _posTimeline;
    private double _posSeconds = double.NaN;
    private bool _mounted;

    protected override void OnMount()
    {
        _mounted = true;
        TriggerChampionLoads();
    }

    protected override void OnUnmount() => _mounted = false;

    private MatchTimelineParticipant[] GetRealSeats()
    {
        if (Timeline is null) return [];
        if (!ReferenceEquals(_realSeatsTimeline, Timeline))
        {
            _realSeatsTimeline = Timeline;
            _realSeats = LineupPairing.RealSeats(Timeline.Participants).ToArray();
        }
        return _realSeats;
    }

    private void EnsureAnimatedPositions()
    {
        if (Timeline is null) return;
        if (ReferenceEquals(_posTimeline, Timeline) && Math.Abs(_posSeconds - Seconds) < 1e-6)
            return;
        _posTimeline = Timeline;
        _posSeconds = Seconds;
        TimelineEngine.FillAnimatedPositions(Timeline.Frames, Seconds, _posBuf);
    }

    private void TriggerChampionLoads()
    {
        if (Backend is not { } backend || Timeline is null) return;
        MatchTimelineParticipant[] seats = GetRealSeats();
        for (int i = 0; i < seats.Length; i++)
        {
            MatchTimelineParticipant seat = seats[i];
            if (seat.ChampionId <= 0) continue;
            string key = UiAssetCache.KeyFor("champion", seat.ChampionId);
            if (UiAssetCache.PeekBitmap(key) is not null) continue;
            if (!_requestedKeys.Add(key)) continue;

            int cid = seat.ChampionId;
            _ = Task.Run(async () =>
            {
                ImageSource? loaded = await UiAssetCache.GetOrLoadAsync(backend, "champion", cid).ConfigureAwait(false);
                if (loaded is not null && _mounted)
                    UiDispatcher.Post(() =>
                    {
                        if (_mounted) _bitmapEpoch.Value = _bitmapEpoch.Peek() + 1;
                    });
            });
        }
    }

    private void DrawArcProgress(DrawingContext dc, Point center, float radius, double progress, Color color, float strokeWidth)
    {
        const int maxSegments = 16;
        int segments = Math.Clamp((int)Math.Ceiling(progress * maxSegments), 1, maxSegments);
        double maxAngle = Math.PI * 2.0 * Math.Clamp(progress, 0.0, 1.0);
        for (int i = 0; i <= segments; i++)
        {
            double a = -Math.PI * 0.5 + maxAngle * (i / (double)segments);
            _arcPts[i] = new Point(
                center.X + (float)Math.Cos(a) * radius,
                center.Y + (float)Math.Sin(a) * radius);
        }
        dc.DrawPolyline(_arcPts.AsSpan(0, segments + 1), new Paint(color), new Stroke(strokeWidth));
    }

    private void OnDraw(DrawingSurfacePaintContext ctx)
    {
        Rect box = ctx.ContentBox;
        if (box.Width < 10 || box.Height < 10) return;
        DrawingContext dc = ctx.DrawingContext;

        // 1. Base map11 image
        if (AppIconHelper.Map11Bitmap is { } mapBmp)
            dc.DrawImage(mapBmp, box, ImageSampling.Linear, 1f);
        else
            dc.FillRect(box, Color.FromRgba(24, 34, 44, 255));

        // 2. Structures (22 turrets + 6 inhibitors with distinct respawning arc rings)
        StructuresMap.FillStatesAt(Timeline.Events, Seconds, _structDownBuf);
        var allStructures = StructuresMap.All;
        for (int si = 0; si < allStructures.Count; si++)
        {
            MapStructure structure = allStructures[si];
            int downAt = _structDownBuf[si];
            bool isDown = downAt >= 0;
            var (lx, ly) = StructuresMap.ToImageCoords(structure.X, structure.Y, box.Width, box.Height);
            var pt = new Point(box.Left + (float)lx, box.Top + (float)ly);
            bool isInhib = structure.Tier == "INHIBITOR_BUILDING";
            float r = isInhib ? 5.0f : 3.2f;
            Color teamColor = structure.Team == DomainConstants.TeamBlue
                ? Color.FromRgba(59, 130, 246, 245)
                : Color.FromRgba(239, 68, 68, 245);

            if (isDown)
            {
                dc.FillCircle(pt, r, Color.FromRgba(16, 20, 28, 205));
                var rr = new RoundRect(new Rect(pt.X - r, pt.Y - r, r * 2, r * 2), r);
                if (isInhib)
                {
                    double elapsed = Math.Clamp(Seconds - downAt, 0, StructuresMap.InhibitorRespawnSeconds);
                    double progress = elapsed / StructuresMap.InhibitorRespawnSeconds;
                    dc.StrokeRoundRect(in rr, Color.FromRgba(148, 163, 184, 150), new Stroke(1.3f));
                    DrawArcProgress(dc, pt, r + 0.9f, progress, Color.FromRgba(251, 191, 36, 255), 1.8f);
                    // Inner diamond dot marks respawning inhibitor vs permanently fallen turret
                    dc.FillCircle(pt, 1.5f, Color.FromRgba(251, 191, 36, 220));
                }
                else
                {
                    dc.StrokeRoundRect(in rr, Color.FromRgba(156, 163, 175, 190), new Stroke(1.2f));
                }
            }
            else if (isInhib)
            {
                // Double-ringed standing inhibitor marker
                dc.FillCircle(pt, r, teamColor);
                var outerRr = new RoundRect(new Rect(pt.X - r, pt.Y - r, r * 2, r * 2), r);
                dc.StrokeRoundRect(in outerRr, Color.FromRgba(255, 255, 255, 220), new Stroke(1.2f));
                dc.FillCircle(pt, 1.8f, Color.FromRgba(255, 255, 255, 220));
            }
            else
            {
                dc.FillCircle(pt, r, teamColor);
                var rr = new RoundRect(new Rect(pt.X - r, pt.Y - r, r * 2, r * 2), r);
                dc.StrokeRoundRect(in rr, Color.FromRgba(255, 255, 255, 160), new Stroke(0.8f));
            }
        }

        // 3. Hover trail dots (true per-minute samples ONLY — never connected with lines)
        if (HoveredSeatId is { } hSeat and >= 1 and <= 10)
        {
            TimelineEngine.FillPositionHistory(Timeline.Frames, Seconds, hSeat - 1, _trailBuf);
            for (int i = 0; i < _trailBuf.Count; i++)
            {
                var (lx, ly) = StructuresMap.ToImageCoords(_trailBuf[i].X, _trailBuf[i].Y, box.Width, box.Height);
                byte alpha = (byte)Math.Clamp((int)((0.25 + 0.60 * ((i + 1.0) / Math.Max(1, _trailBuf.Count))) * 255), 40, 240);
                dc.FillCircle(new Point(box.Left + (float)lx, box.Top + (float)ly), 3.0f, Color.FromRgba(250, 204, 21, alpha));
            }
        }

        // 4. Champion tokens (smooth eased positions + freeze when dead)
        EnsureAnimatedPositions();
        MatchTimelineParticipant[] realSeats = GetRealSeats();
        for (int rsi = 0; rsi < realSeats.Length; rsi++)
        {
            MatchTimelineParticipant seat = realSeats[rsi];
            int idx = seat.ParticipantId - 1;
            if (idx < 0 || idx >= 10) continue;

            GameRecordingPlayer? rec = null;
            RecordingPlayers?.TryGetValue(seat.ParticipantId, out rec);
            bool dead = rec?.Dead == true;
            MapPoint pos = TimelineEngine.FreezePositionWhileDead(_posBuf, Timeline.Frames, Seconds, idx, dead);
            if (!pos.IsKnown) continue;

            var (lx, ly) = StructuresMap.ToImageCoords(pos.X, pos.Y, box.Width, box.Height);
            float cx = box.Left + (float)lx;
            float cy = box.Top + (float)ly;
            float r = HoveredSeatId == seat.ParticipantId ? 10.5f : 8.5f;

            bool isBlue = seat.Team == DomainConstants.TeamBlue;
            Color ring = dead
                ? Color.FromRgba(120, 126, 138, 235)
                : isBlue
                    ? Color.FromRgba(59, 130, 246, 255)
                    : Color.FromRgba(239, 68, 68, 255);

            var champBmp = UiAssetCache.PeekBitmap(UiAssetCache.KeyFor("champion", seat.ChampionId));
            var center = new Point(cx, cy);
            dc.FillCircle(center, r + 1.6f, ring);

            if (champBmp is not null)
            {
                dc.Save();
                var clip = new RoundRect(new Rect(cx - r, cy - r, r * 2, r * 2), r);
                dc.ClipRoundRect(in clip, true);
                dc.DrawImage(champBmp, new Rect(cx - r, cy - r, r * 2, r * 2), ImageSampling.Linear, dead ? 0.42f : 1f);
                dc.Restore();
            }
            else
            {
                dc.FillCircle(center, r, dead
                    ? Color.FromRgba(80, 86, 96, 220)
                    : isBlue ? Color.FromRgba(37, 99, 235, 240) : Color.FromRgba(220, 38, 38, 240));
            }

            if (dead)
            {
                // Subtle diagonal slash across grayscale token ring
                var dr = r * 0.65f;
                dc.DrawLine(new Point(cx - dr, cy - dr), new Point(cx + dr, cy + dr), Color.FromRgba(239, 68, 68, 210), new Stroke(1.3f));
            }
        }

        // 5. Subtle halo ring on selected fight center (numbered pin badge itself renders crisply in DOM overlay)
        foreach (TeamfightSummary fight in Fights)
        {
            if (SelectedFightIndex != fight.Index || fight.Center is null || !fight.Center.IsKnown) continue;
            var (lx, ly) = StructuresMap.ToImageCoords(fight.Center.X, fight.Center.Y, box.Width, box.Height);
            var haloCenter = new Point(box.Left + (float)lx, box.Top + (float)ly);
            var hr = new RoundRect(new Rect(haloCenter.X - 13f, haloCenter.Y - 13f, 26f, 26f), 13f);
            dc.StrokeRoundRect(in hr, Color.FromRgba(251, 191, 36, 175), new Stroke(1.8f));
        }
    }

    private void OnPointerDown(PointerEvent e)
    {
        if (_surfaceRef.Current is not { } el || Fights.Count == 0) return;
        Rect bounds = el.GetBoundingClientRect();
        if (bounds.Width <= 2 || bounds.Height <= 2) return;

        float bestDist = 16f * 16f;
        int? bestIndex = null;
        foreach (TeamfightSummary fight in Fights)
        {
            if (fight.Center is null || !fight.Center.IsKnown) continue;
            var (lx, ly) = StructuresMap.ToImageCoords(fight.Center.X, fight.Center.Y, bounds.Width, bounds.Height);
            float px = bounds.Left + (float)lx;
            float py = bounds.Top + (float)ly;
            float dx = e.Position.X - px;
            float dy = e.Position.Y - py;
            float d2 = dx * dx + dy * dy;
            if (d2 < bestDist) { bestDist = d2; bestIndex = fight.Index; }
        }
        if (bestIndex is { } idx) OnSelectFight?.Invoke(idx);
    }

    private static string PercentPos(double x, double y)
    {
        double left = Math.Clamp(x / StructuresMap.Map11MaxX * 100.0, 4.0, 96.0);
        double top = Math.Clamp((StructuresMap.Map11MaxY - y) / StructuresMap.Map11MaxY * 100.0, 4.0, 96.0);
        return string.Create(CultureInfo.InvariantCulture, $"left:{left:F2}%;top:{top:F2}%;");
    }

    protected override Node Build()
    {
        TriggerChampionLoads();
        int epoch = _bitmapEpoch.Value;
        int pv = HashCode.Combine(
            Math.Round(Seconds * 4),
            SelectedFightIndex,
            HoveredSeatId,
            Fights.Count,
            RecordingPlayers?.Count ?? 0,
            epoch);

        var overlays = new List<Node>
        {
            new DrawingSurface(OnDraw)
            {
                Key = "mm-surface",
                Ref = _surfaceRef,
                Class = "w-full h-full",
                ClipToBounds = true,
                PaintVersion = pv,
                OnPointerDown = OnPointerDown
            }
        };

        // Crisp DOM respawn countdown seconds badges pinned to frozen dead player positions
        EnsureAnimatedPositions();
        if (RecordingPlayers is { Count: > 0 })
        {
            MatchTimelineParticipant[] realSeats = GetRealSeats();
            for (int rsi = 0; rsi < realSeats.Length; rsi++)
            {
                MatchTimelineParticipant seat = realSeats[rsi];
                int idx = seat.ParticipantId - 1;
                if (idx < 0 || idx >= 10) continue;
                if (!RecordingPlayers.TryGetValue(seat.ParticipantId, out GameRecordingPlayer? rec)) continue;
                if (rec is not { Dead: true, Respawn: > 0 }) continue;

                MapPoint pos = TimelineEngine.FreezePositionWhileDead(_posBuf, Timeline.Frames, Seconds, idx, true);
                if (!pos.IsKnown) continue;

                overlays.Add(new Div
                {
                    Key = $"mm-rsp-{seat.ParticipantId}",
                    Class = "lol-map-respawn",
                    Style = PercentPos(pos.X, pos.Y),
                    Children = [new Text($"{(int)Math.Ceiling(rec.Respawn)}s")]
                });
            }
        }

        // Crisp clickable numbered fight pins preserving original fight.Index (displaying fight.Index + 1)
        foreach (TeamfightSummary fight in Fights)
        {
            if (fight.Center is null || !fight.Center.IsKnown) continue;
            bool selected = SelectedFightIndex == fight.Index;
            int capturedIdx = fight.Index;
            string pinCls = selected
                ? "lol-map-fight-pin lol-map-fight-pin-active"
                : fight.WinningTeam == DomainConstants.TeamBlue
                    ? "lol-map-fight-pin lol-map-fight-pin-blue"
                    : fight.WinningTeam == DomainConstants.TeamRed
                        ? "lol-map-fight-pin lol-map-fight-pin-red"
                        : "lol-map-fight-pin lol-map-fight-pin-even";

            overlays.Add(new Div
            {
                Key = $"mm-pin-{fight.Index}",
                Class = pinCls,
                Style = PercentPos(fight.Center.X, fight.Center.Y),
                OnClick = _ => OnSelectFight?.Invoke(capturedIdx),
                Children = [new Text((fight.Index + 1).ToString(CultureInfo.InvariantCulture))]
            });
        }

        return new Div
        {
            Class = "lol-map-overlay-root",
            Children = new NodeList(overlays)
        };
    }
}

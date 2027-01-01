using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Core.Logic.Matches;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Broadcast-style Match Spectate HUD combining:
/// 1. 3-part top scoreboard (Blue wing | Clock/Score/Gold diff | Red wing mirrored)
/// 2. Full-width row metric switcher bar (damage / taken / tower / items)
/// 3. Blue 5 | Persistent GPU MinimapSurfaceLeaf | Red 5
/// 4. Scrubbable GPU GoldDiffChartLeaf
/// 5. 3-shape event-marker GPU TimelineSliderLeaf + Playback Controls
/// </summary>
public sealed partial class MatchSpectatePanel : Component
{
    public ILolBackend? Backend { get; set; }
    public MatchSummary Match { get; set; } = null!;
    public MatchTimeline Timeline { get; set; } = null!;
    public IReadOnlyList<TeamfightSummary> Fights { get; set; } = [];
    public GameRecording? Recording { get; set; }
    public string? SelfPuuid { get; set; }
    public int? SelectedFightIndex { get; set; }
    public double? SeekSeconds { get; set; }
    public bool IsDark { get; set; }
    public IReadOnlyDictionary<string, int>? EncounterCounts { get; set; }
    public Action<int?>? OnSelectFight { get; set; }
    public Action? OnSeekConsumed { get; set; }

    protected override bool PropsEqual(Component other) => other is MatchSpectatePanel o
        && ReferenceEquals(Match, o.Match)
        && ReferenceEquals(Timeline, o.Timeline)
        && ReferenceEquals(Fights, o.Fights)
        && ReferenceEquals(Recording, o.Recording)
        && SelectedFightIndex == o.SelectedFightIndex
        && SeekSeconds == o.SeekSeconds
        && IsDark == o.IsDark
        && ReferenceEquals(EncounterCounts, o.EncounterCounts)
        && string.Equals(SelfPuuid, o.SelfPuuid, StringComparison.Ordinal);

    protected override void AdoptProps(Component other)
    {
        var o = (MatchSpectatePanel)other;
        Backend = o.Backend;
        Match = o.Match;
        Timeline = o.Timeline;
        Fights = o.Fights;
        Recording = o.Recording;
        SelfPuuid = o.SelfPuuid;
        SelectedFightIndex = o.SelectedFightIndex;
        SeekSeconds = o.SeekSeconds;
        IsDark = o.IsDark;
        EncounterCounts = o.EncounterCounts;
        OnSelectFight = o.OnSelectFight;
        OnSeekConsumed = o.OnSeekConsumed;
        ApplyPendingSeek();
    }

    private readonly State<double> _cursorSeconds = new(0);
    private readonly State<string> _rowMetric = new("damage");
    private readonly State<int?> _hoveredSeat = new((int?)null);
    private readonly State<bool> _playing = new(false);
    private readonly State<int> _speed = new(4);
    private UiTimer? _playTimer;
    private long _lastGameId;

    protected override void OnMount()
    {
        _lastGameId = Timeline.GameId;
        _cursorSeconds.Value = Math.Max(0, Timeline.DurationSeconds);
        ApplyPendingSeek();
        _playTimer = new UiTimer { Interval = TimeSpan.FromMilliseconds(125) };
        _playTimer.Tick += OnPlayTick;
    }

    protected override void OnUnmount()
    {
        _playTimer?.Dispose();
        _playTimer = null;
    }

    private void ApplyPendingSeek()
    {
        if (Timeline.GameId != _lastGameId)
        {
            _lastGameId = Timeline.GameId;
            _playing.Value = false;
            _playTimer?.Stop();
            _cursorSeconds.Value = Math.Max(0, Timeline.DurationSeconds);
        }
        if (SeekSeconds is { } target)
        {
            _cursorSeconds.Value = Math.Clamp(target, 0, Math.Max(0, Timeline.DurationSeconds));
            UiDispatcher.Post(() => OnSeekConsumed?.Invoke());
        }
    }

    private void OnPlayTick(object? sender, EventArgs e)
    {
        if (!_playing.Peek()) return;
        double next = _cursorSeconds.Peek() + 0.125 * _speed.Peek();
        if (next >= Timeline.DurationSeconds)
        {
            _cursorSeconds.Value = Timeline.DurationSeconds;
            _playing.Value = false;
            _playTimer?.Stop();
        }
        else
        {
            _cursorSeconds.Value = next;
        }
    }

    private void TogglePlay()
    {
        if (_playing.Peek())
        {
            _playing.Value = false;
            _playTimer?.Stop();
        }
        else
        {
            if (_cursorSeconds.Peek() >= Timeline.DurationSeconds - 0.5)
                _cursorSeconds.Value = 0;
            _playing.Value = true;
            _playTimer?.Start();
        }
    }

    private void StepFight(int delta)
    {
        if (Fights.Count == 0) return;
        int cur = SelectedFightIndex ?? -1;
        int next = Math.Clamp(cur + delta, 0, Fights.Count - 1);
        OnSelectFight?.Invoke(Fights[next].Index);
        _cursorSeconds.Value = Fights[next].StartSeconds;
    }

    protected override Node Build()
    {
        ApplyPendingSeek();
        double seconds = Math.Clamp(_cursorSeconds.Value, 0, Math.Max(1, Timeline.DurationSeconds));
        bool hasFrameDamage = TimelineEngine.FramesHaveDamage(Timeline.Frames);
        bool hasRecording = Recording is { Frames.Count: > 0 };

        var paired = LineupPairing.PairSeatsWithPlayers(Timeline.Participants, Match.Participants);
        var realSeats = LineupPairing.RealSeats(Timeline.Participants);
        var blueSeats = realSeats.Where(s => s.Team == DomainConstants.TeamBlue).ToList();
        var redSeats = realSeats.Where(s => s.Team == DomainConstants.TeamRed).ToList();

        GameRecordingFrame? recFrame = hasRecording ? RecordingLineup.RecordedFrameAt(Recording!.Frames, seconds) : null;
        Dictionary<int, GameRecordingPlayer>? recMap = recFrame is not null
            ? RecordingLineup.MatchFrameToSeats(recFrame, Timeline.Participants, paired)
            : null;

        var (bKills, rKills, bObj, rObj, bGold, rGold) = TimelineEngine.SnapshotAt(Timeline, seconds);
        int goldDiff = bGold - rGold;

        string bDragStr = bObj.DragonTypes.Count > 0 ? $"龙 {bObj.Dragons} ({string.Join("/", bObj.DragonTypes.Select(d => TimelineEngine.MonsterLabel("DRAGON", d)))})" : $"龙 {bObj.Dragons}";
        string rDragStr = rObj.DragonTypes.Count > 0 ? $"龙 {rObj.Dragons} ({string.Join("/", rObj.DragonTypes.Select(d => TimelineEngine.MonsterLabel("DRAGON", d)))})" : $"龙 {rObj.Dragons}";

        // 1. Scoreboard
        var scoreboard = new Div
        {
            Class = "lol-scoreboard",
            Children =
            [
                new Div
                {
                    Class = "lol-sb-blue",
                    Children =
                    [
                        new Text($"● {FormatUtils.CompactGold(bGold)}") { Class = "lol-gold lol-mono font-bold" },
                        new Text($"塔 {bObj.Towers}") { Class = "lol-caption lol-mono" },
                        new Text(bDragStr) { Class = "lol-caption lol-truncate" },
                        new Text($"大龙 {bObj.Barons}") { Class = "lol-caption lol-mono" },
                        new Text($"先锋 {bObj.Heralds}") { Class = "lol-caption lol-mono" }
                    ]
                },
                new Div
                {
                    Class = "lol-sb-center",
                    Children =
                    [
                        new Text(FormatUtils.ClockOf(seconds)) { Class = "lol-caption lol-mono font-bold" },
                        new Div
                        {
                            Class = "lol-row-tight",
                            Children =
                            [
                                new Text(bKills.ToString()) { Class = "lol-sb-score lol-blue" },
                                new Text(":") { Class = "lol-caption font-bold" },
                                new Text(rKills.ToString()) { Class = "lol-sb-score lol-red" }
                            ]
                        },
                        new Text($"经济差 {FormatUtils.SignedGold(goldDiff)}") { Class = goldDiff >= 0 ? "lol-blue text-xs lol-mono" : "lol-red text-xs lol-mono" }
                    ]
                },
                new Div
                {
                    Class = "lol-sb-red",
                    Children =
                    [
                        new Text($"● {FormatUtils.CompactGold(rGold)}") { Class = "lol-gold lol-mono font-bold" },
                        new Text($"塔 {rObj.Towers}") { Class = "lol-caption lol-mono" },
                        new Text(rDragStr) { Class = "lol-caption lol-truncate" },
                        new Text($"大龙 {rObj.Barons}") { Class = "lol-caption lol-mono" },
                        new Text($"先锋 {rObj.Heralds}") { Class = "lol-caption lol-mono" }
                    ]
                }
            ]
        };

        // 2. Row metric switcher bar
        string metric = _rowMetric.Value;
        var rowbar = new Div
        {
            Class = "lol-rowbar",
            Children =
            [
                new Div
                {
                    Class = "lol-row",
                    Children =
                    [
                        new Text("十人指标") { Class = "lol-caption font-semibold" },
                        new SegmentedControl
                        {
                            Size = ControlSize.Small,
                            Options =
                            [
                                new("damage", "输出"),
                                new("taken", "承伤"),
                                new("tower", "推塔"),
                                new("items", "装备")
                            ],
                            Value = metric,
                            ValueChanged = v => _rowMetric.Value = v
                        }
                    ]
                },
                new Div
                {
                    Class = "lol-row-tight flex-wrap",
                    Children =
                    [
                        !hasFrameDamage
                            ? new Div { Class = "lol-pill lol-pill-amber", Children = [new Text("输出 / 承伤为全场总账")] }
                            : new Div(),
                        hasRecording
                            ? new Div { Class = "lol-pill lol-pill-accent", Children = [new Text("本局有本机录制 · 装备与 K/D/A 跟随游标")] }
                            : new Div()
                    ]
                }
            ]
        };

        // Normalize metric bar denominator against FINAL frame (so bars grow smoothly when scrubbing!)
        int maxBar = 1;
        if (metric is "damage" or "taken")
        {
            if (hasFrameDamage && Timeline.Frames.Count > 0)
            {
                var last = Timeline.Frames[^1];
                var arr = metric == "damage" ? last.Damage : last.Taken;
                maxBar = Math.Max(1, arr.DefaultIfEmpty(0).Max());
            }
            else
            {
                maxBar = Math.Max(1, realSeats.Select(s =>
                {
                    paired.TryGetValue(s.ParticipantId, out MatchParticipant? p);
                    return metric == "damage" ? p?.DamageDealt ?? 0 : p?.DamageTaken ?? 0;
                }).DefaultIfEmpty(0).Max());
            }
        }
        else if (metric == "tower")
        {
            maxBar = Math.Max(1, realSeats.Select(s =>
            {
                paired.TryGetValue(s.ParticipantId, out MatchParticipant? p);
                return p?.TowerDamage ?? 0;
            }).DefaultIfEmpty(0).Max());
        }

        Node RenderPlayerRow(MatchTimelineParticipant seat, bool isBlue)
        {
            int idx = seat.ParticipantId - 1;
            paired.TryGetValue(seat.ParticipantId, out MatchParticipant? p);
            GameRecordingPlayer? rp = null;
            recMap?.TryGetValue(seat.ParticipantId, out rp);

            bool isSelf = !string.IsNullOrWhiteSpace(SelfPuuid) && p is not null &&
                string.Equals(p.Puuid, SelfPuuid, StringComparison.OrdinalIgnoreCase);

            int lvl = rp?.Lvl ?? TimelineEngine.InterpolatedLevel(Timeline.Frames, seconds, idx);
            int k = rp?.K ?? p?.Kills ?? 0;
            int d = rp?.D ?? p?.Deaths ?? 0;
            int a = rp?.A ?? p?.Assists ?? 0;
            int gold = TimelineEngine.InterpolatedGold(Timeline.Frames, seconds, idx);

            Node secondLine;
            if (metric == "items")
            {
                IReadOnlyList<int> itemIds = rp is not null
                    ? rp.Items.Take(6).ToList()
                    : (p?.Items ?? []).Where(i => i.Slot is null or < 6).Select(i => i.Id).Take(6).ToList();
                var slots = new List<Node>(6);
                for (int si = 0; si < 6; si++)
                {
                    int iid = si < itemIds.Count ? itemIds[si] : 0;
                    slots.Add(iid > 0
                        ? new AssetIcon { Key = $"sp-it-{seat.ParticipantId}-{si}", Backend = Backend, Kind = "item", AssetId = iid, Size = "item" }
                        : new Div { Key = $"sp-it-{seat.ParticipantId}-{si}", Class = "lol-item-slot" });
                }
                secondLine = new Div { Class = "lol-row-tight", Children = new NodeList(slots) };
            }
            else
            {
                int val = metric switch
                {
                    "damage" => hasFrameDamage ? TimelineEngine.InterpolatedDamage(Timeline.Frames, seconds, idx) : p?.DamageDealt ?? 0,
                    "taken" => hasFrameDamage ? TimelineEngine.InterpolatedTaken(Timeline.Frames, seconds, idx) : p?.DamageTaken ?? 0,
                    _ => p?.TowerDamage ?? 0
                };
                double pct = val > 0 ? Math.Max(2.0, val / (double)maxBar * 100.0) : 0;
                secondLine = new Div
                {
                    Class = "lol-row-tight",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-grow h-2 rounded-full bg-surface overflow-hidden",
                            Children = [new Div { Style = $"width:{pct:F1}%;height:100%;background:{(isBlue ? "var(--lol-blue)" : "var(--lol-red)")};" }]
                        },
                        new Text(FormatUtils.CompactNumber(val)) { Class = "lol-caption lol-mono w-10 text-right" }
                    ]
                };
            }

            string name = p?.DisplayRiotId ?? $"座位 {seat.ParticipantId}";
            int encCount = p is not null && EncounterCounts is not null && EncounterCounts.TryGetValue(p.Puuid, out int ec) ? ec : 0;
            return new Div
            {
                Key = $"sp-p-{seat.ParticipantId}",
                Class = isSelf ? "lol-spectate-player lol-spectate-player-self" : "lol-spectate-player",
                OnPointerEnter = _ => _hoveredSeat.Value = seat.ParticipantId,
                OnPointerLeave = _ => { if (_hoveredSeat.Peek() == seat.ParticipantId) _hoveredSeat.Value = null; },
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-between gap-2",
                        Children =
                        [
                            new Div
                            {
                                Class = "lol-row-tight min-w-0",
                                Children =
                                [
                                    new AssetIcon { Backend = Backend, Kind = "champion", AssetId = seat.ChampionId, Size = "sm", Dimmed = rp?.Dead == true },
                                    new Div { Class = "lol-tag", Children = [new Text(lvl.ToString()) { Class = "lol-mono" }] },
                                    new Text(name) { Class = isSelf ? "lol-accent text-xs lol-truncate" : "lol-h3 lol-truncate" },
                                    encCount > 0 ? new Div { Class = "lol-tag lol-tag-info", Children = [new Text($"遇{encCount}")] } : new Div()
                                ]
                            },
                            new Div
                            {
                                Class = "lol-row-tight shrink-0",
                                Children =
                                [
                                    rp is { Dead: true, Respawn: > 0 }
                                        ? new Div { Class = "lol-tag lol-tag-negative", Children = [new Text($"复活 {(int)Math.Ceiling(rp.Respawn)}s") { Class = "lol-mono" }] }
                                        : new Div(),
                                    new Text($"{k}/{d}/{a}") { Class = "lol-caption lol-mono" },
                                    new Text(FormatUtils.CompactGold(gold)) { Class = "lol-gold text-xs lol-mono" }
                                ]
                            }
                        ]
                    },
                    secondLine
                ]
            };
        }

        int WingMetricTotal(IReadOnlyList<MatchTimelineParticipant> seats) => metric switch
        {
            "damage" => seats.Sum(s =>
            {
                paired.TryGetValue(s.ParticipantId, out MatchParticipant? p);
                return hasFrameDamage ? TimelineEngine.InterpolatedDamage(Timeline.Frames, seconds, s.ParticipantId - 1) : p?.DamageDealt ?? 0;
            }),
            "taken" => seats.Sum(s =>
            {
                paired.TryGetValue(s.ParticipantId, out MatchParticipant? p);
                return hasFrameDamage ? TimelineEngine.InterpolatedTaken(Timeline.Frames, seconds, s.ParticipantId - 1) : p?.DamageTaken ?? 0;
            }),
            "tower" => seats.Sum(s =>
            {
                paired.TryGetValue(s.ParticipantId, out MatchParticipant? p);
                return p?.TowerDamage ?? 0;
            }),
            _ => seats.Sum(s => TimelineEngine.InterpolatedGold(Timeline.Frames, seconds, s.ParticipantId - 1))
        };

        string wingLabel = metric switch
        {
            "damage" => "总输出",
            "taken" => "总承伤",
            "tower" => "总塔伤",
            _ => "总经济"
        };
        int blueWingTotal = WingMetricTotal(blueSeats);
        int redWingTotal = WingMetricTotal(redSeats);

        var stage = new Div
        {
            Class = "lol-spectate-stage",
            Children =
            [
                new Div
                {
                    Class = "lol-spectate-side",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-row-between px-1",
                            Children =
                            [
                                new Text("蓝方") { Class = "lol-blue text-xs font-bold" },
                                new Text($"{wingLabel} {(metric == "items" ? FormatUtils.CompactGold(blueWingTotal) : FormatUtils.CompactNumber(blueWingTotal))}") { Class = "lol-caption lol-mono" }
                            ]
                        },
                        ..blueSeats.Select(s => RenderPlayerRow(s, true))
                    ]
                },
                new Div
                {
                    Class = "lol-spectate-map-wrap",
                    Children =
                    [
                        new MinimapSurfaceLeaf
                        {
                            Backend = Backend,
                            Timeline = Timeline,
                            Fights = Fights,
                            Seconds = seconds,
                            SelectedFightIndex = SelectedFightIndex,
                            HoveredSeatId = _hoveredSeat.Value,
                            RecordingPlayers = recMap,
                            OnSelectFight = idx =>
                            {
                                OnSelectFight?.Invoke(idx);
                                if (idx >= 0 && idx < Fights.Count) _cursorSeconds.Value = Fights[idx].StartSeconds;
                            }
                        }
                    ]
                },
                new Div
                {
                    Class = "lol-spectate-side",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-row-between px-1",
                            Children =
                            [
                                new Text($"{wingLabel} {(metric == "items" ? FormatUtils.CompactGold(redWingTotal) : FormatUtils.CompactNumber(redWingTotal))}") { Class = "lol-caption lol-mono" },
                                new Text("红方") { Class = "lol-red text-xs font-bold" }
                            ]
                        },
                        ..redSeats.Select(s => RenderPlayerRow(s, false))
                    ]
                }
            ]
        };

        var controls = new Div
        {
            Class = "lol-spectate-controls",
            Children =
            [
                new Div
                {
                    Class = "lol-row-tight",
                    Children =
                    [
                        new AwA.Arc.Button
                        {
                            Variant = ButtonVariant.Primary,
                            Size = ControlSize.Small,
                            OnClick = _ => TogglePlay(),
                            Children = [new Text(_playing.Value ? "暂停" : "回放")]
                        },
                        new AwA.Arc.Button
                        {
                            Variant = ButtonVariant.Secondary,
                            Size = ControlSize.Small,
                            OnClick = _ => _speed.Value = _speed.Peek() == 4 ? 8 : _speed.Peek() == 8 ? 16 : 4,
                            Children = [new Text($"{_speed.Value}×")]
                        },
                        new AwA.Arc.Button { Variant = ButtonVariant.Ghost, Size = ControlSize.Small, Disabled = Fights.Count == 0, OnClick = _ => StepFight(-1), Children = [new Text("上一波")] },
                        new AwA.Arc.Button { Variant = ButtonVariant.Ghost, Size = ControlSize.Small, Disabled = Fights.Count == 0, OnClick = _ => StepFight(1), Children = [new Text("下一波")] },
                        new AwA.Arc.Button { Variant = ButtonVariant.Ghost, Size = ControlSize.Small, OnClick = _ => { _playing.Value = false; _playTimer?.Stop(); _cursorSeconds.Value = Timeline.DurationSeconds; }, Children = [new Text("回到终局")] }
                    ]
                },
                new Text($"竖线=击杀 · 菱形=野怪 · 圆环=推塔 · {TimelineEngine.MapGranularityNote}") { Class = "lol-caption" }
            ]
        };

        return new Div
        {
            Class = "lol-spectate",
            Children =
            [
                scoreboard,
                rowbar,
                stage,
                new GoldDiffChartLeaf { Timeline = Timeline, Seconds = seconds, IsDark = IsDark, OnSeek = s => _cursorSeconds.Value = s },
                new TimelineSliderLeaf { Timeline = Timeline, Fights = Fights, Seconds = seconds, SelectedFightIndex = SelectedFightIndex, IsDark = IsDark, OnSeek = s => _cursorSeconds.Value = s },
                controls
            ]
        };
    }
}

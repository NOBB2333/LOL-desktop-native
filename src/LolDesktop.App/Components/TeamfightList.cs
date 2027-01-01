using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Core.Logic.Matches;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Teamfight split view:
/// - Left fight list with multi-kill tags and scorelines
/// - Metric switcher that genuinely disables frame-damage options when frames lack damage fields
/// - Compact per-player K/D/A fight breakdown fallback when !FramesHaveDamage
/// - Gold before/after/swing narrative chip
/// - Click-to-highlight participant focus that dims non-involved rows &amp; events
/// </summary>
public sealed partial class TeamfightList : Component
{
    public ILolBackend? Backend { get; set; }
    public MatchSummary Match { get; set; } = null!;
    public MatchTimeline Timeline { get; set; } = null!;
    public IReadOnlyList<TeamfightSummary> Fights { get; set; } = [];
    public GameRecording? Recording { get; set; }
    public int? SelectedFightIndex { get; set; }
    public Action<int?>? OnSelectFight { get; set; }
    public Action<double>? OnSeek { get; set; }

    protected override bool PropsEqual(Component other) => other is TeamfightList o
        && ReferenceEquals(Match, o.Match)
        && ReferenceEquals(Timeline, o.Timeline)
        && ReferenceEquals(Fights, o.Fights)
        && ReferenceEquals(Recording, o.Recording)
        && SelectedFightIndex == o.SelectedFightIndex;

    protected override void AdoptProps(Component other)
    {
        var o = (TeamfightList)other;
        bool fightChanged = o.SelectedFightIndex != SelectedFightIndex || o.Match.GameId != Match.GameId;
        Backend = o.Backend;
        Match = o.Match;
        Timeline = o.Timeline;
        Fights = o.Fights;
        Recording = o.Recording;
        SelectedFightIndex = o.SelectedFightIndex;
        OnSelectFight = o.OnSelectFight;
        OnSeek = o.OnSeek;
        if (fightChanged) _focusedSeat.Value = null;
    }

    private readonly State<string> _metric = new("fight-dmg");
    private readonly State<int?> _focusedSeat = new((int?)null);

    private static (MatchTimelineFrame Before, MatchTimelineFrame After)? BracketFrames(
        IReadOnlyList<MatchTimelineFrame> frames,
        TeamfightSummary fight)
    {
        if (frames.Count == 0) return null;
        int startMin = Math.Max(0, (int)Math.Floor(fight.StartSeconds / 60.0));
        int endMin = (int)Math.Ceiling(Math.Max(fight.StartSeconds, fight.EndSeconds) / 60.0);
        MatchTimelineFrame before = frames.LastOrDefault(f => f.Minute <= startMin) ?? frames[0];
        MatchTimelineFrame after = frames.FirstOrDefault(f => f.Minute >= endMin) ?? frames[^1];
        return (before, after);
    }

    private static (int K, int D, int A) FightKdaForSeat(TeamfightSummary fight, int seatId)
    {
        int k = 0, d = 0, a = 0;
        foreach (MatchTimelineEvent ev in fight.Kills)
        {
            if (ev.KillerId == seatId) k++;
            if (ev.VictimId == seatId) d++;
            if (ev.AssistIds.Contains(seatId)) a++;
        }
        return (k, d, a);
    }

    protected override Node Build()
    {
        bool hasFrames = Timeline.Frames.Count >= 2;
        bool hasFrameDmg = TimelineEngine.FramesHaveDamage(Timeline.Frames);
        string activeMetric = _metric.Value;
        if (!hasFrameDmg && activeMetric is "fight-dmg" or "fight-taken")
            activeMetric = "total-dmg";

        var paired = LineupPairing.PairSeatsWithPlayers(Timeline.Participants, Match.Participants);
        var realSeats = LineupPairing.RealSeats(Timeline.Participants);
        int selIdx = SelectedFightIndex is { } si && si >= 0 && si < Fights.Count ? si : 0;
        TeamfightSummary? activeFight = Fights.Count > 0 ? Fights[selIdx] : null;
        HashSet<int> involvedSeats = activeFight is not null ? [.. activeFight.ParticipantIds] : [];
        int? focusedSeat = _focusedSeat.Value;

        // Build left fight list
        var listChildren = new List<Node>();
        if (Fights.Count == 0)
        {
            listChildren.Add(new Text("未检测到 ≥2 击杀且 ≥3 人参与的团战") { Class = "lol-caption" });
        }
        else
        {
            foreach (TeamfightSummary f in Fights)
            {
                bool active = activeFight?.Index == f.Index;
                int capturedIdx = f.Index;
                int capturedStart = f.StartSeconds;
                string winText = f.WinningTeam == DomainConstants.TeamBlue ? "蓝优"
                    : f.WinningTeam == DomainConstants.TeamRed ? "红优" : "五五开";
                int swing = f.BlueGoldDelta - f.RedGoldDelta;

                var chipNodes = new List<Node>
                {
                    new Div
                    {
                        Class = "lol-row-between",
                        Children =
                        [
                            new Text($"团 {f.Index + 1} · {f.Location}") { Class = "lol-h3 lol-truncate" },
                            new Text(winText) { Class = f.WinningTeam == DomainConstants.TeamBlue ? "lol-blue text-xs" : f.WinningTeam == DomainConstants.TeamRed ? "lol-red text-xs" : "lol-caption" }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-row-between",
                        Children =
                        [
                            new Text($"{FormatUtils.ClockOf(f.StartSeconds)}–{FormatUtils.ClockOf(f.EndSeconds)}") { Class = "lol-caption lol-mono" },
                            new Text($"{f.BlueKills} : {f.RedKills}") { Class = "lol-h3 lol-mono" }
                        ]
                    }
                };

                if (f.MultiKills.Count > 0 || Math.Abs(swing) >= 500)
                {
                    var badgeChildren = new List<Node>();
                    foreach (MultiKillInfo mk in f.MultiKills.Take(2))
                    {
                        badgeChildren.Add(new Div
                        {
                            Key = $"tf-mk-{f.Index}-{mk.KillerId}-{mk.Seconds}",
                            Class = "lol-tag lol-tag-accent",
                            Children = [new Text(mk.Label)]
                        });
                    }
                    if (Math.Abs(swing) >= 500)
                    {
                        badgeChildren.Add(new Text(FormatUtils.SignedGold(swing))
                        {
                            Key = $"tf-sw-{f.Index}",
                            Class = swing > 0 ? "lol-blue text-xs lol-mono" : "lol-red text-xs lol-mono"
                        });
                    }
                    chipNodes.Add(new Div { Class = "lol-row-wrap", Children = new NodeList(badgeChildren) });
                }

                listChildren.Add(new Div
                {
                    Key = $"tf-{f.Index}",
                    Class = active ? "lol-tf-chip lol-tf-chip-active" : "lol-tf-chip",
                    OnClick = _ =>
                    {
                        _focusedSeat.Value = null;
                        OnSelectFight?.Invoke(capturedIdx);
                        OnSeek?.Invoke(capturedStart);
                    },
                    Children = new NodeList(chipNodes)
                });
            }
        }

        // Right detail panel
        var detailChildren = new List<Node>();
        var metricOptions = new List<SegmentedOption>
        {
            new("fight-dmg", hasFrameDmg ? "本波输出" : "本波输出(无帧伤害)", null, !hasFrameDmg),
            new("fight-taken", hasFrameDmg ? "本波承伤" : "本波承伤(无帧伤害)", null, !hasFrameDmg),
            new("total-dmg", "全场输出"),
            new("total-taken", "全场承伤"),
            new("items", "出装")
        };

        var headerRight = new List<Node>
        {
            new SegmentedControl
            {
                Size = ControlSize.Small,
                Options = metricOptions,
                Value = activeMetric,
                ValueChanged = v =>
                {
                    if (!hasFrameDmg && v is "fight-dmg" or "fight-taken") return;
                    _metric.Value = v;
                }
            }
        };

        detailChildren.Add(new Div
        {
            Class = "lol-row-between flex-wrap",
            Children =
            [
                new Text(activeFight is not null
                    ? $"团 {activeFight.Index + 1} · {activeFight.Location} · {FormatUtils.ClockOf(activeFight.StartSeconds)}"
                    : "整局事件流") { Class = "lol-h2" },
                new Div { Class = "lol-row-tight", Children = new NodeList(headerRight) }
            ]
        });

        if (!hasFrameDmg)
        {
            detailChildren.Add(new Div
            {
                Class = "lol-banner-amber",
                Children =
                [
                    new Text("分钟帧不含伤害字段（无帧伤害），已禁用本波输出/承伤并切换至全场总账，同时补充本波 K/D/A 参与明细。") { Class = "lol-caption lol-amber" }
                ]
            });
        }

        // Focused seat indicator chip
        if (focusedSeat is { } fs)
        {
            string fName = paired.TryGetValue(fs, out MatchParticipant? fp) ? fp.DisplayRiotId : $"座位 {fs}";
            detailChildren.Add(new Div
            {
                Class = "lol-row-between lol-panel-muted py-1 px-2",
                Children =
                [
                    new Text($"已高亮：{fName}（点击同排或右侧按钮取消）") { Class = "lol-caption lol-accent" },
                    new AwA.Arc.Button
                    {
                        Variant = ButtonVariant.Ghost,
                        Size = ControlSize.Small,
                        OnClick = _ => _focusedSeat.Value = null,
                        Children = [new Text("清除高亮")]
                    }
                ]
            });
        }

        // Recording lookup at fight start
        IReadOnlyDictionary<int, GameRecordingPlayer>? recMap = null;
        GameRecordingFrame? recFrame = null;
        if (activeFight is not null && Recording is { Frames.Count: > 0 })
        {
            recFrame = RecordingLineup.RecordedFrameAt(Recording.Frames, activeFight.StartSeconds);
            recMap = RecordingLineup.MatchFrameToSeats(recFrame, Timeline.Participants, paired);
        }
        bool itemsAreAtFight = activeMetric == "items" && recMap is { Count: > 0 } && recFrame is not null;

        if (activeFight is not null && hasFrames)
        {
            // Gold before / after / swing narrative chip
            int goldDiff = activeFight.BlueGoldDelta - activeFight.RedGoldDelta;
            string narrative = goldDiff > 100
                ? $"蓝方净赚 {FormatUtils.CompactGold(goldDiff)}"
                : goldDiff < -100
                    ? $"红方净赚 {FormatUtils.CompactGold(-goldDiff)}"
                    : "双方经济持平";
            var bracket = BracketFrames(Timeline.Frames, activeFight);
            string beforeAfter = bracket is { } br
                ? $"蓝 {FormatUtils.CompactGold(br.Before.BlueGold)}→{FormatUtils.CompactGold(br.After.BlueGold)} ({FormatUtils.SignedGold(activeFight.BlueGoldDelta)}) · 红 {FormatUtils.CompactGold(br.Before.RedGold)}→{FormatUtils.CompactGold(br.After.RedGold)} ({FormatUtils.SignedGold(activeFight.RedGoldDelta)})"
                : $"蓝 {FormatUtils.SignedGold(activeFight.BlueGoldDelta)} / 红 {FormatUtils.SignedGold(activeFight.RedGoldDelta)}";

            detailChildren.Add(new Div
            {
                Class = "lol-tf-gold-chip",
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-tight",
                        Children =
                        [
                            new Text("经济波动") { Class = "lol-caption" },
                            new Div
                            {
                                Class = goldDiff > 100 ? "lol-pill lol-pill-blue" : goldDiff < -100 ? "lol-pill lol-pill-red" : "lol-pill",
                                Children = [new Text(narrative) { Class = "lol-mono" }]
                            }
                        ]
                    },
                    new Text(beforeAfter) { Class = "lol-caption lol-mono" }
                ]
            });

            // Per-player K/D/A compact breakdown when frames lack damage
            if (!hasFrameDmg)
            {
                var kdaNodes = new List<Node>();
                foreach (MatchTimelineParticipant seat in realSeats.Where(s => involvedSeats.Contains(s.ParticipantId)))
                {
                    var (k, d, a) = FightKdaForSeat(activeFight, seat.ParticipantId);
                    paired.TryGetValue(seat.ParticipantId, out MatchParticipant? p);
                    bool isBlue = seat.Team == DomainConstants.TeamBlue;
                    int capSeat = seat.ParticipantId;
                    bool isFocused = focusedSeat == capSeat;
                    bool isDimmed = focusedSeat is not null && !isFocused;
                    string pillCls = isFocused
                        ? "lol-tf-kda-pill lol-tf-row-focused"
                        : isDimmed
                            ? "lol-tf-kda-pill lol-tf-row-dimmed"
                            : "lol-tf-kda-pill";

                    kdaNodes.Add(new Div
                    {
                        Key = $"tf-kda-{seat.ParticipantId}",
                        Class = pillCls,
                        OnClick = _ => _focusedSeat.Value = _focusedSeat.Peek() == capSeat ? null : capSeat,
                        Children =
                        [
                            new AssetIcon { Key = $"tf-kda-ic-{seat.ParticipantId}-{seat.ChampionId}", Backend = Backend, Kind = "champion", AssetId = seat.ChampionId, Size = "sm" },
                            new Text(p?.ChampionName ?? $"座{seat.ParticipantId}") { Class = isBlue ? "lol-blue text-xs" : "lol-red text-xs" },
                            new Text($"{k}/{d}/{a}") { Class = "lol-caption lol-mono font-bold" }
                        ]
                    });
                }

                if (kdaNodes.Count > 0)
                {
                    detailChildren.Add(new Div
                    {
                        Class = "lol-panel-muted gap-1.5",
                        Children =
                        [
                            new Text($"本波参战 K/D/A（{kdaNodes.Count} 人参与 · 点击可高亮关联事件）") { Class = "lol-h3" },
                            new Div { Class = "lol-tf-kda-grid", Children = new NodeList(kdaNodes) }
                        ]
                    });
                }
            }

            if (activeMetric == "items")
            {
                detailChildren.Add(new Text(itemsAreAtFight
                    ? $"团战时刻的出装（本机录制 · {FormatUtils.ClockOf(recFrame!.T)}）"
                    : "本局终局出装（这一局没有本机录制）") { Class = "lol-caption lol-accent" });
            }

            var blueSeats = realSeats.Where(s => s.Team == DomainConstants.TeamBlue).ToList();
            var redSeats = realSeats.Where(s => s.Team == DomainConstants.TeamRed).ToList();

            int MetricVal(MatchTimelineParticipant seat)
            {
                int idx = seat.ParticipantId - 1;
                paired.TryGetValue(seat.ParticipantId, out MatchParticipant? p);
                return activeMetric switch
                {
                    "fight-dmg" => idx >= 0 && idx < 10 ? activeFight.DamageDelta[idx] : 0,
                    "fight-taken" => idx >= 0 && idx < 10 ? activeFight.TakenDelta[idx] : 0,
                    "total-dmg" => p?.DamageDealt ?? 0,
                    "total-taken" => p?.DamageTaken ?? 0,
                    _ => 0
                };
            }

            int maxVal = Math.Max(1, realSeats.Select(MetricVal).DefaultIfEmpty(0).Max());

            Node RenderSeatMetricRow(MatchTimelineParticipant seat, bool isBlue)
            {
                int capSeat = seat.ParticipantId;
                bool involved = involvedSeats.Contains(capSeat);
                bool isFocused = focusedSeat == capSeat;
                bool dimmedByFocus = focusedSeat is not null && !isFocused;
                string rowCls = isFocused
                    ? "lol-tf-row lol-tf-row-focused"
                    : dimmedByFocus
                        ? "lol-tf-row lol-tf-row-dimmed"
                        : !involved
                            ? "lol-tf-row lol-tf-row-absent"
                            : "lol-tf-row";

                paired.TryGetValue(capSeat, out MatchParticipant? p);
                string name = p?.DisplayRiotId ?? $"座位 {capSeat}";
                var (fk, fd, fa) = FightKdaForSeat(activeFight, capSeat);

                var nameGroup = new List<Node>
                {
                    new AssetIcon { Backend = Backend, Kind = "champion", AssetId = seat.ChampionId, Label = p?.ChampionName ?? "", Size = "sm", Dimmed = !involved || dimmedByFocus },
                    new Text(name) { Class = "lol-caption lol-truncate w-24" }
                };
                if (involved && (fk > 0 || fd > 0 || fa > 0))
                    nameGroup.Add(new Text($"{fk}/{fd}/{fa}") { Class = "lol-caption lol-mono lol-accent" });
                else if (!involved)
                    nameGroup.Add(new Text("未参") { Class = "lol-caption" });

                if (activeMetric == "items")
                {
                    IReadOnlyList<int> itemIds;
                    if (recMap is not null && recMap.TryGetValue(capSeat, out GameRecordingPlayer? rp))
                        itemIds = rp.Items.Take(6).ToList();
                    else
                        itemIds = (p?.Items ?? []).Where(i => i.Slot is null or < 6).Select(i => i.Id).Take(6).ToList();

                    var slots = new List<Node>(6);
                    for (int si = 0; si < 6; si++)
                    {
                        int iid = si < itemIds.Count ? itemIds[si] : 0;
                        slots.Add(iid > 0
                            ? new AssetIcon { Key = $"it-{capSeat}-{si}", Backend = Backend, Kind = "item", AssetId = iid, Size = "item", Dimmed = dimmedByFocus }
                            : new Div { Key = $"it-{capSeat}-{si}", Class = "lol-item-slot" });
                    }
                    return new Div
                    {
                        Key = $"tfr-{capSeat}",
                        Class = rowCls,
                        OnClick = _ => _focusedSeat.Value = _focusedSeat.Peek() == capSeat ? null : capSeat,
                        Children = [new Div { Class = "lol-row-tight min-w-0", Children = new NodeList(nameGroup) }, new Div { Class = "lol-row-tight", Children = new NodeList(slots) }]
                    };
                }

                int val = MetricVal(seat);
                double pct = val > 0 ? Math.Max(2.0, val / (double)maxVal * 100.0) : 0;
                return new Div
                {
                    Key = $"tfr-{capSeat}",
                    Class = rowCls,
                    OnClick = _ => _focusedSeat.Value = _focusedSeat.Peek() == capSeat ? null : capSeat,
                    Children =
                    [
                        new Div { Class = "lol-row-tight min-w-0", Children = new NodeList(nameGroup) },
                        new Div
                        {
                            Class = "lol-p-bar-track lol-grow",
                            Children =
                            [
                                new Div
                                {
                                    Class = isBlue ? "lol-p-bar-fill-blue" : "lol-p-bar-fill-red",
                                    Style = string.Create(CultureInfo.InvariantCulture, $"width:{pct:F1}%;")
                                }
                            ]
                        },
                        new Text(FormatUtils.CompactNumber(val)) { Class = "lol-caption lol-mono w-12 text-right" }
                    ]
                };
            }

            detailChildren.Add(new Div
            {
                Class = "lol-kpi-grid-2",
                Children =
                [
                    new Div
                    {
                        Class = "lol-panel-muted gap-1",
                        Children = [new Text("蓝方（点击行高亮参战者）") { Class = "lol-blue text-xs font-bold" }, ..blueSeats.Select(s => RenderSeatMetricRow(s, true))]
                    },
                    new Div
                    {
                        Class = "lol-panel-muted gap-1",
                        Children = [new Text("红方（点击行高亮参战者）") { Class = "lol-red text-xs font-bold" }, ..redSeats.Select(s => RenderSeatMetricRow(s, false))]
                    }
                ]
            });
        }

        // Event feed scoped to active fight (±15s for objectives) or full match
        var scopedEvents = TeamfightAnalyzer.EventsForFight(Timeline.Events, activeFight);
        var eventNodes = new List<Node>();
        foreach (MatchTimelineEvent ev in scopedEvents.Take(24))
        {
            int evSec = ev.Seconds;
            bool evInvolved = focusedSeat is not { } fSeat
                || ev.KillerId == fSeat
                || ev.VictimId == fSeat
                || ev.AssistIds.Contains(fSeat);
            string evCls = focusedSeat is not null
                ? evInvolved ? "lol-tf-event lol-tf-event-focused" : "lol-tf-event lol-tf-event-dimmed"
                : "lol-tf-event";

            string actorName = paired.TryGetValue(ev.KillerId, out MatchParticipant? kp) ? kp.DisplayRiotId : FormatUtils.TeamLabel(ev.Team);
            string desc = ev.Type == "CHAMPION_KILL"
                ? $"{actorName} 击杀 {(paired.TryGetValue(ev.VictimId, out MatchParticipant? vp) ? vp.DisplayRiotId : $"座位 {ev.VictimId}")}"
                : $"{actorName} · {TimelineEngine.EventTitle(ev)}";

            eventNodes.Add(new Div
            {
                Key = $"ev-{ev.Type}-{ev.Seconds}-{ev.KillerId}-{ev.VictimId}",
                Class = evCls,
                OnClick = _ => OnSeek?.Invoke(evSec),
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-tight min-w-0",
                        Children =
                        [
                            new Text(FormatUtils.ClockOf(ev.Seconds)) { Class = "lol-caption lol-mono lol-accent w-12" },
                            ev.KillerChampionId > 0 ? new AssetIcon { Backend = Backend, Kind = "champion", AssetId = ev.KillerChampionId, Size = "sm" } : new Div(),
                            new Text(desc) { Class = "lol-text-secondary lol-truncate" }
                        ]
                    },
                    new Text(TimelineEngine.EventDetail(ev)) { Class = "lol-caption lol-nowrap" }
                ]
            });
        }

        detailChildren.Add(new Div
        {
            Class = "lol-panel-muted gap-1",
            Children =
            [
                new Text(activeFight is not null ? $"事件流（团战窗口 · 目标 ±15 秒）· {scopedEvents.Count} 条" : $"整局事件流 · {scopedEvents.Count} 条") { Class = "lol-h3" },
                ..eventNodes
            ]
        });

        return new Div
        {
            Class = "lol-tf-split",
            Children =
            [
                new Div { Class = "lol-tf-list", Children = new NodeList(listChildren) },
                new Div { Class = "lol-tf-detail", Children = new NodeList(detailChildren) }
            ]
        };
    }
}

using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Core.Logic.Analytics;
using LolDesktop.Core.Logic.Matches;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Single reusable deep-analysis component mounted across Dashboard, Matches (detail &amp; index),
/// and History (matches &amp; people drill-down). Loads detail, timeline, recording, encounters,
/// and side-effect-free .rofl replay status independently.
/// </summary>
public sealed partial class MatchDeepDetail : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public long GameId { get; set; }
    public string? SubjectPuuid { get; set; }
    public bool IsDark { get; set; }
    public IReadOnlyDictionary<string, int>? EncounterCounts { get; set; }

    protected override bool PropsEqual(Component other) => other is MatchDeepDetail o
        && ReferenceEquals(Backend, o.Backend)
        && GameId == o.GameId
        && string.Equals(SubjectPuuid, o.SubjectPuuid, StringComparison.OrdinalIgnoreCase)
        && IsDark == o.IsDark
        && ReferenceEquals(EncounterCounts, o.EncounterCounts);

    protected override void AdoptProps(Component other)
    {
        var o = (MatchDeepDetail)other;
        Backend = o.Backend;
        GameId = o.GameId;
        SubjectPuuid = o.SubjectPuuid;
        IsDark = o.IsDark;
        EncounterCounts = o.EncounterCounts;
        if (o.EncounterCounts is not null)
            _encounterCounts.Value = o.EncounterCounts;
        TriggerLoad();
    }

    private readonly State<bool> _loading = new(true);
    private readonly State<MatchSummary?> _detail = new((MatchSummary?)null);
    private readonly State<MatchTimeline?> _timeline = new((MatchTimeline?)null);
    private readonly State<GameRecording?> _recording = new((GameRecording?)null);
    private readonly State<IReadOnlyDictionary<string, int>> _encounterCounts = new(new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase));
    private readonly State<ReplayStatus?> _replayStatus = new((ReplayStatus?)null);
    private readonly State<bool> _launchingReplay = new(false);
    private readonly State<string> _replayMsg = new("");
    private readonly State<int?> _selectedFight = new((int?)null);
    private readonly State<double?> _seekSeconds = new((double?)null);
    private readonly State<string> _activeTab = new("overview");
    private readonly State<string> _winProbMode = new("curve");
    private string _loadedKey = "";
    private bool _mounted;

    private static readonly List<SegmentedOption> _tabOptions =
    [
        new("overview", "概览"),
        new("minimap", "小地图"),
        new("gold", "经济差"),
        new("fights", "团战"),
        new("deaths", "阵亡归因"),
        new("review", "复盘指标"),
        new("coach", "AI 教练"),
        new("highlights", "精彩书签")
    ];

    private string CurrentLoadKey() => $"{GameId}|{SubjectPuuid ?? ""}";

    protected override void OnMount()
    {
        _mounted = true;
        TriggerLoad();
    }

    protected override void OnUnmount() => _mounted = false;

    private void TriggerLoad()
    {
        string key = CurrentLoadKey();
        if (GameId <= 0 || _loadedKey == key) return;
        _loadedKey = key;
        _loading.Value = true;
        _selectedFight.Value = null;
        _seekSeconds.Value = null;
        _replayStatus.Value = null;
        _replayMsg.Value = "";
        _encounterCounts.Value = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        long gid = GameId;
        string? subj = SubjectPuuid;
        ILolBackend backend = Backend;
        IReadOnlyDictionary<string, int>? providedCounts = EncounterCounts;

        _ = Task.Run(async () =>
        {
            var detailTask = backend.GetMatchDetailAsync(gid, subj);
            var tlTask = backend.GetMatchTimelineAsync(gid, subj);
            var recTask = backend.GetGameRecordingAsync(gid);
            Task<IReadOnlyList<EncounterRecord>>? encTask = providedCounts is null
                ? backend.GetEncountersAsync(limitGames: 40, excludeGameId: gid)
                : null;
            var repTask = backend.GetReplayStatusAsync(gid);
            try
            {
                if (encTask is not null)
                    await Task.WhenAll(detailTask, tlTask, recTask, encTask, repTask).ConfigureAwait(false);
                else
                    await Task.WhenAll(detailTask, tlTask, recTask, repTask).ConfigureAwait(false);
            }
            catch { }

            IReadOnlyDictionary<string, int> counts;
            if (providedCounts is not null)
            {
                counts = providedCounts;
            }
            else
            {
                var built = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                if (encTask is { IsCompletedSuccessfully: true })
                {
                    foreach (var grp in encTask.Result
                                 .Where(e => !e.LiveSnapshot && !string.IsNullOrWhiteSpace(e.Puuid))
                                 .GroupBy(e => e.Puuid, StringComparer.OrdinalIgnoreCase))
                    {
                        built[grp.Key] = grp.Select(e => e.GameId).Distinct().Count();
                    }
                }
                counts = built;
            }

            UiDispatcher.Post(() =>
            {
                if (!_mounted || _loadedKey != key) return;
                _detail.Value = detailTask.IsCompletedSuccessfully ? detailTask.Result : null;
                _timeline.Value = tlTask.IsCompletedSuccessfully ? tlTask.Result : null;
                _recording.Value = recTask.IsCompletedSuccessfully ? recTask.Result : null;
                _encounterCounts.Value = EncounterCounts ?? counts;
                _replayStatus.Value = repTask.IsCompletedSuccessfully ? repTask.Result : null;
                _loading.Value = false;
            });
        });
    }

    private void LaunchReplay()
    {
        if (_launchingReplay.Peek() || GameId <= 0) return;
        _launchingReplay.Value = true;
        _replayMsg.Value = "正在请求客户端启动回放…";
        long gid = GameId;
        string key = CurrentLoadKey();
        ILolBackend backend = Backend;

        _ = Task.Run(async () =>
        {
            bool ok = false;
            string? err = null;
            try
            {
                ok = await backend.LaunchReplayAsync(gid).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                err = ex.Message;
            }
            finally
            {
                UiDispatcher.Post(() =>
                {
                    if (!_mounted || _loadedKey != key) return;
                    _launchingReplay.Value = false;
                    if (ok)
                    {
                        _replayMsg.Value = "已发起回放启动请求";
                        AppHost.Toast("回放启动", $"对局 #{gid} 已请求客户端启动 .rofl 回放", ToastTone.Success);
                    }
                    else
                    {
                        string msg = string.IsNullOrWhiteSpace(err) ? "回放未能启动，请检查客户端状态或版本是否匹配" : err;
                        _replayMsg.Value = msg;
                        AppHost.Toast("回放启动失败", msg, ToastTone.Warning);
                    }
                });
            }
        });
    }

    private Node BuildReplayBar(ReplayStatus? status)
    {
        bool available = status is { Available: true };
        bool watchable = status is { Watchable: true };
        bool hasMismatch = !string.IsNullOrWhiteSpace(status?.PatchMismatch);
        string badgeText = status is null ? "检测中"
            : watchable ? "可观看"
            : available ? (status.State is { Length: > 0 } st ? st : "可下载")
            : "暂无回放";
        string badgeCls = watchable ? "lol-tag lol-tag-positive"
            : available ? "lol-tag lol-tag-info"
            : "lol-tag";

        var infoParts = new List<Node>
        {
            new Text(".rofl 回放") { Class = "lol-h3" },
            new Div { Class = badgeCls, Children = [new Text(badgeText)] }
        };
        if (status is { DownloadProgress: > 0 and < 1 })
            infoParts.Add(new Text($"下载 {status.DownloadProgress * 100:0}%") { Class = "lol-caption lol-mono" });
        if (hasMismatch)
            infoParts.Add(new Div { Class = "lol-tag lol-tag-warning", Children = [new Text($"版本差异：{status!.PatchMismatch}")] });
        if (!string.IsNullOrEmpty(status?.Error))
            infoParts.Add(new Text(status.Error) { Class = "lol-caption lol-amber" });
        if (!string.IsNullOrEmpty(_replayMsg.Value))
            infoParts.Add(new Text(_replayMsg.Value) { Class = "lol-caption lol-accent" });

        return new Div
        {
            Class = "lol-row-between flex-wrap lol-panel-muted py-1.5 px-2.5",
            Children =
            [
                new Div { Class = "lol-row-wrap", Children = new NodeList(infoParts) },
                new AwA.Arc.Button
                {
                    Variant = watchable ? ButtonVariant.Primary : ButtonVariant.Secondary,
                    Size = ControlSize.Small,
                    Disabled = !available || _launchingReplay.Value,
                    OnClick = ev => LaunchReplay(),
                    Children = [new Icon(ArcIcons.Play) { Size = "12px" }, new Text(_launchingReplay.Value ? "启动中…" : watchable ? "观看回放" : "启动/下载回放")]
                }
            ]
        };
    }

    private static readonly List<SegmentedOption> _winProbModeOptions =
    [
        new("curve", "曲线"),
        new("dual", "双轨"),
        new("momentum", "波动")
    ];

    private Node BuildWinProbPanel(MatchTimeline tl)
    {
        var curve = WinProbEngine.ComputeCurve(tl);
        if (curve.Count < 2) return new Div();

        var turning = WinProbEngine.FindTurningPoints(tl, curve);
        string mode = _winProbMode.Value;
        double finalProb = curve[^1].BlueWinProb * 100.0;
        double peakBlue = curve.Max(c => c.BlueWinProb) * 100.0;
        double minBlue = curve.Min(c => c.BlueWinProb) * 100.0;

        var legendItems = new List<Node>
        {
            new Div
            {
                Key = "wp-lg-blue",
                Class = "lol-row-tight",
                Children =
                [
                    new Div { Class = "lol-winprob-swatch lol-winprob-swatch-blue" },
                    new Text(mode == "momentum" ? "蓝方正向波动" : "蓝方占优 (>50%)") { Class = "lol-caption" }
                ]
            },
            new Div
            {
                Key = "wp-lg-red",
                Class = "lol-row-tight",
                Children =
                [
                    new Div { Class = "lol-winprob-swatch lol-winprob-swatch-red" },
                    new Text(mode == "momentum" ? "红方正向波动" : "红方占优 (<50%)") { Class = "lol-caption" }
                ]
            }
        };
        if (mode == "dual")
        {
            legendItems.Add(new Div
            {
                Key = "wp-lg-gold",
                Class = "lol-row-tight",
                Children =
                [
                    new Div { Class = "lol-winprob-swatch lol-winprob-swatch-gold" },
                    new Text("经济差叠加（归一化）") { Class = "lol-caption" }
                ]
            });
        }
        legendItems.Add(new Div
        {
            Key = "wp-lg-turn",
            Class = "lol-row-tight",
            Children =
            [
                new Div { Class = "lol-winprob-swatch lol-winprob-swatch-amber" },
                new Text("关键转折点（点击/拖动图面定位游标）") { Class = "lol-caption" }
            ]
        });

        var children = new List<Node>
        {
            new Div
            {
                Class = "lol-row-between flex-wrap gap-2",
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-wrap gap-2",
                        Children =
                        [
                            new Icon(ArcIcons.TrendingUp) { Size = "14px" },
                            new Text("胜率走势（16 特征模型）") { Class = "lol-h3" },
                            new Div
                            {
                                Class = finalProb >= 50 ? "lol-pill lol-pill-blue lol-mono" : "lol-pill lol-pill-red lol-mono",
                                Children = [new Text($"终局蓝方 {finalProb:0}%")]
                            },
                            new Text($"峰值 {peakBlue:0}% / 最低 {minBlue:0}%") { Class = "lol-caption lol-mono" }
                        ]
                    },
                    new SegmentedControl
                    {
                        Size = ControlSize.Small,
                        Options = _winProbModeOptions,
                        Value = mode,
                        ValueChanged = v => _winProbMode.Value = v
                    }
                ]
            },
            new WinProbChartLeaf
            {
                Key = $"wp-chart-{tl.GameId}",
                Timeline = tl,
                Curve = curve,
                TurningPoints = turning,
                Mode = mode,
                SeekSeconds = _seekSeconds.Value,
                IsDark = IsDark,
                OnSeek = s => _seekSeconds.Value = s
            },
            new Div
            {
                Class = "lol-winprob-legend",
                Children = new NodeList(legendItems)
            }
        };

        if (turning.Count > 0)
        {
            var tpChips = turning.Select((tp, idx) =>
            {
                double deltaPts = tp.DeltaBlue * 100.0;
                string sign = deltaPts >= 0 ? "+" : "";
                string tagCls = deltaPts >= 0 ? "lol-tag lol-tag-info cursor-pointer" : "lol-tag lol-tag-negative cursor-pointer";
                return (Node)new Div
                {
                    Key = $"tp-{idx}-{tp.Minute}",
                    Class = tagCls,
                    Style = "height:auto;padding:3px 8px;gap:5px;",
                    OnClick = ev => _seekSeconds.Value = tp.Minute * 60.0,
                    Children =
                    [
                        new Div
                        {
                            Class = deltaPts >= 0 ? "lol-turn-badge lol-turn-badge-blue" : "lol-turn-badge lol-turn-badge-red",
                            Children = [new Text((idx + 1).ToString(CultureInfo.InvariantCulture))]
                        },
                        new Text($"{tp.Minute:D2}:00") { Class = "lol-mono font-bold" },
                        new Text($"{sign}{deltaPts:0}%") { Class = "lol-mono" },
                        new Text(tp.Description)
                    ]
                };
            }).ToList();

            children.Add(new Div
            {
                Class = "lol-row-wrap",
                Children =
                [
                    new Text("转折点：") { Class = "lol-caption" },
                    ..tpChips
                ]
            });
        }
        else
        {
            children.Add(new Text("本局走势平稳，无 ≥10% 单分钟剧烈转折。") { Class = "lol-caption" });
        }

        return new Div
        {
            Class = "lol-panel-muted gap-2",
            Children = new NodeList(children)
        };
    }

    private Node BuildDeathAttributionPanel(MatchSummary detail, MatchTimeline tl)
    {
        if (tl.Frames.Count == 0 || tl.Events.Count == 0) return new Div();

        var paired = LineupPairing.PairSeatsWithPlayers(tl.Participants, detail.Participants);
        int subjectPid = 0;
        if (!string.IsNullOrWhiteSpace(SubjectPuuid))
        {
            foreach (var (pid, mp) in paired)
            {
                if (string.Equals(mp.Puuid, SubjectPuuid, StringComparison.OrdinalIgnoreCase))
                {
                    subjectPid = pid;
                    break;
                }
            }
        }
        if (subjectPid == 0)
            subjectPid = LineupPairing.RealSeats(tl.Participants).FirstOrDefault()?.ParticipantId ?? 0;
        if (subjectPid <= 0) return new Div();

        var posByPid = new Dictionary<int, string>();
        foreach (var (pid, mp) in paired)
            posByPid[pid] = mp.Position;
        bool hasLanes = detail.QueueId is not (450 or 900 or 1700 or 1710);

        var deaths = DeathAttributionEngine.AnalyzeDeaths(tl, subjectPid, posByPid, hasLanes);
        if (deaths.Count == 0) return new Div();

        int solo = deaths.Count(d => d.Kind == "Solo");
        int isolated = deaths.Count(d => d.Kind == "Isolated");
        int ganked = deaths.Count(d => d.Kind == "Ganked");
        int fight = deaths.Count(d => d.Kind == "Fight");
        int collapse = deaths.Count(d => d.Kind == "Collapse");
        int other = deaths.Count(d => d.Kind is not ("Solo" or "Isolated" or "Ganked" or "Fight" or "Collapse"));
        int traded = deaths.Count(d => d.Traded);

        paired.TryGetValue(subjectPid, out MatchParticipant? subjPlayer);
        string who = subjPlayer?.DisplayRiotId ?? $"座位 {subjectPid}";

        var summaryChips = new List<Node>
        {
            new Div { Key = "da-solo", Class = solo > 0 ? "lol-pill lol-pill-red" : "lol-pill", Children = [new Text($"单杀 {solo}") { Class = "lol-mono" }] },
            new Div { Key = "da-iso", Class = isolated > 0 ? "lol-pill lol-pill-amber" : "lol-pill", Children = [new Text($"孤立 {isolated}") { Class = "lol-mono" }] },
            new Div { Key = "da-gank", Class = ganked > 0 ? "lol-pill lol-pill-amber" : "lol-pill", Children = [new Text($"被抓 {ganked}") { Class = "lol-mono" }] },
            new Div { Key = "da-fight", Class = "lol-pill", Children = [new Text($"团战 {fight}") { Class = "lol-mono" }] },
            new Div { Key = "da-col", Class = "lol-pill", Children = [new Text($"队友先崩 {collapse}") { Class = "lol-mono" }] },
            new Div { Key = "da-trd", Class = traded > 0 ? "lol-pill lol-pill-win" : "lol-pill", Children = [new Text($"换回资源 {traded}") { Class = "lol-mono" }] }
        };
        if (other > 0)
            summaryChips.Add(new Div { Key = "da-oth", Class = "lol-pill", Children = [new Text($"其他 {other}") { Class = "lol-mono" }] });

        var entryChips = deaths.Select((d, idx) => (Node)new Div
        {
            Key = $"de-{idx}-{d.TimeSeconds}",
            Class = d.Kind is "Solo" or "Isolated" ? "lol-tag lol-tag-negative cursor-pointer"
                : d.Traded ? "lol-tag lol-tag-positive cursor-pointer"
                : "lol-tag cursor-pointer",
            Style = "height:auto;padding:2px 7px;gap:4px;",
            OnClick = ev => _seekSeconds.Value = d.TimeSeconds,
            Children =
            [
                new Text(FormatUtils.ClockOf(d.TimeSeconds)) { Class = "lol-mono font-bold" },
                new Text(d.Summary)
            ]
        }).ToList();

        return new Div
        {
            Class = "lol-panel-muted gap-2",
            Children =
            [
                new Div
                {
                    Class = "lol-row-between flex-wrap",
                    Children =
                    [
                        new Text($"阵亡归因分析 · {who}（共 {deaths.Count} 次）") { Class = "lol-h3" },
                        new Text("点击任意时间点可跳转回放游标") { Class = "lol-caption" }
                    ]
                },
                new Div { Class = "lol-row-wrap", Children = new NodeList(summaryChips) },
                new Div { Class = "lol-row-wrap", Children = new NodeList(entryChips) }
            ]
        };
    }

    private static double? ComputeZScore(int subjectPid, IReadOnlyDictionary<int, double> values)
    {
        if (!values.TryGetValue(subjectPid, out double selfVal) || !double.IsFinite(selfVal))
            return null;
        if (values.Count < 2)
            return null;

        double sum = 0;
        int n = 0;
        foreach (double v in values.Values)
        {
            if (double.IsFinite(v)) { sum += v; n++; }
        }
        if (n < 2) return null;
        double mean = sum / n;
        double sq = 0;
        foreach (double v in values.Values)
        {
            if (double.IsFinite(v))
            {
                double d = v - mean;
                sq += d * d;
            }
        }
        double std = Math.Sqrt(sq / n);
        if (std < 1e-6 || !double.IsFinite(std)) return null;
        return Math.Clamp((selfVal - mean) / std, -3.5, 3.5);
    }

    private static string SignedScoreText(double value) =>
        value > 0.005 ? string.Create(CultureInfo.InvariantCulture, $"+{value:F2}")
        : value < -0.005 ? string.Create(CultureInfo.InvariantCulture, $"{value:F2}")
        : "0.00";

    private Node BuildRoleSubScoresPanel(MatchSummary detail, MatchTimeline tl, IReadOnlyList<TeamfightSummary> fights)
    {
        if (detail.Participants.Count < 2) return new Div();

        var paired = LineupPairing.PairSeatsWithPlayers(tl.Participants, detail.Participants);
        if (paired.Count < 2) return new Div();

        int subjectPid = 0;
        if (!string.IsNullOrWhiteSpace(SubjectPuuid))
        {
            foreach (var (pid, mp) in paired)
            {
                if (string.Equals(mp.Puuid, SubjectPuuid, StringComparison.OrdinalIgnoreCase))
                {
                    subjectPid = pid;
                    break;
                }
            }
        }
        if (subjectPid == 0)
            subjectPid = LineupPairing.RealSeats(tl.Participants).FirstOrDefault()?.ParticipantId ?? 0;
        if (subjectPid <= 0 || !paired.TryGetValue(subjectPid, out MatchParticipant? subjPlayer))
            return new Div();

        bool hasLanes = detail.QueueId is not (450 or 900 or 1700 or 1710);
        double durMin = Math.Max(1.0, detail.DurationMinutes);

        var posByPid = new Dictionary<int, string>();
        var teamByPid = new Dictionary<int, int>();
        foreach (MatchTimelineParticipant tp in tl.Participants)
        {
            if (tp.ParticipantId > 0 && tp.Team > 0)
                teamByPid[tp.ParticipantId] = tp.Team;
        }
        foreach (var (pid, mp) in paired)
        {
            posByPid[pid] = FormatUtils.NormalizePosition(mp.Position);
            if (!teamByPid.ContainsKey(pid) && mp.Team is > 0)
                teamByPid[pid] = mp.Team.Value;
        }

        var kpMap = new Dictionary<int, double>();
        var dpgMap = new Dictionary<int, double>();
        var dpmDeathsMap = new Dictionary<int, double>();
        var gpmMap = new Dictionary<int, double>();
        var csmMap = new Dictionary<int, double>();
        var objDmgMap = new Dictionary<int, double>();
        var objPartMap = new Dictionary<int, double>();
        var visMap = new Dictionary<int, double>();
        var cwMap = new Dictionary<int, double>();
        var goldDiff14Map = new Dictionary<int, double>();
        var xpDiff14Map = new Dictionary<int, double>();
        var csDiff14Map = new Dictionary<int, double>();
        var laneDeathMap = new Dictionary<int, double>();
        var fightAbsMap = new Dictionary<int, double>();
        var fightFirstDeathMap = new Dictionary<int, double>();
        var gankMap = new Dictionary<int, double>();
        var roamMap = new Dictionary<int, double>();

        int totalElites = tl.Events.Count(e => e.Type == "ELITE_MONSTER_KILL");
        var laneDeathSum = new Dictionary<int, double>();
        if (tl.Frames.Count > 0 && tl.Events.Count > 0)
        {
            foreach (int pid in paired.Keys)
            {
                var pDeaths = DeathAttributionEngine.AnalyzeDeaths(tl, pid, posByPid, hasLanes);
                double sum = 0;
                foreach (DeathAttributionEntry d in pDeaths)
                {
                    if (d.TimeSeconds < DeathAttributionEngine.LanePhaseSeconds)
                        sum += d.PenaltyScore;
                }
                laneDeathSum[pid] = sum;
            }
        }

        int frameIdx14 = tl.Frames.Count > 0 ? Math.Min(13, tl.Frames.Count - 1) : -1;
        MatchTimelineFrame? frame14 = frameIdx14 >= 0 ? tl.Frames[frameIdx14] : null;
        bool hasAnyControlWards = paired.Values.Any(p => p.VisionWardsBought > 0);

        foreach (var (pid, mp) in paired)
        {
            if (mp.KillParticipation is { } kp) kpMap[pid] = kp;
            if (mp.GoldEarned > 0) dpgMap[pid] = mp.DamageDealt / (double)mp.GoldEarned;
            dpmDeathsMap[pid] = mp.Deaths / durMin;
            gpmMap[pid] = mp.GoldEarned / durMin;
            csmMap[pid] = mp.Cs / durMin;
            objDmgMap[pid] = mp.TowerDamage / durMin;
            visMap[pid] = mp.VisionScore / durMin;
            if (hasAnyControlWards) cwMap[pid] = mp.VisionWardsBought / durMin;

            if (totalElites > 0)
            {
                int participated = tl.Events.Count(e =>
                    e.Type == "ELITE_MONSTER_KILL"
                    && (e.KillerId == pid || e.AssistIds.Contains(pid)));
                objPartMap[pid] = participated / (double)totalElites;
            }

            if (hasLanes && frame14 is not null && pid >= 1 && pid <= frame14.Gold.Count)
            {
                string pos = posByPid.GetValueOrDefault(pid, "");
                int myTeam = teamByPid.GetValueOrDefault(pid, 0);
                int oppPid = 0;
                if (pos.Length > 0 && myTeam > 0)
                {
                    foreach (var (otherPid, otherPos) in posByPid)
                    {
                        if (otherPid != pid && otherPos == pos && teamByPid.GetValueOrDefault(otherPid, 0) != myTeam)
                        {
                            oppPid = otherPid;
                            break;
                        }
                    }
                }
                if (oppPid >= 1 && oppPid <= frame14.Gold.Count)
                {
                    goldDiff14Map[pid] = frame14.Gold[pid - 1] - frame14.Gold[oppPid - 1];
                    if (frame14.Xp is { } xpList && pid <= xpList.Count && oppPid <= xpList.Count)
                        xpDiff14Map[pid] = xpList[pid - 1] - xpList[oppPid - 1];
                    else if (pid <= frame14.Level.Count && oppPid <= frame14.Level.Count)
                        xpDiff14Map[pid] = frame14.Level[pid - 1] - frame14.Level[oppPid - 1];
                    if (frame14.Cs is { } csList && pid <= csList.Count && oppPid <= csList.Count)
                        csDiff14Map[pid] = csList[pid - 1] - csList[oppPid - 1];
                }
            }

            if (hasLanes)
            {
                laneDeathMap[pid] = laneDeathSum.GetValueOrDefault(pid, 0.0);
                string pos = posByPid.GetValueOrDefault(pid, "");
                int earlyImpact = tl.Events.Count(e =>
                    e.Type == "CHAMPION_KILL"
                    && e.Seconds < DeathAttributionEngine.LanePhaseSeconds
                    && (e.KillerId == pid || e.AssistIds.Contains(pid)));
                if (pos == "JUNGLE")
                    gankMap[pid] = earlyImpact;
                else if (pos is "MIDDLE" or "UTILITY")
                    roamMap[pid] = earlyImpact;
            }

            if (fights.Count > 0)
            {
                int absent = 0;
                int firstDeath = 0;
                foreach (TeamfightSummary f in fights)
                {
                    bool involved = f.Kills.Any(k => k.KillerId == pid || k.VictimId == pid || k.AssistIds.Contains(pid));
                    if (!involved) absent++;
                    if (f.Kills.Count > 0 && f.Kills[0].VictimId == pid) firstDeath++;
                }
                fightAbsMap[pid] = absent / (double)fights.Count;
                fightFirstDeathMap[pid] = firstDeath / (double)fights.Count;
            }
        }

        var zScores = new Dictionary<string, double?>
        {
            ["goldDiff14"] = ComputeZScore(subjectPid, goldDiff14Map),
            ["xpDiff14"] = ComputeZScore(subjectPid, xpDiff14Map),
            ["csDiff14"] = ComputeZScore(subjectPid, csDiff14Map),
            ["laneDeathResponsibility"] = ComputeZScore(subjectPid, laneDeathMap),
            ["killParticipation"] = ComputeZScore(subjectPid, kpMap),
            ["fightAbsenceRate"] = ComputeZScore(subjectPid, fightAbsMap),
            ["fightFirstDeathRate"] = ComputeZScore(subjectPid, fightFirstDeathMap),
            ["damagePerGold"] = ComputeZScore(subjectPid, dpgMap),
            ["deathsPerMin"] = ComputeZScore(subjectPid, dpmDeathsMap),
            ["gpm"] = ComputeZScore(subjectPid, gpmMap),
            ["csm"] = ComputeZScore(subjectPid, csmMap),
            ["objectiveDamagePerMin"] = ComputeZScore(subjectPid, objDmgMap),
            ["objectiveParticipation"] = ComputeZScore(subjectPid, objPartMap),
            ["visionPerMin"] = ComputeZScore(subjectPid, visMap),
            ["controlWardsPerMin"] = ComputeZScore(subjectPid, cwMap),
            ["gankKills"] = ComputeZScore(subjectPid, gankMap),
            ["roamKills"] = ComputeZScore(subjectPid, roamMap)
        };

        RoleSubScores sub = DeathAttributionEngine.ComputeRoleSubScores(subjPlayer.Position, hasLanes, zScores);
        var dims = new (string Key, string Label, double Score)[]
        {
            ("lane", "对线", sub.Lane),
            ("teamfight", "团战", sub.Teamfight),
            ("deathQuality", "阵亡质量", sub.DeathQuality),
            ("growth", "发育", sub.Growth),
            ("resources", "资源", sub.Resources),
            ("vision", "视野", sub.Vision),
            ("duty", "职责", sub.Duty)
        };

        var rows = dims.Select(d =>
        {
            double pct = Math.Clamp(50.0 + d.Score * 20.0, 4.0, 100.0);
            string fillColor = d.Score >= 0.35 ? "var(--lol-win)" : d.Score <= -0.35 ? "var(--lol-red)" : "var(--lol-accent)";
            string valCls = d.Score >= 0.35 ? "lol-win lol-mono text-xs" : d.Score <= -0.35 ? "lol-red lol-mono text-xs" : "lol-caption lol-mono";
            return (Node)new Div
            {
                Key = $"rs-{d.Key}",
                Class = "lol-subscore-row",
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-between",
                        Children =
                        [
                            new Text(d.Label) { Class = "lol-caption font-semibold" },
                            new Text(SignedScoreText(d.Score)) { Class = valCls }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-subscore-track",
                        Children =
                        [
                            new Div
                            {
                                Class = "lol-subscore-fill",
                                Style = string.Create(CultureInfo.InvariantCulture, $"width:{pct:F1}%;background:{fillColor};")
                            }
                        ]
                    }
                ]
            };
        }).ToList();

        string posText = hasLanes ? FormatUtils.PositionLabel(sub.Position) : "无分路模式";
        string overallCls = sub.Overall >= 0.35 ? "lol-pill lol-pill-win lol-mono"
            : sub.Overall <= -0.35 ? "lol-pill lol-pill-red lol-mono"
            : "lol-pill lol-pill-accent lol-mono";

        return new Div
        {
            Class = "lol-panel-muted gap-2",
            Children =
            [
                new Div
                {
                    Class = "lol-row-between flex-wrap",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-row-tight",
                            Children =
                            [
                                new Text($"七维分项评分 · {subjPlayer.DisplayRiotId}") { Class = "lol-h3" },
                                new Text($"（{posText} · 相对本局十人均值 Z 分）") { Class = "lol-caption" }
                            ]
                        },
                        new Div
                        {
                            Class = overallCls,
                            Children = [new Text($"综合 {SignedScoreText(sub.Overall)}")]
                        }
                    ]
                },
                new Div
                {
                    Class = "lol-subscore-grid",
                    Children = new NodeList(rows)
                }
            ]
        };
    }

    protected override Node Build()
    {
        if (_loading.Value)
            return new Div { Class = "lol-panel-muted", Children = [new Text("正在读取十人明细、时间线与本机录制…") { Class = "lol-caption" }] };

        string tab = _activeTab.Value;
        var tabBar = new Div
        {
            Class = "lol-row-between flex-wrap gap-2",
            Children =
            [
                new SegmentedControl
                {
                    Size = ControlSize.Small,
                    Options = _tabOptions,
                    Value = tab,
                    ValueChanged = v => _activeTab.Value = v
                },
                tab == "review"
                    ? new Text("14m 对位 · 大件节点 · 技能检查 · 视野分桶 · 翻盘窗口") { Class = "lol-caption" }
                    : tab == "coach"
                        ? new Text("BYOK 本地直连 · 精简战报流式复盘") { Class = "lol-caption" }
                        : tab == "highlights"
                            ? new Text("多杀 · 单杀 · 抢龙 · 翻盘窗口 · 回放目录") { Class = "lol-caption" }
                            : new Div()
            ]
        };

        if (tab == "review")
        {
            return new Div
            {
                Class = "lol-col gap-3",
                Children =
                [
                    BuildReplayBar(_replayStatus.Value),
                    tabBar,
                    new MatchReviewPanel
                    {
                        Key = $"mrp-{GameId}-{SubjectPuuid ?? ""}",
                        Backend = Backend,
                        GameId = GameId,
                        SubjectPuuid = SubjectPuuid,
                        IsDark = IsDark
                    }
                ]
            };
        }

        if (tab == "coach")
        {
            return new Div
            {
                Class = "lol-col gap-3",
                Children =
                [
                    BuildReplayBar(_replayStatus.Value),
                    tabBar,
                    new AiCoachPanel
                    {
                        Key = $"aic-{GameId}-{SubjectPuuid ?? ""}",
                        Backend = Backend,
                        GameId = GameId,
                        SubjectPuuid = SubjectPuuid,
                        IsDark = IsDark
                    }
                ]
            };
        }

        if (tab == "highlights")
        {
            return new Div
            {
                Class = "lol-col gap-3",
                Children =
                [
                    BuildReplayBar(_replayStatus.Value),
                    tabBar,
                    new HighlightBookmarksPanel
                    {
                        Key = $"hlp-{GameId}-{SubjectPuuid ?? ""}",
                        Backend = Backend,
                        GameId = GameId,
                        SubjectPuuid = SubjectPuuid,
                        OnSeek = s =>
                        {
                            _seekSeconds.Value = s;
                            _activeTab.Value = "minimap";
                        }
                    }
                ]
            };
        }

        MatchTimeline? tl = _timeline.Value;
        MatchSummary? detail = _detail.Value;
        if (tl is null || detail is null)
        {
            return new Div
            {
                Class = "lol-col gap-2",
                Children =
                [
                    BuildReplayBar(_replayStatus.Value),
                    tabBar,
                    new Div { Class = "lol-panel-muted", Children = [new Text("该对局暂无可用时间线数据（需客户端在线或处于演示模式）。可切至「复盘指标」查看基础分路基准与终局装备。") { Class = "lol-caption" }] }
                ]
            };
        }

        var fights = TeamfightAnalyzer.DetectTeamfights(tl);
        var sections = new List<Node>
        {
            BuildReplayBar(_replayStatus.Value),
            tabBar
        };

        switch (tab)
        {
            case "minimap":
                sections.Add(new MatchSpectatePanel
                {
                    Backend = Backend,
                    Match = detail,
                    Timeline = tl,
                    Fights = fights,
                    Recording = _recording.Value,
                    SelfPuuid = SubjectPuuid,
                    SelectedFightIndex = _selectedFight.Value,
                    SeekSeconds = _seekSeconds.Value,
                    IsDark = IsDark,
                    EncounterCounts = EncounterCounts ?? _encounterCounts.Value,
                    OnSelectFight = idx => _selectedFight.Value = idx,
                    OnSeekConsumed = () => _seekSeconds.Value = null
                });
                break;

            case "gold":
                sections.Add(BuildWinProbPanel(tl));
                sections.Add(new Div
                {
                    Class = "lol-panel-muted gap-2",
                    Children =
                    [
                        new Text("团队经济差走势（拖动游标可定位）") { Class = "lol-h3" },
                        new GoldDiffChartLeaf
                        {
                            Timeline = tl,
                            Seconds = _seekSeconds.Value ?? Math.Max(0, tl.DurationSeconds),
                            IsDark = IsDark,
                            OnSeek = s => _seekSeconds.Value = s
                        }
                    ]
                });
                break;

            case "fights":
                sections.Add(new TeamfightList
                {
                    Backend = Backend,
                    Match = detail,
                    Timeline = tl,
                    Fights = fights,
                    Recording = _recording.Value,
                    SelectedFightIndex = _selectedFight.Value,
                    OnSelectFight = idx => _selectedFight.Value = idx,
                    OnSeek = s => _seekSeconds.Value = s
                });
                break;

            case "deaths":
                sections.Add(BuildDeathAttributionPanel(detail, tl));
                break;

            default:
                sections.Add(new MatchSummaryStrip { Timeline = tl, Fights = fights });
                sections.Add(BuildRoleSubScoresPanel(detail, tl, fights));
                sections.Add(BuildWinProbPanel(tl));
                sections.Add(BuildDeathAttributionPanel(detail, tl));
                sections.Add(new MatchSpectatePanel
                {
                    Backend = Backend,
                    Match = detail,
                    Timeline = tl,
                    Fights = fights,
                    Recording = _recording.Value,
                    SelfPuuid = SubjectPuuid,
                    SelectedFightIndex = _selectedFight.Value,
                    SeekSeconds = _seekSeconds.Value,
                    IsDark = IsDark,
                    EncounterCounts = EncounterCounts ?? _encounterCounts.Value,
                    OnSelectFight = idx => _selectedFight.Value = idx,
                    OnSeekConsumed = () => _seekSeconds.Value = null
                });
                sections.Add(new TeamfightList
                {
                    Backend = Backend,
                    Match = detail,
                    Timeline = tl,
                    Fights = fights,
                    Recording = _recording.Value,
                    SelectedFightIndex = _selectedFight.Value,
                    OnSelectFight = idx => _selectedFight.Value = idx,
                    OnSeek = s => _seekSeconds.Value = s
                });
                break;
        }

        return new Div
        {
            Class = "lol-col gap-3",
            Children = new NodeList(sections)
        };
    }
}

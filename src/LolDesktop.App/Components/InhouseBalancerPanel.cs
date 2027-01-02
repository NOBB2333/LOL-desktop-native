using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Core.Logic.Tools;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// One-click 5v5 Practice Tool lobby creator + exact 2..10 player Inhouse team balancer
/// with editable/removable roster chips and offline manual player addition.
/// </summary>
public sealed partial class InhouseBalancerPanel : Component
{
    public AppState State { get; set; } = null!;

    protected override bool PropsEqual(Component other) => other is InhouseBalancerPanel o
        && ReferenceEquals(State, o.State);

    protected override void AdoptProps(Component other)
    {
        var o = (InhouseBalancerPanel)other;
        State = o.State;
    }

    private static readonly List<SelectOption> _roleOptions =
    [
        new("", "不限/补位"),
        new("TOP", "上路"),
        new("JUNGLE", "打野"),
        new("MIDDLE", "中路"),
        new("BOTTOM", "下路"),
        new("UTILITY", "辅助")
    ];

    private readonly State<string> _lobbyName = new("LolDesktop 5v5 训练营");
    private readonly State<bool> _creatingLobby = new(false);
    private readonly State<IReadOnlyList<InhousePlayerEntry>> _roster = new([]);
    private readonly State<bool> _rosterLoading = new(false);
    private readonly State<string?> _error = new((string?)null);

    private readonly State<string> _newRiotId = new("");
    private readonly State<double> _newRating = new(2200);
    private readonly State<string> _newRole = new("");

    private ILolBackend? _loadedBackend;
    private bool _mounted;

    protected override void OnMount()
    {
        _mounted = true;
        EnsureLoaded();
    }

    protected override void OnUnmount() => _mounted = false;

    private void EnsureLoaded()
    {
        if (!_mounted || State is null) return;
        ILolBackend backend = State.Backend;
        if (ReferenceEquals(_loadedBackend, backend)) return;
        _loadedBackend = backend;
        LoadRoster();
    }

    private void LoadRoster()
    {
        if (!_mounted || State is null || _rosterLoading.Peek()) return;
        _rosterLoading.Value = true;
        _error.Value = null;
        ILolBackend backend = State.Backend;

        _ = Task.Run(async () =>
        {
            IReadOnlyList<InhousePlayerEntry> items = [];
            string? err = null;
            try
            {
                items = await backend.GetInhouseRosterAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                err = ex.Message;
            }

            UiDispatcher.Post(() =>
            {
                if (!_mounted || !ReferenceEquals(State.Backend, backend)) return;
                _roster.Value = items;
                _error.Value = err;
                _rosterLoading.Value = false;
            });
        });
    }

    private void CreatePracticeTool()
    {
        if (_creatingLobby.Peek() || State is null) return;
        _creatingLobby.Value = true;
        string name = string.IsNullOrWhiteSpace(_lobbyName.Peek()) ? "LolDesktop 5v5 训练营" : _lobbyName.Peek().Trim();
        ILolBackend backend = State.Backend;

        _ = Task.Run(async () =>
        {
            ClientActionResult res;
            try
            {
                res = await backend.Create5v5PracticeToolAsync(name).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                res = new ClientActionResult(false, $"创建训练营失败：{ex.Message}");
            }

            UiDispatcher.Post(() =>
            {
                if (!_mounted) return;
                _creatingLobby.Value = false;
                AppHost.Toast(
                    res.Ok ? "已发送创建 5v5 训练营指令" : "创建训练营失败",
                    res.Message,
                    res.Ok ? ToastTone.Success : ToastTone.Warning);
            });
        });
    }

    private void AddManualPlayer()
    {
        var cur = _roster.Peek();
        if (cur.Count >= InhouseBalancer.MaxPlayers)
        {
            AppHost.Toast("人数已满", $"内战分队最多支持 {InhouseBalancer.MaxPlayers} 名玩家。", ToastTone.Warning);
            return;
        }
        string name = _newRiotId.Peek().Trim();
        if (name.Length == 0)
            name = $"玩家#{cur.Count + 1}";
        double rating = Math.Clamp(_newRating.Peek(), 0, 5000);
        string role = _newRole.Peek();

        var next = cur.ToList();
        next.Add(new InhousePlayerEntry(
            $"manual-{Guid.NewGuid():N}"[..14],
            name,
            Math.Round(rating),
            $"自定义 {rating:0}",
            role));
        _roster.Value = next;
        _newRiotId.Value = "";
    }

    private void RemovePlayer(string puuid)
    {
        var next = _roster.Peek().Where(p => !string.Equals(p.Puuid, puuid, StringComparison.Ordinal)).ToList();
        _roster.Value = next;
    }

    private static string FormatSplitForCopy(int rankIdx, InhouseBalanceOption opt)
    {
        string blueNames = string.Join("、", opt.BlueTeam.Select(p =>
            string.IsNullOrWhiteSpace(p.PrimaryRole) ? $"{p.RiotId}({p.Rating:0})" : $"{p.RiotId}[{FormatUtils.PositionLabel(p.PrimaryRole)}]({p.Rating:0})"));
        string redNames = string.Join("、", opt.RedTeam.Select(p =>
            string.IsNullOrWhiteSpace(p.PrimaryRole) ? $"{p.RiotId}({p.Rating:0})" : $"{p.RiotId}[{FormatUtils.PositionLabel(p.PrimaryRole)}]({p.Rating:0})"));
        return $"【方案 #{rankIdx + 1}】均分差 {opt.RatingDiff:F1} · 分路冲突 {opt.RoleConflicts}\n蓝方（均分 {opt.BlueAvg:F1}）：{blueNames}\n红方（均分 {opt.RedAvg:F1}）：{redNames}";
    }

    protected override Node Build()
    {
        _ = State.CurrentMode.Value;
        if (!ReferenceEquals(_loadedBackend, State.Backend))
            UiDispatcher.Post(EnsureLoaded);

        bool isFixture = State.CurrentMode.Value == DataMode.Fixture;
        IReadOnlyList<InhousePlayerEntry> roster = _roster.Value;
        bool loading = _rosterLoading.Value;
        bool creating = _creatingLobby.Value;
        IReadOnlyList<InhouseBalanceOption> options = InhouseBalancer.Balance(roster, topCount: 3);

        var root = new List<Node>();

        if (isFixture)
        {
            root.Add(new Div
            {
                Key = "ih-fixture-note",
                Class = "lol-banner-amber",
                Children =
                [
                    new Icon(ArcIcons.TriangleAlert) { Size = "14px", Class = "shrink-0 lol-amber" },
                    new Text("当前为演示预览模式，已预载 10 人示例名单，可直接体验精确枚举 126 种平衡分队方案。") { Class = "lol-caption lol-amber lol-grow" }
                ]
            });
        }

        // Top Action Card: Create 5v5 Practice Tool
        root.Add(new Div
        {
            Key = "ih-practice-card",
            Class = "lol-panel gap-2",
            Children =
            [
                new Div
                {
                    Class = "lol-row-between flex-wrap gap-2",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-col-tight",
                            Children =
                            [
                                new Text("一键创建 5v5 训练营") { Class = "lol-h2" },
                                new Text("通过官方 LCU 创建召唤师峡谷自定义训练房间，方便内战演练与测试。") { Class = "lol-caption" }
                            ]
                        },
                        new Div
                        {
                            Class = "lol-row-tight flex-wrap",
                            Children =
                            [
                                new AwA.Arc.Input
                                {
                                    Value = _lobbyName.Value,
                                    Placeholder = "房间名称…",
                                    Size = ControlSize.Small,
                                    Class = "w-52",
                                    ValueChanged = v => _lobbyName.Value = v
                                },
                                new AwA.Arc.Button
                                {
                                    Variant = ButtonVariant.Primary,
                                    Size = ControlSize.Small,
                                    Disabled = creating,
                                    OnClick = ev => { ev.StopPropagation(); CreatePracticeTool(); },
                                    Children =
                                    [
                                        new Icon(ArcIcons.Plus) { Size = "12px" },
                                        new Text(creating ? "创建中…" : "一键创建 5v5 训练营")
                                    ]
                                }
                            ]
                        }
                    ]
                }
            ]
        });

        // Roster Management Card
        var playerChips = new List<Node>(roster.Count);
        for (int i = 0; i < roster.Count; i++)
        {
            InhousePlayerEntry p = roster[i];
            string puuid = p.Puuid;
            string roleText = string.IsNullOrWhiteSpace(p.PrimaryRole) ? "补位" : FormatUtils.PositionLabel(p.PrimaryRole);
            playerChips.Add(new Div
            {
                Key = $"ih-p-{puuid}-{i}",
                Class = "lol-inhouse-chip",
                Children =
                [
                    p.ChampionId > 0
                        ? new AssetIcon { Key = $"ih-pi-{puuid}", Backend = State.Backend, Kind = "champion", AssetId = p.ChampionId, Label = p.RiotId, Size = "xs" }
                        : new Icon(ArcIcons.User) { Size = "13px", Class = "shrink-0" },
                    new Div
                    {
                        Class = "lol-col-tight min-w-0",
                        Children =
                        [
                            new Text(p.RiotId) { Class = "lol-caption font-semibold lol-truncate" },
                            new Text($"{roleText} · {p.RankLabel} · {p.Rating:0}") { Class = "lol-caption lol-mono lol-truncate" }
                        ]
                    },
                    new AwA.Arc.Button
                    {
                        Variant = ButtonVariant.Ghost,
                        Size = ControlSize.Small,
                        OnClick = ev => { ev.StopPropagation(); RemovePlayer(puuid); },
                        Children = [new Icon(ArcIcons.X) { Size = "12px" }]
                    }
                ]
            });
        }

        root.Add(new Div
        {
            Key = "ih-roster-card",
            Class = "lol-panel gap-3",
            Children =
            [
                new Div
                {
                    Class = "lol-row-between flex-wrap gap-2",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-row-tight",
                            Children =
                            [
                                new Icon(ArcIcons.Users) { Size = "15px" },
                                new Text($"10 人内战自动平衡分队器（当前 {roster.Count} / {InhouseBalancer.MaxPlayers}）") { Class = "lol-h2" }
                            ]
                        },
                        new Div
                        {
                            Class = "lol-row-tight",
                            Children =
                            [
                                new AwA.Arc.Button
                                {
                                    Variant = ButtonVariant.Ghost,
                                    Size = ControlSize.Small,
                                    Disabled = loading,
                                    OnClick = ev => { ev.StopPropagation(); LoadRoster(); },
                                    Children =
                                    [
                                        new Icon(ArcIcons.RefreshCw) { Size = "12px" },
                                        new Text(loading ? "读取中…" : "从房间重读")
                                    ]
                                },
                                new AwA.Arc.Button
                                {
                                    Variant = ButtonVariant.Ghost,
                                    Size = ControlSize.Small,
                                    Disabled = roster.Count == 0,
                                    OnClick = ev => { ev.StopPropagation(); _roster.Value = []; },
                                    Children = [new Text("清空名单")]
                                }
                            ]
                        }
                    ]
                },

                !string.IsNullOrWhiteSpace(_error.Value)
                    ? new Div { Class = "lol-banner-amber", Children = [new Text(_error.Value!) { Class = "lol-caption lol-amber lol-grow" }] }
                    : new Div(),

                playerChips.Count > 0
                    ? new Div { Class = "lol-inhouse-roster", Children = new NodeList(playerChips) }
                    : new Text("当前名单为空。请进入自定义房间后点击「从房间重读」，或在下方手动添加玩家。") { Class = "lol-caption" },

                // Manual add row
                new Div
                {
                    Class = "lol-panel-muted",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-row-wrap gap-2",
                            Children =
                            [
                                new Text("手动添加") { Class = "lol-caption lol-nowrap shrink-0" },
                                new AwA.Arc.Input
                                {
                                    Value = _newRiotId.Value,
                                    Placeholder = "玩家昵称#标签",
                                    Size = ControlSize.Small,
                                    Class = "w-44",
                                    ValueChanged = v => _newRiotId.Value = v
                                },
                                new NumberField
                                {
                                    Value = _newRating.Value,
                                    Min = 0,
                                    Max = 5000,
                                    Step = 50,
                                    ShowSteppers = true,
                                    Size = ControlSize.Small,
                                    Class = "w-28",
                                    ValueChanged = v => _newRating.Value = v
                                },
                                new Select
                                {
                                    Size = ControlSize.Small,
                                    Class = "w-28",
                                    Options = _roleOptions,
                                    Value = _newRole.Value,
                                    ValueChanged = v => _newRole.Value = v
                                },
                                new AwA.Arc.Button
                                {
                                    Variant = ButtonVariant.Secondary,
                                    Size = ControlSize.Small,
                                    Disabled = roster.Count >= InhouseBalancer.MaxPlayers,
                                    OnClick = ev => { ev.StopPropagation(); AddManualPlayer(); },
                                    Children = [new Icon(ArcIcons.Plus) { Size = "12px" }, new Text("添加成员")]
                                }
                            ]
                        }
                    ]
                }
            ]
        });

        // Top 3 Balanced Split Options
        if (options.Count == 0)
        {
            root.Add(new Div
            {
                Key = "ih-empty-splits",
                Class = "lol-panel",
                Children = [new Text("至少需要 2 名玩家才能计算平衡分队方案。") { Class = "lol-caption" }]
            });
            return new Div { Class = "lol-col gap-3", Children = new NodeList(root) };
        }

        var splitCards = new List<Node>(options.Count);
        for (int oi = 0; oi < options.Count; oi++)
        {
            int rankIdx = oi;
            InhouseBalanceOption opt = options[oi];
            string copyText = FormatSplitForCopy(rankIdx, opt);

            var blueNodes = opt.BlueTeam.Select((p, pi) => (Node)new Div
            {
                Key = $"ih-b-{rankIdx}-{pi}-{p.Puuid}",
                Class = "lol-row-between gap-2",
                Children =
                [
                    new Text(p.RiotId) { Class = "lol-caption font-semibold lol-truncate" },
                    new Text($"{(string.IsNullOrWhiteSpace(p.PrimaryRole) ? "补" : FormatUtils.PositionLabel(p.PrimaryRole))} · {p.Rating:0}") { Class = "lol-caption lol-mono shrink-0" }
                ]
            }).ToList();

            var redNodes = opt.RedTeam.Select((p, pi) => (Node)new Div
            {
                Key = $"ih-r-{rankIdx}-{pi}-{p.Puuid}",
                Class = "lol-row-between gap-2",
                Children =
                [
                    new Text(p.RiotId) { Class = "lol-caption font-semibold lol-truncate" },
                    new Text($"{(string.IsNullOrWhiteSpace(p.PrimaryRole) ? "补" : FormatUtils.PositionLabel(p.PrimaryRole))} · {p.Rating:0}") { Class = "lol-caption lol-mono shrink-0" }
                ]
            }).ToList();

            splitCards.Add(new Div
            {
                Key = $"ih-opt-{rankIdx}",
                Class = rankIdx == 0 ? "lol-split-card lol-split-card-best" : "lol-split-card",
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-between flex-wrap gap-2",
                        Children =
                        [
                            new Div
                            {
                                Class = "lol-row-tight flex-wrap",
                                Children =
                                [
                                    new Div { Class = rankIdx == 0 ? "lol-tag lol-tag-accent" : "lol-tag", Children = [new Text($"方案 #{rankIdx + 1}")] },
                                    new Div { Class = "lol-tag", Children = [new Text($"均分差 {opt.RatingDiff:F1}") { Class = "lol-mono" }] },
                                    new Div { Class = opt.RoleConflicts == 0 ? "lol-tag lol-tag-positive" : "lol-tag lol-tag-warning", Children = [new Text($"分路冲突 {opt.RoleConflicts}")] }
                                ]
                            },
                            new AwA.Arc.Button
                            {
                                Variant = ButtonVariant.Ghost,
                                Size = ControlSize.Small,
                                OnClick = ev =>
                                {
                                    ev.StopPropagation();
                                    _ = AppHost.CopyTextAsync(copyText);
                                },
                                Children = [new Icon(ArcIcons.Copy) { Size = "12px" }, new Text("复制分队方案")]
                            }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-split-teams",
                        Children =
                        [
                            new Div
                            {
                                Class = "lol-split-team lol-split-team-blue",
                                Children =
                                [
                                    new Div
                                    {
                                        Class = "lol-row-between",
                                        Children =
                                        [
                                            new Text("蓝方") { Class = "lol-blue" },
                                            new Text($"均分 {opt.BlueAvg:F1}") { Class = "lol-caption lol-mono" }
                                        ]
                                    },
                                    new Div { Class = "lol-col-tight", Children = new NodeList(blueNodes) }
                                ]
                            },
                            new Div
                            {
                                Class = "lol-split-team lol-split-team-red",
                                Children =
                                [
                                    new Div
                                    {
                                        Class = "lol-row-between",
                                        Children =
                                        [
                                            new Text("红方") { Class = "lol-red" },
                                            new Text($"均分 {opt.RedAvg:F1}") { Class = "lol-caption lol-mono" }
                                        ]
                                    },
                                    new Div { Class = "lol-col-tight", Children = new NodeList(redNodes) }
                                ]
                            }
                        ]
                    }
                ]
            });
        }

        root.Add(new Div
        {
            Key = "ih-splits",
            Class = "lol-col gap-2.5",
            Children = new NodeList(splitCards)
        });

        return new Div { Class = "lol-col gap-3", Children = new NodeList(root) };
    }
}

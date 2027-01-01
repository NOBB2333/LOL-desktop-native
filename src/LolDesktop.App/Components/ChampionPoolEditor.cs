using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Champions;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Always-editable priority champion pool editor with nickname search (ChampionNicknames.Matches),
/// honest candidate counts (up to 60 in a scrollable compact grid), numbered #1..#N priority chips
/// with move-left / move-right / move-to-top / remove actions, and confirm-protected clear.
/// Shows a "预配置" badge when IsActiveRule is false without blocking edits.
/// </summary>
public sealed partial class ChampionPoolEditor : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public IReadOnlyList<ChampionOverview> Catalog { get; set; } = [];
    public IReadOnlyList<int> SelectedIds { get; set; } = [];
    public string PoolTitle { get; set; } = "";
    public string AccentTagClass { get; set; } = "lol-tag-accent";
    public string EmptyHint { get; set; } = "";
    public bool IsActiveRule { get; set; } = true;
    public Action<int>? OnAdd { get; set; }
    public Action<int>? OnRemove { get; set; }
    public Action<int, int>? OnMove { get; set; }
    public Action<int>? OnMoveToTop { get; set; }
    public Action? OnClear { get; set; }

    protected override bool PropsEqual(Component other) => other is ChampionPoolEditor o
        && ReferenceEquals(Backend, o.Backend)
        && Catalog.Count == o.Catalog.Count
        && SameIds(SelectedIds, o.SelectedIds)
        && string.Equals(PoolTitle, o.PoolTitle, StringComparison.Ordinal)
        && string.Equals(AccentTagClass, o.AccentTagClass, StringComparison.Ordinal)
        && string.Equals(EmptyHint, o.EmptyHint, StringComparison.Ordinal)
        && IsActiveRule == o.IsActiveRule;

    protected override void AdoptProps(Component other)
    {
        var o = (ChampionPoolEditor)other;
        Backend = o.Backend;
        Catalog = o.Catalog;
        SelectedIds = o.SelectedIds;
        PoolTitle = o.PoolTitle;
        AccentTagClass = o.AccentTagClass;
        EmptyHint = o.EmptyHint;
        IsActiveRule = o.IsActiveRule;
        OnAdd = o.OnAdd;
        OnRemove = o.OnRemove;
        OnMove = o.OnMove;
        OnMoveToTop = o.OnMoveToTop;
        OnClear = o.OnClear;
    }

    private static bool SameIds(IReadOnlyList<int> a, IReadOnlyList<int> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    private const int MaxVisibleCandidates = 60;
    private readonly State<string> _query = new("");

    protected override Node Build()
    {
        var byId = new Dictionary<int, ChampionOverview>(Catalog.Count);
        foreach (ChampionOverview c in Catalog)
            byId.TryAdd(c.Id, c);

        var selectedSet = new HashSet<int>(SelectedIds);
        string q = _query.Value.Trim();

        var filtered = Catalog
            .Where(c => q.Length == 0 || ChampionNicknames.Matches(c.Name, c.Alias, q))
            .ToList();
        var shown = filtered.Take(MaxVisibleCandidates).ToList();

        // 1. Header
        var titleRow = new List<Node>(3)
        {
            new Text(string.IsNullOrWhiteSpace(PoolTitle) ? "英雄优先级" : PoolTitle) { Class = "lol-h2" },
            new Div
            {
                Key = "pool-cnt",
                Class = $"lol-tag {AccentTagClass}",
                Children = [new Text($"已选 {SelectedIds.Count} 位")]
            }
        };
        if (!IsActiveRule)
        {
            titleRow.Add(new Div
            {
                Key = "pool-precfg",
                Class = "lol-tag lol-tag-warning",
                Children = [new Text("预配置")]
            });
        }

        var header = new Div
        {
            Class = "lol-row-between flex-wrap",
            Children =
            [
                new Div { Class = "lol-row-wrap", Children = new NodeList(titleRow) },
                new ConfirmActionButton
                {
                    Key = "pool-clear",
                    Label = "清空",
                    ConfirmLabel = "确认清空",
                    Icon = ArcIcons.Trash2,
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    Disabled = SelectedIds.Count == 0,
                    OnConfirm = () => OnClear?.Invoke()
                }
            ]
        };

        // 2. Numbered #1..#N priority chips
        Node selectedNode;
        if (SelectedIds.Count == 0)
        {
            selectedNode = new Div
            {
                Class = "lol-panel-muted",
                Children =
                [
                    new Text(string.IsNullOrWhiteSpace(EmptyHint) ? "暂未添加英雄，点击下方候选英雄即可按顺序加入优先级。" : EmptyHint)
                    {
                        Class = "lol-caption"
                    }
                ]
            };
        }
        else
        {
            var chips = new List<Node>(SelectedIds.Count);
            for (int i = 0; i < SelectedIds.Count; i++)
            {
                int idx = i;
                int cid = SelectedIds[i];
                byId.TryGetValue(cid, out ChampionOverview? ov);
                string name = ov?.Name ?? $"#{cid}";

                chips.Add(new Div
                {
                    Key = $"sel-{cid}-{idx}",
                    Class = "lol-pool-order-chip",
                    Children =
                    [
                        new Div
                        {
                            Key = $"sel-rk-{cid}-{idx}",
                            Class = $"lol-tag {AccentTagClass}",
                            Children = [new Text($"#{idx + 1}") { Class = "lol-mono" }]
                        },
                        new AssetIcon
                        {
                            Key = $"sel-ic-{cid}-{idx}",
                            Backend = Backend,
                            Kind = "champion",
                            AssetId = cid,
                            Label = name,
                            Size = "xs"
                        },
                        new Text(name) { Class = "lol-caption font-semibold lol-nowrap" },
                        new AwA.Arc.Button
                        {
                            Key = $"sel-l-{cid}-{idx}",
                            Variant = ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            Disabled = idx == 0,
                            OnClick = ev =>
                            {
                                ev.StopPropagation();
                                OnMove?.Invoke(idx, -1);
                            },
                            Children = [new Icon(ArcIcons.ChevronLeft) { Size = "12px" }]
                        },
                        new AwA.Arc.Button
                        {
                            Key = $"sel-r-{cid}-{idx}",
                            Variant = ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            Disabled = idx == SelectedIds.Count - 1,
                            OnClick = ev =>
                            {
                                ev.StopPropagation();
                                OnMove?.Invoke(idx, 1);
                            },
                            Children = [new Icon(ArcIcons.ChevronRight) { Size = "12px" }]
                        },
                        new AwA.Arc.Button
                        {
                            Key = $"sel-top-{cid}-{idx}",
                            Variant = ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            Disabled = idx == 0,
                            OnClick = ev =>
                            {
                                ev.StopPropagation();
                                OnMoveToTop?.Invoke(idx);
                            },
                            Children = [new Text("置顶")]
                        },
                        new AwA.Arc.Button
                        {
                            Key = $"sel-rm-{cid}-{idx}",
                            Variant = ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            OnClick = ev =>
                            {
                                ev.StopPropagation();
                                OnRemove?.Invoke(cid);
                            },
                            Children = [new Icon(ArcIcons.X) { Size = "12px" }]
                        }
                    ]
                });
            }

            selectedNode = new Div
            {
                Class = "lol-row-wrap",
                Children = new NodeList(chips)
            };
        }

        // 3. Search bar + honest count
        var searchRow = new Div
        {
            Class = "lol-row-between flex-wrap",
            Children =
            [
                new Div
                {
                    Class = "lol-row-tight lol-grow min-w-0",
                    Children =
                    [
                        new Icon(ArcIcons.Search) { Size = "13px", Class = "shrink-0" },
                        new AwA.Arc.Input
                        {
                            Value = _query.Value,
                            Placeholder = "搜英雄中文名 / 英文名 / 拼音 / 别名（如 石头人、str、shitouren、ez）",
                            Size = ControlSize.Small,
                            Class = "lol-grow",
                            ValueChanged = v => _query.Value = v
                        },
                        q.Length > 0
                            ? new AwA.Arc.Button
                            {
                                Variant = ButtonVariant.Ghost,
                                Size = ControlSize.Small,
                                OnClick = ev =>
                                {
                                    ev.StopPropagation();
                                    _query.Value = "";
                                },
                                Children = [new Icon(ArcIcons.X) { Size = "12px" }]
                            }
                            : new Div()
                    ]
                },
                new Text($"显示 {shown.Count} / 共 {filtered.Count} 位") { Class = "lol-caption lol-mono lol-nowrap shrink-0" }
            ]
        };

        // 4. Scrollable compact clickable candidate grid (up to 60)
        Node candidateArea;
        if (Catalog.Count == 0)
        {
            candidateArea = new Div
            {
                Class = "lol-panel-muted",
                Children = [new Text("英雄目录尚未加载，请稍候或刷新页面。") { Class = "lol-caption" }]
            };
        }
        else if (shown.Count == 0)
        {
            candidateArea = new Div
            {
                Class = "lol-panel-muted",
                Children = [new Text($"没有匹配「{q}」的英雄。") { Class = "lol-caption" }]
            };
        }
        else
        {
            var candNodes = new List<Node>(shown.Count);
            for (int ci = 0; ci < shown.Count; ci++)
            {
                ChampionOverview c = shown[ci];
                int cid = c.Id;
                bool isSel = selectedSet.Contains(cid);
                candNodes.Add(new Div
                {
                    Key = $"cand-{cid}",
                    Class = isSel ? "lol-pool-cand-chip lol-pool-cand-chip-selected" : "lol-pool-cand-chip",
                    OnClick = ev =>
                    {
                        ev.StopPropagation();
                        if (isSel) OnRemove?.Invoke(cid);
                        else OnAdd?.Invoke(cid);
                    },
                    Children =
                    [
                        new AssetIcon
                        {
                            Key = $"cand-ic-{cid}",
                            Backend = Backend,
                            Kind = "champion",
                            AssetId = cid,
                            Label = c.Name,
                            Size = "xs"
                        },
                        new Text(c.Name) { Class = "lol-caption lol-truncate lol-grow" },
                        isSel ? new Icon(ArcIcons.Check) { Key = $"cand-chk-{cid}", Size = "12px", Class = "shrink-0" } : new Div()
                    ]
                });
            }

            candidateArea = new Div
            {
                Class = "lol-pool-cand-scroll",
                Children =
                [
                    new Div
                    {
                        Class = "lol-pool-grid",
                        Children = new NodeList(candNodes)
                    }
                ]
            };
        }

        return new Div
        {
            Class = "lol-panel gap-2",
            Children =
            [
                header,
                selectedNode,
                searchRow,
                candidateArea
            ]
        };
    }
}

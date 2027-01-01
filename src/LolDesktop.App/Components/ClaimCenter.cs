using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

public sealed partial class ClaimCenter : Component
{
    public ILolBackend Backend { get; set; } = null!;

    protected override bool PropsEqual(Component other) => other is ClaimCenter o && ReferenceEquals(Backend, o.Backend);

    protected override void AdoptProps(Component other)
    {
        var o = (ClaimCenter)other;
        bool backendChanged = !ReferenceEquals(o.Backend, Backend);
        Backend = o.Backend;
        if (backendChanged)
            Refresh();
    }

    private readonly State<ClaimSnapshot?> _snapshot = new((ClaimSnapshot?)null);
    private readonly State<bool> _busy = new(false);
    private readonly State<string> _status = new("");
    private readonly State<string> _filterSource = new("all");
    private readonly State<HashSet<string>> _selectedKeys = new(new HashSet<string>(StringComparer.Ordinal));
    private readonly State<ClaimOutcome?> _lastOutcome = new((ClaimOutcome?)null);
    private bool _mounted;

    protected override void OnMount()
    {
        _mounted = true;
        Refresh();
    }

    protected override void OnUnmount() => _mounted = false;

    private void Refresh()
    {
        _busy.Value = true;
        ILolBackend backend = Backend;
        _ = Task.Run(async () =>
        {
            ClaimSnapshot? snap = null;
            string? err = null;
            try
            {
                snap = await backend.GetClaimsAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                err = ex.Message;
            }
            finally
            {
                UiDispatcher.Post(() =>
                {
                    if (!_mounted) return;
                    if (snap is not null)
                    {
                        _snapshot.Value = snap;
                        var valid = snap.Items.Select(i => i.Key).ToHashSet(StringComparer.Ordinal);
                        var pruned = _selectedKeys.Peek().Where(valid.Contains).ToHashSet(StringComparer.Ordinal);
                        _selectedKeys.Value = pruned;
                    }
                    else if (!string.IsNullOrEmpty(err))
                    {
                        _status.Value = $"刷新失败：{err}";
                    }
                    _busy.Value = false;
                });
            }
        });
    }

    private void Claim(string source, IReadOnlyList<string>? keys = null)
    {
        if (_busy.Peek()) return;
        _busy.Value = true;
        _lastOutcome.Value = null;
        ILolBackend backend = Backend;
        _ = Task.Run(async () =>
        {
            ClaimOutcome? res = null;
            ClaimSnapshot? next = null;
            string? err = null;
            try
            {
                res = await backend.ClaimAsync(source, keys).ConfigureAwait(false);
                next = await backend.GetClaimsAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                err = ex.Message;
            }
            finally
            {
                UiDispatcher.Post(() =>
                {
                    if (!_mounted) return;
                    if (next is not null)
                    {
                        _snapshot.Value = next;
                        var valid = next.Items.Select(i => i.Key).ToHashSet(StringComparer.Ordinal);
                        var pruned = _selectedKeys.Peek().Where(valid.Contains).ToHashSet(StringComparer.Ordinal);
                        _selectedKeys.Value = pruned;
                    }
                    if (res is not null)
                    {
                        _lastOutcome.Value = res;
                        _status.Value = $"已领取 {res.ClaimedCount} 项，失败 {res.FailedCount} 项";
                    }
                    else if (!string.IsNullOrEmpty(err))
                    {
                        _status.Value = $"领取失败：{err}";
                    }
                    _busy.Value = false;
                });
            }
        });
    }

    private void ToggleKey(string key, bool isChecked)
    {
        var next = new HashSet<string>(_selectedKeys.Peek(), StringComparer.Ordinal);
        if (isChecked) next.Add(key);
        else next.Remove(key);
        _selectedKeys.Value = next;
    }

    private void ToggleSelectAllVisible(IReadOnlyList<ClaimItem> visible, bool selectAll)
    {
        var next = new HashSet<string>(_selectedKeys.Peek(), StringComparer.Ordinal);
        foreach (ClaimItem item in visible)
        {
            if (selectAll) next.Add(item.Key);
            else next.Remove(item.Key);
        }
        _selectedKeys.Value = next;
    }

    private static string SourceLabelOf(string source) => source switch
    {
        "mission" => "任务",
        "reward" => "奖励",
        "event" => "事件中心",
        _ => "全部"
    };

    protected override Node Build()
    {
        ClaimSnapshot? snap = _snapshot.Value;
        string filter = _filterSource.Value;
        bool busy = _busy.Value;
        bool isLive = Backend.Mode == DataMode.Live;
        HashSet<string> selected = _selectedKeys.Value;
        ClaimOutcome? outcome = _lastOutcome.Value;

        var allItems = snap?.Items ?? [];
        var items = allItems
            .Where(i => filter == "all" || i.Source == filter)
            .ToList();

        int missionCount = allItems.Count(i => i.Source == "mission");
        int rewardCount = allItems.Count(i => i.Source == "reward");
        int eventCount = allItems.Count(i => i.Source == "event");
        int selectedCount = selected.Count;
        bool allVisibleSelected = items.Count > 0 && items.All(i => selected.Contains(i.Key));

        var itemNodes = items.Select(i =>
        {
            bool isChecked = selected.Contains(i.Key);
            Node iconNode = !string.IsNullOrWhiteSpace(i.IconUrl)
                ? new AssetIcon { Key = $"cl-ic-{i.Key}", Backend = Backend, Kind = "claim", AssetPath = i.IconUrl, Label = i.SourceLabel, Size = "sm" }
                : new Div
                {
                    Key = $"cl-fb-{i.Key}",
                    Class = "lol-icon-frame lol-icon-sm",
                    Children = [new Icon(i.Source == "mission" ? ArcIcons.Check : i.Source == "event" ? ArcIcons.Sparkles : ArcIcons.Zap) { Key = $"cl-ico-{i.Key}", Size = "13px" }]
                };

            return (Node)new Div
            {
                Key = $"cl-{i.Key}",
                Class = "lol-row-between lol-panel-muted py-1.5 px-2.5 gap-2",
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-tight min-w-0 lol-grow",
                        Children =
                        [
                            new AwA.Arc.Checkbox
                            {
                                Key = $"cl-cb-{i.Key}",
                                Checked = isChecked,
                                Disabled = busy,
                                CheckedChanged = v => ToggleKey(i.Key, v)
                            },
                            iconNode,
                            new Div
                            {
                                Class = "lol-col-tight min-w-0 lol-grow",
                                Children =
                                [
                                    new Div
                                    {
                                        Class = "lol-row-tight",
                                        Children =
                                        [
                                            new Div { Class = "lol-tag lol-tag-info", Children = [new Text(i.SourceLabel)] },
                                            new Text(i.Title) { Class = "lol-h3 lol-truncate" }
                                        ]
                                    },
                                    new Text(i.Detail) { Class = "lol-caption lol-truncate" }
                                ]
                            }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-row-tight shrink-0",
                        Children =
                        [
                            new Text($"×{i.Count}") { Class = "lol-caption lol-mono" },
                            new AwA.Arc.Button
                            {
                                Key = $"cl-btn-{i.Key}",
                                Variant = ButtonVariant.Secondary,
                                Size = ControlSize.Small,
                                Disabled = busy,
                                OnClick = ev => Claim(i.Source, [i.Key]),
                                Children = [new Text("领取")]
                            }
                        ]
                    }
                ]
            };
        }).ToList();

        var children = new List<Node>
        {
            new Div
            {
                Class = "lol-row-between flex-wrap",
                Children =
                [
                    new Text($"一键领取奖励（待领 {snap?.Total ?? 0} 项）") { Class = "lol-h2" },
                    new Div
                    {
                        Class = "lol-row-wrap",
                        Children =
                        [
                            new AwA.Arc.Button { Variant = ButtonVariant.Ghost, Size = ControlSize.Small, Disabled = busy, OnClick = ev => Refresh(), Children = [new Icon(ArcIcons.RefreshCw) { Size = "12px" }, new Text("刷新")] },
                            new AwA.Arc.Button
                            {
                                Variant = ButtonVariant.Secondary,
                                Size = ControlSize.Small,
                                Disabled = busy || selectedCount == 0,
                                OnClick = ev => Claim("all", selected.ToList()),
                                Children = [new Text($"领取选中 ({selectedCount})")]
                            },
                            new AwA.Arc.Button
                            {
                                Variant = ButtonVariant.Primary,
                                Size = ControlSize.Small,
                                Disabled = busy || (snap?.Total ?? 0) == 0,
                                OnClick = ev => Claim("all"),
                                Children = [new Text("全部领取")]
                            }
                        ]
                    }
                ]
            }
        };

        if (!isLive)
        {
            children.Add(new Div
            {
                Class = "lol-banner-amber",
                Children =
                [
                    new Icon(ArcIcons.TriangleAlert) { Size = "14px", Class = "shrink-0 lol-amber" },
                    new Text("当前处于演示预览模式，领取操作仅模拟结果，不会影响真实游戏账号。") { Class = "lol-caption lol-amber lol-grow" }
                ]
            });
        }

        // Per-source quick claim buttons
        children.Add(new Div
        {
            Class = "lol-row-wrap",
            Children =
            [
                new AwA.Arc.Button
                {
                    Variant = ButtonVariant.Secondary,
                    Size = ControlSize.Small,
                    Disabled = busy || missionCount == 0,
                    OnClick = ev => Claim("mission"),
                    Children = [new Text($"领取任务 ({missionCount})")]
                },
                new AwA.Arc.Button
                {
                    Variant = ButtonVariant.Secondary,
                    Size = ControlSize.Small,
                    Disabled = busy || rewardCount == 0,
                    OnClick = ev => Claim("reward"),
                    Children = [new Text($"领取奖励 ({rewardCount})")]
                },
                new AwA.Arc.Button
                {
                    Variant = ButtonVariant.Secondary,
                    Size = ControlSize.Small,
                    Disabled = busy || eventCount == 0,
                    OnClick = ev => Claim("event"),
                    Children = [new Text($"领取事件中心 ({eventCount})")]
                }
            ]
        });

        children.Add(new Div
        {
            Class = "lol-row-between flex-wrap",
            Children =
            [
                new SegmentedControl
                {
                    Size = ControlSize.Small,
                    Options = [new("all", "全部"), new("mission", "任务"), new("reward", "奖励"), new("event", "事件中心")],
                    Value = filter,
                    ValueChanged = v => _filterSource.Value = v
                },
                items.Count > 0
                    ? new AwA.Arc.Checkbox
                    {
                        Checked = allVisibleSelected,
                        Disabled = busy,
                        Label = allVisibleSelected ? "取消全选当前列表" : "全选当前列表",
                        CheckedChanged = v => ToggleSelectAllVisible(items, v)
                    }
                    : new Div()
            ]
        });

        children.Add(items.Count > 0
            ? new Div { Class = "lol-col gap-1.5", Children = new NodeList(itemNodes) }
            : new Text("当前没有可领取的奖励项目。") { Class = "lol-caption" });

        if (!string.IsNullOrEmpty(_status.Value))
            children.Add(new Text(_status.Value) { Class = "lol-caption lol-accent" });

        if (outcome is { Claimed.Count: > 0 })
        {
            var resultNodes = outcome.Claimed.Select((r, idx) => (Node)new Div
            {
                Key = $"cr-{r.Source}-{r.Id}-{idx}",
                Class = "lol-row-between lol-panel-muted py-1 px-2",
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-tight min-w-0 lol-grow",
                        Children =
                        [
                            new Div { Class = r.Ok ? "lol-tag lol-tag-positive" : "lol-tag lol-tag-negative", Children = [new Text(r.Ok ? "成功" : "失败")] },
                            new Div { Class = "lol-tag", Children = [new Text(SourceLabelOf(r.Source))] },
                            new Text(r.Title) { Class = "lol-caption font-semibold lol-truncate" }
                        ]
                    },
                    new Text(r.Ok ? (r.Detail ?? "已领取") : (r.Reason ?? "领取失败"))
                    {
                        Class = r.Ok ? "lol-caption lol-win shrink-0" : "lol-caption lol-red shrink-0"
                    }
                ]
            }).ToList();

            children.Add(new Div
            {
                Class = "lol-col gap-1 pt-1",
                Children =
                [
                    new Text($"最近领取明细（成功 {outcome.ClaimedCount} / 失败 {outcome.FailedCount}）") { Class = "lol-h3" },
                    ..resultNodes
                ]
            });
        }

        return new Div
        {
            Class = "lol-panel gap-3",
            Children = new NodeList(children)
        };
    }
}

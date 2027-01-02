using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Tools;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Loot batch manager (filter, keep-1-unowned, persistent whitelist, disenchant preview &amp; confirm,
/// chest/orb one-click open) + Blue Essence store 0-1 knapsack optimizer.
/// </summary>
public sealed partial class LootAndStorePanel : Component
{
    public AppState State { get; set; } = null!;

    protected override bool PropsEqual(Component other) => other is LootAndStorePanel o
        && ReferenceEquals(State, o.State);

    protected override void AdoptProps(Component other)
    {
        var o = (LootAndStorePanel)other;
        State = o.State;
    }

    private static readonly List<SegmentedOption> _subTabOptions =
    [
        new("loot", "战利品批量管理"),
        new("store", "蓝精商城 0-1 背包")
    ];

    private static readonly List<SegmentedOption> _filterOptions =
    [
        new("champions", "仅英雄碎片"),
        new("all", "全部可分解")
    ];

    private static readonly List<SegmentedOption> _strategyOptions =
    [
        new("max-count", "解锁最多英雄"),
        new("max-be", "最大化蓝精利用")
    ];

    private readonly State<string> _subTab = new("loot");
    private readonly State<string> _lootFilter = new("champions");
    private readonly State<bool> _keepOneUnowned = new(true);
    private readonly State<IReadOnlyList<LootItemSummary>> _lootItems = new([]);
    private readonly State<bool> _lootLoading = new(false);
    private readonly State<bool> _lootBusy = new(false);
    private readonly State<string?> _lootError = new((string?)null);

    private readonly State<int> _currentBe = new(0);
    private readonly State<int> _budgetBe = new(0);
    private readonly State<string> _strategy = new("max-count");
    private readonly State<IReadOnlyList<StoreChampionOffer>> _offers = new([]);
    private readonly State<bool> _storeLoading = new(false);
    private readonly State<string?> _storeError = new((string?)null);

    private ILolBackend? _loadedBackend;
    private bool _budgetInitialized;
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
        _budgetInitialized = false;
        LoadLoot();
        LoadStore();
    }

    private void LoadLoot()
    {
        if (!_mounted || State is null || _lootLoading.Peek()) return;
        _lootLoading.Value = true;
        _lootError.Value = null;
        ILolBackend backend = State.Backend;

        _ = Task.Run(async () =>
        {
            IReadOnlyList<LootItemSummary> items = [];
            string? err = null;
            try
            {
                items = await backend.GetLootItemsAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                err = ex.Message;
            }

            UiDispatcher.Post(() =>
            {
                if (!_mounted || !ReferenceEquals(State.Backend, backend)) return;
                _lootItems.Value = items;
                _lootError.Value = err;
                _lootLoading.Value = false;
            });
        });
    }

    private void LoadStore()
    {
        if (!_mounted || State is null || _storeLoading.Peek()) return;
        _storeLoading.Value = true;
        _storeError.Value = null;
        ILolBackend backend = State.Backend;

        _ = Task.Run(async () =>
        {
            int be = 0;
            IReadOnlyList<StoreChampionOffer> offers = [];
            string? err = null;
            try
            {
                (be, offers) = await backend.GetStoreChampionOffersAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                err = ex.Message;
            }

            UiDispatcher.Post(() =>
            {
                if (!_mounted || !ReferenceEquals(State.Backend, backend)) return;
                _currentBe.Value = be;
                if (!_budgetInitialized)
                {
                    _budgetBe.Value = be;
                    _budgetInitialized = true;
                }
                _offers.Value = offers;
                _storeError.Value = err;
                _storeLoading.Value = false;
            });
        });
    }

    private void ToggleWhitelist(string lootId)
    {
        if (string.IsNullOrWhiteSpace(lootId)) return;
        AppConfig cfg = State.Config;
        var list = (cfg.LootDisenchantWhitelist ?? []).ToList();
        int idx = list.FindIndex(k => string.Equals(k, lootId, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) list.RemoveAt(idx);
        else list.Add(lootId);
        cfg.LootDisenchantWhitelist = list;
        State.SaveConfig(cfg);
    }

    private void ExecutePlan(LootDisenchantPlan plan)
    {
        if (_lootBusy.Peek() || plan.Items.Count == 0) return;
        _lootBusy.Value = true;
        ILolBackend backend = State.Backend;

        _ = Task.Run(async () =>
        {
            ClientActionResult res;
            try
            {
                res = await backend.ExecuteDisenchantPlanAsync(plan).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                res = new ClientActionResult(false, $"批量分解失败：{ex.Message}");
            }

            UiDispatcher.Post(() =>
            {
                if (!_mounted) return;
                _lootBusy.Value = false;
                AppHost.Toast(
                    res.Ok ? "批量分解已完成" : "批量分解失败",
                    res.Message,
                    res.Ok ? ToastTone.Success : ToastTone.Warning);
                if (res.Ok)
                {
                    LoadLoot();
                    LoadStore();
                }
            });
        });
    }

    private void OpenBox(LootItemSummary item)
    {
        if (_lootBusy.Peek()) return;
        _lootBusy.Value = true;
        ILolBackend backend = State.Backend;
        string recipe = !string.IsNullOrWhiteSpace(item.DisenchantRecipeName)
            ? item.DisenchantRecipeName
            : $"{item.LootName}_OPEN";

        _ = Task.Run(async () =>
        {
            ClientActionResult res;
            try
            {
                res = await backend.OpenLootBoxAsync(item.LootId, recipe, Math.Max(1, item.Count)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                res = new ClientActionResult(false, $"开启失败：{ex.Message}");
            }

            UiDispatcher.Post(() =>
            {
                if (!_mounted) return;
                _lootBusy.Value = false;
                AppHost.Toast(
                    res.Ok ? "已开启战利品" : "开启失败",
                    res.Message,
                    res.Ok ? ToastTone.Success : ToastTone.Warning);
                if (res.Ok)
                    LoadLoot();
            });
        });
    }

    private static bool IsOpenableChest(LootItemSummary item)
    {
        string type = (item.Type ?? "").ToUpperInvariant();
        string cat = (item.DisplayCategories ?? "").ToUpperInvariant();
        string name = (item.LootName ?? "").ToUpperInvariant();
        if (LootAndStoreOptimizer.IsChampionShard(item)) return false;
        if (string.Equals(item.LootId, "MATERIAL_key", StringComparison.OrdinalIgnoreCase)) return false;
        if (name.Contains("KEY", StringComparison.Ordinal) && !name.Contains("CHEST", StringComparison.Ordinal)) return false;
        return type.Contains("CHEST", StringComparison.Ordinal)
            || cat.Contains("CHEST", StringComparison.Ordinal)
            || name.Contains("ORB", StringComparison.Ordinal)
            || name.Contains("CAPSULE", StringComparison.Ordinal)
            || name.Contains("CHEST", StringComparison.Ordinal);
    }

    private Node BuildLootTab()
    {
        IReadOnlyList<LootItemSummary> items = _lootItems.Value;
        bool onlyChamp = _lootFilter.Value == "champions";
        bool keepOne = _keepOneUnowned.Value;
        bool loading = _lootLoading.Value;
        bool busy = _lootBusy.Value;
        var whitelistList = State.Config.LootDisenchantWhitelist ?? [];
        var whitelist = new HashSet<string>(whitelistList, StringComparer.OrdinalIgnoreCase);

        LootDisenchantPlan plan = LootAndStoreOptimizer.BuildDisenchantPlan(
            items,
            whitelistList,
            keepOneUnowned: keepOne,
            onlyChampionShards: onlyChamp);

        var planById = plan.Items.ToDictionary(p => p.LootId, StringComparer.OrdinalIgnoreCase);
        int shardUnits = items.Where(i => i.DisenchantValue > 0 && !i.IsNoDisenchant).Sum(i => Math.Max(0, i.Count));
        int chestUnits = items.Where(IsOpenableChest).Sum(i => Math.Max(0, i.Count));

        var body = new List<Node>
        {
            // Summary KPIs
            new Div
            {
                Key = "lt-kpis",
                Class = "lol-kpi-grid-4",
                Children =
                [
                    new Div
                    {
                        Class = "lol-kpi",
                        Children =
                        [
                            new Text("可分解碎片数") { Class = "lol-kpi-label" },
                            new Text($"{shardUnits}") { Class = "lol-kpi-value lol-mono" },
                            new Text($"本次计划分解 {plan.TotalUnits} 份") { Class = "lol-kpi-sub" }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-kpi",
                        Children =
                        [
                            new Text("宝箱 / 法球数") { Class = "lol-kpi-label" },
                            new Text($"{chestUnits}") { Class = "lol-kpi-value lol-mono" },
                            new Text("支持一键开到底") { Class = "lol-kpi-sub" }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-kpi",
                        Children =
                        [
                            new Text("预计获得蓝精") { Class = "lol-kpi-label" },
                            new Text($"+{plan.TotalBlueEssence:N0}") { Class = "lol-kpi-value lol-mono lol-blue" },
                            new Text(plan.TotalOrangeEssence > 0 ? $"另有橙精 +{plan.TotalOrangeEssence:N0}" : "仅含本次计划项") { Class = "lol-kpi-sub" }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-kpi",
                        Children =
                        [
                            new Text("跳过与保护") { Class = "lol-kpi-label" },
                            new Text($"{plan.SkippedCount}") { Class = "lol-kpi-value lol-mono" },
                            new Text($"白名单 {whitelist.Count} 项") { Class = "lol-kpi-sub" }
                        ]
                    }
                ]
            },

            // Controls bar
            new Div
            {
                Key = "lt-controls",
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
                                Class = "lol-row-wrap",
                                Children =
                                [
                                    new SegmentedControl
                                    {
                                        Size = ControlSize.Small,
                                        Options = _filterOptions,
                                        Value = _lootFilter.Value,
                                        ValueChanged = v => _lootFilter.Value = v
                                    },
                                    new AwA.Arc.Switch
                                    {
                                        Label = "保留未拥有英雄各 1 份",
                                        Checked = keepOne,
                                        CheckedChanged = v => _keepOneUnowned.Value = v
                                    }
                                ]
                            },
                            new Div
                            {
                                Class = "lol-row-tight flex-wrap",
                                Children =
                                [
                                    new AwA.Arc.Button
                                    {
                                        Variant = ButtonVariant.Ghost,
                                        Size = ControlSize.Small,
                                        Disabled = loading,
                                        OnClick = ev => { ev.StopPropagation(); LoadLoot(); },
                                        Children =
                                        [
                                            new Icon(ArcIcons.RefreshCw) { Size = "12px" },
                                            new Text(loading ? "刷新中…" : "刷新")
                                        ]
                                    },
                                    new ConfirmActionButton
                                    {
                                        Key = "lt-exec-plan",
                                        Label = plan.TotalUnits > 0 ? $"批量分解计划 ({plan.TotalUnits})" : "无可执行分解项",
                                        ConfirmLabel = $"确认分解 {plan.TotalUnits} 份",
                                        ConfirmHint = $"预计获得蓝精 +{plan.TotalBlueEssence:N0}" + (plan.TotalOrangeEssence > 0 ? $"、橙精 +{plan.TotalOrangeEssence:N0}" : ""),
                                        Icon = ArcIcons.Trash2,
                                        Variant = ButtonVariant.Primary,
                                        Size = ControlSize.Small,
                                        Disabled = busy || plan.TotalUnits == 0,
                                        OnConfirm = () => ExecutePlan(plan)
                                    }
                                ]
                            }
                        ]
                    },
                    plan.Items.Count > 0
                        ? new Div
                        {
                            Class = "lol-panel-muted py-1.5 px-2.5",
                            Children =
                            [
                                new Text($"分解预览：{string.Join("、", plan.Items.Take(5).Select(p => $"{p.LootName}×{p.RepeatCount}"))}{(plan.Items.Count > 5 ? $" 等 {plan.Items.Count} 项" : "")}")
                                {
                                    Class = "lol-caption"
                                }
                            ]
                        }
                        : new Div()
                ]
            }
        };

        if (!string.IsNullOrWhiteSpace(_lootError.Value))
        {
            body.Add(new Div
            {
                Class = "lol-banner-amber",
                Children = [new Text($"加载战利品失败：{_lootError.Value}") { Class = "lol-caption lol-amber lol-grow" }]
            });
        }

        if (loading && items.Count == 0)
        {
            body.Add(new Div { Class = "lol-panel-muted", Children = [new Text("正在读取客户端战利品…") { Class = "lol-caption" }] });
            return new Div { Class = "lol-col gap-3", Children = new NodeList(body) };
        }

        if (items.Count == 0)
        {
            body.Add(new Div { Class = "lol-panel", Children = [new Text("暂无战利品条目，请先连接客户端或切换至演示预览模式。") { Class = "lol-caption" }] });
            return new Div { Class = "lol-col gap-3", Children = new NodeList(body) };
        }

        var rows = new List<Node>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            LootItemSummary item = items[i];
            string lid = item.LootId;
            string dispName = string.IsNullOrWhiteSpace(item.LocalizedName) ? item.LootName : item.LocalizedName;
            bool isChamp = LootAndStoreOptimizer.IsChampionShard(item);
            bool isWhite = whitelist.Contains(lid);
            bool isOpenable = IsOpenableChest(item);
            bool inPlan = planById.TryGetValue(lid, out LootDisenchantPlanItem? planItem);

            var badges = new List<Node>
            {
                new Div { Class = isChamp ? "lol-tag lol-tag-info" : "lol-tag", Children = [new Text(isChamp ? "英雄碎片" : isOpenable ? "宝箱/法球" : "战利品")] },
                new Div { Class = "lol-tag", Children = [new Text($"×{item.Count}") { Class = "lol-mono" }] }
            };
            if (isChamp)
                badges.Add(new Div { Class = item.IsOwnedChampion ? "lol-tag lol-tag-positive" : "lol-tag lol-tag-warning", Children = [new Text(item.IsOwnedChampion ? "已拥有" : "未拥有")] });
            if (item.IsNoDisenchant)
                badges.Add(new Div { Class = "lol-tag", Children = [new Text("不可分解")] });
            if (isWhite)
                badges.Add(new Div { Class = "lol-tag lol-tag-accent", Children = [new Text("白名单保护")] });

            var rightActions = new List<Node>();
            if (inPlan && planItem is not null)
            {
                rightActions.Add(new Div
                {
                    Class = "lol-tag lol-tag-positive",
                    Children = [new Text($"分解×{planItem.RepeatCount} (+{planItem.ExpectedEssence})") { Class = "lol-mono" }]
                });
            }
            if (isOpenable && item.Count > 0)
            {
                rightActions.Add(new AwA.Arc.Button
                {
                    Variant = ButtonVariant.Primary,
                    Size = ControlSize.Small,
                    Disabled = busy,
                    OnClick = ev => { ev.StopPropagation(); OpenBox(item); },
                    Children = [new Icon(ArcIcons.Package) { Size = "12px" }, new Text("一键开到底")]
                });
            }
            if (!item.IsNoDisenchant && item.DisenchantValue > 0)
            {
                rightActions.Add(new AwA.Arc.Button
                {
                    Variant = isWhite ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = ev => { ev.StopPropagation(); ToggleWhitelist(lid); },
                    Children =
                    [
                        new Icon(isWhite ? ArcIcons.ShieldCheck : ArcIcons.Lock) { Size = "12px" },
                        new Text(isWhite ? "取消保护" : "加入白名单")
                    ]
                });
            }

            rows.Add(new Div
            {
                Key = $"lt-row-{lid}-{i}",
                Class = inPlan ? "lol-loot-row lol-loot-row-planned" : "lol-loot-row",
                Children =
                [
                    new Div
                    {
                        Class = "lol-col-tight min-w-0 lol-grow",
                        Children =
                        [
                            new Div
                            {
                                Class = "lol-row-wrap",
                                Children =
                                [
                                    new Text(dispName) { Class = "lol-h3 lol-truncate" },
                                    new Div { Class = "lol-row-tight flex-wrap", Children = new NodeList(badges) }
                                ]
                            },
                            new Text(inPlan && planItem is not null
                                ? planItem.Reason
                                : item.DisenchantValue > 0
                                    ? $"单件分解值 {item.DisenchantValue} {(LootAndStoreOptimizer.IsBlueEssenceItem(item) ? "蓝精" : "橙精")}"
                                    : item.ItemDesc)
                            {
                                Class = "lol-caption lol-truncate"
                            }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-row-tight flex-wrap shrink-0",
                        Children = new NodeList(rightActions)
                    }
                ]
            });
        }

        body.Add(new Div
        {
            Key = "lt-list",
            Class = "lol-panel gap-2",
            Children =
            [
                new Div
                {
                    Class = "lol-row-between",
                    Children =
                    [
                        new Text($"战利品清单（共 {items.Count} 项）") { Class = "lol-h2" },
                        new Text("白名单变更自动保存到本机配置") { Class = "lol-caption" }
                    ]
                },
                new Div { Class = "lol-loot-list", Children = new NodeList(rows) }
            ]
        });

        return new Div { Class = "lol-col gap-3", Children = new NodeList(body) };
    }

    private Node BuildStoreTab()
    {
        int currentBe = _currentBe.Value;
        int budgetBe = _budgetBe.Value;
        string strategy = _strategy.Value;
        IReadOnlyList<StoreChampionOffer> offers = _offers.Value;
        bool loading = _storeLoading.Value;

        BeShopPlan plan = strategy == "max-be"
            ? LootAndStoreOptimizer.SolveMaxBeUtilization(offers, budgetBe)
            : LootAndStoreOptimizer.SolveMaxChampions(offers, budgetBe);

        var body = new List<Node>
        {
            new Div
            {
                Key = "st-kpis",
                Class = "lol-kpi-grid-4",
                Children =
                [
                    new Div
                    {
                        Class = "lol-kpi",
                        Children =
                        [
                            new Text("当前账号蓝精") { Class = "lol-kpi-label" },
                            new Text($"{currentBe:N0}") { Class = "lol-kpi-value lol-mono lol-blue" },
                            new Text("商城实时余额") { Class = "lol-kpi-sub" }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-kpi",
                        Children =
                        [
                            new Text("计划花费蓝精") { Class = "lol-kpi-label" },
                            new Text($"{plan.SpentBe:N0}") { Class = "lol-kpi-value lol-mono lol-accent" },
                            new Text($"预算 {plan.BudgetBe:N0}") { Class = "lol-kpi-sub" }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-kpi",
                        Children =
                        [
                            new Text("剩余蓝精") { Class = "lol-kpi-label" },
                            new Text($"{plan.RemainingBe:N0}") { Class = "lol-kpi-value lol-mono" },
                            new Text(plan.BudgetBe > 0 ? $"利用率 {plan.SpentBe * 100.0 / plan.BudgetBe:F1}%" : "—") { Class = "lol-kpi-sub" }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-kpi",
                        Children =
                        [
                            new Text("可解锁英雄数") { Class = "lol-kpi-label" },
                            new Text($"{plan.SelectedChampions.Count}") { Class = "lol-kpi-value lol-mono lol-win" },
                            new Text(plan.Strategy == "max-be-approx" ? "大预算近似最优" : "精确最优解") { Class = "lol-kpi-sub" }
                        ]
                    }
                ]
            },

            new Div
            {
                Key = "st-controls",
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
                                Class = "lol-row-wrap",
                                Children =
                                [
                                    new Text("预算蓝精") { Class = "lol-caption lol-nowrap" },
                                    new NumberField
                                    {
                                        Value = budgetBe,
                                        Min = 0,
                                        Max = 500000,
                                        Step = 450,
                                        ShowSteppers = true,
                                        Size = ControlSize.Small,
                                        Class = "w-36",
                                        ValueChanged = v => _budgetBe.Value = Math.Max(0, (int)Math.Round(v))
                                    },
                                    new AwA.Arc.Button
                                    {
                                        Variant = ButtonVariant.Ghost,
                                        Size = ControlSize.Small,
                                        OnClick = ev => { ev.StopPropagation(); _budgetBe.Value = _currentBe.Peek(); },
                                        Children = [new Text("重置为当前蓝精")]
                                    }
                                ]
                            },
                            new Div
                            {
                                Class = "lol-row-tight flex-wrap",
                                Children =
                                [
                                    new SegmentedControl
                                    {
                                        Size = ControlSize.Small,
                                        Options = _strategyOptions,
                                        Value = strategy,
                                        ValueChanged = v => _strategy.Value = v
                                    },
                                    new AwA.Arc.Button
                                    {
                                        Variant = ButtonVariant.Ghost,
                                        Size = ControlSize.Small,
                                        Disabled = loading,
                                        OnClick = ev => { ev.StopPropagation(); LoadStore(); },
                                        Children = [new Icon(ArcIcons.RefreshCw) { Size = "12px" }, new Text(loading ? "刷新中…" : "刷新")]
                                    }
                                ]
                            }
                        ]
                    }
                ]
            }
        };

        if (!string.IsNullOrWhiteSpace(_storeError.Value))
        {
            body.Add(new Div
            {
                Class = "lol-banner-amber",
                Children = [new Text($"加载商城数据失败：{_storeError.Value}") { Class = "lol-caption lol-amber lol-grow" }]
            });
        }

        var selectedCards = plan.SelectedChampions.Select((o, idx) => (Node)new Div
        {
            Key = $"st-sel-{o.ChampionId}-{idx}",
            Class = "lol-offer-card lol-offer-card-selected",
            Children =
            [
                new AssetIcon
                {
                    Key = $"st-si-{o.ChampionId}",
                    Backend = State.Backend,
                    Kind = "champion",
                    AssetId = o.ChampionId,
                    Label = o.Name,
                    Size = "md"
                },
                new Div
                {
                    Class = "lol-col-tight min-w-0 lol-grow",
                    Children =
                    [
                        new Text(o.Name) { Class = "lol-h3 lol-truncate" },
                        new Text($"{o.BlueEssenceCost:N0} 蓝精") { Class = "lol-caption lol-mono lol-blue" }
                    ]
                },
                new Icon(ArcIcons.Check) { Key = $"st-chk-{o.ChampionId}", Size = "13px", Class = "shrink-0 lol-win" }
            ]
        }).ToList();

        body.Add(new Div
        {
            Key = "st-plan",
            Class = "lol-panel gap-2",
            Children =
            [
                new Div
                {
                    Class = "lol-row-between flex-wrap",
                    Children =
                    [
                        new Text($"推荐购买清单（{plan.SelectedChampions.Count} 位 · 共 {plan.SpentBe:N0} 蓝精）") { Class = "lol-h2" },
                        new Text(strategy == "max-be" ? "0-1 背包精确动态规划" : "低价优先贪心最优") { Class = "lol-caption" }
                    ]
                },
                selectedCards.Count > 0
                    ? new Div { Class = "lol-offer-grid", Children = new NodeList(selectedCards) }
                    : new Text("当前预算不足以解锁任何未拥有英雄，或已全部拥有。") { Class = "lol-caption" }
            ]
        });

        var unownedOffers = offers.Where(o => !o.IsOwned && !o.IsFreeOrLoyalty).OrderBy(o => o.BlueEssenceCost).ThenBy(o => o.ChampionId).ToList();
        var selectedIds = new HashSet<int>(plan.SelectedChampions.Select(o => o.ChampionId));
        var catalogCards = unownedOffers.Select((o, idx) => (Node)new Div
        {
            Key = $"st-cat-{o.ChampionId}-{idx}",
            Class = selectedIds.Contains(o.ChampionId) ? "lol-offer-card lol-offer-card-selected" : "lol-offer-card",
            Children =
            [
                new AssetIcon
                {
                    Key = $"st-ci-{o.ChampionId}",
                    Backend = State.Backend,
                    Kind = "champion",
                    AssetId = o.ChampionId,
                    Label = o.Name,
                    Size = "sm"
                },
                new Div
                {
                    Class = "lol-col-tight min-w-0 lol-grow",
                    Children =
                    [
                        new Text(o.Name) { Class = "lol-caption font-semibold lol-truncate" },
                        new Text($"{o.BlueEssenceCost:N0} BE") { Class = "lol-caption lol-mono" }
                    ]
                }
            ]
        }).ToList();

        body.Add(new Div
        {
            Key = "st-catalog",
            Class = "lol-panel gap-2",
            Children =
            [
                new Text($"未拥有英雄池参考（{unownedOffers.Count} 位）") { Class = "lol-h3" },
                catalogCards.Count > 0
                    ? new Div { Class = "lol-offer-grid", Children = new NodeList(catalogCards) }
                    : new Text("暂无可购未拥有英雄。") { Class = "lol-caption" }
            ]
        });

        return new Div { Class = "lol-col gap-3", Children = new NodeList(body) };
    }

    protected override Node Build()
    {
        _ = State.CurrentMode.Value;
        _ = State.StateRev.Value;
        if (!ReferenceEquals(_loadedBackend, State.Backend))
            UiDispatcher.Post(EnsureLoaded);

        string tab = _subTab.Value;
        bool isFixture = State.CurrentMode.Value == DataMode.Fixture;

        var children = new List<Node>();
        if (isFixture)
        {
            children.Add(new Div
            {
                Key = "ls-fixture-note",
                Class = "lol-banner-amber",
                Children =
                [
                    new Icon(ArcIcons.TriangleAlert) { Size = "14px", Class = "shrink-0 lol-amber" },
                    new Text("当前为演示预览模式，分解/开箱与蓝精预算规划均基于模拟数据，不会操作真实战利品。") { Class = "lol-caption lol-amber lol-grow" }
                ]
            });
        }

        children.Add(new Div
        {
            Class = "lol-row-between flex-wrap gap-2",
            Children =
            [
                new SegmentedControl
                {
                    Size = ControlSize.Small,
                    Options = _subTabOptions,
                    Value = tab,
                    ValueChanged = v => _subTab.Value = v
                },
                new Text(tab == "loot" ? "严格遵守不可分解与白名单保护规则" : "仅做离线预算规划，不会自动购买") { Class = "lol-caption" }
            ]
        });

        children.Add(tab == "store" ? BuildStoreTab() : BuildLootTab());

        return new Div
        {
            Class = "lol-col gap-3",
            Children = new NodeList(children)
        };
    }
}

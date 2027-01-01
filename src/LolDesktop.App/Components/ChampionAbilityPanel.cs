using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Champions;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Champion ability detail panel honoring:
/// - Static bounded hot cache (200 entries) + Prefetch() for 0ms re-open with zero loading flash
/// - Parallel &amp; progressive load: LCU abilities render immediately; CDragon values patch in-place
/// - CancellationToken lifecycle bound to OnUnmount() and ChampionId changes
/// - Exact LCU spellKey slots (p/q/w/e/r) &amp; decimal cooldowns without padding zeros
/// - Compact "单技能详读 | 全套速览" switcher with cooldown previews on tabs
/// - Resets active tab to "q" &amp; collapses values table ONLY when ChampionId changes (preserved across slot switches)
/// </summary>
public sealed partial class ChampionAbilityPanel : Component
{
    private const int MaxCacheEntries = 200;

    private static readonly ConcurrentDictionary<(int BackendHash, int ChampionId), ChampionAbilities> _abilitiesCache = new();
    private static readonly ConcurrentQueue<(int BackendHash, int ChampionId)> _abilitiesOrder = new();
    private static readonly ConcurrentDictionary<(int BackendHash, int ChampionId), ChampionAbilityValues> _valuesCache = new();
    private static readonly ConcurrentQueue<(int BackendHash, int ChampionId)> _valuesOrder = new();

    private static readonly ConcurrentDictionary<(int BackendHash, int ChampionId), Task<ChampionAbilities?>> _inflightAbilities = new();
    private static readonly ConcurrentDictionary<(int BackendHash, int ChampionId), Task<ChampionAbilityValues?>> _inflightValues = new();

    private static readonly List<SegmentedOption> _viewModeOptions =
    [
        new("single", "单技能详读"),
        new("all", "全套速览")
    ];

    public static void Prefetch(ILolBackend? backend, int championId, string? alias)
    {
        if (backend is null || championId <= 0) return;
        var key = (RuntimeHelpers.GetHashCode(backend), championId);
        bool needAb = !_abilitiesCache.ContainsKey(key) && !_inflightAbilities.ContainsKey(key);
        bool hasAlias = !string.IsNullOrWhiteSpace(alias);
        bool needVal = hasAlias && !_valuesCache.ContainsKey(key) && !_inflightValues.ContainsKey(key);
        if (!needAb && !needVal) return;

        if (needAb)
        {
            Task<ChampionAbilities?> abTask = GetOrStartAbilitiesPrefetch(backend, key, championId);
            if (!hasAlias)
            {
                _ = abTask.ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully && t.Result is { Alias.Length: > 0 } ab)
                        _ = GetOrStartValuesPrefetch(backend, key, championId, ab.Alias);
                }, TaskScheduler.Default);
            }
        }

        if (needVal)
            _ = GetOrStartValuesPrefetch(backend, key, championId, alias!);
    }

    private static Task<ChampionAbilities?> GetOrStartAbilitiesPrefetch(
        ILolBackend backend,
        (int BackendHash, int ChampionId) key,
        int championId)
    {
        return _inflightAbilities.GetOrAdd(key, cacheKey => Task.Run(async () =>
        {
            try
            {
                ChampionAbilities? ab = await backend.GetChampionAbilitiesAsync(championId).ConfigureAwait(false);
                if (ab is not null) CacheAbilities(cacheKey, ab);
                return ab;
            }
            catch
            {
                return null;
            }
            finally
            {
                _inflightAbilities.TryRemove(cacheKey, out _);
            }
        }));
    }

    private static Task<ChampionAbilityValues?> GetOrStartValuesPrefetch(
        ILolBackend backend,
        (int BackendHash, int ChampionId) key,
        int championId,
        string alias)
    {
        return _inflightValues.GetOrAdd(key, cacheKey => Task.Run(async () =>
        {
            try
            {
                ChampionAbilityValues? vals = await backend.GetChampionAbilityValuesAsync(championId, alias).ConfigureAwait(false);
                if (vals is not null) CacheValues(cacheKey, vals);
                return vals;
            }
            catch
            {
                return null;
            }
            finally
            {
                _inflightValues.TryRemove(cacheKey, out _);
            }
        }));
    }

    private static void CacheAbilities((int BackendHash, int ChampionId) key, ChampionAbilities ab)
    {
        bool isNew = !_abilitiesCache.ContainsKey(key);
        _abilitiesCache[key] = ab;
        if (isNew) _abilitiesOrder.Enqueue(key);
        TrimCache(_abilitiesCache, _abilitiesOrder);
    }

    private static void CacheValues((int BackendHash, int ChampionId) key, ChampionAbilityValues vals)
    {
        bool isNew = !_valuesCache.ContainsKey(key);
        _valuesCache[key] = vals;
        if (isNew) _valuesOrder.Enqueue(key);
        TrimCache(_valuesCache, _valuesOrder);
    }

    private static void TrimCache<T>(
        ConcurrentDictionary<(int BackendHash, int ChampionId), T> cache,
        ConcurrentQueue<(int BackendHash, int ChampionId)> order)
    {
        int guard = MaxCacheEntries;
        while (cache.Count > MaxCacheEntries && guard-- > 0 && order.TryDequeue(out var oldKey))
            cache.TryRemove(oldKey, out _);
    }

    public ILolBackend Backend { get; set; } = null!;
    public int ChampionId { get; set; }
    public string ChampionAlias { get; set; } = "";

    protected override bool PropsEqual(Component other) => other is ChampionAbilityPanel o
        && ReferenceEquals(Backend, o.Backend)
        && ChampionId == o.ChampionId
        && string.Equals(ChampionAlias, o.ChampionAlias, StringComparison.Ordinal);

    protected override void AdoptProps(Component other)
    {
        var o = (ChampionAbilityPanel)other;
        bool backendChanged = !ReferenceEquals(o.Backend, Backend);
        bool champChanged = o.ChampionId != ChampionId;
        bool aliasChanged = !string.Equals(o.ChampionAlias, ChampionAlias, StringComparison.Ordinal);
        Backend = o.Backend;
        ChampionId = o.ChampionId;
        ChampionAlias = o.ChampionAlias;

        if (champChanged)
        {
            _activeSlot.Value = "q"; // INVARIANT: reset active tab to q on champion change!
            _valuesOpen.Value = false;
            TriggerLoad(force: false);
        }
        else if (backendChanged)
        {
            TriggerLoad(force: true);
        }
        else if (aliasChanged && !string.IsNullOrWhiteSpace(ChampionAlias) && _values.Peek() is null && !_valuesLoading.Peek())
        {
            StartValuesLoadOnly(ChampionAlias);
        }
    }

    private readonly State<string> _viewMode = new("single");
    private readonly State<string> _activeSlot = new("q");
    private readonly State<bool> _valuesOpen = new(false);
    private readonly State<bool> _loading = new(true);
    private readonly State<bool> _valuesLoading = new(false);
    private readonly State<string?> _loadError = new((string?)null);
    private readonly State<bool> _valuesUnavailable = new(false);
    private readonly State<ChampionAbilities?> _abilities = new((ChampionAbilities?)null);
    private readonly State<ChampionAbilityValues?> _values = new((ChampionAbilityValues?)null);

    private CancellationTokenSource? _loadCts;
    private int _loadedId = -1;
    private int _loadedBackendHash;
    private bool _mounted;

    protected override void OnMount()
    {
        _mounted = true;
        TriggerLoad(force: false);
    }

    protected override void OnUnmount()
    {
        _mounted = false;
        CancelPendingLoad();
    }

    private void CancelPendingLoad()
    {
        CancellationTokenSource? cts = _loadCts;
        _loadCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    private void StartValuesLoadOnly(string alias)
    {
        if (!_mounted || ChampionId <= 0 || Backend is null || string.IsNullOrWhiteSpace(alias)) return;
        int cid = ChampionId;
        ILolBackend backend = Backend;
        var key = (RuntimeHelpers.GetHashCode(backend), cid);

        if (_valuesCache.TryGetValue(key, out ChampionAbilityValues? cachedVals))
        {
            _values.Value = cachedVals;
            _valuesLoading.Value = false;
            _valuesUnavailable.Value = false;
            return;
        }

        _loadCts ??= new CancellationTokenSource();
        CancellationToken ct = _loadCts.Token;
        _valuesLoading.Value = true;
        _valuesUnavailable.Value = false;
        _ = RunValuesFetchAsync(backend, key, cid, alias, force: false, ct);
    }

    private void TriggerLoad(bool force)
    {
        if (Backend is null || ChampionId <= 0) return;
        int backendHash = RuntimeHelpers.GetHashCode(Backend);
        if (!force && _loadedId == ChampionId && _loadedBackendHash == backendHash) return;

        CancelPendingLoad();
        _loadedId = ChampionId;
        _loadedBackendHash = backendHash;

        int cid = ChampionId;
        string alias = ChampionAlias;
        ILolBackend backend = Backend;
        var key = (backendHash, cid);

        ChampionAbilities? cachedAb = force ? null : (_abilitiesCache.TryGetValue(key, out var a) ? a : null);
        ChampionAbilityValues? cachedVals = force ? null : (_valuesCache.TryGetValue(key, out var v) ? v : null);

        _loadError.Value = null;
        _valuesUnavailable.Value = false;

        if (cachedAb is not null)
        {
            // Synchronous hot-cache hit: 0 ms, zero loading flash!
            _abilities.Value = cachedAb;
            _loading.Value = false;
        }
        else
        {
            _abilities.Value = null;
            _loading.Value = true;
        }

        if (cachedVals is not null)
        {
            _values.Value = cachedVals;
            _valuesLoading.Value = false;
        }
        else
        {
            _values.Value = null;
            _valuesLoading.Value = false;
        }

        if (cachedAb is not null && cachedVals is not null) return;

        var cts = new CancellationTokenSource();
        _loadCts = cts;
        CancellationToken ct = cts.Token;

        string initialAlias = !string.IsNullOrWhiteSpace(cachedAb?.Alias) ? cachedAb!.Alias : alias;
        bool needAb = cachedAb is null;
        bool needVals = cachedVals is null;
        bool valsStarted = false;

        // Start CDragon values fetch in PARALLEL with LCU abilities when alias is known!
        if (needVals && !string.IsNullOrWhiteSpace(initialAlias))
        {
            valsStarted = true;
            _valuesLoading.Value = true;
            _ = RunValuesFetchAsync(backend, key, cid, initialAlias, force, ct);
        }

        if (needAb)
        {
            _ = Task.Run(async () =>
            {
                ChampionAbilities? ab = null;
                string? loadErr = null;
                try
                {
                    if (!force && _inflightAbilities.TryGetValue(key, out var inflight))
                        ab = await inflight.WaitAsync(ct).ConfigureAwait(false);
                    else
                    {
                        ab = await backend.GetChampionAbilitiesAsync(cid, ct).ConfigureAwait(false);
                        if (ab is not null) CacheAbilities(key, ab);
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    loadErr = ex.Message;
                }

                if (ct.IsCancellationRequested) return;

                UiDispatcher.Post(() =>
                {
                    if (!_mounted || ct.IsCancellationRequested || _loadedId != cid || _loadedBackendHash != backendHash)
                        return;

                    _abilities.Value = ab;
                    _loadError.Value = loadErr;
                    _loading.Value = false;

                    // If values fetch couldn't start earlier because ChampionAlias was empty, launch it now.
                    if (ab is not null && needVals && !valsStarted)
                    {
                        string effAlias = !string.IsNullOrWhiteSpace(ab.Alias) ? ab.Alias : alias;
                        if (!string.IsNullOrWhiteSpace(effAlias))
                        {
                            valsStarted = true;
                            _valuesLoading.Value = true;
                            _ = RunValuesFetchAsync(backend, key, cid, effAlias, force, ct);
                        }
                        else
                        {
                            _valuesLoading.Value = false;
                            _valuesUnavailable.Value = true;
                        }
                    }
                    else if (ab is null && valsStarted)
                    {
                        _valuesLoading.Value = false;
                    }
                });
            }, ct);
        }
        else if (needVals && !valsStarted)
        {
            _valuesUnavailable.Value = true;
        }
    }

    private Task RunValuesFetchAsync(
        ILolBackend backend,
        (int BackendHash, int ChampionId) key,
        int cid,
        string alias,
        bool force,
        CancellationToken ct)
    {
        return Task.Run(async () =>
        {
            ChampionAbilityValues? vals = null;
            bool failed = false;
            try
            {
                if (!force && _inflightValues.TryGetValue(key, out var inflight))
                    vals = await inflight.WaitAsync(ct).ConfigureAwait(false);
                else
                {
                    vals = await backend.GetChampionAbilityValuesAsync(cid, alias, ct).ConfigureAwait(false);
                    if (vals is not null) CacheValues(key, vals);
                }
                if (vals is null) failed = true;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                failed = true;
            }

            if (ct.IsCancellationRequested) return;

            UiDispatcher.Post(() =>
            {
                if (!_mounted || ct.IsCancellationRequested || _loadedId != cid || _loadedBackendHash != key.BackendHash)
                    return;

                if (vals is not null)
                    _values.Value = vals;
                _valuesLoading.Value = false;
                _valuesUnavailable.Value = failed;
            });
        }, ct);
    }

    private static string FormatCompactCooldown(IReadOnlyList<double> cooldowns, bool isPassive)
    {
        if (isPassive) return "被动";
        if (cooldowns.Count == 0) return "—";
        string formatted = AbilityTextFormatter.FormatNumbers(cooldowns).Replace(" / ", "/");
        return $"{formatted}s";
    }

    private static Node BuildValuesTable(
        IReadOnlyList<(string Key, ChampionAbilityValueEntry Entry)> refs,
        bool isOpen,
        Action toggle)
    {
        var nodes = new List<Node>
        {
            new Div
            {
                Class = "lol-ab-values-toggle",
                OnClick = ev => toggle(),
                Children =
                [
                    new Text($"这个技能用到的数值（{refs.Count} 项）") { Class = "lol-caption font-semibold" },
                    new Icon(isOpen ? ArcIcons.ChevronUp : ArcIcons.ChevronDown) { Size = "13px" }
                ]
            }
        };

        if (isOpen)
        {
            var rows = new List<Node>(refs.Count);
            foreach (var (key, entry) in refs)
            {
                string valueText = entry.Values.Count > 0
                    ? AbilityTextFormatter.FormatNumbers(entry.Values, asPercent: entry.Percent)
                    : !string.IsNullOrEmpty(entry.RatioStat)
                        ? $"按{AbilityTextFormatter.StatLabel(entry.RatioStat)}算"
                        : "—";
                string ratioText = entry.Values.Count > 0 ? AbilityTextFormatter.FormatRatios(entry) : "";

                rows.Add(new Div
                {
                    Key = $"abv-{key}",
                    Class = "lol-ab-values-row",
                    Children =
                    [
                        new Text(key) { Class = "lol-caption lol-mono lol-truncate" },
                        new Div
                        {
                            Class = "lol-row-tight shrink-0",
                            Children =
                            [
                                new Text(valueText) { Class = "lol-text-secondary lol-mono" },
                                !string.IsNullOrEmpty(ratioText)
                                    ? new Text(ratioText) { Class = "lol-accent text-xs lol-mono" }
                                    : new Div()
                            ]
                        }
                    ]
                });
            }

            nodes.Add(new Div { Class = "lol-ab-values-list", Children = new NodeList(rows) });
        }

        return new Div { Class = "lol-ab-values-box", Children = new NodeList(nodes) };
    }

    private Node BuildHeaderBar(bool valuesLoading, bool valuesUnavailable)
    {
        Node statusNode;
        if (valuesLoading)
        {
            statusNode = new Div
            {
                Key = "ab-val-loading",
                Class = "lol-tag lol-tag-info",
                Children = [new Text("正在补全逐级数值…")]
            };
        }
        else if (valuesUnavailable)
        {
            statusNode = new Div
            {
                Key = "ab-val-offline",
                Class = "lol-tag",
                Children = [new Text("离线数值模式")]
            };
        }
        else
        {
            statusNode = new Div { Key = "ab-val-ready" };
        }

        return new Div
        {
            Class = "lol-row-between flex-wrap",
            Children =
            [
                new SegmentedControl
                {
                    Size = ControlSize.Small,
                    Options = _viewModeOptions,
                    Value = _viewMode.Value,
                    ValueChanged = val => _viewMode.Value = val
                },
                statusNode
            ]
        };
    }

    private Node BuildAllMode(ChampionAbilities ab)
    {
        var rows = new List<Node>(ab.Spells.Count + 1);
        ChampionAbilityValues? allVals = _values.Value;

        if (ab.Passive is { } passive)
        {
            var valSet = allVals?.Spells.FirstOrDefault(s => string.Equals(s.Slot, "p", StringComparison.OrdinalIgnoreCase))?.Values;
            ResolvedAbilityText fmt = AbilityTextFormatter.Format(passive.Description, valSet);
            rows.Add(new Div
            {
                Key = $"aba-{ChampionId}-p",
                Class = "lol-ab-all-row cursor-pointer",
                OnClick = ev =>
                {
                    _activeSlot.Value = "p";
                    _viewMode.Value = "single";
                },
                Children =
                [
                    new AssetIcon { Backend = Backend, Kind = "path", AssetPath = passive.IconPath, Label = "P", Size = "md" },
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
                                    new Div { Key = $"aba-tag-{ChampionId}-p", Class = "lol-tag lol-tag-accent", Children = [new Text("P")] },
                                    new Text(passive.Name) { Class = "lol-h3" },
                                    new Div { Key = $"aba-kind-{ChampionId}-p", Class = "lol-tag", Children = [new Text("被动")] }
                                ]
                            },
                            new Text(fmt.PlainText) { Class = "lol-text-secondary" }
                        ]
                    }
                ]
            });
        }

        foreach (ChampionAbility sp in ab.Spells)
        {
            string capSlot = sp.Slot;
            var valSet = allVals?.Spells.FirstOrDefault(s => string.Equals(s.Slot, capSlot, StringComparison.OrdinalIgnoreCase))?.Values;
            string template = !string.IsNullOrWhiteSpace(sp.DynamicDescription) ? sp.DynamicDescription : sp.Description;
            ResolvedAbilityText fmt = AbilityTextFormatter.Format(template, valSet);
            string cdText = sp.Cooldown.Count > 0 ? FormatCompactCooldown(sp.Cooldown, isPassive: false) : "—";
            string costText = sp.Cost.Count > 0 ? AbilityTextFormatter.FormatNumbers(sp.Cost).Replace(" / ", "/") : "无消耗";
            string rangeText = sp.Range.Count > 0 ? AbilityTextFormatter.FormatNumbers(sp.Range).Replace(" / ", "/") : "—";

            rows.Add(new Div
            {
                Key = $"aba-{ChampionId}-{capSlot}",
                Class = "lol-ab-all-row cursor-pointer",
                OnClick = ev =>
                {
                    _activeSlot.Value = capSlot;
                    _viewMode.Value = "single";
                },
                Children =
                [
                    new AssetIcon { Key = $"aba-ic-{ChampionId}-{capSlot}", Backend = Backend, Kind = "path", AssetPath = sp.IconPath, Label = capSlot.ToUpperInvariant(), Size = "md" },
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
                                    new Div { Key = $"aba-tag-{ChampionId}-{capSlot}", Class = "lol-tag lol-tag-accent", Children = [new Text(capSlot.ToUpperInvariant())] },
                                    new Text(sp.Name) { Class = "lol-h3" },
                                    new Div { Key = $"aba-cd-{ChampionId}-{capSlot}", Class = "lol-tag", Children = [new Text($"CD {cdText}") { Class = "lol-mono" }] },
                                    new Div { Key = $"aba-cost-{ChampionId}-{capSlot}", Class = "lol-tag", Children = [new Text($"消耗 {costText}") { Class = "lol-mono" }] },
                                    new Div { Key = $"aba-rng-{ChampionId}-{capSlot}", Class = "lol-tag", Children = [new Text($"射程 {rangeText}") { Class = "lol-mono" }] }
                                ]
                            },
                            new Text(fmt.PlainText) { Class = "lol-text-secondary" }
                        ]
                    }
                ]
            });
        }

        if (_valuesUnavailable.Value)
        {
            rows.Add(new Div
            {
                Key = $"aba-offline-{ChampionId}",
                Class = "lol-ab-note-muted",
                Children = [new Text("当前为离线回退状态：未能获取 CommunityDragon 逐级数值（需联网），带 @…@ 的占位符已保留原文；技能名、描述、冷却、消耗与射程不受影响。") { Class = "lol-caption" }]
            });
        }

        return new Div { Class = "lol-ab-all-list", Children = new NodeList(rows) };
    }

    protected override Node Build()
    {
        if (_loading.Value)
            return new Div { Class = "lol-panel-muted", Children = [new Text("正在读取技能数据…") { Class = "lol-caption" }] };

        ChampionAbilities? ab = _abilities.Value;
        if (ab is null)
        {
            string? err = _loadError.Value;
            return new Div
            {
                Class = "lol-banner-amber",
                Children =
                [
                    new Div
                    {
                        Class = "lol-col-tight min-w-0 lol-grow",
                        Children =
                        [
                            new Text("未能读到技能资料：需要本机打开英雄联盟客户端（由客户端按你的语言提供文案）。") { Class = "lol-amber text-xs" },
                            new Text(!string.IsNullOrWhiteSpace(err) ? $"详情：{err}" : "离线时这一类数据暂不可用，但上方英雄列表与 OP.GG 统计不受影响。") { Class = "lol-caption" }
                        ]
                    },
                    new AwA.Arc.Button
                    {
                        Variant = ButtonVariant.Secondary,
                        Size = ControlSize.Small,
                        OnClick = ev => TriggerLoad(force: true),
                        Children = [new Text("重试")]
                    }
                ]
            };
        }

        bool valuesLoading = _valuesLoading.Value;
        bool valuesUnavailable = _valuesUnavailable.Value;
        Node headerBar = BuildHeaderBar(valuesLoading, valuesUnavailable);

        if (_viewMode.Value == "all")
        {
            return new Div
            {
                Class = "lol-panel-muted gap-2",
                Children = [headerBar, BuildAllMode(ab)]
            };
        }

        var tabItems = new List<(string Slot, string Label, string Name, string IconPath, string CdLabel)>();
        if (ab.Passive is not null)
            tabItems.Add(("p", "P", ab.Passive.Name, ab.Passive.IconPath, "被动"));
        foreach (ChampionAbility sp in ab.Spells)
            tabItems.Add((sp.Slot, sp.Slot.ToUpperInvariant(), sp.Name, sp.IconPath, FormatCompactCooldown(sp.Cooldown, isPassive: false)));

        string active = _activeSlot.Value;
        if (tabItems.All(t => t.Slot != active) && tabItems.Count > 0)
            active = tabItems[0].Slot;

        var valSet = _values.Value?.Spells.FirstOrDefault(s => string.Equals(s.Slot, active, StringComparison.OrdinalIgnoreCase))?.Values;

        var tabNodes = tabItems.Select(t =>
        {
            bool isAct = t.Slot == active;
            string capSlot = t.Slot;
            return new Div
            {
                Key = $"abt-{ChampionId}-{t.Slot}",
                Class = isAct ? "lol-ab-tab lol-ab-tab-active" : "lol-ab-tab",
                OnClick = ev =>
                {
                    if (_activeSlot.Peek() != capSlot)
                        _activeSlot.Value = capSlot; // Preserve _valuesOpen across P/Q/W/E/R switches!
                },
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-tight min-w-0",
                        Children =
                        [
                            new AssetIcon { Key = $"abt-ic-{ChampionId}-{t.Slot}", Backend = Backend, Kind = "path", AssetPath = t.IconPath, Label = t.Label, Size = "xs" },
                            new Text(t.Label) { Class = isAct ? "lol-accent text-xs font-bold shrink-0" : "lol-h3 shrink-0" }
                        ]
                    },
                    new Text(t.Name) { Class = "lol-caption lol-truncate" },
                    new Text(t.CdLabel) { Class = "lol-ab-tab-cd" }
                ]
            };
        }).Cast<Node>().ToList();

        var bodyNodes = new List<Node>
        {
            headerBar,
            new Div { Class = "lol-ab-tabs", Children = new NodeList(tabNodes) }
        };

        if (active == "p" && ab.Passive is { } passive)
        {
            ResolvedAbilityText formatted = AbilityTextFormatter.Format(passive.Description, valSet);
            bodyNodes.Add(new Div
            {
                Class = "lol-panel gap-2",
                Children =
                [
                    new Div
                    {
                        Class = "lol-row",
                        Children =
                        [
                            new AssetIcon { Backend = Backend, Kind = "path", AssetPath = passive.IconPath, Label = "P", Size = "lg" },
                            new Div
                            {
                                Class = "lol-col-tight min-w-0",
                                Children =
                                [
                                    new Text(passive.Name) { Class = "lol-h2" },
                                    new Text("被动技能") { Class = "lol-caption" }
                                ]
                            }
                        ]
                    },
                    new Text(formatted.PlainText) { Class = "lol-text-secondary" },
                    formatted.ReferencedValues.Count > 0
                        ? BuildValuesTable(formatted.ReferencedValues, _valuesOpen.Value, () => _valuesOpen.Value = !_valuesOpen.Peek())
                        : new Div()
                ]
            });
        }
        else if (ab.Spells.FirstOrDefault(s => s.Slot == active) is { } sp)
        {
            ResolvedAbilityText? shortFmt = !string.IsNullOrWhiteSpace(sp.Description)
                ? AbilityTextFormatter.Format(sp.Description, valSet)
                : null;
            string mainTemplate = !string.IsNullOrWhiteSpace(sp.DynamicDescription) ? sp.DynamicDescription : sp.Description;
            ResolvedAbilityText mainFmt = AbilityTextFormatter.Format(mainTemplate, valSet);

            // Show short summary above full dynamic description only when both are meaningful and distinct
            bool showShort = shortFmt is not null
                && !string.IsNullOrWhiteSpace(sp.DynamicDescription)
                && !string.Equals(shortFmt.PlainText.Trim(), mainFmt.PlainText.Trim(), StringComparison.Ordinal);

            // Combine unique referenced values in display order
            var mergedRefs = new List<(string Key, ChampionAbilityValueEntry Entry)>();
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (showShort && shortFmt is not null)
                foreach (var r in shortFmt.ReferencedValues)
                    if (seenKeys.Add(r.Key)) mergedRefs.Add(r);
            foreach (var r in mainFmt.ReferencedValues)
                if (seenKeys.Add(r.Key)) mergedRefs.Add(r);

            var spellCardChildren = new List<Node>
            {
                new Div
                {
                    Class = "lol-row",
                    Children =
                    [
                        new AssetIcon { Backend = Backend, Kind = "path", AssetPath = sp.IconPath, Label = sp.Slot.ToUpperInvariant(), Size = "lg" },
                        new Div
                        {
                            Class = "lol-col-tight min-w-0",
                            Children =
                            [
                                new Text(sp.Name) { Class = "lol-h2" },
                                new Text($"{sp.Slot.ToUpperInvariant()} 技能") { Class = "lol-caption" }
                            ]
                        }
                    ]
                },
                new Div
                {
                    Class = "lol-ab-stats",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-ab-stat",
                            Children =
                            [
                                new Text("冷却（秒）") { Class = "lol-caption" },
                                new Text(sp.Cooldown.Count > 0 ? AbilityTextFormatter.FormatNumbers(sp.Cooldown) : "—") { Class = "lol-h3 lol-mono" }
                            ]
                        },
                        new Div
                        {
                            Class = "lol-ab-stat",
                            Children =
                            [
                                new Text("消耗") { Class = "lol-caption" },
                                new Text(sp.Cost.Count > 0 ? AbilityTextFormatter.FormatNumbers(sp.Cost) : "无消耗") { Class = "lol-h3 lol-mono" }
                            ]
                        },
                        new Div
                        {
                            Class = "lol-ab-stat",
                            Children =
                            [
                                new Text("射程") { Class = "lol-caption" },
                                new Text(sp.Range.Count > 0 ? AbilityTextFormatter.FormatNumbers(sp.Range) : "—") { Class = "lol-h3 lol-mono" }
                            ]
                        }
                    ]
                }
            };

            if (showShort && shortFmt is not null)
                spellCardChildren.Add(new Text(shortFmt.PlainText) { Class = "lol-ab-text-short" });

            spellCardChildren.Add(new Text(mainFmt.PlainText) { Class = "lol-text-secondary" });

            if (mergedRefs.Count > 0)
            {
                spellCardChildren.Add(BuildValuesTable(
                    mergedRefs,
                    _valuesOpen.Value,
                    () => _valuesOpen.Value = !_valuesOpen.Peek()));
            }

            if (mainFmt.HasModifierAppend && mainFmt.UnresolvedPlaceholders.Count == 0)
            {
                spellCardChildren.Add(new Div
                {
                    Class = "lol-ab-note-muted",
                    Children = [new Text("文案末尾包含客户端装备/符文加成拼接位（SpellModifierDescriptionAppend）；未携带对应加成时为空，并非数据缺失。") { Class = "lol-caption" }]
                });
            }
            else if (mainFmt.UnresolvedPlaceholders.Count > 0)
            {
                spellCardChildren.Add(new Div
                {
                    Class = "lol-ab-note-amber",
                    Children =
                    [
                        new Text($"未替换动态占位符：{string.Join("、", mainFmt.UnresolvedPlaceholders)}（依赖英雄等级或实时属性，已保留原文，不捏造数字）") { Class = "lol-caption lol-amber" },
                        mainFmt.HasModifierAppend
                            ? new Text("此外末尾含装备/符文加成拼接位（SpellModifierDescriptionAppend）。") { Class = "lol-caption" }
                            : new Div()
                    ]
                });
            }

            if (valuesUnavailable)
            {
                spellCardChildren.Add(new Div
                {
                    Class = "lol-ab-note-muted",
                    Children = [new Text("当前为离线回退状态：未能获取 CommunityDragon 逐级数值（需联网），带 @…@ 的占位符已保留原文；技能名、描述、冷却、消耗与射程不受影响。") { Class = "lol-caption" }]
                });
            }

            bodyNodes.Add(new Div { Class = "lol-panel gap-2", Children = new NodeList(spellCardChildren) });
        }

        return new Div { Class = "lol-panel-muted gap-2", Children = new NodeList(bodyNodes) };
    }
}

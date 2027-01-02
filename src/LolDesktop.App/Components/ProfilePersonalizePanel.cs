using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Champions;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Profile personalization suite: searchable champion skin picker (with pinyin/nickname matching)
/// for one-click profile background, summoner icon switcher, clear challenge tokens/title,
/// and custom display rank selectors.
/// </summary>
public sealed partial class ProfilePersonalizePanel : Component
{
    public AppState State { get; set; } = null!;

    protected override bool PropsEqual(Component other) => other is ProfilePersonalizePanel o
        && ReferenceEquals(State, o.State);

    protected override void AdoptProps(Component other)
    {
        var o = (ProfilePersonalizePanel)other;
        State = o.State;
    }

    private static readonly List<SelectOption> _tierOptions =
    [
        new("UNRANKED", "未定级"),
        new("IRON", "黑铁"),
        new("BRONZE", "青铜"),
        new("SILVER", "白银"),
        new("GOLD", "黄金"),
        new("PLATINUM", "铂金"),
        new("EMERALD", "翡翠"),
        new("DIAMOND", "钻石"),
        new("MASTER", "大师"),
        new("GRANDMASTER", "宗师"),
        new("CHALLENGER", "王者")
    ];

    private static readonly List<SelectOption> _divisionOptions =
    [
        new("I", "I"),
        new("II", "II"),
        new("III", "III"),
        new("IV", "IV")
    ];

    private static readonly IReadOnlySet<string> _apexTiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "UNRANKED", "MASTER", "GRANDMASTER", "CHALLENGER"
    };

    private const int MaxVisibleChampions = 36;

    private readonly State<IReadOnlyList<ChampionOverview>> _catalog = new([]);
    private readonly State<bool> _catalogLoading = new(false);
    private readonly State<string> _champQuery = new("");
    private readonly State<int> _selectedChampId = new(103);
    private readonly State<IReadOnlyList<ChampionSkinEntry>> _skins = new([]);
    private readonly State<bool> _skinsLoading = new(false);
    private readonly State<string?> _skinError = new((string?)null);
    private readonly State<int?> _applyingSkinId = new((int?)null);
    private readonly State<int?> _previewSkinId = new((int?)null);
    private readonly State<int?> _appliedSkinId = new((int?)null);
    private readonly State<int> _profileIconId = new(4568);
    private readonly State<string> _displayTier = new("DIAMOND");
    private readonly State<string> _displayDivision = new("III");
    private readonly State<bool> _profileBusy = new(false);
    private readonly State<string?> _lastStatus = new((string?)null);
    private readonly State<bool> _lastStatusOk = new(true);

    private ILolBackend? _loadedBackend;
    private int _loadedSkinChampId = -1;
    private int _skinGen;
    private CancellationTokenSource? _skinCts;
    private bool _mounted;

    protected override void OnMount()
    {
        _mounted = true;
        EnsureCatalogLoaded();
    }

    protected override void OnUnmount()
    {
        _mounted = false;
        _skinGen++;
        CancelSkinLoad();
    }

    private void CancelSkinLoad()
    {
        CancellationTokenSource? cts = _skinCts;
        _skinCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private void EnsureCatalogLoaded()
    {
        if (!_mounted || State is null) return;
        ILolBackend backend = State.Backend;
        if (ReferenceEquals(_loadedBackend, backend) && _catalog.Peek().Count > 0) return;
        if (_catalogLoading.Peek() && ReferenceEquals(_loadedBackend, backend)) return;

        _loadedBackend = backend;
        _loadedSkinChampId = -1;
        _catalogLoading.Value = true;
        if (State.Connection.Peek().ProfileIconId is { } iconId && iconId > 0)
            _profileIconId.Value = iconId;

        _ = Task.Run(async () =>
        {
            IReadOnlyList<ChampionOverview> list = [];
            try
            {
                list = await backend.GetChampionsAsync().ConfigureAwait(false);
            }
            catch { }

            UiDispatcher.Post(() =>
            {
                if (!_mounted || !ReferenceEquals(State.Backend, backend)) return;
                _catalog.Value = list;
                _catalogLoading.Value = false;

                int currentId = _selectedChampId.Peek();
                if (list.Count > 0 && !list.Any(c => c.Id == currentId))
                    currentId = list[0].Id;
                if (currentId > 0)
                {
                    _selectedChampId.Value = currentId;
                    LoadSkins(currentId, force: true);
                }
            });
        });
    }

    private void LoadSkins(int championId, bool force = false)
    {
        if (!_mounted || State is null || championId <= 0) return;
        if (!force && _loadedSkinChampId == championId && _skins.Peek().Count > 0) return;

        _loadedSkinChampId = championId;
        _selectedChampId.Value = championId;
        int gen = ++_skinGen;
        CancelSkinLoad();
        var cts = new CancellationTokenSource();
        _skinCts = cts;
        CancellationToken ct = cts.Token;

        _skinsLoading.Value = true;
        _skinError.Value = null;
        ILolBackend backend = State.Backend;

        _ = Task.Run(async () =>
        {
            IReadOnlyList<ChampionSkinEntry> list = [];
            string? err = null;
            try
            {
                list = await backend.GetChampionSkinsAsync(championId, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                err = ex.Message;
            }
            finally
            {
                cts.Dispose();
            }

            if (ct.IsCancellationRequested) return;
            UiDispatcher.Post(() =>
            {
                if (!_mounted || gen != _skinGen || !ReferenceEquals(State.Backend, backend)) return;
                _skins.Value = list;
                _skinError.Value = err;
                _skinsLoading.Value = false;
                if (list.Count > 0)
                {
                    int? currentPreview = _previewSkinId.Peek();
                    int? applied = _appliedSkinId.Peek();
                    if (currentPreview is null || !list.Any(s => s.SkinId == currentPreview.Value))
                    {
                        ChampionSkinEntry initial = (applied.HasValue ? list.FirstOrDefault(s => s.SkinId == applied.Value) : null)
                            ?? list.FirstOrDefault(s => s.Owned && !s.IsBase)
                            ?? list[0];
                        _previewSkinId.Value = initial.SkinId;
                    }
                }
            });
        }, ct);
    }

    private void ApplyBackgroundSkin(ChampionSkinEntry skin)
    {
        if (_applyingSkinId.Peek() is not null || State is null) return;
        _applyingSkinId.Value = skin.SkinId;
        ILolBackend backend = State.Backend;

        _ = Task.Run(async () =>
        {
            ClientActionResult res;
            try
            {
                res = await backend.SetProfileBackgroundAsync(skin.SkinId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                res = new ClientActionResult(false, $"设置生涯背景失败：{ex.Message}");
            }

            UiDispatcher.Post(() =>
            {
                if (!_mounted) return;
                _applyingSkinId.Value = null;
                _lastStatusOk.Value = res.Ok;
                _lastStatus.Value = res.Message;
                if (res.Ok)
                {
                    _appliedSkinId.Value = skin.SkinId;
                    _previewSkinId.Value = skin.SkinId;
                }
                AppHost.Toast(
                    res.Ok ? "已更换生涯背景" : "更换生涯背景失败",
                    res.Ok ? $"{skin.Name} · {res.Message}" : res.Message,
                    res.Ok ? ToastTone.Success : ToastTone.Warning);
            });
        });
    }

    private void ApplyProfileCustomize(ProfileCustomizeRequest req, string actionTitle)
    {
        if (_profileBusy.Peek() || State is null) return;
        _profileBusy.Value = true;
        ILolBackend backend = State.Backend;

        _ = Task.Run(async () =>
        {
            ClientActionResult res;
            try
            {
                res = await backend.CustomizeProfileAsync(req).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                res = new ClientActionResult(false, $"{actionTitle}失败：{ex.Message}");
            }

            UiDispatcher.Post(() =>
            {
                if (!_mounted) return;
                _profileBusy.Value = false;
                _lastStatusOk.Value = res.Ok;
                _lastStatus.Value = res.Message;
                AppHost.Toast(
                    res.Ok ? $"{actionTitle}成功" : $"{actionTitle}失败",
                    res.Message,
                    res.Ok ? ToastTone.Success : ToastTone.Warning);
                if (res.Ok && req.ProfileIconId is > 0)
                    _ = State.RefreshConnectionAsync();
            });
        });
    }

    private static (string Label, string TagClass, string BannerClass) SkinRarityMeta(ChampionSkinEntry skin)
    {
        if (skin.IsBase)
            return ("经典", "lol-tag", "lol-skin-banner-base");
        return (skin.Rarity ?? "").Trim().ToLowerInvariant() switch
        {
            "ktranscendent" => ("殿堂", "lol-tag lol-aug-tag-prismatic", "lol-skin-banner-prismatic"),
            "kultimate" => ("终极", "lol-tag lol-aug-tag-prismatic", "lol-skin-banner-prismatic"),
            "kmythic" or "kprestige" => ("神话", "lol-tag lol-aug-tag-gold", "lol-skin-banner-gold"),
            "klegendary" => ("传说", "lol-tag lol-tag-warning", "lol-skin-banner-legendary"),
            "kepic" => ("史诗", "lol-tag lol-tag-info", "lol-skin-banner-epic"),
            _ => ("皮肤", "lol-tag lol-tag-accent", "lol-skin-banner-default")
        };
    }

    protected override Node Build()
    {
        _ = State.CurrentMode.Value;
        if (!ReferenceEquals(_loadedBackend, State.Backend))
            UiDispatcher.Post(EnsureCatalogLoaded);

        bool isFixture = State.CurrentMode.Value == DataMode.Fixture;
        bool isDark = State.IsDark.Value;
        IReadOnlyList<ChampionOverview> catalog = _catalog.Value;
        string query = _champQuery.Value.Trim();
        int selectedChampId = _selectedChampId.Value;
        IReadOnlyList<ChampionSkinEntry> skins = _skins.Value;
        bool skinsLoading = _skinsLoading.Value;
        string? skinError = _skinError.Value;
        int? applyingSkinId = _applyingSkinId.Value;
        int? previewSkinId = _previewSkinId.Value;
        int? appliedSkinId = _appliedSkinId.Value;
        bool profileBusy = _profileBusy.Value;
        string tier = _displayTier.Value;
        string division = _displayDivision.Value;
        bool isApex = _apexTiers.Contains(tier);
        ConnectionState conn = State.Connection.Value;
        string summonerName = State.MaskDisplayName(conn.DisplayName, "自己", 0, isSelf: true);
        int summonerLevel = conn.SummonerLevel is > 0 ? conn.SummonerLevel.Value : 248;
        string tierLabel = _tierOptions.FirstOrDefault(o => string.Equals(o.Value, tier, StringComparison.OrdinalIgnoreCase))?.Label ?? tier;
        string rankBadgeText = isApex ? tierLabel : $"{tierLabel} {division}";

        ChampionSkinEntry? previewSkin = skins.Count > 0
            ? (previewSkinId.HasValue ? skins.FirstOrDefault(s => s.SkinId == previewSkinId.Value) : null)
              ?? skins.FirstOrDefault(s => s.Owned && !s.IsBase)
              ?? skins[0]
            : null;

        ChampionOverview? selectedChamp = catalog.FirstOrDefault(c => c.Id == selectedChampId);
        var filteredChamps = catalog
            .Where(c => query.Length == 0 || ChampionNicknames.Matches(c.Name, c.Alias, query))
            .Take(MaxVisibleChampions)
            .ToList();

        var champChips = new List<Node>(filteredChamps.Count);
        for (int i = 0; i < filteredChamps.Count; i++)
        {
            ChampionOverview c = filteredChamps[i];
            int cid = c.Id;
            bool isSel = cid == selectedChampId;
            champChips.Add(new Div
            {
                Key = $"pp-c-{cid}",
                Class = isSel ? "lol-pool-cand-chip lol-pool-cand-chip-selected" : "lol-pool-cand-chip",
                OnClick = ev =>
                {
                    ev.StopPropagation();
                    LoadSkins(cid, force: false);
                },
                Children =
                [
                    new AssetIcon
                    {
                        Key = $"pp-ci-{cid}",
                        Backend = State.Backend,
                        Kind = "champion",
                        AssetId = cid,
                        Label = c.Name,
                        Size = "xs"
                    },
                    new Text(c.Name) { Class = "lol-caption lol-truncate lol-grow" }
                ]
            });
        }

        var skinCards = new List<Node>(skins.Count);
        for (int i = 0; i < skins.Count; i++)
        {
            ChampionSkinEntry skin = skins[i];
            var (rarityLabel, rarityTagCls, _) = SkinRarityMeta(skin);
            bool isApplying = applyingSkinId == skin.SkinId;
            bool isPreviewing = previewSkin?.SkinId == skin.SkinId;
            bool isApplied = appliedSkinId == skin.SkinId;

            string cardCls = isApplied
                ? "lol-skin-card lol-skin-card-applied"
                : isPreviewing
                    ? "lol-skin-card lol-skin-card-selected"
                    : "lol-skin-card";

            var topBadges = new List<Node>
            {
                new Div { Key = $"pp-sr-{skin.SkinId}", Class = rarityTagCls, Children = [new Text(rarityLabel)] }
            };
            if (isApplied)
                topBadges.Add(new Div { Key = $"pp-sa-{skin.SkinId}", Class = "lol-tag lol-tag-positive", Children = [new Text("当前背景")] });
            else if (isPreviewing)
                topBadges.Add(new Div { Key = $"pp-sp-{skin.SkinId}", Class = "lol-tag lol-tag-info", Children = [new Text("预览中")] });

            skinCards.Add(new Div
            {
                Key = $"pp-skin-{skin.SkinId}",
                Class = cardCls,
                OnClick = ev =>
                {
                    ev.StopPropagation();
                    _previewSkinId.Value = skin.SkinId;
                },
                Children =
                [
                    new Div
                    {
                        Class = "lol-skin-splash-wrap",
                        Children =
                        [
                            new SkinSplashView
                            {
                                Key = $"pp-sv-{skin.SkinId}",
                                Backend = State.Backend,
                                ChampionId = skin.ChampionId,
                                SplashPath = skin.SplashPath,
                                Label = skin.Name,
                                CornerRadius = 6f,
                                FocusY = 0.20f,
                                ShowScrim = true,
                                IsDark = isDark,
                                Class = "lol-skin-splash-surface"
                            },
                            new Div
                            {
                                Class = "lol-skin-overlay-top",
                                Children = new NodeList(topBadges)
                            },
                            new Div
                            {
                                Class = "lol-skin-overlay-bottom",
                                Children =
                                [
                                    new Div
                                    {
                                        Class = skin.Owned ? "lol-tag lol-tag-positive" : "lol-tag",
                                        Children = [new Text(skin.Owned ? "已拥有" : "未拥有")]
                                    },
                                    new Text($"ID {skin.SkinId}") { Class = "lol-skin-overlay-id lol-mono" }
                                ]
                            }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-row-between gap-2",
                        Style = "padding:0 2px;",
                        Children =
                        [
                            new Text(skin.Name) { Class = "lol-h3 lol-truncate lol-grow" },
                            new AwA.Arc.Button
                            {
                                Variant = isApplied
                                    ? ButtonVariant.Secondary
                                    : skin.Owned
                                        ? ButtonVariant.Primary
                                        : ButtonVariant.Secondary,
                                Size = ControlSize.Small,
                                Disabled = isApplying || applyingSkinId is not null || isApplied,
                                OnClick = ev =>
                                {
                                    ev.StopPropagation();
                                    ApplyBackgroundSkin(skin);
                                },
                                Children =
                                [
                                    new Icon(isApplied ? ArcIcons.Check : ArcIcons.Image) { Size = "12px" },
                                    new Text(isApplying ? "应用中…" : isApplied ? "已应用" : "设为背景")
                                ]
                            }
                        ]
                    }
                ]
            });
        }

        var rootChildren = new List<Node>();

        if (isFixture)
        {
            rootChildren.Add(new Div
            {
                Key = "pp-fixture-note",
                Class = "lol-banner-amber",
                Children =
                [
                    new Icon(ArcIcons.TriangleAlert) { Size = "14px", Class = "shrink-0 lol-amber" },
                    new Text("当前为演示预览模式，生涯背景、图标与展示段位改动仅在本地模拟反馈，不会写入真实客户端。") { Class = "lol-caption lol-amber lol-grow" }
                ]
            });
        }

        // Quick Profile Card Tools
        rootChildren.Add(new Div
        {
            Key = "pp-profile-tools",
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
                                new Icon(ArcIcons.Palette) { Size = "15px" },
                                new Text("生涯名片快捷装扮") { Class = "lol-h2" }
                            ]
                        },
                        new AwA.Arc.Button
                        {
                            Variant = ButtonVariant.Secondary,
                            Size = ControlSize.Small,
                            Disabled = profileBusy,
                            OnClick = ev =>
                            {
                                ev.StopPropagation();
                                ApplyProfileCustomize(
                                    new ProfileCustomizeRequest(ClearChallengeTokens: true, TitleId: ""),
                                    "清空生涯勋章与称号");
                            },
                            Children =
                            [
                                new Icon(ArcIcons.Trash2) { Size = "12px" },
                                new Text("一键清空生涯勋章与称号")
                            ]
                        }
                    ]
                },
                new Div
                {
                    Class = "lol-personalize-tools-grid",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-panel-muted gap-2",
                            Children =
                            [
                                new Text("召唤师头像图标") { Class = "lol-h3" },
                                new Div
                                {
                                    Class = "lol-row-wrap",
                                    Children =
                                    [
                                        new AssetIcon
                                        {
                                            Backend = State.Backend,
                                            Kind = "profile",
                                            AssetId = _profileIconId.Value,
                                            Label = _profileIconId.Value.ToString(),
                                            Size = "md",
                                            Round = true
                                        },
                                        new NumberField
                                        {
                                            Value = _profileIconId.Value,
                                            Min = 0,
                                            Max = 99999,
                                            Step = 1,
                                            ShowSteppers = true,
                                            Size = ControlSize.Small,
                                            Class = "w-32",
                                            ValueChanged = v => _profileIconId.Value = Math.Max(0, (int)Math.Round(v))
                                        },
                                        new AwA.Arc.Button
                                        {
                                            Variant = ButtonVariant.Primary,
                                            Size = ControlSize.Small,
                                            Disabled = profileBusy,
                                            OnClick = ev =>
                                            {
                                                ev.StopPropagation();
                                                ApplyProfileCustomize(
                                                    new ProfileCustomizeRequest(ProfileIconId: _profileIconId.Peek()),
                                                    "更换召唤师图标");
                                            },
                                            Children = [new Text("更换图标")]
                                        }
                                    ]
                                },
                                new Text("支持输入任意客户端图标 ID（如 29、4568、5000+ 等）。") { Class = "lol-caption" }
                            ]
                        },
                        new Div
                        {
                            Class = "lol-panel-muted gap-2",
                            Children =
                            [
                                new Text("自定义聊天展示段位") { Class = "lol-h3" },
                                new Div
                                {
                                    Class = "lol-row-wrap",
                                    Children =
                                    [
                                        new Select
                                        {
                                            Size = ControlSize.Small,
                                            Class = "w-28",
                                            Options = _tierOptions,
                                            Value = tier,
                                            ValueChanged = v => _displayTier.Value = v
                                        },
                                        new Select
                                        {
                                            Size = ControlSize.Small,
                                            Class = "w-20",
                                            Options = _divisionOptions,
                                            Value = division,
                                            Disabled = isApex,
                                            ValueChanged = v => _displayDivision.Value = v
                                        },
                                        new AwA.Arc.Button
                                        {
                                            Variant = ButtonVariant.Primary,
                                            Size = ControlSize.Small,
                                            Disabled = profileBusy,
                                            OnClick = ev =>
                                            {
                                                ev.StopPropagation();
                                                string selTier = _displayTier.Peek();
                                                string selDiv = _apexTiers.Contains(selTier) ? "" : _displayDivision.Peek();
                                                ApplyProfileCustomize(
                                                    new ProfileCustomizeRequest(RankedTier: selTier, RankedDivision: selDiv),
                                                    "应用展示段位");
                                            },
                                            Children = [new Text("应用展示段位")]
                                        }
                                    ]
                                },
                                new Text("仅修改好友列表/名片卡片展示段位，不影响真实排位隐藏分。") { Class = "lol-caption" }
                            ]
                        }
                    ]
                },
                !string.IsNullOrWhiteSpace(_lastStatus.Value)
                    ? new Text(_lastStatus.Value!) { Class = _lastStatusOk.Value ? "lol-caption lol-win" : "lol-caption lol-amber" }
                    : new Div()
            ]
        });

        // Skin Background Picker
        var skinSectionChildren = new List<Node>
        {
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
                            new Icon(ArcIcons.Image) { Size = "15px" },
                            new Text(selectedChamp is not null ? $"生涯背景皮肤 · {selectedChamp.Name}" : "生涯背景皮肤选择") { Class = "lol-h2" },
                            new Div { Class = "lol-tag lol-tag-accent", Children = [new Text($"{skins.Count} 款")] }
                        ]
                    },
                    new AwA.Arc.Button
                    {
                        Variant = ButtonVariant.Ghost,
                        Size = ControlSize.Small,
                        Disabled = skinsLoading,
                        OnClick = ev =>
                        {
                            ev.StopPropagation();
                            LoadSkins(_selectedChampId.Peek(), force: true);
                        },
                        Children =
                        [
                            new Icon(ArcIcons.RefreshCw) { Size = "12px" },
                            new Text(skinsLoading ? "加载中…" : "刷新皮肤")
                        ]
                    }
                ]
            },
            new Div
            {
                Class = "lol-row-tight",
                Children =
                [
                    new Icon(ArcIcons.Search) { Size = "13px", Class = "shrink-0" },
                    new AwA.Arc.Input
                    {
                        Value = _champQuery.Value,
                        Placeholder = "按中文名 / 英文名 / 拼音 / 别名搜英雄（如 阿狸、ali、狐狸、str）",
                        Size = ControlSize.Small,
                        Class = "lol-grow",
                        ValueChanged = v => _champQuery.Value = v
                    },
                    query.Length > 0
                        ? new AwA.Arc.Button
                        {
                            Variant = ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            OnClick = ev => { ev.StopPropagation(); _champQuery.Value = ""; },
                            Children = [new Icon(ArcIcons.X) { Size = "12px" }]
                        }
                        : new Div()
                ]
            }
        };

        if (_catalogLoading.Value && catalog.Count == 0)
        {
            skinSectionChildren.Add(new Text("正在加载英雄目录…") { Class = "lol-caption" });
        }
        else if (champChips.Count > 0)
        {
            skinSectionChildren.Add(new Div
            {
                Class = "lol-pool-cand-scroll",
                Style = "max-height:132px;",
                Children = [new Div { Class = "lol-pool-grid", Children = new NodeList(champChips) }]
            });
        }
        else
        {
            skinSectionChildren.Add(new Text($"未找到匹配「{query}」的英雄。") { Class = "lol-caption" });
        }

        if (!string.IsNullOrWhiteSpace(skinError))
        {
            skinSectionChildren.Add(new Div
            {
                Class = "lol-banner-amber",
                Children = [new Text($"读取皮肤列表失败：{skinError}") { Class = "lol-caption lol-amber lol-grow" }]
            });
        }
        else if (skinsLoading && skins.Count == 0)
        {
            skinSectionChildren.Add(new Text("正在加载皮肤列表…") { Class = "lol-caption" });
        }
        else if (skinCards.Count == 0)
        {
            skinSectionChildren.Add(new Text("当前英雄暂无皮肤数据。") { Class = "lol-caption" });
        }
        else
        {
            if (previewSkin is not null)
            {
                var (pRarity, pRarityCls, _) = SkinRarityMeta(previewSkin);
                bool pApplied = appliedSkinId == previewSkin.SkinId;
                bool pApplying = applyingSkinId == previewSkin.SkinId;
                ChampionSkinEntry capturedPreview = previewSkin;

                skinSectionChildren.Add(new Div
                {
                    Key = $"pp-hero-{previewSkin.SkinId}",
                    Class = "lol-profile-hero-preview",
                    Children =
                    [
                        new SkinSplashView
                        {
                            Key = $"pp-hero-sv-{previewSkin.SkinId}",
                            Backend = State.Backend,
                            ChampionId = previewSkin.ChampionId,
                            SplashPath = previewSkin.SplashPath,
                            Label = previewSkin.Name,
                            CornerRadius = 10f,
                            FocusY = 0.22f,
                            ShowScrim = true,
                            IsDark = isDark,
                            Class = "lol-profile-hero-surface"
                        },
                        new Div
                        {
                            Class = "lol-profile-hero-top",
                            Children =
                            [
                                new Div
                                {
                                    Class = "lol-row-tight flex-wrap",
                                    Children =
                                    [
                                        new Div { Class = "lol-tag lol-tag-info", Children = [new Text("生涯背景实时预览")] },
                                        new Div { Class = pRarityCls, Children = [new Text(pRarity)] },
                                        new Div
                                        {
                                            Class = previewSkin.Owned ? "lol-tag lol-tag-positive" : "lol-tag",
                                            Children = [new Text(previewSkin.Owned ? "已拥有" : "未拥有")]
                                        },
                                        pApplied
                                            ? new Div { Class = "lol-tag lol-tag-positive", Children = [new Text("已设为当前背景")] }
                                            : new Div()
                                    ]
                                },
                                new Text($"Skin ID · {previewSkin.SkinId}") { Class = "lol-skin-overlay-id lol-mono" }
                            ]
                        },
                        new Div
                        {
                            Class = "lol-profile-hero-overlay",
                            Children =
                            [
                                new Div
                                {
                                    Class = "lol-row gap-3 min-w-0",
                                    Children =
                                    [
                                        new Div
                                        {
                                            Class = "lol-profile-hero-avatar",
                                            Children =
                                            [
                                                new AssetIcon
                                                {
                                                    Key = $"pp-hero-av-{_profileIconId.Value}",
                                                    Backend = State.Backend,
                                                    Kind = "profile",
                                                    AssetId = _profileIconId.Value,
                                                    Label = summonerName,
                                                    Size = "lg",
                                                    Round = true
                                                }
                                            ]
                                        },
                                        new Div
                                        {
                                            Class = "lol-col-tight min-w-0",
                                            Children =
                                            [
                                                new Div
                                                {
                                                    Class = "lol-row-tight flex-wrap",
                                                    Children =
                                                    [
                                                        new Text(summonerName) { Class = "lol-profile-hero-name lol-truncate" },
                                                        new Div { Class = "lol-profile-hero-chip", Children = [new Text($"Lv.{summonerLevel}") { Class = "lol-mono" }] },
                                                        new Div { Class = "lol-profile-hero-chip", Children = [new Text(rankBadgeText)] }
                                                    ]
                                                },
                                                new Text($"当前预览背景：{previewSkin.Name}（点击下方任意皮肤卡片可切换预览效果）") { Class = "lol-profile-hero-sub lol-truncate" }
                                            ]
                                        }
                                    ]
                                },
                                new AwA.Arc.Button
                                {
                                    Variant = ButtonVariant.Secondary,
                                    Size = ControlSize.Small,
                                    Class = "lol-profile-hero-cta",
                                    Disabled = pApplying || applyingSkinId is not null || pApplied,
                                    OnClick = ev =>
                                    {
                                        ev.StopPropagation();
                                        ApplyBackgroundSkin(capturedPreview);
                                    },
                                    Children =
                                    [
                                        new Icon(pApplied ? ArcIcons.Check : ArcIcons.Image) { Size = "13px" },
                                        new Text(pApplying ? "应用中…" : pApplied ? "已是当前背景" : "一键设为生涯背景")
                                    ]
                                }
                            ]
                        }
                    ]
                });
            }

            skinSectionChildren.Add(new Div
            {
                Class = "lol-skin-grid",
                Children = new NodeList(skinCards)
            });
        }

        rootChildren.Add(new Div
        {
            Key = "pp-skins",
            Class = "lol-panel gap-3",
            Children = new NodeList(skinSectionChildren)
        });

        return new Div
        {
            Class = "lol-col gap-3",
            Children = new NodeList(rootChildren)
        };
    }
}

using System.Globalization;
using System.Runtime.CompilerServices;
using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Strictly read-only champion build guide panel covering:
/// 101.qq.com &amp; OP.GG ranked/ARAM guides, Arena average placement &amp; augments,
/// and ARAM Mayhem (海克斯大乱斗) augments &amp; weapons of destiny.
/// Never writes rune pages or mounts overlays.
/// </summary>
public sealed partial class ChampionBuildPanel : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public int ChampionId { get; set; }
    public string ChampionName { get; set; } = "";
    public string Mode { get; set; } = "ranked";
    public string? Position { get; set; }
    public bool IsDark { get; set; }
    public IReadOnlyDictionary<int, string>? ChampNames { get; set; }
    public string InitialSection { get; set; } = "all"; // all | build | matchups
    public bool FlashOnD { get; set; } = true;

    protected override bool PropsEqual(Component other) => other is ChampionBuildPanel o
        && ReferenceEquals(Backend, o.Backend)
        && ChampionId == o.ChampionId
        && string.Equals(ChampionName, o.ChampionName, StringComparison.Ordinal)
        && string.Equals(Mode, o.Mode, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Position, o.Position, StringComparison.OrdinalIgnoreCase)
        && IsDark == o.IsDark
        && ReferenceEquals(ChampNames, o.ChampNames)
        && string.Equals(InitialSection, o.InitialSection, StringComparison.OrdinalIgnoreCase)
        && FlashOnD == o.FlashOnD;

    protected override void AdoptProps(Component other)
    {
        var o = (ChampionBuildPanel)other;
        bool scopeChanged = !ReferenceEquals(Backend, o.Backend)
            || ChampionId != o.ChampionId
            || !string.Equals(Mode, o.Mode, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Position, o.Position, StringComparison.OrdinalIgnoreCase);

        Backend = o.Backend;
        ChampionId = o.ChampionId;
        ChampionName = o.ChampionName;
        Mode = o.Mode;
        Position = o.Position;
        IsDark = o.IsDark;
        ChampNames = o.ChampNames;
        InitialSection = o.InitialSection;
        FlashOnD = o.FlashOnD;

        if (scopeChanged)
        {
            _augRarityFilter.Value = "all";
            _twoSidedOverrides.Value = new Dictionary<int, ChampionMatchupDetail>();
            _verifyingOpponentId.Value = null;
            _guide.Value = null;
            _error.Value = null;
            _loadedKey = "";
            TriggerLoadIfNeeded(force: true);
        }
    }

    private static readonly List<SegmentedOption> _sourceOptions =
    [
        new("auto", "自动 (101优先)"),
        new("qq101", "101.qq.com"),
        new("opgg", "OP.GG")
    ];

    private static readonly List<SegmentedOption> _rarityOptionsBase =
    [
        new("all", "全部"),
        new("prismatic", "棱彩"),
        new("gold", "黄金"),
        new("silver", "白银")
    ];

    private static readonly List<SegmentedOption> _rarityOptionsWithWeapon =
    [
        new("all", "全部"),
        new("prismatic", "棱彩"),
        new("gold", "黄金"),
        new("silver", "白银"),
        new("weapon", "天命武器")
    ];

    private readonly State<ChampionBuildGuide?> _guide = new((ChampionBuildGuide?)null);
    private readonly State<bool> _loading = new(false);
    private readonly State<string?> _error = new((string?)null);
    private readonly State<string> _source = new("auto");
    private readonly State<string> _augRarityFilter = new("all");
    private readonly State<IReadOnlyDictionary<int, ChampionMatchupDetail>> _twoSidedOverrides =
        new(new Dictionary<int, ChampionMatchupDetail>());
    private readonly State<int?> _verifyingOpponentId = new((int?)null);
    private readonly State<int?> _applyingRuneIdx = new((int?)null);
    private readonly State<int?> _applyingSpellIdx = new((int?)null);

    private CancellationTokenSource? _loadCts;
    private string _loadedKey = "";
    private int _loadGen;
    private bool _mounted;

    protected override void OnMount()
    {
        _mounted = true;
        TriggerLoadIfNeeded(force: false);
    }

    protected override void OnUnmount()
    {
        _mounted = false;
        _loadGen++;
        CancelActiveLoad();
    }

    private void CancelActiveLoad()
    {
        CancellationTokenSource? cts = _loadCts;
        _loadCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private string NormalizedMode() => (Mode ?? "ranked").Trim().ToLowerInvariant() switch
    {
        "aram" => "aram",
        "arena" => "arena",
        "mayhem" => "mayhem",
        _ => "ranked"
    };

    private string NormalizedPosition()
    {
        string raw = (Position ?? "").Trim().ToLowerInvariant();
        return raw switch
        {
            "top" or "上路" or "上单" => "top",
            "jungle" or "jg" or "jug" or "打野" => "jungle",
            "mid" or "middle" or "中路" or "中单" => "mid",
            "adc" or "bot" or "bottom" or "下路" => "adc",
            "support" or "sup" or "utility" or "辅助" => "support",
            _ => ""
        };
    }

    private void SwitchSource(string nextSource)
    {
        string norm = nextSource is "qq101" or "opgg" ? nextSource : "auto";
        if (string.Equals(_source.Peek(), norm, StringComparison.Ordinal)) return;
        _source.Value = norm;
        _twoSidedOverrides.Value = new Dictionary<int, ChampionMatchupDetail>();
        _verifyingOpponentId.Value = null;
        _loadedKey = "";
        TriggerLoadIfNeeded(force: true);
    }

    private void TriggerLoadIfNeeded(bool force)
    {
        if (!_mounted || Backend is null || ChampionId <= 0) return;

        string mode = NormalizedMode();
        string pos = mode == "ranked" ? NormalizedPosition() : "";
        string src = mode == "ranked" ? _source.Peek() : "auto";
        string key = $"{RuntimeHelpers.GetHashCode(Backend)}:{ChampionId}:{mode}:{pos}:{src}";
        if (!force && _loadedKey == key) return;

        _loadedKey = key;
        int gen = ++_loadGen;
        CancelActiveLoad();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        CancellationToken ct = cts.Token;

        _loading.Value = true;
        _error.Value = null;

        ILolBackend backend = Backend;
        int champId = ChampionId;
        string? posArg = string.IsNullOrEmpty(pos) ? null : pos;

        _ = Task.Run(async () =>
        {
            ChampionBuildGuide? result = null;
            string? err = null;
            try
            {
                result = await backend.GetChampionBuildGuideAsync(champId, mode, posArg, src, ct).ConfigureAwait(false);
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
                if (!_mounted || gen != _loadGen || ct.IsCancellationRequested) return;
                _guide.Value = result;
                _error.Value = err;
                _loading.Value = false;
            });
        }, ct);
    }

    private void VerifyTwoSided(ChampionMatchupDetail matchup)
    {
        if (!_mounted || Backend is null || ChampionId <= 0 || matchup.OpponentChampionId <= 0) return;
        if (_verifyingOpponentId.Peek() == matchup.OpponentChampionId) return;

        int champId = ChampionId;
        int oppId = matchup.OpponentChampionId;
        string pos = !string.IsNullOrWhiteSpace(matchup.Position)
            ? matchup.Position
            : (!string.IsNullOrWhiteSpace(Position) ? Position! : "MIDDLE");
        ILolBackend backend = Backend;
        int expectedGen = _loadGen;

        _verifyingOpponentId.Value = oppId;
        _ = Task.Run(async () =>
        {
            ChampionMatchupDetail? verified = null;
            try
            {
                verified = await backend.GetTwoSidedMatchupAsync(champId, oppId, pos).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                UiDispatcher.Post(() =>
                {
                    if (!_mounted || expectedGen != _loadGen) return;
                    if (_verifyingOpponentId.Peek() == oppId)
                        _verifyingOpponentId.Value = null;
                    if (verified is not null)
                    {
                        var next = new Dictionary<int, ChampionMatchupDetail>(_twoSidedOverrides.Peek())
                        {
                            [oppId] = verified
                        };
                        _twoSidedOverrides.Value = next;
                    }
                });
            }
        });
    }

    private void ApplyRunePage(int idx, BuildRuneSet runes)
    {
        if (!_mounted || Backend is null || _applyingRuneIdx.Peek() is not null) return;
        _applyingRuneIdx.Value = idx;
        ILolBackend backend = Backend;
        string champName = string.IsNullOrWhiteSpace(ChampionName) ? $"#{ChampionId}" : ChampionName;
        _ = Task.Run(async () =>
        {
            ClientActionResult res;
            try
            {
                res = await backend.ApplyRunePageAsync(runes, champName).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                res = new ClientActionResult(false, $"写入符文页失败：{ex.Message}");
            }
            UiDispatcher.Post(() =>
            {
                if (!_mounted) return;
                _applyingRuneIdx.Value = null;
                AppHost.Toast(
                    res.Ok ? "已写入符文页" : "写入符文页失败",
                    res.Message,
                    res.Ok ? ToastTone.Success : ToastTone.Warning);
            });
        });
    }

    private void ApplySpells(int idx, BuildSpellCombo combo)
    {
        if (!_mounted || Backend is null || _applyingSpellIdx.Peek() is not null || combo.SpellIds.Count < 2) return;
        _applyingSpellIdx.Value = idx;
        ILolBackend backend = Backend;
        int s1 = combo.SpellIds[0];
        int s2 = combo.SpellIds[1];
        bool flashOnD = FlashOnD;
        _ = Task.Run(async () =>
        {
            ClientActionResult res;
            try
            {
                res = await backend.ApplySummonerSpellsAsync(s1, s2, flashOnD).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                res = new ClientActionResult(false, $"应用召唤师技能失败：{ex.Message}");
            }
            UiDispatcher.Post(() =>
            {
                if (!_mounted) return;
                _applyingSpellIdx.Value = null;
                AppHost.Toast(
                    res.Ok ? "已应用召唤师技能" : "应用召唤师技能失败",
                    res.Message,
                    res.Ok ? ToastTone.Success : ToastTone.Warning);
            });
        });
    }

    private string ResolveChampName(int id, string? fallback)
    {
        if (!string.IsNullOrWhiteSpace(fallback) && !fallback.StartsWith('#'))
            return fallback;
        if (ChampNames is not null && ChampNames.TryGetValue(id, out string? mapped) && !string.IsNullOrWhiteSpace(mapped))
            return mapped;
        return !string.IsNullOrWhiteSpace(fallback) ? fallback : $"#{id}";
    }

    private static string ModeLabel(string mode) => mode switch
    {
        "aram" => "大乱斗",
        "arena" => "斗魂竞技场",
        "mayhem" => "海克斯大乱斗",
        _ => "排位峡谷"
    };

    private static string SourceLabel(string? source) => (source ?? "").Trim().ToLowerInvariant() switch
    {
        "qq101" => "101.qq.com",
        "opgg" => "OP.GG",
        "fixture" => "演示样本",
        "" => "未知来源",
        var other => other
    };

    private static string RarityLabel(string? rarity) => (rarity ?? "").Trim().ToLowerInvariant() switch
    {
        "prismatic" => "棱彩",
        "gold" => "黄金",
        "silver" => "白银",
        "weapon" => "天命武器",
        var other => string.IsNullOrWhiteSpace(other) ? "强化" : other
    };

    private static string RarityCardClass(string? rarity) => (rarity ?? "").Trim().ToLowerInvariant() switch
    {
        "prismatic" => "lol-aug-card lol-aug-prismatic",
        "gold" => "lol-aug-card lol-aug-gold",
        "silver" => "lol-aug-card lol-aug-silver",
        "weapon" => "lol-aug-card lol-aug-weapon",
        _ => "lol-aug-card"
    };

    private static string RarityTagClass(string? rarity) => (rarity ?? "").Trim().ToLowerInvariant() switch
    {
        "prismatic" => "lol-tag lol-aug-tag-prismatic",
        "gold" => "lol-tag lol-aug-tag-gold",
        "silver" => "lol-tag lol-aug-tag-silver",
        "weapon" => "lol-tag lol-aug-tag-weapon",
        _ => "lol-tag"
    };

    private static string ItemLabelText(string? label, string fallback) => (label ?? "").Trim().ToLowerInvariant() switch
    {
        "prismatic" => "棱彩",
        "weapon" => "天命武器",
        "starter" => "出门",
        "boots" => "鞋子",
        "core" => "核心",
        "" => fallback,
        _ => label!
    };

    private static string ItemLabelClass(string? label) => (label ?? "").Trim().ToLowerInvariant() switch
    {
        "prismatic" => "lol-tag lol-aug-tag-prismatic",
        "weapon" => "lol-tag lol-aug-tag-weapon",
        "core" => "lol-tag lol-tag-accent",
        _ => "lol-tag"
    };

    private static readonly Dictionary<int, string> RuneNames = new()
    {
        // Styles
        [8000] = "精密",
        [8100] = "主宰",
        [8200] = "巫术",
        [8300] = "启迪",
        [8400] = "坚决",
        // Precision keystones & minor runes
        [8005] = "强攻",
        [8008] = "致命节奏",
        [8010] = "征服者",
        [8021] = "迅捷步法",
        [9101] = "吸收生命",
        [9111] = "凯旋",
        [8009] = "气定神闲",
        [9104] = "欢欣",
        [9105] = "韧性",
        [9103] = "血统",
        [8014] = "致命一击",
        [8017] = "砍倒",
        [8299] = "坚毅不倒",
        // Domination keystones & minor runes
        [8112] = "电刑",
        [8124] = "掠食者",
        [8128] = "黑暗收割",
        [9923] = "丛刃",
        [8126] = "恶意中伤",
        [8139] = "血之滋味",
        [8143] = "猛然冲击",
        [8136] = "僵尸守卫",
        [8120] = "幽灵魄罗",
        [8138] = "眼球收集器",
        [8137] = "第六感",
        [8140] = "炽烈",
        [8141] = "深度守卫",
        [8135] = "寻宝猎人",
        [8134] = "灵性猎手",
        [8105] = "无情猎手",
        [8106] = "终极猎人",
        // Sorcery keystones & minor runes
        [8214] = "艾黎",
        [8229] = "奥术彗星",
        [8230] = "相位猛冲",
        [8224] = "无效化之法球",
        [8226] = "法力流系带",
        [8275] = "灵光披风",
        [8210] = "超然",
        [8234] = "迅捷",
        [8233] = "绝对专注",
        [8237] = "焦灼",
        [8232] = "水上行走",
        [8236] = "风暴聚集",
        // Resolve keystones & minor runes
        [8437] = "不灭之握",
        [8439] = "余震",
        [8465] = "守护者",
        [8446] = "爆破",
        [8463] = "生命源泉",
        [8401] = "护盾猛击",
        [8429] = "调节",
        [8444] = "复苏之风",
        [8473] = "骸骨镀层",
        [8451] = "过度生长",
        [8453] = "复苏",
        [8242] = "坚定",
        // Inspiration keystones & minor runes
        [8351] = "冰川增幅",
        [8360] = "启封的秘籍",
        [8369] = "先攻",
        [8306] = "海克斯闪现",
        [8304] = "神奇之鞋",
        [8321] = "三重补药",
        [8313] = "未来市场",
        [8352] = "小兵去质器",
        [8345] = "饼干配送",
        [8347] = "星界洞悉",
        [8410] = "行近速率",
        [8316] = "多面手"
    };

    private static string RuneLabel(int runeId, string fallback = "符") =>
        RuneNames.TryGetValue(runeId, out string? name) ? name : fallback;

    private static string StatShardLabel(int shardId) => shardId switch
    {
        5008 => "适应之力",
        5005 => "攻速",
        5007 => "技能急速",
        5010 => "移速",
        5001 => "成长生命",
        5011 => "生命值",
        5013 => "韧性/减速",
        5002 => "护甲",
        5003 => "魔抗",
        _ => $"#{shardId}"
    };

    private Node BuildHeader(ChampionBuildGuide? guide, string mode, bool loading)
    {
        var badges = new List<Node>
        {
            new Div
            {
                Key = "cbp-mode",
                Class = mode is "mayhem" or "arena" ? "lol-pill lol-pill-gold" : "lol-pill lol-pill-accent",
                Children = [new Text(ModeLabel(mode))]
            }
        };

        if (guide is not null)
        {
            badges.Add(new Div { Key = "cbp-src", Class = "lol-pill", Children = [new Text(SourceLabel(guide.Source))] });
            if (!string.IsNullOrWhiteSpace(guide.Patch))
                badges.Add(new Div { Key = "cbp-patch", Class = "lol-pill", Children = [new Text($"v{guide.Patch}") { Class = "lol-mono" }] });
            if (!string.IsNullOrWhiteSpace(guide.Position) && !string.Equals(guide.Position, "ALL", StringComparison.OrdinalIgnoreCase))
                badges.Add(new Div { Key = "cbp-pos", Class = "lol-tag lol-tag-info", Children = [new Text(FormatUtils.PositionLabel(guide.Position))] });
            badges.Add(new Div { Key = "cbp-sample", Class = "lol-pill", Children = [new Text($"样本 {guide.SampleGames:N0} 局") { Class = "lol-mono" }] });
            if (guide.LowSample)
                badges.Add(new Div { Key = "cbp-low", Class = "lol-pill lol-pill-amber", Children = [new Text("样本不足 (<200)")] });
        }

        var topRowChildren = new List<Node>
        {
            new Div { Class = "lol-row-wrap min-w-0 lol-grow", Children = new NodeList(badges) }
        };

        if (mode == "ranked")
        {
            topRowChildren.Add(new SegmentedControl
            {
                Size = ControlSize.Small,
                Options = _sourceOptions,
                Value = _source.Value,
                ValueChanged = SwitchSource
            });
        }

        var children = new List<Node>
        {
            new Div { Class = "lol-row-between flex-wrap gap-2", Children = new NodeList(topRowChildren) }
        };

        if (guide is not null)
        {
            var stats = new List<Node>
            {
                new Div
                {
                    Key = "cbp-wr",
                    Class = "lol-row-tight",
                    Children =
                    [
                        new Text("胜率") { Class = "lol-caption" },
                        new Text($"{guide.WinRate * 100:F1}%") { Class = guide.WinRate >= 0.5 ? "lol-h3 lol-mono lol-win" : "lol-h3 lol-mono lol-red" }
                    ]
                },
                new Div
                {
                    Key = "cbp-pr",
                    Class = "lol-row-tight",
                    Children =
                    [
                        new Text("登场") { Class = "lol-caption" },
                        new Text($"{guide.PickRate * 100:F1}%") { Class = "lol-h3 lol-mono" }
                    ]
                },
                new Div
                {
                    Key = "cbp-br",
                    Class = "lol-row-tight",
                    Children =
                    [
                        new Text("禁用") { Class = "lol-caption" },
                        new Text(guide.BanRate > 0 ? $"{guide.BanRate * 100:F1}%" : "—") { Class = "lol-h3 lol-mono" }
                    ]
                }
            };

            if (mode == "arena")
            {
                if (guide.AveragePlace is { } avgPlace)
                {
                    stats.Add(new Div
                    {
                        Key = "cbp-ap",
                        Class = "lol-pill lol-pill-gold",
                        Children = [new Text($"平均名次 #{avgPlace.ToString("F2", CultureInfo.InvariantCulture)}") { Class = "lol-mono" }]
                    });
                }
                if (guide.FirstPlaceRate is { } fp)
                {
                    stats.Add(new Div
                    {
                        Key = "cbp-fp",
                        Class = "lol-pill lol-pill-win",
                        Children = [new Text($"吃鸡率 {(fp * 100.0).ToString("F1", CultureInfo.InvariantCulture)}%") { Class = "lol-mono" }]
                    });
                }
            }

            if (loading)
                stats.Add(new Text("更新中…") { Class = "lol-caption" });

            children.Add(new Div { Class = "lol-row-wrap", Children = new NodeList(stats) });
        }

        children.Add(new Text("默认只读参考，仅在你点击按钮时才显式写入客户端符文页或召唤师技能。") { Class = "lol-caption" });

        return new Div
        {
            Class = "lol-panel-muted gap-1.5",
            Children = new NodeList(children)
        };
    }

    private Node BuildRunesSection(ChampionBuildGuide guide)
    {
        var rows = new List<Node>();
        var list = guide.Runes.Take(2).ToList();
        int? applyingRune = _applyingRuneIdx.Value;
        for (int i = 0; i < list.Count; i++)
        {
            int runeIdx = i;
            BuildRuneSet rs = list[i];
            bool isApplying = applyingRune == runeIdx;
            var primaryNodes = new List<Node>();
            if (rs.PrimaryStyleId > 0)
            {
                primaryNodes.Add(new AssetIcon
                {
                    Key = $"r-ps-{i}-{rs.PrimaryStyleId}",
                    Backend = Backend,
                    Kind = "perk",
                    AssetId = rs.PrimaryStyleId,
                    Label = RuneLabel(rs.PrimaryStyleId, "主系"),
                    Size = "xs",
                    Round = true
                });
            }
            for (int pi = 0; pi < rs.PrimaryPerkIds.Count; pi++)
            {
                int pid = rs.PrimaryPerkIds[pi];
                primaryNodes.Add(new AssetIcon
                {
                    Key = $"r-p-{i}-{pi}-{pid}",
                    Backend = Backend,
                    Kind = "perk",
                    AssetId = pid,
                    Label = RuneLabel(pid),
                    Size = pi == 0 ? "sm" : "xs",
                    Round = true
                });
            }

            var subNodes = new List<Node>();
            if (rs.SubStyleId > 0)
            {
                subNodes.Add(new AssetIcon
                {
                    Key = $"r-ss-{i}-{rs.SubStyleId}",
                    Backend = Backend,
                    Kind = "perk",
                    AssetId = rs.SubStyleId,
                    Label = RuneLabel(rs.SubStyleId, "副系"),
                    Size = "xs",
                    Round = true
                });
            }
            for (int si = 0; si < rs.SubPerkIds.Count; si++)
            {
                int sid = rs.SubPerkIds[si];
                subNodes.Add(new AssetIcon
                {
                    Key = $"r-s-{i}-{si}-{sid}",
                    Backend = Backend,
                    Kind = "perk",
                    AssetId = sid,
                    Label = RuneLabel(sid),
                    Size = "xs",
                    Round = true
                });
            }

            var shardNodes = rs.StatShardIds.Select((sh, shi) => (Node)new Div
            {
                Key = $"r-sh-{i}-{shi}-{sh}",
                Class = "lol-tag",
                Children = [new Text(StatShardLabel(sh))]
            }).ToList();

            rows.Add(new Div
            {
                Key = $"rune-set-{i}-{rs.PrimaryStyleId}-{rs.SubStyleId}",
                Class = "lol-build-rune-row",
                Children =
                [
                    new Div
                    {
                        Class = "lol-col-tight min-w-0 lol-grow",
                        Children =
                        [
                            new Div { Class = "lol-row-wrap", Style = "gap:6px;", Children = new NodeList(primaryNodes) },
                            new Div
                            {
                                Class = "lol-row-wrap",
                                Style = "gap:4px;",
                                Children =
                                [
                                    new Div { Class = "lol-row-tight", Style = "gap:3px;", Children = new NodeList(subNodes) },
                                    new Div { Class = "lol-row-wrap", Style = "gap:3px;", Children = new NodeList(shardNodes) }
                                ]
                            }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-col-tight items-end shrink-0",
                        Style = "gap:4px;",
                        Children =
                        [
                            new Text($"胜率 {rs.WinRate * 100:F1}%") { Class = rs.WinRate >= 0.5 ? "lol-caption lol-mono lol-win" : "lol-caption lol-mono lol-red" },
                            new Text($"选取 {rs.PickRate * 100:F1}% · {rs.Games:N0} 场") { Class = "lol-caption lol-mono" },
                            new AwA.Arc.Button
                            {
                                Variant = ButtonVariant.Primary,
                                Size = ControlSize.Small,
                                Disabled = applyingRune is not null,
                                OnClick = ev =>
                                {
                                    ev.StopPropagation();
                                    ApplyRunePage(runeIdx, rs);
                                },
                                Children = [new Text(isApplying ? "写入中…" : "一键写入符文页")]
                            }
                        ]
                    }
                ]
            });
        }

        return new Div
        {
            Key = "cbp-runes",
            Class = "lol-build-section",
            Children =
            [
                new Div
                {
                    Class = "lol-row-between",
                    Children =
                    [
                        new Text("符文方案（默认只读，可手动写入）") { Class = "lol-h3" },
                        new Div { Class = "lol-tag", Children = [new Text("手动写入")] }
                    ]
                },
                new Div { Class = "lol-col gap-1.5", Children = new NodeList(rows) }
            ]
        };
    }

    private Node BuildAugmentsSection(ChampionBuildGuide guide, string mode)
    {
        bool hasWeapon = guide.Augments.Any(a => string.Equals(a.Rarity, "weapon", StringComparison.OrdinalIgnoreCase));
        string filter = _augRarityFilter.Value;
        var filtered = filter == "all"
            ? guide.Augments
            : guide.Augments.Where(a => string.Equals(a.Rarity, filter, StringComparison.OrdinalIgnoreCase)).ToList();

        var cards = new List<Node>(filtered.Count);
        for (int i = 0; i < filtered.Count; i++)
        {
            AugmentRecommendation a = filtered[i];
            var statItems = new List<Node>
            {
                new Text($"胜 {a.WinRate * 100:F1}%") { Class = a.WinRate >= 0.5 ? "lol-caption lol-mono lol-win" : "lol-caption lol-mono lol-red" },
                new Text($"选 {a.PickRate * 100:F1}%") { Class = "lol-caption lol-mono" }
            };
            if (Math.Abs(a.Lift) >= 0.0005)
            {
                string sign = a.Lift > 0 ? "+" : "";
                statItems.Add(new Text($"提升 {sign}{a.Lift * 100:F1}%") { Class = a.Lift >= 0 ? "lol-caption lol-mono lol-accent" : "lol-caption lol-mono lol-red" });
            }
            if (a.AveragePlace is { } ap)
                statItems.Add(new Text($"均名 #{ap.ToString("F2", CultureInfo.InvariantCulture)}") { Class = "lol-caption lol-mono lol-gold" });
            if (a.FirstPlaceRate is { } fp)
                statItems.Add(new Text($"吃鸡 {(fp * 100.0).ToString("F1", CultureInfo.InvariantCulture)}%") { Class = "lol-caption lol-mono lol-win" });

            var cardChildren = new List<Node>
            {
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
                                new Div { Class = RarityTagClass(a.Rarity), Children = [new Text(RarityLabel(a.Rarity))] },
                                new Text(string.IsNullOrWhiteSpace(a.Name) ? $"强化 #{a.AugmentId}" : a.Name) { Class = "lol-h3 lol-truncate" }
                            ]
                        },
                        !string.IsNullOrWhiteSpace(a.Grade)
                            ? new Div { Class = "lol-tag lol-tag-accent", Children = [new Text(a.Grade) { Class = "lol-mono" }] }
                            : new Div()
                    ]
                }
            };
            if (!string.IsNullOrWhiteSpace(a.Description))
                cardChildren.Add(new Text(a.Description) { Class = "lol-caption" });
            cardChildren.Add(new Div { Class = "lol-row-wrap", Style = "gap:6px;", Children = new NodeList(statItems) });

            cards.Add(new Div
            {
                Key = $"aug-{a.AugmentId}-{i}",
                Class = RarityCardClass(a.Rarity),
                Children = new NodeList(cardChildren)
            });
        }

        string title = mode == "arena" ? "斗魂强化推荐" : "海克斯强化与天命武器";
        return new Div
        {
            Key = "cbp-augments",
            Class = "lol-build-section",
            Children =
            [
                new Div
                {
                    Class = "lol-row-between flex-wrap gap-2",
                    Children =
                    [
                        new Text($"{title} ({filtered.Count})") { Class = "lol-h3" },
                        new SegmentedControl
                        {
                            Size = ControlSize.Small,
                            Options = hasWeapon ? _rarityOptionsWithWeapon : _rarityOptionsBase,
                            Value = filter,
                            ValueChanged = v => _augRarityFilter.Value = v
                        }
                    ]
                },
                cards.Count > 0
                    ? new Div { Class = "lol-aug-grid", Children = new NodeList(cards) }
                    : new Text("当前稀有度暂无推荐强化。") { Class = "lol-caption" }
            ]
        };
    }

    private Node BuildItemGroup(string groupKey, string groupTitle, IReadOnlyList<BuildItemPath> paths, string defaultLabel)
    {
        if (paths.Count == 0) return new Div();

        var rows = new List<Node>(paths.Count);
        for (int i = 0; i < paths.Count; i++)
        {
            BuildItemPath p = paths[i];
            var iconNodes = new List<Node>();
            for (int ii = 0; ii < p.ItemIds.Count; ii++)
            {
                int itemId = p.ItemIds[ii];
                if (itemId <= 0) continue;
                if (iconNodes.Count > 0 && p.ItemIds.Count > 1 && defaultLabel == "核心")
                    iconNodes.Add(new Text("→") { Key = $"{groupKey}-arr-{i}-{ii}", Class = "lol-caption" });

                iconNodes.Add(new AssetIcon
                {
                    Key = $"{groupKey}-it-{i}-{ii}-{itemId}",
                    Backend = Backend,
                    Kind = "item",
                    AssetId = itemId,
                    Label = itemId.ToString(CultureInfo.InvariantCulture),
                    Size = "item"
                });
            }

            string badgeText = ItemLabelText(p.Label, defaultLabel);
            rows.Add(new Div
            {
                Key = $"{groupKey}-row-{i}",
                Class = "lol-build-item-row",
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-wrap min-w-0 lol-grow",
                        Style = "gap:4px;",
                        Children =
                        [
                            new Div { Class = ItemLabelClass(p.Label), Children = [new Text(badgeText)] },
                            new Div { Class = "lol-row-tight", Style = "gap:3px;", Children = new NodeList(iconNodes) }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-row-tight shrink-0",
                        Style = "gap:6px;",
                        Children =
                        [
                            new Text($"胜 {p.WinRate * 100:F1}%") { Class = p.WinRate >= 0.5 ? "lol-caption lol-mono lol-win" : "lol-caption lol-mono lol-red" },
                            new Text($"选 {p.PickRate * 100:F1}%") { Class = "lol-caption lol-mono" },
                            new Text($"{p.Games:N0}场") { Class = "lol-caption lol-mono" }
                        ]
                    }
                ]
            });
        }

        return new Div
        {
            Key = groupKey,
            Class = "lol-col gap-1",
            Children =
            [
                new Text(groupTitle) { Class = "lol-caption font-semibold" },
                new Div { Class = "lol-col gap-1", Children = new NodeList(rows) }
            ]
        };
    }

    private Node BuildItemsSection(ChampionBuildGuide guide)
    {
        return new Div
        {
            Key = "cbp-items",
            Class = "lol-build-section",
            Children =
            [
                new Text("出装路径") { Class = "lol-h3" },
                BuildItemGroup("it-starter", "出门装", guide.StarterItems, "出门"),
                BuildItemGroup("it-boots", "鞋子", guide.Boots, "鞋子"),
                BuildItemGroup("it-core", "核心 / 棱彩 / 武器", guide.CoreItems, "核心")
            ]
        };
    }

    private Node BuildSkillsAndSpellsSection(ChampionBuildGuide guide)
    {
        var duo = new List<Node>();

        if (guide.SkillOrders.Count > 0)
        {
            BuildSkillOrder sk = guide.SkillOrders[0];

            duo.Add(new Div
            {
                Key = "cbp-skills",
                Class = "lol-build-section lol-build-skill-block",
                Children =
                [
                    new Text("技能加点") { Class = "lol-h3" },
                    new SkillOrderMatrix
                    {
                        Key = "cbp-skill-matrix",
                        Sequence = sk.Sequence,
                        MaxPriority = sk.MaxPriority,
                        MetaText = string.Create(CultureInfo.InvariantCulture,
                            $"胜 {sk.WinRate * 100:F1}% · 选 {sk.PickRate * 100:F1}% · {sk.Games:N0} 场")
                    }
                ]
            });
        }

        if (guide.Spells.Count > 0)
        {
            var spellRows = new List<Node>();
            int? applyingSpell = _applyingSpellIdx.Value;
            for (int i = 0; i < Math.Min(3, guide.Spells.Count); i++)
            {
                int spellIdx = i;
                BuildSpellCombo sp = guide.Spells[i];
                bool isApplyingSpell = applyingSpell == spellIdx;
                var icons = sp.SpellIds.Take(2).Select((sid, idx) => (Node)new AssetIcon
                {
                    Key = $"sp-c-{i}-{idx}-{sid}",
                    Backend = Backend,
                    Kind = "spell",
                    AssetId = sid,
                    Label = sid.ToString(CultureInfo.InvariantCulture),
                    Size = "sm"
                }).ToList();

                spellRows.Add(new Div
                {
                    Key = $"sp-row-{i}",
                    Class = "lol-row-between gap-2",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-row-tight",
                            Style = "gap:6px;",
                            Children =
                            [
                                new Div { Class = "lol-row-tight", Style = "gap:4px;", Children = new NodeList(icons) },
                                new Text($"胜 {sp.WinRate * 100:F1}% · 选 {sp.PickRate * 100:F1}%") { Class = "lol-caption lol-mono" }
                            ]
                        },
                        sp.SpellIds.Count >= 2
                            ? new AwA.Arc.Button
                            {
                                Variant = ButtonVariant.Secondary,
                                Size = ControlSize.Small,
                                Disabled = applyingSpell is not null,
                                OnClick = ev =>
                                {
                                    ev.StopPropagation();
                                    ApplySpells(spellIdx, sp);
                                },
                                Children = [new Text(isApplyingSpell ? "应用中…" : "应用技能")]
                            }
                            : new Div()
                    ]
                });
            }

            duo.Add(new Div
            {
                Key = "cbp-spells",
                Class = "lol-build-section lol-build-spell-block",
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-between gap-2",
                        Children =
                        [
                            new Text("召唤师技能") { Class = "lol-h3" },
                            new Div { Class = "lol-tag", Children = [new Text(FlashOnD ? "闪现 D 键" : "闪现 F 键")] }
                        ]
                    },
                    new Div { Class = "lol-col gap-1.5", Children = new NodeList(spellRows) }
                ]
            });
        }

        if (duo.Count == 0) return new Div();
        return new Div { Key = "cbp-duo", Class = "lol-build-duo", Children = new NodeList(duo) };
    }

    private Node BuildSynergiesSection(ChampionBuildGuide guide)
    {
        if (guide.Synergies.Count == 0) return new Div();

        var chips = guide.Synergies.Take(8).Select((s, i) =>
        {
            string name = ResolveChampName(s.ChampionId, s.ChampionName);
            string deltaSign = s.SynergyDelta > 0 ? "+" : "";
            return (Node)new Div
            {
                Key = $"syn-{i}-{s.ChampionId}",
                Class = "lol-counter-chip",
                Children =
                [
                    new AssetIcon
                    {
                        Key = $"syn-ic-{i}-{s.ChampionId}",
                        Backend = Backend,
                        Kind = "champion",
                        AssetId = s.ChampionId,
                        Label = name,
                        Size = "sm"
                    },
                    new Div
                    {
                        Class = "lol-col-tight min-w-0 lol-grow",
                        Children =
                        [
                            new Div
                            {
                                Class = "lol-row-tight min-w-0",
                                Children =
                                [
                                    new Text(name) { Class = "lol-caption font-semibold lol-truncate" },
                                    !string.IsNullOrWhiteSpace(s.Position) && !string.Equals(s.Position, "ALL", StringComparison.OrdinalIgnoreCase)
                                        ? new Text(FormatUtils.PositionLabel(s.Position)) { Class = "lol-caption shrink-0" }
                                        : new Div()
                                ]
                            },
                            new Text($"胜 {s.WinRate * 100:F1}% · 协同 {deltaSign}{s.SynergyDelta * 100:F1}% · {s.Games:N0}场")
                            {
                                Class = s.WinRate >= 0.5 ? "lol-caption lol-mono lol-win" : "lol-caption lol-mono lol-red"
                            }
                        ]
                    }
                ]
            };
        }).ToList();

        return new Div
        {
            Key = "cbp-synergies",
            Class = "lol-build-section",
            Children =
            [
                new Text($"最佳搭档 ({guide.Synergies.Count})") { Class = "lol-h3" },
                new Div { Class = "lol-counter-strip", Children = new NodeList(chips) }
            ]
        };
    }

    private Node BuildMatchupsSection(ChampionBuildGuide guide, string mode)
    {
        if (guide.Matchups.Count == 0)
        {
            return new Div
            {
                Key = "cbp-matchups-empty",
                Class = "lol-build-section",
                Children =
                [
                    new Text("对位克制") { Class = "lol-h3" },
                    new Text("当前模式暂无对位克制数据。") { Class = "lol-caption" }
                ]
            };
        }

        var overrides = _twoSidedOverrides.Value;
        int? verifyingId = _verifyingOpponentId.Value;

        var rows = new List<Node>(guide.Matchups.Count);
        for (int i = 0; i < guide.Matchups.Count; i++)
        {
            ChampionMatchupDetail raw = guide.Matchups[i];
            ChampionMatchupDetail m = overrides.TryGetValue(raw.OpponentChampionId, out var ov) ? ov : raw;
            ChampionMatchupDetail captured = m;
            string oppName = ResolveChampName(m.OpponentChampionId, m.OpponentName);
            bool isVerifying = verifyingId == m.OpponentChampionId;

            var nameBadges = new List<Node>
            {
                new Text(oppName) { Class = "lol-caption font-semibold lol-truncate" }
            };
            if (m.TwoSidedVerified)
            {
                nameBadges.Add(new Div
                {
                    Key = $"mu-v-{i}-{m.OpponentChampionId}",
                    Class = "lol-tag lol-tag-positive",
                    Children = [new Text("双视角校验")]
                });
            }

            string lkrText = m.LaneKillRate is { } lkr ? $"{lkr * 100:F1}%" : "—";
            string subLine = m.TwoSidedVerified && m.EnemyWinRate is { } ewr
                ? $"敌方视角：胜 {ewr * 100:F1}%" + (m.EnemyLaneKillRate is { } elkr ? $" · 击杀 {elkr * 100:F1}%" : "")
                : $"{m.Games:N0} 场对局样本";

            var rightChildren = new List<Node>
            {
                new Div
                {
                    Class = "lol-col-tight items-end shrink-0",
                    Children =
                    [
                        new Text($"胜率 {m.WinRate * 100:F1}%") { Class = m.WinRate >= 0.5 ? "lol-caption lol-mono lol-win" : "lol-caption lol-mono lol-red" },
                        new Text($"对线击杀率 {lkrText}") { Class = "lol-caption lol-mono" }
                    ]
                }
            };

            if (!m.TwoSidedVerified && mode == "ranked" && m.OpponentChampionId > 0)
            {
                rightChildren.Add(new AwA.Arc.Button
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    Disabled = isVerifying,
                    OnClick = ev =>
                    {
                        ev.StopPropagation();
                        VerifyTwoSided(captured);
                    },
                    Children = [new Text(isVerifying ? "校验中…" : "双视角校验")]
                });
            }

            rows.Add(new Div
            {
                Key = $"mu-{i}-{m.OpponentChampionId}",
                Class = "lol-build-matchup-row",
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-tight min-w-0 lol-grow",
                        Children =
                        [
                            new AssetIcon
                            {
                                Key = $"mu-ic-{i}-{m.OpponentChampionId}",
                                Backend = Backend,
                                Kind = "champion",
                                AssetId = m.OpponentChampionId,
                                Label = oppName,
                                Size = "sm"
                            },
                            new Div
                            {
                                Class = "lol-col-tight min-w-0 lol-grow",
                                Children =
                                [
                                    new Div { Class = "lol-row-tight min-w-0 flex-wrap", Children = new NodeList(nameBadges) },
                                    new Text(subLine) { Class = "lol-caption lol-mono lol-truncate" }
                                ]
                            }
                        ]
                    },
                    new Div { Class = "lol-row-tight shrink-0", Style = "gap:8px;", Children = new NodeList(rightChildren) }
                ]
            });
        }

        return new Div
        {
            Key = "cbp-matchups",
            Class = "lol-build-section",
            Children =
            [
                new Text($"对位克制 ({guide.Matchups.Count})") { Class = "lol-h3" },
                new Div { Class = "lol-col gap-1.5", Children = new NodeList(rows) }
            ]
        };
    }

    protected override Node Build()
    {
        string mode = NormalizedMode();
        string section = (InitialSection ?? "all").Trim().ToLowerInvariant();
        ChampionBuildGuide? guide = _guide.Value;
        bool loading = _loading.Value;
        string? error = _error.Value;

        var children = new List<Node>
        {
            BuildHeader(guide, mode, loading)
        };

        if (loading && guide is null)
        {
            children.Add(new Div
            {
                Key = "cbp-loading",
                Class = "lol-panel-muted",
                Children = [new Text($"正在加载 {ChampionName} 的{ModeLabel(mode)}出装与强化数据…") { Class = "lol-caption" }]
            });
            return new Div { Class = "lol-build-panel", Children = new NodeList(children) };
        }

        if (!string.IsNullOrWhiteSpace(error) && guide is null)
        {
            children.Add(new Div
            {
                Key = "cbp-error",
                Class = "lol-banner-amber",
                Children =
                [
                    new Text($"加载出装数据失败：{error}") { Class = "lol-caption lol-amber" },
                    new AwA.Arc.Button
                    {
                        Variant = ButtonVariant.Secondary,
                        Size = ControlSize.Small,
                        OnClick = _ => TriggerLoadIfNeeded(force: true),
                        Children = [new Text("重试")]
                    }
                ]
            });
            return new Div { Class = "lol-build-panel", Children = new NodeList(children) };
        }

        if (guide is null)
        {
            children.Add(new Div
            {
                Key = "cbp-empty",
                Class = "lol-panel-muted",
                Children =
                [
                    new Text($"暂无 {ChampionName} 在{ModeLabel(mode)}模式下的出装参考数据。") { Class = "lol-caption" }
                ]
            });
            return new Div { Class = "lol-build-panel", Children = new NodeList(children) };
        }

        bool showBuild = section is "all" or "build";
        bool showMatchups = section is "all" or "matchups";

        if (showBuild)
        {
            if (guide.Augments.Count > 0)
                children.Add(BuildAugmentsSection(guide, mode));
            if (guide.Runes.Count > 0)
                children.Add(BuildRunesSection(guide));
            children.Add(BuildItemsSection(guide));
            if (guide.SkillOrders.Count > 0 || guide.Spells.Count > 0)
                children.Add(BuildSkillsAndSpellsSection(guide));
        }

        if (showMatchups)
        {
            if (guide.Synergies.Count > 0)
                children.Add(BuildSynergiesSection(guide));
            children.Add(BuildMatchupsSection(guide, mode));
        }

        return new Div
        {
            Class = "lol-build-panel",
            Children = new NodeList(children)
        };
    }
}

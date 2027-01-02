using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using Input = AwA.Arc.Input;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Compact, collapsible multi-facet match history filter bar with saved presets.
/// Defaults to collapsed (1 toggle chip + active count badge + preset quick pills).
/// </summary>
public sealed partial class MatchFilterBar : Component
{
    public MatchFilterQuery Query { get; set; } = new();
    public IReadOnlyList<MatchFilterPreset> Presets { get; set; } = [];
    public IReadOnlyList<SelectOption> ChampionOptions { get; set; } = [];
    public Action<MatchFilterQuery>? OnQueryChanged { get; set; }
    public Action<string, MatchFilterQuery>? OnSavePreset { get; set; }
    public Action<string>? OnDeletePreset { get; set; }

    protected override bool PropsEqual(Component other) => other is MatchFilterBar o
        && Equals(Query, o.Query)
        && ReferenceEquals(Presets, o.Presets)
        && ReferenceEquals(ChampionOptions, o.ChampionOptions);

    protected override void AdoptProps(Component other)
    {
        var o = (MatchFilterBar)other;
        Query = o.Query;
        Presets = o.Presets;
        ChampionOptions = o.ChampionOptions;
        OnQueryChanged = o.OnQueryChanged;
        OnSavePreset = o.OnSavePreset;
        OnDeletePreset = o.OnDeletePreset;
    }

    private readonly State<bool> _expanded = new(false);
    private readonly State<string> _presetName = new("");

    private static readonly List<SegmentedOption> _positionOptions =
    [
        new("all", "全部"),
        new("TOP", "上单"),
        new("JUNGLE", "打野"),
        new("MIDDLE", "中单"),
        new("BOTTOM", "下路"),
        new("UTILITY", "辅助")
    ];

    private static readonly List<SegmentedOption> _durationOptions =
    [
        new("0", "不限"),
        new("15", "15分+"),
        new("25", "25分+"),
        new("35", "35分+")
    ];

    private static readonly List<SegmentedOption> _damageOptions =
    [
        new("0", "不限"),
        new("0.20", "20%+"),
        new("0.25", "25%+"),
        new("0.30", "30%+")
    ];

    private static int CountActiveFilters(MatchFilterQuery q)
    {
        int n = 0;
        if (q.ChampionId is > 0) n++;
        if (!string.IsNullOrWhiteSpace(q.Position) && !string.Equals(q.Position, "all", StringComparison.OrdinalIgnoreCase)) n++;
        if (q.MinDurationMin is > 0) n++;
        if (q.MinDamageShare is > 0) n++;
        if (q.OnlyMultiKill) n++;
        if (!string.IsNullOrWhiteSpace(q.TeammateQuery)) n++;
        return n;
    }

    private void Emit(MatchFilterQuery next) => OnQueryChanged?.Invoke(next);

    private void SaveCurrentPreset()
    {
        string name = _presetName.Peek().Trim();
        if (string.IsNullOrEmpty(name)) return;
        OnSavePreset?.Invoke(name, Query);
        _presetName.Value = "";
    }

    protected override Node Build()
    {
        MatchFilterQuery q = Query ?? new MatchFilterQuery();
        int activeCount = CountActiveFilters(q);
        bool expanded = _expanded.Value;

        var topRowChildren = new List<Node>
        {
            new Div
            {
                Key = "mf-toggle",
                Class = expanded || activeCount > 0 ? "lol-filter-toggle lol-filter-toggle-active" : "lol-filter-toggle",
                OnClick = ev => _expanded.Value = !_expanded.Peek(),
                Children =
                [
                    new Icon(ArcIcons.SlidersHorizontal) { Size = "12px" },
                    new Text("高级筛选"),
                    activeCount > 0
                        ? new Div { Class = "lol-filter-count", Children = [new Text(activeCount.ToString(CultureInfo.InvariantCulture)) { Class = "lol-mono" }] }
                        : new Div(),
                    new Icon(expanded ? ArcIcons.ChevronUp : ArcIcons.ChevronDown) { Size = "12px" }
                ]
            }
        };

        if (activeCount > 0)
        {
            topRowChildren.Add(new AwA.Arc.Button
            {
                Key = "mf-clear-inline",
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = ev => Emit(new MatchFilterQuery()),
                Children = [new Icon(ArcIcons.FilterX) { Size = "12px" }, new Text("清空")]
            });
        }

        if (Presets.Count > 0)
        {
            topRowChildren.Add(new Text("预设：") { Class = "lol-caption" });
            for (int i = 0; i < Presets.Count; i++)
            {
                MatchFilterPreset preset = Presets[i];
                string pid = preset.Id;
                MatchFilterQuery pq = preset.Query;
                bool isCurrent = Equals(q, pq);

                topRowChildren.Add(new Div
                {
                    Key = $"mf-preset-{pid}",
                    Class = isCurrent ? "lol-filter-preset lol-filter-preset-active" : "lol-filter-preset",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-filter-preset-btn",
                            OnClick = ev => Emit(pq),
                            Children = [new Text(preset.Name)]
                        },
                        OnDeletePreset is not null
                            ? new Div
                            {
                                Class = "lol-filter-preset-del",
                                OnClick = ev => { ev.StopPropagation(); OnDeletePreset.Invoke(pid); },
                                Children = [new Icon(ArcIcons.X) { Size = "10px" }]
                            }
                            : new Div()
                    ]
                });
            }
        }

        var rootChildren = new List<Node>
        {
            new Div
            {
                Class = "lol-filter-head",
                Children = new NodeList(topRowChildren)
            }
        };

        if (expanded)
        {
            string posVal = string.IsNullOrWhiteSpace(q.Position) ? "all" : q.Position!;
            string durVal = q.MinDurationMin switch
            {
                >= 35 => "35",
                >= 25 => "25",
                >= 15 => "15",
                _ => "0"
            };
            string dmgVal = q.MinDamageShare switch
            {
                >= 0.295 => "0.30",
                >= 0.245 => "0.25",
                >= 0.195 => "0.20",
                _ => "0"
            };

            var champOpts = new List<SelectOption>(ChampionOptions.Count + 1)
            {
                new("all", "全部英雄")
            };
            for (int i = 0; i < ChampionOptions.Count; i++)
                champOpts.Add(ChampionOptions[i]);

            string champVal = q.ChampionId is > 0 ? q.ChampionId.Value.ToString(CultureInfo.InvariantCulture) : "all";

            rootChildren.Add(new Div
            {
                Class = "lol-filter-drawer",
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-wrap gap-3",
                        Children =
                        [
                            new Div
                            {
                                Class = "lol-filter-group",
                                Children =
                                [
                                    new Text("分路") { Class = "lol-caption shrink-0" },
                                    new SegmentedControl
                                    {
                                        Size = ControlSize.Small,
                                        Options = _positionOptions,
                                        Value = posVal,
                                        ValueChanged = v => Emit(q with { Position = v == "all" ? null : v })
                                    }
                                ]
                            },
                            new Div
                            {
                                Class = "lol-filter-group",
                                Children =
                                [
                                    new Text("最少时长") { Class = "lol-caption shrink-0" },
                                    new SegmentedControl
                                    {
                                        Size = ControlSize.Small,
                                        Options = _durationOptions,
                                        Value = durVal,
                                        ValueChanged = v => Emit(q with
                                        {
                                            MinDurationMin = int.TryParse(v, out int mins) && mins > 0 ? mins : null
                                        })
                                    }
                                ]
                            },
                            new Div
                            {
                                Class = "lol-filter-group",
                                Children =
                                [
                                    new Text("伤害占比") { Class = "lol-caption shrink-0" },
                                    new SegmentedControl
                                    {
                                        Size = ControlSize.Small,
                                        Options = _damageOptions,
                                        Value = dmgVal,
                                        ValueChanged = v => Emit(q with
                                        {
                                            MinDamageShare = double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double ds) && ds > 0 ? ds : null
                                        })
                                    }
                                ]
                            }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-row-wrap gap-3",
                        Children =
                        [
                            ChampionOptions.Count > 0
                                ? new Div
                                {
                                    Class = "lol-filter-group",
                                    Children =
                                    [
                                        new Text("英雄") { Class = "lol-caption shrink-0" },
                                        new Select
                                        {
                                            Size = ControlSize.Small,
                                            Class = "w-36",
                                            Options = champOpts,
                                            Value = champVal,
                                            ValueChanged = v => Emit(q with
                                            {
                                                ChampionId = int.TryParse(v, out int cid) && cid > 0 ? cid : null
                                            })
                                        }
                                    ]
                                }
                                : new Div(),
                            new Div
                            {
                                Class = "lol-filter-group",
                                Children =
                                [
                                    new Text("同队玩家") { Class = "lol-caption shrink-0" },
                                    new Input
                                    {
                                        Size = ControlSize.Small,
                                        Class = "w-40",
                                        Placeholder = "昵称 / #标签模糊匹配",
                                        Value = q.TeammateQuery ?? "",
                                        ValueChanged = v => Emit(q with { TeammateQuery = string.IsNullOrWhiteSpace(v) ? null : v })
                                    }
                                ]
                            },
                            new Switch
                            {
                                Label = "仅多杀局",
                                Checked = q.OnlyMultiKill,
                                CheckedChanged = v => Emit(q with { OnlyMultiKill = v })
                            }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-filter-actions",
                        Children =
                        [
                            new Div
                            {
                                Class = "lol-row-tight flex-wrap",
                                Children =
                                [
                                    new Input
                                    {
                                        Size = ControlSize.Small,
                                        Class = "w-44",
                                        Placeholder = "输入预设名（如：中单C局）",
                                        Value = _presetName.Value,
                                        ValueChanged = v => _presetName.Value = v
                                    },
                                    new AwA.Arc.Button
                                    {
                                        Variant = ButtonVariant.Secondary,
                                        Size = ControlSize.Small,
                                        Disabled = string.IsNullOrWhiteSpace(_presetName.Value) || OnSavePreset is null,
                                        OnClick = ev => SaveCurrentPreset(),
                                        Children = [new Icon(ArcIcons.Plus) { Size = "12px" }, new Text("保存为预设")]
                                    }
                                ]
                            },
                            new AwA.Arc.Button
                            {
                                Variant = ButtonVariant.Ghost,
                                Size = ControlSize.Small,
                                Disabled = activeCount == 0,
                                OnClick = ev => Emit(new MatchFilterQuery()),
                                Children = [new Icon(ArcIcons.RotateCcw) { Size = "12px" }, new Text("重置筛选")]
                            }
                        ]
                    }
                ]
            });
        }

        return new Div
        {
            Class = "lol-filter-bar",
            Children = new NodeList(rootChildren)
        };
    }
}

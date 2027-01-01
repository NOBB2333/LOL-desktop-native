using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Deep match review panel consuming <see cref="ILolBackend.GetMatchReviewAsync"/>:
/// 1. 14m five-lane MatchupBoard (gold diff, CS diff, damage share, verdict)
/// 2. Completed item spike timeline vs lane opponent / lobby median
/// 3. Skill order 1-18 badges &amp; late/missed ult inspection
/// 4. 10-minute vision buckets (placed / killed / control wards)
/// 5. Key >=1500g 2-min TurnSwings &amp; role-aware benchmark range bars
/// </summary>
public sealed partial class MatchReviewPanel : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public long GameId { get; set; }
    public string? SubjectPuuid { get; set; }
    public bool IsDark { get; set; }

    protected override bool PropsEqual(Component other) => other is MatchReviewPanel o
        && ReferenceEquals(Backend, o.Backend)
        && GameId == o.GameId
        && string.Equals(SubjectPuuid, o.SubjectPuuid, StringComparison.OrdinalIgnoreCase)
        && IsDark == o.IsDark;

    protected override void AdoptProps(Component other)
    {
        var o = (MatchReviewPanel)other;
        Backend = o.Backend;
        GameId = o.GameId;
        SubjectPuuid = o.SubjectPuuid;
        IsDark = o.IsDark;
        TriggerLoad();
    }

    private readonly State<bool> _loading = new(true);
    private readonly State<MatchReviewReport?> _report = new((MatchReviewReport?)null);
    private readonly State<string?> _error = new((string?)null);
    private string _loadedKey = "";
    private bool _mounted;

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
        if (GameId <= 0)
        {
            _loadedKey = key;
            _report.Value = null;
            _error.Value = "缺少有效对局 ID，无法生成复盘指标。";
            _loading.Value = false;
            return;
        }
        if (_loadedKey == key) return;
        _loadedKey = key;
        _loading.Value = true;
        _error.Value = null;
        _report.Value = null;

        long gid = GameId;
        string? subj = SubjectPuuid;
        ILolBackend backend = Backend;

        _ = Task.Run(async () =>
        {
            MatchReviewReport? report = null;
            string? err = null;
            try
            {
                report = await backend.GetMatchReviewAsync(gid, subj).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                err = string.IsNullOrWhiteSpace(ex.Message) ? "复盘分析读取失败" : ex.Message;
            }

            UiDispatcher.Post(() =>
            {
                if (!_mounted || _loadedKey != key) return;
                _report.Value = report;
                _error.Value = err;
                _loading.Value = false;
            });
        });
    }

    private Node BuildMatchupBoard(IReadOnlyList<LaneMatchupRow> rows)
    {
        if (rows.Count == 0)
        {
            return new Div
            {
                Key = "rv-mb",
                Class = "lol-panel-muted",
                Children =
                [
                    new Text("14 分钟五路对位板") { Class = "lol-h3" },
                    new Text("当前模式无标准五路对位数据（如大乱斗/竞技场或样本不足）。") { Class = "lol-caption" }
                ]
            };
        }

        var rowNodes = new List<Node>(rows.Count);
        for (int i = 0; i < rows.Count; i++)
        {
            LaneMatchupRow r = rows[i];
            string roleLbl = FormatUtils.PositionLabel(r.Role);
            string diffGoldText = r.GoldDiff14.HasValue ? FormatUtils.SignedGold(r.GoldDiff14.Value) : "—";
            string diffGoldCls = r.GoldDiff14 switch
            {
                > 0 => "lol-win lol-mono font-bold",
                < 0 => "lol-red lol-mono font-bold",
                _ => "lol-caption lol-mono"
            };
            string csDiffText = r.CsDiff14.HasValue
                ? (r.CsDiff14.Value > 0 ? $"+{r.CsDiff14.Value} 刀" : $"{r.CsDiff14.Value} 刀")
                : "补刀 —";
            string verdictCls = r.Verdict.Contains("蓝方", StringComparison.Ordinal)
                ? "lol-tag lol-tag-info"
                : r.Verdict.Contains("红方", StringComparison.Ordinal)
                    ? "lol-tag lol-tag-negative"
                    : "lol-tag";

            rowNodes.Add(new Div
            {
                Key = $"mb-{i}-{r.Role}",
                Class = "lol-matchup-row",
                Children =
                [
                    // Blue side
                    new Div
                    {
                        Class = "lol-matchup-side lol-matchup-blue",
                        Children =
                        [
                            new AssetIcon { Key = $"mb-bi-{i}-{r.BlueChampionId}", Backend = Backend, Kind = "champion", AssetId = r.BlueChampionId, Label = r.BlueChampionName, Size = "md" },
                            new Div
                            {
                                Class = "lol-col-tight min-w-0 lol-grow",
                                Children =
                                [
                                    new Text(r.BlueName) { Class = "lol-caption font-semibold lol-truncate" },
                                    new Div
                                    {
                                        Class = "lol-row-tight",
                                        Children =
                                        [
                                            new Text(r.BlueKda) { Class = "lol-caption lol-mono" },
                                            new Text($"· 伤 {r.BlueDamageShare * 100:0}%") { Class = "lol-caption lol-mono" }
                                        ]
                                    }
                                ]
                            }
                        ]
                    },
                    // Center delta
                    new Div
                    {
                        Class = "lol-matchup-center",
                        Children =
                        [
                            new Div
                            {
                                Class = "lol-row-tight",
                                Children =
                                [
                                    new Text(roleLbl) { Class = "lol-caption font-semibold" },
                                    new Div { Class = verdictCls, Children = [new Text(r.Verdict)] }
                                ]
                            },
                            new Text(diffGoldText) { Class = diffGoldCls, Style = "font-size:14px;line-height:1.15;" },
                            new Text($"14m 补刀 {csDiffText}") { Class = "lol-caption lol-mono" }
                        ]
                    },
                    // Red side
                    new Div
                    {
                        Class = "lol-matchup-side lol-matchup-red",
                        Children =
                        [
                            new Div
                            {
                                Class = "lol-col-tight min-w-0 lol-grow",
                                Style = "align-items:flex-end;",
                                Children =
                                [
                                    new Text(r.RedName) { Class = "lol-caption font-semibold lol-truncate" },
                                    new Div
                                    {
                                        Class = "lol-row-tight",
                                        Children =
                                        [
                                            new Text($"伤 {r.RedDamageShare * 100:0}% ·") { Class = "lol-caption lol-mono" },
                                            new Text(r.RedKda) { Class = "lol-caption lol-mono" }
                                        ]
                                    }
                                ]
                            },
                            new AssetIcon { Key = $"mb-ri-{i}-{r.RedChampionId}", Backend = Backend, Kind = "champion", AssetId = r.RedChampionId, Label = r.RedChampionName, Size = "md" }
                        ]
                    }
                ]
            });
        }

        return new Div
        {
            Key = "rv-mb",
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
                                new Icon(ArcIcons.Layers) { Size = "14px" },
                                new Text("14 分钟五路对位板") { Class = "lol-h3" }
                            ]
                        },
                        new Text("正值表示蓝方领先 · 负值表示红方领先") { Class = "lol-caption" }
                    ]
                },
                new Div { Class = "lol-matchup-board", Children = new NodeList(rowNodes) }
            ]
        };
    }

    private Node BuildItemTimeline(IReadOnlyList<ItemCompletionEntry> items)
    {
        if (items.Count == 0)
        {
            return new Div
            {
                Key = "rv-items",
                Class = "lol-panel-muted",
                Children =
                [
                    new Text("大件成型时间轴") { Class = "lol-h3" },
                    new Text("暂无已完成的鞋类或传说装备成型记录。") { Class = "lol-caption" }
                ]
            };
        }

        var cards = new List<Node>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            ItemCompletionEntry it = items[i];
            string cardCls = it.IsLateSpike ? "lol-item-tl-card lol-item-tl-late" : "lol-item-tl-card";
            var badges = new List<Node>(2)
            {
                new Div
                {
                    Class = it.IsBoots ? "lol-tag lol-tag-info" : "lol-tag lol-tag-accent",
                    Children = [new Text(it.IsBoots ? "鞋类" : "大件")]
                }
            };

            if (it.DeltaMinutes is { } delta)
            {
                string cmpLabel = it.OpponentMinute.HasValue ? "较对位" : "较中位";
                if (delta <= -0.1)
                {
                    badges.Add(new Div
                    {
                        Class = "lol-tag lol-tag-positive",
                        Children = [new Text($"{cmpLabel}快 {Math.Abs(delta):F1}m") { Class = "lol-mono" }]
                    });
                }
                else if (it.IsLateSpike)
                {
                    badges.Add(new Div
                    {
                        Class = "lol-tag lol-tag-negative",
                        Children = [new Text($"偏慢 +{delta:F1}m") { Class = "lol-mono" }]
                    });
                }
                else if (delta >= 0.1)
                {
                    badges.Add(new Div
                    {
                        Class = "lol-tag lol-tag-warning",
                        Children = [new Text($"{cmpLabel}慢 {delta:F1}m") { Class = "lol-mono" }]
                    });
                }
                else
                {
                    badges.Add(new Div { Class = "lol-tag", Children = [new Text($"{cmpLabel}持平")] });
                }
            }

            cards.Add(new Div
            {
                Key = $"it-tl-{i}-{it.ItemId}",
                Class = cardCls,
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-tight",
                        Children =
                        [
                            new AssetIcon { Key = $"it-ic-{i}-{it.ItemId}", Backend = Backend, Kind = "item", AssetId = it.ItemId, Label = it.ItemName, Size = "md" },
                            new Div
                            {
                                Class = "lol-col-tight min-w-0",
                                Children =
                                [
                                    new Text(string.Create(CultureInfo.InvariantCulture, $"{it.Minute:F1}m")) { Class = "lol-h3 lol-mono" },
                                    new Text(it.ItemName) { Class = "lol-caption lol-truncate" }
                                ]
                            }
                        ]
                    },
                    new Div { Class = "lol-row-wrap", Children = new NodeList(badges) }
                ]
            });
        }

        return new Div
        {
            Key = "rv-items",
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
                                new Icon(ArcIcons.ShoppingBag) { Size = "14px" },
                                new Text("大件成型时间轴") { Class = "lol-h3" }
                            ]
                        },
                        new Text("首件大件对比同路对位（缺帧时对比全场中位）") { Class = "lol-caption" }
                    ]
                },
                new Div { Class = "lol-item-tl-strip", Children = new NodeList(cards) }
            ]
        };
    }

    private static Node BuildSkillOrder(SkillOrderAnalysis? skill)
    {
        if (skill is null || skill.LevelOrder.Count == 0)
        {
            return new Div
            {
                Key = "rv-skill",
                Class = "lol-panel-muted",
                Children =
                [
                    new Text("技能加点与大招检查") { Class = "lol-h3" },
                    new Text("时间线缺少 SKILL_LEVEL_UP 升级事件，暂无法还原加点序列。") { Class = "lol-caption" }
                ]
            };
        }

        string maxText = skill.MaxPriority.Count >= 2 ? $"主{skill.MaxPriority[0]}副{skill.MaxPriority[1]}" : "加点";
        var badges = new List<Node>(3)
        {
            new Div { Class = "lol-pill lol-pill-accent", Children = [new Text(maxText)] }
        };

        if (skill.IsSingleRankUltChamp)
        {
            badges.Add(new Div { Class = "lol-tag lol-tag-info", Children = [new Text("变身/特殊英雄跳过检查")] });
        }
        else if (skill.HasLateUlt || skill.MissedUltLevels.Count > 0)
        {
            string lvList = string.Join("/", skill.MissedUltLevels);
            badges.Add(new Div
            {
                Class = "lol-tag lol-tag-warning",
                Children =
                [
                    new Icon(ArcIcons.TriangleAlert) { Size = "11px" },
                    new Text($"6/11/16 级漏点或晚点大招（{lvList}级）")
                ]
            });
        }
        else
        {
            badges.Add(new Div { Class = "lol-tag lol-tag-positive", Children = [new Text("大招按时升级")] });
        }

        var seqNodes = new List<Node>(skill.LevelOrder.Count);
        for (int i = 0; i < skill.LevelOrder.Count; i++)
        {
            string key = skill.LevelOrder[i];
            int lv = i + 1;
            string slotCls = key switch
            {
                "Q" => "lol-skill-box lol-skill-q",
                "W" => "lol-skill-box lol-skill-w",
                "E" => "lol-skill-box lol-skill-e",
                "R" => "lol-skill-box lol-skill-r",
                _ => "lol-skill-box"
            };
            bool isMissedUlt = skill.MissedUltLevels.Contains(lv);
            seqNodes.Add(new Div
            {
                Key = $"sk-{lv}",
                Class = "lol-skill-cell",
                Children =
                [
                    new Text(lv.ToString(CultureInfo.InvariantCulture)) { Class = isMissedUlt ? "lol-amber lol-mono" : "lol-caption lol-mono", Style = "font-size:10px;" },
                    new Div
                    {
                        Class = isMissedUlt ? $"{slotCls} lol-skill-missed" : slotCls,
                        Children = [new Text(key)]
                    }
                ]
            });
        }

        return new Div
        {
            Key = "rv-skill",
            Class = "lol-panel-muted gap-2",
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
                                new Icon(ArcIcons.Sparkles) { Size = "14px" },
                                new Text("技能加点与大招检查") { Class = "lol-h3" }
                            ]
                        },
                        new Div { Class = "lol-row-wrap", Children = new NodeList(badges) }
                    ]
                },
                new Text(skill.SummaryLabel) { Class = "lol-caption" },
                new Div { Class = "lol-skill-seq", Children = new NodeList(seqNodes) }
            ]
        };
    }

    private static Node BuildVisionBuckets(IReadOnlyList<VisionBucket> buckets)
    {
        if (buckets.Count == 0)
        {
            return new Div
            {
                Key = "rv-vis",
                Class = "lol-panel-muted",
                Children =
                [
                    new Text("10 分钟视野分桶") { Class = "lol-h3" },
                    new Text("暂无视野事件分桶数据。") { Class = "lol-caption" }
                ]
            };
        }

        int maxVal = Math.Max(1, buckets.Max(b => Math.Max(b.WardsPlaced, Math.Max(b.WardsKilled, b.ControlWardsBought))));
        var rows = new List<Node>(buckets.Count);
        for (int i = 0; i < buckets.Count; i++)
        {
            VisionBucket b = buckets[i];
            double pPct = Math.Clamp(b.WardsPlaced / (double)maxVal * 100.0, b.WardsPlaced > 0 ? 6 : 0, 100);
            double kPct = Math.Clamp(b.WardsKilled / (double)maxVal * 100.0, b.WardsKilled > 0 ? 6 : 0, 100);
            double cPct = Math.Clamp(b.ControlWardsBought / (double)maxVal * 100.0, b.ControlWardsBought > 0 ? 6 : 0, 100);

            rows.Add(new Div
            {
                Key = $"vb-{i}-{b.StartMinute}",
                Class = "lol-vision-row",
                Children =
                [
                    new Text($"{b.StartMinute}-{b.EndMinute}m") { Class = "lol-caption lol-mono w-14 shrink-0" },
                    new Div
                    {
                        Class = "lol-vision-bars lol-grow",
                        Children =
                        [
                            new Div
                            {
                                Class = "lol-vision-bar-item",
                                Children =
                                [
                                    new Div { Class = "lol-vision-track", Children = [new Div { Class = "lol-vision-fill-place", Style = string.Create(CultureInfo.InvariantCulture, $"width:{pPct:F1}%;") }] },
                                    new Text($"插 {b.WardsPlaced}") { Class = "lol-caption lol-mono w-10 text-right" }
                                ]
                            },
                            new Div
                            {
                                Class = "lol-vision-bar-item",
                                Children =
                                [
                                    new Div { Class = "lol-vision-track", Children = [new Div { Class = "lol-vision-fill-kill", Style = string.Create(CultureInfo.InvariantCulture, $"width:{kPct:F1}%;") }] },
                                    new Text($"排 {b.WardsKilled}") { Class = "lol-caption lol-mono w-10 text-right" }
                                ]
                            },
                            new Div
                            {
                                Class = "lol-vision-bar-item",
                                Children =
                                [
                                    new Div { Class = "lol-vision-track", Children = [new Div { Class = "lol-vision-fill-ctrl", Style = string.Create(CultureInfo.InvariantCulture, $"width:{cPct:F1}%;") }] },
                                    new Text($"真 {b.ControlWardsBought}") { Class = "lol-caption lol-mono w-10 text-right" }
                                ]
                            }
                        ]
                    }
                ]
            });
        }

        return new Div
        {
            Key = "rv-vis",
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
                                new Icon(ArcIcons.Eye) { Size = "14px" },
                                new Text("10 分钟视野分桶") { Class = "lol-h3" }
                            ]
                        },
                        new Text("插眼 / 排眼 / 真眼") { Class = "lol-caption" }
                    ]
                },
                new Div { Class = "lol-col gap-1.5", Children = new NodeList(rows) }
            ]
        };
    }

    private static Node BuildTurnSwings(IReadOnlyList<TurnSwingWindow> swings)
    {
        var body = new List<Node>();
        if (swings.Count == 0)
        {
            body.Add(new Text("本局未出现单段 2 分钟内 ≥1500 经济波动的关键翻盘窗口。") { Class = "lol-caption" });
        }
        else
        {
            for (int i = 0; i < swings.Count; i++)
            {
                TurnSwingWindow w = swings[i];
                bool blueGain = w.GoldSwing >= 0;
                var objNodes = w.Objectives.Select((obj, oi) => (Node)new Div
                {
                    Key = $"ts-obj-{i}-{oi}",
                    Class = "lol-tag",
                    Children = [new Text(obj)]
                }).ToList();

                body.Add(new Div
                {
                    Key = $"ts-{i}-{w.StartMinute}",
                    Class = blueGain ? "lol-turn-card lol-turn-blue" : "lol-turn-card lol-turn-red",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-row-between flex-wrap",
                            Children =
                            [
                                new Text($"{w.StartMinute:D2}:00 – {w.EndMinute:D2}:00") { Class = "lol-h3 lol-mono" },
                                new Div
                                {
                                    Class = blueGain ? "lol-pill lol-pill-blue" : "lol-pill lol-pill-red",
                                    Children = [new Text($"{(blueGain ? "蓝方" : "红方")} {FormatUtils.SignedGold(Math.Abs(w.GoldSwing))}") { Class = "lol-mono" }]
                                }
                            ]
                        },
                        new Text($"击杀比 蓝 {w.BlueKills} : {w.RedKills} 红") { Class = "lol-caption lol-mono" },
                        objNodes.Count > 0 ? new Div { Class = "lol-row-wrap", Children = new NodeList(objNodes) } : new Div()
                    ]
                });
            }
        }

        return new Div
        {
            Key = "rv-turns",
            Class = "lol-panel-muted gap-2",
            Children =
            [
                new Div
                {
                    Class = "lol-row-between",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-row-tight",
                            Children =
                            [
                                new Icon(ArcIcons.Zap) { Size = "14px" },
                                new Text("关键翻盘窗口（≥1500g / 2m）") { Class = "lol-h3" }
                            ]
                        },
                        new Text($"共 {swings.Count} 个窗口") { Class = "lol-caption lol-mono" }
                    ]
                },
                new Div { Class = "lol-col gap-1.5", Children = new NodeList(body) }
            ]
        };
    }

    private static Node BuildRoleBenchmarks(IReadOnlyList<RoleBenchmarkComparison> benchmarks)
    {
        if (benchmarks.Count == 0)
        {
            return new Div
            {
                Key = "rv-bench",
                Class = "lol-panel-muted",
                Children =
                [
                    new Text("分路基准对比") { Class = "lol-h3" },
                    new Text("无标准分路参考区间。") { Class = "lol-caption" }
                ]
            };
        }

        string roleTitle = FormatUtils.PositionLabel(benchmarks[0].Role);
        var rows = new List<Node>(benchmarks.Count);
        for (int i = 0; i < benchmarks.Count; i++)
        {
            RoleBenchmarkComparison b = benchmarks[i];
            bool lowerIsBetter = string.Equals(b.MetricKey, "deaths", StringComparison.Ordinal);
            double span = Math.Max(0.5, b.BenchmarkHigh - b.BenchmarkLow);
            double axisMin = Math.Max(0.0, b.BenchmarkLow - span * 0.7);
            double axisMax = b.BenchmarkHigh + span * 0.7;
            double totalRange = Math.Max(0.01, axisMax - axisMin);

            double bandLeft = Math.Clamp((b.BenchmarkLow - axisMin) / totalRange * 100.0, 0, 100);
            double bandWidth = Math.Clamp((b.BenchmarkHigh - b.BenchmarkLow) / totalRange * 100.0, 6, 100 - bandLeft);
            double markerLeft = Math.Clamp((b.ActualValue - axisMin) / totalRange * 100.0, 2, 98);

            (string statusText, string statusCls, string dotColor) = b.Status switch
            {
                "above" => lowerIsBetter
                    ? ("偏高", "lol-tag lol-tag-negative", "var(--lol-red)")
                    : ("优于区间", "lol-tag lol-tag-positive", "var(--lol-win)"),
                "below" => lowerIsBetter
                    ? ("更稳健", "lol-tag lol-tag-positive", "var(--lol-win)")
                    : ("低于区间", "lol-tag lol-tag-warning", "var(--lol-amber)"),
                _ => ("区间内", "lol-tag lol-tag-info", "var(--lol-accent)")
            };

            string actualText = b.Unit == "%" || b.Unit == "次"
                ? string.Create(CultureInfo.InvariantCulture, $"{b.ActualValue:0.#}{b.Unit}")
                : string.Create(CultureInfo.InvariantCulture, $"{b.ActualValue:F2} {b.Unit}");
            string rangeText = string.Create(CultureInfo.InvariantCulture, $"{b.BenchmarkLow:0.#}–{b.BenchmarkHigh:0.#}");

            rows.Add(new Div
            {
                Key = $"rb-{i}-{b.MetricKey}",
                Class = "lol-col-tight",
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-between",
                        Children =
                        [
                            new Div
                            {
                                Class = "lol-row-tight",
                                Children =
                                [
                                    new Text(b.Label) { Class = "lol-caption font-semibold" },
                                    new Div { Class = statusCls, Children = [new Text(statusText)] }
                                ]
                            },
                            new Text($"{actualText}（基准 {rangeText}）") { Class = "lol-caption lol-mono" }
                        ]
                    },
                    new Div
                    {
                        Class = "lol-bench-track",
                        Children =
                        [
                            new Div
                            {
                                Class = "lol-bench-band",
                                Style = string.Create(CultureInfo.InvariantCulture, $"left:{bandLeft:F1}%;width:{bandWidth:F1}%;")
                            },
                            new Div
                            {
                                Class = "lol-bench-marker",
                                Style = string.Create(CultureInfo.InvariantCulture, $"left:{markerLeft:F1}%;background:{dotColor};")
                            }
                        ]
                    }
                ]
            });
        }

        return new Div
        {
            Key = "rv-bench",
            Class = "lol-panel-muted gap-2",
            Children =
            [
                new Div
                {
                    Class = "lol-row-between",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-row-tight",
                            Children =
                            [
                                new Icon(ArcIcons.Gauge) { Size = "14px" },
                                new Text($"分路基准对比 · {roleTitle}") { Class = "lol-h3" }
                            ]
                        },
                        new Text("浅色带 = 常见区间") { Class = "lol-caption" }
                    ]
                },
                new Div { Class = "lol-col gap-2", Children = new NodeList(rows) }
            ]
        };
    }

    protected override Node Build()
    {
        if (_loading.Value)
        {
            return new Div
            {
                Class = "lol-panel-muted",
                Children = [new Text("正在计算 14m 对位、出装节点、技能加点、视野分桶与翻盘窗口…") { Class = "lol-caption" }]
            };
        }

        if (!string.IsNullOrEmpty(_error.Value))
        {
            return new Div
            {
                Class = "lol-banner-amber",
                Children = [new Text($"复盘指标生成失败：{_error.Value}") { Class = "lol-caption lol-amber" }]
            };
        }

        MatchReviewReport? report = _report.Value;
        if (report is null)
        {
            return new Div
            {
                Class = "lol-panel-muted",
                Children = [new Text("暂无可用复盘指标数据。") { Class = "lol-caption" }]
            };
        }

        return new Div
        {
            Class = "lol-review-root",
            Children =
            [
                BuildMatchupBoard(report.LaneMatchups),
                BuildItemTimeline(report.ItemTimeline),
                BuildSkillOrder(report.SkillOrder),
                new Div
                {
                    Class = "lol-kpi-grid-2",
                    Children =
                    [
                        BuildVisionBuckets(report.VisionBuckets),
                        BuildRoleBenchmarks(report.RoleBenchmarks)
                    ]
                },
                BuildTurnSwings(report.TurnSwings)
            ]
        };
    }
}

using System.Globalization;
using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Aggregated multi-game jungle tendencies card consuming <see cref="ILolBackend.GetJungleAggregateAsync"/>:
/// side-split Lv3/Lv4 gank rates, Top/Mid/Bot lane weights bar, start &amp; invade camp pills,
/// and objective control rates with average first-take minutes.
/// </summary>
public sealed partial class JungleAggregateCard : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public string Puuid { get; set; } = "";
    public int ChampionId { get; set; }
    public bool IsDark { get; set; }

    protected override bool PropsEqual(Component other) => other is JungleAggregateCard o
        && ReferenceEquals(Backend, o.Backend)
        && string.Equals(Puuid, o.Puuid, StringComparison.OrdinalIgnoreCase)
        && ChampionId == o.ChampionId
        && IsDark == o.IsDark;

    protected override void AdoptProps(Component other)
    {
        var o = (JungleAggregateCard)other;
        Backend = o.Backend;
        Puuid = o.Puuid;
        ChampionId = o.ChampionId;
        IsDark = o.IsDark;
        TriggerLoad();
    }

    private readonly State<bool> _loading = new(false);
    private readonly State<JungleAggregateReport?> _report = new((JungleAggregateReport?)null);
    private string _loadedKey = "";
    private bool _mounted;

    private string CurrentKey() => $"{Puuid}|{ChampionId}";

    protected override void OnMount()
    {
        _mounted = true;
        TriggerLoad();
    }

    protected override void OnUnmount() => _mounted = false;

    private void TriggerLoad()
    {
        string key = CurrentKey();
        if (string.IsNullOrWhiteSpace(Puuid))
        {
            _loadedKey = "";
            _report.Value = null;
            return;
        }
        if (_loadedKey == key) return;
        _loadedKey = key;
        _loading.Value = true;
        _report.Value = null;

        string puuid = Puuid;
        int cid = ChampionId;
        ILolBackend backend = Backend;

        _ = Task.Run(async () =>
        {
            JungleAggregateReport? rep = null;
            try
            {
                rep = await backend.GetJungleAggregateAsync(puuid, cid).ConfigureAwait(false);
            }
            catch { }

            UiDispatcher.Post(() =>
            {
                if (!_mounted || _loadedKey != key) return;
                _report.Value = rep;
                _loading.Value = false;
            });
        });
    }

    private static string CampLabel(string key) => key switch
    {
        "blue" => "蓝Buff",
        "red" => "红Buff",
        "wolves" => "三狼",
        "raptors" => "F6",
        "gromp" => "蛤蟆",
        "krugs" => "石甲虫",
        _ => key
    };

    private static Node RenderRateRow(string key, string label, double rate, string colorVar)
    {
        double pct = Math.Clamp(rate * 100.0, 0, 100);
        return new Div
        {
            Key = key,
            Class = "lol-row-tight",
            Children =
            [
                new Text(label) { Class = "lol-caption w-12 shrink-0" },
                new Div
                {
                    Class = "lol-jungle-zone-track",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-jungle-zone-fill",
                            Style = string.Create(CultureInfo.InvariantCulture, $"width:{pct:F1}%;background:{colorVar};")
                        }
                    ]
                },
                new Text($"{pct:0}%") { Class = "lol-caption lol-mono w-9 text-right" }
            ]
        };
    }

    private static Node RenderCampPills(string prefix, IReadOnlyDictionary<string, int> counts, bool invade)
    {
        var nonZero = counts.Where(kv => kv.Value > 0).OrderByDescending(kv => kv.Value).ToList();
        if (nonZero.Count == 0)
            return new Text(invade ? "无反野开局记录" : "无常规开野记录") { Class = "lol-caption" };

        var nodes = nonZero.Select(kv => (Node)new Div
        {
            Key = $"{prefix}-{kv.Key}",
            Class = invade ? "lol-tag lol-tag-warning" : "lol-tag",
            Children = [new Text($"{CampLabel(kv.Key)} {kv.Value}次") { Class = "lol-mono" }]
        }).ToList();

        return new Div { Class = "lol-row-wrap", Children = new NodeList(nodes) };
    }

    private static Node RenderObjTile(string key, string title, double rate, double? avgMin, string? extra = null)
    {
        string minStr = avgMin.HasValue ? string.Create(CultureInfo.InvariantCulture, $"均 {avgMin.Value:F1}m") : "暂无时间";
        var children = new List<Node>(4)
        {
            new Text(title) { Class = "lol-kpi-label" },
            new Text($"{Math.Clamp(rate * 100.0, 0, 100):0}%") { Class = "lol-h2 lol-mono" },
            new Text(minStr) { Class = "lol-kpi-sub lol-mono" }
        };
        if (!string.IsNullOrEmpty(extra))
            children.Add(new Text(extra) { Class = "lol-caption lol-mono" });

        return new Div
        {
            Key = key,
            Class = "lol-kpi py-2 px-2.5",
            Children = new NodeList(children)
        };
    }

    protected override Node Build()
    {
        if (string.IsNullOrWhiteSpace(Puuid)) return new Div();
        if (_loading.Value)
        {
            return new Div
            {
                Class = "lol-jg-agg-card",
                Children = [new Text("正在汇总多局打野倾向与控图数据…") { Class = "lol-caption" }]
            };
        }

        JungleAggregateReport? rep = _report.Value;
        if (rep is null || rep.SampleGames <= 0)
            return new Div();

        double topPct = Math.Clamp(rep.TopGankWeight * 100.0, 0, 100);
        double midPct = Math.Clamp(rep.MidGankWeight * 100.0, 0, 100);
        double botPct = Math.Clamp(rep.BotGankWeight * 100.0, 0, 100);

        return new Div
        {
            Class = "lol-jg-agg-card",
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
                                new Icon(ArcIcons.Activity) { Size = "14px" },
                                new Text("多局打野聚合画像") { Class = "lol-h3" }
                            ]
                        },
                        new Div
                        {
                            Class = "lol-tag lol-tag-accent",
                            Children = [new Text($"样本 {rep.SampleGames} 场 · 蓝 {rep.BlueSideGames} / 红 {rep.RedSideGames}") { Class = "lol-mono" }]
                        }
                    ]
                },
                // Side-split Lv3/Lv4 gank rates
                new Div
                {
                    Class = "lol-kpi-grid-2",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-col-tight",
                            Children =
                            [
                                new Text($"蓝方抓人率（{rep.BlueSideGames} 场）") { Class = "lol-blue text-xs font-bold" },
                                RenderRateRow("b-l3", "3 级抓", rep.BlueLv3GankRate, "var(--lol-blue)"),
                                RenderRateRow("b-l4", "4 级抓", rep.BlueLv4GankRate, "var(--lol-accent)")
                            ]
                        },
                        new Div
                        {
                            Class = "lol-col-tight",
                            Children =
                            [
                                new Text($"红方抓人率（{rep.RedSideGames} 场）") { Class = "lol-red text-xs font-bold" },
                                RenderRateRow("r-l3", "3 级抓", rep.RedLv3GankRate, "var(--lol-red)"),
                                RenderRateRow("r-l4", "4 级抓", rep.RedLv4GankRate, "var(--lol-amber)")
                            ]
                        }
                    ]
                },
                // Top / Mid / Bot segmented preference bar
                new Div
                {
                    Class = "lol-col-tight",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-row-between",
                            Children =
                            [
                                new Text("上 / 中 / 下 抓人偏好权重") { Class = "lol-caption font-semibold" },
                                new Text($"上 {topPct:0}% · 中 {midPct:0}% · 下 {botPct:0}%") { Class = "lol-caption lol-mono" }
                            ]
                        },
                        new Div
                        {
                            Class = "lol-jg-seg-bar",
                            Children =
                            [
                                new Div { Style = string.Create(CultureInfo.InvariantCulture, $"width:{topPct:F1}%;height:100%;background:var(--lol-red);") },
                                new Div { Style = string.Create(CultureInfo.InvariantCulture, $"width:{midPct:F1}%;height:100%;background:var(--lol-amber);") },
                                new Div { Style = string.Create(CultureInfo.InvariantCulture, $"width:{botPct:F1}%;height:100%;background:var(--lol-blue);") }
                            ]
                        }
                    ]
                },
                // Start & Invade camp pills
                new Div
                {
                    Class = "lol-kpi-grid-2",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-col-tight",
                            Children =
                            [
                                new Text("常规开野营地") { Class = "lol-caption font-semibold" },
                                RenderCampPills("sc", rep.StartCampCounts, invade: false)
                            ]
                        },
                        new Div
                        {
                            Class = "lol-col-tight",
                            Children =
                            [
                                new Text("入侵反野营地") { Class = "lol-caption font-semibold" },
                                RenderCampPills("ic", rep.InvadeCampCounts, invade: true)
                            ]
                        }
                    ]
                },
                // Objective control tiles
                new Div
                {
                    Class = "lol-col-tight",
                    Children =
                    [
                        new Text("史诗野怪控图与平均首控时间") { Class = "lol-caption font-semibold" },
                        new Div
                        {
                            Class = "lol-kpi-grid-4",
                            Children =
                            [
                                RenderObjTile("obj-d", "首龙率", rep.FirstDragonRate, rep.AvgFirstDragonMin, $"单挑 {rep.SoloDragonRate * 100:0}%"),
                                RenderObjTile("obj-g", "巢虫控图", rep.FirstGrubsRate, rep.AvgFirstGrubsMin),
                                RenderObjTile("obj-h", "先锋控图", rep.FirstHeraldRate, rep.AvgFirstHeraldMin),
                                RenderObjTile("obj-b", "大龙控图", rep.FirstBaronRate, rep.AvgFirstBaronMin)
                            ]
                        }
                    ]
                }
            ]
        };
    }
}

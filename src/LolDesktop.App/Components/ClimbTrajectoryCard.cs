using System.Globalization;
using AwA.Arc;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Services;
using HeatmapCell = LolDesktop.Core.Domain.HeatmapCell;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Isolated GPU DrawingSurface leaf plotting RankScore &amp; EstimatedMmr polylines with W/L dots
/// and optional lobby-average baseline. Zero DOM bloat or parent rebuilds on hover/resize.
/// </summary>
public sealed partial class ClimbChartLeaf : Component
{
    public IReadOnlyList<ClimbTrendPoint> Points { get; set; } = [];
    public double? LobbyBaselineMmr { get; set; }
    public bool IsDark { get; set; }

    protected override bool PropsEqual(Component other) => other is ClimbChartLeaf o
        && ReferenceEquals(Points, o.Points)
        && Nullable.Equals(LobbyBaselineMmr, o.LobbyBaselineMmr)
        && IsDark == o.IsDark;

    protected override void AdoptProps(Component other)
    {
        var o = (ClimbChartLeaf)other;
        Points = o.Points;
        LobbyBaselineMmr = o.LobbyBaselineMmr;
        IsDark = o.IsDark;
    }

    private void OnDraw(DrawingSurfacePaintContext ctx)
    {
        Rect box = ctx.ContentBox;
        if (box.Width < 16 || box.Height < 16) return;
        DrawingContext dc = ctx.DrawingContext;

        Color bg = IsDark ? Color.FromRgba(26, 30, 38, 255) : Color.FromRgba(246, 248, 250, 255);
        Color grid = IsDark ? Color.FromRgba(148, 163, 184, 42) : Color.FromRgba(100, 116, 139, 44);
        dc.FillRect(box, bg);

        float padX = 10f;
        float padY = 10f;
        float innerW = Math.Max(4f, box.Width - padX * 2f);
        float innerH = Math.Max(4f, box.Height - padY * 2f);

        for (int g = 1; g <= 3; g++)
        {
            float gy = box.Top + padY + innerH * (g / 4f);
            dc.DrawLine(new Point(box.Left + padX, gy), new Point(box.Right - padX, gy), grid, new Stroke(1f));
        }

        if (Points.Count == 0) return;

        double minVal = double.MaxValue;
        double maxVal = double.MinValue;
        foreach (ClimbTrendPoint pt in Points)
        {
            if (pt.RankScore < minVal) minVal = pt.RankScore;
            if (pt.RankScore > maxVal) maxVal = pt.RankScore;
            if (pt.EstimatedMmr.HasValue)
            {
                if (pt.EstimatedMmr.Value < minVal) minVal = pt.EstimatedMmr.Value;
                if (pt.EstimatedMmr.Value > maxVal) maxVal = pt.EstimatedMmr.Value;
            }
        }
        if (LobbyBaselineMmr.HasValue)
        {
            if (LobbyBaselineMmr.Value < minVal) minVal = LobbyBaselineMmr.Value;
            if (LobbyBaselineMmr.Value > maxVal) maxVal = LobbyBaselineMmr.Value;
        }
        if (!double.IsFinite(minVal) || !double.IsFinite(maxVal)) return;

        double span = Math.Max(60.0, maxVal - minVal);
        double lo = minVal - span * 0.12;
        double hi = maxVal + span * 0.12;
        double range = Math.Max(1.0, hi - lo);

        float MapX(int i) => Points.Count == 1
            ? box.Left + padX + innerW * 0.5f
            : box.Left + padX + (float)(i / (double)(Points.Count - 1)) * innerW;

        float MapY(double v) =>
            box.Top + padY + (float)(1.0 - Math.Clamp((v - lo) / range, 0.0, 1.0)) * innerH;

        // Optional lobby baseline reference line (dashed segments)
        if (LobbyBaselineMmr.HasValue)
        {
            float by = MapY(LobbyBaselineMmr.Value);
            Color baseColor = IsDark ? Color.FromRgba(251, 191, 36, 170) : Color.FromRgba(217, 119, 6, 165);
            for (float x = box.Left + padX; x < box.Right - padX; x += 10f)
            {
                float x2 = Math.Min(x + 5f, box.Right - padX);
                dc.DrawLine(new Point(x, by), new Point(x2, by), baseColor, new Stroke(1.3f));
            }
        }

        // EstimatedMmr polyline
        var mmrPts = new List<Point>(Points.Count);
        for (int i = 0; i < Points.Count; i++)
        {
            if (Points[i].EstimatedMmr.HasValue)
                mmrPts.Add(new Point(MapX(i), MapY(Points[i].EstimatedMmr!.Value)));
        }
        if (mmrPts.Count >= 2)
        {
            Color mmrStroke = IsDark ? Color.FromRgba(45, 212, 191, 210) : Color.FromRgba(13, 148, 136, 200);
            dc.DrawPolyline(mmrPts.ToArray(), new Paint(mmrStroke), new Stroke(1.6f));
        }

        // RankScore polyline
        var rankPts = new Point[Points.Count];
        for (int i = 0; i < Points.Count; i++)
            rankPts[i] = new Point(MapX(i), MapY(Points[i].RankScore));

        if (rankPts.Length >= 2)
        {
            Color rankStroke = IsDark ? Color.FromRgba(96, 165, 250, 235) : Color.FromRgba(37, 99, 235, 235);
            dc.DrawPolyline(rankPts, new Paint(rankStroke), new Stroke(2.0f));
        }

        // W/L point markers
        Color winFill = IsDark ? Color.FromRgba(74, 222, 128, 255) : Color.FromRgba(22, 163, 74, 255);
        Color lossFill = IsDark ? Color.FromRgba(248, 113, 113, 255) : Color.FromRgba(220, 38, 38, 255);
        Color ring = IsDark ? Color.FromRgba(20, 24, 32, 235) : Color.FromRgba(255, 255, 255, 240);
        float dotR = Points.Count > 24 ? 2.8f : 3.5f;

        for (int i = 0; i < rankPts.Length; i++)
        {
            Point p = rankPts[i];
            dc.FillCircle(p, dotR + 1.0f, ring);
            dc.FillCircle(p, dotR, Points[i].Win ? winFill : lossFill);
        }
    }

    protected override Node Build()
    {
        int pv = HashCode.Combine(Points.Count, IsDark, LobbyBaselineMmr ?? -1.0,
            Points.Count > 0 ? Points[^1].RankScore : 0.0);
        return new DrawingSurface(OnDraw)
        {
            Class = "lol-climb-surface",
            ClipToBounds = true,
            PaintVersion = pv
        };
    }
}

/// <summary>
/// Dashboard analytics card showing LP/MMR trajectory alongside a 7d × 8-bucket
/// time-of-day win-rate heatmap, best/worst windows, and tilt hint.
/// </summary>
public sealed partial class ClimbTrajectoryCard : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public string? Puuid { get; set; }
    public bool IsDark { get; set; }

    protected override bool PropsEqual(Component other) => other is ClimbTrajectoryCard o
        && ReferenceEquals(Backend, o.Backend)
        && string.Equals(Puuid, o.Puuid, StringComparison.OrdinalIgnoreCase)
        && IsDark == o.IsDark;

    protected override void AdoptProps(Component other)
    {
        var o = (ClimbTrajectoryCard)other;
        bool targetChanged = !ReferenceEquals(Backend, o.Backend)
            || !string.Equals(Puuid, o.Puuid, StringComparison.OrdinalIgnoreCase);

        Backend = o.Backend;
        Puuid = o.Puuid;
        IsDark = o.IsDark;
        if (targetChanged)
            TriggerLoad();
    }

    private readonly State<bool> _loading = new(true);
    private readonly State<ClimbTrajectoryReport?> _report = new((ClimbTrajectoryReport?)null);
    private readonly State<string> _rightTab = new("calendar");
    private string _loadedKey = "";
    private bool _mounted;

    private static readonly string[] DayLabels = ["周一", "周二", "周三", "周四", "周五", "周六", "周日"];
    private static readonly string[] CalDayHeaders = ["一", "二", "三", "四", "五", "六", "日"];
    private static readonly string[] HourLabels = ["00-03", "03-06", "06-09", "09-12", "12-15", "15-18", "18-21", "21-24"];
    private static readonly List<SegmentedOption> RightTabOptions =
    [
        new("calendar", "每日战绩"),
        new("heatmap", "时段热力")
    ];

    private string CurrentKey() => Puuid ?? "__self__";

    protected override void OnMount()
    {
        _mounted = true;
        TriggerLoad();
    }

    protected override void OnUnmount() => _mounted = false;

    private void TriggerLoad()
    {
        string key = CurrentKey();
        if (Backend is null)
        {
            _loading.Value = false;
            return;
        }
        if (_loadedKey == key) return;
        _loadedKey = key;
        _loading.Value = true;

        string? puuid = Puuid;
        ILolBackend backend = Backend;

        _ = Task.Run(async () =>
        {
            ClimbTrajectoryReport? report = null;
            try
            {
                report = await backend.GetClimbTrajectoryAsync(puuid, 50).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                UiDispatcher.Post(() =>
                {
                    if (!_mounted || _loadedKey != key) return;
                    _report.Value = report;
                    _loading.Value = false;
                });
            }
        });
    }

    private static string HeatCellClass(HeatmapCell? cell)
    {
        if (cell is null || cell.Games <= 0) return "lol-heatmap-cell lol-heatmap-empty";
        if (cell.WinRate >= 0.60) return "lol-heatmap-cell lol-heatmap-high";
        if (cell.WinRate >= 0.45) return "lol-heatmap-cell lol-heatmap-mid";
        return "lol-heatmap-cell lol-heatmap-low";
    }

    private Node BuildTrendPanel(ClimbTrajectoryReport report)
    {
        var pts = report.Points;
        ClimbTrendPoint? latest = pts.Count > 0 ? pts[^1] : null;
        double minScore = pts.Count > 0 ? pts.Min(p => p.RankScore) : 0;
        double maxScore = pts.Count > 0 ? pts.Max(p => p.RankScore) : 0;
        if (latest?.EstimatedMmr is { } mmrV)
        {
            minScore = Math.Min(minScore, mmrV);
            maxScore = Math.Max(maxScore, mmrV);
        }

        var metaChips = new List<Node>();
        if (latest is not null)
        {
            metaChips.Add(new Div
            {
                Key = "ct-rank",
                Class = "lol-tag lol-tag-info",
                Children = [new Text($"当前分 {latest.RankScore:0}") { Class = "lol-mono" }]
            });
            if (latest.EstimatedMmr.HasValue)
            {
                metaChips.Add(new Div
                {
                    Key = "ct-mmr",
                    Class = "lol-tag lol-tag-accent",
                    Children = [new Text($"估算 MMR {latest.EstimatedMmr.Value}") { Class = "lol-mono" }]
                });
            }
        }
        if (report.LobbyBaselineMmr.HasValue)
        {
            metaChips.Add(new Div
            {
                Key = "ct-base",
                Class = "lol-tag lol-tag-warning",
                Children = [new Text($"首局同局均分基线 {report.LobbyBaselineMmr.Value:0}") { Class = "lol-mono" }]
            });
        }

        var bodyChildren = new List<Node>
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
                            new Icon(ArcIcons.TrendingUp) { Size = "14px", Class = "lol-accent shrink-0" },
                            new Text("LP / 隐藏分走势") { Class = "lol-h3" }
                        ]
                    },
                    new Div { Class = "lol-row-wrap", Children = new NodeList(metaChips) }
                ]
            }
        };

        if (pts.Count == 0)
        {
            bodyChildren.Add(new Div
            {
                Class = "lol-climb-empty",
                Children = [new Text("暂无足够已完成对局生成走势曲线。") { Class = "lol-caption" }]
            });
        }
        else
        {
            bodyChildren.Add(new Div
            {
                Class = "lol-climb-chart-wrap",
                Children =
                [
                    new ClimbChartLeaf
                    {
                        Points = pts,
                        LobbyBaselineMmr = report.LobbyBaselineMmr,
                        IsDark = IsDark
                    },
                    new Div
                    {
                        Class = "lol-row-between",
                        Children =
                        [
                            new Text(pts[0].Label) { Class = "lol-caption lol-mono" },
                            new Text($"区间 {minScore:0} – {maxScore:0} · {pts.Count} 局") { Class = "lol-caption lol-mono" },
                            new Text(pts[^1].Label) { Class = "lol-caption lol-mono" }
                        ]
                    }
                ]
            });
            bodyChildren.Add(new Div
            {
                Class = "lol-row-wrap",
                Children =
                [
                    new Div { Class = "lol-climb-legend-item", Children = [new Div { Class = "lol-climb-swatch lol-climb-swatch-rank" }, new Text("排位分趋势") { Class = "lol-caption" }] },
                    new Div { Class = "lol-climb-legend-item", Children = [new Div { Class = "lol-climb-swatch lol-climb-swatch-mmr" }, new Text("估算 MMR") { Class = "lol-caption" }] },
                    report.LobbyBaselineMmr.HasValue
                        ? new Div { Class = "lol-climb-legend-item", Children = [new Div { Class = "lol-climb-swatch lol-climb-swatch-base" }, new Text("同局均分基线") { Class = "lol-caption" }] }
                        : new Div(),
                    new Div { Class = "lol-climb-legend-item", Children = [new Div { Class = "lol-climb-dot lol-climb-dot-win" }, new Text("胜") { Class = "lol-caption" }] },
                    new Div { Class = "lol-climb-legend-item", Children = [new Div { Class = "lol-climb-dot lol-climb-dot-loss" }, new Text("负") { Class = "lol-caption" }] }
                ]
            });
        }

        return new Div
        {
            Class = "lol-climb-pane",
            Children = new NodeList(bodyChildren)
        };
    }

    private Node BuildRightHeader(string rightTab)
    {
        Node legend = rightTab == "calendar"
            ? new Div
            {
                Class = "lol-row-tight",
                Children =
                [
                    new Div { Class = "lol-heatmap-legend-dot lol-heatmap-high" },
                    new Text("胜多") { Class = "lol-caption" },
                    new Div { Class = "lol-heatmap-legend-dot lol-heatmap-mid" },
                    new Text("持平") { Class = "lol-caption" },
                    new Div { Class = "lol-heatmap-legend-dot lol-heatmap-low" },
                    new Text("负多") { Class = "lol-caption" }
                ]
            }
            : new Div
            {
                Class = "lol-row-tight",
                Children =
                [
                    new Div { Class = "lol-heatmap-legend-dot lol-heatmap-high" },
                    new Text("≥60%") { Class = "lol-caption lol-mono" },
                    new Div { Class = "lol-heatmap-legend-dot lol-heatmap-mid" },
                    new Text("45–59%") { Class = "lol-caption lol-mono" },
                    new Div { Class = "lol-heatmap-legend-dot lol-heatmap-low" },
                    new Text("<45%") { Class = "lol-caption lol-mono" }
                ]
            };

        return new Div
        {
            Class = "lol-row-between flex-wrap gap-2",
            Children =
            [
                new Div
                {
                    Class = "lol-row-tight",
                    Children =
                    [
                        new Icon(rightTab == "calendar" ? ArcIcons.Calendar : ArcIcons.Clock3) { Size = "14px", Class = "lol-accent shrink-0" },
                        new Text(rightTab == "calendar" ? "每日胜负日历（胜/负）" : "24h × 7d 时段胜率热力图") { Class = "lol-h3" }
                    ]
                },
                new Div
                {
                    Class = "lol-row-wrap gap-2",
                    Children =
                    [
                        legend,
                        new SegmentedControl
                        {
                            Size = ControlSize.Small,
                            Options = RightTabOptions,
                            Value = rightTab,
                            ValueChanged = v => _rightTab.Value = v
                        }
                    ]
                }
            ]
        };
    }

    private Node BuildDailyCalendarPanel(ClimbTrajectoryReport report)
    {
        var byDate = new Dictionary<DateOnly, (int W, int L)>();
        foreach (ClimbTrendPoint pt in report.Points)
        {
            if (pt.TimestampMs <= 0) continue;
            DateOnly day = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(pt.TimestampMs).ToLocalTime().Date);
            byDate.TryGetValue(day, out var cur);
            byDate[day] = pt.Win ? (cur.W + 1, cur.L) : (cur.W, cur.L + 1);
        }

        if (byDate.Count == 0)
        {
            return new Div
            {
                Class = "lol-climb-pane",
                Children =
                [
                    BuildRightHeader("calendar"),
                    new Div
                    {
                        Class = "lol-climb-empty",
                        Children = [new Text("暂无带时间戳的对局记录可绘制日历。") { Class = "lol-caption" }]
                    }
                ]
            };
        }

        DateOnly minDay = byDate.Keys.Min();
        DateOnly maxDay = byDate.Keys.Max();
        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        DateOnly endAnchor = maxDay > today ? maxDay : today;
        // Align to Monday..Sunday weeks; show at least 5 weeks (~1+ month) and cap at 10 weeks (~2.5 months)
        int endDow = ((int)endAnchor.DayOfWeek + 6) % 7;
        DateOnly endSunday = endAnchor.AddDays(6 - endDow);
        int minDow = ((int)minDay.DayOfWeek + 6) % 7;
        DateOnly startMonday = minDay.AddDays(-minDow);
        DateOnly minAllowedStart = endSunday.AddDays(-(10 * 7 - 1));
        DateOnly defaultStart = endSunday.AddDays(-(5 * 7 - 1));
        if (startMonday > defaultStart) startMonday = defaultStart;
        if (startMonday < minAllowedStart) startMonday = minAllowedStart;

        int totalDays = endSunday.DayNumber - startMonday.DayNumber + 1;
        int weeks = Math.Max(1, totalDays / 7);

        var headerRow = new List<Node>(7);
        for (int c = 0; c < 7; c++)
        {
            headerRow.Add(new Div
            {
                Key = $"cal-h-{c}",
                Class = "lol-cal-head-cell",
                Children = [new Text(CalDayHeaders[c])]
            });
        }

        var rows = new List<Node>(weeks + 1)
        {
            new Div { Key = "cal-head", Class = "lol-cal-row", Children = new NodeList(headerRow) }
        };

        int activeDays = 0;
        int totalW = 0;
        int totalL = 0;
        int sweepWins = 0;
        DateOnly? bestDay = null;
        int bestW = -1;
        int bestL = int.MaxValue;

        for (int w = 0; w < weeks; w++)
        {
            var weekCells = new List<Node>(7);
            for (int d = 0; d < 7; d++)
            {
                DateOnly day = startMonday.AddDays(w * 7 + d);
                bool hasGames = byDate.TryGetValue(day, out var rec) && (rec.W + rec.L) > 0;
                bool isFirstLabel = day.Day == 1 || (w == 0 && d == 0);
                string dateLabel = isFirstLabel ? $"{day.Month}/{day.Day}" : day.Day.ToString(CultureInfo.InvariantCulture);

                string cellCls;
                string valueText;
                if (!hasGames)
                {
                    cellCls = day > endAnchor ? "lol-cal-cell lol-cal-future" : "lol-cal-cell lol-cal-empty";
                    valueText = "·";
                }
                else
                {
                    activeDays++;
                    totalW += rec.W;
                    totalL += rec.L;
                    if (rec.L == 0 && rec.W > 0) sweepWins++;
                    if (rec.W > bestW || (rec.W == bestW && rec.L < bestL))
                    {
                        bestW = rec.W;
                        bestL = rec.L;
                        bestDay = day;
                    }
                    valueText = $"{rec.W}/{rec.L}";
                    cellCls = rec.W > rec.L
                        ? "lol-cal-cell lol-cal-win"
                        : rec.L > rec.W
                            ? "lol-cal-cell lol-cal-loss"
                            : "lol-cal-cell lol-cal-even";
                }

                weekCells.Add(new Div
                {
                    Key = $"cal-{day:yyyyMMdd}",
                    Class = cellCls,
                    Children =
                    [
                        new Text(dateLabel) { Class = "lol-cal-date lol-mono" },
                        new Text(valueText) { Class = "lol-cal-wl lol-mono" }
                    ]
                });
            }
            rows.Add(new Div { Key = $"cal-w-{w}", Class = "lol-cal-row", Children = new NodeList(weekCells) });
        }

        int totalGames = totalW + totalL;
        string wrText = totalGames > 0 ? $"{Math.Round(totalW * 100.0 / totalGames):0}%" : "—";
        var summaryTags = new List<Node>
        {
            new Div { Key = "cal-sum-days", Class = "lol-tag", Children = [new Text($"出战 {activeDays} 天") { Class = "lol-mono" }] },
            new Div
            {
                Key = "cal-sum-wl",
                Class = totalW >= totalL ? "lol-tag lol-tag-positive" : "lol-tag lol-tag-negative",
                Children = [new Text($"总计 {totalW}/{totalL} ({wrText})") { Class = "lol-mono" }]
            },
            new Div { Key = "cal-sum-sweep", Class = "lol-tag lol-tag-info", Children = [new Text($"全胜日 {sweepWins} 天") { Class = "lol-mono" }] }
        };
        if (bestDay is { } bd && bestW > 0)
        {
            summaryTags.Add(new Div
            {
                Key = "cal-sum-best",
                Class = "lol-tag lol-tag-positive",
                Children = [new Text($"最佳 {bd.Month}/{bd.Day} ({bestW}/{bestL})") { Class = "lol-mono" }]
            });
        }

        return new Div
        {
            Class = "lol-climb-pane",
            Children =
            [
                BuildRightHeader("calendar"),
                new Div
                {
                    Class = "lol-cal-grid",
                    Children = new NodeList(rows)
                },
                new Div
                {
                    Class = "lol-row-wrap",
                    Children = new NodeList(summaryTags)
                }
            ]
        };
    }

    private Node BuildHeatmapPanel(ClimbTrajectoryReport report)
    {
        var map = new Dictionary<(int Dow, int Bucket), HeatmapCell>(56);
        foreach (HeatmapCell c in report.Heatmap)
            map[(c.DayOfWeek, c.HourBucket)] = c;

        var headerCells = new List<Node>(9)
        {
            new Div { Key = "hm-corner", Class = "lol-heatmap-day-label" }
        };
        for (int b = 0; b < 8; b++)
        {
            headerCells.Add(new Div
            {
                Key = $"hm-h-{b}",
                Class = "lol-heatmap-hour-label",
                Children = [new Text(HourLabels[b]) { Class = "lol-mono" }]
            });
        }

        var gridRows = new List<Node>(8)
        {
            new Div { Key = "hm-head", Class = "lol-heatmap-row", Children = new NodeList(headerCells) }
        };

        for (int dow = 0; dow < 7; dow++)
        {
            var rowCells = new List<Node>(9)
            {
                new Div
                {
                    Key = $"hm-d-{dow}",
                    Class = "lol-heatmap-day-label",
                    Children = [new Text(DayLabels[dow])]
                }
            };

            for (int b = 0; b < 8; b++)
            {
                map.TryGetValue((dow, b), out HeatmapCell? cell);
                int games = cell?.Games ?? 0;
                rowCells.Add(new Div
                {
                    Key = $"hm-c-{dow}-{b}",
                    Class = HeatCellClass(cell),
                    Children =
                    [
                        new Text(games > 0 ? games.ToString(CultureInfo.InvariantCulture) : "·") { Class = "lol-mono" }
                    ]
                });
            }

            gridRows.Add(new Div
            {
                Key = $"hm-r-{dow}",
                Class = "lol-heatmap-row",
                Children = new NodeList(rowCells)
            });
        }

        var windowTags = new List<Node>(2);
        if (!string.IsNullOrWhiteSpace(report.BestWindowLabel))
        {
            windowTags.Add(new Div
            {
                Key = "hm-best",
                Class = "lol-tag lol-tag-positive",
                Children = [new Text($"最佳时段：{report.BestWindowLabel}")]
            });
        }
        if (!string.IsNullOrWhiteSpace(report.WorstWindowLabel)
            && !string.Equals(report.WorstWindowLabel, report.BestWindowLabel, StringComparison.Ordinal))
        {
            windowTags.Add(new Div
            {
                Key = "hm-worst",
                Class = "lol-tag lol-tag-negative",
                Children = [new Text($"警惕时段：{report.WorstWindowLabel}")]
            });
        }

        return new Div
        {
            Class = "lol-climb-pane",
            Children =
            [
                BuildRightHeader("heatmap"),
                new Div
                {
                    Class = "lol-heatmap-grid",
                    Children = new NodeList(gridRows)
                },
                windowTags.Count > 0
                    ? new Div { Class = "lol-row-wrap", Children = new NodeList(windowTags) }
                    : new Div()
            ]
        };
    }

    protected override Node Build()
    {
        ClimbTrajectoryReport? report = _report.Value;
        bool loading = _loading.Value;
        string rightTab = _rightTab.Value;
        string sampleLabel = report is { Points.Count: > 0 } ? $"近 {report.Points.Count} 局" : "近 50 局";

        var children = new List<Node>
        {
            new Div
            {
                Class = "lol-panel-head flex-wrap",
                Children =
                [
                    new Div
                    {
                        Class = "lol-row-tight",
                        Children =
                        [
                            new Text("上分轨迹与时段状态") { Class = "lol-h2" },
                            new Div
                            {
                                Class = "lol-tag",
                                Children = [new Text(sampleLabel) { Class = "lol-mono" }]
                            }
                        ]
                    },
                    new Text("按本机时区统计 · 仅包含已完成对局") { Class = "lol-caption" }
                ]
            }
        };

        if (loading && report is null)
        {
            children.Add(new Text("正在计算排位走势与时段胜率热力图…") { Class = "lol-caption" });
        }
        else if (report is null)
        {
            children.Add(new Text("暂无可用上分轨迹数据。") { Class = "lol-caption" });
        }
        else
        {
            children.Add(new Div
            {
                Class = "lol-climb-grid",
                Children =
                [
                    BuildTrendPanel(report),
                    rightTab == "calendar" ? BuildDailyCalendarPanel(report) : BuildHeatmapPanel(report)
                ]
            });

            if (!string.IsNullOrWhiteSpace(report.TiltHint))
            {
                children.Add(new Div
                {
                    Class = "lol-banner-amber",
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-row-tight min-w-0",
                            Children =
                            [
                                new Icon(ArcIcons.TriangleAlert) { Size = "14px", Class = "lol-amber shrink-0" },
                                new Text(report.TiltHint) { Class = "lol-caption lol-amber font-semibold" }
                            ]
                        }
                    ]
                });
            }
        }

        return new Div
        {
            Class = "lol-panel lol-climb-card",
            Children = new NodeList(children)
        };
    }
}

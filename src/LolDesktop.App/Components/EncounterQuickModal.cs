using AwA.Arc;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Core.Logic.Encounters;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Spacious centered quick-view modal opened when clicking a player's "遇到过 / 上局队友 / 上局对手" chip.
/// Displays relationship KPI summary (ally/enemy W-L &amp; honest decided win rate), up to 20 shared games
/// using <see cref="EncounterMatchRow"/>, and drill-down into <see cref="EncounterMatchModal"/> or full profile.
/// </summary>
public sealed partial class EncounterQuickModal : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public PlayerProfile Player { get; set; } = null!;
    public IReadOnlyList<EncounterRecord> Records { get; set; } = [];
    public bool IsDark { get; set; }
    public Action? OnClose { get; set; }
    public Action<EncounterRecord>? OnInspectEncounter { get; set; }
    public Action? OnOpenPlayerProfile { get; set; }

    protected override bool PropsEqual(Component other) => other is EncounterQuickModal o
        && ReferenceEquals(Backend, o.Backend)
        && ReferenceEquals(Player, o.Player)
        && ReferenceEquals(Records, o.Records)
        && Records.Count == o.Records.Count
        && IsDark == o.IsDark
        && (OnInspectEncounter is null) == (o.OnInspectEncounter is null)
        && (OnOpenPlayerProfile is null) == (o.OnOpenPlayerProfile is null);

    protected override void AdoptProps(Component other)
    {
        var o = (EncounterQuickModal)other;
        Backend = o.Backend;
        Player = o.Player;
        Records = o.Records;
        IsDark = o.IsDark;
        OnClose = o.OnClose;
        OnInspectEncounter = o.OnInspectEncounter;
        OnOpenPlayerProfile = o.OnOpenPlayerProfile;
    }

    private static string FormatLastMetText(string? iso)
    {
        string full = FormatUtils.FullDateTime(iso);
        string rel = FormatUtils.RelativeTime(iso);
        if (full == "—") return "最近相遇时间未知";
        if (rel == "—" || full.Contains(rel, StringComparison.Ordinal))
            return $"最近相遇 {full}";
        return $"最近相遇 {full} · {rel}";
    }

    protected override Node Build()
    {
        PlayerProfile p = Player;
        var records = Records;
        EncounterRelationship? rel = records.Count > 0
            ? EncounterEngine.AggregateRelationships(records).FirstOrDefault()
            : null;
        IReadOnlyList<EncounterRecord> displayRecords = rel?.Records ?? records;

        int totalCount = Math.Max(displayRecords.Count, p.EncounterCount);
        string? lastMetIso = displayRecords.Count > 0 && !string.IsNullOrWhiteSpace(displayRecords[0].EncounteredAt)
            ? displayRecords[0].EncounteredAt
            : p.LastEncounteredAt;

        int allyGames = rel?.AllyGames ?? 0;
        int allyWins = rel?.AllyWins ?? 0;
        int enemyGames = rel?.EnemyGames ?? 0;
        int enemyWins = rel?.EnemyWins ?? 0;
        bool hasDecidedWr = rel is { DecidedGames: > 0, WinRate: not null };
        string wrText = hasDecidedWr ? $"{rel!.WinRate!.Value * 100:0}%" : "—";
        string wrValueCls = !hasDecidedWr
            ? "lol-kpi-value"
            : rel!.WinRate!.Value >= 0.5 ? "lol-kpi-value lol-win" : "lol-kpi-value lol-red";

        var kpiBar = new Div
        {
            Key = "eqm-kpis",
            Class = "lol-kpi-grid-4",
            Children =
            [
                new Div
                {
                    Class = "lol-kpi",
                    Children =
                    [
                        new Text("累计相遇") { Class = "lol-kpi-label" },
                        new Text($"{totalCount} 局") { Class = "lol-kpi-value lol-mono" },
                        new Text(displayRecords.Count < totalCount && displayRecords.Count > 0
                            ? $"本地明细 {displayRecords.Count} 局"
                            : "本地历史记录") { Class = "lol-kpi-sub" }
                    ]
                },
                new Div
                {
                    Class = "lol-kpi",
                    Children =
                    [
                        new Text("同队战绩") { Class = "lol-kpi-label" },
                        new Text(allyGames > 0 ? $"{allyGames} 局" : "—") { Class = "lol-kpi-value lol-mono" },
                        new Text(allyGames > 0 ? $"{allyWins}胜 {allyGames - allyWins}负" : "暂无同队") { Class = "lol-kpi-sub lol-mono" }
                    ]
                },
                new Div
                {
                    Class = "lol-kpi",
                    Children =
                    [
                        new Text("对位战绩") { Class = "lol-kpi-label" },
                        new Text(enemyGames > 0 ? $"{enemyGames} 局" : "—") { Class = "lol-kpi-value lol-mono" },
                        new Text(enemyGames > 0 ? $"{enemyWins}胜 {enemyGames - enemyWins}负" : "暂无对位") { Class = "lol-kpi-sub lol-mono" }
                    ]
                },
                new Div
                {
                    Class = "lol-kpi",
                    Children =
                    [
                        new Text("共同对局胜率") { Class = "lol-kpi-label" },
                        new Text(wrText) { Class = wrValueCls + " lol-mono" },
                        new Text(hasDecidedWr ? $"{rel!.TotalWins}胜 {rel.TotalLosses}负" : "暂无已结算对局") { Class = "lol-kpi-sub lol-mono" }
                    ]
                }
            ]
        };

        var bodyChildren = new List<Node> { kpiBar };

        if (displayRecords.Count == 0)
        {
            bodyChildren.Add(new Div
            {
                Key = "eqm-empty",
                Class = "lol-panel-muted items-center py-6 gap-1",
                Children =
                [
                    new Text("已统计到相遇记录，但当前本地样本暂无完整场次明细") { Class = "lol-text-secondary font-semibold" },
                    new Text("可在完整玩家档案或「历史 → 人」页面刷新查看。") { Class = "lol-caption" }
                ]
            });
        }
        else
        {
            const int maxRows = 20;
            var shown = displayRecords.Take(maxRows).ToList();
            string listSubtitle = displayRecords.Count > maxRows
                ? $"显示最近 {shown.Count} / 共 {displayRecords.Count} 局 · 点击任意对局查看十人明细"
                : $"共 {shown.Count} 局 · 点击任意对局查看十人明细";

            bodyChildren.Add(new Div
            {
                Key = "eqm-list-head",
                Class = "lol-row-between flex-wrap gap-2",
                Children =
                [
                    new Text("共同对局明细") { Class = "lol-h3" },
                    new Text(listSubtitle) { Class = "lol-caption" }
                ]
            });

            var rows = new List<Node>(shown.Count);
            for (int i = 0; i < shown.Count; i++)
            {
                EncounterRecord recCap = shown[i];
                Action? rowClick = OnInspectEncounter is { } inspect
                    ? () =>
                    {
                        OnClose?.Invoke();
                        inspect(recCap);
                    }
                    : null;

                rows.Add(new EncounterMatchRow
                {
                    Key = $"eqm-row-{recCap.GameId}-{i}",
                    Backend = Backend,
                    Record = recCap,
                    ShowSelf = true,
                    OnClick = rowClick
                });
            }

            bodyChildren.Add(new Div
            {
                Key = "eqm-rows",
                Class = "lol-col gap-1.5",
                Children = new NodeList(rows)
            });
        }

        var footerChildren = new List<Node>(2);
        if (OnOpenPlayerProfile is { } openProfile)
        {
            footerChildren.Add(new AwA.Arc.Button
            {
                Variant = ButtonVariant.Secondary,
                Size = ControlSize.Small,
                OnClick = ev =>
                {
                    ev.StopPropagation();
                    OnClose?.Invoke();
                    openProfile();
                },
                Children = [new Text("查看完整玩家档案 →")]
            });
        }
        footerChildren.Add(new AwA.Arc.Button
        {
            Variant = ButtonVariant.Ghost,
            Size = ControlSize.Small,
            OnClick = ev =>
            {
                ev.StopPropagation();
                OnClose?.Invoke();
            },
            Children = [new Text("关闭")]
        });

        return new Div
        {
            Class = "lol-modal-backdrop",
            OnClick = ev =>
            {
                ev.StopPropagation();
                OnClose?.Invoke();
            },
            Children =
            [
                new Div
                {
                    Class = "lol-modal lol-enc-quick-modal",
                    OnClick = ev => ev.StopPropagation(),
                    Children =
                    [
                        new Div
                        {
                            Class = "lol-drawer-head",
                            Children =
                            [
                                new Div
                                {
                                    Class = "lol-row min-w-0",
                                    Children =
                                    [
                                        new AssetIcon
                                        {
                                            Key = $"eqm-avatar-{p.EffectiveRosterKey}-{p.ChampionId}",
                                            Backend = Backend,
                                            Kind = "champion",
                                            AssetId = p.ChampionId,
                                            Label = p.ChampionName,
                                            Size = "md"
                                        },
                                        new Div
                                        {
                                            Class = "lol-col-tight min-w-0",
                                            Children =
                                            [
                                                new Div
                                                {
                                                    Class = "lol-row-wrap",
                                                    Children =
                                                    [
                                                        new Text(p.RiotId) { Class = "lol-h2 lol-truncate" },
                                                        new Div
                                                        {
                                                            Class = "lol-pill lol-pill-accent",
                                                            Children = [new Text($"共相遇 {totalCount} 局") { Class = "lol-mono" }]
                                                        }
                                                    ]
                                                },
                                                new Text(FormatLastMetText(lastMetIso)) { Class = "lol-caption lol-mono lol-truncate" }
                                            ]
                                        }
                                    ]
                                },
                                new AwA.Arc.Button
                                {
                                    Variant = ButtonVariant.Ghost,
                                    Size = ControlSize.Small,
                                    OnClick = ev =>
                                    {
                                        ev.StopPropagation();
                                        OnClose?.Invoke();
                                    },
                                    Children = [new Icon(ArcIcons.X) { Size = "15px" }]
                                }
                            ]
                        },
                        new Div
                        {
                            Class = "lol-drawer-body",
                            Children = new NodeList(bodyChildren)
                        },
                        new Div
                        {
                            Class = "lol-enc-quick-foot",
                            Children = new NodeList(footerChildren)
                        }
                    ]
                }
            ]
        };
    }
}

using System.Globalization;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Displays OP.GG matchup counter chips (avatar, name, win rate, lane kill rate, games, stale marker).
/// </summary>
public sealed partial class ChampionCounterStrip : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public IReadOnlyList<MatchupCounterEntry> Entries { get; set; } = [];
    public string PositionLabel { get; set; } = "";
    public bool Loading { get; set; }

    protected override bool PropsEqual(Component other) => other is ChampionCounterStrip o
        && ReferenceEquals(Backend, o.Backend)
        && string.Equals(PositionLabel, o.PositionLabel, StringComparison.Ordinal)
        && Loading == o.Loading
        && SameEntries(Entries, o.Entries);

    protected override void AdoptProps(Component other)
    {
        var o = (ChampionCounterStrip)other;
        Backend = o.Backend;
        Entries = o.Entries;
        PositionLabel = o.PositionLabel;
        Loading = o.Loading;
    }

    private static bool SameEntries(IReadOnlyList<MatchupCounterEntry> a, IReadOnlyList<MatchupCounterEntry> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].OpponentChampionId != b[i].OpponentChampionId
                || a[i].Games != b[i].Games
                || a[i].IsStale != b[i].IsStale
                || Math.Abs(a[i].WinRate - b[i].WinRate) > 0.0001)
                return false;
        }
        return true;
    }

    protected override Node Build()
    {
        var headLeft = new List<Node>(3)
        {
            new Text("对位克制") { Class = "lol-h3" }
        };
        if (!string.IsNullOrWhiteSpace(PositionLabel))
            headLeft.Add(new Div { Key = "pos-tag", Class = "lol-tag lol-tag-info", Children = [new Text(PositionLabel)] });
        if (Entries.Any(e => e.IsStale))
            headLeft.Add(new Div { Key = "stale-tag", Class = "lol-tag lol-tag-warning", Children = [new Text("历史缓存")] });

        Node body;
        if (Loading && Entries.Count == 0)
        {
            body = new Text("正在加载对位克制数据…") { Class = "lol-caption" };
        }
        else if (Entries.Count == 0)
        {
            body = new Text("暂无该分路的对位克制数据。") { Class = "lol-caption" };
        }
        else
        {
            var chips = Entries.Select((ce, idx) =>
            {
                string wrCls = ce.WinRate >= 0.5 ? "lol-win text-xs lol-mono" : "lol-red text-xs lol-mono";
                string wrStr = (ce.WinRate * 100.0).ToString("F1", CultureInfo.InvariantCulture);
                string lkStr = (ce.LaneKillRate * 100.0).ToString("F0", CultureInfo.InvariantCulture);

                var nameRow = new List<Node>(2)
                {
                    new Text(string.IsNullOrWhiteSpace(ce.OpponentName) ? $"#{ce.OpponentChampionId}" : ce.OpponentName)
                    {
                        Class = "lol-caption font-semibold lol-truncate"
                    }
                };
                if (ce.IsStale)
                    nameRow.Add(new Div { Key = $"st-{idx}-{ce.OpponentChampionId}", Class = "lol-tag lol-tag-warning", Children = [new Text("旧")] });

                return (Node)new Div
                {
                    Key = $"ctr-{idx}-{ce.OpponentChampionId}",
                    Class = "lol-counter-chip",
                    Children =
                    [
                        new AssetIcon
                        {
                            Key = $"ctr-ic-{idx}-{ce.OpponentChampionId}",
                            Backend = Backend,
                            Kind = "champion",
                            AssetId = ce.OpponentChampionId,
                            Label = ce.OpponentName,
                            Size = "sm"
                        },
                        new Div
                        {
                            Class = "lol-col-tight min-w-0 lol-grow",
                            Children =
                            [
                                new Div { Class = "lol-row-tight min-w-0", Children = new NodeList(nameRow) },
                                new Text($"胜率 {wrStr}% · 击杀 {lkStr}% · {ce.Games} 场") { Class = wrCls }
                            ]
                        }
                    ]
                };
            }).ToList();

            body = new Div { Class = "lol-counter-strip", Children = new NodeList(chips) };
        }

        return new Div
        {
            Class = "lol-col gap-1.5",
            Children =
            [
                new Div
                {
                    Class = "lol-row-between flex-wrap",
                    Children =
                    [
                        new Div { Class = "lol-row-tight", Children = new NodeList(headLeft) },
                        Loading && Entries.Count > 0
                            ? new Text("刷新中…") { Class = "lol-caption" }
                            : new Text($"共 {Entries.Count} 位对位样本") { Class = "lol-caption lol-mono" }
                    ]
                },
                body
            ]
        };
    }
}

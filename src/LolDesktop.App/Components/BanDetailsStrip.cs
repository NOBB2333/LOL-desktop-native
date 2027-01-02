using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Two-column ally / enemy ban strip with champion AssetIcons and optional pick-turn markers.
/// </summary>
public sealed partial class BanDetailsStrip : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public MatchSummary Match { get; set; } = null!;
    public bool ShowPickTurn { get; set; }
    public string EmptyText { get; set; } = "暂无禁用记录";

    protected override bool PropsEqual(Component other) => other is BanDetailsStrip o
        && ReferenceEquals(Backend, o.Backend)
        && Match.GameId == o.Match.GameId
        && (Match.BanDetails?.Count ?? 0) == (o.Match.BanDetails?.Count ?? 0)
        && Match.Bans.Count == o.Match.Bans.Count
        && ShowPickTurn == o.ShowPickTurn
        && string.Equals(EmptyText, o.EmptyText, StringComparison.Ordinal);

    protected override void AdoptProps(Component other)
    {
        var o = (BanDetailsStrip)other;
        Backend = o.Backend;
        Match = o.Match;
        ShowPickTurn = o.ShowPickTurn;
        EmptyText = o.EmptyText;
    }

    private Node RenderGroup(string key, string title, IReadOnlyList<BanSummary> list, bool isEnemy)
    {
        Node content = list.Count > 0
            ? new Div
            {
                Class = "lol-row-wrap",
                Children = new NodeList(list.Select((b, i) =>
                {
                    var chipChildren = new List<Node>(3)
                    {
                        b.Id > 0
                            ? new AssetIcon
                            {
                                Key = $"{key}-ic-{i}-{b.Id}",
                                Backend = Backend,
                                Kind = "champion",
                                AssetId = b.Id,
                                Label = b.Name,
                                Size = "xs"
                            }
                            : new Div
                            {
                                Key = $"{key}-ph-{i}",
                                Class = "lol-icon-frame lol-icon-xs",
                                Children = [new Text("禁") { Class = "lol-caption" }]
                            },
                        new Text(string.IsNullOrWhiteSpace(b.Name) ? $"#{b.Id}" : b.Name)
                        {
                            Class = "lol-caption lol-nowrap"
                        }
                    };

                    if (ShowPickTurn && b.PickTurn is > 0)
                        chipChildren.Add(new Text($"第{b.PickTurn}手") { Class = "lol-caption lol-mono lol-nowrap" });

                    return (Node)new Div
                    {
                        Key = $"{key}-chip-{i}-{b.Id}-{b.Name}",
                        Class = "lol-ban-chip",
                        Children = new NodeList(chipChildren)
                    };
                }).ToList())
            }
            : new Text(EmptyText) { Class = "lol-caption" };

        return new Div
        {
            Key = key,
            Class = isEnemy ? "lol-ban-side lol-ban-side-red" : "lol-ban-side lol-ban-side-blue",
            Children =
            [
                new Div
                {
                    Class = "lol-row-tight",
                    Children =
                    [
                        new Div { Class = isEnemy ? "lol-team-dot lol-team-dot-red" : "lol-team-dot lol-team-dot-blue" },
                        new Text($"{title} · {list.Count}") { Class = isEnemy ? "lol-red text-xs font-semibold" : "lol-blue text-xs font-semibold" }
                    ]
                },
                content
            ]
        };
    }

    protected override Node Build()
    {
        MatchSummary m = Match;
        List<BanSummary> bans = m.BanDetails is { Count: > 0 }
            ? [.. m.BanDetails]
            : m.Bans.Where(b => !string.IsNullOrWhiteSpace(b)).Select(name => new BanSummary(0, name)).ToList();

        if (bans.Count == 0)
        {
            return new Div
            {
                Class = "lol-ban-grid",
                Children =
                [
                    RenderGroup($"ban-a-{m.GameId}", "我方禁用", [], isEnemy: false),
                    RenderGroup($"ban-e-{m.GameId}", "敌方禁用", [], isEnemy: true)
                ]
            };
        }

        bool hasSides = bans.Any(b => b.Side is "ally" or "enemy");
        List<BanSummary> allyBans;
        List<BanSummary> enemyBans;
        if (hasSides)
        {
            allyBans = bans.Where(b => b.Side == "ally").ToList();
            enemyBans = bans.Where(b => b.Side == "enemy").ToList();
        }
        else
        {
            int mid = (int)Math.Ceiling(bans.Count / 2.0);
            allyBans = bans.Take(mid).ToList();
            enemyBans = bans.Skip(mid).ToList();
        }

        return new Div
        {
            Class = "lol-ban-grid",
            Children =
            [
                RenderGroup($"ban-a-{m.GameId}", "我方禁用", allyBans, isEnemy: false),
                RenderGroup($"ban-e-{m.GameId}", "敌方禁用", enemyBans, isEnemy: true)
            ]
        };
    }
}

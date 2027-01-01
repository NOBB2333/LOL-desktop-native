using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Two-row 5v5 player switcher (blue ally row + red enemy row) with truncated GameName chips
/// and team-colored active border/surface styling.
/// </summary>
public sealed partial class TenPlayerSwitcher : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public IReadOnlyList<PlayerProfile> AllyPlayers { get; set; } = [];
    public IReadOnlyList<PlayerProfile> EnemyPlayers { get; set; } = [];
    public string ActiveRosterKey { get; set; } = "";
    public Action<PlayerProfile>? OnSelect { get; set; }

    protected override bool PropsEqual(Component other) => other is TenPlayerSwitcher o
        && ReferenceEquals(Backend, o.Backend)
        && string.Equals(ActiveRosterKey, o.ActiveRosterKey, StringComparison.OrdinalIgnoreCase)
        && ListKeysEqual(AllyPlayers, o.AllyPlayers)
        && ListKeysEqual(EnemyPlayers, o.EnemyPlayers);

    protected override void AdoptProps(Component other)
    {
        var o = (TenPlayerSwitcher)other;
        Backend = o.Backend;
        AllyPlayers = o.AllyPlayers;
        EnemyPlayers = o.EnemyPlayers;
        ActiveRosterKey = o.ActiveRosterKey;
        OnSelect = o.OnSelect;
    }

    private static bool ListKeysEqual(IReadOnlyList<PlayerProfile> a, IReadOnlyList<PlayerProfile> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i].EffectiveRosterKey, b[i].EffectiveRosterKey, StringComparison.Ordinal)
                || a[i].ChampionId != b[i].ChampionId
                || !string.Equals(a[i].GameName, b[i].GameName, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private Node BuildTeamRow(string rowKey, string label, IReadOnlyList<PlayerProfile> players, bool isEnemy)
    {
        var chips = new List<Node>(players.Count);
        for (int i = 0; i < players.Count; i++)
        {
            PlayerProfile pl = players[i];
            string rKey = pl.EffectiveRosterKey;
            bool active = !string.IsNullOrEmpty(ActiveRosterKey)
                && string.Equals(rKey, ActiveRosterKey, StringComparison.OrdinalIgnoreCase);

            string chipCls = active
                ? (isEnemy ? "lol-ten-chip lol-ten-chip-red-active" : "lol-ten-chip lol-ten-chip-blue-active")
                : "lol-ten-chip";

            chips.Add(new Div
            {
                Key = $"{rowKey}-p-{i}-{rKey}",
                Class = chipCls,
                OnClick = ev =>
                {
                    ev.StopPropagation();
                    OnSelect?.Invoke(pl);
                },
                Children =
                [
                    new AssetIcon
                    {
                        Key = $"{rowKey}-ic-{i}-{rKey}-{pl.ChampionId}",
                        Backend = Backend,
                        Kind = "champion",
                        AssetId = pl.ChampionId,
                        Label = pl.ChampionName,
                        Size = "xs"
                    },
                    new Text(string.IsNullOrWhiteSpace(pl.GameName) ? pl.RiotId : pl.GameName)
                    {
                        Class = "lol-ten-name"
                    }
                ]
            });
        }

        return new Div
        {
            Key = rowKey,
            Class = "lol-ten-row",
            Children =
            [
                new Text(label) { Class = isEnemy ? "lol-ten-label lol-ten-label-red" : "lol-ten-label lol-ten-label-blue" },
                new Div { Class = "lol-ten-grid", Children = new NodeList(chips) }
            ]
        };
    }

    protected override Node Build()
    {
        if (AllyPlayers.Count == 0 && EnemyPlayers.Count == 0)
            return new Div();

        var rows = new List<Node>(2);
        if (AllyPlayers.Count > 0)
            rows.Add(BuildTeamRow("ten-ally", "我方", AllyPlayers, isEnemy: false));
        if (EnemyPlayers.Count > 0)
            rows.Add(BuildTeamRow("ten-enemy", "敌方", EnemyPlayers, isEnemy: true));

        return new Div
        {
            Class = "lol-ten-switcher",
            Children = new NodeList(rows)
        };
    }
}

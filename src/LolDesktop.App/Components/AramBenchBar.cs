using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Services;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Compact ARAM bench champion strip with color-coded balance delta chips
/// (honors inverted DamageTaken polarity: &lt;100 is a buff, &gt;100 is a nerf).
/// Falls back to showing ally ARAM balance modifiers when the bench is empty.
/// </summary>
public sealed partial class AramBenchBar : Component
{
    public ILolBackend Backend { get; set; } = null!;
    public IReadOnlyList<LiveBenchChampion> BenchChampions { get; set; } = [];
    public IReadOnlyList<PlayerProfile> AllyPlayers { get; set; } = [];
    public IReadOnlyDictionary<int, AramBalanceEntry>? AramBalances { get; set; }
    public Action<int>? OnInspectChampion { get; set; }

    protected override bool PropsEqual(Component other) => other is AramBenchBar o
        && ReferenceEquals(Backend, o.Backend)
        && ReferenceEquals(BenchChampions, o.BenchChampions)
        && ReferenceEquals(AllyPlayers, o.AllyPlayers)
        && ReferenceEquals(AramBalances, o.AramBalances)
        && (OnInspectChampion is null) == (o.OnInspectChampion is null);

    protected override void AdoptProps(Component other)
    {
        var o = (AramBenchBar)other;
        Backend = o.Backend;
        BenchChampions = o.BenchChampions;
        AllyPlayers = o.AllyPlayers;
        AramBalances = o.AramBalances;
        OnInspectChampion = o.OnInspectChampion;
    }

    private sealed record ShortBalanceChip(string Text, bool IsBuff);

    private static List<ShortBalanceChip> BuildCompactChips(AramBalanceEntry? e)
    {
        var chips = new List<ShortBalanceChip>(9);
        if (e is null) return chips;

        Add(chips, e.DamageDealt, 100, "伤", "%", inverted: false);
        Add(chips, e.DamageTaken, 100, "承", "%", inverted: true);
        Add(chips, e.Healing, 100, "疗", "%", inverted: false);
        Add(chips, e.ShieldAmount, 100, "盾", "%", inverted: false);
        Add(chips, e.AttackSpeed, 100, "速", "%", inverted: false);
        Add(chips, e.AbilityHaste, 0, "疾", "", inverted: false);
        Add(chips, e.Tenacity, 0, "韧", "%", inverted: false);
        Add(chips, e.EnergyRegen, 100, "能", "%", inverted: false);
        Add(chips, e.AreaOfEffectDamage, 100, "范", "%", inverted: false);
        return chips;
    }

    private static void Add(List<ShortBalanceChip> list, double? raw, double baseline, string label, string unit, bool inverted)
    {
        if (raw is not { } val || !double.IsFinite(val)) return;
        double delta = val - baseline;
        if (Math.Abs(delta) < 0.01) return;
        bool isBuff = inverted ? delta < 0 : delta > 0;
        string sign = delta > 0 ? "+" : "";
        list.Add(new ShortBalanceChip($"{label} {sign}{delta:0.#}{unit}", isBuff));
    }

    protected override Node Build()
    {
        bool hasBench = BenchChampions.Count > 0;
        var items = new List<LiveBenchChampion>();

        if (hasBench)
        {
            foreach (LiveBenchChampion bc in BenchChampions)
            {
                AramBalanceEntry? bal = bc.Balance;
                if (bal is null && AramBalances is not null && AramBalances.TryGetValue(bc.ChampionId, out var mapped))
                    bal = mapped;
                items.Add(bc with { Balance = bal });
            }
        }
        else if (AramBalances is { Count: > 0 } balMap && AllyPlayers.Count > 0)
        {
            var seen = new HashSet<int>();
            foreach (PlayerProfile p in AllyPlayers)
            {
                if (p.ChampionId <= 0 || !seen.Add(p.ChampionId)) continue;
                if (balMap.TryGetValue(p.ChampionId, out AramBalanceEntry? bal))
                    items.Add(new LiveBenchChampion(p.ChampionId, p.ChampionName, bal));
            }
        }

        if (items.Count == 0)
            return new Div();

        var chipNodes = new List<Node>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            LiveBenchChampion item = items[i];
            int cid = item.ChampionId;
            var shortChips = BuildCompactChips(item.Balance);

            var badgeNodes = new List<Node>(4);
            if (shortChips.Count == 0)
            {
                badgeNodes.Add(new Div
                {
                    Key = $"bc-def-{cid}",
                    Class = "lol-tag",
                    Children = [new Text("默认")]
                });
            }
            else
            {
                int show = Math.Min(3, shortChips.Count);
                for (int si = 0; si < show; si++)
                {
                    ShortBalanceChip sc = shortChips[si];
                    badgeNodes.Add(new Div
                    {
                        Key = $"bc-st-{cid}-{si}",
                        Class = sc.IsBuff ? "lol-tag lol-tag-positive" : "lol-tag lol-tag-negative",
                        Children = [new Text(sc.Text) { Class = "lol-mono" }]
                    });
                }
                if (shortChips.Count > show)
                {
                    badgeNodes.Add(new Div
                    {
                        Key = $"bc-more-{cid}",
                        Class = "lol-tag",
                        Children = [new Text($"+{shortChips.Count - show}") { Class = "lol-mono" }]
                    });
                }
            }

            string label = string.IsNullOrWhiteSpace(item.ChampionName) ? $"#{cid}" : item.ChampionName;
            chipNodes.Add(new Div
            {
                Key = $"bench-{cid}-{i}",
                Class = OnInspectChampion is not null ? "lol-bench-chip cursor-pointer" : "lol-bench-chip",
                OnClick = OnInspectChampion is { } inspect ? _ => inspect(cid) : null,
                Children =
                [
                    new AssetIcon
                    {
                        Key = $"bench-ic-{cid}-{i}",
                        Backend = Backend,
                        Kind = "champion",
                        AssetId = cid,
                        Label = label,
                        Size = "xs"
                    },
                    new Text(label) { Class = "lol-caption font-semibold lol-nowrap" },
                    new Div { Class = "lol-row-tight", Style = "gap:3px;", Children = new NodeList(badgeNodes) }
                ]
            });
        }

        return new Div
        {
            Class = "lol-bench-bar",
            Children =
            [
                new Div
                {
                    Class = "lol-row-tight shrink-0",
                    Children =
                    [
                        new Text(hasBench ? "备战席" : "大乱斗平衡") { Class = "lol-caption font-semibold lol-nowrap" },
                        new Div { Class = "lol-tag lol-tag-info", Children = [new Text($"{items.Count}") { Class = "lol-mono" }] }
                    ]
                },
                new Div { Class = "lol-bench-list", Children = new NodeList(chipNodes) },
                OnInspectChampion is not null
                    ? new Text("点击查看出装") { Class = "lol-caption lol-nowrap shrink-0" }
                    : new Div()
            ]
        };
    }
}

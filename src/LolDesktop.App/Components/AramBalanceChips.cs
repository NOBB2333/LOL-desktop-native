using AwAUI.UI;
using LolDesktop.Core.Domain;

namespace LolDesktop.App.Shell.Components;

/// <summary>
/// Reusable ARAM 9-stat balance modifier chip strip.
/// Honors inverted polarity on DamageTaken (&lt;100 buff, &gt;100 nerf), literal formatting
/// for AbilityHaste and Tenacity, and optional MaxChips truncation with a +N overflow badge.
/// </summary>
public sealed partial class AramBalanceChips : Component
{
    public AramBalanceEntry Entry { get; set; } = null!;
    public int? MaxChips { get; set; }
    public bool ShowOverallBadge { get; set; } = true;

    protected override bool PropsEqual(Component other) => other is AramBalanceChips o
        && Equals(Entry, o.Entry)
        && MaxChips == o.MaxChips
        && ShowOverallBadge == o.ShowOverallBadge;

    protected override void AdoptProps(Component other)
    {
        var o = (AramBalanceChips)other;
        Entry = o.Entry;
        MaxChips = o.MaxChips;
        ShowOverallBadge = o.ShowOverallBadge;
    }

    private sealed record AramChip(string Label, bool IsBuff);

    private static string StatusLabel(string status) => status switch
    {
        "buffed" => "大乱斗加强",
        "nerfed" => "大乱斗削弱",
        "mixed" => "大乱斗调整",
        _ => "大乱斗平衡"
    };

    private static string StatusTagClass(string status) => status switch
    {
        "buffed" => "lol-tag lol-tag-positive",
        "nerfed" => "lol-tag lol-tag-negative",
        "mixed" => "lol-tag lol-tag-warning",
        _ => "lol-tag"
    };

    private static List<AramChip> BuildChips(AramBalanceEntry e)
    {
        var list = new List<AramChip>(9);
        AddDelta(list, e.DamageDealt, 100, "造成伤害", "%", inverted: false);
        AddDelta(list, e.DamageTaken, 100, "承受伤害", "%", inverted: true);
        AddDelta(list, e.AttackSpeed, 100, "攻速", "%", inverted: false);
        AddDelta(list, e.AbilityHaste, 0, "技能急速", "", inverted: false);
        AddDelta(list, e.Healing, 100, "治疗", "%", inverted: false);
        AddDelta(list, e.Tenacity, 0, "韧性", "%", inverted: false);
        AddDelta(list, e.ShieldAmount, 100, "护盾", "%", inverted: false);
        AddDelta(list, e.EnergyRegen, 100, "能量回复", "%", inverted: false);
        AddDelta(list, e.AreaOfEffectDamage, 100, "范围伤害", "%", inverted: false);
        return list;
    }

    private static void AddDelta(List<AramChip> list, double? raw, double baseline, string label, string unit, bool inverted)
    {
        if (raw is not { } val || !double.IsFinite(val)) return;
        double delta = val - baseline;
        if (Math.Abs(delta) < 0.01) return;
        bool isBuff = inverted ? delta < 0 : delta > 0;
        string sign = delta > 0 ? "+" : "";
        list.Add(new AramChip($"{sign}{delta:0.#}{unit} {label}", isBuff));
    }

    protected override Node Build()
    {
        AramBalanceEntry e = Entry;
        List<AramChip> chips = BuildChips(e);
        if (!ShowOverallBadge && chips.Count == 0)
            return new Div();

        int visibleCount = MaxChips is { } max && max >= 0 ? Math.Min(max, chips.Count) : chips.Count;
        int overflow = chips.Count - visibleCount;

        var nodes = new List<Node>(visibleCount + 2);
        if (ShowOverallBadge)
        {
            nodes.Add(new Div
            {
                Key = $"aram-st-{e.ChampionId}",
                Class = StatusTagClass(e.OverallStatus),
                Children = [new Text(StatusLabel(e.OverallStatus))]
            });
        }

        for (int i = 0; i < visibleCount; i++)
        {
            AramChip chip = chips[i];
            nodes.Add(new Div
            {
                Key = $"aram-c-{e.ChampionId}-{chip.Label}",
                Class = chip.IsBuff ? "lol-tag lol-tag-positive" : "lol-tag lol-tag-negative",
                Children = [new Text(chip.Label) { Class = "lol-mono" }]
            });
        }

        if (overflow > 0)
        {
            nodes.Add(new Div
            {
                Key = $"aram-more-{e.ChampionId}",
                Class = "lol-tag",
                Children = [new Text($"+{overflow}") { Class = "lol-mono" }]
            });
        }

        return new Div
        {
            Class = "lol-row-wrap",
            Children = new NodeList(nodes)
        };
    }
}

using System.Globalization;
using System.Text.RegularExpressions;
using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Champions;

public sealed record ResolvedAbilityText(
    string PlainText,
    IReadOnlyList<(string Key, ChampionAbilityValueEntry Entry)> ReferencedValues,
    IReadOnlyList<string> UnresolvedPlaceholders,
    bool HasModifierAppend);

public static partial class AbilityTextFormatter
{
    public const int MaxRanks = 5;

    private static readonly HashSet<string> ProsePlaceholders = new(StringComparer.OrdinalIgnoreCase)
    {
        "SpellModifierDescriptionAppend"
    };

    private static readonly Dictionary<string, string> StatLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AP"] = "法强", ["AD"] = "攻击力", ["Armor"] = "护甲", ["MR"] = "魔抗",
        ["MaxHealth"] = "最大生命值", ["Health"] = "生命值", ["AttackSpeed"] = "攻速",
        ["MoveSpeed"] = "移速", ["Crit"] = "暴击", ["Mana"] = "法力值", ["MaxMana"] = "最大法力值"
    };

    public static string StatLabel(string? stat) =>
        !string.IsNullOrEmpty(stat) && StatLabels.TryGetValue(stat, out string? cn) ? cn : "加成";

    public static string FormatNumbers(IReadOnlyList<double> values, bool asPercent = false, double scale = 1.0, double offset = 0.0)
    {
        if (values.Count == 0) return "";
        var list = values.Take(MaxRanks).Select(v =>
        {
            double x = v * scale + offset;
            if (asPercent) x *= 100.0;
            double rounded = Math.Round(x, 2);
            string s = Math.Abs(rounded - Math.Truncate(rounded)) < 1e-6
                ? ((long)Math.Truncate(rounded)).ToString(CultureInfo.InvariantCulture)
                : rounded.ToString("0.##", CultureInfo.InvariantCulture);
            return asPercent ? $"{s}%" : s;
        }).ToList();

        if (list.Count > 1 && list.All(s => s == list[0]))
            return list[0];
        return string.Join(" / ", list);
    }

    public static string FormatRatios(ChampionAbilityValueEntry entry)
    {
        var parts = new List<string>();
        if (entry.RatioItems is { Count: > 0 } items)
        {
            foreach (ChampionAbilityRatioItem item in items)
                AddRatioPart(parts, item.Ratio, item.Ratios, item.Stat);
        }
        else if (entry.Ratio is not null || entry.Ratios is { Count: > 0 } || !string.IsNullOrEmpty(entry.RatioStat))
        {
            AddRatioPart(parts, entry.Ratio, entry.Ratios, entry.RatioStat);
        }
        return parts.Count > 0 ? " + " + string.Join(" + ", parts) : "";
    }

    private static void AddRatioPart(List<string> parts, double? ratio, IReadOnlyList<double>? ratios, string? stat)
    {
        string statCn = StatLabel(stat);
        if (ratios is { Count: > 1 })
        {
            string seq = string.Join("/", ratios.Take(MaxRanks).Select(r => $"{Math.Round(r * 100, 1):0.#}%"));
            parts.Add($"{seq} {statCn}");
        }
        else if (ratio is { } r && Math.Abs(r) > 1e-6)
        {
            parts.Add($"{Math.Round(r * 100, 1):0.#}% {statCn}");
        }
        else if (!string.IsNullOrEmpty(stat))
        {
            parts.Add($"（按{statCn}）");
        }
    }

    public static ResolvedAbilityText Format(string rawTemplate, IReadOnlyDictionary<string, ChampionAbilityValueEntry>? values)
    {
        string text = IconTokenRegex().Replace(rawTemplate ?? "", "");
        text = BrTagRegex().Replace(text, "\n");

        var refs = new List<(string, ChampionAbilityValueEntry)>();
        var refKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unresolved = new List<string>();
        bool hasModifierAppend = false;

        string replaced = PlaceholderRegex().Replace(text, m =>
        {
            string inner = m.Groups[1].Value.Trim();
            if (ProsePlaceholders.Contains(inner))
            {
                hasModifierAppend = true;
                return "";
            }

            double scale = 1.0;
            double offset = 0.0;
            string name = inner;
            Match expr = ScaleExprRegex().Match(inner);
            if (expr.Success)
            {
                name = expr.Groups[1].Value.Trim();
                string op = expr.Groups[2].Value;
                if (double.TryParse(expr.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double rhs))
                {
                    if (op == "*") scale = rhs;
                    else if (op == "+") offset = rhs;
                }
            }

            var found = LookupValue(name, values);
            if (found is { } f && f.Entry.Values.Count > 0)
            {
                if (refKeys.Add(f.Key)) refs.Add(f);
                bool showPercent = f.Entry.Percent && Math.Abs(scale - 1.0) < 1e-6;
                string nums = FormatNumbers(f.Entry.Values, asPercent: showPercent, scale: scale, offset: offset);
                string ratioText = FormatRatios(f.Entry);
                return $"[{nums}{ratioText}]";
            }

            if (found is { } statOnly && !string.IsNullOrEmpty(statOnly.Entry.RatioStat))
            {
                if (refKeys.Add(statOnly.Key)) refs.Add(statOnly);
                return $"[按{StatLabel(statOnly.Entry.RatioStat)}计算]";
            }

            if (!unresolved.Contains(m.Value)) unresolved.Add(m.Value);
            return m.Value;
        });

        replaced = HtmlTagRegex().Replace(replaced, "").Trim();
        return new ResolvedAbilityText(replaced, refs, unresolved, hasModifierAppend);
    }

    private static (string Key, ChampionAbilityValueEntry Entry)? LookupValue(
        string name,
        IReadOnlyDictionary<string, ChampionAbilityValueEntry>? values)
    {
        if (values is null || values.Count == 0) return null;
        if (values.TryGetValue(name, out var exact)) return (name, exact);

        foreach (var (k, v) in values)
            if (string.Equals(k, name, StringComparison.OrdinalIgnoreCase)) return (k, v);

        int colon = name.IndexOf(':');
        if (colon >= 0)
        {
            string after = name[(colon + 1)..];
            foreach (var (k, v) in values)
                if (string.Equals(k, after, StringComparison.OrdinalIgnoreCase) || k.EndsWith(":" + after, StringComparison.OrdinalIgnoreCase))
                    return (k, v);
        }

        int lastSep = name.LastIndexOfAny(['.', ':']);
        if (lastSep >= 0)
        {
            string tail = name[(lastSep + 1)..];
            foreach (var (k, v) in values)
                if (k.EndsWith("." + tail, StringComparison.OrdinalIgnoreCase) || k.EndsWith(":" + tail, StringComparison.OrdinalIgnoreCase))
                    return (k, v);
        }
        return null;
    }

    [GeneratedRegex(@"%i:[A-Za-z0-9_.]+%", RegexOptions.CultureInvariant)]
    private static partial Regex IconTokenRegex();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BrTagRegex();

    [GeneratedRegex(@"@([^@]+)@", RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderRegex();

    [GeneratedRegex(@"^(.+?)\s*([*+])\s*(-?\d+(?:\.\d+)?)$", RegexOptions.CultureInvariant)]
    private static partial Regex ScaleExprRegex();

    [GeneratedRegex(@"</?[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTagRegex();
}

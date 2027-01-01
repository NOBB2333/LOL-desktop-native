using System.Text.Json;
using LolDesktop.Core.Domain;

namespace LolDesktop.Services;

/// <summary>
/// Parses LCU champion ability metadata (preserving exact spellKey and float cooldowns/costs/ranges)
/// and CommunityDragon character bin JSON numeric scaling calculations.
/// </summary>
public static class ChampionAbilityServices
{
    private static readonly string[] ActiveSlots = ["q", "w", "e", "r"];

    private static readonly Dictionary<int, string> StatEnumMap = new()
    {
        [0] = "AP",
        [1] = "Armor",
        [2] = "AD",
        [6] = "MR",
        [7] = "MoveSpeed",
        [9] = "Crit",
        [12] = "MaxHealth"
    };

    private static readonly Dictionary<string, string> StatNameMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AbilityPower"] = "AP",
        ["AP"] = "AP",
        ["Armor"] = "Armor",
        ["AttackDamage"] = "AD",
        ["AD"] = "AD",
        ["BonusAttackDamage"] = "AD",
        ["BaseAttackDamage"] = "AD",
        ["MagicResist"] = "MR",
        ["SpellBlock"] = "MR",
        ["MR"] = "MR",
        ["MoveSpeed"] = "MoveSpeed",
        ["Crit"] = "Crit",
        ["CritChance"] = "Crit",
        ["MaxHealth"] = "MaxHealth",
        ["Health"] = "MaxHealth",
        ["MaxMana"] = "MaxMana",
        ["Mana"] = "Mana"
    };

    private static readonly string[] NonFractionNameHints =
    [
        "duration", "cooldown", "range", "radius", "width", "speed", "delay",
        "time", "sec", "count", "stack", "charge", "distance", "missile",
        "ammo", "tick", "window", "level"
    ];

    private static readonly string[] FractionNameHints =
    [
        "percent", "pct", "ratio", "chance", "slow", "amp", "shred", "pen",
        "lifesteal", "omnivamp", "crit", "reduction", "bonusas", "haste"
    ];

    public static ChampionAbilities? ParseLcuAbilities(int championId, string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            string alias = GetString(root, "alias");
            string name = GetString(root, "name");
            string title = GetString(root, "title");

            ChampionPassive? passive = null;
            if (root.TryGetProperty("passive", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.Object)
            {
                string pName = GetString(pEl, "name").Trim();
                if (pName.Length > 0)
                {
                    passive = new ChampionPassive(
                        pName,
                        GetString(pEl, "description"),
                        GetString(pEl, "abilityIconPath"),
                        GetString(pEl, "abilityVideoPath"),
                        GetString(pEl, "abilityVideoImagePath"));
                }
            }

            var spells = new List<ChampionAbility>();
            if (root.TryGetProperty("spells", out JsonElement spellsEl) && spellsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement sEl in spellsEl.EnumerateArray())
                {
                    if (sEl.ValueKind != JsonValueKind.Object) continue;
                    string slot = GetString(sEl, "spellKey").Trim().ToLowerInvariant();
                    if (slot.Length == 0) continue;

                    IReadOnlyList<double> cooldown = ReadFloatArray(sEl, "cooldownCoefficients");
                    if (cooldown.Count == 0) cooldown = ReadFloatArray(sEl, "cooldown");

                    IReadOnlyList<double> cost = ReadFloatArray(sEl, "costCoefficients");
                    if (cost.Count == 0) cost = ReadFloatArray(sEl, "cost");

                    IReadOnlyList<double> range = ReadFloatArray(sEl, "range");

                    spells.Add(new ChampionAbility(
                        slot,
                        GetString(sEl, "name"),
                        GetString(sEl, "description"),
                        GetString(sEl, "dynamicDescription"),
                        cooldown,
                        cost,
                        range,
                        GetString(sEl, "abilityIconPath"),
                        GetString(sEl, "abilityVideoPath"),
                        GetString(sEl, "abilityVideoImagePath")));
                }
            }

            return new ChampionAbilities(championId, alias, name, title, passive, spells);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static ChampionAbilityValues? ParseCDragonAbilityValues(int championId, string alias, string binJson)
    {
        _ = championId;
        if (string.IsNullOrWhiteSpace(alias) || string.IsNullOrWhiteSpace(binJson)) return null;

        try
        {
            using var doc = JsonDocument.Parse(binJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var entries = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty prop in root.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Object)
                    entries[prop.Name] = prop.Value;
            }

            string targetRootKey = $"Characters/{alias}/CharacterRecords/Root";
            if (!entries.TryGetValue(targetRootKey, out JsonElement charRoot))
                return null;

            // Collect passive + active Q/W/E/R spell references
            var spellSpecs = new List<(string Slot, string Ref, JsonElement SpellObj)>();

            string passiveRef = GetString(charRoot, "mCharacterPassiveSpell");
            if (passiveRef.Length > 0 && TryResolveSpell(entries, alias, passiveRef, out string pKey, out JsonElement pObj))
                spellSpecs.Add(("p", pKey, pObj));

            if (charRoot.TryGetProperty("spells", out JsonElement spellsArr) && spellsArr.ValueKind == JsonValueKind.Array)
            {
                int slotIdx = 0;
                foreach (JsonElement item in spellsArr.EnumerateArray())
                {
                    if (slotIdx >= ActiveSlots.Length) break;
                    string sRef = item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : "";
                    if (sRef.Length > 0 && TryResolveSpell(entries, alias, sRef, out string sKey, out JsonElement sObj))
                        spellSpecs.Add((ActiveSlots[slotIdx], sKey, sObj));
                    slotIdx++;
                }
            }

            // Pass 1: Extract raw mDataValues per spell so cross-spell refs (spell.{short}:{name}) resolve.
            var dataValuesBySlot = new Dictionary<string, Dictionary<string, IReadOnlyList<double>>>(StringComparer.OrdinalIgnoreCase);
            var dataValuesByShort = new Dictionary<string, Dictionary<string, IReadOnlyList<double>>>(StringComparer.OrdinalIgnoreCase);

            foreach ((string slot, string fullKey, JsonElement spellObj) in spellSpecs)
            {
                JsonElement mSpell = GetSpellBody(spellObj);
                var dvMap = ExtractDataValues(mSpell);
                dataValuesBySlot[slot] = dvMap;
                string shortName = ExtractShortName(fullKey);
                if (shortName.Length > 0)
                    dataValuesByShort[shortName] = dvMap;
            }

            // Also index remaining spells in binJson for arbitrary cross-spell refs.
            foreach ((string key, JsonElement obj) in entries)
            {
                string shortName = ExtractShortName(key);
                if (shortName.Length == 0 || dataValuesByShort.ContainsKey(shortName)) continue;
                if (obj.TryGetProperty("mSpell", out JsonElement mSpell) && mSpell.ValueKind == JsonValueKind.Object)
                    dataValuesByShort[shortName] = ExtractDataValues(mSpell);
            }

            IReadOnlyList<double>? ResolveDataValue(string slot, string name)
            {
                if (name.StartsWith("spell.", StringComparison.OrdinalIgnoreCase))
                {
                    int colon = name.IndexOf(':');
                    if (colon > 6 && colon < name.Length - 1)
                    {
                        string targetShort = name[6..colon];
                        string targetValue = name[(colon + 1)..];
                        if (dataValuesByShort.TryGetValue(targetShort, out var targetMap) &&
                            targetMap.TryGetValue(targetValue, out var crossVals))
                            return crossVals;
                        if (dataValuesBySlot.TryGetValue(targetShort, out var slotMap) &&
                            slotMap.TryGetValue(targetValue, out var slotVals))
                            return slotVals;
                    }
                }

                if (dataValuesBySlot.TryGetValue(slot, out var localMap) &&
                    localMap.TryGetValue(name, out var localVals))
                    return localVals;

                return null;
            }

            // Pass 2: Build ChampionAbilityValueSet for each spell.
            var resultSets = new List<ChampionAbilityValueSet>(spellSpecs.Count);
            foreach ((string slot, _, JsonElement spellObj) in spellSpecs)
            {
                JsonElement mSpell = GetSpellBody(spellObj);
                var valueMap = new Dictionary<string, ChampionAbilityValueEntry>(StringComparer.OrdinalIgnoreCase);

                if (dataValuesBySlot.TryGetValue(slot, out var rawDvs))
                {
                    foreach ((string name, IReadOnlyList<double> vals) in rawDvs)
                    {
                        valueMap[name] = new ChampionAbilityValueEntry(
                            vals,
                            Percent: LooksLikeFraction(name, vals));
                    }
                }

                if (mSpell.TryGetProperty("mSpellCalculations", out JsonElement calcs) && calcs.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty calcProp in calcs.EnumerateObject())
                    {
                        if (calcProp.Value.ValueKind != JsonValueKind.Object) continue;
                        var acc = new CalcAccumulator();
                        EvaluateCalculation(calcProp.Value, slot, ResolveDataValue, acc);

                        IReadOnlyList<double> values = acc.Values.Count > 0 ? acc.Values : [];
                        ChampionAbilityValueEntry entry = BuildEntry(calcProp.Name, values, acc.Ratios);
                        if (entry.Values.Count > 0 || entry.Ratio is not null || entry.Ratios is { Count: > 0 } ||
                            entry.RatioItems is { Count: > 0 } || !string.IsNullOrEmpty(entry.RatioStat))
                        {
                            valueMap[calcProp.Name] = entry;
                        }
                    }
                }

                resultSets.Add(new ChampionAbilityValueSet(slot, valueMap));
            }

            return new ChampionAbilityValues(alias, resultSets);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed class CalcAccumulator
    {
        public List<double> Values { get; } = [];
        public List<ChampionAbilityRatioItem> Ratios { get; } = [];
    }

    private static void EvaluateCalculation(
        JsonElement node,
        string slot,
        Func<string, string, IReadOnlyList<double>?> resolveDataValue,
        CalcAccumulator acc)
    {
        if (node.ValueKind != JsonValueKind.Object) return;
        string typeName = ExtractTypeName(node);

        if (node.TryGetProperty("mFormulaParts", out JsonElement parts) && parts.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement part in parts.EnumerateArray())
                EvaluateCalculation(part, slot, resolveDataValue, acc);
            return;
        }

        switch (typeName)
        {
            case "NamedDataValueCalculationPart":
            case "BuffCounterByNamedDataValueCalculationPart":
            {
                string dvName = GetString(node, "mDataValue");
                if (dvName.Length > 0 && resolveDataValue(slot, dvName) is { Count: > 0 } vals)
                    MergeAdditive(acc.Values, vals);
                return;
            }

            case "StatByNamedDataValueCalculationPart":
            {
                string stat = ResolveStat(node, defaultStat: "AP");
                string dvName = GetString(node, "mDataValue");
                if (dvName.Length > 0 && resolveDataValue(slot, dvName) is { Count: > 0 } vals)
                {
                    if (vals.Count == 1)
                        acc.Ratios.Add(new ChampionAbilityRatioItem(Ratio: vals[0], Stat: stat));
                    else
                        acc.Ratios.Add(new ChampionAbilityRatioItem(Ratios: vals, Stat: stat));
                }
                return;
            }

            case "StatByCoefficientCalculationPart":
            {
                string stat = ResolveStat(node, defaultStat: "AP");
                if (TryGetDouble(node, "mCoefficient", out double coeff))
                    acc.Ratios.Add(new ChampionAbilityRatioItem(Ratio: coeff, Stat: stat));
                return;
            }

            case "AbilityResourceByCoefficientCalculationPart":
            {
                string stat = ResolveStat(node, defaultStat: "MaxMana");
                if (TryGetDouble(node, "mCoefficient", out double coeff))
                    acc.Ratios.Add(new ChampionAbilityRatioItem(Ratio: coeff, Stat: stat));
                return;
            }

            case "ProductOfSubPartsCalculationPart":
            {
                var left = new CalcAccumulator();
                var right = new CalcAccumulator();
                if (node.TryGetProperty("mPart1", out JsonElement p1))
                    EvaluateCalculation(p1, slot, resolveDataValue, left);
                if (node.TryGetProperty("mPart2", out JsonElement p2))
                    EvaluateCalculation(p2, slot, resolveDataValue, right);

                if (left.Values.Count > 0 && right.Values.Count > 0)
                {
                    int len = Math.Max(left.Values.Count, right.Values.Count);
                    var product = new double[len];
                    for (int i = 0; i < len; i++)
                    {
                        double a = left.Values[Math.Min(i, left.Values.Count - 1)];
                        double b = right.Values[Math.Min(i, right.Values.Count - 1)];
                        product[i] = a * b;
                    }
                    MergeAdditive(acc.Values, product);
                }
                else
                {
                    if (left.Values.Count > 0) MergeAdditive(acc.Values, left.Values);
                    if (right.Values.Count > 0) MergeAdditive(acc.Values, right.Values);
                }

                acc.Ratios.AddRange(left.Ratios);
                acc.Ratios.AddRange(right.Ratios);
                return;
            }
        }

        if (node.TryGetProperty("mSubparts", out JsonElement subparts) && subparts.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement sub in subparts.EnumerateArray())
                EvaluateCalculation(sub, slot, resolveDataValue, acc);
        }
    }

    private static ChampionAbilityValueEntry BuildEntry(
        string name,
        IReadOnlyList<double> values,
        List<ChampionAbilityRatioItem> ratios)
    {
        bool percent = LooksLikeFraction(name, values);
        if (ratios.Count > 1)
            return new ChampionAbilityValueEntry(values, RatioItems: ratios, Percent: percent);
        if (ratios.Count == 1)
        {
            ChampionAbilityRatioItem single = ratios[0];
            return new ChampionAbilityValueEntry(
                values,
                Ratio: single.Ratio,
                Ratios: single.Ratios,
                RatioStat: single.Stat,
                Percent: percent);
        }
        return new ChampionAbilityValueEntry(values, Percent: percent);
    }

    private static void MergeAdditive(List<double> target, IReadOnlyList<double> incoming)
    {
        if (incoming.Count == 0) return;
        if (target.Count == 0)
        {
            target.AddRange(incoming);
            return;
        }

        int len = Math.Max(target.Count, incoming.Count);
        var merged = new double[len];
        for (int i = 0; i < len; i++)
        {
            double a = target[Math.Min(i, target.Count - 1)];
            double b = incoming[Math.Min(i, incoming.Count - 1)];
            merged[i] = a + b;
        }
        target.Clear();
        target.AddRange(merged);
    }

    private static Dictionary<string, IReadOnlyList<double>> ExtractDataValues(JsonElement mSpell)
    {
        var map = new Dictionary<string, IReadOnlyList<double>>(StringComparer.OrdinalIgnoreCase);
        if (mSpell.ValueKind != JsonValueKind.Object) return map;
        if ((!mSpell.TryGetProperty("DataValues", out JsonElement dvArr) &&
             !mSpell.TryGetProperty("mDataValues", out dvArr)) ||
            dvArr.ValueKind != JsonValueKind.Array)
            return map;

        foreach (JsonElement item in dvArr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            string name = GetString(item, "name");
            if (name.Length == 0) name = GetString(item, "mName");
            if (name.Length == 0) continue;
            List<double> values = ReadRawDoubleList(item, "values");
            if (values.Count == 0) values = ReadRawDoubleList(item, "mValues");
            if (values.Count == 0) continue;
            StripLeadingNegativeSentinel(values);
            map[name] = values;
        }

        return map;
    }

    /// <summary>Strips a leading negative sentinel value (rank-0 placeholder) when all remaining entries are non-negative.</summary>
    public static void StripLeadingNegativeSentinel(List<double> items)
    {
        if (items.Count <= 1 || items[0] >= 0) return;
        for (int i = 1; i < items.Count; i++)
        {
            if (items[i] < 0) return;
        }
        items.RemoveAt(0);
    }

    public static bool LooksLikeFraction(string name, IReadOnlyList<double> values)
    {
        string lower = (name ?? "").ToLowerInvariant();
        foreach (string blocked in NonFractionNameHints)
        {
            if (lower.Contains(blocked, StringComparison.Ordinal))
                return false;
        }

        foreach (string hint in FractionNameHints)
        {
            if (lower.Contains(hint, StringComparison.Ordinal))
                return true;
        }

        if (values.Count == 0) return false;
        bool hasStrictFraction = false;
        foreach (double v in values)
        {
            if (v < 0 || v > 1.0) return false;
            if (v > 0 && v < 1.0) hasStrictFraction = true;
        }
        return hasStrictFraction;
    }

    private static string ResolveStat(JsonElement node, string defaultStat)
    {
        if (node.TryGetProperty("mStat", out JsonElement statEl) && TryMapStat(statEl, out string mapped))
            return mapped;
        if (node.TryGetProperty("mStatFormula", out JsonElement formulaEl) && TryMapStat(formulaEl, out string fMapped))
            return fMapped;
        return defaultStat;
    }

    private static bool TryMapStat(JsonElement el, out string stat)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int code) && StatEnumMap.TryGetValue(code, out string? byCode))
        {
            stat = byCode;
            return true;
        }
        if (el.ValueKind == JsonValueKind.String)
        {
            string raw = el.GetString() ?? "";
            if (StatNameMap.TryGetValue(raw, out string? byName))
            {
                stat = byName;
                return true;
            }
        }
        stat = "";
        return false;
    }

    private static bool TryResolveSpell(
        Dictionary<string, JsonElement> entries,
        string alias,
        string spellRef,
        out string key,
        out JsonElement obj)
    {
        if (entries.TryGetValue(spellRef, out obj))
        {
            key = spellRef;
            return true;
        }

        string candidate = $"Characters/{alias}/Spells/{spellRef}";
        if (entries.TryGetValue(candidate, out obj))
        {
            key = candidate;
            return true;
        }

        string shortRef = ExtractShortName(spellRef);
        foreach ((string k, JsonElement v) in entries)
        {
            if (string.Equals(ExtractShortName(k), shortRef, StringComparison.OrdinalIgnoreCase))
            {
                key = k;
                obj = v;
                return true;
            }
        }

        key = "";
        obj = default;
        return false;
    }

    private static JsonElement GetSpellBody(JsonElement spellObj) =>
        spellObj.TryGetProperty("mSpell", out JsonElement mSpell) && mSpell.ValueKind == JsonValueKind.Object
            ? mSpell
            : spellObj;

    private static string ExtractShortName(string key)
    {
        int slash = key.LastIndexOf('/');
        return slash >= 0 && slash < key.Length - 1 ? key[(slash + 1)..] : key;
    }

    private static string ExtractTypeName(JsonElement node)
    {
        string raw = GetString(node, "__type");
        return raw;
    }

    private static IReadOnlyList<double> ReadFloatArray(JsonElement obj, string name) =>
        ReadRawDoubleList(obj, name);

    private static List<double> ReadRawDoubleList(JsonElement obj, string name)
    {
        var list = new List<double>();
        if (!obj.TryGetProperty(name, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
            return list;
        foreach (JsonElement el in arr.EnumerateArray())
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double d) && double.IsFinite(d))
                list.Add(d);
        }
        return list;
    }

    private static string GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? ""
            : "";

    private static bool TryGetDouble(JsonElement obj, string name, out double value)
    {
        if (obj.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.Number &&
            prop.TryGetDouble(out value) && double.IsFinite(value))
            return true;
        value = 0;
        return false;
    }
}

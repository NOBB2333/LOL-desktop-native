using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic.Tools;

/// <summary>
/// Deterministic loot disenchant planner and Blue Essence champion store optimizer.
/// </summary>
public static class LootAndStoreOptimizer
{
    private const int MaxDpCells = 20_000_000;
    private const int MaxDpMatrixBytes = 8_000_000;

    public static bool IsChampionShard(LootItemSummary item)
    {
        ArgumentNullException.ThrowIfNull(item);
        string type = (item.Type ?? "").ToUpperInvariant();
        string category = (item.DisplayCategories ?? "").ToUpperInvariant();
        string recipe = (item.DisenchantRecipeName ?? "").ToUpperInvariant();

        if (type.Contains("SKIN", StringComparison.Ordinal) ||
            type.Contains("WARD", StringComparison.Ordinal) ||
            type.Contains("EMOTE", StringComparison.Ordinal) ||
            type.Contains("STATSTONE", StringComparison.Ordinal) ||
            type.Contains("ETERNAL", StringComparison.Ordinal) ||
            recipe.Contains("SKIN", StringComparison.Ordinal) ||
            recipe.Contains("WARD", StringComparison.Ordinal) ||
            recipe.Contains("EMOTE", StringComparison.Ordinal) ||
            recipe.Contains("STATSTONE", StringComparison.Ordinal) ||
            recipe.Contains("ETERNAL", StringComparison.Ordinal))
        {
            return false;
        }

        return type.Contains("CHAMPION", StringComparison.Ordinal) ||
               string.Equals(category, "CHAMPION", StringComparison.Ordinal) ||
               recipe.Contains("CHAMPION", StringComparison.Ordinal);
    }

    public static bool IsBlueEssenceItem(LootItemSummary item)
    {
        if (IsChampionShard(item)) return true;
        return (item.DisenchantRecipeName ?? "").Contains("BLUE", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Builds a safe disenchant plan that strictly honors <see cref="LootItemSummary.IsNoDisenchant"/>
    /// and user whitelist entries (matching LootId, LootName, LocalizedName, or Asset).
    /// </summary>
    public static LootDisenchantPlan BuildDisenchantPlan(
        IReadOnlyList<LootItemSummary> items,
        IReadOnlyCollection<string>? whitelist = null,
        bool keepOneUnowned = true,
        bool onlyChampionShards = false)
    {
        ArgumentNullException.ThrowIfNull(items);

        var protectedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (whitelist is not null)
        {
            foreach (string raw in whitelist)
            {
                string trimmed = raw?.Trim() ?? "";
                if (trimmed.Length > 0)
                    protectedKeys.Add(trimmed);
            }
        }

        var planItems = new List<LootDisenchantPlanItem>();
        int totalUnits = 0;
        int totalBe = 0;
        int totalOe = 0;
        int skipped = 0;

        foreach (LootItemSummary item in items)
        {
            if (item.Count <= 0)
            {
                skipped++;
                continue;
            }

            if (item.IsNoDisenchant)
            {
                skipped++;
                continue;
            }

            if (string.IsNullOrWhiteSpace(item.DisenchantRecipeName) || item.DisenchantValue <= 0)
            {
                skipped++;
                continue;
            }

            if (IsWhitelisted(item, protectedKeys))
            {
                skipped++;
                continue;
            }

            bool isChamp = IsChampionShard(item);
            if (onlyChampionShards && !isChamp)
            {
                skipped++;
                continue;
            }

            int repeatCount = item.Count;
            string reason;
            if (keepOneUnowned && isChamp && !item.IsOwnedChampion)
            {
                if (item.Count <= 1)
                {
                    skipped++;
                    continue;
                }

                repeatCount = item.Count - 1;
                reason = "未拥有英雄保留1张，分解多余碎片";
            }
            else
            {
                reason = isChamp
                    ? (item.IsOwnedChampion ? "已拥有英雄碎片" : "英雄碎片可分解")
                    : "可分解战利品";
            }

            int expected = repeatCount * item.DisenchantValue;
            bool isBe = IsBlueEssenceItem(item);
            if (isBe) totalBe += expected;
            else totalOe += expected;

            totalUnits += repeatCount;
            string displayName = string.IsNullOrWhiteSpace(item.LocalizedName) ? item.LootName : item.LocalizedName;
            planItems.Add(new LootDisenchantPlanItem(
                item.LootId,
                displayName,
                item.DisenchantRecipeName,
                repeatCount,
                expected,
                reason));
        }

        planItems.Sort((a, b) =>
        {
            int cmp = b.ExpectedEssence.CompareTo(a.ExpectedEssence);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.LootName, b.LootName);
        });

        return new LootDisenchantPlan(planItems, totalUnits, totalBe, totalOe, skipped);
    }

    /// <summary>
    /// Greedy optimal solver maximizing the number of purchasable champions unlocked within <paramref name="budgetBe"/>.
    /// </summary>
    public static BeShopPlan SolveMaxChampions(IReadOnlyList<StoreChampionOffer> offers, int budgetBe)
    {
        ArgumentNullException.ThrowIfNull(offers);
        int safeBudget = Math.Max(0, budgetBe);
        List<StoreChampionOffer> eligible = GetEligibleOffers(offers)
            .OrderBy(o => o.BlueEssenceCost)
            .ThenBy(o => o.ChampionId)
            .ToList();

        var selected = new List<StoreChampionOffer>();
        int spent = 0;
        foreach (StoreChampionOffer offer in eligible)
        {
            if (offer.BlueEssenceCost > safeBudget - spent) break;
            selected.Add(offer);
            spent += offer.BlueEssenceCost;
        }

        return new BeShopPlan(safeBudget, spent, safeBudget - spent, selected, "max-count");
    }

    /// <summary>
    /// Exact 0-1 knapsack DP solver maximizing total Blue Essence spent within <paramref name="budgetBe"/>
    /// (breaking ties toward unlocking more champions), with memory-capped fallback for extreme inputs.
    /// </summary>
    public static BeShopPlan SolveMaxBeUtilization(IReadOnlyList<StoreChampionOffer> offers, int budgetBe)
    {
        ArgumentNullException.ThrowIfNull(offers);
        int safeBudget = Math.Max(0, budgetBe);
        List<StoreChampionOffer> eligible = GetEligibleOffers(offers)
            .Where(o => o.BlueEssenceCost <= safeBudget)
            .OrderBy(o => o.BlueEssenceCost)
            .ThenBy(o => o.ChampionId)
            .ToList();

        if (eligible.Count == 0 || safeBudget == 0)
            return new BeShopPlan(safeBudget, 0, safeBudget, [], "max-be");

        long totalCost = 0;
        int gcd = 0;
        foreach (StoreChampionOffer o in eligible)
        {
            totalCost += o.BlueEssenceCost;
            gcd = Gcd(gcd, o.BlueEssenceCost);
        }

        if (totalCost <= safeBudget)
        {
            int spentAll = (int)totalCost;
            return new BeShopPlan(safeBudget, spentAll, safeBudget - spentAll, eligible, "max-be");
        }

        gcd = Math.Max(1, gcd);
        int scaledBudget = safeBudget / gcd;
        int n = eligible.Count;
        int rowWords = (scaledBudget + 64) >> 6;
        long totalCells = (long)n * scaledBudget;
        long matrixBytes = (long)n * rowWords * sizeof(ulong);

        if (totalCells <= MaxDpCells && matrixBytes <= MaxDpMatrixBytes)
        {
            int[] weights = new int[n];
            for (int i = 0; i < n; i++)
                weights[i] = eligible[i].BlueEssenceCost / gcd;

            int[] dp = new int[scaledBudget + 1];
            Array.Fill(dp, -1);
            dp[0] = 0;

            ulong[] takeBits = new ulong[(long)n * rowWords];

            for (int i = 0; i < n; i++)
            {
                int w = weights[i];
                long rowOffset = (long)i * rowWords;
                for (int s = scaledBudget; s >= w; s--)
                {
                    int prev = dp[s - w];
                    if (prev < 0) continue;
                    int cand = prev + 1;
                    if (cand > dp[s])
                    {
                        dp[s] = cand;
                        takeBits[rowOffset + (s >> 6)] |= 1UL << (s & 63);
                    }
                }
            }

            int bestSum = 0;
            for (int s = scaledBudget; s >= 0; s--)
            {
                if (dp[s] >= 0)
                {
                    bestSum = s;
                    break;
                }
            }

            var selected = new List<StoreChampionOffer>();
            int cur = bestSum;
            for (int i = n - 1; i >= 0 && cur > 0; i--)
            {
                int w = weights[i];
                if (cur >= w && (takeBits[(long)i * rowWords + (cur >> 6)] & (1UL << (cur & 63))) != 0)
                {
                    selected.Add(eligible[i]);
                    cur -= w;
                }
            }

            selected.Reverse();
            int spent = selected.Sum(o => o.BlueEssenceCost);
            return new BeShopPlan(safeBudget, spent, safeBudget - spent, selected, "max-be");
        }

        // Memory-safety fallback for unusually huge inputs: descending greedy + single-swap polish.
        return SolveApproxMaxUtilization(eligible, safeBudget);
    }

    private static BeShopPlan SolveApproxMaxUtilization(List<StoreChampionOffer> eligible, int safeBudget)
    {
        var chosen = new List<StoreChampionOffer>();
        var remaining = new List<StoreChampionOffer>();
        int spent = 0;

        foreach (StoreChampionOffer offer in eligible.OrderByDescending(o => o.BlueEssenceCost).ThenBy(o => o.ChampionId))
        {
            if (offer.BlueEssenceCost <= safeBudget - spent)
            {
                chosen.Add(offer);
                spent += offer.BlueEssenceCost;
            }
            else
            {
                remaining.Add(offer);
            }
        }

        // One-for-one upgrade swap if it strictly increases BE spent within budget.
        bool improved = true;
        while (improved)
        {
            improved = false;
            int gap = safeBudget - spent;
            if (gap <= 0) break;

            for (int i = 0; i < chosen.Count; i++)
            {
                for (int j = 0; j < remaining.Count; j++)
                {
                    int delta = remaining[j].BlueEssenceCost - chosen[i].BlueEssenceCost;
                    if (delta > 0 && delta <= gap)
                    {
                        StoreChampionOffer old = chosen[i];
                        chosen[i] = remaining[j];
                        remaining[j] = old;
                        spent += delta;
                        improved = true;
                        break;
                    }
                }
                if (improved) break;
            }
        }

        chosen.Sort((a, b) =>
        {
            int cmp = a.BlueEssenceCost.CompareTo(b.BlueEssenceCost);
            return cmp != 0 ? cmp : a.ChampionId.CompareTo(b.ChampionId);
        });

        return new BeShopPlan(safeBudget, spent, safeBudget - spent, chosen, "max-be-approx");
    }

    private static List<StoreChampionOffer> GetEligibleOffers(IReadOnlyList<StoreChampionOffer> offers)
    {
        var byId = new Dictionary<int, StoreChampionOffer>();
        foreach (StoreChampionOffer offer in offers)
        {
            if (offer.IsOwned || offer.IsFreeOrLoyalty || offer.BlueEssenceCost <= 0)
                continue;

            if (!byId.TryGetValue(offer.ChampionId, out StoreChampionOffer? existing) ||
                offer.BlueEssenceCost < existing.BlueEssenceCost)
            {
                byId[offer.ChampionId] = offer;
            }
        }

        return [.. byId.Values];
    }

    private static bool IsWhitelisted(LootItemSummary item, HashSet<string> whitelist)
    {
        if (whitelist.Count == 0) return false;
        return (!string.IsNullOrWhiteSpace(item.LootId) && whitelist.Contains(item.LootId.Trim())) ||
               (!string.IsNullOrWhiteSpace(item.LootName) && whitelist.Contains(item.LootName.Trim())) ||
               (!string.IsNullOrWhiteSpace(item.LocalizedName) && whitelist.Contains(item.LocalizedName.Trim())) ||
               (!string.IsNullOrWhiteSpace(item.Asset) && whitelist.Contains(item.Asset.Trim()));
    }

    private static int Gcd(int a, int b)
    {
        a = Math.Abs(a);
        b = Math.Abs(b);
        while (b != 0)
        {
            int t = a % b;
            a = b;
            b = t;
        }
        return a;
    }
}

using System.Buffers;
using System.Text;
using System.Text.Json;
using LolDesktop.Core.Domain;

namespace LolDesktop.Lcu;

/// <summary>
/// LCU loot inspection/crafting, Blue Essence store catalog, 5v5 Practice Tool lobby creation,
/// custom lobby roster discovery, ARAM trade responses, and replays path lookup.
/// Zero reflection JSON serialization (NativeAOT / trim-safe).
/// </summary>
public static class LcuLootAndLobbyClient
{
    public static async Task<IReadOnlyList<LootItemSummary>> GetLootItemsAsync(
        LcuHttpClient lcu,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lcu);
        string json = await lcu.GetJsonAsync("/lol-loot/v1/player-loot", BudgetKind.Lcu, cancellationToken: ct)
            .ConfigureAwait(false);

        var ownedChamps = new HashSet<int>();
        try
        {
            string ownedJson = await lcu.GetJsonAsync("/lol-champions/v1/owned-champions-minimal", BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
            ParseOwnedChampionIds(ownedJson, ownedChamps, out _, out _);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            // Loot entries also carry itemStatus == "OWNED".
        }

        return ParseLootItems(json, ownedChamps);
    }

    internal static IReadOnlyList<LootItemSummary> ParseLootItems(
        string json,
        IReadOnlySet<int>? ownedChampionIds = null)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];

            var list = new List<LootItemSummary>();
            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                int count = GetInt32(item, "count");
                if (count <= 0) continue;

                string lootId = GetString(item, "lootId");
                string lootName = GetString(item, "lootName");
                if (lootId.Length == 0) lootId = lootName;
                if (lootName.Length == 0) lootName = lootId;
                if (lootId.Length == 0) continue;

                string asset = GetString(item, "asset");
                string itemDesc = GetString(item, "itemDesc");
                string localizedName = GetString(item, "localizedName");
                string type = GetString(item, "type");
                string displayCategories = GetString(item, "displayCategories");
                int disenchantValue = GetInt32(item, "disenchantValue");
                string disenchantLootName = GetString(item, "disenchantLootName");
                string disenchantRecipeName = ResolveSafeDisenchantRecipe(
                    GetString(item, "disenchantRecipeName"),
                    type,
                    disenchantLootName);
                string tags = GetString(item, "tags");
                string itemStatus = GetString(item, "itemStatus");
                int storeItemId = GetInt32(item, "storeItemId");

                bool hasNoDisenchantTag = HasNoDisenchantTag(tags);
                bool isNoDisenchant = hasNoDisenchantTag ||
                                      string.IsNullOrWhiteSpace(disenchantRecipeName) ||
                                      disenchantValue <= 0;
                bool isOwnedChampion =
                    string.Equals(itemStatus, "OWNED", StringComparison.OrdinalIgnoreCase) ||
                    (storeItemId > 0 && ownedChampionIds is not null && ownedChampionIds.Contains(storeItemId));

                list.Add(new LootItemSummary(
                    lootId,
                    lootName,
                    asset,
                    itemDesc,
                    localizedName.Length > 0 ? localizedName : itemDesc,
                    type,
                    displayCategories,
                    count,
                    disenchantValue,
                    disenchantRecipeName,
                    isOwnedChampion,
                    isNoDisenchant));
            }

            return list;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static string ResolveSafeDisenchantRecipe(
        string? rawRecipe,
        string? lootType,
        string? disenchantLootName)
    {
        if (!string.IsNullOrWhiteSpace(rawRecipe))
            return rawRecipe.Trim();

        string type = (lootType ?? "").Trim().ToUpperInvariant();
        string currency = (disenchantLootName ?? "").Trim();

        if (type == "CHAMPION_RENTAL" &&
            string.Equals(currency, "CURRENCY_champion", StringComparison.OrdinalIgnoreCase))
        {
            return "CHAMPION_RENTAL_disenchant";
        }

        if (type == "SKIN_RENTAL" &&
            string.Equals(currency, "CURRENCY_cosmetic", StringComparison.OrdinalIgnoreCase))
        {
            return "SKIN_RENTAL_disenchant";
        }

        if (type == "WARDSKIN_RENTAL" &&
            string.Equals(currency, "CURRENCY_cosmetic", StringComparison.OrdinalIgnoreCase))
        {
            return "WARDSKIN_RENTAL_disenchant";
        }

        return "";
    }

    public static async Task<ClientActionResult> CraftRecipeAsync(
        LcuHttpClient lcu,
        string recipeName,
        string lootName,
        int repeat = 1,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lcu);
        if (string.IsNullOrWhiteSpace(recipeName) || string.IsNullOrWhiteSpace(lootName))
            return new ClientActionResult(false, "战利品配方参数不完整");

        int safeRepeat = Math.Max(1, repeat);
        string body = BuildCraftBody(lootName.Trim());
        string path = $"/lol-loot/v1/recipes/{Uri.EscapeDataString(recipeName.Trim())}/craft?repeat={safeRepeat}";

        try
        {
            await lcu.PostJsonAsync(path, body, BudgetKind.Action, cancellationToken: ct)
                .ConfigureAwait(false);
            return new ClientActionResult(true, $"已执行配方 {recipeName} ×{safeRepeat}", lootName);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new ClientActionResult(false, FormatLcuError("战利品操作失败", ex));
        }
    }

    internal static string BuildCraftBody(string lootName) =>
        WriteJson(w =>
        {
            w.WriteStartArray();
            w.WriteStringValue(lootName);
            w.WriteEndArray();
        });

    public static async Task<(int CurrentBe, IReadOnlyList<StoreChampionOffer> Offers)> GetStoreChampionOffersAsync(
        LcuHttpClient lcu,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lcu);

        int currentBe = 0;
        try
        {
            string walletJson = await lcu.GetJsonAsync("/lol-inventory/v1/wallet/lol_blue_essence", BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
            currentBe = ParseBlueEssence(walletJson);
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        var ownedIds = new HashSet<int>();
        var freeOrLoyaltyIds = new HashSet<int>();
        var fallbackNames = new Dictionary<int, string>();

        try
        {
            string minimalJson = await lcu.GetJsonAsync("/lol-champions/v1/owned-champions-minimal", BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
            ParseOwnedChampionIds(minimalJson, ownedIds, out freeOrLoyaltyIds, out fallbackNames);
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        try
        {
            string invJson = await lcu.GetJsonAsync("/lol-inventory/v2/inventory/CHAMPION", BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
            ParseChampionInventory(invJson, ownedIds);
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        try
        {
            string catalogJson = await lcu.GetJsonAsync(
                "/lol-store/v1/catalog?inventoryType=%5B%22CHAMPION%22%5D",
                BudgetKind.Lcu,
                cancellationToken: ct).ConfigureAwait(false);
            IReadOnlyList<StoreChampionOffer> parsed = ParseStoreCatalog(catalogJson, ownedIds, freeOrLoyaltyIds, fallbackNames);
            if (parsed.Count > 0)
                return (currentBe, parsed);
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        // Honest fallback from minimal champion inventory when catalog endpoint is unavailable.
        var fallbackOffers = fallbackNames
            .Select(kv => new StoreChampionOffer(
                kv.Key,
                kv.Value,
                BlueEssenceCost: 0,
                IsOwned: ownedIds.Contains(kv.Key),
                IsFreeOrLoyalty: freeOrLoyaltyIds.Contains(kv.Key)))
            .OrderBy(o => o.ChampionId)
            .ToList();
        return (currentBe, fallbackOffers);
    }

    internal static int ParseBlueEssence(string walletJson)
    {
        if (string.IsNullOrWhiteSpace(walletJson)) return 0;
        try
        {
            using var doc = JsonDocument.Parse(walletJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                return Math.Max(0, GetInt32(doc.RootElement, "lol_blue_essence"));
        }
        catch (JsonException) { }
        return 0;
    }

    internal static IReadOnlyList<StoreChampionOffer> ParseStoreCatalog(
        string catalogJson,
        IReadOnlySet<int> ownedIds,
        IReadOnlySet<int> freeOrLoyaltyIds,
        IReadOnlyDictionary<int, string>? fallbackNames = null)
    {
        if (string.IsNullOrWhiteSpace(catalogJson)) return [];

        try
        {
            using var doc = JsonDocument.Parse(catalogJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];

            var list = new List<StoreChampionOffer>();
            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string invType = GetString(item, "inventoryType");
                if (invType.Length > 0 && !string.Equals(invType, "CHAMPION", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (item.TryGetProperty("subInventoryType", out JsonElement sub) &&
                    sub.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(sub.GetString()))
                {
                    continue;
                }

                int championId = GetInt32(item, "itemId");
                if (championId <= 0) continue;

                int beCost = ExtractIpCost(item);
                string name = ExtractLocalizedName(item);
                if (name.Length == 0 && fallbackNames is not null && fallbackNames.TryGetValue(championId, out string? fb))
                    name = fb;
                if (name.Length == 0) name = $"英雄 #{championId}";

                list.Add(new StoreChampionOffer(
                    championId,
                    name,
                    beCost,
                    ownedIds.Contains(championId),
                    freeOrLoyaltyIds.Contains(championId)));
            }

            return list;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static async Task<ClientActionResult> Create5v5PracticeToolAsync(
        LcuHttpClient lcu,
        string lobbyName,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lcu);
        string safeName = string.IsNullOrWhiteSpace(lobbyName) ? "LolDesktop 5v5 训练营" : lobbyName.Trim();
        string body = Build5v5PracticeToolPayload(safeName);

        try
        {
            await lcu.PostJsonAsync("/lol-lobby/v2/lobby", body, BudgetKind.Action, cancellationToken: ct)
                .ConfigureAwait(false);
            return new ClientActionResult(true, $"已创建 5v5 训练营房间：{safeName}");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new ClientActionResult(false, FormatLcuError("创建 5v5 训练营失败", ex));
        }
    }

    internal static string Build5v5PracticeToolPayload(string lobbyName, string lobbyPassword = "") =>
        WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteStartObject("customGameLobby");
            w.WriteStartObject("configuration");
            w.WriteString("gameMode", "PRACTICETOOL");
            w.WriteString("gameMutator", "");
            w.WriteString("gameServerRegion", "");
            w.WriteNumber("mapId", 11);
            w.WriteStartObject("mutators");
            w.WriteNumber("id", 1);
            w.WriteEndObject();
            w.WriteString("spectatorPolicy", "AllAllowed");
            w.WriteNumber("teamSize", 5);
            w.WriteEndObject();
            w.WriteString("lobbyName", lobbyName);
            w.WriteString("lobbyPassword", lobbyPassword);
            w.WriteEndObject();
            w.WriteBoolean("isCustom", true);
            w.WriteEndObject();
        });

    public static async Task<IReadOnlyList<(string Puuid, string RiotId, int TeamSide)>> GetCustomLobbyPuuidsAsync(
        LcuHttpClient lcu,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lcu);
        try
        {
            string json = await lcu.GetJsonAsync("/lol-lobby/v2/lobby", BudgetKind.Roster, cancellationToken: ct)
                .ConfigureAwait(false);
            return ParseCustomLobbyPuuids(json);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return [];
        }
    }

    internal static IReadOnlyList<(string Puuid, string RiotId, int TeamSide)> ParseCustomLobbyPuuids(string lobbyJson)
    {
        if (string.IsNullOrWhiteSpace(lobbyJson)) return [];

        try
        {
            using var doc = JsonDocument.Parse(lobbyJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return [];

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<(string Puuid, string RiotId, int TeamSide)>();

            void AddFromArray(JsonElement arr, int teamSide)
            {
                if (arr.ValueKind != JsonValueKind.Array) return;
                foreach (JsonElement m in arr.EnumerateArray())
                {
                    if (m.ValueKind != JsonValueKind.Object) continue;
                    if (GetBool(m, "isBot")) continue;
                    string puuid = GetString(m, "puuid");
                    if (string.IsNullOrWhiteSpace(puuid) || !seen.Add(puuid)) continue;

                    string name = GetString(m, "gameName");
                    if (name.Length == 0) name = GetString(m, "summonerName");
                    string tag = GetString(m, "gameTag");
                    if (tag.Length == 0) tag = GetString(m, "tagLine");
                    string riotId = tag.Length > 0 && name.Length > 0 ? $"{name}#{tag}" : name;
                    list.Add((puuid, riotId, teamSide));
                }
            }

            if (root.TryGetProperty("gameConfig", out JsonElement gc) && gc.ValueKind == JsonValueKind.Object)
            {
                if (gc.TryGetProperty("customTeam100", out JsonElement team100))
                    AddFromArray(team100, DomainConstants.TeamBlue);
                if (gc.TryGetProperty("customTeam200", out JsonElement team200))
                    AddFromArray(team200, DomainConstants.TeamRed);
            }

            if (root.TryGetProperty("members", out JsonElement members))
                AddFromArray(members, 0);

            return list;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static async Task<ClientActionResult> RespondAramTradeAsync(
        LcuHttpClient lcu,
        long tradeId,
        bool accept,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lcu);
        if (tradeId <= 0)
            return new ClientActionResult(false, "无效的交换请求 ID");

        string verb = accept ? "accept" : "decline";
        try
        {
            await lcu.PostJsonAsync(
                $"/lol-champ-select/v1/session/trades/{tradeId}/{verb}",
                null,
                BudgetKind.Action,
                cancellationToken: ct).ConfigureAwait(false);

            if (accept)
            {
                try
                {
                    await lcu.PostJsonAsync(
                        $"/lol-champ-select/v1/ongoing-trade/{tradeId}/clear",
                        null,
                        BudgetKind.Action,
                        cancellationToken: ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }

            return new ClientActionResult(true, accept ? "已接受英雄交换请求" : "已拒绝英雄交换请求", $"tradeId={tradeId}");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new ClientActionResult(false, FormatLcuError(accept ? "接受交换失败" : "拒绝交换失败", ex));
        }
    }

    public static async Task<string?> GetReplaysDirectoryAsync(
        LcuHttpClient lcu,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lcu);
        try
        {
            string raw = await lcu.GetJsonAsync("/lol-replays/v1/rofls/path", BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
            string trimmed = raw.Trim();
            if (trimmed.Length == 0) return null;
            if (trimmed.StartsWith('"'))
            {
                try
                {
                    using var doc = JsonDocument.Parse(trimmed);
                    if (doc.RootElement.ValueKind == JsonValueKind.String)
                        return string.IsNullOrWhiteSpace(doc.RootElement.GetString()) ? null : doc.RootElement.GetString();
                }
                catch (JsonException) { }
            }
            return trimmed.Trim('"');
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return null;
        }
    }

    private static bool HasNoDisenchantTag(string tags)
    {
        if (string.IsNullOrWhiteSpace(tags)) return false;
        foreach (string part in tags.Split(','))
        {
            if (string.Equals(part.Trim(), "nodisenchant", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void ParseOwnedChampionIds(
        string json,
        HashSet<int> ownedIds,
        out HashSet<int> freeOrLoyaltyIds,
        out Dictionary<int, string> names)
    {
        freeOrLoyaltyIds = [];
        names = [];
        if (string.IsNullOrWhiteSpace(json)) return;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                int id = GetInt32(item, "id");
                if (id <= 0) continue;

                string name = GetString(item, "name");
                if (name.Length > 0) names[id] = name;

                if (item.TryGetProperty("ownership", out JsonElement ownership) && ownership.ValueKind == JsonValueKind.Object)
                {
                    if (GetBool(ownership, "owned"))
                        ownedIds.Add(id);
                    if (GetBool(ownership, "loyaltyReward") || GetBool(ownership, "xboxGPReward"))
                        freeOrLoyaltyIds.Add(id);
                }
            }
        }
        catch (JsonException) { }
    }

    private static void ParseChampionInventory(string json, HashSet<int> ownedIds)
    {
        if (string.IsNullOrWhiteSpace(json)) return;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                int id = GetInt32(item, "itemId");
                if (id <= 0) continue;
                if (!item.TryGetProperty("owned", out JsonElement owned) || owned.ValueKind == JsonValueKind.True)
                    ownedIds.Add(id);
            }
        }
        catch (JsonException) { }
    }

    private static int ExtractIpCost(JsonElement catalogItem)
    {
        if (!catalogItem.TryGetProperty("prices", out JsonElement prices) || prices.ValueKind != JsonValueKind.Array)
            return 0;

        foreach (JsonElement p in prices.EnumerateArray())
        {
            if (p.ValueKind != JsonValueKind.Object) continue;
            string currency = GetString(p, "currency");
            if (string.Equals(currency, "IP", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(currency, "BE", StringComparison.OrdinalIgnoreCase))
            {
                return Math.Max(0, GetInt32(p, "cost"));
            }
        }
        return 0;
    }

    private static string ExtractLocalizedName(JsonElement catalogItem)
    {
        if (catalogItem.TryGetProperty("localizations", out JsonElement locs) && locs.ValueKind == JsonValueKind.Object)
        {
            string zh = ReadNestedName(locs, "zh_CN");
            if (zh.Length > 0) return zh;
            string en = ReadNestedName(locs, "en_US");
            if (en.Length > 0) return en;
        }
        return GetString(catalogItem, "name");
    }

    private static string ReadNestedName(JsonElement locs, string locale) =>
        locs.TryGetProperty(locale, out JsonElement loc) && loc.ValueKind == JsonValueKind.Object
            ? GetString(loc, "name")
            : "";

    private static string FormatLcuError(string prefix, Exception ex)
    {
        if (ex is LcuHttpException lcuEx)
        {
            if (lcuEx.IsNotConfigured) return $"{prefix}：客户端未连接";
            if (lcuEx.IsTimeout) return $"{prefix}：客户端响应超时";
            if (lcuEx.IsRateLimited) return $"{prefix}：请求过于频繁，请稍后重试";
            if (lcuEx.StatusCode is { } sc) return $"{prefix}（HTTP {(int)sc}）";
        }
        return $"{prefix}：{ex.Message}";
    }

    private static string WriteJson(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
            write(writer);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string GetString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out JsonElement p) && p.ValueKind == JsonValueKind.String
            ? p.GetString() ?? ""
            : "";

    private static bool GetBool(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out JsonElement p) && p.ValueKind == JsonValueKind.True;

    private static int GetInt32(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out JsonElement p) &&
        p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int v)
            ? v
            : 0;
}

using System.Buffers;
using System.Text;
using System.Text.Json;
using LolDesktop.Core.Domain;

namespace LolDesktop.Lcu;

/// <summary>
/// Explicitly user-triggered LCU personalization, profile, rune page, and summoner spell actions.
/// Zero reflection JSON serialization (NativeAOT / trim-safe).
/// </summary>
public static class LcuPersonalizeClient
{
    public const string RunePagePrefix = "LolDesktop · ";

    private static readonly HashSet<string> ValidAvailabilities = new(StringComparer.OrdinalIgnoreCase)
    {
        "chat",
        "away",
        "dnd",
        "offline",
        "mobile",
        "online"
    };

    public static async Task<IReadOnlyList<ChampionSkinEntry>> GetChampionSkinsAsync(
        LcuHttpClient lcu,
        int championId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lcu);
        if (championId <= 0) return [];

        string championJson = await lcu
            .GetJsonAsync($"/lol-game-data/assets/v1/champions/{championId}.json", BudgetKind.Asset, cancellationToken: ct)
            .ConfigureAwait(false);

        var ownedIds = new HashSet<int>();
        try
        {
            string inventoryJson = await lcu
                .GetJsonAsync("/lol-inventory/v2/inventory/CHAMPION_SKIN", BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
            ParseOwnedSkinIds(inventoryJson, ownedIds);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Inventory endpoint may be unavailable during early startup; base skin still resolves as owned.
        }

        return ParseChampionSkins(championJson, ownedIds, championId);
    }

    internal static IReadOnlyList<ChampionSkinEntry> ParseChampionSkins(
        string championJson,
        IReadOnlySet<int> ownedSkinIds,
        int championId)
    {
        if (string.IsNullOrWhiteSpace(championJson)) return [];

        try
        {
            using var doc = JsonDocument.Parse(championJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("skins", out JsonElement skinsEl) ||
                skinsEl.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var list = new List<ChampionSkinEntry>();
            int baseSkinId = championId * 1000;
            foreach (JsonElement skin in skinsEl.EnumerateArray())
            {
                if (skin.ValueKind != JsonValueKind.Object) continue;
                int skinId = GetInt32(skin, "id");
                if (skinId <= 0) continue;

                string name = GetString(skin, "name");
                bool isBase = GetBool(skin, "isBase") || skinId == baseSkinId;
                string splash = GetString(skin, "splashPath");
                if (splash.Length == 0) splash = GetString(skin, "uncenteredSplashPath");
                if (splash.Length == 0) splash = GetString(skin, "tilePath");
                string rarity = GetString(skin, "rarity");
                bool owned = isBase || ownedSkinIds.Contains(skinId);

                list.Add(new ChampionSkinEntry(skinId, championId, name, splash, isBase, owned, rarity));
            }

            return list;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static void ParseOwnedSkinIds(string inventoryJson, HashSet<int> target)
    {
        if (string.IsNullOrWhiteSpace(inventoryJson)) return;
        try
        {
            using var doc = JsonDocument.Parse(inventoryJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int numId) && numId > 0)
                {
                    target.Add(numId);
                    continue;
                }

                if (item.ValueKind != JsonValueKind.Object) continue;
                int itemId = GetInt32(item, "itemId");
                if (itemId <= 0) continue;

                bool hasOwned = item.TryGetProperty("owned", out JsonElement ownedProp);
                if (!hasOwned || ownedProp.ValueKind == JsonValueKind.True)
                    target.Add(itemId);
            }
        }
        catch (JsonException)
        {
        }
    }

    public static async Task<ClientActionResult> SetProfileBackgroundAsync(
        LcuHttpClient lcu,
        int skinId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lcu);
        if (skinId <= 0)
            return new ClientActionResult(false, "请选择有效的皮肤背景 ID");

        string body = BuildProfileBackgroundPayload(skinId);
        try
        {
            await lcu.PostJsonAsync("/lol-summoner/v1/current-summoner/summoner-profile", body, BudgetKind.Action, cancellationToken: ct)
                .ConfigureAwait(false);
            return new ClientActionResult(true, "已更新生涯背景皮肤", $"skinId={skinId}");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ClientActionResult(false, FormatLcuError("设置生涯背景失败", ex));
        }
    }

    internal static string BuildProfileBackgroundPayload(int skinId) =>
        WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("key", "backgroundSkinId");
            w.WriteNumber("value", skinId);
            w.WriteEndObject();
        });

    public static async Task<ChatPresenceState?> GetMyPresenceAsync(
        LcuHttpClient lcu,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lcu);
        try
        {
            string json = await lcu.GetJsonAsync("/lol-chat/v1/me", BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
            return ParsePresence(json);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal static ChatPresenceState? ParsePresence(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            string availability = GetString(root, "availability");
            if (availability.Length == 0) availability = "chat";
            string statusMessage = GetString(root, "statusMessage");

            string? rankedTier = null;
            string? rankedDivision = null;
            if (root.TryGetProperty("lol", out JsonElement lol) && lol.ValueKind == JsonValueKind.Object)
            {
                rankedTier = NullIfEmpty(GetString(lol, "rankedLeagueTier"));
                rankedDivision = NullIfEmpty(GetString(lol, "rankedLeagueDivision"));
            }

            return new ChatPresenceState(availability, statusMessage, rankedTier, rankedDivision);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static async Task<ClientActionResult> UpdateMyPresenceAsync(
        LcuHttpClient lcu,
        ChatPresenceState state,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lcu);
        ArgumentNullException.ThrowIfNull(state);

        string body = BuildPresencePayload(state);
        try
        {
            await lcu.PutJsonAsync("/lol-chat/v1/me", body, BudgetKind.Action, cancellationToken: ct)
                .ConfigureAwait(false);
            return new ClientActionResult(true, "已更新在线状态与签名");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ClientActionResult(false, FormatLcuError("更新在线状态失败", ex));
        }
    }

    internal static string BuildPresencePayload(ChatPresenceState state)
    {
        string availability = string.IsNullOrWhiteSpace(state.Availability)
            ? "chat"
            : state.Availability.Trim().ToLowerInvariant();
        if (!ValidAvailabilities.Contains(availability))
            availability = "chat";

        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("availability", availability);
            w.WriteString("statusMessage", state.StatusMessage ?? "");
            if (state.RankedTier is not null || state.RankedDivision is not null)
            {
                w.WriteStartObject("lol");
                w.WriteString("rankedLeagueQueue", "RANKED_SOLO_5x5");
                if (state.RankedTier is not null)
                    w.WriteString("rankedLeagueTier", state.RankedTier);
                if (state.RankedDivision is not null)
                    w.WriteString("rankedLeagueDivision", state.RankedDivision);
                w.WriteEndObject();
            }
            w.WriteEndObject();
        });
    }

    public static async Task<ClientActionResult> CustomizeProfileAsync(
        LcuHttpClient lcu,
        ProfileCustomizeRequest req,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lcu);
        ArgumentNullException.ThrowIfNull(req);

        var applied = new List<string>();
        var errors = new List<string>();

        if (req.BackgroundSkinId is > 0)
        {
            ClientActionResult bg = await SetProfileBackgroundAsync(lcu, req.BackgroundSkinId.Value, ct)
                .ConfigureAwait(false);
            if (bg.Ok) applied.Add("生涯背景");
            else errors.Add(bg.Message);
        }

        if (req.ProfileIconId is > 0)
        {
            string iconBody = BuildProfileIconPayload(req.ProfileIconId.Value);
            try
            {
                await lcu.PutJsonAsync("/lol-summoner/v1/current-summoner/icon", iconBody, BudgetKind.Action, cancellationToken: ct)
                    .ConfigureAwait(false);
                applied.Add("召唤师头像");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { errors.Add(FormatLcuError("修改头像失败", ex)); }
        }

        if (req.ClearChallengeTokens || req.ChallengeIds is not null || req.TitleId is not null)
        {
            string? bannerAccent = null;
            try
            {
                string meJson = await lcu.GetJsonAsync("/lol-chat/v1/me", BudgetKind.Lcu, cancellationToken: ct)
                    .ConfigureAwait(false);
                bannerAccent = ExtractBannerAccent(meJson);
            }
            catch (OperationCanceledException) { throw; }
            catch { }

            string prefBody = BuildChallengePreferencesPayload(req, bannerAccent);
            try
            {
                await lcu.PostJsonAsync("/lol-challenges/v1/update-player-preferences", prefBody, BudgetKind.Action, cancellationToken: ct)
                    .ConfigureAwait(false);
                applied.Add(req.ClearChallengeTokens ? "已清空勋章/称号" : "勋章与称号");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { errors.Add(FormatLcuError("更新勋章/称号失败", ex)); }
        }

        if (req.RankedTier is not null || req.RankedDivision is not null)
        {
            string rankBody = BuildRankedDisplayPayload(req.RankedTier, req.RankedDivision);
            try
            {
                await lcu.PutJsonAsync("/lol-chat/v1/me", rankBody, BudgetKind.Action, cancellationToken: ct)
                    .ConfigureAwait(false);
                applied.Add("段位展示");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { errors.Add(FormatLcuError("修改段位展示失败", ex)); }
        }

        if (applied.Count == 0 && errors.Count == 0)
            return new ClientActionResult(false, "未指定任何资料修改项");

        if (errors.Count == 0)
            return new ClientActionResult(true, $"资料已更新：{string.Join("、", applied)}");

        if (applied.Count == 0)
            return new ClientActionResult(false, errors[0], string.Join("；", errors));

        return new ClientActionResult(false, $"部分更新成功（{string.Join("、", applied)}），但有失败项", string.Join("；", errors));
    }

    internal static string BuildProfileIconPayload(int iconId) =>
        WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("profileIconId", iconId);
            w.WriteEndObject();
        });

    internal static string BuildChallengePreferencesPayload(ProfileCustomizeRequest req, string? bannerAccent = null) =>
        WriteJson(w =>
        {
            w.WriteStartObject();
            if (req.ClearChallengeTokens)
            {
                w.WriteStartArray("challengeIds");
                w.WriteEndArray();
                w.WriteString("title", req.TitleId ?? "");
            }
            else
            {
                if (req.ChallengeIds is not null)
                {
                    w.WriteStartArray("challengeIds");
                    foreach (long id in req.ChallengeIds)
                        w.WriteNumberValue(id);
                    w.WriteEndArray();
                }

                if (req.TitleId is not null)
                    w.WriteString("title", req.TitleId);
            }

            if (!string.IsNullOrWhiteSpace(bannerAccent))
                w.WriteString("bannerAccent", bannerAccent);
            w.WriteEndObject();
        });

    internal static string BuildRankedDisplayPayload(string? rankedTier, string? rankedDivision) =>
        WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteStartObject("lol");
            w.WriteString("rankedLeagueQueue", "RANKED_SOLO_5x5");
            if (rankedTier is not null)
                w.WriteString("rankedLeagueTier", rankedTier);
            if (rankedDivision is not null)
                w.WriteString("rankedLeagueDivision", rankedDivision);
            w.WriteEndObject();
            w.WriteEndObject();
        });

    public static async Task<ClientActionResult> ApplyRunePageAsync(
        LcuHttpClient lcu,
        BuildRuneSet runes,
        string championName,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lcu);
        ArgumentNullException.ThrowIfNull(runes);

        int[] selectedPerkIds = BuildSelectedPerkIds(runes);
        if (runes.PrimaryStyleId <= 0 || runes.SubStyleId <= 0 || selectedPerkIds.Length == 0)
            return new ClientActionResult(false, "符文数据不完整，无法写入客户端");

        string pageName = BuildRunePageName(championName);
        string pagesJson;
        try
        {
            pagesJson = await lcu.GetJsonAsync("/lol-perks/v1/pages", BudgetKind.Action, cancellationToken: ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new ClientActionResult(false, FormatLcuError("读取符文页列表失败", ex));
        }

        long? ownedPageId = FindExistingManagedPageId(pagesJson);
        int? preferredOrder = null;
        if (ownedPageId is > 0)
        {
            preferredOrder = SelectOrderForPage(pagesJson, ownedPageId.Value);
            try
            {
                await lcu.DeleteAsync($"/lol-perks/v1/pages/{ownedPageId.Value}", BudgetKind.Action, cancellationToken: ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                // Proceed to POST; fallback handler below catches page-limit rejection.
            }
        }

        string body = BuildRunePagePayload(pageName, runes, selectedPerkIds, preferredOrder);
        try
        {
            await lcu.PostJsonAsync("/lol-perks/v1/pages", body, BudgetKind.Action, cancellationToken: ct)
                .ConfigureAwait(false);
            return new ClientActionResult(true, $"已应用符文页：{pageName}");
        }
        catch (LcuHttpException ex) when (IsMaxPagesReached(ex))
        {
            long? victimId = SelectLastEditableDeletablePage(pagesJson, excludePageId: ownedPageId, out int? victimOrder);
            if (victimId is null or <= 0)
                return new ClientActionResult(false, "符文页已满，且未找到可删除的常规可编辑符文页");

            try
            {
                await lcu.DeleteAsync($"/lol-perks/v1/pages/{victimId.Value}", BudgetKind.Action, cancellationToken: ct)
                    .ConfigureAwait(false);
                string retryBody = BuildRunePagePayload(pageName, runes, selectedPerkIds, victimOrder);
                await lcu.PostJsonAsync("/lol-perks/v1/pages", retryBody, BudgetKind.Action, cancellationToken: ct)
                    .ConfigureAwait(false);
                return new ClientActionResult(true, $"已替换末页并应用符文页：{pageName}", $"replacedPageId={victimId.Value}");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception retryEx)
            {
                return new ClientActionResult(false, FormatLcuError("应用符文页失败", retryEx));
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new ClientActionResult(false, FormatLcuError("应用符文页失败", ex));
        }
    }

    public static string BuildRunePageName(string? championName)
    {
        string trimmed = string.IsNullOrWhiteSpace(championName) ? "自定义" : championName.Trim();
        return $"{RunePagePrefix}{trimmed}";
    }

    public static int[] BuildSelectedPerkIds(BuildRuneSet runes) =>
        [.. runes.PrimaryPerkIds, .. runes.SubPerkIds, .. runes.StatShardIds];

    internal static string BuildRunePagePayload(
        string pageName,
        BuildRuneSet runes,
        IReadOnlyList<int> selectedPerkIds,
        int? order = null) =>
        WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("name", pageName);
            if (order.HasValue)
                w.WriteNumber("order", order.Value);
            w.WriteBoolean("isTemporary", false);
            w.WriteNumber("primaryStyleId", runes.PrimaryStyleId);
            w.WriteNumber("subStyleId", runes.SubStyleId);
            w.WriteStartArray("selectedPerkIds");
            foreach (int perkId in selectedPerkIds)
                w.WriteNumberValue(perkId);
            w.WriteEndArray();
            w.WriteBoolean("current", true);
            w.WriteEndObject();
        });

    internal static long? SelectLastEditableDeletablePage(string pagesJson, long? excludePageId, out int? order)
    {
        order = null;
        if (string.IsNullOrWhiteSpace(pagesJson)) return null;

        try
        {
            using var doc = JsonDocument.Parse(pagesJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

            long? bestId = null;
            int? bestOrder = null;
            bool bestHasOrder = false;

            foreach (JsonElement page in doc.RootElement.EnumerateArray())
            {
                if (page.ValueKind != JsonValueKind.Object) continue;
                long id = GetInt64(page, "id");
                if (id <= 0 || (excludePageId.HasValue && id == excludePageId.Value)) continue;

                // Strictly ignore read-only presets, non-deletable pages, and temporary pages.
                if (!GetBool(page, "isEditable")) continue;
                if (!GetBool(page, "isDeletable")) continue;
                if (GetBool(page, "isTemporary")) continue;

                int pageOrder = int.MinValue;
                bool hasOrder = page.TryGetProperty("order", out JsonElement orderEl) &&
                                orderEl.ValueKind == JsonValueKind.Number &&
                                orderEl.TryGetInt32(out pageOrder);
                int candidateOrder = hasOrder ? pageOrder : int.MinValue;

                if (bestId is null ||
                    (hasOrder && !bestHasOrder) ||
                    (hasOrder == bestHasOrder && candidateOrder >= (bestOrder ?? int.MinValue)))
                {
                    bestId = id;
                    bestOrder = hasOrder ? candidateOrder : null;
                    bestHasOrder = hasOrder;
                }
            }

            order = bestOrder;
            return bestId;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static long? FindExistingManagedPageId(string pagesJson)
    {
        if (string.IsNullOrWhiteSpace(pagesJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(pagesJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            foreach (JsonElement page in doc.RootElement.EnumerateArray())
            {
                if (page.ValueKind != JsonValueKind.Object) continue;
                if (!GetBool(page, "isEditable") || !GetBool(page, "isDeletable") || GetBool(page, "isTemporary"))
                    continue;
                string name = GetString(page, "name");
                if (name.StartsWith(RunePagePrefix, StringComparison.Ordinal))
                {
                    long id = GetInt64(page, "id");
                    if (id > 0) return id;
                }
            }
        }
        catch (JsonException)
        {
        }
        return null;
    }

    public static async Task<ClientActionResult> ApplySummonerSpellsAsync(
        LcuHttpClient lcu,
        int spell1Id,
        int spell2Id,
        bool flashOnD,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lcu);
        if (spell1Id <= 0 || spell2Id <= 0 || spell1Id == spell2Id)
            return new ClientActionResult(false, "召唤师技能配置无效");

        (int s1, int s2) = NormalizeSpellSlots(spell1Id, spell2Id, flashOnD);
        string body = BuildSummonerSpellsPayload(s1, s2);
        try
        {
            await lcu.PatchJsonAsync("/lol-champ-select/v1/session/my-selection", body, BudgetKind.Action, cancellationToken: ct)
                .ConfigureAwait(false);
            string slotHint = s1 == DomainConstants.FlashSpellId ? "闪现在 D" : s2 == DomainConstants.FlashSpellId ? "闪现在 F" : "已按顺序写入";
            return new ClientActionResult(true, $"已应用召唤师技能（{slotHint}）", $"spell1Id={s1},spell2Id={s2}");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new ClientActionResult(false, FormatLcuError("应用召唤师技能失败", ex));
        }
    }

    public static (int Spell1Id, int Spell2Id) NormalizeSpellSlots(int spell1Id, int spell2Id, bool flashOnD)
    {
        if (spell1Id == DomainConstants.FlashSpellId || spell2Id == DomainConstants.FlashSpellId)
        {
            int other = spell1Id == DomainConstants.FlashSpellId ? spell2Id : spell1Id;
            return flashOnD
                ? (DomainConstants.FlashSpellId, other)
                : (other, DomainConstants.FlashSpellId);
        }

        return (spell1Id, spell2Id);
    }

    internal static string BuildSummonerSpellsPayload(int spell1Id, int spell2Id) =>
        WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("spell1Id", spell1Id);
            w.WriteNumber("spell2Id", spell2Id);
            w.WriteEndObject();
        });

    private static int? SelectOrderForPage(string pagesJson, long pageId)
    {
        try
        {
            using var doc = JsonDocument.Parse(pagesJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            foreach (JsonElement page in doc.RootElement.EnumerateArray())
            {
                if (page.ValueKind == JsonValueKind.Object && GetInt64(page, "id") == pageId &&
                    page.TryGetProperty("order", out JsonElement orderEl) &&
                    orderEl.ValueKind == JsonValueKind.Number && orderEl.TryGetInt32(out int o))
                {
                    return o;
                }
            }
        }
        catch (JsonException)
        {
        }
        return null;
    }

    private static bool IsMaxPagesReached(LcuHttpException ex)
    {
        if (ex.StatusCode is not System.Net.HttpStatusCode.BadRequest)
            return false;
        string body = ex.ResponseBody ?? "";
        return body.Contains("Max pages", StringComparison.OrdinalIgnoreCase) ||
               body.Contains("MAX_PAGES", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ExtractBannerAccent(string meJson)
    {
        if (string.IsNullOrWhiteSpace(meJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(meJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("lol", out JsonElement lol) &&
                lol.ValueKind == JsonValueKind.Object)
            {
                return NullIfEmpty(GetString(lol, "bannerIdSelected"));
            }
        }
        catch (JsonException)
        {
        }
        return null;
    }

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

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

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

    private static long GetInt64(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out JsonElement p) &&
        p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out long v)
            ? v
            : 0;
}

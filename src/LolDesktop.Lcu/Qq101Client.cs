using System.Globalization;
using System.Text.Json;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Serialization;
using LolDesktop.Core.Storage;

namespace LolDesktop.Lcu;

/// <summary>
/// Read-only client for CN official <c>mlol.qt.qq.com</c> (101.qq.com) Rift strategy and
/// ARAM Mayhem (海克斯大乱斗) endpoints, with NativeAOT-safe parsing and SQLite caching.
/// </summary>
public sealed class Qq101Client
{
    public const string BaseUrl = "https://mlol.qt.qq.com";
    public const string VersionListPath = "/go/database/versionlist?zone=lol&from=h5";
    public const string RiftApiPath = "/go/battle_info/odp_proxy/lol_101strategy";
    public const string MayhemApiPath = "/go/battle_info/odp_proxy";
    public const int DefaultTier = 26;
    public const int MinSampleGames = 200;
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromHours(2);
    public static readonly TimeSpan PatchCacheTtl = TimeSpan.FromMinutes(30);

    private const string PatchCacheKey = "qq101:patches:latest";

    private static readonly Dictionary<string, int> RuneStyleByCode = new(StringComparer.OrdinalIgnoreCase)
    {
        ["jm"] = 8000,
        ["zz"] = 8100,
        ["zj"] = 8100,
        ["ws"] = 8200,
        ["qd"] = 8300,
        ["jj"] = 8400
    };

    // QQ101 keystone catalog (LeagueAkari protocol.ts); IDs are not strictly style ranges (e.g., 9923, 8992).
    private static readonly Dictionary<int, int> KeystoneStyles = new()
    {
        [8005] = 8000,
        [8008] = 8000,
        [8021] = 8000,
        [8010] = 8000,
        [8112] = 8100,
        [8124] = 8100,
        [8128] = 8100,
        [9923] = 8100,
        [8214] = 8200,
        [8229] = 8200,
        [8230] = 8200,
        [8992] = 8200,
        [8437] = 8400,
        [8439] = 8400,
        [8465] = 8400,
        [8351] = 8300,
        [8360] = 8300,
        [8369] = 8300
    };

    private static readonly string[] AbilityKeys = ["", "Q", "W", "E", "R"];

    private readonly LcuHttpClient _http;
    private readonly LolDatabase? _database;
    private readonly SemaphoreSlim _requestGate = new(4, 4);
    private string? _cachedPatch;
    private long _cachedPatchExpiresAtMs;

    public Qq101Client(LcuHttpClient http, LolDatabase? database = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _database = database;
    }

    public static string NormalizeRiftPosition(string? position) =>
        (position ?? "").Trim().ToLowerInvariant() switch
        {
            "top" => "TOP",
            "jungle" or "jg" => "JUNGLE",
            "mid" or "middle" => "MIDDLE",
            "adc" or "bot" or "bottom" => "BOTTOM",
            "sup" or "support" or "utility" => "SUPPORT",
            _ => "MIDDLE"
        };

    /// <summary>Fetches and caches a CN official Rift strategy guide (<c>Source = "qq101"</c>, <c>Mode = "ranked"</c>).</summary>
    public async Task<ChampionBuildGuide?> GetRiftGuideAsync(
        int championId,
        string? position,
        IReadOnlyDictionary<int, string>? champNames = null,
        CancellationToken ct = default)
    {
        if (championId <= 0) return null;
        string normPos = NormalizeRiftPosition(position);
        string cacheKey = $"qq101:rift:{championId}:{normPos}";

        ChampionBuildGuide? fresh = ReadCachedGuide(cacheKey, (long)DefaultCacheTtl.TotalSeconds);
        if (fresh is not null)
            return fresh;

        try
        {
            string? patch = await ResolveLatestPatchAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(patch))
                return ReadCachedGuide(cacheKey, maxAgeSeconds: null);

            string q = $"itier={DefaultTier}&version_id={Uri.EscapeDataString(patch)}&lane={normPos}&championid={championId}";
            Task<string?> runesTask = TryFetchEnvelopeAsync($"{BaseUrl}{RiftApiPath}_runeinfo?{q}", ct);
            Task<string?> buildTask = TryFetchEnvelopeAsync($"{BaseUrl}{RiftApiPath}_build?{q}", ct);
            Task<string?> skillsTask = TryFetchEnvelopeAsync($"{BaseUrl}{RiftApiPath}_skill_point?{q}", ct);
            Task<string?> spellsTask = TryFetchEnvelopeAsync($"{BaseUrl}{RiftApiPath}_skill?{q}", ct);
            Task<string?> partnersTask = TryFetchEnvelopeAsync($"{BaseUrl}{RiftApiPath}_partner?{q}", ct);
            Task<string?> matchupsTask = TryFetchEnvelopeAsync($"{BaseUrl}{RiftApiPath}_confront?{q}", ct);
            Task<string?> lanesTask = TryFetchEnvelopeAsync(
                $"{BaseUrl}{RiftApiPath}_newlane?itier={DefaultTier}&version_id={Uri.EscapeDataString(patch)}&championid={championId}", ct);

            await Task.WhenAll(runesTask, buildTask, skillsTask, spellsTask, partnersTask, matchupsTask, lanesTask)
                .ConfigureAwait(false);

            ChampionBuildGuide? parsed = ParseRiftGuide(
                championId,
                normPos,
                patch,
                runesTask.Result,
                buildTask.Result,
                skillsTask.Result,
                spellsTask.Result,
                partnersTask.Result,
                matchupsTask.Result,
                lanesTask.Result,
                champNames);

            if (parsed is not null)
            {
                WriteCachedGuide(cacheKey, parsed);
                return parsed;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Fall through to stale cache.
        }

        return ReadCachedGuide(cacheKey, maxAgeSeconds: null);
    }

    /// <summary>Fetches and caches an ARAM Mayhem (海克斯大乱斗) champion guide (<c>Source = "qq101"</c>, <c>Mode = "mayhem"</c>).</summary>
    public async Task<ChampionBuildGuide?> GetMayhemGuideAsync(
        int championId,
        IReadOnlyDictionary<int, string>? champNames = null,
        CancellationToken ct = default)
    {
        if (championId <= 0) return null;
        string cacheKey = $"qq101:mayhem:{championId}";

        ChampionBuildGuide? fresh = ReadCachedGuide(cacheKey, (long)DefaultCacheTtl.TotalSeconds);
        if (fresh is not null)
            return fresh;

        try
        {
            string? patch = await ResolveLatestPatchAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(patch))
                return ReadCachedGuide(cacheKey, maxAgeSeconds: null);

            string p = Uri.EscapeDataString(patch);
            Task<string?> overviewTask = TryFetchEnvelopeAsync(
                $"{BaseUrl}{MayhemApiPath}/hex_station_hero_overview?version_id={p}&championid={championId}", ct);
            Task<string?> augmentsTask = TryFetchEnvelopeAsync(
                $"{BaseUrl}{MayhemApiPath}/hex_hero_augment_performance?version_id={p}&championid={championId}&city_id=255&stage=255&rarity=255&gain_filter=255&sort_metric=1&sort_order=2", ct);
            Task<string?> weaponsTask = TryFetchEnvelopeAsync(
                $"{BaseUrl}{MayhemApiPath}/hex_hero_weapon_of_destiny?version_id={p}&championid={championId}", ct);
            Task<string?> combosTask = TryFetchEnvelopeAsync(
                $"{BaseUrl}{MayhemApiPath}/hex_station_hero_shoes_core?version_id={p}&championid={championId}", ct);
            Task<string?> itemsTask = TryFetchEnvelopeAsync(
                $"{BaseUrl}{MayhemApiPath}/hex_station_hero_equip_perf?version_id={p}&championid={championId}&augmentid=255&item_type=0&hide_low_sample=1&sort_metric=1&sort_order=2", ct);
            Task<string?> spellsTask = TryFetchEnvelopeAsync(
                $"{BaseUrl}{MayhemApiPath}/hex_station_hero_summoner_skill?version_id={p}&championid={championId}", ct);
            Task<string?> relationsTask = TryFetchEnvelopeAsync(
                $"{BaseUrl}{MayhemApiPath}/hex_station_hero_relation?version_id={p}&championid={championId}", ct);

            await Task.WhenAll(overviewTask, augmentsTask, weaponsTask, combosTask, itemsTask, spellsTask, relationsTask)
                .ConfigureAwait(false);

            ChampionBuildGuide? parsed = ParseMayhemGuide(
                championId,
                patch,
                overviewTask.Result,
                augmentsTask.Result,
                weaponsTask.Result,
                combosTask.Result,
                itemsTask.Result,
                spellsTask.Result,
                relationsTask.Result,
                champNames);

            if (parsed is not null)
            {
                WriteCachedGuide(cacheKey, parsed);
                return parsed;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Fall through to stale cache.
        }

        return ReadCachedGuide(cacheKey, maxAgeSeconds: null);
    }

    /// <summary>Fetches and caches global ARAM Mayhem augment rankings.</summary>
    public async Task<IReadOnlyList<MayhemAugmentRankItem>> GetMayhemAugmentRankingsAsync(
        IReadOnlyDictionary<int, string>? champNames = null,
        CancellationToken ct = default)
    {
        _ = champNames; // Augment rank endpoint returns augment IDs/stats only.
        const string cacheKey = "qq101:mayhem:augment-rankings";

        IReadOnlyList<MayhemAugmentRankItem>? fresh = ReadCachedRankings(cacheKey, (long)DefaultCacheTtl.TotalSeconds);
        if (fresh is { Count: > 0 })
            return fresh;

        try
        {
            string? patch = await ResolveLatestPatchAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(patch))
                return ReadCachedRankings(cacheKey, maxAgeSeconds: null) ?? [];

            string url = $"{BaseUrl}{MayhemApiPath}/hex_station_augment_rank?version_id={Uri.EscapeDataString(patch)}&rarity=0&sort_metric=1&sort_order=2";
            string? json = await TryFetchEnvelopeAsync(url, ct).ConfigureAwait(false);
            IReadOnlyList<MayhemAugmentRankItem> parsed = ParseMayhemAugmentRankings(json);
            if (parsed.Count > 0)
            {
                WriteCachedRankings(cacheKey, parsed);
                return parsed;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Fall through to stale cache.
        }

        return ReadCachedRankings(cacheKey, maxAgeSeconds: null) ?? [];
    }

    internal async Task<string?> ResolveLatestPatchAsync(CancellationToken ct)
    {
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string? mem = Volatile.Read(ref _cachedPatch);
        if (!string.IsNullOrWhiteSpace(mem) && nowMs < Interlocked.Read(ref _cachedPatchExpiresAtMs))
            return mem;

        string? cached = _database?.Get("cache", PatchCacheKey, (long)PatchCacheTtl.TotalSeconds);
        if (!string.IsNullOrWhiteSpace(cached))
        {
            SetMemoryPatch(cached, nowMs);
            return cached;
        }

        try
        {
            string? json = await TryFetchEnvelopeAsync($"{BaseUrl}{VersionListPath}", ct).ConfigureAwait(false);
            string? patch = ParseLatestPatch(json);
            if (!string.IsNullOrWhiteSpace(patch))
            {
                _database?.Put("cache", PatchCacheKey, patch);
                SetMemoryPatch(patch, nowMs);
                return patch;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Fall through to stale patch cache.
        }

        return _database?.Get("cache", PatchCacheKey);
    }

    private void SetMemoryPatch(string patch, long nowMs)
    {
        Volatile.Write(ref _cachedPatch, patch);
        Interlocked.Exchange(ref _cachedPatchExpiresAtMs, nowMs + (long)PatchCacheTtl.TotalMilliseconds);
    }

    private async Task<string?> TryFetchEnvelopeAsync(string url, CancellationToken ct)
    {
        await _requestGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await _http.GetPublicUrlAsync(url, BudgetKind.Remote, cancellationToken: ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            _requestGate.Release();
        }
    }

    // ---- Pure offline parsers (unit-testable with zero network) ----

    internal static string? ParseLatestPatch(string? envelopeJson)
    {
        if (string.IsNullOrWhiteSpace(envelopeJson)) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(envelopeJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || ReadInt(root, "code") != 0)
                return null;
            if (!root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
                return null;

            string? fallback = null;
            foreach (JsonElement item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string name = ReadString(item, "name").Trim();
                if (name.Length == 0) continue;
                fallback ??= name;
                if (IsMajorMinorPatch(name))
                    return name;
            }

            return fallback;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static ChampionBuildGuide? ParseRiftGuide(
        int championId,
        string position,
        string patch,
        string? runesEnvelopeJson,
        string? buildEnvelopeJson,
        string? skillsEnvelopeJson,
        string? spellsEnvelopeJson,
        string? partnersEnvelopeJson,
        string? matchupsEnvelopeJson,
        string? lanesEnvelopeJson,
        IReadOnlyDictionary<int, string>? champNames = null)
    {
        string normPos = NormalizeRiftPosition(position);

        var runes = ParseRiftRunes(runesEnvelopeJson);
        var (starter, boots, core) = ParseRiftBuild(buildEnvelopeJson);
        var skillOrders = ParseRiftSkillOrders(skillsEnvelopeJson);
        var spells = ParseRiftSpells(spellsEnvelopeJson);
        var synergies = ParseRiftPartners(partnersEnvelopeJson, normPos, champNames);
        var matchups = ParseRiftMatchups(matchupsEnvelopeJson, normPos, champNames);
        var (winRate, pickRate, banRate) = ParseRiftLaneSummary(lanesEnvelopeJson, normPos);

        bool hasAnyData = runes.Count > 0 || starter.Count > 0 || core.Count > 0 || boots.Count > 0 ||
                          spells.Count > 0 || skillOrders.Count > 0 || synergies.Count > 0 || matchups.Count > 0;
        if (!hasAnyData)
            return null;

        int sampleGames = 0;
        foreach (BuildRuneSet r in runes)
            sampleGames += Math.Max(0, r.Games);
        if (sampleGames == 0 && synergies.Count > 0)
            sampleGames = synergies.Max(static s => s.Games);

        if (winRate <= 0 && runes.Count > 0)
            winRate = runes[0].WinRate;

        return new ChampionBuildGuide(
            ChampionId: championId,
            Mode: "ranked",
            Position: normPos,
            Source: "qq101",
            Patch: patch,
            SampleGames: sampleGames,
            WinRate: winRate,
            PickRate: pickRate,
            BanRate: banRate,
            LowSample: sampleGames < MinSampleGames,
            Runes: runes,
            StarterItems: starter,
            CoreItems: core,
            Boots: boots,
            Spells: spells,
            SkillOrders: skillOrders,
            Synergies: synergies,
            Matchups: matchups,
            Augments: [],
            UpdatedAt: DateTimeOffset.UtcNow.ToString("O"));
    }

    internal static ChampionBuildGuide? ParseMayhemGuide(
        int championId,
        string patch,
        string? overviewEnvelopeJson,
        string? augmentsEnvelopeJson,
        string? weaponsEnvelopeJson,
        string? combosEnvelopeJson,
        string? itemsEnvelopeJson,
        string? spellsEnvelopeJson,
        string? relationsEnvelopeJson,
        IReadOnlyDictionary<int, string>? champNames = null)
    {
        var (sampleGames, winRate, pickRate) = ParseMayhemHeroOverview(overviewEnvelopeJson);
        var augments = ParseMayhemHeroAugments(augmentsEnvelopeJson);
        var weapons = ParseMayhemWeapons(weaponsEnvelopeJson);
        var (boots, coreTriples) = ParseMayhemCombos(combosEnvelopeJson);
        var individualItems = ParseMayhemHeroItems(itemsEnvelopeJson);
        var spells = ParseMayhemSpells(spellsEnvelopeJson);
        var (synergies, matchups) = ParseMayhemRelations(relationsEnvelopeJson, champNames);

        var combinedCore = new List<BuildItemPath>(weapons.Count + coreTriples.Count + individualItems.Count);
        combinedCore.AddRange(weapons);
        if (coreTriples.Count > 0)
        {
            combinedCore.AddRange(coreTriples);
        }
        else if (individualItems.Count > 0)
        {
            var bootIds = boots.SelectMany(static b => b.ItemIds).ToHashSet();
            foreach (BuildItemPath item in individualItems)
            {
                if (item.ItemIds.Count == 1 && bootIds.Contains(item.ItemIds[0]))
                    continue;
                combinedCore.Add(item);
                if (combinedCore.Count >= weapons.Count + 10)
                    break;
            }
        }

        bool hasAnyData = augments.Count > 0 || combinedCore.Count > 0 || boots.Count > 0 ||
                          spells.Count > 0 || synergies.Count > 0 || matchups.Count > 0 || sampleGames > 0;
        if (!hasAnyData)
            return null;

        if (sampleGames <= 0 && augments.Count > 0)
            sampleGames = augments.Max(static a => a.Games);

        return new ChampionBuildGuide(
            ChampionId: championId,
            Mode: "mayhem",
            Position: "ALL",
            Source: "qq101",
            Patch: patch,
            SampleGames: sampleGames,
            WinRate: winRate,
            PickRate: pickRate,
            BanRate: 0.0,
            LowSample: sampleGames < MinSampleGames,
            Runes: [],
            StarterItems: [],
            CoreItems: combinedCore,
            Boots: boots,
            Spells: spells,
            SkillOrders: [],
            Synergies: synergies,
            Matchups: matchups,
            Augments: augments,
            UpdatedAt: DateTimeOffset.UtcNow.ToString("O"));
    }

    internal static IReadOnlyList<MayhemAugmentRankItem> ParseMayhemAugmentRankings(string? envelopeJson)
    {
        using JsonDocument? payload = UnwrapPayload(envelopeJson);
        if (payload is null) return [];

        string raw = ReadString(payload.RootElement, "datadetails");
        var list = new List<MayhemAugmentRankItem>();
        foreach (string[] row in SplitRows(raw))
        {
            if (row.Length < 8) continue;
            int id = ParseInt(row[1]);
            if (id <= 0) continue;

            string rarity = MapMayhemRarity(row[2]);
            double winRate = ParseRatio(row[4]);
            double lift = ParseRatio(row[5]);
            double pickRate = ParseRatio(row[6]);
            int games = ParseInt(row[7]);

            list.Add(new MayhemAugmentRankItem(
                AugmentId: id,
                Name: "",
                Rarity: rarity,
                Tier: ComputeAugmentTier(lift),
                Games: games,
                WinRate: winRate,
                PickRate: pickRate,
                TopChampions: []));
        }

        return list;
    }

    private static List<BuildRuneSet> ParseRiftRunes(string? envelopeJson)
    {
        using JsonDocument? payload = UnwrapPayload(envelopeJson);
        if (payload is null) return [];

        string raw = ReadString(payload.RootElement, "rune_top_details");
        var rows = new List<(int Rank, BuildRuneSet Set)>();
        foreach (string[] cols in SplitRows(raw))
        {
            if (cols.Length < 7) continue;
            int rank = ParseInt(cols[0]);
            int keystoneId = ParseInt(cols[1]);
            int primaryStyle = KeystoneStyles.TryGetValue(keystoneId, out int ks) ? ks : 0;
            int subStyle = RuneStyleByCode.TryGetValue(cols[2], out int ss) ? ss : 0;
            int[] ids = ParseIntList(cols[3], ',');
            if (ids.Length < 9 || primaryStyle <= 0 || subStyle <= 0) continue;

            double pickRate = ParseRatio(cols[4]);
            double winRate = ParseRatio(cols[5]);
            int games = ParseInt(cols[6]);

            rows.Add((rank, new BuildRuneSet(
                primaryStyle,
                subStyle,
                ids[..4],
                ids[4..6],
                ids[6..9],
                games,
                winRate,
                pickRate)));
        }

        return rows.OrderBy(static r => r.Rank).Take(4).Select(static r => r.Set).ToList();
    }

    private static (List<BuildItemPath> Starter, List<BuildItemPath> Boots, List<BuildItemPath> Core) ParseRiftBuild(
        string? envelopeJson)
    {
        using JsonDocument? payload = UnwrapPayload(envelopeJson);
        if (payload is null) return ([], [], []);

        JsonElement root = payload.RootElement;
        List<BuildItemPath> starter = ParseRiftItemOptions(ReadString(root, "starting_details"), "starter", 3);
        List<BuildItemPath> boots = ParseRiftItemOptions(ReadString(root, "shoes_details"), "boots", 3);
        List<BuildItemPath> core = ParseRiftItemOptions(ReadString(root, "core_details"), "core", 5);
        return (starter, boots, core);
    }

    private static List<BuildItemPath> ParseRiftItemOptions(string raw, string label, int maxCount)
    {
        var list = new List<(int Rank, BuildItemPath Entry)>();
        foreach (string[] cols in SplitRows(raw))
        {
            if (cols.Length < 4) continue;
            int[] ids = ParseIntList(cols[0], ',');
            if (ids.Length == 0) continue;

            int rank = ParseInt(cols[1]);
            double pickRate = ParseRatio(cols[2]);
            double winRate = ParseRatio(cols[3]);
            list.Add((rank, new BuildItemPath(ids, 0, winRate, pickRate, label)));
        }

        return list.OrderBy(static x => x.Rank).Take(maxCount).Select(static x => x.Entry).ToList();
    }

    private static List<BuildSkillOrder> ParseRiftSkillOrders(string? envelopeJson)
    {
        using JsonDocument? payload = UnwrapPayload(envelopeJson);
        if (payload is null) return [];

        string raw = ReadString(payload.RootElement, "detaildetails");
        if (IsEmptyToken(raw)) return [];

        var list = new List<BuildSkillOrder>();
        foreach (string group in raw.Split('$', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = group.Split('@', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;

            string[] header = parts[0].Split(':');
            if (header.Length < 1) continue;
            string[] priority = ParseAbilityKeys(header[0]);

            for (int i = 1; i < parts.Length; i++)
            {
                string[] cols = parts[i].Split('_');
                if (cols.Length < 3) continue;
                string[] sequence = ParseAbilityKeys(cols[0]);
                if (sequence.Length == 0) continue;

                double pickRate = ParseRatio(cols[1]);
                double winRate = ParseRatio(cols[2]);
                list.Add(new BuildSkillOrder(sequence, priority, 0, winRate, pickRate));
            }
        }

        return list.OrderByDescending(static s => s.PickRate).Take(3).ToList();
    }

    private static List<BuildSpellCombo> ParseRiftSpells(string? envelopeJson)
    {
        using JsonDocument? payload = UnwrapPayload(envelopeJson);
        if (payload is null) return [];

        string raw = ReadString(payload.RootElement, "data_details");
        var list = new List<BuildSpellCombo>();
        foreach (string[] cols in SplitRows(raw))
        {
            if (cols.Length < 4) continue;
            int first = ParseInt(cols[0]);
            int second = ParseInt(cols[1]);
            if (first <= 0 || second <= 0) continue;

            int[] spellIds = second == DomainConstants.FlashSpellId ? [second, first] : [first, second];
            double winRate = ParseRatio(cols[2]);
            double pickRate = ParseRatio(cols[3]);
            list.Add(new BuildSpellCombo(spellIds, 0, winRate, pickRate));
        }

        return list.OrderByDescending(static s => s.PickRate).Take(3).ToList();
    }

    private static List<ChampionPartnerEntry> ParseRiftPartners(
        string? envelopeJson,
        string position,
        IReadOnlyDictionary<int, string>? champNames)
    {
        using JsonDocument? payload = UnwrapPayload(envelopeJson);
        if (payload is null) return [];

        string raw = ReadString(payload.RootElement, "data_details");
        var list = new List<ChampionPartnerEntry>();
        foreach (string[] cols in SplitRows(raw))
        {
            if (cols.Length < 4) continue;
            int cid = ParseInt(cols[1]);
            if (cid <= 0) continue;
            double winRate = ParseRatio(cols[2]);
            int games = ParseInt(cols[3]);
            list.Add(new ChampionPartnerEntry(
                cid,
                ResolveChampionName(cid, champNames),
                position,
                games,
                winRate,
                Math.Round(winRate - 0.5, 6)));
        }

        return list.OrderByDescending(static p => p.WinRate).Take(6).ToList();
    }

    private static List<ChampionMatchupDetail> ParseRiftMatchups(
        string? envelopeJson,
        string position,
        IReadOnlyDictionary<int, string>? champNames)
    {
        using JsonDocument? payload = UnwrapPayload(envelopeJson);
        if (payload is null) return [];

        var list = new List<ChampionMatchupDetail>();
        AppendMatchupSide(ReadString(payload.RootElement, "high_op_details"), position, champNames, list);
        AppendMatchupSide(ReadString(payload.RootElement, "low_op_details"), position, champNames, list);
        return list;
    }

    private static void AppendMatchupSide(
        string raw,
        string position,
        IReadOnlyDictionary<int, string>? champNames,
        List<ChampionMatchupDetail> target)
    {
        foreach (string[] cols in SplitRows(raw))
        {
            if (cols.Length < 4) continue;
            int cid = ParseInt(cols[1]);
            if (cid <= 0) continue;
            double winRate = ParseRatio(cols[2]);
            target.Add(new ChampionMatchupDetail(
                cid,
                ResolveChampionName(cid, champNames),
                position,
                Games: 0,
                WinRate: winRate,
                TwoSidedVerified: false));
        }
    }

    private static (double WinRate, double PickRate, double BanRate) ParseRiftLaneSummary(
        string? envelopeJson,
        string normPos)
    {
        using JsonDocument? payload = UnwrapPayload(envelopeJson);
        if (payload is null) return (0, 0, 0);

        string raw = ReadString(payload.RootElement, "lane_details");
        if (IsEmptyToken(raw)) return (0, 0, 0);

        foreach (string entry in raw.Split('#', StringSplitOptions.RemoveEmptyEntries))
        {
            int sep = entry.IndexOf('：');
            if (sep < 0) sep = entry.IndexOf(':');
            if (sep <= 0 || sep + 1 >= entry.Length) continue;

            string lane = entry[..sep].Trim();
            if (!string.Equals(lane, normPos, StringComparison.OrdinalIgnoreCase))
                continue;

            string[] cols = entry[(sep + 1)..].Split('_');
            if (cols.Length < 3) continue;
            return (ParseRatio(cols[1]), ParseRatio(cols[0]), ParseRatio(cols[2]));
        }

        return (0, 0, 0);
    }

    private static (int SampleGames, double WinRate, double PickRate) ParseMayhemHeroOverview(string? envelopeJson)
    {
        using JsonDocument? payload = UnwrapPayload(envelopeJson);
        if (payload is null) return (0, 0, 0);

        string raw = ReadString(payload.RootElement, "datadetails");
        foreach (string[] cols in SplitRows(raw))
        {
            if (cols.Length < 6) continue;
            double winRate = ParseRatio(cols[2]);
            double pickRate = ParseRatio(cols[4]);
            int games = ParseInt(cols[5]);
            return (games, winRate, pickRate);
        }

        return (0, 0, 0);
    }

    private static List<AugmentRecommendation> ParseMayhemHeroAugments(string? envelopeJson)
    {
        using JsonDocument? payload = UnwrapPayload(envelopeJson);
        if (payload is null) return [];

        string raw = ReadString(payload.RootElement, "data_details");
        var list = new List<(int Rank, AugmentRecommendation Entry)>();
        foreach (string[] cols in SplitRows(raw))
        {
            if (cols.Length < 10) continue;
            int id = ParseInt(cols[1]);
            if (id <= 0) continue;

            int rank = ParseInt(cols[0]);
            string rarity = MapMayhemRarity(cols[2]);
            int games = ParseInt(cols[4]);
            double winRate = ParseRatio(cols[5]);
            double lift = ParseRatio(cols[6]);
            string grade = cols[9].Trim();
            if (grade.Length == 0 || grade == "-1")
                grade = ComputeAugmentTier(lift);

            list.Add((rank, new AugmentRecommendation(
                AugmentId: id,
                Name: "",
                Rarity: rarity,
                Grade: grade,
                Games: games,
                WinRate: winRate,
                PickRate: 0.0,
                Lift: lift)));
        }

        return list.OrderBy(static x => x.Rank).Select(static x => x.Entry).ToList();
    }

    private static List<BuildItemPath> ParseMayhemWeapons(string? envelopeJson)
    {
        using JsonDocument? payload = UnwrapPayload(envelopeJson);
        if (payload is null) return [];

        string raw = ReadString(payload.RootElement, "data_details");
        var list = new List<BuildItemPath>();
        foreach (string[] cols in SplitRows(raw))
        {
            if (cols.Length < 6) continue;
            int itemId = ParseInt(cols[1]);
            if (itemId <= 0) continue;

            int games = ParseInt(cols[2]);
            double winRate = ParseRatio(cols[4]);
            double pickRate = ParseRatio(cols[5]);
            if (pickRate < 0.015) continue;

            list.Add(new BuildItemPath([itemId], games, winRate, pickRate, "weapon"));
        }

        return list.OrderByDescending(static w => w.WinRate).ThenByDescending(static w => w.PickRate).ToList();
    }

    private static (List<BuildItemPath> Boots, List<BuildItemPath> Core) ParseMayhemCombos(string? envelopeJson)
    {
        using JsonDocument? payload = UnwrapPayload(envelopeJson);
        if (payload is null) return ([], []);

        JsonElement root = payload.RootElement;
        List<BuildItemPath> boots = ParseMayhemComboList(ReadString(root, "shoes_details"), "boots");
        List<BuildItemPath> core = ParseMayhemComboList(ReadString(root, "triple_details"), "core");
        return (boots, core);
    }

    private static List<BuildItemPath> ParseMayhemComboList(string raw, string label)
    {
        var list = new List<BuildItemPath>();
        foreach (string[] cols in SplitRows(raw))
        {
            if (cols.Length < 6) continue;
            int[] ids = ParseIntList(cols[0], ',');
            if (ids.Length == 0) continue;

            double winRate = ParseRatio(cols[2]);
            double pickRate = ParseRatio(cols[4]);
            int games = ParseInt(cols[5]);
            if (games < 300 || pickRate < 0.015) continue;

            list.Add(new BuildItemPath(ids, games, winRate, pickRate, label));
        }

        return list
            .OrderByDescending(static r => r.WinRate)
            .ThenByDescending(static r => r.PickRate)
            .Take(10)
            .ToList();
    }

    private static List<BuildItemPath> ParseMayhemHeroItems(string? envelopeJson)
    {
        using JsonDocument? payload = UnwrapPayload(envelopeJson);
        if (payload is null) return [];

        string raw = ReadString(payload.RootElement, "datadetails");
        var list = new List<BuildItemPath>();
        foreach (string[] cols in SplitRows(raw))
        {
            if (cols.Length < 5) continue;
            int itemId = ParseInt(cols[0]);
            if (itemId <= 0) continue;

            double winRate = ParseRatio(cols[1]);
            // With optional fit column and trailing sample label:
            // [id, win%, (fit), pick%, sample, wins, label] -> pick% is ^4, sample is ^3.
            // Without trailing label: [id, win%, pick%, sample, wins] -> pick% is 2, sample is 3.
            double pickRate;
            int games;
            if (cols.Length >= 6 && !IsNumericToken(cols[^1]))
            {
                pickRate = ParseRatio(cols[^4]);
                games = ParseInt(cols[^3]);
            }
            else
            {
                pickRate = ParseRatio(cols[2]);
                games = ParseInt(cols[3]);
            }

            list.Add(new BuildItemPath([itemId], games, winRate, pickRate, "item"));
        }

        return list;
    }

    private static List<BuildSpellCombo> ParseMayhemSpells(string? envelopeJson)
    {
        using JsonDocument? payload = UnwrapPayload(envelopeJson);
        if (payload is null) return [];

        string raw = ReadString(payload.RootElement, "datadetails");
        var list = new List<BuildSpellCombo>();
        foreach (string[] cols in SplitRows(raw))
        {
            if (cols.Length < 6) continue;
            int[] ids = ParseIntList(cols[0], ',');
            if (ids.Length == 0) continue;

            double winRate = ParseRatio(cols[2]);
            double pickRate = ParseRatio(cols[4]);
            int games = ParseInt(cols[5]);
            if (pickRate < 0.01) continue;

            list.Add(new BuildSpellCombo(ids, games, winRate, pickRate));
        }

        return list.Take(6).ToList();
    }

    private static (List<ChampionPartnerEntry> Synergies, List<ChampionMatchupDetail> Matchups) ParseMayhemRelations(
        string? envelopeJson,
        IReadOnlyDictionary<int, string>? champNames)
    {
        using JsonDocument? payload = UnwrapPayload(envelopeJson);
        if (payload is null) return ([], []);

        JsonElement root = payload.RootElement;
        var synergies = new List<ChampionPartnerEntry>();
        foreach (string[] cols in SplitRows(ReadString(root, "ally_details")))
        {
            if (cols.Length < 5) continue;
            int cid = ParseInt(cols[0]);
            if (cid <= 0) continue;
            double winRate = ParseRatio(cols[2]);
            double lift = ParseRatio(cols[3]);
            int games = ParseInt(cols[4]);
            synergies.Add(new ChampionPartnerEntry(cid, ResolveChampionName(cid, champNames), "ALL", games, winRate, lift));
        }

        var matchups = new List<ChampionMatchupDetail>();
        foreach (string field in (ReadOnlySpan<string>)["counter_details", "countered_details"])
        {
            foreach (string[] cols in SplitRows(ReadString(root, field)))
            {
                if (cols.Length < 5) continue;
                int cid = ParseInt(cols[0]);
                if (cid <= 0) continue;
                double winRate = ParseRatio(cols[2]);
                int games = ParseInt(cols[4]);
                matchups.Add(new ChampionMatchupDetail(
                    cid,
                    ResolveChampionName(cid, champNames),
                    "ALL",
                    games,
                    winRate,
                    TwoSidedVerified: false));
            }
        }

        return (synergies, matchups);
    }

    private static JsonDocument? UnwrapPayload(string? envelopeJson)
    {
        if (string.IsNullOrWhiteSpace(envelopeJson)) return null;
        try
        {
            using JsonDocument envelope = JsonDocument.Parse(envelopeJson);
            JsonElement root = envelope.RootElement;
            if (root.ValueKind != JsonValueKind.Object || ReadInt(root, "code") != 0)
                return null;
            if (!root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object)
                return null;
            if (!data.TryGetProperty("result", out JsonElement resultProp))
                return null;

            if (resultProp.ValueKind == JsonValueKind.String)
            {
                string inner = resultProp.GetString() ?? "";
                if (inner.Length == 0) return null;
                return JsonDocument.Parse(inner);
            }

            if (resultProp.ValueKind == JsonValueKind.Object)
                return JsonDocument.Parse(resultProp.GetRawText());

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string MapMayhemRarity(string code) => code.Trim() switch
    {
        "1" => "silver",
        "2" => "gold",
        "3" => "prismatic",
        _ => "unknown"
    };

    internal static string ComputeAugmentTier(double lift) => lift switch
    {
        >= 0.03 => "S",
        >= 0.01 => "A",
        >= -0.01 => "B",
        _ => "C"
    };

    private static string ResolveChampionName(int championId, IReadOnlyDictionary<int, string>? champNames) =>
        champNames is not null && champNames.TryGetValue(championId, out string? name) && !string.IsNullOrWhiteSpace(name)
            ? name
            : $"#{championId}";

    private static IEnumerable<string[]> SplitRows(string? raw)
    {
        if (IsEmptyToken(raw)) yield break;
        foreach (string row in raw!.Split('#', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] cols = row.Split('_');
            if (cols.Length > 0)
                yield return cols;
        }
    }

    private static int[] ParseIntList(string raw, char separator)
    {
        if (IsEmptyToken(raw)) return [];
        string[] parts = raw.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var ids = new int[parts.Length];
        int count = 0;
        foreach (string part in parts)
        {
            if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
                ids[count++] = id;
        }
        return count == ids.Length ? ids : ids[..count];
    }

    private static string[] ParseAbilityKeys(string raw)
    {
        int[] codes = ParseIntList(raw, ',');
        var list = new List<string>(codes.Length);
        foreach (int code in codes)
        {
            if (code >= 1 && code <= 4)
                list.Add(AbilityKeys[code]);
        }
        return [.. list];
    }

    private static bool IsEmptyToken(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.Trim() == "-1";

    private static bool IsNumericToken(string value) =>
        double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d);

    private static bool IsMajorMinorPatch(string name)
    {
        int dot = name.IndexOf('.');
        if (dot <= 0 || dot >= name.Length - 1 || name.IndexOf('.', dot + 1) >= 0)
            return false;
        ReadOnlySpan<char> major = name.AsSpan(0, dot);
        ReadOnlySpan<char> minor = name.AsSpan(dot + 1);
        if (major.Length > 2 || minor.Length > 2) return false;
        foreach (char c in major) if (!char.IsAsciiDigit(c)) return false;
        foreach (char c in minor) if (!char.IsAsciiDigit(c)) return false;
        return true;
    }

    private static double ParseRatio(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0.0;
        if (!double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double pct) || !double.IsFinite(pct))
            return 0.0;
        return Math.Round(pct / 100.0, 8);
    }

    private static int ParseInt(string? raw) =>
        raw is not null && int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : 0;

    private static int ReadInt(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out JsonElement prop)) return 0;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int n)) return n;
        if (prop.ValueKind == JsonValueKind.String &&
            int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int p))
            return p;
        return 0;
    }

    private static string ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? ""
            : "";

    private ChampionBuildGuide? ReadCachedGuide(string key, long? maxAgeSeconds)
    {
        string? raw = _database?.Get("cache", key, maxAgeSeconds);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            return JsonSerializer.Deserialize(raw, LolJsonContext.Default.ChampionBuildGuide);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void WriteCachedGuide(string key, ChampionBuildGuide guide)
    {
        if (_database is null) return;
        string json = JsonSerializer.Serialize(guide, LolJsonContext.Default.ChampionBuildGuide);
        _database.Put("cache", key, json);
    }

    private IReadOnlyList<MayhemAugmentRankItem>? ReadCachedRankings(string key, long? maxAgeSeconds)
    {
        string? raw = _database?.Get("cache", key, maxAgeSeconds);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            return JsonSerializer.Deserialize(raw, LolJsonContext.Default.ListMayhemAugmentRankItem);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void WriteCachedRankings(string key, IReadOnlyList<MayhemAugmentRankItem> items)
    {
        if (_database is null) return;
        var list = items is List<MayhemAugmentRankItem> existing ? existing : [.. items];
        string json = JsonSerializer.Serialize(list, LolJsonContext.Default.ListMayhemAugmentRankItem);
        _database.Put("cache", key, json);
    }
}

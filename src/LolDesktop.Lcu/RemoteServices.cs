using System.Globalization;
using System.Text;
using System.Text.Json;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Champions;
using LolDesktop.Core.Serialization;
using LolDesktop.Core.Storage;

namespace LolDesktop.Lcu;

/// <summary>Result returned by <see cref="OpggClient"/> including provenance metadata.</summary>
public sealed record OpggRankedResult(string Json, string Region, string Tier, string Source, bool IsStale);

/// <summary>Fetches OP.GG ranked champion stats with region/tier whitelists and SQLite caching.</summary>
public sealed partial class OpggClient
{
    public const string DefaultRegion = ChampionStatsScope.FallbackRegion;
    public const string DefaultTier = ChampionStatsScope.FallbackTier;
    public const string AramBalanceUrl = "https://lol-api-champion.op.gg/api/contents/aram-balance";
    public const string AramBalanceCacheKey = "opgg-aram-balance";
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromHours(2);
    public static readonly TimeSpan MatchupCacheTtl = TimeSpan.FromMinutes(30);

    private static readonly HashSet<string> AllowedRegions =
        ChampionStatsScope.Regions.Select(static r => r.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> AllowedTiers =
        ChampionStatsScope.Tiers.Select(static t => t.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private readonly LcuHttpClient _http;
    private readonly LolDatabase? _database;

    public OpggClient(LcuHttpClient http, LolDatabase? database = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _database = database;
    }

    public static string NormalizeRegion(string? region)
    {
        string value = (region ?? "").Trim().ToLowerInvariant();
        return AllowedRegions.Contains(value) ? value : DefaultRegion;
    }

    public static string NormalizeTier(string? tier)
    {
        string value = (tier ?? "").Trim().ToLowerInvariant();
        return AllowedTiers.Contains(value) ? value : DefaultTier;
    }

    public static string BuildCacheKey(string? region, string? tier)
    {
        string normRegion = NormalizeRegion(region);
        string normTier = NormalizeTier(tier);
        return normRegion == DefaultRegion && normTier == DefaultTier
            ? "opgg-ranked-emerald-plus"
            : $"opgg-ranked-{normRegion}-{normTier}";
    }

    public static string BuildUrl(string? region, string? tier)
    {
        string normRegion = NormalizeRegion(region);
        string normTier = NormalizeTier(tier);
        return $"https://lol-api-champion.op.gg/api/{normRegion}/champions/ranked?tier={normTier}";
    }

    public static string NormalizeMode(string? mode) =>
        (mode ?? "").Trim().ToLowerInvariant() switch
        {
            "aram" => "aram",
            "arena" => "arena",
            _ => "ranked"
        };

    public static string? NormalizePosition(string? position) =>
        (position ?? "").Trim().ToLowerInvariant() switch
        {
            "top" => "top",
            "jungle" or "jg" => "jungle",
            "mid" or "middle" => "mid",
            "adc" or "bot" or "bottom" => "adc",
            "support" or "sup" or "utility" => "support",
            _ => null
        };

    public static string BuildModeCacheKey(string? mode, string? region, string? tier)
    {
        string normMode = NormalizeMode(mode);
        if (normMode == "ranked")
            return BuildCacheKey(region, tier);

        string normRegion = NormalizeRegion(region);
        string effectiveTier = normMode == "arena" ? "all" : NormalizeTier(tier);
        return $"opgg-{normMode}-{normRegion}-{effectiveTier}";
    }

    public static string BuildModeUrl(string? mode, string? region, string? tier)
    {
        string normMode = NormalizeMode(mode);
        string normRegion = NormalizeRegion(region);
        string effectiveTier = normMode == "arena" ? "all" : NormalizeTier(tier);
        return $"https://lol-api-champion.op.gg/api/{normRegion}/champions/{normMode}?tier={effectiveTier}";
    }

    public static string? BuildMatchupCacheKey(int championId, string? position, string? region = null, string? tier = null)
    {
        if (championId <= 0) return null;
        string? normPosition = NormalizePosition(position);
        if (normPosition is null) return null;

        string normRegion = NormalizeRegion(region);
        string normTier = NormalizeTier(tier);
        return $"opgg-matchup:{normRegion}:ranked:{normTier}:{normPosition}:{championId}";
    }

    public static string? BuildMatchupUrl(int championId, string? position, string? region = null, string? tier = null)
    {
        if (championId <= 0) return null;
        string? normPosition = NormalizePosition(position);
        if (normPosition is null) return null;

        string normRegion = NormalizeRegion(region);
        string normTier = NormalizeTier(tier);
        return $"https://lol-api-champion.op.gg/api/{normRegion}/champions/ranked/{championId}/{normPosition}/counters?tier={normTier}";
    }

    public Task<OpggRankedResult> GetRankedChampionsAsync(
        string? region = null,
        string? tier = null,
        TimeSpan? cacheTtl = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default) =>
        GetModeChampionsAsync("ranked", region, tier, cacheTtl, forceRefresh, cancellationToken);

    /// <summary>Fetches OP.GG tier list JSON for <c>ranked</c>, <c>aram</c>, or <c>arena</c> (normalizing arena tier to <c>all</c>).</summary>
    public async Task<OpggRankedResult> GetModeChampionsAsync(
        string mode,
        string? region = null,
        string? tier = null,
        TimeSpan? cacheTtl = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        string normMode = NormalizeMode(mode);
        string normRegion = NormalizeRegion(region);
        string effectiveTier = normMode == "arena" ? "all" : NormalizeTier(tier);
        string cacheKey = BuildModeCacheKey(normMode, normRegion, effectiveTier);
        long ttlSeconds = (long)Math.Max(1, (cacheTtl ?? DefaultCacheTtl).TotalSeconds);

        if (!forceRefresh && _database is not null)
        {
            string? fresh = _database.Get("cache", cacheKey, ttlSeconds);
            if (!string.IsNullOrWhiteSpace(fresh))
                return new OpggRankedResult(fresh, normRegion, effectiveTier, "cache", IsStale: false);
        }

        string url = BuildModeUrl(normMode, normRegion, effectiveTier);
        try
        {
            string json = await _http.GetPublicUrlAsync(url, BudgetKind.Remote, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(json))
                _database?.Put("cache", cacheKey, json);
            return new OpggRankedResult(json, normRegion, effectiveTier, "opgg", IsStale: false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            string? stale = _database?.Get("cache", cacheKey);
            if (!string.IsNullOrWhiteSpace(stale))
                return new OpggRankedResult(stale, normRegion, effectiveTier, "cache", IsStale: true);
            throw;
        }
    }

    /// <summary>Fetches and parses OP.GG ARAM balance modifiers (all 9 stats with inverted <c>damage_taken</c> polarity).</summary>
    public async Task<IReadOnlyList<AramBalanceEntry>> GetAramBalanceAsync(
        string? region = null,
        TimeSpan? cacheTtl = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        _ = region; // OP.GG serves global ARAM balance at /api/contents/aram-balance.
        long ttlSeconds = (long)Math.Max(1, (cacheTtl ?? DefaultCacheTtl).TotalSeconds);

        if (!forceRefresh && _database is not null)
        {
            string? fresh = _database.Get("cache", AramBalanceCacheKey, ttlSeconds);
            if (!string.IsNullOrWhiteSpace(fresh) && TryParseAramBalance(fresh, out IReadOnlyList<AramBalanceEntry> cached))
                return cached;
        }

        try
        {
            string json = await _http.GetPublicUrlAsync(AramBalanceUrl, BudgetKind.Remote, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (!TryParseAramBalance(json, out IReadOnlyList<AramBalanceEntry> parsed))
                throw new InvalidDataException("Invalid OP.GG ARAM balance payload.");

            _database?.Put("cache", AramBalanceCacheKey, json);
            return parsed;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            string? stale = _database?.Get("cache", AramBalanceCacheKey);
            if (!string.IsNullOrWhiteSpace(stale) && TryParseAramBalance(stale, out IReadOnlyList<AramBalanceEntry> staleParsed))
                return staleParsed;
            throw;
        }
    }

    /// <summary>
    /// Fetches ranked matchup counters with two-tier fresh/stale same-key 30-minute SQLite caching.
    /// Never falls back across different regions, tiers, positions, or champions.
    /// </summary>
    public async Task<IReadOnlyList<MatchupCounterEntry>> GetMatchupCountersAsync(
        int championId,
        string position,
        string? region = null,
        string? tier = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        string? cacheKey = BuildMatchupCacheKey(championId, position, region, tier);
        string? url = BuildMatchupUrl(championId, position, region, tier);
        if (cacheKey is null || url is null)
            return [];

        long ttlSeconds = (long)MatchupCacheTtl.TotalSeconds;
        if (!forceRefresh && _database is not null)
        {
            string? fresh = _database.Get("cache", cacheKey, ttlSeconds);
            if (!string.IsNullOrWhiteSpace(fresh) &&
                TryParseMatchupCounters(fresh, championId, isStale: false, out IReadOnlyList<MatchupCounterEntry> cached))
            {
                return cached;
            }
        }

        try
        {
            string json = await _http.GetPublicUrlAsync(url, BudgetKind.Remote, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (!TryParseMatchupCounters(json, championId, isStale: false, out IReadOnlyList<MatchupCounterEntry> parsed))
                throw new InvalidDataException("Invalid OP.GG matchup counters payload.");

            _database?.Put("cache", cacheKey, json);
            return parsed;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            string? stale = _database?.Get("cache", cacheKey);
            if (!string.IsNullOrWhiteSpace(stale) &&
                TryParseMatchupCounters(stale, championId, isStale: true, out IReadOnlyList<MatchupCounterEntry> staleParsed))
            {
                return staleParsed;
            }
            throw;
        }
    }

    public static IReadOnlyList<AramBalanceEntry> ParseAramBalance(string json) =>
        TryParseAramBalance(json, out IReadOnlyList<AramBalanceEntry> entries) ? entries : [];

    public static IReadOnlyList<MatchupCounterEntry> ParseMatchupCounters(string json, int championId, bool isStale = false) =>
        TryParseMatchupCounters(json, championId, isStale, out IReadOnlyList<MatchupCounterEntry> entries) ? entries : [];

    private static bool TryParseAramBalance(string? json, out IReadOnlyList<AramBalanceEntry> entries)
    {
        entries = [];
        if (string.IsNullOrWhiteSpace(json)) return false;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("data", out JsonElement data) ||
                data.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var list = new List<AramBalanceEntry>();
            foreach (JsonElement item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                int championId = ReadInt(item, "champion_id");
                if (championId <= 0) continue;

                bool hasBuff = false;
                bool hasNerf = false;

                double? damageDealt = ReadBalanceModifier(item, "damage_dealt", baseline: 100.0, inverted: false, ref hasBuff, ref hasNerf);
                double? damageTaken = ReadBalanceModifier(item, "damage_taken", baseline: 100.0, inverted: true, ref hasBuff, ref hasNerf);
                double? attackSpeed = ReadBalanceModifier(item, "attack_speed", baseline: 100.0, inverted: false, ref hasBuff, ref hasNerf);
                double? abilityHaste = ReadBalanceModifier(item, "cooldown_reduction", baseline: 0.0, inverted: false, ref hasBuff, ref hasNerf, fallbackName: "ability_haste");
                double? healing = ReadBalanceModifier(item, "healing", baseline: 100.0, inverted: false, ref hasBuff, ref hasNerf);
                double? tenacity = ReadBalanceModifier(item, "tenacity", baseline: 0.0, inverted: false, ref hasBuff, ref hasNerf);
                double? shieldAmount = ReadBalanceModifier(item, "shield_amount", baseline: 100.0, inverted: false, ref hasBuff, ref hasNerf);
                double? energyRegen = ReadBalanceModifier(item, "energy_regen", baseline: 100.0, inverted: false, ref hasBuff, ref hasNerf);
                double? areaOfEffectDamage = ReadBalanceModifier(item, "area_of_effect_damage", baseline: 100.0, inverted: false, ref hasBuff, ref hasNerf);

                string overallStatus = (hasBuff, hasNerf) switch
                {
                    (true, true) => "mixed",
                    (true, false) => "buffed",
                    (false, true) => "nerfed",
                    _ => "balanced"
                };

                list.Add(new AramBalanceEntry(
                    championId,
                    overallStatus,
                    damageDealt,
                    damageTaken,
                    attackSpeed,
                    abilityHaste,
                    healing,
                    tenacity,
                    shieldAmount,
                    energyRegen,
                    areaOfEffectDamage));
            }

            entries = list;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static double? ReadBalanceModifier(
        JsonElement obj,
        string name,
        double baseline,
        bool inverted,
        ref bool hasBuff,
        ref bool hasNerf,
        string? fallbackName = null)
    {
        double? raw = ReadOptionalDouble(obj, name);
        if (raw is null && fallbackName is not null)
            raw = ReadOptionalDouble(obj, fallbackName);
        if (raw is not { } value || !double.IsFinite(value))
            return null;

        if (Math.Abs(value - baseline) <= 1e-9)
            return null;

        bool increased = value > baseline;
        bool isBuff = inverted ? !increased : increased;
        if (isBuff) hasBuff = true;
        else hasNerf = true;
        return value;
    }

    private static bool TryParseMatchupCounters(
        string? json,
        int championId,
        bool isStale,
        out IReadOnlyList<MatchupCounterEntry> entries)
    {
        entries = [];
        if (championId <= 0 || string.IsNullOrWhiteSpace(json)) return false;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("data", out JsonElement data) ||
                data.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            string? metaVersion = null;
            if (doc.RootElement.TryGetProperty("meta", out JsonElement meta) &&
                meta.ValueKind == JsonValueKind.Object &&
                meta.TryGetProperty("version", out JsonElement versionProp) &&
                versionProp.ValueKind == JsonValueKind.String)
            {
                metaVersion = versionProp.GetString();
            }

            var list = new List<MatchupCounterEntry>();
            foreach (JsonElement row in data.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) continue;
                if (metaVersion is not null &&
                    row.TryGetProperty("version", out JsonElement rowVersion) &&
                    rowVersion.ValueKind == JsonValueKind.String &&
                    !string.Equals(rowVersion.GetString(), metaVersion, StringComparison.Ordinal))
                {
                    return false;
                }

                int opponentId = ReadInt(row, "champion_id");
                if (opponentId <= 0 || opponentId == championId) continue;

                long play = ReadLong(row, "play");
                long win = ReadLong(row, "win");
                if (play <= 0 || win < 0 || win > play) continue;

                int games = play > int.MaxValue ? int.MaxValue : (int)play;
                double winRate = (double)win / play;
                double laneKillRate = ReadOptionalDouble(row, "lane_kill_rate") ?? 0.0;
                if (!double.IsFinite(laneKillRate) || laneKillRate < 0.0)
                    laneKillRate = 0.0;

                string opponentName = row.TryGetProperty("name", out JsonElement nameProp) &&
                                      nameProp.ValueKind == JsonValueKind.String
                    ? nameProp.GetString() ?? ""
                    : "";

                list.Add(new MatchupCounterEntry(opponentId, opponentName, winRate, laneKillRate, games, isStale));
            }

            entries = list;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static int ReadInt(JsonElement obj, string name)
    {
        long value = ReadLong(obj, name);
        return value is >= int.MinValue and <= int.MaxValue ? (int)value : 0;
    }

    private static long ReadLong(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out JsonElement prop)) return 0;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out long num))
            return num;
        if (prop.ValueKind == JsonValueKind.String &&
            long.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
        {
            return parsed;
        }
        return 0;
    }

    private static double? ReadOptionalDouble(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out JsonElement prop)) return null;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out double num) && double.IsFinite(num))
            return num;
        if (prop.ValueKind == JsonValueKind.String &&
            double.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            double.IsFinite(parsed))
        {
            return parsed;
        }
        return null;
    }
}

/// <summary>Fetches CommunityDragon character bin JSON files for champion ability numeric values.</summary>
public sealed class CDragonClient
{
    public const string CharacterBinBaseUrl = "https://raw.communitydragon.org/latest/game/data/characters";

    private readonly LcuHttpClient _http;
    private readonly LolDatabase? _database;

    public CDragonClient(LcuHttpClient http, LolDatabase? database = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _database = database;
    }

    public static string? BuildCharacterBinUrl(string? alias)
    {
        string? normalized = NormalizeAlias(alias);
        return normalized is null ? null : $"{CharacterBinBaseUrl}/{normalized}/{normalized}.bin.json";
    }

    public async Task<string> GetCharacterBinJsonAsync(
        string alias,
        TimeSpan? cacheTtl = null,
        CancellationToken cancellationToken = default)
    {
        string normalized = NormalizeAlias(alias)
            ?? throw new ArgumentException($"Invalid champion alias '{alias}'.", nameof(alias));

        string cacheKey = $"cdragon-bin:{normalized}";
        if (_database is not null && cacheTtl is { TotalSeconds: > 0 } ttl)
        {
            string? cached = _database.Get("cache", cacheKey, (long)ttl.TotalSeconds);
            if (!string.IsNullOrWhiteSpace(cached))
                return cached;
        }

        string url = $"{CharacterBinBaseUrl}/{normalized}/{normalized}.bin.json";
        string json = await _http.GetPublicUrlAsync(url, BudgetKind.Remote, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(json))
            _database?.Put("cache", cacheKey, json);
        return json;
    }

    private static string? NormalizeAlias(string? alias)
    {
        if (string.IsNullOrWhiteSpace(alias)) return null;
        string value = alias.Trim().ToLowerInvariant();
        foreach (char c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '_')
                return null;
        }

        return value;
    }
}

/// <summary>Fetches and caches the latest markdown announcement from GitHub <c>contents/announcements</c>.</summary>
public sealed class AnnouncementService
{
    public const string CacheKey = "announcements:latest";
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromMinutes(30);

    private static readonly IReadOnlyDictionary<string, string> GitHubHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Accept"] = "application/vnd.github+json"
    };

    private readonly LcuHttpClient _http;
    private readonly LolDatabase? _database;

    public AnnouncementService(LcuHttpClient http, LolDatabase? database = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _database = database;
    }

    public async Task<AnnouncementNotice?> GetLatestAnnouncementAsync(
        bool forceRefresh = false,
        TimeSpan? cacheTtl = null,
        CancellationToken cancellationToken = default)
    {
        long ttlSeconds = (long)Math.Max(1, (cacheTtl ?? DefaultCacheTtl).TotalSeconds);
        if (!forceRefresh)
        {
            AnnouncementNotice? fresh = ReadCached(ttlSeconds);
            if (fresh is not null) return fresh;
        }

        try
        {
            string listJson = await _http.GetPublicUrlAsync(
                    DomainConstants.AnnouncementsUrl,
                    BudgetKind.Remote,
                    headers: GitHubHeaders,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            (string FileName, string DownloadUrl)? selected = PickLatestMarkdownEntry(listJson);
            if (selected is null) return ReadCached(maxAgeSeconds: null);

            string markdown = await _http.GetPublicUrlAsync(
                    selected.Value.DownloadUrl,
                    BudgetKind.Remote,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            AnnouncementNotice notice = BuildNotice(selected.Value.FileName, markdown);
            WriteCached(notice);
            return notice;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return ReadCached(maxAgeSeconds: null);
        }
    }

    /// <summary>Selects the lexicographically largest <c>.md</c> entry (excluding <c>readme.md</c>).</summary>
    public static (string FileName, string DownloadUrl)? PickLatestMarkdownEntry(string contentsJson)
    {
        if (string.IsNullOrWhiteSpace(contentsJson)) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(contentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

            string? bestName = null;
            string? bestUrl = null;

            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string? name = GetString(item, "name");
                string? downloadUrl = GetString(item, "download_url");
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(downloadUrl))
                    continue;
                if (!name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (string.Equals(name, "readme.md", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!downloadUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (bestName is null || StringComparer.Ordinal.Compare(name, bestName) > 0)
                {
                    bestName = name;
                    bestUrl = downloadUrl;
                }
            }

            return bestName is not null && bestUrl is not null ? (bestName, bestUrl) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static AnnouncementNotice BuildNotice(string fileName, string markdown)
    {
        string id = fileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
            ? fileName[..^3]
            : fileName;
        string title = id;
        string body = (markdown ?? "").Trim();

        foreach (string rawLine in body.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                string candidate = line[2..].Trim();
                if (candidate.Length > 0) title = candidate;
            }
            break;
        }

        string publishedAt = ExtractDatePrefix(fileName);
        return new AnnouncementNotice(id, fileName, title, body, publishedAt);
    }

    private static string ExtractDatePrefix(string fileName)
    {
        if (fileName.Length >= 10 &&
            char.IsAsciiDigit(fileName[0]) && char.IsAsciiDigit(fileName[1]) &&
            char.IsAsciiDigit(fileName[2]) && char.IsAsciiDigit(fileName[3]) &&
            fileName[4] == '-' &&
            char.IsAsciiDigit(fileName[5]) && char.IsAsciiDigit(fileName[6]) &&
            fileName[7] == '-' &&
            char.IsAsciiDigit(fileName[8]) && char.IsAsciiDigit(fileName[9]))
        {
            return fileName[..10];
        }

        return "";
    }

    private AnnouncementNotice? ReadCached(long? maxAgeSeconds)
    {
        string? raw = _database?.Get("cache", CacheKey, maxAgeSeconds);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            return JsonSerializer.Deserialize(raw, LolJsonContext.Default.AnnouncementNotice);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void WriteCached(AnnouncementNotice notice)
    {
        if (_database is null) return;
        string json = JsonSerializer.Serialize(notice, LolJsonContext.Default.AnnouncementNotice);
        _database.Put("cache", CacheKey, json);
    }

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
}

/// <summary>Checks GitHub Releases API for newer 3-part SemVer versions of LolDesktop.</summary>
public sealed class UpdateCheckService
{
    public const int MaxReleaseNotesBytes = 1200;

    private static readonly IReadOnlyDictionary<string, string> GitHubHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Accept"] = "application/vnd.github+json"
    };

    private readonly LcuHttpClient _http;

    public UpdateCheckService(LcuHttpClient http)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
    }

    public async Task<ReleaseUpdate?> CheckForUpdateAsync(
        string currentVersion = DomainConstants.AppVersion,
        CancellationToken cancellationToken = default)
    {
        string json = await _http.GetPublicUrlAsync(
                DomainConstants.UpdateCheckUrl,
                BudgetKind.Remote,
                headers: GitHubHeaders,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return ParseReleaseUpdate(json, currentVersion);
    }

    public static ReleaseUpdate? ParseReleaseUpdate(string responseJson, string currentVersion = DomainConstants.AppVersion)
    {
        if (string.IsNullOrWhiteSpace(responseJson)) return null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            string version = StripVersionPrefix(GetString(root, "tag_name"));
            if (version.Length == 0 || CompareVersions(version, currentVersion) <= 0)
                return null;

            string title = GetString(root, "name");
            string publishedAt = GetString(root, "published_at");
            string url = GetString(root, "html_url");
            string notes = TruncateUtf8(GetString(root, "body"), MaxReleaseNotesBytes);

            return new ReleaseUpdate(version, title, publishedAt, url, notes);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Compares two 3-part SemVer strings after stripping any leading <c>v</c>/<c>V</c>.</summary>
    public static int CompareVersions(string? left, string? right)
    {
        ReadOnlySpan<char> leftSpan = StripVersionPrefix(left).AsSpan();
        ReadOnlySpan<char> rightSpan = StripVersionPrefix(right).AsSpan();

        for (int i = 0; i < 3; i++)
        {
            uint leftNum = ParseNextVersionPart(ref leftSpan);
            uint rightNum = ParseNextVersionPart(ref rightSpan);
            if (leftNum > rightNum) return 1;
            if (leftNum < rightNum) return -1;
        }

        return 0;
    }

    /// <summary>Truncates <paramref name="text"/> to at most <paramref name="maxBytes"/> UTF-8 bytes without splitting code points.</summary>
    public static string TruncateUtf8(string? text, int maxBytes = MaxReleaseNotesBytes)
    {
        if (string.IsNullOrEmpty(text) || maxBytes <= 0) return "";

        int byteCount = 0;
        int charLength = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            int nextBytes = byteCount + rune.Utf8SequenceLength;
            if (nextBytes > maxBytes)
                break;
            byteCount = nextBytes;
            charLength += rune.Utf16SequenceLength;
        }

        return charLength == text.Length ? text : text[..charLength];
    }

    private static string StripVersionPrefix(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string trimmed = raw.Trim();
        return trimmed.Length > 0 && trimmed[0] is 'v' or 'V' ? trimmed[1..] : trimmed;
    }

    private static uint ParseNextVersionPart(ref ReadOnlySpan<char> remaining)
    {
        if (remaining.IsEmpty) return 0;

        int dot = remaining.IndexOf('.');
        ReadOnlySpan<char> part = dot >= 0 ? remaining[..dot] : remaining;
        remaining = dot >= 0 ? remaining[(dot + 1)..] : [];

        int digitEnd = 0;
        while (digitEnd < part.Length && char.IsAsciiDigit(part[digitEnd]))
            digitEnd++;

        if (digitEnd == 0) return 0;
        return uint.TryParse(part[..digitEnd], NumberStyles.None, CultureInfo.InvariantCulture, out uint num)
            ? num
            : 0;
    }

    private static string GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? ""
            : "";
}

/// <summary>Fetches and caches Tencent hero_list.js champion aliases and search keywords (strict HTTPS, 24h SQLite cache).</summary>
public sealed class HeroListClient
{
    public const string HeroListUrl = "https://game.gtimg.cn/images/lol/act/img/js/heroList/hero_list.js";
    public const string CacheKey = "gtimg:hero-list";
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromHours(24);

    private static readonly IReadOnlyDictionary<int, (string Alias, IReadOnlyList<string> Keywords)> EmptyResult =
        new Dictionary<int, (string Alias, IReadOnlyList<string> Keywords)>();

    private readonly LcuHttpClient _http;
    private readonly LolDatabase? _database;

    public HeroListClient(LcuHttpClient http, LolDatabase? database = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _database = database;
    }

    public async Task<IReadOnlyDictionary<int, (string Alias, IReadOnlyList<string> Keywords)>> GetHeroListAsync(
        TimeSpan? cacheTtl = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        long ttlSeconds = (long)Math.Max(1, (cacheTtl ?? DefaultCacheTtl).TotalSeconds);
        if (!forceRefresh && _database is not null)
        {
            string? fresh = _database.Get("cache", CacheKey, ttlSeconds);
            if (!string.IsNullOrWhiteSpace(fresh))
            {
                IReadOnlyDictionary<int, (string Alias, IReadOnlyList<string> Keywords)> cached = ParseHeroList(fresh);
                if (cached.Count > 0)
                    return cached;
            }
        }

        try
        {
            string json = await _http.GetPublicUrlAsync(HeroListUrl, BudgetKind.Remote, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            IReadOnlyDictionary<int, (string Alias, IReadOnlyList<string> Keywords)> parsed = ParseHeroList(json);
            if (parsed.Count > 0)
            {
                _database?.Put("cache", CacheKey, json);
                return parsed;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Fall through to stale cache or empty dictionary.
        }

        string? stale = _database?.Get("cache", CacheKey);
        if (!string.IsNullOrWhiteSpace(stale))
        {
            IReadOnlyDictionary<int, (string Alias, IReadOnlyList<string> Keywords)> staleParsed = ParseHeroList(stale);
            if (staleParsed.Count > 0)
                return staleParsed;
        }

        return EmptyResult;
    }

    public static IReadOnlyDictionary<int, (string Alias, IReadOnlyList<string> Keywords)> ParseHeroList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return EmptyResult;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("hero", out JsonElement heroArray) ||
                heroArray.ValueKind != JsonValueKind.Array)
            {
                return EmptyResult;
            }

            var result = new Dictionary<int, (string Alias, IReadOnlyList<string> Keywords)>();
            foreach (JsonElement hero in heroArray.EnumerateArray())
            {
                if (hero.ValueKind != JsonValueKind.Object) continue;
                int heroId = ReadHeroId(hero);
                if (heroId <= 0) continue;

                string alias = hero.TryGetProperty("alias", out JsonElement aliasProp) && aliasProp.ValueKind == JsonValueKind.String
                    ? (aliasProp.GetString() ?? "").Trim()
                    : "";
                string rawKeywords = hero.TryGetProperty("keywords", out JsonElement kwProp) && kwProp.ValueKind == JsonValueKind.String
                    ? kwProp.GetString() ?? ""
                    : "";

                IReadOnlyList<string> keywords = SplitKeywords(rawKeywords);
                result[heroId] = (alias, keywords);
            }

            return result.Count == 0 ? EmptyResult : result;
        }
        catch (JsonException)
        {
            return EmptyResult;
        }
    }

    private static int ReadHeroId(JsonElement hero)
    {
        if (!hero.TryGetProperty("heroId", out JsonElement prop)) return 0;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int id))
            return id;
        if (prop.ValueKind == JsonValueKind.String &&
            int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            return parsed;
        }
        return 0;
    }

    private static string[] SplitKeywords(string rawKeywords)
    {
        if (string.IsNullOrWhiteSpace(rawKeywords)) return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (string part in rawKeywords.Split([',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Length > 0 && seen.Add(part))
                list.Add(part);
        }

        return list.Count == 0 ? [] : [.. list];
    }
}

/// <summary>
/// Thin-client reader for static CN patch-notes JSON feeds (jsDelivr CDN -> GitCode v5 raw API fallback),
/// cached in SQLite for 6 hours with a 21-day freshness guard based on <c>publishedAtEpoch</c>.
/// </summary>
public sealed class CnPatchNotesClient
{
    public const string CacheKey = "cn-patch-notes:latest";
    public const int SupportedSchemaVersion = 1;
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromHours(6);
    public static readonly TimeSpan FreshnessWindow = TimeSpan.FromDays(21);

    public static readonly IReadOnlyList<string> SourceUrls =
    [
        "https://cdn.jsdelivr.net/gh/wnzzer/rank-analysis@main/data/patch-notes/cn-latest.json",
        "https://api.gitcode.com/api/v5/repos/wnzzer/rank-analysis/raw/data%2Fpatch-notes%2Fcn-latest.json?ref=main"
    ];

    private readonly LcuHttpClient _http;
    private readonly LolDatabase? _database;

    public CnPatchNotesClient(LcuHttpClient http, LolDatabase? database = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _database = database;
    }

    public async Task<CnPatchNote?> GetLatestPatchNoteAsync(
        TimeSpan? cacheTtl = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        long ttlSeconds = (long)Math.Max(1, (cacheTtl ?? DefaultCacheTtl).TotalSeconds);
        if (!forceRefresh && _database is not null)
        {
            string? fresh = _database.Get("cache", CacheKey, ttlSeconds);
            if (!string.IsNullOrWhiteSpace(fresh))
            {
                CnPatchNote? cached = ParsePatchNote(fresh);
                if (cached is not null)
                    return cached;
            }
        }

        foreach (string url in SourceUrls)
        {
            try
            {
                string json = await _http.GetPublicUrlAsync(url, BudgetKind.Remote, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                CnPatchNote? parsed = ParsePatchNote(json, fallbackSource: url);
                if (parsed is not null)
                {
                    _database?.Put("cache", CacheKey, json);
                    return parsed;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Try the next HTTPS mirror.
            }
        }

        string? stale = _database?.Get("cache", CacheKey);
        return string.IsNullOrWhiteSpace(stale) ? null : ParsePatchNote(stale);
    }

    /// <summary>Returns true when <paramref name="publishedAtEpoch"/> is within the 21-day freshness window.</summary>
    public static bool IsFresh(long publishedAtEpoch, long? nowSeconds = null)
    {
        if (publishedAtEpoch <= 0) return false;
        long now = nowSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return now > 0 && now - publishedAtEpoch < (long)FreshnessWindow.TotalSeconds;
    }

    public static CnPatchNote? ParsePatchNote(string? json, string? fallbackSource = null, long? nowSeconds = null)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            int schemaVersion = root.TryGetProperty("schemaVersion", out JsonElement schemaProp) &&
                                schemaProp.ValueKind == JsonValueKind.Number &&
                                schemaProp.TryGetInt32(out int sv)
                ? sv
                : 0;
            if (schemaVersion != SupportedSchemaVersion)
                return null;

            string patchLabel = GetString(root, "patchLabel").Trim();
            string title = GetString(root, "title").Trim();
            string docId = GetString(root, "docId").Trim();
            string version = patchLabel.Length > 0 ? patchLabel : (title.Length > 0 ? title : docId);
            if (version.Length == 0) return null;

            string summary = title.Length > 0 ? title : version;

            long publishedAtEpoch = 0;
            if (root.TryGetProperty("publishedAtEpoch", out JsonElement epochProp) &&
                epochProp.ValueKind == JsonValueKind.Number)
            {
                epochProp.TryGetInt64(out publishedAtEpoch);
            }

            string sourceUrl = GetString(root, "sourceUrl").Trim();
            string source = sourceUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? sourceUrl
                : (fallbackSource ?? "cn-patch-notes");

            var highlights = new List<string>();
            if (root.TryGetProperty("champions", out JsonElement champions) && champions.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement champ in champions.EnumerateArray())
                {
                    if (champ.ValueKind != JsonValueKind.Object) continue;
                    string name = GetString(champ, "name").Trim();
                    if (name.Length == 0) continue;

                    string dirLabel = GetString(champ, "direction").Trim().ToLowerInvariant() switch
                    {
                        "buff" => "加强",
                        "nerf" => "削弱",
                        _ => "调整"
                    };

                    string firstLine = "";
                    if (champ.TryGetProperty("lines", out JsonElement lines) && lines.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement line in lines.EnumerateArray())
                        {
                            if (line.ValueKind != JsonValueKind.String) continue;
                            string text = (line.GetString() ?? "").Trim();
                            if (text.Length > 0)
                            {
                                firstLine = text;
                                break;
                            }
                        }
                    }

                    highlights.Add(firstLine.Length > 0 ? $"{name} · {dirLabel}：{firstLine}" : $"{name} · {dirLabel}");
                }
            }

            bool isFresh = IsFresh(publishedAtEpoch, nowSeconds);
            return new CnPatchNote(version, publishedAtEpoch, summary, highlights, isFresh, source);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? ""
            : "";
}

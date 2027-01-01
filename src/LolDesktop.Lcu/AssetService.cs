using System.Text.Json;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Storage;

namespace LolDesktop.Lcu;

/// <summary>
/// Two-tier icon/asset cache (24 MiB FIFO memory budget, 512 KiB max entry, SQLite cache max 2000 rows).
/// Strictly caches ONLY <c>"lcu"</c> responses; CommunityDragon URL fallbacks are returned with
/// <c>Source="cdragon"</c> and are never persisted as permanently resolved.
/// </summary>
public sealed class AssetService : IDisposable
{
    public const int MemoryBudgetBytes = 24 * 1024 * 1024;
    public const int MaxEntryBytes = 512 * 1024;
    public const string LcuAssetPrefix = "/lol-game-data/assets/";
    public const string CommunityDragonAssetBase =
        "https://raw.communitydragon.org/latest/plugins/rcp-be-lol-game-data/global/default";

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private sealed record MemoryEntry(byte[] Bytes, string MimeType, long Generation);

    private readonly LcuHttpClient _http;
    private readonly LolDatabase? _database;
    private readonly Lock _cacheGate = new();
    private readonly Dictionary<string, MemoryEntry> _memoryCache = new(StringComparer.Ordinal);
    private readonly Queue<(string Key, long Generation)> _fifoQueue = new();
    private long _memoryBytes;
    private long _generation;

    private readonly Lock _catalogGate = new();
    private readonly Dictionary<string, Dictionary<long, string>> _iconCatalogs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SemaphoreSlim> _catalogLocks = new(StringComparer.Ordinal)
    {
        ["item"] = new SemaphoreSlim(1, 1),
        ["spell"] = new SemaphoreSlim(1, 1),
        ["perk"] = new SemaphoreSlim(1, 1)
    };
    private bool _disposed;

    public AssetService(LcuHttpClient http, LolDatabase? database = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _database = database;
    }

    public long MemoryCacheBytes
    {
        get
        {
            lock (_cacheGate) return _memoryBytes;
        }
    }

    public int MemoryCacheCount
    {
        get
        {
            lock (_cacheGate) return _memoryCache.Count;
        }
    }

    public static bool IsLcuAssetPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        if (path.Length <= LcuAssetPrefix.Length) return false;
        if (!path.StartsWith(LcuAssetPrefix, StringComparison.Ordinal)) return false;
        if (path.Contains("..", StringComparison.Ordinal)) return false;
        return true;
    }

    public static string? SniffImageMimeType(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return "image/jpeg";
        if (bytes.Length >= PngSignature.Length && bytes[..PngSignature.Length].SequenceEqual(PngSignature))
            return "image/png";

        int headLen = Math.Min(bytes.Length, 256);
        if (headLen >= 4 && IndexOfSvgTag(bytes[..headLen]) >= 0)
            return "image/svg+xml";

        return null;
    }

    private static int IndexOfSvgTag(ReadOnlySpan<byte> span)
    {
        int offset = 0;
        while (offset <= span.Length - 4)
        {
            int lt = span[offset..].IndexOf((byte)'<');
            if (lt < 0) return -1;
            int pos = offset + lt;
            if (pos > span.Length - 4) return -1;
            if ((span[pos + 1] | 0x20) == (byte)'s' &&
                (span[pos + 2] | 0x20) == (byte)'v' &&
                (span[pos + 3] | 0x20) == (byte)'g')
            {
                return pos;
            }
            offset = pos + 1;
        }

        return -1;
    }

    public static string BuildCommunityDragonUrl(string kind, long id)
    {
        string normalized = NormalizeKind(kind);
        string folder = normalized switch
        {
            "champion" => "champion-icons",
            "profile" => "profile-icons",
            "item" => "items",
            "spell" => "summoner-spells",
            "perk" => "perk-images/Styles",
            _ => throw new ArgumentException($"Unsupported asset kind '{kind}'.", nameof(kind))
        };
        string extension = normalized == "profile" ? "jpg" : "png";
        return $"{CommunityDragonAssetBase}/v1/{folder}/{id}.{extension}";
    }

    public static string BuildCommunityDragonPathUrl(string lcuAssetPath)
    {
        string relative = lcuAssetPath.StartsWith(LcuAssetPrefix, StringComparison.Ordinal)
            ? lcuAssetPath[LcuAssetPrefix.Length..]
            : lcuAssetPath.TrimStart('/');
        return $"{CommunityDragonAssetBase}/{relative.ToLowerInvariant()}";
    }

    public async Task<AssetPayload> GetAssetAsync(string kind, long id, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string normalized = NormalizeKind(kind);
        string defaultMime = normalized == "profile" ? "image/jpeg" : "image/png";

        if (id < 0 || !IsSupportedKind(normalized))
            return new AssetPayload(normalized, id, defaultMime, [], null, "cdragon");

        string cacheKey = $"{normalized}:{id}";
        AssetPayload? cached = TryReadCache(cacheKey, normalized, id);
        if (cached is not null)
            return cached;

        if (_http.HasCredentials)
        {
            try
            {
                string? assetPath = await ResolveLcuAssetPathAsync(normalized, id, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(assetPath))
                {
                    byte[] bytes = await _http.GetBytesAsync(assetPath, BudgetKind.Asset, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                    string? mime = SniffImageMimeType(bytes);
                    if (mime is not null)
                    {
                        WriteCacheIfEligible(cacheKey, bytes, mime);
                        return new AssetPayload(normalized, id, mime, bytes, null, "lcu");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is LcuHttpException or HttpRateLimitedException or HttpRequestException or TimeoutException)
            {
                // Fall back to CommunityDragon without persisting the fallback.
            }
        }

        string fallbackUrl = BuildCommunityDragonUrl(normalized, id);
        return new AssetPayload(normalized, id, defaultMime, [], fallbackUrl, "cdragon");
    }

    public async Task<AssetPayload> GetAssetByPathAsync(string path, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsLcuAssetPath(path))
            throw new ArgumentException($"Asset path must start with '{LcuAssetPrefix}' and name a resource.", nameof(path));

        string cacheKey = $"path:{path}";
        AssetPayload? cached = TryReadCache(cacheKey, "path", 0);
        if (cached is not null)
            return cached;

        if (_http.HasCredentials)
        {
            try
            {
                byte[] bytes = await _http.GetBytesAsync(path, BudgetKind.Asset, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                string? mime = SniffImageMimeType(bytes);
                if (mime is not null)
                {
                    WriteCacheIfEligible(cacheKey, bytes, mime);
                    return new AssetPayload("path", 0, mime, bytes, null, "lcu");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is LcuHttpException or HttpRateLimitedException or HttpRequestException or TimeoutException)
            {
                // Fall back to CommunityDragon without persisting the fallback.
            }
        }

        string fallbackUrl = BuildCommunityDragonPathUrl(path);
        return new AssetPayload("path", 0, "image/png", [], fallbackUrl, "cdragon");
    }

    public void ClearMemoryCache()
    {
        lock (_cacheGate)
        {
            _memoryCache.Clear();
            _fifoQueue.Clear();
            _memoryBytes = 0;
        }
    }

    public void ClearCatalogCache()
    {
        lock (_catalogGate)
            _iconCatalogs.Clear();
    }

    private AssetPayload? TryReadCache(string cacheKey, string kind, long id)
    {
        lock (_cacheGate)
        {
            if (_memoryCache.TryGetValue(cacheKey, out MemoryEntry? mem))
                return new AssetPayload(kind, id, mem.MimeType, mem.Bytes, null, "lcu");
        }

        if (_database is not null)
        {
            (byte[] Bytes, string MimeType)? disk = _database.GetAssetDtoBytes(cacheKey);
            if (disk is { } hit && hit.Bytes.Length > 0)
            {
                WriteMemoryCache(cacheKey, hit.Bytes, hit.MimeType);
                return new AssetPayload(kind, id, hit.MimeType, hit.Bytes, null, "lcu");
            }
        }

        return null;
    }

    private void WriteCacheIfEligible(string cacheKey, byte[] bytes, string mimeType)
    {
        // Only LCU responses enter either cache tier, and entries over 512 KiB are never persisted.
        if (bytes.Length == 0 || bytes.Length > MaxEntryBytes) return;
        WriteMemoryCache(cacheKey, bytes, mimeType);
        _database?.SaveAssetDtoBytes(cacheKey, bytes, mimeType);
    }

    private void WriteMemoryCache(string cacheKey, byte[] bytes, string mimeType)
    {
        if (bytes.Length == 0 || bytes.Length > MaxEntryBytes) return;

        lock (_cacheGate)
        {
            if (_memoryCache.TryGetValue(cacheKey, out MemoryEntry? existing))
                _memoryBytes -= existing.Bytes.Length;

            long gen = ++_generation;
            _memoryCache[cacheKey] = new MemoryEntry(bytes, mimeType, gen);
            _fifoQueue.Enqueue((cacheKey, gen));
            _memoryBytes += bytes.Length;

            while (_memoryBytes > MemoryBudgetBytes && _fifoQueue.TryDequeue(out (string Key, long Generation) oldest))
            {
                if (_memoryCache.TryGetValue(oldest.Key, out MemoryEntry? current) && current.Generation == oldest.Generation)
                {
                    _memoryCache.Remove(oldest.Key);
                    _memoryBytes -= current.Bytes.Length;
                }
            }
        }
    }

    private async Task<string?> ResolveLcuAssetPathAsync(string normalizedKind, long id, CancellationToken cancellationToken)
    {
        return normalizedKind switch
        {
            "profile" => $"{LcuAssetPrefix}v1/profile-icons/{id}.jpg",
            "champion" => $"{LcuAssetPrefix}v1/champion-icons/{id}.png",
            "item" or "spell" or "perk" => await ResolveCatalogIconPathAsync(normalizedKind, id, cancellationToken).ConfigureAwait(false),
            _ => null
        };
    }

    private async Task<string?> ResolveCatalogIconPathAsync(string normalizedKind, long id, CancellationToken cancellationToken)
    {
        lock (_catalogGate)
        {
            if (_iconCatalogs.TryGetValue(normalizedKind, out Dictionary<long, string>? cached))
                return cached.GetValueOrDefault(id);
        }

        SemaphoreSlim gate = _catalogLocks[normalizedKind];
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_catalogGate)
            {
                if (_iconCatalogs.TryGetValue(normalizedKind, out Dictionary<long, string>? cached))
                    return cached.GetValueOrDefault(id);
            }

            string endpoint = normalizedKind switch
            {
                "item" => "/lol-game-data/assets/v1/items.json",
                "spell" => "/lol-game-data/assets/v1/summoner-spells.json",
                "perk" => "/lol-game-data/assets/v1/perks.json",
                _ => throw new InvalidOperationException($"Unexpected catalog kind '{normalizedKind}'.")
            };

            byte[] utf8 = await _http.GetBytesAsync(endpoint, BudgetKind.Asset, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            Dictionary<long, string> parsed = ParseIconCatalog(new ReadOnlyMemory<byte>(utf8));
            if (parsed.Count > 0)
            {
                lock (_catalogGate)
                    _iconCatalogs[normalizedKind] = parsed;
            }

            return parsed.GetValueOrDefault(id);
        }
        finally
        {
            gate.Release();
        }
    }

    private static Dictionary<long, string> ParseIconCatalog(ReadOnlyMemory<byte> utf8Json)
    {
        var map = new Dictionary<long, string>();
        if (utf8Json.IsEmpty) return map;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(utf8Json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return map;

            foreach (JsonElement entry in doc.RootElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                if (!entry.TryGetProperty("id", out JsonElement idProp) || !idProp.TryGetInt64(out long id))
                    continue;
                if (!entry.TryGetProperty("iconPath", out JsonElement iconProp) || iconProp.ValueKind != JsonValueKind.String)
                    continue;

                string? iconPath = iconProp.GetString();
                if (!string.IsNullOrEmpty(iconPath) && iconPath.StartsWith('/'))
                    map[id] = iconPath;
            }
        }
        catch (JsonException)
        {
            return new Dictionary<long, string>();
        }

        return map;
    }

    private static string NormalizeKind(string kind) => (kind ?? "").Trim().ToLowerInvariant();

    private static bool IsSupportedKind(string normalized) =>
        normalized is "champion" or "profile" or "item" or "spell" or "perk";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (SemaphoreSlim semaphore in _catalogLocks.Values)
            semaphore.Dispose();
    }
}

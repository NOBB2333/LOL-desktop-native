using System.Text.Json;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Serialization;
using Microsoft.Data.Sqlite;

namespace LolDesktop.Core.Storage;

/// <summary>
/// Scoped SQLite storage mirroring LOL-desktop-native's WAL snapshot model with an added
/// (kind, updated_at) index for O(log N) LRU/retention pruning and NativeAOT JSON serialization.
/// </summary>
public sealed class LolDatabase : IDisposable
{
    public const int DiskAssetCacheMaxRows = 2000;
    public const int DeletedFriendReadLimit = 300;
    public const int BpHistoryLimit = 50;

    private static readonly HashSet<string> UnscopedKinds = new(StringComparer.Ordinal)
    {
        "config", "settings", "cache", "playerTag"
    };

    private readonly SqliteConnection _connection;
    private readonly Lock _gate = new();
    private bool _disposed;

    public string DatabasePath { get; }

    public LolDatabase(string databasePath)
    {
        DatabasePath = databasePath;
        if (databasePath != ":memory:")
        {
            string? dir = Path.GetDirectoryName(databasePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        }

        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        };
        _connection = new SqliteConnection(csb.ToString());
        _connection.Open();
        InitializeSchema();
    }

    private void InitializeSchema()
    {
        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA busy_timeout = 3000;
            CREATE TABLE IF NOT EXISTS snapshots (
              kind TEXT NOT NULL,
              key TEXT NOT NULL,
              value TEXT NOT NULL,
              updated_at INTEGER NOT NULL,
              PRIMARY KEY(kind, key)
            );
            CREATE INDEX IF NOT EXISTS idx_snapshots_kind_updated
              ON snapshots(kind, updated_at DESC);
            """;
        cmd.ExecuteNonQuery();
    }

    public static string NormalizeRegion(string? platformId)
    {
        if (string.IsNullOrWhiteSpace(platformId)) return "";
        string value = platformId.Trim();
        if (value.StartsWith("TENCENT_", StringComparison.OrdinalIgnoreCase))
            value = value["TENCENT_".Length..];
        return value.ToLowerInvariant();
    }

    public static string ResolveKind(string kind, string? region = null, string? ownerPuuid = null)
    {
        if (UnscopedKinds.Contains(kind)) return kind;
        string reg = NormalizeRegion(region);
        string owner = (ownerPuuid ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(reg) || string.IsNullOrEmpty(owner))
            return kind;
        return $"{kind}/{reg}/{owner}";
    }

    public string? Get(string kind, string key, long? maxAgeSeconds = null, long? nowSeconds = null)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using SqliteCommand cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT value, updated_at FROM snapshots WHERE kind = $kind AND key = $key LIMIT 1;";
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$key", key);
            using SqliteDataReader reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            string value = reader.GetString(0);
            long updatedAt = reader.GetInt64(1);
            if (maxAgeSeconds is > 0)
            {
                long now = nowSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (now > 0 && now - updatedAt > maxAgeSeconds.Value)
                    return null;
            }
            return value;
        }
    }

    public (string Value, long UpdatedAt)? GetWithTimestamp(string kind, string key)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using SqliteCommand cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT value, updated_at FROM snapshots WHERE kind = $kind AND key = $key LIMIT 1;";
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$key", key);
            using SqliteDataReader reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            return (reader.GetString(0), reader.GetInt64(1));
        }
    }

    public void Put(string kind, string key, string value, long? updatedAtSeconds = null)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using SqliteCommand cmd = _connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO snapshots(kind, key, value, updated_at)
                VALUES($kind, $key, $value, $updatedAt)
                ON CONFLICT(kind, key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
                """;
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$key", key);
            cmd.Parameters.AddWithValue("$value", value);
            cmd.Parameters.AddWithValue("$updatedAt", updatedAtSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }
    }

    public void Delete(string kind, string key)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using SqliteCommand cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM snapshots WHERE kind = $kind AND key = $key;";
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$key", key);
            cmd.ExecuteNonQuery();
        }
    }

    public void DeleteByPrefix(string kind, string keyPrefix)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using SqliteCommand cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM snapshots WHERE kind = $kind AND key LIKE $prefix ESCAPE '\\';";
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$prefix", EscapeLike(keyPrefix) + "%");
            cmd.ExecuteNonQuery();
        }
    }

    public List<(string Key, string Value, long UpdatedAt)> ListByKind(string kind, int limit = 500)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var list = new List<(string, string, long)>();
            using SqliteCommand cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT key, value, updated_at FROM snapshots
                WHERE kind = $kind
                ORDER BY updated_at DESC
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$limit", Math.Max(1, limit));
            using SqliteDataReader reader = cmd.ExecuteReader();
            while (reader.Read())
                list.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
            return list;
        }
    }

    public int CountByKind(string kind)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using SqliteCommand cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM snapshots WHERE kind = $kind;";
            cmd.Parameters.AddWithValue("$kind", kind);
            return Convert.ToInt32(cmd.ExecuteScalar());
        }
    }

    public void PruneOldestRows(string kind, int maxRows)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using SqliteCommand cmd = _connection.CreateCommand();
            cmd.CommandText = """
                DELETE FROM snapshots
                WHERE kind = $kind AND key NOT IN (
                  SELECT key FROM snapshots WHERE kind = $kind ORDER BY updated_at DESC LIMIT $maxRows
                );
                """;
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$maxRows", Math.Max(0, maxRows));
            cmd.ExecuteNonQuery();
        }
    }

    // ---- Typed convenience methods ----

    public AppConfig LoadConfig()
    {
        string? raw = Get("config", "current");
        AppConfig cfg;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                cfg = JsonSerializer.Deserialize(raw, LolJsonContext.Default.AppConfig) ?? AppConfig.CreateDefault();
            }
            catch
            {
                cfg = AppConfig.CreateDefault();
            }
        }
        else
        {
            cfg = AppConfig.CreateDefault();
        }

        if (AppConfigDefaults.MigrateInPlace(cfg))
            SaveConfig(cfg);
        return cfg;
    }

    public void SaveConfig(AppConfig config)
    {
        AppConfigDefaults.MigrateInPlace(config);
        string json = JsonSerializer.Serialize(config, LolJsonContext.Default.AppConfig);
        Put("config", "current", json);
    }

    public DataMode LoadDataMode()
    {
        string? raw = Get("settings", "dataMode");
        return raw is not null && raw.Contains("fixture", StringComparison.OrdinalIgnoreCase)
            ? DataMode.Fixture
            : DataMode.Live;
    }

    public void SaveDataMode(DataMode mode) =>
        Put("settings", "dataMode", mode == DataMode.Fixture ? "\"fixture\"" : "\"live\"");

    public UiPreferences GetUiPreferences()
    {
        string? raw = Get("settings", "uiPreferences");
        if (string.IsNullOrWhiteSpace(raw)) return new UiPreferences();
        try
        {
            return JsonSerializer.Deserialize(raw, LolJsonContext.Default.UiPreferences) ?? new UiPreferences();
        }
        catch
        {
            return new UiPreferences();
        }
    }

    public void SaveUiPreferences(UiPreferences preferences)
    {
        string json = JsonSerializer.Serialize(preferences, LolJsonContext.Default.UiPreferences);
        Put("settings", "uiPreferences", json);
    }

    public (bool Found, string? LastGameAt) GetFriendLastGame(string puuid, long nowSeconds, long ttlSeconds = 21600)
    {
        string key = (puuid ?? "").Trim().ToLowerInvariant();
        if (key.Length == 0) return (false, null);

        var entry = GetWithTimestamp("friendLastGame", key);
        if (entry is null) return (false, null);

        if (ttlSeconds > 0 && nowSeconds > 0 && nowSeconds - entry.Value.UpdatedAt > ttlSeconds)
            return (false, null);

        string value = entry.Value.Value;
        return (true, string.IsNullOrWhiteSpace(value) ? null : value);
    }

    public void SaveFriendLastGame(string puuid, string? lastGameAt, long nowSeconds)
    {
        string key = (puuid ?? "").Trim().ToLowerInvariant();
        if (key.Length == 0) return;
        Put("friendLastGame", key, lastGameAt ?? "", nowSeconds);
    }

    /// <summary>
    /// Writes a match summary into matchCache without letting a degraded 1-participant history
    /// summary overwrite an existing full match entry (Participants.Count &gt;= 2).
    /// </summary>
    public bool SaveMatchSummarySafe(MatchSummary summary, string? region = null, string? ownerPuuid = null)
    {
        string kind = ResolveKind("matchCache", region, ownerPuuid);
        string key = summary.GameId.ToString();
        string json = JsonSerializer.Serialize(summary, LolJsonContext.Default.MatchSummary);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (summary.Participants.Count < 2)
            {
                using SqliteCommand selectCmd = _connection.CreateCommand();
                selectCmd.CommandText = "SELECT value FROM snapshots WHERE kind = $kind AND key = $key LIMIT 1;";
                selectCmd.Parameters.AddWithValue("$kind", kind);
                selectCmd.Parameters.AddWithValue("$key", key);
                if (selectCmd.ExecuteScalar() is string existingRaw && !string.IsNullOrWhiteSpace(existingRaw))
                {
                    try
                    {
                        MatchSummary? existing = JsonSerializer.Deserialize(existingRaw, LolJsonContext.Default.MatchSummary);
                        if (existing is not null && existing.Participants.Count >= 2)
                            return false;
                    }
                    catch { }
                }
            }

            using SqliteCommand upsertCmd = _connection.CreateCommand();
            upsertCmd.CommandText = """
                INSERT INTO snapshots(kind, key, value, updated_at)
                VALUES($kind, $key, $value, $updatedAt)
                ON CONFLICT(kind, key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
                """;
            upsertCmd.Parameters.AddWithValue("$kind", kind);
            upsertCmd.Parameters.AddWithValue("$key", key);
            upsertCmd.Parameters.AddWithValue("$value", json);
            upsertCmd.Parameters.AddWithValue("$updatedAt", now);
            upsertCmd.ExecuteNonQuery();
            return true;
        }
    }

    public IReadOnlyList<string> GetPlayerNotes(string selfPuuid, string targetPuuid)
    {
        string key = $"{selfPuuid.Trim()}|{targetPuuid.Trim()}";
        string? raw = Get("playerTag", key);
        if (string.IsNullOrWhiteSpace(raw)) return [];
        try
        {
            var entry = JsonSerializer.Deserialize(raw, LolJsonContext.Default.PlayerNotesEntry);
            return entry?.Notes ?? [];
        }
        catch { return []; }
    }

    public long SavePlayerNotes(string selfPuuid, string targetPuuid, IReadOnlyList<string> notes)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string key = $"{selfPuuid.Trim()}|{targetPuuid.Trim()}";
        string json = JsonSerializer.Serialize(new PlayerNotesEntry(notes), LolJsonContext.Default.PlayerNotesEntry);
        Put("playerTag", key, json, now);
        return now;
    }

    public IReadOnlyList<TaggedPlayerExportItem> GetAllPlayerTags(string? selfPuuid = null)
    {
        string prefix = string.IsNullOrWhiteSpace(selfPuuid) ? "" : $"{selfPuuid.Trim()}|";
        var rows = new List<(string Key, string Value, long UpdatedAt)>();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using SqliteCommand cmd = _connection.CreateCommand();
            if (prefix.Length > 0)
            {
                cmd.CommandText = """
                    SELECT key, value, updated_at FROM snapshots
                    WHERE kind = 'playerTag' AND key LIKE $prefix ESCAPE '\'
                    ORDER BY updated_at DESC;
                    """;
                cmd.Parameters.AddWithValue("$prefix", EscapeLike(prefix) + "%");
            }
            else
            {
                cmd.CommandText = """
                    SELECT key, value, updated_at FROM snapshots
                    WHERE kind = 'playerTag'
                    ORDER BY updated_at DESC;
                    """;
            }

            using SqliteDataReader reader = cmd.ExecuteReader();
            while (reader.Read())
                rows.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
        }

        var result = new List<TaggedPlayerExportItem>(rows.Count);
        foreach (var (key, value, updatedAt) in rows)
        {
            int sep = key.IndexOf('|');
            string targetPuuid = sep >= 0 ? key[(sep + 1)..] : key;
            if (string.IsNullOrWhiteSpace(targetPuuid)) continue;
            try
            {
                PlayerNotesEntry? entry = JsonSerializer.Deserialize(value, LolJsonContext.Default.PlayerNotesEntry);
                result.Add(new TaggedPlayerExportItem(targetPuuid, entry?.Notes ?? [], updatedAt));
            }
            catch { }
        }
        return result;
    }

    public int UpsertTaggedPlayersBatch(
        IReadOnlyList<TaggedPlayerExportItem> items,
        int batchSize = 500,
        string selfPuuid = "")
    {
        if (items.Count == 0) return 0;
        int chunk = Math.Max(1, batchSize);
        string scopePrefix = string.IsNullOrWhiteSpace(selfPuuid) ? "" : $"{selfPuuid.Trim()}|";
        long fallbackNow = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        int written = 0;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            for (int start = 0; start < items.Count; start += chunk)
            {
                int end = Math.Min(items.Count, start + chunk);
                using SqliteTransaction tx = _connection.BeginTransaction();
                using SqliteCommand cmd = _connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO snapshots(kind, key, value, updated_at)
                    VALUES('playerTag', $key, $value, $updatedAt)
                    ON CONFLICT(kind, key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
                    """;
                SqliteParameter pKey = cmd.Parameters.Add("$key", SqliteType.Text);
                SqliteParameter pVal = cmd.Parameters.Add("$value", SqliteType.Text);
                SqliteParameter pTs = cmd.Parameters.Add("$updatedAt", SqliteType.Integer);

                for (int i = start; i < end; i++)
                {
                    TaggedPlayerExportItem item = items[i];
                    string target = (item.TargetPuuid ?? "").Trim();
                    if (target.Length == 0) continue;

                    string key = target.Contains('|') || scopePrefix.Length == 0
                        ? target
                        : scopePrefix + target;
                    string json = JsonSerializer.Serialize(new PlayerNotesEntry(item.Notes ?? []), LolJsonContext.Default.PlayerNotesEntry);
                    pKey.Value = key;
                    pVal.Value = json;
                    pTs.Value = item.UpdatedAt > 0 ? item.UpdatedAt : fallbackNow;
                    cmd.ExecuteNonQuery();
                    written++;
                }

                tx.Commit();
            }
        }

        return written;
    }

    public void SaveDeletedFriend(DeletedFriendRecord record)
    {
        string json = JsonSerializer.Serialize(record, LolJsonContext.Default.DeletedFriendRecord);
        Put("deletedFriend", record.Id, json);
    }

    public List<DeletedFriendRecord> ListDeletedFriends()
    {
        var result = new List<DeletedFriendRecord>();
        foreach (var (_, value, _) in ListByKind("deletedFriend", DeletedFriendReadLimit))
        {
            try
            {
                var item = JsonSerializer.Deserialize(value, LolJsonContext.Default.DeletedFriendRecord);
                if (item is not null) result.Add(item);
            }
            catch { }
        }
        return result;
    }

    public void RemoveDeletedFriend(string id) => Delete("deletedFriend", id);

    public List<FinalBpRecord> ListBpHistory(string? region = null, string? ownerPuuid = null)
    {
        string kind = ResolveKind("history", region, ownerPuuid);
        string? raw = Get(kind, "bp");
        if (string.IsNullOrWhiteSpace(raw)) return [];
        try
        {
            return JsonSerializer.Deserialize(raw, LolJsonContext.Default.ListFinalBpRecord) ?? [];
        }
        catch { return []; }
    }

    public void SaveBpHistory(List<FinalBpRecord> records, string? region = null, string? ownerPuuid = null)
    {
        string kind = ResolveKind("history", region, ownerPuuid);
        var trimmed = records.Count > BpHistoryLimit ? records.Take(BpHistoryLimit).ToList() : records;
        string json = JsonSerializer.Serialize(trimmed, LolJsonContext.Default.ListFinalBpRecord);
        Put(kind, "bp", json);
    }

    // ---- Game recording storage & safe pruning ----

    public GameRecording GetGameRecording(long gameId, string? region = null, string? ownerPuuid = null)
    {
        string metaKind = ResolveKind("gameReplayMeta", region, ownerPuuid);
        string frameKind = ResolveKind("gameReplay", region, ownerPuuid);
        int recordedGames = CountByKind(metaKind);

        string? metaJson = Get(metaKind, gameId.ToString());
        if (string.IsNullOrWhiteSpace(metaJson))
            return new GameRecording(gameId, AppConfigDefaults.DefaultRecordingIntervalSeconds, recordedGames, []);

        GameRecordingMeta? meta = null;
        try { meta = JsonSerializer.Deserialize(metaJson, LolJsonContext.Default.GameRecordingMeta); } catch { }
        int interval = AppConfigDefaults.ClampRecordingInterval(meta?.IntervalSeconds ?? AppConfigDefaults.DefaultRecordingIntervalSeconds);
        int count = Math.Clamp(meta?.FrameCount ?? 0, 0, AppConfigDefaults.MaxFramesPerGame);

        var frames = new List<GameRecordingFrame>(count);
        for (int i = 0; i < count; i++)
        {
            string? frameRaw = Get(frameKind, $"{gameId}:{i:D6}");
            if (string.IsNullOrWhiteSpace(frameRaw)) continue;
            try
            {
                var frame = JsonSerializer.Deserialize(frameRaw, LolJsonContext.Default.GameRecordingFrame);
                if (frame is not null) frames.Add(frame);
            }
            catch { }
        }
        return new GameRecording(gameId, interval, recordedGames, frames);
    }

    public bool AppendGameRecordingFrame(
        GameRecordingFrame frame,
        int intervalSeconds,
        string gameMode,
        int retentionDays,
        long? nowSeconds = null,
        string? region = null,
        string? ownerPuuid = null)
    {
        if (frame.GameId <= 0) return false;
        long now = nowSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string metaKind = ResolveKind("gameReplayMeta", region, ownerPuuid);
        string frameKind = ResolveKind("gameReplay", region, ownerPuuid);
        string key = frame.GameId.ToString();

        int currentCount = 0;
        string? metaJson = Get(metaKind, key);
        if (!string.IsNullOrWhiteSpace(metaJson))
        {
            try
            {
                currentCount = JsonSerializer.Deserialize(metaJson, LolJsonContext.Default.GameRecordingMeta)?.FrameCount ?? 0;
            }
            catch { }
        }

        if (currentCount >= AppConfigDefaults.MaxFramesPerGame) return false;

        string frameJson = JsonSerializer.Serialize(frame, LolJsonContext.Default.GameRecordingFrame);
        var updatedMeta = new GameRecordingMeta(
            frame.GameId,
            currentCount + 1,
            AppConfigDefaults.ClampRecordingInterval(intervalSeconds),
            gameMode,
            DateTimeOffset.FromUnixTimeSeconds(now > 0 ? now : DateTimeOffset.UtcNow.ToUnixTimeSeconds()).ToString("O"));
        string updatedMetaJson = JsonSerializer.Serialize(updatedMeta, LolJsonContext.Default.GameRecordingMeta);

        Put(frameKind, $"{frame.GameId}:{currentCount:D6}", frameJson, now);
        Put(metaKind, key, updatedMetaJson, now);
        PruneGameRecordings(retentionDays, now, region, ownerPuuid);
        return true;
    }

    /// <summary>
    /// Prunes local game recordings using both rules:
    /// 1. Keep at most <see cref="AppConfigDefaults.KeptRecordedGames"/> (3) most recent games.
    /// 2. If <paramref name="retentionDays"/> &gt; 0 and clock is reliable (<paramref name="nowSeconds"/> &gt; 0),
    ///    delete games older than cutoff. Zero means keep forever.
    /// </summary>
    public int PruneGameRecordings(int retentionDays, long nowSeconds, string? region = null, string? ownerPuuid = null)
    {
        string metaKind = ResolveKind("gameReplayMeta", region, ownerPuuid);
        string frameKind = ResolveKind("gameReplay", region, ownerPuuid);
        var metas = ListByKind(metaKind, 100);
        int normalizedDays = AppConfigDefaults.NormalizeRetentionDays(retentionDays);
        long cutoff = (normalizedDays > 0 && nowSeconds > 0)
            ? nowSeconds - (long)normalizedDays * 86_400L
            : 0;

        int deleted = 0;
        for (int i = 0; i < metas.Count; i++)
        {
            var (key, _, updatedAt) = metas[i];
            bool tooMany = i >= AppConfigDefaults.KeptRecordedGames;
            bool tooOld = cutoff > 0 && updatedAt < cutoff;
            if (!tooMany && !tooOld) continue;

            DeleteByPrefix(frameKind, $"{key}:");
            Delete(metaKind, key);
            deleted++;
        }
        return deleted;
    }

    public void SaveAssetDtoBytes(string cacheKey, byte[] bytes, string mimeType)
    {
        string payload = $"{mimeType}\n{Convert.ToBase64String(bytes)}";
        Put("cache", cacheKey, payload);
        PruneAssetCacheRows();
    }

    public (byte[] Bytes, string MimeType)? GetAssetDtoBytes(string cacheKey)
    {
        string? raw = Get("cache", cacheKey);
        if (string.IsNullOrEmpty(raw)) return null;
        int nl = raw.IndexOf('\n');
        if (nl <= 0) return null;
        try
        {
            string mime = raw[..nl];
            byte[] bytes = Convert.FromBase64String(raw[(nl + 1)..]);
            return (bytes, mime);
        }
        catch { return null; }
    }

    private void PruneAssetCacheRows()
    {
        lock (_gate)
        {
            using SqliteCommand cmd = _connection.CreateCommand();
            cmd.CommandText = """
                DELETE FROM snapshots
                WHERE kind = 'cache'
                  AND (key LIKE 'champion:%' OR key LIKE 'item:%' OR key LIKE 'spell:%' OR key LIKE 'perk:%' OR key LIKE 'profile:%' OR key LIKE 'path:%')
                  AND key NOT IN (
                    SELECT key FROM snapshots
                    WHERE kind = 'cache'
                      AND (key LIKE 'champion:%' OR key LIKE 'item:%' OR key LIKE 'spell:%' OR key LIKE 'perk:%' OR key LIKE 'profile:%' OR key LIKE 'path:%')
                    ORDER BY updated_at DESC
                    LIMIT $maxRows
                  );
                """;
            cmd.Parameters.AddWithValue("$maxRows", DiskAssetCacheMaxRows);
            cmd.ExecuteNonQuery();
        }
    }

    public sealed record SnapshotKindStat(string BaseKind, long RowCount, long PayloadBytes);
    public sealed record DatabaseStorageStats(long PageBytes, long FreeBytes, IReadOnlyList<SnapshotKindStat> Categories);

    /// <summary>
    /// Computes lightweight per-category SQLite payload sizes and page utilization for the About storage panel.
    /// </summary>
    public DatabaseStorageStats GetStorageStats()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            long pageCount = ExecuteScalarInt64("PRAGMA page_count;");
            long pageSize = ExecuteScalarInt64("PRAGMA page_size;");
            long freeCount = ExecuteScalarInt64("PRAGMA freelist_count;");

            var stats = new List<SnapshotKindStat>();
            using (SqliteCommand cmd = _connection.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT
                      CASE WHEN instr(kind, '/') > 0 THEN substr(kind, 1, instr(kind, '/') - 1) ELSE kind END AS base_kind,
                      COUNT(*),
                      COALESCE(SUM(length(CAST(value AS BLOB))), 0)
                    FROM snapshots
                    GROUP BY base_kind
                    ORDER BY 3 DESC;
                    """;
                using SqliteDataReader reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    stats.Add(new SnapshotKindStat(
                        reader.GetString(0),
                        reader.GetInt64(1),
                        reader.GetInt64(2)));
                }
            }

            return new DatabaseStorageStats(pageCount * pageSize, freeCount * pageSize, stats);
        }
    }

    private long ExecuteScalarInt64(string sql)
    {
        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        object? result = cmd.ExecuteScalar();
        return result is null || result is DBNull ? 0L : Convert.ToInt64(result);
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _connection.Dispose();
        }
    }
}

using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Storage;

public sealed record StorageLocationItem(
    string Key,
    string Label,
    string Path,
    long Bytes,
    string Note);

public sealed record StorageCategoryItem(
    string Key,
    string Label,
    long RowCount,
    long Bytes);

public sealed record StorageUsageReport(
    string AppDataPath,
    long TotalDiskBytes,
    long SqliteDiskBytes,
    long SqliteFreeBytes,
    long OtherFilesBytes,
    IReadOnlyList<StorageLocationItem> Locations,
    IReadOnlyList<StorageCategoryItem> SqliteCategories,
    string MeasuredAt);

/// <summary>
/// Measures on-disk and SQLite internal storage usage for local data transparency in Settings → About.
/// Safe to invoke on a background thread; never throws on missing/locked files.
/// </summary>
public static class StorageUsageInspector
{
    public static StorageUsageReport Inspect(AppPaths paths, LolDatabase db)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(db);

        long mainDbBytes = SafeFileLength(paths.DatabasePath);
        long walBytes = SafeFileLength(paths.DatabasePath + "-wal");
        long shmBytes = SafeFileLength(paths.DatabasePath + "-shm");
        long sqliteTotal = mainDbBytes + walBytes + shmBytes;

        long configBytes = SafeFileLength(paths.ConfigPath);
        long dirTotal = SafeDirectoryBytes(paths.AppDataPath);
        long otherBytes = Math.Max(0, dirTotal - sqliteTotal - configBytes);

        LolDatabase.DatabaseStorageStats dbStats = db.GetStorageStats();
        var categories = dbStats.Categories
            .Select(c => new StorageCategoryItem(c.BaseKind, TranslateKind(c.BaseKind), c.RowCount, c.PayloadBytes))
            .ToList();

        var locations = new List<StorageLocationItem>
        {
            new("appdata", "应用数据目录", paths.AppDataPath, Math.Max(dirTotal, sqliteTotal + configBytes), "包含数据库、配置与其它本地缓存文件"),
            new("db", "SQLite 主数据库", paths.DatabasePath, mainDbBytes, "战绩/时间轴/图标缓存/备注/录制主库"),
            new("wal", "SQLite WAL 日志", paths.DatabasePath + "-wal", walBytes, walBytes > 0 ? "预写日志（写入缓冲，正常存在）" : "当前为空或已合并")
        };
        if (shmBytes > 0)
            locations.Add(new("shm", "SQLite 共享内存索引", paths.DatabasePath + "-shm", shmBytes, "WAL 并发读取索引"));
        locations.Add(new("config", "旧版/兼容配置文件", paths.ConfigPath, configBytes, configBytes > 0 ? "JSON 配置文件" : "当前配置已直接存放在 SQLite"));
        if (otherBytes > 0)
            locations.Add(new("other", "目录内其他文件", paths.AppDataPath, otherBytes, "日志、临时导出或其他子目录文件"));

        long totalBytes = Math.Max(dirTotal, sqliteTotal + configBytes);
        return new StorageUsageReport(
            paths.AppDataPath,
            totalBytes,
            sqliteTotal,
            dbStats.FreeBytes,
            otherBytes,
            locations,
            categories,
            DateTime.Now.ToString("HH:mm:ss"));
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F2} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    private static string TranslateKind(string baseKind) => baseKind switch
    {
        "cache" => "图标与通用缓存（含静态资源）",
        "matchCache" => "战绩摘要与十人明细缓存",
        "timeline" => "对局时间轴与坐标缓存",
        "gameRecording" => "本机对局录制（默认关闭）",
        "aiCoach" => "AI 深度复盘报告缓存",
        "playerTag" => "玩家本地备注标签",
        "encounter" => "历史相遇记录",
        "bpHistory" => "近期 BP 历史快照",
        "deletedFriend" => "已删除好友归档",
        "lpSnapshot" => "排位胜点（LP）快照",
        "config" => "应用设置与模型配置",
        "settings" => "偏好与界面状态",
        _ => $"其他数据（{baseKind}）"
    };

    private static long SafeFileLength(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path == ":memory:") return 0;
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0;
        }
        catch { return 0; }
    }

    private static long SafeDirectoryBytes(string? dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath)) return 0;
        long total = 0;
        try
        {
            foreach (string file in Directory.EnumerateFiles(dirPath, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; }
                catch { }
            }
        }
        catch { }
        return total;
    }
}

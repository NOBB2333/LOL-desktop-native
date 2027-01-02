using LolDesktop.Core.Domain;
using LolDesktop.Core.Storage;
using Xunit;

namespace LolDesktop.Tests;

public sealed class ConfigAndStorageTests
{
    [Theory]
    [InlineData("deepseek-chat")]
    [InlineData("deepseek-reasoner")]
    public void MigrateInPlace_UpgradesLegacyDeepSeekModelsToFlash(string legacyModel)
    {
        var cfg = new AppConfig
        {
            AiCoach = new AiCoachConfig
            {
                Provider = "deepseek",
                Model = legacyModel
            }
        };

        bool changed = AppConfigDefaults.MigrateInPlace(cfg);
        Assert.True(changed);
        Assert.Equal("deepseek-flash", cfg.AiCoach.Model);
    }

    [Fact]
    public void StorageUsageInspector_MeasuresRealSqliteAndCategories()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"lol-storage-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string dbPath = Path.Combine(dir, "lol-desktop.sqlite3");
            string cfgPath = Path.Combine(dir, "config.json");
            File.WriteAllText(cfgPath, "{\"ok\":true}");

            using var db = new LolDatabase(dbPath);
            db.Put("matchCache", "1", new string('a', 2048));
            db.Put("cache/asset", "2", new string('b', 1024));

            var report = StorageUsageInspector.Inspect(new AppPaths(dir, cfgPath, dbPath), db);
            Assert.True(report.SqliteDiskBytes > 0);
            Assert.True(report.TotalDiskBytes >= report.SqliteDiskBytes);
            Assert.Contains(report.SqliteCategories, c => c.Key == "matchCache" && c.RowCount == 1 && c.Bytes >= 2048);
            Assert.Contains(report.SqliteCategories, c => c.Key == "cache" && c.RowCount == 1 && c.Bytes >= 1024);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}

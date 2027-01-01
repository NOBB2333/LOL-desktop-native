using System.Text.Json;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Serialization;

namespace LolDesktop.Core.Logic.Tags;

public sealed record TagImportResult(
    bool Ok,
    IReadOnlyList<TaggedPlayerExportItem> Entries,
    string? Error = null);

/// <summary>
/// Serializes and validates portable tagged-player JSON exports using source-generated JSON.
/// Inspired by LeagueAkari <c>tagged-players-file-service.ts</c>.
/// </summary>
public static class TagExportService
{
    public const string FileType = "lol-desktop-tagged-players";
    public const int CurrentDatabaseVersion = 1;

    public static string Export(
        IReadOnlyList<TaggedPlayerExportItem> entries,
        DateTimeOffset? exportedAt = null)
    {
        var file = new TaggedPlayersExportFile(
            FileType,
            CurrentDatabaseVersion,
            (exportedAt ?? DateTimeOffset.UtcNow).ToString("O"),
            entries);
        return JsonSerializer.Serialize(file, LolPrettyJsonContext.Default.TaggedPlayersExportFile);
    }

    public static TagImportResult ParseAndValidate(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new TagImportResult(false, [], "导入文件为空");

        TaggedPlayersExportFile? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize(json, LolJsonContext.Default.TaggedPlayersExportFile);
        }
        catch (JsonException ex)
        {
            return new TagImportResult(false, [], $"JSON 解析失败：{ex.Message}");
        }

        if (parsed is null)
            return new TagImportResult(false, [], "无效的标记玩家文件");

        if (!string.Equals(parsed.Type, FileType, StringComparison.Ordinal))
            return new TagImportResult(false, [], $"不支持的文件类型：{parsed.Type}");

        if (parsed.DatabaseVersion <= 0 || parsed.DatabaseVersion > CurrentDatabaseVersion)
            return new TagImportResult(false, [], $"文件版本不受支持（databaseVersion={parsed.DatabaseVersion}），请先更新应用");

        if (parsed.Entries is null)
            return new TagImportResult(false, [], "缺少 entries 列表");

        var valid = new List<TaggedPlayerExportItem>(parsed.Entries.Count);
        foreach (TaggedPlayerExportItem item in parsed.Entries)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.TargetPuuid) || item.Notes is null)
                return new TagImportResult(false, [], "标记条目缺少 targetPuuid 或 notes 字段");
            valid.Add(item);
        }

        return new TagImportResult(true, valid);
    }
}

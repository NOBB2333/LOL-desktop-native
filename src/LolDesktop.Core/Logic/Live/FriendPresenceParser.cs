using System.Text.Json;

namespace LolDesktop.Core.Logic.Live;

public sealed record ParsedFriendPresence(
    string? Queue,
    int? ChampionId,
    string? ChampionName,
    long? GameStartMs,
    string? RankTier,
    string? RankDivision,
    string? SkinName,
    string? Summary);

/// <summary>
/// Pure NativeAOT-safe parser for LCU <c>lol</c> chat presence payloads.
/// </summary>
public static class FriendPresenceParser
{
    private static readonly Dictionary<string, string> QueueTypeLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["RANKED_SOLO_5x5"] = "单双排",
        ["RANKED_FLEX_SR"] = "灵活排位",
        ["ARAM_UNRANKED_5x5"] = "极地大乱斗",
        ["ARAM"] = "极地大乱斗",
        ["KIWI"] = "海克斯大乱斗",
        ["CHERRY"] = "斗魂竞技场",
        ["NORMAL"] = "匹配",
        ["NORMAL_SR"] = "匹配",
        ["SWIFTPLAY"] = "快速模式",
        ["URF"] = "无限火力",
        ["PICK_URF"] = "无限火力",
        ["ONEFORALL"] = "克隆大作战",
        ["RANKED_TFT"] = "云顶排位",
        ["NORMAL_TFT"] = "云顶匹配",
        ["RANKED_TFT_TURBO"] = "云顶狂暴",
        ["RANKED_TFT_DOUBLE_UP"] = "云顶双人",
        ["PRACTICETOOL"] = "训练模式",
        ["CLASH"] = "冠军杯赛",
        ["CUSTOM"] = "自定义房间"
    };

    public static string? TranslateQueueType(string? rawQueueType)
    {
        if (string.IsNullOrWhiteSpace(rawQueueType)) return null;
        string trimmed = rawQueueType.Trim();
        return QueueTypeLabels.TryGetValue(trimmed, out string? label) ? label : trimmed;
    }

    public static ParsedFriendPresence Parse(
        IReadOnlyDictionary<string, string?>? lolPresence,
        string? gameStatus = null,
        Func<int, string?>? championNameResolver = null,
        DateTimeOffset? now = null)
    {
        if (lolPresence is null || lolPresence.Count == 0)
            return new ParsedFriendPresence(null, null, null, null, null, null, null, null);

        string? Get(string key) =>
            lolPresence.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

        string? rawQueue = Get("gameQueueType");
        string? queueLabel = TranslateQueueType(rawQueue);
        string? rawStatus = Get("gameStatus") ?? gameStatus;

        int? champId = null;
        if (Get("championId") is { } cidStr && int.TryParse(cidStr, out int parsedCid) && parsedCid > 0)
            champId = parsedCid;

        string? champName = champId.HasValue
            ? (championNameResolver?.Invoke(champId.Value) ?? null)
            : null;
        if (string.IsNullOrWhiteSpace(champName))
            champName = Get("skinname") is { } sk && champId is null ? sk : null;

        long? gameStartMs = NormalizeEpochMs(Get("timeStamp"));
        string? rankTier = Get("rankedLeagueTier");
        if (string.Equals(rankTier, "UNRANKED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(rankTier, "NA", StringComparison.OrdinalIgnoreCase))
        {
            rankTier = null;
        }
        string? rankDiv = rankTier is not null ? Get("rankedLeagueDivision") : null;
        if (string.Equals(rankDiv, "NA", StringComparison.OrdinalIgnoreCase))
            rankDiv = null;

        string? skinName = Get("skinname");
        string? summary = BuildSummary(rawStatus, queueLabel, champName, champId, gameStartMs, rankTier, rankDiv, now);

        return new ParsedFriendPresence(
            queueLabel,
            champId,
            champName,
            gameStartMs,
            rankTier,
            rankDiv,
            skinName,
            summary);
    }

    public static ParsedFriendPresence ParseJson(
        string? lolJson,
        string? gameStatus = null,
        Func<int, string?>? championNameResolver = null,
        DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(lolJson))
            return new ParsedFriendPresence(null, null, null, null, null, null, null, null);

        try
        {
            using JsonDocument doc = JsonDocument.Parse(lolJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return new ParsedFriendPresence(null, null, null, null, null, null, null, null);

            var dict = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                dict[prop.Name] = prop.Value.ValueKind switch
                {
                    JsonValueKind.String => prop.Value.GetString(),
                    JsonValueKind.Number => prop.Value.GetRawText(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    _ => null
                };
            }

            return Parse(dict, gameStatus, championNameResolver, now);
        }
        catch (JsonException)
        {
            return new ParsedFriendPresence(null, null, null, null, null, null, null, null);
        }
    }

    private static long? NormalizeEpochMs(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || !long.TryParse(raw, out long value) || value <= 0)
            return null;
        // Guard against seconds vs milliseconds timestamps (anything < 10^11 is epoch seconds).
        return value < 100_000_000_000L ? value * 1000L : value;
    }

    private static string? BuildSummary(
        string? gameStatus,
        string? queueLabel,
        string? champName,
        int? champId,
        long? gameStartMs,
        string? rankTier,
        string? rankDiv,
        DateTimeOffset? now)
    {
        string status = (gameStatus ?? "").Trim();
        var parts = new List<string>(3);

        bool inActiveGame = string.Equals(status, "inGame", StringComparison.OrdinalIgnoreCase);
        bool inChampSelect = string.Equals(status, "championSelect", StringComparison.OrdinalIgnoreCase);
        bool inQueue = string.Equals(status, "inQueue", StringComparison.OrdinalIgnoreCase);

        if (inActiveGame || inChampSelect || inQueue)
        {
            if (!string.IsNullOrWhiteSpace(queueLabel))
                parts.Add(queueLabel);
            else if (inChampSelect)
                parts.Add("英雄选择");
            else if (inQueue)
                parts.Add("匹配中");
            else
                parts.Add("游戏中");

            if (!string.IsNullOrWhiteSpace(champName))
                parts.Add(champName);
            else if (champId.HasValue && inActiveGame)
                parts.Add($"英雄 {champId.Value}");

            if (inActiveGame && gameStartMs.HasValue)
            {
                long nowMs = (now ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds();
                long diffMs = nowMs - gameStartMs.Value;
                if (diffMs >= 0 && diffMs < TimeSpan.FromHours(4).TotalMilliseconds)
                {
                    int mins = (int)(diffMs / 60_000L);
                    parts.Add(mins <= 0 ? "刚刚开局" : $"{mins}分钟");
                }
            }
            else if (inChampSelect)
            {
                parts.Add("选人中");
            }
        }
        else if (!string.IsNullOrWhiteSpace(rankTier))
        {
            parts.Add(FormatUtils.RankShort(rankTier, rankDiv));
        }

        return parts.Count > 0 ? string.Join(" · ", parts) : null;
    }
}

using System.Globalization;
using System.Text.Json;
using LolDesktop.Core.Domain;

namespace LolDesktop.Lcu;

/// <summary>
/// Read-only helper for fetching champion mastery entries via LCU
/// (<c>/lol-champion-mastery/v1/{puuid}/champion-mastery</c> with fallback to
/// <c>/lol-collections/v1/inventories/{summonerId}/champion-mastery</c>).
/// </summary>
public static class LcuMasteryHelper
{
    public static async Task<IReadOnlyList<ChampionMasteryEntry>> GetTopMasteriesAsync(
        LcuHttpClient lcu,
        string? puuid,
        long summonerId = 0,
        int topN = 5,
        IReadOnlyDictionary<int, string>? champNames = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lcu);
        int limit = Math.Clamp(topN, 1, 50);

        if (!string.IsNullOrWhiteSpace(puuid))
        {
            try
            {
                string json = await lcu.GetJsonNoRetryAsync(
                        $"/lol-champion-mastery/v1/{Uri.EscapeDataString(puuid.Trim())}/champion-mastery",
                        BudgetKind.Profiles,
                        cancellationToken: ct)
                    .ConfigureAwait(false);
                IReadOnlyList<ChampionMasteryEntry> entries = ParseMasteryList(json, limit, champNames);
                if (entries.Count > 0)
                    return entries;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Fall through to legacy summonerId inventory endpoint.
            }
        }

        if (summonerId > 0)
        {
            try
            {
                string json = await lcu.GetJsonNoRetryAsync(
                        $"/lol-collections/v1/inventories/{summonerId}/champion-mastery",
                        BudgetKind.Profiles,
                        cancellationToken: ct)
                    .ConfigureAwait(false);
                return ParseMasteryList(json, limit, champNames);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return [];
            }
        }

        return [];
    }

    internal static IReadOnlyList<ChampionMasteryEntry> ParseMasteryList(
        string? json,
        int topN = 5,
        IReadOnlyDictionary<int, string>? champNames = null)
    {
        if (string.IsNullOrWhiteSpace(json) || topN <= 0) return [];

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement arr = doc.RootElement;
            if (arr.ValueKind == JsonValueKind.Object &&
                arr.TryGetProperty("masteries", out JsonElement inner) &&
                inner.ValueKind == JsonValueKind.Array)
            {
                arr = inner;
            }

            if (arr.ValueKind != JsonValueKind.Array)
                return [];

            var list = new List<ChampionMasteryEntry>();
            foreach (JsonElement item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                int championId = ReadInt(item, "championId");
                if (championId <= 0) continue;

                string name = champNames is not null && champNames.TryGetValue(championId, out string? mapped) && !string.IsNullOrWhiteSpace(mapped)
                    ? mapped
                    : $"#{championId}";

                list.Add(new ChampionMasteryEntry(
                    ChampionId: championId,
                    ChampionName: name,
                    ChampionLevel: ReadInt(item, "championLevel"),
                    ChampionPoints: Math.Max(0, ReadLong(item, "championPoints")),
                    LastPlayTimeMs: Math.Max(0, ReadLong(item, "lastPlayTime")),
                    HighestGrade: ReadString(item, "highestGrade"),
                    TokensEarned: Math.Max(0, ReadInt(item, "tokensEarned"))));
            }

            return list
                .OrderByDescending(static m => m.ChampionPoints)
                .ThenByDescending(static m => m.ChampionLevel)
                .ThenByDescending(static m => m.LastPlayTimeMs)
                .Take(topN)
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? (prop.GetString() ?? "").Trim()
            : "";

    private static int ReadInt(JsonElement obj, string name)
    {
        long v = ReadLong(obj, name);
        return v is >= int.MinValue and <= int.MaxValue ? (int)v : 0;
    }

    private static long ReadLong(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out JsonElement prop)) return 0;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out long n)) return n;
        if (prop.ValueKind == JsonValueKind.String &&
            long.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long p))
            return p;
        return 0;
    }
}

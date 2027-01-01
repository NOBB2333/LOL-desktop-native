using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Serialization;

namespace LolDesktop.Lcu;

/// <summary>
/// Detail build guide, Arena augments/synergies, and honest two-sided matchup extensions for <see cref="OpggClient"/>.
/// </summary>
public sealed partial class OpggClient
{
    public const int MinBuildPlay = 200;
    public const string AramTier = "all";

    private const int KeepRunes = 3;
    private const int KeepSpells = 2;
    private const int KeepStarterItems = 2;
    private const int KeepBoots = 3;
    private const int KeepCoreItems = 5;
    private const int KeepSkills = 2;

    private readonly ConcurrentDictionary<string, TaskCompletionSource<ChampionMatchupDetail?>> _inFlightMatchups =
        new(StringComparer.Ordinal);

    /// <summary>
    /// Fetches an OP.GG champion build guide for <c>ranked</c>, <c>aram</c> (tier <c>all</c>),
    /// or <c>arena</c> (augments, duo synergies, averagePlace, firstPlaceRate).
    /// </summary>
    public async Task<ChampionBuildGuide?> GetChampionDetailGuideAsync(
        int championId,
        string mode,
        string? position,
        string region = "kr",
        IReadOnlyDictionary<int, string>? champNames = null,
        CancellationToken ct = default)
    {
        if (championId <= 0) return null;

        string normMode = NormalizeMode(mode);
        string normRegion = NormalizeRegion(region);
        string effectiveTier = normMode is "aram" or "arena" ? AramTier : DefaultTier;
        string? opggPos = normMode == "ranked" ? (NormalizePosition(position) ?? "mid") : "none";
        string storedPos = ToGuidePosition(normMode, opggPos);
        string cacheKey = $"opgg-detail:{normMode}:{normRegion}:{effectiveTier}:{storedPos}:{championId}";

        ChampionBuildGuide? fresh = ReadCachedDetailGuide(cacheKey, (long)DefaultCacheTtl.TotalSeconds);
        if (fresh is not null)
            return fresh;

        string url = BuildDetailGuideUrl(championId, normMode, opggPos, normRegion, effectiveTier);
        try
        {
            string json = await _http.GetPublicUrlAsync(url, BudgetKind.Remote, cancellationToken: ct)
                .ConfigureAwait(false);
            ChampionBuildGuide? parsed = ParseChampionDetailJson(
                json, championId, normMode, storedPos, champNames);
            if (parsed is not null)
            {
                WriteCachedDetailGuide(cacheKey, parsed);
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

        return ReadCachedDetailGuide(cacheKey, maxAgeSeconds: null);
    }

    /// <summary>
    /// Fetches BOTH perspectives (<c>championId vs opponentId</c> AND <c>opponentId vs championId</c>)
    /// concurrently with in-flight request coalescing so <see cref="ChampionMatchupDetail.LaneKillRate"/>
    /// and <see cref="ChampionMatchupDetail.EnemyLaneKillRate"/> are honestly two-sided.
    /// </summary>
    public async Task<ChampionMatchupDetail?> GetTwoSidedMatchupAsync(
        int championId,
        int opponentChampionId,
        string position,
        string region = "kr",
        IReadOnlyDictionary<int, string>? champNames = null,
        CancellationToken ct = default)
    {
        if (championId <= 0 || opponentChampionId <= 0 || championId == opponentChampionId)
            return null;

        string? opggPos = NormalizePosition(position);
        if (opggPos is null)
            return null;

        string normRegion = NormalizeRegion(region);
        string storedPos = ToGuidePosition("ranked", opggPos);
        string cacheKey = $"opgg-matchup2:{normRegion}:{DefaultTier}:{opggPos}:{championId}:{opponentChampionId}";

        ChampionMatchupDetail? fresh = ReadCachedMatchupDetail(cacheKey, (long)MatchupCacheTtl.TotalSeconds);
        if (fresh is not null)
            return fresh;

        var tcs = new TaskCompletionSource<ChampionMatchupDetail?>(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<ChampionMatchupDetail?> leader = _inFlightMatchups.GetOrAdd(cacheKey, tcs);
        if (!ReferenceEquals(leader, tcs))
            return await leader.Task.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            string urlA = $"https://lol-api-champion.op.gg/api/{normRegion}/champions/ranked/{opponentChampionId}/{opggPos}/counters/{championId}?tier={DefaultTier}";
            string urlB = $"https://lol-api-champion.op.gg/api/{normRegion}/champions/ranked/{championId}/{opggPos}/counters/{opponentChampionId}?tier={DefaultTier}";

            Task<string?> sideATask = TryFetchPublicJsonAsync(urlA, ct);
            Task<string?> sideBTask = TryFetchPublicJsonAsync(urlB, ct);
            await Task.WhenAll(sideATask, sideBTask).ConfigureAwait(false);

            ChampionMatchupDetail? parsed = ParseTwoSidedMatchupJson(
                championId,
                opponentChampionId,
                storedPos,
                sideATask.Result,
                sideBTask.Result,
                champNames);

            if (parsed is not null)
            {
                WriteCachedMatchupDetail(cacheKey, parsed);
                tcs.TrySetResult(parsed);
                return parsed;
            }

            ChampionMatchupDetail? stale = ReadCachedMatchupDetail(cacheKey, maxAgeSeconds: null);
            tcs.TrySetResult(stale);
            return stale;
        }
        catch (OperationCanceledException ex)
        {
            tcs.TrySetCanceled(ex.CancellationToken);
            throw;
        }
        catch (Exception ex)
        {
            ChampionMatchupDetail? stale = ReadCachedMatchupDetail(cacheKey, maxAgeSeconds: null);
            if (stale is not null)
            {
                tcs.TrySetResult(stale);
                return stale;
            }

            tcs.TrySetException(ex);
            throw;
        }
        finally
        {
            _inFlightMatchups.TryRemove(cacheKey, out _);
        }
    }

    public static string BuildDetailGuideUrl(
        int championId,
        string mode,
        string? position,
        string region = "kr",
        string? tier = null)
    {
        string normMode = NormalizeMode(mode);
        string normRegion = NormalizeRegion(region);
        if (normMode == "arena")
            return $"https://lol-api-champion.op.gg/api/{normRegion}/champions/arena/{championId}?tier={AramTier}";
        if (normMode == "aram")
            return $"https://lol-api-champion.op.gg/api/{normRegion}/champions/aram/{championId}/none?tier={AramTier}";

        string opggPos = NormalizePosition(position) ?? "mid";
        string normTier = NormalizeTier(tier);
        return $"https://lol-api-champion.op.gg/api/{normRegion}/champions/ranked/{championId}/{opggPos}?tier={normTier}";
    }

    internal static ChampionBuildGuide? ParseChampionDetailJson(
        string? json,
        int championId,
        string mode,
        string position,
        IReadOnlyDictionary<int, string>? champNames = null)
    {
        if (championId <= 0 || string.IsNullOrWhiteSpace(json)) return null;
        string normMode = NormalizeMode(mode);

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("data", out JsonElement data) ||
                data.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string patch = "";
            if (root.TryGetProperty("meta", out JsonElement meta) && meta.ValueKind == JsonValueKind.Object &&
                meta.TryGetProperty("version", out JsonElement verProp) && verProp.ValueKind == JsonValueKind.String)
            {
                patch = verProp.GetString() ?? "";
            }

            return normMode == "arena"
                ? ParseArenaDetailData(data, championId, patch, champNames)
                : ParseWinRateDetailData(data, championId, normMode, position, patch, champNames);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static ChampionMatchupDetail? ParseTwoSidedMatchupJson(
        int championId,
        int opponentChampionId,
        string position,
        string? ownSideJson,
        string? opponentSideJson,
        IReadOnlyDictionary<int, string>? champNames = null)
    {
        if (championId <= 0 || opponentChampionId <= 0 || championId == opponentChampionId)
            return null;

        bool isJungle = string.Equals(position, "JUNGLE", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(position, "jungle", StringComparison.OrdinalIgnoreCase);

        MatchupSideStats? sideA = ParseSingleMatchupSide(ownSideJson, championId, opponentChampionId, isJungle);
        MatchupSideStats? sideB = ParseSingleMatchupSide(opponentSideJson, opponentChampionId, championId, isJungle);

        if (sideA is null)
            return null;

        bool verified = sideB is not null;
        return new ChampionMatchupDetail(
            OpponentChampionId: opponentChampionId,
            OpponentName: ResolveOpggChampName(opponentChampionId, champNames),
            Position: position,
            Games: sideA.Value.Games,
            WinRate: sideA.Value.WinRate,
            LaneKillRate: sideA.Value.LaneKillRate,
            EnemyWinRate: verified ? sideB!.Value.WinRate : null,
            EnemyLaneKillRate: verified ? sideB!.Value.LaneKillRate : null,
            TwoSidedVerified: verified);
    }

    private readonly record struct MatchupSideStats(int Games, double WinRate, double? LaneKillRate);

    private static MatchupSideStats? ParseSingleMatchupSide(
        string? json,
        int candidateId,
        int enemyId,
        bool isJungle)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("data", out JsonElement data) ||
                data.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            string? metaVersion = null;
            if (root.TryGetProperty("meta", out JsonElement meta) && meta.ValueKind == JsonValueKind.Object &&
                meta.TryGetProperty("version", out JsonElement verProp) && verProp.ValueKind == JsonValueKind.String)
            {
                metaVersion = verProp.GetString();
            }

            JsonElement? ownRow = null;
            JsonElement? enemyRow = null;
            foreach (JsonElement row in data.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) continue;
                if (metaVersion is not null &&
                    row.TryGetProperty("version", out JsonElement rowVer) &&
                    rowVer.ValueKind == JsonValueKind.String &&
                    !string.Equals(rowVer.GetString(), metaVersion, StringComparison.Ordinal))
                {
                    return null;
                }

                int id = ReadInt(row, "champion_id");
                if (id == candidateId) ownRow = row;
                else if (id == enemyId) enemyRow = row;
            }

            if (ownRow is not { } own || enemyRow is not { } enemy)
                return null;

            long ownPlay = ReadLong(own, "play");
            long ownWin = ReadLong(own, "win");
            long enemyPlay = ReadLong(enemy, "play");
            long enemyWin = ReadLong(enemy, "win");
            if (ownPlay <= 0 || ownWin < 0 || ownWin > ownPlay ||
                enemyPlay <= 0 || enemyWin < 0 || enemyWin > enemyPlay)
            {
                return null;
            }

            double? laneKillRate = null;
            if (!isJungle)
            {
                double? a = ReadOptionalDouble(own, "lane_kill");
                double? b = ReadOptionalDouble(enemy, "lane_kill");
                if (a is { } lkA && b is { } lkB && lkA >= 0 && lkB >= 0)
                {
                    double sum = lkA + lkB;
                    if (double.IsFinite(sum) && sum > 0)
                        laneKillRate = lkA / sum;
                }
            }

            int games = ownPlay > int.MaxValue ? int.MaxValue : (int)ownPlay;
            return new MatchupSideStats(games, (double)ownWin / ownPlay, laneKillRate);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ChampionBuildGuide ParseWinRateDetailData(
        JsonElement data,
        int championId,
        string mode,
        string position,
        string patch,
        IReadOnlyDictionary<int, string>? champNames)
    {
        (int play, double winRate, double pickRate, double banRate) = ReadSummaryStats(data, position);

        var runes = ParseOpggRunes(data);
        var spells = ParseOpggSpells(data);
        var starter = ParseOpggItemPaths(data, "starter_items", "starter", KeepStarterItems);
        var boots = ParseOpggItemPaths(data, "boots", "boots", KeepBoots);
        var core = ParseOpggItemPaths(data, "core_items", "core", KeepCoreItems);
        var skills = ParseOpggSkills(data);
        var matchups = ParseOpggCounters(data, position, champNames);

        return new ChampionBuildGuide(
            ChampionId: championId,
            Mode: mode,
            Position: position,
            Source: "opgg",
            Patch: patch,
            SampleGames: play,
            WinRate: winRate,
            PickRate: pickRate,
            BanRate: banRate,
            LowSample: play < MinBuildPlay,
            Runes: runes,
            StarterItems: starter,
            CoreItems: core,
            Boots: boots,
            Spells: spells,
            SkillOrders: skills,
            Synergies: [],
            Matchups: matchups,
            Augments: [],
            UpdatedAt: DateTimeOffset.UtcNow.ToString("O"));
    }

    private static ChampionBuildGuide ParseArenaDetailData(
        JsonElement data,
        int championId,
        string patch,
        IReadOnlyDictionary<int, string>? champNames)
    {
        int play = 0;
        double winRate = 0.0;
        double pickRate = 0.0;
        double banRate = 0.0;
        double? avgPlace = null;
        double? firstRate = null;

        if (data.TryGetProperty("summary", out JsonElement summary) && summary.ValueKind == JsonValueKind.Object &&
            summary.TryGetProperty("average_stats", out JsonElement stats) && stats.ValueKind == JsonValueKind.Object)
        {
            play = (int)Math.Clamp(ReadLong(stats, "play"), 0, int.MaxValue);
            long win = Math.Max(0, ReadLong(stats, "win"));
            double totalPlace = ReadOptionalDouble(stats, "total_place") ?? 0.0;
            double firstPlace = ReadOptionalDouble(stats, "first_place") ?? 0.0;
            pickRate = ReadOptionalDouble(stats, "pick_rate") ?? 0.0;
            banRate = ReadOptionalDouble(stats, "ban_rate") ?? 0.0;
            if (play > 0)
            {
                winRate = Math.Clamp((double)win / play, 0.0, 1.0);
                if (totalPlace > 0) avgPlace = Math.Round(totalPlace / play, 3);
                if (firstPlace >= 0) firstRate = Math.Round(firstPlace / play, 6);
            }
        }

        var augments = new List<AugmentRecommendation>();
        if (data.TryGetProperty("augment_group", out JsonElement groups) && groups.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement group in groups.EnumerateArray())
            {
                if (group.ValueKind != JsonValueKind.Object) continue;
                string rarity = ReadInt(group, "rarity") switch
                {
                    1 => "silver",
                    4 => "gold",
                    8 => "prismatic",
                    _ => "unknown"
                };

                if (!group.TryGetProperty("augments", out JsonElement augArr) || augArr.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (JsonElement aug in augArr.EnumerateArray())
                {
                    if (aug.ValueKind != JsonValueKind.Object) continue;
                    int id = ReadInt(aug, "id");
                    if (id <= 0) continue;

                    int augPlay = (int)Math.Clamp(ReadLong(aug, "play"), 0, int.MaxValue);
                    long augWin = Math.Max(0, ReadLong(aug, "win"));
                    double augWinRate = ReadOptionalDouble(aug, "win_rate") ?? (augPlay > 0 ? (double)augWin / augPlay : 0.0);
                    double augPickRate = ReadOptionalDouble(aug, "pick_rate") ?? 0.0;
                    double totalPlace = ReadOptionalDouble(aug, "total_place") ?? 0.0;
                    double firstPlace = ReadOptionalDouble(aug, "first_place") ?? 0.0;

                    double? augAvgPlace = augPlay > 0 && totalPlace > 0 ? Math.Round(totalPlace / augPlay, 3) : null;
                    double? augFirstRate = augPlay > 0 && firstPlace >= 0 ? Math.Round(firstPlace / augPlay, 6) : null;
                    double lift = winRate > 0 ? Math.Round(augWinRate - winRate, 6) : 0.0;

                    string grade = augAvgPlace switch
                    {
                        <= 3.5 => "S",
                        <= 4.0 => "A",
                        <= 4.6 => "B",
                        not null => "C",
                        _ => augWinRate >= 0.56 ? "S" : augWinRate >= 0.52 ? "A" : "B"
                    };

                    augments.Add(new AugmentRecommendation(
                        id, "", rarity, grade, augPlay, augWinRate, augPickRate, lift,
                        AveragePlace: augAvgPlace, FirstPlaceRate: augFirstRate));
                }
            }
        }

        augments = augments
            .OrderBy(static a => a.AveragePlace ?? 9.9)
            .ThenByDescending(static a => a.PickRate)
            .Take(24)
            .ToList();

        var synergies = new List<ChampionPartnerEntry>();
        if (data.TryGetProperty("synergies", out JsonElement synArr) && synArr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement syn in synArr.EnumerateArray())
            {
                if (syn.ValueKind != JsonValueKind.Object) continue;
                int cid = ReadInt(syn, "champion_id");
                if (cid <= 0) continue;

                int synPlay = (int)Math.Clamp(ReadLong(syn, "play"), 0, int.MaxValue);
                long synWin = Math.Max(0, ReadLong(syn, "win"));
                double synWr = synPlay > 0 ? (double)synWin / synPlay : 0.0;
                double delta = winRate > 0 ? Math.Round(synWr - winRate, 6) : Math.Round(synWr - 0.5, 6);

                synergies.Add(new ChampionPartnerEntry(
                    cid, ResolveOpggChampName(cid, champNames), "ALL", synPlay, synWr, delta));
            }

            synergies = synergies.OrderByDescending(static s => s.WinRate).Take(10).ToList();
        }

        var starter = ParseOpggItemPaths(data, "starter_items", "starter", KeepStarterItems);
        var boots = ParseOpggItemPaths(data, "boots", "boots", KeepBoots);
        var prism = ParseOpggItemPaths(data, "prism_items", "prismatic", 4);
        var core = ParseOpggItemPaths(data, "core_items", "core", KeepCoreItems);
        var mergedCore = new List<BuildItemPath>(prism.Count + core.Count);
        mergedCore.AddRange(prism);
        mergedCore.AddRange(core);

        var skills = ParseOpggSkills(data);

        return new ChampionBuildGuide(
            ChampionId: championId,
            Mode: "arena",
            Position: "ALL",
            Source: "opgg",
            Patch: patch,
            SampleGames: play,
            WinRate: winRate,
            PickRate: pickRate,
            BanRate: banRate,
            LowSample: play < MinBuildPlay,
            Runes: [],
            StarterItems: starter,
            CoreItems: mergedCore,
            Boots: boots,
            Spells: [],
            SkillOrders: skills,
            Synergies: synergies,
            Matchups: [],
            Augments: augments,
            AveragePlace: avgPlace,
            FirstPlaceRate: firstRate,
            UpdatedAt: DateTimeOffset.UtcNow.ToString("O"));
    }

    private static (int Play, double WinRate, double PickRate, double BanRate) ReadSummaryStats(
        JsonElement data,
        string targetPos)
    {
        if (!data.TryGetProperty("summary", out JsonElement summary) || summary.ValueKind != JsonValueKind.Object)
            return (0, 0, 0, 0);

        JsonElement? chosen = null;
        if (summary.TryGetProperty("positions", out JsonElement positions) && positions.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement p in positions.EnumerateArray())
            {
                if (p.ValueKind != JsonValueKind.Object) continue;
                string name = p.TryGetProperty("name", out JsonElement np) && np.ValueKind == JsonValueKind.String
                    ? np.GetString() ?? ""
                    : "";
                string norm = ToGuidePosition("ranked", NormalizePosition(name));
                if (string.Equals(norm, targetPos, StringComparison.OrdinalIgnoreCase) &&
                    p.TryGetProperty("stats", out JsonElement pStats) && pStats.ValueKind == JsonValueKind.Object)
                {
                    chosen = pStats;
                    break;
                }
            }
        }

        if (chosen is null &&
            summary.TryGetProperty("average_stats", out JsonElement avgStats) &&
            avgStats.ValueKind == JsonValueKind.Object)
        {
            chosen = avgStats;
        }

        if (chosen is not { } stats)
            return (0, 0, 0, 0);

        int play = (int)Math.Clamp(ReadLong(stats, "play"), 0, int.MaxValue);
        double wr = ReadOptionalDouble(stats, "win_rate") ?? 0.0;
        double pr = ReadOptionalDouble(stats, "pick_rate") ?? 0.0;
        double br = ReadOptionalDouble(stats, "ban_rate") ?? 0.0;
        return (play, wr, pr, br);
    }

    private static List<BuildRuneSet> ParseOpggRunes(JsonElement data)
    {
        if (!data.TryGetProperty("runes", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<BuildRuneSet>();
        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            // OP.GG calls rune trees primary_page_id / secondary_page_id; normalize to LCU StyleIds.
            int primaryStyleId = ReadInt(item, "primary_page_id");
            int subStyleId = ReadInt(item, "secondary_page_id");
            int[] primary = ReadIntArray(item, "primary_rune_ids");
            int[] sub = ReadIntArray(item, "secondary_rune_ids");
            int[] shards = ReadIntArray(item, "stat_mod_ids");
            if (primary.Length != 4 || sub.Length != 2 || shards.Length != 3)
                continue;

            int play = (int)Math.Clamp(ReadLong(item, "play"), 0, int.MaxValue);
            long win = Math.Max(0, ReadLong(item, "win"));
            double wr = play > 0 ? (double)win / play : 0.0;
            double pr = ReadOptionalDouble(item, "pick_rate") ?? 0.0;
            list.Add(new BuildRuneSet(primaryStyleId, subStyleId, primary, sub, shards, play, wr, pr));
        }

        return list.OrderByDescending(static r => r.PickRate).Take(KeepRunes).ToList();
    }

    private static List<BuildSpellCombo> ParseOpggSpells(JsonElement data)
    {
        if (!data.TryGetProperty("summoner_spells", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<BuildSpellCombo>();
        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            int[] ids = ReadIntArray(item, "ids");
            if (ids.Length == 0) continue;

            int play = (int)Math.Clamp(ReadLong(item, "play"), 0, int.MaxValue);
            long win = Math.Max(0, ReadLong(item, "win"));
            double wr = play > 0 ? (double)win / play : 0.0;
            double pr = ReadOptionalDouble(item, "pick_rate") ?? 0.0;
            list.Add(new BuildSpellCombo(ids, play, wr, pr));
        }

        return list.OrderByDescending(static s => s.PickRate).Take(KeepSpells).ToList();
    }

    private static List<BuildItemPath> ParseOpggItemPaths(JsonElement data, string property, string label, int keep)
    {
        if (!data.TryGetProperty(property, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<BuildItemPath>();
        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            int[] ids = ReadIntArray(item, "ids");
            if (ids.Length == 0) continue;

            int play = (int)Math.Clamp(ReadLong(item, "play"), 0, int.MaxValue);
            long win = Math.Max(0, ReadLong(item, "win"));
            double wr = play > 0 ? (double)win / play : 0.0;
            double pr = ReadOptionalDouble(item, "pick_rate") ?? 0.0;
            list.Add(new BuildItemPath(ids, play, wr, pr, label));
        }

        return list.OrderByDescending(static i => i.PickRate).Take(keep).ToList();
    }

    private static List<BuildSkillOrder> ParseOpggSkills(JsonElement data)
    {
        if (!data.TryGetProperty("skills", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<BuildSkillOrder>();
        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            string[] order = ReadStringArray(item, "order");
            if (order.Length == 0) continue;

            int play = (int)Math.Clamp(ReadLong(item, "play"), 0, int.MaxValue);
            long win = Math.Max(0, ReadLong(item, "win"));
            double wr = play > 0 ? (double)win / play : 0.0;
            double pr = ReadOptionalDouble(item, "pick_rate") ?? 0.0;
            string[] maxPriority = DeriveMaxPriority(order);
            list.Add(new BuildSkillOrder(order, maxPriority, play, wr, pr));
        }

        return list.OrderByDescending(static s => s.PickRate).Take(KeepSkills).ToList();
    }

    private static List<ChampionMatchupDetail> ParseOpggCounters(
        JsonElement data,
        string position,
        IReadOnlyDictionary<int, string>? champNames)
    {
        if (!data.TryGetProperty("counters", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<ChampionMatchupDetail>();
        foreach (JsonElement row in arr.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) continue;
            int id = ReadInt(row, "champion_id");
            long play = ReadLong(row, "play");
            long win = ReadLong(row, "win");
            if (id <= 0 || play <= 0 || win < 0 || win > play) continue;

            int games = play > int.MaxValue ? int.MaxValue : (int)play;
            list.Add(new ChampionMatchupDetail(
                id, ResolveOpggChampName(id, champNames), position, games, (double)win / play, TwoSidedVerified: false));
        }

        return list.Take(10).ToList();
    }

    private static string[] DeriveMaxPriority(string[] order)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["Q"] = 0, ["W"] = 0, ["E"] = 0 };
        var completed = new List<string>(3);
        foreach (string step in order)
        {
            string key = step.ToUpperInvariant();
            if (!counts.TryGetValue(key, out int c)) continue;
            c++;
            counts[key] = c;
            if (c == 5 && !completed.Contains(key))
                completed.Add(key);
        }

        foreach (var pair in counts.OrderByDescending(static kv => kv.Value))
        {
            if (!completed.Contains(pair.Key))
                completed.Add(pair.Key);
        }

        return [.. completed];
    }

    private static int[] ReadIntArray(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<int>();
        foreach (JsonElement el in arr.EnumerateArray())
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v))
                list.Add(v);
            else if (el.ValueKind == JsonValueKind.String &&
                     int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pv))
                list.Add(pv);
        }
        return [.. list];
    }

    private static string[] ReadStringArray(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<string>();
        foreach (JsonElement el in arr.EnumerateArray())
        {
            if (el.ValueKind == JsonValueKind.String)
            {
                string s = (el.GetString() ?? "").Trim();
                if (s.Length > 0) list.Add(s);
            }
        }
        return [.. list];
    }

    private static string ToGuidePosition(string normMode, string? opggPos)
    {
        if (normMode is "aram" or "arena") return "ALL";
        return (opggPos ?? "").ToLowerInvariant() switch
        {
            "top" => "TOP",
            "jungle" => "JUNGLE",
            "mid" or "middle" => "MIDDLE",
            "adc" or "bottom" => "BOTTOM",
            "support" or "utility" => "UTILITY",
            _ => "MIDDLE"
        };
    }

    private static string ResolveOpggChampName(int championId, IReadOnlyDictionary<int, string>? champNames) =>
        champNames is not null && champNames.TryGetValue(championId, out string? name) && !string.IsNullOrWhiteSpace(name)
            ? name
            : $"#{championId}";

    private async Task<string?> TryFetchPublicJsonAsync(string url, CancellationToken ct)
    {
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
    }

    private ChampionBuildGuide? ReadCachedDetailGuide(string key, long? maxAgeSeconds)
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

    private void WriteCachedDetailGuide(string key, ChampionBuildGuide guide)
    {
        if (_database is null) return;
        string json = JsonSerializer.Serialize(guide, LolJsonContext.Default.ChampionBuildGuide);
        _database.Put("cache", key, json);
    }

    private ChampionMatchupDetail? ReadCachedMatchupDetail(string key, long? maxAgeSeconds)
    {
        string? raw = _database?.Get("cache", key, maxAgeSeconds);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            return JsonSerializer.Deserialize(raw, LolJsonContext.Default.ChampionMatchupDetail);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void WriteCachedMatchupDetail(string key, ChampionMatchupDetail detail)
    {
        if (_database is null) return;
        string json = JsonSerializer.Serialize(detail, LolJsonContext.Default.ChampionMatchupDetail);
        _database.Put("cache", key, json);
    }
}

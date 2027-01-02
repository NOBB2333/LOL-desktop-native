using System.Text;
using System.Text.Json;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Fixtures;
using LolDesktop.Core.Logic;
using LolDesktop.Core.Logic.Analytics;
using LolDesktop.Core.Logic.Live;
using LolDesktop.Core.Logic.Matches;
using LolDesktop.Core.Logic.Shortcuts;
using LolDesktop.Core.Logic.Tags;
using LolDesktop.Core.Serialization;
using LolDesktop.Core.Storage;
using LolDesktop.Lcu;
using CoreLcuEventMessage = LolDesktop.Core.Domain.LcuEventMessage;

namespace LolDesktop.Services;

/// <summary>
/// Deterministic in-memory preview backend with live invariant toggles
/// (SelfSideRed, PhaseRoom, FrameDamage, HasRecording) so every edge case can be exercised
/// directly in the desktop app without League running.
/// </summary>
public sealed class FixtureBackendService : ILolBackend
{
    private readonly LolDatabase _db;
    private readonly List<DeletedFriendRecord> _deletedFriends;
    private readonly List<FriendRecord> _friends;
    private readonly IReadOnlyList<FriendGroup> _friendGroups;
    private readonly HashSet<string> _claimedKeys = new(StringComparer.OrdinalIgnoreCase);
    private int _fixtureBackgroundSkinId = 103001;
    private ChatPresenceState _fixturePresence = FixtureDataProvider.CreateChatPresence();
    private readonly List<LootItemSummary> _fixtureLoot = [.. FixtureDataProvider.CreateLootItems()];
    private int _fixtureBlueEssence = 14850;
    private readonly Dictionary<string, AiCoachReport> _fixtureAiCoachCache = new(StringComparer.OrdinalIgnoreCase);
    private string? _fixtureLastRunePage;

    public DataMode Mode => DataMode.Fixture;
    public AppConfig Config { get; private set; }
    public AppPaths Paths { get; }
    public FixturePreviewOptions PreviewOptions { get; private set; }

    public event Action<CoreLcuEventMessage>? LcuEventReceived;
    public event Action<string>? ShortcutTriggered;
    public event Action<ConnectionState>? ConnectionChanged;

    public FixtureBackendService(LolDatabase db, AppPaths paths, FixturePreviewOptions? previewOptions = null)
    {
        _db = db;
        Paths = paths;
        Config = db.LoadConfig();
        PreviewOptions = previewOptions ?? new FixturePreviewOptions();
        var f = FixtureDataProvider.CreateFriends();
        _friendGroups = f.Groups;
        _friends = [..f.Friends];
        _deletedFriends = FixtureDataProvider.CreateDeletedFriends();
        _ = LcuEventReceived;
        _ = ShortcutTriggered;
    }

    public void SaveConfig(AppConfig config)
    {
        Config = config;
        _db.SaveConfig(config);
    }

    public UiPreferences GetUiPreferences() => _db.GetUiPreferences();

    public void SaveUiPreferences(UiPreferences prefs)
    {
        ArgumentNullException.ThrowIfNull(prefs);
        _db.SaveUiPreferences(prefs);
    }

    public void SetPreviewOptions(FixturePreviewOptions options)
    {
        PreviewOptions = options;
        ConnectionChanged?.Invoke(FixtureDataProvider.CreateConnection());
    }

    public void SetShortcutCapture(bool capturing) { }

    public Task<ConnectionState> RefreshConnectionAsync(CancellationToken ct = default)
        => Task.FromResult(FixtureDataProvider.CreateConnection());

    public Task<DashboardSnapshot> GetDashboardAsync(CancellationToken ct = default)
    {
        var conn = FixtureDataProvider.CreateConnection();
        var matches = FixtureDataProvider.CreateMatches(PreviewOptions);
        var enc = FixtureDataProvider.CreateEncounters();
        int? rankScore = HiddenMmrEstimator.RankScore(conn.SoloRank);
        // Deterministic 10-game ranked LP deltas (oldest -> newest) with 1 CN double-LP card win (+46).
        int[] lpDeltas = [22, -18, 24, -17, 46, -19, 23, -18, 25, -17];
        HiddenMmrEstimate hiddenMmr = HiddenMmrEstimator.Estimate(lpDeltas, rankScore);
        return Task.FromResult(new DashboardSnapshot(conn, matches, enc, "16.24", FixtureDataProvider.Champions.Count, hiddenMmr));
    }

    public Task<LiveLobby> GetLiveLobbyAsync(CancellationToken ct = default)
        => Task.FromResult(EnrichFixtureLobby(FixtureDataProvider.CreateLobby(PreviewOptions)));

    public Task<LiveLobby> GetLiveRosterAsync(CancellationToken ct = default)
        => Task.FromResult(EnrichFixtureLobby(FixtureDataProvider.CreateLobby(PreviewOptions)));

    private LiveLobby EnrichFixtureLobby(LiveLobby lobby)
    {
        var dmgMap = new Dictionary<int, double>
        {
            [266] = TeamDamageBalance.PhysicalShareValue,
            [64] = TeamDamageBalance.PhysicalShareValue,
            [103] = TeamDamageBalance.MagicShareValue,
            [222] = TeamDamageBalance.PhysicalShareValue,
            [412] = TeamDamageBalance.MagicShareValue,
            [164] = TeamDamageBalance.PhysicalShareValue,
            [76] = TeamDamageBalance.MagicShareValue,
            [7] = TeamDamageBalance.MagicShareValue,
            [145] = TeamDamageBalance.MixedShareValue,
            [111] = TeamDamageBalance.MagicShareValue,
            [61] = TeamDamageBalance.MagicShareValue,
            [163] = TeamDamageBalance.MagicShareValue,
            [134] = TeamDamageBalance.MagicShareValue,
            [84] = TeamDamageBalance.MagicShareValue
        };

        var blueIds = lobby.Ally.Select(p => p.ChampionId).Where(id => id > 0).ToList();
        var redIds = lobby.Enemy.Select(p => p.ChampionId).Where(id => id > 0).ToList();
        bool isChampSelect = string.Equals(lobby.Phase, "ChampSelect", StringComparison.OrdinalIgnoreCase);

        return lobby with
        {
            BlueDamage = blueIds.Count > 0 ? TeamDamageBalance.Evaluate(blueIds, dmgMap) : null,
            RedDamage = redIds.Count > 0 ? TeamDamageBalance.Evaluate(redIds, dmgMap) : null,
            BpPhase = isChampSelect ? "BAN_PICK" : null,
            BpRemainingSeconds = isChampSelect ? 24.0 : null,
            Version = 1,
            Unchanged = false,
            AramTeamSide = isChampSelect || string.Equals(lobby.Phase, "InProgress", StringComparison.OrdinalIgnoreCase)
                ? (PreviewOptions.SelfSideRed ? DomainConstants.TeamRed : DomainConstants.TeamBlue)
                : null
        };
    }

    public Task<MatchHistoryPage> GetMatchHistoryAsync(string? subject = null, int page = 1, int pageSize = 10, CancellationToken ct = default)
        => GetMatchHistoryFilteredAsync(subject, page, pageSize, filters: null, ct);

    public Task<MatchHistoryPage> GetMatchHistoryFilteredAsync(
        string? subject,
        int page,
        int pageSize,
        MatchFilterOptions? filters,
        CancellationToken ct = default)
    {
        var all = FixtureDataProvider.CreateMatches(PreviewOptions)
            .Select(WithFixtureOutcomeLabel)
            .ToList();

        bool includeUnfinished = filters?.IncludeUnfinished ?? !Config.Providers.HideUnfinishedMatches;
        int? filterQueueId = filters?.QueueId is > 0 ? filters.QueueId : null;
        bool rankedOnly = filterQueueId is null && Config.Providers.RankedOnly;
        string resultFilter = (filters?.ResultFilter ?? "all").Trim().ToLowerInvariant();

        // Filter BEFORE paginating
        all = all.Where(m =>
        {
            if (!includeUnfinished && (m.IsUnfinished || MatchFilters.IsHiddenMatch(m))) return false;
            if (filterQueueId is > 0 && m.QueueId != filterQueueId.Value) return false;
            if (rankedOnly && !MatchFilters.IsRankedMatch(m.QueueId, m.QueueName)) return false;
            if (resultFilter == "win" && m.Result != "胜利") return false;
            if (resultFilter == "loss" && m.Result != "失败") return false;
            return true;
        }).ToList();

        int p = Math.Max(1, page);
        int ps = Math.Clamp(pageSize, 1, 50);
        var slice = all.Skip((p - 1) * ps).Take(ps).ToList();
        var conn = FixtureDataProvider.CreateConnection();

        return Task.FromResult(new MatchHistoryPage(
            slice, p, ps, p * ps < all.Count,
            conn.Puuid, string.IsNullOrWhiteSpace(subject) ? conn.GameName : subject.Split('#')[0],
            conn.TagLine, conn.SummonerLevel, conn.PlatformId,
            conn.SoloRank, conn.FlexRank, "fixture"));
    }

    public Task<MatchSummary?> GetMatchDetailAsync(long gameId, string? subjectPuuid = null, CancellationToken ct = default)
    {
        var match = FixtureDataProvider.CreateMatches(PreviewOptions).FirstOrDefault(m => m.GameId == gameId);
        return Task.FromResult(match is null ? null : WithFixtureOutcomeLabel(match));
    }

    private static MatchSummary WithFixtureOutcomeLabel(MatchSummary m)
    {
        if (!string.IsNullOrWhiteSpace(m.OutcomeLabel)) return m;
        string label = m.IsUnfinished ? "未完成"
            : m.Result == "胜利"
                ? (m.Mvp == "MVP" || m.Performance == "carry" ? "碾压局" : m.Performance == "carried" ? "躺赢局" : "稳健局")
                : (m.Mvp == "SVP" ? "尽力局" : "惜败局");
        return m with { OutcomeLabel = label };
    }

    public Task<MatchTimeline?> GetMatchTimelineAsync(long gameId, string? selfPuuid = null, CancellationToken ct = default)
        => Task.FromResult<MatchTimeline?>(FixtureDataProvider.CreateTimeline(gameId, PreviewOptions));

    public Task<GameRecording> GetGameRecordingAsync(long gameId, CancellationToken ct = default)
        => Task.FromResult(FixtureDataProvider.CreateGameRecording(gameId, PreviewOptions));

    public Task<ReplayStatus> GetReplayStatusAsync(long gameId, string? gameVersion = null, CancellationToken ct = default)
    {
        if (gameId <= 0)
            return Task.FromResult(new ReplayStatus(false, false, "invalid", 0, Error: "无效的对局 ID"));

        if (!string.IsNullOrWhiteSpace(gameVersion))
        {
            string[] parts = gameVersion.Trim().Split('.');
            string patch = parts.Length >= 2 ? $"{parts[0]}.{parts[1]}" : parts[0];
            if (!string.Equals(patch, "16.24", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new ReplayStatus(
                    Available: true, Watchable: false, State: "patch_mismatch", DownloadProgress: 0,
                    PatchMismatch: $"{patch} ≠ 16.24"));
            }
        }

        return Task.FromResult(new ReplayStatus(Available: true, Watchable: true, State: "available", DownloadProgress: 1.0));
    }

    public Task<bool> LaunchReplayAsync(long gameId, CancellationToken ct = default)
        => Task.FromResult(gameId > 0);

    public Task<SummonerSearchResult> SearchSummonerAsync(string query, CancellationToken ct = default)
        => Task.FromResult(FixtureDataProvider.SearchSummoner(query));

    public Task<IReadOnlyList<PlayerStatSummary>> GetPlayerStatsAsync(IReadOnlyList<string> puuids, CancellationToken ct = default)
    {
        var conn = FixtureDataProvider.CreateConnection();
        var result = puuids.Select(id => new PlayerStatSummary(id, 192, conn.SoloRank, conn.FlexRank)).ToList();
        return Task.FromResult<IReadOnlyList<PlayerStatSummary>>(result);
    }

    public Task<JunglePathMap?> GetJunglePathAsync(string puuid, int championId, IReadOnlyList<long>? gameIds = null, CancellationToken ct = default)
        => Task.FromResult<JunglePathMap?>(FixtureDataProvider.CreateJunglePath(championId));

    public HiddenMmrEstimate? EstimateHiddenMmr(
        IReadOnlyList<int> lpDeltasOldToNew,
        int? currentRankScore,
        int? lobbyAverageScore = null) =>
        HiddenMmrEstimator.Estimate(lpDeltasOldToNew, currentRankScore, provisional: false, lobbyAverageScore);

    public Task<IReadOnlyList<ChampionOverview>> GetChampionsAsync(string? region = null, string? tier = null, CancellationToken ct = default)
        => GetModeChampionsAsync("ranked", region, tier, ct);

    public Task<IReadOnlyList<ChampionOverview>> GetModeChampionsAsync(string mode, string? region = null, string? tier = null, CancellationToken ct = default)
    {
        string normMode = (mode ?? "").Trim().ToLowerInvariant() switch
        {
            "aram" => "aram",
            "arena" => "arena",
            _ => "ranked"
        };
        string r = string.IsNullOrWhiteSpace(region) ? "global" : region;
        string t = normMode == "arena" ? "all" : (string.IsNullOrWhiteSpace(tier) ? "emerald_plus" : tier);

        var baseList = FixtureDataProvider.CreateChampions();
        var list = baseList.Select((c, idx) =>
        {
            double wrDelta = normMode switch
            {
                "aram" => ((idx % 5) - 2) * 0.008,
                "arena" => ((idx % 4) - 1) * 0.011,
                _ => 0
            };
            string mappedTier = normMode == "arena"
                ? $"T{1 + (idx % 4)}"
                : normMode == "aram"
                    ? $"T{1 + ((idx + 1) % 4)}"
                    : (c.Tier.StartsWith('T') ? c.Tier : $"T{c.Tier}");
            return c with
            {
                Tier = mappedTier,
                WinRate = Math.Clamp(c.WinRate + wrDelta, 0.35, 0.68),
                StatsRegion = r,
                StatsTier = t
            };
        }).ToList();
        return Task.FromResult<IReadOnlyList<ChampionOverview>>(list);
    }

    public Task<IReadOnlyList<AramBalanceEntry>> GetAramBalanceAsync(string? region = null, CancellationToken ct = default)
    {
        _ = region;
        IReadOnlyList<AramBalanceEntry> entries =
        [
            new(266, "buffed", DamageDealt: 105, DamageTaken: 95, Healing: 110),
            new(103, "buffed", DamageTaken: 95, AbilityHaste: 10),
            new(64, "mixed", DamageDealt: 105, DamageTaken: 105, EnergyRegen: 120),
            new(222, "nerfed", DamageDealt: 95, DamageTaken: 105, AttackSpeed: 97.5),
            new(412, "balanced"),
            new(134, "nerfed", DamageDealt: 95, AbilityHaste: -10),
            new(84, "buffed", DamageDealt: 105, DamageTaken: 90, Tenacity: 20),
            new(61, "nerfed", DamageDealt: 92, ShieldAmount: 85, AreaOfEffectDamage: 90)
        ];
        return Task.FromResult(entries);
    }

    public Task<IReadOnlyList<MatchupCounterEntry>> GetMatchupCountersAsync(
        int championId,
        string position,
        string? region = null,
        string? tier = null,
        CancellationToken ct = default)
    {
        _ = position; _ = region; _ = tier;
        var opponents = FixtureDataProvider.Champions
            .Where(c => c.Id != championId)
            .Take(5)
            .Select((c, idx) => new MatchupCounterEntry(
                c.Id,
                c.Name,
                Math.Round(0.45 + idx * 0.025, 3),
                Math.Round(0.42 + idx * 0.04, 3),
                1280 - idx * 140,
                IsStale: false))
            .ToList();
        return Task.FromResult<IReadOnlyList<MatchupCounterEntry>>(opponents);
    }

    public Task<ChampionBuildGuide?> GetChampionBuildGuideAsync(
        int championId,
        string mode,
        string? position = null,
        string preferredSource = "auto",
        CancellationToken ct = default)
    {
        _ = preferredSource;
        _ = ct;
        ChampionBuildGuide guide = FixtureDataProvider.CreateChampionBuildGuide(championId, mode);
        if (!string.IsNullOrWhiteSpace(position) &&
            guide.Mode is "ranked")
        {
            guide = guide with { Position = FormatUtils.NormalizePosition(position) };
        }
        return Task.FromResult<ChampionBuildGuide?>(guide);
    }

    public Task<IReadOnlyList<MayhemAugmentRankItem>> GetMayhemAugmentRankingsAsync(CancellationToken ct = default)
    {
        _ = ct;
        return Task.FromResult(FixtureDataProvider.CreateMayhemAugmentRankings());
    }

    public Task<ChampionMatchupDetail?> GetTwoSidedMatchupAsync(
        int championId,
        int opponentChampionId,
        string position,
        CancellationToken ct = default)
    {
        _ = ct;
        if (championId <= 0 || opponentChampionId <= 0 || championId == opponentChampionId)
            return Task.FromResult<ChampionMatchupDetail?>(null);

        ChampionBuildGuide guide = FixtureDataProvider.CreateChampionBuildGuide(championId, "ranked");
        string normPos = FormatUtils.NormalizePosition(position);
        if (string.IsNullOrWhiteSpace(normPos)) normPos = guide.Position;

        ChampionMatchupDetail? existing = guide.Matchups.FirstOrDefault(m => m.OpponentChampionId == opponentChampionId);
        if (existing is not null)
            return Task.FromResult<ChampionMatchupDetail?>(existing with { Position = normPos });

        string oppName = FixtureDataProvider.Champions.FirstOrDefault(c => c.Id == opponentChampionId)?.Name ?? $"#{opponentChampionId}";
        bool isJungle = string.Equals(normPos, "JUNGLE", StringComparison.OrdinalIgnoreCase);
        double wr = Math.Round(0.47 + ((championId + opponentChampionId) % 9) * 0.01, 3);
        double? lkr = isJungle ? null : Math.Round(0.46 + ((championId * 3 + opponentChampionId) % 10) * 0.01, 3);
        return Task.FromResult<ChampionMatchupDetail?>(new ChampionMatchupDetail(
            opponentChampionId,
            oppName,
            normPos,
            Games: 960,
            WinRate: wr,
            LaneKillRate: lkr,
            EnemyWinRate: Math.Round(1.0 - wr, 3),
            EnemyLaneKillRate: lkr.HasValue ? Math.Round(1.0 - lkr.Value, 3) : null,
            TwoSidedVerified: true));
    }

    public Task<MatchReviewReport?> GetMatchReviewAsync(long gameId, string? subjectPuuid = null, CancellationToken ct = default)
    {
        _ = ct;
        var matches = FixtureDataProvider.CreateMatches(PreviewOptions);
        MatchSummary? match = matches.FirstOrDefault(m => m.GameId == gameId);
        if (match is null) return Task.FromResult<MatchReviewReport?>(null);

        MatchTimeline timeline = FixtureDataProvider.CreateTimeline(gameId, PreviewOptions);
        string focus = string.IsNullOrWhiteSpace(subjectPuuid) ? "fixture-ally-2" : subjectPuuid;
        return Task.FromResult<MatchReviewReport?>(MatchReviewAnalyzer.Analyze(match, timeline, focus));
    }

    public Task<PostGameRecapModel?> GetPostGameRecapAsync(long gameId, string? subjectPuuid = null, int? lpDelta = null, CancellationToken ct = default)
    {
        _ = ct;
        var matches = FixtureDataProvider.CreateMatches(PreviewOptions);
        MatchSummary? match = matches.FirstOrDefault(m => m.GameId == gameId);
        if (match is null) return Task.FromResult<PostGameRecapModel?>(null);

        var conn = FixtureDataProvider.CreateConnection();
        string focus = string.IsNullOrWhiteSpace(subjectPuuid) ? conn.Puuid ?? "fixture-ally-2" : subjectPuuid;
        MatchTimeline timeline = FixtureDataProvider.CreateTimeline(gameId, PreviewOptions);
        int[] lpHistory = [22, -18, 24, -17, 46, -19, 23, -18, 25, -17];
        int? rankScore = HiddenMmrEstimator.RankScore(conn.SoloRank);
        HiddenMmrEstimate mmr = HiddenMmrEstimator.Estimate(lpHistory, rankScore);
        string? rankText = conn.SoloRank is { } sr ? FormatUtils.RankShort(sr.Tier, sr.Division) : null;
        return Task.FromResult<PostGameRecapModel?>(PostGameRecapEngine.BuildRecap(
            match, focus, lpDelta ?? 24, rankText, mmr, timeline));
    }

    public Task<IReadOnlyList<RecentCoplayerEntry>> GetRecentCoplayersAsync(string puuid, int limitGames = 20, CancellationToken ct = default)
    {
        _ = ct;
        string focus = string.IsNullOrWhiteSpace(puuid) ? "fixture-ally-2" : puuid;
        var matches = FixtureDataProvider.CreateMatches(PreviewOptions)
            .Take(Math.Clamp(limitGames, 1, 50))
            .ToList();
        return Task.FromResult(RecentCoplayersEngine.Compute(matches, focus, minGames: 2));
    }

    public Task<JungleAggregateReport?> GetJungleAggregateAsync(string puuid, int championId = 0, CancellationToken ct = default)
    {
        _ = ct;
        string focus = string.IsNullOrWhiteSpace(puuid) ? "fixture-ally-2" : puuid;
        JunglePathMap pathMap = FixtureDataProvider.CreateJunglePath(championId > 0 ? championId : 64);
        var matches = FixtureDataProvider.CreateMatches(PreviewOptions).Take(3).ToList();
        var samples = matches
            .Select(m => (m, FixtureDataProvider.CreateTimeline(m.GameId, PreviewOptions), focus))
            .ToList();
        return Task.FromResult<JungleAggregateReport?>(JungleAggregateEngine.Compute(pathMap, samples));
    }

    public Task<LiveRespawnStatus?> GetSelfRespawnStatusAsync(CancellationToken ct = default)
    {
        _ = ct;
        var lobby = FixtureDataProvider.CreateLobby(PreviewOptions);
        if (lobby.SelfRespawn is { } existing)
            return Task.FromResult<LiveRespawnStatus?>(existing);

        return Task.FromResult<LiveRespawnStatus?>(new LiveRespawnStatus(
            IsDead: true,
            RespawnRemainingSeconds: 18.0,
            TotalRespawnSeconds: 28.0,
            ChampionName: "九尾妖狐",
            Level: 12,
            GameTimeSeconds: 985,
            UpdatedAtUtc: DateTimeOffset.UtcNow.ToString("O")));
    }

    public Task<LiveInGameSnapshot?> GetLiveInGameSnapshotAsync(CancellationToken ct = default)
    {
        _ = ct;
        if (PreviewOptions.PhaseRoom)
            return Task.FromResult<LiveInGameSnapshot?>(null);
        return Task.FromResult<LiveInGameSnapshot?>(FixtureDataProvider.CreateLiveInGameSnapshot(PreviewOptions));
    }

    public Task<IReadOnlyList<ChampionMasteryEntry>> GetChampionMasteriesAsync(string puuid, long summonerId = 0, int topN = 5, CancellationToken ct = default)
    {
        _ = summonerId;
        _ = ct;
        var lobby = FixtureDataProvider.CreateLobby(PreviewOptions);
        PlayerProfile? player = lobby.Ally.Concat(lobby.Enemy)
            .FirstOrDefault(p => !string.IsNullOrWhiteSpace(puuid) && string.Equals(p.Puuid, puuid, StringComparison.OrdinalIgnoreCase))
            ?? lobby.Ally.FirstOrDefault();

        IReadOnlyList<ChampionMasteryEntry> items = player?.TopMasteries ?? [];
        int take = Math.Clamp(topN, 1, 50);
        return Task.FromResult<IReadOnlyList<ChampionMasteryEntry>>(items.Take(take).ToList());
    }

    public Task<ChampionAbilities?> GetChampionAbilitiesAsync(int championId, CancellationToken ct = default)
        => Task.FromResult<ChampionAbilities?>(FixtureDataProvider.CreateChampionAbilities(championId));

    public Task<ChampionAbilityValues?> GetChampionAbilityValuesAsync(int championId, string alias, CancellationToken ct = default)
        => Task.FromResult<ChampionAbilityValues?>(FixtureDataProvider.CreateChampionAbilityValues(championId));

    public Task<IReadOnlyList<EncounterRecord>> GetEncountersAsync(string? puuid = null, int limitGames = 40, long excludeGameId = 0, CancellationToken ct = default)
    {
        var all = FixtureDataProvider.CreateEncounters();
        var filtered = all.Where(e =>
            (excludeGameId <= 0 || e.GameId != excludeGameId) &&
            (string.IsNullOrWhiteSpace(puuid) || string.Equals(e.Puuid, puuid, StringComparison.OrdinalIgnoreCase))).ToList();
        return Task.FromResult<IReadOnlyList<EncounterRecord>>(filtered);
    }

    public Task<IReadOnlyList<FinalBpRecord>> GetBpHistoryAsync(CancellationToken ct = default)
    {
        _ = ct;
        var saved = _db.ListBpHistory("CQ100", "fixture-ally-2");
        if (saved.Count == 0) return Task.FromResult(FixtureDataProvider.CreateBpHistory());
        var merged = saved.Concat(
            FixtureDataProvider.CreateBpHistory()
                .Where(f => !saved.Any(s => string.Equals(s.Id, f.Id, StringComparison.OrdinalIgnoreCase))))
            .ToList();
        return Task.FromResult<IReadOnlyList<FinalBpRecord>>(merged);
    }

    public void RecordFinalBp(FinalBpRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var existing = _db.ListBpHistory("CQ100", "fixture-ally-2");
        existing.RemoveAll(r => string.Equals(r.Id, record.Id, StringComparison.OrdinalIgnoreCase));
        existing.Insert(0, record);
        _db.SaveBpHistory(existing, "CQ100", "fixture-ally-2");
    }

    public Task<FriendToolsSnapshot> GetFriendsAsync(CancellationToken ct = default)
    {
        var grpMap = _friendGroups.ToDictionary(g => g.Id);
        var enriched = _friends.Select(f =>
        {
            grpMap.TryGetValue(f.GroupId, out FriendGroup? g);
            return f with
            {
                SpectatorKey = f.CanSpectate ? "FIXTURE-SPEC-KEY-001" : null,
                GroupName = g?.Name,
                GroupPriority = g?.Priority ?? 0
            };
        }).ToList();
        return Task.FromResult(new FriendToolsSnapshot(_friendGroups, enriched));
    }

    public Task<string?> GetFriendLastGameAsync(string puuid, bool force = false, CancellationToken ct = default)
        => Task.FromResult<string?>(_friends.FirstOrDefault(f => f.Puuid == puuid)?.LastGameAt);

    public Task<FriendDeleteOutcome> DeleteFriendsAsync(IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        var results = new List<FriendDeleteResultEntry>(ids.Count);
        int deleted = 0, failed = 0;
        foreach (string id in ids)
        {
            var friend = _friends.FirstOrDefault(f => f.Id == id);
            if (friend is null)
            {
                results.Add(new(id, false, "演示名单中不存在该好友"));
                failed++;
                continue;
            }
            _friends.Remove(friend);
            _deletedFriends.Insert(0, new DeletedFriendRecord(
                friend.Id, friend.Puuid, friend.SummonerId, friend.GameName, friend.GameTag,
                friend.Icon, friend.GroupId, DateTimeOffset.UtcNow.ToString("O")));
            results.Add(new(id, true, ""));
            deleted++;
        }
        return Task.FromResult(new FriendDeleteOutcome(results, deleted, failed));
    }

    public Task<IReadOnlyList<DeletedFriendRecord>> GetDeletedFriendsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<DeletedFriendRecord>>([.._deletedFriends]);

    public async Task<bool> DeleteDeletedFriendAsync(string id, CancellationToken ct = default)
        => (await RestoreFriendAsync(id, addBack: false, ct).ConfigureAwait(false)).Ok;

    public Task<RestoreFriendResult> RestoreFriendAsync(string id, bool addBack, CancellationToken ct = default)
    {
        var rec = _deletedFriends.FirstOrDefault(d => d.Id == id);
        if (rec is null) return Task.FromResult(new RestoreFriendResult(false, "未找到该回收站记录", false, "", ""));
        _deletedFriends.Remove(rec);
        return Task.FromResult(new RestoreFriendResult(true, addBack ? "已模拟发送好友申请（需对方确认）" : "已从本地回收站移除", addBack, rec.GameName, rec.GameTag));
    }

    public Task<SpectateResult> SpectateAsync(string? puuid = null, string? query = null, CancellationToken ct = default)
    {
        bool isBuddy = !string.IsNullOrWhiteSpace(puuid) && _friends.Any(f => f.Puuid == puuid && f.CanSpectate);
        return Task.FromResult(new SpectateResult(true, isBuddy ? "演示模式：已模拟好友观战" : "演示模式：已模拟观察者模式观战", isBuddy ? "buddy" : "observe"));
    }

    public Task<ClaimSnapshot> GetClaimsAsync(CancellationToken ct = default)
    {
        var raw = FixtureDataProvider.CreateClaims();
        var remaining = raw.Items
            .Where(i => !_claimedKeys.Contains(i.Key))
            .Select(i => i.Source switch
            {
                "mission" => i with { Selections = [$"rg-{i.Id}"] },
                "reward" => i with { ParentId = $"rg-{i.Id}", Selections = [$"sel-{i.Id}-1"] },
                _ => i
            })
            .ToList();
        var sources = raw.Sources
            .Select(s => s with { Count = remaining.Count(i => i.Source == s.Source) })
            .ToList();
        return Task.FromResult(new ClaimSnapshot(remaining, sources, remaining.Count));
    }

    public Task<ClaimOutcome> ClaimAsync(string source = "all", IReadOnlyList<string>? keys = null, CancellationToken ct = default)
    {
        var raw = FixtureDataProvider.CreateClaims().Items
            .Where(i => !_claimedKeys.Contains(i.Key))
            .Where(i => source == "all" || i.Source == source)
            .Where(i => keys is null || keys.Count == 0 || keys.Contains(i.Key))
            .ToList();

        var results = new List<ClaimResultEntry>(raw.Count);
        foreach (var item in raw)
        {
            _claimedKeys.Add(item.Key);
            results.Add(new ClaimResultEntry(item.Source, item.Id, item.Title, item.Detail));
        }
        return Task.FromResult(new ClaimOutcome(results, results.Count, 0));
    }

    public Task<GameflowActionResult> ExecuteGameflowActionAsync(string action, CancellationToken ct = default)
        => Task.FromResult(new GameflowActionResult(action, true, "ChampSelect", $"演示模式：已模拟执行 {action}"));

    public IReadOnlyDictionary<string, IReadOnlyList<string>> GetPlayerTags(IReadOnlyList<string> puuids)
    {
        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string p in puuids)
        {
            var notes = _db.GetPlayerNotes("fixture-ally-2", p);
            if (notes.Count > 0) map[p] = notes;
        }
        return map;
    }

    public long UpdatePlayerTag(string targetPuuid, IReadOnlyList<string> notes)
        => _db.SavePlayerNotes("fixture-ally-2", targetPuuid, PlayerTagEngine.NormalizeNotes(notes));

    public string ExportPlayerTagsJson()
        => TagExportService.Export(_db.GetAllPlayerTags("fixture-ally-2"));

    public TagImportResult ImportPlayerTagsJson(string json)
    {
        TagImportResult parsed = TagExportService.ParseAndValidate(json);
        if (!parsed.Ok) return parsed;
        _db.UpsertTaggedPlayersBatch(parsed.Entries, selfPuuid: "fixture-ally-2");
        return parsed;
    }

    public ShortcutValidation ValidateShortcutTemplate(string template)
    {
        var sample = FixtureDataProvider.CreateLobby(PreviewOptions).Ally.FirstOrDefault();
        return ShortcutEngine.Validate(template, sample);
    }

    public Task<IReadOnlyList<string>> PreviewShortcutAsync(ShortcutDefinition shortcut, CancellationToken ct = default)
    {
        var lobby = FixtureDataProvider.CreateLobby(PreviewOptions);
        var enc = FixtureDataProvider.CreateEncounters();
        return Task.FromResult(ShortcutEngine.BuildLines(shortcut, lobby, enc, Config.Automation.ShortcutRecentGameCount, chatExpanded: false));
    }

    public Task<ShortcutSendResult> SendShortcutAsync(string shortcutId, CancellationToken ct = default)
    {
        var sc = Config.Automation.Shortcuts.FirstOrDefault(s => s.Id == shortcutId);
        if (sc is null) return Task.FromResult(new ShortcutSendResult(false, shortcutId, [], "未找到该快捷消息"));
        var lobby = FixtureDataProvider.CreateLobby(PreviewOptions);
        var enc = FixtureDataProvider.CreateEncounters();
        bool isEncounter = string.Equals(sc.Target, "encounter", StringComparison.OrdinalIgnoreCase);
        var lines = ShortcutEngine.BuildLines(sc, lobby, enc, Config.Automation.ShortcutRecentGameCount, chatExpanded: !isEncounter);
        return Task.FromResult(new ShortcutSendResult(true, shortcutId, lines));
    }

    public Task<IReadOnlyList<AutomationActionResult>> RunAutomationTickAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<AutomationActionResult>>([]);

    public IReadOnlyList<ClientLaunchEntry> GetClientInstallations()
        => FixtureDataProvider.CreateClientInstallations();

    public ClientLaunchResult LaunchClient(string? id = null)
    {
        var entry = FixtureDataProvider.CreateClientInstallations().FirstOrDefault(e => e.Id == id)
            ?? FixtureDataProvider.CreateClientInstallations()[0];
        return new ClientLaunchResult(true, "演示模式：已模拟启动客户端（不会真的启动进程）", entry.Id, entry.Label);
    }

    public Task<AssetPayload> GetAssetAsync(string kind, long id, string? path = null, CancellationToken ct = default)
    {
        // In fixture mode, fall back cleanly to CommunityDragon / DataDragon URLs without disk pollution
        string norm = (kind ?? "").Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(path) && AssetService.IsLcuAssetPath(path))
        {
            string splashUrl = AssetService.BuildCommunityDragonPathUrl(path);
            string pathMime = path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                ? "image/jpeg"
                : "image/png";
            return Task.FromResult(new AssetPayload("path", id, pathMime, [], splashUrl, "fixture"));
        }

        string? url = norm switch
        {
            "item" when id > 0 => FormatUtils.RecordingItemImageUrl((int)id),
            "champion" or "profile" or "spell" when id > 0 => AssetService.BuildCommunityDragonUrl(norm, id),
            _ => null
        };
        string mime = norm == "profile" ? "image/jpeg" : "image/png";
        return Task.FromResult(new AssetPayload(kind ?? norm, id, mime, [], url, "fixture"));
    }

    public Task<AnnouncementNotice?> GetAnnouncementAsync(bool force = false, CancellationToken ct = default)
        => Task.FromResult<AnnouncementNotice?>(FixtureDataProvider.CreateAnnouncement());

    public Task<CnPatchNote?> GetLatestPatchNoteAsync(CancellationToken ct = default)
        => Task.FromResult<CnPatchNote?>(new CnPatchNote(
            "26.24",
            DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeSeconds(),
            "26.24 版本更新公告（演示数据）",
            [
                "九尾妖狐 · 加强：Q 欺诈宝珠返程基础伤害小幅上调",
                "盲僧 · 调整：W 前期冷却时间微调以平衡野区节奏",
                "暴走萝莉 · 削弱：Q 轻机枪满层攻速加成下调"
            ],
            IsFresh: true,
            Source: "fixture"));

    public Task<ReleaseUpdate?> CheckUpdateAsync(CancellationToken ct = default)
        => Task.FromResult<ReleaseUpdate?>(FixtureDataProvider.CreateSampleUpdate());

    public async Task<bool> ExportMatchAsync(MatchSummary match, string targetPath, CancellationToken ct = default)
    {
        try
        {
            string? dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            string json = MatchExportFormatter.FormatJson(match);
            await File.WriteAllTextAsync(targetPath, json, Encoding.UTF8, ct).ConfigureAwait(false);
            return true;
        }
        catch { return false; }
    }

    public async Task<bool> ExportMatchCsvAsync(MatchSummary match, string targetPath, CancellationToken ct = default)
    {
        try
        {
            string? dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            string csv = MatchExportFormatter.FormatCsv(match);
            await File.WriteAllTextAsync(targetPath, csv, Encoding.UTF8, ct).ConfigureAwait(false);
            return true;
        }
        catch { return false; }
    }

    public IReadOnlyList<FailedRequestEntry> GetRecentHttpFailures() => [];

    // v4.1 Full Feature Suite

    public Task<IReadOnlyList<ChampionSkinEntry>> GetChampionSkinsAsync(int championId, CancellationToken ct = default)
        => Task.FromResult(FixtureDataProvider.CreateChampionSkins(championId));

    public Task<ClientActionResult> SetProfileBackgroundAsync(int skinId, CancellationToken ct = default)
    {
        if (skinId <= 0)
            return Task.FromResult(new ClientActionResult(false, "请选择有效的皮肤背景 ID"));
        _fixtureBackgroundSkinId = skinId;
        return Task.FromResult(new ClientActionResult(true, "演示模式：已更新生涯背景皮肤", $"skinId={skinId}"));
    }

    public Task<ChatPresenceState?> GetMyPresenceAsync(CancellationToken ct = default)
        => Task.FromResult<ChatPresenceState?>(_fixturePresence);

    public Task<ClientActionResult> UpdateMyPresenceAsync(ChatPresenceState state, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        _fixturePresence = state;
        return Task.FromResult(new ClientActionResult(true, "演示模式：已更新在线状态与签名"));
    }

    public Task<ClientActionResult> CustomizeProfileAsync(ProfileCustomizeRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var applied = new List<string>();
        if (request.BackgroundSkinId is > 0)
        {
            _fixtureBackgroundSkinId = request.BackgroundSkinId.Value;
            applied.Add("生涯背景");
        }
        if (request.ProfileIconId is > 0)
            applied.Add("召唤师头像");
        if (request.ClearChallengeTokens || request.ChallengeIds is not null || request.TitleId is not null)
            applied.Add(request.ClearChallengeTokens ? "已清空勋章/称号" : "勋章与称号");
        if (request.RankedTier is not null || request.RankedDivision is not null)
        {
            _fixturePresence = _fixturePresence with
            {
                RankedTier = request.RankedTier ?? _fixturePresence.RankedTier,
                RankedDivision = request.RankedDivision ?? _fixturePresence.RankedDivision
            };
            applied.Add("段位展示");
        }
        if (applied.Count == 0)
            return Task.FromResult(new ClientActionResult(false, "未指定任何资料修改项"));
        return Task.FromResult(new ClientActionResult(true, $"演示模式：资料已更新（{string.Join("、", applied)}）", $"bg={_fixtureBackgroundSkinId}"));
    }

    public Task<ClientActionResult> ApplyRunePageAsync(BuildRuneSet runes, string championName, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runes);
        int[] perkIds = LcuPersonalizeClient.BuildSelectedPerkIds(runes);
        if (runes.PrimaryStyleId <= 0 || runes.SubStyleId <= 0 || perkIds.Length == 0)
            return Task.FromResult(new ClientActionResult(false, "符文数据不完整，无法应用"));
        _fixtureLastRunePage = LcuPersonalizeClient.BuildRunePageName(championName);
        return Task.FromResult(new ClientActionResult(true, $"演示模式：已应用符文页 {_fixtureLastRunePage}"));
    }

    public Task<ClientActionResult> ApplySummonerSpellsAsync(int spell1Id, int spell2Id, bool flashOnD, CancellationToken ct = default)
    {
        if (spell1Id <= 0 || spell2Id <= 0 || spell1Id == spell2Id)
            return Task.FromResult(new ClientActionResult(false, "召唤师技能配置无效"));
        (int s1, int s2) = LcuPersonalizeClient.NormalizeSpellSlots(spell1Id, spell2Id, flashOnD);
        string slotHint = s1 == DomainConstants.FlashSpellId ? "闪现在 D" : s2 == DomainConstants.FlashSpellId ? "闪现在 F" : "已按顺序应用";
        return Task.FromResult(new ClientActionResult(true, $"演示模式：已应用召唤师技能（{slotHint}）", $"spell1Id={s1},spell2Id={s2}"));
    }

    public Task<IReadOnlyList<LootItemSummary>> GetLootItemsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<LootItemSummary>>([.. _fixtureLoot]);

    public Task<ClientActionResult> ExecuteDisenchantPlanAsync(LootDisenchantPlan plan, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Items.Count == 0)
            return Task.FromResult(new ClientActionResult(false, "当前分解计划为空"));

        int removedUnits = 0;
        foreach (LootDisenchantPlanItem item in plan.Items)
        {
            int idx = _fixtureLoot.FindIndex(l =>
                string.Equals(l.LootId, item.LootId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(l.LootName, item.LootName, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) continue;

            LootItemSummary current = _fixtureLoot[idx];
            int take = Math.Clamp(item.RepeatCount, 0, current.Count);
            if (take <= 0) continue;
            removedUnits += take;
            if (take >= current.Count) _fixtureLoot.RemoveAt(idx);
            else _fixtureLoot[idx] = current with { Count = current.Count - take };
        }

        _fixtureBlueEssence += plan.TotalBlueEssence;
        return Task.FromResult(new ClientActionResult(
            true,
            $"演示模式：已分解 {removedUnits} 件战利品（+{plan.TotalBlueEssence} 蓝精萃 / +{plan.TotalOrangeEssence} 橙精萃）"));
    }

    public Task<ClientActionResult> OpenLootBoxAsync(string lootName, string recipeName, int repeat = 1, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(lootName) || string.IsNullOrWhiteSpace(recipeName))
            return Task.FromResult(new ClientActionResult(false, "战利品配方参数不完整"));

        int safeRepeat = Math.Max(1, repeat);
        int idx = _fixtureLoot.FindIndex(l =>
            string.Equals(l.LootId, lootName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(l.LootName, lootName, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            LootItemSummary cur = _fixtureLoot[idx];
            if (safeRepeat >= cur.Count) _fixtureLoot.RemoveAt(idx);
            else _fixtureLoot[idx] = cur with { Count = cur.Count - safeRepeat };
        }
        return Task.FromResult(new ClientActionResult(true, $"演示模式：已开启 {lootName} ×{safeRepeat}", recipeName));
    }

    public Task<(int CurrentBe, IReadOnlyList<StoreChampionOffer> Offers)> GetStoreChampionOffersAsync(CancellationToken ct = default)
        => Task.FromResult((_fixtureBlueEssence, FixtureDataProvider.CreateStoreChampionOffers()));

    public Task<ClientActionResult> Create5v5PracticeToolAsync(string? lobbyName = null, CancellationToken ct = default)
    {
        string safeName = string.IsNullOrWhiteSpace(lobbyName) ? "LolDesktop 5v5 训练营" : lobbyName.Trim();
        return Task.FromResult(new ClientActionResult(true, $"演示模式：已模拟创建 5v5 训练营「{safeName}」"));
    }

    public Task<IReadOnlyList<InhousePlayerEntry>> GetInhouseRosterAsync(CancellationToken ct = default)
        => Task.FromResult(FixtureDataProvider.CreateInhouseRoster());

    public bool IsStreamingAppRunning() => false;

    public AiCoachReport? GetCachedAiCoachReport(long gameId, string? subjectPuuid = null, string style = "pro")
    {
        string focus = string.IsNullOrWhiteSpace(subjectPuuid) ? "fixture-ally-2" : subjectPuuid.Trim();
        string norm = AiCoachPromptBuilder.NormalizeStyle(style);
        string key = AiCoachClient.BuildCacheKey(gameId, focus, norm);
        return _fixtureAiCoachCache.TryGetValue(key, out AiCoachReport? cached) ? cached : null;
    }

    public async Task<AiCoachReport> GenerateAiCoachReportAsync(
        long gameId,
        string? subjectPuuid = null,
        Action<string>? onDelta = null,
        bool forceRefresh = false,
        CancellationToken ct = default,
        string style = "pro")
    {
        string focus = string.IsNullOrWhiteSpace(subjectPuuid) ? "fixture-ally-2" : subjectPuuid.Trim();
        string norm = AiCoachPromptBuilder.NormalizeStyle(style);
        string key = AiCoachClient.BuildCacheKey(gameId, focus, norm);
        if (!forceRefresh && _fixtureAiCoachCache.TryGetValue(key, out AiCoachReport? cached))
        {
            onDelta?.Invoke(cached.MarkdownBody);
            return cached;
        }

        IReadOnlyList<DeskPersona>? trio = norm == "desk" ? AiCoachPromptBuilder.PickRandomDeskTrio() : null;
        AiCoachReport sample = FixtureDataProvider.CreateSampleAiCoachReport(gameId, norm, trio) with
        {
            SubjectPuuid = focus,
            CreatedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
            Style = norm
        };

        if (onDelta is not null)
        {
            const int chunkSize = 48;
            string body = sample.MarkdownBody;
            for (int i = 0; i < body.Length; i += chunkSize)
            {
                ct.ThrowIfCancellationRequested();
                int len = Math.Min(chunkSize, body.Length - i);
                onDelta(body.Substring(i, len));
                await Task.Delay(5, ct).ConfigureAwait(false);
            }
        }

        _fixtureAiCoachCache[key] = sample;
        return sample;
    }

    public Task<ClimbTrajectoryReport> GetClimbTrajectoryAsync(string? puuid = null, int limitGames = 30, CancellationToken ct = default)
    {
        _ = puuid;
        var matches = FixtureDataProvider.CreateClimbTrajectoryMatches()
            .Take(Math.Clamp(limitGames, 1, 50))
            .ToList();
        var conn = FixtureDataProvider.CreateConnection();
        int? rankScore = HiddenMmrEstimator.RankScore(conn.SoloRank);
        int[] lpDeltas = [22, -18, 24, -17, 46, -19, 23, -18, 25, -17];
        HiddenMmrEstimate mmr = HiddenMmrEstimator.Estimate(lpDeltas, rankScore, provisional: false, lobbyAverageScore: 2240);
        return Task.FromResult(ClimbTrajectoryEngine.Compute(
            matches,
            mmr,
            rankScore,
            lpSnapshots: null,
            lobbyBaselineMmr: 2240,
            localOffset: TimeSpan.FromHours(8)));
    }

    public Task<IReadOnlyList<HighlightBookmark>> GetHighlightBookmarksAsync(long gameId, string? subjectPuuid = null, CancellationToken ct = default)
    {
        var match = FixtureDataProvider.CreateMatches(PreviewOptions).FirstOrDefault(m => m.GameId == gameId);
        if (match is null)
            return Task.FromResult(FixtureDataProvider.CreateHighlightBookmarks(gameId));

        string focus = string.IsNullOrWhiteSpace(subjectPuuid) ? "fixture-ally-2" : subjectPuuid.Trim();
        MatchTimeline timeline = FixtureDataProvider.CreateTimeline(gameId, PreviewOptions);
        MatchReviewReport review = MatchReviewAnalyzer.Analyze(match, timeline, focus);
        IReadOnlyList<HighlightBookmark> extracted = HighlightBookmarkEngine.Extract(match, timeline, review, focus);
        return Task.FromResult(extracted.Count > 0 ? extracted : FixtureDataProvider.CreateHighlightBookmarks(gameId));
    }

    public Task<string?> GetReplaysDirectoryAsync(CancellationToken ct = default)
        => Task.FromResult<string?>(Path.Combine(Paths.AppDataPath, "Replays"));

    public Task<IReadOnlyList<DuoSynergyHint>> GetDuoSynergiesAsync(IReadOnlyList<PlayerProfile> allyPlayers, string? selfPuuid = null, CancellationToken ct = default)
    {
        IReadOnlyList<EncounterRecord> encounters = FixtureDataProvider.CreateEncounters();
        IReadOnlyList<DuoSynergyHint> hints = DuoSynergyEngine.Analyze(encounters, allyPlayers, selfPuuid ?? "fixture-ally-2");
        return Task.FromResult(hints.Count > 0 ? hints : FixtureDataProvider.CreateDuoSynergies());
    }

    public void Dispose() { }
}

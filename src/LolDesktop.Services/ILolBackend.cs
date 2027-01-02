using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic.Tags;

namespace LolDesktop.Services;

/// <summary>
/// Unified in-process backend contract (eliminates the old Zig ↔ WebView2 45-command JSON IPC bridge!).
/// Implemented by both <see cref="LiveBackendService"/> and <see cref="FixtureBackendService"/>.
/// </summary>
public interface ILolBackend : IDisposable
{
    DataMode Mode { get; }
    AppConfig Config { get; }
    AppPaths Paths { get; }
    FixturePreviewOptions PreviewOptions { get; }

    event Action<LcuEventMessage>? LcuEventReceived;
    event Action<string>? ShortcutTriggered;
    event Action<ConnectionState>? ConnectionChanged;

    void SaveConfig(AppConfig config);
    UiPreferences GetUiPreferences();
    void SaveUiPreferences(UiPreferences prefs);
    void SetPreviewOptions(FixturePreviewOptions options);
    void SetShortcutCapture(bool capturing);

    Task<ConnectionState> RefreshConnectionAsync(CancellationToken ct = default);
    Task<DashboardSnapshot> GetDashboardAsync(CancellationToken ct = default);
    Task<LiveLobby> GetLiveLobbyAsync(CancellationToken ct = default);
    Task<LiveLobby> GetLiveRosterAsync(CancellationToken ct = default);

    Task<MatchHistoryPage> GetMatchHistoryAsync(string? subject = null, int page = 1, int pageSize = 10, CancellationToken ct = default);
    Task<MatchHistoryPage> GetMatchHistoryFilteredAsync(string? subject, int page, int pageSize, MatchFilterOptions? filters, CancellationToken ct = default);
    Task<MatchSummary?> GetMatchDetailAsync(long gameId, string? subjectPuuid = null, CancellationToken ct = default);
    Task<MatchTimeline?> GetMatchTimelineAsync(long gameId, string? selfPuuid = null, CancellationToken ct = default);
    Task<GameRecording> GetGameRecordingAsync(long gameId, CancellationToken ct = default);
    Task<ReplayStatus> GetReplayStatusAsync(long gameId, string? gameVersion = null, CancellationToken ct = default);
    Task<bool> LaunchReplayAsync(long gameId, CancellationToken ct = default);

    Task<SummonerSearchResult> SearchSummonerAsync(string query, CancellationToken ct = default);
    Task<IReadOnlyList<PlayerStatSummary>> GetPlayerStatsAsync(IReadOnlyList<string> puuids, CancellationToken ct = default);
    Task<JunglePathMap?> GetJunglePathAsync(string puuid, int championId, IReadOnlyList<long>? gameIds = null, CancellationToken ct = default);
    HiddenMmrEstimate? EstimateHiddenMmr(IReadOnlyList<int> lpDeltasOldToNew, int? currentRankScore, int? lobbyAverageScore = null);

    Task<IReadOnlyList<ChampionOverview>> GetChampionsAsync(string? region = null, string? tier = null, CancellationToken ct = default);
    Task<IReadOnlyList<ChampionOverview>> GetModeChampionsAsync(string mode, string? region = null, string? tier = null, CancellationToken ct = default);
    Task<IReadOnlyList<AramBalanceEntry>> GetAramBalanceAsync(string? region = null, CancellationToken ct = default);
    Task<IReadOnlyList<MatchupCounterEntry>> GetMatchupCountersAsync(int championId, string position, string? region = null, string? tier = null, CancellationToken ct = default);
    Task<ChampionBuildGuide?> GetChampionBuildGuideAsync(int championId, string mode, string? position = null, string preferredSource = "auto", CancellationToken ct = default);
    Task<IReadOnlyList<MayhemAugmentRankItem>> GetMayhemAugmentRankingsAsync(CancellationToken ct = default);
    Task<ChampionMatchupDetail?> GetTwoSidedMatchupAsync(int championId, int opponentChampionId, string position, CancellationToken ct = default);
    Task<MatchReviewReport?> GetMatchReviewAsync(long gameId, string? subjectPuuid = null, CancellationToken ct = default);
    Task<PostGameRecapModel?> GetPostGameRecapAsync(long gameId, string? subjectPuuid = null, int? lpDelta = null, CancellationToken ct = default);
    Task<IReadOnlyList<RecentCoplayerEntry>> GetRecentCoplayersAsync(string puuid, int limitGames = 20, CancellationToken ct = default);
    Task<JungleAggregateReport?> GetJungleAggregateAsync(string puuid, int championId = 0, CancellationToken ct = default);
    Task<LiveRespawnStatus?> GetSelfRespawnStatusAsync(CancellationToken ct = default);
    Task<LiveInGameSnapshot?> GetLiveInGameSnapshotAsync(CancellationToken ct = default);
    Task<IReadOnlyList<ChampionMasteryEntry>> GetChampionMasteriesAsync(string puuid, long summonerId = 0, int topN = 5, CancellationToken ct = default);
    Task<ChampionAbilities?> GetChampionAbilitiesAsync(int championId, CancellationToken ct = default);
    Task<ChampionAbilityValues?> GetChampionAbilityValuesAsync(int championId, string alias, CancellationToken ct = default);

    Task<IReadOnlyList<EncounterRecord>> GetEncountersAsync(string? puuid = null, int limitGames = 40, long excludeGameId = 0, CancellationToken ct = default);
    Task<IReadOnlyList<FinalBpRecord>> GetBpHistoryAsync(CancellationToken ct = default);
    void RecordFinalBp(FinalBpRecord record);

    Task<FriendToolsSnapshot> GetFriendsAsync(CancellationToken ct = default);
    Task<string?> GetFriendLastGameAsync(string puuid, bool force = false, CancellationToken ct = default);
    Task<FriendDeleteOutcome> DeleteFriendsAsync(IReadOnlyList<string> ids, CancellationToken ct = default);
    Task<IReadOnlyList<DeletedFriendRecord>> GetDeletedFriendsAsync(CancellationToken ct = default);
    Task<bool> DeleteDeletedFriendAsync(string id, CancellationToken ct = default);
    Task<RestoreFriendResult> RestoreFriendAsync(string id, bool addBack, CancellationToken ct = default);
    Task<SpectateResult> SpectateAsync(string? puuid = null, string? query = null, CancellationToken ct = default);

    Task<ClaimSnapshot> GetClaimsAsync(CancellationToken ct = default);
    Task<ClaimOutcome> ClaimAsync(string source = "all", IReadOnlyList<string>? keys = null, CancellationToken ct = default);
    Task<GameflowActionResult> ExecuteGameflowActionAsync(string action, CancellationToken ct = default);

    IReadOnlyDictionary<string, IReadOnlyList<string>> GetPlayerTags(IReadOnlyList<string> puuids);
    long UpdatePlayerTag(string targetPuuid, IReadOnlyList<string> notes);
    string ExportPlayerTagsJson();
    TagImportResult ImportPlayerTagsJson(string json);

    ShortcutValidation ValidateShortcutTemplate(string template);
    Task<IReadOnlyList<string>> PreviewShortcutAsync(ShortcutDefinition shortcut, CancellationToken ct = default);
    Task<ShortcutSendResult> SendShortcutAsync(string shortcutId, CancellationToken ct = default);
    Task<IReadOnlyList<AutomationActionResult>> RunAutomationTickAsync(CancellationToken ct = default);

    IReadOnlyList<ClientLaunchEntry> GetClientInstallations();
    ClientLaunchResult LaunchClient(string? id = null);

    Task<AssetPayload> GetAssetAsync(string kind, long id, string? path = null, CancellationToken ct = default);
    Task<AnnouncementNotice?> GetAnnouncementAsync(bool force = false, CancellationToken ct = default);
    Task<CnPatchNote?> GetLatestPatchNoteAsync(CancellationToken ct = default);
    Task<ReleaseUpdate?> CheckUpdateAsync(CancellationToken ct = default);
    Task<bool> ExportMatchAsync(MatchSummary match, string targetPath, CancellationToken ct = default);
    Task<bool> ExportMatchCsvAsync(MatchSummary match, string targetPath, CancellationToken ct = default);
    IReadOnlyList<FailedRequestEntry> GetRecentHttpFailures();

    // v4.1 Full Feature Suite (A1–A4 Personalize, B5–B7 Loot/Inhouse/Privacy, C8–C11 AI/Analytics/Synergy)
    Task<IReadOnlyList<ChampionSkinEntry>> GetChampionSkinsAsync(int championId, CancellationToken ct = default);
    Task<ClientActionResult> SetProfileBackgroundAsync(int skinId, CancellationToken ct = default);
    Task<ChatPresenceState?> GetMyPresenceAsync(CancellationToken ct = default);
    Task<ClientActionResult> UpdateMyPresenceAsync(ChatPresenceState state, CancellationToken ct = default);
    Task<ClientActionResult> CustomizeProfileAsync(ProfileCustomizeRequest request, CancellationToken ct = default);
    Task<ClientActionResult> ApplyRunePageAsync(BuildRuneSet runes, string championName, CancellationToken ct = default);
    Task<ClientActionResult> ApplySummonerSpellsAsync(int spell1Id, int spell2Id, bool flashOnD, CancellationToken ct = default);
    Task<IReadOnlyList<LootItemSummary>> GetLootItemsAsync(CancellationToken ct = default);
    Task<ClientActionResult> ExecuteDisenchantPlanAsync(LootDisenchantPlan plan, CancellationToken ct = default);
    Task<ClientActionResult> OpenLootBoxAsync(string lootName, string recipeName, int repeat = 1, CancellationToken ct = default);
    Task<(int CurrentBe, IReadOnlyList<StoreChampionOffer> Offers)> GetStoreChampionOffersAsync(CancellationToken ct = default);
    Task<ClientActionResult> Create5v5PracticeToolAsync(string? lobbyName = null, CancellationToken ct = default);
    Task<IReadOnlyList<InhousePlayerEntry>> GetInhouseRosterAsync(CancellationToken ct = default);
    bool IsStreamingAppRunning();
    AiCoachReport? GetCachedAiCoachReport(long gameId, string? subjectPuuid = null, string style = "pro");
    Task<AiCoachReport> GenerateAiCoachReportAsync(long gameId, string? subjectPuuid = null, Action<string>? onDelta = null, bool forceRefresh = false, CancellationToken ct = default, string style = "pro");
    Task<ClimbTrajectoryReport> GetClimbTrajectoryAsync(string? puuid = null, int limitGames = 30, CancellationToken ct = default);
    Task<IReadOnlyList<HighlightBookmark>> GetHighlightBookmarksAsync(long gameId, string? subjectPuuid = null, CancellationToken ct = default);
    Task<string?> GetReplaysDirectoryAsync(CancellationToken ct = default);
    Task<IReadOnlyList<DuoSynergyHint>> GetDuoSynergiesAsync(IReadOnlyList<PlayerProfile> allyPlayers, string? selfPuuid = null, CancellationToken ct = default);
}

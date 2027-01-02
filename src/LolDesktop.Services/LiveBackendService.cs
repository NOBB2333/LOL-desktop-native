using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Core.Logic.Analytics;
using LolDesktop.Core.Logic.Champions;
using LolDesktop.Core.Logic.Encounters;
using LolDesktop.Core.Logic.Live;
using LolDesktop.Core.Logic.Matches;
using LolDesktop.Core.Logic.Shortcuts;
using LolDesktop.Core.Logic.Tags;
using LolDesktop.Core.Serialization;
using LolDesktop.Core.Storage;
using LolDesktop.Lcu;
using LolDesktop.Platform.Common;
using CoreLcuEventMessage = LolDesktop.Core.Domain.LcuEventMessage;
using TransportLcuEventMessage = LolDesktop.Lcu.LcuEventMessage;

namespace LolDesktop.Services;

/// <summary>
/// Full production <see cref="ILolBackend"/> implementation wired to LCU HTTP/WebSocket,
/// Tencent SGP fallback, AssetService, OP.GG, CommunityDragon, SQLite WAL storage,
/// Win32 process/input/hotkey/launcher adapters, recording engine, and automation engine.
/// Fully NativeAOT-compatible (uses <see cref="JsonDocument"/> and <see cref="LolJsonContext"/> only).
/// </summary>
public sealed class LiveBackendService : ILolBackend
{
    public const long DodgeSentinelChampionId = 1145141919810L;
    public const int MaxPlayerStatsConcurrency = 10;
    public const int MatchCacheLimit = 60;
    public const int MatchCacheTtlSeconds = 60 * 60 * 24;
    public const int FriendLastGameTtlSeconds = 6 * 60 * 60;
    public const int FriendDeleteLimit = 200;
    public const int ClaimItemLimit = 50;
    public const int MaxHistoryFilterScanGames = 100;
    public const int LpSnapshotHistoryLimit = 25;

    private sealed record ChampionCatalogItem(int Id, string Name, string Alias, string Title, IReadOnlyList<string> Roles);
    private sealed record OpggChampStat(string Tier, double WinRate, double PickRate, double BanRate, double Kda, IReadOnlyList<string> Roles);
    private sealed record ClaimPlan(
        string Key,
        string Source,
        string SourceLabel,
        string Id,
        string Title,
        string Detail,
        string? IconUrl,
        IReadOnlyList<string> Selections,
        string ParentId,
        int Count);
    private sealed record ChampSelectParseMeta(
        string? TimerPhase,
        double? RemainingSeconds,
        bool AllLocked,
        int? AllyTeamId);

    private readonly LolDatabase _db;
    private readonly LcuHttpClient _http;
    private readonly LcuWebSocketClient _ws;
    private readonly AssetService _assets;
    private readonly OpggClient _opgg;
    private readonly Qq101Client _qq101;
    private readonly SgpGsmClient _sgpGsm;
    private readonly LiveClientDataRespawnClient _respawnClient;
    private readonly ChampSelectHandoffStore _handoffStore;
    private readonly CDragonClient _cdragon;
    private readonly HeroListClient _heroList;
    private readonly CnPatchNotesClient _patchNotes;
    private readonly AnnouncementService _announcements;
    private readonly UpdateCheckService _updates;
    private readonly IProcessLockfileProbe _processProbe;
    private readonly IInputSender _inputSender;
    private readonly IGlobalHotkeyService _hotkeys;
    private readonly IClientLauncher _launcher;
    private readonly GameRecordingEngine _recording = new();
    private readonly AutomationEngine _automation = new();
    private readonly AiCoachClient _aiCoach = new();
    private readonly Lock _streamingProbeGate = new();
    private long _streamingProbeLastTicks;
    private bool _streamingProbeCachedResult;
    private readonly bool _ownsHttp;
    private readonly bool _ownsWs;
    private readonly bool _ownsHotkeys;

    private readonly Lock _stateGate = new();
    private ConnectionState _connection = ConnectionState.Disconnected();
    private LiveLobby? _lastLobby;
    private LiveLoadingProgress? _loadingProgress;
    private int _heroListSynced;
    private bool _hasLobbyFingerprint;
    private long _lastLobbyFingerprint;
    private long _lobbyVersion;
    private CancellationTokenSource? _wsPumpCts;
    private Task? _wsPumpTask;
    private string _cachedPatch = "";
    private string _catalogPatch = "";
    private Dictionary<int, ChampionCatalogItem> _championCatalog = [];
    private Dictionary<string, int> _championIdByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<int, double> _physicalShareByChampion = new();
    private readonly Dictionary<string, string> _locatedSgpByPuuid = new(StringComparer.OrdinalIgnoreCase);
    private readonly SgpTtlCache<string, string> _locatedSgpTtlCache = new(SgpClient.DefaultLocatedServerTtl, maxEntries: 512, StringComparer.OrdinalIgnoreCase);
    private readonly SgpTtlCache<string, string> _puuidByRiotIdCache = new(SgpClient.DefaultHotCacheTtl, maxEntries: 256, StringComparer.OrdinalIgnoreCase);
    private readonly SgpTtlCache<string, SummonerSearchResult> _searchHotCache = new(SgpClient.DefaultHotCacheTtl, maxEntries: 256, StringComparer.OrdinalIgnoreCase);
    private readonly SgpRequestCoalescer<string, SummonerSearchResult> _searchCoalescer = new(StringComparer.OrdinalIgnoreCase);
    private readonly SgpTtlCache<string, MatchHistoryPage> _historyPageCache = new(SgpClient.DefaultHistoryPageCacheTtl, maxEntries: 128, StringComparer.OrdinalIgnoreCase);
    private readonly SgpRequestCoalescer<string, MatchHistoryPage> _historyPageCoalescer = new(StringComparer.OrdinalIgnoreCase);
    private readonly SgpTtlCache<string, (List<MatchSummary> Matches, string Source)> _lcuWindowCache = new(SgpClient.DefaultHistoryPageCacheTtl, maxEntries: 64, StringComparer.OrdinalIgnoreCase);
    private readonly SgpRequestCoalescer<string, (List<MatchSummary> Matches, string Source)> _lcuWindowCoalescer = new(StringComparer.OrdinalIgnoreCase);
    private readonly SgpTtlCache<long, MatchSummary> _matchDetailMemCache = new(TimeSpan.FromMinutes(10), maxEntries: 256);
    private readonly SgpRequestCoalescer<long, MatchSummary?> _matchDetailCoalescer = new();
    private readonly SgpRequestCoalescer<string, string?> _rsoTokenCoalescer = new(StringComparer.Ordinal);
    private readonly Lock _friendsCacheGate = new();
    private (long FetchedAtMs, FriendToolsSnapshot Snapshot)? _friendsMemCache;
    private const int LcuFullWindowEndIndex = 49;
    private const int LcuFullWindowCount = LcuFullWindowEndIndex + 1;
    private static readonly TimeSpan FriendsSearchCacheTtl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan EmptySearchCacheTtl = TimeSpan.FromSeconds(15);
    private readonly HashSet<long> _recordedBpGameIds = [];
    private static readonly long AbilityValuesNegativeTtlTicks = Stopwatch.Frequency * 5L * 60L;
    private readonly ConcurrentDictionary<int, ChampionAbilities> _abilitiesMemCache = new();
    private readonly ConcurrentDictionary<string, ChampionAbilityValues> _abilityValuesMemCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<int, Task<ChampionAbilities?>> _abilitiesInFlight = new();
    private readonly ConcurrentDictionary<string, Task<ChampionAbilityValues?>> _abilityValuesInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _abilityValuesNegativeCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan MasteryCacheTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MasteryEmptyCacheTtl = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan GsmCacheTtl = TimeSpan.FromHours(2);
    private static readonly TimeSpan GsmMissCooldown = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AramBalanceMemTtl = TimeSpan.FromHours(2);
    private static readonly long RsoTokenTtlTicks = Stopwatch.Frequency * 5L * 60L;
    private static readonly TimeSpan ChampSelectDebounceDelay = TimeSpan.FromMilliseconds(150);
    private const int MatchReviewCacheLimit = 64;
    private const int SurrenderCacheLimit = 500;
    private readonly ConcurrentDictionary<string, (DateTimeOffset FetchedAt, IReadOnlyList<ChampionMasteryEntry> Items)> _masteryCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<long, (DateTimeOffset FetchedAt, GsmMatchSnapshot? Snapshot)> _gsmCache = new();
    private readonly ConcurrentDictionary<long, (bool? Surrender, bool? EarlySurrender)> _surrenderByGameId = new();
    private readonly Lock _reviewCacheGate = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, MatchReviewReport Report)>> _reviewCacheMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Key, MatchReviewReport Report)> _reviewCacheLru = new();
    private readonly Lock _debounceGate = new();
    private CancellationTokenSource? _champSelectDebounceCts;
    private IReadOnlyDictionary<int, AramBalanceEntry> _aramBalanceById = new Dictionary<int, AramBalanceEntry>();
    private long _aramBalanceLastFetchTicks;
    private int _aramBalanceRefreshing;
    private readonly Lock _itemNameGate = new();
    private IReadOnlyDictionary<int, string>? _itemNameMap;
    private bool _itemNameLoadAttempted;
    private readonly Lock _rsoTokenGate = new();
    private string? _cachedRsoToken;
    private long _cachedRsoTokenAtTicks;
    private bool _disposed;

    public DataMode Mode => DataMode.Live;
    public AppConfig Config { get; private set; }
    public AppPaths Paths { get; }
    public FixturePreviewOptions PreviewOptions { get; private set; } = new();

    public event Action<CoreLcuEventMessage>? LcuEventReceived;
    public event Action<string>? ShortcutTriggered;
    public event Action<ConnectionState>? ConnectionChanged;

    public LiveBackendService(
        LolDatabase db,
        AppPaths paths,
        LcuHttpClient? http = null,
        LcuWebSocketClient? ws = null,
        IProcessLockfileProbe? processProbe = null,
        IInputSender? inputSender = null,
        IGlobalHotkeyService? hotkeys = null,
        IClientLauncher? launcher = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        Paths = paths ?? throw new ArgumentNullException(nameof(paths));
        Config = _db.LoadConfig();

        _ownsHttp = http is null;
        _http = http ?? new LcuHttpClient(defaultTimeout: TimeSpan.FromSeconds(Config.Providers.RequestTimeoutSeconds));

        _ownsWs = ws is null;
        _ws = ws ?? new LcuWebSocketClient();

        _assets = new AssetService(_http, _db);
        _opgg = new OpggClient(_http, _db);
        _qq101 = new Qq101Client(_http, _db);
        _sgpGsm = new SgpGsmClient();
        _respawnClient = new LiveClientDataRespawnClient(_http);
        _handoffStore = new ChampSelectHandoffStore();
        _cdragon = new CDragonClient(_http, _db);
        _heroList = new HeroListClient(_http, _db);
        _patchNotes = new CnPatchNotesClient(_http, _db);
        _announcements = new AnnouncementService(_http, _db);
        _updates = new UpdateCheckService(_http);

        _processProbe = processProbe ?? PlatformFactory.CreateProcessProbe();
        _inputSender = inputSender ?? PlatformFactory.CreateInputSender();
        _ownsHotkeys = hotkeys is null;
        _hotkeys = hotkeys ?? PlatformFactory.CreateGlobalHotkeyService();
        _launcher = launcher ?? PlatformFactory.CreateClientLauncher();

        _hotkeys.HotkeyTriggered += OnHotkeyTriggered;
        ApplyHotkeyBindings(Config);
        LoadCachedChampionCatalog();
    }

    public void SaveConfig(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _db.SaveConfig(config);
        Config = config;
        int timeoutSec = Math.Clamp(config.Providers.RequestTimeoutSeconds <= 0 ? 6 : config.Providers.RequestTimeoutSeconds, 1, 30);
        _http.SetDefaultTimeout(TimeSpan.FromSeconds(timeoutSec));
        ApplyHotkeyBindings(config);
    }

    public UiPreferences GetUiPreferences() => _db.GetUiPreferences();

    public void SaveUiPreferences(UiPreferences prefs)
    {
        ArgumentNullException.ThrowIfNull(prefs);
        _db.SaveUiPreferences(prefs);
    }

    public void SetPreviewOptions(FixturePreviewOptions options)
    {
        PreviewOptions = options ?? new FixturePreviewOptions();
    }

    public void SetShortcutCapture(bool capturing) => _hotkeys.SetCaptureMode(capturing);

    /// <summary>
    /// Periodic live coordinator tick: refreshes connection when offline,
    /// captures local recording frames (and prunes on config change), and runs automation watchdog.
    /// Hotkeys are delivered exclusively via <see cref="IGlobalHotkeyService.HotkeyTriggered"/>.
    /// </summary>
    public async Task BackgroundTickAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        ConnectionState conn;
        lock (_stateGate) conn = _connection;

        if (conn.Status != ConnectionStatus.Connected || !_http.HasCredentials)
            conn = await RefreshConnectionAsync(ct).ConfigureAwait(false);

        await _recording.CaptureTickAsync(
            Config,
            conn.Phase,
            _http,
            _db,
            conn.PlatformId,
            conn.Puuid,
            GetChampionIdByNameSnapshot(),
            ct).ConfigureAwait(false);

        if ((Config.Automation.WantsBackgroundTick ||
             (Config.Automation.Enabled && !Config.Automation.AdvisoryMode && Config.Automation.AramAutoTrade)) &&
            conn.Status == ConnectionStatus.Connected)
        {
            await RunAutomationTickAsync(ct).ConfigureAwait(false);
        }
    }

    // ---- Connection & WebSocket lifecycle ----

    public async Task<ConnectionState> RefreshConnectionAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        LockfileCredentials? creds = DiscoverCredentials();
        if (creds is null)
        {
            _http.SetCredentials(null);
            _ws.UpdateCredentials(null);
            var offline = ConnectionState.Disconnected("未检测到正在运行的英雄联盟客户端");
            SetConnection(offline);
            return offline;
        }

        _http.SetCredentials(creds);
        _ws.Start(creds);
        EnsureWebSocketPump();

        try
        {
            string phase = await FetchGameflowPhaseAsync(ct).ConfigureAwait(false);
            string summonerJson = await _http.GetJsonAsync("/lol-summoner/v1/current-summoner", BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);

            using var sumDoc = JsonDocument.Parse(summonerJson);
            JsonElement sum = sumDoc.RootElement;
            string puuid = GetString(sum, "puuid");
            string gameName = GetString(sum, "gameName");
            string tagLine = GetString(sum, "tagLine");
            string displayName = GetString(sum, "displayName");
            if (gameName.Length == 0) gameName = displayName;
            int? level = GetNullableInt32(sum, "summonerLevel");
            int? iconId = GetNullableInt32(sum, "profileIconId");

            string platformId = creds.PlatformId ?? await TryFetchPlatformIdAsync(ct).ConfigureAwait(false);
            string region = FormatUtils.RegionLabel(platformId);

            (RankQueueSummary? solo, RankQueueSummary? flex) = await TryFetchCurrentRankedStatsAsync(ct).ConfigureAwait(false);
            string? availability = await TryFetchAvailabilityAsync(ct).ConfigureAwait(false);
            string? queueLabel = await TryFetchCurrentQueueLabelAsync(phase, ct).ConfigureAwait(false);

            var state = new ConnectionState(
                ConnectionStatus.Connected,
                phase,
                displayName.Length > 0 ? displayName : gameName,
                gameName,
                tagLine,
                puuid,
                level,
                iconId,
                platformId,
                region,
                ResolvePresence(phase, availability),
                solo,
                flex,
                queueLabel,
                null,
                DateTimeOffset.UtcNow.ToString("O"));

            SetConnection(state);
            _ = EnsureChampionCatalogAsync(ct);
            _ = SyncHeroListKeywordsOnceAsync();
            return state;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var err = new ConnectionState(
                ConnectionStatus.Error,
                null, null, null, null, null, null, null,
                creds.PlatformId,
                FormatUtils.RegionLabel(creds.PlatformId),
                AccountPresence.Offline,
                null, null, null,
                $"连接客户端失败：{ex.Message}",
                DateTimeOffset.UtcNow.ToString("O"));
            SetConnection(err);
            return err;
        }
    }

    private LockfileCredentials? DiscoverCredentials()
    {
        return LockfileDiscovery.Discover(processProbe: () =>
        {
            ProcessProbeInfo? info = _processProbe.ProbeLeagueClient();
            if (info is null) return null;
            return (
                info.Port,
                info.Password,
                info.RiotPort?.ToString(CultureInfo.InvariantCulture),
                info.RiotAuthToken,
                info.PlatformId,
                info.InstallDir);
        });
    }

    private void EnsureWebSocketPump()
    {
        lock (_stateGate)
        {
            if (_wsPumpTask is { IsCompleted: false } || _disposed) return;
            _wsPumpCts?.Dispose();
            _wsPumpCts = new CancellationTokenSource();
            CancellationToken token = _wsPumpCts.Token;
            _wsPumpTask = Task.Run(() => PumpWebSocketEventsAsync(token), CancellationToken.None);
        }
    }

    private async Task PumpWebSocketEventsAsync(CancellationToken ct)
    {
        try
        {
            await foreach (TransportLcuEventMessage ev in _ws.Events.ReadAllAsync(ct).ConfigureAwait(false))
            {
                string? phase = null;
                if (string.Equals(ev.Uri, "/lol-gameflow/v1/gameflow-phase", StringComparison.OrdinalIgnoreCase))
                {
                    phase = UnquoteJsonString(ev.DataJson);
                    UpdatePhase(phase);
                }
                else if (string.Equals(ev.Uri, "/lol-gameflow/v1/session", StringComparison.OrdinalIgnoreCase))
                {
                    phase = ExtractNestedPhase(ev.DataJson);
                    if (!string.IsNullOrEmpty(phase)) UpdatePhase(phase);
                }
                else if (string.Equals(ev.Uri, "/lol-lobby/v2/lobby", StringComparison.OrdinalIgnoreCase))
                {
                    lock (_stateGate) _hasLobbyFingerprint = false;
                }
                else if (string.Equals(ev.Uri, "/lol-champ-select/v1/session", StringComparison.OrdinalIgnoreCase))
                {
                    // Debounce rapid BP timer ticks (~150ms) so UI rebuilds aren't hammered.
                    ScheduleChampSelectDebounce(new CoreLcuEventMessage(ev.Uri, ev.EventType, ev.DataJson, phase));
                    continue;
                }
                else if (string.Equals(ev.Uri, "/entitlements/v1/token", StringComparison.OrdinalIgnoreCase))
                {
                    InvalidateRsoToken();
                }
                else if (string.Equals(ev.Uri, "/lol-league-session/v1/league-session-token", StringComparison.OrdinalIgnoreCase))
                {
                    _sgpGsm.InvalidateToken();
                }
                else if (string.Equals(ev.Uri, "/lol-chat/v1/friends", StringComparison.OrdinalIgnoreCase))
                {
                    // Forwarded below so subscribers refresh rich friend presence state.
                }

                // Bridge transport LcuEventMessage -> Core domain LcuEventMessage
                LcuEventReceived?.Invoke(new CoreLcuEventMessage(ev.Uri, ev.EventType, ev.DataJson, phase));
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void ScheduleChampSelectDebounce(CoreLcuEventMessage message)
    {
        CancellationTokenSource nextCts;
        lock (_debounceGate)
        {
            if (_disposed) return;
            _champSelectDebounceCts?.Cancel();
            _champSelectDebounceCts?.Dispose();
            nextCts = new CancellationTokenSource();
            _champSelectDebounceCts = nextCts;
        }

        CancellationToken token = nextCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(ChampSelectDebounceDelay, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || _disposed) return;
                lock (_stateGate) _hasLobbyFingerprint = false;
                LcuEventReceived?.Invoke(message);
            }
            catch (OperationCanceledException)
            {
            }
        }, CancellationToken.None);
    }

    private void InvalidateRsoToken()
    {
        lock (_rsoTokenGate)
        {
            _cachedRsoToken = null;
            _cachedRsoTokenAtTicks = 0;
        }
    }

    private void UpdatePhase(string? phase)
    {
        if (!string.Equals(phase, "InProgress", StringComparison.OrdinalIgnoreCase))
            _respawnClient.Reset();

        ConnectionState? updated = null;
        bool invalidateHistory = false;
        lock (_stateGate)
        {
            if (_connection.Status != ConnectionStatus.Connected) return;
            if (string.Equals(_connection.Phase, phase, StringComparison.Ordinal)) return;
            string? prevPhase = _connection.Phase;
            invalidateHistory =
                string.Equals(phase, "EndOfGame", StringComparison.OrdinalIgnoreCase) ||
                ((string.Equals(prevPhase, "InProgress", StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(prevPhase, "EndOfGame", StringComparison.OrdinalIgnoreCase)) &&
                 !string.Equals(phase, "InProgress", StringComparison.OrdinalIgnoreCase));
            _connection = _connection with
            {
                Phase = phase,
                Presence = ResolvePresence(phase, null),
                CheckedAt = DateTimeOffset.UtcNow.ToString("O")
            };
            updated = _connection;
        }
        if (invalidateHistory)
        {
            _historyPageCache.Clear();
            _lcuWindowCache.Clear();
        }
        if (updated is not null)
            ConnectionChanged?.Invoke(updated);
    }

    private void SetConnection(ConnectionState state)
    {
        lock (_stateGate) _connection = state;
        ConnectionChanged?.Invoke(state);
    }

    // ---- Dashboard & Live Lobby / Roster ----

    public async Task<DashboardSnapshot> GetDashboardAsync(CancellationToken ct = default)
    {
        ConnectionState conn = await EnsureConnectedOrRefreshAsync(ct).ConfigureAwait(false);
        IReadOnlyList<MatchSummary> recent = [];
        IReadOnlyList<EncounterRecord> encounters = [];
        string patch = _cachedPatch;

        if (conn.Status == ConnectionStatus.Connected)
        {
            var page = await GetMatchHistoryAsync(conn.Puuid, 1, 10, ct).ConfigureAwait(false);
            recent = page.Matches;
            encounters = await GetEncountersAsync(null, 40, 0, ct).ConfigureAwait(false);
            if (patch.Length == 0)
            {
                patch = await TryFetchPatchAsync(ct).ConfigureAwait(false);
                if (patch.Length > 0) _cachedPatch = patch;
            }
        }

        int champCount;
        lock (_stateGate) champCount = _championCatalog.Count;
        HiddenMmrEstimate? hiddenMmr = conn.Status == ConnectionStatus.Connected
            ? RecordAndEstimateHiddenMmr(conn)
            : null;
        return new DashboardSnapshot(conn, recent, encounters, patch.Length > 0 ? patch : "—", champCount, hiddenMmr);
    }

    public Task<LiveLobby> GetLiveLobbyAsync(CancellationToken ct = default) =>
        BuildLiveSnapshotAsync(enrichPlayers: true, ct);

    public Task<LiveLobby> GetLiveRosterAsync(CancellationToken ct = default) =>
        BuildLiveSnapshotAsync(enrichPlayers: false, ct);

    private async Task<LiveLobby> BuildLiveSnapshotAsync(bool enrichPlayers, CancellationToken ct)
    {
        ConnectionState conn = await EnsureConnectedOrRefreshAsync(ct).ConfigureAwait(false);
        if (conn.Status != ConnectionStatus.Connected || !_http.HasCredentials)
            return RosterMerge.CreateEmptyRoomSnapshot("None");

        string phase = await FetchGameflowPhaseAsync(ct).ConfigureAwait(false);
        UpdatePhase(phase);

        LiveLobby snapshot;
        int? allyTeamId = null;
        bool allLocked = false;
        if (RosterMerge.IsRoomPhase(phase))
        {
            snapshot = await ReadLobbyRoomAsync(phase, conn, ct).ConfigureAwait(false);
        }
        else if (string.Equals(phase, "ChampSelect", StringComparison.OrdinalIgnoreCase))
        {
            (snapshot, ChampSelectParseMeta csMeta) = await ReadChampSelectLobbyAsync(phase, conn, ct).ConfigureAwait(false);
            allyTeamId = csMeta.AllyTeamId;
            allLocked = csMeta.AllLocked;
        }
        else if (RosterMerge.IsActiveLivePhase(phase))
        {
            (snapshot, allyTeamId) = await ReadGameflowSessionLobbyAsync(phase, conn, ct).ConfigureAwait(false);
        }
        else
        {
            // No active lobby/champ-select/game session: return authoritative empty room.
            snapshot = RosterMerge.CreateEmptyRoomSnapshot(phase);
        }

        // Honor Config.Providers.LobbyRoster during Lobby/Matchmaking (skip querying teammate profiles if disabled).
        bool shouldEnrich = enrichPlayers &&
            (!RosterMerge.IsRoomPhase(phase) || Config.Providers.LobbyRoster);

        LiveLoadingProgress? loadingProgress = null;
        if (shouldEnrich && (snapshot.Ally.Count > 0 || snapshot.Enemy.Count > 0))
        {
            (IReadOnlyList<PlayerProfile> allAlly, IReadOnlyList<PlayerProfile> allEnemy, LiveLoadingProgress progress) =
                await EnrichLobbyPlayersAsync(snapshot.Ally, snapshot.Enemy, conn.PlatformId, ct).ConfigureAwait(false);
            loadingProgress = progress;
            snapshot = RefreshLobbyTeams(snapshot with
            {
                Loading = progress,
                Ally = allAlly,
                Enemy = allEnemy,
                AllySummary = BuildTeamSummary("ally", allAlly),
                EnemySummary = BuildTeamSummary("enemy", allEnemy)
            });
        }
        else if (!enrichPlayers)
        {
            LiveLoadingProgress? activeProgress;
            lock (_stateGate) activeProgress = _loadingProgress;
            if (activeProgress is { Active: true })
                loadingProgress = activeProgress;
        }

        bool isIdleOrRoom = string.IsNullOrWhiteSpace(phase) ||
                            string.Equals(phase, "None", StringComparison.OrdinalIgnoreCase) ||
                            RosterMerge.IsRoomPhase(phase);
        if (isIdleOrRoom && snapshot.RecentMatch is null)
        {
            MatchSummary? latestMatch = await TryLoadLatestRecentMatchAsync(conn, ct).ConfigureAwait(false);
            if (latestMatch is not null)
                snapshot = snapshot with { RecentMatch = latestMatch };
        }

        // Populate BlueDamage / RedDamage via TeamDamageBalance when champions are selected.
        var activeChampIds = snapshot.Ally.Concat(snapshot.Enemy)
            .Select(p => p.ChampionId)
            .Where(id => id > 0)
            .Distinct()
            .ToList();
        if (activeChampIds.Count > 0)
        {
            await EnsureChampionDamageTypesAsync(activeChampIds, ct).ConfigureAwait(false);
            bool allyIsRed = allyTeamId == DomainConstants.TeamRed;
            var blueChamps = (allyIsRed ? snapshot.Enemy : snapshot.Ally).Select(p => p.ChampionId).Where(id => id > 0).ToList();
            var redChamps = (allyIsRed ? snapshot.Ally : snapshot.Enemy).Select(p => p.ChampionId).Where(id => id > 0).ToList();
            TeamDamageSummary? blueDamage = blueChamps.Count > 0 ? TeamDamageBalance.Evaluate(blueChamps, _physicalShareByChampion) : null;
            TeamDamageSummary? redDamage = redChamps.Count > 0 ? TeamDamageBalance.Evaluate(redChamps, _physicalShareByChampion) : null;
            snapshot = snapshot with { BlueDamage = blueDamage, RedDamage = redDamage };
        }

        if (loadingProgress is not null && snapshot.Loading is null)
        {
            snapshot = snapshot with { Loading = loadingProgress };
        }
        else if (loadingProgress is null && snapshot.Loading is null)
        {
            int totalPlayers = snapshot.Ally.Count + snapshot.Enemy.Count;
            snapshot = snapshot with
            {
                Loading = new LiveLoadingProgress(Active: false, Completed: totalPlayers, Total: totalPlayers, Queued: 0, Failed: 0, ElapsedMs: 0, FirstPlayerMs: null)
            };
        }

        if (string.Equals(phase, "InProgress", StringComparison.OrdinalIgnoreCase))
        {
            LiveRespawnStatus? respawn = await _respawnClient.GetSelfRespawnStatusAsync(ct).ConfigureAwait(false);
            if (respawn is not null)
                snapshot = snapshot with { SelfRespawn = respawn };
        }
        else
        {
            _respawnClient.Reset();
        }

        bool shouldRecordBp = false;
        FinalBpRecord? bpRecord = null;
        lock (_stateGate)
        {
            // Authoritative room invariant: NEVER merge a previous 10-player match cache into Lobby/Matchmaking!
            if (_lastLobby is not null &&
                !RosterMerge.IsRoomSnapshot(snapshot) &&
                !RosterMerge.IsRoomSnapshot(_lastLobby) &&
                RosterMerge.IdentitiesCompatible(_lastLobby, snapshot))
            {
                var mergedAlly = PreserveExtendedProfileFields(
                    RosterMerge.MergeTeam(_lastLobby.Ally, snapshot.Ally), _lastLobby.Ally, snapshot.Ally);
                var mergedEnemy = PreserveExtendedProfileFields(
                    RosterMerge.MergeTeam(_lastLobby.Enemy, snapshot.Enemy), _lastLobby.Enemy, snapshot.Enemy);
                mergedAlly = MarkOfficialPremades(mergedAlly);
                mergedEnemy = MarkOfficialPremades(mergedEnemy);
                snapshot = RefreshLobbyTeams(snapshot with
                {
                    Ally = mergedAlly,
                    Enemy = mergedEnemy,
                    AllySummary = BuildTeamSummary("ally", mergedAlly),
                    EnemySummary = BuildTeamSummary("enemy", mergedEnemy),
                    IsGsmEnriched = snapshot.IsGsmEnriched || _lastLobby.IsGsmEnriched
                });
            }

            long fingerprint = ComputeLobbyFingerprint(snapshot);
            if (_lastLobby is not null && _hasLobbyFingerprint && fingerprint == _lastLobbyFingerprint)
            {
                snapshot = _lastLobby with { Unchanged = true, Version = _lobbyVersion };
            }
            else
            {
                _lobbyVersion++;
                _hasLobbyFingerprint = true;
                _lastLobbyFingerprint = fingerprint;
                snapshot = snapshot with { Unchanged = false, Version = _lobbyVersion };
                _lastLobby = snapshot;
            }

            if (string.Equals(phase, "ChampSelect", StringComparison.OrdinalIgnoreCase) &&
                allLocked &&
                snapshot.GameId > 0 &&
                snapshot.Ally.Count > 0 &&
                snapshot.Enemy.Count > 0 &&
                _recordedBpGameIds.Add(snapshot.GameId))
            {
                shouldRecordBp = true;
                bpRecord = new FinalBpRecord(
                    snapshot.GameId.ToString(CultureInfo.InvariantCulture),
                    snapshot.QueueId,
                    snapshot.GameMode,
                    snapshot.Ally.Select(p => p.ChampionId).ToList(),
                    snapshot.Ally.Select(p => p.ChampionName).ToList(),
                    snapshot.Enemy.Select(p => p.ChampionId).ToList(),
                    snapshot.Enemy.Select(p => p.ChampionName).ToList(),
                    snapshot.AllySummary.Score,
                    snapshot.EnemySummary.Score,
                    null,
                    DateTimeOffset.UtcNow.ToString("O"));
            }
        }

        if (shouldRecordBp && bpRecord is not null)
            RecordFinalBp(bpRecord);

        return snapshot;
    }

    private async Task<LiveLobby> ReadLobbyRoomAsync(string phase, ConnectionState conn, CancellationToken ct)
    {
        try
        {
            string json = await _http.GetJsonAsync("/lol-lobby/v2/lobby", BudgetKind.Roster, cancellationToken: ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return RosterMerge.CreateEmptyRoomSnapshot(phase);

            int queueId = 0;
            string rawGameMode = "";
            string mode = "房间";
            if (root.TryGetProperty("gameConfig", out JsonElement gc) && gc.ValueKind == JsonValueKind.Object)
            {
                queueId = (int)GetInt64(gc, "queueId");
                rawGameMode = GetString(gc, "gameMode");
                mode = QueueCatalog.ResolveLabel(queueId, rawGameMode);
            }

            var members = new List<PlayerProfile>();
            if (root.TryGetProperty("members", out JsonElement memEl) && memEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement m in memEl.EnumerateArray())
                {
                    if (m.ValueKind != JsonValueKind.Object) continue;
                    string puuid = GetString(m, "puuid");
                    bool isSelf = !string.IsNullOrWhiteSpace(conn.Puuid) &&
                                  string.Equals(puuid, conn.Puuid, StringComparison.OrdinalIgnoreCase);

                    string name = FirstNonEmpty(
                        GetString(m, "gameName"),
                        GetString(m, "summonerName"),
                        GetString(m, "displayName"),
                        GetString(m, "summonerInternalName"),
                        GetString(m, "internalName"));
                    if (name.Length == 0 && isSelf)
                        name = FirstNonEmpty(conn.GameName, conn.SummonerName);

                    string tag = FirstNonEmpty(GetString(m, "gameTag"), GetString(m, "tagLine"));
                    if (tag.Length == 0 && isSelf && !string.IsNullOrWhiteSpace(conn.TagLine))
                        tag = conn.TagLine;

                    int icon = (int)GetInt64(m, "summonerIconId");
                    if (icon <= 0 && isSelf && conn.ProfileIconId is > 0)
                        icon = conn.ProfileIconId.Value;

                    int? lvl = GetNullableInt32(m, "summonerLevel");
                    if (lvl is not > 0 && isSelf && conn.SummonerLevel is > 0)
                        lvl = conn.SummonerLevel;

                    string pos = FormatUtils.NormalizePosition(GetString(m, "firstPositionPreference"));
                    bool isBot = GetBool(m, "isBot");
                    members.Add(CreateSkeletonPlayer(
                        puuid, name, tag, isBot, 0, icon > 0 ? icon : DomainConstants.DefaultProfileIconId,
                        lvl, pos, []));
                }
            }

            if (members.Count == 0)
                return RosterMerge.CreateEmptyRoomSnapshot(phase);

            if (members.Count > 1)
            {
                for (int i = 0; i < members.Count; i++)
                    members[i] = members[i] with { IsPremade = true };
            }

            // Room roster is authoritative: enemy list is strictly empty!
            bool isArena = IsArenaMode(rawGameMode, queueId);
            IReadOnlyList<LiveTeam>? roomTeams = isArena
                ? BuildArenaTeams(members.Select((p, idx) => (p, idx / 2 + 1)).ToList(), conn.Puuid, "ally")
                : null;
            return new LiveLobby(
                null,
                $"lcu-lobby-{queueId}",
                queueId,
                mode,
                phase,
                members,
                [],
                BuildTeamSummary("ally", members),
                BuildTeamSummary("enemy", []),
                isArena ? "arena" : "classic",
                roomTeams,
                null,
                DateTimeOffset.UtcNow.ToString("O"),
                IsFixture: false,
                GameId: 0);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            _ = conn;
            return RosterMerge.CreateEmptyRoomSnapshot(phase);
        }
    }

    private async Task<(LiveLobby Lobby, ChampSelectParseMeta Meta)> ReadChampSelectLobbyAsync(string phase, ConnectionState conn, CancellationToken ct)
    {
        try
        {
            string json = await _http.GetJsonAsync("/lol-champ-select/v1/session", BudgetKind.Roster, cancellationToken: ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (RosterMerge.CreateEmptyRoomSnapshot(phase), new ChampSelectParseMeta(null, null, false, null));

            long gameId = GetInt64(root, "gameId");
            var allyGrouped = ParseChampSelectTeamGrouped(root, "myTeam", "ally", out int? allyRawTeam);
            var enemyGrouped = ParseChampSelectTeamGrouped(root, "theirTeam", "enemy", out _);
            var ally = MarkOfficialPremades(allyGrouped.Select(x => x.Player).ToList());
            var enemy = MarkOfficialPremades(enemyGrouped.Select(x => x.Player).ToList());
            if (ally.Count == 0 && enemy.Count == 0)
                return (RosterMerge.CreateEmptyRoomSnapshot(phase), new ChampSelectParseMeta(null, null, false, null));

            // #2 ARAM Bench champions enriched with cached OP.GG ARAM balance (non-blocking peek).
            IReadOnlyList<LiveBenchChampion>? benchChampions = null;
            if (GetBool(root, "benchEnabled") &&
                root.TryGetProperty("benchChampions", out JsonElement benchEl) &&
                benchEl.ValueKind == JsonValueKind.Array)
            {
                IReadOnlyDictionary<int, AramBalanceEntry> balanceMap = PeekAramBalanceAndRefreshIfStale();
                var benchList = new List<LiveBenchChampion>();
                foreach (JsonElement b in benchEl.EnumerateArray())
                {
                    if (b.ValueKind != JsonValueKind.Object) continue;
                    int cid = (int)GetInt64(b, "championId");
                    if (cid <= 0) continue;
                    balanceMap.TryGetValue(cid, out AramBalanceEntry? bal);
                    benchList.Add(new LiveBenchChampion(cid, ResolveChampionName(cid), bal));
                }
                if (benchList.Count > 0)
                    benchChampions = benchList;
            }

            string? timerPhase = null;
            double? bpRemaining = null;
            if (root.TryGetProperty("timer", out JsonElement timer) && timer.ValueKind == JsonValueKind.Object)
            {
                timerPhase = NullIfEmpty(GetString(timer, "phase"));
                long adjustedMs = GetInt64(timer, "adjustedTimeLeftInPhase");
                long internalNowMs = GetInt64(timer, "internalNowInEpochMs");
                long nowEpochMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                BpTimerSnapshot snap = BpTimerLogic.ComputeRemainingSeconds(adjustedMs, internalNowMs, nowEpochMs, timerPhase);
                bpRemaining = snap.CountdownActive ? Math.Round(snap.RemainingSeconds, 1) : null;
            }

            bool allLocked = ally.Count > 0 && enemy.Count > 0 &&
                             ally.All(p => p.ChampionId > 0) &&
                             enemy.All(p => p.ChampionId > 0) &&
                             string.Equals(timerPhase, "FINALIZATION", StringComparison.OrdinalIgnoreCase);

            int? allyTeamId = allyRawTeam switch
            {
                1 or 100 => DomainConstants.TeamBlue,
                2 or 200 => DomainConstants.TeamRed,
                _ => null
            };

            int queueId = 0;
            int mapId = 0;
            string rawGameMode = "";
            string mode = "英雄选择";
            try
            {
                string gfJson = await _http.GetJsonAsync("/lol-gameflow/v1/session", BudgetKind.Roster, cancellationToken: ct)
                    .ConfigureAwait(false);
                using var gfDoc = JsonDocument.Parse(gfJson);
                if (gfDoc.RootElement.TryGetProperty("gameData", out JsonElement gd) && gd.ValueKind == JsonValueKind.Object)
                {
                    if (gameId <= 0) gameId = GetInt64(gd, "gameId");
                    if (gd.TryGetProperty("queue", out JsonElement q) && q.ValueKind == JsonValueKind.Object)
                    {
                        queueId = (int)GetInt64(q, "id");
                        mapId = (int)GetInt64(q, "mapId");
                        rawGameMode = GetString(q, "gameMode");
                        mode = QueueCatalog.ResolveLabel(queueId, rawGameMode);
                    }
                }
                if (mapId <= 0 && gfDoc.RootElement.TryGetProperty("map", out JsonElement mObj) && mObj.ValueKind == JsonValueKind.Object)
                    mapId = (int)GetInt64(mObj, "id");
            }
            catch (OperationCanceledException) { throw; }
            catch { }

            // #3 Capture ChampSelect handoff slots (position, spells, official teamParticipantId) for InGame merge.
            if (gameId > 0)
            {
                int absAllyTeam = allyTeamId ?? DomainConstants.TeamBlue;
                int absEnemyTeam = absAllyTeam == DomainConstants.TeamRed ? DomainConstants.TeamBlue : DomainConstants.TeamRed;
                var handoffSlots = new List<ChampSelectHandoffSlot>(allyGrouped.Count + enemyGrouped.Count);
                foreach (var entry in allyGrouped)
                {
                    PlayerProfile p = entry.Player;
                    int s1 = p.SummonerSpells.Count > 0 ? p.SummonerSpells[0].Id : 0;
                    int s2 = p.SummonerSpells.Count > 1 ? p.SummonerSpells[1].Id : 0;
                    handoffSlots.Add(new ChampSelectHandoffSlot(
                        p.Puuid, entry.SummonerId, p.ChampionId, p.AssignedPosition, s1, s2, absAllyTeam, p.OfficialTeamParticipantId));
                }
                foreach (var entry in enemyGrouped)
                {
                    PlayerProfile p = entry.Player;
                    int s1 = p.SummonerSpells.Count > 0 ? p.SummonerSpells[0].Id : 0;
                    int s2 = p.SummonerSpells.Count > 1 ? p.SummonerSpells[1].Id : 0;
                    handoffSlots.Add(new ChampSelectHandoffSlot(
                        p.Puuid, entry.SummonerId, p.ChampionId, p.AssignedPosition, s1, s2, absEnemyTeam, p.OfficialTeamParticipantId));
                }
                if (handoffSlots.Count > 0)
                {
                    _handoffStore.Capture(new ChampSelectHandoffSnapshot(
                        gameId, queueId, mapId, DateTimeOffset.UtcNow.ToString("O"), handoffSlots));
                }
            }

            bool isArena = IsArenaMode(rawGameMode, queueId);
            IReadOnlyList<LiveTeam>? teams = null;
            if (isArena)
            {
                var allTeams = new List<LiveTeam>();
                var allySquads = BuildArenaTeams(allyGrouped.Select(x => (x.Player, x.GroupKey)).ToList(), conn.Puuid, "ally");
                var enemySquads = BuildArenaTeams(enemyGrouped.Select(x => (x.Player, x.GroupKey)).ToList(), null, "enemy", startIndex: allySquads.Count);
                allTeams.AddRange(allySquads);
                allTeams.AddRange(enemySquads);
                teams = allTeams;
            }

            var lobby = new LiveLobby(
                null,
                gameId > 0 ? $"lcu-cs-{gameId}" : "lcu-cs",
                queueId,
                mode,
                phase,
                ally,
                enemy,
                BuildTeamSummary("ally", ally),
                BuildTeamSummary("enemy", enemy),
                isArena ? "arena" : "classic",
                teams,
                null,
                DateTimeOffset.UtcNow.ToString("O"),
                IsFixture: false,
                GameId: gameId,
                BpPhase: timerPhase,
                BpRemainingSeconds: bpRemaining,
                BenchChampions: benchChampions,
                AramTeamSide: allyTeamId);

            return (lobby, new ChampSelectParseMeta(timerPhase, bpRemaining, allLocked, allyTeamId));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return (RosterMerge.CreateEmptyRoomSnapshot(phase), new ChampSelectParseMeta(null, null, false, null));
        }
    }

    private List<(PlayerProfile Player, int GroupKey, long SummonerId)> ParseChampSelectTeamGrouped(JsonElement root, string propName, string side, out int? teamId)
    {
        teamId = null;
        var list = new List<(PlayerProfile, int, long)>();
        if (!root.TryGetProperty(propName, out JsonElement teamEl) || teamEl.ValueKind != JsonValueKind.Array)
            return list;

        int slot = 0;
        foreach (JsonElement p in teamEl.EnumerateArray())
        {
            slot++;
            if (p.ValueKind != JsonValueKind.Object) continue;
            if (teamId is null)
            {
                int rawTeam = (int)GetInt64(p, "team");
                if (rawTeam > 0) teamId = rawTeam;
            }
            string puuid = GetString(p, "puuid");
            if (puuid.Length == 0) puuid = $"{side}-slot-{slot}";
            long summonerId = GetInt64(p, "summonerId");
            string name = GetString(p, "gameName");
            if (name.Length == 0) name = GetString(p, "summonerName");
            if (name.Length == 0) name = side == "enemy" ? $"敌方 {slot}" : $"玩家 {slot}";
            string tag = GetString(p, "tagLine");
            int champId = (int)GetInt64(p, "championId");
            if (champId <= 0) champId = (int)GetInt64(p, "championPickIntent");
            string pos = FormatUtils.NormalizePosition(GetString(p, "assignedPosition"));
            int sp1 = (int)GetInt64(p, "spell1Id");
            int sp2 = (int)GetInt64(p, "spell2Id");
            var spells = new List<SpellSummary>(2);
            if (sp1 > 0) spells.Add(new SpellSummary(sp1));
            if (sp2 > 0) spells.Add(new SpellSummary(sp2));
            bool isBot = GetBool(p, "isBot") || string.Equals(GetString(p, "playerType"), "BOT", StringComparison.OrdinalIgnoreCase);
            int groupKey = ReadSubTeamGroupKey(p);

            var profile = CreateSkeletonPlayer(
                puuid, name, tag, isBot, champId, DomainConstants.DefaultProfileIconId,
                null, pos, spells, rosterKey: $"{side}-slot-{slot}") with
            {
                OfficialTeamParticipantId = groupKey > 0 ? groupKey : null
            };
            list.Add((profile, groupKey, summonerId));
        }

        return list;
    }

    private async Task<(LiveLobby Lobby, int? AllyTeamId)> ReadGameflowSessionLobbyAsync(string phase, ConnectionState conn, CancellationToken ct)
    {
        try
        {
            string json = await _http.GetJsonAsync("/lol-gameflow/v1/session", BudgetKind.Roster, cancellationToken: ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("gameData", out JsonElement gd) || gd.ValueKind != JsonValueKind.Object)
            {
                return (RosterMerge.CreateEmptyRoomSnapshot(phase), null);
            }

            long gameId = GetInt64(gd, "gameId");
            int queueId = 0;
            string rawGameMode = "";
            string mode = "对局中";
            if (gd.TryGetProperty("queue", out JsonElement q) && q.ValueKind == JsonValueKind.Object)
            {
                queueId = (int)GetInt64(q, "id");
                rawGameMode = GetString(q, "gameMode");
                mode = QueueCatalog.ResolveLabel(queueId, rawGameMode);
            }

            var teamOneGrouped = ParseGameflowTeamGrouped(gd, "teamOne", "teamOne");
            var teamTwoGrouped = ParseGameflowTeamGrouped(gd, "teamTwo", "teamTwo");

            if (IsArenaMode(rawGameMode, queueId))
            {
                var combined = teamOneGrouped.Concat(teamTwoGrouped).ToList();
                if (combined.Count == 0)
                    return (RosterMerge.CreateEmptyRoomSnapshot(phase), null);

                IReadOnlyList<LiveTeam> arenaTeams = BuildArenaTeams(combined, conn.Puuid);
                var allySquad = arenaTeams.Where(t => t.Side == "ally").SelectMany(t => t.Players).ToList();
                var enemySquad = arenaTeams.Where(t => t.Side == "enemy").SelectMany(t => t.Players).ToList();
                var arenaLobby = new LiveLobby(
                    null,
                    gameId > 0 ? $"lcu-game-{gameId}" : "lcu-game",
                    queueId,
                    mode,
                    phase,
                    allySquad,
                    enemySquad,
                    BuildTeamSummary("ally", allySquad),
                    BuildTeamSummary("enemy", enemySquad),
                    "arena",
                    arenaTeams,
                    null,
                    DateTimeOffset.UtcNow.ToString("O"),
                    IsFixture: false,
                    GameId: gameId);
                return (arenaLobby, DomainConstants.TeamBlue);
            }

            var teamOne = teamOneGrouped.Select(x => x.Player).ToList();
            var teamTwo = teamTwoGrouped.Select(x => x.Player).ToList();

            bool selfInTwo = !string.IsNullOrEmpty(conn.Puuid) &&
                             teamTwo.Any(p => string.Equals(p.Puuid, conn.Puuid, StringComparison.OrdinalIgnoreCase));
            IReadOnlyList<PlayerProfile> ally = selfInTwo ? teamTwo : teamOne;
            IReadOnlyList<PlayerProfile> enemy = selfInTwo ? teamOne : teamTwo;

            if (ally.Count == 0 && enemy.Count == 0)
                return (RosterMerge.CreateEmptyRoomSnapshot(phase), null);

            // #3 ChampSelect handoff + Dual-token SGP GSM enrichment during InProgress / GameStart / Loading / Reconnect.
            bool isGsmEnriched = false;
            int allyTeamAbs = selfInTwo ? DomainConstants.TeamRed : DomainConstants.TeamBlue;
            int enemyTeamAbs = allyTeamAbs == DomainConstants.TeamRed ? DomainConstants.TeamBlue : DomainConstants.TeamRed;
            bool shouldTryGsm = string.Equals(phase, "InProgress", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(phase, "GameStart", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(phase, "Loading", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(phase, "Reconnect", StringComparison.OrdinalIgnoreCase);
            if (shouldTryGsm)
            {
                GsmMatchSnapshot? gsm = await TryGetGsmSnapshotAsync(gameId, conn, ct).ConfigureAwait(false);
                if (gsm is not null)
                {
                    gsm = _handoffStore.MergeInto(gsm);
                    ally = ApplyGsmToTeam(ally, gsm.Participants, allyTeamAbs);
                    enemy = ApplyGsmToTeam(enemy, gsm.Participants, enemyTeamAbs);
                    isGsmEnriched = true;
                }
                else if (gameId > 0 && _handoffStore.TryGet(gameId) is { } handoff)
                {
                    ally = ApplyHandoffToTeam(ally, handoff.Slots, allyTeamAbs);
                    enemy = ApplyHandoffToTeam(enemy, handoff.Slots, enemyTeamAbs);
                }
            }

            ally = MarkOfficialPremades(ally);
            enemy = MarkOfficialPremades(enemy);

            var lobby = new LiveLobby(
                null,
                gameId > 0 ? $"lcu-game-{gameId}" : "lcu-game",
                queueId,
                mode,
                phase,
                ally,
                enemy,
                BuildTeamSummary("ally", ally),
                BuildTeamSummary("enemy", enemy),
                "classic",
                null,
                null,
                DateTimeOffset.UtcNow.ToString("O"),
                IsFixture: false,
                GameId: gameId,
                IsGsmEnriched: isGsmEnriched,
                AramTeamSide: allyTeamAbs);

            return (lobby, allyTeamAbs);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return (RosterMerge.CreateEmptyRoomSnapshot(phase), null);
        }
    }

    private List<(PlayerProfile Player, int GroupKey)> ParseGameflowTeamGrouped(JsonElement gameData, string propName, string tagPrefix)
    {
        var list = new List<(PlayerProfile, int)>();
        if (!gameData.TryGetProperty(propName, out JsonElement teamEl) || teamEl.ValueKind != JsonValueKind.Array)
            return list;

        int slot = 0;
        foreach (JsonElement p in teamEl.EnumerateArray())
        {
            slot++;
            if (p.ValueKind != JsonValueKind.Object) continue;
            string puuid = GetString(p, "puuid");
            if (puuid.Length == 0) puuid = $"{tagPrefix}-slot-{slot}";
            string name = GetString(p, "gameName");
            if (name.Length == 0) name = GetString(p, "riotIdGameName");
            if (name.Length == 0) name = GetString(p, "summonerName");
            if (name.Length == 0) name = $"玩家 {slot}";
            string tag = GetString(p, "tagLine");
            if (tag.Length == 0) tag = GetString(p, "riotIdTagLine");
            int champId = (int)GetInt64(p, "championId");
            int icon = (int)GetInt64(p, "profileIconId");
            string pos = FormatUtils.NormalizePosition(GetString(p, "selectedPosition"));
            bool isBot = GetBool(p, "isBot") || GetString(p, "puuid") == "0";
            int groupKey = ReadSubTeamGroupKey(p);

            var profile = CreateSkeletonPlayer(
                puuid, name, tag, isBot, champId, icon > 0 ? icon : DomainConstants.DefaultProfileIconId,
                null, pos, [], rosterKey: $"{tagPrefix}-slot-{slot}") with
            {
                OfficialTeamParticipantId = groupKey > 0 ? groupKey : null
            };
            list.Add((profile, groupKey));
        }
        return list;
    }

    private async Task<(IReadOnlyList<PlayerProfile> Ally, IReadOnlyList<PlayerProfile> Enemy, LiveLoadingProgress Progress)> EnrichLobbyPlayersAsync(
        IReadOnlyList<PlayerProfile> ally,
        IReadOnlyList<PlayerProfile> enemy,
        string? platformId,
        CancellationToken ct)
    {
        _ = platformId;
        var sw = Stopwatch.StartNew();
        int total = ally.Count + enemy.Count;
        var combined = new PlayerProfile[total];
        int completed = 0;
        int inFlight = 0;
        int failed = 0;
        long firstPlayerMs = -1;

        void PublishProgress(bool active)
        {
            int done = Volatile.Read(ref completed);
            int curInFlight = active ? Volatile.Read(ref inFlight) : 0;
            int curFailed = Volatile.Read(ref failed);
            long fp = Interlocked.Read(ref firstPlayerMs);
            int queued = active ? Math.Max(0, total - done - curInFlight) : 0;
            var snap = new LiveLoadingProgress(
                Active: active,
                Completed: done,
                Total: total,
                Queued: queued,
                Failed: curFailed,
                ElapsedMs: sw.ElapsedMilliseconds,
                FirstPlayerMs: fp >= 0 ? fp : null);
            lock (_stateGate) _loadingProgress = snap;
        }

        PublishProgress(active: total > 0);

        ConnectionState connSnapshot;
        lock (_stateGate) connSnapshot = _connection;

        // Batch-resolve missing Riot ID namesets once for lobby/room members whose names or tags came back blank.
        var missingIdentityPuuids = ally.Concat(enemy)
            .Where(p => !p.IsBot && RosterMerge.IdentityQuality(p.Puuid) >= 2 &&
                        (IsPlaceholderPlayerName(p.GameName) || string.IsNullOrWhiteSpace(p.TagLine)))
            .Select(p => p.Puuid)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        Task<Dictionary<string, (string GameName, string TagLine)>>? namesetTask = missingIdentityPuuids.Count > 0
            ? ResolveNamesetsForPuuidsAsync(missingIdentityPuuids, ct)
            : null;
        Dictionary<string, (string GameName, string TagLine)> resolvedNamesets = namesetTask is not null
            ? await namesetTask.ConfigureAwait(false)
            : [];

        using var gate = new SemaphoreSlim(MaxPlayerStatsConcurrency, MaxPlayerStatsConcurrency);
        var tasks = new Task[total];
        for (int i = 0; i < total; i++)
        {
            int idx = i;
            PlayerProfile p = idx < ally.Count ? ally[idx] : enemy[idx - ally.Count];
            tasks[idx] = Task.Run(async () =>
            {
                if (p.IsBot || RosterMerge.IdentityQuality(p.Puuid) < 2)
                {
                    combined[idx] = p;
                    int done = Interlocked.Increment(ref completed);
                    if (done == 1) Interlocked.CompareExchange(ref firstPlayerMs, sw.ElapsedMilliseconds, -1);
                    PublishProgress(active: done < total);
                    return;
                }

                await gate.WaitAsync(ct).ConfigureAwait(false);
                Interlocked.Increment(ref inFlight);
                PublishProgress(active: true);
                try
                {
                    var stat = await FetchSinglePlayerStatAsync(p.Puuid, ct).ConfigureAwait(false);
                    var hist = await GetMatchHistoryAsync(p.Puuid, 1, 10, ct).ConfigureAwait(false);
                    var recent = hist.Matches.Select(m => ToRecentMatch(m, p.Puuid)).ToList();
                    var topChamps = BuildTopChampions(recent);
                    int curGames = p.ChampionId > 0 ? recent.Count(m => m.ChampionId == p.ChampionId) : 0;
                    int curWins = p.ChampionId > 0 ? recent.Count(m => m.ChampionId == p.ChampionId && m.Win) : 0;
                    var jgPref = JungleAnalysisService.SummarizePreference(recent, p.ChampionId);
                    var score = BuildSimpleScore(recent);
                    IReadOnlyList<ChampionMasteryEntry> masteries = [];
                    try
                    {
                        masteries = await GetChampionMasteriesAsync(p.Puuid, topN: 8, ct: ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }

                    bool isSelf = !string.IsNullOrWhiteSpace(connSnapshot.Puuid) &&
                                  string.Equals(p.Puuid, connSnapshot.Puuid, StringComparison.OrdinalIgnoreCase);
                    resolvedNamesets.TryGetValue(p.Puuid, out var ns);

                    string bestGameName = FirstNonEmpty(
                        ns.GameName,
                        stat.GameName,
                        !IsPlaceholderPlayerName(p.GameName) ? p.GameName : null,
                        isSelf ? connSnapshot.GameName : null,
                        isSelf ? connSnapshot.SummonerName : null);
                    if (bestGameName.Length == 0) bestGameName = p.GameName;

                    string bestTagLine = !string.IsNullOrWhiteSpace(p.TagLine)
                        ? p.TagLine
                        : FirstNonEmpty(ns.TagLine, stat.TagLine, isSelf ? connSnapshot.TagLine : null);

                    int bestIconId = p.ProfileIconId != DomainConstants.DefaultProfileIconId && p.ProfileIconId > 0
                        ? p.ProfileIconId
                        : (stat.ProfileIconId is > 0
                            ? stat.ProfileIconId.Value
                            : (isSelf && connSnapshot.ProfileIconId is > 0 ? connSnapshot.ProfileIconId.Value : p.ProfileIconId));

                    var enriched = p with
                    {
                        GameName = bestGameName,
                        TagLine = bestTagLine,
                        ProfileIconId = bestIconId,
                        SummonerLevel = stat.SummonerLevel ?? p.SummonerLevel ?? (isSelf ? connSnapshot.SummonerLevel : null),
                        SoloRank = stat.SoloRank,
                        FlexRank = stat.FlexRank,
                        RankTier = stat.SoloRank?.Tier ?? stat.FlexRank?.Tier ?? "UNRANKED",
                        RankDivision = stat.SoloRank?.Division ?? stat.FlexRank?.Division ?? "",
                        LeaguePoints = stat.SoloRank?.LeaguePoints ?? stat.FlexRank?.LeaguePoints ?? 0,
                        Wins = stat.SoloRank?.Wins ?? recent.Count(m => m.Win),
                        Losses = stat.SoloRank?.Losses ?? recent.Count(m => !m.Win),
                        RecentMatches = recent,
                        TopChampions = topChamps,
                        CurrentChampionGames = curGames,
                        CurrentChampionWinRate = curGames > 0 ? curWins / (double)curGames : 0,
                        JunglePreference = jgPref,
                        Score = score,
                        DataComplete = recent.Count > 0 || stat.SoloRank is not null,
                        DataStatus = new DataStatus("lcu", DateTimeOffset.UtcNow.ToString("O")),
                        TopMasteries = masteries.Count > 0 ? masteries : p.TopMasteries
                    };
                    PlayerFacts facts = PlayerTagEngine.ComputeFacts(enriched);
                    combined[idx] = enriched with
                    {
                        SurrenderRate = facts.SurrenderRate,
                        SurrenderSample = facts.SurrenderSample
                    };
                    int done = Interlocked.Increment(ref completed);
                    if (done == 1) Interlocked.CompareExchange(ref firstPlayerMs, sw.ElapsedMilliseconds, -1);
                    PublishProgress(active: done < total);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    combined[idx] = p;
                    Interlocked.Increment(ref failed);
                    int done = Interlocked.Increment(ref completed);
                    PublishProgress(active: done < total);
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                    gate.Release();
                }
            }, ct);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        sw.Stop();
        var progress = new LiveLoadingProgress(
            Active: false,
            Completed: completed,
            Total: total,
            Queued: 0,
            Failed: failed,
            ElapsedMs: sw.ElapsedMilliseconds,
            FirstPlayerMs: firstPlayerMs >= 0 ? firstPlayerMs : null);
        lock (_stateGate) _loadingProgress = progress;
        return (combined[..ally.Count], combined[ally.Count..], progress);
    }

    // ---- Match History, Detail, Timeline & Recording ----

    /// <summary>
    /// Invalidates hot in-memory summoner search and match-history caches (used on explicit user refresh).
    /// </summary>
    public void InvalidateSearchAndHistoryCache(string? subject = null)
    {
        if (string.IsNullOrWhiteSpace(subject))
        {
            _searchHotCache.Clear();
            _historyPageCache.Clear();
            _lcuWindowCache.Clear();
            return;
        }

        string trimmed = subject.Trim();
        _searchHotCache.Clear();
        _historyPageCache.Clear();
        _lcuWindowCache.Clear();
        _puuidByRiotIdCache.Remove(trimmed);
    }

    public Task<MatchHistoryPage> GetMatchHistoryAsync(string? subject = null, int page = 1, int pageSize = 10, CancellationToken ct = default) =>
        GetMatchHistoryFilteredAsync(subject, page, pageSize, filters: null, ct);

    public async Task<MatchHistoryPage> GetMatchHistoryFilteredAsync(
        string? subject,
        int page,
        int pageSize,
        MatchFilterOptions? filters,
        CancellationToken ct = default)
    {
        ConnectionState conn = await EnsureConnectedOrRefreshAsync(ct).ConfigureAwait(false);
        int p = Math.Max(1, page);
        int ps = Math.Clamp(pageSize, 1, 50);

        if (conn.Status != ConnectionStatus.Connected || !_http.HasCredentials)
        {
            return new MatchHistoryPage([], p, ps, false, null, null, null, null, null, null, null, "unavailable",
                "LcuNotRunning", "未检测到正在运行的英雄联盟客户端");
        }

        string targetPuuid = await ResolveSubjectPuuidAsync(subject, conn, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(targetPuuid))
        {
            return new MatchHistoryPage([], p, ps, false, null, subject, null, null, conn.PlatformId, null, null, "unavailable",
                "SummonerLookupFailed", "无法定位目标召唤师");
        }

        bool includeUnfinished = filters?.IncludeUnfinished ?? !Config.Providers.HideUnfinishedMatches;
        int? filterQueueId = filters?.QueueId is > 0 ? filters.QueueId : null;
        bool rankedOnly = filterQueueId is null && Config.Providers.RankedOnly;
        string resultFilter = (filters?.ResultFilter ?? "all").Trim().ToLowerInvariant();
        bool needsScan = !includeUnfinished || rankedOnly || filterQueueId is not null || resultFilter is "win" or "loss";
        string platformKey = SgpCatalog.StripTencentPrefix(conn.PlatformId);
        string pageCacheKey = $"{platformKey}|{targetPuuid.ToLowerInvariant()}|{p}|{ps}|{includeUnfinished}|{rankedOnly}|{filterQueueId ?? 0}|{resultFilter}";

        if (_historyPageCache.TryGet(pageCacheKey, out MatchHistoryPage? hotPage))
            return hotPage;

        return await _historyPageCoalescer.RunAsync(pageCacheKey, async sharedCt =>
        {
            if (_historyPageCache.TryGet(pageCacheKey, out MatchHistoryPage? secondCheck))
                return secondCheck;

            bool isSelf = string.Equals(targetPuuid, conn.Puuid, StringComparison.OrdinalIgnoreCase);

            // Launch independent profile/tag lookups concurrently with match history fetch!
            Task<PlayerStatSummary> statTask = FetchSinglePlayerStatAsync(targetPuuid, sharedCt);
            Task<Dictionary<string, (string GameName, string TagLine)>>? tagTask = !isSelf
                ? ResolveNamesetsForPuuidsAsync([targetPuuid], sharedCt)
                : null;
            Task<(List<MatchSummary> PageMatches, bool HasMore, string Source)> historyTask = FetchMatchHistoryPageSliceAsync(
                targetPuuid, conn, p, ps, needsScan, includeUnfinished, rankedOnly, filterQueueId, resultFilter, sharedCt);

            if (tagTask is not null)
                await Task.WhenAll(historyTask, statTask, tagTask).ConfigureAwait(false);
            else
                await Task.WhenAll(historyTask, statTask).ConfigureAwait(false);

            (List<MatchSummary> filtered, bool hasMore, string source) = await historyTask.ConfigureAwait(false);
            PlayerStatSummary subjectStat = await statTask.ConfigureAwait(false);

            // Hydrate ONLY thin rows (Participants.Count < 2) on the visible page using cache-first + bounded parallelism.
            // SGP v5 responses already contain full 10-player rosters and are skipped with ZERO detail re-fetches!
            if (filtered.Count > 0 && filtered.Any(static m => m.Participants.Count < 2))
                filtered = await HydrateThinMatchesAsync(filtered, targetPuuid, conn, sharedCt).ConfigureAwait(false);

            string? subjectName = isSelf ? conn.GameName : subject?.Split('#')[0];
            string? subjectTag = isSelf ? conn.TagLine : null;
            if (tagTask is not null)
            {
                var tagMap = await tagTask.ConfigureAwait(false);
                if (tagMap.TryGetValue(targetPuuid, out var resolved))
                {
                    if (string.IsNullOrWhiteSpace(subjectName) && resolved.GameName.Length > 0) subjectName = resolved.GameName;
                    if (resolved.TagLine.Length > 0) subjectTag = resolved.TagLine;
                }
            }
            if (!isSelf && IsUuidLike(subjectName ?? ""))
                subjectName = null;

            if (!string.IsNullOrWhiteSpace(subjectName) && !string.IsNullOrWhiteSpace(subjectTag))
                _puuidByRiotIdCache.Set($"{subjectName}#{subjectTag}", targetPuuid);

            var pageResult = new MatchHistoryPage(
                filtered,
                p,
                ps,
                hasMore,
                targetPuuid,
                subjectName,
                subjectTag,
                subjectStat.SummonerLevel ?? (isSelf ? conn.SummonerLevel : null),
                conn.PlatformId,
                subjectStat.SoloRank ?? (isSelf ? conn.SoloRank : null),
                subjectStat.FlexRank ?? (isSelf ? conn.FlexRank : null),
                source);

            if (filtered.Count > 0 || source is "lcu" or "sgp")
                _historyPageCache.Set(pageCacheKey, pageResult);
            return pageResult;
        }, ct).ConfigureAwait(false);
    }

    private async Task<(List<MatchSummary> PageMatches, bool HasMore, string Source)> FetchMatchHistoryPageSliceAsync(
        string targetPuuid,
        ConnectionState conn,
        int page,
        int pageSize,
        bool needsScan,
        bool includeUnfinished,
        bool rankedOnly,
        int? filterQueueId,
        string resultFilter,
        CancellationToken ct)
    {
        if (!needsScan)
        {
            int beg = (page - 1) * pageSize;
            int end = beg + pageSize; // fetch pageSize + 1 games for honest HasMore
            (List<MatchSummary> batch, string batchSource) =
                await FetchMatchHistoryBatchAsync(targetPuuid, conn.PlatformId, beg, end, ct).ConfigureAwait(false);
            if (batch.Count > 0)
            {
                CacheFullMatchDetails(batch);
                PersistMatchesToCache(batch, conn.PlatformId, conn.Puuid);
            }
            bool hasMore = batch.Count > pageSize;
            return (batch.Take(pageSize).ToList(), hasMore, batchSource);
        }

        // Filter BEFORE paginating: read the 0..49 LCU full window ONCE (0 ms on subsequent filter/page toggles),
        // then only fall through to SGP for games 50..99 if more matches are actually needed.
        int needed = page * pageSize + 1;
        int offset = 0;
        string source = "lcu";
        var seenGameIds = new HashSet<long>();
        var allRaw = new List<MatchSummary>();
        var filtered = new List<MatchSummary>();

        while (offset < MaxHistoryFilterScanGames && filtered.Count < needed)
        {
            int fetchCount = offset < LcuFullWindowCount
                ? Math.Min(LcuFullWindowCount - offset, MaxHistoryFilterScanGames - offset)
                : Math.Min(50, MaxHistoryFilterScanGames - offset);
            int beg = offset;
            int end = beg + fetchCount - 1;
            (List<MatchSummary> batch, string batchSource) =
                await FetchMatchHistoryBatchAsync(targetPuuid, conn.PlatformId, beg, end, ct).ConfigureAwait(false);
            if (batch.Count > 0) source = batchSource;
            if (batch.Count == 0) break;

            foreach (MatchSummary m in batch)
            {
                if (!seenGameIds.Add(m.GameId)) continue;
                allRaw.Add(m);
                if (!MatchesHistoryFilter(m, includeUnfinished, rankedOnly, filterQueueId, resultFilter))
                    continue;
                filtered.Add(m);
            }

            offset += fetchCount;
            if (batch.Count < fetchCount) break;
        }

        if (allRaw.Count > 0)
        {
            CacheFullMatchDetails(allRaw);
            PersistMatchesToCache(allRaw, conn.PlatformId, conn.Puuid);
        }

        bool scanHasMore = filtered.Count > page * pageSize;
        return (filtered.Skip((page - 1) * pageSize).Take(pageSize).ToList(), scanHasMore, source);
    }

    private async Task<(List<MatchSummary> Matches, string Source)> FetchMatchHistoryBatchAsync(
        string targetPuuid,
        string? platformId,
        int begIndex,
        int endIndex,
        CancellationToken ct)
    {
        int count = Math.Max(1, endIndex - begIndex + 1);

        // Per rank-analysis discovery: LCU caches per-PUUID using the FIRST requested range and ignores
        // subsequent begIndex/endIndex. Always request the full 0..49 window once, cache it, and slice locally.
        if (begIndex <= LcuFullWindowEndIndex)
        {
            (List<MatchSummary> window, string windowSource) = await FetchLcuWindowCachedAsync(targetPuuid, platformId, ct).ConfigureAwait(false);
            if (window.Count > 0)
            {
                if (begIndex >= window.Count)
                    return ([], windowSource);
                int sliceEnd = Math.Min(endIndex + 1, window.Count);
                return (window.GetRange(begIndex, sliceEnd - begIndex), windowSource);
            }
        }

        string? sgpJson = await TryFetchSgpMatchHistoryAsync(targetPuuid, platformId, begIndex, count, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(sgpJson))
        {
            var sgpParsed = ParseMatchHistoryResponse(sgpJson, targetPuuid, "sgp");
            CacheFullMatchDetails(sgpParsed);
            return (sgpParsed, "sgp");
        }

        return ([], "lcu");
    }

    private Task<(List<MatchSummary> Matches, string Source)> FetchLcuWindowCachedAsync(
        string targetPuuid,
        string? platformId,
        CancellationToken ct)
    {
        string windowKey = $"{SgpCatalog.StripTencentPrefix(platformId)}|{targetPuuid.ToLowerInvariant()}|0-{LcuFullWindowEndIndex}";
        if (_lcuWindowCache.TryGet(windowKey, out var cached))
            return Task.FromResult(cached);

        return _lcuWindowCoalescer.RunAsync(windowKey, async sharedCt =>
        {
            if (_lcuWindowCache.TryGet(windowKey, out var secondCheck))
                return secondCheck;

            try
            {
                string url = $"/lol-match-history/v1/products/lol/{Uri.EscapeDataString(targetPuuid)}/matches?begIndex=0&endIndex={LcuFullWindowEndIndex}";
                string json = await _http.GetJsonAsync(url, BudgetKind.Lcu, cancellationToken: sharedCt).ConfigureAwait(false);
                var parsed = ParseMatchHistoryResponse(json, targetPuuid, "lcu");
                if (parsed.Count > 0)
                {
                    CacheFullMatchDetails(parsed);
                    var entry = (parsed, "lcu");
                    _lcuWindowCache.Set(windowKey, entry);
                    return entry;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }

            return (new List<MatchSummary>(), "lcu");
        }, ct);
    }

    private void CacheFullMatchDetails(IReadOnlyList<MatchSummary> matches)
    {
        for (int i = 0; i < matches.Count; i++)
        {
            MatchSummary m = matches[i];
            if (m.GameId > 0 && m.Participants.Count >= 2)
                _matchDetailMemCache.Set(m.GameId, m);
        }
    }

    private async Task<List<MatchSummary>> HydrateThinMatchesAsync(
        List<MatchSummary> matches,
        string focusPuuid,
        ConnectionState conn,
        CancellationToken ct)
    {
        var result = new List<MatchSummary>(matches);
        var missing = new List<(int Index, long GameId)>();
        string cacheKind = LolDatabase.ResolveKind("matchCache", conn.PlatformId, conn.Puuid);

        // Pass 1: Hot memory cache -> SQLite cache (skip any row that already has >= 2 participants!).
        for (int i = 0; i < result.Count; i++)
        {
            MatchSummary m = result[i];
            if (m.GameId <= 0 || m.Participants.Count >= 2)
                continue;

            if (_matchDetailMemCache.TryGet(m.GameId, out MatchSummary? memHit))
            {
                result[i] = ProjectMatchSummaryForSubject(memHit, focusPuuid);
                continue;
            }

            string? cached = _db.Get(cacheKind, m.GameId.ToString(CultureInfo.InvariantCulture), MatchCacheTtlSeconds);
            if (!string.IsNullOrWhiteSpace(cached))
            {
                try
                {
                    MatchSummary? hit = JsonSerializer.Deserialize(cached, LolJsonContext.Default.MatchSummary);
                    if (hit is not null && hit.Participants.Count >= 2)
                    {
                        _matchDetailMemCache.Set(m.GameId, hit);
                        result[i] = ProjectMatchSummaryForSubject(hit, focusPuuid);
                        continue;
                    }
                }
                catch (JsonException) { }
            }

            missing.Add((i, m.GameId));
        }

        if (missing.Count == 0 || !_http.HasCredentials)
            return result;

        // Pass 2: Parallel bounded hydration (max 6 concurrent) strictly for uncached thin game IDs.
        MatchSummary?[] hydrated = await SgpClient.RunBoundedAsync(
            missing,
            SgpClient.DefaultMaxHydrateConcurrency,
            async (entry, token) =>
            {
                try
                {
                    return await GetMatchDetailAsync(entry.GameId, focusPuuid, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return null;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    return null;
                }
            },
            ct).ConfigureAwait(false);

        for (int j = 0; j < missing.Count; j++)
        {
            if (hydrated[j] is { Participants.Count: >= 2 } detail)
                result[missing[j].Index] = ProjectMatchSummaryForSubject(detail, focusPuuid);
        }

        return result;
    }

    private static bool MatchesHistoryFilter(
        MatchSummary m,
        bool includeUnfinished,
        bool rankedOnly,
        int? queueId,
        string resultFilter)
    {
        if (!includeUnfinished && (m.IsUnfinished || MatchFilters.IsHiddenMatch(m)))
            return false;
        if (queueId is > 0 && m.QueueId != queueId.Value)
            return false;
        if (rankedOnly && !MatchFilters.IsRankedMatch(m.QueueId, m.QueueName))
            return false;
        if (resultFilter == "win" && m.Result != "胜利")
            return false;
        if (resultFilter == "loss" && m.Result != "失败")
            return false;
        return true;
    }

    public async Task<MatchSummary?> GetMatchDetailAsync(long gameId, string? subjectPuuid = null, CancellationToken ct = default)
    {
        if (gameId <= 0) return null;
        ConnectionState conn = await EnsureConnectedOrRefreshAsync(ct).ConfigureAwait(false);
        string focusPuuid = string.IsNullOrWhiteSpace(subjectPuuid) ? (conn.Puuid ?? "") : subjectPuuid;

        // 1) Hot in-memory cache (0 ms)
        if (_matchDetailMemCache.TryGet(gameId, out MatchSummary? memHit))
            return ProjectMatchSummaryForSubject(memHit, focusPuuid);

        // 2) SQLite matchCache
        string cacheKind = LolDatabase.ResolveKind("matchCache", conn.PlatformId, conn.Puuid);
        string? cached = _db.Get(cacheKind, gameId.ToString(CultureInfo.InvariantCulture), MatchCacheTtlSeconds);
        if (!string.IsNullOrWhiteSpace(cached))
        {
            try
            {
                var hit = JsonSerializer.Deserialize(cached, LolJsonContext.Default.MatchSummary);
                if (hit is not null && hit.Participants.Count >= 2)
                {
                    _matchDetailMemCache.Set(gameId, hit);
                    return ProjectMatchSummaryForSubject(hit, focusPuuid);
                }
            }
            catch (JsonException) { }
        }

        if (!_http.HasCredentials) return null;

        // 3) Coalesced cold fetch so card + deep detail + coplayers share one network request
        MatchSummary? loaded = await _matchDetailCoalescer.RunAsync(gameId, async sharedCt =>
        {
            if (_matchDetailMemCache.TryGet(gameId, out MatchSummary? secondCheck))
                return secondCheck;

            try
            {
                string json = await _http.GetJsonAsync($"/lol-match-history/v1/games/{gameId}", BudgetKind.Lcu, cancellationToken: sharedCt)
                    .ConfigureAwait(false);
                MatchSummary? parsed = ParseGameObject(json, focusPuuid, "lcu");
                if (parsed is not null)
                {
                    if (parsed.Participants.Count >= 2)
                        _matchDetailMemCache.Set(gameId, parsed);
                    PersistMatchesToCache([parsed], conn.PlatformId, conn.Puuid);
                }
                return parsed;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                string? sgpJson = await TryFetchSgpMatchEndpointAsync(gameId, conn.PlatformId, details: false, sharedCt, focusPuuid).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(sgpJson))
                {
                    MatchSummary? parsed = ParseGameObject(sgpJson, focusPuuid, "sgp");
                    if (parsed is not null)
                    {
                        if (parsed.Participants.Count >= 2)
                            _matchDetailMemCache.Set(gameId, parsed);
                        PersistMatchesToCache([parsed], conn.PlatformId, conn.Puuid);
                    }
                    return parsed;
                }
                return null;
            }
        }, ct).ConfigureAwait(false);

        return loaded is null ? null : ProjectMatchSummaryForSubject(loaded, focusPuuid);
    }

    public async Task<MatchTimeline?> GetMatchTimelineAsync(long gameId, string? selfPuuid = null, CancellationToken ct = default)
    {
        _ = selfPuuid;
        if (gameId <= 0) return null;

        ConnectionState conn = await EnsureConnectedOrRefreshAsync(ct).ConfigureAwait(false);
        string cacheKey = $"{DomainConstants.TimelineCachePrefix}{gameId}";
        string? cached = _db.Get("cache", cacheKey, MatchCacheTtlSeconds);
        if (!string.IsNullOrWhiteSpace(cached))
        {
            try
            {
                var hit = JsonSerializer.Deserialize(cached, LolJsonContext.Default.MatchTimeline);
                if (hit is not null && hit.Frames.Count > 0)
                    return hit;
            }
            catch (JsonException) { }
        }

        if (!_http.HasCredentials) return null;

        string lcuTimelineJson = "";
        string lcuGameJson = "";
        try
        {
            lcuTimelineJson = await _http.GetJsonAsync($"/lol-match-history/v1/game-timelines/{gameId}", BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        try
        {
            lcuGameJson = await _http.GetJsonAsync($"/lol-match-history/v1/games/{gameId}", BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        string? sgpDetailsJson = await TryFetchSgpMatchEndpointAsync(gameId, conn.PlatformId, details: true, ct, selfPuuid).ConfigureAwait(false);
        if (lcuTimelineJson.Length == 0 && string.IsNullOrWhiteSpace(sgpDetailsJson))
            return null;

        MatchTimeline timeline = TimelineBuilder.ParseAndMerge(gameId, lcuTimelineJson, lcuGameJson, sgpDetailsJson);
        if (timeline.Frames.Count > 0 || timeline.Events.Count > 0)
        {
            string serialized = JsonSerializer.Serialize(timeline, LolJsonContext.Default.MatchTimeline);
            _db.Put("cache", cacheKey, serialized);
        }
        return timeline;
    }

    public Task<GameRecording> GetGameRecordingAsync(long gameId, CancellationToken ct = default)
    {
        _ = ct;
        ConnectionState conn;
        lock (_stateGate) conn = _connection;
        return Task.FromResult(_db.GetGameRecording(gameId, conn.PlatformId, conn.Puuid));
    }

    /// <summary>
    /// Side-effect-free `.rofl` pre-check ONLY via `GET /lol-replays/v1/configuration`, comparing `major.minor` patch only.
    /// NEVER probes `/lol-replays/v1/metadata` on page open!
    /// </summary>
    public async Task<ReplayStatus> GetReplayStatusAsync(long gameId, string? gameVersion = null, CancellationToken ct = default)
    {
        if (gameId <= 0)
            return new ReplayStatus(false, false, "invalid", 0, Error: "无效的对局 ID");
        if (!_http.HasCredentials)
            return new ReplayStatus(false, false, "unavailable", 0, Error: "未连接到英雄联盟客户端");

        try
        {
            string cfgJson = await _http.GetJsonAsync("/lol-replays/v1/configuration", BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(cfgJson);
            JsonElement root = doc.RootElement;

            bool isEnabled = !root.TryGetProperty("isReplaysEnabled", out JsonElement enEl) || enEl.ValueKind != JsonValueKind.False;
            string clientVersion = GetString(root, "gameVersion");
            if (clientVersion.Length == 0)
                clientVersion = await TryFetchPatchAsync(ct).ConfigureAwait(false);

            string? matchPatch = ExtractMajorMinor(gameVersion);
            string? clientPatch = ExtractMajorMinor(clientVersion);
            if (!string.IsNullOrEmpty(matchPatch) &&
                !string.IsNullOrEmpty(clientPatch) &&
                !string.Equals(matchPatch, clientPatch, StringComparison.OrdinalIgnoreCase))
            {
                return new ReplayStatus(
                    Available: isEnabled,
                    Watchable: false,
                    State: "patch_mismatch",
                    DownloadProgress: 0,
                    PatchMismatch: $"{matchPatch} ≠ {clientPatch}");
            }

            return new ReplayStatus(
                Available: isEnabled,
                Watchable: isEnabled,
                State: isEnabled ? "available" : "disabled",
                DownloadProgress: 0);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ReplayStatus(false, false, "unavailable", 0, Error: ex.Message);
        }
    }

    public async Task<bool> LaunchReplayAsync(long gameId, CancellationToken ct = default)
    {
        if (gameId <= 0 || !_http.HasCredentials) return false;
        const string body = "{\"componentType\":\"replay-button_match-history\"}";
        try
        {
            await _http.PostJsonAsync($"/lol-replays/v1/rofls/{gameId}/watch", body, BudgetKind.Action, cancellationToken: ct)
                .ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            try
            {
                await _http.PostJsonAsync($"/lol-replays/v1/rofls/{gameId}/download", body, BudgetKind.Action, cancellationToken: ct)
                    .ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return false;
            }
        }
    }

    // ---- Summoner Search, Stats & Jungle Path ----

    public async Task<SummonerSearchResult> SearchSummonerAsync(string query, CancellationToken ct = default)
    {
        string trimmed = (query ?? "").Trim();
        int hash = trimmed.IndexOf('#');
        bool hasTag = hash > 0 && hash < trimmed.Length - 1;
        string namePart = hasTag ? trimmed[..hash].Trim() : trimmed;
        string tagPart = hasTag ? trimmed[(hash + 1)..].Trim() : "";

        if (trimmed.Length == 0)
            return new SummonerSearchResult(trimmed, false, false, "empty", null, []);

        ConnectionState conn = await EnsureConnectedOrRefreshAsync(ct).ConfigureAwait(false);
        string searchType = IsUuidLike(trimmed) ? "puuid" : hasTag ? "exact" : "fuzzy";
        string platformKey = SgpCatalog.StripTencentPrefix(conn.PlatformId);
        string cacheKey = $"{platformKey}|{trimmed.ToLowerInvariant()}";

        // 1) Hot in-memory cache fast path (0 ms)
        if (_searchHotCache.TryGet(cacheKey, out SummonerSearchResult? hotHit))
            return hotHit;

        // 2) Local self identity fast path (0 ms, zero network)
        if (conn.Status == ConnectionStatus.Connected && !string.IsNullOrWhiteSpace(conn.Puuid))
        {
            bool matchesSelf = string.Equals(trimmed, conn.Puuid, StringComparison.OrdinalIgnoreCase) ||
                               (hasTag && string.Equals(trimmed, conn.RiotId, StringComparison.OrdinalIgnoreCase));
            if (matchesSelf)
            {
                string selfServer = SgpCatalog.StripTencentPrefix(conn.PlatformId);
                SummonerRegionProbe? selfProbe = selfServer.Length > 0
                    ? new SummonerRegionProbe(selfServer, [new RegionProbeStep(selfServer, true)])
                    : null;
                var selfCandidate = new SummonerSearchCandidate(
                    conn.GameName ?? namePart,
                    conn.TagLine ?? tagPart,
                    conn.Puuid,
                    selfServer.Length > 0 ? selfServer : conn.PlatformId,
                    conn.SummonerLevel,
                    conn.SoloRank,
                    conn.FlexRank);
                var selfResult = new SummonerSearchResult(trimmed, hasTag, false, searchType, selfProbe, [selfCandidate]);
                _puuidByRiotIdCache.Set(selfCandidate.RiotId, conn.Puuid);
                _searchHotCache.Set(cacheKey, selfResult);
                return selfResult;
            }
        }

        // 3) Coalesced lookup + parallel bounded cross-region SGP probe with early-win cancellation
        return await _searchCoalescer.RunAsync(cacheKey, async sharedCt =>
        {
            if (_searchHotCache.TryGet(cacheKey, out SummonerSearchResult? secondCheck))
                return secondCheck;

            var candidates = new List<SummonerSearchCandidate>();
            var seenPuuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddCandidate(SummonerSearchCandidate c)
            {
                if (string.IsNullOrWhiteSpace(c.Puuid) || !seenPuuids.Add(c.Puuid)) return;
                candidates.Add(c);
            }

            if (_http.HasCredentials)
            {
                if (searchType == "puuid")
                {
                    var found = await TryLookupSummonerByPuuidAsync(trimmed, sharedCt).ConfigureAwait(false);
                    if (found is not null) AddCandidate(found);
                }
                else if (hasTag)
                {
                    // Exact Name#Tag fast path: Riot Client alias lookup works cross-region via loopback.
                    // Avoid firing GetFriendsAsync (3 LCU requests!) when exact lookup succeeds.
                    foreach (SummonerSearchCandidate aliasHit in await TryLookupRiotClientAliasesAsync(namePart, tagPart, conn.PlatformId, sharedCt).ConfigureAwait(false))
                        AddCandidate(aliasHit);

                    if (candidates.Count == 0)
                    {
                        var directTask = TryLookupSummonerByNameAsync(trimmed, sharedCt);
                        var batchTask = TryLookupSummonerAliasesBatchAsync(namePart, tagPart, conn.PlatformId, sharedCt);
                        await Task.WhenAll(directTask, batchTask).ConfigureAwait(false);
                        if (await directTask.ConfigureAwait(false) is { } direct) AddCandidate(direct);
                        if (await batchTask.ConfigureAwait(false) is { } batchHit) AddCandidate(batchHit);
                    }

                    if (candidates.Count == 0)
                    {
                        foreach (var localHit in SearchLocalArchiveCandidates(trimmed, conn, limit: 6))
                            AddCandidate(localHit);
                    }
                }
                else
                {
                    // Fuzzy lookup (no #tag): run alias, direct, and cached friends concurrently + local SQLite encounters immediately.
                    var aliasTask = TryLookupRiotClientAliasesAsync(namePart, null, conn.PlatformId, sharedCt);
                    var directTask = TryLookupSummonerByNameAsync(trimmed, sharedCt);
                    var friendsTask = GetFriendsCachedForSearchAsync(sharedCt);
                    var localEncounters = SearchLocalArchiveCandidates(trimmed, conn, limit: 6);

                    await Task.WhenAll(aliasTask, directTask, friendsTask).ConfigureAwait(false);

                    foreach (SummonerSearchCandidate aliasHit in await aliasTask.ConfigureAwait(false))
                        AddCandidate(aliasHit);
                    if (await directTask.ConfigureAwait(false) is { } direct)
                        AddCandidate(direct);

                    var friends = await friendsTask.ConfigureAwait(false);
                    foreach (FriendRecord f in friends.Friends)
                    {
                        if (f.RiotId.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                            f.GameName.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                        {
                            AddCandidate(new SummonerSearchCandidate(f.GameName, f.GameTag, f.Puuid, conn.PlatformId));
                        }
                    }

                    foreach (var encHit in localEncounters)
                        AddCandidate(encHit);
                }

                // Backfill missing TagLine via Riot Client namesets-for-puuids
                var missingTags = candidates.Where(c => string.IsNullOrWhiteSpace(c.TagLine)).Select(c => c.Puuid).ToList();
                if (missingTags.Count > 0)
                {
                    var resolvedTags = await ResolveNamesetsForPuuidsAsync(missingTags, sharedCt).ConfigureAwait(false);
                    for (int i = 0; i < candidates.Count; i++)
                    {
                        if (string.IsNullOrWhiteSpace(candidates[i].TagLine) &&
                            resolvedTags.TryGetValue(candidates[i].Puuid, out var r))
                        {
                            candidates[i] = candidates[i] with
                            {
                                GameName = candidates[i].GameName.Length > 0 ? candidates[i].GameName : r.GameName,
                                TagLine = r.TagLine
                            };
                        }
                    }
                }
            }
            else
            {
                // Offline/local-only archive fallback (0 ms SQLite)
                foreach (var encHit in SearchLocalArchiveCandidates(trimmed, conn, limit: 6))
                    AddCandidate(encHit);
            }

            // Cross-region SGP probe: check TTL-cached located server first (0 ms!), otherwise
            // probe priority server first and fan out remaining shards in parallel with early-win cancellation.
            SummonerRegionProbe? regionProbe = null;
            if (_http.HasCredentials && candidates.Count > 0)
            {
                string probePuuid = candidates[0].Puuid;
                if (_locatedSgpTtlCache.TryGet(probePuuid, out string? cachedLocated))
                {
                    candidates[0] = candidates[0] with { SgpServerId = cachedLocated };
                    regionProbe = new SummonerRegionProbe(cachedLocated, [new RegionProbeStep(cachedLocated, true)]);
                }
                else
                {
                    string? token = await TryFetchRsoAccessTokenAsync(sharedCt).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(token))
                    {
                        string? legacyLocated;
                        lock (_stateGate) _locatedSgpByPuuid.TryGetValue(probePuuid, out legacyLocated);
                        IReadOnlyList<string> probeOrder = SgpCatalog.FallbackProbeOrder(legacyLocated, conn.PlatformId);
                        string body = $"[\"{JsonEscape(probePuuid)}\"]";

                        SgpProbeResult<string> probe = await SgpClient.ProbeServersAsync(
                            probeOrder,
                            async (subId, probeCt) =>
                            {
                                string? url = SgpCatalog.BuildSummonerPuuidsUrl(subId);
                                if (url is null) return (false, (string?)null);
                                string resp = await _http.PostBearerUrlAsync(
                                        url,
                                        token,
                                        body,
                                        BudgetKind.Remote,
                                        timeout: SgpClient.DefaultProbeTimeout,
                                        cancellationToken: probeCt)
                                    .ConfigureAwait(false);
                                bool found = resp.Contains(probePuuid, StringComparison.OrdinalIgnoreCase);
                                return (found, found ? subId : null);
                            },
                            maxConcurrency: OriginBudget.GetLimit(BudgetKind.Remote),
                            perProbeTimeout: SgpClient.DefaultProbeTimeout,
                            cancellationToken: sharedCt).ConfigureAwait(false);

                        if (probe.LocatedServerId is { } located)
                        {
                            RememberLocatedSgpServer(probePuuid, located);
                            candidates[0] = candidates[0] with { SgpServerId = located };
                        }
                        regionProbe = new SummonerRegionProbe(probe.LocatedServerId, probe.ProbedSteps);
                    }
                }
            }

            foreach (SummonerSearchCandidate c in candidates)
            {
                if (!string.IsNullOrWhiteSpace(c.Puuid) && !string.IsNullOrWhiteSpace(c.GameName) && !string.IsNullOrWhiteSpace(c.TagLine))
                    _puuidByRiotIdCache.Set(c.RiotId, c.Puuid);
            }

            var result = new SummonerSearchResult(
                trimmed,
                hasTag,
                RequiresTag: !hasTag && searchType == "fuzzy" && candidates.Count == 0,
                searchType,
                regionProbe,
                candidates);

            if (_http.HasCredentials)
            {
                TimeSpan ttl = candidates.Count > 0 ? SgpClient.DefaultHotCacheTtl : EmptySearchCacheTtl;
                _searchHotCache.Set(cacheKey, result, ttl);
            }
            return result;
        }, ct).ConfigureAwait(false);
    }

    private void RememberLocatedSgpServer(string puuid, string serverId)
    {
        if (string.IsNullOrWhiteSpace(puuid) || string.IsNullOrWhiteSpace(serverId)) return;
        _locatedSgpTtlCache.Set(puuid, serverId);
        lock (_stateGate) _locatedSgpByPuuid[puuid] = serverId;
    }

    private string? GetCachedLocatedSgpServer(string? puuid)
    {
        if (string.IsNullOrWhiteSpace(puuid)) return null;
        if (_locatedSgpTtlCache.TryGet(puuid, out string? cached))
            return cached;
        lock (_stateGate)
            return _locatedSgpByPuuid.TryGetValue(puuid, out string? legacy) ? legacy : null;
    }

    private async Task<FriendToolsSnapshot> GetFriendsCachedForSearchAsync(CancellationToken ct)
    {
        long nowMs = Environment.TickCount64;
        lock (_friendsCacheGate)
        {
            if (_friendsMemCache is { } cached && nowMs - cached.FetchedAtMs < (long)FriendsSearchCacheTtl.TotalMilliseconds)
                return cached.Snapshot;
        }

        try
        {
            FriendToolsSnapshot snap = await GetFriendsAsync(ct).ConfigureAwait(false);
            lock (_friendsCacheGate)
                _friendsMemCache = (Environment.TickCount64, snap);
            return snap;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return new FriendToolsSnapshot([], []);
        }
    }

    private List<SummonerSearchCandidate> SearchLocalArchiveCandidates(string query, ConnectionState conn, int limit)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        try
        {
            string cacheKind = LolDatabase.ResolveKind("matchCache", conn.PlatformId, conn.Puuid);
            var rows = _db.ListByKind(cacheKind, 40);
            var encounters = new List<EncounterRecord>();
            foreach (var (_, value, _) in rows)
            {
                MatchSummary? match = null;
                try { match = JsonSerializer.Deserialize(value, LolJsonContext.Default.MatchSummary); }
                catch (JsonException) { }
                if (match is null || match.GameId <= 0) continue;
                foreach (MatchParticipant part in match.Participants)
                {
                    if (part.IsBot || string.IsNullOrWhiteSpace(part.Puuid)) continue;
                    if (!string.IsNullOrEmpty(conn.Puuid) && string.Equals(part.Puuid, conn.Puuid, StringComparison.OrdinalIgnoreCase))
                        continue;
                    encounters.Add(new EncounterRecord(
                        match.GameId, part.Puuid, part.GameName, part.TagLine ?? "",
                        part.ChampionId, part.ChampionName, part.Side, match.Result, match.PlayedAt));
                }
            }

            IReadOnlyList<LocalPlayerHit> hits = LocalPlayerSearch.Search(query, encounters, [], limit);
            return hits.Select(h =>
            {
                int sep = h.RiotId.IndexOf('#');
                string gn = sep > 0 ? h.RiotId[..sep] : h.RiotId;
                string tl = sep > 0 && sep < h.RiotId.Length - 1 ? h.RiotId[(sep + 1)..] : "";
                return new SummonerSearchCandidate(gn, tl, h.Puuid, GetCachedLocatedSgpServer(h.Puuid) ?? conn.PlatformId);
            }).ToList();
        }
        catch
        {
            return [];
        }
    }

    public async Task<IReadOnlyList<PlayerStatSummary>> GetPlayerStatsAsync(IReadOnlyList<string> puuids, CancellationToken ct = default)
    {
        if (puuids.Count == 0) return [];
        var unique = puuids.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var results = new PlayerStatSummary[unique.Count];
        using var gate = new SemaphoreSlim(MaxPlayerStatsConcurrency, MaxPlayerStatsConcurrency);

        var tasks = unique.Select(async (puuid, idx) =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                results[idx] = await FetchSinglePlayerStatAsync(puuid, ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return results;
    }

    public async Task<JunglePathMap?> GetJunglePathAsync(string puuid, int championId, IReadOnlyList<long>? gameIds = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(puuid)) return null;

        List<long> targetIds;
        if (gameIds is { Count: > 0 })
        {
            targetIds = gameIds.Where(id => id > 0).Distinct().Take(JungleAnalysisService.MaxAnalyzedGames).ToList();
        }
        else
        {
            var hist = await GetMatchHistoryAsync(puuid, 1, JungleAnalysisService.MaxAnalyzedGames, ct).ConfigureAwait(false);
            targetIds = hist.Matches
                .Where(m => championId <= 0 || m.ChampionId == championId)
                .Where(m => JungleCampCatalog.IsJunglePosition(m.Position) || JungleCampCatalog.HasSmite(m.SummonerSpells))
                .Select(m => m.GameId)
                .Distinct()
                .Take(JungleAnalysisService.MaxAnalyzedGames)
                .ToList();
        }

        if (targetIds.Count == 0) return null;

        var inputs = new List<JungleGameInput>(targetIds.Count);
        foreach (long gid in targetIds)
        {
            MatchSummary? detail = await GetMatchDetailAsync(gid, puuid, ct).ConfigureAwait(false);
            MatchTimeline? timeline = await GetMatchTimelineAsync(gid, puuid, ct).ConfigureAwait(false);
            if (detail is null || timeline is null) continue;

            int pid = 0;
            int team = DomainConstants.TeamBlue;
            for (int i = 0; i < detail.Participants.Count; i++)
            {
                if (string.Equals(detail.Participants[i].Puuid, puuid, StringComparison.OrdinalIgnoreCase))
                {
                    pid = i + 1;
                    team = detail.Participants[i].Team ?? (pid <= 5 ? DomainConstants.TeamBlue : DomainConstants.TeamRed);
                    break;
                }
            }
            if (pid > 0)
                inputs.Add(new JungleGameInput(gid, pid, team, timeline));
        }

        return JungleAnalysisService.AnalyzePaths(championId, inputs);
    }

    public HiddenMmrEstimate? EstimateHiddenMmr(
        IReadOnlyList<int> lpDeltasOldToNew,
        int? currentRankScore,
        int? lobbyAverageScore = null) =>
        HiddenMmrEstimator.Estimate(lpDeltasOldToNew, currentRankScore, provisional: false, lobbyAverageScore);

    // ---- Champions & Abilities ----

    public Task<IReadOnlyList<ChampionOverview>> GetChampionsAsync(string? region = null, string? tier = null, CancellationToken ct = default) =>
        GetModeChampionsAsync("ranked", region, tier, ct);

    public async Task<IReadOnlyList<ChampionOverview>> GetModeChampionsAsync(string mode, string? region = null, string? tier = null, CancellationToken ct = default)
    {
        await EnsureChampionCatalogAsync(ct).ConfigureAwait(false);

        List<ChampionCatalogItem> metas;
        lock (_stateGate) metas = _championCatalog.Values.OrderBy(c => c.Name).ToList();

        string normMode = OpggClient.NormalizeMode(mode);
        string normRegion = OpggClient.NormalizeRegion(region);
        string normTier = normMode == "arena" ? "all" : OpggClient.NormalizeTier(tier);
        var statsById = new Dictionary<int, OpggChampStat>();
        string statsSource = "unavailable";

        try
        {
            OpggRankedResult opgg = await _opgg.GetModeChampionsAsync(normMode, normRegion, normTier, cancellationToken: ct)
                .ConfigureAwait(false);
            statsSource = opgg.Source;
            statsById = ParseOpggChampionStats(opgg.Json);
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        var now = DateTimeOffset.UtcNow.ToString("O");
        var list = new List<ChampionOverview>(metas.Count);
        foreach (ChampionCatalogItem meta in metas)
        {
            if (meta.Id <= 0) continue;
            bool hasStats = statsById.TryGetValue(meta.Id, out OpggChampStat? st);
            IReadOnlyList<string> roles = hasStats && st!.Roles.Count > 0 ? st.Roles : meta.Roles;
            IReadOnlyList<string> abilities = _abilitiesMemCache.TryGetValue(meta.Id, out ChampionAbilities? cachedAbilities) && cachedAbilities.Spells.Count > 0
                ? cachedAbilities.Spells.Select(s => s.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToList()
                : [];

            list.Add(new ChampionOverview(
                meta.Id,
                meta.Name,
                meta.Alias,
                abilities,
                roles,
                hasStats ? st!.Tier : "—",
                hasStats ? st!.WinRate : 0,
                hasStats ? st!.PickRate : 0,
                hasStats ? st!.BanRate : 0,
                hasStats ? st!.Kda : 0,
                AssetService.BuildCommunityDragonUrl("champion", meta.Id),
                "lcu",
                hasStats ? statsSource : "unavailable",
                normRegion,
                normTier,
                new DataStatus(hasStats ? statsSource : "lcu", now)));
        }

        return list;
    }

    public async Task<IReadOnlyList<AramBalanceEntry>> GetAramBalanceAsync(string? region = null, CancellationToken ct = default)
    {
        try
        {
            var entries = await _opgg.GetAramBalanceAsync(region, cancellationToken: ct).ConfigureAwait(false);
            if (entries.Count > 0)
            {
                var map = new Dictionary<int, AramBalanceEntry>(entries.Count);
                foreach (AramBalanceEntry e in entries)
                {
                    if (e.ChampionId > 0)
                        map[e.ChampionId] = e;
                }
                Volatile.Write(ref _aramBalanceById, map);
                Interlocked.Exchange(ref _aramBalanceLastFetchTicks, Stopwatch.GetTimestamp());
            }
            return entries;
        }
        catch (OperationCanceledException) { throw; }
        catch { return []; }
    }

    public async Task<ChampionBuildGuide?> GetChampionBuildGuideAsync(
        int championId,
        string mode,
        string? position = null,
        string preferredSource = "auto",
        CancellationToken ct = default)
    {
        if (championId <= 0) return null;
        await EnsureChampionCatalogAsync(ct).ConfigureAwait(false);
        Dictionary<int, string> names = GetChampionNameMap();
        string normMode = (mode ?? "ranked").Trim().ToLowerInvariant();
        string normPref = (preferredSource ?? "auto").Trim().ToLowerInvariant();

        switch (normMode)
        {
            case "mayhem":
                return await _qq101.GetMayhemGuideAsync(championId, names, ct).ConfigureAwait(false);
            case "arena":
                return await _opgg.GetChampionDetailGuideAsync(championId, "arena", position, "kr", names, ct)
                    .ConfigureAwait(false);
            case "aram":
                return await _opgg.GetChampionDetailGuideAsync(championId, "aram", null, "kr", names, ct)
                    .ConfigureAwait(false);
            default:
                if (normPref == "opgg")
                {
                    ChampionBuildGuide? opgg = await _opgg.GetChampionDetailGuideAsync(championId, "ranked", position, "kr", names, ct)
                        .ConfigureAwait(false);
                    return opgg ?? await _qq101.GetRiftGuideAsync(championId, position, names, ct).ConfigureAwait(false);
                }

                ChampionBuildGuide? qq = await _qq101.GetRiftGuideAsync(championId, position, names, ct)
                    .ConfigureAwait(false);
                return qq ?? await _opgg.GetChampionDetailGuideAsync(championId, "ranked", position, "kr", names, ct)
                    .ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<MayhemAugmentRankItem>> GetMayhemAugmentRankingsAsync(CancellationToken ct = default)
    {
        await EnsureChampionCatalogAsync(ct).ConfigureAwait(false);
        return await _qq101.GetMayhemAugmentRankingsAsync(GetChampionNameMap(), ct).ConfigureAwait(false);
    }

    public async Task<ChampionMatchupDetail?> GetTwoSidedMatchupAsync(
        int championId,
        int opponentChampionId,
        string position,
        CancellationToken ct = default)
    {
        if (championId <= 0 || opponentChampionId <= 0 || championId == opponentChampionId)
            return null;
        await EnsureChampionCatalogAsync(ct).ConfigureAwait(false);
        return await _opgg.GetTwoSidedMatchupAsync(championId, opponentChampionId, position, "kr", GetChampionNameMap(), ct)
            .ConfigureAwait(false);
    }

    public async Task<MatchReviewReport?> GetMatchReviewAsync(long gameId, string? subjectPuuid = null, CancellationToken ct = default)
    {
        if (gameId <= 0) return null;
        ConnectionState conn = await EnsureConnectedOrRefreshAsync(ct).ConfigureAwait(false);
        string focusPuuid = string.IsNullOrWhiteSpace(subjectPuuid) ? (conn.Puuid ?? "") : subjectPuuid.Trim();
        string cacheKey = $"{gameId}|{focusPuuid.ToLowerInvariant()}";

        lock (_reviewCacheGate)
        {
            if (_reviewCacheMap.TryGetValue(cacheKey, out var node))
            {
                _reviewCacheLru.Remove(node);
                _reviewCacheLru.AddFirst(node);
                return node.Value.Report;
            }
        }

        MatchSummary? detail = await GetMatchDetailAsync(gameId, focusPuuid, ct).ConfigureAwait(false);
        if (detail is null) return null;

        MatchTimeline? timeline = await GetMatchTimelineAsync(gameId, focusPuuid, ct).ConfigureAwait(false);
        IReadOnlyDictionary<int, string>? itemNames = await TryGetItemNameMapAsync(ct).ConfigureAwait(false);
        MatchReviewReport report = MatchReviewAnalyzer.Analyze(detail, timeline, focusPuuid, itemNames);

        lock (_reviewCacheGate)
        {
            if (_reviewCacheMap.TryGetValue(cacheKey, out var existing))
            {
                _reviewCacheLru.Remove(existing);
                _reviewCacheMap.Remove(cacheKey);
            }
            var newNode = _reviewCacheLru.AddFirst((cacheKey, report));
            _reviewCacheMap[cacheKey] = newNode;
            while (_reviewCacheLru.Count > MatchReviewCacheLimit && _reviewCacheLru.Last is { } oldest)
            {
                _reviewCacheMap.Remove(oldest.Value.Key);
                _reviewCacheLru.RemoveLast();
            }
        }

        return report;
    }

    public async Task<PostGameRecapModel?> GetPostGameRecapAsync(long gameId, string? subjectPuuid = null, int? lpDelta = null, CancellationToken ct = default)
    {
        if (gameId <= 0) return null;
        ConnectionState conn = await EnsureConnectedOrRefreshAsync(ct).ConfigureAwait(false);
        string focusPuuid = string.IsNullOrWhiteSpace(subjectPuuid) ? (conn.Puuid ?? "") : subjectPuuid.Trim();

        MatchSummary? detail = await GetMatchDetailAsync(gameId, focusPuuid, ct).ConfigureAwait(false);
        if (detail is null) return null;

        MatchTimeline? timeline = null;
        try
        {
            timeline = await GetMatchTimelineAsync(gameId, focusPuuid, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        bool isSelf = !string.IsNullOrWhiteSpace(conn.Puuid) &&
                      string.Equals(focusPuuid, conn.Puuid, StringComparison.OrdinalIgnoreCase);
        HiddenMmrEstimate? mmr = isSelf ? RecordAndEstimateHiddenMmr(conn) : null;
        string? rankText = isSelf && conn.SoloRank is { } sr
            ? FormatUtils.RankShort(sr.Tier, sr.Division)
            : null;

        return PostGameRecapEngine.BuildRecap(detail, focusPuuid, lpDelta, rankText, mmr, timeline);
    }

    public async Task<IReadOnlyList<RecentCoplayerEntry>> GetRecentCoplayersAsync(string puuid, int limitGames = 20, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(puuid)) return [];
        int limit = Math.Clamp(limitGames, 1, 50);
        MatchHistoryPage page = await GetMatchHistoryAsync(puuid, 1, limit, ct).ConfigureAwait(false);
        if (page.Matches.Count == 0) return [];

        string focus = page.SubjectPuuid ?? puuid;
        var detailed = new MatchSummary?[page.Matches.Count];
        using var gate = new SemaphoreSlim(4, 4);

        var tasks = page.Matches.Select(async (m, idx) =>
        {
            if (m.Participants.Count >= 2)
            {
                detailed[idx] = m;
                return;
            }

            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                detailed[idx] = await GetMatchDetailAsync(m.GameId, focus, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                detailed[idx] = null;
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
        var valid = detailed.Where(static m => m is { Participants.Count: >= 2 }).Select(static m => m!).ToList();
        return RecentCoplayersEngine.Compute(valid, focus, minGames: 2);
    }

    public async Task<JungleAggregateReport?> GetJungleAggregateAsync(string puuid, int championId = 0, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(puuid)) return null;
        JunglePathMap? pathMap = await GetJunglePathAsync(puuid, championId, ct: ct).ConfigureAwait(false);
        if (pathMap is null) return null;

        var objectiveSamples = new List<(MatchSummary Match, MatchTimeline Timeline, string SubjectPuuid)>();
        try
        {
            var hist = await GetMatchHistoryAsync(puuid, 1, JungleAnalysisService.MaxAnalyzedGames, ct).ConfigureAwait(false);
            var targetIds = hist.Matches
                .Where(m => championId <= 0 || m.ChampionId == championId)
                .Where(m => JungleCampCatalog.IsJunglePosition(m.Position) || JungleCampCatalog.HasSmite(m.SummonerSpells))
                .Select(m => m.GameId)
                .Distinct()
                .Take(JungleAnalysisService.MaxAnalyzedGames)
                .ToList();

            foreach (long gid in targetIds)
            {
                MatchSummary? detail = await GetMatchDetailAsync(gid, puuid, ct).ConfigureAwait(false);
                MatchTimeline? timeline = await GetMatchTimelineAsync(gid, puuid, ct).ConfigureAwait(false);
                if (detail is not null && timeline is not null)
                    objectiveSamples.Add((detail, timeline, puuid));
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        return JungleAggregateEngine.Compute(pathMap, objectiveSamples);
    }

    public async Task<LiveRespawnStatus?> GetSelfRespawnStatusAsync(CancellationToken ct = default)
    {
        ConnectionState conn;
        lock (_stateGate) conn = _connection;
        if (conn.Status != ConnectionStatus.Connected ||
            !string.Equals(conn.Phase, "InProgress", StringComparison.OrdinalIgnoreCase))
        {
            _respawnClient.Reset();
            return null;
        }

        return await _respawnClient.GetSelfRespawnStatusAsync(ct).ConfigureAwait(false);
    }

    public async Task<LiveInGameSnapshot?> GetLiveInGameSnapshotAsync(CancellationToken ct = default)
    {
        ConnectionState conn;
        lock (_stateGate) conn = _connection;
        bool active = conn.Status == ConnectionStatus.Connected && (
            string.Equals(conn.Phase, "InProgress", StringComparison.OrdinalIgnoreCase)
            || string.Equals(conn.Phase, "GameStart", StringComparison.OrdinalIgnoreCase)
            || string.Equals(conn.Phase, "Reconnect", StringComparison.OrdinalIgnoreCase));

        if (!active)
        {
            _respawnClient.Reset();
            return null;
        }

        return await _respawnClient.GetInGameSnapshotAsync(GetChampionIdByNameSnapshot(), null, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ChampionMasteryEntry>> GetChampionMasteriesAsync(string puuid, long summonerId = 0, int topN = 5, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(puuid) && summonerId <= 0) return [];
        int limit = Math.Clamp(topN, 1, 50);
        int fetchCount = Math.Max(limit, 5);
        string cacheKey = $"{(puuid ?? "").Trim().ToLowerInvariant()}|{summonerId}";
        DateTimeOffset now = DateTimeOffset.UtcNow;

        if (_masteryCache.TryGetValue(cacheKey, out var cached))
        {
            TimeSpan ttl = cached.Items.Count > 0 ? MasteryCacheTtl : MasteryEmptyCacheTtl;
            if (now - cached.FetchedAt < ttl && (cached.Items.Count >= limit || cached.Items.Count < fetchCount))
                return cached.Items.Take(limit).ToList();
        }

        if (!_http.HasCredentials) return [];

        var items = await LcuMasteryHelper.GetTopMasteriesAsync(_http, puuid, summonerId, fetchCount, GetChampionNameMap(), ct)
            .ConfigureAwait(false);
        _masteryCache[cacheKey] = (now, items);
        return items.Take(limit).ToList();
    }

    public async Task<IReadOnlyList<MatchupCounterEntry>> GetMatchupCountersAsync(
        int championId,
        string position,
        string? region = null,
        string? tier = null,
        CancellationToken ct = default)
    {
        try
        {
            var entries = await _opgg.GetMatchupCountersAsync(championId, position, region, tier, cancellationToken: ct)
                .ConfigureAwait(false);
            if (entries.Count == 0) return entries;
            return entries.Select(e =>
                string.IsNullOrWhiteSpace(e.OpponentName)
                    ? e with { OpponentName = ResolveChampionName(e.OpponentChampionId) }
                    : e).ToList();
        }
        catch (OperationCanceledException) { throw; }
        catch { return []; }
    }

    public async Task<ChampionAbilities?> GetChampionAbilitiesAsync(int championId, CancellationToken ct = default)
    {
        if (championId <= 0) return null;
        if (_abilitiesMemCache.TryGetValue(championId, out ChampionAbilities? memHit))
            return memHit;

        ct.ThrowIfCancellationRequested();

        var tcs = new TaskCompletionSource<ChampionAbilities?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<ChampionAbilities?> sharedTask = _abilitiesInFlight.GetOrAdd(championId, tcs.Task);
        if (ReferenceEquals(sharedTask, tcs.Task))
            _ = FetchAndCacheChampionAbilitiesAsync(championId, tcs);

        return await sharedTask.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task FetchAndCacheChampionAbilitiesAsync(int championId, TaskCompletionSource<ChampionAbilities?> tcs)
    {
        ChampionAbilities? result = null;
        try
        {
            if (_abilitiesMemCache.TryGetValue(championId, out ChampionAbilities? memHit))
            {
                result = memHit;
                return;
            }

            string cacheKey = $"{DomainConstants.ChampionAbilitiesCachePrefix}{championId}";
            string? cached = _db.Get("cache", cacheKey, 60 * 60 * 24 * 7);
            if (!string.IsNullOrWhiteSpace(cached))
            {
                try
                {
                    var hit = JsonSerializer.Deserialize(cached, LolJsonContext.Default.ChampionAbilities);
                    if (hit is not null && hit.Spells.Count > 0)
                    {
                        _abilitiesMemCache[championId] = hit;
                        result = hit;
                        return;
                    }
                }
                catch (JsonException) { }
            }

            if (!_http.HasCredentials) return;

            string json = await _http.GetJsonAsync($"/lol-game-data/assets/v1/champions/{championId}.json", BudgetKind.Asset, cancellationToken: CancellationToken.None)
                .ConfigureAwait(false);
            ChampionAbilities? parsed = ChampionAbilityServices.ParseLcuAbilities(championId, json);
            if (parsed is not null)
            {
                CacheChampionDamageTypeFromJson(championId, json);
                if (parsed.Spells.Count > 0)
                {
                    _abilitiesMemCache[championId] = parsed;
                    _db.Put("cache", cacheKey, JsonSerializer.Serialize(parsed, LolJsonContext.Default.ChampionAbilities));
                    result = parsed;
                }
            }
        }
        catch { result = null; }
        finally
        {
            _abilitiesInFlight.TryRemove(new KeyValuePair<int, Task<ChampionAbilities?>>(championId, tcs.Task));
            tcs.TrySetResult(result);
        }
    }

    public async Task<ChampionAbilityValues?> GetChampionAbilityValuesAsync(int championId, string alias, CancellationToken ct = default)
    {
        string normalizedAlias = (alias ?? "").Trim();
        if (normalizedAlias.Length == 0)
        {
            lock (_stateGate)
            {
                if (_championCatalog.TryGetValue(championId, out var meta))
                    normalizedAlias = meta.Alias;
            }
        }
        if (normalizedAlias.Length == 0) return null;

        string key = normalizedAlias.ToLowerInvariant();
        if (_abilityValuesMemCache.TryGetValue(key, out ChampionAbilityValues? memHit))
            return memHit;

        if (IsAbilityValuesNegativelyCached(key))
            return null;

        ct.ThrowIfCancellationRequested();

        var tcs = new TaskCompletionSource<ChampionAbilityValues?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<ChampionAbilityValues?> sharedTask = _abilityValuesInFlight.GetOrAdd(key, tcs.Task);
        if (ReferenceEquals(sharedTask, tcs.Task))
            _ = FetchAndCacheChampionAbilityValuesAsync(championId, normalizedAlias, key, tcs);

        return await sharedTask.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task FetchAndCacheChampionAbilityValuesAsync(
        int championId,
        string normalizedAlias,
        string key,
        TaskCompletionSource<ChampionAbilityValues?> tcs)
    {
        ChampionAbilityValues? result = null;
        try
        {
            if (_abilityValuesMemCache.TryGetValue(key, out ChampionAbilityValues? memHit))
            {
                result = memHit;
                return;
            }

            if (IsAbilityValuesNegativelyCached(key))
                return;

            string cacheKey = $"{DomainConstants.ChampionAbilityValuesCachePrefix}{key}";
            string? cached = _db.Get("cache", cacheKey, 60 * 60 * 24 * 7);
            if (!string.IsNullOrWhiteSpace(cached))
            {
                try
                {
                    var hit = JsonSerializer.Deserialize(cached, LolJsonContext.Default.ChampionAbilityValues);
                    if (hit is not null && hit.Spells.Count > 0)
                    {
                        _abilityValuesMemCache[key] = hit;
                        _abilityValuesNegativeCache.TryRemove(key, out _);
                        result = hit;
                        return;
                    }
                }
                catch (JsonException) { }
            }

            string binJson = await _cdragon.GetCharacterBinJsonAsync(normalizedAlias, TimeSpan.FromDays(1), CancellationToken.None)
                .ConfigureAwait(false);
            ChampionAbilityValues? parsed = ChampionAbilityServices.ParseCDragonAbilityValues(championId, normalizedAlias, binJson);
            if (parsed is not null && parsed.Spells.Count > 0)
            {
                _abilityValuesMemCache[key] = parsed;
                _abilityValuesNegativeCache.TryRemove(key, out _);
                _db.Put("cache", cacheKey, JsonSerializer.Serialize(parsed, LolJsonContext.Default.ChampionAbilityValues));
                result = parsed;
            }
            else
            {
                MarkAbilityValuesNegative(key);
            }
        }
        catch
        {
            MarkAbilityValuesNegative(key);
            result = null;
        }
        finally
        {
            _abilityValuesInFlight.TryRemove(new KeyValuePair<string, Task<ChampionAbilityValues?>>(key, tcs.Task));
            tcs.TrySetResult(result);
        }
    }

    private bool IsAbilityValuesNegativelyCached(string key)
    {
        if (!_abilityValuesNegativeCache.TryGetValue(key, out long expiryTicks))
            return false;
        if (Stopwatch.GetTimestamp() < expiryTicks)
            return true;
        _abilityValuesNegativeCache.TryRemove(new KeyValuePair<string, long>(key, expiryTicks));
        return false;
    }

    private void MarkAbilityValuesNegative(string key)
    {
        _abilityValuesNegativeCache[key] = Stopwatch.GetTimestamp() + AbilityValuesNegativeTtlTicks;
    }

    // ---- Encounters & BP History ----

    public Task<IReadOnlyList<EncounterRecord>> GetEncountersAsync(string? puuid = null, int limitGames = 40, long excludeGameId = 0, CancellationToken ct = default)
    {
        _ = ct;
        ConnectionState conn;
        lock (_stateGate) conn = _connection;

        string cacheKind = LolDatabase.ResolveKind("matchCache", conn.PlatformId, conn.Puuid);
        var rows = _db.ListByKind(cacheKind, Math.Clamp(limitGames, 1, 200));
        var records = new List<EncounterRecord>();

        foreach (var (_, value, _) in rows)
        {
            MatchSummary? match = null;
            try { match = JsonSerializer.Deserialize(value, LolJsonContext.Default.MatchSummary); }
            catch (JsonException) { }
            if (match is null || match.GameId <= 0 || (excludeGameId > 0 && match.GameId == excludeGameId))
                continue;

            MatchParticipant? self = !string.IsNullOrEmpty(conn.Puuid)
                ? match.Participants.FirstOrDefault(p => string.Equals(p.Puuid, conn.Puuid, StringComparison.OrdinalIgnoreCase))
                : null;

            foreach (MatchParticipant part in match.Participants)
            {
                if (part.IsBot || string.IsNullOrWhiteSpace(part.Puuid)) continue;
                if (!string.IsNullOrEmpty(conn.Puuid) && string.Equals(part.Puuid, conn.Puuid, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.IsNullOrWhiteSpace(puuid) && !string.Equals(part.Puuid, puuid, StringComparison.OrdinalIgnoreCase))
                    continue;

                records.Add(new EncounterRecord(
                    match.GameId,
                    part.Puuid,
                    part.GameName,
                    part.TagLine ?? "",
                    part.ChampionId,
                    part.ChampionName,
                    part.Side,
                    match.Result,
                    match.PlayedAt,
                    self?.Puuid ?? conn.Puuid,
                    self?.GameName ?? conn.GameName,
                    self?.TagLine ?? conn.TagLine,
                    self?.ChampionId,
                    self?.ChampionName,
                    self?.Position,
                    self?.Kills,
                    self?.Deaths,
                    self?.Assists,
                    self?.Win,
                    match.QueueId,
                    match.QueueName,
                    part.Kills,
                    part.Deaths,
                    part.Assists,
                    part.Win,
                    part.Position));
            }
        }

        return Task.FromResult<IReadOnlyList<EncounterRecord>>(records);
    }

    public Task<IReadOnlyList<FinalBpRecord>> GetBpHistoryAsync(CancellationToken ct = default)
    {
        _ = ct;
        ConnectionState conn;
        lock (_stateGate) conn = _connection;
        return Task.FromResult<IReadOnlyList<FinalBpRecord>>(_db.ListBpHistory(conn.PlatformId, conn.Puuid));
    }

    public void RecordFinalBp(FinalBpRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        ConnectionState conn;
        lock (_stateGate) conn = _connection;
        List<FinalBpRecord> existing = _db.ListBpHistory(conn.PlatformId, conn.Puuid);
        existing.RemoveAll(r => string.Equals(r.Id, record.Id, StringComparison.OrdinalIgnoreCase));
        existing.Insert(0, record);
        _db.SaveBpHistory(existing, conn.PlatformId, conn.Puuid);
    }

    // ---- Friends & Spectate ----

    public async Task<FriendToolsSnapshot> GetFriendsAsync(CancellationToken ct = default)
    {
        if (!_http.HasCredentials)
            return new FriendToolsSnapshot([], []);

        var groups = new List<FriendGroup>();
        var groupById = new Dictionary<int, FriendGroup>();
        var friends = new List<FriendRecord>();
        var friendsSinceBySummonerId = new Dictionary<long, string>();

        try
        {
            string grpJson = await _http.GetJsonAsync("/lol-chat/v1/friend-groups", BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(grpJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement g in doc.RootElement.EnumerateArray())
                {
                    if (g.ValueKind != JsonValueKind.Object) continue;
                    var group = new FriendGroup(
                        (int)GetInt64(g, "id"),
                        GetString(g, "name"),
                        (int)GetInt64(g, "priority"));
                    groups.Add(group);
                    groupById[group.Id] = group;
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        // Read friendsSince from /lol-store/v1/giftablefriends matched by summonerId (NOT /lol-chat/v1/friends!).
        try
        {
            string giftJson = await _http.GetJsonAsync("/lol-store/v1/giftablefriends", BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
            using var giftDoc = JsonDocument.Parse(giftJson);
            if (giftDoc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement gf in giftDoc.RootElement.EnumerateArray())
                {
                    if (gf.ValueKind != JsonValueKind.Object) continue;
                    long sid = GetInt64(gf, "summonerId");
                    string since = GetString(gf, "friendsSince");
                    if (sid > 0 && since.Length > 0)
                        friendsSinceBySummonerId[sid] = since;
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        long nowSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        try
        {
            string frJson = await _http.GetJsonAsync("/lol-chat/v1/friends", BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(frJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement f in doc.RootElement.EnumerateArray())
                {
                    if (f.ValueKind != JsonValueKind.Object) continue;
                    string id = GetString(f, "id");
                    string puuid = GetString(f, "puuid");
                    JsonElement lol = default;
                    bool hasLol = f.TryGetProperty("lol", out lol) && lol.ValueKind == JsonValueKind.Object;
                    if (puuid.Length == 0 && hasLol) puuid = GetString(lol, "puuid");
                    if (id.Length == 0 || puuid.Length == 0) continue;

                    long summonerId = GetInt64(f, "summonerId");
                    string gameName = GetString(f, "gameName");
                    if (gameName.Length == 0) gameName = GetString(f, "name");
                    int groupId = (int)GetInt64(f, "groupId");
                    string availability = GetString(f, "availability");
                    string gameStatus = hasLol ? GetString(lol, "gameStatus") : "";
                    string? spectatorKey = hasLol ? NullIfEmpty(GetString(lol, "spectatorKey")) : null;
                    bool canSpectate = !string.IsNullOrEmpty(spectatorKey) &&
                                       string.Equals(gameStatus, "inGame", StringComparison.OrdinalIgnoreCase);

                    string? friendsSince = summonerId > 0 && friendsSinceBySummonerId.TryGetValue(summonerId, out string? since)
                        ? since
                        : null;

                    (_, string? cachedLastGame) = _db.GetFriendLastGame(puuid, nowSeconds, ttlSeconds: 0);
                    groupById.TryGetValue(groupId, out FriendGroup? grp);
                    ParsedFriendPresence presence = hasLol
                        ? FriendPresenceParser.ParseJson(lol.GetRawText(), gameStatus, ResolveChampionNameOrNull)
                        : new ParsedFriendPresence(null, null, null, null, null, null, null, null);

                    friends.Add(new FriendRecord(
                        id,
                        puuid,
                        summonerId,
                        gameName,
                        GetString(f, "gameTag"),
                        (int)GetInt64(f, "icon"),
                        groupId,
                        availability,
                        gameStatus,
                        canSpectate,
                        friendsSince,
                        cachedLastGame,
                        spectatorKey,
                        grp?.Name,
                        grp?.Priority ?? 0,
                        presence.Queue,
                        presence.ChampionId,
                        presence.ChampionName,
                        presence.GameStartMs,
                        presence.RankTier,
                        presence.RankDivision,
                        presence.SkinName,
                        presence.Summary));
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        return new FriendToolsSnapshot(groups, friends);
    }

    public async Task<string?> GetFriendLastGameAsync(string puuid, bool force = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(puuid)) return null;
        long nowSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (!force)
        {
            (bool found, string? cached) = _db.GetFriendLastGame(puuid, nowSeconds, FriendLastGameTtlSeconds);
            if (found) return cached;
        }

        if (!_http.HasCredentials) return null;
        ConnectionState conn;
        lock (_stateGate) conn = _connection;

        string? lastAt = null;
        try
        {
            string url = $"/lol-match-history/v1/products/lol/{Uri.EscapeDataString(puuid)}/matches?begIndex=0&endIndex=0";
            string json = await _http.GetJsonAsync(url, BudgetKind.Lcu, cancellationToken: ct).ConfigureAwait(false);
            lastAt = ExtractLatestMatchTimestamp(json);
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        if (string.IsNullOrWhiteSpace(lastAt))
        {
            string? sgpJson = await TryFetchSgpMatchHistoryAsync(puuid, conn.PlatformId, 0, 1, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(sgpJson))
                lastAt = ExtractLatestMatchTimestamp(sgpJson);
        }

        _db.SaveFriendLastGame(puuid, lastAt, nowSeconds);
        return lastAt;
    }

    public async Task<FriendDeleteOutcome> DeleteFriendsAsync(IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        if (!_http.HasCredentials || ids.Count == 0)
            return new FriendDeleteOutcome([], 0, 0);

        // Snapshot friends BEFORE deleting (since records vanish once deleted) and verify current account.
        var snapshot = await GetFriendsAsync(ct).ConfigureAwait(false);
        var byId = snapshot.Friends.ToDictionary(f => f.Id, StringComparer.OrdinalIgnoreCase);

        try
        {
            await VerifyActionAccountAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            var aborted = ids.Take(FriendDeleteLimit)
                .Select(id => new FriendDeleteResultEntry(id, false, ex.Message))
                .ToList();
            return new FriendDeleteOutcome(aborted, 0, aborted.Count);
        }

        var results = new List<FriendDeleteResultEntry>(Math.Min(ids.Count, FriendDeleteLimit));
        int deleted = 0, failed = 0;

        foreach (string id in ids)
        {
            if (deleted + failed >= FriendDeleteLimit) break;
            if (string.IsNullOrWhiteSpace(id) || id.Contains('/'))
            {
                results.Add(new FriendDeleteResultEntry(id, false, "好友 id 不合法"));
                failed++;
                continue;
            }
            try
            {
                await _http.DeleteAsync($"/lol-chat/v1/friends/{Uri.EscapeDataString(id)}", BudgetKind.Action, cancellationToken: ct)
                    .ConfigureAwait(false);
                if (byId.TryGetValue(id, out FriendRecord? f))
                {
                    _db.SaveDeletedFriend(new DeletedFriendRecord(
                        f.Id, f.Puuid, f.SummonerId, f.GameName, f.GameTag, f.Icon, f.GroupId,
                        DateTimeOffset.UtcNow.ToString("O")));
                }
                results.Add(new FriendDeleteResultEntry(id, true, ""));
                deleted++;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                results.Add(new FriendDeleteResultEntry(id, false, ex.Message));
                failed++;
            }
        }

        return new FriendDeleteOutcome(results, deleted, failed);
    }

    public Task<IReadOnlyList<DeletedFriendRecord>> GetDeletedFriendsAsync(CancellationToken ct = default)
    {
        _ = ct;
        return Task.FromResult<IReadOnlyList<DeletedFriendRecord>>(_db.ListDeletedFriends());
    }

    public async Task<bool> DeleteDeletedFriendAsync(string id, CancellationToken ct = default)
    {
        RestoreFriendResult result = await RestoreFriendAsync(id, addBack: false, ct).ConfigureAwait(false);
        return result.Ok;
    }

    public async Task<RestoreFriendResult> RestoreFriendAsync(string id, bool addBack, CancellationToken ct = default)
    {
        var rec = _db.ListDeletedFriends().FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));
        if (rec is null)
            return new RestoreFriendResult(false, "未找到该回收站记录", false, "", "");

        if (!addBack)
        {
            _db.RemoveDeletedFriend(rec.Id);
            return new RestoreFriendResult(true, "已从本地回收站移除", false, rec.GameName, rec.GameTag);
        }

        if (string.IsNullOrWhiteSpace(rec.GameName))
            return new RestoreFriendResult(false, "这条存档里没有名字，无法发送好友申请", false, "", "");

        if (!_http.HasCredentials)
            return new RestoreFriendResult(false, "未连接客户端，无法发送好友申请", false, rec.GameName, rec.GameTag);

        try
        {
            // Match friends_ipc.zig / ChatHttpApi.friendRequests: v2 endpoint with both tagLine and gameTag!
            string body = $"{{\"gameName\":\"{JsonEscape(rec.GameName)}\",\"tagLine\":\"{JsonEscape(rec.GameTag)}\",\"gameTag\":\"{JsonEscape(rec.GameTag)}\"}}";
            await _http.PostJsonAsync("/lol-chat/v2/friend-requests", body, BudgetKind.Action, cancellationToken: ct)
                .ConfigureAwait(false);
            _db.RemoveDeletedFriend(rec.Id);
            return new RestoreFriendResult(true, "已发送好友申请（需对方确认）", true, rec.GameName, rec.GameTag);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new RestoreFriendResult(false, $"客户端拒绝了这条好友申请：{ex.Message}", false, rec.GameName, rec.GameTag);
        }
    }

    public async Task<SpectateResult> SpectateAsync(string? puuid = null, string? query = null, CancellationToken ct = default)
    {
        if (!_http.HasCredentials)
            return new SpectateResult(false, "未连接到英雄联盟客户端");

        string trimmedQuery = (query ?? "").Trim();
        if (string.IsNullOrWhiteSpace(puuid) && trimmedQuery.Length == 0)
            return new SpectateResult(false, "请提供目标召唤师 PUUID 或「名字#标签」");

        string targetPuuid = puuid ?? "";
        if (string.IsNullOrWhiteSpace(targetPuuid))
        {
            SummonerSearchCandidate? found = await TryLookupSummonerByNameAsync(trimmedQuery, ct).ConfigureAwait(false);
            targetPuuid = found?.Puuid ?? "";
        }

        if (string.IsNullOrWhiteSpace(targetPuuid))
            return new SpectateResult(false, "没找到这位召唤师：需要完整的「名字#标签」，且只能解析当前大区的玩家");

        // Look up raw /lol-chat/v1/friends matching top-level puuid OR lol.puuid (per friends_ipc.zig spectatorKeyFor).
        string? spectatorKey = null;
        bool isFriend = false;
        try
        {
            string friendsJson = await _http.GetJsonAsync("/lol-chat/v1/friends", BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
            (isFriend, spectatorKey) = FindFriendSpectatorKey(friendsJson, targetPuuid);
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        if (!string.IsNullOrEmpty(spectatorKey))
        {
            try
            {
                string body = $"{{\"puuid\":\"{JsonEscape(targetPuuid)}\",\"spectatorKey\":\"{JsonEscape(spectatorKey)}\"}}";
                await _http.PostJsonAsync("/lol-spectator/v1/spectate/launch", body, BudgetKind.Action, cancellationToken: ct)
                    .ConfigureAwait(false);
                return new SpectateResult(true, "", "buddy");
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                return new SpectateResult(false, "客户端拒绝了观战请求", "buddy");
            }
        }

        // Observe mode fallback: allowObserveMode MUST be string "ALL" (NOT boolean true!).
        string rejectedReason = isFriend
            ? "观察者模式未生效：这位好友现在不在对局中"
            : "观察者模式未生效：对方可能不在对局中，或未允许被观战";
        try
        {
            string body = $"{{\"allowObserveMode\":\"ALL\",\"dropInSpectateGameId\":\"\",\"gameQueueType\":\"\",\"puuid\":\"{JsonEscape(targetPuuid)}\"}}";
            await _http.PostJsonAsync("/lol-spectator/v1/spectate/launch", body, BudgetKind.Action, cancellationToken: ct)
                .ConfigureAwait(false);
            return new SpectateResult(true, "", "observe");
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return new SpectateResult(false, rejectedReason, "observe");
        }
    }

    // ---- Claims & Gameflow Actions ----

    public async Task<ClaimSnapshot> GetClaimsAsync(CancellationToken ct = default)
    {
        if (!_http.HasCredentials)
            return new ClaimSnapshot([], [], 0);

        List<ClaimPlan> plans = await CollectClaimPlansAsync(wantsMission: true, wantsReward: true, wantsEvent: true, ct)
            .ConfigureAwait(false);
        var items = plans.Select(p => new ClaimItem(
            p.Key, p.Source, p.SourceLabel, p.Id, p.Title, p.Detail, p.IconUrl, p.Count,
            ParentId: NullIfEmpty(p.ParentId),
            Selections: p.Selections.Count > 0 ? p.Selections : null)).ToList();

        var sources = new[]
        {
            new ClaimSourceSummary("mission", "任务", items.Count(i => i.Source == "mission")),
            new ClaimSourceSummary("reward", "奖励", items.Count(i => i.Source == "reward")),
            new ClaimSourceSummary("event", "事件中心", items.Count(i => i.Source == "event"))
        };
        return new ClaimSnapshot(items, sources, items.Count);
    }

    public async Task<ClaimOutcome> ClaimAsync(string source = "all", IReadOnlyList<string>? keys = null, CancellationToken ct = default)
    {
        bool wantsMission = string.Equals(source, "mission", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(source, "all", StringComparison.OrdinalIgnoreCase);
        bool wantsReward = string.Equals(source, "reward", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(source, "all", StringComparison.OrdinalIgnoreCase);
        bool wantsEvent = string.Equals(source, "event", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(source, "all", StringComparison.OrdinalIgnoreCase);

        if (!wantsMission && !wantsReward && !wantsEvent)
            return new ClaimOutcome([], 0, 0);

        if (!_http.HasCredentials)
            return new ClaimOutcome([new ClaimResultEntry(source, "", "领取失败", Reason: "没连上客户端")], 0, 1);

        // Verify account ownership before modifying inventory!
        try
        {
            await VerifyActionAccountAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new ClaimOutcome([new ClaimResultEntry(source, "", "账号校验未通过", Reason: ex.Message)], 0, 1);
        }

        List<ClaimPlan> plans = await CollectClaimPlansAsync(wantsMission, wantsReward, wantsEvent, ct)
            .ConfigureAwait(false);
        var targets = plans
            .Where(p => keys is null || keys.Count == 0 || keys.Contains(p.Key, StringComparer.OrdinalIgnoreCase))
            .Take(ClaimItemLimit)
            .ToList();

        var results = new List<ClaimResultEntry>(targets.Count);
        int claimed = 0, failed = 0;

        foreach (ClaimPlan plan in targets)
        {
            try
            {
                switch (plan.Source)
                {
                    case "mission":
                    {
                        string body = BuildStringArrayJson("rewardGroups", plan.Selections);
                        await _http.PutJsonAsync($"/lol-missions/v1/player/{Uri.EscapeDataString(plan.Id)}", body, BudgetKind.Action, cancellationToken: ct)
                            .ConfigureAwait(false);
                        break;
                    }
                    case "reward":
                    {
                        string body = BuildGrantSelectJson(plan.Id, plan.ParentId, plan.Selections);
                        await _http.PostJsonAsync($"/lol-rewards/v1/grants/{Uri.EscapeDataString(plan.Id)}/select", body, BudgetKind.Action, cancellationToken: ct)
                            .ConfigureAwait(false);
                        break;
                    }
                    case "event":
                    {
                        // No request body per claim_ipc.zig postNoContent!
                        await _http.PostJsonAsync($"/lol-event-hub/v1/events/{Uri.EscapeDataString(plan.Id)}/reward-track/claim-all", null, BudgetKind.Action, cancellationToken: ct)
                            .ConfigureAwait(false);
                        break;
                    }
                }
                results.Add(new ClaimResultEntry(plan.Source, plan.Id, plan.Title, plan.Detail));
                claimed++;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                results.Add(new ClaimResultEntry(plan.Source, plan.Id, plan.Title, plan.Detail, ex.Message));
                failed++;
            }
        }

        return new ClaimOutcome(results, claimed, failed);
    }

    private async Task<List<ClaimPlan>> CollectClaimPlansAsync(
        bool wantsMission,
        bool wantsReward,
        bool wantsEvent,
        CancellationToken ct)
    {
        var plans = new List<ClaimPlan>();

        // 1) Missions: GET /lol-missions/v1/missions, filter status == "SELECT_REWARDS"
        if (wantsMission)
        {
            try
            {
                string json = await _http.GetJsonAsync("/lol-missions/v1/missions", BudgetKind.Lcu, cancellationToken: ct)
                    .ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    int count = 0;
                    foreach (JsonElement m in doc.RootElement.EnumerateArray())
                    {
                        if (count >= ClaimItemLimit) break;
                        ClaimPlan? plan = BuildMissionPlan(m);
                        if (plan is null) continue;
                        plans.Add(plan);
                        count++;
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        // 2) Reward grants: GET /lol-rewards/v1/grants?status=PENDING_SELECTION
        if (wantsReward)
        {
            try
            {
                string json = await _http.GetJsonAsync("/lol-rewards/v1/grants?status=PENDING_SELECTION", BudgetKind.Lcu, cancellationToken: ct)
                    .ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    int count = 0;
                    foreach (JsonElement g in doc.RootElement.EnumerateArray())
                    {
                        if (count >= ClaimItemLimit) break;
                        ClaimPlan? plan = BuildRewardPlan(g);
                        if (plan is null) continue;
                        plans.Add(plan);
                        count++;
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        // 3) Event hub: GET /lol-event-hub/v1/events, check eventInfo.unclaimedRewardCount > 0
        if (wantsEvent)
        {
            try
            {
                string json = await _http.GetJsonAsync("/lol-event-hub/v1/events", BudgetKind.Lcu, cancellationToken: ct)
                    .ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    int count = 0;
                    foreach (JsonElement ev in doc.RootElement.EnumerateArray())
                    {
                        if (count >= ClaimItemLimit) break;
                        ClaimPlan? plan = BuildEventPlan(ev);
                        if (plan is null) continue;
                        plans.Add(plan);
                        count++;
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        return plans;
    }

    private static ClaimPlan? BuildMissionPlan(JsonElement mission)
    {
        if (mission.ValueKind != JsonValueKind.Object) return null;
        if (!string.Equals(GetString(mission, "status"), "SELECT_REWARDS", StringComparison.Ordinal))
            return null;
        string id = GetString(mission, "id");
        if (id.Length == 0) return null;
        if (!mission.TryGetProperty("rewards", out JsonElement rewards) || rewards.ValueKind != JsonValueKind.Array || rewards.GetArrayLength() == 0)
            return null;

        int maxSelect = 1;
        if (mission.TryGetProperty("rewardStrategy", out JsonElement strategy) && strategy.ValueKind == JsonValueKind.Object)
            maxSelect = Math.Max(1, (int)GetInt64(strategy, "selectMaxGroupCount"));

        var selections = new List<string>();
        var details = new List<string>();
        string? iconUrl = null;
        foreach (JsonElement reward in rewards.EnumerateArray())
        {
            if (reward.ValueKind != JsonValueKind.Object) continue;
            iconUrl ??= NullIfEmpty(GetString(reward, "iconUrl"));
            string group = GetString(reward, "rewardGroup");
            if (group.Length == 0) continue;
            if (selections.Count >= maxSelect) break;
            selections.Add(group);
            string desc = GetString(reward, "description");
            if (desc.Length > 0) details.Add(desc);
        }
        if (selections.Count == 0) return null;

        string title = GetString(mission, "title");
        if (title.Length == 0) title = GetString(mission, "internalName");
        return new ClaimPlan(
            $"mission:{id}",
            "mission",
            "任务",
            id,
            title,
            string.Join(" · ", details),
            iconUrl,
            selections,
            "",
            selections.Count);
    }

    private static ClaimPlan? BuildRewardPlan(JsonElement grant)
    {
        if (grant.ValueKind != JsonValueKind.Object) return null;
        if (!grant.TryGetProperty("info", out JsonElement info) || info.ValueKind != JsonValueKind.Object)
            return null;
        string id = GetString(info, "id");
        if (id.Length == 0) return null;

        if (!grant.TryGetProperty("rewardGroup", out JsonElement group) || group.ValueKind != JsonValueKind.Object)
            return null;
        string groupId = GetString(group, "id");
        if (groupId.Length == 0) groupId = GetString(info, "rewardGroupId");
        if (groupId.Length == 0) return null;

        if (!group.TryGetProperty("rewards", out JsonElement rewards) || rewards.ValueKind != JsonValueKind.Array || rewards.GetArrayLength() == 0)
            return null;

        int maxSelect = 1;
        if (group.TryGetProperty("selectionStrategyConfig", out JsonElement strategy) && strategy.ValueKind == JsonValueKind.Object)
            maxSelect = Math.Max(1, (int)GetInt64(strategy, "maxSelectionsAllowed"));

        var selections = new List<string>();
        var details = new List<string>();
        string? iconUrl = null;
        foreach (JsonElement reward in rewards.EnumerateArray())
        {
            if (reward.ValueKind != JsonValueKind.Object) continue;
            if (iconUrl is null && reward.TryGetProperty("media", out JsonElement media) && media.ValueKind == JsonValueKind.Object)
                iconUrl = NullIfEmpty(GetString(media, "iconUrl"));

            string rewardId = GetString(reward, "id");
            if (rewardId.Length == 0) continue;
            if (selections.Count >= maxSelect) break;
            selections.Add(rewardId);

            if (reward.TryGetProperty("localizations", out JsonElement rLoc) && rLoc.ValueKind == JsonValueKind.Object)
            {
                string rTitle = GetString(rLoc, "title");
                if (rTitle.Length > 0) details.Add(rTitle);
            }
        }
        if (selections.Count == 0) return null;

        string title = "";
        if (group.TryGetProperty("localizations", out JsonElement gLoc) && gLoc.ValueKind == JsonValueKind.Object)
            title = GetString(gLoc, "title");
        if (title.Length == 0 && info.TryGetProperty("grantorDescription", out JsonElement grantor) && grantor.ValueKind == JsonValueKind.Object)
            title = GetString(grantor, "appName");

        return new ClaimPlan(
            $"reward:{id}",
            "reward",
            "奖励",
            id,
            title,
            string.Join(" · ", details),
            iconUrl,
            selections,
            groupId,
            selections.Count);
    }

    private static ClaimPlan? BuildEventPlan(JsonElement ev)
    {
        if (ev.ValueKind != JsonValueKind.Object) return null;
        if (!ev.TryGetProperty("eventInfo", out JsonElement info) || info.ValueKind != JsonValueKind.Object)
            return null;
        string id = GetString(ev, "eventId");
        if (id.Length == 0) id = GetString(info, "eventId");
        if (id.Length == 0) return null;
        int unclaimed = (int)GetInt64(info, "unclaimedRewardCount");
        if (unclaimed <= 0) return null;

        return new ClaimPlan(
            $"event:{id}",
            "event",
            "事件中心",
            id,
            GetString(info, "eventName"),
            $"奖励轨道待领 {unclaimed} 项",
            NullIfEmpty(GetString(info, "eventIcon")),
            [],
            "",
            unclaimed);
    }

    public async Task<GameflowActionResult> ExecuteGameflowActionAsync(string action, CancellationToken ct = default)
    {
        string normalized = (action ?? "").Trim().ToLowerInvariant();
        if (!_http.HasCredentials)
            return new GameflowActionResult(normalized, false, "None", "未连接到英雄联盟客户端");

        string phase = await FetchGameflowPhaseAsync(ct).ConfigureAwait(false);
        try
        {
            switch (normalized)
            {
                case "dodge":
                {
                    bool ok = await ExecuteDodgeAsync(ct).ConfigureAwait(false);
                    return new GameflowActionResult(normalized, ok, phase, ok ? "已执行秒退请求" : "秒退请求失败");
                }
                case "leave-lobby":
                    await _http.DeleteAsync("/lol-lobby/v1/lobby", BudgetKind.Action, cancellationToken: ct).ConfigureAwait(false);
                    return new GameflowActionResult(normalized, true, phase, "已退出房间");
                case "play-again":
                    await _http.PostJsonAsync("/lol-lobby/v2/play-again", null, BudgetKind.Action, cancellationToken: ct).ConfigureAwait(false);
                    return new GameflowActionResult(normalized, true, phase, "已发起再来一局");
                case "reconnect":
                    await _http.PostJsonAsync("/lol-gameflow/v1/reconnect", null, BudgetKind.Action, cancellationToken: ct).ConfigureAwait(false);
                    return new GameflowActionResult(normalized, true, phase, "已发起重连对局");
                case "ack-failed-launch":
                    await _http.PostJsonAsync("/lol-gameflow/v1/ack-failed-to-launch", null, BudgetKind.Action, cancellationToken: ct).ConfigureAwait(false);
                    return new GameflowActionResult(normalized, true, phase, "已确认启动失败提示");
                default:
                    return new GameflowActionResult(normalized, false, phase, $"不支持的操作：{action}");
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new GameflowActionResult(normalized, false, phase, ex.Message);
        }
    }

    private async Task<bool> ExecuteDodgeAsync(CancellationToken ct)
    {
        try
        {
            const string quitPath =
                "/lol-login/v1/session/invoke?destination=lcdsServiceProxy&method=call&args=%5B%22%22,%22teambuilder-draft%22,%22quitV2%22,%22%22%5D";
            await _http.PostJsonAsync(quitPath, null, BudgetKind.Action, cancellationToken: ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            // Fallback using invalid dodge sentinel championId (1145141919810) on current champ-select action.
            try
            {
                string sessionJson = await _http.GetJsonAsync("/lol-champ-select/v1/session", BudgetKind.Action, cancellationToken: ct)
                    .ConfigureAwait(false);
                using var doc = JsonDocument.Parse(sessionJson);
                int localCellId = (int)GetInt64(doc.RootElement, "localPlayerCellId");
                if (doc.RootElement.TryGetProperty("actions", out JsonElement groups) && groups.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement grp in groups.EnumerateArray())
                    {
                        if (grp.ValueKind != JsonValueKind.Array) continue;
                        foreach (JsonElement act in grp.EnumerateArray())
                        {
                            if (act.ValueKind == JsonValueKind.Object &&
                                (int)GetInt64(act, "actorCellId") == localCellId &&
                                !GetBool(act, "completed"))
                            {
                                int aid = (int)GetInt64(act, "id");
                                string body = $"{{\"championId\":{DodgeSentinelChampionId},\"completed\":true}}";
                                await _http.PatchJsonAsync($"/lol-champ-select/v1/session/actions/{aid}", body, BudgetKind.Action, cancellationToken: ct)
                                    .ConfigureAwait(false);
                                return true;
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
            return false;
        }
    }

    // ---- Player Tags, Shortcuts, Automation, Launcher, Assets, Meta ----

    public IReadOnlyDictionary<string, IReadOnlyList<string>> GetPlayerTags(IReadOnlyList<string> puuids)
    {
        string selfPuuid;
        lock (_stateGate) selfPuuid = _connection.Puuid ?? "local";
        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string p in puuids)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            var notes = _db.GetPlayerNotes(selfPuuid, p);
            if (notes.Count > 0) map[p] = notes;
        }
        return map;
    }

    public long UpdatePlayerTag(string targetPuuid, IReadOnlyList<string> notes)
    {
        string selfPuuid;
        lock (_stateGate) selfPuuid = _connection.Puuid ?? "local";
        return _db.SavePlayerNotes(selfPuuid, targetPuuid, PlayerTagEngine.NormalizeNotes(notes));
    }

    public string ExportPlayerTagsJson()
    {
        string selfPuuid;
        lock (_stateGate) selfPuuid = _connection.Puuid ?? "local";
        return TagExportService.Export(_db.GetAllPlayerTags(selfPuuid));
    }

    public TagImportResult ImportPlayerTagsJson(string json)
    {
        TagImportResult parsed = TagExportService.ParseAndValidate(json);
        if (!parsed.Ok) return parsed;
        string selfPuuid;
        lock (_stateGate) selfPuuid = _connection.Puuid ?? "local";
        _db.UpsertTaggedPlayersBatch(parsed.Entries, selfPuuid: selfPuuid);
        return parsed;
    }

    public ShortcutValidation ValidateShortcutTemplate(string template)
    {
        PlayerProfile? sample;
        lock (_stateGate) sample = _lastLobby?.Ally.FirstOrDefault();
        return ShortcutEngine.Validate(template, sample);
    }

    public async Task<IReadOnlyList<string>> PreviewShortcutAsync(ShortcutDefinition shortcut, CancellationToken ct = default)
    {
        LiveLobby lobby = await GetLiveLobbyAsync(ct).ConfigureAwait(false);
        IReadOnlyList<EncounterRecord> encounters = await GetEncountersAsync(null, 40, lobby.GameId, ct).ConfigureAwait(false);
        return ShortcutEngine.BuildLines(shortcut, lobby, encounters, Config.Automation.ShortcutRecentGameCount, chatExpanded: false);
    }

    public async Task<ShortcutSendResult> SendShortcutAsync(string shortcutId, CancellationToken ct = default)
    {
        ShortcutDefinition? sc = Config.Automation.Shortcuts.FirstOrDefault(s => s.Id == shortcutId);
        if (sc is null)
            return new ShortcutSendResult(false, shortcutId, [], "未找到该快捷消息");

        if (!_http.HasCredentials)
            return new ShortcutSendResult(false, shortcutId, [], "未连接到英雄联盟客户端");

        LiveLobby lobby = await GetLiveLobbyAsync(ct).ConfigureAwait(false);
        IReadOnlyList<EncounterRecord> encounters = await GetEncountersAsync(null, 40, lobby.GameId, ct).ConfigureAwait(false);
        bool isEncounter = string.Equals(sc.Target, "encounter", StringComparison.OrdinalIgnoreCase);

        IReadOnlyList<string> sendLines = ShortcutEngine.BuildLines(sc, lobby, encounters, Config.Automation.ShortcutRecentGameCount, chatExpanded: !isEncounter);

        if (sendLines.Count == 0)
            return new ShortcutSendResult(false, shortcutId, [], "没有可发送的消息内容");

        try
        {
            await VerifyActionAccountAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new ShortcutSendResult(false, shortcutId, sendLines, ex.Message);
        }

        string phase = lobby.Phase ?? "";
        // Win32 input fallback is strictly ONLY for active in-game chat (InProgress / GameStart).
        if (string.Equals(phase, "InProgress", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(phase, "GameStart", StringComparison.OrdinalIgnoreCase))
        {
            _hotkeys.BeginSend(shortcutId);
            try
            {
                var (ok, err) = await _inputSender.SendLinesAsync(sendLines, Config.Automation.ShortcutSendIntervalMs, ct)
                    .ConfigureAwait(false);
                return new ShortcutSendResult(ok, shortcutId, sendLines, err);
            }
            finally
            {
                _hotkeys.EndSend();
            }
        }

        // Client chat rooms (Lobby / Matchmaking / ChampSelect / ReadyCheck / EndOfGame) use LCU conversations API.
        string? convType = ResolveChatConversationType(phase, sc.Target);
        if (convType is null)
            return new ShortcutSendResult(false, shortcutId, sendLines, $"当前阶段（{phase}）不支持发送快捷消息");

        try
        {
            string convJson = await _http.GetJsonAsync("/lol-chat/v1/conversations", BudgetKind.Action, cancellationToken: ct)
                .ConfigureAwait(false);
            string? convId = FindConversationId(convJson, convType);
            if (string.IsNullOrEmpty(convId))
                return new ShortcutSendResult(false, shortcutId, sendLines, "未找到可用的客户端聊天会话");

            string body = BuildChatMessageBody(sendLines);
            if (body.Length == 0)
                return new ShortcutSendResult(false, shortcutId, sendLines, "没有可发送的消息内容");

            await _http.PostJsonAsync($"/lol-chat/v1/conversations/{Uri.EscapeDataString(convId)}/messages", body, BudgetKind.Action, cancellationToken: ct)
                .ConfigureAwait(false);
            return new ShortcutSendResult(true, shortcutId, sendLines);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new ShortcutSendResult(false, shortcutId, sendLines, $"发送聊天消息失败：{ex.Message}");
        }
    }

    public async Task<IReadOnlyList<AutomationActionResult>> RunAutomationTickAsync(CancellationToken ct = default)
    {
        ConnectionState conn;
        lock (_stateGate) conn = _connection;
        if (conn.Status != ConnectionStatus.Connected || !_http.HasCredentials)
            return [];

        IReadOnlyDictionary<int, double>? aramWinRates = null;
        if (Config.Automation.AramAutoTrade && string.Equals(conn.Phase, "ChampSelect", StringComparison.OrdinalIgnoreCase))
        {
            var balMap = PeekAramBalanceAndRefreshIfStale();
            if (balMap.Count > 0)
            {
                // Optional win-rate lookup hook stays empty when OP.GG balance only holds modifiers.
                aramWinRates = null;
            }
        }
        return await _automation.TickAsync(Config.Automation, conn.Phase, _http, ct, aramWinRates).ConfigureAwait(false);
    }

    public IReadOnlyList<ClientLaunchEntry> GetClientInstallations() => _launcher.DiscoverInstallations();

    public ClientLaunchResult LaunchClient(string? id = null) => _launcher.Launch(id);

    public Task<AssetPayload> GetAssetAsync(string kind, long id, string? path = null, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(path) && AssetService.IsLcuAssetPath(path))
            return _assets.GetAssetByPathAsync(path, ct);
        return _assets.GetAssetAsync(kind, id, ct);
    }

    public Task<AnnouncementNotice?> GetAnnouncementAsync(bool force = false, CancellationToken ct = default) =>
        _announcements.GetLatestAnnouncementAsync(forceRefresh: force, cancellationToken: ct);

    public async Task<CnPatchNote?> GetLatestPatchNoteAsync(CancellationToken ct = default)
    {
        try
        {
            return await _patchNotes.GetLatestPatchNoteAsync(cancellationToken: ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    public Task<ReleaseUpdate?> CheckUpdateAsync(CancellationToken ct = default) =>
        _updates.CheckForUpdateAsync(DomainConstants.AppVersion, ct);

    public async Task<bool> ExportMatchAsync(MatchSummary match, string targetPath, CancellationToken ct = default)
    {
        try
        {
            EnsureParentDirectory(targetPath);
            string json = MatchExportFormatter.FormatJson(match);
            await File.WriteAllTextAsync(targetPath, json, Encoding.UTF8, ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> ExportMatchCsvAsync(MatchSummary match, string targetPath, CancellationToken ct = default)
    {
        try
        {
            EnsureParentDirectory(targetPath);
            string csv = MatchExportFormatter.FormatCsv(match);
            await File.WriteAllTextAsync(targetPath, csv, Encoding.UTF8, ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public IReadOnlyList<FailedRequestEntry> GetRecentHttpFailures() => _http.GetRecentFailures();

    // ---- Internal parsing & LCU helpers ----

    private async Task<ConnectionState> EnsureConnectedOrRefreshAsync(CancellationToken ct)
    {
        ConnectionState conn;
        lock (_stateGate) conn = _connection;
        if (conn.Status == ConnectionStatus.Connected && _http.HasCredentials)
            return conn;
        return await RefreshConnectionAsync(ct).ConfigureAwait(false);
    }

    private async Task<string> FetchGameflowPhaseAsync(CancellationToken ct)
    {
        try
        {
            string raw = await _http.GetJsonAsync("/lol-gameflow/v1/gameflow-phase", BudgetKind.Roster, cancellationToken: ct)
                .ConfigureAwait(false);
            return UnquoteJsonString(raw);
        }
        catch (OperationCanceledException) { throw; }
        catch { return "None"; }
    }

    private async Task<string> TryFetchPlatformIdAsync(CancellationToken ct)
    {
        try
        {
            string raw = await _http.GetJsonAsync("/lol-platform-config/v1/namespaces/LoginDataPacket/platformId", BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
            string id = UnquoteJsonString(raw);
            if (id.Length > 0) return id;
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        try
        {
            string raw = await _http.GetJsonAsync("/riotclient/region-locale", BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(raw);
            return GetString(doc.RootElement, "region");
        }
        catch (OperationCanceledException) { throw; }
        catch { return ""; }
    }

    private async Task<(RankQueueSummary? Solo, RankQueueSummary? Flex)> TryFetchCurrentRankedStatsAsync(CancellationToken ct)
    {
        try
        {
            string json = await _http.GetJsonAsync("/lol-ranked/v1/current-ranked-stats", BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
            return ParseRankedStats(json);
        }
        catch (OperationCanceledException) { throw; }
        catch { return (null, null); }
    }

    private async Task<string?> TryFetchAvailabilityAsync(CancellationToken ct)
    {
        try
        {
            string json = await _http.GetJsonAsync("/lol-chat/v1/me", BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            return NullIfEmpty(GetString(doc.RootElement, "availability"));
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private async Task<string?> TryFetchCurrentQueueLabelAsync(string phase, CancellationToken ct)
    {
        if (string.Equals(phase, "None", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            string json = await _http.GetJsonAsync("/lol-gameflow/v1/session", BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("gameData", out JsonElement gd) &&
                gd.TryGetProperty("queue", out JsonElement q) && q.ValueKind == JsonValueKind.Object)
            {
                return QueueCatalog.ResolveLabel((int)GetInt64(q, "id"), GetString(q, "gameMode"));
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        return null;
    }

    private async Task<string> TryFetchPatchAsync(CancellationToken ct)
    {
        try
        {
            string raw = await _http.GetJsonAsync("/lol-patch/v1/game-version", BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
            string version = UnquoteJsonString(raw);
            string[] parts = version.Split('.');
            return parts.Length >= 2 ? $"{parts[0]}.{parts[1]}" : version;
        }
        catch (OperationCanceledException) { throw; }
        catch { return ""; }
    }

    private Task<string?> TryFetchRsoAccessTokenAsync(CancellationToken ct)
    {
        long nowTicks = Stopwatch.GetTimestamp();
        lock (_rsoTokenGate)
        {
            if (!string.IsNullOrWhiteSpace(_cachedRsoToken) && nowTicks - _cachedRsoTokenAtTicks < RsoTokenTtlTicks)
                return Task.FromResult<string?>(_cachedRsoToken);
        }

        return _rsoTokenCoalescer.RunAsync("rso", async sharedCt =>
        {
            long recheckTicks = Stopwatch.GetTimestamp();
            lock (_rsoTokenGate)
            {
                if (!string.IsNullOrWhiteSpace(_cachedRsoToken) && recheckTicks - _cachedRsoTokenAtTicks < RsoTokenTtlTicks)
                    return _cachedRsoToken;
            }

            try
            {
                string raw = await _http.GetJsonAsync("/lol-rso-auth/v1/authorization/access-token", BudgetKind.Lcu, cancellationToken: sharedCt)
                    .ConfigureAwait(false);
                using var doc = JsonDocument.Parse(raw);
                string? token = NullIfEmpty(GetString(doc.RootElement, "token"));
                if (!string.IsNullOrWhiteSpace(token))
                {
                    lock (_rsoTokenGate)
                    {
                        _cachedRsoToken = token;
                        _cachedRsoTokenAtTicks = Stopwatch.GetTimestamp();
                    }
                }
                return token;
            }
            catch (OperationCanceledException) { throw; }
            catch { return null; }
        }, ct);
    }

    private async Task<string?> TryFetchSgpMatchHistoryAsync(string puuid, string? platformId, int start, int count, CancellationToken ct)
    {
        string? token = await TryFetchRsoAccessTokenAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token)) return null;

        string? located = GetCachedLocatedSgpServer(puuid);
        IReadOnlyList<string> order = SgpCatalog.FallbackProbeOrder(located, platformId);

        SgpProbeResult<string> probe = await SgpClient.ProbeServersAsync(
            order,
            async (subId, probeCt) =>
            {
                string? url = SgpCatalog.BuildPlayerMatchHistoryUrl(subId, puuid, start, count);
                if (url is null) return (false, (string?)null);
                string resp = await _http.GetBearerUrlAsync(
                        url,
                        token,
                        BudgetKind.Remote,
                        timeout: SgpClient.DefaultProbeTimeout,
                        cancellationToken: probeCt)
                    .ConfigureAwait(false);
                bool ok = !string.IsNullOrWhiteSpace(resp);
                return (ok, ok ? resp : null);
            },
            maxConcurrency: OriginBudget.GetLimit(BudgetKind.Remote),
            perProbeTimeout: SgpClient.DefaultProbeTimeout,
            cancellationToken: ct).ConfigureAwait(false);

        if (probe.LocatedServerId is { } server && !string.IsNullOrWhiteSpace(probe.Value))
        {
            RememberLocatedSgpServer(puuid, server);
            return probe.Value;
        }
        return null;
    }

    private async Task<string?> TryFetchSgpMatchEndpointAsync(long gameId, string? platformId, bool details, CancellationToken ct, string? subjectPuuid = null)
    {
        string? token = await TryFetchRsoAccessTokenAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token)) return null;

        string? located = GetCachedLocatedSgpServer(subjectPuuid);
        IReadOnlyList<string> order = SgpCatalog.FallbackProbeOrder(located, platformId);

        SgpProbeResult<string> probe = await SgpClient.ProbeServersAsync(
            order,
            async (subId, probeCt) =>
            {
                string? url = details
                    ? SgpCatalog.BuildMatchDetailsUrl(subId, gameId)
                    : SgpCatalog.BuildMatchSummaryUrl(subId, gameId);
                if (url is null) return (false, (string?)null);
                string resp = await _http.GetBearerUrlAsync(
                        url,
                        token,
                        BudgetKind.Remote,
                        timeout: SgpClient.DefaultProbeTimeout,
                        cancellationToken: probeCt)
                    .ConfigureAwait(false);
                bool ok = !string.IsNullOrWhiteSpace(resp);
                return (ok, ok ? resp : null);
            },
            maxConcurrency: OriginBudget.GetLimit(BudgetKind.Remote),
            perProbeTimeout: SgpClient.DefaultProbeTimeout,
            cancellationToken: ct).ConfigureAwait(false);

        if (probe.LocatedServerId is { } server && !string.IsNullOrWhiteSpace(probe.Value))
        {
            if (!string.IsNullOrWhiteSpace(subjectPuuid))
                RememberLocatedSgpServer(subjectPuuid, server);
            return probe.Value;
        }
        return null;
    }

    private async Task<PlayerStatSummary> FetchSinglePlayerStatAsync(string puuid, CancellationToken ct)
    {
        // Fetch summoner profile (level + identity fallback) and ranked stats concurrently.
        Task<(int? Level, string? GameName, string? TagLine, int? IconId)> profileTask = FetchSummonerProfileAsync(puuid, ct);
        Task<(RankQueueSummary? Solo, RankQueueSummary? Flex, bool Failed)> rankTask = FetchRawRankedStatsAsync(puuid, ct);
        await Task.WhenAll(profileTask, rankTask).ConfigureAwait(false);

        var prof = await profileTask.ConfigureAwait(false);
        (RankQueueSummary? solo, RankQueueSummary? flex, bool rankedFailed) = await rankTask.ConfigureAwait(false);

        // Same-region graceful fallback via leagues-ledge dual-token SGP endpoint when LCU ranked-stats fails.
        if (rankedFailed || (solo is null && flex is null))
        {
            string? platformId;
            lock (_stateGate) platformId = _connection.PlatformId;
            string? located = GetCachedLocatedSgpServer(puuid);

            string currentSub = SgpCatalog.StripTencentPrefix(platformId);
            bool sameRegion = currentSub.Length > 0 &&
                              (string.IsNullOrWhiteSpace(located) ||
                               string.Equals(SgpCatalog.StripTencentPrefix(located), currentSub, StringComparison.OrdinalIgnoreCase));
            if (sameRegion)
            {
                try
                {
                    var ledge = await _sgpGsm.GetLeaguesLedgeRankedAsync(_http, currentSub, puuid, ct).ConfigureAwait(false);
                    if (ledge is { } l)
                    {
                        solo ??= l.Solo;
                        flex ??= l.Flex;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }
        }

        return new PlayerStatSummary(puuid, prof.Level, solo, flex, prof.GameName, prof.TagLine, prof.IconId);
    }

    private async Task<(int? Level, string? GameName, string? TagLine, int? IconId)> FetchSummonerProfileAsync(string puuid, CancellationToken ct)
    {
        try
        {
            string sumJson = await _http.GetJsonAsync($"/lol-summoner/v1/summoners-by-puuid-cached/{Uri.EscapeDataString(puuid)}", BudgetKind.Profiles, cancellationToken: ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(sumJson);
            JsonElement root = doc.RootElement;
            string gName = FirstNonEmpty(
                GetString(root, "gameName"),
                GetString(root, "displayName"),
                GetString(root, "summonerName"),
                GetString(root, "internalName"));
            string tag = FirstNonEmpty(GetString(root, "tagLine"), GetString(root, "gameTag"));
            int icon = (int)GetInt64(root, "profileIconId");
            return (
                GetNullableInt32(root, "summonerLevel"),
                gName.Length > 0 ? gName : null,
                tag.Length > 0 ? tag : null,
                icon > 0 ? icon : null);
        }
        catch (OperationCanceledException) { throw; }
        catch { return (null, null, null, null); }
    }

    private static bool IsPlaceholderPlayerName(string? name) =>
        string.IsNullOrWhiteSpace(name) ||
        string.Equals(name, "未知玩家", StringComparison.Ordinal) ||
        IsUuidLike(name);

    private static string FirstNonEmpty(params ReadOnlySpan<string?> values)
    {
        foreach (string? v in values)
        {
            if (!string.IsNullOrWhiteSpace(v))
                return v.Trim();
        }
        return "";
    }

    private async Task<(RankQueueSummary? Solo, RankQueueSummary? Flex, bool Failed)> FetchRawRankedStatsAsync(string puuid, CancellationToken ct)
    {
        try
        {
            string rankJson = await _http.GetJsonAsync($"/lol-ranked/v1/ranked-stats/{Uri.EscapeDataString(puuid)}", BudgetKind.Profiles, cancellationToken: ct)
                .ConfigureAwait(false);
            var (solo, flex) = ParseRankedStats(rankJson);
            return (solo, flex, false);
        }
        catch (OperationCanceledException) { throw; }
        catch { return (null, null, true); }
    }

    private async Task<string> ResolveSubjectPuuidAsync(string? subject, ConnectionState conn, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return conn.Puuid ?? "";

        string trimmed = subject.Trim();
        if (IsUuidLike(trimmed)) return trimmed;
        if (string.Equals(trimmed, conn.RiotId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, conn.GameName, StringComparison.OrdinalIgnoreCase))
            return conn.Puuid ?? "";

        if (_puuidByRiotIdCache.TryGet(trimmed, out string? cachedPuuid))
            return cachedPuuid;

        var found = await TryLookupSummonerByNameAsync(trimmed, ct).ConfigureAwait(false);
        if (found is { Puuid.Length: > 0 })
        {
            _puuidByRiotIdCache.Set(trimmed, found.Puuid);
            if (!string.IsNullOrWhiteSpace(found.TagLine))
                _puuidByRiotIdCache.Set(found.RiotId, found.Puuid);
            return found.Puuid;
        }
        return "";
    }

    private async Task<SummonerSearchCandidate?> TryLookupSummonerByPuuidAsync(string puuid, CancellationToken ct)
    {
        try
        {
            string json = await _http.GetJsonAsync($"/lol-summoner/v1/summoners-by-puuid-cached/{Uri.EscapeDataString(puuid)}", BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            return ParseSummonerCandidate(doc.RootElement);
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private async Task<SummonerSearchCandidate?> TryLookupSummonerByNameAsync(string nameOrRiotId, CancellationToken ct)
    {
        string trimmed = (nameOrRiotId ?? "").Trim();
        if (trimmed.Length == 0) return null;

        int hash = trimmed.IndexOf('#');
        bool wantsTag = hash >= 0;
        string wantName = wantsTag ? trimmed[..hash].Trim() : trimmed;
        string wantTag = wantsTag ? trimmed[(hash + 1)..].Trim() : "";

        try
        {
            string json = await _http.GetJsonNoRetryAsync($"/lol-summoner/v1/summoners?name={Uri.EscapeDataString(trimmed)}", BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            JsonElement summoner = doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0
                ? doc.RootElement[0]
                : doc.RootElement;
            SummonerSearchCandidate? candidate = ParseSummonerCandidate(summoner);
            if (candidate is null) return null;

            // CRITICAL: LCU summoners?name= ignores unresolvable input and returns *self*!
            // Verify gameName (and tagLine when '#' was supplied) strictly matches the query.
            if (!string.Equals(candidate.GameName, wantName, StringComparison.OrdinalIgnoreCase))
                return null;
            if (wantsTag && !string.Equals(candidate.TagLine, wantTag, StringComparison.OrdinalIgnoreCase))
                return null;

            return candidate;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private async Task<List<SummonerSearchCandidate>> TryLookupRiotClientAliasesAsync(
        string gameName,
        string? tagLine,
        string? platformId,
        CancellationToken ct)
    {
        var list = new List<SummonerSearchCandidate>();
        if (!_http.HasRiotClientCredentials || string.IsNullOrWhiteSpace(gameName))
            return list;

        try
        {
            string path = string.IsNullOrWhiteSpace(tagLine)
                ? $"/player-account/aliases/v1/lookup?gameName={Uri.EscapeDataString(gameName)}"
                : $"/player-account/aliases/v1/lookup?gameName={Uri.EscapeDataString(gameName)}&tagLine={Uri.EscapeDataString(tagLine)}";
            string json = await _http.GetRiotClientJsonAsync(path, BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in doc.RootElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string puuid = GetString(item, "puuid");
                    if (puuid.Length == 0) continue;
                    string gName = gameName;
                    string tLine = tagLine ?? "";
                    if (item.TryGetProperty("alias", out JsonElement aliasObj) && aliasObj.ValueKind == JsonValueKind.Object)
                    {
                        string ag = GetString(aliasObj, "game_name");
                        string at = GetString(aliasObj, "tag_line");
                        if (ag.Length > 0) gName = ag;
                        if (at.Length > 0) tLine = at;
                    }
                    else
                    {
                        string ag = GetString(item, "gameName");
                        string at = GetString(item, "tagLine");
                        if (ag.Length > 0) gName = ag;
                        if (at.Length > 0) tLine = at;
                    }
                    list.Add(new SummonerSearchCandidate(gName, tLine, puuid, platformId));
                }
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                SummonerSearchCandidate? c = ParseSummonerCandidate(doc.RootElement);
                if (c is not null) list.Add(c with { SgpServerId = platformId });
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        return list;
    }

    private async Task<SummonerSearchCandidate?> TryLookupSummonerAliasesBatchAsync(
        string gameName,
        string tagLine,
        string? platformId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(gameName) || string.IsNullOrWhiteSpace(tagLine))
            return null;
        try
        {
            string body = $"[{{\"gameName\":\"{JsonEscape(gameName)}\",\"tagLine\":\"{JsonEscape(tagLine)}\"}}]";
            string json = await _http.PostJsonAsync("/lol-summoner/v1/summoners/aliases", body, BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            JsonElement item = doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0
                ? doc.RootElement[0]
                : doc.RootElement;
            SummonerSearchCandidate? candidate = ParseSummonerCandidate(item);
            if (candidate is null) return null;
            if (!string.Equals(candidate.GameName, gameName, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(candidate.TagLine, tagLine, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            return candidate with { SgpServerId = platformId };
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private async Task<Dictionary<string, (string GameName, string TagLine)>> ResolveNamesetsForPuuidsAsync(
        IReadOnlyList<string> puuids,
        CancellationToken ct)
    {
        var map = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
        if (!_http.HasRiotClientCredentials || puuids.Count == 0)
            return map;

        try
        {
            string body = $"{{\"puuids\":[{string.Join(',', puuids.Distinct(StringComparer.OrdinalIgnoreCase).Select(p => $"\"{JsonEscape(p)}\""))}]}}";
            string json = await _http.PostRiotClientJsonAsync("/player-account/lookup/v1/namesets-for-puuids", body, BudgetKind.Lcu, cancellationToken: ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("namesets", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
                return map;

            foreach (JsonElement ns in arr.EnumerateArray())
            {
                if (ns.ValueKind != JsonValueKind.Object) continue;
                string puuid = GetString(ns, "puuid");
                if (puuid.Length == 0) continue;
                if (!ns.TryGetProperty("gnt", out JsonElement gnt) || gnt.ValueKind != JsonValueKind.Object)
                    continue;
                string gName = GetString(gnt, "gameName");
                string tLine = GetString(gnt, "tagLine");
                if (gName.Length > 0 || tLine.Length > 0)
                    map[puuid] = (gName, tLine);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        return map;
    }

    private static SummonerSearchCandidate? ParseSummonerCandidate(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        string puuid = GetString(obj, "puuid");
        if (puuid.Length == 0) return null;
        string name = GetString(obj, "gameName");
        if (name.Length == 0) name = GetString(obj, "displayName");
        string tag = GetString(obj, "tagLine");
        int? lvl = GetNullableInt32(obj, "summonerLevel");
        return new SummonerSearchCandidate(name, tag, puuid, SummonerLevel: lvl);
    }

    private List<MatchSummary> ParseMatchHistoryResponse(string json, string subjectPuuid, string source)
    {
        var results = new List<MatchSummary>();
        if (string.IsNullOrWhiteSpace(json)) return results;

        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            JsonElement gamesArray = default;

            if (root.ValueKind == JsonValueKind.Array)
            {
                gamesArray = root;
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("games", out JsonElement gamesProp))
                {
                    if (gamesProp.ValueKind == JsonValueKind.Array)
                        gamesArray = gamesProp;
                    else if (gamesProp.ValueKind == JsonValueKind.Object &&
                             gamesProp.TryGetProperty("games", out JsonElement nested) && nested.ValueKind == JsonValueKind.Array)
                        gamesArray = nested;
                }
            }

            if (gamesArray.ValueKind != JsonValueKind.Array) return results;
            foreach (JsonElement gameEl in gamesArray.EnumerateArray())
            {
                MatchSummary? summary = ParseGameElement(gameEl, subjectPuuid, source);
                if (summary is not null) results.Add(summary);
            }
        }
        catch (JsonException) { }

        return results;
    }

    private MatchSummary? ParseGameObject(string json, string subjectPuuid, string source)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return ParseGameElement(doc.RootElement, subjectPuuid, source);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private MatchSummary? ParseGameElement(JsonElement rawRoot, string subjectPuuid, string source)
    {
        JsonElement game = rawRoot;
        if (game.ValueKind != JsonValueKind.Object) return null;

        // Unwrap SGP { json: { ... } } or { json: "{...}" }
        JsonDocument? ownedInner = null;
        try
        {
            if (game.TryGetProperty("json", out JsonElement sgpJson))
            {
                if (sgpJson.ValueKind == JsonValueKind.Object)
                {
                    game = sgpJson;
                }
                else if (sgpJson.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(sgpJson.GetString()))
                {
                    ownedInner = JsonDocument.Parse(sgpJson.GetString()!);
                    game = ownedInner.RootElement;
                }
            }

            if (game.TryGetProperty("info", out JsonElement info) && info.ValueKind == JsonValueKind.Object)
                game = info;

            long gameId = GetInt64(game, "gameId");
            if (gameId <= 0) return null;

            int queueId = (int)GetInt64(game, "queueId");
            string gameMode = GetString(game, "gameMode");
            string queueName = QueueCatalog.ResolveLabel(queueId, gameMode);
            double durationSec = GetDouble(game, "gameDuration");
            double durationMin = durationSec > 0 ? durationSec / 60.0 : 0;

            string playedAt = GetString(game, "gameCreationDate");
            if (playedAt.Length == 0)
            {
                long creationMs = GetInt64(game, "gameCreation");
                if (creationMs > 0)
                    playedAt = DateTimeOffset.FromUnixTimeMilliseconds(creationMs).ToString("O");
            }

            // Optional LCU participantIdentities mapping (participantId -> player name/tag/puuid)
            var identities = new Dictionary<int, (string Puuid, string GameName, string TagLine)>();
            if (game.TryGetProperty("participantIdentities", out JsonElement idArr) && idArr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement idEntry in idArr.EnumerateArray())
                {
                    int pid = (int)GetInt64(idEntry, "participantId");
                    if (pid <= 0 || !idEntry.TryGetProperty("player", out JsonElement pl) || pl.ValueKind != JsonValueKind.Object)
                        continue;
                    string gName = GetString(pl, "gameName");
                    if (gName.Length == 0) gName = GetString(pl, "summonerName");
                    identities[pid] = (GetString(pl, "puuid"), gName, GetString(pl, "tagLine"));
                }
            }

            var rawParticipants = new List<(int Pid, int Team, string Puuid, string Name, string Tag, bool IsBot, int ChampId, string Pos,
                int K, int D, int A, int Dmg, int Taken, int Heal, int Gold, int Cs, bool Win,
                IReadOnlyList<ItemSummary> Items, IReadOnlyList<SpellSummary> Spells, IReadOnlyList<RuneSummary> Runes,
                int TowerDmg, int TurretKills, int WardsPlaced, int WardsKilled, int VisionScore, int VisionBought, int SightBought,
                string TimelineLane)>();

            if (game.TryGetProperty("participants", out JsonElement partsEl) && partsEl.ValueKind == JsonValueKind.Array)
            {
                int idx = 0;
                foreach (JsonElement p in partsEl.EnumerateArray())
                {
                    idx++;
                    if (p.ValueKind != JsonValueKind.Object) continue;
                    int pid = (int)GetInt64(p, "participantId");
                    if (pid <= 0) pid = idx;
                    int team = (int)GetInt64(p, "teamId");
                    if (team is not (DomainConstants.TeamBlue or DomainConstants.TeamRed))
                        team = pid <= 5 ? DomainConstants.TeamBlue : DomainConstants.TeamRed;

                    string puuid = GetString(p, "puuid");
                    string name = GetString(p, "riotIdGameName");
                    if (name.Length == 0) name = GetString(p, "summonerName");
                    string tag = GetString(p, "riotIdTagline");
                    if (tag.Length == 0) tag = GetString(p, "riotIdTagLine");

                    if (identities.TryGetValue(pid, out var idInfo))
                    {
                        if (puuid.Length == 0) puuid = idInfo.Puuid;
                        if (name.Length == 0) name = idInfo.GameName;
                        if (tag.Length == 0) tag = idInfo.TagLine;
                    }

                    bool isBot = puuid == "0" || GetBool(p, "botParticipant");
                    int champId = (int)GetInt64(p, "championId");

                    JsonElement stats = p.TryGetProperty("stats", out JsonElement stObj) && stObj.ValueKind == JsonValueKind.Object
                        ? stObj
                        : p;

                    int kills = (int)Math.Max(0, GetInt64(stats, "kills"));
                    int deaths = (int)Math.Max(0, GetInt64(stats, "deaths"));
                    int assists = (int)Math.Max(0, GetInt64(stats, "assists"));
                    int dmg = (int)Math.Max(0, GetInt64(stats, "totalDamageDealtToChampions"));
                    int taken = (int)Math.Max(0, GetInt64(stats, "totalDamageTaken"));
                    int heal = (int)Math.Max(0, GetInt64(stats, "totalHeal"));
                    int gold = (int)Math.Max(0, GetInt64(stats, "goldEarned"));
                    int cs = (int)Math.Max(0, GetInt64(stats, "totalMinionsKilled") + GetInt64(stats, "neutralMinionsKilled"));
                    bool win = GetBool(stats, "win");
                    int towerDmg = (int)Math.Max(0, GetInt64(stats, "damageDealtToTurrets"));
                    int turretKills = (int)Math.Max(0, GetInt64(stats, "turretKills"));
                    int wardsPlaced = (int)Math.Max(0, GetInt64(stats, "wardsPlaced"));
                    int wardsKilled = (int)Math.Max(0, GetInt64(stats, "wardsKilled"));
                    int visionScore = (int)Math.Max(0, GetInt64(stats, "visionScore"));
                    int visionBought = (int)Math.Max(0, GetInt64(stats, "visionWardsBoughtInGame"));
                    int sightBought = (int)Math.Max(0, GetInt64(stats, "sightWardsBoughtInGame"));

                    var items = new List<ItemSummary>(8);
                    for (int slot = 0; slot <= 7; slot++)
                    {
                        int itemId = (int)GetInt64(stats, $"item{slot}");
                        if (itemId > 0)
                            items.Add(new ItemSummary(itemId, Slot: slot));
                    }

                    var spells = new List<SpellSummary>(2);
                    int sp1 = (int)GetInt64(p, "spell1Id");
                    if (sp1 <= 0) sp1 = (int)GetInt64(p, "summoner1Id");
                    int sp2 = (int)GetInt64(p, "spell2Id");
                    if (sp2 <= 0) sp2 = (int)GetInt64(p, "summoner2Id");
                    if (sp1 > 0) spells.Add(new SpellSummary(sp1));
                    if (sp2 > 0) spells.Add(new SpellSummary(sp2));

                    var runes = ParseRunes(p, stats);

                    string rawPos = GetString(p, "teamPosition");
                    if (rawPos.Length == 0) rawPos = GetString(p, "individualPosition");
                    string timelineLane = "";
                    if (p.TryGetProperty("timeline", out JsonElement tl) && tl.ValueKind == JsonValueKind.Object)
                    {
                        timelineLane = GetString(tl, "lane");
                        if (rawPos.Length == 0) rawPos = timelineLane;
                    }
                    string pos = FormatUtils.NormalizePosition(rawPos);

                    rawParticipants.Add((pid, team, puuid, name, tag, isBot, champId, pos,
                        kills, deaths, assists, dmg, taken, heal, gold, cs, win,
                        items, spells, runes,
                        towerDmg, turretKills, wardsPlaced, wardsKilled, visionScore, visionBought, sightBought,
                        timelineLane));
                }
            }

            if (rawParticipants.Count == 0) return null;

            // Smite disambiguation when timeline.lane == "JUNGLE":
            // Only treat a participant as JUNGLE via timeline lane if they actually carry Smite (when anyone on team has Smite).
            var teamsWithSmite = rawParticipants
                .Where(p => JungleCampCatalog.HasSmite(p.Spells))
                .Select(p => p.Team)
                .ToHashSet();

            // Determine self seat for relative `side` ("ally" / "enemy")
            int selfIdx = !string.IsNullOrEmpty(subjectPuuid)
                ? rawParticipants.FindIndex(p => string.Equals(p.Puuid, subjectPuuid, StringComparison.OrdinalIgnoreCase))
                : 0;
            if (selfIdx < 0) selfIdx = 0;
            int selfTeam = rawParticipants[selfIdx].Team;

            bool hasTeamData = rawParticipants.Count > 1;
            var teamKillsMap = new Dictionary<int, int>();
            var teamDmgMap = new Dictionary<int, int>();
            var teamTakenMap = new Dictionary<int, int>();
            var teamTowerMax = new Dictionary<int, int>();

            foreach (var rp in rawParticipants)
            {
                teamKillsMap[rp.Team] = teamKillsMap.GetValueOrDefault(rp.Team) + rp.K;
                teamDmgMap[rp.Team] = teamDmgMap.GetValueOrDefault(rp.Team) + rp.Dmg;
                teamTakenMap[rp.Team] = teamTakenMap.GetValueOrDefault(rp.Team) + rp.Taken;
                teamTowerMax[rp.Team] = Math.Max(teamTowerMax.GetValueOrDefault(rp.Team), rp.TowerDmg);
            }

            var participants = new List<MatchParticipant>(rawParticipants.Count);
            foreach (var rp in rawParticipants)
            {
                string pos = rp.Pos;
                if (pos == "JUNGLE" &&
                    string.Equals(rp.TimelineLane, "JUNGLE", StringComparison.OrdinalIgnoreCase) &&
                    teamsWithSmite.Contains(rp.Team) &&
                    !JungleCampCatalog.HasSmite(rp.Spells))
                {
                    pos = "";
                }

                string side = rp.Team == selfTeam ? "ally" : "enemy";
                int teamParticipantsCount = rawParticipants.Count(x => x.Team == rp.Team);
                bool hasOwnTeam = hasTeamData && teamParticipantsCount > 1;
                int tKills = teamKillsMap.GetValueOrDefault(rp.Team);
                int tDmg = teamDmgMap.GetValueOrDefault(rp.Team);
                int tTaken = teamTakenMap.GetValueOrDefault(rp.Team);
                double dmgShare = hasOwnTeam && tDmg > 0 ? rp.Dmg / (double)tDmg : 0;
                double takenShare = hasOwnTeam && tTaken > 0 ? rp.Taken / (double)tTaken : 0;
                double? kp = hasOwnTeam && tKills > 0 ? (rp.K + rp.A) / (double)tKills : null;

                participants.Add(new MatchParticipant(
                    rp.Puuid,
                    rp.Name.Length > 0 ? rp.Name : "未知玩家",
                    NullIfEmpty(rp.Tag),
                    rp.IsBot,
                    rp.ChampId,
                    ResolveChampionName(rp.ChampId),
                    side,
                    rp.Team,
                    pos,
                    rp.K, rp.D, rp.A,
                    rp.Dmg, rp.Taken, rp.Gold, rp.Cs, rp.Win,
                    rp.Items, rp.Spells, rp.Runes,
                    rp.Heal,
                    dmgShare,
                    takenShare,
                    kp,
                    rp.TowerDmg,
                    rp.TurretKills,
                    rp.WardsPlaced,
                    rp.WardsKilled,
                    rp.VisionScore,
                    rp.VisionBought,
                    rp.SightBought));
            }

            MatchParticipant self = participants[selfIdx];
            int selfTeamParticipants = rawParticipants.Count(x => x.Team == selfTeam);
            bool selfHasTeam = hasTeamData && selfTeamParticipants > 1;
            int? selfTeamKills = selfHasTeam ? teamKillsMap.GetValueOrDefault(selfTeam) : null;
            bool towerLeader = self.TowerDamage > 0 && self.TowerDamage >= teamTowerMax.GetValueOrDefault(selfTeam);
            string result = durationMin <= 0 ? "未完成" : self.Win ? "胜利" : "失败";
            string kda = FormatUtils.KdaRatioText(self.Kills, self.Deaths, self.Assists);
            string gameType = GetString(game, "gameType");
            bool isUnfinished = IsMatchUnfinished(durationMin, queueId, gameMode, gameType, queueName);

            string? mvp = isUnfinished ? null : ComputeParticipantMvpBadge(participants, selfIdx);
            (string performance, string outcomeLabel) = ComputeOutcomeAndPerformance(
                self, selfHasTeam, isUnfinished, durationMin, mvp);

            var (bans, banDetails) = ParseBans(game, selfTeam);

            // #7 Extract surrender flags (checking self participant stats first, then game root).
            bool? gameEndedInSurrender = TryGetBool(game, "gameEndedInSurrender");
            bool? gameEndedInEarlySurrender = TryGetBool(game, "gameEndedInEarlySurrender");
            if (game.TryGetProperty("participants", out JsonElement pArrForSur) && pArrForSur.ValueKind == JsonValueKind.Array &&
                selfIdx < pArrForSur.GetArrayLength())
            {
                JsonElement spEl = pArrForSur[selfIdx];
                if (spEl.ValueKind == JsonValueKind.Object)
                {
                    JsonElement spStats = spEl.TryGetProperty("stats", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.Object ? stEl : spEl;
                    gameEndedInSurrender = TryGetBool(spStats, "gameEndedInSurrender") ?? gameEndedInSurrender;
                    gameEndedInEarlySurrender = TryGetBool(spStats, "gameEndedInEarlySurrender") ?? gameEndedInEarlySurrender;
                }
            }
            if (gameEndedInSurrender.HasValue || gameEndedInEarlySurrender.HasValue)
            {
                if (_surrenderByGameId.Count > SurrenderCacheLimit)
                    _surrenderByGameId.Clear();
                _surrenderByGameId[gameId] = (gameEndedInSurrender, gameEndedInEarlySurrender);
            }

            return new MatchSummary(
                gameId,
                self.ChampionId,
                self.ChampionName,
                self.Position,
                queueId,
                queueName,
                result,
                kda,
                self.Kills,
                self.Deaths,
                self.Assists,
                durationMin,
                self.Items ?? [],
                self.SummonerSpells ?? [],
                self.Runes ?? [],
                self.DamageDealt,
                self.DamageTaken,
                self.DamageTakenShare,
                self.Heal,
                self.GoldEarned,
                self.Cs,
                self.TowerDamage,
                self.TurretKills,
                towerLeader,
                self.DamageShare,
                self.KillParticipation,
                performance,
                mvp,
                selfTeamKills,
                participants,
                bans,
                banDetails,
                playedAt,
                new DataStatus(source, DateTimeOffset.UtcNow.ToString("O")),
                IsUnfinished: isUnfinished,
                OutcomeLabel: outcomeLabel);
        }
        catch (JsonException)
        {
            return null;
        }
        finally
        {
            ownedInner?.Dispose();
        }
    }

    /// <summary>Supports BOTH SGP <c>perks.styles[].selections[].perk</c> AND LCU <c>stats.perk0..5</c> rune shapes.</summary>
    private static List<RuneSummary> ParseRunes(JsonElement participant, JsonElement stats)
    {
        var runes = new List<RuneSummary>(6);

        // Shape 1: SGP / Riot v5 perks
        if (participant.TryGetProperty("perks", out JsonElement perks) && perks.ValueKind == JsonValueKind.Object &&
            perks.TryGetProperty("styles", out JsonElement styles) && styles.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement style in styles.EnumerateArray())
            {
                if (style.ValueKind != JsonValueKind.Object) continue;
                string styleId = GetInt64(style, "style").ToString(CultureInfo.InvariantCulture);
                if (!style.TryGetProperty("selections", out JsonElement sels) || sels.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (JsonElement sel in sels.EnumerateArray())
                {
                    int perkId = (int)GetInt64(sel, "perk");
                    if (perkId > 0)
                        runes.Add(new RuneSummary(perkId, Style: styleId));
                }
            }
            if (runes.Count > 0) return runes;
        }

        // Shape 2: LCU stats.perk0..5
        string primaryStyle = GetInt64(stats, "perkPrimaryStyle").ToString(CultureInfo.InvariantCulture);
        string subStyle = GetInt64(stats, "perkSubStyle").ToString(CultureInfo.InvariantCulture);
        for (int i = 0; i <= 5; i++)
        {
            int perkId = (int)GetInt64(stats, $"perk{i}");
            if (perkId > 0)
                runes.Add(new RuneSummary(perkId, Style: i < 4 ? primaryStyle : subStyle));
        }
        return runes;
    }

    private (List<string> Bans, List<BanSummary> Details) ParseBans(JsonElement game, int selfTeam)
    {
        var names = new List<string>();
        var details = new List<BanSummary>();
        if (!game.TryGetProperty("teams", out JsonElement teams) || teams.ValueKind != JsonValueKind.Array)
            return (names, details);

        foreach (JsonElement t in teams.EnumerateArray())
        {
            if (t.ValueKind != JsonValueKind.Object) continue;
            int teamId = (int)GetInt64(t, "teamId");
            string side = teamId == selfTeam ? "ally" : "enemy";
            if (!t.TryGetProperty("bans", out JsonElement bans) || bans.ValueKind != JsonValueKind.Array)
                continue;
            foreach (JsonElement b in bans.EnumerateArray())
            {
                int cid = (int)GetInt64(b, "championId");
                if (cid <= 0) continue;
                string name = ResolveChampionName(cid);
                names.Add(name);
                details.Add(new BanSummary(cid, name, AssetService.BuildCommunityDragonUrl("champion", cid), side, (int)GetInt64(b, "pickTurn")));
            }
        }
        return (names, details);
    }

    private static (RankQueueSummary? Solo, RankQueueSummary? Flex) ParseRankedStats(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (null, null);
        RankQueueSummary? solo = null;
        RankQueueSummary? flex = null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("queues", out JsonElement queues) || queues.ValueKind != JsonValueKind.Array)
                return (null, null);

            foreach (JsonElement q in queues.EnumerateArray())
            {
                if (q.ValueKind != JsonValueKind.Object) continue;
                string qType = GetString(q, "queueType");
                string tier = GetString(q, "tier");
                if (tier.Length == 0 || string.Equals(tier, "NA", StringComparison.OrdinalIgnoreCase)) continue;
                var summary = new RankQueueSummary(
                    qType,
                    tier,
                    GetString(q, "division"),
                    (int)GetInt64(q, "leaguePoints"),
                    (int)GetInt64(q, "wins"),
                    (int)GetInt64(q, "losses"));
                if (string.Equals(qType, "RANKED_SOLO_5x5", StringComparison.OrdinalIgnoreCase))
                    solo = summary;
                else if (string.Equals(qType, "RANKED_FLEX_SR", StringComparison.OrdinalIgnoreCase))
                    flex = summary;
            }
        }
        catch (JsonException) { }

        return (solo, flex);
    }

    private static Dictionary<int, OpggChampStat> ParseOpggChampionStats(string json)
    {
        var map = new Dictionary<int, OpggChampStat>();
        if (string.IsNullOrWhiteSpace(json)) return map;
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            JsonElement data = root.ValueKind == JsonValueKind.Array
                ? root
                : (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out JsonElement d) ? d : root);

            if (data.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement entry in data.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object) continue;
                    int id = (int)GetInt64(entry, "id");
                    if (id <= 0) id = (int)GetInt64(entry, "champion_id");
                    if (id <= 0) continue;

                    OpggChampStat? stat = ExtractOpggEntryStat(entry);
                    if (stat is not null) map[id] = stat;
                }
            }
            else if (data.ValueKind == JsonValueKind.Object &&
                     data.TryGetProperty("champions", out JsonElement champsObj) &&
                     champsObj.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty prop in champsObj.EnumerateObject())
                {
                    if (!int.TryParse(prop.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) || id <= 0)
                        continue;
                    OpggChampStat? stat = ExtractOpggEntryStat(prop.Value);
                    if (stat is not null) map[id] = stat;
                }
            }
        }
        catch (JsonException) { }
        return map;
    }

    private static OpggChampStat? ExtractOpggEntryStat(JsonElement champion)
    {
        JsonElement? mainStats = null;
        var roles = new List<string>();

        if (champion.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement pos in champion.EnumerateArray())
            {
                if (pos.ValueKind != JsonValueKind.Object) continue;
                string rawPos = GetString(pos, "position");
                if (rawPos.Length > 0) roles.Add(CanonicalOpggPosition(rawPos));
                if (GetBoolEither(pos, "is_main_position", "isMainPosition"))
                    mainStats = pos;
            }
            if (mainStats is null && champion.GetArrayLength() > 0 && champion[0].ValueKind == JsonValueKind.Object)
                mainStats = champion[0];
        }
        else if (champion.ValueKind == JsonValueKind.Object)
        {
            if (champion.TryGetProperty("positions", out JsonElement positions) && positions.ValueKind == JsonValueKind.Array)
            {
                double bestRoleRate = -1;
                foreach (JsonElement pos in positions.EnumerateArray())
                {
                    if (pos.ValueKind != JsonValueKind.Object) continue;
                    string rawPos = GetString(pos, "name");
                    if (rawPos.Length == 0) rawPos = GetString(pos, "position");
                    if (rawPos.Length > 0) roles.Add(CanonicalOpggPosition(rawPos));

                    JsonElement statsObj = pos.TryGetProperty("stats", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.Object
                        ? sEl
                        : pos;
                    double roleRate = GetDoubleEither(statsObj, "role_rate", "roleRate");
                    if (roleRate == 0) roleRate = GetDoubleEither(pos, "role_rate", "roleRate");
                    if (mainStats is null || roleRate > bestRoleRate)
                    {
                        mainStats = statsObj;
                        bestRoleRate = roleRate;
                    }
                }
            }

            if (mainStats is null &&
                champion.TryGetProperty("average_stats", out JsonElement avg) &&
                avg.ValueKind == JsonValueKind.Object)
            {
                mainStats = avg;
            }

            if (mainStats is null &&
                (champion.TryGetProperty("winRate", out _) || champion.TryGetProperty("win_rate", out _)))
            {
                mainStats = champion;
            }
        }

        if (mainStats is not { } ms) return null;

        int tierNum = (int)GetInt64(ms, "tier");
        if (tierNum <= 0 && ms.TryGetProperty("tier_data", out JsonElement td) && td.ValueKind == JsonValueKind.Object)
            tierNum = (int)GetInt64(td, "tier");
        string tier = tierNum > 0 ? $"T{tierNum}" : "—";

        double wr = NormalizeRatio(GetDoubleEither(ms, "win_rate", "winRate"));
        double pr = NormalizeRatio(GetDoubleEither(ms, "pick_rate", "pickRate"));
        double br = NormalizeRatio(GetDoubleEither(ms, "ban_rate", "banRate"));
        double kda = GetDouble(ms, "kda");

        return new OpggChampStat(tier, wr, pr, br, kda, roles.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    private static string CanonicalOpggPosition(string raw) => raw.Trim().ToUpperInvariant() switch
    {
        "MID" or "MIDDLE" => "MIDDLE",
        "ADC" or "BOT" or "BOTTOM" => "BOTTOM",
        "SUPPORT" or "SUP" or "UTILITY" => "UTILITY",
        "JUNGLE" or "JG" => "JUNGLE",
        "TOP" => "TOP",
        _ => raw.Trim()
    };

    private static string MapLcuRoleLabel(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "fighter" => "战士",
        "assassin" => "刺客",
        "mage" => "法师",
        "marksman" => "射手",
        "support" => "辅助",
        "tank" => "坦克",
        _ => raw.Trim()
    };

    private static double NormalizeRatio(double raw) =>
        raw > 1.0 && raw <= 100.0 ? raw / 100.0 : raw;

    private async Task SyncHeroListKeywordsOnceAsync()
    {
        if (Interlocked.CompareExchange(ref _heroListSynced, 1, 0) != 0)
            return;

        try
        {
            var entries = await _heroList.GetHeroListAsync().ConfigureAwait(false);
            if (entries.Count > 0)
                ChampionNicknames.MergeDynamicKeywords(entries);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private HiddenMmrEstimate? RecordAndEstimateHiddenMmr(ConnectionState conn)
    {
        if (string.IsNullOrWhiteSpace(conn.Puuid) || conn.SoloRank is not { } solo)
            return null;

        int? rankScore = HiddenMmrEstimator.RankScore(solo);
        if (rankScore is null)
            return null;

        string key = $"{conn.Puuid.Trim().ToLowerInvariant()}:RANKED_SOLO_5x5";
        int totalGames = Math.Max(0, solo.Wins + solo.Losses);
        long nowSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        List<LpSnapshotEntry> history = [];
        string? raw = _db.Get("lpSnapshot", key);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                history = JsonSerializer.Deserialize(raw, LolJsonContext.Default.ListLpSnapshotEntry) ?? [];
            }
            catch (JsonException)
            {
                history = [];
            }
        }

        bool shouldAppend = history.Count == 0 ||
                            history[^1].RankScore != rankScore.Value ||
                            history[^1].TotalGames != totalGames;
        if (shouldAppend)
        {
            history.Add(new LpSnapshotEntry(rankScore.Value, totalGames, nowSeconds));
            if (history.Count > LpSnapshotHistoryLimit)
                history.RemoveRange(0, history.Count - LpSnapshotHistoryLimit);
            _db.Put("lpSnapshot", key, JsonSerializer.Serialize(history, LolJsonContext.Default.ListLpSnapshotEntry), nowSeconds);
        }

        var deltas = new List<int>(Math.Max(0, history.Count - 1));
        for (int i = 1; i < history.Count; i++)
        {
            LpSnapshotEntry prev = history[i - 1];
            LpSnapshotEntry curr = history[i];
            int gameDiff = curr.TotalGames - prev.TotalGames;
            int lpDiff = curr.RankScore - prev.RankScore;
            if (gameDiff == 1 && lpDiff != 0)
                deltas.Add(lpDiff);
        }

        return HiddenMmrEstimator.Estimate(deltas, rankScore.Value, provisional: false);
    }

    private async Task<MatchSummary?> TryLoadLatestRecentMatchAsync(ConnectionState conn, CancellationToken ct)
    {
        try
        {
            string cacheKind = LolDatabase.ResolveKind("matchCache", conn.PlatformId, conn.Puuid);
            var cachedRows = _db.ListByKind(cacheKind, 10);
            MatchSummary? best = null;
            DateTimeOffset bestTime = DateTimeOffset.MinValue;

            foreach (var (_, value, _) in cachedRows)
            {
                try
                {
                    MatchSummary? m = JsonSerializer.Deserialize(value, LolJsonContext.Default.MatchSummary);
                    if (m is null || m.GameId <= 0) continue;
                    DateTimeOffset ts = FormatUtils.ParseTimestamp(m.PlayedAt) ?? DateTimeOffset.MinValue;
                    if (best is null || ts > bestTime || (ts == bestTime && m.GameId > best.GameId))
                    {
                        best = m;
                        bestTime = ts;
                    }
                }
                catch (JsonException) { }
            }

            if (best is not null)
                return ProjectMatchSummaryForSubject(best, conn.Puuid ?? "");

            if (conn.Status == ConnectionStatus.Connected && _http.HasCredentials && !string.IsNullOrWhiteSpace(conn.Puuid))
            {
                var (batch, _) = await FetchMatchHistoryBatchAsync(conn.Puuid, conn.PlatformId, 0, 0, ct).ConfigureAwait(false);
                if (batch.Count > 0)
                {
                    PersistMatchesToCache(batch, conn.PlatformId, conn.Puuid);
                    return batch[0];
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
        }
        return null;
    }

    private static bool IsArenaMode(string? rawGameMode, int queueId) =>
        string.Equals(rawGameMode?.Trim(), "CHERRY", StringComparison.OrdinalIgnoreCase) ||
        queueId is 1700 or 1710;

    private static int ReadSubTeamGroupKey(JsonElement p)
    {
        int key = (int)GetInt64(p, "teamParticipantId");
        if (key > 0) return key;
        key = (int)GetInt64(p, "playerSubteamId");
        if (key > 0) return key;
        key = (int)GetInt64(p, "subteamId");
        return key > 0 ? key : 0;
    }

    private static IReadOnlyList<LiveTeam> BuildArenaTeams(
        IReadOnlyList<(PlayerProfile Player, int GroupKey)> players,
        string? selfPuuid,
        string? forcedSide = null,
        int startIndex = 0)
    {
        if (players.Count == 0) return [];

        bool hasExplicitKeys = players.Any(p => p.GroupKey > 0);
        var buckets = new List<(int Key, List<PlayerProfile> Members)>();
        var indexByKey = new Dictionary<int, int>();

        for (int i = 0; i < players.Count; i++)
        {
            int key = hasExplicitKeys && players[i].GroupKey > 0
                ? players[i].GroupKey
                : -(i / 2 + 1);
            if (!indexByKey.TryGetValue(key, out int idx))
            {
                idx = buckets.Count;
                indexByKey[key] = idx;
                buckets.Add((key, []));
            }
            buckets[idx].Members.Add(players[i].Player);
        }

        int allyBucketIdx = -1;
        if (forcedSide is null && !string.IsNullOrWhiteSpace(selfPuuid))
        {
            for (int i = 0; i < buckets.Count; i++)
            {
                if (buckets[i].Members.Any(m => string.Equals(m.Puuid, selfPuuid, StringComparison.OrdinalIgnoreCase)))
                {
                    allyBucketIdx = i;
                    break;
                }
            }
        }
        if (forcedSide is null && allyBucketIdx < 0)
            allyBucketIdx = 0;

        var teams = new List<LiveTeam>(buckets.Count);
        for (int i = 0; i < buckets.Count; i++)
        {
            string side = forcedSide ?? (i == allyBucketIdx ? "ally" : "enemy");
            int displayNum = startIndex + i + 1;
            var members = buckets[i].Members;
            teams.Add(new LiveTeam(
                $"arena-team-{displayNum}",
                $"小队 {displayNum}",
                side,
                members,
                BuildTeamSummary(side, members)));
        }
        return teams;
    }

    private static LiveLobby RefreshLobbyTeams(LiveLobby lobby)
    {
        if (lobby.Teams is not { Count: > 0 } teams)
            return lobby;

        var byKey = new Dictionary<string, PlayerProfile>(StringComparer.OrdinalIgnoreCase);
        foreach (PlayerProfile p in lobby.Ally) byKey[p.EffectiveRosterKey] = p;
        foreach (PlayerProfile p in lobby.Enemy) byKey[p.EffectiveRosterKey] = p;

        var updated = new List<LiveTeam>(teams.Count);
        foreach (LiveTeam t in teams)
        {
            var members = t.Players
                .Select(p => byKey.TryGetValue(p.EffectiveRosterKey, out PlayerProfile? enriched) ? enriched : p)
                .ToList();
            updated.Add(t with { Players = members, Summary = BuildTeamSummary(t.Side, members) });
        }
        return lobby with { Teams = updated };
    }

    private async Task EnsureChampionCatalogAsync(CancellationToken ct)
    {
        _ = SyncHeroListKeywordsOnceAsync();
        string currentPatch = _cachedPatch;
        if (currentPatch.Length == 0 && _http.HasCredentials)
        {
            currentPatch = await TryFetchPatchAsync(ct).ConfigureAwait(false);
            if (currentPatch.Length > 0) _cachedPatch = currentPatch;
        }

        lock (_stateGate)
        {
            // Refresh catalog whenever patch changes (never short-circuit forever on Count > 50!).
            bool patchMatches = currentPatch.Length == 0 || string.Equals(_catalogPatch, currentPatch, StringComparison.OrdinalIgnoreCase);
            if (_championCatalog.Count > 50 && patchMatches) return;
        }
        if (!_http.HasCredentials) return;

        try
        {
            string json = await _http.GetJsonAsync("/lol-game-data/assets/v1/champion-summary.json", BudgetKind.Asset, cancellationToken: ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;

            var metaList = new List<ChampionMetaEntry>();
            var richList = new List<ChampionCatalogItem>();
            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                int id = (int)GetInt64(item, "id");
                if (id <= 0) continue;
                string name = GetString(item, "name");
                string alias = GetString(item, "alias");
                string title = GetString(item, "title");
                var roles = new List<string>();
                if (item.TryGetProperty("roles", out JsonElement rolesEl) && rolesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement r in rolesEl.EnumerateArray())
                    {
                        string rRaw = r.ValueKind == JsonValueKind.String ? r.GetString() ?? "" : "";
                        if (rRaw.Length > 0) roles.Add(MapLcuRoleLabel(rRaw));
                    }
                }
                metaList.Add(new ChampionMetaEntry(id, name, alias, title));
                richList.Add(new ChampionCatalogItem(id, name, alias, title, roles));
            }
            if (richList.Count == 0) return;

            ApplyChampionCatalog(richList, currentPatch);
            _db.Put("cache", "champion-summary:v1", JsonSerializer.Serialize(metaList, LolJsonContext.Default.ListChampionMetaEntry));
            if (currentPatch.Length > 0) _db.Put("cache", "champion-summary:patch", currentPatch);
        }
        catch (OperationCanceledException) { throw; }
        catch { }
    }

    private void LoadCachedChampionCatalog()
    {
        string? raw = _db.Get("cache", "champion-summary:v1");
        if (string.IsNullOrWhiteSpace(raw)) return;
        string savedPatch = _db.Get("cache", "champion-summary:patch") ?? "";
        try
        {
            var list = JsonSerializer.Deserialize(raw, LolJsonContext.Default.ListChampionMetaEntry);
            if (list is { Count: > 0 })
            {
                var rich = list.Select(e => new ChampionCatalogItem(e.Id, e.Name, e.Alias, e.Title, [])).ToList();
                ApplyChampionCatalog(rich, savedPatch);
            }
        }
        catch (JsonException) { }
    }

    private void ApplyChampionCatalog(List<ChampionCatalogItem> list, string patch)
    {
        var byId = new Dictionary<int, ChampionCatalogItem>(list.Count);
        var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (ChampionCatalogItem entry in list)
        {
            byId[entry.Id] = entry;
            if (!string.IsNullOrWhiteSpace(entry.Name)) byName[entry.Name] = entry.Id;
            if (!string.IsNullOrWhiteSpace(entry.Alias)) byName[entry.Alias] = entry.Id;
        }
        lock (_stateGate)
        {
            _championCatalog = byId;
            _championIdByName = byName;
            if (patch.Length > 0) _catalogPatch = patch;
        }
    }

    private async Task EnsureChampionDamageTypesAsync(IReadOnlyList<int> championIds, CancellationToken ct)
    {
        var missing = new List<int>();
        foreach (int cid in championIds)
        {
            if (cid <= 0) continue;
            if (_physicalShareByChampion.ContainsKey(cid)) continue;

            string? cached = _db.Get("cache", $"champion-damage:v1:{cid}", 60 * 60 * 24 * 14);
            double? cachedShare = TeamDamageBalance.PhysicalShareOf(cached);
            if (cachedShare.HasValue)
            {
                _physicalShareByChampion[cid] = cachedShare.Value;
                continue;
            }
            missing.Add(cid);
        }

        if (missing.Count == 0 || !_http.HasCredentials) return;

        using var gate = new SemaphoreSlim(4, 4);
        var tasks = missing.Select(async cid =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                string json = await _http.GetJsonAsync($"/lol-game-data/assets/v1/champions/{cid}.json", BudgetKind.Asset, cancellationToken: ct)
                    .ConfigureAwait(false);
                ChampionAbilities? parsed = ChampionAbilityServices.ParseLcuAbilities(cid, json);
                if (parsed is not null)
                {
                    CacheChampionDamageTypeFromJson(cid, json);
                    _db.Put("cache", $"{DomainConstants.ChampionAbilitiesCachePrefix}{cid}", JsonSerializer.Serialize(parsed, LolJsonContext.Default.ChampionAbilities));
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
            finally { gate.Release(); }
        });
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private void CacheChampionDamageTypeFromJson(int championId, string json)
    {
        string? dt = TryExtractChampionDamageType(json);
        double? share = TeamDamageBalance.PhysicalShareOf(dt);
        if (share.HasValue && dt is not null)
        {
            _physicalShareByChampion[championId] = share.Value;
            _db.Put("cache", $"champion-damage:v1:{championId}", dt);
        }
    }

    private static string? TryExtractChampionDamageType(ReadOnlySpan<char> json)
    {
        int i = SkipJsonWhitespace(json, 0);
        if (i >= json.Length || json[i] != '{')
            return null;

        int depth = 1;
        i++;
        while (i < json.Length && depth > 0)
        {
            i = SkipJsonWhitespace(json, i);
            if (i >= json.Length) break;

            char ch = json[i];
            if (ch == '"')
            {
                if (depth == 1)
                {
                    if (TryMatchJsonStringLiteral(json, i, "tacticalInfo", out int afterKey))
                    {
                        int colon = SkipJsonWhitespace(json, afterKey);
                        if (colon < json.Length && json[colon] == ':')
                        {
                            int valStart = SkipJsonWhitespace(json, colon + 1);
                            if (valStart < json.Length && json[valStart] == '{')
                                return TryExtractDamageTypeFromObject(json, valStart);
                            i = valStart;
                            continue;
                        }
                        i = colon;
                        continue;
                    }
                    i = afterKey;
                    continue;
                }
                i = SkipJsonString(json, i);
                continue;
            }

            if (ch == '{') depth++;
            else if (ch == '}') depth--;
            i++;
        }

        return null;
    }

    private static string? TryExtractDamageTypeFromObject(ReadOnlySpan<char> json, int openBraceIndex)
    {
        int depth = 1;
        int i = openBraceIndex + 1;
        while (i < json.Length && depth > 0)
        {
            i = SkipJsonWhitespace(json, i);
            if (i >= json.Length) break;

            char ch = json[i];
            if (ch == '"')
            {
                if (depth == 1)
                {
                    if (TryMatchJsonStringLiteral(json, i, "damageType", out int afterKey))
                    {
                        int colon = SkipJsonWhitespace(json, afterKey);
                        if (colon < json.Length && json[colon] == ':')
                        {
                            int valStart = SkipJsonWhitespace(json, colon + 1);
                            if (valStart < json.Length && json[valStart] == '"')
                            {
                                if (TryMatchJsonStringLiteral(json, valStart, "kPhysical", out _)) return "kPhysical";
                                if (TryMatchJsonStringLiteral(json, valStart, "kMagic", out _)) return "kMagic";
                                if (TryMatchJsonStringLiteral(json, valStart, "kMixed", out _)) return "kMixed";
                            }
                            return null;
                        }
                        i = colon;
                        continue;
                    }
                    i = afterKey;
                    continue;
                }
                i = SkipJsonString(json, i);
                continue;
            }

            if (ch == '{') depth++;
            else if (ch == '}') depth--;
            i++;
        }

        return null;
    }

    private static int SkipJsonWhitespace(ReadOnlySpan<char> json, int index)
    {
        while (index < json.Length && json[index] is ' ' or '\t' or '\r' or '\n')
            index++;
        return index;
    }

    private static int SkipJsonString(ReadOnlySpan<char> json, int quoteIndex)
    {
        int i = quoteIndex + 1;
        while (i < json.Length)
        {
            char ch = json[i++];
            if (ch == '\\')
            {
                if (i < json.Length) i++;
                continue;
            }
            if (ch == '"')
                return i;
        }
        return json.Length;
    }

    private static bool TryMatchJsonStringLiteral(ReadOnlySpan<char> json, int quoteIndex, ReadOnlySpan<char> expected, out int afterQuote)
    {
        int end = quoteIndex + 1 + expected.Length;
        if (end < json.Length &&
            json[end] == '"' &&
            json.Slice(quoteIndex + 1, expected.Length).SequenceEqual(expected))
        {
            afterQuote = end + 1;
            return true;
        }

        afterQuote = SkipJsonString(json, quoteIndex);
        return false;
    }

    private string ResolveChampionName(int championId)
    {
        if (championId <= 0) return "等待选择";
        lock (_stateGate)
        {
            if (_championCatalog.TryGetValue(championId, out var meta) && !string.IsNullOrWhiteSpace(meta.Name))
                return meta.Name;
        }
        return $"英雄 #{championId}";
    }

    private string? ResolveChampionNameOrNull(int championId)
    {
        if (championId <= 0) return null;
        lock (_stateGate)
        {
            if (_championCatalog.TryGetValue(championId, out var meta) && !string.IsNullOrWhiteSpace(meta.Name))
                return meta.Name;
        }
        return null;
    }

    private Dictionary<int, string> GetChampionNameMap()
    {
        lock (_stateGate)
        {
            var map = new Dictionary<int, string>(_championCatalog.Count);
            foreach (var (id, meta) in _championCatalog)
            {
                if (id > 0 && !string.IsNullOrWhiteSpace(meta.Name))
                    map[id] = meta.Name;
            }
            return map;
        }
    }

    private IReadOnlyDictionary<int, AramBalanceEntry> PeekAramBalanceAndRefreshIfStale()
    {
        IReadOnlyDictionary<int, AramBalanceEntry> current = Volatile.Read(ref _aramBalanceById);
        long last = Interlocked.Read(ref _aramBalanceLastFetchTicks);
        long ageTicks = Stopwatch.GetTimestamp() - last;
        bool stale = current.Count == 0 || last == 0 || ageTicks > (long)(AramBalanceMemTtl.TotalSeconds * Stopwatch.Frequency);
        if (stale && _http.HasCredentials && Interlocked.CompareExchange(ref _aramBalanceRefreshing, 1, 0) == 0)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await GetAramBalanceAsync(ct: CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
                finally
                {
                    Volatile.Write(ref _aramBalanceRefreshing, 0);
                }
            }, CancellationToken.None);
        }
        return current;
    }

    private async Task<IReadOnlyDictionary<int, string>?> TryGetItemNameMapAsync(CancellationToken ct)
    {
        lock (_itemNameGate)
        {
            if (_itemNameMap is not null || _itemNameLoadAttempted)
                return _itemNameMap;
            _itemNameLoadAttempted = true;
        }

        if (!_http.HasCredentials) return null;

        try
        {
            string json = await _http.GetJsonAsync("/lol-game-data/assets/v1/items.json", BudgetKind.Asset, cancellationToken: ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

            var map = new Dictionary<int, string>();
            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                int id = (int)GetInt64(item, "id");
                string name = GetString(item, "name");
                if (id > 0 && name.Length > 0)
                    map[id] = name;
            }
            lock (_itemNameGate) _itemNameMap = map;
            return map;
        }
        catch (OperationCanceledException)
        {
            lock (_itemNameGate) _itemNameLoadAttempted = false;
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task<GsmMatchSnapshot?> TryGetGsmSnapshotAsync(long gameId, ConnectionState conn, CancellationToken ct)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (gameId > 0 && _gsmCache.TryGetValue(gameId, out var cached))
        {
            TimeSpan ttl = cached.Snapshot is not null ? GsmCacheTtl : GsmMissCooldown;
            if (now - cached.FetchedAt < ttl)
                return cached.Snapshot;
        }

        string sub = SgpCatalog.StripTencentPrefix(conn.PlatformId);
        if (sub.Length == 0 || !_http.HasCredentials)
            return null;

        GsmMatchSnapshot? snap = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(conn.Puuid))
                snap = await _sgpGsm.GetGsmMatchByPuuidAsync(_http, sub, conn.Puuid, ct).ConfigureAwait(false);
            if (snap is null && gameId > 0)
                snap = await _sgpGsm.GetGsmMatchByGameIdAsync(_http, sub, gameId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch { snap = null; }

        long cacheId = gameId > 0 ? gameId : (snap?.GameId ?? 0);
        if (cacheId > 0)
        {
            if (_gsmCache.Count > 32) _gsmCache.Clear();
            _gsmCache[cacheId] = (now, snap);
        }
        return snap;
    }

    private static IReadOnlyList<PlayerProfile> ApplyGsmToTeam(
        IReadOnlyList<PlayerProfile> team,
        IReadOnlyList<GsmParticipantInfo> gsmParticipants,
        int absTeamId)
    {
        var updated = new List<PlayerProfile>(team.Count);
        foreach (PlayerProfile p in team)
        {
            GsmParticipantInfo? match = gsmParticipants.FirstOrDefault(g =>
                !string.IsNullOrWhiteSpace(p.Puuid) &&
                string.Equals(g.Puuid, p.Puuid, StringComparison.OrdinalIgnoreCase));
            match ??= p.ChampionId > 0
                ? gsmParticipants.FirstOrDefault(g => g.ChampionId == p.ChampionId && g.TeamId == absTeamId)
                : null;

            if (match is null)
            {
                updated.Add(p);
                continue;
            }

            string pos = string.IsNullOrWhiteSpace(p.AssignedPosition) || p.AssignedPosition == "UNKNOWN"
                ? FormatUtils.NormalizePosition(match.AssignedPosition)
                : p.AssignedPosition;
            IReadOnlyList<SpellSummary> spells = p.SummonerSpells;
            if (spells.Count == 0 && (match.Spell1Id > 0 || match.Spell2Id > 0))
            {
                var list = new List<SpellSummary>(2);
                if (match.Spell1Id > 0) list.Add(new SpellSummary(match.Spell1Id));
                if (match.Spell2Id > 0) list.Add(new SpellSummary(match.Spell2Id));
                spells = list;
            }

            updated.Add(p with
            {
                AssignedPosition = pos,
                SummonerSpells = spells,
                IsAutofill = p.IsAutofill || match.IsAutofill,
                OfficialTeamParticipantId = match.TeamParticipantId ?? p.OfficialTeamParticipantId
            });
        }
        return updated;
    }

    private static IReadOnlyList<PlayerProfile> ApplyHandoffToTeam(
        IReadOnlyList<PlayerProfile> team,
        IReadOnlyList<ChampSelectHandoffSlot> slots,
        int absTeamId)
    {
        var updated = new List<PlayerProfile>(team.Count);
        foreach (PlayerProfile p in team)
        {
            ChampSelectHandoffSlot? match = slots.FirstOrDefault(s =>
                !string.IsNullOrWhiteSpace(p.Puuid) &&
                string.Equals(s.Puuid, p.Puuid, StringComparison.OrdinalIgnoreCase));
            match ??= p.ChampionId > 0
                ? slots.FirstOrDefault(s => s.ChampionId == p.ChampionId && s.TeamId == absTeamId)
                : null;

            if (match is null)
            {
                updated.Add(p);
                continue;
            }

            string pos = string.IsNullOrWhiteSpace(p.AssignedPosition) || p.AssignedPosition == "UNKNOWN"
                ? FormatUtils.NormalizePosition(match.AssignedPosition)
                : p.AssignedPosition;
            IReadOnlyList<SpellSummary> spells = p.SummonerSpells;
            if (spells.Count == 0 && (match.Spell1Id > 0 || match.Spell2Id > 0))
            {
                var list = new List<SpellSummary>(2);
                if (match.Spell1Id > 0) list.Add(new SpellSummary(match.Spell1Id));
                if (match.Spell2Id > 0) list.Add(new SpellSummary(match.Spell2Id));
                spells = list;
            }

            updated.Add(p with
            {
                AssignedPosition = pos,
                SummonerSpells = spells,
                OfficialTeamParticipantId = p.OfficialTeamParticipantId ?? match.TeamParticipantId
            });
        }
        return updated;
    }

    private static IReadOnlyList<PlayerProfile> MarkOfficialPremades(IReadOnlyList<PlayerProfile> team)
    {
        if (team.Count < 2) return team;
        var counts = new Dictionary<int, int>();
        foreach (PlayerProfile p in team)
        {
            if (p.OfficialTeamParticipantId is > 0 and var tpid)
                counts[tpid] = counts.GetValueOrDefault(tpid) + 1;
        }

        bool anyShared = false;
        foreach (int c in counts.Values)
        {
            if (c >= 2) { anyShared = true; break; }
        }
        if (!anyShared) return team;

        var result = new List<PlayerProfile>(team.Count);
        foreach (PlayerProfile p in team)
        {
            if (p.OfficialTeamParticipantId is > 0 and var tpid && counts.GetValueOrDefault(tpid) >= 2)
            {
                result.Add(p with
                {
                    IsPremade = true,
                    PremadeGroup = string.IsNullOrWhiteSpace(p.PremadeGroup) ? $"gsm-{tpid}" : p.PremadeGroup
                });
            }
            else
            {
                result.Add(p);
            }
        }
        return result;
    }

    private static IReadOnlyList<PlayerProfile> PreserveExtendedProfileFields(
        IReadOnlyList<PlayerProfile> merged,
        IReadOnlyList<PlayerProfile> previous,
        IReadOnlyList<PlayerProfile> incoming)
    {
        var result = new List<PlayerProfile>(merged.Count);
        foreach (PlayerProfile p in merged)
        {
            PlayerProfile? prevMatch = FindByRosterOrPuuid(previous, p);
            PlayerProfile? incMatch = FindByRosterOrPuuid(incoming, p);

            IReadOnlyList<ChampionMasteryEntry>? masteries =
                p.TopMasteries is { Count: > 0 } ? p.TopMasteries
                : incMatch?.TopMasteries is { Count: > 0 } ? incMatch.TopMasteries
                : prevMatch?.TopMasteries;

            bool isAutofill = p.IsAutofill || (incMatch?.IsAutofill ?? false) || (prevMatch?.IsAutofill ?? false);
            int? tpid = incMatch?.OfficialTeamParticipantId ?? p.OfficialTeamParticipantId ?? prevMatch?.OfficialTeamParticipantId;
            double? surRate = p.SurrenderRate ?? incMatch?.SurrenderRate ?? prevMatch?.SurrenderRate;
            int surSample = Math.Max(p.SurrenderSample, Math.Max(incMatch?.SurrenderSample ?? 0, prevMatch?.SurrenderSample ?? 0));

            result.Add(p with
            {
                TopMasteries = masteries,
                IsAutofill = isAutofill,
                OfficialTeamParticipantId = tpid,
                SurrenderRate = surRate,
                SurrenderSample = surSample
            });
        }
        return result;
    }

    private static PlayerProfile? FindByRosterOrPuuid(IReadOnlyList<PlayerProfile> list, PlayerProfile target)
    {
        foreach (PlayerProfile item in list)
        {
            if (RosterMerge.IdentityQuality(target.Puuid) >= 2 &&
                string.Equals(item.Puuid, target.Puuid, StringComparison.OrdinalIgnoreCase))
                return item;
        }
        foreach (PlayerProfile item in list)
        {
            if (string.Equals(item.EffectiveRosterKey, target.EffectiveRosterKey, StringComparison.OrdinalIgnoreCase))
                return item;
        }
        return null;
    }

    private IReadOnlyDictionary<string, int> GetChampionIdByNameSnapshot()
    {
        lock (_stateGate) return _championIdByName;
    }

    private void PersistMatchesToCache(IReadOnlyList<MatchSummary> matches, string? platformId, string? ownerPuuid)
    {
        string kind = LolDatabase.ResolveKind("matchCache", platformId, ownerPuuid);
        foreach (MatchSummary m in matches)
        {
            if (m.GameId <= 0) continue;
            // Safe write: NEVER let a 1-participant history row overwrite a full 10-player detail entry!
            _db.SaveMatchSummarySafe(m, platformId, ownerPuuid);
        }
        _db.PruneOldestRows(kind, MatchCacheLimit);
    }

    private PlayerProfile CreateSkeletonPlayer(
        string puuid,
        string gameName,
        string tagLine,
        bool isBot,
        int championId,
        int profileIconId,
        int? summonerLevel,
        string position,
        IReadOnlyList<SpellSummary> spells,
        string? rosterKey = null,
        bool? isPremade = null)
    {
        return new PlayerProfile(
            rosterKey ?? puuid,
            puuid,
            string.IsNullOrWhiteSpace(gameName) ? "未知玩家" : gameName,
            tagLine,
            isBot,
            championId,
            ResolveChampionName(championId),
            profileIconId,
            summonerLevel,
            position,
            spells,
            "UNRANKED",
            "",
            0, 0, 0,
            null, null,
            [], [],
            new ScoreBreakdown(0, 0, []),
            null,
            0, null,
            isPremade,
            null,
            [], [],
            0, 0,
            0, 0,
            0,
            null,
            false,
            [],
            DataStatus.Empty("lcu"));
    }

    private RecentMatch ToRecentMatch(MatchSummary m, string puuid)
    {
        MatchParticipant? p = m.Participants.FirstOrDefault(x => string.Equals(x.Puuid, puuid, StringComparison.OrdinalIgnoreCase));
        bool win = p?.Win ?? (m.Result == "胜利");
        int team = p?.Team ?? DomainConstants.TeamBlue;
        var teamMembers = m.Participants.Where(x => (x.Team ?? DomainConstants.TeamBlue) == team).ToList();
        int teamSize = teamMembers.Count;
        bool hasTeam = teamSize > 1;

        int goldEarned = p?.GoldEarned ?? m.GoldEarned;
        int cs = p?.Cs ?? m.Cs;
        int vision = p?.VisionScore ?? 0;

        int teamGold = hasTeam ? teamMembers.Sum(x => x.GoldEarned) : 0;
        int teamCs = hasTeam ? teamMembers.Sum(x => x.Cs) : 0;
        int teamVision = hasTeam ? teamMembers.Sum(x => x.VisionScore) : 0;
        int teamTaken = hasTeam ? teamMembers.Sum(x => x.DamageTaken) : 0;
        int teamKills = hasTeam ? teamMembers.Sum(x => x.Kills) : 0;

        double? goldShare = hasTeam && teamGold > 0 ? goldEarned / (double)teamGold : null;
        double? csShare = hasTeam && teamCs > 0 ? cs / (double)teamCs : null;
        double? visionShare = hasTeam && teamVision > 0 ? vision / (double)teamVision : null;
        int? teamDamageTaken = hasTeam && teamTaken > 0 ? teamTaken : null;
        int? resolvedTeamKills = hasTeam && teamKills > 0 ? teamKills : m.TeamKills;

        _surrenderByGameId.TryGetValue(m.GameId, out var surrender);
        return new RecentMatch(
            m.GameId,
            m.QueueId,
            p?.ChampionId ?? m.ChampionId,
            p?.ChampionName ?? m.ChampionName,
            m.QueueName,
            p?.Position ?? m.Position,
            p?.Kills ?? m.Kills,
            p?.Deaths ?? m.Deaths,
            p?.Assists ?? m.Assists,
            m.DurationMinutes,
            p?.Items ?? m.Items,
            p?.SummonerSpells ?? m.SummonerSpells,
            p?.Runes ?? m.Runes,
            p?.DamageDealt ?? m.DamageDealt,
            p?.DamageTaken ?? m.DamageTaken,
            p?.Heal ?? m.Heal,
            goldEarned,
            cs,
            p?.DamageShare ?? m.DamageShare,
            p?.KillParticipation ?? m.KillParticipation,
            p?.DamageTakenShare ?? m.DamageTakenShare,
            GoldShare: goldShare,
            CsShare: csShare,
            VisionScoreShare: visionShare,
            TeamSize: hasTeam ? teamSize : null,
            TeamKills: resolvedTeamKills,
            TeamDamageTaken: teamDamageTaken,
            VisionScore: p?.VisionScore,
            Performance: m.Performance,
            Mvp: m.Mvp,
            Win: win,
            PlayedAt: m.PlayedAt,
            GameEndedInSurrender: surrender.Surrender,
            GameEndedInEarlySurrender: surrender.EarlySurrender);
    }

    private static List<ChampionUsage> BuildTopChampions(IReadOnlyList<RecentMatch> recent) =>
        recent.GroupBy(m => m.ChampionId)
            .Select(g =>
            {
                int w = g.Count(x => x.Win);
                int cnt = g.Count();
                return new ChampionUsage(g.Key, g.First().ChampionName, cnt, w, w / (double)cnt);
            })
            .OrderByDescending(u => u.Games)
            .ThenByDescending(u => u.WinRate)
            .Take(8)
            .ToList();

    private static ScoreBreakdown BuildSimpleScore(IReadOnlyList<RecentMatch> recent)
    {
        var finished = recent.Where(m => m.DurationMinutes > 0).ToList();
        if (finished.Count == 0) return new ScoreBreakdown(0, 0, []);
        var akari = PlayerTagEngine.ComputeAkari(finished);
        double total = Math.Clamp(akari.Total / PlayerTagEngine.AkariMaxScore * 100.0, 0, 100);
        double conf = Math.Clamp(finished.Count / 10.0, 0.1, 1.0);

        double avgDmgShare = finished.Average(m => m.DamageShare);
        double avgTakenShare = finished.Average(m => m.DamageTakenShare ?? 0);
        double avgGold = finished.Average(m => m.GoldEarned);
        double avgVision = finished.Average(m => m.VisionScore ?? 0);
        double avgKda = finished.Average(m => (m.Kills + m.Assists) / (double)Math.Max(1, m.Deaths));
        double avgCsm = finished.Average(m => m.DurationMinutes > 0 ? m.Cs / m.DurationMinutes : 0);
        var kpSamples = finished.Where(m => m.KillParticipation.HasValue).Select(m => m.KillParticipation!.Value).ToList();
        double? avgKp = kpSamples.Count > 0 ? kpSamples.Average() : null;

        double CompScore(string key) => akari.Components.FirstOrDefault(c => c.Key == key)?.Score ?? 0;
        double CompMax(string key) => akari.Components.FirstOrDefault(c => c.Key == key)?.MaxScore ?? 1;

        var components = new List<ScoreComponent>(7)
        {
            new("damage", "伤害占比", CompScore("damage"), CompMax("damage"), $"{avgDmgShare * 100:0.#}%"),
            new("taken", "承伤占比", CompScore("damage-taken"), CompMax("damage-taken"), $"{avgTakenShare * 100:0.#}%"),
            new("gold", "场均经济", CompScore("gold"), CompMax("gold"), $"{avgGold:0}"),
            new("vision", "场均视野", CompScore("vision"), CompMax("vision"), $"{avgVision:0.#}"),
            new("kda", "KDA", CompScore("kda"), CompMax("kda"), $"{avgKda:0.00}"),
            new("cs", "分均补刀", CompScore("cs"), CompMax("cs"), $"{avgCsm:0.0}/m"),
            new("kp", "参团率", CompScore("participation"), CompMax("participation"), FormatUtils.PercentOrDash(avgKp))
        };
        return new ScoreBreakdown(total, conf, components);
    }

    private async Task VerifyActionAccountAsync(CancellationToken ct)
    {
        ConnectionState expected;
        lock (_stateGate) expected = _connection;
        if (expected.Status != ConnectionStatus.Connected || string.IsNullOrWhiteSpace(expected.Puuid))
            throw new InvalidOperationException("当前账号作用域不可用，已中止操作");

        string sumJson = await _http.GetJsonAsync("/lol-summoner/v1/current-summoner", BudgetKind.Action, cancellationToken: ct)
            .ConfigureAwait(false);
        using var doc = JsonDocument.Parse(sumJson);
        string livePuuid = GetString(doc.RootElement, "puuid");
        if (!string.Equals(livePuuid, expected.Puuid, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("账号已切换，已中止");

        if (!string.IsNullOrWhiteSpace(expected.PlatformId))
        {
            string livePlatform = await TryFetchPlatformIdAsync(ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(livePlatform) &&
                !string.Equals(SgpCatalog.StripTencentPrefix(livePlatform), SgpCatalog.StripTencentPrefix(expected.PlatformId), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("账号大区已切换，已中止");
            }
        }
    }

    private static long ComputeLobbyFingerprint(LiveLobby lobby)
    {
        HashCode h1 = default;
        HashCode h2 = default;
        h2.Add(0x517CC1B727220A95UL);

        AddFingerprintString(ref h1, ref h2, lobby.Phase);
        h1.Add(lobby.QueueId);
        h2.Add(lobby.QueueId);
        h1.Add(lobby.GameId);
        h2.Add(lobby.GameId);
        AddFingerprintString(ref h1, ref h2, lobby.LayoutKind);
        long recentGameId = lobby.RecentMatch?.GameId ?? 0;
        h1.Add(recentGameId);
        h2.Add(recentGameId);
        AddFingerprintString(ref h1, ref h2, lobby.BpPhase);
        bool hasBpRemaining = lobby.BpRemainingSeconds.HasValue;
        h1.Add(hasBpRemaining);
        h2.Add(hasBpRemaining);
        if (hasBpRemaining)
        {
            double floored = Math.Floor(lobby.BpRemainingSeconds!.Value);
            if (floored == 0) floored = 0;
            h1.Add(floored);
            h2.Add(floored);
        }
        h1.Add(lobby.IsGsmEnriched);
        h2.Add(lobby.IsGsmEnriched);
        int benchCount = lobby.BenchChampions?.Count ?? 0;
        h1.Add(benchCount);
        h2.Add(benchCount);
        bool hasRespawn = lobby.SelfRespawn is not null;
        h1.Add(hasRespawn);
        h2.Add(hasRespawn);
        if (lobby.SelfRespawn is { } resp)
        {
            h1.Add(resp.IsDead);
            h2.Add(resp.IsDead);
            double respFloor = Math.Floor(resp.RespawnRemainingSeconds);
            if (respFloor == 0) respFloor = 0;
            h1.Add(respFloor);
            h2.Add(respFloor);
        }

        AddTeamFingerprint(ref h1, ref h2, lobby.Ally);
        AddTeamFingerprint(ref h1, ref h2, lobby.Enemy);
        return ((long)(uint)h1.ToHashCode() << 32) | (uint)h2.ToHashCode();
    }

    private static void AddTeamFingerprint(ref HashCode h1, ref HashCode h2, IReadOnlyList<PlayerProfile> team)
    {
        h1.Add(team.Count);
        h2.Add(team.Count);
        for (int i = 0; i < team.Count; i++)
        {
            PlayerProfile p = team[i];
            AddFingerprintString(ref h1, ref h2, p.EffectiveRosterKey);
            AddFingerprintString(ref h1, ref h2, p.Puuid);
            h1.Add(p.ChampionId);
            h2.Add(p.ChampionId);
            AddFingerprintString(ref h1, ref h2, p.AssignedPosition);
            double roundedScore = Math.Round(p.Score.Total, 1, MidpointRounding.AwayFromZero);
            if (roundedScore == 0) roundedScore = 0;
            h1.Add(roundedScore);
            h2.Add(roundedScore);
            h1.Add(p.DataComplete);
            h2.Add(p.DataComplete);
        }
    }

    private static void AddFingerprintString(ref HashCode h1, ref HashCode h2, string? value)
    {
        string normalized = value ?? "";
        h1.Add(normalized, StringComparer.Ordinal);
        h2.Add(normalized, StringComparer.Ordinal);
    }

    private static MatchSummary ProjectMatchSummaryForSubject(MatchSummary match, string focusPuuid)
    {
        if (string.IsNullOrWhiteSpace(focusPuuid) || match.Participants.Count == 0)
            return match;

        int selfIdx = -1;
        for (int i = 0; i < match.Participants.Count; i++)
        {
            if (string.Equals(match.Participants[i].Puuid, focusPuuid, StringComparison.OrdinalIgnoreCase))
            {
                selfIdx = i;
                break;
            }
        }
        if (selfIdx < 0) return match;

        MatchParticipant target = match.Participants[selfIdx];
        if (target.ChampionId == match.ChampionId &&
            target.Kills == match.Kills &&
            target.Deaths == match.Deaths &&
            target.Assists == match.Assists &&
            string.Equals(target.Side, "ally", StringComparison.OrdinalIgnoreCase))
        {
            return match;
        }

        // Pair sides using absolute team first (fallback to side only for legacy caches lacking team).
        int? selfTeam = target.Team is DomainConstants.TeamBlue or DomainConstants.TeamRed ? target.Team : null;
        string selfOrigSide = target.Side;
        var reprojected = match.Participants.Select(p =>
        {
            bool isAlly = selfTeam.HasValue && p.Team is DomainConstants.TeamBlue or DomainConstants.TeamRed
                ? p.Team == selfTeam.Value
                : string.Equals(p.Side, selfOrigSide, StringComparison.OrdinalIgnoreCase);
            return p with { Side = isAlly ? "ally" : "enemy" };
        }).ToList();

        MatchParticipant self = reprojected[selfIdx];
        bool selfHasTeam = reprojected.Count(p => p.Side == "ally") > 1;
        int? selfTeamKills = selfHasTeam ? reprojected.Where(p => p.Side == "ally").Sum(p => p.Kills) : null;
        string result = match.DurationMinutes <= 0 ? "未完成" : self.Win ? "胜利" : "失败";
        string? mvp = match.IsUnfinished ? null : ComputeParticipantMvpBadge(reprojected, selfIdx);
        (string performance, string outcomeLabel) = ComputeOutcomeAndPerformance(
            self, selfHasTeam, match.IsUnfinished, match.DurationMinutes, mvp);

        return match with
        {
            ChampionId = self.ChampionId,
            ChampionName = self.ChampionName,
            Position = self.Position,
            Result = result,
            Kda = FormatUtils.KdaRatioText(self.Kills, self.Deaths, self.Assists),
            Kills = self.Kills,
            Deaths = self.Deaths,
            Assists = self.Assists,
            Items = self.Items ?? [],
            SummonerSpells = self.SummonerSpells ?? [],
            Runes = self.Runes ?? [],
            DamageDealt = self.DamageDealt,
            DamageTaken = self.DamageTaken,
            DamageTakenShare = self.DamageTakenShare,
            Heal = self.Heal,
            GoldEarned = self.GoldEarned,
            Cs = self.Cs,
            TowerDamage = self.TowerDamage,
            TurretKills = self.TurretKills,
            DamageShare = self.DamageShare,
            KillParticipation = self.KillParticipation,
            Performance = performance,
            Mvp = mvp,
            TeamKills = selfTeamKills,
            Participants = reprojected,
            OutcomeLabel = outcomeLabel
        };
    }

    private static bool IsMatchUnfinished(double durationMin, int queueId, string gameMode, string gameType, string queueName) =>
        durationMin <= 0 ||
        durationMin < 4.0 ||
        queueId == 0 ||
        string.Equals(gameMode, "PRACTICETOOL", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(gameMode, "TUTORIAL", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(gameType, "CUSTOM_GAME", StringComparison.OrdinalIgnoreCase) ||
        queueName.Contains("训练", StringComparison.OrdinalIgnoreCase) ||
        queueName.Contains("自定义", StringComparison.OrdinalIgnoreCase);

    private static string? ComputeParticipantMvpBadge(IReadOnlyList<MatchParticipant> participants, int selfIdx)
    {
        if (participants.Count < 2 || selfIdx < 0 || selfIdx >= participants.Count)
            return null;

        MatchParticipant self = participants[selfIdx];
        int bestIdx = -1;
        double bestScore = double.NegativeInfinity;
        for (int i = 0; i < participants.Count; i++)
        {
            MatchParticipant p = participants[i];
            if (p.Win != self.Win) continue;
            double score = ComputeMvpMetric(p);
            if (score > bestScore)
            {
                bestScore = score;
                bestIdx = i;
            }
        }
        if (bestIdx != selfIdx) return null;
        return self.Win ? "MVP" : "SVP";
    }

    private static double ComputeMvpMetric(MatchParticipant p)
    {
        double kda = (p.Kills + p.Assists) / (double)Math.Max(1, p.Deaths);
        return Math.Min(kda, 10.0) * 10.0 +
               p.DamageShare * 100.0 +
               (p.KillParticipation ?? 0.5) * 35.0 +
               p.VisionScore * 0.4 +
               p.GoldEarned / 1000.0 +
               p.Cs / 25.0;
    }

    private static (string Performance, string OutcomeLabel) ComputeOutcomeAndPerformance(
        MatchParticipant self,
        bool hasTeam,
        bool isUnfinished,
        double durationMin,
        string? mvp)
    {
        if (isUnfinished)
        {
            string unfinishedLabel = durationMin <= 0 ? "未完成" : durationMin < 4.0 ? "重开" : "自定义";
            return ("solid", unfinishedLabel);
        }

        double kdaVal = (self.Kills + self.Assists) / (double)Math.Max(1, self.Deaths);
        if (self.Win)
        {
            if (mvp == "MVP" || (self.DamageShare >= 0.25 && kdaVal >= 3.0))
                return ("carry", "碾压局");
            if (hasTeam && self.DamageShare < 0.16 && (self.KillParticipation ?? 1.0) < 0.45 && kdaVal < 2.2)
                return ("carried", "躺赢局");
            return ("solid", "稳健局");
        }

        if (mvp == "SVP")
            return ("solid", "尽力局");
        if (kdaVal >= 2.2 || self.DamageShare >= 0.22)
            return ("solid", "惜败局");
        return ("struggling", "惜败局");
    }

    private static (bool IsFriend, string? SpectatorKey) FindFriendSpectatorKey(string friendsJson, string targetPuuid)
    {
        try
        {
            using var doc = JsonDocument.Parse(friendsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return (false, null);
            foreach (JsonElement f in doc.RootElement.EnumerateArray())
            {
                if (f.ValueKind != JsonValueKind.Object) continue;
                JsonElement lol = default;
                bool hasLol = f.TryGetProperty("lol", out lol) && lol.ValueKind == JsonValueKind.Object;
                string fPuuid = GetString(f, "puuid");
                if (fPuuid.Length == 0 && hasLol) fPuuid = GetString(lol, "puuid");
                if (!string.Equals(fPuuid, targetPuuid, StringComparison.OrdinalIgnoreCase)) continue;
                string? key = hasLol ? NullIfEmpty(GetString(lol, "spectatorKey")) : null;
                return (true, key);
            }
        }
        catch (JsonException) { }
        return (false, null);
    }

    private static string? ExtractLatestMatchTimestamp(string historyJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(historyJson);
            JsonElement root = doc.RootElement;
            JsonElement games = default;
            if (root.ValueKind == JsonValueKind.Array)
            {
                games = root;
            }
            else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("games", out JsonElement gp))
            {
                if (gp.ValueKind == JsonValueKind.Array) games = gp;
                else if (gp.ValueKind == JsonValueKind.Object && gp.TryGetProperty("games", out JsonElement nested) && nested.ValueKind == JsonValueKind.Array)
                    games = nested;
            }
            if (games.ValueKind != JsonValueKind.Array || games.GetArrayLength() == 0) return null;

            JsonElement g = games[0];
            using JsonDocument? owned = UnwrapSgpGame(ref g);
            string date = GetString(g, "gameCreationDate");
            if (date.Length > 0) return date;
            long ts = GetInt64(g, "gameCreation");
            if (ts <= 0) ts = GetInt64(g, "gameStartTimestamp");
            return ts > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ts).ToString("O") : null;
        }
        catch (JsonException) { return null; }
    }

    private static JsonDocument? UnwrapSgpGame(ref JsonElement game)
    {
        JsonDocument? owned = null;
        if (game.ValueKind == JsonValueKind.Object && game.TryGetProperty("json", out JsonElement jProp))
        {
            if (jProp.ValueKind == JsonValueKind.Object)
            {
                game = jProp;
            }
            else if (jProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(jProp.GetString()))
            {
                owned = JsonDocument.Parse(jProp.GetString()!);
                game = owned.RootElement;
            }
        }
        if (game.ValueKind == JsonValueKind.Object && game.TryGetProperty("info", out JsonElement info) && info.ValueKind == JsonValueKind.Object)
            game = info;
        return owned;
    }

    private static string? ResolveChatConversationType(string phase, string shortcutTarget)
    {
        if (string.Equals(phase, "ChampSelect", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(phase, "ReadyCheck", StringComparison.OrdinalIgnoreCase))
        {
            return "championSelect";
        }
        if (string.Equals(phase, "Lobby", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(phase, "Matchmaking", StringComparison.OrdinalIgnoreCase))
        {
            return "customGame";
        }
        if (string.Equals(phase, "EndOfGame", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(phase, "PreEndOfGame", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(phase, "WaitingForStats", StringComparison.OrdinalIgnoreCase))
        {
            return "postGame";
        }
        if (string.Equals(shortcutTarget, "lobby", StringComparison.OrdinalIgnoreCase))
            return "customGame";
        return null;
    }

    private static string? FindConversationId(string conversationsJson, string targetType)
    {
        try
        {
            using var doc = JsonDocument.Parse(conversationsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            foreach (JsonElement conv in doc.RootElement.EnumerateArray())
            {
                if (conv.ValueKind != JsonValueKind.Object) continue;
                if (string.Equals(GetString(conv, "type"), targetType, StringComparison.OrdinalIgnoreCase))
                {
                    string id = GetString(conv, "id");
                    if (id.Length > 0) return id;
                }
            }
        }
        catch (JsonException) { }
        return null;
    }

    private static string BuildChatMessageBody(IReadOnlyList<string> lines)
    {
        var sb = new StringBuilder(256);
        foreach (string raw in lines)
        {
            string trimmed = (raw ?? "").Trim();
            if (trimmed.Length == 0 && (raw?.Length ?? 0) > 0) continue;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(trimmed);
        }
        string body = sb.ToString().Trim('\n');
        return body.Length == 0 ? "" : $"{{\"body\":\"{JsonEscape(body)}\",\"type\":\"chat\"}}";
    }

    private static string BuildStringArrayJson(string field, IReadOnlyList<string> values)
    {
        var sb = new StringBuilder(128);
        sb.Append("{\"").Append(JsonEscape(field)).Append("\":[");
        for (int i = 0; i < values.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('"').Append(JsonEscape(values[i])).Append('"');
        }
        sb.Append("]}");
        return sb.ToString();
    }

    private static string BuildGrantSelectJson(string grantId, string rewardGroupId, IReadOnlyList<string> selections)
    {
        var sb = new StringBuilder(256);
        sb.Append("{\"grantId\":\"").Append(JsonEscape(grantId))
            .Append("\",\"rewardGroupId\":\"").Append(JsonEscape(rewardGroupId))
            .Append("\",\"selections\":[");
        for (int i = 0; i < selections.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('"').Append(JsonEscape(selections[i])).Append('"');
        }
        sb.Append("]}");
        return sb.ToString();
    }

    private static string? ExtractMajorMinor(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return null;
        string[] parts = version.Trim().Split('.');
        return parts.Length >= 2 ? $"{parts[0]}.{parts[1]}" : parts[0];
    }

    private static void EnsureParentDirectory(string targetPath)
    {
        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
    }

    private static bool GetBoolEither(JsonElement obj, string snakeName, string camelName)
    {
        if (obj.ValueKind != JsonValueKind.Object) return false;
        if (!obj.TryGetProperty(snakeName, out JsonElement prop) &&
            !obj.TryGetProperty(camelName, out prop))
        {
            return false;
        }
        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => prop.TryGetInt64(out long n) && n != 0,
            JsonValueKind.String => string.Equals(prop.GetString(), "true", StringComparison.OrdinalIgnoreCase) || prop.GetString() == "1",
            _ => false
        };
    }

    private static double GetDoubleEither(JsonElement obj, string snakeName, string camelName)
    {
        if (obj.ValueKind != JsonValueKind.Object) return 0.0;
        if (!obj.TryGetProperty(snakeName, out JsonElement prop) &&
            !obj.TryGetProperty(camelName, out prop))
        {
            return 0.0;
        }
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out double d) && double.IsFinite(d))
            return d;
        if (prop.ValueKind == JsonValueKind.String &&
            double.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double p) &&
            double.IsFinite(p))
        {
            return p;
        }
        return 0.0;
    }

    private static TeamSummary BuildTeamSummary(string side, IReadOnlyList<PlayerProfile> players)
    {
        if (players.Count == 0)
            return new TeamSummary(side, 0, "暂无队伍数据", null, [], [], null);
        double avgScore = players.Average(p => p.Score.Total);
        double wr = TeamStatsLogic.TeamWinRate(players);
        PlayerProfile? focus = players.OrderByDescending(p => p.Score.Total).FirstOrDefault();
        return new TeamSummary(
            side,
            avgScore,
            avgScore > 0 ? $"均分 {avgScore:0} · 胜率 {wr * 100:0}%" : $"已加载 {players.Count} 名玩家",
            focus?.Puuid,
            [],
            [],
            null);
    }

    private static AccountPresence ResolvePresence(string? phase, string? availability)
    {
        return (phase ?? "").Trim() switch
        {
            "Matchmaking" => AccountPresence.InQueue,
            "Lobby" => AccountPresence.CustomLobby,
            "ReadyCheck" => AccountPresence.ReadyCheck,
            "ChampSelect" => AccountPresence.ChampSelect,
            "GameStart" or "InProgress" or "Reconnect" => AccountPresence.InGame,
            "WatchInProgress" or "Spectating" or "Watching" => AccountPresence.Spectating,
            "PreEndOfGame" or "WaitingForStats" or "EndOfGame" => AccountPresence.EndOfGame,
            _ => string.Equals(availability, "away", StringComparison.OrdinalIgnoreCase)
                ? AccountPresence.Away
                : AccountPresence.Online
        };
    }

    private void ApplyHotkeyBindings(AppConfig config)
    {
        var bindings = config.Automation.Shortcuts
            .Where(s => s.Enabled && !string.IsNullOrWhiteSpace(s.Key))
            .Select(s => (s.Id, s.Key))
            .ToList();
        _hotkeys.SetBindings(bindings);
    }

    private void OnHotkeyTriggered(string id) => ShortcutTriggered?.Invoke(id);

    private static string UnquoteJsonString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string trimmed = raw.Trim();
        if (trimmed.StartsWith('"') && trimmed.EndsWith('"') && trimmed.Length >= 2)
        {
            try { return JsonSerializer.Deserialize(trimmed, LolJsonContext.Default.String) ?? ""; }
            catch (JsonException) { return trimmed.Trim('"'); }
        }
        return trimmed;
    }

    private static string? ExtractNestedPhase(string? dataJson)
    {
        if (string.IsNullOrWhiteSpace(dataJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(dataJson);
            return NullIfEmpty(GetString(doc.RootElement, "phase"));
        }
        catch (JsonException) { return null; }
    }

    private static bool IsUuidLike(string value) => Guid.TryParse(value, out _);

    private static string JsonEscape(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var sb = new StringBuilder(value.Length + 8);
        foreach (char c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string GetString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? ""
            : "";

    private static bool GetBool(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.True;

    private static bool? TryGetBool(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out JsonElement prop))
            return null;
        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    private static long GetInt64(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out JsonElement prop) &&
        prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out long v)
            ? v
            : 0;

    private static int? GetNullableInt32(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out JsonElement prop) &&
        prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int v)
            ? v
            : null;

    private static double GetDouble(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out JsonElement prop) &&
        prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out double d) && double.IsFinite(d)
            ? d
            : 0.0;

    // ---- v4.1 Full Feature Suite (A1–A4, B5–B7, C8–C11) ----

    public Task<IReadOnlyList<ChampionSkinEntry>> GetChampionSkinsAsync(int championId, CancellationToken ct = default)
        => LcuPersonalizeClient.GetChampionSkinsAsync(_http, championId, ct);

    public Task<ClientActionResult> SetProfileBackgroundAsync(int skinId, CancellationToken ct = default)
        => LcuPersonalizeClient.SetProfileBackgroundAsync(_http, skinId, ct);

    public Task<ChatPresenceState?> GetMyPresenceAsync(CancellationToken ct = default)
        => LcuPersonalizeClient.GetMyPresenceAsync(_http, ct);

    public Task<ClientActionResult> UpdateMyPresenceAsync(ChatPresenceState state, CancellationToken ct = default)
        => LcuPersonalizeClient.UpdateMyPresenceAsync(_http, state, ct);

    public Task<ClientActionResult> CustomizeProfileAsync(ProfileCustomizeRequest request, CancellationToken ct = default)
        => LcuPersonalizeClient.CustomizeProfileAsync(_http, request, ct);

    public Task<ClientActionResult> ApplyRunePageAsync(BuildRuneSet runes, string championName, CancellationToken ct = default)
        => LcuPersonalizeClient.ApplyRunePageAsync(_http, runes, championName, ct);

    public Task<ClientActionResult> ApplySummonerSpellsAsync(int spell1Id, int spell2Id, bool flashOnD, CancellationToken ct = default)
        => LcuPersonalizeClient.ApplySummonerSpellsAsync(_http, spell1Id, spell2Id, flashOnD, ct);

    public Task<IReadOnlyList<LootItemSummary>> GetLootItemsAsync(CancellationToken ct = default)
        => LcuLootAndLobbyClient.GetLootItemsAsync(_http, ct);

    public async Task<ClientActionResult> ExecuteDisenchantPlanAsync(LootDisenchantPlan plan, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Items.Count == 0)
            return new ClientActionResult(false, "当前分解计划为空");

        int okUnits = 0;
        var errors = new List<string>();
        foreach (LootDisenchantPlanItem item in plan.Items)
        {
            ct.ThrowIfCancellationRequested();
            ClientActionResult r = await LcuLootAndLobbyClient
                .CraftRecipeAsync(_http, item.RecipeName, item.LootId, item.RepeatCount, ct)
                .ConfigureAwait(false);
            if (r.Ok) okUnits += item.RepeatCount;
            else errors.Add($"{item.LootName}: {r.Message}");
        }

        if (errors.Count == 0)
            return new ClientActionResult(true, $"已完成分解 {okUnits} 件战利品（预计 +{plan.TotalBlueEssence} 蓝精萃 / +{plan.TotalOrangeEssence} 橙精萃）");

        if (okUnits == 0)
            return new ClientActionResult(false, errors[0], string.Join("；", errors));

        return new ClientActionResult(false, $"已分解 {okUnits} 件，{errors.Count} 项失败", string.Join("；", errors));
    }

    public Task<ClientActionResult> OpenLootBoxAsync(string lootName, string recipeName, int repeat = 1, CancellationToken ct = default)
        => LcuLootAndLobbyClient.CraftRecipeAsync(_http, recipeName, lootName, repeat, ct);

    public Task<(int CurrentBe, IReadOnlyList<StoreChampionOffer> Offers)> GetStoreChampionOffersAsync(CancellationToken ct = default)
        => LcuLootAndLobbyClient.GetStoreChampionOffersAsync(_http, ct);

    public Task<ClientActionResult> Create5v5PracticeToolAsync(string? lobbyName = null, CancellationToken ct = default)
        => LcuLootAndLobbyClient.Create5v5PracticeToolAsync(_http, lobbyName ?? "LolDesktop 5v5 训练营", ct);

    public async Task<IReadOnlyList<InhousePlayerEntry>> GetInhouseRosterAsync(CancellationToken ct = default)
    {
        var lobbyMembers = await LcuLootAndLobbyClient.GetCustomLobbyPuuidsAsync(_http, ct).ConfigureAwait(false);
        if (lobbyMembers.Count == 0) return [];

        List<string> puuids = lobbyMembers.Select(m => m.Puuid).ToList();
        IReadOnlyList<PlayerStatSummary> stats = await GetPlayerStatsAsync(puuids, ct).ConfigureAwait(false);
        var statMap = stats.ToDictionary(s => s.Puuid, StringComparer.OrdinalIgnoreCase);

        var roster = new List<InhousePlayerEntry>(lobbyMembers.Count);
        foreach ((string puuid, string riotId, _) in lobbyMembers)
        {
            RankQueueSummary? rank = null;
            if (statMap.TryGetValue(puuid, out PlayerStatSummary? st))
                rank = st.SoloRank ?? st.FlexRank;

            int score = HiddenMmrEstimator.RankScore(rank) ?? 1200;
            string rankLabel = rank is not null ? FormatUtils.RankShort(rank.Tier, rank.Division) : "未定级";
            roster.Add(new InhousePlayerEntry(puuid, riotId, score, rankLabel));
        }

        return roster;
    }

    public bool IsStreamingAppRunning()
    {
        long now = Stopwatch.GetTimestamp();
        long cacheTtlTicks = Stopwatch.Frequency * 10L;
        lock (_streamingProbeGate)
        {
            if (_streamingProbeLastTicks > 0 && now - _streamingProbeLastTicks < cacheTtlTicks)
                return _streamingProbeCachedResult;
        }

        bool found = false;
        try
        {
            Process[] procs = Process.GetProcesses();
            try
            {
                foreach (Process p in procs)
                {
                    if (found) continue;
                    try
                    {
                        string name = p.ProcessName;
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        foreach (string known in PrivacyMasker.KnownStreamingProcessNames)
                        {
                            if (string.Equals(name, known, StringComparison.OrdinalIgnoreCase))
                            {
                                found = true;
                                break;
                            }
                        }
                    }
                    catch
                    {
                    }
                }
            }
            finally
            {
                foreach (Process p in procs)
                {
                    try { p.Dispose(); } catch { }
                }
            }
        }
        catch
        {
            found = false;
        }

        lock (_streamingProbeGate)
        {
            _streamingProbeLastTicks = now;
            _streamingProbeCachedResult = found;
        }

        return found;
    }

    public AiCoachReport? GetCachedAiCoachReport(long gameId, string? subjectPuuid = null, string style = "pro")
    {
        string focus;
        lock (_stateGate)
            focus = string.IsNullOrWhiteSpace(subjectPuuid) ? (_connection.Puuid ?? "") : subjectPuuid.Trim();
        return AiCoachClient.GetCached(_db, gameId, focus, style);
    }

    public async Task<AiCoachReport> GenerateAiCoachReportAsync(
        long gameId,
        string? subjectPuuid = null,
        Action<string>? onDelta = null,
        bool forceRefresh = false,
        CancellationToken ct = default,
        string style = "pro")
    {
        if (gameId <= 0)
            throw new ArgumentOutOfRangeException(nameof(gameId), "无效的对局 ID");

        string normStyle = AiCoachPromptBuilder.NormalizeStyle(style);
        ConnectionState conn = await EnsureConnectedOrRefreshAsync(ct).ConfigureAwait(false);
        string focus = string.IsNullOrWhiteSpace(subjectPuuid) ? (conn.Puuid ?? "") : subjectPuuid.Trim();

        if (!forceRefresh)
        {
            AiCoachReport? cached = AiCoachClient.GetCached(_db, gameId, focus, normStyle);
            if (cached is not null)
            {
                onDelta?.Invoke(cached.MarkdownBody);
                return cached;
            }
        }

        MatchSummary? match = await GetMatchDetailAsync(gameId, focus, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"未找到对局 #{gameId} 的详细数据，无法生成 AI 复盘。");

        MatchTimeline? timeline = await GetMatchTimelineAsync(gameId, focus, ct).ConfigureAwait(false);
        MatchReviewReport? review = await GetMatchReviewAsync(gameId, focus, ct).ConfigureAwait(false);
        PostGameRecapModel? recap = await GetPostGameRecapAsync(gameId, focus, null, ct).ConfigureAwait(false);

        IReadOnlyList<DeskPersona>? deskTrio = normStyle == "desk" ? AiCoachPromptBuilder.PickRandomDeskTrio() : null;
        string sysPrompt = AiCoachPromptBuilder.BuildSystemPrompt(normStyle, deskTrio);
        string brief = normStyle == "gentle"
            ? AiCoachPromptBuilder.BuildCompactMatchBrief(match, review, recap, timeline)
            : AiCoachPromptBuilder.BuildFullMatchBrief(match, review, recap, timeline, focus);
        AiCoachReport report = await _aiCoach.GenerateAsync(Config.AiCoach, sysPrompt, brief, gameId, focus, onDelta, ct, normStyle)
            .ConfigureAwait(false);

        AiCoachClient.SaveCache(_db, report);
        return report;
    }

    public async Task<ClimbTrajectoryReport> GetClimbTrajectoryAsync(string? puuid = null, int limitGames = 30, CancellationToken ct = default)
    {
        ConnectionState conn = await EnsureConnectedOrRefreshAsync(ct).ConfigureAwait(false);
        string focus = string.IsNullOrWhiteSpace(puuid) ? (conn.Puuid ?? "") : puuid.Trim();
        int limit = Math.Clamp(limitGames, 1, 50);

        MatchHistoryPage page = await GetMatchHistoryAsync(focus, 1, limit, ct).ConfigureAwait(false);
        bool isSelf = !string.IsNullOrWhiteSpace(conn.Puuid) &&
                      string.Equals(focus, conn.Puuid, StringComparison.OrdinalIgnoreCase);

        int? rankScore = isSelf ? HiddenMmrEstimator.RankScore(conn.SoloRank) : null;
        List<LpSnapshotEntry> rawSnaps = LoadLpSnapshots(focus);
        // Normalize ObservedAt from seconds (LiveBackendService storage) to milliseconds (ClimbTrajectoryEngine expectation).
        List<LpSnapshotEntry> msSnaps = rawSnaps
            .Select(s => s with { ObservedAt = s.ObservedAt > 0 && s.ObservedAt < 100_000_000_000L ? s.ObservedAt * 1000L : s.ObservedAt })
            .ToList();

        var deltas = new List<int>(Math.Max(0, rawSnaps.Count - 1));
        for (int i = 1; i < rawSnaps.Count; i++)
        {
            int gameDiff = rawSnaps[i].TotalGames - rawSnaps[i - 1].TotalGames;
            int lpDiff = rawSnaps[i].RankScore - rawSnaps[i - 1].RankScore;
            if (gameDiff == 1 && lpDiff != 0)
                deltas.Add(lpDiff);
        }

        // C9: When LP history is sparse (< 2 deltas), compute a ranked lobby average rank score baseline.
        double? lobbyBaseline = null;
        if (deltas.Count < 2 && page.Matches.Count > 0)
        {
            var rankedCandidates = page.Matches
                .Where(m => MatchFilters.IsRankedMatch(m.QueueId, m.QueueName))
                .Take(3)
                .ToList();
            if (rankedCandidates.Count == 0)
                rankedCandidates = page.Matches.Take(2).ToList();

            var baselines = new List<double>();
            foreach (MatchSummary summary in rankedCandidates)
            {
                MatchSummary? detail = summary.Participants.Count >= ClimbTrajectoryEngine.MinLobbyRankedPlayers
                    ? summary
                    : await GetMatchDetailAsync(summary.GameId, focus, ct).ConfigureAwait(false);
                if (detail is null || detail.Participants.Count < ClimbTrajectoryEngine.MinLobbyRankedPlayers)
                    continue;

                var playerPuuids = detail.Participants
                    .Where(p => !p.IsBot && !string.IsNullOrWhiteSpace(p.Puuid))
                    .Select(p => p.Puuid)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(10)
                    .ToList();
                if (playerPuuids.Count < ClimbTrajectoryEngine.MinLobbyRankedPlayers)
                    continue;

                try
                {
                    IReadOnlyList<PlayerStatSummary> stats = await GetPlayerStatsAsync(playerPuuids, ct).ConfigureAwait(false);
                    var scoreMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    foreach (PlayerStatSummary st in stats)
                    {
                        int? rs = HiddenMmrEstimator.RankScore(st.SoloRank);
                        if (rs.HasValue) scoreMap[st.Puuid] = rs.Value;
                    }
                    double? avg = ClimbTrajectoryEngine.ComputeLobbyAverageRankScore(detail, scoreMap);
                    if (avg.HasValue) baselines.Add(avg.Value);
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }

            if (baselines.Count > 0)
                lobbyBaseline = Math.Round(baselines.Average(), 1);
        }

        int? lobbyAvgInt = lobbyBaseline.HasValue ? (int)Math.Round(lobbyBaseline.Value) : null;
        HiddenMmrEstimate? mmr = HiddenMmrEstimator.Estimate(deltas, rankScore, provisional: false, lobbyAvgInt);
        return ClimbTrajectoryEngine.Compute(
            page.Matches,
            mmr,
            rankScore,
            msSnaps.Count >= 2 ? msSnaps : null,
            lobbyBaseline);
    }

    public async Task<IReadOnlyList<HighlightBookmark>> GetHighlightBookmarksAsync(long gameId, string? subjectPuuid = null, CancellationToken ct = default)
    {
        if (gameId <= 0) return [];
        ConnectionState conn = await EnsureConnectedOrRefreshAsync(ct).ConfigureAwait(false);
        string focus = string.IsNullOrWhiteSpace(subjectPuuid) ? (conn.Puuid ?? "") : subjectPuuid.Trim();

        MatchSummary? match = await GetMatchDetailAsync(gameId, focus, ct).ConfigureAwait(false);
        if (match is null) return [];

        MatchTimeline? timeline = await GetMatchTimelineAsync(gameId, focus, ct).ConfigureAwait(false);
        MatchReviewReport? review = await GetMatchReviewAsync(gameId, focus, ct).ConfigureAwait(false);
        return HighlightBookmarkEngine.Extract(match, timeline, review, focus);
    }

    public Task<string?> GetReplaysDirectoryAsync(CancellationToken ct = default)
        => LcuLootAndLobbyClient.GetReplaysDirectoryAsync(_http, ct);

    public async Task<IReadOnlyList<DuoSynergyHint>> GetDuoSynergiesAsync(IReadOnlyList<PlayerProfile> allyPlayers, string? selfPuuid = null, CancellationToken ct = default)
    {
        if (allyPlayers.Count == 0) return [];
        ConnectionState conn = await EnsureConnectedOrRefreshAsync(ct).ConfigureAwait(false);
        string focus = string.IsNullOrWhiteSpace(selfPuuid) ? (conn.Puuid ?? "") : selfPuuid.Trim();
        IReadOnlyList<EncounterRecord> encounters = await GetEncountersAsync(null, 80, 0, ct).ConfigureAwait(false);
        return DuoSynergyEngine.Analyze(encounters, allyPlayers, focus);
    }

    private List<LpSnapshotEntry> LoadLpSnapshots(string puuid)
    {
        if (string.IsNullOrWhiteSpace(puuid)) return [];
        string key = $"{puuid.Trim().ToLowerInvariant()}:RANKED_SOLO_5x5";
        string? raw = _db.Get("lpSnapshot", key);
        if (string.IsNullOrWhiteSpace(raw)) return [];
        try
        {
            return JsonSerializer.Deserialize(raw, LolJsonContext.Default.ListLpSnapshotEntry) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? pumpCts;
        lock (_stateGate)
        {
            if (_disposed) return;
            _disposed = true;
            pumpCts = _wsPumpCts;
            _wsPumpCts = null;
        }

        CancellationTokenSource? debounceCts;
        lock (_debounceGate)
        {
            debounceCts = _champSelectDebounceCts;
            _champSelectDebounceCts = null;
        }

        _hotkeys.HotkeyTriggered -= OnHotkeyTriggered;
        debounceCts?.Cancel();
        debounceCts?.Dispose();
        pumpCts?.Cancel();
        pumpCts?.Dispose();
        _assets.Dispose();
        _aiCoach.Dispose();
        if (_ownsHotkeys) _hotkeys.Dispose();
        if (_ownsWs) _ws.Dispose();
        if (_ownsHttp) _http.Dispose();
    }
}

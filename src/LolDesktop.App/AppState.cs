using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Logic;
using LolDesktop.Core.Logic.Live;
using LolDesktop.Core.Storage;
using LolDesktop.Services;

namespace LolDesktop.App.Shell;

public enum AppPage
{
    Dashboard,
    Live,
    Matches,
    History,
    Champions,
    Automation,
    Friends,
    Client,
    Settings
}

public static class AppHost
{
    public static UIHost? Host { get; private set; }
    public static PlatformServices? Platform => Host?.Platform;
    public static ToastStore Toasts { get; } = new();
    public static State<bool> WindowMaximized { get; } = new(false);
    public static bool UsesCustomChrome { get; private set; }
    public static event Action<UIHost>? HostAttached;

    private static Ref<Element>? _dragRegionRef;
    private static UIHost? _attachedHost;
    private static Window? _attachedTopLevel;

    public static void SetDragRegionElement(Ref<Element>? dragRef) => _dragRegionRef = dragRef;

    public static void ClearDragRegionElement(Ref<Element>? dragRef)
    {
        if (ReferenceEquals(_dragRegionRef, dragRef))
            _dragRegionRef = null;
    }

    public static void Attach(UIHost host)
    {
        if (_attachedHost is not null)
            _attachedHost.WindowStateChanged -= OnWindowStateChanged;
        if (_attachedTopLevel is not null)
            _attachedTopLevel.StateChanged -= OnTopLevelStateChanged;

        Host = host;
        _attachedHost = host;
        _attachedTopLevel = host.TopLevel;

        UsesCustomChrome = OperatingSystem.IsWindows() &&
            (host.TopLevel?.UsesClientSideDecorations == true ||
             host.Window?.UsesClientSideDecorations == true ||
             host.TopLevel is not null ||
             host.Window is not null);

        host.WindowStateChanged += OnWindowStateChanged;
        if (host.TopLevel is { } tl)
        {
            tl.StateChanged += OnTopLevelStateChanged;
            WindowMaximized.Value = tl.IsMaximized;
        }
        else if (host.Window is { } win)
        {
            WindowMaximized.Value = win.WindowState == WindowState.Maximized;
        }

        if (OperatingSystem.IsWindows())
            host.NonClientHitTest = HitTestNonClient;

        if (host.Root is { } root)
        {
            try { ArcTheme.Attach(root); } catch (InvalidOperationException) { }
        }
        HostAttached?.Invoke(host);
    }

    private static void OnWindowStateChanged(WindowState state)
    {
        bool maximized = state == WindowState.Maximized;
        UiDispatcher.Post(() => WindowMaximized.Value = maximized);
    }

    private static void OnTopLevelStateChanged(Window win)
    {
        bool maximized = win.IsMaximized;
        UiDispatcher.Post(() => WindowMaximized.Value = maximized);
    }

    private static WindowHitTestKind HitTestNonClient(Point pt)
    {
        if (pt.Y > 48f) return WindowHitTestKind.Client;
        if (_dragRegionRef?.Current is { } el)
        {
            Rect bounds = el.GetBoundingClientRect();
            if (bounds.Width > 0 && bounds.Height > 0 && bounds.Contains(pt))
                return WindowHitTestKind.Caption;
        }
        return WindowHitTestKind.Client;
    }

    public static void MinimizeWindow()
    {
        try
        {
            if (Host?.TopLevel is { } tl) { tl.Minimize(); return; }
            Host?.Window?.GetFeature<IWindowChrome>()?.Minimize();
        }
        catch { }
    }

    public static void ToggleMaximizeWindow()
    {
        try
        {
            if (Host?.TopLevel is { } tl) { tl.ToggleMaximize(); return; }
            Host?.Window?.GetFeature<IWindowChrome>()?.ToggleMaximize();
        }
        catch { }
    }

    public static void CloseWindow()
    {
        try
        {
            if (Host?.TopLevel is { } tl) { tl.Close(); return; }
            Host?.Window?.Close();
        }
        catch { }
    }

    public static void BeginDragMove()
    {
        try
        {
            if (Host?.TopLevel is { } tl) { tl.BeginDragMove(); return; }
            Host?.Window?.GetFeature<IWindowChrome>()?.BeginDragMove();
        }
        catch { }
    }

    public static void Toast(string title, string? desc = null, ToastTone tone = ToastTone.Default)
    {
        UiDispatcher.Post(() =>
        {
            try { Toasts.Show(new ToastOptions { Title = title, Description = desc, Tone = tone }); }
            catch { }
        });
    }

    public static async Task CopyTextAsync(string text)
    {
        if (Platform?.Clipboard is { IsSupported: true } cb)
        {
            await cb.SetTextAsync(text);
            Toast("已复制到剪贴板", text.Length > 48 ? text[..48] + "…" : text, ToastTone.Success);
        }
    }

    public static async Task<bool> OpenUriAsync(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (Platform?.Launcher is not { IsSupported: true } launcher)
        {
            Toast("打开链接失败", "当前平台不支持调用系统浏览器", ToastTone.Warning);
            return false;
        }
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
                return await launcher.LaunchUriAsync(uri);
            return false;
        }
        catch (Exception ex)
        {
            Toast("打开链接失败", ex.Message, ToastTone.Warning);
            return false;
        }
    }

    public static async Task<string?> PickSaveFileAsync(string title, string suggestedName, string ext)
    {
        if (Platform?.Files is not { IsSupported: true } files) return null;
        var res = await files.PickSaveFileAsync(new FilePickerOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            DefaultExtension = ext,
            Owner = Host?.Window
        });
        return res.IsOk ? res.Value?.Path : null;
    }

    public static void ActivateMainWindow()
    {
        UiDispatcher.Post(() =>
        {
            try
            {
                Host?.Window?.Show();
                Host?.Window?.Activate();
            }
            catch { }
        });
    }
}

/// <summary>
/// Single reactive source of truth for the entire AwAUI desktop app (zero disk/network I/O in Build()).
/// </summary>
public sealed class AppState : IDisposable
{
    public LolDesktop.Core.Domain.AppPaths Paths { get; }
    public LolDatabase Database { get; }
    public CrossPlatformTrayController Tray { get; }
    public ErrorQueue Errors { get; } = new();

    private ILolBackend _backend;
    private readonly CancellationTokenSource _cts = new();
    private bool _platformAttached;
    private bool _disposed;
    private bool _landingDecided;
    private Timer? _pollTimer;
    private int _tickRunning;
    private long _lastWsConnRefreshMs;
    private long _lastPrivacyCheckMs;

    public event Action? FocusSearchRequested;

    public void RequestFocusSearch() => FocusSearchRequested?.Invoke();

    public ILolBackend Backend => _backend;
    public AppConfig Config => _backend.Config;

    // Reactive UI State
    public State<AppPage> ActivePage { get; } = new(AppPage.Dashboard);
    public State<bool> RailCollapsed { get; } = new(false);
    public State<UiPreferences> Preferences { get; } = new(new UiPreferences());
    public State<bool> IsDark { get; } = new(false);
    public State<int> StateRev { get; } = new(0);
    public State<int> LobbyRev { get; } = new(0);
    public State<int> FriendsRev { get; } = new(0);
    public State<string> ConfigSaveState { get; } = new("saved");
    public State<DataMode> CurrentMode { get; } = new(DataMode.Live);
    public State<ConnectionState> Connection { get; } = new(ConnectionState.Disconnected());
    public State<string?> ErrorBanner { get; } = new((string?)null);
    public State<int> PendingErrorCount { get; } = new(0);
    public State<FixturePreviewOptions> PreviewOptions { get; } = new(new FixturePreviewOptions());
    public State<bool> PrivacyActive { get; } = new(false);
    public State<ChatPresenceState?> MyPresence { get; } = new((ChatPresenceState?)null);

    // Cross-page navigation hints
    public string? PendingSearchQuery { get; set; }
    public string? PendingHistoryPlayer { get; set; }
    public string? PendingHistoryTab { get; set; }
    public long? PendingHistoryGameId { get; set; }

    public AppState()
    {
        string baseDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            DomainConstants.DataDirName);
        Directory.CreateDirectory(baseDir);
        Paths = new LolDesktop.Core.Domain.AppPaths(
            baseDir,
            Path.Combine(baseDir, "config.json"),
            Path.Combine(baseDir, "lol-desktop.sqlite3"));

        Database = new LolDatabase(Paths.DatabasePath);
        AppConfig cfg = Database.LoadConfig();
        DataMode mode = Database.LoadDataMode();
        // Default to Fixture mode on startup when requested via CLI arg --fixture
        if (Environment.GetCommandLineArgs().Any(a => string.Equals(a, "--fixture", StringComparison.OrdinalIgnoreCase)))
            mode = DataMode.Fixture;

        _backend = CreateBackend(mode);
        UiPreferences prefs = _backend.GetUiPreferences();
        Preferences.Value = prefs;
        RailCollapsed.Value = prefs.RailCollapsed;
        CurrentMode.Value = mode;
        PrivacyActive.Value = cfg.Privacy.StreamerMode;
        IsDark.Value = AppThemeController.ParseAppearance(cfg.Appearance.ColorMode) == ArcAppearance.Dark;
        AppThemeController.ThemeChanged += OnThemeChanged;
        AppHost.HostAttached += OnHostAttached;

        Tray = new CrossPlatformTrayController(
            onShowWindow: AppHost.ActivateMainWindow,
            onOpenLive: () => { AppHost.ActivateMainWindow(); ActivePage.Value = AppPage.Live; },
            onQuit: () => Environment.Exit(0));

        AttachBackendEvents(_backend);

        // Kick off initial connection probe asynchronously (zero blocking on UI startup!)
        _ = Task.Run(async () =>
        {
            await RefreshPrivacyActiveAsync().ConfigureAwait(false);
            await RefreshConnectionAsync().ConfigureAwait(false);
            await RefreshMyPresenceAsync().ConfigureAwait(false);
            StartBackgroundLoop();
        });
    }

    private ILolBackend CreateBackend(DataMode mode) =>
        mode == DataMode.Fixture
            ? new FixtureBackendService(Database, Paths, PreviewOptions.Peek())
            : new LiveBackendService(Database, Paths);

    private void AttachBackendEvents(ILolBackend backend)
    {
        backend.ConnectionChanged += OnBackendConnectionChanged;
        backend.ShortcutTriggered += OnBackendShortcutTriggered;
        backend.LcuEventReceived += OnBackendLcuEvent;
    }

    private void DetachBackendEvents(ILolBackend backend)
    {
        backend.ConnectionChanged -= OnBackendConnectionChanged;
        backend.ShortcutTriggered -= OnBackendShortcutTriggered;
        backend.LcuEventReceived -= OnBackendLcuEvent;
    }

    private void OnBackendConnectionChanged(ConnectionState state)
    {
        UiDispatcher.Post(() =>
        {
            Connection.Value = state;
            Tray.UpdateToolTip(state.Status == ConnectionStatus.Connected
                ? $"桌上英雄联盟 · {state.RiotId} ({FormatUtils.PhaseLabel(state.Phase)})"
                : "桌上英雄联盟 · 未连接");
            StateRev.Value++;
        });
    }

    private void OnBackendShortcutTriggered(string shortcutId)
    {
        if (shortcutId == "open-game")
        {
            UiDispatcher.Post(() =>
            {
                AppHost.ActivateMainWindow();
                ActivePage.Value = AppPage.Live;
            });
            return;
        }
        _ = Task.Run(async () =>
        {
            ShortcutSendResult res = await _backend.SendShortcutAsync(shortcutId).ConfigureAwait(false);
            if (!res.Ok && !string.IsNullOrEmpty(res.Error))
                ReportError(res.Error);
        });
    }

    private void OnBackendLcuEvent(LcuEventMessage ev)
    {
        string uri = ev.Uri ?? "";
        if (uri.Contains("/lol-lobby/v2/lobby", StringComparison.OrdinalIgnoreCase) ||
            uri.Contains("/lol-champ-select/v1/session", StringComparison.OrdinalIgnoreCase))
        {
            UiDispatcher.Post(() => LobbyRev.Value++);
        }
        if (uri.Contains("/lol-chat/v1/friend", StringComparison.OrdinalIgnoreCase))
        {
            UiDispatcher.Post(() => FriendsRev.Value++);
        }
        if (uri.Contains("/entitlements/v1/token", StringComparison.OrdinalIgnoreCase) ||
            uri.Contains("/lol-league-session/v1/league-session-token", StringComparison.OrdinalIgnoreCase))
        {
            UiDispatcher.Post(() => StateRev.Value++);
        }
        if (uri.Contains("gameflow", StringComparison.OrdinalIgnoreCase) ||
            uri.Contains("champ-select", StringComparison.OrdinalIgnoreCase) ||
            uri.Contains("ready-check", StringComparison.OrdinalIgnoreCase))
        {
            long nowMs = Environment.TickCount64;
            long prev = Interlocked.Read(ref _lastWsConnRefreshMs);
            if (nowMs - prev >= 250 && Interlocked.CompareExchange(ref _lastWsConnRefreshMs, nowMs, prev) == prev)
                _ = RefreshConnectionAsync();
        }
    }

    private void OnThemeChanged()
    {
        bool dark = AppThemeController.IsCurrentlyDark();
        UiDispatcher.Post(() => IsDark.Value = dark);
    }

    private void OnHostAttached(UIHost host) => AttachPlatformIfReady();

    public void AttachPlatformIfReady()
    {
        if (_platformAttached || AppHost.Host is not { } host) return;
        _platformAttached = true;
        Tray.AttachPlatform(host);
    }

    public void SwitchMode(DataMode mode)
    {
        if (CurrentMode.Peek() == mode) return;
        Database.SaveDataMode(mode);
        ILolBackend old = _backend;
        DetachBackendEvents(old);
        _backend = CreateBackend(mode);
        AttachBackendEvents(_backend);
        old.Dispose();

        _landingDecided = true;
        UiPreferences prefs = _backend.GetUiPreferences();
        Preferences.Value = prefs;
        RailCollapsed.Value = prefs.RailCollapsed;
        CurrentMode.Value = mode;
        MyPresence.Value = null;
        PrivacyActive.Value = Config.Privacy.StreamerMode;
        StateRev.Value++;
        _ = Task.Run(async () =>
        {
            await RefreshPrivacyActiveAsync().ConfigureAwait(false);
            await RefreshConnectionAsync().ConfigureAwait(false);
            await RefreshMyPresenceAsync().ConfigureAwait(false);
        });
    }

    public void UpdatePreferences(Func<UiPreferences, UiPreferences> mutate)
    {
        UiPreferences next = mutate(Preferences.Peek());
        _backend.SaveUiPreferences(next);
        Preferences.Value = next;
        if (RailCollapsed.Peek() != next.RailCollapsed)
            RailCollapsed.Value = next.RailCollapsed;
        StateRev.Value++;
    }

    public void SetRailCollapsed(bool collapsed)
    {
        RailCollapsed.Value = collapsed;
        UpdatePreferences(p => p with { RailCollapsed = collapsed });
    }

    public void UpdatePreviewOptions(FixturePreviewOptions opts)
    {
        PreviewOptions.Value = opts;
        _backend.SetPreviewOptions(opts);
        StateRev.Value++;
    }

    public void SaveConfig(AppConfig config)
    {
        ConfigSaveState.Value = "saving";
        try
        {
            _backend.SaveConfig(config);
            AppThemeController.Apply(config.Appearance.Theme, config.Appearance.ColorMode, config.Appearance.Compact);
            PrivacyActive.Value = config.Privacy.StreamerMode || (PrivacyActive.Peek() && config.Privacy.AutoDetectStreamingApps);
            if (config.Privacy.AutoDetectStreamingApps && !config.Privacy.StreamerMode)
                _ = RefreshPrivacyActiveAsync();
            else if (!config.Privacy.AutoDetectStreamingApps)
                PrivacyActive.Value = config.Privacy.StreamerMode;
            ConfigSaveState.Value = "saved";
            StateRev.Value++;
        }
        catch (Exception ex)
        {
            ConfigSaveState.Value = "error";
            ReportError($"保存设置失败：{ex.Message}");
        }
    }

    public void TogglePrivacyMode()
    {
        AppConfig cfg = Config;
        bool target = !PrivacyActive.Peek();
        cfg.Privacy.StreamerMode = target;
        if (!target && cfg.Privacy.AutoDetectStreamingApps && _backend.IsStreamingAppRunning())
            cfg.Privacy.AutoDetectStreamingApps = false;
        SaveConfig(cfg);
        PrivacyActive.Value = target;
        string enabledDesc = cfg.Privacy.MaskSelfName
            ? "已隐藏其他玩家与顶栏自己的召唤师昵称"
            : "已隐藏其他玩家昵称（可在设置中开启「同时隐藏自己」）";
        AppHost.Toast(
            target ? "已开启隐私模式" : "已关闭隐私模式",
            target ? enabledDesc : "已恢复显示召唤师昵称",
            target ? ToastTone.Success : ToastTone.Default);
    }

    public string MaskDisplayName(string? riotId, string? fallbackRole, int idx = 0, bool isSelf = false) =>
        PrivacyMasker.MaskName(riotId, fallbackRole, idx, PrivacyActive.Peek(), isSelf, Config.Privacy.MaskSelfName);

    public Task RefreshPrivacyActiveAsync()
    {
        ILolBackend backend = _backend;
        PrivacyConfig privacy = Config.Privacy;
        if (privacy.StreamerMode || !privacy.AutoDetectStreamingApps)
        {
            bool active = privacy.StreamerMode;
            UiDispatcher.Post(() =>
            {
                if (!_disposed && PrivacyActive.Peek() != active)
                    PrivacyActive.Value = active;
            });
            return Task.CompletedTask;
        }
        return Task.Run(() =>
        {
            bool active = false;
            try { active = backend.IsStreamingAppRunning(); }
            catch { active = false; }
            UiDispatcher.Post(() =>
            {
                if (!_disposed && ReferenceEquals(_backend, backend) && PrivacyActive.Peek() != active)
                    PrivacyActive.Value = active;
            });
        });
    }

    public async Task RefreshMyPresenceAsync()
    {
        ILolBackend backend = _backend;
        try
        {
            ChatPresenceState? presence = await backend.GetMyPresenceAsync(_cts.Token).ConfigureAwait(false);
            if (_disposed || !ReferenceEquals(_backend, backend)) return;
            UiDispatcher.Post(() =>
            {
                if (!_disposed && ReferenceEquals(_backend, backend))
                    MyPresence.Value = presence;
            });
        }
        catch { }
    }

    public void ReportError(string message)
    {
        UiDispatcher.Post(() =>
        {
            Errors.Push(message);
            ErrorBanner.Value = Errors.Current;
            PendingErrorCount.Value = Errors.PendingCount;
        });
    }

    public void DismissError()
    {
        Errors.Dismiss();
        ErrorBanner.Value = Errors.Current;
        PendingErrorCount.Value = Errors.PendingCount;
    }

    public void NavigateToSearch(string query)
    {
        PendingSearchQuery = query;
        ActivePage.Value = AppPage.Matches;
        StateRev.Value++;
    }

    public void NavigateToHistoryPlayer(string puuid)
    {
        PendingHistoryTab = "people";
        PendingHistoryPlayer = puuid;
        ActivePage.Value = AppPage.History;
        StateRev.Value++;
    }

    public async Task RefreshConnectionAsync()
    {
        try
        {
            ConnectionState state = await _backend.RefreshConnectionAsync(_cts.Token).ConfigureAwait(false);
            UiDispatcher.Post(() =>
            {
                Connection.Value = state;
                if (!_landingDecided && state.Status != ConnectionStatus.Connecting)
                {
                    _landingDecided = true;
                    string? redirect = LandingLogic.ResolveRedirect(
                        initialized: true,
                        currentPage: ActivePage.Peek() == AppPage.Dashboard ? "dashboard" : "other",
                        mode: CurrentMode.Peek(),
                        status: state.Status);
                    if (redirect == "client") ActivePage.Value = AppPage.Client;
                }
                StateRev.Value++;
            });
        }
        catch (Exception ex)
        {
            ReportError($"探测客户端连接失败：{ex.Message}");
        }
    }

    private void StartBackgroundLoop()
    {
        if (_pollTimer is not null || _disposed) return;
        _pollTimer = new Timer(_ =>
        {
            if (_disposed) return;
            if (Interlocked.CompareExchange(ref _tickRunning, 1, 0) != 0) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    if (_backend is LiveBackendService live)
                    {
                        await live.BackgroundTickAsync(_cts.Token).ConfigureAwait(false);
                    }
                    long nowMs = Environment.TickCount64;
                    long prevCheck = Interlocked.Read(ref _lastPrivacyCheckMs);
                    if (nowMs - prevCheck >= 10_000 && Interlocked.CompareExchange(ref _lastPrivacyCheckMs, nowMs, prevCheck) == prevCheck)
                    {
                        await RefreshPrivacyActiveAsync().ConfigureAwait(false);
                    }
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref _tickRunning, 0);
                }
            });
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(500));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _pollTimer?.Dispose();
        _pollTimer = null;
        AppThemeController.ThemeChanged -= OnThemeChanged;
        AppHost.HostAttached -= OnHostAttached;
        DetachBackendEvents(_backend);
        _backend.Dispose();
        Tray.Dispose();
        Database.Dispose();
        _cts.Dispose();
    }
}

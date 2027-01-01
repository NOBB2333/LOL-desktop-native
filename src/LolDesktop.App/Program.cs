using AwA.Arc;
using AwAUI.Desktop;
using AwAUI.Platform;
using AwAUI.UI;
using LolDesktop.App.Shell;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Storage;

namespace LolDesktop.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        NativeSqliteBootstrap.Initialize();

        // Load saved appearance preference early for flicker-free startup
        string palette = "mint";
        string colorMode = "light";
        bool compact = false;
        try
        {
            string dbPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                DomainConstants.DataDirName,
                "lol-desktop.sqlite3");
            if (File.Exists(dbPath))
            {
                using var db = new LolDatabase(dbPath);
                AppConfig cfg = db.LoadConfig();
                palette = cfg.Appearance.Theme;
                colorMode = cfg.Appearance.ColorMode;
                compact = cfg.Appearance.Compact;
            }
        }
        catch { }

        AwAppBuilder builder = AwAppBuilder.Create()
            .UseGpuRenderer()
            .UseAppId(DomainConstants.AppId)
            .UseArcTheme(t => AppThemeController.ConfigureStartup(t, palette, colorMode, compact))
            .ConfigureHost((host, _) =>
            {
                UiDispatcher.Attach(host.Dispatcher);
                AppHost.Attach(host);
            });
#if DEBUG
        builder = builder.UseDevToolsPanel();
#endif
        return builder.Run<LolDesktopApp>(args);
    }
}

public sealed class LolDesktopApp : Application
{
    private AppState? _state;

    public override void Initialize()
    {
        ArcTheme.Register();
        ArcControls.Register();
        _state = new AppState();
    }

    protected override void ConfigureMainWindow(WindowOptions options)
    {
        options.Title = $"{DomainConstants.AppName} · AwAUI";
        options.Size = new AwAUI.Size(1520, 900);
        options.MinWidth = 1040;
        options.MinHeight = 680;
        options.Icon = AppIconHelper.AppBitmap;
        options.AppId = DomainConstants.AppId;
        if (OperatingSystem.IsWindows())
        {
            options.Decorations = WindowDecorations.ExtendClientArea;
            options.CornerPreference = WindowCornerPreference.Round;
        }
    }

    protected override Node CreateMainView()
    {
        AppState state = _state!;
        AppConfig cfg = state.Config;
        AppThemeController.Apply(cfg.Appearance.Theme, cfg.Appearance.ColorMode, cfg.Appearance.Compact);
        state.AttachPlatformIfReady();
        return new AppShell { State = state };
    }

    public override void OnExit(int exitCode)
    {
        _state?.Dispose();
        _state = null;
        base.OnExit(exitCode);
    }
}

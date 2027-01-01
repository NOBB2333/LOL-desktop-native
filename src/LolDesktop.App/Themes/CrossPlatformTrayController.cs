using AwAUI.Platform;
using AwAUI.UI;

namespace LolDesktop.App.Shell;

public sealed class CrossPlatformTrayController : IDisposable
{
    private readonly Action _onShowWindow;
    private readonly Action _onOpenLive;
    private readonly Action _onQuit;
    private TrayIcon? _trayIcon;
    private NativeMenu? _menu;
    private bool _disposed;

    public CrossPlatformTrayController(Action onShowWindow, Action onOpenLive, Action onQuit)
    {
        _onShowWindow = onShowWindow;
        _onOpenLive = onOpenLive;
        _onQuit = onQuit;
    }

    public void AttachPlatform(UIHost host)
    {
        if (_disposed || _trayIcon is not null) return;
        if (host.Platform?.Tray is not { IsSupported: true } trayProvider) return;

        try
        {
            var menu = new NativeMenu();
            menu.Items.Add(new NativeMenuItem("打开桌上英雄联盟", () => UiDispatcher.Post(_onShowWindow)));
            menu.Items.Add(new NativeMenuItem("打开对局速看", () => UiDispatcher.Post(_onOpenLive)));
            menu.Items.Add(NativeMenuItem.Separator());
            menu.Items.Add(new NativeMenuItem("退出", () => UiDispatcher.Post(_onQuit)));

            TrayIcon icon = trayProvider.Create();
            if (AppIconHelper.AppBitmap is { } bmp) icon.Icon = bmp;
            icon.ToolTip = "桌上英雄联盟";
            icon.Menu = menu;
            icon.ClickBehavior = OperatingSystem.IsMacOS()
                ? TrayIconClickBehavior.ClickOpensMenu
                : TrayIconClickBehavior.ClickOpensActionRightClickOpensMenu;
            icon.Clicked += () => UiDispatcher.Post(_onShowWindow);
            icon.DoubleClicked += () => UiDispatcher.Post(_onShowWindow);
            icon.IsVisible = true;

            _menu = menu;
            _trayIcon = icon;
        }
        catch { }
    }

    public void UpdateToolTip(string text)
    {
        if (_trayIcon is null || _disposed) return;
        UiDispatcher.Post(() =>
        {
            try { if (_trayIcon is not null) _trayIcon.ToolTip = text; } catch { }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _trayIcon?.Dispose(); } catch { }
        _trayIcon = null;
        _menu = null;
    }
}

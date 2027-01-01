using LolDesktop.Core.Domain;
#if LOLDESKTOP_WINDOWS
using LolDesktop.Platform.Windows;
#endif

namespace LolDesktop.Platform.Common;

public sealed record ProcessProbeInfo(
    int Port,
    string Password,
    int? RiotPort,
    string? RiotAuthToken,
    string? PlatformId,
    string? InstallDir);

public interface IProcessLockfileProbe
{
    ProcessProbeInfo? ProbeLeagueClient();
}

public interface IInputSender
{
    Task<(bool Ok, string? Error)> SendLinesAsync(
        IReadOnlyList<string> lines,
        int intervalMs,
        CancellationToken ct = default);
}

public interface IGlobalHotkeyService : IDisposable
{
    void SetBindings(IReadOnlyList<(string Id, string Key)> bindings);
    void SetCaptureMode(bool active);
    void BeginSend(string id);
    void EndSend();
    IReadOnlyList<string> DrainEvents();
    event Action<string>? HotkeyTriggered;
}

public interface IClientLauncher
{
    IReadOnlyList<ClientLaunchEntry> DiscoverInstallations();
    ClientLaunchResult Launch(string? id);
}

public static class PlatformFactory
{
    public static IProcessLockfileProbe CreateProcessProbe()
    {
#if LOLDESKTOP_WINDOWS
        if (OperatingSystem.IsWindows())
            return new Win32ProcessProbe();
#endif
        return NoOpProcessLockfileProbe.Instance;
    }

    public static IInputSender CreateInputSender()
    {
#if LOLDESKTOP_WINDOWS
        if (OperatingSystem.IsWindows())
            return new Win32InputSender();
#endif
        return NoOpInputSender.Instance;
    }

    public static IGlobalHotkeyService CreateGlobalHotkeyService()
    {
#if LOLDESKTOP_WINDOWS
        if (OperatingSystem.IsWindows())
            return new Win32GlobalHotkeyService();
#endif
        return NoOpGlobalHotkeyService.Instance;
    }

    public static IClientLauncher CreateClientLauncher()
    {
#if LOLDESKTOP_WINDOWS
        if (OperatingSystem.IsWindows())
            return new Win32ClientLauncher();
#endif
        return NoOpClientLauncher.Instance;
    }
}

internal sealed class NoOpProcessLockfileProbe : IProcessLockfileProbe
{
    public static readonly NoOpProcessLockfileProbe Instance = new();
    public ProcessProbeInfo? ProbeLeagueClient() => null;
}

internal sealed class NoOpInputSender : IInputSender
{
    public static readonly NoOpInputSender Instance = new();

    public Task<(bool Ok, string? Error)> SendLinesAsync(
        IReadOnlyList<string> lines,
        int intervalMs,
        CancellationToken ct = default) =>
        Task.FromResult<(bool Ok, string? Error)>((false, "UnsupportedPlatform"));
}

internal sealed class NoOpGlobalHotkeyService : IGlobalHotkeyService
{
    public static readonly NoOpGlobalHotkeyService Instance = new();

    public event Action<string>? HotkeyTriggered
    {
        add { }
        remove { }
    }

    public void SetBindings(IReadOnlyList<(string Id, string Key)> bindings) { }
    public void SetCaptureMode(bool active) { }
    public void BeginSend(string id) { }
    public void EndSend() { }
    public IReadOnlyList<string> DrainEvents() => [];
    public void Dispose() { }
}

internal sealed class NoOpClientLauncher : IClientLauncher
{
    public static readonly NoOpClientLauncher Instance = new();

    public IReadOnlyList<ClientLaunchEntry> DiscoverInstallations() => [];

    public ClientLaunchResult Launch(string? id) =>
        new(false, "当前平台不支持自动启动客户端", id ?? "", "");
}

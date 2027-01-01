using AwAUI.Threading;

namespace LolDesktop.App.Shell;

public static class UiDispatcher
{
    private static IDispatcher? s_dispatcher;

    public static void Attach(IDispatcher? dispatcher) => s_dispatcher = dispatcher;

    public static bool CheckAccess() => s_dispatcher?.CheckAccess() ?? true;

    public static void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (s_dispatcher is { } d) d.Post(action);
        else action();
    }
}

public sealed class UiTimer : IDisposable
{
    private Timer? _timer;
    private TimeSpan _interval = TimeSpan.FromMilliseconds(250);
    private int _disposed;
    private int _pending;

    public TimeSpan Interval
    {
        get => _interval;
        set
        {
            _interval = value <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(16) : value;
            if (IsEnabled) _timer?.Change(_interval, _interval);
        }
    }

    public bool IsEnabled { get; private set; }
    public event EventHandler? Tick;

    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        IsEnabled = true;
        if (_timer is null) _timer = new Timer(OnTick, null, _interval, _interval);
        else _timer.Change(_interval, _interval);
    }

    public void Stop()
    {
        IsEnabled = false;
        _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private void OnTick(object? state)
    {
        if (!IsEnabled || Volatile.Read(ref _disposed) != 0) return;
        if (Interlocked.Exchange(ref _pending, 1) != 0) return;
        UiDispatcher.Post(() =>
        {
            Interlocked.Exchange(ref _pending, 0);
            if (IsEnabled && Volatile.Read(ref _disposed) == 0)
                Tick?.Invoke(this, EventArgs.Empty);
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        IsEnabled = false;
        _timer?.Dispose();
        _timer = null;
    }
}

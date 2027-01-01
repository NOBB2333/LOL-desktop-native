namespace LolDesktop.Lcu;

/// <summary>
/// Per-origin / per-lane concurrency budget categories matching LOL-desktop-native's
/// isolated lane design so bulk icon/profile traffic never starves roster or action calls.
/// </summary>
public enum BudgetKind
{
    Lcu = 0,
    Remote = 1,
    Roster = 2,
    Action = 3,
    Events = 4,
    Profiles = 5,
    Asset = 6
}

/// <summary>Thrown when a budget lane is temporarily paused after receiving HTTP 429.</summary>
public sealed class HttpRateLimitedException : Exception
{
    public BudgetKind Budget { get; }
    public TimeSpan RetryAfter { get; }

    public HttpRateLimitedException(BudgetKind budget, TimeSpan retryAfter)
        : base($"HTTP 429 rate-limit cooldown active for {budget} ({Math.Ceiling(retryAfter.TotalMilliseconds):0} ms remaining).")
    {
        Budget = budget;
        RetryAfter = retryAfter;
    }

    public HttpRateLimitedException(BudgetKind budget, TimeSpan retryAfter, string message)
        : base(message)
    {
        Budget = budget;
        RetryAfter = retryAfter;
    }
}

/// <summary>
/// Concurrency limiter with per-lane <see cref="SemaphoreSlim"/> budgets, a decoupled
/// 30 s wait timeout, and an atomic HTTP 429 cooldown circuit breaker (default 2000 ms).
/// </summary>
public sealed class OriginBudget : IDisposable
{
    public static readonly TimeSpan DefaultWaitTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultRateLimitCooldown = TimeSpan.FromMilliseconds(2000);

    private static readonly int[] Limits = [6, 2, 1, 1, 2, 16, 8];

    private readonly SemaphoreSlim[] _semaphores;
    private readonly long[] _retryAfterMs;
    private readonly TimeSpan _waitTimeout;
    private readonly TimeSpan _rateLimitCooldown;
    private readonly Func<long> _clockMs;
    private bool _disposed;

    public OriginBudget(
        TimeSpan? waitTimeout = null,
        TimeSpan? rateLimitCooldown = null,
        Func<long>? clockMs = null)
    {
        _waitTimeout = waitTimeout ?? DefaultWaitTimeout;
        _rateLimitCooldown = rateLimitCooldown ?? DefaultRateLimitCooldown;
        _clockMs = clockMs ?? DefaultClockMs;

        _semaphores = new SemaphoreSlim[Limits.Length];
        _retryAfterMs = new long[Limits.Length];
        for (int i = 0; i < Limits.Length; i++)
            _semaphores[i] = new SemaphoreSlim(Limits[i], Limits[i]);
    }

    public TimeSpan WaitTimeout => _waitTimeout;

    public TimeSpan RateLimitCooldown => _rateLimitCooldown;

    public static int GetLimit(BudgetKind kind) => Limits[ValidateIndex(kind)];

    public bool IsCoolingDown(BudgetKind kind) => RemainingCooldownMs(kind) > 0;

    public long RemainingCooldownMs(BudgetKind kind)
    {
        int index = ValidateIndex(kind);
        long retryAt = Volatile.Read(ref _retryAfterMs[index]);
        long remaining = retryAt - _clockMs();
        return remaining > 0 ? remaining : 0;
    }

    public void RecordRateLimit(BudgetKind kind, TimeSpan? retryAfter = null)
    {
        int index = ValidateIndex(kind);
        TimeSpan duration = retryAfter is { TotalMilliseconds: > 0 } ? retryAfter.Value : _rateLimitCooldown;
        long candidate = _clockMs() + (long)Math.Ceiling(duration.TotalMilliseconds);

        while (true)
        {
            long current = Volatile.Read(ref _retryAfterMs[index]);
            if (current >= candidate) return;
            if (Interlocked.CompareExchange(ref _retryAfterMs[index], candidate, current) == current)
                return;
        }
    }

    /// <summary>
    /// Acquires a concurrency slot for <paramref name="kind"/>.
    /// Wait time is bounded independently of the caller's HTTP execution timeout.
    /// </summary>
    public async ValueTask<Lease> AcquireAsync(BudgetKind kind, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int index = ValidateIndex(kind);

        long remaining = RemainingCooldownMs(kind);
        if (remaining > 0)
            throw new HttpRateLimitedException(kind, TimeSpan.FromMilliseconds(remaining));

        SemaphoreSlim semaphore = _semaphores[index];
        bool acquired = await semaphore.WaitAsync(_waitTimeout, cancellationToken).ConfigureAwait(false);
        if (!acquired)
            throw new TimeoutException($"Timed out waiting {_waitTimeout.TotalSeconds:0.#}s for {kind} request budget.");

        remaining = RemainingCooldownMs(kind);
        if (remaining > 0)
        {
            semaphore.Release();
            throw new HttpRateLimitedException(kind, TimeSpan.FromMilliseconds(remaining));
        }

        return new Lease(semaphore);
    }

    private static long DefaultClockMs() => Environment.TickCount64;

    private static int ValidateIndex(BudgetKind kind)
    {
        int index = (int)kind;
        if ((uint)index >= (uint)Limits.Length)
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown budget kind.");
        return index;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (SemaphoreSlim semaphore in _semaphores)
            semaphore.Dispose();
    }

    /// <summary>RAII lease that releases its semaphore slot at most once.</summary>
    public sealed class Lease : IDisposable
    {
        private SemaphoreSlim? _semaphore;

        internal Lease(SemaphoreSlim semaphore)
        {
            _semaphore = semaphore;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _semaphore, null)?.Release();
        }
    }
}

using System.Diagnostics.CodeAnalysis;
using LolDesktop.Core.Domain;

namespace LolDesktop.Lcu;

/// <summary>Result of a prioritized, bounded parallel cross-region SGP server probe.</summary>
public sealed record SgpProbeResult<T>(
    string? LocatedServerId,
    T? Value,
    IReadOnlyList<RegionProbeStep> ProbedSteps,
    bool EarlyWon);

/// <summary>
/// Thread-safe bounded TTL cache with O(1) LRU eviction and zero reflection (NativeAOT-safe).
/// </summary>
public sealed class SgpTtlCache<TKey, TValue> where TKey : notnull
{
    private readonly long _defaultTtlMs;
    private readonly int _maxEntries;
    private readonly Func<long> _clockMs;
    private readonly Lock _gate = new();
    private readonly Dictionary<TKey, LinkedListNode<CacheEntry>> _map;
    private readonly LinkedList<CacheEntry> _lru = new();

    private readonly struct CacheEntry(TKey key, TValue value, long expiresAtMs)
    {
        public TKey Key { get; } = key;
        public TValue Value { get; } = value;
        public long ExpiresAtMs { get; } = expiresAtMs;
    }

    public SgpTtlCache(
        TimeSpan defaultTtl,
        int maxEntries = 256,
        IEqualityComparer<TKey>? comparer = null,
        Func<long>? clockMs = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxEntries, 0);
        _defaultTtlMs = Math.Max(1L, (long)defaultTtl.TotalMilliseconds);
        _maxEntries = maxEntries;
        _clockMs = clockMs ?? (static () => Environment.TickCount64);
        _map = new Dictionary<TKey, LinkedListNode<CacheEntry>>(comparer);
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                EvictExpiredCore(_clockMs());
                return _map.Count;
            }
        }
    }

    public bool TryGet(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        long now = _clockMs();
        lock (_gate)
        {
            if (_map.TryGetValue(key, out LinkedListNode<CacheEntry>? node))
            {
                if (now < node.Value.ExpiresAtMs)
                {
                    _lru.Remove(node);
                    _lru.AddFirst(node);
                    value = node.Value.Value;
                    return true;
                }

                _lru.Remove(node);
                _map.Remove(key);
            }
        }

        value = default!;
        return false;
    }

    public void Set(TKey key, TValue value, TimeSpan? ttlOverride = null)
    {
        long ttlMs = ttlOverride is { } t ? Math.Max(1L, (long)t.TotalMilliseconds) : _defaultTtlMs;
        long now = _clockMs();
        long expiresAt = now + ttlMs;

        lock (_gate)
        {
            if (_map.TryGetValue(key, out LinkedListNode<CacheEntry>? existing))
            {
                existing.Value = new CacheEntry(key, value, expiresAt);
                _lru.Remove(existing);
                _lru.AddFirst(existing);
                return;
            }

            if (_map.Count >= _maxEntries)
                EvictExpiredCore(now);

            while (_map.Count >= _maxEntries && _lru.Last is { } oldest)
            {
                _lru.RemoveLast();
                _map.Remove(oldest.Value.Key);
            }

            var node = new LinkedListNode<CacheEntry>(new CacheEntry(key, value, expiresAt));
            _lru.AddFirst(node);
            _map[key] = node;
        }
    }

    public void Remove(TKey key)
    {
        lock (_gate)
        {
            if (_map.Remove(key, out LinkedListNode<CacheEntry>? node))
                _lru.Remove(node);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _map.Clear();
            _lru.Clear();
        }
    }

    private void EvictExpiredCore(long nowMs)
    {
        LinkedListNode<CacheEntry>? cur = _lru.Last;
        while (cur is not null)
        {
            LinkedListNode<CacheEntry>? prev = cur.Previous;
            if (nowMs >= cur.Value.ExpiresAtMs)
            {
                _lru.Remove(cur);
                _map.Remove(cur.Value.Key);
            }
            cur = prev;
        }
    }
}

/// <summary>
/// Ref-counted in-flight request coalescer (singleflight).
/// Concurrent callers sharing a key execute the factory once; cancelling one caller does not abort
/// sibling waiters, and cancelling the last remaining waiter cancels the shared factory token.
/// </summary>
public sealed class SgpRequestCoalescer<TKey, TValue> where TKey : notnull
{
    private readonly Lock _gate = new();
    private readonly Dictionary<TKey, InFlightEntry> _inFlight;

    private sealed class InFlightEntry
    {
        public CancellationTokenSource Cts { get; } = new();
        public TaskCompletionSource<TValue> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Waiters;
        public bool Completed;
    }

    public SgpRequestCoalescer(IEqualityComparer<TKey>? comparer = null)
    {
        _inFlight = new Dictionary<TKey, InFlightEntry>(comparer);
    }

    public int InFlightCount
    {
        get
        {
            lock (_gate) return _inFlight.Count;
        }
    }

    public async Task<TValue> RunAsync(
        TKey key,
        Func<CancellationToken, Task<TValue>> factory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(factory);
        cancellationToken.ThrowIfCancellationRequested();

        InFlightEntry entry;
        bool isLeader;
        lock (_gate)
        {
            if (_inFlight.TryGetValue(key, out InFlightEntry? existing) && !existing.Completed)
            {
                entry = existing;
                entry.Waiters++;
                isLeader = false;
            }
            else
            {
                entry = new InFlightEntry { Waiters = 1 };
                _inFlight[key] = entry;
                isLeader = true;
            }
        }

        if (isLeader)
            _ = ExecuteLeaderAsync(key, entry, factory);

        try
        {
            return await entry.Tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseWaiter(key, entry);
        }
    }

    private async Task ExecuteLeaderAsync(
        TKey key,
        InFlightEntry entry,
        Func<CancellationToken, Task<TValue>> factory)
    {
        TValue result = default!;
        Exception? failure = null;
        bool canceled = false;

        try
        {
            result = await factory(entry.Cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException oce)
        {
            canceled = true;
            failure = oce;
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            lock (_gate)
            {
                entry.Completed = true;
                if (_inFlight.TryGetValue(key, out InFlightEntry? current) && ReferenceEquals(current, entry))
                    _inFlight.Remove(key);
            }
        }

        if (canceled)
            entry.Tcs.TrySetCanceled(failure is OperationCanceledException o ? o.CancellationToken : entry.Cts.Token);
        else if (failure is not null)
            entry.Tcs.TrySetException(failure);
        else
            entry.Tcs.TrySetResult(result);

        entry.Cts.Dispose();
    }

    private void ReleaseWaiter(TKey key, InFlightEntry entry)
    {
        lock (_gate)
        {
            entry.Waiters--;
            if (entry.Waiters == 0 && !entry.Completed)
            {
                if (_inFlight.TryGetValue(key, out InFlightEntry? current) && ReferenceEquals(current, entry))
                    _inFlight.Remove(key);
                try { entry.Cts.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }
    }
}

/// <summary>
/// High-performance SGP concurrency, caching, and cross-region early-win probing helpers.
/// </summary>
public static class SgpClient
{
    public const int DefaultMaxProbeConcurrency = 4;
    public const int DefaultMaxHydrateConcurrency = 6;
    public static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromMilliseconds(2500);
    public static readonly TimeSpan DefaultHotCacheTtl = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultHistoryPageCacheTtl = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultLocatedServerTtl = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Probes candidate SGP servers by checking the priority server (index 0) first for the fast path,
    /// then fanning out remaining servers in parallel up to <paramref name="maxConcurrency"/> with a
    /// per-probe timeout and early-win cancellation the instant any server returns <c>Found == true</c>.
    /// </summary>
    public static async Task<SgpProbeResult<T>> ProbeServersAsync<T>(
        IReadOnlyList<string> orderedServerIds,
        Func<string, CancellationToken, Task<(bool Found, T? Value)>> probeFunc,
        int maxConcurrency = DefaultMaxProbeConcurrency,
        TimeSpan? perProbeTimeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(orderedServerIds);
        ArgumentNullException.ThrowIfNull(probeFunc);
        cancellationToken.ThrowIfCancellationRequested();

        if (orderedServerIds.Count == 0)
            return new SgpProbeResult<T>(null, default, [], EarlyWon: false);

        // Deduplicate while preserving priority order.
        var unique = new List<string>(orderedServerIds.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < orderedServerIds.Count; i++)
        {
            string candidate = orderedServerIds[i];
            if (!string.IsNullOrWhiteSpace(candidate) && seen.Add(candidate))
                unique.Add(candidate);
        }

        if (unique.Count == 0)
            return new SgpProbeResult<T>(null, default, [], EarlyWon: false);

        TimeSpan probeTimeout = perProbeTimeout is { } t && t > TimeSpan.Zero ? t : DefaultProbeTimeout;

        // Fast path: probe the priority server (cached located server or current region) alone first.
        string firstServer = unique[0];
        bool firstFound = false;
        T? firstValue = default;
        using (var firstCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            firstCts.CancelAfter(probeTimeout);
            try
            {
                (firstFound, firstValue) = await probeFunc(firstServer, firstCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                firstFound = false;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                firstFound = false;
            }
        }

        if (firstFound)
        {
            return new SgpProbeResult<T>(
                firstServer,
                firstValue,
                [new RegionProbeStep(firstServer, true)],
                EarlyWon: false);
        }

        if (unique.Count == 1)
        {
            return new SgpProbeResult<T>(
                null,
                default,
                [new RegionProbeStep(firstServer, false)],
                EarlyWon: false);
        }

        // Parallel bounded fan-out across remaining servers with early-win cancellation.
        var states = new bool?[unique.Count];
        states[0] = false;
        int concurrency = Math.Clamp(maxConcurrency, 1, unique.Count - 1);
        using var winCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var gate = new SemaphoreSlim(concurrency, concurrency);
        var winGate = new Lock();
        string? located = null;
        T? winningValue = default;
        bool earlyWon = false;

        var tasks = new Task[unique.Count - 1];
        for (int i = 1; i < unique.Count; i++)
        {
            int idx = i;
            string serverId = unique[idx];
            tasks[i - 1] = ProbeCandidateAsync(idx, serverId);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        async Task ProbeCandidateAsync(int idx, string serverId)
        {
            bool acquired = false;
            try
            {
                await gate.WaitAsync(winCts.Token).ConfigureAwait(false);
                acquired = true;
                if (winCts.IsCancellationRequested)
                    return;

                // Start per-probe timeout AFTER acquiring semaphore slot so queued probes never expire early.
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(winCts.Token);
                probeCts.CancelAfter(probeTimeout);
                (bool found, T? value) = await probeFunc(serverId, probeCts.Token).ConfigureAwait(false);

                if (found)
                {
                    bool cancelOthers = false;
                    lock (winGate)
                    {
                        if (located is null)
                        {
                            located = serverId;
                            winningValue = value;
                            states[idx] = true;
                            earlyWon = true;
                            cancelOthers = true;
                        }
                    }

                    if (cancelOthers)
                    {
                        try { winCts.Cancel(); }
                        catch (ObjectDisposedException) { }
                    }
                }
                else
                {
                    states[idx] = false;
                }
            }
            catch (OperationCanceledException)
            {
                // Either caller canceled, another probe already won, or this probe timed out.
            }
            catch
            {
                states[idx] = false;
            }
            finally
            {
                if (acquired)
                    gate.Release();
            }
        }

        if (cancellationToken.IsCancellationRequested && located is null)
            throw new OperationCanceledException(cancellationToken);

        var probed = new List<RegionProbeStep>(unique.Count);
        for (int i = 0; i < unique.Count; i++)
        {
            if (states[i] is { } foundState)
                probed.Add(new RegionProbeStep(unique[i], foundState));
        }

        return new SgpProbeResult<T>(located, winningValue, probed, earlyWon);
    }

    /// <summary>
    /// Executes <paramref name="worker"/> over <paramref name="items"/> with bounded concurrency,
    /// preserving input order.
    /// </summary>
    public static async Task<TResult[]> RunBoundedAsync<TItem, TResult>(
        IReadOnlyList<TItem> items,
        int maxConcurrency,
        Func<TItem, CancellationToken, Task<TResult>> worker,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(worker);
        cancellationToken.ThrowIfCancellationRequested();

        if (items.Count == 0)
            return [];

        var results = new TResult[items.Count];
        int concurrency = Math.Clamp(maxConcurrency, 1, items.Count);
        using var gate = new SemaphoreSlim(concurrency, concurrency);

        var tasks = new Task[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            int idx = i;
            TItem item = items[idx];
            tasks[idx] = ExecuteBoundedAsync(item, idx, results, gate, worker, cancellationToken);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return results;
    }

    private static async Task ExecuteBoundedAsync<TItem, TResult>(
        TItem item,
        int idx,
        TResult[] results,
        SemaphoreSlim gate,
        Func<TItem, CancellationToken, Task<TResult>> worker,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            results[idx] = await worker(item, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }
}

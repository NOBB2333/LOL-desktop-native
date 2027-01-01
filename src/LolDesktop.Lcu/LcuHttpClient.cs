using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Text;
using LolDesktop.Core.Domain;

namespace LolDesktop.Lcu;

/// <summary>Structured error raised for LCU, Riot Client, Live Client Data, SGP, and public HTTPS failures.</summary>
public sealed class LcuHttpException : Exception
{
    public HttpStatusCode? StatusCode { get; }
    public string? ResponseBody { get; }
    public TimeSpan? RetryAfter { get; }
    public bool IsNotConfigured { get; }
    public bool IsTimeout { get; }
    public bool IsRateLimited => StatusCode == HttpStatusCode.TooManyRequests;
    public bool IsSummonerNotFound => LcuHttpClient.IsSummonerNotFound(StatusCode, ResponseBody);

    public LcuHttpException(
        string message,
        HttpStatusCode? statusCode = null,
        string? responseBody = null,
        TimeSpan? retryAfter = null,
        bool isNotConfigured = false,
        bool isTimeout = false,
        Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        ResponseBody = responseBody;
        RetryAfter = retryAfter;
        IsNotConfigured = isNotConfigured;
        IsTimeout = isTimeout;
    }
}

/// <summary>
/// Pooled HTTP transport managing 3 persistent <see cref="SocketsHttpHandler"/> pipelines:
/// 1) Loopback LCU + Riot Client helper (keep-alive, loopback-only self-signed TLS bypass, 8 MiB cap),
/// 2) Live Client Data (<c>https://127.0.0.1:2999</c>, loopback-only TLS bypass, 900 ms default timeout, 8 MiB cap),
/// 3) Public HTTPS / Bearer SGP (strict TLS verification, 16 MiB Bearer cap / 8 MiB public cap).
/// </summary>
public sealed class LcuHttpClient : IDisposable
{
    public const int DefaultResponseCapBytes = 8 * 1024 * 1024;
    public const int BearerResponseCapBytes = 16 * 1024 * 1024;
    public const int RecentFailureCapacity = 32;
    public const int MaxFailureSummaryLength = 200;
    public const string SgpUserAgent = "LeagueOfLegendsClient/15.0.0.0 (rcp-be-lol-match-history)";
    public const string PublicUserAgent = $"lol-desktop-awaui/{DomainConstants.AppVersion}";
    public const string LiveClientBaseUrl = "https://127.0.0.1:2999";
    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(6);
    public static readonly TimeSpan DefaultLiveClientTimeout = TimeSpan.FromMilliseconds(900);

    private static readonly MediaTypeHeaderValue ApplicationJsonMediaType = new("application/json");
    private static readonly TimeSpan PooledLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PooledIdleTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MaxRetryAfterHeader = TimeSpan.FromSeconds(30);
    private const int PreviewMaxBytes = 1024;

    private sealed record AuthSnapshot(
        LockfileCredentials Credentials,
        Uri LcuBaseUri,
        AuthenticationHeaderValue LcuAuthHeader,
        Uri? RiotBaseUri,
        AuthenticationHeaderValue? RiotAuthHeader);

    private readonly OriginBudget _budget;
    private readonly bool _ownsBudget;
    private readonly HttpClient _loopbackClient;
    private readonly HttpClient _liveClient;
    private readonly HttpClient _publicClient;
    private long _defaultTimeoutTicks;
    private readonly TimeSpan _liveClientTimeout;
    private readonly Lock _failureLock = new();
    private readonly FailedRequestEntry[] _recentFailures = new FailedRequestEntry[RecentFailureCapacity];
    private int _failureHead;
    private int _failureCount;
    private AuthSnapshot? _auth;
    private bool _disposed;

    public LcuHttpClient(
        OriginBudget? budget = null,
        TimeSpan? defaultTimeout = null,
        TimeSpan? liveClientTimeout = null,
        HttpMessageHandler? loopbackHandler = null,
        HttpMessageHandler? liveClientHandler = null,
        HttpMessageHandler? publicHandler = null)
    {
        _ownsBudget = budget is null;
        _budget = budget ?? new OriginBudget();
        TimeSpan initialTimeout = defaultTimeout ?? DefaultRequestTimeout;
        if (initialTimeout <= TimeSpan.Zero && initialTimeout != Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(defaultTimeout), initialTimeout, "Default timeout must be positive.");
        _defaultTimeoutTicks = initialTimeout.Ticks;
        _liveClientTimeout = liveClientTimeout ?? DefaultLiveClientTimeout;

        _loopbackClient = new HttpClient(
            loopbackHandler ?? CreateLoopbackHandler(maxConnectionsPerServer: 32),
            disposeHandler: loopbackHandler is null)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        _liveClient = new HttpClient(
            liveClientHandler ?? CreateLoopbackHandler(maxConnectionsPerServer: 4),
            disposeHandler: liveClientHandler is null)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        _publicClient = new HttpClient(
            publicHandler ?? CreatePublicHandler(maxConnectionsPerServer: 16),
            disposeHandler: publicHandler is null)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public OriginBudget Budget => _budget;

    public LockfileCredentials? Credentials => Volatile.Read(ref _auth)?.Credentials;

    public bool HasCredentials => Volatile.Read(ref _auth) is not null;

    public bool HasRiotClientCredentials => Volatile.Read(ref _auth)?.RiotBaseUri is not null;

    public TimeSpan DefaultTimeout => TimeSpan.FromTicks(Interlocked.Read(ref _defaultTimeoutTicks));

    /// <summary>Updates the default per-request timeout atomically for subsequent requests.</summary>
    public void SetDefaultTimeout(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "Timeout must be positive.");
        Interlocked.Exchange(ref _defaultTimeoutTicks, timeout.Ticks);
    }

    /// <summary>Returns recent non-2xx / timeout diagnostic entries ordered newest-first.</summary>
    public IReadOnlyList<FailedRequestEntry> GetRecentFailures()
    {
        lock (_failureLock)
        {
            if (_failureCount == 0)
                return [];

            var snapshot = new FailedRequestEntry[_failureCount];
            for (int i = 0; i < _failureCount; i++)
            {
                int index = (_failureHead - 1 - i + RecentFailureCapacity) % RecentFailureCapacity;
                snapshot[i] = _recentFailures[index];
            }

            return snapshot;
        }
    }

    /// <summary>Clears all entries from the diagnostic failed-request ring buffer.</summary>
    public void ClearRecentFailures()
    {
        lock (_failureLock)
        {
            _failureHead = 0;
            _failureCount = 0;
            Array.Clear(_recentFailures);
        }
    }

    /// <summary>Returns true when an HTTP 404 body indicates a missing summoner so callers avoid retrying into HTTP 429.</summary>
    public static bool IsSummonerNotFound(HttpStatusCode? status, string? body)
    {
        if (status != HttpStatusCode.NotFound || string.IsNullOrEmpty(body))
            return false;

        return body.Contains("SummonerNotFound", StringComparison.OrdinalIgnoreCase) ||
               body.Contains("SUMMONER_NOT_FOUND", StringComparison.OrdinalIgnoreCase);
    }

    public void SetCredentials(LockfileCredentials? credentials)
    {
        if (credentials is null)
        {
            Volatile.Write(ref _auth, null);
            return;
        }

        string protocol = string.Equals(credentials.Protocol, "http", StringComparison.OrdinalIgnoreCase)
            ? "http"
            : "https";
        var lcuBaseUri = new Uri($"{protocol}://127.0.0.1:{credentials.Port}/");
        var lcuAuth = CreateBasicAuth(credentials.Password);

        Uri? riotBaseUri = null;
        AuthenticationHeaderValue? riotAuth = null;
        if (int.TryParse(credentials.RiotClientPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out int riotPort) &&
            riotPort is > 0 and <= 65535 &&
            !string.IsNullOrWhiteSpace(credentials.RiotClientAuthToken))
        {
            riotBaseUri = new Uri($"https://127.0.0.1:{riotPort}/");
            riotAuth = CreateBasicAuth(credentials.RiotClientAuthToken);
        }

        Volatile.Write(ref _auth, new AuthSnapshot(credentials, lcuBaseUri, lcuAuth, riotBaseUri, riotAuth));
    }

    public Task<string> GetJsonAsync(
        string path,
        BudgetKind budget = BudgetKind.Lcu,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        SendLcuStringAsync(HttpMethod.Get, path, null, budget, timeout, cancellationToken);

    /// <summary>Issues a single-attempt GET request with no retries (used for summoner lookups where 404 must not burn budget).</summary>
    public Task<string> GetJsonNoRetryAsync(
        string path,
        BudgetKind budget = BudgetKind.Lcu,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        SendLcuStringAsync(HttpMethod.Get, path, null, budget, timeout, cancellationToken);

    public Task<string> PostJsonAsync(
        string path,
        string? jsonBody = null,
        BudgetKind budget = BudgetKind.Lcu,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        SendLcuStringAsync(HttpMethod.Post, path, jsonBody, budget, timeout, cancellationToken);

    public Task<string> PutJsonAsync(
        string path,
        string? jsonBody = null,
        BudgetKind budget = BudgetKind.Lcu,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        SendLcuStringAsync(HttpMethod.Put, path, jsonBody, budget, timeout, cancellationToken);

    public Task<string> PatchJsonAsync(
        string path,
        string? jsonBody = null,
        BudgetKind budget = BudgetKind.Lcu,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        SendLcuStringAsync(HttpMethod.Patch, path, jsonBody, budget, timeout, cancellationToken);

    public Task<string> DeleteAsync(
        string path,
        BudgetKind budget = BudgetKind.Lcu,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        SendLcuStringAsync(HttpMethod.Delete, path, null, budget, timeout, cancellationToken);

    public async Task<byte[]> GetBytesAsync(
        string path,
        BudgetKind budget = BudgetKind.Asset,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        AuthSnapshot auth = RequireLcuAuth();
        Uri target = BuildLoopbackUri(auth.LcuBaseUri, path);
        using var request = new HttpRequestMessage(HttpMethod.Get, target);
        request.Headers.Authorization = auth.LcuAuthHeader;
        return await SendForBytesAsync(_loopbackClient, request, budget, timeout ?? DefaultTimeout, DefaultResponseCapBytes, cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<string> GetRiotClientJsonAsync(
        string path,
        BudgetKind budget = BudgetKind.Lcu,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        SendRiotClientStringAsync(HttpMethod.Get, path, null, budget, timeout, cancellationToken);

    public Task<string> PostRiotClientJsonAsync(
        string path,
        string? jsonBody = null,
        BudgetKind budget = BudgetKind.Lcu,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        SendRiotClientStringAsync(HttpMethod.Post, path, jsonBody, budget, timeout, cancellationToken);

    public Task<string> GetBearerUrlAsync(
        string url,
        string bearerToken,
        BudgetKind budget = BudgetKind.Remote,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        SendBearerStringAsync(HttpMethod.Get, url, bearerToken, null, budget, timeout, cancellationToken);

    public Task<string> PostBearerUrlAsync(
        string url,
        string bearerToken,
        string jsonBody,
        BudgetKind budget = BudgetKind.Remote,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jsonBody);
        return SendBearerStringAsync(HttpMethod.Post, url, bearerToken, jsonBody, budget, timeout, cancellationToken);
    }

    public async Task<string> GetPublicUrlAsync(
        string url,
        BudgetKind budget = BudgetKind.Remote,
        TimeSpan? timeout = null,
        IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken cancellationToken = default)
    {
        Uri uri = ValidateHttpsUri(url);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation("User-Agent", PublicUserAgent);
        if (headers is not null)
        {
            foreach ((string name, string value) in headers)
                request.Headers.TryAddWithoutValidation(name, value);
        }

        return await SendForStringAsync(_publicClient, request, budget, timeout ?? DefaultTimeout, DefaultResponseCapBytes, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<string> GetLiveClientDataAsync(
        string path = "/liveclientdata/allgamedata",
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        Uri target = BuildLoopbackUri(new Uri(LiveClientBaseUrl + "/"), path);
        using var request = new HttpRequestMessage(HttpMethod.Get, target);
        return await SendForStringAsync(_liveClient, request, BudgetKind.Events, timeout ?? _liveClientTimeout, DefaultResponseCapBytes, cancellationToken)
            .ConfigureAwait(false);
    }

    public static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        string trimmed = host.Trim();
        return string.Equals(trimmed, "127.0.0.1", StringComparison.Ordinal) ||
               string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "::1", StringComparison.Ordinal);
    }

    private async Task<string> SendLcuStringAsync(
        HttpMethod method,
        string path,
        string? jsonBody,
        BudgetKind budget,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        AuthSnapshot auth = RequireLcuAuth();
        Uri target = BuildLoopbackUri(auth.LcuBaseUri, path);
        using var request = CreateJsonRequest(method, target, jsonBody);
        request.Headers.Authorization = auth.LcuAuthHeader;
        return await SendForStringAsync(_loopbackClient, request, budget, timeout ?? DefaultTimeout, DefaultResponseCapBytes, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<string> SendRiotClientStringAsync(
        HttpMethod method,
        string path,
        string? jsonBody,
        BudgetKind budget,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        AuthSnapshot auth = RequireLcuAuth();
        if (auth.RiotBaseUri is null || auth.RiotAuthHeader is null)
            throw new LcuHttpException("Riot Client credentials are not available.", isNotConfigured: true);

        Uri target = BuildLoopbackUri(auth.RiotBaseUri, path);
        using var request = CreateJsonRequest(method, target, jsonBody);
        request.Headers.Authorization = auth.RiotAuthHeader;
        return await SendForStringAsync(_loopbackClient, request, budget, timeout ?? DefaultTimeout, DefaultResponseCapBytes, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<string> SendBearerStringAsync(
        HttpMethod method,
        string url,
        string bearerToken,
        string? jsonBody,
        BudgetKind budget,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(bearerToken))
            throw new ArgumentException("Bearer token must not be empty.", nameof(bearerToken));

        Uri uri = ValidateHttpsUri(url);
        using var request = CreateJsonRequest(method, uri, jsonBody);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken.Trim());
        request.Headers.TryAddWithoutValidation("User-Agent", SgpUserAgent);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        return await SendForStringAsync(_publicClient, request, budget, timeout ?? DefaultTimeout, BearerResponseCapBytes, cancellationToken)
            .ConfigureAwait(false);
    }

    private Task<string> SendForStringAsync(
        HttpClient client,
        HttpRequestMessage request,
        BudgetKind budget,
        TimeSpan requestTimeout,
        int maxBytes,
        CancellationToken cancellationToken) =>
        SendCoreAsync(client, request, budget, requestTimeout, maxBytes, static (content, cap, token) => ReadWithCapAsStringAsync(content, cap, token), "", cancellationToken);

    private Task<byte[]> SendForBytesAsync(
        HttpClient client,
        HttpRequestMessage request,
        BudgetKind budget,
        TimeSpan requestTimeout,
        int maxBytes,
        CancellationToken cancellationToken) =>
        SendCoreAsync(client, request, budget, requestTimeout, maxBytes, static (content, cap, token) => ReadWithCapAsync(content, cap, token), [], cancellationToken);

    private async Task<T> SendCoreAsync<T>(
        HttpClient client,
        HttpRequestMessage request,
        BudgetKind budget,
        TimeSpan requestTimeout,
        int maxBytes,
        Func<HttpContent, int, CancellationToken, Task<T>> reader,
        T emptyValue,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Acquire budget FIRST under the decoupled 30s wait timeout so queueing never steals request timeout.
        using OriginBudget.Lease lease = await _budget.AcquireAsync(budget, cancellationToken).ConfigureAwait(false);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(requestTimeout);

        try
        {
            using HttpResponseMessage response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                TimeSpan retryAfter = ResolveRetryAfter(response.Headers.RetryAfter);
                _budget.RecordRateLimit(budget, retryAfter);
                string errBody = await ReadPreviewAsync(response.Content, timeoutCts.Token).ConfigureAwait(false);
                RecordFailure(
                    request.Method.Method,
                    FormatSafeTarget(request.RequestUri),
                    (int)HttpStatusCode.TooManyRequests,
                    FormatFailureSummary("Too Many Requests", errBody));
                throw new LcuHttpException(
                    $"HTTP 429 Too Many Requests for {request.Method} {FormatSafeTarget(request.RequestUri)}.",
                    HttpStatusCode.TooManyRequests,
                    errBody,
                    retryAfter);
            }

            if (!response.IsSuccessStatusCode)
            {
                string errBody = await ReadPreviewAsync(response.Content, timeoutCts.Token).ConfigureAwait(false);
                bool isExpectedLiveClientNotFound =
                    ReferenceEquals(client, _liveClient) && response.StatusCode == HttpStatusCode.NotFound;
                if (!isExpectedLiveClientNotFound)
                {
                    RecordFailure(
                        request.Method.Method,
                        FormatSafeTarget(request.RequestUri),
                        (int)response.StatusCode,
                        FormatFailureSummary(response.ReasonPhrase, errBody));
                }

                throw new LcuHttpException(
                    $"HTTP {(int)response.StatusCode} {response.ReasonPhrase} for {request.Method} {FormatSafeTarget(request.RequestUri)}.",
                    response.StatusCode,
                    errBody);
            }

            if (response.StatusCode == HttpStatusCode.NoContent)
                return emptyValue;

            return await reader(response.Content, maxBytes, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            if (!ReferenceEquals(client, _liveClient))
            {
                RecordFailure(
                    request.Method.Method,
                    FormatSafeTarget(request.RequestUri),
                    statusCode: 0,
                    FormatFailureSummary($"Timeout after {requestTimeout.TotalMilliseconds:0} ms", null));
            }

            throw new LcuHttpException(
                $"Request timed out after {requestTimeout.TotalMilliseconds:0} ms for {request.Method} {FormatSafeTarget(request.RequestUri)}.",
                isTimeout: true,
                innerException: ex);
        }
    }

    private AuthSnapshot RequireLcuAuth()
    {
        AuthSnapshot? auth = Volatile.Read(ref _auth);
        if (auth is null)
            throw new LcuHttpException("LCU credentials have not been configured.", isNotConfigured: true);
        return auth;
    }

    private static HttpRequestMessage CreateJsonRequest(HttpMethod method, Uri target, string? jsonBody)
    {
        var request = new HttpRequestMessage(method, target);
        if (jsonBody is not null)
        {
            var content = new StringContent(jsonBody, Encoding.UTF8);
            // Explicitly set exact "application/json" for strict SGP endpoints.
            content.Headers.ContentType = ApplicationJsonMediaType;
            request.Content = content;
        }
        else if (method == HttpMethod.Post)
        {
            var content = new StringContent("", Encoding.UTF8);
            content.Headers.ContentType = ApplicationJsonMediaType;
            request.Content = content;
        }

        return request;
    }

    private static Uri BuildLoopbackUri(Uri baseUri, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Request path must not be empty.", nameof(path));

        string trimmed = path.Trim();
        if (trimmed.Contains("://", StringComparison.Ordinal))
            throw new ArgumentException("Loopback requests must use relative paths.", nameof(path));

        string relative = trimmed.StartsWith('/') ? trimmed : "/" + trimmed;
        var combined = new Uri(baseUri, relative);
        if (!IsLoopbackHost(combined.Host))
            throw new InvalidOperationException($"Refusing loopback request to non-loopback host '{combined.Host}'.");
        return combined;
    }

    private static Uri ValidateHttpsUri(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("External requests require an absolute HTTPS URL.", nameof(url));
        }

        return uri;
    }

    private static async Task<T> ReadWithCapCoreAsync<T>(
        HttpContent content,
        int maxBytes,
        Func<MemoryStream, T> selector,
        CancellationToken cancellationToken)
    {
        long? declaredLength = content.Headers.ContentLength;
        if (declaredLength is > 0 && declaredLength.Value > maxBytes)
            throw new LcuHttpException($"Response exceeded limit of {maxBytes} bytes (Content-Length: {declaredLength.Value}).");

        await using Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        int initialCapacity = declaredLength is > 0 and <= 65536 ? (int)declaredLength.Value : 4096;
        using var ms = new MemoryStream(initialCapacity);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            int total = 0;
            while (true)
            {
                int read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
                if (total > maxBytes)
                    throw new LcuHttpException($"Response exceeded limit of {maxBytes} bytes.");
                ms.Write(buffer, 0, read);
            }

            return selector(ms);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static Task<byte[]> ReadWithCapAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken) =>
        ReadWithCapCoreAsync(content, maxBytes, static ms => ms.Length == 0 ? [] : ms.ToArray(), cancellationToken);

    private static Task<string> ReadWithCapAsStringAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken) =>
        ReadWithCapCoreAsync(
            content,
            maxBytes,
            static ms => ms.Length == 0 ? "" : Encoding.UTF8.GetString(ms.GetBuffer().AsSpan(0, (int)ms.Length)),
            cancellationToken);

    private static async Task<string> ReadPreviewAsync(HttpContent content, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(PreviewMaxBytes);
        try
        {
            await using Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            int total = 0;
            while (total < PreviewMaxBytes)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(total, PreviewMaxBytes - total), cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
            }

            return total == 0 ? "" : Encoding.UTF8.GetString(buffer.AsSpan(0, total));
        }
        catch
        {
            return "";
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private TimeSpan ResolveRetryAfter(RetryConditionHeaderValue? header)
    {
        if (header?.Delta is { TotalMilliseconds: > 0 } delta)
            return delta > MaxRetryAfterHeader ? MaxRetryAfterHeader : delta;

        if (header?.Date is { } date)
        {
            TimeSpan remaining = date - DateTimeOffset.UtcNow;
            if (remaining.TotalMilliseconds > 0)
                return remaining > MaxRetryAfterHeader ? MaxRetryAfterHeader : remaining;
        }

        return _budget.RateLimitCooldown;
    }

    private static SocketsHttpHandler CreateLoopbackHandler(int maxConnectionsPerServer)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = PooledLifetime,
            PooledConnectionIdleTimeout = PooledIdleTimeout,
            MaxConnectionsPerServer = maxConnectionsPerServer,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            UseProxy = false,
            UseCookies = false
        };
        handler.SslOptions.RemoteCertificateValidationCallback = static (sender, _, _, errors) =>
        {
            if (errors == SslPolicyErrors.None) return true;
            return sender is SslStream sslStream && IsLoopbackHost(sslStream.TargetHostName);
        };
        return handler;
    }

    private static SocketsHttpHandler CreatePublicHandler(int maxConnectionsPerServer) => new()
    {
        PooledConnectionLifetime = PooledLifetime,
        PooledConnectionIdleTimeout = PooledIdleTimeout,
        MaxConnectionsPerServer = maxConnectionsPerServer,
        AutomaticDecompression = DecompressionMethods.All,
        UseCookies = false
    };

    private static AuthenticationHeaderValue CreateBasicAuth(string password)
    {
        string raw = $"riot:{password}";
        string encoded = Convert.ToBase64String(Encoding.ASCII.GetBytes(raw));
        return new AuthenticationHeaderValue("Basic", encoded);
    }

    private void RecordFailure(string method, string endpoint, int statusCode, string summary)
    {
        var entry = new FailedRequestEntry(
            method,
            endpoint,
            statusCode,
            TruncateSummary(summary),
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        lock (_failureLock)
        {
            _recentFailures[_failureHead] = entry;
            _failureHead = (_failureHead + 1) % RecentFailureCapacity;
            if (_failureCount < RecentFailureCapacity)
                _failureCount++;
        }
    }

    private static string FormatFailureSummary(string? reasonPhrase, string? bodyPreview)
    {
        string reason = (reasonPhrase ?? "").Trim();
        string body = (bodyPreview ?? "").Trim();
        if (reason.Length == 0) return TruncateSummary(body);
        if (body.Length == 0) return TruncateSummary(reason);
        return TruncateSummary($"{reason}: {body}");
    }

    private static string TruncateSummary(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";

        var sb = new StringBuilder(Math.Min(text.Length, MaxFailureSummaryLength));
        bool pendingSpace = false;
        foreach (char ch in text.Trim())
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                if (sb.Length + 1 >= MaxFailureSummaryLength) break;
                sb.Append(' ');
                pendingSpace = false;
            }

            if (sb.Length >= MaxFailureSummaryLength) break;
            sb.Append(ch);
        }

        if (sb.Length > 0 && char.IsHighSurrogate(sb[^1]))
            sb.Length--;

        return sb.ToString();
    }

    private static string FormatSafeTarget(Uri? uri) =>
        uri is null ? "(unknown)" : $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _loopbackClient.Dispose();
        _liveClient.Dispose();
        _publicClient.Dispose();
        if (_ownsBudget)
            _budget.Dispose();
    }
}

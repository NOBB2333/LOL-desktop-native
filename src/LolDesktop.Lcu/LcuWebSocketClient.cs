using System.Buffers;
using System.Net.Security;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace LolDesktop.Lcu;

/// <summary>Decoded WAMP <c>OnJsonApiEvent</c> notification from the LCU WebSocket.</summary>
public sealed record LcuEventMessage(
    string Uri,
    string EventType,
    string DataJson,
    DateTimeOffset ReceivedAt);

/// <summary>
/// Persistent LCU WAMP WebSocket client subscribed to <c>OnJsonApiEvent</c>.
/// Publishes parsed frames into a bounded <see cref="Channel{T}"/> (capacity 256, DropOldest)
/// and reconnects with exponential backoff across transient disconnects or credential updates.
/// </summary>
public sealed class LcuWebSocketClient : IAsyncDisposable, IDisposable
{
    public const int EventChannelCapacity = 256;
    public const int MaxFrameBytes = 4 * 1024 * 1024;
    private static readonly byte[] SubscribeFrameBytes = "[5,\"OnJsonApiEvent\"]"u8.ToArray();
    private static readonly TimeSpan InitialBackoff = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(10);

    private readonly Channel<LcuEventMessage> _channel;
    private readonly Lock _lifecycleGate = new();
    private LockfileCredentials? _credentials;
    private CancellationTokenSource? _runCts;
    private CancellationTokenSource? _connectionCts;
    private Task? _loopTask;
    private volatile bool _isConnected;
    private bool _disposed;

    public LcuWebSocketClient()
    {
        _channel = Channel.CreateBounded<LcuEventMessage>(new BoundedChannelOptions(EventChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = false,
            SingleWriter = false
        });
    }

    public ChannelReader<LcuEventMessage> Events => _channel.Reader;

    public bool IsConnected => _isConnected;

    public event Action<bool>? ConnectionChanged;

    public void Start(LockfileCredentials credentials)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Volatile.Write(ref _credentials, credentials);
            if (_loopTask is { IsCompleted: false })
            {
                InterruptCurrentConnectionLocked();
                return;
            }

            _runCts?.Dispose();
            _runCts = new CancellationTokenSource();
            CancellationToken runToken = _runCts.Token;
            _loopTask = Task.Run(() => RunLoopAsync(runToken), CancellationToken.None);
        }
    }

    /// <summary>Updates credentials and immediately forces a reconnect on the active session.</summary>
    public void UpdateCredentials(LockfileCredentials? credentials)
    {
        lock (_lifecycleGate)
        {
            if (_disposed) return;
            Volatile.Write(ref _credentials, credentials);
            InterruptCurrentConnectionLocked();
        }
    }

    public async Task StopAsync()
    {
        Task? loopTask;
        CancellationTokenSource? runCts;
        lock (_lifecycleGate)
        {
            runCts = _runCts;
            _runCts = null;
            loopTask = _loopTask;
            _loopTask = null;
            InterruptCurrentConnectionLocked();
        }

        if (runCts is not null)
        {
            await runCts.CancelAsync().ConfigureAwait(false);
            runCts.Dispose();
        }

        if (loopTask is not null)
        {
            try
            {
                await loopTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        SetConnected(false);
    }

    /// <summary>Parses a WAMP event frame <c>[8, "OnJsonApiEvent", { uri, eventType, data }]</c>.</summary>
    public static LcuEventMessage? TryParseEventFrame(ReadOnlyMemory<byte> utf8Json, DateTimeOffset? receivedAt = null)
    {
        if (utf8Json.IsEmpty) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(utf8Json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() < 3)
                return null;

            if (root[0].ValueKind != JsonValueKind.Number || !root[0].TryGetInt32(out int messageType) || messageType != 8)
                return null;

            if (root[1].ValueKind != JsonValueKind.String ||
                !string.Equals(root[1].GetString(), "OnJsonApiEvent", StringComparison.Ordinal))
            {
                return null;
            }

            JsonElement payload = root[2];
            if (payload.ValueKind != JsonValueKind.Object)
                return null;

            if (!payload.TryGetProperty("uri", out JsonElement uriProp) || uriProp.ValueKind != JsonValueKind.String)
                return null;

            string? uri = uriProp.GetString();
            if (string.IsNullOrEmpty(uri)) return null;

            string eventType = payload.TryGetProperty("eventType", out JsonElement typeProp) && typeProp.ValueKind == JsonValueKind.String
                ? typeProp.GetString() ?? ""
                : "";

            string dataJson = payload.TryGetProperty("data", out JsonElement dataProp)
                ? dataProp.GetRawText()
                : "null";

            return new LcuEventMessage(uri, eventType, dataJson, receivedAt ?? DateTimeOffset.UtcNow);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task RunLoopAsync(CancellationToken runToken)
    {
        TimeSpan backoff = InitialBackoff;

        while (!runToken.IsCancellationRequested)
        {
            LockfileCredentials? creds = Volatile.Read(ref _credentials);
            if (creds is null)
            {
                SetConnected(false);
                if (!await DelayQuietlyAsync(InitialBackoff, runToken).ConfigureAwait(false))
                    break;
                continue;
            }

            CancellationTokenSource connCts;
            lock (_lifecycleGate)
            {
                if (runToken.IsCancellationRequested) break;
                _connectionCts?.Dispose();
                _connectionCts = CancellationTokenSource.CreateLinkedTokenSource(runToken);
                connCts = _connectionCts;
            }

            bool connectedThisAttempt = false;
            try
            {
                connectedThisAttempt = await ConnectAndPumpAsync(creds, connCts.Token).ConfigureAwait(false);
                if (connectedThisAttempt)
                    backoff = InitialBackoff;
            }
            catch (OperationCanceledException) when (runToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                // Credential update or deliberate reconnect; reset backoff.
                backoff = InitialBackoff;
                continue;
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or TimeoutException)
            {
                // Transient disconnect; reconnect with backoff.
            }
            finally
            {
                SetConnected(false);
            }

            if (runToken.IsCancellationRequested) break;

            int jitterMs = Random.Shared.Next(0, 200);
            TimeSpan delay = backoff + TimeSpan.FromMilliseconds(jitterMs);
            if (!await DelayQuietlyAsync(delay, runToken).ConfigureAwait(false))
                break;

            long nextMs = Math.Min((long)MaxBackoff.TotalMilliseconds, (long)(backoff.TotalMilliseconds * 2));
            backoff = TimeSpan.FromMilliseconds(nextMs);
        }

        SetConnected(false);
    }

    private async Task<bool> ConnectAndPumpAsync(LockfileCredentials creds, CancellationToken cancellationToken)
    {
        using var socket = new ClientWebSocket();
        socket.Options.UseDefaultCredentials = false;
        socket.Options.Proxy = null;
        string basic = Convert.ToBase64String(Encoding.ASCII.GetBytes($"riot:{creds.Password}"));
        socket.Options.SetRequestHeader("Authorization", $"Basic {basic}");
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        socket.Options.RemoteCertificateValidationCallback = static (sender, _, _, errors) =>
        {
            if (errors == SslPolicyErrors.None) return true;
            return sender is SslStream sslStream && LcuHttpClient.IsLoopbackHost(sslStream.TargetHostName);
        };

        var wsUri = new Uri($"wss://127.0.0.1:{creds.Port}/");
        await socket.ConnectAsync(wsUri, cancellationToken).ConfigureAwait(false);
        SetConnected(true);

        await socket.SendAsync(SubscribeFrameBytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken)
            .ConfigureAwait(false);

        byte[] chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
        var writer = new ArrayBufferWriter<byte>(16 * 1024);
        try
        {
            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                writer.ResetWrittenCount();
                bool oversize = false;
                ValueWebSocketReceiveResult result;

                do
                {
                    result = await socket.ReceiveAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return true;

                    if (writer.WrittenCount + result.Count > MaxFrameBytes)
                    {
                        oversize = true;
                    }
                    else if (result.Count > 0)
                    {
                        writer.Write(chunk.AsSpan(0, result.Count));
                    }
                }
                while (!result.EndOfMessage);

                if (oversize || result.MessageType != WebSocketMessageType.Text || writer.WrittenCount == 0)
                    continue;

                LcuEventMessage? message = TryParseEventFrame(writer.WrittenMemory);
                if (message is not null)
                    _channel.Writer.TryWrite(message);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }

        return true;
    }

    private void InterruptCurrentConnectionLocked()
    {
        if (_connectionCts is { } cts)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private void SetConnected(bool connected)
    {
        if (_isConnected == connected) return;
        _isConnected = connected;
        ConnectionChanged?.Invoke(connected);
    }

    private static async Task<bool> DelayQuietlyAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_lifecycleGate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        await StopAsync().ConfigureAwait(false);
        lock (_lifecycleGate)
        {
            _connectionCts?.Dispose();
            _connectionCts = null;
        }

        _channel.Writer.TryComplete();
    }

    public void Dispose()
    {
        lock (_lifecycleGate)
        {
            if (_disposed) return;
            _disposed = true;
            _runCts?.Cancel();
            InterruptCurrentConnectionLocked();
            _runCts?.Dispose();
            _runCts = null;
            _connectionCts?.Dispose();
            _connectionCts = null;
        }

        SetConnected(false);
        _channel.Writer.TryComplete();
    }
}

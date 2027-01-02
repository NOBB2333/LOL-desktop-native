using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LolDesktop.Core.Domain;
using LolDesktop.Core.Serialization;
using LolDesktop.Core.Storage;

namespace LolDesktop.Lcu;

/// <summary>
/// Direct BYOK HTTP client for AI post-game coaching (OpenAI / DeepSeek / Ollama / Custom SSE + Gemini).
/// Strictly NativeAOT-compatible (Utf8JsonWriter + JsonDocument + LolJsonContext only).
/// </summary>
public sealed class AiCoachClient : IDisposable
{
    public const string CacheKind = "aiCoach";
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(45);

    private readonly HttpClient _http;
    private readonly bool _ownsClient;

    public AiCoachClient(HttpMessageHandler? handler = null)
    {
        _ownsClient = handler is null;
        _http = handler is null
            ? new HttpClient(new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                UseCookies = false
            })
            {
                Timeout = Timeout.InfiniteTimeSpan
            }
            : new HttpClient(handler, disposeHandler: false)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
    }

    public static string BuildCacheKey(long gameId, string subjectPuuid, string style = "pro") =>
        $"{gameId}:{(subjectPuuid ?? "").Trim().ToLowerInvariant()}:{LolDesktop.Core.Logic.Analytics.AiCoachPromptBuilder.NormalizeStyle(style)}";

    public static AiCoachReport? GetCached(LolDatabase db, long gameId, string subjectPuuid, string style = "pro")
    {
        ArgumentNullException.ThrowIfNull(db);
        string normStyle = LolDesktop.Core.Logic.Analytics.AiCoachPromptBuilder.NormalizeStyle(style);
        string? raw = db.Get(CacheKind, BuildCacheKey(gameId, subjectPuuid, normStyle));
        if (string.IsNullOrWhiteSpace(raw) && normStyle == "gentle")
            raw = db.Get(CacheKind, $"{gameId}:{(subjectPuuid ?? "").Trim().ToLowerInvariant()}");
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            return JsonSerializer.Deserialize(raw, LolJsonContext.Default.AiCoachReport);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static void SaveCache(LolDatabase db, AiCoachReport report)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(report);
        string json = JsonSerializer.Serialize(report, LolJsonContext.Default.AiCoachReport);
        db.Put(CacheKind, BuildCacheKey(report.GameId, report.SubjectPuuid, report.Style), json);
    }

    public async Task<AiCoachReport> GenerateAsync(
        AiCoachConfig config,
        string systemPrompt,
        string userBrief,
        long gameId,
        string subjectPuuid,
        Action<string>? onDelta = null,
        CancellationToken ct = default,
        string style = "pro")
    {
        ArgumentNullException.ThrowIfNull(config);
        string provider = NormalizeProvider(config.Provider);
        string baseUrl = ResolveDefaultBaseUrl(provider, config.BaseUrl);
        string model = ResolveDefaultModel(provider, config.Model);
        string apiKey = (config.ApiKey ?? "").Trim();

        if (!string.Equals(provider, "ollama", StringComparison.OrdinalIgnoreCase) && apiKey.Length == 0)
            throw new InvalidOperationException("请先在设置中填写 API Key（本地 Ollama 无需密钥）。");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(RequestTimeout);

        try
        {
            string markdown = string.Equals(provider, "gemini", StringComparison.OrdinalIgnoreCase)
                ? await SendGeminiAsync(baseUrl, model, apiKey, systemPrompt, userBrief, onDelta, timeoutCts.Token).ConfigureAwait(false)
                : await SendOpenAiCompatibleAsync(baseUrl, model, apiKey, systemPrompt, userBrief, onDelta, timeoutCts.Token).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(markdown))
                throw new InvalidOperationException("AI 服务返回了空内容，请检查模型配置后重试。");

            return new AiCoachReport(
                gameId,
                subjectPuuid,
                provider,
                model,
                markdown.Trim(),
                DateTimeOffset.UtcNow.ToString("O"),
                userBrief.Length,
                LolDesktop.Core.Logic.Analytics.AiCoachPromptBuilder.NormalizeStyle(style));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException("AI 分析请求超时（45s），请检查网络或切换模型。");
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException($"无法连接 AI 服务：{ex.Message}", ex);
        }
    }

    private async Task<string> SendOpenAiCompatibleAsync(
        string baseUrl,
        string model,
        string apiKey,
        string systemPrompt,
        string userBrief,
        Action<string>? onDelta,
        CancellationToken ct)
    {
        Uri endpoint = ValidateAiEndpointUri(ResolveChatCompletionsUrl(baseUrl));
        string streamBody = BuildOpenAiPayload(model, systemPrompt, userBrief, stream: true);

        using var req = CreateJsonPost(endpoint, streamBody, apiKey);
        using HttpResponseMessage resp = await _http
            .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
        {
            string errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.BadRequest &&
                errBody.Contains("stream", StringComparison.OrdinalIgnoreCase))
            {
                return await SendOpenAiNonStreamAsync(endpoint, model, apiKey, systemPrompt, userBrief, onDelta, ct)
                    .ConfigureAwait(false);
            }
            throw BuildFriendlyHttpError(resp.StatusCode, errBody);
        }

        string mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
        if (mediaType.Contains("json", StringComparison.OrdinalIgnoreCase))
        {
            string rawJson = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            string full = ParseOpenAiNonStreamResponse(rawJson);
            if (full.Length > 0) onDelta?.Invoke(full);
            return full;
        }

        var sb = new StringBuilder(1024);
        await using Stream stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (true)
        {
            string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null) break;
            if (line.Length == 0) continue;

            string? delta = TryParseOpenAiSseLine(line);
            if (delta is null) continue;
            if (delta.Length == 0) break; // [DONE]

            sb.Append(delta);
            onDelta?.Invoke(delta);
        }

        return sb.ToString();
    }

    private async Task<string> SendOpenAiNonStreamAsync(
        Uri endpoint,
        string model,
        string apiKey,
        string systemPrompt,
        string userBrief,
        Action<string>? onDelta,
        CancellationToken ct)
    {
        string body = BuildOpenAiPayload(model, systemPrompt, userBrief, stream: false);
        using var req = CreateJsonPost(endpoint, body, apiKey);
        using HttpResponseMessage resp = await _http
            .SendAsync(req, HttpCompletionOption.ResponseContentRead, ct)
            .ConfigureAwait(false);

        string respBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw BuildFriendlyHttpError(resp.StatusCode, respBody);

        string text = ParseOpenAiNonStreamResponse(respBody);
        if (text.Length > 0) onDelta?.Invoke(text);
        return text;
    }

    private async Task<string> SendGeminiAsync(
        string baseUrl,
        string model,
        string apiKey,
        string systemPrompt,
        string userBrief,
        Action<string>? onDelta,
        CancellationToken ct)
    {
        Uri endpoint = ValidateAiEndpointUri(ResolveGeminiUrl(baseUrl, model, apiKey));
        string body = BuildGeminiPayload(systemPrompt, userBrief);

        using var req = CreateJsonPost(endpoint, body, apiKey: "");
        using HttpResponseMessage resp = await _http
            .SendAsync(req, HttpCompletionOption.ResponseContentRead, ct)
            .ConfigureAwait(false);

        string respBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw BuildFriendlyHttpError(resp.StatusCode, respBody);

        string text = ParseGeminiResponse(respBody);
        if (text.Length > 0) onDelta?.Invoke(text);
        return text;
    }

    internal static string ResolveChatCompletionsUrl(string baseUrl)
    {
        string trimmed = (baseUrl ?? "").Trim().TrimEnd('/');
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            return trimmed;
        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return trimmed + "/chat/completions";
        return trimmed + "/v1/chat/completions";
    }

    internal static string ResolveGeminiUrl(string baseUrl, string model, string apiKey)
    {
        string trimmed = (baseUrl ?? "").Trim().TrimEnd('/');
        if (trimmed.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^7];
        return $"{trimmed}/v1beta/models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(apiKey)}";
    }

    internal static string BuildOpenAiPayload(string model, string systemPrompt, string userBrief, bool stream)
    {
        var buffer = new ArrayBufferWriter<byte>(1024);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("model", model);
            w.WriteNumber("temperature", 0.35);
            w.WriteBoolean("stream", stream);
            w.WriteStartArray("messages");
            w.WriteStartObject();
            w.WriteString("role", "system");
            w.WriteString("content", systemPrompt);
            w.WriteEndObject();
            w.WriteStartObject();
            w.WriteString("role", "user");
            w.WriteString("content", userBrief);
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    internal static string BuildGeminiPayload(string systemPrompt, string userBrief)
    {
        var buffer = new ArrayBufferWriter<byte>(1024);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteStartObject("system_instruction");
            w.WriteStartArray("parts");
            w.WriteStartObject();
            w.WriteString("text", systemPrompt);
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteStartArray("contents");
            w.WriteStartObject();
            w.WriteString("role", "user");
            w.WriteStartArray("parts");
            w.WriteStartObject();
            w.WriteString("text", userBrief);
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteStartObject("generationConfig");
            w.WriteNumber("temperature", 0.35);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// Parses one OpenAI SSE line. Returns:
    /// - <c>null</c> if line should be skipped (comment, empty, non-data, empty delta),
    /// - <c>""</c> (empty string) when <c>data: [DONE]</c> sentinel is reached,
    /// - non-empty delta text otherwise.
    /// </summary>
    internal static string? TryParseOpenAiSseLine(string line)
    {
        string trimmed = line.Trim();
        if (!trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return null;

        string payload = trimmed[5..].Trim();
        if (payload.Length == 0) return null;
        if (string.Equals(payload, "[DONE]", StringComparison.Ordinal))
            return "";

        try
        {
            using var doc = JsonDocument.Parse(payload);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("choices", out JsonElement choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
            {
                return null;
            }

            JsonElement first = choices[0];
            if (first.TryGetProperty("delta", out JsonElement delta) &&
                delta.ValueKind == JsonValueKind.Object &&
                delta.TryGetProperty("content", out JsonElement content) &&
                content.ValueKind == JsonValueKind.String)
            {
                string text = content.GetString() ?? "";
                return text.Length > 0 ? text : null;
            }

            if (first.TryGetProperty("message", out JsonElement msg) &&
                msg.ValueKind == JsonValueKind.Object &&
                msg.TryGetProperty("content", out JsonElement msgContent) &&
                msgContent.ValueKind == JsonValueKind.String)
            {
                string text = msgContent.GetString() ?? "";
                return text.Length > 0 ? text : null;
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    internal static string ParseOpenAiNonStreamResponse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("choices", out JsonElement choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
            {
                return "";
            }

            JsonElement first = choices[0];
            if (first.TryGetProperty("message", out JsonElement msg) &&
                msg.ValueKind == JsonValueKind.Object &&
                msg.TryGetProperty("content", out JsonElement content) &&
                content.ValueKind == JsonValueKind.String)
            {
                return content.GetString() ?? "";
            }
        }
        catch (JsonException) { }
        return "";
    }

    internal static string ParseGeminiResponse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("candidates", out JsonElement candidates) ||
                candidates.ValueKind != JsonValueKind.Array ||
                candidates.GetArrayLength() == 0)
            {
                return "";
            }

            JsonElement first = candidates[0];
            if (!first.TryGetProperty("content", out JsonElement content) ||
                content.ValueKind != JsonValueKind.Object ||
                !content.TryGetProperty("parts", out JsonElement parts) ||
                parts.ValueKind != JsonValueKind.Array)
            {
                return "";
            }

            var sb = new StringBuilder();
            foreach (JsonElement part in parts.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object &&
                    part.TryGetProperty("text", out JsonElement textEl) &&
                    textEl.ValueKind == JsonValueKind.String)
                {
                    sb.Append(textEl.GetString());
                }
            }
            return sb.ToString();
        }
        catch (JsonException)
        {
            return "";
        }
    }

    private static HttpRequestMessage CreateJsonPost(Uri endpoint, string jsonBody, string apiKey)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return req;
    }

    private static Uri ValidateAiEndpointUri(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            throw new InvalidOperationException("AI 服务 BaseUrl 格式无效，请在设置中检查。");

        bool isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        bool isLoopbackHttp = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                              LcuHttpClient.IsLoopbackHost(uri.Host);
        if (!isHttps && !isLoopbackHttp)
            throw new InvalidOperationException("外部 AI 接口必须使用 HTTPS（仅本地 Ollama 允许 HTTP）。");

        return uri;
    }

    private static Exception BuildFriendlyHttpError(HttpStatusCode status, string body)
    {
        string detail = status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "API 密钥无效或无权限（HTTP 401/403），请检查设置。",
            HttpStatusCode.TooManyRequests => "AI 接口触发限流（HTTP 429），请稍后再试。",
            HttpStatusCode.NotFound => "接口地址或模型不存在（HTTP 404），请检查 BaseUrl 与模型名称。",
            _ => $"AI 接口返回错误（HTTP {(int)status}）：{Truncate(body, 160)}"
        };
        return new InvalidOperationException(detail);
    }

    private static string NormalizeProvider(string? provider) =>
        (provider ?? "").Trim().ToLowerInvariant() switch
        {
            "openai" => "openai",
            "gemini" => "gemini",
            "ollama" => "ollama",
            "custom" => "custom",
            _ => "deepseek"
        };

    private static string ResolveDefaultBaseUrl(string provider, string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();
        return provider switch
        {
            "openai" => "https://api.openai.com",
            "gemini" => "https://generativelanguage.googleapis.com",
            "ollama" => "http://127.0.0.1:11434",
            _ => "https://api.deepseek.com"
        };
    }

    private static string ResolveDefaultModel(string provider, string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();
        return provider switch
        {
            "openai" => "gpt-4o-mini",
            "gemini" => "gemini-2.5-flash",
            "ollama" => "qwen2.5:7b",
            _ => "deepseek-flash"
        };
    }

    private static string Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        string trimmed = value.Trim();
        return trimmed.Length <= maxLen ? trimmed : trimmed[..maxLen] + "…";
    }

    public void Dispose()
    {
        if (_ownsClient)
            _http.Dispose();
    }
}

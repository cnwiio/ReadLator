using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NovelTranslator.Core.Settings;

namespace NovelTranslator.Core.Llm;

public class LlmClient : ILlmClient
{
    internal static bool IsLengthTruncationException(InvalidOperationException ex)
        => string.Equals(ex.Data["FinishReason"] as string, "length", StringComparison.OrdinalIgnoreCase);

    private static InvalidOperationException CreateLengthTruncationException(string url)
    {
        var ex = new InvalidOperationException(
            $"คำแปลถูกตัดจบกลางคันเนื่องจากถึงขีดจำกัดความยาว (finish_reason: length) กรุณาเพิ่มค่า Max Tokens หรือลดขนาด Chunk ในหน้าตั้งค่า\n\n[Debug Info]\nEndpoint: {url}");
        ex.Data["FinishReason"] = "length";
        return ex;
    }
    private static readonly SocketsHttpHandler SharedHandler = CreateSharedHandler();
    private static readonly HttpClient SharedHttpClient = new(SharedHandler, disposeHandler: false)
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private const int MaxTransientRetries = 3;
    private const int MaxErrorPayloadPreviewChars = 2000;
    private static readonly ConcurrentDictionary<string, DateTimeOffset> HostRateLimitUntilUtc = new(StringComparer.OrdinalIgnoreCase);

    internal static void ClearRateLimitCooldowns() => HostRateLimitUntilUtc.Clear();

    internal static string FormatPayloadPreview(string? json)
    {
        if (string.IsNullOrEmpty(json)) return string.Empty;
        return json.Length <= MaxErrorPayloadPreviewChars
            ? json
            : $"{json.Substring(0, MaxErrorPayloadPreviewChars)}\n... [truncated, total {json.Length} chars]";
    }

    private static string GetHostKey(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Authority)
            ? uri.Authority
            : url;

    private readonly HttpClient _httpClient;
    private readonly AppSettings _settings;

    public LlmClient(AppSettings settings, HttpClient? httpClient = null)
    {
        _settings = settings;
        _httpClient = httpClient ?? SharedHttpClient;
    }

    internal HttpClient HttpClientInstance => _httpClient;
    internal Func<TimeSpan, CancellationToken, Task>? DelayAsync { get; set; }
    internal TimeSpan? StreamReadTimeoutOverride { get; set; }
    public Action<int>? OnReasoningProgress { get; set; }

    private static SocketsHttpHandler CreateSharedHandler()
    {
        return new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.All,
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
            KeepAlivePingDelay = TimeSpan.FromSeconds(30),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            EnableMultipleHttp2Connections = true,
            ConnectCallback = ConnectFastAsync
        };
    }

    private static async ValueTask<Stream> ConnectFastAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        string host = context.DnsEndPoint.Host;
        int port = context.DnsEndPoint.Port;

        // On Windows, localhost often tries ::1 first and stalls before falling back to 127.0.0.1
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                return await ConnectSocketAsync(new IPEndPoint(IPAddress.Loopback, port), cancellationToken);
            }
            catch (SocketException)
            {
                return await ConnectSocketAsync(new IPEndPoint(IPAddress.IPv6Loopback, port), cancellationToken);
            }
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(host, port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async ValueTask<Stream> ConnectSocketAsync(IPEndPoint endPoint, CancellationToken cancellationToken)
    {
        var socket = new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endPoint, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private TimeSpan GetRequestTimeout()
    {
        int timeoutSeconds = Math.Clamp(_settings.RequestTimeoutSeconds > 0 ? _settings.RequestTimeoutSeconds : 300, 10, 3600);
        return TimeSpan.FromSeconds(timeoutSeconds);
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url)
    {
        return new HttpRequestMessage(method, url)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
    }

    /// <summary>
    /// Pre-warms DNS/TCP/TLS connection pool silently (0 tokens, 0 VRAM impact).
    /// </summary>
    public async Task PrewarmConnectionAsync(CancellationToken cancellationToken = default)
    {
        string baseUrl = (_settings.BaseUrl ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(baseUrl) || !Uri.TryCreate(baseUrl, UriKind.Absolute, out _))
        {
            return;
        }

        try
        {
            string url = GetModelsUrl();
            using var request = CreateRequest(HttpMethod.Head, url);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
        }
        catch
        {
            // Silent best-effort warmup; real errors surface when the user initiates a request.
        }
    }

    private static readonly Regex VersionedEndpointSuffixRegex = new(
        @"/(?:v\d+(?:beta\d*)?|openai)(?:/openai|/v\d+(?:beta\d*)?)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal string BuildEndpointUrl(string suffix)
    {
        string baseUrl = (_settings.BaseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new InvalidOperationException("กรุณาระบุ Base URL ของผู้ให้บริการ AI ในหน้าตั้งค่าก่อนใช้งาน");
        }

        if (baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            baseUrl = baseUrl.Substring(0, baseUrl.Length - "/chat/completions".Length).TrimEnd('/');
        }
        else if (baseUrl.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
        {
            baseUrl = baseUrl.Substring(0, baseUrl.Length - "/models".Length).TrimEnd('/');
        }

        if (VersionedEndpointSuffixRegex.IsMatch(baseUrl))
        {
            return $"{baseUrl}{suffix}";
        }
        return $"{baseUrl}/v1{suffix}";
    }

    private string GetCompletionsUrl() => BuildEndpointUrl("/chat/completions");

    private string GetModelsUrl() => BuildEndpointUrl("/models");

    private void ApplyHeaders(HttpRequestMessage request)
    {
        string apiKey = AppSettings.SanitizeApiKey(_settings.ApiKey, out _, out bool hasUnsupported);
        if (hasUnsupported)
        {
            throw new InvalidOperationException(
                "API Key มีอักขระที่ไม่รองรับ (ต้องเป็นตัวอักษรภาษาอังกฤษ/ASCII ที่ถูกต้องเท่านั้น) กรุณาตรวจสอบ API Key ในหน้าตั้งค่า");
        }

        if (!string.IsNullOrEmpty(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }
    }

    public IAsyncEnumerable<string> StreamChatAsync(
        IEnumerable<ChatMessage> messages,
        float temperature,
        CancellationToken cancellationToken = default)
        => StreamChatAsync(messages, temperature, null, null, cancellationToken);

    public IAsyncEnumerable<string> StreamChatAsync(
        IEnumerable<ChatMessage> messages,
        float temperature,
        string? modelOverride,
        CancellationToken cancellationToken = default)
        => StreamChatAsync(messages, temperature, modelOverride, null, cancellationToken);

    public Dictionary<string, object> BuildRequestPayload(
        string targetModel,
        IEnumerable<ChatMessage> messages,
        float temperature,
        ReasoningEffortMode? reasoningEffortOverride = null)
    {
        var payload = new Dictionary<string, object>
        {
            ["model"] = targetModel,
            ["messages"] = messages,
            ["temperature"] = Math.Round(temperature, 2),
            ["stream"] = true
        };

        if (_settings.TopP is > 0f and < 0.999f)
        {
            payload["top_p"] = Math.Round(_settings.TopP, 2);
        }
        if (_settings.MaxTokens > 0)
        {
            payload["max_tokens"] = _settings.MaxTokens;
        }
        if (Math.Abs(_settings.FrequencyPenalty) > 0.001f)
        {
            payload["frequency_penalty"] = Math.Round(_settings.FrequencyPenalty, 2);
        }
        if (_settings.Backend == BackendType.Ollama && !string.IsNullOrWhiteSpace(_settings.OllamaKeepAlive))
        {
            payload["keep_alive"] = _settings.OllamaKeepAlive.Trim();
        }

        ReasoningEffortMode effectiveReasoning = reasoningEffortOverride ?? _settings.ReasoningEffort;
        switch (effectiveReasoning)
        {
            case ReasoningEffortMode.Off:
                payload["reasoning_effort"] = "none";
                if (_settings.Backend == BackendType.Ollama)
                {
                    payload["think"] = false;
                }
                break;
            case ReasoningEffortMode.Low:
                payload["reasoning_effort"] = "low";
                break;
            case ReasoningEffortMode.Medium:
                payload["reasoning_effort"] = "medium";
                break;
            case ReasoningEffortMode.Auto:
            default:
                break;
        }

        return payload;
    }

    public async IAsyncEnumerable<string> StreamChatAsync(
        IEnumerable<ChatMessage> messages,
        float temperature,
        string? modelOverride,
        ReasoningEffortMode? reasoningEffortOverride,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        string targetModel = !string.IsNullOrWhiteSpace(modelOverride)
            ? modelOverride.Trim()
            : (_settings.ModelName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(targetModel))
        {
            throw new InvalidOperationException("กรุณาเลือกโมเดล AI ในหน้าตั้งค่าก่อนเริ่มแปล");
        }

        string url = GetCompletionsUrl();
        var requestBody = BuildRequestPayload(targetModel, messages, temperature, reasoningEffortOverride);

        for (int streamAttempt = 0; ; streamAttempt++)
        {
            var sendResult = await SendChatWithTransientRetryAsync(url, requestBody, cancellationToken);
            using HttpResponseMessage response = sendResult.Response;
            string currentJson = sendResult.SerializedJson;

            string? mediaType = response.Content.Headers.ContentType?.MediaType;
            if (string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            {
                string fullJson = await response.Content.ReadAsStringAsync(cancellationToken);
                var parsedNonStream = ParseNonStreamingChatJson(fullJson, url, currentJson);
                if (!string.IsNullOrEmpty(parsedNonStream.Text))
                {
                    yield return parsedNonStream.Text;
                }
                if (parsedNonStream.TruncatedByLength)
                {
                    throw CreateLengthTruncationException(url);
                }
                yield break;
            }

            bool shouldRetryStream = false;
            bool yieldedAny = false;
            int reasoningChunks = 0;

            using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                TimeSpan streamIdleTimeout = StreamReadTimeoutOverride ?? GetRequestTimeout();

                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    string? line = null;
                    bool retryThisRead = false;
                    try
                    {
                        line = await ReadLineWithIdleTimeoutAsync(reader, streamIdleTimeout, url, currentJson, cancellationToken);
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                        && !yieldedAny
                        && streamAttempt < MaxTransientRetries
                        && IsRetryableStreamReadFailure(ex))
                    {
                        retryThisRead = true;
                    }

                    if (retryThisRead)
                    {
                        shouldRetryStream = true;
                        break;
                    }

                    if (line == null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    ReadOnlySpan<char> span = line.AsSpan().Trim();
                    if (span.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    {
                        ReadOnlySpan<char> dataSpan = span.Slice(5).Trim();
                        if (dataSpan.Equals("[DONE]", StringComparison.Ordinal))
                        {
                            // Drain trailing HTTP/1.1 chunked terminator so SocketsHttpHandler returns the socket to the Keep-Alive pool
                            await DrainToEofQuietlyAsync(reader, cancellationToken);
                            break;
                        }

                        JsonDocument? doc = null;
                        try
                        {
                            doc = JsonDocument.Parse(dataSpan.ToString());
                        }
                        catch (JsonException)
                        {
                            // ข้ามบรรทัด JSON ที่ผิดรูปแบบ
                            continue;
                        }

                        string? chunkText = null;
                        bool truncatedByLength = false;
                        using (doc)
                        {
                            ThrowIfJsonError(doc.RootElement, url, currentJson);

                            if (doc.RootElement.TryGetProperty("choices", out var choices) &&
                                choices.ValueKind == JsonValueKind.Array &&
                                choices.GetArrayLength() > 0)
                            {
                                var firstChoice = choices[0];
                                if (firstChoice.TryGetProperty("delta", out var delta) &&
                                    delta.ValueKind == JsonValueKind.Object)
                                {
                                    // Reasoning chunks (reasoning_content/reasoning) keep the stream alive and notify UI without polluting translated output.
                                    if ((delta.TryGetProperty("reasoning_content", out var rcProp)
                                            && rcProp.ValueKind == JsonValueKind.String
                                            && !string.IsNullOrEmpty(rcProp.GetString()))
                                        || (delta.TryGetProperty("reasoning", out var rProp)
                                            && rProp.ValueKind == JsonValueKind.String
                                            && !string.IsNullOrEmpty(rProp.GetString())))
                                    {
                                        reasoningChunks++;
                                        OnReasoningProgress?.Invoke(reasoningChunks);
                                    }
                                    if (delta.TryGetProperty("content", out var contentProp) &&
                                        contentProp.ValueKind == JsonValueKind.String)
                                    {
                                        chunkText = contentProp.GetString();
                                    }
                                }
                                else if (firstChoice.TryGetProperty("message", out var msg) &&
                                         msg.ValueKind == JsonValueKind.Object &&
                                         msg.TryGetProperty("content", out var msgContentProp) &&
                                         msgContentProp.ValueKind == JsonValueKind.String)
                                {
                                    chunkText = msgContentProp.GetString();
                                }

                                if (firstChoice.TryGetProperty("finish_reason", out var frProp) &&
                                    frProp.ValueKind == JsonValueKind.String &&
                                    string.Equals(frProp.GetString(), "length", StringComparison.OrdinalIgnoreCase))
                                {
                                    truncatedByLength = true;
                                }
                            }
                        }

                        if (!string.IsNullOrEmpty(chunkText))
                        {
                            yieldedAny = true;
                            yield return chunkText;
                        }

                        if (truncatedByLength)
                        {
                            throw CreateLengthTruncationException(url);
                        }
                    }
                }
            }

            if (shouldRetryStream)
            {
                var delayFn = DelayAsync ?? Task.Delay;
                await delayFn(TimeSpan.FromSeconds(Math.Pow(2, streamAttempt + 1)), cancellationToken);
                continue;
            }

            yield break;
        }
    }

    private static bool IsRetryableStreamReadFailure(Exception ex)
        => ex is IOException
            || ex is HttpRequestException
            || ex is TimeoutException
            || ex.Message.Contains("Stream Timeout", StringComparison.Ordinal);

    private static void ThrowIfJsonError(JsonElement root, string url, string json)
    {
        if (!root.TryGetProperty("error", out var errorProp)) return;

        string errMsg = errorProp.ValueKind == JsonValueKind.Object &&
                        errorProp.TryGetProperty("message", out var msgProp)
            ? (msgProp.GetString() ?? errorProp.ToString())
            : errorProp.ToString();
        throw new Exception($"AI Server ส่งข้อผิดพลาดระหว่างสตรีม: {errMsg}\n\n[Debug Info]\nEndpoint: {url}\nPayload:\n{FormatPayloadPreview(json)}");
    }

    private static (string? Text, bool TruncatedByLength) ParseNonStreamingChatJson(string fullJson, string url, string requestJson)
    {
        if (string.IsNullOrWhiteSpace(fullJson)) return (null, false);

        using var doc = JsonDocument.Parse(fullJson);
        ThrowIfJsonError(doc.RootElement, url, requestJson);

        string? text = null;
        bool truncated = false;
        if (doc.RootElement.TryGetProperty("choices", out var choices) &&
            choices.ValueKind == JsonValueKind.Array &&
            choices.GetArrayLength() > 0)
        {
            var firstChoice = choices[0];
            if (firstChoice.TryGetProperty("message", out var msg) &&
                msg.ValueKind == JsonValueKind.Object &&
                msg.TryGetProperty("content", out var contentProp) &&
                contentProp.ValueKind == JsonValueKind.String)
            {
                text = contentProp.GetString();
            }
            else if (firstChoice.TryGetProperty("delta", out var delta) &&
                     delta.ValueKind == JsonValueKind.Object &&
                     delta.TryGetProperty("content", out var deltaContentProp) &&
                     deltaContentProp.ValueKind == JsonValueKind.String)
            {
                text = deltaContentProp.GetString();
            }

            if (firstChoice.TryGetProperty("finish_reason", out var frProp) &&
                frProp.ValueKind == JsonValueKind.String &&
                string.Equals(frProp.GetString(), "length", StringComparison.OrdinalIgnoreCase))
            {
                truncated = true;
            }
        }

        return (text, truncated);
    }

    private static async Task<string?> ReadLineWithIdleTimeoutAsync(
        StreamReader reader,
        TimeSpan idleTimeout,
        string url,
        string json,
        CancellationToken cancellationToken)
    {
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idleCts.CancelAfter(idleTimeout);
        try
        {
            return await reader.ReadLineAsync(idleCts.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new Exception($"การเชื่อมต่อไปยัง AI หมดเวลาระหว่างรับข้อมูล (Stream Timeout)\n\n[Debug Info]\nEndpoint: {url}\nPayload:\n{FormatPayloadPreview(json)}", ex);
        }
    }

    private static bool IsTransientStatusCode(HttpStatusCode statusCode) => statusCode switch
    {
        HttpStatusCode.RequestTimeout => true,       // 408
        HttpStatusCode.TooManyRequests => true,      // 429
        HttpStatusCode.InternalServerError => true,  // 500
        HttpStatusCode.BadGateway => true,           // 502
        HttpStatusCode.ServiceUnavailable => true,   // 503
        HttpStatusCode.GatewayTimeout => true,       // 504
        (HttpStatusCode)529 => true,                 // 529 (Overloaded)
        _ => false
    };

    private static bool IsLocalConnectionRefused(string url, HttpRequestException ex)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsLoopback)
        {
            if (ex.InnerException is SocketException se && se.SocketErrorCode == SocketError.ConnectionRefused)
            {
                return true;
            }
        }
        return false;
    }

    private async Task<(HttpResponseMessage Response, string SerializedJson)> SendChatWithTransientRetryAsync(
        string url,
        Dictionary<string, object> payload,
        CancellationToken cancellationToken)
    {
        bool adaptedMaxTokens = false;
        bool adaptedTemperature = false;
        bool adaptedReasoning = false;
        string hostKey = GetHostKey(url);

        for (int attempt = 0; ; )
        {
            if (attempt == 0 && HostRateLimitUntilUtc.TryGetValue(hostKey, out var rateLimitUntil))
            {
                TimeSpan wait = rateLimitUntil - DateTimeOffset.UtcNow;
                if (wait > TimeSpan.Zero)
                {
                    var delayFn = DelayAsync ?? Task.Delay;
                    await delayFn(TimeSpan.FromSeconds(Math.Min(wait.TotalSeconds, 30.0)), cancellationToken);
                }
            }

            string json = JsonSerializer.Serialize(payload);
            using var request = CreateRequest(HttpMethod.Post, url);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            ApplyHeaders(request);

            HttpResponseMessage response;
            try
            {
                response = await SendChatRequestAsync(request, url, json, cancellationToken);
            }
            catch (Exception ex) when (ex.InnerException is HttpRequestException hre
                && !IsLocalConnectionRefused(url, hre)
                && attempt < MaxTransientRetries)
            {
                attempt++;
                var delayFn = DelayAsync ?? Task.Delay;
                await delayFn(TimeSpan.FromSeconds(Math.Pow(2, attempt)), cancellationToken);
                continue;
            }

            if (IsTransientStatusCode(response.StatusCode) && attempt < MaxTransientRetries)
            {
                TimeSpan delay = GetTransientRetryDelay(response, attempt);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    DateTimeOffset until = DateTimeOffset.UtcNow + delay;
                    HostRateLimitUntilUtc.AddOrUpdate(hostKey, until, (_, prev) => until > prev ? until : prev);
                }
                try { await response.Content.ReadAsStringAsync(cancellationToken); } catch { }
                response.Dispose();

                attempt++;
                var delayFn = DelayAsync ?? Task.Delay;
                await delayFn(delay, cancellationToken);
                continue;
            }

            if (response.StatusCode == HttpStatusCode.BadRequest)
            {
                string errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                bool adapted = false;

                if (!adaptedMaxTokens
                    && (errorBody.Contains("max_completion_tokens", StringComparison.OrdinalIgnoreCase)
                        || (errorBody.Contains("max_tokens", StringComparison.OrdinalIgnoreCase)
                            && errorBody.Contains("unsupported", StringComparison.OrdinalIgnoreCase)))
                    && payload.Remove("max_tokens", out var maxTokValue))
                {
                    payload["max_completion_tokens"] = maxTokValue;
                    adaptedMaxTokens = true;
                    adapted = true;
                }

                if (!adaptedTemperature
                    && errorBody.Contains("temperature", StringComparison.OrdinalIgnoreCase)
                    && (errorBody.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
                        || errorBody.Contains("not support", StringComparison.OrdinalIgnoreCase)
                        || errorBody.Contains("default", StringComparison.OrdinalIgnoreCase))
                    && payload.Remove("temperature"))
                {
                    adaptedTemperature = true;
                    adapted = true;
                }

                if (!adaptedReasoning
                    && (errorBody.Contains("reasoning_effort", StringComparison.OrdinalIgnoreCase)
                        || (errorBody.Contains("think", StringComparison.OrdinalIgnoreCase)
                            && (errorBody.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
                                || errorBody.Contains("unknown", StringComparison.OrdinalIgnoreCase)
                                || errorBody.Contains("invalid", StringComparison.OrdinalIgnoreCase)
                                || errorBody.Contains("extra", StringComparison.OrdinalIgnoreCase)
                                || errorBody.Contains("unrecognized", StringComparison.OrdinalIgnoreCase)
                                || errorBody.Contains("not allowed", StringComparison.OrdinalIgnoreCase)
                                || errorBody.Contains("not support", StringComparison.OrdinalIgnoreCase))))
                    && (payload.Remove("reasoning_effort") | payload.Remove("think")))
                {
                    adaptedReasoning = true;
                    adapted = true;
                }

                if (adapted)
                {
                    response.Dispose();
                    continue;
                }

                response.Dispose();
                throw new Exception($"AI Server ตอบกลับสถานะข้อผิดพลาด {(int)response.StatusCode}: {errorBody}\n\n[Debug Info]\nEndpoint: {url}\nPayload:\n{FormatPayloadPreview(json)}");
            }

            if (!response.IsSuccessStatusCode)
            {
                string errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                int status = (int)response.StatusCode;
                response.Dispose();
                throw new Exception($"AI Server ตอบกลับสถานะข้อผิดพลาด {status}: {errorBody}\n\n[Debug Info]\nEndpoint: {url}\nPayload:\n{FormatPayloadPreview(json)}");
            }

            HostRateLimitUntilUtc.TryRemove(hostKey, out _);
            return (response, json);
        }
    }

    private static TimeSpan GetTransientRetryDelay(HttpResponseMessage response, int attempt)
    {
        TimeSpan? headerDelay = null;
        if (response.Headers.RetryAfter?.Delta is TimeSpan delta)
        {
            headerDelay = delta;
        }
        else if (response.Headers.RetryAfter?.Date is DateTimeOffset retryDate)
        {
            headerDelay = retryDate - DateTimeOffset.UtcNow;
        }

        double baseSeconds = headerDelay.HasValue
            ? Math.Clamp(headerDelay.Value.TotalSeconds, 1.0, 30.0)
            : Math.Pow(2, attempt + 1); // 2s, 4s, 8s

        double jitterFactor = 0.8 + (Random.Shared.NextDouble() * 0.4); // +/- 20%
        return TimeSpan.FromSeconds(Math.Max(0.5, baseSeconds * jitterFactor));
    }

    private static async Task DrainToEofQuietlyAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        drainCts.CancelAfter(100);
        try
        {
            while (await reader.ReadLineAsync(drainCts.Token) != null)
            {
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Server kept stream open past 100ms; exit without stalling chunk transition
        }
        catch (IOException)
        {
        }
    }

    private async Task<HttpResponseMessage> SendChatRequestAsync(
        HttpRequestMessage request,
        string url,
        string json,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(GetRequestTimeout());
        try
        {
            return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
        }
        catch (HttpRequestException ex)
        {
            throw new Exception($"{FormatConnectionError(ex)}\n\n[Debug Info]\nEndpoint: {url}\nPayload:\n{FormatPayloadPreview(json)}", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new Exception($"การเชื่อมต่อไปยัง AI หมดเวลา (Timeout)\n\n[Debug Info]\nEndpoint: {url}\nPayload:\n{FormatPayloadPreview(json)}", ex);
        }
    }

    public async Task<List<ModelInfo>> GetModelsAsync(CancellationToken cancellationToken = default)
    {
        string url = GetModelsUrl();
        using var request = CreateRequest(HttpMethod.Get, url);
        ApplyHeaders(request);

        using HttpResponseMessage response = await SendModelsRequestAsync(request, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new Exception($"ไม่สามารถดึงรายชื่อโมเดลได้ (HTTP {(int)response.StatusCode})");
        }

        string json = await response.Content.ReadAsStringAsync(cancellationToken);
        var models = new List<ModelInfo>();
        using var doc = JsonDocument.Parse(json);

        if (doc.RootElement.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in dataProp.EnumerateArray())
            {
                if (item.TryGetProperty("id", out var idProp))
                {
                    string id = idProp.GetString() ?? "";
                    models.Add(new ModelInfo { Id = id, Name = id });
                }
            }
        }

        return models;
    }

    private async Task<HttpResponseMessage> SendModelsRequestAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(GetRequestTimeout());
        try
        {
            return await _httpClient.SendAsync(request, timeoutCts.Token);
        }
        catch (HttpRequestException ex)
        {
            throw new Exception(FormatConnectionError(ex), ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new Exception("การเชื่อมต่อไปยัง AI หมดเวลา (Timeout)", ex);
        }
    }

    public async Task<(bool Success, string Message, List<ModelInfo> Models)> TestConnectionWithModelsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var models = await GetModelsAsync(cancellationToken);
            return (true, $"เชื่อมต่อสำเร็จ! พบโมเดลทั้งหมด {models.Count} ตัว", models);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, new List<ModelInfo>());
        }
    }

    public async Task<(bool Success, string Message)> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        var (success, message, _) = await TestConnectionWithModelsAsync(cancellationToken);
        return (success, message);
    }

    private string FormatConnectionError(HttpRequestException ex)
    {
        if (_settings.Backend == BackendType.Ollama &&
            (_settings.BaseUrl.Contains("localhost:11434", StringComparison.OrdinalIgnoreCase) ||
             _settings.BaseUrl.Contains("127.0.0.1:11434", StringComparison.OrdinalIgnoreCase)))
        {
            return "ไม่พบ Ollama ที่ localhost:11434 (หรือ 127.0.0.1:11434) กรุณาเปิดโปรแกรม Ollama ก่อนใช้งาน";
        }
        if (_settings.Backend == BackendType.LmStudio &&
            (_settings.BaseUrl.Contains("localhost:1234", StringComparison.OrdinalIgnoreCase) ||
             _settings.BaseUrl.Contains("127.0.0.1:1234", StringComparison.OrdinalIgnoreCase)))
        {
            return "ไม่พบ LM Studio ที่ localhost:1234 (หรือ 127.0.0.1:1234) กรุณาเปิด Local Server ในโปรแกรม LM Studio ก่อนใช้งาน";
        }
        return $"ไม่สามารถเชื่อมต่อไปยัง AI Backend ที่ {_settings.BaseUrl} ได้: {ex.Message}";
    }
}

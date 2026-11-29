using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using AI.Models;

namespace AI.Services;

/// <summary>Ollama의 공식 REST API를 호출합니다.</summary>
public sealed class OllamaProvider : IAIProvider
{
    private readonly HttpClient _httpClient;
    private readonly AISettings _settings;

    public OllamaProvider(AISettings settings)
    {
        _settings = settings;
        _httpClient = new HttpClient { BaseAddress = new Uri(settings.BaseUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 5, 600)) };
    }

    public async Task<bool> CheckConnectionAsync(CancellationToken cancellationToken) =>
        (await _httpClient.GetAsync("api/tags", cancellationToken)).IsSuccessStatusCode;

    public async Task<IReadOnlyList<string>> GetModelsAsync(CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync("api/tags", cancellationToken);
        response.EnsureSuccessStatusCode();
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        return json.RootElement.GetProperty("models").EnumerateArray()
            .Select(item => item.GetProperty("name").GetString() ?? "").Where(name => name.Length > 0).ToArray();
    }

    public async Task<AIChatResponse> ChatAsync(AIChatRequest chatRequest, Action<string>? onContent, CancellationToken cancellationToken)
    {
        var request = new JsonObject
        {
            ["model"] = chatRequest.Model,
            ["messages"] = chatRequest.Messages.DeepClone(),
            ["stream"] = true,
            ["think"] = false,
            ["keep_alive"] = string.IsNullOrWhiteSpace(_settings.KeepAlive) ? "30m" : _settings.KeepAlive,
            ["tools"] = chatRequest.Tools.DeepClone(),
            ["options"] = new JsonObject
            {
                ["num_ctx"] = chatRequest.ContextLength,
                ["num_predict"] = chatRequest.NumPredict,
                ["temperature"] = chatRequest.Temperature
            }
        };

        var totalTimer = System.Diagnostics.Stopwatch.StartNew();
        var serializationTimer = System.Diagnostics.Stopwatch.StartNew();
        var body = request.ToJsonString();
        var serializationMilliseconds = serializationTimer.ElapsedMilliseconds;
        using var bodyDocument = JsonDocument.Parse(body);
        var thinkFalseSerialized = bodyDocument.RootElement.TryGetProperty("think", out var thinkValue) && thinkValue.ValueKind == JsonValueKind.False;
        var serializedBodyBytes = Encoding.UTF8.GetByteCount(body);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/chat")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        var headersTimer = System.Diagnostics.Stopwatch.StartNew();
        using var response = await _httpClient.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var headersMilliseconds = headersTimer.ElapsedMilliseconds;
        response.EnsureSuccessStatusCode();
        await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(responseStream);
        var content = new System.Text.StringBuilder();
        var uiBuffer = new StringBuilder();
        JsonArray? toolCalls = null;
        OllamaMetrics? metrics = null;
        var bodyTimer = System.Diagnostics.Stopwatch.StartNew();
        var parsingTimer = new System.Diagnostics.Stopwatch();
        var callbackTicks = 0L;
        var callbackCount = 0;
        var thinkingCharacters = 0;
        var lastCallbackTimestamp = System.Diagnostics.Stopwatch.StartNew();
        long? firstResponseMilliseconds = null;
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            parsingTimer.Start();
            using var eventJson = JsonDocument.Parse(line);
            parsingTimer.Stop();
            if (eventJson.RootElement.TryGetProperty("error", out var error))
                throw new InvalidDataException($"Ollama 오류: {error.GetString()}");
            if (!eventJson.RootElement.TryGetProperty("message", out var message)) continue;
            firstResponseMilliseconds ??= totalTimer.ElapsedMilliseconds;
            if (message.TryGetProperty("thinking", out var thinking) && thinking.ValueKind == JsonValueKind.String)
                thinkingCharacters += thinking.GetString()?.Length ?? 0;
            if (message.TryGetProperty("content", out var textElement) && textElement.GetString() is { Length: > 0 } text)
            {
                content.Append(text);
                uiBuffer.Append(text);
                if (uiBuffer.Length >= 128 || lastCallbackTimestamp.ElapsedMilliseconds >= 60)
                    FlushUiBuffer();
            }
            if (message.TryGetProperty("tool_calls", out var callsElement))
                toolCalls = JsonNode.Parse(callsElement.GetRawText())?.AsArray();

            metrics = new OllamaMetrics(
                ReadInt64(eventJson.RootElement, "total_duration"),
                ReadInt64(eventJson.RootElement, "load_duration"),
                ReadInt64(eventJson.RootElement, "prompt_eval_duration"),
                ReadInt64(eventJson.RootElement, "eval_duration"),
                ReadInt64(eventJson.RootElement, "prompt_eval_count"),
                ReadInt64(eventJson.RootElement, "eval_count"),
                firstResponseMilliseconds);
        }
        bodyTimer.Stop();
        FlushUiBuffer();

        var assistant = new JsonObject { ["role"] = "assistant", ["content"] = content.ToString() };
        if (toolCalls is not null) assistant["tool_calls"] = toolCalls;
        if (metrics is not null)
            metrics = metrics with
            {
                JsonSerializationMilliseconds = serializationMilliseconds,
                HttpHeadersMilliseconds = headersMilliseconds,
                BodyReadMilliseconds = bodyTimer.ElapsedMilliseconds,
                JsonParsingMilliseconds = parsingTimer.ElapsedMilliseconds,
                UiCallbackMilliseconds = callbackTicks * 1000 / System.Diagnostics.Stopwatch.Frequency,
                UiCallbackCount = callbackCount,
                SerializedBodyBytes = serializedBodyBytes,
                ThinkingCharacters = thinkingCharacters,
                ThinkFalseSerialized = thinkFalseSerialized,
                NumContext = chatRequest.ContextLength,
                NumPredict = chatRequest.NumPredict,
                Temperature = chatRequest.Temperature,
                RequestMode = chatRequest.Mode
            };
        return new AIChatResponse(assistant, metrics);

        void FlushUiBuffer()
        {
            if (uiBuffer.Length == 0 || onContent is null) return;
            var output = uiBuffer.ToString();
            uiBuffer.Clear();
            var callbackTimer = System.Diagnostics.Stopwatch.StartNew();
            onContent(output);
            callbackTimer.Stop();
            callbackTicks += callbackTimer.ElapsedTicks;
            callbackCount++;
            lastCallbackTimestamp.Restart();
        }
    }

    private static long ReadInt64(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt64(out var result) ? result : 0;

    public void Dispose() => _httpClient.Dispose();
}

using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AI.Services;

/// <summary>OpenAI 호환 Chat Completions API를 사용하는 클라우드 및 사내 Provider입니다.</summary>
public sealed class OpenAICompatibleProvider : IAIProvider
{
    private readonly HttpClient _httpClient;

    public OpenAICompatibleProvider(string baseUrl, string? apiKey, int timeoutSeconds)
    {
        var normalizedUrl = NormalizeBaseUrl(baseUrl);
        _httpClient = new HttpClient
        {
            BaseAddress = new Uri(normalizedUrl.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 5, 600))
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
    }

    public async Task<bool> CheckConnectionAsync(CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync("models", cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<string>> GetModelsAsync(CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync("models", cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        using var document = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("서버 응답에서 data 모델 목록을 찾지 못했습니다.");
        return data.EnumerateArray()
            .Where(item => item.TryGetProperty("id", out _))
            .Select(item => item.GetProperty("id").GetString() ?? "")
            .Where(id => id.Length > 0)
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<AIChatResponse> ChatAsync(AIChatRequest request, Action<string>? onContent, CancellationToken cancellationToken)
    {
        var payload = new JsonObject
        {
            ["model"] = request.Model,
            ["messages"] = ConvertMessages(request.Messages),
            ["stream"] = true
        };
        if (request.Tools.Count > 0) payload["tools"] = request.Tools.DeepClone();

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "chat/completions")
        {
            Content = JsonContent.Create(payload)
        };
        using var response = await _httpClient.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(responseStream);
        var content = new StringBuilder();
        var toolCalls = new SortedDictionary<int, ToolCallBuffer>();
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
            var jsonText = line[5..].Trim();
            if (jsonText.Length == 0 || jsonText == "[DONE]") continue;
            using var chunk = JsonDocument.Parse(jsonText);
            if (!chunk.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0 ||
                !choices[0].TryGetProperty("delta", out var delta)) continue;

            if (delta.TryGetProperty("content", out var textPart) && textPart.ValueKind == JsonValueKind.String &&
                textPart.GetString() is { Length: > 0 } text)
            {
                content.Append(text);
                onContent?.Invoke(text);
            }

            if (!delta.TryGetProperty("tool_calls", out var callDeltas) || callDeltas.ValueKind != JsonValueKind.Array) continue;
            foreach (var callDelta in callDeltas.EnumerateArray())
            {
                var index = callDelta.TryGetProperty("index", out var indexElement) && indexElement.TryGetInt32(out var parsedIndex)
                    ? parsedIndex
                    : 0;
                if (!toolCalls.TryGetValue(index, out var buffer)) toolCalls[index] = buffer = new ToolCallBuffer();
                if (callDelta.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String) buffer.Id = id.GetString() ?? buffer.Id;
                if (!callDelta.TryGetProperty("function", out var function)) continue;
                if (function.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String) buffer.Name.Append(name.GetString());
                if (function.TryGetProperty("arguments", out var arguments) && arguments.ValueKind == JsonValueKind.String) buffer.Arguments.Append(arguments.GetString());
            }
        }

        var message = new JsonObject { ["role"] = "assistant", ["content"] = content.ToString() };
        if (toolCalls.Count > 0) message["tool_calls"] = BuildToolCalls(toolCalls);
        return new AIChatResponse(message);
    }

    private static JsonArray ConvertMessages(JsonArray source)
    {
        var result = new JsonArray();
        var pendingCallIds = new Dictionary<string, Queue<string>>(StringComparer.Ordinal);

        foreach (var sourceMessage in source.OfType<JsonObject>())
        {
            var message = (JsonObject)sourceMessage.DeepClone();
            var role = message["role"]?.GetValue<string>();
            if (role == "assistant" && message["tool_calls"] is JsonArray calls)
            {
                foreach (var call in calls.OfType<JsonObject>())
                {
                    var id = call["id"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(id))
                    {
                        id = "call_" + Guid.NewGuid().ToString("N");
                        call["id"] = id;
                    }

                    if (call["function"] is not JsonObject function) continue;
                    var toolName = function["name"]?.GetValue<string>() ?? "";
                    if (!pendingCallIds.TryGetValue(toolName, out var ids))
                        pendingCallIds[toolName] = ids = new Queue<string>();
                    ids.Enqueue(id);

                    if (function["arguments"] is JsonObject arguments)
                        function["arguments"] = arguments.ToJsonString();
                    else if (function["arguments"] is not JsonValue argumentValue || !argumentValue.TryGetValue<string>(out _))
                        function["arguments"] = "{}";
                }
            }
            else if (role == "tool" && string.IsNullOrWhiteSpace(message["tool_call_id"]?.GetValue<string>()))
            {
                var toolName = message["tool_name"]?.GetValue<string>() ?? "";
                if (pendingCallIds.TryGetValue(toolName, out var ids) && ids.Count > 0)
                    message["tool_call_id"] = ids.Dequeue();
            }

            message.Remove("tool_name");
            result.Add(message);
        }
        return result;
    }

    private static JsonArray NormalizeToolCalls(JsonElement calls)
    {
        var result = new JsonArray();
        foreach (var call in calls.EnumerateArray())
        {
            var normalized = JsonNode.Parse(call.GetRawText())?.AsObject()
                ?? throw new InvalidDataException("도구 호출 JSON 형식이 올바르지 않습니다.");
            if (normalized["function"] is JsonObject function)
            {
                var rawArguments = function["arguments"];
                if (rawArguments is JsonValue value && value.TryGetValue<string>(out var argumentText))
                {
                    try { function["arguments"] = JsonNode.Parse(argumentText) as JsonObject ?? new JsonObject(); }
                    catch (JsonException) { throw new InvalidDataException("AI가 반환한 도구 파라미터 JSON을 읽을 수 없습니다."); }
                }
                else if (rawArguments is not JsonObject)
                {
                    function["arguments"] = new JsonObject();
                }
            }
            result.Add(normalized);
        }
        return result;
    }

    private static JsonArray BuildToolCalls(SortedDictionary<int, ToolCallBuffer> buffers)
    {
        var result = new JsonArray();
        foreach (var (index, buffer) in buffers)
        {
            JsonObject arguments;
            try { arguments = JsonNode.Parse(buffer.Arguments.ToString()) as JsonObject ?? new JsonObject(); }
            catch (JsonException) { throw new InvalidDataException($"AI 도구 호출 {buffer.Name}의 파라미터 JSON을 읽을 수 없습니다."); }
            result.Add(new JsonObject
            {
                ["id"] = string.IsNullOrWhiteSpace(buffer.Id) ? $"call_{index}_{Guid.NewGuid():N}" : buffer.Id,
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = buffer.Name.ToString(), ["arguments"] = arguments }
            });
        }
        return result;
    }

    private sealed class ToolCallBuffer
    {
        public string Id { get; set; } = "";
        public StringBuilder Name { get; } = new();
        public StringBuilder Arguments { get; } = new();
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;
        var details = await response.Content.ReadAsStringAsync(cancellationToken);
        if (details.Length > 1000) details = details[..1000];
        throw new HttpRequestException($"AI 서버 오류 {(int)response.StatusCode} ({response.ReasonPhrase}): {details}");
    }

    private static string NormalizeBaseUrl(string baseUrl)
    {
        var value = baseUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("AI 서버 주소는 http:// 또는 https://로 시작하는 절대 주소여야 합니다.");
        if (uri.AbsolutePath.TrimEnd('/').EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) return value;
        return value + "/v1";
    }

    public void Dispose() => _httpClient.Dispose();
}

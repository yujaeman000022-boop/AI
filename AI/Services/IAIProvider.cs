using System.Text.Json.Nodes;

namespace AI.Services;

/// <summary>AI 서버 연결 및 채팅 제공자의 공통 계약입니다.</summary>
public interface IAIProvider : IDisposable
{
    Task<bool> CheckConnectionAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<string>> GetModelsAsync(CancellationToken cancellationToken);
    Task<AIChatResponse> ChatAsync(AIChatRequest request, Action<string>? onContent, CancellationToken cancellationToken);
}

/// <summary>도구 스키마를 포함한 채팅 요청입니다.</summary>
public sealed record AIChatRequest(string Model, JsonArray Messages, JsonArray Tools, int ContextLength, int NumPredict = 128, double Temperature = 0.1, string Mode = "fast");

/// <summary>Provider가 반환한 assistant message입니다.</summary>
public sealed record AIChatResponse(JsonObject Message, OllamaMetrics? Metrics = null);

/// <summary>Ollama API가 반환하는 토큰 및 소요 시간 통계입니다.</summary>
public sealed record OllamaMetrics(
    long TotalDurationNanoseconds,
    long LoadDurationNanoseconds,
    long PromptEvaluationDurationNanoseconds,
    long GenerationDurationNanoseconds,
    long PromptTokenCount,
    long GeneratedTokenCount,
    long? TimeToFirstResponseMilliseconds,
    long JsonSerializationMilliseconds = 0,
    long HttpHeadersMilliseconds = 0,
    long BodyReadMilliseconds = 0,
    long JsonParsingMilliseconds = 0,
    long UiCallbackMilliseconds = 0,
    int UiCallbackCount = 0,
    long SerializedBodyBytes = 0,
    int ThinkingCharacters = 0,
    bool ThinkFalseSerialized = false,
    int NumContext = 0,
    int NumPredict = 0,
    double Temperature = 0,
    string RequestMode = "");

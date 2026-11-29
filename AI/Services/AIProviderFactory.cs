using AI.Models;

namespace AI.Services;

/// <summary>현재 설정에 맞는 AI Provider를 생성합니다.</summary>
public static class AIProviderFactory
{
    public const string Ollama = "Ollama";
    public const string OpenAICompatible = "OpenAICompatible";

    public static IAIProvider Create(AISettings settings, string? apiKey = null) => settings.Provider switch
    {
        OpenAICompatible => new OpenAICompatibleProvider(settings.BaseUrl, apiKey, settings.TimeoutSeconds),
        _ => new OllamaProvider(settings)
    };
}

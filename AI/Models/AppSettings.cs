namespace AI.Models;

/// <summary>로컬 AI 및 MCP 연결 설정입니다.</summary>
public sealed class AppSettings
{
    public AISettings AI { get; set; } = new();
    public MCPSettings MCP { get; set; } = new();
}

public sealed class AISettings
{
    public bool Enabled { get; set; } = true;
    public string Provider { get; set; } = "Ollama";
    public string BaseUrl { get; set; } = "http://localhost:11434";
    public string Model { get; set; } = "qwen3:4b";
    public int TimeoutSeconds { get; set; } = 120;
    public int ContextLength { get; set; } = 4096;
    public int ComplexContextLength { get; set; } = 8192;
    public int FastNumPredict { get; set; } = 128;
    public int ComplexNumPredict { get; set; } = 1024;
    public double FastTemperature { get; set; } = 0.1;
    public double ComplexTemperature { get; set; } = 0.2;
    /// <summary>Ollama 모델을 요청 후 메모리에 유지하는 시간입니다.</summary>
    public string KeepAlive { get; set; } = "30m";
}

public sealed class MCPSettings
{
    public bool AutoConnect { get; set; } = true;
}

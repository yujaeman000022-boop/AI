using AI.Models;
using AI.Services;
using System.Diagnostics;

var model = args.Length > 0 ? args[0] : "qwen3:4b";
var settings = new AISettings
{
    Provider = AIProviderFactory.Ollama,
    BaseUrl = "http://localhost:11434",
    Model = model,
    TimeoutSeconds = 120,
    ContextLength = 4096,
    ComplexContextLength = 8192,
    FastNumPredict = 128,
    ComplexNumPredict = 1024,
    FastTemperature = 0.1,
    ComplexTemperature = 0.2,
    KeepAlive = "30m"
};

using (var provider = new OllamaProvider(settings))
{
    if (!await provider.CheckConnectionAsync(CancellationToken.None)) throw new HttpRequestException("Ollama 서버에 연결하지 못했습니다.");
    var installed = await provider.GetModelsAsync(CancellationToken.None);
    Console.WriteLine("설치 모델: " + string.Join(", ", installed));
    if (!installed.Contains(model, StringComparer.OrdinalIgnoreCase)) throw new InvalidOperationException($"테스트 모델이 설치되지 않았습니다: {model}");
}

var total = Stopwatch.StartNew();
var logs = new List<string>();
await using var agent = await AgentService.CreateAsync(settings, CancellationToken.None, message =>
{
    logs.Add(message);
    Console.WriteLine(message);
});
var answer = await agent.AskAsync("크롬 켜줘", new AgentSession(), message =>
{
    logs.Add(message);
    Console.WriteLine(message);
}, null, CancellationToken.None);
total.Stop();
Console.WriteLine($"응답: {answer}");
Console.WriteLine($"전체 경과: {total.ElapsedMilliseconds} ms");

var aiCalls = logs.Count(message => message.StartsWith("Ollama fast 요청", StringComparison.Ordinal));
var mcpCalls = logs.Count(message => message.StartsWith("호출 ", StringComparison.Ordinal));
var fastCompletion = logs.Any(message => message.StartsWith("Fast Mode 완료:", StringComparison.Ordinal));
Console.WriteLine($"성능 검증: AI 호출 {aiCalls}회 / MCP 호출 {mcpCalls}회 / C# Fast Mode 완료={fastCompletion}");
if (aiCalls != 1 || mcpCalls != 1 || !fastCompletion)
    throw new InvalidOperationException("Fast Mode의 1 AI 호출 + 1 MCP 호출 목표를 충족하지 못했습니다.");

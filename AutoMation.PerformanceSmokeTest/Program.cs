using AI.Models;
using AI.Services;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

if (args.Any(argument => argument.Equals("--compare", StringComparison.OrdinalIgnoreCase)))
{
    await CompareModelsAsync();
    return;
}
if (args.Length >= 4 && args[0].Equals("--session-sequence", StringComparison.OrdinalIgnoreCase))
{
    await RunSessionSequenceAsync(args[1], args.Skip(2).ToArray());
    return;
}

var model = args.Length > 0 ? args[0] : "qwen3:4b";
var prompt = args.Length > 1 ? string.Join(' ', args.Skip(1)) : "크롬 켜줘";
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
var answer = await agent.AskAsync(prompt, new AgentSession(), message =>
{
    logs.Add(message);
    Console.WriteLine(message);
}, null, CancellationToken.None);
total.Stop();
Console.WriteLine($"응답: {answer}");
Console.WriteLine($"전체 경과: {total.ElapsedMilliseconds} ms");

var aiCalls = logs.Count(message => message.StartsWith("Ollama fast 요청", StringComparison.Ordinal));
var mcpCalls = logs.Count(message => message.StartsWith("호출 ", StringComparison.Ordinal));
var fastCompletion = logs.Any(message =>
    message.StartsWith("Fast Mode 완료:", StringComparison.Ordinal) ||
    message.StartsWith("Business Fast Mode 완료:", StringComparison.Ordinal));
Console.WriteLine($"성능 검증: AI 호출 {aiCalls}회 / MCP 호출 {mcpCalls}회 / C# Fast Mode 완료={fastCompletion}");
if (aiCalls == 1 && mcpCalls == 0 && answer.Contains("값을 알려주세요", StringComparison.Ordinal))
{
    Console.WriteLine("파라미터 검증: 필수 업무값을 질문하고 MCP Tool은 호출하지 않음");
    return;
}
if (aiCalls != 1 || mcpCalls != 1 || !fastCompletion)
    throw new InvalidOperationException("Fast Mode의 1 AI 호출 + 1 MCP 호출 목표를 충족하지 못했습니다.");

static async Task CompareModelsAsync()
{
    var settings = new AISettings
    {
        Provider = AIProviderFactory.Ollama,
        BaseUrl = "http://localhost:11434",
        TimeoutSeconds = 120,
        ContextLength = 4096,
        FastNumPredict = 128,
        FastTemperature = 0.1,
        KeepAlive = "30m"
    };

    await using var mcp = await McpToolClient.ConnectAsync(CancellationToken.None);
    var registered = await mcp.ListToolsAsync(CancellationToken.None);
    var selectedTools = registered
        .Where(tool => tool.Name is "start_program" or "mdiform_search_transaction")
        .Select(ToOllamaTool)
        .ToArray();
    if (selectedTools.Length != 2)
        throw new InvalidOperationException("성능 비교에 필요한 MCP Tool Schema를 찾지 못했습니다.");

    var toolSchemas = new JsonArray(selectedTools);
    using var provider = new OllamaProvider(settings);
    var installed = await provider.GetModelsAsync(CancellationToken.None);
    var cases = new[]
    {
        (Name: "카카오톡 실행", Prompt: "카톡 켜줘.", Expected: "kakao"),
        (Name: "Chrome 실행", Prompt: "크롬 켜줘.", Expected: "chrome"),
        (Name: "POS 필수값 확인", Prompt: "강남점 1004번 포스 조회 해줘.", Expected: "missing-transaction")
    };
    Console.WriteLine("동일한 MCP Tool Schema와 생성 설정으로 요청별 AI 선택 속도를 비교합니다. 업무 Tool은 실행하지 않습니다.");
    Console.WriteLine("POS 요청에는 거래번호가 없어 조회 Tool 호출 없이 추가값을 물어야 합니다.");

    foreach (var model in installed)
    {
        var passed = 0;
        foreach (var testCase in cases)
        {
            var session = new AgentSession();
            var system = session.Messages[0]!.AsObject();
            system["content"] = (system["content"]?.GetValue<string>() ?? "") +
                "\n필수 Tool 인자가 사용자 요청에 없으면 추측하지 말고 한국어로 물어보세요. 업무 조회는 모든 필수값이 있을 때만 호출하세요.";
            session.Messages.Add(new JsonObject { ["role"] = "user", ["content"] = testCase.Prompt });
            var timer = Stopwatch.StartNew();
            try
            {
                var response = await provider.ChatAsync(
                    new AIChatRequest(model, session.Messages, (JsonArray)toolSchemas.DeepClone(), 4096, 128, 0.1, "benchmark"),
                    null,
                    CancellationToken.None);
                timer.Stop();

                var calls = response.Message["tool_calls"]?.AsArray() ?? new JsonArray();
                var startArguments = new List<string>();
                var transactionArguments = new List<JsonObject>();
                foreach (var call in calls)
                {
                    var function = call?["function"]?.AsObject();
                    var name = function?["name"]?.GetValue<string>() ?? "";
                    var arguments = function?["arguments"] as JsonObject ?? new JsonObject();
                    if (name == "start_program") startArguments.Add(arguments["programName"]?.GetValue<string>() ?? "(인자 없음)");
                    if (name == "mdiform_search_transaction") transactionArguments.Add(arguments);
                }

                var content = response.Message["content"]?.GetValue<string>() ?? "";
                var correct = testCase.Expected switch
                {
                    "kakao" => startArguments.Count == 1 && IsKakao(startArguments[0]),
                    "chrome" => startArguments.Count == 1 && IsChrome(startArguments[0]),
                    _ => transactionArguments.Count == 0 && (content.Contains("거래번호", StringComparison.Ordinal) || content.Contains("거래 번호", StringComparison.Ordinal))
                };
                if (correct) passed++;

                var metrics = response.Metrics;
                Console.WriteLine($"MODEL {model} | {testCase.Name} | wall={timer.ElapsedMilliseconds}ms | server={metrics?.TotalDurationNanoseconds / 1_000_000 ?? 0}ms | load={metrics?.LoadDurationNanoseconds / 1_000_000 ?? 0}ms | generate={metrics?.GenerationDurationNanoseconds / 1_000_000 ?? 0}ms | tokens={metrics?.GeneratedTokenCount ?? 0} | {(correct ? "PASS" : "FAIL")}");
                if (startArguments.Count > 0) Console.WriteLine($"  start_program: {string.Join(", ", startArguments)}");
                foreach (var transaction in transactionArguments) Console.WriteLine("  mdiform_search_transaction: " + transaction.ToJsonString());
                if (content.Length > 0) Console.WriteLine("  content: " + content.Replace(Environment.NewLine, " ").Trim());
            }
            catch (Exception ex)
            {
                timer.Stop();
                Console.WriteLine($"MODEL {model} | {testCase.Name} | 실패 {timer.ElapsedMilliseconds}ms | {ex.Message}");
            }
        }
        Console.WriteLine($"MODEL SUMMARY {model} | 정확한 요청 처리 {passed}/{cases.Length}");
    }

    static bool IsKakao(string value) => value.Contains("카카오", StringComparison.OrdinalIgnoreCase) || value.Contains("kakao", StringComparison.OrdinalIgnoreCase);
    static bool IsChrome(string value) => value.Contains("크롬", StringComparison.OrdinalIgnoreCase) || value.Contains("chrome", StringComparison.OrdinalIgnoreCase);

    static JsonObject ToOllamaTool(ModelContextProtocol.Client.McpClientTool tool)
    {
        var parameters = JsonSerializer.SerializeToNode(tool.ProtocolTool.InputSchema) as JsonObject
            ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
        return new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description ?? "",
                ["parameters"] = parameters
            }
        };
    }
}

static async Task RunSessionSequenceAsync(string model, string[] prompts)
{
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

    var session = new AgentSession();
    await using var agent = await AgentService.CreateAsync(settings, CancellationToken.None, Console.WriteLine);
    foreach (var prompt in prompts)
    {
        Console.WriteLine($"사용자: {prompt}");
        var answer = await agent.AskAsync(prompt, session, Console.WriteLine, null, CancellationToken.None);
        Console.WriteLine("응답: " + answer);
    }
}

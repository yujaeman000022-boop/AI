using System.Text.Json;
using System.Text.Json.Nodes;
using AI.Models;
using ModelContextProtocol.Client;

namespace AI.Services;

/// <summary>Ollama가 선택한 MCP 도구를 검증한 뒤 실행하고 결과를 모델에 전달합니다.</summary>
public sealed class AgentService : IAsyncDisposable
{
    private static readonly JsonSerializerOptions DisplayJsonOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly HashSet<string> FastToolNames = new(StringComparer.Ordinal)
    {
        "start_program", "close_program", "get_system_info", "open_windows_settings"
    };
    private static readonly HashSet<string> FastCompletionToolNames = new(StringComparer.Ordinal)
    {
        "start_program", "close_program", "get_system_info", "open_windows_settings", "get_running_processes", "get_installed_programs", "execute_powershell"
    };
    private static readonly Dictionary<string, string[]> ToolGroups = new(StringComparer.Ordinal)
    {
        ["programs"] = ["get_installed_programs", "find_program", "start_program", "close_program", "get_running_processes"],
        ["system"] = ["get_system_info", "execute_powershell", "validate_powershell", "open_windows_settings"],
        ["windows"] = ["get_window_list", "activate_window", "wait_for_window"],
        ["ui"] = ["get_window_list", "get_ui_tree", "activate_window", "click_element", "set_element_text", "get_element_text", "wait_for_element", "wait_for_window", "read_grid_data", "capture_window", "press_key", "type_text"],
        ["business"] = [],
        ["workflow"] = []
    };
    private static readonly JsonObject ExpandToolsSchema = CreateExpandToolsSchema();
    private readonly IAIProvider _provider;
    private readonly AISettings _settings;
    private readonly McpToolClient _mcp;
    private readonly IList<McpClientTool> _tools;
    private readonly Dictionary<string, JsonObject> _workflowTools;
    private readonly Dictionary<string, JsonObject> _mcpToolSchemas;
    private Dictionary<string, JsonObject> _workflowSchemas;

    private AgentService(IAIProvider provider, AISettings settings, McpToolClient mcp, IList<McpClientTool> tools, Dictionary<string, JsonObject> workflowTools)
    {
        _provider = provider;
        _settings = settings;
        _mcp = mcp;
        _tools = tools;
        _workflowTools = workflowTools;
        _mcpToolSchemas = tools.ToDictionary(tool => tool.Name, ToOllamaTool, StringComparer.Ordinal);
        _workflowSchemas = CreateWorkflowSchemas(workflowTools);
    }

    public static async Task<AgentService> CreateAsync(AISettings settings, CancellationToken cancellationToken, Action<string>? onLog = null, string? apiKey = null)
    {
        var provider = AIProviderFactory.Create(settings, apiKey);
        McpToolClient? mcp = null;
        try
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            mcp = await McpToolClient.ConnectAsync(cancellationToken);
            onLog?.Invoke($"MCP 서버 시작 및 연결: {timer.ElapsedMilliseconds} ms");
            onLog?.Invoke($"사용 MCP Server: {mcp.ServerDllPath}");
            timer.Restart();
            var tools = await mcp.ListToolsAsync(cancellationToken);
            onLog?.Invoke($"MCP Tool 목록 조회: {timer.ElapsedMilliseconds} ms · {tools.Count}개");
            timer.Restart();
            var workflowsJson = await mcp.CallToolAsync("get_workflow_list", new JsonObject(), cancellationToken);
            var workflowTools = ParseWorkflowTools(workflowsJson);
            onLog?.Invoke($"Workflow 목록 조회: {timer.ElapsedMilliseconds} ms · {workflowTools.Count}개");
            return new AgentService(provider, settings, mcp, tools, workflowTools);
        }
        catch
        {
            provider.Dispose();
            if (mcp is not null) await mcp.DisposeAsync();
            throw;
        }
    }

    /// <summary>열려 있는 Agent 세션에서 Workflow 도구 정의를 다시 읽습니다.</summary>
    public async Task RefreshWorkflowToolsAsync(CancellationToken cancellationToken, Action<string>? onLog = null)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var workflowsJson = await _mcp.CallToolAsync("get_workflow_list", new JsonObject(), cancellationToken);
        var refreshed = ParseWorkflowTools(workflowsJson);
        _workflowTools.Clear();
        foreach (var (name, workflow) in refreshed) _workflowTools.Add(name, workflow);
        _workflowSchemas = CreateWorkflowSchemas(_workflowTools);
        onLog?.Invoke($"Workflow 목록 갱신: {timer.ElapsedMilliseconds} ms · {_workflowTools.Count}개");
    }

    public async Task<string> AskAsync(string prompt, AgentSession session, Action<string>? onToolLog, Action<string>? onStreamingText, CancellationToken cancellationToken)
    {
        var messages = session.Messages;
        CompactConversationHistory(messages, onToolLog);
        messages.Add(new JsonObject { ["role"] = "user", ["content"] = prompt });
        var fastMode = true;
        var availableToolNames = new HashSet<string>(StringComparer.Ordinal);
        if (ExplicitlyRequestsPowerShell(prompt))
        {
            AddIfAvailable("validate_powershell", availableToolNames);
            AddIfAvailable("execute_powershell", availableToolNames);
        }
        else
        {
            foreach (var name in FastToolNames) AddIfAvailable(name, availableToolNames);
            foreach (var name in _mcpToolSchemas.Keys.Where(IsBusinessTool)) availableToolNames.Add(name);
        }
        var calls = 0;
        var modelTurns = 0;
        var failures = 0;
        var started = System.Diagnostics.Stopwatch.StartNew();
        var attempts = new Dictionary<string, int>(StringComparer.Ordinal);
        using var agentTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        agentTimeout.CancelAfter(TimeSpan.FromSeconds(120));
        while (calls < 15 && modelTurns < 12 && started.Elapsed < TimeSpan.FromSeconds(120))
        {
            var toolSchemas = BuildToolSchemas(availableToolNames, fastMode && !ExplicitlyRequestsPowerShell(prompt));
            var contextLength = fastMode ? Math.Clamp(_settings.ContextLength, 1024, 4096) : Math.Clamp(_settings.ComplexContextLength, 1024, 32768);
            var numPredict = fastMode ? Math.Clamp(_settings.FastNumPredict, 64, 256) : Math.Clamp(_settings.ComplexNumPredict, 128, 4096);
            var temperature = fastMode ? Math.Clamp(_settings.FastTemperature, 0, 2) : Math.Clamp(_settings.ComplexTemperature, 0, 2);
            AIChatResponse response;
            var aiTimer = System.Diagnostics.Stopwatch.StartNew();
            modelTurns++;
            try { response = await _provider.ChatAsync(new AIChatRequest(_settings.Model, messages, toolSchemas, contextLength, numPredict, temperature, fastMode ? "fast" : "complex"), fastMode ? null : onStreamingText, agentTimeout.Token); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return "작업 실행 시간 제한(120초)에 도달했습니다."; }
            LogAiMetrics(response.Metrics, aiTimer.ElapsedMilliseconds, messages.Count, toolSchemas.Count, onToolLog);
            var message = response.Message;
            if (message["tool_calls"] is not JsonArray && message["content"]?.GetValue<string>()?.TrimStart().StartsWith('{') == true)
                onToolLog?.Invoke($"모델이 일반 content로 구조화 요청을 반환했습니다. 허용 Tool: {string.Join(", ", availableToolNames)} · 응답: {message["content"]}");
            if (TryPromoteStructuredToolCall(message, availableToolNames, out var promotedToolName))
                onToolLog?.Invoke($"모델 구조화 응답을 등록 MCP Tool 호출로 변환: {promotedToolName}");
            EnsureToolCallIds(message);
            messages.Add(message.DeepClone());
            var requested = message["tool_calls"]?.AsArray();
            if (requested is null || requested.Count == 0)
            {
                var generated = message["content"]?.GetValue<string>() ?? "모델이 응답을 반환하지 않았습니다.";
                var answer = BuildMissingWorkflowQuestion(prompt, session) ?? generated;
                messages.RemoveAt(messages.Count - 1);
                messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = answer });
                onStreamingText?.Invoke(answer);
                return answer;
            }

            foreach (var call in requested)
            {
                agentTimeout.Token.ThrowIfCancellationRequested();
                var function = call?["function"]?.AsObject() ?? throw new InvalidDataException("도구 호출 형식이 올바르지 않습니다.");
                var name = function["name"]?.GetValue<string>() ?? "";
                var args = function["arguments"] as JsonObject ?? new JsonObject();
                if (name == "request_tool_group")
                {
                    var group = args["group"]?.GetValue<string>() ?? "";
                    var added = AddToolGroup(group, availableToolNames);
                    if (group == "workflow" || group == "all")
                    {
                        foreach (var workflowName in _workflowTools.Keys) added += availableToolNames.Add(workflowName) ? 1 : 0;
                    }
                    fastMode = false;
                    var expansionResult = JsonSerializer.Serialize(new { success = added > 0, group, addedToolCount = added,
                        message = added > 0 ? "도구 그룹을 확장했습니다. 등록된 도구를 확인한 후 필요한 작업을 실행하세요." : "요청한 그룹에 추가 도구가 없습니다." }, DisplayJsonOptions);
                    messages.Add(CreateToolResultMessage(name, call, expansionResult));
                    onToolLog?.Invoke($"도구 그룹 확장: {group} · 추가 {added}개 · 다음 Tool Schema {availableToolNames.Count + _workflowSchemas.Count}개");
                    continue;
                }
                if (_workflowTools.TryGetValue(name, out var workflow))
                {
                    if (!availableToolNames.Contains(name))
                        throw new InvalidOperationException($"Workflow 그룹을 요청하지 않고 등록 Workflow를 호출했습니다: {name}");
                    fastMode = false;
                    var workflowTimer = System.Diagnostics.Stopwatch.StartNew();
                    var workflowResult = await ExecuteWorkflowAsync(name, workflow, args, session, onToolLog, agentTimeout.Token);
                    onToolLog?.Invoke($"Workflow 전체 실행 시간: {workflowTimer.ElapsedMilliseconds} ms");
                    messages.Add(CreateToolResultMessage(name, call, workflowResult.ToolResult));
                    if (workflowResult.FinalAnswer is not null)
                    {
                        messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = workflowResult.FinalAnswer });
                        onStreamingText?.Invoke(workflowResult.FinalAnswer);
                        return workflowResult.FinalAnswer;
                    }
                    calls++;
                    continue;
                }

                var selected = _tools.FirstOrDefault(tool => tool.Name == name)
                    ?? throw new InvalidOperationException($"MCP 서버에 등록되지 않은 도구입니다: {name}");
                if (!availableToolNames.Contains(name))
                {
                    availableToolNames.Add(name);
                    fastMode = false;
                    onToolLog?.Invoke($"요청된 MCP Tool을 확장 목록에 추가: {name}");
                }
                if (name == "mdiform_search_transaction")
                {
                    var originalArguments = args.DeepClone().AsObject();
                    args = MdiFormParameterResolver.Resolve(prompt, args, session.LastMdiFormParameters, out var missingFields, out var reusedFields);
                    if (!args.ToJsonString().Equals(originalArguments.ToJsonString(), StringComparison.Ordinal))
                        onToolLog?.Invoke($"자연어 파라미터 검증 · AI 추출={originalArguments.ToJsonString(DisplayJsonOptions)} · 실제 MCP 인자={args.ToJsonString(DisplayJsonOptions)}");
                    if (reusedFields.Length > 0)
                        onToolLog?.Invoke("세션의 직전 거래 조회 조건 재사용: " + string.Join(", ", reusedFields));
                    if (missingFields.Length > 0)
                    {
                        var question = "거래 조회에 필요한 " + string.Join(", ", missingFields) + " 값을 알려주세요.";
                        messages.RemoveAt(messages.Count - 1);
                        messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = question });
                        onToolLog?.Invoke("필수 조회 파라미터가 부족해 MCP를 호출하지 않았습니다: " + string.Join(", ", missingFields));
                        onStreamingText?.Invoke(question);
                        return question;
                    }
                }
                var key = name + ":" + args.ToJsonString();
                attempts.TryGetValue(key, out var repeatCount);
                attempts[key] = ++repeatCount;
                if (repeatCount > 2)
                {
                    messages.Add(CreateToolResultMessage(name, call, "동일한 도구와 인자 조합의 반복 실행이 제한되었습니다. 다른 허용된 방법을 사용하세요."));
                    calls++;
                    continue;
                }
                onToolLog?.Invoke($"호출 {calls + 1}: {name}\n인자: {args.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })}");
                var toolTimer = System.Diagnostics.Stopwatch.StartNew();
                var result = await _mcp.CallToolAsync(name, args, agentTimeout.Token);
                onToolLog?.Invoke($"Tool 실행 시간: {toolTimer.ElapsedMilliseconds} ms · {name}");
                onToolLog?.Invoke($"결과: {result}");
                messages.Add(CreateToolResultMessage(name, call, result));
                if (IsBusinessTool(name) && GetSuccess(result) == false)
                {
                    using var errorDocument = JsonDocument.Parse(result);
                    var errorMessage = GetString(errorDocument.RootElement, "errorMessage") ?? "업무 조회 도구가 실패했습니다.";
                    onToolLog?.Invoke($"업무 조회 실패를 AI의 추측으로 바꾸지 않고 그대로 반환: {errorMessage}");
                    return $"조회하지 못했습니다: {errorMessage}";
                }
                if (fastMode && requested.Count == 1 && FastCompletionToolNames.Contains(name) && GetSuccess(result) == true)
                {
                    var fastAnswer = FormatFastResult(name, args, result);
                    messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = fastAnswer });
                    onStreamingText?.Invoke(fastAnswer);
                    onToolLog?.Invoke($"Fast Mode 완료: 1회 AI 호출, 1회 MCP 호출, AI 후속 호출 없음 · 총 {started.ElapsedMilliseconds} ms");
                    return fastAnswer;
                }
                if (fastMode && requested.Count == 1 && IsBusinessTool(name) && GetSuccess(result) == true)
                {
                    if (name == "mdiform_search_transaction")
                        session.LastMdiFormParameters = new JsonObject
                        {
                            ["storeName"] = args["storeName"]?.DeepClone(),
                            ["transactionNo"] = args["transactionNo"]?.DeepClone(),
                            ["posNo"] = args["posNo"]?.DeepClone()
                        };
                    var fastAnswer = FormatFastResult(name, args, result);
                    messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = fastAnswer });
                    onStreamingText?.Invoke(fastAnswer);
                    onToolLog?.Invoke($"Business Fast Mode 완료: 1회 AI 호출, 1회 MCP 호출 · 총 {started.ElapsedMilliseconds} ms");
                    return fastAnswer;
                }
                fastMode = false;
                if (GetSuccess(result) == false && ++failures >= 3)
                    return "세 번의 도구 실행이 실패했습니다. 작업을 중단했습니다. 자세한 내용은 Execution Log를 확인하세요.";
                calls++;
                if (started.Elapsed >= TimeSpan.FromSeconds(120)) break;
            }
        }
        if (calls >= 15 || modelTurns >= 12) return "Agent 반복 호출 제한에 도달했습니다. 일부 단계가 완료되지 않았습니다.";
        if (started.Elapsed >= TimeSpan.FromSeconds(120)) return "작업 실행 시간 제한에 도달했습니다.";
        return "작업이 완료되지 않았습니다.";
    }

    private static void LogAiMetrics(OllamaMetrics? metrics, long wallMilliseconds, int messageCount, int toolCount, Action<string>? log)
    {
        if (metrics is null)
        {
            log?.Invoke($"AI 요청 왕복 시간: {wallMilliseconds} ms · 메시지 {messageCount}개 · Tool 스키마 {toolCount}개");
            return;
        }

        static long Ms(long nanoseconds) => nanoseconds / 1_000_000;
        var firstResponse = metrics.TimeToFirstResponseMilliseconds is long firstMilliseconds
            ? $"첫 응답 조각 {firstMilliseconds} ms"
            : "첫 응답 조각 시간 미제공";
        log?.Invoke($"Ollama {metrics.RequestMode} 요청 왕복 {wallMilliseconds} ms · 서버 모델 처리 {Ms(metrics.TotalDurationNanoseconds)} ms " +
                    $"(로딩 {Ms(metrics.LoadDurationNanoseconds)}, 입력 {Ms(metrics.PromptEvaluationDurationNanoseconds)}, 생성 {Ms(metrics.GenerationDurationNanoseconds)} ms) · " +
                    $"HTTP 헤더 {metrics.HttpHeadersMilliseconds}, Body {metrics.BodyReadMilliseconds}, JSON 직렬화 {metrics.JsonSerializationMilliseconds}, JSON 파싱 {metrics.JsonParsingMilliseconds}, UI 콜백 {metrics.UiCallbackMilliseconds} ms/{metrics.UiCallbackCount}회 · " +
                    $"첫 데이터 {firstResponse} · think=false JSON 포함={metrics.ThinkFalseSerialized}, thinking 문자={metrics.ThinkingCharacters} · " +
                    $"num_ctx={metrics.NumContext}, num_predict={metrics.NumPredict}, temperature={metrics.Temperature:0.##}, 전송 JSON={metrics.SerializedBodyBytes:N0} bytes · " +
                    $"입력 토큰 {metrics.PromptTokenCount}, 출력 토큰 {metrics.GeneratedTokenCount} · 메시지 {messageCount}개 · Tool 스키마 {toolCount}개");
    }

    private JsonArray BuildToolSchemas(HashSet<string> availableToolNames, bool allowExpansion)
    {
        var schemas = new JsonArray();
        foreach (var name in availableToolNames)
        {
            if (_mcpToolSchemas.TryGetValue(name, out var schema)) schemas.Add(schema.DeepClone());
            else if (_workflowSchemas.TryGetValue(name, out var workflowSchema)) schemas.Add(workflowSchema.DeepClone());
        }
        if (allowExpansion) schemas.Add(ExpandToolsSchema.DeepClone());
        return schemas;
    }

    private void AddIfAvailable(string name, HashSet<string> availableToolNames)
    {
        if (_mcpToolSchemas.ContainsKey(name)) availableToolNames.Add(name);
    }

    private int AddToolGroup(string group, HashSet<string> availableToolNames)
    {
        var before = availableToolNames.Count;
        if (group == "all")
        {
            foreach (var name in _mcpToolSchemas.Keys) availableToolNames.Add(name);
            foreach (var name in _workflowSchemas.Keys) availableToolNames.Add(name);
        }
        else if (ToolGroups.TryGetValue(group, out var names))
        {
            foreach (var name in names) AddIfAvailable(name, availableToolNames);
            if (group == "business")
                foreach (var name in _mcpToolSchemas.Keys.Where(IsBusinessTool)) availableToolNames.Add(name);
            if (group == "workflow")
            {
                AddIfAvailable("get_workflow_list", availableToolNames);
                AddIfAvailable("execute_workflow", availableToolNames);
                foreach (var name in _workflowSchemas.Keys) availableToolNames.Add(name);
            }
        }
        return availableToolNames.Count - before;
    }

    private static JsonObject CreateExpandToolsSchema() => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = "request_tool_group",
            ["description"] = "현재 Tool 목록에 필요한 기능이 없으면 추가 도구 그룹을 활성화합니다. programs=프로그램 검색, system=PowerShell/Windows 정보, windows=창 제어, ui=화면/UI 자동화, business=등록된 업무 도구, workflow=저장 Workflow, all=전체.",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["group"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("programs", "system", "windows", "ui", "business", "workflow", "all") }
                },
                ["required"] = new JsonArray("group"),
                ["additionalProperties"] = false
            }
        }
    };

    private static Dictionary<string, JsonObject> CreateWorkflowSchemas(Dictionary<string, JsonObject> workflows) =>
        workflows.ToDictionary(item => item.Key, item => CreateWorkflowSchema(item.Key, item.Value), StringComparer.Ordinal);

    private static JsonObject CreateToolResultMessage(string name, JsonNode? call, string content)
    {
        var result = new JsonObject { ["role"] = "tool", ["tool_name"] = name, ["content"] = content };
        if (call?["id"]?.GetValue<string>() is { Length: > 0 } callId) result["tool_call_id"] = callId;
        return result;
    }

    private static void EnsureToolCallIds(JsonObject message)
    {
        if (message["tool_calls"] is not JsonArray calls) return;
        foreach (var call in calls.OfType<JsonObject>())
            if (string.IsNullOrWhiteSpace(call["id"]?.GetValue<string>())) call["id"] = "call_" + Guid.NewGuid().ToString("N");
    }

    private static bool TryPromoteStructuredToolCall(JsonObject message, HashSet<string> availableToolNames, out string toolName)
    {
        toolName = "";
        if (message["tool_calls"] is JsonArray { Count: > 0 } || message["content"]?.GetValue<string>() is not { } content)
            return false;

        try
        {
            if (JsonNode.Parse(content.Trim()) is not JsonObject envelope)
                return false;
            var name = envelope["name"]?.GetValue<string>();
            var arguments = envelope["arguments"] as JsonObject ?? envelope["parameters"] as JsonObject;
            if (string.IsNullOrWhiteSpace(name) || arguments is null || !availableToolNames.Contains(name))
                return false;

            message["content"] = "";
            message["tool_calls"] = new JsonArray(new JsonObject
            {
                ["id"] = "call_" + Guid.NewGuid().ToString("N"),
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = name,
                    ["arguments"] = arguments.DeepClone()
                }
            });
            toolName = name;
            return true;
        }
        catch (JsonException)
        {
            return TryPromoteRecoverableMdiSearch(message, content, availableToolNames, out toolName);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool TryPromoteRecoverableMdiSearch(JsonObject message, string content, HashSet<string> availableToolNames, out string toolName)
    {
        toolName = "";
        const string recoverableTool = "mdiform_search_transaction";
        if (!availableToolNames.Contains(recoverableTool) ||
            !System.Text.RegularExpressions.Regex.IsMatch(content.TrimStart(), @"^\{\s*""name""\s*:\s*""mdiform_search_transaction""\s*,\s*""parameters""\s*:", System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            return false;

        message["content"] = "";
        message["tool_calls"] = new JsonArray(new JsonObject
        {
            ["id"] = "call_" + Guid.NewGuid().ToString("N"),
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = recoverableTool,
                ["arguments"] = new JsonObject()
            }
        });
        toolName = recoverableTool;
        return true;
    }

    private static void CompactConversationHistory(JsonArray messages, Action<string>? log)
    {
        if (messages.Count <= 1) return;
        var systemMessage = messages.OfType<JsonObject>().FirstOrDefault(message => message["role"]?.GetValue<string>() == "system")?.DeepClone();
        var history = messages.OfType<JsonObject>()
            .Where(message => message["role"]?.GetValue<string>() is "user" or "assistant" && message["tool_calls"] is null)
            .TakeLast(8)
            .Select(message => message.DeepClone())
            .ToArray();
        var oldCount = messages.Count;
        messages.Clear();
        if (systemMessage is not null) messages.Add(systemMessage);
        foreach (var message in history) messages.Add(message);
        if (oldCount != messages.Count) log?.Invoke($"대화 컨텍스트 압축: {oldCount} → {messages.Count}개 메시지 (Tool 결과/이전 Tool Call 제거)");
    }

    private static string FormatFastResult(string name, JsonObject arguments, string result)
    {
        using var document = JsonDocument.Parse(result);
        var root = document.RootElement;
        if (!GetSuccess(result).GetValueOrDefault())
            return GetString(root, "errorMessage") ?? "요청한 작업이 완료되지 않았습니다.";

        return name switch
        {
            "start_program" => $"{arguments["programName"]?.GetValue<string>() ?? "프로그램"} 실행을 확인했습니다" +
                                (GetInt32(root, "processId") is int pid ? $" (PID {pid})" : "") + ".",
            "close_program" => GetString(root, "message") ?? "프로그램 종료를 요청했습니다.",
            "open_windows_settings" => $"Windows {GetString(root, "page") ?? arguments["page"]?.GetValue<string>() ?? "설정"} 화면 실행을 확인했습니다.",
            "get_system_info" => FormatSystemInfo(root),
            "get_installed_programs" => FormatNameList(root, "programs", "설치된 프로그램"),
            "get_running_processes" => FormatNameList(root, "processes", "실행 중인 프로세스"),
            "execute_powershell" => GetString(root, "standardOutput")?.Trim() is { Length: > 0 } output ? output : "PowerShell 명령이 실행되었습니다.",
            "mdiform_search_transaction" => $"거래 조회 완료{(GetBoolean(root, "isMock") == true ? " (Mock 데이터)" : "")} · 결과 {GetInt32(root, "rowCount") ?? 0}건" + (GetBoolean(root, "isPartialResult") == true ? " (화면 노출 범위)" : ""),
            "mdiform_query_table" => $"{GetString(root, "query") ?? arguments["tableName"]?.GetValue<string>() ?? "테이블"} 조회 결과 {GetInt32(root, "rowCount") ?? 0}행{(GetBoolean(root, "isMock") == true ? " (Mock 데이터)" : "")}" + (GetBoolean(root, "isPartialResult") == true ? " (화면 노출 범위)" : ""),
            _ => "요청한 작업이 완료되었습니다."
        };
    }

    private static bool IsBusinessTool(string name) => name.StartsWith("mdiform_", StringComparison.Ordinal) || name.StartsWith("business_", StringComparison.Ordinal);

    private static string FormatSystemInfo(JsonElement root)
    {
        var lines = new List<string>();
        if (GetString(root, "computerName") is { } computer) lines.Add($"컴퓨터: {computer}");
        if (TryGetProperty(root, "memory", out var memory))
        {
            var total = GetInt64(memory, "totalPhysicalBytes");
            var free = GetInt64(memory, "availablePhysicalBytes");
            if (total is > 0 && free is > 0) lines.Add($"RAM: 총 {FormatBytes(total)}, 사용 가능 {FormatBytes(free)}");
        }
        if (TryGetProperty(root, "disks", out var disks) && disks.ValueKind == JsonValueKind.Array)
        foreach (var disk in disks.EnumerateArray())
        {
            var name = GetString(disk, "name") ?? "드라이브";
            var total = GetInt64(disk, "totalBytes");
            var free = GetInt64(disk, "freeBytes");
            if (total is > 0) lines.Add($"{name} 전체 {FormatBytes(total)}, 남음 {FormatBytes(free)}");
        }
        if (TryGetProperty(root, "ipAddresses", out var addresses) && addresses.ValueKind == JsonValueKind.Array)
            lines.Add("IPv4: " + string.Join(", ", addresses.EnumerateArray().Select(item => item.GetString()).Where(item => !string.IsNullOrWhiteSpace(item))));
        return lines.Count == 0 ? "시스템 정보를 조회했습니다." : string.Join(Environment.NewLine, lines);
    }

    private static string FormatNameList(JsonElement root, string property, string title)
    {
        if (!TryGetProperty(root, property, out var rows) || rows.ValueKind != JsonValueKind.Array) return $"{title}을 조회했습니다.";
        var names = rows.EnumerateArray().Select(row => GetString(row, "name") ?? GetString(row, "Name"))
            .Where(name => !string.IsNullOrWhiteSpace(name)).Take(12).ToArray();
        var count = rows.GetArrayLength();
        return names.Length == 0 ? $"{title}: {count}개" : $"{title} {count}개: {string.Join(", ", names)}";
    }

    private static string FormatBytes(long bytes) => $"{bytes / (1024d * 1024 * 1024):N1} GB";

    private static string? GetString(JsonElement element, string name) =>
        TryGetProperty(element, name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? GetInt32(JsonElement element, string name) =>
        TryGetProperty(element, name, out var value) && value.TryGetInt32(out var result) ? result : null;

    private static long GetInt64(JsonElement element, string name) =>
        TryGetProperty(element, name, out var value) && value.TryGetInt64(out var result) ? result : 0;

    private static bool? GetBoolean(JsonElement element, string name) =>
        TryGetProperty(element, name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        foreach (var property in element.EnumerateObject())
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) { value = property.Value; return true; }
        value = default;
        return false;
    }

    private string? BuildMissingWorkflowQuestion(string prompt, AgentSession session)
    {
        var normalizedPrompt = NormalizePhrase(prompt);
        var matching = _workflowTools.Values.Where(workflow =>
        {
            var aliases = new List<string> { workflow["name"]?.GetValue<string>() ?? "" };
            if (workflow["aliases"] is JsonArray aliasArray)
                aliases.AddRange(aliasArray.Select(item => item?.GetValue<string>() ?? ""));
            return aliases.Any(alias => NormalizePhrase(alias) is { Length: > 0 } normalized && normalizedPrompt.Contains(normalized, StringComparison.Ordinal));
        }).ToArray();
        if (matching.Length != 1) return null;

        var workflow = matching[0];
        var workflowId = workflow["id"]?.GetValue<string>();
        var values = workflowId == session.LastWorkflowId ? session.LastWorkflowParameters : new JsonObject();
        var missing = new List<string>();
        if (workflow["parameters"] is JsonArray definitions)
        foreach (var parameter in definitions.OfType<JsonObject>())
        {
            if (parameter["required"]?.GetValue<bool>() != true) continue;
            var name = parameter["name"]?.GetValue<string>() ?? "";
            var hasDefault = parameter["defaultValue"] is JsonValue defaultValue && defaultValue.ToJsonString() != "null";
            if (values[name] is null && !hasDefault) missing.Add(name);
        }
        if (missing.Count == 0) return null;
        var labels = missing.Select(name =>
        {
            var definition = workflow["parameters"]!.AsArray().OfType<JsonObject>().First(item => item["name"]?.GetValue<string>() == name);
            var description = definition["description"]?.GetValue<string>();
            return string.IsNullOrWhiteSpace(description) ? name : $"{name} ({description})";
        });
        return $"{workflow["name"]?.GetValue<string>()} 실행에 필요한 값을 알려주세요: {string.Join(", ", labels)}. 등록된 업무 규칙에 없는 값이나 예시는 임의로 만들지 않습니다.";
    }

    private static string NormalizePhrase(string value) => new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static bool ExplicitlyRequestsPowerShell(string prompt) =>
        prompt.Contains("powershell", StringComparison.OrdinalIgnoreCase) ||
        prompt.Contains("파워셸", StringComparison.OrdinalIgnoreCase) ||
        prompt.Contains("파워쉘", StringComparison.OrdinalIgnoreCase);

    private async Task<(string ToolResult, string? FinalAnswer)> ExecuteWorkflowAsync(string toolName, JsonObject workflow,
        JsonObject supplied, AgentSession session, Action<string>? log, CancellationToken cancellationToken)
    {
        var workflowId = workflow["id"]?.GetValue<string>() ?? "";
        var parameters = session.LastWorkflowId == workflowId ? (JsonObject)session.LastWorkflowParameters.DeepClone() : new JsonObject();
        foreach (var (key, value) in supplied) parameters[key] = value?.DeepClone();

        var missing = new List<string>();
        if (workflow["parameters"] is JsonArray definitions)
        foreach (var definition in definitions.OfType<JsonObject>())
        {
            var key = definition["name"]?.GetValue<string>() ?? "";
            if (string.IsNullOrWhiteSpace(key)) continue;
            if (parameters[key] is null && definition["defaultValue"] is JsonValue defaultValue && defaultValue.TryGetValue<string>(out var defaultText))
                parameters[key] = ConvertDefault(definition["type"]?.GetValue<string>() ?? "string", defaultText);
            if (parameters[key] is JsonNode rawValue && definition["lookupWorkflowId"]?.GetValue<string>() is { Length: > 0 } lookupId)
            {
                var lookupWorkflow = _workflowTools.Values.FirstOrDefault(item => item["id"]?.GetValue<string>() == lookupId);
                var lookupInput = definition["lookupInputParameter"]?.GetValue<string>();
                if (lookupWorkflow is null || string.IsNullOrWhiteSpace(lookupInput))
                    return (JsonSerializer.Serialize(new { success = false, errorMessage = $"{key} 값 조회 Workflow가 설정되지 않았습니다." }, DisplayJsonOptions),
                        $"{key}의 실제 업무 코드 조회 Workflow를 찾지 못했습니다. 정확한 {key}를 알려주세요.");
                var resolverArguments = new JsonObject { ["workflowId"] = lookupId, ["parameters"] = new JsonObject { [lookupInput] = rawValue.DeepClone() } };
                log?.Invoke($"업무 값 Lookup: {lookupId}\nMCP execute_workflow 호출 JSON: {resolverArguments.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = DisplayJsonOptions.Encoder })}");
                var lookupResult = await _mcp.CallToolAsync("execute_workflow", resolverArguments, cancellationToken);
                log?.Invoke($"Lookup 결과: {lookupResult}");
                if (GetSuccess(lookupResult) != true)
                    return (lookupResult, $"입력한 {key} 값을 업무 마스터에서 찾지 못했습니다. 정확한 {key}를 확인해 주세요.");
                var outputPath = definition["lookupOutputPath"]?.GetValue<string>();
                var resolved = ResolveJsonPath(lookupResult, outputPath);
                if (resolved is null)
                    return (JsonSerializer.Serialize(new { success = false, errorMessage = "Lookup Workflow에서 코드 결과를 찾지 못했습니다." }, DisplayJsonOptions),
                        $"입력한 {key}에 대한 실제 코드 결과가 없습니다. 정확한 {key}를 확인해 주세요.");
                parameters[key] = resolved;
            }
            if (parameters[key] is null && definition["required"]?.GetValue<bool>() == true) missing.Add(key);
        }

        if (missing.Count > 0)
        {
            var parameterDefinitions = workflow["parameters"]!.AsArray().OfType<JsonObject>();
            var questions = missing.Select(key =>
            {
                var definition = parameterDefinitions.First(item => item["name"]?.GetValue<string>() == key);
                return $"{key} ({definition["description"]?.GetValue<string>() ?? definition["type"]?.GetValue<string>() ?? "값"})";
            });
            var answer = $"{workflow["name"]?.GetValue<string>()} 실행에 필요한 값을 알려주세요: {string.Join(", ", questions)}.";
            var failure = JsonSerializer.Serialize(new { success = false, missingParameters = missing }, DisplayJsonOptions);
            log?.Invoke($"Workflow {workflowId} 필수 파라미터 누락: {string.Join(", ", missing)}");
            return (failure, answer);
        }

        if (!ValidateWorkflowArguments(workflow, parameters, out var validationError))
            return (JsonSerializer.Serialize(new { success = false, errorMessage = validationError }, DisplayJsonOptions), null);

        var toolArguments = new JsonObject { ["workflowId"] = workflowId, ["parameters"] = parameters.DeepClone() };
        log?.Invoke($"Workflow Tool: {toolName}\nMCP execute_workflow 호출 JSON: {toolArguments.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = DisplayJsonOptions.Encoder })}");
        var result = await _mcp.CallToolAsync("execute_workflow", toolArguments, cancellationToken);
        log?.Invoke($"Workflow 결과: {result}");
        if (GetSuccess(result) == true)
        {
            session.LastWorkflowId = workflowId;
            session.LastWorkflowParameters = (JsonObject)parameters.DeepClone();
        }
        return (result, null);
    }

    private static bool ValidateWorkflowArguments(JsonObject workflow, JsonObject parameters, out string error)
    {
        if (workflow["parameters"] is JsonArray definitions)
        foreach (var definition in definitions.OfType<JsonObject>())
        {
            var name = definition["name"]?.GetValue<string>() ?? "";
            if (parameters[name] is not JsonValue value) continue;
            var type = definition["type"]?.GetValue<string>()?.ToLowerInvariant() ?? "string";
            var kind = value.GetValueKind();
            var valid = type switch
            {
                "string" or "identifier" => kind == JsonValueKind.String,
                "date" => kind == JsonValueKind.String && DateOnly.TryParse(value.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _),
                "integer" => kind == JsonValueKind.Number && value.TryGetValue<int>(out _),
                "number" => kind == JsonValueKind.Number,
                "boolean" or "bool" => kind is JsonValueKind.True or JsonValueKind.False,
                _ => false
            };
            if (!valid) { error = $"{name} 값이 등록된 형식({type})과 일치하지 않습니다."; return false; }
        }
        error = "";
        return true;
    }

    private static JsonNode? ConvertDefault(string type, string value) => type.ToLowerInvariant() switch
    {
        "integer" when int.TryParse(value, out var integer) => JsonValue.Create(integer),
        "number" when double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number) => JsonValue.Create(number),
        "boolean" or "bool" when bool.TryParse(value, out var boolean) => JsonValue.Create(boolean),
        _ => JsonValue.Create(value)
    };

    private static bool? GetSuccess(string result)
    {
        try { using var json = JsonDocument.Parse(result); return TryGetProperty(json.RootElement, "success", out var success) && success.ValueKind is JsonValueKind.True or JsonValueKind.False ? success.GetBoolean() : null; }
        catch (JsonException) { return null; }
    }

    private static JsonNode? ResolveJsonPath(string json, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var node = JsonNode.Parse(json);
            foreach (var part in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
                node = node is JsonObject obj ? obj[part] : null;
            return node?.DeepClone();
        }
        catch (JsonException) { return null; }
    }

    private static Dictionary<string, JsonObject> ParseWorkflowTools(string json)
    {
        var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        try
        {
            var root = JsonNode.Parse(json)?.AsObject();
            if (root?["workflows"] is not JsonArray workflows) return result;
            foreach (var workflow in workflows.OfType<JsonObject>())
            {
                var id = workflow["id"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(id)) continue;
                var toolName = "workflow_" + new string(id.Select(character => char.IsLetterOrDigit(character) || character == '_' ? character : '_').ToArray());
                if (!result.ContainsKey(toolName)) result.Add(toolName, (JsonObject)workflow.DeepClone());
            }
        }
        catch (JsonException) { }
        return result;
    }

    private static JsonObject CreateWorkflowSchema(string toolName, JsonObject workflow)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        if (workflow["parameters"] is JsonArray definitions)
        foreach (var parameter in definitions.OfType<JsonObject>())
        {
            var name = parameter["name"]?.GetValue<string>() ?? "";
            if (name.Length == 0) continue;
            var type = parameter["type"]?.GetValue<string>()?.ToLowerInvariant() ?? "string";
            var jsonType = type switch { "number" or "integer" => "number", "boolean" or "bool" => "boolean", _ => "string" };
            var detail = parameter["description"]?.GetValue<string>() ?? "";
            if (parameter["lookupWorkflowId"]?.GetValue<string>() is { Length: > 0 })
                detail += " 사용자가 이름이나 별칭을 주면 등록된 실제 업무 Lookup Workflow로 코드를 확인합니다. 값을 코드로 임의 변환하지 마세요.";
            var terms = parameter["businessTerms"]?.AsArray().Select(item => item?.GetValue<string>()).Where(item => !string.IsNullOrWhiteSpace(item)).ToArray() ?? [];
            var aliases = parameter["aliases"]?.AsArray().Select(item => item?.GetValue<string>()).Where(item => !string.IsNullOrWhiteSpace(item)).ToArray() ?? [];
            if (terms.Length > 0) detail += " 업무 용어: " + string.Join(", ", terms!);
            if (aliases.Length > 0) detail += " 별칭: " + string.Join(", ", aliases!);
            if (jsonType == "string") detail += " 문자열로 유지하며 앞자리 0을 보존하세요.";
            var property = new JsonObject { ["type"] = jsonType, ["description"] = detail };
            if (parameter["defaultValue"] is JsonValue defaultValue && defaultValue.TryGetValue<string>(out var defaultText))
                property["default"] = ConvertDefault(type, defaultText);
            properties[name] = property;
            if (parameter["required"]?.GetValue<bool>() == true) required.Add(name);
        }
        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties, ["additionalProperties"] = false };
        if (required.Count > 0) schema["required"] = required;
        var aliasesText = workflow["aliases"]?.AsArray().Select(item => item?.GetValue<string>()).Where(item => !string.IsNullOrWhiteSpace(item)).ToArray() ?? [];
        var description = workflow["description"]?.GetValue<string>() ?? "";
        if (aliasesText.Length > 0) description += " 요청 별칭: " + string.Join(", ", aliasesText!);
        return new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = toolName, ["description"] = description, ["parameters"] = schema } };
    }

    private static JsonObject ToOllamaTool(McpClientTool tool)
    {
        var schema = JsonSerializer.SerializeToNode(tool.ProtocolTool.InputSchema) as JsonObject ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
        return new JsonObject { ["type"] = "function", ["function"] = new JsonObject
        {
            ["name"] = tool.Name, ["description"] = tool.Description ?? "", ["parameters"] = schema
        }};
    }

    public async ValueTask DisposeAsync()
    {
        _provider.Dispose();
        await _mcp.DisposeAsync();
    }
}

using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

/// <summary>JSON Workflow 저장/검증/실행을 맡습니다. Workflow는 허용된 MCP 도구만 순서대로 호출합니다.</summary>
[McpServerToolType]
public static class WorkflowEngine
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly string StoragePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AutoMation", "Workflows");
    private static readonly HashSet<string> AllowedStepTools = new(StringComparer.Ordinal)
    {
        "get_window_list", "find_program", "start_program", "get_running_processes", "get_system_info",
        "get_ui_tree", "activate_window", "click_element", "set_element_text", "get_element_text",
        "read_grid_data", "capture_window", "press_key", "type_text", "wait_for_element", "wait_for_window", "open_windows_settings",
        "validate_powershell", "execute_powershell"
    };

    public sealed class Definition
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public int Version { get; set; } = 1;
        public List<string> Aliases { get; set; } = [];
        public List<Parameter> Parameters { get; set; } = [];
        public List<Step> Steps { get; set; } = [];
    }
    public sealed class Parameter
    {
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public string Type { get; set; } = "string";
        public bool Required { get; set; }
        public string? DefaultValue { get; set; }
        public List<string> Aliases { get; set; } = [];
        public List<string> BusinessTerms { get; set; } = [];
        public string? LookupWorkflowId { get; set; }
        public string? LookupInputParameter { get; set; }
        public string? LookupOutputPath { get; set; }
    }
    public sealed class Step
    {
        public string Id { get; set; } = "";
        public string Tool { get; set; } = "";
        public Dictionary<string, JsonElement> Arguments { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string? OutputVariable { get; set; }
        public int TimeoutMilliseconds { get; set; } = 30000;
    }

    public static IReadOnlyList<Definition> GetDefinitions()
    {
        if (!Directory.Exists(StoragePath)) return [];
        var definitions = new List<Definition>();
        foreach (var file in Directory.EnumerateFiles(StoragePath, "*.json"))
        {
            try
            {
                var definition = JsonSerializer.Deserialize<Definition>(File.ReadAllText(file), JsonOptions);
                if (definition is not null && !string.IsNullOrWhiteSpace(definition.Id) &&
                    definition.Id.Length <= 80 && definition.Id.All(character => char.IsLetterOrDigit(character) || character is '_' or '-') &&
                    !string.IsNullOrWhiteSpace(definition.Name)) definitions.Add(definition);
            }
            catch { }
        }
        return definitions;
    }

    [McpServerTool(Name = "get_workflow_list")]
    [Description("LocalAppData\\AutoMation\\Workflows에 등록된 JSON 업무 Workflow와 파라미터 이름/설명/형식/필수 여부/별칭을 반환합니다.")]
    public static object GetWorkflowList() => new
    {
        success = true,
        workflows = GetDefinitions().Select(definition => new
        {
            definition.Id, definition.Name, definition.Description, definition.Version, definition.Aliases,
            parameters = definition.Parameters.Select(parameter => new { parameter.Name, parameter.Description, parameter.Type, parameter.Required, parameter.DefaultValue, parameter.Aliases, parameter.BusinessTerms, parameter.LookupWorkflowId, parameter.LookupInputParameter, parameter.LookupOutputPath }),
            stepCount = definition.Steps.Count
        })
    };

    [McpServerTool(Name = "execute_workflow")]
    [Description("등록된 Workflow를 형식 검증된 파라미터로 실행합니다. 이 도구는 Agent가 등록 Workflow별 동적 JSON Schema를 제시할 때 내부 연결 용도로 사용합니다.")]
    public static async Task<object> ExecuteWorkflow(string workflowId, JsonElement parameters, CancellationToken cancellationToken)
    {
        var definition = GetDefinitions().FirstOrDefault(item => item.Id.Equals(workflowId, StringComparison.OrdinalIgnoreCase));
        if (definition is null) return new { success = false, workflowId, errorMessage = "Workflow를 찾을 수 없습니다." };
        if (definition.Steps.Count == 0) return new { success = false, workflowId, errorMessage = "Workflow에 실행 단계가 없습니다." };
        if (parameters.ValueKind != JsonValueKind.Object) return new { success = false, workflowId, errorMessage = "파라미터는 JSON object여야 합니다." };

        var input = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parameters.GetRawText(), JsonOptions) ?? new(StringComparer.OrdinalIgnoreCase);
        var accepted = definition.Parameters.Select(parameter => parameter.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unknown = input.Keys.Where(key => !accepted.Contains(key)).ToArray();
        if (unknown.Length > 0) return new { success = false, workflowId, errorMessage = "등록되지 않은 파라미터가 있습니다.", unknownParameters = unknown };

        var values = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
        var missing = new List<Parameter>();
        foreach (var parameter in definition.Parameters)
        {
            JsonNode? value = input.TryGetValue(parameter.Name, out var supplied) ? JsonNode.Parse(supplied.GetRawText()) : null;
            if (value is null && parameter.DefaultValue is not null) value = ParseDefault(parameter.Type, parameter.DefaultValue);
            if (value is null && parameter.Required) { missing.Add(parameter); continue; }
            if (value is not null && !ValidateType(parameter.Type, value))
                return new { success = false, workflowId, errorMessage = $"{parameter.Name} 파라미터 형식이 {parameter.Type}과 일치하지 않습니다." };
            values[parameter.Name] = value;
        }
        if (missing.Count > 0)
            return new { success = false, workflowId, errorMessage = "필수 업무 입력이 누락되었습니다. 누락한 값을 사용자에게 질문하세요.", missingParameters = missing.Select(parameter => new { parameter.Name, parameter.Description, parameter.Type, parameter.Aliases, parameter.BusinessTerms }) };

        var variables = new Dictionary<string, JsonNode?>(values, StringComparer.OrdinalIgnoreCase);
        var execution = new List<object>();
        foreach (var step in definition.Steps)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!AllowedStepTools.Contains(step.Tool))
                return new { success = false, workflowId, failedStepId = step.Id, errorMessage = $"Workflow 단계에 허용되지 않은 MCP Tool이 있습니다: {step.Tool}", steps = execution };
            if (step.TimeoutMilliseconds is < 100 or > 120000)
                return new { success = false, workflowId, failedStepId = step.Id, errorMessage = "단계 timeout은 100~120000ms 범위여야 합니다.", steps = execution };
            using var stepTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            stepTimeout.CancelAfter(step.TimeoutMilliseconds);
            try
            {
                var args = new JsonObject();
                foreach (var (name, raw) in step.Arguments)
                    args[name] = ReplaceTokens(JsonNode.Parse(raw.GetRawText()), variables);
                var result = await InvokeAllowedToolAsync(step.Tool, args, stepTimeout.Token);
                var resultNode = JsonSerializer.SerializeToNode(result, JsonOptions);
                execution.Add(new { step.Id, step.Tool, success = ReadSuccess(resultNode), result = resultNode });
                if (ReadSuccess(resultNode) == false) return new { success = false, workflowId, failedStepId = step.Id, errorMessage = "Workflow 단계 실행이 실패했습니다.", steps = execution };
                if (!string.IsNullOrWhiteSpace(step.OutputVariable)) variables[step.OutputVariable] = resultNode;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new { success = false, workflowId, failedStepId = step.Id, errorMessage = "Workflow 단계 timeout이 발생했습니다.", steps = execution };
            }
            catch (Exception ex)
            {
                return new { success = false, workflowId, failedStepId = step.Id, errorMessage = ex.Message, steps = execution };
            }
        }
        return new { success = true, workflowId, workflowName = definition.Name, steps = execution, outputVariables = variables };
    }

    private static bool ValidateType(string type, JsonNode node)
    {
        var value = node.GetValueKind();
        return type.ToLowerInvariant() switch
        {
            "string" or "identifier" => value == JsonValueKind.String,
            "date" => value == JsonValueKind.String && DateOnly.TryParse(node.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _),
            "number" => value == JsonValueKind.Number,
            "integer" => value == JsonValueKind.Number && node.GetValue<double>() % 1 == 0,
            "boolean" or "bool" => value is JsonValueKind.True or JsonValueKind.False,
            _ => false
        };
    }

    private static JsonNode? ParseDefault(string type, string value) => type.ToLowerInvariant() switch
    {
        "integer" when int.TryParse(value, out var integer) => JsonValue.Create(integer),
        "number" when double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number) => JsonValue.Create(number),
        "boolean" or "bool" when bool.TryParse(value, out var boolean) => JsonValue.Create(boolean),
        _ => JsonValue.Create(value)
    };

    private static JsonNode? ReplaceTokens(JsonNode? node, IReadOnlyDictionary<string, JsonNode?> variables)
    {
        if (node is JsonObject obj)
        {
            var copy = new JsonObject();
            foreach (var (key, value) in obj) copy[key] = ReplaceTokens(value, variables);
            return copy;
        }
        if (node is JsonArray array) return new JsonArray(array.Select(item => ReplaceTokens(item, variables)).ToArray());
        if (node is not JsonValue jsonValue || !jsonValue.TryGetValue<string>(out var text) || text is null) return node?.DeepClone();
        if (text.StartsWith("{{", StringComparison.Ordinal) && text.EndsWith("}}", StringComparison.Ordinal))
            return ResolveVariable(text[2..^2], variables)?.DeepClone();
        var replaced = Regex.Replace(text, "\\{\\{([^{}]+)\\}\\}", match =>
        {
            var value = ResolveVariable(match.Groups[1].Value, variables);
            return value is JsonValue ? value.ToString() : value?.ToJsonString() ?? "";
        });
        return JsonValue.Create(replaced);
    }

    private static JsonNode? ResolveVariable(string path, IReadOnlyDictionary<string, JsonNode?> variables)
    {
        var parts = Regex.Matches(path, @"[^.\[\]]+|\[(\d+)\]").Select(match => match.Value.Trim('[', ']')).ToArray();
        if (parts.Length == 0 || !variables.TryGetValue(parts[0], out var current)) return null;
        for (var index = 1; index < parts.Length && current is not null; index++)
            current = int.TryParse(parts[index], out var arrayIndex) && current is JsonArray array
                ? arrayIndex >= 0 && arrayIndex < array.Count ? array[arrayIndex] : null
                : current is JsonObject obj ? obj[parts[index]] : null;
        return current;
    }

    private static bool? ReadSuccess(JsonNode? result) => result is JsonObject obj && obj["success"] is JsonValue success && success.TryGetValue<bool>(out var value) ? value : true;

    private static async Task<object?> InvokeAllowedToolAsync(string toolName, JsonObject args, CancellationToken cancellationToken)
    {
        var methods = new Dictionary<string, (Type Type, string Method)>(StringComparer.Ordinal)
        {
            ["get_window_list"] = (typeof(WindowsTools), "GetWindowList"), ["find_program"] = (typeof(WindowsTools), "FindProgram"),
            ["start_program"] = (typeof(WindowsTools), "StartProgram"), ["get_running_processes"] = (typeof(WindowsTools), "GetRunningProcesses"),
            ["get_system_info"] = (typeof(WindowsTools), "GetSystemInfo"), ["get_ui_tree"] = (typeof(WindowsTools), "GetUiTree"),
            ["activate_window"] = (typeof(WindowsTools), "ActivateWindow"), ["click_element"] = (typeof(WindowsTools), "ClickElement"),
            ["set_element_text"] = (typeof(WindowsTools), "SetElementText"), ["get_element_text"] = (typeof(WindowsTools), "GetElementText"),
            ["read_grid_data"] = (typeof(WindowsTools), "ReadGridData"), ["wait_for_element"] = (typeof(WindowsTools), "WaitForElement"),
            ["wait_for_window"] = (typeof(WindowsTools), "WaitForWindow"), ["capture_window"] = (typeof(WindowsTools), "CaptureWindow"),
            ["press_key"] = (typeof(WindowsTools), "PressKey"), ["type_text"] = (typeof(WindowsTools), "TypeText"),
            ["open_windows_settings"] = (typeof(WindowsTools), "OpenWindowsSettings"),
            ["validate_powershell"] = (typeof(WindowsTools), "ValidatePowerShell"), ["execute_powershell"] = (typeof(WindowsTools), "ExecutePowerShell")
        };
        if (!methods.TryGetValue(toolName, out var target)) throw new InvalidOperationException("Workflow 단계 도구가 등록되지 않았습니다.");
        var method = target.Type.GetMethod(target.Method, BindingFlags.Public | BindingFlags.Static) ?? throw new MissingMethodException(target.Method);
        var callArguments = new List<object?>();
        foreach (var parameter in method.GetParameters())
        {
            if (parameter.ParameterType == typeof(CancellationToken)) { callArguments.Add(cancellationToken); continue; }
            if (args.TryGetPropertyValue(parameter.Name!, out var node) && node is not null)
                callArguments.Add(JsonSerializer.Deserialize(node.ToJsonString(), parameter.ParameterType, JsonOptions));
            else if (parameter.HasDefaultValue) callArguments.Add(parameter.DefaultValue);
            else throw new InvalidDataException($"Workflow 단계 필수 인자가 없습니다: {parameter.Name}");
        }
        var result = method.Invoke(null, callArguments.ToArray());
        if (result is Task task)
        {
            await task;
            return task.GetType().GetProperty("Result")?.GetValue(task);
        }
        return result;
    }
}

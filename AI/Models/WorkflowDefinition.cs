namespace AI.Models;

/// <summary>JSON으로 저장되는 재사용 가능한 업무 Workflow 정의입니다.</summary>
public sealed class WorkflowDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public int Version { get; set; } = 1;
    public List<string> Aliases { get; set; } = [];
    public List<WorkflowParameter> Parameters { get; set; } = [];
    public List<WorkflowStep> Steps { get; set; } = [];
}

public sealed class WorkflowParameter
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

public sealed class WorkflowStep
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Tool { get; set; } = "";
    public Dictionary<string, System.Text.Json.JsonElement> Arguments { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? OutputVariable { get; set; }
    public int TimeoutMilliseconds { get; set; } = 30000;
}

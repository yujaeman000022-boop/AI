/// <summary>MDIForm 업무 조회를 기존 데스크톱 UI를 통해 실행하는 계약입니다.</summary>
public interface IMdiFormService
{
    Task<MdiFormOperationResult> SearchTransactionAsync(string storeName, string transactionNo, string posNo, CancellationToken cancellationToken);
    Task<MdiFormOperationResult> QueryTableAsync(string tableName, CancellationToken cancellationToken);
}

/// <summary>MDIForm Tool의 확인된 실행 상태와 화면에서 추출한 행입니다.</summary>
public sealed record MdiFormOperationResult(
    bool Success,
    bool IsMock,
    bool IsPartialResult,
    bool IsVerified,
    string Operation,
    string? Query,
    int RowCount,
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<string?>> Rows,
    string? ErrorMessage,
    long ElapsedMilliseconds);

/// <summary>회사 MDIForm의 실제 화면에서 확인한 대상 창, Selector, 결과 컬럼 설정입니다.</summary>
public sealed class MdiFormSettings
{
    public bool Enabled { get; set; }
    public bool IsMock { get; set; }
    public string ProgramName { get; set; } = "";
    public string ProgramPath { get; set; } = "";
    public string ProcessName { get; set; } = "";
    public string WindowTitleContains { get; set; } = "";
    public string WindowClassName { get; set; } = "";
    public MdiFormSelectors Selectors { get; set; } = new();
    public MdiFormResultColumns ResultColumns { get; set; } = new();

    public string ConfigurationPath => Environment.GetEnvironmentVariable("AUTOMATION_MDIFORM_CONFIG") is { Length: > 0 } customPath
        ? Path.GetFullPath(customPath)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AutoMation", "MdiFormSelectors.json");

    public bool IsReady => Enabled && !string.IsNullOrWhiteSpace(ProcessName) &&
        (!string.IsNullOrWhiteSpace(WindowTitleContains) || !string.IsNullOrWhiteSpace(WindowClassName)) &&
        Selectors.SqlMenu.IsSpecified && Selectors.QueryMenu.IsSpecified && Selectors.StoreNameInput.IsSpecified &&
        Selectors.TransactionNoInput.IsSpecified && Selectors.PosNoInput.IsSpecified && Selectors.SearchButton.IsSpecified &&
        Selectors.SqlInput.IsSpecified && Selectors.SqlRunButton.IsSpecified && Selectors.ResultGrid.IsSpecified && Selectors.TransactionResultGrid.IsSpecified &&
        ResultColumns.StoreName >= 0 && ResultColumns.TransactionNo >= 0 && ResultColumns.PosNo >= 0;

    public static MdiFormSettings Load()
    {
        var settings = new MdiFormSettings();
        try
        {
            if (File.Exists(settings.ConfigurationPath))
                return System.Text.Json.JsonSerializer.Deserialize<MdiFormSettings>(File.ReadAllText(settings.ConfigurationPath),
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? settings;
        }
        catch { }
        return settings;
    }
}

/// <summary>개별 메뉴/컨트롤의 실제 UI Automation Selector입니다. 비어 있는 Selector는 사용하지 않습니다.</summary>
public sealed class MdiFormSelectors
{
    public MdiFormSelector SqlMenu { get; set; } = new();
    public MdiFormSelector QueryMenu { get; set; } = new();
    public MdiFormSelector StoreNameInput { get; set; } = new();
    public MdiFormSelector TransactionNoInput { get; set; } = new();
    public MdiFormSelector PosNoInput { get; set; } = new();
    public MdiFormSelector SearchButton { get; set; } = new();
    public MdiFormSelector SqlInput { get; set; } = new();
    public MdiFormSelector SqlRunButton { get; set; } = new();
    public MdiFormSelector ResultGrid { get; set; } = new();
    public MdiFormSelector TransactionResultGrid { get; set; } = new();
}

/// <summary>실제 UI Tree에서 확인한 하나 이상의 속성으로 요소를 구분합니다.</summary>
public sealed class MdiFormSelector
{
    public string AutomationId { get; set; } = "";
    public string Name { get; set; } = "";
    public string ClassName { get; set; } = "";
    public string ControlType { get; set; } = "";
    public bool IsSpecified => !string.IsNullOrWhiteSpace(AutomationId) || !string.IsNullOrWhiteSpace(Name) ||
                               !string.IsNullOrWhiteSpace(ClassName) || !string.IsNullOrWhiteSpace(ControlType);
}

/// <summary>Grid에 노출된 0부터 시작하는 결과 컬럼 위치입니다.</summary>
public sealed class MdiFormResultColumns
{
    public int StoreName { get; set; } = -1;
    public int TransactionNo { get; set; } = -1;
    public int PosNo { get; set; } = -1;
}

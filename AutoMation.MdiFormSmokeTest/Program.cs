using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using System.Diagnostics;
using System.Text.Json;

var keepOpen = args.Any(argument => argument.Equals("--keep-open", StringComparison.OrdinalIgnoreCase));
var rootArgument = args.FirstOrDefault(argument => !argument.StartsWith("--", StringComparison.Ordinal));
var repoRoot = rootArgument is not null ? Path.GetFullPath(rootArgument) : Directory.GetCurrentDirectory();
var configurationPath = Path.Combine(Path.GetTempPath(), $"MdiFormSelectors-{Guid.NewGuid():N}.json");
var mockExecutable = Path.Combine(repoRoot, "AutoMation.MdiFormMock", "bin", "Release", "net8.0-windows", "AutoMation.MdiFormMock.exe");
var serverDll = Path.Combine(repoRoot, "AutoMation.McpServer", "bin", "Release", "net8.0-windows", "AutoMation.McpServer.dll");
Process? mock = null;
McpClient? client = null;
try
{
    if (!File.Exists(mockExecutable) || !File.Exists(serverDll)) throw new FileNotFoundException("테스트 전 Release 솔루션을 먼저 빌드하세요.");
    var settings = new
    {
        enabled = true,
        isMock = true,
        programName = "AutoMation.MdiFormMock",
        processName = "AutoMation.MdiFormMock",
        windowTitleContains = "AutoMation MDIForm Mock",
        selectors = new
        {
            sqlMenu = new { name = "SqlQueryMenu" },
            queryMenu = new { name = "TransactionSearchMenu" },
            storeNameInput = new { name = "StoreNameInput" },
            transactionNoInput = new { name = "TransactionNoInput" },
            posNoInput = new { name = "PosNoInput" },
            searchButton = new { name = "TransactionSearchButton" },
            sqlInput = new { name = "SqlTextBox" },
            sqlRunButton = new { name = "QueryButton" },
            resultGrid = new { name = "QueryResultGrid" },
            transactionResultGrid = new { name = "TransactionResultGrid" }
        },
        resultColumns = new { storeName = 0, transactionNo = 3, posNo = 4 }
    };
    await File.WriteAllTextAsync(configurationPath, JsonSerializer.Serialize(settings));
    Environment.SetEnvironmentVariable("AUTOMATION_MDIFORM_CONFIG", configurationPath);

    var existingMocks = Process.GetProcessesByName("AutoMation.MdiFormMock")
        .Where(process => !process.HasExited)
        .ToArray();
    if (existingMocks.Length > 1)
        throw new InvalidOperationException("실행 중인 Mock MDIForm이 여러 개입니다. 하나만 남긴 뒤 다시 실행하세요.");
    mock = existingMocks.SingleOrDefault();
    if (mock is null)
        mock = Process.Start(new ProcessStartInfo(mockExecutable) { UseShellExecute = true })
            ?? throw new InvalidOperationException("Mock MDIForm 프로그램을 시작하지 못했습니다.");

    var windowReady = Stopwatch.StartNew();
    while (!mock.HasExited && mock.MainWindowHandle == IntPtr.Zero && windowReady.Elapsed < TimeSpan.FromSeconds(15))
        await Task.Delay(100);
    if (mock.HasExited || mock.MainWindowHandle == IntPtr.Zero)
        throw new InvalidOperationException("Mock MDIForm 창이 준비되지 않았습니다.");

    var transport = new StdioClientTransport(new StdioClientTransportOptions
    {
        Name = "MDIForm smoke test",
        Command = "dotnet",
        Arguments = [serverDll]
    });
    client = await McpClient.CreateAsync(transport);
    var tools = await client.ListToolsAsync();
    Require(tools.Any(tool => tool.Name == "mdiform_search_transaction"), "MCP mdiform_search_transaction 등록");
    Require(tools.Any(tool => tool.Name == "mdiform_query_table"), "MCP mdiform_query_table 등록");
    Console.WriteLine("PASS MCP 업무 Tool 등록");

    foreach (var (table, expectedRows) in new[] { ("TB_TR_HEADER", 4), ("TB_TR_ITEM", 4), ("TB_TR_TDR", 3) })
    {
        var result = await CallAsync(client, "mdiform_query_table", new Dictionary<string, object?> { ["tableName"] = table });
        Require(GetBool(result, "success"), $"{table} SQL 화면 조회 성공");
        Require(GetInt32(result, "rowCount") == expectedRows, $"{table} DataGridView 행 수 {expectedRows}");
        Require(GetBool(result, "isMock"), $"{table} 결과가 Mock임을 표시");
        Console.WriteLine($"PASS {table}: {expectedRows}개 Mock 행 조회");
    }

    var transaction = await CallAsync(client, "mdiform_search_transaction", new Dictionary<string, object?>
    {
        ["storeName"] = "목동7점", ["transactionNo"] = "120", ["posNo"] = "1004"
    });
    Require(GetBool(transaction, "success"), "MDI 거래 검색 성공");
    Require(GetInt32(transaction, "rowCount") == 1, "MDI 거래 검색 결과 1건");
    Require(GetBool(transaction, "isVerified"), "거래 조건 검증 성공");
    Require(GetBool(transaction, "isMock"), "거래 검색 결과가 Mock임을 표시");
    Console.WriteLine("PASS 거래 검색: 목동7점 / 거래 120 / POS 1004 · 결과 1건");

    var leadingZeroTransaction = await CallAsync(client, "mdiform_search_transaction", new Dictionary<string, object?>
    {
        ["storeName"] = "안양2점", ["transactionNo"] = "088", ["posNo"] = "1001"
    });
    Require(GetBool(leadingZeroTransaction, "success"), "선행 0 거래 검색 성공");
    Console.WriteLine("PASS 식별자 문자열 보존: 거래번호 088");

    var denied = await CallAsync(client, "mdiform_query_table", new Dictionary<string, object?> { ["tableName"] = "OTHER_TABLE" });
    Require(!GetBool(denied, "success"), "허용되지 않은 테이블 차단");
    Console.WriteLine("PASS 허용되지 않은 테이블 요청 차단");
}
finally
{
    if (client is not null) await client.DisposeAsync();
    if (mock is { HasExited: false } && !keepOpen)
    {
        mock.CloseMainWindow();
        if (!mock.WaitForExit(3000)) mock.Kill(true);
        mock.Dispose();
    }
    else if (mock is { HasExited: false } && keepOpen)
    {
        Console.WriteLine("Mock MDIForm을 조회 결과 화면으로 열어 두었습니다.");
        mock.Dispose();
    }
    else if (keepOpen)
    {
        var demoStart = new ProcessStartInfo(mockExecutable) { UseShellExecute = true };
        demoStart.ArgumentList.Add("--demo-transaction");
        mock = Process.Start(demoStart);
        if (mock is null) throw new InvalidOperationException("거래 결과를 표시할 Mock MDIForm을 다시 시작하지 못했습니다.");

        var windowReady = Stopwatch.StartNew();
        while (!mock.HasExited && mock.MainWindowHandle == IntPtr.Zero && windowReady.Elapsed < TimeSpan.FromSeconds(15))
            await Task.Delay(100);
        if (mock.HasExited || mock.MainWindowHandle == IntPtr.Zero)
            throw new InvalidOperationException("조회 결과 화면을 표시할 Mock MDIForm 창이 준비되지 않았습니다.");

        Console.WriteLine("조회 결과를 표시하는 Mock MDIForm을 실행해 두었습니다.");
        mock.Dispose();
    }
    Environment.SetEnvironmentVariable("AUTOMATION_MDIFORM_CONFIG", null);
    if (File.Exists(configurationPath)) File.Delete(configurationPath);
}

static async Task<JsonElement> CallAsync(McpClient client, string name, Dictionary<string, object?> arguments)
{
    var response = await client.CallToolAsync(name, arguments);
    var text = response.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text
        ?? throw new InvalidOperationException($"{name}에서 구조화된 텍스트 결과를 받지 못했습니다.");
    using var document = JsonDocument.Parse(text);
    return document.RootElement.Clone();
}

static bool GetBool(JsonElement element, string name) =>
    element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

static int GetInt32(JsonElement element, string name) =>
    element.TryGetProperty(name, out var value) && value.TryGetInt32(out var result) ? result : -1;

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException("FAIL " + message);
}

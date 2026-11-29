using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;
using System.Data;
using System.Diagnostics;
using System.Text.RegularExpressions;

/// <summary>회사 MDIForm을 실제로 확인한 Selector를 사용해 기존 UI를 조작합니다.</summary>
public sealed class MdiFormService(MdiFormSettings settings) : IMdiFormService
{
    private static readonly SemaphoreSlim ProgramStartLock = new(1, 1);
    private static readonly HashSet<string> AllowedTables = new(StringComparer.OrdinalIgnoreCase)
        { "TB_TR_HEADER", "TB_TR_ITEM", "TB_TR_TDR" };
    private static readonly Regex DataGridCellName = new(@"^(?<column>.+?)\s+(?:행|row)\s+(?<row>\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public async Task<MdiFormOperationResult> SearchTransactionAsync(string storeName, string transactionNo, string posNo, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(storeName) || string.IsNullOrWhiteSpace(transactionNo) || string.IsNullOrWhiteSpace(posNo))
            return Failure("거래 조회", "점포명, 거래번호, POS 번호가 모두 필요합니다.");
        if (!settings.IsReady) return Failure("거래 조회", $"MDIForm 설정이 완료되지 않았습니다. 실제 UI Tree에서 Selector를 확인해 {settings.ConfigurationPath}에 등록하세요.");

        return await ExecuteAsync("거래 조회", null, settings.Selectors.QueryMenu, async (root, token) =>
        {
            SetText(root, settings.Selectors.StoreNameInput, storeName);
            SetText(root, settings.Selectors.TransactionNoInput, transactionNo);
            SetText(root, settings.Selectors.PosNoInput, posNo);
            Click(root, settings.Selectors.SearchButton);
            var grid = await WaitForElementAsync(root, settings.Selectors.TransactionResultGrid, TimeSpan.FromSeconds(15), token);
            var extracted = ReadGrid(grid);
            var matches = extracted.Rows.Where(row =>
                Cell(row, settings.ResultColumns.StoreName).Equals(storeName, StringComparison.OrdinalIgnoreCase) &&
                Cell(row, settings.ResultColumns.TransactionNo).Equals(transactionNo, StringComparison.Ordinal) &&
                Cell(row, settings.ResultColumns.PosNo).Equals(posNo, StringComparison.Ordinal)).ToArray();
            if (extracted.Rows.Any(row => !matches.Contains(row)))
                throw new InvalidDataException("결과 Grid에 요청 조건과 일치하지 않는 행이 포함되어 있어 결과를 반환하지 않았습니다.");
            return new MdiFormOperationResult(true, settings.IsMock, true, true, "거래 조회", null, matches.Length,
                extracted.Columns, matches, matches.Length == 0 ? "화면 조회는 완료했지만 입력 조건과 일치하는 거래가 없습니다." : null, 0);
        }, cancellationToken);
    }

    public async Task<MdiFormOperationResult> QueryTableAsync(string tableName, CancellationToken cancellationToken)
    {
        var table = tableName.Trim().ToUpperInvariant();
        if (!AllowedTables.Contains(table)) return Failure("테이블 조회", "허용 테이블은 TB_TR_HEADER, TB_TR_ITEM, TB_TR_TDR뿐입니다.");
        if (!settings.IsReady) return Failure("테이블 조회", $"MDIForm 설정이 완료되지 않았습니다. 실제 UI Tree에서 Selector를 확인해 {settings.ConfigurationPath}에 등록하세요.");
        var query = $"SELECT * FROM {table}";
        return await ExecuteAsync("테이블 조회", query, settings.Selectors.SqlMenu, async (root, token) =>
        {
            SetText(root, settings.Selectors.SqlInput, query);
            Click(root, settings.Selectors.SqlRunButton);
            var grid = await WaitForElementAsync(root, settings.Selectors.ResultGrid, TimeSpan.FromSeconds(15), token);
            var extracted = ReadGrid(grid);
            return new MdiFormOperationResult(true, settings.IsMock, true, false, "테이블 조회", query, extracted.Rows.Count,
                extracted.Columns, extracted.Rows, "UI Automation에서 확인한 화면 노출 데이터입니다. 가상화/페이지 전체 결과 여부는 미확인입니다.", 0);
        }, cancellationToken);
    }

    private async Task<MdiFormOperationResult> ExecuteAsync(string operation, string? query, MdiFormSelector menuSelector,
        Func<AutomationElement, CancellationToken, Task<MdiFormOperationResult>> execute, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        var stage = "대상 창 검색";
        try
        {
            var window = await FindTargetWindowAsync(cancellationToken);
            if (window is null) return Failure(operation, "설정된 ProcessName/WindowTitle/ClassName 조건에 맞는 MDI 창을 찾지 못했습니다.", timer.ElapsedMilliseconds, query);
            stage = "창 활성화";
            _ = NativeWindows.ShowAndActivate(new IntPtr(window.Handle));

            stage = "FlaUI 연결";
            using var application = FlaUI.Core.Application.Attach(window.ProcessId);
            using var automation = new UIA3Automation();
            var root = automation.FromHandle(new IntPtr(window.Handle));
            stage = "조회 메뉴 선택";
            Click(root, menuSelector);
            stage = "조회 조건 입력 및 결과 추출";
            var result = await execute(root, cancellationToken);
            return result with { ElapsedMilliseconds = timer.ElapsedMilliseconds };
        }
        catch (Exception ex)
        {
            return Failure(operation, $"{stage}: {ex.Message}", timer.ElapsedMilliseconds, query);
        }
    }

    private async Task<NativeWindows.WindowInfo?> FindTargetWindowAsync(CancellationToken cancellationToken)
    {
        var matches = FindMatchingWindows();
        if (matches.Length == 1) return matches[0];
        if (matches.Length > 1) throw new InvalidOperationException("대상 MDI 창이 여러 개 일치합니다. ProcessName/WindowTitle/ClassName 설정을 좁히세요.");

        await ProgramStartLock.WaitAsync(cancellationToken);
        try
        {
            matches = FindMatchingWindows();
            if (matches.Length == 1) return matches[0];
            if (matches.Length > 1) throw new InvalidOperationException("대상 MDI 창이 여러 개 일치합니다. ProcessName/WindowTitle/ClassName 설정을 좁히세요.");

            var alreadyRunning = Process.GetProcessesByName(settings.ProcessName);
            try
            {
                if (alreadyRunning.Length > 0)
                {
                    var existingWindow = await WaitForMatchingWindowAsync(TimeSpan.FromSeconds(5), cancellationToken);
                    if (existingWindow is not null) return existingWindow;
                    throw new InvalidOperationException("MDI 프로세스는 실행 중이지만 설정한 제목/클래스의 창을 찾지 못했습니다. 중복 실행은 하지 않았습니다.");
                }
            }
            finally
            {
                foreach (var process in alreadyRunning) process.Dispose();
            }

            if (!string.IsNullOrWhiteSpace(settings.ProgramPath))
            {
                var executablePath = Path.GetFullPath(settings.ProgramPath);
                if (!Path.IsPathFullyQualified(settings.ProgramPath) || executablePath.StartsWith("\\\\", StringComparison.Ordinal) ||
                    !executablePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(executablePath))
                    throw new InvalidOperationException("설정된 ProgramPath는 존재하는 로컬 EXE 파일의 절대 경로여야 합니다.");
                using var process = Process.Start(new ProcessStartInfo { FileName = executablePath, UseShellExecute = true });
                if (process is null) throw new InvalidOperationException("설정된 MDI 프로그램을 시작하지 못했습니다.");
            }
            else if (!string.IsNullOrWhiteSpace(settings.ProgramName))
            {
                var started = await ProgramCatalog.StartAsync(settings.ProgramName, cancellationToken);
                if (!started.Success) throw new InvalidOperationException(started.ErrorMessage ?? "설정된 MDI 프로그램을 실행하지 못했습니다.");
            }
            else return null;
        }
        finally
        {
            ProgramStartLock.Release();
        }

        return await WaitForMatchingWindowAsync(TimeSpan.FromSeconds(15), cancellationToken);
    }

    private async Task<NativeWindows.WindowInfo?> WaitForMatchingWindowAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < timeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var matches = FindMatchingWindows();
            if (matches.Length == 1) return matches[0];
            if (matches.Length > 1) throw new InvalidOperationException("프로그램 실행 후 대상 MDI 창이 여러 개 발견됐습니다.");
            await Task.Delay(200, cancellationToken);
        }
        return null;
    }

    private NativeWindows.WindowInfo[] FindMatchingWindows() => NativeWindows.GetWindows().Where(window =>
        window.ProcessName.Equals(settings.ProcessName, StringComparison.OrdinalIgnoreCase) &&
        (string.IsNullOrWhiteSpace(settings.WindowTitleContains) || window.Title.Contains(settings.WindowTitleContains, StringComparison.OrdinalIgnoreCase)) &&
        (string.IsNullOrWhiteSpace(settings.WindowClassName) || window.WindowClassName.Equals(settings.WindowClassName, StringComparison.OrdinalIgnoreCase))).ToArray();

    private static void Click(AutomationElement root, MdiFormSelector selector)
    {
        var element = FindUnique(root, selector);
        if (!element.IsEnabled || element.IsOffscreen) throw new InvalidOperationException("선택된 UI 요소가 비활성화됐거나 화면 밖에 있습니다.");
        if (element.Patterns.Invoke.IsSupported) element.Patterns.Invoke.Pattern.Invoke();
        else element.Click();
    }

    private static void SetText(AutomationElement root, MdiFormSelector selector, string value)
    {
        var element = FindUnique(root, selector);
        if (!element.IsEnabled || element.IsOffscreen) throw new InvalidOperationException("입력 요소가 비활성화됐거나 화면 밖에 있습니다.");
        if (!element.Patterns.Value.IsSupported) throw new InvalidOperationException("입력 요소가 UI Automation ValuePattern을 제공하지 않습니다.");
        element.Patterns.Value.Pattern.SetValue(value);
    }

    private static async Task<AutomationElement> WaitForElementAsync(AutomationElement root, MdiFormSelector selector, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < timeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var match = FindMatches(root, selector);
            if (match.Length == 1 && match[0].IsEnabled && !match[0].IsOffscreen) return match[0];
            if (match.Length > 1) throw new InvalidOperationException("Selector에 일치하는 UI 요소가 여러 개입니다.");
            await Task.Delay(150, cancellationToken);
        }
        throw new TimeoutException("결과 Grid를 제한 시간 안에 찾지 못했습니다.");
    }

    private static AutomationElement FindUnique(AutomationElement root, MdiFormSelector selector)
    {
        if (!selector.IsSpecified) throw new InvalidOperationException("필수 UI Selector가 설정되지 않았습니다.");
        var matches = FindMatches(root, selector);
        if (matches.Length != 1) throw new InvalidOperationException(matches.Length == 0
            ? "UI Tree에서 설정된 Selector와 일치하는 요소를 찾지 못했습니다."
            : "UI Tree에서 Selector와 일치하는 요소가 여러 개 발견되어 임의로 선택하지 않았습니다.");
        return matches[0];
    }

    private static AutomationElement[] FindMatches(AutomationElement root, MdiFormSelector selector)
    {
        var elements = root.FindAllDescendants().Prepend(root);
        return elements.Where(element =>
            (string.IsNullOrWhiteSpace(selector.AutomationId) || ReadAutomationId(element).Equals(selector.AutomationId, StringComparison.Ordinal)) &&
            (string.IsNullOrWhiteSpace(selector.Name) || ReadName(element).Equals(selector.Name, StringComparison.OrdinalIgnoreCase)) &&
            (string.IsNullOrWhiteSpace(selector.ClassName) || ReadClassName(element).Equals(selector.ClassName, StringComparison.OrdinalIgnoreCase)) &&
            (string.IsNullOrWhiteSpace(selector.ControlType) || ReadControlType(element).Equals(selector.ControlType, StringComparison.OrdinalIgnoreCase))).ToArray();
    }

    private static string ReadAutomationId(AutomationElement element) { try { return element.AutomationId ?? ""; } catch { return ""; } }
    private static string ReadName(AutomationElement element) { try { return element.Name ?? ""; } catch { return ""; } }
    private static string ReadClassName(AutomationElement element) { try { return element.ClassName ?? ""; } catch { return ""; } }
    private static string ReadControlType(AutomationElement element) { try { return element.ControlType.ToString(); } catch { return ""; } }

    private static (IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string?>> Rows) ReadGrid(AutomationElement grid)
    {
        var cells = grid.FindAllDescendants(cf => cf.ByControlType(ControlType.DataItem));
        var parsed = cells.Select(cell =>
        {
            var match = DataGridCellName.Match(ReadName(cell));
            return match.Success && int.TryParse(match.Groups["row"].Value, out var rowIndex)
                ? (Valid: true, Row: rowIndex, Column: match.Groups["column"].Value, Value: ReadElementText(cell))
                : (Valid: false, Row: -1, Column: "", Value: ReadElementText(cell));
        }).Where(cell => cell.Valid).ToArray();
        if (parsed.Length > 0)
        {
            var columns = parsed.Where(cell => cell.Row == parsed.Min(item => item.Row)).Select(cell => cell.Column).Distinct(StringComparer.Ordinal).ToArray();
            var rows = parsed.GroupBy(cell => cell.Row).OrderBy(group => group.Key).Select(group =>
                (IReadOnlyList<string?>)columns.Select(column => group.FirstOrDefault(cell => cell.Column.Equals(column, StringComparison.Ordinal)).Value).ToArray()).ToArray();
            return (columns, rows);
        }

        var headers = grid.FindAllDescendants(cf => cf.ByControlType(ControlType.HeaderItem)).Select(ReadName)
            .Where(value => !string.IsNullOrWhiteSpace(value)).ToArray();
        var rowElements = cells.Where(cell => cell.FindAllChildren().Length > 0).ToArray();
        var fallbackRows = rowElements.Select(row => (IReadOnlyList<string?>)row.FindAllChildren().Select(ReadElementText).ToArray()).ToArray();
        return (headers, fallbackRows);
    }

    private static string? ReadElementText(AutomationElement element)
    {
        try
        {
            if (element.Patterns.Value.IsSupported) return element.Patterns.Value.Pattern.Value;
            return element.Name;
        }
        catch { return element.Name; }
    }

    private static string Cell(IReadOnlyList<string?> row, int index) => index >= 0 && index < row.Count ? row[index] ?? "" : "";

    private MdiFormOperationResult Failure(string operation, string error, long elapsed = 0, string? query = null) =>
        new(false, settings.IsMock, true, false, operation, query, 0, [], [], error, elapsed);
}

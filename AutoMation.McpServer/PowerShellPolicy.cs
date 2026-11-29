using System.Diagnostics;
using System.Management.Automation.Language;
using System.Text;

/// <summary>구조화된 단일 PowerShell 명령만 허용합니다.</summary>
public static class PowerShellPolicy
{
    private static readonly IReadOnlyDictionary<string, HashSet<string>> AllowedParameters =
        new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Get-PSDrive"] = ["Name", "PSProvider"],
            ["Get-NetIPAddress"] = ["AddressFamily", "InterfaceAlias"],
            ["Get-Process"] = ["Name", "Id"],
            ["Get-Service"] = ["Name", "DisplayName"],
            ["Get-Volume"] = ["DriveLetter", "FileSystemLabel"],
            ["Get-ComputerInfo"] = [],
            ["Get-CimInstance"] = ["ClassName"],
            ["Start-Process"] = ["FilePath"]
        };

    public sealed record Validation(bool IsValid, string CommandName, string? ProgramName, string ErrorMessage);
    public sealed record ExecutionResult(bool Success, string Command, int ExitCode, string StandardOutput,
        string StandardError, long ElapsedMilliseconds, string? ErrorMessage);

    public static Validation Validate(string command)
    {
        if (string.IsNullOrWhiteSpace(command) || command.Length > 500)
            return Invalid("명령이 비어 있거나 허용된 길이(500자)를 초과했습니다.");

        var script = Parser.ParseInput(command, out _, out var errors);
        if (errors.Length > 0 || script.EndBlock is null || script.EndBlock.Statements.Count != 1 ||
            script.EndBlock.Statements[0] is not PipelineAst pipeline || pipeline.PipelineElements.Count != 1 ||
            pipeline.PipelineElements[0] is not CommandAst cmd || cmd.InvocationOperator != TokenKind.Unknown)
            return Invalid("PowerShell AST가 허용된 단일 명령 구조가 아닙니다.");

        if (cmd.CommandElements.Count == 0 || cmd.CommandElements[0] is not StringConstantExpressionAst commandElement)
            return Invalid("명령 이름은 정적 문자열이어야 합니다.");

        var commandName = ResolveCommandName(commandElement.Value);
        if (!AllowedParameters.TryGetValue(commandName, out var allowedParameters))
            return Invalid($"허용되지 않은 명령입니다: {commandName}");

        var values = new List<string>();
        string? currentParameter = null;
        foreach (var item in cmd.CommandElements.Skip(1))
        {
            if (item is CommandParameterAst parameter)
            {
                if (!allowedParameters.Contains(parameter.ParameterName))
                    return Invalid($"허용되지 않은 {commandName} 파라미터입니다: -{parameter.ParameterName}");
                if (currentParameter is not null)
                    return Invalid("파라미터에 값이 없습니다.");
                currentParameter = parameter.ParameterName;
                values.Add("-" + parameter.ParameterName);
                continue;
            }

            if (item is not StringConstantExpressionAst literal || literal.StringConstantType is StringConstantType.SingleQuotedHereString or StringConstantType.DoubleQuotedHereString)
                return Invalid("변수, 식, script block, 명령 치환 및 동적 인자는 차단됩니다.");
            if (currentParameter is null)
            {
                if (commandName != "Start-Process" || values.Count != 0 || !IsSafeLiteral(literal.Value))
                    return Invalid("위치 인자는 지원하지 않습니다. 이름이 지정된 파라미터를 사용하세요.");
                values.Add("-FilePath");
                values.Add(literal.Value);
                continue;
            }
            if (!IsSafeLiteral(literal.Value))
                return Invalid("파라미터 값에 허용되지 않는 문자가 포함되어 있습니다.");
            values.Add(literal.Value);
            currentParameter = null;
        }
        if (currentParameter is not null)
            return Invalid("파라미터에 값이 없습니다.");

        if (commandName == "Get-CimInstance")
        {
            var classIndex = values.FindIndex(value => value.Equals("-ClassName", StringComparison.OrdinalIgnoreCase));
            if (classIndex < 0 || classIndex + 1 >= values.Count ||
                values[classIndex + 1] is not ("Win32_OperatingSystem" or "Win32_ComputerSystem" or "Win32_LogicalDisk" or "Win32_BIOS"))
                return Invalid("Get-CimInstance는 승인된 Win32 정보 클래스만 조회할 수 있습니다.");
        }

        string? programName = null;
        if (commandName == "Start-Process")
        {
            var pathIndex = values.FindIndex(value => value.Equals("-FilePath", StringComparison.OrdinalIgnoreCase));
            if (pathIndex < 0 || pathIndex + 1 >= values.Count || values.Count != 2)
                return Invalid("Start-Process에는 -FilePath와 프로그램 이름 하나만 지정할 수 있습니다.");
            programName = values[pathIndex + 1];
            if (!ProgramCatalog.Find(programName, maxResults: 2).Any())
                return Invalid($"승인된 설치 목록에서 프로그램을 찾지 못했습니다: {programName}");
        }

        return new Validation(true, commandName, programName, "");
    }

    public static async Task<ExecutionResult> ExecuteAsync(string command, CancellationToken cancellationToken)
    {
        var validation = Validate(command);
        if (!validation.IsValid)
            return new(false, command, -1, "", "", 0, validation.ErrorMessage);

        var timer = Stopwatch.StartNew();
        if (validation.CommandName == "Start-Process")
        {
            var result = await ProgramCatalog.StartAsync(validation.ProgramName!, cancellationToken);
            timer.Stop();
            return new(result.Success, command, result.Success ? 0 : 1, result.StandardOutput,
                result.StandardError, timer.ElapsedMilliseconds, result.ErrorMessage);
        }

        var projection = validation.CommandName switch
        {
            "Get-PSDrive" => "Select-Object Name,@{Name='Provider';Expression={$_.Provider.Name}},Root,Used,Free",
            "Get-NetIPAddress" => "Select-Object AddressFamily,IPAddress,InterfaceAlias,PrefixLength",
            "Get-Process" => "Select-Object ProcessName,Id,Path,MainWindowTitle",
            "Get-Service" => "Select-Object Name,DisplayName,Status,StartType",
            "Get-Volume" => "Select-Object DriveLetter,FileSystemLabel,FileSystem,Size,SizeRemaining",
            "Get-ComputerInfo" => "Select-Object CsName,WindowsProductName,OsVersion,WindowsVersion,CsTotalPhysicalMemory",
            "Get-CimInstance" => "Select-Object *",
            _ => "Select-Object *"
        };
        var script = "$ErrorActionPreference='Stop'; [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new(); " + command + " | " + projection + " | ConvertTo-Json -Depth 3 -Compress";
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("-NoLogo");
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Restricted");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(script);

        try
        {
            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("PowerShell 프로세스를 시작할 수 없습니다.");
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            try { await process.WaitForExitAsync(cancellationToken); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            if (stdout.Length > 40000) stdout = stdout[..40000] + "\n[출력 생략: 40 KB 제한]";
            timer.Stop();
            return new(process.ExitCode == 0, command, process.ExitCode, stdout, stderr,
                timer.ElapsedMilliseconds, process.ExitCode == 0 ? null : "허용된 PowerShell 명령이 실패했습니다.");
        }
        catch (OperationCanceledException)
        {
            timer.Stop();
            throw;
        }
        catch (Exception ex)
        {
            timer.Stop();
            return new(false, command, -1, "", "", timer.ElapsedMilliseconds, ex.Message);
        }
    }

    private static bool IsSafeLiteral(string value) => value.Length <= 200 &&
        value.All(character => char.IsLetterOrDigit(character) || " _.-:*\\/()".Contains(character));

    private static string ResolveCommandName(string value) => value.ToLowerInvariant() switch
    {
        "gps" => "Get-Process",
        "gsv" => "Get-Service",
        "gdr" => "Get-PSDrive",
        _ => AllowedParameters.Keys.FirstOrDefault(name => name.Equals(value, StringComparison.OrdinalIgnoreCase)) ?? value
    };

    private static Validation Invalid(string message) => new(false, "", null, message);
}

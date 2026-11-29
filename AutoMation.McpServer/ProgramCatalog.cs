using Microsoft.Win32;
using System.Diagnostics;
using System.Runtime.InteropServices;

/// <summary>레지스트리, App Paths, PATH 및 시작 메뉴에서 설치 프로그램을 찾습니다.</summary>
public static class ProgramCatalog
{
    public sealed record ProgramEntry(string Name, string ExecutablePath, string Source, string? Publisher = null);
    public sealed record StartResult(bool Success, int? ProcessId, string StandardOutput, string StandardError, string? ErrorMessage,
        IReadOnlyList<ProgramEntry>? Candidates = null, IReadOnlyList<int>? ObservedProcessIds = null);
    public sealed record CloseResult(bool Success, string ProgramName, int ClosedWindowCount,
        IReadOnlyList<int> ProcessIdsBefore, IReadOnlyList<int> RemainingProcessIds,
        IReadOnlyList<string> RemainingWindowTitles, string Message, string? ErrorMessage);

    public static IReadOnlyList<ProgramEntry> GetInstalledPrograms(int maxResults = 250, string? nameFilter = null) =>
        GetAll().Where(program => !program.Source.Equals("PATH/System32", StringComparison.OrdinalIgnoreCase))
            .Where(program => string.IsNullOrWhiteSpace(nameFilter) || program.Name.Contains(nameFilter, StringComparison.CurrentCultureIgnoreCase) || program.ExecutablePath.Contains(nameFilter, StringComparison.OrdinalIgnoreCase))
            .OrderBy(program => program.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(Math.Clamp(maxResults, 1, 500)).ToArray();

    public static IReadOnlyList<ProgramEntry> Find(string query, int maxResults = 10)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        var value = query.Trim();
        var stem = Path.GetFileNameWithoutExtension(value);
        var found = GetAll().Where(program =>
                program.Name.Contains(value, StringComparison.CurrentCultureIgnoreCase) ||
                Path.GetFileNameWithoutExtension(program.ExecutablePath).Contains(stem, StringComparison.CurrentCultureIgnoreCase))
            .GroupBy(program => Path.GetFullPath(program.ExecutablePath), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderBy(item => MatchRank(item, value)).First())
            .OrderBy(program => MatchRank(program, value))
            .ThenBy(program => program.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(Math.Clamp(maxResults, 1, 50)).ToArray();
        return found;
    }

    private static int MatchRank(ProgramEntry program, string query)
    {
        var fileName = Path.GetFileNameWithoutExtension(program.ExecutablePath);
        if (program.Name.Equals(query, StringComparison.CurrentCultureIgnoreCase) || fileName.Equals(query, StringComparison.OrdinalIgnoreCase)) return 0;
        if (program.Name.StartsWith(query, StringComparison.CurrentCultureIgnoreCase) || fileName.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 1;
        return 2;
    }

    private static IEnumerable<ProgramEntry> GetAll()
    {
        var entries = new Dictionary<string, ProgramEntry>(StringComparer.OrdinalIgnoreCase);
        ReadAppPaths(entries);
        ReadUninstallEntries(entries, RegistryHive.LocalMachine, RegistryView.Registry64);
        ReadUninstallEntries(entries, RegistryHive.LocalMachine, RegistryView.Registry32);
        ReadUninstallEntries(entries, RegistryHive.CurrentUser, RegistryView.Registry64);
        ReadUninstallEntries(entries, RegistryHive.CurrentUser, RegistryView.Registry32);
        ReadStartMenu(entries, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "시작 메뉴(모든 사용자)");
        ReadStartMenu(entries, Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "시작 메뉴(사용자)");
        ReadPathExecutables(entries);
        return entries.Values;
    }

    private static void ReadAppPaths(Dictionary<string, ProgramEntry> entries)
    {
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var paths = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths");
                if (paths is null) continue;
                foreach (var name in paths.GetSubKeyNames())
                {
                    using var key = paths.OpenSubKey(name);
                    var target = NormalizeExecutable(Convert.ToString(key?.GetValue(null)) ?? "");
                    Add(entries, new ProgramEntry(Path.GetFileNameWithoutExtension(name), target, $"App Paths ({hive}/{view})"));
                }
            }
            catch { }
        }
    }

    private static void ReadUninstallEntries(Dictionary<string, ProgramEntry> entries, RegistryHive hive, RegistryView view)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var uninstall = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            if (uninstall is null) return;
            foreach (var keyName in uninstall.GetSubKeyNames())
            {
                using var key = uninstall.OpenSubKey(keyName);
                var name = Convert.ToString(key?.GetValue("DisplayName"));
                if (string.IsNullOrWhiteSpace(name)) continue;
                var publisher = Convert.ToString(key?.GetValue("Publisher"));
                var path = NormalizeExecutable(Convert.ToString(key?.GetValue("DisplayIcon")) ?? "");
                if (!File.Exists(path)) path = FindExecutableInInstallLocation(Convert.ToString(key?.GetValue("InstallLocation")), name);
                Add(entries, new ProgramEntry(name, path, $"Uninstall registry ({hive}/{view})", publisher));
            }
        }
        catch { }
    }

    private static string FindExecutableInInstallLocation(string? location, string displayName)
    {
        if (string.IsNullOrWhiteSpace(location) || !Directory.Exists(location)) return "";
        try
        {
            var files = Directory.EnumerateFiles(location, "*.exe", SearchOption.TopDirectoryOnly).ToArray();
            return files.FirstOrDefault(file => Path.GetFileNameWithoutExtension(file).Equals(displayName, StringComparison.OrdinalIgnoreCase))
                ?? files.FirstOrDefault(file => Path.GetFileNameWithoutExtension(file).Contains(Path.GetFileNameWithoutExtension(displayName), StringComparison.OrdinalIgnoreCase))
                ?? "";
        }
        catch { return ""; }
    }

    private static void ReadStartMenu(Dictionary<string, ProgramEntry> entries, string folder, string source)
    {
        if (!Directory.Exists(folder)) return;
        try
        {
            foreach (var shortcut in Directory.EnumerateFiles(folder, "*.lnk", SearchOption.AllDirectories))
            {
                var target = ResolveShortcut(shortcut);
                if (target.Length == 0 || (!File.Exists(target) && !target.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))) continue;
                Add(entries, new ProgramEntry(Path.GetFileNameWithoutExtension(shortcut), target, source));
            }
        }
        catch { }
    }

    private static string ResolveShortcut(string path)
    {
        object? shell = null;
        object? shortcut = null;
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type is null) return "";
            shell = Activator.CreateInstance(type);
            shortcut = type.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, [path]);
            var target = shortcut?.GetType().InvokeMember("TargetPath", System.Reflection.BindingFlags.GetProperty, null, shortcut, null) as string;
            return NormalizeExecutable(target ?? "");
        }
        catch { return ""; }
        finally
        {
            if (shortcut is not null && Marshal.IsComObject(shortcut)) Marshal.FinalReleaseComObject(shortcut);
            if (shell is not null && Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell);
        }
    }

    private static void ReadPathExecutables(Dictionary<string, ProgramEntry> entries)
    {
        var folders = ((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            .Append(Environment.GetFolderPath(Environment.SpecialFolder.System));
        foreach (var folder in folders.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!Directory.Exists(folder)) continue;
                foreach (var file in Directory.EnumerateFiles(folder, "*.exe", SearchOption.TopDirectoryOnly))
                {
                    var fileName = Path.GetFileName(file);
                    // PATH에 중복 등록된 시스템 별칭이 설치 정보/선행 PATH에서 발견되면 다시 추가하지 않습니다.
                    if (entries.Values.Any(entry => Path.GetFileName(entry.ExecutablePath).Equals(fileName, StringComparison.OrdinalIgnoreCase))) continue;
                    Add(entries, new ProgramEntry(Path.GetFileNameWithoutExtension(file), file, "PATH/System32"));
                }
            }
            catch { }
        }
    }

    private static string NormalizeExecutable(string input)
    {
        var value = input.Trim().Trim('"');
        var comma = value.LastIndexOf(',');
        if (comma > 0 && int.TryParse(value[(comma + 1)..].Trim(), out _)) value = value[..comma].Trim().Trim('"');
        return value;
    }

    private static void Add(Dictionary<string, ProgramEntry> entries, ProgramEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Name) || string.IsNullOrWhiteSpace(entry.ExecutablePath)) return;
        if (entry.ExecutablePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !File.Exists(entry.ExecutablePath)) return;
        if (!entry.ExecutablePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !entry.ExecutablePath.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)) return;
        if (entries.Values.Any(existing => existing.Name.Equals(entry.Name, StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileName(existing.ExecutablePath).Equals(Path.GetFileName(entry.ExecutablePath), StringComparison.OrdinalIgnoreCase))) return;
        entries.TryAdd(Path.GetFullPath(entry.ExecutablePath), entry);
    }

    public static async Task<StartResult> StartAsync(string name, CancellationToken cancellationToken)
    {
        var matches = Find(name, 20);
        if (matches.Count == 0) return new(false, null, "", "", $"설치된 프로그램을 찾을 수 없습니다: {name}");
        var rank = MatchRank(matches[0], name);
        var best = matches.Where(item => MatchRank(item, name) == rank).ToArray();
        if (best.Length > 1)
            return new(false, null, "", "", "실행 후보가 여러 개입니다. 프로그램을 구체적으로 지정해 주세요.", best);
        var target = best[0];
        if (target.ExecutablePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !File.Exists(target.ExecutablePath))
            return new(false, null, "", "", "검색된 프로그램 경로가 더 이상 존재하지 않습니다.");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var process = Process.Start(new ProcessStartInfo { FileName = target.ExecutablePath, UseShellExecute = true });
            if (process is null) return new(false, null, "", "", "Windows가 프로그램 실행을 확인하지 못했습니다.");
            var processId = process.Id;
            var processName = Path.GetFileNameWithoutExtension(target.ExecutablePath);
            for (var attempt = 0; attempt < 30; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var running = Process.GetProcessesByName(processName);
                if (running.Length > 0)
                {
                    var ids = running.Select(item => item.Id).ToArray();
                    foreach (var item in running) item.Dispose();
                    return new(true, processId, $"실행 상태 확인: {target.Name} ({target.ExecutablePath})", "", null, ObservedProcessIds: ids);
                }
                foreach (var item in running) item.Dispose();
                await Task.Delay(100, cancellationToken);
            }
            return new(false, processId, "", "", "프로그램 실행 요청은 전달했지만 실행 중인 프로세스를 확인하지 못했습니다.");
        }
        catch (Exception ex) { return new(false, null, "", "", ex.Message); }
    }

    public static async Task<CloseResult> CloseAsync(string name, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100)
            return new(false, name ?? "", 0, [], [], [], "", "프로그램 이름이 비어 있거나 너무 깁니다.");

        var query = Path.GetFileName(name.Trim());
        if (query.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            query = Path.GetFileNameWithoutExtension(query);
        var installed = Find(query, 50);
        var exactEntries = installed.Where(item => item.Name.Equals(query, StringComparison.CurrentCultureIgnoreCase) ||
            Path.GetFileNameWithoutExtension(item.ExecutablePath).Equals(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        var processNames = exactEntries.Select(item => Path.GetFileNameWithoutExtension(item.ExecutablePath))
            .Append(query)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(candidate => GetProcessIds(candidate).Count > 0)
            .ToArray();

        if (processNames.Length > 1)
            return new(false, query, 0, [], [], [], "", "실행 중인 대상 후보가 여러 개입니다. 프로그램을 구체적으로 지정해 주세요.");
        if (processNames.Length == 0)
        {
            var suggestions = installed.Take(5).Select(item => $"{item.Name} ({item.ExecutablePath})").ToArray();
            return new(false, query, 0, [], [], [], "", suggestions.Length == 0
                ? "일치하는 설치 프로그램이나 실행 중인 프로세스를 찾지 못했습니다."
                : "정확히 일치하는 실행 대상을 찾지 못했습니다. 후보: " + string.Join("; ", suggestions));
        }

        var processName = processNames[0];
        var protectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "System", "Idle", "csrss", "wininit", "services", "lsass", "winlogon", "smss", "svchost", "dwm"
        };
        if (protectedNames.Contains(processName))
            return new(false, query, 0, [], [], [], "", "Windows 핵심 프로세스는 종료할 수 없습니다.");

        var before = GetProcessIds(processName);
        if (before.Count == 0)
            return new(false, query, 0, [], [], [], "", "프로그램이 이미 실행 중이 아닙니다.");
        if (GetVisibleWindowProcessIds(processName, before).Count == 0)
            return new(false, query, 0, before, before, [], "", "프로그램 창은 이미 닫혀 있지만 백그라운드 프로세스가 남아 있습니다. 강제 종료는 수행하지 않았습니다.");

        var targetIds = before.ToHashSet();
        var windows = NativeWindows.GetWindows().Where(window => targetIds.Contains(window.ProcessId)).ToArray();
        var closeRequested = 0;
        foreach (var process in Process.GetProcessesByName(processName))
        {
            try
            {
                process.Refresh();
                if (process.MainWindowHandle != IntPtr.Zero && process.CloseMainWindow()) closeRequested++;
            }
            catch (InvalidOperationException) { }
            finally { process.Dispose(); }
        }
        foreach (var window in windows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ProcessHasMainWindow(window.ProcessId) && NativeWindows.RequestClose(new IntPtr(window.Handle))) closeRequested++;
        }

        var timer = Stopwatch.StartNew();
        Stopwatch? noWindowTimer = null;
        IReadOnlyList<int> remaining;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            remaining = GetProcessIds(processName);
            var remainingWindows = GetVisibleWindowProcessIds(processName, remaining);
            if (remainingWindows.Count == 0)
            {
                noWindowTimer ??= Stopwatch.StartNew();
                if (noWindowTimer.Elapsed >= TimeSpan.FromSeconds(1))
                {
                    var message = remaining.Count == 0
                        ? $"{query} 프로그램 창이 닫히고 프로세스 종료를 확인했습니다."
                        : $"{query} 프로그램 창 종료를 확인했습니다. 백그라운드 프로세스 {remaining.Count}개가 남아 있습니다.";
                    return new(true, query, closeRequested, before, remaining, [], message, null);
                }
            }
            else noWindowTimer = null;
            await Task.Delay(100, cancellationToken);
        } while (timer.Elapsed < TimeSpan.FromSeconds(5));

        var stillOpen = GetVisibleWindowTitles(processName, remaining);
        return new(false, query, closeRequested, before, remaining, stillOpen, "", "정상 종료 요청 후에도 프로그램 창이 남아 있어 종료를 확인하지 못했습니다.");
    }

    private static bool ProcessHasMainWindow(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            process.Refresh();
            return process.MainWindowHandle != IntPtr.Zero;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static IReadOnlyList<int> GetVisibleWindowProcessIds(string processName, IReadOnlyList<int> processIds)
    {
        var ids = NativeWindows.GetWindows().Where(window => processIds.Contains(window.ProcessId))
            .Select(window => window.ProcessId).ToHashSet();
        foreach (var process in Process.GetProcessesByName(processName))
        {
            try
            {
                process.Refresh();
                if (process.MainWindowHandle != IntPtr.Zero) ids.Add(process.Id);
            }
            catch (InvalidOperationException) { }
            finally { process.Dispose(); }
        }
        return ids.ToArray();
    }

    private static IReadOnlyList<string> GetVisibleWindowTitles(string processName, IReadOnlyList<int> processIds) =>
        NativeWindows.GetWindows().Where(window => processIds.Contains(window.ProcessId)).Select(window => window.Title)
            .Concat(Process.GetProcessesByName(processName).Select(process =>
            {
                try { process.Refresh(); return process.MainWindowHandle != IntPtr.Zero ? process.MainWindowTitle : ""; }
                catch (InvalidOperationException) { return ""; }
                finally { process.Dispose(); }
            }))
            .Where(title => !string.IsNullOrWhiteSpace(title)).Distinct(StringComparer.Ordinal).ToArray();

    private static IReadOnlyList<int> GetProcessIds(string name)
    {
        var result = new List<int>();
        foreach (var process in Process.GetProcessesByName(name))
        {
            try { result.Add(process.Id); }
            catch (InvalidOperationException) { }
            finally { process.Dispose(); }
        }
        return result;
    }

    public static bool IsVerifiedPath(string executablePath) => GetAll().Any(program =>
        Path.GetFullPath(program.ExecutablePath).Equals(Path.GetFullPath(executablePath), StringComparison.OrdinalIgnoreCase));
}

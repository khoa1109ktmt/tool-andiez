using System.IO;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace WindowsToolkit;

public sealed class ToolkitService
{
    private const string Spooler = "Spooler";
    private static readonly string[] OptionalServices = ["SysMain", "WSearch", "Fax", "RemoteRegistry", "RetailDemo", "MapsBroker", "WMPNetworkSvc"];
    private static readonly string[] CachePaths =
    [
        Path.GetTempPath(), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "D3DSCache"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NVIDIA", "DXCache"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NVIDIA", "GLCache"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NVIDIA Corporation", "NV_Cache"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "discord", "Cache"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "discord", "Code Cache"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "discord", "GPUCache")
    ];
    private static string DataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WindowsToolkit");
    private static string BaselineFile => Path.Combine(DataDir, "service-baseline.json");
    private static string LogFile => Path.Combine(DataDir, "WindowsToolkit.log");
    private static void EnsureData() => Directory.CreateDirectory(DataDir);
    private static void Log(string s) { EnsureData(); File.AppendAllText(LogFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {s}{Environment.NewLine}"); }
    private static bool IsAdmin() => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    private static void RequireAdmin() { if (!IsAdmin()) throw new InvalidOperationException("Run Windows Toolkit as Administrator to perform this operation."); }
    private static string Run(string file, string args, int timeout = 120000)
    {
        using var p = new Process { StartInfo = new ProcessStartInfo(file, args) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true } };
        p.Start(); var stdout = p.StandardOutput.ReadToEnd(); var stderr = p.StandardError.ReadToEnd();
        if (!p.WaitForExit(timeout)) { p.Kill(true); throw new TimeoutException($"{file} timed out."); }
        var result = stdout + (string.IsNullOrWhiteSpace(stderr) ? "" : Environment.NewLine + stderr);
        Log($"{file} {args} (exit {p.ExitCode})");
        return result + (p.ExitCode == 0 ? "" : $"{Environment.NewLine}Exit code: {p.ExitCode}");
    }
    public sealed record MemoryInfo(double TotalGb, double AvailableGb, double UsedGb, int Percent);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private class MemoryStatus { public uint Length = (uint)Marshal.SizeOf<MemoryStatus>(); public uint MemoryLoad; public ulong TotalPhys; public ulong AvailPhys; public ulong TotalPageFile; public ulong AvailPageFile; public ulong TotalVirtual; public ulong AvailVirtual; public ulong AvailExtendedVirtual; }
    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)] private static extern bool GlobalMemoryStatusEx([In, Out] MemoryStatus buffer);
    public MemoryInfo GetMemory()
    {
        var m = new MemoryStatus(); if (!GlobalMemoryStatusEx(m)) throw new InvalidOperationException("Could not read memory status.");
        double total = m.TotalPhys / 1073741824d, free = m.AvailPhys / 1073741824d;
        return new(total, free, total - free, (int)m.MemoryLoad);
    }
    public string GetCpuName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\\DESCRIPTION\\System\\CentralProcessor\\0");
            var name = key?.GetValue("ProcessorNameString")?.ToString();
            return string.IsNullOrWhiteSpace(name) ? "Processor name unavailable" : name.Trim();
        }
        catch { return "Processor name unavailable"; }
    }
    public double GetCpuLoad()
    {
        try
        {
            var output = Run("powershell.exe", "-NoProfile -Command \"$v=(Get-CimInstance Win32_Processor | Measure-Object -Property LoadPercentage -Average).Average; [string]$v\"");
            var match = System.Text.RegularExpressions.Regex.Match(output, @"\d+(?:\.\d+)?");
            return match.Success && double.TryParse(match.Value, System.Globalization.CultureInfo.InvariantCulture, out var value) ? Math.Clamp(value, 0, 100) : 0;
        }
        catch { return 0; }
    }
    public string GetWindowsName() => $"{Environment.OSVersion.VersionString}";
    public sealed record ProcessRow(string Name, int Id, double RamMb);
    public List<ProcessRow> GetTopProcesses() => Process.GetProcesses().Select(p => { try { return new ProcessRow(p.ProcessName, p.Id, Math.Round(p.WorkingSet64 / 1048576d, 1)); } catch { return new ProcessRow(p.ProcessName, p.Id, 0); } }).OrderByDescending(p => p.RamMb).Take(20).ToList();
    public sealed record RamAppCandidate(string Name, int Id, double RamMb, string WindowTitle);
    private static readonly HashSet<string> ProtectedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "WindowsToolkit", "System", "Registry", "Idle", "smss", "csrss", "wininit", "services",
        "lsass", "winlogon", "svchost", "dwm", "fontdrvhost", "explorer", "sihost", "ShellExperienceHost",
        "StartMenuExperienceHost", "RuntimeBroker", "SearchHost", "SearchIndexer", "SecurityHealthService",
        "MsMpEng", "NisSrv", "audiodg", "spoolsv", "WmiPrvSE", "taskhostw", "ctfmon"
    };

    public List<RamAppCandidate> GetRamOptimizationCandidates()
    {
        var currentSession = Process.GetCurrentProcess().SessionId;
        var candidates = new List<RamAppCandidate>();
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (process.Id == Environment.ProcessId ||
                    process.SessionId != currentSession ||
                    process.MainWindowHandle == IntPtr.Zero ||
                    ProtectedProcessNames.Contains(process.ProcessName) ||
                    process.WorkingSet64 < 150L * 1024 * 1024)
                    continue;

                var title = process.MainWindowTitle;
                if (string.IsNullOrWhiteSpace(title)) continue;
                candidates.Add(new RamAppCandidate(process.ProcessName, process.Id,
                    Math.Round(process.WorkingSet64 / 1048576d, 1), title));
            }
            catch { /* Process may exit or become inaccessible during the scan. */ }
            finally { process.Dispose(); }
        }
        return candidates.OrderByDescending(x => x.RamMb).ToList();
    }

    public string CloseApplicationGracefully(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.Id == Environment.ProcessId || ProtectedProcessNames.Contains(process.ProcessName))
                return $"Skipped protected process PID {processId}.";
            if (process.MainWindowHandle == IntPtr.Zero)
                return $"Skipped {process.ProcessName} (its main window is no longer available).";
            var name = process.ProcessName;
            if (!process.CloseMainWindow())
                return $"Could not send a normal close request to {name} (PID {processId}); it was left running.";
            if (process.WaitForExit(4000))
            {
                Log($"User-approved app closed gracefully: {name} (PID {processId}).");
                return $"Closed: {name} (PID {processId}).";
            }
            return $"Close request sent to {name} (PID {processId}), but it is still running. It was NOT force-terminated; check for a save prompt.";
        }
        catch (ArgumentException) { return $"Process PID {processId} has already exited."; }
        catch (Exception ex) { return $"Could not close PID {processId}: {ex.Message}"; }
    }

    public string GetCpuReport()
    {
        var b = new StringBuilder($"CPU / PROCESS REPORT • {DateTime.Now}\r\nWindows: {GetWindowsName()}\r\n\r\n");
        foreach (var p in GetTopProcesses()) b.AppendLine($"{p.Name,-35} PID {p.Id,7}  RAM {p.RamMb,8:0.0} MB");
        var result = b.ToString(); EnsureData(); File.WriteAllText(Path.Combine(DataDir, $"CPU_Report_{DateTime.Now:yyyyMMdd_HHmmss}.txt"), result); return result;
    }
    private sealed record ServiceBaseline(string Name, int StartValue, bool WasRunning);
    private static int? ReadStartValue(string name)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}");
        return key?.GetValue("Start") is int value ? value : null;
    }
    private static bool ServiceExists(string name) => ReadStartValue(name).HasValue;
    private static bool IsRunning(string name) => Run("sc.exe", $"query \"{name}\"").Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
    public string GetServiceReport()
    {
        var b = new StringBuilder("SELECTED OPTIONAL SERVICES (READ ONLY)\r\n");
        foreach (var n in OptionalServices)
        {
            var start = ReadStartValue(n); b.AppendLine($"{n}: " + (start is null ? "Not installed" : $"Startup registry value = {start}; " + (IsRunning(n) ? "Running" : "Not running")));
        }
        b.AppendLine("\r\nProtected: Spooler, Windows Update, Defender, Audio, DHCP, DNS, RPC, Pagefile, NVIDIA and Xbox services.");
        return b.ToString();
    }
    private void SaveBaseline()
    {
        EnsureData(); if (File.Exists(BaselineFile)) return;
        var list = new List<ServiceBaseline>();
        foreach (var n in OptionalServices) { var start = ReadStartValue(n); if (start.HasValue) list.Add(new(n, start.Value, IsRunning(n))); }
        File.WriteAllText(BaselineFile, JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }));
        Log("Original optional-service baseline saved.");
    }
    private static void GuardProtected(string name) { if (string.Equals(name, Spooler, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Print Spooler is protected and cannot be modified."); }
    public string ApplyServiceProfile()
    {
        RequireAdmin(); SaveBaseline(); var b = new StringBuilder("OPTIONAL SERVICE PROFILE\r\n");
        var settings = new Dictionary<string, string> { ["SysMain"]="disabled", ["WSearch"]="demand", ["Fax"]="disabled", ["RemoteRegistry"]="disabled", ["RetailDemo"]="disabled", ["MapsBroker"]="demand", ["WMPNetworkSvc"]="demand" };
        foreach (var item in settings)
        {
            GuardProtected(item.Key); if (!ServiceExists(item.Key)) { b.AppendLine($"{item.Key}: not installed, skipped"); continue; }
            var result = Run("sc.exe", $"config \"{item.Key}\" start= {item.Value}");
            if (item.Value == "disabled") result += Environment.NewLine + Run("sc.exe", $"stop \"{item.Key}\"");
            b.AppendLine($"{item.Key} -> {item.Value}\r\n{result}");
        }
        Log("Optional service profile applied."); return b.ToString();
    }
    public string RestoreServices()
    {
        RequireAdmin(); if (!File.Exists(BaselineFile)) return "No service baseline exists. Nothing was changed.";
        var items = JsonSerializer.Deserialize<List<ServiceBaseline>>(File.ReadAllText(BaselineFile)) ?? [];
        var b = new StringBuilder("RESTORE ORIGINAL SERVICE SETTINGS\r\n");
        foreach (var item in items)
        {
            GuardProtected(item.Name);
            using (var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{item.Name}", true))
            {
                if (key is null) { b.AppendLine($"{item.Name}: no longer installed"); continue; }
                key.SetValue("Start", item.StartValue, RegistryValueKind.DWord);
            }
            var state = item.WasRunning ? Run("sc.exe", $"start \"{item.Name}\"") : Run("sc.exe", $"stop \"{item.Name}\"");
            b.AppendLine($"{item.Name}: startup value restored to {item.StartValue}\r\n{state}");
        }
        Log("Service baseline restored."); return b.ToString();
    }
    public string ScanCleanup()
    {
        var b = new StringBuilder("CLEANUP TARGETS (sizes are approximate)\r\n");
        foreach (var p in GetCachePaths()) { if (!Directory.Exists(p)) { b.AppendLine($"Skip (not found): {p}"); continue; } long size = 0; try { size = Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories).Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } }); } catch { } b.AppendLine($"{p} — {size / 1048576d:0.0} MB"); }
        return b.ToString();
    }
    private IEnumerable<string> GetCachePaths()
    {
        foreach (var p in CachePaths) yield return p;
        foreach (var root in new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "User Data"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Edge", "User Data") })
            if (Directory.Exists(root)) foreach (var profile in Directory.EnumerateDirectories(root)) foreach (var leaf in new[] { "Cache", "Code Cache", "GPUCache" }) yield return Path.Combine(profile, leaf);
    }
    public string CleanCaches()
    {
        var b = new StringBuilder("CLEANUP RESULTS\r\n"); long deleted = 0;
        foreach (var path in GetCachePaths())
        {
            if (!Directory.Exists(path)) continue;
            try { foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)) try { var len = new FileInfo(f).Length; File.Delete(f); deleted += len; } catch { } 
                foreach (var d in Directory.EnumerateDirectories(path).OrderByDescending(x => x.Length)) try { Directory.Delete(d, true); } catch { }
                b.AppendLine("Processed: " + path);
            } catch (Exception ex) { b.AppendLine($"Skipped {path}: {ex.Message}"); }
        }
        b.AppendLine($"Approximate bytes deleted: {deleted:N0}"); Log("Temporary and selected caches cleaned."); return b.ToString();
    }
    public string SetGameMode()
    {
        BackupRegistry(@"HKCU\Software\Microsoft\GameBar", "GameBar");
        using var k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\GameBar"); k.SetValue("AllowAutoGameMode", 1, RegistryValueKind.DWord); k.SetValue("AutoGameModeEnabled", 1, RegistryValueKind.DWord);
        Log("Game Mode preferences enabled."); return "Game Mode preferences enabled for the current user. Restart or sign out if Windows does not reflect the change.";
    }
    public string SetHags(bool enabled)
    {
        RequireAdmin(); var keyPath = @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers"; BackupRegistry(keyPath, "GraphicsDrivers");
        using var k = Registry.LocalMachine.CreateSubKey(keyPath);
        if (enabled) k.SetValue("HwSchMode", 2, RegistryValueKind.DWord); else k.DeleteValue("HwSchMode", false);
        Log(enabled ? "HAGS preference set to ON." : "HAGS override removed.");
        return enabled ? "HAGS preference set to ON. Restart Windows and verify the Graphics settings page; driver support is required." : "HAGS override removed. Windows / driver default will be used after restart.";
    }
    public string EnableFastStartup()
    {
        RequireAdmin(); BackupRegistry(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Power", "SessionManagerPower");
        Run("powercfg.exe", "/hibernate on");
        using var k = Registry.LocalMachine.CreateSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Power"); k.SetValue("HiberbootEnabled", 1, RegistryValueKind.DWord);
        Log("Hibernate and Fast Startup preference enabled."); return "Hibernation enabled and Fast Startup preference set. Restart Windows to apply.";
    }
    private void BackupRegistry(string key, string label)
    {
        EnsureData(); var file = Path.Combine(DataDir, $"{label}_{DateTime.Now:yyyyMMdd_HHmmss}.reg");
        Run("reg.exe", $"export \"{key}\" \"{file}\" /y"); Log($"Registry backup created: {file}");
    }

    public string GetLicenseSecurityReport(IProgress<string>? progress = null)
    {
        var report = new StringBuilder($"WINDOWS & OFFICE LICENSE AUDIT • {DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\n");
        report.AppendLine("Mode: Read-only. No activation, deactivation, key modification or license removal is performed.");
        report.AppendLine("Full product keys are intentionally not displayed or saved; only partial key identifiers are reported.\r\n");

        progress?.Report("20|Reading Windows license records...");
        report.AppendLine("===== WINDOWS ACTIVATION =====");
        try
        {
            var windows = RunPowerShell("$ErrorActionPreference='Stop'; Get-CimInstance SoftwareLicensingProduct | Where-Object { $_.ApplicationId -eq '55c92734-d682-4d71-983e-d6ec3f16059f' -and $_.PartialProductKey } | ForEach-Object { '{0}|{1}|{2}|{3}' -f $_.Name,$_.Description,$_.LicenseStatus,$_.PartialProductKey }");
            var found = false;
            foreach (var line in windows.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('|');
                if (parts.Length < 4) continue;
                found = true;
                var state = parts[2] switch
                {
                    "0" => "Unlicensed",
                    "1" => "Licensed / activated",
                    "2" => "Initial grace period",
                    "3" => "Additional grace period",
                    "4" => "Non-genuine grace period",
                    "5" => "Notification state",
                    "6" => "Extended grace period",
                    _ => "Unknown status (" + parts[2] + ")"
                };
                report.AppendLine($"Product: {parts[0]}\r\nChannel / description: {parts[1]}\r\nActivation: {state}\r\nPartial key: *****-{parts[3]}\r\n");
            }
            if (!found) report.AppendLine("No Windows license record with a partial product key was returned by Software Protection Platform.");
        }
        catch (Exception ex) { report.AppendLine("Windows license query failed: " + ex.Message); }

        progress?.Report("45|Checking installed Microsoft Office licensing...");
        report.AppendLine("\r\n===== MICROSOFT OFFICE ACTIVATION =====");
        var officeScripts = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft Office", "root", "Office16", "OSPP.VBS"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft Office", "Office16", "OSPP.VBS"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft Office", "Office15", "OSPP.VBS"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Office", "root", "Office16", "OSPP.VBS"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Office", "Office16", "OSPP.VBS"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Office", "Office15", "OSPP.VBS")
        }.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        if (officeScripts.Length == 0)
        {
            report.AppendLine("OSPP.VBS was not found in the standard Office installation folders. Office may not be installed, may use Microsoft 365 subscription activation, or may use a different installation layout.");
        }
        else
        {
            foreach (var script in officeScripts)
            {
                report.AppendLine("License script: " + script);
                try
                {
                    var psi = new ProcessStartInfo("cscript.exe")
                    {
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    psi.ArgumentList.Add("//nologo");
                    psi.ArgumentList.Add(script);
                    psi.ArgumentList.Add("/dstatusall");
                    using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start Office license diagnostic.");
                    var stdoutTask = p.StandardOutput.ReadToEndAsync();
                    var stderrTask = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(60000))
                    {
                        p.Kill(true);
                        report.AppendLine("Office license query timed out.");
                        continue;
                    }
                    var output = stdoutTask.GetAwaiter().GetResult();
                    var error = stderrTask.GetAwaiter().GetResult();
                    foreach (var raw in output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        var line = raw.Trim();
                        if (Regex.IsMatch(line, @"(LICENSE NAME|LICENSE DESCRIPTION|LICENSE STATUS|Last 5 characters of installed product key|REMAINING GRACE|ERROR CODE)", RegexOptions.IgnoreCase))
                        {
                            // OSPP reports only the last five key characters here; never persist full product keys.
                            report.AppendLine(line);
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(error)) report.AppendLine("Diagnostic note: " + error.Trim());
                    Log($"Office license status queried via {script}; exit code {p.ExitCode}.");
                }
                catch (Exception ex) { report.AppendLine("Office license query failed: " + ex.Message); }
            }
        }

        progress?.Report("75|Looking for common unofficial activation-tool indicators...");
        report.AppendLine("\r\n===== ACTIVATION TOOL INDICATORS =====");
        report.AppendLine("The following checks look for known names in running processes, installed services, scheduled tasks and common installation folders. A match is an indicator only, not proof that a license is invalid.");

        var indicators = new[] { "kmspico", "kmsauto", "autokms", "aact", "re-loader", "reloader", "heu_kms", "kms tools", "kms activator" };
        var hits = new List<string>();
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    var name = p.ProcessName;
                    if (indicators.Any(term => name.Contains(term.Replace(" ", ""), StringComparison.OrdinalIgnoreCase)))
                        hits.Add("Running process: " + name + " (PID " + p.Id + ")");
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }

        try
        {
            var serviceOutput = RunPowerShell("Get-CimInstance Win32_Service | ForEach-Object { '{0}|{1}|{2}' -f $_.Name,$_.DisplayName,$_.PathName }");
            foreach (var line in serviceOutput.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                if (indicators.Any(term => line.Contains(term, StringComparison.OrdinalIgnoreCase)))
                    hits.Add("Service entry: " + line);
        }
        catch (Exception ex) { report.AppendLine("Service indicator scan unavailable: " + ex.Message); }

        try
        {
            var taskOutput = RunPowerShell("Get-ScheduledTask | ForEach-Object { '{0}|{1}' -f $_.TaskName,$_.TaskPath }");
            foreach (var line in taskOutput.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                if (indicators.Any(term => line.Contains(term, StringComparison.OrdinalIgnoreCase)))
                    hits.Add("Scheduled task: " + line);
        }
        catch (Exception ex) { report.AppendLine("Scheduled-task indicator scan unavailable: " + ex.Message); }

        var commonFolders = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is string profile ? Path.Combine(profile, "Downloads") : ""
        }.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in commonFolders)
        {
            try
            {
                foreach (var candidateFile in Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly))
                {
                    var name = Path.GetFileName(candidateFile);
                    if (indicators.Any(term => name.Contains(term, StringComparison.OrdinalIgnoreCase)))
                        hits.Add("File in common location: " + candidateFile);
                }
            }
            catch { }
        }

        if (hits.Count == 0)
            report.AppendLine("No matching common activation-tool indicators were found in the locations checked.");
        else
        {
            foreach (var hit in hits.Distinct(StringComparer.OrdinalIgnoreCase))
                report.AppendLine("[REVIEW] " + hit);
            report.AppendLine("Review each item manually. Some legitimate administration tools or remnants can match these names.");
        }

        report.AppendLine("\r\n===== IMPORTANT LIMITATIONS =====");
        report.AppendLine("• A licensed Windows or Office installation may legitimately use MAK, KMS, OEM, retail or Microsoft 365 subscription activation.");
        report.AppendLine("• VOLUME_KMSCLIENT or a KMS host is not by itself proof of piracy; organizations commonly use authorized volume licensing.");
        report.AppendLine("• This audit checks Windows Software Protection Platform, standard Office OSPP scripts and common activation-tool traces. It does not recursively search every file or extract full product keys.");
        report.AppendLine("• For definitive entitlement, compare the result with the purchase receipt, Microsoft account, device OEM records or your organization's licensing administrator.");

        EnsureData();
        var file = Path.Combine(DataDir, $"LicenseAudit_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
        File.WriteAllText(file, report.ToString());
        Log("Read-only Windows and Office license audit completed.");
        report.AppendLine($"\r\nReport saved to: {file}");
        progress?.Report("100|License audit completed.");
        return report.ToString();
    }

    private static string RunPowerShell(string command, int timeoutMs = 60000)
    {
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(command);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start PowerShell.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeoutMs))
        {
            process.Kill(true);
            throw new TimeoutException("Disk health query timed out.");
        }
        var output = outputTask.GetAwaiter().GetResult();
        var error = errorTask.GetAwaiter().GetResult();
        Log($"PowerShell disk query completed (exit {process.ExitCode}).");
        return output + (string.IsNullOrWhiteSpace(error) ? "" : Environment.NewLine + error);
    }

    private sealed record SmartctlReading(bool Available, double? EnduranceUsedPercent, bool? SmartPassed, string Model, string Temperature, string PowerOnHours, string Message);

    private static string EnsureSmartctlAssets()
    {
        const string folderName = "smartmontools-7.5";
        var folder = Path.Combine(DataDir, folderName);
        Directory.CreateDirectory(folder);
        CopyEmbeddedSmartctlAsset("WindowsToolkit.Assets.smartctl.exe", Path.Combine(folder, "smartctl.exe"));
        CopyEmbeddedSmartctlAsset("WindowsToolkit.Assets.drivedb.h", Path.Combine(folder, "drivedb.h"));
        CopyEmbeddedSmartctlAsset("WindowsToolkit.Assets.COPYING", Path.Combine(folder, "COPYING"));
        CopyEmbeddedSmartctlAsset("WindowsToolkit.Assets.smartmontools-7.5.tar.gz", Path.Combine(folder, "smartmontools-7.5.tar.gz"));
        return folder;
    }

    private static void CopyEmbeddedSmartctlAsset(string resourceName, string destination)
    {
        if (File.Exists(destination) && new FileInfo(destination).Length > 0) return;
        using var source = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName)
            ?? throw new FileNotFoundException($"Embedded SMART component is missing: {resourceName}");
        using var target = File.Create(destination);
        source.CopyTo(target);
    }

    private static bool TryReadJsonNumber(JsonElement element, out double value)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out value)) return true;
        if (element.ValueKind == JsonValueKind.String &&
            double.TryParse(element.GetString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out value)) return true;
        value = 0;
        return false;
    }

    private static double? ReadSmartctlNumber(JsonElement root, string objectName, string propertyName)
    {
        if (root.TryGetProperty(objectName, out var parent) &&
            parent.ValueKind == JsonValueKind.Object &&
            parent.TryGetProperty(propertyName, out var value) &&
            TryReadJsonNumber(value, out var number))
            return number;
        return null;
    }

    private static SmartctlReading ReadSmartctlDisk(int diskNumber)
    {
        try
        {
            var folder = EnsureSmartctlAssets();
            var executable = Path.Combine(folder, "smartctl.exe");
            var database = Path.Combine(folder, "drivedb.h");
            var psi = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("-j");
            psi.ArgumentList.Add("-a");
            psi.ArgumentList.Add("-B");
            psi.ArgumentList.Add(database);
            psi.ArgumentList.Add($"/dev/pd{diskNumber}");
            using var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start smartctl.");
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15000))
            {
                process.Kill(true);
                throw new TimeoutException("smartctl query timed out.");
            }
            var output = outputTask.GetAwaiter().GetResult();
            var error = errorTask.GetAwaiter().GetResult();
            if (string.IsNullOrWhiteSpace(output))
                return new(false, null, null, "", "", "", string.IsNullOrWhiteSpace(error) ? "No SMART JSON was returned." : error.Trim());

            using var document = JsonDocument.Parse(output);
            var root = document.RootElement;
            double? enduranceUsed = ReadSmartctlNumber(root, "endurance_used", "current_percent");
            if (!enduranceUsed.HasValue)
                enduranceUsed = ReadSmartctlNumber(root, "nvme_smart_health_information_log", "percentage_used");

            bool? smartPassed = null;
            if (root.TryGetProperty("smart_status", out var smartStatus) &&
                smartStatus.ValueKind == JsonValueKind.Object &&
                smartStatus.TryGetProperty("passed", out var passed) &&
                (passed.ValueKind == JsonValueKind.True || passed.ValueKind == JsonValueKind.False))
                smartPassed = passed.GetBoolean();

            var model = root.TryGetProperty("model_name", out var modelValue) ? modelValue.ToString() : "";
            var temperature = ReadSmartctlNumber(root, "temperature", "current") is double temp ? $"{temp:0.#} °C" : "Not reported";
            var hours = ReadSmartctlNumber(root, "power_on_time", "hours") is double powerHours ? $"{powerHours:N0} h" : "Not reported";
            var validEndurance = enduranceUsed.HasValue && double.IsFinite(enduranceUsed.Value) && enduranceUsed.Value >= 0 && enduranceUsed.Value <= 10000;
            var message = validEndurance ? "SMART endurance data available." :
                (string.IsNullOrWhiteSpace(error) ? "This drive/controller did not expose a normalized endurance percentage." : error.Trim());
            return new(true, validEndurance ? enduranceUsed : null, smartPassed, model, temperature, hours, message);
        }
        catch (Exception ex)
        {
            Log($"smartctl disk {diskNumber} query failed: {ex.Message}");
            return new(false, null, null, "", "", "", ex.Message);
        }
    }

    private static double? ReadWindowsWear(int diskNumber)
    {
        try
        {
            var raw = RunPowerShell($"$ErrorActionPreference='Stop'; $pd=Get-PhysicalDisk | Where-Object {{ $_.DeviceId -eq [string]{diskNumber} }} | Select-Object -First 1; if($null -eq $pd){{''}}else{{$r=$null; try{{$r=$pd | Get-StorageReliabilityCounter -ErrorAction Stop}}catch{{}}; if($null -ne $r -and $null -ne $r.Wear -and [double]$r.Wear -gt 0 -and [double]$r.Wear -le 100){{[string]([double]$r.Wear)}}else{{''}}}}", 15000).Trim();
            return double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var wear) ? wear : null;
        }
        catch { return null; }
    }

    public (bool HealthAvailable, double Health, string ValueText, string Detail, string Label) GetDashboardDiskSnapshot()
    {
        var root = Path.GetPathRoot(Environment.SystemDirectory) ?? Path.DirectorySeparatorChar.ToString();
        var drive = new DriveInfo(root);
        var freeGb = drive.AvailableFreeSpace / 1_000_000_000d;
        var totalGb = drive.TotalSize / 1_000_000_000d;
        var detail = $"{drive.Name} Free {freeGb:0.0}/{totalGb:0.0} GB";
        try
        {
            const string query = "$ErrorActionPreference='Stop'; $letter=$env:SystemDrive.TrimEnd(':'); $p=Get-Partition -DriveLetter $letter -ErrorAction Stop | Select-Object -First 1; $d=Get-Disk -Number $p.DiskNumber -ErrorAction Stop; $media=[string]$d.MediaType; if([string]::IsNullOrWhiteSpace($media) -or $media -eq 'Unspecified'){$pd=Get-PhysicalDisk | Where-Object { $_.DeviceId -eq [string]$d.Number } | Select-Object -First 1; if($null -ne $pd){$media=[string]$pd.MediaType}}; '{0}|{1}|{2}' -f $d.Number,$media,$d.HealthStatus";
            var raw = RunPowerShell(query).Trim();
            var parts = raw.Split('|');
            if (parts.Length < 3 || !int.TryParse(parts[0].Trim(), out var diskNumber))
                return (false, double.NaN, "N/A", detail, "DISK");

            var media = parts[1].Trim();
            var label = media.Equals("SSD", StringComparison.OrdinalIgnoreCase) ? "SSD" : "DISK";
            var smart = ReadSmartctlDisk(diskNumber);
            if (smart.EnduranceUsedPercent is double used)
            {
                var health = Math.Clamp(100d - used, 0d, 100d);
                var modelText = string.IsNullOrWhiteSpace(smart.Model) ? "" : $" • {smart.Model}";
                return (true, health, $"{health:0}%", detail + modelText, label);
            }

            // Windows Wear is a secondary source only when it reports a non-zero value.
            var windowsWear = ReadWindowsWear(diskNumber);
            if (windowsWear is double fallbackWear)
            {
                var health = 100d - fallbackWear;
                return (true, health, $"{health:0}%", detail + " • Windows Wear fallback", label);
            }
            return (false, double.NaN, "N/A", detail, label);
        }
        catch (Exception ex)
        {
            Log("Dashboard SMART health query failed: " + ex.Message);
            return (false, double.NaN, "N/A", detail, "DISK");
        }
    }

    public string GetDiskHealthReport()
    {
        var report = new StringBuilder($"DISK HEALTH MONITOR • {DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\n");
        report.AppendLine("SMART DATA SOURCE: smartmontools 7.5 (smartctl) with its bundled drive database.");
        report.AppendLine("Health percentage = 100 - SMART endurance_used.current_percent. NVMe Percentage Used is used when the normalized field is not present. NVMe usage may exceed 100%; remaining health is clamped to 0%.");
        report.AppendLine("For SATA, the percentage is shown only when smartmontools recognizes a model-specific endurance attribute and normalizes it. No generic SMART attribute is guessed.");
        report.AppendLine("Windows Storage Reliability Wear is used only as a secondary fallback when it reports a non-zero value. A missing/unsupported value remains N/A.\r\n");

        try
        {
            var raw = RunPowerShell("Get-CimInstance Win32_DiskDrive | ForEach-Object { '{0}|{1}|{2}|{3:N1}' -f $_.Index,$_.Model,$_.Status,($_.Size/1GB) }");
            var found = false;
            foreach (var line in raw.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('|');
                if (parts.Length < 4 || !int.TryParse(parts[0].Trim(), out var diskNumber)) continue;
                found = true;
                var smart = ReadSmartctlDisk(diskNumber);
                report.AppendLine("------------------------------------------------------------");
                report.AppendLine($"PHYSICAL DISK: {diskNumber} • {parts[1].Trim()}");
                report.AppendLine($"WINDOWS STATUS: {parts[2].Trim()} • CAPACITY: {parts[3].Trim()} GB");
                if (smart.EnduranceUsedPercent is double used)
                {
                    var health = Math.Clamp(100d - used, 0d, 100d);
                    report.AppendLine($"HEALTH REMAINING: {health:0.#}%  (SMART endurance used: {used:0.#}%)");
                }
                else
                {
                    var fallbackWear = ReadWindowsWear(diskNumber);
                    if (fallbackWear is double wear)
                        report.AppendLine($"HEALTH ESTIMATE: {100d - wear:0.#}% remaining (Windows Wear fallback: {wear:0.#}% used)");
                    else
                        report.AppendLine("HEALTH PERCENTAGE: N/A — no normalized SMART endurance value is available for this drive/controller.");
                }
                report.AppendLine($"SMART STATUS: {(smart.SmartPassed.HasValue ? (smart.SmartPassed.Value ? "PASSED" : "FAILED") : "Not reported")}");
                report.AppendLine($"MODEL: {(string.IsNullOrWhiteSpace(smart.Model) ? parts[1].Trim() : smart.Model)}");
                report.AppendLine($"TEMPERATURE: {smart.Temperature}");
                report.AppendLine($"POWER-ON TIME: {smart.PowerOnHours}");
                report.AppendLine($"SMART QUERY: {(smart.Available ? smart.Message : "Unavailable — " + smart.Message)}\r\n");
            }
            if (!found) report.AppendLine("Windows did not return any physical disk entries.");
        }
        catch (Exception ex)
        {
            report.AppendLine("Physical disk scan failed: " + ex.Message);
        }

        report.AppendLine("\r\nVOLUME CAPACITY");
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed))
        {
            try
            {
                var used = drive.TotalSize - drive.AvailableFreeSpace;
                var usedPercent = drive.TotalSize > 0 ? used * 100d / drive.TotalSize : 0;
                report.AppendLine($"{drive.Name} {drive.VolumeLabel} | {drive.DriveFormat} | {usedPercent:0.#}% used | Used {used / 1e9:0.0} GB / {drive.TotalSize / 1e9:0.0} GB | Free {drive.AvailableFreeSpace / 1e9:0.0} GB");
            }
            catch { }
        }

        var smartctlFolder = Path.Combine(DataDir, "smartmontools-7.5");
        report.AppendLine("\r\nTHIRD-PARTY COMPONENT");
        report.AppendLine("smartmontools 7.5 • GNU GPL v2. License and corresponding source archive are extracted beside smartctl.exe at:");
        report.AppendLine(smartctlFolder);
        report.AppendLine("The bundled source archive and COPYING file are provided for license compliance.");
        report.AppendLine("\r\nIMPORTANT: SMART data availability depends on the disk firmware, storage controller and driver. RAID/USB bridges may block pass-through. Windows SMART overall status is not converted into a percentage. Back up important data promptly if SMART reports FAILED or media errors.");
        EnsureData();
        var file = Path.Combine(DataDir, $"DiskHealth_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
        File.WriteAllText(file, report.ToString());
        Log("Detailed SMART disk health report generated using smartmontools.");
        report.AppendLine($"\r\nReport saved to: {file}");
        return report.ToString();
    }

    public async Task<string> OptimizeDrivesAsync(IProgress<string>? progress = null)
    {
        RequireAdmin();
        var drives = DriveInfo.GetDrives()
            .Where(d => d.IsReady && d.DriveType == DriveType.Fixed)
            .Select(d => d.Name.TrimEnd('\\'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (drives.Count == 0) return "No ready fixed drives were found.";

        var report = new StringBuilder($"WINDOWS DRIVE OPTIMIZATION • {DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\n");
        for (var index = 0; index < drives.Count; index++)
        {
            var drive = drives[index];
            var rangeStart = index * 100 / drives.Count;
            var rangeEnd = (index + 1) * 100 / drives.Count;
            progress?.Report($"{rangeStart}|Preparing drive {drive}...");
            report.AppendLine($"\r\n===== {drive} =====");

            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "defrag.exe"))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add(drive);
            psi.ArgumentList.Add("/O");
            psi.ArgumentList.Add("/U");
            psi.ArgumentList.Add("/V");

            using var process = Process.Start(psi) ?? throw new InvalidOperationException("Windows could not start the drive optimization tool.");
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            var readOutput = Task.Run(async () =>
            {
                while (await process.StandardOutput.ReadLineAsync() is { } line)
                {
                    lock (stdout) stdout.AppendLine(line);
                    var match = Regex.Match(line, @"(\d{1,3})\s*%");
                    if (match.Success && int.TryParse(match.Groups[1].Value, out var pct))
                    {
                        var bounded = Math.Clamp(pct, 0, 100);
                        var overall = rangeStart + (int)Math.Round((rangeEnd - rangeStart) * bounded / 100d);
                        progress?.Report($"{overall}|Optimizing {drive}: {bounded}%");
                    }
                }
            });
            var readError = Task.Run(async () =>
            {
                while (await process.StandardError.ReadLineAsync() is { } line)
                    lock (stderr) stderr.AppendLine(line);
            });

            await process.WaitForExitAsync();
            await Task.WhenAll(readOutput, readError);
            report.AppendLine(stdout.ToString());
            if (stderr.Length > 0) report.AppendLine("ERROR OUTPUT:\r\n" + stderr);
            report.AppendLine($"Exit code: {process.ExitCode}");
            if (process.ExitCode != 0) report.AppendLine("Windows reported an issue for this volume. Review the output above.");
            Log($"Drive optimization completed for {drive}; exit code {process.ExitCode}.");
            progress?.Report($"{rangeEnd}|Finished drive {drive}.");
        }

        report.AppendLine("\r\nWindows Optimize Drives selected the operation appropriate to each media type (for example, retrim for SSDs and defragmentation for HDDs when appropriate).");
        EnsureData();
        var file = Path.Combine(DataDir, $"DriveOptimize_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
        await File.WriteAllTextAsync(file, report.ToString());
        report.AppendLine($"\r\nReport saved to: {file}");
        progress?.Report("100|Drive optimization completed.");
        return report.ToString();
    }

    public async Task<string> NetworkTestAsync()
    {
        var b = new StringBuilder($"NETWORK TEST • {DateTime.Now}\r\nTarget: store.steampowered.com\r\n");
        try { var addresses = await System.Net.Dns.GetHostAddressesAsync("store.steampowered.com"); b.AppendLine("DNS: " + string.Join(", ", addresses.Select(a => a.ToString()))); }
        catch (Exception ex) { b.AppendLine("DNS failed: " + ex.Message); }
        try { using var ping = new Ping(); var r = await ping.SendPingAsync("store.steampowered.com", 4000); b.AppendLine($"Ping: {r.Status} {(r.Status == IPStatus.Success ? r.RoundtripTime + " ms" : "")}"); }
        catch (Exception ex) { b.AppendLine("Ping: " + ex.Message); }
        try { using var tcp = new TcpClient(); using var cts = new CancellationTokenSource(5000); await tcp.ConnectAsync("store.steampowered.com", 443, cts.Token); b.AppendLine("HTTPS TCP 443: Connected"); }
        catch (Exception ex) { b.AppendLine("HTTPS TCP 443: Failed — " + ex.Message); }
        EnsureData(); var file = Path.Combine(DataDir, $"Network_{DateTime.Now:yyyyMMdd_HHmmss}.txt"); await File.WriteAllTextAsync(file, b.ToString()); Log("Network diagnostics completed."); b.AppendLine("\r\nReport: " + file); return b.ToString();
    }
    public async Task<string> RunSystemRepairAsync(IProgress<string>? progress = null)
    {
        RequireAdmin();
        EnsureData();
        var file = Path.Combine(DataDir, $"Repair_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
        var report = new StringBuilder($"WINDOWS REPAIR REPORT • {DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\n");
        var commands = new[]
        {
            (Exe: "dism.exe", Args: "/Online /Cleanup-Image /RestoreHealth", Stage: "Step 1/2: DISM is checking and repairing the Windows image. This may take 10–30 minutes or longer."),
            (Exe: "sfc.exe", Args: "/scannow", Stage: "Step 2/2: SFC is checking protected Windows system files.")
        };

        foreach (var command in commands)
        {
            progress?.Report(command.Stage);
            report.AppendLine($"===== {command.Exe} {command.Args} =====");
            var executable = Path.Combine(Environment.SystemDirectory, command.Exe);
            var psi = new ProcessStartInfo(executable, command.Args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Windows could not start {command.Exe}.");
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            var stageIndex = Array.IndexOf(commands, command);
            var readStdout = Task.Run(async () =>
            {
                while (await process.StandardOutput.ReadLineAsync() is { } line)
                {
                    lock (stdout) stdout.AppendLine(line);
                    var match = Regex.Match(line, @"(\d{1,3}(?:\.\d+)?)\s*%");
                    if (match.Success && double.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var pct))
                    {
                        var overall = (int)Math.Clamp(stageIndex * 50 + Math.Round(Math.Clamp(pct, 0, 100) / 2d), 0, 100);
                        progress?.Report($"{overall}|{command.Exe} is running: {pct:0}%");
                    }
                }
            });
            var readStderr = Task.Run(async () =>
            {
                while (await process.StandardError.ReadLineAsync() is { } line)
                    lock (stderr) stderr.AppendLine(line);
            });
            await process.WaitForExitAsync();
            await Task.WhenAll(readStdout, readStderr);
            report.AppendLine(stdout.ToString());
            if (stderr.Length > 0) report.AppendLine("ERROR OUTPUT: " + stderr);
            report.AppendLine($"Exit code: {process.ExitCode}");
            report.AppendLine();
            await File.WriteAllTextAsync(file, report.ToString());
            if (process.ExitCode != 0)
                report.AppendLine($"NOTICE: {command.Exe} returned exit code {process.ExitCode}. Review the output above.");
        }

        await File.WriteAllTextAsync(file, report.ToString());
        Log("DISM and SFC repair sequence completed.");
        progress?.Report("Windows repair finished. Open the report to review the result.");
        return report.ToString() + "\r\nRepair report saved to:\r\n" + file;
    }
    public void OpenBackupFolder() { EnsureData(); Process.Start(new ProcessStartInfo("explorer.exe", $"\\\"{DataDir}\\\"") { UseShellExecute = true }); }
}

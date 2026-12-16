using System.IO;
using System.Diagnostics;
using System.ComponentModel;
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
    private static void EnsureData() => Directory.CreateDirectory(DataDir);
    // Nhật ký tệp đã được loại bỏ: mọi kết quả được trả về giao diện ứng dụng.
    private static void Log(string s) { }
    private static bool IsAdmin() => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    private const string CpuSettingsKey = @"Software\Andiez\WindowsToolkit\CpuSafeCheck";
    private const string ProcessorSubgroup = "SUB_PROCESSOR";
    private const string ProcessorMaximumSetting = "PROCTHROTTLEMAX";
    private const string ProcessorSubgroupGuid = "54533251-82be-4824-96c1-47b60b740d00";
    private const string ProcessorMaximumGuid = "bc5038f7-23e0-4960-96da-33abaf5935ec";

    private static void RunPowerCfgChecked(string arguments)
    {
        var output = Run("powercfg.exe", arguments);
        if (output.Contains("Exit code:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Windows không thể áp dụng thiết lập nguồn điện: " + output);
    }

    public string ApplyCpuPowerLimit(int percent)
    {
        RequireAdmin();
        if (percent is < 50 or > 100)
            throw new ArgumentOutOfRangeException(nameof(percent), "Mức giới hạn CPU phải nằm trong khoảng 50–100%.");

        var activeOutput = Run("powercfg.exe", "/getactivescheme");
        var match = Regex.Match(activeOutput, @"[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}");
        if (!match.Success) throw new InvalidOperationException("Không xác định được cấu hình nguồn Windows đang sử dụng.");
        var scheme = match.Value;
        var powerKeyPath = $@"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes\{scheme}\{ProcessorSubgroupGuid}\{ProcessorMaximumGuid}";
        using var powerKey = Registry.LocalMachine.OpenSubKey(powerKeyPath);
        var ac = powerKey?.GetValue("ACSettingIndex") is int acValue ? acValue : 100;
        var dc = powerKey?.GetValue("DCSettingIndex") is int dcValue ? dcValue : 100;

        using (var saved = Registry.CurrentUser.CreateSubKey(CpuSettingsKey))
        {
            if (saved?.GetValue("OriginalAC") is null)
            {
                saved?.SetValue("Scheme", scheme, RegistryValueKind.String);
                saved?.SetValue("OriginalAC", ac, RegistryValueKind.DWord);
                saved?.SetValue("OriginalDC", dc, RegistryValueKind.DWord);
            }
        }

        RunPowerCfgChecked($"/setacvalueindex {scheme} {ProcessorSubgroup} {ProcessorMaximumSetting} {percent}");
        RunPowerCfgChecked($"/setdcvalueindex {scheme} {ProcessorSubgroup} {ProcessorMaximumSetting} {percent}");
        RunPowerCfgChecked($"/S {scheme}");
        return $"Đã đặt mức CPU tối đa là {percent}% cho cả nguồn điện và pin trong cấu hình nguồn hiện tại.\r\n\r\nMức giới hạn thấp hơn có thể giảm nhiệt và điện năng nhưng cũng làm giảm hiệu năng. Nhiệt độ thực tế còn phụ thuộc tải, tản nhiệt và môi trường; không có mức nhiệt cố định được đảm bảo.\r\n\r\nThiết lập gốc đã được lưu trong Registry để có thể khôi phục.";
    }

    public string RestoreCpuPowerLimit()
    {
        RequireAdmin();
        using var saved = Registry.CurrentUser.OpenSubKey(CpuSettingsKey, writable: true);
        if (saved is null || saved.GetValue("Scheme") is not string scheme ||
            saved.GetValue("OriginalAC") is not int ac || saved.GetValue("OriginalDC") is not int dc)
            return "Không tìm thấy thiết lập CPU gốc đã lưu. Không có thay đổi nào được thực hiện.";

        RunPowerCfgChecked($"/setacvalueindex {scheme} {ProcessorSubgroup} {ProcessorMaximumSetting} {ac}");
        RunPowerCfgChecked($"/setdcvalueindex {scheme} {ProcessorSubgroup} {ProcessorMaximumSetting} {dc}");
        Run("powercfg.exe", $"/S {scheme}");
        saved.DeleteValue("Scheme", false);
        saved.DeleteValue("OriginalAC", false);
        saved.DeleteValue("OriginalDC", false);
        return "Đã khôi phục chính xác giới hạn CPU nguồn điện và pin về giá trị trước khi Windows Toolkit thay đổi.";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobCpuRateControl
    {
        public uint ControlFlags;
        public uint CpuRate;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenJobObject(uint desiredAccess, bool inheritHandle, string name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    public string ApplyProcessCpuLimit(int processId, int percent)
    {
        RequireAdmin();
        if (percent is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(percent));
        using var target = Process.GetProcessById(processId);
        if (processId == Environment.ProcessId || ProtectedProcessNames.Contains(target.ProcessName))
            throw new InvalidOperationException("Không thể giới hạn Windows Toolkit hoặc tiến trình hệ thống được bảo vệ.");

        var jobName = $@"Local\WindowsToolkitCpuLimit_{processId}";
        var job = CreateJobObject(IntPtr.Zero, jobName);
        if (job == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "Không thể tạo nhóm kiểm soát CPU.");

        var info = new JobCpuRateControl { ControlFlags = 0x1u | 0x4u, CpuRate = (uint)(percent * 100) };
        var memory = Marshal.AllocHGlobal(Marshal.SizeOf<JobCpuRateControl>());
        try
        {
            Marshal.StructureToPtr(info, memory, false);
            if (!SetInformationJobObject(job, 15, memory, (uint)Marshal.SizeOf<JobCpuRateControl>()))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows không hỗ trợ áp dụng giới hạn CPU cho nhóm tiến trình này.");

            var processHandle = OpenProcess(0x0100u | 0x0001u, false, processId);
            if (processHandle == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Không đủ quyền truy cập tiến trình. Hãy chạy ứng dụng bằng quyền Quản trị viên.");
            try
            {
                if (!AssignProcessToJobObject(job, processHandle))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Không thể đưa tiến trình vào nhóm kiểm soát CPU. Tiến trình có thể đã thuộc một nhóm Job khác của Windows.");
            }
            finally { CloseHandle(processHandle); }
        }
        finally
        {
            Marshal.FreeHGlobal(memory);
            CloseHandle(job);
        }
        return $"Đã áp dụng giới hạn CPU tối đa {percent}% cho tiến trình {target.ProcessName} (PID {processId}). Windows có thể từ chối nếu tiến trình đã thuộc một nhóm kiểm soát không tương thích.";
    }

    public string RestoreProcessCpuLimit(int processId)
    {
        var jobName = $@"Local\WindowsToolkitCpuLimit_{processId}";
        var job = OpenJobObject(0x0002u, false, jobName);
        if (job == IntPtr.Zero)
            return "Không tìm thấy giới hạn CPU do Windows Toolkit tạo cho PID này. Tiến trình có thể đã đóng hoặc giới hạn đã được gỡ.";
        try
        {
            var info = new JobCpuRateControl { ControlFlags = 0, CpuRate = 0 };
            var memory = Marshal.AllocHGlobal(Marshal.SizeOf<JobCpuRateControl>());
            try
            {
                Marshal.StructureToPtr(info, memory, false);
                if (!SetInformationJobObject(job, 15, memory, (uint)Marshal.SizeOf<JobCpuRateControl>()))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Không thể khôi phục giới hạn CPU cho tiến trình này.");
            }
            finally { Marshal.FreeHGlobal(memory); }
        }
        finally { CloseHandle(job); }
        return $"Đã gỡ giới hạn CPU do Windows Toolkit áp dụng cho PID {processId}.";
    }

    public string ClearGpuCache()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var paths = new[]
        {
            Path.Combine(local, "D3DSCache"),
            Path.Combine(local, "NVIDIA", "DXCache"),
            Path.Combine(local, "NVIDIA", "GLCache"),
            Path.Combine(local, "NVIDIA Corporation", "NV_Cache")
        };
        long deletedBytes = 0;
        var deletedFiles = 0;
        var skippedFiles = 0;
        foreach (var path in paths)
        {
            if (!Directory.Exists(path)) continue;
            try
            {
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        var length = new FileInfo(file).Length;
                        File.Delete(file);
                        deletedBytes += length;
                        deletedFiles++;
                    }
                    catch { skippedFiles++; }
                }
            }
            catch { skippedFiles++; }
        }
        return $"Đã dọn bộ nhớ đệm đồ họa.\r\nSố tệp đã xóa: {deletedFiles}\r\nDung lượng giải phóng ước tính: {deletedBytes / 1048576d:0.0} MB\r\nTệp đang được Windows hoặc trình điều khiển sử dụng sẽ được bỏ qua. Cache sẽ tự được tạo lại khi cần.";
    }
    private static void RequireAdmin() { if (!IsAdmin()) throw new InvalidOperationException("Hãy đóng ứng dụng và mở Windows Toolkit bằng quyền Quản trị viên để thực hiện thao tác này."); }
    private static string Run(string file, string args, int timeout = 120000)
    {
        using var p = new Process { StartInfo = new ProcessStartInfo(file, args) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true } };
        p.Start(); var stdout = p.StandardOutput.ReadToEnd(); var stderr = p.StandardError.ReadToEnd();
        if (!p.WaitForExit(timeout)) { p.Kill(true); throw new TimeoutException($"Lệnh {file} đã quá thời gian chờ."); }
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
        var m = new MemoryStatus(); if (!GlobalMemoryStatusEx(m)) throw new InvalidOperationException("Không thể đọc trạng thái bộ nhớ.");
        double total = m.TotalPhys / 1073741824d, free = m.AvailPhys / 1073741824d;
        return new(total, free, total - free, (int)m.MemoryLoad);
    }
    public string GetCpuName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\\DESCRIPTION\\System\\CentralProcessor\\0");
            var name = key?.GetValue("ProcessorNameString")?.ToString();
            return string.IsNullOrWhiteSpace(name) ? "Không xác định được tên bộ xử lý" : name.Trim();
        }
        catch { return "Không xác định được tên bộ xử lý"; }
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
    public sealed record CpuProcessRow(string Name, int Id, double CpuPercent, double RamMb);

    public async Task<List<CpuProcessRow>> GetTopCpuProcessesAsync()
    {
        var samples = new List<(Process Process, string Name, int Id, TimeSpan Cpu, double Ram)>();
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (process.Id == Environment.ProcessId || ProtectedProcessNames.Contains(process.ProcessName))
                {
                    process.Dispose();
                    continue;
                }
                samples.Add((process, process.ProcessName, process.Id, process.TotalProcessorTime,
                    Math.Round(process.WorkingSet64 / 1048576d, 1)));
            }
            catch { process.Dispose(); }
        }

        var started = System.Diagnostics.Stopwatch.StartNew();
        await Task.Delay(650);
        started.Stop();
        var elapsedMs = Math.Max(1, started.Elapsed.TotalMilliseconds);
        var results = new List<CpuProcessRow>();
        foreach (var sample in samples)
        {
            try
            {
                sample.Process.Refresh();
                var cpuDelta = sample.Process.TotalProcessorTime - sample.Cpu;
                var percent = Math.Clamp(cpuDelta.TotalMilliseconds / elapsedMs / Math.Max(1, Environment.ProcessorCount) * 100d, 0d, 100d);
                if (percent > 0.1)
                    results.Add(new CpuProcessRow(sample.Name, sample.Id, percent, sample.Ram));
            }
            catch { }
            finally { sample.Process.Dispose(); }
        }
        return results.OrderByDescending(p => p.CpuPercent).Take(30).ToList();
    }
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
                return $"Đã bỏ qua tiến trình hệ thống được bảo vệ (PID {processId}).";
            if (process.MainWindowHandle == IntPtr.Zero)
                return $"Đã bỏ qua {process.ProcessName} vì cửa sổ chính không còn tồn tại.";
            var name = process.ProcessName;
            if (!process.CloseMainWindow())
                return $"Không gửi được yêu cầu đóng bình thường tới {name} (PID {processId}); tiến trình vẫn được giữ nguyên.";
            if (process.WaitForExit(4000))
            {
                Log($"User-approved app closed gracefully: {name} (PID {processId}).");
                return $"Đã đóng ứng dụng: {name} (PID {processId}).";
            }
            return $"Đã gửi yêu cầu đóng {name} (PID {processId}) nhưng ứng dụng vẫn đang chạy. Không buộc tắt tiến trình; hãy kiểm tra xem ứng dụng có hộp thoại lưu dữ liệu hay không.";
        }
        catch (ArgumentException) { return $"Tiến trình PID {processId} đã tự kết thúc."; }
        catch (Exception ex) { return $"Không thể đóng tiến trình PID {processId}: {ex.Message}"; }
    }

    public string GetCpuReport()
    {
        var b = new StringBuilder($"BÁO CÁO CPU VÀ TIẾN TRÌNH • {DateTime.Now}\r\nWindows: {GetWindowsName()}\r\n\r\n");
        foreach (var p in GetTopProcesses()) b.AppendLine($"{p.Name,-35} PID {p.Id,7}  RAM {p.RamMb,8:0.0} MB");
        return b.ToString();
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
        var b = new StringBuilder("DANH SÁCH DỊCH VỤ TÙY CHỌN (CHỈ ĐỌC)\r\n");
        foreach (var n in OptionalServices)
        {
            var start = ReadStartValue(n); b.AppendLine($"{n}: " + (start is null ? "Chưa cài đặt" : $"Giá trị khởi động = {start}; " + (IsRunning(n) ? "Đang chạy" : "Không chạy")));
        }
        b.AppendLine("\r\nĐược bảo vệ: Print Spooler, Windows Update, Defender, âm thanh, DHCP, DNS, RPC, bộ nhớ ảo, NVIDIA và Xbox.");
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
        RequireAdmin(); SaveBaseline(); var b = new StringBuilder("CẤU HÌNH DỊCH VỤ TÙY CHỌN\r\n");
        var settings = new Dictionary<string, string> { ["SysMain"]="disabled", ["WSearch"]="demand", ["Fax"]="disabled", ["RemoteRegistry"]="disabled", ["RetailDemo"]="disabled", ["MapsBroker"]="demand", ["WMPNetworkSvc"]="demand" };
        foreach (var item in settings)
        {
            GuardProtected(item.Key); if (!ServiceExists(item.Key)) { b.AppendLine($"{item.Key}: chưa cài đặt, đã bỏ qua"); continue; }
            var result = Run("sc.exe", $"config \"{item.Key}\" start= {item.Value}");
            if (item.Value == "disabled") result += Environment.NewLine + Run("sc.exe", $"stop \"{item.Key}\"");
            b.AppendLine($"{item.Key} -> {item.Value}\r\n{result}");
        }
        Log("Optional service profile applied."); return b.ToString();
    }
    public string RestoreServices()
    {
        RequireAdmin(); if (!File.Exists(BaselineFile)) return "Không tìm thấy bản sao lưu cấu hình dịch vụ. Không có thay đổi nào được thực hiện.";
        var items = JsonSerializer.Deserialize<List<ServiceBaseline>>(File.ReadAllText(BaselineFile)) ?? [];
        var b = new StringBuilder("KHÔI PHỤC CẤU HÌNH DỊCH VỤ BAN ĐẦU\r\n");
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
        var b = new StringBuilder("CÁC VỊ TRÍ CÓ THỂ DỌN (dung lượng ước tính)\r\n");
        foreach (var p in GetCachePaths()) { if (!Directory.Exists(p)) { b.AppendLine($"Bỏ qua (không tìm thấy): {p}"); continue; } long size = 0; try { size = Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories).Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } }); } catch { } b.AppendLine($"{p} — {size / 1048576d:0.0} MB"); }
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
        var b = new StringBuilder("KẾT QUẢ DỌN DẸP\r\n"); long deleted = 0;
        foreach (var path in GetCachePaths())
        {
            if (!Directory.Exists(path)) continue;
            try { foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)) try { var len = new FileInfo(f).Length; File.Delete(f); deleted += len; } catch { } 
                foreach (var d in Directory.EnumerateDirectories(path).OrderByDescending(x => x.Length)) try { Directory.Delete(d, true); } catch { }
                b.AppendLine("Đã xử lý: " + path);
            } catch (Exception ex) { b.AppendLine($"Đã bỏ qua {path}: {ex.Message}"); }
        }
        b.AppendLine($"Dung lượng đã giải phóng ước tính: {deleted:N0} byte"); Log("Temporary and selected caches cleaned."); return b.ToString();
    }
    public string SetGameMode()
    {
        BackupRegistry(@"HKCU\Software\Microsoft\GameBar", "GameBar");
        using var k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\GameBar"); k.SetValue("AllowAutoGameMode", 1, RegistryValueKind.DWord); k.SetValue("AutoGameModeEnabled", 1, RegistryValueKind.DWord);
        Log("Game Mode preferences enabled."); return "Đã bật tùy chọn Game Mode cho tài khoản Windows hiện tại. Hãy đăng xuất hoặc khởi động lại nếu Windows chưa cập nhật trạng thái.";
    }
    public string SetHags(bool enabled)
    {
        RequireAdmin(); var keyPath = @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers"; BackupRegistry(keyPath, "GraphicsDrivers");
        using var k = Registry.LocalMachine.CreateSubKey(keyPath);
        if (enabled) k.SetValue("HwSchMode", 2, RegistryValueKind.DWord); else k.DeleteValue("HwSchMode", false);
        Log(enabled ? "HAGS preference set to ON." : "HAGS override removed.");
        return enabled ? "Đã bật tùy chọn HAGS. Hãy khởi động lại Windows và kiểm tra trong Cài đặt đồ họa; tính năng cần trình điều khiển hỗ trợ." : "Đã xóa thiết lập HAGS ghi đè. Sau khi khởi động lại, Windows và trình điều khiển sẽ tự chọn mặc định.";
    }
    public string EnableFastStartup()
    {
        RequireAdmin(); BackupRegistry(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Power", "SessionManagerPower");
        Run("powercfg.exe", "/hibernate on");
        using var k = Registry.LocalMachine.CreateSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Power"); k.SetValue("HiberbootEnabled", 1, RegistryValueKind.DWord);
        Log("Hibernate and Fast Startup preference enabled."); return "Đã bật chế độ ngủ đông và tùy chọn Fast Startup. Hãy khởi động lại Windows để áp dụng.";
    }
    private void BackupRegistry(string key, string label)
    {
        EnsureData(); var file = Path.Combine(DataDir, $"{label}_{DateTime.Now:yyyyMMdd_HHmmss}.reg");
        Run("reg.exe", $"export \"{key}\" \"{file}\" /y"); Log($"Registry backup created: {file}");
    }


    public sealed record CrackLicenseKeyCandidate(string ProductName, string LicenseDescription, string LicenseStatus, string LastFive, string SourceScript, string Evidence, bool IsWindows);
    public sealed record CrackLicenseKeyReview(List<CrackLicenseKeyCandidate> Candidates, string EvidenceSummary);

    private static readonly string[] CrackToolIndicators = ["kmspico", "kmsauto", "autokms", "aact", "re-loader", "reloader", "ohook"];

    private List<string> FindKnownCrackToolIndicators()
    {
        var hits = new List<string>();
        try
        {
            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    if (CrackToolIndicators.Any(term => process.ProcessName.Contains(term, StringComparison.OrdinalIgnoreCase)))
                        hits.Add("Process: " + process.ProcessName);
                }
                catch { }
                finally { process.Dispose(); }
            }
        }
        catch { }

        try
        {
            var services = RunPowerShell("Get-CimInstance Win32_Service | ForEach-Object { '{0}|{1}|{2}' -f $_.Name,$_.DisplayName,$_.PathName }");
            foreach (var line in services.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                if (CrackToolIndicators.Any(term => line.Contains(term, StringComparison.OrdinalIgnoreCase)))
                    hits.Add("Service: " + line);
        }
        catch { }

        try
        {
            var tasks = RunPowerShell("Get-ScheduledTask | ForEach-Object { '{0}|{1}|{2}' -f $_.TaskName,$_.TaskPath,($_.Actions | Out-String) }");
            foreach (var line in tasks.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                if (CrackToolIndicators.Any(term => line.Contains(term, StringComparison.OrdinalIgnoreCase)))
                    hits.Add("Scheduled task: " + line);
        }
        catch { }

        var commonFolders = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
        }.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in commonFolders)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly))
                {
                    var name = Path.GetFileName(file);
                    if (CrackToolIndicators.Any(term => name.Contains(term, StringComparison.OrdinalIgnoreCase)))
                        hits.Add("File: " + file);
                }
            }
            catch { }
        }

        return hits.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool OfficeKeyStillInvalid(string output, string lastFive)
    {
        string status = "", description = "";
        foreach (var raw in output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.StartsWith("LICENSE NAME:", StringComparison.OrdinalIgnoreCase))
            {
                status = "";
                description = "";
            }
            else if (line.StartsWith("LICENSE DESCRIPTION:", StringComparison.OrdinalIgnoreCase))
                description = line["LICENSE DESCRIPTION:".Length..].Trim();
            else if (line.StartsWith("LICENSE STATUS:", StringComparison.OrdinalIgnoreCase))
                status = line["LICENSE STATUS:".Length..].Trim();
            else if (line.StartsWith("Last 5 characters of installed product key:", StringComparison.OrdinalIgnoreCase))
            {
                var suffix = line[(line.IndexOf(':') + 1)..].Trim();
                if (!suffix.Equals(lastFive, StringComparison.OrdinalIgnoreCase)) continue;
                var invalid = Regex.IsMatch(status, @"NOTIFICATIONS|UNLICENSED|NON[- ]?GENUINE", RegexOptions.IgnoreCase);
                return invalid || (IsKmsClientChannel(description) && Regex.IsMatch(status, @"^\s*-*LICENSED-*\s*$", RegexOptions.IgnoreCase));
            }
        }
        return false;
    }

    private static string[] FindOfficeLicenseScripts() =>
    new[]
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft Office", "root", "Office16", "OSPP.VBS"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft Office", "Office16", "OSPP.VBS"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft Office", "Office15", "OSPP.VBS"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Office", "root", "Office16", "OSPP.VBS"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Office", "Office16", "OSPP.VBS"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Office", "Office15", "OSPP.VBS")
    }.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static string RunOfficeLicenseCommand(string script, string argument, out int exitCode)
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
        psi.ArgumentList.Add(argument);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the Office licensing script.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60000))
        {
            process.Kill(true);
            throw new TimeoutException("Office licensing command timed out.");
        }
        exitCode = process.ExitCode;
        return stdout.GetAwaiter().GetResult() + Environment.NewLine + stderr.GetAwaiter().GetResult();
    }

    public CrackLicenseKeyReview GetCrackKeyRemovalReview()
    {
        // Do not require a running crack utility: many activators exit after setting a KMS client key.
        // KMS/Volume is a review signal, NOT proof of unauthorized use.
        var indicators = FindKnownCrackToolIndicators();
        var evidenceSummary = indicators.Count == 0
            ? "Không tìm thấy tiến trình/dịch vụ/tác vụ của công cụ kích hoạt đã biết."
            : "Known activation-tool indicators:" + Environment.NewLine + string.Join(Environment.NewLine, indicators);
        var candidates = new List<CrackLicenseKeyCandidate>();

        foreach (var script in FindOfficeLicenseScripts())
        {
            var output = RunOfficeLicenseCommand(script, "/dstatusall", out _);
            string product = "", description = "", status = "", lastFive = "";
            void AddCurrent()
            {
                if (string.IsNullOrWhiteSpace(lastFive)) return;
                var invalid = Regex.IsMatch(status, @"NOTIFICATIONS|UNLICENSED|NON[- ]?GENUINE", RegexOptions.IgnoreCase);
                var kmsClient = IsKmsClientChannel(description) || IsKmsClientChannel(product);
                if (!invalid && !kmsClient) return;

                var evidence = kmsClient
                    ? evidenceSummary + Environment.NewLine + "KMS/Volume client channel detected. This alone does NOT prove a crack; verify that this is not an organization/school license."
                    : evidenceSummary + Environment.NewLine + "Office reports a non-licensed/notification state.";
                var displayStatus = kmsClient && !invalid
                    ? status + " (KMS/Volume client — authorization needs review)"
                    : status;
                candidates.Add(new CrackLicenseKeyCandidate(product, description, displayStatus, lastFive, script, evidence, false));
            }

            foreach (var raw in output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim();
                if (line.StartsWith("LICENSE NAME:", StringComparison.OrdinalIgnoreCase))
                {
                    AddCurrent();
                    product = line["LICENSE NAME:".Length..].Trim();
                    description = ""; status = ""; lastFive = "";
                }
                else if (line.StartsWith("LICENSE DESCRIPTION:", StringComparison.OrdinalIgnoreCase))
                    description = line["LICENSE DESCRIPTION:".Length..].Trim();
                else if (line.StartsWith("LICENSE STATUS:", StringComparison.OrdinalIgnoreCase))
                    status = line["LICENSE STATUS:".Length..].Trim();
                else if (line.StartsWith("Last 5 characters of installed product key:", StringComparison.OrdinalIgnoreCase))
                    lastFive = line[(line.IndexOf(':') + 1)..].Trim();
            }
            AddCurrent();
        }

        // Always inspect Windows independently of crack-tool process/service indicators.
        var windowsScript = Path.Combine(Environment.SystemDirectory, "slmgr.vbs");
        if (File.Exists(windowsScript))
        {
            var windows = RunOfficeLicenseCommand(windowsScript, "/dlv", out _);
            var keyMatch = Regex.Match(windows, @"Partial Product Key:\s*([A-Z0-9]{5})", RegexOptions.IgnoreCase);
            var statusMatch = Regex.Match(windows, @"License Status:\s*([^\r\n]+)", RegexOptions.IgnoreCase);
            var nameMatch = Regex.Match(windows, @"Name:\s*([^\r\n]+)", RegexOptions.IgnoreCase);
            var descriptionMatch = Regex.Match(windows, @"Description:\s*([^\r\n]+)", RegexOptions.IgnoreCase);
            var windowsStatus = statusMatch.Success ? statusMatch.Groups[1].Value.Trim() : "";
            var windowsDescription = descriptionMatch.Success ? descriptionMatch.Groups[1].Value.Trim() : "";
            var invalid = Regex.IsMatch(windowsStatus, @"NOTIFICATION|UNLICENSED|NON[- ]?GENUINE", RegexOptions.IgnoreCase);
            var kmsClient = IsKmsClientChannel(windowsDescription);
            if (keyMatch.Success && (invalid || kmsClient))
            {
                var evidence = kmsClient
                    ? evidenceSummary + Environment.NewLine + "KMS/Volume client channel detected. This alone does NOT prove a crack; verify that this is not an organization/school license."
                    : evidenceSummary + Environment.NewLine + "Windows reports a non-licensed/notification state.";
                var displayStatus = kmsClient && !invalid
                    ? windowsStatus + " (KMS/Volume client — authorization needs review)"
                    : windowsStatus;
                candidates.Add(new CrackLicenseKeyCandidate(
                    nameMatch.Success ? nameMatch.Groups[1].Value.Trim() : "Windows",
                    windowsDescription,
                    displayStatus,
                    keyMatch.Groups[1].Value.ToUpperInvariant(),
                    windowsScript,
                    evidence,
                    true));
            }
        }

        return new CrackLicenseKeyReview(candidates, evidenceSummary);
    }

    private static bool IsKmsClientChannel(string value) =>
        Regex.IsMatch(value ?? "", @"VOLUME[_ ]?KMSCLIENT|KMSCLIENT", RegexOptions.IgnoreCase);

    public string RemoveCrackLicenseKey(CrackLicenseKeyCandidate candidate)
    {
        RequireAdmin();
        if (candidate.LastFive.Length != 5 || candidate.LastFive.Any(ch => !char.IsLetterOrDigit(ch)))
            throw new InvalidOperationException("The partial product key is invalid; no change was made.");

        // The current license record is revalidated below. A crack utility may already have exited,
        // so its process/service presence is not a prerequisite for reviewing an installed KMS key.

        if (candidate.IsWindows)
        {
            var script = Path.Combine(Environment.SystemDirectory, "slmgr.vbs");
            var currentWindows = RunOfficeLicenseCommand(script, "/dlv", out _);
            var currentKey = Regex.Match(currentWindows, @"Partial Product Key:\s*([A-Z0-9]{5})", RegexOptions.IgnoreCase);
            var currentStatus = Regex.Match(currentWindows, @"License Status:\s*([^\r\n]+)", RegexOptions.IgnoreCase);
            var currentDescription = Regex.Match(currentWindows, @"Description:\s*([^\r\n]+)", RegexOptions.IgnoreCase);
            var currentState = currentStatus.Success ? currentStatus.Groups[1].Value : "";
            var currentChannel = currentDescription.Success ? currentDescription.Groups[1].Value : "";
            var invalidState = Regex.IsMatch(currentState, @"NOTIFICATION|UNLICENSED|NON[- ]?GENUINE", RegexOptions.IgnoreCase);
            var licensedKms = IsKmsClientChannel(currentChannel) && Regex.IsMatch(currentState, @"^\s*-*LICENSED-*\s*$", RegexOptions.IgnoreCase);
            if (!currentKey.Success || !currentKey.Groups[1].Value.Equals(candidate.LastFive, StringComparison.OrdinalIgnoreCase) ||
                !(invalidState || licensedKms))
                throw new InvalidOperationException("Windows key suffix or reviewable activation channel no longer matches. Re-scan; no change was made.");

            var output = RunOfficeLicenseCommand(script, "/upk", out var exitCode);
            Log($"Windows product key uninstall requested for partial key *****-{candidate.LastFive}; exit {exitCode}.");
            if (exitCode != 0) throw new InvalidOperationException(output);
            return "Windows product key uninstall command completed. Reboot or recheck activation status to confirm.";
        }

        if (!File.Exists(candidate.SourceScript) || !FindOfficeLicenseScripts().Contains(candidate.SourceScript, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("The Office licensing script changed or is no longer present. Re-scan; no change was made.");

        var current = RunOfficeLicenseCommand(candidate.SourceScript, "/dstatusall", out _);
        if (!OfficeKeyStillInvalid(current, candidate.LastFive))
            throw new InvalidOperationException("Office key/status no longer matches the reviewed candidate. Re-scan; no change was made.");

        var result = RunOfficeLicenseCommand(candidate.SourceScript, "/unpkey:" + candidate.LastFive, out var officeExitCode);
        Log($"Office product key uninstall requested for partial key *****-{candidate.LastFive}; exit {officeExitCode}.");
        if (officeExitCode != 0) throw new InvalidOperationException(result);
        return result + Environment.NewLine + "Office key removal command completed. Re-run License & Security Check to verify.";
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

        report.AppendLine("\r\nKết quả quét được hiển thị ngay trong Windows Toolkit; không tạo tệp báo cáo.");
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
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Không thể khởi chạy PowerShell.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeoutMs))
        {
            process.Kill(true);
            throw new TimeoutException("Đã hết thời gian chờ khi kiểm tra sức khỏe ổ đĩa.");
        }
        var output = outputTask.GetAwaiter().GetResult();
        var error = errorTask.GetAwaiter().GetResult();
        Log($"PowerShell disk query completed (exit {process.ExitCode}).");
        return output + (string.IsNullOrWhiteSpace(error) ? "" : Environment.NewLine + error);
    }

    private sealed record SmartDiskReading(double? Health, string Model, string Status, string Temperature, string PowerOnHours, string Source);
    private static readonly object SmartCacheLock = new();
    private static DateTime SmartCacheTime;
    private static int SmartCacheDisk = -1;
    private static SmartDiskReading? SmartCacheValue;

    private static string? GetBundledSmartctlPath()
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), $"WindowsToolkit-smartctl-{Environment.ProcessId}.exe");
            if (!File.Exists(path))
            {
                using var resource = typeof(ToolkitService).Assembly.GetManifestResourceStream("WindowsToolkit.smartctl.exe");
                if (resource is null) return null;
                using var output = File.Create(path);
                resource.CopyTo(output);
            }
            return path;
        }
        catch (Exception ex) { Log("smartctl extraction unavailable: " + ex.Message); return null; }
    }

    private static int? GetSystemPhysicalDiskNumber()
    {
        try
        {
            var raw = RunPowerShell("$ErrorActionPreference='Stop'; $l=$env:SystemDrive.TrimEnd(':'); (Get-Partition -DriveLetter $l -ErrorAction Stop | Select-Object -First 1).DiskNumber");
            var match = Regex.Match(raw, @"(?m)^\s*(\d+)\s*$");
            return match.Success && int.TryParse(match.Groups[1].Value, out var number) ? number : null;
        }
        catch (Exception ex) { Log("Could not map system volume to physical disk: " + ex.Message); return null; }
    }

    private static SmartDiskReading? ReadSmartctl(int diskNumber)
    {
        lock (SmartCacheLock)
        {
            if (SmartCacheDisk == diskNumber && DateTime.UtcNow - SmartCacheTime < TimeSpan.FromMinutes(1))
                return SmartCacheValue;
        }
        string? extractedPath = null;
        try
        {
            var smartctl = GetBundledSmartctlPath();
            extractedPath = smartctl;
            if (smartctl is null) return null;
            var psi = new ProcessStartInfo(smartctl) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            psi.ArgumentList.Add("-j"); psi.ArgumentList.Add("-a"); psi.ArgumentList.Add("-d"); psi.ArgumentList.Add("auto");
            psi.ArgumentList.Add($@"\\.\PhysicalDrive{diskNumber}");
            using var process = Process.Start(psi);
            if (process is null) return null;
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15000)) { process.Kill(true); return null; }
            var json = stdoutTask.GetAwaiter().GetResult();
            _ = stderrTask.GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string GetString(JsonElement parent, string name)
                => parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
            double? GetNumber(JsonElement parent, string name)
                => parent.TryGetProperty(name, out var value) && value.TryGetDouble(out var number) ? number : null;

            var model = GetString(root, "model_name");
            var status = root.TryGetProperty("smart_status", out var smartStatus) &&
                         smartStatus.TryGetProperty("passed", out var passed) && passed.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? (passed.GetBoolean() ? "PASSED" : "FAILED") : "NOT REPORTED";
            var temperature = "";
            var hours = "";
            double? health = null;
            var source = "Chỉ có trạng thái SMART; không có phần trăm đáng tin cậy";

            // smartctl 7.5 normalizes endurance data across ATA, SCSI and NVMe.
            if (root.TryGetProperty("endurance_used", out var endurance) &&
                endurance.TryGetProperty("current_percent", out var enduranceUsedValue) &&
                enduranceUsedValue.TryGetDouble(out var enduranceUsed) && enduranceUsed >= 0)
            {
                health = Math.Clamp(100d - enduranceUsed, 0d, 100d);
                source = $"SMART endurance_used ({enduranceUsed:0.#}% used)";
            }

            if (root.TryGetProperty("nvme_smart_health_information_log", out var nvme))
            {
                var used = GetNumber(nvme, "percentage_used");
                if (!health.HasValue && used.HasValue && used.Value >= 0)
                {
                    health = Math.Clamp(100d - used.Value, 0d, 100d);
                    source = $"NVMe Percentage Used ({used.Value:0.#}% used)";
                }
                var temp = GetNumber(nvme, "temperature");
                if (temp.HasValue) temperature = temp.Value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " °C";
                var power = GetNumber(nvme, "power_on_hours");
                if (power.HasValue) hours = power.Value.ToString("0", System.Globalization.CultureInfo.InvariantCulture);
            }
            else if (root.TryGetProperty("ata_smart_attributes", out var ata) &&
                     ata.TryGetProperty("table", out var table) && table.ValueKind == JsonValueKind.Array)
            {
                foreach (var attribute in table.EnumerateArray())
                {
                    var name = GetString(attribute, "name");
                    var normalized = GetNumber(attribute, "value");
                    if (normalized.HasValue && normalized.Value is >= 0 and <= 100 &&
                        (name.Equals("Percent_Lifetime_Remain", StringComparison.OrdinalIgnoreCase) ||
                         name.Equals("SSD_Life_Left", StringComparison.OrdinalIgnoreCase) ||
                         name.Equals("Media_Wearout_Indicator", StringComparison.OrdinalIgnoreCase) ||
                         name.Equals("Remaining_Lifetime_Perc", StringComparison.OrdinalIgnoreCase)))
                    {
                        health = normalized.Value;
                        source = $"ATA vendor SMART attribute: {name}";
                        break;
                    }
                }
            }

            var reading = new SmartDiskReading(health, model, status, temperature, hours, source);
            lock (SmartCacheLock) { SmartCacheDisk = diskNumber; SmartCacheTime = DateTime.UtcNow; SmartCacheValue = reading; }
            Log($"smartctl read PhysicalDrive{diskNumber}: {status}; health={(health.HasValue ? health.Value.ToString("0.#") + "%" : "unavailable")}.");
            return reading;
        }
        catch (Exception ex)
        {
            Log("smartctl query failed: " + ex.Message);
            lock (SmartCacheLock) { SmartCacheDisk = diskNumber; SmartCacheTime = DateTime.UtcNow; SmartCacheValue = null; }
            return null;
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(extractedPath))
            {
                try { if (File.Exists(extractedPath)) File.Delete(extractedPath); } catch { }
            }
        }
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
            var diskNumber = GetSystemPhysicalDiskNumber();
            if (diskNumber.HasValue)
            {
                var smart = ReadSmartctl(diskNumber.Value);
                if (smart?.Health is double smartHealth)
                    return (true, smartHealth, $"{smartHealth:0}%", detail, "SSD");
                if (smart is not null && !string.IsNullOrWhiteSpace(smart.Model))
                    detail += $" • {smart.Model}";
            }

            const string query = "$ErrorActionPreference='Stop'; $letter=$env:SystemDrive.TrimEnd(':'); $p=Get-Partition -DriveLetter $letter -ErrorAction Stop | Select-Object -First 1; $d=Get-Disk -Number $p.DiskNumber -ErrorAction Stop; $pd=Get-PhysicalDisk | Where-Object { $_.DeviceId -eq [string]$d.Number } | Select-Object -First 1; if($null -eq $pd){$pd=Get-PhysicalDisk | Where-Object { $_.FriendlyName -eq $d.FriendlyName } | Select-Object -First 1}; if($null -eq $pd){'UNKNOWN||'}else{$r=$null; try{$r=$pd | Get-StorageReliabilityCounter -ErrorAction Stop}catch{}; $wear=if($null -ne $r -and $null -ne $r.Wear -and [double]$r.Wear -gt 0 -and [double]$r.Wear -le 100){[string]([double]$r.Wear)}else{''}; '{0}|{1}|{2}' -f $pd.MediaType,$pd.HealthStatus,$wear}";
            var raw = RunPowerShell(query).Trim();
            var parts = raw.Split('|');
            var media = parts.Length > 0 ? parts[0].Trim() : "UNKNOWN";
            var label = media.Equals("SSD", StringComparison.OrdinalIgnoreCase) ? "SSD" : "DISK";
            if (parts.Length >= 3 && double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var wear) && wear > 0 && wear <= 100)
            {
                var health = 100d - wear;
                return (true, health, $"{health:0}%", detail, label);
            }
            return (false, double.NaN, "Không có dữ liệu", detail, label);
        }
        catch { return (false, double.NaN, "N/A", detail, "DISK"); }
    }

    public string GetDiskHealthReport()
    {
        var report = new StringBuilder($"DISK HEALTH MONITOR • {DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\n");
        report.AppendLine("SMART / ĐỘ TIN CẬY LƯU TRỮ");
        var systemDiskNumber = GetSystemPhysicalDiskNumber();
        if (systemDiskNumber.HasValue)
        {
            var smart = ReadSmartctl(systemDiskNumber.Value);
            report.AppendLine($"SMARTCTL SYSTEM DISK: PhysicalDrive{systemDiskNumber.Value}");
            report.AppendLine($"MODEL: {(string.IsNullOrWhiteSpace(smart?.Model) ? "Không có dữ liệu" : smart.Model)}");
            report.AppendLine($"SMART STATUS: {smart?.Status ?? "Không khả dụng"}");
            report.AppendLine($"SMART HEALTH: {(smart?.Health is double smartHealth ? smartHealth.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "% remaining" : "N/A")}");
            report.AppendLine($"HEALTH SOURCE: {smart?.Source ?? "smartctl unavailable or drive did not expose usable data"}");
            report.AppendLine($"TEMPERATURE: {(string.IsNullOrWhiteSpace(smart?.Temperature) ? "Not reported" : smart.Temperature)}");
            report.AppendLine($"POWER-ON HOURS: {(string.IsNullOrWhiteSpace(smart?.PowerOnHours) ? "Not reported" : smart.PowerOnHours)}");
        }
        report.AppendLine();
        report.AppendLine("A health estimate is shown only when Windows exposes a non-zero Wear value (percentage of endurance consumed). It is calculated as 100 - Wear. A reported Wear value of 0 is treated as unavailable because some storage drivers return 0 as an unsupported/default placeholder; this avoids displaying a misleading 100%. A genuinely new drive may therefore show N/A until a trustworthy SMART source is available.");
        report.AppendLine("If the controller, driver or USB/RAID bridge does not expose this value, the percentage is marked unavailable; it is never guessed.\r\n");

        var found = false;
        try
        {
            var raw = RunPowerShell("$ErrorActionPreference='Stop'; Get-PhysicalDisk | ForEach-Object { $d=$_; $r=$null; try { $r=$d | Get-StorageReliabilityCounter -ErrorAction Stop } catch {}; $wear=if($null -ne $r -and $null -ne $r.Wear -and [double]$r.Wear -ge 0 -and [double]$r.Wear -le 100){[math]::Round([double]$r.Wear,1)}else{$null}; $temp=if($null -ne $r){$r.Temperature}else{$null}; $hours=if($null -ne $r){$r.PowerOnHours}else{$null}; $readErr=if($null -ne $r){$r.ReadErrorsTotal}else{$null}; $writeErr=if($null -ne $r){$r.WriteErrorsTotal}else{$null}; $uncRead=if($null -ne $r){$r.ReadErrorsUncorrected}else{$null}; $uncWrite=if($null -ne $r){$r.WriteErrorsUncorrected}else{$null}; '{0}|{1}|{2}|{3}|{4}|{5}|{6}|{7}|{8}|{9}|{10}|{11}' -f $d.FriendlyName,$d.MediaType,$d.HealthStatus,($d.OperationalStatus -join ','),[math]::Round($d.Size/1GB,1),$wear,$temp,$hours,$readErr,$writeErr,$uncRead,$uncWrite }");
            foreach (var line in raw.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('|');
                if (parts.Length < 12) continue;
                found = true;
                report.AppendLine("------------------------------------------------------------");
                report.AppendLine($"DRIVE: {parts[0]}");
                report.AppendLine($"MEDIA: {parts[1]}   |   CAPACITY: {parts[4]} GB");
                report.AppendLine($"WINDOWS HEALTH: {parts[2]}   |   STATUS: {parts[3]}");
                if (double.TryParse(parts[5], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var wear) && wear > 0 && wear <= 100)
                    report.AppendLine($"HEALTH ESTIMATE: {100d - wear:0.#}% remaining  (wear used: {wear:0.#}%)");
                else
                    report.AppendLine("HEALTH PERCENTAGE: Not available from this drive/controller (no reliable Wear value).");
                report.AppendLine($"TEMPERATURE: {(string.IsNullOrWhiteSpace(parts[6]) ? "Not reported" : parts[6] + " °C")}");
                report.AppendLine($"POWER-ON HOURS: {(string.IsNullOrWhiteSpace(parts[7]) ? "Not reported" : parts[7])}");
                report.AppendLine($"TOTAL READ ERRORS: {(string.IsNullOrWhiteSpace(parts[8]) ? "Not reported" : parts[8])}");
                report.AppendLine($"TOTAL WRITE ERRORS: {(string.IsNullOrWhiteSpace(parts[9]) ? "Not reported" : parts[9])}");
                report.AppendLine($"UNCORRECTED READ ERRORS: {(string.IsNullOrWhiteSpace(parts[10]) ? "Not reported" : parts[10])}");
                report.AppendLine($"UNCORRECTED WRITE ERRORS: {(string.IsNullOrWhiteSpace(parts[11]) ? "Not reported" : parts[11])}\r\n");
            }
        }
        catch (Exception ex)
        {
            report.AppendLine("SMART / reliability data query unavailable: " + ex.Message);
        }

        if (!found)
        {
            report.AppendLine("Windows Storage Management không trả về dữ liệu độ tin cậy của ổ đĩa vật lý.");
            report.AppendLine("Trạng thái cơ bản của ổ đĩa (không phải phần trăm sức khỏe SMART):");
            try
            {
                report.AppendLine(RunPowerShell("Get-CimInstance Win32_DiskDrive | ForEach-Object { '{0}|{1}|{2}|{3:N1} GB' -f $_.Model,$_.Status,$_.MediaType,($_.Size/1GB) }"));
            }
            catch (Exception ex) { report.AppendLine("Fallback query failed: " + ex.Message); }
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

        report.AppendLine("\r\nIMPORTANT: Wear is a device-reported endurance value and is not available on every HDD, SSD, NVMe, RAID or USB enclosure. Windows HealthStatus alone is not converted into a percentage. Back up important data promptly if Windows reports Warning/Unhealthy, or if SMART reports uncorrected errors.");
        report.AppendLine("\r\nBáo cáo sức khỏe ổ đĩa được hiển thị ngay trong ứng dụng; không tạo tệp báo cáo.");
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
        if (drives.Count == 0) return "Không tìm thấy ổ đĩa cố định nào sẵn sàng để tối ưu.";

        var report = new StringBuilder($"WINDOWS DRIVE OPTIMIZATION • {DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\n");
        for (var index = 0; index < drives.Count; index++)
        {
            var drive = drives[index];
            var rangeStart = index * 100 / drives.Count;
            var rangeEnd = (index + 1) * 100 / drives.Count;
            progress?.Report($"{rangeStart}|Đang chuẩn bị ổ đĩa {drive}...");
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

            using var process = Process.Start(psi) ?? throw new InvalidOperationException("Windows không thể khởi chạy công cụ tối ưu ổ đĩa.");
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
                        progress?.Report($"{overall}|Đang tối ưu ổ {drive}: {bounded}%");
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
            if (stderr.Length > 0) report.AppendLine("THÔNG TIN LỖI:\r\n" + stderr);
            report.AppendLine($"Mã kết thúc: {process.ExitCode}");
            if (process.ExitCode != 0) report.AppendLine("Windows báo có vấn đề với ổ đĩa này. Hãy xem nội dung phía trên.");
            Log($"Drive optimization completed for {drive}; exit code {process.ExitCode}.");
            progress?.Report($"{rangeEnd}|Đã hoàn tất ổ đĩa {drive}.");
        }

        report.AppendLine("\r\nWindows đã tự chọn phương thức tối ưu phù hợp với từng loại ổ (ví dụ: Retrim cho SSD hoặc chống phân mảnh cho HDD khi cần).");
        report.AppendLine("\r\nKết quả tối ưu ổ đĩa đã được hiển thị trong ứng dụng; không tạo tệp báo cáo.");
        progress?.Report("100|Drive optimization completed.");
        return report.ToString();
    }

    public async Task<string> NetworkTestAsync()
    {
        const string target = "google.com";
        var b = new StringBuilder($"KIỂM TRA MẠNG • {DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\nMáy chủ đích: {target}\r\n\r\n");
        try
        {
            var addresses = await System.Net.Dns.GetHostAddressesAsync(target);
            b.AppendLine("DNS: " + string.Join(", ", addresses.Select(a => a.ToString())));
        }
        catch (Exception ex) { b.AppendLine("Không phân giải được DNS: " + ex.Message); }

        try
        {
            using var ping = new Ping();
            var result = await ping.SendPingAsync(target, 5000);
            b.AppendLine($"PING: {result.Status}" + (result.Status == IPStatus.Success ? $" • {result.RoundtripTime} ms • TTL {result.Options?.Ttl}" : ""));
        }
        catch (Exception ex) { b.AppendLine("PING không thành công: " + ex.Message); }

        b.AppendLine();
        b.AppendLine("Lưu ý: Một số mạng chặn ping ICMP. Ping thất bại không đồng nghĩa Steam hoặc Internet chắc chắn mất kết nối.");
        b.AppendLine("\r\nKết quả kiểm tra được hiển thị ngay trong ứng dụng; không tạo tệp báo cáo.");
        return b.ToString();
    }

    public async Task<string> ConfigureGoogleDnsAsync()
    {
        RequireAdmin();
        EnsureData();

        var backupPath = Path.Combine(DataDir, $"DNS_Backup_{DateTime.Now:yyyyMMdd_HHmmss}.json");
        var escapedBackupPath = backupPath.Replace("'", "''");
        var script = $@"
$ErrorActionPreference = 'Stop'
$backupPath = '{escapedBackupPath}'
$adapters = @(Get-NetAdapter -Physical | Where-Object {{ $_.Status -eq 'Up' }})
if ($adapters.Count -eq 0) {{ throw 'No connected physical network adapter was found.' }}

$backup = @()
foreach ($adapter in $adapters) {{
    $v4 = Get-DnsClientServerAddress -InterfaceIndex $adapter.ifIndex -AddressFamily IPv4 -ErrorAction Stop
    $v6 = Get-DnsClientServerAddress -InterfaceIndex $adapter.ifIndex -AddressFamily IPv6 -ErrorAction SilentlyContinue
    $backup += [pscustomobject]@{{
        InterfaceIndex = $adapter.ifIndex
        InterfaceName = $adapter.Name
        IPv4 = @($v4.ServerAddresses)
        IPv6 = @($v6.ServerAddresses)
    }}
}}
$backup | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $backupPath -Encoding UTF8

try {{
    $results = @()
    foreach ($adapter in $adapters) {{
        Set-DnsClientServerAddress -InterfaceIndex $adapter.ifIndex -AddressFamily IPv4 -ServerAddresses @('8.8.8.8','8.8.4.4') -ErrorAction Stop
        $ipv6Binding = Get-NetAdapterBinding -Name $adapter.Name -ComponentID ms_tcpip6 -ErrorAction SilentlyContinue
        if ($ipv6Binding -and $ipv6Binding.Enabled) {{
            Set-DnsClientServerAddress -InterfaceIndex $adapter.ifIndex -AddressFamily IPv6 -ServerAddresses @('2001:4860:4860::8888','2001:4860:4860::8844') -ErrorAction Stop
            $ipv6Result = 'IPv6 Google DNS configured'
        }} else {{
            $ipv6Result = 'IPv6 binding is disabled; IPv6 DNS was not changed'
        }}
        $results += ('Adapter: ' + $adapter.Name + ' (ifIndex ' + $adapter.ifIndex + ') - IPv4 Google DNS configured; ' + $ipv6Result)
    }}
    Clear-DnsClientCache
    $results
}} catch {{
    foreach ($old in $backup) {{
        try {{
            if (@($old.IPv4).Count -gt 0) {{
                Set-DnsClientServerAddress -InterfaceIndex $old.InterfaceIndex -AddressFamily IPv4 -ServerAddresses @($old.IPv4) -ErrorAction Stop
            }} else {{
                Set-DnsClientServerAddress -InterfaceIndex $old.InterfaceIndex -AddressFamily IPv4 -ResetServerAddresses -ErrorAction Stop
            }}
            if (@($old.IPv6).Count -gt 0) {{
                Set-DnsClientServerAddress -InterfaceIndex $old.InterfaceIndex -AddressFamily IPv6 -ServerAddresses @($old.IPv6) -ErrorAction SilentlyContinue
            }} else {{
                Set-DnsClientServerAddress -InterfaceIndex $old.InterfaceIndex -AddressFamily IPv6 -ResetServerAddresses -ErrorAction SilentlyContinue
            }}
        }} catch {{ }}
    }}
    throw
}}
";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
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
        psi.ArgumentList.Add("-EncodedCommand");
        psi.ArgumentList.Add(encoded);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Không thể khởi chạy PowerShell để cấu hình DNS.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch { }
            throw new TimeoutException("Đã hết thời gian chờ cấu hình DNS. Hãy kiểm tra cài đặt card mạng trước khi thử lại.");
        }
        var output = await outputTask;
        var error = await errorTask;
        if (process.ExitCode != 0)
            throw new InvalidOperationException("Windows không thể hoàn tất cấu hình DNS. Thiết lập DNS trước đó đã được sao lưu và hệ thống đã thử khôi phục.\r\n" + error + output);

        Log("Google DNS configured on connected physical adapters. Previous DNS settings backed up to " + backupPath);
        return "ĐÃ CẤU HÌNH DNS GOOGLE\r\n\r\n" + output +
               "\r\nIPv4: 8.8.8.8 / 8.8.4.4\r\nIPv6: 2001:4860:4860::8888 / 2001:4860:4860::8844 (nếu IPv6 đang bật)" +
               "\r\nĐã xóa bộ nhớ đệm DNS. Hãy khởi động lại Steam và kiểm tra kết nối." +
               "\r\n\r\nBản sao lưu DNS trước khi thay đổi được giữ lại để có thể khôi phục." +
               "\r\n\r\nLưu ý: Đổi DNS có thể giúp xử lý lỗi phân giải tên miền, nhưng không đảm bảo khắc phục mọi lỗi định tuyến của nhà mạng hoặc máy chủ Steam.";
    }

    public async Task<string> RunSystemRepairAsync(IProgress<string>? progress = null)
    {
        RequireAdmin();
        var report = new StringBuilder($"WINDOWS REPAIR REPORT • {DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\n");
        var commands = new[]
        {
            (Exe: "dism.exe", Args: "/Online /Cleanup-Image /RestoreHealth", Stage: "Bước 1/2: DISM đang kiểm tra và sửa ảnh hệ thống Windows. Có thể mất từ 10–30 phút hoặc lâu hơn."),
            (Exe: "sfc.exe", Args: "/scannow", Stage: "Bước 2/2: SFC đang kiểm tra các tệp hệ thống Windows được bảo vệ.")
        };

        foreach (var command in commands)
        {
            progress?.Report(command.Stage.Replace("Step 1/2: DISM is checking and repairing the Windows image. This may take 10–30 minutes or longer.", "Bước 1/2: DISM đang kiểm tra và sửa ảnh hệ thống Windows. Có thể mất từ 10–30 phút hoặc lâu hơn.").Replace("Step 2/2: SFC is checking protected Windows system files.", "Bước 2/2: SFC đang kiểm tra các tệp hệ thống Windows được bảo vệ."));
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
                        progress?.Report($"{overall}|{command.Exe} đang chạy: {pct:0}%");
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
            if (process.ExitCode != 0)
                report.AppendLine($"NOTICE: {command.Exe} returned exit code {process.ExitCode}. Review the output above.");
        }

        Log("Đã hoàn tất quy trình DISM và SFC.");
        progress?.Report("100|Đã hoàn tất sửa chữa Windows.");
        return report.ToString() + "\r\nKết quả được hiển thị trong ứng dụng; không tạo tệp báo cáo.";
    }
    public void OpenBackupFolder() { EnsureData(); Process.Start(new ProcessStartInfo("explorer.exe", $"\\\"{DataDir}\\\"") { UseShellExecute = true }); }
}

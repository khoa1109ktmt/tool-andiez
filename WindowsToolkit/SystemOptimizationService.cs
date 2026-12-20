using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace WindowsToolkit;

/// <summary>
/// Guarded, evidence-based system changes. Every mutating operation is narrow,
/// individually requested, backed up first, and verified after execution.
/// </summary>
public sealed class SystemOptimizationService
{
    private static readonly string DataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WindowsToolkit");
    private static readonly string ServiceBackupDirectory = Path.Combine(DataDirectory, "ServiceBackups");
    private static readonly string RegistryBackupDirectory = Path.Combine(DataDirectory, "RegistryBackups");
    private static readonly string PerformanceBaselinePath = Path.Combine(DataDirectory, "performance-baseline.json");

    private static readonly HashSet<string> OptionalServiceAllowlist = new(StringComparer.OrdinalIgnoreCase)
    {
        "SysMain", "WSearch", "Fax", "RemoteRegistry", "RetailDemo", "MapsBroker", "WMPNetworkSvc",
        "XblAuthManager", "XblGameSave", "XboxNetApiSvc", "XboxGipSvc"
    };

    private static readonly HashSet<string> ProtectedServices = new(StringComparer.OrdinalIgnoreCase)
    {
        "RpcSs", "DcomLaunch", "RpcEptMapper", "Winmgmt", "EventLog", "Schedule", "PlugPlay",
        "Power", "BFE", "MpsSvc", "WinDefend", "SecurityHealthService", "wuauserv", "BITS",
        "CryptSvc", "Dhcp", "Dnscache", "NlaSvc", "nsi", "LanmanWorkstation", "Audiosrv",
        "AudioEndpointBuilder", "SamSs", "LSM", "ProfSvc", "UserManager", "gpsvc", "Appinfo",
        "Spooler", "W32Time", "TrustedInstaller", "CoreMessagingRegistrar"
    };

    private sealed record ServiceBackup(string Name, string StartMode, bool WasRunning, DateTime SavedAt);
    private sealed record PerformanceSnapshot(DateTime CapturedAt, double CpuPercent, double RamUsedGb,
        double RamTotalGb, int RamPercent, int ProcessCount, double SystemDriveFreeGb, long UptimeSeconds);

    private static void EnsureDirectories()
    {
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(ServiceBackupDirectory);
        Directory.CreateDirectory(RegistryBackupDirectory);
    }

    private static bool IsAdministrator() =>
        new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    private static void RequireAdministrator()
    {
        if (!IsAdministrator())
            throw new InvalidOperationException("Thao tác này cần quyền Administrator. Hãy đóng ứng dụng và mở lại bằng Run as administrator.");
    }

    private static string RunSc(params string[] arguments)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo("sc.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(30000))
        {
            process.Kill(true);
            throw new TimeoutException("sc.exe không phản hồi trong 30 giây.");
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException((stdout + Environment.NewLine + stderr).Trim());
        return (stdout + Environment.NewLine + stderr).Trim();
    }

    private static (string DisplayName, string State, string StartMode) ReadService(string name)
    {
        using var searcher = new ManagementObjectSearcher(
            "SELECT Name, DisplayName, State, StartMode FROM Win32_Service WHERE Name='" + name.Replace("'", "''") + "'");
        using var results = searcher.Get();
        var item = results.Cast<ManagementObject>().FirstOrDefault()
            ?? throw new InvalidOperationException("Không tìm thấy Windows Service: " + name);
        using (item)
        {
            return (Convert.ToString(item["DisplayName"]) ?? name,
                Convert.ToString(item["State"]) ?? "Unknown",
                Convert.ToString(item["StartMode"]) ?? "Unknown");
        }
    }

    private static bool HasDependents(string name)
    {
        using var searcher = new ManagementObjectSearcher("SELECT Antecedent, Dependent FROM Win32_DependentService");
        foreach (ManagementObject relation in searcher.Get())
        {
            using (relation)
            {
                var antecedent = Convert.ToString(relation["Antecedent"]) ?? "";
                var dependent = Convert.ToString(relation["Dependent"]) ?? "";
                var antecedentName = Regex.Match(antecedent, @"Name=""([^""]+)""", RegexOptions.IgnoreCase);
                var dependentName = Regex.Match(dependent, @"Name=""([^""]+)""", RegexOptions.IgnoreCase);
                if (!antecedentName.Success || !dependentName.Success ||
                    !antecedentName.Groups[1].Value.Equals(name, StringComparison.OrdinalIgnoreCase))
                    continue;

                var dependentService = dependentName.Groups[1].Value;
                using var stateSearcher = new ManagementObjectSearcher(
                    "SELECT State FROM Win32_Service WHERE Name='" + dependentService.Replace("'", "''") + "'");
                if (stateSearcher.Get().Cast<ManagementObject>().Any(service =>
                {
                    using (service) return string.Equals(Convert.ToString(service["State"]), "Running", StringComparison.OrdinalIgnoreCase);
                }))
                    return true;
            }
        }
        return false;
    }

    private static string StartupArgument(string mode) => mode.ToLowerInvariant() switch
    {
        "disabled" => "disabled",
        "manual" => "demand",
        "automatic" => "auto",
        "auto" => "auto",
        _ => throw new ArgumentException("Chế độ hợp lệ: Disabled, Manual hoặc Automatic.")
    };

    public string GetHardwareOptimizationGuidance()
    {
        var totalRam = 0d;
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT TotalPhysicalMemory FROM Win32_ComputerSystem");
            foreach (ManagementObject item in searcher.Get())
            {
                using (item) totalRam = Convert.ToDouble(item["TotalPhysicalMemory"]) / 1073741824d;
            }
        }
        catch { }

        var cores = Environment.ProcessorCount;
        var b = new StringBuilder("ĐÁNH GIÁ TỐI ƯU THEO PHẦN CỨNG\r\n");
        b.AppendLine($"RAM: {(totalRam > 0 ? totalRam.ToString("0.0") + " GB" : "Không đọc được")} • CPU logic: {cores}");
        b.AppendLine($"Windows: {Environment.OSVersion.VersionString}");
        if (totalRam > 0 && totalRam <= 8.5)
        {
            b.AppendLine("\r\nNHÓM RAM 8 GB TRỞ XUỐNG");
            b.AppendLine("- Ưu tiên tìm ứng dụng khởi động cùng Windows và tiến trình nền thực sự tiêu thụ RAM; không tắt hàng loạt Services.");
            b.AppendLine("- Giữ pagefile ở chế độ System managed; không ép xóa standby list hoặc trim working set.");
            b.AppendLine("- Đóng ứng dụng người dùng không cần thiết bằng yêu cầu đóng bình thường; không kill tiến trình hệ thống.");
            b.AppendLine("- Giữ Windows Defender, Firewall, Update, RPC, DHCP/DNS, âm thanh và driver.");
        }
        else
        {
            b.AppendLine("\r\nNHÓM RAM TRÊN 8 GB");
            b.AppendLine("- Chỉ tối ưu khi có bằng chứng CPU/RAM/đĩa bị áp lực; không cần giảm số Services chỉ để làm đẹp danh sách.");
            b.AppendLine("- Đối chiếu tiến trình đứng đầu, thời gian khởi động và mức sử dụng ổ đĩa trước khi thay đổi.");
        }
        if (cores <= 4) b.AppendLine("- CPU ít lõi: tránh tác vụ nền nặng và tiện ích giám sát chạy liên tục.");
        else b.AppendLine("- CPU nhiều lõi: giữ thiết lập lập lịch và nguồn điện mặc định trừ khi benchmark có bằng chứng.");
        b.AppendLine("- Nếu ổ hệ thống gần đầy, giải phóng tệp tạm đã kiểm tra trước; không xóa dữ liệu cá nhân hoặc file game.");
        b.AppendLine("\r\nĐây là khuyến nghị theo cấu hình, không tự thay đổi hệ thống và không hứa hẹn tăng FPS.");
        return b.ToString();
    }

    public string SetOptionalServiceStartup(string name, string mode, bool stopIfRunning = false, bool startIfStopped = false)
    {
        RequireAdministrator();
        name = (name ?? "").Trim();
        if (!OptionalServiceAllowlist.Contains(name))
            throw new InvalidOperationException("Service này không nằm trong danh sách có thể thay đổi an toàn của Windows Toolkit. Chỉ cho phép các dịch vụ tùy chọn đã được đánh giá.");
        if (ProtectedServices.Contains(name))
            throw new InvalidOperationException("Windows Toolkit bảo vệ dịch vụ hệ thống quan trọng này.");

        var service = ReadService(name);
        if (HasDependents(name))
            throw new InvalidOperationException("Có dịch vụ khác đang phụ thuộc và chạy dựa trên dịch vụ này. Đã chặn thay đổi để tránh gây lỗi hệ thống.");

        EnsureDirectories();
        var backup = new ServiceBackup(name, service.StartMode, service.State.Equals("Running", StringComparison.OrdinalIgnoreCase), DateTime.Now);
        var backupPath = Path.Combine(ServiceBackupDirectory, $"{DateTime.Now:yyyyMMdd_HHmmss_fff}_{name}.json");
        File.WriteAllText(backupPath, JsonSerializer.Serialize(backup, new JsonSerializerOptions { WriteIndented = true }));

        try
        {
            RunSc("config", name, "start=", StartupArgument(mode));
            if (mode.Equals("Disabled", StringComparison.OrdinalIgnoreCase) &&
                service.State.Equals("Running", StringComparison.OrdinalIgnoreCase) && stopIfRunning)
            {
                RunSc("stop", name);
                var stopped = false;
                for (var attempt = 0; attempt < 30; attempt++)
                {
                    Thread.Sleep(500);
                    if (ReadService(name).State.Equals("Stopped", StringComparison.OrdinalIgnoreCase))
                    {
                        stopped = true;
                        break;
                    }
                }
                if (!stopped) throw new TimeoutException("Đã gửi lệnh dừng nhưng Service chưa chuyển sang Stopped sau 15 giây.");
            }
            if (mode.Equals("Automatic", StringComparison.OrdinalIgnoreCase) &&
                service.State.Equals("Stopped", StringComparison.OrdinalIgnoreCase) && startIfStopped)
            {
                RunSc("start", name);
                var started = false;
                for (var attempt = 0; attempt < 30; attempt++)
                {
                    Thread.Sleep(500);
                    if (ReadService(name).State.Equals("Running", StringComparison.OrdinalIgnoreCase))
                    {
                        started = true;
                        break;
                    }
                }
                if (!started) throw new TimeoutException("Đã gửi lệnh khởi động nhưng Service chưa chuyển sang Running sau 15 giây.");
            }
            var verified = ReadService(name);
            var expected = mode.Equals("Disabled", StringComparison.OrdinalIgnoreCase) ? "Disabled" :
                mode.Equals("Manual", StringComparison.OrdinalIgnoreCase) ? "Manual" : "Auto";
            if (!verified.StartMode.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Windows chưa xác nhận cấu hình mới. StartMode hiện tại: {verified.StartMode}. Bản sao lưu: {backupPath}");

            return $"ĐÃ CẬP NHẬT SERVICE: {verified.DisplayName} ({name})\r\nStartMode mới: {verified.StartMode}\r\nTrạng thái hiện tại: {verified.State}\r\nBản sao lưu trước thay đổi: {backupPath}\r\n" +
                (mode.Equals("Disabled", StringComparison.OrdinalIgnoreCase) && verified.State.Equals("Running", StringComparison.OrdinalIgnoreCase)
                    ? "Lưu ý: dịch vụ đang chạy chưa bị dừng. Có thể khởi động lại Windows để áp dụng hoàn toàn."
                    : "Đã xác minh lại cấu hình từ Windows.");
        }
        catch
        {
            try
            {
                RunSc("config", name, "start=", StartupArgument(service.StartMode));
                if (service.State.Equals("Running", StringComparison.OrdinalIgnoreCase) &&
                    ReadService(name).State.Equals("Stopped", StringComparison.OrdinalIgnoreCase))
                    RunSc("start", name);
                else if (service.State.Equals("Stopped", StringComparison.OrdinalIgnoreCase) &&
                    ReadService(name).State.Equals("Running", StringComparison.OrdinalIgnoreCase))
                    RunSc("stop", name);
            }
            catch { }
            throw;
        }
    }

    public string RestoreLatestServiceChange()
    {
        RequireAdministrator();
        EnsureDirectories();
        var backupFile = Directory.EnumerateFiles(ServiceBackupDirectory, "*.json")
            .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        if (backupFile is null) return "Chưa có bản sao lưu thay đổi Service để khôi phục.";

        var backup = JsonSerializer.Deserialize<ServiceBackup>(File.ReadAllText(backupFile))
            ?? throw new InvalidDataException("Bản sao lưu Service không hợp lệ.");
        if (!OptionalServiceAllowlist.Contains(backup.Name) || ProtectedServices.Contains(backup.Name))
            throw new InvalidOperationException("Bản sao lưu tham chiếu đến Service không được phép khôi phục.");

        RunSc("config", backup.Name, "start=", StartupArgument(backup.StartMode));
        var current = ReadService(backup.Name);
        if (backup.WasRunning && current.State.Equals("Stopped", StringComparison.OrdinalIgnoreCase))
            RunSc("start", backup.Name);
        else if (!backup.WasRunning && current.State.Equals("Running", StringComparison.OrdinalIgnoreCase))
            RunSc("stop", backup.Name);

        var verified = ReadService(backup.Name);
        return $"ĐÃ KHÔI PHỤC: {backup.Name}\r\nStartMode ban đầu: {backup.StartMode}\r\nTrạng thái hiện tại: {verified.State}\r\nNguồn sao lưu: {backupFile}";
    }

    private static readonly string[] AutomaticServiceCandidates =
    {
        "RemoteRegistry", "Fax", "RetailDemo", "MapsBroker", "WMPNetworkSvc"
    };

    public string CheckAutomaticServiceOptimization()
    {
        var b = new StringBuilder("KIỂM TRA DỊCH VỤ CÓ THỂ TỐI ƯU TỰ ĐỘNG\r\n");
        b.AppendLine("Chỉ xét nhóm dịch vụ tùy chọn đã được đánh giá trước; không đụng tới dịch vụ lõi, bảo mật, mạng, âm thanh, driver, tìm kiếm Windows, SysMain hoặc dịch vụ Xbox/Game.");
        var eligible = 0;
        foreach (var name in AutomaticServiceCandidates)
        {
            try
            {
                var service = ReadService(name);
                var reason = ProtectedServices.Contains(name) ? "BẢO VỆ" :
                    HasDependents(name) ? "BỎ QUA - CÓ DỊCH VỤ PHỤ THUỘC ĐANG CHẠY" :
                    service.StartMode.Equals("Disabled", StringComparison.OrdinalIgnoreCase) ? "ĐÃ TẮT" :
                    "ĐỦ ĐIỀU KIỆN ĐỂ TỐI ƯU";
                if (reason == "ĐỦ ĐIỀU KIỆN ĐỂ TỐI ƯU") eligible++;
                b.AppendLine($"[{reason}] {service.DisplayName} ({name}) • {service.State} • Startup: {service.StartMode}");
            }
            catch (Exception ex) { b.AppendLine($"[KHÔNG CÓ / KHÔNG ĐỌC ĐƯỢC] {name} • {ex.Message}"); }
        }
        b.AppendLine($"\r\nTổng dịch vụ đủ điều kiện: {eligible}");
        b.AppendLine("Lưu ý: danh sách này là nhóm dịch vụ tùy chọn có thể tối ưu theo chính sách an toàn, không khẳng định mọi máy đều không sử dụng chúng. Các dịch vụ không nằm trong danh sách sẽ không bị thay đổi.");
        return b.ToString();
    }

    public string OptimizeOptionalServicesAutomatically(IProgress<string>? progress = null)
    {
        RequireAdministrator();
        EnsureDirectories();
        var batchId = "Auto_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
        var batchDirectory = Path.Combine(ServiceBackupDirectory, batchId);
        Directory.CreateDirectory(batchDirectory);
        var b = new StringBuilder("KẾT QUẢ TỐI ƯU WINDOWS SERVICES TỰ ĐỘNG\r\n");
        b.AppendLine("Đã tạo thư mục sao lưu trước khi thay đổi: " + batchDirectory);
        var changed = 0; var skipped = 0; var failed = 0;
        for (var i = 0; i < AutomaticServiceCandidates.Length; i++)
        {
            var name = AutomaticServiceCandidates[i];
            try
            {
                var service = ReadService(name);
                if (service.StartMode.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
                {
                    b.AppendLine($"[ĐÃ TẮT TỪ TRƯỚC] {service.DisplayName} ({name})");
                    skipped++;
                    continue;
                }
                if (ProtectedServices.Contains(name) || HasDependents(name))
                {
                    b.AppendLine($"[BỎ QUA - AN TOÀN] {service.DisplayName} ({name}): dịch vụ được bảo vệ hoặc có dịch vụ phụ thuộc đang chạy.");
                    skipped++;
                    continue;
                }

                var backup = new ServiceBackup(name, service.StartMode,
                    service.State.Equals("Running", StringComparison.OrdinalIgnoreCase), DateTime.Now);
                var backupPath = Path.Combine(batchDirectory, name + ".json");
                File.WriteAllText(backupPath, JsonSerializer.Serialize(backup, new JsonSerializerOptions { WriteIndented = true }));
                try
                {
                    RunSc("config", name, "start=", "disabled");
                    if (service.State.Equals("Running", StringComparison.OrdinalIgnoreCase))
                    {
                        RunSc("stop", name);
                        var stopped = false;
                        for (var attempt = 0; attempt < 20; attempt++)
                        {
                            Thread.Sleep(500);
                            if (ReadService(name).State.Equals("Stopped", StringComparison.OrdinalIgnoreCase))
                            { stopped = true; break; }
                        }
                        if (!stopped) throw new TimeoutException("Service không dừng trong 10 giây.");
                    }
                    var verified = ReadService(name);
                    if (!verified.StartMode.Equals("Disabled", StringComparison.OrdinalIgnoreCase) ||
                        verified.State.Equals("Running", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Windows chưa xác nhận trạng thái Disabled/Stopped.");
                    b.AppendLine($"[ĐÃ TỐI ƯU] {verified.DisplayName} ({name}) • Disabled • Stopped");
                    changed++;
                }
                catch
                {
                    try
                    {
                        RunSc("config", name, "start=", StartupArgument(service.StartMode));
                        if (service.State.Equals("Running", StringComparison.OrdinalIgnoreCase) &&
                            ReadService(name).State.Equals("Stopped", StringComparison.OrdinalIgnoreCase))
                            RunSc("start", name);
                    }
                    catch { }
                    if (File.Exists(backupPath)) File.Delete(backupPath);
                    throw;
                }
            }
            catch (Exception ex)
            {
                b.AppendLine($"[THẤT BẠI / BỎ QUA] {name}: {ex.Message}");
                failed++;
            }
            progress?.Report($"{(i + 1) * 100 / AutomaticServiceCandidates.Length}|Đang xử lý Services ({i + 1}/{AutomaticServiceCandidates.Length})...");
        }
        b.AppendLine($"\r\nTổng kết: {changed} đã tắt • {skipped} bỏ qua • {failed} lỗi.");
        b.AppendLine("Không thay đổi SysMain, Windows Search, dịch vụ Xbox/Game hoặc dịch vụ lõi.");
        b.AppendLine("Có thể khôi phục toàn bộ thay đổi của lần tối ưu gần nhất bằng chức năng khôi phục.");
        progress?.Report("100|Đã hoàn tất tối ưu Services và kiểm tra lại trạng thái.");
        return b.ToString();
    }

    public string RestoreLatestAutomaticServiceOptimization()
    {
        RequireAdministrator();
        EnsureDirectories();
        var folder = Directory.EnumerateDirectories(ServiceBackupDirectory, "Auto_*")
            .OrderByDescending(Directory.GetLastWriteTimeUtc).FirstOrDefault();
        if (folder is null) return "Chưa có bản sao lưu tối ưu tự động để khôi phục.";

        var b = new StringBuilder("KHÔI PHỤC LẦN TỐI ƯU SERVICES GẦN NHẤT\\r\\n");
        var restored = 0; var failed = 0;
        foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
        {
            try
            {
                var backup = JsonSerializer.Deserialize<ServiceBackup>(File.ReadAllText(file))
                    ?? throw new InvalidDataException("Bản sao lưu không hợp lệ.");
                if (!AutomaticServiceCandidates.Contains(backup.Name, StringComparer.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Service không thuộc nhóm tự động.");

                RunSc("config", backup.Name, "start=", StartupArgument(backup.StartMode));
                var current = ReadService(backup.Name);
                var expectedState = backup.WasRunning ? "Running" : "Stopped";

                if (backup.WasRunning && current.State.Equals("Stopped", StringComparison.OrdinalIgnoreCase))
                    RunSc("start", backup.Name);
                else if (!backup.WasRunning && current.State.Equals("Running", StringComparison.OrdinalIgnoreCase))
                    RunSc("stop", backup.Name);

                var stateRestored = false;
                for (var attempt = 0; attempt < 30; attempt++)
                {
                    var verified = ReadService(backup.Name);
                    if (verified.State.Equals(expectedState, StringComparison.OrdinalIgnoreCase))
                    {
                        stateRestored = true;
                        break;
                    }
                    Thread.Sleep(500);
                }

                var final = ReadService(backup.Name);
                if (!final.StartMode.Equals(backup.StartMode, StringComparison.OrdinalIgnoreCase) &&
                    !(backup.StartMode.Equals("Automatic", StringComparison.OrdinalIgnoreCase) && final.StartMode.Equals("Auto", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("Không xác minh được Startup mode sau khôi phục.");
                if (!stateRestored || !final.State.Equals(expectedState, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Không khôi phục được trạng thái {expectedState}; trạng thái hiện tại: {final.State}.");

                b.AppendLine($"[ĐÃ KHÔI PHỤC] {backup.Name} • {final.StartMode} • {final.State}");
                restored++;
            }
            catch (Exception ex) { b.AppendLine($"[LỖI] {Path.GetFileName(file)}: {ex.Message}"); failed++; }
        }
        b.AppendLine($"\\r\\nTổng kết: {restored} khôi phục • {failed} lỗi.");
        b.AppendLine("Bản sao lưu vẫn được giữ lại để đối chiếu.");
        return b.ToString();
    }

    public string AuditCurrentUserStartupEntries()
    {
        var path = @"Software\Microsoft\Windows\CurrentVersion\Run";
        using var key = Registry.CurrentUser.OpenSubKey(path);
        var b = new StringBuilder("HKCU STARTUP ENTRIES • CHỈ ĐỌC\r\n");
        if (key is null) return b.AppendLine("Không có khóa Run.").ToString();
        foreach (var valueName in key.GetValueNames())
        {
            var command = Convert.ToString(key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames)) ?? "";
            var target = ResolveExecutable(command);
            b.AppendLine($"{valueName} = {command}");
            b.AppendLine(string.IsNullOrWhiteSpace(target) ? "  Không xác định được file thực thi; không tự động kết luận." :
                File.Exists(target) ? "  [TỒN TẠI] " + target : "  [CẦN KIỂM TRA - FILE KHÔNG TỒN TẠI] " + target);
        }
        b.AppendLine("\r\nKhông xóa khóa Registry chỉ vì đường dẫn không tồn tại. Kiểm tra lại tên ứng dụng, cài đặt lại, biến môi trường và lệnh gọi trước khi xử lý.");
        return b.ToString();
    }

    private static string ResolveExecutable(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return "";
        var expanded = Environment.ExpandEnvironmentVariables(command.Trim());
        var quoted = Regex.Match(expanded, "^\\s*\"([^\"]+\\.exe)\"", RegexOptions.IgnoreCase);
        if (quoted.Success) return quoted.Groups[1].Value;
        var unquoted = Regex.Match(expanded, "^\\s*(.+?\\.exe)(?:\\s|$)", RegexOptions.IgnoreCase);
        return unquoted.Success ? unquoted.Groups[1].Value.Trim().Trim('"') : "";
    }

    public string RemoveMissingCurrentUserStartupEntry(string valueName)
    {
        RequireAdministrator();
        valueName = (valueName ?? "").Trim();
        if (string.IsNullOrWhiteSpace(valueName)) throw new ArgumentException("Tên mục Startup không được để trống.");
        const string registryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        using var key = Registry.CurrentUser.OpenSubKey(registryPath, writable: true)
            ?? throw new InvalidOperationException("Không tìm thấy HKCU Run.");
        var command = Convert.ToString(key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames)) ?? "";
        if (string.IsNullOrWhiteSpace(command)) throw new InvalidOperationException("Không tìm thấy giá trị Startup có tên đó.");
        var target = ResolveExecutable(command);
        if (string.IsNullOrWhiteSpace(target))
            throw new InvalidOperationException("Không phân tích được đường dẫn EXE một cách chắc chắn. Đã chặn xóa.");
        if (File.Exists(target))
            throw new InvalidOperationException("File đích vẫn tồn tại. Đây không phải mục mồ côi; đã chặn xóa.");
        EnsureDirectories();
        var backupPath = Path.Combine(RegistryBackupDirectory, $"HKCU_Run_{DateTime.Now:yyyyMMdd_HHmmss_fff}.reg");
        using (var process = new Process())
        {
            process.StartInfo = new ProcessStartInfo("reg.exe", $"export \"HKCU\\{registryPath}\" \"{backupPath}\" /y")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            process.Start();
            var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            if (!process.WaitForExit(15000))
            {
                try { process.Kill(true); } catch { }
                throw new TimeoutException("reg.exe export bị treo; không xóa Registry value.");
            }
            if (process.ExitCode != 0 || !File.Exists(backupPath))
                throw new InvalidOperationException("Không tạo được Registry backup; không xóa giá trị. " + output);
        }

        key.DeleteValue(valueName, throwOnMissingValue: true);
        if (key.GetValue(valueName) is not null)
            throw new InvalidOperationException("Windows chưa xác nhận giá trị đã được xóa. Bản sao lưu: " + backupPath);
        return $"ĐÃ XÓA MỘT MỤC STARTUP MỒ CÔI ĐÃ XÁC MINH\r\nTên: {valueName}\r\nLệnh cũ: {command}\r\nFile đích không tồn tại: {target}\r\nRegistry backup: {backupPath}\r\nChỉ xóa đúng một value HKCU Run; không xóa khóa Registry.";
    }

    private static IEnumerable<string> SafeCacheRoots()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return new[]
        {
            Path.Combine(local, "Temp"), Path.Combine(windows, "Temp"),
            Path.Combine(local, "D3DSCache"), Path.Combine(local, "NVIDIA", "DXCache"),
            Path.Combine(local, "NVIDIA", "GLCache"), Path.Combine(local, "NVIDIA Corporation", "NV_Cache"),
            Path.Combine(roaming, "discord", "Cache"), Path.Combine(roaming, "discord", "Code Cache"),
            Path.Combine(roaming, "discord", "GPUCache")
        }.Where(Directory.Exists).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    public string CleanApprovedCaches(IProgress<string>? progress = null)
    {
        var roots = SafeCacheRoots().ToArray();
        var deletedFiles = 0;
        var skippedFiles = 0;
        long deletedBytes = 0;
        var cutoff = DateTime.UtcNow.AddHours(-24);
        var b = new StringBuilder("DỌN CACHE THEO DANH SÁCH AN TOÀN\r\n");
        b.AppendLine("Chỉ xử lý TEMP, shader cache GPU và cache Discord đã cho phép; không xóa cache trình duyệt, profile, cookie, mật khẩu hoặc dữ liệu game.");
        for (var i = 0; i < roots.Length; i++)
        {
            var root = roots[i];
            var pending = new Stack<string>();
            pending.Push(root);
            long rootBytes = 0;
            var rootDeleted = 0;
            while (pending.Count > 0)
            {
                var directory = pending.Pop();
                try
                {
                    if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
                    foreach (var file in Directory.EnumerateFiles(directory))
                    {
                        try
                        {
                            var info = new FileInfo(file);
                            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LastWriteTimeUtc > cutoff)
                            { skippedFiles++; continue; }
                            var length = info.Length;
                            info.Delete();
                            deletedBytes += length;
                            rootBytes += length;
                            deletedFiles++;
                            rootDeleted++;
                        }
                        catch { skippedFiles++; }
                    }
                    foreach (var child in Directory.EnumerateDirectories(directory))
                    {
                        try
                        {
                            if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0) pending.Push(child);
                        }
                        catch { }
                    }
                }
                catch { skippedFiles++; }
            }
            b.AppendLine($"{root}: {rootDeleted} tệp • {rootBytes / 1048576d:0.0} MB");
            progress?.Report($"{(i + 1) * 100 / Math.Max(1, roots.Length)}|Đang dọn cache an toàn ({i + 1}/{roots.Length})...");
        }
        b.AppendLine($"\r\nTổng đã xóa: {deletedFiles:N0} tệp • {deletedBytes / 1048576d:0.0} MB");
        b.AppendLine($"Đã bỏ qua: {skippedFiles:N0} tệp (đang dùng, mới hơn 24 giờ, không đủ quyền hoặc không an toàn).");
        b.AppendLine("Không xóa thư mục gốc; không đi qua junction/symlink; không xóa dữ liệu cá nhân.");
        progress?.Report("100|Hoàn tất dọn cache an toàn.");
        return b.ToString();
    }

    private static PerformanceSnapshot CaptureSnapshot()
    {
        double totalRam = 0, availableRam = 0;
        var ramPercent = 0;
        var status = new MemoryStatusNative();
        if (GlobalMemoryStatusEx(status))
        {
            totalRam = status.TotalPhys / 1073741824d;
            availableRam = status.AvailPhys / 1073741824d;
            ramPercent = (int)status.MemoryLoad;
        }

        var cpu = 0d;
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT LoadPercentage FROM Win32_Processor");
            var values = searcher.Get().Cast<ManagementObject>().Select(item =>
            {
                using (item) return Convert.ToDouble(item["LoadPercentage"] ?? 0);
            }).ToArray();
            if (values.Length > 0) cpu = values.Average();
        }
        catch { }

        var processCount = 0;
        try
        {
            var processes = Process.GetProcesses();
            processCount = processes.Length;
            foreach (var process in processes) process.Dispose();
        }
        catch { }
        var systemRoot = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.System)) ?? "C:\\";
        var drive = DriveInfo.GetDrives().FirstOrDefault(d => d.IsReady && d.RootDirectory.FullName.Equals(systemRoot, StringComparison.OrdinalIgnoreCase));
        var freeGb = drive is null ? 0 : drive.AvailableFreeSpace / 1073741824d;
        return new PerformanceSnapshot(DateTime.Now, cpu, totalRam - availableRam, totalRam, ramPercent,
            processCount, freeGb, Environment.TickCount64 / 1000);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private sealed class MemoryStatusNative
    {
        public uint Length = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MemoryStatusNative>();
        public uint MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx([System.Runtime.InteropServices.In, System.Runtime.InteropServices.Out] MemoryStatusNative buffer);

    public string SavePerformanceBaseline()
    {
        EnsureDirectories();
        var snapshot = CaptureSnapshot();
        File.WriteAllText(PerformanceBaselinePath, JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }));
        return $"ĐÃ LƯU MỐC HIỆU NĂNG\r\nThời điểm: {snapshot.CapturedAt:yyyy-MM-dd HH:mm:ss}\r\nCPU: {snapshot.CpuPercent:0}% • RAM: {snapshot.RamUsedGb:0.00}/{snapshot.RamTotalGb:0.00} GB ({snapshot.RamPercent}%)\r\nTiến trình: {snapshot.ProcessCount} • Ổ hệ thống còn trống: {snapshot.SystemDriveFreeGb:0.0} GB\r\n\r\nHãy lưu mốc này trước khi tối ưu, sau đó dùng chức năng so sánh trong điều kiện tải tương tự.";
    }

    public string ComparePerformanceToBaseline()
    {
        if (!File.Exists(PerformanceBaselinePath))
            return "Chưa có mốc hiệu năng. Hãy chọn 'Ghi nhận mốc hiệu năng trước tối ưu' trước.";
        var before = JsonSerializer.Deserialize<PerformanceSnapshot>(File.ReadAllText(PerformanceBaselinePath))
            ?? throw new InvalidDataException("Mốc hiệu năng không hợp lệ.");
        var after = CaptureSnapshot();
        var b = new StringBuilder("SO SÁNH HIỆU NĂNG TRƯỚC / SAU\r\n");
        b.AppendLine($"Trước: {before.CapturedAt:yyyy-MM-dd HH:mm:ss} • Sau: {after.CapturedAt:yyyy-MM-dd HH:mm:ss}");
        b.AppendLine($"CPU: {before.CpuPercent:0}% → {after.CpuPercent:0}% ({after.CpuPercent - before.CpuPercent:+0;-0;0} điểm %)");
        b.AppendLine($"RAM sử dụng: {before.RamUsedGb:0.00} GB ({before.RamPercent}%) → {after.RamUsedGb:0.00} GB ({after.RamPercent}%)");
        b.AppendLine($"Tiến trình: {before.ProcessCount} → {after.ProcessCount}");
        b.AppendLine($"Dung lượng trống ổ hệ thống: {before.SystemDriveFreeGb:0.0} → {after.SystemDriveFreeGb:0.0} GB");
        b.AppendLine("\r\nĐây là ảnh chụp tại hai thời điểm, không phải benchmark hiệu năng. Đóng/mở ứng dụng, cập nhật nền, nhiệt độ và tải game có thể làm sai lệch kết quả. Muốn kết luận cần đo lặp lại trong cùng điều kiện.");
        return b.ToString();
    }

    public string RestoreLatestRegistryBackup()
    {
        RequireAdministrator();
        EnsureDirectories();
        var backupFile = Directory.EnumerateFiles(RegistryBackupDirectory, "*.reg")
            .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        if (backupFile is null) return "Chưa có Registry backup do Windows Toolkit tạo để khôi phục.";

        var backupText = File.ReadAllText(backupFile);
        if (!backupText.StartsWith("Windows Registry Editor Version 5.00", StringComparison.Ordinal))
            throw new InvalidDataException("Registry backup không có header hợp lệ.");
        var sections = Regex.Matches(backupText, @"(?m)^\[([^\]]+)\]$")
            .Cast<Match>().Select(match => match.Groups[1].Value).ToArray();
        if (sections.Length == 0 || sections.Any(section =>
            !section.Equals(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Registry backup chứa khóa ngoài HKCU Run. Đã chặn nhập để tránh sửa Registry ngoài phạm vi.");
        
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo("reg.exe", $"import \"{backupFile}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        process.Start();
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        if (!process.WaitForExit(15000))
        {
            try { process.Kill(true); } catch { }
            throw new TimeoutException("reg.exe import bị treo. Không thể xác minh việc khôi phục.");
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException("Windows không nhập được Registry backup: " + output);
        return $"ĐÃ NHẬP REGISTRY BACKUP\r\nTệp: {backupFile}\r\nKết quả: {output}\r\nLưu ý: .reg nhập lại các giá trị đã sao lưu; không xóa những giá trị mới được tạo sau thời điểm backup.";
    }

}

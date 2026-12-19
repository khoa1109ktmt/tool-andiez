using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace WindowsToolkit;

/// <summary>
/// Read-only, evidence-based diagnostics used by the existing Toolkit pages.
/// No process, service, registry value, startup item, or DNS setting is changed here.
/// </summary>
public sealed class SystemDiagnosticsService
{
    private static readonly string DataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WindowsToolkit");

    [StructLayout(LayoutKind.Sequential)]
    private sealed class MemoryStatus
    {
        public uint Length = (uint)Marshal.SizeOf<MemoryStatus>();
        public uint MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MemoryStatus buffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct PerformanceInformation
    {
        public uint Size;
        public UIntPtr CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache;
        public UIntPtr KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
    }

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool GetPerformanceInfo(out PerformanceInformation info, uint size);

    private static double PagesToGb(UIntPtr pages, UIntPtr pageSize) =>
        pages.ToUInt64() * pageSize.ToUInt64() / 1073741824d;

    public string GetDeepMemoryReport()
    {
        var b = new StringBuilder("PHÂN TÍCH RAM CHUYÊN SÂU (CHỈ ĐỌC)\r\n");
        b.AppendLine($"Thời điểm: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        var status = new MemoryStatus();
        if (GlobalMemoryStatusEx(status))
        {
            var total = status.TotalPhys / 1073741824d;
            var available = status.AvailPhys / 1073741824d;
            b.AppendLine($"RAM vật lý: {total:0.00} GB");
            b.AppendLine($"Đang sử dụng: {total - available:0.00} GB ({status.MemoryLoad}%)");
            b.AppendLine($"Có thể sử dụng: {available:0.00} GB");
            b.AppendLine($"Commit limit: {status.TotalPageFile / 1073741824d:0.00} GB");
            b.AppendLine($"Commit còn trống: {status.AvailPageFile / 1073741824d:0.00} GB");
        }
        else b.AppendLine("GlobalMemoryStatusEx không đọc được trạng thái RAM.");

        if (GetPerformanceInfo(out var pi, (uint)Marshal.SizeOf<PerformanceInformation>()))
        {
            b.AppendLine($"Commit đang dùng: {PagesToGb(pi.CommitTotal, pi.PageSize):0.00} GB / {PagesToGb(pi.CommitLimit, pi.PageSize):0.00} GB");
            b.AppendLine($"System cache (ước lượng): {PagesToGb(pi.SystemCache, pi.PageSize):0.00} GB");
            b.AppendLine($"Kernel paged pool: {PagesToGb(pi.KernelPaged, pi.PageSize):0.000} GB");
            b.AppendLine($"Kernel non-paged pool: {PagesToGb(pi.KernelNonpaged, pi.PageSize):0.000} GB");
            b.AppendLine($"Processes: {pi.ProcessCount} • Threads: {pi.ThreadCount} • Handles: {pi.HandleCount}");
        }
        else b.AppendLine("GetPerformanceInfo không khả dụng; một số bộ đếm hệ thống bị bỏ qua.");

        b.AppendLine();
        b.AppendLine("TOP TIẾN TRÌNH THEO PRIVATE BYTES");
        b.AppendLine("Process | PID | Working Set MB | Private MB | Threads | Handles");
        foreach (var p in ReadProcessSnapshot().Take(25))
            b.AppendLine($"{p.Name} | {p.Id} | {p.WorkingSetMb:0.0} | {p.PrivateMb:0.0} | {p.Threads} | {p.Handles}");

        b.AppendLine();
        b.AppendLine("ĐÁNH GIÁ");
        if (GlobalMemoryStatusEx(new MemoryStatus { }))
        {
            var latest = new MemoryStatus();
            if (GlobalMemoryStatusEx(latest))
            {
                if (latest.MemoryLoad >= 90) b.AppendLine("Áp lực RAM cao (>=90%). Đóng ứng dụng không dùng hoặc kiểm tra tiến trình tăng bộ nhớ bất thường.");
                else if (latest.MemoryLoad >= 80) b.AppendLine("Áp lực RAM đáng chú ý (80–89%). Theo dõi tiến trình đứng đầu trước khi thay đổi hệ thống.");
                else b.AppendLine("Chưa thấy dấu hiệu áp lực RAM nghiêm trọng theo tỷ lệ bộ nhớ vật lý.");
            }
        }
        b.AppendLine("Standby/cache là bộ nhớ Windows có thể tái sử dụng; không tự động xóa Standby List hoặc ép trim Working Set.");
        b.AppendLine("Private Bytes tăng liên tục qua nhiều lần đo mới là dấu hiệu cần điều tra; một ảnh chụp đơn lẻ không đủ kết luận rò rỉ bộ nhớ.");
        b.AppendLine("Pagefile nên để Windows quản lý (System managed) trừ khi có bằng chứng cụ thể về cấu hình bất thường.");
        return b.ToString();
    }

    private sealed record ProcessSnapshot(string Name, int Id, double WorkingSetMb, double PrivateMb, int Threads, int Handles, TimeSpan CpuTime);

    private static List<ProcessSnapshot> ReadProcessSnapshot()
    {
        var rows = new List<ProcessSnapshot>();
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                rows.Add(new ProcessSnapshot(process.ProcessName, process.Id,
                    process.WorkingSet64 / 1048576d, process.PrivateMemorySize64 / 1048576d,
                    process.Threads.Count, process.HandleCount, process.TotalProcessorTime));
            }
            catch { /* Process may exit or deny access during sampling. */ }
            finally { process.Dispose(); }
        }
        return rows.OrderByDescending(x => x.PrivateMb).ToList();
    }

    public async Task<string> GetDeepCpuReportAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        progress?.Report("15|Đang lấy mẫu tiến trình CPU lần 1...");
        var first = ReadProcessSnapshot().ToDictionary(x => x.Id);
        await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        progress?.Report("55|Đang lấy mẫu CPU lần 2 và tính mức sử dụng...");
        var second = ReadProcessSnapshot();
        var rows = new List<(ProcessSnapshot Process, double Cpu)>();
        foreach (var current in second)
        {
            if (!first.TryGetValue(current.Id, out var previous)) continue;
            var delta = (current.CpuTime - previous.CpuTime).TotalMilliseconds;
            if (delta < 0) continue;
            var cpu = delta / (1000d * Math.Max(1, Environment.ProcessorCount)) * 100d;
            rows.Add((current, Math.Clamp(cpu, 0, 100)));
        }

        var b = new StringBuilder("PHÂN TÍCH CPU / TIẾN TRÌNH (MẪU 1 GIÂY)\r\n");
        b.AppendLine($"CPU logic: {Environment.ProcessorCount} • {Environment.ProcessorCount} logical processors");
        b.AppendLine($"CPU hiện tại (PerformanceCounter-independent sample): {rows.Sum(x => x.Cpu):0.0}% tổng công suất máy");
        b.AppendLine("Process | PID | CPU % | RAM MB | Private MB | Threads | Handles");
        foreach (var row in rows.OrderByDescending(x => x.Cpu).Take(30))
            b.AppendLine($"{row.Process.Name} | {row.Process.Id} | {row.Cpu:0.0}% | {row.Process.WorkingSetMb:0.0} | {row.Process.PrivateMb:0.0} | {row.Process.Threads} | {row.Process.Handles}");

        b.AppendLine();
        b.AppendLine("CẤU HÌNH PHẦN CỨNG / NGUỒN");
        b.AppendLine($"CPU: {Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "Không xác định"}");
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed FROM Win32_Processor");
            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                    b.AppendLine($"{item["Name"]} • Cores: {item["NumberOfCores"]} • Logical: {item["NumberOfLogicalProcessors"]} • Max MHz: {item["MaxClockSpeed"]}");
            }
        }
        catch (Exception ex) { b.AppendLine("WMI CPU details unavailable: " + ex.Message); }

        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT ElementName, Name, SettingID FROM Win32_PowerPlan WHERE IsActive=True");
            foreach (ManagementObject item in searcher.Get())
            {
                using (item) b.AppendLine("Active power plan: " + item["ElementName"]);
            }
        }
        catch { b.AppendLine("Power plan name is not available through this Windows provider."); }

        b.AppendLine();
        b.AppendLine("Không ép High Performance, tắt Core Parking hoặc Processor Boost trên mọi máy. Cần đối chiếu nhiệt độ, giới hạn công suất và tải thực tế trước khi thay đổi.");
        progress?.Report("100|Đã hoàn tất phân tích CPU.");
        return b.ToString();
    }

    private static string ClassifyService(string name, string display, string path)
    {
        var value = (name + " " + display + " " + path).ToLowerInvariant();
        if (value.Contains("defender") || value.Contains("security") || value.Contains("firewall") || value.Contains("antivirus") || value.Contains("cryptographic")) return "BẢO MẬT - GIỮ";
        if (value.Contains("dhcp") || value.Contains("dns") || value.Contains("network") || value.Contains("tcp") || value.Contains("wlan") || value.Contains("rpc") || value.Contains("nsi")) return "MẠNG / HỆ THỐNG - GIỮ";
        if (value.Contains("windows update") || value.Contains("wuauserv") || value.Contains("bits") || value.Contains("servicing")) return "WINDOWS UPDATE - GIỮ";
        if (value.Contains("print") || value.Contains("spool")) return "IN ẤN - THEO NHU CẦU";
        if (value.Contains("bluetooth") || value.Contains("bth")) return "BLUETOOTH - THEO THIẾT BỊ";
        if (value.Contains("xbox") || value.Contains("gaming")) return "XBOX / GAME - THEO NHU CẦU";
        if (value.Contains("remote") || value.Contains("rdp") || value.Contains("terminal")) return "TRUY CẬP TỪ XA - THEO NHU CẦU";
        if (path.Contains("Windows", StringComparison.OrdinalIgnoreCase) || path.Contains("system32", StringComparison.OrdinalIgnoreCase)) return "WINDOWS / OEM - CẦN ĐỐI CHIẾU";
        return "BÊN THỨ BA / OEM - CẦN ĐỐI CHIẾU";
    }

    private static string ExtractServiceName(string? objectPath)
    {
        if (string.IsNullOrWhiteSpace(objectPath)) return "";
        var match = Regex.Match(objectPath, @"Name=""([^""]+)""", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : "";
    }

    public string GetFullServiceInventory(IProgress<string>? progress = null)
    {
        var b = new StringBuilder("KIỂM KÊ TOÀN BỘ WINDOWS SERVICES (CHỈ ĐỌC)\r\n");
        b.AppendLine("Không có dịch vụ nào bị thay đổi trong quá trình quét.");
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name, DisplayName, Description, State, StartMode, StartName, PathName, ProcessId FROM Win32_Service");
            using var results = searcher.Get();
            var services = results.Cast<ManagementObject>().ToList();
            var relationships = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var dependencySearcher = new ManagementObjectSearcher("SELECT Antecedent, Dependent FROM Win32_DependentService");
                foreach (ManagementObject relation in dependencySearcher.Get())
                {
                    using (relation)
                    {
                        var antecedent = ExtractServiceName(Convert.ToString(relation["Antecedent"]));
                        var dependent = ExtractServiceName(Convert.ToString(relation["Dependent"]));
                        if (!string.IsNullOrWhiteSpace(antecedent) && !string.IsNullOrWhiteSpace(dependent))
                        {
                            if (!relationships.TryGetValue(dependent, out var requires)) relationships[dependent] = requires = new List<string>();
                            requires.Add(antecedent);
                            if (!relationships.TryGetValue(antecedent, out var dependents)) relationships[antecedent] = dependents = new List<string>();
                            dependents.Add("used by " + dependent);
                        }
                    }
                }
            }
            catch { /* Relationship provider may be unavailable on some Windows editions. */ }
            var index = 0;
            foreach (var service in services.OrderBy(x => Convert.ToString(x["DisplayName"])))
            {
                using (service)
                {
                    var name = Convert.ToString(service["Name"]) ?? "";
                    var display = Convert.ToString(service["DisplayName"]) ?? name;
                    var description = Convert.ToString(service["Description"]) ?? "";
                    var state = Convert.ToString(service["State"]) ?? "Unknown";
                    var start = Convert.ToString(service["StartMode"]) ?? "Unknown";
                    var path = Convert.ToString(service["PathName"]) ?? "";
                    var pid = Convert.ToUInt32(service["ProcessId"] ?? 0);
                    var group = ClassifyService(name, display, path);
                    var advice = group.EndsWith("GIỮ", StringComparison.OrdinalIgnoreCase) ? "Không khuyến nghị tắt" :
                        group.Contains("THEO NHU CẦU") ? "Chỉ cân nhắc nếu không dùng tính năng liên quan" :
                        "Kiểm tra nhà sản xuất, phụ thuộc và cách dùng trước khi thay đổi";
                    b.AppendLine($"[{group}] {display} ({name})");
                    b.AppendLine($"  State: {state} • Startup: {start} • PID: {pid} • RunAs: {service["StartName"]}");
                    if (!string.IsNullOrWhiteSpace(description)) b.AppendLine("  Mô tả: " + description);
                    if (!string.IsNullOrWhiteSpace(path)) b.AppendLine("  Image: " + path);
                    if (pid > 0)
                    {
                        try
                        {
                            using var owner = Process.GetProcessById((int)pid);
                            b.AppendLine($"  Process: {owner.ProcessName} • Working Set: {owner.WorkingSet64 / 1048576d:0.0} MB • Private: {owner.PrivateMemorySize64 / 1048576d:0.0} MB");
                        }
                        catch { b.AppendLine("  Process: PID không còn tồn tại hoặc không đủ quyền đọc."); }
                    }
                    if (relationships.TryGetValue(name, out var linked))
                        b.AppendLine("  Dependencies / dependents: " + string.Join(", ", linked.Distinct(StringComparer.OrdinalIgnoreCase)));
                    b.AppendLine("  Khuyến nghị: " + advice);
                }
                index++;
                if (index % 20 == 0) progress?.Report($"{Math.Min(95, index * 100 / Math.Max(1, services.Count))}|Đang phân tích dịch vụ ({index}/{services.Count})...");
            }
            b.AppendLine();
            b.AppendLine($"Tổng số dịch vụ đọc được: {services.Count}");
        }
        catch (Exception ex)
        {
            b.AppendLine("Không thể truy vấn đầy đủ Win32_Service: " + ex.Message);
            b.AppendLine("Hãy chạy ứng dụng bằng quyền phù hợp và thử lại. Không có thay đổi nào được thực hiện.");
        }
        b.AppendLine("Lưu ý: Dependencies/Dependents cần được đối chiếu riêng trước khi tắt; PID có thể bằng 0 với dịch vụ đang dừng.");
        progress?.Report("100|Đã hoàn tất kiểm kê Windows Services.");
        return b.ToString();
    }

    private static readonly string[] RunKeyPaths =
    [
        @"Software\Microsoft\Windows\CurrentVersion\Run",
        @"Software\Microsoft\Windows\CurrentVersion\RunOnce",
        @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run",
        @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce"
    ];

    public string GetStartupAndRegistryAudit(IProgress<string>? progress = null)
    {
        var b = new StringBuilder("KIỂM TRA STARTUP / REGISTRY (CHỈ ĐỌC)\r\n");
        var count = 0;
        foreach (var hive in new[] { (RegistryHive.CurrentUser, "HKCU"), (RegistryHive.LocalMachine, "HKLM") })
        {
            foreach (var path in RunKeyPaths)
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive.Item1, RegistryView.Registry64);
                    using var key = baseKey.OpenSubKey(path);
                    if (key is null) continue;
                    foreach (var name in key.GetValueNames())
                    {
                        var value = Convert.ToString(key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)) ?? "";
                        b.AppendLine($"{hive.Item2}\\{path} :: {name} = {value}");
                        count++;
                    }
                }
                catch (Exception ex) { b.AppendLine($"Không đọc được {hive.Item2}\\{path}: {ex.Message}"); }
            }
        }

        b.AppendLine();
        b.AppendLine("STARTUP FOLDERS");
        foreach (var folder in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Startup),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup)
        }.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                foreach (var file in Directory.EnumerateFileSystemEntries(folder))
                {
                    b.AppendLine(file);
                    count++;
                }
            }
            catch (Exception ex) { b.AppendLine($"{folder}: {ex.Message}"); }
        }

        b.AppendLine();
        b.AppendLine("WMI STARTUP COMMANDS");
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name, Command, Location, User FROM Win32_StartupCommand");
            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                    b.AppendLine($"{item["Name"]} | {item["Location"]} | {item["User"]} | {item["Command"]}");
            }
        }
        catch (Exception ex) { b.AppendLine("Không truy vấn được Win32_StartupCommand: " + ex.Message); }

        b.AppendLine();
        b.AppendLine("SCHEDULED TASKS (tối đa 80 dòng đầu; chỉ đọc)");
        try
        {
            using var taskProcess = new Process
            {
                StartInfo = new ProcessStartInfo("schtasks.exe", "/Query /FO LIST /V")
                {
                    UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };
            taskProcess.Start();
            var taskOutput = taskProcess.StandardOutput.ReadToEnd();
            var taskError = taskProcess.StandardError.ReadToEnd();
            if (!taskProcess.WaitForExit(20000)) { taskProcess.Kill(true); b.AppendLine("Scheduled Task query timed out."); }
            else
            {
                foreach (var line in taskOutput.Split(new[] { "\\r\\n", "\\n" }, StringSplitOptions.RemoveEmptyEntries).Take(80))
                    b.AppendLine(line);
                if (!string.IsNullOrWhiteSpace(taskError)) b.AppendLine(taskError);
                b.AppendLine("(Danh sách được giới hạn để tránh báo cáo quá dài.)");
            }
        }
        catch (Exception ex) { b.AppendLine("Không đọc được Scheduled Tasks: " + ex.Message); }

        b.AppendLine();
        b.AppendLine($"Mục khởi động Registry / folder đọc được: {count}");
        b.AppendLine("Không tự xóa khóa Registry chỉ vì đường dẫn ứng dụng không còn tồn tại. Cần xác minh nhà phát hành, chữ ký, file đích và phụ thuộc trước khi kết luận mục mồ côi.");
        b.AppendLine("Không xóa khóa Services, chính sách bảo mật, Defender, Firewall, Windows Update hoặc khóa dùng chung.");
        progress?.Report("100|Đã hoàn tất kiểm tra Startup và Registry.");
        return b.ToString();
    }

    public async Task<string> DiagnoseNetworkAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        var b = new StringBuilder($"CHẨN ĐOÁN MẠNG THEO TỪNG BƯỚC • {DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\n");
        progress?.Report("10|[1/6] Đang kiểm tra card mạng và trạng thái kết nối...");
        var active = NetworkInterface.GetAllNetworkInterfaces()
            .Where(x => x.OperationalStatus == OperationalStatus.Up && x.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .ToList();
        foreach (var adapter in active)
        {
            b.AppendLine($"Adapter: {adapter.Name} • {adapter.Description} • {adapter.NetworkInterfaceType}");
            var props = adapter.GetIPProperties();
            b.AppendLine("  IPv4: " + string.Join(", ", props.UnicastAddresses.Where(x => x.Address.AddressFamily == AddressFamily.InterNetwork).Select(x => x.Address)));
            b.AppendLine("  Gateway: " + string.Join(", ", props.GatewayAddresses.Select(x => x.Address).Where(x => !x.Equals(IPAddress.Any))));
            b.AppendLine("  DNS: " + string.Join(", ", props.DnsAddresses));
        }
        if (active.Count == 0) b.AppendLine("FAIL: Không tìm thấy card mạng đang kết nối.");

        progress?.Report("25|[2/6] Đang kiểm tra Default Gateway...");
        var gateways = active.SelectMany(x => x.GetIPProperties().GatewayAddresses).Select(x => x.Address)
            .Where(x => !x.Equals(IPAddress.Any) && !x.Equals(IPAddress.IPv6Any)).Distinct().ToList();
        foreach (var gateway in gateways)
        {
            try
            {
                using var ping = new Ping();
                var result = await ping.SendPingAsync(gateway, 2500);
                b.AppendLine($"Gateway {gateway}: {result.Status}" + (result.Status == IPStatus.Success ? $" • {result.RoundtripTime} ms" : ""));
            }
            catch (Exception ex) { b.AppendLine($"Gateway {gateway}: {ex.Message}"); }
        }
        if (gateways.Count == 0) b.AppendLine("WARN: Không thấy default gateway trong cấu hình adapter.");

        progress?.Report("40|[3/6] Đang kiểm tra phân giải DNS...");
        var dnsOk = false;
        try
        {
            var addresses = await Dns.GetHostAddressesAsync("steamcommunity.com", cancellationToken);
            dnsOk = addresses.Length > 0;
            b.AppendLine("DNS steamcommunity.com: PASS • " + string.Join(", ", addresses.Select(x => x.ToString())));
        }
        catch (Exception ex) { b.AppendLine("DNS steamcommunity.com: FAIL • " + ex.Message); }

        progress?.Report("60|[4/6] Đang kiểm tra kết nối Internet HTTPS...");
        var httpsOk = await TestTcpAsync("www.microsoft.com", 443, cancellationToken);
        b.AppendLine("TCP www.microsoft.com:443: " + (httpsOk ? "PASS" : "FAIL"));

        progress?.Report("78|[5/6] Đang kiểm tra Steam...");
        var steamOk = await TestTcpAsync("steamcommunity.com", 443, cancellationToken);
        b.AppendLine("TCP steamcommunity.com:443: " + (steamOk ? "PASS" : "FAIL"));

        progress?.Report("92|[6/6] Đang tổng hợp kết quả...");
        b.AppendLine();
        if (!dnsOk)
            b.AppendLine("Kết luận: DNS phân giải tên miền Steam thất bại. Kiểm tra DNS adapter/router trước; nếu cần có thể thử Cloudflare (1.1.1.1 / 1.0.0.1) hoặc Google (8.8.8.8 / 8.8.4.4), sau khi sao lưu cấu hình hiện tại.");
        else if (!httpsOk)
            b.AppendLine("Kết luận: DNS hoạt động nhưng HTTPS Internet không kết nối được. Nghi ngờ gateway, ISP, firewall hoặc tuyến mạng; đổi DNS chưa chắc giải quyết.");
        else if (!steamOk)
            b.AppendLine("Kết luận: Internet HTTPS hoạt động nhưng Steam endpoint không truy cập được. Kiểm tra firewall, proxy, ISP hoặc trạng thái dịch vụ Steam.");
        else
            b.AppendLine("Kết luận: DNS, Internet HTTPS và Steam endpoint đều phản hồi tại thời điểm kiểm tra.");
        b.AppendLine("Không thay đổi DNS, reset Winsock/TCP-IP hoặc DHCP trong quá trình chẩn đoán.");
        progress?.Report("100|Đã hoàn tất chẩn đoán mạng và kiểm tra lại kết nối.");
        return b.ToString();
    }


    public string GetDeepCacheInventory(IProgress<string>? progress = null)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var candidates = new (string Label, string Path, string Safety)[]
        {
            ("Windows TEMP", Path.Combine(windows, "Temp"), "Temporary files; skip files in use"),
            ("User TEMP", Path.GetTempPath(), "Temporary files; skip files in use"),
            ("DirectX shader cache", Path.Combine(local, "D3DSCache"), "Regenerable shader cache"),
            ("NVIDIA DX cache", Path.Combine(local, "NVIDIA", "DXCache"), "Regenerable GPU cache"),
            ("NVIDIA GL cache", Path.Combine(local, "NVIDIA", "GLCache"), "Regenerable GPU cache"),
            ("NVIDIA NV cache", Path.Combine(local, "NVIDIA Corporation", "NV_Cache"), "Regenerable GPU cache"),
            ("Discord cache", Path.Combine(roaming, "discord", "Cache"), "Cache only; preserve Local Storage and user data"),
            ("Discord code cache", Path.Combine(roaming, "discord", "Code Cache"), "Regenerable code cache"),
            ("Discord GPU cache", Path.Combine(roaming, "discord", "GPUCache"), "Regenerable GPU cache"),
            ("Chrome cache", Path.Combine(local, "Google", "Chrome", "User Data", "Default", "Cache", "Cache_Data"), "Cache only; do not touch Cookies/Login Data"),
            ("Edge cache", Path.Combine(local, "Microsoft", "Edge", "User Data", "Default", "Cache", "Cache_Data"), "Cache only; do not touch Cookies/Login Data"),
            ("Delivery Optimization", Path.Combine(common, "Microsoft", "Windows", "DeliveryOptimization", "Cache"), "Windows-managed; inspect only, use Windows Storage settings to clean")
        };

        var b = new StringBuilder("DEEP CACHE ANALYZER • CHỈ QUÉT, KHÔNG XÓA\r\n");
        long total = 0;
        var found = 0;
        for (var i = 0; i < candidates.Length; i++)
        {
            var item = candidates[i];
            if (!Directory.Exists(item.Path))
            {
                b.AppendLine($"[Không có] {item.Label}: {item.Path}");
                continue;
            }
            long bytes = 0;
            var files = 0;
            var skipped = 0;
            try
            {
                var pending = new Stack<string>();
                pending.Push(item.Path);
                while (pending.Count > 0)
                {
                    var dir = pending.Pop();
                    try
                    {
                        foreach (var file in Directory.EnumerateFiles(dir))
                        {
                            try { bytes += new FileInfo(file).Length; files++; }
                            catch { skipped++; }
                        }
                        foreach (var child in Directory.EnumerateDirectories(dir))
                        {
                            try
                            {
                                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0) pending.Push(child);
                            }
                            catch { skipped++; }
                        }
                    }
                    catch { skipped++; }
                }
            }
            catch { skipped++; }
            total += bytes;
            found++;
            b.AppendLine($"[{item.Safety}] {item.Label}: {bytes / 1048576d:0.0} MB • {files:N0} files • skipped {skipped}");
            b.AppendLine("  " + item.Path);
            progress?.Report($"{(i + 1) * 100 / candidates.Length}|Đang phân tích cache ({i + 1}/{candidates.Length})...");
        }

        b.AppendLine();
        b.AppendLine($"Thư mục tồn tại: {found}/{candidates.Length} • Tổng dung lượng ước tính: {total / 1048576d:0.0} MB");
        b.AppendLine("Không quét/xóa Documents, Downloads, Saved Games, profile trình duyệt, cookie, mật khẩu, token đăng nhập, dữ liệu ứng dụng hoặc thư mục cài đặt.");
        b.AppendLine("Delivery Optimization được đánh dấu chỉ kiểm tra; dùng Storage Sense/Windows Settings để dọn theo cơ chế Windows.");
        progress?.Report("100|Đã hoàn tất Deep Cache Analyzer.");
        return b.ToString();
    }

    public async Task<string> ConfigureCloudflareDnsAsync(CancellationToken cancellationToken = default)
    {
        if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("Hãy chạy Windows Toolkit bằng quyền Quản trị viên để thay đổi DNS.");
        Directory.CreateDirectory(DataDirectory);
        var backupPath = Path.Combine(DataDirectory, $"DNS_Cloudflare_Backup_{DateTime.Now:yyyyMMdd_HHmmss}.json");
        var escaped = backupPath.Replace("'", "''");
        var script = $@"
$ErrorActionPreference = 'Stop'
$backupPath = '{escaped}'
$adapters = @(Get-NetAdapter -Physical | Where-Object {{ $_.Status -eq 'Up' }})
if ($adapters.Count -eq 0) {{ throw 'Không tìm thấy card mạng vật lý đang kết nối.' }}
$backup = @()
foreach ($adapter in $adapters) {{
  $v4 = Get-DnsClientServerAddress -InterfaceIndex $adapter.ifIndex -AddressFamily IPv4 -ErrorAction Stop
  $v6 = Get-DnsClientServerAddress -InterfaceIndex $adapter.ifIndex -AddressFamily IPv6 -ErrorAction SilentlyContinue
  $backup += [pscustomobject]@{{ InterfaceIndex=$adapter.ifIndex; Name=$adapter.Name; IPv4=@($v4.ServerAddresses); IPv6=@($v6.ServerAddresses) }}
}}
$backup | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $backupPath -Encoding UTF8
try {{
  foreach ($adapter in $adapters) {{
    Set-DnsClientServerAddress -InterfaceIndex $adapter.ifIndex -AddressFamily IPv4 -ServerAddresses @('1.1.1.1','1.0.0.1') -ErrorAction Stop
    $binding = Get-NetAdapterBinding -Name $adapter.Name -ComponentID ms_tcpip6 -ErrorAction SilentlyContinue
    if ($binding -and $binding.Enabled) {{
      Set-DnsClientServerAddress -InterfaceIndex $adapter.ifIndex -AddressFamily IPv6 -ServerAddresses @('2606:4700:4700::1111','2606:4700:4700::1001') -ErrorAction Stop
    }}
    Write-Output ('Configured Cloudflare DNS: ' + $adapter.Name)
  }}
  Clear-DnsClientCache
}} catch {{
  foreach ($old in $backup) {{
    try {{
      if (@($old.IPv4).Count -gt 0) {{ Set-DnsClientServerAddress -InterfaceIndex $old.InterfaceIndex -AddressFamily IPv4 -ServerAddresses @($old.IPv4) -ErrorAction Stop }}
      else {{ Set-DnsClientServerAddress -InterfaceIndex $old.InterfaceIndex -AddressFamily IPv4 -ResetServerAddresses -ErrorAction Stop }}
      if (@($old.IPv6).Count -gt 0) {{ Set-DnsClientServerAddress -InterfaceIndex $old.InterfaceIndex -AddressFamily IPv6 -ServerAddresses @($old.IPv6) -ErrorAction SilentlyContinue }}
      else {{ Set-DnsClientServerAddress -InterfaceIndex $old.InterfaceIndex -AddressFamily IPv6 -ResetServerAddresses -ErrorAction SilentlyContinue }}
    }} catch {{ }}
  }}
  throw
}}
";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                CreateNoWindow = true, ArgumentList = { "-NoProfile", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded }
            }
        };
        process.Start();
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch { }
            throw new TimeoutException("Cấu hình Cloudflare DNS quá thời gian chờ. Hãy kiểm tra lại DNS adapter.");
        }
        var output = await outputTask;
        var error = await errorTask;
        if (process.ExitCode != 0)
            throw new InvalidOperationException("Không thể cấu hình Cloudflare DNS. Windows đã thử khôi phục cấu hình cũ.\r\n" + error + output);
        return "CLOUDFLARE DNS ĐÃ ĐƯỢC CẤU HÌNH\r\nIPv4: 1.1.1.1 / 1.0.0.1\r\nIPv6: 2606:4700:4700::1111 / 2606:4700:4700::1001 (nếu IPv6 bật)\r\nĐã lưu DNS trước đó tại: " + backupPath + "\r\n" + output;
    }

    private static async Task<bool> TestTcpAsync(string host, int port, CancellationToken token)
    {
        try
        {
            using var client = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            await client.ConnectAsync(host, port, timeout.Token);
            return client.Connected;
        }
        catch { return false; }
    }
}

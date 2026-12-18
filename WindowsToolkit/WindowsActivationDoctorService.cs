using System;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace WindowsToolkit;

public sealed class WindowsActivationDoctorService
{
    private const string WindowsApplicationId = "55c92734-d682-4d71-983e-d6ec3f16059f";
    private static readonly string ReportDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "Windows Toolkit", "Activation Reports");

    public sealed record DiagnosisResult(
        string ProductName,
        string Edition,
        string Version,
        string LicenseStatus,
        string Channel,
        string LastFive,
        string ErrorCode,
        bool IsAdmin,
        bool SppsvcRunning,
        bool InternetDnsAvailable,
        bool OemKeyAvailable,
        string Summary,
        string Findings,
        string ReportPath);

    public sealed record RepairResult(
        bool Success,
        string Summary,
        string Details,
        string FinalStatus,
        string ReportPath);

    public DiagnosisResult Diagnose(IProgress<string>? progress = null)
    {
        progress?.Report("8|Đang nhận diện phiên bản và Edition Windows...");
        var productName = "Windows";
        var edition = "Unknown";
        var version = "Unknown";
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            productName = key?.GetValue("ProductName")?.ToString() ?? productName;
            edition = key?.GetValue("EditionID")?.ToString() ?? edition;
            version = key?.GetValue("DisplayVersion")?.ToString()
                ?? key?.GetValue("ReleaseId")?.ToString() ?? version;
        }
        catch { }

        progress?.Report("22|Đang đọc trạng thái cấp phép Windows...");
        var status = "Unknown";
        var channel = "Unknown";
        var lastFive = "";
        try
        {
            using var searcher = new ManagementObjectSearcher(
                $"SELECT Description, LicenseStatus, PartialProductKey FROM SoftwareLicensingProduct WHERE ApplicationId='{WindowsApplicationId}' AND PartialProductKey IS NOT NULL");
            foreach (ManagementObject item in searcher.Get())
            {
                var candidate = Convert.ToInt32(item["LicenseStatus"] ?? 0);
                var partial = item["PartialProductKey"]?.ToString() ?? "";
                if (partial.Length != 5) continue;
                if (status == "Licensed" && candidate != 1) continue;
                status = StatusText(candidate);
                channel = DetectChannel(item["Description"]?.ToString() ?? "");
                lastFive = partial;
                if (candidate == 1) break;
            }
        }
        catch (Exception ex)
        {
            status = "Không đọc được WMI";
        }

        progress?.Report("42|Đang kiểm tra dịch vụ bảo vệ bản quyền...");
        var sppsvc = RunCommand(Path.Combine(Environment.SystemDirectory, "sc.exe"), "query", "sppsvc");
        var sppsvcRunning = sppsvc.Output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);

        progress?.Report("58|Đang kiểm tra kết nối Internet và DNS...");
        var dnsAvailable = false;
        string dnsDetail;
        try
        {
            var addresses = Dns.GetHostAddresses("www.microsoft.com");
            dnsAvailable = addresses.Length > 0;
            dnsDetail = dnsAvailable ? "DNS phân giải www.microsoft.com thành công." : "DNS không trả về địa chỉ IP.";
        }
        catch (Exception ex)
        {
            dnsDetail = "Không phân giải được DNS www.microsoft.com: " + ex.Message;
        }

        progress?.Report("72|Đang kiểm tra OEM Key và dữ liệu chẩn đoán...");
        var oemAvailable = false;
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT OA3xOriginalProductKey FROM SoftwareLicensingService");
            foreach (ManagementObject item in searcher.Get())
            {
                var key = item["OA3xOriginalProductKey"]?.ToString() ?? "";
                oemAvailable = Regex.IsMatch(key, @"^[A-Z0-9]{5}(-[A-Z0-9]{5}){4}$", RegexOptions.IgnoreCase);
                break;
            }
        }
        catch { }

        var dlv = RunSlmgr("/dlv");
        var events = RunCommand(Path.Combine(Environment.SystemDirectory, "wevtutil.exe"),
            "qe", "Application", "/q:*[System[Provider[@Name='Microsoft-Windows-Security-SPP']]]", "/c:8", "/rd:true", "/f:text");
        var eventText = events.Output.Length > 7000 ? events.Output[..7000] : events.Output;
        var errorCode = ExtractErrorCode(dlv.Output + Environment.NewLine + eventText);
        var knownError = ExplainError(errorCode, edition, channel);
        var findings = new StringBuilder();
        findings.AppendLine("WINDOWS ACTIVATION DIAGNOSTIC");
        findings.AppendLine("Product: " + productName);
        findings.AppendLine("Edition: " + edition);
        findings.AppendLine("Display version: " + version);
        findings.AppendLine("License status: " + status);
        findings.AppendLine("License channel: " + channel);
        findings.AppendLine("Installed key suffix: " + (lastFive.Length == 5 ? "*****-" + lastFive : "Not detected"));
        findings.AppendLine("OEM key in BIOS/UEFI: " + (oemAvailable ? "Available (not displayed)" : "Not detected"));
        findings.AppendLine("Software Protection service (sppsvc): " + (sppsvcRunning ? "Running" : "Not running / cannot confirm"));
        findings.AppendLine("General Internet DNS: " + dnsDetail);
        findings.AppendLine("Administrator: " + (IsAdministrator() ? "Yes" : "No"));
        findings.AppendLine("Activation error code: " + (string.IsNullOrWhiteSpace(errorCode) ? "Not found in recent diagnostic output" : errorCode));
        findings.AppendLine("Interpretation: " + knownError);
        findings.AppendLine();
        findings.AppendLine("SLMGR /DLV (sensitive full product keys are not collected):");
        findings.AppendLine(Sanitize(dlv.Output));
        findings.AppendLine();
        findings.AppendLine("Recent Software Protection events:");
        findings.AppendLine(Sanitize(eventText));
        findings.AppendLine();
        findings.AppendLine("Note: DNS success only confirms general Microsoft-domain name resolution; it does not guarantee that the activation endpoint or a company KMS server is reachable.");

        var summary = status == "Licensed"
            ? "Windows đã báo Licensed. Không cần chạy sửa chữa kích hoạt."
            : !sppsvcRunning
                ? "Phát hiện dịch vụ Software Protection không chạy hoặc không xác minh được."
                : !dnsAvailable
                    ? "Có dấu hiệu lỗi DNS hoặc kết nối Internet."
                    : !string.IsNullOrWhiteSpace(errorCode)
                        ? "Đã phát hiện mã lỗi kích hoạt " + errorCode + "."
                        : "Đã hoàn tất kiểm tra. Cần xem chi tiết để xác định nguyên nhân.";

        progress?.Report("92|Đang lưu báo cáo chẩn đoán...");
        var path = SaveReport("DIAGNOSIS", findings.ToString());
        progress?.Report("100|Đã hoàn tất chẩn đoán Windows Activation.");
        return new DiagnosisResult(productName, edition, version, status, channel, lastFive,
            errorCode, IsAdministrator(), sppsvcRunning, dnsAvailable, oemAvailable,
            summary, findings.ToString(), path);
    }

    public RepairResult Repair(IProgress<string>? progress = null)
    {
        if (!IsAdministrator())
            return new RepairResult(false,
                "Cần chạy Windows Toolkit bằng quyền Administrator.",
                "Không có thay đổi nào được thực hiện.", "Chưa xác minh", "");

        var details = new StringBuilder();
        try
        {
            progress?.Report("10|Đang kiểm tra dịch vụ Software Protection...");
            var service = RunCommand(Path.Combine(Environment.SystemDirectory, "sc.exe"), "query", "sppsvc");
            if (!service.Output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase))
            {
                var start = RunCommand(Path.Combine(Environment.SystemDirectory, "sc.exe"), "start", "sppsvc");
                details.AppendLine("Start Software Protection service: " + start.Output);
            }
            else details.AppendLine("Software Protection service: already running.");

            progress?.Report("28|Đang đồng bộ thời gian hệ thống...");
            var time = RunCommand(Path.Combine(Environment.SystemDirectory, "w32tm.exe"), "/resync");
            details.AppendLine("Windows Time resync: " + time.Output);

            progress?.Report("48|Đang khôi phục các license file gốc của Windows...");
            var rilc = RunSlmgr("/rilc");
            details.AppendLine("slmgr /rilc: " + rilc.Output);

            progress?.Report("76|Đang yêu cầu Windows xác thực lại bản quyền...");
            var activation = RunSlmgr("/ato");
            details.AppendLine("slmgr /ato: " + activation.Output);

            progress?.Report("90|Đang xác minh trạng thái bản quyền sau sửa chữa...");
            System.Threading.Thread.Sleep(1800);
            var final = ReadWindowsStatus();
            var success = final.Status == "Licensed";
            var summary = success
                ? "Sửa chữa hoàn tất. Windows đã xác nhận trạng thái Licensed."
                : "Đã chạy các bước sửa chữa an toàn nhưng Windows vẫn chưa xác nhận Licensed. Cần xử lý theo mã lỗi hoặc loại giấy phép.";
            details.AppendLine("Final status: " + final.Status);
            details.AppendLine("Final channel: " + final.Channel);
            details.AppendLine("Final key suffix: " + (final.LastFive.Length == 5 ? "*****-" + final.LastFive : "Not detected"));
            var report = SaveReport(success ? "REPAIR SUCCESS" : "REPAIR NEEDS FOLLOW-UP", details.ToString());
            progress?.Report("100|" + (success ? "Đã sửa và xác minh kích hoạt thành công." : "Đã hoàn tất sửa chữa; Windows vẫn chưa Licensed."));
            return new RepairResult(success, summary, details.ToString(), final.Status, report);
        }
        catch (Exception ex)
        {
            details.AppendLine("Repair exception: " + ex);
            var report = SaveReport("REPAIR ERROR", details.ToString());
            return new RepairResult(false, "Quá trình sửa chữa gặp lỗi: " + ex.Message,
                details.ToString(), "Không xác minh được", report);
        }
    }

    private static (string Status, string Channel, string LastFive) ReadWindowsStatus()
    {
        using var searcher = new ManagementObjectSearcher(
            $"SELECT Description, LicenseStatus, PartialProductKey FROM SoftwareLicensingProduct WHERE ApplicationId='{WindowsApplicationId}' AND PartialProductKey IS NOT NULL");
        foreach (ManagementObject item in searcher.Get())
        {
            var partial = item["PartialProductKey"]?.ToString() ?? "";
            if (partial.Length != 5) continue;
            var status = Convert.ToInt32(item["LicenseStatus"] ?? 0);
            if (status == 1)
                return (StatusText(status), DetectChannel(item["Description"]?.ToString() ?? ""), partial);
        }
        return ("Not Licensed", "Unknown", "");
    }

    private static string ExplainError(string code, string edition, string channel)
    {
        // Curated from Microsoft Support / Microsoft Learn activation troubleshooting.
        // This is a known-code catalogue, not a claim to enumerate every Windows error.
        return code.ToUpperInvariant() switch
        {
            "0XC004F050" or "0XC004F034" or "0X80070490" =>
                "Product Key không hợp lệ, không được chấp nhận hoặc không khớp phiên bản/Edition. Đối chiếu Windows đang cài với giấy phép trước khi thử lại.",
            "0XC004F210" or "0XC004E016" or "0XC004F00F" =>
                "Key có thể không khớp Edition Windows. Riêng 0xC004F00F cũng có thể liên quan ràng buộc phần cứng của giấy phép Volume; kiểm tra mô tả sự kiện và loại license.",
            "0XC004C001" or "0XC004C003" or "0XC004F051" =>
                "Máy chủ kích hoạt từ chối hoặc chặn Product Key. Không có thao tác sửa cục bộ đáng tin cậy để bỏ chặn; liên hệ Microsoft hoặc nhà cung cấp và yêu cầu đổi key hợp lệ.",
            "0XC004C008" or "0XC004C770" or "0X803FA071" =>
                "Key đã được dùng trên thiết bị khác hoặc vượt giới hạn chuyển/kích hoạt theo điều khoản. Kiểm tra quyền chuyển giấy phép hoặc liên hệ Microsoft.",
            "0XC004C020" or "0XC004C021" =>
                "MAK/Volume Activation đã vượt giới hạn kích hoạt được cấp. Liên hệ quản trị viên tổ chức hoặc Microsoft; không thể tăng giới hạn bằng sửa chữa trên máy khách.",
            "0XC004F009" or "0XC004F064" or "0XC004F065" =>
                "Trạng thái grace period hoặc non-genuine đã hết/đang có hiệu lực. Xác minh tính hợp lệ của giấy phép và kích hoạt bằng kênh được cấp.",
            "0XC004F014" =>
                "Không tìm thấy Product Key cần thiết trong hệ thống. Cài key hợp lệ đúng Edition hoặc xác minh kênh Volume với quản trị viên.",
            "0XC004F02C" =>
                "Dữ liệu kích hoạt ngoại tuyến không đúng định dạng. Tạo lại yêu cầu/xác nhận ngoại tuyến theo hướng dẫn chính thức của Microsoft.",
            "0XC004F035" =>
                "Thiết bị không đáp ứng điều kiện kích hoạt bằng Volume key hoặc đang dùng sai kênh. Xác minh Edition, firmware và quyền cấp phép tổ chức.",
            "0XC004F038" =>
                "KMS hiện chưa đủ số lượng máy khách tối thiểu để kích hoạt. Kết nối mạng tổ chức và liên hệ quản trị viên KMS.",
            "0XC004F039" or "0XC004F041" or "0XC004F042" =>
                "Máy chủ KMS chưa được kích hoạt, chưa bật hoặc không phù hợp. Quản trị viên tổ chức cần kiểm tra KMS host và cấu hình DNS/mạng.",
            "0XC004F06C" =>
                "Dấu thời gian yêu cầu KMS không hợp lệ. Kiểm tra ngày, giờ, múi giờ và đồng bộ thời gian giữa máy khách với mạng tổ chức.",
            "0XC004F074" or "0X8007232B" or "0X8007007B" or "0X8007232A" or "0X8007251D" or "0X80092328" =>
                channel.Contains("KMS", StringComparison.OrdinalIgnoreCase)
                    ? "Máy khách KMS không tìm thấy hoặc không liên lạc được máy chủ KMS của tổ chức. Kết nối mạng/VPN tổ chức và nhờ quản trị viên kiểm tra DNS SRV, cổng và KMS host."
                    : "Có dấu hiệu cấu hình Volume/KMS hoặc DNS không phù hợp. Không tự ý đổi KMS server; xác minh loại giấy phép và Edition.",
            "0XC004FC03" or "0X8007267C" =>
                "Windows không hoàn tất kích hoạt trực tuyến hoặc máy chủ tạm thời không khả dụng. Kiểm tra Internet, DNS, proxy, firewall và thử lại sau.",
            "0XD0000272" or "0XC0000272" or "0XC004C012" or "0XC004C013" or "0XC004C014" =>
                "Máy chủ kích hoạt có thể đang tạm thời không khả dụng. Chờ dịch vụ Microsoft phục hồi rồi thử kích hoạt lại; không thay key chỉ vì lỗi máy chủ tạm thời.",
            "0XC004E028" =>
                "Một yêu cầu kích hoạt khác đang xử lý. Chờ yêu cầu đầu tiên hoàn tất, sau đó đọc lại trạng thái trước khi thử lần nữa.",
            "0XC004F211" =>
                "Windows phát hiện thay đổi phần cứng đáng kể. Dùng Activation Troubleshooter và giấy phép số gắn với tài khoản Microsoft nếu đủ điều kiện.",
            "0XC004F213" =>
                "Không tìm thấy Product Key trên thiết bị. Kiểm tra OEM key trong BIOS/UEFI, lịch sử giấy phép số hoặc key mua hợp lệ.",
            "0XC004F012" =>
                "Windows không truy cập được dữ liệu License Store. Có thể phục hồi license file bằng công cụ Windows chính thức; không tự xóa tokens.dat hoặc thư mục licensing.",
            "0X80070005" =>
                "Thao tác bị từ chối do thiếu quyền. Chạy Windows Toolkit bằng quyền Administrator rồi quét lại; không nới quyền hệ thống rộng rãi.",
            "0X800706BA" =>
                "RPC server không khả dụng. Kiểm tra dịch vụ RPC phụ thuộc, tường lửa và tình trạng hệ thống; không tắt firewall toàn bộ.",
            "0X8004FE21" =>
                "Windows báo trạng thái không genuine trong quy trình MAK/KMS. Kiểm tra tính toàn vẹn hệ thống và nguồn giấy phép với Microsoft/tổ chức.",
            "0X8007232B" or "0X8007007B" =>
                "Không phân giải được tên máy chủ KMS. Kiểm tra DNS/mạng tổ chức và cấu hình do quản trị viên cung cấp.",
            "0XC004B100" =>
                "Máy chủ kích hoạt xác định thiết bị không thể kích hoạt bằng phương thức hiện tại. Thu thập thông tin chẩn đoán và liên hệ Microsoft hoặc quản trị viên Volume.",
            _ => string.IsNullOrWhiteSpace(code)
                ? "Không tìm thấy mã lỗi rõ ràng trong dữ liệu đọc được. Kiểm tra trạng thái License, Software Protection và nhật ký SPP."
                : "Mã lỗi chưa có quy tắc xử lý tự động đã xác minh. Giữ nguyên cấu hình bản quyền, lưu báo cáo và đối chiếu tài liệu Microsoft."
        };
    }

    private static string DetectChannel(string description)
    {
        if (description.Contains("OEM", StringComparison.OrdinalIgnoreCase)) return "OEM";
        if (description.Contains("RETAIL", StringComparison.OrdinalIgnoreCase)) return "Retail";
        if (description.Contains("VOLUME_KMS", StringComparison.OrdinalIgnoreCase)) return "Volume KMS";
        if (description.Contains("VOLUME_MAK", StringComparison.OrdinalIgnoreCase)) return "Volume MAK";
        if (description.Contains("VOLUME", StringComparison.OrdinalIgnoreCase)) return "Volume";
        return string.IsNullOrWhiteSpace(description) ? "Unknown" : description;
    }

    private static string StatusText(int value) => value switch
    {
        0 => "Unlicensed", 1 => "Licensed", 2 => "Initial grace period",
        3 => "Additional grace period", 4 => "Non-genuine grace period",
        5 => "Notification", 6 => "Extended grace period", _ => "Unknown (" + value + ")"
    };

    private static string ExtractErrorCode(string value)
    {
        var match = Regex.Match(value ?? "", @"0x[0-9A-F]{8}", RegexOptions.IgnoreCase);
        return match.Success ? match.Value.ToUpperInvariant() : "";
    }

    private static string Sanitize(string value)
    {
        if (string.IsNullOrEmpty(value)) return "(No output)";
        var result = Regex.Replace(value, @"(?i)([A-Z0-9]{5}-){4}[A-Z0-9]{5}", "[PRODUCT KEY REDACTED]");
        result = Regex.Replace(result, @"(?i)(Product Key\s*:\s*).+", "$1[REDACTED]");
        return result.Length > 9000 ? result[..9000] : result;
    }

    private static (int ExitCode, string Output) RunSlmgr(params string[] args)
    {
        var script = Path.Combine(Environment.SystemDirectory, "slmgr.vbs");
        if (!File.Exists(script)) throw new FileNotFoundException("Không tìm thấy slmgr.vbs.");
        var all = new[] { "//nologo", script }.Concat(args).ToArray();
        return RunCommand(Path.Combine(Environment.SystemDirectory, "cscript.exe"), all);
    }

    private static (int ExitCode, string Output) RunCommand(string file, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(file)
        {
            UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(psi)
            ?? throw new InvalidOperationException("Không thể khởi chạy " + Path.GetFileName(file));
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(180000))
        {
            process.Kill(true);
            throw new TimeoutException(Path.GetFileName(file) + " quá thời gian chờ.");
        }
        return (process.ExitCode, stdout.GetAwaiter().GetResult() + Environment.NewLine + stderr.GetAwaiter().GetResult());
    }

    private static string SaveReport(string title, string content)
    {
        try
        {
            Directory.CreateDirectory(ReportDirectory);
            var path = Path.Combine(ReportDirectory, "ActivationDoctor.txt");
            File.AppendAllText(path,
                "==================================================" + Environment.NewLine +
                "WINDOWS TOOLKIT • " + title + Environment.NewLine +
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + Environment.NewLine +
                Sanitize(content) + Environment.NewLine + Environment.NewLine,
                new UTF8Encoding(false));
            return path;
        }
        catch (Exception ex) { return "Không thể lưu báo cáo: " + ex.Message; }
    }

    private static bool IsAdministrator() =>
        new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
}

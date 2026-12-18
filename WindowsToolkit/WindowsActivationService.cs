using System;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Win32;
using System.Diagnostics;
using System.Management;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;

namespace WindowsToolkit;

public sealed class WindowsActivationService
{
    private const string WindowsApplicationId = "55c92734-d682-4d71-983e-d6ec3f16059f";
    private static readonly string ReportDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "Windows Toolkit", "Activation Reports");

    public sealed record ActivationSnapshot(
        string ProductName,
        string Edition,
        string DisplayVersion,
        string LicenseChannel,
        string LicenseStatus,
        string LastFive,
        bool OemKeyAvailable,
        string? DiagnosticNote);

    public sealed record ActivationResult(
        bool Success,
        string Summary,
        string ErrorCode,
        string ProductName,
        string Edition,
        string LicenseChannel,
        string LicenseStatus,
        string LastFive,
        string ReportPath);

    public ActivationSnapshot GetSnapshot()
    {
        string productName = "Windows";
        string edition = "Unknown";
        string displayVersion = "Unknown";
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            productName = key?.GetValue("ProductName")?.ToString() ?? productName;
            edition = key?.GetValue("EditionID")?.ToString() ?? edition;
            displayVersion = key?.GetValue("DisplayVersion")?.ToString()
                ?? key?.GetValue("ReleaseId")?.ToString() ?? displayVersion;
        }
        catch { }

        string channel = "Unknown";
        string status = "Unknown";
        string lastFive = "";
        string? diagnostic = null;
        try
        {
            using var searcher = new ManagementObjectSearcher(
                $"SELECT Name, Description, LicenseStatus, PartialProductKey FROM SoftwareLicensingProduct WHERE ApplicationId='{WindowsApplicationId}' AND PartialProductKey IS NOT NULL");
            foreach (ManagementObject item in searcher.Get())
            {
                var description = item["Description"]?.ToString() ?? "";
                var candidateStatus = Convert.ToInt32(item["LicenseStatus"] ?? 0);
                var candidateLastFive = item["PartialProductKey"]?.ToString() ?? "";
                if (candidateLastFive.Length != 5) continue;

                // Prefer a licensed record; otherwise keep the first valid Windows record.
                if (string.Equals(status, "Licensed", StringComparison.OrdinalIgnoreCase) && candidateStatus != 1)
                    continue;

                channel = DetectChannel(description);
                status = LicenseStatusText(candidateStatus);
                lastFive = candidateLastFive;
                if (candidateStatus == 1) break;
            }
        }
        catch (Exception ex)
        {
            diagnostic = "Không đọc được dữ liệu Software Protection Platform: " + ex.Message;
        }

        bool oemAvailable = false;
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT OA3xOriginalProductKey FROM SoftwareLicensingService");
            foreach (ManagementObject item in searcher.Get())
            {
                var key = item["OA3xOriginalProductKey"]?.ToString() ?? "";
                oemAvailable = Regex.IsMatch(key, @"^[A-Z0-9]{5}(-[A-Z0-9]{5}){4}$", RegexOptions.IgnoreCase);
                break;
            }
        }
        catch (Exception ex)
        {
            diagnostic = string.IsNullOrWhiteSpace(diagnostic)
                ? "Không đọc được OEM key trong BIOS/UEFI: " + ex.Message
                : diagnostic + Environment.NewLine + "Không đọc được OEM key trong BIOS/UEFI: " + ex.Message;
        }

        return new ActivationSnapshot(productName, edition, displayVersion, channel, status, lastFive, oemAvailable, diagnostic);
    }

    public string? GetBiosOemProductKey()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT OA3xOriginalProductKey FROM SoftwareLicensingService");
            foreach (ManagementObject item in searcher.Get())
            {
                var key = item["OA3xOriginalProductKey"]?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(key) &&
                    Regex.IsMatch(key, @"^[A-Z0-9]{5}(-[A-Z0-9]{5}){4}$", RegexOptions.IgnoreCase))
                    return key.ToUpperInvariant();
            }
        }
        catch { }
        return null;
    }

    public ActivationResult ActivateProductKey(string? suppliedKey, IProgress<string>? progress = null)
    {
        var key = Regex.Replace((suppliedKey ?? "").Trim().ToUpperInvariant(), @"[\s-]", "");
        var formattedKey = key.Length == 25
            ? string.Join("-", Enumerable.Range(0, 5).Select(i => key.Substring(i * 5, 5)))
            : "";
        var lastFive = key.Length >= 5 ? key[^5..] : "";
        var snapshot = GetSnapshot();
        var channel = snapshot.LicenseChannel;
        var status = snapshot.LicenseStatus;
        var reportDetails = "";
        var errorCode = "";

        try
        {
            if (key.Length != 25 || !Regex.IsMatch(key, @"^[A-Z0-9]{25}$"))
                throw new ActivationException("INVALID_KEY_FORMAT", "Product Key không đúng định dạng 25 ký tự.");
            if (!IsAdministrator())
                throw new ActivationException("ADMIN_REQUIRED", "Cần chạy Windows Toolkit bằng quyền Administrator để cài đặt Product Key.");

            progress?.Report("20|Đang cài đặt Product Key bằng Windows Software Protection Platform...");
            var script = Path.Combine(Environment.SystemDirectory, "slmgr.vbs");
            if (!File.Exists(script))
                throw new ActivationException("SLMGR_NOT_FOUND", "Không tìm thấy công cụ cấp phép chính thức slmgr.vbs của Windows.");

            var install = RunSlmgr(script, "/ipk", formattedKey);
            reportDetails += "Install command: " + Redact(install.Output, formattedKey) + Environment.NewLine;

            progress?.Report("45|Đang xác minh Product Key đã được Windows tiếp nhận...");
            var installed = FindLicenseByLastFive(lastFive);
            if (installed is null)
            {
                errorCode = ExtractErrorCode(install.Output);
                throw new ActivationException(
                    string.IsNullOrWhiteSpace(errorCode) ? "KEY_INSTALL_NOT_CONFIRMED" : errorCode,
                    "Windows chưa xác nhận Product Key vừa nhập. Hãy kiểm tra Edition, nguồn gốc và tính hợp lệ của key.");
            }

            channel = DetectChannel(installed.Value.Description);
            status = LicenseStatusText(installed.Value.Status);

            progress?.Report("65|Đang yêu cầu Microsoft xác thực bản quyền trực tuyến...");
            var activation = RunSlmgr(script, "/ato");
            reportDetails += "Online activation: " + Redact(activation.Output, formattedKey) + Environment.NewLine;
            errorCode = ExtractErrorCode(activation.Output);

            progress?.Report("85|Đang đọc lại trạng thái bản quyền để xác minh...");
            (int Status, string Description)? verified = null;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                verified = FindLicenseByLastFive(lastFive);
                if (verified?.Status == 1) break;
                Thread.Sleep(1200);
            }

            if (verified?.Status == 1)
            {
                channel = DetectChannel(verified.Value.Description);
                status = "Licensed";
                progress?.Report("100|Windows đã xác nhận kích hoạt thành công.");
                return SaveResult(true, "Windows đã được kích hoạt và xác minh thành công.", "", snapshot, channel, status, lastFive, reportDetails);
            }

            if (string.IsNullOrWhiteSpace(errorCode))
                errorCode = ExtractErrorCode(install.Output + Environment.NewLine + activation.Output);
            var finalStatus = verified.HasValue ? LicenseStatusText(verified.Value.Status) : status;
            return SaveResult(
                false,
                "Windows chưa xác nhận trạng thái Licensed. Không thể kết luận kích hoạt thành công.",
                string.IsNullOrWhiteSpace(errorCode) ? "ACTIVATION_NOT_VERIFIED" : errorCode,
                snapshot, channel, finalStatus, lastFive,
                reportDetails + "Verification: " + finalStatus);
        }
        catch (ActivationException ex)
        {
            errorCode = ex.Code;
            reportDetails += ex.Message;
            return SaveResult(false, ex.Message, errorCode, snapshot, channel, status, lastFive, reportDetails);
        }
        catch (Exception ex)
        {
            errorCode = ExtractErrorCode(ex.ToString());
            reportDetails += Redact(ex.Message, formattedKey);
            return SaveResult(false, "Không thể hoàn tất kích hoạt: " + Redact(ex.Message, formattedKey),
                string.IsNullOrWhiteSpace(errorCode) ? "ACTIVATION_ERROR" : errorCode,
                snapshot, channel, status, lastFive, reportDetails);
        }
    }

    private ActivationResult SaveResult(
        bool success, string summary, string errorCode, ActivationSnapshot snapshot,
        string channel, string status, string lastFive, string details)
    {
        var reportPath = AppendReport(success, snapshot, channel, status, lastFive, errorCode, details);
        return new ActivationResult(success, summary, errorCode, snapshot.ProductName, snapshot.Edition,
            channel, status, lastFive, reportPath);
    }

    private static string AppendReport(
        bool success, ActivationSnapshot snapshot, string channel, string status,
        string lastFive, string errorCode, string details)
    {
        try
        {
            Directory.CreateDirectory(ReportDirectory);
            var path = Path.Combine(ReportDirectory, "Activekey.txt");
            var entry = new StringBuilder();
            entry.AppendLine("==================================================");
            entry.AppendLine("WINDOWS TOOLKIT • WINDOWS ACTIVATION REPORT");
            entry.AppendLine("Date: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            entry.AppendLine("Operating system: " + snapshot.ProductName);
            entry.AppendLine("Edition: " + snapshot.Edition);
            entry.AppendLine("Display version: " + snapshot.DisplayVersion);
            entry.AppendLine("License channel: " + channel);
            entry.AppendLine("Product Key: " + (lastFive.Length == 5 ? "*****-*****-*****-*****-" + lastFive : "Not available"));
            entry.AppendLine("Activation status: " + status);
            entry.AppendLine("Result: " + (success ? "SUCCESS" : "FAILED"));
            entry.AppendLine("Error code: " + (string.IsNullOrWhiteSpace(errorCode) ? "None" : errorCode));
            entry.AppendLine("Details: " + details);
            entry.AppendLine("==================================================");
            entry.AppendLine();
            File.AppendAllText(path, entry.ToString(), new UTF8Encoding(false));
            return path;
        }
        catch (Exception ex)
        {
            return "Không thể lưu Activekey.txt: " + ex.Message;
        }
    }

    private static (int Status, string Description)? FindLicenseByLastFive(string lastFive)
    {
        using var searcher = new ManagementObjectSearcher(
            $"SELECT Description, LicenseStatus, PartialProductKey FROM SoftwareLicensingProduct WHERE ApplicationId='{WindowsApplicationId}' AND PartialProductKey IS NOT NULL");
        foreach (ManagementObject item in searcher.Get())
        {
            var partial = item["PartialProductKey"]?.ToString() ?? "";
            if (!partial.Equals(lastFive, StringComparison.OrdinalIgnoreCase)) continue;
            return (Convert.ToInt32(item["LicenseStatus"] ?? 0), item["Description"]?.ToString() ?? "");
        }
        return null;
    }

    private static (int ExitCode, string Output) RunSlmgr(string script, params string[] arguments)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cscript.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("//nologo");
        psi.ArgumentList.Add(script);
        foreach (var argument in arguments) psi.ArgumentList.Add(argument);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Không thể khởi chạy Windows Script Host.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(120000))
        {
            process.Kill(true);
            throw new TimeoutException("Lệnh kích hoạt Windows đã quá thời gian chờ.");
        }
        return (process.ExitCode, stdout.GetAwaiter().GetResult() + Environment.NewLine + stderr.GetAwaiter().GetResult());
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

    private static string LicenseStatusText(int status) => status switch
    {
        0 => "Unlicensed",
        1 => "Licensed",
        2 => "Initial grace period",
        3 => "Additional grace period",
        4 => "Non-genuine grace period",
        5 => "Notification",
        6 => "Extended grace period",
        _ => "Unknown (" + status + ")"
    };

    private static string ExtractErrorCode(string text)
    {
        var match = Regex.Match(text ?? "", @"0xC004[0-9A-F]{4}", RegexOptions.IgnoreCase);
        return match.Success ? match.Value.ToUpperInvariant() : "";
    }

    private static string Redact(string text, string formattedKey)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var result = text;
        if (!string.IsNullOrWhiteSpace(formattedKey))
        {
            result = result.Replace(formattedKey, "[REDACTED]", StringComparison.OrdinalIgnoreCase);
            result = result.Replace(formattedKey.Replace("-", ""), "[REDACTED]", StringComparison.OrdinalIgnoreCase);
        }
        return result.Length > 1800 ? result[..1800] : result;
    }

    private static bool IsAdministrator() =>
        new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    private sealed class ActivationException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }
}

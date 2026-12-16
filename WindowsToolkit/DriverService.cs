using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace WindowsToolkit;

public sealed class DriverService
{
    private const string InventoryScript = @"
$ErrorActionPreference = 'SilentlyContinue'
$cs = Get-CimInstance Win32_ComputerSystem
$bios = Get-CimInstance Win32_BIOS
$os = Get-CimInstance Win32_OperatingSystem
$bad = @(Get-CimInstance Win32_PnPEntity | Where-Object { $_.ConfigManagerErrorCode -and $_.ConfigManagerErrorCode -ne 0 } | Select-Object Name,PNPDeviceID,ConfigManagerErrorCode,Status)
$drivers = @(Get-CimInstance Win32_PnPSignedDriver | Select-Object DeviceName,DeviceID,DriverProviderName,DriverVersion,DriverDate,Manufacturer,InfName)
$result = [pscustomobject]@{
 Manufacturer = $cs.Manufacturer
 Model = $cs.Model
 Serial = $bios.SerialNumber
 BiosVersion = ($bios.SMBIOSBIOSVersion -join ', ')
 BiosDate = $bios.ReleaseDate
 Windows = $os.Caption
 Architecture = $os.OSArchitecture
 ProblemDevices = $bad
 Drivers = $drivers
}
$result | ConvertTo-Json -Depth 5 -Compress
";

    private sealed record DeviceProblem(string? Name, string? PNPDeviceID, int ConfigManagerErrorCode, string? Status);
    private sealed record DriverItem(string? DeviceName, string? DeviceID, string? DriverProviderName, string? DriverVersion, string? DriverDate, string? Manufacturer, string? InfName);
    private sealed record Inventory(string? Manufacturer, string? Model, string? Serial, string? BiosVersion, string? BiosDate, string? Windows, string? Architecture, List<DeviceProblem>? ProblemDevices, List<DriverItem>? Drivers);

    private static string RunPowerShell(string script)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-EncodedCommand");
        psi.ArgumentList.Add(encoded);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start Windows PowerShell.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(90000))
        {
            process.Kill(true);
            throw new TimeoutException("Driver inventory scan timed out.");
        }
        Task.WaitAll(outputTask, errorTask);
        if (process.ExitCode != 0 && string.IsNullOrWhiteSpace(outputTask.Result))
            throw new InvalidOperationException("Windows could not read the Plug and Play driver inventory: " + errorTask.Result);
        return outputTask.Result.Trim();
    }

    public string CreateDriverReport(IProgress<string>? progress = null)
    {
        progress?.Report("25|Đang quét thiết bị Plug and Play và danh sách trình điều khiển đã ký...");
        var json = RunPowerShell(InventoryScript);
        var inventory = JsonSerializer.Deserialize<Inventory>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("Windows returned an empty hardware inventory.");

        var drivers = inventory.Drivers ?? [];
        var problems = inventory.ProblemDevices ?? [];
        var report = new StringBuilder();
        report.AppendLine("WINDOWS TOOLKIT • QUÉT PHẦN CỨNG VÀ TRÌNH ĐIỀU KHIỂN");
        report.AppendLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        report.AppendLine(new string('=', 72));
        report.AppendLine("THÔNG TIN MÁY TÍNH");
        report.AppendLine($"Manufacturer : {Clean(inventory.Manufacturer)}");
        report.AppendLine($"Model        : {Clean(inventory.Model)}");
        report.AppendLine($"Serial       : {Clean(inventory.Serial)}");
        report.AppendLine($"BIOS         : {Clean(inventory.BiosVersion)}");
        report.AppendLine($"BIOS date    : {FormatDate(inventory.BiosDate)}");
        report.AppendLine($"Windows      : {Clean(inventory.Windows)} ({Clean(inventory.Architecture)})");
        report.AppendLine();
        report.AppendLine("TỔNG KẾT QUÉT");
        report.AppendLine($"Signed driver records : {drivers.Count}");
        report.AppendLine($"Devices reporting errors : {problems.Count}");
        report.AppendLine();

        if (problems.Count == 0)
            report.AppendLine("Windows không báo lỗi cấu hình thiết bị Plug and Play.");
        else
        {
            report.AppendLine("THIẾT BỊ CẦN KIỂM TRA");
            foreach (var device in problems.OrderBy(p => p.Name))
                report.AppendLine($"[ERROR {device.ConfigManagerErrorCode}] {Clean(device.Name)} | {Clean(device.Status)} | {Clean(device.PNPDeviceID)}");
        }

        report.AppendLine();
        report.AppendLine("TRÌNH ĐIỀU KHIỂN ĐÃ CÀI (danh sách Windows cung cấp)");
        foreach (var driver in drivers.OrderBy(d => d.DeviceName))
            report.AppendLine($"{Clean(driver.DeviceName)} | Provider: {Clean(driver.DriverProviderName)} | Version: {Clean(driver.DriverVersion)} | Date: {FormatDate(driver.DriverDate)} | INF: {Clean(driver.InfName)}");

        report.AppendLine();
        report.AppendLine("LƯU Ý QUAN TRỌNG");
        report.AppendLine("- Đây là thao tác chỉ đọc. Ứng dụng không tải xuống, thay thế hoặc cài trình điều khiển.");
        report.AppendLine("- Thiết bị không báo lỗi không có nghĩa trình điều khiển đang là phiên bản mới nhất.");
        report.AppendLine("- Cần đối chiếu model máy, mã phần cứng và ghi chú phát hành của nhà sản xuất để xác định phiên bản mới.");
        report.AppendLine("- Chỉ sử dụng trang hỗ trợ chính hãng hoặc Windows Update tùy chọn. Tránh các trang tải gói driver không rõ nguồn gốc.");
        report.AppendLine("- Số sê-ri chỉ hiển thị trên máy này; Windows Toolkit không tải thông tin đó lên máy chủ.");
        progress?.Report("95|Đang chuẩn bị kết quả quét trình điều khiển...");
        report.AppendLine();
        report.AppendLine("Kết quả quét được hiển thị trực tiếp trong Windows Toolkit; không tạo tệp báo cáo.");
        progress?.Report("100|Đã hoàn tất quét phần cứng và trình điều khiển.");
        return report.ToString();
    }

    public string CreateMissingDriverReport(IProgress<string>? progress = null)
    {
        progress?.Report("30|Đang xác định thiết bị chưa cài trình điều khiển (mã lỗi 28)...");
        var json = RunPowerShell(InventoryScript);
        var inventory = JsonSerializer.Deserialize<Inventory>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("Windows returned an empty hardware inventory.");

        // Code 28 is the Plug and Play status specifically meaning that drivers are not installed.
        var missing = (inventory.ProblemDevices ?? [])
            .Where(device => device.ConfigManagerErrorCode == 28)
            .OrderBy(device => device.Name)
            .ToList();

        var report = new StringBuilder();
        report.AppendLine("THIẾT BỊ THIẾU TRÌNH ĐIỀU KHIỂN");
        report.AppendLine(new string('-', 48));
        report.AppendLine($"PC: {Clean(inventory.Manufacturer)} {Clean(inventory.Model)}");
        report.AppendLine($"Windows: {Clean(inventory.Windows)} ({Clean(inventory.Architecture)})");
        report.AppendLine();
        if (missing.Count == 0)
        {
            report.AppendLine("Không phát hiện thiết bị nào bị thiếu trình điều khiển.");
            report.AppendLine("Danh sách này chỉ hiển thị thiết bị có mã lỗi Plug and Play 28 của Windows.");
        }
        else
        {
            report.AppendLine($"Phát hiện {missing.Count} thiết bị chưa cài trình điều khiển:");
            report.AppendLine();
            foreach (var device in missing)
                report.AppendLine($"• {Clean(device.Name)}");
        }
        report.AppendLine();
        report.AppendLine("Chỉ tải trình điều khiển từ trang hỗ trợ chính thức của nhà sản xuất hoặc Windows Update tùy chọn.");
        report.AppendLine("Số sê-ri không được hiển thị hoặc tải lên.");
        progress?.Report("90|Đang chuẩn bị kết quả thiết bị thiếu trình điều khiển...");
        report.AppendLine();
        report.AppendLine("Kết quả quét được hiển thị trực tiếp trong Windows Toolkit; không tạo tệp báo cáo.");
        progress?.Report("100|Đã hoàn tất quét thiết bị thiếu trình điều khiển.");
        return report.ToString();
    }

    public string GetManufacturerSupportUrl()
    {
        var identity = RunPowerShell("$c=Get-CimInstance Win32_ComputerSystem; [pscustomobject]@{Manufacturer=$c.Manufacturer;Model=$c.Model}|ConvertTo-Json -Compress");
        using var doc = JsonDocument.Parse(identity);
        var manufacturer = doc.RootElement.TryGetProperty("Manufacturer", out var m) ? m.GetString() ?? "" : "";
        var model = doc.RootElement.TryGetProperty("Model", out var p) ? p.GetString() ?? "" : "";
        var text = (manufacturer + " " + model).ToLowerInvariant();
        if (text.Contains("dell")) return "https://www.dell.com/support/home/";
        if (text.Contains("lenovo")) return "https://pcsupport.lenovo.com/";
        if (text.Contains("hewlett") || text.Contains("hp ")) return "https://support.hp.com/drivers";
        if (text.Contains("asus")) return "https://www.asus.com/support/download-center/";
        if (text.Contains("acer")) return "https://www.acer.com/support";
        if (text.Contains("msi")) return "https://www.msi.com/support/download";
        if (text.Contains("gigabyte")) return "https://www.gigabyte.com/Support";
        if (text.Contains("surface") || text.Contains("microsoft")) return "https://support.microsoft.com/surface";
        return "";
    }

    private static string Clean(string? value) => string.IsNullOrWhiteSpace(value) ? "Không có dữ liệu" : value.Trim();
    private static string FormatDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "Not reported";
        if (DateTime.TryParse(value, out var date)) return date.ToString("yyyy-MM-dd");
        if (DateTime.TryParseExact(value, "yyyyMMddHHmmss.ffffff+***", null, System.Globalization.DateTimeStyles.None, out date)) return date.ToString("yyyy-MM-dd");
        return value;
    }
}

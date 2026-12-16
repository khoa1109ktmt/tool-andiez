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
        progress?.Report("25|Scanning Plug and Play devices and signed driver inventory...");
        var json = RunPowerShell(InventoryScript);
        var inventory = JsonSerializer.Deserialize<Inventory>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("Windows returned an empty hardware inventory.");

        var drivers = inventory.Drivers ?? [];
        var problems = inventory.ProblemDevices ?? [];
        var report = new StringBuilder();
        report.AppendLine("WINDOWS TOOLKIT • HARDWARE & DRIVER SCAN");
        report.AppendLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        report.AppendLine(new string('=', 72));
        report.AppendLine("PC IDENTITY");
        report.AppendLine($"Manufacturer : {Clean(inventory.Manufacturer)}");
        report.AppendLine($"Model        : {Clean(inventory.Model)}");
        report.AppendLine($"Serial       : {Clean(inventory.Serial)}");
        report.AppendLine($"BIOS         : {Clean(inventory.BiosVersion)}");
        report.AppendLine($"BIOS date    : {FormatDate(inventory.BiosDate)}");
        report.AppendLine($"Windows      : {Clean(inventory.Windows)} ({Clean(inventory.Architecture)})");
        report.AppendLine();
        report.AppendLine("SCAN SUMMARY");
        report.AppendLine($"Signed driver records : {drivers.Count}");
        report.AppendLine($"Devices reporting errors : {problems.Count}");
        report.AppendLine();

        if (problems.Count == 0)
            report.AppendLine("No Plug and Play device configuration errors were reported by Windows.");
        else
        {
            report.AppendLine("DEVICES NEEDING ATTENTION");
            foreach (var device in problems.OrderBy(p => p.Name))
                report.AppendLine($"[ERROR {device.ConfigManagerErrorCode}] {Clean(device.Name)} | {Clean(device.Status)} | {Clean(device.PNPDeviceID)}");
        }

        report.AppendLine();
        report.AppendLine("INSTALLED SIGNED DRIVERS (latest inventory reported by Windows)");
        foreach (var driver in drivers.OrderBy(d => d.DeviceName))
            report.AppendLine($"{Clean(driver.DeviceName)} | Provider: {Clean(driver.DriverProviderName)} | Version: {Clean(driver.DriverVersion)} | Date: {FormatDate(driver.DriverDate)} | INF: {Clean(driver.InfName)}");

        report.AppendLine();
        report.AppendLine("IMPORTANT");
        report.AppendLine("- This scan is read-only. It does not download, replace, or install drivers.");
        report.AppendLine("- A device without a reported error is not proof that its driver is the newest.");
        report.AppendLine("- Driver freshness must be checked against the exact PC model, hardware ID and OEM release notes.");
        report.AppendLine("- Use the manufacturer's official support page or Windows Optional Updates. Avoid third-party driver-pack sites.");
        report.AppendLine("- The serial number is displayed locally only; Windows Toolkit does not upload it.");
        progress?.Report("95|Preparing driver report...");
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WindowsToolkit");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"DriverScan_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
        File.WriteAllText(path, report.ToString());
        report.AppendLine();
        report.AppendLine($"Report saved to: {path}");
        progress?.Report("100|Hardware and driver scan completed.");
        return report.ToString();
    }

    public string CreateMissingDriverReport(IProgress<string>? progress = null)
    {
        progress?.Report("30|Identifying devices with no installed driver (Code 28)...");
        var json = RunPowerShell(InventoryScript);
        var inventory = JsonSerializer.Deserialize<Inventory>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("Windows returned an empty hardware inventory.");

        // Code 28 is the Plug and Play status specifically meaning that drivers are not installed.
        var missing = (inventory.ProblemDevices ?? [])
            .Where(device => device.ConfigManagerErrorCode == 28)
            .OrderBy(device => device.Name)
            .ToList();

        var report = new StringBuilder();
        report.AppendLine("MISSING DRIVERS");
        report.AppendLine(new string('-', 48));
        report.AppendLine($"PC: {Clean(inventory.Manufacturer)} {Clean(inventory.Model)}");
        report.AppendLine($"Windows: {Clean(inventory.Windows)} ({Clean(inventory.Architecture)})");
        report.AppendLine();
        if (missing.Count == 0)
        {
            report.AppendLine("No missing drivers were detected.");
            report.AppendLine("Only devices with Windows Plug and Play error code 28 are listed here.");
        }
        else
        {
            report.AppendLine($"Found {missing.Count} device(s) without an installed driver:");
            report.AppendLine();
            foreach (var device in missing)
                report.AppendLine($"• {Clean(device.Name)}");
        }
        report.AppendLine();
        report.AppendLine("Download drivers only from the PC manufacturer's official support page or Windows Optional Updates.");
        report.AppendLine("The serial number is not displayed or uploaded.");
        progress?.Report("90|Preparing missing-driver results...");
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WindowsToolkit");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"MissingDrivers_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
        File.WriteAllText(path, report.ToString());
        report.AppendLine();
        report.AppendLine($"Report saved to: {path}");
        progress?.Report("100|Missing-driver scan completed.");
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

    private static string Clean(string? value) => string.IsNullOrWhiteSpace(value) ? "Not reported" : value.Trim();
    private static string FormatDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "Not reported";
        if (DateTime.TryParse(value, out var date)) return date.ToString("yyyy-MM-dd");
        if (DateTime.TryParseExact(value, "yyyyMMddHHmmss.ffffff+***", null, System.Globalization.DateTimeStyles.None, out date)) return date.ToString("yyyy-MM-dd");
        return value;
    }
}

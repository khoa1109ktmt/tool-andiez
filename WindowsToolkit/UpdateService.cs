using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace WindowsToolkit;

public sealed record UpdateCheckResult(string CurrentVersion, string LatestVersion, bool IsAvailable, string DownloadUrl, string Sha256, string ReleaseNotes);

public sealed class UpdateService
{
    private const string ReleaseApi = "https://api.github.com/repos/khoa1109ktmt/tool-andiez/releases/latest";
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("WindowsToolkit-Updater/1.1");
        client.Timeout = TimeSpan.FromMinutes(15);
        return client;
    }

    public async Task<UpdateCheckResult> CheckAsync()
    {
        using var response = await Http.GetAsync(ReleaseApi);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        var tag = root.GetProperty("tag_name").GetString() ?? throw new InvalidOperationException("Bản phát hành GitHub không có mã phiên bản.");
        var asset = root.GetProperty("assets").EnumerateArray()
            .FirstOrDefault(a => string.Equals(a.GetProperty("name").GetString(), "WindowsToolkit.exe", StringComparison.OrdinalIgnoreCase));
        if (asset.ValueKind == JsonValueKind.Undefined) throw new InvalidOperationException("Bản phát hành mới nhất không có tệp WindowsToolkit.exe.");
        var url = asset.GetProperty("browser_download_url").GetString() ?? throw new InvalidOperationException("Không tìm thấy đường dẫn tải bản cập nhật.");
        var digest = asset.TryGetProperty("digest", out var d) ? d.GetString() : null;
        if (string.IsNullOrWhiteSpace(digest) || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("GitHub không cung cấp mã SHA-256. Đã dừng cập nhật để bảo đảm an toàn.");
        var current = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.1.0";
        var latest = tag.TrimStart('v', 'V');
        var available = Version.TryParse(latest, out var latestVersion) &&
                        Version.TryParse(current, out var currentVersion) && latestVersion > currentVersion;
        var notes = root.TryGetProperty("body", out var body) ? body.GetString() ?? "Không có ghi chú phát hành." : "Không có ghi chú phát hành.";
        return new UpdateCheckResult(current, latest, available, url, digest["sha256:".Length..], notes);
    }

    public async Task<string> DownloadAndVerifyAsync(UpdateCheckResult update, IProgress<string>? progress = null)
    {
        var target = Path.Combine(Path.GetTempPath(), $"WindowsToolkit-update-{Environment.ProcessId}.exe");
        Exception? lastError = null;

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                if (File.Exists(target)) File.Delete(target);
                progress?.Report($"0|Đang kết nối máy chủ tải xuống (lần {attempt}/3)...");
                using var response = await Http.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();
                var length = response.Content.Headers.ContentLength;
                await using (var input = await response.Content.ReadAsStreamAsync())
                await using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                {
                    var buffer = new byte[81920];
                    long total = 0;
                    while (true)
                    {
                        using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                        var read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), readTimeout.Token);
                        if (read == 0) break;
                        await output.WriteAsync(buffer.AsMemory(0, read));
                        total += read;
                        if (length is > 0)
                            progress?.Report($"{Math.Clamp((int)(total * 100 / length.Value), 0, 99)}|Đang tải bản cập nhật...");
                        else
                            progress?.Report("50|Đang tải bản cập nhật...");
                    }
                    await output.FlushAsync();
                }

                progress?.Report("99|Đang kiểm tra tính toàn vẹn của tệp...");
                await using var verifyStream = File.OpenRead(target);
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(verifyStream)).ToLowerInvariant();
                if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(hash), Convert.FromHexString(update.Sha256)))
                    throw new InvalidOperationException("Mã SHA-256 không khớp. Tệp tải xuống không được chấp nhận.");

                progress?.Report("100|Đã tải và xác minh bản cập nhật thành công.");
                return target;
            }
            catch (Exception ex)
            {
                lastError = ex;
                try { if (File.Exists(target)) File.Delete(target); } catch { }
                if (attempt < 3)
                {
                    progress?.Report($"{attempt * 10}|Kết nối bị gián đoạn. Đang thử tải lại...");
                    await Task.Delay(TimeSpan.FromSeconds(2 * attempt));
                }
            }
        }

        throw new InvalidOperationException("Không thể tải bản cập nhật sau 3 lần thử. Hãy kiểm tra kết nối Internet rồi thử lại. Chi tiết: " + lastError?.Message, lastError);
    }

    public void LaunchInstaller(string downloadedFile)
    {
        var currentExe = Environment.ProcessPath ?? throw new InvalidOperationException("Không xác định được vị trí ứng dụng đang chạy.");
        if (!File.Exists(currentExe)) throw new FileNotFoundException("Không tìm thấy tệp Windows Toolkit hiện tại.", currentExe);
        if (!File.Exists(downloadedFile)) throw new FileNotFoundException("Không tìm thấy tệp cập nhật đã xác minh.", downloadedFile);

        var script = Path.Combine(Path.GetTempPath(), $"WindowsToolkit-update-{Environment.ProcessId}.ps1");
        var scriptText = @"
param(
    [Parameter(Mandatory=$true)][string]$CurrentPath,
    [Parameter(Mandatory=$true)][string]$NewPath,
    [Parameter(Mandatory=$true)][int]$ProcessId
)
$ErrorActionPreference = 'Stop'
$backupPath = $CurrentPath + '.backup'
$tempPath = $CurrentPath + '.update.tmp'
$noticeKey = 'HKCU:\Software\Andiez\WindowsToolkit'
try {
    $waitUntil = (Get-Date).AddSeconds(120)
    while ((Get-Process -Id $ProcessId -ErrorAction SilentlyContinue) -and (Get-Date) -lt $waitUntil) {
        Start-Sleep -Milliseconds 500
    }
    if (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue) { throw 'Ứng dụng chưa đóng hoàn toàn sau 120 giây.' }
    if (-not (Test-Path -LiteralPath $NewPath -PathType Leaf)) { throw 'Không tìm thấy tệp cập nhật đã tải.' }
    if (-not (Test-Path -LiteralPath $CurrentPath -PathType Leaf)) { throw 'Không tìm thấy ứng dụng hiện tại.' }

    Copy-Item -LiteralPath $CurrentPath -Destination $backupPath -Force
    $replaced = $false
    for ($attempt = 1; $attempt -le 30; $attempt++) {
        try {
            Copy-Item -LiteralPath $NewPath -Destination $tempPath -Force
            [System.IO.File]::Replace($tempPath, $CurrentPath, $null, $true)
            $replaced = Test-Path -LiteralPath $CurrentPath -PathType Leaf
            break
        } catch {
            Remove-Item -LiteralPath $tempPath -Force -ErrorAction SilentlyContinue
            Start-Sleep -Seconds 1
        }
    }
    if (-not $replaced) { throw 'Không thể thay thế tệp ứng dụng sau 30 lần thử.' }

    $workingDirectory = Split-Path -Parent $CurrentPath
    $newProcess = Start-Process -FilePath $CurrentPath -WorkingDirectory $workingDirectory -PassThru -ErrorAction Stop
    Start-Sleep -Seconds 8
    $newProcess.Refresh()
    if ($newProcess.HasExited) { throw ('Ứng dụng mới thoát khi khởi động. Mã lỗi: ' + $newProcess.ExitCode) }

    New-Item -Path $noticeKey -Force | Out-Null
    Set-ItemProperty -Path $noticeKey -Name 'LastUpdateNotice' -Value 'Cập nhật Windows Toolkit thành công. Bản mới đã được khởi chạy.' -Force
    Remove-Item -LiteralPath $NewPath -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $tempPath -Force -ErrorAction SilentlyContinue
} catch {
    $message = 'Cập nhật không thành công: ' + $_.Exception.Message
    if (Test-Path -LiteralPath $backupPath) {
        try {
            Copy-Item -LiteralPath $backupPath -Destination $CurrentPath -Force
            $message += ' Phiên bản trước đã được khôi phục.'
        } catch {
            $message += ' Không thể tự khôi phục bản sao lưu; cần kiểm tra thủ công.'
        }
    }
    New-Item -Path $noticeKey -Force | Out-Null
    Set-ItemProperty -Path $noticeKey -Name 'LastUpdateNotice' -Value $message -Force
    Remove-Item -LiteralPath $NewPath -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $tempPath -Force -ErrorAction SilentlyContinue
    if (Test-Path -LiteralPath $CurrentPath) {
        try { Start-Process -FilePath $CurrentPath -ErrorAction Stop | Out-Null } catch { }
    }
} finally {
    Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
}
";
        File.WriteAllText(script, scriptText);

        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add("-CurrentPath");
        psi.ArgumentList.Add(currentExe);
        psi.ArgumentList.Add("-NewPath");
        psi.ArgumentList.Add(downloadedFile);
        psi.ArgumentList.Add("-ProcessId");
        psi.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));

        try
        {
            var helper = Process.Start(psi) ?? throw new InvalidOperationException("Không thể khởi chạy trình hỗ trợ cập nhật.");
            helper.Dispose();
        }
        catch
        {
            try { if (File.Exists(script)) File.Delete(script); } catch { }
            throw;
        }
    }
}

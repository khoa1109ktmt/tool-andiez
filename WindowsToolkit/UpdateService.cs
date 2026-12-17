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
    private const string LatestChecksumUrl = "https://github.com/khoa1109ktmt/tool-andiez/releases/latest/download/WindowsToolkit.sha256";
    private const string LatestExecutableUrl = "https://github.com/khoa1109ktmt/tool-andiez/releases/latest/download/WindowsToolkit.exe";
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("WindowsToolkit-Updater/1.0");
        client.Timeout = TimeSpan.FromMinutes(15);
        return client;
    }

    public async Task<UpdateCheckResult> CheckAsync()
    {
        // Read release metadata directly. Do not infer the version from a download URL:
        // HttpClient follows GitHub's redirects to the asset CDN, which hides the tag.
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "https://api.github.com/repos/khoa1109ktmt/tool-andiez/releases/latest");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var releaseResponse = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        releaseResponse.EnsureSuccessStatusCode();

        await using var releaseStream = await releaseResponse.Content.ReadAsStreamAsync();
        using var release = await JsonDocument.ParseAsync(releaseStream);
        var root = release.RootElement;

        var tag = root.TryGetProperty("tag_name", out var tagElement)
            ? tagElement.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(tag))
            throw new InvalidOperationException("GitHub Release không có tag phiên bản hợp lệ.");

        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("GitHub Release không chứa danh sách tệp cập nhật.");

        string? FindAssetUrl(string fileName)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.TryGetProperty("name", out var name) &&
                    string.Equals(name.GetString(), fileName, StringComparison.OrdinalIgnoreCase) &&
                    asset.TryGetProperty("browser_download_url", out var url))
                {
                    var value = url.GetString();
                    if (Uri.TryCreate(value, UriKind.Absolute, out var parsed) &&
                        parsed.Scheme == Uri.UriSchemeHttps &&
                        parsed.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
                        return value;
                }
            }
            return null;
        }

        var checksumUrl = FindAssetUrl("WindowsToolkit.sha256")
            ?? throw new InvalidOperationException("Bản phát hành mới nhất thiếu tệp WindowsToolkit.sha256.");
        var executableUrl = FindAssetUrl("WindowsToolkit.exe")
            ?? throw new InvalidOperationException("Bản phát hành mới nhất thiếu WindowsToolkit.exe.");

        using var checksumResponse = await Http.GetAsync(checksumUrl, HttpCompletionOption.ResponseHeadersRead);
        checksumResponse.EnsureSuccessStatusCode();
        var digest = (await checksumResponse.Content.ReadAsStringAsync()).Trim();
        if (digest.Length != 64 || !digest.All(Uri.IsHexDigit))
            throw new InvalidOperationException("Tệp SHA-256 của bản phát hành không hợp lệ. Đã hủy cập nhật để bảo đảm an toàn.");

        var current = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.1.0";
        var latest = tag.TrimStart('v', 'V');
        if (!Version.TryParse(latest, out var latestVersion))
            throw new InvalidOperationException($"Tag phiên bản GitHub không hợp lệ: {tag}");

        var currentVersion = Version.TryParse(current, out var parsedCurrent)
            ? parsedCurrent
            : new Version(0, 0, 0);
        var available = latestVersion > currentVersion;

        var notes = root.TryGetProperty("body", out var body)
            ? body.GetString() ?? "Bản cập nhật Windows Toolkit mới nhất."
            : "Bản cập nhật Windows Toolkit mới nhất.";

        return new UpdateCheckResult(current, latest, available, executableUrl, digest.ToLowerInvariant(), notes);
    }

    public async Task<string> DownloadAndVerifyAsync(UpdateCheckResult update, IProgress<string>? progress = null)
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WindowsToolkit", "Updates");
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, "WindowsToolkit.new.exe");
        using var response = await Http.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        await using (var input = await response.Content.ReadAsStreamAsync())
        await using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
        {
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await input.ReadAsync(buffer)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read));
                total += read;
                if (response.Content.Headers.ContentLength is long length && length > 0)
                    progress?.Report($"Downloading update... {total * 100 / length}%");
            }
        }
        await using var verifyStream = File.OpenRead(target);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(verifyStream)).ToLowerInvariant();
        if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(hash), Convert.FromHexString(update.Sha256)))
        {
            File.Delete(target);
            throw new InvalidOperationException("SHA-256 verification failed. The downloaded file was deleted.");
        }
        return target;
    }

    public void LaunchInstaller(string downloadedFile)
    {
        var currentExe = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot determine the running EXE path.");
        if (!File.Exists(currentExe)) throw new FileNotFoundException("The currently running Windows Toolkit executable was not found.", currentExe);
        if (!File.Exists(downloadedFile)) throw new FileNotFoundException("The verified update file was not found.", downloadedFile);

        // Keep the helper outside the application folder so it can still run when the
        // application folder is protected by Windows permissions.
        var updateFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WindowsToolkit", "Updates");
        Directory.CreateDirectory(updateFolder);
        var script = Path.Combine(updateFolder, "WindowsToolkit-update.ps1");

        var scriptText = @"
param(
    [Parameter(Mandatory=$true)][string]$CurrentPath,
    [Parameter(Mandatory=$true)][string]$NewPath,
    [Parameter(Mandatory=$true)][int]$ProcessId
)
$ErrorActionPreference = 'Stop'
function Write-UpdateLog([string]$Message) { }
$backupPath = $CurrentPath + '.backup'
$tempPath = $CurrentPath + '.update.tmp'
try {
    Write-UpdateLog ('Updater started. Waiting for process ' + $ProcessId + ' to exit.')
    $waitUntil = (Get-Date).AddSeconds(120)
    while ((Get-Process -Id $ProcessId -ErrorAction SilentlyContinue) -and (Get-Date) -lt $waitUntil) {
        Start-Sleep -Milliseconds 500
    }
    if (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue) { throw 'Timed out waiting for the application to close.' }
    Write-UpdateLog 'Application process exited; continuing with replacement.'
    if (-not (Test-Path -LiteralPath $NewPath -PathType Leaf)) { throw 'Downloaded update file is missing.' }
    if (-not (Test-Path -LiteralPath $CurrentPath -PathType Leaf)) { throw 'Current application file is missing.' }

    Copy-Item -LiteralPath $CurrentPath -Destination $backupPath -Force
    $replaced = $false
    for ($attempt = 1; $attempt -le 30; $attempt++) {
        try {
            Copy-Item -LiteralPath $NewPath -Destination $tempPath -Force
            try {
                [System.IO.File]::Replace($tempPath, $CurrentPath, $null, $true)
            } catch {
                Write-UpdateLog ('Atomic replace unavailable; trying move replacement: ' + $_.Exception.Message)
                Move-Item -LiteralPath $tempPath -Destination $CurrentPath -Force
            }
            $replaced = Test-Path -LiteralPath $CurrentPath -PathType Leaf
            break
        } catch {
            Write-UpdateLog ('Replace attempt ' + $attempt + ' failed: ' + $_.Exception.Message)
            Remove-Item -LiteralPath $tempPath -Force -ErrorAction SilentlyContinue
            Start-Sleep -Seconds 1
        }
    }
    if (-not $replaced) { throw 'Could not replace the application after 30 attempts. The previous version will be restored.' }

    $workingDirectory = Split-Path -Parent $CurrentPath
    Write-UpdateLog ('Starting updated application from ' + $CurrentPath)
    $newProcess = Start-Process -FilePath $CurrentPath -WorkingDirectory $workingDirectory -PassThru -ErrorAction Stop
    Start-Sleep -Seconds 8
    $newProcess.Refresh()
    if ($newProcess.HasExited) { throw ('Updated application exited during startup with code ' + $newProcess.ExitCode) }

    Write-UpdateLog ('Update succeeded. New process ID: ' + $newProcess.Id)
    Remove-Item -LiteralPath $NewPath -Force -ErrorAction SilentlyContinue
    # Giữ bản sao lưu để có thể khôi phục phiên bản trước nếu cần.
    Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
} catch {
    Write-UpdateLog ('UPDATE FAILED: ' + $_.Exception.Message)
    Remove-Item -LiteralPath $tempPath -Force -ErrorAction SilentlyContinue
    if (Test-Path -LiteralPath $backupPath) {
        try {
            Copy-Item -LiteralPath $backupPath -Destination $CurrentPath -Force
            Write-UpdateLog 'Previous executable restored.'
        } catch {
            Write-UpdateLog ('CRITICAL: could not restore backup: ' + $_.Exception.Message)
        }
    }
    if (Test-Path -LiteralPath $CurrentPath) {
        try { Start-Process -FilePath $CurrentPath; Write-UpdateLog 'Restarted previous application.' }
        catch { Write-UpdateLog ('Could not restart application: ' + $_.Exception.Message) }
    }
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

        var helper = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the update helper. The current application will remain open.");
        helper.Dispose();
    }
}

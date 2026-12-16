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
        client.DefaultRequestHeaders.UserAgent.ParseAdd("WindowsToolkit-Updater/1.0");
        client.Timeout = TimeSpan.FromMinutes(15);
        return client;
    }

    public async Task<UpdateCheckResult> CheckAsync()
    {
        using var response = await Http.GetAsync(ReleaseApi);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        var tag = root.GetProperty("tag_name").GetString() ?? throw new InvalidOperationException("GitHub release has no tag.");
        var asset = root.GetProperty("assets").EnumerateArray()
            .FirstOrDefault(a => string.Equals(a.GetProperty("name").GetString(), "WindowsToolkit.exe", StringComparison.OrdinalIgnoreCase));
        if (asset.ValueKind == JsonValueKind.Undefined) throw new InvalidOperationException("The latest GitHub Release does not contain WindowsToolkit.exe.");
        var url = asset.GetProperty("browser_download_url").GetString() ?? throw new InvalidOperationException("Download URL is missing.");
        var digest = asset.TryGetProperty("digest", out var d) ? d.GetString() : null;
        if (string.IsNullOrWhiteSpace(digest) || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("GitHub Release does not provide a SHA-256 digest. Update was not offered for safety.");
        var current = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.1.0";
        var latest = tag.TrimStart('v', 'V');
        var available = Version.TryParse(latest, out var latestVersion) &&
                        Version.TryParse(current, out var currentVersion) && latestVersion > currentVersion;
        var notes = root.TryGetProperty("body", out var body) ? body.GetString() ?? "No release notes." : "No release notes.";
        return new UpdateCheckResult(current, latest, available, url, digest["sha256:".Length..], notes);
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
        var log = Path.Combine(updateFolder, "update.log");

        var scriptText = @"
param(
    [Parameter(Mandatory=$true)][string]$CurrentPath,
    [Parameter(Mandatory=$true)][string]$NewPath,
    [Parameter(Mandatory=$true)][int]$ProcessId,
    [Parameter(Mandatory=$true)][string]$LogPath
)
$ErrorActionPreference = 'Stop'
function Write-UpdateLog([string]$Message) {
    Add-Content -LiteralPath $LogPath -Value ('[' + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + '] ' + $Message)
}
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
    # Keep the backup until a later successful update; it is a recovery copy.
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
        psi.ArgumentList.Add("-LogPath");
        psi.ArgumentList.Add(log);

        var helper = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the update helper. The current application will remain open.");
        helper.Dispose();
    }
}

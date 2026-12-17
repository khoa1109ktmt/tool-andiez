using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Xml.Linq;

namespace WindowsToolkit;

public sealed record UpdateCheckResult(string CurrentVersion, string LatestVersion, bool IsAvailable, string DownloadUrl, string Sha256, string ReleaseNotes);

public sealed class UpdateService
{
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
        // Prefer the human-readable latest-release redirect, then fall back to the
        // public Releases API and Atom feed. This avoids a hard dependency on one
        // GitHub endpoint (some networks/runners return 404 for /releases/latest).
        var (tag, releaseNotes) = await ResolveLatestReleaseAsync();
        var latest = tag.TrimStart('v', 'V');
        if (!Version.TryParse(latest, out var latestVersion))
            throw new InvalidOperationException($"Tag phiên bản GitHub không hợp lệ: {tag}");

        // Pin both assets to the exact tag discovered above so the EXE and checksum
        // can never come from different releases during a rollout.
        var encodedTag = Uri.EscapeDataString(tag);
        var checksumUrl = $"https://github.com/khoa1109ktmt/tool-andiez/releases/download/{encodedTag}/WindowsToolkit.sha256";
        var executableUrl = $"https://github.com/khoa1109ktmt/tool-andiez/releases/download/{encodedTag}/WindowsToolkit.exe";

        using var checksumResponse = await Http.GetAsync(checksumUrl, HttpCompletionOption.ResponseHeadersRead);
        if (!checksumResponse.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Không tải được mã kiểm tra bản cập nhật (HTTP {(int)checksumResponse.StatusCode} - {checksumResponse.StatusCode}).",
                null,
                checksumResponse.StatusCode);
        }

        var digest = (await checksumResponse.Content.ReadAsStringAsync()).Trim();
        if (digest.Length != 64 || !digest.All(Uri.IsHexDigit))
            throw new InvalidOperationException("Tệp SHA-256 của bản phát hành không hợp lệ. Đã hủy cập nhật để bảo đảm an toàn.");

        var current = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.1.0";
        var currentVersion = Version.TryParse(current, out var parsedCurrent)
            ? parsedCurrent
            : new Version(0, 0, 0);
        var available = latestVersion > currentVersion;

        return new UpdateCheckResult(current, latest, available, executableUrl, digest.ToLowerInvariant(),
            string.IsNullOrWhiteSpace(releaseNotes) ? "Bản cập nhật Windows Toolkit mới nhất." : releaseNotes);
    }

    private static async Task<(string Tag, string Notes)> ResolveLatestReleaseAsync()
    {
        const string repository = "khoa1109ktmt/tool-andiez";
        string? pageError = null;

        try
        {
            var pageUri = new Uri($"https://github.com/{repository}/releases/latest");
            using var pageResponse = await Http.GetAsync(pageUri, HttpCompletionOption.ResponseHeadersRead);
            if (pageResponse.IsSuccessStatusCode)
            {
                var finalUri = pageResponse.RequestMessage?.RequestUri ?? pageUri;
                var segments = finalUri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length >= 2 &&
                    string.Equals(segments[^2], "tag", StringComparison.OrdinalIgnoreCase))
                    return (System.Uri.UnescapeDataString(segments[^1]), string.Empty);

                pageError = $"GitHub Releases redirected to an unexpected URL: {finalUri}";
            }
            else
            {
                pageError = $"Releases page returned HTTP {(int)pageResponse.StatusCode}";
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            pageError = ex.Message;
        }

        // The REST endpoint is a fallback, not the only source: it can be rate
        // limited for anonymous clients, so the Atom feed is tried as a final route.
        try
        {
            var apiUrl = $"https://api.github.com/repos/{repository}/releases/latest";
            using var apiResponse = await Http.GetAsync(apiUrl, HttpCompletionOption.ResponseHeadersRead);
            if (apiResponse.IsSuccessStatusCode)
            {
                using var document = System.Text.Json.JsonDocument.Parse(
                    await apiResponse.Content.ReadAsStringAsync());
                var root = document.RootElement;
                var tag = root.TryGetProperty("tag_name", out var tagElement)
                    ? tagElement.GetString()
                    : null;
                var notes = root.TryGetProperty("body", out var bodyElement)
                    ? bodyElement.GetString() ?? string.Empty
                    : string.Empty;
                if (!string.IsNullOrWhiteSpace(tag))
                    return (tag, notes);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            pageError += $"; API fallback: {ex.Message}";
        }

        try
        {
            var feedUrl = $"https://github.com/{repository}/releases.atom";
            using var feedResponse = await Http.GetAsync(feedUrl, HttpCompletionOption.ResponseHeadersRead);
            if (feedResponse.IsSuccessStatusCode)
            {
                var feed = System.Xml.Linq.XDocument.Parse(await feedResponse.Content.ReadAsStringAsync());
                XNamespace atom = "http://www.w3.org/2005/Atom";
                var entry = feed.Root?.Element(atom + "entry");
                var href = entry?.Elements(atom + "link")
                    .Select(link => (string?)link.Attribute("href"))
                    .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value) &&
                        value.Contains("/releases/tag/", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(href))
                {
                    if (!System.Uri.TryCreate(href, System.UriKind.Absolute, out var feedUri))
                        throw new InvalidOperationException("GitHub Releases Atom feed returned an invalid tag URL.");
                    var segments = feedUri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                    if (segments.Length >= 2)
                        return (Uri.UnescapeDataString(segments[^1]), entry?.Element(atom + "content")?.Value ?? string.Empty);
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException)
        {
            pageError += $"; Atom fallback: {ex.Message}";
        }

        throw new HttpRequestException(
            $"Không thể xác định bản phát hành Windows Toolkit mới nhất. Trang Releases: {pageError ?? "không phản hồi"}. Hãy thử lại sau.");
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

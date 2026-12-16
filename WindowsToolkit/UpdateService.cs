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
        var script = Path.Combine(Path.GetDirectoryName(currentExe)!, "WindowsToolkit-update.ps1");
        var current = currentExe.Replace("'", "''");
        var downloaded = downloadedFile.Replace("'", "''");
        var scriptText = $@"
$ErrorActionPreference = 'Stop'
Start-Sleep -Seconds 2
$currentPath = '{current}'
$newPath = '{downloaded}'
$backupPath = $currentPath + '.backup'
try {{
    Copy-Item -LiteralPath $currentPath -Destination $backupPath -Force
    Copy-Item -LiteralPath $newPath -Destination $currentPath -Force
    Start-Process -FilePath $currentPath
    Remove-Item -LiteralPath $newPath -Force -ErrorAction SilentlyContinue
}} catch {{
    if (Test-Path -LiteralPath $backupPath) {{ Copy-Item -LiteralPath $backupPath -Destination $currentPath -Force }}
    Start-Process -FilePath $currentPath
    throw
}}
";
        File.WriteAllText(script, scriptText);
        var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{script}\"")
        { UseShellExecute = false, CreateNoWindow = true };
        _ = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the update helper.");
    }
}

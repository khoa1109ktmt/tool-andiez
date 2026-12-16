using Microsoft.Win32;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WindowsToolkit;

public sealed record AuthProgress(int Percent, string Message);

public sealed class AuthService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("WindowsToolkit.Auth.v2.HWID");
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly string _configPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WindowsToolkit", "authsettings.json");
    private readonly string _sessionPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WindowsToolkit", "session.dat");

    private AuthConfiguration? _configuration;
    public AuthProfile? CurrentProfile { get; private set; }
    public string ConfigurationPath => _configPath;

    public bool IsConfigured
    {
        get { try { _ = GetConfiguration(); return true; } catch { return false; } }
    }

    private AuthConfiguration GetConfiguration()
    {
        if (!File.Exists(_configPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_configPath)!);
            var template = new AuthConfiguration
            {
                ProjectUrl = "https://YOUR-PROJECT.supabase.co",
                PublishableKey = "YOUR_SUPABASE_PUBLISHABLE_OR_ANON_KEY"
            };
            File.WriteAllText(_configPath, JsonSerializer.Serialize(template, new JsonSerializerOptions { WriteIndented = true }));
        }

        _configuration ??= JsonSerializer.Deserialize<AuthConfiguration>(File.ReadAllText(_configPath), JsonOptions)
            ?? throw new InvalidOperationException("Không đọc được cấu hình Supabase.");

        if (!Uri.TryCreate(_configuration.ProjectUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            uri.Host.Contains("YOUR-PROJECT", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(_configuration.PublishableKey) ||
            _configuration.PublishableKey.Contains("YOUR_SUPABASE", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Windows Toolkit chưa được cấu hình máy chủ đăng nhập. Hãy điền Project URL và Publishable/anon key trong file:\r\n" + _configPath);
        }

        _configuration.ProjectUrl = uri.ToString().TrimEnd('/');
        return _configuration;
    }

    public async Task<AuthProfile?> TryRestoreSessionAsync(IProgress<AuthProgress>? progress = null)
    {
        if (!File.Exists(_sessionPath)) return null;

        try
        {
            progress?.Report(new AuthProgress(10, "Đang kiểm tra thiết bị đã ghi nhớ..."));
            var encrypted = await File.ReadAllBytesAsync(_sessionPath);
            var clear = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
            var saved = JsonSerializer.Deserialize<SavedSession>(clear, JsonOptions);
            if (saved is null || string.IsNullOrWhiteSpace(saved.DeviceFingerprint) ||
                !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(saved.DeviceFingerprint),
                    Encoding.UTF8.GetBytes(GetDeviceFingerprint())) ||
                string.IsNullOrWhiteSpace(saved.Token?.RefreshToken))
            {
                ClearSavedSession();
                return null;
            }

            progress?.Report(new AuthProgress(35, "Thiết bị hợp lệ. Đang làm mới phiên đăng nhập..."));
            var refreshed = await SendAuthAsync<AuthTokenResponse>(
                "/auth/v1/token?grant_type=refresh_token",
                new { refresh_token = saved.Token.RefreshToken });

            progress?.Report(new AuthProgress(75, "Đang tải thông tin tài khoản..."));
            CurrentProfile = await GetCurrentProfileAsync(refreshed);
            SaveSession(refreshed);
            progress?.Report(new AuthProgress(100, "Đăng nhập tự động thành công."));
            return CurrentProfile;
        }
        catch (AuthApiException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
        {
            ClearSavedSession();
            CurrentProfile = null;
            return null;
        }
        catch (CryptographicException)
        {
            ClearSavedSession();
            CurrentProfile = null;
            return null;
        }
        catch (JsonException)
        {
            ClearSavedSession();
            CurrentProfile = null;
            return null;
        }
    }

    public async Task<AuthProfile> SignInAsync(
        string email, string password, bool rememberDevice, IProgress<AuthProgress>? progress = null)
    {
        progress?.Report(new AuthProgress(12, "Đang kết nối máy chủ bảo mật..."));
        var token = await SendAuthAsync<AuthTokenResponse>(
            "/auth/v1/token?grant_type=password",
            new { email = email.Trim(), password });

        if (string.IsNullOrWhiteSpace(token.AccessToken) || token.User?.Id is null)
            throw new InvalidOperationException("Máy chủ không trả về phiên đăng nhập hợp lệ.");

        progress?.Report(new AuthProgress(55, "Đăng nhập thành công. Đang tải hồ sơ tài khoản..."));
        try
        {
            CurrentProfile = await GetCurrentProfileAsync(token);
            progress?.Report(new AuthProgress(82, "Đang bảo vệ phiên đăng nhập trên thiết bị..."));
            if (rememberDevice) SaveSession(token);
            else ClearSavedSession();
            progress?.Report(new AuthProgress(100, "Hoàn tất. Đang mở Windows Toolkit..."));
            return CurrentProfile;
        }
        catch
        {
            ClearSavedSession();
            throw;
        }
    }

    public async Task<bool> SignUpAsync(
        string displayName, string email, string password, bool rememberDevice, IProgress<AuthProgress>? progress = null)
    {
        progress?.Report(new AuthProgress(15, "Đang tạo tài khoản..."));
        var response = await SendAuthAsync<AuthTokenResponse>(
            "/auth/v1/signup",
            new
            {
                email = email.Trim(),
                password,
                data = new { display_name = displayName.Trim() }
            });

        if (string.IsNullOrWhiteSpace(response.AccessToken) || response.User?.Id is null)
            return false;

        progress?.Report(new AuthProgress(65, "Đang tải hồ sơ tài khoản..."));
        try
        {
            CurrentProfile = await GetCurrentProfileAsync(response);
            if (rememberDevice) SaveSession(response);
            else ClearSavedSession();
            progress?.Report(new AuthProgress(100, "Tạo tài khoản hoàn tất."));
            return true;
        }
        catch
        {
            ClearSavedSession();
            throw;
        }
    }

    public async Task SendPasswordResetAsync(string email)
    {
        var config = GetConfiguration();
        using var request = new HttpRequestMessage(HttpMethod.Post, config.ProjectUrl + "/auth/v1/recover")
        {
            Content = JsonContent.Create(new { email = email.Trim() })
        };
        request.Headers.TryAddWithoutValidation("apikey", config.PublishableKey);
        using var response = await Http.SendAsync(request);
        await EnsureSuccessAsync(response);
    }

    public async Task SignOutAsync()
    {
        try
        {
            var session = ReadSavedSession();
            if (session is not null && !string.IsNullOrWhiteSpace(session.AccessToken))
            {
                var config = GetConfiguration();
                using var request = new HttpRequestMessage(HttpMethod.Post, config.ProjectUrl + "/auth/v1/logout");
                request.Headers.TryAddWithoutValidation("apikey", config.PublishableKey);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
                using var response = await Http.SendAsync(request);
            }
        }
        catch { }
        ClearSavedSession();
        CurrentProfile = null;
    }

    private async Task<AuthProfile> GetCurrentProfileAsync(AuthTokenResponse token)
    {
        var config = GetConfiguration();
        var userId = token.User?.Id ?? throw new InvalidOperationException("Không xác định được tài khoản đăng nhập.");
        var url = config.ProjectUrl + "/rest/v1/profiles?select=id,email,display_name,role,status&id=eq." + Uri.EscapeDataString(userId);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("apikey", config.PublishableKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
        using var response = await Http.SendAsync(request);
        await EnsureSuccessAsync(response);
        var json = await response.Content.ReadAsStringAsync();
        var profiles = JsonSerializer.Deserialize<List<AuthProfile>>(json, JsonOptions) ?? [];
        if (profiles.Count == 0)
            throw new InvalidOperationException("Tài khoản chưa được kích hoạt, đã bị khóa hoặc database chưa được cài đặt đúng. Vui lòng liên hệ quản trị viên.");
        var profile = profiles[0];
        if (!string.Equals(profile.Status, "active", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Tài khoản đã bị khóa. Vui lòng liên hệ quản trị viên.");
        return profile;
    }

    private async Task<T> SendAuthAsync<T>(string path, object body)
    {
        var config = GetConfiguration();
        using var request = new HttpRequestMessage(HttpMethod.Post, config.ProjectUrl + path)
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.TryAddWithoutValidation("apikey", config.PublishableKey);
        using var response = await Http.SendAsync(request);
        await EnsureSuccessAsync(response);
        var payload = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<T>(payload, JsonOptions)
            ?? throw new InvalidOperationException("Máy chủ xác thực trả về dữ liệu không hợp lệ.");
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        var body = await response.Content.ReadAsStringAsync();
        string message = body;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("msg", out var msg)) message = msg.GetString() ?? body;
            else if (doc.RootElement.TryGetProperty("message", out var text)) message = text.GetString() ?? body;
            else if (doc.RootElement.TryGetProperty("error_description", out var description)) message = description.GetString() ?? body;
        }
        catch { }
        throw new AuthApiException(response.StatusCode, "Xác thực thất bại: " + message);
    }

    private AuthTokenResponse? ReadSavedSession()
    {
        if (!File.Exists(_sessionPath)) return null;
        var encrypted = File.ReadAllBytes(_sessionPath);
        var clear = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
        var saved = JsonSerializer.Deserialize<SavedSession>(clear, JsonOptions);
        if (saved is null || saved.DeviceFingerprint != GetDeviceFingerprint()) return null;
        return saved.Token;
    }

    private void SaveSession(AuthTokenResponse session)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_sessionPath)!);
        var envelope = new SavedSession
        {
            DeviceFingerprint = GetDeviceFingerprint(),
            Token = session
        };
        var clear = JsonSerializer.SerializeToUtf8Bytes(envelope);
        var encrypted = ProtectedData.Protect(clear, Entropy, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(_sessionPath, encrypted);
    }

    private static string GetDeviceFingerprint()
    {
        // Windows MachineGuid is read locally and only its SHA-256 hash is stored.
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
        var machineGuid = key?.GetValue("MachineGuid")?.ToString();
        if (string.IsNullOrWhiteSpace(machineGuid))
            throw new InvalidOperationException("Không thể đọc mã nhận diện thiết bị Windows (MachineGuid).");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("WindowsToolkit|" + machineGuid)));
    }

    private void ClearSavedSession()
    {
        try { if (File.Exists(_sessionPath)) File.Delete(_sessionPath); } catch { }
    }

    private sealed class SavedSession
    {
        [JsonPropertyName("device_fingerprint")] public string DeviceFingerprint { get; set; } = "";
        [JsonPropertyName("token")] public AuthTokenResponse? Token { get; set; }
    }

    private sealed class AuthConfiguration
    {
        [JsonPropertyName("projectUrl")] public string ProjectUrl { get; set; } = "";
        [JsonPropertyName("publishableKey")] public string PublishableKey { get; set; } = "";
    }

    private sealed class AuthTokenResponse
    {
        [JsonPropertyName("access_token")] public string AccessToken { get; set; } = "";
        [JsonPropertyName("refresh_token")] public string RefreshToken { get; set; } = "";
        [JsonPropertyName("user")] public AuthUser? User { get; set; }
    }

    private sealed class AuthUser
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
    }

    public sealed class AuthProfile
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("email")] public string Email { get; set; } = "";
        [JsonPropertyName("display_name")] public string DisplayName { get; set; } = "";
        [JsonPropertyName("role")] public string Role { get; set; } = "user";
        [JsonPropertyName("status")] public string Status { get; set; } = "active";
    }

    private sealed class AuthApiException(HttpStatusCode statusCode, string message) : Exception(message)
    {
        public HttpStatusCode StatusCode { get; } = statusCode;
    }
}
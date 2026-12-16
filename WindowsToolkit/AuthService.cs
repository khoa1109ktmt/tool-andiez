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

public sealed class AuthService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("WindowsToolkit.Auth.v1");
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
        get
        {
            try { _ = GetConfiguration(); return true; }
            catch { return false; }
        }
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

    public async Task<AuthProfile?> TryRestoreSessionAsync()
    {
        if (!File.Exists(_sessionPath)) return null;

        try
        {
            var encrypted = await File.ReadAllBytesAsync(_sessionPath);
            var clear = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
            var oldSession = JsonSerializer.Deserialize<AuthTokenResponse>(clear, JsonOptions);
            if (oldSession is null || string.IsNullOrWhiteSpace(oldSession.RefreshToken))
            {
                ClearSavedSession();
                return null;
            }

            var refreshed = await SendAuthAsync<AuthTokenResponse>(
                "/auth/v1/token?grant_type=refresh_token",
                new { refresh_token = oldSession.RefreshToken });

            SaveSession(refreshed);
            CurrentProfile = await GetCurrentProfileAsync(refreshed);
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
    }

    public async Task<AuthProfile> SignInAsync(string email, string password)
    {
        var token = await SendAuthAsync<AuthTokenResponse>(
            "/auth/v1/token?grant_type=password",
            new { email = email.Trim(), password });

        if (string.IsNullOrWhiteSpace(token.AccessToken) || token.User?.Id is null)
            throw new InvalidOperationException("Máy chủ không trả về phiên đăng nhập hợp lệ.");

        SaveSession(token);
        try
        {
            CurrentProfile = await GetCurrentProfileAsync(token);
            return CurrentProfile;
        }
        catch
        {
            ClearSavedSession();
            throw;
        }
    }

    public async Task<bool> SignUpAsync(string displayName, string email, string password)
    {
        var response = await SendAuthAsync<AuthTokenResponse>(
            "/auth/v1/signup",
            new
            {
                email = email.Trim(),
                password,
                data = new { display_name = displayName.Trim() }
            });

        if (string.IsNullOrWhiteSpace(response.AccessToken) || response.User?.Id is null)
            return false; // Supabase email confirmation is enabled.

        SaveSession(response);
        try
        {
            CurrentProfile = await GetCurrentProfileAsync(response);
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
        catch { /* Local sign-out must still complete if the server is unreachable. */ }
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
        return JsonSerializer.Deserialize<AuthTokenResponse>(clear, JsonOptions);
    }

    private void SaveSession(AuthTokenResponse session)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_sessionPath)!);
        var clear = JsonSerializer.SerializeToUtf8Bytes(session);
        var encrypted = ProtectedData.Protect(clear, Entropy, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(_sessionPath, encrypted);
    }

    private void ClearSavedSession()
    {
        try { if (File.Exists(_sessionPath)) File.Delete(_sessionPath); } catch { }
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
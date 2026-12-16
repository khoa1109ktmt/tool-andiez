using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Principal;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using System.Text.RegularExpressions;
using System.Globalization;
using System.Windows.Threading;
using System.Windows.Media.Animation;

namespace WindowsToolkit;

public partial class MainWindow : Window
{
    private readonly AuthService _auth;
    private readonly ToolkitService _tools = new();
    private readonly UpdateService _updater = new();
    private readonly DispatcherTimer _metricsTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private bool _metricsRefreshing;
    private List<ToolkitService.CrackLicenseKeyCandidate> _pendingCrackCandidates = new();
    private DateTime _lastDiskSnapshotAt = DateTime.MinValue;
    private sealed record CpuProcessOption(string Label, int Id);
    private (bool HealthAvailable, double Health, string ValueText, string Detail, string Label) _cachedDiskSnapshot = (false, double.NaN, "N/A", "Reading disk...", "SSD");

    public MainWindow(AuthService auth, AuthService.AuthProfile profile)
    {
        _auth = auth;
        InitializeComponent();
        VersionText.Text = $"Version {Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.1.0"}";
        CreateDesktopShortcutIfMissing();
        AdminLabel.Text = profile.Email + " • " + profile.Role.ToUpperInvariant();
        try
        {
            ShowDashboard();
            NavButton_PreviewMouseLeftButtonDown(DashboardNavButton, null!);
        }
        catch (Exception ex)
        {
            App.WriteLog("Dashboard initialization failed; safe mode enabled", ex);
            SetPage("Dashboard & RAM", "Live system overview • RAM, CPU and NVIDIA GPU telemetry.", "Some startup metrics are unavailable. The app remains open; see the startup log for details.");
            ShowOutput("Dashboard initialization warning. Windows Toolkit is running in safe mode.\r\n" + ex.Message);
        }
        _metricsTimer.Tick += async (_, _) => await RefreshLiveMetricsAsync();
        Loaded += async (_, _) => { await RefreshLiveMetricsAsync(); _metricsTimer.Start(); await CheckUpdatesQuietlyAsync(); ShowPendingUpdateNotice(); };
        ContentRendered += (_, _) => { };
        Closed += (_, _) => _metricsTimer.Stop();
    }

    private async void Logout_Click(object sender, RoutedEventArgs e)
    {
        LogoutButton.IsEnabled = false;
        await _auth.SignOutAsync();
        Application.Current.Shutdown();
    }

    private static void CreateDesktopShortcutIfMissing()
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var shortcutPath = Path.Combine(desktop, "Windows Toolkit.lnk");
            if (File.Exists(shortcutPath)) return;
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return;
            object? shellObject = Activator.CreateInstance(shellType);
            if (shellObject is null) return;
            try
            {
                dynamic shell = shellObject;
                dynamic shortcut = shell.CreateShortcut(shortcutPath);
                shortcut.TargetPath = exePath;
                shortcut.WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;
                shortcut.Description = "Windows Toolkit - Design by Andiez";
                shortcut.IconLocation = exePath + ",0";
                shortcut.Save();
            }
            finally
            {
                if (System.Runtime.InteropServices.Marshal.IsComObject(shellObject))
                    System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shellObject);
            }
        }
        catch { }
    }

    private void NavButton_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not Button selected) return;

        // Keep exactly one menu highlighted so the current page is obvious.
        foreach (var button in FindVisualChildren<Button>(this).Where(b => Equals(b.Style, FindResource("NavButton"))))
        {
            button.Tag = "Normal";
            button.ClearValue(Control.BackgroundProperty);
            button.ClearValue(Control.ForegroundProperty);
            button.ClearValue(Control.BorderBrushProperty);
        }

        selected.Tag = "Active";
        selected.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 158, 11));
        selected.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(23, 32, 51));
        selected.BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(253, 186, 116));
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var descendant in FindVisualChildren<T>(child)) yield return descendant;
        }
    }

    private static bool IsAdministrator() => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    private static string FormatMenuTitle(string label) => Regex.Replace(label, @"\b[a-z]", m => m.Value.ToUpperInvariant());

    private void SetPage(string title, string description, string hint, bool grid = false)
    {
        PageTitle.Text = FormatMenuTitle(title); PageDescription.Text = description; ActionHint.Text = hint;

        // Short, subtle page transition so navigation feels responsive without delaying the click.
        ContentCard.BeginAnimation(UIElement.OpacityProperty, null);
        ContentCard.RenderTransform.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, null);
        ContentCard.Opacity = 0.72;
        ((System.Windows.Media.TranslateTransform)ContentCard.RenderTransform).Y = 7;
        ContentCard.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.72, 1.0, TimeSpan.FromMilliseconds(190))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
        ContentCard.RenderTransform.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(7, 0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });

        DashboardMeters.Visibility = Visibility.Collapsed; MiniMetricsPanel.Visibility = Visibility.Visible; CpuControlsPanel.Visibility = Visibility.Collapsed;
        ActionPanel.Children.Clear(); ProgressPanel.Visibility = Visibility.Collapsed; CrackUninstallPanel.Visibility = Visibility.Collapsed; ProcessGrid.Visibility = grid ? Visibility.Visible : Visibility.Collapsed;
        OutputBox.Visibility = grid ? Visibility.Collapsed : Visibility.Visible; OutputBox.Clear();
    }
    private void AddAction(string label, Action action, bool warning = false, bool compact = false)
    {
        var b = new Button
        {
            Content = label,
            MinWidth = compact ? 145 : 175,
            MinHeight = compact ? 34 : 42,
            Padding = compact ? new Thickness(9, 6, 9, 6) : new Thickness(14, 10, 14, 10),
            Margin = compact ? new Thickness(0, 0, 7, 6) : new Thickness(0, 0, 7, 9),
            FontSize = compact ? 11 : 13,
            Background = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString("#26364B")!,
            Foreground = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString("#F1F5F9")!,
            BorderBrush = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString("#3A506B")!
        };
        b.Click += (_, _) => { try { action(); } catch (Exception ex) { ShowOutput("ĐÃ XẢY RA LỖI: " + ex.Message); } };
        ActionPanel.Children.Add(b);
    }
    private void ShowOutput(string value) { OutputBox.Visibility = Visibility.Visible; ProcessGrid.Visibility = Visibility.Collapsed; OutputBox.Text = value; StatusText.Text = "Hoàn tất • " + DateTime.Now.ToString("HH:mm:ss"); }
    private void AddAsyncAction(string label, Func<IProgress<string>, Task<string>> action, bool warning = false)
    {
        var b = new Button { Content = FormatMenuTitle(label), MinWidth = 210, Background = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString("#26364B")!, Foreground = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString("#F1F5F9")!, BorderBrush = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString("#3A506B")! };
        b.Click += async (_, _) =>
        {
            b.IsEnabled = false;
            try
            {
                OutputBox.Visibility = Visibility.Visible;
                ProcessGrid.Visibility = Visibility.Collapsed;
                OutputBox.Text = "Đang xử lý, vui lòng chờ...";
                ProgressPanel.Visibility = Visibility.Visible;
                OperationProgress.Value = 0; ProgressPercent.Text = "0%"; ProgressLabel.Text = "Đang chuẩn bị...";
                var progress = new Progress<string>(message =>
                {
                    var match = Regex.Match(message, @"^(\d{1,3})\|(.*)$");
                    if (match.Success && int.TryParse(match.Groups[1].Value, out var percent))
                    {
                        percent = Math.Clamp(percent, 0, 100);
                        OperationProgress.Value = percent; ProgressPercent.Text = $"{percent}%";
                        ProgressLabel.Text = match.Groups[2].Value; StatusText.Text = $"{percent}% • {match.Groups[2].Value}";
                        ActionHint.Text = match.Groups[2].Value;
                    }
                    else { ProgressLabel.Text = message; StatusText.Text = message; ActionHint.Text = message; }
                });
                var result = await action(progress);
                OperationProgress.Value = 100; ProgressPercent.Text = "100%";
                ShowOutput(result);
            }
            catch (Exception ex)
            {
                ShowOutput("THAO TÁC KHÔNG THÀNH CÔNG\r\n" + ex.Message + "\r\n\r\nNếu thao tác cần quyền quản trị, hãy mở Windows Toolkit bằng Run as administrator rồi thử lại.");
            }
            finally { b.IsEnabled = true; }
        };
        ActionPanel.Children.Add(b);
    }
    private void ShowDashboard()
    {
        SetPage("Dashboard", "Live system overview • RAM, CPU, GPU and SSD health.", "Click one of the four gauges to run its dedicated check or maintenance task. RAM asks before closing apps; CPU/GPU are diagnostic checks; SSD uses Windows media-aware drive optimization.");
        DashboardMeters.Visibility = Visibility.Visible;
        MiniMetricsPanel.Visibility = Visibility.Collapsed;
        ActionPanel.Children.Clear();
        ProcessGrid.Visibility = Visibility.Collapsed;
        RefreshDashboard();
    }

    private void RamGauge_Click(object sender, RoutedEventArgs e)
    {
        ActionHint.Text = "RAM optimization: review eligible apps and confirm each app before it is closed.";
        try { OptimizeRam(); }
        catch (Exception ex) { ShowOutput("RAM OPTIMIZATION FAILED\r\n" + ex.Message); }
    }

    private void CpuGauge_Click(object sender, RoutedEventArgs e)
    {
        ActionHint.Text = "CPU safe check: collecting CPU and process diagnostics. No processes are force-stopped.";
        try { ShowOutput(_tools.GetCpuReport()); }
        catch (Exception ex) { ShowOutput("CPU CHECK FAILED\r\n" + ex.Message); }
    }

    private void GpuGauge_Click(object sender, RoutedEventArgs e)
    {
        ActionHint.Text = "GPU diagnostics: reading NVIDIA driver telemetry. No driver settings are changed.";
        try
        {
            var gpu = ReadNvidiaTelemetry();
            var report = new System.Text.StringBuilder("GPU DIAGNOSTICS • " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\r\n");
            if (gpu.Available)
            {
                report.AppendLine("Telemetry source: NVIDIA nvidia-smi");
                report.AppendLine($"GPU load: {gpu.Usage:0}%");
                report.AppendLine($"Temperature: {gpu.Temperature:0} °C");
                report.AppendLine($"VRAM: {gpu.MemoryUsed:0} MB / {gpu.MemoryTotal:0} MB");
                report.AppendLine("Result: NVIDIA telemetry is available.");
            }
            else
            {
                report.AppendLine("NVIDIA telemetry is unavailable.");
                report.AppendLine("Check that an NVIDIA GPU and a compatible driver are installed.");
                report.AppendLine("No GPU value has been estimated and no settings were changed.");
            }
            ShowOutput(report.ToString());
            RefreshDashboard();
        }
        catch (Exception ex) { ShowOutput("GPU CHECK FAILED\r\n" + ex.Message); }
    }

    private async void SsdGauge_Click(object sender, RoutedEventArgs e)
    {
        if (!Confirm("Run Windows Optimize Drives on all ready fixed drives? Windows selects the suitable operation (such as SSD retrim). Keep the PC powered on and do not interrupt it."))
            return;

        ActionHint.Text = "SSD / disk maintenance is running. Windows chooses the operation appropriate to each drive.";
        ProgressPanel.Visibility = Visibility.Visible;
        OutputBox.Visibility = Visibility.Visible;
        ProcessGrid.Visibility = Visibility.Collapsed;
        OutputBox.Text = "Preparing drive optimization...";
        OperationProgress.Value = 0;
        ProgressPercent.Text = "0%";
        ProgressLabel.Text = "Starting...";
        try
        {
            var progress = new Progress<string>(message =>
            {
                var match = Regex.Match(message, @"^(\d{1,3})\|(.*)$");
                if (match.Success && int.TryParse(match.Groups[1].Value, out var percent))
                {
                    percent = Math.Clamp(percent, 0, 100);
                    OperationProgress.Value = percent;
                    ProgressPercent.Text = $"{percent}%";
                    ProgressLabel.Text = match.Groups[2].Value;
                    StatusText.Text = $"{percent}% • {match.Groups[2].Value}";
                }
                else ProgressLabel.Text = message;
            });
            var result = await _tools.OptimizeDrivesAsync(progress);
            ShowOutput(result);
        }
        catch (Exception ex) { ShowOutput("DRIVE OPTIMIZATION FAILED\r\n" + ex.Message); }
        finally { RefreshDashboard(); }
    }

    private void OptimizeRam()
    {
        var candidates = _tools.GetRamOptimizationCandidates();
        if (candidates.Count == 0)
        {
            ShowOutput("No eligible visible applications using at least 150 MB of RAM were found. No processes were changed.");
            RefreshDashboard();
            return;
        }

        var report = new System.Text.StringBuilder("APPS USING THE MOST RAM (eligible visible user apps)\r\n");
        foreach (var app in candidates)
            report.AppendLine($"{app.Name} | PID {app.Id} | {app.RamMb:0} MB | {app.WindowTitle}");
        report.AppendLine("\r\nChoose Yes for each app you are not using. No app will be force-terminated. Save your work first.");
        var closed = new System.Text.StringBuilder();
        foreach (var app in candidates)
        {
            var answer = MessageBox.Show(
                $"Close this application gracefully?\r\n\r\n{app.Name}\r\nRAM: {app.RamMb:0} MB\r\nWindow: {app.WindowTitle}\r\n\r\nChoose No if you are using it or have unsaved work.",
                "Windows Toolkit • RAM Optimization",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) continue;
            var result = _tools.CloseApplicationGracefully(app.Id);
            closed.AppendLine(result);
        }

        ShowOutput(report + "\r\nRESULTS\r\n" + (closed.Length == 0 ? "No applications were closed." : closed.ToString()) +
                   "\r\nWindows manages standby/cache memory automatically. A lower RAM percentage is not always better; do not close apps you need.");
        RefreshDashboard();
    }
    private void RefreshDashboard()
    {
        var m = _tools.GetMemory();
        UpdateGauge(MiniRamGauge, m.Percent, $"{m.Percent:0}%", $"{m.UsedGb:0.0}/{m.TotalGb:0.0} GB");
        UpdateGauge(MainRamGauge, m.Percent, $"{m.Percent:0}%", $"{m.UsedGb:0.0} / {m.TotalGb:0.0} GB used");
        var cpu = _tools.GetCpuLoad();
        UpdateGauge(MiniCpuGauge, cpu, $"{cpu:0}%", "Processor");
        UpdateGauge(MainCpuGauge, cpu, $"{cpu:0}%", _tools.GetCpuName());
        UpdateGauge(MiniSsdGauge, _cachedDiskSnapshot.HealthAvailable ? _cachedDiskSnapshot.Health : double.NaN, _cachedDiskSnapshot.ValueText, _cachedDiskSnapshot.Detail);
        UpdateGauge(MainSsdGauge, _cachedDiskSnapshot.HealthAvailable ? _cachedDiskSnapshot.Health : double.NaN, _cachedDiskSnapshot.ValueText, _cachedDiskSnapshot.Detail);
        MiniSsdGauge.Label = MainSsdGauge.Label = _cachedDiskSnapshot.Label + " HEALTH";
        ProcessGrid.Visibility = Visibility.Collapsed;
        StatusText.Text = "Snapshot updated • " + DateTime.Now.ToString("HH:mm:ss");
    }
    private static void UpdateGauge(CircularGauge gauge, double percent, string value, string detail)
    {
        gauge.Percent = Math.Clamp(percent, 0, 100);
        gauge.ValueText = value;
        gauge.DetailText = detail;
    }

    private async Task RefreshLiveMetricsAsync()
    {
        if (_metricsRefreshing) return;
        _metricsRefreshing = true;
        try
        {
            var snapshot = await Task.Run(() =>
            {
                var memory = _tools.GetMemory();
                var cpu = _tools.GetCpuLoad();
                var gpu = ReadNvidiaTelemetry();
                var disk = DateTime.UtcNow - _lastDiskSnapshotAt >= TimeSpan.FromSeconds(60) ? _tools.GetDashboardDiskSnapshot() : _cachedDiskSnapshot;
                return (memory, cpu, gpu, disk);
            });
            var m = snapshot.memory;
            UpdateGauge(MiniRamGauge, m.Percent, $"{m.Percent:0}%", $"{m.UsedGb:0.0}/{m.TotalGb:0.0} GB");
            UpdateGauge(MainRamGauge, m.Percent, $"{m.Percent:0}%", $"{m.UsedGb:0.0} / {m.TotalGb:0.0} GB used");
            UpdateGauge(MiniCpuGauge, snapshot.cpu, $"{snapshot.cpu:0}%", "Processor");
            UpdateGauge(MainCpuGauge, snapshot.cpu, $"{snapshot.cpu:0}%", _tools.GetCpuName());
            var gpu = snapshot.gpu;
            _cachedDiskSnapshot = snapshot.disk;
            _lastDiskSnapshotAt = DateTime.UtcNow;
            var disk = snapshot.disk;
            UpdateGauge(MiniSsdGauge, disk.HealthAvailable ? disk.Health : double.NaN, disk.ValueText, disk.Detail);
            UpdateGauge(MainSsdGauge, disk.HealthAvailable ? disk.Health : double.NaN, disk.ValueText, disk.Detail);
            MiniSsdGauge.Label = MainSsdGauge.Label = disk.Label + " HEALTH";
            var gpuText = gpu.Available ? $"{gpu.Usage:0}%" : "N/A";
            var gpuDetail = gpu.Available
                ? $"{gpu.Temperature:0} °C • VRAM {gpu.MemoryUsed:0}/{gpu.MemoryTotal:0} MB"
                : "NVIDIA telemetry unavailable";
            UpdateGauge(MiniGpuGauge, gpu.Available ? gpu.Usage : double.NaN, gpuText,
                gpu.Available ? $"{gpu.Temperature:0} °C • {gpu.MemoryUsed:0}/{gpu.MemoryTotal:0} MB" : "No driver data");
            UpdateGauge(MainGpuGauge, gpu.Available ? gpu.Usage : double.NaN, gpuText, gpuDetail);
            if (PageTitle.Text == "Dashboard & RAM")
            {
                                    }
        }
        catch (Exception ex) { StatusText.Text = "Live monitor: " + ex.Message; }
        finally { _metricsRefreshing = false; }
    }

    private sealed record GpuTelemetry(bool Available, double Usage, double Temperature, double MemoryUsed, double MemoryTotal);

    private static GpuTelemetry ReadNvidiaTelemetry()
    {
        var candidates = new[]
        {
            "nvidia-smi",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "DriverStore", "FileRepository")
        };
        foreach (var candidate in candidates.Take(2))
        {
            try
            {
                var psi = new ProcessStartInfo(candidate)
                {
                    UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("--query-gpu=utilization.gpu,temperature.gpu,memory.used,memory.total");
                psi.ArgumentList.Add("--format=csv,noheader,nounits");
                using var process = Process.Start(psi);
                if (process is null) continue;
                var outputTask = process.StandardOutput.ReadToEndAsync();
                if (!process.WaitForExit(1800)) { process.Kill(true); continue; }
                var output = outputTask.GetAwaiter().GetResult().Trim();
                var values = output.Split(',').Select(v => v.Trim()).ToArray();
                if (values.Length < 4 || values.Any(v => v.Equals("[N/A]", StringComparison.OrdinalIgnoreCase))) continue;
                if (double.TryParse(values[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var usage) &&
                    double.TryParse(values[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var temp) &&
                    double.TryParse(values[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var used) &&
                    double.TryParse(values[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var total))
                    return new(true, Math.Clamp(usage, 0, 100), temp, used, total);
            }
            catch { }
        }
        return new(false, 0, 0, 0, 0);
    }

    private void Dashboard_Click(object s, RoutedEventArgs e) => ShowDashboard();
    private void Services_Click(object s, RoutedEventArgs e)
    {
        SetPage("Services Manager", "Review selected optional services. Changes are never applied silently.", "A one-time baseline is saved before the first change. Windows Update, Defender, audio, networking, RPC, NVIDIA and Print Spooler are protected.");
        AddAction("Inspect selected services", () => ShowOutput(_tools.GetServiceReport()));
        AddAction("Apply optional service profile", () => { if (Confirm("Apply the optional service profile? The listed services may be changed and some stopped.")) ShowOutput(_tools.ApplyServiceProfile()); }, true);
        AddAction("Restore original service settings", () => { if (Confirm("Restore the saved service startup settings and original running states?")) ShowOutput(_tools.RestoreServices()); });
    }
    private void Cleaner_Click(object s, RoutedEventArgs e)
    {
        SetPage("Junk & Cache Cleaner", "Remove temporary files and selected application/shader caches.", "Close games, browsers and Discord first. Cache files are rebuilt automatically; the first game launch may stutter. Cookies, passwords, browser history, game saves and documents are not targeted.");
        AddAction("Scan cleanup targets", () => ShowOutput(_tools.ScanCleanup()));
        AddAction("Clean TEMP & selected caches", () => { if (Confirm("Delete files from the listed TEMP and cache folders? Locked files will be skipped.")) ShowOutput(_tools.CleanCaches()); }, true);
        AddAction("Open Windows Storage settings", () => Process.Start(new ProcessStartInfo("ms-settings:storagesense") { UseShellExecute = true }));
    }
    private void Gaming_Click(object s, RoutedEventArgs e)
    {
        SetPage("Gaming & Graphics", "Thiết lập Game Mode, HAGS, Fast Startup và dọn bộ nhớ đệm đồ họa.", "Một số thay đổi cần khởi động lại Windows. HAGS phụ thuộc phiên bản Windows, GPU và trình điều khiển; không đảm bảo tăng FPS.");
        AddAction("Bật Game Mode", () => { if (Confirm("Bạn muốn bật Game Mode cho tài khoản Windows hiện tại?")) ShowOutput(_tools.SetGameMode()); }, compact: true);
        AddAction("Bật HAGS", () => { if (Confirm("Bạn muốn bật HAGS? Hiệu năng tùy thuộc trình điều khiển và trò chơi.")) ShowOutput(_tools.SetHags(true)); }, compact: true);
        AddAction("Khôi phục HAGS mặc định", () => { if (Confirm("Xóa thiết lập ghi đè HAGS và để Windows tự chọn?")) ShowOutput(_tools.SetHags(false)); }, compact: true);
        AddAction("Bật Hibernate / Fast Startup", () => { if (Confirm("Bạn muốn bật chế độ ngủ đông và Fast Startup?")) ShowOutput(_tools.EnableFastStartup()); }, compact: true);
        AddAction("Mở cài đặt đồ họa Windows", () => Process.Start(new ProcessStartInfo("ms-settings:display-advancedgraphics") { UseShellExecute = true }), compact: true);\n        AddAction("Dọn bộ nhớ đệm GPU", () => { if (Confirm("Xóa cache DirectX và NVIDIA? Các cache sẽ tự tạo lại khi cần; lần mở game đầu tiên có thể tải shader lâu hơn.")) ShowOutput(_tools.ClearGpuCache()); }, compact: true);
    }
    private void Network_Click(object s, RoutedEventArgs e)
    {
        SetPage("Network Diagnostics", "Kiểm tra kết nối bằng cách phân giải DNS và ping google.com.", "Gợi ý cho một số mạng FPT/VNPT gặp lỗi Steam: có thể thử DNS Google. Thao tác cấu hình sẽ hỏi xác nhận, yêu cầu chạy ứng dụng bằng quyền Administrator và lưu cấu hình DNS cũ để đối chiếu. DNS không đảm bảo khắc phục mọi lỗi tuyến mạng hoặc máy chủ Steam.");
        AddAction("Ping Google.com", async () => ShowOutput(await _tools.NetworkTestAsync()));
        AddAction("Open Network Settings", () => Process.Start(new ProcessStartInfo("ms-settings:network-status") { UseShellExecute = true }));
        AddAction("Cấu hình DNS để vào Steam", async () =>
        {
            if (!Confirm("Cấu hình DNS Google cho tất cả card mạng vật lý đang kết nối?\r\n\r\nIPv4: 8.8.8.8 / 8.8.4.4\r\nIPv6: 2001:4860:4860::8888 / 2001:4860:4860::8844\r\n\r\nWindows Toolkit sẽ lưu DNS hiện tại trước khi thay đổi. Cần quyền Administrator."))
                return;
            try { ShowOutput(await _tools.ConfigureGoogleDnsAsync()); }
            catch (Exception ex) { ShowOutput("DNS CONFIGURATION FAILED\r\n" + ex.Message); }
        });
    }
    private void Repair_Click(object s, RoutedEventArgs e)
    {
        SetPage("Windows Repair", "Run built-in DISM and System File Checker repair commands.", "These operations can take a long time. Keep the computer powered on. Output is logged in the toolkit data folder.");
        AddAsyncAction("Run DISM RestoreHealth + SFC", async progress =>
        {
            if (!Confirm("Run DISM /RestoreHealth followed by SFC /Scannow? This may take a long time. Keep the PC powered on.")) return "Repair cancelled by user.";
            return await _tools.RunSystemRepairAsync(progress);
        }, true);
    }
    private void Restore_Click(object s, RoutedEventArgs e)
    {
        SetPage("Restore Center", "Backups created by Windows Toolkit are stored locally.", "The service baseline is captured once before the first service modification. Registry snapshots are kept separately and are not automatically imported.");
        AddAction("Open backup folder", () => _tools.OpenBackupFolder());
        AddAction("Restore service baseline", () => { if (Confirm("Restore the original service startup settings from the saved baseline?")) ShowOutput(_tools.RestoreServices()); });
        AddAction("Open Startup Apps settings", () => Process.Start(new ProcessStartInfo("ms-settings:startupapps") { UseShellExecute = true }));
        AddAction("Open Visual Effects settings", () => Process.Start(new ProcessStartInfo("SystemPropertiesPerformance.exe") { UseShellExecute = true }));
    }
    private void CpuFix_Click(object s, RoutedEventArgs e)
    {
        SetPage("CPU Safe Check", "Kiểm tra tải CPU, giảm công suất tối đa và giới hạn mức sử dụng của từng tiến trình.", "Giảm giới hạn CPU toàn hệ thống có thể làm máy mát hơn nhưng giảm hiệu năng. Giới hạn theo tiến trình dùng cơ chế Job Object của Windows; một số tiến trình có thể không hỗ trợ.");
        CpuControlsPanel.Visibility = Visibility.Visible;
        CpuProcessSelector.ItemsSource = _tools.GetTopProcesses()
            .Where(p => p.Id != Environment.ProcessId)
            .Select(p => new CpuProcessOption($"{p.Name} • PID {p.Id} • {p.RamMb:0} MB RAM", p.Id))
            .ToList();
        CpuProcessSelector.SelectedIndex = CpuProcessSelector.Items.Count > 0 ? 0 : -1;
        AddAction("Xem báo cáo CPU và tiến trình", () => ShowOutput(_tools.GetCpuReport()));
        AddAction("Mở Trình quản lý tác vụ", () => Process.Start("taskmgr.exe"));
    }
    private void CpuPowerLimitSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (CpuPowerLimitValue is not null) CpuPowerLimitValue.Text = $"{(int)e.NewValue}%";
    }

    private void CpuProcessLimitSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (CpuProcessLimitValue is not null) CpuProcessLimitValue.Text = $"{(int)e.NewValue}%";
    }

    private void ApplyCpuPowerLimit_Click(object sender, RoutedEventArgs e)
    {
        var percent = (int)CpuPowerLimitSlider.Value;
        if (!Confirm($"Áp dụng mức CPU tối đa {percent}% cho toàn bộ hệ thống?\r\n\r\nHiệu năng CPU sẽ giảm tương ứng trong một số tác vụ. Bạn có thể khôi phục chính xác thiết lập ban đầu bằng nút Khôi phục mức gốc."))
            return;
        try { ShowOutput(_tools.ApplyCpuPowerLimit(percent)); }
        catch (Exception ex) { ShowOutput("KHÔNG THỂ THAY ĐỔI GIỚI HẠN CPU: " + ex.Message); }
    }

    private void RestoreCpuPowerLimit_Click(object sender, RoutedEventArgs e)
    {
        if (!Confirm("Khôi phục giới hạn CPU về đúng giá trị trước khi Windows Toolkit thay đổi?")) return;
        try { ShowOutput(_tools.RestoreCpuPowerLimit()); }
        catch (Exception ex) { ShowOutput("KHÔNG THỂ KHÔI PHỤC GIỚI HẠN CPU: " + ex.Message); }
    }

    private void ApplyCpuProcessLimit_Click(object sender, RoutedEventArgs e)
    {
        if (CpuProcessSelector.SelectedItem is not CpuProcessOption selected)
        {
            ShowOutput("Vui lòng chọn một tiến trình trước khi áp dụng giới hạn CPU.");
            return;
        }
        var percent = (int)CpuProcessLimitSlider.Value;
        if (!Confirm($"Giới hạn tiến trình PID {selected.Id} ở mức tối đa {percent}% CPU?\r\n\r\nỨng dụng có thể chạy chậm hơn. Windows có thể từ chối nếu tiến trình đã thuộc một nhóm kiểm soát khác."))
            return;
        try { ShowOutput(_tools.ApplyProcessCpuLimit(selected.Id, percent)); }
        catch (Exception ex) { ShowOutput("KHÔNG THỂ GIỚI HẠN TIẾN TRÌNH: " + ex.Message); }
    }

    private void RestoreCpuProcessLimit_Click(object sender, RoutedEventArgs e)
    {
        if (CpuProcessSelector.SelectedItem is not CpuProcessOption selected)
        {
            ShowOutput("Vui lòng chọn tiến trình cần gỡ giới hạn.");
            return;
        }
        try { ShowOutput(_tools.RestoreProcessCpuLimit(selected.Id)); }
        catch (Exception ex) { ShowOutput("KHÔNG THỂ GỠ GIỚI HẠN CPU: " + ex.Message); }
    }

    private void Disk_Click(object s, RoutedEventArgs e)
    {
        SetPage("Disk Health & Optimize", "Inspect disk health, capacity and safely optimize HDD / SSD volumes.", "Health information depends on the disk controller and driver. Windows may not expose full SMART data for every USB, RAID or virtual disk. Optimize uses Windows media-aware optimization: HDD defragmentation or SSD retrim as supported.");
        AddAsyncAction("Check disk health", async progress =>
        {
            progress.Report("15|Reading physical disk health...");
            var report = await Task.Run(() => _tools.GetDiskHealthReport());
            progress.Report("100|Disk health scan completed.");
            return report;
        });
        AddAsyncAction("Optimize all fixed drives", async progress =>
        {
            if (!Confirm("Run Windows drive optimization on all ready fixed drives? Windows selects the appropriate operation for each drive type. Keep the PC powered on and do not interrupt the process."))
                return "Drive optimization cancelled by user.";
            return await _tools.OptimizeDrivesAsync(progress);
        }, true);
        AddAction("Open Optimize Drives in Windows", () => Process.Start(new ProcessStartInfo("dfrgui.exe") { UseShellExecute = true }));
    }

    private void Drivers_Click(object s, RoutedEventArgs e)
    {
        var driverService = new DriverService();
        SetPage("Missing Driver Scanner", "Only devices Windows reports as having no driver installed are shown.", "Scan code 28 (driver not installed). Devices with normal drivers and other unrelated warnings are hidden. Use the official PC manufacturer page to download a compatible package; verify model and Windows version before installing.");
        AddAsyncAction("Scan for missing drivers", async progress =>
        {
            progress.Report("15|Checking Plug and Play devices for missing drivers...");
            var report = await Task.Run(() => driverService.CreateMissingDriverReport(progress));
            return report;
        });
        AddAction("Download official drivers", () =>
        {
            var url = driverService.GetManufacturerSupportUrl();
            if (string.IsNullOrWhiteSpace(url))
            {
                ShowOutput("Could not identify the PC manufacturer. Open Windows Optional Updates or visit the manufacturer's official support website manually.");
                return;
            }
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            ShowOutput("Official manufacturer support page opened. Search using the PC model or serial number, then download the matching driver for this Windows version. Review the release notes before installing.");
        });
        AddAction("Windows Driver Updates", () => Process.Start(new ProcessStartInfo("ms-settings:windowsupdate-optionalupdates") { UseShellExecute = true }));
    }

    private void License_Click(object s, RoutedEventArgs e)
    {
        SetPage("License & Security Check", "Read-only inspection of Windows and Microsoft Office activation status, installed license metadata and common activation-tool indicators.", "Scan Windows and Office first. If a removable suspicious key is found, the uninstall button appears below the progress bar. Legitimate OEM / Retail / MAK / organizational KMS licenses are protected.");
        _pendingCrackCandidates.Clear();
        CrackUninstallPanel.Visibility = Visibility.Collapsed;

        AddAsyncAction("Scan Windows & Office licenses", async progress =>
        {
            progress.Report("10|Checking Windows activation status...");
            var report = await Task.Run(() => _tools.GetLicenseSecurityReport(progress));
            progress.Report("80|Checking crack indicators and matching invalid license keys...");
            ToolkitService.CrackLicenseKeyReview review;
            try
            {
                review = await Task.Run(() => _tools.GetCrackKeyRemovalReview());
            }
            catch (Exception ex)
            {
                _pendingCrackCandidates.Clear();
                UpdateCrackRemovalButtons();
                report += Environment.NewLine + "CRACK KEY REVIEW: Không thể hoàn tất đối chiếu an toàn: " + ex.Message;
                MessageBox.Show(
                    "Không thể hoàn tất bước đối chiếu key Windows/Office.\r\n\r\n" + ex.Message +
                    "\r\n\r\nWindows Toolkit chưa kết luận máy sạch và không thực hiện gỡ key. Hãy gửi báo cáo scan để kiểm tra lỗi.",
                    "Windows Toolkit • License scan warning",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                progress.Report("100|License scan completed with a crack-review warning.");
                return report;
            }

            _pendingCrackCandidates = review.Candidates.ToList();
            UpdateCrackRemovalButtons();

            var details = _pendingCrackCandidates.Count == 0
                ? "Không có product key nào đủ điều kiện gỡ sau khi đối chiếu trạng thái."
                : string.Join(Environment.NewLine, _pendingCrackCandidates.Select(candidate =>
                    $"• {candidate.ProductName} | {candidate.LicenseDescription} | {candidate.LicenseStatus} | *****-{candidate.LastFive}"));

            var indicatorsFound = !review.EvidenceSummary.StartsWith(
                "Không tìm thấy tiến trình/dịch vụ/tác vụ", StringComparison.OrdinalIgnoreCase);

            if (_pendingCrackCandidates.Count > 0)
            {
                report += Environment.NewLine + Environment.NewLine +
                    "===== SUSPICIOUS KEY(S) AVAILABLE FOR REVIEW =====" + Environment.NewLine +
                    details + Environment.NewLine +
                    "Detection evidence:" + Environment.NewLine + review.EvidenceSummary +
                    Environment.NewLine + "Đây là ứng viên cần xác minh, không phải kết luận pháp lý. Mỗi key cần xác nhận riêng trước khi gỡ.";

                MessageBox.Show(
                    "CẢNH BÁO LICENSE\r\nĐã phát hiện key Windows/Office có trạng thái bất thường hoặc kênh KMS/Volume cần xác minh. KMS/Volume không tự động đồng nghĩa với crack.\r\n\r\n" +
                    details + "\r\n\r\nNút gỡ riêng cho Windows hoặc Office đã xuất hiện ở góc dưới bên phải khu vực License. Chưa có key nào bị gỡ.",
                    "Windows Toolkit • License warning",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            else if (indicatorsFound)
            {
                report += Environment.NewLine + Environment.NewLine +
                    "===== ACTIVATION TOOL INDICATOR DETECTED =====" + Environment.NewLine +
                    review.EvidenceSummary + Environment.NewLine +
                    "Không có product key nào đủ điều kiện gỡ tự động. Không hiển thị nút gỡ để tránh xóa nhầm key hợp lệ.";

                MessageBox.Show(
                    "ĐÃ PHÁT HIỆN DẤU HIỆU CÔNG CỤ KÍCH HOẠT CẦN KIỂM TRA, nhưng chưa tìm thấy key Windows/Office có trạng thái đủ điều kiện gỡ.\r\n\r\n" +
                    "Windows Toolkit không tự kết luận đây chắc chắn là crack và sẽ không gỡ key hợp lệ. Xem phần Detection evidence trong báo cáo.",
                    "Windows Toolkit • Cần kiểm tra",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            else
            {
                report += Environment.NewLine + Environment.NewLine +
                    "CRACK KEY REVIEW: Không phát hiện dấu hiệu công cụ kích hoạt đã biết và không tìm thấy key đủ điều kiện gỡ." + Environment.NewLine +
                    "Kết quả này không thay thế kiểm tra thủ công nếu bạn nghi ngờ máy đã từng bị can thiệp.";
                MessageBox.Show(
                    "Quét Windows và Office đã hoàn tất. Không phát hiện dấu hiệu công cụ kích hoạt đã biết hoặc key đủ điều kiện gỡ.\r\n\r\nKhông có thay đổi nào được thực hiện.",
                    "Windows Toolkit • Scan completed",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }

            progress.Report("100|Windows and Office license scan completed.");
            return report;
        });
        AddAction("Open Windows Activation settings", () => Process.Start(new ProcessStartInfo("ms-settings:activation") { UseShellExecute = true }));
        AddAction("Open Office Account page", () => Process.Start(new ProcessStartInfo("https://account.microsoft.com/services") { UseShellExecute = true }));
    }

    private void UpdateCrackRemovalButtons()
    {
        var windowsCount = _pendingCrackCandidates.Count(candidate => candidate.IsWindows);
        var officeCount = _pendingCrackCandidates.Count(candidate => !candidate.IsWindows);

        UninstallCrackKeysButton.Visibility = windowsCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        UninstallCrackKeysButton.Content = windowsCount > 0 ? $"GỠ KEY WINDOWS ({windowsCount})" : "GỠ KEY WINDOWS";
        UninstallOfficeCrackKeyButton.Visibility = officeCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        UninstallOfficeCrackKeyButton.Content = officeCount > 0 ? $"GỠ KEY OFFICE ({officeCount})" : "GỠ KEY OFFICE";
        CrackUninstallPanel.Visibility = windowsCount + officeCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void UninstallCrackKeys_Click(object sender, RoutedEventArgs e)
    {
        if (!IsAdministrator())
        {
            MessageBox.Show("Hãy đóng ứng dụng và mở Windows Toolkit bằng Run as administrator trước khi gỡ key. Việc quét bản quyền vẫn có thể chạy ở chế độ thường.", "Windows Toolkit • Administrator required", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (_pendingCrackCandidates.Count == 0)
        {
            CrackUninstallPanel.Visibility = Visibility.Collapsed;
            MessageBox.Show("Không có key nào từ lần quét gần nhất đủ điều kiện để gỡ. Hãy chạy Scan Windows & Office licenses trước.", "Windows Toolkit • No candidate", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var requestedProduct = (sender as Button)?.Tag?.ToString() ?? "ALL";
        var candidatesToRemove = _pendingCrackCandidates
            .Where(candidate => requestedProduct == "ALL" ||
                (requestedProduct == "OFFICE" && !candidate.IsWindows) ||
                (requestedProduct == "WINDOWS" && candidate.IsWindows))
            .ToList();

        if (candidatesToRemove.Count == 0)
        {
            MessageBox.Show("Không có key thuộc sản phẩm này từ lần quét gần nhất. Hãy quét lại License & Security Check.", "Windows Toolkit • No candidate", MessageBoxButton.OK, MessageBoxImage.Information);
            UpdateCrackRemovalButtons();
            return;
        }

        var clickedButton = sender as Button;
        if (clickedButton is not null) clickedButton.IsEnabled = false;
        var log = new List<string>
        {
            "UNINSTALL CRACK KEY • USER-REQUESTED REMOVAL • " + requestedProduct,
            "Danh sách dưới đây được lấy từ lần quét bản quyền gần nhất.",
            "Không có thao tác nào được thực hiện nếu người dùng không xác nhận từng key.",
            ""
        };
        try
        {
            OutputBox.Visibility = Visibility.Visible;
            ProcessGrid.Visibility = Visibility.Collapsed;
            ProgressPanel.Visibility = Visibility.Visible;
            OperationProgress.Value = 5;
            ProgressPercent.Text = "5%";
            ProgressLabel.Text = "Preparing confirmed key removal...";
            var candidates = candidatesToRemove;

            foreach (var candidate in candidates)
            {
                var details =
                    $"Sản phẩm: {candidate.ProductName}\r\n" +
                    $"Kênh / mô tả: {candidate.LicenseDescription}\r\n" +
                    $"Trạng thái: {candidate.LicenseStatus}\r\n" +
                    $"Key nhận diện: *****-{candidate.LastFive}\r\n" +
                    $"Bằng chứng phát hiện: {candidate.Evidence}\r\n\r\n" +
                    "LƯU Ý: Kênh KMS/Volume có thể là bản quyền hợp lệ của công ty/trường học; chỉ tiếp tục nếu bạn xác nhận key này không thuộc tổ chức của mình.\r\n" +
                    "Windows Toolkit sẽ kiểm tra lại đúng key trước khi gỡ. Key Retail/OEM khác không bị tác động.\r\n\r\n" +
                    "Bạn xác nhận gỡ key này chứ?";

                var answer = MessageBox.Show(details, "XÁC NHẬN GỠ KEY • " + candidate.ProductName, MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (answer != MessageBoxResult.Yes)
                {
                    log.Add($"[SKIPPED] {candidate.ProductName} • *****-{candidate.LastFive}");
                    continue;
                }

                try
                {
                    ProgressLabel.Text = "Revalidating and removing " + candidate.ProductName + "...";
                    var result = await Task.Run(() => _tools.RemoveCrackLicenseKey(candidate));
                    log.Add($"[REMOVAL COMMAND COMPLETED] {candidate.ProductName} • *****-{candidate.LastFive}");
                    log.Add(result);
                }
                catch (Exception ex)
                {
                    log.Add($"[FAILED / NO CONFIRMED REMOVAL] {candidate.ProductName} • *****-{candidate.LastFive} • {ex.Message}");
                }
            }

            OperationProgress.Value = 80;
            ProgressPercent.Text = "80%";
            ProgressLabel.Text = "Verifying Windows and Office license state...";
            var verification = await Task.Run(() => _tools.GetCrackKeyRemovalReview());
            _pendingCrackCandidates = verification.Candidates.ToList();

            log.Add("");
            log.Add("===== POST-REMOVAL VERIFICATION =====");
            if (_pendingCrackCandidates.Count == 0)
            {
                log.Add("Không còn key nào thỏa điều kiện ứng viên gỡ trong lần kiểm tra sau xử lý.");
            }
            else
            {
                log.Add("Vẫn còn ứng viên cần xem xét:");
                foreach (var remaining in _pendingCrackCandidates)
                    log.Add($"• {remaining.ProductName} • *****-{remaining.LastFive} • {remaining.LicenseStatus}");
            }
            UpdateCrackRemovalButtons();

            log.Add("");
            log.Add("Lưu ý: thao tác này gỡ product key được xác nhận (Windows /upk hoặc Office /unpkey). Nó không tự xóa file, dịch vụ hay tác vụ có tên tương tự vì việc xóa nhầm thành phần hệ thống có thể làm hỏng Windows/Office. Các thành phần kích hoạt không phải product key cần quy trình nhận diện và xác nhận riêng.");
            OutputBox.Text = string.Join(Environment.NewLine, log);
            OperationProgress.Value = 100;
            ProgressPercent.Text = "100%";
            ProgressLabel.Text = "Removal attempt and verification completed";
            StatusText.Text = "License cleanup verified • " + DateTime.Now.ToString("HH:mm:ss");
            App.WriteLog("User-requested crack key removal flow completed; verification candidates: " + _pendingCrackCandidates.Count, null);
        }
        catch (Exception ex)
        {
            OutputBox.Text = "Không thể hoàn tất gỡ/xác minh key: " + ex.Message;
            StatusText.Text = "License cleanup failed";
            App.WriteLog("Crack license cleanup failed", ex);
        }
        finally
        {
            if (clickedButton is not null) clickedButton.IsEnabled = true;
        }
    }

    private void ShowPendingUpdateNotice()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Andiez\WindowsToolkit", writable: true);
            var notice = key?.GetValue("LastUpdateNotice") as string;
            if (string.IsNullOrWhiteSpace(notice)) return;
            ShowOutput(notice);
            key!.DeleteValue("LastUpdateNotice", false);
        }
        catch { }
    }

    private async Task CheckUpdatesQuietlyAsync()
    {
        try
        {
            var result = await _updater.CheckAsync();
            if (result.IsAvailable)
                StatusText.Text = $"Có bản cập nhật mới: {result.LatestVersion}";
        }
        catch { /* A temporary network/API failure must not prevent normal app use. */ }
    }

    private void Update_Click(object s, RoutedEventArgs e)
    {
        SetPage("Update Center", "Kiểm tra và cài đặt phiên bản Windows Toolkit mới từ GitHub.", "Tệp cập nhật được kiểm tra mã SHA-256 trước khi cài đặt. Bản sao lưu phiên bản hiện tại được giữ lại để khôi phục nếu cập nhật lỗi.");
        AddAsyncAction("Kiểm tra cập nhật", async progress =>
        {
            progress.Report("10|Đang kiểm tra phiên bản mới trên GitHub...");
            var result = await _updater.CheckAsync();
            if (!result.IsAvailable)
                return $"Bạn đang sử dụng phiên bản mới nhất.\r\nPhiên bản hiện tại: {result.CurrentVersion}";
            ActionHint.Text = $"Đã có phiên bản {result.LatestVersion}.";
            return $"ĐÃ CÓ BẢN CẬP NHẬT\r\nPhiên bản hiện tại: {result.CurrentVersion}\r\nPhiên bản mới: {result.LatestVersion}\r\n\r\nGhi chú phát hành:\r\n{result.ReleaseNotes}";
        });
        AddAsyncAction("Tải và cài đặt cập nhật", async progress =>
        {
            var result = await _updater.CheckAsync();
            if (!result.IsAvailable) return $"Bạn đang sử dụng phiên bản mới nhất ({result.CurrentVersion}).";
            if (!Confirm($"Tải và cài đặt Windows Toolkit {result.LatestVersion}? Ứng dụng sẽ tự đóng và mở lại sau khi cập nhật."))
                return "Đã hủy cập nhật.";
            progress.Report("0|Đang tải bản cập nhật từ GitHub...");
            var downloaded = await _updater.DownloadAndVerifyAsync(result, progress);
            progress.Report("100|Đang chuẩn bị cài đặt phiên bản mới...");
            _updater.LaunchInstaller(downloaded);
            Application.Current.Shutdown();
            return "Trình cập nhật đang khởi chạy.";
        }, true);
    }

    private static bool Confirm(string message) => MessageBox.Show(message, "Windows Toolkit • Xác nhận thao tác", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
}

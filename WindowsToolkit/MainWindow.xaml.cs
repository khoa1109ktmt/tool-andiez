using System.Text;
using System.Diagnostics;
using System.ComponentModel;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Principal;
using System.Reflection;
using System.Windows;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;
using Button = System.Windows.Controls.Button;
using Control = System.Windows.Controls.Control;
using Orientation = System.Windows.Controls.Orientation;
using System.Windows.Controls;
using Microsoft.Win32;
using System.Text.RegularExpressions;
using System.Globalization;
using System.Windows.Threading;
using System.Windows.Media.Animation;
using LibreHardwareMonitor.Hardware;

namespace WindowsToolkit;

public partial class MainWindow : Window
{
    private readonly AuthService _auth;
    private readonly ToolkitService _tools = new();
    private readonly SystemDiagnosticsService _diagnostics = new();
    private readonly SystemOptimizationService _optimizer = new();
    private readonly WindowsActivationService _activation = new();
    private readonly UpdateService _updater = new();
    private readonly DispatcherTimer _metricsTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private bool _metricsRefreshing;
    private static readonly object CpuSensorLock = new();
    private static readonly Computer CpuSensorComputer = new() { IsCpuEnabled = true, IsMotherboardEnabled = true };
    private static bool _cpuSensorComputerOpened;
    private List<ToolkitService.CrackLicenseKeyCandidate> _pendingCrackCandidates = new();
    private DateTime _lastDiskSnapshotAt = DateTime.MinValue;
    private bool _updateAvailable;
    private string? _latestUpdateVersion;
    private readonly System.Windows.Forms.NotifyIcon _trayIcon;
    private bool _allowClose;
    private bool _isUiInitialized;
    private long _lastNetworkReceivedBytes;
    private long _lastNetworkSentBytes;
    private DateTime _lastNetworkSampleAt = DateTime.MinValue;

    private (bool HealthAvailable, double Health, string ValueText, string Detail, string Label) _cachedDiskSnapshot = (false, double.NaN, "—", "Đang đọc ổ đĩa...", "SSD");

    public MainWindow(AuthService auth, AuthService.AuthProfile profile)
    {
        _auth = auth;
        InitializeComponent();
        // XAML SelectionChanged events can fire before every named control has been created.
        _isUiInitialized = true;
        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Text = "Windows Toolkit",
            Icon = System.Drawing.SystemIcons.Application,
            Visible = true
        };
        var trayMenu = new System.Windows.Forms.ContextMenuStrip();
        trayMenu.Items.Add("Mở Windows Toolkit", null, (_, _) => RestoreFromTray());
        trayMenu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        trayMenu.Items.Add("Thoát", null, (_, _) => ExitApplication());
        _trayIcon.ContextMenuStrip = trayMenu;
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();
        VersionText.Text = $"Version {Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.1.0"}";
        CreateDesktopShortcutIfMissing();
        // Supabase JSON may explicitly contain null even though the model properties are non-nullable.
        // Normalize defensively so a malformed profile cannot crash the main window constructor.
        var profileEmail = string.IsNullOrWhiteSpace(profile.Email) ? "Tài khoản" : profile.Email.Trim();
        var profileRole = string.IsNullOrWhiteSpace(profile.Role) ? "user" : profile.Role.Trim();
        var profileStatus = string.IsNullOrWhiteSpace(profile.Status) ? "disabled" : profile.Status.Trim();
        AdminLabel.Text = profileEmail + " • " + profileRole.ToUpperInvariant();
        UserManagementNavButton.Visibility =
            string.Equals(profileRole, "admin", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(profileStatus, "active", StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible
                : Visibility.Collapsed;
        try
        {
            ShowDashboard();
            NavButton_PreviewMouseLeftButtonDown(DashboardNavButton, null!);
        }
        catch (Exception ex)
        {
            App.WriteLog("Dashboard initialization failed; safe mode enabled", ex);
            SetPage("Tổng quan & RAM", "Theo dõi trực tiếp RAM, CPU, GPU NVIDIA và tình trạng ổ đĩa.", "Một số chỉ số có thể không khả dụng tùy phần cứng hoặc trình điều khiển. Ứng dụng vẫn hoạt động bình thường.");
            ShowOutput("Dashboard initialization warning. Windows Toolkit is running in safe mode.\r\n" + ex.Message);
        }
        _metricsTimer.Tick += async (_, _) => await RefreshLiveMetricsAsync();
        Loaded += async (_, _) => { await RefreshLiveMetricsAsync(); _metricsTimer.Start(); await CheckUpdatesQuietlyAsync(); };
        ContentRendered += (_, _) => App.WriteLog("MainWindow content rendered successfully", null);
        Closed += (_, _) =>
        {
            _metricsTimer.Stop();
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        };
    }


    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose) return;

        // Startup can fail before the tray icon is constructed. Do not let cleanup
        // throw a second NullReferenceException while WPF is shutting down.
        if (_trayIcon is null)
        {
            e.Cancel = false;
            return;
        }

        // The title-bar X hides the app; it does not terminate background monitoring.
        e.Cancel = true;
        Hide();
        _trayIcon.Visible = true;
        _trayIcon.ShowBalloonTip(
            1800,
            "Windows Toolkit vẫn đang chạy",
            "Ứng dụng đã được thu nhỏ xuống khay hệ thống. Nhấp đúp biểu tượng để mở lại.",
            System.Windows.Forms.ToolTipIcon.Info);
    }

    private void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private void ExitApplication()
    {
        _allowClose = true;
        _trayIcon.Visible = false;
        Close();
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

        DashboardMeters.Visibility = Visibility.Collapsed; ToolsCenterPanel.Visibility = Visibility.Collapsed; MiniMetricsPanel.Visibility = Visibility.Visible;
        UserManagementHost.Visibility = Visibility.Collapsed;
        ActionPanel.Children.Clear(); ProgressPanel.Visibility = Visibility.Collapsed; CrackUninstallPanel.Visibility = Visibility.Collapsed;
        UpdateInstallButton.Visibility = Visibility.Collapsed;
        UpdateInstallButton.IsEnabled = false;
        _updateAvailable = false;
        _latestUpdateVersion = null;
        ProcessGrid.Visibility = grid ? Visibility.Visible : Visibility.Collapsed;
        OutputBox.Visibility = grid ? Visibility.Collapsed : Visibility.Visible; OutputBox.Clear();
    }

    private static object CreateActionButtonContent(string label)
    {
        var normalized = label.ToLowerInvariant();
        var glyph = normalized.Contains("dọn") || normalized.Contains("cache") ? "\uE74D"
            : normalized.Contains("mạng") || normalized.Contains("network") ? "\uE774"
            : normalized.Contains("driver") || normalized.Contains("trình điều khiển") ? "\uE7F4"
            : normalized.Contains("cập nhật") || normalized.Contains("update") ? "\uE777"
            : normalized.Contains("dịch vụ") ? "\uE713"
            : normalized.Contains("khôi phục") || normalized.Contains("restore") ? "\uE72C"
            : normalized.Contains("bản quyền") || normalized.Contains("bảo mật") || normalized.Contains("license") ? "\uE72E"
            : normalized.Contains("cpu") || normalized.Contains("gpu") || normalized.Contains("ram") ? "\uE9D9"
            : normalized.Contains("ổ đĩa") || normalized.Contains("disk") || normalized.Contains("ssd") ? "\uEDA2"
            : normalized.Contains("sửa lỗi") || normalized.Contains("repair") ? "\uE90F"
            : normalized.Contains("báo cáo") || normalized.Contains("report") ? "\uE9D2"
            : normalized.Contains("quét") || normalized.Contains("scan") || normalized.Contains("kiểm tra") || normalized.Contains("check") ? "\uE11A"
            : "\uE8A5";

        var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(new TextBlock
        {
            Text = glyph,
            FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets"),
            FontSize = 14,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 158, 11)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        });
        content.Children.Add(new TextBlock
        {
            Text = FormatMenuTitle(label),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        });
        return content;
    }

    private void AddAction(string label, Action action, bool warning = false)
    {
        var b = new Button { Content = CreateActionButtonContent(label), MinWidth = 132, Padding = new Thickness(10, 7, 10, 7), FontSize = 11, Margin = new Thickness(0, 0, 6, 6), Background = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString("#111827")!, Foreground = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString("#F1F5F9")!, BorderBrush = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString("#2B3648")!, BorderThickness = new Thickness(1) };
        b.Click += (_, _) => { try { action(); } catch (Exception ex) { ShowOutput("ERROR: " + ex.Message); } };
        ActionPanel.Children.Add(b);
    }
    private string? PromptForText(string title, string prompt, string initialValue = "")
    {
        var dialog = new Window
        {
            Title = title, Width = 460, Height = 190, Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize, WindowStyle = WindowStyle.ToolWindow,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(18, 29, 45))
        };
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = prompt, Foreground = System.Windows.Media.Brushes.White, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        var input = new System.Windows.Controls.TextBox { Text = initialValue, Padding = new Thickness(8), Margin = new Thickness(0, 0, 0, 12) };
        panel.Children.Add(input);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        var accepted = false;
        var ok = new Button { Content = "Xác nhận", MinWidth = 90, Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
        var cancel = new Button { Content = "Hủy", MinWidth = 75, Padding = new Thickness(10, 6, 10, 6), IsCancel = true };
        ok.Click += (_, _) => { accepted = true; dialog.DialogResult = true; };
        buttons.Children.Add(ok); buttons.Children.Add(cancel); panel.Children.Add(buttons);
        dialog.Content = panel;
        dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        dialog.ShowDialog();
        return accepted ? input.Text.Trim() : null;
    }

    private void ShowOutput(string value) { OutputBox.Visibility = Visibility.Visible; ProcessGrid.Visibility = Visibility.Collapsed; OutputBox.Text = value; StatusText.Text = "Hoàn tất • " + DateTime.Now.ToString("HH:mm:ss"); }
    private void AddAsyncAction(string label, Func<IProgress<string>, Task<string>> action, bool warning = false)
    {
        var b = new Button { Content = CreateActionButtonContent(label), MinWidth = 150, Padding = new Thickness(10, 7, 10, 7), FontSize = 11, Margin = new Thickness(0, 0, 6, 6), Background = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString("#111827")!, Foreground = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString("#F1F5F9")!, BorderBrush = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString("#2B3648")!, BorderThickness = new Thickness(1) };
        b.Click += async (_, _) =>
        {
            b.IsEnabled = false;
            try
            {
                OutputBox.Visibility = Visibility.Visible;
                ProcessGrid.Visibility = Visibility.Collapsed;
                OutputBox.Text = "Vui lòng chờ...";
                ProgressPanel.Visibility = Visibility.Visible;
                OperationProgress.Value = 0; ProgressPercent.Text = "0%"; ProgressLabel.Text = "Đang khởi chạy...";
                var progress = new Progress<string>(message =>
                {
                    var match = Regex.Match(message, @"^(\d{1,3})\|(.*)$");
                    if (match.Success && int.TryParse(match.Groups[1].Value, out var percent))
                    {
                        percent = Math.Clamp(percent, 0, 100);
                        OperationProgress.Value = percent; ProgressPercent.Text = $"{percent}%";
                        ProgressLabel.Text = RemoveInlinePercent(match.Groups[2].Value); StatusText.Text = "Đang thực hiện thao tác...";
                    }
                    else { ProgressLabel.Text = RemoveInlinePercent(message); StatusText.Text = "Đang thực hiện thao tác..."; }
                });
                var result = await action(progress);
                OperationProgress.Value = 100; ProgressPercent.Text = "100%";
                ShowOutput(result);
            }
            catch (Exception ex)
            {
                ShowOutput("THAO TÁC THẤT BẠI\r\n" + ex.Message + "\r\n\r\nNếu thao tác cần quyền hệ thống, hãy chạy Windows Toolkit bằng quyền Quản trị viên.");
            }
            finally { b.IsEnabled = true; }
        };
        ActionPanel.Children.Add(b);
    }
    private void OpenToolLink_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string link ||
            !Uri.TryCreate(link, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps)
        {
            ShowOutput("Không thể mở liên kết tải xuống không hợp lệ.");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            StatusText.Text = "Đã mở trang tải chính thức trong trình duyệt.";
        }
        catch (Exception ex)
        {
            ShowOutput("KHÔNG THỂ MỞ TRANG TẢI\r\n" + ex.Message);
        }
    }

    private void ShowDashboard()
    {
        SetPage("Tổng quan", "Theo dõi RAM, CPU, GPU và tình trạng SSD theo thời gian thực.", "Chọn một đồng hồ để mở chức năng tương ứng. Tối ưu RAM luôn hỏi trước khi đóng ứng dụng; CPU/GPU chỉ kiểm tra; ổ SSD dùng công cụ tối ưu phù hợp của Windows.");
        DashboardMeters.Visibility = Visibility.Visible;
        ToolsCenterPanel.Visibility = Visibility.Visible;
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
                    ProgressLabel.Text = RemoveInlinePercent(match.Groups[2].Value);
                    StatusText.Text = "Đang tối ưu ổ đĩa...";
                }
                else ProgressLabel.Text = RemoveInlinePercent(message);
            });
            var result = await _tools.OptimizeDrivesAsync(progress);
            ShowOutput(result);
        }
        catch (Exception ex) { ShowOutput("DRIVE OPTIMIZATION FAILED\r\n" + ex.Message); }
        finally { RefreshDashboard(); }
    }

    private void OptimizeRam()
    {
        var beforeMemoryReport = _diagnostics.GetDeepMemoryReport();
        var candidates = _tools.GetRamOptimizationCandidates();
        if (candidates.Count == 0)
        {
            ShowOutput(beforeMemoryReport + "\r\nNo eligible visible applications using at least 150 MB of RAM were found. No processes were changed.");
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

        var afterMemoryReport = _diagnostics.GetDeepMemoryReport();
        ShowOutput("===== BEFORE =====\r\n" + beforeMemoryReport + "\r\n===== AFTER =====\r\n" + afterMemoryReport + "\r\n" + report + "\r\nRESULTS\r\n" + (closed.Length == 0 ? "No applications were closed." : closed.ToString()) +
                   "\r\nWindows manages standby/cache memory automatically. A lower RAM percentage is not always better; do not close apps you need.");
        RefreshDashboard();
    }
    private void RefreshDashboard()
    {
        var m = _tools.GetMemory();
        SetMiniIndicator(MiniRamDot, MiniRamValue, $"{m.TotalGb:0.#} GB • {m.Percent:0}%", true);
        UpdateGauge(MainRamGauge, m.Percent, $"{m.Percent:0}%", $"{m.UsedGb:0.0} / {m.TotalGb:0.0} GB used");
        var cpu = _tools.GetCpuLoad();
        var cpuName = _tools.GetCpuName();
        SetMiniIndicator(MiniCpuDot, MiniCpuValue, $"{ShortHardwareName(cpuName)} • {cpu:0}%", true);
        UpdateGauge(MainCpuGauge, cpu, $"{cpu:0}%", string.Empty);
        MainCpuGauge.SecondaryText = cpuName;
        var gpuInfo = ReadNvidiaTelemetry();
        SetMiniIndicator(MiniGpuDot, MiniGpuValue, gpuInfo.Available ? $"{ShortHardwareName(gpuInfo.Name)} • {gpuInfo.Usage:0}%" : "GPU: N/A", gpuInfo.Available);
        UpdateGauge(MainGpuGauge, gpuInfo.Available ? gpuInfo.Usage : double.NaN, gpuInfo.Available ? $"{gpuInfo.Usage:0}%" : "N/A", string.Empty);
        MainGpuGauge.SecondaryText = gpuInfo.Name;
        SetMiniIndicator(MiniSsdDot, MiniSsdValue, BuildDiskMiniText(_cachedDiskSnapshot), _cachedDiskSnapshot.HealthAvailable);
        UpdateGauge(MainSsdGauge, _cachedDiskSnapshot.HealthAvailable ? _cachedDiskSnapshot.Health : double.NaN, _cachedDiskSnapshot.ValueText, _cachedDiskSnapshot.Detail);
        ApplyDiskGaugeText(MainSsdGauge, _cachedDiskSnapshot.Detail);
        MainSsdGauge.Label = _cachedDiskSnapshot.Label + " HEALTH";
        ProcessGrid.Visibility = Visibility.Collapsed;
        StatusText.Text = "Đã cập nhật • " + DateTime.Now.ToString("HH:mm:ss");
    }
    private static void UpdateGauge(CircularGauge gauge, double percent, string value, string detail)
    {
        gauge.Percent = Math.Clamp(percent, 0, 100);
        gauge.ValueText = value;
        gauge.DetailText = detail;
    }

    private static void SetMiniIndicator(System.Windows.Shapes.Ellipse indicator, TextBlock valueText, string value, bool available)
    {
        valueText.Text = value;
        indicator.Opacity = available ? 1.0 : 0.28;
    }

    private static string ShortHardwareName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "N/A";
        var normalized = Regex.Replace(name.Trim(), @"\s+", " ");
        return normalized.Length <= 23 ? normalized : normalized[..22] + "…";
    }

    private static string BuildDiskMiniText((bool HealthAvailable, double Health, string ValueText, string Detail, string Label) disk)
    {
        var model = disk.Detail.Split(" • ", 2, StringSplitOptions.None)[0];
        if (string.IsNullOrWhiteSpace(model)) model = disk.Label;
        var health = disk.HealthAvailable ? disk.ValueText : "N/A";
        return $"{ShortHardwareName(model)} • {health}";
    }

    private void RefreshNetworkSpeed()
    {
        try
        {
            long received = 0, sent = 0;
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                try
                {
                    var stats = adapter.GetIPv4Statistics();
                    received += stats.BytesReceived;
                    sent += stats.BytesSent;
                }
                catch { /* Ignore adapters that do not expose IPv4 counters. */ }
            }

            var now = DateTime.UtcNow;
            if (_lastNetworkSampleAt != DateTime.MinValue)
            {
                var seconds = (now - _lastNetworkSampleAt).TotalSeconds;
                if (seconds > 0)
                {
                    var downMbps = Math.Max(0, (received - _lastNetworkReceivedBytes) * 8d / seconds / 1_000_000d);
                    var upMbps = Math.Max(0, (sent - _lastNetworkSentBytes) * 8d / seconds / 1_000_000d);
                    NetworkDownloadText.Text = $"{downMbps:0.00} Mbps";
                    NetworkUploadText.Text = $"{upMbps:0.00} Mbps";
                }
            }
            _lastNetworkReceivedBytes = received;
            _lastNetworkSentBytes = sent;
            _lastNetworkSampleAt = now;
        }
        catch
        {
            NetworkDownloadText.Text = "N/A";
            NetworkUploadText.Text = "N/A";
        }
    }

    private static void ApplyDiskGaugeText(CircularGauge gauge, string detail)
    {
        var parts = detail.Split(" • ", 2, StringSplitOptions.None);
        gauge.SecondaryText = parts.Length == 2 ? parts[0] : string.Empty;

        // Keep the SSD model beneath the gauge, but hide the grey C:\ free-space caption.
        gauge.DetailText = string.Empty;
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
                var cpuTemperature = ReadCpuTemperature();
                var gpu = ReadNvidiaTelemetry();
                var disk = DateTime.UtcNow - _lastDiskSnapshotAt >= TimeSpan.FromSeconds(60) ? _tools.GetDashboardDiskSnapshot() : _cachedDiskSnapshot;
                return (memory, cpu, cpuTemperature, gpu, disk);
            });
            var m = snapshot.memory;
            SetMiniIndicator(MiniRamDot, MiniRamValue, $"{m.TotalGb:0.#} GB • {m.Percent:0}%", true);
            UpdateGauge(MainRamGauge, m.Percent, $"{m.Percent:0}%", $"{m.UsedGb:0.0} / {m.TotalGb:0.0} GB used");
            var cpuName = _tools.GetCpuName();
            SetMiniIndicator(MiniCpuDot, MiniCpuValue, $"{ShortHardwareName(cpuName)} • {snapshot.cpu:0}%", true);
            UpdateGauge(MainCpuGauge, snapshot.cpu, $"{snapshot.cpu:0}%", string.Empty);
            MainCpuGauge.SecondaryText = cpuName;
            var gpu = snapshot.gpu;
            _cachedDiskSnapshot = snapshot.disk;
            _lastDiskSnapshotAt = DateTime.UtcNow;
            var disk = snapshot.disk;
            SetMiniIndicator(MiniSsdDot, MiniSsdValue, BuildDiskMiniText(disk), disk.HealthAvailable);
            UpdateGauge(MainSsdGauge, disk.HealthAvailable ? disk.Health : double.NaN, disk.ValueText, disk.Detail);
            ApplyDiskGaugeText(MainSsdGauge, disk.Detail);
            MainSsdGauge.Label = disk.Label + " HEALTH";
            var gpuText = gpu.Available ? $"{gpu.Usage:0}%" : "N/A";
            SetMiniIndicator(MiniGpuDot, MiniGpuValue, gpu.Available ? $"{ShortHardwareName(gpu.Name)} • {gpuText}" : "GPU: N/A", gpu.Available);
            UpdateGauge(MainGpuGauge, gpu.Available ? gpu.Usage : double.NaN, gpuText, string.Empty);
            MainGpuGauge.SecondaryText = gpu.Name;
            RefreshNetworkSpeed();
        }
        catch (Exception ex) { StatusText.Text = "Live monitor: " + ex.Message; }
        finally { _metricsRefreshing = false; }
    }

    private string GetCpuHardwareDetail()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\\DESCRIPTION\\System\\CentralProcessor\\0");
            var cores = Convert.ToInt32(key?.GetValue("NumberOfCores") ?? 0);
            var threads = Convert.ToInt32(key?.GetValue("NumberOfLogicalProcessors") ?? Environment.ProcessorCount);
            var coreText = cores > 0 ? $"{cores}C/{threads}T" : $"{threads} logical threads";
            return $"{_tools.GetCpuSpeedText()} • {coreText} • {FormatCpuTemperature(ReadCpuTemperature())}";
        }
        catch { return $"{_tools.GetCpuSpeedText()} • {Environment.ProcessorCount} threads"; }
    }

    private static string FormatCpuTemperature(double temperature) =>
        double.IsFinite(temperature) ? $"{temperature:0} °C" : "N/A";

    private static double ReadCpuTemperature()
    {
        lock (CpuSensorLock)
        {
            try
            {
                if (!_cpuSensorComputerOpened)
                {
                    CpuSensorComputer.Open();
                    _cpuSensorComputerOpened = true;
                }

                var cpuTemperatures = new List<(string Name, double Value)>();
                var motherboardCpuTemperatures = new List<(string Name, double Value)>();

                // Some Intel boards expose the package temperature through the CPU
                // hardware node, while others expose it through the motherboard/Super-I/O node.
                foreach (var hardware in CpuSensorComputer.Hardware)
                {
                    if (hardware.HardwareType is not (HardwareType.Cpu or HardwareType.Motherboard))
                        continue;

                    try
                    {
                        hardware.Update();
                        var sensors = new List<ISensor>();
                        CollectCpuSensors(hardware, sensors);

                        foreach (var sensor in sensors)
                        {
                            if (sensor.SensorType != SensorType.Temperature || sensor.Value is not float rawValue)
                                continue;

                            var value = (double)rawValue;
                            if (!double.IsFinite(value) || value is < 20 or > 120)
                                continue;

                            var item = (sensor.Name, value);
                            if (hardware.HardwareType == HardwareType.Cpu)
                                cpuTemperatures.Add(item);
                            else if (sensor.Name.Contains("CPU", StringComparison.OrdinalIgnoreCase) ||
                                     sensor.Name.Contains("Package", StringComparison.OrdinalIgnoreCase))
                                motherboardCpuTemperatures.Add(item);
                        }
                    }
                    catch
                    {
                        // A failing motherboard sensor must not prevent reading CPU package sensors.
                    }
                }

                // Prefer the actual CPU package sensor, then CPU core sensors.
                var package = cpuTemperatures.FirstOrDefault(s =>
                    s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase));
                if (package.Value > 0) return package.Value;

                var cpuNamed = cpuTemperatures.FirstOrDefault(s =>
                    s.Name.Contains("CPU", StringComparison.OrdinalIgnoreCase));
                if (cpuNamed.Value > 0) return cpuNamed.Value;

                if (cpuTemperatures.Count > 0) return cpuTemperatures.Max(s => s.Value);
                if (motherboardCpuTemperatures.Count > 0) return motherboardCpuTemperatures.Max(s => s.Value);
            }
            catch
            {
                // Keep the dashboard alive when hardware telemetry is unavailable.
            }
        }

        return double.NaN;
    }

    private static void CollectCpuSensors(IHardware hardware, List<ISensor> sensors)
    {
        sensors.AddRange(hardware.Sensors);
        foreach (var subHardware in hardware.SubHardware)
        {
            subHardware.Update();
            CollectCpuSensors(subHardware, sensors);
        }
    }

    private sealed record GpuTelemetry(bool Available, string Name, string DriverVersion, double Usage, double Temperature, double MemoryUsed, double MemoryTotal);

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
                psi.ArgumentList.Add("--query-gpu=name,driver_version,utilization.gpu,temperature.gpu,memory.used,memory.total");
                psi.ArgumentList.Add("--format=csv,noheader,nounits");
                using var process = Process.Start(psi);
                if (process is null) continue;
                var outputTask = process.StandardOutput.ReadToEndAsync();
                if (!process.WaitForExit(1800)) { process.Kill(true); continue; }
                var output = outputTask.GetAwaiter().GetResult().Trim();
                var values = output.Split(',').Select(v => v.Trim()).ToArray();
                if (values.Length < 6) continue;
                var name = values[0];
                var driver = values[1];
                if (double.TryParse(values[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var usage) &&
                    double.TryParse(values[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var temp) &&
                    double.TryParse(values[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var used) &&
                    double.TryParse(values[5], NumberStyles.Float, CultureInfo.InvariantCulture, out var total))
                    return new(true, name, driver, Math.Clamp(usage, 0, 100), temp, used, total);
            }
            catch { }
        }
        return new(false, "NVIDIA GPU", "N/A", 0, 0, 0, 0);
    }

    private void Dashboard_Click(object s, RoutedEventArgs e) => ShowDashboard();
    private void Services_Click(object s, RoutedEventArgs e)
    {
        SetPage("Quản lý dịch vụ", "Ba bước: quét toàn bộ dịch vụ, kiểm tra dịch vụ tùy chọn và tối ưu tự động chỉ bằng một lần nhấn.", "Tối ưu tự động cần quyền Administrator. Ứng dụng chỉ tắt nhóm dịch vụ tùy chọn đã đánh giá, tự sao lưu và xác minh; dịch vụ lõi, bảo mật, mạng, âm thanh, driver, Windows Search, SysMain và Xbox/Game được giữ nguyên.");
        AddAsyncAction("1. QUÉT • Toàn bộ Windows Services", async progress => await Task.Run(() => _diagnostics.GetFullServiceInventory(progress)));
        AddAsyncAction("2. KIỂM TRA • Phân tích dịch vụ có thể tối ưu", async progress => await Task.Run(() =>
        {
            progress.Report("20|Đang đối chiếu danh sách dịch vụ tùy chọn và quan hệ phụ thuộc...");
            var result = _optimizer.CheckAutomaticServiceOptimization();
            progress.Report("100|Đã hoàn tất kiểm tra dịch vụ.");
            return result;
        }));
        AddAsyncAction("3. XỬ LÝ • TỐI ƯU TỰ ĐỘNG", async progress =>
        {
            if (!Confirm("Windows Toolkit sẽ tự động tắt các dịch vụ tùy chọn nằm trong danh sách an toàn (RemoteRegistry, Fax, RetailDemo, MapsBroker, WMPNetworkSvc) nếu chúng tồn tại và không có dịch vụ đang phụ thuộc. Cấu hình được sao lưu trước từng thay đổi. Không tắt dịch vụ lõi, bảo mật, mạng, âm thanh, driver, Windows Search, SysMain hoặc Xbox/Game. Tiếp tục?"))
                return "Đã hủy tối ưu. Không có dịch vụ nào bị thay đổi.";
            return await Task.Run(() => _optimizer.OptimizeOptionalServicesAutomatically(progress));
        }, true);
        AddAction("Khôi phục toàn bộ lần tối ưu tự động gần nhất", () =>
        {
            if (Confirm("Khôi phục cấu hình và trạng thái ban đầu của tất cả Services đã thay đổi trong lần tối ưu tự động gần nhất?"))
                ShowOutput(_optimizer.RestoreLatestAutomaticServiceOptimization());
        }, true);
    }
    private void Cleaner_Click(object s, RoutedEventArgs e)
    {
        SetPage("Dọn rác & bộ nhớ đệm", "Quét và dọn tệp tạm cùng bộ nhớ đệm của ứng dụng được hỗ trợ.", "Hãy đóng game, trình duyệt và Discord trước khi dọn. Cache sẽ được tạo lại khi cần nên lần mở game đầu tiên có thể tải chậm hơn. Không xóa cookie, mật khẩu, lịch sử duyệt web, dữ liệu game hay tài liệu cá nhân.");
        AddAsyncAction("Phân tích cache chuyên sâu theo ứng dụng", async progress => await Task.Run(() => _diagnostics.GetDeepCacheInventory(progress)));
        AddAsyncAction("Quét dung lượng cache hiện có", async progress => { progress.Report("10|Đang quét các thư mục tạm và cache..."); var result = await Task.Run(() => _tools.ScanCleanup(progress)); progress.Report("100|Đã quét xong."); return result; });
        AddAsyncAction("Dọn tệp tạm & cache an toàn (chỉ tệp cũ hơn 24 giờ)", async progress => { if (!Confirm("Chỉ xóa tệp cũ hơn 24 giờ trong TEMP, shader cache GPU và cache Discord. Không xóa cache trình duyệt, cookie, mật khẩu, profile, dữ liệu game hoặc file cá nhân. Tiếp tục?")) return "Đã hủy thao tác dọn dẹp."; return await Task.Run(() => _optimizer.CleanApprovedCaches(progress)); }, true);
        AddAction("Mở cài đặt Bộ nhớ Windows", () => Process.Start(new ProcessStartInfo("ms-settings:storagesense") { UseShellExecute = true }));
    }
    private void Gaming_Click(object s, RoutedEventArgs e)
    {
        SetPage("Game & đồ họa", "Quản lý thiết lập chơi game và dọn bộ nhớ đệm đồ họa.", "Game Mode và HAGS không đảm bảo tăng FPS trên mọi cấu hình. HAGS cần GPU/trình điều khiển tương thích và có thể yêu cầu khởi động lại Windows. Dọn cache chỉ xóa dữ liệu đệm có thể được tạo lại.");
        AddAction("Bật Game Mode", () => { if (Confirm("Bật tùy chọn Game Mode cho tài khoản Windows hiện tại?")) ShowOutput(_tools.SetGameMode()); });
        AddAction("Bật HAGS", () => { if (Confirm("Bật Hardware-Accelerated GPU Scheduling (HAGS)? Hiệu năng tùy thuộc GPU và trò chơi.")) ShowOutput(_tools.SetHags(true)); });
        AddAction("Đặt HAGS về mặc định", () => { if (Confirm("Xóa tùy chọn HAGS để Windows và trình điều khiển tự quyết định?")) ShowOutput(_tools.SetHags(false)); });
        AddAsyncAction("Dọn Cache GPU", async progress =>
        {
            if (!Confirm("Xóa DirectX Shader Cache và cache đồ họa NVIDIA? Hãy đóng game và ứng dụng 3D trước khi tiếp tục. Cache sẽ tự tạo lại khi cần.")) return "Đã hủy thao tác dọn cache GPU.";
            progress.Report("10|Đang kiểm tra các thư mục cache GPU...");
            var result = await Task.Run(() => _tools.ClearGpuCache(progress));
            progress.Report("100|Đã hoàn tất dọn cache GPU.");
            return result;
        }, true);
        AddAction("Bật Hibernate / Fast Startup", () => { if (Confirm("Bật chế độ ngủ đông và Fast Startup?")) ShowOutput(_tools.EnableFastStartup()); });
        AddAction("Mở cài đặt đồ họa Windows", () => Process.Start(new ProcessStartInfo("ms-settings:display-advancedgraphics") { UseShellExecute = true }));
    }
    private void Network_Click(object s, RoutedEventArgs e)
    {
        SetPage("Chẩn đoán mạng", "Kiểm tra adapter, IP, gateway, DNS, Internet HTTPS và khả năng truy cập Steam theo từng bước.", "Chẩn đoán trước khi sửa. Chỉ cân nhắc đổi DNS nếu có bằng chứng lỗi phân giải tên miền. DNS gốc được sao lưu; không tự reset Winsock/TCP-IP hoặc DHCP.");
        AddAsyncAction("Chẩn đoán mạng chuyên sâu (Adapter → Gateway → DNS → Internet → Steam)", async progress => await _diagnostics.DiagnoseNetworkAsync(progress));
        AddAction("Kiểm tra ping Google.com (cơ bản)", async () => ShowOutput(await _tools.NetworkTestAsync()));
        AddAction("Mở cài đặt mạng", () => Process.Start(new ProcessStartInfo("ms-settings:network-status") { UseShellExecute = true }));
        AddAsyncAction("Đặt DNS Cloudflare (chỉ dùng khi DNS lỗi)", async progress =>
        {
            if (!Confirm("Chỉ tiếp tục nếu bước chẩn đoán xác nhận lỗi DNS. Cấu hình DNS hiện tại sẽ được sao lưu và có thể cần khởi động lại Steam. Tiếp tục?")) return "Đã hủy thay đổi DNS.";
            progress.Report("20|Đang sao lưu DNS hiện tại và kiểm tra card mạng...");
            var result = await _diagnostics.ConfigureCloudflareDnsAsync();
            progress.Report("85|Đang kiểm tra lại phân giải DNS Steam...");
            var retest = await _diagnostics.DiagnoseNetworkAsync(progress);
            return result + "\r\n\r\n===== KIỂM TRA LẠI SAU KHI ĐỔI DNS =====\r\n" + retest;
        }, true);
        AddAsyncAction("Đặt DNS Google (chỉ dùng khi DNS lỗi)", async progress =>
        {
            if (!Confirm("Chỉ tiếp tục nếu bước chẩn đoán xác nhận lỗi DNS. DNS hiện tại sẽ được sao lưu và có thể cần khởi động lại Steam. Tiếp tục?")) return "Đã hủy thay đổi DNS.";
            progress.Report("20|Đang sao lưu DNS hiện tại và cấu hình Google DNS...");
            var result = await _tools.ConfigureGoogleDnsAsync();
            progress.Report("85|Đang kiểm tra lại phân giải DNS Steam...");
            var retest = await _diagnostics.DiagnoseNetworkAsync(progress);
            return result + "\r\n\r\n===== KIỂM TRA LẠI SAU KHI ĐỔI DNS =====\r\n" + retest;
        }, true);
    }
    private void Repair_Click(object s, RoutedEventArgs e)
    {
        SetPage("Sửa lỗi Windows", "Chạy DISM và System File Checker để kiểm tra, sửa chữa tệp hệ thống.", "Quá trình có thể kéo dài. Hãy cắm nguồn và không tắt máy giữa chừng. Tiến trình và kết quả được hiển thị trực tiếp trong ứng dụng; không tạo tệp nhật ký.");
        AddAsyncAction("Chạy DISM RestoreHealth + SFC", async progress =>
        {
            if (!Confirm("Run DISM /RestoreHealth followed by SFC /Scannow? This may take a long time. Keep the PC powered on.")) return "Repair cancelled by user.";
            return await _tools.RunSystemRepairAsync(progress);
        }, true);
    }
    private void Restore_Click(object s, RoutedEventArgs e)
    {
        SetPage("Trung tâm khôi phục", "Ba bước: quét bản sao lưu, kiểm tra khả năng khôi phục và hoàn tác tự động các thay đổi gần nhất do Windows Toolkit thực hiện.", "Chế độ tự động chỉ phục hồi các bản sao lưu trong phạm vi Windows Toolkit quản lý: cấu hình Services từ lần tối ưu tự động gần nhất và Registry HKCU Run. Không tự chạy System Restore, không xóa dữ liệu người dùng và không khôi phục bản sao lưu không xác định.");
        AddAsyncAction("1. QUÉT • Bản sao lưu và dữ liệu có thể khôi phục", async progress =>
        {
            progress.Report("15|Đang kiểm tra Startup và Registry...");
            var audit = await Task.Run(() => _diagnostics.GetStartupAndRegistryAudit(progress));
            progress.Report("100|Đã hoàn tất quét dữ liệu khôi phục.");
            return "KẾT QUẢ QUÉT TRUNG TÂM KHÔI PHỤC\r\n\r\n" + audit +
                   "\r\n\r\nCác bản sao lưu do ứng dụng tạo được lưu trong thư mục dữ liệu Windows Toolkit. Chọn Kiểm tra để xem phạm vi và rủi ro trước khi khôi phục.";
        });
        AddAsyncAction("2. KIỂM TRA • Đánh giá phạm vi khôi phục", async progress =>
        {
            progress.Report("20|Đang kiểm tra các mục Startup và Registry...");
            var audit = await Task.Run(() => _optimizer.AuditCurrentUserStartupEntries());
            progress.Report("70|Đang đối chiếu danh mục bản sao lưu...");
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WindowsToolkit");
            var backups = Directory.Exists(folder)
                ? Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
                    .Where(p => p.Contains("Backup", StringComparison.OrdinalIgnoreCase) || p.Contains("backup", StringComparison.OrdinalIgnoreCase))
                    .Select(p => new FileInfo(p))
                    .OrderByDescending(p => p.LastWriteTime)
                    .Take(40)
                    .Select(p => $"{p.LastWriteTime:yyyy-MM-dd HH:mm:ss} • {p.Length:N0} bytes • {Path.GetRelativePath(folder, p.FullName)}")
                    .ToArray()
                : Array.Empty<string>();
            progress.Report("100|Đã hoàn tất kiểm tra.");
            return "ĐÁNH GIÁ KHÔI PHỤC\r\n\r\n" + audit +
                   "\r\n\r\nBẢN SAO LƯU PHÁT HIỆN (tối đa 40 tệp mới nhất)\r\n" +
                   (backups.Length == 0 ? "Chưa tìm thấy tệp sao lưu trong thư mục dữ liệu mặc định." : string.Join("\r\n", backups)) +
                   "\r\n\r\nLưu ý: chỉ các bản sao lưu đúng định dạng và đúng phạm vi do Windows Toolkit tạo mới được phép tự động phục hồi.";
        });
        AddAsyncAction("3. XỬ LÝ • KHÔI PHỤC TỰ ĐỘNG", async progress =>
        {
            if (!Confirm("Windows Toolkit sẽ thử hoàn tác lần tối ưu Services tự động gần nhất và nhập lại Registry backup HKCU Run gần nhất do ứng dụng tạo. Thao tác có thể khôi phục mục Startup cũ; không tác động HKLM, dữ liệu cá nhân, file game hoặc điểm System Restore. Bạn có muốn tiếp tục?"))
                return "Đã hủy. Không có thay đổi nào được thực hiện.";
            return await Task.Run(() =>
            {
                var report = new StringBuilder("KẾT QUẢ KHÔI PHỤC TỰ ĐỘNG\r\n");
                progress.Report("10|Đang khôi phục cấu hình Services...");
                try { report.AppendLine(_optimizer.RestoreLatestAutomaticServiceOptimization()); }
                catch (Exception ex) { report.AppendLine("[LỖI SERVICES] " + ex.Message); }
                progress.Report("60|Đang khôi phục Registry HKCU Run...");
                try { report.AppendLine(_optimizer.RestoreLatestRegistryBackup()); }
                catch (Exception ex) { report.AppendLine("[LỖI REGISTRY] " + ex.Message); }
                progress.Report("100|Đã hoàn tất quy trình khôi phục.");
                report.AppendLine("Lưu ý: mục không có bản sao lưu hợp lệ sẽ được bỏ qua; hãy đọc từng kết quả ở trên.");
                return report.ToString();
            });
        }, true);
    }
    private void CpuFix_Click(object s, RoutedEventArgs e)
    {
        SetPage("Kiểm tra CPU", "Kiểm tra tải CPU và liệt kê các tiến trình đang sử dụng tài nguyên.", "Chức năng chỉ chẩn đoán, không tự ý dừng tiến trình hay dịch vụ. Dùng kết quả hiển thị để xác định ứng dụng gây tải CPU cao.");
        AddAsyncAction("Phân tích CPU chuyên sâu (lấy mẫu 1 giây)", async progress => await _diagnostics.GetDeepCpuReportAsync(progress));
        AddAction("Ghi nhận mốc hiệu năng trước tối ưu", () => ShowOutput(_optimizer.SavePerformanceBaseline()));
        AddAction("So sánh hiệu năng với mốc đã lưu", () => ShowOutput(_optimizer.ComparePerformanceToBaseline()));
        AddAction("Khuyến nghị tối ưu theo phần cứng", () => ShowOutput(_optimizer.GetHardwareOptimizationGuidance()));
        AddAction("Tạo báo cáo CPU / tiến trình cơ bản", () => ShowOutput(_tools.GetCpuReport()));
        AddAction("Mở Trình quản lý tác vụ", () => Process.Start("taskmgr.exe"));
    }
    private void Disk_Click(object s, RoutedEventArgs e)
    {
        SetPage("Sức khỏe & tối ưu ổ đĩa", "Kiểm tra tình trạng ổ đĩa, dung lượng và tối ưu HDD/SSD an toàn.", "Thông tin sức khỏe phụ thuộc bộ điều khiển và trình điều khiển ổ đĩa. Một số ổ USB, RAID hoặc ổ ảo không cung cấp đầy đủ dữ liệu SMART. Windows sẽ tự chọn chống phân mảnh cho HDD hoặc TRIM cho SSD khi được hỗ trợ.");
        AddAsyncAction("Kiểm tra sức khỏe ổ đĩa", async progress =>
        {
            progress.Report("15|Đang đọc thông tin sức khỏe ổ đĩa...");
            var report = await Task.Run(() => _tools.GetDiskHealthReport());
            progress.Report("100|Đã hoàn tất kiểm tra sức khỏe ổ đĩa.");
            return report;
        });
        AddAsyncAction("Tối ưu tất cả ổ đĩa cố định", async progress =>
        {
            if (!Confirm("Run Windows drive optimization on all ready fixed drives? Windows selects the appropriate operation for each drive type. Keep the PC powered on and do not interrupt the process."))
                return "Drive optimization cancelled by user.";
            return await _tools.OptimizeDrivesAsync(progress);
        }, true);
        AddAction("Mở Tối ưu ổ đĩa của Windows", () => Process.Start(new ProcessStartInfo("dfrgui.exe") { UseShellExecute = true }));
    }

    private void Drivers_Click(object s, RoutedEventArgs e)
    {
        var driverService = new DriverService();
        SetPage("Quét trình điều khiển", "Chỉ liệt kê thiết bị được Windows xác định là chưa cài trình điều khiển.", "Chức năng lọc theo mã lỗi 28 (chưa cài driver). Thiết bị đang hoạt động bình thường và cảnh báo khác sẽ không hiển thị. Chỉ tải driver từ trang hỗ trợ chính hãng; kiểm tra đúng model và phiên bản Windows trước khi cài.");
        AddAsyncAction("Quét driver còn thiếu", async progress =>
        {
            progress.Report("15|Đang kiểm tra thiết bị thiếu trình điều khiển...");
            var report = await Task.Run(() => driverService.CreateMissingDriverReport(progress));
            return report;
        });
        AddAction("Tải driver chính hãng", () =>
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
        AddAction("Cập nhật driver qua Windows", () => Process.Start(new ProcessStartInfo("ms-settings:windowsupdate-optionalupdates") { UseShellExecute = true }));
    }

    private void License_Click(object s, RoutedEventArgs e)
    {
        SetPage("Bản quyền & bảo mật", "Kiểm tra trạng thái kích hoạt Windows, Microsoft Office và một số dấu hiệu công cụ kích hoạt không chính thống.", "Chức năng chỉ đọc, không tự kích hoạt hay gỡ bản quyền. Nếu phát hiện khóa đáng ngờ đủ điều kiện xem xét, nút gỡ sẽ xuất hiện bên dưới thanh tiến trình và yêu cầu xác nhận riêng. Các loại giấy phép OEM, Retail, MAK và KMS hợp lệ được bảo vệ.");
        _pendingCrackCandidates.Clear();
        CrackUninstallPanel.Visibility = Visibility.Collapsed;

        AddAsyncAction("Kiểm tra bản quyền Windows & Office", async progress =>
        {
            progress.Report("10|Đang kiểm tra trạng thái kích hoạt Windows...");
            var report = await Task.Run(() => _tools.GetLicenseSecurityReport(progress));
            progress.Report("80|Đang kiểm tra dấu hiệu công cụ kích hoạt và khóa bản quyền cần xem xét...");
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
                progress.Report("100|Đã hoàn tất kiểm tra bản quyền; có mục cần xem xét.");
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

            progress.Report("100|Đã hoàn tất kiểm tra bản quyền Windows và Office.");
            return report;
        });
        AddAction("Active Key License", () =>
        {
            var dialog = new ActivationKeyWindow(_activation) { Owner = this };
            dialog.ShowDialog();
        });
        AddAction("Chẩn đoán & sửa lỗi kích hoạt Windows", () =>
        {
            var dialog = new ActivationDoctorWindow { Owner = this };
            dialog.ShowDialog();
        });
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

    private async Task CheckUpdatesQuietlyAsync()
    {
        try
        {
            var result = await _updater.CheckAsync();
            if (result.IsAvailable)
                StatusText.Text = $"Update available: {result.LatestVersion}";
        }
        catch { /* A temporary network/API failure must not prevent normal app use. */ }
    }

    private void SetUpdateInstallAvailability(bool available, string? latestVersion = null)
    {
        _updateAvailable = available;
        _latestUpdateVersion = available ? latestVersion : null;
        UpdateInstallButton.IsEnabled = available;
        UpdateInstallButton.ToolTip = available
            ? $"Tải và cài đặt Windows Toolkit phiên bản {_latestUpdateVersion}."
            : "Bạn đang sử dụng phiên bản mới nhất hoặc chưa kiểm tra được cập nhật.";
        ActionHint.Text = available
            ? $"Đã có phiên bản mới {_latestUpdateVersion}. Nút Tải Và Cài Đặt ở góc dưới bên phải đã sẵn sàng."
            : "Chưa có bản cập nhật mới. Nút Tải Và Cài Đặt sẽ được làm mờ.";
    }

    private async Task RefreshUpdateAvailabilityAsync()
    {
        try
        {
            var result = await _updater.CheckAsync();
            SetUpdateInstallAvailability(result.IsAvailable, result.LatestVersion);
            if (!result.IsAvailable)
                StatusText.Text = $"Bạn đang dùng phiên bản mới nhất • {result.CurrentVersion}";
        }
        catch (Exception ex)
        {
            SetUpdateInstallAvailability(false);
            ActionHint.Text = "Không thể kiểm tra cập nhật lúc này. Hãy thử lại bằng nút Kiểm tra cập nhật.";
            StatusText.Text = "Kiểm tra cập nhật không thành công.";
            App.WriteLog("Update availability check failed", ex);
        }
    }

    private readonly List<UserManagementRow> _userManagementRows = [];

    private async void UserManagement_Click(object sender, RoutedEventArgs e)
    {
        if (!string.Equals(_auth.CurrentProfile?.Role, "admin", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(_auth.CurrentProfile?.Status, "active", StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show("Chỉ ADMIN đang hoạt động mới được phép truy cập.", "Không đủ quyền", MessageBoxButton.OK, MessageBoxImage.Warning);
            UserManagementNavButton.Visibility = Visibility.Collapsed;
            return;
        }

        SetPage("Quản lý người dùng", "Quản lý tài khoản đăng ký và phân quyền ADMIN / VIP / USER.", "Chọn một hoặc nhiều tài khoản rồi áp dụng nâng VIP, hạ USER, BAN hoặc UNBAN. Các thao tác quan trọng được kiểm tra lại ở Supabase.");
        UserManagementHost.Visibility = Visibility.Visible;
        OutputBox.Visibility = Visibility.Collapsed;
        ProcessGrid.Visibility = Visibility.Collapsed;
        await LoadUserManagementAsync();
    }

    private async void ReloadUsers_Click(object sender, RoutedEventArgs e) => await LoadUserManagementAsync();

    private async Task LoadUserManagementAsync()
    {
        if (!string.Equals(_auth.CurrentProfile?.Role, "admin", StringComparison.OrdinalIgnoreCase))
        {
            UserManagementNavButton.Visibility = Visibility.Collapsed;
            UserManagementHost.Visibility = Visibility.Collapsed;
            return;
        }

        UserManagementStatus.Text = "Đang tải danh sách tài khoản từ Supabase...";
        try
        {
            var users = await _auth.GetAllUsersAsync();
            _userManagementRows.Clear();
            _userManagementRows.AddRange(users.Select(user => new UserManagementRow(user)));
            UserManagementGrid.ItemsSource = _userManagementRows;
            ApplyUserManagementFilters();
            UserManagementStatus.Text = $"Đã tải {users.Count:N0} tài khoản • Chọn các dòng cần thao tác.";
        }
        catch (Exception ex)
        {
            UserManagementStatus.Text = "Không thể tải danh sách: " + ex.Message;
        }
    }

    private void UserFilter_Changed(object sender, RoutedEventArgs e)
    {
        // ComboBox SelectionChanged may run from XAML EndInit before later controls exist.
        if (!_isUiInitialized) return;
        ApplyUserManagementFilters();
    }

    private void ApplyUserManagementFilters()
    {
        // Keep the simple text search; the Role and Status dropdown filters were removed.
        if (!_isUiInitialized || UserManagementGrid is null || UserSearchBox is null ||
            UserManagementGrid.ItemsSource is null)
            return;

        var search = UserSearchBox.Text?.Trim() ?? string.Empty;
        var view = System.Windows.Data.CollectionViewSource.GetDefaultView(UserManagementGrid.ItemsSource);
        view.Filter = item =>
        {
            if (item is not UserManagementRow row) return false;
            return search.Length == 0 ||
                row.Email.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                row.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase);
        };
        view.Refresh();
    }

    private void SelectAllUsers_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _userManagementRows) row.IsSelected = true;
        UserManagementGrid.Items.Refresh();
    }

    private async void UpgradeSelectedUsers_Click(object sender, RoutedEventArgs e) =>
        await ApplyBulkUserChangeAsync("nâng các tài khoản đã chọn lên VIP", "vip", null);

    private async void DowngradeSelectedUsers_Click(object sender, RoutedEventArgs e) =>
        await ApplyBulkUserChangeAsync("hạ các tài khoản đã chọn về USER", "user", null);

    private async void BanSelectedUsers_Click(object sender, RoutedEventArgs e) =>
        await ApplyBulkUserChangeAsync("khóa (BAN) các tài khoản đã chọn", null, "disabled");

    private async void UnbanSelectedUsers_Click(object sender, RoutedEventArgs e) =>
        await ApplyBulkUserChangeAsync("mở khóa (UNBAN) các tài khoản đã chọn", null, "active");

    private async Task ApplyBulkUserChangeAsync(string action, string? role, string? status)
    {
        var selected = _userManagementRows.Where(row => row.IsSelected).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show("Bạn chưa tick chọn tài khoản nào.", "User Management", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (MessageBox.Show($"Bạn có chắc muốn {action} ({selected.Count} tài khoản)?", "Xác nhận thao tác",
            MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

        var succeeded = 0;
        var failures = new List<string>();
        UserManagementStatus.Text = "Đang áp dụng thay đổi...";
        foreach (var row in selected)
        {
            try
            {
                await _auth.ManageUserAsync(row.Id, role, status);
                succeeded++;
            }
            catch (Exception ex)
            {
                failures.Add(row.Email + ": " + ex.Message);
            }
        }

        await LoadUserManagementAsync();
        UserManagementStatus.Text = $"Hoàn tất: {succeeded}/{selected.Count} tài khoản được cập nhật." +
            (failures.Count > 0 ? " Có " + failures.Count + " lỗi; xem thông báo bên dưới." : "");
        if (failures.Count > 0)
            MessageBox.Show(string.Join(Environment.NewLine + Environment.NewLine, failures.Take(8)), "Một số tài khoản chưa được cập nhật", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private sealed class UserManagementRow
    {
        public string Id { get; }
        public string Email { get; }
        public string DisplayName { get; }
        public string Role { get; }
        public string Status { get; }
        public string RoleDisplay => Role.ToUpperInvariant();
        public string StatusDisplay => Status == "active" ? "Hoạt động" : "Đã khóa";
        public string CreatedAtDisplay { get; }
        public string RoleUpdatedAtDisplay { get; }
        public bool IsSelected { get; set; }

        public UserManagementRow(AuthService.AuthProfile profile)
        {
            Id = profile.Id;
            Email = profile.Email;
            DisplayName = profile.DisplayName;
            Role = profile.Role.ToLowerInvariant();
            Status = profile.Status.ToLowerInvariant();
            CreatedAtDisplay = FormatDate(profile.CreatedAt);
            RoleUpdatedAtDisplay = FormatDate(profile.RoleUpdatedAt);
        }

        private static string FormatDate(string value)
        {
            if (DateTimeOffset.TryParse(value, out var date)) return date.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
            return "—";
        }
    }

    private async void Update_Click(object s, RoutedEventArgs e)
    {
        SetPage("Cập nhật ứng dụng", "Kiểm tra phiên bản Windows Toolkit mới được phát hành trên GitHub.", "Tệp cập nhật được tải từ GitHub Releases chính thức và xác minh mã SHA-256 trước khi cài đặt.");
        UpdateInstallButton.Visibility = Visibility.Visible;
        SetUpdateInstallAvailability(false);

        AddAsyncAction("Kiểm tra cập nhật", async progress =>
        {
            progress.Report("Đang kiểm tra bản phát hành trên GitHub...");
            var result = await _updater.CheckAsync();
            SetUpdateInstallAvailability(result.IsAvailable, result.LatestVersion);
            if (!result.IsAvailable)
                return $"Bạn đang sử dụng phiên bản mới nhất.\r\nPhiên bản hiện tại: {result.CurrentVersion}";
            return $"ĐÃ CÓ BẢN CẬP NHẬT\r\nPhiên bản hiện tại: {result.CurrentVersion}\r\nPhiên bản mới: {result.LatestVersion}\r\n\r\nGhi chú phát hành:\r\n{result.ReleaseNotes}";
        });

        // The user-triggered check above is the single source of truth for this page.
        // Avoid issuing a second GitHub request immediately after adding the action.
    }

    private async void UpdateInstall_Click(object sender, RoutedEventArgs e)
    {
        if (!_updateAvailable) return;

        UpdateInstallButton.IsEnabled = false;
        try
        {
            var result = await _updater.CheckAsync();
            SetUpdateInstallAvailability(result.IsAvailable, result.LatestVersion);
            if (!result.IsAvailable)
            {
                ShowOutput($"Bạn đang sử dụng phiên bản mới nhất ({result.CurrentVersion}).");
                return;
            }

            if (!Confirm($"Tải Windows Toolkit {result.LatestVersion} và cài đặt? Ứng dụng sẽ tự đóng rồi mở lại sau khi cập nhật."))
                return;

            OutputBox.Visibility = Visibility.Visible;
            ProcessGrid.Visibility = Visibility.Collapsed;
            ProgressPanel.Visibility = Visibility.Visible;
            OperationProgress.Value = 0;
            ProgressPercent.Text = "0%";
            ProgressLabel.Text = "Đang chuẩn bị tải bản cập nhật...";
            StatusText.Text = "Đang tải bản cập nhật...";

            var progress = new Progress<string>(message =>
            {
                // The dedicated ProgressPercent control is the only place that displays the numeric percentage.
                // Keep the status line descriptive so the same percentage is not shown twice.
                ProgressLabel.Text = "Đang tải bản cập nhật...";
                StatusText.Text = "Đang tải và xác minh bản cập nhật...";
                var match = Regex.Match(message, @"(\d{1,3})\s*%");
                if (match.Success && int.TryParse(match.Groups[1].Value, out var percent))
                {
                    percent = Math.Clamp(percent, 0, 100);
                    OperationProgress.Value = percent;
                    ProgressPercent.Text = $"{percent}%";
                }
            });

            var downloaded = await _updater.DownloadAndVerifyAsync(result, progress);
            OperationProgress.Value = 100;
            ProgressPercent.Text = "100%";
            ProgressLabel.Text = "Đã tải và xác minh SHA-256. Đang khởi chạy trình cài đặt...";
            _updater.LaunchInstaller(downloaded);
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            ProgressPanel.Visibility = Visibility.Visible;
            ProgressLabel.Text = "Cập nhật không thành công.";
            StatusText.Text = "Cập nhật thất bại.";
            ShowOutput("Không thể tải hoặc cài đặt bản cập nhật.\r\n" + ex.Message);
            await RefreshUpdateAvailabilityAsync();
        }
        finally
        {
            if (IsLoaded && _updateAvailable)
                UpdateInstallButton.IsEnabled = true;
        }
    }

    // Numeric progress is displayed only by ProgressPercent. Remove inline percentages
    // from descriptive labels so operations cannot render two competing percentage values.
    private static string RemoveInlinePercent(string message) =>
        Regex.Replace(message, @"\b\d{1,3}(?:[.,]\d+)?\s*%", "").Trim();

    private static bool Confirm(string message) => MessageBox.Show(message, "Windows Toolkit confirmation", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
}

using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace WindowsToolkit;

public partial class App : Application
{
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WindowsToolkit", "startup.log");

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            WriteLog("AppDomain unhandled exception", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            WriteLog("Unobserved task exception", args.Exception);
            args.SetObserved();
        };
        DispatcherUnhandledException += (_, args) =>
        {
            WriteLog("WPF dispatcher exception", args.Exception);
            MessageBox.Show(
                "Windows Toolkit gặp lỗi khi đang chạy. Chi tiết đã được lưu tại:\n" + LogPath +
                "\n\n" + args.Exception.Message,
                "Windows Toolkit - Application Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        try
        {
            var auth = new AuthService();
            AuthService.AuthProfile? profile = null;
            try
            {
                profile = await auth.TryRestoreSessionAsync();
            }
            catch (Exception ex)
            {
                WriteLog("Online session validation failed", ex);
                MessageBox.Show(
                    "Windows Toolkit yêu cầu kết nối Internet để xác thực phiên đăng nhập.\n\n" +
                    "Không thể xác thực với máy chủ. Hãy kiểm tra kết nối mạng rồi mở lại ứng dụng.\n\n" + ex.Message,
                    "Windows Toolkit • Online Login Required",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                Shutdown(-2);
                return;
            }

            if (profile is null)
            {
                var login = new LoginWindow(auth);
                MainWindow = login;
                if (login.ShowDialog() != true || auth.CurrentProfile is null)
                {
                    Shutdown();
                    return;
                }
                profile = auth.CurrentProfile;
            }

            var window = new MainWindow(auth, profile);
            MainWindow = window;
            window.Closed += (_, _) => Shutdown();
            window.Show();
        }
        catch (Exception ex)
        {
            WriteLog("Application startup failed", ex);
            MessageBox.Show(
                "Windows Toolkit không thể khởi động. Nhật ký lỗi đã được lưu tại:\n" + LogPath +
                "\n\nLỗi: " + ex.Message,
                "Windows Toolkit - Startup Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    internal static void WriteLog(string heading, Exception? exception)
    {
        try
        {
            var directory = Path.GetDirectoryName(LogPath)!;
            Directory.CreateDirectory(directory);
            var details = exception?.ToString() ?? "No exception details.";
            File.AppendAllText(LogPath,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {heading}{Environment.NewLine}{details}{Environment.NewLine}{new string('-', 72)}{Environment.NewLine}",
                Encoding.UTF8);
        }
        catch { }
    }
}
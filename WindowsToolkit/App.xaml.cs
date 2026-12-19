using System.IO;
using System.Text;
using System.Windows;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;
using System.Windows.Threading;

namespace WindowsToolkit;

public partial class App : Application
{
    private static readonly object LogLock = new();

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
                "Windows Toolkit gặp lỗi khi đang chạy. Chi tiết lỗi:\n\n" + args.Exception.Message +
                "\n\nNhật ký: " + LogFilePath,
                "Windows Toolkit - Application Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        try
        {
            var auth = new AuthService();
            AuthService.AuthProfile? profile = null;

            // A stale or damaged remembered session must never prevent the login window
            // from opening. AuthService also clears an unusable saved session.
            try
            {
                profile = await auth.TryRestoreSessionAsync();
            }
            catch (Exception ex)
            {
                WriteLog("Session restore failed; continuing to login screen", ex);
                profile = null;
                MessageBox.Show(
                    "Không thể khôi phục phiên đăng nhập đã lưu. Windows Toolkit sẽ chuyển về màn hình đăng nhập.\n\n" +
                    "Nếu lỗi tiếp tục xuất hiện, hãy gửi nhật ký cho nhà phát triển.\n\n" +
                    "Nhật ký: " + LogFilePath,
                    "Windows Toolkit - Session Recovery",
                    MessageBoxButton.OK, MessageBoxImage.Information);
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
                "Windows Toolkit không thể khởi động. Chi tiết lỗi:\n\n" + ex.Message +
                "\n\nNhật ký đầy đủ: " + LogFilePath,
                "Windows Toolkit - Startup Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    private static string LogDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WindowsToolkit", "Logs");

    private static string LogFilePath => Path.Combine(LogDirectory, "startup.log");

    internal static void WriteLog(string heading, Exception? exception)
    {
        try
        {
            lock (LogLock)
            {
                Directory.CreateDirectory(LogDirectory);
                var entry = new StringBuilder()
                    .AppendLine("============================================================")
                    .AppendLine(DateTimeOffset.Now.ToString("O"))
                    .AppendLine(heading);
                if (exception is not null)
                    entry.AppendLine(exception.ToString());
                File.AppendAllText(LogFilePath, entry.AppendLine().ToString(), Encoding.UTF8);
            }
        }
        catch
        {
            // Logging must never become a second startup failure.
        }
    }
}

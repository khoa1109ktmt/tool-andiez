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

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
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
            var window = new MainWindow();
            MainWindow = window;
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

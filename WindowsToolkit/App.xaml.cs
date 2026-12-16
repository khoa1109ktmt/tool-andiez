using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace WindowsToolkit;

public partial class App : Application
{
    // Không ghi nhật ký ra đĩa. Lỗi khởi động được thông báo trực tiếp cho người dùng.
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
                "Windows Toolkit gặp lỗi khi đang chạy. Chi tiết lỗi:\n\n" + args.Exception.Message,
                "Windows Toolkit • Thông báo lỗi",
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
                "Windows Toolkit không thể khởi động.\n\nChi tiết lỗi: " + ex.Message,
                "Windows Toolkit • Lỗi khởi động",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    internal static void WriteLog(string heading, Exception? exception)
    {
        // Giữ phương thức tương thích với các điểm gọi cũ nhưng tuyệt đối không tạo tệp nhật ký.
    }
}

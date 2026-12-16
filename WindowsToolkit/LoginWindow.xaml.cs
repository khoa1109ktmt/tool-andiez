using System.Windows;
using System.Windows.Input;

namespace WindowsToolkit;

public partial class LoginWindow : Window
{
    private readonly AuthService _auth;
    private bool _registerMode;
    private bool _busy;

    public LoginWindow(AuthService auth)
    {
        InitializeComponent();
        _auth = auth;
        ContentRendered += (_, _) => App.WriteLog("LoginWindow content rendered successfully", null);
        Loaded += (_, _) =>
        {
            if (!_auth.IsConfigured)
                StatusText.Text = "Cần cấu hình Supabase trước khi đăng nhập. File cấu hình sẽ được tạo tại:\r\n" + _auth.ConfigurationPath;
            EmailInput.Focus();
        };
    }

    private void Mode_Click(object sender, RoutedEventArgs e)
    {
        _registerMode = !_registerMode;
        DisplayNamePanel.Visibility = _registerMode ? Visibility.Visible : Visibility.Collapsed;
        ConfirmPasswordPanel.Visibility = _registerMode ? Visibility.Visible : Visibility.Collapsed;
        ForgotButton.Visibility = _registerMode ? Visibility.Collapsed : Visibility.Visible;
        RememberDeviceCheck.Visibility = Visibility.Visible;
        HeadingText.Text = _registerMode ? "Create account" : "Welcome back";
        SubmitButton.Content = _registerMode ? "TẠO TÀI KHOẢN" : "ĐĂNG NHẬP";
        ModeButton.Content = _registerMode ? "Đã có tài khoản? Đăng nhập" : "Chưa có tài khoản? Đăng ký";
        StatusText.Text = "";
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _busy) return;
        e.Handled = true;
        Submit_Click(SubmitButton, new RoutedEventArgs());
    }

    private async void Submit_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var email = EmailInput.Text.Trim();
        var password = PasswordInput.Password;

        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
        {
            StatusText.Text = "Vui lòng nhập địa chỉ email hợp lệ.";
            EmailInput.Focus();
            return;
        }
        if (password.Length < 8)
        {
            StatusText.Text = "Mật khẩu phải có ít nhất 8 ký tự.";
            PasswordInput.Focus();
            return;
        }
        if (_registerMode && string.IsNullOrWhiteSpace(DisplayNameInput.Text))
        {
            StatusText.Text = "Vui lòng nhập tên hiển thị.";
            DisplayNameInput.Focus();
            return;
        }
        if (_registerMode && password != ConfirmPasswordInput.Password)
        {
            StatusText.Text = "Mật khẩu xác nhận không khớp.";
            ConfirmPasswordInput.Focus();
            return;
        }

        SetBusy(true);
        // Force WPF to apply the collapsed action area before starting network I/O.
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
        var progress = new Progress<AuthProgress>(p =>
        {
            LoginProgress.Value = p.Percent;
            ProgressPercent.Text = p.Percent + "%";
            ProgressMessage.Text = p.Message;
        });
        try
        {
            if (_registerMode)
            {
                var signedIn = await _auth.SignUpAsync(
                    DisplayNameInput.Text, email, password,
                    RememberDeviceCheck.IsChecked == true, progress);
                if (!signedIn)
                {
                    StatusText.Text = "Đăng ký thành công. Hãy kiểm tra email để xác nhận tài khoản, sau đó quay lại đăng nhập.";
                    return;
                }
            }
            else
            {
                await _auth.SignInAsync(email, password,
                    RememberDeviceCheck.IsChecked == true, progress);
            }

            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
        finally { SetBusy(false); }
    }

    private async void Forgot_Click(object sender, RoutedEventArgs e)
    {
        var email = EmailInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
        {
            StatusText.Text = "Nhập email trước khi yêu cầu đặt lại mật khẩu.";
            return;
        }
        if (_busy) return;
        SetBusy(true);
        try
        {
            await _auth.SendPasswordResetAsync(email);
            StatusText.Text = "Đã gửi yêu cầu đặt lại mật khẩu. Hãy kiểm tra hộp thư email.";
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally { SetBusy(false); }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        ProgressPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ActionButtonsPanel.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        // Keep the processing view minimal: account fields and live progress only.
        BrandText.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        HeadingText.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        SubtitleText.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        DisplayNamePanel.Visibility = busy || !_registerMode ? Visibility.Collapsed : Visibility.Visible;
        ConfirmPasswordPanel.Visibility = busy || !_registerMode ? Visibility.Collapsed : Visibility.Visible;
        RememberDeviceCheck.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        StatusText.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        FooterText.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        EmailInput.IsEnabled = !busy;
        PasswordInput.IsEnabled = !busy;
        DisplayNameInput.IsEnabled = !busy;
        ConfirmPasswordInput.IsEnabled = !busy;
        if (busy)
        {
            LoginProgress.Value = 0;
            ProgressPercent.Text = "0%";
            ProgressMessage.Text = "Đang chuẩn bị...";
            StatusText.Text = "";
        }
        SubmitButton.IsEnabled = !busy;
        ForgotButton.IsEnabled = !busy;
        ModeButton.IsEnabled = !busy;
        RememberDeviceCheck.IsEnabled = !busy;
        SubmitButton.Content = _registerMode ? "TẠO TÀI KHOẢN" : "ĐĂNG NHẬP";
    }
}
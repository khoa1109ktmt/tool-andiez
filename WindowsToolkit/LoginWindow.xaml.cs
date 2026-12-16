using System.Net;
using System.Windows;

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
        };
    }

    private void Mode_Click(object sender, RoutedEventArgs e)
    {
        _registerMode = !_registerMode;
        DisplayNamePanel.Visibility = _registerMode ? Visibility.Visible : Visibility.Collapsed;
        ConfirmPasswordPanel.Visibility = _registerMode ? Visibility.Visible : Visibility.Collapsed;
        ForgotButton.Visibility = _registerMode ? Visibility.Collapsed : Visibility.Visible;
        HeadingText.Text = _registerMode ? "Create account" : "Welcome back";
        SubmitButton.Content = _registerMode ? "TẠO TÀI KHOẢN" : "ĐĂNG NHẬP";
        ModeButton.Content = _registerMode ? "Đã có tài khoản? Đăng nhập" : "Chưa có tài khoản? Đăng ký";
        StatusText.Text = "";
    }

    private async void Submit_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var email = EmailInput.Text.Trim();
        var password = PasswordInput.Password;

        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
        {
            StatusText.Text = "Vui lòng nhập địa chỉ email hợp lệ.";
            return;
        }
        if (password.Length < 8)
        {
            StatusText.Text = "Mật khẩu phải có ít nhất 8 ký tự.";
            return;
        }
        if (_registerMode && string.IsNullOrWhiteSpace(DisplayNameInput.Text))
        {
            StatusText.Text = "Vui lòng nhập tên hiển thị.";
            return;
        }
        if (_registerMode && password != ConfirmPasswordInput.Password)
        {
            StatusText.Text = "Mật khẩu xác nhận không khớp.";
            return;
        }

        SetBusy(true);
        try
        {
            if (_registerMode)
            {
                var signedIn = await _auth.SignUpAsync(DisplayNameInput.Text, email, password);
                if (!signedIn)
                {
                    StatusText.Text = "Đăng ký thành công. Hãy kiểm tra email để xác nhận tài khoản, sau đó quay lại đăng nhập.";
                    return;
                }
            }
            else
            {
                await _auth.SignInAsync(email, password);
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
        SubmitButton.IsEnabled = !busy;
        ForgotButton.IsEnabled = !busy;
        ModeButton.IsEnabled = !busy;
        SubmitButton.Content = busy ? "ĐANG XỬ LÝ..." : (_registerMode ? "TẠO TÀI KHOẢN" : "ĐĂNG NHẬP");
    }
}
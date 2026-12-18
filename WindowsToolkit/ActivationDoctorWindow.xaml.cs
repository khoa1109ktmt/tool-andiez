using System.Windows;

namespace WindowsToolkit;

public partial class ActivationDoctorWindow : Window
{
    private readonly WindowsActivationDoctorService _doctor = new();
    private WindowsActivationDoctorService.DiagnosisResult? _lastDiagnosis;
    private bool _busy;

    public ActivationDoctorWindow()
    {
        InitializeComponent();
    }

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        SetBusy(true);
        ProgressBar.Value = 0;
        ReportBox.Text = "Đang thu thập dữ liệu...";
        try
        {
            var progress = new Progress<string>(UpdateProgress);
            var result = await Task.Run(() => _doctor.Diagnose(progress));
            _lastDiagnosis = result;
            EditionText.Text = result.ProductName + " • " + result.Edition;
            VersionText.Text = "Version: " + result.Version + " • Channel: " + result.Channel;
            StatusText.Text = result.LicenseStatus;
            ErrorText.Text = "Error: " + (string.IsNullOrWhiteSpace(result.ErrorCode) ? "Không tìm thấy" : result.ErrorCode);
            ReportBox.Text = result.Summary + Environment.NewLine + Environment.NewLine + result.Findings;
            ReportPathText.Text = "Báo cáo: " + result.ReportPath;
            RepairButton.IsEnabled = result.LicenseStatus != "Licensed" && result.IsAdmin;
            if (!result.IsAdmin)
                ProgressText.Text = "Hãy đóng ứng dụng và chạy bằng quyền Administrator để sửa lỗi.";
            else
                ProgressText.Text = result.LicenseStatus == "Licensed"
                    ? "Windows đã Licensed. Không cần sửa chữa."
                    : "Đã quét xong. Bạn có thể chạy sửa chữa an toàn.";
        }
        catch (Exception ex)
        {
            ReportBox.Text = "Không thể hoàn tất chẩn đoán.\r\n" + ex;
            ProgressText.Text = "Chẩn đoán thất bại.";
        }
        finally { SetBusy(false); }
    }

    private async void Repair_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _lastDiagnosis is null) return;
        if (_lastDiagnosis.LicenseStatus == "Licensed")
        {
            System.Windows.MessageBox.Show(this, "Windows đã báo Licensed. Không cần chạy sửa chữa.",
                "Windows Toolkit", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var answer = System.Windows.MessageBox.Show(this,
            "Windows Toolkit sẽ thực hiện các bước sau:\r\n\r\n" +
            "• Khởi động dịch vụ Software Protection nếu đang dừng.\r\n" +
            "• Yêu cầu đồng bộ thời gian Windows.\r\n" +
            "• Dùng slmgr /rilc để cài đặt lại các license file gốc có sẵn trong Windows.\r\n" +
            "• Yêu cầu Windows kích hoạt trực tuyến bằng key hiện có.\r\n\r\n" +
            "Không xóa Product Key, không sửa KMS server, không xóa tokens.dat và không bỏ qua bản quyền.\r\n\r\n" +
            "Bạn có muốn tiếp tục không?",
            "Windows Toolkit • Xác nhận sửa chữa",
            MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;

        SetBusy(true);
        RepairButton.IsEnabled = false;
        try
        {
            var progress = new Progress<string>(UpdateProgress);
            var result = await Task.Run(() => _doctor.Repair(progress));
            ReportBox.Text = result.Summary + Environment.NewLine + Environment.NewLine + result.Details;
            ReportPathText.Text = "Báo cáo: " + result.ReportPath;
            StatusText.Text = result.FinalStatus;
            System.Windows.MessageBox.Show(this,
                result.Summary + "\r\n\r\nTrạng thái cuối: " + result.FinalStatus +
                "\r\n\r\nBáo cáo: " + result.ReportPath,
                result.Success ? "Windows Toolkit • Đã sửa thành công" : "Windows Toolkit • Cần xử lý thêm",
                MessageBoxButton.OK,
                result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            ReportBox.Text += Environment.NewLine + Environment.NewLine + "REPAIR ERROR: " + ex;
        }
        finally
        {
            SetBusy(false);
            RepairButton.IsEnabled = _lastDiagnosis is not null &&
                _lastDiagnosis.LicenseStatus != "Licensed" && _lastDiagnosis.IsAdmin;
        }
    }

    private void UpdateProgress(string message)
    {
        var parts = message.Split('|', 2);
        if (parts.Length == 2 && double.TryParse(parts[0], out var value))
        {
            ProgressBar.Value = Math.Clamp(value, 0, 100);
            ProgressText.Text = parts[1];
        }
        else ProgressText.Text = message;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        ScanButton.IsEnabled = !busy;
        RepairButton.IsEnabled = !busy && _lastDiagnosis is not null &&
            _lastDiagnosis.LicenseStatus != "Licensed" && _lastDiagnosis.IsAdmin;
        if (busy) ProgressBar.Value = Math.Max(ProgressBar.Value, 1);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}

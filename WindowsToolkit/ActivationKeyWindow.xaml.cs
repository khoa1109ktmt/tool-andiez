using System.Windows;

namespace WindowsToolkit;

public partial class ActivationKeyWindow : Window
{
    private readonly WindowsActivationService _activation;

    public ActivationKeyWindow(WindowsActivationService activation)
    {
        InitializeComponent();
        _activation = activation;
        Loaded += async (_, _) => await LoadSnapshotAsync();
    }

    private async Task LoadSnapshotAsync()
    {
        try
        {
            var snapshot = await Task.Run(_activation.GetSnapshot);
            EditionText.Text = $"{snapshot.ProductName} • {snapshot.Edition}";
            VersionText.Text = $"Display version: {snapshot.DisplayVersion}";
            LicenseStatusText.Text = snapshot.LicenseStatus;
            ChannelText.Text = "Channel: " + snapshot.LicenseChannel;
            OemInfoText.Text = snapshot.OemKeyAvailable
                ? "Đã tìm thấy OEM Key trong BIOS/UEFI."
                : "Không tìm thấy OEM Key trong BIOS/UEFI.";
            UseOemKeyButton.IsEnabled = snapshot.OemKeyAvailable;
            if (!string.IsNullOrWhiteSpace(snapshot.DiagnosticNote))
                ProgressText.Text = snapshot.DiagnosticNote;
        }
        catch (Exception ex)
        {
            ProgressText.Text = "Không thể đọc đầy đủ thông tin bản quyền: " + ex.Message;
        }
    }

    private void UseOemKey_Click(object sender, RoutedEventArgs e)
    {
        var key = _activation.GetBiosOemProductKey();
        if (string.IsNullOrWhiteSpace(key))
        {
            System.Windows.MessageBox.Show(this, "Không tìm thấy OEM Product Key hợp lệ trong BIOS/UEFI.",
                "Windows Toolkit • OEM Key", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        ProductKeyBox.Password = key;
        ProgressText.Text = "Đã nạp OEM Key vào ô nhập. Key không được hiển thị hoặc ghi vào báo cáo đầy đủ.";
    }

    private async void Activate_Click(object sender, RoutedEventArgs e)
    {
        var key = ProductKeyBox.Password;
        if (string.IsNullOrWhiteSpace(key))
        {
            System.Windows.MessageBox.Show(this, "Vui lòng nhập Product Key hoặc chọn OEM Key trong BIOS/UEFI.",
                "Windows Toolkit • Thiếu Product Key", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ActivateButton.IsEnabled = false;
        UseOemKeyButton.IsEnabled = false;
        ProductKeyBox.IsEnabled = false;
        ActivationProgress.Value = 5;
        ProgressText.Text = "Đang chuẩn bị kích hoạt...";
        ReportPathText.Text = "";

        var progress = new Progress<string>(message =>
        {
            var parts = message.Split('|', 2);
            if (parts.Length == 2)
            {
                if (double.TryParse(parts[0], out var value))
                    ActivationProgress.Value = Math.Clamp(value, 0, 100);
                ProgressText.Text = parts[1];
            }
            else
            {
                ProgressText.Text = message;
            }
        });

        try
        {
            var result = await Task.Run(() => _activation.ActivateProductKey(key, progress));
            ActivationProgress.Value = 100;
            ReportPathText.Text = "Báo cáo: " + result.ReportPath;

            var detail =
                $"{result.Summary}\n\n" +
                $"Windows: {result.ProductName}\n" +
                $"Edition: {result.Edition}\n" +
                $"License Channel: {result.LicenseChannel}\n" +
                $"Activation: {result.LicenseStatus}\n" +
                $"Product Key: *****-{result.LastFive}\n" +
                $"Error Code: {(string.IsNullOrWhiteSpace(result.ErrorCode) ? "None" : result.ErrorCode)}\n\n" +
                $"Báo cáo: {result.ReportPath}";

            System.Windows.MessageBox.Show(this, detail,
                result.Success ? "Windows Toolkit • Activation Successful" : "Windows Toolkit • Activation Failed",
                MessageBoxButton.OK,
                result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);

            ProgressText.Text = result.Success
                ? "Windows đã được kích hoạt và xác minh thành công."
                : "Kích hoạt chưa thành công. Hãy xem mã lỗi và báo cáo.";
            LicenseStatusText.Text = result.LicenseStatus;
            ChannelText.Text = "Channel: " + result.LicenseChannel;
            ProductKeyBox.Clear();
        }
        catch (Exception ex)
        {
            ProgressText.Text = "Lỗi khi kích hoạt: " + ex.Message;
            System.Windows.MessageBox.Show(this, ex.Message, "Windows Toolkit • Activation Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            ActivateButton.IsEnabled = true;
            ProductKeyBox.IsEnabled = true;
            UseOemKeyButton.IsEnabled = true;
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}

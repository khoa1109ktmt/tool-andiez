# ANDIEZ RAM Care – Advanced Edition

Công cụ BAT bảo trì và tinh chỉnh Windows 10, hướng tới máy có 8 GB RAM.

## Tính năng
- Theo dõi RAM và tiến trình sử dụng nhiều bộ nhớ.
- **Tự động áp dụng cấu hình Services ngay khi mở BAT** (không cần vào menu Services).
- Sao lưu Registry service keys gốc một lần trước lần thay đổi đầu tiên; không ghi đè backup gốc ở các lần chạy sau.
- Với dịch vụ đặt Disabled, BAT gửi lệnh dừng nếu dịch vụ đang chạy.
- Tắt Background Apps ở phạm vi tài khoản Windows hiện tại.
- Mở Startup Apps để quản lý ứng dụng khởi động.
- Dọn thư mục TEMP của tài khoản hiện tại.
- Mở công cụ Visual Effects.

## Dịch vụ được giữ nguyên
**Print Spooler (`Spooler`) tuyệt đối không bị thay đổi.** Script không cấu hình, dừng hoặc chỉnh Registry dịch vụ này.

Windows Update, Microsoft Defender, Windows Audio, DHCP, DNS, RPC và Pagefile cũng được giữ nguyên.

## Services được cấu hình tự động
| Service | Thiết lập |
|---|---|
| SysMain | Disabled, gửi lệnh Stop nếu đang chạy |
| Windows Search (WSearch) | Manual |
| Fax | Disabled, gửi lệnh Stop nếu đang chạy |
| Remote Registry | Disabled, gửi lệnh Stop nếu đang chạy |
| Retail Demo (RetailDemo) | Disabled, gửi lệnh Stop nếu đang chạy |
| Downloaded Maps Manager (MapsBroker) | Manual |
| Windows Media Player Network Sharing (WMPNetworkSvc) | Manual |

Dịch vụ không tồn tại sẽ được bỏ qua. Xbox services không bị tự động tắt để tránh ảnh hưởng Xbox app / Game Pass.

## Cách dùng
1. Tải `ANDIEZ_RAM_Care_Advanced.bat`.
2. Nhấn chuột phải → **Run as administrator**.
3. Khi mở file, BAT tự động sao lưu (nếu chưa có backup gốc) và áp dụng cấu hình Services.
4. Sau đó menu chính xuất hiện để bạn chọn các chức năng khác.
5. Backup gốc lưu tại `%ProgramData%\ANDIEZ\RAMCare\Services_Baseline`.

Khôi phục Startup Type bằng cách chạy `RESTORE_SERVICES.bat` trong thư mục backup gốc bằng quyền Administrator. Việc import Registry khôi phục cấu hình Startup Type; có thể cần khởi động lại Windows. Script Restore không tự khởi động lại các dịch vụ đã dừng.

Khôi phục Background Apps bằng cách import file `BackgroundApps_*.reg` tương ứng.

## Lưu ý
- Chỉ áp dụng Services khi chạy bằng quyền Administrator.
- Không cam kết tăng một mức RAM cố định hoặc tăng FPS.
- Tắt SysMain không phải lúc nào cũng cải thiện hiệu năng; hãy kiểm tra thực tế và khôi phục nếu tải ứng dụng/game chậm hơn.
- Windows tự quản lý RAM cache và có thể thu hồi khi ứng dụng cần.
- Nên tạo điểm khôi phục hệ thống thủ công trước khi tinh chỉnh.
- Không chạy trên máy công ty nếu chưa được quản trị viên cho phép.

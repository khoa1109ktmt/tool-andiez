# ANDIEZ RAM Care – Advanced Edition

Công cụ BAT bảo trì và tinh chỉnh Windows 10, hướng tới máy có 8 GB RAM.

## Tính năng
- Theo dõi RAM và tiến trình sử dụng nhiều bộ nhớ.
- Tinh chỉnh một nhóm Windows Services tùy chọn.
- Tắt Background Apps ở phạm vi tài khoản Windows hiện tại.
- Mở Startup Apps để quản lý ứng dụng khởi động.
- Dọn thư mục TEMP của tài khoản hiện tại.
- Mở công cụ Visual Effects.
- Sao lưu Registry service keys trước khi thay đổi; tạo script khôi phục Startup Type.

## Dịch vụ được giữ nguyên
**Print Spooler (\`Spooler\`) tuyệt đối không bị thay đổi.** Script không cấu hình, dừng hoặc chỉnh Registry dịch vụ này.

Windows Update, Microsoft Defender, Windows Audio, DHCP, DNS, RPC và Pagefile cũng được giữ nguyên.

## Services có thể tinh chỉnh
| Service | Thiết lập |
|---|---|
| SysMain | Disabled |
| Windows Search (WSearch) | Manual |
| Fax | Disabled |
| Remote Registry | Disabled |
| Retail Demo (RetailDemo) | Disabled |
| Downloaded Maps Manager (MapsBroker) | Manual |
| Windows Media Player Network Sharing (WMPNetworkSvc) | Manual |

Dịch vụ không tồn tại sẽ được bỏ qua. Xbox services không bị tự động tắt để tránh ảnh hưởng Xbox app / Game Pass.

## Cách dùng
1. Tải \`ANDIEZ_RAM_Care_Advanced.bat\`.
2. Nhấn chuột phải → **Run as administrator**.
3. Chọn từng chức năng trong menu.
4. Với Services, đọc danh sách và xác nhận trước khi áp dụng.
5. Backup lưu tại \`%ProgramData%\ANDIEZ\RAMCare\`.

Khôi phục Startup Type bằng cách chạy \`RESTORE_SERVICES.bat\` trong thư mục backup tương ứng bằng quyền Administrator. Có thể cần khởi động lại Windows.

Khôi phục Background Apps bằng cách import file \`BackgroundApps_*.reg\` tương ứng.

## Lưu ý
- Không cam kết tăng một mức RAM cố định hoặc tăng FPS.
- Tắt SysMain không phải lúc nào cũng cải thiện hiệu năng; hãy kiểm tra thực tế và khôi phục nếu tải ứng dụng/game chậm hơn.
- Windows tự quản lý RAM cache và có thể thu hồi khi ứng dụng cần.
- Nên tạo điểm khôi phục hệ thống thủ công trước khi tinh chỉnh.
- Không chạy trên máy công ty nếu chưa được quản trị viên cho phép.

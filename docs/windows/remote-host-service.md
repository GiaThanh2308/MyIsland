# Vận hành MyIsland.RemoteHost: Wake-on-LAN & Windows Service (Phase 5 Core)

Tài liệu này mô tả cách tách nền `RemoteHost` khỏi cửa sổ WPF (`MyIsland.exe`), cách vận hành Wake-on-LAN (WoL) và các giới hạn bảo mật bắt buộc khi máy khóa mật khẩu hoặc chạy dưới dạng Windows Service (Session 0). Xem đặc tả REST/WS v1 đầy đủ tại [remote-companion.md](remote-companion.md).

## 1. Kiến trúc tách nền (`RemoteHost`)

Toàn bộ phần nền của Remote Companion nằm trong `src/MyIsland/Modules/Remote/Core/` (không tham chiếu `System.Windows` hay WPF):

| Thành phần | Trách nhiệm |
| --- | --- |
| `RemoteHost` | Tiến trình/lớp headless điều phối HTTP/1.1 + WebSocket v1, `PairingService`, `FileAccessService`, `SessionRunnerService`, `RemoteHostCommandQueue`, `WakeOnLanService`. Cung cấp `RunHeadlessAsync(CancellationToken)`. |
| `RemoteHostCommandQueue` | Hàng đợi lệnh FIFO giới hạn (`128` mục), lưu atomic JSON (`commands.json`), có TTL hết hạn và allowlist loại lệnh (`wol`, `session_start`, `session_message`, `session_cancel`, `file_sync`). Từ chối mọi lệnh shell tùy ý. |
| `SessionRunnerService` | Khởi chạy `claude` / `codex` chỉ trong `ProjectWhitelist` bằng `ProcessStartInfo.ArgumentList` + Win32 Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`), giới hạn đồng thời (`MaxConcurrentRuns`), timeout rõ ràng, bộ đệm output có trần (`256 KB`), gộp `chat.delta` mỗi ~50 ms và che secret (`[REDACTED]`). |
| `WakeOnLanService` | Tạo và gửi UDP magic packet (`6x 0xFF` + `16x MAC`, cổng mặc định `9`) chỉ với MAC và địa chỉ broadcast IPv4 hợp lệ; không gọi shell hay công cụ ngoài. |
| `DpapiSecretStore` | Lưu secret ngoài JSON bằng DPAPI `CRYPTPROTECT_UI_FORBIDDEN`. Hỗ trợ `CurrentUser` (mặc định in-process) và `LocalMachine` (tùy chọn cho Windows Service). |

`RemoteService` bên WPF chỉ đóng vai trò adapter UI: khi `IsDesktopOnline = false` (máy khóa hoặc chạy Windows Service chưa nối GUI), các route đọc file whitelist, Inbox upload, `health`, `host/commands` và `host/wol` vẫn hoạt động, còn route phụ thuộc desktop (`approvals`) trả `503 desktop_offline`.

## 2. Giới hạn thực tế khi máy khóa mật khẩu / Session 0

1. **BitLocker / khóa trước khi boot:** Nếu ổ đĩa hệ thống hoặc ổ chứa dữ liệu bị khóa BitLocker pre-boot, hệ điều hành chưa khởi động nên cả `MyIsland.exe` lẫn Windows Service đều không chạy được (chỉ WoL BIOS/UEFI hoặc mở máy vật lý mới đánh thức được). Sau khi mở khóa BitLocker nhưng chưa đăng nhập Windows, Windows Service mới có thể chạy.
2. **DPAPI User Profile (`CurrentUser`):** Khóa mã hóa bằng `PasswordVault` hoặc DPAPI `CurrentUser` của người dùng đăng nhập **không** giải mã được bởi Windows Service chạy dưới tài khoản khác (`LOCAL SERVICE`, `NETWORK SERVICE` hoặc virtual service account). Khi tách service riêng:
   - Dùng `RemoteHostConfig.UseLocalMachineDpapi = true` với thư mục secret tách riêng và đặt NTFS ACL chỉ cho service account + `Administrators` (không trộn file secret với `%LocalAppData%\MyIsland`).
   - Hoặc chạy service bằng đúng tài khoản có quyền đọc profile đã cấu hình (cần cân nhắc kỹ vì tăng bề mặt tấn công).
3. **Quyền truy cập thư mục (NTFS ACL):** Service account mặc định không có quyền đọc `Documents`, `Downloads`, hay thư mục project trong `%UserProfile%\...`. Quản trị viên phải cấp rõ quyền:
   - **Read** cho các thư mục trong `WhitelistFolders`.
   - **Modify** riêng cho thư mục `InboxFolder` và thư mục dữ liệu dịch vụ (`commands.json`, `devices.json`, `transfers.json`, `secrets/`).
4. **Ràng buộc Session 0:** Tiến trình Windows Service chạy ở Session 0 không thể gọi `SetForegroundWindow`, không đọc được `Clipboard`, không hiển thị thẻ Glance/WPF và **tuyệt đối không** chạy CLI agent (`claude` / `codex`) dưới quyền `LOCAL SYSTEM`. Các thao tác agent tương tác hoặc duyệt quyền 2 chiều phải chuyển tiếp về `MyIsland.exe` trong Session 1+ khi người dùng đã đăng nhập.
5. **Thư mục cấm cứng (`PathGuard`):** Dù chạy ở chế độ service, `PathGuard` vẫn chặn ổ đĩa gốc (`C:\`), `%LocalAppData%\MyIsland`, reparse point/symlink/junction và các tệp/thư mục nhạy cảm (`.ssh`, `.aws`, `.gnupg`, `.azure`, `.kube`, `*.pfx`, `*.p12`, `*.pem`, `*.key`, `id_rsa*`, `id_ed25519*`).

## 3. Vận hành Wake-on-LAN (WoL)

- Bật **Wake on LAN / Power on by PCI-E** trong BIOS/UEFI và tắt **Fast Startup** nếu card mạng bị ngắt nguồn khi shutdown.
- Trong Device Manager -> Network Adapter -> Power Management, bật:
  - *Allow this device to wake the computer*
  - *Only allow a magic packet to wake the computer*
- API `POST /api/v1/host/wol` (yêu cầu scope `sessions:start`):
  - Chỉ nhận MAC hợp lệ (`AA:BB:CC:DD:EE:FF` hoặc `AA-BB-CC-DD-EE-FF`; từ chối `00:00:...` và `FF:FF:...`).
  - Chỉ nhận broadcast `255.255.255.255` hoặc địa chỉ IPv4 LAN/private (`10.x`, `172.16-31.x`, `192.168.x`, `169.254.x`, `127.x`).
  - Chỉ nhận cổng UDP `7`, `9` hoặc `1024..65535`.
  - Mọi gói tin gửi thành công được ghi nhận vào `RemoteHostCommandQueue` với `kind = "wol"`.

## 4. Triển khai dạng Windows Service (khi đóng gói Phase 5)

Khi đóng gói wrapper executable gọi `RemoteHost.RunHeadlessAsync(ct)`:

1. Tạo thư mục dữ liệu dịch vụ tách biệt (ví dụ `C:\ProgramData\MyIslandRemoteHost`) và khóa NTFS ACL chỉ cho service account + `Administrators`.
2. Đăng ký service bằng `sc.exe` (tài khoản least-privilege, không dùng `LocalSystem` cho runner agent):
   ```powershell
   sc.exe create MyIslandRemoteHost binPath= "`"C:\path\to\MyIsland.RemoteHost.exe`" --service" start= auto obj= "NT AUTHORITY\LocalService"
   ```
3. Kiểm tra firewall chỉ cho phép cổng Remote (mặc định `47831`) trên interface Tailscale đã chọn, không bind `0.0.0.0` và không mở cổng `47821` (Notifications HTTP) hay named pipe nội bộ (`MyIsland.Agents`, `MyIsland.Notify`, `MyIsland.Consumer`, `MyIsland.Debug`).

## 5. Tuân thủ `ReadOnly` / `Diagnostic`

Trong các chế độ `--snapshot`, `--smoke-test`, `--measure` (`ctx.Settings.ReadOnly` hoặc `ctx.Diagnostic`):

- `RemoteService` **không** khởi tạo `RemoteHost`, **không** mở cổng TCP/UDP, **không** đọc/ghi Credential Manager hay DPAPI, **không** ghi file `devices.json` / `commands.json` / `transfers.json` và **không** tạo luồng nền.
- UI Settings chỉ hiển thị dữ liệu demo tĩnh để phục vụ kiểm tra giao diện và đo CPU/RAM nhàn rỗi.

# MyIsland

**Thanh tiện ích Dynamic Island 3 trạng thái cho Windows 10/11 (`.NET 10`, `WPF`, `x64`).** Chạy cục bộ 100%, không telemetry, ưu tiên hiệu năng nhàn rỗi thấp và bảo mật quyền riêng tư.

---

## Tính năng chính (15 module)

### 1. Dynamic Island 3 trạng thái & Media (`Stats`, `Weather`, `Media`)
- **3 trạng thái mượt mà:**
  1. **Thu gọn (Compact Pill):** Hiển thị tên bài hát, sóng nhạc nhỏ và đồng hồ (có thể chuyển qua lại với kiểu Notch truyền thống trong *Settings → General*).
  2. **Rê chuột mở rộng (Hover Expanded):** Tự động bung thanh trạng thái hiển thị thông số hệ thống (`CPU`, `RAM`, `GPU`, mạng, pin) và thời tiết (`yr.no`).
  3. **Mở bảng điều khiển (Panel):** Click để mở bảng điều khiển đầy đủ với các thẻ Home tùy biến kéo-thả & đổi kích thước (`Small` / `Medium`), kèm **Game Mode** tự thu gọn thành thanh 1 dòng khi có game hoặc video toàn màn hình.
- **Media & `LyricsBarMode`:** Điều khiển phát nhạc qua Windows SMTC, xem bìa đĩa, chọn nguồn phát và hiển thị lời bài hát đồng bộ ngay trên thanh nổi.

### 2. Thông báo & Nhắn tin thống nhất (`Notifications`)
- **Pop-up nhắn tin tức thì:** Tự động bắt và hiển thị pop-up tin nhắn mới từ **Zalo PC** và **Messenger (Chrome)** ngay dưới thanh nổi, đồng thời tự động ẩn biểu ngữ gốc của Windows/Zalo để tránh trùng lặp.
- **Tích hợp CLI, Pipe & HTTP:** Ứng dụng/script gửi thông báo kèm nút hành động chờ phản hồi qua `MyIsland.exe notify`, named pipe `\\.\pipe\MyIsland.Notify` hoặc HTTP cục bộ (`http://127.0.0.1:47821/notify` với Bearer token).
- **Kiểm soát tập trung:** Tự động im lặng khi đang gọi/ghi âm và hỗ trợ tắt tiếng thủ công nhanh từ header bảng điều khiển, khay hệ thống hoặc Settings.

### 3. AI & Coding Agents (`AI`, `Agents`)
- **Theo dõi phiên & Phê duyệt 2 chiều:** Giám sát trạng thái trực tiếp của **Claude Code**, **Codex** và **Antigravity** (*Working*, *Needs you*, *Done*) ngay trên thanh nổi và tab Agents, hỗ trợ phê duyệt/từ chối 2 chiều qua pipe `MyIsland.Agents`, theo dõi token/chi phí ước tính và dừng các dev server/tiến trình con còn sót.
- **Hạn mức Quota & Phím tắt AI:** Bảng hạn mức sử dụng cho Claude Code, Codex, Antigravity cùng dãy phím tắt `Alt+1` đến `Alt+6` mở nhanh các ứng dụng AI.
- **Consumer CLI chỉ đọc:** Xuất JSON trạng thái qua `MyIsland.exe usage --json` và `MyIsland.exe agents --json`.

### 4. Năng suất hàng ngày (`Clipboard`, `Notes`, `Bookmarks`, `Search`, `Volume`, `Timer`)
- **Smart Clipboard & Quick Paste:** Lưu lịch sử văn bản, mã nguồn, liên kết, hình ảnh được mã hóa **Windows DPAPI**; hỗ trợ ghim, lọc loại và **Quick Paste** (nhấn giữ chuột để dán nhanh, tự động chặn khi con trỏ đang ở ô mật khẩu).
- **Ghi chú không giới hạn (`Notes`):** Soạn ghi chú nhanh hỗ trợ đính kèm ảnh và đặt lịch nhắc nhở pop-up trên thanh nổi.
- **Quản lý `Bookmarks`:** Lưu và phân loại liên kết theo thư mục kèm cache favicon cục bộ.
- **Tìm kiếm toàn app (`Search`):** Một ô tìm kiếm chung cho Clipboard, File Tray, Office, Ghi chú, Thông báo, Tab và Settings.
- **Âm lượng & Pomodoro (`Volume`, `Timer`):** Điều chỉnh âm lượng/tắt tiếng hệ thống và đồng hồ đếm ngược Pomodoro hiển thị tiến trình trực tiếp trên thanh nổi.

### 5. Chụp ảnh & Quay màn hình (`Capture`)
- **Chụp màn hình đa chế độ:** Chụp vùng chọn, cửa sổ hoặc toàn màn hình; hỗ trợ chú thích nhanh (bút, mũi tên, khung, chữ), **Mosaic** làm mờ vùng nhạy cảm và **ghim ảnh nổi (Pin)** lên màn hình hoặc gửi thẳng vào Notes.
- **Quay video màn hình `.mp4`:** Ghi hình phần cứng/DXGI kết hợp mã hóa **Media Foundation (H.264/AAC)** và trộn âm thanh hệ thống + micro (**WASAPI**), hiển thị Live Activity đếm thời gian quay trên thanh nổi kèm chỉ báo Mic/Camera.

### 6. Truyền tệp hai chiều LAN & 4G (`FileTray & Transfer`)
- **Kéo-thả vào thanh nổi:** Kéo tệp bất kỳ lên notch để giữ trong **File Tray** hoặc chuyển thẳng sang máy/điện thoại khác.
- **Web mobile nhúng sẵn & Quét QR 1 chạm:** Kết nối điện thoại qua trình duyệt (không cần cài app), hỗ trợ truyền hai chiều và streaming tệp lớn không giới hạn dung lượng.
- **Dự phòng 4G tự động & Bảo mật:** Tự động chuyển qua đường hầm 4G (`Cloudflare Tunnel` → dự phòng `lhr.life`) khi khác mạng LAN, bảo vệ phiên truyền bằng **mã PIN 6 số**.

### 7. Bộ 14 công cụ Office offline (`Office`)
Hoạt động hoàn toàn ngoại tuyến, xử lý hàng loạt bất đồng bộ kèm thanh tiến trình Live Activity và thẻ thông báo hoàn tất (`OfficeGlance`):
- **Chuyển đổi định dạng (4):** `Sang PDF` (`.docx`, `.xlsx`, `.pptx`, `.txt`, `.md`, `.rtf`), `Ảnh sang PDF`, `PDF sang Ảnh` (150/200/300 DPI), `PDF sang Word` (`.docx` UTF-8).
- **PDF tương tác (6):** `Xem tài liệu`, `Sắp xếp trang` (kéo đổi vị trí, xoay 90°, xóa, nhân bản), `Tô vẽ lên PDF` (bút, dạ quang, khung/mũi tên, chữ tiếng Việt) qua **PDF Workspace**, `Gộp PDF`, `Tách PDF`, `Nén PDF` (3 mức tối ưu).
- **Xử lý Ảnh (2):** `Đổi định dạng ảnh` (`PNG`, `JPG`, `WebP`, `BMP`, `ICO`), `Nén ảnh` (tùy chọn chất lượng, kích thước tối đa, EXIF).
- **Word & Excel (2):** `Gộp Word` (`.docx`), `Gộp Excel` (`.xlsx` tách từng sheet hoặc nối dòng chung 1 sheet).

---

## Phím tắt mặc định

| Tổ hợp phím | Chức năng |
| --- | --- |
| `Ctrl+Alt+N` | Mở hoặc đóng bảng điều khiển |
| `Ctrl+Alt+F` | Mở tab Tìm kiếm (`Search`) |
| `Ctrl+Alt+G` | Chuyển chế độ Game Mode (`Auto` / `On` / `Off`) |
| `Alt+1` – `Alt+6` | Mở nhanh ứng dụng AI theo vị trí |
| `Ctrl+Shift+S` | Chụp vùng màn hình & chú thích |
| `Ctrl+Shift+R` | Bắt đầu / dừng quay màn hình |
| `Esc` | Đóng bảng điều khiển |

Mọi phím tắt đều có thể tùy chỉnh hoặc tắt trong **Settings → Hotkeys**.

---

## Quyền riêng tư & Dữ liệu

- **100% cục bộ, không telemetry:** Toàn bộ cài đặt, ghi chú, bookmark, lịch sử và log (`logs/myisland.log`) được lưu tại `%LocalAppData%\MyIsland`.
- **Bảo mật dữ liệu nhạy cảm:** Lịch sử Clipboard được mã hóa bằng **Windows DPAPI**; truyền tệp qua Internet được bảo vệ bằng mã PIN 6 số.
- **Kết nối mạng chỉ bật khi dùng tính năng tùy chọn:** Dự báo thời tiết (`yr.no`), kiểm tra hạn mức Claude Code (tắt được trong *Settings → AI*), hoặc đường hầm 4G khi bạn bật chia sẻ ngoài LAN.
- **Bật/tắt độc lập từng module:** Bất kỳ tính năng nào tắt trong **Settings → Features** sẽ không được khởi tạo khi khởi động.

---

## Hướng dẫn Build & Publish

Yêu cầu: **Windows 10 phiên bản 2004 trở lên / Windows 11 (x64)** và **.NET 10 SDK**.

```powershell
# Build toàn bộ solution ở chế độ Release (không cảnh báo)
dotnet build MyIsland.sln -c Release -warnaserror

# Chạy các bộ kiểm thử
dotnet run --project tests/MyIsland.WindowsTests -c Release
dotnet run --project tests/MyIsland.PhoneShareTests -c Release
dotnet run --project tests/MyIsland.OnboardingTests -c Release

# Publish bản chạy trực tiếp ra dist\MyIsland.exe
dotnet publish src/MyIsland/MyIsland.csproj -p:PublishProfile=win-x64

# Publish bản self-contained ra dist\self-contained\MyIsland.exe
dotnet publish src/MyIsland/MyIsland.csproj -p:PublishProfile=win-x64-self-contained
```

Chạy ứng dụng tương tác từ thư mục `dist\`:

```powershell
explorer.exe dist\MyIsland.exe
```

Tài liệu kỹ thuật chi tiết: [ARCHITECTURE.md](ARCHITECTURE.md), [CONTRIBUTING.md](CONTRIBUTING.md), [Hướng dẫn Windows](docs/windows/README.md) và [Tài liệu phát triển](docs/windows/development.md).

---

## Giấy phép

Phát hành theo [Giấy phép MIT](LICENSE).

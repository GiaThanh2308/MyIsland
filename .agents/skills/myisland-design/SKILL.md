---
name: myisland-design
description: >-
  Hệ thống thiết kế chống AI-slop chuyên biệt cho MyIsland (Windows 10/11 WPF .NET 10 x64 và
  trang web truyền tệp mobile nhúng trong PhoneSharePage.cs). Tự động kích hoạt khi thiết kế lại
  giao diện, thêm Style Presets, bảng màu, ảnh nền tùy chỉnh dạng Glass cho thanh Pill/Panel,
  hiệu ứng nháy nhạc (Music Visualizer), tinh chỉnh animation hoặc làm mới trang web gửi/nhận tệp.
---

# MyIsland Design Craft Skill

> Tinh hoa tổng hợp và Việt hóa cho WPF & Mobile Web từ: `unslop` (Damir Sokolovsky, CC-BY-4.0), `impeccable`, `emilkowalski/skills`, `tasteskill 2.5` và `UI UX Pro Max`.

Tôn chỉ của **MyIsland** là chế độ **`Operate`**: một công cụ desktop dùng hàng giờ mỗi ngày phải sắc nét, quét thông tin tức thì, tĩnh lặng ở phần vỏ (chrome) và dồn điểm nhấn có chủ đích vào 1–2 khoảnh khắc sống (sóng nhạc đang phát, ảnh nền Glass được căn đúng điểm nhìn, trạng thái Live Activity).

---

## 1. Hàng rào kỹ thuật bắt buộc (Không được vi phạm)

Trước mọi thay đổi thẩm mỹ, mọi đoạn code WPF/XAML và Web phải giữ nguyên hiệu năng của `MyIsland`:

1. **Cửa sổ layered `SoftwareOnly` (`760 × 430` DIPs):**
   - **Cấm tuyệt đối** gắn `BlurEffect` hoặc `DropShadowEffect` trực tiếp lên khung Pill, Panel, Card hoặc bất kỳ phần tử nào có kích thước lớn / đang chạy animation.
   - Mọi hiệu ứng làm mờ ảnh nền (**Glass Background**) phải xử lý **pre-bake một lần trên luồng nền** (thuật toán làm mờ pixel/box-blur hoặc scale-down/up chất lượng cao trên bitmap), gọi `.Freeze()` ra `BitmapSource` tĩnh rồi mới gắn vào khung hiển thị.
2. **Ngân sách tài nguyên & 0 repaint lúc rảnh:**
   - Khi thu gọn và không phát nhạc / không có Live Activity: **0 repaint**, không chạy storyboard ngầm hay timer dưới 1 giây.
   - Mọi hiệu ứng nháy nhạc (**Music Visualizer**) chỉ chạy khi SMTC đang ở trạng thái `Playing`, đặt `Timeline.DesiredFrameRate <= 30` và gỡ sạch (`BeginAnimation(prop, null)`) ngay khi `Paused`, `Stopped` hoặc thanh nổi bị ẩn.
   - Tôn trọng `Motion.Enabled`: khi tắt chuyển động, mọi hiệu ứng nhảy tức thì sang trạng thái đích (không ẩn mất nội dung).
3. **Token & Kiểm thử tự động:**
   - Mọi màu sắc, viền, nền đều dùng `DynamicResource` thông qua `ThemeManager` để đổi live không cần khởi động lại. Không hard-code màu cố định trong XAML/C#.
   - Mọi nút biểu tượng (`IconButton`, `IconToggle`, `TabButton`) phải có `ToolTip` chuỗi rõ nghĩa; mọi ô nhập/thanh trượt không nằm trong `UiKit.Row` phải có `AutomationProperties.Name`.
   - **Cấm dùng dấu gạch ngang dài (`—`)** trong chuỗi UI. Dùng dấu chấm giữa (`·`) hoặc khoảng trắng gọn gàng.
   - **Web truyền tệp (`PhoneSharePage.cs`):** Nhúng 100% HTML/CSS/JS nội bộ, **cấm** tải Google Fonts, CDN ngoài hay thư viện mạng.

---

## 2. Định hướng & Chống "AI Slop" (Cấm tuyệt đối)

Khi rà soát hoặc thiết kế lại bất kỳ màn hình nào, loại bỏ ngay các dấu hiệu AI làm vội sau:
- Gradient tím-xanh neon mặc định, chữ gradient, phát sáng (glow) quanh nút/thẻ, bóng đổ có màu, đốm màu mờ (blobs) trang trí nền.
- Dùng emoji (`✨`, `🚀`, `🔥`, `📁`) làm biểu tượng giao diện hoặc gắn nhãn thừa như `PRO`, `New ✨`, `AI-powered`.
- Thẻ lồng trong thẻ quá 2 lớp, chia lưới các ô giống hệt nhau không có nhịp điệu thị giác.
- Nhãn viết HOA toàn bộ có giãn chữ rộng (`NAVIGATION`, `SETTINGS`), chữ in nghiêng để nhấn mạnh, font quá dày (`Bold 700–900`) trên văn bản thường, hoặc dấu chấm than (`!`) trong lời thoại giao diện.
- Vẽ lại logo giả của ứng dụng bên thứ ba: biểu tượng ứng dụng ngoài (Zalo, Chrome, Messenger, Claude, Antigravity...) dùng icon thật đủ màu từ hệ thống/tài nguyên; biểu tượng điều khiển của `MyIsland` dùng thống nhất 1 bộ `Segoe Fluent Icons` (`Theme/Glyphs.cs`) mang màu chữ phụ/mờ.

---

## 3. Quy trình tinh chỉnh theo 9 lớp (Thứ tự cố định)

Luôn kiểm tra và nâng cấp giao diện theo đúng thứ tự dưới đây (không nhảy cóc làm màu/hiệu ứng khi khoảng cách và bố cục còn lệch):

### Lớp 1: Khoảng cách & Bo góc lồng nhau (Spacing & Radii)
- Toàn bộ `Margin`, `Padding`, `Gap` bám bội số **4 DIPs** (`4, 8, 12, 16, 20, 24`); chỉ dùng bước 2 DIPs để cân quang học bên trong nút nhỏ.
- **Công thức bo góc lồng nhau:** `InnerRadius = Max(4, OuterRadius - Padding)`.
  - Ví dụ: Panel ngoài `26`, lề trong `12` → Card con `14`; Card `14`, đệm `6` → nút/ô nhập con `8`; chip/badge nhỏ `6`. Không biến mọi thứ thành hình viên thuốc.
- Cùng một danh sách thì các hàng cùng chiều cao và cùng cột căn lề (icon một cột cố định, nhãn bắt đầu đúng một đường thẳng, con số căn phải).

### Lớp 2: Hệ thống Phong cách (Style Presets) & Màu sắc
Di trú token theo quy trình **Audit → Map → Migrate → Verify** (thay sạch màu hard-code bằng `DynamicResource` trước khi mở rộng).
- Giữ một dải trung tính (neutral ramp) đồng nhất cho mỗi preset, chỉ dùng đúng **3 cấp chữ** (`TextPrimaryBrush`, `TextSecondaryBrush`, `TextTertiaryBrush`).
- Đường viền (`StrokeBrush`) dùng nét mảnh **1px bán trong suốt (6%–10% độ đục)** thay vì viền đặc nặng mắt. Trên nền tối, tạo chiều sâu bằng chênh lệch bậc bề mặt (`SurfaceBrush` → `SurfaceRaisedBrush` → `CardBrush`) và viền mảnh, không dựa vào bóng đổ.
- **6 Visual Presets có bản sắc rõ ràng** (hỗ trợ cả Light/Dark phù hợp, chuyển live trong `Settings -> Appearance`):
  1. **`Obsidian` (Mặc định):** Graphite tối lì chuẩn xác, tương phản sạch, một màu nhấn chọn lọc; tối ưu làm việc tập trung nhiều giờ.
  2. **`FrostedGlass`:** Bề mặt kính bán trong suốt có viền phản chiếu mảnh 1px ở cạnh trên (specular top rim), tạo chiều sâu tinh tế mà không lòe loẹt.
  3. **`LinearSlate`:** Xám đá lạnh trung tính chuẩn công cụ lập trình, mật độ sắc gọn, đường phân tách mảnh rõ ràng.
  4. **`WarmPaper`:** Tông giấy ấm nhẹ mắt cho ban ngày (sáng dịu, chữ mực than, giảm chói so với nền trắng `#FFFFFF` gắt).
  5. **`FluentMica`:** Hài hòa phong cách Windows 11 Fluent 2 với bề mặt dịu, bo góc mềm và tương phản tự nhiên.
  6. **`MonochromeInk`:** Đơn sắc đen-trắng-xám tinh khiết, nút chính đảo màu tương phản cao (nền trắng ngà + chữ tối trên Dark Mode), cực kỳ tối giản.
- **Tùy chọn màu nhấn (Accent):**
  - 8 màu tuyển chọn có độ tương phản chữ ≥ `4.5:1` (tự động đổi chữ trên nút Accent sang tối hoặc sáng tùy độ chói màu nền) — không đưa màu tím neon làm mặc định.
  - Hỗ trợ **Ô nhập mã HEX tự do**, **Theo màu hệ thống Windows**, và công tắc **Thích ứng theo ảnh bìa nhạc (Adaptive Album Accent)** trích xuất màu chủ đạo đã cân chỉnh độ tương phản từ bài hát đang phát.

### Lớp 3: Ảnh nền tùy chỉnh dạng Glass (Pill & Panel)
- Cho phép người dùng tải ảnh cá nhân (`.png`, `.jpg`, `.jpeg`, `.webp`, `.bmp`), sao chép an toàn vào `%LocalAppData%\MyIsland\backgrounds\` (xóa ảnh cũ khi thay) để không khóa tệp gốc.
- Hỗ trợ chọn phạm vi áp dụng: **Chỉ thanh Pill** hoặc **Cả thanh Pill và Panel mở rộng**.
- Cấu trúc 3 lớp nằm dưới nội dung, cắt mép chính xác bằng `RectangleGeometry` cập nhật theo `SizeChanged` (`Radius = 22` khi đóng bảng, `26` khi mở bảng) qua cả 3 trạng thái (`Compact`, `HoverExpanded`, `PanelOpen`):
  1. **Ảnh nền `UniformToFill` (pre-baked blur):** Không kéo méo ảnh; thanh trượt chỉnh **Độ mờ (`0–24`)** tạo lại ảnh mờ trên luồng nền rồi `Freeze()`.
  2. **Căn điểm nhìn (`FocalX`: `0–100%`, `FocalY`: `0–100%`):** Dịch chuyển vùng lấy nét hợp lý trong phạm vi ảnh tràn để khi Pill ở dạng dẹt vẫn lấy đúng phần đẹp nhất mà không bao giờ hở khoảng trống mép.
  3. **Lớp phủ kính bảo vệ chữ (`ScrimOpacity`: `25%–85%`):** Tự đổi tông phủ tối hoặc sáng theo theme hiện hành + đường viền ánh sáng mảnh 1px cạnh trên, đảm bảo chữ, đồng hồ và thông số luôn đạt độ tương phản đọc rõ trên mọi bức ảnh (kể cả ảnh sáng rực hoặc nhiều chi tiết).

### Lớp 4: Kiểu chữ & Văn phong UI (Typography & Copy)
- Dùng `Segoe UI Variable` (fallback `Segoe UI`) với số thẳng hàng **`Typography.NumeralAlignment="Tabular"`** trên mọi đồng hồ, `%`, dung lượng, bộ đếm và tiến độ để số thay đổi không giật dòng.
- Chỉ dùng 2–3 độ dày: `Regular (400)`, `Medium (500)` và tối đa `SemiBold (600)` cho tiêu đề nhấn; phân cấp bằng cỡ chữ (`11 / 12 / 13 / 14 / 20`) và sắc độ chữ.
- Dùng **Sentence case** (chỉ viết hoa chữ cái đầu câu), nhãn ngắn gọn không chấm câu cuối (`Tìm kiếm`, không viết `Tìm kiếm bất cứ thứ gì...`), không dùng lời chào sáo rỗng, và không hiển thị `0%` giả khi dữ liệu không khả dụng (luôn hiện trạng thái rỗng/không khả dụng rõ ràng).

### Lớp 5: Bộ hiệu ứng nháy nhạc (Music Visualizer Styles)
Trong `Settings -> Appearance` (hoặc `Media`), cho phép chọn kiểu hiển thị khi nhạc đang phát trên thanh Pill (kèm bản xem trước trực tiếp):
1. **`ClassicBars`:** 4 thanh dọc mảnh bo tròn lệch pha tự nhiên, độ cao dịu không giật mạnh.
2. **`MirrorWave`:** 5 thanh đối xứng từ trục giữa lan ra hai bên theo nhịp đều mượt.
3. **`PulseRing`:** Chấm/vòng nhịp thở tối giản, dành cho người thích gọn mắt tối đa.
4. **`EqualizerDots`:** Chuỗi chấm nhỏ nhảy nhịp theo cột, sắc nét ở kích thước nhỏ.
5. **`SpectrumLine`:** Đường sóng mảnh tối giản.
6. **`None`:** Tắt hẳn hiệu ứng chuyển động.
- Tùy chọn màu sóng nhạc: **Theo Accent**, **Theo ảnh bìa bài hát**, hoặc **Trắng/Xám trung tính**.
- Giữ nghiêm quy tắc hiệu năng: `DesiredFrameRate <= 30`, dừng lập tức khi tạm dừng nhạc hoặc ẩn thanh nổi.

### Lớp 6: Chuyển động & Vi tương tác (Motion Craft)
- **Đường cong chuẩn:** Dùng **`ease-out` (Cubic/Quintic EaseOut)** cho chuyển động xuất hiện/mở rộng (cảm giác phản hồi nhanh ngay khung hình đầu); đóng/thu gọn nhanh và gọn hơn mở (`150–180 ms` so với `200–240 ms`). Tránh `ease-in` cho hành động mở và tránh nảy lò xo quá đà (bouncy spring).
- **Phản hồi tinh tế:** Hover đổi nền/viền mượt không nhảy khung; khi bấm nút thu nhỏ rất nhẹ (`0.98`) để tạo cảm giác vật lý; mọi tương tác có thể bị ngắt giữa chừng (ví dụ mở rồi đóng ngay) phải kết thúc ở trạng thái đúng, không kẹt opacity hay lệch vị trí.
- **Loại bỏ motion thừa:** Không gắn hiệu ứng động lên thao tác bấm phím tắt nhanh, không thêm độ trễ trượt nối tiếp lên từng tooltip trong cùng một nhóm, và kết thúc mọi WPF animation với `FillBehavior.Stop` sau khi gán giá trị cuối.

### Lớp 7: Thiết kế lại trang Web Truyền tệp Mobile (`PhoneSharePage.cs`)
Biến trang web gửi/nhận tệp thành một **Native Mobile Utility** sạch sẽ, sắc nét và không mang dáng dấp web mẫu AI:
- **100% Offline & Đồng bộ bản sắc PC:** CSS/JS nhúng gọn hoàn toàn trong `PhoneSharePage.cs`; tự động truyền màu `--accent` đang chọn trên `MyIsland` PC xuống trang web, kết hợp `prefers-color-scheme` (Dark/Light) với nền trung tính tinh gọn.
- **Chuẩn Mobile-Native:**
  - Dùng `min-height: 100dvh` (không dùng `100vh` gây lỗi thanh địa chỉ Safari/Chrome) và `env(safe-area-inset-*)` cho vùng tai thỏ/thanh gạt đáy.
  - Chặn `hover` dính trên màn hình cảm ứng bằng `@media (hover: hover)`, tắt nháy xanh khi chạm (`-webkit-tap-highlight-color: transparent`), cỡ chữ ô nhập tối thiểu `16px` để iOS Safari không tự phóng to trang.
  - Vùng bấm tối thiểu `44 × 44px` với khoảng cách tối thiểu `8px` giữa hai nút liền kề; không tràn ngang kể cả ở bề rộng `320px`.
- **Chi tiết trải nghiệm:**
  - Màn hình nhập **PIN 6 số** thiết kế thành 6 ô số tách biệt sắc nét (tự động nhảy ô, hỗ trợ Backspace lùi ô và dán liền 6 số).
  - Vùng chọn tệp lớn đặt ở vị trí thuận ngón cái, tách bạch rõ 2 luồng **Gửi lên máy tính** và **Nhận từ máy tính**.
  - Thanh tiến độ upload mảnh, số `%` và dung lượng dùng `font-variant-numeric: tabular-nums`, hiển thị tốc độ/trạng thái rõ ràng, bấm 1 chạm sao chép văn bản kèm phản hồi trạng thái ngắn gọn.

### Lớp 8: Kiểm tra phá giao diện (`break-ui`)
Trước khi chốt bất kỳ thay đổi UI nào, kiểm chứng các tình huống biên khắc nghiệt nhất:
- Tên bài hát / tên tệp tiếng Việt rất dài có dấu (ví dụ 80+ ký tự không có khoảng trắng) → cắt gọn bằng dấu `...` kèm `ToolTip` xem đầy đủ, không đẩy lệch đồng hồ hay nút dừng.
- Bộ đếm lớn (`99+`), danh sách trống hoàn toàn (empty state rõ nghĩa), và trạng thái mất dữ liệu/offline (hiện placeholder chuẩn thay vì khung trống).
- Kiểm tra cả 2 chế độ **Theme Sáng** và **Theme Tối**, đặc biệt khi bật ảnh nền quá sáng hoặc quá tối.

### Lớp 9: Cổng xác nhận chất lượng (Verification Gate)
Mọi đợt thay đổi giao diện chỉ được báo hoàn tất khi vượt qua toàn bộ cổng sau:
1. `dotnet build -c Release -warnaserror`: **0 Error(s), 0 Warning(s)**.
2. Chạy pass 100% toàn bộ các bộ unit test.
3. Chạy `--snapshot` cho cả **`--appearance dark`** và **`--appearance light`**, xác nhận `snapshot.txt` kết thúc bằng `done` và `node scripts/check-snapshots.mjs` trả về `ok`.
4. Kiểm tra trực quan các ảnh PNG vừa xuất (đặc biệt: `pill.png`, `pill-hover.png`, `tab-home.png`, `tab-transfer.png`, `settings-appearance.png` và các tab mới chỉnh) đảm bảo không cắt chữ, không đè lớp, tương phản rõ.
5. Publish lại `dist\MyIsland.exe` và dừng sạch mọi tiến trình chạy thử.

---

## 4. Danh sách rà soát nhanh trước khi kết thúc

- [ ] Không còn màu hard-code hay dấu hiệu AI slop (gradient tím, glow, emoji icon, `UPPERCASE` giãn rộng, dấu `—`).
- [ ] Cả 6 Visual Presets, bảng màu Accent, Adaptive Album Accent và ảnh nền Glass hoạt động đổi live mượt trên cả 3 trạng thái Pill.
- [ ] Ảnh nền làm mờ chạy pre-bake trên luồng nền + `Freeze()`, không dùng `BlurEffect`/`DropShadowEffect` sống.
- [ ] Bộ hiệu ứng nháy nhạc đổi được kiểu, chạy `<= 30 fps` khi phát và dừng hoàn toàn khi tạm dừng/ẩn.
- [ ] Trang web `PhoneSharePage.cs` chạy 100% offline, đồng bộ Accent từ PC, mượt ở `320px` và `390px`, 6 ô PIN sắc nét.
- [ ] Đạt 100% build Release `-warnaserror`, unit tests và snapshot Dark/Light (`check-snapshots.mjs` trả về `ok`).
## 5. Luật khóa cứng chống lỗi thực tế (Bắt buộc áp dụng khi Redesign)

1. **Khung Dynamic Island không bao giờ bị cắt mép:**
   - Cửa sổ `NotchWindow` và vùng cắt `RectangleGeometry` phải tính theo kích thước thực cộng thêm lề an toàn (`>= 8 DIPs` mỗi bên, `>= 4 DIPs` đáy) để bo góc trọn vẹn ở cả `Compact` và `HoverExpanded`.
   - `HoverExpanded` giới hạn bề rộng tối đa gọn trong khung hiển thị: ẩn `GPU` khi giá trị là `n/a`, giới hạn chiều rộng tên bài hát + tên nghệ sĩ bằng `TextTrimming="CharacterEllipsis"` rõ ràng, và dùng nhãn chỉ số sáng tối thiểu 78% độ đục trên nền ảnh.
2. **Ảnh nền sắc nét, không phá chữ:**
   - Mặc định `BlurRadius = 0` hoặc rất nhẹ (`0–4`) để ảnh tải lên không bị nhòe bệt (trừ khi người dùng chủ động kéo thanh làm mờ); giải mã bitmap đúng kích thước khung với `BitmapScalingMode="HighQuality"`.
   - Khi có ảnh nền trên Panel, áp dụng lớp `Scrim` tối/sáng đồng đều đủ sâu (`>= 62%` cho Dark) **và** nâng độ đục nền thẻ (`CardBrush` `>= 82%` alpha) để họa tiết sáng từ ảnh nền không bao giờ đâm xuyên làm chìm chữ hay badge. Mọi tab (kể cả `Media`) phải đặt vùng văn bản trong bề mặt có lớp bảo vệ tương phản `>= 4.5:1`.
3. **Chặn màu Accent xám/bùn:**
   - Bộ trích xuất màu `Adaptive album accent` bắt buộc bỏ qua pixel có độ bão hòa thấp (`Saturation < 0.25`) hoặc tự nâng bão hòa lên mức tối thiểu (`>= 0.45`) để nút chính và thanh tiến độ luôn sắc nét, có sức sống; nếu ảnh bìa đơn sắc hoàn toàn thì giữ nguyên Accent người dùng chọn.
4. **Thanh điều hướng (Header Tab Strip) dễ nhận diện:**
   - Tách rõ nhóm tab chính và tăng kích thước/tương phản nút đang chọn (có nhãn chữ nhỏ của tab đang mở ngay cạnh icon hoặc tooltip tức thì, tăng độ sáng icon đang chọn + vạch/nền nhấn rõ ràng), tránh dải 13 icon mảnh đồng màu dính sát nhau.
5. **Chuẩn hóa thẻ Thông báo Chat (Messenger, Zalo, Discord):**
   - Nhúng sẵn vector logo màu chuẩn cho **Messenger** và **Zalo** (dùng làm icon chính hoặc huy hiệu góc dưới ảnh đại diện người gửi), tuyệt đối không hiện icon chuông xám vô hồn cho ứng dụng chat.
   - Bắt buộc cấu trúc 3 tầng tập trung vào nội dung (không lặp tên app 2 lần):
     - **Hàng 1 (To, SemiBold 13px, `TextPrimaryBrush`):** Tên người gửi hoặc tên nhóm chat (tách từ tiền tố `Tên: Nội dung` của Messenger/Zalo).
     - **Hàng 2 (Sáng rõ, Regular 12.5px, tối thiểu 88% trắng ở Dark Mode, tối đa 2 dòng):** Nội dung tin nhắn thực tế.
     - **Góc phải trên (Nhỏ, 11px, `TextSecondaryBrush`):** Tên ứng dụng + giờ (`Messenger · 17:23` hoặc `Zalo · 17:23`) — chỉ xuất hiện đúng 1 lần.
6. **Chống lồng khung thừa (Max 1 lớp thẻ):**
   - Không đặt hộp bo góc bọc trong hộp bo góc (như thẻ `Apps` ở tab AI). Các biểu tượng ứng dụng cắt theo cùng 1 kích thước và bo góc đồng đều (`CornerRadius="10"`), không tạo 3 kiểu nền khác màu nhau.

## 6. Quy chuẩn khóa chất lượng (Đợt 1, 2 và 3)

- Khung `NotchWindow` và `RectangleGeometry` clip luôn có lề an toàn `>= 12 DIPs` ở hai bên và đáy, không bao giờ cắt mép bo tròn của Pill (`Compact`, `HoverExpanded`) hay Panel.
- Ảnh nền mặc định sắc nét (`Blur = 0` khi mới tải, `BitmapScalingMode="HighQuality"`), hỗ trợ `PillAndPanel` với lớp `Scrim` đủ sâu + `CardBrush` đục tối thiểu `84%` alpha khi bật ảnh nền để vệt sáng ảnh không xuyên qua làm chìm chữ/badge.
- `Adaptive album accent` bỏ qua pixel độ bão hòa thấp (`S < 0.25`) và giữ độ bão hòa tối thiểu `>= 0.48` (nếu ảnh bìa đơn sắc/xám bùn thì giữ nguyên Accent của người dùng).
- Điều hướng Panel dùng **menu dọc gọn bên trái** (icon + nhãn ngắn), giữ nguyên vùng nội dung bên phải đủ rộng cho lưới 3 cột Home.

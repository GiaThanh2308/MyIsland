# Impeccable (`pbakaus/impeccable`) — Thiết Kế UI/UX & Chống "AI Slop"

**Repository:** `https://github.com/pbakaus/impeccable`

## 1. Tổng quan & Vai trò

`Impeccable` cung cấp hệ thống từ vựng thiết kế chuyên sâu kèm **63 quy tắc kiểm tra tự động** giúp phát hiện và loại bỏ các lỗi giao diện rập khuôn đặc trưng của AI (bố cục đơn điệu, lạm dụng gradient tím, tương phản màu kém, lỗi responsive).

---

## 2. Cài đặt theo từng dự án Web

Chỉ nên cài bộ skill này vào **thư mục gốc của các dự án có làm Frontend / Web / App** (không cần cài Global nếu dự án chỉ làm Backend):

### Trên Windows (PowerShell)
```powershell
git clone --depth 1 https://github.com/pbakaus/impeccable "$env:TEMP\impeccable"
New-Item -ItemType Directory -Force -Path ".agent\skills" | Out-Null
Copy-Item -Recurse -Force "$env:TEMP\impeccable\.agent\skills\impeccable" ".agent\skills\"
```

### Trên macOS / Linux (Bash)
```bash
git clone --depth 1 https://github.com/pbakaus/impeccable /tmp/impeccable
mkdir -p .agent/skills && cp -r /tmp/impeccable/.agent/skills/impeccable .agent/skills/
```

*(Giữ nguyên đường dẫn `.agent/skills/impeccable` vì các script detector bên trong gọi theo thư mục này).*

---

## 3. Các lệnh thiết kế & kiểm toán chuyên sâu

| Lệnh | Chức năng |
| :--- | :--- |
| **`/impeccable`** | Khởi tạo giao diện mới: agent hỏi 3 câu chốt hướng thẩm mỹ, dựng 4 phương án mẫu trên trình duyệt cho bạn chọn rồi mới viết code. |
| **`/impeccable critique`** | Đóng vai Design Director nhận xét thẳng các điểm yếu về phân cấp thị giác, typography và khoảng cách của trang hiện tại. |
| **`/impeccable polish`** | Tinh chỉnh chi tiết micro-interactions, căn lề, độ tương phản và trạng thái hover/focus. |
| **`/impeccable bolder`** | Tăng độ tương phản, điểm nhấn thị giác nếu giao diện đang quá nhạt nhòa. |
| **`/impeccable quieter`** | Tiết chế màu sắc, giảm nhiễu thị giác theo phong cách tối giản. |
| **`/impeccable audit`** | Chạy quét tự động lỗi accessibility (WCAG), tràn khung trên mobile và lỗi CSS. |

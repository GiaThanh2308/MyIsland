# PixelOffice (`KalebKE/PixelOffice`) — Màn Hình Văn Phòng Desktop Cho Claude & Codex

**Repository:** `https://github.com/KalebKE/PixelOffice`

## 1. Tổng quan & Vai trò

`PixelOffice` là ứng dụng desktop gọn nhẹ hiển thị một văn phòng Pixel-Art sinh động để theo dõi đồng thời trạng thái làm việc của **Claude Code** và **OpenAI Codex CLI**.

- **Nhận tín hiệu qua Hook:** Tự động phản ánh trạng thái của từng agent (đang suy nghĩ, đang chỉnh sửa mã nguồn, hoàn thành tác vụ hoặc đang chờ người dùng cấp quyền).
- **Chạy độc lập:** Có thể đặt ở màn hình phụ để theo dõi tiến độ của nhiều cửa sổ terminal cùng lúc.

---

## 2. Cài đặt & Cấu hình

```bash
# Clone repository
git clone https://github.com/KalebKE/PixelOffice.git
cd PixelOffice

# Cài đặt dependencies và khởi chạy
npm install
npm start
```

Sau khi mở ứng dụng, làm theo hướng dẫn trên màn hình để gắn hook trạng thái vào file cấu hình của **Claude Code** (`~/.claude/settings.json`) và **Codex CLI**.

---

## 3. So sánh nhanh với `Agent Guild`

| Tiêu chí | `KalebKE/PixelOffice` | `oddessentials/agent-guild` |
| :--- | :--- | :--- |
| **Phong cách đồ họa** | Pixel-Art 2D | Văn phòng 3D (6 chủ đề) |
| **Chat trực tiếp trong giao diện** | Không (chỉ quan sát) | Có (Terminal PTY nhúng sẵn) |
| **Hỗ trợ Google Antigravity (`agy`)** | Chưa hỗ trợ | Có sẵn thẻ riêng |
| **Hỗ trợ Claude Code & Codex CLI** | Có | Có |

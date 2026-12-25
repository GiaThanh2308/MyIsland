# Pixel Agents (`pixel-agents-hq/pixel-agents`) — Văn Phòng Pixel-Art Trong VS Code

**Repository:** `https://github.com/pixel-agents-hq/pixel-agents`

## 1. Tổng quan & Vai trò

`Pixel Agents` là tiện ích mở rộng cho **VS Code** biến các phiên **Claude Code** đang chạy ngầm thành các nhân vật hoạt hình Pixel-Art ngồi làm việc trong một văn phòng ảo.

- **Hoạt ảnh theo thời gian thực:** Khi Claude Code đang đọc file, gõ code hay chạy lệnh terminal, nhân vật tương ứng sẽ đổi hành động tại bàn làm việc và hiển thị bong bóng trạng thái.
- **Trình thiết kế văn phòng tích hợp:** Cho phép bạn tự sắp xếp bàn ghế, tường, cây cảnh và lưu layout văn phòng theo ý thích.

---

## 2. Cài đặt & Sử dụng

1. Mở **VS Code** -> vào mục **Extensions** (`Ctrl + Shift + X`).
2. Tìm kiếm **`Pixel Agents`** (hoặc cài từ repo `https://github.com/pixel-agents-hq/pixel-agents`).
3. Mở Command Palette (`Ctrl + Shift + P`) -> gõ **`Pixel Agents: Open Office`** để mở tab văn phòng bên cạnh cửa sổ code.
4. Mở terminal trong VS Code và chạy `claude` — nhân vật mới sẽ tự động xuất hiện trong phòng.

---

## 3. Lưu ý phạm vi hoạt động

- `Pixel Agents` là công cụ **quan sát trực quan thụ động** (đọc file log `.jsonl` của Claude Code), không có khung nhập chat trực tiếp bên trong hình vẽ văn phòng.
- Nếu bạn cần một văn phòng duy nhất để **vừa ngắm nhân vật vừa gõ chat điều khiển cả Claude Code, Codex CLI lẫn Antigravity CLI**, hãy sử dụng **`oddessentials/agent-guild`** (xem `docs/README_agent-guild.md`).

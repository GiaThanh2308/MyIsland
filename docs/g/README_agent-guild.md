# Agent Guild (`oddessentials/agent-guild`) — Văn Phòng 3D & Terminal Đa Agent

**Repository:** `https://github.com/oddessentials/agent-guild`

## 1. Tổng quan & Tính năng chính

`Agent Guild` là trình quản lý phiên làm việc cục bộ biến mỗi tiến trình AI CLI thật (PTY) thành một nhân vật tương tác trong không gian văn phòng 3D trên trình duyệt hoặc bên trong VS Code.

- **Chat trực tiếp trong 1 tab duy nhất:** Nhúng terminal thật vào từng nhân vật, giữ nguyên 100% phím tắt, slash-command (`/skills`, `/brainstorming`...) và cấu hình MCP gốc của từng hãng.
- **Hỗ trợ đa nền tảng:** Tích hợp sẵn thẻ khởi tạo nhanh cho **Claude Code**, **Codex CLI**, **Antigravity CLI (`agy`)**, **Grok**, **Docker Agent** và **Local Shell** (để chạy DeepSeek hoặc script tùy chỉnh).
- **Bền vững & chia đôi màn hình:** Đóng tab trình duyệt các agent vẫn chạy ngầm; hỗ trợ chế độ **Split** đặt 2 khung chat cạnh nhau và **Agent Guild MCP** để các agent tự đọc tiến độ của nhau.

---

## 2. Yêu cầu hệ thống & Cài đặt

- **Hệ điều hành:** Windows 10 (build 1809+) native, macOS 11+, hoặc Linux.
- **Môi trường:** Node.js phiên bản `>= 22.0.0`.

```bash
# Cài đặt toàn cục
npm install -g @oddessentials/agent-guild

# Kiểm tra sức khỏe môi trường
agent-guild doctor

# Khởi chạy dịch vụ và mở giao diện web
agent-guild
```

### Xử lý nếu cổng mặc định `47821` bị chiếm dụng (Windows)

```cmd
# Chạy tạm trên cổng 47822
set AGENT_GUILD_PORT=47822 && agent-guild

# Hoặc lưu cố định cổng 47822
setx AGENT_GUILD_PORT 47822
```

---

## 3. Hướng dẫn sử dụng thực chiến

1. **Chọn thư mục dự án:** Nhập đường dẫn dự án (ví dụ `C:\MyIsland`) vào ô **Working folder** ở thanh trên cùng.
2. **Khởi tạo phiên agent:** Bấm nút **New** trên các thẻ **Claude Code**, **Codex CLI**, **Antigravity CLI** để mở terminal và đăng nhập tài khoản lần đầu.
3. **Chạy thêm DeepSeek (tùy chọn):** Mở một thẻ **Local Shell (PowerShell)** và cấu hình endpoint Anthropic của DeepSeek để dùng chung giao diện Claude Code:
   ```powershell
   $env:ANTHROPIC_BASE_URL="https://api.deepseek.com/anthropic"
   $env:ANTHROPIC_AUTH_TOKEN="YOUR_DEEPSEEK_API_KEY"
   $env:ANTHROPIC_MODEL="deepseek-chat"
   $env:ANTHROPIC_SMALL_FAST_MODEL="deepseek-chat"
   $env:CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC="1"
   claude
   ```
4. **Bật không gian văn phòng 3D:** Bấm **Settings** (góc trên bên phải) -> tại mục **VIEW**, chọn **Yard** (có thể đổi bối cảnh tại mục **SKIN**: *Orbital*, *Guild*, *Professional*, *Grove*, *Gnomeland*, *Goblinville*).
5. **Thao tác trong văn phòng 3D:**
   - **Double-click** vào nhân vật để mở cửa sổ chat của agent đó.
   - Bấm **Split** ở góc trên bên phải cửa sổ chat để làm việc song song 2 agent.
   - Bật **Agent Guild MCP** trên từng thẻ công cụ để các agent tự kiểm tra trạng thái của nhau.

---

## 4. Lưu ý vận hành

- Lệnh `agent-guild stop` và `agent-guild restart` sẽ tắt toàn bộ tiến trình nền và đóng mọi phiên chat đang chạy.
- Nếu màn hình 3D **Yard** không hiển thị, hãy kiểm tra trình duyệt đã bật **Hardware Acceleration (WebGL)**.

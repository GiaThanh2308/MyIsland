# Antigravity-Mem (`blackmoon87/antigravity-mem`) — Bộ Nhớ Dài Hạn Xuyên Phiên

**Repository:** `https://github.com/blackmoon87/antigravity-mem` *(fork tối ưu từ `thedotmack/claude-mem`)*

## 1. Tổng quan & Vai trò

Giải quyết triệt để tình trạng agent bị "mất trí nhớ" mỗi khi mở phiên chat mới hoặc chạy lệnh `/clear`. Công cụ tự động ghi lại các thao tác sửa file, quyết định kiến trúc và cách fix bug, nén thành bản tóm tắt ngữ nghĩa lưu vào cơ sở dữ liệu **SQLite cục bộ** và tự động nạp lại ngữ cảnh liên quan ở phiên sau theo cơ chế 3 lớp (tiết kiệm ~10x token so với nhồi lịch sử thô).

---

## 2. Yêu cầu & Cài đặt

- **Yêu cầu:** Node.js phiên bản `>= 18.0.0`.

```bash
# Cài đặt cho Google Antigravity / Gemini CLI
npx antigravity-mem install --ide gemini-cli

# Cài đặt cho Claude Code (nếu dùng song song)
npx claude-mem install
```

Sau khi cài đặt xong, khởi động lại phiên CLI/IDE để kích hoạt worker nền và kết nối MCP.

---

## 3. Cách sử dụng

1. **Ghi nhớ tự động 100%:** Khi bạn làm việc bình thường trong dự án, công cụ tự động theo dõi các thay đổi quan trọng và lưu vào SQLite tại máy cá nhân (không gửi dữ liệu lên cloud ngoài).
2. **Tra cứu ký ức chủ động (`mem-search`):** Khi mở phiên mới và muốn tìm lại bối cảnh cũ, hãy nhắc trong khung chat:
   ```text
   Dùng mem-search tìm lại cách chúng ta đã xử lý lỗi kết nối database và cấu hình CORS ở các phiên trước.
   ```
3. **Quản lý trực quan qua Web UI:** Mở trình duyệt truy cập `http://localhost:37777` để xem danh sách các bản ghi nhớ, tìm kiếm theo từ khóa hoặc xóa các ghi chú lỗi thời.

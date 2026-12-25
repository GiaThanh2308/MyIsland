# Graphify (`Graphify-Labs/graphify`) — Bản Đồ Tri Thức Codebase AST

**Repository:** `https://github.com/Graphify-Labs/graphify`

## 1. Tổng quan & Vai trò

Khi dự án lớn dần, việc để agent dùng `grep` hoặc đọc hàng chục file mã nguồn sẽ làm phình context window và tốn rất nhiều token. `Graphify` phân tích cú pháp mã nguồn (**AST — Abstract Syntax Tree**) ngay trên máy cục bộ và dựng thành một **Knowledge Graph** truy vấn được bằng CLI với **0 token LLM**.

---

## 2. Yêu cầu & Cài đặt

- **Yêu cầu:** Python `3.11` đến `3.14` (cài qua `uv` hoặc `pip`).

```bash
# Cài đặt công cụ CLI graphifyy
uv tool install graphifyy
# Hoặc dùng pip nếu không có uv:
pip install graphifyy

# Đăng ký skill vào Google Antigravity
graphify antigravity install
```

*(Với Claude Code hoặc Codex CLI, bạn chỉ cần symlink thư mục skill `graphify` từ `~/.gemini/config/skills/graphify` sang `~/.claude/skills/` và `~/.codex/skills/`).*

---

## 3. Cách sử dụng

1. **Khởi tạo bản đồ cho dự án mới:** Mở chat trong thư mục dự án và gõ:
   ```text
   /graphify
   ```
   Công cụ sẽ quét toàn bộ mã nguồn, sinh ra cơ sở dữ liệu đồ thị quan hệ giữa các hàm, class, module và tạo file trực quan `graph.html` để bạn mở xem trên trình duyệt.
2. **Truy vấn phạm vi ảnh hưởng trước khi sửa code:**
   ```text
   Trước khi sửa hàm processOrder, hãy dùng graphify query kiểm tra toàn bộ các hàm và file đang gọi tới nó để đánh giá phạm vi ảnh hưởng.
   ```
3. **Cập nhật đồ thị sau khi thêm nhiều file mới:** Chạy lại `/graphify` để đồng bộ cấu trúc mới nhất.

# Superpowers (`obra/superpowers`) — Hệ Điều Hành Quy Trình Cho Coding Agent

**Repository:** `https://github.com/obra/superpowers`

## 1. Tổng quan & Vai trò

`obra/superpowers` là bộ skill chuẩn hóa quy trình phát triển phần mềm (SDLC), ngăn AI nhảy thẳng vào viết code cảm tính. Nó ép agent tuân thủ chuỗi kỷ luật từ khâu làm rõ yêu cầu đến kiểm thử và gỡ lỗi có hệ thống.

---

## 2. Cài đặt

### Với Google Antigravity CLI (`agy`)
```bash
agy plugin install https://github.com/obra/superpowers
```

### Với Claude Code (`claude`)
```bash
claude plugin marketplace add obra/superpowers-marketplace
claude plugin install superpowers@superpowers-marketplace
```

### Dùng chung cho cả Antigravity, Claude Code và Codex CLI (Khuyên dùng)
Clone repo vào thư mục chung `~/ai-agent-hub/superpowers` và tạo symlink/junction các thư mục con trong `skills/` sang:
- `~/.gemini/config/skills/` (Antigravity)
- `~/.claude/skills/` (Claude Code)
- `~/.codex/skills/` (Codex CLI)

---

## 3. Các lệnh & kỹ năng cốt lõi

| Skill / Lệnh | Giai đoạn | Tác dụng thực tế |
| :--- | :--- | :--- |
| **`/brainstorming`** | Trước khi code | Agent hỏi từng câu ngắn để làm rõ yêu cầu, edge cases và chốt thiết kế trước khi tạo file. |
| **`/using-git-worktrees`** | Chuẩn bị nhánh | Tạo nhánh làm việc cô lập để không làm hỏng code trên nhánh chính. |
| **`/writing-plans`** | Lập kế hoạch | Chia nhỏ tính năng thành các task độc lập 2–5 phút kèm file cần sửa và bước kiểm tra. |
| **`/test-driven-development`** | Viết code | Bắt buộc viết unit test thất bại (Red) trước, rồi mới viết code tối thiểu để pass test (Green). |
| **`/systematic-debugging`** | Sửa lỗi | Truy vết nguyên nhân gốc rễ theo 4 bước (tái hiện -> khoanh vùng -> giả thuyết -> vá lỗi), cấm sửa mò. |
| **`/verification-before-completion`** | Chốt task | Bắt buộc chạy lại toàn bộ lệnh test/build và kiểm tra output thực tế trước khi báo hoàn thành. |

---

## 4. Ví dụ prompt mẫu

```text
Hãy dùng quy trình brainstorming của superpowers để làm rõ yêu cầu và thiết kế kiến trúc cho tính năng xác thực người dùng bằng JWT trước khi viết bất kỳ dòng code nào.
```

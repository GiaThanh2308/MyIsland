# Agentic Awesome Skills (`sickn33/agentic-awesome-skills`) — Kho Skill Mở Rộng

**Repository:** `https://github.com/sickn33/agentic-awesome-skills` *(tên cũ: `antigravity-awesome-skills`)*

## 1. Tổng quan & Nguyên tắc sử dụng

Đây là kho lưu trữ hơn 1.900+ skill đã được chuẩn hóa định dạng YAML frontmatter cho hệ sinh thái Antigravity, Claude Code và Codex CLI.

> **Nguyên tắc quan trọng:** Không bao giờ tải toàn bộ 1.900+ skill vào máy. Hãy coi repo này như một "siêu thị" — chỉ trích xuất **đúng 1 thư mục skill** khi dự án phát sinh nhu cầu chuyên biệt (ví dụ: Docker, Supabase, Stripe, Playwright, Clean Code) để tránh làm phình context window.

---

## 2. Cách nhặt lẻ 1 skill vào dự án hiện tại

Thay `clean-code` trong các lệnh dưới đây bằng tên thư mục skill bạn cần lấy từ repo (ví dụ: `docker-expert`, `supabase-best-practices`, `nextjs-app-router-patterns`).

### Trên Windows (PowerShell)
```powershell
$skillName = "clean-code"
git clone --depth 1 https://github.com/sickn33/agentic-awesome-skills.git "$env:TEMP\ag-skills"
New-Item -ItemType Directory -Force -Path ".agents\skills" | Out-Null
Copy-Item -Recurse -Force "$env:TEMP\ag-skills\skills\$skillName" ".agents\skills\"
```

### Trên macOS / Linux (Bash)
```bash
SKILL_NAME="clean-code"
git clone --depth 1 https://github.com/sickn33/agentic-awesome-skills.git /tmp/ag-skills
mkdir -p .agents/skills && cp -r "/tmp/ag-skills/skills/$SKILL_NAME" .agents/skills/
```

---

## 3. Một số skill lẻ đáng lấy theo từng mảng công việc

- **Chất lượng code & Refactor:** `clean-code`, `code-review-checklist`, `refactoring-patterns`
- **Frontend & Full-stack:** `nextjs-app-router-patterns`, `react-best-practices`, `tailwind-design-system`
- **Backend & Database:** `supabase-best-practices`, `postgres-query-optimization`, `api-design-principles`
- **DevOps & Bảo mật:** `docker-expert`, `github-actions-workflows`, `security-audit`

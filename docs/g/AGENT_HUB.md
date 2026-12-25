# AI Agent Hub — Cẩm Nang Chuẩn Hóa Kỹ Năng & Quy Trình Đa Nền Tảng

Bộ tài liệu này tổng hợp kiến trúc chuẩn, quy trình làm việc và các bộ công cụ mã nguồn mở thực chiến nhất dành cho hệ sinh thái AI Coding Agent hiện đại: **Google Antigravity (`agy`)**, **Claude Code (`claude`)**, **OpenAI Codex CLI (`codex`)**, và **DeepSeek (`dsh` / API)**.

---

## 1. Cấu trúc thư mục tài liệu

```text
├── README.md                                 # Tài liệu tổng quan, quy trình chuẩn & lệnh đồng bộ đa agent
└── docs/
    ├── README_agent-guild.md                 # Văn phòng 3D & Terminal PTY gom tất cả agent vào 1 tab
    ├── README_superpowers.md                 # Bộ quy trình kỷ luật phần mềm (Brainstorm -> Plan -> TDD -> Debug)
    ├── README_antigravity-mem.md             # Bộ nhớ dài hạn xuyên phiên chat bằng SQLite cục bộ
    ├── README_graphify.md                    # Dựng Knowledge Graph codebase bằng AST (tốn 0 token LLM)
    ├── README_impeccable.md                  # Bộ thiết kế UI/UX & 63 quy tắc kiểm lỗi chống "AI Slop"
    ├── README_agentic-awesome-skills.md      # Kho skill mở rộng đa ngành (cách nhặt lẻ tránh phình context)
    ├── README_pixel-agents.md                # Văn phòng Pixel-Art quan sát Claude Code trong VS Code
    └── README_PixelOffice.md                 # Ứng dụng Desktop hiển thị trạng thái Claude Code & Codex CLI
```

---

## 2. Ma trận tương thích đa nền tảng

| Công cụ / Skill | Google Antigravity (`agy`) | Claude Code (`claude`) | OpenAI Codex CLI (`codex`) | DeepSeek (`dsh` / API) |
| :--- | :---: | :---: | :---: | :---: |
| **`oddessentials/agent-guild`** | Native Card | Native Card | Native Card | Qua Shell / Claude Endpoint |
| **`obra/superpowers`** | Native Plugin / Skill | Native Plugin / Skill | Symlink `~/.codex/skills` | Qua giao diện Claude Code |
| **`blackmoon87/antigravity-mem`** | Native (`gemini-cli`) | Native (`claude-code`) | Đọc chung SQLite / MCP | Qua giao diện Claude Code |
| **`Graphify-Labs/graphify`** | Native CLI + Skill | Native CLI + Skill | Chạy qua CLI `graphify` | Chạy qua CLI `graphify` |
| **`pbakaus/impeccable`** | `.agent/skills/` | `.claude/skills/` | `.codex/skills/` | Qua giao diện Claude Code |
| **`sickn33/agentic-awesome-skills`** | Chuẩn YAML gốc | Tương thích `SKILL.md` | Tương thích `SKILL.md` | Qua giao diện Claude Code |

---

## 3. Quy trình làm việc chuẩn 6 giai đoạn (Spec-Driven Development)

Thay vì ra lệnh cảm tính ("Vibe Coding"), hãy vận hành các agent theo chu trình 6 bước khép kín:

1. **Thiết lập hiến pháp dự án (`AGENTS.md`):** Giữ ngắn gọn dưới 200 dòng ở thư mục gốc dự án, ghi rõ tech stack, lệnh build/test/lint và các quy tắc cấm. Chạy `graphify` để lập bản đồ cấu trúc mã nguồn.
2. **Viết đặc tả trước khi code (`spec.md`):** Dùng `/brainstorming` để agent hỏi làm rõ yêu cầu, chốt luồng dữ liệu, edge cases và tiêu chí nghiệm thu. **Con người duyệt file này trước khi sang bước tiếp theo.**
3. **Lập kế hoạch & cô lập nhánh (`plan.md`):** Chia nhỏ công việc thành các task độc lập 2–5 phút (`/writing-plans`). Nếu chạy nhiều agent song song, tách nhánh bằng `git worktree`.
4. **Thực thi gắn với vòng lặp tự kiểm chứng (TDD Loop):** Ép agent viết test fail trước (`/test-driven-development`), sau đó viết code và tự chạy test/linter trong terminal cho đến khi pass.
5. **Kiểm toán chéo bằng phiên sạch ngữ cảnh:** Không dùng chính phiên vừa viết code để tự review. Mở một agent khác (ví dụ Codex review code của Claude) đối chiếu `git diff` với `spec.md`.
6. **Hợp nhất & dọn sạch ngữ cảnh (`/clear`):** Lưu quyết định kiến trúc quan trọng vào bộ nhớ dài hạn, sau đó chạy `/clear` trước khi bắt đầu tính năng mới để tránh phình context window.

---

## 4. Cài đặt nhanh & Đồng bộ 1 kho Skill dùng chung

Nguyên tắc vàng: **Không cài tràn lan hàng trăm skill vào Global** để tránh xung đột quy trình và làm chậm agent. Chỉ cài bộ lõi vào thư mục chung `~/ai-agent-hub` rồi tạo liên kết (Symlink / Junction) sang từng CLI.

### Trên Windows (PowerShell)

```powershell
# 1. Tải bộ quy trình lõi Superpowers
New-Item -ItemType Directory -Force -Path "$env:USERPROFILE\ai-agent-hub" | Out-Null
git clone https://github.com/obra/superpowers.git "$env:USERPROFILE\ai-agent-hub\superpowers"

# 2. Tạo Junction liên kết sang Claude Code, Codex CLI và Antigravity CLI
$hubSkills = "$env:USERPROFILE\ai-agent-hub\superpowers\skills"
$targets = @(
    "$env:USERPROFILE\.claude\skills",
    "$env:USERPROFILE\.codex\skills",
    "$env:USERPROFILE\.gemini\config\skills"
)
foreach ($t in $targets) {
    New-Item -ItemType Directory -Force -Path $t | Out-Null
    Get-ChildItem -Directory $hubSkills | ForEach-Object {
        $link = Join-Path $t $_.Name
        if (!(Test-Path $link)) {
            cmd /c mklink /J "`"$link`"" "`"$($_.FullName)`""
        }
    }
}
```

### Trên macOS / Linux (Bash / Zsh)

```bash
mkdir -p ~/ai-agent-hub
git clone https://github.com/obra/superpowers.git ~/ai-agent-hub/superpowers

for target in ~/.claude/skills ~/.codex/skills ~/.gemini/config/skills; do
    mkdir -p "$target"
    for skill in ~/ai-agent-hub/superpowers/skills/*; do
        ln -sfn "$skill" "$target/$(basename "$skill")"
    done
done
```

---

## 5. Mẹo giao cho AI tự đọc bộ tài liệu này và tự cài đặt

Sau khi giải nén thư mục này vào dự án (ví dụ `C:\MyIsland\docs\agent-guides\`), bạn có thể mở **Claude Code** hoặc **Antigravity CLI** và nhập prompt sau:

```text
Hãy đọc toàn bộ các file trong thư mục docs/agent-guides/ và tự động kiểm tra môi trường máy hiện tại, sau đó cài đặt và cấu hình đầy đủ các công cụ lõi (superpowers, graphify, antigravity-mem, impeccable) cho hệ thống của tôi.
```

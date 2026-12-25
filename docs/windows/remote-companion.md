# Thiết kế kỹ thuật: MyIsland Remote Companion (Phase 0)

> **Cập nhật kiến trúc thực tế trên `main` (Integration & Polish):**
> - **Phương án A (không thêm `.csproj`):** Toàn bộ lõi transport/auth/storage/runner WPF-free nằm trong `src/MyIsland/Modules/Remote/Core/` (được kiểm tra tự động không tham chiếu `System.Windows` / `PresentationFramework` trong `RemoteCompanionChecks.VerifyCoreIsWpfFree()`).
> - **`src/MyIsland/Modules/Agents/` hiện có trên `main` và đã đấu nối trực tiếp:** `AgentsModule` đăng ký `IAgentApprovalBridge` / `AgentsModule` qua `ModuleContext.Services` (chỉ khi không ở chế độ `ReadOnly`), `RemoteService` gắn `RemoteAgentBridgeAdapter` vào `RemoteHost` và chuyển tiếp `AgentApprovalCreatedEvent` / `AgentApprovalResolvedEvent` từ `EventBus` sang `RemoteEventHub`.
> - **Route đã nối đầy đủ khớp `src/MyIsland.RemoteWeb/js/api.js`:**
>   - `GET /api/v1/approvals` (scope `agents:approve`)
>   - `POST /api/v1/approvals/{request_id}/respond` (`409 Conflict` kèm `resolved_by`/`resolution`, `410 Gone`, `422 Unprocessable`)
>   - `GET /api/v1/sessions` (scope `sessions:read`, hỗ trợ `cursor`, gộp phiên `Modules/Agents/` + phiên remote đang chạy)
>   - `GET /api/v1/sessions/{session_id}/transcript` (`AgentTranscriptReader`, phân trang, giới hạn kích thước, redaction)
> - **PWA `src/MyIsland.RemoteWeb/`:** Đóng gói gzip nhúng vào `MyIsland.exe` qua `EmbedRemoteWebAssets` (hỗ trợ override `MYISLAND_REMOTEWEB_DIR`). Công tắc `pair-e2ee-toggle` hiện tạm khóa (`false`) do kênh đang dùng mã hóa **Tailscale WireGuard** và server-side E2EE envelope chưa bật.
> - **Ổn định runtime:** `PairingService.Authenticate` debounce ghi `devices.json` (`>= 60s`); WebSocket xử lý control frame `Ping (0x09)` -> `Pong (0x0A)` + keepalive 25s theo kết nối; `SessionRunnerService.SendMessage` bắt/log/trả lỗi khi ghi stdin thất bại; `FileAccessService.CommitUploadAsync` xóa file `.part` khi mismatch `ExpectedSha256`.

> **Phạm vi tài liệu gốc (Phase 0):** Chốt kiến trúc, đặc tả REST API + WebSocket v1, mô hình bảo mật, Write Scope và rủi ro khảo sát ban đầu từ codebase.

- **Nhánh mục tiêu:** Windows 10/11, .NET 10, WPF, x64 (`net10.0-windows10.0.22621.0`).
- **Quy ước ràng buộc:** Tuân thủ `AGENTS.md`, `CLAUDE.md`, `ARCHITECTURE.md` (CPU idle `<= 0.1%`, RAM `< 80 MB`, không polling, không `System.Windows.Forms`, `TieredCompilation=false`, secret lưu trong Windows Credential Manager / `PasswordVault` hoặc DPAPI) và `docs/windows/development.md`.
- **Trạng thái khảo sát:** Thực hiện trên HEAD `eb22bb5` (kèm đối chiếu lịch sử git commit `71eb315` cho `Modules/Agents/`).
- **Trạng thái thiết kế:** Đã chốt 4 quyết định đầu vào để sẵn sàng triển khai **Phiên 2** (xem mục [7.3 Quyết định đã chốt cho Phiên 2](#73-quyết-định-đã-chốt-cho-phiên-2)).

---

## 1. Kết quả khảo sát code hiện có

### 1.1 Phát hiện quan trọng: `src/MyIsland/Modules/Agents/` đã bị xóa ở HEAD

Tại commit `eb22bb5` (`final test`), toàn bộ 16 file (4.520 dòng) của `src/MyIsland/Modules/Agents/` đã bị xóa khỏi working tree và `ModuleList.cs` hiện chỉ đăng ký 8 module (`stats`, `media`, `ai`, `filetray`, `notifications`, `volume`, `timer`, `weather`). Tuy nhiên toàn bộ 16 file vẫn còn nguyên trong lịch sử git tại commit `71eb315`:

- `AgentsModule.cs` (1.415 dòng): đăng ký tab/settings/pill/glance/gamebar, lắng nghe named pipe `\\.\pipe\MyIsland.Agents` (kèm suffix `MYISLAND_INSTANCE`), quản lý hàng đợi `AgentApprovalRequest`, `ApprovalSafetyLock` 700 ms, fallback toast/DB của Antigravity và T3 Code.
- `AgentHook.cs` (489 dòng): verb CLI `MyIsland.exe agent [codex|antigravity] [--wait]`, chạy trước khi WPF khởi động; parse stdin JSON, bỏ qua tool read-only, gửi event qua pipe và chờ phản hồi 2 chiều tối đa `295_000` ms (`AgentDecisionReply(Decision, Reason)`).
- `HookFiles.cs` (501 dòng): quản lý cài/gỡ/backup (`.bak` và `.myisland-backup`) cho `ClaudeHooks` (`~/.claude/settings.json`), `CodexHooks` (`~/.codex/config.toml` / hooks), `AntigravityHooks` (`~/.gemini/config/hooks.json`, `~/.gemini/settings.json`).
- `AgentsViews.cs` (814 dòng): segment pill/gamebar và thẻ Glance tương tác 2 chiều (`Allow` / `Deny` / `Focus`, dismiss, done notice 7 s tạm dừng khi hover).
- `AgentsSnapshot.cs` (54 dòng): projection read-only cho `Core/Consumers/` (`MyIsland.exe agents --json`), pseudonymize ID qua `ConsumerIdentity` (HMAC-SHA256) và làm sạch chuỗi qua `ConsumerProtocol.Text()`.
- `AgentUsage.cs` (174 dòng): `UsageReader` đọc tăng dần file `.jsonl` của Claude Code (cùng thư mục `subagents/*.jsonl`) để tính token/chi phí ước tính và lấy `aiTitle` / `customTitle`.

Ngoài ra, `README.md`, `docs/windows/README.md` và `ARCHITECTURE.md` vẫn mô tả `Modules/Agents/` và `MyIsland.Agents` (tài liệu đang lệch so với HEAD).

### 1.2 Khảo sát `src/MyIsland/Modules/FileTray/PhoneShare/`

- `PhoneShareServer.cs`: HTTP/1.1 tự viết trên `TcpListener`, `Connection: close`, tối đa 32 kết nối, stream 128 KB qua `ArrayPool<byte>`, hỗ trợ `Range` đơn (`206 Partial Content`, chưa có `ETag`/`If-Range`), upload trực tiếp (`PUT /u`) và chunked (`POST /u/begin`, `PUT /u/part`, `DELETE /u/part`, `POST /u/commit`). Chưa hỗ trợ Keep-Alive và WebSocket.
- `PhoneShareHttp.cs`: parser thuần không phụ thuộc socket (rất phù hợp để tái sử dụng): `ParseHead` (từ chối header framing trùng), `ParseRange`, `SanitizeName` (chặn traversal, device name `CON`/`NUL`/`COM1..9`, ký tự bidi/control, giới hạn 120 ký tự), `TokenMatches` (fixed-time), `ResolveClientIp`, `ContentDisposition` (RFC 6266/5987), `MimeType`.
- `PhoneShareSession.cs`: phiên 30 phút (tối đa 4 giờ) giữ `Token`, `QrSecret`, `AuthCookie`, `Pin` 6 số **trong RAM**, danh sách `SharedFile` theo `Id` số tăng dần, `SharedTextItem`, `IdleTimeoutTracker`, `PinRateLimiter`.
- `PhoneShareService.cs`: gắn chặt với WPF (`Application.Current.Exit`, `System.Windows.Clipboard`, `DispatcherTimer`, `Theme.ThemeManager.CurrentAccentHex`), `FileTrayService`, `TransferHistoryStore` (`%LocalAppData%\MyIsland\transfer_history.json`) và `CloudflareTunnel`.
- `PhoneSharePage.cs`: 537 dòng HTML/CSS/JS nhúng trong C# với CSP có `script-src 'unsafe-inline'`.
- `CloudflareTunnel.cs`: chạy `cloudflared tunnel --url http://127.0.0.1:<port> --no-autoupdate` hoặc fallback `ssh ... nokey@localhost.run`, quản lý tiến trình bằng Windows Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`).
- `PinRateLimiter.cs`: sliding window 5 phút, lockout 60 s (5 lần/IP, 20 lần toàn cục), thread-safe, injectable clock; tuy nhiên `_clients` không dọn bucket hết hạn.
- `QrCode.cs`: encoder ISO/IEC 18004 thuần không phụ thuộc WPF (level M, version 1..10, tối đa 213 byte). Lưu ý giới hạn 213 byte khá chặt nếu nhồi URL + E2EE key vào QR.
- `TransferHistoryStore.cs`: lưu JSON atomic qua `Core/AtomicFile.cs`, tối đa 200 mục.

### 1.3 Khảo sát `Core/Consumers/`, `ModuleList.cs` và `Contracts.cs`

- `Core/Consumers/` (`ConsumerProtocol.cs`, `ConsumerCli.cs`, `ConsumerHost.cs`, `ConsumerIdentity.cs`, `ConsumerPipeIdentity.cs`) cố ý **không phụ thuộc WPF**. Các thực hành tốt cần tái sử dụng:
  - Pipe local với `PIPE_REJECT_REMOTE_CLIENTS` (`pipeMode = 8`), `FILE_FLAG_FIRST_PIPE_INSTANCE` (`0x80000u`), DACL bảo vệ `O:{sid}D:P(A;;GA;;;{sid})` và client xác minh đúng SID owner (tránh lỗi token Elevated gán owner = Administrators).
  - Serialization `JsonNamingPolicy.SnakeCaseLower`, `UnmappedMemberHandling.Disallow`, `MaxDepth = 32`, giới hạn cứng `MaxRequest` / `MaxResponse` / `DeadlineMs` / `MaxClients`.
  - Pseudonymization qua HMAC-SHA256 (`ConsumerIdentity`) và lọc ký tự điều khiển/bidi (`ConsumerProtocol.Text()`).
- `ModuleList.cs` là file duy nhất biết tên các module. `Program.Main` tra `ModuleList.Verbs` trước khi load bất kỳ type WPF nào.
- `Contracts.cs` đã hỗ trợ `ModuleInfo.DefaultEnabled = false` (opt-in cục bộ qua `LocalEnabledModules`, không xuất hiện trong setup code) và `ModuleContext.Consumers`.
- `Shell/PowerAndSessionWatcher.cs` đã có cơ chế event-driven theo dõi `SessionLock`, `SessionUnlock`, `Suspend`, `Resume`, `BatterySaver`.
- `MyIsland.csproj` hiện chỉ có 2 NuGet runtime package (`CommunityToolkit.Mvvm`, `SkiaSharp`) và không dùng ASP.NET Core / Kestrel.

---

## 2. Kiến trúc tách lớp (sẵn sàng bóc `RemoteHost` ở Phase 5)

### 2.1 Nguyên tắc thiết kế

1. **Tách hoàn toàn logic transport/auth/storage/runner khỏi WPF:** Toàn bộ HTTP/1.1, WebSocket RFC 6455, crypto E2EE, pairing, whitelist file, transcript reader và process runner nằm trong assembly không tham chiếu WPF (`UseWPF=false`).
2. **Boundary rõ giữa Session 1+ (Desktop Interactive) và Session 0 (Windows Service tương lai):**
   - Trong Phase 1 đến 4, `RemoteHost` chạy in-process (background thread pool, không chạm UI thread) bên trong `MyIsland.exe` để giữ RAM thấp và tránh 2 tiến trình.
   - Khi sang Phase 5 (Windows Service / headless daemon cho Wake-on-LAN & rút file khi khóa màn hình hoặc chưa mở GUI), chỉ cần di chuyển `RemoteHost` sang executable riêng và thay implementation cục bộ của các interface desktop bằng cầu nối Named Pipe (`\\.\pipe\MyIsland.RemoteBridge`, cùng mô hình bảo mật `ConsumerHost`).
3. **Không dùng ASP.NET Core / Kestrel trong `MyIsland.exe`:** Kestrel kéo theo hàng chục MB working set và nhiều assembly ngoài, dễ phá ngưỡng cứng `< 80 MB` RAM và làm chậm cold start. Khuyến nghị tiếp tục dùng **HTTP/1.1 + RFC 6455 WebSocket gọn nhẹ** trên `TcpListener` (có keep-alive, streaming chunked qua `ArrayPool<byte>`, mở rộng từ các helper thuần của `PhoneShareHttp`).
4. **Zero-polling & tài nguyên nhàn rỗi:** Không có timer < 1 s khi không có client. Khi tắt Remote Companion (`DefaultEnabled: false` hoặc switch Off), không mở socket, không tạo thread, không tạo pipe.

### 2.2 Sơ đồ kiến trúc

```mermaid
flowchart TB
    Phone["Điện thoại / PWA (MyIsland.RemoteWeb)"]
    Tunnel["Tùy chọn: Tunnel / Relay (Cloudflare / Custom)<br/>E2EE tầng ứng dụng AES-256-GCM"]
    Direct["LAN / Tailscale (bind thủ công)"]

    subgraph HostBoundary["RemoteHost Boundary (Phase 1-4: in-proc | Phase 5: Windows Service)"]
        HttpWs["HTTP/1.1 + WebSocket v1 Server<br/>(Default: 127.0.0.1:port)"]
        E2EE["E2EE Envelope Middleware<br/>(X25519 + HKDF + AES-256-GCM)"]
        Auth["Auth & Pairing Service<br/>(SHA-256 token hash, RateLimiter, Scopes)"]
        Files["Whitelisted File Service<br/>(Canonicalize, Deny-list, Range + ETag, Resumable Upload)"]
        Sessions["Read-Only Transcript Service<br/>(Paginated JSONL, Redaction, Hard Caps)"]
        Runner["Whitelisted Project Runner<br/>(ArgumentList, Job Object, Stream Delta)"]
        Approvals["Approval Coordinator<br/>(CAS single-winner, TTL <= 290s, Sync Hub)"]
        WoL["Phase 5: Wake-on-LAN / Lock-screen Pull"]
    end

    subgraph DesktopBoundary["Desktop Interactive Session (Session 1+ / MyIsland.exe)"]
        ModRemote["Modules/Remote (WPF Tab, Settings, QR, Status)"]
        ModFileTray["Modules/FileTray (Pinned Items Live List)"]
        ModAgents["Modules/Agents (Pipe MyIsland.Agents + PC Glance Card)"]
        Secrets["Windows Credential Manager / PasswordVault / DPAPI"]
    end

    Phone --> Direct --> HttpWs
    Phone --> Tunnel --> E2EE --> HttpWs
    HttpWs --> Auth
    HttpWs --> Files
    HttpWs --> Sessions
    HttpWs --> Runner
    HttpWs --> Approvals
    Auth -.-> Secrets
    Files -.->|"IRemoteFileCatalog (in-proc / RemoteBridge pipe)"| ModFileTray
    Approvals -.->|"IRemoteAgentBridge (in-proc / RemoteBridge pipe)"| ModAgents
    ModRemote -->|"IRemoteHostControl"| HostBoundary
```

### 2.3 Các interface ranh giới (Abstraction Contracts)

Các interface đặt trong `MyIsland.RemoteCore` (không tham chiếu WPF):

| Interface | Trách nhiệm | Phase 1-4 (In-proc) | Phase 5 (Windows Service) |
| --- | --- | --- | --- |
| `IRemoteSecretStore` | Lưu/đọc pepper, server identity keypair, E2EE keys | `PasswordVault` / DPAPI `CurrentUser` | DPAPI `LocalMachine` + ACL riêng cho service account (hoặc service vault) |
| `IRemoteDeviceStore` | Persist bảng thiết bị đã ghép cặp (chỉ lưu hash token + scopes + metadata + `revokedAt`) | `AtomicFile` tại `Paths.DataDir/remote/devices.json` | File cấu hình service có ACL chặt |
| `IRemoteFileCatalog` | Lấy danh sách file ghim trong FileTray + thư mục whitelist do user chọn + thư mục Inbox | Đọc snapshot in-memory từ `FileTray` (qua delegate) + `remote.json` | Đọc `whitelist.json` đã ký/khóa + đồng bộ FileTray qua `RemoteBridge` khi GUI online |
| `IRemoteAgentBridge` | Nhận event approval/status và gửi quyết định `allow`/`deny`/`ask`/`answers`, yêu cầu focus cửa sổ PC | Adapter/contract gọn trong `Modules/Remote/` (không restore `Modules/Agents/` từ `71eb315`); trả `503 desktop_offline` / `unavailable` khi chưa có nguồn agent nối vào | Qua duplex named pipe `\\.\pipe\MyIsland.RemoteBridge` (khi GUI offline: chỉ trả `desktop_offline`, không mở pipe `MyIsland.Agents` ra ngoài) |
| `IRemoteTranscriptSource` | Đọc transcript read-only có phân trang theo `sessionId` đã pseudonymize | Đọc file được phép trong `~/.claude/projects/`, Codex/Antigravity roots | Tương tự (nếu service account có quyền đọc user profile đã cấu hình) |
| `IRemoteSessionRunner` | Khởi chạy, gửi message tiếp và hủy session trong whitelist dự án | `Process` + `ArgumentList` + Job Object | `RemoteBridge` hoặc chạy dưới user token qua Task/Broker (không chạy code dự án dưới `SYSTEM`!) |
| `IRemoteEventSink` | Phát event realtime (approval, transfer, chat delta, status) tới các kết nối WebSocket | Ring buffer + WS broadcast | Không đổi |

> **Ràng buộc Session 0 quan trọng cho Phase 5:** Windows Service chạy ở Session 0 không thể focus cửa sổ Win32 (`SetForegroundWindow`), không thể đọc `Clipboard`, không thể đọc `DPAPI CurrentUser` của user và tuyệt đối **không** được chạy CLI agent của user bằng quyền `LOCAL SYSTEM`. Ở Phase 5, Service chỉ đảm nhiệm Wake-on-LAN, giữ listener mạng, phục vụ **Whitelist File Pull / Inbox Upload khi khóa màn hình** và chuyển tiếp approval/chat/start-session qua `\\.\pipe\MyIsland.RemoteBridge` khi Desktop app đang hoạt động.

---

## 3. Đề xuất cấu trúc thư mục & Giữ `MyIsland.sln` gọn

### 3.1 Lựa chọn giữ `MyIsland.sln` gọn nhất

So sánh 2 phương án:

- **Phương án A (không thêm csproj):** Đặt toàn bộ code vào `src/MyIsland/Modules/Remote/Core/`. Nhược điểm: không có ranh giới biên dịch chống import nhầm `System.Windows.*`, sang Phase 5 sẽ phải tách lại và sửa namespace.
- **Phương án B (Khuyến nghị, đã chốt):** Chỉ thêm **đúng 1 project C# duy nhất** vào `MyIsland.sln` ở Phase 1-4 là `src/MyIsland.RemoteCore/MyIsland.RemoteCore.csproj` (`TargetFramework = net10.0-windows10.0.22621.0`, **`UseWPF = false`**). `MyIsland.RemoteWeb/` nằm ngoài `MyIsland.sln` và được **nhúng nén vào Embedded Resource của `MyIsland.RemoteCore`** để giữ nguyên bố cục phát hành single-exe `MyIsland.exe` (có đường override thư mục tĩnh khi dev, ví dụ qua biến môi trường hoặc đường dẫn dev cục bộ, và luôn tôn trọng `Settings.ReadOnly` / chế độ `Diagnostic`). Sang Phase 5 mới thêm `src/MyIsland.RemoteHost/` (Windows Service/headless daemon).

Lý do Phương án B tối ưu:
1. Trình biên dịch **bảo đảm cứng** không có bất kỳ tham chiếu WPF/UI nào lọt vào `RemoteCore`.
2. `MyIsland.WindowsTests` / `MyIsland.RemoteTests` có thể test trực tiếp HTTP/WS/E2EE/Auth/Range/PathGuard mà không cần khởi tạo WPF `Application`.
3. Phase 5 bóc `RemoteHost` gần như chỉ là tạo entry-point `Program.cs` tham chiếu `MyIsland.RemoteCore`.
4. `MyIsland.sln` chỉ tăng 1 project nhỏ trong toàn bộ Phase 1-4.

### 3.2 Cây thư mục đề xuất

```text
src/
├── MyIsland/
│   └── Modules/
│       └── Remote/                          # WPF adapter (chỉ sống trong MyIsland.exe)
│           ├── RemoteModule.cs              # INotchModule, ICadenceAware, IDisposable (DefaultEnabled: false)
│           ├── RemoteState.cs               # ObservableObject (set-if-changed, UI thread only)
│           ├── RemoteSettings.cs            # Cấu hình không nhạy cảm (remote.json, excluded from SetupCode)
│           ├── RemoteBridgeServer.cs        # Local pipe adapter cho Phase 5 (chưa bật mặc định ở Phase 1-4)
│           ├── RemoteAgentAdapter.cs        # Implement IRemoteAgentBridge gắn với AgentsModule
│           ├── RemoteFileCatalogAdapter.cs  # Implement IRemoteFileCatalog gắn với FileTrayState
│           ├── RemoteSecretStore.cs         # PasswordVault / DPAPI CurrentUser
│           ├── RemoteTab.xaml(.cs)          # Tab điều khiển, pairing QR, thiết bị đã ghép cặp, whitelist
│           ├── RemoteSettingsSection.cs     # Cài đặt bind IP, port, tunnel/E2EE, revoke all, audit log
│           └── RemoteSegments.cs            # Badge nhỏ trên pill/glance khi có phiên remote hoạt động
│
├── MyIsland.RemoteCore/                     # Class library WPF-free (UseWPF=false)
│   ├── MyIsland.RemoteCore.csproj
│   ├── Contracts/
│   │   ├── RemoteInterfaces.cs              # IRemoteSecretStore, IRemoteDeviceStore, IRemoteAgentBridge, ...
│   │   ├── RemoteDtos.cs                    # DTO REST/WS v1 (SnakeCaseLower, strict validation)
│   │   └── RemoteErrors.cs                  # Error codes & HTTP status mapping
│   ├── Security/
│   │   ├── TokenService.cs                  # Tạo opaque token, SHA-256/HMAC hashing, fixed-time compare
│   │   ├── PairingService.cs                # Challenge một lần, TTL 2 phút, QR payload builder
│   │   ├── RateLimiter.cs                   # Sliding window có dọn bucket hết hạn (TTL/LRU cap)
│   │   ├── E2eeEnvelope.cs                  # X25519/ECDH + HKDF-SHA256 + AES-256-GCM framing & anti-replay
│   │   └── PathGuard.cs                     # Canonicalize, prefix check, reparse-point block, deny-list
│   ├── Transport/
│   │   ├── HttpHeadParser.cs                # Tái sử dụng logic thuần từ PhoneShareHttp (không sửa PhoneShare)
│   │   ├── RemoteHttpServer.cs              # HTTP/1.1 keep-alive, Range+ETag, streaming chunks, size caps
│   │   ├── WebSocketConnection.cs           # RFC 6455 minimal server framing (text/binary/ping/pong/close)
│   │   ├── RemoteEventHub.cs                # Sequenced ring buffer (200 events) + fanout + backpressure
│   │   └── TunnelAdapter.cs                 # Optional tunnel runner (fix StrictHostKeyChecking, verify hash)
│   ├── Services/
│   │   ├── FileAccessService.cs             # Whitelist browse, Range pull, bitmap resumable inbox upload
│   │   ├── ApprovalCoordinator.cs           # CAS single-winner, AskUserQuestion answers, expiry sync
│   │   ├── TranscriptReaderService.cs       # Read-only paginated JSONL parser, redaction, line/page caps
│   │   └── SessionRunnerService.cs          # Whitelisted project start/message/cancel + Job Object
│   └── Storage/
│       └── JsonDeviceStore.cs               # Atomic persistence chỉ chứa hash token & metadata
│
└── MyIsland.RemoteWeb/                      # PWA tĩnh (ngoài MyIsland.sln)
    ├── index.html                           # CSP chặt: default-src 'self'; không 'unsafe-inline'
    ├── manifest.webmanifest                 # Installable PWA
    ├── sw.js                                # Service worker cache shell tĩnh (KHÔNG cache API/file nhạy cảm)
    ├── css/app.css                          # Dark/Light responsive mobile-first
    └── js/
        ├── app.js                           # Router 5 tab (Pair, Files, Approvals, Sessions, Chat)
        ├── crypto.js                        # WebCrypto ECDH + HKDF + AES-256-GCM
        ├── api.js                           # REST v1 + resumable upload + Range download
        └── ws.js                            # WebSocket v1 reconnect + lastSeq resume
```

---

## 4. Đặc tả REST API & WebSocket Schema v1

### 4.1 Quy ước chung

- **Base path:** `/api/v1` (REST) và `/ws/v1` (WebSocket).
- **JSON convention:** `snake_case`, UTF-8, `max_depth = 32`, từ chối trường không xác định (`Disallow`) ở các request mutating.
- **Kích thước tối đa mặc định:**
  - Header HTTP: `16 KB`.
  - JSON request body: `64 KB` (riêng `POST /inbox/text`: `256 KB`).
  - JSON response body: `512 KB` (riêng `transcript`: `256 KB`).
  - WebSocket frame: `64 KB`.
- **Headers bắt buộc trên response:** `Cache-Control: no-store`, `Referrer-Policy: no-referrer`, `X-Content-Type-Options: nosniff`, `X-Remote-Schema: 1`.
- **Định dạng lỗi thống nhất:**
  ```json
  {
    "schema_version": 1,
    "error": {
      "code": "conflict",
      "message": "Approval was already resolved on PC Glance.",
      "retry_after_seconds": null,
      "details": {}
    }
  }
  ```
- **Mã lỗi chuẩn:** `bad_request` (400), `unauthorized` (401), `forbidden` (403), `not_found` (404), `conflict` (409), `gone` (410), `payload_too_large` (413), `range_not_satisfiable` (416), `unprocessable` (422), `rate_limited` (429), `desktop_offline` (503), `insufficient_storage` (507).
- **Phân trang:** Cursor mờ (opaque string base64url), query `cursor` + `limit` (mặc định `20`, tối đa `50`). Response trả `next_cursor` (`null` nếu hết).
- **Authentication:** Mọi endpoint trừ `GET /api/v1/health` và `POST /api/v1/pair/complete` bắt buộc `Authorization: Bearer <access_token>` (không chấp nhận token trên URL query string).
- **E2EE wrapper (khi đi qua tunnel/relay):** Mọi JSON body và WS text frame có thể bọc trong `{"e2ee":1,"kid":"<key_id>","seq":42,"nonce":"<b64url-12B>","ct":"<b64url>"}` với header `X-MyIsland-E2EE: 1`. Xem mục 5.4.

---

### 4.2 Phần 1: Device Pairing & Auth

#### QR Pairing Payload (chỉ tạo từ UI PC qua `IRemoteHostControl`, không mở endpoint HTTP tạo pairing ra mạng)

```text
https://<host-or-tunnel>/pair#<base64url-json>
```

> Lưu ý: Đặt thông tin pairing trong URL **fragment `#...`** để trình duyệt không bao giờ gửi mã pairing hoặc khóa E2EE lên relay/proxy log trong request line HTTP. Nếu dùng `QrCode.cs` (level M, tối đa 213 byte), dùng format gọn ngăn bằng `.`:
> `v1.<pairing_id>.<one_time_code>.<srv_pub_b64url>.<e2ee_flag>` (khoảng 110 đến 140 byte, vừa gọn version 6..8). Nếu URL tunnel dài khiến tổng > 213 byte, Phase 2 mở rộng `QrCode.cs` lên version 14 (level M: 458 byte) hoặc hiển thị nút copy link ghép cặp.

Nội dung sau khi giải mã fragment:
- `pairing_id`: 12 byte random (base64url), dùng 1 lần, TTL **120 giây**.
- `code`: 128-bit secret một lần (chỉ lưu hash trên server).
- `server_pubkey`: X25519 (hoặc P-256) public key dài hạn hoặc ephemeral để client tính shared secret và xác thực fingerprint ngoài băng.
- `e2ee`: `1` nếu bắt buộc mã hóa đầu-cuối (mặc định `1` khi qua tunnel).

#### Endpoints

1. **`GET /api/v1/health`** (public, tối thiểu thông tin, không lộ hostname/path/user)
   ```json
   {
     "schema_version": 1,
     "status": "ok",
     "desktop_online": true,
     "e2ee_required": true,
     "pairing_open": true
   }
   ```

2. **`POST /api/v1/pair/complete`** (rate limit chặt: 5 lần/IP/5 phút, 10 lần toàn cục/5 phút; khóa challenge ngay sau 3 lần sai)
   - Request:
     ```json
     {
       "pairing_id": "aB3d...",
       "code": "xY9z...",
       "device_name": "iPhone 16 Pro",
       "device_pubkey": "<base64url-spki-or-raw-pubkey>",
       "requested_scopes": ["files:read", "files:write", "agents:approve", "sessions:read", "sessions:start", "chat:write"]
     }
     ```
   - Response `201 Created`:
     ```json
     {
       "schema_version": 1,
       "device_id": "dev_9f1c2e...",
       "pc_label": "WORKSTATION",
       "granted_scopes": ["files:read", "files:write", "agents:approve", "sessions:read"],
       "access_token": "<opaque-256bit-b64url>",
       "access_expires_at": "2026-12-26T00:00:00Z",
       "refresh_token": "<opaque-256bit-b64url>",
       "refresh_expires_at": "2027-01-25T00:00:00Z",
       "server_pubkey_fingerprint": "SHA256:4a8c..."
     }
     ```
   - Lưu ý: Trên PC, `granted_scopes` mặc định bị giới hạn theo profile user chọn lúc bấm "Ghép cặp thiết bị" (ví dụ mặc định bật `files:read`, `files:write`, `agents:approve`, `sessions:read`; `sessions:start` và `chat:write` yêu cầu user tick rõ). Access token sống ngắn (12 giờ), refresh token xoay vòng mỗi lần dùng (rotation + reuse detection: phát hiện dùng lại refresh token cũ sẽ thu hồi cả device).

3. **`POST /api/v1/auth/refresh`**
   - Request: `{ "device_id": "dev_...", "refresh_token": "..." }`
   - Response `200 OK`: `{ "access_token": "...", "access_expires_at": "...", "refresh_token": "...", "refresh_expires_at": "..." }`

4. **`POST /api/v1/auth/logout`** (revoke token hiện tại)
   - Response: `204 No Content`.

5. **`GET /api/v1/devices`** (scope: `devices:read` hoặc chỉ chính thiết bị gọi; quản trị toàn bộ danh sách thiết hiện ở PC UI)
   - Response `200 OK`: danh sách thiết bị (chỉ trả `device_id`, `device_name`, `scopes`, `created_at`, `last_seen_at`, `revoked_at`, **tuyệt đối không trả hash token**).

6. **`DELETE /api/v1/devices/{device_id}`** (thu hồi ngay tức thì; đóng mọi WS connection gắn với `device_id` đó)
   - Response: `204 No Content`.

---

### 4.3 Phần 2: Whitelist File Pull (`HTTP Range`/resume) & Inbox Upload

Mọi định danh file/thư mục đều là `root_id` mờ (ví dụ `tray` cho FileTray pinned items, `wl_<hash>` cho thư mục whitelist) kèm `file_id` hoặc `rel_path` tương đối đã qua `PathGuard`. Không bao giờ nhận hoặc trả đường dẫn ổ đĩa tuyệt đối (`C:\...`).

#### Endpoints

1. **`GET /api/v1/files/roots`** (scope: `files:read`)
   ```json
   {
     "schema_version": 1,
     "roots": [
       { "root_id": "tray", "label": "FileTray Pinned", "kind": "tray", "count": 4, "readonly": true },
       { "root_id": "wl_8a21f3", "label": "Documents-Share", "kind": "folder", "count": null, "readonly": true }
     ],
     "inbox_enabled": true
   }
   ```

2. **`GET /api/v1/files/roots/{root_id}/entries?path=&cursor=&limit=50`** (scope: `files:read`)
   - `path`: đường dẫn tương đối bằng `/` (trống = gốc). Từ chối `..`, `\`, `:`, null byte, segment bắt đầu bằng ký tự cấm.
   - Response `200 OK`:
     ```json
     {
       "schema_version": 1,
       "root_id": "tray",
       "path": "",
       "entries": [
         {
           "handle": "fh_3c89a1...",
           "name": "BaoCao_Q4.pdf",
           "is_dir": false,
           "size": 2516582,
           "mime": "application/pdf",
           "modified_at": "2026-12-25T10:15:00Z",
           "etag": "\"sha256-trunc-128bit\"",
           "missing": false
         }
       ],
       "next_cursor": null
     }
     ```

3. **`HEAD /api/v1/files/pull/{handle}`** và **`GET /api/v1/files/pull/{handle}`** (scope: `files:read`)
   - Hỗ trợ `Accept-Ranges: bytes`, `Range: bytes=start-end` (một range đơn theo RFC 9110, trả `206 Partial Content` + `Content-Range`).
   - Bắt buộc trả strong `ETag` (dẫn xuất từ size + mtimeUtcTicks + fileId, hoặc hash đối với file nhỏ) và xử lý **`If-Range`** / **`If-Match`**: nếu file trên PC thay đổi giữa các lần resume, trả `200` (với `If-Range`) hoặc `412 Precondition Failed` (với `If-Match`) để client tải lại từ đầu thay vì ghép hỏng file.
   - Luôn trả `Content-Disposition: attachment; filename="..."; filename*=UTF-8''...` (tái sử dụng `PhoneShareHttp.ContentDisposition`).
   - Nếu đi qua tunnel yêu cầu E2EE: dùng **`POST /api/v1/files/pull/{handle}`** hoặc header `X-MyIsland-E2EE: 1` trả stream đóng khung AES-256-GCM chunked (mỗi frame 256 KB có sequence index chống reorder).
   - Khi trả `416 Range Not Satisfiable`, đính kèm `Content-Range: bytes */<size>`.

4. **`POST /api/v1/inbox/uploads`** (scope: `files:write`)
   - Request:
     ```json
     {
       "name": "IMG_2041.HEIC",
       "size": 128900000,
       "chunk_size": 4194304,
       "sha256": null,
       "client_upload_id": "cu_771..."
     }
     ```
   - Response `201 Created`:
     ```json
     {
       "schema_version": 1,
       "upload_id": "up_19ab...",
       "chunk_size": 4194304,
       "max_size": 4294967296,
       "expires_at": "2026-12-26T01:00:00Z",
       "received_chunks": []
     }
     ```
   - Server kiểm tra quota dung lượng (`DiskReserve = 64 MB` + giới hạn tối đa mỗi upload/phiên do user cấu hình) và sanitize tên bằng `PhoneShareHttp.SanitizeName`.

5. **`GET /api/v1/inbox/uploads/{upload_id}`** (scope: `files:write`)
   - Trả danh sách các chunk đã ghi hoàn chỉnh (bitmap / range đã flush) để client **resume chính xác** mà không phải gửi lại từ byte 0 và không bị lỗ hổng sparse file như `PhoneShareServer` hiện tại.

6. **`PUT /api/v1/inbox/uploads/{upload_id}/parts?offset=<bytes>&index=<chunk_index>`** (scope: `files:write`)
   - Kiểm tra khóa per-upload (cho phép retry tuần tự an toàn, idempotent khi gửi lại cùng `index` + `offset`), yêu cầu `Content-Length` khớp kích thước chunk (chunk cuối <= `chunk_size`), từ chối nếu vượt `expected_size`.
   - Response `200 OK`: `{ "index": 3, "bytes_received_contiguous": 16777216, "complete": false }`.

7. **`POST /api/v1/inbox/uploads/{upload_id}/commit`** (scope: `files:write`)
   - Xác minh **100% chunk bitmap đã đầy** (không có lỗ hổng) và đối chiếu `sha256` (nếu client gửi lên).
   - Move atomic `.part` sang tên duy nhất trong thư mục Inbox; nếu thiếu chunk trả `409 Conflict` kèm `missing_chunks`.
   - Response `201 Created`: `{ "saved_name": "IMG_2041 (2).HEIC", "size": 128900000, "sha256": "..." }`.

8. **`DELETE /api/v1/inbox/uploads/{upload_id}`** (scope: `files:write`): hủy và xóa `.part`.

9. **`POST /api/v1/inbox/text`** (scope: `files:write`, tối đa `256 KB`): gửi đoạn văn bản/URL vào Inbox / TransferGlance trên PC.

---

### 4.4 Phần 3: Agent Approvals 2 chiều (`allow` / `deny` / `ask` + `AskUserQuestion`)

Đồng bộ chặt chẽ với thẻ Glance trên PC (`Modules/Agents/AgentsModule.cs` và `AgentsViews.cs`).

#### Endpoints

1. **`GET /api/v1/approvals`** (scope: `agents:approve`)
   - Response `200 OK`:
     ```json
     {
       "schema_version": 1,
       "desktop_online": true,
       "approvals": [
         {
           "request_id": "req_98f1...",
           "session_id": "ses_4a12...",
           "agent": "claude",
           "project_alias": "api-gateway",
           "kind": "tool_permission",
           "tool": "Bash",
           "risk_level": "high",
           "summary": "Bash: npm test -- --watch=false",
           "detail": "Run test suite in workspace",
           "can_respond_2way": true,
           "version": 1,
           "created_at": "2026-12-25T14:10:00Z",
           "expires_at": "2026-12-25T14:14:50Z",
           "question": null
         },
         {
           "request_id": "req_aa02...",
           "session_id": "ses_4a12...",
           "agent": "claude",
           "project_alias": "api-gateway",
           "kind": "ask_user_question",
           "tool": "AskUserQuestion",
           "risk_level": "low",
           "summary": "Chọn chiến lược migration DB",
           "can_respond_2way": true,
           "version": 1,
           "created_at": "2026-12-25T14:11:00Z",
           "expires_at": "2026-12-25T14:15:50Z",
           "question": {
             "items": [
               {
                 "id": "q1",
                 "header": "Migration",
                 "prompt": "Nên giữ backward compatibility cho bảng users cũ?",
                 "multi_select": false,
                 "allow_other": true,
                 "options": [
                   { "label": "Có (dual-write)", "description": "An toàn khi rollback" },
                   { "label": "Không (cutover)", "description": "Đơn giản hơn" }
                 ]
               }
             ]
           }
         }
       ]
     }
     ```
   - `risk_level`: `low` | `medium` | `high` (tool shell/execute/delete/network như `Bash`, `PowerShell`, `run_command` gắn `high` để PWA bắt buộc xác nhận 2 bước / giữ hoặc vuốt, tương ứng tinh thần `ApprovalSafetyLock` 700 ms trên PC).
   - `expires_at` **luôn <= `created_at + 290s`** (thấp hơn `AgentHook.ReplyTimeoutMs = 295_000`).
   - Với Antigravity fallback từ toast/DB (`CanRespond2Way = false`), `can_respond_2way = false`; PWA chỉ hiện trạng thái và nút `Mở trên PC` (`decision = "focus"`), API từ chối `allow`/`deny` với `422 Unprocessable Entity`.

2. **`POST /api/v1/approvals/{request_id}/respond`** (scope: `agents:approve`)
   - Request (cho `tool_permission`):
     ```json
     {
       "decision": "allow",
       "reason": null,
       "expected_version": 1,
       "confirm_high_risk": true
     }
     ```
   - Request (cho `ask_user_question`):
     ```json
     {
       "decision": "allow",
       "answers": [
         { "question_id": "q1", "selected_labels": ["Có (dual-write)"], "other_text": null }
       ],
       "expected_version": 1
     }
     ```
   - `decision`: `"allow"` | `"deny"` | `"ask"` (chuyển về prompt gốc trên PC / focus cửa sổ IDE).
   - **Ngữ nghĩa đồng bộ 2 chiều (Single-Winner CAS):**
     - `ApprovalCoordinator` dùng `Interlocked` / `lock` chuyển trạng thái `Pending -> Resolved` đúng **1 lần duy nhất**.
     - Nếu người dùng vừa bấm trên **PC Glance** (hoặc thiết bị khác), API trả **`409 Conflict`** kèm `{ "resolved_by": "pc_glance", "resolution": "deny", "resolved_at": "..." }` và broadcast `approval.resolved` để mọi client đóng thẻ ngay lập tức.
     - Nếu hook đã ngắt kết nối hoặc hết hạn: trả **`410 Gone`**.
     - Nếu `risk_level == "high"` và `decision == "allow"` mà thiếu `confirm_high_risk: true`: trả **`422 Unprocessable Entity`**.
   - **Lưu ý nâng cấp `AgentHook` / `AgentsModule`:** Cần mở rộng `AgentDecisionReply` từ `(Decision, Reason)` thành `(Decision, Reason, Answers?)` để `AskUserQuestion` trả JSON chuẩn cho Claude Code/Codex khi hook hỗ trợ `updatedInput` / answers; đồng thời `BuildPayload` cần giữ nguyên mảng `questions` thay vì chỉ trích `questions[0].question`.

---

### 4.5 Phần 4: Past Sessions (Read-only transcript, phân trang, giới hạn kích thước)

1. **`GET /api/v1/sessions?status=&provider=&project_id=&cursor=&limit=20`** (scope: `sessions:read`)
   - `status`: `ready` | `working` | `needs_you` | `done` | `all`.
   - `provider`: `claude` | `codex` | `antigravity` | `all`.
   - Chỉ trả session thuộc whitelist dự án (hoặc session live do user bật tùy chọn "Cho phép xem tất cả phiên đang chạy").
   - Response `200 OK`:
     ```json
     {
       "schema_version": 1,
       "coverage": "whitelisted_projects_and_known_transcripts",
       "sessions": [
         {
           "session_id": "ses_4a12...",
           "provider": "claude",
           "project_id": "prj_71d2...",
           "project_alias": "MyIsland",
           "title": "Remote companion design",
           "status": "done",
           "tracking_source": "hook",
           "updated_at": "2026-12-25T14:00:00Z",
           "has_transcript": true,
           "can_continue": true,
           "usage": {
             "status": "ok",
             "tokens": 184200,
             "estimated_usd": 0.42,
             "pricing_complete": true
           }
         }
       ],
       "next_cursor": "eyJvZmYiOjIwfQ"
     }
     ```
   - `usage.status` tuân theo quy ước của `AgentsSnapshot`: khi chưa có dữ liệu trả `"unavailable"` hoặc `"pending"` với `tokens: null` (không bịa số `0`).

2. **`GET /api/v1/sessions/{session_id}`** (scope: `sessions:read`)
   - Metadata chi tiết phiên, số message ước lượng, `transcript_size_bytes`, danh sách `subagent_count` (không trả đường dẫn OS tuyệt đối).

3. **`GET /api/v1/sessions/{session_id}/transcript?cursor=&limit=30&direction=backward`** (scope: `sessions:read`)
   - **Giới hạn cứng chống OOM/DoS:**
     - `limit`: mặc định `30`, tối đa `50` message/trang.
     - Giới hạn mỗi dòng JSONL đọc tối đa `1 MB` (vượt ngưỡng đánh dấu `truncated: true`, bỏ qua phần dư, không nhân đôi buffer vô hạn như `UsageReader` cũ).
     - Giới hạn mỗi nội dung message/tool output: `16 KB` (`truncated: true` kèm byte length gốc).
     - Tổng payload 1 response tối đa `256 KB`.
     - **Redaction cơ bản trước khi trả:** che các pattern token phổ biến (`sk-...`, `ghp_...`, `Bearer ...`, `Authorization: ...`, cookie) bằng `[REDACTED]`.
   - Response `200 OK`:
     ```json
     {
       "schema_version": 1,
       "session_id": "ses_4a12...",
       "direction": "backward",
       "items": [
         {
           "item_id": "msg_104",
           "role": "user",
           "kind": "text",
           "ts": "2026-12-25T13:55:00Z",
           "text": "Hãy khảo sát cấu trúc PhoneShare...",
           "truncated": false
         },
         {
           "item_id": "msg_105",
           "role": "assistant",
           "kind": "tool_use",
           "tool": "read_file",
           "summary": "read_file: PhoneShareServer.cs",
           "ts": "2026-12-25T13:55:04Z",
           "truncated": false
         }
       ],
       "prev_cursor": "b_104",
       "next_cursor": null,
       "has_more": true
     }
     ```

---

### 4.6 Phần 5: Start a Session (chỉ whitelist dự án) & Remote Chat (stream realtime)

#### Endpoints

1. **`GET /api/v1/projects`** (scope: `sessions:start` hoặc `sessions:read`)
   - Chỉ trả các thư mục dự án đã được user chủ động thêm vào whitelist trên PC UI:
     ```json
     {
       "schema_version": 1,
       "projects": [
         {
           "project_id": "prj_71d2...",
           "alias": "MyIsland",
           "available_providers": ["claude", "codex"],
           "active_runs": 0
         }
       ]
     }
     ```

2. **`POST /api/v1/sessions/start`** (scope: `sessions:start`)
   - Request:
     ```json
     {
       "project_id": "prj_71d2...",
       "provider": "claude",
       "prompt": "Chạy build và tóm tắt lỗi nếu có.",
       "model": null,
       "permission_mode": "ask",
       "client_request_id": "cr_5f1a..."
     }
     ```
   - Ràng buộc bảo mật bắt buộc:
     - `project_id` phải tồn tại trong whitelist; từ chối mọi path tự do.
     - `permission_mode` chỉ cho phép `"ask"` (mặc định) hoặc `"plan"` (read-only); **không cho phép remote tự bật mode bỏ qua xác nhận (`bypassPermissions` / `yolo`)**.
     - Khởi chạy process bằng `ProcessStartInfo.ArgumentList` (tuyệt đối không nối chuỗi `cmd.exe /c` hay shell string), gắn vào **Windows Job Object** (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`), giới hạn tối đa N phiên remote chạy đồng thời (mặc định `2`).
     - Idempotent theo `client_request_id` (lưu cache ngắn 5 phút).
   - Response `202 Accepted`:
     ```json
     {
       "schema_version": 1,
       "session_id": "ses_remote_88c1",
       "run_id": "run_001",
       "status": "starting"
     }
     ```

3. **`POST /api/v1/sessions/{session_id}/messages`** (scope: `chat:write`)
   - Gửi prompt tiếp nối vào phiên remote đang hỗ trợ multi-turn stdin/stream (hoặc resume an toàn theo `provider` + `session_id` trong cùng `project_id` whitelist).
   - Request: `{ "text": "Giải thích chi tiết hơn bước 2", "client_message_id": "cm_9a..." }`
   - Response `202 Accepted`: `{ "run_id": "run_002", "status": "queued" }`.

4. **`POST /api/v1/sessions/{session_id}/cancel`** (scope: `chat:write`)
   - Gửi tín hiệu hủy nhẹ (SIGINT/CTRL_BREAK hoặc đóng stdin); sau timeout 5 s thì terminate Job Object của riêng run đó.
   - Response `200 OK`: `{ "session_id": "ses_remote_88c1", "status": "cancelling" }`.

---

### 4.7 WebSocket `/ws/v1` Schema & Vòng đời

#### Kết nối & Xác thực

- Kết nối tới `wss://<host>/ws/v1` (hoặc `ws://127.0.0.1:<port>/ws/v1` nội bộ).
- **Không truyền Bearer token trong query string.** Client xác thực bằng frame đầu tiên trong vòng **5 giây** (nếu quá hạn đóng mã `4001`):
  ```json
  { "v": 1, "type": "auth", "id": "c1", "payload": { "access_token": "...", "last_seq": 120, "subscriptions": ["approvals", "sessions", "chat", "files"] } }
  ```
- Server trả:
  ```json
  { "v": 1, "type": "auth.ok", "id": "c1", "ts": "2026-12-25T14:12:00Z", "payload": { "device_id": "dev_...", "current_seq": 125, "resumed": true, "desktop_online": true } }
  ```
  Nếu `last_seq` đã trượt khỏi ring buffer (200 event gần nhất), trả `resumed: false` và client chủ động gọi lại REST snapshot.

#### Envelope chung

```json
{
  "v": 1,
  "type": "<event_name>",
  "seq": 126,
  "ts": "2026-12-25T14:12:03Z",
  "payload": {}
}
```

#### Danh mục message type v1

| Hướng | `type` | Nội dung `payload` |
| --- | --- | --- |
| C -> S | `auth` | `{ access_token, last_seq?, subscriptions[] }` |
| C -> S | `ping` | `{ client_ts }` |
| C -> S | `chat.subscribe` / `chat.unsubscribe` | `{ session_id }` |
| S -> C | `auth.ok` / `auth.error` | trạng thái auth, `current_seq`, `resumed`, `desktop_online` |
| S -> C | `pong` | `{ client_ts, server_ts }` |
| S -> C | `sync.required` | `{ reason: "buffer_overflow" | "reconnected", current_seq }` |
| S -> C | `desktop.status` | `{ desktop_online, locked }` |
| S -> C | `approval.created` | Toàn bộ object approval (giống mục 4.4) |
| S -> C | `approval.updated` | `{ request_id, version, expires_at }` |
| S -> C | `approval.resolved` | `{ request_id, resolution, resolved_by: "pc_glance"|"remote:<id>"|"ide_foreground"|"hook_disconnected"|"timeout", resolved_at }` |
| S -> C | `file.transfer` | `{ transfer_id, direction, name, percent, state, error? }` |
| S -> C | `session.status` | `{ session_id, provider, project_id, status, title?, updated_at }` |
| S -> C | `chat.delta` | `{ session_id, run_id, message_id, chunk_index, text }` (coalesce mỗi ~50 ms để giảm frame overhead trên 4G) |
| S -> C | `chat.tool` | `{ session_id, run_id, tool, summary, state: "running"|"done"|"error" }` |
| S -> C | `chat.message.complete` | `{ session_id, run_id, message_id, finish_reason, truncated }` |
| S -> C | `chat.error` | `{ session_id, run_id, code, message }` |

- Keepalive: server gửi Ping RFC 6455 (hoặc JSON `ping`) mỗi `25 s`; đóng sau `60 s` không phản hồi.
- Backpressure: mỗi client có hàng đợi send bounded (`64` frame hoặc `512 KB`). Nếu client 4G chậm làm đầy queue, server cắt và phát `sync.required` khi client nối lại để tránh giữ RAM vô hạn.

---

## 5. Mô hình bảo mật

### 5.1 Ranh giới mạng (Bind nội bộ, không lộ pipe/port nội bộ)

- **Mặc định bind:** `127.0.0.1:<port>` (ephemeral hoặc port user chọn riêng cho Remote, ví dụ khác `47821`).
- **Chế độ LAN / Tailscale:** User tự chọn rõ một IP cụ thể (ví dụ IP interface Tailscale `100.x.y.z`) thay vì mặc định `0.0.0.0`.
- **CẤM tuyệt đối** mở trực tiếp hoặc reverse-proxy ra LAN/Internet:
  - `\\.\pipe\MyIsland.Agents`
  - `\\.\pipe\MyIsland.Notify`
  - `\\.\pipe\MyIsland.Consumer`
  - `\\.\pipe\MyIsland.Debug`
  - `127.0.0.1:47821` (HTTP của Notifications)
- Mọi thao tác từ bên ngoài đều phải đi qua `RemoteHttpServer` với auth token hash, scope check, rate limit và `PathGuard`.
- Chặn CSRF/DNS rebinding trên endpoint cục bộ: kiểm tra header `Host` khớp allowlist (`127.0.0.1`, `localhost`, IP Tailscale đã chọn, hoặc hostname tunnel hiện hành) và `Origin` khớp allowlist.

### 5.2 Lưu trữ Token & Secret

- **Phía server (`devices.json`):** Chỉ lưu `SHA-256(pepper || token)` (hoặc `HMAC-SHA256(pepper, token)`), **không bao giờ lưu plaintext** access token, refresh token hay pairing code. So sánh luôn dùng `CryptographicOperations.FixedTimeEquals`.
- **Secret dài hạn:**
  - `pepper` 256-bit để hash token.
  - Private key của server dùng cho E2EE/pairing.
  - Lưu trong **Windows Credential Manager / `Windows.Security.Credentials.PasswordVault`** (hoặc fallback `DPAPI` `ProtectedData.Protect(..., DataProtectionScope.CurrentUser)` nếu cần blob > giới hạn kích thước của PasswordVault).
  - Sang Phase 5 (Windows Service): lưu secret dịch vụ ở file DPAPI `LocalMachine` kèm NTFS ACL chỉ cho service account + Administrators, và không trộn với credential `CurrentUser` của Desktop app.
- **Thu hồi & Xoay vòng:** Hỗ trợ revoke từng thiết bị và "Revoke All" (xoay lại `pepper` để vô hiệu hóa toàn bộ token trong 1 thao tác).
- **Rate Limiting:** Kế thừa ý tưởng sliding window của `PinRateLimiter` nhưng bắt buộc có **dọn bucket hết hạn** (TTL sweep + max cap ví dụ 2.048 IP buckets) để không bị phình RAM khi bị spam IP. **Không tin tưởng mù** `CF-Connecting-IP` / `X-Forwarded-For` cho các quyết định bảo mật: chỉ dùng header đó khi request đến qua socket loopback của tiến trình tunnel do chính `MyIsland` quản lý, và luôn áp rate limit **toàn cục** + **theo `device_id`** song song với per-IP.

### 5.3 Chặn Path Traversal & Cô lập Filesystem

`PathGuard` kiểm tra mọi thao tác đọc/duyệt/ghi file theo đúng thứ tự:

1. Decode URL đúng 1 lần; từ chối double-encoding (`%252e%252e`), null byte `\0`, ký tự điều khiển/bidi, `..`, Alternate Data Streams (`:` sau tên file), dấu `\`, reserved Windows device names (`CON`, `PRN`, `AUX`, `NUL`, `COM1..9`, `LPT1..9`).
2. `Path.GetFullPath(Path.Combine(canonicalRoot, relPath))` và xác nhận bắt đầu bằng `canonicalRoot + Path.DirectorySeparatorChar` (`StringComparison.OrdinalIgnoreCase`).
3. **Kiểm tra symlink / junction / reparse point:** duyệt từng cấp thư mục từ root đến target, từ chối nếu bất kỳ segment nào có `FileAttributes.ReparsePoint` (chống symlink escape khỏi whitelist).
4. **Hard Deny-List (cấm tuyệt đối dù user vô tình thêm thư mục cha vào whitelist):**
   - Toàn bộ `Paths.DataDir` / `%LocalAppData%\MyIsland` (và `MYISLAND_DATA_DIR`).
   - Thư mục credential nhạy cảm khi duyệt folder whitelist: `.ssh`, `.gnupg`, `.aws`, `.azure`, `.kube`, `.credentials.json`, `auth.json`, `*.pfx`, `*.p12`, `*.pem`, `*.key`, `id_rsa*`, `id_ed25519*`.
5. **Chỉ phục vụ:**
   - File đang ghim trong `FileTray` (theo opaque `handle`, kiểm tra deny-list).
   - Thư mục whitelist do user tự chọn (kiểm tra cả deny-list và reparse-point).
   - File transcript đã đăng ký bởi hook/provider trong session whitelist (read-only, đi qua `TranscriptReaderService`, không mở qua endpoint `files/pull`).
6. Upload Inbox luôn ghi vào thư mục Inbox riêng do user chọn (tách khỏi thư mục app), đổi tên qua `PhoneShareHttp.SanitizeName`, ghi `.part` rồi atomic move khi commit.

### 5.4 Kế hoạch mã hóa đầu-cuối (E2EE) qua Tunnel / Relay

Do `cloudflared` Quick Tunnel và `localhost.run` **giải mã TLS tại máy chủ trung gian**, HTTPS của tunnel KHÔNG đủ bảo vệ prompt, code, transcript, file hay quyết định approval trước nhà cung cấp relay.

- **Kênh khuyến nghị mặc định (đã chốt cho Phiên 2):** Bind `127.0.0.1` + IP **Tailscale** cấu hình tay (WireGuard E2EE sẵn ở tầng mạng, không qua relay đọc được dữ liệu). Trong Phiên 2, **chưa bắt buộc** triển khai Cloudflare Quick Tunnel và E2EE tầng ứng dụng, nhưng vẫn giữ nguyên khung header `X-MyIsland-E2EE`, trường `e2ee_required` và envelope schema trong spec v1 để mở rộng không phá tương thích.
- **Khi bật Tunnel / Relay trung gian (lộ trình sau Phiên 2, bắt buộc E2EE tầng ứng dụng):**
  1. **Trao đổi khóa:** Trong bước QR Pairing, client nhận `server_pubkey` (X25519 hoặc P-256) qua URL `#fragment` (không bao giờ gửi qua HTTP). Client gửi `device_pubkey` ở `pair/complete`; hai bên dẫn xuất `shared_key = HKDF-SHA256(ECDH(priv, pub), salt=pairing_id, info="myisland-remote-v1")` (hoặc ephemeral keypair per-connection để có Forward Secrecy khi thiết lập WS/phiên).
  2. **Mã hóa payload:** `AES-256-GCM` (có sẵn trong `System.Security.Cryptography.AesGcm` trên .NET 10 và `crypto.subtle` trên WebCrypto iOS Safari / Android Chrome).
     - Nonce 96-bit: `prefix (4 byte hướng C2S/S2C) || uint64 counter tăng dần` (cấm tuyệt đối tái sử dụng nonce).
     - AAD: `"v1|" + kid + "|" + method_or_type + "|" + seq`.
     - Chống replay: server và client từ chối `seq` trùng hoặc cũ ngoài sliding window.
  3. **Stream file lớn:** Mã hóa theo từng chunk `256 KB` (`index`, `is_last`, `nonce`, `ciphertext + 16B tag`) để không phải nạp toàn bộ file vào RAM trên PC lẫn điện thoại.
  4. **SSH fallback hardening:** Không tái sử dụng `-o StrictHostKeyChecking=no -o UserKnownHostsFile=NUL` của `LocalhostRunTunnelProcess`; phải pin host key hoặc tắt fallback `localhost.run` nếu không có pinned key khi dùng cho Remote Companion.
  5. **Tải `cloudflared.exe`:** Bổ sung kiểm tra Authenticode/SHA-256 pinned thay vì chỉ check header `MZ` và `--version`.

---

## 6. Phân định Write Scope (Phiên 2, 3, 4, 5)

> **Điều kiện tiên quyết đã chốt trước Phiên 2:** **Không** restore `src/MyIsland/Modules/Agents/` từ commit `71eb315`; giữ nguyên hiện trạng repository (HEAD `eb22bb5` không có `Modules/Agents/`) và dựng adapter/contract gọn trong `MyIsland.RemoteCore` + `Modules/Remote` (`DefaultEnabled: false`). Phiên 2 ưu tiên Tailscale (bind `127.0.0.1` + Tailscale IP), QR pairing 1 lần cấp token (hash + Credential Manager/DPAPI + revoke + rate limit), và nhúng nén `MyIsland.RemoteWeb` vào resource của `MyIsland.RemoteCore`. Tách Windows Service (`RemoteHost`) để sau (Phiên 5).

| Phiên | Mục tiêu chính | File / Thư mục ĐƯỢC phép sửa | Ngoại lệ file dùng chung tối thiểu | CẤM sửa |
| --- | --- | --- | --- | --- |
| **Phiên 2** | **Core Transport (`127.0.0.1` + Tailscale IP), QR Pairing/Auth (token hash, Credential Manager/DPAPI, revoke, rate limit), khung E2EE v1 (chưa bắt buộc tunnel), Whitelist File Pull (Range+ETag) & Resumable Inbox Upload + nhúng nén `MyIsland.RemoteWeb` (Pair & Files, có dev override & tôn trọng `ReadOnly`/`Diagnostic`)** | `src/MyIsland.RemoteCore/Contracts/**`, `Security/**`, `Transport/**`, `Storage/**`, `Services/FileAccessService.cs`, `src/MyIsland/Modules/Remote/**` (trừ adapter Agents/Sessions đầy đủ), `src/MyIsland.RemoteWeb/**` (tabs Pair, Files), `tests/MyIsland.RemoteTests/**` (mới) | `MyIsland.sln` (thêm `MyIsland.RemoteCore` + `MyIsland.RemoteTests`), `src/MyIsland/MyIsland.csproj` (`ProjectReference` tới `RemoteCore` + `InternalsVisibleTo`), `src/MyIsland/Modules/ModuleList.cs` (1 dòng `remote`, `DefaultEnabled: false`) | `Modules/FileTray/**` (chỉ đọc `FileTrayState` qua adapter; không đổi protocol `PhoneShare`), `Modules/Notifications/**`, `Core/**`, `Shell/**`, `Interop/**` |
| **Phiên 3** | **Agent Approvals 2 chiều (`allow`/`deny`/`ask` + `AskUserQuestion`) qua contract/adapter gọn & đồng bộ PC Glance + PWA Approvals tab** | `src/MyIsland.RemoteCore/Services/ApprovalCoordinator.cs`, cập nhật nhỏ trong `Contracts/RemoteDtos.cs` & `Transport/RemoteEventHub.cs`, `src/MyIsland/Modules/Remote/RemoteAgentAdapter.cs`, `src/MyIsland.RemoteWeb/js/**` (tab Approvals), `tests/MyIsland.RemoteTests/**` | Không restore `Modules/Agents/` từ `71eb315`; chỉ chạm `Modules/Agents/**` nếu sau này repo có sẵn module đó (hoặc tạo adapter riêng trong `Modules/Remote/`) | `Modules/FileTray/**`, `Modules/Notifications/**`, `Shell/**`, `Core/**`, `Theme/**`, `Interop/**` |
| **Phiên 4** | **Past Sessions (read-only transcript, phân trang, redaction), Whitelisted Project Start & Remote Chat realtime streaming + PWA Sessions/Chat tabs** | `src/MyIsland.RemoteCore/Services/TranscriptReaderService.cs`, `src/MyIsland.RemoteCore/Services/SessionRunnerService.cs`, cập nhật `Contracts/RemoteDtos.cs`, `src/MyIsland/Modules/Remote/RemoteTab.xaml(.cs)` (thêm quản lý project whitelist), `src/MyIsland.RemoteWeb/**` (tabs Sessions & Chat), `tests/MyIsland.RemoteTests/**` | Không restore `Modules/Agents/` từ `71eb315`; đọc qua contract `IRemoteTranscriptSource` / `IRemoteSessionRunner` | `Modules/FileTray/**`, `Modules/Notifications/**`, `Modules/Ai/**`, `Core/**`, `Shell/**`, `Interop/**` |
| **Phiên 5** | **Bóc `RemoteHost` sang Windows Service / headless daemon (Wake-on-LAN & rút file khi khóa màn hình) + cầu nối `\\.\pipe\MyIsland.RemoteBridge`** | `src/MyIsland.RemoteHost/**` (mới), `src/MyIsland/Modules/Remote/RemoteBridgeServer.cs`, `src/MyIsland.RemoteCore/Services/WakeOnLanService.cs` (mới), `src/MyIsland.RemoteCore/Contracts/**` (bridge protocol), `docs/windows/remote-companion.md`, `tests/MyIsland.RemoteTests/**` | `MyIsland.sln` (thêm `MyIsland.RemoteHost`), script packaging trong `scripts/` nếu đóng gói service (giữ nguyên tên asset `MyIsland.exe` và `MyIsland-self-contained.zip`) | `Modules/FileTray/**`, `Modules/Notifications/**`, `Shell/**`, `Core/**` |

**Lưu ý kiểm thử mỗi phiên:**
- `dotnet build MyIsland.sln` và `dotnet build src/MyIsland/MyIsland.csproj -c Release -warnaserror`.
- Chạy `tests/MyIsland.RemoteTests`, `tests/MyIsland.PhoneShareTests`, `tests/MyIsland.OnboardingTests`, `tests/MyIsland.WindowsTests`.
- Khi sửa UI (`RemoteTab`, `RemoteSettingsSection`, segments), chạy `MyIsland.exe --snapshot <dir>`, kiểm tra `snapshot.txt` kết thúc bằng `done`, chạy `node scripts/check-snapshots.mjs <dir>` và xem PNG.
- Đo lại CPU idle và RAM (`--measure <dir>`) đảm bảo `<= 0.1%` và `< 80 MB` khi Remote tắt và khi Remote đang nghe nhàn rỗi.

---

## 7. Điểm chưa rõ, rủi ro & câu hỏi mở phát hiện trong codebase

### 7.1 Rủi ro ở `Modules/Agents/` (tại commit `71eb315`, đã bị xóa ở `eb22bb5`)

1. **[Chặn Phiên 3/4]** `src/MyIsland/Modules/Agents/` không còn tồn tại trong HEAD `eb22bb5` (cùng verb `agent` trong `ModuleList.Verbs`). Cần chốt: **khôi phục `Modules/Agents/` từ `71eb315`** hay xây lại phiên bản gọn hơn dành riêng cho Remote Companion?
2. **`AskUserQuestion` chưa đủ dữ liệu 2 chiều:** `AgentHook.BuildPayload` chỉ lấy `questions[0].question` làm chuỗi `message`, bỏ rơi `options`, `multiSelect` và các câu hỏi tiếp theo. `AgentDecisionReply` chỉ có `(Decision, Reason)` nên chưa trả được câu trả lời có cấu trúc.
3. **Antigravity fallback không hỗ trợ 2 chiều:** `AntigravityHooks` chưa đăng ký `PermissionRequest`; các sự kiện từ toast/DB có `CanRespond2Way = false`. Cần xác nhận có chấp nhận chỉ hiển thị trạng thái + nút Focus trên PC cho Antigravity hay sẽ nâng cấp hook.
4. **Race condition giữa PC Glance và Remote:** `AgentsModule.RespondApproval` gọi `TrySetResult` im lặng (không trả lỗi/metadata người quyết định cho caller thua). Bắt buộc chuyển sang single-winner CAS trong `ApprovalCoordinator`.
5. **ACL của named pipe `MyIsland.Agents`:** Dùng `PipeOptions.CurrentUserOnly` thay vì `PIPE_REJECT_REMOTE_CLIENTS` + protected DACL `O:{sid}D:P(A;;GA;;;{sid})` + `FIRST_PIPE_INSTANCE` như `Core/Consumers/ConsumerHost.cs` (rủi ro lệch owner SID khi chạy Elevated).
6. **Không có `CancellationToken` khi shutdown listener:** `AgentsModule.Listen` gọi `WaitForConnectionAsync()` không kèm token hủy nên luồng nghe không thoát sạch khi `Dispose()`. `ReadLineUtf8Async` đọc từng byte `new byte[1]`.
7. **`UsageReader` không giới hạn buffer dòng:** `Array.Resize(ref buf, buf.Length * 2)` có thể phình RAM lớn nếu gặp dòng JSONL khổng lồ hoặc bị lỗi; không thể tái sử dụng trực tiếp cho `TranscriptReaderService`.
8. **Không kiểm tra phạm vi `transcript_path`:** Hook gửi thẳng `transcript_path` từ agent; cần đối chiếu nằm trong root transcript hợp lệ (`~/.claude/projects/`...) trước khi đọc.
9. **Hook hardcode `Core.AppPackage.CommandPath`:** Sau này nếu chạy RemoteHost như Windows Service, hook của agent vẫn phải gọi `MyIsland.exe` ở user session (Session 1+), không được trỏ vào service binary.
10. **Docs lệch code:** `README.md`, `docs/windows/README.md`, `ARCHITECTURE.md` vẫn ghi module `Agents` và `MyIsland.Agents` dù đã bị xóa ở `eb22bb5`.

### 7.2 Rủi ro ở `Modules/FileTray/PhoneShare/` (code live ở HEAD)

1. **Chunked upload không theo dõi bitmap offset:** `PhoneShareServer.PutChunkPart` cộng dồn `st.BytesWritten += delta` (retry cùng offset sẽ làm lệch % tới 100%) và `CommitChunkUpload` chỉ kiểm tra `actualLength != st.ExpectedSize` (nguy cơ file sparse bị lỗ hổng nếu chunk đầu fail nhưng chunk cuối đã ghi). Ngoài ra `FileShare.None` làm lỗi khi gửi chunk song song.
2. **Download chưa có `ETag` / `If-Range` / `If-Match`:** Resume qua `Range` có thể ghép hỏng file nếu file gốc trên PC bị sửa giữa chừng.
3. **Tin cậy `CF-Connecting-IP` / `X-Forwarded-For` trên loopback:** `PhoneShareHttp.ResolveClientIp` tin header giả mạo từ bất kỳ tiến trình loopback nào khác (có thể né `PinRateLimiter` theo IP).
4. **`PinRateLimiter._clients` không dọn bucket cũ:** Dictionary tăng trưởng vô hạn nếu bị tấn công nhiều IP.
5. **Tunnel kết thúc TLS tại bên thứ ba + SSH không check host key:** `cloudflared` và `localhost.run` đọc được plaintext nếu không có E2EE tầng ứng dụng. `LocalhostRunTunnelProcess` dùng `-o StrictHostKeyChecking=no -o UserKnownHostsFile=NUL` dễ bị MITM.
6. **`CloudflareToolManager.DownloadAsync` không kiểm tra SHA-256 / Authenticode:** Chỉ check dung lượng `>= 1 MB`, header `MZ` và `--version` exit 0.
7. **`PhoneShareNative.OpenLanFirewallRuleAsync` ghép chuỗi `cmd.exe /c`:** Không nên mang sang `RemoteCore`; ưu tiên bind `127.0.0.1` / Tailscale hoặc dùng API/argument list an toàn.
8. **Ghép chặt với WPF & module khác:** `PhoneShareServer` gọi trực tiếp `Theme.ThemeManager.CurrentAccentHex` và `FileTrayService.Unique`; `PhoneShareService` dùng `Application.Current.Exit` và `System.Windows.Clipboard`. Không thể bóc trực tiếp sang Windows Service nếu không tách qua `RemoteCore`.
9. **Giới hạn dung lượng `QrCode.cs`:** Tối đa version 10 (213 byte, level M). Với URL tunnel dài + fragment E2EE/pairing key, cần mở rộng hoặc nén payload gọn như mục 4.2.
10. **LAN mode không bắt buộc PIN & `?k=` nằm trên query string:** `RemoteCore` phải bỏ hoàn toàn cơ chế token/secret trên URL query string (chỉ dùng `#fragment` cho pairing một lần và `Authorization: Bearer` cho API).
11. **`PhoneSharePage.cs` dùng `script-src 'unsafe-inline'`:** `MyIsland.RemoteWeb` cần tách file JS/CSS tĩnh và bỏ `'unsafe-inline'`.

### 7.3 Quyết định đã chốt cho Phiên 2

| Hạng mục | Quyết định đã chốt | Ghi chú triển khai |
| --- | --- | --- |
| **1. `Modules/Agents/`** | **Không** restore `src/MyIsland/Modules/Agents/` từ `71eb315`. Giữ nguyên hiện trạng repo (HEAD `eb22bb5` hiện không có thư mục này) và dựng adapter/contract gọn cho Remote Companion. | Phiên 2 chỉ dựng interface/contract (`IRemoteAgentBridge`, `IRemoteTranscriptSource`, `IRemoteSessionRunner`). Phiên 3/4 gắn adapter gọn bên `Modules/Remote/` mà không khôi phục 4.520 dòng cũ. |
| **2. Kênh mạng & E2EE** | Ưu tiên **Tailscale** trước (bind `127.0.0.1` + IP Tailscale cấu hình tay). **Chưa bắt buộc** Cloudflare Quick Tunnel + E2EE ngay ở Phiên 2. | Giữ nguyên khung mở rộng E2EE trong spec v1 (`X-MyIsland-E2EE`, `e2ee_required`, envelope JSON/WS, trường `server_pubkey`/`device_pubkey` trong pairing) để bật sau không phá contract. |
| **3. Auth/Pairing & RemoteHost** | QR ghép cặp 1 lần cấp token (lưu hash phía server, secret/pepper qua Windows Credential Manager / `PasswordVault` hoặc DPAPI, có revoke + rate limit kèm dọn bucket hết hạn). | Chạy in-process trong Phiên 2-4; giữ ranh giới interface để tách Windows Service / headless `RemoteHost` ở Phiên 5. |
| **4. Đóng gói `MyIsland.RemoteWeb`** | Nhúng nén `MyIsland.RemoteWeb` vào Embedded Resource của `MyIsland.RemoteCore` để giữ nguyên single-exe `MyIsland.exe`. | Hỗ trợ đường override thư mục tĩnh khi dev (ví dụ `MYISLAND_REMOTEWEB_DIR`), và bắt buộc tôn trọng `Settings.ReadOnly` / `Diagnostic` (không mở listener, không đọc/ghi Credential Manager, không spawn thread trong `--snapshot`, `--smoke-test`, `--measure`). |

### 7.4 Tham số còn lại tinh chỉnh trong Phiên 2

1. **Giới hạn mặc định cho Inbox Upload & Runner:** Đề xuất `max_file_size = 4 GB`, `chunk_size = 4 MB` (dễ resume trên mạng yếu hơn 32 MB của PhoneShare), `max_concurrent_runs = 2` (để user chỉnh trong `RemoteSettings`).
2. **Phase 5 (Lock Screen):** Khi khóa màn hình hoặc chưa đăng nhập user session, Service chỉ phục vụ **Whitelist File Pull / Inbox Upload / Wake-on-LAN**; các route cần desktop session trả `503 desktop_offline`.

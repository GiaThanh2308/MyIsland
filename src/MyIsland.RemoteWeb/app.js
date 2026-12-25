(function () {
  "use strict";

  const MIRemote = window.MIRemote;
  const SESSION_STORAGE_KEY = "myisland_remote_session_v1";
  const PREFS_STORAGE_KEY = "myisland_remote_prefs_v1";
  const QUEUE_STORAGE_KEY = "myisland_remote_queue_v1";

  // ---------- DOM Helper ----------
  function $(id) {
    return document.getElementById(id);
  }

  function clearEl(el) {
    while (el.firstChild) el.removeChild(el.firstChild);
  }

  function el(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined && text !== null) node.textContent = String(text);
    return node;
  }

  function formatBytes(bytes) {
    if (!Number.isFinite(bytes) || bytes < 0) return "n/a";
    if (bytes < 1024) return String(Math.round(bytes)) + " B";
    const units = ["KB", "MB", "GB", "TB"];
    let val = bytes / 1024;
    let idx = 0;
    while (val >= 1024 && idx < units.length - 1) {
      val /= 1024;
      idx++;
    }
    return val.toFixed(val >= 100 ? 0 : 1) + " " + units[idx];
  }

  function formatTime(iso) {
    if (!iso) return "";
    const d = new Date(iso);
    if (Number.isNaN(d.getTime())) return String(iso);
    return d.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit", second: "2-digit" });
  }

  function formatDateTime(iso) {
    if (!iso) return "";
    const d = new Date(iso);
    if (Number.isNaN(d.getTime())) return String(iso);
    return d.toLocaleString([], {
      month: "2-digit",
      day: "2-digit",
      hour: "2-digit",
      minute: "2-digit",
    });
  }

  function formatCountdown(expiresAtIso) {
    if (!expiresAtIso) return "--:--";
    const diffMs = new Date(expiresAtIso).getTime() - Date.now();
    if (!Number.isFinite(diffMs)) return "--:--";
    if (diffMs <= 0) return "00:00";
    const totalSec = Math.ceil(diffMs / 1000);
    const m = Math.floor(totalSec / 60);
    const s = totalSec % 60;
    return String(m).padStart(2, "0") + ":" + String(s).padStart(2, "0");
  }

  function loadPrefs() {
    try {
      const raw = window.localStorage.getItem(PREFS_STORAGE_KEY);
      if (raw) {
        const parsed = JSON.parse(raw);
        return {
          persistSession: Boolean(parsed.persistSession),
          requireWebAuthn: Boolean(parsed.requireWebAuthn),
          webAuthnHighOnly: parsed.webAuthnHighOnly !== false,
        };
      }
    } catch (_err) {}
    return {
      persistSession: false,
      requireWebAuthn: false,
      webAuthnHighOnly: true,
    };
  }

  function savePrefs() {
    try {
      window.localStorage.setItem(PREFS_STORAGE_KEY, JSON.stringify(state.prefs));
    } catch (_err) {}
  }

  function defaultDeviceName() {
    const ua = (navigator.userAgent || "").toLowerCase();
    if (ua.includes("ipad")) return "iPad Safari";
    if (ua.includes("iphone")) return "iPhone Safari";
    if (ua.includes("android")) return "Android";
    return navigator.platform || "Mobile Browser";
  }

  // ---------- Application State ----------
  const state = {
    activeTab: "pair",
    prefs: loadPrefs(),
    health: {
      online: false,
      desktopOnline: false,
      e2eeRequired: false,
      pairingOpen: false,
    },
    session: null, // { deviceId, pcLabel, deviceName, scopes, accessToken, accessExpiresAt, refreshToken, refreshExpiresAt, serverFingerprint }
    e2eeSession: null,
    wsState: "idle",
    wsDetail: "",
    devices: [],
    // Files
    roots: [],
    currentRoot: null,
    currentPath: "",
    entries: [],
    entriesNextCursor: null,
    inboxEnabled: true,
    downloads: new Map(), // handle -> { entry, done, total, status, error, resumed, controller }
    uploads: new Map(),   // localId -> { localId, file, uploadId, chunkSize, totalChunks, received:Set, bytesDone, status, error, savedName, controller }
    // Approvals
    approvals: [],
    approvalsUnavailable: null,
    selectedApprovalId: null,
    questionAnswers: new Map(), // requestId -> Map(questionId -> { selected:Set, other:string })
    countdownTimer: null,
    // Sessions
    sessions: [],
    sessionsNextCursor: null,
    selectedSessionId: null,
    selectedSessionMeta: null,
    transcriptItems: [],
    transcriptPrevCursor: null,
    transcriptNextCursor: null,
    transcriptError: null,
    // Projects & Chat
    projects: [],
    chatSessions: new Map(), // sessionId -> { sessionId, provider, projectId, projectAlias, title, status, messages:[], tools:Map }
    activeChatId: null,
    // Offline queue (never stores privileged allow approvals!)
    offlineQueue: [],
    // QR scanner
    qrStream: null,
    qrLoopTimer: null,
    // Toast timer
    toastTimer: null,
  };

  function persistSessionIfEnabled() {
    if (!state.prefs.persistSession || !state.session) {
      try { window.sessionStorage.removeItem(SESSION_STORAGE_KEY); } catch (_err) {}
      return;
    }
    try {
      window.sessionStorage.setItem(SESSION_STORAGE_KEY, JSON.stringify(state.session));
    } catch (_err) {}
  }

  function restoreSessionIfSaved() {
    if (!state.prefs.persistSession) return;
    try {
      const raw = window.sessionStorage.getItem(SESSION_STORAGE_KEY);
      if (!raw) return;
      const parsed = JSON.parse(raw);
      if (parsed && parsed.accessToken && parsed.deviceId) {
        state.session = parsed;
      }
    } catch (_err) {}
  }

  function persistQueue() {
    try {
      if (state.offlineQueue.length === 0) {
        window.sessionStorage.removeItem(QUEUE_STORAGE_KEY);
      } else {
        window.sessionStorage.setItem(QUEUE_STORAGE_KEY, JSON.stringify(state.offlineQueue));
      }
    } catch (_err) {}
  }

  function restoreQueue() {
    try {
      const raw = window.sessionStorage.getItem(QUEUE_STORAGE_KEY);
      if (!raw) return;
      const arr = JSON.parse(raw);
      if (Array.isArray(arr)) {
        state.offlineQueue = arr.filter(function (q) {
          return q && (q.kind === "chat_message" || q.kind === "cancel_session");
        });
      }
    } catch (_err) {}
  }

  // ---------- Toast & Network Banner ----------
  function showToast(text, kind) {
    const box = $("toast");
    if (!text) {
      box.classList.add("hidden");
      box.textContent = "";
      return;
    }
    box.textContent = text;
    box.className = "toast" + (kind === "ok" ? " ok" : kind === "err" ? " err" : "");
    if (state.toastTimer) clearTimeout(state.toastTimer);
    state.toastTimer = setTimeout(function () {
      box.classList.add("hidden");
    }, kind === "err" ? 6000 : 3500);
  }

  function updateNetworkBanner() {
    const banner = $("net-banner");
    const text = $("net-banner-text");
    if (navigator.onLine === false) {
      banner.className = "banner err";
      text.textContent = "Đang ngoại tuyến. Bật lại Wi-Fi hoặc 4G/5G để đồng bộ.";
      return;
    }
    if (state.session && state.wsState === "reconnecting") {
      banner.className = "banner";
      text.textContent = "Đang kết nối lại WebSocket... " + (state.wsDetail || "");
      return;
    }
    if (state.session && !state.health.desktopOnline) {
      banner.className = "banner";
      text.textContent = "Máy tính (PC) đang ngoại tuyến hoặc màn hình đã khóa.";
      return;
    }
    banner.classList.add("hidden");
  }

  // ---------- API & WebSocket Clients ----------
  const api = MIRemote.api.createApiClient({
    getSession: function () { return state.session; },
    setTokens: function (tokens) {
      if (!state.session) return;
      state.session.accessToken = tokens.accessToken;
      state.session.accessExpiresAt = tokens.accessExpiresAt;
      state.session.refreshToken = tokens.refreshToken;
      state.session.refreshExpiresAt = tokens.refreshExpiresAt;
      persistSessionIfEnabled();
    },
    onUnauthorized: function (msg) {
      handleSignedOut(msg || "Phiên đăng nhập đã hết hạn.");
    },
    getE2eeSession: function () { return state.e2eeSession; },
  });

  const ws = MIRemote.ws.createWsClient({
    getAccessToken: function () { return state.session ? state.session.accessToken : null; },
    getE2eeSession: function () { return state.e2eeSession; },
    onStateChange: function (next, detail) {
      state.wsState = next;
      state.wsDetail = detail || "";
      renderHeaderAndStatus();
      updateNetworkBanner();
      if (next === "connected") {
        flushOfflineQueue();
      }
    },
    onEvent: handleWsEvent,
    onSyncRequired: function (reason) {
      showToast(reason === "buffer_overflow" ? "Đang đồng bộ lại toàn bộ trạng thái..." : "Đã kết nối lại, đang đồng bộ...", "");
      syncAll();
    },
    onAuthError: async function () {
      const ok = await api.refreshTokens();
      if (ok && state.session) {
        ws.forceReconnect();
      } else {
        handleSignedOut("Phiên WebSocket bị từ chối hoặc thiết bị đã bị thu hồi.");
      }
    },
  });

  // ---------- Navigation ----------
  function switchTab(tabName) {
    const valid = ["pair", "files", "approvals", "sessions", "chat"];
    const next = valid.includes(tabName) ? tabName : "pair";
    if (next !== "pair") stopQrScanner();
    state.activeTab = next;

    document.querySelectorAll(".view").forEach(function (v) {
      v.classList.toggle("active", v.id === "view-" + next);
    });
    document.querySelectorAll("[data-tab]").forEach(function (btn) {
      const active = btn.getAttribute("data-tab") === next;
      btn.classList.toggle("active", active);
      btn.setAttribute("aria-selected", active ? "true" : "false");
    });

    if (state.session) {
      if (next === "files" && state.roots.length === 0) loadRoots();
      if (next === "approvals") loadApprovals();
      if (next === "sessions" && state.sessions.length === 0) loadSessions(true);
      if (next === "chat" && state.projects.length === 0) loadProjects();
    }
  }

  // ---------- Header & Connection Status ----------
  function wsLabel(wsState) {
    switch (wsState) {
      case "connected": return "Realtime OK";
      case "connecting": return "Đang kết nối...";
      case "reconnecting": return "Đang thử lại...";
      case "offline": return "Ngoại tuyến";
      default: return "Chưa mở";
    }
  }

  function renderHeaderAndStatus() {
    const paired = Boolean(state.session);
    const pcName = paired ? (state.session.pcLabel || "PC") : "Chưa ghép nối";
    $("pc-subtitle").textContent = pcName;
    $("rail-pc-label").textContent = pcName;
    $("pair-pc-name").textContent = paired ? pcName : "Ghép nối PC";
    $("info-pc-label").textContent = paired ? pcName : "Chưa kết nối";
    $("info-ws-state").textContent = wsLabel(state.wsState);
    $("rail-ws-text").textContent = "WS: " + wsLabel(state.wsState);

    const seq = ws.getLastSeq();
    $("info-ws-seq").textContent = seq === null ? "-" : String(seq);

    const e2eeText = state.e2eeSession && state.e2eeSession.enabled
      ? "AES-256-GCM bật"
      : (state.health.e2eeRequired ? "Cần bật E2EE" : "Trực tiếp / Tailscale");
    $("info-e2ee-state").textContent = e2eeText;
    $("rail-e2ee-text").textContent = "E2EE: " + e2eeText;

    const fp = state.session && state.session.serverFingerprint
      ? state.session.serverFingerprint
      : (state.e2eeSession && state.e2eeSession.fingerprint ? state.e2eeSession.fingerprint : "");
    $("fingerprint-box").classList.toggle("hidden", !fp);
    $("info-fingerprint").textContent = fp;

    const badge = $("conn-badge");
    const railDot = $("rail-status-dot");
    const railText = $("rail-status-text");
    const deskPill = $("pair-desktop-pill");

    if (navigator.onLine === false) {
      badge.textContent = "Ngoại tuyến";
      badge.className = "badge err";
      railDot.className = "status-dot err";
      railText.textContent = "Ngoại tuyến";
      deskPill.textContent = "Mất mạng";
      deskPill.className = "chip err";
    } else if (paired && state.wsState === "connected" && state.health.desktopOnline) {
      badge.textContent = "Đã kết nối";
      badge.className = "badge ok";
      railDot.className = "status-dot ok";
      railText.textContent = "Đã kết nối";
      deskPill.textContent = "PC Online";
      deskPill.className = "chip ok";
    } else if (paired && state.wsState === "reconnecting") {
      badge.textContent = "Đang nối lại";
      badge.className = "badge warn";
      railDot.className = "status-dot warn";
      railText.textContent = "Đang nối lại";
      deskPill.textContent = state.health.desktopOnline ? "PC Online" : "PC Offline";
      deskPill.className = state.health.desktopOnline ? "chip warn" : "chip err";
    } else if (state.health.online) {
      badge.textContent = state.health.desktopOnline ? "PC Online" : "PC Offline";
      badge.className = state.health.desktopOnline ? "badge ok" : "badge err";
      railDot.className = state.health.desktopOnline ? "status-dot ok" : "status-dot err";
      railText.textContent = state.health.desktopOnline ? "PC Online" : "PC Offline";
      deskPill.textContent = state.health.desktopOnline ? "PC Online" : "PC Offline";
      deskPill.className = state.health.desktopOnline ? "chip ok" : "chip err";
    } else {
      badge.textContent = "Mất kết nối";
      badge.className = "badge err";
      railDot.className = "status-dot err";
      railText.textContent = "Mất kết nối";
      deskPill.textContent = "Offline";
      deskPill.className = "chip err";
    }

    $("connected-actions").classList.toggle("hidden", !paired);
    if (paired) {
      $("pair-pc-meta").textContent = (state.session.deviceName || "Thiết bị này") + " · " + (state.session.scopes || []).join(", ");
    } else {
      $("pair-pc-meta").textContent = state.health.pairingOpen
        ? "PC đang mở cổng ghép cặp. Quét QR hoặc dán mã để kết nối."
        : "Quét mã QR hoặc dán liên kết từ MyIsland trên Windows.";
    }

    // Approval badges
    const count = state.approvals.length;
    ["nav-approval-badge", "bnav-approval-badge"].forEach(function (id) {
      const node = $(id);
      node.textContent = String(count);
      node.classList.toggle("hidden", count === 0);
    });

    // Offline queue badge
    const qLen = state.offlineQueue.length;
    $("queue-count").textContent = String(qLen);
    $("queue-pill").classList.toggle("hidden", qLen === 0);
  }

  // ---------- Health & Sync ----------
  async function checkHealth() {
    try {
      const data = await api.health();
      state.health.online = true;
      state.health.desktopOnline = Boolean(data.desktop_online);
      state.health.e2eeRequired = Boolean(data.e2ee_required);
      state.health.pairingOpen = Boolean(data.pairing_open);
      // Tạm khóa E2EE client-side: kết nối đang dùng mã hóa Tailscale WireGuard, server-side E2EE chưa bật.
      const e2eeToggle = $("pair-e2ee-toggle");
      if (e2eeToggle) {
        e2eeToggle.checked = false;
        e2eeToggle.disabled = true;
      }
    } catch (_err) {
      state.health.online = false;
      state.health.desktopOnline = false;
    }
    renderHeaderAndStatus();
    updateNetworkBanner();
  }

  async function syncAll() {
    await checkHealth();
    if (!state.session) return;
    await Promise.allSettled([
      loadDevices(),
      loadRoots(),
      loadApprovals(),
      loadProjects(),
      loadSessions(true),
    ]);
    await flushOfflineQueue();
  }

  // ---------- Pairing & Devices ----------
  function populatePairingForm(parsed) {
    if (!parsed) return false;
    $("pair-id-input").value = parsed.pairingId || "";
    $("pair-secret-input").value = parsed.code || "";
    $("pair-pubkey-input").value = parsed.serverPubKey || "";
    // Tạm khóa E2EE client-side: giữ false để không gửi envelope mã hóa khi server chưa bật E2EE (đang dùng Tailscale WireGuard).
    $("pair-e2ee-toggle").checked = false;
    $("pair-e2ee-toggle").disabled = true;
    showToast(
      parsed.requireE2ee
        ? "Đã nạp mã ghép cặp (E2EE tạm khóa — đang dùng bảo mật Tailscale WireGuard)."
        : "Đã nạp mã ghép cặp. Kiểm tra tên thiết bị rồi bấm Ghép nối ngay.",
      "ok"
    );
    return true;
  }

  function handleInitialHashFragment() {
    const rawHash = window.location.hash ? window.location.hash.slice(1) : "";
    if (!rawHash) return;
    // Strip secret fragment immediately so it never lingers in browser history.
    try {
      window.history.replaceState(null, "", window.location.pathname);
    } catch (_err) {}
    const parsed = MIRemote.crypto.parsePairingInput(rawHash);
    if (parsed) {
      populatePairingForm(parsed);
      switchTab("pair");
    } else if (["pair", "files", "approvals", "sessions", "chat"].includes(rawHash)) {
      switchTab(rawHash);
    }
  }

  function selectedRequestedScopes() {
    const scopes = [];
    document.querySelectorAll("#requested-scopes input[type='checkbox']:checked").forEach(function (cb) {
      scopes.push(cb.value);
    });
    return scopes.length > 0 ? scopes : null;
  }

  async function completePairing() {
    const raw = $("pair-code-raw").value.trim();
    if (raw && !$("pair-id-input").value.trim()) {
      const parsed = MIRemote.crypto.parsePairingInput(raw);
      if (parsed) populatePairingForm(parsed);
    }

    const pairingId = $("pair-id-input").value.trim();
    const code = $("pair-secret-input").value.trim();
    const serverPubKey = $("pair-pubkey-input").value.trim();
    const deviceName = $("device-name-input").value.trim() || defaultDeviceName();
    // Tạm khóa E2EE envelope: hiện bảo mật đường truyền bằng Tailscale WireGuard; chưa bật server-side E2EE.
    const wantsE2ee = false;

    if (!pairingId || !code) {
      showToast("Vui lòng quét QR hoặc nhập Pairing ID và mã một lần.", "err");
      return;
    }

    const btn = $("pair-submit-btn");
    btn.disabled = true;

    let keyPair = null;
    let devicePubKey = null;
    if (wantsE2ee || serverPubKey) {
      if (wantsE2ee && !serverPubKey) {
        showToast("Thiếu khóa công khai PC (server_pubkey) để bật E2EE.", "err");
        btn.disabled = false;
        return;
      }
      if (MIRemote.crypto.hasSubtleCrypto()) {
        try {
          const generated = await MIRemote.crypto.generateDeviceKeyPair();
          keyPair = generated.keyPair;
          devicePubKey = generated.publicKeyB64Url;
        } catch (err) {
          if (wantsE2ee) {
            showToast(err.message || "Không tạo được khóa E2EE.", "err");
            btn.disabled = false;
            return;
          }
        }
      } else if (wantsE2ee) {
        showToast("Kết nối hiện tại không hỗ trợ WebCrypto (cần HTTPS hoặc localhost) để bật E2EE.", "err");
        btn.disabled = false;
        return;
      }
    }

    try {
      const body = await api.pairComplete({
        pairing_id: pairingId,
        code,
        device_name: deviceName,
        device_pubkey: devicePubKey,
        requested_scopes: selectedRequestedScopes(),
      });

      // Establish local E2EE cipher session when keypair & server pubkey are available.
      state.e2eeSession = null;
      if (wantsE2ee && keyPair && serverPubKey) {
        try {
          state.e2eeSession = await MIRemote.crypto.createE2eeSession({
            pairingId,
            serverPubKey,
            keyPair,
          });
        } catch (e2eeErr) {
          showToast(e2eeErr.message || "Không thiết lập được phiên E2EE.", "err");
          btn.disabled = false;
          return;
        }
      }

      state.session = {
        deviceId: body.device_id,
        pcLabel: body.pc_label || "PC",
        deviceName,
        scopes: Array.isArray(body.granted_scopes) ? body.granted_scopes : [],
        accessToken: body.access_token,
        accessExpiresAt: body.access_expires_at,
        refreshToken: body.refresh_token,
        refreshExpiresAt: body.refresh_expires_at,
        serverFingerprint: body.server_pubkey_fingerprint || (state.e2eeSession ? state.e2eeSession.fingerprint : ""),
      };

      // Clear one-time secrets from DOM immediately after successful pairing.
      $("pair-code-raw").value = "";
      $("pair-id-input").value = "";
      $("pair-secret-input").value = "";
      persistSessionIfEnabled();

      ws.resetSeq();
      ws.connect();
      renderHeaderAndStatus();
      showToast("Đã ghép nối với " + state.session.pcLabel + ".", "ok");
      await syncAll();
    } catch (err) {
      showToast(err.message || "Ghép nối thất bại.", "err");
    } finally {
      btn.disabled = false;
    }
  }

  async function signOut() {
    if (state.session) {
      try {
        await api.logout();
      } catch (_err) {}
    }
    handleSignedOut("Đã đăng xuất khỏi thiết bị này.");
  }

  function handleSignedOut(reason) {
    ws.disconnect();
    state.session = null;
    state.e2eeSession = null;
    state.devices = [];
    state.roots = [];
    state.currentRoot = null;
    state.currentPath = "";
    state.entries = [];
    state.approvals = [];
    state.selectedApprovalId = null;
    state.sessions = [];
    state.selectedSessionId = null;
    state.projects = [];
    state.chatSessions.clear();
    state.activeChatId = null;
    persistSessionIfEnabled();
    stopCountdownLoop();
    renderHeaderAndStatus();
    renderDevices();
    renderRoots();
    renderEntries();
    renderApprovals();
    renderSessions();
    renderProjects();
    renderChatList();
    renderChatThread();
    if (reason) showToast(reason, "");
  }

  async function loadDevices() {
    if (!state.session) return;
    try {
      const data = await api.listDevices();
      state.devices = Array.isArray(data.devices) ? data.devices : [];
      renderDevices();
    } catch (_err) {}
  }

  function renderDevices() {
    const list = $("devices-list");
    const empty = $("devices-empty");
    clearEl(list);
    if (!state.session) {
      empty.classList.remove("hidden");
      empty.textContent = "Đăng nhập để xem danh sách thiết bị được phép.";
      return;
    }
    if (state.devices.length === 0) {
      empty.classList.remove("hidden");
      empty.textContent = "Chưa có dữ liệu thiết bị.";
      return;
    }
    empty.classList.add("hidden");
    state.devices.forEach(function (dev) {
      const isMe = state.session && dev.device_id === state.session.deviceId;
      const li = el("li", "list-item list-item-stack");
      const top = el("div", "row-between");
      const main = el("div", "item-main");
      main.appendChild(el("span", "item-name", dev.device_name + (isMe ? " (thiết bị này)" : "")));
      main.appendChild(el("span", "item-meta", "Hoạt động: " + formatDateTime(dev.last_seen_at)));
      top.appendChild(main);

      if (dev.revoked_at) {
        top.appendChild(el("span", "chip err", "Đã thu hồi"));
      } else {
        const revBtn = el("button", "btn-danger-outline btn-sm", isMe ? "Gỡ" : "Thu hồi");
        revBtn.type = "button";
        revBtn.addEventListener("click", async function () {
          try {
            await api.revokeDevice(dev.device_id);
            if (isMe) {
              handleSignedOut("Đã thu hồi thiết bị này.");
            } else {
              showToast("Đã thu hồi " + dev.device_name + ".", "ok");
              loadDevices();
            }
          } catch (err) {
            showToast(err.message || "Không thu hồi được thiết bị.", "err");
          }
        });
        top.appendChild(revBtn);
      }
      li.appendChild(top);
      li.appendChild(el("div", "muted small", "Quyền: " + (dev.scopes || []).join(", ")));
      list.appendChild(li);
    });
  }

  // ---------- QR Camera Scanner ----------
  async function startQrScanner() {
    const box = $("qr-scanner-box");
    const status = $("qr-status");
    const video = $("qr-video");
    box.classList.remove("hidden");

    if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia) {
      status.textContent = "Trình duyệt không hỗ trợ mở camera trên địa chỉ này. Hãy dán mã ghép cặp bên dưới.";
      return;
    }

    if (typeof window.BarcodeDetector !== "function") {
      status.textContent = "Safari chưa hỗ trợ BarcodeDetector. Hãy quét bằng ứng dụng Camera iPhone/iPad hoặc dán mã bên dưới.";
      return;
    }

    try {
      const stream = await navigator.mediaDevices.getUserMedia({
        video: { facingMode: "environment" },
        audio: false,
      });
      state.qrStream = stream;
      video.srcObject = stream;
      await video.play();
      status.textContent = "Đưa mã QR ghép cặp vào khung hình...";

      const detector = new window.BarcodeDetector({ formats: ["qr_code"] });
      const scan = async function () {
        if (!state.qrStream) return;
        try {
          const codes = await detector.detect(video);
          if (codes && codes.length > 0 && codes[0].rawValue) {
            const parsed = MIRemote.crypto.parsePairingInput(codes[0].rawValue);
            if (parsed) {
              populatePairingForm(parsed);
              stopQrScanner();
              return;
            }
            status.textContent = "QR không đúng định dạng MyIsland pairing.";
          }
        } catch (_err) {}
        state.qrLoopTimer = setTimeout(scan, 250);
      };
      scan();
    } catch (_err) {
      status.textContent = "Không truy cập được camera. Hãy cấp quyền hoặc dán mã thủ công.";
    }
  }

  function stopQrScanner() {
    if (state.qrLoopTimer) {
      clearTimeout(state.qrLoopTimer);
      state.qrLoopTimer = null;
    }
    if (state.qrStream) {
      state.qrStream.getTracks().forEach(function (t) { t.stop(); });
      state.qrStream = null;
    }
    const video = $("qr-video");
    if (video) video.srcObject = null;
    $("qr-scanner-box").classList.add("hidden");
  }

  // ---------- WebAuthn Preferences ----------
  async function initWebAuthnUi() {
    $("webauthn-toggle").checked = state.prefs.requireWebAuthn;
    $("webauthn-high-only").checked = state.prefs.webAuthnHighOnly;
    $("persist-session-toggle").checked = state.prefs.persistSession;

    const hint = $("webauthn-hint");
    if (!MIRemote.webauthn.isSupported()) {
      hint.textContent = "Face ID / WebAuthn cần HTTPS hoặc localhost trên Safari/Chrome.";
    } else {
      const avail = await MIRemote.webauthn.isPlatformAuthenticatorAvailable();
      const enrolled = Boolean(MIRemote.webauthn.getStoredCredentialId());
      if (avail) {
        hint.textContent = enrolled
          ? "Face ID / Touch ID đã sẵn sàng trên thiết bị này."
          : "Thiết bị hỗ trợ Face ID / Touch ID. Bấm Đăng ký để kích hoạt.";
      } else {
        hint.textContent = "Thiết bị này chưa báo có bộ xác thực sinh trắc học nền tảng.";
      }
    }
  }

  // ---------- Files (Roots, Entries, Range Resume Download, Bitmap Upload) ----------
  async function loadRoots() {
    if (!state.session) return;
    try {
      const data = await api.getFileRoots();
      state.roots = Array.isArray(data.roots) ? data.roots : [];
      state.inboxEnabled = data.inbox_enabled !== false;
      renderRoots();
    } catch (err) {
      showToast(err.message || "Không tải được danh sách thư mục.", "err");
    }
  }

  function renderRoots() {
    const list = $("roots-list");
    const empty = $("roots-empty");
    clearEl(list);
    if (!state.session) {
      empty.classList.remove("hidden");
      empty.textContent = "Ghép nối thiết bị để duyệt thư mục whitelist.";
      return;
    }
    if (state.roots.length === 0) {
      empty.classList.remove("hidden");
      empty.textContent = "Chưa có thư mục hoặc tệp ghim nào được chia sẻ.";
      return;
    }
    empty.classList.add("hidden");
    state.roots.forEach(function (root) {
      const li = el("li");
      const btn = el("button", "list-item list-item-btn" + (state.currentRoot && state.currentRoot.root_id === root.root_id ? " selected" : ""));
      btn.type = "button";
      const main = el("div", "item-main");
      main.appendChild(el("span", "item-name", root.label));
      main.appendChild(el("span", "item-meta", root.kind === "tray" ? "Tệp ghim FileTray" : "Thư mục whitelist"));
      btn.appendChild(main);
      btn.appendChild(el("span", "chip", root.count !== null && root.count !== undefined ? String(root.count) : "Mở"));
      btn.addEventListener("click", function () {
        loadEntries(root, "", null);
      });
      li.appendChild(btn);
      list.appendChild(li);
    });
    $("inbox-status-chip").textContent = state.inboxEnabled ? "Chunk 4 MB" : "Inbox đang tắt";
  }

  async function loadEntries(root, relPath, cursor) {
    if (!root) return;
    state.currentRoot = root;
    state.currentPath = relPath || "";
    $("entries-title").textContent = root.label;
    $("entries-path").textContent = state.currentPath ? "/" + state.currentPath : "/";
    $("entries-back-btn").disabled = !state.currentPath;
    renderRoots();

    try {
      const data = await api.getFileEntries(root.root_id, state.currentPath, cursor, 50);
      const items = Array.isArray(data.entries) ? data.entries : [];
      state.entries = cursor ? state.entries.concat(items) : items;
      state.entriesNextCursor = data.next_cursor || null;
      renderEntries();
    } catch (err) {
      showToast(err.message || "Không mở được thư mục.", "err");
    }
  }

  function renderEntries() {
    const list = $("entries-list");
    const empty = $("entries-empty");
    const moreBtn = $("entries-more-btn");
    clearEl(list);

    if (!state.currentRoot) {
      empty.classList.remove("hidden");
      empty.textContent = "Chưa chọn thư mục.";
      moreBtn.classList.add("hidden");
      return;
    }

    const q = ($("entries-filter").value || "").trim().toLowerCase();
    const visible = q
      ? state.entries.filter(function (e) { return (e.name || "").toLowerCase().includes(q); })
      : state.entries;

    if (visible.length === 0) {
      empty.classList.remove("hidden");
      empty.textContent = q ? "Không tìm thấy tệp khớp bộ lọc." : "Thư mục trống.";
    } else {
      empty.classList.add("hidden");
    }

    visible.forEach(function (entry) {
      const li = el("li");
      const btn = el("button", "list-item list-item-btn");
      btn.type = "button";
      const main = el("div", "item-main");
      main.appendChild(el("span", "item-name", entry.is_dir ? entry.name + "/" : entry.name));
      const metaParts = [];
      if (entry.is_dir) metaParts.push("Thư mục");
      else if (entry.missing) metaParts.push("Không còn trên PC");
      else metaParts.push(formatBytes(entry.size));
      if (entry.modified_at) metaParts.push(formatDateTime(entry.modified_at));
      main.appendChild(el("span", "item-meta", metaParts.join(" · ")));
      btn.appendChild(main);

      if (entry.is_dir) {
        btn.appendChild(el("span", "chip", "Mở"));
        btn.addEventListener("click", function () {
          const nextPath = state.currentPath ? state.currentPath + "/" + entry.name : entry.name;
          loadEntries(state.currentRoot, nextPath, null);
        });
      } else if (!entry.missing && entry.handle) {
        btn.appendChild(el("span", "chip", "Tải"));
        btn.addEventListener("click", function () {
          startDownload(entry);
        });
      } else {
        btn.disabled = true;
        btn.appendChild(el("span", "chip err", "Thiếu"));
      }
      li.appendChild(btn);
      list.appendChild(li);
    });

    moreBtn.classList.toggle("hidden", !state.entriesNextCursor);
  }

  async function startDownload(entry) {
    const existing = state.downloads.get(entry.handle);
    if (existing && existing.status === "downloading") return;

    const controller = new AbortController();
    const rec = existing || {
      entry,
      done: 0,
      total: entry.size || 0,
      status: "downloading",
      error: null,
      resumed: false,
      controller,
    };
    rec.status = "downloading";
    rec.error = null;
    rec.controller = controller;
    state.downloads.set(entry.handle, rec);
    renderDownloads();

    try {
      const blob = await api.downloadFileResumable(
        entry,
        {
          onProgress: function (done, total, resumed) {
            rec.done = done;
            rec.total = total;
            if (resumed) rec.resumed = true;
            renderDownloads();
          },
        },
        controller
      );
      rec.status = "done";
      rec.done = blob.size;
      rec.total = blob.size;
      renderDownloads();

      const url = URL.createObjectURL(blob);
      const a = document.createElement("a");
      a.href = url;
      a.download = entry.name || "download";
      document.body.appendChild(a);
      a.click();
      a.remove();
      setTimeout(function () { URL.revokeObjectURL(url); }, 1500);
      showToast("Đã tải xong " + entry.name + ".", "ok");
    } catch (err) {
      if (err && err.name === "AbortError") {
        rec.status = "paused";
        rec.error = "Đã tạm dừng. Bấm Tiếp tục để tải phần còn lại.";
      } else {
        rec.status = "error";
        rec.error = (err && err.message) || "Lỗi tải xuống khi rớt mạng.";
      }
      renderDownloads();
    }
  }

  function renderDownloads() {
    const list = $("downloads-list");
    const empty = $("downloads-empty");
    const countChip = $("dl-count-chip");
    clearEl(list);
    countChip.textContent = String(state.downloads.size);
    empty.classList.toggle("hidden", state.downloads.size > 0);

    state.downloads.forEach(function (rec, handle) {
      const pct = rec.total > 0 ? Math.min(100, Math.round((rec.done / rec.total) * 100)) : 0;
      const li = el("li", "list-item list-item-stack");
      const top = el("div", "row-between");
      const main = el("div", "item-main");
      main.appendChild(el("span", "item-name", rec.entry.name));
      main.appendChild(el("span", "item-meta", formatBytes(rec.done) + " / " + formatBytes(rec.total) + " · " + pct + "%" + (rec.resumed ? " · đã resume" : "")));
      top.appendChild(main);

      const chipClass = rec.status === "done" ? "chip ok" : rec.status === "error" ? "chip err" : rec.status === "paused" ? "chip warn" : "chip";
      const chipText = rec.status === "done" ? "Xong" : rec.status === "error" ? "Lỗi" : rec.status === "paused" ? "Tạm dừng" : "Đang tải";
      top.appendChild(el("span", chipClass, chipText));
      li.appendChild(top);

      const track = el("div", "progress-track");
      const bar = el("div", "progress-bar" + (rec.status === "done" ? " ok" : rec.status === "error" ? " err" : ""));
      bar.style.width = pct + "%";
      track.appendChild(bar);
      li.appendChild(track);

      if (rec.error) {
        li.appendChild(el("div", "muted small", rec.error));
      }

      const actions = el("div", "btn-row");
      if (rec.status === "downloading") {
        const pauseBtn = el("button", "btn-secondary btn-sm", "Tạm dừng");
        pauseBtn.type = "button";
        pauseBtn.addEventListener("click", function () {
          if (rec.controller) rec.controller.abort();
        });
        actions.appendChild(pauseBtn);
      } else if (rec.status === "paused" || rec.status === "error") {
        const resumeBtn = el("button", "btn-primary btn-sm", "Tiếp tục");
        resumeBtn.type = "button";
        resumeBtn.addEventListener("click", function () {
          startDownload(rec.entry);
        });
        actions.appendChild(resumeBtn);
      }
      if (rec.status !== "downloading") {
        const clearBtn = el("button", "btn-secondary btn-sm", "Xóa");
        clearBtn.type = "button";
        clearBtn.addEventListener("click", async function () {
          await api.discardDownloadCache(handle, rec.total);
          state.downloads.delete(handle);
          renderDownloads();
        });
        actions.appendChild(clearBtn);
      }
      if (actions.childNodes.length > 0) li.appendChild(actions);
      list.appendChild(li);
    });
  }

  function queueUploadFiles(fileList) {
    if (!state.session) {
      showToast("Vui lòng ghép nối trước khi gửi tệp.", "err");
      return;
    }
    Array.from(fileList || []).forEach(function (file) {
      const localId = MIRemote.crypto.randomId("up", 6);
      const rec = {
        localId,
        file,
        uploadId: null,
        chunkSize: MIRemote.api.DEFAULT_UPLOAD_CHUNK_SIZE,
        totalChunks: Math.max(1, Math.ceil(file.size / MIRemote.api.DEFAULT_UPLOAD_CHUNK_SIZE)),
        received: new Set(),
        bytesDone: 0,
        status: "uploading",
        error: null,
        savedName: null,
        controller: null,
      };
      state.uploads.set(localId, rec);
      runUpload(rec);
    });
    renderUploads();
  }

  async function runUpload(rec) {
    const controller = new AbortController();
    rec.controller = controller;
    rec.status = "uploading";
    rec.error = null;
    renderUploads();

    try {
      if (!rec.uploadId) {
        const created = await api.createUpload({
          name: rec.file.name,
          size: rec.file.size,
          chunkSize: rec.chunkSize,
        });
        rec.uploadId = created.upload_id;
        rec.chunkSize = created.chunk_size || rec.chunkSize;
        rec.totalChunks = Math.max(1, Math.ceil(rec.file.size / rec.chunkSize));
        rec.received = new Set(created.received_chunks || []);
      } else {
        // Sync exact server bitmap before resuming missing chunks.
        const st = await api.getUploadStatus(rec.uploadId);
        rec.received = new Set(st.received_chunks || []);
        rec.chunkSize = st.chunk_size || rec.chunkSize;
        rec.totalChunks = st.total_chunks || Math.max(1, Math.ceil(rec.file.size / rec.chunkSize));
      }

      const calcBytes = function () {
        let total = 0;
        rec.received.forEach(function (idx) {
          const start = idx * rec.chunkSize;
          const end = Math.min(rec.file.size, start + rec.chunkSize);
          total += Math.max(0, end - start);
        });
        return total;
      };
      rec.bytesDone = calcBytes();
      renderUploads();

      // Upload every missing chunk strictly by bitmap.
      for (let i = 0; i < rec.totalChunks; i++) {
        if (rec.received.has(i)) continue;
        if (controller.signal.aborted) {
          const e = new Error("Đã tạm dừng.");
          e.name = "AbortError";
          throw e;
        }
        const start = i * rec.chunkSize;
        const end = Math.min(rec.file.size, start + rec.chunkSize);
        const blob = rec.file.slice(start, end);
        await api.uploadPart(rec.uploadId, i, start, blob, controller.signal);
        rec.received.add(i);
        rec.bytesDone = calcBytes();
        renderUploads();
      }

      // Commit with automatic recovery if server reports missing_chunks (409).
      let committed;
      try {
        committed = await api.commitUpload(rec.uploadId);
      } catch (commitErr) {
        if (commitErr && commitErr.status === 409 && commitErr.details && Array.isArray(commitErr.details.missing_chunks)) {
          for (const missingIdx of commitErr.details.missing_chunks) {
            const s = missingIdx * rec.chunkSize;
            const e = Math.min(rec.file.size, s + rec.chunkSize);
            await api.uploadPart(rec.uploadId, missingIdx, s, rec.file.slice(s, e), controller.signal);
            rec.received.add(missingIdx);
          }
          rec.bytesDone = calcBytes();
          renderUploads();
          committed = await api.commitUpload(rec.uploadId);
        } else {
          throw commitErr;
        }
      }

      rec.status = "done";
      rec.bytesDone = rec.file.size;
      rec.savedName = committed.saved_name || rec.file.name;
      renderUploads();
      showToast("Đã gửi lên PC: " + rec.savedName, "ok");
    } catch (err) {
      if (err && err.name === "AbortError") {
        rec.status = "paused";
        rec.error = "Đã tạm dừng. Bấm Tiếp tục để gửi các phần còn thiếu.";
      } else {
        rec.status = "error";
        rec.error = (err && err.message) || "Mất mạng khi tải lên.";
      }
      renderUploads();
    }
  }

  function renderUploads() {
    const list = $("uploads-list");
    clearEl(list);
    state.uploads.forEach(function (rec, localId) {
      const pct = rec.file.size > 0
        ? Math.min(100, Math.round((rec.bytesDone / rec.file.size) * 100))
        : (rec.status === "done" ? 100 : 0);
      const li = el("li", "list-item list-item-stack");
      const top = el("div", "row-between");
      const main = el("div", "item-main");
      main.appendChild(el("span", "item-name", rec.savedName || rec.file.name));
      main.appendChild(el("span", "item-meta", formatBytes(rec.bytesDone) + " / " + formatBytes(rec.file.size) + " · " + pct + "% · " + rec.received.size + "/" + rec.totalChunks + " chunk"));
      top.appendChild(main);

      const chipClass = rec.status === "done" ? "chip ok" : rec.status === "error" ? "chip err" : rec.status === "paused" ? "chip warn" : "chip";
      const chipText = rec.status === "done" ? "Xong" : rec.status === "error" ? "Lỗi" : rec.status === "paused" ? "Tạm dừng" : "Đang gửi";
      top.appendChild(el("span", chipClass, chipText));
      li.appendChild(top);

      const track = el("div", "progress-track");
      const bar = el("div", "progress-bar" + (rec.status === "done" ? " ok" : rec.status === "error" ? " err" : ""));
      bar.style.width = pct + "%";
      track.appendChild(bar);
      li.appendChild(track);

      if (rec.error) {
        li.appendChild(el("div", "muted small", rec.error));
      }

      const actions = el("div", "btn-row");
      if (rec.status === "uploading") {
        const pauseBtn = el("button", "btn-secondary btn-sm", "Tạm dừng");
        pauseBtn.type = "button";
        pauseBtn.addEventListener("click", function () {
          if (rec.controller) rec.controller.abort();
        });
        actions.appendChild(pauseBtn);
      } else if (rec.status === "paused" || rec.status === "error") {
        const retryBtn = el("button", "btn-primary btn-sm", "Tiếp tục");
        retryBtn.type = "button";
        retryBtn.addEventListener("click", function () {
          runUpload(rec);
        });
        actions.appendChild(retryBtn);
      }
      if (rec.status !== "done") {
        const cancelBtn = el("button", "btn-danger-outline btn-sm", "Hủy");
        cancelBtn.type = "button";
        cancelBtn.addEventListener("click", async function () {
          if (rec.controller) rec.controller.abort();
          if (rec.uploadId) {
            try { await api.cancelUpload(rec.uploadId); } catch (_err) {}
          }
          state.uploads.delete(localId);
          renderUploads();
        });
        actions.appendChild(cancelBtn);
      } else {
        const clearBtn = el("button", "btn-secondary btn-sm", "Ẩn");
        clearBtn.type = "button";
        clearBtn.addEventListener("click", function () {
          state.uploads.delete(localId);
          renderUploads();
        });
        actions.appendChild(clearBtn);
      }
      li.appendChild(actions);
      list.appendChild(li);
    });
  }

  async function sendInboxText() {
    if (!state.session) {
      showToast("Vui lòng ghép nối trước khi gửi văn bản.", "err");
      return;
    }
    const text = $("inbox-text-input").value;
    if (!text.trim()) {
      showToast("Nhập nội dung cần gửi.", "err");
      return;
    }
    try {
      await api.sendInboxText(text, null);
      $("inbox-text-input").value = "";
      showToast("Đã gửi văn bản lên PC Inbox.", "ok");
    } catch (err) {
      showToast(err.message || "Không gửi được văn bản.", "err");
    }
  }

  // ---------- Approvals & Slide to Allow Once ----------
  async function loadApprovals() {
    if (!state.session) return;
    try {
      const data = await api.listApprovals();
      state.approvalsUnavailable = null;
      state.approvals = Array.isArray(data.approvals) ? data.approvals : [];
      if (state.selectedApprovalId && !state.approvals.some(function (a) { return a.request_id === state.selectedApprovalId; })) {
        state.selectedApprovalId = null;
      }
      if (!state.selectedApprovalId && state.approvals.length > 0) {
        state.selectedApprovalId = state.approvals[0].request_id;
      }
    } catch (err) {
      if (err && err.status === 503) {
        state.approvalsUnavailable = err.message || "Cầu nối Agent trên PC hiện chưa sẵn sàng.";
      } else if (err && err.status === 403) {
        state.approvalsUnavailable = "Thiết bị này chưa được cấp quyền agents:approve.";
      } else {
        state.approvalsUnavailable = (err && err.message) || "Không tải được danh sách phê duyệt.";
      }
    }
    syncCountdownLoop();
    renderHeaderAndStatus();
    renderApprovals();
  }

  function ensureQuestionAnswerMap(reqId) {
    if (!state.questionAnswers.has(reqId)) {
      state.questionAnswers.set(reqId, new Map());
    }
    return state.questionAnswers.get(reqId);
  }

  function syncCountdownLoop() {
    if (state.approvals.length > 0 && !state.countdownTimer) {
      state.countdownTimer = setInterval(function () {
        const active = getSelectedApproval();
        if (active) {
          $("ap-countdown").textContent = formatCountdown(active.expires_at);
        }
        document.querySelectorAll("[data-exp]").forEach(function (node) {
          node.textContent = formatCountdown(node.getAttribute("data-exp"));
        });
      }, 1000);
    } else if (state.approvals.length === 0 && state.countdownTimer) {
      stopCountdownLoop();
    }
  }

  function stopCountdownLoop() {
    if (state.countdownTimer) {
      clearInterval(state.countdownTimer);
      state.countdownTimer = null;
    }
  }

  function getSelectedApproval() {
    return state.approvals.find(function (a) { return a.request_id === state.selectedApprovalId; }) || null;
  }

  function needsWebAuthnFor(ap) {
    if (!state.prefs.requireWebAuthn) return false;
    if (!state.prefs.webAuthnHighOnly) return true;
    return ap && ap.risk_level === "high";
  }

  function renderApprovals() {
    const list = $("approvals-list");
    const empty = $("approvals-empty");
    const unavail = $("approvals-unavailable");
    const detailEmpty = $("approval-detail-empty");
    const detailCard = $("approval-detail-card");
    clearEl(list);

    if (state.approvalsUnavailable) {
      unavail.textContent = state.approvalsUnavailable;
      unavail.classList.remove("hidden");
      empty.classList.add("hidden");
    } else {
      unavail.classList.add("hidden");
      empty.classList.toggle("hidden", state.approvals.length > 0);
    }

    state.approvals.forEach(function (ap, idx) {
      const li = el("li");
      const btn = el("button", "list-item list-item-btn" + (ap.request_id === state.selectedApprovalId ? " selected" : ""));
      btn.type = "button";
      const main = el("div", "item-main");
      main.appendChild(el("span", "item-name", ap.summary || ap.tool || "Yêu cầu duyệt"));
      main.appendChild(el("span", "item-meta", (ap.agent || "agent") + " · " + (ap.project_alias || "project") + " · " + (idx + 1) + " of " + state.approvals.length));
      btn.appendChild(main);

      const right = el("div", "chip-group");
      const rChip = el("span", "chip" + (ap.risk_level === "high" ? " err" : ap.risk_level === "medium" ? " warn" : ""), ap.risk_level || "low");
      right.appendChild(rChip);
      const cd = el("span", "item-meta mono", formatCountdown(ap.expires_at));
      cd.setAttribute("data-exp", ap.expires_at || "");
      right.appendChild(cd);
      btn.appendChild(right);

      btn.addEventListener("click", function () {
        state.selectedApprovalId = ap.request_id;
        renderApprovals();
      });
      li.appendChild(btn);
      list.appendChild(li);
    });

    const active = getSelectedApproval();
    if (!active) {
      detailEmpty.classList.remove("hidden");
      detailCard.classList.add("hidden");
      return;
    }

    const pos = state.approvals.indexOf(active) + 1;
    detailEmpty.classList.add("hidden");
    detailCard.classList.remove("hidden");

    $("ap-position").textContent = String(pos) + " of " + String(state.approvals.length);
    $("ap-agent").textContent = active.agent || "agent";
    $("ap-project").textContent = active.project_alias || "project";
    const riskEl = $("ap-risk");
    riskEl.textContent = active.risk_level || "medium";
    riskEl.className = "chip" + (active.risk_level === "high" ? " err" : active.risk_level === "medium" ? " warn" : " ok");
    $("ap-countdown").textContent = formatCountdown(active.expires_at);
    $("ap-tool-label").textContent = active.kind === "ask_user_question" ? "AskUserQuestion" : ("Công cụ: " + (active.tool || "Tool"));
    $("ap-title").textContent = active.summary || active.tool || "Yêu cầu phê duyệt";
    // Full command box without truncation.
    $("ap-command").textContent = active.summary || "";

    const detailWrap = $("ap-detail-wrap");
    if (active.detail) {
      detailWrap.classList.remove("hidden");
      $("ap-detail").textContent = active.detail;
    } else {
      detailWrap.classList.add("hidden");
      $("ap-detail").textContent = "";
    }

    // AskUserQuestion renderer
    const qBox = $("ap-questions-box");
    clearEl(qBox);
    if (active.kind === "ask_user_question" && active.question && Array.isArray(active.question.items)) {
      qBox.classList.remove("hidden");
      const ansMap = ensureQuestionAnswerMap(active.request_id);
      active.question.items.forEach(function (item) {
        if (!ansMap.has(item.id)) {
          ansMap.set(item.id, { selected: new Set(), other: "" });
        }
        const entry = ansMap.get(item.id);
        const card = el("div", "question-item");
        if (item.header) card.appendChild(el("span", "chip", item.header));
        card.appendChild(el("div", "question-prompt", item.prompt || ""));

        (item.options || []).forEach(function (opt) {
          const label = el("label", "option-label");
          const input = document.createElement("input");
          input.type = item.multi_select ? "checkbox" : "radio";
          input.name = "q_" + active.request_id + "_" + item.id;
          input.value = opt.label;
          input.checked = entry.selected.has(opt.label);
          input.addEventListener("change", function () {
            if (item.multi_select) {
              if (input.checked) entry.selected.add(opt.label);
              else entry.selected.delete(opt.label);
            } else {
              entry.selected.clear();
              if (input.checked) entry.selected.add(opt.label);
            }
          });
          label.appendChild(input);
          const textWrap = el("div", "option-text");
          textWrap.appendChild(el("span", "", opt.label));
          if (opt.description) textWrap.appendChild(el("span", "option-desc", opt.description));
          label.appendChild(textWrap);
          card.appendChild(label);
        });

        if (item.allow_other) {
          const otherInput = document.createElement("input");
          otherInput.type = "text";
          otherInput.placeholder = "Câu trả lời khác...";
          otherInput.value = entry.other || "";
          otherInput.addEventListener("input", function () {
            entry.other = otherInput.value;
          });
          card.appendChild(otherInput);
        }
        qBox.appendChild(card);
      });
    } else {
      qBox.classList.add("hidden");
    }

    const can2Way = active.can_respond_2way !== false;
    $("ap-reason-wrap").classList.toggle("hidden", !can2Way);
    $("ap-actions-2way").classList.toggle("hidden", !can2Way);
    $("ap-actions-fallback").classList.toggle("hidden", can2Way);
    $("ap-webauthn-note").classList.toggle("hidden", !(can2Way && needsWebAuthnFor(active)));
    resetSlider();
  }

  function buildAskAnswers(active) {
    if (active.kind !== "ask_user_question" || !active.question || !Array.isArray(active.question.items)) {
      return null;
    }
    const ansMap = ensureQuestionAnswerMap(active.request_id);
    const out = [];
    for (const item of active.question.items) {
      const rec = ansMap.get(item.id) || { selected: new Set(), other: "" };
      const selected = Array.from(rec.selected);
      const otherText = (rec.other || "").trim() || null;
      if (selected.length === 0 && !otherText) {
        return { error: "Vui lòng chọn hoặc nhập câu trả lời cho: " + (item.header || item.prompt || item.id) };
      }
      out.push({
        question_id: item.id,
        selected_labels: selected,
        other_text: otherText,
      });
    }
    return { answers: out };
  }

  async function submitApprovalDecision(decision) {
    const active = getSelectedApproval();
    if (!active) return;

    if (navigator.onLine === false) {
      showToast("Đang ngoại tuyến. Vì lý do an toàn, quyết định phê duyệt không tự gửi ngầm.", "err");
      resetSlider();
      return;
    }

    let payload;
    if (decision === "allow" && active.kind === "ask_user_question") {
      const built = buildAskAnswers(active);
      if (built && built.error) {
        showToast(built.error, "err");
        resetSlider();
        return;
      }
      payload = {
        decision: "allow",
        answers: built ? built.answers : [],
        expected_version: active.version || 1,
      };
    } else if (decision === "allow") {
      payload = {
        decision: "allow",
        reason: null,
        expected_version: active.version || 1,
        confirm_high_risk: active.risk_level === "high",
      };
    } else if (decision === "deny") {
      const reason = ($("ap-reason-input").value || "").trim() || null;
      payload = {
        decision: "deny",
        reason,
        expected_version: active.version || 1,
      };
    } else {
      payload = {
        decision: "ask",
        reason: null,
        expected_version: active.version || 1,
      };
    }

    // Optional local Face ID / WebAuthn gate before sending allow.
    if (decision === "allow" && needsWebAuthnFor(active)) {
      try {
        await MIRemote.webauthn.verify("Duyệt lệnh: " + (active.tool || active.agent));
      } catch (bioErr) {
        showToast(bioErr.message || "Xác thực Face ID thất bại.", "err");
        resetSlider();
        return;
      }
    }

    try {
      await api.respondApproval(active.request_id, payload);
      $("ap-reason-input").value = "";
      state.approvals = state.approvals.filter(function (a) { return a.request_id !== active.request_id; });
      state.questionAnswers.delete(active.request_id);
      state.selectedApprovalId = state.approvals.length > 0 ? state.approvals[0].request_id : null;
      syncCountdownLoop();
      renderHeaderAndStatus();
      renderApprovals();
      showToast(
        decision === "allow" ? "Đã gửi Allow once." : decision === "deny" ? "Đã gửi Deny." : "Đã chuyển về màn hình PC.",
        "ok"
      );
    } catch (err) {
      resetSlider();
      if (err && err.status === 409) {
        const by = err.details && err.details.resolved_by ? err.details.resolved_by : "PC Glance";
        const res = err.details && err.details.resolution ? err.details.resolution : "đã xử lý";
        showToast("Thẻ đã được xử lý trước bởi " + by + " (" + res + ").", "");
        state.approvals = state.approvals.filter(function (a) { return a.request_id !== active.request_id; });
        state.selectedApprovalId = state.approvals.length > 0 ? state.approvals[0].request_id : null;
        renderHeaderAndStatus();
        renderApprovals();
      } else if (err && err.status === 410) {
        showToast("Yêu cầu đã hết hạn hoặc agent đã ngắt kết nối.", "err");
        state.approvals = state.approvals.filter(function (a) { return a.request_id !== active.request_id; });
        state.selectedApprovalId = state.approvals.length > 0 ? state.approvals[0].request_id : null;
        renderHeaderAndStatus();
        renderApprovals();
      } else {
        showToast((err && err.message) || "Gửi quyết định thất bại.", "err");
      }
    }
  }

  // Slide-to-allow-once controller
  const sliderState = { dragging: false, startX: 0, maxOffset: 0, current: 0 };

  function setSliderProgress(ratio) {
    const track = $("slide-allow");
    const thumb = $("slide-allow-thumb");
    const fill = $("slide-allow-fill");
    const clamped = Math.max(0, Math.min(1, ratio));
    const max = Math.max(0, track.clientWidth - thumb.offsetWidth - 8);
    sliderState.maxOffset = max;
    sliderState.current = clamped;
    const px = Math.round(clamped * max);
    thumb.style.transform = "translateX(" + px + "px)";
    fill.style.width = px + thumb.offsetWidth + 4 + "px";
    track.setAttribute("aria-valuenow", String(Math.round(clamped * 100)));
  }

  function resetSlider() {
    const track = $("slide-allow");
    track.classList.remove("confirmed");
    $("slide-allow-label").textContent = "Slide to allow once";
    sliderState.dragging = false;
    setSliderProgress(0);
  }

  function bindSlideAllow() {
    const track = $("slide-allow");
    const thumb = $("slide-allow-thumb");

    track.addEventListener("pointerdown", function (ev) {
      if (track.classList.contains("disabled")) return;
      sliderState.dragging = true;
      sliderState.startX = ev.clientX;
      sliderState.maxOffset = Math.max(0, track.clientWidth - thumb.offsetWidth - 8);
      if (track.setPointerCapture) track.setPointerCapture(ev.pointerId);
    });

    track.addEventListener("pointermove", function (ev) {
      if (!sliderState.dragging) return;
      const dx = ev.clientX - sliderState.startX;
      const ratio = sliderState.maxOffset > 0 ? dx / sliderState.maxOffset : 0;
      setSliderProgress(ratio);
    });

    function finishDrag() {
      if (!sliderState.dragging) return;
      sliderState.dragging = false;
      if (sliderState.current >= 0.9) {
        setSliderProgress(1);
        track.classList.add("confirmed");
        $("slide-allow-label").textContent = "Đang gửi...";
        submitApprovalDecision("allow");
      } else {
        resetSlider();
      }
    }

    track.addEventListener("pointerup", finishDrag);
    track.addEventListener("pointercancel", finishDrag);

    // Keyboard accessibility fallback
    track.addEventListener("keydown", function (ev) {
      if (ev.key === "Enter" || ev.key === " ") {
        ev.preventDefault();
        setSliderProgress(1);
        track.classList.add("confirmed");
        $("slide-allow-label").textContent = "Đang gửi...";
        submitApprovalDecision("allow");
      }
    });
  }

  // ---------- Sessions & Read-only Transcript ----------
  async function loadSessions(reset) {
    if (!state.session) return;
    const status = $("sess-status-filter").value;
    const provider = $("sess-provider-filter").value;
    const cursor = reset ? null : state.sessionsNextCursor;
    try {
      const data = await api.listSessions({ status, provider, cursor, limit: 20 });
      const items = Array.isArray(data.sessions) ? data.sessions : [];
      state.sessions = reset ? items : state.sessions.concat(items);
      state.sessionsNextCursor = data.next_cursor || null;
      renderSessions();
    } catch (err) {
      if (reset) {
        state.sessions = [];
        state.sessionsNextCursor = null;
        renderSessions();
      }
      showToast(err.message || "Không tải được danh sách phiên.", "err");
    }
  }

  function renderSessions() {
    const list = $("sessions-list");
    const empty = $("sessions-empty");
    const moreBtn = $("sessions-more-btn");
    clearEl(list);

    if (!state.session) {
      empty.classList.remove("hidden");
      empty.textContent = "Ghép nối để xem các phiên trong dự án whitelist.";
      moreBtn.classList.add("hidden");
      return;
    }

    empty.classList.toggle("hidden", state.sessions.length > 0);
    if (state.sessions.length === 0) empty.textContent = "Không có phiên nào phù hợp bộ lọc.";

    state.sessions.forEach(function (sess) {
      const li = el("li");
      const btn = el("button", "list-item list-item-btn" + (sess.session_id === state.selectedSessionId ? " selected" : ""));
      btn.type = "button";
      const main = el("div", "item-main");
      main.appendChild(el("span", "item-name", sess.title || sess.session_id));
      main.appendChild(el("span", "item-meta", (sess.provider || "agent") + " · " + (sess.project_alias || "project") + " · " + formatDateTime(sess.updated_at)));
      btn.appendChild(main);
      const sClass = sess.status === "needs_you" ? "chip warn" : sess.status === "working" ? "chip ok" : "chip";
      btn.appendChild(el("span", sClass, sess.status || "unknown"));
      btn.addEventListener("click", function () {
        openSessionTranscript(sess);
      });
      li.appendChild(btn);
      list.appendChild(li);
    });

    moreBtn.classList.toggle("hidden", !state.sessionsNextCursor);
  }

  async function openSessionTranscript(sess) {
    state.selectedSessionId = sess.session_id;
    state.selectedSessionMeta = sess;
    state.transcriptItems = [];
    state.transcriptPrevCursor = null;
    state.transcriptNextCursor = null;
    state.transcriptError = null;
    renderSessions();
    renderTranscript();

    // Fetch latest session metadata (optional enrichment)
    try {
      const meta = await api.getSession(sess.session_id);
      if (meta) state.selectedSessionMeta = meta;
    } catch (_err) {}

    await fetchTranscriptPage(null, "backward");
  }

  async function fetchTranscriptPage(cursor, direction) {
    const sid = state.selectedSessionId;
    if (!sid) return;
    try {
      const data = await api.getTranscript(sid, { cursor, limit: 30, direction });
      const items = Array.isArray(data.items) ? data.items : [];
      if (!cursor) {
        state.transcriptItems = items;
      } else if (direction === "backward") {
        state.transcriptItems = items.concat(state.transcriptItems);
      } else {
        state.transcriptItems = state.transcriptItems.concat(items);
      }
      state.transcriptPrevCursor = data.prev_cursor || null;
      state.transcriptNextCursor = data.next_cursor || null;
      state.transcriptError = null;
    } catch (err) {
      if (err && (err.status === 404 || err.status === 503)) {
        state.transcriptError = "Endpoint transcript read-only chưa được bật trên phiên bản PC này.";
      } else {
        state.transcriptError = (err && err.message) || "Không tải được nội dung hội thoại.";
      }
    }
    renderTranscript();
  }

  function renderTranscript() {
    const meta = state.selectedSessionMeta;
    const timeline = $("tr-timeline");
    const empty = $("tr-empty");
    const usageBar = $("tr-usage-bar");
    const openChatBtn = $("tr-open-chat-btn");
    clearEl(timeline);

    if (!meta) {
      $("tr-title").textContent = "Timeline hội thoại";
      $("tr-meta").textContent = "Chỉ đọc · đã ẩn bí mật nhạy cảm";
      usageBar.classList.add("hidden");
      openChatBtn.classList.add("hidden");
      empty.classList.remove("hidden");
      empty.textContent = "Chọn một phiên bên trái để xem timeline.";
      $("tr-load-older-btn").classList.add("hidden");
      $("tr-load-newer-btn").classList.add("hidden");
      return;
    }

    $("tr-title").textContent = meta.title || meta.session_id;
    $("tr-meta").textContent = (meta.provider || "agent") + " · " + (meta.project_alias || "project") + " · " + (meta.status || "");
    openChatBtn.classList.toggle("hidden", !meta.can_continue);

    if (meta.usage) {
      usageBar.classList.remove("hidden");
      if (meta.usage.status === "ok") {
        $("tr-tokens").textContent = meta.usage.tokens !== null && meta.usage.tokens !== undefined
          ? meta.usage.tokens.toLocaleString()
          : "Không khả dụng";
        $("tr-cost").textContent = meta.usage.estimated_usd !== null && meta.usage.estimated_usd !== undefined
          ? "$" + Number(meta.usage.estimated_usd).toFixed(3)
          : "Không khả dụng";
      } else {
        $("tr-tokens").textContent = meta.usage.status === "pending" ? "Đang cập nhật" : "Không khả dụng";
        $("tr-cost").textContent = "Không khả dụng";
      }
    } else {
      usageBar.classList.add("hidden");
    }

    if (state.transcriptError) {
      empty.classList.remove("hidden");
      empty.textContent = state.transcriptError;
    } else if (state.transcriptItems.length === 0) {
      empty.classList.remove("hidden");
      empty.textContent = "Chưa có dòng hội thoại nào.";
    } else {
      empty.classList.add("hidden");
    }

    state.transcriptItems.forEach(function (item) {
      const box = el("div", "tl-item role-" + (item.role || "system") + " kind-" + (item.kind || "text"));
      const head = el("div", "row-between");
      const label = item.kind === "tool_use"
        ? "Tool: " + (item.tool || "tool")
        : (item.role || "system");
      head.appendChild(el("span", "chip", label));
      const right = el("span", "muted small mono", formatTime(item.ts) + (item.truncated ? " · đã cắt bớt" : ""));
      head.appendChild(right);
      box.appendChild(head);
      box.appendChild(el("pre", "tl-text", item.text || item.summary || ""));
      timeline.appendChild(box);
    });

    $("tr-load-older-btn").classList.toggle("hidden", !state.transcriptPrevCursor);
    $("tr-load-newer-btn").classList.toggle("hidden", !state.transcriptNextCursor);
  }

  // ---------- Projects & Start/Chat ----------
  async function loadProjects() {
    if (!state.session) return;
    try {
      const data = await api.listProjects();
      state.projects = Array.isArray(data.projects) ? data.projects : [];
      renderProjects();
    } catch (err) {
      state.projects = [];
      renderProjects();
      showToast(err.message || "Không tải được danh sách dự án whitelist.", "err");
    }
  }

  function renderProjects() {
    const sel = $("chat-project-select");
    const empty = $("projects-empty");
    const prev = sel.value;
    clearEl(sel);

    if (state.projects.length === 0) {
      empty.classList.remove("hidden");
      const opt = el("option", "", "Chưa có dự án whitelist");
      opt.value = "";
      sel.appendChild(opt);
      return;
    }
    empty.classList.add("hidden");

    state.projects.forEach(function (prj) {
      const opt = el("option", "", prj.alias + (prj.active_runs > 0 ? " (" + prj.active_runs + " đang chạy)" : ""));
      opt.value = prj.project_id;
      sel.appendChild(opt);
    });
    if (prev && state.projects.some(function (p) { return p.project_id === prev; })) {
      sel.value = prev;
    }
    syncProvidersForSelectedProject();
  }

  function syncProvidersForSelectedProject() {
    const prjId = $("chat-project-select").value;
    const prj = state.projects.find(function (p) { return p.project_id === prjId; });
    const provSel = $("chat-provider-select");
    clearEl(provSel);
    const list = (prj && Array.isArray(prj.available_providers) && prj.available_providers.length > 0)
      ? prj.available_providers
      : ["claude", "codex"];
    list.forEach(function (p) {
      const opt = el("option", "", p);
      opt.value = p;
      provSel.appendChild(opt);
    });
  }

  function ensureChatSession(sessionInfo) {
    const sid = sessionInfo.session_id || sessionInfo.sessionId;
    if (!state.chatSessions.has(sid)) {
      state.chatSessions.set(sid, {
        sessionId: sid,
        provider: sessionInfo.provider || "claude",
        projectId: sessionInfo.project_id || "",
        projectAlias: sessionInfo.project_alias || sessionInfo.projectAlias || "",
        title: sessionInfo.title || sid,
        status: sessionInfo.status || "starting",
        messages: [],
        tools: new Map(),
      });
    }
    return state.chatSessions.get(sid);
  }

  function selectActiveChat(sessionId) {
    if (state.activeChatId && state.activeChatId !== sessionId) {
      ws.unsubscribeChat(state.activeChatId);
    }
    state.activeChatId = sessionId;
    if (sessionId) ws.subscribeChat(sessionId);
    renderChatList();
    renderChatThread();
  }

  async function startNewSession() {
    if (!state.session) {
      showToast("Vui lòng ghép nối trước khi tạo phiên.", "err");
      return;
    }
    const projectId = $("chat-project-select").value;
    const provider = $("chat-provider-select").value;
    const permissionMode = $("chat-mode-select").value === "plan" ? "plan" : "ask";
    const model = ($("chat-model-input").value || "").trim() || null;
    const prompt = ($("chat-start-prompt").value || "").trim();

    if (!projectId) {
      showToast("Chọn một dự án trong danh sách whitelist.", "err");
      return;
    }
    if (!prompt) {
      showToast("Nhập prompt khởi đầu.", "err");
      return;
    }

    const btn = $("chat-start-btn");
    btn.disabled = true;
    try {
      const resp = await api.startSession({
        projectId,
        provider,
        prompt,
        model,
        permissionMode,
      });
      const prj = state.projects.find(function (p) { return p.project_id === projectId; });
      const chat = ensureChatSession({
        session_id: resp.session_id,
        provider,
        project_id: projectId,
        project_alias: prj ? prj.alias : projectId,
        title: prompt.slice(0, 60),
        status: resp.status || "starting",
      });
      chat.messages.push({
        id: MIRemote.crypto.randomId("u", 4),
        role: "user",
        text: prompt,
        status: "sent",
      });
      $("chat-start-prompt").value = "";
      selectActiveChat(chat.sessionId);
      showToast("Đã khởi chạy phiên " + chat.sessionId + ".", "ok");
    } catch (err) {
      showToast(err.message || "Không khởi chạy được phiên.", "err");
    } finally {
      btn.disabled = false;
    }
  }

  async function sendChatMessage() {
    const sid = state.activeChatId;
    if (!sid) return;
    const text = ($("chat-input").value || "").trim();
    if (!text) return;
    const clientMessageId = MIRemote.crypto.randomId("cm", 8);
    const chat = state.chatSessions.get(sid);
    if (!chat) return;

    const msgObj = {
      id: clientMessageId,
      role: "user",
      text,
      status: "sending",
    };
    chat.messages.push(msgObj);
    $("chat-input").value = "";
    renderChatThread();

    try {
      await api.sendSessionMessage(sid, text, clientMessageId);
      msgObj.status = "sent";
      renderChatThread();
    } catch (err) {
      if (err && err.status === 0) {
        msgObj.status = "queued";
        enqueueOfflineAction({
          id: clientMessageId,
          kind: "chat_message",
          sessionId: sid,
          text,
          clientMessageId,
          createdAt: new Date().toISOString(),
        });
        showToast("Mất mạng. Tin nhắn đã lưu vào hàng đợi và sẽ tự gửi khi kết nối lại.", "");
      } else {
        msgObj.status = "error";
        showToast((err && err.message) || "Không gửi được tin nhắn.", "err");
      }
      renderChatThread();
    }
  }

  async function stopActiveChat() {
    const sid = state.activeChatId;
    if (!sid) return;
    try {
      const resp = await api.cancelSession(sid);
      const chat = state.chatSessions.get(sid);
      if (chat) chat.status = resp.status || "cancelling";
      renderChatThread();
      showToast("Đã gửi yêu cầu dừng phiên.", "ok");
    } catch (err) {
      if (err && err.status === 0) {
        enqueueOfflineAction({
          id: MIRemote.crypto.randomId("oc", 6),
          kind: "cancel_session",
          sessionId: sid,
          createdAt: new Date().toISOString(),
        });
        showToast("Đang ngoại tuyến. Lệnh dừng sẽ được gửi ngay khi kết nối lại.", "");
      } else {
        showToast((err && err.message) || "Không dừng được phiên.", "err");
      }
    }
  }

  function renderChatList() {
    const list = $("active-chats-list");
    const empty = $("active-chats-empty");
    clearEl(list);
    empty.classList.toggle("hidden", state.chatSessions.size > 0);

    state.chatSessions.forEach(function (chat) {
      const li = el("li");
      const btn = el("button", "list-item list-item-btn" + (chat.sessionId === state.activeChatId ? " selected" : ""));
      btn.type = "button";
      const main = el("div", "item-main");
      main.appendChild(el("span", "item-name", chat.title || chat.sessionId));
      main.appendChild(el("span", "item-meta", chat.provider + " · " + (chat.projectAlias || "project")));
      btn.appendChild(main);
      btn.appendChild(el("span", "chip" + (chat.status === "working" ? " ok" : ""), chat.status));
      btn.addEventListener("click", function () {
        selectActiveChat(chat.sessionId);
      });
      li.appendChild(btn);
      list.appendChild(li);
    });
  }

  function renderChatThread() {
    const stream = $("chat-messages");
    const toolBar = $("chat-tool-bar");
    const chat = state.activeChatId ? state.chatSessions.get(state.activeChatId) : null;
    const hasChat = Boolean(chat);

    $("chat-input").disabled = !hasChat;
    $("chat-send-btn").disabled = !hasChat;
    $("chat-stop-btn").disabled = !hasChat;

    clearEl(stream);
    clearEl(toolBar);

    if (!chat) {
      $("chat-thread-title").textContent = "Chưa chọn phiên";
      $("chat-thread-meta").textContent = "Output stream realtime qua WebSocket v1";
      stream.appendChild(el("div", "empty-state", "Tạo phiên mới hoặc mở từ tab Phiên để bắt đầu chat."));
      toolBar.classList.add("hidden");
      return;
    }

    $("chat-thread-title").textContent = chat.title || chat.sessionId;
    $("chat-thread-meta").textContent = chat.provider + " · " + (chat.projectAlias || "project") + " · " + chat.status;

    if (chat.messages.length === 0) {
      stream.appendChild(el("div", "empty-state", "Đang chờ output từ agent..."));
    } else {
      chat.messages.forEach(function (m) {
        const bubble = el("div", "chat-bubble " + m.role);
        bubble.appendChild(el("pre", "", m.text || ""));
        if (m.status === "queued" || m.status === "error" || m.truncated) {
          const tag = m.status === "queued" ? "Chờ mạng" : m.status === "error" ? "Lỗi gửi" : "Đã cắt bớt";
          bubble.appendChild(el("span", "muted small", tag));
        }
        stream.appendChild(bubble);
      });
      stream.scrollTop = stream.scrollHeight;
    }

    if (chat.tools.size > 0) {
      toolBar.classList.remove("hidden");
      chat.tools.forEach(function (t) {
        const cls = t.state === "error" ? "chip err" : t.state === "running" ? "chip warn" : "chip ok";
        toolBar.appendChild(el("span", cls, (t.tool || "tool") + ": " + (t.summary || t.state)));
      });
    } else {
      toolBar.classList.add("hidden");
    }
  }

  // ---------- Offline Queue ----------
  function enqueueOfflineAction(item) {
    // Hard safety guard: never queue allow approvals offline.
    if (!item || (item.kind !== "chat_message" && item.kind !== "cancel_session")) return;
    if (state.offlineQueue.some(function (q) { return q.id === item.id; })) return;
    state.offlineQueue.push(item);
    persistQueue();
    renderHeaderAndStatus();
    renderOfflineQueue();
  }

  let flushingQueue = false;
  async function flushOfflineQueue() {
    if (flushingQueue || !state.session || navigator.onLine === false) return;
    if (state.offlineQueue.length === 0) return;
    flushingQueue = true;
    try {
      const remaining = [];
      for (const item of state.offlineQueue) {
        try {
          if (item.kind === "chat_message") {
            await api.sendSessionMessage(item.sessionId, item.text, item.clientMessageId);
            const chat = state.chatSessions.get(item.sessionId);
            if (chat) {
              const msg = chat.messages.find(function (m) { return m.id === item.clientMessageId; });
              if (msg) msg.status = "sent";
            }
          } else if (item.kind === "cancel_session") {
            await api.cancelSession(item.sessionId);
          }
        } catch (err) {
          if (err && err.status === 0) {
            remaining.push(item);
          }
        }
      }
      state.offlineQueue = remaining;
      persistQueue();
      renderHeaderAndStatus();
      renderOfflineQueue();
      renderChatThread();
    } finally {
      flushingQueue = false;
    }
  }

  function renderOfflineQueue() {
    const list = $("queue-list");
    const empty = $("queue-empty");
    clearEl(list);
    empty.classList.toggle("hidden", state.offlineQueue.length > 0);
    state.offlineQueue.forEach(function (item) {
      const li = el("li", "list-item");
      const main = el("div", "item-main");
      main.appendChild(el("span", "item-name", item.kind === "chat_message" ? ("Chat: " + item.text) : ("Dừng phiên: " + item.sessionId)));
      main.appendChild(el("span", "item-meta", formatTime(item.createdAt)));
      li.appendChild(main);
      const rmBtn = el("button", "btn-secondary btn-sm", "Bỏ");
      rmBtn.type = "button";
      rmBtn.addEventListener("click", function () {
        state.offlineQueue = state.offlineQueue.filter(function (q) { return q.id !== item.id; });
        persistQueue();
        renderHeaderAndStatus();
        renderOfflineQueue();
      });
      li.appendChild(rmBtn);
      list.appendChild(li);
    });
  }

  // ---------- Realtime WebSocket Events ----------
  function handleWsEvent(msg) {
    const p = msg.payload || {};
    switch (msg.type) {
      case "auth.ok":
        state.health.desktopOnline = p.desktop_online !== false;
        renderHeaderAndStatus();
        break;

      case "desktop.status":
        state.health.desktopOnline = Boolean(p.desktop_online);
        renderHeaderAndStatus();
        updateNetworkBanner();
        break;

      case "approval.created":
        if (p.request_id && !state.approvals.some(function (a) { return a.request_id === p.request_id; })) {
          state.approvals.push(p);
          if (!state.selectedApprovalId) state.selectedApprovalId = p.request_id;
          syncCountdownLoop();
          renderHeaderAndStatus();
          renderApprovals();
          showToast("Có yêu cầu phê duyệt mới: " + (p.tool || p.agent || "agent"), "");
        }
        break;

      case "approval.updated":
        state.approvals = state.approvals.map(function (a) {
          return a.request_id === p.request_id ? Object.assign({}, a, p) : a;
        });
        renderApprovals();
        break;

      case "approval.resolved":
        if (p.request_id) {
          const hadIt = state.approvals.some(function (a) { return a.request_id === p.request_id; });
          state.approvals = state.approvals.filter(function (a) { return a.request_id !== p.request_id; });
          state.questionAnswers.delete(p.request_id);
          if (state.selectedApprovalId === p.request_id) {
            state.selectedApprovalId = state.approvals.length > 0 ? state.approvals[0].request_id : null;
          }
          syncCountdownLoop();
          renderHeaderAndStatus();
          renderApprovals();
          if (hadIt) {
            showToast("Thẻ đã xử lý (" + (p.resolved_by || "PC") + " · " + (p.resolution || "done") + ").", "");
          }
        }
        break;

      case "file.transfer":
        if (p.name && p.state === "done") {
          showToast("Hoàn tất truyền tệp: " + p.name, "ok");
        }
        break;

      case "session.status":
        if (p.session_id) {
          const chat = state.chatSessions.get(p.session_id);
          if (chat) {
            chat.status = p.status || chat.status;
            if (p.title) chat.title = p.title;
            renderChatList();
            if (state.activeChatId === p.session_id) renderChatThread();
          }
          const idx = state.sessions.findIndex(function (s) { return s.session_id === p.session_id; });
          if (idx >= 0) {
            state.sessions[idx] = Object.assign({}, state.sessions[idx], p);
            renderSessions();
          }
        }
        break;

      case "chat.delta":
        if (p.session_id) {
          const chat = ensureChatSession({ session_id: p.session_id, status: "working" });
          let target = chat.messages.find(function (m) { return m.id === p.message_id; });
          if (!target) {
            target = { id: p.message_id || MIRemote.crypto.randomId("a", 4), role: "assistant", text: "" };
            chat.messages.push(target);
          }
          target.text += String(p.text || "");
          renderChatList();
          if (state.activeChatId === p.session_id) renderChatThread();
        }
        break;

      case "chat.tool":
        if (p.session_id && p.tool) {
          const chat = ensureChatSession({ session_id: p.session_id, status: "working" });
          chat.tools.set(p.tool, p);
          if (state.activeChatId === p.session_id) renderChatThread();
        }
        break;

      case "chat.message.complete":
        if (p.session_id) {
          const chat = state.chatSessions.get(p.session_id);
          if (chat) {
            const target = chat.messages.find(function (m) { return m.id === p.message_id; });
            if (target && p.truncated) target.truncated = true;
            if (state.activeChatId === p.session_id) renderChatThread();
          }
        }
        break;

      case "chat.error":
        if (p.session_id) {
          const chat = ensureChatSession({ session_id: p.session_id, status: "error" });
          chat.messages.push({
            id: MIRemote.crypto.randomId("ce", 4),
            role: "error",
            text: p.message || p.code || "Lỗi phiên chat.",
          });
          renderChatList();
          if (state.activeChatId === p.session_id) renderChatThread();
        }
        break;
    }
  }

  // ---------- Service Worker ----------
  function registerServiceWorker() {
    if (!("serviceWorker" in navigator)) return;
    navigator.serviceWorker.register("/sw.js", { scope: "/" }).catch(function () {});
  }

  // ---------- Bind Events ----------
  function bindEvents() {
    document.querySelectorAll("[data-tab]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        switchTab(btn.getAttribute("data-tab"));
      });
    });

    $("queue-pill").addEventListener("click", function () {
      switchTab("pair");
    });

    $("net-retry-btn").addEventListener("click", function () {
      ws.forceReconnect();
      syncAll();
    });

    // Pairing & Devices
    $("parse-pair-btn").addEventListener("click", function () {
      const parsed = MIRemote.crypto.parsePairingInput($("pair-code-raw").value);
      if (!parsed) {
        showToast("Không đọc được mã ghép cặp. Kiểm tra định dạng v1... hoặc URL /pair#...", "err");
        return;
      }
      populatePairingForm(parsed);
    });
    $("pair-submit-btn").addEventListener("click", completePairing);
    $("scan-qr-btn").addEventListener("click", startQrScanner);
    $("qr-stop-btn").addEventListener("click", stopQrScanner);
    $("logout-btn").addEventListener("click", signOut);
    $("sync-now-btn").addEventListener("click", function () {
      ws.forceReconnect();
      syncAll();
    });
    $("refresh-devices-btn").addEventListener("click", loadDevices);
    $("flush-queue-btn").addEventListener("click", flushOfflineQueue);

    // Security prefs
    $("webauthn-toggle").addEventListener("change", function (ev) {
      state.prefs.requireWebAuthn = Boolean(ev.target.checked);
      savePrefs();
      renderApprovals();
    });
    $("webauthn-high-only").addEventListener("change", function (ev) {
      state.prefs.webAuthnHighOnly = Boolean(ev.target.checked);
      savePrefs();
      renderApprovals();
    });
    $("webauthn-enroll-btn").addEventListener("click", async function () {
      try {
        await MIRemote.webauthn.register($("device-name-input").value.trim() || defaultDeviceName());
        state.prefs.requireWebAuthn = true;
        savePrefs();
        initWebAuthnUi();
        renderApprovals();
        showToast("Đã đăng ký Face ID / WebAuthn cục bộ.", "ok");
      } catch (err) {
        showToast((err && err.message) || "Không đăng ký được Face ID / WebAuthn.", "err");
      }
    });
    $("webauthn-clear-btn").addEventListener("click", function () {
      MIRemote.webauthn.clearStoredCredential();
      initWebAuthnUi();
      showToast("Đã xóa khóa xác thực cục bộ.", "");
    });
    $("persist-session-toggle").addEventListener("change", function (ev) {
      state.prefs.persistSession = Boolean(ev.target.checked);
      savePrefs();
      persistSessionIfEnabled();
    });

    // Files
    $("refresh-roots-btn").addEventListener("click", loadRoots);
    $("entries-back-btn").addEventListener("click", function () {
      if (!state.currentRoot || !state.currentPath) return;
      const idx = state.currentPath.lastIndexOf("/");
      const parent = idx >= 0 ? state.currentPath.slice(0, idx) : "";
      loadEntries(state.currentRoot, parent, null);
    });
    $("entries-filter").addEventListener("input", renderEntries);
    $("entries-more-btn").addEventListener("click", function () {
      if (state.currentRoot && state.entriesNextCursor) {
        loadEntries(state.currentRoot, state.currentPath, state.entriesNextCursor);
      }
    });
    $("upload-file-input").addEventListener("change", function (ev) {
      if (ev.target.files && ev.target.files.length > 0) {
        queueUploadFiles(ev.target.files);
        ev.target.value = "";
      }
    });
    const dropZone = $("upload-dropzone");
    dropZone.addEventListener("dragover", function (ev) {
      ev.preventDefault();
      dropZone.classList.add("dragover");
    });
    dropZone.addEventListener("dragleave", function () {
      dropZone.classList.remove("dragover");
    });
    dropZone.addEventListener("drop", function (ev) {
      ev.preventDefault();
      dropZone.classList.remove("dragover");
      if (ev.dataTransfer && ev.dataTransfer.files) {
        queueUploadFiles(ev.dataTransfer.files);
      }
    });
    $("inbox-text-btn").addEventListener("click", sendInboxText);

    // Approvals
    $("refresh-approvals-btn").addEventListener("click", loadApprovals);
    $("ap-copy-btn").addEventListener("click", function () {
      const active = getSelectedApproval();
      if (!active) return;
      const text = active.detail ? active.summary + "\n\n" + active.detail : (active.summary || "");
      if (navigator.clipboard && navigator.clipboard.writeText) {
        navigator.clipboard.writeText(text).then(function () {
          showToast("Đã sao chép lệnh đầy đủ.", "ok");
        }).catch(function () {});
      }
    });
    $("ap-deny-btn").addEventListener("click", function () { submitApprovalDecision("deny"); });
    $("ap-ask-pc-btn").addEventListener("click", function () { submitApprovalDecision("ask"); });
    $("ap-focus-only-btn").addEventListener("click", function () { submitApprovalDecision("ask"); });
    bindSlideAllow();

    // Sessions
    $("refresh-sessions-btn").addEventListener("click", function () { loadSessions(true); });
    $("sess-status-filter").addEventListener("change", function () { loadSessions(true); });
    $("sess-provider-filter").addEventListener("change", function () { loadSessions(true); });
    $("sessions-more-btn").addEventListener("click", function () { loadSessions(false); });
    $("tr-load-older-btn").addEventListener("click", function () { fetchTranscriptPage(state.transcriptPrevCursor, "backward"); });
    $("tr-load-newer-btn").addEventListener("click", function () { fetchTranscriptPage(state.transcriptNextCursor, "forward"); });
    $("tr-open-chat-btn").addEventListener("click", function () {
      if (!state.selectedSessionMeta) return;
      const chat = ensureChatSession(state.selectedSessionMeta);
      switchTab("chat");
      selectActiveChat(chat.sessionId);
    });

    // Projects & Chat
    $("refresh-projects-btn").addEventListener("click", loadProjects);
    $("chat-project-select").addEventListener("change", syncProvidersForSelectedProject);
    $("chat-start-btn").addEventListener("click", startNewSession);
    $("chat-send-btn").addEventListener("click", sendChatMessage);
    $("chat-stop-btn").addEventListener("click", stopActiveChat);
    $("chat-input").addEventListener("keydown", function (ev) {
      if (ev.key === "Enter" && !ev.shiftKey && !ev.isComposing) {
        ev.preventDefault();
        sendChatMessage();
      }
    });

    // Lifecycle & Screen-Lock Recovery (iOS Safari)
    window.addEventListener("online", function () {
      updateNetworkBanner();
      checkHealth();
      if (state.session) {
        ws.forceReconnect();
        flushOfflineQueue();
      }
    });
    window.addEventListener("offline", function () {
      renderHeaderAndStatus();
      updateNetworkBanner();
    });
    document.addEventListener("visibilitychange", function () {
      if (document.visibilityState === "visible") {
        checkHealth();
        if (state.session && ws.getState() !== "connected") {
          ws.forceReconnect();
        }
      }
    });
    window.addEventListener("pageshow", function () {
      checkHealth();
      if (state.session && ws.getState() !== "connected") {
        ws.forceReconnect();
      }
    });
    window.addEventListener("resize", function () {
      if (!sliderState.dragging) resetSlider();
    });
  }

  // ---------- Boot ----------
  $("device-name-input").value = defaultDeviceName();
  restoreQueue();
  restoreSessionIfSaved();
  bindEvents();
  initWebAuthnUi();
  handleInitialHashFragment();
  renderHeaderAndStatus();
  renderOfflineQueue();
  renderDevices();
  renderRoots();
  renderEntries();
  renderApprovals();
  renderSessions();
  renderTranscript();
  renderProjects();
  renderChatList();
  renderChatThread();

  checkHealth().then(function () {
    if (state.session) {
      ws.connect();
      syncAll();
    }
  });
  registerServiceWorker();
})();

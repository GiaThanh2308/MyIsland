(function (root) {
  "use strict";

  const MIRemote = (root.MIRemote = root.MIRemote || {});

  const BACKOFF_MS = [1000, 2000, 4000, 8000, 15000, 30000];
  const PING_INTERVAL_MS = 20000;
  const STALE_TIMEOUT_MS = 50000;

  function buildWsUrl() {
    const proto = root.location.protocol === "https:" ? "wss:" : "ws:";
    return proto + "//" + root.location.host + "/ws/v1";
  }

  function createWsClient(options) {
    const getAccessToken = options.getAccessToken;
    const getE2eeSession = options.getE2eeSession || function () { return null; };
    const onStateChange = options.onStateChange || function () {};
    const onEvent = options.onEvent || function () {};
    const onSyncRequired = options.onSyncRequired || function () {};
    const onAuthError = options.onAuthError || function () {};
    const getSubscriptions = options.getSubscriptions || function () {
      return ["approvals", "sessions", "chat", "files"];
    };

    let socket = null;
    let shouldConnect = false;
    let attempt = 0;
    let lastSeq = null;
    let lastRxTs = 0;
    let reconnectTimer = null;
    let pingTimer = null;
    let state = "idle"; // idle | connecting | connected | reconnecting | offline | error
    let activeChatSessions = new Set();

    function setState(next, detail) {
      state = next;
      onStateChange(next, detail || "");
    }

    function clearTimers() {
      if (reconnectTimer) {
        clearTimeout(reconnectTimer);
        reconnectTimer = null;
      }
      if (pingTimer) {
        clearInterval(pingTimer);
        pingTimer = null;
      }
    }

    function scheduleReconnect(reason) {
      clearTimers();
      if (!shouldConnect) {
        setState("idle");
        return;
      }
      if (root.navigator && root.navigator.onLine === false) {
        setState("offline", "Không có kết nối mạng");
        return;
      }
      const base = BACKOFF_MS[Math.min(attempt, BACKOFF_MS.length - 1)];
      const jitter = Math.floor(Math.random() * 450);
      const delay = base + jitter;
      attempt++;
      setState("reconnecting", reason || ("Thử lại sau " + Math.round(delay / 1000) + "s"));
      reconnectTimer = setTimeout(function () {
        reconnectTimer = null;
        openSocket();
      }, delay);
    }

    async function sendFrame(obj) {
      if (!socket || socket.readyState !== WebSocket.OPEN) return false;
      try {
        const e2ee = getE2eeSession();
        if (e2ee && e2ee.enabled && obj.type !== "auth") {
          const wrapped = await e2ee.encryptJson(obj, "ws:" + (obj.type || "msg"));
          socket.send(JSON.stringify(wrapped));
        } else {
          socket.send(JSON.stringify(obj));
        }
        return true;
      } catch (_err) {
        return false;
      }
    }

    function startPingLoop() {
      if (pingTimer) clearInterval(pingTimer);
      lastRxTs = Date.now();
      pingTimer = setInterval(function () {
        if (!socket || socket.readyState !== WebSocket.OPEN) return;
        // Detect silently killed TCP socket (common on iOS Safari screen lock).
        if (Date.now() - lastRxTs > STALE_TIMEOUT_MS) {
          try { socket.close(4000, "stale_timeout"); } catch (_err) {}
          return;
        }
        sendFrame({
          v: 1,
          type: "ping",
          id: MIRemote.crypto.randomId("p", 4),
          payload: { client_ts: new Date().toISOString() },
        });
      }, PING_INTERVAL_MS);
    }

    function openSocket() {
      if (!shouldConnect) return;
      const token = getAccessToken();
      if (!token) {
        setState("idle");
        return;
      }
      if (socket && (socket.readyState === WebSocket.OPEN || socket.readyState === WebSocket.CONNECTING)) {
        return;
      }

      setState(attempt === 0 ? "connecting" : "reconnecting", "");
      let ws;
      try {
        // Spec v1: NEVER pass Bearer token in WebSocket URL query string.
        ws = new WebSocket(buildWsUrl());
      } catch (_err) {
        scheduleReconnect("Không mở được WebSocket");
        return;
      }
      socket = ws;

      ws.addEventListener("open", function () {
        if (socket !== ws) return;
        lastRxTs = Date.now();
        // First frame must be auth within 5 seconds (close code 4001 otherwise).
        const authPayload = {
          access_token: token,
          subscriptions: getSubscriptions(),
        };
        if (lastSeq !== null) authPayload.last_seq = lastSeq;
        sendFrame({
          v: 1,
          type: "auth",
          id: MIRemote.crypto.randomId("a", 4),
          payload: authPayload,
        });
      });

      ws.addEventListener("message", async function (ev) {
        if (socket !== ws) return;
        lastRxTs = Date.now();
        let msg;
        try {
          msg = JSON.parse(ev.data);
        } catch (_err) {
          return;
        }
        const e2ee = getE2eeSession();
        if (e2ee && e2ee.enabled && e2ee.isEnvelope(msg)) {
          try {
            msg = await e2ee.decryptJson(msg, "ws:event");
          } catch (_err) {
            return;
          }
        }
        if (!msg || typeof msg.type !== "string") return;

        if (typeof msg.seq === "number" && Number.isSafeInteger(msg.seq)) {
          if (lastSeq === null || msg.seq > lastSeq) lastSeq = msg.seq;
        }

        if (msg.type === "auth.ok") {
          attempt = 0;
          const p = msg.payload || {};
          if (typeof p.current_seq === "number" && (lastSeq === null || p.current_seq > lastSeq)) {
            lastSeq = p.current_seq;
          }
          setState("connected", p.desktop_online === false ? "PC offline" : "");
          startPingLoop();
          // Re-subscribe active chat threads after reconnect.
          activeChatSessions.forEach(function (sid) {
            sendFrame({
              v: 1,
              type: "chat.subscribe",
              id: MIRemote.crypto.randomId("cs", 4),
              payload: { session_id: sid },
            });
          });
          onEvent(msg);
          if (p.resumed === false) {
            onSyncRequired("buffer_overflow", p.current_seq);
          }
          return;
        }

        if (msg.type === "auth.error") {
          const code = msg.payload && msg.payload.code ? msg.payload.code : "unauthorized";
          onAuthError(code, msg.payload && msg.payload.message ? msg.payload.message : "Xác thực WebSocket thất bại.");
          return;
        }

        if (msg.type === "sync.required") {
          const p = msg.payload || {};
          onSyncRequired(p.reason || "reconnected", p.current_seq);
          return;
        }

        if (msg.type === "pong") {
          return;
        }

        onEvent(msg);
      });

      ws.addEventListener("close", function (ev) {
        if (socket !== ws) return;
        socket = null;
        clearTimers();
        if (!shouldConnect) {
          setState("idle");
          return;
        }
        if (ev.code === 4001) {
          // Wait for caller to refresh token or sign out.
          onAuthError("unauthorized", ev.reason || "Phiên WebSocket hết hạn.");
          return;
        }
        scheduleReconnect(ev.reason === "buffer_overflow" ? "Đồng bộ lại luồng..." : "");
      });

      ws.addEventListener("error", function () {
        // close event follows on browsers; keep handler to avoid unhandled noise.
      });
    }

    function connect() {
      shouldConnect = true;
      attempt = 0;
      openSocket();
    }

    function forceReconnect() {
      if (!shouldConnect) return;
      clearTimers();
      attempt = 0;
      if (socket) {
        const old = socket;
        socket = null;
        try { old.close(1000, "reconnect"); } catch (_err) {}
      }
      openSocket();
    }

    function disconnect() {
      shouldConnect = false;
      clearTimers();
      activeChatSessions.clear();
      if (socket) {
        const old = socket;
        socket = null;
        try { old.close(1000, "client_close"); } catch (_err) {}
      }
      setState("idle");
    }

    function subscribeChat(sessionId) {
      if (!sessionId) return;
      activeChatSessions.add(sessionId);
      sendFrame({
        v: 1,
        type: "chat.subscribe",
        id: MIRemote.crypto.randomId("cs", 4),
        payload: { session_id: sessionId },
      });
    }

    function unsubscribeChat(sessionId) {
      if (!sessionId) return;
      activeChatSessions.delete(sessionId);
      sendFrame({
        v: 1,
        type: "chat.unsubscribe",
        id: MIRemote.crypto.randomId("cu", 4),
        payload: { session_id: sessionId },
      });
    }

    return {
      connect,
      disconnect,
      forceReconnect,
      subscribeChat,
      unsubscribeChat,
      getState: function () { return state; },
      getLastSeq: function () { return lastSeq; },
      resetSeq: function () { lastSeq = null; },
    };
  }

  MIRemote.ws = {
    createWsClient,
    buildWsUrl,
  };
})(window);

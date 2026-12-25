(function () {
  "use strict";

  const statusBadge = document.getElementById("status-badge");
  const pairView = document.getElementById("pair-view");
  const pairHint = document.getElementById("pair-hint");
  const deviceNameInput = document.getElementById("device-name");
  const pairBtn = document.getElementById("pair-btn");
  const connectedView = document.getElementById("connected-view");
  const pcLabel = document.getElementById("pc-label");
  const deviceMeta = document.getElementById("device-meta");
  const logoutBtn = document.getElementById("logout-btn");
  const refreshRootsBtn = document.getElementById("refresh-roots-btn");
  const rootsList = document.getElementById("roots-list");
  const entriesSection = document.getElementById("entries-section");
  const entriesTitle = document.getElementById("entries-title");
  const entriesBackBtn = document.getElementById("entries-back-btn");
  const entriesList = document.getElementById("entries-list");
  const messageEl = document.getElementById("message");

  // Credentials stay strictly in memory (never stored in URL query strings or SW cache).
  let pendingPair = null;
  let session = null;
  let currentRoot = null;
  let currentPath = "";

  function showMessage(text, isError) {
    if (!text) {
      messageEl.textContent = "";
      messageEl.classList.add("hidden");
      messageEl.classList.remove("err");
      return;
    }
    messageEl.textContent = text;
    messageEl.classList.remove("hidden");
    messageEl.classList.toggle("err", Boolean(isError));
  }

  function setStatus(label, kind) {
    statusBadge.textContent = label;
    statusBadge.classList.remove("ok", "err");
    if (kind === "ok") statusBadge.classList.add("ok");
    if (kind === "err") statusBadge.classList.add("err");
  }

  function parsePairingFragment() {
    const raw = window.location.hash ? window.location.hash.slice(1) : "";
    if (!raw) return null;
    // Strip secret fragment immediately so it does not linger in browser history.
    try {
      window.history.replaceState(null, "", window.location.pathname);
    } catch (_err) {
      // ignore
    }
    const parts = raw.split(".");
    if (parts.length < 5 || parts[0] !== "v1") return null;
    if (!parts[1] || !parts[2]) return null;
    return {
      pairingId: parts[1],
      code: parts[2],
      serverPubKey: parts[3],
      requireE2ee: parts[4] === "1",
    };
  }

  function formatSize(bytes) {
    if (!Number.isFinite(bytes) || bytes < 1024) return String(bytes || 0) + " B";
    const units = ["KB", "MB", "GB"];
    let val = bytes / 1024;
    let idx = 0;
    while (val >= 1024 && idx < units.length - 1) {
      val /= 1024;
      idx++;
    }
    return val.toFixed(1) + " " + units[idx];
  }

  async function apiFetch(path, options) {
    const opts = Object.assign({ cache: "no-store" }, options || {});
    const headers = new Headers(opts.headers || {});
    if (session && session.accessToken) {
      headers.set("Authorization", "Bearer " + session.accessToken);
    }
    opts.headers = headers;
    return fetch(path, opts);
  }

  async function checkHealth() {
    try {
      const resp = await fetch("/api/v1/health", { cache: "no-store" });
      if (!resp.ok) {
        setStatus("Offline", "err");
        return;
      }
      const data = await resp.json();
      setStatus(data.desktop_online ? "Online" : "Offline", data.desktop_online ? "ok" : "err");
    } catch (_err) {
      setStatus("Offline", "err");
    }
  }

  async function completePairing() {
    if (!pendingPair) return;
    const deviceName = (deviceNameInput.value || "").trim() || "Mobile Browser";
    pairBtn.disabled = true;
    showMessage("Pairing...", false);
    try {
      const resp = await fetch("/api/v1/pair/complete", {
        method: "POST",
        cache: "no-store",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          pairing_id: pendingPair.pairingId,
          code: pendingPair.code,
          device_name: deviceName,
          device_pubkey: null,
          requested_scopes: null,
        }),
      });
      const body = await resp.json().catch(function () { return null; });
      if (!resp.ok || !body) {
        const errMsg = body && body.error && body.error.message ? body.error.message : "Pairing failed.";
        showMessage(errMsg, true);
        pairBtn.disabled = false;
        return;
      }
      pendingPair = null;
      session = {
        deviceId: body.device_id,
        pcLabel: body.pc_label,
        scopes: body.granted_scopes || [],
        accessToken: body.access_token,
        refreshToken: body.refresh_token,
      };
      pcLabel.textContent = session.pcLabel || "Connected";
      deviceMeta.textContent = deviceName + " · " + session.scopes.join(", ");
      pairView.classList.add("hidden");
      connectedView.classList.remove("hidden");
      showMessage("", false);
      await loadRoots();
    } catch (_err) {
      showMessage("Network error while pairing.", true);
      pairBtn.disabled = false;
    }
  }

  async function loadRoots() {
    rootsList.textContent = "";
    entriesSection.classList.add("hidden");
    try {
      const resp = await apiFetch("/api/v1/files/roots");
      if (!resp.ok) {
        showMessage("Could not load file roots.", true);
        return;
      }
      const data = await resp.json();
      const roots = Array.isArray(data.roots) ? data.roots : [];
      if (roots.length === 0) {
        const empty = document.createElement("li");
        empty.className = "muted";
        empty.textContent = "No shared folders available.";
        rootsList.appendChild(empty);
        return;
      }
      for (const root of roots) {
        const li = document.createElement("li");
        const btn = document.createElement("button");
        btn.type = "button";
        btn.className = "list-item";
        const nameSpan = document.createElement("span");
        nameSpan.className = "item-name";
        nameSpan.textContent = root.label;
        const metaSpan = document.createElement("span");
        metaSpan.className = "item-meta";
        metaSpan.textContent = root.kind === "tray" ? String(root.count || 0) + " pinned" : "Folder";
        btn.appendChild(nameSpan);
        btn.appendChild(metaSpan);
        btn.addEventListener("click", function () {
          loadEntries(root, "");
        });
        li.appendChild(btn);
        rootsList.appendChild(li);
      }
    } catch (_err) {
      showMessage("Failed to reach bridge.", true);
    }
  }

  async function loadEntries(root, relPath) {
    currentRoot = root;
    currentPath = relPath || "";
    entriesTitle.textContent = currentPath ? root.label + "/" + currentPath : root.label;
    entriesList.textContent = "";
    entriesSection.classList.remove("hidden");
    try {
      const q = new URLSearchParams();
      if (currentPath) q.set("path", currentPath);
      q.set("limit", "50");
      const url = "/api/v1/files/roots/" + encodeURIComponent(root.root_id) + "/entries?" + q.toString();
      const resp = await apiFetch(url);
      if (!resp.ok) {
        showMessage("Could not list folder.", true);
        return;
      }
      const data = await resp.json();
      const items = Array.isArray(data.entries) ? data.entries : [];
      if (items.length === 0) {
        const empty = document.createElement("li");
        empty.className = "muted";
        empty.textContent = "Empty.";
        entriesList.appendChild(empty);
        return;
      }
      for (const entry of items) {
        const li = document.createElement("li");
        const btn = document.createElement("button");
        btn.type = "button";
        btn.className = "list-item";
        const nameSpan = document.createElement("span");
        nameSpan.className = "item-name";
        nameSpan.textContent = entry.is_dir ? entry.name + "/" : entry.name;
        const metaSpan = document.createElement("span");
        metaSpan.className = "item-meta";
        metaSpan.textContent = entry.is_dir ? "Open" : (entry.missing ? "Missing" : formatSize(entry.size));
        btn.appendChild(nameSpan);
        btn.appendChild(metaSpan);
        if (entry.is_dir) {
          btn.addEventListener("click", function () {
            const next = currentPath ? currentPath + "/" + entry.name : entry.name;
            loadEntries(root, next);
          });
        } else if (!entry.missing && entry.handle) {
          btn.addEventListener("click", function () {
            downloadFile(entry);
          });
        } else {
          btn.disabled = true;
        }
        li.appendChild(btn);
        entriesList.appendChild(li);
      }
    } catch (_err) {
      showMessage("Failed to load entries.", true);
    }
  }

  async function downloadFile(entry) {
    try {
      const resp = await apiFetch("/api/v1/files/pull/" + encodeURIComponent(entry.handle));
      if (!resp.ok) {
        showMessage("Download failed.", true);
        return;
      }
      const blob = await resp.blob();
      const url = URL.createObjectURL(blob);
      const a = document.createElement("a");
      a.href = url;
      a.download = entry.name || "download";
      document.body.appendChild(a);
      a.click();
      a.remove();
      setTimeout(function () { URL.revokeObjectURL(url); }, 1000);
    } catch (_err) {
      showMessage("Download error.", true);
    }
  }

  async function signOut() {
    if (session) {
      try {
        await apiFetch("/api/v1/auth/logout", { method: "POST" });
      } catch (_err) {
        // ignore network errors on logout
      }
    }
    session = null;
    currentRoot = null;
    currentPath = "";
    connectedView.classList.add("hidden");
    pairView.classList.remove("hidden");
    pairHint.textContent = "Scan a new QR code from your PC Settings to reconnect.";
    pairBtn.disabled = true;
    showMessage("Signed out.", false);
  }

  function registerServiceWorker() {
    if (!("serviceWorker" in navigator)) return;
    navigator.serviceWorker.register("/sw.js", { scope: "/" }).catch(function () {
      // ignore SW registration failure on unsupported origins
    });
  }

  pairBtn.addEventListener("click", completePairing);
  logoutBtn.addEventListener("click", signOut);
  refreshRootsBtn.addEventListener("click", loadRoots);
  entriesBackBtn.addEventListener("click", function () {
    if (!currentRoot || !currentPath) {
      entriesSection.classList.add("hidden");
      return;
    }
    const idx = currentPath.lastIndexOf("/");
    const parent = idx >= 0 ? currentPath.slice(0, idx) : "";
    loadEntries(currentRoot, parent);
  });

  deviceNameInput.value = navigator.platform ? navigator.platform : "Phone";
  pendingPair = parsePairingFragment();
  if (pendingPair) {
    pairHint.textContent = pendingPair.requireE2ee
      ? "Pairing code loaded (E2EE required)."
      : "Pairing code loaded. Confirm your device name to connect.";
    pairBtn.disabled = false;
  }

  checkHealth();
  registerServiceWorker();
})();

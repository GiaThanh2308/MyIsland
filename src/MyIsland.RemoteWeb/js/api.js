(function (root) {
  "use strict";

  const MIRemote = (root.MIRemote = root.MIRemote || {});

  const DEFAULT_UPLOAD_CHUNK_SIZE = 4 * 1024 * 1024; // 4 MB (spec v1 §7.4)
  const DEFAULT_DOWNLOAD_CHUNK_SIZE = 1024 * 1024;   // 1 MB per HTTP Range request for fast 4G resume
  const TRANSFER_DB_NAME = "myisland-remote-transfers-v1";
  const TRANSFER_STORE = "download_chunks";
  const META_STORE = "download_meta";

  function parseErrorBody(body, status) {
    if (body && body.error && typeof body.error === "object") {
      return {
        status,
        code: body.error.code || "error",
        message: body.error.message || ("HTTP " + status),
        retryAfterSeconds: body.error.retry_after_seconds || null,
        details: body.error.details || {},
      };
    }
    return {
      status,
      code: status === 0 ? "network_error" : "http_" + status,
      message: status === 0 ? "Mất kết nối mạng." : ("Lỗi máy chủ (HTTP " + status + ")."),
      retryAfterSeconds: null,
      details: {},
    };
  }

  // ---------- IndexedDB chunk cache for Range-resumable downloads ----------
  let dbPromise = null;

  function openTransferDb() {
    if (!root.indexedDB) return Promise.resolve(null);
    if (dbPromise) return dbPromise;
    dbPromise = new Promise(function (resolve) {
      try {
        const req = root.indexedDB.open(TRANSFER_DB_NAME, 1);
        req.onupgradeneeded = function () {
          const db = req.result;
          if (!db.objectStoreNames.contains(TRANSFER_STORE)) {
            db.createObjectStore(TRANSFER_STORE);
          }
          if (!db.objectStoreNames.contains(META_STORE)) {
            db.createObjectStore(META_STORE);
          }
        };
        req.onsuccess = function () { resolve(req.result); };
        req.onerror = function () { resolve(null); };
      } catch (_err) {
        resolve(null);
      }
    });
    return dbPromise;
  }

  async function idbPut(storeName, key, value) {
    const db = await openTransferDb();
    if (!db) return false;
    return new Promise(function (resolve) {
      try {
        const tx = db.transaction(storeName, "readwrite");
        tx.objectStore(storeName).put(value, key);
        tx.oncomplete = function () { resolve(true); };
        tx.onerror = function () { resolve(false); };
      } catch (_err) {
        resolve(false);
      }
    });
  }

  async function idbGet(storeName, key) {
    const db = await openTransferDb();
    if (!db) return null;
    return new Promise(function (resolve) {
      try {
        const tx = db.transaction(storeName, "readonly");
        const req = tx.objectStore(storeName).get(key);
        req.onsuccess = function () { resolve(req.result || null); };
        req.onerror = function () { resolve(null); };
      } catch (_err) {
        resolve(null);
      }
    });
  }

  async function idbDelete(storeName, key) {
    const db = await openTransferDb();
    if (!db) return;
    return new Promise(function (resolve) {
      try {
        const tx = db.transaction(storeName, "readwrite");
        tx.objectStore(storeName).delete(key);
        tx.oncomplete = function () { resolve(); };
        tx.onerror = function () { resolve(); };
      } catch (_err) {
        resolve();
      }
    });
  }

  async function clearDownloadCache(handle, totalChunks) {
    await idbDelete(META_STORE, handle);
    for (let i = 0; i < totalChunks; i++) {
      await idbDelete(TRANSFER_STORE, handle + ":" + i);
    }
  }

  function createApiClient(options) {
    const readSession = options.getSession;
    const setTokens = options.setTokens;
    const onUnauthorized = options.onUnauthorized || function () {};
    const getE2eeSession = options.getE2eeSession || function () { return null; };

    let refreshInFlight = null;

    async function refreshTokens() {
      const s = readSession();
      if (!s || !s.deviceId || !s.refreshToken) return false;
      if (refreshInFlight) return refreshInFlight;

      refreshInFlight = (async function () {
        try {
          const resp = await fetch("/api/v1/auth/refresh", {
            method: "POST",
            cache: "no-store",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({
              device_id: s.deviceId,
              refresh_token: s.refreshToken,
            }),
          });
          if (!resp.ok) {
            onUnauthorized("Phiên đăng nhập đã hết hạn hoặc bị thu hồi.");
            return false;
          }
          const data = await resp.json();
          setTokens({
            accessToken: data.access_token,
            accessExpiresAt: data.access_expires_at,
            refreshToken: data.refresh_token,
            refreshExpiresAt: data.refresh_expires_at,
          });
          return true;
        } catch (_err) {
          return false;
        } finally {
          refreshInFlight = null;
        }
      })();

      return refreshInFlight;
    }

    async function requestRaw(path, opts, retryOn401) {
      const s = readSession();
      const fetchOpts = Object.assign({ cache: "no-store" }, opts || {});
      const headers = new Headers(fetchOpts.headers || {});
      if (s && s.accessToken) {
        headers.set("Authorization", "Bearer " + s.accessToken);
      }
      fetchOpts.headers = headers;

      let resp;
      try {
        resp = await fetch(path, fetchOpts);
      } catch (err) {
        if (err && err.name === "AbortError") throw err;
        throw parseErrorBody(null, 0);
      }

      if (resp.status === 401 && retryOn401 !== false && s && s.refreshToken) {
        const refreshed = await refreshTokens();
        if (refreshed) {
          return requestRaw(path, opts, false);
        }
      }
      return resp;
    }

    async function requestJson(path, method, payload, opts) {
      const headers = new Headers((opts && opts.headers) || {});
      const e2ee = getE2eeSession();
      let bodyToSend;
      const context = (method || "GET") + " " + path;

      if (payload !== undefined && payload !== null) {
        headers.set("Content-Type", "application/json");
        if (e2ee && e2ee.enabled) {
          headers.set("X-MyIsland-E2EE", "1");
          const envelope = await e2ee.encryptJson(payload, context);
          bodyToSend = JSON.stringify(envelope);
        } else {
          bodyToSend = JSON.stringify(payload);
        }
      } else if (e2ee && e2ee.enabled) {
        headers.set("X-MyIsland-E2EE", "1");
      }

      const resp = await requestRaw(
        path,
        Object.assign({}, opts || {}, {
          method: method || "GET",
          headers,
          body: bodyToSend,
        }),
        true
      );

      if (resp.status === 204) return null;

      let data = null;
      const ct = (resp.headers.get("content-type") || "").toLowerCase();
      if (ct.includes("application/json")) {
        data = await resp.json().catch(function () { return null; });
        if (data && e2ee && e2ee.enabled && e2ee.isEnvelope(data)) {
          data = await e2ee.decryptJson(data, context);
        }
      }

      if (!resp.ok) {
        throw parseErrorBody(data, resp.status);
      }
      return data;
    }

    // ---------- Public / Auth / Devices ----------
    async function health() {
      const resp = await fetch("/api/v1/health", { cache: "no-store" });
      if (!resp.ok) throw parseErrorBody(null, resp.status);
      return resp.json();
    }

    async function pairComplete(reqBody) {
      let resp;
      try {
        resp = await fetch("/api/v1/pair/complete", {
          method: "POST",
          cache: "no-store",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify(reqBody),
        });
      } catch (_err) {
        throw parseErrorBody(null, 0);
      }
      const data = await resp.json().catch(function () { return null; });
      if (!resp.ok || !data) throw parseErrorBody(data, resp.status);
      return data;
    }

    async function logout() {
      return requestJson("/api/v1/auth/logout", "POST");
    }

    async function listDevices() {
      return requestJson("/api/v1/devices", "GET");
    }

    async function revokeDevice(deviceId) {
      return requestJson("/api/v1/devices/" + encodeURIComponent(deviceId), "DELETE");
    }

    // ---------- Files ----------
    async function getFileRoots() {
      return requestJson("/api/v1/files/roots", "GET");
    }

    async function getFileEntries(rootId, relPath, cursor, limit) {
      const q = new URLSearchParams();
      if (relPath) q.set("path", relPath);
      if (cursor) q.set("cursor", cursor);
      q.set("limit", String(limit || 50));
      return requestJson(
        "/api/v1/files/roots/" + encodeURIComponent(rootId) + "/entries?" + q.toString(),
        "GET"
      );
    }

    async function headFile(handle, signal) {
      const resp = await requestRaw(
        "/api/v1/files/pull/" + encodeURIComponent(handle),
        { method: "HEAD", signal },
        true
      );
      if (!resp.ok) {
        throw parseErrorBody(null, resp.status);
      }
      return {
        size: Number(resp.headers.get("content-length") || "0"),
        etag: resp.headers.get("etag") || "",
        acceptRanges: (resp.headers.get("accept-ranges") || "").toLowerCase().includes("bytes"),
        contentType: resp.headers.get("content-type") || "application/octet-stream",
      };
    }

    /**
     * Downloads a file using HTTP Range requests with strong ETag / If-Range verification
     * and IndexedDB chunk persistence so drops on 4G/5G resume cleanly.
     */
    async function downloadFileResumable(entry, callbacks, controller) {
      const cb = callbacks || {};
      const handle = entry.handle;
      const signal = controller ? controller.signal : undefined;
      const chunkSize = DEFAULT_DOWNLOAD_CHUNK_SIZE;

      const meta = await headFile(handle, signal);
      const totalSize = meta.size || entry.size || 0;
      const etag = meta.etag || entry.etag || "";
      const mime = meta.contentType || entry.mime || "application/octet-stream";

      // Small files or servers without Range support: single GET stream.
      if (!meta.acceptRanges || totalSize <= chunkSize) {
        const resp = await requestRaw(
          "/api/v1/files/pull/" + encodeURIComponent(handle),
          { method: "GET", signal },
          true
        );
        if (!resp.ok) throw parseErrorBody(null, resp.status);
        const buf = new Uint8Array(await resp.arrayBuffer());
        if (cb.onProgress) cb.onProgress(buf.byteLength, buf.byteLength, false);
        return new Blob([buf], { type: mime });
      }

      const totalChunks = Math.ceil(totalSize / chunkSize);
      const savedMeta = await idbGet(META_STORE, handle);
      let completedChunks = {};
      if (savedMeta && savedMeta.etag === etag && savedMeta.size === totalSize) {
        completedChunks = savedMeta.chunks || {};
      } else {
        await clearDownloadCache(handle, (savedMeta && savedMeta.totalChunks) || 0);
        await idbPut(META_STORE, handle, {
          etag,
          size: totalSize,
          totalChunks,
          chunks: {},
          name: entry.name,
        });
      }

      let bytesDone = 0;
      const parts = new Array(totalChunks);
      for (let i = 0; i < totalChunks; i++) {
        if (completedChunks[i]) {
          const cached = await idbGet(TRANSFER_STORE, handle + ":" + i);
          if (cached && cached.byteLength > 0) {
            parts[i] = cached;
            bytesDone += cached.byteLength;
            continue;
          }
          delete completedChunks[i];
        }
      }
      if (cb.onProgress) cb.onProgress(bytesDone, totalSize, bytesDone > 0);

      for (let i = 0; i < totalChunks; i++) {
        if (parts[i]) continue;
        if (signal && signal.aborted) {
          const abortErr = new Error("Đã tạm dừng tải.");
          abortErr.name = "AbortError";
          throw abortErr;
        }
        const start = i * chunkSize;
        const end = Math.min(totalSize - 1, start + chunkSize - 1);
        const hdrs = { Range: "bytes=" + start + "-" + end };
        if (etag) hdrs["If-Range"] = etag;

        const resp = await requestRaw(
          "/api/v1/files/pull/" + encodeURIComponent(handle),
          { method: "GET", headers: hdrs, signal },
          true
        );

        if (resp.status === 412 || resp.status === 416) {
          // File changed or range invalid: wipe cached chunks so next retry starts fresh.
          await clearDownloadCache(handle, totalChunks);
          throw parseErrorBody(
            {
              error: {
                code: resp.status === 412 ? "precondition_failed" : "range_not_satisfiable",
                message: resp.status === 412
                  ? "Tệp trên PC đã thay đổi, cần tải lại từ đầu."
                  : "Phạm vi byte không khớp, cần tải lại từ đầu.",
              },
            },
            resp.status
          );
        }

        if (resp.status === 200) {
          // Server ignored Range (e.g. If-Range ETag mismatch) and sent full file.
          const full = new Uint8Array(await resp.arrayBuffer());
          await clearDownloadCache(handle, totalChunks);
          if (cb.onProgress) cb.onProgress(full.byteLength, full.byteLength, false);
          return new Blob([full], { type: mime });
        }

        if (resp.status !== 206) {
          throw parseErrorBody(null, resp.status);
        }

        const chunkData = new Uint8Array(await resp.arrayBuffer());
        parts[i] = chunkData;
        bytesDone += chunkData.byteLength;
        completedChunks[i] = true;
        await idbPut(TRANSFER_STORE, handle + ":" + i, chunkData);
        await idbPut(META_STORE, handle, {
          etag,
          size: totalSize,
          totalChunks,
          chunks: completedChunks,
          name: entry.name,
        });
        if (cb.onProgress) cb.onProgress(bytesDone, totalSize, false);
      }

      await clearDownloadCache(handle, totalChunks);
      return new Blob(parts, { type: mime });
    }

    async function discardDownloadCache(handle, size) {
      const totalChunks = Math.max(1, Math.ceil((size || DEFAULT_DOWNLOAD_CHUNK_SIZE) / DEFAULT_DOWNLOAD_CHUNK_SIZE));
      await clearDownloadCache(handle, totalChunks);
    }

    // ---------- Resumable Bitmap Inbox Upload ----------
    async function createUpload(req) {
      return requestJson("/api/v1/inbox/uploads", "POST", {
        name: req.name,
        size: req.size,
        chunk_size: req.chunkSize || DEFAULT_UPLOAD_CHUNK_SIZE,
        sha256: req.sha256 || null,
        client_upload_id: req.clientUploadId || MIRemote.crypto.randomId("cu", 8),
      });
    }

    async function getUploadStatus(uploadId) {
      return requestJson("/api/v1/inbox/uploads/" + encodeURIComponent(uploadId), "GET");
    }

    async function uploadPart(uploadId, index, offset, chunkBlob, signal) {
      const url =
        "/api/v1/inbox/uploads/" +
        encodeURIComponent(uploadId) +
        "/parts?offset=" +
        String(offset) +
        "&index=" +
        String(index);
      const resp = await requestRaw(
        url,
        {
          method: "PUT",
          headers: { "Content-Type": "application/octet-stream" },
          body: chunkBlob,
          signal,
        },
        true
      );
      const data = await resp.json().catch(function () { return null; });
      if (!resp.ok) throw parseErrorBody(data, resp.status);
      return data;
    }

    async function commitUpload(uploadId) {
      return requestJson("/api/v1/inbox/uploads/" + encodeURIComponent(uploadId) + "/commit", "POST");
    }

    async function cancelUpload(uploadId) {
      return requestJson("/api/v1/inbox/uploads/" + encodeURIComponent(uploadId), "DELETE");
    }

    async function sendInboxText(text, title) {
      return requestJson("/api/v1/inbox/text", "POST", {
        text,
        title: title || null,
      });
    }

    // ---------- Approvals ----------
    async function listApprovals() {
      return requestJson("/api/v1/approvals", "GET");
    }

    async function respondApproval(requestId, body) {
      return requestJson("/api/v1/approvals/" + encodeURIComponent(requestId) + "/respond", "POST", body);
    }

    // ---------- Sessions & Transcript ----------
    async function listSessions(params) {
      const q = new URLSearchParams();
      if (params && params.status && params.status !== "all") q.set("status", params.status);
      if (params && params.provider && params.provider !== "all") q.set("provider", params.provider);
      if (params && params.projectId) q.set("project_id", params.projectId);
      if (params && params.cursor) q.set("cursor", params.cursor);
      q.set("limit", String((params && params.limit) || 20));
      return requestJson("/api/v1/sessions?" + q.toString(), "GET");
    }

    async function getSession(sessionId) {
      return requestJson("/api/v1/sessions/" + encodeURIComponent(sessionId), "GET");
    }

    async function getTranscript(sessionId, params) {
      const q = new URLSearchParams();
      if (params && params.cursor) q.set("cursor", params.cursor);
      q.set("limit", String((params && params.limit) || 30));
      q.set("direction", (params && params.direction) || "backward");
      return requestJson(
        "/api/v1/sessions/" + encodeURIComponent(sessionId) + "/transcript?" + q.toString(),
        "GET"
      );
    }

    // ---------- Projects & Remote Chat ----------
    async function listProjects() {
      return requestJson("/api/v1/projects", "GET");
    }

    async function startSession(req) {
      return requestJson("/api/v1/sessions/start", "POST", {
        project_id: req.projectId,
        provider: req.provider,
        prompt: req.prompt,
        model: req.model || null,
        permission_mode: req.permissionMode === "plan" ? "plan" : "ask",
        client_request_id: req.clientRequestId || MIRemote.crypto.randomId("cr", 8),
      });
    }

    async function sendSessionMessage(sessionId, text, clientMessageId) {
      return requestJson("/api/v1/sessions/" + encodeURIComponent(sessionId) + "/messages", "POST", {
        text,
        client_message_id: clientMessageId || MIRemote.crypto.randomId("cm", 8),
      });
    }

    async function cancelSession(sessionId) {
      return requestJson("/api/v1/sessions/" + encodeURIComponent(sessionId) + "/cancel", "POST");
    }

    return {
      refreshTokens,
      health,
      pairComplete,
      logout,
      listDevices,
      revokeDevice,
      getFileRoots,
      getFileEntries,
      headFile,
      downloadFileResumable,
      discardDownloadCache,
      createUpload,
      getUploadStatus,
      uploadPart,
      commitUpload,
      cancelUpload,
      sendInboxText,
      listApprovals,
      respondApproval,
      listSessions,
      getSession,
      getTranscript,
      listProjects,
      startSession,
      sendSessionMessage,
      cancelSession,
    };
  }

  MIRemote.api = {
    DEFAULT_UPLOAD_CHUNK_SIZE,
    DEFAULT_DOWNLOAD_CHUNK_SIZE,
    createApiClient,
  };
})(window);

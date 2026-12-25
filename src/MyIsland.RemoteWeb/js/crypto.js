(function (root) {
  "use strict";

  const MIRemote = (root.MIRemote = root.MIRemote || {});

  const E2EE_INFO = "myisland-remote-v1";
  const DIR_C2S = new Uint8Array([0x43, 0x32, 0x53, 0x00]); // "C2S\0"
  const DIR_S2C = new Uint8Array([0x53, 0x32, 0x43, 0x00]); // "S2C\0"
  const REPLAY_WINDOW_SIZE = 64;

  function hasSubtleCrypto() {
    return Boolean(root.crypto && root.crypto.subtle && typeof root.crypto.getRandomValues === "function");
  }

  function bytesToBase64Url(bytes) {
    const view = bytes instanceof Uint8Array ? bytes : new Uint8Array(bytes);
    let binary = "";
    const chunk = 0x8000;
    for (let i = 0; i < view.length; i += chunk) {
      binary += String.fromCharCode.apply(null, view.subarray(i, i + chunk));
    }
    return btoa(binary).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
  }

  function base64UrlToBytes(input) {
    if (typeof input !== "string" || !input) return new Uint8Array(0);
    let norm = input.replace(/-/g, "+").replace(/_/g, "/");
    while (norm.length % 4 !== 0) norm += "=";
    const binary = atob(norm);
    const out = new Uint8Array(binary.length);
    for (let i = 0; i < binary.length; i++) {
      out[i] = binary.charCodeAt(i);
    }
    return out;
  }

  function randomId(prefix, byteLen) {
    const len = byteLen || 8;
    const buf = new Uint8Array(len);
    if (root.crypto && typeof root.crypto.getRandomValues === "function") {
      root.crypto.getRandomValues(buf);
    } else {
      for (let i = 0; i < len; i++) buf[i] = Math.floor(Math.random() * 256);
    }
    return (prefix ? prefix + "_" : "") + bytesToBase64Url(buf);
  }

  function utf8Encode(text) {
    return new TextEncoder().encode(String(text));
  }

  function utf8Decode(bytes) {
    return new TextDecoder("utf-8", { fatal: false }).decode(bytes);
  }

  async function sha256Hex(bytes) {
    if (!hasSubtleCrypto()) return null;
    const digest = await root.crypto.subtle.digest("SHA-256", bytes);
    const arr = new Uint8Array(digest);
    let hex = "";
    for (let i = 0; i < arr.length; i++) {
      hex += arr[i].toString(16).padStart(2, "0");
    }
    return hex;
  }

  async function sha256Fingerprint(pubKeyBase64Url) {
    if (!hasSubtleCrypto() || !pubKeyBase64Url) return null;
    try {
      const raw = base64UrlToBytes(pubKeyBase64Url);
      const digest = await root.crypto.subtle.digest("SHA-256", raw);
      const arr = new Uint8Array(digest);
      const groups = [];
      for (let i = 0; i < Math.min(arr.length, 16); i += 2) {
        groups.push(arr[i].toString(16).padStart(2, "0") + arr[i + 1].toString(16).padStart(2, "0"));
      }
      return "SHA256:" + groups.join(":");
    } catch (_err) {
      return null;
    }
  }

  function buildNonce(directionPrefix, seq) {
    const nonce = new Uint8Array(12);
    nonce.set(directionPrefix, 0);
    // Write unsigned 64-bit big-endian counter (safe integer range).
    let n = BigInt(seq);
    for (let i = 11; i >= 4; i--) {
      nonce[i] = Number(n & 0xffn);
      n >>= 8n;
    }
    return nonce;
  }

  function buildAad(kid, context, seq) {
    return utf8Encode("v1|" + kid + "|" + context + "|" + String(seq));
  }

  function createReplayWindow() {
    let highest = 0;
    const seen = new Set();
    return {
      accept(seq) {
        if (!Number.isSafeInteger(seq) || seq <= 0) return false;
        if (seq > highest) {
          highest = seq;
          seen.add(seq);
          for (const v of seen) {
            if (highest - v >= REPLAY_WINDOW_SIZE) seen.delete(v);
          }
          return true;
        }
        if (highest - seq >= REPLAY_WINDOW_SIZE) return false;
        if (seen.has(seq)) return false;
        seen.add(seq);
        return true;
      },
      reset() {
        highest = 0;
        seen.clear();
      },
    };
  }

  /**
   * Creates an E2EE session using ECDH P-256 + HKDF-SHA256 + AES-256-GCM
   * matching docs/windows/remote-companion.md §4.1 & §5.4.
   */
  async function generateDeviceKeyPair() {
    if (!hasSubtleCrypto()) {
      throw new Error("Trình duyệt không hỗ trợ WebCrypto (cần HTTPS hoặc localhost).");
    }
    const keyPair = await root.crypto.subtle.generateKey(
      { name: "ECDH", namedCurve: "P-256" },
      true,
      ["deriveBits"]
    );
    const spki = await root.crypto.subtle.exportKey("spki", keyPair.publicKey);
    return {
      keyPair,
      publicKeyB64Url: bytesToBase64Url(new Uint8Array(spki)),
    };
  }

  async function importServerPublicKey(serverPubB64Url) {
    const raw = base64UrlToBytes(serverPubB64Url);
    if (raw.length === 0) throw new Error("Khóa công khai máy chủ không hợp lệ.");
    // Support both SPKI-encoded P-256 keys (91 bytes) and uncompressed raw points (65 bytes).
    if (raw.length === 65 && raw[0] === 0x04) {
      return root.crypto.subtle.importKey(
        "raw",
        raw,
        { name: "ECDH", namedCurve: "P-256" },
        true,
        []
      );
    }
    return root.crypto.subtle.importKey(
      "spki",
      raw,
      { name: "ECDH", namedCurve: "P-256" },
      true,
      []
    );
  }

  async function createE2eeSession(opts) {
    if (!hasSubtleCrypto()) {
      throw new Error("WebCrypto không khả dụng để bật mã hóa đầu-cuối (E2EE).");
    }
    const pairingId = opts.pairingId;
    const serverPubKey = opts.serverPubKey;
    const keyPair = opts.keyPair;
    const kid = opts.kid || ("k_" + pairingId.slice(0, 8));

    const importedServer = await importServerPublicKey(serverPubKey);
    const sharedBits = await root.crypto.subtle.deriveBits(
      { name: "ECDH", public: importedServer },
      keyPair.privateKey,
      256
    );
    const hkdfKey = await root.crypto.subtle.importKey(
      "raw",
      sharedBits,
      "HKDF",
      false,
      ["deriveKey"]
    );
    const aesKey = await root.crypto.subtle.deriveKey(
      {
        name: "HKDF",
        hash: "SHA-256",
        salt: utf8Encode(pairingId),
        info: utf8Encode(E2EE_INFO),
      },
      hkdfKey,
      { name: "AES-GCM", length: 256 },
      false,
      ["encrypt", "decrypt"]
    );

    const fingerprint = await sha256Fingerprint(serverPubKey);
    let sendSeq = 0;
    const replay = createReplayWindow();

    return {
      kid,
      fingerprint,
      enabled: true,
      async encryptJson(obj, context) {
        const seq = ++sendSeq;
        const nonce = buildNonce(DIR_C2S, seq);
        const aad = buildAad(kid, context || "json", seq);
        const plaintext = utf8Encode(JSON.stringify(obj));
        const cipher = await root.crypto.subtle.encrypt(
          { name: "AES-GCM", iv: nonce, additionalData: aad, tagLength: 128 },
          aesKey,
          plaintext
        );
        return {
          e2ee: 1,
          kid,
          seq,
          nonce: bytesToBase64Url(nonce),
          ct: bytesToBase64Url(new Uint8Array(cipher)),
        };
      },
      async decryptJson(envelope, context) {
        if (!envelope || envelope.e2ee !== 1 || !envelope.nonce || !envelope.ct) {
          throw new Error("Khung E2EE không hợp lệ.");
        }
        if (envelope.kid && envelope.kid !== kid) {
          throw new Error("Sai key_id (kid) trong khung E2EE.");
        }
        if (!replay.accept(envelope.seq)) {
          throw new Error("Phát hiện gói E2EE lặp hoặc quá cũ (anti-replay).");
        }
        const nonce = base64UrlToBytes(envelope.nonce);
        const ct = base64UrlToBytes(envelope.ct);
        const aad = buildAad(envelope.kid || kid, context || "json", envelope.seq);
        const plainBuf = await root.crypto.subtle.decrypt(
          { name: "AES-GCM", iv: nonce, additionalData: aad, tagLength: 128 },
          aesKey,
          ct
        );
        return JSON.parse(utf8Decode(new Uint8Array(plainBuf)));
      },
      async decryptFileChunk(chunkBytes, nonceBytes, index, isLast) {
        const aad = buildAad(kid, "file:" + (isLast ? "last" : "part"), index);
        const plainBuf = await root.crypto.subtle.decrypt(
          { name: "AES-GCM", iv: nonceBytes, additionalData: aad, tagLength: 128 },
          aesKey,
          chunkBytes
        );
        return new Uint8Array(plainBuf);
      },
      isEnvelope(value) {
        return Boolean(value && typeof value === "object" && value.e2ee === 1 && typeof value.ct === "string" && typeof value.nonce === "string");
      },
      resetReplay() {
        replay.reset();
      },
    };
  }

  function parsePairingInput(rawInput) {
    const trimmed = String(rawInput || "").trim();
    if (!trimmed) return null;

    let fragment = trimmed;
    const hashIdx = trimmed.indexOf("#");
    if (hashIdx >= 0) {
      fragment = trimmed.slice(hashIdx + 1).trim();
    }
    if (!fragment) return null;

    // Format 1: Compact dot-separated v1.<pairing_id>.<code>.<server_pubkey>.<e2ee_flag>
    if (fragment.startsWith("v1.")) {
      const parts = fragment.split(".");
      if (parts.length < 5 || !parts[1] || !parts[2]) return null;
      return {
        pairingId: parts[1],
        code: parts[2],
        serverPubKey: parts[3] || "",
        requireE2ee: parts[4] === "1",
        rawFormat: "compact",
      };
    }

    // Format 2: base64url JSON payload in URL fragment
    try {
      const decoded = utf8Decode(base64UrlToBytes(fragment));
      const parsed = JSON.parse(decoded);
      if (parsed && parsed.pairing_id && parsed.code) {
        return {
          pairingId: String(parsed.pairing_id),
          code: String(parsed.code),
          serverPubKey: parsed.server_pubkey ? String(parsed.server_pubkey) : "",
          requireE2ee: parsed.e2ee === 1 || parsed.e2ee === true || parsed.e2ee === "1",
          rawFormat: "json",
        };
      }
    } catch (_err) {
      // ignore invalid base64url/JSON
    }

    return null;
  }

  MIRemote.crypto = {
    E2EE_INFO,
    hasSubtleCrypto,
    bytesToBase64Url,
    base64UrlToBytes,
    randomId,
    utf8Encode,
    utf8Decode,
    sha256Hex,
    sha256Fingerprint,
    buildNonce,
    buildAad,
    createReplayWindow,
    generateDeviceKeyPair,
    createE2eeSession,
    parsePairingInput,
  };
})(window);

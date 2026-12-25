(function (root) {
  "use strict";

  const MIRemote = (root.MIRemote = root.MIRemote || {});
  const CRED_STORAGE_KEY = "myisland_remote_webauthn_cred_v1";

  function isSupported() {
    return Boolean(
      root.isSecureContext &&
      root.PublicKeyCredential &&
      root.navigator &&
      root.navigator.credentials &&
      typeof root.navigator.credentials.create === "function" &&
      typeof root.navigator.credentials.get === "function"
    );
  }

  async function isPlatformAuthenticatorAvailable() {
    if (!isSupported()) return false;
    try {
      if (typeof root.PublicKeyCredential.isUserVerifyingPlatformAuthenticatorAvailable === "function") {
        return await root.PublicKeyCredential.isUserVerifyingPlatformAuthenticatorAvailable();
      }
      return false;
    } catch (_err) {
      return false;
    }
  }

  function getStoredCredentialId() {
    try {
      return root.localStorage.getItem(CRED_STORAGE_KEY) || null;
    } catch (_err) {
      return null;
    }
  }

  function clearStoredCredential() {
    try {
      root.localStorage.removeItem(CRED_STORAGE_KEY);
    } catch (_err) {
      // ignore
    }
  }

  function saveCredentialId(id) {
    try {
      root.localStorage.setItem(CRED_STORAGE_KEY, id);
    } catch (_err) {
      // ignore
    }
  }

  function getRpId() {
    const host = root.location && root.location.hostname ? root.location.hostname : "";
    if (!host) return undefined;
    // WebAuthn rejects raw IP literals in rp.id on Safari/Chrome.
    const isIpv4 = /^\d{1,3}(\.\d{1,3}){3}$/.test(host);
    const isIpv6 = host.includes(":");
    if (isIpv4 || isIpv6) return undefined;
    return host;
  }

  function randomChallenge(len) {
    const arr = new Uint8Array(len || 32);
    root.crypto.getRandomValues(arr);
    return arr;
  }

  async function register(deviceLabel) {
    if (!isSupported()) {
      throw new Error("Face ID / WebAuthn cần kết nối HTTPS hoặc localhost trên Safari/Chrome.");
    }
    const challenge = randomChallenge(32);
    const userId = randomChallenge(16);
    const rpId = getRpId();
    const rp = { name: "MyIsland Remote" };
    if (rpId) rp.id = rpId;

    const publicKey = {
      rp,
      user: {
        id: userId,
        name: deviceLabel || "myisland-companion",
        displayName: deviceLabel || "MyIsland Companion",
      },
      challenge,
      pubKeyCredParams: [
        { type: "public-key", alg: -7 },   // ES256
        { type: "public-key", alg: -257 }, // RS256
      ],
      authenticatorSelection: {
        authenticatorAttachment: "platform",
        userVerification: "required",
        residentKey: "preferred",
      },
      timeout: 60000,
      attestation: "none",
    };

    const cred = await root.navigator.credentials.create({ publicKey });
    if (!cred || !cred.rawId) {
      throw new Error("Không tạo được khóa xác thực thiết bị.");
    }
    const id = MIRemote.crypto.bytesToBase64Url(new Uint8Array(cred.rawId));
    saveCredentialId(id);
    return { credentialId: id };
  }

  async function verify(reasonText) {
    if (!isSupported()) {
      throw new Error("WebAuthn / Face ID không khả dụng trên địa chỉ HTTP này. Hãy dùng HTTPS hoặc tắt tùy chọn yêu cầu Face ID.");
    }
    let credId = getStoredCredentialId();
    if (!credId) {
      const reg = await register(reasonText || "MyIsland Approval Gate");
      credId = reg.credentialId;
    }

    const challenge = randomChallenge(32);
    const challengeB64 = MIRemote.crypto.bytesToBase64Url(challenge);
    const rpId = getRpId();

    const publicKey = {
      challenge,
      userVerification: "required",
      timeout: 45000,
      allowCredentials: [
        {
          type: "public-key",
          id: MIRemote.crypto.base64UrlToBytes(credId),
        },
      ],
    };
    if (rpId) publicKey.rpId = rpId;

    let assertion;
    try {
      assertion = await root.navigator.credentials.get({ publicKey });
    } catch (err) {
      // Clear stale credential if authenticator no longer recognizes it.
      if (err && err.name === "InvalidStateError") {
        clearStoredCredential();
      }
      throw new Error(
        err && err.name === "NotAllowedError"
          ? "Đã hủy hoặc không xác thực được Face ID / WebAuthn."
          : "Xác thực Face ID / WebAuthn thất bại."
      );
    }

    if (!assertion || !assertion.response || !assertion.response.clientDataJSON) {
      throw new Error("Phản hồi xác thực sinh trắc học không hợp lệ.");
    }

    const clientDataText = MIRemote.crypto.utf8Decode(new Uint8Array(assertion.response.clientDataJSON));
    const clientData = JSON.parse(clientDataText);
    if (clientData.type !== "webauthn.get" || clientData.challenge !== challengeB64) {
      throw new Error("Challenge WebAuthn không khớp.");
    }
    if (!assertion.response.signature || assertion.response.signature.byteLength === 0) {
      throw new Error("Thiếu chữ ký xác thực sinh trắc học.");
    }

    return { ok: true, credentialId: credId };
  }

  MIRemote.webauthn = {
    isSupported,
    isPlatformAuthenticatorAvailable,
    getStoredCredentialId,
    clearStoredCredential,
    register,
    verify,
  };
})(window);

using System.Globalization;

namespace MyIsland.Modules.FileTray;

/// <summary>
/// Self-contained mobile web UI served directly from MyIsland (100% offline, zero external CDN/font requests).
/// Syncs the PC Accent color, supports Dark/Light via prefers-color-scheme, Safari (iOS) and Chrome (Android),
/// 6-box PIN gate, two-way text/link sharing, and streaming multi-GB file transfers.
/// </summary>
static class PhoneSharePage
{
    public const string Policy = "Content-Security-Policy: default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; "
        + "img-src 'self' data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'\r\n";

    static (string Accent, string OnAccent) ResolveAccent(string? accentHex)
    {
        if (string.IsNullOrWhiteSpace(accentHex)) return ("#2f6bf0", "#ffffff");
        var s = accentHex.Trim();
        if (!s.StartsWith('#')) s = "#" + s;
        if (s.Length != 7 ||
            !byte.TryParse(s.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) ||
            !byte.TryParse(s.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) ||
            !byte.TryParse(s.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
            return ("#2f6bf0", "#ffffff");

        var lum = (0.299 * r + 0.587 * g + 0.114 * b) / 255.0;
        var onAccent = lum > 0.62 ? "#111114" : "#ffffff";
        return (s, onAccent);
    }

    public static string PinGateHtml(string pcName, bool isTunnel, string? accentHex = null)
    {
        var badge = isTunnel ? "4G Tunnel" : "Wi-Fi LAN";
        var safePc = System.Net.WebUtility.HtmlEncode(pcName);
        var (accent, onAccent) = ResolveAccent(accentHex);
        return """
<!doctype html>
<html lang="vi">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
<meta name="color-scheme" content="light dark">
<meta name="referrer" content="no-referrer">
<title>MyIsland · Xác thực PIN</title>
<style>
:root{--bg:#f4f4f7;--card:#ffffff;--text:#131316;--muted:#5b5b67;--line:rgba(0,0,0,.09);--line-strong:rgba(0,0,0,.18);--accent:__ACCENT__;--on-accent:__ON_ACCENT__;--bad:#d93b3b;--field:#eeeef2}
@media (prefers-color-scheme:dark){:root{--bg:#0b0b0d;--card:#17171c;--text:#f4f4f7;--muted:#a1a1ad;--line:rgba(255,255,255,.10);--line-strong:rgba(255,255,255,.22);--accent:__ACCENT__;--on-accent:__ON_ACCENT__;--bad:#ff6b6b;--field:#222228}}
*{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
html,body{margin:0;padding:0;min-height:100dvh;overflow-x:hidden;background:var(--bg);color:var(--text);font:16px/1.4 -apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,sans-serif}
body{display:flex;flex-direction:column;justify-content:center;align-items:center;padding:calc(20px + env(safe-area-inset-top)) calc(16px + env(safe-area-inset-right)) calc(24px + env(safe-area-inset-bottom)) calc(16px + env(safe-area-inset-left))}
.card{width:100%;max-width:400px;background:var(--card);border-radius:16px;padding:24px 18px;border:1px solid var(--line)}
.badge{display:inline-flex;align-items:center;padding:4px 10px;border-radius:6px;font-size:12px;font-weight:600;background:color-mix(in srgb,var(--accent) 16%,transparent);color:var(--accent);margin-bottom:12px}
h1{font-size:22px;font-weight:600;margin:0 0 6px;letter-spacing:-.015em;word-break:break-word}
.sub{color:var(--muted);font-size:14px;margin:0 0 20px}
.pin-grid{display:grid;grid-template-columns:repeat(6,1fr);gap:8px;margin-bottom:16px}
.pin-box{width:100%;min-width:0;height:52px;padding:0;text-align:center;font:600 22px/1 ui-monospace,SFMono-Regular,Menlo,Consolas,monospace;font-variant-numeric:tabular-nums;border-radius:10px;border:1px solid var(--line-strong);background:var(--field);color:var(--text);outline:none;appearance:none;-webkit-appearance:none;transition:border-color .14s}
.pin-box:focus{border-color:var(--accent);border-width:2px}
.pin-box.filled{border-color:var(--line-strong)}
button{width:100%;min-height:46px;padding:12px 16px;border:0;border-radius:10px;background:var(--accent);color:var(--on-accent);font:600 16px/1.2 inherit;cursor:pointer;transition:opacity .12s,transform .1s}
button:active{transform:scale(.98)}
button:disabled{opacity:.45;cursor:default;transform:none}
@media (hover:hover){button:not(:disabled):hover{opacity:.9}}
.err{margin-top:12px;color:var(--bad);font-size:14px;min-height:20px;text-align:center}
@media (max-width:340px){.card{padding:20px 14px}.pin-grid{gap:6px}.pin-box{height:46px;font-size:20px}}
</style>
</head>
<body>
<main class="card">
  <div class="badge">__BADGE__</div>
  <h1>__PC__</h1>
  <p class="sub">Nhập mã PIN 6 chữ số đang hiển thị trên MyIsland để truy cập phiên truyền tệp.</p>
  <form id="f" autocomplete="off" novalidate>
    <div class="pin-grid" id="pinGrid" role="group" aria-label="Mã PIN 6 chữ số">
      <input class="pin-box" type="tel" inputmode="numeric" pattern="[0-9]*" maxlength="1" autocomplete="one-time-code" aria-label="Số 1" autofocus>
      <input class="pin-box" type="tel" inputmode="numeric" pattern="[0-9]*" maxlength="1" aria-label="Số 2">
      <input class="pin-box" type="tel" inputmode="numeric" pattern="[0-9]*" maxlength="1" aria-label="Số 3">
      <input class="pin-box" type="tel" inputmode="numeric" pattern="[0-9]*" maxlength="1" aria-label="Số 4">
      <input class="pin-box" type="tel" inputmode="numeric" pattern="[0-9]*" maxlength="1" aria-label="Số 5">
      <input class="pin-box" type="tel" inputmode="numeric" pattern="[0-9]*" maxlength="1" aria-label="Số 6">
    </div>
    <button id="btn" type="submit">Xác nhận</button>
  </form>
  <div class="err" id="err" role="status" aria-live="polite"></div>
</main>
<script>
"use strict";
const boxes = Array.from(document.querySelectorAll(".pin-box"));
const err = document.getElementById("err"), btn = document.getElementById("btn");
let busy = false;

function currentPin() { return boxes.map(b => b.value).join(""); }
function syncFilled() { boxes.forEach(b => b.classList.toggle("filled", b.value.length === 1)); }
function fillFrom(startIdx, digits) {
  const clean = digits.replace(/\D/g, "");
  if (!clean) return;
  for (let i = 0; i < clean.length && startIdx + i < boxes.length; i++) {
    boxes[startIdx + i].value = clean[i];
  }
  syncFilled();
  const next = Math.min(boxes.length - 1, startIdx + clean.length);
  boxes[next].focus();
  if (currentPin().length === 6) submitPin();
}

boxes.forEach((box, idx) => {
  box.addEventListener("input", e => {
    const digits = box.value.replace(/\D/g, "");
    if (!digits) { box.value = ""; syncFilled(); return; }
    if (digits.length > 1) { fillFrom(idx, digits); return; }
    box.value = digits;
    syncFilled();
    if (idx < boxes.length - 1) boxes[idx + 1].focus();
    if (currentPin().length === 6) submitPin();
  });
  box.addEventListener("keydown", e => {
    if (e.key === "Backspace") {
      if (box.value) { box.value = ""; syncFilled(); e.preventDefault(); return; }
      if (idx > 0) { boxes[idx - 1].value = ""; boxes[idx - 1].focus(); syncFilled(); e.preventDefault(); }
    } else if (e.key === "ArrowLeft" && idx > 0) {
      boxes[idx - 1].focus(); e.preventDefault();
    } else if (e.key === "ArrowRight" && idx < boxes.length - 1) {
      boxes[idx + 1].focus(); e.preventDefault();
    }
  });
  box.addEventListener("paste", e => {
    e.preventDefault();
    const text = (e.clipboardData || window.clipboardData).getData("text") || "";
    fillFrom(idx, text);
  });
  box.addEventListener("focus", () => box.select());
});

document.getElementById("f").addEventListener("submit", e => { e.preventDefault(); submitPin(); });

async function submitPin() {
  if (busy) return;
  const v = currentPin();
  if (v.length !== 6) { err.textContent = "Vui lòng nhập đủ 6 chữ số."; return; }
  busy = true; btn.disabled = true; err.textContent = "";
  try {
    const r = await fetch("/api/auth", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ pin: v })
    });
    const j = await r.json().catch(() => ({}));
    if (r.ok && j.url) { location.replace(j.url); return; }
    if (r.status === 429) {
      err.textContent = "Nhập sai quá nhiều lần. Thử lại sau " + (j.retryAfter || 60) + " giây.";
    } else if (r.status === 401) {
      err.textContent = "Mã PIN không đúng." + (typeof j.remaining === "number" ? " Còn " + j.remaining + " lần thử." : "");
    } else if (r.status === 410) {
      err.textContent = "Phiên chia sẻ đã kết thúc trên máy tính.";
    } else {
      err.textContent = "Không thể xác thực (" + r.status + ").";
    }
    boxes.forEach(b => b.value = "");
    syncFilled();
    boxes[0].focus();
  } catch {
    err.textContent = "Mất kết nối tới máy tính.";
  } finally {
    busy = false; btn.disabled = false;
  }
}
</script>
</body>
</html>
"""
            .Replace("__BADGE__", badge)
            .Replace("__PC__", safePc)
            .Replace("__ACCENT__", accent)
            .Replace("__ON_ACCENT__", onAccent);
    }

    public static string MainHtml(string? accentHex = null)
    {
        var (accent, onAccent) = ResolveAccent(accentHex);
        return """
<!doctype html>
<html lang="vi">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
<meta name="color-scheme" content="light dark">
<meta name="referrer" content="no-referrer">
<title>MyIsland</title>
<style>
:root{--bg:#f4f4f7;--card:#ffffff;--text:#131316;--muted:#5b5b67;--line:rgba(0,0,0,.09);--accent:__ACCENT__;--on-accent:__ON_ACCENT__;--ok:#1e9e5a;--bad:#d93b3b;--track:rgba(0,0,0,.08);--field:#eeeef2}
@media (prefers-color-scheme:dark){:root{--bg:#0b0b0d;--card:#17171c;--text:#f4f4f7;--muted:#a1a1ad;--line:rgba(255,255,255,.09);--accent:__ACCENT__;--on-accent:__ON_ACCENT__;--ok:#4cd98c;--bad:#ff6b6b;--track:rgba(255,255,255,.11);--field:#222228}}
*{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
html,body{margin:0;padding:0;min-height:100dvh;overflow-x:hidden;background:var(--bg);color:var(--text);font:16px/1.4 -apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,sans-serif}
body{max-width:560px;margin:0 auto;padding:calc(16px + env(safe-area-inset-top)) calc(16px + env(safe-area-inset-right)) calc(32px + env(safe-area-inset-bottom)) calc(16px + env(safe-area-inset-left));display:flex;flex-direction:column;gap:20px}
header{display:flex;align-items:center;justify-content:space-between;gap:12px}
.brand{min-width:0}
h1{font-size:22px;font-weight:600;margin:0;letter-spacing:-.015em}
#pc{color:var(--muted);font-size:13px;margin-top:2px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.mode{flex:none;padding:4px 10px;border-radius:6px;font-size:12px;font-weight:600;background:color-mix(in srgb,var(--accent) 16%,transparent);color:var(--accent);white-space:nowrap}
section{display:flex;flex-direction:column;gap:8px;min-width:0}
h2{font-size:14px;font-weight:600;color:var(--text);margin:0 4px}
.card{background:var(--card);border-radius:14px;overflow:hidden;border:1px solid var(--line)}
.row{display:flex;align-items:center;gap:12px;padding:12px 14px;min-height:56px;color:inherit;text-decoration:none;position:relative;min-width:0}
.row+.row{border-top:1px solid var(--line)}
.info{flex:1;min-width:0}
.name{overflow:hidden;text-overflow:ellipsis;white-space:nowrap;font-size:14px;font-weight:500}
.txt-preview{white-space:pre-wrap;word-break:break-word;font-size:14px;line-height:1.38;max-height:96px;overflow:hidden}
.sub{font-size:12.5px;color:var(--muted);margin-top:2px;font-variant-numeric:tabular-nums}
.sub.ok{color:var(--ok)}.sub.bad{color:var(--bad)}
.ico{flex:none;width:34px;height:34px;border-radius:8px;display:grid;place-items:center;background:var(--field);color:var(--accent)}
.ico svg{width:17px;height:17px}
a.row:active{background:var(--field)}
@media (hover:hover){a.row:hover{background:var(--field)}}
.empty{padding:16px;color:var(--muted);font-size:14px}
.copy-btn{flex:none;min-height:44px;min-width:44px;padding:0 12px;border:1px solid var(--line);background:var(--field);color:var(--text);border-radius:8px;font:600 13px/1 inherit;cursor:pointer}
.copy-btn.ok{color:var(--ok);border-color:var(--ok)}
.pick{position:relative;display:flex;align-items:center;justify-content:center;gap:8px;width:100%;min-height:50px;padding:13px 16px;border:0;border-radius:12px;background:var(--accent);color:var(--on-accent);font:600 15px/1.25 inherit;text-align:center;cursor:pointer;transition:opacity .12s,transform .1s}
.pick:active{transform:scale(.99)}
@media (hover:hover){.pick:hover{opacity:.92}}
.pick input{position:absolute;inset:0;opacity:0;width:100%;height:100%;cursor:pointer;font-size:16px}
.text-box{background:var(--card);border-radius:12px;border:1px solid var(--line);padding:8px 8px 8px 12px;display:flex;gap:8px;align-items:flex-end}
.text-box textarea{flex:1;min-width:0;min-height:44px;max-height:120px;resize:vertical;border:0;background:transparent;color:var(--text);font:16px/1.35 inherit;outline:none;padding:9px 0}
.send-btn{flex:none;min-height:44px;min-width:72px;border:0;border-radius:8px;background:var(--accent);color:var(--on-accent);padding:0 14px;font:600 14px/1 inherit;cursor:pointer}
.send-btn:disabled{opacity:.45}
.note{font-size:12.5px;color:var(--muted);margin:0 4px}
.bar{position:absolute;left:14px;right:14px;bottom:4px;height:3px;border-radius:2px;background:var(--track);overflow:hidden}
.bar i{display:block;height:100%;width:0;background:var(--accent);transition:width .18s}
.x{flex:none;min-width:44px;min-height:44px;display:grid;place-items:center;border:0;border-radius:8px;background:none;color:var(--muted);font-size:20px;line-height:1;cursor:pointer}
#ended{display:none;background:var(--card);border-radius:12px;border:1px solid var(--bad);padding:12px 14px;color:var(--bad);font-size:14px}
body.ended #ended{display:block}
body.ended .pick,body.ended .send-btn{opacity:.4;pointer-events:none}
body.ended a.row{pointer-events:none;opacity:.5}
@media (max-width:340px){body{padding:calc(12px + env(safe-area-inset-top)) 12px calc(24px + env(safe-area-inset-bottom))}.row{padding:10px 12px}}
</style>
</head>
<body>
<header>
  <div class="brand">
    <h1>MyIsland</h1>
    <div id="pc">Đang kết nối...</div>
  </div>
  <span class="mode" id="mode">LAN</span>
</header>
<div id="ended" role="status"></div>

<section aria-labelledby="recv-heading">
  <h2 id="recv-heading">Nhận từ máy tính</h2>
  <div class="card" id="texts" style="display:none"></div>
  <div class="card" id="files"><div class="empty">Đang tải...</div></div>
</section>

<section aria-labelledby="send-heading">
  <h2 id="send-heading">Gửi lên máy tính</h2>
  <label class="pick">Chọn ảnh, video hoặc tệp<input id="input" type="file" multiple></label>
  <div class="text-box">
    <textarea id="txt" rows="1" placeholder="Gửi nhanh văn bản hoặc đường dẫn..."></textarea>
    <button class="send-btn" id="sendTxt" type="button">Gửi chữ</button>
  </div>
  <div id="txtStatus" class="note" role="status" aria-live="polite"></div>
  <p class="note">Tệp được truyền trực tiếp vào thư mục nhận trên máy tính. Giữ trang này mở cho đến khi hoàn tất.</p>
  <div class="card" id="sent" style="display:none"></div>
</section>

<script>
"use strict";
const $ = id => document.getElementById(id);
const CHUNK_SIZE = 32 * 1024 * 1024;
const DIRECT_LIMIT = 48 * 1024 * 1024;
const down = '<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M8 2v9M4 7.5 8 11.5 12 7.5M3 14h10"/></svg>';
const up = '<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M8 13V4M4 7.5 8 3.5 12 7.5M3 14h10" transform="translate(0 -1)"/></svg>';
const docIco = '<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M4 3h8M4 7h8M4 11h5"/></svg>';
function size(b) {
  if (b < 0) return "Không tìm thấy trên máy tính";
  if (b >= 1073741824) return (b / 1073741824).toFixed(1) + " GB";
  if (b >= 1048576) return (b / 1048576).toFixed(1) + " MB";
  if (b >= 1024) return Math.round(b / 1024) + " KB";
  return b + " B";
}
function el(tag, cls, text) { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; }
function row(tag, icon, name, sub) {
  const r = el(tag, "row"), i = el("div", "ico"), info = el("div", "info");
  i.innerHTML = icon;
  const n = el("div", "name", name), s = el("div", "sub", sub);
  info.append(n, s); r.append(i, info);
  r.sub = s;
  return r;
}
async function copyStr(text, btn) {
  try {
    if (navigator.clipboard && window.isSecureContext) await navigator.clipboard.writeText(text);
    else {
      const ta = document.createElement("textarea");
      ta.value = text; ta.style.position = "fixed"; ta.style.opacity = "0";
      document.body.appendChild(ta); ta.focus(); ta.select();
      document.execCommand("copy");
      ta.remove();
    }
    const prev = btn.textContent;
    btn.textContent = "Đã chép"; btn.classList.add("ok");
    setTimeout(() => { btn.textContent = prev; btn.classList.remove("ok"); }, 1500);
  } catch {}
}

let ended = false, gone = false, listed = "", isTunnel = false;
function end(why) {
  ended = true;
  if (why === "gone") gone = true;
  if (why === "auth") { location.replace("/"); return; }
  $("ended").textContent = why !== "unreachable"
    ? "Phiên chia sẻ đã kết thúc trên máy tính. Hãy bật lại chia sẻ trên MyIsland và quét mã mới."
    : "Không kết nối được tới máy tính. Kiểm tra Wi-Fi/4G và đảm bảo máy tính đang mở.";
  document.body.classList.add("ended");
}

async function ask(ms, isPoll) {
  const c = new AbortController(), t = setTimeout(() => c.abort(), ms), t0 = Date.now();
  try {
    const r = await fetch("api/files" + (isPoll ? "?poll=1" : ""), { cache: "no-store", signal: c.signal });
    if (r.status === 401) return { state: "auth" };
    if (r.status === 410 || r.status === 404) return { state: "gone" };
    if (!r.ok) return { state: "unreachable" };
    return { state: "ok", list: await r.json() };
  } catch { return { state: !c.signal.aborted && Date.now() - t0 < 2500 ? "closed" : "unreachable" }; }
  finally { clearTimeout(t); }
}

async function load(ms = 6000, isPoll = false) {
  if (gone) return false;
  const a = await ask(ms, isPoll);
  if (a.state !== "ok") { end(a.state); return false; }
  ended = false; document.body.classList.remove("ended");
  const j = a.list;
  isTunnel = j.mode === "Tunnel";
  $("mode").textContent = isTunnel ? "4G Tunnel" : "Wi-Fi LAN";
  const key = JSON.stringify([j.files, j.texts || [], j.pc, j.mode]);
  if (key === listed) return true;
  listed = key;
  $("pc").textContent = "Đã kết nối · " + j.pc;

  const tbox = $("texts");
  tbox.replaceChildren();
  const texts = j.texts || [];
  if (texts.length) {
    tbox.style.display = "block";
    for (const item of texts) {
      const r = el("div", "row"), i = el("div", "ico"), info = el("div", "info");
      i.innerHTML = docIco;
      info.append(el("div", "txt-preview", item.text));
      const b = el("button", "copy-btn", "Sao chép");
      b.type = "button";
      b.onclick = () => copyStr(item.text, b);
      r.append(i, info, b);
      tbox.append(r);
    }
  } else {
    tbox.style.display = "none";
  }

  const box = $("files");
  box.replaceChildren();
  if (!j.files.length) { box.append(el("div", "empty", "Chưa có tệp nào từ máy tính. Bạn có thể gửi tệp lên bằng nút bên dưới.")); return true; }
  for (const f of j.files) {
    const aEl = row("a", down, f.name, size(f.size));
    if (f.size >= 0) { aEl.href = "d/" + encodeURIComponent(f.id); aEl.setAttribute("download", f.name); }
    box.append(aEl);
  }
  return true;
}

$("files").addEventListener("click", async e => {
  const a = e.target.closest("a[href]");
  if (!a) return;
  e.preventDefault();
  const href = a.href;
  if (await load(4000, false)) location.href = href;
});

$("sendTxt").addEventListener("click", async () => {
  const val = $("txt").value;
  if (!val || !val.trim()) return;
  $("sendTxt").disabled = true;
  $("txtStatus").textContent = "Đang gửi...";
  try {
    const r = await fetch("api/text", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ text: val })
    });
    if (r.status === 401) { end("auth"); return; }
    if (r.status === 410 || r.status === 404) { end("gone"); return; }
    if (r.ok) {
      $("txt").value = "";
      $("txtStatus").textContent = "Đã gửi văn bản lên máy tính.";
      setTimeout(() => { if ($("txtStatus").textContent.startsWith("Đã gửi")) $("txtStatus").textContent = ""; }, 2500);
    } else {
      $("txtStatus").textContent = "Gửi thất bại (" + r.status + ").";
    }
  } catch {
    $("txtStatus").textContent = "Mất kết nối tới máy tính.";
  } finally {
    $("sendTxt").disabled = false;
  }
});

const queue = [];
let busy = false;
$("input").addEventListener("change", e => {
  if (e.target.files.length) $("sent").style.display = "block";
  for (const f of e.target.files) {
    const r = row("div", up, f.name, "Đang chờ · " + size(f.size));
    const bar = el("div", "bar"), fill = el("i");
    bar.append(fill); r.append(bar);
    const x = el("button", "x", "×");
    x.setAttribute("aria-label", "Hủy");
    r.append(x);
    const item = { f, r, fill, x, xhr: null, uploadId: null, cancelled: false };
    x.onclick = () => {
      item.cancelled = true;
      if (item.xhr) item.xhr.abort();
      else finish(item, "Đã hủy", "bad");
      if (item.uploadId) fetch("u/part?id=" + encodeURIComponent(item.uploadId), { method: "DELETE" }).catch(() => {});
    };
    $("sent").prepend(r);
    queue.push(item);
  }
  e.target.value = "";
  pump();
});

function finish(item, text, cls) {
  item.r.sub.textContent = text; item.r.sub.className = "sub " + (cls || "");
  if (item.x && item.x.parentNode) item.x.remove();
  if (item.fill && item.fill.parentNode && item.fill.parentNode.parentNode) item.fill.parentNode.remove();
}

function sendXhr(method, url, body, onProgress, item) {
  return new Promise((resolve, reject) => {
    const x = item.xhr = new XMLHttpRequest();
    x.open(method, url);
    if (onProgress) x.upload.onprogress = onProgress;
    x.onload = () => resolve(x);
    x.onabort = () => reject(new Error("abort"));
    x.onerror = () => reject(new Error("network"));
    x.send(body);
  });
}

async function uploadDirect(item) {
  const x = await sendXhr("PUT", "u?name=" + encodeURIComponent(item.f.name), item.f, e => {
    if (!e.lengthComputable) return;
    const p = Math.floor(e.loaded * 100 / Math.max(1, e.total));
    item.fill.style.width = p + "%";
    item.r.sub.textContent = p + "% · " + size(item.f.size);
  }, item);
  return x;
}

async function uploadChunked(item) {
  const beginRes = await fetch("u/begin?name=" + encodeURIComponent(item.f.name) + "&size=" + item.f.size, { method: "POST" });
  if (beginRes.status === 401) { end("auth"); throw new Error("auth"); }
  if (beginRes.status === 410 || beginRes.status === 404) { end("gone"); throw new Error("gone"); }
  if (!beginRes.ok) throw new Error(await beginRes.text() || ("HTTP " + beginRes.status));
  const meta = await beginRes.json();
  item.uploadId = meta.id;
  const chunkSize = meta.chunkSize || CHUNK_SIZE;
  const total = item.f.size;
  let offset = 0;
  while (offset < total) {
    if (item.cancelled) throw new Error("abort");
    const endPos = Math.min(total, offset + chunkSize);
    const slice = item.f.slice(offset, endPos);
    const baseOffset = offset;
    const x = await sendXhr("PUT", "u/part?id=" + encodeURIComponent(item.uploadId) + "&offset=" + baseOffset, slice, e => {
      if (!e.lengthComputable) return;
      const loaded = baseOffset + e.loaded;
      const p = Math.min(99, Math.floor(loaded * 100 / Math.max(1, total)));
      item.fill.style.width = p + "%";
      item.r.sub.textContent = p + "% · " + size(total);
    }, item);
    if (x.status === 401) { end("auth"); throw new Error("auth"); }
    if (x.status === 410 || x.status === 404) { end("gone"); throw new Error("gone"); }
    if (x.status < 200 || x.status >= 300) throw new Error(x.responseText || ("HTTP " + x.status));
    offset = endPos;
  }
  const commitRes = await fetch("u/commit?id=" + encodeURIComponent(item.uploadId), { method: "POST" });
  if (!commitRes.ok) throw new Error(await commitRes.text() || ("HTTP " + commitRes.status));
  return await commitRes.json();
}

async function pump() {
  if (busy) return;
  const item = queue.shift();
  if (!item) return;
  if (item.cancelled) { pump(); return; }
  if (ended) { finish(item, "Chưa gửi: máy tính không còn chia sẻ", "bad"); pump(); return; }
  busy = true;
  try {
    const useChunked = item.f.size > DIRECT_LIMIT;
    if (useChunked) {
      const res = await uploadChunked(item);
      finish(item, res.name === item.f.name ? "Đã gửi" : "Đã lưu: " + res.name, "ok");
    } else {
      const x = await uploadDirect(item);
      if (x.status === 413) {
        const res = await uploadChunked(item);
        finish(item, res.name === item.f.name ? "Đã gửi" : "Đã lưu: " + res.name, "ok");
      } else if (x.status === 201) {
        let saved = item.f.name;
        try { saved = JSON.parse(x.responseText).name; } catch {}
        finish(item, saved === item.f.name ? "Đã gửi" : "Đã lưu: " + saved, "ok");
      } else {
        if (x.status === 401) end("auth");
        else if (x.status === 410 || x.status === 404) end("gone");
        finish(item, "Lỗi: " + (x.responseText || x.status), "bad");
      }
    }
  } catch (err) {
    if (err.message === "abort") finish(item, "Đã hủy", "bad");
    else if (err.message === "network") { finish(item, "Lỗi: mất kết nối", "bad"); load(6000, false); }
    else finish(item, "Lỗi: " + err.message, "bad");
  } finally {
    busy = false;
    pump();
  }
}

document.addEventListener("visibilitychange", () => { if (!document.hidden) load(6000, true); });
window.addEventListener("pageshow", e => { if (e.persisted) load(6000, true); });
setInterval(() => { if (!document.hidden && !busy) load(6000, true); }, 15000);
load(6000, false);
</script>
</body>
</html>
"""
            .Replace("__ACCENT__", accent)
            .Replace("__ON_ACCENT__", onAccent);
    }
}

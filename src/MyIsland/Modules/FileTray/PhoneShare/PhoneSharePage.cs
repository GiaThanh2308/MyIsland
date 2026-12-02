namespace MyIsland.Modules.FileTray;

/// <summary>
/// Self-contained mobile web UI served directly from MyIsland (no external CDN requests).
/// Supports Dark/Light via prefers-color-scheme, Safari (iOS) and Chrome (Android),
/// 6-digit PIN gate for manual URLs, two-way text/link sharing, and streaming multi-GB file transfers
/// (direct PUT on LAN, automatic 32 MB chunked streaming for large files / 4G Cloudflare Tunnel).
/// </summary>
static class PhoneSharePage
{
    public const string Policy = "Content-Security-Policy: default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; "
        + "img-src 'self' data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'\r\n";

    public static string PinGateHtml(string pcName, bool isTunnel)
    {
        var badge = isTunnel ? "4G Tunnel" : "Wi-Fi LAN";
        var safePc = System.Net.WebUtility.HtmlEncode(pcName);
        return """
<!doctype html>
<html lang="vi">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
<meta name="color-scheme" content="light dark">
<meta name="referrer" content="no-referrer">
<title>MyIsland - Xác thực PIN</title>
<style>
:root{--bg:#f2f2f7;--card:#fff;--text:#1c1c1e;--muted:#6e6e76;--line:#e5e5ea;--accent:#2f6bf0;--bad:#d93a3a;--field:#f2f2f7}
@media (prefers-color-scheme:dark){:root{--bg:#000;--card:#1c1c1e;--text:#f2f2f7;--muted:#98989f;--line:#2c2c2e;--accent:#5b8cff;--bad:#ff6961;--field:#2c2c2e}}
*{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
body{margin:0 auto;max-width:440px;font:16px/1.4 -apple-system,system-ui,"Segoe UI",Roboto,sans-serif;background:var(--bg);color:var(--text);
 padding:calc(32px + env(safe-area-inset-top)) 18px calc(28px + env(safe-area-inset-bottom))}
.card{background:var(--card);border-radius:18px;padding:22px 18px;border:1px solid var(--line)}
.badge{display:inline-block;padding:4px 10px;border-radius:999px;font-size:12px;font-weight:600;background:color-mix(in srgb,var(--accent) 16%,transparent);color:var(--accent);margin-bottom:10px}
h1{font-size:24px;margin:0 0 4px;letter-spacing:-.02em}
.sub{color:var(--muted);font-size:14px;margin:0 0 18px}
input{width:100%;padding:14px 16px;font:700 26px/1.2 ui-monospace,SFMono-Regular,Menlo,Consolas,monospace;letter-spacing:.35em;text-align:center;
 border-radius:12px;border:1px solid var(--line);background:var(--field);color:var(--text);outline:none}
input:focus{border-color:var(--accent)}
button{margin-top:14px;width:100%;padding:14px;border:0;border-radius:12px;background:var(--accent);color:#fff;font:600 16px/1.2 inherit;cursor:pointer}
button:disabled{opacity:.5}
.err{margin-top:12px;color:var(--bad);font-size:14px;min-height:20px;text-align:center}
</style>
</head>
<body>
<div class="card">
  <div class="badge">__BADGE__</div>
  <h1>__PC__</h1>
  <p class="sub">Nhập mã PIN 6 chữ số đang hiển thị trên MyIsland để truy cập phiên truyền tệp.</p>
  <form id="f" autocomplete="off">
    <input id="pin" type="tel" inputmode="numeric" pattern="[0-9]*" maxlength="6" placeholder="••••••" autofocus required>
    <button id="btn" type="submit">Xác nhận</button>
  </form>
  <div class="err" id="err" role="status"></div>
</div>
<script>
"use strict";
const pin = document.getElementById("pin"), err = document.getElementById("err"), btn = document.getElementById("btn");
pin.addEventListener("input", () => {
  pin.value = pin.value.replace(/\D/g, "").slice(0, 6);
  if (pin.value.length === 6) submitPin();
});
document.getElementById("f").addEventListener("submit", e => { e.preventDefault(); submitPin(); });
async function submitPin() {
  const v = pin.value.trim();
  if (v.length !== 6) { err.textContent = "Vui lòng nhập đủ 6 chữ số."; return; }
  btn.disabled = true; err.textContent = "";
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
    pin.select();
  } catch {
    err.textContent = "Mất kết nối tới máy tính.";
  } finally {
    btn.disabled = false;
  }
}
</script>
</body>
</html>
""".Replace("__BADGE__", badge).Replace("__PC__", safePc);
    }

    public const string Html = """
<!doctype html>
<html lang="vi">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
<meta name="color-scheme" content="light dark">
<meta name="referrer" content="no-referrer">
<title>MyIsland</title>
<style>
:root{--bg:#f2f2f7;--card:#fff;--text:#1c1c1e;--muted:#6e6e76;--line:#e5e5ea;--accent:#2f6bf0;--ok:#1f9d55;--bad:#d93a3a;--track:#e5e5ea;--field:#f2f2f7}
@media (prefers-color-scheme:dark){:root{--bg:#000;--card:#1c1c1e;--text:#f2f2f7;--muted:#98989f;--line:#2c2c2e;--accent:#5b8cff;--ok:#3cc47c;--bad:#ff6961;--track:#3a3a3c;--field:#2c2c2e}}
*{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
body{margin:0 auto;max-width:580px;font:16px/1.38 -apple-system,system-ui,"Segoe UI",Roboto,sans-serif;background:var(--bg);color:var(--text);
 padding:calc(14px + env(safe-area-inset-top)) 16px calc(32px + env(safe-area-inset-bottom))}
header{display:flex;align-items:center;justify-content:space-between;gap:10px;margin:4px 4px 2px}
h1{font-size:26px;margin:0;letter-spacing:-.02em}
.mode{padding:4px 10px;border-radius:999px;font-size:12px;font-weight:600;background:color-mix(in srgb,var(--accent) 16%,transparent);color:var(--accent);white-space:nowrap}
#pc{color:var(--muted);font-size:14px;margin:2px 4px 0}
h2{font-size:12px;font-weight:600;text-transform:uppercase;letter-spacing:.05em;color:var(--muted);margin:22px 12px 8px}
.card{background:var(--card);border-radius:14px;overflow:hidden;border:1px solid var(--line)}
.row{display:flex;align-items:center;gap:12px;padding:12px 14px;min-height:56px;color:inherit;text-decoration:none;position:relative}
.row+.row{border-top:1px solid var(--line)}
.info{flex:1;min-width:0}
.name{overflow:hidden;text-overflow:ellipsis;white-space:nowrap;font-weight:500}
.txt-preview{white-space:pre-wrap;word-break:break-word;font-size:14px;line-height:1.35;max-height:92px;overflow:hidden}
.sub{font-size:13px;color:var(--muted);margin-top:2px}
.sub.ok{color:var(--ok)}.sub.bad{color:var(--bad)}
.ico{flex:none;width:32px;height:32px;border-radius:50%;display:grid;place-items:center;background:var(--track);color:var(--accent)}
.ico svg{width:16px;height:16px}
a.row:active{background:var(--line)}
.empty{padding:16px;color:var(--muted);font-size:14px}
.copy-btn{flex:none;border:1px solid var(--line);background:var(--field);color:var(--text);border-radius:9px;padding:7px 11px;font:600 13px/1 inherit;cursor:pointer}
.copy-btn.ok{color:var(--ok);border-color:var(--ok)}
.pick{position:relative;display:block;width:100%;padding:15px;border:0;border-radius:14px;background:var(--accent);color:#fff;font:600 16px/1.2 inherit;text-align:center;cursor:pointer}
.pick input{position:absolute;inset:0;opacity:0;width:100%;height:100%;cursor:pointer}
.text-box{margin-top:10px;background:var(--card);border-radius:14px;border:1px solid var(--line);padding:10px 12px;display:flex;gap:8px;align-items:flex-end}
.text-box textarea{flex:1;min-height:40px;max-height:110px;resize:vertical;border:0;background:transparent;color:var(--text);font:15px/1.35 inherit;outline:none;padding:4px 2px}
.send-btn{flex:none;border:0;border-radius:10px;background:var(--accent);color:#fff;padding:9px 14px;font:600 14px/1 inherit;cursor:pointer}
.send-btn:disabled{opacity:.45}
.note{font-size:12.5px;color:var(--muted);margin:8px 12px 0}
.bar{position:absolute;left:14px;right:14px;bottom:5px;height:3px;border-radius:2px;background:var(--track);overflow:hidden}
.bar i{display:block;height:100%;width:0;background:var(--accent);transition:width .18s}
.x{flex:none;border:0;background:none;color:var(--muted);font-size:22px;line-height:1;padding:6px;margin-right:-4px;cursor:pointer}
#ended{display:none;background:var(--card);border-radius:14px;border:1px solid var(--bad);padding:13px 15px;margin-top:14px;color:var(--bad);font-size:14px}
body.ended #ended{display:block}
body.ended .pick,body.ended .send-btn{opacity:.4;pointer-events:none}
body.ended a.row{pointer-events:none;opacity:.5}
</style>
</head>
<body>
<header><h1>MyIsland</h1><span class="mode" id="mode">LAN</span></header>
<div id="pc">Đang kết nối...</div>
<div id="ended" role="status"></div>

<h2>Nhận từ PC</h2>
<div class="card" id="texts" style="display:none;margin-bottom:10px"></div>
<div class="card" id="files"><div class="empty">Đang tải...</div></div>

<h2>Gửi lên PC</h2>
<label class="pick">Chọn ảnh, video hoặc tệp (không giới hạn dung lượng)<input id="input" type="file" multiple></label>
<div class="text-box">
  <textarea id="txt" rows="1" placeholder="Gửi nhanh văn bản hoặc đường dẫn lên PC..."></textarea>
  <button class="send-btn" id="sendTxt" type="button">Gửi chữ</button>
</div>
<div id="txtStatus" class="note"></div>
<p class="note">Tệp được stream trực tiếp vào thư mục nhận trên PC. Giữ trang này mở cho đến khi hoàn tất.</p>
<div class="card" id="sent" style="margin-top:12px"></div>

<script>
"use strict";
const $ = id => document.getElementById(id);
const CHUNK_SIZE = 32 * 1024 * 1024;
const DIRECT_LIMIT = 48 * 1024 * 1024;
const down = '<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M8 2v9M4 7.5 8 11.5 12 7.5M3 14h10"/></svg>';
const up = '<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M8 13V4M4 7.5 8 3.5 12 7.5M3 14h10" transform="translate(0 -1)"/></svg>';
const docIco = '<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M4 3h8M4 7h8M4 11h5"/></svg>';
function size(b) {
  if (b < 0) return "Không tìm thấy trên PC";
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
    ? "Phiên chia sẻ đã kết thúc trên PC. Hãy bật lại chia sẻ trên MyIsland và quét mã mới."
    : "Không kết nối được tới PC. Kiểm tra Wi-Fi/4G và đảm bảo PC đang mở.";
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
  $("pc").textContent = "Đã kết nối với " + j.pc;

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
  if (!j.files.length) { box.append(el("div", "empty", "Chưa có tệp nào được chia sẻ từ PC. Bạn vẫn có thể gửi tệp lên PC.")); return true; }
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
      $("txtStatus").textContent = "Đã gửi văn bản lên PC.";
      setTimeout(() => { if ($("txtStatus").textContent.startsWith("Đã gửi")) $("txtStatus").textContent = ""; }, 2500);
    } else {
      $("txtStatus").textContent = "Gửi thất bại (" + r.status + ").";
    }
  } catch {
    $("txtStatus").textContent = "Mất kết nối tới PC.";
  } finally {
    $("sendTxt").disabled = false;
  }
});

const queue = [];
let busy = false;
$("input").addEventListener("change", e => {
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
  if (ended) { finish(item, "Chưa gửi: PC không còn chia sẻ", "bad"); pump(); return; }
  busy = true;
  try {
    const useChunked = (isTunnel && item.f.size > DIRECT_LIMIT) || item.f.size > DIRECT_LIMIT;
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
""";
}

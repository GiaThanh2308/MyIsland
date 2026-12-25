"use strict";

const CACHE_NAME = "myisland-remote-shell-v2";
const SHELL_ASSETS = [
  "/",
  "/pair",
  "/index.html",
  "/styles.css",
  "/app.js",
  "/manifest.json",
  "/icon.svg",
  "/icon-180.png",
  "/icon-192.png",
  "/icon-512.png",
  "/js/crypto.js",
  "/js/webauthn.js",
  "/js/api.js",
  "/js/ws.js",
];

const SHELL_SET = new Set(SHELL_ASSETS);

function isSensitiveRequest(request, url) {
  if (request.method !== "GET") return true;
  if (request.headers.has("authorization")) return true;
  if (request.headers.has("range")) return true;
  if (request.headers.has("x-myisland-e2ee")) return true;
  const p = url.pathname.toLowerCase();
  if (p.startsWith("/api/") || p.startsWith("/ws/")) return true;
  if (
    p.includes("auth") ||
    p.includes("token") ||
    p.includes("transcript") ||
    p.includes("approval") ||
    p.includes("/pull/") ||
    p.includes("/uploads") ||
    p.includes("/inbox") ||
    p.includes("/sessions") ||
    p.includes("/devices")
  ) {
    return true;
  }
  const q = url.search.toLowerCase();
  if (
    q.includes("token") ||
    q.includes("auth") ||
    q.includes("code") ||
    q.includes("pairing") ||
    q.includes("cursor")
  ) {
    return true;
  }
  return false;
}

self.addEventListener("install", function (event) {
  event.waitUntil(
    caches
      .open(CACHE_NAME)
      .then(function (cache) {
        return cache.addAll(SHELL_ASSETS);
      })
      .then(function () {
        return self.skipWaiting();
      })
  );
});

self.addEventListener("activate", function (event) {
  event.waitUntil(
    caches
      .keys()
      .then(function (keys) {
        return Promise.all(
          keys
            .filter(function (k) {
              return k !== CACHE_NAME;
            })
            .map(function (k) {
              return caches.delete(k);
            })
        );
      })
      .then(function () {
        return self.clients.claim();
      })
  );
});

self.addEventListener("fetch", function (event) {
  const request = event.request;
  const url = new URL(request.url);
  if (url.origin !== self.location.origin) return;

  // Never cache API, WebSocket, Authorization, Range, token, auth, approval, or transcript requests.
  if (isSensitiveRequest(request, url)) {
    event.respondWith(fetch(request, { cache: "no-store" }));
    return;
  }

  // Strictly serve only known static shell assets from cache.
  if (!SHELL_SET.has(url.pathname)) {
    event.respondWith(fetch(request, { cache: "no-store" }));
    return;
  }

  // Navigation requests (/ and /pair): network-first with shell cache fallback for offline open.
  if (url.pathname === "/" || url.pathname === "/pair" || url.pathname === "/index.html") {
    event.respondWith(
      fetch(request, { cache: "no-store" })
        .then(function (response) {
          if (response && response.status === 200 && response.type === "basic") {
            const clone = response.clone();
            caches.open(CACHE_NAME).then(function (cache) {
              cache.put("/index.html", clone);
            });
          }
          return response;
        })
        .catch(function () {
          return caches.match("/index.html").then(function (cached) {
            return cached || caches.match("/pair") || caches.match("/");
          });
        })
    );
    return;
  }

  // Static JS/CSS/icon assets: stale-while-revalidate within the exact allowlist.
  event.respondWith(
    caches.match(url.pathname).then(function (cached) {
      const networkFetch = fetch(request)
        .then(function (response) {
          if (!response || response.status !== 200 || response.type !== "basic") {
            return response;
          }
          const clone = response.clone();
          caches.open(CACHE_NAME).then(function (cache) {
            cache.put(url.pathname, clone);
          });
          return response;
        })
        .catch(function () {
          return cached;
        });
      return cached || networkFetch;
    })
  );
});

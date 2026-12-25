"use strict";

const CACHE_NAME = "myisland-remote-shell-v1";
const SHELL_ASSETS = [
  "/",
  "/pair",
  "/index.html",
  "/styles.css",
  "/app.js",
  "/manifest.json",
  "/icon.svg",
];

function isSensitiveRequest(request, url) {
  if (request.method !== "GET") return true;
  if (request.headers.has("authorization")) return true;
  const p = url.pathname.toLowerCase();
  if (p.startsWith("/api/") || p.startsWith("/ws/")) return true;
  if (p.includes("auth") || p.includes("token") || p.includes("transcript") || p.includes("approval")) {
    return true;
  }
  const q = url.search.toLowerCase();
  if (q.includes("token") || q.includes("auth") || q.includes("code")) return true;
  return false;
}

self.addEventListener("install", function (event) {
  event.waitUntil(
    caches.open(CACHE_NAME).then(function (cache) {
      return cache.addAll(SHELL_ASSETS);
    }).then(function () {
      return self.skipWaiting();
    })
  );
});

self.addEventListener("activate", function (event) {
  event.waitUntil(
    caches.keys().then(function (keys) {
      return Promise.all(
        keys.filter(function (k) { return k !== CACHE_NAME; }).map(function (k) {
          return caches.delete(k);
        })
      );
    }).then(function () {
      return self.clients.claim();
    })
  );
});

self.addEventListener("fetch", function (event) {
  const request = event.request;
  const url = new URL(request.url);
  if (url.origin !== self.location.origin) return;

  // Never cache API, WebSocket, Authorization, token, auth, or transcript requests.
  if (isSensitiveRequest(request, url)) {
    event.respondWith(fetch(request, { cache: "no-store" }));
    return;
  }

  // Only serve known static shell assets from cache.
  if (!SHELL_ASSETS.includes(url.pathname)) {
    event.respondWith(fetch(request, { cache: "no-store" }));
    return;
  }

  event.respondWith(
    caches.match(url.pathname).then(function (cached) {
      if (cached) return cached;
      return fetch(request).then(function (response) {
        if (!response || response.status !== 200 || response.type !== "basic") {
          return response;
        }
        const clone = response.clone();
        caches.open(CACHE_NAME).then(function (cache) {
          cache.put(url.pathname, clone);
        });
        return response;
      });
    })
  );
});

self.importScripts("./service-worker-assets.js");

const scope = new URL(self.registration.scope);
const cachePrefix = `todowizard-app:${scope.pathname}:`;
const cacheName = `${cachePrefix}${self.assetsManifest.version}`;
const index = new URL("index.html", scope);
const assetRequests = new Map();

for (const asset of self.assetsManifest.assets) {
  const url = new URL(asset.url, scope);
  if (url.origin !== scope.origin || !url.pathname.startsWith(scope.pathname)) continue;
  const relativePath = url.pathname.slice(scope.pathname.length);
  if (/^(?:api|health)(?:\/|$)|^service-worker(?:[.-]|$)/i.test(relativePath)) continue;
  if (!/\.(?:wasm|html|js|json|css|dat|blat|dll|woff2?|png|svg|ico|webmanifest)$/i.test(relativePath)) continue;

  assetRequests.set(url.href, new Request(url, { integrity: asset.hash, cache: "reload" }));
}

self.addEventListener("install", (event) => {
  event.waitUntil(caches.open(cacheName).then((cache) => cache.addAll([...assetRequests.values()])));
});

self.addEventListener("activate", (event) => {
  event.waitUntil((async () => {
    const keys = await caches.keys();
    await Promise.all(keys.filter((key) => key.startsWith(cachePrefix) && key !== cacheName)
      .map((key) => caches.delete(key)));
    await self.clients.claim();
  })());
});

self.addEventListener("fetch", (event) => {
  if (event.request.method !== "GET") return;

  const url = new URL(event.request.url);
  const isAppNavigation = event.request.mode === "navigate" && url.origin === scope.origin &&
    (url.pathname === scope.pathname || url.pathname === index.pathname);
  const asset = assetRequests.get(isAppNavigation ? index.href : url.href);
  if (asset) {
    event.respondWith(caches.open(cacheName).then(async (cache) => await cache.match(asset) ?? fetch(asset)));
  }
});

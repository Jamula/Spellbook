self.importScripts('./service-worker-assets.js');

const cacheNamePrefix = 'spellbook-offline-';
const cacheName = `${cacheNamePrefix}${self.assetsManifest.version}`;
const shellUrl = new URL('index.html', self.registration.scope).href;
const offlineAssetPattern = /\.(?:blat|css|dat|dll|gif|html|ico|jpe?g|js|json|pdb|png|svg|ttf|wasm|webmanifest|woff2?)$/i;
const offlineAssetUrls = self.assetsManifest.assets
  .filter(asset => !/^(?:service-worker(?:-assets)?\.js)$/i.test(asset.url) && offlineAssetPattern.test(asset.url))
  .map(asset => new Request(new URL(asset.url, self.registration.scope), {
    cache: 'no-cache',
    integrity: asset.hash
  }));

self.addEventListener('install', event => event.waitUntil(onInstall()));
self.addEventListener('activate', event => event.waitUntil(onActivate()));
self.addEventListener('fetch', event => {
  const requestUrl = new URL(event.request.url);
  if (event.request.method !== 'GET' ||
      requestUrl.origin !== self.location.origin ||
      requestUrl.pathname.startsWith('/api/')) return;

  if (event.request.mode === 'navigate') {
    event.respondWith(onNavigate(event.request));
    return;
  }

  if (offlineAssetPattern.test(event.request.url)) {
    event.respondWith(onAsset(event.request));
  }
});

async function onInstall() {
  const cache = await caches.open(cacheName);
  await cache.addAll(offlineAssetUrls);
}

async function onActivate() {
  const cacheNames = await caches.keys();
  await Promise.all(cacheNames
    .filter(name => name.startsWith(cacheNamePrefix) && name !== cacheName)
    .map(name => caches.delete(name)));
  await self.clients.claim();
}

async function onNavigate(request) {
  const cache = await caches.open(cacheName);
  const cachedShell = await cache.match(shellUrl);
  if (cachedShell) return cachedShell;

  try {
    return await fetch(request);
  } catch {
    return new Response('Spellbook is unavailable offline.', {
      status: 503,
      headers: { 'Content-Type': 'text/plain; charset=utf-8' }
    });
  }
}

async function onAsset(request) {
  const cache = await caches.open(cacheName);
  return await cache.match(request, { ignoreSearch: true }) ?? fetch(request);
}

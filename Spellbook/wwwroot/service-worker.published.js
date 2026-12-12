self.importScripts('./service-worker-assets.js');

const cacheNamePrefix = 'spellbook-offline-';
const cacheName = `${cacheNamePrefix}${self.assetsManifest.version}`;
const shellUrl = new URL('index.html', self.registration.scope).href;
const workerUrl = new URL('service-worker.js', self.registration.scope).href;
// Unregistering leaves the current client controlled until it closes, so retire network handling too.
let retired = false;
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
  if (retired) return;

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
  if (cachedShell) {
    if (await isWorkerlessDeployment()) {
      try {
        const replacementShell = await fetch(request, { cache: 'no-store' });
        if (!replacementShell.ok ||
            !replacementShell.headers.get('content-type')?.toLowerCase().includes('text/html')) {
          return cachedShell;
        }
        retired = true;
        await caches.delete(cacheName);
        await self.registration.unregister();
        return replacementShell;
      } catch {
        return cachedShell;
      }
    }
    return cachedShell;
  }

  try {
    return await fetch(request);
  } catch {
    return new Response('Spellbook is unavailable offline.', {
      status: 503,
      headers: { 'Content-Type': 'text/plain; charset=utf-8' }
    });
  }
}

async function isWorkerlessDeployment() {
  const controller = new AbortController();
  const timeout = setTimeout(() => controller.abort(), 3000);
  try {
    const response = await fetch(workerUrl, { cache: 'no-store', signal: controller.signal });
    const contentType = response.headers.get('content-type')?.toLowerCase() ?? '';
    return response.ok && !contentType.includes('javascript');
  } catch {
    return false;
  } finally {
    clearTimeout(timeout);
  }
}

async function onAsset(request) {
  const cache = await caches.open(cacheName);
  return await cache.match(request, { ignoreSearch: true }) ?? fetch(request);
}

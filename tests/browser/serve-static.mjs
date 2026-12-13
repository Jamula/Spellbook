import { createServer } from 'node:http';
import { readFile } from 'node:fs/promises';
import { extname, resolve, sep } from 'node:path';

const root = resolve(process.env.SPELLBOOK_STATIC_ROOT ?? 'publish/wwwroot');
const port = Number(process.env.PORT ?? 4173);
const workerless = process.env.SPELLBOOK_TEST_WORKERLESS === '1';
const failReplacementShell = process.env.SPELLBOOK_TEST_WORKERLESS_FAIL_REPLACEMENT === '1';
let workerlessProbeSeen = false;
const types = new Map([
  ['.html', 'text/html; charset=utf-8'], ['.js', 'text/javascript; charset=utf-8'],
  ['.css', 'text/css; charset=utf-8'], ['.json', 'application/json; charset=utf-8'],
  ['.wasm', 'application/wasm'], ['.webmanifest', 'application/manifest+json'],
  ['.svg', 'image/svg+xml'], ['.png', 'image/png'], ['.ico', 'image/x-icon'],
]);

const serviceWorkerRegistration = '<script>if("serviceWorker"in navigator){window.addEventListener("load",()=>navigator.serviceWorker.register("service-worker.js").catch(error=>console.warn("Spellbook service worker registration failed.",error)))}</script>';
const workerlessMarker = '<meta name="spellbook-test-deployment" content="workerless"/>';
const workerlessScriptMarker = '\n/* spellbook-test-deployment: workerless */';

async function readIndex() {
  const body = await readFile(resolve(root, 'index.html'));
  return workerless
    ? Buffer.from(body.toString()
      .replace(serviceWorkerRegistration, '')
      .replace('</head>', `${workerlessMarker}</head>`))
    : body;
}

createServer(async (request, response) => {
  const pathname = decodeURIComponent(new URL(request.url, `http://${request.headers.host}`).pathname);
  const relativePath = pathname === '/' ? 'index.html' : pathname.slice(1);
  const file = resolve(root, relativePath);
  if (file !== root && !file.startsWith(root + sep)) {
    response.writeHead(403).end('Forbidden');
    return;
  }
  if (workerless && pathname === '/service-worker.js') {
    workerlessProbeSeen = true;
    response.writeHead(200, { 'content-type': 'text/html; charset=utf-8' });
    response.end(await readIndex());
    return;
  }
  if (workerless && failReplacementShell && workerlessProbeSeen && !extname(relativePath)) {
    workerlessProbeSeen = false;
    response.writeHead(503, { 'content-type': 'text/html; charset=utf-8' });
    response.end('<!doctype html><title>Temporary network failure</title>');
    return;
  }
  try {
    let body = relativePath === 'index.html' ? await readIndex() : await readFile(file);
    if (workerless && extname(file) === '.js') {
      body = Buffer.concat([body, Buffer.from(workerlessScriptMarker)]);
    }
    response.writeHead(200, { 'content-type': types.get(extname(file)) ?? 'application/octet-stream' });
    response.end(body);
  } catch {
    if (!extname(relativePath)) {
      response.writeHead(200, { 'content-type': 'text/html; charset=utf-8' });
      response.end(await readIndex());
    } else response.writeHead(404).end('Not found');
  }
}).listen(port, '127.0.0.1', () => console.log(`Serving ${root} at http://127.0.0.1:${port}`));

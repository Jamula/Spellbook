const http = require('node:http');
const fs = require('node:fs/promises');
const path = require('node:path');

const MIME_TYPES = new Map([
  ['.html', 'text/html; charset=utf-8'],
  ['.js', 'text/javascript; charset=utf-8'],
  ['.mjs', 'text/javascript; charset=utf-8'],
  ['.cjs', 'text/javascript; charset=utf-8'],
  ['.css', 'text/css; charset=utf-8'],
  ['.json', 'application/json; charset=utf-8'],
  ['.wasm', 'application/wasm'],
  ['.webmanifest', 'application/manifest+json'],
  ['.svg', 'image/svg+xml'],
  ['.png', 'image/png'],
  ['.ico', 'image/x-icon'],
  ['.txt', 'text/plain; charset=utf-8'],
]);

function shouldFallbackToIndex(pathname, relativePath) {
  if (pathname === '/api' || pathname.startsWith('/api/')) return false;
  return path.extname(relativePath) === '';
}

function createStaticSpaServer(siteDir) {
  const root = path.resolve(siteDir);
  const indexPath = path.join(root, 'index.html');

  return http.createServer(async (request, response) => {
    const method = request.method || 'GET';
    if (method !== 'GET' && method !== 'HEAD') {
      response.writeHead(405, { 'content-type': 'text/plain; charset=utf-8', allow: 'GET, HEAD' });
      response.end('Method not allowed');
      return;
    }

    let pathname;
    try {
      pathname = decodeURIComponent(new URL(request.url || '/', 'http://127.0.0.1').pathname);
    } catch {
      response.writeHead(400, { 'content-type': 'text/plain; charset=utf-8' });
      response.end('Bad request');
      return;
    }

    const stripped = pathname.replace(/^\/+/, '');
    const relativePath = stripped === '' ? 'index.html' : stripped;
    const filePath = path.resolve(root, relativePath);
    if (filePath !== root && !filePath.startsWith(root + path.sep)) {
      response.writeHead(403, { 'content-type': 'text/plain; charset=utf-8' });
      response.end('Forbidden');
      return;
    }

    try {
      const body = await fs.readFile(filePath);
      const contentType = MIME_TYPES.get(path.extname(filePath).toLowerCase()) || 'application/octet-stream';
      response.writeHead(200, { 'content-type': contentType });
      response.end(method === 'HEAD' ? undefined : body);
      return;
    } catch {
      if (shouldFallbackToIndex(pathname, relativePath)) {
        try {
          const indexBody = await fs.readFile(indexPath);
          response.writeHead(200, { 'content-type': 'text/html; charset=utf-8' });
          response.end(method === 'HEAD' ? undefined : indexBody);
          return;
        } catch {
          // Fall through to 404 when index.html is missing.
        }
      }
      response.writeHead(404, { 'content-type': 'text/plain; charset=utf-8' });
      response.end(method === 'HEAD' ? undefined : 'Not found');
    }
  });
}

if (require.main === module) {
  const siteDir = process.argv[2] || process.env.SPELLBOOK_SITE_DIR || path.resolve(__dirname, '../release-site/site');
  const port = Number(process.argv[3] || process.env.PORT || 4173);
  const server = createStaticSpaServer(siteDir);
  server.listen(port, '127.0.0.1', () => {
    console.log(`Serving ${path.resolve(siteDir)} at http://127.0.0.1:${port}`);
  });
}

module.exports = { createStaticSpaServer, shouldFallbackToIndex };

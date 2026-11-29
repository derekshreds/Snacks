'use strict';
// Serves the renderer's static files at snacks://app/. Only files under the configured roots
// with a known extension are served, each with an explicit Content-Type (ES modules fail to
// import without one). Extensionless routes fall back to index.html (single-page app).

const fs = require('node:fs/promises');
const path = require('node:path');

const MIME = Object.freeze({
  '.html': 'text/html; charset=utf-8',
  '.js': 'text/javascript; charset=utf-8',
  '.mjs': 'text/javascript; charset=utf-8',
  '.css': 'text/css; charset=utf-8',
  '.json': 'application/json; charset=utf-8',
  '.map': 'application/json; charset=utf-8',
  '.svg': 'image/svg+xml',
  '.png': 'image/png',
  '.jpg': 'image/jpeg',
  '.jpeg': 'image/jpeg',
  '.webp': 'image/webp',
  '.avif': 'image/avif',
  '.gif': 'image/gif',
  '.ico': 'image/x-icon',
  '.woff2': 'font/woff2',
  '.woff': 'font/woff',
  '.ttf': 'font/ttf',
  '.otf': 'font/otf',
  '.txt': 'text/plain; charset=utf-8',
  '.vtt': 'text/vtt; charset=utf-8',
  // WebAssembly.instantiateStreaming refuses any other type (JASSUB's libass builds under vendor/jassub/wasm/).
  '.wasm': 'application/wasm',
  '.webmanifest': 'application/manifest+json',
});

// Ported from the retired .NET host (SnacksPlayer.Host/Program.cs). 'self' is snacks://app; blob: is needed for MSE
// (media-src) and the hls.js worker; data: for small inline images. 'wasm-unsafe-eval' (styled subtitles) lets JASSUB compile
// WebAssembly and nothing else (no eval, no Function): its page module checks support by compiling a tiny module, and its
// worker (vendor/jassub/worker/worker.js, whose policy is this header) compiles libass. renderer/index.html mirrors it.
const CSP = [
  "default-src 'self'",
  "script-src 'self' 'wasm-unsafe-eval'",
  "style-src 'self' 'unsafe-inline'",
  "img-src 'self' data: blob:",
  "media-src 'self' blob:",
  "worker-src 'self' blob:",
  "connect-src 'self'",
  "font-src 'self'",
  "object-src 'none'",
  "frame-src 'none'",
  "frame-ancestors 'none'",
  "base-uri 'none'",
  "form-action 'self'",
].join('; ');

const BASE_HEADERS = Object.freeze({
  'X-Content-Type-Options': 'nosniff',
  'Referrer-Policy': 'no-referrer',
  'Cache-Control': 'no-cache',
});

function notFound() {
  return new Response('Not found', { status: 404, headers: { ...BASE_HEADERS, 'Content-Type': 'text/plain; charset=utf-8' } });
}

// Decodes and validates a URL pathname. Rejects encoded separators, NUL, backslashes and dot
// segments rather than normalising them.
function safeRelativePath(pathname) {
  if (typeof pathname !== 'string' || pathname.length > 1024 || !pathname.startsWith('/')) return null;
  if (/%(2f|5c|00)/i.test(pathname) || pathname.includes('\\') || pathname.includes('\0')) return null;
  let decoded;
  try { decoded = decodeURIComponent(pathname); } catch { return null; }
  if (decoded.includes('\0') || decoded.includes('\\')) return null;
  if (decoded === '/') return '';
  const parts = decoded.split('/').slice(1);
  // No empty, dot, dot-dot or hidden (".DS_Store") segments.
  if (parts.some(part => part === '' || part.startsWith('.'))) return null;
  return parts.join('/');
}

/**
 * @param {object} options
 * @param {string[]} options.roots  directories searched in order (an overlay first, then renderer/)
 */
function createStaticHandler({ roots }) {
  const resolvedRoots = roots.map(root => path.resolve(root));
  let realRoots = null;

  async function realRootsOnce() {
    if (!realRoots) realRoots = await Promise.all(resolvedRoots.map(root => fs.realpath(root).catch(() => root)));
    return realRoots;
  }

  // Finds a regular file under one of the roots; symlinks may not escape their root.
  async function find(relative) {
    const reals = await realRootsOnce();
    for (let i = 0; i < resolvedRoots.length; i++) {
      const root = resolvedRoots[i];
      const candidate = path.resolve(root, relative);
      if (candidate !== root && !candidate.startsWith(root + path.sep)) continue;
      try {
        const real = await fs.realpath(candidate);
        if (!real.startsWith(reals[i] + path.sep)) continue;
        const stat = await fs.stat(real);
        if (stat.isFile()) return real;
      } catch { /* try the next root */ }
    }
    return null;
  }

  return async function serveStatic(request, url) {
    const method = request.method.toUpperCase();
    if (method !== 'GET' && method !== 'HEAD') return new Response(null, { status: 405, headers: BASE_HEADERS });
    const relative = safeRelativePath(url.pathname);
    if (relative === null) return notFound();

    let file = null;
    const extension = path.extname(relative).toLowerCase();
    if (relative === '' || relative === 'index.html') file = await find('index.html');
    else if (extension) {
      if (!Object.hasOwn(MIME, extension)) return notFound();
      file = await find(relative);
    } else {
      // Extensionless application route → the single-page app document.
      file = await find('index.html');
    }
    if (!file) return notFound();

    const type = MIME[path.extname(file).toLowerCase()];
    const headers = { ...BASE_HEADERS, 'Content-Type': type };
    if (type.startsWith('text/html') || type.startsWith('text/javascript')) headers['Content-Security-Policy'] = CSP;
    if (method === 'HEAD') return new Response(null, { status: 200, headers });
    const bytes = await fs.readFile(file);
    headers['Content-Length'] = String(bytes.byteLength);
    return new Response(bytes, { status: 200, headers });
  };
}

module.exports = { createStaticHandler, safeRelativePath, MIME, CSP };

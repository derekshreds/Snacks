'use strict';
// Static renderer files at snacks://app and the protocol request router.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');
const { createStaticHandler, safeRelativePath, CSP } = require('../electron/static.cjs');
const { createRequestHandler } = require('../electron/protocol.cjs');

async function fixture() {
  const base = await fs.mkdtemp(path.join(os.tmpdir(), 'snacks-static-test-'));
  const renderer = path.join(base, 'renderer');
  const overlay = path.join(base, 'overlay');
  await fs.mkdir(path.join(renderer, 'js'), { recursive: true });
  await fs.mkdir(path.join(renderer, 'vendor', 'lit-html', 'directives'), { recursive: true });
  await fs.mkdir(overlay, { recursive: true });
  await fs.writeFile(path.join(renderer, 'index.html'), '<!doctype html><title>renderer</title>');
  await fs.writeFile(path.join(renderer, 'js', 'main.js'), 'export const x = 1;');
  await fs.writeFile(path.join(renderer, 'js', 'mod.mjs'), 'export const y = 2;');
  await fs.writeFile(path.join(renderer, 'vendor', 'lit-html', 'directives', 'repeat.js'), "import '../lit-html.js';");
  await fs.writeFile(path.join(renderer, 'style.css'), ':root{}');
  await fs.writeFile(path.join(renderer, '.env'), 'SECRET=1');
  await fs.writeFile(path.join(renderer, 'notes.exe'), 'MZ');
  await fs.writeFile(path.join(base, 'outside.js'), 'leak');
  await fs.symlink(path.join(base, 'outside.js'), path.join(renderer, 'js', 'link.js'));
  await fs.writeFile(path.join(overlay, 'index.html'), '<!doctype html><title>overlay</title>');
  return { base, renderer, overlay };
}

const get = (serve, pathname, method = 'GET') => serve(new Request(`snacks://app${pathname}`, { method }), new URL(`snacks://app${pathname}`));

test('serves files with explicit MIME types, nosniff and the CSP on documents and scripts', async () => {
  const { base, renderer } = await fixture();
  try {
    const serve = createStaticHandler({ roots: [renderer] });
    for (const [pathname, type] of [
      ['/', 'text/html; charset=utf-8'], ['/index.html', 'text/html; charset=utf-8'], ['/js/main.js', 'text/javascript; charset=utf-8'],
      ['/js/mod.mjs', 'text/javascript; charset=utf-8'], ['/style.css', 'text/css; charset=utf-8'],
      ['/vendor/lit-html/directives/repeat.js', 'text/javascript; charset=utf-8'],
    ]) {
      const response = await get(serve, pathname);
      assert.equal(response.status, 200, pathname);
      assert.equal(response.headers.get('content-type'), type, pathname);
      assert.equal(response.headers.get('x-content-type-options'), 'nosniff');
    }
    const index = await get(serve, '/');
    assert.equal(index.headers.get('content-security-policy'), CSP);
    assert.match(CSP, /default-src 'self'/);
    assert.match(CSP, /frame-ancestors 'none'/);
    assert.match(await index.text(), /renderer/);
    const head = await get(serve, '/js/main.js', 'HEAD');
    assert.equal(head.status, 200);
    assert.equal((await head.arrayBuffer()).byteLength, 0);
    assert.equal((await get(serve, '/js/main.js', 'POST')).status, 405);
  } finally { await fs.rm(base, { recursive: true, force: true }); }
});

test('traversal, encoded separators, hidden files, unknown types and symlink escapes are refused', async () => {
  const { base, renderer } = await fixture();
  try {
    const serve = createStaticHandler({ roots: [renderer] });
    for (const pathname of ['/js%2fmain.js', '/js%5cmain.js', '/js/%00main.js', '/.env', '/notes.exe', '/js/link.js', '/missing.js', '/js//main.js']) {
      assert.equal((await get(serve, pathname)).status, 404, pathname);
    }
    for (const value of ['/%2e%2e/outside.js', '/a/%2E%2E/b', '/..%2fx', '/a\\b', '/%zz']) assert.equal(safeRelativePath(value), null, value);
    assert.equal(safeRelativePath('/vendor/lit-html/lit-html.js'), 'vendor/lit-html/lit-html.js');
  } finally { await fs.rm(base, { recursive: true, force: true }); }
});

test('extensionless routes fall back to index.html; overlay roots shadow the renderer', async () => {
  const { base, renderer, overlay } = await fixture();
  try {
    const serve = createStaticHandler({ roots: [renderer] });
    const route = await get(serve, '/movies/42');
    assert.equal(route.status, 200);
    assert.match(await route.text(), /renderer/);
    const layered = createStaticHandler({ roots: [overlay, renderer] });
    assert.match(await (await get(layered, '/')).text(), /overlay/);
    assert.equal((await get(layered, '/js/main.js')).status, 200, 'falls through to the renderer');
  } finally { await fs.rm(base, { recursive: true, force: true }); }
});

test('the protocol router sends only /api/media/v1 to the proxy and hides internal errors', async () => {
  const seen = [];
  const handler = createRequestHandler({
    serveStatic: async (_request, url) => { if (url.pathname === '/boom') throw new Error('/secret/path'); return new Response('static'); },
    proxy: { handle: async request => { seen.push(new URL(request.url).pathname); return new Response('proxied'); } },
  });
  const call = url => handler(new Request(url));
  assert.equal(await (await call('snacks://app/api/media/v1/home')).text(), 'proxied');
  assert.equal((await call('snacks://app/api/other/thing')).status, 404);
  assert.equal((await call('snacks://app/api')).status, 404);
  assert.equal((await call('snacks://evil/index.html')).status, 404);
  assert.equal(await (await call('snacks://app/index.html')).text(), 'static');
  const boom = await call('snacks://app/boom');
  assert.equal(boom.status, 500);
  assert.equal((await boom.text()).includes('secret'), false);
  assert.deepEqual(seen, ['/api/media/v1/home']);
});

test('script-src adds only \'wasm-unsafe-eval\' (JASSUB), in the header CSP and index.html\'s alike; .wasm is application/wasm', async () => {
  const directive = (policy, name) => policy.split(';').map(part => part.trim()).find(part => part.split(/\s+/)[0] === name);
  const html = await fs.readFile(path.join(__dirname, '..', 'renderer', 'index.html'), 'utf8');
  const meta = /<meta http-equiv="Content-Security-Policy" content="([^"]+)">/.exec(html)[1];
  for (const [where, policy] of [['header', CSP], ['index.html', meta]]) {
    assert.equal(directive(policy, 'script-src'), "script-src 'self' 'wasm-unsafe-eval'", where);
    assert.equal(policy.split("'wasm-unsafe-eval'").length, 2, `${where}: in script-src only`);
    assert.doesNotMatch(policy, /'unsafe-eval'|'strict-dynamic'|https?:|\*/, `${where}: nothing else loosened`);
    assert.equal(directive(policy, 'worker-src'), "worker-src 'self' blob:", `${where}: JASSUB's worker is a vendored module ('self')`);
    assert.equal(directive(policy, 'connect-src'), "connect-src 'self'", `${where}: its wasm and fonts come from snacks://app`);
    assert.equal(directive(policy, 'default-src'), "default-src 'self'", where);
  }
  const { base, renderer } = await fixture();
  try {
    await fs.mkdir(path.join(renderer, 'vendor', 'jassub', 'wasm'), { recursive: true });
    await fs.mkdir(path.join(renderer, 'vendor', 'jassub', 'worker'), { recursive: true });
    await fs.writeFile(path.join(renderer, 'vendor', 'jassub', 'wasm', 'jassub-worker.wasm'), Buffer.from([0, 0x61, 0x73, 0x6d, 1, 0, 0, 0]));
    await fs.writeFile(path.join(renderer, 'vendor', 'jassub', 'worker', 'worker.js'), 'export {};');
    const serve = createStaticHandler({ roots: [renderer] });
    const wasm = await get(serve, '/vendor/jassub/wasm/jassub-worker.wasm');
    assert.equal(wasm.status, 200);
    assert.equal(wasm.headers.get('content-type'), 'application/wasm', 'WebAssembly.instantiateStreaming refuses any other type');
    assert.equal(wasm.headers.get('x-content-type-options'), 'nosniff');
    assert.deepEqual([...new Uint8Array(await wasm.arrayBuffer())], [0, 0x61, 0x73, 0x6d, 1, 0, 0, 0]);
    // A dedicated worker's policy is its script's response header: the worker compiles libass under this CSP.
    assert.equal((await get(serve, '/vendor/jassub/worker/worker.js')).headers.get('content-security-policy'), CSP);
  } finally { await fs.rm(base, { recursive: true, force: true }); }
});

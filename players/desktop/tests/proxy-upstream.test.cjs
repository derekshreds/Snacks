'use strict';
// The snacks://app API proxy against a fake upstream: auth injection, 401 refresh, header and
// MIME filtering, size caps, redirects, cancellation, supersede and timeouts.
const test = require('node:test');
const assert = require('node:assert/strict');
const { createHarness } = require('./shell-fixtures/harness.cjs');

const SID = 'ps_abcdefgh1234';
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
const last = (upstream, predicate = () => true) => upstream.requests.filter(predicate).at(-1);

// Scripts one upstream path with a raw handler.
function script(upstream, pathname, handler) {
  const previous = upstream.options.override;
  upstream.options.override = (req, res, url) => {
    if (url.pathname === `/api/media/v1/${pathname}`) { handler(req, res, url); return true; }
    return previous ? previous(req, res, url) : false;
  };
}

test('injects the active profile token, strips renderer credentials and never returns tokens', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    const response = await h.call('/api/media/v1/home', {
      headers: { Cookie: 'a=b', Authorization: 'Bearer forged', 'X-Forwarded-For': '10.0.0.9', 'X-Api-Key': 'k', Accept: 'application/json', 'If-None-Match': '"x"' },
    });
    assert.equal(response.status, 200);
    const seen = last(h.upstream, r => r.path.endsWith('/home'));
    assert.match(seen.authorization, /^Bearer at_[0-9a-f]+$/);
    assert.ok(h.upstream.accessTokens.has(seen.authorization.slice(7)));
    assert.equal(seen.cookie, null);
    assert.equal(seen.forwarded, null);
    assert.equal(seen.ifNoneMatch, '"x"');
    const text = await response.text();
    for (const token of h.upstream.issued) assert.equal(text.includes(token), false);
    assert.equal(response.headers.get('x-content-type-options'), 'nosniff');
    assert.equal(response.headers.get('content-security-policy'), "default-src 'none'; sandbox");
    assert.equal(response.headers.get('etag'), '"home-1"');
    assert.equal(JSON.stringify([...response.headers]).includes('at_'), false);
  } finally { await h.close(); }
});

test('renderer requests to /auth/* and /profiles get 403 and never reach the server', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    const before = h.upstream.requests.length;
    for (const [path, method] of [['auth/login', 'POST'], ['auth/token', 'POST'], ['auth/logout', 'POST'], ['profiles', 'GET'], ['profiles/1', 'GET']]) {
      const response = await h.call(`/api/media/v1/${path}`, { method, headers: { 'Content-Type': 'application/json' }, body: method === 'POST' ? '{}' : undefined });
      assert.equal(response.status, 403, path);
      assert.equal((await response.json()).error, 'forbidden');
    }
    assert.equal(h.upstream.requests.length, before);
  } finally { await h.close(); }
});

test('unknown routes, bad queries, traversal and foreign origins are refused before the network', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    const before = h.upstream.requests.length;
    for (const [path, status] of [
      ['/api/media/v1/admin', 404], ['/api/media/v1/items?admin=1', 400], ['/api/media/v1/items?take=500', 400],
      ['/api/media/v1/items/%252e%252e/me', 404], ['/api/media/v1/items/1%2F2', 404], ['/api/other', 404],
    ]) assert.equal((await h.call(path)).status, status, path);
    assert.equal((await h.call('/api/media/v1/home', { headers: { Origin: 'https://evil.test' } })).status, 403);
    assert.equal((await h.call('/api/media/v1/home', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{}' })).status, 405);
    assert.equal(h.upstream.requests.length, before);
  } finally { await h.close(); }
});

test('without a server or an active profile nothing is proxied', async () => {
  const h = await createHarness();
  try {
    assert.equal((await h.call('/api/media/v1/home')).status, 503);
    await h.accounts.connect(h.upstream.url);
    const response = await h.call('/api/media/v1/home');
    assert.equal(response.status, 401);
    assert.equal(h.upstream.requests.filter(r => r.path.endsWith('/home')).length, 0);
    // The one public route works without a profile and without credentials.
    const server = await h.call('/api/media/v1/server');
    assert.equal(server.status, 200);
    assert.equal(last(h.upstream, r => r.path.endsWith('/server')).authorization, null);
  } finally { await h.close(); }
});

test('an expired access token is refreshed once and the request retried', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    h.upstream.expireAccessTokens();
    const response = await h.call('/api/media/v1/me');
    assert.equal(response.status, 200);
    assert.equal((await response.json()).username, 'alice');
    const paths = h.upstream.requests.slice(-3).map(r => `${r.method} ${r.path.replace('/api/media/v1/', '')}`);
    assert.deepEqual(paths, ['GET me', 'POST auth/token', 'GET me']);
    assert.equal(h.proxy.stats().refreshed, 1);
    assert.equal(h.events.length, 0);
  } finally { await h.close(); }
});

test('concurrent 401s share one refresh', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    h.upstream.expireAccessTokens();
    const responses = await Promise.all([1, 2, 3, 4].map(() => h.call('/api/media/v1/home')));
    assert.deepEqual(responses.map(r => r.status), [200, 200, 200, 200]);
    assert.equal(h.upstream.requests.filter(r => r.path.endsWith('/auth/token')).length, 1);
  } finally { await h.close(); }
});

test('a revoked device ends the session: 401, auth-required, stored token removed', async () => {
  const h = await createHarness();
  try {
    const profile = await h.signInAlice();
    assert.equal(h.credentials.files.size, 1);
    h.upstream.expireAccessTokens();
    h.upstream.revokeAll();
    const response = await h.call('/api/media/v1/home');
    assert.equal(response.status, 401);
    assert.deepEqual(h.events, [{ type: 'auth-required', profileKey: profile.key }]);
    assert.equal(h.credentials.files.size, 0);
    assert.equal(h.accounts.getState().activeProfileKey, null);
    // A second 401 does not repeat the event.
    await h.call('/api/media/v1/home');
    assert.equal(h.events.length, 1);
  } finally { await h.close(); }
});

test('PIN profiles are never refreshed silently: a 401 asks for the PIN', async () => {
  const h = await createHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const kid = h.accounts.getState().profiles.find(p => p.displayName === 'Kid');
    await h.accounts.activate(kid.key, '1234');
    h.upstream.expireAccessTokens();
    const tokenCalls = h.upstream.requests.filter(r => r.path.endsWith('/auth/token')).length;
    const response = await h.call('/api/media/v1/home');
    assert.equal(response.status, 401);
    assert.equal(h.upstream.requests.filter(r => r.path.endsWith('/auth/token')).length, tokenCalls);
    assert.deepEqual(h.events, [{ type: 'auth-required', profileKey: kid.key }]);
  } finally { await h.close(); }
});

test('a PIN added to the active profile: the refresh answers pin_required, the profile becomes a PIN profile', async () => {
  const h = await createHarness();
  try {
    const profile = await h.signInAlice();
    assert.equal(profile.hasPin, false);
    h.upstream.setPin(1, '2468');
    h.upstream.expireAccessTokens();
    const response = await h.call('/api/media/v1/home');
    assert.equal(response.status, 401);
    assert.deepEqual(h.events, [{ type: 'auth-required', profileKey: profile.key }]);
    const state = h.accounts.getState();
    assert.equal(state.activeProfileKey, null);
    assert.equal(state.profiles[0].hasPin, true, 'the renderer shows the PIN pad, not a sign-in');
    assert.equal(state.profiles[0].remembered, true, 'the device stays signed in');
    await assert.rejects(h.accounts.activate(profile.key), { code: 'pin_required' });
    await h.accounts.activate(profile.key, '2468');
    assert.equal((await h.call('/api/media/v1/home')).status, 200);
  } finally { await h.close(); }
});

test('upstream redirects are refused (502) and never followed', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    script(h.upstream, 'me', (_req, res) => { res.writeHead(302, { Location: 'http://127.0.0.1:1/steal' }); res.end(); });
    const response = await h.call('/api/media/v1/me');
    assert.equal(response.status, 502);
    assert.equal((await response.json()).error, 'bad_response');
    assert.equal(h.upstream.requests.filter(r => r.path === '/steal').length, 0);
  } finally { await h.close(); }
});

test('only allow-listed response headers pass; Set-Cookie and hop-by-hop headers are stripped', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    script(h.upstream, 'libraries', (_req, res) => {
      res.writeHead(200, {
        'Content-Type': 'application/json', 'Set-Cookie': 'session=1', Connection: 'keep-alive', 'Keep-Alive': 'timeout=5',
        'X-Powered-By': 'x', 'Access-Control-Allow-Origin': '*', 'Retry-After': '3', ETag: '"lib"', 'Cache-Control': 'public, max-age=60',
      });
      res.end('{"items":[]}');
    });
    const response = await h.call('/api/media/v1/libraries');
    assert.equal(response.status, 200);
    for (const name of ['set-cookie', 'connection', 'keep-alive', 'x-powered-by', 'access-control-allow-origin']) assert.equal(response.headers.get(name), null, name);
    assert.equal(response.headers.get('etag'), '"lib"');
    assert.equal(response.headers.get('retry-after'), '3');
    // JSON is never cached by the shell, whatever the server says.
    assert.equal(response.headers.get('cache-control'), 'no-store');
    assert.equal(last(h.upstream, r => r.path.endsWith('/libraries')).authorization.startsWith('Bearer at_'), true);
  } finally { await h.close(); }
});

test('responses with an unexpected MIME type are refused', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    script(h.upstream, 'home', (_req, res) => { res.writeHead(200, { 'Content-Type': 'text/html' }); res.end('<script>alert(1)</script>'); });
    const sha = 'b'.repeat(64);
    script(h.upstream, `artwork/${sha}`, (_req, res) => { res.writeHead(200, { 'Content-Type': 'image/svg+xml' }); res.end('<svg/>'); });
    assert.equal((await h.call('/api/media/v1/home')).status, 502);
    assert.equal((await h.call(`/api/media/v1/artwork/${sha}?w=342`)).status, 502);
  } finally { await h.close(); }
});

test('artwork keeps its immutable caching headers', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    const response = await h.call(`/api/media/v1/artwork/${'c'.repeat(64)}?w=500`);
    assert.equal(response.status, 200);
    assert.equal(response.headers.get('content-type'), 'image/jpeg');
    assert.equal(response.headers.get('cache-control'), 'private, max-age=31536000, immutable');
    const seen = h.fetchLog.at(-1);
    assert.equal(seen.init.cache, 'default');
    assert.equal(seen.init.redirect, 'manual');
    assert.equal(seen.init.credentials, 'omit');
  } finally { await h.close(); }
});

test('size caps: declared and streamed bodies beyond the limit are refused', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    script(h.upstream, 'home', (_req, res) => { res.writeHead(200, { 'Content-Type': 'application/json', 'Content-Length': 6 * 1024 * 1024 }); res.end(); });
    assert.equal((await h.call('/api/media/v1/home')).status, 502);
    // No Content-Length: the stream is cut off once it passes 5 MB.
    script(h.upstream, 'me', (_req, res) => {
      res.writeHead(200, { 'Content-Type': 'application/json' });
      const chunk = Buffer.alloc(1024 * 1024, 32);
      for (let i = 0; i < 6; i++) res.write(chunk);
      res.end();
    });
    const streamed = await h.call('/api/media/v1/me');
    assert.equal(streamed.status, 200);
    await assert.rejects(streamed.arrayBuffer());
    // Previews: a range of a file whose total exceeds 12 MB is refused.
    const key = 'p'.repeat(32);
    script(h.upstream, `previews/${key}.mp4`, (_req, res) => {
      res.writeHead(206, { 'Content-Type': 'video/mp4', 'Content-Range': `bytes 0-3/${13 * 1024 * 1024}`, 'Content-Length': 4 });
      res.end('ftyp');
    });
    assert.equal((await h.call(`/api/media/v1/previews/${key}.mp4`, { headers: { Range: 'bytes=0-3' } })).status, 502);
    const sha = 'd'.repeat(64);
    script(h.upstream, `artwork/${sha}`, (_req, res) => { res.writeHead(200, { 'Content-Type': 'image/png', 'Content-Length': 9 * 1024 * 1024 }); res.end(); });
    assert.equal((await h.call(`/api/media/v1/artwork/${sha}`)).status, 502);
  } finally { await h.close(); }
});

test('error envelopes pass through with their code and Retry-After; non-JSON errors are normalised', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    script(h.upstream, 'playback/sessions', (_req, res) => {
      res.writeHead(429, { 'Content-Type': 'application/json', 'Retry-After': '7' });
      res.end(JSON.stringify({ error: 'stream_limit', message: 'Too many streams.', activeSessions: [] }));
    });
    const limited = await h.call('/api/media/v1/playback/sessions', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"itemId":42}' });
    assert.equal(limited.status, 429);
    assert.equal(limited.headers.get('retry-after'), '7');
    assert.deepEqual(await limited.json(), { error: 'stream_limit', message: 'Too many streams.', activeSessions: [] });
    script(h.upstream, 'libraries', (_req, res) => { res.writeHead(503, { 'Content-Type': 'text/html', 'Retry-After': '5' }); res.end('<h1>busy</h1>'); });
    const busy = await h.call('/api/media/v1/libraries');
    assert.equal(busy.status, 503);
    assert.equal(busy.headers.get('content-type'), 'application/json; charset=utf-8');
    assert.deepEqual(await busy.json(), { error: 'capacity', message: 'The Snacks server could not complete this request.', retryAfterSeconds: 5 });
    script(h.upstream, 'me', (_req, res) => { res.writeHead(500, { 'Content-Type': 'text/plain' }); res.end('stack trace /srv/app'); });
    const broken = await h.call('/api/media/v1/me');
    assert.equal(broken.status, 500);
    assert.deepEqual(await broken.json(), { error: 'bad_response', message: 'The Snacks server could not complete this request.' });
  } finally { await h.close(); }
});

test('request bodies: JSON only, at most 64 KB, forwarded verbatim', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    const body = '{"positionSeconds":12.5,"state":"playing"}';
    const ok = await h.call(`/api/media/v1/playback/sessions/${SID}/progress`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body });
    assert.equal(ok.status, 200);
    assert.deepEqual((await ok.json()).echo, JSON.parse(body));
    assert.equal(last(h.upstream, r => r.path.endsWith('/progress')).contentType, 'application/json');
    const before = h.upstream.requests.length;
    assert.equal((await h.call(`/api/media/v1/playback/sessions/${SID}/progress`, { method: 'POST', headers: { 'Content-Type': 'text/plain' }, body })).status, 415);
    assert.equal((await h.call(`/api/media/v1/playback/sessions/${SID}/progress`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{nope' })).status, 400);
    assert.equal((await h.call(`/api/media/v1/playback/sessions/${SID}/progress`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ x: 'y'.repeat(70 * 1024) }) })).status, 413);
    assert.equal((await h.call('/api/media/v1/items/4/state', { method: 'PUT' })).status, 400);
    assert.equal(h.upstream.requests.length, before);
  } finally { await h.close(); }
});

test('Range: one bytes range on media routes only', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    script(h.upstream, `playback/sessions/${SID}/file`, (req, res) => {
      res.writeHead(206, { 'Content-Type': 'video/mp4', 'Content-Range': 'bytes 2-3/8', 'Content-Length': 2, 'Accept-Ranges': 'bytes' });
      res.end(req.method === 'HEAD' ? undefined : Buffer.from([3, 4]));
    });
    const partial = await h.call(`/api/media/v1/playback/sessions/${SID}/file`, { headers: { Range: 'bytes=2-3' } });
    assert.equal(partial.status, 206);
    assert.equal(partial.headers.get('content-range'), 'bytes 2-3/8');
    assert.equal(partial.headers.get('accept-ranges'), 'bytes');
    assert.deepEqual([...new Uint8Array(await partial.arrayBuffer())], [3, 4]);
    assert.equal(last(h.upstream, r => r.path.endsWith('/file')).range, 'bytes=2-3');
    const head = await h.call(`/api/media/v1/playback/sessions/${SID}/file`, { method: 'HEAD' });
    assert.equal(head.headers.get('content-type'), 'video/mp4');
    assert.equal(head.headers.get('content-length'), '2');
    assert.equal((await head.arrayBuffer()).byteLength, 0);
    const before = h.upstream.requests.length;
    assert.equal((await h.call(`/api/media/v1/playback/sessions/${SID}/file`, { headers: { Range: 'bytes=0-1,4-5' } })).status, 400);
    assert.equal((await h.call('/api/media/v1/home', { headers: { Range: 'bytes=0-1' } })).status, 400);
    assert.equal(h.upstream.requests.length, before);
  } finally { await h.close(); }
});

test('compressed upstream bodies are decoded and their encoded Content-Length is dropped', async () => {
  const { gzipSync } = require('node:zlib');
  const h = await createHarness();
  try {
    await h.signInAlice();
    const json = JSON.stringify({ items: Array.from({ length: 500 }, (_, i) => ({ id: i + 1, title: `Title ${i}` })) });
    const packed = gzipSync(json);
    script(h.upstream, 'libraries', (_req, res) => {
      res.writeHead(200, { 'Content-Type': 'application/json', 'Content-Encoding': 'gzip', 'Content-Length': packed.length });
      res.end(packed);
    });
    const response = await h.call('/api/media/v1/libraries');
    assert.equal(response.status, 200);
    assert.equal(response.headers.get('content-length'), null);
    assert.equal(response.headers.get('content-encoding'), null);
    assert.equal(await response.text(), json);
  } finally { await h.close(); }
});

test('304 Not Modified passes through with its ETag and no body', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    script(h.upstream, 'home', (_req, res) => { res.writeHead(304, { ETag: '"home-1"' }); res.end(); });
    const response = await h.call('/api/media/v1/home', { headers: { 'If-None-Match': '"home-1"' } });
    assert.equal(response.status, 304);
    assert.equal(response.headers.get('etag'), '"home-1"');
  } finally { await h.close(); }
});

test('playlists are validated: foreign URIs are refused', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    script(h.upstream, `playback/sessions/${SID}/master.m3u8`, (_req, res) => {
      res.writeHead(200, { 'Content-Type': 'application/vnd.apple.mpegurl' });
      res.end('#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\nhttps://evil.test/index.m3u8\n');
    });
    assert.equal((await h.call(`/api/media/v1/playback/sessions/${SID}/master.m3u8`)).status, 502);
    script(h.upstream, `playback/sessions/${SID}/video/v0/plan1/index.m3u8`, (_req, res) => {
      res.writeHead(200, { 'Content-Type': 'application/vnd.apple.mpegurl' });
      res.end('#EXTM3U\n#EXT-X-MAP:URI="init.mp4"\n#EXTINF:2,\n0.m4s\n#EXT-X-ENDLIST\n');
    });
    const good = await h.call(`/api/media/v1/playback/sessions/${SID}/video/v0/plan1/index.m3u8`);
    assert.equal(good.status, 200);
    assert.match(await good.text(), /0\.m4s/);
  } finally { await h.close(); }
});

test('cancelling a streamed body aborts the upstream request (cancel wrapper)', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    script(h.upstream, `playback/sessions/${SID}/file`, (_req, res) => {
      res.writeHead(206, { 'Content-Type': 'video/mp4', 'Content-Range': 'bytes 0-999999999/1000000000' });
      const chunk = Buffer.alloc(64 * 1024);
      const timer = setInterval(() => res.write(chunk), 5);
      res.on('close', () => clearInterval(timer));
    });
    const response = await h.call(`/api/media/v1/playback/sessions/${SID}/file`, { headers: { Range: 'bytes=0-' } });
    const reader = response.body.getReader();
    await reader.read();
    await reader.cancel();
    for (let i = 0; i < 50 && !last(h.upstream, r => r.path.endsWith('/file')).done; i++) await sleep(20);
    const record = last(h.upstream, r => r.path.endsWith('/file'));
    assert.equal(record.closedEarly, true);
    assert.equal(h.proxy.stats().cancels, 1);
    assert.equal(h.proxy.stats().inflight, 0);
  } finally { await h.close(); }
});

test('a newer segment request supersedes an older one still waiting for headers; init and media do not', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    const held = [];
    h.upstream.options.override = (req, res, url) => {
      const m = /\/video\/v0\/p1\/(init\.mp4|\d+\.m4s)$/.exec(url.pathname);
      if (!m) return false;
      held.push(m[1]);
      setTimeout(() => { if (!res.destroyed) { res.writeHead(200, { 'Content-Type': 'video/iso.segment' }); res.end('seg'); } }, 400);
      return true;
    };
    const base = `/api/media/v1/playback/sessions/${SID}/video/v0/p1`;
    const init = h.call(`${base}/init.mp4`);
    const first = h.call(`${base}/0.m4s`);
    await sleep(50);
    const second = h.call(`${base}/9.m4s`);
    const [initResponse, firstResponse, secondResponse] = await Promise.all([init, first, second]);
    assert.equal(initResponse.status, 200, 'init runs alongside the media fragment');
    assert.equal(firstResponse.status, 503);
    assert.equal(firstResponse.headers.get('retry-after'), '0');
    assert.equal(secondResponse.status, 200);
    assert.equal(await secondResponse.text(), 'seg');
    assert.equal(h.proxy.stats().superseded, 1);
    const firstRecord = h.upstream.requests.find(r => r.path.endsWith('/0.m4s'));
    assert.equal(firstRecord.closedEarly, true);
    // Other sessions and the audio stream are independent.
    const other = h.call(`/api/media/v1/playback/sessions/ps_zzzzzzzz9999/video/v0/p1/1.m4s`);
    const audio = h.call(`/api/media/v1/playback/sessions/${SID}/audio/1/p1/1.m4s`);
    await h.call(`${base}/2.m4s`).then(r => r.text());
    assert.equal((await other).status, 200);
    assert.notEqual((await audio).status, 503);
  } finally { await h.close(); }
});

test('per-segment init: proxied with the session binding; a newer init/{n} supersedes an older one, never a media segment', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    h.upstream.options.override = (req, res, url) => {
      const m = /\/video\/v0\/p1\/(init\/\d+\.mp4|\d+\.m4s)$/.exec(url.pathname);
      if (!m) return false;
      setTimeout(() => { if (!res.destroyed) { res.writeHead(200, { 'Content-Type': 'video/mp4' }); res.end('init-or-seg'); } }, 300);
      return true;
    };
    const base = `/api/media/v1/playback/sessions/${SID}/video/v0/p1`;
    const first = h.call(`${base}/init/3.mp4`);
    const media = h.call(`${base}/3.m4s`);
    await sleep(50);
    const second = h.call(`${base}/init/7.mp4`);
    const [firstResponse, mediaResponse, secondResponse] = await Promise.all([first, media, second]);
    assert.equal(firstResponse.status, 503, 'the abandoned init request frees its socket');
    assert.equal(mediaResponse.status, 200, 'the media fragment loader is independent');
    assert.equal(secondResponse.status, 200);
    assert.equal(await secondResponse.text(), 'init-or-seg');
    const forwarded = h.upstream.requests.find((r) => r.path.endsWith('/init/7.mp4'));
    assert.ok(forwarded.authorization?.startsWith('Bearer '), 'the access token is injected');
    // The playlist that names them passes validation (same session only).
    assert.equal((await h.call(`/api/media/v1/playback/sessions/${SID}/video/v0/p1/init/x.mp4`)).status, 404);
  } finally { await h.close(); }
});

test('timeouts: waiting for headers is bounded (504), idle streams are cut', async () => {
  const h = await createHarness({ limits: { json: { headersMs: 150, totalMs: 1000 }, media: { idleMs: 150 } } });
  try {
    await h.signInAlice();
    script(h.upstream, 'libraries', () => { /* never answers */ });
    const slow = await h.call('/api/media/v1/libraries');
    assert.equal(slow.status, 504);
    const record = h.upstream.requests.filter(r => r.path.endsWith('/libraries')).at(-1);
    for (let i = 0; i < 50 && !record.done; i++) await sleep(20);
    assert.equal(record.done, true, 'the upstream request was aborted');
    script(h.upstream, `playback/sessions/${SID}/file`, (_req, res) => {
      res.writeHead(200, { 'Content-Type': 'video/mp4' });
      res.write(Buffer.alloc(10));
    });
    const stalled = await h.call(`/api/media/v1/playback/sessions/${SID}/file`);
    assert.equal(stalled.status, 200);
    await assert.rejects(stalled.arrayBuffer());
    assert.ok(h.proxy.stats().timeouts >= 2);
  } finally { await h.close(); }
});

test('switching profile aborts the previous profile\'s in-flight requests', async () => {
  const h = await createHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: false });
    const kid = h.accounts.getState().profiles.find(p => p.displayName === 'Kid');
    script(h.upstream, 'libraries', () => { /* hangs until aborted */ });
    const pending = h.call('/api/media/v1/libraries');
    await sleep(50);
    await h.accounts.activate(kid.key, '1234');
    const response = await pending;
    assert.equal(response.status, 409);
    assert.equal((await response.json()).error, 'profile_changed');
    await sleep(20);
    assert.equal(h.upstream.requests.filter(r => r.path.endsWith('/libraries')).at(-1).closedEarly, true);
  } finally { await h.close(); }
});

test('an open event stream ends cleanly (not as a network error) when the profile switches', async () => {
  const h = await createHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: false });
    const kid = h.accounts.getState().profiles.find(p => p.displayName === 'Kid');
    script(h.upstream, 'events', (_req, res) => {
      res.writeHead(200, { 'Content-Type': 'text/event-stream' });
      res.write(':ping\n\n');
    });
    const response = await h.call('/api/media/v1/events');
    assert.equal(response.status, 200);
    const reader = response.body.getReader();
    assert.equal((await reader.read()).done, false);
    const ended = reader.read();
    await h.accounts.activate(kid.key, '1234');
    const result = await ended; // rejects if the stream errored
    assert.equal(result.done, true);
    await sleep(20);
    assert.equal(h.upstream.requests.filter(r => r.path.endsWith('/events')).at(-1).closedEarly, true);
    assert.equal(h.proxy.stats().inflight, 0);
  } finally { await h.close(); }
});

test('tokens are bound to the server that issued them', async () => {
  const h = await createHarness();
  const { createFakeUpstream } = require('./shell-fixtures/upstream.cjs');
  const other = createFakeUpstream();
  await other.start();
  try {
    await h.signInAlice();
    await h.accounts.connect(other.url);
    assert.equal(h.accounts.getState().activeProfileKey, null);
    assert.equal((await h.call('/api/media/v1/home')).status, 401);
    assert.equal(other.requests.filter(r => r.authorization).length, 0);
  } finally {
    await other.stop();
    await h.close();
  }
});

// ---- Playback sessions the renderer opened, released by main after a renderer crash -----------------------------

function scriptCreate(upstream, ids) {
  let next = 0;
  script(upstream, 'playback/sessions', (req, res) => {
    if (req.method !== 'POST') { res.writeHead(405).end(); return; }
    req.resume();
    req.on('end', () => {
      const sessionId = ids[next++];
      res.writeHead(201, { 'Content-Type': 'application/json; charset=utf-8' });
      res.end(JSON.stringify({ sessionId, itemId: 42, method: 'directPlay', heartbeatSeconds: 10 }));
    });
  });
}
const create = h => h.call('/api/media/v1/playback/sessions', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"itemId":42,"profile":{}}' });

test('a created session is remembered until the renderer deletes it; the answer passes through intact', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    scriptCreate(h.upstream, ['ps_tracked00001', 'ps_tracked00002']);
    const response = await create(h);
    assert.equal(response.status, 201);
    assert.deepEqual(await response.json(), { sessionId: 'ps_tracked00001', itemId: 42, method: 'directPlay', heartbeatSeconds: 10 });
    assert.equal(response.headers.get('content-type'), 'application/json; charset=utf-8');
    assert.equal(response.headers.get('cache-control'), 'no-store');
    await (await create(h)).arrayBuffer();
    assert.deepEqual(h.proxy.trackedSessions(), ['ps_tracked00001', 'ps_tracked00002']);
    const deleted = await h.call('/api/media/v1/playback/sessions/ps_tracked00001?positionSeconds=12', { method: 'DELETE' });
    assert.equal(deleted.status, 204);
    assert.deepEqual(h.proxy.trackedSessions(), ['ps_tracked00002'], 'the renderer ended it: forgotten');
    assert.equal(h.proxy.stats().inflight, 0);
  } finally { await h.close(); }
});

test('releaseSessions: DELETE without positionSeconds for the active profile\'s sessions, once', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    scriptCreate(h.upstream, ['ps_orphan000001', 'ps_orphan000002']);
    await (await create(h)).arrayBuffer();
    await (await create(h)).arrayBuffer();
    assert.equal(await h.proxy.releaseSessions(), 2);
    const deletes = h.upstream.counters.sessionDeletes;
    assert.deepEqual(deletes, [{ id: 'ps_orphan000001', positionSeconds: null }, { id: 'ps_orphan000002', positionSeconds: null }]);
    const sent = h.upstream.requests.filter(r => r.method === 'DELETE');
    assert.ok(sent.every(r => /^Bearer at_/.test(r.authorization)), 'with the active profile\'s token');
    assert.deepEqual(h.proxy.trackedSessions(), []);
    assert.equal(await h.proxy.releaseSessions(), 0, 'nothing twice');
    assert.equal(h.upstream.counters.sessionDeletes.length, 2);
  } finally { await h.close(); }
});

test('releaseSessions: a session of another profile (its token gone) is forgotten, not deleted with the wrong token', async () => {
  const h = await createHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: false });
    scriptCreate(h.upstream, ['ps_parent000001', 'ps_kid000000001']);
    await (await create(h)).arrayBuffer();
    const kid = h.accounts.getState().profiles.find(p => p.displayName === 'Kid');
    await h.accounts.activate(kid.key, '1234');
    await (await create(h)).arrayBuffer();
    assert.equal(await h.proxy.releaseSessions(), 1);
    assert.deepEqual(h.upstream.counters.sessionDeletes, [{ id: 'ps_kid000000001', positionSeconds: null }]);
    // Nobody active: nothing is sent.
    scriptCreate(h.upstream, ['ps_kid000000002']);
    await (await create(h)).arrayBuffer();
    await h.accounts.signOut(kid.key);
    assert.equal(await h.proxy.releaseSessions(), 0);
    assert.equal(h.upstream.counters.sessionDeletes.length, 1);
  } finally { await h.close(); }
});

test('session tracking ignores failed creates and answers without a valid id, and stays bounded', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    script(h.upstream, 'playback/sessions', (_req, res) => { res.writeHead(429, { 'Content-Type': 'application/json' }); res.end('{"error":"stream_limit","message":"Too many."}'); });
    assert.equal((await create(h)).status, 429);
    scriptCreate(h.upstream, ['../../evil', 'ps_ok000000000', ...Array.from({ length: 20 }, (_, i) => `ps_many${String(i).padStart(8, '0')}`)]);
    await (await create(h)).arrayBuffer();
    assert.deepEqual(h.proxy.trackedSessions(), [], 'a malformed id is never remembered');
    for (let i = 0; i < 21; i++) await (await create(h)).arrayBuffer();
    assert.equal(h.proxy.trackedSessions().length, 16, 'at most 16, oldest dropped');
    assert.equal(h.proxy.trackedSessions().includes('ps_ok000000000'), false);
  } finally { await h.close(); }
});

test('segments and inits pass X-Snacks-Producer and, on a 503 preparing, X-Snacks-Ready-In; no other kind passes them', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    h.upstream.options.override = (req, res, url) => {
      if (/\/video\/v0\/p1\/12\.m4s$/.test(url.pathname)) {
        res.writeHead(200, { 'Content-Type': 'video/iso.segment', 'X-Snacks-Producer': 'node-1a2b3c4d' });
        res.end('seg');
        return true;
      }
      if (/\/video\/v0\/p1\/init\/13\.mp4$/.test(url.pathname)) {
        const body = JSON.stringify({ error: 'capacity', message: 'Being prepared.', retryAfterSeconds: 6, reason: 'preparing', readyInSeconds: 37 });
        res.writeHead(503, { 'Content-Type': 'application/json; charset=utf-8', 'Retry-After': '6', 'X-Snacks-Ready-In': '37', 'X-Snacks-Producer': 'local' });
        res.end(body);
        return true;
      }
      if (url.pathname.endsWith('/libraries')) {
        res.writeHead(200, { 'Content-Type': 'application/json', 'X-Snacks-Producer': 'local', 'X-Snacks-Ready-In': '5' });
        res.end('{"items":[]}');
        return true;
      }
      // The session's own routes that are not segments: its JSON (PATCH, progress, the fonts
      // list, trickplay), its playlists (master, a variant's), its subtitles — none passes either header.
      const sessionRoute = url.pathname.startsWith(`/api/media/v1/playback/sessions/${SID}`);
      if (sessionRoute && /\/(master|index)\.m3u8$/.test(url.pathname)) {
        res.writeHead(200, { 'Content-Type': 'application/vnd.apple.mpegurl', 'X-Snacks-Producer': 'local', 'X-Snacks-Ready-In': '5' });
        res.end(url.pathname.endsWith('master.m3u8') ? '#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000\nvideo/v0/p1/index.m3u8\n' : '#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXTINF:2,\n12.m4s\n#EXT-X-ENDLIST\n');
        return true;
      }
      if (sessionRoute && (req.method === 'PATCH' || /\/(progress|fonts|trickplay\.json)$/.test(url.pathname))) {
        res.writeHead(200, { 'Content-Type': 'application/json', 'X-Snacks-Producer': 'local', 'X-Snacks-Ready-In': '5' });
        res.end(url.pathname.endsWith('/fonts') ? '{"fonts":[]}' : `{"sessionId":"${SID}"}`);
        return true;
      }
      if (sessionRoute && /\/subtitles\/en\.vtt$/.test(url.pathname)) {
        res.writeHead(200, { 'Content-Type': 'text/vtt', 'X-Snacks-Producer': 'local', 'X-Snacks-Ready-In': '5' });
        res.end('WEBVTT\n');
        return true;
      }
      return false;
    };
    const base = `/api/media/v1/playback/sessions/${SID}/video/v0/p1`;
    const segment = await h.call(`${base}/12.m4s`);
    assert.equal(segment.status, 200);
    assert.equal(segment.headers.get('x-snacks-producer'), 'node-1a2b3c4d');
    const preparing = await h.call(`${base}/init/13.mp4`);
    assert.equal(preparing.status, 503);
    assert.equal(preparing.headers.get('x-snacks-ready-in'), '37');
    assert.equal(preparing.headers.get('retry-after'), '6');
    assert.deepEqual(await preparing.json(), { error: 'capacity', message: 'Being prepared.', retryAfterSeconds: 6, reason: 'preparing', readyInSeconds: 37 }, 'the envelope with its reason passes as it is');
    const json = await h.call('/api/media/v1/libraries');
    assert.equal(json.headers.get('x-snacks-producer'), null, 'only the segment and init kinds');
    assert.equal(json.headers.get('x-snacks-ready-in'), null);
    const session = `/api/media/v1/playback/sessions/${SID}`;
    const routes = [
      ['the master', `${session}/master.m3u8`, {}],
      ['a variant playlist', `${base}/index.m3u8`, {}],
      ['the session PATCH', session, { method: 'PATCH', headers: { 'Content-Type': 'application/json' }, body: '{"positionSeconds":1}' }],
      ['a progress report', `${session}/progress`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"positionSeconds":1,"state":"playing"}' }],
      ['the fonts list', `${session}/fonts`, {}],
      ['the trickplay manifest', `${session}/trickplay.json`, {}],
      ['a subtitle track', `${session}/subtitles/en.vtt`, {}],
    ];
    for (const [name, path, init] of routes) {
      const answer = await h.call(path, init);
      assert.equal(answer.status, 200, `${name} answered (the precondition)`);
      assert.equal(answer.headers.get('x-snacks-producer'), null, `${name}: no X-Snacks-Producer (a session route, not a segment)`);
      assert.equal(answer.headers.get('x-snacks-ready-in'), null, `${name}: no X-Snacks-Ready-In`);
      await answer.arrayBuffer();
    }
  } finally { await h.close(); }
});

test('styled subtitles: .ass passes X-Snacks-Subtitle-Styled (true or false only, no other kind), fonts pass with their type and no-store, a non-font is refused', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    const base = `/api/media/v1/playback/sessions/${SID}`;
    const ttf = Buffer.from([0, 1, 0, 0, 0, 0x0b, 0x80, 0, 3, 0x30]);
    const answers = {
      '/subtitles/e3.ass': [200, { 'Content-Type': 'text/x-ssa; charset=utf-8', 'X-Snacks-Subtitle-Styled': 'true', 'Cache-Control': 'public, max-age=60' }, '[Script Info]\n'],
      '/subtitles/e4.ass': [200, { 'Content-Type': 'text/x-ssa; charset=utf-8', 'X-Snacks-Subtitle-Styled': 'false' }, '[Script Info]\n'],
      '/subtitles/e5.ass': [200, { 'Content-Type': 'text/x-ssa; charset=utf-8', 'X-Snacks-Subtitle-Styled': 'yes, <b>' }, '[Script Info]\n'],
      '/subtitles/e6.ass': [200, { 'Content-Type': 'text/plain' }, '[Script Info]\n'],
      '/subtitles/e7.ass': [200, { 'Content-Type': 'text/x-ssa', 'Content-Length': 33 * 1024 * 1024 }, ''],
      '/subtitles/e3.vtt': [200, { 'Content-Type': 'text/vtt', 'X-Snacks-Subtitle-Styled': 'true' }, 'WEBVTT\n'],
      '/fonts': [200, { 'Content-Type': 'application/json; charset=utf-8', 'Cache-Control': 'private, no-store', 'X-Snacks-Subtitle-Styled': 'true' },
        JSON.stringify({ fonts: [{ name: 'a.ttf', contentType: 'font/ttf', size: 10, url: `${base}/fonts/0` }] })],
      '/fonts/0': [200, { 'Content-Type': 'font/ttf', 'Cache-Control': 'private, no-store', 'X-Snacks-Subtitle-Styled': 'true' }, ttf],
      '/fonts/1': [200, { 'Content-Type': 'font/woff2', 'Cache-Control': 'public, max-age=31536000, immutable' }, Buffer.from('wOF2....')],
      '/fonts/2': [200, { 'Content-Type': 'text/html' }, '<script>alert(1)</script>'],
      '/fonts/3': [404, { 'Content-Type': 'application/json' }, '{"error":"not_found","message":"No such font."}'],
      '/fonts/4': [200, { 'Content-Type': 'font/otf', 'Content-Length': 33 * 1024 * 1024 }, ''],
    };
    h.upstream.options.override = (_req, res, url) => {
      const answer = url.pathname.startsWith(base) ? answers[url.pathname.slice(base.length)] : null;
      if (!answer) return false;
      res.writeHead(answer[0], answer[1]);
      res.end(answer[2]);
      return true;
    };
    const styled = await h.call(`${base}/subtitles/e3.ass`);
    assert.equal(styled.status, 200);
    assert.equal(styled.headers.get('content-type'), 'text/x-ssa; charset=utf-8');
    assert.equal(styled.headers.get('x-snacks-subtitle-styled'), 'true');
    assert.equal(styled.headers.get('cache-control'), 'no-store');
    assert.equal(await styled.text(), '[Script Info]\n');
    assert.equal(h.fetchLog.at(-1).init.cache, 'no-store');
    const plain = await h.call(`${base}/subtitles/e4.ass`);
    assert.equal(plain.headers.get('x-snacks-subtitle-styled'), 'false');
    await plain.arrayBuffer();
    const odd = await h.call(`${base}/subtitles/e5.ass`);
    assert.equal(odd.status, 200);
    assert.equal(odd.headers.get('x-snacks-subtitle-styled'), null, 'only the literal true or false passes');
    await odd.arrayBuffer();
    assert.equal((await h.call(`${base}/subtitles/e6.ass`)).status, 502, 'not text/x-ssa');
    assert.equal((await h.call(`${base}/subtitles/e7.ass`)).status, 502, 'over 32 MB');
    const vtt = await h.call(`${base}/subtitles/e3.vtt`);
    assert.equal(vtt.status, 200);
    assert.equal(vtt.headers.get('x-snacks-subtitle-styled'), null, 'the .ass kind only');
    await vtt.arrayBuffer();

    const list = await h.call(`${base}/fonts`);
    assert.equal(list.status, 200);
    assert.equal(list.headers.get('cache-control'), 'no-store');
    assert.equal(list.headers.get('x-snacks-subtitle-styled'), null);
    assert.equal((await list.json()).fonts[0].url, `${base}/fonts/0`);
    const font = await h.call(`${base}/fonts/0`);
    assert.equal(font.status, 200);
    assert.equal(font.headers.get('content-type'), 'font/ttf');
    assert.equal(font.headers.get('cache-control'), 'no-store');
    assert.equal(font.headers.get('x-content-type-options'), 'nosniff');
    assert.equal(font.headers.get('x-snacks-subtitle-styled'), null);
    assert.deepEqual(Buffer.from(await font.arrayBuffer()), ttf);
    assert.equal(h.fetchLog.at(-1).init.cache, 'no-store');
    const woff2 = await h.call(`${base}/fonts/1`);
    assert.equal(woff2.headers.get('content-type'), 'font/woff2');
    assert.equal(woff2.headers.get('cache-control'), 'no-store', 'never cached by the shell, whatever the server says');
    await woff2.arrayBuffer();
    const html = await h.call(`${base}/fonts/2`);
    assert.equal(html.status, 502);
    assert.equal((await html.json()).error, 'bad_response');
    const gone = await h.call(`${base}/fonts/3`);
    assert.equal(gone.status, 404);
    assert.equal((await gone.json()).error, 'not_found', 'a font that is no font: the envelope passes');
    assert.equal((await h.call(`${base}/fonts/4`)).status, 502, 'over 32 MB');
    assert.equal(h.proxy.stats().inflight, 0);
  } finally { await h.close(); }
});

test('playback\'s upstream requests take connections of their own (for start time): every playback route through `playbackFetch` — music\'s stream and play report too — browse JSON, artwork, previews, trickplay sheets and the event stream through the app\'s; a playback answer says where its time went (Server-Timing)', async () => {
  const { createProxy } = require('../electron/proxy.cjs');
  const { createFakeUpstream } = require('./shell-fixtures/upstream.cjs');
  const upstream = createFakeUpstream({});
  await upstream.start();
  const via = [];
  const tagged = (name) => (url, init) => { via.push([name, new URL(url).pathname.replace(/^\/api\/media\/v1\//, '').replace(/ps_[A-Za-z0-9_-]+/, '{sid}')]); return fetch(url, init); };
  upstream.options.override = (req, res, url) => {
    res.writeHead(200, { 'Content-Type': /artwork|trickplay\/[0-9a-f]+\.jpg/.test(url.pathname) ? 'image/jpeg' : /\.m3u8$/.test(url.pathname) ? 'application/vnd.apple.mpegurl' : /\.m4s$|\.mp4$/.test(url.pathname) ? 'video/iso.segment' : /\/events$/.test(url.pathname) ? 'text/event-stream' : /\/stream$/.test(url.pathname) ? 'audio/mp4' : 'application/json' });
    res.end(/\.m3u8$/.test(url.pathname) ? '#EXTM3U\n' : /\/events$/.test(url.pathname) ? ': ok\n\n' : '{}');
    return true;
  };
  const session = { context: () => ({ serverUrl: `${upstream.url}/`, profileKey: 'p1', accessToken: 'at_test_token_0123456789', generation: 1 }), ensureFresh: async (ctx) => ctx, handleUnauthorized: async () => null };
  const proxy = createProxy({ fetch: tagged('app'), playbackFetch: tagged('playback'), session });
  try {
    const call = (path, init) => proxy.handle(new Request(`snacks://app/api/media/v1/${path}`, init)).then(async (r) => ({ status: r.status, timing: r.headers.get('server-timing'), body: await r.arrayBuffer() }));
    const sid = 'ps_abcdefgh1234';
    const playback = [
      ['playback/sessions', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"itemId":1}' }],
      [`playback/sessions/${sid}`, { method: 'PATCH', headers: { 'Content-Type': 'application/json' }, body: '{"positionSeconds":1}' }],
      [`playback/sessions/${sid}/progress`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"positionSeconds":1,"state":"playing"}' }],
      [`playback/sessions/${sid}/master.m3u8`], [`playback/sessions/${sid}/video/v0/p1/index.m3u8`], [`playback/sessions/${sid}/video/v0/p1/init.mp4`],
      [`playback/sessions/${sid}/video/v0/p1/12.m4s`], [`playback/sessions/${sid}/fonts`], [`playback/sessions/${sid}`, { method: 'DELETE' }],
      // Music: a track's stream and its play report are its playback.
      ['items/7/stream?codecs=aac,flac'], ['items/7/played', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"completed":true}' }],
    ];
    for (const [path, init] of playback) {
      const answer = await call(path, init);
      assert.match(answer.timing ?? '', /^proxy;dur=[0-9.]+, upstream;dur=[0-9.]+$/, `${path}: Server-Timing`);
    }
    const app = [['home'], [`artwork/${'a'.repeat(64)}?w=342`], [`trickplay/${'b'.repeat(64)}.jpg`], ['libraries']];
    for (const [path] of app) {
      const answer = await call(path);
      assert.equal(answer.timing, null, `${path}: no Server-Timing (not a playback route)`);
    }
    const events = await proxy.handle(new Request('snacks://app/api/media/v1/events'));
    await events.body.cancel();
    const by = (name) => via.filter(([n]) => n === name).map(([, p]) => p);
    assert.deepEqual(by('playback'), ['playback/sessions', 'playback/sessions/{sid}', 'playback/sessions/{sid}/progress', 'playback/sessions/{sid}/master.m3u8', 'playback/sessions/{sid}/video/v0/p1/index.m3u8', 'playback/sessions/{sid}/video/v0/p1/init.mp4', 'playback/sessions/{sid}/video/v0/p1/12.m4s', 'playback/sessions/{sid}/fonts', 'playback/sessions/{sid}', 'items/7/stream', 'items/7/played']);
    assert.deepEqual(by('app'), ['home', `artwork/${'a'.repeat(64)}`, `trickplay/${'b'.repeat(64)}.jpg`, 'libraries', 'events']);
  } finally {
    await upstream.stop();
  }
});

test('the server\'s own Server-Timing rides on every playback answer after the proxy\'s two parts (the server names its create time, `create;dur=`) — never one named like the proxy\'s, never an unreadable one, never on an app route', async () => {
  const { createProxy } = require('../electron/proxy.cjs');
  const { createFakeUpstream } = require('./shell-fixtures/upstream.cjs');
  const upstream = createFakeUpstream({});
  await upstream.start();
  let sent = 'create;dur=3124.7';
  upstream.options.override = (req, res, url) => {
    res.writeHead(200, { 'Content-Type': /artwork/.test(url.pathname) ? 'image/jpeg' : /\.m3u8$/.test(url.pathname) ? 'application/vnd.apple.mpegurl' : /\.m4s$|\.mp4$/.test(url.pathname) ? 'video/iso.segment' : 'application/json', 'Server-Timing': sent });
    res.end(/\.m3u8$/.test(url.pathname) ? '#EXTM3U\n' : '{}');
    return true;
  };
  const session = { context: () => ({ serverUrl: `${upstream.url}/`, profileKey: 'p1', accessToken: 'at_test_token_0123456789', generation: 1 }), ensureFresh: async (ctx) => ctx, handleUnauthorized: async () => null };
  const proxy = createProxy({ fetch, playbackFetch: fetch, session });
  try {
    const call = (path, init) => proxy.handle(new Request(`snacks://app/api/media/v1/${path}`, init)).then(async (r) => { await r.arrayBuffer(); return r.headers.get('server-timing'); });
    const sid = 'ps_abcdefgh1234';
    const create = ['playback/sessions', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"itemId":1}' }];
    const playback = [create, [`playback/sessions/${sid}/master.m3u8`], [`playback/sessions/${sid}/video/v0/p1/index.m3u8`], [`playback/sessions/${sid}/audio/1/p1/index.m3u8`], [`playback/sessions/${sid}/audio/1/p1/3.m4s`],
      [`playback/sessions/${sid}/video/v0/p1/init.mp4`], [`playback/sessions/${sid}/video/v0/p1/12.m4s`]];
    const OURS = '^proxy;dur=[0-9.]+, upstream;dur=[0-9.]+';
    for (const [path, init] of playback) assert.match(await call(path, init) ?? '', new RegExp(`${OURS}, create;dur=3124\\.7$`), `${path}: the server's own entry after ours`);
    sent = 'db;dur=2, cache;desc="hit", total;dur=7.25;desc=work';
    assert.match(await call(`playback/sessions/${sid}/video/v0/p1/13.m4s`) ?? '', new RegExp(`${OURS}, db;dur=2, cache;desc="hit", total;dur=7.25;desc=work$`), 'several entries, as sent');
    // Never one that would pose as the proxy's own parts or that the page cannot read: dropped, ours kept.
    sent = 'proxy;dur=0, upstream;dur=0, create;dur=5';
    assert.match(await call(...create) ?? '', new RegExp(`${OURS}, create;dur=5$`), 'entries named like the proxy\'s are dropped');
    sent = 'bad name;dur=1, x;dur=1e9999, y;dur=, z;desc="a"b", create;dur=5';
    assert.match(await call(...create) ?? '', new RegExp(`${OURS}, create;dur=5$`), 'malformed entries are dropped, the good one kept');
    sent = 'create;dur=5\u00e9';
    assert.match(await call(...create) ?? '', new RegExp(`${OURS}$`), 'a header the page could not read: ours alone');
    sent = Array.from({ length: 12 }, (_, i) => `e${i};dur=${i}`).join(', ');
    assert.match(await call(...create) ?? '', new RegExp(`${OURS}, e0;dur=0, e1;dur=1, e2;dur=2, e3;dur=3, e4;dur=4, e5;dur=5, e6;dur=6, e7;dur=7$`), 'at most 8 of them');
    sent = `create;dur=1;desc="${'x'.repeat(60)}", ${Array.from({ length: 7 }, (_, i) => `step${i};desc="${'y'.repeat(60)}"`).join(', ')}`;
    assert.match(await call(...create) ?? '', new RegExp(`${OURS}$`), 'a header over 512 characters: ours alone');
    // An app route still forwards no Server-Timing at all (the header stays a playback answer's).
    sent = 'create;dur=3124.7';
    assert.equal(await call('home'), null, 'home: none');
    assert.equal(await call(`artwork/${'a'.repeat(64)}?w=342`), null, 'artwork: none');
  } finally {
    await upstream.stop();
  }
});

/** A proxy over a fake server whose every answer carries `box.sent` as its Server-Timing; `call()` → the create's header. */
async function timingProxy() {
  const { createProxy } = require('../electron/proxy.cjs');
  const { createFakeUpstream } = require('./shell-fixtures/upstream.cjs');
  const upstream = createFakeUpstream({});
  await upstream.start();
  const box = { sent: 'create;dur=1' };
  upstream.options.override = (req, res) => {
    res.writeHead(200, { 'Content-Type': 'application/json', 'Server-Timing': box.sent });
    res.end('{}');
    return true;
  };
  const session = { context: () => ({ serverUrl: `${upstream.url}/`, profileKey: 'p1', accessToken: 'at_test_token_0123456789', generation: 1 }), ensureFresh: async (ctx) => ctx, handleUnauthorized: async () => null };
  const proxy = createProxy({ fetch, playbackFetch: fetch, session });
  const call = () => proxy.handle(new Request('snacks://app/api/media/v1/playback/sessions', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"itemId":1}' }))
    .then(async (r) => { await r.arrayBuffer(); return r.headers.get('server-timing'); });
  return { upstream, box, call };
}
const OWN_TIMING = /^proxy;dur=[0-9.]+, upstream;dur=[0-9.]+/;

test('the server\'s Server-Timing entries named like the proxy\'s are dropped whatever their case — `Proxy`, `UPSTREAM` — so nothing poses as the shell\'s own parts', async () => {
  const { upstream, box, call } = await timingProxy();
  try {
    box.sent = 'Proxy;dur=1, UPSTREAM;dur=2, pRoXy;desc=x, create;dur=5';
    assert.match(await call() ?? '', /^proxy;dur=[0-9.]+, upstream;dur=[0-9.]+, create;dur=5$/);
  } finally { await upstream.stop(); }
});

test('the merged Server-Timing is forwarded only within 512 characters — at 512 the server\'s entries ride after ours, at 513 ours go alone (the boundary)', async () => {
  const { upstream, box, call } = await timingProxy();
  // A server header of exactly `n` characters: entries `bK;desc=yyy…` (each within the entry rule: a 64-character token
  // desc) joined by ', ', at most 8 of them.
  const header = (n) => {
    const parts = [];
    let left = n;
    while (left > 0) {
      const sep = parts.length ? 2 : 0;
      const name = `b${parts.length};desc=`;
      const room = left - sep - name.length;
      if (room < 1) return null;
      const y = Math.min(64, room);
      parts.push(name + 'y'.repeat(y));
      left -= sep + name.length + y;
    }
    return parts.length <= 8 ? parts.join(', ') : null;
  };
  try {
    // Our own part's length moves with its timings (`proxy;dur=0.2` / `1.25`): a total is judged only when our part came
    // back as long as the one the server's header was cut for.
    const seen = {};
    for (let tries = 0; tries < 60 && Object.keys(seen).length < 2; tries += 1) {
      box.sent = 'c;dur=1';
      const own = OWN_TIMING.exec((await call()) ?? '')[0];
      for (const total of [512, 513]) {
        if (seen[total]) continue;
        const sent = header(total - own.length - 2);
        if (!sent) continue;
        box.sent = sent;
        const got = (await call()) ?? '';
        const ownNow = OWN_TIMING.exec(got)[0];
        if (ownNow.length !== own.length) continue;
        seen[total] = got === `${ownNow}, ${sent}` ? 'merged' : got === ownNow ? 'ours alone' : `other: ${got.slice(0, 40)}`;
      }
    }
    assert.deepEqual(seen, { 512: 'merged', 513: 'ours alone' });
  } finally { await upstream.stop(); }
});

test('a master\'s 503 that names its Original\'s init answer passes through whole — its JSON reason and estimate, Retry-After, and X-Snacks-Ready-In (forwarded on the master\'s 503, never its producer); other JSON routes still drop it', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    const preparing = (_req, res) => {
      res.writeHead(503, { 'Content-Type': 'application/json; charset=utf-8', 'Retry-After': '7', 'X-Snacks-Ready-In': '9' });
      res.end(JSON.stringify({ error: 'capacity', message: 'Being prepared.', retryAfterSeconds: 7, reason: 'preparing', readyInSeconds: 9 }));
    };
    script(h.upstream, `playback/sessions/${SID}/master.m3u8`, (req, res) => { res.setHeader('X-Snacks-Producer', 'local'); preparing(req, res); });
    const master = await h.call(`/api/media/v1/playback/sessions/${SID}/master.m3u8`);
    assert.equal(master.status, 503);
    assert.deepEqual([master.headers.get('retry-after'), master.headers.get('x-snacks-ready-in'), master.headers.get('x-snacks-producer')], ['7', '9', null]);
    assert.deepEqual(await master.json(), { error: 'capacity', message: 'Being prepared.', retryAfterSeconds: 7, reason: 'preparing', readyInSeconds: 9 });
    script(h.upstream, 'home', preparing);
    const home = await h.call('/api/media/v1/home');
    assert.equal(home.status, 503);
    assert.equal(home.headers.get('x-snacks-ready-in'), null, 'only the master and segments carry it');
  } finally { await h.close(); }
});

test('the access ends (a sign-out, a revoke, a profile switch) while a position-bearing progress report is on its way — that report is let finish (the server saves a report it has before the end\'s 410: the viewer\'s last position is kept); everything else ends at once; a report not answered within 2 s is aborted then', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    const answers = [];
    const stored = [];
    const pages = [];
    script(h.upstream, `playback/sessions/${SID}/progress`, (req, res) => {
      let body = '';
      req.on('data', chunk => { body += chunk; });
      req.on('end', () => {
        stored.push(JSON.parse(body).positionSeconds);
        answers.push(() => {
          res.writeHead(410, { 'Content-Type': 'application/json' });
          res.end(JSON.stringify({ error: 'session_expired', message: 'This playback session has ended. Start playback again.', reason: 'revoked', tokenRevoked: true, signedOut: 'device' }));
        });
      });
    });
    script(h.upstream, 'home', (req, res) => { pages.push(res); }); // held: never answered
    const send = (position) => h.call(`/api/media/v1/playback/sessions/${SID}/progress`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ positionSeconds: position, state: 'paused' }) });
    const report = send(314.5);
    const page = h.call('/api/media/v1/home');
    for (let i = 0; i < 100 && (answers.length < 1 || pages.length < 1); i++) await sleep(10);
    assert.equal(answers.length, 1, 'the report reached the server');
    const key = h.accounts.getState().activeProfileKey;
    const endedAt = Date.now();
    await h.accounts.signOut(key); // deactivate → proxy.abortAll
    const pageAnswer = await page;
    assert.notEqual(pageAnswer.status, 200);
    assert.ok(Date.now() - endedAt < 1000, 'every other request ends at once');
    await sleep(300);
    answers[0](); // the server answers the report it saved
    const reported = await report;
    assert.equal(reported.status, 410, 'the report was let finish: the server\'s own answer (not aborted at the end)');
    assert.equal((await reported.json()).tokenRevoked, true);
    assert.deepEqual(stored, [314.5]);
    // A report the server does not answer: aborted 2 s after the end, not held on.
    await h.signInAlice();
    const slow = send(320.25);
    for (let i = 0; i < 100 && answers.length < 2; i++) await sleep(10);
    const at = Date.now();
    await h.accounts.signOut(h.accounts.getState().activeProfileKey);
    const late = await slow;
    const waited = Date.now() - at;
    assert.notEqual(late.status, 410);
    assert.ok(waited >= 1800 && waited < 3500, `aborted after ~2 s (${waited} ms)`);
    for (const res of pages) res.destroy();
  } finally { await h.close(); }
});

test('a session\'s 410 the proxy reads is read only when it is JSON of a bounded size: a non-JSON 410 (an HTML error page in front of the server) is answered as the proxy\'s own JSON envelope, never passed on labelled as JSON; an oversized one is refused as too large, never buffered whole', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    script(h.upstream, `playback/sessions/${SID}/progress`, (req, res) => {
      res.writeHead(410, { 'Content-Type': 'text/html' });
      res.end('<html><body>Gone</body></html>');
    });
    const report = () => h.call(`/api/media/v1/playback/sessions/${SID}/progress`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"positionSeconds":12,"state":"playing"}' });
    const html = await report();
    assert.equal(html.status, 410);
    const envelope = await html.json(); // JSON the renderer can read, whatever the server's body was
    assert.equal(envelope.error, 'session_expired');
    assert.equal(JSON.stringify(envelope).includes('<html>'), false, 'not the HTML body under a JSON label');
    // Oversized (more than the 64 KiB error bound): refused, not read to its end.
    script(h.upstream, `playback/sessions/${SID}/master.m3u8`, (req, res) => {
      res.writeHead(410, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ error: 'session_expired', message: 'gone', tokenRevoked: true, pinRequired: true, padding: 'x'.repeat(100 * 1024) }));
    });
    const big = await h.call(`/api/media/v1/playback/sessions/${SID}/master.m3u8`);
    assert.equal(big.status, 502);
    assert.equal((await big.json()).error, 'bad_response');
    const alice = h.accounts.getState().profiles.find(p => p.displayName === 'Alice');
    assert.equal(alice.hasPin, false, 'nothing of an oversized envelope taken');
  } finally { await h.close(); }
});

// ── Requests across a profile switch ──────────────────────────────────────────────────────────────────────────────────
/** Holds the next upstream request that `match` names until release(); the fake then answers it as usual. */
function holdNext(upstream, match) {
  let release;
  const held = new Promise(resolve => { release = resolve; });
  let armed = true;
  const previous = upstream.options.override;
  upstream.options.override = (req, res, url) => {
    if (armed && match(req, url)) { armed = false; return held.then(() => (previous ? previous(req, res, url) : false)); }
    return previous ? previous(req, res, url) : false;
  };
  return { release: () => release() };
}
const until = async (probe, label, timeout = 3000) => {
  const end = Date.now() + timeout;
  while (!probe()) { if (Date.now() > end) throw new Error(`timed out waiting for ${label}`); await sleep(5); }
};
const userOfAuth = (h, record) => h.upstream.accessTokens.get(String(record.authorization || '').replace(/^Bearer /, ''))?.userId ?? null;
async function familyParent(h) {
  await h.accounts.connect(h.upstream.url);
  await h.accounts.signIn({ username: 'family', password: 'family-password', remember: false });
  const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
  return { parent: find('Parent'), kid: find('Kid') };
}

test('after a profile switch, a late request for a session tracked for the profile left — its DELETE, its progress report, its PATCH, a segment — is answered here with 404 (nothing to save: the switch\'s mint ended it on the server) and never sent under the new profile\'s token; the new profile\'s own session goes upstream as before', async () => {
  const h = await createHarness();
  try {
    const { kid } = await familyParent(h);
    scriptCreate(h.upstream, ['ps_parent0000010', 'ps_kid00000000010']);
    await (await create(h)).arrayBuffer();
    await h.accounts.activate(kid.key, '1234');
    const from = h.upstream.requests.length;
    const base = '/api/media/v1/playback/sessions/ps_parent0000010';
    const late = [
      ['DELETE', `${base}?positionSeconds=31.5`, undefined],
      ['POST', `${base}/progress`, '{"positionSeconds":31.5,"state":"paused"}'],
      ['PATCH', base, '{"positionSeconds":31.5}'],
      ['GET', `${base}/master.m3u8`, undefined],
    ];
    for (const [method, url, body] of late) {
      const answer = await h.call(url, { method, headers: body ? { 'Content-Type': 'application/json' } : {}, body });
      assert.equal(answer.status, 404, `${method} ${url}: answered here`);
      assert.equal((await answer.json()).error, 'not_found');
    }
    const sent = h.upstream.requests.slice(from).filter(r => r.path.includes('ps_parent0000010'));
    assert.equal(sent.length, 0, `nothing of the profile left went upstream under the new token (sent: ${sent.map(r => r.method).join(', ')})`);
    // The new profile's own session: forwarded as before.
    await (await create(h)).arrayBuffer();
    const own = await h.call('/api/media/v1/playback/sessions/ps_kid00000000010/progress', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"positionSeconds":5,"state":"playing"}' });
    await own.arrayBuffer();
    assert.equal(h.upstream.requests.slice(from).filter(r => r.path.endsWith('ps_kid00000000010/progress')).length, 1, 'the active profile\'s own report goes upstream');
  } finally { await h.close(); }
});

test('a request parked in ensureFresh (the token\'s refresh out) across a profile switch is refused (409 profile_changed, as any request of the profile left) — never sent under the NEW profile\'s token', async () => {
  const h = await createHarness();
  try {
    h.upstream.options.accessTtlMs = 30_000; // inside the 60 s refresh skew: every request refreshes first
    const { kid } = await familyParent(h);
    const hold = holdNext(h.upstream, (req, url) => url.pathname === '/api/media/v1/auth/token' && req.method === 'POST');
    const from = h.upstream.requests.length;
    const parked = h.call('/api/media/v1/libraries');
    await until(() => h.upstream.requests.slice(from).some(r => r.path === '/api/media/v1/auth/token'), 'the refresh out (held)');
    h.upstream.options.accessTtlMs = 12 * 3600_000;
    await h.accounts.activate(kid.key, '1234'); // the switch while the request waits for its refresh
    hold.release();
    const answer = await parked;
    const sent = h.upstream.requests.slice(from).filter(r => r.path === '/api/media/v1/libraries');
    assert.equal(sent.length, 0, `the parked request never went upstream (sent as user ${sent.map(r => userOfAuth(h, r)).join(', ')})`);
    assert.equal(answer.status, 409);
    assert.equal((await answer.json()).error, 'profile_changed');
    // The new profile's own request: forwarded under its token.
    assert.equal((await h.call('/api/media/v1/home')).status, 200);
    assert.equal(userOfAuth(h, h.upstream.requests.filter(r => r.path === '/api/media/v1/home').at(-1)), 11, 'under the kid\'s token');
  } finally { await h.close(); }
});

test('a progress report kept across a profile switch whose answer is a 401 — its refresh lands after the switch — is never retried under the NEW profile\'s token (answered 401 to the renderer)', async () => {
  const h = await createHarness();
  try {
    const { kid } = await familyParent(h);
    const answers = [];
    script(h.upstream, `playback/sessions/${SID}/progress`, (req, res) => {
      req.resume();
      req.on('end', () => answers.push(() => { res.writeHead(401, { 'Content-Type': 'application/json' }); res.end('{"error":"unauthorized","message":"Access token invalid or expired."}'); }));
    });
    const from = h.upstream.requests.length;
    const kept = h.call(`/api/media/v1/playback/sessions/${SID}/progress`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"positionSeconds":42.5,"state":"paused"}' });
    await until(() => answers.length === 1, 'the report at the server');
    await h.accounts.activate(kid.key, '1234'); // the switch: the report is kept (let finish, 2 s at most)
    answers[0](); // its answer: the old token is dead
    const answer = await kept;
    assert.equal(answer.status, 401, 'the profile left: re-authenticated for nobody');
    const sent = h.upstream.requests.slice(from).filter(r => r.path.endsWith(`${SID}/progress`));
    assert.equal(sent.length, 1, `sent once, under the old token only (a retry under the kid\'s: ${sent.slice(1).map(r => userOfAuth(h, r)).join(', ')})`);
  } finally { await h.close(); }
});

test('at a profile switch only a position-bearing progress report is kept — a create in flight and a position-less progress POST end at once (409 profile_changed; the upstream request cut), never let finish into a session or report of the profile left', async () => {
  for (const [label, path, body] of [
    ['a create', '/api/media/v1/playback/sessions', '{"itemId":42,"profile":{}}'],
    ['a position-less report', `/api/media/v1/playback/sessions/${SID}/progress`, '{"state":"playing"}'],
  ]) {
    const h = await createHarness();
    try {
      const { kid } = await familyParent(h);
      const held = [];
      script(h.upstream, path.slice('/api/media/v1/'.length), (req, res) => { req.resume(); held.push(res); });
      const from = h.upstream.requests.length;
      const pending = h.call(path, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body });
      await until(() => held.length === 1, `${label} at the server`);
      const at = Date.now();
      await h.accounts.activate(kid.key, '1234');
      const answer = await Promise.race([pending, sleep(1500).then(() => null)]);
      assert.ok(answer, `${label}: answered at once, not kept (still pending 1.5 s after the switch)`);
      assert.equal(answer.status, 409, `${label}: profile_changed`);
      assert.ok(Date.now() - at < 1500);
      await sleep(30);
      assert.equal(h.upstream.requests.slice(from).filter(r => r.path === path.split('?')[0]).at(-1).closedEarly, true, `${label}: the upstream request cut`);
      for (const res of held) res.destroy();
    } finally { await h.close(); }
  }
});

test('with NO profile active (a PIN profile\'s token lapsed: its pad up), a request for that profile\'s own session is answered 401 as before — never 404 (which would end its session in the player: the paused lapse resumes on it) — and sent nowhere', async () => {
  const h = await createHarness();
  try {
    const { kid } = await familyParent(h);
    await h.accounts.activate(kid.key, '1234');
    scriptCreate(h.upstream, ['ps_kidlapse00010']);
    await (await create(h)).arrayBuffer();
    h.upstream.accessTokens.clear(); // the PIN profile's token ends
    assert.equal((await h.call('/api/media/v1/home')).status, 401, 'the lapse: a PIN profile is not refreshed silently');
    await until(() => h.accounts.getState().activeProfileKey === null, 'the access ended (the pad\'s turn)');
    const from = h.upstream.requests.length;
    const answer = await h.call('/api/media/v1/playback/sessions/ps_kidlapse00010/progress', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"positionSeconds":12,"state":"paused"}' });
    assert.equal(answer.status, 401, 'its own session with no access: 401 as before, not 404');
    assert.equal(h.upstream.requests.slice(from).filter(r => r.path.includes('ps_kidlapse00010')).length, 0, 'nothing sent');
  } finally { await h.close(); }
});

// The OTHER order of the three switch races above (every held-answer case is tested in BOTH orders) — the held answer lands
// BEFORE the switch, so the request is the profile's own and goes on as before: the refresh answers first — the parked request
// goes out under the SAME profile's refreshed token; the kept report's 401 is answered before the switch — refreshed and
// retried under the same profile's new token; a create answered before the switch — its answer delivered, nothing cut.
test('the other order of the switch races: the held answer lands BEFORE the switch — the request is the profile\'s own and goes on as before, under that profile\'s token; the switch after it changes nothing of it', async () => {
  // The refresh answered before the switch.
  let h = await createHarness();
  try {
    h.upstream.options.accessTtlMs = 30_000;
    const { kid } = await familyParent(h);
    const hold = holdNext(h.upstream, (req, url) => url.pathname === '/api/media/v1/auth/token' && req.method === 'POST');
    const from = h.upstream.requests.length;
    const parked = h.call('/api/media/v1/home'); // (a route the fake answers)
    await until(() => h.upstream.requests.slice(from).some(r => r.path === '/api/media/v1/auth/token'), 'the refresh out (held)');
    h.upstream.options.accessTtlMs = 12 * 3600_000;
    hold.release(); // the refresh answers FIRST
    const answer = await parked;
    assert.equal(answer.status, 200, '(the refresh first) the request goes on under its own profile\'s refreshed token');
    const sent = h.upstream.requests.slice(from).filter(r => r.path === '/api/media/v1/home');
    assert.equal(sent.length, 1);
    assert.equal(userOfAuth(h, sent[0]), 10, '(the refresh first) under the Parent\'s token');
    await h.accounts.activate(kid.key, '1234'); // the switch after it
    assert.equal(h.upstream.requests.slice(from).filter(r => r.path === '/api/media/v1/home').length, 1, '(the refresh first) nothing re-sent');
  } finally { await h.close(); }
  // The kept report's 401 answered before the switch: refreshed, retried under the Parent's new token.
  h = await createHarness();
  try {
    const { kid } = await familyParent(h);
    let first = true;
    script(h.upstream, `playback/sessions/${SID}/progress`, (req, res) => {
      req.resume();
      req.on('end', () => {
        if (first) { first = false; res.writeHead(401, { 'Content-Type': 'application/json' }); res.end('{"error":"unauthorized","message":"Access token invalid or expired."}'); return; }
        res.writeHead(204); res.end();
      });
    });
    const from = h.upstream.requests.length;
    const answer = await h.call(`/api/media/v1/playback/sessions/${SID}/progress`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"positionSeconds":42.5,"state":"paused"}' });
    assert.equal(answer.status, 204, '(the kept report) retried once refreshed: answered');
    const sent = h.upstream.requests.slice(from).filter(r => r.path.endsWith(`${SID}/progress`));
    assert.equal(sent.length, 2, '(the kept report) the report, then its retry');
    assert.equal(userOfAuth(h, sent[1]), 10, '(the kept report) the retry under the Parent\'s new token');
    await h.accounts.activate(kid.key, '1234'); // the switch after it
    assert.equal(h.upstream.requests.slice(from).filter(r => r.path.endsWith(`${SID}/progress`)).length, 2, '(the kept report) nothing re-sent under the Kid\'s');
  } finally { await h.close(); }
  // A create answered before the switch: delivered, nothing cut.
  h = await createHarness();
  try {
    const { kid } = await familyParent(h);
    const held = [];
    script(h.upstream, 'playback/sessions', (req, res) => { req.resume(); held.push(res); });
    const pending = h.call('/api/media/v1/playback/sessions', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"itemId":42,"profile":{}}' });
    await until(() => held.length === 1, 'the create at the server');
    held[0].writeHead(201, { 'Content-Type': 'application/json' });
    held[0].end(JSON.stringify({ sessionId: 'ps_parent0000bfr', expiresAt: new Date(Date.now() + 3600_000).toISOString() }));
    const answer = await pending;
    assert.equal(answer.status, 201, '(the create) answered before the switch: delivered');
    await answer.arrayBuffer();
    await h.accounts.activate(kid.key, '1234');
  } finally { await h.close(); }
});

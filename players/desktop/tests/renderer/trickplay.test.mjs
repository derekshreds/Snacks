// Trickplay at the server's geometry: the manifest's own tile size and grid (640 px
// tiles, 5×5 sheets of 3200×1800, scope films 640×268 in 5×6), the 503 + Retry-After retry rule, the Continue card's
// reference (timeOffsetSeconds) and its "Previously" frames, the tooltip box on the device grid, and the byte-capped
// decoded-sheet cache. DOM-free (renderer/js/player/trickplay.js).
import test from 'node:test';
import assert from 'node:assert/strict';
import {
  normalizeManifest, tileAt, tileAtPosition, previouslyTiles, trickBox, sheetBytes, manifestRetryMs, MANIFEST_RETRIES,
  createSheetCache, SHEET_CACHE_BYTES, SHEET_RETRY_MS, sheetGroup, trickplayChange,
} from '../../renderer/js/player/trickplay.js';

const SHEET = (n) => `/api/media/v1/trickplay/${n.toString(16).padStart(64, '0')}.jpg`;
const sheets = (count) => Array.from({ length: count }, (_, i) => SHEET(i + 1));
// The server's layout: 16:9 → 640×360 tiles, 5 columns, 5 rows (3200×1800); 10 s apart (5 s under 20 min).
const WIDE = { intervalSeconds: 10, tileWidth: 640, tileHeight: 360, columns: 5, rows: 5, sheets: sheets(30) };
// A 2.39:1 film: 640×268 tiles, 5×6 per sheet (about 1800 px of rows).
const SCOPE = { intervalSeconds: 10, tileWidth: 640, tileHeight: 268, columns: 5, rows: 6, sheets: sheets(4) };

test('tiles follow the manifest geometry, never 320×180 / 10×10', () => {
  const wide = normalizeManifest(WIDE);
  assert.deepEqual(wide, WIDE, 'a session manifest keeps its shape (no offset invented)');
  const t = tileAt(wide, 125); // thumbnail 12: sheet 0, row 2, column 2 at 5 per row
  assert.deepEqual([t.sheet, t.index, t.column, t.row, t.columns, t.rows, t.tileWidth, t.tileHeight], [0, 12, 2, 2, 5, 5, 640, 360]);
  const second = tileAt(wide, 250); // thumbnail 25 opens sheet 1
  assert.deepEqual([second.sheet, second.column, second.row, second.url], [1, 0, 0, SHEET(2)]);
  assert.equal(sheetBytes(wide), 3200 * 1800 * 4);

  const scope = normalizeManifest(SCOPE);
  const s = tileAt(scope, 295); // thumbnail 29: the last cell of sheet 0 (30 per sheet)
  assert.deepEqual([s.sheet, s.column, s.row], [0, 4, 5]);
  assert.equal(tileAt(scope, 300).sheet, 1);
  assert.ok(Math.abs(s.aspect - 640 / 268) < 1e-9);
  assert.equal(sheetBytes(scope), 3200 * 1608 * 4);
  assert.equal(tileAt(scope, 1e9).index, 4 * 30 - 1, 'clamped to the last cell');
});

test('the manifest is retried on 503 only, honouring Retry-After within 1–30 s, at most five more times', () => {
  const busy = (retryAfterSeconds) => ({ status: 503, code: 'capacity', retryAfterSeconds });
  assert.equal(manifestRetryMs(busy(1), 0), 1000, 'the server measured Retry-After: 1');
  assert.equal(manifestRetryMs(busy(7), 2), 7000);
  assert.equal(manifestRetryMs(busy(120), 0), 30_000, 'capped at 30 s');
  assert.equal(manifestRetryMs(busy(0.2), 0), 1000, 'at least 1 s');
  assert.equal(manifestRetryMs(busy(null), 0), 2000, 'no Retry-After: 2 s');
  assert.equal(manifestRetryMs(busy(1), MANIFEST_RETRIES - 1), 1000);
  assert.equal(manifestRetryMs(busy(1), MANIFEST_RETRIES), null, 'then it gives up (thumbnails are optional)');
  assert.equal(manifestRetryMs({ status: 404, code: 'not_found' }, 0), null, '404: this version has no thumbnails');
  assert.equal(manifestRetryMs({ status: 410, code: 'session_expired' }, 0), null);
  assert.equal(manifestRetryMs(null, 0), null);
});

test('a Continue card reference: position + timeOffsetSeconds picks the thumbnail; "Previously" ends at the stop', () => {
  const card = normalizeManifest({ ...WIDE, timeOffsetSeconds: 3 });
  assert.equal(card.timeOffsetSeconds, 3);
  assert.equal(tileAtPosition(card, 7).index, 1, 'floor((7 + 3) / 10)');
  assert.equal(tileAtPosition(card, 6.9).index, 0);
  assert.equal(normalizeManifest({ ...WIDE, timeOffsetSeconds: 'x' }).timeOffsetSeconds, undefined);

  // 52:10 into a long film: five frames a minute apart, oldest first, the last one at the stop.
  const tiles = previouslyTiles(card, 3130);
  assert.equal(tiles.length, 5);
  assert.deepEqual(tiles.map((tile) => tile.index), [289, 295, 301, 307, 313]);
  assert.deepEqual(tiles.map((tile) => tile.resumeAt), [2887, 2947, 3007, 3067, 3127], 'session time − offset = stored position');
  // Early in a title: consecutive thumbnails, none before the start.
  const early = previouslyTiles(card, 25, { count: 5 });
  assert.deepEqual(early.map((tile) => tile.index), [0, 1, 2]);
  assert.equal(early[0].resumeAt, 0, 'never before the start');
  assert.deepEqual(previouslyTiles(null, 100), []);
});

test('the tooltip box sits on the tile\'s pixel grid and is never an upscale', () => {
  // 1920×1080 @2: the layout wants ≈ 307 CSS px; a 640 px tile is 320 CSS px 1:1.
  assert.deepEqual(trickBox({ tileWidth: 640, tileHeight: 360, dpr: 2, target: 307.2 }), { width: 320, height: 180, scale: 1 });
  // 1920×1080 @1: an exact 2:1 reduction (320 device px).
  assert.deepEqual(trickBox({ tileWidth: 640, tileHeight: 360, dpr: 1, target: 307.2 }), { width: 320, height: 180, scale: 0.5 });
  // 2560×1440 @1.5: 640 device px = 426.67 CSS px, a whole number of device px.
  const mid = trickBox({ tileWidth: 640, tileHeight: 360, dpr: 1.5, target: 340 });
  assert.ok(Math.abs(mid.width * 1.5 - 640) < 1e-9 && Math.abs(mid.height * 1.5 - 360) < 1e-9);
  // Scope tiles keep their own height.
  assert.deepEqual(trickBox({ tileWidth: 640, tileHeight: 268, dpr: 2, target: 307 }), { width: 320, height: 134, scale: 1 });
  // A tiny window: the target on whole device px, smaller than the tile.
  const small = trickBox({ tileWidth: 640, tileHeight: 360, dpr: 2, target: 120 });
  assert.ok(small.width * 2 <= 640 && Number.isInteger(small.width * 2));
  assert.equal(trickBox({ tileWidth: 0, tileHeight: 360, dpr: 2, target: 300 }), null);
});

/** A cache over fake loads: `outcome(url)` decides decode success; dispose() calls are recorded. */
function rig({ maxBytes, outcome = () => true, now = () => 0 } = {}) {
  const disposed = [];
  const loads = [];
  const cache = createSheetCache({
    maxBytes,
    now,
    load: (url) => {
      loads.push(url);
      return { ready: Promise.resolve(outcome(url)), dispose: () => disposed.push(url) };
    },
  });
  return { cache, disposed, loads };
}

test('decoded sheets are capped by bytes (about eight 3200×1800 sheets), the farthest from the viewer go first', async () => {
  assert.equal(SHEET_CACHE_BYTES, 8 * 3200 * 1800 * 4);
  const bytes = sheetBytes(WIDE);
  const { cache, disposed } = rig({ maxBytes: SHEET_CACHE_BYTES });
  cache.focus(10);
  for (let sheet = 4; sheet <= 15; sheet++) await cache.preload(SHEET(sheet + 1), { sheet, bytes });
  assert.equal(cache.size, 8, 'never more than the cap');
  assert.ok(cache.bytes <= SHEET_CACHE_BYTES);
  // Around sheet 10 the farthest go first, each time the farthest from 10 at that moment: 4, 5, 6, then 14 (4 away)
  // rather than 7 (3 away).
  assert.deepEqual(disposed.map((url) => parseInt(url.slice(24, 88), 16) - 1), [4, 5, 6, 14]);
  assert.ok(cache.ready(SHEET(11)) && cache.ready(SHEET(16)));
  // The viewer scrubs to the start: what is far from there goes first.
  cache.focus(0);
  await cache.preload(SHEET(1), { sheet: 0, bytes });
  assert.equal(disposed.at(-1), SHEET(16));
});

test('a sheet of another title is dropped first; a failure is never cached; non-sheet URLs are refused', async () => {
  const bytes = sheetBytes(WIDE);
  const { cache, disposed, loads } = rig({ maxBytes: 2 * bytes, outcome: (url) => url !== SHEET(99) });
  await cache.preload(SHEET(50), { bytes }); // no sheet index: another manifest's
  await cache.preload(SHEET(1), { sheet: 0, bytes });
  await cache.preload(SHEET(2), { sheet: 1, bytes });
  assert.deepEqual(disposed, [SHEET(50)]);
  // A 404 (the set was replaced): false and dropped (never cached as a sheet).
  assert.equal(await cache.preload(SHEET(99), { sheet: 2, bytes }), false);
  assert.equal(cache.has(SHEET(99)), false);
  assert.equal(cache.failed(SHEET(99)), true);
  assert.equal(await cache.preload('https://evil.example/sheet.jpg'), false);
  assert.equal(await cache.preload('/api/media/v1/artwork/abc'), false);
  cache.clear();
  assert.equal(cache.size, 0);
  assert.equal(cache.bytes, 0);
  assert.equal(cache.failed(SHEET(99)), false, 'clear() forgets failures too');
});

test('a gone sheet is not asked for again on every pointer move: a few seconds, or until the manifest is read again', async () => {
  let now = 0;
  const bytes = sheetBytes(WIDE);
  const { cache, loads } = rig({ maxBytes: 4 * bytes, outcome: (url) => url !== SHEET(25), now: () => now });
  assert.equal(await cache.preload(SHEET(25), { sheet: 24, bytes }), false);
  for (let move = 0; move < 40; move++) {
    now += 100;
    assert.equal(await cache.preload(SHEET(25), { sheet: 24, bytes }), false);
  }
  assert.equal(loads.filter((url) => url === SHEET(25)).length, 1, '40 moves over its range: one request');
  now += SHEET_RETRY_MS;
  await cache.preload(SHEET(25), { sheet: 24, bytes });
  assert.equal(loads.filter((url) => url === SHEET(25)).length, 2, 'asked again once the pause is over');
  cache.forgetFailures();
  await cache.preload(SHEET(25), { sheet: 24, bytes });
  assert.equal(loads.filter((url) => url === SHEET(25)).length, 3, 'the manifest was read again: asked again at once');
});

test('sheets of the manifest being looked at stay; another manifest\'s (Home\'s strip, the last title) go first', async () => {
  const bytes = sheetBytes(WIDE);
  const OTHER = { ...WIDE, sheets: [SHEET(500), SHEET(501)] };
  assert.equal(sheetGroup(WIDE), SHEET(1));
  assert.equal(sheetGroup(null), null);
  const { cache, disposed } = rig({ maxBytes: 3 * bytes });
  await cache.preload(SHEET(500), { sheet: 0, bytes, group: sheetGroup(OTHER) });
  await cache.preload(SHEET(501), { sheet: 1, bytes, group: sheetGroup(OTHER) });
  cache.focus(0, sheetGroup(WIDE));
  await cache.preload(SHEET(1), { sheet: 0, bytes, group: sheetGroup(WIDE) });
  await cache.preload(SHEET(2), { sheet: 1, bytes, group: sheetGroup(WIDE) });
  assert.deepEqual(disposed, [SHEET(500)], 'the other manifest\'s sheet 0 goes before this manifest\'s sheet 1 (same index)');
  await cache.preload(SHEET(3), { sheet: 2, bytes, group: sheetGroup(WIDE) });
  assert.deepEqual(disposed, [SHEET(500), SHEET(501)]);
});

test('session changes: a version PATCH keeps the URL but re-reads and drops; the timeline and master count too', () => {
  const base = { sessionId: 'ps_a', versionId: 9, method: 'transcode', playbackUrl: '/m1.m3u8', trickplayUrl: '/api/media/v1/playback/sessions/ps_a/trickplay.json' };
  assert.deepEqual(trickplayChange(base, { ...base }), { reread: false, drop: false }, 'nothing changed');
  assert.deepEqual(trickplayChange(base, { ...base, versionId: 1009 }), { reread: true, drop: true }, 'another version, same URL');
  assert.deepEqual(trickplayChange({ ...base, method: 'directPlay' }, base), { reread: true, drop: true }, 'Direct Play → HLS: another zero');
  assert.deepEqual(trickplayChange(base, { ...base, playbackUrl: '/m2.m3u8' }), { reread: true, drop: false }, 'a new master (burn-in, audio): read again, keep meanwhile');
  assert.deepEqual(trickplayChange(base, { ...base, sessionId: 'ps_b', trickplayUrl: '/api/media/v1/playback/sessions/ps_b/trickplay.json' }), { reread: true, drop: false }, 'a recreate of the same version');
  assert.deepEqual(trickplayChange(base, { ...base, trickplayUrl: null }), { reread: false, drop: true }, 'no thumbnails any more');
  assert.deepEqual(trickplayChange(null, base), { reread: true, drop: true }, 'a first session');
});

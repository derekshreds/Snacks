// Trickplay thumbnails: manifest validation, sprite-sheet geometry, the tooltip box and the decoded-
// sheet cache. DOM-free except preloadSheet(), which uses Image when available.
//
// Manifest: { intervalSeconds, tileWidth, tileHeight, columns, rows, sheets: [url…] } — the geometry is the server's
// (currently 640 px tiles in 5×5 sheets of 3200×1800 for 16:9, 640×268 in 5×6 for scope films, 5 s intervals under 20 min);
// nothing here assumes a size. Sheet i covers thumbnails [i·columns·rows, (i+1)·columns·rows); thumbnail n shows time
// n·interval on the session's own timeline. A Continue card's reference (/home) is the same shape plus
// `timeOffsetSeconds`: a stored position p shows thumbnail floor((p + timeOffsetSeconds) / intervalSeconds).
//
// Decoded sheets are big (3200×1800 ≈ 23 MB each once decoded), so the cache is capped by bytes, not by count: about
// eight sheets, the ones farthest from where the viewer is looking (the playhead or the scrub position) go first, and
// sheets of another manifest (another title, Home's "Previously" strip) before any of the one being looked at. The
// player's tooltip and Home's filmstrip share it, so a sheet both show is fetched and decoded once. A sheet that failed
// (404: the set was replaced) is not asked for again for a few seconds, nor after that until the manifest is read again
// (forgetFailedSheets) — a pointer resting on its range never repeats the request on every move.

const SHEET_URL = /^\/api\/media\/v1\/trickplay\/[A-Fa-f0-9]{64}\.jpg$/;

/** Bytes a decoded sheet holds (RGBA). */
export function sheetBytes(manifest) {
  if (!manifest) return 0;
  return manifest.tileWidth * manifest.columns * manifest.tileHeight * manifest.rows * 4;
}

/** The decoded-sheet cache's cap: eight sheets of the server's 16:9 geometry, 3200×1800 (≈ 184 MB). */
export const SHEET_CACHE_BYTES = 8 * 3200 * 1800 * 4;

/** Tries after a first manifest read answered 503 (the set is still being made), like subtitles. */
export const MANIFEST_RETRIES = 5;

/**
 * When to read the manifest again after `error` on read number `attempt` (0 = the first): ms, or null for never. Only
 * a 503 (still being made) is retried, honouring Retry-After within 1–30 s (2 s when absent); a 404 means this version
 * has no thumbnails, a 410 that the session ended.
 */
export function manifestRetryMs(error, attempt, retries = MANIFEST_RETRIES) {
  if (error?.status !== 503 || attempt >= retries) return null;
  const after = Number(error.retryAfterSeconds);
  return Math.min(30, Math.max(1, Number.isFinite(after) && after > 0 ? after : 2)) * 1000;
}

/**
 * What a session change (a PATCH answer, a recreate) means for the thumbnails: { reread, drop }.
 *   reread  read the manifest again: its URL changed, or the session now plays another version (the server builds the
 *           URL per session, so a version PATCH keeps it), another timeline (Direct Play ↔ HLS: an HLS session of a file
 *           that starts more than 10 s in has its own zero) or another master (playbackUrl);
 *   drop    the current manifest is wrong until then: another version or timeline (the same version's pictures stay
 *           until the new manifest lands), or no thumbnails at all.
 */
export function trickplayChange(before, after) {
  const url = (session) => session?.trickplayUrl ?? null;
  const version = (session) => session?.versionId ?? null;
  const direct = (session) => session?.method === 'directPlay';
  const otherVersion = version(before) !== version(after);
  const otherTimeline = Boolean(before && after) && direct(before) !== direct(after);
  const drop = otherVersion || otherTimeline || !url(after);
  const reread = Boolean(url(after)) && (url(before) !== url(after) || otherVersion || otherTimeline
    || (before?.playbackUrl ?? null) !== (after?.playbackUrl ?? null));
  return { reread, drop };
}

/** Returns a sanitized manifest or null when it is unusable. */
export function normalizeManifest(raw) {
  if (!raw || typeof raw !== 'object') return null;
  const int = (value) => (Number.isInteger(value) && value > 0 ? value : null);
  const interval = Number(raw.intervalSeconds);
  const offset = Number(raw.timeOffsetSeconds);
  const manifest = {
    intervalSeconds: Number.isFinite(interval) && interval > 0 ? interval : null,
    tileWidth: int(raw.tileWidth),
    tileHeight: int(raw.tileHeight),
    columns: int(raw.columns),
    rows: int(raw.rows),
    sheets: Array.isArray(raw.sheets) ? raw.sheets.filter((url) => typeof url === 'string' && SHEET_URL.test(url)) : [],
  };
  // Continue cards only (a session's manifest has none): seconds to add to a stored position.
  if (raw.timeOffsetSeconds !== undefined && raw.timeOffsetSeconds !== null && Number.isFinite(offset)) manifest.timeOffsetSeconds = offset;
  if (!manifest.intervalSeconds || !manifest.tileWidth || !manifest.tileHeight || !manifest.columns || !manifest.rows) return null;
  if (!manifest.sheets.length || manifest.sheets.length !== raw.sheets.length) return null;
  return manifest;
}

/** Tile for time t (the session's timeline): { url, sheet, index, column, row, columns, rows, tileWidth, tileHeight, aspect, time } or null. */
export function tileAt(manifest, t) {
  if (!manifest || !Number.isFinite(t)) return null;
  const perSheet = manifest.columns * manifest.rows;
  const total = manifest.sheets.length * perSheet;
  const index = Math.min(total - 1, Math.max(0, Math.floor(t / manifest.intervalSeconds)));
  const sheet = Math.floor(index / perSheet);
  const within = index % perSheet;
  return {
    url: manifest.sheets[sheet],
    sheet,
    index,
    column: within % manifest.columns,
    row: Math.floor(within / manifest.columns),
    columns: manifest.columns,
    rows: manifest.rows,
    tileWidth: manifest.tileWidth,
    tileHeight: manifest.tileHeight,
    aspect: manifest.tileWidth / manifest.tileHeight,
    time: index * manifest.intervalSeconds,
  };
}

/** The tile a stored resume position shows (a Continue card's reference: position + timeOffsetSeconds). */
export function tileAtPosition(manifest, positionSeconds) {
  if (!manifest || !Number.isFinite(positionSeconds)) return null;
  return tileAt(manifest, positionSeconds + (manifest.timeOffsetSeconds ?? 0));
}

/**
 * "Previously" (the Continue pick-up stage): up to `count` tiles ending at the stop, oldest first, spread over
 * the last few minutes (never closer than one interval, never before the start). Each carries `resumeAt`: the stored-
 * position seconds that tile shows (what Resume from that frame plays from).
 */
export function previouslyTiles(manifest, positionSeconds, { count = 5, spanSeconds = 240 } = {}) {
  const last = tileAtPosition(manifest, positionSeconds);
  if (!last) return [];
  const interval = manifest.intervalSeconds;
  const step = Math.max(1, Math.round(Math.min(spanSeconds, last.time) / Math.max(1, count - 1) / interval));
  const tiles = [];
  for (let k = count - 1; k >= 0; k--) {
    const index = last.index - k * step;
    if (index < 0) continue;
    const tile = tileAt(manifest, index * interval);
    tiles.push({ ...tile, resumeAt: Math.max(0, tile.time - (manifest.timeOffsetSeconds ?? 0)) });
  }
  return tiles;
}

/**
 * The tooltip's thumbnail box in CSS px for a box of about `target` CSS px wide at `dpr`: a tile drawn 1:1 on device
 * pixels when that is close to the target (640 px tiles at DPR 2 → 320 CSS px), else an exact 1:2 or 1:3 reduction,
 * else the target on whole device pixels. Never larger than the tile (an upscaled thumbnail is soft on a 4K screen).
 * Returns { width, height, scale } (scale = device px per tile px).
 */
export function trickBox({ tileWidth, tileHeight, dpr = 1, target }) {
  const ratio = dpr > 0 ? dpr : 1;
  if (!(tileWidth > 0 && tileHeight > 0 && target > 0)) return null;
  for (const divisor of [1, 2, 3]) {
    const width = tileWidth / divisor / ratio;
    if (width >= target * 0.75 && width <= target * 1.35) return { width, height: tileHeight / divisor / ratio, scale: 1 / divisor };
  }
  const device = Math.min(tileWidth, Math.round(target * ratio));
  const scale = device / tileWidth;
  return { width: device / ratio, height: Math.round(tileHeight * scale) / ratio, scale };
}

// ---- Decoded sheets: a byte-capped cache, farthest from the viewer's place first -------------------------------

/** The manifest a sheet belongs to, for the cache's eviction order (its first sheet's URL is unique to it). */
export const sheetGroup = (manifest) => manifest?.sheets?.[0] ?? null;

/** A failed sheet is not asked for again this soon (the scrubber asks on every pointer move over its range). */
export const SHEET_RETRY_MS = 5000;

/**
 * A cache of decoded sheets (DOM-free core: `load(url)` returns { ready: Promise<boolean>, dispose() }).
 *   cache.preload(url, { sheet, bytes, group })  → Promise<boolean> (true once decoded; false on error — never cached)
 *   cache.ready(url)                             → true when decoded
 *   cache.focus(sheet, group)                    → where the viewer is (eviction keeps the sheets around it)
 *   cache.forgetFailures()                       → failed sheets may be asked for again (the manifest was read again)
 */
export function createSheetCache({ maxBytes = SHEET_CACHE_BYTES, load, now = () => Date.now(), retryMs = SHEET_RETRY_MS } = {}) {
  const entries = new Map(); // url → { promise, decoded, bytes, sheet, group, used, handle }
  const failed = new Map(); // url → when it failed
  let total = 0;
  let focus = 0;
  let focusGroup = null;
  let clock = 0;

  function drop(url) {
    const entry = entries.get(url);
    if (!entry) return;
    entries.delete(url);
    total -= entry.bytes;
    entry.handle?.dispose?.();
  }

  function evict(keep) {
    while (total > maxBytes && entries.size > 1) {
      let victim = null;
      let worst = -1;
      for (const [url, entry] of entries) {
        if (url === keep) continue;
        // A sheet of another manifest (or of none) is farthest of all; ties go to the least recently used.
        const other = entry.sheet === null || (focusGroup !== null && entry.group !== focusGroup);
        const distance = other ? Infinity : Math.abs(entry.sheet - focus);
        if (distance > worst || (distance === worst && entry.used < entries.get(victim).used)) {
          worst = distance;
          victim = url;
        }
      }
      if (victim === null) return;
      drop(victim);
    }
  }

  return {
    preload(url, { sheet = null, bytes = 3200 * 1800 * 4, group = null } = {}) {
      if (!url || !SHEET_URL.test(url)) return Promise.resolve(false);
      let entry = entries.get(url);
      if (entry) {
        entry.used = ++clock;
        if (Number.isInteger(sheet)) entry.sheet = sheet;
        if (group !== null) entry.group = group;
        return entry.promise;
      }
      if (failed.has(url)) {
        if (now() - failed.get(url) < retryMs) return Promise.resolve(false);
        failed.delete(url);
      }
      const handle = load(url);
      if (!handle) return Promise.resolve(false);
      entry = { promise: null, decoded: false, bytes, sheet: Number.isInteger(sheet) ? sheet : null, group, used: ++clock, handle };
      entry.promise = handle.ready.then((ok) => {
        if (entries.get(url) !== entry) return ok;
        if (ok) entry.decoded = true;
        else {
          // A failure is never cached as a sheet (a 404 means the set is gone: the caller re-reads the manifest), but
          // it is not asked for again for a while either.
          drop(url);
          failed.set(url, now());
        }
        return ok;
      });
      entries.set(url, entry);
      total += bytes;
      evict(url);
      return entry.promise;
    },
    ready: (url) => Boolean(entries.get(url)?.decoded),
    failed: (url) => failed.has(url),
    focus(sheet, group = null) {
      if (Number.isInteger(sheet)) focus = sheet;
      if (group !== null) focusGroup = group;
    },
    forgetFailures() {
      failed.clear();
    },
    clear() {
      for (const url of [...entries.keys()]) drop(url);
      failed.clear();
      focusGroup = null;
    },
    get bytes() {
      return total;
    },
    get size() {
      return entries.size;
    },
    has: (url) => entries.has(url),
  };
}

function loadImage(url) {
  if (typeof Image === 'undefined') return null;
  let image = new Image();
  image.decoding = 'async';
  image.src = url;
  return {
    ready: image.decode().then(() => true, () => false),
    dispose() {
      image = null; // the decoded bitmap is released with the last reference
    },
  };
}

const sheets = createSheetCache({ load: loadImage });

/** Starts loading a sheet image (immutable; the shell caches it on disk). Resolves true when decoded, false on error. */
export function preloadSheet(url, options) {
  return sheets.preload(url, options);
}

/** True once preloadSheet(url) has decoded the sheet (show it without a flash of nothing). */
export function sheetReady(url) {
  return sheets.ready(url);
}

/** Where the viewer is looking (the sheet of the playhead or the scrub position, of `group`): the cache keeps those near it. */
export function focusSheet(sheet, group = null) {
  sheets.focus(sheet, group);
}

/** The manifest was read again: sheets that failed may be asked for once more. */
export function forgetFailedSheets() {
  sheets.forgetFailures();
}

/** What the decoded-sheet cache holds now: { bytes, size } (the stats overlay and live checks read it). */
export function sheetCacheStats() {
  return { bytes: sheets.bytes, size: sheets.size };
}

/** Drops every decoded sheet (a profile switch, the player closing for good). */
export function clearSheets() {
  sheets.clear();
}

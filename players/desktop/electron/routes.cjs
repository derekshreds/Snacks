'use strict';
// Allow-list of the Player API v1 routes the renderer may reach through
// snacks://app/api/media/v1/…. Anything not listed here never leaves the app.
//
// Each route declares: methods, path segments (literal strings or anchored RegExps), typed query
// keys, an optional JSON request body, and a response "kind" that fixes the accepted upstream
// MIME types, size caps, timeouts and cache mode (see KINDS).

const API_PREFIX = '/api/media/v1/';

// ── Path segment grammars ───────────────────────────────────────────────────────────────────
const SEG = Object.freeze({
  id: /^[1-9][0-9]{0,15}$/,                 // catalog item / person / library ids
  session: /^[A-Za-z0-9_-]{8,128}$/,        // playback session ids ("ps_…")
  token: /^[A-Za-z0-9_-]{1,128}$/,          // variant ids, plan hashes
  index: /^[0-9]{1,4}$/,                    // audio stream index
  segment: /^[0-9]{1,9}\.m4s$/,             // "{n}.m4s"
  initN: /^[0-9]{1,9}\.mp4$/,               // "init/{n}.mp4" (an init segment per media segment)
  vtt: /^[A-Za-z0-9_-]{1,64}\.vtt$/,        // "{subtitleId}.vtt"
  ass: /^[A-Za-z0-9_-]{1,64}\.ass$/,        // "{subtitleId}.ass" (the original ASS/SSA script)
  ordinal: /^(?:0|[1-9][0-9]{0,2})$/,       // "fonts/{ordinal}": a font's position in the file's font list
  sha256: /^[A-Fa-f0-9]{64}$/,
  sha256Jpg: /^[A-Fa-f0-9]{64}\.jpg$/,
  previewMp4: /^[A-Za-z0-9_-]{16,128}\.mp4$/,
});

// ── Typed query values ──────────────────────────────────────────────────────────────────────
const q = {
  int: (min, max) => ({ type: 'int', min, max }),
  num: (min, max) => ({ type: 'number', min, max }),
  bool: { type: 'bool' },
  oneOf: (...values) => ({ type: 'enum', values }),
  listOf: (...values) => ({ type: 'list', values }),
  str: max => ({ type: 'string', max }),
  csv: (pattern, maxItems) => ({ type: 'csv', pattern, maxItems }),
  match: pattern => ({ type: 'match', pattern }),
};
// An IANA time zone for /home's day names ("Added Tuesday"; the `?tz=` query): the server's own grammar.
const TIME_ZONE = /^[A-Za-z0-9_+\-/]{1,64}$/;
const ITEM_TYPES = ['movie', 'show', 'season', 'episode', 'artist', 'album', 'track'];
const PAGE = { skip: q.int(0, 10_000_000), take: q.int(1, 200) };
const ITEM_FILTERS = {
  type: q.listOf(...ITEM_TYPES),
  libraryId: q.int(1, Number.MAX_SAFE_INTEGER),
  genre: q.str(100),
  decade: q.int(1800, 2200),
  contentRating: q.str(32),
  resolution: q.oneOf('4K', 'HD', 'SD'),
  hdr: q.bool,
  watched: q.oneOf('false', 'true', 'inProgress'),
  inMyList: q.bool,
  sort: q.oneOf('added', 'title', 'year', 'rating', 'lastPlayed', 'listAdded', 'episodeAdded', 'random'),
  seed: q.int(0, 2_147_483_647),
  order: q.oneOf('asc', 'desc'),
  ...PAGE,
};
const ARTWORK_WIDTHS = ['32', '92', '185', '342', '500', '780', '1280', '1920', '2560', '3840'];

// ── Response kinds ──────────────────────────────────────────────────────────────────────────
const MB = 1024 * 1024;
const MEDIA_TYPE = /^(video|audio)\/[a-z0-9.+-]{1,64}$/;
const KINDS = Object.freeze({
  // JSON documents and mutations. Never cached by the shell (per-profile data); the renderer
  // revalidates with If-None-Match itself.
  json: { types: ['application/json'], maxBytes: 5 * MB, headersMs: 60_000, totalMs: 60_000, cache: 'no-store' },
  // Content-addressed raster images: immutable, kept in the persistent HTTP cache across launches.
  image: { types: ['image/jpeg', 'image/png', 'image/webp', 'image/avif'], maxBytes: 8 * MB, headersMs: 60_000, totalMs: 60_000, cache: 'default', passCacheControl: true },
  // HLS playlists are buffered and every URI is validated before the renderer sees them.
  playlist: { types: ['application/vnd.apple.mpegurl', 'application/x-mpegurl', 'audio/mpegurl', 'audio/x-mpegurl'], maxBytes: 1 * MB, headersMs: 45_000, totalMs: 60_000, cache: 'no-store', playlist: true },
  // fMP4 init + media segments. On-demand segments may be held ~20 s server-side before headers.
  segment: { types: ['video/iso.segment', 'video/mp4', 'audio/mp4', 'application/mp4', 'application/octet-stream'], headersMs: 45_000, idleMs: 30_000, cache: 'no-store' },
  // Direct Play files and music streams: long-lived Range responses, idle-timed only.
  media: { types: [MEDIA_TYPE, 'application/octet-stream'], headersMs: 30_000, idleMs: 60_000, cache: 'no-store', range: true },
  // Motion previews: small immutable MP4s.
  preview: { types: ['video/mp4'], maxBytes: 12 * MB, headersMs: 30_000, idleMs: 30_000, cache: 'default', range: true, passCacheControl: true },
  vtt: { types: ['text/vtt'], maxBytes: 8 * MB, headersMs: 45_000, totalMs: 60_000, cache: 'no-store' },
  // Styled subtitles: an ASS/SSA script, capped like the server caps a text track (32 MB: typeset signs can
  // be large), with X-Snacks-Subtitle-Styled (proxy.cjs); the file's font attachments, 32 MB each like the server's.
  ass: { types: ['text/x-ssa'], maxBytes: 32 * MB, headersMs: 45_000, idleMs: 30_000, cache: 'no-store' },
  font: { types: ['font/ttf', 'font/otf', 'font/collection', 'font/woff', 'font/woff2'], maxBytes: 32 * MB, headersMs: 45_000, idleMs: 30_000, cache: 'no-store' },
  // Server-sent events: open-ended; the server pings every 25 s.
  sse: { types: ['text/event-stream'], headersMs: 30_000, idleMs: 90_000, cache: 'no-store' },
});

// ── Route table ─────────────────────────────────────────────────────────────────────────────
// `body`: 'json' (required JSON body on POST/PUT/PATCH), 'optional-json', or undefined (no body).
// `auth: false` marks the one public route. `supersede` names the hls.js loader whose newer
// request makes an older still-pending one obsolete (see proxy.cjs): hls.js runs one media
// fragment loader and one init-segment loader per stream controller, and each aborts its
// previous request before starting the next ("only one may load at any given time").
const S = SEG;
const ROUTES = [
  { name: 'server', methods: ['GET'], path: ['server'], kind: 'json', auth: false },
  { name: 'home', methods: ['GET'], path: ['home'], kind: 'json', query: { tz: q.match(TIME_ZONE) } },
  { name: 'items', methods: ['GET'], path: ['items'], kind: 'json', query: ITEM_FILTERS },
  { name: 'items.index', methods: ['GET'], path: ['items', 'index'], kind: 'json', query: ITEM_FILTERS },
  { name: 'item', methods: ['GET'], path: ['items', S.id], kind: 'json' },
  { name: 'item.children', methods: ['GET'], path: ['items', S.id, 'children'], kind: 'json', query: PAGE },
  { name: 'item.related', methods: ['GET'], path: ['items', S.id, 'related'], kind: 'json' },
  { name: 'item.state', methods: ['PUT'], path: ['items', S.id, 'state'], kind: 'json', body: 'json' },
  { name: 'item.watched', methods: ['POST', 'DELETE'], path: ['items', S.id, 'watched'], kind: 'json', body: 'optional-json' },
  { name: 'item.played', methods: ['POST'], path: ['items', S.id, 'played'], kind: 'json', body: 'json' },
  { name: 'item.stream', methods: ['GET', 'HEAD'], path: ['items', S.id, 'stream'], kind: 'media', query: { codecs: q.csv(/^[a-z0-9]{1,16}$/, 16) } },
  { name: 'person', methods: ['GET'], path: ['people', S.id], kind: 'json' },
  { name: 'search', methods: ['GET'], path: ['search'], kind: 'json', query: { q: q.str(200), types: q.listOf(...ITEM_TYPES), take: q.int(1, 50) } },
  { name: 'libraries', methods: ['GET'], path: ['libraries'], kind: 'json' },
  { name: 'me', methods: ['GET'], path: ['me'], kind: 'json' },
  { name: 'me.preferences', methods: ['GET', 'PUT'], path: ['me', 'preferences'], kind: 'json', body: 'json' },
  { name: 'me.history', methods: ['GET'], path: ['me', 'history'], kind: 'json', query: PAGE },
  { name: 'me.sessions', methods: ['GET'], path: ['me', 'sessions'], kind: 'json' },
  { name: 'me.session', methods: ['DELETE'], path: ['me', 'sessions', S.session], kind: 'json' },
  { name: 'me.continue', methods: ['DELETE'], path: ['me', 'continue', S.id], kind: 'json' },
  { name: 'playback.create', methods: ['POST'], path: ['playback', 'sessions'], kind: 'json', body: 'json' },
  { name: 'playback.session', methods: ['PATCH', 'DELETE'], path: ['playback', 'sessions', S.session], kind: 'json', body: 'json', query: { positionSeconds: q.num(0, 1e7) } },
  { name: 'playback.progress', methods: ['POST'], path: ['playback', 'sessions', S.session, 'progress'], kind: 'json', body: 'json' },
  { name: 'playback.master', methods: ['GET'], path: ['playback', 'sessions', S.session, 'master.m3u8'], kind: 'playlist', session: true },
  { name: 'playback.video.playlist', methods: ['GET'], path: ['playback', 'sessions', S.session, 'video', S.token, S.token, 'index.m3u8'], kind: 'playlist', session: true },
  { name: 'playback.video.init', methods: ['GET'], path: ['playback', 'sessions', S.session, 'video', S.token, S.token, 'init.mp4'], kind: 'segment', session: true, supersede: 'video-init' },
  // A rung whose segments come from different encoders names each segment's producer init
  // (EXT-X-MAP:URI="init/{n}.mp4"); hls.js loads it like init.mp4. Video only: the contract has no
  // per-segment init for audio renditions.
  { name: 'playback.video.initN', methods: ['GET'], path: ['playback', 'sessions', S.session, 'video', S.token, S.token, 'init', S.initN], kind: 'segment', session: true, supersede: 'video-init' },
  { name: 'playback.video.segment', methods: ['GET'], path: ['playback', 'sessions', S.session, 'video', S.token, S.token, S.segment], kind: 'segment', session: true, supersede: 'video' },
  { name: 'playback.audio.playlist', methods: ['GET'], path: ['playback', 'sessions', S.session, 'audio', S.index, S.token, 'index.m3u8'], kind: 'playlist', session: true },
  { name: 'playback.audio.init', methods: ['GET'], path: ['playback', 'sessions', S.session, 'audio', S.index, S.token, 'init.mp4'], kind: 'segment', session: true, supersede: 'audio-init' },
  { name: 'playback.audio.segment', methods: ['GET'], path: ['playback', 'sessions', S.session, 'audio', S.index, S.token, S.segment], kind: 'segment', session: true, supersede: 'audio' },
  { name: 'playback.file', methods: ['GET', 'HEAD'], path: ['playback', 'sessions', S.session, 'file'], kind: 'media', session: true },
  { name: 'playback.subtitles', methods: ['GET'], path: ['playback', 'sessions', S.session, 'subtitles', S.vtt], kind: 'vtt', session: true },
  { name: 'playback.subtitles.ass', methods: ['GET'], path: ['playback', 'sessions', S.session, 'subtitles', S.ass], kind: 'ass', session: true },
  { name: 'playback.fonts', methods: ['GET'], path: ['playback', 'sessions', S.session, 'fonts'], kind: 'json', session: true },
  { name: 'playback.font', methods: ['GET'], path: ['playback', 'sessions', S.session, 'fonts', S.ordinal], kind: 'font', session: true },
  { name: 'playback.trickplay', methods: ['GET'], path: ['playback', 'sessions', S.session, 'trickplay.json'], kind: 'json', session: true },
  { name: 'trickplay.sheet', methods: ['GET'], path: ['trickplay', S.sha256Jpg], kind: 'image' },
  { name: 'artwork', methods: ['GET'], path: ['artwork', S.sha256], kind: 'image', query: { w: q.oneOf(...ARTWORK_WIDTHS) } },
  { name: 'preview', methods: ['GET', 'HEAD'], path: ['previews', S.previewMp4], kind: 'preview' },
  { name: 'events', methods: ['GET'], path: ['events'], kind: 'sse' },
].map(route => Object.freeze({ auth: true, query: {}, ...route }));

// Sign-in, PIN, profile switching and sign-out are shell IPC calls; tokens never reach the renderer.
function isBlockedPath(subpath) {
  return subpath === 'auth' || subpath.startsWith('auth/') || subpath === 'profiles' || subpath.startsWith('profiles/');
}

// ── Matching ────────────────────────────────────────────────────────────────────────────────
// Returns { route, params } | { error: 'not_found' | 'method_not_allowed' }.
function matchRoute(method, subpath) {
  const parts = subpath.split('/');
  let methodMismatch = false;
  for (const route of ROUTES) {
    if (route.path.length !== parts.length) continue;
    const params = [];
    let ok = true;
    for (let i = 0; i < parts.length && ok; i++) {
      const spec = route.path[i];
      if (typeof spec === 'string') ok = spec === parts[i];
      else if (spec.test(parts[i])) params.push(parts[i]);
      else ok = false;
    }
    if (!ok) continue;
    if (!route.methods.includes(method)) { methodMismatch = true; continue; }
    return { route, params };
  }
  return { error: methodMismatch ? 'method_not_allowed' : 'not_found' };
}

// The raw request path must be plain: no escapes, backslashes, dot segments or empty segments.
function isPlainApiPath(pathname) {
  if (typeof pathname !== 'string' || pathname.length > 1024 || !pathname.startsWith(API_PREFIX)) return false;
  if (/[%\\\0]/.test(pathname)) return false;
  const subpath = pathname.slice(API_PREFIX.length);
  if (!subpath) return false;
  return subpath.split('/').every(part => part !== '' && part !== '.' && part !== '..' && /^[A-Za-z0-9_.-]+$/.test(part));
}

// Validates the query against the route's typed keys and returns a canonical query string
// (values unchanged, unknown or repeated keys rejected).
function validateQuery(route, searchParams) {
  const out = new URLSearchParams();
  const seen = new Set();
  for (const [key, value] of searchParams) {
    const spec = Object.hasOwn(route.query, key) ? route.query[key] : null;
    if (!spec) return { error: `Unsupported query parameter "${key.slice(0, 40)}".` };
    if (seen.has(key)) return { error: `Repeated query parameter "${key}".` };
    seen.add(key);
    if (!isValidQueryValue(spec, value)) return { error: `Invalid value for "${key}".` };
    out.append(key, value);
  }
  return { query: out.toString() };
}

function isValidQueryValue(spec, value) {
  if (typeof value !== 'string' || value.length > 512) return false;
  switch (spec.type) {
    case 'int': {
      if (!/^-?[0-9]{1,16}$/.test(value)) return false;
      const n = Number(value);
      return Number.isSafeInteger(n) && n >= spec.min && n <= spec.max;
    }
    case 'number': {
      if (!/^[0-9]{1,10}(\.[0-9]{1,6})?$/.test(value)) return false;
      const n = Number(value);
      return Number.isFinite(n) && n >= spec.min && n <= spec.max;
    }
    case 'bool': return value === 'true' || value === 'false';
    case 'enum': return spec.values.includes(value);
    case 'list': {
      const items = value.split(',');
      return items.length <= spec.values.length && new Set(items).size === items.length && items.every(item => spec.values.includes(item));
    }
    case 'match': return spec.pattern.test(value);
    case 'csv': {
      const items = value.split(',');
      return items.length <= spec.maxItems && items.every(item => spec.pattern.test(item));
    }
    case 'string': return value.length <= spec.max && !/[\u0000-\u001f\u007f]/.test(value);
    default: return false;
  }
}

// ── Header grammars ─────────────────────────────────────────────────────────────────────────
const SINGLE_RANGE = /^bytes=(?:[0-9]{1,15}-[0-9]{0,15}|-[0-9]{1,15})$/;
function isValidRange(value) {
  if (!SINGLE_RANGE.test(value)) return false;
  const [start, end] = value.slice(6).split('-');
  return start === '' || end === '' || Number(start) <= Number(end);
}
const PRINTABLE = /^[ -~]{1,512}$/;
function isJsonContentType(value) {
  return /^application\/json\s*(;\s*charset=(utf-8|"utf-8")\s*)?$/i.test(value || '');
}
function mimeOf(contentType) {
  return String(contentType || '').split(';')[0].trim().toLowerCase();
}
function isAllowedType(kind, contentType) {
  const mime = mimeOf(contentType);
  return KINDS[kind].types.some(type => (typeof type === 'string' ? type === mime : type.test(mime)));
}

// ── Playlist validation ─────────────────────────────────────────────────────────────────────
// Every URI in a playlist (URI lines and URI="…" attributes) must be a plain relative path
// that resolves to a playback route of the same session. Defense in depth behind the CSP.
const RELATIVE_URI = /^[A-Za-z0-9_][A-Za-z0-9_./-]{0,255}$/;
function validatePlaylist(text, playlistPath, sessionId) {
  if (text.charCodeAt(0) === 0xfeff) text = text.slice(1);
  if (!text.startsWith('#EXTM3U')) return 'The playlist is not an HLS playlist.';
  const check = uri => {
    if (!RELATIVE_URI.test(uri) || uri.split('/').some(part => part === '' || part === '.' || part === '..')) return false;
    const resolved = new URL(uri, 'https://x' + playlistPath).pathname;
    if (!isPlainApiPath(resolved)) return false;
    const match = matchRoute('GET', resolved.slice(API_PREFIX.length));
    return Boolean(match.route && match.route.session && match.params[0] === sessionId);
  };
  for (const raw of text.split('\n')) {
    const line = raw.trim();
    if (!line) continue;
    if (line.length > 4096) return 'A playlist line is too long.';
    if (line.startsWith('#')) {
      if (/^#EXT-X-KEY|^#EXT-X-SESSION-KEY/i.test(line) && !/METHOD=NONE/i.test(line)) return 'Encrypted playlists are not supported.';
      for (const m of line.matchAll(/URI="([^"]*)"/gi)) if (!check(m[1])) return 'The playlist references an unexpected resource.';
      if (/URI=(?!")/i.test(line)) return 'The playlist references an unexpected resource.';
      continue;
    }
    if (!check(line)) return 'The playlist references an unexpected resource.';
  }
  return null;
}

module.exports = {
  API_PREFIX, ROUTES, KINDS, SEG,
  isBlockedPath, matchRoute, isPlainApiPath, validateQuery, isValidQueryValue,
  isValidRange, isJsonContentType, isAllowedType, mimeOf, validatePlaylist, PRINTABLE,
};

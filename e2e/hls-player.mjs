#!/usr/bin/env node
// Plays one media-server playback session from start to end for the E2E scenarios and reports what a viewer would have seen.
//
//   node e2e/hls-player.mjs <baseUrl> <session.json> <out.json> [hls.min.js]
//
// <session.json> (a 0600 file the scenario writes) holds {sessionId, accessToken}. The token never reaches a command line:
// the browser gets it through the DevTools protocol, the fetcher keeps it in memory.
//
// Two modes (E2E_PLAYER=browser|fetch|auto, default auto):
//   browser — headless Chromium runs hls.js (a read-only copy of the player's vendored build, <hls.min.js>) in a page served
//             at the server's own origin; it plays at 1× from the start to `ended`, switches down one quality at
//             SWITCH_AT seconds (default 20), reports progress every 5 s like the player, and records every hls.js error,
//             every stall ('waiting' after playback began, outside a seek), HTTP 410s and the per-segment init URLs.
//   fetch   — no browser: a real-time HLS fetcher with a 60 s buffer (switching down one quality once its playhead passes
//             SWITCH_AT, as a player does: the segments it has not fetched yet come from the lower rung) reads the master and media playlists, checks that every
//             video segment of an open rung carries its own EXT-X-MAP, downloads each init and segment before its playback
//             deadline (a late one is a stall), parses the init's mdhd timescale and each fragment's tfdt/trun, and checks
//             that the decode timeline is contiguous across segments, producers and the quality switch.
// Both modes hash every per-segment producer init they load and report them per rung (initsByRung, maxInitsInOneRung): two
// distinct inits in one rung = segments of two producers decoded in one quality.
// auto picks browser when playwright-core and a Chromium are found, else fetch. playwright-core is looked up in
// E2E_PLAYWRIGHT_CORE (a path to the package), then SNACKS_PLAYER_DIR/node_modules/playwright-core (default: the
// desktop player in this repo, players/desktop); Chromium in E2E_CHROMIUM, then the Playwright browser cache, then a system
// Chrome/Chromium.
//
// While it runs it appends JSON lines to <out.json>.events: {"phase":"playing"|"switched"|"ended"|"failed", ...}, which the
// scenario watches to time its fault injection. Exit status 0 = played to the end with no stall, no fatal error and no 410
// (a non-fatal hls.js error, such as a bufferStalledError while the first segment loads, is recorded but not a failure).
import { createHash } from 'node:crypto';
import { existsSync, readdirSync, readFileSync, writeFileSync, appendFileSync } from 'node:fs';
import { homedir, platform } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const [baseUrl, sessionFile, outFile, hlsFile] = process.argv.slice(2);
if (!baseUrl || !sessionFile || !outFile) {
  console.error('usage: node hls-player.mjs <baseUrl> <session.json> <out.json> [hls.min.js]');
  process.exit(2);
}
const { sessionId, accessToken } = JSON.parse(readFileSync(sessionFile, 'utf8'));
const SWITCH_AT = Number(process.env.SWITCH_AT || 20);
const TIMEOUT_MS = Number(process.env.PLAY_TIMEOUT_SECONDS || 900) * 1000;
const t0 = Date.now();
const log = (m) => console.log(`[player +${((Date.now() - t0) / 1000).toFixed(1)}s] ${m}`);
const event = (phase, extra = {}) => appendFileSync(outFile + '.events', JSON.stringify({ phase, elapsedMs: Date.now() - t0, ...extra }) + '\n');
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
// The distinct producer inits each rung's segments were decoded with: per-segment init URLs (…/video/{variant}/{planHash}/init/{n}.mp4)
// grouped by rung (variant + plan hash), their bodies hashed. Two in one rung = segments of two producers in one quality.
const rungInits = new Map();
const recordInit = (url, body) => {
  const m = /\/video\/([^/]+\/[^/]+)\/init\/\d+\.mp4$/.exec(url);
  if (!m) return;
  if (!rungInits.has(m[1])) rungInits.set(m[1], new Set());
  rungInits.get(m[1]).add(createHash('sha256').update(body).digest('hex').slice(0, 16));
};
const initSummary = () => {
  const byRung = Object.fromEntries([...rungInits].map(([rung, hashes]) => [rung, [...hashes]]));
  return { initsByRung: byRung, maxInitsInOneRung: Math.max(0, ...[...rungInits.values()].map((h) => h.size)) };
};
const masterPath = `/api/media/v1/playback/sessions/${sessionId}/master.m3u8`;
const progressPath = `/api/media/v1/playback/sessions/${sessionId}/progress`;

/******************************************************************
 *  Browser lookup
 ******************************************************************/

function findPlaywright() {
  const here = dirname(fileURLToPath(import.meta.url));
  const candidates = [
    process.env.E2E_PLAYWRIGHT_CORE,
    process.env.SNACKS_PLAYER_DIR && join(process.env.SNACKS_PLAYER_DIR, 'node_modules', 'playwright-core'),
    resolve(here, '..', 'players', 'desktop', 'node_modules', 'playwright-core'),
  ].filter(Boolean);
  return candidates.find((c) => existsSync(join(c, 'index.mjs')));
}

function findChromium() {
  if (process.env.E2E_CHROMIUM) return existsSync(process.env.E2E_CHROMIUM) ? process.env.E2E_CHROMIUM : null;
  const cache = process.env.PLAYWRIGHT_BROWSERS_PATH
    || (platform() === 'darwin' ? join(homedir(), 'Library', 'Caches', 'ms-playwright') : join(homedir(), '.cache', 'ms-playwright'));
  if (existsSync(cache)) {
    const builds = readdirSync(cache).filter((d) => /^chromium-\d+$/.test(d)).sort().reverse();
    for (const build of builds) {
      const inner = [
        'chrome-mac-arm64/Google Chrome for Testing.app/Contents/MacOS/Google Chrome for Testing',
        'chrome-mac/Google Chrome for Testing.app/Contents/MacOS/Google Chrome for Testing',
        'chrome-mac-x64/Google Chrome for Testing.app/Contents/MacOS/Google Chrome for Testing',
        'chrome-mac/Chromium.app/Contents/MacOS/Chromium',
        'chrome-linux64/chrome', 'chrome-linux/chrome',
      ].map((p) => join(cache, build, p));
      const found = inner.find(existsSync);
      if (found) return found;
    }
  }
  return ['/Applications/Google Chrome.app/Contents/MacOS/Google Chrome', '/usr/bin/chromium', '/usr/bin/chromium-browser', '/usr/bin/google-chrome']
    .find(existsSync) ?? null;
}

/******************************************************************
 *  Browser mode
 ******************************************************************/

async function playInBrowser(playwrightDir, chromium) {
  const { chromium: launcher } = await import(pathToFileURL(join(playwrightDir, 'index.mjs')).href);
  const hlsSource = readFileSync(hlsFile, 'utf8');
  const browser = await launcher.launch({ executablePath: chromium, headless: true, args: ['--autoplay-policy=no-user-gesture-required'] });
  const result = { mode: 'browser', marks: {} };
  try {
    const page = await browser.newPage();
    const consoleErrors = [];
    page.on('console', (m) => { if (m.type() === 'error') consoleErrors.push(m.text().slice(0, 300)); });
    page.on('pageerror', (e) => consoleErrors.push('pageerror: ' + String(e).slice(0, 300)));
    page.on('response', async (res) => {
      if (res.status() !== 200 || !/\/init\/\d+\.mp4$/.test(res.url())) return;
      try { recordInit(res.url(), await res.body()); } catch { /* the page went away */ }
    });
    // The page and hls.js are served at the server's own origin (no CORS), from memory: nothing is added to the server.
    await page.route(`${baseUrl}/__e2e/**`, (route) => route.request().url().endsWith('/hls.min.js')
      ? route.fulfill({ status: 200, contentType: 'text/javascript', body: hlsSource })
      : route.fulfill({ status: 200, contentType: 'text/html',
                        body: '<!doctype html><meta charset="utf-8"><title>e2e</title><video id="v" muted playsinline></video><script src="/__e2e/hls.min.js"></script>' }));
    await page.goto(`${baseUrl}/__e2e/index.html`);
    await page.evaluate(({ master, progress, token, switchAt }) => {
      const v = document.getElementById('v');
      const p = window.__p = { errors: [], frags: [], inits: new Set(), stalls: [], progress: [], seeking: false, playing: false, switched: null, levels: [] };
      const now = () => performance.now();
      const hls = window.__hls = new Hls({
        startPosition: 0, testBandwidth: false, capLevelToPlayerSize: false, enableWorker: true, lowLatencyMode: false,
        maxBufferLength: 60, maxMaxBufferLength: 120, backBufferLength: 60,
        fragLoadPolicy: { default: { maxTimeToFirstByteMs: 30000, maxLoadTimeMs: 120000, timeoutRetry: { maxNumRetry: 2, retryDelayMs: 0, maxRetryDelayMs: 0 },
                                     errorRetry: { maxNumRetry: 6, retryDelayMs: 1000, maxRetryDelayMs: 8000 } } },
        xhrSetup: (xhr) => xhr.setRequestHeader('Authorization', 'Bearer ' + token),
      });
      hls.on(Hls.Events.ERROR, (_, d) => p.errors.push({ t: now(), type: d.type, details: d.details, fatal: d.fatal, code: d.response?.code ?? null }));
      hls.on(Hls.Events.FRAG_LOADED, (_, d) => {
        const f = d.frag;
        if (f.sn === 'initSegment') { p.inits.add(f.url.replace(/^.*\/video\//, '')); return; }
        if (f.type === 'main') p.frags.push({ sn: f.sn, level: f.level, ms: Math.round(f.stats.loading.end - f.stats.loading.start) });
        if (f.initSegment?.url) p.inits.add(f.initSegment.url.replace(/^.*\/video\//, ''));
      });
      for (const type of ['playing', 'waiting', 'seeking', 'seeked', 'ended']) {
        v.addEventListener(type, () => {
          if (type === 'seeking') p.seeking = true;
          if (type === 'playing') { p.seeking = false; p.playing = true; }
          if (type === 'waiting' && p.playing && !p.seeking && !v.ended) p.stalls.push({ t: now(), ct: +v.currentTime.toFixed(3) });
        });
      }
      // One quality down at switchAt: the next rung's chunks start right then, across the cluster.
      v.addEventListener('timeupdate', () => {
        if (p.switched || v.currentTime < switchAt || p.levels.length < 2) return;
        const target = hls.currentLevel >= 0 ? hls.currentLevel : hls.levels.length - 1;
        const lower = [...hls.levels.keys()].filter((i) => hls.levels[i].height < hls.levels[target].height).sort((a, b) => hls.levels[b].height - hls.levels[a].height)[0];
        if (lower === undefined) { p.switched = { skipped: true }; return; }
        p.switched = { from: hls.levels[target].height, to: hls.levels[lower].height, at: +v.currentTime.toFixed(3) };
        hls.currentLevel = lower;
      });
      // The lease: the player reports progress every few seconds (only progress renews it).
      setInterval(() => {
        fetch(progress, { method: 'POST', headers: { Authorization: 'Bearer ' + token, 'Content-Type': 'application/json' },
                          body: JSON.stringify({ positionSeconds: v.currentTime, state: v.paused ? 'paused' : 'playing' }) })
          .then((r) => p.progress.push(r.status)).catch(() => p.progress.push(0));
      }, 5000);
      hls.on(Hls.Events.MANIFEST_PARSED, () => {
        p.levels = hls.levels.map((l) => ({ height: l.height, bitrate: l.bitrate, codecs: l.videoCodec }));
        v.play().catch((e) => p.errors.push({ play: String(e) }));
      });
      hls.attachMedia(v);
      hls.loadSource(master);
    }, { master: baseUrl + masterPath, progress: baseUrl + progressPath, token: accessToken, switchAt: SWITCH_AT });

    const state = () => page.evaluate(() => {
      const v = document.getElementById('v'); const p = window.__p;
      return { ct: v.currentTime, duration: v.duration, ended: v.ended, error: v.error && { code: v.error.code, message: v.error.message },
               playing: p.playing, switched: p.switched, stalls: p.stalls.length, errors: p.errors.length };
    });
    const started = Date.now();
    let announcedPlay = false, announcedSwitch = false, last = 0;
    for (;;) {
      const s = await state();
      if (s.playing && !announcedPlay) { announcedPlay = true; result.marks.firstFrameMs = Date.now() - started; event('playing', { ct: s.ct }); log(`first frame after ${result.marks.firstFrameMs} ms`); }
      if (s.switched && !announcedSwitch) { announcedSwitch = true; event('switched', s.switched); log(`quality switch ${JSON.stringify(s.switched)}`); }
      if (s.ended) { log(`ended at ${s.ct.toFixed(1)} s`); break; }
      if (s.error) { result.marks.failure = 'video error ' + JSON.stringify(s.error); break; }
      if (Date.now() - started > TIMEOUT_MS) { result.marks.failure = 'timed out at ' + s.ct.toFixed(1) + ' s'; break; }
      if (Date.now() - last > 15000) { last = Date.now(); log(`currentTime ${s.ct.toFixed(1)} / ${Number(s.duration || 0).toFixed(1)} stalls ${s.stalls} errors ${s.errors}`); }
      await sleep(250);
    }
    const p = await page.evaluate(() => { const p = window.__p; return { ...p, inits: [...p.inits] }; });
    const s = await state();
    Object.assign(result, {
      ended: s.ended, currentTime: s.ct, duration: s.duration, videoError: s.error, levels: p.levels, switched: p.switched,
      stalls: p.stalls, errors: p.errors, fatalErrors: p.errors.filter((e) => e.fatal).length,
      status410: p.errors.filter((e) => e.code === 410).length + p.progress.filter((c) => c === 410).length,
      progressFailures: p.progress.filter((c) => c < 200 || c >= 300).length, progressReports: p.progress.length,
      fragments: p.frags.length, perSegmentInits: p.inits.filter((u) => /\/init\/\d+\.mp4$/.test(u)).length, consoleErrors,
      ...initSummary(),
    });
  } finally {
    await browser.close();
  }
  return result;
}

/******************************************************************
 *  Fetch mode (no browser)
 ******************************************************************/

const boxes = (buf, start = 0, end = buf.length) => {
  const out = [];
  for (let at = start; at + 8 <= end;) {
    let size = buf.readUInt32BE(at); const type = buf.toString('latin1', at + 4, at + 8); let header = 8;
    if (size === 1) { size = Number(buf.readBigUInt64BE(at + 8)); header = 16; } else if (size === 0) size = end - at;
    if (size < header || at + size > end) break;
    out.push({ type, start: at + header, end: at + size });
    at += size;
  }
  return out;
};
const find = (buf, path, start = 0, end = buf.length) => {
  let scope = [{ start, end }];
  for (const type of path) scope = scope.flatMap((s) => boxes(buf, s.start, s.end).filter((b) => b.type === type));
  return scope;
};
function timescaleOf(init) {
  const mdhd = find(init, ['moov', 'trak', 'mdia', 'mdhd'])[0];
  if (!mdhd) throw new Error('init without mdhd');
  return init[mdhd.start] === 1 ? init.readUInt32BE(mdhd.start + 20) : init.readUInt32BE(mdhd.start + 12);
}
function defaultDurationOf(init) {
  const trex = find(init, ['moov', 'mvex', 'trex'])[0];
  return trex ? init.readUInt32BE(trex.start + 12) : 0;
}
/** Decode start and duration (timescale units) of a media segment's fragments. */
function fragmentTimes(seg, fallbackDuration) {
  let first = null, duration = 0;
  for (const moof of find(seg, ['moof'])) {
    for (const traf of find(seg, ['traf'], moof.start, moof.end)) {
      const tfdt = find(seg, ['tfdt'], traf.start, traf.end)[0];
      const tfhd = find(seg, ['tfhd'], traf.start, traf.end)[0];
      if (!tfdt) throw new Error('fragment without tfdt');
      const base = seg[tfdt.start] === 1 ? Number(seg.readBigUInt64BE(tfdt.start + 4)) : seg.readUInt32BE(tfdt.start + 4);
      if (first === null) first = base;
      let defaultDuration = fallbackDuration;
      if (tfhd) {
        const flags = seg.readUInt32BE(tfhd.start) & 0xffffff; let at = tfhd.start + 8;
        if (flags & 0x1) at += 8; if (flags & 0x2) at += 4;
        if (flags & 0x8) defaultDuration = seg.readUInt32BE(at);
      }
      for (const trun of find(seg, ['trun'], traf.start, traf.end)) {
        const flags = seg.readUInt32BE(trun.start) & 0xffffff; const count = seg.readUInt32BE(trun.start + 4); let at = trun.start + 8;
        if (flags & 0x1) at += 4; if (flags & 0x4) at += 4;
        const fields = [0x100, 0x200, 0x400, 0x800].filter((f) => flags & f).length;
        for (let i = 0; i < count; i++) { duration += flags & 0x100 ? seg.readUInt32BE(at) : defaultDuration; at += 4 * fields; }
      }
    }
  }
  if (first === null) throw new Error('segment without moof');
  return { start: first, duration };
}
const parsePlaylist = (text) => {
  const lines = text.split('\n').map((l) => l.trim()).filter(Boolean);
  // An open rung (contract v2.1) names a producer init before every segment; a single-init rung names one for all.
  const perSegmentInit = text.includes('#EXT-X-MAP:URI="init/');
  const segments = []; let map = null, extinf = 0, t = 0;
  for (const line of lines) {
    if (line.startsWith('#EXT-X-MAP:')) map = /URI="([^"]+)"/.exec(line)[1];
    else if (line.startsWith('#EXTINF:')) extinf = parseFloat(line.slice(8));
    else if (!line.startsWith('#')) {
      segments.push({ uri: line, map, start: t, duration: extinf });
      t += extinf;
      if (perSegmentInit) map = null;
    }
  }
  return { segments, ended: text.includes('#EXT-X-ENDLIST'), perSegmentInit };
};
const TOLERANCE = Number(process.env.CONTIGUITY_TOLERANCE || 0.02);

async function playByFetching() {
  const result = { mode: 'fetch', marks: {}, stalls: [], errors: [], progress: [] };
  const headers = { Authorization: 'Bearer ' + accessToken };
  const url = (base, rel) => new URL(rel, base).href;
  const get = async (target, binary) => {
    for (let attempt = 0; ; attempt++) {
      const res = await fetch(target, { headers });
      if (res.ok) return binary ? Buffer.from(await res.arrayBuffer()) : await res.text();
      if (res.status === 410) { result.status410 = (result.status410 || 0) + 1; throw new Error('410 session ended'); }
      const retry = Number(res.headers.get('retry-after') || 1);
      if ((res.status !== 503 && res.status !== 404) || attempt >= 40) throw new Error(`${res.status} for ${target.slice(-60)}`);
      await sleep(Math.max(200, Math.min(retry * 1000, 3000)));
    }
  };
  const master = await get(baseUrl + masterPath);
  const variants = [...master.matchAll(/#EXT-X-STREAM-INF:([^\n]*)\n([^\n]+)/g)].map((m) => ({ attrs: m[1], uri: m[2].trim(), height: Number(/RESOLUTION=\d+x(\d+)/.exec(m[1])?.[1] || 0) }))
    .filter((v) => v.uri.startsWith('video/')).sort((a, b) => b.height - a.height);
  const audioUri = /TYPE=AUDIO[^\n]*URI="([^"]+)"/.exec(master)?.[1];
  if (variants.length === 0) throw new Error('master playlist without video variants');
  result.levels = variants.map((v) => ({ height: v.height }));
  const masterUrl = baseUrl + masterPath;
  const load = async (uri) => { const u = url(masterUrl, uri); return { base: u, ...parsePlaylist(await get(u)) }; };
  let level = 0, playlist = await load(variants[0].uri);
  const audio = audioUri ? await load(audioUri) : null;
  if (!playlist.ended) throw new Error('video playlist is not a complete VOD playlist');
  const inits = new Map(); let perSegmentInits = 0, previousEnd = null, fragments = 0;
  const progress = setInterval(() => {
    fetch(baseUrl + progressPath, { method: 'POST', headers: { ...headers, 'Content-Type': 'application/json' },
                                    body: JSON.stringify({ positionSeconds: Math.max(0, (Date.now() - clockStart) / 1000 - stalled), state: 'playing' }) })
      .then((r) => result.progress.push(r.status)).catch(() => result.progress.push(0));
  }, 5000);
  let clockStart = 0, stalled = 0;
  try {
    for (let n = 0; n < playlist.segments.length; n++) {
      // Real time with a 60 s buffer: never fetch further ahead than a player would.
      if (clockStart) {
        const ahead = playlist.segments[n].start - ((Date.now() - clockStart) / 1000 - stalled);
        if (ahead > 60) await sleep((ahead - 60) * 1000);
      }
      // Switch like a player — once the PLAYHEAD passes SWITCH_AT, for the segments not fetched yet; what
      // the buffer already holds of the higher rung is played from it. The fetcher used to switch at the first segment that STARTS at
      // or after SWITCH_AT, ~3 s into playback, so it read the higher rung only up to the first chunk boundary and whether that stretch
      // had one producer or two was a coin flip of the chunk split (hls.js reads on past it before its switch at currentTime 20).
      const playhead = clockStart ? (Date.now() - clockStart) / 1000 - stalled : 0;
      if (clockStart && level === 0 && playhead >= SWITCH_AT && variants.length > 1) {
        level = 1; playlist = await load(variants[1].uri);
        result.switched = { from: variants[0].height, to: variants[1].height, at: +playhead.toFixed(3), fromSegmentStart: playlist.segments[n].start };
        event('switched', result.switched); log(`quality switch ${JSON.stringify(result.switched)}`);
      }
      const segment = playlist.segments[n];
      if (playlist.perSegmentInit && !(segment.map && /^init\/\d+\.mp4$/.test(segment.map))) throw new Error(`segment ${n} of an open rung without its own EXT-X-MAP`);
      const initUrl = url(playlist.base, segment.map || 'init.mp4');
      const init = await get(initUrl, true);
      if (/\/init\/\d+\.mp4$/.test(initUrl)) { perSegmentInits++; recordInit(initUrl, init); }
      const key = init.toString('base64').slice(-64) + init.length; if (!inits.has(key)) inits.set(key, timescaleOf(init));
      const data = await get(url(playlist.base, segment.uri), true);
      fragments++;
      if (audio && audio.segments[n]) await get(url(audio.base, audio.segments[n].uri), true);
      const timescale = timescaleOf(init); const times = fragmentTimes(data, defaultDurationOf(init));
      const startSeconds = times.start / timescale, endSeconds = (times.start + times.duration) / timescale;
      if (previousEnd !== null) {
        const gap = Math.abs(startSeconds - previousEnd);
        result.maxGapSeconds = Math.max(result.maxGapSeconds || 0, +gap.toFixed(4));
        if (gap > TOLERANCE) throw new Error(`segment ${n} starts at ${startSeconds.toFixed(3)} s, the previous ended at ${previousEnd.toFixed(3)} s`);
      }
      previousEnd = endSeconds;
      if (!clockStart) { clockStart = Date.now(); result.marks.firstFrameMs = clockStart - t0; event('playing', { ct: 0 }); log('first segment ready: playback clock starts'); continue; }
      const late = ((Date.now() - clockStart) / 1000 - stalled) - segment.start;
      if (late > 0) { stalled += late; result.stalls.push({ segment: n, seconds: +late.toFixed(3) }); }
      if (n % 10 === 0) log(`segment ${n}/${playlist.segments.length} (level ${level}) stalls ${result.stalls.length}`);
    }
    const remaining = playlist.segments.at(-1).start + playlist.segments.at(-1).duration - ((Date.now() - clockStart) / 1000 - stalled);
    if (remaining > 0) await sleep(remaining * 1000);
    Object.assign(result, { ended: true, fragments, perSegmentInits, producerInits: inits.size, ...initSummary() });
    log(`ended: ${fragments} segments, ${inits.size} distinct inits, ${result.stalls.length} stalls`);
  } catch (e) {
    result.marks.failure = String(e.message || e).slice(0, 300); result.ended = false;
  } finally {
    clearInterval(progress);
  }
  result.fatalErrors = result.marks.failure ? 1 : 0;
  result.status410 = (result.status410 || 0) + result.progress.filter((c) => c === 410).length;
  result.progressFailures = result.progress.filter((c) => c < 200 || c >= 300).length;
  result.progressReports = result.progress.length;
  return result;
}

/******************************************************************
 *  Main
 ******************************************************************/

const wanted = (process.env.E2E_PLAYER || 'auto').toLowerCase();
const playwright = wanted === 'fetch' ? null : findPlaywright();
const chromium = wanted === 'fetch' ? null : findChromium();
const browser = playwright && chromium && hlsFile && existsSync(hlsFile);
if (wanted === 'browser' && !browser) { console.error('E2E_PLAYER=browser but playwright-core, a Chromium or hls.min.js is missing'); process.exit(2); }
log(browser ? `mode browser (Chromium ${chromium.split('/').slice(-1)[0]})` : 'mode fetch (no browser found; E2E_PLAYER=browser forces one)');
let result;
try {
  result = browser ? await playInBrowser(playwright, chromium) : await playByFetching();
} catch (e) {
  result = { mode: browser ? 'browser' : 'fetch', marks: { failure: String(e.message || e).slice(0, 300) }, ended: false, stalls: [], errors: [], fatalErrors: 1 };
}
writeFileSync(outFile, JSON.stringify(result, null, 1));
event(result.ended && !result.marks.failure ? 'ended' : 'failed', { failure: result.marks.failure ?? null });
const ok = result.ended && !result.marks.failure && result.stalls.length === 0 && (result.fatalErrors ?? 0) === 0 && !result.status410;
log(`${ok ? 'OK' : 'FAILED'}: ended ${result.ended}, stalls ${result.stalls.length}, errors ${result.errors?.length ?? 0} (fatal ${result.fatalErrors ?? 0}), ` +
    `410s ${result.status410 ?? 0}, per-segment inits ${result.perSegmentInits ?? 0}, most producer inits in one rung ${result.maxInitsInOneRung ?? 0}` +
    `${result.marks.failure ? ', ' + result.marks.failure : ''}`);
process.exit(ok ? 0 : 1);

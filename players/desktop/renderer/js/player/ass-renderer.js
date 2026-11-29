// Styled ASS/SSA subtitles: libass compiled to WebAssembly (JASSUB, vendored under vendor/jassub/ by
// scripts/prepare-assets.mjs) draws a track's original script over the video with the file's own fonts. JASSUB puts a
// <canvas class="JASSUB"> right after the <video>, hands it to its worker as an OffscreenCanvas and draws there on every
// presented video frame (requestVideoFrameCallback), so the main thread never paints a subtitle.
//
//   const ass = createAssRenderer({ video });
//   const { active, styled, fonts } = await ass.load({ assUrl, fontsUrl, styled, signal });
//   // active false → show the track's WebVTT (url) with the viewer's own appearance settings
//   ass.clear();    // track off / another track: removes the canvas and ends the worker
//   ass.destroy();  // the player goes away: as clear(), and load() refuses from then on
//
// load({ assUrl, fontsUrl, styled, signal }):
//   - styled false (the session says the track is plain): nothing is fetched → { active: false, styled: false, fonts: 0 }.
//   - else the script is fetched. When styled is undefined, X-Snacks-Subtitle-Styled decides: "false" → { active: false,
//     styled: false, fonts: 0 } without starting JASSUB; "true" → styled true; absent → styled null (drawn all the same:
//     libass renders any script faithfully).
//   - fonts: the list at fontsUrl, each font fetched (4 at a time) and handed to JASSUB as bytes in the file's order; a
//     list or a font that fails is left out (libass falls back to the next best face, then to Liberation Sans).
//   - resolves { active: true, styled, fonts: n } once the worker has compiled libass, loaded the fonts and parsed the
//     script, so a failure there (no WebAssembly, a worker that cannot start) rejects instead of leaving a blank canvas.
//   - rejects with an AbortError when `signal` aborts or a newer load()/clear()/destroy() replaces it (nothing is left
//     behind), and with an Error carrying { status, retryAfterSeconds } when the script's request fails (503: still
//     being extracted, retry; 404: it cannot be shown).

import { apiUrl } from '../core/api.js';

const VENDOR = '/vendor/jassub/';
const STYLED_HEADER = 'X-Snacks-Subtitle-Styled';
// The server's font caps: at most 64 fonts, 32 MB each, 128 MB together.
const MAX_FONTS = 64;
const MAX_FONT_BYTES = 32 * 1024 * 1024;
const MAX_FONTS_BYTES = 128 * 1024 * 1024;
const FONT_FETCHES = 4;
// vendor/jassub/default.woff2: Liberation Sans, metric-compatible with Arial (what most scripts name).
const FALLBACK_FONT = 'liberation sans';

let jassubPromise = null;
// abslink's release symbol (the same module JASSUB imports): stop() releases an instance's renderer proxy with it.
let releaseProxy = null;

function importJassub() {
  jassubPromise ??= Promise.all([import('../../vendor/jassub/jassub.js'), import('../../vendor/jassub/abslink/src/abslink.js')])
    .then(([module, abslink]) => {
      releaseProxy = abslink.releaseProxy ?? null;
      return module.default;
    }).catch((error) => {
      jassubPromise = null; // allow a retry (e.g. after a transient load failure)
      throw error;
    });
  return jassubPromise;
}

const abortError = () => new DOMException('The subtitle load was aborted.', 'AbortError');

/** snacks://app/… (the worker resolves relative URLs against its own script, so it is given absolute ones). */
const absolute = (path) => new URL(path, globalThis.location?.href ?? 'snacks://app/').href;

const request = (signal, accept) => ({ signal, credentials: 'same-origin', cache: 'no-store', headers: { Accept: accept } });

async function fetchScript(assUrl, signal) {
  const response = await fetch(apiUrl(assUrl), request(signal, 'text/x-ssa'));
  if (!response.ok) {
    const header = response.headers.get('Retry-After');
    const retry = header === null ? NaN : Number(header);
    throw Object.assign(new Error(`Styled subtitles failed to load (${response.status}).`), {
      status: response.status, retryAfterSeconds: Number.isFinite(retry) ? retry : null,
    });
  }
  const styled = response.headers.get(STYLED_HEADER)?.trim().toLowerCase();
  const text = await response.text();
  return { text, styled: styled === 'true' ? true : styled === 'false' ? false : null };
}

/** One font's bytes, or null when it cannot be had (any failure but an abort). */
async function fetchFont(entry, signal) {
  if (typeof entry?.url !== 'string' || (Number.isFinite(entry.size) && entry.size > MAX_FONT_BYTES)) return null;
  try {
    const response = await fetch(apiUrl(entry.url), request(signal, 'font/*'));
    if (!response.ok || !/^font\//i.test(response.headers.get('Content-Type') ?? '')) return null;
    const bytes = new Uint8Array(await response.arrayBuffer());
    return bytes.byteLength > 0 && bytes.byteLength <= MAX_FONT_BYTES ? bytes : null;
  } catch (error) {
    if (signal.aborted) throw abortError();
    return null;
  }
}

/** The file's fonts as bytes, in its order; a list that fails is no fonts. */
async function fetchFonts(fontsUrl, signal) {
  let list = [];
  try {
    const response = await fetch(apiUrl(fontsUrl), request(signal, 'application/json'));
    if (response.ok) {
      const body = await response.json();
      if (Array.isArray(body?.fonts)) list = body.fonts.slice(0, MAX_FONTS);
    }
  } catch (error) {
    if (signal.aborted) throw abortError();
  }
  const slots = new Array(list.length).fill(null);
  let next = 0;
  const fetchNext = async () => {
    while (next < list.length) {
      const index = next++;
      slots[index] = await fetchFont(list[index], signal);
    }
  };
  await Promise.all(Array.from({ length: Math.min(FONT_FETCHES, list.length) }, fetchNext));
  const fonts = [];
  let total = 0;
  for (const bytes of slots) {
    if (!bytes || total + bytes.byteLength > MAX_FONTS_BYTES) continue;
    total += bytes.byteLength;
    fonts.push(bytes);
  }
  return fonts;
}

/** Draws the subtitles of the frame on screen at once (a paused picture presents no new frame to draw on). */
async function paintNow(instance, video) {
  if (typeof instance?.manualRender !== 'function' || !(video?.videoWidth > 0)) return;
  // The renderer proxy arrives a moment after `ready` (JASSUB sets it when its worker answers): wait for it, briefly.
  for (let waited = 0; !instance.renderer && waited < 2000; waited += 25) await new Promise((resolve) => setTimeout(resolve, 25));
  if (!instance.renderer) return;
  const paint = async () => {
    const frame = { mediaTime: Number(video.currentTime) || 0, width: video.videoWidth, height: video.videoHeight };
    try {
      await instance.manualRender(frame, true);
      await instance.manualRender(frame, true);
    } catch {
      /* the next presented frame draws it */
    }
  };
  await paint();
  // libass loads the fonts in its worker as it first needs them: a paused picture gets two more paints once they are in
  // (a playing one is drawn on every frame anyway).
  for (const ms of [250, 1000]) {
    setTimeout(() => {
      if (video.paused && instance.renderer && !instance._destroyed) void paint();
    }, ms);
  }
}

/** Resolves when the instance is ready; rejects when its worker fails to start or `signal` aborts. */
function started(instance, signal) {
  const worker = instance._worker;
  let cleanup = () => {};
  return new Promise((resolve, reject) => {
    const failed = () => reject(new Error('The styled subtitle renderer could not start.'));
    const aborted = () => reject(abortError());
    worker?.addEventListener?.('error', failed);
    signal.addEventListener('abort', aborted, { once: true });
    cleanup = () => {
      worker?.removeEventListener?.('error', failed);
      signal.removeEventListener('abort', aborted);
    };
    Promise.resolve(instance.ready).then(resolve, reject);
  }).finally(() => cleanup());
}

/**
 * Ends an instance now: destroy() removes the canvas at once but waits for the worker to finish starting before it
 * terminates it, so the worker is terminated here too (nothing keeps running after a cut-short load or a clear()).
 */
function stop(instance) {
  try {
    Promise.resolve(instance.destroy()).catch(() => {});
  } catch { /* already gone */ }
  try {
    instance._worker?.terminate?.();
  } catch { /* already gone */ }
  // JASSUB's last requestVideoFrameCallback cannot be cancelled: until the video presents another frame (never, while
  // paused) it keeps the instance reachable, and with it the canvas it drew on and its renderer proxy, whose endpoint
  // holds the worker (measured: Off while paused kept both until playback moved on). The proxy is
  // released and the instance lets go of it and of the canvas now: an empty canvas, and a renderer whose every call is a
  // no-op (a draw still in flight finishes quietly; a load cut short that resolves later cannot put the real one back).
  const idle = () => Promise.resolve();
  const quiet = new Proxy({}, { get: () => idle });
  try {
    const real = instance.renderer;
    // The proxy's own release (abslink): its finalization entry holds the worker's endpoint until it is released.
    if (real && releaseProxy) Promise.resolve(real[releaseProxy]?.()).catch(() => {});
    Object.defineProperty(instance, 'renderer', { configurable: true, get: () => quiet, set() {} });
    instance._canvas = globalThis.document?.createElement('canvas') ?? null;
  } catch { /* nothing more to let go of */ }
}

/**
 * @param {object} options
 * @param {HTMLVideoElement} options.video  the player's video; JASSUB's canvas goes right after it
 * @param {() => Promise<Function>} [options.loadJassub]  the JASSUB class (default: the vendored module, imported once)
 */
export function createAssRenderer({ video, loadJassub = importJassub } = {}) {
  let current = null;
  let pending = null;
  let destroyed = false;

  function reset() {
    pending?.abort();
    pending = null;
    const instance = current;
    current = null;
    if (instance) stop(instance);
  }

  async function load({ assUrl, fontsUrl, styled, signal } = {}) {
    if (destroyed) throw new Error('This styled subtitle renderer was destroyed.');
    reset();
    if (styled === false) return { active: false, styled: false, fonts: 0 };
    const controller = new AbortController();
    pending = controller;
    const own = controller.signal;
    const forward = () => controller.abort();
    if (signal?.aborted) controller.abort();
    else signal?.addEventListener('abort', forward, { once: true });
    let instance = null;
    try {
      // vendor/jassub ships without rvfc-polyfill (scripts/prepare-assets.mjs): JASSUB draws on the video's own frame clock.
      if (typeof video?.requestVideoFrameCallback !== 'function') throw new Error('Styled subtitles need requestVideoFrameCallback.');
      // The fonts and the JASSUB module: alongside the script when the track is known to be styled, else once its header
      // says so (a plain track costs no font download and no module).
      const extras = () => {
        const next = { fonts: fontsUrl ? fetchFonts(fontsUrl, own) : Promise.resolve([]), jassub: Promise.resolve().then(loadJassub) };
        next.fonts.catch(() => {}); // awaited below; no unhandled rejection while the other one is awaited
        next.jassub.catch(() => {});
        return next;
      };
      const fetchingScript = fetchScript(assUrl, own);
      const early = styled === true ? extras() : null;
      const script = await fetchingScript;
      const known = styled === true ? true : script.styled;
      if (known === false) return { active: false, styled: false, fonts: 0 };
      const { fonts: fetchingFonts, jassub } = early ?? extras();
      const fonts = await fetchingFonts;
      const JASSUB = await jassub;
      if (own.aborted) throw abortError();
      instance = new JASSUB({
        video,
        subContent: script.text,
        workerUrl: absolute(`${VENDOR}worker/worker.js`),
        wasmUrl: absolute(`${VENDOR}wasm/jassub-worker.wasm`),
        modernWasmUrl: absolute(`${VENDOR}wasm/jassub-worker-modern.wasm`),
        fonts,
        availableFonts: { [FALLBACK_FONT]: absolute(`${VENDOR}default.woff2`) },
        defaultFont: FALLBACK_FONT,
        // Only the file's fonts and the fallback: no system fonts (the shell denies local-fonts) and never Google Fonts.
        queryFonts: false,
      });
      await started(instance, own);
      if (own.aborted) throw abortError();
      current = instance;
      // JASSUB draws on each presented frame (requestVideoFrameCallback): a track turned on while the picture is paused would
      // show nothing until playback moves on. Draw the frame on screen now (its first call sizes the render, the second draws).
      await paintNow(instance, video);
      return { active: true, styled: known, fonts: fonts.length };
    } catch (error) {
      const aborted = own.aborted;
      controller.abort(); // whatever is still in flight (fonts fetched alongside a script that failed)
      if (instance) stop(instance);
      if (aborted) throw abortError();
      throw error;
    } finally {
      signal?.removeEventListener('abort', forward);
      if (pending === controller) pending = null;
    }
  }

  return {
    load,
    clear: reset,
    destroy() {
      destroyed = true;
      reset();
    },
    get active() {
      return current !== null;
    },
  };
}

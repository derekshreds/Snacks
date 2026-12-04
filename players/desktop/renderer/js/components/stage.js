// The Home stage picture: the current title's backdrop full bleed behind the
// decision panel — or its poster plate (no backdrop), its album cover (listening room) or, with no artwork at all, a
// title-less plate in the title's own hue with its kind's glyph (the colour field and the panel carry the name) —
// plus the dip, the directional settle, the living still and the one muted preview video.
// Imperative (no lit): two visible art layers (A/B) crossfade; a small warm pool keeps recently decoded pictures,
// so Back from a detail page, or a step back to the previous title, swaps at once.
//
// Rules this module enforces by construction:
//   - Nothing is fetched or decoded here unless the caller asks (the IntentClock decides: Consider, never travel).
//   - A picture is decoded (img.decode()) before it is shown; a result for an older generation is dropped.
//   - One crossfade at a time: if another is asked for while one runs, the running one finishes and the newest
//     request waits (at most one waits) — reversing a fade reads as a glitch.
//   - Art keeps its native aspect: 2 % wider than the window (settle and drift room), anchored at the top, wide
//     art feathered into the colour field at the bottom, narrow art anchored right and feathered on the left.
//     Never cover-cropped beyond the art's own width, requested at snapUp(box × DPR) ≤ 3840 and never
//     above the original's own width when the server says it (artwork.sizes / backdrops[].width): one URL
//     per picture, so the warm pool and the browser cache hit whatever the window size.
//   - Storyboard: at Settle, a title with several textless stills walks through them every 6 s, each decoded
//     before its crossfade, with a settle and the drift; any change of title, a freeze or a dip stops it.
//   - The preview is only a pre-rendered /previews/<key>.mp4 (never a playback session, stream, trickplay or HLS
//     URL, never a YouTube trailer); muted; shown on its first presented frame; stopped by any input.
//   - Its poster (`previewPoster`: the clip's exact frame 0) is decoded at Settle and laid under the video in the
//     video's own box: at Taste the still crossfades from the title's picture to that frame, and only then does the clip
//     play, so the picture comes to life with no jump and no black frame. The video then fades in over the identical
//     still from its first presented frame (the handover, preview-model.js) and the still leaves from under it once it is opaque: the
//     compositor draws a WebP <img> and a BT.709 <video> of the same frame a few levels apart (measured: +5–6/255 in
//     one frame), and a short dissolve hides that where a cut showed it. Without a poster the clip fades in over the
//     picture as before. Reduced motion (a preview only on request): the same steps, every fade ≤ 120 ms.
//   - The clip's natural end (the curtain) fades it out over 600 ms to the title's still; an input stops it in 160 ms
//     (preview-model.js has every fade and its reduced-motion cap).
//   - A picture that fails to decode (a 404: a replaced resume frame, a removed preview) is never kept: it leaves the
//     warm pool and `onGone` tells Home to read /home again.
//
//   const stage = createStage({ art, dip, plate, video, geometry, onPreviewEnd, onGone });
//   stage.show({ gen, id, mode, path, direction, instant })  → Promise<boolean> (true = swapped); mode backdrop|plate|cover|none;
//     instant: swapped in one frame, no crossfade (Home's thaw)
//   stage.isWarm(mode, path, width) / stage.dip(on) / stage.drift(on) / stage.storyboard(stills) / stage.prefetch(paths)
//   stage.resize(geometry)
//   stage.preview.prepare(posterPath) / .warm(url) / .play(gen) / .stop() / .active

import { artUrl, snapUp } from '../core/images.js';
import { reducedMotion } from '../core/motion.js';
import { previewFade, fadeOutFrom } from './preview-model.js';

export const PREVIEW_PATH = /^\/api\/media\/v1\/previews\/[A-Za-z0-9_-]{16,128}\.mp4$/;

const T_SWAP_WARM = 240; // decoded already: crossfade in the Glance frame
const T_ART = 400; // crossfade after a Consider decode
const T_SETTLE = 700; // directional settle (translate only)
const T_DIP = 120;
const T_BLANK = 90; // --t-text-out: a blank is never slower than the panel's own words
const T_DRIFT = 24_000;
const PREVIEW_MAX_MS = 30_000;
const POOL_MAX = 3;
const STORYBOARD_MS = 6000;
const EASE_OUT = 'cubic-bezier(0.22, 1, 0.36, 1)';
const EASE_IN_OUT = 'cubic-bezier(0.65, 0, 0.35, 1)';

// Decoded pictures, kept across Home visits (module scope): url → { image, ready: Promise<boolean>, used }.
const pool = new Map();
let previewsOff = false; // throughput guard: a preview that stalled turns previews off for this app session

function poolTrim() {
  while (pool.size > POOL_MAX + 2) {
    const oldest = [...pool.entries()].sort((a, b) => a[1].used - b[1].used)[0];
    pool.delete(oldest[0]);
  }
}

/** A decoded <img> for `url` (shared, deduplicated); resolves false on error, and a failure is never pooled. */
function decoded(url) {
  let entry = pool.get(url);
  if (!entry) {
    const image = new Image();
    image.decoding = 'async';
    image.alt = '';
    image.draggable = false;
    image.className = 'stage-image';
    image.src = url;
    const created = { image, used: performance.now(), ready: null };
    created.ready = image.decode().then(() => true, () => {
      if (pool.get(url) === created) pool.delete(url);
      return false;
    });
    entry = created;
    pool.set(url, entry);
    poolTrim();
  }
  entry.used = performance.now();
  return entry;
}

/**
 * Forgets every decoded picture and prefetched URL (a profile switch or sign-out: a resume frame is one profile's
 * picture and must not outlive its profile, even in memory).
 */
export function forgetStagePictures() {
  pool.clear();
  prefetched.clear();
}

/** Low-priority fetch with no decode (neighbours at Consider): the bytes land in the memory cache. */
const prefetched = new Set();
function prefetch(url) {
  if (!url || prefetched.has(url) || pool.has(url)) return;
  prefetched.add(url);
  if (prefetched.size > 64) prefetched.delete(prefetched.values().next().value);
  const image = new Image();
  image.fetchPriority = 'low';
  image.decoding = 'async';
  image.src = url;
}

export function createStage({ art, dip, video, geometry, onPreviewEnd = () => {}, onGone = () => {} }) {
  let g = geometry;
  const layers = [0, 1].map((index) => {
    const element = document.createElement('div');
    element.className = 'stage-layer';
    element.dataset.slot = index ? 'b' : 'a';
    element.setAttribute('aria-hidden', 'true');
    element.style.opacity = '0';
    art.append(element);
    return { element, url: null, mode: null, drift: null };
  });
  let front = 0;
  let swapping = null; // { animations } while a crossfade runs
  let waiting = null; // the newest request while one runs: { request, resolve }
  let dipped = false;
  let frozen = false;
  let board = null; // the running storyboard: { urls, index, timer, isCurrent, sign }
  let quiet = false; // keys are moving: the living still holds (no compositor animation competes with the key's frame)

  const dpr = () => globalThis.devicePixelRatio || 1;

  /**
   * The URL a mode asks the server for: box CSS width × DPR snapped up to an enumerated width (≤ 3840), capped at
   * the smallest enumerated width that holds the original (`width`, when known) — the server would send no more.
   */
  function urlFor(mode, path, width = null) {
    if (!path) return null;
    const cap = (want) => (width > 0 ? Math.min(snapUp(want), snapUp(width)) : snapUp(want));
    if (mode === 'backdrop') return artUrl(path, cap(Math.min(3840, g.art.w * dpr())));
    if (mode === 'plate') return artUrl(path, cap(g.plate.w * dpr()));
    if (mode === 'cover') return artUrl(path, cap(g.cover * dpr()));
    return null;
  }

  /** Box for a decoded picture: native aspect, never cover-cropped. */
  function place(layer, image, mode) {
    const style = layer.element.style;
    const W = g.width;
    const H = g.height;
    layer.element.dataset.mode = mode;
    style.removeProperty('--feather');
    if (mode === 'backdrop') {
      const aspect = image.naturalWidth && image.naturalHeight ? image.naturalWidth / image.naturalHeight : 16 / 9;
      const windowAspect = W / H;
      if (aspect >= windowAspect - 0.01) {
        // As wide as or wider than the window: full width + 2 %, top-anchored; a wide picture's bottom is
        // feathered into the colour field.
        const width = g.art.w;
        const height = Math.round(width / aspect);
        Object.assign(style, { left: `${-g.art.spare / 2}px`, top: `${-Math.round(H * 0.01)}px`, width: `${width}px`, height: `${height}px` });
        layer.element.dataset.fit = height < H * 1.015 ? 'wide' : 'full';
      } else {
        // Narrower than the window: full height + 2 %, right-anchored, left edge feathered.
        const height = Math.round(H * 1.02);
        const width = Math.round(height * aspect);
        Object.assign(style, { left: `${W + g.art.spare / 2 - width}px`, top: `${-Math.round(H * 0.01)}px`, width: `${width}px`, height: `${height}px` });
        layer.element.dataset.fit = 'narrow';
      }
    } else if (mode === 'plate') {
      Object.assign(style, { left: `${W - g.gutter - g.plate.w}px`, top: `${g.plate.y}px`, width: `${g.plate.w}px`, height: `${g.plate.h}px` });
      layer.element.dataset.fit = mode;
    } else if (mode === 'cover') {
      const top = Math.max(g.topbar + 8, g.stageBottom - g.cover - 24);
      Object.assign(style, { left: `${W - g.gutter - g.cover}px`, top: `${top}px`, width: `${g.cover}px`, height: `${g.cover}px` });
      layer.element.dataset.fit = 'cover';
    }
  }

  function stopDrift(layer) {
    layer.drift?.cancel();
    layer.drift = null;
  }

  /**
   * Crossfade the back layer in (with an optional directional settle), the front layer out. `instant`: swap them in this
   * frame, no fade and no settle (Home's thaw: a picture that changed while nobody looked).
   */
  function crossfade(image, mode, url, { direction = null, duration = T_ART, settle = true, instant = false } = {}) {
    const back = layers[1 - front];
    const leaving = layers[front];
    stopDrift(back);
    back.element.replaceChildren(image);
    back.url = url;
    back.mode = mode;
    place(back, image, mode);
    if (instant) {
      back.element.style.opacity = '1';
      leaving.element.style.opacity = '0';
      front = 1 - front;
      stopDrift(leaving);
      leaving.element.replaceChildren();
      leaving.url = null;
      leaving.mode = null;
      const next = waiting;
      waiting = null;
      if (next) run(next.request).then(next.resolve);
      return Promise.resolve();
    }
    const reduced = reducedMotion();
    const fade = reduced ? Math.min(duration, 120) : duration;
    const animations = [];
    back.element.style.opacity = '1';
    animations.push(back.element.animate([{ opacity: 0 }, { opacity: 1 }], { duration: fade, easing: EASE_IN_OUT }));
    if (!reduced && settle && direction && mode === 'backdrop') {
      const dx = direction === 'right' ? 1 : direction === 'left' ? -1 : 0;
      const dy = direction === 'down' ? 1 : direction === 'up' ? -1 : 0;
      const offset = `translate3d(${Math.round(dx * g.width * 0.01)}px, ${Math.round(dy * g.height * 0.01)}px, 0)`;
      back.element.animate([{ transform: offset }, { transform: 'translate3d(0, 0, 0)' }], { duration: T_SETTLE, easing: EASE_OUT });
    }
    if (leaving.url || leaving.element.firstChild) {
      animations.push(leaving.element.animate([{ opacity: 1 }, { opacity: 0 }], { duration: fade, easing: EASE_IN_OUT }));
    }
    leaving.element.style.opacity = '0';
    front = 1 - front;
    const running = { animations };
    swapping = running;
    return animations[0].finished.catch(() => {}).then(() => {
      if (swapping !== running) return;
      swapping = null;
      stopDrift(leaving);
      leaving.element.replaceChildren();
      leaving.url = null;
      leaving.mode = null;
      const next = waiting;
      waiting = null;
      if (next) run(next.request).then(next.resolve);
    });
  }

  /** Blanks the picture (no title to show): 90 ms, in the frame it is asked for — never queued behind a running
   *  crossfade, so nothing of the previous title outlives the stale-field limit (6 frames). */
  function clear() {
    const leaving = layers[front];
    if (!leaving.url) return Promise.resolve(true);
    stopDrift(leaving);
    const animation = leaving.element.animate([{ opacity: 1 }, { opacity: 0 }], { duration: reducedMotion() ? 0 : T_BLANK, easing: EASE_IN_OUT });
    leaving.element.style.opacity = '0';
    leaving.url = null;
    leaving.mode = null;
    return animation.finished.catch(() => {}).then(() => {
      if (!leaving.url) leaving.element.replaceChildren();
      return true;
    });
  }

  async function run(request) {
    const { mode, path, direction, isCurrent, warm, width } = request;
    if (frozen || !isCurrent()) return false;
    if (mode === 'none') {
      await clear();
      return true;
    }
    const url = urlFor(mode, path, width);
    if (!url) return false;
    if (layers[front].url === url) return true; // already showing
    const entry = decoded(url);
    const ok = await entry.ready;
    if (!ok) onGone(url);
    if (!ok || frozen || !isCurrent()) return false;
    try {
      performance.mark('stage:decode', { detail: { gen: request.gen, itemId: request.id } });
    } catch { /* best effort */ }
    await new Promise((resolve) => requestAnimationFrame(resolve));
    if (!isCurrent()) return false;
    try {
      performance.mark('stage:swap', { detail: { gen: request.gen, itemId: request.id } });
    } catch { /* best effort */ }
    art.dataset.artId = String(request.id ?? '');
    crossfade(entry.image, mode, url, { direction, duration: warm ? T_SWAP_WARM : T_ART, instant: Boolean(request.instant) });
    return true;
  }

  // ---- The one preview <video> ----
  video.muted = true; // the property is what autoplay policy reads
  video.defaultMuted = true;
  video.playsInline = true;
  video.disablePictureInPicture = true;
  video.disableRemotePlayback = true;
  video.preload = 'none';
  video.setAttribute('aria-hidden', 'true');
  // The preview's poster: the clip's frame 0, in the video's own box, under it (stage-preview-poster in home.css).
  const poster = document.createElement('img');
  poster.className = 'stage-preview-poster';
  poster.alt = '';
  poster.draggable = false;
  poster.decoding = 'async';
  poster.setAttribute('aria-hidden', 'true');
  poster.style.opacity = '0';
  video.before(poster);
  let posterFor = null; // { url, ready: Promise<boolean>, ok } the poster decoded at Settle
  let posterShown = false; // the poster is fully up (its crossfade finished)
  let posterFade = null; // the poster's running animation (kept here: getAnimations() would force a style recalc in a key)
  let preview = null; // { url, gen, timer, shown, fading (the poster's rise), videoFade (the video over its poster) }
  const releaseVideo = () => {
    video.pause();
    video.removeAttribute('src');
    video.load();
  };
  // Reduce motion switched on while the stage is moving (the OS or the Settings toggle): the drift and the storyboard
  // stop at once; WAAPI animations don't follow the CSS kill switch.
  const motionWatch = new MutationObserver(() => {
    if (!reducedMotion()) return;
    stopStoryboard();
    for (const layer of layers) stopDrift(layer);
  });
  motionWatch.observe(document.documentElement, { attributes: true, attributeFilter: ['data-motion'] });

  // ---- Storyboard: several textless stills, one every 6 s, at Settle only ----
  function stopStoryboard() {
    if (!board) return;
    clearTimeout(board.timer);
    board = null;
  }

  function storyboardTick(current) {
    if (board !== current) return;
    if (reducedMotion()) {
      stopStoryboard(); // Reduce motion turned on while resting on a title: no storyboard
      return;
    }
    if (frozen || swapping || dipped || quiet) {
      current.timer = setTimeout(() => storyboardTick(current), STORYBOARD_MS);
      return;
    }
    if (!current.isCurrent()) {
      stopStoryboard();
      return;
    }
    current.index = (current.index + 1) % current.urls.length;
    const url = current.urls[current.index];
    const entry = decoded(url);
    entry.ready.then((ok) => {
      if (board !== current || !current.isCurrent()) return;
      if (ok && !frozen && !swapping && layers[front].url !== url) {
        current.sign = -current.sign;
        crossfade(entry.image, 'backdrop', url, { direction: current.sign > 0 ? 'right' : 'left', duration: T_ART });
        driftLayer(layers[front], current.sign);
      }
      current.timer = setTimeout(() => storyboardTick(current), STORYBOARD_MS);
    });
  }

  /** Living still: a translate-only drift of ±1 % of the width over 24 s, alternating per title. */
  function driftLayer(layer, sign) {
    if (reducedMotion() || layer.mode !== 'backdrop') {
      stopDrift(layer);
      return;
    }
    if (layer.drift) {
      if (layer.drift.playState === 'paused' && !frozen && !quiet) layer.drift.play();
      return;
    }
    const dx = Math.round(sign * g.width * 0.01);
    layer.drift = layer.element.animate([{ transform: 'translate3d(0, 0, 0)' }, { transform: `translate3d(${dx}px, 0, 0)` }], {
      duration: T_DRIFT, easing: EASE_IN_OUT, fill: 'forwards',
    });
  }

  /** The poster's URL: the stage box × DPR, snapped, never above the clip's own width (≤ 1920). */
  const posterUrl = (path) => artUrl(path, Math.min(1920, g.art.w * dpr()));

  /**
   * Takes the poster away (a fade when asked and it is up or rising). Cheap when it is already away: this runs on every
   * key. A poster still rising fades from where its rise is (read from its timing: no style flush), never from 1.
   */
  function hidePoster({ fade = false, duration = previewFade('out') } = {}) {
    const up = posterShown;
    const rising = posterFade;
    posterFade = null;
    posterShown = false;
    if (!up && !rising) return;
    const timed = rising?.effect?.getComputedTiming?.().progress;
    const progress = up ? 1 : timed ?? (rising?.playState === 'finished' ? 1 : 0);
    rising?.cancel();
    const out = fade && !reducedMotion() ? fadeOutFrom(progress, { duration }) : null;
    if (out) posterFade = poster.animate([{ opacity: out.from }, { opacity: 0 }], { duration: out.ms, easing: EASE_IN_OUT });
    poster.style.opacity = '0';
  }

  const previewApi = {
    get active() {
      return Boolean(preview?.shown);
    },
    get disabled() {
      return previewsOff;
    },
    /** Seconds left in the playing clip (null before it is known): the preview chip's "0:12 left". */
    get remaining() {
      if (!preview?.shown) return null;
      const left = video.duration - video.currentTime;
      return Number.isFinite(left) ? Math.max(0, left) : null;
    },
    /** Settle: decode the preview's poster (frame 0) so Taste can crossfade the still into motion. */
    prepare(path) {
      const url = path ? posterUrl(path) : null;
      if (!url) {
        posterFor = null;
        return false;
      }
      if (posterFor?.url === url) return true;
      const entry = { url, ok: false, ready: null };
      poster.src = url;
      entry.ready = poster.decode().then(() => {
        entry.ok = posterFor === entry;
        return entry.ok;
      }, () => {
        if (posterFor === entry) {
          posterFor = null;
          onGone(url);
        }
        return false;
      });
      posterFor = entry;
      return true;
    },
    /** Settle: src set and preload="auto" ~800 ms before Taste. */
    warm(url) {
      if (previewsOff || !PREVIEW_PATH.test(url ?? '')) return false;
      if (preview?.url === url) return true;
      previewApi.stop({ instant: true, keepPoster: true });
      preview = { url, gen: null, timer: 0, shown: false, fading: null, videoFade: null };
      video.preload = 'auto';
      video.src = url;
      return true;
    },
    /** Taste: play; the clip becomes visible on its first presented frame (never on canplay). */
    play(gen, isCurrent) {
      if (!preview || previewsOff) return false;
      preview.gen = gen;
      const current = preview;
      // With the poster decoded, the still is already on screen when the clip's first frame comes: the video dissolves in
      // over its own frame 0 (the handover: the two are drawn a few levels apart) and the poster leaves from under it once
      // the video is opaque. Without a poster the clip fades in over the title's picture.
      const reveal = () => {
        if (preview !== current || !isCurrent()) return;
        current.shown = true;
        art.dataset.preview = 'playing';
        video.style.opacity = '1';
        const reduced = reducedMotion();
        if (posterShown) {
          art.dataset.previewFrom = 'poster';
          const fade = video.animate([{ opacity: 0 }, { opacity: 1 }], { duration: previewFade('handover', { reduced }), easing: EASE_IN_OUT });
          current.videoFade = fade;
          fade.finished.then(() => {
            if (preview !== current || current.videoFade !== fade) return;
            current.videoFade = null;
            hidePoster();
          }, () => {});
        } else {
          delete art.dataset.previewFrom;
          video.animate([{ opacity: 0 }, { opacity: 1 }], { duration: previewFade('in', { reduced }), easing: EASE_IN_OUT });
        }
        current.timer = setTimeout(() => {
          if (preview === current) onPreviewEnd('limit');
        }, PREVIEW_MAX_MS);
      };
      video.onended = () => { if (preview === current) onPreviewEnd('ended'); };
      video.onerror = () => { if (preview === current) onPreviewEnd('error'); };
      video.onwaiting = () => {
        // Downloading slower than it plays: no more previews this app session (throughput guard).
        if (preview === current && current.shown) {
          previewsOff = true;
          onPreviewEnd('stalled');
        }
      };
      const start = () => {
        if (preview !== current || !isCurrent()) return;
        if (typeof video.requestVideoFrameCallback === 'function') video.requestVideoFrameCallback(() => reveal());
        else video.addEventListener('playing', reveal, { once: true });
        video.play().catch(() => { if (preview === current) onPreviewEnd('error'); });
      };
      art.dataset.preview = 'starting';
      if (posterFor?.ok && poster.src.endsWith(posterFor.url)) {
        // The title's picture crossfades to the clip's frame 0 (the poster), then the clip starts on that frame.
        poster.style.opacity = '1';
        const fade = poster.animate([{ opacity: 0 }, { opacity: 1 }], { duration: previewFade('rise', { reduced: reducedMotion() }), easing: EASE_IN_OUT });
        posterFade = fade;
        current.fading = fade;
        fade.finished.then(() => {
          if (posterFade !== fade) return; // cancelled: an input took the stage
          posterFade = null;
          posterShown = true;
          current.fading = null;
          start();
        }, () => {});
      } else {
        start();
      }
      return true;
    },
    /**
     * A key, hidden, blur, player open, route change: fade 160 ms, then pause + release the decoder. `ease`: the pointer
     * stopped it — 300 ms, with the stage's own eased return. `curtain`: it ended by itself (its end, its limit, an
     * error, a stall), so the clip and its poster fade to the title's still over 600 ms — never a cut.
     */
    stop({ instant = false, keepPoster = false, curtain = false, ease = false } = {}) {
      const current = preview;
      const kind = curtain ? 'curtain' : ease ? 'return' : 'out';
      if (!keepPoster) {
        hidePoster({ fade: !instant && Boolean(current), duration: previewFade(kind) });
        if (!current) posterFor = null;
      }
      if (!current) return;
      preview = null;
      clearTimeout(current.timer);
      current.fading?.cancel();
      // Stopped while the video still dissolves in over its poster: it fades out from where it is, never from 1.
      const handover = current.videoFade;
      current.videoFade = null;
      const progress = handover?.effect?.getComputedTiming?.().progress;
      handover?.cancel();
      video.onended = null;
      video.onerror = null;
      video.onwaiting = null;
      delete art.dataset.preview;
      delete art.dataset.previewFrom;
      if (!current.shown || instant || reducedMotion()) {
        video.style.opacity = '0';
        releaseVideo();
        return;
      }
      const out = fadeOutFrom(handover ? progress : 1, { duration: previewFade(kind) });
      const fade = video.animate([{ opacity: out?.from ?? 1 }, { opacity: 0 }], { duration: out?.ms ?? previewFade(kind), easing: EASE_IN_OUT });
      video.style.opacity = '0';
      fade.finished.catch(() => {}).then(() => {
        if (!preview) releaseVideo();
      });
    },
  };

  return {
    /**
     * Shows a title's picture: mode 'backdrop' | 'plate' | 'cover' | 'none'. Resolves true when it swapped (or was
     * already up). `isCurrent()` is checked after every await (stale results are dropped).
     */
    show(request) {
      stopStoryboard();
      const isCurrent = request.isCurrent ?? (() => true);
      const full = { ...request, isCurrent };
      if (request.mode === 'none') {
        waiting?.resolve(false);
        waiting = null;
        return frozen || !isCurrent() ? Promise.resolve(false) : clear();
      }
      if (swapping) {
        waiting?.resolve(false);
        return new Promise((resolve) => { waiting = { request: full, resolve }; });
      }
      return run(full);
    },
    /** True when the picture is decoded and can swap in the Glance frame. */
    isWarm(mode, path, width = null) {
      const url = urlFor(mode, path, width);
      if (!url) return mode === 'none';
      const entry = pool.get(url);
      return Boolean(entry && entry.image.complete && entry.image.naturalWidth);
    },
    url: urlFor,
    get showing() {
      return layers[front].url;
    },
    get showingMode() {
      return layers[front].url ? layers[front].mode : null;
    },
    /** The held picture dips to 55 % while the next title's picture is not ready (120 ms). */
    dip(on) {
      if (on) stopStoryboard();
      if (dipped === on) return;
      dipped = on;
      const to = on ? 0.45 : 0;
      const from = on ? 0 : 0.45;
      dip.style.opacity = String(to);
      dip.animate([{ opacity: from }, { opacity: to }], { duration: on || reducedMotion() ? T_DIP : T_ART, easing: EASE_IN_OUT });
    },
    get dipped() {
      return dipped;
    },
    /** Living still: a translate-only drift of ±1 % of the width over 24 s, alternating per title. */
    drift(on, { sign = 1 } = {}) {
      if (!on) stopStoryboard();
      if (!on) stopDrift(layers[front]);
      else driftLayer(layers[front], sign);
    },
    /**
     * Storyboard: `stills` = [{ url, width }] (textless backdrops, best first). Walks through them every 6 s
     * while the title stays current and nothing else moves the stage. Reduced motion: none (fewer changes).
     */
    storyboard(stills, { isCurrent = () => true } = {}) {
      stopStoryboard();
      if (reducedMotion() || frozen) return;
      const urls = [...new Set(stills.map((still) => urlFor('backdrop', still.url, still.width)).filter(Boolean))];
      if (urls.length < 2) return;
      const shownIndex = urls.indexOf(layers[front].url);
      const current = { urls, index: Math.max(0, shownIndex), timer: 0, isCurrent, sign: 1 };
      board = current;
      current.timer = setTimeout(() => storyboardTick(current), STORYBOARD_MS);
    },
    /** Neighbour backdrops at low priority, no decode (Consider). */
    prefetch(requests) {
      for (const { mode, path, width } of requests) prefetch(urlFor(mode, path, width));
    },
    /** Decodes ahead (warm pool) without showing: the landing title and Back. */
    warmUp(mode, path, width = null) {
      const url = urlFor(mode, path, width);
      if (url) decoded(url);
    },
    freeze(on) {
      frozen = on;
      // A hold can't outlive a freeze: the key-up that ends it never arrives while the window is blurred or hidden,
      // so the living still resumes when the window comes back.
      if (on) quiet = false;
      for (const layer of layers) {
        if (on) layer.drift?.pause();
        else if (!quiet) layer.drift?.play();
      }
      if (on) previewApi.stop({ instant: true });
    },
    /**
     * Keys are moving (`on`, from the first keydown until Settle): the drift pauses where it is (a paused
     * animation costs the compositor nothing, so the key's frame is not queued behind a 4K layer's), the storyboard
     * waits. Settle's drift() resumes it from the same place (no jump).
     */
    hold(on) {
      if (quiet === on) return;
      quiet = on;
      for (const layer of layers) {
        if (on) layer.drift?.pause();
        else if (!frozen) layer.drift?.play();
      }
    },
    resize(geometry) {
      g = geometry;
      for (const layer of layers) {
        const image = layer.element.firstChild;
        if (image && layer.mode) place(layer, image, layer.mode);
      }
    },
    preview: previewApi,
    destroy() {
      motionWatch.disconnect();
      stopStoryboard();
      previewApi.stop({ instant: true });
      for (const layer of layers) stopDrift(layer);
      waiting?.resolve(false);
      waiting = null;
    },
  };
}

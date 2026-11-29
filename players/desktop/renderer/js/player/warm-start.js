// The first title after launch, warmed ahead (a start-time fix). Measured without it: the first
// title of a launch paid 0.4–0.6 s more than later ones — its create answer → master request 36–71 ms (hls.js's import and
// first construction) and its last byte → first frame 430–630 ms (the media pipeline's first spin-up: MediaSource,
// SourceBuffers, the demuxer, the decoder, the renderer) against 55–150 ms later. While the app sits idle after boot, this
// does that work once, off the visible page: hls.js is imported and one instance made and destroyed (its transmuxer worker
// starts), and a muted <video>, kept out of sight, plays a clip — 0.2 s of 64×36 H.264 High, fragmented, VIDEO ONLY —
// through MediaSource to its first presented frame, then lets go of everything. (The clip is inlined below, 1.7 KB: made
// with `ffmpeg -f lavfi -i color=c=black:s=64x36:r=30 -t 0.2 -an -c:v libx264 -profile:v high -level 4.0 -pix_fmt yuv420p
// -g 30 -bf 0 -movflags +frag_keyframe+empty_moov+default_base_moof`.) No audio track:
// a muted element still starts Chromium's audio service for one, and it then stayed up (~30 MB) on an idle Home.
//
//   warmStart({ loadHls, idle, signal })  → Promise<{ hls, media, firstFrameMs, aborted?, error? }>
//
// It never runs twice, and is all idle-time work: each step waits for an idle period (requestIdleCallback) so a key press is
// never queued behind it. A play stops it AT ONCE (`signal`, stopWarmStart(): views/playback.js the moment Play is pressed,
// player/index.js too) — the step in flight included (a play during it used to pay +28–116 ms): the
// idle wait and the hls.js import are no longer waited for (the import itself goes on — the player needs it), and the clip's
// element is torn down mid-append or mid-decode.
//
// The audio path, on intent: with the clip above video only, the app's
// first play with sound paid Chromium's audio-service start itself — +143 ms on its first Direct Play frame (265 vs 123 ms,
// ABBA n = 4) and ~+100 ms on its first music track. So that start is made ahead too, but only where a play is likely: when
// Detail opens, when Play / Resume rests focused on Home's stage, when a music view opens (views/playback.js playIntent,
// views/home.js). A muted element plays a second clip — the same picture WITH an AAC-LC track (2.5 KB: `ffmpeg -f lavfi
// -i color=c=black:s=64x36:r=30 -f lavfi -i anullsrc=r=48000:cl=stereo -t 0.2 -c:v libx264 -profile:v high -level 4.0
// -pix_fmt yuv420p -g 30 -bf 0 -c:a aac -b:a 32k -movflags +frag_keyframe+empty_moov+default_base_moof`) — through
// MediaSource to its first frame, and lets go of it at once.
//   warmAudioIntent({ idle })  → release()   an intent: the warm-up runs in the next idle period (never in the way of the
//                                            view's first paint or a key), once per page; the last intent's release stops
//                                            it if it is still running (its element let go of at once: the next intent
//                                            starts it again). No intent, nothing: an idle Home holds no audio service.
//   warmAudioOutcome()         → { audio, firstFrameMs, aborted?, error? } of its last run, or null
// A play stops it as it stops the video warm-up (stopWarmStart), and afterwards no intent starts it: the play started the
// service. Once it ran to its end the service is up for the page (Chromium keeps it), so no intent runs it again.

const CLIP = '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';
const AUDIO_CLIP = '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';
const TYPE = { video: 'video/mp4; codecs="avc1.640028"', muxed: 'video/mp4; codecs="avc1.640028, mp4a.40.2"' };
let started = null;
const stop = typeof AbortController === 'function' ? new AbortController() : null;

let outcome = null; // what the warm-up did, once it is over (warmStartOutcome: Playback info and test drivers)
let stoppedBy = null; // who stopped it first ('play': views/playback.js, the moment Play is pressed; 'player': player/index.js)

/** What the warm-up did ({ hls, media, firstFrameMs, aborted?, stoppedBy? }), or null while it has not run or is running.
 *  Starts nothing. */
export function warmStartOutcome() {
  return outcome;
}

/** A play is starting: the warm-up stops now, whatever step it is in; its first load does the work itself, for real. */
export function stopWarmStart(by = 'play') {
  stoppedBy ??= by;
  stop?.abort();
}

const aborted = () => new DOMException('aborted', 'AbortError');

/** `promise`, or a rejection the moment `signal` aborts (at once if it already has). */
function abortable(promise, signal) {
  if (!signal) return promise;
  if (signal.aborted) return Promise.reject(aborted());
  return new Promise((resolve, reject) => {
    const onAbort = () => reject(aborted());
    signal.addEventListener('abort', onAbort, { once: true });
    promise.then(
      (value) => { signal.removeEventListener('abort', onAbort); resolve(value); },
      (error) => { signal.removeEventListener('abort', onAbort); reject(error); },
    );
  });
}

/** The next idle period (never asked for once a play started). */
const idleStep = (idle, signal) => (signal?.aborted ? Promise.reject(aborted()) : abortable(new Promise((resolve) => idle(() => resolve())), signal));
const defaultIdle = (fn) => (globalThis.requestIdleCallback ? globalThis.requestIdleCallback(fn, { timeout: 4000 }) : setTimeout(fn, 50));

/** Plays a clip (`clip`, base64; `type`: its SourceBuffer's) through MediaSource to its first presented frame; resolves the
 *  ms that took, rejects on any failure or abort — and lets go of the element, its MediaSource and the object URL either
 *  way, at once. */
async function warmMedia(signal, { clip = CLIP, type = TYPE.video } = {}) {
  if (typeof MediaSource === 'undefined' || !MediaSource.isTypeSupported(type)) return null;
  const bytes = Uint8Array.from(atob(clip), (c) => c.charCodeAt(0));
  const video = document.createElement('video');
  video.muted = true;
  video.playsInline = true;
  video.preload = 'auto';
  const source = new MediaSource();
  const url = URL.createObjectURL(source);
  const t0 = performance.now();
  try {
    video.src = url;
    await abortable(new Promise((resolve, reject) => {
      source.addEventListener('sourceopen', resolve, { once: true });
      video.addEventListener('error', () => reject(new Error('warm-start: the element failed')), { once: true });
    }), signal);
    // One SourceBuffer: video only for the idle warm-up (hls.js makes one per track; the video path is the one the first
    // title waits on), both tracks of the muxed clip for the audio half.
    const buffer = source.addSourceBuffer(type);
    await abortable(new Promise((resolve, reject) => {
      buffer.addEventListener('updateend', resolve, { once: true });
      buffer.addEventListener('error', () => reject(new Error('warm-start: append failed')), { once: true });
      buffer.appendBuffer(bytes);
    }), signal);
    let timer = null;
    try {
      await abortable(new Promise((resolve, reject) => {
        timer = setTimeout(() => reject(new Error('warm-start: no frame')), 5000);
        if (typeof video.requestVideoFrameCallback === 'function') video.requestVideoFrameCallback(() => resolve());
        else video.addEventListener('loadeddata', () => resolve(), { once: true });
        video.play().catch(() => {}); // muted: allowed; the first frame is decoded either way
      }), signal);
    } finally {
      clearTimeout(timer);
    }
    return Math.round(performance.now() - t0);
  } finally {
    // Released at once, also mid-append or mid-decode (the element's teardown detaches the MediaSource and ends both).
    try { video.pause(); } catch { /* gone */ }
    video.removeAttribute('src');
    video.load();
    URL.revokeObjectURL(url);
  }
}

/**
 * The warm-up, once per page. `loadHls`: the player's loader (hls-loader.js); `idle`: requestIdleCallback-like; `signal`:
 * aborted when a play starts (stopWarmStart).
 */
export function warmStart({ loadHls, idle = defaultIdle, signal = stop?.signal ?? null } = {}) {
  started ??= (async () => {
    const result = { hls: false, media: false, firstFrameMs: null };
    try {
      await idleStep(idle, signal);
      const Hls = await abortable(loadHls(), signal);
      await idleStep(idle, signal);
      // One instance made and dropped: its config, its controllers and its transmuxer worker (a blob: worker) are set up once.
      const hls = new Hls({ autoStartLoad: false, enableWorker: true });
      hls.destroy();
      result.hls = true;
      await idleStep(idle, signal);
      result.firstFrameMs = await warmMedia(signal);
      result.media = result.firstFrameMs !== null;
    } catch (error) {
      // Stopped by a play, or a warm-up that failed: either changes nothing — the first title does the work itself.
      if (error?.name === 'AbortError' || signal?.aborted) Object.assign(result, { aborted: true, stoppedBy });
      else result.error = String(error?.message ?? error).slice(0, 120);
    }
    outcome = result;
    return result;
  })();
  return started;
}

// ---- The audio path, on intent -------------------------------------------------------------------------------------

let audioOutcome = null; // its last run's outcome
let audioDone = false; // it ran to its end (or failed): never again for the page
let audioRun = null; // { controller } while it runs
let audioRuns = 0; // runs started (the last one's outcome is the one kept)
const audioIntents = new Set();

/** What the audio warm-up's last run did ({ audio, firstFrameMs, aborted?, error? }), or null. Starts nothing. */
export function warmAudioOutcome() {
  return audioOutcome;
}

/**
 * An intent to play (see the header): warms the audio path in the next idle period, once per page; returns release(), which
 * ends this intent — the last one to go stops a run still in flight. `idle`: requestIdleCallback-like.
 */
export function warmAudioIntent({ idle = defaultIdle } = {}) {
  if (audioDone || stop?.signal?.aborted) return () => {};
  const intent = {};
  audioIntents.add(intent);
  if (!audioRun) {
    const controller = new AbortController();
    const run = { controller };
    const seq = ++audioRuns;
    audioRun = run;
    // A play stops it (stopWarmStart): its own first load starts the audio service, for real.
    const onPlay = () => controller.abort();
    stop?.signal?.addEventListener('abort', onPlay, { once: true });
    (async () => {
      const result = { audio: false, firstFrameMs: null };
      try {
        await idleStep(idle, controller.signal);
        result.firstFrameMs = await warmMedia(controller.signal, { clip: AUDIO_CLIP, type: TYPE.muxed });
        result.audio = result.firstFrameMs !== null;
        audioDone = true;
      } catch (error) {
        if (error?.name === 'AbortError' || controller.signal.aborted) result.aborted = true; // left, or a play: may run again
        else {
          result.error = String(error?.message ?? error).slice(0, 120);
          audioDone = true; // it cannot run here: not again
        }
      } finally {
        stop?.signal?.removeEventListener('abort', onPlay);
        if (audioRun === run) audioRun = null;
      }
      if (seq === audioRuns) audioOutcome = result;
    })();
  }
  let held = true;
  return () => {
    if (!held) return;
    held = false;
    audioIntents.delete(intent);
    if (audioIntents.size || !audioRun) return;
    // The last intent left before it was done: let go of it now (a new intent starts a new run).
    const run = audioRun;
    audioRun = null;
    run.controller.abort();
  };
}

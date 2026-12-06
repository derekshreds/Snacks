// The soft tick a keyboard or remote move of the cursor makes (focus.js onKeyMove). The samples are made here, unit-tested.
//
// Played by a few <audio> elements of a WAV made at startup, not by Web Audio: `new AudioContext()` opens the output device
// synchronously on the main thread (129 ms in Electron 43 on macOS, measured 2026-12-05), and a key must never wait for it.
// A media element opens the device off the main thread (5 ms to make, 2 ms to play, no frame gap: same measurement).
//
//   const sound = createNavSound({ silent: () => playerOpen });
//   sound.prepare();   // at idle: renders the WAV only. No element is made at idle: an <audio> with a source starts
//                      // Chromium's audio service even with preload none, and the idle warm-up starts none (home-stage
//                      // suite). Each voice is made when a tick first needs it.
//   sound.play();      // one tick (dropped when silent, or within MIN_GAP_MS of the last)

export const TICK_RATE = 48000;
/** The tick's length (ms). */
export const TICK_MS = 45;
/** Peak level (linear; ≈ −13 dBFS): a soft tick under whatever the system volume is. */
export const TICK_PEAK = 0.22;
/** Moves closer together than this (a held key's quickest run) tick once. */
export const MIN_GAP_MS = 30;
const VOICES = 3;

/**
 * The tick: a short wooden "tock" (a sine gliding 1.5 → 1.1 kHz, 9 ms decay) with a 2.5 ms breath of high noise for its
 * edge, faded in over 0.8 ms and out over the last 5 ms (no click at either end). Seeded noise: the same samples every time.
 */
export function tickSamples(rate = TICK_RATE) {
  const length = Math.round((rate * TICK_MS) / 1000);
  const out = new Float32Array(length);
  let seed = 0x5eed;
  let phase = 0;
  let previous = 0;
  let peak = 0;
  for (let i = 0; i < length; i += 1) {
    const t = i / rate;
    const frequency = 1100 + 400 * Math.exp(-t / 0.006);
    phase += (2 * Math.PI * frequency) / rate;
    seed = (seed * 1664525 + 1013904223) >>> 0;
    const white = seed / 0x80000000 - 1;
    const high = white - previous; // a one-pole high-pass: the noise keeps only its edge
    previous = white;
    const attack = Math.min(1, t / 0.0008);
    const release = Math.min(1, (length - 1 - i) / (rate * 0.005));
    const value = attack * release * (0.75 * Math.sin(phase) * Math.exp(-t / 0.009) + 0.18 * high * Math.exp(-t / 0.0025));
    out[i] = value;
    peak = Math.max(peak, Math.abs(value));
  }
  const gain = peak > 0 ? TICK_PEAK / peak : 0;
  for (let i = 0; i < length; i += 1) out[i] *= gain;
  return out;
}

/** 16-bit mono PCM WAV of `samples` (−1…1). */
export function wavBytes(samples, rate = TICK_RATE) {
  const bytes = new Uint8Array(44 + samples.length * 2);
  const view = new DataView(bytes.buffer);
  const text = (offset, value) => {
    for (let i = 0; i < value.length; i += 1) bytes[offset + i] = value.charCodeAt(i);
  };
  text(0, 'RIFF');
  view.setUint32(4, 36 + samples.length * 2, true);
  text(8, 'WAVE');
  text(12, 'fmt ');
  view.setUint32(16, 16, true);
  view.setUint16(20, 1, true); // PCM
  view.setUint16(22, 1, true); // mono
  view.setUint32(24, rate, true);
  view.setUint32(28, rate * 2, true);
  view.setUint16(32, 2, true);
  view.setUint16(34, 16, true);
  text(36, 'data');
  view.setUint32(40, samples.length * 2, true);
  for (let i = 0; i < samples.length; i += 1) view.setInt16(44 + i * 2, Math.round(Math.max(-1, Math.min(1, samples[i])) * 0x7fff), true);
  return bytes;
}

/**
 * The tick's player. `makeAudio(url)` → an HTMLAudioElement-like ({ play(), currentTime, preload }); `silent()` true drops a
 * tick (the video player is open).
 */
export function createNavSound({
  makeAudio = (url) => new globalThis.Audio(url),
  makeUrl = (bytes) => globalThis.URL.createObjectURL(new globalThis.Blob([bytes], { type: 'audio/wav' })),
  now = () => globalThis.performance?.now?.() ?? Date.now(),
  silent = () => false,
} = {}) {
  let url; // the WAV's URL (null: no audio here)
  const voices = [];
  let next = 0;
  let lastAt = -Infinity;

  function prepare() {
    if (url !== undefined) return;
    try {
      url = makeUrl(wavBytes(tickSamples()));
    } catch {
      url = null; // no audio here: moves stay silent
    }
  }

  /** The n-th voice, made the first time it is wanted. */
  function voice(n) {
    if (!voices[n]) {
      const audio = makeAudio(url);
      audio.preload = 'auto';
      voices[n] = audio;
    }
    return voices[n];
  }

  return {
    prepare,
    /** One tick. True when it was played. */
    play() {
      if (silent()) return false;
      const at = now();
      if (at - lastAt < MIN_GAP_MS) return false;
      lastAt = at;
      prepare();
      if (!url) return false;
      try {
        const audio = voice(next);
        next = (next + 1) % VOICES;
        audio.currentTime = 0;
        audio.play()?.catch?.(() => {});
      } catch {
        return false;
      }
      return true;
    },
  };
}

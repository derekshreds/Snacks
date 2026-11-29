// Device profile for POST /playback/sessions.
// DOM-light: every browser probe is injected, so the builder is unit-tested in node.
//
// Facts verified on Electron 43.8.3:
//   - MKV plays through <video src> (canPlayType video/x-matroska) but not through MSE.
//   - AC-3 / E-AC-3 / DTS / TrueHD "direct play" silently (video without sound, no error event), so
//     they are never offered for Direct Play, whatever canPlayType says. ALAC fails outright.
//   - Dolby Vision codec strings (dvh1/dvhe) are unsupported; the server presents DV as HEVC HDR10.
//   - HTMLMediaElement.audioTracks only exists with the AudioVideoTracks blink feature (the shell
//     enables it); without it Direct Play cannot switch to a non-default audio track.

// Probe strings. Each list is ordered best-first; the first supported entry wins.
const DIRECT_CONTAINERS = [
  ['mp4', ['video/mp4']],
  ['mov', ['video/quicktime']],
  ['matroska', ['video/x-matroska', 'video/x-matroska; codecs="avc1.640028"']],
  ['webm', ['video/webm']],
];
const DIRECT_VIDEO = [
  ['h264', ['video/mp4; codecs="avc1.640028"']],
  ['hevc', ['video/mp4; codecs="hvc1.1.6.L120.90"', 'video/mp4; codecs="hev1.1.6.L120.90"']],
  ['av1', ['video/mp4; codecs="av01.0.08M.08"']],
  ['vp9', ['video/webm; codecs="vp9"', 'video/mp4; codecs="vp09.00.10.08"']],
];
// Only codecs that really produce sound through <video src>; see the header comment.
const DIRECT_AUDIO = [
  ['aac', ['audio/mp4; codecs="mp4a.40.2"']],
  ['mp3', ['audio/mpeg', 'audio/mp4; codecs="mp4a.69"']],
  ['opus', ['audio/webm; codecs="opus"', 'audio/mp4; codecs="opus"']],
  ['flac', ['audio/flac', 'audio/mp4; codecs="flac"']],
];

const MSE_H264_LEVELS = [[52, 'avc1.640034'], [51, 'avc1.640033'], [42, 'avc1.64002A'], [41, 'avc1.640029'], [40, 'avc1.640028'], [31, 'avc1.64001F']];
const MSE_BIT_DEPTH = {
  hevc: [[10, 'hvc1.2.4.L153.B0'], [8, 'hvc1.1.6.L153.B0']],
  av1: [[10, 'av01.0.13M.10'], [8, 'av01.0.08M.08']],
  vp9: [[10, 'vp09.02.51.10'], [8, 'vp09.00.51.08']],
};
const MSE_AUDIO = [
  ['aac', 'audio/mp4; codecs="mp4a.40.2"'],
  ['mp3', 'audio/mp4; codecs="mp4a.69"'],
  ['opus', 'audio/mp4; codecs="opus"'],
  ['flac', 'audio/mp4; codecs="flac"'],
  // Only when the platform really decodes them in MSE (false on Electron 43 / macOS).
  ['ac3', 'audio/mp4; codecs="ac-3"'],
  ['eac3', 'audio/mp4; codecs="ec-3"'],
];

const HDR_PROBES = [
  ['hdr10', { transferFunction: 'pq', colorGamut: 'rec2020', hdrMetadataType: 'smpteSt2086' }],
  ['hlg', { transferFunction: 'hlg', colorGamut: 'rec2020' }],
  ['hdr10plus', { transferFunction: 'pq', colorGamut: 'rec2020', hdrMetadataType: 'smpteSt2094-40' }],
];
const HEVC_MAIN10 = 'video/mp4; codecs="hvc1.2.4.L153.B0"';

const yes = (answer) => answer === 'probably' || answer === 'maybe' || answer === true;

/**
 * Builds the profile from injected probes.
 *   env.canPlayType(mime)       → '' | 'maybe' | 'probably'   (HTMLMediaElement.canPlayType)
 *   env.isTypeSupported(mime)   → boolean                      (MediaSource.isTypeSupported)
 *   env.decodingInfo(config)    → Promise<{ supported }>       (navigator.mediaCapabilities, optional)
 *   env.hdrDisplay              → boolean                      (matchMedia('(dynamic-range: high)'))
 *   env.audioTrackSwitching     → boolean                      ('audioTracks' in HTMLMediaElement.prototype)
 *   env.maxAudioChannels        → number                       (output device channels, default 2)
 */
export async function buildDeviceProfile(env) {
  const canPlay = (mime) => {
    try {
      return yes(env.canPlayType?.(mime));
    } catch {
      return false;
    }
  };
  const mseOk = (mime) => {
    try {
      return Boolean(env.isTypeSupported?.(mime));
    } catch {
      return false;
    }
  };
  const decodes = async (config) => {
    if (!env.decodingInfo) return null;
    try {
      const result = await env.decodingInfo(config);
      return Boolean(result?.supported);
    } catch {
      return false;
    }
  };

  const pick = (table, test) => table.filter(([, probes]) => probes.some(test)).map(([name]) => name);

  const directPlay = {
    containers: pick(DIRECT_CONTAINERS, canPlay),
    videoCodecs: pick(DIRECT_VIDEO, canPlay),
    audioCodecs: pick(DIRECT_AUDIO, canPlay),
  };

  const videoCodecs = [];
  const h264 = MSE_H264_LEVELS.find(([, codec]) => mseOk(`video/mp4; codecs="${codec}"`));
  if (h264) videoCodecs.push({ codec: 'h264', maxLevel: h264[0] });
  for (const [codec, depths] of Object.entries(MSE_BIT_DEPTH)) {
    const best = depths.find(([, string]) => mseOk(`video/mp4; codecs="${string}"`));
    if (best) videoCodecs.push({ codec, maxBitDepth: best[0] });
  }
  const mse = {
    videoCodecs,
    audioCodecs: MSE_AUDIO.filter(([, mime]) => mseOk(mime)).map(([name]) => name),
  };

  // HDR: only when the display can show it; otherwise the server tone-maps to SDR.
  const hdr = [];
  const hevc10 = videoCodecs.some((entry) => entry.codec === 'hevc' && entry.maxBitDepth >= 10);
  if (env.hdrDisplay && hevc10) {
    for (const [name, video] of HDR_PROBES) {
      const supported = await decodes({
        type: 'media-source',
        video: { contentType: HEVC_MAIN10, width: 3840, height: 2160, bitrate: 20_000_000, framerate: 24, ...video },
      });
      // Without mediaCapabilities, trust the HDR display for the two baseline formats.
      if (supported === true || (supported === null && name !== 'hdr10plus')) hdr.push(name);
    }
  }

  // Resolution ceiling: 4K unless the decoder says otherwise.
  const uhd = await decodes({
    type: 'media-source',
    video: { contentType: hevc10 ? HEVC_MAIN10 : 'video/mp4; codecs="avc1.640034"', width: 3840, height: 2160, bitrate: 20_000_000, framerate: 24 },
  });
  const [maxWidth, maxHeight] = uhd === false ? [1920, 1080] : [3840, 2160];

  const channels = Number(env.maxAudioChannels);
  return {
    directPlay,
    mse,
    hdr,
    maxWidth,
    maxHeight,
    maxAudioChannels: channels >= 8 ? 8 : channels >= 6 ? 6 : 2,
    audioTrackSwitching: Boolean(env.audioTrackSwitching),
  };
}

/** A profile with Direct Play disabled (fallback when a Direct Play file fails to decode). */
export function withoutDirectPlay(profile) {
  return { ...profile, directPlay: { containers: [], videoCodecs: [], audioCodecs: [] } };
}

// ---- Browser probes ----------------------------------------------------------------------------

let codecProbe = null; // { hdrDisplay, promise }
let channelCount = null;

// The output channel count needs an AudioContext, and constructing one opens the audio device
// synchronously: ~110–280 ms on macOS when no audio is playing, ~2 ms while media plays.
// Probed inside Play, it made every launch's first Play click a 220–280 ms long task; probed at idle
// after launch, it was a 110–200 ms freeze for whoever clicked then. Now nothing opens
// the device on purpose: a profile reads the remembered count (stereo on a device that never stored
// one), and playback re-reads it once media is audible (refreshOutputChannels: cheap then, and it
// follows output-device changes), so a 5.1 device gets 5.1 from its second session on.
const CHANNELS_KEY = 'snacks.audio.outputChannels';

function storedChannels() {
  try {
    const count = Number(globalThis.localStorage?.getItem(CHANNELS_KEY));
    return Number.isInteger(count) && count >= 1 && count <= 32 ? count : null;
  } catch {
    return null;
  }
}

/** Opens an AudioContext to read the default device's channel count (2 unless it reports more). */
function probeOutputChannels() {
  let count = 2;
  try {
    const Context = globalThis.AudioContext ?? globalThis.webkitAudioContext;
    if (Context) {
      const context = new Context();
      count = Number(context.destination?.maxChannelCount) || 2;
      context.close?.().catch(() => {});
    }
  } catch {
    /* keep stereo */
  }
  if (count !== channelCount) codecProbe = null; // profiles built with the old count are stale
  channelCount = count;
  try {
    globalThis.localStorage?.setItem(CHANNELS_KEY, String(count));
  } catch {
    /* storage unavailable: this launch's probe still applies */
  }
  return count;
}

/** Output channels without touching the audio device: this launch's probe, the last one, or stereo. */
function outputChannels() {
  return channelCount ?? storedChannels() ?? 2;
}

/** Re-reads the output channel count. Call while media is playing: the device is open, so it's cheap. */
export function refreshOutputChannels() {
  probeOutputChannels();
}

let warmed = false;

/**
 * Prepares what the first Play needs while the app is idle, once per launch: the codec probes (the
 * audio device is left closed, see above). Safe to call repeatedly.
 */
export function warmDeviceProbes({ preferSdr = false } = {}) {
  if (warmed) return;
  warmed = true;
  getDeviceProfile({ preferSdr }).catch(() => {});
}

function browserEnv() {
  const element = document.createElement('video');
  const caps = globalThis.navigator?.mediaCapabilities;
  return {
    canPlayType: (mime) => element.canPlayType(mime),
    isTypeSupported: (mime) => Boolean(globalThis.MediaSource?.isTypeSupported?.(mime)),
    decodingInfo: caps?.decodingInfo ? (config) => caps.decodingInfo(config) : null,
    hdrDisplay: Boolean(globalThis.matchMedia?.('(dynamic-range: high)').matches),
    audioTrackSwitching: typeof HTMLMediaElement !== 'undefined' && 'audioTracks' in HTMLMediaElement.prototype,
    maxAudioChannels: outputChannels(),
  };
}

/**
 * The profile for this device. Codec probes are cached for the app's lifetime; HDR is re-checked
 * each time because the window may have moved to another display. `preferSdr` (Settings → Playback
 * → Dynamic range: Always SDR) presents an HDR display as SDR, so the server tone-maps HDR titles.
 */
export async function getDeviceProfile({ preferSdr = false } = {}) {
  const hdrDisplay = !preferSdr && Boolean(globalThis.matchMedia?.('(dynamic-range: high)').matches);
  if (!codecProbe || codecProbe.hdrDisplay !== hdrDisplay) {
    codecProbe = { hdrDisplay, promise: buildDeviceProfile({ ...browserEnv(), hdrDisplay }) };
  }
  return structuredClone(await codecProbe.promise);
}

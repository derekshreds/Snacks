// Audio codecs this device plays natively, sent as /items/{id}/stream?codecs=… so the server returns
// the original file when it can and a cached FLAC/AAC transcode otherwise.
// Names are the server's probed codec names. ALAC is never claimed (Electron fails on it), and
// neither are AC-3/E-AC-3/DTS (they decode silently).

const PROBES = [
  ['aac', ['audio/mp4; codecs="mp4a.40.2"', 'audio/aac']],
  ['mp3', ['audio/mpeg', 'audio/mp4; codecs="mp3"']],
  ['opus', ['audio/ogg; codecs="opus"', 'audio/webm; codecs="opus"']],
  ['flac', ['audio/flac', 'audio/mp4; codecs="flac"']],
  ['vorbis', ['audio/ogg; codecs="vorbis"', 'audio/webm; codecs="vorbis"']],
];

const FALLBACK = ['aac', 'mp3'];

/** Codec names `element.canPlayType` accepts (falls back to aac+mp3 when it can't be asked). */
export function supportedCodecs(element) {
  if (!element || typeof element.canPlayType !== 'function') return FALLBACK;
  const supported = PROBES
    .filter(([, types]) => types.some((type) => {
      try {
        return element.canPlayType(type) !== '';
      } catch {
        return false;
      }
    }))
    .map(([name]) => name);
  return supported.length ? supported : FALLBACK;
}

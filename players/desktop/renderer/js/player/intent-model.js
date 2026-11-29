// Play intent: what the viewer last asked for, kept apart from what the <video> element happens to be
// doing. DOM-free, unit-tested.
//
// Every recovery that re-attaches or reloads the media (hls.recoverMediaError — also the one hls.js
// runs by itself after CHUNK_DEMUXER_ERROR_APPEND_FAILED —, an engine reload, a new session, a PATCH
// that changes the stream, an access hold) runs the element's load algorithm, which leaves it paused,
// and a decode error pauses it too. Nothing in hls.js plays it again. So the player never reads
// `video.paused` as the viewer's wish: the intent changes only on the viewer's own play / pause (keys,
// clicks, Media Session, the PiP window), at the start of a title, at its end and on the "still
// watching?" stop; a session stop or a card keeps playback held. Whenever the media is ready again
// and the intent is play, the player hands the element one play() (so a reset never leaves it paused).

/** The element's readyState from which playback can continue (HAVE_FUTURE_DATA). */
const HAVE_FUTURE_DATA = 3;
/** Or HAVE_CURRENT_DATA with at least this much buffered ahead (seconds). */
const MIN_AHEAD_SECONDS = 0.5;
/** Fewest milliseconds between two play() attempts (each one is a promise the element may reject). */
export const RESUME_RETRY_MS = 500;

/**
 * Whether the player should call play() now.
 *   intent      'play' | 'pause'   the viewer's last wish
 *   held        a card, "still watching?", an ended or held session, no media: nothing may play
 *   paused, ended, readyState, bufferAhead (seconds)   the element
 *   pending     a play() is still on its way
 *   sinceAttempt  ms since the last play() attempt (Infinity when none)
 */
export function shouldResume({ intent, held = false, paused, ended = false, readyState = 0, bufferAhead = 0, pending = false, sinceAttempt = Infinity }) {
  if (intent !== 'play' || held || !paused || ended || pending) return false;
  if (sinceAttempt < RESUME_RETRY_MS) return false;
  return readyState >= HAVE_FUTURE_DATA || (readyState >= HAVE_FUTURE_DATA - 1 && bufferAhead >= MIN_AHEAD_SECONDS);
}

/**
 * How a `pause` event of the element reads: the viewer's (the UI shows paused), or the media's own (a
 * decode error, a reset, a reload while the viewer wants to play: the UI shows buffering and playback
 * resumes once the media is ready). `held` stops count as the viewer's view of "paused".
 * `mediaBusy`: a load or a recovery the player started is in flight, or the element has an error. Only then is a
 * pause the media's: any other pause while the intent is play was made outside the player's own
 * controls — Chromium pauses the video when the viewer closes the Picture-in-Picture window — and is the viewer's.
 */
export function pauseKind({ intent, held = false, ended = false, mediaBusy = false }) {
  if (ended) return 'ended';
  return intent === 'play' && !held && mediaBusy ? 'media' : 'viewer';
}

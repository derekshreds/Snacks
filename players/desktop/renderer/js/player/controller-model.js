// The player controller's decisions, DOM-free: player.js reads its state, asks these functions what to do,
// and does it. They hold the rules player.js applies — the paused takeover, the "stopped from another
// device" card and the released Play's offer, the slow-link cap and the track choice carried into the
// next title's create — so `npm run check` guards them (tests/renderer/player-controller.test.mjs), not only
// the opt-in live suite. The primitives they compose are resume-point.js, stall-model.js and track-carry.js.
//
// Inputs that read the media element (the playhead) are functions, called only when a decision needs them: reading the
// playhead settles the player's known position, so it must not happen on a change that concerns another title.
//
// Cards come back as data: { kind, icon, title, text, choice, actions: [{ label, primary?, icon?, act, position? }] },
// act = 'resume' (at `position`, or where this device is when absent) | 'next' (the next episode) | 'back'. player.js
// turns each act into its handler (#cardActions).

import { formatClock } from '../core/format.js';
import { resumePoint, takenOver, nearEnd } from './resume-point.js';
import { carryTracks } from './track-carry.js';
import { singleVariant, slowLink, stallCap } from './stall-model.js';

// ---- Other devices: the paused takeover, the stopped card and the released Play ------------------------------------

/**
 * This device's position against what the server stored (resume-point.js resumePoint): 'local' | 'elsewhere' |
 * 'finished', with the position each offers. `saved` / `since`: this title's last stored report and its start
 * (Date.now()); `duration` / `creditsStart`: the near-end rule (nearEnd).
 */
export function deviceChoice({ local, stored = null, saved = null, since = 0, duration = 0, creditsStart = null, writerOf = () => null }) {
  return resumePoint({ local, stored: stored ?? null, saved, since, nearEnd: nearEnd(local, duration, creditsStart), writer: stored ? writerOf(stored) : null });
}

/**
 * A user-state change (the userState Map's changed ids) seen by the player:
 *   'refresh-card' — the "stopped from another device / by the server" card shows for this title: its resume point
 *                    follows what the other device stored;
 *   'release'      — the viewer paused this title and another device's write took it over (takenOver): let the session
 *                    go without a position, so this device's stale playhead never overwrites the newer one;
 *   null           — nothing (another title, the player closed, or this device is watching, busy or already released).
 * `watch`: { reporting, released, paused, intent, ended, busy } — a progress reporter is live; the session was already let
 * go; the element is paused; the viewer's last intent ('play' | 'pause'); the title ended; a stop, recreate, bridge or
 * reconnect is going on. `stored()` / `local()` / `own()`: the stored user state, the playhead, this title's own stored
 * positions (read only when a takeover is possible).
 */
export function userStateAction({ open, itemId, changed, stoppedBy = null, watch, stored, local, own, since, duration = 0, creditsStart = null }) {
  if (!open || !Number.isInteger(itemId) || !changed?.has?.(itemId)) return null;
  if (stoppedBy === 'revoked' || stoppedBy === 'admin') return 'refresh-card';
  const { reporting, released, paused, intent, ended, busy } = watch ?? {};
  if (!reporting || released || !paused || intent !== 'pause' || ended || busy) return null;
  const at = local();
  return takenOver({ stored: stored(), local: at, own: own(), since, nearEnd: nearEnd(at, duration, creditsStart) }) ? 'release' : null;
}

/**
 * Letting the session go while paused (a takeover, the idle timer, a wake that found the title moved on, a lapse):
 * null when there is nothing to let go (closed, no session or reporter, already released, or busy with a stop,
 * recreate, bridge or reconnect); else the DELETE's position — always null: what the server stored stands (no
 * stale position over another device's progress; session.js end(null)) — and the released record ({ reason, position }: Play resumes from it, the frame is kept).
 */
export function releasePlan({ open, hasSession, reporting, released, busy, reason, position }) {
  if (!open || !hasSession || !reporting || released || busy) return null;
  return { endPosition: null, released: { reason, position: position() } };
}

const BACK = Object.freeze({ label: 'Back', act: 'back' });

/**
 * "Playback was stopped from another device" (reason revoked) / "by the server" (admin): Resume where this device was —
 * or, when another device played on since (deviceChoice 'elsewhere'), "Resume from <there>" first and this device's
 * position second; when it finished the title there, the next episode first (when there is one). `choice` inputs as
 * deviceChoice's; `hasNext`: the session has a next episode.
 */
export function stoppedCard({ reason, position, stored = null, saved = null, since = 0, duration = 0, creditsStart = null, hasNext = false, writerOf }) {
  const title = reason === 'admin' ? 'Playback was stopped by the server' : 'Playback was stopped from another device';
  const choice = deviceChoice({ local: position, stored, saved, since, duration, creditsStart, writerOf });
  const here = { label: `Resume from ${formatClock(position)}`, icon: 'play', act: 'resume', position };
  if (choice.kind === 'elsewhere') {
    return {
      kind: 'ended', icon: 'devices', title, choice: choice.kind,
      text: `It was watched to ${formatClock(choice.position)} there.`,
      actions: [{ label: `Resume from ${formatClock(choice.position)}`, primary: true, icon: 'play', act: 'resume', position: choice.position }, here, BACK],
    };
  }
  if (choice.kind === 'finished') {
    return {
      kind: 'ended', icon: 'devices', title, choice: choice.kind,
      text: 'It was watched to the end there.',
      actions: [hasNext ? { label: 'Play next episode', primary: true, icon: 'next', act: 'next' } : null, { ...here, primary: !hasNext }, BACK].filter(Boolean),
    };
  }
  return {
    kind: 'ended', icon: 'devices', title, choice: choice.kind,
    text: 'You can pick up where you left off.',
    actions: [{ label: 'Resume', primary: true, icon: 'play', act: 'resume' }, BACK],
  };
}

/**
 * Play on a released session, once the stored state is read: 'local' resumes here (a new session at the released
 * position); otherwise the offer card (offerCard).
 */
export function releasedPlay(choice) {
  return choice?.kind === 'local' ? 'resume' : 'offer';
}

/**
 * "Watched on another device · It was left at 50:00 there": Resume from there (primary) · Resume here from 30:04 · Back;
 * "Finished on another device": Play next episode (when there is one) · Watch from 30:04 · Back. `choice` from
 * deviceChoice (not 'local').
 */
export function offerCard({ choice, hasNext = false }) {
  const local = choice.local;
  const here = { label: `Resume here from ${formatClock(local)}`, act: 'resume', position: local };
  if (choice.kind === 'finished') {
    return {
      kind: 'resume', icon: 'devices', choice: choice.kind,
      title: 'Finished on another device',
      text: 'This title was watched to the end there.',
      actions: [hasNext ? { label: 'Play next episode', primary: true, icon: 'next', act: 'next' } : null,
        { ...here, label: `Watch from ${formatClock(local)}`, primary: !hasNext, icon: 'play' }, BACK].filter(Boolean),
    };
  }
  return {
    kind: 'resume', icon: 'devices', choice: choice.kind,
    title: 'Watched on another device',
    text: `It was left at ${formatClock(choice.position)} there.`,
    actions: [{ label: `Resume from ${formatClock(choice.position)}`, primary: true, icon: 'play', act: 'resume', position: choice.position }, here, BACK],
  };
}

// ---- A link slower than a single-variant video ----------------------------------------------------------------------

/** A seek this recent explains a wait (the buffer refills at the new place). */
export const SEEK_WAIT_MS = 2000;
/** A busy or unreachable server's answer (503, 502, 504) this recent explains a wait. */
export const BUSY_WAIT_MS = 45_000;

/**
 * Whether a wait that starts now is the link's or explained by something else: before the first frame (a start), during
 * or just after a seek, while a load or recovery the player started is still busy, or just after the server said it was
 * busy. Ages in ms (Infinity / null when it never happened).
 */
export function stallExcused({ firstFrame, seeking, sinceSeekMs = Infinity, mediaBusy = false, sinceBusyMs = null }) {
  const busy = sinceBusyMs !== null && sinceBusyMs < BUSY_WAIT_MS;
  return !firstFrame || Boolean(seeking) || sinceSeekMs < SEEK_WAIT_MS || Boolean(mediaBusy) || busy;
}

/** The link's measured throughput in bit/s: HLS — the engine's fragment estimate; Direct Play — buffered-end growth
 *  (media seconds per wall-clock second) × the file's bitrate. NaN when not measured yet. */
export function linkThroughput({ kind, measuredBandwidth = null, growthRate = null, bitrate = 0 }) {
  if (kind === 'hls') return Number.isFinite(measuredBandwidth) ? measuredBandwidth : NaN;
  return (growthRate ?? NaN) * bitrate;
}

/**
 * One tick while the picture waits: `slow` — the session has one variant (Direct Play, HDR passthrough), the viewer has
 * not lifted a cap for this title (`disarmed`), it is not released, and the measured link (`measure()`, read only then)
 * is below the variant's bitrate with margin; `cap` — the maxBitrate to ask for now, or null: once per title (`asked`),
 * never while a card shows, a quality change is in flight or the server is being waited for (`blocked`), and only once
 * the waits add up to a stall (`stalled()`, read last).
 */
export function stallStep({ session, disarmed = false, released = false, asked = false, blocked = false, measure, stalled }) {
  let slow = false;
  let throughput = NaN;
  if (singleVariant(session) && !disarmed && !released) {
    throughput = measure();
    slow = slowLink({ throughput, bitrate: Number(session.variants?.[0]?.bitrate) || 0 });
  }
  const cap = slow && !asked && !blocked && stalled() ? stallCap(throughput) : null;
  return { slow, cap };
}

// ---- The viewer's track choice into the next title's create --------------------------------------------------------

/** Whether a track choice is being carried (the next title's detail is read for it: Up Next's prefetch, playNext). */
export function carrying(carry) {
  return Boolean(carry?.audio || carry?.subtitle);
}

/**
 * The next title's create with the carried choice (track-carry.js): with one version, its matched audio index and
 * subtitle id go into the POST (so the server picks the method once) — `request` unchanged when neither matched; with
 * several versions (or no detail read), `pending` asks for the match on the session once it is created (#carryOnto).
 */
export function carriedCreate({ request, carry, detail, playingLanguage = null, readLanguage = null, autoForced = true }) {
  const versions = Array.isArray(detail?.versions) ? detail.versions : [];
  if (versions.length !== 1 || !Number.isInteger(versions[0]?.id)) return { request, pending: { playingLanguage } };
  const { audioIndex, subtitleId } = carryTracks(carry, versions[0], { playingLanguage, readLanguage, autoForced });
  if (audioIndex === null && subtitleId === null) return { request, pending: null };
  return { request: { ...request, versionId: versions[0].id, audioIndex, subtitleId, soleVersion: true }, pending: null };
}

// Video player controller. Owns #layer-player, the playback session lifecycle and every piece of
// player UI; loaded lazily by player/index.js on the first play().
//
// Lifecycle of one title:
//   play() → overlay + keys layer + media.js activation → POST /playback/sessions (device profile,
//   quality/bitrate prefs) → engine.load (hls.js or Direct Play) → heartbeat (+ immediate on pause,
//   and on `seeking` with the target, confirmed once the seek settles) → close(): DELETE
//   ?positionSeconds= (also on quit via media.js flush).
// Robustness: hls.js errors go through recovery.js (recover / startLoad / lower rung / reload / new
// session / fail). A gone session goes by its reason (recovery.js goneAction; a 410 on a segment is
// asked about with a progress report, whose 410 names it): an expired, deleted or unknown (404) one is
// recreated at the current position without leaving the player; a changed file (source_changed)
// stops playback and offers to restart at the same point; a session stopped elsewhere (revoked, admin)
// offers to resume; a disabled media server says so; a server shutting down is waited for calmly. A
// busy server (503 capacity, 429 too_many_attempts) is retried calmly with backoff; a version this
// device can't play (422) shows the server's reason; an image subtitle the server can't burn in (422
// subtitle_burnin_unavailable at create, PATCH or on a segment) is turned off with a toast.
// Play intent (intent-model.js): every recovery that re-attaches or reloads the media leaves the
// element paused; the viewer's last play / pause is kept apart from that, and playback resumes as soon
// as the media is ready when the viewer had been playing (the player hands the element one play then).
// Profile access (core/access.js): when the profile's token ends (restrictions or PIN changed:
// session.ended {revoked} comes just before auth.revoked {profile}), playback holds while main.js
// renews access (silently, or through the PIN pad above the player) and then continues at the same
// position on a new session; no session is created while access is pending. When session.ended never
// came (it can be lost: the first revocation after a server start, an event-stream reconnect, a collapsed burst
// of events), the reload's first 410 `revoked` is the access change's own and recreates silently
// (recovery.js goneAfterAccess).
// Other devices (resume-point.js): a DELETE writes the position only when the
// playhead moved since the last stored report (session.js), and a device that is not watching releases its
// session without one — paused while another device takes over, paused for 20 min (10 hidden), or found
// moved on when the window comes back — keeping its frame. Play, the ended card and a lapsed lease ask what
// the server stored and offer the newer position ("Resume from 50:00").
// The viewer's audio / subtitle choice carries to the next title (track-carry.js): in the
// create when the next title has one version, else switched after it. A single-variant video on a slow
// link gets one bitrate cap (stall-model.js); Picture-in-Picture caps Auto at the window's size.
// Those rules are decided in controller-model.js (DOM-free, unit-tested: the takeover, the stopped and offer cards, the
// stall cap, the carried create); this file reads its state for them and carries out what they say.
//
// DOM inside #layer-player:
//   .player-stage (tabindex=-1, the keys.js layer element) → <video>, .player-subs, .player (chrome)
//   .player-popovers (sibling: panels stay interactive while the stage is inert beneath them)

import { render, nothing } from '../core/render.js';
import { api, isAbortError } from '../core/api.js';
import { store, userState } from '../core/store.js';
import { shell } from '../core/shell.js';
import { session as appSession } from '../core/session.js';
import { keys, PRIORITY } from '../core/keys.js';
import { media } from '../core/media.js';
import { focusElement } from '../core/focus.js';
import { artUrl, artSources, pickArtwork } from '../core/images.js';
import { formatClock, formatWait, languageName } from '../core/format.js';
import { toast, toastError } from '../components/toast.js';
import { loadHls } from './hls-loader.js';
import { getDeviceProfile, withoutDirectPlay, refreshOutputChannels } from './device-profile.js';
import { createSessionClient, createBody, needsReload, startPositionFor, createSeekReports, afterRelease, answerTime, leaseOf, MIN_RESUME_SECONDS, MOVED_SECONDS } from './session.js';
import { VideoEngine, bufferedAhead, bufferedEnd } from './engine.js';
import {
  createRecoveryPolicy, classifyCreateError, busyRetryDelay, goneAfterAccess, noteSessionAnswer, noteServerFeatures, createAccessWindow, burnInText, signedOutKnown,
  accessRecreateWait,
} from './recovery.js';
import { createIdleRelease, WAKE_HIDDEN_MS } from './resume-point.js';
import { describeAudio, describeSubtitle, matchSubtitle, matchOnSession } from './track-carry.js';
import { createStallModel, createGrowthMeter, linkBound } from './stall-model.js';
import { linkMemory } from './link-memory.js';
import {
  deviceChoice, userStateAction, releasePlan, stoppedCard, releasedPlay, offerCard, stallExcused, linkThroughput, stallStep, carrying, carriedCreate,
} from './controller-model.js';
import { busyCardDue } from './capacity-model.js';
import { createAssRenderer } from './ass-renderer.js';
import {
  STATUS, createBusyStatus, spoken, canBridge, switchDue, probeDelayMs, busyLine, waitEndedBy, WAIT_ACTIONS_MS, RECONNECT_GIVE_UP_MS, PREPARING_CARD_MS,
  waitFrom, playingEndsWait, preparingDue, busyWaitActions, waitArrowToBack, waitArrowToTry,
} from './status-model.js';
import { shouldResume, pauseKind } from './intent-model.js';
import { playability } from '../core/playability.js';
import { access, endFacts } from '../core/access.js';
import { isTv } from '../core/ui-prefs.js';
import { createScrub, QUIET_COMMIT_MS } from './scrub.js';
import { playerAction } from './keymap.js';
import { SubtitleOverlay } from './subtitles.js';
import { normalizeManifest, preloadSheet, tileAt, sheetBytes, focusSheet, clearSheets, manifestRetryMs, trickplayChange, sheetGroup, forgetFailedSheets } from './trickplay.js';
import { skipIntroTarget, endOverlay, upNextStart, createAutoplayGate, createCountdown } from './up-next.js';
import { statsRows, createRequestRow } from './stats.js';
import { variantForQuality, qualityForVariant, variantLabel, sourceAspect, withLevelWidths } from './quality.js';
import { playerTemplate, titlesFor } from './ui/chrome.js';
import { openTracksPanel, openQualityPanel, openSpeedPanel, SPEEDS } from './ui/panels.js';
import { closePlayerPopover } from './ui/popover.js';

const MEDIA_BUSY_MS = 15_000; // how long a pause after a load / recovery the player started counts as the media's
const HIDE_AFTER_MS = 3000;
const HUD_MS = 1100;
const BUFFERING_DELAY_MS = 220;
const TV_TAP_GRACE_MS = 400;
const GONE_CODES = new Set(['session_expired', 'source_changed', 'not_found']);
const OTHER_SESSION = /^[A-Za-z0-9_-]{8,128}$/;
// session.ended {revoked} is also how a restriction/PIN change ends the session, with auth.revoked
// {profile} right behind it: the "stopped from another device" card waits this long for that. A PIN profile's `access` end on
// a server that does not say whether the token went (`tokenRevoked` absent) waits as long for it before its recreate.
const REVOKED_GRACE_MS = 1000;
// A PIN profile's `access` end whose token the server says it revoked (`tokenRevoked: true`):
// its auth.revoked and then the PIN pad are certain, a create before them a certain 401. Held for them this long at most —
// past it (an auth.revoked lost with a cut event stream) the player starts the auth flow itself (access.require), never a
// create known to meet a 401.
const ACCESS_AUTH_WAIT_MS = 5000;
// A silent access refresh takes well under a second; past this, say so (Resume / Back).
const HELD_NOTICE_MS = 10_000;
// A 410 recreate whose old session turns out (SSE, arriving later) to have been stopped on purpose.
const REPLACED_WINDOW_MS = 10_000;
/** The servers (by address) whose GET /server is being asked for its features right now (one ask at a time each). */
const featuresAsked = new Set();
// How often the resume guard looks at a paused element the viewer wants playing (events cover most cases).
const RESUME_WATCH_MS = 1000;
// A server shutting down (410 shutdown): new-session attempts that fail while it is busy or away, then the card.
const RECONNECT_ATTEMPTS = 8;
// Switching titles: the new session waits this long at most for the old one's DELETE (a slow server must not hold it).
const RELEASE_WAIT_MS = 1500;
// A gone trickplay sheet (404: the set was replaced) re-reads the manifest at most this often.
const TRICKPLAY_REREAD_MS = 20_000;
// Segments the server answers busy (503: e.g. no cluster node free) or unreachable are asked again by hls.js
// (recovery.js createRetryRule); while the picture waits for them the player says why (status-model.js busyLine).
// A wait this long gets a calm line even before the server has said why (its first busy answer takes ~20 s).
const LONG_WAIT_MS = 8000;
/** `no_encoder` on every rung mid-session: the first re-create after this many seconds (doubling to
 *  30 s), and the card after this long without a fragment. */
const NO_ENCODER_RETRY_S = 5;
const NO_ENCODER_GIVE_UP_MS = 600_000;
// A main segment the server holds this long without a first byte (its busy hold, a segment it prepares) explains the
// picture's wait: the slow-link meter does not count it (a slow link's first byte comes at once).
const SERVER_HOLD_MS = 4000;
// What the server stored for the title is read before resuming at most this long (a slow server must not hold Play).
const STATE_READ_MS = 3000;

const root = document.documentElement;
const keyboardModality = () => root.dataset.input === 'keyboard' || isTv();
const clamp = (value, min, max) => Math.min(max, Math.max(min, value));

function initialState() {
  return {
    open: false,
    phase: 'idle', // idle | loading | playing | error
    item: null,
    session: null,
    firstFrame: false,
    paused: true,
    buffering: false,
    ended: false,
    controls: true,
    popover: null, // 'tracks' | 'quality' | 'speed'
    pointerOverChrome: false,
    dragging: false,
    duration: 0,
    volume: 1,
    muted: false,
    rate: 1,
    quality: { auto: true, locked: null, lockedLabel: null, playing: null, requested: null, cap: null, asked: null },
    levels: [], // the master's rungs as hls.js parsed them: [{ variantId, width, height, … }]
    removedRungs: [], // variant ids a `no_encoder` answer took out of this session's ladder (engine 'noEncoder')
    audioIndex: null,
    subtitle: null,
    lastSubtitle: null, // what the last subtitle was (track-carry.js describeSubtitle): the C key brings its language back
    stats: false,
    statsRows: [],
    fullscreen: root.hasAttribute('data-fullscreen'),
    pip: false,
    pipSupported: Boolean(document.pictureInPictureEnabled),
    skipIntro: null,
    endOverlay: 'none',
    upNextDismissed: false,
    countdown: null, // { remaining, fraction }
    stillWatching: false,
    message: null, // { kind, icon, title, text, actions, sessions }
    hud: null,
    pulse: null,
    trickplay: null,
    autoplayNext: true,
    loadingText: null, // status-model.js { title, text } under the ring (or a plain string)
    waitActions: null, // { onTry }: "Try now · Back" under a long visible wait for the server
    announce: null, // { id, text }: said once through the HUD's live region (the busy line is visual only)
  };
}

function el(tag, className) {
  const element = document.createElement(tag);
  if (className) element.className = className;
  return element;
}

/** Shell prefs → subtitle overlay appearance (Settings: profile.subtitleSize / subtitleBackground). */
function subtitleAppearance(prefs) {
  const profile = prefs?.profile ?? {};
  return { size: profile.subtitleSize, background: profile.subtitleBackground };
}

class Player {
  s = initialState();
  gen = 0;

  #layer;
  #video;
  #stage;
  #ui;
  #popovers;
  #engine;
  #subtitles;
  #client = createSessionClient({ api });
  #recovery = createRecoveryPolicy();
  #gate = createAutoplayGate();
  #scrub = createScrub();
  #media;
  #keysLayer = null;
  #reporter = null;
  #seekReports = createSeekReports({ report: () => this.#reporter?.report() });
  #abort = null;
  #request = null;
  #recreating = null;
  #recreateLog = [];
  #queued = false;
  #raf = 0;
  #refs = {};
  #paintedSecond = -1;
  #knownPosition = 0;
  #settleTarget = null;
  #countdown = null;
  #countdownLast = 0;
  #timers = new Map();
  #hudId = 0;
  #pulseId = 0;
  #focusRequest = null;
  #serverPrefs = null;
  #enteredFullscreen = false;
  #volumeSave = null;
  #mediaPositionAt = 0;
  #pointer = { x: -1, y: -1 };
  #statsTimer = null;
  #panel = null;
  #currentItemId = null;
  #held = null; // { pin, resume } while the profile's access is renewed (core/access.js)
  #defaultVersionId = null; // the version the server picked for this title's first (versionId: null) session
  #trickplayReadAt = -Infinity; // performance.now() of the last manifest read (a gone sheet re-reads it at most every 20 s)
  #trickplayRead = 0; // the latest manifest read (an older answer is dropped)
  #replaced = null; // { sessionId, at }: the session a 410 recreate replaced
  #endedReason = null; // why the 'ended' card shows (revoked / admin / source_changed / server_disabled)
  #intent = 'play'; // the viewer's last wish, apart from what the element is doing (intent-model.js)
  #mediaBusyUntil = 0; // a load / recovery the player started is in flight until then: its pause is the media's
  #playPending = false; // a play() of the resume guard is on its way
  #playAttemptAt = -Infinity;
  #resumeWatch = null;
  #burnInOff = false; // a 422 on a burned-in subtitle is being turned off (once per occurrence)
  #reconnecting = false; // the server is shutting down / restarting: a new session is being waited for (frame held)
  #bridging = null; // { status }: the server went away and the buffer plays on meanwhile (status-model.js)
  #pending = null; // { session, gen }: the replacement session, loaded once the bridged buffer is low
  #busyRun = null; // performance.now() of the first 503 answer of the current run (reset when a fragment buffers)
  #preparingRun = null; // performance.now() of the first `preparing` answer of the current wait (reset likewise)
  // performance.now() since which the picture waits (s.buffering), for the 10-min preparing card: it counts from when the
  // picture started waiting, not from a prefetch answered `preparing` while the buffer still played.
  #pictureWaitAt = null;
  // `no_encoder` on every rung: { since, attempts } of the automatic re-creates while encoding is offline.
  #noEncoderRun = null;
  #busy = null; // { kind, at }: the last segment answer from a busy or unreachable server (recovery.js 'busy')
  #busyText = null; // the line #showBusy put up (cleared when segments flow again)
  // The picture's wait outlives the element's 'playing' until the picture flows
  // (status-model.js playingEndsWait). performance.now() of the last main fragment buffered, and of when the element began
  // waiting ('waiting' / 'seeking'; null while it plays); { at } — the playhead when the element first said it played while
  // the picture's wait stayed open (the ring and the line kept; released once the playhead moves, #releasePictureHold).
  #mainBufferedAt = null;
  #waitingSince = null;
  #pictureHold = null;
  // The time the current preparing run's countdown promised (status-model.js preparingDue), reset with the run.
  #preparingDue = null;
  // The link's wait (stall-model.js linkBound, the slow-link line): 'lower' | 'slow' | null, as #showBusy last read it.
  #linkLine = null;
  #access = createAccessWindow(); // a "revoked" end just after renewed access is the access change's (recovery.js)
  #released = null; // { reason, position }: the session was let go while paused (takeover, idle, wake, lapse); frame kept
  #lastSave = null; // { positionSeconds, at }: the last position the server stored from this title's sessions
  // { positionSeconds, at, until, stored }: this title's reports the server took — `at` its stamp (the server's clock), `until`
  // the next report's, `stored` the mirror's verdict (session.js: true / false / null undecided). An echo is this device's
  // own only at one of them the server can have written, written between its stamp and the next (#ownCandidates).
  #taken = [];
  // This title's session ids (the live one and every one it ended or replaced): a write whose `writer` is one of them is
  // this device's own, any other `writer` another device's (an older server sends no `writer`; the rules above stand then).
  #ownSessions = new Set();
  #titleStartedAt = 0; // Date.now() when this title started (writes before it are not "newer")
  // The server's clock − this device's (ms), a lower bound read from the last create's answer (its expiresAt − the lease,
  // taken before that answer arrived). Every "is that write newer?" stamp is on the server's clock: its lastPlayedAt is
  // (compared with this device's clock, a server 2 s behind would make another device's newer progress look older).
  #clockOffset = 0;
  // The last session start's timing (Playback info's "Session start" row): its time here, the proxy's part, the
  // server's part and the server's own entries (`create;dur=`).
  #createRequest = null;
  // A change asked while the session is being replaced: never sent to the old session; it goes into the
  // replacement's create when that is still to be sent, else to the replacement as a PATCH once it is adopted.
  #heldChange = null;
  #idle = createIdleRelease();
  #hiddenAt = null;
  #resumeBusy = false;
  #carry = { audio: null, subtitle: null }; // the viewer's track choice, carried along Up Next / autoplay / N
  #carryPending = null; // { playingLanguage }: match the carried choice on the session once it is created
  #stall = createStallModel({ now: () => performance.now() });
  #growth = createGrowthMeter({ now: () => performance.now() });
  #stallSlow = false; // a single-variant video on a link measured slower than it
  #stallAsked = false; // the cap was asked for (once per title)
  #stallAskTally = null; // the waits' tally when it was asked (the debug view's)
  #stallDisarmed = false; // the viewer lifted it or chose Original: never again for this title
  #seekAt = -Infinity;
  #pipCap = null; // { win, apply }: the Picture-in-Picture window whose size caps Auto

  constructor() {
    this.#layer = document.getElementById('layer-player');
    this.#video = document.getElementById('video') ?? el('video');
    this.#stage = el('div', 'player-stage');
    this.#stage.tabIndex = -1;
    // A focus lost inside the player (an element of it removed: a wait's row, a Skip pill, Up Next) comes back to the stage —
    // OK pauses there — never to the nearest zone, a Back (focus.js recoverFocus).
    this.#stage.dataset.focusRecover = '';
    this.#stage.setAttribute('role', 'region');
    this.#stage.setAttribute('aria-label', 'Video player');
    const subs = el('div');
    this.#ui = el('div', 'player');
    this.#popovers = el('div', 'player-popovers');
    this.#video.classList.add('player-video');
    this.#video.playsInline = true;
    this.#video.disablePictureInPicture = !this.s.pipSupported;
    this.#stage.append(this.#video, subs, this.#ui);
    this.#layer.append(this.#stage, this.#popovers);
    // A profile switch mints the other profile's token, which ends this session on the server: the position is saved first,
    // under this profile's token (core/session.js beforeSwitch).
    appSession.beforeSwitch?.(() => (this.s.open && this.#reporter && !this.#reporter.ended ? this.#reporter.save() : null));

    // The link's last reading per Snacks server (link-memory.js): Auto's first rung on a link known to be slow.
    const server = () => appSession.current?.server?.url ?? null;
    this.#engine = new VideoEngine(this.#video, {
      loadHls,
      link: { recall: () => linkMemory.recall(server()), note: (reading) => linkMemory.note(server(), reading) },
    });
    this.#subtitles = new SubtitleOverlay(subs);
    this.h = this.#handlers();

    this.#media = media.register({
      kind: 'video',
      play: () => this.#resume(),
      pause: () => this.#pauseByViewer(),
      toggle: () => this.#togglePlay({ pulse: true }),
      stop: () => this.close(),
      seekBy: (seconds) => this.#seekBy(seconds, { hud: true }),
      seekTo: (seconds) => this.#seekTo(seconds),
      next: () => this.playNext({ auto: false }),
      flush: () => this.flush(),
    });

    this.#bindVideo();
    this.#bindEngine();
    this.#bindPointer();
    this.#layer.addEventListener('keyup', (event) => this.#onKeyUp(event), true);
    store.on('session.ended', (data) => this.#onSessionEnded(data));
    // Another device's progress on the playing title (a paused takeover; the ended card's resume point).
    userState.subscribe((ids) => this.#onUserState(ids));
    document.addEventListener('visibilitychange', () => this.#onVisibility());
    // The media server was switched off: every session is gone; say so instead of failing segment by segment.
    store.on('server.disabled', () => this.#sessionEnded('server_disabled'));
    // Profile access (main.js decides: PIN pad, silent refresh, or sign-in, which closes via media.js).
    access.on('hold', ({ pin }) => this.#onAccessHold(pin));
    access.on('restore', () => this.#onAccessRestored());
    access.on('drop', () => {
      if (this.s.open) this.close();
    });
    shell.on('fullscreen', (event) => {
      this.s.fullscreen = Boolean(event.value);
      if (!this.s.fullscreen) this.#enteredFullscreen = false;
      this.#invalidate();
    });
    shell.prefs.subscribe((prefs) => this.#subtitles.setAppearance(subtitleAppearance(prefs)));
  }

  // ==== Public API ================================================================================

  get isOpen() {
    return this.s.open;
  }

  /** Starts (or switches to) a title. target: { itemId, versionId?, startPositionSeconds? }. */
  async play(target = {}, item = null) {
    const itemId = Number(target?.itemId ?? item?.id);
    if (!Number.isInteger(itemId) || itemId <= 0) return null;
    const start = Number(target?.startPositionSeconds);
    const request = {
      itemId,
      versionId: Number.isInteger(target?.versionId) ? target.versionId : null,
      startPositionSeconds: target?.startPositionSeconds !== null && target?.startPositionSeconds !== undefined && Number.isFinite(start) ? Math.max(0, start) : null,
    };
    let released = null;
    this.#carry = { audio: null, subtitle: null }; // a title chosen in the app starts with the profile's preferences
    if (this.s.open) {
      this.#gate.recordInteraction();
      released = this.#endTitle();
      if (this.s.pip) await document.exitPictureInPicture?.().catch(() => {});
    } else {
      this.#show();
    }
    this.#startTitle(request, item && item.id === itemId ? item : null, released);
    return { itemId };
  }

  /** Closes the player: final position + DELETE (awaited), focus back to where play started. */
  async close() {
    if (!this.s.open) return;
    const position = this.#position();
    const session = this.s.session;
    const released = this.#released; // let go of without a position: what the server has stands
    const ending = this.#endTitle();
    this.#hide();
    if (session && !released) this.#patchLocalPosition(session, position);
    clearSheets(); // ≈ 23 MB per decoded sheet: nothing keeps them once the player is closed
    await ending;
  }

  /** Quit-time flush (media.js → shell flush-request): same as close, bounded by the shell. */
  flush() {
    return this.close();
  }

  /**
   * Plays the session's next episode (N, Up Next, autoplay). The viewer's track choice goes with it (track-carry.js:
   * the next title's tracks, read while Up Next shows, or now within the release wait), and closing the player later
   * returns to the episode watched, not the one launched.
   */
  playNext({ auto = false } = {}) {
    const next = this.s.session?.next;
    if (!next || !this.s.open) return;
    if (!auto) this.#gate.recordInteraction();
    const session = this.s.session;
    const position = this.#position();
    const playingLanguage = session.audioTracks?.find((track) => track.index === this.s.audioIndex)?.language ?? null;
    const wasReleased = this.#released;
    const released = this.#endTitle();
    if (!wasReleased) this.#patchLocalPosition(session, position);
    this.#returnTo(next.id);
    const detail = carrying(this.#carry) ? this.#nextDetail(next.id) : null;
    this.#startTitle({ itemId: next.id, versionId: null, startPositionSeconds: null }, next, released, { detail, playingLanguage });
  }

  /**
   * Where focus returns when the player closes: the title playing now, in the row the player was opened from, then its
   * item key (an episode row), then the opener (keys.js handle.update; a row in another season falls back to it).
   */
  #returnTo(itemId) {
    const layer = this.#keysLayer;
    const opener = layer?.opener;
    if (!layer || !opener || !Number.isInteger(itemId)) return;
    const key = typeof opener.focusKey === 'string' ? opener.focusKey : null;
    const colon = key ? key.lastIndexOf(':') : -1;
    const row = colon > 0 && !key.startsWith('player:') ? key.slice(0, colon) : null;
    layer.update({ returnCandidates: [row ? `${row}:${itemId}` : null, `item-${itemId}`, key] });
  }

  /** The next title's detail (its versions' tracks), read once: cached while Up Next shows (#prefetchNext). */
  #nextDetail(itemId) {
    const resource = store.item(itemId);
    const cached = resource.peek();
    if (cached?.versions) return Promise.resolve(cached);
    return resource.load().catch(() => null);
  }

  #prefetchNext(next) {
    if (!next?.id || !carrying(this.#carry)) return;
    void this.#nextDetail(next.id);
  }

  // ==== Overlay lifecycle =========================================================================

  #show() {
    const prefs = shell.prefs.get();
    this.s = initialState();
    this.s.open = true;
    this.#video.volume = clamp(Number(prefs.device?.volume ?? 1), 0, 1);
    this.#video.muted = Boolean(prefs.device?.muted);
    this.#video.playbackRate = 1;
    this.s.volume = this.#video.volume;
    this.s.muted = this.#video.muted;
    this.#subtitles.setAppearance(subtitleAppearance(prefs));
    this.#gate.recordInteraction();
    this.#abort = new AbortController();

    this.#layer.hidden = false;
    this.#layer.removeAttribute('data-closing');
    this.#layer.removeAttribute('data-pip');
    root.toggleAttribute('data-player-open', true);
    this.#pushKeysLayer();
    this.#media.activate(); // pauses music (one active engine)
    this.#stage.focus({ preventScroll: true });
    this.#render();
    this.#startFrameLoop();
    clearInterval(this.#resumeWatch);
    this.#resumeWatch = setInterval(() => {
      this.#ensurePlaying();
      this.#stallTick();
    }, RESUME_WATCH_MS);
    // Once the overlay is opaque, stop painting the app underneath.
    this.#timer('cover', () => {
      if (this.s.open && !this.s.pip) root.toggleAttribute('data-player-covering', true);
    }, 320);
  }

  #pushKeysLayer() {
    this.#keysLayer?.pop({ restoreFocus: false });
    this.#keysLayer = keys.pushLayer({
      name: 'player',
      priority: PRIORITY.PLAYER,
      element: this.#stage,
      onKey: (event, info) => this.#onKey(event, info),
      onBack: () => this.#onBack(),
      onBackInFullscreen: () => {
        if (this.#scrub.active) {
          this.#cancelScrub();
          return true;
        }
        return false; // keys.js then only leaves fullscreen: Back in fullscreen never closes the player
      },
    });
  }

  #hide() {
    const s = this.s;
    s.open = false;
    this.#abort?.abort();
    this.#clearAss();
    this.#clearTimers();
    cancelAnimationFrame(this.#raf);
    this.#raf = 0;
    clearInterval(this.#statsTimer);
    clearInterval(this.#resumeWatch);
    this.#resumeWatch = null;
    closePlayerPopover();
    this.#uncapPip();
    if (document.pictureInPictureElement) document.exitPictureInPicture().catch(() => {});
    if (this.#enteredFullscreen && s.fullscreen) shell.setFullscreen(false).catch(() => {});
    this.#enteredFullscreen = false;
    root.removeAttribute('data-player-covering');
    root.removeAttribute('data-player-open');
    root.removeAttribute('data-player-controls');
    this.#keysLayer?.pop(); // restores focus to the control that started playback
    this.#keysLayer = null;
    this.#media.setPlaybackState('none');
    this.#media.deactivate();
    this.#releaseArtwork();
    this.#layer.toggleAttribute('data-closing', true);
    setTimeout(() => {
      if (this.s.open) return;
      this.#layer.hidden = true;
      this.#layer.removeAttribute('data-closing');
      render(nothing, this.#ui);
    }, 200);
  }

  // ==== Titles and sessions =======================================================================

  /**
   * `released`: the previous title's DELETE (#endTitle) when switching titles. The new session is asked for once it
   * settles (≤ RELEASE_WAIT_MS): the stream the viewer leaves must not count against the account's limit (otherwise Up
   * Next at the limit answers 429 stream_limit, the new create having overtaken the old session's DELETE).
   */
  #startTitle(request, item, released = null, { detail = null, playingLanguage = null } = {}) {
    const gen = ++this.gen;
    const s = this.s;
    Object.assign(s, {
      phase: 'loading',
      item: item ?? null,
      session: null,
      firstFrame: false,
      paused: true,
      buffering: false,
      ended: false,
      controls: true,
      duration: Number(item?.durationSeconds) || 0,
      quality: { auto: true, locked: null, lockedLabel: null, playing: null, requested: null, cap: null, asked: null },
      levels: [],
      removedRungs: [],
      audioIndex: null,
      subtitle: null,
      skipIntro: null,
      endOverlay: 'none',
      upNextDismissed: false,
      countdown: null,
      stillWatching: false,
      message: null,
      trickplay: null,
      loadingText: null,
      waitActions: null,
      announce: null,
    });
    if (this.#currentItemId !== request.itemId) clearSheets(); // another title's thumbnails are never shown again soon
    this.#currentItemId = request.itemId;
    this.#request = request;
    this.#intent = 'play'; // a title starts playing (autoplay); the viewer's pause changes that
    this.#burnInOff = false;
    this.#defaultVersionId = null;
    this.#noDirectPlay = false;
    this.#busyAttempts = 0;
    this.#recovery.reset();
    this.#recreateLog = [];
    this.#steps = [];
    this.#answers = [];
    this.#access.close();
    this.#released = null;
    this.#lastSave = null;
    this.#taken = [];
    this.#ownSessions = new Set();
    this.#titleStartedAt = Date.now();
    this.#idle.reset();
    this.#carryPending = null;
    this.#stall.reset();
    this.#growth.reset();
    this.#stallSlow = false;
    this.#stallAsked = false;
    this.#stallAskTally = null;
    this.#stallDisarmed = false;
    this.#knownPosition = request.startPositionSeconds ?? 0;
    this.#paintedSecond = -1;
    this.#invalidate();
    this.#stage.focus({ preventScroll: true });
    if (!item) this.#loadItem(request.itemId);
    this.#loadServerPrefs();
    if (!released && !detail) {
      this.#create(request, gen);
      return;
    }
    // The next title's tracks are read within the same wait as the old session's DELETE (never longer).
    const tracks = detail ? Promise.race([detail, new Promise((resolve) => setTimeout(() => resolve(null), RELEASE_WAIT_MS))]) : null;
    Promise.all([afterRelease(released, { waitMs: RELEASE_WAIT_MS }), tracks]).then(([, read]) => {
      if (gen !== this.gen) return;
      const carried = detail ? this.#carried(request, read, playingLanguage) : request;
      this.#request = carried;
      this.#create(carried, gen);
    });
  }

  /**
   * The viewer's carried track choice in the create (track-carry.js): with one version, its matched audio index and
   * subtitle id go into the POST, so the server picks the method once; otherwise they are matched on the session after
   * the create (#adopt).
   */
  #carried(request, detail, playingLanguage) {
    const created = carriedCreate({ request, carry: this.#carry, detail, playingLanguage, readLanguage: this.#readLanguage(), autoForced: this.#autoForced() });
    if (created.pending) this.#carryPending = created.pending;
    return created.request;
  }

  /** Tears the current title down: DELETE (returned promise), engine, timers. The overlay stays. */
  #endTitle() {
    const position = this.#position();
    this.gen += 1;
    this.#clearTimers(['cover']);
    this.#countdown = null;
    this.#cancelScrub();
    closePlayerPopover();
    const reporter = this.#reporter;
    this.#reporter = null;
    this.#seekReports.cancel();
    // Stop every media load of this session first, then release it (DELETE with the position).
    this.#engine.destroy();
    this.#subtitles.clear();
    this.#clearAss();
    const ending = reporter ? reporter.end(position) : Promise.resolve(false);
    this.#recreating = null;
    this.#held = null;
    this.#reconnecting = false;
    this.#bridging = null;
    this.#pending = null;
    this.#busy = null;
    this.#busyText = null;
    this.#busyRun = null;
    this.#preparingRun = null;
    this.#preparingDue = null;
    this.#pictureWaitAt = null;
    this.#noEncoderRun = null;
    this.#mainBufferedAt = null;
    this.#waitingSince = null;
    this.#pictureHold = null;
    this.#linkLine = null;
    this.#cancelTimer('preparing');
    this.#replaced = null;
    this.#qualityNext = null;
    this.#heldChange = null;
    this.#released = null;
    this.#resumeBusy = false;
    this.s.session = null;
    return ending;
  }

  /**
   * POST /playback/sessions for `request`. options: { recreate, noDirectPlay, attempt, merged, reconnect, away } — the
   * last two belong to a wait for the server (#reconnect) and travel on to #createFailed, which keeps waiting while the
   * server is away or busy (dropped here, a restart that took longer than one attempt would show the error card at
   * once).
   */
  async #create(request, gen, { recreate = false, noDirectPlay = false, attempt = 0, merged = false, reconnect = 0, away = false, access: afterAccess = false } = {}) {
    this.#askServerFeatures();
    let profile;
    try {
      profile = await getDeviceProfile({ preferSdr: shell.prefs.get().device?.dynamicRange === 'sdr' });
    } catch {
      profile = { directPlay: { containers: [], videoCodecs: [], audioCodecs: [] }, mse: { videoCodecs: [{ codec: 'h264', maxLevel: 41 }], audioCodecs: ['aac'] }, hdr: [], maxWidth: 1920, maxHeight: 1080, maxAudioChannels: 2, audioTrackSwitching: false };
    }
    if (noDirectPlay) profile = withoutDirectPlay(profile);
    if (gen !== this.gen) return;
    // The profile's access is being renewed (PIN pad, token refresh): a create would only meet a 401.
    if (access.pending) {
      this.#hold({ pin: access.pending.pin, resume: () => this.#create(request, ++this.gen, { recreate, noDirectPlay, attempt, merged, reconnect, away, access: true }) });
      return;
    }
    const prefs = shell.prefs.get().profile ?? {};
    const body = createBody({
      ...request,
      quality: request.quality ?? prefs.quality ?? 'auto',
      // A replacement session of this title keeps the slow-link cap the player asked for (stall-model.js), unless lifted.
      maxBitrate: (recreate && Number(this.s.quality.cap) > 0 ? this.s.quality.cap : null) ?? prefs.maxBitrate ?? null,
      profile,
    });

    // Not tied to the close-abort signal: an aborted create still allocates a server session
    // we would never learn about. acquire() releases it if we've moved on by the time it lands.
    let session;
    try {
      session = await this.#client.acquire(body, { wanted: () => gen === this.gen });
    } catch (error) {
      if (gen !== this.gen || isAbortError(error)) return;
      // A replaced file may no longer have the old version: retry once on the default version. The server answers an
      // unknown version 404 not_found (the server's PlaybackSessionService.cs; older servers 400).
      if (recreate && (error?.code === 'not_found' || error?.code === 'bad_request') && request.versionId !== null && attempt === 0) {
        // Awaited: the session is still being replaced while the retry is on its way (otherwise a change made meanwhile
        // would be PATCHed to the old session, whose 404 would make a second replacement).
        return this.#create({ ...request, versionId: null }, gen, { recreate, noDirectPlay, attempt: 1, reconnect, away, access: afterAccess });
      }
      return this.#createFailed(error, request, gen, { recreate, noDirectPlay, merged, reconnect, away, access: afterAccess });
    }
    if (!session || gen !== this.gen) return; // closed or switched meanwhile (acquire released it)
    // The server's clock: its own `serverTime` when the answer has it (newer servers), else expiresAt less the lease it
    // names (`leaseSeconds`), else the API's default 60 s lease.
    const registered = answerTime(session, leaseOf(session));
    if (registered !== null) this.#clockOffset = registered - Date.now();
    this.#createRequest = createRequestRow(session.createTiming);
    noteSessionAnswer(session, appSession.current?.server?.url ?? null); // does it name access changes `access`? (recovery.js)
    if (session.sessionId) this.#ownSessions.add(session.sessionId);
    this.#busyAttempts = 0;
    if (!recreate && (request.versionId === null || request.soleVersion)) this.#defaultVersionId = session.versionId ?? null;
    // What the server was asked for: a height here means it capped the ladder (the Quality panel's
    // Auto and Original then go back to the server).
    this.s.quality = { ...this.s.quality, requested: body.quality };
    // A restart bridged with the buffer: the new session waits in the wings until the buffer runs low (status-model.js).
    if (this.#bridging && !switchDue({ bufferAhead: bufferedAhead(this.#video), seeking: this.#video.seeking })) {
      this.#awaitSwitch(session, gen);
      return;
    }
    // For a recreate request.startPositionSeconds is the current position; otherwise it is what the
    // user asked for (null = resume per user state, which gets a short pre-roll).
    await this.#adopt(session, gen, { recreate, position: recreate && this.#bridging ? this.#position() : request.startPositionSeconds });
  }

  /**
   * The replacement session is ready while the old one's buffer still plays: its progress reports keep it alive (lease
   * 60 s) and tell the server where the viewer is; it is loaded when the buffer is down to SWITCH_AHEAD_S (#maybeSwitch).
   */
  #awaitSwitch(session, gen) {
    this.#reporter?.stop();
    this.#reporter = this.#newReporter(session);
    this.#reporter.start();
    this.#pending = { session, gen };
    this.#clearWait();
    this.#maybeSwitch();
  }

  /** Loads the session waiting in the wings once the bridged buffer is low (timeupdate, waiting, seeking). */
  #maybeSwitch() {
    const pending = this.#pending;
    if (!pending) return;
    if (pending.gen !== this.gen || !this.s.open) {
      this.#pending = null;
      return;
    }
    if (!switchDue({ bufferAhead: bufferedAhead(this.#video), seeking: this.#video.seeking })) return;
    this.#pending = null;
    this.#adopt(pending.session, pending.gen, { recreate: true, position: this.#position() });
  }

  async #adopt(session, gen, { recreate, position }) {
    const s = this.s;
    const previous = s.session;
    s.session = session;
    // The link is measured again on the new session's file (the old one's halted seconds are not link time).
    this.#growth.reset();
    s.duration = Number(session.durationSeconds) || s.duration || 0;
    s.message = null;
    s.announce = null;
    s.loadingText = null;
    this.#reconnecting = false;
    this.#bridging = null;
    this.#pending = null;
    this.#clearWait();
    this.#busy = null;
    this.#busyText = null;
    this.#busyRun = null;
    this.#preparingRun = null;
    this.#preparingDue = null;
    this.#mainBufferedAt = null; // a new load: the picture's wait counts its own fragments only
    this.#pictureHold = null;
    this.#linkLine = null;
    this.#cancelTimer('preparing');
    s.removedRungs = []; // a new session's ladder is the server's again (engine 'noEncoder')
    s.phase = s.firstFrame ? 'playing' : 'loading';
    if (!recreate || s.audioIndex === null) {
      s.audioIndex = session.audioTracks?.find((track) => track.selected)?.index ?? session.audioTracks?.[0]?.index ?? null;
    }
    const wanted = recreate ? s.subtitle?.id ?? null : null;
    s.subtitle = (wanted && session.subtitleTracks?.find((track) => track.id === wanted))
      || session.subtitleTracks?.find((track) => track.selected) || null;
    // A carried track choice the create could not name (several versions): matched on this session's lists now — HLS
    // audio before the load (the engine picks the rendition), the rest switched once loaded (track-carry.js).
    const switches = !recreate && this.#carryPending ? this.#carryOnto(session) : null;

    let lock = null;
    if (session.method !== 'directPlay') {
      if (recreate && s.quality.asked) lock = variantForQuality(session.variants, s.quality.asked, this.#aspect(session));
      else if (recreate) lock = session.variants?.some((variant) => variant.id === s.quality.locked) ? s.quality.locked : null;
      else lock = variantForQuality(session.variants, shell.prefs.get().profile?.quality ?? 'auto', this.#aspect(session));
    }
    this.#setQualityState(lock);

    this.#reporter?.stop();
    this.#reporter = this.#newReporter(session);
    const start = startPositionFor(session, { recreate, position, requested: position });
    this.#settle(start);
    this.#invalidate();
    try {
      this.#markMediaBusy();
      await this.#engine.load(session, { startPosition: start, audioIndex: s.audioIndex, variantId: lock, autoplay: this.#intent === 'play' });
    } catch (error) {
      if (gen !== this.gen) return;
      console.error(error);
      if (recreate) this.#recreating = null; // the card's Try again makes the next one
      this.#fail({ title: "Couldn't start the video", text: 'The player failed to load. Try again.' });
      return;
    }
    if (gen !== this.gen) return;
    this.#reporter.start();
    this.#applySubtitle();
    if (recreate) {
      // The replacement plays: the session is no longer being replaced (#patch asks it from now on).
      if (this.#recreating) this.#recreating = null;
      this.#applyHeldChange();
    }
    if (switches?.audioIndex !== null && switches?.audioIndex !== undefined) this.#selectAudio(switches.audioIndex);
    if (switches?.subtitleId !== null && switches?.subtitleId !== undefined) this.#selectSubtitle(switches.subtitleId === 'off' ? null : switches.subtitleId);
    this.#preloadNext(session);
    if (recreate) this.#trickplayAfter(previous, session);
    this.#updateMediaMetadata();
    this.#invalidate();
  }

  /** The carried choice on a session created without it: HLS audio is set for the load; returns what to switch after. */
  #carryOnto(session) {
    const s = this.s;
    const { playingLanguage } = this.#carryPending;
    this.#carryPending = null;
    const match = matchOnSession(this.#carry, session, { playingLanguage, readLanguage: this.#readLanguage(), autoForced: this.#autoForced() });
    let audioIndex = null;
    if (match.audioIndex !== null) {
      const track = session.audioTracks?.find((candidate) => candidate.index === match.audioIndex);
      if (session.method !== 'directPlay' && track?.inPlaylist !== false) s.audioIndex = match.audioIndex;
      else audioIndex = match.audioIndex;
    }
    return { audioIndex, subtitleId: match.subtitleId };
  }

  /** A progress reporter for `session`: gone sessions, and what the server took (the stored resume point; a taken
   *  report also ends the renewed-access window, #access). */
  #newReporter(session) {
    return this.#client.reporter(session, {
      snapshot: () => this.#snapshot(),
      onGone: (reason, why, said) => this.#gone(reason, why, said),
      onOk: (payload, { saved, stored, sentAt, serverAt, exact, wroteAt }) => this.#reportTaken(payload, { saved, stored, exact, wroteAt }, sentAt, serverAt),
    });
  }

  /**
   * A report the server took. A stored one is stamped on the server's clock, with when the server took it (`serverAt`:
   * its lease renewal, just before the write): another device's write after it is the newer one, whatever this device's
   * clock says. Without it, when the report left (`sentAt`, moved onto the server's clock by the offset): the server
   * wrote it after that and before the answer, so a write in between may be the newer one — counted as older, a lapsed
   * lease would resume this device's stale playhead over it (resume-point.js).
   */
  #reportTaken(payload, { saved, stored = saved ? true : null, exact = false, wroteAt = null }, sentAt = Date.now(), serverAt = null) {
    this.#access.ok(); // the session lives on renewed access: a later "revoked" is someone else's again
    const at = Number.isFinite(serverAt) ? serverAt : sentAt + this.#clockOffset;
    // Reports leave one at a time, each after the one before was answered: the one before was written (if at all) before this
    // one's stamp (so a later write at its place is someone else's).
    const before = this.#taken.at(-1);
    if (before && before.until === null) before.until = at;
    // `exact`: the answer said whether it wrote and with which lastPlayedAt (newer servers say so).
    this.#taken.push({ positionSeconds: payload.positionSeconds, at, until: null, stored, exact, wroteAt });
    if (this.#taken.length > 16) this.#taken.shift();
    if (saved) this.#ownWrite(payload.positionSeconds, Number.isFinite(wroteAt) ? wroteAt : at);
    // The server announces its write before it answers: the echo may be in already.
    const itemId = this.s.session?.itemId;
    if (Number.isInteger(itemId)) this.#noteOwnEcho(itemId);
  }

  /** This device's write, known: the last one stamps the resume rules (resume-point.js `saved`). */
  #ownWrite(positionSeconds, at) {
    if (!this.#lastSave || at >= this.#lastSave.at) this.#lastSave = { positionSeconds, at };
  }

  /**
   * The reports whose write a stored state written at `at` (its lastPlayedAt, the server's clock) can be: one the mirror of
   * the server's save rule does not rule out (not due, unchanged since the session's last write, under 10 s), and written
   * between its stamp and the next report's — the server writes a report before answering it, and the next one leaves
   * after that answer. Data integrity first: a write at a place this device only reported, or at one it stored
   * but has left since (a later report), is another device's.
   */
  #ownCandidates(at) {
    return this.#taken.filter((report) => {
      if (report.stored === false) return false;
      // The server said it wrote this one, and when (`exact`): exactly that stamp, nothing else.
      if (report.exact && Number.isFinite(report.wroteAt)) return Math.abs(at - report.wroteAt) <= 1;
      return at >= report.at - 1 && (report.until === null || at <= report.until + 1);
    });
  }

  /** The writing session of the stored state `stored` of `itemId`, when the server named it (`writer`): 'own' | 'other' | null. */
  #writerOf(itemId, stored) {
    const writer = userState.writerOf?.(itemId);
    if (!writer?.sessionId || !stored || writer.lastPlayedAt !== (stored.lastPlayedAt ?? null)) return null;
    return this.#ownSessions.has(writer.sessionId) ? 'own' : 'other';
  }

  /**
   * The server announces every write it makes (userState.changed). One at the exact position of a report the server can
   * have written (#ownCandidates), written in that report's window, is this device's own: the server's word for what the
   * mirror of its save rule cannot tell (an interval within STAMP_SLACK_MS of the server's 2 s), stamped with the write's
   * own `lastPlayedAt` (an own write left unrecognised after a long lapse would offer "Watched on another device" for this
   * device's own progress).
   */
  #noteOwnEcho(itemId) {
    const stored = userState.get(itemId);
    const at = Date.parse(stored?.lastPlayedAt ?? '');
    const position = Number(stored?.positionSeconds);
    if (!stored || stored.completed || !Number.isFinite(at) || !Number.isFinite(position)) return;
    // The server named the writer (`writer`): no matching by place or time at all.
    const writer = this.#writerOf(itemId, stored);
    if (writer) {
      if (writer === 'own') this.#ownWrite(position, at);
      return;
    }
    if (this.#ownCandidates(at).some((report) => Math.abs(report.positionSeconds - position) < 0.002)) this.#ownWrite(position, at);
  }

  /** The positions this device's own write of `stored` can be at (#ownCandidates), and the report on its way. */
  #ownPositions(stored) {
    const writer = this.#writerOf(this.s.session?.itemId, stored);
    if (writer === 'own') return [Number(stored.positionSeconds)].filter(Number.isFinite);
    if (writer === 'other') return [];
    const at = Date.parse(stored?.lastPlayedAt ?? '');
    const candidates = Number.isFinite(at) ? this.#ownCandidates(at).map((report) => report.positionSeconds) : [];
    return [...candidates, this.#reporter?.lastSent?.positionSeconds].filter(Number.isFinite);
  }

  /**
   * The next episode's still, fetched and decoded ahead of the Up Next card (the same srcset/sizes the card's artwork
   * uses, so the card finds it in the image cache): the card rises with its picture (not with a dark box whose still
   * fades in 1.5–3 s later).
   */
  #preloadNext(session) {
    const next = session?.next;
    const art = pickArtwork(next, 'thumb') ?? pickArtwork(next, 'backdrop');
    const sources = art ? artSources(art, 'thumb', { tv: isTv(), rem: parseFloat(getComputedStyle(root).fontSize) || 16 }) : null;
    if (!sources || this.#nextArt === sources.src) return;
    this.#nextArt = sources.src;
    const image = new Image();
    image.decoding = 'async';
    image.sizes = sources.sizes;
    image.srcset = sources.srcset;
    image.src = sources.src;
    image.decode?.().catch(() => {});
  }

  #nextArt = null;

  #createFailed(error, request, gen, options) {
    const s = this.s;
    const result = classifyCreateError(error, { afterAccess: Boolean(options.access) });
    const retry = () => {
      if (!this.s.open) return;
      this.#cancelTimer('capacity');
      s.message = null;
      s.phase = s.firstFrame ? 'playing' : 'loading';
      s.loadingText = null;
      this.#invalidate();
      const next = ++this.gen;
      this.#create(request, next, options);
    };
    if (result.kind === 'auth') {
      // The shell took over (auth-required → PIN pad, or sign-in, which closes the player): wait.
      this.#hold({ pin: access.pending?.pin ?? false, resume: retry });
      return;
    }
    if (result.kind === 'capacity' && this.#noEncoderRun && performance.now() - this.#noEncoderRun.since >= NO_ENCODER_GIVE_UP_MS) {
      // Re-made by itself after `no_encoder` on every rung for NO_ENCODER_GIVE_UP_MS (#onNoEncoder): the card, Try again.
      this.#noEncoderRun = null;
      this.#endBridge();
      this.#fail({ title: STATUS.offline.title, text: 'None of its encoders can make this video right now.', lowerAvailable: false });
      return;
    }
    if (result.kind === 'capacity') {
      // The server is saturated (503), or sessions were created too fast (429): wait calmly and try
      // again by ourselves, backing off (Retry-After, doubling, ≤ 30 s). Back always works.
      let remaining = busyRetryDelay(result.retryAfterSeconds, this.#busyAttempts);
      this.#busyAttempts += 1;
      const tick = () => {
        if (gen !== this.gen || !this.s.open) return;
        if (remaining <= 0) {
          retry();
          return;
        }
        s.message = null;
        s.phase = s.firstFrame ? 'playing' : 'loading';
        s.buffering = s.firstFrame;
        s.loadingText = createBusyStatus(remaining, formatWait, result.reason);
        // The countdown is visual; screen readers hear the state once per busy spell, in the reason's words
        // (no encoder online is not "busy").
        s.announce ??= { id: ++this.#hudId, text: result.reason === 'no_encoder'
          ? "Your Snacks server's encoders are offline. Playback will try again by itself."
          : 'Your Snacks server is busy. Playback will try again by itself.' };
        remaining -= 1;
        this.#offerWaitActions(retry);
        this.#invalidate();
        this.#timer('capacity', tick, 1000);
      };
      tick();
      return;
    }
    if (result.kind === 'burnin' && request.subtitleId && request.subtitleId !== 'off') {
      // The image subtitle this session asked for can't be burned in (the server's session is
      // unchanged): play on without it, and say so.
      s.subtitle = null;
      toast(burnInText(error, "These subtitles can't be shown right now, so they're off."), { id: 'player-subs' });
      return this.#create({ ...request, subtitleId: 'off' }, gen, options);
    }
    if (options.reconnect && (result.kind === 'capacity' || (result.kind === 'fatal' && result.code === 'unreachable'))
      && options.reconnect < RECONNECT_ATTEMPTS) {
      // The server is restarting (410 shutdown): keep waiting calmly while it is away or busy (backing off between
      // creates it refused; a bridged buffer keeps playing meanwhile).
      this.#awaitServer(request, { ...options, reconnect: options.reconnect + 1, backoff: true });
      return;
    }
    if (options.recreate && !options.reconnect && result.kind === 'fatal' && result.code === 'unreachable') {
      // A replacement session (a 410 whose reason the server could no longer give, a lapsed lease) found the server
      // gone — it is stopping or restarting (measured: a graceful stop answers the segment 410 and then nothing).
      // Wait for it calmly like a shutdown, at the same position, instead of an error card at once.
      this.#reconnecting = true;
      this.#awaitServer(request, { ...options, reconnect: 1, away: true });
      return;
    }
    if (result.kind === 'merged' && !options.merged) {
      // The title was merged into another one since this page loaded: play that one.
      this.#currentItemId = result.itemId;
      return this.#create({ ...request, itemId: result.itemId, versionId: null }, gen, { ...options, merged: true });
    }
    // The wait is over: a buffer still playing through a restart stops under the card, and nothing is being replaced any
    // more (a card's Try again makes the next replacement).
    this.#endBridge();
    this.#recreating = null;
    if (result.kind === 'unplayable') {
      // Device-specific (422): the detail page shows the same reason next to its Play button. The page
      // looks its default version up as null, and a recreate names that version explicitly.
      const reason = { code: result.code, message: result.message };
      const versionId = request.versionId ?? null;
      playability.record(request.itemId, versionId, reason);
      if (versionId !== null && (versionId === this.#defaultVersionId || request.soleVersion)) playability.record(request.itemId, null, reason);
    }
    s.phase = 'error';
    if (result.kind === 'stream_limit') {
      s.message = {
        kind: 'limit',
        icon: 'devices',
        title: 'Too many streams',
        text: 'Your account is already playing on other devices. Stop one to watch here.',
        sessions: result.activeSessions.map((entry) => ({ ...entry, stopping: false })),
        actions: [{ label: 'Try again', primary: true, icon: 'refresh', onSelect: retry }, { label: 'Back', onSelect: () => this.close() }],
      };
      this.#retryCreate = retry;
    } else {
      s.message = {
        kind: 'error',
        icon: 'alert',
        title: result.title,
        text: result.message,
        actions: [
          result.retryable ? { label: 'Try again', primary: true, icon: 'refresh', onSelect: retry } : null,
          { label: 'Back', primary: !result.retryable, onSelect: () => this.close() },
        ].filter(Boolean),
      };
    }
    this.#focusRequest = 'message';
    this.#showControls();
    this.#invalidate();
  }

  #retryCreate = null;
  #busyAttempts = 0;

  async #stopOther(entry) {
    const s = this.s;
    if (!OTHER_SESSION.test(String(entry.sessionId))) return;
    entry.stopping = true;
    this.#invalidate();
    try {
      await api.del(`/me/sessions/${entry.sessionId}`);
      toast(`Stopped playback on ${entry.deviceName ?? 'the other device'}.`, { kind: 'success' });
    } catch (error) {
      // Already ended elsewhere (404): just as good as stopping it.
      if (error?.code !== 'not_found') {
        entry.stopping = false;
        toastError(error, "Couldn't stop that stream.");
        this.#invalidate();
        return;
      }
    }
    if (s.message?.sessions) s.message.sessions = s.message.sessions.filter((candidate) => candidate !== entry);
    // One stream stopped frees one place, which is all this one needs ("Stop one to watch here"): start at once. If the
    // account is still at its limit the card comes back with the streams left (no waiting for all of them).
    if (s.message?.kind === 'limit') this.#retryCreate?.();
    this.#invalidate();
  }

  /**
   * Transparent session replacement at the current position (expired lease, source changed,
   * Direct Play fallback, manual retry). The overlay, item and track choices stay.
   * `position`: where to start instead (a card's "Resume from 50:00"); `verify`: a lapsed lease — ask first what the
   * server stored meanwhile (#verifyLapse: another device may have played on while this one slept).
   */
  #recreate(reason, { position: target, verify = false } = {}) {
    const s = this.s;
    if (!s.open || !s.session) return null;
    if (this.#recreating) return this.#recreating;
    // Breaker for automatic replacements only: a Resume / Restart / lower-quality click is the user's,
    // and so is renewed profile access.
    // `no_encoder` is paced by its own countdown and bounded by NO_ENCODER_GIVE_UP_MS (#onNoEncoder).
    const automatic = !['retry', 'restart', 'lower', 'access', 'resume', 'no_encoder'].includes(reason);
    const now = Date.now();
    this.#recreateLog = this.#recreateLog.filter((at) => now - at < 60_000);
    if (automatic && this.#recreateLog.length >= 3) {
      this.#fail({ title: 'Playback keeps stopping', text: 'The server ended this stream several times in a row.' });
      return null;
    }
    if (automatic) this.#recreateLog.push(now);
    // The viewer chose this on a card (Resume, Restart, Try again…): when the card goes, the control
    // bar's entry (Play/Pause) takes the focus, not whatever zone the focus engine would recover to.
    if (!automatic && s.message) this.#focusRequest = 'play';
    const old = s.session;
    const position = Number.isFinite(target) ? Math.max(0, target) : this.#position();
    this.#released = null;
    // A 410 may be a stop made elsewhere whose session.ended is still on its way.
    this.#replaced = reason === 'session_expired' ? { sessionId: old.sessionId, at: now } : null;
    // The last frame stays on screen until the new session loads (engine.load() replaces it), also while a server that
    // is restarting is waited for (rather than a black screen for the whole wait). A halted engine ignores the old
    // load's events, and its pause is the player's own, never the viewer's.
    this.#markMediaBusy();
    this.#engine.halt();
    // The old session still exists for these; release it. Gone ones need no DELETE.
    // (`no_encoder`: the old session can make nothing — ended with its position, so the re-makes while encoding is offline
    // never pile up live sessions against the stream limit.)
    if (['fallback', 'retry', 'lower', 'restart', 'media', 'no_encoder'].includes(reason)) this.#reporter?.end(position);
    else this.#reporter?.stop();
    this.#reporter = null;
    this.#cancelTimer('capacity');
    const gen = ++this.gen;
    s.message = null;
    s.loadingText = null;
    s.phase = s.firstFrame ? 'playing' : 'loading';
    s.buffering = true;
    this.#invalidate();
    // The locked rung's class (a 2.39:1 film's 1080p rung is "804"): the new session gets the same class.
    const aspect = this.#aspect(old);
    const variants = this.#sized(old);
    // A quality asked of the server and not answered yet (its PATCH met the 410 this replaces) is the viewer's: the class
    // itself, not the rung it would lock (a class such as 720 is no variant id here: read as one, the replacement would
    // be made at Auto).
    let quality = s.quality.asked ?? qualityForVariant(variants, s.quality.locked, aspect);
    if (reason === 'lower') {
      const lower = this.#lowerVariant(old);
      quality = lower ? qualityForVariant(variants, lower.id, aspect) : '480';
      s.quality = { ...s.quality, locked: lower?.id ?? null, asked: null }; // kept when the new master has it
    }
    if (reason === 'fallback') this.#noDirectPlay = true; // this file doesn't decode here: HLS from now on
    const request = {
      itemId: old.itemId,
      // A changed file may not have the old version any more: let the server pick.
      versionId: reason === 'restart' ? null : old.versionId ?? null,
      startPositionSeconds: position,
      audioIndex: s.audioIndex,
      subtitleId: s.subtitle?.id ?? 'off',
      quality,
    };
    const options = { recreate: true, noDirectPlay: this.#noDirectPlay, access: reason === 'access' };
    const ready = verify ? this.#verifyLapse(position, gen) : Promise.resolve(true);
    const work = ready.then((go) => (go && gen === this.gen ? this.#create(this.#withHeldChange(request), gen, options) : undefined))
      .finally(() => {
        // A busy server's back-off (#createFailed, #awaitServer) makes the replacement later: it is still being made — a
        // change waits for it, and no second replacement skips the back-off — until it plays (#adopt) or a card shows.
        if (this.#recreating === work && !this.#timers.has('capacity')) this.#recreating = null;
      });
    this.#recreating = work;
    return work;
  }

  /**
   * A lapsed lease (410 expired / deleted, no reason): this device was away — asleep, offline — and another device may
   * have played on meanwhile. What the server stored decides (resume-point.js): nothing newer → the new session at this
   * device's position (true); newer elsewhere → a paused player waits for Play without a session (#released), a playing
   * one offers both positions (#offerChoice). Never this device's stale playhead over the other's progress.
   */
  async #verifyLapse(local, gen) {
    const choice = await this.#freshChoice(local);
    if (gen !== this.gen || !this.s.open) return false;
    if (choice.kind === 'local') return true;
    this.gen += 1;
    const s = this.s;
    s.buffering = false;
    s.loadingText = null;
    if (this.#intent === 'pause') {
      this.#released = { reason: 'lapsed', position: local };
      s.paused = true;
      this.#invalidate();
      return false;
    }
    this.#offerChoice(choice);
    return false;
  }

  #noDirectPlay = false;

  /**
   * A replacement's create with the viewer's choices as they are when it leaves: the audio track, the
   * subtitle and a quality asked while the old session was going away; they are in this create, so nothing is held.
   */
  #withHeldChange(request) {
    const held = this.#heldChange;
    this.#heldChange = null;
    const s = this.s;
    const next = { ...request, audioIndex: s.audioIndex, subtitleId: s.subtitle?.id ?? 'off' };
    if (held && typeof held.quality === 'string') next.quality = held.quality;
    return next;
  }

  /** The change held while the session was replaced, asked of the replacement now that it plays. */
  #applyHeldChange() {
    const held = this.#heldChange;
    this.#heldChange = null;
    if (!held || !this.s.session) return;
    const { positionSeconds: _position, quality, ...body } = held;
    // A quality chosen meanwhile goes the way a quality choice always goes (#sendQuality: the rung it locks, the class it
    // asks, the panel) — with the other held changes in the same PATCH (PATCHed without its lock, the reload would leave
    // the panel on Auto although the server made the 720p transcode).
    if (quality !== undefined) void this.#sendQuality(quality, body);
    else if (Object.keys(body).length) void this.#patch(body);
  }

  /** At each create, beside it (never in its way — nothing waits for the answer): GET /server's `features` — `accessEndReason`,
   *  the explicit signal that the server names access changes `access` (recovery.js noteServerFeatures), and the PIN renewal
   *  rule, which the shell reads from this answer as the proxy passes it (re-read at each playback create, so an admin's
   *  change during the page's life is followed from the next create on). One ask per server at a time. */
  #askServerFeatures() {
    const server = appSession.current?.server?.url ?? null;
    if (!server || featuresAsked.has(server)) return;
    featuresAsked.add(server);
    api.request('GET', '/server').then((answer) => {
      featuresAsked.delete(server);
      noteServerFeatures(answer?.data?.features, server);
    }, () => featuresAsked.delete(server));
  }

  /** The next rung below what is playing (by bitrate), or null at the bottom. */
  #lowerVariant(session) {
    const variants = [...(session.variants ?? [])].sort((a, b) => Number(b.bitrate) - Number(a.bitrate));
    const playing = this.#engine.playingVariantId ?? this.s.quality.locked ?? variants[0]?.id;
    const index = variants.findIndex((variant) => variant.id === playing);
    return variants[index + 1] ?? null;
  }

  #onSessionEnded(data) {
    const s = this.s;
    if (!s.open || !s.session || !data?.sessionId || this.#released) return;
    const reason = data.reason;
    if (data.sessionId !== s.session.sessionId) {
      // A 410 already replaced this session, and now the server says it was stopped on purpose
      // (another device, admin, the profile's access): the replacement must not play on.
      const replaced = this.#replaced;
      if (!replaced || replaced.sessionId !== data.sessionId || Date.now() - replaced.at > REPLACED_WINDOW_MS) return;
      // `access`: the profile's access changed; the replacement was made under the new access.
      if (reason !== 'revoked' && reason !== 'admin') return;
      this.#replaced = null;
      this.#reporter?.end(this.#position());
      this.#reporter = null;
    }
    this.#gone('session_expired', reason, endFacts(data));
  }

  /**
   * session.ended {revoked}: stopped from another device (/me/sessions) — or the profile's access
   * changed (restrictions, PIN), in which case auth.revoked {profile} follows at once and playback
   * resumes on renewed access (#onAccessHold). The session is dead either way: stop now, and give the
   * card a moment before showing it.
   */
  #deferRevoked({ tokenRevoked = null, pinRequired = null } = {}) {
    const s = this.s;
    if (this.#held) {
      // Access is already being renewed: resume on a new session (the old one is gone).
      if (s.session) Object.assign(this.#held, { kind: 'recreate', resume: () => this.#recreate('access') });
      return;
    }
    if (this.#timers.has('revoked') || s.message?.kind === 'ended') return;
    // The server says whether the end took the token (`tokenRevoked`).
    // `false`: another device stopped it — the card at once (no auth.revoked is coming to wait for).
    if (tokenRevoked === false) {
      this.#sessionEnded('revoked');
      return;
    }
    // `true` and how access comes back (`pinRequired`): the hold at once, and main.js renews it. On a server that would have
    // said `signedOut` had no token been left, `true` alone is a token it can mint: at once too, by the
    // cached hasPin — no grace for auth.revoked.
    if (tokenRevoked === true && (pinRequired !== null || this.#saysSignedOut())) {
      this.#hold({ pin: pinRequired ?? this.#activeNeedsPin(), ended: true });
      access.require({ pinRequired });
      return;
    }
    this.#haltSession();
    s.paused = true;
    s.buffering = true;
    s.loadingText = null;
    // `true` alone: a credential change, its auth.revoked right behind — never the "stopped from another device" card, nor a
    // read with the dead token (#sessionEnded): past the grace the auth flow is started here. Not said (an older server): the
    // card after the grace, as before.
    this.#timer('revoked', () => (tokenRevoked === true ? this.#requireAccess({ pinRequired }) : this.#sessionEnded('revoked')), REVOKED_GRACE_MS);
    this.#invalidate();
  }

  /**
   * session.ended {access} (or its 410) for a profile that needs its PIN. The
   * server deletes the profile's tokens BEFORE it says `access` (PlayerRevocations.BumpUserAsync, then the event; newer
   * servers say it outright, `tokenRevoked: true`), so an immediate recreate would be a certain 401 — one doomed create
   * before the PIN pad every time. Instead: halt with the frame kept and no card (as #deferRevoked), and let the shell's
   * auth flow come — auth.revoked → the PIN pad (#onAccessHold: a hold whose resume is ONE create at the position, after
   * the PIN). What to wait for (recovery.js accessRecreateWait):
   *   'pin' / 'reauth'  the server said how access comes back: the hold at once, and main.js renews it — the PIN pad, or a
   *                     silent re-authentication — whether or not its auth.revoked comes; then ONE create at the position;
   *   'auth' / 'auth-grace'  the token is known gone: wait for the auth flow (5 s with a PIN, the short grace without); if it
   *                     has not come (auth.revoked lost), the player starts it itself — never a create first;
   *   'grace'           an older server: past the grace the create goes (the save-refused path, whose token lives) — never
   *                     the "stopped" card.
   */
  #deferAccess(wait, { pinRequired = null } = {}) {
    const s = this.s;
    if (this.#held) {
      // Access is already being renewed (auth.revoked came first): resume on a new session (the old one is gone).
      if (s.session) Object.assign(this.#held, { kind: 'recreate', resume: () => this.#recreate('access') });
      return;
    }
    if (this.#timers.has('revoked') || s.message?.kind === 'ended') return;
    if (wait === 'pin' || wait === 'reauth' || wait === 'renew') {
      this.#hold({ pin: wait === 'pin' || (wait === 'renew' && this.#activeNeedsPin()), ended: true });
      access.require({ pinRequired });
      return;
    }
    this.#haltSession();
    s.paused = true;
    s.buffering = true;
    s.loadingText = null;
    // The 'revoked' wait: #stopped holds play and seek, #onAccessHold turns it into the hold, #hold and #sessionEnded end it.
    const known = wait !== 'grace'; // the token is known gone: its expiry starts the auth flow, not a create
    this.#timer('revoked', () => (known ? this.#requireAccess({ pinRequired }) : this.#recreate('access')), wait === 'auth' ? ACCESS_AUTH_WAIT_MS : REVOKED_GRACE_MS);
    this.#invalidate();
  }

  /** The token is known gone and its auth flow has not come (auth.revoked lost): hold — its resume one create at the position
   *  — and have main.js start it (access.require): the PIN pad, a silent re-authentication, or sign-in. */
  #requireAccess(facts) {
    this.#hold({ pin: false, ended: true });
    access.require(facts);
  }

  /** Whether the active profile needs its PIN for a new access token (the shell's `hasPin`). */
  #activeNeedsPin() {
    return Boolean(appSession.activeProfile?.hasPin);
  }

  /** Whether the connected server says `signedOut` whenever an end left no token to mint here (GET /server
   *  `features.accessEndSignedOut` — recovery.js signedOutKnown). */
  #saysSignedOut() {
    return signedOutKnown({ server: appSession.current?.server?.url ?? null });
  }

  /**
   * Stops everything tied to the current session — segment loads, progress reports, busy retries, and
   * a create/PATCH answer still on its way (released on arrival) — keeping the last frame on screen.
   */
  #haltSession() {
    this.#markMediaBusy(); // its pause is ours (a recreate, a hold, an ended card), never the viewer's
    this.gen += 1;
    this.#recreating = null;
    this.#reporter?.stop();
    this.#reporter = null;
    this.#seekReports.cancel();
    this.#cancelTimer('capacity');
    this.#engine.halt();
  }

  /** Playback is stopped for the session's sake (ended card, revoked grace, access hold, a resume offer): no play/seek. */
  get #stopped() {
    const kind = this.s.message?.kind;
    return Boolean(this.#held) || this.#timers.has('revoked') || kind === 'ended' || kind === 'resume';
  }

  // ---- Profile access (core/access.js) -------------------------------------------------------------

  #onAccessHold(pin) {
    const s = this.s;
    if (!s.open) return;
    if (this.#held) {
      this.#held.pin ||= pin;
      if (pin) this.#cancelTimer('held');
      this.#invalidate();
      return;
    }
    // The session was revoked (the card may already show when auth.revoked came late): renewed access
    // continues on a new session, without the "another device" card.
    const revoked = this.#timers.has('revoked') || (s.message?.kind === 'ended' && this.#endedReason === 'revoked');
    // A silent token refresh doesn't touch a live session: the shell retries its requests itself.
    if (!pin && !revoked) return;
    this.#hold({ pin, ended: revoked });
  }

  /**
   * Waits for the profile's access. `resume` runs once it is back: by default a new session at the
   * same position when the server ended this one, else the same session reloaded there. A PIN hold
   * shows nothing of its own (the PIN pad above says it); a refresh shows the buffering ring.
   */
  #hold({ pin = false, ended = false, resume = null }) {
    const s = this.s;
    if (!s.open) return;
    this.#cancelTimer('revoked');
    this.#haltSession();
    // `kind`: what the default resume does — 'reload' continues the same session (the access change may have ended it
    // anyway: #onAccessRestored then takes its 410 `revoked` for the change's own, recovery.js goneAfterAccess).
    const kind = resume ? 'custom' : !s.session ? 'create' : ended ? 'recreate' : 'reload';
    this.#held = {
      pin,
      kind,
      resume: resume ?? (kind === 'create' ? () => this.#create(this.#request, ++this.gen, { access: true }) : kind === 'recreate' ? () => this.#recreate('access') : () => this.#reload()),
    };
    s.message = null;
    s.loadingText = null;
    s.paused = true;
    s.buffering = !pin;
    s.phase = s.firstFrame ? 'playing' : 'loading';
    this.#media.setPlaybackState('paused');
    if (pin) this.#cancelTimer('held');
    else this.#timer('held', () => this.#heldTooLong(), HELD_NOTICE_MS);
    this.#invalidate();
  }

  #onAccessRestored() {
    const held = this.#held;
    if (!held) return;
    this.#held = null;
    this.#cancelTimer('held');
    if (!this.s.open) return;
    this.s.message = null;
    // The same session continues: if the access change ended it after all (its session.ended lost), the reload's first
    // 410 `revoked` is that change's, not another device's (recovery.js goneAfterAccess).
    if (held.kind === 'reload') this.#access.open();
    held.resume();
  }

  #heldTooLong() {
    const s = this.s;
    if (!this.#held || this.#held.pin) return;
    s.phase = 'error';
    s.buffering = false;
    s.message = {
      kind: 'held',
      icon: 'alert',
      title: 'Playback paused',
      text: "Your Snacks server hasn't confirmed your profile yet.",
      actions: [
        // The viewer's own retry: it also ends a renewal main.js never finished (else every create
        // would wait for it again).
        { label: 'Resume', primary: true, icon: 'play', onSelect: () => (access.pending ? access.restore() : this.#onAccessRestored()) },
        { label: 'Back', onSelect: () => this.close() },
      ],
    };
    this.#focusRequest = 'message';
    this.#showControls();
    this.#invalidate();
  }

  /** The current session again, at the current position (after an access hold on a live session). */
  #reload() {
    const s = this.s;
    const session = s.session;
    if (!s.open || !session) return;
    const gen = this.gen;
    const position = this.#position();
    this.#reporter = this.#newReporter(session);
    this.#settle(position);
    s.buffering = true;
    s.phase = s.firstFrame ? 'playing' : 'loading';
    this.#invalidate();
    this.#markMediaBusy();
    this.#engine.load(session, { startPosition: position, audioIndex: s.audioIndex, variantId: s.quality.locked, autoplay: this.#intent === 'play' }).then(() => {
      if (gen !== this.gen) return;
      this.#reporter?.start();
      this.#reporter?.report(); // a lapsed lease answers 410 → recreated transparently
    }, () => {});
  }

  /**
   * The server says the session is over (code: session_expired 410 | source_changed 409 | not_found 404;
   * `why`: the 410's reason, recovery.js goneAction). Expired, deleted and unknown sessions are recreated at
   * the current position without leaving the player; a revoked one waits briefly for renewed access; the
   * others stop playback and say why; a shutdown is waited out. SSE session.ended arrives here too, so a
   * stop made on purpose is handled alike, whichever comes first.
   */
  #gone(code, why = null, { tokenRevoked = null, pinRequired = null, signedOut = null } = {}) {
    if (this.#released) return; // let go of already: Play makes the next session
    // No new token can be minted for the profile on this device (the server said `signedOut`): halt — nothing more asked
    // with the dead token — and have main.js take the user to sign-in ('device') or the picker
    // ('profile'), which drops access and closes the player. Never a PIN pad, never a recreate.
    if (signedOut) {
      this.#hold({ pin: false, ended: true });
      access.require({ signedOut });
      return;
    }
    // Which server said it: `access` is learnt per server (recovery.js).
    const renewed = this.#access.active; // access was just renewed onto this session (a PIN entered): its token is new
    const action = goneAfterAccess(code, why, renewed, appSession.current?.server?.url ?? null);
    if (action.kind === 'recreate') {
      if (action.reason === 'access') this.#access.close();
      // The server said `access`: a PIN profile's create waits for its auth (recovery.js accessRecreateWait, #deferAccess) —
      // unless that auth just happened (the end's event was lost, and the 410 came to the reload after the PIN), or the
      // `access` is goneAfterAccess's reading of a `revoked` just after renewed access: the token is fresh, at once.
      const wait = why === 'access' && !renewed ? accessRecreateWait({ tokenRevoked, pinRequired, needsPin: this.#activeNeedsPin(), saysSignedOut: this.#saysSignedOut() }) : 'now';
      if (wait !== 'now') this.#deferAccess(wait, { pinRequired });
      else this.#recreate(action.reason, { verify: action.reason === 'session_expired' });
    } else if (action.kind === 'revoked') this.#deferRevoked({ tokenRevoked, pinRequired });
    else if (action.kind === 'reconnect') this.#reconnect();
    else this.#sessionEnded(action.reason);
  }

  /**
   * A 410 reached hls.js (a segment or playlist), which never sees why: one progress report asks the
   * server, whose 410 names the reason (reporter → #gone). A report that goes through means the session
   * lives after all; a new one at the position is the safe answer then.
   */
  #probeGone() {
    const reporter = this.#reporter;
    if (!reporter) {
      this.#recreate('session_expired');
      return;
    }
    if (this.#probing) return;
    this.#probing = true;
    reporter.report().then(() => {
      this.#probing = false;
      if (this.#reporter === reporter && !reporter.ended) this.#recreate('session_expired');
    });
  }

  #probing = false;

  /**
   * The server is shutting down (410 shutdown), or stayed unreachable past the retry grace (`kind` 'unreachable': a
   * crash, a restart that takes a while, a network outage): the session is gone or out of reach and the server may be
   * back in a moment. With media buffered the picture keeps playing it (the old session's loads stop; status-model.js
   * "restart bridge") and the line shows only if it runs dry; without, the last frame holds with the line. Either way the
   * player asks GET /server every ~2 s and creates the replacement session as soon as the server answers (#awaitServer).
   */
  #reconnect(kind = 'shutdown') {
    const s = this.s;
    if (!s.open || !s.session) return;
    const old = s.session;
    const request = {
      itemId: old.itemId,
      versionId: old.versionId ?? null,
      startPositionSeconds: this.#position(),
      audioIndex: s.audioIndex,
      subtitleId: s.subtitle?.id ?? 'off',
      quality: qualityForVariant(this.#sized(old), s.quality.locked, this.#aspect(old)),
    };
    const away = kind === 'unreachable';
    if (canBridge({ kind: this.#engine.kind, bufferAhead: bufferedAhead(this.#video), ended: this.#video.ended })) {
      // Nothing more is asked of the dead session (its loads, reports and late answers are dropped), but the element
      // plays on.
      this.gen += 1;
      this.#recreating = null;
      this.#reporter?.stop();
      this.#reporter = null;
      this.#seekReports.cancel();
      this.#cancelTimer('capacity');
      this.#engine.suspend();
      this.#bridging = { status: away ? STATUS.away : STATUS.restarting };
      this.#reconnecting = false;
    } else {
      this.#haltSession();
      this.#reconnecting = true;
    }
    this.#awaitServer(request, { recreate: true, noDirectPlay: this.#noDirectPlay, reconnect: 1, away });
  }

  /**
   * Waits for the server, then asks for a new session (#createFailed repeats this while it is busy or away). GET /server
   * every ~2 s, jittered; the first answer creates the session at once. Only creates the server refused back off
   * (`backoff`: Retry-After-like 5 → 30 s). The line ("restarting" / "can't reach", then "reconnecting") is shown over the
   * held frame, or — while a buffer still plays — only once it runs dry (#showBusy). Back always works; after a visible
   * wait of WAIT_ACTIONS_MS "Try now" asks at once; without an answer for RECONNECT_GIVE_UP_MS the card says so.
   */
  #awaitServer(request, options) {
    const s = this.s;
    const gen = ++this.gen;
    const startedAt = options.since ?? performance.now();
    const next = { ...options, since: startedAt };
    let status = options.away ? STATUS.away : STATUS.restarting;
    const say = (value) => {
      status = value;
      if (this.#bridging) {
        this.#bridging.status = value;
        this.#showBusy();
        return;
      }
      s.message = null;
      s.phase = s.firstFrame ? 'playing' : 'loading';
      s.buffering = true;
      s.loadingText = value;
      s.announce ??= { id: ++this.#hudId, text: spoken(value) };
      this.#invalidate();
    };
    const create = () => {
      if (gen !== this.gen || !this.s.open) return;
      say(STATUS.reconnecting);
      this.#create({ ...request, startPositionSeconds: this.#position() }, gen, next);
    };
    const probe = () => {
      if (gen !== this.gen || !this.s.open) return;
      if (performance.now() - startedAt >= RECONNECT_GIVE_UP_MS) {
        this.#createFailed({ code: 'unreachable' }, request, gen, { ...next, reconnect: RECONNECT_ATTEMPTS });
        return;
      }
      api.get('/server').then(create, (error) => {
        if (gen !== this.gen || !this.s.open || isAbortError(error)) return;
        if (status === STATUS.reconnecting) say(options.away ? STATUS.away : STATUS.restarting);
        this.#timer('capacity', probe, probeDelayMs());
      });
    };
    say(status);
    this.#offerWaitActions(() => {
      this.#cancelTimer('capacity');
      probe();
    });
    // A create the server refused waits before the next one (it answered: it is up but busy); else ask now.
    if (options.backoff) this.#timer('capacity', probe, busyRetryDelay(5, options.reconnect - 2) * 1000);
    else probe();
  }

  /** The restart bridge ends without a new session (a card): the buffer stops under it. */
  #endBridge() {
    if (!this.#bridging) return;
    this.#bridging = null;
    this.#pending = null;
    this.#markMediaBusy();
    this.#engine.halt();
  }

  /**
   * "Try now · Back" under a wait for the server that has been on screen for WAIT_ACTIONS_MS (the picture held or the
   * buffer dry): OK asks again at once. `onTry` null: Back alone — the server answered (busy, offline, preparing) or the
   * link is the cause, so asking again would not help (Back stays, so even a long preparing wait has a way out). A row
   * already up follows the
   * wait as it changes (#setWaitActions). A wait that ends (a new session, a card, a new title) takes it away.
   */
  #offerWaitActions(onTry) {
    this.#waitTry = onTry ?? null;
    this.#waitOffered = true;
    if (this.s.waitActions) {
      this.#setWaitActions();
      return;
    }
    if (this.#timers.has('wait-actions')) return;
    this.#timer('wait-actions', () => {
      const s = this.s;
      if (!s.open || s.message || !this.#waitOffered) return;
      // The wait is not on screen yet (a buffer still plays through it): look again later.
      if (!s.loadingText || !s.buffering) {
        this.#offerWaitActions(this.#waitTry);
        return;
      }
      this.#setWaitActions();
      if (keyboardModality()) this.#focusRequest = 'wait';
      this.#showControls();
      this.#invalidate();
    }, WAIT_ACTIONS_MS);
  }

  /**
   * The row as the wait wants it now: "Try now · Back", or Back alone (no #waitTry). Try leaving while it has the focus hands
   * the focus to Back (chrome.js: Back is the row's entry when alone), so the remote's focus is never lost.
   */
  #setWaitActions() {
    const s = this.s;
    const tryNow = this.#waitTry ? () => this.#tryNow() : null;
    const hadTry = Boolean(s.waitActions?.onTry);
    if (s.waitActions && hadTry === Boolean(tryNow)) return;
    const focused = globalThis.document?.activeElement;
    const tryFocused = hadTry && focused?.dataset?.focusKey === 'player:wait-try' && this.#ui.contains(focused);
    s.waitActions = { onTry: tryNow };
    // (Never onto Back by itself: a remote's OK there would quit the film. The focus goes back to the stage, the player's own
    // neutral focus (a plain blur lets the focus engine pull it back into the layer's first zone: Back); the first arrow
    // reaches Back.)
    if (!tryNow && tryFocused) this.#stage.focus({ preventScroll: true });
    this.#invalidate();
  }

  #tryNow() {
    const run = this.#waitTry;
    this.s.waitActions = null;
    this.#cancelTimer('wait-actions');
    this.#invalidate();
    run?.();
  }

  #clearWait() {
    this.#waitTry = null;
    this.#waitOffered = false;
    this.#cancelTimer('wait-actions');
    if (this.s.waitActions) {
      this.s.waitActions = null;
      this.#invalidate();
    }
  }

  #waitTry = null;
  #waitOffered = false; // a row is offered for the wait on screen (#offerWaitActions), with Try now or Back alone

  /** source_changed: offer to restart at the same point; revoked / admin: offer to resume; server_disabled: Back. */
  #sessionEnded(reason) {
    const s = this.s;
    if (!s.open || !s.session || s.message?.kind === 'ended') return; // SSE and a 409 may both report it
    const position = this.#position();
    this.#endedReason = reason;
    this.#cancelTimer('revoked');
    this.#cancelTimer('held');
    this.#held = null;
    // The last frame stays behind the card; no more requests for a dead session, and a recreate or
    // PATCH still in flight (a 410 raced the event) is released instead of playing on.
    this.#haltSession();
    s.phase = 'error';
    s.paused = true;
    s.buffering = false;
    s.loadingText = null;
    const back = { label: 'Back', onSelect: () => this.close() };
    s.message = reason === 'server_disabled'
      ? {
        kind: 'ended',
        icon: 'server',
        title: 'The media server was turned off',
        text: 'Your Snacks server stopped playback. Try again once it is back on.',
        actions: [{ ...back, primary: true }],
      }
      : reason === 'source_changed'
      ? {
        kind: 'ended',
        icon: 'refresh',
        title: 'This title changed on your server',
        text: 'Its file was replaced or moved while you were watching.',
        actions: [{ label: `Restart from ${formatClock(position)}`, primary: true, icon: 'play', onSelect: () => this.#resumeFromCard('restart') }, back],
      }
      : this.#stoppedCard(reason, position);
    this.#endedPosition = position;
    // Stopped from elsewhere: the card's resume point is what the other device stored (its userState.changed is in the
    // Map, or on its way: #onUserState refreshes the card); nothing known yet → read it.
    const itemId = s.session.itemId;
    if ((reason === 'revoked' || reason === 'admin') && !userState.has(itemId)) store.item(itemId).load({ force: true }).catch(() => {});
    this.#media.setPlaybackState('paused');
    this.#focusRequest = 'message';
    this.#showControls();
    this.#invalidate();
  }

  #endedPosition = 0;

  /**
   * "Playback was stopped from another device / by the server": Resume where this device was — or, when another device
   * played on since (resume-point.js), "Resume from 50:00" first and this device's position second.
   */
  #stoppedCard(reason, position) {
    const card = stoppedCard({ reason, position, stored: userState.get(this.s.session?.itemId), ...this.#deviceInputs(), hasNext: Boolean(this.s.session?.next) });
    return this.#cardActions(card, (action) => this.#resumeFromCard('retry', 'position' in action ? { position: action.position } : {}));
  }

  /** What deviceChoice needs besides the two positions: this title's last stored report, its start, the near-end rule. */
  #deviceInputs() {
    const s = this.s;
    const itemId = s.session?.itemId;
    return { saved: this.#lastSave, since: this.#since, duration: s.duration, creditsStart: s.session?.markers?.creditsStartSeconds,
      writerOf: (stored) => this.#writerOf(itemId, stored) };
  }

  /** When this title started, on the server's clock (the one its writes are stamped on, #clockOffset). */
  get #since() {
    return this.#titleStartedAt + this.#clockOffset;
  }

  /** A card from controller-model.js with its acts turned into handlers: resume (`resume(action)`), next, back. */
  #cardActions(card, resume) {
    const handlers = {
      resume,
      next: () => this.playNext({ auto: false }),
      back: () => this.close(),
    };
    return {
      ...card,
      actions: card.actions.map(({ act, position, ...action }) => {
        const own = act === 'resume' && position !== undefined ? { position } : {};
        return { ...action, onSelect: () => handlers[act](own) };
      }),
    };
  }

  /** A card's Resume / Restart / Try again: the viewer asked for playback, whatever was paused before. */
  #resumeFromCard(reason, { position } = {}) {
    this.#intent = 'play';
    return this.#recreate(reason, { position });
  }

  #fail({ title, text, lowerAvailable = false }) {
    const s = this.s;
    this.#video.pause();
    s.phase = 'error';
    s.buffering = false;
    s.message = {
      kind: 'error',
      icon: 'alert',
      title,
      text,
      actions: [
        { label: 'Try again', primary: true, icon: 'refresh', onSelect: () => this.#resumeFromCard('retry') },
        lowerAvailable ? { label: 'Try a lower quality', onSelect: () => this.#recreate('lower') } : null,
        { label: 'Back', onSelect: () => this.close() },
      ].filter(Boolean),
    };
    this.#focusRequest = 'message';
    this.#showControls();
    this.#invalidate();
  }

  /**
   * PATCH for changes the client cannot make itself (burn-in, out-of-playlist audio, Original, a rung
   * class the master lacks). `lock(session)` picks the rung to lock in the answer (default: keep the
   * current lock when the new master still has it).
   */
  async #patch(body, { lock: lockIn = null } = {}) {
    const s = this.s;
    const before = s.session;
    if (!before) return null;
    // The viewer's audio choice is theirs from now on: a recreate this PATCH meets (its 410) and the replacement of a
    // session going away make the new session with it (not with the old index). A refusal puts it back.
    const audioBefore = s.audioIndex;
    if ('audioIndex' in body) s.audioIndex = body.audioIndex;
    if (this.#released) {
      // No session right now (let go of while paused): the choice goes into the next one, made on Play.
      this.#invalidate();
      return { reloaded: false, deferred: true };
    }
    if (this.#recreating || this.#pending) {
      // The session is being replaced: nothing is asked of it (sent there, the change would reach a dead session and be
      // lost). The change goes to the replacement — in its create when that is still to leave, else as a PATCH once it
      // plays (#applyHeldChange).
      this.#heldChange = { ...this.#heldChange, ...body };
      this.#invalidate();
      return { reloaded: false, deferred: true };
    }
    if (this.#bridging || this.#reconnecting) {
      // The session is gone and its replacement isn't playing yet: the change waits for the viewer's next try.
      s.audioIndex = audioBefore;
      toast('Your Snacks server is reconnecting. Try that again in a moment.', { id: 'player-patch' });
      return { failed: 'reconnecting' };
    }
    const gen = this.gen;
    const position = this.#position();
    s.buffering = true;
    this.#invalidate();
    // The audio track playing stays through any other change (a quality, a cap, a subtitle burned in): named, so the
    // server's new stream carries it — a track switched in the player itself (an HLS rendition, the file's own track) is
    // the player's alone until then.
    const named = 'audioIndex' in body || s.audioIndex === null ? body : { ...body, audioIndex: s.audioIndex };
    let after;
    try {
      // Not abortable either: the answer may name a replacement session that must be released.
      after = await this.#client.amend(before.sessionId, { ...named, positionSeconds: Math.round(position * 1000) / 1000 }, { wanted: () => gen === this.gen });
    } catch (error) {
      if (gen !== this.gen || isAbortError(error)) return null;
      if (GONE_CODES.has(error?.code)) {
        this.#gone(error.code, typeof error.body?.reason === 'string' ? error.body.reason : null, endFacts(error.body));
        return null;
      }
      s.buffering = false;
      if ('audioIndex' in body) s.audioIndex = audioBefore;
      this.#invalidate();
      // The session is unchanged; the caller puts its choice back.
      if (error?.code === 'subtitle_burnin_unavailable') toast(burnInText(error, "These subtitles can't be shown on this title right now."), { id: 'player-subs' });
      else toastError(error, "Couldn't change that setting.");
      return { failed: error?.code ?? 'unknown' };
    }
    if (gen !== this.gen) return null;
    const reload = needsReload(before, after);
    s.session = after;
    // A PATCH answer naming another session (a server that replaces it on a change) is this device's session too: its
    // writes are its own by the server's `writer` field, like a created session's.
    if (after?.sessionId) this.#ownSessions.add(after.sessionId);
    this.#trickplayAfter(before, after);
    const wanted = s.subtitle?.id ?? null;
    s.subtitle = (wanted && after.subtitleTracks?.find((track) => track.id === wanted)) || null;
    if (after.sessionId !== before.sessionId) {
      this.#reporter?.stop();
      this.#reporter = this.#newReporter(after);
      this.#reporter.start();
    }
    if (reload) {
      const lock = after.method === 'directPlay' ? null
        : lockIn ? lockIn(after)
          : after.variants?.some((variant) => variant.id === s.quality.locked) ? s.quality.locked : null;
      this.#setQualityState(lock);
      this.#settle(position);
      this.#markMediaBusy();
      await this.#engine.load(after, { startPosition: position, audioIndex: s.audioIndex, variantId: lock, autoplay: this.#intent === 'play' });
    } else {
      s.buffering = false;
    }
    this.#applySubtitle();
    this.#reporter?.report();
    this.#invalidate();
    return { reloaded: reload };
  }

  // ==== Other devices: release, resume point, idle (resume-point.js) =====================================

  /**
   * Lets the session go while the viewer is away from it — another device took over, idle, the window came back to a
   * title that moved on: DELETE without a position (the server keeps what it has, never this device's stale playhead),
   * no more heartbeats, the last frame stays. Play asks what the server stored and continues (#resumeReleased).
   */
  #release(reason) {
    const s = this.s;
    const plan = releasePlan({
      open: s.open, hasSession: Boolean(s.session), reporting: Boolean(this.#reporter), released: Boolean(this.#released),
      busy: Boolean(this.#recreating || this.#stopped || this.#bridging || this.#reconnecting), reason, position: () => this.#position(),
    });
    if (!plan) return false;
    const reporter = this.#reporter;
    this.#reporter = null;
    void reporter.end(plan.endPosition);
    this.#haltSession();
    this.#released = plan.released;
    this.#idle.reset();
    this.#cancelTimer('idle');
    s.paused = true;
    s.buffering = false;
    s.loadingText = null;
    this.#media.setPlaybackState('paused');
    this.#invalidate();
    return true;
  }

  /** Play on a released session: what the server stored decides — this device's position, or an offer of both. */
  async #resumeReleased() {
    const s = this.s;
    const released = this.#released;
    if (!released || this.#resumeBusy || !s.open || !s.session || s.message) return;
    this.#resumeBusy = true;
    this.#intent = 'play';
    s.buffering = true;
    this.#invalidate();
    const choice = await this.#freshChoice(released.position);
    this.#resumeBusy = false;
    if (this.#released !== released || !this.s.open || !this.s.session) return;
    if (releasedPlay(choice) === 'resume') {
      this.#recreate('resume', { position: released.position });
      return;
    }
    this.s.buffering = false;
    this.#offerChoice(choice);
  }

  /** The title's user state as the server has it now (a fresh read, at most STATE_READ_MS), then resumePoint. */
  async #freshChoice(local) {
    const itemId = this.s.session?.itemId;
    let read = null;
    if (Number.isInteger(itemId)) {
      read = await Promise.race([
        store.item(itemId).load({ force: true }).catch(() => null),
        new Promise((resolve) => setTimeout(() => resolve(null), STATE_READ_MS)),
      ]);
    }
    // The Map holds the newest of the read and the events since (an SSE change may be newer than the read).
    return this.#choice(local, (Number.isInteger(itemId) ? userState.get(itemId) : null) ?? read?.userState ?? null);
  }

  #choice(local, stored) {
    return deviceChoice({ local, stored: stored ?? null, ...this.#deviceInputs() });
  }

  /** "Watched on another device": Resume from where it got to there (primary) · Resume here · Back. */
  #offerChoice(choice) {
    const s = this.s;
    s.phase = 'error';
    s.paused = true;
    s.buffering = false;
    s.loadingText = null;
    s.message = this.#cardActions(offerCard({ choice, hasNext: Boolean(s.session?.next) }), ({ position }) => this.#resumeAt(position));
    this.#media.setPlaybackState('paused');
    this.#focusRequest = 'message';
    this.#showControls();
    this.#invalidate();
  }

  #resumeAt(position) {
    this.#intent = 'play';
    this.#recreate('resume', { position });
  }

  /**
   * A user-state change for the playing title: the ended card's resume point follows it; while the viewer has
   * paused, another device's write takes the title over and this device lets its session go (resume-point.js takenOver).
   */
  #onUserState(ids) {
    const s = this.s;
    const itemId = s.session?.itemId;
    if (s.open && Number.isInteger(itemId) && ids?.has?.(itemId)) this.#noteOwnEcho(itemId);
    const action = userStateAction({
      open: s.open, itemId, changed: ids,
      stoppedBy: s.message?.kind === 'ended' ? this.#endedReason : null,
      watch: {
        reporting: Boolean(this.#reporter), released: Boolean(this.#released), paused: s.paused, intent: this.#intent,
        ended: Boolean(s.ended || this.#video.ended), busy: Boolean(this.#stopped || this.#recreating || this.#bridging || this.#reconnecting),
      },
      stored: () => userState.get(itemId),
      local: () => this.#position(),
      own: () => this.#ownPositions(userState.get(itemId)),
      since: this.#since, duration: s.duration, creditsStart: s.session?.markers?.creditsStartSeconds,
    });
    if (action === 'refresh-card') this.#refreshStoppedCard();
    else if (action === 'release') this.#release('takeover');
  }

  /** The "stopped from another device" card again, when what the other device stored changed what it offers. */
  #refreshStoppedCard() {
    const s = this.s;
    const card = this.#stoppedCard(this.#endedReason, this.#endedPosition);
    const current = s.message;
    if (current?.choice === card.choice && current?.text === card.text) return;
    const focused = this.#ui.querySelector('.player-message')?.contains(document.activeElement);
    s.message = card;
    if (focused) this.#focusRequest = 'message'; // the new first action (Resume from where it got to)
    this.#invalidate();
  }

  /** The idle release's timer (resume-point.js createIdleRelease): paused 20 min, or 10 min hidden while paused. */
  #armIdle() {
    const due = this.#idle.dueIn();
    if (due === null || !this.s.open) {
      this.#cancelTimer('idle');
      return;
    }
    this.#timer('idle', () => {
      const left = this.#idle.dueIn();
      if (left === null) return;
      if (left > 0) {
        this.#armIdle();
        return;
      }
      if (this.#intent === 'pause') this.#release('idle');
    }, due);
  }

  /** Hidden / shown: the idle release counts hidden time; back after WAKE_HIDDEN_MS, a paused title may have moved on. */
  #onVisibility() {
    const s = this.s;
    if (!s.open) return;
    if (document.visibilityState === 'hidden') {
      this.#hiddenAt = Date.now();
      this.#idle.hidden();
      this.#armIdle();
      return;
    }
    const hiddenFor = this.#hiddenAt === null ? 0 : Date.now() - this.#hiddenAt;
    this.#hiddenAt = null;
    this.#idle.visible();
    this.#armIdle();
    if (hiddenFor > WAKE_HIDDEN_MS && s.paused && this.#intent === 'pause' && this.#reporter && !this.#released) this.#wakeCheck();
  }

  async #wakeCheck() {
    const gen = this.gen;
    const choice = await this.#freshChoice(this.#position());
    if (gen !== this.gen || choice.kind === 'local' || !this.s.paused || this.#intent !== 'pause') return;
    this.#release('wake');
  }

  // ==== Slow link on a single-variant video (stall-model.js) ===========================================

  /** The picture started waiting: a wait of the link unless a start, a seek, a load or a busy server explains it. */
  #stallWait() {
    const s = this.s;
    const now = performance.now();
    const excused = stallExcused({
      firstFrame: s.firstFrame, seeking: this.#video.seeking, sinceSeekMs: now - this.#seekAt, mediaBusy: now < this.#mediaBusyUntil,
      sinceBusyMs: this.#busy ? now - this.#busy.at : null,
    });
    // A counting wait with no other in the stall window starts a new spell of slowness: the link's reading (a second into
    // it) spans the waits and the playing between them (stall-model.js createGrowthMeter).
    const fresh = this.#stall.tally().ms === 0;
    this.#stall.waitStart({ excused });
    if (fresh && !excused) this.#growth.reset();
    this.#stallTick();
  }

  /** Once a second while the picture waits: is the link slower than the video, and is it a stall worth a cap? */
  #stallTick() {
    const s = this.s;
    const session = s.session;
    // The link became (or stopped being) the cause of the picture's wait (#linkWait): the line follows within a second.
    if (s.open && session && s.buffering && this.#linkWait() !== this.#linkLine) this.#showBusy();
    if (!s.open || !session || !this.#stall.waiting) return;
    const engine = this.#engine;
    // The server is holding the segment the picture waits for (no first byte for SERVER_HOLD_MS: its ~20 s busy hold, a
    // decode it prepares): the server's wait, not the link's, before any 503 has said so.
    if (engine.serverHoldMs >= SERVER_HOLD_MS) this.#stall.excuse('serverHold');
    const step = stallStep({
      session, disarmed: this.#stallDisarmed, released: Boolean(this.#released), asked: this.#stallAsked,
      blocked: Boolean(this.#stopped || this.#bridging || this.#reconnecting || this.#recreating || this.#pending || s.message || this.#qualityBusy),
      measure: () => {
        if (engine.kind === 'native') this.#growth.sample(bufferedEnd(this.#video), { waitingMs: this.#stall.waitAge() });
        return linkThroughput({
          kind: engine.kind, measuredBandwidth: engine.kind === 'hls' ? engine.measuredBandwidth : null, growthRate: this.#growth.rate(),
          bitrate: Number(session.variants?.[0]?.bitrate) || 0,
        });
      },
      stalled: () => this.#stall.stalled(),
    });
    if (step.slow !== this.#stallSlow) {
      this.#stallSlow = step.slow;
      if (s.buffering) this.#showBusy();
    }
    if (step.cap !== null) {
      this.#stallAskTally = this.#stall.tally();
      this.#applyStallCap(step.cap);
    }
  }

  /**
   * PATCH { maxBitrate }: once per title; the toast's Undo and the quality menu's first row lift it. A PATCH that reached
   * no live session (it met a 410 / 404 and the session is being replaced, or the title moved on) asked nothing: the
   * replacement may still ask (else the one ask would be spent on the session being replaced). A refusal of a live
   * session ({ failed }) keeps the ask spent, so a failing server is not asked every second.
   */
  async #applyStallCap(cap) {
    this.#stallAsked = true;
    const gen = this.gen;
    const result = await this.#patch({ maxBitrate: cap }, { lock: () => null });
    if (!result) this.#stallAsked = false;
    if (gen !== this.gen || !result || result.failed) return;
    this.#stallSlow = false;
    this.s.quality = { ...this.s.quality, cap };
    toast('Your connection is slower than this video needs, so its quality was lowered.', {
      id: 'player-stall',
      action: { label: 'Undo', onSelect: () => this.#liftStallCap() },
    });
    this.#invalidate();
  }

  async #liftStallCap() {
    const s = this.s;
    if (!s.open || !s.session || !(Number(s.quality.cap) > 0)) return;
    this.#stallDisarmed = true;
    const gen = this.gen;
    const result = await this.#patch({ maxBitrate: shell.prefs.get().profile?.maxBitrate ?? null }, { lock: () => null });
    if (gen !== this.gen || !result || result.failed) return;
    this.s.quality = { ...this.s.quality, cap: null };
    this.#hud('Quality: Original', { icon: 'sliders' });
    this.#invalidate();
  }

  // ==== Data loads ==================================================================================

  async #loadItem(itemId) {
    try {
      const detail = await store.item(itemId).load({ signal: this.#abort?.signal });
      if (!this.s.open || this.#currentItemId !== itemId || !detail) return;
      this.s.item = detail;
      if (!this.s.duration) this.s.duration = Number(detail.durationSeconds) || 0;
      this.#updateMediaMetadata();
      this.#invalidate();
    } catch {
      /* titles fall back to "Now playing" */
    }
  }

  async #loadServerPrefs() {
    try {
      const prefs = await store.resource('/me/preferences').load({ signal: this.#abort?.signal });
      this.#serverPrefs = prefs ?? null;
      this.s.autoplayNext = prefs?.autoplayNext !== false;
    } catch {
      /* defaults: autoplay on */
    }
  }

  // ==== Trickplay (thumbnails) =======================================================================
  // The manifest is made on demand: its route waits up to 10 s, then answers 503 + Retry-After while the set is still
  // being made (measured: a first play of a 2 h MP4 while a preview encodes, ready 10.5–37 s later). It is retried like
  // subtitles — up to MANIFEST_RETRIES (trickplay.js) more times, honouring Retry-After (1–30 s) — and read again whenever the
  // session's trickplayUrl changes (a PATCH to another version, a recreated session) or a sheet turns out to be gone (a
  // 404: the server replaced the set). 404 on the manifest: this version has no thumbnails (quiet).

  #loadTrickplay(attempt = 0) {
    const s = this.s;
    const url = s.session?.trickplayUrl ?? null;
    this.#cancelTimer('trickplay');
    if (!url) return;
    const gen = this.gen;
    // A newer read (a version PATCH keeps the URL) makes this one's answer stale.
    const read = ++this.#trickplayRead;
    this.#trickplayReadAt = performance.now();
    api.get(url, { signal: this.#abort?.signal }).then((raw) => {
      if (gen !== this.gen || read !== this.#trickplayRead || this.s.session?.trickplayUrl !== url) return;
      const manifest = normalizeManifest(raw);
      if (!manifest) return;
      s.trickplay = manifest;
      forgetFailedSheets(); // a sheet that was gone may be listed again by the new set
      // The sheet holding the resume position (or wherever playback is) decodes first.
      const tile = tileAt(manifest, this.#position());
      if (tile) {
        focusSheet(tile.sheet, sheetGroup(manifest));
        preloadSheet(tile.url, { sheet: tile.sheet, bytes: sheetBytes(manifest), group: sheetGroup(manifest) });
      }
      this.#invalidate();
    }, (error) => {
      if (isAbortError(error) || gen !== this.gen || read !== this.#trickplayRead || this.s.session?.trickplayUrl !== url) return;
      const wait = manifestRetryMs(error, attempt);
      if (wait !== null) this.#timer('trickplay', () => this.#loadTrickplay(attempt + 1), wait);
    });
  }

  /**
   * The session changed (a recreate, a PATCH answer): its thumbnails are read again when their URL, version, timeline or
   * master changed (trickplay.js trickplayChange — a version PATCH keeps the session's URL), and dropped meanwhile when
   * they would show another cut or another zero.
   */
  #trickplayAfter(before, after) {
    const { reread, drop } = trickplayChange(before, after);
    if (drop) {
      this.#cancelTimer('trickplay');
      this.#trickplayRead += 1; // an answer still on its way is for the old version or timeline
      this.s.trickplay = null;
    }
    // Before the first frame #markFirstFrame reads it.
    if (reread && this.s.firstFrame) this.#loadTrickplay();
  }

  /** A sheet failed to decode: the set may be gone (404). Read the manifest again, at most every 20 s. */
  #trickplayGone(url) {
    if (!this.s.trickplay?.sheets.includes(url)) return;
    if (performance.now() - this.#trickplayReadAt < TRICKPLAY_REREAD_MS) return;
    this.#loadTrickplay();
  }

  #applySubtitle(attempt = 0, { vtt = false } = {}) {
    const track = this.s.subtitle;
    this.#cancelTimer('subtitles');
    if (!track || track.imageBased || (!track.url && !track.assUrl)) {
      this.#subtitles.clear();
      this.#clearAss();
      return;
    }
    if (this.#released) return; // the released session's tracks are gone: the next session's are loaded on Play
    // A styled ASS track (or one whose styling the server has not said yet: the script's header tells) is drawn by libass;
    // an unstyled one, or one libass cannot show here, as WebVTT with the viewer's own size and background.
    if (track.assUrl && track.styled !== false && !vtt) {
      if (this.#assUrl === track.assUrl) return;
      this.#showAss(track, attempt);
      return;
    }
    if (this.#assUrl !== null && this.#assUrl !== track.assUrl) this.#clearAss();
    if (!track.url) return;
    if (this.#subtitles.url === track.url) return;
    this.#subtitles.load(track.url, { signal: this.#abort?.signal }).catch((error) => {
      if (isAbortError(error) || this.s.subtitle !== track) return;
      // 503: the server is still converting the track (retry after its Retry-After); 404: it can't
      // be converted at all (a broken or refused file), so retrying would not help.
      if (error?.status === 503 && attempt < 5) {
        this.#timer('subtitles', () => this.#applySubtitle(attempt + 1), Math.min(10, Math.max(1, Number(error.retryAfterSeconds) || 2)) * 1000);
        return;
      }
      toast(error?.status === 404 ? "These subtitles can't be shown." : "Subtitles couldn't be loaded.", { kind: 'error', id: 'player-subs' });
    });
  }

  /** Loads `track`'s ASS script into libass (ass-renderer.js); unstyled or failing → the WebVTT, as any other track. */
  #showAss(track, attempt = 0) {
    this.#clearAss();
    this.#subtitles.clear();
    const controller = new AbortController();
    const signal = this.#abort?.signal;
    signal?.addEventListener('abort', () => controller.abort(), { once: true });
    this.#assLoad = controller;
    this.#assUrl = track.assUrl;
    this.#ass ??= createAssRenderer({ video: this.#video });
    this.#ass.load({ assUrl: track.assUrl, fontsUrl: this.s.session?.subtitleFontsUrl, styled: track.styled, signal: controller.signal })
      .then((result) => {
        if (this.#assLoad !== controller || this.s.subtitle !== track) return;
        this.#assLoad = null;
        if (result?.active) {
          this.s.assSubtitles = true;
          this.#invalidate();
          return;
        }
        this.#assUrl = null;
        this.#applySubtitle(attempt, { vtt: true });
      }, (error) => {
        if (this.#assLoad !== controller) return;
        this.#assLoad = null;
        this.#assUrl = null;
        if (isAbortError(error) || this.s.subtitle !== track) return;
        // The script is still being extracted (503, Retry-After): ask again; anything else shows the WebVTT.
        if (error?.status === 503 && attempt < 5) {
          this.#timer('subtitles', () => this.#applySubtitle(attempt + 1), Math.min(10, Math.max(1, Number(error.retryAfterSeconds) || 2)) * 1000);
          return;
        }
        this.#ass?.clear();
        this.#applySubtitle(attempt, { vtt: true });
      });
  }

  #clearAss() {
    this.#assLoad?.abort();
    this.#assLoad = null;
    this.#assUrl = null;
    this.#ass?.clear();
    if (this.s.assSubtitles) {
      this.s.assSubtitles = false;
      this.#invalidate();
    }
  }

  // ==== Engine & video events ========================================================================

  #bindEngine() {
    const engine = this.#engine;
    engine.on('manifest', ({ qualities }) => {
      this.s.levels = qualities ?? [];
    });
    engine.on('variant', (variantId) => {
      this.s.quality = { ...this.s.quality, playing: variantId };
      if (this.s.stats) this.#refreshStats();
      this.#invalidate();
    });
    engine.on('audio', (index) => {
      if (index !== null) this.s.audioIndex = index;
      this.#invalidate();
    });
    engine.on('healthy', (buffered) => {
      this.#recovery.healthy();
      if (buffered?.type === 'main') this.#mainBufferedAt = performance.now(); // the picture flows (status-model.js playingEndsWait)
      // The wait is over when a fragment of what was waiting buffers: an audio fragment does not end a video wait (the
      // audio rendition flows on while the server prepares the picture), nor the other way round. A master's wait ends with
      // the picture's first fragment (`main`): the master was served and the picture flows (no fragment is of type
      // 'master', so its line and its run would otherwise stay until the element played; and a separate audio rendition's
      // fragment that buffers while the picture still waits must not end the line or restart the preparing card's ten
      // minutes). `from` stays the picture's while its wait is open, whatever answered after it (status-model.js waitFrom:
      // an audio answer after the picture's must not turn `from` into 'audio').
      if (!waitEndedBy(this.#busy?.from ?? null, buffered?.type ?? null)) {
        this.#ensurePlaying();
        return;
      }
      this.#busyRun = null;
      this.#preparingRun = null;
      this.#preparingDue = null;
      this.#noEncoderRun = null; // video flows again: encoding is back
      this.#cancelTimer('preparing');
      this.#clearBusy();
      this.#ensurePlaying();
    });
    engine.on('blocked', () => {
      this.#intent = 'pause'; // autoplay was refused: the viewer has to press play
      this.s.paused = true;
      this.s.firstFrame = true;
      this.s.phase = 'playing';
      this.#showControls();
      this.#invalidate();
    });
    engine.on('error', (error) => this.#onEngineError(error));
    // Every 503 of a segment or init is asked again inside the loader (fragment-loader.js), with its reason.
    engine.on('capacity', (answer) => this.#onCapacityAnswer(answer));
    engine.on('noEncoder', (change) => this.#onNoEncoder(change));
    // Auto left a rung the server can't make right now (capacity-model.js): kept for Playback info and test drivers.
    engine.on('stepDown', (step) => {
      this.#steps.push({ at: Math.round(performance.now()), ...step });
      if (this.#steps.length > 20) this.#steps.shift();
    });
  }

  #steps = [];
  #answers = [];
  // Styled ASS: libass in a worker (ass-renderer.js) draws a track the server marks styled over the video; the
  // WebVTT overlay stays for every other track and as the fallback.
  #ass = null;
  #assUrl = null; // the assUrl of the track the ASS renderer shows (or is loading)
  #assLoad = null; // AbortController of that load // the loader's last capacity answers, for Playback info and test drivers ({ at, level, reason, … })

  /**
   * A segment or init answered `503 capacity` and the loader asks it again. `preparing`: the server decodes
   * from a keyframe minutes back — "Preparing this part of the video… About N s", never the busy card; a wait that keeps
   * the picture waiting PREPARING_CARD_MS (10 min) ends in the card. `busy`, `no_encoder` and no reason: the busy run as
   * before (its card after BUSY_CARD_MS of answers while the picture waits).
   */
  #onCapacityAnswer(answer) {
    const s = this.s;
    if (!s.open || !s.session || this.#stopped) return;
    const at = performance.now();
    this.#answers.push({ at: Math.round(at), level: answer.level, variantId: answer.variantId, kind: answer.kind, init: answer.init,
      reason: answer.reason, readyInSeconds: answer.readyInSeconds, retryAfterSeconds: answer.retryAfterSeconds, polls: answer.polls });
    if (this.#answers.length > 40) this.#answers.shift();
    this.#stall.excuse('capacity'); // the server's wait, not the link's (stall-model.js)
    if (answer.reason === 'preparing') {
      this.#preparingRun ??= at;
      // The picture needs every request being prepared (a rung's init and its segment answer within a moment, with
      // estimates a second or two apart): the line counts down the latest of the estimates still standing.
      const previous = this.#busy?.kind === 'preparing' ? this.#busy : null;
      const left = (busy) => (Number.isFinite(busy?.readyInSeconds) ? busy.readyInSeconds - (at - busy.at) / 1000 : null);
      const standing = previous && at - previous.at < 3000 && previous.url !== answer.url ? left(previous) : null;
      const estimate = Number.isFinite(answer.readyInSeconds) ? Math.max(answer.readyInSeconds, standing ?? -Infinity) : null;
      // The line's figure stops re-anchoring upward once the run's first figure is overrun (status-model.js preparingDue:
      // the server re-anchors its figure on every answer); `from` stays the picture's while its wait is open (waitFrom).
      this.#preparingDue = preparingDue(this.#preparingDue, { at, estimate, runAt: this.#preparingRun });
      this.#busy = { kind: 'preparing', at, readyInSeconds: estimate, reason: 'preparing', from: waitFrom(this.#busy?.from ?? null, answer.kind), url: answer.url, due: this.#preparingDue, runAt: this.#preparingRun };
      this.#notePictureWait(at);
      // Ten minutes of the picture waiting on it — counted from the later of the run's first answer and the picture's wait.
      if (s.buffering && at - Math.max(this.#preparingRun, this.#pictureWaitAt ?? at) >= PREPARING_CARD_MS) {
        this.#haltSession();
        this.#fail({
          title: 'This part of the video is taking too long to prepare',
          text: 'Your Snacks server is still reading the file from far before this point.',
          lowerAvailable: false,
        });
        return;
      }
      this.#showBusy();
      this.#tickPreparing();
      return;
    }
    this.#busy = { kind: 'capacity', at, reason: answer.reason ?? null, from: waitFrom(this.#busy?.from ?? null, answer.kind) };
    this.#busyRun ??= at;
    if (s.buffering && busyCardDue(this.#busyRun, at)) {
      this.#haltSession();
      this.#fail(answer.reason === 'no_encoder'
        ? { title: STATUS.offline.title, text: 'None of its encoders can make this video right now.', lowerAvailable: false }
        : {
          title: "Your Snacks server can't make this video right now",
          text: 'None of its encoders could prepare the next part in time.',
          lowerAvailable: this.#engine.canLowerLevel() || (s.session.variants?.length ?? 0) > 1,
        });
      return;
    }
    this.#showBusy();
  }

  /** Since when the picture waits (s.buffering), read whenever the player renders or hears an answer. */
  #notePictureWait(at = performance.now()) {
    if (this.s.buffering) this.#pictureWaitAt ??= at;
    else this.#pictureWaitAt = null;
  }

  /** The preparing line counts its estimate down once a second while the picture waits for it. */
  #tickPreparing() {
    this.#timer('preparing', () => {
      if (!this.s.open || this.#busy?.kind !== 'preparing') return;
      if (this.s.buffering) this.#showBusy();
      this.#tickPreparing();
    }, 1000);
  }

  /**
   * A rung answered `no_encoder`: the engine removed it and plays on from another one — say which, and keep a
   * lock on the rung that plays now. Nothing else left (`all`): the "encoders offline" card.
   */
  #onNoEncoder({ variantId, to, all, manual }) {
    const s = this.s;
    if (!s.open || !s.session || this.#stopped) return;
    if (all) {
      // Nothing left to play: the session is made again by itself once encoding may be back — as a create
      // the server answers `no_encoder` waits — with the reason and a countdown on screen and Try again offered; after
      // NO_ENCODER_GIVE_UP_MS of it, the card (Try again · Back).
      const now = performance.now();
      const run = this.#noEncoderRun ??= { since: now, attempts: 0 };
      // The session can make nothing now: ended with its position (each re-make is a new session; the old ones must not
      // pile up against the stream limit while encoding stays off).
      const position = this.#position();
      const reporter = this.#reporter;
      this.#reporter = null;
      void reporter?.end(position);
      this.#haltSession();
      if (now - run.since >= NO_ENCODER_GIVE_UP_MS) {
        this.#noEncoderRun = null;
        this.#fail({ title: STATUS.offline.title, text: 'None of its encoders can make this video right now.', lowerAvailable: false });
        return;
      }
      this.#awaitEncoders(run, position);
      return;
    }
    s.removedRungs = [...new Set([...(s.removedRungs ?? []), variantId])];
    const gone = this.#variantLabel(s.session.variants?.find((variant) => variant.id === variantId)) ?? 'This quality';
    const now = this.#variantLabel(s.session.variants?.find((variant) => variant.id === to)) ?? 'another quality';
    if (manual) this.#setQualityState(to);
    toast(`${gone} isn't available right now (no encoder for it is online). Playing ${now}.`, { id: 'player-lower' });
    this.#invalidate();
  }

  /**
   * A busy (503) or unreachable answer hls.js reported (a playlist or the master: segments and inits are answered in the
   * loader, #onCapacityAnswer). A run of 503s that keeps the picture waiting for minutes (a locked rung, the bottom rung, or
   * a cluster where nothing can make it) ends in the card instead of an endless calm line; true when it did. On this path the
   * picture always waits: the server answers a playlist 503 only at a load (variant and audio playlists never answer
   * 503), so the card needs no buffer guard of its own (one could never be reached; the 150 s run is pinned by the master
   * case in player-stall-electron).
   */
  #busyAnswer(kind, { reason = null, readyInSeconds = null } = {}) {
    const s = this.s;
    const at = performance.now();
    // A master's 503 names what its Original's init answered. `preparing`: the server decodes it — the preparing line with
    // its estimate, and the preparing card's ten minutes counted from the picture's wait, never the busy card of a run of
    // 150 s (a master's 503 is not always "busy").
    if (kind === 'capacity' && reason === 'preparing') return this.#masterPreparing(at, readyInSeconds);
    this.#busy = { kind, at };
    this.#stall.excuse('busy'); // the server's wait, not the link's (stall-model.js)
    if (reason === 'no_encoder') this.#busy.reason = reason; // its line and card say the encoders are offline
    if (kind === 'capacity') this.#busyRun ??= at;
    if (kind === 'capacity' && busyCardDue(this.#busyRun, at)) {
      this.#haltSession();
      this.#fail(reason === 'no_encoder'
        ? { title: STATUS.offline.title, text: 'None of its encoders can make this video right now.', lowerAvailable: false }
        : {
          title: "Your Snacks server can't make this video right now",
          text: 'None of its encoders could prepare the next part in time.',
          lowerAvailable: this.#engine.canLowerLevel() || (s.session.variants?.length ?? 0) > 1,
        });
      return true;
    }
    this.#showBusy();
    return false;
  }

  /** A master answered `preparing`: the loader path's preparing rules (#onCapacityAnswer), for a load — on it
   *  the picture always waits. True when the card came. */
  #masterPreparing(at, readyInSeconds) {
    this.#stall.excuse('capacity'); // the server's wait, not the link's
    this.#preparingRun ??= at;
    const estimate = Number.isFinite(readyInSeconds) ? readyInSeconds : null;
    this.#preparingDue = preparingDue(this.#preparingDue, { at, estimate, runAt: this.#preparingRun });
    this.#busy = { kind: 'preparing', at, readyInSeconds: estimate, reason: 'preparing', from: 'master', due: this.#preparingDue, runAt: this.#preparingRun };
    this.#notePictureWait(at);
    if (at - Math.max(this.#preparingRun, this.#pictureWaitAt ?? at) >= PREPARING_CARD_MS) {
      this.#haltSession();
      this.#fail({
        title: 'This part of the video is taking too long to prepare',
        text: 'Your Snacks server is still reading the file from far before this point.',
        lowerAvailable: false,
      });
      return true;
    }
    this.#showBusy();
    this.#tickPreparing();
    return false;
  }

  /** The countdown before the next automatic re-create after `no_encoder` on every rung (#onNoEncoder). */
  #awaitEncoders(run, position) {
    const s = this.s;
    const gen = this.gen;
    let remaining = busyRetryDelay(NO_ENCODER_RETRY_S, run.attempts);
    run.attempts += 1;
    const retry = () => {
      if (gen !== this.gen || !this.s.open) return;
      this.#cancelTimer('capacity');
      s.waitActions = null;
      s.loadingText = null;
      this.#recreate('no_encoder', { position });
    };
    const tick = () => {
      if (gen !== this.gen || !this.s.open) return;
      if (remaining <= 0) {
        retry();
        return;
      }
      s.message = null;
      s.phase = s.firstFrame ? 'playing' : 'loading';
      s.buffering = true;
      s.loadingText = createBusyStatus(remaining, formatWait, 'no_encoder');
      s.announce ??= { id: ++this.#hudId, text: "Your Snacks server's encoders are offline. Playback will try again by itself." };
      remaining -= 1;
      this.#offerWaitActions(retry);
      this.#invalidate();
      this.#timer('capacity', tick, 1000);
    };
    tick();
  }

  #onEngineError(error) {
    const s = this.s;
    if (!s.open || !s.session || this.#stopped) return;
    const decision = this.#recovery.decide(error, { canLowerLevel: this.#engine.canLowerLevel(), method: s.session.method });
    switch (decision.action) {
      case 'ignore':
        return;
      case 'recreate':
        if (decision.reason === 'media') this.#recreate('media');
        else this.#gone(decision.reason);
        return;
      case 'probeGone':
        this.#probeGone();
        return;
      case 'busy':
        // hls.js asks again by itself (recovery.js createRetryRule; Auto may step down, capacity-model.js): say why once
        // the picture waits for it — in the answer's own words when it names them.
        this.#busyAnswer(decision.kind, decision);
        return;
      case 'reconnect':
        this.#reconnect('unreachable');
        return;
      case 'burnInUnavailable':
        this.#burnInUnavailable();
        return;
      case 'resume':
        // hls.js re-attached the media by itself: the element is paused; resume once it is ready.
        this.#markMediaBusy();
        this.#setBuffering(true);
        this.#ensurePlaying();
        return;
      case 'auth':
        // 401: the shell decides (PIN pad → hold → resume here; sign-in closes the player).
        this.#hold({ pin: access.pending?.pin ?? false });
        return;
      case 'startLoad':
        // A master hls.js gave up on after a `503 capacity` (its Original's init not ready within the server's 6 s bound) is
        // a busy answer like any other: the line, the run, its card.
        if (decision.kind === 'capacity' && this.#busyAnswer('capacity', decision)) return;
        s.buffering = true;
        this.#engine.startLoad(decision.delayMs);
        this.#invalidate();
        return;
      case 'recoverMedia':
        this.#markMediaBusy();
        this.#setBuffering(true);
        this.#engine.recoverMedia();
        return;
      case 'swapAudio':
        this.#markMediaBusy();
        this.#setBuffering(true);
        this.#engine.swapAudio();
        return;
      case 'lowerLevel': {
        const variantId = this.#engine.lowerLevel();
        if (variantId) {
          this.#setQualityState(variantId);
          this.#engine.startLoad(0);
          toast(`Switched to ${this.#variantLabel(s.session.variants?.find((variant) => variant.id === variantId)) ?? 'a lower quality'} to keep playing.`, { id: 'player-lower' });
        }
        this.#invalidate();
        return;
      }
      case 'reload': {
        const position = this.#position();
        this.#settle(position);
        this.#markMediaBusy();
        this.#engine.load(s.session, { startPosition: position, audioIndex: s.audioIndex, variantId: s.quality.locked, autoplay: this.#intent === 'play' }).catch(() => {});
        return;
      }
      case 'probeSession': {
        // Direct Play stopped: either the session is gone (→ recreate) or this file can't decode here.
        const reporter = this.#reporter;
        if (!reporter) return;
        reporter.report().then(() => {
          if (this.#reporter === reporter && !reporter.ended) this.#recreate('fallback');
        });
        return;
      }
      case 'fallback':
        this.#recreate('fallback');
        return;
      default:
        this.#fail({
          title: 'Playback stopped',
          text: error.type === 'network' ? "The stream isn't arriving from your server." : "This video couldn't be decoded.",
          lowerAvailable: decision.lowerAvailable || this.#engine.canLowerLevel() || (s.session.variants?.length ?? 0) > 1,
        });
    }
  }

  /**
   * 422 on a segment: the burned-in (image) subtitle can't be made for this stream — terminal for its
   * renditions. Turn it off (a PATCH, which reloads the stream without it) and say so. Without a
   * burned-in subtitle the 422 is something this build can't recover from.
   */
  #burnInUnavailable() {
    const s = this.s;
    if (this.#burnInOff) return;
    if (!s.subtitle?.imageBased) {
      this.#fail({ title: 'Playback stopped', text: "Your Snacks server couldn't prepare this video.", lowerAvailable: this.#engine.canLowerLevel() });
      return;
    }
    this.#burnInOff = true;
    // A segment's 422 carries no sentence hls.js could pass on: the player's own words (recovery.js burnInText).
    toast(burnInText(null, "These subtitles can't be shown right now, so they're off."), { id: 'player-subs' });
    this.#selectSubtitle(null, { done: () => (this.#burnInOff = false) });
  }

  #bindVideo() {
    const video = this.#video;
    const live = () => this.s.open && this.s.session && this.#engine.kind !== null;
    const on = (type, fn) => video.addEventListener(type, (event) => {
      if (live()) fn(event);
    });

    on('loadeddata', () => {
      this.#markFirstFrame();
      this.#ensurePlaying();
    });
    on('playing', () => {
      const s = this.s;
      this.#stall.waitEnd();
      this.#idle.playing();
      this.#cancelTimer('idle');
      this.#mediaBusyUntil = 0; // the load or recovery is over
      s.paused = false;
      s.ended = false;
      // The picture's wait (a 503 for it, nothing of it buffered since, nothing at the playhead) outlives this event: an
      // audio fragment can play the element while the picture is still being prepared — its ring and line stay until
      // the picture's fragment ends the wait ('healthy') or the playhead moves ('timeupdate': #releasePictureHold).
      if (this.#pictureWaitOver()) {
        this.#setBuffering(false);
        this.#clearBusy();
      }
      this.#markFirstFrame();
      this.#media.setPlaybackState('playing');
      this.#scheduleHide();
      this.#invalidate();
    });
    on('play', () => {
      if (this.#released) {
        // Played from outside the player's controls (the Picture-in-Picture window): the session is gone — ask first.
        video.pause();
        this.#resumeReleased();
        return;
      }
      if (this.s.paused) {
        this.s.paused = false;
        this.#reporter?.report();
        this.#invalidate();
      }
    });
    on('pause', () => {
      const mediaBusy = performance.now() < this.#mediaBusyUntil || Boolean(video.error);
      const kind = pauseKind({ intent: this.#intent, held: this.#playbackHeld(), ended: video.ended, mediaBusy });
      if (kind !== 'viewer') {
        // Not the viewer's pause (a decode error, a media reset, a reload): show buffering, not
        // "paused", and resume once the media is ready (intent-model.js).
        if (!video.ended) {
          this.#setBuffering(true);
          this.#ensurePlaying();
        }
        return;
      }
      // A pause nothing of ours made while the viewer wanted playback is the viewer's own, outside the player's
      // controls (closing the Picture-in-Picture window pauses the video): it becomes their wish, so the resume
      // guard never starts again what they just stopped.
      if (this.#intent === 'play' && !this.#playbackHeld()) this.#intent = 'pause';
      this.s.paused = true;
      this.#reporter?.report();
      this.#media.setPlaybackState('paused');
      this.#viewerPaused();
      this.#showControls();
      this.#invalidate();
    });
    on('waiting', () => {
      this.#setBuffering(true);
      this.#stallWait();
      this.#waitingSince ??= performance.now(); // the picture's wait began (status-model.js playingEndsWait)
      this.#maybeSwitch();
    });
    on('seeking', () => {
      this.#seekAt = performance.now();
      this.#waitingSince ??= this.#seekAt;
      this.#pictureHold = null; // a new place: its own wait
      this.#growth.reset(); // the buffer moves: the next counting wait starts a new spell
      this.#stall.excuse('seek');
      this.#setBuffering(true);
      this.#seekReports.seeking();
      this.#maybeSwitch();
    });
    on('seeked', () => {
      this.#seekReports.seeked();
      if (video.readyState >= 3 && this.#pictureWaitOver()) this.#setBuffering(false);
      this.#onTimeUpdate();
      this.#mediaPosition(true);
      this.#ensurePlaying();
    });
    on('canplay', () => {
      if (this.#pictureWaitOver()) this.#setBuffering(false);
      this.#ensurePlaying();
    });
    on('timeupdate', () => {
      this.#releasePictureHold();
      this.#onTimeUpdate();
    });
    on('ended', () => this.#onEnded());
    on('ratechange', () => {
      this.s.rate = video.playbackRate;
      this.#invalidate();
    });
    on('durationchange', () => {
      if (!this.s.duration && Number.isFinite(video.duration)) {
        this.s.duration = video.duration;
        this.#invalidate();
      }
    });
    video.addEventListener('volumechange', () => {
      if (!this.s.open) return;
      this.s.volume = video.volume;
      this.s.muted = video.muted;
      clearTimeout(this.#volumeSave);
      this.#volumeSave = setTimeout(() => {
        shell.prefs.set({ device: { volume: Math.round(video.volume * 100) / 100, muted: video.muted } }).catch(() => {});
      }, 500);
      this.#invalidate();
    });
    video.addEventListener('enterpictureinpicture', (event) => this.#enterPip(event));
    video.addEventListener('leavepictureinpicture', () => this.#leavePip());
  }

  #markFirstFrame() {
    const s = this.s;
    if (s.firstFrame) return;
    s.firstFrame = true;
    s.phase = 'playing';
    // Audible playback has the audio device open, so re-reading its channel count costs ~2 ms.
    if (!this.#video.muted) refreshOutputChannels();
    this.#scheduleHide();
    this.#loadTrickplay();
    this.#mediaPosition(true);
    this.#invalidate();
  }

  /**
   * Whether the element's 'playing' / 'canplay' / a 'seeked' with data ends the picture's wait (status-model.js
   * playingEndsWait). When it does not, the picture's hold begins: the ring and the line stay
   * until the playhead moves or the picture's fragment comes (#releasePictureHold); when it does, the element's wait is over.
   */
  #pictureWaitOver() {
    const video = this.#video;
    const over = playingEndsWait({
      waitedFor: this.#busy?.from ?? null,
      waitAt: this.#waitingSince,
      mainBufferedAt: this.#mainBufferedAt,
      aheadS: this.#engine.kind ? bufferedAhead(video) : 0,
      movedS: this.#pictureHold ? video.currentTime - this.#pictureHold.at : 0,
    });
    if (over) {
      this.#pictureHold = null;
      this.#waitingSince = null;
    } else {
      this.#pictureHold ??= { at: video.currentTime, since: performance.now() };
    }
    return over;
  }

  /** The picture's hold ends once the picture flows: the element's 'playing' work that waited (#pictureWaitOver). */
  #releasePictureHold() {
    if (!this.#pictureHold || this.#video.seeking || !this.#pictureWaitOver()) return;
    this.#setBuffering(false);
    this.#clearBusy();
    this.#invalidate();
  }

  #setBuffering(value) {
    if (value) {
      if (this.s.buffering || this.#timers.has('buffering')) return;
      this.#timer('buffering', () => {
        this.s.buffering = true;
        this.#showBusy();
        this.#timer('long-wait', () => this.#showBusy({ long: true }), LONG_WAIT_MS);
        this.#invalidate();
      }, BUFFERING_DELAY_MS);
      return;
    }
    this.#cancelTimer('buffering');
    this.#cancelTimer('long-wait');
    if (this.s.buffering) {
      this.s.buffering = false;
      this.#invalidate();
    }
  }

  /**
   * While the picture waits, the line under the ring says why: the server answered busy (503) or could not be reached
   * (#busy, recent), or — `long` — the wait has simply gone on (LONG_WAIT_MS) before any answer came; while a restart is
   * bridged with the buffer, the bridge's line once the buffer runs dry. A line another state owns (a create countdown, a
   * held reconnect) is left alone; a buffer that plays on goes without a word.
   */
  #showBusy({ long = false } = {}) {
    const s = this.s;
    if (!s.open || !s.session) return;
    const text = busyLine({
      buffering: s.buffering,
      blocked: Boolean(s.message) || this.#reconnecting || this.#stopped,
      current: s.loadingText,
      own: this.#busyText,
      bridge: this.#bridging?.status ?? null,
      busy: this.#busy,
      now: performance.now(),
      long,
      slow: this.#stallSlow,
      link: this.#linkLine = this.#linkWait(),
    });
    if (!text) return;
    // A countdown (the preparing line) is visual: screen readers hear the line once per kind of wait.
    if (text !== STATUS.wait && this.#busyText?.title !== text.title) s.announce = { id: ++this.#hudId, text: spoken(text) };
    s.loadingText = text;
    this.#busyText = text;
    // A server that doesn't answer (or a wait with no answer at all): after WAIT_ACTIONS_MS on screen, "Try now"
    // stops waiting out hls.js's retries and asks the server at once (a reconnect: GET /server every ~2 s). An encoder
    // queue (503) is already being asked; a bridged restart has its own.
    // Nor while the server answers that it prepares the segment, or that no encoder is online (a fresh session would only
    // start that decode again), nor while the link is the cause: Back alone there (status-model.js busyWaitActions), so
    // even minutes of a preparing wait still offer a way out.
    const offer = busyWaitActions({ line: text, busy: this.#busy, bridging: Boolean(this.#bridging) });
    if (offer) {
      this.#offerWaitActions(offer === 'back' ? null : () => {
        if (!this.s.open || !this.s.session || this.#stopped) return;
        if (this.#busy?.kind === 'unreachable') this.#reconnect('unreachable');
        else this.#recreate('retry'); // a wait with no answer: a fresh session at the position
      });
    }
    this.#invalidate();
  }

  /**
   * The link's part in the picture's wait (stall-model.js linkBound): the main fragment in
   * flight has its first byte — the server answered — and its bytes trickle in slower than its rung: 'lower' when Auto has
   * a lower rung to go to, 'slow' when it has none (a locked rung, the bottom one); null otherwise (no fragment in flight,
   * no answer yet: the server's wait).
   */
  #linkWait() {
    const load = this.#engine.mainLoad;
    const was = this.s.buffering && this.#linkLine !== null;
    if (!linkBound(load, { was })) return null;
    return (load ? load.lower : this.#linkLine === 'lower') ? 'lower' : 'slow';
  }

  /** Segments flow again: the busy line goes (only the one #showBusy put up), with its "Try now · Back". */
  #clearBusy() {
    this.#busy = null;
    this.#linkLine = null; // the next wait judges its own link
    this.#cancelTimer('long-wait');
    if (this.#busyText && this.s.loadingText === this.#busyText) {
      this.s.loadingText = null;
      if (!this.#reconnecting && !this.#bridging) this.#clearWait();
      this.#invalidate();
    }
    this.#busyText = null;
  }

  /** Start position of a (re)load: the clock reports it until the video actually gets there. */
  #settle(target) {
    this.#settleTarget = target;
    this.#knownPosition = target;
  }

  #position() {
    const video = this.#video;
    const t = video.currentTime;
    if (this.#engine.kind && video.readyState > 0 && Number.isFinite(t)) {
      if (this.#settleTarget === null || Math.abs(t - this.#settleTarget) < 15) {
        this.#settleTarget = null;
        this.#knownPosition = t;
      }
    }
    return this.#knownPosition;
  }

  #snapshot() {
    const s = this.s;
    return {
      positionSeconds: this.#position(),
      state: s.paused ? 'paused' : s.buffering || this.#video.seeking ? 'buffering' : 'playing',
      variantId: this.#engine.kind === 'hls' ? this.#engine.playingVariantId : null,
      bufferedSeconds: this.#engine.kind ? bufferedAhead(this.#video) : 0,
    };
  }

  #onTimeUpdate() {
    const s = this.s;
    const session = s.session;
    if (!session) return;
    if (this.#pending) this.#maybeSwitch();
    const t = this.#position();
    const skip = skipIntroTarget(session.markers, t);
    const start = upNextStart(session.markers, s.duration);
    if (s.upNextDismissed && start !== null && t < start - 5) s.upNextDismissed = false;
    const overlay = endOverlay({ t, duration: s.duration, markers: session.markers, hasNext: Boolean(session.next), dismissed: s.upNextDismissed });
    let changed = false;
    if (skip !== s.skipIntro) {
      if (skip !== null && s.skipIntro === null && !s.controls && keyboardModality()) this.#focusRequest = 'skip';
      s.skipIntro = skip;
      changed = true;
    }
    if (overlay !== s.endOverlay) {
      if (overlay === 'up-next' && keyboardModality()) this.#focusRequest = 'upnext';
      if (overlay === 'up-next') this.#prefetchNext(session.next); // the carried tracks' next title (track-carry.js)
      s.endOverlay = overlay;
      changed = true;
    }
    // The countdown runs only while the card shows, autoplay is on and nothing paused it.
    if (overlay === 'up-next' && s.autoplayNext && !this.#countdown && !s.stillWatching && !s.paused) {
      this.#countdown = createCountdown();
      this.#countdownLast = performance.now();
      s.countdown = { remaining: this.#countdown.remaining, fraction: 0 };
      changed = true;
    } else if (overlay !== 'up-next' && this.#countdown) {
      this.#countdown = null;
      s.countdown = null;
      changed = true;
    }
    if (changed) this.#invalidate();
    this.#mediaPosition(false);
  }

  #onEnded() {
    const s = this.s;
    this.#intent = 'pause'; // the title finished; the next one (autoplay or a choice) starts playing again
    s.ended = true;
    s.paused = true;
    this.#reporter?.report();
    if (s.session?.next) {
      if (s.stillWatching) return;
      if (s.autoplayNext) {
        this.#autoNext();
        return;
      }
      s.upNextDismissed = false;
      s.endOverlay = 'up-next';
      this.#focusRequest = keyboardModality() ? 'upnext' : null;
      this.#showControls();
      this.#invalidate();
      return;
    }
    // A movie (or the last episode) finished: back to where playback started.
    this.#timer('ended-close', () => this.close(), 600);
  }

  #autoNext() {
    const s = this.s;
    this.#countdown = null;
    s.countdown = null;
    if (this.#gate.shouldAsk()) {
      s.stillWatching = true;
      this.#intent = 'pause';
      this.#idle.paused(); // nobody watching: the session goes after the idle time (resume-point.js)
      this.#armIdle();
      this.#video.pause();
      this.#focusRequest = 'message';
      this.#showControls();
      this.#invalidate();
      return;
    }
    this.#gate.recordAutoplay();
    this.playNext({ auto: true });
  }

  // ==== Frame loop: clock, scrubber, subtitles, countdown ===============================================

  #startFrameLoop() {
    cancelAnimationFrame(this.#raf);
    const frame = (now) => {
      this.#raf = 0;
      if (!this.s.open) return;
      this.#paintTime(false);
      this.#subtitles.update(this.#position());
      this.#tickCountdown(now);
      this.#raf = requestAnimationFrame(frame);
    };
    this.#raf = requestAnimationFrame(frame);
  }

  #paintTime(force) {
    const { scrubber, elapsed, remaining } = this.#refs;
    const t = this.#position();
    if (scrubber && !scrubber.dragging) scrubber.setTime(t);
    const second = Math.floor(t);
    if (!force && second === this.#paintedSecond) return;
    this.#paintedSecond = second;
    const duration = this.s.duration;
    if (elapsed) elapsed.textContent = formatClock(t);
    if (remaining) remaining.textContent = formatClock(-Math.max(0, duration - t));
    if (scrubber) {
      const ranges = this.#video.buffered;
      for (let i = 0; i < ranges.length; i += 1) {
        if (ranges.start(i) <= t + 0.5 && ranges.end(i) >= t) {
          scrubber.setBuffered(ranges.start(i), ranges.end(i));
          return;
        }
      }
      scrubber.setBuffered(t, t);
    }
  }

  #tickCountdown(now) {
    const countdown = this.#countdown;
    const elapsed = now - this.#countdownLast;
    this.#countdownLast = now;
    if (!countdown || this.s.paused || this.s.stillWatching) return;
    const before = countdown.remaining;
    const finished = countdown.tick(elapsed);
    // The countdown bar fills by transform (scaleX of --progress): no layout, no repaint of the card.
    const bar = this.#ui.querySelector('.upnext-progress');
    bar?.style.setProperty('--progress', String(countdown.fraction));
    if (finished) {
      this.#autoNext();
      return;
    }
    if (countdown.remaining !== before) {
      this.s.countdown = { remaining: countdown.remaining, fraction: countdown.fraction };
      this.#invalidate();
    }
  }

  // ==== Rendering =====================================================================================

  #invalidate() {
    if (this.#queued) return;
    this.#queued = true;
    queueMicrotask(() => {
      this.#queued = false;
      this.#render();
    });
  }

  #render() {
    const s = this.s;
    if (!s.open) return;
    this.#notePictureWait();
    const stage = this.#stage;
    stage.dataset.controls = s.controls ? 'visible' : 'hidden';
    stage.dataset.phase = s.phase;
    stage.toggleAttribute('data-paused', s.paused);
    stage.toggleAttribute('data-first-frame', s.firstFrame);
    stage.toggleAttribute('data-subtitles', Boolean(s.subtitle));
    stage.toggleAttribute('data-blocking', Boolean(s.message || s.stillWatching));
    // Toasts live outside the stage (#layer-toast): they read this to clear the control row.
    root.toggleAttribute('data-player-controls', s.controls && !s.pip);
    render(playerTemplate(s, this.h), this.#ui);
    this.#refs = {
      scrubber: this.#ui.querySelector('snacks-scrubber'),
      elapsed: this.#ui.querySelector('.player-time--elapsed'),
      remaining: this.#ui.querySelector('.player-time--remaining'),
    };
    this.#observeControlRow(this.#ui.querySelector('.player-bottom'));
    this.#paintTime(true);
    this.#applyFocusRequest();
  }

  /** Publishes the bottom control row's height as --player-bottom-h on <html> (toasts lift above the row by it). */
  #observeControlRow(element) {
    if (element === this.#controlRow) return;
    this.#controlRowObserver ??= new ResizeObserver(([entry]) => {
      const height = entry.borderBoxSize?.[0]?.blockSize ?? entry.target.getBoundingClientRect().height;
      if (height > 0) root.style.setProperty('--player-bottom-h', `${Math.ceil(height)}px`);
    });
    if (this.#controlRow) this.#controlRowObserver.unobserve(this.#controlRow);
    this.#controlRow = element;
    if (element) this.#controlRowObserver.observe(element);
  }

  #controlRow = null;
  #controlRowObserver = null;

  #applyFocusRequest() {
    const request = this.#focusRequest;
    if (!request) return;
    this.#focusRequest = null;
    const ui = this.#ui;
    const target = request === 'skip' ? ui.querySelector('[data-skip]')
      : request === 'upnext' ? ui.querySelector('.upnext-play')
        : request === 'message' ? ui.querySelector('.player-message [data-autofocus]') ?? ui.querySelector('.player-message button')
          : request === 'wait' ? ui.querySelector('.player-wait-actions [data-autofocus]')
            : request === 'play' ? ui.querySelector('[data-control="play"]') ?? ui.querySelector('[data-control="back"]')
              : null;
    if (target) focusElement(target, { reveal: false });
  }

  // ==== Controls visibility ===========================================================================

  #showControls({ focusPlay = false } = {}) {
    const s = this.s;
    if (!s.controls) {
      s.controls = true;
      this.#invalidate();
    }
    if (focusPlay) {
      this.#focusRequest = 'play';
      this.#invalidate();
    }
    this.#scheduleHide();
  }

  #canHide() {
    const s = this.s;
    return s.firstFrame && !s.paused && !s.popover && !s.dragging && !s.pointerOverChrome && !s.message && !s.stillWatching && !this.#scrub.active;
  }

  #scheduleHide() {
    this.#timer('hide', () => this.#hideControls(), HIDE_AFTER_MS);
  }

  #hideControls(force = false) {
    const s = this.s;
    if (!s.controls) return;
    if (!force && !this.#canHide()) {
      if (!s.paused && !s.message) this.#scheduleHide();
      return;
    }
    s.controls = false;
    // Hidden controls are inert: move focus out first so nothing invisible can be activated. With
    // the keyboard or a remote, a Skip pill or the Up Next card on screen takes it (OK skips / plays next,
    // as on Netflix and Apple TV); otherwise the stage does.
    const active = document.activeElement;
    const offered = keyboardModality() && (s.skipIntro !== null || s.endOverlay !== 'none');
    if (active && this.#ui.querySelector('.player-chrome')?.contains(active)) {
      if (offered) this.#focusRequest = s.endOverlay === 'up-next' ? 'upnext' : 'skip';
      else this.#stage.focus({ preventScroll: true });
    } else if (offered && (active === this.#stage || !this.#stage.contains(active))) {
      this.#focusRequest = s.endOverlay === 'up-next' ? 'upnext' : 'skip';
    }
    this.#invalidate();
  }

  // ==== Keys ============================================================================================

  #focusKind() {
    const active = document.activeElement;
    if (!active || active === this.#stage || !this.#stage.contains(active)) return 'stage';
    if (active.closest('snacks-scrubber')) return 'scrubber';
    if (active.classList.contains('player-volume-slider')) return 'volume';
    if (active.closest('.player-message')) return 'dialog';
    if (active.closest('.upnext, .player-wait, .player-wait-actions')) return 'card';
    if (active.closest('.player-pill')) return 'pill';
    if (active.closest('.player-chrome, .player-stats')) return 'control';
    return 'stage';
  }

  #onKey(event, info) {
    if (info.key === 'Back') return false;
    const s = this.s;
    if (!event.metaKey && !event.ctrlKey && !event.altKey) this.#gate.recordInteraction();
    if (event.key === 'Tab') {
      this.#showControls();
      return false;
    }
    // A wait whose row offers Back alone: the first arrow press focuses Back (never focused by itself: a remote's OK there
    // would quit the film).
    if (waitArrowToBack({ key: event.key, modifiers: event.metaKey || event.ctrlKey || event.altKey, focus: this.#focusKind(), waitActions: s.waitActions, blocking: Boolean(s.message || s.stillWatching) })) {
      const back = this.#ui.querySelector('[data-focus-key="player:wait-back"]');
      if (back) {
        this.#showControls();
        focusElement(back, { reveal: false });
        return true;
      }
    }
    // Before the first frame, a "Try now · Back" row whose Try lost the focus (a pointer click on the stage): the first arrow
    // press focuses Try, the row's entry (on desktop the stage's arrows seek and change the volume, so otherwise no arrow
    // would reach the row — only Tab).
    if (waitArrowToTry({ key: event.key, modifiers: event.metaKey || event.ctrlKey || event.altKey, focus: this.#focusKind(), waitActions: s.waitActions, blocking: Boolean(s.message || s.stillWatching), firstFrame: s.firstFrame })) {
      const tryNow = this.#ui.querySelector('[data-focus-key="player:wait-try"]');
      if (tryNow) {
        this.#showControls();
        focusElement(tryNow, { reveal: false });
        return true;
      }
    }
    const action = playerAction(event, {
      tv: isTv(),
      controlsVisible: s.controls,
      blocking: Boolean(s.message || s.stillWatching),
      focus: this.#focusKind(),
    });
    if (!action) {
      // Unhandled: Enter activates the focused button, arrows move focus (keys.js defaults).
      if (event.key.startsWith('Arrow') || event.key === 'Enter') this.#showControls();
      return false;
    }
    this.#perform(action, event);
    return true;
  }

  #perform(action, event) {
    const s = this.s;
    const [name, argument] = action.split(':');
    const value = Number(argument);
    switch (name) {
      case 'toggle':
        this.#togglePlay({ pulse: true });
        break;
      case 'showControls':
        this.#showControls({ focusPlay: true });
        break;
      case 'scrub':
        this.#scrubPress(value, Boolean(event.repeat), event.timeStamp);
        break;
      case 'seek':
        this.#seekBy(value, { hud: true });
        break;
      case 'volume':
        this.#nudgeVolume(value);
        break;
      case 'mute':
        this.#toggleMute();
        break;
      case 'fullscreen':
        this.#toggleFullscreen();
        break;
      case 'subtitles':
        this.#toggleSubtitles();
        break;
      case 'next':
        if (s.session?.next) this.playNext({ auto: false });
        else this.#hud('No next episode', { icon: 'next' });
        break;
      case 'stats':
        this.#toggleStats();
        break;
      case 'tracks':
        this.#openTracks(null);
        break;
      case 'percent':
        if (s.duration) this.#seekTo((s.duration * value) / 100, { hud: true });
        break;
      case 'speed': {
        const index = SPEEDS.indexOf(this.#video.playbackRate);
        const next = SPEEDS[clamp((index === -1 ? 2 : index) + value, 0, SPEEDS.length - 1)];
        this.#video.playbackRate = next;
        this.#hud(next === 1 ? 'Normal speed' : `Speed ${next}×`, { icon: 'speed' });
        break;
      }
      default:
        break;
    }
  }

  #onBack() {
    const s = this.s;
    if (this.#scrub.active) {
      this.#cancelScrub();
      return true;
    }
    if (s.stats) {
      this.#toggleStats();
      return true;
    }
    if (isTv() && s.controls && !s.paused && !s.message && !s.stillWatching && s.firstFrame) {
      this.#hideControls(true);
      return true;
    }
    this.close();
    return true;
  }

  // ---- Accelerating scrub (←/→ and the remote; commits once, on release) -----------------------------

  #scrubPress(direction, repeat, at) {
    const s = this.s;
    if (!s.session || !s.duration) return;
    this.#cancelTimer('scrub-commit');
    // The key's own time: a held key's speed and a quick tap's run are timed from it (scrub.js).
    const now = Number.isFinite(at) && at > 0 ? at : performance.now();
    const preview = this.#scrub.press(direction, { position: this.#position(), duration: s.duration, repeat, now });
    this.#showControls();
    // The scrubber renders with the controls; paint the preview right after.
    queueMicrotask(() => queueMicrotask(() => this.#refs.scrubber?.setPreview(this.#scrub.active ? this.#scrub.preview : null)));
    this.#refs.scrubber?.setPreview(preview);
    this.#timer('scrub-quiet', () => this.#commitScrub(), QUIET_COMMIT_MS);
  }

  #onKeyUp(event) {
    if ((event.key !== 'ArrowLeft' && event.key !== 'ArrowRight') || !this.#scrub.active) return;
    const delay = this.#scrub.release(isTv() ? TV_TAP_GRACE_MS : 0);
    this.#timer('scrub-commit', () => this.#commitScrub(), delay ?? 0);
  }

  #commitScrub() {
    this.#cancelTimer('scrub-commit');
    this.#cancelTimer('scrub-quiet');
    const target = this.#scrub.commit();
    this.#refs.scrubber?.setPreview(null);
    if (target !== null) this.#seekTo(target);
    this.#scheduleHide();
  }

  #cancelScrub() {
    this.#cancelTimer('scrub-commit');
    this.#cancelTimer('scrub-quiet');
    this.#scrub.cancel();
    this.#refs.scrubber?.setPreview(null);
  }

  // ==== Actions =========================================================================================

  #resume() {
    if (!this.s.session || this.s.message || this.#stopped) return;
    if (this.#released) {
      this.#resumeReleased();
      return;
    }
    this.#intent = 'play';
    this.#video.play()?.catch?.(() => {});
  }

  /** The viewer's pause (keys, click, Media Session / the PiP window): the only pause the player keeps. */
  #pauseByViewer() {
    const s = this.s;
    this.#intent = 'pause';
    if (this.#video.paused && !s.paused) {
      // Paused already by a recovery (no 'pause' event will come): show the viewer's pause now.
      s.paused = true;
      this.#reporter?.report();
      this.#media.setPlaybackState('paused');
      this.#viewerPaused();
      this.#showControls();
      this.#invalidate();
    }
    this.#video.pause();
  }

  /** The viewer paused: the idle release counts from here (resume-point.js), and a wait going on is theirs, not the link's
   *  (a paused download stops at the buffer's limit, so the link's reading starts again at the next counting wait). */
  #viewerPaused() {
    this.#stall.excuse('paused');
    this.#stall.waitEnd();
    this.#growth.reset();
    this.#idle.paused();
    this.#armIdle();
  }

  #togglePlay({ pulse = false } = {}) {
    const s = this.s;
    if (!s.session || s.message || s.stillWatching || this.#stopped) return;
    // The viewer's wish decides, not the element: during a recovery the element is paused while the
    // viewer still wants playback, and a press then means "pause".
    if (this.#intent === 'pause' || this.#video.ended) {
      this.#resume();
      if (pulse) this.#pulse('play');
    } else {
      this.#pauseByViewer();
      if (pulse) this.#pulse('pause');
    }
  }

  /**
   * Playback is held for a reason other than the viewer: a card, "still watching?", a stopped session, a
   * server being waited for, no media.
   */
  /** The player starts a load or a recovery: the element's pauses until it plays again (≤ 15 s) are the media's, and the
   *  buffer is reloaded (the link's reading starts again). */
  #markMediaBusy() {
    this.#mediaBusyUntil = performance.now() + MEDIA_BUSY_MS;
    this.#growth.reset();
  }

  #playbackHeld() {
    const s = this.s;
    return !s.session || this.#engine.kind === null || this.#stopped || this.#reconnecting || Boolean(s.message) || s.stillWatching || s.phase === 'error';
  }

  /**
   * The resume guard (intent-model.js): the viewer wants playback, the element is paused and its media
   * ready → one play(). Called on the element's readiness events, on buffered fragments, after recovery
   * actions and once a second while the player is open.
   */
  #ensurePlaying() {
    const video = this.#video;
    if (!this.s.open) return;
    const now = performance.now();
    const go = shouldResume({
      intent: this.#intent,
      held: this.#playbackHeld(),
      paused: video.paused,
      ended: video.ended,
      readyState: video.readyState,
      bufferAhead: this.#engine.kind ? bufferedAhead(video) : 0,
      pending: this.#playPending,
      sinceAttempt: now - this.#playAttemptAt,
    });
    if (!go) return;
    this.#playPending = true;
    this.#playAttemptAt = now;
    const attempt = video.play();
    const settle = () => {
      this.#playPending = false;
    };
    if (!attempt?.then) {
      settle();
      return;
    }
    attempt.then(settle, (error) => {
      settle();
      // Refused autoplay: the viewer has to press play. AbortError (a newer load interrupted it): the
      // next readiness event tries again.
      if (error?.name === 'NotAllowedError') {
        this.#intent = 'pause';
        this.s.paused = true;
        this.#setBuffering(false);
        this.#invalidate();
      }
    });
  }

  #seekTo(seconds, { hud = false } = {}) {
    const s = this.s;
    if (!s.session || !Number.isFinite(seconds) || this.#stopped) return;
    const from = this.#position();
    const end = Math.max(0, (s.duration || this.#video.duration || 0) - 0.5);
    // Never into the held still before an HLS session's first real picture (engine.firstPicture).
    const target = clamp(seconds, Math.min(this.#engine.firstPicture ?? 0, end), end);
    this.#cancelTimer('ended-close');
    s.ended = false;
    this.#settle(target);
    if (this.#released) {
      // No session: the scrubber moves, and Play starts there.
      this.#released.position = target;
      if (hud) this.#hud(formatClock(target), { icon: target < from ? 'back-ten' : 'forward-ten' });
      this.#showControls();
      this.#paintTime(true);
      return;
    }
    this.#video.currentTime = target;
    if (hud) this.#hud(formatClock(target), { icon: target < from ? 'back-ten' : 'forward-ten' });
    this.#showControls();
    this.#onTimeUpdate();
    this.#paintTime(true);
  }

  #seekBy(delta, { hud = false } = {}) {
    if (!this.s.session) return;
    this.#seekTo(this.#position() + delta);
    if (hud) this.#hud(`${delta < 0 ? '−' : '+'}${Math.abs(delta)} s`, { icon: delta < 0 ? 'back-ten' : 'forward-ten' });
  }

  #setVolume(value) {
    const video = this.#video;
    video.volume = clamp(value, 0, 1);
    if (value > 0 && video.muted) video.muted = false;
  }

  #nudgeVolume(direction) {
    const video = this.#video;
    const current = video.muted ? 0 : video.volume;
    const next = clamp(Math.round((current + direction * 0.05) * 100) / 100, 0, 1);
    this.#setVolume(next);
    if (next === 0) video.muted = false;
    this.#hud(`Volume ${Math.round(next * 100)}%`, { icon: next === 0 ? 'muted' : 'volume', level: next });
  }

  #toggleMute() {
    const video = this.#video;
    video.muted = !video.muted;
    if (!video.muted && video.volume === 0) video.volume = 0.5;
    this.#hud(video.muted ? 'Muted' : `Volume ${Math.round(video.volume * 100)}%`, { icon: video.muted ? 'muted' : 'volume', level: video.muted ? 0 : video.volume });
  }

  #toggleFullscreen() {
    const next = !this.s.fullscreen;
    if (next) this.#enteredFullscreen = true;
    shell.setFullscreen(next).catch(() => {});
  }

  async #togglePip() {
    try {
      if (document.pictureInPictureElement) await document.exitPictureInPicture();
      else await this.#video.requestPictureInPicture();
    } catch {
      toast("Picture in picture isn't available right now.", { id: 'player-pip' });
    }
  }

  #enterPip(event) {
    const s = this.s;
    if (!s.open) return;
    s.pip = true;
    this.#capToPip(event?.pictureInPictureWindow ?? null);
    // Minimise: the app becomes usable while the video plays in its own window.
    root.removeAttribute('data-player-covering');
    root.removeAttribute('data-player-open');
    this.#keysLayer?.pop();
    this.#keysLayer = null;
    this.#layer.toggleAttribute('data-pip', true);
    this.#invalidate();
  }

  #leavePip() {
    const s = this.s;
    s.pip = false;
    this.#uncapPip();
    if (!s.open) return;
    this.#layer.removeAttribute('data-pip');
    root.toggleAttribute('data-player-open', true);
    root.toggleAttribute('data-player-covering', true);
    this.#pushKeysLayer();
    this.#stage.focus({ preventScroll: true });
    this.#showControls();
    this.#invalidate();
  }

  /**
   * Picture-in-Picture: Auto stays at the smallest rung at least as tall as the window in device pixels (quality.js
   * pipCapLevel, kept on the window's resize), so a thumbnail-sized window doesn't keep a 1080p encode busy.
   */
  #capToPip(win) {
    this.#uncapPip();
    if (!win) return;
    const apply = () => this.#engine.setAutoCapHeight((Number(win.height) || 0) * (globalThis.devicePixelRatio || 1));
    win.addEventListener?.('resize', apply);
    this.#pipCap = { win, apply };
    apply();
  }

  #uncapPip() {
    const cap = this.#pipCap;
    this.#pipCap = null;
    cap?.win.removeEventListener?.('resize', cap.apply);
    this.#engine.setAutoCapHeight(null);
  }

  /** The language the viewer reads subtitles in: their subtitle language, else their audio language (null: neither set). */
  #readLanguage() {
    return this.#serverPrefs?.subtitleLanguage ?? this.#serverPrefs?.audioLanguage ?? null;
  }

  /** Whether a forced track may be carried on its own (Settings › Auto-select forced subtitles; on unless turned off). */
  #autoForced() {
    return this.#serverPrefs?.autoForcedSubtitles !== false;
  }

  #toggleSubtitles() {
    const s = this.s;
    const tracks = s.session?.subtitleTracks ?? [];
    if (s.subtitle) {
      s.lastSubtitle = describeSubtitle(s.subtitle);
      this.#carry.subtitle = 'off';
      this.#selectSubtitle(null);
      this.#hud('Subtitles off', { icon: 'captions' });
      return;
    }
    // The viewer's language: their subtitle language, else their audio language, else the language of the audio playing.
    const playingAudio = s.session?.audioTracks?.find((track) => track.index === s.audioIndex)?.language ?? null;
    const language = this.#readLanguage() ?? playingAudio;
    // The last subtitle by what it was (its language, forced, SDH), never by id: ids are per file, and the C key may
    // come on the next episode (track-carry.js).
    const last = s.lastSubtitle ? matchSubtitle(s.lastSubtitle, tracks) : null;
    // Else the preferred kind (Settings › Preferred subtitles) in the subtitle language, then the other kinds there.
    const regular = (track) => !track.forced && !(track.hearingImpaired ?? track.sdh);
    const sdh = (track) => !track.forced && Boolean(track.hearingImpaired ?? track.sdh);
    const forced = (track) => Boolean(track.forced);
    const kinds = { sdh: [sdh, regular, forced], forced: [forced, regular, sdh] }[this.#serverPrefs?.subtitleType] ?? [regular, sdh, forced];
    const preferred = language ? kinds.map((kind) => tracks.find((track) => !track.imageBased && track.language === language && kind(track))).find(Boolean) : null;
    // With a language chosen, only that language: never another one in its place.
    const pick = (last && tracks.find((track) => track.id === last))
      ?? preferred
      ?? (language ? null : tracks.find((track) => !track.imageBased && !track.forced) ?? tracks.find((track) => !track.imageBased) ?? tracks[0]);
    if (!pick) {
      this.#hud(language && tracks.length ? `No ${languageName(language)} subtitles for this title` : 'No subtitles for this title', { icon: 'captions' });
      return;
    }
    this.#carry.subtitle = describeSubtitle(pick);
    this.#selectSubtitle(pick.id);
    this.#hud(`Subtitles: ${pick.label || languageName(pick.language)}`, { icon: 'captions' });
  }

  /** The viewer's choice in the Audio & Subtitles panel: carried to the next title (track-carry.js), then applied. */
  #chooseAudio(index) {
    const track = this.s.session?.audioTracks?.find((candidate) => candidate.index === index);
    if (track) this.#carry.audio = describeAudio(track);
    this.#selectAudio(index);
  }

  #chooseSubtitle(id) {
    const track = id ? this.s.session?.subtitleTracks?.find((candidate) => candidate.id === id) : null;
    this.#carry.subtitle = track ? describeSubtitle(track) : 'off';
    this.#selectSubtitle(id);
  }

  #selectSubtitle(id, { done = null } = {}) {
    const s = this.s;
    const tracks = s.session?.subtitleTracks ?? [];
    const track = id ? tracks.find((candidate) => candidate.id === id) ?? null : null;
    const before = s.subtitle;
    if ((before?.id ?? null) === (track?.id ?? null)) {
      done?.();
      return;
    }
    if (track) s.lastSubtitle = describeSubtitle(track);
    s.subtitle = track;
    this.#invalidate();
    if (before?.imageBased || track?.imageBased) {
      // Image subtitles are burned into the video by the server: a PATCH and a reload. When the server
      // refuses (422 subtitle_burnin_unavailable, or any other failure) the session is unchanged, so
      // the panel goes back to what plays.
      this.#subtitles.clear();
      this.#clearAss();
      this.#patch({ subtitleId: track ? track.id : 'off' }).then((result) => {
        if (result?.failed && this.s.subtitle === track) {
          this.s.subtitle = before;
          this.#applySubtitle();
          this.#invalidate();
        }
      }, () => {}).finally(() => done?.());
      return;
    }
    this.#applySubtitle();
    done?.();
  }

  #selectAudio(index) {
    const s = this.s;
    const track = s.session?.audioTracks?.find((candidate) => candidate.index === index);
    if (!track || index === s.audioIndex) return;
    if (track.inPlaylist !== false && this.#engine.canSwitchAudio(index)) {
      this.#engine.setAudio(index);
      s.audioIndex = index;
      this.#invalidate();
      return;
    }
    this.#patch({ audioIndex: index });
  }

  /**
   * Quality panel choice: { type: 'auto' | 'lock' | 'patch', value } (quality.js qualityMenu), or
   * { type: 'class', value } for a lock queued behind a PATCH.
   */
  #selectQuality(action) {
    const s = this.s;
    const session = s.session;
    if (!session || !action) return;
    // One quality change at a time: a choice made while a PATCH is on its way waits for
    // it (only the latest one), so it is applied to the session that PATCH returns.
    if (this.#qualityBusy) {
      // A rung id belongs to the ladder the panel showed, and the PATCH may answer with another one: a
      // queued lock is kept as its class.
      this.#qualityNext = action.type === 'lock'
        ? { type: 'class', value: qualityForVariant(this.#sized(session), action.value, this.#aspect(session)) }
        : action;
      return;
    }
    if (action.type === 'uncap') {
      this.#liftStallCap();
      return;
    }
    if (action.type === 'patch') {
      this.#requestQuality(action.value);
      return;
    }
    if (action.type === 'class') {
      // A queued lock, now on the session the PATCH returned: its rung of that class, else ask for it.
      const variants = this.#sized(session);
      const aspect = this.#aspect(session);
      const id = variantForQuality(variants, action.value, aspect);
      if (id && qualityForVariant(variants, id, aspect) === action.value) this.#selectQuality({ type: 'lock', value: id });
      else this.#requestQuality(action.value);
      return;
    }
    if (session.method === 'directPlay') return;
    if (action.type === 'auto') {
      this.#engine.setQuality('auto');
      this.#setQualityState(null);
      this.#hud('Quality: Auto', { icon: 'sliders' });
    } else if (this.#engine.setQuality(action.value)) {
      this.#setQualityState(action.value);
      this.#hud(`Quality: ${this.s.quality.lockedLabel}`, { icon: 'sliders' });
    } else {
      // Listed by the session but not by the master hls.js parsed: ask the server for it.
      this.#requestQuality(qualityForVariant(this.#sized(session), action.value, this.#aspect(session)));
      return;
    }
    this.#reporter?.report();
    this.#invalidate();
  }

  /**
   * PATCH {quality}: a lower rung class the session doesn't list, Original when the
   * master lacks it, or Auto to lift a cap the session was created or patched with. The new master's
   * rung of the chosen class is locked once it loads (its id is its height: "536" is a scope film's
   * 720p). One PATCH at a time (#selectQuality queues): a failure restores the last state
   * the server confirmed, and the choice made meanwhile follows once it lands.
   */
  async #requestQuality(quality) {
    this.#qualityBusy = true;
    try {
      await this.#sendQuality(quality);
    } finally {
      this.#qualityBusy = false;
    }
    const next = this.#qualityNext;
    this.#qualityNext = null;
    if (next && this.s.open && this.s.session && !this.#stopped) this.#selectQuality(next);
  }

  #qualityBusy = false;
  #qualityNext = null; // the latest panel choice made while a PATCH was on its way

  async #sendQuality(quality, extra = {}) {
    const s = this.s;
    const gen = this.gen;
    const before = s.quality;
    const pending = quality === 'auto' ? null : quality === 'original' ? 'orig' : quality;
    s.quality = { ...before, auto: !pending, locked: pending, lockedLabel: quality === 'original' ? 'Original' : pending ? `${pending}p` : null, asked: quality };
    const lock = (session) => (quality === 'auto' ? null : variantForQuality(session.variants, quality, this.#aspect(session)));
    // Original over a slow-link cap: the viewer's choice lifts it, and it is never asked for again (stall-model.js).
    const uncap = quality === 'original' && Number(before.cap) > 0;
    if (uncap) this.#stallDisarmed = true;
    const result = await this.#patch({ ...extra, ...(uncap ? { quality, maxBitrate: shell.prefs.get().profile?.maxBitrate ?? null } : { quality }) }, { lock });
    if (gen !== this.gen) return;
    if (!result || result.failed) {
      s.quality = { ...before, playing: s.quality.playing };
      this.#invalidate();
      return;
    }
    // Answered: nothing is asked any more; deferred (no session now), the next one is made with it (#recreate).
    this.s.quality = { ...this.s.quality, requested: quality, cap: uncap ? null : this.s.quality.cap, asked: result.deferred ? this.s.quality.asked : null };
    if (quality === 'original' && !result.reloaded && !result.deferred) toast("Original quality isn't available on this device.", { id: 'player-quality' });
    else this.#hud(quality === 'auto' ? 'Quality: Auto' : `Quality: ${this.s.quality.lockedLabel ?? (quality === 'original' ? 'Original' : `${quality}p`)}`, { icon: 'sliders' });
    this.#invalidate();
  }

  #setQualityState(lock) {
    const variant = lock ? this.s.session?.variants?.find((entry) => entry.id === lock) : null;
    this.s.quality = { ...this.s.quality, auto: !lock, locked: lock ?? null, lockedLabel: this.#variantLabel(variant), asked: null };
  }

  /** The session's variants with the widths the master gave (exact rung shapes for quality.js). */
  #sized(session = this.s.session) {
    return withLevelWidths(session?.variants, this.s.levels);
  }

  /** The source's display aspect for classing rungs (quality.js): the master's rung sizes, else the version's. */
  #aspect(session = this.s.session) {
    return sourceAspect(this.#sized(session), this.s.item, session?.versionId);
  }

  /** "Original", or a rung's class ("1080p" for a scope film's 804-line rung). */
  #variantLabel(variant) {
    if (!variant) return null;
    return variantLabel(withLevelWidths([variant], this.s.levels)[0], this.#aspect());
  }

  #toggleStats() {
    const s = this.s;
    s.stats = !s.stats;
    clearInterval(this.#statsTimer);
    if (s.stats) {
      this.#refreshStats();
      this.#statsTimer = setInterval(() => this.#refreshStats(), 1000);
    }
    this.#invalidate();
  }

  #refreshStats() {
    const s = this.s;
    const session = s.session;
    const variantId = this.#engine.playingVariantId;
    const engineStats = this.#engine.stats();
    s.statsRows = statsRows({
      ...engineStats,
      requests: [...(this.#createRequest ? [this.#createRequest] : []), ...(engineStats.requests ?? [])],
      session,
      method: session?.method,
      variant: session?.variants?.find((variant) => variant.id === variantId) ?? null,
      auto: this.#engine.autoQuality,
      position: this.#position(),
      duration: s.duration,
      rate: this.#video.playbackRate,
      audio: session?.audioTracks?.find((track) => track.index === s.audioIndex) ?? null,
      subtitle: s.subtitle,
    });
    this.#invalidate();
  }

  // ---- Panels ---------------------------------------------------------------------------------------

  #panelOpened(name, panel) {
    this.s.popover = name;
    this.#panel = panel;
    this.#showControls();
    this.#invalidate();
  }

  #panelClosed() {
    this.s.popover = null;
    this.#panel = null;
    this.#scheduleHide();
    this.#invalidate();
  }

  #anchor(id, anchor) {
    return anchor ?? this.#ui.querySelector(`[data-control="${id}"]`);
  }

  #openTracks(anchor) {
    if (!this.s.session) return;
    this.#showControls();
    const open = () => this.#panelOpened('tracks', openTracksPanel({
      container: this.#popovers,
      anchor: this.#anchor('tracks', anchor),
      get: () => this.s,
      onAudio: (index) => this.#chooseAudio(index),
      onSubtitle: (id) => this.#chooseSubtitle(id),
      onClose: () => this.#panelClosed(),
    }));
    // From a hidden UI (remote ↑) the anchor appears after this render.
    if (anchor || this.#ui.querySelector('[data-control="tracks"]')) open();
    else queueMicrotask(() => queueMicrotask(open));
  }

  #openQuality(anchor) {
    if (!this.s.session) return;
    this.#panelOpened('quality', openQualityPanel({
      container: this.#popovers,
      anchor: this.#anchor('quality', anchor),
      get: () => this.s,
      onSelect: (value) => this.#selectQuality(value),
      onClose: () => this.#panelClosed(),
    }));
  }

  #openSpeed(anchor) {
    this.#panelOpened('speed', openSpeedPanel({
      container: this.#popovers,
      anchor: this.#anchor('speed', anchor),
      get: () => this.s,
      onSelect: (rate) => {
        this.#video.playbackRate = rate;
      },
      onClose: () => this.#panelClosed(),
    }));
  }

  // ---- Feedback ---------------------------------------------------------------------------------------

  #hud(text, { icon = null, level = null } = {}) {
    this.s.hud = { id: ++this.#hudId, text, icon, level };
    this.#invalidate();
    this.#timer('hud', () => {
      this.s.hud = null;
      this.#invalidate();
    }, HUD_MS);
  }

  #pulse(kind) {
    this.s.pulse = { id: ++this.#pulseId, kind };
    this.#invalidate();
    this.#timer('pulse', () => {
      this.s.pulse = null;
      this.#invalidate();
    }, 650);
  }

  // ---- Pointer --------------------------------------------------------------------------------------------

  #bindPointer() {
    const stage = this.#stage;
    stage.addEventListener('pointermove', (event) => {
      const { x, y } = this.#pointer;
      this.#pointer = { x: event.clientX, y: event.clientY };
      if (Math.abs(event.clientX - x) + Math.abs(event.clientY - y) < 3) return;
      this.#showControls();
    }, { passive: true });
    stage.addEventListener('pointerdown', () => this.#gate.recordInteraction(), { passive: true });
    stage.addEventListener('pointerover', (event) => {
      const over = Boolean(event.target.closest?.('.player-top, .player-bottom, .player-overlays, .player-stats'));
      if (over !== this.s.pointerOverChrome) this.s.pointerOverChrome = over;
    });
    stage.addEventListener('pointerleave', () => {
      this.s.pointerOverChrome = false;
      if (this.s.controls && this.#canHide()) this.#timer('hide', () => this.#hideControls(), 700);
    });
  }

  #handlers() {
    return {
      close: () => this.close(),
      toggle: () => this.#togglePlay({ pulse: false }),
      seekBy: (delta) => this.#seekBy(delta, { hud: false }),
      seekTo: (seconds) => this.#seekTo(seconds),
      next: () => this.playNext({ auto: false }),
      toggleMute: () => this.#toggleMute(),
      setVolume: (value) => this.#setVolume(value),
      openTracks: (anchor) => this.#openTracks(anchor),
      openQuality: (anchor) => this.#openQuality(anchor),
      openSpeed: (anchor) => this.#openSpeed(anchor),
      togglePip: () => this.#togglePip(),
      toggleFullscreen: () => this.#toggleFullscreen(),
      toggleStats: () => this.#toggleStats(),
      dragChange: (dragging) => {
        this.s.dragging = dragging;
        if (!dragging) this.#scheduleHide();
      },
      sheetGone: (url) => this.#trickplayGone(url),
      surfaceClick: () => {
        if (this.s.message || this.s.stillWatching) return;
        this.#togglePlay({ pulse: true });
        this.#showControls();
      },
      surfaceDoubleClick: () => this.#toggleFullscreen(),
      skipIntro: () => {
        const target = this.s.skipIntro;
        if (target !== null) this.#seekTo(target);
        this.#stage.focus({ preventScroll: true });
      },
      skipCredits: () => this.close(),
      playNext: () => this.playNext({ auto: false }),
      dismissUpNext: () => {
        this.#countdown = null;
        this.s.countdown = null;
        this.s.upNextDismissed = true;
        this.s.endOverlay = 'none';
        this.#stage.focus({ preventScroll: true });
        this.#invalidate();
      },
      continueWatching: () => {
        this.#gate.recordInteraction();
        this.s.stillWatching = false;
        this.playNext({ auto: false });
      },
      stopOther: (entry) => this.#stopOther(entry),
    };
  }

  // ==== Media Session ======================================================================================

  /**
   * OS now-playing card. Media Session only accepts http(s)/data/blob artwork, and the app runs on
   * snacks://, so the poster is fetched once and handed over as a blob: URL (the last one is kept).
   */
  async #updateMediaMetadata() {
    const item = this.s.item;
    if (!item) return;
    const { title, subtitle } = titlesFor(item);
    const episode = item.type === 'episode';
    const meta = { title: episode ? item.title : title, artist: episode ? title : subtitle, album: episode ? subtitle : '' };
    const poster = pickArtwork(item, 'poster') ?? pickArtwork(item, 'thumb');
    const cached = poster && this.#artwork?.key === poster ? [this.#artwork.image] : [];
    this.#media.setMetadata({ ...meta, artwork: cached });
    if (!poster || cached.length) return;
    try {
      const response = await fetch(artUrl(poster, 500), { signal: this.#abort?.signal });
      if (!response.ok) return;
      const blob = await response.blob();
      if (!this.s.open || this.s.item !== item) return;
      this.#releaseArtwork();
      const src = URL.createObjectURL(blob);
      this.#artwork = { key: poster, src, image: { src, sizes: '500x750', type: blob.type || 'image/jpeg' } };
      this.#media.setMetadata({ ...meta, artwork: [this.#artwork.image] });
    } catch {
      /* the card simply has no artwork */
    }
  }

  #artwork = null; // { key, src, image } — blob: URL of the current poster

  #releaseArtwork() {
    if (this.#artwork) URL.revokeObjectURL(this.#artwork.src);
    this.#artwork = null;
  }

  #mediaPosition(force) {
    const now = performance.now();
    if (!force && now - this.#mediaPositionAt < 5000) return;
    this.#mediaPositionAt = now;
    this.#media.setPosition({ duration: this.s.duration, position: this.#position(), playbackRate: this.#video.playbackRate });
  }

  #patchLocalPosition(session, position) {
    // Optimistic resume point for cards; the server's userState.changed (SSE) is authoritative. Only what the server will
    // store: nothing under its 10 s minimum, nothing within 1 s of what it holds already (unchanged), never a
    // completion (the server's rule: 90 % or the credits), and the position as it is, not rounded.
    const duration = Number(session.durationSeconds) || 0;
    const credits = Number(session.markers?.creditsStartSeconds) || Infinity;
    if (!Number.isFinite(position) || position < MIN_RESUME_SECONDS || !duration || position >= duration * 0.9 || position >= credits) return;
    const held = Number(userState.get(session.itemId)?.positionSeconds);
    if (Number.isFinite(held) && Math.abs(held - position) < MOVED_SECONDS) return;
    userState.patch(session.itemId, { positionSeconds: Math.round(position * 1000) / 1000, lastPlayedAt: new Date(Date.now() + this.#clockOffset).toISOString() });
  }

  // ==== Timers ===============================================================================================

  #timer(name, fn, ms) {
    clearTimeout(this.#timers.get(name));
    this.#timers.set(name, setTimeout(() => {
      this.#timers.delete(name);
      fn();
    }, ms));
  }

  #cancelTimer(name) {
    clearTimeout(this.#timers.get(name));
    this.#timers.delete(name);
  }

  #clearTimers(keep = []) {
    for (const [name, id] of this.#timers) {
      if (keep.includes(name)) continue;
      clearTimeout(id);
      this.#timers.delete(name);
    }
  }

  /** Read-only view for test drivers (no credentials live in the renderer). */
  debug() {
    const player = this;
    return Object.freeze({
      get state() {
        return player.s;
      },
      get session() {
        return player.s.session;
      },
      get hls() {
        return player.#engine.hls;
      },
      get engineKind() {
        return player.#engine.kind;
      },
      get position() {
        return player.#position();
      },
      get reporter() {
        return player.#reporter ? { sessionId: player.#reporter.sessionId, lastSent: player.#reporter.lastSent } : null;
      },
      get autoplayStreak() {
        return player.#gate.streak;
      },
      get subtitleCues() {
        return player.#subtitles.cueCount;
      },
      /** When the picture's current run of `preparing` answers began (null: none) — the preparing card's ten minutes count from it. */
      get preparingRun() {
        return player.#preparingRun;
      },
      /** The picture's wait as the element's 'playing' reads it (status-model.js playingEndsWait): the open answer's kind,
       *  the hold ({ at, since } or null), the last main fragment and the element's wait start; the run's promise
       *  (status-model.js preparingDue); the link's part (#linkWait) and Auto's seeded first rung (link-memory.js). */
      get pictureWait() {
        return {
          from: player.#busy?.from ?? null, hold: player.#pictureHold ? { ...player.#pictureHold } : null, mainBufferedAt: player.#mainBufferedAt,
          waitingSince: player.#waitingSince, due: player.#preparingDue, link: player.#linkLine, startSeed: player.#engine.startSeed,
          slowStart: player.#engine.slowStart, // the first-fragment watch's step, or null
        };
      },
      /** The capacity step-downs of this title ({ at, from, to, reason, blockMs }, newest last) and the restart bridge. */
      get steps() {
        return [...player.#steps];
      },
      /** This title's reports the server took ({ positionSeconds, at, until, stored, exact, wroteAt }), for test drivers. */
      get taken() {
        return player.#taken.map((report) => ({ ...report }));
      },
      /** The loader's capacity answers of this title ({ at, level, variantId, kind, init, reason, readyInSeconds, … }). */
      get answers() {
        return [...player.#answers];
      },
      get bridge() {
        return { bridging: Boolean(player.#bridging), pending: player.#pending?.session?.sessionId ?? null, reconnecting: player.#reconnecting };
      },
      /** The session let go of while paused ({ reason, position }) and the slow-link cap state. */
      get released() {
        return player.#released ? { ...player.#released } : null;
      },
      get stall() {
        return { slow: player.#stallSlow, asked: player.#stallAsked, askedTally: player.#stallAskTally, disarmed: player.#stallDisarmed, cap: player.s.quality.cap, tally: player.#stall.tally(), throughput: player.#engine.measuredBandwidth, anchored: player.#growth.anchored, current: player.#stall.current, waits: player.#stall.recentWaits() };
      },
      get carry() {
        return { audio: player.#carry.audio, subtitle: player.#carry.subtitle };
      },
      video: player.#video,
    });
  }
}

let instance = null;

/** True once the player exists (index.js answers isOpen()/close() without creating it). */
export function hasPlayer() {
  return instance !== null;
}

/** The single player (created on first use). */
export function getPlayer() {
  if (!instance) {
    instance = new Player();
    // The debug view (session, hls.js, the reporter's verdicts) is for test drivers of unpackaged builds only: a
    // packaged build never defines it.
    if (globalThis.snacks?.unpackaged === true) Object.defineProperty(globalThis, 'snacksPlayerDebug', { value: instance.debug(), configurable: false });
  }
  return instance;
}

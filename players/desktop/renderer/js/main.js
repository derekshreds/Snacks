// Bootstrap: environment → session phase → router; wires keys, focus, SSE, shell events.
//
// Phases (core/session.js): connect | signin | profiles | app. The router guard keeps the app routes
// behind an active profile; phase changes navigate to the matching screen.

import { html, render, nothing } from './core/render.js';
import { api, isAbortError } from './core/api.js';
import { shell } from './core/shell.js';
import { session } from './core/session.js';
import { store } from './core/store.js';
import { createEventStream } from './core/events.js';
import { createRouter } from './core/router.js';
import { routes, skeletonResource, entryTarget, backgroundRouteAllowed } from './core/routes.js';
import { keys, PRIORITY } from './core/keys.js';
import { media } from './core/media.js';
import { libraryStatus } from './core/library-status.js';
import { playability } from './core/playability.js';
import { access, endFacts, ownedHoldPin } from './core/access.js';
import { installViewTransitions } from './core/view-transitions.js';
import { installGamepad } from './core/gamepad.js';
import { installMotionFlag, reducedMotion } from './core/motion.js';
import { applyUiPrefs, migrateUiPrefs, isTv, uiPrefs } from './core/ui-prefs.js';
import { warmDeviceProbes } from './player/device-profile.js';
import { focusFirst, focusElement, restoreFocusState, installFocusEngine, onKeyMove } from './core/focus.js';
import { createNavSound } from './core/nav-sound.js';
import { keysFocusEnv, routerFocus, swapWithFocus } from './core/focus-wiring.js';
import { mountBannerSlot, setBanner, clearBanner } from './components/banner.js';
import { errorState } from './components/empty-state.js';
import { openAuthPad } from './core/auth-pad.js';
import { outcomeOf, padOverPending, askVerdict, padOverRenewal, within, ASK_WAIT_MS } from './core/answer-wait.js';
import { openKeyboard } from './components/tv-keyboard.js';
import { toast } from './components/toast.js';
import { startUpdateNotices } from './core/update-notice.js';
import { mountDock } from './music/index.js';
import './components/topbar.js';

const root = document.documentElement;
const appElement = document.getElementById('app');

// ---- Environment: TV mode / reduced motion before the first paint ----------------------------

function applyDevicePrefs(prefs) {
  root.toggleAttribute('data-tv', Boolean(prefs.device?.tvMode));
  root.toggleAttribute('data-reduce-motion', Boolean(prefs.device?.reduceMotion));
}

// ---- App shell -------------------------------------------------------------------------------

let outlet = null;
let topbar = null;

function renderShell() {
  appElement.replaceChildren(); // drop the static boot splash (lit appends to existing content)
  render(html`
    <div class="scroll-sentinel" aria-hidden="true"></div>
    <div class="app-chrome">
      <snacks-topbar .onSearch=${() => router.navigate('/search')}></snacks-topbar>
      <div class="banner-slot"></div>
    </div>
    <main class="view-outlet" id="view" tabindex="-1"></main>
    <div class="dock-slot"></div>`, appElement);
  outlet = appElement.querySelector('#view');
  topbar = appElement.querySelector('snacks-topbar');
  mountBannerSlot(appElement.querySelector('.banner-slot'));
  mountDock(appElement.querySelector('.dock-slot'));

  // Top bar turns solid once the page scrolls (no scroll handler).
  const sentinel = appElement.querySelector('.scroll-sentinel');
  new IntersectionObserver(([entry]) => root.toggleAttribute('data-scrolled', !entry.isIntersecting)).observe(sentinel);

  // The status banner is an overlay (components/banner.js): it publishes its own height (--banner-h, for focus moves only).
}

// ---- Router ----------------------------------------------------------------------------------


function phaseRoute(phase) {
  if (phase === 'connect') return '/connect';
  if (phase === 'signin') return '/connect?step=signin';
  if (phase === 'profiles') return '/profiles';
  return null;
}

let intendedPath = null;

// Focus restore on back/forward: zone memory and row offsets first (instant), then the current item.
// Content can arrive after mount() resolves (sparse-grid pages load once the restored scroll position
// brings their cells into view), so a key that isn't rendered yet is retried for a moment, as long as
// the user hasn't moved focus away from the initial target.
let pendingFocusRestore = null;

function restoreFocus(state, scope) {
  pendingFocusRestore?.cancel();
  pendingFocusRestore = null;
  if (restoreFocusState(state, scope)) return true;
  const key = typeof state === 'string' ? state : state?.currentKey;
  if (!key) return false;
  let cancelled = false;
  let baseline;
  const started = performance.now();
  const attempt = () => {
    if (cancelled || !scope.isConnected) return;
    baseline ??= document.activeElement; // where the router's initial focus put it
    if (document.activeElement !== baseline || restoreFocusState(key, scope)) return;
    if (performance.now() - started < 3000) requestAnimationFrame(attempt);
  };
  requestAnimationFrame(attempt);
  pendingFocusRestore = { cancel: () => { cancelled = true; } };
  return false; // the router applies the initial focus meanwhile
}

/**
 * Every arrival lands on a real control (never the view outlet), on desktop and TV alike, so the first
 * arrow works at once: the view's [data-autofocus] or its first zone's entry item; a view with no
 * controls focuses its top-bar tab. Whether the highlight shows depends on how the user arrived.
 */
function focusInitial(scope, to) {
  const bare = to?.meta?.chrome === 'bare';
  if (focusFirst(scope)) return;
  const tab = bare ? null : document.querySelector('.topbar-link[aria-current="page"]');
  if (!tab || !focusElement(tab, { reveal: false })) outlet.focus({ preventScroll: true });
}

// Route swaps (plain, with no morph between views) + detail prefetch on hover/focus dwell. While a
// swap runs, focus loss belongs to the router (initial focus / restore), not to focus recovery.
const transitions = installViewTransitions({ store });

// Reduced motion swaps views instantly (no fade to cover a skeleton), so an uncached title page would show its skeleton
// for a frame or more before its content. There the old view stays on screen — still lit, focus untouched — until the
// title's data arrives or 100 ms pass, and the swap goes straight to content. Normal motion is
// unchanged. `reducedMotion()` covers the app setting and the OS preference (html[data-motion]).
// The same hold covers a person page and the episode route, which also draw a skeleton first.
const DETAIL_HOLD_MS = 100;
let swapSeq = 0;
/** A promise to wait on before an uncached title, person or episode page swaps in under reduced motion, else null. */
function holdForDetail(to) {
  if (!reducedMotion()) return null;
  const path = skeletonResource(to?.path);
  if (!path) return null;
  const resource = store.resource(path);
  if (resource.peek() !== undefined) return null;
  // The episode route only resolves its show and replaces itself with the show page: within the same budget load the
  // show too, so that second swap finds it cached rather than holding again or drawing the show's skeleton.
  const episode = /^\/episode\//.test(to.path);
  const loading = resource.load().then((data) => {
    const showId = episode ? data?.grandparent?.id ?? data?.show?.id : null;
    return showId ? store.item(showId).load() : data;
  });
  let timer = 0;
  return Promise.race([
    loading.catch(() => {}),
    new Promise((resolve) => { timer = setTimeout(resolve, DETAIL_HOLD_MS); }),
  ]).finally(() => clearTimeout(timer));
}

async function swap(run, info) {
  keys.noteRouteChange(); // an Enter/Space that opened this route must not also press the new page's autofocus
  const seq = ++swapSeq;
  const hold = holdForDetail(info?.to);
  if (hold) {
    await hold;
    // A newer navigation started while this one waited (its own swap, or a query change handled in place): this one
    // only calls run(), which the router's token makes a no-op — no focus park, no navigating flag.
    if (seq !== swapSeq || (info?.to?.hash && window.location.hash !== info.to.hash)) return run();
  }
  // The old view is about to go: focus waits on the outlet until the new view's initial focus or restore lands.
  return swapWithFocus(outlet, () => transitions.swap(run, info));
}

const router = createRouter({
  routes,
  swap,
  fallback: '/home',
  renderer: {
    render: (template, element) => render(template, element),
    clear: (element) => render(nothing, element),
  },
  createRoot: (to) => {
    const element = document.createElement('div');
    element.className = 'view';
    element.dataset.route = to.name ?? '';
    return element;
  },
  attachRoot: (element) => outlet.replaceChildren(element),
  focus: routerFocus({ restore: restoreFocus, initial: focusInitial }),
  guard: (to) => {
    const phase = session.current.phase;
    if (phase === 'app' || phase === 'booting') return null;
    if (to.meta?.phase === 'any') return null;
    if (to.name && to.name !== 'connect' && to.name !== 'profiles') intendedPath = to.hash.slice(1);
    return phaseRoute(phase);
  },
  onRouteChange: (to, view, ctx) => {
    const chrome = to.meta?.chrome ?? 'app';
    root.dataset.chrome = chrome;
    // Bare routes keep the chrome in the layout (no shift, layout.css) but out of reach of keys and the pointer.
    root.querySelector('.app-chrome')?.toggleAttribute('inert', chrome === 'bare');
    root.dataset.route = to.name ?? '';
    root.dataset.topbar = to.meta?.topbar ?? 'solid';
    if (topbar) topbar.tab = to.meta?.tab ?? null;
    const title = typeof view.title === 'function' ? view.title(ctx) : view.title;
    document.title = title ? `${title} · Snacks Player` : 'Snacks Player';
  },
  onError: (error, ctx) => {
    if (isAbortError(error)) return;
    console.error(error);
    ctx.render(html`<div class="page">${errorState(error, { onRetry: () => router.reload() })}</div>`);
  },
  frame: (fn) => requestAnimationFrame(fn),
});
router.on('ready', () => keys.noteViewReady());
router.on('title', (text) => {
  document.title = text ? `${text} · Snacks Player` : 'Snacks Player';
});
router.on('topbar', (mode) => {
  root.dataset.topbar = mode;
});

// ---- Keys ------------------------------------------------------------------------------------

function isFullscreenPlayback() {
  // Only app-initiated fullscreen counts: element fullscreen, or window fullscreen while the player is up.
  return Boolean(document.fullscreenElement) || (root.hasAttribute('data-player-open') && root.hasAttribute('data-fullscreen'));
}

/** The cursor's tick (core/nav-sound.js): silent while the video player is open, and when Settings › Interface turns it off. */
const navSound = createNavSound({ silent: () => root.hasAttribute('data-player-open') || uiPrefs.get('navigationSounds') === false });

function installKeys() {
  keys.configure({
    // Moves, the caret, Tab wrap, what TV's OK activates on key-up, and the layer return order (core/focus-wiring.js).
    ...keysFocusEnv(),
    isTvMode: isTv,
    isFullscreen: isFullscreenPlayback,
    exitFullscreen: () => {
      if (document.fullscreenElement) document.exitFullscreen().catch(() => {});
      else shell.setFullscreen(false).catch(() => {});
    },
    media,
    openSearch: () => {
      if (session.current.phase === 'app') router.navigate('/search');
    },
    openKeyboard,
  });
  keys.install(window);
  // The base layer: the current view (non-modal, never inert while on top).
  keys.pushLayer({
    name: 'view',
    priority: PRIORITY.VIEW,
    element: appElement,
    modal: false,
    restoreFocus: false,
    onKey: (event) => router.handleKey(event),
    onBack: () => router.handleBack(),
  });
  installFocusEngine({ win: window });
  installGamepad({ isTvMode: isTv });
  // A soft tick for each arrow / remote move of the cursor; none inside the video player (nothing over the film).
  onKeyMove(() => navSound.play());
}

// ---- Server events (SSE) ------------------------------------------------------------------------

// While the media server is switched off the event stream backs off for a minute; the "Reconnecting…"
// banner would only repeat what the Welcome page says. Leaving that page (Try again) reconnects.
let serverDisabled = false;

function showServerDisabled() {
  serverDisabled = true;
  clearBanner('offline');
  if (session.current.phase !== 'app') return;
  const current = router.current;
  // Connect and Who's watching? are the designed ways out of this state (Change server, Switch
  // profile): never bounce the user back from them. (backgroundRouteAllowed is the one check both background routes read.)
  if (!backgroundRouteAllowed(current)) return;
  if (current?.name !== 'welcome' || current.query.state !== 'disabled') {
    router.navigate('/welcome', { query: { state: 'disabled' }, replace: true });
  }
}

const events = createEventStream({
  // Each connection carries the profile it was opened for (auth.revoked speaks for that profile only).
  tag: () => session.current.activeProfileKey,
  onEvent(name, data, { tag } = {}) {
    // A session end that revoked the token says whether the profile has a PIN now. It comes before its auth.revoked,
    // which handleRevoked then answers by it.
    if (name === 'session.ended') access.noteEnd(endFacts(data));
    store.handleEvent(name, data);
    if (name === 'server.disabled') showServerDisabled();
    if (name === 'auth.revoked') handleRevoked(data, tag);
  },
  onOpen({ reconnected }) {
    serverDisabled = false;
    clearBanner('offline');
    if (reconnected) store.revalidateAll();
  },
  onStatus(state) {
    // A PIN prompt for the profile is not a connection problem (the server ended the token, and the
    // stream with it).
    if (state === 'waiting' && session.current.phase === 'app' && !serverDisabled && !authPrompt) {
      setBanner({ id: 'offline', kind: 'warning', icon: 'wifi-off', message: html`<strong>Reconnecting to your server…</strong> Changes made elsewhere will appear when you're back online.` });
    }
  },
  onFatal(code) {
    if (code === 'server_disabled') showServerDisabled();
  },
});

// The user's latest action wins: leaving the picker leaves the PIN-less asks still out — their answers, when they land,
// move nothing (core/session.js abandonAsks: a 200 dropped in the shell, an error not routed). (The guard has run: a
// route that only redirects to the picker is never seen here.)
router.on('change', ({ to }) => {
  if (to?.name !== 'profiles') session.abandonAsks();
});

router.on('change', ({ to }) => {
  // Left the "media server is turned off" page (it found libraries again): reconnect right away.
  if (serverDisabled && to.name !== 'welcome' && session.current.phase === 'app') {
    serverDisabled = false;
    events.restart();
  }
  // A library check that skipped its /welcome route on an 'any'-phase route (the picker, Connect) runs once the user leaves
  // it for the app without a commit (the in-use tile, the picker's Cancel) — nothing else would send Home on to /welcome.
  if (libraryCheckDeferred && to?.meta?.phase !== 'any' && session.current.phase === 'app') checkLibraries();
});

// ---- Library readiness (onboarding states + preparing banner) ----------------------------------

let libraryCheckTimer = null;
let libraryCheckDeferred = false; // (a /welcome route skipped on an 'any'-phase route; checkLibraries is its one writer)

async function checkLibraries() {
  libraryCheckDeferred = false;
  try {
    const data = await store.resource('/libraries').load({ force: true });
    const status = libraryStatus(data);
    if (status.state === 'ready') {
      if (status.scanning) {
        const fraction = status.found ? status.matched / status.found : 0;
        setBanner({
          id: 'library',
          kind: 'info',
          meter: fraction,
          message: html`<strong>Your library is still being prepared.</strong> New titles appear as they're matched.`,
        });
      } else {
        clearBanner('library');
      }
      if (router.current?.name === 'welcome') router.navigate('/home', { replace: true });
    } else if (router.current?.name !== 'welcome' || router.current.query.state !== status.state) {
      // A background route never leaves an 'any'-phase route (the picker, Connect): it would leave the user's pick
      // (router 'change' → abandonAsks) and undo a typed PIN. Deferred: the check runs again when the user leaves it for the app.
      if (!backgroundRouteAllowed(router.current)) {
        libraryCheckDeferred = true;
        return;
      }
      clearBanner('library');
      router.navigate('/welcome', { query: { state: status.state }, replace: true });
    }
  } catch (error) {
    if (error?.code === 'server_disabled') showServerDisabled();
  }
}

store.on('libraryChanged', () => {
  clearTimeout(libraryCheckTimer);
  libraryCheckTimer = setTimeout(checkLibraries, 800);
});

// ---- Phase transitions ---------------------------------------------------------------------------

let activeKey = null;

function enterApp(phaseChanged = false) {
  const key = session.current.activeProfileKey;
  // The user ENTERS the app: a phase change into it, or another profile — not a commit of the profile in use.
  const entered = phaseChanged || key !== activeKey;
  accessEnded = null; // a profile is in use again (signed in again, or another one picked)
  // A PIN prompt left open for another profile (its token ended because this switch happened) is moot: the renewal-slot entry of any
  // other key — its pad, its re-mint — is LEFT, so its answer moves nothing.
  session.leaveRenewal(key);
  // Any commit while the profile is in use (a profile removed under Manage on the in-app picker, a renewal's refresh, a PIN given
  // again on the in-app picker) leaves the route alone (entryTarget: `entered` only).
  if (key !== activeKey) {
    // Fresh profile: drop cached responses and user state, restart the event stream.
    if (activeKey !== null) {
      media.stopAll();
      store.clear();
      playability.clear();
    }
    // A renewal of the previous profile's access still out (handleRevoked's GET /me) no longer
    // concerns anything: its playback just closed, and this profile's first Play must not wait for it.
    access.clear();
    activeKey = key;
    events.restart();
    // Per-profile device prefs (quality, subtitle appearance) belong to the new profile.
    shell.prefs.load().then(applyDevicePrefs, () => {});
  } else if (events.state === 'idle') {
    // Back from the picker with the same profile, unlocked with its PIN after its prompt was
    // cancelled (the stream was stopped then): listen again, and refresh what was cached, since
    // events were missed meanwhile and the profile's limits had changed.
    events.start();
    store.revalidateAll();
  }
  const target = entryTarget({ from: router.current?.name, entered, intendedPath });
  intendedPath = null;
  if (target) router.navigate(target, { replace: true });
  checkLibraries();
}

function leaveApp(state) {
  events.stop();
  if (access.pending) access.drop(); // nothing of the profile plays on
  clearBanner('offline');
  clearBanner('library');
  // The picker with the profile still active (nothing to clear yet) is the only way out that keeps
  // data. Signed out, revoked, cancelled PIN, changed server: nothing of the profile may linger.
  if (state.phase === 'profiles' && state.activeProfileKey) return;
  media.stopAll();
  store.clear();
  playability.clear();
  activeKey = null;
}

let shownPhase = null; // the phase the last commit showed (a commit of the same phase is not an entry)
function onPhase(state) {
  const was = shownPhase;
  shownPhase = state.phase;
  if (state.phase === 'app') {
    enterApp(was !== 'app');
    return;
  }
  if (activeKey !== null) leaveApp(state);
  const target = phaseRoute(state.phase);
  if (!target) return;
  const [path] = target.split('?');
  const current = router.current;
  const alreadyThere = current && current.path === path && (path !== '/connect' || (current.query.step === 'signin') === target.includes('step=signin'))
    // A commit made BEHIND the user (a lock, the cancelled in-use pad's refresh) leaves an open form (/connect: Add profile,
    // Change server) where it is; the picker shows when the user leaves the form (routes.js guard).
    || (state.behind && state.phase === 'profiles' && current?.path === '/connect');
  // Sign-in for an end (this device's sign-in just ended: a 401) carries the expired reason: sign-in shows the one device-end word.
  if (!alreadyThere) router.navigate(state.phase === 'signin' && state.signInReason === 'expired' ? `${target}&reason=expired` : target, { replace: true });
}

// ---- Shell events ----------------------------------------------------------------------------------

let authPrompt = null;
let authPromptKey = null; // the profile the open PIN prompt unlocks
/**
 * The active profile's access ended where no PIN can help:
 * 'device' — this device's sign-in ended (sign in again); 'profile' — the device may no longer use the profile (the picker).
 * Set at once, before any await, so a renewal or a PIN pad still waiting for an answer never opens over the way out; cleared
 * when a profile is in the app again (enterApp).
 */
let accessEnded = null;

/** The profile whose access ended is the one in use (not a profile switched away from). */
function speaksForActive(key) {
  const switching = session.activating;
  if (switching && switching !== key) return false;
  const active = session.current.activeProfileKey;
  return !(key && active && key !== active);
}

/**
 * No PIN can bring the profile's access back (endAccess; one way out at a time): 'device' → sign-in, 'profile' → the picker,
 * with a word on why. An open PIN pad closes (it could not unlock), the player closes, and nothing more is asked with the
 * dead token. Fed by every source that knows: the player's own session end or 410 (`signedOut`), the shell's
 * auth-required (`signedOut`: it read the same end as it passed, or a 401 told it), auth.revoked {device}, and a PIN pad's
 * answer (401 → needs_auth, 403 forbidden).
 */
async function endAccess(kind = 'device', profileKey = session.current.activeProfileKey, { quiet = false, attempt = false } = {}) {
  const next = kind === 'profile' ? 'profile' : 'device';
  // (`attempt`, passed only by the registry's endAccess port, marks an end acted by a LIVE user entry's own attempt on that key —
  // relock's end, or a taken pick's end acted at its commit, including the commit's own read of the profile list finding the profile
  // unlisted or signed out. Such an end lands once with its word even under a latch of its own kind: the duplicate check below is
  // skipped for it alone. The latch is never cleared or changed, and a profile end never downgrades a device latch (that one still
  // returns below). Any other caller under a latch of its own kind returns with nothing done.)
  // (A LIVE attempt's PROFILE end under a DEVICE latch: the user left sign-in for the picker ("Back to profiles", or a sign-in
  // again that lands a multi-profile picker: no enterApp clears the latch) and the profile picked there ended between its take and
  // its commit → its one word on the RE-LISTED picker, as unusableHere lands it (the name read before the refresh drops it). The
  // latch is NOT written: it stays 'device', so later profile ends are still deduped; the device end's landing is not repeated.)
  if (attempt && accessEnded === 'device' && next === 'profile') return unusableHere(session.current.profiles.find((candidate) => candidate.key === profileKey) ?? null);
  if (attempt && accessEnded === next) return landEnd(profileKey, { quiet, escalated: true });
  // The safer end wins: a 'device' end that arrives after a 'profile' one
  // (the player's and the shell's words of one change, or two changes) still takes the user to sign-in — the picker would offer
  // profiles this device can no longer mint; a 'profile' end after a 'device' one changes nothing.
  if (accessEnded === 'device' || accessEnded === next) return;
  const escalated = accessEnded === 'profile';
  accessEnded = next;
  return landEnd(profileKey, { quiet, escalated });
}

/** endAccess's landing, with the latch set (an `attempt` end shares it, the latch untouched; `escalated`: the player was closed already). */
async function landEnd(profileKey, { quiet, escalated }) {
  // Every entry is LEFT (leaveAll): an open PIN pad closes (its continuation leaves the way out to this), `owed` is cleared, and a
  // live un-taken user chain ends through its one closer (the latch is set above, so its close makes no discharge).
  session.leaveAll();
  events.stop();
  if (!escalated) access.drop(); // the player closes: nothing of the profile plays on (once)
  if (accessEnded === 'profile') {
    media.stopAll();
    const name = session.current.profiles.find((candidate) => candidate.key === profileKey)?.displayName;
    // `quiet` (a discharge's profile end): the chain's own end was this profile's word — said once already.
    if (!quiet) toast(`${name ?? 'This profile'} can’t be used on this device any more.`, { kind: 'info', id: 'auth' });
    // (The shell read the device's profiles again: its answer, waited for, no longer lists what this device cannot use.)
    const after = await shell.getState().catch(() => null);
    if (accessEnded !== 'profile') return; // a device end came meanwhile: sign-in took over
    // The shell normally ended the access already (it read the end as it passed); if it still holds it, close the app until
    // the profile is chosen again (its token is dead).
    if (after?.activeProfileKey === profileKey) {
      session.lock(profileKey, after);
      return;
    }
    await session.refresh(null, { behind: true }).catch(() => {});
    if (accessEnded !== 'profile') return;
    if (session.current.phase === 'app') router.navigate('/profiles', { replace: true });
    return;
  }
  if (!quiet) toast('Your session on this device ended. Sign in again to continue.', { kind: 'info', id: 'auth' }); // (quiet: the chain's own landing was sign-in, with its word)
  // The shell's state (who is still signed in here) read straight into sign-in: never a commit back into the app on the way
  // (a shell that still held the dead access would reopen the stream and revalidate with it).
  // (`quiet` suppresses only a DUPLICATE landing, never the first. A discharge's quiet device end means the chain's own 401 ended
  // this login: its landing commits sign-in (views/profiles.js; its read went to the shell before this one). One read later, sign-in
  // committed already → nothing is committed again (a device end lands on sign-in once, with one word); any other screen still
  // lands sign-in here.)
  if (quiet) {
    await shell.getState().catch(() => null);
    if (session.current.phase === 'signin') return;
  }
  await session.refresh('signin').catch(() => session.showSignIn());
}

/**
 * A profile this device may no longer use, met outside an access (a picker's or the boot's PIN pad, a choice of a profile with no
 * PIN): the picker as the shell lists it now (it read the device's profiles again before answering, so the profile is gone from
 * it unless the server still lists it), with a word on why.
 */
function unusableHere(profile) {
  toast(`${profile?.displayName ?? 'This profile'} can’t be used on this device any more.`, { kind: 'info', id: 'auth' });
  session.refresh().catch(() => {}).then(() => {
    if (session.current.phase === 'app') router.navigate('/profiles', { replace: true });
  });
}

/** Where a PIN pad's answer says the user must go instead (null: a PIN may still unlock — show the answer on the pad). */
function noPinCanHelp(error) {
  if (error?.code === 'needs_auth') return 'device'; // the device's sign-in ended (the mint's 401)
  if (error?.code === 'forbidden') return 'profile'; // the device may no longer use the profile (403 forbidden)
  return null;
}

/** A word for a profile other than the one in use: ignored before the dispatcher, so `owed` never takes it. */
function otherKey(key) {
  const active = session.current.activeProfileKey;
  return Boolean(key && active && key !== active);
}

/**
 * The ONE word dispatcher for the profile in use: handleRevoked, renewAccess and handleAuthRequired pass every word for it —
 * 'renew' | 'pin' | 'device' | 'profile' — through session.inUseNeed, which answers its branch: 'ignore' (the key LOCKED, or a
 * renew / PIN word while an end is latched), 'owe' (a user entry is live: the word is merged into `owed` — no pad, no POST, no
 * landing), 'fold' (into the live renewal-slot entry for the key: session.js has acted — its pad, its end — or owes a renew into a
 * discharge whose reply is out) or 'act' (the caller's own step: a new renewal entry in renewAccess, the pad in
 * handleAuthRequired, or endAccess). For 'owe' and 'fold' of a renew or PIN word in phase app it holds the player (access.hold
 * with ownedHoldPin): the player's creates wait (player.js) from the moment the word is owed or folded until restore, drop or
 * clear. main.js is the one module that holds the player: here, in handleAuthRequired and in renewAccess.
 */
function inUseWord(key, word, pinRequired = null) {
  const branch = session.inUseNeed(key, word);
  if ((branch === 'owe' || branch === 'fold') && (word === 'renew' || word === 'pin') && session.current.phase === 'app') {
    access.hold({ pin: ownedHoldPin(word, pinRequired, session.activeProfile?.hasPin) }); // the owed hold: the same PIN rule as renewAccess's own hold
  }
  return branch;
}

/**
 * The pad path for a renewal-slot entry (the `har` port, the dispatcher's acted renewal entry, the renewal's held pad at
 * ASK_WAIT_MS): handleAuthRequired with the entry, the ONE opener and awaiter of in-use pads. When it returns with no pad on the
 * entry (an end landing, the profile locked or no longer in use, the in-use profile's pad already up — its need moot) the entry
 * is LEFT, so none outlives handleAuthRequired padless in the renewal slot: never where its own pad is up, and an entry already
 * left (a newer pick left it, its need owed) stays as it is.
 */
function har(entry, options = {}) {
  void handleAuthRequired({ profileKey: entry.key, pin: true, ...options, entry }).finally(() => { if (!entry.pad && session.isCurrent(entry)) session.leave(entry); });
}

/** A mint for `key` still out: a renewal's PIN-less re-mint FOR that key (renewAccess's `renewing`, until it answers, left or not —
 *  another profile's re-mint is no mint for this one), or the key's own PIN activate (session.activating). */
const mintOut = (key) => renewing?.key === key || session.activating === key;

/**
 * The discharge's held pad (the `discharge` port): when the discharge's leaveSwitch reply is still out ASK_WAIT_MS after it
 * started (never longer than that with nothing usable on screen), a discharge that wants a pad (its PIN label or an owed PIN)
 * gets its HELD pad through handleAuthRequired over the discharge's FINAL outcome (session.js `final`: the reply, then its
 * PIN-less re-mint if one runs). Untouched, `in` dismisses it (the film resumes), `pin` keeps it for the PIN; a PIN typed
 * meanwhile waits for that outcome (sent only on `pin`). The chain's last pad still closing (`after`: the Remove pad mid-submit)
 * is waited for first (at most one pad at a time). If handleAuthRequired declines, the discharge keeps waiting for its reply with
 * no pad, and that reply still settles it (no `har` port leave: the pad is not the discharge's outcome here). Answered in time,
 * left, ended, padded or no pad wanted: nothing.
 */
function heldDischargePad(entry) {
  void within(outcomeOf(entry.closing), ASK_WAIT_MS).then(async (answered) => {
    if (answered) return;
    if (entry.after) await Promise.resolve(entry.after).catch(() => {});
    if (!entry.padWanted || entry.replied || accessEnded || !session.mayMountInUse(entry)) return;
    // (A discharge after a REMOVE chain that sent no mint, still waiting at ASK_WAIT_MS: no pad unless a PIN is owed or a mint for the
    // in-use profile is out. Its film may be held then (a renew owed), but the wait is only the discharge's own reply, and a pad here
    // would only be closed again (a pad is never mounted just to close): the user stays on a usable screen, and the discharge's
    // PIN-less re-mint restores the film at the reply. The reply still settles the discharge: `in` → nothing, a PIN need → the
    // in-use pad, an end → endAccess.)
    if (entry.noMintRemove && !session.owed?.pin && !mintOut(entry.key)) return;
    const pending = outcomeOf(entry.final.then((word) => {
      if (word === 'in') return { ok: true };
      throw Object.assign(new Error('Enter the PIN for this profile.'), { code: 'pin_required' });
    }));
    const held = padOverPending(pending, { decide: askVerdict, send: (pin) => session.activate(entry.key, pin) });
    await handleAuthRequired({ profileKey: entry.key, pin: true, held, entry });
  });
}

/**
 * auth.revoked: `device` — this device's sign-in ended (signed out, revoked,
 * password reset): sign in again. `profile` — only the access token ended (restrictions or PIN
 * changed, another profile activated here, the 12-hour expiry): the next request lets the shell mint a
 * new token silently, or ask for the PIN (`auth-required` → PIN pad). No reason counts as `device`.
 * Playback holds meanwhile (core/access.js) and resumes at the same position once access is back.
 * `streamKey`: the profile the reporting event stream was opened for.
 */
function handleRevoked(data, streamKey = null) {
  // Only the active profile's stream speaks for it. Activating another profile ends the previous
  // profile's token, and its stream may report that before or after the renderer switched: that is
  // not a revocation of the profile now in use.
  // (Nothing is dropped here for a switch in flight — `session.activating`: a word for the profile in use while the user's chain
  // is live is OWED by the dispatcher (inUseWord), and its chain's discharge lands it — never dropped, never a pad over the pick.)
  if (streamKey && streamKey !== session.current.activeProfileKey) return;
  // What the session end just before it said (access.noteEnd): taken here whatever the reason.
  const pinRequired = access.takeHint();
  if (data?.reason !== 'profile') {
    handleAuthRequired({ profileKey: session.current.activeProfileKey, revoked: true });
    return;
  }
  renewAccess({ pinRequired });
}

/** The renewal in flight (a silent one: renewAccess), so auth.revoked and the player's access.require start one. */
let renewing = null;

/**
 * The active profile's access token ended (auth.revoked {profile}, or the player's access.require when that event never
 * came or the server already said how). `pinRequired` — what the server said with the end (null: it did not):
 *   true (the server's own word): the PIN pad at once (activate, with the PIN, mints a new token) — no /me probe, no silent
 *     refresh: both are bound to fail (a 401, then 403 pin_required) for a profile that has just been given a PIN;
 *   false, or not said (whatever the cached `hasPin` label says: the label alone would open a pad for a profile whose PIN
 *     was removed): ONE PIN-less re-authentication at once (shell.reauthenticate), no request bound to meet its 401 first
 *     (no GET /me probe). It is never a renewal: a profile that still has a PIN is answered 403 pin_required (no token) and
 *     the shell says auth-required — the PIN pad (paused playback → the pad); a signed-out device answers auth-required
 *     too — sign-in. A profile LABELLED with a PIN is held as a PIN hold meanwhile (no ring) and gets its pad at
 *     ASK_WAIT_MS if the answer is still out (padOverRenewal — never a frozen frame with no sign); one labelled without a
 *     PIN shows the player's ring, then its held notice;
 *   `signedOut`: no renewal — sign-in or the picker (endAccess).
 * Playback holds meanwhile (core/access.js) and resumes at the same position once access is back.
 */
function renewAccess({ pinRequired = null, signedOut = null, entry = null } = {}) {
  // The server said no new token can be minted here (this device's own session): sign-in or the picker — no
  // PIN pad, no silent mint.
  if (signedOut && session.current.phase === 'app') {
    // (The end passes the dispatcher — owed while the user's chain is live, settled through a live renewal entry of the key with
    // its `quiet`, a duplicate deduped by endAccess's latch — never dropped for a switch in flight.)
    if (inUseWord(session.current.activeProfileKey, signedOut === 'profile' ? 'profile' : 'device') === 'act') endAccess(signedOut);
    return;
  }
  // `entry` (a discharge's one PIN-less re-mint, through the `renew` port) is the registry's own: no dispatcher, no phase guard.
  if (!entry && (session.current.phase !== 'app' || inUseWord(session.current.activeProfileKey, pinRequired === true ? 'pin' : 'renew', pinRequired) !== 'act')) return;
  // (A discharge whose reply installed nothing while access is held runs its re-mint UNDER its own held pad, so the pad that is up
  // may be the entry's own; any other pad still leaves it.)
  if (accessEnded || (authPrompt && authPrompt !== entry?.pad)) { // (an 'act' leaves none of these: the dispatcher owes or folds instead)
    if (entry) session.leave(entry);
    return;
  }
  const key = entry?.key ?? session.current.activeProfileKey;
  // A switch to another profile in flight: the end is the switch's own (the switched-from profile's report in flight meets
  // a 410 too) — its playback closes when the switch commits; renewing it now would re-mint or ask a PIN for whichever
  // profile the shell has active by then. (The dispatcher OWES that word while the user's chain is live; the chain's
  // discharge lands it.)
  // Nothing more is asked with the dead token meanwhile: a reconnecting stream would try a silent refresh first. Drained,
  // not cut: what the server already sent behind the end — its auth.revoked {device} on a server that still pairs
  // `pinRequired` with a device sign-out — still arrives and closes the pad for sign-in.
  events.stop({ drain: true });
  // Only the server's own `pinRequired: true` goes straight to the pad. Not saying (an auth.revoked {profile} with no session end
  // before it) is one PIN-less mint first (the cached `hasPin` alone would open a pad for a profile whose PIN was removed).
  // It is never a renewal: for a profile that still has a PIN the server answers 403 pin_required, the shell keeps no
  // token and says auth-required — the PIN pad (paused playback → the pad).
  if (pinRequired === true) {
    handleAuthRequired({ profileKey: key, pin: true });
    return;
  }
  // A profile the renderer holds as PIN-protected (`hasPin`, not said by the server) is a PIN hold from the first moment — no
  // buffering ring under the pad that may come — while its one PIN-less mint is tried; a mint that works restores it below.
  // Its pad comes at the design wait at the latest (below). A profile held PIN-less has the player's ring and, after
  // HELD_NOTICE_MS, its "Playback paused" notice (player.js #hold / #heldTooLong).
  const pinLabelled = pinRequired === null && Boolean(session.activeProfile?.hasPin);
  access.hold({ pin: pinRequired === null && Boolean(session.activeProfile?.hasPin) });
  // The renewal entry in the renewal slot (later words for the key fold into it; a newer pick leaves it with its need owed) — or
  // the discharge itself for its re-mint.
  const own = entry ?? session.renew(key, { padWanted: pinLabelled });
  const resume = () => {
    if (authPrompt || session.current.phase !== 'app') return;
    events.restart();
  };
  // Another profile activated before the renewal answered: enterApp() has restarted the stream and cleared
  // this renewal; the answer speaks for a profile no longer in use.
  const stillActive = () => session.current.activeProfileKey === key;
  const renewed = () => {
    // The user LEFT this renewal — its pad cancelled (the profile locked: the picker) or the app ended — so its late answer moves
    // nothing: no resume, and no commit that would pull a screen opened since (Add profile, Change server) back to the picker.
    // The picker asks the server again on the re-pick.
    if (!stillActive() || session.current.phase !== 'app') return;
    // A pad is up (the pad over this mint — its dismissal resumes the film, handleAuthRequired's unlocked path).
    const away = Boolean(authPrompt);
    if (!away) resume();
    // The profile list is read again: the shell learnt the PIN is gone (`pinRequired: false`, or the PIN-less mint
    // succeeding) — no "PIN protected" label stays on it.
    void session.refresh().catch(() => {});
    store.revalidateAll(); // what this profile may see can have changed
    if (!away) access.restore();
  };
  // The server said no PIN (`pinRequired: false`), or said nothing — the cached `hasPin` label decides nothing here: one
  // PIN-less mint now (a profile with a PIN after all, or a device signed out, answers auth-required — the PIN pad or
  // sign-in take over; never a token without the PIN). No GET /me probe first: its 401 only led to the same mint, one
  // request and one retry later.
  // (Not ok: the shell said auth-required — the PIN pad or sign-in take over; the stream stays stopped for them.)
  // A later choice of the user's while it was out — the shell then installs nothing and says `superseded` — leaves this token dead:
  // for the pad over it the PIN decides, as for no answer (never a left ask's 'gone', which would refuse every PIN on a pad that stays).
  const answer = shell.reauthenticate().catch((error) => { throw error?.code === 'superseded' ? Object.assign(new Error('Enter the PIN for this profile.'), { code: 'pin_required' }) : error; });
  // session.run passes the answer on only while its entry is still live — a LEFT renewal's answer (a newer pick carried its need,
  // endAccess landed, enterApp left it) moves nothing. Its ONE outcome: in → renewed, the entry ends; {ok: false} → decided by the
  // shell's facts, as answer-wait.js renewalOutcome reads them: the profile listed and signed in → its pad, signed out → a device
  // end, unlisted → a profile end (the shell's own auth-required, folded into the renewal first, makes these idempotent); a
  // failure → a PIN label keeps its pad (fails closed, 0 POST), else the entry ends and the film is restored.
  const task = session.run(own, () => answer).then((value) => {
    if (value?.ok) {
      // (An entry whose outcome is already its pad ignores an {ok: true}: a PIN word folded into a discharge while its re-mint ran
      // made the discharge's held pad its final outcome (`pin`), so the late 200 moves nothing — no renewed, no conclude — and the
      // entry stays live under its pad (one pad, bound to its entry) where endAccess's leaveAll can still close it.)
      if (own.finalOutcome === 'pin' || own.padOutcome) return; // (the renewal entry too: a PIN word folded into it while its mint was out)
      renewed();
      session.conclude(own, 'in');
      return;
    }
    void shell.getState().catch(() => null).then((after) => {
      const listed = after?.profiles?.find((profile) => profile.key === key);
      session.settle(own, !after ? 'pin' : !listed ? 'profile' : listed.remembered === false ? 'device' : 'pin');
    });
  }, (error) => {
    if (error?.code === 'superseded') return;
    if (!stillActive()) return;
    if (own.padWanted) {
      session.settle(own, 'failed');
      return;
    }
    session.conclude(own, 'failed'); // (a failed renewal without a PIN label: the entry ends; the film is restored, its next create meets the 401 path)
    resume(); // a transient failure: the stream retries by itself
    if (!authPrompt) access.restore();
  });
  renewing = task;
  task.finally(() => { if (renewing === task) renewing = null; });
  task.key = key; // (whose re-mint this is: mintOut counts only a mint for that profile)
  // A profile labelled with a PIN: its mint is waited for at most ASK_WAIT_MS, as a pick's ask is (a silent server must not hold a
  // frozen frame with no sign — no ring, no notice, no pad — for the shell call's 15 s; nor does the label alone open the pad at
  // once). Unanswered by then, the pad comes over the mint still out (answer-wait.js padOverRenewal): its PIN waits for that
  // answer, and, untouched, it is dismissed if the mint lets the profile in (the film resumes), takes its way out on a sign-in
  // ended (sign-in) or the profile taken off the device (the picker), and stays for the PIN on pin_required, no answer, 429 or
  // a 5xx. One POST /auth/token out (the mint's), then the PIN's own if it is typed.
  if (pinLabelled) {
    void padOverRenewal(answer, {
      key,
      readState: () => shell.getState(),
      send: (pin) => session.activate(key, pin),
      still: () => session.isCurrent(own) && !own.pad && !authPrompt && !accessEnded && stillActive() && session.current.phase === 'app',
      open: (held) => { har(own, { held }); },
    });
  }
}

async function handleAuthRequired({ profileKey, revoked = false, pin = false, signedOut = null, held = null, entry = null } = {}) {
  const key = profileKey ?? session.current.activeProfileKey;
  // No PIN can help: this device's sign-in ended (auth.revoked {device}; the shell's `signedOut` — it read the end as it
  // passed, or met the 401) or the device may no longer use the profile — straight there, a PIN pad open or opening closed on
  // the way (an open pad must never swallow this end).
  if (revoked || signedOut) {
    // (The end passes the dispatcher — owed while the user's chain is live, settled through a live renewal entry of the key with
    // its `quiet`, a LOCKED key's device end acted when no entry is live — in place of a speaksForActive gate.)
    const end = signedOut === 'profile' ? 'profile' : 'device';
    // (The other-key drop below is excepted for exactly the key of a live TAKEN pick entry — its end is kept on that entry by the
    // dispatcher, and its commit acts it in place of itself.)
    if (otherKey(key) && session.takenPick(key)) { inUseWord(key, end); return; }
    if (!otherKey(key) && inUseWord(key, end) === 'act') endAccess(end, key);
    return;
  }
  // A word with no entry (the shell's auth-required: the server said PIN) passes the dispatcher: owed, folded (session.js opened its
  // pad through the `har` port), ignored — or acted: a new renewal entry for the profile in use, whose pad this is (0 POST).
  if (!entry) {
    if (otherKey(key) || inUseWord(key, 'pin') !== 'act') return;
    har(session.renew(key, { padWanted: true, padAsked: true }), { pin, held }); // (left during the await, it owes its PIN)
    return;
  }
  // `entry` (the `har` port): the registry entry whose pad this is (a discharge settled `pin`). This re-checks it
  // (session.mayMountInUse) before AND after its getState await, before any side effect: left meanwhile (a newer pick carried its
  // PIN need into `owed`), it does nothing. (Every other early return leaves it, through the har wrapper the port in
  // installShellEvents calls.)
  if (entry && !session.mayMountInUse(entry)) return;
  if (authPrompt || accessEnded) return;
  // (No renderer gate on a switch in flight: a `speaksForActive` gate here would drop the shell's only auth-required for the
  // profile in use whenever any switch was out, so a switch that then failed would leave it with neither its access nor its
  // pad. The shell withholds the left profile's 401 while another profile's 200 is parked (electron/auth.cjs
  // handleUnauthorized); any other auth-required is the shell's word on the profile it holds — decided below by the shell's
  // state (`active`), and a pad the switch makes moot is closed by its commit (enterApp).)
  // Locked (its PIN pad was cancelled): the picker asks for the PIN when the profile is chosen again.
  if (key && session.current.locked === key) return;
  // Ask the shell rather than the cached session state: it may have just learned that the profile
  // needs a PIN now (one was added while it was active).
  const fresh = await shell.getState().catch(() => null);
  if (authPrompt || accessEnded) return;
  if (entry && !session.mayMountInUse(entry)) return; // (the second check, before any side effect)
  // Only the active profile's token matters. Switching profiles on this device ends the previous
  // profile's token, and its still-open event stream (or a request in flight) reports that: it
  // must not put that profile's PIN pad over the new profile's app.
  const active = fresh?.activeProfileKey ?? session.current.activeProfileKey;
  if (key && active && key !== active) return;
  // Drained, not cut: an auth.revoked {device} already on its way still arrives and closes the pad.
  events.stop({ drain: true });
  // The stream may have been cut (the server ends it with the token) before it was stopped here.
  clearBanner('offline');
  const profile = (fresh?.profiles ?? session.current.profiles).find((candidate) => candidate.key === key);
  // `pin`: the server said the profile has a PIN now — the shell may not know it yet (it learns it from the PIN's own
  // answer), so its state is not asked to agree. A profile this device is no longer signed in for (its sign-in ended: a
  // 401 made the shell forget it) cannot be unlocked with a PIN: sign-in.
  if (profile && (profile.hasPin || pin) && profile.remembered !== false) {
    // The in-use pad belongs to a RENEWAL-slot entry (one pad per entry, bound to it): auth-pad opens it in one layer, and refuses
    // it while another entry's pad is up. The entry exists before this runs: a new renewal entry made on the dispatcher's 'act',
    // or a discharge through the `har` port.
    const own = entry; // (this never makes an entry of its own)
    // The PIN's answer says no PIN can help (the device signed out: 401 → needs_auth; the profile no longer usable here:
    // 403 forbidden): the pad closes and the user goes where it can — never "Sign in again" on a pad that stays.
    const leave = (error) => {
      const end = noPinCanHelp(error);
      if (!end) return false;
      endAccess(end, profile.key);
      return true;
    };
    // `held`: the pad over a renewal's PIN-less mint still out at the design wait — its PIN waits for that
    // answer (held.submit); untouched, it follows it: in → dismissed AS UNLOCKED (the profile is in without its PIN: the film
    // resumes below — never the cancel path's lock), out → its way out, pin → it stays.
    let inWithoutPin = false;
    const prompt = openAuthPad(own, {
      profile,
      prompt: root.hasAttribute('data-player-open') ? 'Enter your PIN to keep watching'
        : media.active?.kind === 'music' ? 'Enter your PIN to keep listening' : 'Enter your PIN',
      submit: held ? held.submit : (pin) => session.activate(profile.key, pin),
      leave,
      held,
    });
    // openAuthPad refused it (no pad: another entry's pad is up): its PIN need is owed — that chain's discharge opens it — with
    // no hold and none of a cancelled pad's lock-or-picker steps. The event stream WAS stopped and the offline banner cleared above;
    // the stream restarts where the owed need lands: that discharge's pad, unlocked → events.start; a take → enterApp; an end →
    // leaveApp. The Remove's admit path and a padless discharge carry the need as well (forget's un-taken end, the `har` port's
    // settle). Both of those (the stream stop and the banner clear) come after the second mount check above.
    if (!prompt) return;
    authPromptKey = profile.key;
    // Playback halts until the PIN is in (no session create would pass meanwhile); the pad sits
    // above everything, the player included, and takes the keys.
    access.hold({ pin: true });
    authPrompt = prompt;
    held?.follow({ dismiss: () => { inWithoutPin = true; prompt.close(); }, leave, close: () => prompt.close() });
    const unlocked = (await authPrompt.closed) || inWithoutPin;
    authPrompt = null;
    authPromptKey = null;
    if (unlocked) {
      // The PIN's session commit has normally gone through enterApp(), which saw the stream stopped above and opened it
      // again and revalidated the cache: doing both here too would open the stream twice and fetch /home 3–4 times. Only a
      // commit that did not get there (the stream still idle) needs them now.
      if (events.state === 'idle') {
        events.start();
        if (!held) store.revalidateAll(); // (a pad over a renewal: its renewed or the PIN's commit revalidated already — once)
        else if (own?.unrenewed) store.revalidateAll(); // (a discharge's held pad dismissed by `none` — no renewed or commit ran: what the stream missed under it, once)
      }
      access.restore(); // the player picks up where it stopped
      return;
    }
    // Closed because no PIN can help (endAccess): it takes the user to sign-in or the picker.
    if (accessEnded) return;
    access.drop();
    // Closed because another profile became active meanwhile (enterApp): nothing left to do.
    if (session.current.phase === 'app' && session.current.activeProfileKey !== profile.key) return;
    // Cancelled: nothing of this profile plays on (its token is dead; music would only ask again).
    media.stopAll();
    // When the shell still reports the profile active (its token ended server-side, e.g. through
    // auth.revoked), lock it: the app closes (phase → profiles: the picker, its data kept), and
    // choosing the profile there asks for the PIN instead of re-entering the app with the dead token.
    // Otherwise pick up the shell's state (phase → profiles navigates to the picker).
    const after = await shell.getState().catch(() => null);
    // Escape on a profile this device is no longer signed in for (its sign-in ended meanwhile — the shell met the 401, or
    // read the server's sign-out): sign-in, not the picker's PIN pad again.
    if (after?.profiles?.find((candidate) => candidate.key === profile.key)?.remembered === false) {
      endAccess('device', profile.key, { quiet: own?.quietKind === 'device' }); // (the entry's `quiet` counts only for an end of its own kind)
      return;
    }
    if (after?.activeProfileKey === profile.key) {
      session.lock(profile.key, after);
      return;
    }
    await session.refresh(null, { behind: true }).catch(() => {});
    if (session.current.phase === 'app') router.navigate('/profiles', { replace: true });
    return;
  }
  // No PIN to ask (a profile without one whose silent mint was refused, or one this device is no longer signed in for).
  // (A profile the shell no longer LISTS is a profile end — the picker with its one word — never sign-in; a discharge's held pad,
  // asked for while its reply is still out, reads the shell's fresh state here.)
  // (A QUIET discharge's end acted through here says no second word: the discharge's `quiet` lives on the entry.)
  const end = profile ? 'device' : 'profile';
  endAccess(end, key, { quiet: entry?.quietKind === end }); // (`quiet` only for an end of the entry's own kind)
}

function installShellEvents() {
  // The registry's pad port: a discharge whose outcome is the in-use profile's PIN (an owed PIN need — auth-pad's refusal owes it)
  // opens that pad through its one opener and awaiter, handleAuthRequired. `entry` goes with it, for handleAuthRequired's two
  // mount checks. When that returns without a pad on it (an end landing, the profile locked or no longer in use, the in-use
  // profile's pad already up — its need moot) the entry is LEFT, so no discharge outlives it padless in the renewal slot (a
  // commit that keeps the in-use key for a live renewal entry wanting a pad relies on this); never where its own pad is up
  // (`entry.pad`), and an entry already left (a newer pick left it, its need owed) stays as it is.
  session.configure({ har: (entry) => har(entry) });
  // The rest of the registry's ports: the outcome actions of one entry, run by session.js's settle — renewed (the access is back),
  // endAccess (a device or profile end, with the entry's `quiet`), renew (one PIN-less re-mint when a renew is owed and access is
  // held), restore (nothing owed, or a failed reply with no PIN label), refresh (the defensive refresh when nothing is held) — and
  // main.js's end latch, read by the pick registration (the latest action wins), afterUser and inUseNeed.
  session.configure({
    endLatched: () => accessEnded !== null,
    endLatch: () => accessEnded, // (the latch's KIND, read by a press across its lock re-read, views/profiles.js)
    endAccess: (kind, { quiet = false, key, attempt = false } = {}) => { void endAccess(kind, key, { quiet, attempt }); }, // (`key`: a taken pick's own end; `attempt`: a live user entry's own end)
    renew: (entry) => renewAccess({ entry }),
    renewed: (entry) => {
      if (entry.key !== session.current.activeProfileKey || session.current.phase !== 'app') return;
      if (!authPrompt && events.state === 'idle') events.start();
      session.refresh().catch(() => {});
      store.revalidateAll();
      if (!authPrompt) access.restore();
    },
    restore: () => access.restore(),
    refresh: () => session.refresh().catch(() => {}),
    discharge: (entry) => heldDischargePad(entry), // (still waiting for its reply at ASK_WAIT_MS → the held pad over the discharge's final outcome)
  });
  shell.on('auth-required', (event) => handleAuthRequired({ profileKey: event?.profileKey, signedOut: typeof event?.signedOut === 'string' ? event.signedOut : null }));
  // The player asks for access itself (core/access.js require): the server said how, or its auth.revoked never came.
  access.on('require', ({ pinRequired, signedOut }) => renewAccess({ pinRequired, signedOut }));
  shell.on('flush-request', async () => {
    await media.flushAll(2500);
    session.clearSessionOnly(); // after the flush: the music queue's last save must not outlive a session-only sign-in
    shell.flushDone().catch(() => {});
  });
  shell.on('fullscreen', (event) => root.toggleAttribute('data-fullscreen', Boolean(event.value)));
  // "Can't play here" answers depend on the device profile: a Dynamic range change (Always SDR ↔ Match
  // this display) can turn them around, so the detail pages stop repeating them.
  let dynamicRange = shell.prefs.get().device?.dynamicRange ?? 'auto';
  shell.prefs.subscribe((prefs) => {
    applyDevicePrefs(prefs);
    const next = prefs.device?.dynamicRange ?? 'auto';
    if (next !== dynamicRange) {
      dynamicRange = next;
      playability.clear();
    }
  });
}

// API-wide signals: a disabled media server routes to its designed state.
api.onError((error) => {
  if (error.code === 'server_disabled') showServerDisabled();
});

// Aborted loads are expected (navigation); never let them surface as unhandled rejections.
window.addEventListener('unhandledrejection', (event) => {
  if (isAbortError(event.reason)) event.preventDefault();
});

// ---- Boot --------------------------------------------------------------------------------------------

/**
 * The boot's PIN-less ask still out at the design wait for a profile the label says has NO PIN: the picker is up at once (its
 * tile busy while the ask is out — views/profiles.js), not an empty app shell for the shell call's 15 s. The answer, when it
 * lands, does what it would have done in time — in: the app (session.activate committed it); 403 pin_required: the boot pad;
 * forbidden: the word; a sign-in that ended: sign-in — unless
 * the user picked the tile meanwhile (the pick joined the ask: the picker routes its answer). The pad and sign-in only while the
 * picker is still what the user sees; anything else (unreachable): the picker stays, and the tile asks again when picked.
 */
function followBootAsk(waiting, openBootPad) {
  waiting.promise.catch((error) => {
    if (waiting.joined) return;
    const onPicker = () => router.current?.name === 'profiles';
    const code = error?.code; // (an ask the user left rejects `superseded`: no branch below — nothing moves; the user's latest action wins)
    if (code === 'pin_required') {
      if (onPicker()) openBootPad(waiting.profile);
      else session.abandonAsks(waiting.key); // (off the picker: the kept entry is LEFT — never a pad-stage entry with no pad)
    } else if (code === 'forbidden') {
      unusableHere(waiting.profile);
    } else if (code === 'needs_auth' || code === 'unauthorized') {
      session.refresh().catch(() => {}).then(() => { if (onPicker()) session.showSignIn('expired'); });
    }
  });
}

async function boot() {
  if (!shell.available) {
    appElement.replaceChildren();
    render(html`<div class="page">${errorState({ message: 'Open Snacks from its desktop app.' }, { title: 'Snacks needs its desktop app' })}</div>`, appElement);
    root.removeAttribute('data-booting');
    return;
  }
  applyDevicePrefs(await shell.prefs.load());
  installMotionFlag(window); // html[data-motion]: the OS preference or the app's Reduce motion, live
  await migrateUiPrefs(); // earlier builds kept these in localStorage; they are shell device prefs now
  applyUiPrefs(); // html[data-focus-hv]: High-visibility focus
  renderShell();
  installKeys();
  installShellEvents();
  startUpdateNotices(); // "Update ready — Restart" / "… is available" (Settings → Updates keeps them too)

  let pinFor = null;
  let bootEnded = null; // the boot's PIN-less ask said no PIN can help: { kind: 'profile' | 'device', profile }
  // The boot's PIN-less ask still out at the design wait: session.ask's entry { key, profile, promise, joined } — followed
  // below, never asked again.
  let waiting = null;
  try {
    ({ pinFor, ended: bootEnded = null, waiting = null } = await session.boot());
  } catch (error) {
    console.error(error);
    await session.refresh().catch(() => {});
  }
  session.state.subscribe(onPhase);
  // The phase the boot shows: subscribe does not call onPhase on registration (core/emitter.js), and a boot
  // straight into the app sets it up below without onPhase — so a later commit of the same profile is never read as an entry.
  shownPhase = session.current.phase;
  root.removeAttribute('data-booting');

  const phase = session.current.phase;
  if (phase === 'app') {
    activeKey = session.current.activeProfileKey;
    await router.start();
    events.start();
    checkLibraries();
  } else {
    await router.start();
    onPhase(session.current);
    // (Its sign-in ended since — the PIN's 401: sign-in, never a pad that stays. The device may no longer use the
    // profile — 403 forbidden: the picker as the shell lists it now, with a word on why.)
    // `held`: the pad was opened from the cached label while the PIN-less ask is still out — its
    // PIN waits for that answer (answer-wait.js padOverPending: one POST /auth/token out at a time, and a PIN the server no longer
    // wants is never sent), and the pad nobody typed into follows the answer: in (the PIN removed: session.activate committed the
    // app beneath it) → dismissed; forbidden / needs_auth → its way out, as its own PIN's answer would; else it stays. Cancelled, the
    // pad leaves its ask (the user's latest action wins — the answer, when it lands, moves nothing),
    // and a pick of the tile then asks anew; a pick that JOINED the ask (followBootAsk's picker) routes the answer itself.
    // (The parameter keeps the name `pinFor`: the profile the pad unlocks.)
    const openBootPad = (pinFor, held = null) => {
      const padOptions = {
        profile: pinFor,
        submit: held ? held.submit : (pin) => session.activate(pinFor.key, pin),
        leave: (error) => {
          if (error?.code === 'superseded') return true; // the user left the ask (their latest action wins): closed, nothing more
          const end = noPinCanHelp(error);
          if (!end) return false;
          if (end === 'profile') unusableHere(pinFor);
          else session.refresh().catch(() => {}).then(() => session.showSignIn('expired'));
          return true;
        },
      };
      // The boot pad opens over the boot's OWN entry (one pad per entry: `waiting`, kept in its pad stage on pin_required by
      // session.boot), through auth-pad: one layer; cancelled, auth-pad leaves that entry first (its answer still out moves nothing;
      // a pick asks anew — the user's latest action wins).
      const pad = openAuthPad(waiting, { ...padOptions, held });
      if (pad) held?.follow({ dismiss: pad.close, close: pad.close, leave: (error) => !waiting?.joined && padOptions.leave(error) });
      return pad;
    };
    if (pinFor) {
      const ask = waiting ? outcomeOf(waiting.promise) : null;
      openBootPad(pinFor, ask ? padOverPending(ask, { decide: askVerdict, send: (pin) => session.activate(pinFor.key, pin) }) : null);
    } else if (bootEnded?.kind === 'profile') {
      // Its PIN-less ask was answered 403 forbidden: the word, on the picker as the shell lists it now (or
      // sign-in, when the sign-in kept no profile) — never a pad no PIN can unlock.
      unusableHere(bootEnded.profile);
    } else if (bootEnded?.kind === 'device') {
      session.showSignIn('expired'); // the sign-in ended while the app was closed (the ask's 401): sign in again, as the boot pad's 401 does
    } else if (waiting) {
      followBootAsk(waiting, openBootPad);
    }
  }
  // Codec probes once the first screen is up and the app is idle, so the first Play click doesn't do
  // them itself. The audio output device is never opened here (a 110–200 ms task): playback reads its
  // channel count once it is audible.
  setTimeout(() => requestIdleCallback(() => {
    warmDeviceProbes({ preferSdr: shell.prefs.get().device?.dynamicRange === 'sdr' });
    navSound.prepare(); // the tick's WAV and elements: nothing loads, no audio service, until the first tick plays
    // Then the first title's own first-time costs, in idle time (player/warm-start.js): hls.js and the media
    // pipeline, so the first Play after a launch starts as fast as the next ones.
    requestIdleCallback(() => {
      Promise.all([import('./player/warm-start.js'), import('./player/hls-loader.js')])
        .then(([{ warmStart }, { loadHls }]) => warmStart({ loadHls }))
        .catch(() => {});
    }, { timeout: 8000 });
  }, { timeout: 5000 }), 1500);
}

// Read-only handles for test drivers and devtools of UNPACKAGED builds only (no credentials live in the renderer): a packaged
// build never tells its preload `unpackaged` (window.cjs), so it never has them — the same guard as the player's
// snacksPlayerDebug (without it, the router, store, session, events, keys and media would be reachable in packaged builds).
if (globalThis.snacks?.unpackaged === true) {
  Object.defineProperty(globalThis, 'snacksDebug', {
    value: Object.freeze({ router, store, session, events, keys, media }),
    configurable: false,
  });
}

boot();

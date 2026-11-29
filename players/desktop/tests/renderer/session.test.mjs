// Session phases (onboarding), server address entry, library readiness, media hub ownership.
import test from 'node:test';
import assert from 'node:assert/strict';
import { session, phaseFor, normalizeServerUrl, clearProfileData, PROFILE_DATA_KEYS } from '../../renderer/js/core/session.js';
import { createQueueStorage } from '../../renderer/js/music/storage.js';
import { libraryStatus } from '../../renderer/js/core/library-status.js';
import { createMediaHub } from '../../renderer/js/core/media.js';
import { artUrl, artSources, pickArtwork, ambientVars, snapWidth } from '../../renderer/js/core/images.js';

const profile = (key) => ({ key, displayName: key, hasPin: false, remembered: true });

test('phaseFor: connect → signin → profiles → app', () => {
  assert.equal(phaseFor({ server: null, profiles: [] }), 'connect');
  assert.equal(phaseFor({ server: { url: 'http://x' }, profiles: [] }), 'signin');
  assert.equal(phaseFor({ server: { url: 'http://x' }, profiles: [profile('a')], activeProfileKey: null }), 'profiles');
  assert.equal(phaseFor({ server: { url: 'http://x' }, profiles: [profile('a')], activeProfileKey: 'a' }), 'app');
  assert.equal(phaseFor({ server: { url: 'http://x' }, profiles: [profile('a')], activeProfileKey: 'gone' }), 'profiles', 'stale active key');
  assert.equal(phaseFor({ server: { url: 'http://x' }, profiles: [profile('a')], activeProfileKey: 'a' }, 'connect'), 'connect', 'explicit intent');
});

test('server address normalization mirrors the shell rules', () => {
  assert.deepEqual(normalizeServerUrl('192.168.1.20:6767'), { url: 'http://192.168.1.20:6767' });
  assert.deepEqual(normalizeServerUrl(' https://snacks.home.arpa/ '), { url: 'https://snacks.home.arpa' });
  assert.ok(normalizeServerUrl('').error);
  assert.ok(normalizeServerUrl('ftp://host').error);
  assert.ok(normalizeServerUrl('http://user:pw@host').error);
  assert.ok(normalizeServerUrl('http://host/?x=1').error);
  assert.ok(normalizeServerUrl(`http://h/${'a'.repeat(2100)}`).error);
});

test('libraryStatus classifies onboarding states', () => {
  assert.equal(libraryStatus({ items: [] }).state, 'no-libraries');
  const scanning = { items: [{ id: 1, itemCounts: { movie: 0, show: 0 }, scan: { state: 'matching', itemsFound: 40, itemsMatched: 10 } }] };
  assert.deepEqual({ ...libraryStatus(scanning) }, { state: 'preparing', total: 0, scanning: true, found: 40, matched: 10 });
  const partial = { items: [{ id: 1, itemCounts: { movie: 12 }, scan: { state: 'probing', itemsFound: 40, itemsMatched: 12 } }] };
  assert.equal(libraryStatus(partial).state, 'ready');
  assert.equal(libraryStatus(partial).scanning, true, 'ready but still preparing → banner');
  assert.equal(libraryStatus({ items: [{ id: 1, itemCounts: { movie: 0 }, scan: { state: 'idle' } }] }).state, 'no-libraries');
});

test('media hub: one active engine, media keys, Media Session, bounded flush', async () => {
  const handlers = {};
  const session = { metadata: null, playbackState: 'none', setActionHandler: (name, fn) => { handlers[name] = fn; }, setPositionState() {} };
  const hub = createMediaHub({ mediaSession: session, MediaMetadataCtor: class { constructor(meta) { Object.assign(this, meta); } } });
  const log = [];
  const engine = (kind, extra = {}) => ({
    kind,
    play: () => log.push(`${kind}:play`),
    pause: () => log.push(`${kind}:pause`),
    toggle: () => log.push(`${kind}:toggle`),
    ...extra,
  });
  const music = hub.register(engine('music', { next: () => log.push('music:next') }));
  const video = hub.register(engine('video', { seekBy: (s) => log.push(`video:seek${s}`), flush: () => new Promise((resolve) => setTimeout(() => { log.push('video:flushed'); resolve(); }, 5)) }));
  music.activate();
  music.setMetadata({ title: 'Song' });
  assert.equal(session.metadata.title, 'Song');
  assert.equal(hub.handleKey('MediaTrackNext'), true);
  video.activate();
  assert.ok(log.includes('music:pause'), 'starting video pauses music');
  hub.handleKey('MediaPlayPause');
  handlers.seekforward({ seekOffset: 10 });
  assert.deepEqual(log.slice(-2), ['video:toggle', 'video:seek10']);
  assert.equal(handlers.nexttrack, null, 'video without next(): no next-track handler');
  music.setMetadata({ title: 'ignored while inactive' });
  assert.equal(session.metadata.title, 'Song');
  await hub.flushAll(1000);
  assert.ok(log.includes('video:flushed'));
  const slow = hub.onFlush(() => new Promise(() => {}));
  const started = Date.now();
  await hub.flushAll(30);
  assert.ok(Date.now() - started < 500, 'flush is bounded by its budget');
  slow();
  video.deactivate();
  assert.equal(session.metadata, null);
  assert.equal(hub.handleKey('MediaPlayPause'), false);
});

test('media hub: deactivating hands the card back to the interrupted engine only if it reclaims', () => {
  const handlers = {};
  const session = { metadata: null, playbackState: 'none', setActionHandler: (name, fn) => { handlers[name] = fn; }, setPositionState() {} };
  const hub = createMediaHub({ mediaSession: session, MediaMetadataCtor: class { constructor(meta) { Object.assign(this, meta); } } });
  const log = [];
  let handle = null;
  let resumable = true;
  const musicEngine = {
    kind: 'music',
    play: () => log.push('music:play'),
    pause: () => log.push('music:pause'),
    toggle: () => log.push('music:toggle'),
    reclaim: () => {
      if (!resumable) return false;
      handle.setMetadata({ title: 'Song' });
      handle.setPlaybackState('paused');
      return true;
    },
  };
  handle = hub.register(musicEngine);
  const video = hub.register({ kind: 'video', play: () => log.push('video:play'), pause: () => log.push('video:pause'), toggle() {} });
  handle.activate();
  video.activate();
  video.setMetadata({ title: 'Movie' });
  video.deactivate();
  assert.equal(hub.active, musicEngine);
  assert.equal(session.metadata.title, 'Song');
  assert.equal(session.playbackState, 'paused');
  assert.ok(!log.includes('music:play'), 'nothing starts playing');
  hub.handleKey('MediaPlayPause');
  assert.equal(log.at(-1), 'music:toggle', 'hardware keys reach the music again');

  // Music interrupting the video is not handed back to the video (no reclaim hook).
  video.activate();
  handle.activate();
  handle.deactivate();
  assert.equal(hub.active, null);
  assert.equal(session.metadata, null);

  // An engine with nothing to show declines; the card is cleared.
  resumable = false;
  handle.activate();
  video.activate();
  video.deactivate();
  assert.equal(hub.active, null);
  assert.equal(session.metadata, null);
  assert.equal(session.playbackState, 'none');

  // stopAll never hands anything back.
  resumable = true;
  handle.activate();
  video.activate();
  hub.stopAll();
  assert.equal(hub.active, null);
  assert.equal(session.metadata, null);
});

test('artwork URLs snap to allowed widths and only accept API paths', () => {
  assert.equal(snapWidth(400), 500);
  assert.equal(snapWidth(5000), 3840);
  assert.equal(artUrl('/api/media/v1/artwork/abc', 300), '/api/media/v1/artwork/abc?w=342');
  assert.equal(artUrl('https://evil.example/a.jpg', 300), null);
  assert.equal(artUrl('/api/media/v1/../auth', 300), null);
  const poster = artSources('/api/media/v1/artwork/abc', 'poster');
  assert.match(poster.srcset, /\?w=185 185w, .*\?w=780 780w$/);
  assert.ok(poster.sizes.includes('vw'));
  const episode = { type: 'episode', artwork: { thumb: null }, grandparent: { artwork: { backdrop: '/api/media/v1/artwork/b', poster: '/api/media/v1/artwork/p' } } };
  assert.equal(pickArtwork(episode, 'landscape'), '/api/media/v1/artwork/b', 'contract fallback thumb → grandparent backdrop');
  assert.deepEqual(ambientVars({ background: '#1b2230', accent: 'red; x' }), { '--ambient-bg': '#1b2230' });
});

// ---- Session transitions through a fake shell bridge (window.snacks.shell) ----------------------

function fakeShell(initial) {
  const state = { server: null, profiles: [], activeProfileKey: null, platform: 'darwin', appVersion: 't', ...initial };
  const calls = [];
  const shell = {
    state,
    calls,
    choices: 0,
    parked: null,
    settles: [],
    // (auth.cjs:556 — every Profile carries its login's opaque `loginGroup`; the fake models
    // a profile with no `login` as its own login, as its signOut below does.)
    getState: async () => structuredClone({ ...state, profiles: state.profiles.map((p) => ({ ...p, loginGroup: p.loginGroup ?? p.login ?? p.key })) }),
    connect: async (url) => {
      calls.push(['connect', url]);
      state.server = { url, name: 'Snacks', version: '1' };
      return { url, name: 'Snacks', version: '1', mediaServer: { accountsConfigured: shell.accountsConfigured ?? true } };
    },
    activate: async (key, pin, options) => {
      calls.push(pin === undefined || pin === null ? ['activate', key] : ['activate', key, pin]);
      // As auth.cjs: every activation is the user's latest choice when it begins (a park moot).
      shell.choices += 1;
      const choice = shell.choices;
      shell.latest = { key, choice }; // (auth.cjs `latest`: the drop of the latest activation reads it)
      shell.parked = null;
      // A silent or slow server: the answer waits for the case's gate (none: at once).
      if (shell.gate) await shell.gate(key, pin);
      // As auth.cjs: the server's refusal of the mint (`refuse`: 'forbidden' — the shell re-lists first, so a profile the
      // device may no longer use is gone from its state; 'needs_auth' — the sign-in ended, its profile listed signed out).
      const refusal = shell.refuse?.[key];
      if (refusal === 'forbidden') {
        state.profiles = state.profiles.filter((profile) => profile.key !== key);
        throw { code: 'forbidden', message: 'This device cannot use that profile.' };
      }
      if (refusal === 'unreachable') throw { code: 'unreachable', message: 'The server did not answer.' };
      if (refusal === 'needs_auth') {
        state.profiles = state.profiles.map((profile) => (profile.key === key ? { ...profile, remembered: false } : profile));
        throw { code: 'needs_auth', message: 'Sign in again to use this profile.' };
      }
      // A profile with a PIN asked without one: 403 pin_required, no token.
      if (shell.pins?.[key] && (pin === undefined || pin === null)) throw { code: 'pin_required', message: 'Enter the PIN for this profile.' };
      if (shell.pins?.[key] && shell.pins[key] !== pin) throw { code: 'pin_invalid', message: 'That PIN isn’t right.' };
      // As auth.cjs stillChosen: a later choice since this one began — its 200 installs nothing.
      if (choice !== shell.choices) throw { code: 'superseded', message: 'Another choice was made meanwhile.' };
      // An ask (`hold`): its 200 is parked until settleAsk.
      if (options?.hold) {
        shell.parked = { key, choice };
        if (shell.afterPark) await shell.afterPark(key); // (the parked 200 on its way back: a case may leave meanwhile)
        return { id: 1, parked: choice }; // (the park's identity, as auth.cjs answers an ask)
      }
      state.activeProfileKey = key;
      return { id: 1 };
    },
    // As auth.cjs settleAsk: take installs a parked 200 still the latest choice; drop leaves nothing.
    settleAsk: async (key, take, park = null) => {
      shell.settles.push([key, take]);
      (shell.parks ??= []).push(park);
      const held = shell.parked?.key === key && (park === null || shell.parked.choice === park) ? shell.parked : null;
      if (held) shell.parked = null;
      // As auth.cjs settleAsk: the drop of the LATEST activation is the user's leave — a new
      // choice, so that activation's answer still out installs and parks nothing. Never for another park.
      if (!take && shell.latest?.key === key && shell.latest.choice === shell.choices && (park === null || park === shell.latest.choice)) shell.choices += 1;
      if (!take) return null;
      if (!held) {
        if (state.activeProfileKey === key) return { id: 1 };
        throw { code: 'superseded', message: 'Another choice was made meanwhile.' };
      }
      if (held.choice !== shell.choices) throw { code: 'superseded', message: 'Another choice was made meanwhile.' };
      state.activeProfileKey = key;
      return { id: 1 };
    },
    // As auth.cjs leaveSwitch (auth.cjs:1018–1020): the chain's end; it closes nothing yet and answers
    // the access as it is (`outcome: 'none'`). `leaveGate`: the reply held until the case releases it.
    switchLeaves: [],
    leaveSwitch: async () => {
      shell.switchLeaves.push(state.activeProfileKey);
      if (shell.leaveGate) await shell.leaveGate();
      return { key: state.activeProfileKey, held: Boolean(state.activeProfileKey), outcome: 'none' };
    },
    // Like auth.cjs: a sign-out signs out every profile of that login; profiles stay listed.
    signOut: async (key) => {
      calls.push(['signOut', key, session.activating]);
      const login = state.profiles.find((profile) => profile.key === key)?.login ?? key;
      state.profiles = state.profiles.map((profile) => ((profile.login ?? profile.key) === login ? { ...profile, remembered: false } : profile));
      if (state.profiles.some((profile) => profile.key === state.activeProfileKey && profile.remembered === false)) state.activeProfileKey = null;
    },
    forget: async (key) => {
      calls.push(['forget', key, session.activating]);
      state.profiles = state.profiles.filter((profile) => profile.key !== key);
      if (state.activeProfileKey === key) state.activeProfileKey = null;
    },
    signInHint: async (key) => {
      calls.push(['signInHint', key]);
      if (shell.hintFails) throw { code: 'internal', message: 'x' };
      return shell.hints?.[key] ?? null;
    },
    // As auth.cjs readProfile: GET /profiles — the facts stored, nothing minted.
    readProfile: async (key) => {
      calls.push(['readProfile', key]);
      if (shell.readFails) throw { code: 'internal', message: 'x' };
      const facts = shell.facts?.[key];
      if (!facts) return null;
      state.profiles = state.profiles.map((profile) => (profile.key === key ? { ...profile, ...facts } : profile));
      return { ...state.profiles.find((profile) => profile.key === key), ...facts };
    },
  };
  globalThis.snacks = { shell };
  return shell;
}

function fakeStorage() {
  const map = new Map();
  return {
    map,
    getItem: (key) => (map.has(key) ? map.get(key) : null),
    setItem: (key, value) => map.set(key, String(value)),
    removeItem: (key) => map.delete(key),
  };
}

function seed(storage, keys) {
  const queue = createQueueStorage(storage);
  for (const key of keys) {
    storage.setItem(`snacks.recentSearches.${key}`, '["dune"]');
    queue.save(key, { tracks: [1] }); // music/storage.js's own key format
  }
}
const kept = (storage) => [...storage.map.keys()].sort();

test('connect commits the final phase once (no intermediate phase remounts the Connect view)', async () => {
  const shell = fakeShell();
  const phases = [];
  const off = session.state.subscribe((value) => phases.push(value.phase));
  try {
    await session.connect('http://snacks.local:6767');
    assert.deepEqual(phases, ['signin'], 'no profiles yet → straight to sign-in');

    phases.length = 0;
    shell.accountsConfigured = false;
    await session.connect('http://snacks.local:6767');
    assert.deepEqual(phases, ['connect'], 'no player accounts → stays on Connect');
    assert.equal(session.current.connectInfo?.mediaServer?.accountsConfigured, false, 'the accounts step survives a remount');

    phases.length = 0;
    shell.accountsConfigured = true;
    shell.state.profiles = [profile('p1')];
    await session.connect('http://snacks.local:6767');
    assert.deepEqual(phases, ['profiles'], 'known profiles → picker');
    assert.equal(session.current.connectInfo?.mediaServer?.accountsConfigured, true);
  } finally {
    off();
    delete globalThis.snacks;
  }
});

// (The discharge reads the shell's `loginGroup` (auth.cjs:556) from the state the session COMMITTED, so the
// commit must carry it as the shell gave it — two profiles of one sign-in share it, another sign-in's differs.)
test('the committed shell state keeps every profile\'s loginGroup as the shell gave it', async () => {
  const shell = fakeShell({ server: { url: 'http://s', name: 'S' }, profiles: [{ ...profile('adult'), login: 'home' }, { ...profile('kid'), login: 'home' }, { ...profile('solo'), login: 'solo' }] });
  try {
    await session.refresh();
    const groups = Object.fromEntries(session.current.profiles.map((p) => [p.key, p.loginGroup]));
    const given = Object.fromEntries((await shell.getState()).profiles.map((p) => [p.key, p.loginGroup]));
    assert.deepEqual(groups, given);
    assert.equal(groups.adult, groups.kid);
    assert.notEqual(groups.adult, groups.solo);
  } finally {
    delete globalThis.snacks;
  }
});

test('boot: a single remembered profile skips the picker; a signed-out one does not', async () => {
  const shell = fakeShell({ server: { url: 'http://s', name: 'S' }, profiles: [profile('p1')] });
  try {
    assert.deepEqual(await session.boot(), { phase: 'app' });
    assert.deepEqual(shell.calls, [['activate', 'p1']]);

    const signedOut = fakeShell({ server: { url: 'http://s', name: 'S' }, profiles: [{ ...profile('p1'), remembered: false }] });
    assert.deepEqual(await session.boot(), { phase: 'profiles' });
    assert.deepEqual(signedOut.calls, [], 'no activation attempt without a token');

    // a PIN profile is asked without its PIN first, and the pad comes on the
    // server's pin_required (no token kept) — never a silent activation of a profile that has a PIN (the server refuses it).
    const pin = fakeShell({ server: { url: 'http://s', name: 'S' }, profiles: [{ ...profile('p1'), hasPin: true }] });
    pin.pins = { p1: '2468' };
    const result = await session.boot();
    assert.equal(result.phase, 'profiles');
    assert.equal(result.pinFor?.key, 'p1', 'PIN profile → PIN pad, never a silent activation');
    assert.deepEqual(pin.calls, [['activate', 'p1']], 'one PIN-less ask (403 pin_required), then the pad');
    assert.equal(session.current.activeProfileKey, null, 'no access from the refused ask');
  } finally {
    delete globalThis.snacks;
  }
});

// boot() must not trust the cached `hasPin`: a PIN removed while the app was closed would still get the boot pad (and any digits
// would unlock it). The boot asks without the PIN first, whatever the label says: the pad only on the server's pin_required; a profile this device may no longer use, or a sign-in
// that ended, comes back as `ended` (main.js: the word on the re-listed picker / sign-in), with the shell's state read again.
test('boot: the only profile is asked without its PIN first — a PIN removed while closed opens the app (no pad); a kept PIN gets the pad after one refused ask; forbidden / a sign-in that ended come back as `ended` on the shell\'s fresh state; a PIN added while closed gets the pad', async () => {
  try {
    // (1) The label says PIN, the server has none (an admin removed it while the app was closed): the app, no pad.
    const removed = fakeShell({ server: { url: 'http://s', name: 'S' }, profiles: [{ ...profile('p1'), hasPin: true }] });
    assert.deepEqual(await session.boot(), { phase: 'app' }, 'PIN removed while closed: the app, no boot pad');
    assert.deepEqual(removed.calls, [['activate', 'p1']], 'one PIN-less mint');

    // (2) The PIN kept: one refused ask, then the pad; the pad's PIN is the second (and last) POST /auth/token of the pick.
    const kept = fakeShell({ server: { url: 'http://s', name: 'S' }, profiles: [{ ...profile('p1'), hasPin: true }] });
    kept.pins = { p1: '2468' };
    const asked = await session.boot();
    assert.equal(asked.pinFor?.key, 'p1');
    assert.equal(asked.ended ?? null, null);
    await session.activate('p1', '2468'); // what the boot pad's submit does
    assert.deepEqual(kept.calls, [['activate', 'p1'], ['activate', 'p1', '2468']], 'worst case without a wrong PIN: 2 asks, 1 token');

    // (3) 403 forbidden at the PIN-less ask (the device may no longer use the profile — the server answers it with or without the
    // PIN): no pad; `ended` 'profile' with the shell's state read again (the profile gone from it).
    const out = fakeShell({ server: { url: 'http://s', name: 'S' }, profiles: [{ ...profile('p1'), hasPin: true }] });
    out.refuse = { p1: 'forbidden' };
    const gone = await session.boot();
    assert.equal(gone.pinFor ?? null, null, 'no boot pad: no PIN can help');
    assert.equal(gone.ended?.kind, 'profile');
    assert.equal(gone.ended?.profile?.key, 'p1', 'the profile, for the word');
    assert.deepEqual(session.current.profiles, [], 'the shell\'s fresh state (it re-listed before answering): nothing stale to pick');
    assert.equal(session.current.phase, 'signin');

    // (4) 401 at the PIN-less ask (the device's sign-in ended while closed): no pad; `ended` 'device'.
    const revoked = fakeShell({ server: { url: 'http://s', name: 'S' }, profiles: [{ ...profile('p1'), hasPin: true }] });
    revoked.refuse = { p1: 'needs_auth' };
    const signedOut = await session.boot();
    assert.equal(signedOut.pinFor ?? null, null, 'no boot pad');
    assert.equal(signedOut.ended?.kind, 'device');
    assert.equal(session.current.profiles[0]?.remembered, false, 'fresh state: listed signed out');

    // (5) A PIN added while closed (the label says none): the pad.
    const added = fakeShell({ server: { url: 'http://s', name: 'S' }, profiles: [profile('p1')] });
    added.pins = { p1: '1357' };
    const late = await session.boot();
    assert.equal(late.pinFor?.key, 'p1');
    assert.deepEqual(added.calls, [['activate', 'p1']]);
  } finally {
    delete globalThis.snacks;
  }
});

// A SILENT or SLOW server at the boot. Left alone, the boot's PIN-less ask would ride the shell call's 15 s timeout (auth.cjs call())
// with an empty app shell on screen (main.js renders the chrome, then awaits the boot). The boot waits at most the design wait
// (1 s); then the cached label decides and the ask, still out, is handed on.
// One controlled clock (mock timers) runs the fake's answer and the design wait: no real seconds, no load in the edges.
const flushAll = async () => { for (let i = 0; i < 30; i++) await new Promise((resolve) => setImmediate(resolve)); };
const silentShell = (shell) => { let release = null; shell.gate = () => new Promise((resolve) => { release = resolve; }); return () => release?.(); };
const answerAt = (shell, ms) => { shell.gate = () => new Promise((resolve) => setTimeout(resolve, ms)); };
const bootNow = () => { const out = { value: null }; session.boot().then((value) => { out.value = value; }, (error) => { out.value = { error }; }); return out; };
const onlyProfile = (extra = {}) => fakeShell({ server: { url: 'http://s', name: 'S' }, profiles: [{ ...profile('p1'), ...extra }] });

// The control.
test('boot: a SILENT server and the only profile labelled WITHOUT a PIN — the picker at the design wait (1 s), the ask handed on, not an empty shell for the shell call\'s 15 s; its late answer takes the profile in', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  try {
    const plain = onlyProfile();
    const release = silentShell(plain);
    const boot = bootNow();
    await flushAll();
    t.mock.timers.tick(1000);
    await flushAll();
    assert.ok(boot.value, 'the boot answered at the design wait with the ask still out');
    assert.equal(boot.value.phase, 'profiles', 'the picker');
    assert.equal(boot.value.pinFor ?? null, null, 'no pad for a profile the label says has none');
    assert.ok(boot.value.waiting && typeof boot.value.waiting.promise?.then === 'function', 'the ask still out, handed on');
    release();
    await flushAll();
    assert.equal(session.current.phase, 'app', 'its late answer: in');
    assert.deepEqual(plain.calls, [['activate', 'p1']], 'one ask');
  } finally {
    delete globalThis.snacks;
  }
});

// A PIN-labelled profile: the pad comes from the label at the design wait while the ask is still out.
test('boot: a SILENT server and the only profile labelled PIN — by the design wait (1 s) the boot pad is up from the label while no answer has come', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  try {
    const kept = onlyProfile({ hasPin: true });
    kept.pins = { p1: '2468' };
    const release = silentShell(kept);
    const boot = bootNow();
    await flushAll();
    t.mock.timers.tick(1000);
    await flushAll();
    assert.ok(boot.value, 'the boot answered by the design wait');
    assert.equal(boot.value.phase, 'profiles');
    assert.equal(boot.value.pinFor?.key, 'p1', 'the pad from the label (fails closed)');
    assert.equal(session.current.activeProfileKey, null, 'nothing active');
    release();
    await flushAll();
  } finally {
    delete globalThis.snacks;
  }
});

// Coverage of the design-wait edges.
test('boot — coverage: an answer at 0.99 s draws no pad, at 1.01 s the pad over the ask still out and the late answer lets the profile in (one ask, one mint); a pick of the same profile meanwhile JOINS the ask (single flight) and the late 403 pin_required leaves nothing active', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  try {
    // The ask still out, a pick joins it.
    const kept = onlyProfile({ hasPin: true });
    kept.pins = { p1: '2468' };
    const release = silentShell(kept);
    const first = bootNow();
    await flushAll();
    t.mock.timers.tick(999);
    await flushAll();
    assert.equal(first.value, null, 'still waiting at 0.999 s');
    t.mock.timers.tick(1);
    await flushAll();
    assert.equal(first.value?.pinFor?.key, 'p1');
    const joined = session.ask('p1');
    assert.equal(joined, first.value.waiting.promise, 'a pick joins the ask still out');
    assert.equal(first.value.waiting.joined, true);
    release(); // late: 403 pin_required — the pad was right
    await flushAll();
    await assert.rejects(first.value.waiting.promise, (error) => error?.code === 'pin_required');
    assert.deepEqual(kept.calls, [['activate', 'p1']], 'ONE ask in all');
    assert.equal(session.current.activeProfileKey, null, 'nothing active from the refused ask');

    // The edge below: the answer at 0.99 s (the PIN removed while closed) — the app, no pad drawn at all.
    const quick = onlyProfile({ hasPin: true });
    answerAt(quick, 990);
    const second = bootNow();
    await flushAll();
    t.mock.timers.tick(990);
    await flushAll();
    assert.deepEqual(second.value, { phase: 'app' }, 'answered inside the design wait: in, no pad');
    t.mock.timers.tick(20);
    await flushAll();
    assert.deepEqual(quick.calls, [['activate', 'p1']]);

    // The edge above: the answer at 1.01 s — the pad at 1 s, then the late answer lets the profile in (main.js dismisses the pad).
    const late = onlyProfile({ hasPin: true });
    answerAt(late, 1010);
    const third = bootNow();
    await flushAll();
    t.mock.timers.tick(1000);
    await flushAll();
    assert.equal(third.value?.pinFor?.key, 'p1', 'the pad at the design wait');
    t.mock.timers.tick(10);
    await flushAll();
    await third.value.waiting.promise;
    assert.equal(session.current.phase, 'app', 'the late answer let the profile in (its PIN was removed): the app');
    assert.deepEqual(late.calls, [['activate', 'p1']], 'one ask, one mint');
  } finally {
    delete globalThis.snacks;
  }
});

test('track and queue cover thumbnails have a slot that reaches their 4K need; blurred backdrops stay tiny', () => {
  const thumb = artSources('/api/media/v1/artwork/abc', 'coverThumb', { tv: true, rem: 23 });
  const widths = thumb.srcset.split(', ').map((entry) => Number(entry.split(' ')[1].replace('w', '')));
  // The box: round(2.75rem, 2px) = 64 CSS px at the TV root of 23 px → 128 device px at 2×, 96 at 1.5×.
  assert.ok(Math.max(...widths) >= 128, `srcset reaches the 2× need (${widths})`);
  assert.equal(thumb.sizes, '63px', 'sizes in px from the box, never rem');
  assert.equal(artSources('/api/media/v1/artwork/abc', 'coverThumb', { rem: 24, lazy: true }).sizes, '66px', 'lazy thumbs never lead with auto');
  const backdrop = artSources('/api/media/v1/artwork/abc', 'tiny');
  assert.equal(Math.max(...backdrop.srcset.split(', ').map((entry) => Number(entry.split(' ')[1].replace('w', '')))), 92);
});

// ---- Leaving the device clears the profile's renderer data ----------------------------------------------

test('renderer data keys: recent searches and the music queue, as their owners write them', () => {
  const storage = fakeStorage();
  seed(storage, ['pa']);
  assert.deepEqual(kept(storage), ['snacks.music.queue.v1:pa', 'snacks.recentSearches.pa']);
  assert.deepEqual(PROFILE_DATA_KEYS.map((keyFor) => keyFor('pa')).sort(), kept(storage));
  clearProfileData('pa', storage);
  assert.deepEqual(kept(storage), []);
  clearProfileData('pa', { removeItem() { throw new Error('disabled'); } }); // never fatal
  clearProfileData('pa', null);
});

test('sign-out clears every profile the sign-in brought (remembered true → false), after the commit; others stay', async () => {
  const storage = fakeStorage();
  const previous = globalThis.localStorage;
  globalThis.localStorage = storage;
  const shell = fakeShell({
    server: { url: 'http://s', name: 'S' }, activeProfileKey: 'adult',
    profiles: [{ ...profile('adult'), login: 'home' }, { ...profile('kid'), login: 'home' }, { ...profile('solo'), login: 'solo' }, { ...profile('old'), login: 'old', remembered: false }],
  });
  // music/player.js saves the outgoing profile's queue when the commit unloads it: that write must not survive.
  const off = session.state.subscribe((value) => { if (value.activeProfileKey === null) createQueueStorage(storage).save('adult', { tracks: [2] }); });
  try {
    await session.refresh();
    seed(storage, ['adult', 'kid', 'solo', 'old']);
    await session.signOut('adult');
    assert.deepEqual(shell.calls.map((call) => call[0]), ['signOut']);
    assert.equal(session.current.phase, 'profiles');
    assert.deepEqual(kept(storage), ['snacks.music.queue.v1:solo', 'snacks.recentSearches.solo'],
      'the household is cleared (the adult\'s re-saved queue too); another sign-in is untouched; a profile already listed as signed out keeps nothing either');
    assert.deepEqual(session.current.profiles.map((p) => p.key), ['adult', 'kid', 'solo', 'old'], 'sign-out drops no profile');
  } finally {
    off();
    globalThis.localStorage = previous;
    delete globalThis.snacks;
  }
});

test('forget clears the removed profile\'s data only', async () => {
  const storage = fakeStorage();
  const previous = globalThis.localStorage;
  globalThis.localStorage = storage;
  fakeShell({ server: { url: 'http://s', name: 'S' }, profiles: [{ ...profile('adult'), login: 'home' }, { ...profile('kid'), login: 'home' }] });
  try {
    await session.refresh();
    seed(storage, ['adult', 'kid']);
    await session.forget('kid');
    assert.deepEqual(kept(storage), ['snacks.music.queue.v1:adult', 'snacks.recentSearches.adult']);
  } finally {
    globalThis.localStorage = previous;
    delete globalThis.snacks;
  }
});

// ---- Removing a PIN profile needs its PIN ---------------------------------------------------------------

test('forget with a PIN: the shell checks it by activating, then forgets — one commit, nobody active, the old stream ignored', async () => {
  const storage = fakeStorage();
  const previous = globalThis.localStorage;
  globalThis.localStorage = storage;
  const shell = fakeShell({ server: { url: 'http://s', name: 'S' }, activeProfileKey: 'kid', profiles: [{ ...profile('adult'), hasPin: true }, profile('kid')] });
  shell.pins = { adult: '2468' };
  const phases = [];
  try {
    await session.refresh();
    seed(storage, ['adult']);
    const off = session.state.subscribe((value) => phases.push([value.phase, value.activeProfileKey]));
    try {
      await assert.rejects(session.forget('adult', { pin: '1111' }), { code: 'pin_invalid' });
      assert.deepEqual(shell.calls, [['activate', 'adult', '1111']], 'a wrong PIN removes nothing');
      assert.deepEqual(phases, [], 'and commits nothing');
      assert.equal(session.activating, null);
      assert.equal(storage.map.size, 2);

      await session.forget('adult', { pin: '2468' });
      assert.deepEqual(shell.calls.slice(1), [['activate', 'adult', '2468'], ['forget', 'adult', 'adult']], 'activating covers the switch until the commit');
      assert.deepEqual(phases, [['profiles', null]], 'one commit: straight to the picker, never through the app');
      assert.deepEqual(session.current.profiles.map((p) => p.key), ['kid']);
      assert.equal(session.activating, null);
      assert.deepEqual(kept(storage), []);
    } finally {
      off();
    }
  } finally {
    globalThis.localStorage = previous;
    delete globalThis.snacks;
  }
});

test('signInHint: the shell\'s answer, or null when it fails', async () => {
  const shell = fakeShell({ server: { url: 'http://s', name: 'S' }, profiles: [{ ...profile('adult'), remembered: false }] });
  shell.hints = { adult: { username: 'household-adult' } };
  try {
    assert.deepEqual(await session.signInHint('adult'), { username: 'household-adult' });
    assert.equal(await session.signInHint('kid'), null);
    shell.hintFails = true;
    assert.equal(await session.signInHint('adult'), null);
  } finally {
    delete globalThis.snacks;
  }
});

test('readProfile: the shell\'s fresh facts, committed so the picker\'s labels follow; null (and nothing re-read) when the server could not say; never an activate (nothing minted)', async () => {
  const shell = fakeShell({ server: { url: 'http://s', name: 'S' }, profiles: [{ ...profile('adult'), hasPin: true }, profile('kid')], activeProfileKey: 'kid' });
  try {
    await session.refresh();
    shell.facts = { adult: { hasPin: false } };
    assert.equal((await session.readProfile('adult'))?.hasPin, false);
    assert.equal(session.current.profiles.find((p) => p.key === 'adult').hasPin, false, 'committed: the label follows');
    assert.equal(session.current.activeProfileKey, 'kid', 'the active profile kept');
    assert.equal(await session.readProfile('kid'), null, 'the server could not say');
    shell.readFails = true;
    assert.equal(await session.readProfile('adult'), null, 'a failed read: null, never a throw');
    assert.deepEqual(shell.calls.filter(([what]) => what === 'activate'), [], 'nothing minted');
  } finally {
    delete globalThis.snacks;
  }
});

// a sign-in can end without signOut() — a session-only login at quit, a keychain that lost its token, the
// server revoking the device. Whatever ended it, a profile the shell lists as signed out (remembered: false) keeps no
// renderer data, and a session-only sign-in's data goes on the quit flush.
test('a profile listed as signed out keeps no renderer data, whatever ended its sign-in (boot after a session-only quit, a revocation)', async () => {
  const storage = fakeStorage();
  const previous = globalThis.localStorage;
  globalThis.localStorage = storage;
  // Next launch after a guest signed in without "Remember me": the guest's profile is listed, signed out.
  const shell = fakeShell({ server: { url: 'http://s', name: 'S' }, profiles: [{ ...profile('guest'), remembered: false }, profile('adult')] });
  try {
    seed(storage, ['guest', 'adult']);
    await session.boot();
    assert.deepEqual(kept(storage), ['snacks.music.queue.v1:adult', 'snacks.recentSearches.adult'], 'the guest\'s searches and queue are gone before anyone signs in');
    // The server revokes the adult's device while the app runs: the shell reports it signed out on the next state.
    seed(storage, ['adult']);
    shell.state.profiles = shell.state.profiles.map((p) => (p.key === 'adult' ? { ...p, remembered: false } : p));
    shell.state.activeProfileKey = null;
    await session.refresh();
    assert.deepEqual(kept(storage), [], 'revoked: cleared on the commit that reports it');
  } finally {
    globalThis.localStorage = previous;
    delete globalThis.snacks;
  }
});

test('clearSessionOnly (the quit flush) clears the session-only sign-ins\' profiles only', async () => {
  const storage = fakeStorage();
  fakeShell({ server: { url: 'http://s', name: 'S' }, activeProfileKey: 'guest',
    profiles: [{ ...profile('guest'), sessionOnly: true }, { ...profile('adult'), sessionOnly: false }] });
  try {
    await session.refresh();
    seed(storage, ['guest', 'adult']);
    session.clearSessionOnly(storage);
    assert.deepEqual(kept(storage), ['snacks.music.queue.v1:adult', 'snacks.recentSearches.adult']);
  } finally {
    delete globalThis.snacks;
  }
});

// the user's latest action wins over a LATE answer ------------------------------

// The renderer half (the shell half is shell-accounts' "a LATE 200 never replaces the user's LATER choice"). The trigger,
// session.abandonAsks, is what main.js (the picker left) and views/profiles.js (Manage; the pad over the ask cancelled) call.
test('the user LEFT a PIN-less ask\'s flow (left the picker — Change server, Back into the app —, opened Manage, cancelled the pad over it) — its late 200 moves nothing: no commit (the phase and the active profile as they were), the shell\'s access untouched (the parked 200 dropped), the ask rejects `superseded` (nothing to show)', async () => {
  const shell = fakeShell({ server: { url: 'http://s', name: 'S' }, profiles: [profile('p1'), profile('p2')] });
  try {
    await session.refresh();
    assert.equal(session.current.phase, 'profiles');
    const release = silentShell(shell);
    const asked = session.ask('p1', session.current.profiles[0]).then(() => 'in', (error) => error?.code ?? 'error');
    await flushAll();
    session.abandonAsks?.(); // main.js: the route left the picker (Change server)
    release();
    const outcome = await asked;
    await flushAll();
    assert.equal(session.current.activeProfileKey, null, 'nothing committed: the user is elsewhere');
    assert.equal(session.current.phase, 'profiles', 'the phase as it was');
    assert.equal(shell.state.activeProfileKey, null, 'the shell\'s access untouched: the parked 200 dropped');
    assert.equal(outcome, 'superseded', 'the ask rejects superseded: nothing to show');
    assert.deepEqual(shell.settles, [['p1', false]], 'dropped in the shell');
    assert.deepEqual(shell.calls, [['activate', 'p1']], 'one POST');
    assert.equal(session.asking('p1'), null, 'no ask out any more: the tile is not busy');
  } finally {
    delete globalThis.snacks;
  }
});

// The renderer half of a late 200 after the user moved on (the shell's half refuses the late 200: shell-accounts' control).
test('case 2: pick A (its ask held) → Back → pick B → B opens → A\'s late 200: the app stays on B — B active in the session AND the shell, A\'s ask `superseded`, and a re-pick of A after leaving it asks anew (a second POST; the old answer silent)', async () => {
  const shell = fakeShell({ server: { url: 'http://s', name: 'S' }, profiles: [profile('p1'), profile('p2')] });
  try {
    await session.refresh();
    let release = null;
    shell.gate = (key) => (key === 'p1' ? new Promise((resolve) => { release = resolve; }) : null);
    const askedA = session.ask('p1').then(() => 'in', (error) => error?.code ?? 'error');
    await flushAll();
    await session.ask('p2'); // B: answered at once
    assert.equal(session.current.activeProfileKey, 'p2', 'B opens');
    release();
    assert.equal(await askedA, 'superseded', 'A\'s late answer: superseded');
    await flushAll();
    assert.equal(session.current.activeProfileKey, 'p2', 'the app stays on B');
    assert.equal(shell.state.activeProfileKey, 'p2', 'B active in the shell');
    // (The leave drops A's unanswered activation AT ONCE, at B's press.)
    assert.deepEqual(shell.settles, [['p1', false], ['p2', true]], 'A\'s drop at the leave, then only B\'s answer taken');

    // A re-pick of a left ask: a new ask (one more POST); the old answer, when it lands, moves nothing.
    shell.settles.length = 0;
    let releaseOld = null;
    let first = true;
    shell.gate = (key) => (key === 'p1' && first ? (first = false, new Promise((resolve) => { releaseOld = resolve; })) : null);
    const old = session.ask('p1').then(() => 'in', (error) => error?.code ?? 'error');
    await flushAll();
    session.abandonAsks?.();
    await session.ask('p1');
    assert.equal(session.current.activeProfileKey, 'p1', 'the re-pick opens A');
    releaseOld();
    assert.equal(await old, 'superseded');
    await flushAll();
    assert.equal(session.current.activeProfileKey, 'p1');
    assert.deepEqual(shell.calls.filter(([name, key]) => name === 'activate' && key === 'p1').length, 3, 'A asked once in leg 1, twice here (the left ask, then the re-pick)');
  } finally {
    delete globalThis.snacks;
  }
});

// the ask is SENT after the switch save — the design wait's clock starts there, never before.
test('with a film open, a pick\'s PIN-less ask is SENT only after the switch save (≤ SWITCH_SAVE_MS 1 s) — `sent` resolves then, with the POST; a save that never answers releases it at 1 s', async (t) => {
  // the bound on the mock clock (t.mock.timers), as the other design-wait cases — never a real-time ceiling.
  // (SWITCH_SAVE_MS read at run time: a tree without the export must not fail this whole file at its import.)
  const { SWITCH_SAVE_MS } = await import('../../renderer/js/core/session.js');
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const shell = fakeShell({ server: { url: 'http://s', name: 'S' }, profiles: [profile('p1'), { ...profile('p2'), hasPin: true }], activeProfileKey: 'p1' });
  shell.pins = { p2: '2468' };
  let releaseSave = null;
  const off = session.beforeSwitch(() => new Promise((resolve) => { releaseSave = resolve; }));
  try {
    await session.refresh();
    const asked = session.ask('p2').then(() => 'in', (error) => error?.code ?? 'error');
    const entry = session.asking('p2');
    let sent = false;
    entry.sent.then(() => { sent = true; });
    await flushAll();
    assert.equal(sent, false, 'not sent while the film\'s save is out');
    assert.equal(shell.calls.some(([name, key]) => name === 'activate' && key === 'p2'), false, 'no POST before the save');
    releaseSave();
    await flushAll();
    assert.equal(sent, true, 'sent once the save answered');
    assert.equal(await asked, 'pin_required');

    // A save that never answers: sent at SWITCH_SAVE_MS — not a millisecond before.
    const asked2 = session.ask('p2').then(() => 'in', (error) => error?.code ?? 'error');
    let sent2 = false;
    session.asking('p2').sent.then(() => { sent2 = true; });
    await flushAll();
    t.mock.timers.tick(SWITCH_SAVE_MS - 1);
    await flushAll();
    assert.equal(sent2, false, 'not before the save\'s bound');
    t.mock.timers.tick(1);
    await flushAll();
    assert.equal(sent2, true, 'sent at the save\'s bound (SWITCH_SAVE_MS)');
    assert.equal(await asked2, 'pin_required');
  } finally {
    off();
    delete globalThis.snacks;
  }
});

// an ask the user left DURING the switch save is never sent — no mint the user no longer wants (the
// server's mint would end the access in use: PlayerAccountService.cs:204).
test('an ask left during the film\'s switch save is NEVER SENT — no POST /auth/token, the ask rejects `superseded`, the active profile and the shell untouched', async () => {
  const shell = fakeShell({ server: { url: 'http://s', name: 'S' }, profiles: [profile('p1'), profile('p3')], activeProfileKey: 'p1' });
  let releaseSave = null;
  const off = session.beforeSwitch(() => new Promise((resolve) => { releaseSave = resolve; }));
  try {
    await session.refresh();
    const asked = session.ask('p3').then(() => 'in', (error) => error?.code ?? 'error'); // (p3: no earlier case's ask can be joined)
    await flushAll();
    session.abandonAsks?.(); // the user left the picker during the save
    releaseSave();
    const outcome = await asked;
    await flushAll();
    assert.equal(shell.calls.some(([name, key]) => name === 'activate' && key === 'p3'), false, 'never sent');
    assert.equal(outcome, 'superseded');
    assert.equal(session.current.activeProfileKey, 'p1');
    assert.equal(shell.state.activeProfileKey, 'p1');
  } finally {
    off();
    delete globalThis.snacks;
  }
});

// sign-in shown for an END carries the reason (main.js puts the device-end word on it); the next
// commit drops it.
test('showSignIn(\'expired\') — the sign-in phase with signInReason \'expired\' (the device-end word on sign-in); any later commit clears it; a plain showSignIn() carries none', async () => {
  fakeShell({ server: { url: 'http://s', name: 'S' }, profiles: [profile('p1')] });
  try {
    await session.refresh();
    session.showSignIn('expired');
    assert.equal(session.current.phase, 'signin');
    assert.equal(session.current.signInReason, 'expired');
    await session.refresh();
    assert.equal(session.current.signInReason, null, 'cleared by the next commit');
    session.showSignIn();
    assert.equal(session.current.signInReason, null);
    session.showSignIn('anything');
    assert.equal(session.current.signInReason, null, 'only the one reason');
  } finally {
    delete globalThis.snacks;
  }
});

// a LEFT ask's late REFUSAL moves nothing either — it rejects `superseded` like a left 200 (every
// follower reads 'gone': no pad, no sign-in, no word). The shell keeps the server's facts.
test('an ask the user LEFT whose late answer is a refusal — 403 forbidden, 401 needs_auth, 403 pin_required — rejects `superseded`, never its own code: nothing routed; nothing committed', async () => {
  for (const [key, setup] of [['p1', (s) => { s.refuse = { p1: 'forbidden' }; }], ['p2', (s) => { s.refuse = { p2: 'needs_auth' }; }], ['p3', (s) => { s.pins = { p3: '2468' }; }]]) {
    const shell = fakeShell({ server: { url: 'http://s', name: 'S' }, profiles: [profile('p1'), profile('p2'), profile('p3'), profile('p9')], activeProfileKey: 'p9' });
    try {
      setup(shell);
      await session.refresh();
      const release = silentShell(shell);
      const asked = session.ask(key).then(() => 'in', (error) => error?.code ?? 'error');
      await flushAll();
      session.abandonAsks?.(); // the user left it
      release();
      assert.equal(await asked, 'superseded', `${key}: superseded, not its own refusal`);
      await flushAll();
      assert.equal(session.current.activeProfileKey, 'p9', `${key}: nothing committed`);
    } finally {
      delete globalThis.snacks;
    }
  }
});

// COVERAGE (a pending ask's UI must not outlive the ask): an ask's `over`
// settles when it is answered AND when the user leaves it (abandonAsks), whatever the shell call still does; views/profiles.js's tile
// spinner and busy pick follow it (tests/renderer/profiles-picker.test.mjs drives the view).
test('an ask\'s `over` settles when the user LEAVES it (abandonAsks) — at once, with the shell call still out — and when it is answered', async () => {
  const shell = fakeShell({ server: { url: 'http://s', name: 'S' }, profiles: [profile('p1'), profile('p2')] });
  let release = null;
  try {
    await session.refresh();
    release = silentShell(shell);
    const asked = session.ask('p1').then(() => 'in', (error) => error?.code ?? 'error');
    const entry = session.asking('p1');
    let over = false;
    entry.over?.then(() => { over = true; });
    await flushAll();
    assert.equal(over, false, 'out: not over');
    session.abandonAsks();
    await flushAll();
    assert.equal(over, true, 'left: over at once (the shell call still held)');
    release();
    assert.equal(await asked, 'superseded');
    shell.gate = null;
    const answered = session.ask('p2');
    let overToo = false;
    session.asking('p2').over?.then(() => { overToo = true; });
    await answered;
    await flushAll();
    assert.equal(overToo, true, 'answered: over');
    assert.equal(session.current.activeProfileKey, 'p2');
  } finally {
    session.abandonAsks(); // (a failed check leaves no ask out for the next case)
    release?.();
    await flushAll();
    delete globalThis.snacks;
  }
});

// `activating` (main.js speaksForActive / handleRevoked: while a switch is in flight, an end of the profile in use is the switch's
// own) belongs to ONE activation: cleared by KEY in a finally, a LEFT ask's late answer would clear the mark of
// a re-pick of the same profile still in flight — an end of the profile in use during that switch was then renewed (a silent mint,
// or its pad) instead of ignored.
test('`activating` belongs to ONE activation — a left ask\'s late answer never clears the mark of a re-pick of the same profile still in flight', async () => {
  const shell = fakeShell({ server: { url: 'http://s', name: 'S' }, profiles: [profile('p1'), profile('p2')], activeProfileKey: 'p2' });
  let releaseOld = null;
  let releaseNew = null;
  try {
    await session.refresh();
    assert.equal(session.current.phase, 'app');
    releaseOld = silentShell(shell);
    const old = session.ask('p1').then(() => 'in', (error) => error?.code ?? 'error');
    await flushAll();
    assert.equal(session.activating, 'p1', 'the first ask in flight');
    session.abandonAsks(); // Manage opened (the user left it)
    assert.equal(session.activating, null, 'left: no switch in flight');
    releaseNew = silentShell(shell);
    const repick = session.ask('p1').then(() => 'in', (error) => error?.code ?? 'error');
    await flushAll();
    assert.equal(session.activating, 'p1', 'the re-pick in flight');
    releaseOld(); // the left ask's late answer
    assert.equal(await old, 'superseded');
    await flushAll();
    assert.equal(session.activating, 'p1', 'the re-pick still in flight: still marked');
    releaseNew();
    assert.equal(await repick, 'in');
    await flushAll();
    assert.equal(session.activating, null, 'the re-pick done: unmarked');
    assert.equal(session.current.activeProfileKey, 'p1');
  } finally {
    session.abandonAsks(); // (a failed check leaves no ask out for the next case)
    releaseOld?.();
    releaseNew?.();
    await flushAll();
    delete globalThis.snacks;
  }
});

// A take settled by the profile alone would let a left ask's late drop discard a re-pick's park; electron/auth.cjs's half is pinned
// in tests/shell-accounts.test.cjs.
test('an ask settles the park ITS answer names — the take and a left ask\'s drop each carry the `parked` identity of their own answer', async () => {
  const shell = fakeShell({ server: { url: 'http://s', name: 'S' }, profiles: [profile('p0'), profile('p1')], activeProfileKey: 'p0' });
  let release = null;
  try {
    await session.refresh();
    await session.ask('p1');
    assert.deepEqual(shell.parks, [1], 'the take names its park');
    release = silentShell(shell);
    const left = session.ask('p0').then(() => 'in', (error) => error?.code ?? 'error');
    await flushAll();
    session.abandonAsks(); // the user left it
    release();
    assert.equal(await left, 'superseded');
    await flushAll();
    // (The left ask's drop goes at the LEAVE, before its answer: `null` = the profile's LATEST activation (auth.cjs settleAsk's
    // `latest` check), so its late 200 parks nothing and no late named drop follows.)
    assert.deepEqual(shell.parks, [1, null], 'the left ask\'s drop at the leave names no other park');
  } finally {
    session.abandonAsks();
    release?.();
    await flushAll();
    delete globalThis.snacks;
  }
});

// A forget with a PIN must not mint at once: the server's mint ends the profile in use's playback session, so a film in
// picture-in-picture would lose its last position. The same switch save as activate, at the other mint site.
test('Manage profiles → Remove of a PIN profile while ANOTHER profile is in use (a film open in picture-in-picture) — the PIN\'s check (a mint) waits for the film\'s save under the profile in use (≤ SWITCH_SAVE_MS), never after it; nobody in use: at once', async () => {
  const shell = fakeShell({ server: { url: 'http://s', name: 'S' }, profiles: [profile('p1'), { ...profile('p2'), hasPin: true }, { ...profile('p3'), hasPin: true }], activeProfileKey: 'p1' });
  shell.pins = { p2: '2468', p3: '1357' };
  let releaseSave = null;
  let saves = 0;
  const off = session.beforeSwitch(() => { saves += 1; return new Promise((resolve) => { releaseSave = resolve; }); });
  try {
    await session.refresh();
    const removing = session.forget('p2', { pin: '2468' });
    await flushAll();
    assert.equal(saves, 1, 'the film\'s save asked for');
    assert.equal(shell.calls.some(([name, key]) => name === 'activate' && key === 'p2'), false, 'no mint while the film\'s save is out');
    releaseSave();
    await removing;
    assert.deepEqual(shell.calls.filter(([name]) => name === 'activate' || name === 'forget').map(([name, key]) => [name, key]), [['activate', 'p2'], ['forget', 'p2']], 'then the PIN\'s mint, then the removal');
    // Nobody in use now (the PIN's check ended the access in use): the next removal's mint goes at once.
    shell.state.activeProfileKey = null;
    await session.refresh();
    const again = session.forget('p3', { pin: '1357' });
    await flushAll();
    assert.equal(saves, 1, 'no save to wait for');
    await again;
    assert.equal(shell.calls.filter(([name, key]) => name === 'activate' && key === 'p3').length, 1);
  } finally {
    off();
    releaseSave?.();
    delete globalThis.snacks;
  }
});

// ---- The session registry: one entry per user chain, its leave, its discharge and the owed in-use word -------------------------
// Each case drives the session's own surface (ask, abandonAsks, refresh, lock, the fake's settles / switchLeaves).
const TEST_SERVER = { url: 'http://s', name: 'S' };
const cleanRegistry = async (release) => {
  session.leaveAll?.(); // (a failed check leaves no entry, owed need or chain for the next case)
  release?.();
  await flushAll();
  delete globalThis.snacks;
};

test('a take-over LEAVES the unanswered ask with its drop AT ONCE, registers the new pick FIRST (no chain end), and the left ask\'s late 200 installs nothing', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p2'), profile('p9')], activeProfileKey: 'p9' });
  let releaseFirst = null;
  let release = null;
  try {
    await session.refresh();
    releaseFirst = silentShell(shell);
    const first = session.ask('p1').then(() => 'in', (error) => error?.code ?? 'error');
    await flushAll();
    release = silentShell(shell);
    const second = session.ask('p2').then(() => 'in', (error) => error?.code ?? 'error');
    await flushAll();
    assert.deepEqual(shell.settles, [['p1', false]], 'the leave drops p1\'s activation at once, before its answer');
    assert.deepEqual(shell.switchLeaves, [], 'a take-over is no chain end (no afterUser, no leaveSwitch)');
    releaseFirst();
    assert.equal(await first, 'superseded');
    assert.equal(session.current.activeProfileKey, 'p9', 'p1 installed nothing');
    release();
    assert.equal(await second, 'in');
    await flushAll();
    assert.equal(session.current.activeProfileKey, 'p2', 'the take');
    assert.deepEqual(shell.switchLeaves, [], 'taken: no chain end');
  } finally {
    releaseFirst?.();
    await cleanRegistry(release);
  }
});

test('afterUser on each UN-TAKEN end (left, device, profile, failed): exactly ONE leaveSwitch per chain, sent FIRST (before the view\'s own landing); none for a take or the pad stage', async () => {
  for (const [label, setup, expectEnd] of [
    ['left (Back)', null, 1],
    ['device (401)', (s) => { s.refuse = { p1: 'needs_auth' }; }, 1],
    ['profile (403 forbidden)', (s) => { s.refuse = { p1: 'forbidden' }; }, 1],
    ['failed (5xx / unreachable)', (s) => { s.refuse = { p1: 'unreachable' }; }, 1],
    ['taken (200)', () => {}, 0],
    ['the pad stage (403 pin_required)', (s) => { s.pins = { p1: '2468' }; }, 0],
  ]) {
    const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: 'p9' });
    let release = null;
    try {
      await session.refresh();
      const order = [];
      const leaveSwitch = shell.leaveSwitch;
      shell.leaveSwitch = (...args) => { order.push('leaveSwitch'); return leaveSwitch(...args); };
      if (setup) setup(shell);
      else release = silentShell(shell);
      const asked = session.ask('p1').then(() => order.push('landing:in'), (error) => order.push(`landing:${error?.code}`));
      await flushAll();
      if (!setup) session.abandonAsks(); // Back: the user left the pick
      release?.();
      await asked;
      await flushAll();
      assert.equal(shell.switchLeaves.length, expectEnd, `${label}: ${expectEnd} leaveSwitch`);
      if (expectEnd && setup) assert.equal(order[0], 'leaveSwitch', `${label}: afterUser FIRST, then the intent's landing (${order.join(', ')})`);
    } finally {
      await cleanRegistry(release);
    }
  }
});

test('inUseNeed:a LOCKED key is ignored; a live user entry OWES (merge order: an end beats a renew, device beats profile, a PIN beats none); a live renewal entry FOLDS; else the dispatcher acts', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), { ...profile('p9'), hasPin: true }], activeProfileKey: 'p9' });
  let release = null;
  try {
    await session.refresh();
    assert.equal(session.inUseNeed('p9', 'renew'), 'act', 'nothing live: act');
    release = silentShell(shell);
    const asked = session.ask('p1').catch(() => {});
    await flushAll();
    assert.equal(session.inUseNeed('p9', 'renew'), 'owe');
    assert.deepEqual(session.owed, { key: 'p9', pin: null, end: null }, 'a renew owed');
    session.inUseNeed('p9', 'pin');
    assert.deepEqual(session.owed, { key: 'p9', pin: true, end: null }, 'a PIN beats none');
    session.inUseNeed('p9', 'profile');
    assert.deepEqual(session.owed, { key: 'p9', pin: true, end: 'profile' }, 'an end beats a renew');
    session.inUseNeed('p9', 'device');
    session.inUseNeed('p9', 'profile');
    session.inUseNeed('p9', 'renew');
    assert.deepEqual(session.owed, { key: 'p9', pin: true, end: 'device' }, 'device beats profile; a later renew changes nothing');
    session.leaveAll();
    assert.equal(session.owed, null, 'leaveAll clears owed');
    release();
    await asked;
    await flushAll();
    const renewing = session.renew('p9', { padWanted: true });
    assert.equal(session.inUseNeed('p9', 'renew'), 'fold', 'a live renewal entry for the key: fold');
    assert.equal(session.renewalOf('p9'), renewing, 'a renew word folds into it (its own call covers it)');
    session.leaveAll();
    session.lock('p9', await shell.getState());
    // (A LOCKED key's words are ignored — except, with no user entry live, its `device` end, which acts: sign-in with the one word.)
    assert.equal(session.inUseNeed('p9', 'profile'), 'ignore', 'a LOCKED key is not in use — no word, no pad');
    assert.equal(session.inUseNeed('p9', 'device'), 'act', 'a LOCKED key\'s device end with no entry live acts (endAccess: sign-in, the one word)');
    shell.gate = null;
    await session.activate('p9', '0000'); // (the lock lifted by a PIN's take: no lock left for the next case)
    assert.equal(session.current.locked, null);
  } finally {
    await cleanRegistry(release);
  }
});

test('keeps():a nobody-commit keeps the in-use key only under its own wanted pad AND while the shell lists it signed in', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [{ ...profile('p9'), hasPin: true }], activeProfileKey: 'p9' });
  try {
    await session.refresh();
    session.renew('p9', { padWanted: true });
    shell.state.activeProfileKey = null; // the shell's access ended (a PIN set, …): nobody in use
    await session.refresh();
    assert.equal(session.current.activeProfileKey, 'p9', 'its pad is due — the paused film kept for its PIN');
    assert.equal(session.keeps('p9', await shell.getState()), true);
    shell.state.profiles = [{ ...profile('p9'), hasPin: true, remembered: false }]; // the sign-in ended too
    await session.refresh();
    assert.equal(session.current.activeProfileKey, null, 'never past the server\'s sign-in fact');
    session.leaveAll();
    shell.state.profiles = [{ ...profile('p9'), hasPin: true }];
    shell.state.activeProfileKey = 'p9';
    await session.refresh();
    session.renew('p9', { padWanted: false });
    shell.state.activeProfileKey = null;
    await session.refresh();
    assert.equal(session.current.activeProfileKey, null, 'no pad wanted: the commit stands');
  } finally {
    await cleanRegistry(null);
  }
});

test('the discharge: a renew word FOLDED while its leaveSwitch reply is out re-mints at the reply, never a plain restore; with nothing owed it restores; each chain end closes its OWN window (no joining)', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p2'), profile('p9')], activeProfileKey: 'p9' });
  const seen = [];
  session.configure({ renew: (entry) => { seen.push(`renew:${entry.key}`); session.leave(entry); }, restore: () => seen.push('restore') });
  let release = null;
  try {
    await session.refresh();
    let answer = null;
    shell.leaveGate = () => new Promise((resolve) => { answer = resolve; });
    release = silentShell(shell);
    void session.ask('p1').catch(() => {});
    await flushAll();
    session.abandonAsks(); // chain 1 ends: the discharge for p9, its reply held
    await flushAll();
    assert.equal(session.renewalOf('p9')?.kind, 'discharge', 'a discharge for the key in use when the chain began');
    assert.equal(session.inUseNeed('p9', 'renew'), 'fold');
    answer();
    await flushAll();
    assert.deepEqual(seen, ['renew:p9'], 'the folded renew is read at the reply: a re-mint, never a plain restore');
    assert.equal(session.owed, null, 'owed is null after the reply');
    shell.leaveGate = null;
    void session.ask('p2').catch(() => {});
    await flushAll();
    session.abandonAsks();
    await flushAll();
    assert.deepEqual(seen, ['renew:p9', 'restore'], 'nothing owed: the restore');
    shell.leaveGate = () => new Promise(() => {}); // a close that never answers
    void session.ask('p1').catch(() => {});
    await flushAll();
    session.abandonAsks();
    void session.ask('p2').catch(() => {});
    await flushAll();
    session.abandonAsks();
    await flushAll();
    assert.equal(shell.switchLeaves.length, 4, 'two chain ends inside one pending close send TWO leaveSwitch (no joining)');
  } finally {
    shell.leaveGate = null;
    session.configure({ renew: undefined, restore: undefined });
    await cleanRegistry(release);
  }
});

test('leaveAll at a user op: Sign out of the in-use profile with a pick unanswered drops its activation, sends NO leaveSwitch (no afterUser), and clears owed', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: 'p9' });
  let release = null;
  try {
    await session.refresh();
    release = silentShell(shell);
    const asked = session.ask('p1').then(() => 'in', (error) => error?.code ?? 'error');
    await flushAll();
    session.inUseNeed?.('p9', 'pin');
    shell.gate = null;
    await session.signOut('p9');
    assert.deepEqual(shell.settles, [['p1', false]], 'the op left the pick: its drop');
    assert.deepEqual(shell.switchLeaves, [], 'no afterUser at a user op');
    assert.equal(session.owed ?? null, null, 'owed cleared');
    release();
    assert.equal(await asked, 'superseded');
  } finally {
    await cleanRegistry(release);
  }
});

test('`behind`: a lock and the cancelled pad\'s refresh are commits BEHIND the user; any other commit is not', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p9')], activeProfileKey: 'p9' });
  try {
    await session.refresh();
    assert.equal(session.current.behind, false, 'an ordinary commit');
    session.lock('p9', await shell.getState());
    assert.equal(session.current.behind, true, 'lock: behind');
    await session.refresh();
    assert.equal(session.current.behind, false, 'the next commit clears it');
    await session.refresh(null, { behind: true });
    assert.equal(session.current.behind, true, 'the cancelled pad\'s refresh / endAccess(\'profile\')\'s refresh: behind');
    await session.refresh();
  } finally {
    await cleanRegistry(null);
  }
});

// (No `kind === 'boot'` assertion: no product code reads the label. What this case pins by behaviour: the boot's ask is a
// user-slot registry entry, so its leave drops its activation at once and its un-taken chain end closes with ONE leaveSwitch and
// NO discharge, nothing being in use at boot (afterUser's no-key path). The boot's `waiting` / pad-stage half is the pad-stage cases'.)
test('the boot entry: the boot\'s ask is the registry\'s — left, its activation dropped at once and its chain closed by ONE leaveSwitch with NO discharge (nothing in use at boot)', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const shell = onlyProfile();
  let release = null;
  try {
    release = silentShell(shell);
    const boot = bootNow();
    await flushAll();
    assert.ok(session.asking('p1'), 'the boot\'s ask is in the user slot');
    session.abandonAsks();
    assert.deepEqual(shell.settles, [['p1', false]], 'the boot ask\'s activation dropped AT the leave');
    await flushAll();
    assert.deepEqual(shell.switchLeaves, [null], 'one leaveSwitch, no discharge (nothing in use)');
    assert.equal(session.renewalOf?.('p1') ?? null, null);
    t.mock.timers.tick(1000); // (the boot's design wait, ASK_WAIT_MS)
    await flushAll();
    void boot;
  } finally {
    await cleanRegistry(release);
  }
});

test('leaveAll at the other user ops: connect, and Remove of the in-use profile, with a pick unanswered — its drop, no leaveSwitch, owed cleared', async () => {
  for (const [label, op] of [
    ['connect', () => session.connect('http://other')],
    ['Remove of the in-use profile', () => session.forget('p9')],
  ]) {
    const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: 'p9' });
    let release = null;
    try {
      await session.refresh();
      release = silentShell(shell);
      const asked = session.ask('p1').then(() => 'in', (error) => error?.code ?? 'error');
      await flushAll();
      session.inUseNeed?.('p9', 'pin');
      shell.gate = null;
      await op();
      assert.deepEqual(shell.settles, [['p1', false]], `${label}: the op left the pick (its drop)`);
      assert.deepEqual(shell.switchLeaves, [], `${label}: no afterUser at a user op`);
      assert.equal(session.owed ?? null, null, `${label}: owed cleared`);
      release();
      assert.equal(await asked, 'superseded', label);
    } finally {
      await cleanRegistry(release);
    }
  }
});

// the in-use profile's PENDING RENEWAL (a no-PIN
// label: the renewal in the renewal slot, `padWanted` false) met by each user op — Sign out, Remove of the in-use profile, connect. Each leaves the renewal through leaveAll
// (quiet — no afterUser, no leaveSwitch), clears owed, and the op's commit keeps NOTHING for the in-use profile (no keep: the renewal is gone, and a no-PIN
// the renewal never keeps). the renewal is made through session.renew (main.js's dispatcher calls it). The add-profile form's device leg ("the form is
// never yanked, the film dropped on the device end") is main.js's and Electron's.
test('a pending renewal of the in-use profile (no-PIN, and pad-wanting) met by Sign out / Remove of it / connect — the renewal left (leaveAll), no leaveSwitch, owed null, nothing kept for the in-use profile', async () => {
  for (const [label, op, padWanted] of [
    ['Sign out', () => session.signOut('p9')],
    ['Remove of the in-use profile', () => session.forget('p9')],
    ['connect', () => session.connect('http://other')],
  ].flatMap(([name, fn]) => [[`${name} (no-PIN the renewal)`, fn, false], [`${name} (pad-wanting the renewal)`, fn, true]])) {
    const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: 'p9' });
    try {
      await session.refresh();
      // (Each assertion below can fail. the renewal wants its pad (`padWanted`),
      // so keeps() WOULD keep the in-use profile if the renewal stayed live; the keep is judged against the state BEFORE the op (the in-use profile listed and signed in — the op's own facts
      // drop the in-use profile whatever the renewal does); a renew word arrives while a user pick is live, so it is OWED before the op. "The renderer's in-use key
      // is the shell's after the op" is not asserted: the op's own facts list the in-use profile signed out / gone, so nothing could keep the in-use profile there.)
      const before = await shell.getState();
      // (Both legs for each op: a no-PIN renewal — padWanted false — and a pad-wanting one, where keeps() WOULD keep the in-use profile while the renewal is live.)
      const r = session.renew?.('p9', { padWanted });
      assert.ok(r && session.renewalOf('p9') === r, `${label}: the in-use profile's renewal pending in the renewal slot`);
      assert.equal(session.keeps('p9', before), padWanted, `${label}: precondition — keeps() would keep the in-use profile while its renewal is live exactly when the renewal wants its pad`);
      let releasePick = null;
      shell.gate = async (key) => { if (key === 'p1') await new Promise((resolve) => { releasePick = resolve; }); };
      const pick = session.ask('p1').catch(() => null);
      await flushAll();
      assert.equal(session.inUseNeed?.('p9', 'renew'), 'owe', `${label}: precondition — the renew word is OWED while the pick is live`);
      assert.notEqual(session.owed ?? null, null, `${label}: precondition — owed set`);
      shell.gate = null;
      await op();
      releasePick?.();
      await pick;
      assert.equal(session.renewalOf('p9'), null, `${label}: the op LEFT the in-use profile's pending renewal (leaveAll)`);
      assert.equal(session.isCurrent(r), false, `${label}: the renewal is no longer live`);
      assert.deepEqual(shell.switchLeaves, [], `${label}: no afterUser at a user op`);
      assert.equal(session.owed ?? null, null, `${label}: owed cleared`);
      assert.equal(session.keeps('p9', before), false, `${label}: nothing kept for the in-use profile (the renewal left)`);
    } finally {
      shell.gate = null;
      await cleanRegistry(null);
    }
  }
});

// The other order: the ask's 200 is PARKED, then the user leaves before the
// renderer reads it — the leave's drop (null: the profile's latest activation) unparks it at once, and send's late NAMED drop
// follows, naming ITS park. A left ask never takes (the abandoned check after the answer).
test('the left ask\'s 200 parked BEFORE the leave — the leave drops it at once, the late drop names ITS park, and nothing is taken', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p0'), profile('p1')], activeProfileKey: 'p0' });
  let release = null;
  try {
    await session.refresh();
    await session.ask('p1');
    assert.deepEqual(shell.parks, [1]);
    shell.settles.length = 0;
    shell.afterPark = () => new Promise((resolve) => { release = resolve; });
    const left = session.ask('p0').then(() => 'in', (error) => error?.code ?? 'error');
    await flushAll();
    assert.equal(shell.parked?.key, 'p0', 'the 200 parked (its answer not yet read)');
    session.abandonAsks(); // the user left it
    assert.equal(shell.parked, null, 'the leave dropped the park at once');
    shell.afterPark = null;
    release();
    assert.equal(await left, 'superseded');
    await flushAll();
    assert.deepEqual(shell.parks, [1, null, 2], 'the leave\'s drop (null), then the late drop naming ITS park (2)');
    assert.deepEqual(shell.settles.filter(([, take]) => take), [], 'a left ask never takes');
    assert.equal(session.current.activeProfileKey, 'p1');
  } finally {
    shell.afterPark = null;
    await cleanRegistry(release);
  }
});

// A take ends the chain TAKEN — the in-use need owed meanwhile is moot (`owed = null`), no afterUser.
// Both take paths: the ask's parked 200 (its `done`), and a PIN's un-parked take after pin_required (the pad's activate).
test('a take clears owed and ends the chain with no afterUser — the ask\'s take, and a PIN\'s take after pin_required', async () => {
  for (const [label, pins] of [['the ask\'s take', null], ['a PIN\'s take', { p1: '2468' }]]) {
    const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: 'p9' });
    let release = null;
    try {
      await session.refresh();
      if (pins) shell.pins = pins;
      release = silentShell(shell);
      const asked = session.ask('p1').then(() => 'in', (error) => error?.code ?? 'error');
      await flushAll();
      assert.equal(session.inUseNeed('p9', 'pin'), 'owe', label);
      shell.gate = null;
      release();
      const answer = await asked;
      if (pins) {
        assert.equal(answer, 'pin_required', label);
        await session.activate('p1', '2468'); // the pad's PIN (today's un-parked mint)
      } else assert.equal(answer, 'in', label);
      await flushAll();
      assert.equal(session.current.activeProfileKey, 'p1', `${label}: taken`);
      assert.equal(session.owed, null, `${label}: owed cleared at the take`);
      assert.deepEqual(shell.switchLeaves, [], `${label}: no afterUser`);
    } finally {
      await cleanRegistry(release);
    }
  }
});

// a CURRENT entry (nobody left it) whose take answers `superseded` is an un-taken
// chain end: afterUser('failed') — exactly one leaveSwitch, and the discharge for the profile in use.
test('a current pick whose TAKE answers superseded ends its chain un-taken — one leaveSwitch, the discharge', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: 'p9' });
  try {
    await session.refresh();
    shell.afterPark = () => { shell.choices += 1; }; // another choice reached the shell before the take (not the user's leave)
    const asked = await session.ask('p1').then(() => 'in', (error) => error?.code ?? 'error');
    shell.afterPark = null;
    await flushAll();
    // (The shell's `superseded` for a CURRENT entry is re-read; the picked profile still listed and signed in → the plain failure `switch_failed`
    // with its toast.)
    assert.equal(asked, 'switch_failed', 'the take was refused (the picked profile listed and signed in → a plain failure)');
    assert.deepEqual(shell.settles, [['p1', true]], 'a current entry: its take, no drop');
    assert.deepEqual(shell.switchLeaves, ['p9'], 'the failed chain end: exactly one leaveSwitch');
    assert.equal(session.current.activeProfileKey, 'p9');
  } finally {
    shell.afterPark = null;
    await cleanRegistry(null);
  }
});

// ---- A chain end with nothing in use, a leave whose close throws, the defensive commit ----------------------------------------
// afterUser: "Nothing in use … no discharge entry is made and the reply is dropped", and the session is never idle with
// owed ≠ null: a chain with nothing in use at its start whose end leaves an owed need behind would hand it to some LATER discharge.
test('afterUser with NOTHING in use clears owed: one leaveSwitch, no discharge, no owed need left behind', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: null });
  let release = null;
  try {
    await session.refresh();
    release = silentShell(shell);
    const asked = session.ask('p1').catch(() => {});
    await flushAll();
    assert.equal(session.inUseNeed('p9', 'renew'), 'owe', 'a word owed while the pick is live (the claim residual)');
    session.abandonAsks();
    await flushAll();
    assert.deepEqual(shell.switchLeaves, [null], 'the chain end: its own leaveSwitch');
    assert.equal(session.renewalOf('p9'), null, 'no discharge (nothing was in use)');
    assert.equal(session.owed, null, 'the no-discharge chain end leaves no owed need behind');
    release();
    await asked;
  } finally {
    await cleanRegistry(release);
  }
});

// leave() ran the drop, the pad's close and the held submit's cancel inside try / finally with no catch — a pad whose close
// threw left the entry ABANDONED but still in its slot (a zombie: a re-ask joined its dead promise, the chain never ended).
// leave(E) takes E out of its slot and, the slot emptied and the chain not taken, runs afterUser('left').
test('a leave whose pad close THROWS still takes the entry out of its slot and ends its chain: no zombie (a re-ask makes a NEW entry; one leaveSwitch; one drop)', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: 'p9' });
  let release = null;
  try {
    await session.refresh();
    release = silentShell(shell);
    void session.ask('p1').catch(() => {});
    await flushAll();
    const entry = session.asking('p1');
    entry.pad = { close() { throw new Error('the pad failed to close'); } };
    let thrown = null;
    try { session.abandonAsks(); } catch (error) { thrown = error; }
    await flushAll();
    assert.equal(thrown, null, 'the leave completes (the pad\'s own failure is not the leave\'s)');
    assert.equal(entry.abandoned, true);
    assert.equal(session.asking('p1'), null, 'the left entry is out of its slot (no zombie)');
    assert.equal(shell.switchLeaves.length, 1, 'its chain ended — one leaveSwitch');
    assert.deepEqual(shell.settles, [['p1', false]], 'its activation dropped once');
    void session.ask('p1').catch(() => {});
    await flushAll();
    assert.notEqual(session.asking('p1'), entry, 'a re-ask makes a NEW entry (never joins the left one)');
  } finally {
    await cleanRegistry(release);
  }
});

// The leaveSwitch reply with nothing held: an owed end ends the access; an owed PIN gets its pad (the in-use profile kept under it); anything else
// is the defensive refresh. So an owed RENEW with nothing held is the defensive commit, never the discharge's re-mint (there is no
// access to re-mint: it would answer { ok: false } with nothing sent, then pin_required → a PIN pad no server answer asked for).
test('an owed renew with NOTHING held at the reply is the defensive commit, never a re-mint; an owed renew with the access held re-mints', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: 'p9' });
  const seen = [];
  session.configure({ renew: (entry) => { seen.push(`renew:${entry.key}`); session.leave(entry); }, refresh: () => seen.push('refresh'), restore: () => seen.push('restore') });
  const leaveSwitch = shell.leaveSwitch;
  let release = null;
  try {
    await session.refresh();
    for (const [held, expected] of [[false, 'refresh'], [true, 'renew:p9']]) {
      seen.length = 0;
      shell.leaveSwitch = async () => { shell.switchLeaves.push('p9'); return { key: 'p9', held, outcome: 'none' }; };
      release = silentShell(shell);
      const asked = session.ask('p1').catch(() => {});
      await flushAll();
      assert.equal(session.inUseNeed('p9', 'renew'), 'owe');
      session.abandonAsks();
      await flushAll();
      assert.deepEqual(seen, [expected], `an owed renew, the reply held: ${held} → ${expected}`);
      assert.equal(session.owed, null, 'owed is null after the reply');
      release();
      await asked;
      release = null;
      await flushAll();
    }
  } finally {
    shell.leaveSwitch = leaveSwitch;
    session.configure({ renew: undefined, refresh: undefined, restore: undefined });
    await cleanRegistry(release);
  }
});

// ---- The pad stage: the boot's `waiting`, the PIN take of a KEPT entry, the Remove entry ------------------------------------------
// "The entry is kept (pad stage), and its view calls openAuthPad(entry) at once"; `done` keeps a pad-stage entry; the boot returns
// `waiting` too; `intent(kind)`; a take of a KEPT entry ends it.

test('boot: the only profile answered pin_required IN TIME — boot returns its entry as `waiting`, kept in its pad stage (no chain end); the boot pad cancelled → ONE leaveSwitch, no discharge', async () => {
  const shell = onlyProfile({ hasPin: true });
  try {
    shell.pins = { p1: '2468' };
    const result = await session.boot();
    assert.equal(result.pinFor?.key, 'p1');
    assert.ok(result.waiting, 'the boot hands its entry on (the pad opens over IT: openAuthPad(waiting)) — never dropped at the in-time pin_required');
    assert.equal(session.asking('p1'), result.waiting, 'kept in the user slot (its pad stage)');
    assert.deepEqual(shell.switchLeaves, [], 'the pad stage is no chain end');
    session.leave(result.waiting); // (the boot pad cancelled: the pad's leave)
    await flushAll();
    assert.deepEqual(shell.switchLeaves, [null], 'one close; nothing in use at boot, so no discharge');
  } finally {
    await cleanRegistry(null);
  }
});

test('the `done` pad stage: a pick answered pin_required is KEPT — live in the user slot (an in-use word is OWED), no chain end; its pad\'s cancel ends the chain once', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: 'p9' });
  try {
    await session.refresh();
    shell.pins = { p1: '2468' };
    assert.equal(await session.ask('p1').then(() => 'in', (error) => error?.code), 'pin_required');
    const entry = session.asking('p1');
    assert.ok(entry, 'kept (the pad stage): its view opens ITS pad over it');
    assert.deepEqual(shell.switchLeaves, [], 'no chain end at pin_required');
    assert.equal(session.inUseNeed('p9', 'pin'), 'owe', 'a user pad is up — the in-use profile\'s word is owed, never a second pad');
    session.leave(entry); // (its pad cancelled: the pad's leave)
    await flushAll();
    assert.deepEqual(shell.switchLeaves, ['p9'], 'one chain end (afterUser), the discharge for the profile in use');
  } finally {
    await cleanRegistry(null);
  }
});

test('the PIN take ends the KEPT entry: claimed BEFORE the take\'s commit (a route change the commit makes leaves nothing), out of the slot after — no chain end, owed cleared', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: 'p9' });
  let off = null;
  try {
    await session.refresh();
    shell.pins = { p1: '2468' };
    assert.equal(await session.ask('p1').then(() => 'in', (error) => error?.code), 'pin_required');
    const entry = session.asking('p1');
    assert.equal(session.inUseNeed('p9', 'renew'), 'owe');
    // main.js onPhase → the router's change → abandonAsks() when the route leaves the picker (main.js:306): DURING the commit.
    off = session.state.subscribe((next) => { if (next.phase === 'app') session.abandonAsks(); });
    await session.activate('p1', '2468'); // the pad's PIN (an un-parked mint)
    await flushAll();
    assert.equal(session.current.activeProfileKey, 'p1', 'taken');
    assert.equal(entry.abandoned, false, 'the commit\'s route change never LEFT the taken entry');
    assert.deepEqual(shell.switchLeaves, [], 'a take is no un-taken chain end');
    assert.equal(session.asking('p1'), null, 'the kept entry ended by its take (no zombie in the slot)');
    assert.equal(session.owed, null, 'the need owed meanwhile is moot');
    assert.equal(session.inUseNeed('p1', 'pin'), 'act', 'nothing live after the take');
  } finally {
    off?.();
    await cleanRegistry(null);
  }
});

test('an un-parked PIN mint: Escape while the PIN is out, both orders — one chain end, no zombie entry (what the PIN\'s 200 after the leave does is deferred to the next version)', async () => {
  for (const order of ['escape first', '200 first']) {
    const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: 'p9' });
    let release = null;
    try {
      await session.refresh();
      shell.pins = { p1: '2468' };
      assert.equal(await session.ask('p1').then(() => 'in', (error) => error?.code), 'pin_required');
      const entry = session.asking('p1');
      release = silentShell(shell);
      const minted = session.activate('p1', '2468').then(() => 'in', (error) => error?.code);
      await flushAll();
      if (order === 'escape first') {
        session.leave(entry);
        release();
        await minted;
      } else {
        release();
        assert.equal(await minted, 'in');
        session.leave(entry); // (the pad closes after its submit resolved: unlocked — a leave of a taken entry does nothing more)
      }
      await flushAll();
      assert.equal(session.asking('p1'), null, `${order}: no entry left in the slot`);
      assert.equal(shell.switchLeaves.length, order === 'escape first' ? 1 : 0, `${order}: ${order === 'escape first' ? 'one chain end (the leave)' : 'taken, no chain end'}`);
    } finally {
      await cleanRegistry(release);
    }
  }
});

test('intent(\'remove\'): the Remove pad\'s entry is a user-slot registry entry — registered FIRST, a pending pick left (its drop), the in-use word owed while it is live; left → one leaveSwitch', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p2'), profile('p9')], activeProfileKey: 'p9' });
  let release = null;
  try {
    await session.refresh();
    release = silentShell(shell);
    const pick = session.ask('p1').then(() => 'in', (error) => error?.code);
    await flushAll();
    const entry = session.intent('remove', profile('p2'));
    assert.equal(entry.kind, 'remove');
    assert.deepEqual(shell.settles, [['p1', false]], 'the pending pick left with its drop at once');
    assert.deepEqual(shell.switchLeaves, [], 'register-then-leave: no chain end mid-take-over');
    assert.equal(session.inUseNeed('p9', 'pin'), 'owe', 'a live user entry: owed');
    release();
    assert.equal(await pick, 'superseded');
    session.leave(entry);
    await flushAll();
    assert.deepEqual(shell.switchLeaves, ['p9'], 'its cancel ends the chain once');
  } finally {
    await cleanRegistry(release);
  }
});

test('Remove of the LOCKED in-use profile with its PIN (a user op reads "in use" as unlocked): forget leaves NOT its own Remove entry mid-submit; the unlocked in-use profile\'s Remove still leaves all', async () => {
  for (const locked of [true, false]) {
    const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: 'p9' });
    try {
      await session.refresh();
      if (locked) session.lock('p9', await shell.getState());
      const entry = session.intent('remove', profile('p9'));
      await session.forget('p9', locked ? { pin: '1357' } : {});
      assert.equal(entry.abandoned, !locked, locked ? 'the locked profile is not in use: its Remove entry stands (its pad closes by its own submit)' : 'the in-use profile\'s Remove leaves every entry first');
      assert.equal(shell.state.profiles.some((p) => p.key === 'p9'), false, 'removed');
    } finally {
      await cleanRegistry(null);
    }
  }
});

// ---- A discharge left, failed or folded ---------------------------------------------------------------------------------------
// "owed ⊕= the renewal's need: … pin for the renewal made by a PIN word whose pad read is in its getState await": a discharge settled `pin` (an owed PIN at its reply) has asked the pad opener for its pad; the pad opener is in its getState await (the
// `har` model records, mounts nothing). A press then LEAVES it (with owe): its PIN need must go into `owed` — never dropped — and
// land at the next chain's discharge; the left discharge may no longer mount.
test('a discharge settled `pin` — the pad opener in its getState await — LEFT by a press: its PIN need is carried into owed and lands at the next discharge; the left one may no longer mount', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p2'), profile('p9')], activeProfileKey: 'p9' });
  const har = [];
  session.configure({ har: (entry) => har.push(entry) });
  let release = null;
  try {
    await session.refresh();
    release = silentShell(shell);
    void session.ask('p1').catch(() => {});
    await flushAll();
    assert.equal(session.inUseNeed('p9', 'pin'), 'owe', 'the in-use profile\'s PIN word owed while p1\'s pick is live');
    session.abandonAsks(); // chain 1 ends: p9's discharge; its reply reads the owed PIN → 'pin' → the pad opener for the discharge
    await flushAll();
    assert.equal(har.length, 1, 'the pad opener asked for the discharge\'s pad');
    const first = har[0];
    assert.equal(first.kind, 'discharge');
    void session.ask('p2').catch(() => {}); // a press during the pad read's getState await: it leaves the discharge with owe
    await flushAll();
    assert.equal(first.abandoned, true, 'the press left the discharge');
    assert.deepEqual(session.owed, { key: 'p9', pin: true, end: null }, 'the discharge\'s PIN need carried into owed');
    assert.equal(typeof session.mayMountInUse === 'function' ? session.mayMountInUse(first) : session.isCurrent(first), false, 'the left discharge may no longer mount');
    session.abandonAsks(); // chain 2 ends un-taken
    await flushAll();
    assert.equal(har.length, 2, 'the carried PIN lands at the next discharge (one pad)');
    assert.equal(har[1].kind, 'discharge');
    assert.notEqual(har[1], first);
    assert.equal(session.owed, null, 'read at that reply');
  } finally {
    session.configure({ har: undefined });
    await cleanRegistry(release);
  }
});

// One outcome per entry: a PIN word folded into the discharge reads the discharge's pad (the reply `pin` then settles nothing new). Both orders of a PIN
// word folded into the discharge and the discharge's reply 'none'. The PIN word first: the pad read, then the reply is ignored (no restore under the
// pad, the discharge stays the slot's). The reply first: the restore, the discharge ends; the PIN word then finds no renewal entry ('act').
test('a PIN word folded into a discharge before its reply — the reply settles nothing new (no restore under the pad); the reply first — the restore, and the word is acted', async () => {
  for (const order of ['the PIN word first', 'reply first']) {
    const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: 'p9' });
    const seen = [];
    session.configure({ har: (entry) => seen.push(`har:${entry.kind}`), restore: () => seen.push('restore'), renew: (entry) => { seen.push('renew'); session.leave(entry); } });
    let release = null;
    try {
      await session.refresh();
      let answer = null;
      shell.leaveGate = () => new Promise((resolve) => { answer = resolve; });
      release = silentShell(shell);
      void session.ask('p1').catch(() => {});
      await flushAll();
      session.abandonAsks(); // p9's discharge, its reply held
      await flushAll();
      const discharge = session.renewalOf('p9');
      if (order === 'the PIN word first') {
        assert.equal(session.inUseNeed('p9', 'pin'), 'fold', `${order}: folded into the discharge`);
        answer();
        await flushAll();
        assert.deepEqual(seen, ['har:discharge'], `${order}: the pad read once; the reply (none) settles nothing new — no restore under the in-use profile's pad`);
        assert.equal(session.renewalOf('p9'), discharge, `${order}: the discharge stays the slot's entry (its pad)`);
      } else {
        answer();
        await flushAll();
        assert.equal(session.inUseNeed('p9', 'pin'), 'act', `${order}: the discharge ended at its reply — the word is acted`);
        assert.deepEqual(seen, ['restore'], `${order}: the restore`);
      }
    } finally {
      shell.leaveGate = null;
      session.configure({ har: undefined, restore: undefined, renew: undefined });
      await cleanRegistry(release);
    }
  }
});

// A discharge whose leaveSwitch IPC REJECTS. The leaveSwitch closes nothing (auth.cjs: `outcome: 'none'`), so its
// failure says nothing about the in-use profile's token: the owed need decides as at a reply — the restore when nothing is owed, never a pad for a
// PIN label (a playing film's profile renews silently); an owed PIN still gets its pad, an owed renew its re-mint.
test('a discharge whose leaveSwitch REJECTS (it closed nothing) — the owed need decides: the restore with nothing owed (no pad for a PIN label), an owed PIN its pad, an owed renew its re-mint', async () => {
  for (const owe of [null, 'pin', 'renew']) {
    const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), { ...profile('p9'), hasPin: true }], activeProfileKey: 'p9' });
    const seen = [];
    session.configure({ har: (entry) => seen.push(`har:${entry.key}`), restore: () => seen.push('restore'), renew: (entry) => { seen.push(`renew:${entry.key}`); session.leave(entry); } });
    let release = null;
    try {
      await session.refresh();
      shell.leaveSwitch = async () => { shell.switchLeaves.push(shell.state.activeProfileKey); throw { code: 'internal', message: 'x' }; };
      release = silentShell(shell);
      void session.ask('p1').catch(() => {});
      await flushAll();
      if (owe) assert.equal(session.inUseNeed('p9', owe), 'owe');
      session.abandonAsks();
      await flushAll();
      assert.equal(shell.switchLeaves.length, 1, `owed ${owe}: one close`);
      assert.deepEqual(seen, owe === 'pin' ? ['har:p9'] : owe === 'renew' ? ['renew:p9'] : ['restore'], `owed ${owe}: the owed need decides (a pad only for an owed PIN)`);
      assert.equal(session.owed, null, `owed ${owe}: read at the rejection`);
    } finally {
      session.configure({ har: undefined, restore: undefined, renew: undefined });
      await cleanRegistry(release);
    }
  }
});

// ---- Locked and latched keys, a claimed take under an end, enterApp's leaveRenewal -----------------------------------------
// `endLatched` is main.js's reader of its own end latch (`accessEnded !== null`), injected once through session.configure.

test('inUseNeed\'s first check for a LOCKED key — no entry live: its device end ACTS (sign-in, the one word), every other word is ignored; in a user row every word is ignored; owed stays null', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: 'p9' });
  let release = null;
  try {
    await session.refresh();
    session.lock('p9', await shell.getState());
    assert.equal(session.current.locked, 'p9', 'the in-use profile locked (its pad cancelled): not in use');
    assert.equal(session.inUseNeed('p9', 'device'), 'act', 'no entry live: a LOCKED key\'s device end → endAccess (device) (main.js:637–640\'s order)');
    for (const word of ['profile', 'renew', 'pin']) assert.equal(session.inUseNeed('p9', word), 'ignore', `no entry live: a LOCKED key's ${word} word is ignored`);
    assert.equal(session.owed, null, 'no entry live: nothing owed for a locked key');
    shell.gate = () => new Promise((resolve) => { release = resolve; });
    const k = session.ask('p1').catch((error) => error?.code ?? 'error');
    await flushAll();
    assert.ok(session.asking('p1'), 'a user entry is live (the picked profile\'s ask out)');
    for (const word of ['device', 'profile', 'renew', 'pin']) assert.equal(session.inUseNeed('p9', word), 'ignore', `user row: a LOCKED key's ${word} word is ignored`);
    assert.equal(session.owed, null, 'user row: a locked key owes nothing (no discharge would consume it)');
    shell.gate = null;
    release();
    await k;
  } finally {
    shell.gate = null;
    release?.();
    await flushAll();
    shell.state.activeProfileKey = null; // (the lock is dropped by a commit the shell no longer backs: no lock leaks into the next case)
    await session.refresh().catch(() => {});
    await cleanRegistry(null);
  }
});

test('an end LATCHED (endLatched) — an end word acts (endAccess dedupes or escalates), a renew or PIN word is ignored, with no entry live and in a user row; owed stays null', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: 'p9' });
  let release = null;
  try {
    await session.refresh();
    session.configure({ endLatched: () => true });
    for (const word of ['renew', 'pin']) assert.equal(session.inUseNeed('p9', word), 'ignore', `no entry live, latched: a ${word} word is ignored (the renewal's !accessEnded and the pad read's checks)`);
    for (const word of ['profile', 'device']) assert.equal(session.inUseNeed('p9', word), 'act', `no entry live, latched: a ${word} end goes to endAccess (its dedupe / escalation)`);
    session.configure({ endLatched: undefined });
    shell.gate = () => new Promise((resolve) => { release = resolve; });
    const k = session.ask('p1').catch((error) => error?.code ?? 'error');
    await flushAll();
    session.configure({ endLatched: () => true });
    for (const word of ['renew', 'pin']) assert.equal(session.inUseNeed('p9', word), 'ignore', `user row, latched: a ${word} word is ignored, never owed`);
    assert.equal(session.inUseNeed('p9', 'device'), 'act', 'user row, latched: a device end goes to endAccess (the escalation leaves the chain once)');
    assert.equal(session.owed, null, 'latched: nothing owed');
    shell.gate = null;
    release();
    await k;
  } finally {
    session.configure({ endLatched: undefined });
    shell.gate = null;
    await cleanRegistry(release);
  }
});

test('a press during an end\'s latch starts its chain with inUseAtStart null — its un-taken end sends exactly ONE leaveSwitch and makes NO discharge for the ended profile', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: 'p9' });
  let releaseLeave = null;
  try {
    await session.refresh();
    assert.equal(session.current.locked, null, 'precondition: the in-use profile is in use, not locked (a lock would make inUseAtStart null by itself)');
    session.configure({ endLatched: () => true });
    shell.leaveGate = () => new Promise((resolve) => { releaseLeave = resolve; }); // (the reply held: a discharge would stand in the discharge awaiting its reply)
    shell.refuse = { p1: 'unreachable' };
    assert.equal(await session.ask('p1').then(() => 'in', (error) => error?.code ?? 'error'), 'unreachable', 'the picked profile\'s ask failed (an un-taken end)');
    await flushAll();
    assert.deepEqual(shell.switchLeaves, ['p9'], 'the chain\'s end: its OWN leaveSwitch, exactly once');
    assert.equal(session.renewalOf('p9'), null, 'no discharge for the ended profile (inUseAtStart null while latched)');
    assert.equal(session.owed, null);
  } finally {
    session.configure({ endLatched: undefined });
    shell.refuse = null;
    shell.leaveGate = null;
    releaseLeave?.();
    await cleanRegistry(null);
  }
});

test('the latch read ALONE: the latch set at the press and LIFTED by a commit before the chain\'s un-taken end — the chain began with inUseAtStart null, so its end makes NO discharge for the ended profile', async () => {
  // (afterUser's own latch read cannot decide here — the latch is gone at the end — so only the press's read at
  // the chain's start (inUseAtStart null while latched) keeps the ended profile from a discharge.
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: 'p9' });
  let latched = true;
  let release = null;
  let releaseLeave = null;
  try {
    await session.refresh();
    assert.equal(session.current.locked, null, 'precondition: the in-use profile is in use, not locked (a lock would make inUseAtStart null by itself)');
    session.configure({ endLatched: () => latched });
    shell.gate = () => new Promise((resolve) => { release = resolve; });
    const k = session.ask('p1').then(() => 'in', (error) => error?.code ?? 'error');
    await flushAll();
    latched = false; // a commit (enterApp) cleared the end: the latch is lifted while the picked profile's chain is still live
    shell.leaveGate = () => new Promise((resolve) => { releaseLeave = resolve; }); // (the reply held: a discharge would stand in the discharge awaiting its reply)
    shell.refuse = { p1: 'unreachable' };
    shell.gate = null;
    release();
    assert.equal(await k, 'unreachable', 'the picked profile\'s ask failed (an un-taken end)');
    await flushAll();
    assert.equal(session.renewalOf('p9'), null, 'no discharge for the profile the latch ended (inUseAtStart null at the chain\'s start)');
    assert.equal(session.owed, null);
  } finally {
    session.configure({ endLatched: undefined });
    shell.refuse = null;
    shell.gate = null;
    shell.leaveGate = null;
    releaseLeave?.();
    await cleanRegistry(null);
  }
});

test('endAccess\'s leaveAll (an end latched) ends the live un-taken user chain through afterUser — exactly ONE leaveSwitch, no discharge; a user op\'s leaveAll (no latch) sends none', async () => {
  for (const latched of [true, false]) {
    const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: 'p9' });
    let release = null;
    let releaseLeave = null;
    try {
      await session.refresh();
      shell.gate = () => new Promise((resolve) => { release = resolve; });
      const k = session.ask('p1').then(() => 'in', (error) => error?.code ?? 'error');
      await flushAll();
      if (latched) session.configure({ endLatched: () => true });
      shell.leaveGate = () => new Promise((resolve) => { releaseLeave = resolve; }); // (the reply held: a discharge would stand in the discharge awaiting its reply)
      session.leaveAll();
      await flushAll();
      assert.deepEqual(shell.switchLeaves, latched ? ['p9'] : [], latched ? 'endAccess (latched): the chain closed by its one closer, afterUser(\'ended\') — once' : 'a user op (no latch): no afterUser');
      assert.equal(session.renewalOf('p9'), null, 'no discharge');
      assert.equal(session.owed, null);
      shell.leaveGate = null;
      releaseLeave?.();
      shell.gate = null;
      release();
      assert.equal(await k, 'superseded', 'the left ask\'s answer moves nothing');
      await flushAll();
      assert.equal(shell.switchLeaves.length, latched ? 1 : 0, 'no second close');
    } finally {
      session.configure({ endLatched: undefined });
      shell.gate = null;
      shell.leaveGate = null;
      releaseLeave?.();
      await cleanRegistry(release);
    }
  }
});

test('enterApp\'s leaveRenewal: a renewal-slot entry of ANOTHER key is LEFT (no owe); the in-use key\'s own stays', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: 'p9' });
  try {
    await session.refresh();
    const r = session.renew('p9', { padWanted: false });
    session.inUseNeed('p9', 'renew');
    session.leaveRenewal('p9');
    assert.equal(session.isCurrent(r), true, 'the renewal of the key entered is kept');
    session.leaveRenewal('p1');
    assert.equal(session.isCurrent(r), false, 'another key entered: the in-use profile\'s renewal is LEFT (its pad, if any, closed; its answer moves nothing)');
    assert.equal(session.renewalOf('p9'), null);
    assert.equal(session.owed, null, 'no owe: the in-use profile is no longer in use');
    assert.deepEqual(shell.switchLeaves, [], 'no chain end');
  } finally {
    await cleanRegistry(null);
  }
});

test('a CLAIMED take: endAccess\'s leaveAll leaves a claimed pick whose take is out — the take commits nothing of its own (endAccess\'s landing is the one landing)', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: 'p9' });
  let releaseTake = null;
  const settle = shell.settleAsk;
  try {
    await session.refresh();
    shell.settleAsk = async (key, take, park) => {
      if (take) await new Promise((resolve) => { releaseTake = resolve; });
      return settle(key, take, park);
    };
    const k = session.ask('p1').then(() => 'in', (error) => error?.code ?? 'error');
    await flushAll();
    assert.equal(session.asking('p1')?.claimed, true, 'the picked profile\'s 200 claimed; its take out');
    session.configure({ endLatched: () => true });
    session.leaveAll(); // endAccess (latched first, main.js:458–459)
    releaseTake();
    const outcome = await k;
    await flushAll();
    // (The exact answer, not "anything but in". The other order — the take answers, then endAccess's leaveAll lands during the commit
    // read — is deferred to the next version with the relock-abandoned case; the shell-side leg (a take installed in the shell, then left by the renderer) is
    // settleAsk's take line's.)
    assert.equal(outcome, 'superseded', 'the left take is no landing of its own: it answers superseded');
    assert.equal(session.current.activeProfileKey, 'p9', 'no commit of the picked profile\'s (endAccess\'s landing is the one landing)');
  } finally {
    session.configure({ endLatched: undefined });
    shell.settleAsk = settle;
    releaseTake?.();
    await cleanRegistry(null);
  }
});

// An END settled on a live renewal-slot entry (a word folded into the renewal while its pad is up) runs endAccess while that entry is still
// CURRENT, so endAccess's leaveAll leaves it and closes its pad (the leave, then endAccess) — if the slot were emptied first, endAccess's leaveAll would
// never reach the pad and it would stay over the way out. the renewal made for an acted PIN word (`padAsked`) owes its PIN when a press
// leaves it.
test('settle(end) runs endAccess while the entry is still current (its leaveAll closes the pad); a renewal made for a PIN word owes its PIN', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [{ ...profile('p9'), hasPin: true }], activeProfileKey: 'p9' });
  try {
    await session.refresh();
    const r = session.renew('p9', { padWanted: true });
    let closed = 0;
    r.pad = { open: true, close: () => { closed += 1; r.pad.open = false; } };
    let currentAtEA = null;
    session.configure({ endAccess: () => { currentAtEA = session.isCurrent(r); session.leaveAll(); } });
    session.settle(r, 'device');
    assert.equal(currentAtEA, true, 'endAccess runs while the entry is still current');
    assert.equal(closed, 1, 'endAccess\'s leaveAll closed the entry\'s pad (no pad over the way out)');
    assert.equal(session.renewalOf('p9'), null, 'the entry is out of its slot');
    session.configure({ endAccess: undefined });
    const pinR = session.renew('p9', { padWanted: true, padAsked: true });
    session.leave(pinR, { owe: true });
    assert.deepEqual(session.owed, { key: 'p9', pin: true, end: null }, 'the renewal of a PIN word, left with owe, owes its PIN — never a renew');
  } finally {
    session.configure({ endAccess: undefined });
    await cleanRegistry(null);
    void shell;
  }
});

// The discharge's HELD pad over the discharge's final outcome: every reply, renewal answer and in-use word it can meet, and the design wait
// with no pad. main.js's design wait (ports.discharge) mounts the held pad through its pad read; here
// it is SIMULATED on the discharge exactly as auth-pad mounts it (`padAsked`, `held`, `pad`), and the pad opener's follow is modelled by reading the discharge's final outcome
// (`the discharge.final`: 'in' → dismissed, the pad's close then leaves the discharge; 'pin' → it stays). A one-outcome guard in settle that swallowed
// every non-end outcome once a pad is up would leave the held pad blind to the discharge's outcome (a dead pad), and the re-mint would never run under it.
const heldPadShell = (extra = {}) => fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), { ...profile('p9'), hasPin: true }], activeProfileKey: 'p9', ...extra });
function recordingPorts(shell) {
  const seen = [];
  const at = { keepsAtRefresh: null };
  session.configure({
    renew: (entry) => seen.push(`renew:${entry.key}`), // (renewAccess({ entry }) — its answer arrives later as conclude / settle)
    renewed: (entry) => seen.push(`renewed:${entry.key}`),
    restore: () => seen.push('restore'),
    refresh: () => { seen.push('refresh'); at.keepsAtRefresh = session.keeps('p9', shell.state); },
    har: (entry) => seen.push(`har:${entry.kind}`),
    endAccess: (kind) => { seen.push(`ea:${kind}`); session.leaveAll(); },
  });
  return { seen, at };
}
const clearPorts = () => session.configure({ renew: undefined, renewed: undefined, restore: undefined, refresh: undefined, har: undefined, endAccess: undefined });
// The chain (a p1 pick, its ask silent) ends un-taken with `owe` owed → p9's discharge, its leaveSwitch reply HELD; `reply` forces the reply's fields.
async function heldDischarge(shell, { owe = null, reply = null } = {}) {
  await session.refresh();
  let answer = null;
  shell.leaveGate = () => new Promise((resolve) => { answer = resolve; });
  if (reply) {
    const leaveSwitch = shell.leaveSwitch;
    shell.leaveSwitch = async () => { const base = await leaveSwitch(); return { ...base, ...reply }; };
  }
  const release = silentShell(shell);
  void session.ask('p1').catch(() => {});
  await flushAll();
  if (owe) assert.equal(session.inUseNeed('p9', owe), 'owe', `the ${owe} word owed while p1's pick is live`);
  session.abandonAsks();
  await flushAll();
  const d = session.renewalOf('p9');
  assert.equal(d?.kind, 'discharge', 'p9\'s discharge with its reply out (the discharge awaiting its reply)');
  return { d, release, answer: () => answer() };
}
// The design wait's held pad, as auth-pad mounts it, with the pad read's follow (askVerdict over the discharge's final outcome) and the leave on its close.
function mountHeldPad(d) {
  const pad = { open: true, submitting: false, closes: 0, dismissed: false };
  pad.close = () => {
    if (!pad.open) return;
    pad.open = false;
    pad.closes += 1;
    if (!(d.abandoned || d.claimed || d.ending || d.ended)) session.leave(d); // (auth-pad: a close that is not the entry's own end leaves it)
  };
  d.padAsked = true;
  d.held = { cancelled: false, cancel() { d.held.cancelled = true; } };
  d.pad = pad;
  const followed = { word: null };
  void d.final?.then((word) => { followed.word = word; if (word === 'in') { pad.dismissed = true; pad.close(); } });
  return { pad, followed };
}

test('a held discharge pad with an owed renew: the re-mint runs UNDER the held pad (once; the discharge stays current with its pad, owed null); the re-mint\'s 200 is the discharge\'s final outcome `in` (the pad dismissed); no restore of its own (the dismissal is the release)', async () => {
  const shell = heldPadShell();
  const { seen } = recordingPorts(shell);
  let release = null;
  try {
    const x = await heldDischarge(shell, { owe: 'renew' });
    release = x.release;
    const { pad, followed } = mountHeldPad(x.d);
    x.answer();
    await flushAll();
    assert.equal(seen.filter((s) => s === 'renew:p9').length, 1, 'an owed renew under the held pad: exactly one re-mint');
    assert.equal(session.isCurrent(x.d), true, 'the discharge stays live under its own held pad while the re-mint is out');
    assert.equal(pad.open, true, 'the held pad stays up while the re-mint is out');
    assert.equal(session.owed, null, 'owed null at the reply');
    session.conclude(x.d, 'in'); // (renewAccess after the re-mint's 200: renewed(); session.conclude(own, 'in'))
    await flushAll();
    assert.equal(followed.word, 'in', 'the discharge\'s final outcome is the re-mint\'s `in` — the held pad follows it (dismissed)');
    assert.equal(pad.dismissed, true, 'the held pad was dismissed');
    assert.deepEqual(seen.filter((s) => s === 'restore'), [], 'no restore of the discharge\'s own: the pad opener\'s unlocked path is the one release');
  } finally {
    shell.leaveGate = null;
    clearPorts();
    await cleanRegistry(release);
  }
});

test('a held discharge pad with nothing owed: the held pad follows `in` (dismissed; the pad\'s close ends the discharge) — no restore of its own, no re-mint, no refresh', async () => {
  const shell = heldPadShell();
  const { seen } = recordingPorts(shell);
  let release = null;
  try {
    const x = await heldDischarge(shell);
    release = x.release;
    const { pad, followed } = mountHeldPad(x.d);
    x.answer();
    await flushAll();
    assert.equal(followed.word, 'in', 'nothing owed: the held pad follows `in` (never a dead pad)');
    assert.equal(pad.dismissed, true, 'dismissed as unlocked');
    assert.equal(session.renewalOf('p9'), null, 'the discharge is out of its slot once its pad closed');
    assert.deepEqual(seen, [], 'no restore (the dismissal is the pad read\'s restore — exactly one release), no re-mint, no refresh');
  } finally {
    shell.leaveGate = null;
    clearPorts();
    await cleanRegistry(release);
  }
});

// (One test per leg: each leg's own assertion can fail even when an earlier leg stops.)
for (const leg of ['owed PIN at the chain', 'a PIN word folded in (a renew folded first)']) test('a held discharge pad [' + leg + ']: an owed PIN, and a PIN word before the reply — the held pad STAYS for the PIN (a typed PIN reads `pin`); a later reply settles nothing new — no re-mint under that pad, no restore, the discharge stays', async () => {
  {
    const shell = heldPadShell();
    const { seen } = recordingPorts(shell);
    let release = null;
    try {
      const x = await heldDischarge(shell, { owe: leg === 'owed PIN at the chain' ? 'pin' : null });
      release = x.release;
      const { pad, followed } = mountHeldPad(x.d);
      if (leg !== 'owed PIN at the chain') {
        assert.equal(session.inUseNeed('p9', 'renew'), 'fold', `${leg}: a renew word before the reply folds (owed ⊕= renew)`);
        assert.equal(session.inUseNeed('p9', 'pin'), 'fold', `${leg}: a PIN word folds into the discharge`);
        await flushAll();
        assert.equal(followed.word, 'pin', `${leg} (the held pad stays for the PIN; a typed PIN is sent now)`);
      }
      x.answer();
      await flushAll();
      assert.equal(followed.word, 'pin', `${leg}: the held pad stays for the PIN (its pad)`);
      assert.equal(pad.open, true, `${leg}: the pad stays up`);
      assert.equal(session.isCurrent(x.d), true, `${leg}: the discharge stays the slot's entry (its pad)`);
      assert.deepEqual(seen, [], `${leg}: the reply settles nothing new — no re-mint under a PIN pad, no restore, no second pad read`);
      assert.equal(session.owed, null, `${leg}: owed read at the reply`);
    } finally {
      shell.leaveGate = null;
      clearPorts();
      await cleanRegistry(release);
    }
  }
});

test('a held discharge pad, nothing held and nothing owed (the defensive branch): the leave FIRST — the held pad closes, nothing is kept — then the defensive refresh, once', async () => {
  const shell = heldPadShell();
  const { seen, at } = recordingPorts(shell);
  let release = null;
  try {
    const x = await heldDischarge(shell, { reply: { held: false } });
    release = x.release;
    const { pad } = mountHeldPad(x.d);
    x.answer();
    await flushAll();
    assert.deepEqual(seen, ['refresh'], 'defensive: one refresh (never a re-mint, never a restore)');
    assert.equal(pad.open, false, 'leave(the discharge) closed the held pad');
    assert.equal(x.d.abandoned, true, 'the discharge LEFT before the refresh');
    assert.equal(at.keepsAtRefresh, false, 'nothing is kept at the refresh (no held film with no pad)');
  } finally {
    shell.leaveGate = null;
    clearPorts();
    await cleanRegistry(release);
  }
});

test('a discharge with no pad, nothing held and nothing owed (a PIN-labelled the in-use profile): the discharge leaves its slot BEFORE the defensive refresh, so nothing is kept', async () => {
  const shell = heldPadShell();
  const { seen, at } = recordingPorts(shell);
  let release = null;
  try {
    const x = await heldDischarge(shell, { reply: { held: false } });
    release = x.release;
    x.answer();
    await flushAll();
    assert.deepEqual(seen, ['refresh'], 'defensive: one refresh');
    assert.equal(at.keepsAtRefresh, false, 'nothing is kept at the refresh — the discharge left first (else a PIN-labelled the in-use profile is kept with no pad: a held film nothing releases)');
    assert.equal(session.renewalOf('p9'), null, 'the discharge out of its slot');
  } finally {
    shell.leaveGate = null;
    clearPorts();
    await cleanRegistry(release);
  }
});

for (const [outcome, word] of [['installed', 'in'], ['pin', 'pin'], ['failed', 'pin']]) test('a held discharge pad [' + outcome + '] (forced: the shell answers `none` only): installed follows `in` (dismissed) with ONE renewed(); a PIN or a failure stays for the PIN', async () => {
  {
    const shell = heldPadShell();
    const { seen } = recordingPorts(shell);
    let release = null;
    try {
      const x = await heldDischarge(shell, { reply: { outcome } });
      release = x.release;
      const { pad, followed } = mountHeldPad(x.d);
      x.answer();
      await flushAll();
      if (word === 'in') {
        assert.deepEqual(seen, ['renewed:p9'], `${outcome}: renewed() exactly once, no restore of its own`);
        assert.equal(followed.word, 'in', `${outcome}: the held pad follows \`in\` (dismissed as unlocked)`);
        assert.equal(pad.dismissed, true, `${outcome}: dismissed`);
      } else {
        assert.equal(followed.word, 'pin', `${outcome}: the held pad stays for the PIN (its pad)`);
        assert.equal(pad.open, true, `${outcome}: the pad stays up`);
        assert.equal(session.isCurrent(x.d), true, `${outcome}: the discharge stays the slot's entry`);
        assert.deepEqual(seen, [], `${outcome}: no second the pad opener, no restore`);
      }
    } finally {
      shell.leaveGate = null;
      clearPorts();
      await cleanRegistry(release);
    }
  }
});

test('a held film: the reply with an owed renew re-mints under the held pad; a renew word AFTER the reply folds with `owed === null` right after it; the re-mint fails → the pad stays; its cancel → idle with owed null; ONE re-mint in all', async () => {
  const shell = heldPadShell();
  const { seen } = recordingPorts(shell);
  let release = null;
  try {
    const x = await heldDischarge(shell, { owe: 'renew' });
    release = x.release;
    const { pad, followed } = mountHeldPad(x.d);
    x.answer();
    await flushAll();
    assert.equal(seen.filter((s) => s === 'renew:p9').length, 1, 'an owed renew: the re-mint under the held pad');
    assert.equal(session.owed, null, 'owed null at the reply');
    for (const word of ['auth-asking', 'auth.revoked {profile}', 'the player\'s require']) {
      assert.equal(session.inUseNeed('p9', 'renew'), 'fold', `${word} after the reply: folded into the discharge (the hold runs in main.js)`);
      assert.equal(session.owed, null, `${word} after the reply owes nothing (the re-mint's own call is the outcome) — owed null right after the fold`);
    }
    session.settle(x.d, 'failed'); // (renewAccess when the re-mint fails with a PIN label: settle(own, 'failed'))
    await flushAll();
    assert.equal(followed.word, 'pin', 'the held pad stays for the PIN (its pad)');
    assert.equal(pad.open, true, 'the pad stays');
    pad.close(); // the pad's close leaves the discharge FIRST (then main.js locks or refreshes)
    await flushAll();
    assert.equal(session.renewalOf('p9'), null, 'the discharge left');
    assert.equal(session.owed, null, 'idle with owed null (no stale renew for the next chain)');
    assert.equal(seen.filter((s) => s === 'renew:p9').length, 1, 'no second re-mint');
  } finally {
    shell.leaveGate = null;
    clearPorts();
    await cleanRegistry(release);
  }
});

test('the design wait racing the discharge\'s outcome: the reply\'s PIN (an owed PIN) settles through the `har` port while the design wait\'s pad read is still in its getState await (no held pad yet); the held pad that then mounts reads `pin` — it stays for the PIN, never a dead pad', async () => {
  const shell = heldPadShell();
  const { seen } = recordingPorts(shell);
  let release = null;
  try {
    const x = await heldDischarge(shell, { owe: 'pin' });
    release = x.release;
    x.answer(); // the reply lands BEFORE the design wait's pad read mounts: the discharge settles `pin` through the har port
    await flushAll();
    assert.deepEqual(seen, ['har:discharge'], 'the pad opener asked for the discharge\'s pad (the port\'s the pad opener, in its getState await)');
    const { pad, followed } = mountHeldPad(x.d); // the design wait's pad read, resumed first, mounts the HELD pad over the discharge's final outcome
    await flushAll();
    assert.equal(followed.word, 'pin', 'the held pad reads the discharge\'s outcome `pin`: it stays for the PIN (a typed PIN is sent), never waits on an outcome already settled');
    assert.equal(pad.open, true, 'the pad stays (its pad)');
    assert.equal(session.isCurrent(x.d), true, 'the discharge stays the slot\'s entry');
  } finally {
    shell.leaveGate = null;
    clearPorts();
    await cleanRegistry(release);
  }
});

// A CURRENT entry answered `superseded` by the SHELL (auth.cjs:948–951 stillChosen: the profile gone, or its sign-in token changed) is
// re-read —
// one getState (it settles the relist first), then routed by the facts: unlisted → forbidden; signed out → needs_auth; else a plain failure
// `switch_failed` carrying NO message (the caller's own fallback shows — never "Another choice was made meanwhile."). No re-ask
// (0 extra POST). A LEFT entry's answer stays `superseded`. `fact`: what the server changed while the picked profile's activation was out.
const setServerFact = (shell, key, fact) => {
  if (fact === 'unlisted') shell.state.profiles = shell.state.profiles.filter((p) => p.key !== key);
  if (fact === 'signedOut') shell.state.profiles = shell.state.profiles.map((p) => (p.key === key ? { ...p, remembered: false } : p));
  shell.choices += 1; // (the fake's stillChosen fails: its 200 answers `superseded` for an entry nobody left)
};
const rereadCodeFor = { unlisted: 'forbidden', signedOut: 'needs_auth', other: 'switch_failed' };

test('a CURRENT pick\'s ask answered `superseded` by the shell is re-read — unlisted → forbidden, signed out → needs_auth, else switch_failed with NO message; exactly ONE activation (no re-ask), exactly ONE leaveSwitch (afterUser), the in-use profile\'s discharge for the profile in use', async () => {
  for (const fact of ['unlisted', 'signedOut', 'other']) {
    const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: 'p9' });
    try {
      await session.refresh();
      shell.gate = async (key) => { if (key === 'p1') setServerFact(shell, 'p1', fact); };
      const out = await session.ask('p1').then(() => ({ code: 'in' }), (error) => error);
      await flushAll();
      assert.equal(out?.code, rereadCodeFor[fact], `${fact}: the re-read routes the shell's superseded by the facts (never as a left answer)`);
      if (fact === 'other') {
        assert.equal(out.message, '', 'switch_failed carries no message of its own (the picker\'s fallback "Couldn’t switch to ⟨the picked profile⟩." shows)');
        assert.notEqual(out.message, 'Another choice was made meanwhile.', 'the user made no other choice');
      }
      assert.equal(shell.calls.filter((call) => call[0] === 'activate' && call[1] === 'p1').length, 1, `${fact} (0 extra POST: no re-ask) — exactly one activation`);
      assert.equal(shell.switchLeaves.length, 1, `${fact} (afterUser runs: exactly one leaveSwitch)`);
      assert.equal(session.asking('p1'), null, `${fact}: the entry ended (no pad stage: no PIN can help)`);
    } finally {
      shell.gate = null;
      await cleanRegistry(null);
    }
  }
});

test('an entry LEFT during the re-read\'s getState answers `superseded` — never routed by the facts', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: 'p9' });
  let releaseState = null;
  const read = shell.getState;
  try {
    await session.refresh();
    let hold = false;
    shell.getState = () => (hold ? new Promise((resolve) => { releaseState = () => resolve(read()); }) : read());
    shell.gate = async (key) => { if (key === 'p1') { setServerFact(shell, 'p1', 'unlisted'); hold = true; } };
    const out = session.ask('p1').then(() => 'in', (error) => error?.code ?? 'error');
    await flushAll();
    session.abandonAsks(); // (Manage / Back: the user leaves the pick while the re-read runs)
    hold = false;
    releaseState?.();
    assert.equal(await out, 'superseded', 'a left entry\'s answer moves nothing');
  } finally {
    shell.getState = read;
    shell.gate = null;
    releaseState?.();
    await cleanRegistry(null);
  }
});

test('the re-read on the PIN mints (forget\'s PIN send): the pad\'s own PIN answered `superseded` — unlisted → forbidden (the pad\'s leave), signed out → needs_auth, else switch_failed with NO message (the pad shows "Couldn’t unlock this profile."); one PIN POST each', async () => {
  for (const site of ['activate', 'forget']) {
    for (const fact of ['unlisted', 'signedOut', 'other']) {
      const shell = fakeShell({ server: TEST_SERVER, profiles: [{ ...profile('p1'), hasPin: true }, profile('p9')], activeProfileKey: 'p9' });
      shell.pins = { p1: '1234' };
      try {
        await session.refresh();
        const entry = site === 'activate'
          ? (await session.ask('p1').catch(() => null), session.asking('p1'))
          : session.intent('remove', session.current.profiles.find((p) => p.key === 'p1'));
        assert.equal(entry?.stage, 'pad', `${site}/${fact}: precondition — the picked profile's entry is kept in its pad stage`);
        shell.gate = async (key, pin) => { if (key === 'p1' && pin) setServerFact(shell, 'p1', fact); };
        const out = await (site === 'activate' ? session.activate('p1', '1234') : session.forget('p1', { pin: '1234' })).then(() => ({ code: 'in' }), (error) => error);
        assert.equal(out?.code, rereadCodeFor[fact], `${site}/${fact}: the re-read routes the shell's superseded by the facts`);
        if (fact === 'other') assert.equal(out.message, '', `${site} (no message: PIN_MESSAGES.failed shows)`);
        assert.equal(shell.calls.filter((call) => call[0] === 'activate' && call[1] === 'p1' && call[2] === '1234').length, 1, `${site}/${fact}: exactly one PIN POST (no re-ask)`);
      } finally {
        shell.gate = null;
        await cleanRegistry(null);
      }
    }
  }
});

// (The re-read wraps only the rejection of send(…).)
// The re-read's entry is the one the mint answers for, captured when it is SENT. A kept pad's PIN in flight; the user LEAVES that pad and presses the
// same tile again (a NEW ask entry of the key, its own pad stage); the old PIN's answer is the shell's `superseded` (the new ask is the later
// choice). That answer belongs to the LEFT entry: it stays `superseded` (nothing routed, no re-read), never re-read and routed as if the
// NEW entry's (`switch_failed`), and the new entry is untouched.
test('a LEFT kept pad\'s PIN answer is never routed by the key\'s NEWER entry — it stays superseded (the re-read binds its entry at send)', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [{ ...profile('p1'), hasPin: true }, profile('p9')], activeProfileKey: 'p9' });
  shell.pins = { p1: '1234' };
  try {
    await session.refresh();
    await session.ask('p1').catch(() => null);
    const left = session.asking('p1');
    assert.equal(left?.stage, 'pad', 'precondition: the first entry kept in its pad stage');
    let newer = null;
    shell.gate = async (key, pin) => {
      if (key !== 'p1' || pin !== '1234') return;
      session.leave(left); // the user leaves that pad …
      await session.ask('p1').catch(() => null); // … and presses the tile again: a NEW ask, its own pad stage (the shell's later choice)
      newer = session.asking('p1');
    };
    const reads = () => shell.calls.length;
    const out = await session.activate('p1', '1234').then(() => ({ code: 'in' }), (error) => error);
    assert.ok(newer && newer !== left && newer.stage === 'pad' && session.isCurrent(newer), 'precondition: a NEWER live entry of the key when the answer lands');
    assert.equal(out?.code, 'superseded', 'the LEFT entry\'s answer stays superseded — never routed by the newer entry (switch_failed)');
    assert.equal(session.asking('p1'), newer, 'the newer entry is untouched');
    assert.ok(reads() >= 0);
  } finally {
    shell.gate = null;
    await cleanRegistry(null);
  }
});

test('the re-read at the boot: the only profile\'s ask answered `superseded` — signed out → boot\'s ended {device}; unlisted → ended {profile}; else the plain picker, no word', async () => {
  for (const fact of ['unlisted', 'signedOut', 'other']) {
    const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1')] });
    try {
      shell.gate = async (key) => { if (key === 'p1') setServerFact(shell, 'p1', fact); };
      const out = await session.boot();
      const want = { unlisted: 'profile', signedOut: 'device', other: undefined }[fact];
      assert.equal(out?.ended?.kind, want, `${fact}: boot's landing follows the facts`);
      assert.equal(shell.calls.filter((call) => call[0] === 'activate').length, 1, `${fact}: exactly one activation (no re-ask)`);
    } finally {
      shell.gate = null;
      await cleanRegistry(null);
    }
  }
});

// "0 commits from readProfile while the Remove entry is live": Manage's readProfile commits only when NO user entry is live. Inside a Remove's own chain its facts reach the model
// as the read's return value (the shell stores them itself); the chain's own landing commits them. `readSkipped` (the un-taken end's one
// refresh) is deferred to the next version — not built here.
test('readProfile with the Remove entry LIVE commits nothing (its facts returned); with no user entry live it commits once', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), { ...profile('p2'), hasPin: true }], activeProfileKey: 'p1' });
  shell.facts = { p2: { hasPin: false } };
  let commits = 0;
  const stop = session.state.subscribe?.(() => { commits += 1; });
  try {
    await session.refresh();
    const entry = session.intent('remove', session.current.profiles.find((p) => p.key === 'p2'));
    assert.ok(session.isCurrent(entry), 'precondition: the Remove entry is live (its pad stage)');
    commits = 0;
    const facts = await session.readProfile('p2');
    assert.equal(facts?.hasPin, false, 'the read\'s facts reach the model as its return value');
    assert.equal(commits, 0, '0 commits from readProfile while the Remove entry is live (a nobody-commit there closes the in-use profile\'s film)');
    session.leave(entry, { quiet: true });
    await flushAll();
    commits = 0;
    await session.readProfile('p2');
    assert.equal(commits, 1, 'no user entry live: the read commits once (the picker\'s labels follow)');
  } finally {
    stop?.();
    await cleanRegistry(null);
  }
});

// ONE helper owns every take — `taken` (+ claimed: abandonAsks and a press skip it) and `owed = null` AT the take; while a TAKEN user entry is live, every word for
// the key the take replaced (the picked profile ≠ the in-use profile) is IGNORED (its commit is coming and releases the film). Callers: activate's take (its commit follows) and
// forget's PIN path right after its mint resolves (no commit of its own: forget's one commit after shell.forget).
test('a taken Remove on forget\'s PIN path: owed null AT the take; a word for the in-use profile between the take and forget\'s commit is ignored; abandonAsks there leaves the taken Remove entry alone', async () => {
  for (const order of ['word before the take', 'word between the take and the commit']) {
    const shell = fakeShell({ server: TEST_SERVER, profiles: [{ ...profile('p1'), hasPin: true }, profile('p9')], activeProfileKey: 'p9' });
    shell.pins = { p1: '1234' };
    let releaseForget = null;
    const forgetReal = shell.forget;
    shell.forget = async (key) => { await new Promise((resolve) => { releaseForget = resolve; }); return forgetReal(key); };
    try {
      await session.refresh();
      const entry = session.intent('remove', session.current.profiles.find((p) => p.key === 'p1'));
      if (order === 'word before the take') {
        assert.equal(session.inUseNeed('p9', 'pin'), 'owe', `${order}: precondition — the in-use profile's word is owed while the Remove entry is live, un-taken`);
        assert.notEqual(session.owed, null, `${order}: precondition — owed set`);
      }
      const removing = session.forget('p1', { pin: '1234' }).then(() => 'removed', (error) => error?.code ?? 'error');
      await flushAll();
      assert.ok(releaseForget, `${order}: precondition — the PIN's mint answered (the take) and shell.forget is held`);
      assert.equal(session.owed, null, `${order}: owed === null AT the take`);
      if (order === 'word between the take and the commit') {
        assert.equal(session.inUseNeed('p9', 'renew'), 'ignore', `${order}: a word for the replaced key is IGNORED while the taken entry is live`);
        assert.equal(session.owed, null, `${order}: owed stays null between the take and the commit`);
      }
      session.abandonAsks(); // (forget's commit lands sign-in / the picker → main.js's route change abandons every ask)
      assert.ok(session.isCurrent(entry), `${order}: the TAKEN Remove entry is not left by abandonAsks (its pad stays until its own end)`);
      releaseForget();
      assert.equal(await removing, 'removed', `${order}: removed`);
      await flushAll();
      assert.equal(session.owed, null, `${order}: owed null at idle`);
      assert.deepEqual(shell.switchLeaves, [], `${order}: no leaveSwitch from the Remove entry (taken: no afterUser)`);
      // (The TAKEN Remove entry ENDS with forget — never a claimed zombie in the slot,
      // which a pad's close, abandonAsks and a press all skip and which would make inUseNeed ignore every later word. Asserted before cleanRegistry's leaveAll.)
      assert.equal(session.asking('p1'), null, `${order}: the taken Remove entry ended with forget's commit (no zombie: the pad's close cannot end a claimed entry)`);
    } finally {
      releaseForget?.();
      await cleanRegistry(null);
    }
  }
});

test('the removal failing AFTER the take (shell.forget rejects): the taken Remove entry still ends — no claimed zombie, later words for another profile not ignored', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [{ ...profile('p1'), hasPin: true }, profile('p2'), profile('p9')], activeProfileKey: 'p9' });
  shell.pins = { p1: '1234' };
  shell.forget = async () => { throw { code: 'internal', message: 'ENOSPC: no space left on device, write' }; };
  try {
    await session.refresh();
    session.intent('remove', session.current.profiles.find((p) => p.key === 'p1'));
    const removing = await session.forget('p1', { pin: '1234' }).then(() => 'removed', (error) => error?.code ?? 'error');
    await flushAll();
    assert.equal(removing, 'internal', 'precondition — the removal failed after the take (its error passes on)');
    assert.equal(session.asking('p1'), null, 'the taken Remove entry ended (no claimed zombie in the user slot)');
    assert.notEqual(session.inUseNeed('p2', 'renew'), 'ignore', 'no live TAKEN entry: a later word is not ignored');
  } finally {
    await cleanRegistry(null);
  }
});

test('activate\'s take: between the take and its commit (getState held) a word for the replaced key the in-use profile is ignored and owed is null', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: 'p9' });
  const read = shell.getState;
  let releaseState = null;
  try {
    await session.refresh();
    let hold = false;
    shell.getState = () => (hold ? new Promise((resolve) => { releaseState = () => resolve(read()); }) : read());
    shell.afterPark = async () => { hold = true; }; // (the 200 parked → the take; the commit's getState then held)
    const asked = session.ask('p1').then(() => 'in', (error) => error?.code ?? 'error');
    await flushAll();
    assert.deepEqual(shell.settles.at(-1), ['p1', true], 'precondition — the picked profile\'s take was sent (the commit\'s read held)');
    assert.equal(session.inUseNeed('p9', 'renew'), 'ignore', 'a word for the replaced the in-use profile is ignored between the take and the commit');
    assert.equal(session.owed, null, 'owed null between the take and the commit');
    hold = false;
    releaseState?.();
    assert.equal(await asked, 'in');
    await flushAll();
    assert.equal(session.current.activeProfileKey, 'p1', 'the picked profile in use');
    assert.equal(session.owed, null, 'owed null at idle');
  } finally {
    shell.getState = read;
    shell.afterPark = null;
    releaseState?.();
    await cleanRegistry(null);
  }
});

// A LEFT locked re-pick answered 403 `forbidden` is deactivated with no landing (not a defect). The forbidden leg: the in-use profile LOCKED in use; its re-pick (session.unlock: the
// PIN-less re-mint) is out; the user takes over with the picked profile (the press leaves the re-pick); the re-mint answers 403 forbidden (the shell deactivated the in-use profile;
// its relist drops the in-use profile, or its GET fails and keeps the in-use profile). After the NEXT commit (the picked profile's own landing): (1) `locked === null` (session.js commit drops a
// lock the shell no longer backs); (2) the shell's active ≠ the in-use profile and equals the renderer's; (3) the in-use profile's tile absent when dropped, else present with
// the relist's facts (not locked); (4) nothing for the in-use profile (the left answer moves nothing: `superseded`); (5) a later press on the in-use profile sends exactly ONE
// fresh PIN-less ask. Both orders: the 403 before vs after the picked profile's take. ((6) focus is the Electron tests'.) The shell's legs are deferred to the next version.
test('a LEFT locked re-pick answered 403 forbidden, both orders × the relist drops the in-use profile / keeps the in-use profile — after the next commit locked is null, the screen equals the shell, one fresh ask for the in-use profile later', async () => {
  for (const order of ['403 before the picked profile\'s take', '403 after the picked profile\'s take']) {
    for (const relist of ['drops the in-use profile', 'keeps the in-use profile']) {
      const label = `${order}, the relist ${relist}`;
      const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), { ...profile('p9'), hasPin: true }], activeProfileKey: 'p9' });
      let refuse = null;
      let releaseK = null;
      try {
        await session.refresh();
        session.lock('p9', await shell.getState());
        assert.equal(session.current.locked, 'p9', `${label}: precondition — the in-use profile locked (its pad cancelled)`);
        shell.reauthenticate = () => new Promise((resolve, reject) => {
          refuse = () => {
            if (order === '403 before the picked profile\'s take') shell.state.activeProfileKey = null; // (the shell deactivated the in-use profile at its 403)
            if (relist === 'drops the in-use profile') shell.state.profiles = shell.state.profiles.filter((p) => p.key !== 'p9');
            reject({ code: 'forbidden', message: 'This device cannot use that profile.' });
          };
        });
        const repick = session.unlock('p9').then(() => 'in', (error) => error?.code ?? 'error');
        await flushAll();
        shell.gate = (key) => (key === 'p1' ? new Promise((resolve) => { releaseK = resolve; }) : null);
        const k = session.ask('p1').then(() => 'in', (error) => error?.code ?? 'error'); // (the take-over: the press leaves the re-pick)
        await flushAll();
        if (order === '403 before the picked profile\'s take') { refuse(); await flushAll(); }
        releaseK();
        await flushAll();
        if (order === '403 after the picked profile\'s take') { refuse(); await flushAll(); await session.refresh(); } // (the NEXT commit after the 403: a refresh)
        assert.equal(await repick, 'superseded', `${label}: (4) the LEFT re-pick's 403 moves nothing (no word, no landing for the in-use profile)`);
        assert.equal(await k, 'in', `${label}: the picked profile taken`);
        const facts = await shell.getState();
        assert.equal(session.current.locked, null, `${label}: (1) the next commit dropped the lock the shell no longer backs`);
        assert.notEqual(facts.activeProfileKey, 'p9', `${label}: (2) the shell no longer holds the in-use profile`);
        assert.equal(session.current.activeProfileKey, facts.activeProfileKey, `${label}: (2) the screen's profile equals the shell's`);
        const tile = session.current.profiles.find((p) => p.key === 'p9');
        if (relist === 'drops the in-use profile') assert.equal(tile, undefined, `${label}: (3) the in-use profile's tile absent (the relist dropped it)`);
        else assert.ok(tile && session.current.locked !== 'p9', `${label}: (3) the in-use profile's tile present, not locked`);
        if (relist === 'keeps the in-use profile') {
          const before = shell.calls.filter((call) => call[0] === 'activate' && call[1] === 'p9').length;
          shell.gate = null;
          await session.ask('p9').catch(() => null);
          await flushAll();
          assert.equal(shell.calls.filter((call) => call[0] === 'activate' && call[1] === 'p9').length - before, 1, `${label}: (5) a later press on the in-use profile sends exactly one fresh PIN-less ask`);
        }
      } finally {
        shell.gate = null;
        releaseK?.();
        refuse?.();
        await cleanRegistry(null);
      }
    }
  }
});

// A nobody-commit under a held discharge pad: the in-use profile (PIN-labelled)
// with the discharge — the chain's discharge, padWanted, its HELD pad up (main.js's `discharge` port, faked here) and its leaveSwitch reply out; a
// nobody-commit from elsewhere (the shell holds nobody) KEEPS the in-use profile (keeps() reads the renewal slot by key and padWanted: the discharge as the renewal) while
// the shell lists the in-use profile signed in; once the shell lists the in-use profile signed OUT, the next commit keeps nothing (never past the server's sign-in fact).
test('a nobody-commit while a held discharge pad is up keeps the in-use profile while the shell lists the in-use profile signed in; never once the in-use profile is signed out', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), { ...profile('p9'), hasPin: true }], activeProfileKey: 'p9' });
  let releaseLeave = null;
  try {
    await session.refresh();
    session.configure({ discharge: (entry) => { entry.held = { cancel() {} }; entry.pad = { open: true, close() {}, closed: Promise.resolve(false) }; } });
    shell.leaveGate = () => new Promise((resolve) => { releaseLeave = resolve; });
    shell.refuse = { p1: 'unreachable' }; // (the picked profile's ask fails: an un-taken chain end → afterUser → p9's discharge)
    await session.ask('p1').catch(() => null);
    await flushAll();
    const d = session.renewalOf('p9');
    assert.equal(d?.kind, 'discharge', 'precondition — p9\'s discharge is the renewal slot\'s entry, its leaveSwitch reply out');
    assert.ok(d.padWanted && d.held, 'precondition — the discharge\'s held pad: the discharge wants a pad and its held pad is up');
    shell.state.activeProfileKey = null; // (the shell holds nobody — e.g. the in-use profile's access deactivated; its sign-in kept)
    await session.refresh(); // a commit from elsewhere: a nobody-commit from elsewhere
    assert.equal(session.current.activeProfileKey, 'p9', 'the in-use profile kept in use under its held pad (the shell lists the in-use profile signed in)');
    assert.equal(session.current.phase, 'app', 'the app stays (the film kept for its PIN)');
    shell.state.profiles = shell.state.profiles.map((p) => (p.key === 'p9' ? { ...p, remembered: false } : p));
    await session.refresh(); // the next nobody-commit, the in-use profile signed out at the shell
    assert.equal(session.current.activeProfileKey, null, 'never kept past the sign-in fact: the in-use profile signed out → not kept');
  } finally {
    shell.refuse = null;
    shell.leaveGate = null;
    releaseLeave?.();
    session.configure({ discharge: undefined });
    await cleanRegistry(null);
  }
});

// The locked re-pick taken, then an END word before its commit → one word, one landing: the in-use profile LOCKED in use; its re-pick (session.unlock) answers ok — the
// take — and its commit's read is held; the in-use profile's device END word arrives in that gap. Expected: exactly one endAccess (device) (the word, the landing).
// The open-pad branch of forget's catch (session.js: `closing = remover.pad?.open ? remover.pad.closed : null`). Here the Remove pad is
// UP when the removal fails after the take: the taken entry owns that pad (showing the failure) until it closes, then ends — never a
// claimed zombie (which a pad's close, abandonAsks and a press all skip, and which would make every later word ignored). The pad closing
// at once with "Couldn't remove ⟨name⟩." is deferred to the next version; this pins today's behaviour.
test('the removal failing AFTER the take WITH its pad UP (the pad-open branch): the taken Remove entry owns its pad until it closes, then ends — no claimed zombie', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [{ ...profile('p1'), hasPin: true }, profile('p2'), profile('p9')], activeProfileKey: 'p9' });
  shell.pins = { p1: '1234' };
  shell.forget = async () => { throw { code: 'internal', message: 'ENOSPC: no space left on device, write' }; };
  let closePad = null;
  try {
    await session.refresh();
    const entry = session.intent('remove', session.current.profiles.find((p) => p.key === 'p1'));
    const closed = new Promise((resolve) => { closePad = () => { entry.pad.open = false; resolve(false); }; });
    entry.pad = { open: true, closed, close: () => closePad() }; // (its Remove pad up: auth-pad.js sets entry.pad)
    const removing = await session.forget('p1', { pin: '1234' }).then(() => 'removed', (error) => error?.code ?? 'error');
    await flushAll();
    assert.equal(removing, 'internal', 'precondition — the removal failed after the take (its error passes on), its pad still up');
    assert.equal(session.asking('p1'), entry, 'while its pad (showing the failure) is up, the taken entry still owns it — not ended at once');
    closePad();
    await flushAll();
    assert.equal(session.asking('p1'), null, 'the pad-open branch: the taken Remove entry ENDED once its pad closed (no claimed zombie in the user slot)');
    assert.notEqual(session.inUseNeed('p2', 'renew'), 'ignore', 'no live TAKEN entry: a later word is not ignored');
  } finally {
    closePad?.();
    await cleanRegistry(null);
  }
});

test('the locked re-pick taken (the picked profile = the in-use profile): an END word between the take and relock\'s commit is acted ONCE (endAccess with its word), never dropped', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), { ...profile('p9'), hasPin: true }], activeProfileKey: 'p9' });
  const read = shell.getState;
  let releaseState = null;
  const ends = [];
  session.configure({ endAccess: (kind) => { ends.push(kind); } });
  try {
    await session.refresh();
    session.lock('p9', await shell.getState());
    let hold = false;
    shell.reauthenticate = async () => { hold = true; return { ok: true }; };
    shell.getState = () => (hold ? new Promise((resolve) => { releaseState = () => resolve(read()); }) : read());
    const repick = session.unlock('p9').then(() => 'in', (error) => error?.code ?? 'error');
    await flushAll();
    assert.ok(releaseState, 'precondition — the re-mint answered ok (the take); relock\'s commit read held');
    // (The precondition in full, and the shell's OWN device end in the gap — its fact first: the login forgotten, the in-use profile
    // listed signed out (auth.cjs forgetToken), then its word {signedOut: 'device'} reaching main.js's dispatcher, which asks inUseNeed. The
    // fake must not still list the in-use profile signed in: through main.js (the session oracle) a dropped word let the app commit over the ended access.)
    assert.equal(session.asking('p9')?.claimed, true, 'precondition — the locked re-pick\'s entry answered 200 and claimed (the take), still live');
    assert.equal(session.current.locked, 'p9', 'precondition — still locked before relock\'s commit');
    shell.state.profiles = shell.state.profiles.map((p) => (p.key === 'p9' ? { ...p, remembered: false } : p));
    const verdict = session.inUseNeed('p9', 'device'); // (the in-use profile's device end in the gap: the shell's auth-required {signedOut: device} → main.js's dispatcher)
    hold = false;
    releaseState();
    await repick;
    await flushAll();
    // (amended after the code, recorded: endAccess's landing replaces the app's commit — the unit's endAccess port is a spy, so the lock stays; the app is never
    // committed over the ended access.)
    assert.notEqual(session.current.phase, 'app', 'no app committed over the ended access (endAccess\'s landing in its place)');
    assert.equal(ends.length + (verdict === 'act' ? 1 : 0), 1, `the END word is acted exactly once (verdict ${verdict}, endAccess calls ${JSON.stringify(ends)})`);
  } finally {
    shell.getState = read;
    releaseState?.();
    session.configure({ endAccess: undefined });
    await cleanRegistry(null);
  }
});

// The other cases the same-key store makes reachable: TWO END words in
// the gap between the locked re-pick's take and relock's commit, in BOTH orders — one writer, device beats profile, endAccess ONCE with 'device',
// never the app; and a renew or a PIN word in that gap — still ignored (the new object's own 401 path re-detects it), so
// the app's commit stands (a guard).
test('two END words in the gap (both orders) → endAccess ONCE, device beats profile; a renew / PIN word → ignored, the app', async () => {
  for (const words of [['profile', 'device'], ['device', 'profile'], ['renew'], ['pin']]) {
    const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), { ...profile('p9'), hasPin: true }], activeProfileKey: 'p9' });
    const read = shell.getState;
    let releaseState = null;
    const ends = [];
    session.configure({ endAccess: (kind) => { ends.push(kind); } });
    try {
      await session.refresh();
      session.lock('p9', await shell.getState());
      let hold = false;
      shell.reauthenticate = async () => { hold = true; return { ok: true }; };
      shell.getState = () => (hold ? new Promise((resolve) => { releaseState = () => resolve(read()); }) : read());
      const repick = session.unlock('p9').then(() => 'in', (error) => error?.code ?? 'error');
      await flushAll();
      assert.ok(releaseState, `${words}: precondition — the re-mint answered ok (the take); relock's commit read held`);
      assert.equal(session.asking('p9')?.claimed, true, `${words}: precondition — the locked re-pick's entry claimed, still live`);
      assert.equal(session.current.locked, 'p9', `${words}: precondition — still locked before relock's commit`);
      const verdicts = words.map((word) => session.inUseNeed('p9', word));
      hold = false;
      releaseState();
      await repick;
      await flushAll();
      if (words.length === 2) {
        // (Each END word in the gap is STORED on the taken re-pick and answered 'ignore' — relock acts it ONCE; a
        // verdict 'act' would hand main.js's dispatcher a second endAccess beside relock's, which this unit's spy endAccess never sees.)
        assert.deepEqual(verdicts, ['ignore', 'ignore'], `${words}: both END words stored and answered 'ignore' (relock acts them once)`);
        assert.deepEqual(ends, ['device'], `${words}: endAccess exactly ONCE, 'device' beats 'profile' (verdicts ${JSON.stringify(verdicts)})`);
        assert.notEqual(session.current.phase, 'app', `${words}: no app committed over the ended access`);
      } else {
        assert.deepEqual(verdicts, ['ignore'], `${words}: a ${words[0]} word in the gap stays ignored (the locked key's own re-pick is out)`);
        assert.deepEqual(ends, [], `${words}: no endAccess for a ${words[0]} word`);
        assert.equal(session.current.phase, 'app', `${words}: guard — the re-pick's app commit stands`);
        assert.equal(session.current.locked, null, `${words}: guard — the lock lifted at relock's commit`);
      }
    } finally {
      shell.getState = read;
      releaseState?.();
      session.configure({ endAccess: undefined });
      await cleanRegistry(null);
    }
  }
});

// "A Remove entry NEVER stores (`kind !== 'remove'`); the ignore stands": a TAKEN Remove entry — forget's PIN check answered, forget's own removal still out — meets an END word for its own key before
// forget's commit. Only a PICK entry stores an END: nothing is kept on the Remove entry (nothing would act it: forget's commit is its own),
// takenPick(key) is false (main.js's other-key drop is not excepted for it), and the word takes the dispatcher's ordinary path — here 'owe'
// (a user entry live, nobody in use), nulled when the taken Remove ends. Without the restriction it is kept and answered 'ignore'.
test('a TAKEN Remove entry never keeps an END word (only a pick entry stores one; the ignore stands)', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [{ ...profile('p1'), hasPin: true }, profile('p2')], activeProfileKey: null });
  shell.pins = { p1: '1234' };
  let releaseForget = null;
  shell.forget = () => new Promise((resolve) => { releaseForget = resolve; });
  try {
    await session.refresh();
    const entry = session.intent('remove', session.current.profiles.find((p) => p.key === 'p1'));
    const removing = session.forget('p1', { pin: '1234' }).then(() => 'removed', (error) => error?.code ?? 'error');
    await flushAll();
    assert.ok(releaseForget, 'precondition — the PIN check answered (the take) and forget\'s removal is out');
    assert.equal(entry.taken, true, 'precondition — the Remove entry is TAKEN');
    assert.equal(session.asking('p1'), entry, 'precondition — still live, before forget\'s commit');
    assert.equal(session.takenPick('p1'), false, 'a taken Remove entry is no taken PICK — main.js\'s other-key drop is not excepted for it');
    const verdict = session.inUseNeed('p1', 'device');
    assert.equal(verdict, 'owe', `the END word takes the ordinary path (owed), never kept and answered 'ignore' on the Remove entry — verdict ${verdict}`);
    assert.equal(entry.endAfterTake, undefined, 'nothing stored on the Remove entry (nothing would act it)');
    releaseForget();
    assert.equal(await removing, 'removed', 'the removal completes');
    assert.equal(session.owed, null, 'the taken Remove ended — the owed word is moot');
  } finally {
    releaseForget?.();
    await cleanRegistry(null);
  }
});

// ---- A left discharge's close and a held submit's cancel ------------------------------------------------------------------------
// afterUser's `closed()` — the close of the chain's last pad (`after`: the Remove pad mid-submit, session.js forget's admit path) —
// must not take `owed` for a discharge that was LEFT meanwhile (a press's take-over: a leave with owe). `owed` is then the NEW
// chain's (a word owed while the new pick is live), and settle returns for the left discharge: that need would be DROPPED. The product cell sits
// under the MODAL Remove pad (#layer-modal: no tile press reaches it there),
// so the registry's own contract carries it: a left discharge's close takes nothing; the new chain's owed PIN lands at its own discharge.
test('a discharge LEFT while the chain\'s last pad is still closing takes no `owed` at that close — the new chain\'s owed PIN stands and lands at its own discharge, never a plain restore', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p2'), profile('p9')], activeProfileKey: 'p9' });
  const har = [];
  const seen = [];
  session.configure({ har: (entry) => har.push(entry), restore: () => seen.push('restore'), renew: (entry) => { seen.push('renew'); session.leave(entry); }, refresh: () => seen.push('refresh'), discharge: undefined });
  const leaves = [];
  let release = null;
  try {
    await session.refresh();
    shell.leaveGate = () => new Promise((resolve) => { leaves.push(resolve); });
    const remove = session.intent('remove', profile('p2'));
    let padClosed = null;
    // (the Remove pad mid-submit, auth-pad's pad shape: open, its `closed` pending until the persist ends)
    remove.pad = { open: true, submitting: true, close: () => {}, closed: new Promise((resolve) => { padClosed = resolve; }) };
    session.conclude(remove, { code: 'op' }); // (forget's admit path: the Remove entry ends UN-taken → afterUser → p9's discharge, waiting on that pad)
    await flushAll();
    const d = session.renewalOf('p9');
    assert.equal(d?.kind, 'discharge', 'precondition: p9\'s discharge live in the renewal slot');
    assert.ok(d.after, 'precondition: the discharge waits on the closing Remove pad (`after`)');
    assert.equal(session.inUseNeed('p9', 'pin'), 'fold', 'precondition: the in-use profile\'s PIN word folded into the discharge under the closing pad');
    assert.deepEqual(d.afterNeed, { key: 'p9', pin: true, end: null }, 'precondition: the folded need waits for the close (afterNeed)');
    release = silentShell(shell);
    void session.ask('p1').catch(() => {}); // a press: the new pick registered, the discharge LEFT with owe
    await flushAll();
    assert.equal(d.abandoned, true, 'precondition: the press left the discharge');
    assert.equal(d.replied, false, 'precondition: the discharge\'s leaveSwitch reply still out');
    assert.equal(session.inUseNeed('p9', 'pin'), 'owe', 'precondition: the in-use profile\'s PIN word owed while p1\'s pick is live');
    assert.deepEqual(session.owed, { key: 'p9', pin: true, end: null }, 'precondition: the new chain\'s owed PIN');
    padClosed(false); // the Remove pad closes: the discharge's `after` resolves
    await flushAll();
    assert.deepEqual(session.owed, { key: 'p9', pin: true, end: null }, 'the LEFT discharge\'s close takes nothing — the new chain\'s owed PIN stands');
    session.abandonAsks(); // the new chain ends un-taken → its own discharge (for p9) reads the owed PIN at its reply
    await flushAll();
    for (const answer of leaves.splice(0)) answer();
    await flushAll();
    assert.equal(har.length, 1, 'the owed PIN lands — one pad asked for');
    assert.equal(har[0]?.kind, 'discharge', 'by the new chain\'s discharge');
    assert.notEqual(har[0], d, 'never by the left discharge');
    assert.deepEqual(seen, [], 'no restore, no re-mint, no defensive refresh');
    assert.equal(session.owed, null, 'read at that reply');
  } finally {
    for (const answer of leaves.splice(0)) answer();
    shell.leaveGate = null;
    session.configure({ har: undefined, restore: undefined, renew: undefined, refresh: undefined });
    await cleanRegistry(release);
  }
});

// The leave wraps BOTH the pad's close and the held submit's cancel in quietly(); the
// case above pins only the pad's half. The held half (auth-pad.js sets `entry.held`): a leave whose HELD submit's cancel
// throws still takes the entry out of its slot and ends its chain.
test('the held half: a leave whose HELD submit\'s cancel THROWS still takes the entry out of its slot and ends its chain — no zombie (one leaveSwitch; one drop)', async () => {
  const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: 'p9' });
  let release = null;
  try {
    await session.refresh();
    release = silentShell(shell);
    void session.ask('p1').catch(() => {});
    await flushAll();
    const entry = session.asking('p1');
    entry.held = { cancel() { throw new Error('the held submit failed to cancel'); } };
    let thrown = null;
    try { session.abandonAsks(); } catch (error) { thrown = error; }
    await flushAll();
    assert.equal(thrown, null, '(held): the leave completes (the held submit\'s own failure is not the leave\'s)');
    assert.equal(entry.abandoned, true);
    assert.equal(session.asking('p1'), null, '(held): the left entry is out of its slot (no zombie)');
    assert.equal(shell.switchLeaves.length, 1, '(held): its chain ended — one leaveSwitch');
    assert.deepEqual(shell.settles, [['p1', false]], 'its activation dropped once');
  } finally {
    await cleanRegistry(release);
  }
});

// The pending-renewal case above owes its renew word through a live pick, and that pick's press
// already LEAVES the renewal (with owe) before the op runs — so the op's own leaveAll never meets a live renewal there. Here the renewal is LIVE when
// the op runs (no pick): the op's leaveAll must leave it — the renewal no longer live, the slot empty, nothing kept for the in-use profile, no leaveSwitch.
test('the in-use profile\'s pending renewal LIVE when a user op runs (Sign out / Remove of it / connect; no-PIN and pad-wanting) — the op\'s leaveAll leaves it: not live, the slot empty, nothing kept, no leaveSwitch', async () => {
  for (const [label, op, padWanted] of [
    ['Sign out', () => session.signOut('p9')],
    ['Remove of the in-use profile', () => session.forget('p9')],
    ['connect', () => session.connect('http://other')],
  ].flatMap(([name, fn]) => [[`${name} (no-PIN the renewal)`, fn, false], [`${name} (pad-wanting the renewal)`, fn, true]])) {
    const shell = fakeShell({ server: TEST_SERVER, profiles: [profile('p1'), profile('p9')], activeProfileKey: 'p9' });
    try {
      await session.refresh();
      const before = await shell.getState();
      const r = session.renew('p9', { padWanted });
      assert.ok(r && session.renewalOf('p9') === r && session.isCurrent(r), `${label}: precondition — the in-use profile's renewal LIVE in the renewal slot`);
      assert.equal(session.keeps('p9', before), padWanted, `${label}: precondition — keeps() would keep the in-use profile while its renewal is live exactly when the renewal wants its pad`);
      assert.equal(session.asking('p1'), null, `${label}: precondition — no user entry (no press has left the renewal)`);
      await op();
      await flushAll();
      assert.equal(session.isCurrent(r), false, `${label}: the op's leaveAll LEFT the renewal`);
      assert.equal(r.abandoned, true, `${label}: the renewal left (never ended by an answer)`);
      assert.equal(session.renewalOf('p9'), null, `${label}: the renewal slot empty`);
      assert.equal(session.keeps('p9', before), false, `${label}: nothing kept for the in-use profile (the renewal left)`);
      assert.deepEqual(shell.switchLeaves, [], `${label}: no afterUser at a user op`);
      assert.equal(session.owed ?? null, null, `${label}: owed null`);
    } finally {
      await cleanRegistry(null);
    }
  }
});

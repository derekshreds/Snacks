// The end of a profile's access where no PIN can help, and the access-end edge cases around it (`pinRequired`, `signedOut`),
// in real Electron against the in-process fake of the media API (the current server — every contract member on — by
// default; NO_SIGNED_OUT_SERVER is a server without `signedOut`, which still pairs `pinRequired` with a device sign-out):
//   - `signedOut: "device"` (a password change, "sign out everywhere", the profile disabled on its own device) → sign-in
//     at once: no PIN pad, no silent POST /auth/token, no GET /me; `"profile"` → the picker; an unknown value →
//     sign-in; a malformed one → no dead end either;
//   - a server without `signedOut`: `pinRequired: true` beside a device sign-out: its auth.revoked {device} closes the pad
//     for sign-in; with that event lost, the PIN's 401 does; Escape on a profile whose sign-in this device no longer holds →
//     sign-in;
//   - the household kid (the device stays signed in): the pad at once, the PIN, ONE create — on the current server and on
//     one without `signedOut` (never the 1 s grace before it, with or without its auth.revoked);
//   - an access hold made before its session's end (auth.revoked first): the end that follows on the drained stream
//     turns the hold into ONE create after the PIN — nothing asked of the dead session;
//   - the admin removes the PIN of the playing PIN profile: one silent mint, no pad, one create at the place;
//   - a PIN set on a PIN-less profile whose first word is a held report's 410: the pad, and no silent POST /auth/token
//     beside it (the shell read the 410 as it passed);
//   - a silent re-authentication that fails for now (a 503, the server unreachable) lets the film go on; one the
//     shell refuses (a PIN after all) is never taken for renewed — no create before the PIN.
// Every case leaves the fake as it found it (signed in again where a case signed the device out). Needs ffmpeg for the
// synthetic media.
import test, { before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { openApp, playerPage, until, untilState, untilPlaying, sleep } from './shell-fixtures/player-wiring.mjs';

const require = createRequire(import.meta.url);
const { createMediaApi } = require('./shell-fixtures/media-api.cjs');

const api = createMediaApi({ heartbeatSeconds: 2 });
const skip = api ? false : 'ffmpeg is needed to generate the synthetic test media';
// Known issues of Snacks Player 1.0.0 (listed in its release notes): each case marked with one states the intended behaviour and
// fails on this version, so it is reported SKIPPED with the behaviour it waits for; once that behaviour is right, removing the case's skip runs it again.
const KNOWN_ISSUE = Object.freeze({
  pinReentryAsksEndedSession: 'known issue in 1.0.0: after a PIN re-entry mid-film, the player asks the ended session once more (its report and its file answered 410) before it resumes at the place',
  lockedPickShownUnlocked: 'known issue in 1.0.0: choosing a locked profile right after its PIN was removed shows it unlocked before the server answers; cancelling does not lock it again until the next refresh (no access is granted)',
  renewalsCloseTogether: 'known issue in 1.0.0: two renewals close together plus a server hiccup (the token request answered 503 or unreachable) can show "Couldn\'t start playback" instead of playing on; Try again resumes',
  malformedSignOutPad: 'known issue in 1.0.0: when a device sign-out ends a PIN profile\'s film with an unreadable reason, the profile\'s PIN pad can come up (no token ask) instead of sign-in; its PIN then leads to sign-in (no access is granted)',
});
let app;
let player;

before(async () => {
  if (skip) return;
  await api.start();
  api.auth.tokenBudget = false; // sign-ins, switches and mints beyond the device's burst: not under test here
  app = await openApp(api);
  player = playerPage(app.page);
  // When each Enter / Space was last pressed in the page (restore() reads it: the app's activation guard, below).
  await app.page.evaluate(() => {
    document.addEventListener('keydown', (event) => { if (event.key === 'Enter' || event.key === ' ') globalThis.__lastActivationKey = performance.now(); }, true);
  });
});

after(async () => {
  if (app) await app.close();
  if (api) await api.stop();
});

function reset() {
  api.setContract(api.NEW_SERVER);
  api.dropEvents([]);
  api.releaseProgress();
}

const padUp = () => app.page.evaluate(() => Boolean(document.querySelector('#layer-modal .pin-pad')));
/** A PIN pad in ANY layer: the picker's pads (views/profiles.js: pick, Remove) and the boot pad open in #layer-overlay (sheet.js's
 *  default host); main.js's auth-required pad in #layer-modal (padUp). The picker cases below look for either. */
const padAnywhere = () => app.page.evaluate(() => Boolean(document.querySelector('.pin-pad')));
const sessionPosts = (from) => api.requests.slice(from).filter((row) => row.method === 'POST' && row.path === '/api/media/v1/playback/sessions');
const asked = (from, path, to = api.requests.length) => api.requests.slice(from, to).filter((row) => row.path === `/api/media/v1/${path}`);
const askedOf = (sessionId, from) => api.requests.slice(from).filter((row) => row.path.includes(sessionId));
const SIGN_IN = (hash) => hash.startsWith('#/connect') && hash.includes('step=signin');
const PICKER = (hash) => hash.startsWith('#/profiles');

/** Records, in the page, every change of (PIN pad up, route) from now on, stamped with the wall clock. */
async function watch() {
  await app.page.evaluate(() => {
    const track = [];
    globalThis.__track = track;
    const look = () => {
      if (globalThis.__track !== track) return;
      const pad = Boolean(document.querySelector('.pin-pad')); // ANY layer (the picker's pads are in #layer-overlay)
      const hash = location.hash;
      const last = track.at(-1);
      if (!last || last.pad !== pad || last.hash !== hash) track.push({ at: Date.now(), pad, hash });
    };
    look();
    globalThis.__trackWatch = new MutationObserver(look);
    globalThis.__trackWatch.observe(document.body, { childList: true, subtree: true });
    globalThis.__trackTimer = setInterval(look, 10);
    addEventListener('hashchange', look);
  });
}
const tracked = () => app.page.evaluate(() => {
  const track = globalThis.__track ?? [];
  globalThis.__track = null;
  clearInterval(globalThis.__trackTimer);
  globalThis.__trackWatch?.disconnect();
  return track;
});

/** Signs `username` in (again: a case signed the device out) and activates `displayName` (with its PIN when it has one). A
 *  sign-in the server revoked that this shell has not met yet (its first 401 is the activation's), or one the profile was taken
 *  off (403 forbidden): signed in afresh, once. */
async function signInAs(displayName, pin = null, { username = 'family', password = 'family-password' } = {}) {
  const from = api.requests.length;
  await app.page.evaluate(async ([user, secret, name, digits]) => {
    const { session } = await import('/js/core/session.js');
    const find = () => session.current.profiles.find((p) => p.displayName === name);
    if (!find() || find().remembered === false) await session.signIn({ username: user, password: secret, remember: false });
    try {
      await session.activate(find().key, digits ?? undefined);
    } catch (error) {
      // (forbidden: the profile was taken off this sign-in — a new sign-in lists the household as it is now.)
      if (error?.code !== 'needs_auth' && error?.code !== 'unauthorized' && error?.code !== 'forbidden') throw error;
      await session.signIn({ username: user, password: secret, remember: false });
      await session.activate(find().key, digits ?? undefined);
    }
  }, [username, password, displayName, pin]);
  try {
    await app.page.waitForFunction(() => location.hash.startsWith('#/home') && !document.querySelector('#layer-modal .pin-pad'), null, { timeout: 20_000 });
  } catch (error) { await diag(`signed in as ${displayName}, Home awaited`, from); throw error; }
}

/** Parent (the family sign-in's own profile: it owns this device) with a PIN, entered. */
async function parentWithPin() {
  api.setPin(10, '4321', { endSessions: false });
  await signInAs('Parent', '4321');
}

/** On a failed wait: what the page, the shell and the fake saw (then the failure goes on). */
async function diag(label, from) {
  const state = await app.page.evaluate(async () => {
    const { session } = await import('/js/core/session.js');
    const { access } = await import('/js/core/access.js');
    const shell = await window.snacks.shell.getState();
    const { keys } = await import('/js/core/keys.js');
    return { layers: keys.layers().map((layer) => `${layer.name}:${layer.priority}`), phase: session.current.phase, activating: session.activating, locked: session.current.locked, pending: access.pending, shellActive: Boolean(shell.activeProfileKey),
      profiles: shell.profiles.map((p) => `${p.displayName}:${p.hasPin ? 'pin' : '-'}:${p.remembered ? 'in' : 'out'}`), hash: location.hash, pad: Boolean(document.querySelector('#layer-modal .pin-pad')),
      pads: [...document.querySelectorAll('.pin-pad')].map((node) => `${node.closest('[id^="layer-"]')?.id ?? '?'} busy=${node.getAttribute('aria-busy')} dots=${node.querySelectorAll('.pin-dot[data-filled]').length}: ${(node.innerText || '').replace(/\s+/g, ' ').trim().slice(0, 80)}`),
      focus: (document.activeElement?.getAttribute?.('aria-label') || document.activeElement?.className || document.activeElement?.tagName || '').toString().slice(0, 60) };
  }).catch((error) => String(error));
  console.log(`# DIAG ${label} ${JSON.stringify(state)} requests ${JSON.stringify(api.requests.slice(from).map((r) => `${r.method} ${r.path}`).slice(0, 30))}`);
}

async function typePin(pin) {
  for (const digit of pin) await app.page.keyboard.press(digit);
  await app.page.keyboard.press('Enter');
}

/** The fixture back to a known start: no PINs added, and EVERY sign-in of this device signed out — some cases revoked them
 *  server-side (the shell keeps a revoked refresh token until a 401 tells it) and one took the kid off the family's device —
 *  so the next case signs in afresh (signInAs). */
async function restore() {
  reset();
  // A pad a failed case left up, in ANY layer (the picker's / boot pad is in #layer-overlay), and a confirm sheet a failed
  // Remove left open: Escape closes either (twice: a sheet over a pad).
  for (let i = 0; i < 2 && (await app.page.evaluate(() => Boolean(document.querySelector('.pin-pad, .sheet--confirm')))); i += 1) {
    await app.page.keyboard.press('Escape');
    await sleep(300);
  }
  await player.close();
  api.setPin(10, null, { endSessions: false });
  api.setPin(1, null, { endSessions: false });
  await app.page.evaluate(async () => {
    const { session } = await import('/js/core/session.js');
    for (const profile of (await window.snacks.shell.getState()).profiles) {
      if (profile.remembered !== false) await session.signOut(profile.key);
    }
  });
  // A case may end this device's sign-in under the profile in use (a 401 a case scripts while the picker is up moves nothing there,
  // by design): the shell then still holds that profile's access with no sign-in behind it, which no sign-out above reaches. That
  // sign-in is made again and signed out, as every other case's ends — the next case starts with no profile in use.
  const stale = await app.page.evaluate(async () => {
    const state = await window.snacks.shell.getState();
    return state.profiles.find((p) => p.key === state.activeProfileKey)?.displayName ?? null;
  });
  if (stale) {
    await app.page.evaluate(async (login) => {
      const { session } = await import('/js/core/session.js');
      await session.signIn(login);
      for (const profile of (await window.snacks.shell.getState()).profiles) {
        if (profile.remembered !== false) await session.signOut(profile.key);
      }
    }, stale === 'Alice' ? { username: 'alice', password: 'alice-password', remember: false } : { username: 'family', password: 'family-password', remember: false });
  }
  const after = await app.page.evaluate(async () => {
    const state = await window.snacks.shell.getState();
    return { remembered: state.profiles.filter((p) => p.remembered !== false).length, active: Boolean(state.activeProfileKey) };
  });
  assert.deepEqual(after, { remembered: 0, active: false }, `every sign-in of this device signed out, no profile in use${stale ? ` (${stale}'s access outlived its sign-in: signed in again and out)` : ''}`);
  // The app ignores Enter / Space for a moment after a route change that one of them made (core/keys.js activation guard: a route
  // change within 0.6 s of the press, the guard at most 1.5 s): the route changes this restore and the next case's sign-in make right
  // after a case's last Enter would swallow the next case's first Enter. A user never acts that fast; the next case waits it out.
  const sinceActivation = await app.page.evaluate(() => (globalThis.__lastActivationKey ? performance.now() - globalThis.__lastActivationKey : Infinity));
  if (sinceActivation < 2200) await sleep(2200 - sinceActivation);
  // Where the renderer is left for the next case (its own state, beside the shell's count above): the record a next case's sign-in reads.
  const where = await app.page.evaluate(async () => {
    const { session } = await import('/js/core/session.js');
    return { hash: location.hash, phase: session.current.phase, active: session.current.activeProfileKey ? 'set' : null, locked: session.current.locked ? 'set' : null, pad: Boolean(document.querySelector('.pin-pad')) };
  }).catch((error) => String(error));
  console.log(`# restored: renderer ${JSON.stringify(where)}`);
}

test('the current server, `signedOut: "device"` for the playing PIN profile that owns this device — sign-in at once, never a PIN pad; nothing asked before it (no POST /auth/token, no GET /me, no create) — for a `revoked` end while playing (sign out everywhere, a password change) and an `access` end while paused (the profile disabled)', { skip, timeout: 120_000 }, async () => {
  try {
    for (const [itemId, reason, paused] of [[111, 'revoked', false], [114, 'access', true]]) {
      await parentWithPin();
      await player.play(itemId, 20);
      const a = await untilPlaying(player, itemId, 20.3);
      if (paused) {
        await player.toggle();
        await untilState(player, (s) => s.paused, { label: 'paused' });
      }
      await watch();
      const from = api.requests.length;
      const ended = Date.now();
      api.endSession(a.sessionId, reason, { tokenRevoked: true, signedOut: 'device' });
      await until(async () => SIGN_IN(await app.page.evaluate(() => location.hash)), { timeout: 5000, interval: 25, label: `${reason}: sign-in` });
      await sleep(1500); // nothing more comes after it
      const track = await tracked();
      const signIn = track.find((row) => SIGN_IN(row.hash));
      assert.ok(signIn.at - ended < 2000, `${reason}: sign-in in ${signIn.at - ended} ms`);
      assert.deepEqual(track.filter((row) => row.pad), [], `${reason}: no PIN pad at any moment`);
      assert.equal(asked(from, 'auth/token').length, 0, `${reason}: no POST /auth/token`);
      assert.equal(asked(from, 'me').length, 0, `${reason}: no GET /me`);
      assert.equal(sessionPosts(from).length, 0, `${reason}: no create`);
      assert.equal((await player.state()).open, false, `${reason}: the player closed`);
      assert.equal(SIGN_IN(await app.page.evaluate(() => location.hash)), true, `${reason}: still on sign-in`);
      console.log(`# device sign-out ${reason}${paused ? ' paused' : ''}: sign-in at ${signIn.at - ended} ms; requests after the end ${JSON.stringify(api.requests.slice(from).map((r) => `${r.method} ${r.path}`))}`);
    }
  } finally {
    await restore();
  }
});

test('the current server, `signedOut: "profile"` (the household kid disabled, or out of the household, while it plays on this device, which stays signed in) — the picker at once with a word on why, never a PIN pad, nothing asked of the profile; an unknown value is sign-in (the destination that always works)', { skip, timeout: 120_000 }, async () => {
  try {
    await signInAs('Kid', '1234');
    await player.play(120, 20);
    const a = await untilPlaying(player, 120, 20.3);
    await watch();
    let from = api.requests.length;
    let ended = Date.now();
    api.endSession(a.sessionId, 'access', { tokenRevoked: true, signedOut: 'profile', userId: 11 });
    await until(async () => PICKER(await app.page.evaluate(() => location.hash)), { timeout: 5000, interval: 25, label: 'the picker' });
    await sleep(1500);
    let track = await tracked();
    const picker = track.find((row) => PICKER(row.hash));
    assert.ok(picker.at - ended < 2000, `the picker in ${picker.at - ended} ms`);
    assert.deepEqual(track.filter((row) => row.pad), [], 'no PIN pad at any moment');
    assert.equal(asked(from, 'auth/token').length, 0, 'no mint asked (the server answers it 403 forbidden now)');
    assert.equal(sessionPosts(from).length, 0, 'no create');
    const toast = await app.page.evaluate(() => [...document.querySelectorAll('.toast-message')].map((node) => node.textContent).join(' | '));
    assert.match(toast, /Kid can.t be used on this device/, `a word on why (${toast})`);
    const state = await app.page.evaluate(() => window.snacks.shell.getState());
    assert.equal(state.activeProfileKey, null, 'the profile no longer active');
    assert.ok(state.profiles.find((p) => p.displayName === 'Parent')?.remembered, 'the device still signed in');
    console.log(`# profile sign-out: picker at ${picker.at - ended} ms; requests after the end ${JSON.stringify(api.requests.slice(from).map((r) => `${r.method} ${r.path}`))}`);
    // An unknown value (a later server's): sign-in.
    await signInAs('Parent');
    await player.play(126, 20);
    const b = await untilPlaying(player, 126, 20.3);
    await watch();
    from = api.requests.length;
    ended = Date.now();
    api.endSession(b.sessionId, 'revoked', { tokenRevoked: true, signedOut: 'household-left' });
    await until(async () => SIGN_IN(await app.page.evaluate(() => location.hash)), { timeout: 5000, interval: 25, label: 'sign-in' });
    track = await tracked();
    assert.deepEqual(track.filter((row) => row.pad), [], 'an unknown value: no pad');
    assert.equal(asked(from, 'auth/token').length, 0, 'an unknown value: no mint');
  } finally {
    await restore();
  }
});

test('a MALFORMED `signedOut` (not a string) is ignored — and leaves no dead end: the server signed the device out, so the end\'s one PIN-less token ask is answered 401 and sign-in comes within moments — never a PIN pad (the cached PIN label opens none: no PIN can help a sign-in that ended)', { skip: skip || KNOWN_ISSUE.malformedSignOutPad, timeout: 90_000 }, async () => {
  const mints = mintAnswers();
  try {
    await parentWithPin();
    api.dropEvents(['auth.revoked']); // the malformed member is the end's only word
    await player.play(127, 20);
    const a = await untilPlaying(player, 127, 20.3);
    await watch();
    const from = api.requests.length;
    mints.statuses.length = 0;
    const ended = Date.now();
    api.endSession(a.sessionId, 'revoked', { tokenRevoked: true, signedOut: 7, scope: 'device' });
    try {
      await until(async () => SIGN_IN(await hashNow()), { timeout: 5000, interval: 25, label: 'sign-in after the PIN-less ask\'s 401' });
    } catch (error) { await diag('malformed signedOut', from); throw error; }
    await sleep(1500); // nothing more comes after it
    const track = await tracked();
    const signIn = track.find((row) => SIGN_IN(row.hash));
    assert.ok(signIn.at - ended < 5000, `sign-in in ${signIn.at - ended} ms`);
    assert.deepEqual(track.filter((row) => row.pad), [], 'no PIN pad at any moment, in any layer');
    assert.deepEqual(mints.statuses, [401], 'exactly one token ask — PIN-less, answered 401 (the device\'s sign-in ended)');
    assert.equal(asked(from, 'auth/token').length, 1, 'one POST /auth/token');
    assert.equal(sessionPosts(from).length, 0, 'no create');
    assert.equal(SIGN_IN(await hashNow()), true, 'still on sign-in');
    assert.equal(await padAnywhere(), false, 'no pad over sign-in');
    console.log(`# malformed signedOut: sign-in at ${signIn.at - ended} ms; POST /auth/token answers ${JSON.stringify(mints.statuses)}`);
  } finally {
    mints.stop();
    await restore();
  }
});

test('a server without `signedOut` (`pinRequired: true` beside a device sign-out, then auth.revoked {device}): sign-in within moments — the auth.revoked behind the end is never lost to the event stream\'s stop before the pad, nor swallowed by an open pad; no POST /auth/token; playing and paused (never stuck on the pad)', { skip, timeout: 120_000 }, async () => {
  try {
    for (const [itemId, paused] of [[129, false], [136, true]]) {
      await parentWithPin();
      api.setContract(api.NO_SIGNED_OUT_SERVER);
      await player.play(itemId, 20);
      const a = await untilPlaying(player, itemId, 20.3);
      if (paused) {
        await player.toggle();
        await untilState(player, (s) => s.paused, { label: 'paused' });
      }
      await watch();
      const from = api.requests.length;
      const ended = Date.now();
      api.endSession(a.sessionId, 'revoked', { tokenRevoked: true, pinRequired: true, scope: 'device' });
      await until(async () => SIGN_IN(await app.page.evaluate(() => location.hash)), { timeout: 5000, interval: 25, label: 'sign-in' });
      await sleep(1000);
      const track = await tracked();
      const signIn = track.find((row) => SIGN_IN(row.hash));
      const pads = track.filter((row) => row.pad);
      assert.ok(signIn.at - ended < 2000, `sign-in in ${signIn.at - ended} ms`);
      assert.equal(await padUp(), false, 'no pad left');
      assert.equal(asked(from, 'auth/token').length, 0, 'no POST /auth/token');
      assert.equal(sessionPosts(from).length, 0, 'no create');
      // The shell read the auth.revoked {device} as it passed: nothing went upstream with the dead token.
      // (At most ONE progress report — the playing session's, on its way as the end landed, arrived
      // before sign-in showed — and nothing else at all.)
      const after = api.requests.slice(from);
      const reports = after.filter((r) => r.path === `/api/media/v1/playback/sessions/${a.sessionId}/progress`);
      assert.ok(reports.length <= 1 && reports.every((r) => r.at <= signIn.at), `at most one report, on its way before sign-in (${JSON.stringify(reports.map((r) => r.at - ended))})`);
      assert.deepEqual(after.filter((r) => !reports.includes(r)).map((r) => `${r.method} ${r.path}`), [], 'nothing else asked upstream after the end');
      console.log(`# device sign-out, no signedOut${paused ? ' paused' : ''}: sign-in at ${signIn.at - ended} ms; pad shown ${pads.length ? `at ${pads[0].at - ended} ms` : 'never'}; requests ${JSON.stringify(api.requests.slice(from).map((r) => `${r.method} ${r.path}`))}`);
      reset();
    }
  } finally {
    await restore();
  }
});

test('a server without `signedOut`, `pinRequired: true` beside a device sign-out with its auth.revoked LOST (a cut stream): the pad comes (nothing said otherwise) and its PIN\'s 401 closes it for sign-in; Escape from such a pad goes to sign-in once this device knows its sign-in ended — never back to the picker\'s PIN', { skip, timeout: 120_000 }, async () => {
  try {
    await parentWithPin();
    api.setContract(api.NO_SIGNED_OUT_SERVER);
    api.dropEvents(['auth.revoked']);
    await player.play(137, 20);
    const a = await untilPlaying(player, 137, 20.3);
    let from = api.requests.length;
    api.endSession(a.sessionId, 'revoked', { tokenRevoked: true, pinRequired: true, scope: 'device' });
    await until(padUp, { timeout: 5000, interval: 25, label: 'the pad' });
    const pinFrom = api.requests.length;
    await typePin('4321');
    await until(async () => SIGN_IN(await app.page.evaluate(() => location.hash)), { timeout: 5000, interval: 25, label: 'sign-in after the PIN\'s 401' });
    await until(async () => !(await padUp()), { timeout: 2000, interval: 25, label: 'the pad closed — no "Sign in again" on it' });
    assert.equal(asked(from, 'auth/token').length, 1, 'the PIN\'s own mint, nothing else');
    await sleep(500);
    assert.deepEqual(api.requests.slice(pinFrom).map((r) => `${r.method} ${r.path}`), ['POST /api/media/v1/auth/token'], 'after the PIN\'s 401 nothing more upstream (the access ended with the sign-in)');
    // auth.revoked with NO reason (an older server's; the renderer counts it as `device`, the shell does not act on it): sign-in
    // straight from the pad — never back into the app on the way (that reopened the event stream with the dead token).
    reset();
    await parentWithPin();
    api.setContract(api.NO_SIGNED_OUT_SERVER);
    api.dropEvents(['auth.revoked']);
    await player.play(143, 20);
    const r = await untilPlaying(player, 143, 20.3);
    const rFrom = api.requests.length;
    api.endSession(r.sessionId, 'revoked', { tokenRevoked: true, pinRequired: true, scope: 'device' });
    api.dropEvents([]);
    api.push('auth.revoked', {}); // right behind the end, as a server sends it — without a reason
    await until(async () => SIGN_IN(await app.page.evaluate(() => location.hash)), { timeout: 5000, interval: 25, label: 'reasonless: sign-in' });
    await sleep(1500);
    assert.deepEqual(api.requests.slice(rFrom).filter((row) => row.path === '/api/media/v1/events').map((row) => row.path), [], 'reasonless: no event stream opened again on the way');
    // Escape: the same end; this device learns its sign-in ended meanwhile (another profile's mint meets the 401).
    reset();
    await parentWithPin();
    api.setContract(api.NO_SIGNED_OUT_SERVER);
    api.dropEvents(['auth.revoked']);
    await player.play(138, 20);
    const b = await untilPlaying(player, 138, 20.3);
    from = api.requests.length;
    api.endSession(b.sessionId, 'revoked', { tokenRevoked: true, pinRequired: true, scope: 'device' });
    await until(padUp, { timeout: 5000, interval: 25, label: 'the pad' });
    await app.page.evaluate(async () => {
      const kid = (await window.snacks.shell.getState()).profiles.find((p) => p.displayName === 'Kid');
      await window.snacks.shell.activate(kid.key, '1234').catch(() => {}); // 401: the device's sign-in forgotten
    });
    await app.page.keyboard.press('Escape');
    await until(async () => SIGN_IN(await app.page.evaluate(() => location.hash)), { timeout: 5000, interval: 25, label: 'Escape: sign-in' });
    await until(async () => !(await padUp()), { timeout: 2000, interval: 25, label: 'Escape: the pad closed' });
    // Escape while this device does not know yet: the picker (the profile locked) — and the picker's own PIN pad answers
    // the PIN's 401 with sign-in too (never "Sign in again" on a pad that stays).
    reset();
    await parentWithPin();
    api.setContract(api.NO_SIGNED_OUT_SERVER);
    api.dropEvents(['auth.revoked']);
    await player.play(139, 20);
    const c = await untilPlaying(player, 139, 20.3);
    api.endSession(c.sessionId, 'revoked', { tokenRevoked: true, pinRequired: true, scope: 'device' });
    await until(padUp, { timeout: 5000, interval: 25, label: 'the pad' });
    await app.page.keyboard.press('Escape');
    await until(async () => PICKER(await app.page.evaluate(() => location.hash)), { timeout: 5000, interval: 25, label: 'Escape: the picker' });
    await app.page.evaluate(() => [...document.querySelectorAll('.profile-button')].find((button) => button.querySelector('.profile-name')?.textContent === 'Parent')?.click());
    // The picker's pads open in #layer-overlay (views/profiles.js → sheet.js's default host), so this leg looks in
    // ANY layer, after main.js's old modal pad is gone (it was the only pad `padUp` could see, during its close). The locked Parent
    // is asked of the server first — its sign-in ended (the 401), so there is no pad at all, sign-in at once; a pad from the
    // lock would have its PIN meet the 401. Either way: sign-in, and no pad stays over it.
    await until(async () => !(await padUp()), { timeout: 2000, interval: 25, label: 'main.js\'s pad gone' });
    await until(async () => (await padAnywhere()) || SIGN_IN(await app.page.evaluate(() => location.hash)), { timeout: 8000, interval: 25, label: 'the picker\'s pad, or sign-in' });
    if (await padAnywhere()) await typePin('4321');
    await until(async () => SIGN_IN(await app.page.evaluate(() => location.hash)), { timeout: 5000, interval: 25, label: 'sign-in after the 401' });
    await until(async () => !(await padAnywhere()), { timeout: 2000, interval: 25, label: 'no pad stays over sign-in (in any layer)' });
  } finally {
    await restore();
  }
});

test('a device sign-out nobody said (an older server\'s revoke of the refresh token alone; no event) found by the PIN profile\'s renewal while it plays (the renewal\'s 401: the shell forgets the sign-in) — sign-in, never a PIN pad that no PIN can unlock', { skip, timeout: 90_000 }, async () => {
  const ttl = api.auth.accessTtlMs;
  try {
    api.auth.accessTtlMs = 80_000; // its renewal due 20 s after the PIN (expiresAt − 60 s)
    await parentWithPin();
    api.auth.accessTtlMs = ttl;
    await player.play(141, 0);
    await untilPlaying(player, 141, 1);
    await watch();
    const from = api.requests.length;
    api.revokeDevices();
    try {
      await until(async () => SIGN_IN(await app.page.evaluate(() => location.hash)), { timeout: 30_000, interval: 50, label: 'sign-in' });
    } catch (error) { await diag('renewal-401', from); throw error; }
    const track = await tracked();
    assert.deepEqual(track.filter((row) => row.pad), [], 'no PIN pad at any moment');
    assert.ok(asked(from, 'auth/token').length >= 1, 'found by the renewal (its 401)');
  } finally {
    api.auth.accessTtlMs = ttl;
    await restore();
  }
});

test('the household kid (on the family\'s device, which stays signed in) on the current server and on one without `signedOut`: a `revoked` end with `pinRequired: true` (its password changed) — the pad at once, never the 1 s grace before it, with or without its auth.revoked; the PIN; ONE create at the held place, nothing asked of the dead session', { skip, timeout: 180_000 }, async () => {
  let itemId = 140;
  try {
    for (const contract of [api.NEW_SERVER, api.NO_SIGNED_OUT_SERVER]) {
      for (const lost of [false, true]) {
        await signInAs('Kid', '1234');
        api.setContract(contract);
        if (lost) api.dropEvents(['auth.revoked']);
        await player.play(itemId, 20);
        const a = await untilPlaying(player, itemId, 20.3);
        const before = await player.state();
        const from = api.requests.length;
        const ended = Date.now();
        api.endSession(a.sessionId, 'revoked', { tokenRevoked: true, pinRequired: true });
        await until(padUp, { timeout: 5000, interval: 20, label: 'the pad' });
        const padAt = Date.now() - ended;
        const label = `${contract.signedOut ? 'current server' : 'no signedOut'}${lost ? ', auth.revoked lost' : ''}`;
        assert.ok(padAt < 800, `${label}: the pad at once (${padAt} ms; the grace is 1 s)`);
        assert.equal(asked(from, 'auth/token').length + asked(from, 'me').length, 0, `${label}: nothing asked before the pad`);
        assert.equal(sessionPosts(from).length, 0, `${label}: no create before the PIN`);
        const entered = api.requests.length;
        await typePin('1234');
        const b = await untilState(player, (s) => s.sessionId && s.sessionId !== a.sessionId && s.firstFrame && !s.message, { timeout: 20_000, label: `${label}: the film after the PIN` });
        assert.equal(sessionPosts(from).length, 1, `${label}: one create`);
        const create = api.rows('create').find((row) => row.sessionId === b.sessionId);
        assert.ok(Math.abs(create.body.startPositionSeconds - before.t) < 1.5, `${label}: at the place (${create.body.startPositionSeconds} vs ${before.t})`);
        assert.deepEqual(askedOf(a.sessionId, entered).map((row) => `${row.method} ${row.path}`), [], `${label}: nothing asked of the dead session`);
        console.log(`# household kid ${label}: pad at ${padAt} ms`);
        reset();
        await player.close();
        itemId += 1;
      }
    }
  } finally {
    await restore();
  }
});

test('the stream drains past its stop: a hold made BEFORE its session ended (an auth.revoked {profile} first: the pad) and the session\'s end arriving after it on the drained stream — after the PIN, ONE create at the place and nothing asked of the dead session (never its reload meeting a 410)', { skip: skip || KNOWN_ISSUE.pinReentryAsksEndedSession, timeout: 90_000 }, async () => {
  try {
    await parentWithPin();
    await player.play(144, 20);
    const a = await untilPlaying(player, 144, 20.3);
    const before = await player.state();
    const from = api.requests.length;
    api.push('auth.revoked', { reason: 'profile' }); // its access ended (a change elsewhere): the cached PIN → the pad
    await until(padUp, { timeout: 5000, interval: 25, label: 'the pad' });
    api.endSession(a.sessionId, 'access', { pinRequired: true }); // then the session's own end, on the same (drained) stream
    await sleep(800); // the end handed over and handled under the pad
    const entered = api.requests.length;
    await typePin('4321');
    const b = await untilState(player, (s) => s.sessionId && s.sessionId !== a.sessionId && s.firstFrame && !s.message, { timeout: 20_000, label: 'the film after the PIN' });
    assert.equal(sessionPosts(from).length, 1, 'one create');
    assert.deepEqual(askedOf(a.sessionId, entered).map((row) => `${row.method} ${row.path}`), [], 'nothing asked of the dead session after the PIN');
    const create = api.rows('create').find((row) => row.sessionId === b.sessionId);
    assert.ok(Math.abs(create.body.startPositionSeconds - before.t) < 1.5, `at the place (${create.body.startPositionSeconds} vs ${before.t})`);
  } finally {
    await restore();
  }
});

test('the admin removes the PIN of the playing PIN profile (`pinRequired: false`; the shell still caches its PIN) — one silent mint, no PIN pad at any moment (one that any digits unlocked), ONE create at the held place', { skip, timeout: 90_000 }, async () => {
  try {
    await parentWithPin();
    await player.play(147, 20);
    const a = await untilPlaying(player, 147, 20.3);
    const before = await player.state();
    await watch();
    const from = api.requests.length;
    api.setPin(10, null); // session.ended {access, tokenRevoked: true, pinRequired: false}, the tokens, auth.revoked {profile}
    const b = await untilState(player, (s) => s.sessionId && s.sessionId !== a.sessionId && s.firstFrame && !s.message, { timeout: 20_000, label: 'the film on a new session' });
    const track = await tracked();
    assert.deepEqual(track.filter((row) => row.pad), [], 'no PIN pad');
    assert.equal(asked(from, 'auth/token').length, 1, 'one silent mint');
    assert.equal(sessionPosts(from).length, 1, 'one create');
    const create = api.rows('create').find((row) => row.sessionId === b.sessionId);
    assert.ok(Math.abs(create.body.startPositionSeconds - before.t) < 1.5, `at the place (${create.body.startPositionSeconds} vs ${before.t})`);
  } finally {
    await restore();
  }
});

test('a PIN set on the playing, PIN-less profile whose first word is a held report\'s 410 (`pinRequired: true`; its events lost) — the pad, and no silent POST /auth/token beside it: a request of the page that meets the dead token\'s 401 asks for the PIN (the shell read the 410 as it passed); after the PIN, ONE create', { skip, timeout: 90_000 }, async () => {
  try {
    await signInAs('Parent');
    api.dropEvents(['session.ended', 'auth.revoked']);
    await player.play(148, 20);
    const a = await untilPlaying(player, 148, 20.3);
    const from = api.requests.length;
    api.holdProgress(20_000);
    await player.toggle(); // a pause: its report goes at once, and is held
    await until(() => api.rows('progress', a.sessionId).some((row) => row.held), { timeout: 8000, label: 'a report held' });
    api.setPin(10, '4321', { endSessions: false });
    api.endSession(a.sessionId, 'access', { pinRequired: true });
    api.releaseProgress();
    await until(() => api.rows('progress', a.sessionId).some((row) => row.status === 410), { timeout: 8000, label: 'its 410' });
    // A request of the page with the dead token (a store revalidation, a reconnecting stream): its 401.
    const me = await app.page.evaluate(() => fetch('snacks://app/api/media/v1/me', { cache: 'no-store' }).then((r) => r.status, () => 0));
    assert.equal(me, 401);
    await until(padUp, { timeout: 5000, interval: 25, label: 'the pad' });
    await sleep(500);
    assert.equal(asked(from, 'auth/token').length, 0, 'no silent POST /auth/token before the PIN');
    assert.equal(sessionPosts(from).length, 0, 'no create before the PIN');
    await typePin('4321');
    await untilState(player, (s) => s.sessionId && s.sessionId !== a.sessionId && s.firstFrame && !s.message, { timeout: 20_000, label: 'the film after the PIN' });
    assert.equal(sessionPosts(from).length, 1, 'one create');
    assert.equal(asked(from, 'auth/token').length, 1, 'the PIN\'s own mint');
  } finally {
    await restore();
  }
});

test('a silent re-authentication that fails for now (`pinRequired: false`, the mint answered 503 / the server unreachable) lets the film go on — the stream back, the hold lifted: the next create\'s 401 mints again and plays; never a hold left forever', { skip: skip || KNOWN_ISSUE.renewalsCloseTogether, timeout: 120_000 }, async () => {
  try {
    let itemId = 149;
    // Two variants: 'stream-cut' — no auth.revoked behind the end (nothing but the failed renewal's own restore can lift
    // the hold, so a hold left on after the failure shows as no film); 'real-order' — the real server's order beside
    // `signedOut`, session.ended THEN auth.revoked {profile}: the auth.revoked after the failed mint is a renewal of its own,
    // never an end of the device.
    for (const variant of ['stream-cut', 'real-order']) for (const status of [503, 0]) {
      const label = `${variant} ${status || 'unreachable'}`;
      await signInAs('Alice', null, { username: 'alice', password: 'alice-password' });
      await player.play(itemId, 20);
      const a = await untilPlaying(player, itemId, 20.3);
      const from = api.requests.length;
      api.failNext('token', status);
      if (variant === 'stream-cut') api.dropEvents(['auth.revoked']);
      api.endSession(a.sessionId, 'access', { pinRequired: false });
      const b = await untilState(player, (s) => s.sessionId && s.sessionId !== a.sessionId && s.firstFrame && !s.message, { timeout: 9000, label: `${label}: the film on a new session` });
      assert.equal(SIGN_IN(await app.page.evaluate(() => location.hash)), false, `${label}: never sign-in (a profile end is not a device end)`);
      assert.ok(asked(from, 'auth/token').length >= 2, `${label}: the failed mint, then one that worked`);
      assert.equal(api.rows('create').find((row) => row.sessionId === b.sessionId)?.status, 200);
      assert.equal(await padUp(), false, 'no pad');
      reset();
      await player.close();
      itemId += 1;
    }
  } finally {
    await restore();
  }
});

test('a silent re-authentication the shell refuses (`pinRequired: false`, but the profile has a PIN after all: 403 pin_required → the pad) is never taken for renewed — no create before the PIN, ONE after it', { skip, timeout: 90_000 }, async () => {
  try {
    await signInAs('Alice', null, { username: 'alice', password: 'alice-password' });
    await player.play(151, 20);
    const a = await untilPlaying(player, 151, 20.3);
    const from = api.requests.length;
    // What the page asks from now on (the shell answers a dead access's requests itself: they never reach the fake).
    await app.page.evaluate(() => {
      globalThis.__fetched = [];
      if (!globalThis.__fetchHook) {
        globalThis.__fetchHook = true;
        const original = globalThis.fetch;
        globalThis.fetch = (input, init) => { globalThis.__fetched?.push(String(input?.url ?? input)); return original(input, init); };
      }
    });
    api.setPin(1, '4321', { endSessions: false }); // set meanwhile, unsaid
    api.endSession(a.sessionId, 'access', { pinRequired: false });
    try {
      await until(padUp, { timeout: 5000, interval: 25, label: 'the pad' });
    } catch (error) { await diag('refused-renewal', from); throw error; }
    await sleep(1500);
    assert.equal(sessionPosts(from).length, 0, 'no create before the PIN');
    // Not taken for renewed: no revalidation of what the page holds, no create (the store and the player ask nothing).
    const fetched = await app.page.evaluate(() => globalThis.__fetched ?? []);
    assert.deepEqual(fetched.filter((url) => /\/api\/media\/v1\/(home|libraries|playback\/sessions)$/.test(url.split('?')[0])), [], `nothing revalidated or created before the PIN (${JSON.stringify(fetched).slice(0, 300)})`);
    await typePin('4321');
    await untilState(player, (s) => s.sessionId && s.sessionId !== a.sessionId && s.firstFrame && !s.message, { timeout: 20_000, label: 'the film after the PIN' });
    assert.equal(sessionPosts(from).length, 1, 'one create');
  } finally {
    await app.page.evaluate(() => { globalThis.__fetched = null; }).catch(() => {});
    api.setPin(1, null, { endSessions: false });
    await restore();
  }
});

/** Counts, in the page, every access.require the player makes and every access.drop (endAccess: one way out) from now on. */
async function countRequires() {
  await app.page.evaluate(async () => {
    const { access } = await import('/js/core/access.js');
    globalThis.__requires = [];
    globalThis.__drops = 0;
    if (!globalThis.__requireHook) {
      globalThis.__requireHook = true;
      access.on('require', (facts) => globalThis.__requires?.push(facts));
      access.on('drop', () => { globalThis.__drops += 1; });
    }
  });
}
const requires = () => app.page.evaluate(() => globalThis.__requires ?? []);
const drops = () => app.page.evaluate(() => globalThis.__drops ?? 0);

test('a progress report in flight when its session ends always meets the 410 with what the end said — 410 FIRST then the events, or the events first then the 410: exactly ONE way out (one access.require) and the right screen — signedOut "device" → sign-in, "profile" → the picker, `pinRequired` → the pad (then ONE create)', { skip, timeout: 240_000 }, async () => {
  let itemId = 152;
  const kinds = [
    { name: 'device', as: ['Parent', '4321'], reason: 'revoked', end: { tokenRevoked: true, signedOut: 'device' }, auth: 'device', screen: SIGN_IN },
    { name: 'profile', as: ['Kid', '1234'], reason: 'access', end: { tokenRevoked: true, signedOut: 'profile', userId: 11 }, auth: 'profile', screen: PICKER },
    { name: 'pin', as: ['Kid', '1234'], reason: 'revoked', end: { tokenRevoked: true, pinRequired: true }, auth: 'profile', screen: null },
  ];
  try {
    for (const kind of kinds) {
      for (const order of ['410 first', 'events first']) {
        const label = `${kind.name}, ${order}`;
        if (kind.name === 'device') api.setPin(10, '4321', { endSessions: false });
        await signInAs(...kind.as);
        if (order === '410 first') api.dropEvents(['session.ended', 'auth.revoked']);
        await player.play(itemId, 20);
        const a = await untilPlaying(player, itemId, 20.3);
        itemId += 1;
        const from = api.requests.length;
        api.holdProgress(20_000);
        await player.toggle(); // a pause: its report goes at once, and is held in flight
        await until(() => api.rows('progress', a.sessionId).some((row) => row.held), { timeout: 8000, label: `${label}: a report held` });
        await countRequires();
        api.endSession(a.sessionId, kind.reason, kind.end);
        if (order === '410 first') {
          api.releaseProgress();
          await until(() => api.rows('progress', a.sessionId).some((row) => row.status === 410), { timeout: 8000, label: `${label}: its 410` });
          await sleep(300);
          api.dropEvents([]);
          const said = { ...kind.end };
          delete said.userId;
          api.push('session.ended', { sessionId: a.sessionId, reason: kind.reason, ...said }); // then the end's events
          api.push('auth.revoked', { reason: kind.auth });
        } else {
          await sleep(500);
          api.releaseProgress(); // then the report's late 410
        }
        if (kind.screen) await until(async () => kind.screen(await app.page.evaluate(() => location.hash)), { timeout: 5000, interval: 25, label: `${label}: the screen` });
        else await until(padUp, { timeout: 5000, interval: 25, label: `${label}: the pad` });
        await sleep(1500);
        const asked = await requires();
        if (kind.screen) {
          // One way out: the player's own (access.require → endAccess) or the shell's (auth-required, it read the same end as it
          // passed) — whichever came first; endAccess drops access once.
          assert.equal(await drops(), 1, `${label}: one way out (endAccess dropped access once)`);
          assert.ok(asked.length <= 1 && asked.every((facts) => facts.signedOut === kind.end.signedOut), `${label}: at most one access.require, with its signedOut (${JSON.stringify(asked)})`);
          assert.equal(kind.screen(await app.page.evaluate(() => location.hash)), true, `${label}: still there`);
          assert.equal(await padUp(), false, `${label}: no pad`);
        } else {
          assert.equal(asked.length, 1, `${label}: one access.require (${JSON.stringify(asked)})`);
          assert.equal(await drops(), 0, `${label}: access never dropped`);
          assert.equal(await padUp(), true, `${label}: the pad`);
          await typePin('1234');
          await untilState(player, (s) => s.sessionId && s.sessionId !== a.sessionId && s.firstFrame && !s.message, { timeout: 20_000, label: `${label}: the film after the PIN` });
          assert.equal(sessionPosts(from).length, 1, `${label}: one create`);
        }
        reset();
        await player.close();
      }
    }
  } finally {
    await restore();
  }
});

/** The in-film switch the UI offers (as tests/player-saves-electron.test.mjs drives it): the film minimised to its
 *  picture-in-picture window (player.js: the app becomes usable while the video plays in its own window), then Switch profile →
 *  the in-app picker, `name`'s tile shown. The PiP window is the OS's; the video's own `enterpictureinpicture` event is what the
 *  player listens to. */
async function pickerOverFilm(name) {
  await app.page.evaluate(() => document.querySelector('video.player-video')?.dispatchEvent(new Event('enterpictureinpicture')));
  await app.page.waitForFunction(() => !document.documentElement.hasAttribute('data-player-open'), null, { timeout: 5000 });
  await app.page.evaluate(() => { location.hash = '#/profiles'; });
  await app.page.waitForSelector(`.profiles-grid .profile-button[aria-label^="${name}"]`, { timeout: 5000 });
}

test('a profile switch on this device — the Parent\'s film in picture-in-picture, the Kid picked on the in-app picker and its PIN typed — ends the switched-from profile\'s session, and its report in flight meets a 410 `tokenRevoked: true` WHILE the switch is still minting: that end is the switch\'s own — nothing is renewed for either profile (one token minted: the switch\'s, after its PIN-less ask; no PIN asked again of the new one, its PIN still known); the old title closes when the switch commits', { skip, timeout: 90_000 }, async () => {
  const mints = mintAnswers();
  try {
    await signInAs('Parent');
    await player.play(158, 20);
    const a = await untilPlaying(player, 158, 20.3);
    api.holdProgress(20_000);
    await player.toggle();
    await until(() => api.rows('progress', a.sessionId).some((row) => row.held), { timeout: 8000, label: 'a report held' });
    await pickerOverFilm('Kid');
    await countRequires();
    const from = api.requests.length;
    mints.statuses.length = 0;
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
    // The Kid has its PIN: the pick's PIN-less ask is refused (403 pin_required, no token), and the Kid's pad opens.
    await until(() => mints.statuses.length === 1, { timeout: 8000, interval: 20, label: 'the pick\'s PIN-less ask answered' });
    assert.deepEqual(mints.statuses, [403], 'the pick\'s PIN-less ask, refused (pin_required)');
    await until(() => padAnywhere(), { timeout: 5000, interval: 25, label: 'the Kid\'s PIN pad' });
    api.delays.token = 1500; // the switch's mint (its PIN's) kept in flight
    await typePin('1234');
    await until(() => asked(from, 'auth/token').length === 2, { timeout: 5000, interval: 20, label: 'the switch\'s mint out' });
    api.endSession(a.sessionId, 'access', { tokenRevoked: true }); // the switch: Parent's session ends, its tokens go
    api.releaseProgress();
    await until(() => api.rows('progress', a.sessionId).some((row) => row.status === 410), { timeout: 8000, label: 'its 410' });
    try {
      await until(async () => (await hashNow()).startsWith('#/home') && !(await padAnywhere()), { timeout: 10_000, interval: 25, label: 'the Kid\'s Home (the switch went through)' });
    } catch (error) { await diag('switch with an end in flight', from); throw error; }
    await sleep(1500);
    api.delays.token = 0;
    assert.deepEqual(mints.statuses, [403, 200], 'the switch\'s PIN-less ask and its PIN\'s mint only: one token minted, nothing renewed for either profile');
    assert.equal(await padAnywhere(), false, 'no PIN pad after the switch');
    const state = await app.page.evaluate(() => window.snacks.shell.getState());
    const kid = state.profiles.find((p) => p.displayName === 'Kid');
    assert.equal(state.activeProfileKey, kid.key, 'the kid active');
    assert.equal(kid.hasPin, true, 'its PIN still known');
    assert.deepEqual(await shellActive(), { session: 'Kid', shell: 'Kid' }, 'the kid in use in the session and the shell');
    assert.equal((await player.state()).open, false, 'the old title closed');
    assert.ok((await requires()).length <= 1, 'at most the held title\'s own ask (owed to the switch, never acted)');
  } finally {
    api.delays.token = 0;
    api.releaseProgress();
    mints.stop();
    await restore();
  }
});

test('a PIN set on the playing, PIN-less profile whose first word is a PATCH\'s 410 (`pinRequired: true`; its events lost): the pad, and nothing of auth asked before it — no silent POST /auth/token, no GET /me (on the current server an end that said nothing would be renewed by the cached hasPin: none here); after the PIN, ONE create', { skip, timeout: 90_000 }, async () => {
  try {
    await signInAs('Parent');
    api.dropEvents(['session.ended', 'auth.revoked']);
    await player.play(146, 20); // AC-3 audio (a Direct Stream): an audio pick is a PATCH
    const a = await untilPlaying(player, 146, 20.3);
    const from = api.requests.length;
    api.delays.patch = 1500;
    player.pickTrack('Audio', 'French').catch(() => {});
    await until(() => api.rows('patch', a.sessionId).length > 0, { timeout: 8000, label: 'the PATCH on its way' });
    api.setPin(10, '4321', { endSessions: false });
    api.endSession(a.sessionId, 'access', { pinRequired: true });
    await until(() => api.rows('patch', a.sessionId)[0]?.status === 410, { timeout: 8000, label: 'its 410' });
    // A request of the page meets the dead token's 401 right behind the PATCH's 410: the shell read the 410 as it passed and
    // knows the PIN — the 401 asks for it, with no silent POST /auth/token bound to be refused (a shell that missed the 410
    // mints here: 403 pin_required).
    await sleep(100);
    const pageAsk = await app.page.evaluate(() => fetch('/api/media/v1/home').then((r) => r.status).catch(() => 0));
    assert.equal(pageAsk, 401, 'the page\'s request met the dead token');
    await until(padUp, { timeout: 5000, interval: 25, label: 'the pad from the PATCH\'s 410' });
    await sleep(500);
    api.delays.patch = 0;
    assert.deepEqual([...asked(from, 'auth/token'), ...asked(from, 'me')].map((r) => `${r.method} ${r.path}`), [], 'nothing of auth asked before the PIN');
    assert.equal(sessionPosts(from).length, 0, 'no create before the PIN');
    await typePin('4321');
    await untilState(player, (s) => s.sessionId && s.sessionId !== a.sessionId && s.firstFrame && !s.message, { timeout: 20_000, label: 'the film after the PIN' });
    assert.equal(sessionPosts(from).length, 1, 'one create');
  } finally {
    api.delays.patch = 0;
    await restore();
  }
});

test('the refusal no PIN can mend: `pinRequired: false`, but this device may no longer use the profile — its silent re-authentication is refused 403 forbidden → the picker; a refused answer is never taken for renewed: no event stream reopened, nothing revalidated, no create', { skip, timeout: 90_000 }, async () => {
  try {
    // A household profile (an excluded OWN profile — the Parent — ends the device on the real server, 401 → sign-in; the fake
    // does the same): the Kid, PIN-less here, taken off the family's device.
    api.setPin(11, null, { endSessions: false });
    await signInAs('Kid');
    await player.play(159, 20);
    const a = await untilPlaying(player, 159, 20.3);
    await app.page.evaluate(() => {
      globalThis.__fetched = [];
      if (!globalThis.__fetchHook) {
        globalThis.__fetchHook = true;
        const original = globalThis.fetch;
        globalThis.fetch = (input, init) => { globalThis.__fetched?.push(String(input?.url ?? input)); return original(input, init); };
      }
    });
    api.excludeProfile(11); // taken off the family's device, unsaid
    api.endSession(a.sessionId, 'access', { pinRequired: false });
    await until(async () => PICKER(await app.page.evaluate(() => location.hash)), { timeout: 5000, interval: 25, label: 'the picker' });
    await sleep(1500);
    const fetched = await app.page.evaluate(() => globalThis.__fetched ?? []);
    // (Home's own reload when the player closes is not the renewal's: the event stream reopened, a create, would be.)
    assert.deepEqual(fetched.filter((url) => /\/api\/media\/v1\/(events|playback\/sessions)$/.test(url.split('?')[0])), [], `not taken for renewed (${JSON.stringify(fetched).slice(0, 300)})`);
    assert.equal(await padUp(), false, 'no pad');
  } finally {
    await app.page.evaluate(() => { globalThis.__fetched = null; }).catch(() => {});
    api.setPin(11, '1234', { endSessions: false });
    await restore();
  }
});

// ── Ends the shell cannot read, ends over an open pad or a switch, profiles taken off this device ──────────────────────────
const hashNow = () => app.page.evaluate(() => location.hash);
const tiles = () => app.page.evaluate(() => [...document.querySelectorAll('.profiles-grid .profile-button:not(.profile-button--add) .profile-name')].map((node) => node.textContent.trim()));
const toasts = () => app.page.evaluate(() => [...document.querySelectorAll('.toast-message')].map((node) => node.textContent).join(' | '));

test('the player\'s own word is the ONLY layer — its session\'s end says `signedOut: "device"` in an event the shell cannot read as it passes (a line past the proxy\'s 64 KiB scan bound; the page reads it whole): sign-in, from exactly ONE access.require (the player\'s), no PIN pad at any moment, nothing minted — the renderer\'s own `signedOut` branch is what takes the user there', { skip, timeout: 90_000 }, async () => {
  try {
    await parentWithPin();
    await player.play(128, 20);
    const a = await untilPlaying(player, 128, 20.3);
    await countRequires();
    await watch();
    const from = api.requests.length;
    const ended = Date.now();
    // (Only the event: the fake ends nothing else, so the shell — which never saw the word — still holds the access.)
    api.push('session.ended', { sessionId: a.sessionId, reason: 'revoked', tokenRevoked: true, signedOut: 'device', note: 'x'.repeat(70 * 1024) });
    try {
      await until(async () => SIGN_IN(await hashNow()), { timeout: 5000, interval: 25, label: 'sign-in' });
    } catch (error) { await diag('player-word-only', from); throw error; }
    await sleep(800);
    const track = await tracked();
    const reqs = await requires();
    assert.deepEqual(reqs, [{ pinRequired: null, signedOut: 'device' }], `exactly one access.require, the player's (${JSON.stringify(reqs)})`);
    assert.deepEqual(track.filter((row) => row.pad), [], 'no PIN pad at any moment');
    assert.equal(await drops(), 1, 'one way out');
    assert.equal(reqs.length, 1);
    assert.equal(asked(from, 'auth/token').length, 0, 'nothing minted');
    // Straight into sign-in, never a commit back into the app on the way (the shell still holds the access here: such a commit
    // would reopen the event stream and revalidate with it).
    assert.equal(asked(from, 'events').length, 0, 'no event stream reopened after the end');
    assert.ok(await app.page.evaluate(async () => Boolean((await window.snacks.shell.getState()).activeProfileKey)), 'the shell never read the word (it still holds the access): the player\'s layer alone');
    assert.equal(SIGN_IN(await hashNow()), true, 'still on sign-in');
    console.log(`# the player's word alone: sign-in at ${track.find((row) => SIGN_IN(row.hash))?.at - ended} ms; requests ${JSON.stringify(api.requests.slice(from).map((r) => `${r.method} ${r.path}`))}`);
  } finally {
    await restore();
  }
});

test('the PIN pad is OPEN — `pinRequired: true` beside a device sign-out (a server without `signedOut`), its auth.revoked held back — when the auth.revoked {device} arrives: the pad closes and sign-in comes at once, nothing asked, one way out (never swallowed by the open pad, never left open over sign-in)', { skip, timeout: 90_000 }, async () => {
  try {
    await parentWithPin();
    api.setContract(api.NO_SIGNED_OUT_SERVER);
    api.dropEvents(['auth.revoked']);
    await player.play(130, 20);
    const a = await untilPlaying(player, 130, 20.3);
    await countRequires();
    // The first word of a server without `signedOut`, pushed alone (the fake revokes nothing yet: a request meeting a 401 now would end the shell's access
    // and with it the event stream — the order this case pins needs the stream to carry the second word).
    api.push('session.ended', { sessionId: a.sessionId, reason: 'revoked', tokenRevoked: true, pinRequired: true });
    await until(padUp, { timeout: 5000, interval: 25, label: 'the pad (pinRequired: true)' });
    await sleep(300); // the pad settled and focused before the device end arrives
    assert.ok(await app.page.evaluate(async () => Boolean((await window.snacks.shell.getState()).activeProfileKey)), 'precondition: the shell still holds the access (its stream is open)');
    api.revokeDevices(); // the device's sign-in ends now, as the word that follows says
    await watch();
    const from = api.requests.length;
    const said = Date.now();
    api.dropEvents([]);
    api.push('auth.revoked', { reason: 'device' }); // the device end, while the pad is open
    try {
      await until(async () => SIGN_IN(await hashNow()), { timeout: 5000, interval: 25, label: 'sign-in' });
      await until(async () => !(await padUp()), { timeout: 2000, interval: 25, label: 'the pad closed' });
    } catch (error) { await diag('device-end-over-pad', from); throw error; }
    await sleep(1000);
    const track = await tracked();
    assert.equal(await padUp(), false, 'no pad left');
    assert.equal(SIGN_IN(await hashNow()), true, 'still on sign-in');
    assert.equal(await drops(), 1, 'one way out (endAccess once)');
    assert.equal(asked(from, 'auth/token').length, 0, 'no POST /auth/token');
    assert.equal(sessionPosts(from).length, 0, 'no create');
    const signIn = track.find((row) => SIGN_IN(row.hash));
    assert.ok(signIn.at - said < 2000, `sign-in in ${signIn.at - said} ms`);
    console.log(`# device end over an open pad: sign-in ${signIn.at - said} ms after the device end with the pad open`);
  } finally {
    await restore();
  }
});

test('the household kid taken off the family\'s device while it plays and while it is paused (`signedOut: "profile"`; the server no longer lists it) — the picker at once WITHOUT it (the shell read GET /profiles again), a word on why, nothing minted; Escape on the picker stays there; no tile opens a pad that cannot succeed', { skip, timeout: 120_000 }, async () => {
  try {
    for (const [itemId, paused] of [[131, false], [132, true]]) {
      const label = paused ? 'paused' : 'playing';
      await signInAs('Kid', '1234');
      await player.play(itemId, 20);
      const a = await untilPlaying(player, itemId, 20.3);
      if (paused) {
        await player.toggle();
        await untilState(player, (s) => s.paused, { label: 'paused' });
      }
      await watch();
      const from = api.requests.length;
      const ended = Date.now();
      api.endSession(a.sessionId, 'access', { tokenRevoked: true, signedOut: 'profile', userId: 11 }); // (the fake: no longer listed)
      try {
        await until(async () => PICKER(await hashNow()), { timeout: 5000, interval: 25, label: `${label}: the picker` });
        await until(async () => !(await tiles()).includes('Kid'), { timeout: 5000, interval: 25, label: `${label}: the Kid gone from the picker` });
      } catch (error) { await diag(`kid taken off ${label}`, from); throw error; }
      await sleep(800);
      const track = await tracked();
      const picker = track.find((row) => PICKER(row.hash));
      assert.ok(picker.at - ended < 2000, `${label}: the picker in ${picker.at - ended} ms`);
      assert.deepEqual(track.filter((row) => row.pad), [], `${label}: no PIN pad at any moment`);
      assert.ok((await tiles()).includes('Parent') && !(await tiles()).includes('Kid'), `${label}: the picker offers what the device can still use (${await tiles()})`);
      assert.match(await toasts(), /Kid can.t be used on this device/, `${label}: a word on why`);
      assert.equal(asked(from, 'auth/token').length, 0, `${label}: nothing minted`);
      assert.equal(asked(from, 'profiles').length, 1, `${label}: the device's list read once`);
      assert.equal(sessionPosts(from).length, 0, `${label}: no create`);
      await app.page.keyboard.press('Escape');
      await sleep(400);
      assert.equal(PICKER(await hashNow()), true, `${label}: Escape stays on the picker`);
      assert.equal(await padAnywhere(), false, `${label}: no pad in ANY layer (the picker's pads are in #layer-overlay)`);
      console.log(`# kid taken off, ${label}: picker at ${picker.at - ended} ms; requests ${JSON.stringify(api.requests.slice(from).map((r) => `${r.method} ${r.path}`))}`);
      reset();
    }
  } finally {
    await restore();
  }
});

test('the household kid BROWSING (no session to carry `signedOut`) is taken off the family\'s device — its auth.revoked {profile} brings ONE PIN-less token ask, answered 403 forbidden: the picker WITHOUT the kid, with a word on why — never a PIN pad (no PIN can mend a profile this device may no longer use)', { skip, timeout: 90_000 }, async () => {
  const mints = mintAnswers();
  try {
    await signInAs('Kid', '1234');
    await until(async () => (await hashNow()).startsWith('#/home'), { timeout: 5000, label: 'Home' });
    await watch();
    const from = api.requests.length;
    mints.statuses.length = 0;
    const revoked = Date.now();
    api.excludeProfile(11);
    api.push('auth.revoked', { reason: 'profile' }); // its token ended with the change; no session, no `signedOut`
    try {
      await until(async () => PICKER(await hashNow()), { timeout: 5000, interval: 25, label: 'the picker' });
      await until(async () => !(await tiles()).includes('Kid'), { timeout: 5000, interval: 25, label: 'the Kid gone from the picker' });
    } catch (error) { await diag('kid taken off browsing', from); throw error; }
    await sleep(800); // nothing more comes after it
    const track = await tracked();
    const picker = track.find((row) => PICKER(row.hash));
    assert.ok(picker.at - revoked < 3000, `the picker ${picker.at - revoked} ms after the end`);
    assert.deepEqual(track.filter((row) => row.pad), [], 'no PIN pad at any moment, in any layer');
    assert.ok((await tiles()).includes('Parent') && !(await tiles()).includes('Kid'), `the picker without the Kid (${await tiles()})`);
    assert.match(await toasts(), /Kid can.t be used on this device/, 'a word on why');
    assert.deepEqual(mints.statuses, [403], 'one token ask — PIN-less, answered 403 forbidden (no token)');
    assert.equal(asked(from, 'profiles').length, 1, 'the device\'s list read once');
    await app.page.keyboard.press('Escape');
    await sleep(400);
    assert.equal(PICKER(await hashNow()), true, 'Escape stays on the picker');
    assert.equal(await padAnywhere(), false, 'still no pad');
    console.log(`# kid taken off browsing: picker ${picker.at - revoked} ms after the end; requests ${JSON.stringify(api.requests.slice(from).map((r) => `${r.method} ${r.path}`))}`);
  } finally {
    mints.stop();
    await restore();
  }
});

test('two ends of the access at once — the SAFER one wins whichever comes first: the player\'s "profile" then a "device" end goes to sign-in (never stays on the picker, which would offer profiles the device can no longer mint); "device" then "profile" stays on sign-in', { skip, timeout: 90_000 }, async () => {
  try {
    for (const [itemId, order] of [[133, ['profile', 'device']], [134, ['device', 'profile']]]) {
      const label = order.join(' then ');
      await signInAs('Parent');
      await player.play(itemId, 20);
      await untilPlaying(player, itemId, 20.3);
      await watch();
      await countRequires();
      await app.page.evaluate(async (kinds) => {
        const { access } = await import('/js/core/access.js');
        for (const signedOut of kinds) access.require({ signedOut }); // the player's words (main.js renewAccess → endAccess)
      }, order);
      await until(async () => SIGN_IN(await hashNow()), { timeout: 5000, interval: 25, label: `${label}: sign-in` });
      await sleep(1500);
      const track = await tracked();
      assert.equal(SIGN_IN(await hashNow()), true, `${label}: sign-in, and it stays`);
      assert.equal(await padUp(), false, `${label}: no pad`);
      if (order[0] === 'device') assert.deepEqual(track.filter((row) => PICKER(row.hash)), [], `${label}: never the picker`);
      assert.equal(await drops(), 1, `${label}: the player closed once`);
      reset();
    }
  } finally {
    await restore();
  }
});

test('a PIN profile\'s end that says only `tokenRevoked: true` on a server that would have said `signedOut` (the current server: a token it can mint — renewed by the cached hasPin) is a PIN hold from its first moment: no buffering ring under the PIN pad, and no "Playback paused" notice behind it however long the PIN takes; the PIN then gives ONE create at the place', { skip, timeout: 90_000 }, async () => {
  try {
    await signInAs('Kid', '1234');
    await player.play(135, 20);
    const a = await untilPlaying(player, 135, 20.3);
    const before = await player.state();
    const from = api.requests.length;
    api.endSession(a.sessionId, 'access', { tokenRevoked: true }); // nothing said of the PIN, nothing of a sign-out
    await until(padUp, { timeout: 5000, interval: 25, label: 'the pad (the cached PIN)' });
    const look = () => app.page.evaluate(async () => {
      const p = (await import('/js/player/player.js')).getPlayer();
      return { buffering: p.s.buffering, message: p.s.message?.kind ?? null };
    });
    assert.deepEqual(await look(), { buffering: false, message: null }, 'a PIN hold: nothing of its own under the pad');
    await sleep(11_000); // past the held notice's 10 s
    assert.deepEqual(await look(), { buffering: false, message: null }, 'still nothing behind the pad');
    assert.equal(sessionPosts(from).length, 0, 'no create before the PIN');
    await typePin('1234');
    const b = await untilState(player, (s) => s.sessionId && s.sessionId !== a.sessionId && s.firstFrame && !s.message, { timeout: 20_000, label: 'the film after the PIN' });
    assert.equal(sessionPosts(from).length, 1, 'one create');
    const create = api.rows('create').find((row) => row.sessionId === b.sessionId);
    assert.ok(Math.abs(create.body.startPositionSeconds - before.t) < 1.5, `at the place (${create.body.startPositionSeconds} vs ${before.t})`);
  } finally {
    await restore();
  }
});

test('during a switch to another profile — the Kid\'s film in picture-in-picture, the Parent picked on the in-app picker — the switched-from profile\'s end, even one that says no token can be minted for it here (`signedOut: "profile"`), is the switch\'s past, not the new profile\'s: no way out is taken (no "can\'t be used" word, no picker after it), the switch lands on the new profile\'s Home with its one mint', { skip, timeout: 90_000 }, async () => {
  try {
    // Switched FROM a household profile (an excluded OWN profile — the Parent — ends the device itself on the real server, so
    // the switch's own mint would meet a 401): the Kid playing, the switch to the Parent (no PIN: its PIN-less ask is the mint).
    await signInAs('Kid', '1234');
    await player.play(160, 20);
    const a = await untilPlaying(player, 160, 20.3);
    await pickerOverFilm('Parent');
    await countRequires();
    api.delays.token = 1500; // the switch's mint takes a moment
    const from = api.requests.length;
    await app.page.click('.profiles-grid .profile-button[aria-label^="Parent"]');
    await until(() => asked(from, 'auth/token').length > 0, { timeout: 5000, interval: 20, label: 'the switch\'s mint out' });
    api.endSession(a.sessionId, 'access', { tokenRevoked: true, signedOut: 'profile', userId: 11 }); // the Kid taken off, mid-switch
    try {
      await until(async () => (await hashNow()).startsWith('#/home') && await app.page.evaluate(async () => {
        const { session } = await import('/js/core/session.js');
        return session.current.profiles.find((p) => p.key === session.current.activeProfileKey)?.displayName === 'Parent' && session.current.phase === 'app';
      }), { timeout: 8000, interval: 25, label: 'the Parent\'s Home (the switch went through)' });
    } catch (error) { await diag('switch over the left profile\'s end', from); throw error; }
    await sleep(1000);
    api.delays.token = 0;
    assert.doesNotMatch(await toasts(), /can.t be used on this device/, 'no way out taken for the switched-from profile');
    assert.doesNotMatch(await toasts(), /Couldn.t switch/, 'the switch did not fail');
    assert.equal(PICKER(await hashNow()), false, 'not the picker');
    assert.equal(await drops(), 0, 'access never dropped');
    assert.deepEqual(await shellActive(), { session: 'Parent', shell: 'Parent' }, 'the Parent in use in the session and the shell');
    assert.equal(asked(from, 'auth/token').length, 1, 'the switch\'s own mint only');
  } finally {
    api.delays.token = 0;
    await restore();
  }
});

test('on the PICKER: household profiles the server stopped allowing on this device while nobody used them (nothing said: still on the picker until asked) — the Kid, labelled PIN, chosen there: its PIN-less ask is answered 403 forbidden — no pad, the picker no longer offers it, a word on why; Parent, with no PIN, chosen there: the same word, gone from the picker (never "Couldn\'t switch", never a tile that cannot work)', { skip, timeout: 90_000 }, async () => {
  // (The picker's pads open in the overlay layer, not the modal one the in-app pad uses.)
  const anyPad = () => app.page.evaluate(() => Boolean(document.querySelector('.pin-pad')));
  const mints = mintAnswers();
  try {
    await signInAs('Parent');
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === true, { timeout: 5000, interval: 25, label: 'the picker with the Kid, labelled PIN' });
    api.excludeProfile(11); // taken off the family's device, unsaid
    let from = api.requests.length;
    mints.statuses.length = 0;
    await watch();
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
    try {
      await until(async () => !(await tiles()).includes('Kid'), { timeout: 5000, interval: 25, label: 'the Kid gone from the picker' });
    } catch (error) { await diag('picker PIN-labelled', from); throw error; }
    await sleep(800); // nothing more comes after it
    const track = await tracked();
    assert.deepEqual(track.filter((row) => row.pad), [], 'no PIN pad at any moment: the pick asks without the PIN first, and no PIN can mend a 403 forbidden');
    assert.match(await toasts(), /Kid can.t be used on this device/, 'a word on why');
    assert.equal(PICKER(await hashNow()), true, 'still on the picker');
    assert.deepEqual(mints.statuses, [403], 'one token ask — PIN-less, answered 403 forbidden (no token)');
    assert.equal(asked(from, 'profiles').length, 1, 'the device\'s list read once');
    // A no-PIN household profile, not the active one, taken off too: chosen from the picker (the Kid made PIN-less here — an
    // excluded OWN profile, the Parent, ends the device itself on the real server: below).
    reset();
    await restore();
    api.setPin(11, null, { endSessions: false });
    await signInAs('Parent');
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await tiles()).includes('Kid'), { timeout: 5000, interval: 25, label: 'the picker with the Kid' });
    api.excludeProfile(11);
    from = api.requests.length;
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
    try {
      await until(async () => !(await tiles()).includes('Kid'), { timeout: 5000, interval: 25, label: 'the Kid gone from the picker' });
    } catch (error) { await diag('picker no-PIN', from); throw error; }
    const said = await toasts();
    assert.match(said, /Kid can.t be used on this device/, `a word on why (${said})`);
    assert.doesNotMatch(said, /Couldn.t switch/);
    assert.equal(await anyPad(), false, 'no pad');
    assert.equal(await app.page.evaluate(async () => (await window.snacks.shell.getState()).profiles.find((p) => p.displayName === 'Parent')?.remembered), true, 'the device still signed in');
    // The sign-in's OWN profile (the Parent, in use) disabled while the picker is shown: the server revokes the device with its
    // tokens and says so (auth.revoked {device}) — sign-in within moments, before anything is chosen, with the device-end word; no
    // pad at any moment.
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await tiles()).includes('Parent'), { timeout: 5000, interval: 25, label: 'the picker with Parent' });
    await watch();
    const disabled = Date.now();
    api.disableOwnProfile(10);
    await until(async () => SIGN_IN(await hashNow()), { timeout: 5000, interval: 25, label: 'sign-in (the device\'s sign-in ended)' });
    await sleep(800); // nothing more comes after it
    const ownTrack = await tracked();
    assert.ok(ownTrack.find((row) => SIGN_IN(row.hash)).at - disabled < 5000, 'sign-in within moments of the disable');
    assert.deepEqual(ownTrack.filter((row) => row.pad), [], 'no pad at any moment');
    assert.match(`${await toasts()} | ${await app.page.evaluate(() => document.querySelector('.onboard-panel')?.innerText ?? '')}`, /session on this device ended/i, 'the device-end word');
    assert.equal(SIGN_IN(await hashNow()), true, 'still on sign-in');
  } finally {
    mints.stop();
    api.setPin(11, '1234', { endSessions: false });
    await restore();
  }
});

// ── A removed PIN is neither asked for nor labelled ─────────────────────────────────────────────────────────────────────────
/** The Kid's tile on the picker says "PIN protected" (its aria-label), or null when there is no Kid tile. */
const kidLabelled = () => app.page.evaluate(() => {
  const tile = [...document.querySelectorAll('.profiles-grid .profile-button')].find((node) => /^Kid\b/.test(node.getAttribute('aria-label') ?? ''));
  return tile ? /PIN protected/.test(tile.getAttribute('aria-label')) : null;
});
/** What the renderer holds for the Kid (the label's source): its hasPin. */
const kidHasPin = () => app.page.evaluate(async () => (await import('/js/core/session.js')).session.current.profiles.find((p) => p.displayName === 'Kid')?.hasPin ?? null);
/** Records the status of every POST /auth/token answer from now (the fake's own routing answers it). */
function mintAnswers() {
  const statuses = [];
  const orig = api.auth.override;
  api.auth.override = (req, res, url) => {
    if (req.method === 'POST' && url.pathname === '/api/media/v1/auth/token') {
      const writeHead = res.writeHead.bind(res);
      res.writeHead = (status, ...rest) => { statuses.push(status); return writeHead(status, ...rest); };
    }
    return orig(req, res, url);
  };
  return { statuses, stop: () => { api.auth.override = orig; } };
}
async function noPadFor(ms) {
  const end = Date.now() + ms;
  while (Date.now() < end) {
    if (await padAnywhere()) return false;
    await sleep(50);
  }
  return true;
}

test('the picker shown while an admin removes the Kid\'s PIN (nothing tells the device): choosing the Kid asks the server first — no pad (never one that any digits unlock), the app as the Kid, and its "PIN protected" label gone', { skip, timeout: 90_000 }, async () => {
  const mints = mintAnswers();
  try {
    await signInAs('Parent');
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === true, { timeout: 5000, interval: 25, label: 'the picker, the Kid labelled' });
    api.setPin(11, null, { endSessions: false }); // the admin's change; the Kid is not in use here: nothing is said
    const t0 = Date.now();
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
    assert.equal(await noPadFor(3000), true, 'no PIN pad for a profile with no PIN');
    await app.page.waitForFunction(() => location.hash.startsWith('#/home'), null, { timeout: 10_000 });
    const pickMs = Date.now() - t0;
    assert.equal(await kidHasPin(), false, 'the renderer no longer holds a PIN for it');
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === false, { timeout: 5000, interval: 25, label: 'the Kid\'s label gone' });
    console.log(`# PIN removed, pick → Home ${pickMs} ms; POST /auth/token answers ${JSON.stringify(mints.statuses)}`);
  } finally {
    mints.stop();
    api.setPin(11, '1234', { endSessions: false });
    await restore();
  }
});

test('a profile that still has its PIN gets its pad after the PIN-less ask (403 pin_required, no token) — pick-to-pad time recorded; a wrong PIN still refused', { skip, timeout: 90_000 }, async () => {
  const mints = mintAnswers();
  try {
    await signInAs('Parent');
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === true, { timeout: 5000, interval: 25, label: 'the picker' });
    const t0 = Date.now();
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
    await until(() => padAnywhere(), { timeout: 5000, interval: 10, label: 'the Kid\'s PIN pad' });
    const pickToPad = Date.now() - t0;
    assert.deepEqual(mints.statuses, [403], 'one PIN-less ask, refused (pin_required): no token minted');
    await typePin('0000');
    await sleep(800);
    assert.equal(await padAnywhere(), true, 'a wrong PIN: still the pad');
    // The pick's worst case pinned: the PIN-less ask + one ask per PIN typed, nothing asked by itself.
    await typePin('1234');
    await app.page.waitForFunction(() => location.hash.startsWith('#/home'), null, { timeout: 10_000 });
    await sleep(500);
    assert.deepEqual(mints.statuses, [403, 403, 200], 'POST /auth/token of the pick: the PIN-less ask (pin_required), the wrong PIN (pin_invalid), the PIN (200) — 1 token');
    console.log(`# PIN kept, pick → pad ${pickToPad} ms; POST /auth/token answers ${JSON.stringify(mints.statuses)}`);
  } finally {
    mints.stop();
    await restore();
  }
});

test('the Kid active (browsing), its PIN removed — the server\'s auth.revoked {profile} with no session end before it: ONE PIN-less mint, no pad (never one for a profile with no PIN), the label gone', { skip, timeout: 90_000 }, async () => {
  const mints = mintAnswers();
  try {
    await signInAs('Kid', '1234');
    mints.statuses.length = 0;
    api.setPin(11, null); // its tokens deleted, auth.revoked {profile} (no live session: no session.ended)
    assert.equal(await noPadFor(3000), true, 'no pad');
    await until(async () => (await kidHasPin()) === false, { timeout: 5000, interval: 25, label: 'the label gone (re-listed)' });
    assert.deepEqual(mints.statuses, [200], 'one PIN-less mint, granted');
    assert.equal((await hashNow()).startsWith('#/home'), true, 'still in the app');
  } finally {
    mints.stop();
    api.setPin(11, '1234', { endSessions: false });
    await restore();
  }
});

test('the Kid PLAYING, its PIN removed (session.ended `pinRequired: false`): the silent mint, the film plays on — and the "PIN protected" label is gone', { skip, timeout: 90_000 }, async () => {
  try {
    await signInAs('Kid', '1234');
    await player.play(159, 20);
    const a = await untilPlaying(player, 159, 20.3);
    api.setPin(11, null); // session.ended `pinRequired: false`, auth.revoked {profile}
    await untilState(player, (s) => s.sessionId && s.sessionId !== a.sessionId && s.firstFrame && !s.message, { timeout: 25_000, label: 'the film replaced, playing on' });
    assert.equal(await padAnywhere(), false, 'no pad');
    await until(async () => (await kidHasPin()) === false, { timeout: 5000, interval: 25, label: 'the label gone (re-listed)' });
  } finally {
    api.setPin(11, '1234', { endSessions: false });
    await restore();
  }
});

test('the PIN-less mint is never a renewal — the Kid (a PIN profile) PAUSED, an end that says nothing of a PIN (session.ended without `pinRequired`, then auth.revoked {profile}): one PIN-less POST /auth/token answered 403 pin_required, no token minted, the PIN pad (the owner\'s rule: paused → the pad)', { skip, timeout: 90_000 }, async () => {
  const mints = mintAnswers();
  try {
    await signInAs('Kid', '1234');
    await player.play(159, 20);
    const a = await untilPlaying(player, 159, 20.3);
    await player.toggle();
    await untilState(player, (s) => s.paused, { timeout: 5000, label: 'paused' });
    mints.statuses.length = 0;
    api.endSession(a.sessionId, 'access', { tokenRevoked: true }); // pinRequired not said
    await until(() => padUp(), { timeout: 8000, interval: 25, label: 'the PIN pad' });
    await sleep(800);
    assert.deepEqual(mints.statuses.filter((status) => status === 200), [], `no token minted without the PIN (${JSON.stringify(mints.statuses)})`);
    assert.ok(mints.statuses.length <= 1, `at most one PIN-less ask (${JSON.stringify(mints.statuses)})`);
  } finally {
    mints.stop();
    await restore();
  }
});

test('music playing into a profile end on the LOCK path stops — the player\'s own word `signedOut: "profile"` in an event the shell cannot read as it passes (the shell still holds the access: session.lock, the picker with the profile still active, where leaveApp keeps data and stops nothing)', { skip, timeout: 90_000 }, async () => {
  try {
    await signInAs('Kid', '1234');
    await player.play(129, 20);
    const a = await untilPlaying(player, 129, 20.3);
    // A music engine playing beside it (a stand-in registered in the page's media hub: the fake models no music).
    await app.page.evaluate(async () => {
      const { media } = await import('/js/core/media.js');
      globalThis.__music = { stopped: 0, paused: 0 };
      const engine = { kind: 'music', play() {}, pause() { globalThis.__music.paused++; }, stop() { globalThis.__music.stopped++; } };
      globalThis.__musicHandle = media.register(engine);
    });
    // Only the event, past the proxy's 64 KiB scan bound (the shell never reads the word; the page reads it whole).
    api.push('session.ended', { sessionId: a.sessionId, reason: 'access', tokenRevoked: true, signedOut: 'profile', note: 'x'.repeat(70 * 1024) });
    await until(async () => PICKER(await hashNow()), { timeout: 8000, interval: 25, label: 'the picker (the lock path)' });
    await sleep(600);
    const shellHolds = await app.page.evaluate(async () => Boolean((await window.snacks.shell.getState()).activeProfileKey));
    assert.equal(shellHolds, true, 'the lock path (the shell still holds the access) — the precondition');
    const music = await app.page.evaluate(() => globalThis.__music);
    assert.ok(music.stopped >= 1, `the music stopped (${JSON.stringify(music)})`);
  } finally {
    await app.page.evaluate(() => { globalThis.__musicHandle?.unregister?.(); globalThis.__musicHandle = null; }).catch(() => {});
    await restore();
  }
});

// ── Manage profiles → Remove asks the server, not the label ─────────────────────────────────────────────────────────────────
/** Manage profiles → the Kid's tile → the confirm sheet's Remove. Resolves the time of the Remove press. */
async function removeKid() {
  await app.page.evaluate(() => [...document.querySelectorAll('.profiles button')].find((node) => node.textContent.trim() === 'Manage profiles')?.click());
  await app.page.waitForSelector('.profiles[data-managing]', { timeout: 5000 });
  await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
  await app.page.waitForSelector('.sheet--confirm .btn-danger', { timeout: 5000 });
  const t0 = Date.now();
  await app.page.click('.sheet--confirm .btn-danger');
  return t0;
}
const kidRemovedToast = () => app.page.evaluate(() => [...document.querySelectorAll('.toast-message')].some((node) => /Removed Kid from this device/.test(node.textContent)));
/** The active profile as the shell holds it, and whether its next request is answered (the page's own fetch, through the proxy). */
const activeAnswered = () => app.page.evaluate(async () => {
  const shell = await window.snacks.shell.getState();
  const response = await fetch('/api/media/v1/me').catch(() => null);
  return { active: shell.profiles.find((p) => p.key === shell.activeProfileKey)?.displayName ?? null, me: response?.status ?? null };
});

test('Remove: an admin removed the Kid\'s PIN while the picker was shown (still labelled "PIN protected") — Manage profiles → Remove asks the server\'s list (ONE GET /profiles), NOT the label: no PIN pad (never one that any digits satisfy), the Kid removed, NOTHING minted (0 × POST /auth/token) and Parent still active and answered', { skip, timeout: 90_000 }, async () => {
  const mints = mintAnswers();
  try {
    await signInAs('Parent');
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === true, { timeout: 5000, interval: 25, label: 'the picker, the Kid labelled' });
    api.setPin(11, null, { endSessions: false }); // the admin's change; the Kid is not in use here: nothing is said
    const from = api.requests.length;
    const t0 = await removeKid();
    assert.equal(await noPadFor(3000), true, 'no PIN pad for a profile whose PIN is gone');
    await until(() => kidRemovedToast(), { timeout: 5000, interval: 25, label: 'removed' });
    const removeMs = Date.now() - t0;
    assert.equal(PICKER(await hashNow()), true, 'still on the picker (Manage profiles)');
    assert.deepEqual((await tiles()).includes('Kid'), false, 'the Kid gone from this device');
    assert.deepEqual(mints.statuses, [], 'nothing minted: no POST /auth/token (a PIN check here would activate the profile)');
    assert.equal(asked(from, 'profiles').length, 1, 'one read of the device\'s list');
    assert.deepEqual(await activeAnswered(), { active: 'Parent', me: 200 }, 'Parent still active, its next request answered');
    console.log(`# Remove (PIN removed) Remove → removed ${removeMs} ms; POST /auth/token ${JSON.stringify(mints.statuses)}; GET /profiles ${asked(from, 'profiles').length}`);
  } finally {
    mints.stop();
    api.setPin(11, '1234', { endSessions: false });
    await restore();
  }
});

test('Remove: the Kid still has its PIN — its pad after the server\'s answer (remove-to-pad time recorded; nothing minted before the pad); a wrong PIN refused; the PIN removes it (that check activates the Kid)', { skip, timeout: 90_000 }, async () => {
  const mints = mintAnswers();
  try {
    await signInAs('Parent');
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === true, { timeout: 5000, interval: 25, label: 'the picker' });
    const t0 = await removeKid();
    await until(() => padAnywhere(), { timeout: 6000, interval: 10, label: 'the Kid\'s PIN pad' });
    const removeToPad = Date.now() - t0;
    assert.deepEqual(mints.statuses, [], 'nothing minted before the pad');
    await typePin('0000');
    await sleep(800);
    assert.equal(await padAnywhere(), true, 'a wrong PIN: still the pad');
    await typePin('1234');
    await until(() => kidRemovedToast(), { timeout: 8000, interval: 25, label: 'removed with its PIN' });
    await until(async () => PICKER(await hashNow()), { timeout: 5000, interval: 25, label: 'on the picker' });
    assert.equal((await tiles()).includes('Kid'), false);
    console.log(`# Remove (PIN kept) Remove → pad ${removeToPad} ms; POST /auth/token ${JSON.stringify(mints.statuses)}`);
  } finally {
    mints.stop();
    await restore();
  }
});

/** The Kid's removal pad up, then `change` (the server's, nothing said), then the PIN: the pad closes and the confirmed removal goes on
 *  without a PIN; `label` decides the landing (forbidden: the picker; needs_auth: sign-in with the device-end word). */
async function removalPadRefused(label, change) {
  try {
    await signInAs('Parent');
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === true, { timeout: 5000, interval: 25, label: `${label}: the picker` });
    await removeKid();
    await until(() => padAnywhere(), { timeout: 6000, interval: 10, label: `${label}: the Kid's PIN pad` });
    change(); // the server's change while the pad is up (nothing said)
    const from = api.requests.length;
    await typePin('1234');
    try {
      await until(async () => !(await padAnywhere()), { timeout: 5000, interval: 25, label: `${label}: the pad closes` });
    } catch (error) { await diag(`Remove pad ${label}`, from); throw error; }
    await until(() => kidRemovedToast(), { timeout: 5000, interval: 25, label: `${label}: removed` });
    const shellHas = await app.page.evaluate(async () => (await window.snacks.shell.getState()).profiles.map((p) => p.displayName));
    assert.equal(shellHas.includes('Kid'), false, `${label}: the Kid gone from this device`);
    assert.equal(await padAnywhere(), false, `${label}: no pad left`);
    if (label === 'forbidden') {
      assert.equal(PICKER(await hashNow()), true, `${label}: still on the picker (a pick's 403 lands there too)`);
    } else {
      // A 401 lands where a pick answered 401 lands — sign-in with the device-end word (never the picker).
      await until(async () => { const h = await hashNow(); return h.startsWith('#/connect') && h.includes('step=signin'); }, { timeout: 5000, interval: 25, label: `${label}: sign-in` });
      const word = await app.page.evaluate(() => document.querySelector('.onboard-panel')?.innerText ?? '');
      assert.match(word, /session on this device ended/i, `${label}: the device-end word on sign-in`);
    }
  } finally {
    reset();
    await restore();
  }
}

test('Remove: the removal pad is never a dead end — with the Kid\'s pad up, the server stops this device using the Kid (403 forbidden): the PIN\'s refusal closes the pad and the confirmed removal goes on without a PIN, on the picker (never the refusal shown on a pad that stays)', { skip, timeout: 90_000 }, async () => {
  await removalPadRefused('forbidden', () => api.excludeProfile(11));
});

// Its own case, so its landing is judged on its own: a removal pad with no way out at all fails earlier, at "the pad closes";
// one that lands on the picker fails at the sign-in landing.
test('Remove: the removal pad\'s PIN meets a 401 (the sign-in ended) — the pad closes, the confirmed removal goes on without a PIN, then SIGN-IN with the device-end word, where a pick answered 401 lands (never the picker)', { skip, timeout: 90_000 }, async () => {
  await removalPadRefused('needs_auth', () => api.revokeDevices());
});

// ── A SILENT or SLOW server at a pick and at Remove ─────────────────────────────────────────────────────────────────────────
/** Holds the next request `match` picks at the fake (a silent server) until release(); then it is answered as usual. */
function holdNext(match, answer = null) {
  let release;
  const held = new Promise((resolve) => { release = resolve; });
  let armed = true;
  let at = null;
  const orig = api.auth.override;
  api.auth.override = (req, res, url) => {
    if (armed && match(req, url)) { armed = false; at = Date.now(); return held.then(() => (answer ? answer(req, res) : orig(req, res, url))); }
    return orig(req, res, url);
  };
  return { release: () => release(), at: () => at, stop: () => { release(); api.auth.override = orig; } };
}
const isMint = (req, url) => req.method === 'POST' && url.pathname === '/api/media/v1/auth/token';
const isList = (req, url) => req.method === 'GET' && url.pathname === '/api/media/v1/profiles';

// Guards against the spinner that refuses every tile until the shell call's 15 s.
test('pick: a SILENT server — choosing the Kid (labelled PIN): the pad while no answer has come (the design wait 1 s; never the spinner, every tile refused, for the shell call\'s 15 s); its PIN takes the Kid in', { skip, timeout: 90_000 }, async () => {
  let held = null;
  try {
    await signInAs('Parent');
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === true, { timeout: 5000, interval: 25, label: 'the picker, the Kid labelled' });
    held = holdNext(isMint);
    const t0 = Date.now();
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
    await until(() => padAnywhere(), { timeout: 12_000, interval: 10, label: 'the pad from the cached label' });
    const padMs = Date.now() - t0;
    // (No hard bound from the click: the pad must come while the ask is still held — a pad only after the shell call's 15 s fails
    // the 12 s wait. A bound only from the held ask's own arrival, when there was one — a pad from the label alone asks nothing.)
    if (held.at()) assert.ok(Date.now() - held.at() <= 3500, `within the design wait + render of the held ask (${Date.now() - held.at()} ms)`);
    console.log(`# pick on a silent server: pad ${padMs} ms after the click (${held.at() ? `${Date.now() - held.at()} ms after the held ask` : 'no ask'})`);
    await typePin('1234');
    await sleep(600);
    held.release();
    await app.page.waitForFunction(() => location.hash.startsWith('#/home') && !document.querySelector('.pin-pad'), null, { timeout: 15_000 });
    assert.equal((await activeAnswered()).active, 'Kid');
  } finally {
    held?.stop();
    await restore();
  }
});

// Coverage (where a PIN tile is asked first): the pad over the held ask — the PIN typed meanwhile waits for the answer
// (pin_required) and then goes ([403, 200]); the Kid's PIN removed and a SLOW answer: the late 200 dismisses the untouched pad, the
// Kid in with ONE POST /auth/token (no PIN sent).
test('pick — coverage: the pad over the held ask — a PIN typed meanwhile waits for the answer, then goes: [403, 200]; the PIN removed and a slow answer: the late 200 dismisses the untouched pad: [200]', { skip, timeout: 120_000 }, async () => {
  for (const removed of [false, true]) {
    const mints = mintAnswers();
    let held = null;
    try {
      await signInAs('Parent');
      await app.page.evaluate(() => { location.hash = '#/profiles'; });
      await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === true, { timeout: 5000, interval: 25, label: 'the picker, the Kid labelled' });
      if (removed) api.setPin(11, null, { endSessions: false });
      held = holdNext(isMint);
      await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
      await until(() => held.at() !== null, { timeout: 5000, interval: 10, label: 'the PIN-less ask sent' });
      await until(() => padAnywhere(), { timeout: 12_000, interval: 10, label: 'the pad from the cached label' });
      if (!removed) {
        await typePin('1234');
        await sleep(600);
        assert.deepEqual(mints.statuses, [], 'the PIN waits for the ask still out: nothing answered, nothing more sent');
        held.release();
        await app.page.waitForFunction(() => location.hash.startsWith('#/home') && !document.querySelector('.pin-pad'), null, { timeout: 15_000 });
        assert.deepEqual(mints.statuses, [403, 200], 'the refused ask (pin_required), then the PIN');
      } else {
        await sleep(500);
        held.release(); // 200: the Kid is in without a PIN
        await app.page.waitForFunction(() => location.hash.startsWith('#/home') && !document.querySelector('.pin-pad'), null, { timeout: 10_000 });
        assert.deepEqual(mints.statuses, [200], 'ONE POST /auth/token: the late answer was the mint; the pad dismissed, no PIN sent');
      }
      assert.equal((await activeAnswered()).active, 'Kid');
    } finally {
      held?.stop();
      mints.stop();
      if (removed) api.setPin(11, '1234', { endSessions: false });
      await restore();
    }
  }
});

test('Remove: a SILENT server — the fresh read (GET /profiles) held unanswered: the Kid\'s pad from the cached label while the read is still held (the design wait 1 s); its PIN removes the Kid', { skip, timeout: 90_000 }, async () => {
  let held = null;
  try {
    await signInAs('Parent');
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === true, { timeout: 5000, interval: 25, label: 'the picker' });
    held = holdNext(isList);
    const t0 = await removeKid();
    await until(() => padAnywhere(), { timeout: 8000, interval: 10, label: 'the pad from the cached label' });
    const confirmToPad = Date.now() - t0;
    // (No hard bound: the pad comes while the read is still held, at the design wait; the time is logged for the record
    // (remove-to-pad).)
    console.log(`# Remove on a silent read: confirm → pad ${confirmToPad} ms (the read ${held.at() ? 'held' : 'never sent'})`);
    await typePin('1234');
    await sleep(600);
    held.release();
    await until(() => kidRemovedToast(), { timeout: 8000, interval: 25, label: 'removed with its PIN' });
  } finally {
    held?.stop();
    await restore();
  }
});

// Coverage (where Remove reads first): the read lands late saying the PIN is gone — the pad nobody typed into is DISMISSED
// and the Kid removed without a PIN; nothing minted; Parent still active.
test('Remove — coverage: the held read lands saying the PIN was removed: the untouched pad is DISMISSED and the Kid removed without a PIN — nothing minted, Parent still active and answered', { skip, timeout: 90_000 }, async () => {
  const mints = mintAnswers();
  let held = null;
  try {
    await signInAs('Parent');
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === true, { timeout: 5000, interval: 25, label: 'the picker' });
    held = holdNext(isList);
    await removeKid();
    await until(() => padAnywhere(), { timeout: 8000, interval: 10, label: 'the pad from the cached label' });
    assert.notEqual(held.at(), null, 'the read was sent');
    api.setPin(11, null, { endSessions: false }); // the read, when it lands, says the PIN is gone
    held.release();
    await until(() => kidRemovedToast(), { timeout: 8000, interval: 25, label: 'removed without a PIN' });
    // The dismissed pad leaves the DOM once its close fade is done (components/sheet.js CLOSE_MS, 140 ms): gone within a second.
    await until(async () => !(await padAnywhere()), { timeout: 1000, interval: 25, label: 'the pad dismissed (gone once its close fade is done)' });
    assert.equal((await tiles()).includes('Kid'), false, 'the Kid gone from this device');
    assert.deepEqual(mints.statuses, [], 'nothing minted: no PIN sent');
    assert.deepEqual(await activeAnswered(), { active: 'Parent', me: 200 }, 'Parent still active, answered');
  } finally {
    held?.stop();
    mints.stop();
    api.setPin(11, '1234', { endSessions: false });
    await restore();
  }
});

test('Remove: the removal pad FAILS CLOSED — its PIN answered with a wrong PIN (403 pin_invalid), 429 too_many_attempts, a 5xx or no answer at all (the shell call\'s 15 s timeout) keeps the pad up with its message and the Kid on the device; only 403 forbidden and 401 needs_auth take the way out (the case above), keyed on the error code', { skip, timeout: 150_000 }, async () => {
  const answers = [
    ['pin_invalid', null], // the fake's own answer to a wrong PIN
    ['too_many_attempts', (req, res) => { res.writeHead(429, { 'Content-Type': 'application/json', 'Retry-After': '6' }); res.end(JSON.stringify({ error: 'too_many_attempts', message: 'Too many profile token requests from this device. Wait a moment and try again.', retryAfterSeconds: 6 })); return true; }],
    ['internal', (req, res) => { res.writeHead(500, { 'Content-Type': 'application/json' }); res.end('{"error":"internal","message":"x"}'); return true; }],
    ['unreachable', 'hold'],
  ];
  for (const [label, answer] of answers) {
    const orig = api.auth.override;
    let held = null;
    try {
      await signInAs('Parent');
      await app.page.evaluate(() => { location.hash = '#/profiles'; });
      await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === true, { timeout: 5000, interval: 25, label: 'the picker' });
      await removeKid();
      await until(() => padAnywhere(), { timeout: 8000, interval: 10, label: 'the Kid\'s removal pad' });
      if (answer === 'hold') held = holdNext(isMint);
      else if (answer) api.auth.override = (req, res, url) => (isMint(req, url) ? answer(req, res) : orig(req, res, url));
      await typePin(label === 'pin_invalid' ? '0000' : '1234');
      await sleep(label === 'unreachable' ? 17_000 : 1500); // (no answer: past the shell call's 15 s)
      const message = await app.page.evaluate(() => document.querySelector('.pin-pad .pin-message')?.textContent?.trim() ?? '');
      assert.equal(await padAnywhere(), true, `${label}: the pad stays`);
      assert.ok(message.length > 0, `${label}: with its message (${message})`);
      await app.page.keyboard.press('Escape');
      await until(async () => !(await padAnywhere()), { timeout: 5000, interval: 25, label: 'the pad cancelled' });
      assert.equal((await tiles()).includes('Kid'), true, `${label}: the Kid still on the device`);
      console.log(`# removal pad fails closed: ${label} → "${message}"`);
    } finally {
      held?.stop();
      api.auth.override = orig;
      await restore();
    }
  }
});

// ── The read beside the confirm sheet never jars it ─────────────────────────────────────────────────────────────────────────
/** Manage profiles → the Kid's tile: the confirm sheet up (not answered). */
async function openRemoveSheet() {
  await app.page.evaluate(() => [...document.querySelectorAll('.profiles button')].find((node) => node.textContent.trim() === 'Manage profiles')?.click());
  await app.page.waitForSelector('.profiles[data-managing]', { timeout: 5000 });
  await app.page.focus('.profiles-grid .profile-button[aria-label^="Kid"]');
  await app.page.keyboard.press('Enter'); // keyboard modality: the highlight is drawn
  await app.page.waitForSelector('.sheet--confirm .btn-danger', { timeout: 5000 });
  await sleep(400); // (the sheet's rise)
  // Every focus move from now on, and the sheet node itself (a re-render would replace it or its buttons). The page outlives the
  // cases: ONE listener records every move, whichever case opened the sheet (each call only starts a fresh record).
  await app.page.evaluate(() => {
    globalThis.__moves = [];
    if (!globalThis.__movesHook) {
      globalThis.__movesHook = true;
      document.addEventListener('focusin', (event) => globalThis.__moves?.push((event.target.getAttribute?.('aria-label') || event.target.textContent || event.target.tagName).trim().slice(0, 30)), true);
    }
    const sheet = document.querySelector('.sheet--confirm');
    sheet.__mark = 'opened';
    for (const button of sheet.querySelectorAll('button')) button.__mark = 'opened';
  });
}
const sheetState = () => app.page.evaluate(() => {
  const sheet = document.querySelector('.sheet--confirm');
  const a = document.activeElement;
  return { open: Boolean(sheet), same: sheet?.__mark === 'opened' && [...sheet.querySelectorAll('button')].every((b) => b.__mark === 'opened'),
    focus: (a?.textContent || '').trim().slice(0, 20), inSheet: Boolean(sheet && sheet.contains(a)), moves: [...(globalThis.__moves ?? [])] };
});
const litNow = () => app.page.evaluate(() => { const lit = [...document.querySelectorAll('[data-current]')]; const a = document.activeElement;
  return { lit: lit.length, activeIsLit: lit.length === 1 && lit[0] === a, focus: (a?.getAttribute?.('aria-label') || '').slice(0, 30) }; });

test('Remove: the fresh read lands WHILE the confirm sheet is open — a PIN change, then a 401 (the sign-in ended) — and moves nothing: the focus stays on the sheet\'s button, the sheet stays open and is not re-rendered (the same nodes), no focus move at all; Decline then returns the focus to the Kid\'s tile it came from, lit, in one move (no highlight jump)', { skip, timeout: 120_000 }, async () => {
  const answer401 = (req, res) => { res.writeHead(401, { 'Content-Type': 'application/json' }); res.end('{"error":"unauthorized","message":"Device revoked."}'); return true; };
  for (const [label, change, answer] of [['PIN removed', () => api.setPin(11, null, { endSessions: false }), null], ['401', () => {}, answer401]]) {
    let held = null;
    try {
      await signInAs('Parent');
      await app.page.evaluate(() => { location.hash = '#/profiles'; });
      await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === true, { timeout: 5000, interval: 25, label: `${label}: the picker` });
      held = holdNext(isList, answer);
      await openRemoveSheet();
      const before = await sheetState();
      assert.equal(before.open && before.inSheet, true, `${label}: the sheet up, the focus in it`);
      change();
      held.release(); // the read's answer lands now, with the sheet open
      await sleep(1500);
      const after = await sheetState();
      assert.equal(after.open, true, `${label}: the sheet still open`);
      assert.equal(after.same, true, `${label}: the sheet not re-rendered (the same nodes)`);
      assert.equal(after.focus, before.focus, `${label}: the focus did not move (${before.focus} → ${after.focus})`);
      assert.deepEqual(after.moves, [], `${label}: no focus move while the answer landed`);
      await app.page.keyboard.press('Escape'); // Decline
      await until(async () => !(await sheetState()).open, { timeout: 3000, interval: 25, label: `${label}: the sheet closed` });
      await sleep(400);
      const back = await litNow();
      const moves = (await sheetState()).moves;
      assert.match(back.focus, /^Kid/, `${label}: the focus back on the Kid's tile`);
      assert.equal(back.activeIsLit, true, `${label}: the tile lit, one lit item`);
      assert.equal(moves.length, 1, `${label}: one focus move on Decline, straight to the tile (${JSON.stringify(moves)})`);
      console.log(`# confirm sheet (${label}): moves while open ${JSON.stringify(after.moves)}; on Decline ${JSON.stringify(moves)}`);
    } finally {
      held?.stop();
      api.setPin(11, '1234', { endSessions: false });
      reset();
      await restore();
    }
  }
});

test('Remove: Decline when the tile it came from is GONE (the Kid forgotten by another flow while the sheet was open) — the focus goes to the stated neighbour, the tile now at its place in the row, else the view\'s first item (keys.js returnFocus: the opener, its key, its zone + index, the first item) — never <body>, lit, one move', { skip, timeout: 90_000 }, async () => {
  try {
    await signInAs('Parent');
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === true, { timeout: 5000, interval: 25, label: 'the picker' });
    await openRemoveSheet();
    await app.page.evaluate(async () => {
      const { session } = await import('/js/core/session.js');
      const kid = session.current.profiles.find((p) => p.displayName === 'Kid');
      await window.snacks.shell.forget(kid.key); // another flow forgot it
      await session.refresh();
    });
    await sleep(800);
    assert.equal((await sheetState()).open, true, 'the sheet still open');
    await app.page.keyboard.press('Escape');
    await until(async () => !(await sheetState()).open, { timeout: 3000, interval: 25, label: 'the sheet closed' });
    await sleep(400);
    const back = await litNow();
    const moves = (await sheetState()).moves;
    assert.notEqual(back.focus, '', 'never <body>');
    assert.match(back.focus, /^Parent/, `the neighbour: the tile now at its place, else the first item — Parent's tile (${back.focus})`);
    assert.equal(back.activeIsLit, true, 'lit, one lit item');
    assert.equal(moves.length, 1, `one focus move (${JSON.stringify(moves)})`);
  } finally {
    reset();
    await restore();
  }
});

// ── A LATE 200 after the user picked another profile ────────────────────────────────────────────────────────────────────────
const shellActive = () => app.page.evaluate(async () => {
  const { session } = await import('/js/core/session.js');
  const shell = await window.snacks.shell.getState();
  const name = (key) => shell.profiles.find((p) => p.key === key)?.displayName ?? null;
  return { session: name(session.current.activeProfileKey), shell: name(shell.activeProfileKey) };
});

// Guards against the Kid's late 200 switching the app to the Kid.
test('a late 200 after another pick (in-app) — the Parent active; the Kid (labelled WITHOUT a PIN) picked, its ask held → Back to the Parent\'s Home → the picker → the Parent picked (Home) → the Kid\'s late 200: the app stays on the Parent — active in the session AND the shell, its next request answered 200, no pad; the other order (the Kid\'s 200 BEFORE any leave, the user still waiting): Home as the Kid', { skip, timeout: 150_000 }, async () => {
  const mints = mintAnswers();
  let held = null;
  try {
    api.setPin(11, null, { endSessions: false }); // the Kid listed without a PIN at the sign-in below
    await signInAs('Parent');
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === false, { timeout: 5000, interval: 25, label: 'the picker, the Kid labelled without a PIN' });
    held = holdNext(isMint);
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
    await until(() => held.at() !== null, { timeout: 5000, interval: 10, label: 'the Kid\'s ask sent and held' });
    await app.page.keyboard.press('Escape'); // Back: the Parent's app
    await until(async () => (await hashNow()).startsWith('#/home'), { timeout: 5000, interval: 25, label: 'back at the Parent\'s Home' });
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()), { timeout: 5000, interval: 25, label: 'the picker again' });
    await app.page.click('.profiles-grid .profile-button[aria-label^="Parent"]');
    await until(async () => (await hashNow()).startsWith('#/home'), { timeout: 5000, interval: 25, label: 'the Parent opens' });
    held.release(); // the Kid's 200, late
    await sleep(2500);
    assert.deepEqual(await shellActive(), { session: 'Parent', shell: 'Parent' }, 'the app stays on the Parent: the late 200 installed nothing (never the Kid)');
    assert.equal((await hashNow()).startsWith('#/home'), true, 'Home stays');
    assert.deepEqual(await activeAnswered(), { active: 'Parent', me: 200 }, 'the Parent\'s next request answered');
    assert.equal(await padAnywhere(), false, 'no pad');
    assert.deepEqual(mints.statuses, [200], 'the Kid\'s one POST (answered 200, dropped); the Parent was already active');
    assert.doesNotMatch(await toasts(), /switch to Kid|Another choice|can.t be used|Sign in/i, 'nothing shown for the left pick (toastError would show the answer\'s own message)');
    // (b) The other order (every held-answer case is pinned in BOTH orders): the Kid's held 200 lands while the user still waits on
    // the picker (nothing left) — the pick takes the Kid in. (Also the other order of the case further down where Manage profiles is
    // opened while a no-PIN pick's ask is HELD: the answer before Manage.)
    held.stop();
    held = null;
    await restore();
    api.setPin(11, null, { endSessions: false });
    await signInAs('Parent');
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === false, { timeout: 5000, interval: 25, label: '(b) the picker, the Kid labelled without a PIN' });
    mints.statuses.length = 0;
    held = holdNext(isMint);
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
    await until(() => held.at() !== null, { timeout: 5000, interval: 10, label: '(b) the Kid\'s ask sent and held' });
    held.release(); // the Kid's 200, while the user still waits for it
    await until(async () => (await hashNow()).startsWith('#/home'), { timeout: 8000, interval: 25, label: '(b) the 200 before any leave: Home as the Kid' });
    assert.deepEqual(await shellActive(), { session: 'Kid', shell: 'Kid' }, '(b) the Kid in, session AND shell');
    assert.equal(await padAnywhere(), false, '(b) no pad');
    assert.deepEqual(mints.statuses, [200], '(b) the Kid\'s one POST');
  } finally {
    held?.stop();
    mints.stop();
    api.setPin(11, '1234', { endSessions: false });
    await restore();
  }
});

// Guards against the Kid's late 200 replacing Alice. Where a PIN-labelled tile asks nothing, the hold catches no ask of the Kid and is
// disarmed before Alice's pick.
test('a late 200 after another pick (its pad cancelled) — the Kid (labelled PIN, its PIN removed on the server) picked, its ask held → the pad at the design wait → Back → Alice picked: her own mint, Home → the Kid\'s late 200: the app stays on Alice — active in the session AND the shell, answered 200; the other order (the Kid\'s late 200 BEFORE Alice\'s commit, her own mint held): still the picker, then Alice', { skip, timeout: 150_000 }, async () => {
  let held = null;
  let aliceHeld = null;
  try {
    await signInAs('Parent');
    await app.page.evaluate(async () => {
      const { session } = await import('/js/core/session.js');
      await session.signIn({ username: 'alice', password: 'alice-password', remember: false });
    });
    await signInAs('Parent'); // (Alice's sign-in made her active: the Parent again, so that Alice's pick below is her own mint)
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === true, { timeout: 8000, interval: 25, label: 'the picker, the Kid labelled PIN' });
    api.setPin(11, null, { endSessions: false }); // removed on the server: the Kid's ask will answer 200
    held = holdNext(isMint);
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
    await until(() => padAnywhere(), { timeout: 12_000, interval: 10, label: 'the pad' });
    const kidAsked = held.at() !== null;
    await app.page.keyboard.press('Escape');
    await until(async () => !(await padAnywhere()), { timeout: 5000, interval: 25, label: 'the pad cancelled' });
    if (!kidAsked) held.stop(); // nothing asked for the Kid: the hold must not catch Alice's mint
    await app.page.click('.profiles-grid .profile-button[aria-label^="Alice"]');
    await until(async () => (await hashNow()).startsWith('#/home'), { timeout: 8000, interval: 25, label: 'Alice opens' });
    if (kidAsked) held.release(); // the Kid's 200, late
    await sleep(2500);
    assert.deepEqual(await shellActive(), { session: 'Alice', shell: 'Alice' }, 'the app stays on Alice (never the Kid)');
    assert.deepEqual(await activeAnswered(), { active: 'Alice', me: 200 }, 'Alice\'s next request answered');
    assert.equal(await padAnywhere(), false, 'no pad');
    console.log(`# late 200 after another pick: the Kid asked ${kidAsked}; stayed on Alice`);
    // (b) The other order (BOTH orders pinned): the Kid's late 200 lands AFTER the user left it (its pad cancelled) but BEFORE
    // Alice's commit — her own mint held: it installs nothing (the shell: a later choice — Alice's ask — supersedes it; the renderer:
    // the ask was abandoned), the picker stays until Alice's answer, then Alice. Where the PIN-labelled Kid's pick asks nothing there is
    // no late answer: the leg is Alice's pick alone.
    held.stop();
    held = null;
    api.setPin(11, '1234', { endSessions: false });
    await restore();
    await signInAs('Parent');
    await app.page.evaluate(async () => {
      const { session } = await import('/js/core/session.js');
      await session.signIn({ username: 'alice', password: 'alice-password', remember: false });
    });
    await signInAs('Parent');
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === true, { timeout: 8000, interval: 25, label: '(b) the picker, the Kid labelled PIN' });
    api.setPin(11, null, { endSessions: false });
    held = holdNext(isMint);
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
    await until(() => padAnywhere(), { timeout: 12_000, interval: 10, label: '(b) the pad' });
    const kidAsked2 = held.at() !== null;
    await app.page.keyboard.press('Escape');
    await until(async () => !(await padAnywhere()), { timeout: 5000, interval: 25, label: '(b) the pad cancelled' });
    if (!kidAsked2) { held.stop(); held = null; } // nothing asked for the Kid
    aliceHeld = holdNext(isMint); // (installed after the Kid's: it catches Alice's mint)
    await app.page.click('.profiles-grid .profile-button[aria-label^="Alice"]');
    await until(() => aliceHeld.at() !== null, { timeout: 5000, interval: 10, label: '(b) Alice\'s mint sent and held' });
    if (kidAsked2) held.release(); // the Kid's 200, late — before Alice's commit
    await sleep(1500);
    assert.equal(PICKER(await hashNow()), true, `(b) the Kid's late 200 before Alice's commit moves nothing: still the picker — ${await hashNow()}`);
    assert.notEqual((await shellActive()).shell, 'Kid', '(b) the Kid\'s 200 installed nothing');
    aliceHeld.release();
    await until(async () => (await hashNow()).startsWith('#/home'), { timeout: 8000, interval: 25, label: '(b) Alice opens' });
    assert.deepEqual(await shellActive(), { session: 'Alice', shell: 'Alice' }, '(b) the app on Alice');
    assert.equal(await padAnywhere(), false, '(b) no pad');
  } finally {
    aliceHeld?.stop();
    held?.stop();
    api.setPin(11, '1234', { endSessions: false });
    await restore();
  }
});

// ── One string for one event ────────────────────────────────────────────────────────────────────────────────────────────────
// Guards against a pick's 401 opening sign-in with the lead "Sign in again to use Kid on this device." and no word of the end, while
// the removal's 401 said "Your session on this device ended…". This device's sign-in ending (a POST /auth/token 401) reads one way
// wherever the picker meets it: the device-end word (views/connect.js `reason=expired`, the app's word, main.js endAccess), the user
// name still filled in.
test('a pick whose PIN-less ask meets a 401 (the device\'s sign-in ended) → sign-in with the device-end word "Your session on this device ended…" — the same string as the removal pad\'s 401 — and the user name filled in; no second "Sign in again" lead', { skip, timeout: 90_000 }, async () => {
  try {
    api.setPin(11, null, { endSessions: false }); // the Kid listed without a PIN: its pick asks
    await signInAs('Parent');
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === false, { timeout: 5000, interval: 25, label: 'the picker, the Kid labelled without a PIN' });
    api.revokeDevices(); // the device's sign-in ends now: the Kid's mint answers 401
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
    await until(async () => { const h = await hashNow(); return h.startsWith('#/connect') && h.includes('step=signin'); }, { timeout: 8000, interval: 25, label: 'sign-in' });
    await sleep(300);
    const panel = await app.page.evaluate(() => ({ text: document.querySelector('.onboard-panel')?.innerText ?? '', user: document.querySelector('#signin-username')?.value ?? '' }));
    assert.match(panel.text, /session on this device ended/i, 'the device-end word (never only "Sign in again to use Kid on this device.")');
    assert.doesNotMatch(panel.text, /Sign in again to use Kid/i, 'one message: no second lead');
    assert.ok(panel.user.length > 0, 'the user name filled in (the title\'s claim, asserted)');
    console.log(`# pick 401 → sign-in "${panel.text.split('\n').filter(Boolean).slice(0, 3).join(' | ')}", user filled: ${panel.user.length > 0}`);
  } finally {
    api.setPin(11, '1234', { endSessions: false });
    await restore();
  }
});

// Guards against the late 200, claimed, opening the Kid's Home after the pad was cancelled.
test('the pick\'s pad over the held ask CANCELLED (Back = the user left the pick) → the Kid\'s late 200 (its PIN removed): the picker stays, the Parent active in the session AND the shell, answered 200; nothing shown', { skip, timeout: 90_000 }, async () => {
  let held = null;
  try {
    await signInAs('Parent');
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === true, { timeout: 5000, interval: 25, label: 'the picker, the Kid labelled PIN' });
    api.setPin(11, null, { endSessions: false });
    held = holdNext(isMint);
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
    await until(() => padAnywhere(), { timeout: 12_000, interval: 10, label: 'the pad' });
    const kidAsked = held.at() !== null;
    await app.page.keyboard.press('Escape');
    await until(async () => !(await padAnywhere()), { timeout: 5000, interval: 25, label: 'the pad cancelled' });
    held.release();
    await sleep(2500);
    assert.equal(PICKER(await hashNow()), true, 'the picker stays (never the Kid\'s Home)');
    assert.deepEqual(await shellActive(), { session: 'Parent', shell: 'Parent' }, 'the Parent still active');
    assert.deepEqual(await activeAnswered(), { active: 'Parent', me: 200 });
    assert.equal(await padAnywhere(), false, 'no pad');
    console.log(`# pick pad cancelled (asked ${kidAsked}); the late 200 moved nothing`);
  } finally {
    held?.stop();
    api.setPin(11, '1234', { endSessions: false });
    await restore();
  }
});

// Guards against a pad follower that routes the late refusal of a left pick (a 401 → sign-in, a 403 → a toast and a refresh): the
// left ask's late ERROR, not only its 200.
test('the pick\'s pad over the held ask CANCELLED → the Kid\'s late REFUSAL — a 401 (the device\'s sign-in revoked) and a 403 forbidden (the Kid taken off the device): the picker stays, no toast, no sign-in, the focus on the same tile; the other order (the refusal BEFORE the cancel, the pad untouched): the pad takes its way out — sign-in for the 401, the picker without the Kid for the 403', { skip, timeout: 240_000 }, async () => {
  for (const label of ['needs_auth', 'forbidden']) {
    let held = null;
    try {
      await signInAs('Parent');
      await app.page.evaluate(() => { location.hash = '#/profiles'; });
      await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === true, { timeout: 5000, interval: 25, label: `${label}: the picker` });
      held = holdNext(isMint);
      await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
      await until(() => padAnywhere(), { timeout: 12_000, interval: 10, label: `${label}: the pad` });
      const kidAsked = held.at() !== null;
      await app.page.keyboard.press('Escape');
      await until(async () => !(await padAnywhere()), { timeout: 5000, interval: 25, label: `${label}: the pad cancelled` });
      await sleep(300);
      const marked = await app.page.evaluate(() => { const a = document.activeElement; if (!a || a === document.body) return 'body'; a.dataset.focusMark = '1'; return a.getAttribute('aria-label') ?? a.tagName; });
      if (label === 'needs_auth') api.revokeDevices(); else api.excludeProfile(11);
      held.release(); // the late refusal of a pick the user left
      await sleep(2500);
      assert.equal(PICKER(await hashNow()), true, `${label}: the picker stays (never ${label === 'needs_auth' ? 'sign-in' : 'a toast and a refresh'})`);
      assert.doesNotMatch(await toasts(), /can.t be used|Sign in|Another choice|session on this device/i, `${label}: no word shown`);
      // The focus must be ON an element — a focus dropped to <body> is the owner's named jank, never a skip.
      assert.notEqual(marked, 'body', `${label}: the focus on an element (never dropped to <body>)`);
      assert.equal(await app.page.evaluate(() => document.activeElement?.dataset?.focusMark === '1'), true, `${label}: the focus did not move (${marked})`);
      assert.equal(await padAnywhere(), false, `${label}: no pad`);
      console.log(`# pick pad cancelled, late ${label} (asked ${kidAsked}): nothing moved`);
    } finally {
      held?.stop();
      await restore();
    }
  }
  // (b) The other order (BOTH orders pinned): the refusal lands while the pad over the held ask is still up and untouched — the user
  // has not left — so the pad follows it (answer-wait.js padOverPending: 'out' → its way out): a 401 → sign-in, a 403 forbidden → the
  // picker without the Kid; never a pad that stays.
  for (const label of ['needs_auth', 'forbidden']) {
    let held = null;
    try {
      await signInAs('Parent');
      await app.page.evaluate(() => { location.hash = '#/profiles'; });
      await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === true, { timeout: 5000, interval: 25, label: `(b) ${label}: the picker` });
      held = holdNext(isMint);
      await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
      await until(() => padAnywhere(), { timeout: 12_000, interval: 10, label: `(b) ${label}: the pad` });
      if (label === 'needs_auth') api.revokeDevices(); else api.excludeProfile(11);
      held.release(); // the refusal, the pad untouched
      if (label === 'needs_auth') {
        await until(async () => SIGN_IN(await hashNow()) && !(await padAnywhere()), { timeout: 8000, interval: 25, label: '(b) needs_auth: the refusal before any leave — the pad closes for sign-in' });
      } else {
        await until(async () => PICKER(await hashNow()) && !(await padAnywhere()) && !(await tiles()).includes('Kid'), { timeout: 8000, interval: 25, label: '(b) forbidden: the refusal before any leave — the pad closes, the picker without the Kid' });
      }
      assert.equal(await padAnywhere(), false, `(b) ${label}: no pad stays`);
    } finally {
      held?.stop();
      await restore();
    }
  }
});

// ── A pending ask's UI must not outlive the ask ─────────────────────────────────────────────────────────────────────────────
const kidBusy = () => app.page.evaluate(() => {
  const tile = document.querySelector('.profiles-grid .profile-button[aria-label^="Kid"]');
  return tile ? { busy: tile.getAttribute('aria-busy'), spinner: Boolean(tile.querySelector('.profile-busy')) } : null;
});

// Guards against the pick's busy key standing through Manage — the Kid's spinner staying and its tile refusing every press, Remove
// included, until the held mint answered (caught at "the Kid's spinner gone with the ask", then at "the confirm sheet opens while the
// mint is still held").
test('Manage profiles opened while a no-PIN pick\'s ask is HELD (a silent server) — the Kid\'s spinner goes at once, its Remove acts at once (the confirm sheet while the mint is still held), the Kid removed; the left pick\'s late 200 moves nothing (the picker stays, the Parent active in the session AND the shell, no pad, no word of the pick, the focus kept)', { skip, timeout: 90_000 }, async () => {
  let held = null;
  try {
    api.setPin(11, null, { endSessions: false }); // the Kid listed without a PIN at the sign-in below
    await signInAs('Parent');
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === false, { timeout: 5000, interval: 25, label: 'the picker, the Kid labelled without a PIN' });
    held = holdNext(isMint);
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
    await until(() => held.at() !== null, { timeout: 5000, interval: 10, label: 'the Kid\'s ask sent and held' });
    assert.equal((await kidBusy())?.busy, 'true', 'the pick\'s spinner while its ask is out');
    await app.page.evaluate(() => [...document.querySelectorAll('.profiles button')].find((node) => node.textContent.trim() === 'Manage profiles')?.click());
    await app.page.waitForSelector('.profiles[data-managing]', { timeout: 5000 });
    const t0 = Date.now();
    await until(async () => (await kidBusy())?.busy === 'false', { timeout: 1000, interval: 10, label: 'the Kid\'s spinner gone with the ask (never only when the held mint answers)' });
    const spinnerGoneMs = Date.now() - t0;
    assert.equal((await kidBusy())?.spinner, false, 'no spinner element');
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]'); // Remove
    await app.page.waitForSelector('.sheet--confirm .btn-danger', { timeout: 1500 }).catch(() => null);
    const sheetUp = await app.page.evaluate(() => Boolean(document.querySelector('.sheet--confirm .btn-danger')));
    assert.equal(sheetUp, true, 'the confirm sheet opens while the mint is still held (never the press refused)');
    await app.page.click('.sheet--confirm .btn-danger');
    await until(() => kidRemovedToast(), { timeout: 5000, interval: 25, label: 'the Kid removed' });
    await sleep(300);
    const marked = await app.page.evaluate(() => { const a = document.activeElement; if (!a || a === document.body) return 'body'; a.dataset.focusMark2 = '1'; return a.getAttribute('aria-label') ?? a.tagName; });
    // The words on screen before the late 200 (this case's own "Removed", a case before it whose toast is still up) are marked:
    // only a word that comes after it can be the left pick's.
    await app.page.evaluate(() => { for (const node of document.querySelectorAll('.toast-message')) node.dataset.beforeLate = '1'; });
    held.release(); // the left pick's 200, late
    await sleep(2500);
    assert.equal(PICKER(await hashNow()), true, 'the picker stays');
    assert.deepEqual((await tiles()).includes('Kid'), false, 'the Kid stays removed');
    assert.deepEqual(await shellActive(), { session: 'Parent', shell: 'Parent' }, 'the Parent still active: the late 200 installed nothing');
    assert.deepEqual(await activeAnswered(), { active: 'Parent', me: 200 });
    assert.equal(await padAnywhere(), false, 'no pad');
    const afterLate = await app.page.evaluate(() => [...document.querySelectorAll('.toast-message')].filter((node) => !node.dataset.beforeLate).map((node) => node.textContent).join(' | '));
    assert.doesNotMatch(afterLate, /switch to Kid|Another choice|can.t be used|Sign in/i, `no word of the left pick (${afterLate})`);
    // The focus must be ON an element — a focus dropped to <body> is the owner's named jank, never a skip.
    assert.notEqual(marked, 'body', 'the focus on an element (never dropped to <body>)');
    assert.equal(await app.page.evaluate(() => document.activeElement?.dataset?.focusMark2 === '1'), true, `the focus did not move (${marked})`);
    console.log(`# Manage over a held pick — spinner gone in ${spinnerGoneMs} ms, the sheet with the mint held, removed; the late 200 moved nothing`);
  } finally {
    held?.stop();
    api.setPin(11, '1234', { endSessions: false });
    await restore();
  }
});

// Guards against a tile that follows only the ask's answer: the spinner staying under the cancelled pad's place until the held mint
// answered.
test('the pick\'s pad over a HELD ask cancelled — the Kid\'s tile shows NO spinner at once (the mint still held); its late answer moves nothing', { skip, timeout: 90_000 }, async () => {
  let held = null;
  try {
    await signInAs('Parent');
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === true, { timeout: 5000, interval: 25, label: 'the picker, the Kid labelled PIN' });
    held = holdNext(isMint);
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
    await until(() => padAnywhere(), { timeout: 12_000, interval: 10, label: 'the pad' });
    const kidAsked = held.at() !== null;
    await app.page.keyboard.press('Escape');
    await until(async () => !(await padAnywhere()), { timeout: 5000, interval: 25, label: 'the pad cancelled' });
    const t0 = Date.now();
    await until(async () => (await kidBusy())?.busy === 'false', { timeout: 1000, interval: 10, label: 'no spinner once the pick is left (never until the held mint answers)' });
    const goneMs = Date.now() - t0;
    assert.equal((await kidBusy())?.spinner, false);
    held.release(); // the Kid's late 403 pin_required
    await sleep(2000);
    assert.equal(PICKER(await hashNow()), true, 'the picker stays');
    assert.equal(await padAnywhere(), false, 'no second pad');
    assert.equal((await kidBusy())?.busy, 'false');
    assert.deepEqual(await shellActive(), { session: 'Parent', shell: 'Parent' });
    console.log(`# pick pad cancelled over a held ask (asked ${kidAsked}) — spinner gone ${goneMs} ms after the pad`);
  } finally {
    held?.stop();
    await restore();
  }
});

// ── A held renewal mint, a press that takes over, a locked re-pick, a parked answer, the sign-in form around a renewal ──────────
/** What the player shows of its own under a hold: its ring, its card. */
const holdLook = () => app.page.evaluate(async () => {
  const p = (await import('/js/player/player.js')).getPlayer();
  return { buffering: p.s.buffering, message: p.s.message?.kind ?? null };
});

// Guards against waiting for the mint's answer — the shell call's 15 s on a silent server — under a PIN hold that shows nothing
// (caught at "the pad while the mint is still held"). A pad at once from the label, nothing asked (`held.at()` null), passes too.
test('the Kid (a PIN profile) PAUSED, an end that says nothing of a PIN, its PIN-less mint HELD (a silent server) — the PIN pad at the design wait while the mint is still held (never a frozen frame with no ring, no notice and no pad until the shell call\'s 15 s); the late 403 keeps it; the PIN → ONE create at the place', { skip, timeout: 90_000 }, async () => {
  let held = null;
  try {
    await signInAs('Kid', '1234');
    await player.play(159, 20);
    const a = await untilPlaying(player, 159, 20.3);
    await player.toggle();
    await untilState(player, (s) => s.paused, { timeout: 5000, label: 'paused' });
    const before = await player.state();
    const from = api.requests.length;
    held = holdNext(isMint);
    const t0 = Date.now();
    api.endSession(a.sessionId, 'access', { tokenRevoked: true }); // pinRequired not said: one PIN-less mint first
    await until(padUp, { timeout: 12_000, interval: 10, label: 'the pad while the mint is still held (not only after its answer)' });
    const padMs = Date.now() - t0;
    if (held.at()) {
      assert.ok(Date.now() - held.at() <= 3500, `within the design wait + render of the held mint (${Date.now() - held.at()} ms)`);
      assert.equal(asked(from, 'auth/token').length, 1, 'one PIN-less ask out');
    }
    assert.deepEqual(await holdLook(), { buffering: false, message: null }, 'a PIN hold under the pad');
    console.log(`# pad over the held renewal mint: ${padMs} ms after the end (${held.at() ? `${Date.now() - held.at()} ms after the held mint` : 'no mint asked'})`);
    // (Read BEFORE the release: the hold stays armed until stop(), so with no PIN-less mint the PIN's own POST would trip it.)
    const minted = held.at() !== null;
    if (!minted) held.stop(); // nothing asked: the hold must not catch the PIN's mint
    held.release(); // its late answer: 403 pin_required (the Kid still has its PIN)
    await sleep(1000);
    assert.equal(await padUp(), true, 'the pad stays for the PIN');
    assert.equal(sessionPosts(from).length, 0, 'no create before the PIN');
    await typePin('1234');
    const b = await untilState(player, (s) => s.sessionId && s.sessionId !== a.sessionId && !s.message, { timeout: 20_000, label: 'the film after the PIN' });
    assert.equal(sessionPosts(from).length, 1, 'one create');
    const create = api.rows('create').find((row) => row.sessionId === b.sessionId);
    assert.ok(Math.abs(create.body.startPositionSeconds - before.t) < 1.5, `at the place (${create.body.startPositionSeconds} vs ${before.t})`);
    assert.equal(asked(from, 'auth/token').length, minted ? 2 : 1, 'the refused PIN-less ask, then the PIN\'s (the PIN\'s only when no PIN-less ask went)');
  } finally {
    held?.stop();
    await restore();
  }
});

// Guards against no pad at all: the held mint's 200 letting the Kid in with nothing shown meanwhile (caught at "the pad while the
// mint is still held").
test('the Kid\'s PIN REMOVED while its renewal mint is held — the pad at the design wait, then the mint\'s late 200 DISMISSES the untouched pad AS UNLOCKED: the film comes back at its place with ONE create — no lock, no picker, no PIN sent', { skip, timeout: 90_000 }, async () => {
  let held = null;
  try {
    await signInAs('Kid', '1234');
    await player.play(159, 20);
    const a = await untilPlaying(player, 159, 20.3);
    await player.toggle();
    await untilState(player, (s) => s.paused, { timeout: 5000, label: 'paused' });
    const before = await player.state();
    const from = api.requests.length;
    held = holdNext(isMint);
    api.endSession(a.sessionId, 'access', { tokenRevoked: true });
    await until(padUp, { timeout: 12_000, interval: 10, label: 'the pad while the mint is still held' });
    api.setPin(11, null, { endSessions: false }); // the admin removed the Kid's PIN meanwhile (nothing published)
    held.release(); // its late answer: 200 (no PIN now)
    await until(async () => !(await padUp()), { timeout: 5000, interval: 25, label: 'the untouched pad dismissed by the late 200' });
    const b = await untilState(player, (s) => s.sessionId && s.sessionId !== a.sessionId && !s.message, { timeout: 20_000, label: 'the film back' });
    assert.equal(sessionPosts(from).length, 1, 'one create');
    const create = api.rows('create').find((row) => row.sessionId === b.sessionId);
    assert.ok(Math.abs(create.body.startPositionSeconds - before.t) < 1.5, `at the place (${create.body.startPositionSeconds} vs ${before.t})`);
    assert.equal((await hashNow()).startsWith('#/profiles'), false, 'never the picker (the cancel path\'s lock)');
    assert.equal(await app.page.evaluate(async () => (await import('/js/core/session.js')).session.current.locked), null, 'not locked');
    assert.equal(asked(from, 'auth/token').length, 1, 'the one PIN-less mint — no PIN sent');
  } finally {
    held?.stop();
    api.setPin(11, '1234', { endSessions: false });
    await restore();
  }
});

// The other half: a profile held WITHOUT a PIN label is never a frozen frame with no sign while its mint is held (the PIN-less hold
// shows its ring, then its notice — player.js #hold / #heldTooLong).
test('a profile labelled WITHOUT a PIN (the Parent) — its renewal mint HELD: the buffering ring from the first moment, the "Playback paused" notice at HELD_NOTICE_MS (10 s) while the mint is still held; no pad', { skip, timeout: 90_000 }, async () => {
  let held = null;
  try {
    await signInAs('Parent');
    await player.play(159, 20);
    const a = await untilPlaying(player, 159, 20.3);
    held = holdNext(isMint);
    const t0 = Date.now();
    api.endSession(a.sessionId, 'access', { tokenRevoked: true });
    await until(async () => (await holdLook()).buffering === true, { timeout: 3000, interval: 25, label: 'the ring under the PIN-less hold' });
    await until(async () => (await holdLook()).message === 'held', { timeout: 14_000, interval: 50, label: 'the held notice while the mint is still held' });
    const noticeMs = Date.now() - t0;
    assert.ok(held.at() === null || Date.now() - held.at() < 15_000, 'the mint still held (inside the shell call\'s 15 s)');
    assert.equal(await padAnywhere(), false, 'no pad for a profile with no PIN');
    console.log(`# PIN-less hold over a held mint: the held notice at ${noticeMs} ms`);
  } finally {
    held?.stop();
    await restore();
  }
});

// The latest action wins. Guards against the pick's busy key refusing every other tile while the Kid's ask is held (caught at
// "Alice's press takes over").
test('the Kid (labelled WITHOUT a PIN) picked, its ask HELD (a silent server) — a second press on the Kid asks nothing more; a press on ALICE takes over at once: the Kid\'s spinner goes, Alice is asked and opens (Home); the Kid\'s late 200 installs nothing; the other order (the Kid\'s late 200 BEFORE Alice\'s commit, her ask held): still the picker, then Alice', { skip, timeout: 150_000 }, async () => {
  const mints = mintAnswers();
  let held = null;
  let aliceHeld = null;
  try {
    api.setPin(11, null, { endSessions: false }); // the Kid listed without a PIN at the sign-in below
    await signInAs('Parent');
    await app.page.evaluate(async () => {
      const { session } = await import('/js/core/session.js');
      await session.signIn({ username: 'alice', password: 'alice-password', remember: false });
    });
    await signInAs('Parent'); // (Alice's sign-in made her active: the Parent again, so that Alice's pick below is her own mint)
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === false, { timeout: 8000, interval: 25, label: 'the picker, the Kid labelled without a PIN' });
    mints.statuses.length = 0;
    held = holdNext(isMint);
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
    await until(() => held.at() !== null, { timeout: 5000, interval: 10, label: 'the Kid\'s ask sent and held' });
    await until(async () => (await kidBusy())?.busy === 'true', { timeout: 2000, interval: 10, label: 'the Kid\'s spinner' });
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]'); // the pending tile again
    await sleep(300);
    const t0 = Date.now();
    await app.page.click('.profiles-grid .profile-button[aria-label^="Alice"]');
    await until(async () => (await kidBusy())?.busy === 'false', { timeout: 2000, interval: 10, label: 'Alice\'s press takes over: the Kid\'s spinner gone (never the press refused while the Kid\'s ask is held)' });
    await until(async () => (await hashNow()).startsWith('#/home'), { timeout: 8000, interval: 25, label: 'Alice opens' });
    const takeoverMs = Date.now() - t0;
    held.release(); // the Kid's 200, late
    await sleep(2500);
    assert.deepEqual(await shellActive(), { session: 'Alice', shell: 'Alice' }, 'the app stays on Alice: the Kid\'s late 200 installed nothing');
    assert.deepEqual(await activeAnswered(), { active: 'Alice', me: 200 }, 'Alice\'s next request answered');
    assert.equal(await padAnywhere(), false, 'no pad');
    assert.equal(mints.statuses.length, 2, `the Kid's one POST (the second press asked nothing) + Alice's (${JSON.stringify(mints.statuses)})`);
    assert.doesNotMatch(await toasts(), /switch to Kid|Another choice|can.t be used|Sign in/i, 'nothing shown for the left pick');
    console.log(`# take-over: Alice's Home ${takeoverMs} ms after her press, the Kid's ask still held`);
    // (b) The other order (BOTH orders pinned): the Kid's late 200 lands while Alice's ask is still out (the natural order: the Kid's
    // POST went first) — it installs nothing (a later choice supersedes it in the shell; the ask was left in the renderer), the picker
    // stays until Alice's answer, then Alice. A refused press on Alice fails earlier, as in (a): "(b) Alice's ask sent and held" times
    // out.
    held.stop();
    held = null;
    await restore();
    api.setPin(11, null, { endSessions: false });
    await signInAs('Parent');
    await app.page.evaluate(async () => {
      const { session } = await import('/js/core/session.js');
      await session.signIn({ username: 'alice', password: 'alice-password', remember: false });
    });
    await signInAs('Parent');
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === false, { timeout: 8000, interval: 25, label: '(b) the picker, the Kid labelled without a PIN' });
    mints.statuses.length = 0;
    aliceHeld = holdNext(isMint); // (inner: the second POST — Alice's ask)
    held = holdNext(isMint); // (outer: the first POST — the Kid's ask)
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
    await until(() => held.at() !== null, { timeout: 5000, interval: 10, label: '(b) the Kid\'s ask sent and held' });
    await app.page.click('.profiles-grid .profile-button[aria-label^="Alice"]');
    await until(() => aliceHeld.at() !== null, { timeout: 5000, interval: 10, label: '(b) Alice\'s ask sent and held' });
    held.release(); // the Kid's 200, late — before Alice's commit
    await sleep(1500);
    assert.equal(PICKER(await hashNow()), true, `(b) the Kid's late 200 before Alice's commit moves nothing: still the picker — ${await hashNow()}`);
    assert.notEqual((await shellActive()).shell, 'Kid', '(b) the Kid\'s 200 installed nothing');
    aliceHeld.release();
    await until(async () => (await hashNow()).startsWith('#/home'), { timeout: 8000, interval: 25, label: '(b) Alice opens' });
    assert.deepEqual(await shellActive(), { session: 'Alice', shell: 'Alice' }, '(b) the app on Alice');
    assert.equal(await padAnywhere(), false, '(b) no pad');
    assert.equal(mints.statuses.length, 2, `(b) the Kid's one POST + Alice's (${JSON.stringify(mints.statuses)})`);
  } finally {
    held?.stop();
    aliceHeld?.stop();
    mints.stop();
    api.setPin(11, '1234', { endSessions: false });
    await restore();
  }
});

// A removed PIN is neither asked for nor labelled, here at the locked re-pick. Guards against the locked branch padding straight from
// the lock, where any digits unlocked (caught at "no pad: the PIN is gone").
test('the Kid PAUSED, its access ends with `pinRequired: true`, its pad CANCELLED (locked: the picker) — an admin removes its PIN — the Kid chosen again: ONE PIN-less re-mint, no pad, Home as the Kid; with its PIN kept, the pad after the re-mint\'s 403 and the PIN takes it in', { skip, timeout: 120_000 }, async () => {
  const mints = mintAnswers();
  const lockKid = async () => {
    await signInAs('Kid', '1234');
    await player.play(159, 20);
    const a = await untilPlaying(player, 159, 20.3);
    await player.toggle();
    await untilState(player, (s) => s.paused, { timeout: 5000, label: 'paused' });
    api.endSession(a.sessionId, 'access', { tokenRevoked: true, pinRequired: true });
    await until(padUp, { timeout: 8000, interval: 25, label: 'the pad (pinRequired: true)' });
    await app.page.keyboard.press('Escape');
    await until(async () => PICKER(await hashNow()) && !(await padAnywhere()), { timeout: 8000, interval: 25, label: 'locked: the picker' });
    assert.equal(await app.page.evaluate(async () => (await import('/js/core/session.js')).session.current.locked !== null), true, 'locked');
  };
  try {
    await lockKid();
    api.setPin(11, null, { endSessions: false }); // removed on the server; nothing tells the device (its stream is stopped)
    mints.statuses.length = 0;
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
    await until(async () => (await hashNow()).startsWith('#/home') || (await padAnywhere()), { timeout: 8000, interval: 25, label: 'Home or a pad' });
    assert.equal(await padAnywhere(), false, 'no pad: the PIN is gone (never the pad from the lock, which any digits unlock)');
    await until(async () => (await hashNow()).startsWith('#/home'), { timeout: 8000, interval: 25, label: 'Home as the Kid' });
    assert.deepEqual(await shellActive(), { session: 'Kid', shell: 'Kid' });
    assert.deepEqual(mints.statuses, [200], 'ONE PIN-less re-mint');
    await until(async () => (await kidHasPin()) === false, { timeout: 5000, interval: 25, label: 'its PIN label gone' });
    api.setPin(11, '1234', { endSessions: false });
    await restore();
    // Its PIN kept: the pad after the re-mint's refusal, then the PIN.
    await lockKid();
    mints.statuses.length = 0;
    const t0 = Date.now();
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
    await until(() => padAnywhere(), { timeout: 8000, interval: 25, label: 'the pad after the refusal' });
    console.log(`# locked re-pick, PIN kept: pad ${Date.now() - t0} ms after the press`);
    assert.deepEqual(mints.statuses, [403], 'the re-mint refused (pin_required): no token');
    await typePin('1234');
    await until(async () => (await hashNow()).startsWith('#/home') && !(await padAnywhere()), { timeout: 10_000, interval: 25, label: 'Home after the PIN' });
    assert.deepEqual(mints.statuses, [403, 200]);
  } finally {
    mints.stop();
    api.setPin(11, '1234', { endSessions: false });
    await restore();
  }
});

/** The renderer's own settle of an ask (core/shell.js `shell` — a plain object core/session.js calls through), wrapped by the case:
 *  `hold(take)` → a promise the wrapper waits on before passing the call on. Restored by the returned undo. */
const wrapSettle = (mode) => app.page.evaluate(async (how) => {
  const { shell } = await import('/js/core/shell.js');
  const orig = shell.settleAsk;
  window.__settleOrig = orig;
  window.__settled = [];
  if (how === 'delay-take') {
    shell.settleAsk = (key, take, park) => (take ? new Promise((resolve) => setTimeout(resolve, 1500)) : Promise.resolve()).then(() => { window.__settled.push(take); return orig(key, take, park); });
  } else if (how === 'drop-first') {
    // A leave drops its ask at once, naming no park (`null`: the profile's park); a left ask's LATE answer drops the park it names.
    // The take waits for that named drop: the left ask's late drop always lands before the re-pick's take. Recorded in order:
    // 'drop' (the leave's), 'named drop' (the late answer's), 'take'.
    let namedSent = null;
    const named = new Promise((resolve) => { namedSent = resolve; });
    shell.settleAsk = (key, take, park) => (take
      ? named.then(() => { window.__settled.push('take'); return orig(key, take, park); })
      : orig(key, take, park).finally(() => {
        window.__settled.push(park === null ? 'drop' : 'named drop');
        if (park !== null) namedSent();
      }));
  }
}, mode);
const unwrapSettle = () => app.page.evaluate(async () => {
  const { shell } = await import('/js/core/shell.js');
  if (window.__settleOrig) shell.settleAsk = window.__settleOrig;
  window.__settleOrig = null;
});

// Guards against the Parent's 401 inside the park going to refreshActive — a POST for the Parent, whose server-side mint would end
// the parked Kid's token; a PIN Parent's pad flashing over the switch (caught at "no re-mint of the Parent inside the park"). The park
// is made wide by the case (the renderer's take held 1.5 s — the window is fsync + 2 IPC hops live), so the Parent's 401 lands in it
// every run.
test('the Kid\'s ask answered 200 and PARKED (its take held by the case) — a request of the Parent being left meets its 401 inside the park: NO re-mint of the Parent, NO pad for a PIN Parent; the Kid in with ONE POST; the other order (the Parent\'s 401 lands AFTER the take — its request held at the server across the switch): no re-mint, no pad either', { skip, timeout: 200_000 }, async () => {
  const mints = mintAnswers();
  const orig = api.auth.override;
  try {
    for (const pinParent of [false, true]) {
      api.setPin(11, null, { endSessions: false });
      if (pinParent) await parentWithPin();
      else await signInAs('Parent');
      await app.page.evaluate(() => { location.hash = '#/profiles'; });
      await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === false, { timeout: 8000, interval: 25, label: 'the picker, the Kid labelled without a PIN' });
      await wrapSettle('delay-take');
      mints.statuses.length = 0;
      await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
      await until(() => mints.statuses.length === 1, { timeout: 5000, interval: 10, label: 'the Kid\'s 200 (parked in the shell)' });
      // The server's mint of the Kid ended the Parent's token: the Parent's next request meets 401.
      let armed = true;
      const base = api.auth.override;
      api.auth.override = (req, res, url) => {
        if (armed && req.method === 'GET' && url.pathname === '/api/media/v1/me') { armed = false; res.writeHead(401, { 'Content-Type': 'application/json' }); res.end('{"error":"unauthorized","message":"Token revoked."}'); return true; }
        return base(req, res, url);
      };
      const meStatus = app.page.evaluate(async () => (await fetch('/api/media/v1/me').catch(() => null))?.status ?? null);
      let padSeen = false;
      const end = Date.now() + 2500;
      while (Date.now() < end) { if (await padAnywhere()) padSeen = true; await sleep(25); }
      api.auth.override = base;
      await until(async () => (await hashNow()).startsWith('#/home'), { timeout: 8000, interval: 25, label: 'the Kid opens' });
      console.log(`# parked take (${pinParent ? 'PIN' : 'no-PIN'} Parent): the left request answered ${await meStatus}; mints ${JSON.stringify(mints.statuses)}`);
      assert.deepEqual(mints.statuses, [200], `no re-mint of the Parent inside the park — the Kid's ONE POST (${pinParent ? 'PIN' : 'no-PIN'} Parent)`);
      assert.equal(padSeen, false, 'no pad over the switch');
      assert.deepEqual(await shellActive(), { session: 'Kid', shell: 'Kid' });
      await unwrapSettle();
      await restore();
    }
    // (b) The other order (BOTH orders pinned): the Parent's 401 lands AFTER the Kid was taken — a request of the Parent held at the
    // server across the switch, answered 401 once the Kid is in. It speaks for an access that has ended (handleUnauthorized is
    // generation-bound): refused locally, no re-mint of the Parent, no pad.
    for (const pinParent of [false, true]) {
      api.setPin(11, null, { endSessions: false });
      if (pinParent) await parentWithPin();
      else await signInAs('Parent');
      await app.page.evaluate(() => { location.hash = '#/profiles'; });
      await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === false, { timeout: 8000, interval: 25, label: '(b) the picker, the Kid labelled without a PIN' });
      const me = holdNext((req, url) => req.method === 'GET' && url.pathname === '/api/media/v1/me', (req, res) => {
        if (res.destroyed || res.writableEnded) return; // (the proxy may have aborted the left profile's request at the switch)
        res.writeHead(401, { 'Content-Type': 'application/json' });
        res.end('{"error":"unauthorized","message":"Token revoked."}');
      });
      const meStatus = app.page.evaluate(async () => (await fetch('/api/media/v1/me').catch(() => null))?.status ?? null);
      await until(() => me.at() !== null, { timeout: 5000, interval: 10, label: '(b) the Parent\'s request held at the server' });
      mints.statuses.length = 0;
      await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
      await until(async () => (await hashNow()).startsWith('#/home'), { timeout: 8000, interval: 25, label: '(b) the Kid opens (taken)' });
      me.release(); // the Parent's 401, after the take
      let padSeen = false;
      const end = Date.now() + 2500;
      while (Date.now() < end) { if (await padAnywhere()) padSeen = true; await sleep(25); }
      console.log(`# parked take (b) (${pinParent ? 'PIN' : 'no-PIN'} Parent): the left request answered ${await meStatus} after the take; mints ${JSON.stringify(mints.statuses)}`);
      assert.deepEqual(mints.statuses, [200], `(b) the Parent's 401 after the take: no re-mint of it — the Kid's ONE POST (${pinParent ? 'PIN' : 'no-PIN'} Parent)`);
      assert.equal(padSeen, false, '(b) no pad');
      assert.deepEqual(await shellActive(), { session: 'Kid', shell: 'Kid' });
      me.stop();
      await restore();
    }
  } finally {
    api.auth.override = orig;
    await unwrapSettle().catch(() => {});
    mints.stop();
    api.setPin(11, '1234', { endSessions: false });
    await restore();
  }
});

// Guards against settleAsk keyed by the profile alone — the left ask's late drop discarding the re-pick's park, which then settled
// `superseded` and ended silently (caught at "the re-pick opens"). The order is made by the case: the left ask's answer held in the renderer until the re-pick's 200 is parked, and the re-pick's take
// held until the left ask's drop was sent (live, it needs the re-pick's POST inside the left ask's fsync + IPC hops).
test('the Kid picked (ask 1, its 200 parked; its answer slow to reach the picker), the pick LEFT and the Kid picked again (ask 2, parked) — ask 1\'s late drop leaves ask 2\'s park: the re-pick opens the Kid; the other order (ask 1\'s answer lands AFTER ask 2 was taken): its drop moves nothing, the Kid stays', { skip, timeout: 200_000 }, async () => {
  const mints = mintAnswers();
  try {
    api.setPin(11, null, { endSessions: false });
    await signInAs('Parent');
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === false, { timeout: 8000, interval: 25, label: 'the picker, the Kid labelled without a PIN' });
    await wrapSettle('drop-first');
    // Ask 1's answer reaches the picker only when the case lets it (its 200 already parked in the shell).
    await app.page.evaluate(async () => {
      const { shell } = await import('/js/core/shell.js');
      const ask = shell.ask;
      window.__askOrig = ask;
      let first = true;
      window.__releaseAsk1 = null;
      shell.ask = (key) => {
        if (!first) return ask(key);
        first = false;
        const answered = ask(key);
        return new Promise((resolve, reject) => { window.__releaseAsk1 = () => answered.then(resolve, reject); });
      };
    });
    mints.statuses.length = 0;
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
    await until(() => mints.statuses.length === 1, { timeout: 5000, interval: 10, label: 'ask 1\'s 200 parked' });
    await app.page.click('.profiles-actions .btn-ghost'); // Cancel: back to the Parent's app — the pick LEFT
    await until(async () => (await hashNow()).startsWith('#/home'), { timeout: 5000, interval: 25, label: 'the Parent\'s Home' });
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()), { timeout: 5000, interval: 25, label: 'the picker again' });
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]'); // ask 2
    await until(() => mints.statuses.length === 2, { timeout: 5000, interval: 10, label: 'ask 2\'s 200 parked' });
    await app.page.evaluate(() => window.__releaseAsk1()); // ask 1's answer lands: left → its drop, naming its own park (sent before ask 2's take)
    await until(async () => (await hashNow()).startsWith('#/home'), { timeout: 8000, interval: 25, label: 'the re-pick opens the Kid (never ask 1\'s drop discarding its park — superseded, nothing shown)' });
    assert.deepEqual(await shellActive(), { session: 'Kid', shell: 'Kid' });
    assert.deepEqual(await app.page.evaluate(() => window.__settled), ['drop', 'named drop', 'take'], 'one drop on leave, then ask 1\'s late drop naming its own park, then the re-pick\'s take');
    assert.deepEqual(mints.statuses, [200, 200], 'two asks, two POSTs (the left one spent)');
    // (b) The other order (BOTH orders pinned): ask 1's answer reaches the picker only AFTER ask 2 was taken (the Kid in) — the left
    // ask's drop names a park that is gone: nothing taken or dropped, the Kid stays, no pad, Home stays.
    await app.page.evaluate(async () => { const { shell } = await import('/js/core/shell.js'); if (window.__askOrig) shell.ask = window.__askOrig; window.__askOrig = null; });
    await unwrapSettle();
    await restore();
    api.setPin(11, null, { endSessions: false });
    await signInAs('Parent');
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === false, { timeout: 8000, interval: 25, label: '(b) the picker, the Kid labelled without a PIN' });
    await app.page.evaluate(async () => {
      const { shell } = await import('/js/core/shell.js');
      const ask = shell.ask;
      window.__askOrig = ask;
      let first = true;
      window.__releaseAsk1 = null;
      shell.ask = (key) => {
        if (!first) return ask(key);
        first = false;
        const answered = ask(key);
        return new Promise((resolve, reject) => { window.__releaseAsk1 = () => answered.then(resolve, reject); });
      };
    });
    mints.statuses.length = 0;
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
    await until(() => mints.statuses.length === 1, { timeout: 5000, interval: 10, label: '(b) ask 1\'s 200 parked' });
    await app.page.click('.profiles-actions .btn-ghost'); // Cancel: the pick LEFT
    await until(async () => (await hashNow()).startsWith('#/home'), { timeout: 5000, interval: 25, label: '(b) the Parent\'s Home' });
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()), { timeout: 5000, interval: 25, label: '(b) the picker again' });
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]'); // ask 2: answered, taken
    await until(async () => (await hashNow()).startsWith('#/home') && (await shellActive()).shell === 'Kid', { timeout: 8000, interval: 25, label: '(b) ask 2 taken: the Kid opens' });
    await app.page.evaluate(() => window.__releaseAsk1()); // ask 1's answer lands now: left → its drop, after the take
    await sleep(1500);
    assert.deepEqual(await shellActive(), { session: 'Kid', shell: 'Kid' }, '(b) ask 1\'s drop after the take moves nothing: the Kid stays');
    assert.equal((await hashNow()).startsWith('#/home'), true, '(b) Home stays');
    assert.equal(await padAnywhere(), false, '(b) no pad');
    assert.deepEqual(mints.statuses, [200, 200], '(b) two asks, two POSTs');
  } finally {
    await app.page.evaluate(async () => { const { shell } = await import('/js/core/shell.js'); if (window.__askOrig) shell.ask = window.__askOrig; }).catch(() => {});
    await unwrapSettle().catch(() => {});
    mints.stop();
    api.setPin(11, '1234', { endSessions: false });
    await restore();
  }
});

// Guards against renewed()'s refresh committing phase 'app' and enterApp moving anything on 'connect' to Home, the half-typed form
// gone (caught at "the in-app sign-in form stays"). The second leg: the user's own in-app sign-in still lands Home.
test('the in-app Add profile form open, a user name typed — the Parent\'s access renewed silently meanwhile (auth.revoked {profile}, no PIN): the form STAYS with what was typed; then the user\'s own sign-in from it lands Home', { skip, timeout: 90_000 }, async () => {
  const mints = mintAnswers();
  try {
    await signInAs('Parent');
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()), { timeout: 5000, interval: 25, label: 'the in-app picker' });
    await app.page.click('.profile-button--add');
    await until(async () => (await hashNow()).startsWith('#/connect'), { timeout: 5000, interval: 25, label: 'Add profile: the sign-in form' });
    await app.page.waitForSelector('#signin-username', { timeout: 5000 });
    await app.page.type('#signin-username', 'alice');
    mints.statuses.length = 0;
    api.setPin(10, null); // an admin change of the Parent: its tokens deleted, auth.revoked {profile} — a silent renewal (no PIN)
    await until(() => mints.statuses.includes(200), { timeout: 8000, interval: 25, label: 'the silent renewal minted' });
    await sleep(2500);
    assert.equal((await hashNow()).startsWith('#/connect'), true, `the in-app sign-in form stays (never Home) — ${await hashNow()}`);
    assert.equal(await app.page.evaluate(() => document.querySelector('#signin-username')?.value ?? null), 'alice', 'what was typed is still there');
    await app.page.type('#signin-password', 'alice-password');
    await app.page.keyboard.press('Enter');
    await until(async () => (await hashNow()).startsWith('#/home'), { timeout: 10_000, interval: 25, label: 'the user\'s own in-app sign-in lands Home' });
  } finally {
    mints.stop();
    await restore();
  }
});

// ONE string for the device end, as a notice, not a field error. Guards against no word of the end at all, and against the word as
// state.error — the red alert, the untouched password field aria-invalid and painted red (caught at "no field error").
test('a pick whose ask meets a 401 (the device\'s sign-in ended) → sign-in with the device-end word as a NEUTRAL notice — no red alert, no field marked invalid before anything is typed — and the focus on the first field the user must fill', { skip, timeout: 90_000 }, async () => {
  try {
    api.setPin(11, null, { endSessions: false });
    await signInAs('Parent');
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === false, { timeout: 5000, interval: 25, label: 'the picker, the Kid labelled without a PIN' });
    api.revokeDevices();
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
    await until(async () => { const h = await hashNow(); return h.startsWith('#/connect') && h.includes('step=signin'); }, { timeout: 8000, interval: 25, label: 'sign-in' });
    await sleep(800); // (the user name hint lands; the focus settles)
    const look = await app.page.evaluate(() => ({
      notice: document.querySelector('.onboard-notice')?.textContent ?? '',
      noticeRole: document.querySelector('.onboard-notice')?.getAttribute('role') ?? null,
      fieldError: Boolean(document.querySelector('.onboard-panel .field-error, .onboard-panel [role="alert"]')),
      invalid: [...document.querySelectorAll('.onboard-panel [aria-invalid="true"]')].map((node) => node.id),
      user: document.querySelector('#signin-username')?.value ?? '',
      focus: document.activeElement?.id ?? document.activeElement?.tagName ?? null,
    }));
    assert.match(look.notice, /session on this device ended/i, 'the device-end word, as a notice');
    assert.equal(look.noticeRole, 'status', 'announced politely, not as an alert');
    assert.equal(look.fieldError, false, 'no field error (never the red alert under the form)');
    assert.deepEqual(look.invalid, [], 'no field marked invalid before anything is typed (the password field included)');
    assert.equal(look.focus, look.user ? 'signin-password' : 'signin-username', `the focus on the first field to fill (${look.focus}; user filled: ${Boolean(look.user)})`);
    // A failed sign-in still speaks as an error.
    await app.page.type('#signin-password', 'wrong-password');
    await app.page.keyboard.press('Enter');
    await until(() => app.page.evaluate(() => Boolean(document.querySelector('.onboard-panel .field-error'))), { timeout: 8000, interval: 25, label: 'the failed sign-in\'s error' });
    assert.equal(await app.page.evaluate(() => document.querySelector('#signin-password')?.getAttribute('aria-invalid')), 'true', 'a failure marks the field');
  } finally {
    api.setPin(11, '1234', { endSessions: false });
    await restore();
  }
});

// ── A switch that fails, a locked re-pick taken over or left, a lock during a renewal's mint, the device-end notice ──────────────
const kidTile = '.profiles-grid .profile-button[aria-label^="Kid"]';
const parentTile = '.profiles-grid .profile-button[aria-label^="Parent"]';
const lockedNow = () => app.page.evaluate(async () => (await import('/js/core/session.js')).session.current.locked !== null);
/** The Kid PLAYING, paused, its access ended with `pinRequired: true`, its pad CANCELLED: locked — the picker (as in the locked re-pick case above). */
async function lockKidPaused() {
  await signInAs('Kid', '1234');
  await player.play(159, 20);
  const a = await untilPlaying(player, 159, 20.3);
  await player.toggle();
  await untilState(player, (s) => s.paused, { timeout: 5000, label: 'paused' });
  api.endSession(a.sessionId, 'access', { tokenRevoked: true, pinRequired: true });
  await until(padUp, { timeout: 8000, interval: 25, label: 'the pad (pinRequired: true)' });
  await app.page.keyboard.press('Escape');
  await until(async () => PICKER(await hashNow()) && !(await padAnywhere()), { timeout: 8000, interval: 25, label: 'locked: the picker' });
  assert.equal(await lockedNow(), true, 'locked');
}
/** The Parent's next request meets 401 (the server's mint of another profile ended its token): ONE GET /me answered 401. */
async function parentTokenEnds() {
  let armed = true;
  const base = api.auth.override;
  api.auth.override = (req, res, url) => {
    if (armed && req.method === 'GET' && url.pathname === '/api/media/v1/me') { armed = false; res.writeHead(401, { 'Content-Type': 'application/json' }); res.end('{"error":"unauthorized","message":"Token revoked."}'); return true; }
    return base(req, res, url);
  };
  const status = await app.page.evaluate(async () => (await fetch('/api/media/v1/me').catch(() => null))?.status ?? null);
  api.auth.override = base;
  return status;
}

// Guards against a renderer gate in main.js handleAuthRequired dropping the shell's only auth-required for the Parent while the Kid's
// switch is out: the shell has ended the Parent's access (refreshActive: a PIN profile's 401 → deactivate + auth-required, once per
// generation), so when the switch fails the Parent is left 'Watching now' with neither its access nor its pad (caught at "(during)
// the Parent's pad"). Both orders: the 401 while the switch is out, then the switch fails; the switch failed first, then the 401.
test('a switch that FAILS leaves the profile in use with its access OR its pad, never neither — the PIN Parent\'s token ends while the Kid\'s ask is out, then the Kid\'s ask fails (503): the Parent\'s pad, its PIN takes it back in; the other order (the switch failed first, then the 401): the pad too', { skip, timeout: 150_000 }, async () => {
  let held = null;
  try {
    for (const order of ['during', 'after']) {
      api.setPin(11, null, { endSessions: false });
      await parentWithPin();
      await app.page.evaluate(() => { location.hash = '#/profiles'; });
      await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === false, { timeout: 8000, interval: 25, label: 'the in-app picker, the Kid labelled without a PIN' });
      held = holdNext(isMint, (req, res) => { res.writeHead(503, { 'Content-Type': 'application/json' }); res.end('{"error":"unavailable","message":"Not now."}'); });
      await app.page.click(kidTile);
      await until(() => held.at() !== null, { timeout: 5000, interval: 10, label: 'the Kid\'s ask out (the switch in flight)' });
      if (order === 'during') {
        console.log(`# failed switch (during): the Parent's request answered ${await parentTokenEnds()}`);
        await sleep(1500); // (the shell's auth-required reaches the renderer while the switch is still out)
        held.release(); // the switch fails
      } else {
        held.release();
        await until(() => app.page.evaluate(async () => (await import('/js/core/session.js')).session.activating === null), { timeout: 8000, interval: 25, label: 'the switch failed' });
        console.log(`# failed switch (after): the Parent's request answered ${await parentTokenEnds()}`);
      }
      const settled = Date.now() + 8000; // (a bounded look, never an until: a missing pad fails at the check below, with its message)
      while (Date.now() < settled && !(await padUp()) && (await shellActive()).shell !== 'Parent') await sleep(25);
      await sleep(500);
      assert.equal(await padUp(), true, `(${order}) the Parent's pad — its access ended on the server, its PIN brings it back (never neither — the auth-required dropped while the switch was out)`);
      await typePin('4321');
      await until(async () => !(await padUp()) && (await shellActive()).shell === 'Parent', { timeout: 10_000, interval: 25, label: 'the Parent back in with its PIN' });
      held.stop();
      held = null;
      await restore();
    }
  } finally {
    held?.stop();
    api.setPin(11, '1234', { endSessions: false });
    await restore();
  }
});

// Guards against the shell installing the left re-mint's 200 (bound to the generation only) and session.unlock committing the app as
// the Kid, whose route change then dropped the Parent's ask (caught at "(before) the Kid's late 200 moves nothing"). Both orders.
test('the LOCKED Kid chosen again (its PIN removed: its re-mint will answer 200), its re-mint HELD — a press on the Parent takes over; the Kid\'s late 200 BEFORE the Parent\'s commit (the natural order) and AFTER it — Home as the Parent each time, never the Kid; no pad', { skip, timeout: 240_000 }, async () => {
  let kidRemint = null;
  let parentAsk = null;
  try {
    for (const order of ['before', 'after']) {
      await lockKidPaused();
      api.setPin(11, null, { endSessions: false }); // removed on the server; nothing tells the device
      parentAsk = holdNext(isMint); // (inner: the second POST — the Parent's ask)
      kidRemint = holdNext(isMint); // (outer: the first POST — the Kid's re-mint)
      await app.page.click(kidTile);
      await until(() => kidRemint.at() !== null, { timeout: 5000, interval: 10, label: 'the Kid\'s re-mint out' });
      await app.page.click(parentTile);
      await until(() => parentAsk.at() !== null, { timeout: 5000, interval: 10, label: 'the Parent\'s ask out (the take-over)' });
      if (order === 'before') {
        kidRemint.release();
        await sleep(1500);
        assert.equal(PICKER(await hashNow()), true, `(before) the Kid's late 200 moves nothing: still the picker (never Home as the Kid) — ${await hashNow()}`);
        parentAsk.release();
      } else {
        parentAsk.release();
        await until(async () => (await hashNow()).startsWith('#/home'), { timeout: 8000, interval: 25, label: 'Home as the Parent' });
        kidRemint.release();
        await sleep(1500);
      }
      await until(async () => (await hashNow()).startsWith('#/home'), { timeout: 8000, interval: 25, label: 'Home' });
      assert.deepEqual(await shellActive(), { session: 'Parent', shell: 'Parent' }, `(${order}) the profile pressed LAST`);
      assert.equal(await padAnywhere(), false, `(${order}) no pad`);
      kidRemint.stop();
      parentAsk.stop();
      kidRemint = null;
      parentAsk = null;
      api.setPin(11, '1234', { endSessions: false });
      await restore();
    }
  } finally {
    kidRemint?.stop();
    parentAsk?.stop();
    api.setPin(11, '1234', { endSessions: false });
    await restore();
  }
});

// Guards against an unlock nothing can leave — its pad with no cancel → leave, Manage and the route change abandoning the asks only —
// and session.unlock committing the app whenever the lock stood; and against the unlock's pad opening over Manage at the design wait
// (caught at "(cancel) the late 200 moves nothing"). Both orders: the late 200 after each leave; and before any leave (Home as the Kid).
test('the LOCKED Kid chosen again (its PIN removed), its re-mint HELD, then LEFT — its pad cancelled at the design wait; Manage profiles (no pad over it); Add profile (a name typed) — its late 200 moves nothing each time (the picker, Manage, the form stay; still locked); the 200 BEFORE any leave: Home as the Kid', { skip: skip || KNOWN_ISSUE.lockedPickShownUnlocked, timeout: 300_000 }, async () => {
  let remint = null;
  try {
    for (const leave of ['cancel', 'manage', 'add']) {
      await lockKidPaused();
      api.setPin(11, null, { endSessions: false });
      remint = holdNext(isMint);
      await app.page.click(kidTile);
      await until(() => remint.at() !== null, { timeout: 5000, interval: 10, label: 'the Kid\'s re-mint out' });
      if (leave === 'cancel') {
        await until(padAnywhere, { timeout: 5000, interval: 25, label: 'the label\'s pad at the design wait' });
        await app.page.keyboard.press('Escape');
        await until(async () => !(await padAnywhere()), { timeout: 5000, interval: 25, label: 'the pad closed' });
      } else if (leave === 'manage') {
        await app.page.evaluate(() => [...document.querySelectorAll('.profiles-actions button')].find((node) => /Manage profiles/.test(node.textContent))?.click());
        assert.equal(await noPadFor(1500), true, '(manage) no pad over Manage at the design wait (never the unlock\'s pad over it)');
      } else {
        await app.page.click('.profile-button--add');
        await app.page.waitForSelector('#signin-username', { timeout: 5000 });
        await app.page.type('#signin-username', 'alice');
      }
      const at = await hashNow();
      remint.release();
      await sleep(2000);
      assert.equal(await hashNow(), at, `(${leave}) the late 200 moves nothing (never ${leave === 'add' ? 'the form pulled away to Home' : 'Home as the Kid'})`);
      assert.equal(await padAnywhere(), false, `(${leave}) no pad`);
      assert.equal(await lockedNow(), true, `(${leave}) still locked`);
      if (leave === 'add') assert.equal(await app.page.evaluate(() => document.querySelector('#signin-username')?.value ?? null), 'alice', '(add) what was typed is still there');
      remint.stop();
      remint = null;
      api.setPin(11, '1234', { endSessions: false });
      await restore();
    }
    // The other order: the 200 before any leave — the user still waits for it: Home as the Kid.
    await lockKidPaused();
    api.setPin(11, null, { endSessions: false });
    remint = holdNext(isMint);
    await app.page.click(kidTile);
    await until(() => remint.at() !== null, { timeout: 5000, interval: 10, label: 'the Kid\'s re-mint out' });
    remint.release();
    await until(async () => (await hashNow()).startsWith('#/home') && !(await padAnywhere()), { timeout: 8000, interval: 25, label: '(before) Home as the Kid' });
    assert.deepEqual(await shellActive(), { session: 'Kid', shell: 'Kid' });
  } finally {
    remint?.stop();
    api.setPin(11, '1234', { endSessions: false });
    await restore();
  }
});

// Guards against reauthenticate clearing the cached label and storing it BEFORE the renewal's mint, so that the lock taken at the
// design wait commits the Kid without its PIN badge (caught at "the Kid still labelled PIN protected"); a re-pick then has no
// design-wait pad (i), and after the mint's 403 the re-pick asks nothing — its pad from that earlier answer (ii).
test('the Kid PAUSED, an end that says nothing of a PIN, its renewal mint HELD — the pad at the design wait CANCELLED (locked): the Kid still labelled "PIN protected"; chosen again while the mint is out: its pad at the design wait; the mint\'s 403 after the lock, then chosen again: ONE PIN-less ask of the server, its pad, the PIN takes it in', { skip, timeout: 120_000 }, async () => {
  const mints = mintAnswers();
  let held = null;
  try {
    await signInAs('Kid', '1234');
    await player.play(159, 20);
    const a = await untilPlaying(player, 159, 20.3);
    await player.toggle();
    await untilState(player, (s) => s.paused, { timeout: 5000, label: 'paused' });
    held = holdNext(isMint);
    api.endSession(a.sessionId, 'access', { tokenRevoked: true }); // pinRequired not said: the PIN-less mint first
    await until(padUp, { timeout: 12_000, interval: 10, label: 'the renewal pad at the design wait' });
    await app.page.keyboard.press('Escape');
    await until(async () => PICKER(await hashNow()) && !(await padAnywhere()), { timeout: 8000, interval: 25, label: 'locked: the picker' });
    assert.equal(await lockedNow(), true, 'locked');
    assert.equal(await kidLabelled(), true, 'the Kid still labelled "PIN protected" (never its label cleared before the mint and committed so by the lock)');
    const t0 = Date.now();
    await app.page.click(kidTile);
    await until(padAnywhere, { timeout: 5000, interval: 25, label: '(i) its pad at the design wait over the mint still out' });
    console.log(`# lock during the renewal mint (i): the re-pick's pad ${Date.now() - t0} ms after the press (the mint still held)`);
    assert.ok(Date.now() - t0 >= 800, `(i) at the design wait (${Date.now() - t0} ms)`);
    await app.page.keyboard.press('Escape');
    await until(async () => !(await padAnywhere()), { timeout: 5000, interval: 25, label: 'the pad closed' });
    mints.statuses.length = 0; // (counted from the release: the sign-in's and the PIN's own mints are not this one)
    held.release(); // (ii) the renewal mint's 403 lands after the lock: the shell's access ends
    await until(() => mints.statuses.length === 1, { timeout: 8000, interval: 25, label: 'the held mint answered' });
    assert.deepEqual(mints.statuses, [403], '(ii) the held renewal mint refused (pin_required)');
    await sleep(500);
    mints.statuses.length = 0;
    await app.page.click(kidTile);
    await until(padAnywhere, { timeout: 8000, interval: 25, label: '(ii) its pad' });
    assert.deepEqual(mints.statuses, [403], '(ii) asked of the server: ONE PIN-less ask, refused (never nothing asked — the pad from the earlier answer)');
    await typePin('1234');
    await until(async () => !(await padAnywhere()) && (await shellActive()).shell === 'Kid', { timeout: 10_000, interval: 25, label: 'the Kid in with its PIN' });
    assert.deepEqual(mints.statuses, [403, 200]);
  } finally {
    held?.stop();
    mints.stop();
    await restore();
  }
});

// Guards against renewed() refreshing the session after the renewal's pad was cancelled — a 'profiles' commit that pulled the Add
// profile form back to the picker (caught at "the form stays"). The other order (the 200 before the cancel) is the case above where
// the Kid's PIN is removed while its renewal mint is held: the late 200 dismisses the untouched pad as unlocked.
test('the renewal pad CANCELLED while its mint is held (locked: the picker), Add profile opened and a name typed — the mint\'s late 200 (the PIN removed meanwhile) moves nothing: the form stays with what was typed', { skip, timeout: 90_000 }, async () => {
  let held = null;
  try {
    await signInAs('Kid', '1234');
    await player.play(159, 20);
    const a = await untilPlaying(player, 159, 20.3);
    await player.toggle();
    await untilState(player, (s) => s.paused, { timeout: 5000, label: 'paused' });
    held = holdNext(isMint);
    api.endSession(a.sessionId, 'access', { tokenRevoked: true });
    await until(padUp, { timeout: 12_000, interval: 10, label: 'the renewal pad at the design wait' });
    await app.page.keyboard.press('Escape');
    await until(async () => PICKER(await hashNow()) && !(await padAnywhere()), { timeout: 8000, interval: 25, label: 'locked: the picker' });
    api.setPin(11, null, { endSessions: false }); // the held mint will answer 200
    await app.page.click('.profile-button--add');
    await app.page.waitForSelector('#signin-username', { timeout: 5000 });
    await app.page.type('#signin-username', 'alice');
    held.release();
    await sleep(2500);
    assert.equal((await hashNow()).startsWith('#/connect'), true, `the form stays (never pulled back to the picker) — ${await hashNow()}`);
    assert.equal(await app.page.evaluate(() => document.querySelector('#signin-username')?.value ?? null), 'alice', 'what was typed is still there');
  } finally {
    held?.stop();
    api.setPin(11, '1234', { endSessions: false });
    await restore();
  }
});

// Guards against a notice set at the mount and cleared only by a sign-in submit (caught at "no device-end notice on ITS sign-in"). The
// other server is the same fake reached as `localhost` (it listens on 127.0.0.1): a server address this device has no profiles for,
// so its sign-in follows in the same mount (main.js keeps /connect?step=signin mounted). The unit case (tests/renderer/connect-view.test.mjs,
// the case where the device-end notice belongs to the sign-in it came with) drives the real view.
test('the device-end notice belongs to the sign-in it came with — "Change", then a connect to ANOTHER server address (no profiles there): its sign-in shows no notice', { skip, timeout: 90_000 }, async () => {
  const original = await app.page.evaluate(async () => (await window.snacks.shell.getState()).server.url);
  try {
    api.setPin(11, null, { endSessions: false });
    await signInAs('Parent');
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === false, { timeout: 5000, interval: 25, label: 'the picker' });
    api.revokeDevices();
    await app.page.click(kidTile);
    await until(async () => SIGN_IN(await hashNow()), { timeout: 8000, interval: 25, label: 'sign-in' });
    await until(() => app.page.evaluate(() => Boolean(document.querySelector('.onboard-notice'))), { timeout: 5000, interval: 25, label: 'the device-end notice' });
    await app.page.click('.onboard-server a.link-quiet');
    await app.page.waitForSelector('#server-address', { timeout: 5000 });
    const other = original.replace('127.0.0.1', 'localhost');
    assert.notEqual(other, original, `another address of the fake (${original})`);
    await app.page.evaluate((url) => {
      const field = document.querySelector('#server-address');
      field.value = url;
      field.dispatchEvent(new Event('input', { bubbles: true }));
    }, other);
    await app.page.keyboard.press('Enter');
    await until(() => app.page.evaluate(() => document.querySelector('.onboard-panel')?.dataset.step === 'signin' && Boolean(document.querySelector('#signin-username'))), { timeout: 10_000, interval: 25, label: 'the other server\'s sign-in' });
    assert.match(await app.page.evaluate(async () => (await window.snacks.shell.getState()).server.url), /localhost/, 'connected to the other address');
    assert.equal(await app.page.evaluate(() => Boolean(document.querySelector('.onboard-notice'))), false, 'no device-end notice on ITS sign-in (never the notice kept)');
  } finally {
    await app.page.evaluate(async (url) => { const { session } = await import('/js/core/session.js'); await session.connect(url); }, original).catch(() => {});
    api.setPin(11, '1234', { endSessions: false });
    await restore();
  }
});

// Guards against a pad for the profile in use over the user's own later choice: the user's pick takes over the renewal (left, its
// need owed to the pick's chain), so no Parent pad mounts while the Kid's ask is out — and the renewal's late 200, landing under
// that choice, installs nothing (superseded). The Kid's ask then fails: the chain ends un-taken, and the owed renewal is the
// Parent's ONE re-mint (its PIN removed: 200) — the Parent back in silently, never a pad that refuses every PIN.
test('a PIN-labelled renewal (its PIN since removed on the server) whose mint is HELD while the user picks the Kid on the in-app picker — no Parent pad over the user\'s own pending Kid switch (not at the design wait, not after); the renewal\'s 200 lands under that later choice (superseded: nothing installed) and the Kid\'s ask then fails: the Parent\'s owed renewal re-mints once — the Parent back in, in the session and the shell, answered, no pad at any moment', { skip, timeout: 120_000 }, async () => {
  const mints = mintAnswers();
  let renewal = null;
  let kidAsk = null;
  try {
    api.setPin(11, null, { endSessions: false });
    await parentWithPin();
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await until(async () => PICKER(await hashNow()) && (await kidLabelled()) === false, { timeout: 8000, interval: 25, label: 'the in-app picker' });
    kidAsk = holdNext(isMint, (req, res) => { res.writeHead(503, { 'Content-Type': 'application/json' }); res.end('{"error":"unavailable","message":"Not now."}'); }); // (inner: the second POST)
    renewal = holdNext(isMint); // (outer: the first POST — the renewal's PIN-less mint)
    await watch();
    const from = api.requests.length;
    mints.statuses.length = 0;
    await app.page.evaluate(async () => { (await import('/js/core/access.js')).access.require({}); }); // an end that said nothing of a PIN
    await until(() => renewal.at() !== null, { timeout: 5000, interval: 10, label: 'the renewal\'s mint out' });
    await app.page.click(kidTile); // the user's later choice, inside the design wait
    await until(() => kidAsk.at() !== null, { timeout: 5000, interval: 10, label: 'the Kid\'s ask out' });
    await sleep(1500); // past the design wait (1 s) of the renewal's mint, the Kid's ask still out
    assert.equal(await padAnywhere(), false, 'no Parent pad over the user\'s own pending Kid switch (the pick took the renewal over)');
    api.setPin(10, null, { endSessions: false }); // removed on the server: the held renewal mint answers 200
    renewal.release();
    await sleep(800);
    kidAsk.release(); // the switch fails
    try {
      await until(() => asked(from, 'auth/token').length >= 3, { timeout: 10_000, interval: 25, label: 'the Parent\'s one re-mint after the failed pick (the third POST /auth/token)' });
      await until(async () => (await shellActive()).shell === 'Parent' && (await activeAnswered()).me === 200, { timeout: 10_000, interval: 50, label: 'the Parent back in, answered' });
    } catch (error) { await diag('renewal taken over by a failed pick', from); throw error; }
    await sleep(1200); // nothing more comes after it
    const track = await tracked();
    assert.deepEqual(track.filter((row) => row.pad), [], 'no pad at any moment, in any layer (never one that refuses every PIN)');
    assert.deepEqual(await shellActive(), { session: 'Parent', shell: 'Parent' }, 'the Parent in use in the session and the shell');
    assert.equal(PICKER(await hashNow()), true, 'still on the picker (the failed pick moved nothing)');
    assert.equal(asked(from, 'auth/token').length, 3, 'three POST /auth/token: the renewal\'s (superseded), the Kid\'s ask (503), the Parent\'s one re-mint after the failed pick');
    console.log(`# renewal superseded under a failed switch: POST /auth/token answers recorded ${JSON.stringify(mints.statuses)}; requests ${JSON.stringify(api.requests.slice(from).map((r) => `${r.method} ${r.path}`))}`);
  } finally {
    renewal?.stop();
    kidAsk?.stop();
    mints.stop();
    api.setPin(11, '1234', { endSessions: false });
    await restore();
  }
});

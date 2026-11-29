// What the server says of the token when it ends a session (per-bearer `tokenRevoked`, `pinRequired`), for a profile without
// a PIN and for `revoked` ends, in real Electron against the in-process fake of the media API (the current server by default —
// NEW_SERVER):
//   - a PIN set by the admin on the playing, PIN-less profile (`session.ended {access, tokenRevoked: true, pinRequired:
//     true}`, then auth.revoked): straight to the PIN pad — no GET /me, no silent POST /auth/token, no create before it —
//     then ONE create at the held place;
//   - `pinRequired: false`: a silent re-authentication first (one POST /auth/token, no /me probe), then ONE create, which
//     the server takes (never a create bound to meet a 401);
//   - an `access` end on a server that does not say (no `tokenRevoked`): a profile without a PIN is made again at once (under 1 s);
//   - `revoked` + `tokenRevoked: false` (another device's stop) — the card at once; `revoked` + `tokenRevoked: true`
//     with its auth.revoked late — never the "stopped from another device" card, nor a read with the dead token: the auth
//     flow, then one create;
//   - a session a 410 already replaced, ended `access` late: the replacement plays on — one create.
// Needs ffmpeg for the synthetic media. (A file of its own for `check:player`'s wall time.)
import test, { before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { openApp, playerPage, until, untilState, untilPlaying, sleep } from './shell-fixtures/player-wiring.mjs';

const require = createRequire(import.meta.url);
const { createMediaApi } = require('./shell-fixtures/media-api.cjs');

const api = createMediaApi({ heartbeatSeconds: 2 });
const skip = api ? false : 'ffmpeg is needed to generate the synthetic test media';
let app;
let player;

before(async () => {
  if (skip) return;
  await api.start();
  api.auth.tokenBudget = false; // profile switches and re-authentications beyond the device's burst: not under test here
  app = await openApp(api);
  player = playerPage(app.page);
});

after(async () => {
  if (app) await app.close();
  if (api) await api.stop();
});

function reset() {
  api.setContract(api.NEW_SERVER);
  api.dropEvents([]);
}

const padUp = () => app.page.evaluate(() => Boolean(document.querySelector('#layer-modal .pin-pad')));
const sessionPosts = (from) => api.requests.slice(from).filter((row) => row.method === 'POST' && row.path === '/api/media/v1/playback/sessions');
const asked = (from, path, to = api.requests.length) => api.requests.slice(from, to).filter((row) => row.path === `/api/media/v1/${path}`);
const untilReplaced = (old, label = 'the replacement playing') => untilState(player, (s) => s.sessionId && s.sessionId !== old && s.firstFrame && !s.message, { timeout: 20_000, label });

/** A household profile of the family sign-in active (Parent: no PIN), as the picker activates it. */
async function asProfile(displayName) {
  await app.page.evaluate(async (name) => {
    const shell = window.snacks.shell;
    let profile = (await shell.getState()).profiles.find((p) => p.displayName === name);
    if (!profile) {
      await shell.signIn({ username: 'family', password: 'family-password', remember: false });
      profile = (await shell.getState()).profiles.find((p) => p.displayName === name);
    }
    const { session } = await import('/js/core/session.js');
    await session.activate(profile.key);
  }, displayName);
  await app.page.waitForFunction(() => location.hash.startsWith('#/home') && !document.querySelector('#layer-modal .pin-pad'), null, { timeout: 20_000 });
}

async function asAlice() {
  await app.page.evaluate(async () => {
    const alice = (await window.snacks.shell.getState()).profiles.find((p) => p.displayName === 'Alice');
    const { session } = await import('/js/core/session.js');
    if (alice) await session.activate(alice.key);
  }).catch(() => {});
}

test('a PIN set by the admin on the playing, PIN-less profile goes straight to the PIN pad — no GET /me, no silent POST /auth/token, no create before it — and after the PIN one create, at the held place', { skip, timeout: 90_000 }, async () => {
  await asProfile('Parent');
  try {
    await player.play(101, 20);
    const a = await untilPlaying(player, 101, 20.3);
    const before = await player.state(); // the place (a halted Direct Play element shows its poster and reads 0)
    const from = api.requests.length;
    api.setPin(10, '4321'); // session.ended {access, tokenRevoked: true, pinRequired: true}, the tokens, auth.revoked
    await until(padUp, { timeout: 10_000, interval: 50, label: 'the PIN pad' });
    const padFrom = api.requests.length;
    const held = await player.state();
    assert.deepEqual([...asked(from, 'me', padFrom), ...asked(from, 'auth/token', padFrom)].map((row) => `${row.method} ${row.path}`), [], 'no /me probe, no silent refresh before the pad');
    assert.equal(sessionPosts(from).length, 0, 'no create before the pad');
    assert.equal(held.message, null, 'no card');
    await sleep(1500);
    assert.equal(sessionPosts(from).length, 0, 'nor while the pad is up');
    for (const digit of '4321') await app.page.keyboard.press(digit);
    await app.page.keyboard.press('Enter');
    const b = await untilReplaced(a.sessionId, 'the film after the PIN');
    assert.equal(sessionPosts(from).length, 1, 'one create, after the PIN');
    const create = api.rows('create').find((row) => row.sessionId === b.sessionId);
    assert.ok(Math.abs(create.body.startPositionSeconds - before.t) < 1, `at the held place (${create.body.startPositionSeconds} vs ${before.t})`);
    assert.equal(asked(from, 'auth/token').length, 1, 'the PIN\'s own mint: the only auth request');
  } finally {
    reset();
    await player.close();
    api.setPin(10, null, { endSessions: false }); // the fixture back as it was (not an admin's change)
    await asAlice();
  }
});

test('`pinRequired: false`: a PIN-less profile whose token the change revoked re-authenticates silently FIRST — one POST /auth/token, no /me probe — then makes ONE create, which the server takes (never a create bound to meet a 401)', { skip, timeout: 60_000 }, async () => {
  await asAlice();
  try {
    await player.play(102, 20);
    const a = await untilPlaying(player, 102, 20.3);
    const from = api.requests.length;
    api.endSession(a.sessionId, 'access', { pinRequired: false });
    const b = await untilReplaced(a.sessionId);
    const posts = sessionPosts(from);
    assert.equal(posts.length, 1, `one create (${posts.length}: a refused one would show here)`);
    const mint = asked(from, 'auth/token');
    assert.equal(mint.length, 1, 'one silent re-authentication');
    assert.ok(api.requests.indexOf(mint[0]) < api.requests.indexOf(posts[0]), 'before the create');
    assert.deepEqual(asked(from, 'me').map((row) => row.path), [], 'no /me probe bound to meet its 401');
    assert.equal(api.rows('create').find((row) => row.sessionId === b.sessionId)?.status, 200);
    assert.equal(await padUp(), false, 'no pad');
  } finally {
    reset();
    await player.close();
  }
});

test('on a server that does not say (no `tokenRevoked`), a profile WITHOUT a PIN whose session ended `access` is made again at once — never the PIN profile\'s grace for auth.revoked (under 1 s)', { skip, timeout: 60_000 }, async () => {
  await asAlice();
  api.setContract({ ...api.OLD_SERVER, accessReason: true });
  try {
    await player.play(103, 20);
    const a = await untilPlaying(player, 103, 20.3);
    const ended = Date.now();
    api.endSession(a.sessionId, 'access', { tokenRevoked: false }); // the token kept: the create is the first thing asked
    const b = await untilReplaced(a.sessionId);
    const create = api.rows('create').find((row) => row.sessionId === b.sessionId);
    assert.ok(create.at - ended < 1000, `at once (${create.at - ended} ms; a PIN profile waits a 1 s grace)`);
  } finally {
    reset();
    await player.close();
  }
});

test('`revoked` with `tokenRevoked: false` (another device stopped it) shows "stopped from another device" at once — no second waiting for an auth.revoked that is not coming', { skip, timeout: 60_000 }, async () => {
  await asAlice();
  try {
    await player.play(104, 20);
    const a = await untilPlaying(player, 104, 20.3);
    const ended = Date.now();
    api.endSession(a.sessionId, 'revoked', { tokenRevoked: false });
    await untilState(player, (s) => s.message?.kind === 'ended', { timeout: 5000, interval: 25, label: 'the card' });
    assert.ok(Date.now() - ended < 800, `at once (${Date.now() - ended} ms; the old grace was 1 s)`);
  } finally {
    reset();
    await player.close();
  }
});

test('`revoked` with `tokenRevoked: true` (a credential change) and its auth.revoked late (past the 1 s grace): never the "stopped from another device" card, nor a read of the title with the dead token — the auth flow (a silent refresh here), then one create at the place', { skip, timeout: 60_000 }, async () => {
  await asAlice();
  api.dropEvents(['auth.revoked']);
  try {
    await player.play(105, 20);
    const a = await untilPlaying(player, 105, 20.3);
    const before = await player.state();
    const from = api.requests.length;
    const ended = Date.now();
    api.endSession(a.sessionId, 'revoked', { tokenRevoked: true });
    const cards = [];
    // The current server (`features.accessEndSignedOut`): `tokenRevoked: true` alone leaves a token to mint — renewed at once,
    // not after the 1 s grace for an auth.revoked.
    await until(() => asked(from, 'auth/token').length > 0, { timeout: 5000, interval: 20, label: 'the silent mint' });
    assert.ok(Date.now() - ended < 800, `the silent mint at once on the current server (${Date.now() - ended} ms; the grace is 1 s)`);
    const watch = setInterval(() => { player.state().then((s) => { if (s.message) cards.push(s.message.kind); }, () => {}); }, 100);
    let b;
    try {
      b = await untilReplaced(a.sessionId, 'the film on a new session');
    } finally { clearInterval(watch); }
    assert.deepEqual(cards, [], 'no card at any point');
    // While the token is dead (before it is minted again — after that a revalidation may read it, with the live token).
    const minted = api.requests.findIndex((row, i) => i >= from && row.method === 'POST' && row.path === '/api/media/v1/auth/token');
    assert.ok(minted > 0, 'the token minted again (the auth flow ran)');
    assert.deepEqual(api.requests.slice(from, minted).filter((row) => row.method === 'GET' && row.path === '/api/media/v1/items/105').map((row) => row.path), [], 'no read of the title (the card\'s own) with the dead token');
    assert.equal(sessionPosts(from).length, 1, 'one create');
    const create = api.rows('create').find((row) => row.sessionId === b.sessionId);
    assert.ok(Math.abs(create.body.startPositionSeconds - before.t) < 2, `at the place (${create.body.startPositionSeconds} vs ${before.t})`);
  } finally {
    reset();
    await player.close();
  }
});

test('on a server without `signedOut` (no `accessEndSignedOut`: `tokenRevoked: true` alone waits its 1 s grace for auth.revoked): `revoked` with `tokenRevoked: true` and its auth.revoked late: never the "stopped from another device" card, nor a read of the title with the dead token — the auth flow (a silent refresh here), then one create at the place', { skip, timeout: 60_000 }, async () => {
  await asAlice();
  api.setContract(api.NO_SIGNED_OUT_SERVER);
  api.dropEvents(['auth.revoked']);
  try {
    await player.play(111, 20);
    const a = await untilPlaying(player, 111, 20.3);
    const before = await player.state();
    const from = api.requests.length;
    const ended = Date.now();
    api.endSession(a.sessionId, 'revoked', { tokenRevoked: true });
    const cards = [];
    const watch = setInterval(() => { player.state().then((s) => { if (s.message) cards.push(s.message.kind); }, () => {}); }, 100);
    let b;
    try {
      b = await untilReplaced(a.sessionId, 'the film on a new session');
    } finally { clearInterval(watch); }
    assert.deepEqual(cards, [], 'no card at any point');
    // While the token is dead (before it is minted again — after that a revalidation may read it, with the live token).
    const minted = api.requests.findIndex((row, i) => i >= from && row.method === 'POST' && row.path === '/api/media/v1/auth/token');
    assert.ok(minted > 0, 'the token minted again (the auth flow ran)');
    assert.deepEqual(api.requests.slice(from, minted).filter((row) => row.method === 'GET' && row.path === '/api/media/v1/items/111').map((row) => row.path), [], 'no read of the title (the card\'s own) with the dead token');
    assert.equal(sessionPosts(from).length, 1, 'one create');
    const create = api.rows('create').find((row) => row.sessionId === b.sessionId);
    assert.ok(Math.abs(create.body.startPositionSeconds - before.t) < 2, `at the place (${create.body.startPositionSeconds} vs ${before.t})`);
  } finally {
    reset();
    await player.close();
  }
});

test('a session a 410 already replaced (a 410 that named no reason: taken for a lapse), ended `access` late (its event after the replacement was made): the replacement plays on — one create, no second', { skip, timeout: 60_000 }, async () => {
  await asAlice();
  try {
    await player.play(106, 20);
    const a = await untilPlaying(player, 106, 20.3);
    const from = api.requests.length;
    // Its next report meets a 410 without a reason (an expiry as far as the player knows: #replaced records it).
    api.failNext('progress', 410, { error: 'session_expired', message: 'This playback session has ended. Start playback again.' });
    const b = await untilReplaced(a.sessionId, 'the replacement after the 410');
    api.push('session.ended', { sessionId: a.sessionId, reason: 'access', tokenRevoked: false });
    await sleep(3000);
    assert.equal(sessionPosts(from).length, 1, `one create (${sessionPosts(from).length})`);
    const st = await player.state();
    assert.equal(st.sessionId, b.sessionId, 'the replacement still plays');
    assert.equal(st.message, null);
  } finally {
    reset();
    await player.close();
  }
});

test('`features.pinRenewal`, re-read at each playback create: every create asks GET /server beside it — never before it (the create is not held for the answer) — so an admin\'s change of the renewal rule is followed from the next title on', { skip, timeout: 60_000 }, async () => {
  await asAlice();
  try {
    for (const itemId of [108, 109]) {
      const from = api.requests.length;
      await player.play(itemId, 20);
      await untilPlaying(player, itemId, 20.3);
      const reads = asked(from, 'server');
      assert.equal(reads.length, 1, `${itemId}: GET /server asked at its create (${reads.length})`);
      assert.equal(sessionPosts(from).length, 1, `${itemId}: one create`);
      await player.close();
    }
  } finally {
    reset();
    await player.close();
  }
});

test('`tokenRevoked: true` with no word on the PIN (the change was not to the profile itself) on a PIN-less profile: no create before auth is known — on the current server a silent re-authentication at once (`accessEndSignedOut`: a token is left to mint), on one without `signedOut` after the short grace for auth.revoked — then ONE create the server takes (never a create bound to meet a 401: as with `pinRequired: false`, for an end that says no more); never a GET /me probe first', { skip, timeout: 60_000 }, async () => {
  await asAlice();
  try {
    await player.play(110, 20);
    const a = await untilPlaying(player, 110, 20.3);
    const from = api.requests.length;
    api.endSession(a.sessionId, 'access'); // tokenRevoked: true, no pinRequired; the tokens deleted, then auth.revoked
    const b = await untilReplaced(a.sessionId);
    const posts = sessionPosts(from);
    assert.equal(posts.length, 1, `one create (${posts.length}: a refused one would show here)`);
    const mint = asked(from, 'auth/token');
    assert.ok(mint.length >= 1 && api.requests.indexOf(mint[0]) < api.requests.indexOf(posts[0]), 'the token minted again before the create');
    assert.equal(api.rows('create').find((row) => row.sessionId === b.sessionId)?.status, 200);
    assert.deepEqual(asked(from, 'me').map((row) => `${row.method} ${row.path}`), [], 'no GET /me probe (its 401 only led to the same mint)');
  } finally {
    reset();
    await player.close();
  }
});

test('on a device that is not playing: the profile plays on ANOTHER device when the admin sets its PIN — this device, on Home, hears that session\'s end (`pinRequired: true`) before auth.revoked and goes straight to the PIN pad: no GET /me, no silent POST /auth/token before it (main.js takes the end\'s hint)', { skip, timeout: 60_000 }, async () => {
  await asProfile('Parent');
  try {
    api.openSession(107); // another device of the profile plays
    const from = api.requests.length;
    api.setPin(10, '4321');
    await until(padUp, { timeout: 10_000, interval: 50, label: 'the PIN pad' });
    const padFrom = api.requests.length;
    assert.deepEqual([...asked(from, 'me', padFrom), ...asked(from, 'auth/token', padFrom)].map((row) => `${row.method} ${row.path}`), [], 'no /me probe, no silent refresh before the pad');
    for (const digit of '4321') await app.page.keyboard.press(digit);
    await app.page.keyboard.press('Enter');
    await until(async () => !(await padUp()), { timeout: 10_000, label: 'unlocked' });
  } finally {
    reset();
    api.setPin(10, null, { endSessions: false });
    await asAlice();
  }
});

// ── The race pinned deterministically: the dead token's 401 met before the end's words arrive ─────────────────────────────────
test('the end\'s words held back until a request of the playing session has met the dead token\'s 401 (and its mint is done), then session.ended and auth.revoked — ONE mint, ONE create, the film on a new session at its place', { skip, timeout: 60_000 }, async () => {
  await asAlice();
  const statuses = [];
  const orig = api.auth.override;
  let sid = null;
  api.auth.override = (req, res, url) => {
    if (sid && url.pathname.includes(sid)) {
      const writeHead = res.writeHead.bind(res);
      res.writeHead = (status, ...rest) => { statuses.push(status); return writeHead(status, ...rest); };
    }
    return orig(req, res, url);
  };
  try {
    await player.play(111, 20);
    const a = await untilPlaying(player, 111, 20.3);
    const before = await player.state();
    sid = a.sessionId;
    api.dropEvents(['session.ended', 'auth.revoked']);
    const from = api.requests.length;
    api.endSession(a.sessionId, 'access', { pinRequired: false }); // its tokens deleted; the words held back
    await until(() => statuses.includes(401), { timeout: 10_000, interval: 20, label: 'a request of the session met the dead token\'s 401' });
    await until(() => api.requests.slice(from).some((row) => row.method === 'POST' && row.path === '/api/media/v1/auth/token' && row.done), { timeout: 10_000, interval: 20, label: 'its mint done' });
    await sleep(200);
    api.dropEvents([]);
    api.push('session.ended', { sessionId: a.sessionId, reason: 'access', tokenRevoked: true, pinRequired: false });
    api.push('auth.revoked', { reason: 'profile' });
    const b = await untilReplaced(a.sessionId, 'the film on a new session');
    await sleep(2500); // a second mint or create would show here
    assert.equal(api.requests.slice(from).filter((row) => row.method === 'POST' && row.path === '/api/media/v1/auth/token').length, 1, 'one mint');
    assert.equal(sessionPosts(from).length, 1, 'one create');
    const create = api.rows('create').find((row) => row.sessionId === b.sessionId);
    assert.ok(Math.abs(create.body.startPositionSeconds - before.t) < 3, `at the place (${create.body.startPositionSeconds} vs ${before.t})`);
  } finally {
    api.auth.override = orig;
    reset();
    await player.close();
  }
});

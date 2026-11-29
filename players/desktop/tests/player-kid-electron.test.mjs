// The KID flow: a session the server ends `access` on a profile that needs a PIN, in real Electron against the in-process
// fake of the media API (tests/shell-fixtures/media-api.cjs), which publishes the end as the server does:
// `session.ended {access}` (with `tokenRevoked` on a server that reports it on the end and its 410; per bearer and with
// `pinRequired` on the current server, the fake's default), the profile's tokens deleted, then `auth.revoked {profile}`. On a
// server without `tokenRevoked` an immediate recreate is a certain 401 (the tokens are already gone): one doomed create before
// the PIN pad. So: halted with its frame and no card, nothing created before the PIN, the pad over the player, then exactly
// one create at the position — on a server whose end reports `tokenRevoked: true`, on one without the member (a short grace
// for auth.revoked), with `pinRequired: true` (the pad at once, whatever else is lost), and with auth.revoked lost (a bounded
// wait, then the auth flow started by the player — never a create known to meet a 401); the save-refused end (tokens kept, no
// auth.revoked) is made again at once when the server says so, after the grace when it does not. Also the 410 paths (a
// PATCH's and a progress report's 410 with `tokenRevoked`), the reload after a PIN and the two event orders (the reversed
// order, below). Each case is its own title. Needs ffmpeg for the synthetic media. (The non-PIN and `revoked` branches
// are tests/player-access-electron.test.mjs: a file of its own for `check:player`'s wall time.)
import test, { before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { openApp, playerPage, until, untilState, untilPlaying, sleep } from './shell-fixtures/player-wiring.mjs';

const require = createRequire(import.meta.url);
const { createMediaApi } = require('./shell-fixtures/media-api.cjs');

const api = createMediaApi();
const skip = api ? false : 'ffmpeg is needed to generate the synthetic test media';
let app;
let player;

before(async () => {
  if (skip) return;
  await api.start();
  // Every case unlocks the kid with its PIN and goes back to Alice: more profile tokens than the device's budget lets through
  // (burst 10, then one per 6 s), which this file does not test (tests/shell-accounts.test.cjs does).
  api.auth.tokenBudget = false;
  app = await openApp(api);
  player = playerPage(app.page);
});

after(async () => {
  if (app) await app.close();
  if (api) await api.stop();
});

/** The older server shapes these cases use (the fake is the current server — NEW_SERVER, every member on — by default). */
const ACCESS_REASON_SERVER = () => ({ ...api.OLD_SERVER, accessReason: true }); // the `access` end reason, no tokenRevoked
const TOKEN_REVOKED_SERVER = () => ({ ...api.OLD_SERVER, accessReason: true, tokenRevoked: true }); // the END's tokenRevoked, no pinRequired

function reset() {
  api.setContract(api.NEW_SERVER);
  api.dropEvents([]);
  api.releaseProgress();
  api.delays.patch = 0;
}

/** The kid (a PIN profile) active in the renderer, unlocked with its PIN as the picker's pad does. */
async function asKid() {
  await app.page.evaluate(async () => {
    const shell = window.snacks.shell;
    let kid = (await shell.getState()).profiles.find((p) => p.displayName === 'Kid');
    if (!kid) {
      await shell.signIn({ username: 'family', password: 'family-password', remember: false });
      kid = (await shell.getState()).profiles.find((p) => p.displayName === 'Kid');
    }
    const { session } = await import('/js/core/session.js');
    await session.activate(kid.key, '1234');
  });
  await app.page.waitForFunction(() => location.hash.startsWith('#/home') && !document.querySelector('#layer-modal .pin-pad'), null, { timeout: 20_000 });
}

/** Alice again (every other file plays as her). */
async function asAlice() {
  await app.page.evaluate(async () => {
    const alice = (await window.snacks.shell.getState()).profiles.find((p) => p.displayName === 'Alice');
    const { session } = await import('/js/core/session.js');
    if (alice) await session.activate(alice.key);
  }).catch(() => {});
}

const padUp = () => app.page.evaluate(() => Boolean(document.querySelector('#layer-modal .pin-pad')));
/** Every POST /playback/sessions that reached the server since `from` (a refused one too: its 401 is logged here). */
const sessionPosts = (from) => api.requests.slice(from).filter((row) => row.method === 'POST' && row.path === '/api/media/v1/playback/sessions');
/** The auth requests bound to fail before a pad: GET /me, POST /auth/token. */
const authAsks = (from, to = api.requests.length) => api.requests.slice(from, to).filter((row) => row.path === '/api/media/v1/me' || row.path === '/api/media/v1/auth/token');
/** Requests made of a dead session (its reports, its PATCHes, its playlists and segments) since `from`. */
const askedOf = (sessionId, from) => api.requests.slice(from).filter((row) => row.path.includes(`/playback/sessions/${sessionId}`));
/** The held picture: the element's frame kept (its position, or the poster a Direct Play halt leaves). */
const frameKept = () => app.page.evaluate(() => {
  const v = document.querySelector('video.player-video');
  return Boolean(v && (v.currentTime > 0 || v.getAttribute('poster')));
});

async function enterPin() {
  for (const digit of '1234') await app.page.keyboard.press(digit);
  await app.page.keyboard.press('Enter');
}

/** After the PIN: the film on a new session, ONE create (since `from`), at the held position, and nothing asked of the dead one. */
async function afterPin(a, before, from, slack = 1) {
  const entered = api.requests.length;
  await enterPin();
  const b = await untilState(player, (s) => s.sessionId && s.sessionId !== a.sessionId && s.firstFrame && !s.message, { timeout: 20_000, label: 'the film on a new session after the PIN' });
  await until(async () => !(await padUp()), { timeout: 5000, label: 'the pad gone' });
  const posts = sessionPosts(from);
  assert.equal(posts.length, 1, `exactly one create, after the PIN (${posts.length})`);
  const create = api.rows('create').find((row) => row.sessionId === b.sessionId);
  assert.ok(create && Math.abs(create.body.startPositionSeconds - before.t) < slack, `at the position (${create?.body.startPositionSeconds} vs ${before.t} ± ${slack})`);
  // The access change ended the old session — after the PIN nothing is asked of it (no reload meeting its 410).
  assert.deepEqual(askedOf(a.sessionId, entered).map((row) => `${row.method} ${row.path}`), [], 'nothing asked of the dead session after the PIN');
  return b;
}

/** The kid's title playing; the end; the pad over the player with nothing created; the PIN; ONE create at the position. */
async function kidAccessEnd(itemId, end, { holdMs = 2000 } = {}) {
  await player.play(itemId, 20);
  const a = await untilPlaying(player, itemId, 20.3);
  const from = api.requests.length;
  const before = await player.state();
  end(a.sessionId);
  await until(padUp, { timeout: 10_000, interval: 50, label: 'the PIN pad over the player' });
  // Twice the grace an older server gets (1 s): a create would have gone by now.
  await sleep(holdMs);
  const held = await player.state();
  assert.equal(sessionPosts(from).length, 0, 'no create before the PIN');
  assert.equal(held.message, null, 'no card under the pad');
  assert.equal(held.paused, true, 'held');
  assert.equal(held.sessionId, a.sessionId, 'nothing replaced it yet');
  assert.ok(await frameKept(), 'the frame kept');
  const b = await afterPin(a, before, from);
  return { a, b, from };
}

test('KID flow on a server whose end reports `tokenRevoked` (no per-bearer answer, no `pinRequired`): a PIN profile\'s session ended `access` with `tokenRevoked: true` (then the tokens deleted and auth.revoked {profile}, as that server publishes them) — halted with its frame and no card, nothing created before the PIN; the pad over the player; after the PIN exactly one create, at the position, and nothing asked of the dead session', { skip, timeout: 90_000 }, async () => {
  await asKid();
  api.setContract(TOKEN_REVOKED_SERVER());
  try {
    await kidAccessEnd(126, (id) => api.endSession(id, 'access'));
  } finally {
    reset();
    await player.close();
    await asAlice();
  }
});

test('KID flow on a server that sends the `access` end reason but no `tokenRevoked`: the same end, auth.revoked a moment behind it — the player waits its short grace for it, so still nothing is created before the PIN, one create after it, and the dead session is not reloaded after the PIN (auth.revoked during the grace is the end\'s)', { skip, timeout: 90_000 }, async () => {
  await asKid();
  api.setContract(ACCESS_REASON_SERVER());
  try {
    await kidAccessEnd(129, (id) => api.endSession(id, 'access'));
  } finally {
    reset();
    await player.close();
    await asAlice();
  }
});

test('KID flow, `pinRequired: true` with auth.revoked LOST: straight to the PIN pad — not after the 5 s wait — with no create, no GET /me and no silent POST /auth/token before it; after the PIN one create at the position', { skip, timeout: 90_000 }, async () => {
  await asKid();
  api.dropEvents(['auth.revoked']);
  try {
    await player.play(131, 20);
    const a = await untilPlaying(player, 131, 20.3);
    const before = await player.state();
    const from = api.requests.length;
    const ended = Date.now();
    api.endSession(a.sessionId, 'access', { pinRequired: true });
    await until(padUp, { timeout: 10_000, interval: 50, label: 'the PIN pad' });
    const padAt = Date.now() - ended;
    const padFrom = api.requests.length;
    assert.ok(padAt < 900, `at once: the server said the profile needs its PIN (${padAt} ms; an end that does not say waits 1 s or 5 s)`);
    assert.equal(sessionPosts(from).length, 0, 'no create before the pad');
    assert.deepEqual(authAsks(from, padFrom).map((row) => `${row.method} ${row.path}`), [], 'no /me probe, no silent refresh before the pad');
    assert.equal((await player.state()).message, null, 'no card');
    await afterPin(a, before, from);
  } finally {
    reset();
    await player.close();
    await asAlice();
  }
});

test('KID flow, auth.revoked lost (`tokenRevoked: true` alone says the token is gone; the end says nothing of the PIN), on a server without `signedOut`: no create AT ALL — the bounded wait (5 s), then the player starts the auth flow itself and the PIN pad comes through it (the stricter behaviour); a seek during the wait is refused (the dead session); after the PIN one create at the held position, no card. On the current server (`accessEndSignedOut`: such an end leaves a token to mint) the pad at once, no wait', { skip, timeout: 90_000 }, async () => {
  await asKid();
  api.setContract(api.NO_SIGNED_OUT_SERVER);
  api.dropEvents(['auth.revoked']);
  try {
    await player.play(130, 20);
    const a = await untilPlaying(player, 130, 20.3);
    const before = await player.state();
    const from = api.requests.length;
    const ended = Date.now();
    api.endSession(a.sessionId, 'access');
    await sleep(1000);
    await player.seekTo(before.t + 30); // refused while the dead session waits for its auth
    await sleep(1000);
    assert.equal(sessionPosts(from).length, 0, 'no create in the wait (the token is known gone)');
    const held = await player.state();
    assert.equal(held.message, null, 'no card');
    assert.ok(await frameKept(), 'the frame kept');
    await until(padUp, { timeout: 15_000, interval: 50, label: 'the PIN pad (the auth flow the player started)' });
    const padAt = Date.now() - ended;
    // Under load another request's 401 may bring the pad sooner through the shell's auth-required (the same flow, and still
    // no create); with nothing else asked, it is the player's bounded wait that ended.
    const others = api.requests.slice(from).filter((row) => !row.path.endsWith('/events'));
    if (others.length === 0) assert.ok(padAt >= 4500, `not before the bound (5 s): ${padAt} ms`);
    assert.equal(sessionPosts(from).length, 0, 'no create before the PIN — none bound to meet a 401');
    await afterPin(a, before, from);
    // The current server: the same end (its auth.revoked lost) is one that leaves a token to mint — the pad at once.
    reset();
    await player.close();
    api.dropEvents(['auth.revoked']);
    await player.play(131, 20);
    const c = await untilPlaying(player, 131, 20.3);
    const cBefore = await player.state();
    const cFrom = api.requests.length;
    const cEnded = Date.now();
    api.endSession(c.sessionId, 'access');
    await until(padUp, { timeout: 5000, interval: 25, label: 'the current server: the pad' });
    assert.ok(Date.now() - cEnded < 900, `the current server: at once (${Date.now() - cEnded} ms; the wait is 5 s)`);
    assert.equal(sessionPosts(cFrom).length, 0, 'the current server: no create before the PIN');
    await afterPin(c, cBefore, cFrom);
  } finally {
    reset();
    await player.close();
    await asAlice();
  }
});

test('KID flow, the save-refused `access` end (its title out of the profile\'s view, nothing about the profile changed: tokens kept, no auth.revoked): on a server that sends `tokenRevoked` (`tokenRevoked: false`) the create goes at once; on one without the member after the short grace — no pad, no card, at the position either way', { skip, timeout: 90_000 }, async () => {
  await asKid();
  try {
    for (const [itemId, contract, atOnce] of [[140, TOKEN_REVOKED_SERVER(), true], [141, api.NEW_SERVER, true], [155, ACCESS_REASON_SERVER(), false]]) {
      api.setContract(contract);
      await player.play(itemId, 20);
      const a = await untilPlaying(player, itemId, 20.3);
      const before = await player.state();
      const ended = Date.now();
      api.endSession(a.sessionId, 'access', { tokenRevoked: false });
      const b = await untilState(player, (s) => s.sessionId && s.sessionId !== a.sessionId && s.firstFrame && !s.message, { timeout: 20_000, label: `${itemId}: the replacement` });
      const create = api.rows('create').find((row) => row.sessionId === b.sessionId);
      assert.ok(Math.abs(create.body.startPositionSeconds - before.t) < 2, `${itemId}: at the position (${create.body.startPositionSeconds} vs ${before.t})`);
      assert.equal(await padUp(), false, `${itemId}: no PIN pad`);
      if (atOnce) assert.ok(create.at - ended < 1000, `${itemId}: at once — the server said the token lives (${create.at - ended} ms)`);
      else assert.ok(create.at - ended >= 900, `${itemId}: after the grace for an auth.revoked that never came (${create.at - ended} ms)`);
      await player.close();
      reset();
    }
  } finally {
    reset();
    await player.close();
    await asAlice();
  }
});

test('a PIN profile\'s PATCH in flight when the access change ends its session meets `410 {access, tokenRevoked: true, pinRequired: true}` (its bearer died meanwhile: the per-bearer `tokenRevoked`) — with session.ended and auth.revoked both lost, that 410 alone brings the pad at once, nothing created before the PIN; one create after it', { skip, timeout: 90_000 }, async () => {
  await asKid();
  api.dropEvents(['session.ended', 'auth.revoked']);
  try {
    await player.play(145, 20); // a title whose audio tracks are AC-3 (Direct Stream): an audio pick is a PATCH
    const a = await untilPlaying(player, 145, 20.3);
    const from = api.requests.length;
    api.delays.patch = 1500;
    // A PATCH, held 1.5 s by the server after its auth gate (the pick's own wait ends under the pad: not this case's).
    player.pickTrack('Audio', 'French').catch(() => {});
    await until(() => api.rows('patch', a.sessionId).length > 0, { timeout: 8000, label: 'the PATCH on its way' });
    api.endSession(a.sessionId, 'access', { pinRequired: true });
    await until(() => api.rows('patch', a.sessionId)[0]?.status === 410, { timeout: 8000, label: 'its 410' });
    await until(padUp, { timeout: 5000, interval: 50, label: 'the pad from the PATCH\'s 410' });
    assert.equal(sessionPosts(from).length, 0, 'no create before the PIN (a 1 s grace and a create bound to meet a 401 without the 410\'s word)');
    // Nothing of auth asked before the pad — no silent POST /auth/token, no GET /me (the shell read the 410).
    assert.deepEqual(authAsks(from).map((row) => `${row.method} ${row.path}`), [], 'no auth request before the pad');
    api.delays.patch = 0;
    // The held place: where the picture stopped at the 410 — the PATCH's position plus what played while the server held it
    // (1.5 s; the halted Direct Stream element reads 0).
    await afterPin(a, { t: api.rows('patch', a.sessionId)[0].body.positionSeconds + 1 }, from, 1.6);
  } finally {
    reset();
    await player.close();
    await asAlice();
  }
});

test('the same through a progress report in flight (held by the server after its auth gate): its `410 {access, tokenRevoked: true, pinRequired: true}` reaches the player through the reporter — the pad at once, no create before the PIN, one after', { skip, timeout: 90_000 }, async () => {
  await asKid();
  api.dropEvents(['session.ended', 'auth.revoked']);
  try {
    await player.play(133, 20);
    const a = await untilPlaying(player, 133, 20.3);
    const before = await player.state();
    const from = api.requests.length;
    api.holdProgress(20_000);
    await player.toggle(); // a pause: its report goes at once, and is held
    await until(() => api.rows('progress', a.sessionId).some((row) => row.held), { timeout: 8000, label: 'a report held' });
    api.endSession(a.sessionId, 'access', { pinRequired: true });
    api.releaseProgress();
    await until(padUp, { timeout: 8000, interval: 50, label: 'the pad from the report\'s 410' });
    assert.equal(sessionPosts(from).length, 0, 'no create before the PIN');
    // Nothing of auth asked before the pad — no silent POST /auth/token, no GET /me (the shell read the 410).
    assert.deepEqual(authAsks(from).map((row) => `${row.method} ${row.path}`), [], 'no auth request before the pad');
    // The held place: what the held report carried.
    await afterPin(a, { t: api.rows('progress', a.sessionId).filter((row) => row.held).at(-1)?.body.positionSeconds ?? before.t }, from);
  } finally {
    reset();
    await player.close();
    await asAlice();
  }
});

test('on a server whose 410 says the END\'s `tokenRevoked` (no per-bearer answer), the end\'s event lost: auth.revoked brings the pad, the PIN reloads the same session, whose first report meets `410 {access, tokenRevoked: true}` — taken for the change the PIN just answered: one create at once, no second pad', { skip, timeout: 90_000 }, async () => {
  await asKid();
  api.setContract(TOKEN_REVOKED_SERVER());
  api.dropEvents(['session.ended']);
  try {
    await player.play(134, 20);
    const a = await untilPlaying(player, 134, 20.3);
    const from = api.requests.length;
    api.endSession(a.sessionId, 'access');
    await until(padUp, { timeout: 10_000, interval: 50, label: 'the pad (auth.revoked)' });
    assert.equal(sessionPosts(from).length, 0, 'no create before the PIN');
    const entered = Date.now();
    await enterPin();
    const b = await untilState(player, (s) => s.sessionId && s.sessionId !== a.sessionId && s.firstFrame && !s.message, { timeout: 20_000, label: 'the new session' });
    const create = api.rows('create').find((row) => row.sessionId === b.sessionId);
    const refused = api.rows('progress', a.sessionId).find((row) => row.status === 410 && row.at >= entered);
    assert.ok(refused, 'the reload\'s report met the 410 (the precondition)');
    assert.ok(create.at - refused.answeredAt < 1000, `made at once after that 410 (${create.at - refused.answeredAt} ms): the access was just renewed`);
    assert.equal(sessionPosts(from).length, 1, 'one create');
    await until(async () => !(await padUp()), { timeout: 5000, label: 'the pad gone' });
    await sleep(1500);
    assert.equal(await padUp(), false, 'no second pad');
    assert.equal(sessionPosts(from).length, 1, 'still one create');
  } finally {
    reset();
    await player.close();
    await asAlice();
  }
});

test('the event order reversed (auth.revoked BEFORE session.ended {access}, both at once): the end behind auth.revoked is still handed over — the stream is drained, not cut, before the PIN pad — so the hold is the end\'s: after the PIN ONE create at the position, nothing asked of the dead session (no reload meeting its 410 first), no card', { skip, timeout: 90_000 }, async () => {
  await asKid();
  try {
    await player.play(135, 20);
    const a = await untilPlaying(player, 135, 20.3);
    const before = await player.state();
    const from = api.requests.length;
    api.endSession(a.sessionId, 'access', { silent: true, pinRequired: true }); // the tokens and auth.revoked …
    api.push('session.ended', { sessionId: a.sessionId, reason: 'access', tokenRevoked: true, pinRequired: true }); // … then the end
    await until(padUp, { timeout: 10_000, interval: 50, label: 'the pad (auth.revoked first)' });
    await sleep(1000);
    assert.equal(sessionPosts(from).length, 0, 'no create before the PIN');
    const entered = api.requests.length;
    await enterPin();
    const b = await untilState(player, (s) => s.sessionId && s.sessionId !== a.sessionId && s.firstFrame && !s.message, { timeout: 20_000, label: 'the film on a new session after the PIN' });
    assert.equal(sessionPosts(from).length, 1, 'one create, after the PIN');
    assert.deepEqual(askedOf(a.sessionId, entered).map((row) => `${row.method} ${row.path}`), [], 'nothing asked of the dead session after the PIN');
    const create = api.rows('create').find((row) => row.sessionId === b.sessionId);
    assert.ok(Math.abs(create.body.startPositionSeconds - before.t) < 1, `at the position (${create.body.startPositionSeconds} vs ${before.t})`);
  } finally {
    reset();
    await player.close();
    await asAlice();
  }
});

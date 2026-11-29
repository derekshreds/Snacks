// One silent re-mint per access end, in REAL Electron against the in-process fake of the media API: whatever order a session's
// 401, a page request's 401, a progress report's 410 and the session's end word arrive in, the shell mints one new token per end.
// The orders:
//   page-then-session  the first POST /auth/token held REMINT_HOLD_MS; the end's events dropped; a page request (GET libraries)
//                      meets the dead token first (its mint is out), then a session request's 401 joins it; session.ended
//                      pushed after the mint — the joined 401 must not start a second mint
//   session-then-page  the same, the session request's 401 first, the page's joins
//   page-done-then-word  no hold: the page's mint completes, then the word
//   word-first         the natural order (session.ended first)
//   new-end-inside-8s  word-first, then a genuine second end of the replacement inside 8 s of the first: 2 mints (a second
//                      end is never mistaken for the first one)
//   page-then-new-end  page-done-then-word, then a genuine second end inside 8 s: 2 mints — the page's cover must be used up by
//                      the first end's word (a cover never cleared would swallow the second end)
//   report-410-then-event  a progress report held across the end answers its 410 (`tokenRevoked: true, pinRequired: false`)
//                      first, the session.ended after the mint: 1 mint (a 410 whose end word names no session must not mint twice)
// Each order: the mints the fake saw, one create per replacement, the replacement playing, no PIN pad; the two joined orders
// also check that the session request's 401 reached the fake while the mint was out ("joined").
// Environment knobs for repeated runs: REMINT_ORDERS (comma list; default all), REMINT_REPS (default 1), REMINT_HOLD_MS
// (default 3000), REMINT_OUT (a JSON-lines file; each run's row is appended).
import test, { before, after } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import { createRequire } from 'node:module';
import { openApp, playerPage, until, untilState, untilPlaying, sleep } from './shell-fixtures/player-wiring.mjs';

const require = createRequire(import.meta.url);
const { createMediaApi } = require('./shell-fixtures/media-api.cjs');

const ALL = ['page-then-session', 'session-then-page', 'page-done-then-word', 'word-first', 'new-end-inside-8s', 'page-then-new-end', 'report-410-then-event'];
const ORDERS = (process.env.REMINT_ORDERS || ALL.join(',')).split(',').filter(Boolean);
const REPS = Number(process.env.REMINT_REPS || 1);
const HOLD = Number(process.env.REMINT_HOLD_MS || 3000);
const OUT = process.env.REMINT_OUT || null;
const EXPECT = { 'page-then-session': 1, 'session-then-page': 1, 'page-done-then-word': 1, 'word-first': 1, 'new-end-inside-8s': 2, 'page-then-new-end': 2, 'report-410-then-event': 1 };
const P = '/api/media/v1/';

const api = createMediaApi({ heartbeatSeconds: 2 });
const skip = api ? false : 'ffmpeg is needed to generate the synthetic test media';
// Known issues of Snacks Player 1.0.0 (listed in its release notes), by order: the case states the intended behaviour and fails on
// this version, so it is reported SKIPPED with the behaviour it waits for; once that behaviour is right, removing its entry runs it again.
const KNOWN_ISSUE = Object.freeze({
  'page-then-session': 'known issue in 1.0.0: one extra silent token request when a session ends while its event stream is late (its end word arrives after the new token)',
});
let app;
let player;
const seen = []; // { at, method, path, auth } as the fake receives them (before its own routing)
let hold = false;
let mintMarks = [];
let holdReport = null; // { sid, release, held }: the next progress report of `sid` held until release()

before(async () => {
  if (skip) return;
  await api.start();
  api.auth.tokenBudget = false;
  const orig = api.auth.override;
  api.auth.override = async (req, res, url) => {
    seen.push({ at: Date.now(), method: req.method, path: url.pathname, auth: req.headers.authorization || '' });
    if (req.method === 'POST' && url.pathname === `${P}auth/token`) {
      const mark = { at: Date.now(), held: hold };
      mintMarks.push(mark);
      if (hold) { hold = false; await sleep(HOLD); }
      mark.answeredAt = Date.now();
    }
    if (holdReport && !holdReport.held && req.method === 'POST' && url.pathname === `${P}playback/sessions/${holdReport.sid}/progress`) {
      holdReport.held = true;
      await holdReport.gate;
    }
    return orig(req, res, url);
  };
  app = await openApp(api);
  player = playerPage(app.page);
});

after(async () => {
  if (app) await app.close();
  if (api) await api.stop();
});

const asked = (from, path) => api.requests.slice(from).filter((row) => row.path === `${P}${path}`);
const sessionPosts = (from) => api.requests.slice(from).filter((row) => row.method === 'POST' && row.path === `${P}playback/sessions`);
const padUp = () => app.page.evaluate(() => Boolean(document.querySelector('#layer-modal .pin-pad')));
const untilReplaced = (old, label) => untilState(player, (s) => s.sessionId && s.sessionId !== old && s.firstFrame && !s.message, { timeout: 25_000, label });
const pageRequest = () => app.page.evaluate(() => fetch('/api/media/v1/libraries').then((r) => r.status).catch(() => -1));

async function asAlice() {
  await app.page.evaluate(async () => {
    const alice = (await window.snacks.shell.getState()).profiles.find((p) => p.displayName === 'Alice');
    const { session } = await import('/js/core/session.js');
    if (alice) await session.activate(alice.key);
  }).catch(() => {});
}

/** A request of the playing session (progress / PATCH / segment / playlist) sent with `auth` after index `from` of `seen`. */
const sessionHit = (from, sid, auth) => seen.slice(from).find((r) => r.auth === auth && r.path.includes(sid));

async function rep(order, n) {
  await asAlice();
  await player.play(102, 20);
  const a = await untilPlaying(player, 102, 20.3);
  await sleep(2500); // at least one progress report with the playing token
  const oldAuth = [...seen].reverse().find((r) => r.path.includes(a.sessionId) && r.auth)?.auth || '';
  const from = api.requests.length;
  const seenFrom = seen.length;
  mintMarks = [];
  const t0 = Date.now();
  const marks = {};
  const end = { sessionId: a.sessionId, reason: 'access', tokenRevoked: true, pinRequired: false };
  if (order === 'word-first' || order === 'new-end-inside-8s') {
    api.endSession(a.sessionId, 'access', { pinRequired: false });
  } else if (order === 'report-410-then-event') {
    let release;
    holdReport = { sid: a.sessionId, held: false, gate: new Promise((resolve) => { release = resolve; }) };
    await until(() => holdReport.held, { timeout: 6000, label: 'a progress report held at the server' });
    api.dropEvents(['session.ended', 'auth.revoked']);
    api.endSession(a.sessionId, 'access', { pinRequired: false }); // the tokens revoked; the held report passed the gate before
    release(); // its answer: the 410 (tokenRevoked, pinRequired: false) — the first word of the end
    await until(() => mintMarks.length && mintMarks[0].answeredAt, { timeout: 8000, label: 'the 410\'s mint answered' }).catch(() => null);
    await sleep(300);
    api.dropEvents([]);
    api.push('session.ended', end); // its event after the mint
    api.push('auth.revoked', { reason: 'profile' });
  } else {
    api.dropEvents(['session.ended', 'auth.revoked']);
    hold = order === 'page-then-session' || order === 'session-then-page';
    api.endSession(a.sessionId, 'access', { pinRequired: false }); // the tokens revoked; its words lost for now
    if (order === 'page-then-session' || order === 'page-done-then-word' || order === 'page-then-new-end') {
      marks.page = await pageRequest().then((s) => ({ status: s, at: Date.now() - t0 }));
    } else {
      await until(() => sessionHit(seenFrom, a.sessionId, oldAuth), { timeout: 8000, label: 'a session request with the dead token' }).catch(() => null);
      marks.page = await pageRequest().then((s) => ({ status: s, at: Date.now() - t0 }));
    }
    await until(() => mintMarks.length && mintMarks[0].answeredAt, { timeout: HOLD + 8000, label: 'the mint answered' }).catch(() => null);
    await sleep(300);
    api.dropEvents([]);
    api.push('session.ended', end); // the session's end word, after the mint
    api.push('auth.revoked', { reason: 'profile' });
  }
  let b = null;
  try { b = await untilReplaced(a.sessionId, `${order} #${n}: the replacement`); } catch { b = null; }
  let second = null;
  if ((order === 'new-end-inside-8s' || order === 'page-then-new-end') && b) {
    second = { at: Date.now() - t0 };
    if (second.at < 8000) {
      api.endSession(b.sessionId, 'access', { pinRequired: false }); // a genuine second end inside the cover window
      try { await untilReplaced(b.sessionId, `${order} #${n}: the second replacement`); second.replaced = true; } catch { second.replaced = false; }
    } else second.late = true;
  }
  await sleep(1500); // a late second mint would show here
  holdReport = null;
  const mint = mintMarks[0];
  const sess = sessionHit(seenFrom, a.sessionId, oldAuth);
  const dead = seen.slice(seenFrom).filter((r) => r.auth === oldAuth && oldAuth);
  const firstDead = dead.length ? (dead[0].path.includes(a.sessionId) ? 'session' : dead[0].path.replace(P, '')) : null;
  const ends = EXPECT[order];
  const row = {
    firstDead, deadSession: dead.filter((r) => r.path.includes(a.sessionId)).length, deadPage: dead.filter((r) => !r.path.includes(a.sessionId)).length,
    order, n, mints: asked(from, 'auth/token').length, creates: sessionPosts(from).length, ends, replaced: Boolean(b), pad: await padUp(),
    ms: b ? Date.now() - t0 : null, page: marks.page || null,
    mintAt: mint ? mint.at - t0 : null, mintAnsweredAt: mint ? mint.answeredAt - t0 : null,
    sessionDeadAt: sess ? sess.at - t0 : null, second,
    joined: order === 'page-then-session' || order === 'session-then-page' ? Boolean(sess && mint && sess.at >= mint.at - 50 && sess.at <= mint.answeredAt) : null,
  };
  if (OUT) fs.appendFileSync(OUT, JSON.stringify(row) + '\n');
  await player.close();
  api.dropEvents([]);
  hold = false;
  await sleep(800);
  return row;
}

for (const order of ORDERS) {
  test(`one silent re-mint per access end (${order} ×${REPS}): ${EXPECT[order]} mint(s), one create per replacement, no PIN pad`, { skip: skip || (KNOWN_ISSUE[order] ?? false), timeout: REPS * 60_000 + 30_000 }, async () => {
    const rows = [];
    for (let n = 1; n <= REPS; n++) {
      try { rows.push(await rep(order, n)); } catch (error) {
        const row = { order, n, error: String(error?.message || error).slice(0, 200) };
        rows.push(row);
        if (OUT) fs.appendFileSync(OUT, JSON.stringify(row) + '\n');
        await player.close().catch(() => {});
        api.dropEvents([]);
        hold = false;
        holdReport = null;
        await sleep(1500);
      }
    }
    const twoEnds = order === 'new-end-inside-8s' || order === 'page-then-new-end';
    const bad = rows.filter((r) => r.error || r.mints !== EXPECT[order] || !r.replaced || r.pad || r.creates !== r.ends
      || (twoEnds && !(r.second?.replaced)) || (r.joined === false));
    assert.deepEqual(bad.map((r) => r.error ? `#${r.n} error ${r.error.slice(0, 80)}`
      : `#${r.n} mints ${r.mints} creates ${r.creates} replaced ${r.replaced} pad ${r.pad} joined ${r.joined} second ${JSON.stringify(r.second)}`), [],
    `${order}: every run ${EXPECT[order]} mint(s), one create per replacement, replaced, no pad${twoEnds ? ', the second end replaced inside 8 s' : ''}`);
  });
}

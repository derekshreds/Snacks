// Subtitles the server serves (styled ASS, VobSub / DVB burn-in), in real Electron against
// the in-process fake of the media API (tests/shell-fixtures/media-api.cjs titles 171, 172):
//   a styled ASS track is drawn by libass (JASSUB in a worker, renderer/js/player/ass-renderer.js) with the session's fonts:
//   the sign appears where the script puts it (the picture differs at the top centre only with it on), the WebVTT overlay
//   stays empty; an unstyled ASS track shows as WebVTT with the viewer's own appearance; off clears libass's canvas ·
//   image tracks are offered by what the server lists — PGS, VobSub and DVB are burned in (a transcode, "Burned in"), a
//   format the server cannot burn (XSUB) answers 422 with the server's sentence and the panel stays on what plays; there is
//   no "not supported" mark of the player's own.
// Needs ffmpeg for the synthetic media.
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
  app = await openApp(api);
  player = playerPage(app.page);
});

after(async () => {
  if (app) await app.close();
  if (api) await api.stop();
});

/** The subtitle rows of the Audio & Subtitles panel ({ label, hint, checked }). */
async function subtitleRows() {
  await app.page.evaluate(() => import('/js/player/player.js').then((m) => m.getPlayer().h.openTracks(document.querySelector('.player-bottom button[aria-label="Audio and subtitles"]') ?? document.body)));
  const rows = await until(() => app.page.evaluate(() => {
    const options = [...document.querySelectorAll('section[aria-label="Subtitles"] .player-option')].filter((o) => !o.closest('[data-closing], [inert]'));
    return options.length ? options.map((o) => ({ label: o.querySelector('.player-option-label')?.textContent.trim() ?? o.textContent.trim(), hint: o.querySelector('.player-option-hint')?.textContent.trim() ?? null, checked: o.getAttribute('aria-checked') === 'true' })) : null;
  }), { timeout: 5000, label: 'the Subtitles section' });
  await app.page.evaluate(() => import('/js/player/ui/popover.js').then((m) => m.closePlayerPopover()));
  await until(() => app.page.evaluate(() => !document.querySelector('.player-option')), { timeout: 3000, label: 'the panel gone' });
  return rows;
}

/** Mean absolute difference (0–255) of two PNG screenshots' pixels inside `box` (fractions of the frame), via a canvas. */
async function regionDiff(a, b, box) {
  return app.page.evaluate(async ([pa, pb, r]) => {
    const load = (b64) => new Promise((resolve, reject) => { const img = new Image(); img.onload = () => resolve(img); img.onerror = reject; img.src = `data:image/png;base64,${b64}`; });
    const [ia, ib] = await Promise.all([load(pa), load(pb)]);
    const w = ia.naturalWidth;
    const h = ia.naturalHeight;
    const pixels = (img) => {
      const c = new OffscreenCanvas(w, h);
      const g = c.getContext('2d');
      g.drawImage(img, 0, 0);
      return g.getImageData(Math.round(r.x * w), Math.round(r.y * h), Math.round(r.w * w), Math.round(r.h * h)).data;
    };
    const da = pixels(ia);
    const db = pixels(ib);
    let sum = 0;
    for (let i = 0; i < da.length; i += 4) sum += Math.abs(da[i] - db[i]) + Math.abs(da[i + 1] - db[i + 1]) + Math.abs(da[i + 2] - db[i + 2]);
    return sum / (da.length / 4) / 3;
  }, [a.toString('base64'), b.toString('base64'), box]);
}

const shot = () => app.page.screenshot({ type: 'png' });

test('a styled ASS track is drawn by libass with the session\'s fonts — the sign at the top centre, nothing in the WebVTT overlay; an unstyled one is WebVTT; off clears it', { skip, timeout: 90_000 }, async () => {
  try {
    await player.play(172, 20);
    await untilPlaying(player, 172, 20.3);
    await player.toggle(); // the same frame for every picture
    await untilState(player, (s) => s.paused, { label: 'paused' });
    // The controls show on a pause and stay: wait until their fade-in is over, so every shot has them alike.
    await until(() => app.page.evaluate(() => {
      const chrome = document.querySelector('.player-chrome');
      return Boolean(chrome) && getComputedStyle(chrome).opacity === '1' && !(chrome.getAnimations?.() ?? []).some((a) => a.playState === 'running');
    }), { timeout: 10_000, label: 'the controls settled' });
    const plain = await shot();
    await player.pickSubtitleId('ass1'); // (the server labels by language: both English tracks read "English…")
    await untilState(player, (s) => s.subtitleId === 'ass1', { label: 'Signs chosen' });
    await until(() => app.page.evaluate(() => globalThis.snacksPlayerDebug.state.assSubtitles === true), { timeout: 20_000, label: 'libass drawing' });
    const canvas = await app.page.evaluate(() => {
      const c = document.querySelector('canvas.JASSUB');
      return c ? { w: c.clientWidth, h: c.clientHeight } : null;
    });
    assert.ok(canvas && canvas.w > 0 && canvas.h > 0, `libass's canvas over the video (${JSON.stringify(canvas)})`);
    assert.ok(api.rows('ass').length >= 1, 'the script fetched');
    assert.equal(api.rows('font').length, (await app.page.evaluate(() => fetch(globalThis.snacksPlayerDebug.state.session.subtitleFontsUrl).then((r) => r.json()))).fonts.length, 'every font of the list fetched');
    const vttText = await app.page.evaluate(() => document.querySelector('.player-subs')?.textContent.trim() ?? '');
    assert.equal(vttText, '', 'the WebVTT overlay shows nothing');
    const signed = await until(async () => {
      const picture = await shot();
      return (await regionDiff(plain, picture, { x: 0.3, y: 0.02, w: 0.4, h: 0.16 })) > 4 ? picture : null;
    }, { timeout: 15_000, interval: 500, label: 'the sign drawn at the top centre' });
    const below = await regionDiff(plain, signed, { x: 0.05, y: 0.62, w: 0.4, h: 0.12 });
    assert.ok(below < 2, `nothing drawn where the script has no line (${below.toFixed(2)})`);
    // Off: the canvas goes.
    await player.pickSubtitleId('off');
    await until(() => app.page.evaluate(() => !document.querySelector('canvas.JASSUB')), { timeout: 5000, label: 'libass cleared' });
    // The unstyled ASS track: the WebVTT, with the viewer's appearance.
    await player.pickSubtitleId('ass2');
    await until(() => app.page.evaluate(() => document.querySelector('.player-subs')?.textContent.includes('Hello')), { timeout: 10_000, label: 'the WebVTT cue' });
    assert.equal(await app.page.evaluate(() => Boolean(document.querySelector('canvas.JASSUB'))), false);
  } finally {
    await player.close();
  }
});

test('image subtitles are what the server lists: VobSub burned in (a transcode, "Burned in"); XSUB, which it cannot burn, answers with its own sentence and the panel stays on what plays', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(171, 20);
    const a = await untilPlaying(player, 171, 20.3);
    const rows = await subtitleRows();
    const labels = rows.map((row) => row.label);
    for (const label of ['English (PGS)', 'English (VobSub)', 'French (DVB)', 'German (XSUB)']) assert.ok(labels.some((text) => text.startsWith(label)), `${label} offered (${labels.join(' | ')})`);
    assert.ok(rows.filter((row) => /\((PGS|VobSub|DVB|XSUB)\)/.test(row.label)).every((row) => row.hint === 'Burned in'), 'every image track offered alike: no mark of the player\'s own');
    assert.ok(!rows.some((row) => /not supported/i.test(`${row.label} ${row.hint ?? ''}`)));
    await player.pickSubtitleId('vob1');
    const patch = await until(() => api.rows('patch', a.sessionId).find((row) => row.body?.subtitleId === 'vob1'), { timeout: 8000, label: 'the burn-in PATCH' });
    assert.equal(patch.status, 200);
    await untilState(player, (s) => s.method === 'transcode' && s.subtitleId === 'vob1' && s.elementPlaying, { timeout: 15_000, label: 'VobSub burned in' });
    await player.pickSubtitleId('xsub1');
    const refused = await until(() => api.rows('patch', a.sessionId).find((row) => row.body?.subtitleId === 'xsub1'), { timeout: 8000, label: 'the XSUB PATCH' });
    assert.equal(refused.status, 422);
    const toast = await until(() => app.page.evaluate(() => [...document.querySelectorAll('.toast, [role="status"]')].map((el) => el.textContent.trim()).find((text) => /burned in/i.test(text)) ?? null), { timeout: 5000, label: 'the server\'s sentence' });
    assert.match(toast, /cannot be burned in on this server/);
    const st = await player.state();
    assert.equal(st.subtitleId, 'vob1', 'still the VobSub track');
  } finally {
    await player.close();
  }
});

/** The JASSUB canvas on screen now, marked so a later one (a new libass instance) can be told from it. */
const markCanvas = () => app.page.evaluate(() => {
  const c = document.querySelector('canvas.JASSUB');
  if (c) c.dataset.seen = '1';
  return Boolean(c);
});
const freshCanvas = () => app.page.evaluate(() => Boolean(document.querySelector('canvas.JASSUB:not([data-seen])')) && globalThis.snacksPlayerDebug.state.assSubtitles === true);

test('an ASS track switched to another ASS track while playing: libass draws the second script, the first one is gone', { skip, timeout: 90_000 }, async () => {
  try {
    await player.play(172, 30);
    await untilPlaying(player, 172, 30.3);
    await player.pickSubtitleId('ass1');
    await until(() => app.page.evaluate(() => globalThis.snacksPlayerDebug.state.assSubtitles === true && Boolean(document.querySelector('canvas.JASSUB'))), { timeout: 20_000, label: 'libass drawing the first script' });
    await markCanvas();
    const asked = api.rows('ass').length;
    await player.pickSubtitleId('ass3'); // while playing
    await until(() => api.rows('ass').slice(asked).some((row) => row.path.endsWith('/ass3.ass')), { timeout: 10_000, label: 'the second script fetched' });
    await until(freshCanvas, { timeout: 20_000, label: 'libass drawing the second script' });
    assert.equal(await app.page.evaluate(() => document.querySelectorAll('canvas.JASSUB').length), 1, 'one renderer: the first one ended');
    // The same paused frame with the second script, then with none: only the second script's place differs.
    await player.toggle();
    await untilState(player, (st) => st.paused, { label: 'paused' });
    // libass draws a paused picture on demand (ass-renderer.js paintNow): the sign is on screen once a shot shows it.
    const second = await until(async () => {
      const picture = await shot();
      await player.pickSubtitleId('off');
      await until(() => app.page.evaluate(() => !document.querySelector('canvas.JASSUB')), { timeout: 5000, label: 'libass cleared' });
      const plain = await shot();
      const left = await regionDiff(plain, picture, { x: 0.02, y: 0.38, w: 0.45, h: 0.24 });
      if (left > 4) return { picture, plain, left };
      await player.pickSubtitleId('ass3'); // drawn too late for that shot: draw it again
      await until(freshCanvas, { timeout: 20_000, label: 'libass drawing the second script again' });
      await markCanvas();
      return null;
    }, { timeout: 40_000, interval: 300, label: 'the second script\'s sign on a paused frame' });
    const topCentre = await regionDiff(second.plain, second.picture, { x: 0.3, y: 0.02, w: 0.4, h: 0.16 });
    assert.ok(second.left > 4, `the second script's sign at the left (${second.left.toFixed(2)})`);
    assert.ok(topCentre < 2, `nothing of the first script at the top centre (${topCentre.toFixed(2)})`);
  } finally {
    await player.close();
  }
});

test('libass that cannot start (no worker here): the styled track shows as its WebVTT, nothing left behind', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(172, 20);
    await untilPlaying(player, 172, 20.3);
    await app.page.evaluate(() => { globalThis.__Worker = globalThis.Worker; globalThis.Worker = undefined; });
    await player.pickSubtitleId('ass1');
    await until(() => app.page.evaluate(() => document.querySelector('.player-subs')?.textContent.includes('Hello')), { timeout: 15_000, label: 'the track\'s WebVTT cue' });
    const st = await app.page.evaluate(() => ({ ass: globalThis.snacksPlayerDebug.state.assSubtitles, canvas: Boolean(document.querySelector('canvas.JASSUB')) }));
    assert.deepEqual({ ass: Boolean(st.ass), canvas: st.canvas }, { ass: false, canvas: false }, 'no libass, no canvas: the WebVTT instead');
    assert.equal((await player.state()).subtitleId, 'ass1', 'still the track the viewer chose');
  } finally {
    await app.page.evaluate(() => { if (globalThis.__Worker) globalThis.Worker = globalThis.__Worker; });
    await player.close();
  }
});

test('leaving a burned-in track goes back to the server: to a text track (its WebVTT) and to Off — each a PATCH that ends the burn-in', { skip, timeout: 90_000 }, async () => {
  try {
    await player.play(171, 20);
    const a = await untilPlaying(player, 171, 20.3);
    const sid = a.sessionId;
    const patched = (id) => until(() => api.rows('patch', sid).find((row) => row.body?.subtitleId === id && row.status === 200), { timeout: 8000, label: `the PATCH to ${id}` });
    await player.pickSubtitleId('vob1');
    await patched('vob1');
    await untilState(player, (st) => st.subtitleId === 'vob1' && st.method === 'transcode' && st.elementPlaying, { timeout: 15_000, label: 'VobSub burned in' });
    // To the text track: the server stops burning (a PATCH), the WebVTT shows.
    await player.pickSubtitleId('en1');
    await patched('en1');
    assert.equal(api.session(sid).subtitleId, 'en1', 'the server burns nothing in now');
    await until(() => app.page.evaluate(() => document.querySelector('.player-subs')?.textContent.includes('Hello')), { timeout: 15_000, label: 'the WebVTT cue' });
    await untilState(player, (st) => st.subtitleId === 'en1' && st.elementPlaying, { timeout: 15_000, label: 'playing with the text track' });
    // Burned in again, then Off: a PATCH to off.
    await player.pickSubtitleId('vob1');
    await until(() => api.rows('patch', sid).filter((row) => row.body?.subtitleId === 'vob1' && row.status === 200).length === 2, { timeout: 8000, label: 'VobSub again' });
    await untilState(player, (st) => st.subtitleId === 'vob1' && st.elementPlaying, { timeout: 15_000, label: 'VobSub burned in again' });
    await player.pickSubtitleId('off');
    await patched('off');
    assert.ok([null, 'off'].includes(api.session(sid).subtitleId ?? null), `the server burns nothing in (${api.session(sid).subtitleId})`);
    await untilState(player, (st) => st.subtitleId === null && st.elementPlaying, { timeout: 15_000, label: 'playing with subtitles off' });
  } finally {
    await player.close();
  }
});

test('Off and a switch to a non-ASS track let go of libass: the worker ends at once and, after a garbage collection, nothing keeps its canvas — also when the picture is paused', { skip, timeout: 90_000 }, async () => {
  const cdp = await app.page.context().newCDPSession(app.page);
  const reachable = async () => {
    for (let i = 0; i < 3; i++) await cdp.send('HeapProfiler.collectGarbage');
    const workers = (await cdp.send('Target.getTargets')).targetInfos.filter((target) => /worker/i.test(target.type) && /jassub/i.test(`${target.title} ${target.url}`)).length;
    const page = await app.page.evaluate(() => ({ canvases: (globalThis.__assCanvases ?? []).filter((ref) => ref.deref()).length, made: (globalThis.__assCanvases ?? []).length }));
    return { workers, ...page };
  };
  // Polled for up to ~2 s: a canvas nothing keeps is collected at a GC round, but WHICH round is V8's timing — mostly the
  // first, sometimes one about half a second later (still paused), so a one-shot check would fail at random. A canvas
  // something still keeps is never collected: it fails here.
  const letGo = async (expected, label) => {
    const end = Date.now() + 2000;
    let seen = await reachable();
    while (JSON.stringify(seen) !== JSON.stringify(expected) && Date.now() < end) {
      await sleep(100);
      seen = await reachable();
    }
    assert.deepEqual(seen, expected, label);
  };
  try {
    await app.page.evaluate(() => {
      globalThis.__assCanvases = [];
      globalThis.__assWatch?.disconnect();
      globalThis.__assWatch = new MutationObserver((records) => {
        for (const record of records) for (const node of record.addedNodes) if (node instanceof HTMLCanvasElement && node.classList.contains('JASSUB')) globalThis.__assCanvases.push(new WeakRef(node));
      });
      globalThis.__assWatch.observe(document.body, { childList: true, subtree: true });
    });
    await player.play(172, 20);
    await untilPlaying(player, 172, 20.3);
    const on = async (id) => {
      await player.pickSubtitleId(id);
      await until(() => app.page.evaluate(() => globalThis.snacksPlayerDebug.state.assSubtitles === true && Boolean(document.querySelector('canvas.JASSUB'))), { timeout: 20_000, label: `libass drawing ${id}` });
    };
    // Playing: libass on, then the unstyled track (its WebVTT).
    await on('ass1');
    assert.deepEqual(await reachable(), { workers: 1, canvases: 1, made: 1 }, 'drawing: one worker, one canvas (the precondition)');
    await player.pickSubtitleId('ass2');
    await until(() => app.page.evaluate(() => document.querySelector('.player-subs')?.textContent.includes('Hello')), { timeout: 10_000, label: 'the WebVTT' });
    await letGo({ workers: 0, canvases: 0, made: 1 }, 'a switch to a non-ASS track: nothing of libass left');
    // Paused: libass on, then Off — no frame is presented while paused.
    await on('ass1');
    await player.toggle();
    await untilState(player, (st) => st.paused, { label: 'paused' });
    await player.pickSubtitleId('off');
    await until(() => app.page.evaluate(() => !document.querySelector('canvas.JASSUB')), { timeout: 5000, label: 'libass cleared' });
    await letGo({ workers: 0, canvases: 0, made: 2 }, 'Off while paused: nothing of libass left either');
    assert.equal((await player.state()).paused, true, 'still paused throughout');
  } finally {
    await app.page.evaluate(() => globalThis.__assWatch?.disconnect()).catch(() => {});
    await cdp.detach().catch(() => {});
    await player.close();
  }
});

test('a script the server cannot extract right now (503, Retry-After 10) is asked again after its Retry-After and then drawn; the session\'s first answer names no `styled` until it was extracted', { skip, timeout: 60_000 }, async () => {
  try {
    api.clearExtracted(); // (the cases before extracted every script of the title)
    await player.play(172, 20);
    const a = await untilPlaying(player, 172, 20.3);
    const first = await app.page.evaluate(() => globalThis.snacksPlayerDebug.state.session.subtitleTracks.map((track) => [track.id, 'styled' in track]));
    assert.deepEqual(first, [['ass1', false], ['ass2', false], ['ass3', false]], 'not extracted yet: no `styled` (the server omits it)');
    api.failAss(1);
    const asked = Date.now();
    await player.pickSubtitleId('ass1');
    const refused = await until(() => api.rows('ass', a.sessionId).find((row) => row.at >= asked && row.status === 503), { timeout: 8000, label: 'the 503' });
    await until(() => app.page.evaluate(() => globalThis.snacksPlayerDebug.state.assSubtitles === true), { timeout: 30_000, label: 'drawn after the retry' });
    const retried = api.rows('ass', a.sessionId).find((row) => row.at > refused.at && row.status !== 503);
    assert.ok(retried, 'asked again');
    assert.ok(retried.at - refused.at >= 9_500, `after its Retry-After of 10 s (${retried.at - refused.at} ms)`);
  } finally {
    await player.close();
  }
});

test('a WebVTT track the server is still converting (503 capacity, Retry-After 3600) is asked again within the player\'s 10 s cap on a Retry-After — not after the hour the server named — and then shows (player.js #applySubtitle)', { skip, timeout: 60_000 }, async () => {
  // The fake serves every WebVTT at once; this case refuses the first request for title 133's English track the way the
  // server refuses a track it is still converting, through the fake upstream's own hook for scripted answers (upstream.cjs
  // `override`, which the media API fake fills with its routes: `api.auth` is the upstream's options).
  const routes = api.auth.override;
  const asks = []; // { at, refused } per request for the track, stamped as it arrives
  let refuse = 1;
  api.auth.override = (req, res, url) => {
    if (req.method === 'GET' && /\/playback\/sessions\/[^/]+\/subtitles\/en1\.vtt$/.test(url.pathname)) {
      const refused = refuse > 0;
      asks.push({ at: Date.now(), refused });
      if (refused) {
        refuse -= 1;
        const body = JSON.stringify({ error: 'capacity', message: 'The subtitles are still being prepared. Try again shortly.', retryAfterSeconds: 3600 });
        res.writeHead(503, { 'Content-Type': 'application/json; charset=utf-8', 'Content-Length': Buffer.byteLength(body), 'Retry-After': '3600', 'Cache-Control': 'no-store' });
        res.end(body);
        return true;
      }
    }
    return routes(req, res, url);
  };
  try {
    await player.play(133, 20);
    await untilPlaying(player, 133, 20.3);
    // (The track the cases before chose may be carried to this title: then it is asked for already.)
    if ((await player.state()).subtitleId !== 'en1') await player.pickSubtitleId('en1');
    const refused = await until(() => asks.find((ask) => ask.refused), { timeout: 8000, label: 'the 503' });
    // Asked again at the cap (10 s), with margin for a loaded machine — never the hour the header names.
    const again = await until(() => asks.find((ask) => !ask.refused), { timeout: 20_000, label: 'the track asked again' }).catch(() => null);
    assert.ok(again, `asked again within 20 s of the 503, not after its Retry-After of 3600 s (${asks.length} requests)`);
    const waited = again.at - refused.at;
    assert.ok(waited >= 9_500 && waited <= 20_000, `after the 10 s cap on its Retry-After (${waited} ms)`);
    await until(() => app.page.evaluate(() => document.querySelector('.player-subs')?.textContent.includes('Hello')), { timeout: 10_000, label: 'the cue shown' });
    assert.equal((await player.state()).subtitleId, 'en1', 'still the track the viewer chose');
  } finally {
    api.auth.override = routes;
    await player.close();
  }
});

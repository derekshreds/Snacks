// The status banner (components/banner.js: "Reconnecting to your server…", "Your library is still being prepared") in real
// Electron against the in-process fake of the media API. It is an overlay: opening and closing it over a scrolled page
// moves nothing — the window's scroll, every box (no layout shift: CLS 0) and the focus stay as they were — and it never
// covers the focused element (one under the top bar sends it above the dock). It is announced (a polite live region).
// (In the sticky chrome's flow it would push the page down 46 px and scroll anchoring would move the window with it.)
// Each case forces the banner open and shut.
import test, { before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { openApp, until, sleep } from './shell-fixtures/player-wiring.mjs';

const require = createRequire(import.meta.url);
const { createMediaApi } = require('./shell-fixtures/media-api.cjs');

const api = createMediaApi();
const skip = api ? false : 'ffmpeg is needed to generate the synthetic test media';
let app;
let page;

before(async () => {
  if (skip) return;
  await api.start();
  // Home: a Continue row and a row of films (the stub's /home is otherwise empty).
  const card = (id) => { const { versions: _v, media: _m, cast: _c, crew: _cr, trailers: _t, related: _r, chapters: _ch, ...summary } = api.items.get(id); return summary; };
  api.writeState(120, { positionSeconds: 300, completed: false, lastPlayedAt: new Date(Date.now() - 3_600_000).toISOString() });
  api.setHome(() => ({ featured: [], viewer: 1, rows: [
    { id: 'continue', title: 'Continue Watching', kind: 'continue', items: [{ ...card(120), userState: api.stateOf(120) }] },
    { id: 'recent', title: 'Recently Added', kind: 'recent', items: [101, 102, 103, 104, 105, 106, 107, 108].map(card) },
  ] }));
  app = await openApp(api, { size: { width: 1280, height: 600 } });
  page = app.page;
});

after(async () => {
  if (app) await app.close();
  if (api) await api.stop();
});

/** Until the window's scroll and the focused element's box have held still for 600 ms (Home's stage and the focus engine's
 *  reveals move in frames): the precondition of every cycle. */
const still = () => page.evaluate(async () => {
  const focus = await import('/js/core/focus.js');
  const read = () => { const r = (focus.currentElement() ?? document.activeElement)?.getBoundingClientRect(); return `${Math.round(scrollY)}|${r ? Math.round(r.top) : ''}|${r ? Math.round(r.left) : ''}`; };
  let last = read();
  let same = 0;
  for (let i = 0; i < 100 && same < 6; i += 1) {
    await new Promise((resolve) => setTimeout(resolve, 100));
    const now = read();
    same = now === last ? same + 1 : 0;
    last = now;
  }
  return same >= 6;
});

/** Opens a banner, holds it, closes it: the window's scroll at each frame, layout shifts, focus before and after, the
 *  banner's and the focused element's boxes while open, and what the live region says. */
const cycle = (kind) => page.evaluate(async (bannerKind) => {
  const banner = await import('/js/components/banner.js');
  const focus = await import('/js/core/focus.js');
  const key = (element) => element?.dataset?.focusKey ?? element?.tagName ?? null;
  const focused = () => focus.currentElement() ?? (document.activeElement === document.body ? null : document.activeElement);
  const box = (element) => { const r = element?.getBoundingClientRect(); return r ? { top: Math.round(r.top), bottom: Math.round(r.bottom) } : null; };
  let cls = 0;
  const observer = new PerformanceObserver((list) => { for (const entry of list.getEntries()) cls += entry.value; });
  observer.observe({ type: 'layout-shift', buffered: false });
  const ys = [];
  let sampling = true;
  const sample = () => { ys.push(Math.round(scrollY)); if (sampling) requestAnimationFrame(sample); };
  // Timers sample too: a hidden window on a loaded machine can go the whole 1.2 s without an animation frame (the tier at
  // load ~20 saw no sample at all), and a scroll is a scroll whichever callback reads it.
  const ticker = setInterval(() => ys.push(Math.round(scrollY)), 16);
  const settle = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
  const before = { y: Math.round(scrollY), active: key(document.activeElement), current: key(focus.currentElement()), focused: box(focused()) };
  requestAnimationFrame(sample);
  banner.setBanner({ id: 'case', kind: bannerKind, message: 'Reconnecting to your server… (the banner case)' });
  await settle(700);
  const open = { banner: box(document.querySelector('.banner-slot .banner')), focused: box(focused()), place: document.querySelector('.banner-slot').dataset.place,
    live: document.querySelector('.banner-slot [aria-live="polite"]')?.textContent.replace(/\s+/g, ' ').trim() ?? null };
  banner.clearBanner('case');
  await settle(500);
  sampling = false;
  clearInterval(ticker);
  observer.disconnect();
  const after = { y: Math.round(scrollY), active: key(document.activeElement), current: key(focus.currentElement()), focused: box(focused()) };
  return { before, open, after, ys: [...new Set(ys)], cls: Math.round(cls * 10000) / 10000 };
}, kind);

async function cycleStill(kind, label) {
  assert.equal(await still(), true, `${label}: the page at rest before the banner (the precondition)`);
  return cycle(kind);
}

function assertStill(run, label) {
  assert.deepEqual(run.ys, [run.before.y], `${label}: the window never scrolled (${run.ys})`);
  assert.equal(run.cls, 0, `${label}: no layout shift`);
  assert.equal(run.after.active, run.before.active, `${label}: focus unchanged`);
  assert.equal(run.after.current, run.before.current, `${label}: the highlight unchanged`);
  assert.deepEqual(run.after.focused, run.before.focused, `${label}: the focused element did not move`);
  assert.match(run.open.live ?? '', /Reconnecting to your server/, `${label}: announced (polite live region)`);
  if (run.open.focused && run.open.banner) {
    const covered = Math.min(run.open.focused.bottom, run.open.banner.bottom) - Math.max(run.open.focused.top, run.open.banner.top);
    assert.ok(covered <= 0, `${label}: the banner (${JSON.stringify(run.open.banner)}, ${run.open.place}) never covers the focused element (${JSON.stringify(run.open.focused)})`);
  }
}

test('Home: the banner opens and closes over the stage without moving anything or covering the focused title', { skip, timeout: 60_000 }, async () => {
  await page.evaluate(() => { location.hash = '#/home'; });
  await page.waitForFunction(() => document.querySelector('#view [data-focus-key]'), null, { timeout: 20_000 });
  // The key's move has landed (the highlight is on another element) before the page is waited still: a loaded machine can
  // run the move after a quiet spell, which would then fall inside the banner's cycle.
  const current = () => page.evaluate(() => import('/js/core/focus.js').then((focus) => focus.currentElement()?.dataset?.focusKey ?? null));
  const from = await current();
  await page.keyboard.press('ArrowDown');
  await until(async () => (await current()) !== from, { timeout: 10_000, label: 'the key\'s move landed' });
  // And Home has brought the newly focused title on screen: under load its reveal can start more than still()'s 600 ms
  // after the key (the tier saw the title move from 636 px to 276 px inside the banner's cycle, and once a 0.2 layout shift).
  await until(() => page.evaluate(() => import('/js/core/focus.js').then((focus) => {
    const r = focus.currentElement()?.getBoundingClientRect();
    return Boolean(r && r.top >= 0 && r.bottom <= innerHeight);
  })), { timeout: 10_000, label: 'the focused title revealed on screen' });
  for (const kind of ['warning', 'info']) assertStill(await cycleStill(kind, `Home (${kind})`), `Home (${kind})`);
});

test('a scrolled show page: the banner opens and closes without moving the window or the episodes; an episode right under the top bar sends it above the dock', { skip, timeout: 60_000 }, async () => {
  await page.evaluate(() => { location.hash = '#/show/200?season=1'; });
  await page.waitForFunction(() => document.querySelector('#view [data-focus-key="item-214"]'), null, { timeout: 20_000 });
  const scrollable = await page.evaluate(() => document.scrollingElement.scrollHeight - innerHeight);
  assert.ok(scrollable > 150, `the show page scrolls (${scrollable} px; the precondition)`);
  // An episode focused by key, the window scrolled so the page is cut at the top (as the live suite's show page returns case).
  await page.evaluate(async () => {
    const focus = await import('/js/core/focus.js');
    focus.focusElement(document.querySelector('#view [data-focus-key="item-213"]'), { source: 'key' });
  });
  assert.equal(await still(), true, 'the focus engine\'s reveal has finished');
  await page.evaluate(() => window.scrollTo({ top: Math.min(120, document.scrollingElement.scrollHeight - innerHeight), behavior: 'instant' }));
  assertStill(await cycleStill('warning', 'show page'), 'show page');
  // The focused episode right under the top bar: the banner would cover it there, so it opens above the dock.
  await page.evaluate(async () => {
    const focus = await import('/js/core/focus.js');
    const episode = document.querySelector('#view [data-focus-key="item-212"]');
    focus.focusElement(episode, { source: 'key' });
  });
  // The reveal settles before the window is placed, and the placed window settles before it is read (no fixed waits).
  assert.equal(await still(), true, 'the reveal of the episode has finished');
  await page.evaluate(() => {
    const episode = document.querySelector('#view [data-focus-key="item-212"]');
    const bar = document.querySelector('.app-chrome').getBoundingClientRect().bottom;
    window.scrollBy({ top: episode.getBoundingClientRect().top - bar - 4, behavior: 'instant' });
  });
  assert.equal(await still(), true, 'the window placed');
  const at = await page.evaluate(() => {
    const episode = document.querySelector('#view [data-focus-key="item-212"]');
    return Math.round(episode.getBoundingClientRect().top - document.querySelector('.app-chrome').getBoundingClientRect().bottom);
  });
  assert.ok(at >= 0 && at < 20, `the episode just under the top bar (${at} px; the precondition)`);
  const run = await cycleStill('warning', 'episode under the top bar');
  assertStill(run, 'episode under the top bar');
  assert.equal(run.open.place, 'bottom', 'placed above the dock');
});

test('with the banner open under the top bar, a key move to an episode under it reveals the episode below the banner (the focus engine reads it as chrome); the banner stays where it is', { skip, timeout: 60_000 }, async () => {
  await page.evaluate(() => { location.hash = '#/show/200?season=1'; });
  await page.waitForFunction(() => document.querySelector('#view [data-focus-key="item-214"]'), null, { timeout: 20_000 });
  // Episode 3 lit by the keyboard (focused from episode 4 with Up: keyboard modality, the highlight on it).
  await page.evaluate(async () => (await import('/js/core/focus.js')).focusElement(document.querySelector('#view [data-focus-key="item-214"]'), { source: 'key' }));
  await sleep(300);
  // The first press may only light the caret where it is; the next moves.
  const lit = () => page.evaluate(async () => (await import('/js/core/focus.js')).currentElement()?.dataset.focusKey ?? null);
  for (let i = 0; i < 3 && (await lit()) !== 'item-213'; i += 1) {
    await page.keyboard.press('ArrowUp');
    await sleep(500);
  }
  assert.equal(await lit(), 'item-213', 'episode 3 lit by the keyboard (the precondition)');
  await sleep(500);
  const run = await page.evaluate(async () => {
    const banner = await import('/js/components/banner.js');
    const settle = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
    const third = document.querySelector('#view [data-focus-key="item-213"]');
    banner.setBanner({ id: 'case', kind: 'warning', message: 'Reconnecting to your server… (the banner case)' });
    await settle(300);
    const slot = document.querySelector('.banner-slot');
    const band = document.querySelector('.banner-slot .banner').getBoundingClientRect();
    // Episode 2 just under the top bar — under the banner — and episode 3 (focused) whole below the banner.
    const second = document.querySelector('#view [data-focus-key="item-212"]');
    const bar = document.querySelector('.app-chrome').getBoundingClientRect().bottom;
    window.scrollBy({ top: second.getBoundingClientRect().top - bar - 2, behavior: 'instant' });
    await settle(300);
    const setup = { place: slot.dataset.place, secondTop: Math.round(second.getBoundingClientRect().top), bandBottom: Math.round(band.bottom), thirdTop: Math.round(third.getBoundingClientRect().top) };
    return setup;
  });
  assert.equal(run.place, 'top', 'the banner under the top bar (the precondition)');
  assert.ok(run.secondTop < run.bandBottom && run.thirdTop >= run.bandBottom, `episode 2 under the banner, episode 3 below it (the precondition; ${JSON.stringify(run)})`);
  const y0 = await page.evaluate(() => scrollY);
  await page.keyboard.press('ArrowUp');
  await sleep(900);
  const diag = await page.evaluate(() => ({ y: scrollY, insets: null }));
  const insets = await page.evaluate(async () => (await import('/js/core/focus.js')).chromeInsets());
  const after = await page.evaluate(async () => {
    const focus = await import('/js/core/focus.js');
    const banner = await import('/js/components/banner.js');
    const current = focus.currentElement();
    const out = { key: current?.dataset.focusKey ?? null, top: Math.round(current?.getBoundingClientRect().top ?? -1), bandBottom: Math.round(document.querySelector('.banner-slot .banner').getBoundingClientRect().bottom), place: document.querySelector('.banner-slot').dataset.place };
    banner.clearBanner('case');
    return out;
  });
  assert.equal(after.key, 'item-212', `Up lit episode 2 (${JSON.stringify({ run, after, y0, diag, insets })})`);
  assert.equal(after.place, 'top', `the banner stayed under the top bar (${JSON.stringify({ run, after, y0, diag, insets })})`);
  assert.ok(after.top >= after.bandBottom, `episode 2 revealed below the banner (${after.top} ≥ ${after.bandBottom})`);
  assert.ok(Math.abs(insets.top - after.bandBottom) <= 1, `the focus engine's free area starts below the open banner (chromeInsets top ${insets.top}, banner bottom ${after.bandBottom})`);
});

test('after the event stream is cut and quietly reopened, the app resyncs what it missed: a change whose event was lost in the cut is in the app', { skip, timeout: 60_000 }, async () => {
  const position = () => page.evaluate(() => import('/js/core/store.js').then((m) => m.userState.get(120)?.positionSeconds ?? null));
  // On Home, whose Continue row carries the title's state (a reconnect revalidates what the app holds).
  await page.evaluate(() => { location.hash = '#/home'; });
  await page.waitForFunction(() => location.hash.startsWith('#/home') && document.querySelector('#view [data-focus-key]'), null, { timeout: 20_000 });
  await until(() => api.streams >= 1, { timeout: 10_000, label: 'the event stream open' });
  await until(async () => (await position()) === 300, { timeout: 10_000, label: 'the app holds 5:00' });
  try {
    api.dropEvents(['userState.changed']);
    api.writeState(120, { positionSeconds: 1234, lastPlayedAt: new Date().toISOString() });
    await sleep(300);
    assert.equal(await position(), 300, 'the change\'s event was lost (the precondition)');
    api.dropEvents([]);
    assert.equal(api.cutStreams() >= 1, true);
    await until(() => api.streams >= 1, { timeout: 10_000, label: 'the stream reopened' });
    await until(async () => (await position()) === 1234, { timeout: 10_000, label: 'the missed change resynced' });
  } finally {
    api.dropEvents([]);
  }
});

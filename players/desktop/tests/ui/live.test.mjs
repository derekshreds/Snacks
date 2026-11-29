// Live UI regression suite: the real app in real Electron against a running Snacks server, on the
// paths where focus and highlight bugs were found by hand. Skipped unless SNACKS_TEST_SERVER is set (so `npm test` and
// `npm run check` skip it); see tests/ui/live-session.mjs for the variables. Each case finds its data on the server
// (a Continue episode with a next episode, a scrolling genre menu, a restricted PIN profile, …) and skips with the reason
// when the library has none.
//
//   SNACKS_TEST_SERVER=http://127.0.0.1:7570 SNACKS_TEST_USER=… SNACKS_TEST_PASSWORD=… [SNACKS_TEST_PIN=… SNACKS_TEST_ADMIN_KEY=…] \
//     node --test tests/ui/live.test.mjs
//
// It changes viewing state on that server: autoplay marks an episode watched and moves Continue on; the restricted
// mid-play case restricts the PIN profile for a moment (restored in `finally`). Run it against a test server, not a
// household's own.
//
//   lurch · caret handoff · menu scroll · autoplay close · disabled letter · restricted mid-play
//   · TV long-press OK · the sweep counters (two lit, focus rings, frames with focus on <body>) on Home, a
//   grid and a detail page, desktop and TV · show page returns by mouse and by Escape · reduced
//   motion swaps · Settings leaves nothing behind · forced-colour switches · paused
//   takeover · the stopped card's Resume · track carry · a caret a wheel left 60 %
//   visible (below the filter bar) is lit in place, no window scroll · Home rebuilds nothing
//   behind the player. The player's wiring also runs in `npm run check` against a fake media API
//   (tests/player-wiring-electron.test.mjs, tests/player-link-electron.test.mjs).
// It also signs a second device of the same account in (the takeover cases) and signs it out at the end.
import test, { before, after } from 'node:test';
import assert from 'node:assert/strict';
import { liveConfig, openLive, sleep } from './live-session.mjs';

const config = liveConfig();
const skip = config.skip;
const LONG = { skip, timeout: 300_000 };
let s;
let page;

before(async () => {
  if (skip) return;
  s = await openLive(config);
  page = s.page;
});

after(async () => {
  if (s) await s.close();
});

/** A fresh Home visit (Settings first, so Home mounts anew), its stage loaded. */
async function freshHome(settle = 2200) {
  await s.goto('#/settings', '#view .settings-nav', 400);
  await s.goto('#/home', '[data-home="stage"] .tile', settle);
}

/** Into keyboard modality the way a person does: an arrow, or Tab when nothing is focused. */
async function enterKeys() {
  const snap = await s.snap();
  await s.tap(snap.active && snap.active !== 'BODY' ? 'ArrowRight' : 'Tab', 500);
}

const zoneX = (zoneKey) => page.evaluate((zk) => {
  const zone = document.querySelector(`[data-focus-zone-key="${zk}"]`);
  const m = zone && /matrix\(([^)]+)\)/.exec(getComputedStyle(zone).transform);
  return m ? Math.round(Number(m[1].split(',')[4])) : 0;
}, zoneKey);

/** Per frame for `ms` after `act`: the zone's translateX (min/max) and the current item at the end. */
async function trackTravel(zoneKey, act, ms = 1000) {
  await page.evaluate(([zk, duration]) => {
    const xs = [];
    window.__travel = xs;
    const end = performance.now() + duration;
    const tick = () => {
      const zone = document.querySelector(`[data-focus-zone-key="${zk}"]`);
      const m = zone && /matrix\(([^)]+)\)/.exec(getComputedStyle(zone).transform);
      xs.push(m ? Math.round(Number(m[1].split(',')[4])) : 0);
      if (performance.now() < end) requestAnimationFrame(tick);
    };
    requestAnimationFrame(tick);
  }, [zoneKey, ms]);
  await act();
  await sleep(ms + 100);
  const xs = await page.evaluate(() => window.__travel);
  return { frames: xs.length, travel: xs.length ? Math.max(...xs) - Math.min(...xs) : 0 };
}

test('lurch: a fresh Home visit enters a row the way the first visit did, with no track travel', LONG, async (t) => {
  await freshHome();
  await enterKeys();
  await s.tap('ArrowDown', 900);
  const first = await s.snap();
  const zoneKey = await page.evaluate(() => document.activeElement?.closest('[data-focus-zone-key]')?.dataset.focusZoneKey ?? null);
  assert.ok(zoneKey?.startsWith('rail:'), `Down from Continue lands in a rail row (${zoneKey})`);
  const items = await page.evaluate((zk) => [...document.querySelectorAll(`[data-focus-zone-key="${zk}"] [data-focus-key]`)].map((e) => e.dataset.focusKey), zoneKey);
  for (let k = 0; k < 12; k++) await s.tap('ArrowRight', 380);
  const walked = await s.snap();
  assert.ok(items.indexOf(walked.active?.key) > items.indexOf(first.active?.key) + 2, `walked along the row (${first.active?.key} → ${walked.active?.key})`);
  await page.evaluate(() => document.querySelector('.topbar-link[href="#/movies"]')?.click());
  await sleep(1500);
  await page.evaluate(() => document.querySelector('.topbar-link[href="#/home"]')?.click());
  await page.waitForSelector('[data-home="stage"] .tile', { timeout: 30_000 });
  await sleep(2500);
  await enterKeys();
  const move = await trackTravel(zoneKey, () => s.tap('ArrowDown', 0), 1000);
  const second = await s.snap();
  t.diagnostic(`first visit ${first.active?.key}, walked to ${walked.active?.key}, fresh visit ${second.active?.key}, travel ${move.travel} px over ${move.frames} frames`);
  assert.equal(second.active?.key, first.active?.key, `the fresh visit lands where the first visit did, not on ${walked.active?.key}`);
  assert.ok(move.travel <= 1, `the row's track does not travel (${move.travel} px over ${move.frames} frames)`);
  assert.equal(second.activeIsLit, true);
});

test('caret handoff: after wheeling away from a hovered button, the first arrow lights an item on screen, no scroll', LONG, async (t) => {
  // A title page with content below the actions ("More like this"): wheeled to its end, items are on screen to take over.
  // (On a page whose only zone left on screen sits under the top bar, the top bar's tab takes over instead.)
  await s.goto('#/movies', '#view .sparse-grid .card-link', 1200);
  const hrefs = await page.evaluate(() => [...document.querySelectorAll('#view .card-link[href^="#/movie/"]')].slice(0, 12).map((a) => a.getAttribute('href')));
  let href = null;
  for (const candidate of hrefs) {
    await s.goto(candidate, '#view .btn-primary', 900);
    if (await page.evaluate(() => Boolean(document.querySelector('#view [data-focus-zone-key="shelf:related"] [data-focus-key]')) && document.documentElement.scrollHeight > innerHeight + 600)) {
      href = candidate;
      break;
    }
  }
  if (!href) return t.skip('no movie page with a "More like this" shelf among the first 12');
  await s.goto('#/movies', '#view .sparse-grid .card-link', 600);
  await s.goto(href, '#view .btn-primary', 1500);
  const play = await page.evaluate(() => {
    const r = document.querySelector('#view .btn-primary').getBoundingClientRect();
    return { x: r.left + r.width / 2, y: r.top + r.height / 2 };
  });
  await page.mouse.move(play.x - 30, play.y, { steps: 3 });
  await page.mouse.move(play.x, play.y, { steps: 3 });
  await sleep(300);
  const width = await page.evaluate(() => innerWidth);
  await page.mouse.move(width - 40, play.y + 20, { steps: 4 }); // the right edge: nothing focusable
  await sleep(300);
  for (let k = 0; k < 8; k++) {
    await page.mouse.wheel(0, 600);
    await sleep(120);
  }
  await sleep(800);
  const wheeled = await s.snap();
  if (wheeled.scrollY < 300) return t.skip(`this title's page is too short to wheel the caret away (scrollY ${wheeled.scrollY})`);
  await s.tap('ArrowDown', 0);
  await page.evaluate(() => new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve))));
  const firstKey = await s.snap();
  t.diagnostic(`${href}: wheeled to ${wheeled.scrollY}; first key lit ${firstKey.current?.key} (top ${firstKey.current?.top}), scrollY ${firstKey.scrollY}`);
  assert.equal(firstKey.lit, 1, 'one item lit');
  assert.equal(firstKey.current?.onScreen, true, `the lit item is on screen (${JSON.stringify(firstKey.current)})`);
  assert.equal(firstKey.scrollY, wheeled.scrollY, 'the first key does not scroll the page');
  await sleep(500);
  await s.tap('ArrowDown', 700);
  const secondKey = await s.snap();
  assert.equal(secondKey.current?.onScreen, true, 'the next key stays on screen');
  assert.ok(Math.abs(wheeled.scrollY - secondKey.scrollY) < 300, `no jump back to the old caret (${wheeled.scrollY} → ${secondKey.scrollY})`);
});

test('caret in place: a wheel that leaves the focused card 60 % visible below the filter bar, then the first arrow lights it there — no window scroll', LONG, async (t) => {
  await s.goto('#/home', '[data-home="stage"] .tile', 600);
  await s.goto('#/movies', '#view .sparse-grid .card-link', 1500);
  await page.evaluate(() => scrollTo({ top: 0, behavior: 'instant' }));
  await sleep(300);
  // A card of the grid's first row, focused and lit by key.
  for (let k = 0; k < 6 && !/^item-/.test(String((await s.snap()).current?.key ?? '')); k++) await s.tap('ArrowDown', 350);
  const start = await s.snap();
  if (!/^item-/.test(String(start.current?.key ?? ''))) return t.skip(`no grid card reached by Down (${JSON.stringify(start.current)})`);
  const key = start.current.key;
  // The pointer to a strip with nothing focusable (the window's right edge), then the wheel puts the card's top 40 %
  // under the sticky filter bar — the free area's top (the engine measures "half on screen" there, not under the
  // top bar alone). Its height and the bars' are read here, not assumed.
  const width = await page.evaluate(() => innerWidth);
  await page.mouse.move(width - 30, 660, { steps: 2 });
  await page.mouse.move(width - 5, 640, { steps: 4 });
  await sleep(400);
  const geometry = () => page.evaluate((k) => {
    const card = document.querySelector(`#view [data-focus-key="${k}"]`);
    const toolbar = document.querySelector('#view [data-sticky-toolbar]');
    const bar = Math.max(document.querySelector('.app-chrome')?.getBoundingClientRect().bottom ?? 0, toolbar?.getClientRects().length ? toolbar.getBoundingClientRect().bottom : 0);
    const r = card.getBoundingClientRect();
    return { top: r.top, height: r.height, bar, share: Math.max(0, Math.min(r.bottom, innerHeight) - Math.max(r.top, bar)) / r.height, max: document.documentElement.scrollHeight - innerHeight };
  }, key);
  let g = await geometry();
  let left = Math.round(g.top - (g.bar - 0.4 * g.height));
  while (left > 0) {
    const d = Math.min(left, 120);
    await page.mouse.wheel(0, d);
    left -= d;
    await sleep(60);
  }
  await sleep(900);
  g = await geometry();
  const wheeled = await s.snap();
  if (!(g.share >= 0.5 && g.share < 0.95)) return t.skip(`the grid cannot scroll the card ${Math.round(g.share * 100)} % below the filter bar (max scroll ${g.max})`);
  assert.equal(wheeled.lit, 0, 'pointer use: nothing lit before the key');
  assert.equal(wheeled.active?.key, key, 'the caret is still the card');
  await s.tap('ArrowDown', 0);
  await page.evaluate(() => new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve))));
  const firstFrame = await s.snap();
  await sleep(700); // a reveal glide would have run by now
  const firstKey = await s.snap();
  t.diagnostic(`${key} ${Math.round(g.share * 100)} % below the filter bar (bottom ${Math.round(g.bar)}); first key: lit ${firstKey.current?.key}, scrollY ${wheeled.scrollY} → ${firstFrame.scrollY} → ${firstKey.scrollY}`);
  assert.equal(firstFrame.lit, 1, 'lit in the frame after the key');
  assert.equal(firstKey.current?.key, key, 'the card itself is lit (shown, not moved from)');
  assert.equal(firstKey.activeIsLit, true);
  assert.equal(firstKey.scrollY, wheeled.scrollY, 'the window does not scroll on the press that shows the caret');
  await s.tap('ArrowRight', 700);
  const secondKey = await s.snap();
  assert.notEqual(secondKey.current?.key, key, 'the second press moves');
  assert.equal(secondKey.activeIsLit, true);
});

test('menu scroll: a genre menu opened by mouse shows the checked item whole, as a keyboard open does', LONG, async (t) => {
  await s.goto('#/movies', '#view .sparse-grid .card-link', 1500);
  const chipAt = () => page.evaluate(() => {
    const b = document.querySelector('#view .filter-chip[data-filter="genre"]');
    const r = b.getBoundingClientRect();
    return { x: r.left + r.width / 2, y: r.top + r.height / 2 };
  });
  const menuInfo = () => page.evaluate(() => {
    const menu = document.querySelector('.menu');
    if (!menu) return { menu: false };
    const box = menu.getBoundingClientRect();
    const whole = (el) => {
      const r = el.getBoundingClientRect();
      return r.top >= box.top - 0.5 && r.bottom <= box.bottom + 0.5;
    };
    const checked = menu.querySelector('[aria-checked="true"]');
    const cur = menu.querySelector('[data-current]');
    return { menu: true, scrolls: menu.scrollHeight > menu.clientHeight + 1, scrollTop: Math.round(menu.scrollTop), checked: checked?.textContent.trim() ?? null, checkedWhole: checked ? whole(checked) : null, currentWhole: cur ? whole(cur) : null, pageY: Math.round(scrollY), labels: [...menu.querySelectorAll('.menu-item')].map((b) => b.textContent.trim()) };
  });
  let chip = await chipAt();
  await page.mouse.move(chip.x, chip.y, { steps: 3 });
  await page.mouse.click(chip.x, chip.y);
  await sleep(500);
  const listing = await menuInfo();
  assert.equal(listing.menu, true, 'the genre menu opened');
  if (!listing.scrolls) {
    await s.tap('Escape', 400);
    return t.skip(`this library's genre menu does not scroll (${listing.labels.length} items)`);
  }
  // Pick the last genre with the mouse: its row sits below the menu's first screen.
  const last = await page.evaluate(() => {
    const items = [...document.querySelectorAll('.menu .menu-item')];
    const item = items[items.length - 1];
    item.scrollIntoView({ block: 'nearest' });
    const r = item.getBoundingClientRect();
    return { x: r.left + r.width / 2, y: r.top + r.height / 2, label: item.textContent.trim() };
  });
  await page.mouse.move(last.x, last.y, { steps: 3 });
  await page.mouse.click(last.x, last.y);
  await page.waitForFunction(() => !document.querySelector('.menu') && /genre=/.test(location.hash), null, { timeout: 10_000 });
  await sleep(1500);
  chip = await chipAt();
  await page.mouse.move(chip.x, chip.y, { steps: 3 });
  await page.mouse.click(chip.x, chip.y);
  await sleep(500);
  const mouseOpen = await menuInfo();
  await s.tap('ArrowDown', 300);
  const thenDown = await menuInfo();
  await s.tap('Escape', 500);
  await s.tap('Enter', 600); // the chip has focus again: open by key
  const keyboardOpen = await menuInfo();
  await s.tap('Escape', 400);
  assert.equal(mouseOpen.checked, last.label);
  assert.equal(mouseOpen.checkedWhole, true, `mouse open: the checked ${last.label} is whole inside the menu (scrollTop ${mouseOpen.scrollTop})`);
  assert.equal(mouseOpen.scrollTop, keyboardOpen.scrollTop, 'the same scroll position as a keyboard open');
  assert.equal(thenDown.currentWhole, true, 'the first Down lights a whole row');
  assert.equal(mouseOpen.pageY, keyboardOpen.pageY, 'the page does not scroll');
});

test('Home behind the player: the "Previously" filmstrip is not rebuilt while the player covers Home, and is once it closes', LONG, async (t) => {
  await freshHome(3000);
  const strip = () => page.evaluate(() => {
    const element = document.querySelector('.stage-filmstrip');
    return { shown: Boolean(element && !element.hidden), stop: element?.querySelector('[data-stop] .stage-filmstrip-time')?.textContent ?? null, subject: document.querySelector('[data-stage-subject]')?.dataset.focusKey ?? null };
  });
  let before = await strip();
  for (let k = 0; k < 8 && !before.shown; k++) { // the first started Continue title with "Previously"
    await s.tap('ArrowRight', 2600);
    before = await strip();
  }
  if (!before.shown || !/^continue:/.test(before.subject ?? '')) return t.skip(`no Continue title shows "Previously" here (${JSON.stringify(before)})`);
  const itemId = Number(before.subject.split(':').pop());
  // Every rebuild of the strip's frames, and every sheet request, while the player is open and after it closes.
  await page.evaluate(() => {
    const record = { open: 0, closed: 0 };
    window.__strip = record;
    const frames = document.querySelector('.stage-filmstrip-frames');
    window.__stripObserver?.disconnect();
    window.__stripObserver = new MutationObserver((records) => {
      if (records.some((r) => r.type === 'childList')) record[document.documentElement.hasAttribute('data-player-open') ? 'open' : 'closed'] += 1;
    });
    window.__stripObserver.observe(frames, { childList: true });
  });
  const sheets = { open: [], closed: [] };
  let playerOpen = false;
  const onRequest = (request) => {
    if (/\/trickplay\/[^?]*\.(jpe?g|webp|png)/i.test(request.url())) sheets[playerOpen ? 'open' : 'closed'].push(request.url().replace(/^.*\/trickplay\//, '').slice(0, 8));
  };
  page.on('request', onRequest);
  try {
    await page.evaluate((id) => import('/js/player/index.js').then((m) => m.play({ itemId: id })), itemId);
    playerOpen = true;
    let st = null;
    for (let end = Date.now() + 60_000; Date.now() < end; await sleep(400)) {
      st = await page.evaluate(() => ({ firstFrame: globalThis.snacksPlayerDebug?.state?.firstFrame ?? false, t: document.querySelector('video.player-video')?.currentTime ?? 0 }));
      if (st.firstFrame && st.t > 0.3) break;
    }
    assert.ok(st?.firstFrame, 'playback started');
    await sleep(25_000); // progress reports land and come back as user-state changes for this title (each one used to rebuild the strip)
    const whileOpen = await page.evaluate(() => ({ ...window.__strip }));
    const sheetsOpen = sheets.open.length;
    await page.evaluate(() => import('/js/player/index.js').then((m) => m.close()));
    playerOpen = false;
    await sleep(3500);
    const after = await strip();
    const total = await page.evaluate(() => ({ ...window.__strip }));
    t.diagnostic(`${before.subject}: stop ${before.stop} → ${after.stop}; strip rebuilds while the player was open ${whileOpen.open}, after it closed ${total.closed}; sheet requests while open ${sheetsOpen} ${JSON.stringify(sheets.open)}`);
    assert.equal(whileOpen.open, 0, 'no rebuild of the strip behind the player');
    assert.equal(after.shown, true, 'shown again after the player closes');
    assert.ok(total.closed >= 1, 'rebuilt once the player closed (it shows where you stopped now)');
  } finally {
    page.off('request', onRequest);
    await page.evaluate(() => { window.__stripObserver?.disconnect(); return import('/js/player/index.js').then((m) => m.close()); }).catch(() => {});
  }
});

test('autoplay close: closing the player after autoplay lands on the episode watched, never <body>', LONG, async (t) => {
  await freshHome();
  const tiles = await page.evaluate(() => [...document.querySelectorAll('[data-focus-key^="continue:"]')].map((e) => ({ key: e.dataset.focusKey, id: e.dataset.itemId })));
  let tile = null;
  for (const candidate of tiles) {
    const item = (await s.api(`/items/${candidate.id}`)).body;
    if (item?.type === 'episode' && item.nextEpisode) { tile = candidate; break; }
  }
  if (!tile) return t.skip('no Continue episode with a next episode on this server');
  const playerState = () => page.evaluate(() => {
    const v = document.querySelector('video.player-video');
    const dbg = globalThis.snacksPlayerDebug;
    return { open: document.documentElement.hasAttribute('data-player-open'), itemId: dbg?.session?.itemId ?? null, firstFrame: dbg?.state?.firstFrame ?? null, t: v ? v.currentTime : null };
  });
  const waitPlaying = async (ms, not = null) => {
    const end = Date.now() + ms;
    while (Date.now() < end) {
      const st = await playerState();
      if (st.open && st.itemId && String(st.itemId) !== String(not) && st.firstFrame && st.t > 0.3) return st;
      await sleep(400);
    }
    return null;
  };
  await s.tap('ArrowRight', 300);
  await s.tap('ArrowLeft', 300);
  assert.equal(await page.evaluate(async (key) => {
    const { focusElement } = await import('/js/core/focus.js');
    const el = document.querySelector(`[data-focus-key="${key}"]`);
    return Boolean(el) && focusElement(el.matches('a,button') ? el : el.querySelector('a,button'), { source: 'key' });
  }, tile.key), true);
  await s.tap(' ', 0); // Space plays the stage subject
  const first = await waitPlaying(90_000);
  assert.ok(first, 'playback started');
  await page.evaluate(() => {
    const v = document.querySelector('video.player-video');
    if (v && Number.isFinite(v.duration) && v.duration) v.currentTime = Math.max(0, v.duration - 3);
  });
  const next = await waitPlaying(150_000, first.itemId);
  assert.ok(next, 'autoplay started the next episode');
  await sleep(6500); // the Continue row re-renders (progress, state change) while the player is open
  await s.sampler.start();
  await s.tap('Escape', 0);
  const end = Date.now() + 10_000;
  while (Date.now() < end && (await playerState()).open) await sleep(250);
  await sleep(1500);
  const frames = await s.sampler.stop();
  const landed = await s.snap();
  await sleep(2500);
  const later = await s.snap();
  const watched = String(next.itemId);
  t.diagnostic(`played ${tile.key} → autoplay ${watched}; after Escape ${landed.active?.key ?? landed.active}, 4 s later ${later.active?.key ?? later.active}; <body> frames ${frames.body} of ${frames.frames}`);
  assert.ok(String(landed.active?.key ?? '').endsWith(watched), `focus lands on the episode watched (${watched}), got ${JSON.stringify(landed.active)}`);
  assert.equal(landed.activeIsLit, true, 'and it is lit');
  assert.ok(String(later.active?.key ?? '').endsWith(watched) && later.current?.onScreen, 'still there, on screen, 4 s later');
  assert.equal(frames.body, 0, `no frame with focus on <body> (${frames.body} of ${frames.frames}, at ${frames.bodyAt})`);
});

test('disabled letter: an alphabet letter disabled in place is passed over by the next arrow', LONG, async () => {
  // The rail shows from 40 titles (browse.js RAIL_MIN_TOTAL); a small library's Movies answer is padded to 60 with
  // repeats of its own titles (ids + 100000·k, never opened) by wrapping the page's fetch. Nothing else changes.
  await s.goto('#/home', '[data-home="stage"] .tile', 300);
  await page.evaluate(() => {
    if (window.__liveFetch) return;
    const original = window.fetch.bind(window);
    window.__liveFetch = original;
    window.fetch = async (input, init) => {
      const url = new URL(typeof input === 'string' ? input : input.url, location.href);
      const response = await original(input, init);
      if (!url.pathname.endsWith('/api/media/v1/items') || url.searchParams.get('type') !== 'movie' || response.status !== 200) return response;
      const body = await response.json();
      const real = body.items ?? [];
      if ((body.total ?? real.length) >= 60) return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
      const all = [];
      for (let k = 0; all.length < 60 && real.length; k++) for (const it of real) if (all.length < 60) all.push(k ? { ...it, id: it.id + 100000 * k } : it);
      const from = Number(url.searchParams.get('skip') ?? 0);
      const take = Number(url.searchParams.get('take') ?? 60);
      return new Response(JSON.stringify({ ...body, items: all.slice(from, from + take), total: all.length }), { status: 200, headers: { 'Content-Type': 'application/json' } });
    };
  });
  const active = () => page.evaluate(() => {
    const a = document.activeElement;
    return { letter: a?.classList?.contains('alphabet-rail-letter') ? a.textContent.trim() : null, disabled: a?.getAttribute?.('aria-disabled') === 'true' };
  });
  const setLetter = (letter, enabled) => page.evaluate(async ([l, on]) => {
    const rail = document.querySelector('snacks-alphabet-rail');
    rail.entries = rail.entries.map((entry) => (entry.letter === l ? { ...entry, enabled: on, count: on ? 3 : 0 } : entry));
    await new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)));
    const button = [...document.querySelectorAll('.alphabet-rail-letter')].find((b) => b.textContent.trim() === l);
    return { tabindex: button?.getAttribute('tabindex'), skip: button?.hasAttribute('data-focus-skip') };
  }, [letter, enabled]);
  try {
    // Start from what this case needs, whatever ran before it. (a) The store revalidates a Movies list an
    // earlier case read (If-None-Match → 304, which the wrapper cannot pad): drop the cache so the list is read anew.
    // (b) Arrival may be in pointer modality with focus on a filter chip: press Down until a grid card is current, then
    // walk Right to the rail.
    await page.evaluate(() => import('/js/core/store.js').then(({ store }) => store.clear()));
    await s.goto('#/movies', '.card-link', 300);
    await page.waitForSelector('.alphabet-rail-letter', { timeout: 20_000 });
    await sleep(4000); // the grid completes its cells: no structural change after this
    const onCard = () => page.evaluate(() => Boolean(document.activeElement?.closest?.('.sparse-grid')) && document.activeElement.hasAttribute('data-current'));
    for (let k = 0; k < 6 && !(await onCard()); k++) await s.tap('ArrowDown', 500);
    assert.ok(await onCard(), 'a grid card is current (keyboard modality)');
    for (let k = 0; k < 14 && !(await active()).letter; k++) await s.tap('ArrowRight', 450);
    assert.ok((await active()).letter, 'reached the alphabet rail');
    await s.tap('ArrowDown', 500); // the rail's item list is built and cached
    const from = await active();
    const entries = await page.evaluate(() => document.querySelector('snacks-alphabet-rail').entries.map((e) => ({ letter: e.letter, enabled: e.enabled })));
    const next = entries.slice(entries.findIndex((e) => e.letter === from.letter) + 1).find((e) => e.enabled);
    assert.ok(next, `an enabled letter below ${from.letter}`);
    const flipped = await setLetter(next.letter, false);
    assert.deepEqual(flipped, { tabindex: '-1', skip: true }, 'disabled in place (no re-render of the rail)');
    await sleep(300);
    await s.tap('ArrowDown', 500);
    const landed = await active();
    await setLetter(next.letter, true);
    assert.notEqual(landed.letter, next.letter, `${from.letter} → ${landed.letter}: the letter disabled in place (${next.letter}) is passed over`);
    assert.equal(landed.disabled, false, 'never onto a disabled letter');
  } finally {
    await page.evaluate(() => {
      if (window.__liveFetch) window.fetch = window.__liveFetch;
      delete window.__liveFetch;
    });
  }
});

test('restricted mid-play: a restricted profile unlocked with its PIN mid-play keeps playing, never "another device"', { ...LONG, skip: skip || (!config.pin || !config.adminKey ? 'SNACKS_TEST_PIN and SNACKS_TEST_ADMIN_KEY are needed for this case' : false) }, async (t) => {
  const admin = (method, path, body) => fetch(`${config.server}${path}`, { method, headers: { 'X-Api-Key': config.adminKey, ...(body ? { 'Content-Type': 'application/json' } : {}) }, body: body ? JSON.stringify(body) : undefined });
  const list = await (await admin('GET', '/api/media-server/players')).json();
  const kid = (list.items ?? []).find((p) => p.hasPin && p.restricted && p.isHouseholdProfile);
  if (!kid) return t.skip('no restricted household profile with a PIN');
  const original = kid.maxTvRating ?? null;
  const typePin = async () => {
    for (const digit of config.pin) {
      await page.keyboard.press(digit);
      await sleep(90);
    }
    await page.keyboard.press('Enter');
  };
  const player = () => page.evaluate(async () => {
    const m = await import('/js/player/player.js');
    if (!m.hasPlayer()) return null;
    const p = m.getPlayer().s;
    const v = document.querySelector('video.player-video');
    return { open: p.open, sessionId: p.session?.sessionId ?? null, firstFrame: p.firstFrame, message: p.message ? `${p.message.title ?? ''} ${p.message.text ?? ''}`.trim() : null, playing: Boolean(v && !v.paused && v.readyState >= 3), t: v?.currentTime ?? null };
  });
  const adult = (await page.evaluate(() => window.snacks.shell.getState())).profiles.find((p) => !p.hasPin);
  try {
    await s.goto('#/profiles', '.profile-button', 500);
    await page.click(`.profile-button[aria-label^="${kid.displayName}"]`);
    await page.waitForSelector('.pin-pad', { timeout: 5000 });
    await typePin();
    await page.waitForFunction(() => location.hash.startsWith('#/home') && !document.querySelector('.pin-pad'), null, { timeout: 15_000 });
    await sleep(2000);
    const movie = (await s.api('/items?type=movie&take=20')).body?.items?.[0];
    assert.ok(movie, 'the kid sees a movie');
    await page.evaluate(([id]) => import('/js/player/index.js').then((m) => m.play({ itemId: id, startPositionSeconds: 30 })), [movie.id]);
    let st = null;
    for (let end = Date.now() + 60_000; Date.now() < end; await sleep(300)) {
      st = await player();
      if (st?.firstFrame && st.playing) break;
    }
    assert.ok(st?.firstFrame && st.playing, `the kid's movie plays (${JSON.stringify(st)})`);
    // The server's own race (the first revocation after a start can lose session.ended) decides whether the bug would
    // show. Drop that event in the renderer, as that race does, so the case holds whatever the server does.
    await page.evaluate(async () => {
      const { store } = await import('/js/core/store.js');
      if (store.__liveHandleEvent) return;
      store.__liveHandleEvent = store.handleEvent;
      store.handleEvent = (name, data) => (name === 'session.ended' ? undefined : store.__liveHandleEvent.call(store, name, data));
    });
    assert.equal((await admin('PUT', `/api/media-server/players/${kid.id}`, { maxTvRank: 'TV-G' })).status, 200, 'restricted mid-play');
    await page.waitForSelector('.pin-pad', { timeout: 10_000 });
    await sleep(600);
    await typePin();
    // Every card the player shows in the 16 s after the PIN, then where playback is.
    const shown = new Set();
    for (const until = Date.now() + 16_000; Date.now() < until; await sleep(250)) {
      const text = await page.evaluate(() => document.querySelector('.player-message')?.textContent.replace(/\s+/g, ' ').trim() ?? null);
      if (text) shown.add(text.slice(0, 160));
    }
    const last = await player();
    t.diagnostic(`after the PIN: cards ${JSON.stringify([...shown])}; player ${JSON.stringify({ open: last?.open, firstFrame: last?.firstFrame, playing: last?.playing, message: last?.message, sameSession: last?.sessionId === st.sessionId })}`);
    assert.equal([...shown].some((text) => /another device/i.test(text)), false, `no "another device" card (${[...shown].join(' | ')})`);
    assert.ok(last?.open && last.firstFrame && last.playing && !last.message, `still playing after the PIN (${JSON.stringify(last)})`);
  } finally {
    // Restore the profile, the store and the player, then the household's unlocked profile on Home for the next cases.
    await page.evaluate(async () => {
      const { store } = await import('/js/core/store.js');
      if (!store.__liveHandleEvent) return;
      store.handleEvent = store.__liveHandleEvent;
      delete store.__liveHandleEvent;
    }).catch(() => {});
    await admin('PUT', `/api/media-server/players/${kid.id}`, { maxTvRank: original });
    await page.evaluate(() => import('/js/player/index.js').then((m) => m.close())).catch(() => {});
    await sleep(1500);
    t.diagnostic(`after restricted mid-play:${JSON.stringify(await page.evaluate(async () => ({ hash: location.hash, pinPad: Boolean(document.querySelector('.pin-pad')), player: document.documentElement.hasAttribute('data-player-open'), activeHasPin: await window.snacks.shell.getState().then((st) => st.profiles.find((p) => p.key === st.activeProfileKey)?.hasPin ?? null) })).catch((e) => String(e)))}`);
    for (let k = 0; k < 3 && await page.evaluate(() => Boolean(document.querySelector('.pin-pad'))).catch(() => false); k++) await s.tap('Escape', 500);
    if (adult) await page.evaluate((key) => import('/js/core/session.js').then(({ session }) => session.activate(key)), adult.key).catch((e) => t.diagnostic(`activate: ${e}`));
    await page.evaluate(() => { location.hash = '#/home'; }).catch(() => {});
    await page.waitForSelector('[data-home="stage"] .tile', { timeout: 30_000 }).catch((e) => t.diagnostic(`home: ${e}`));
    await sleep(2000);
  }
});

test('TV long-press OK: holding OK on a Home tile opens its menu, plays nothing, never loses focus', LONG, async () => {
  await s.device({ tvMode: true });
  try {
    await freshHome();
    await s.tap('ArrowRight', 1500);
    await s.sampler.start();
    await s.hold('Enter', 900, { delay: 500, interval: 90 });
    await sleep(800);
    const menu = await page.evaluate(() => ({
      menu: Boolean(document.querySelector('[role="menu"]')), player: document.documentElement.hasAttribute('data-player-open'),
      onMenuItem: Boolean(document.activeElement?.closest?.('[role="menu"]')),
    }));
    const frames = await s.sampler.stop();
    await s.tap('Escape', 600);
    const backOnTile = await page.evaluate(() => Boolean(document.activeElement?.closest?.('.rail-item')));
    assert.deepEqual(menu, { menu: true, player: false, onMenuItem: true }, 'the item menu, not playback');
    assert.equal(frames.body, 0, `no frame with focus on <body> (${frames.body} of ${frames.frames})`);
    assert.equal(backOnTile, true, 'Back returns to the tile');
  } finally {
    await s.device({ tvMode: false });
  }
});

test('sweep counters: Home, a grid and a detail page, desktop and TV — no two lit, no focus ring, no frame on <body>', LONG, async (t) => {
  const walks = {
    home: ['ArrowRight', 'ArrowRight', 'ArrowDown', 'ArrowRight', 'ArrowRight', 'ArrowDown', 'ArrowDown', 'ArrowLeft', 'ArrowUp', 'ArrowUp', 'ArrowUp'],
    grid: ['ArrowDown', 'ArrowDown', 'ArrowRight', 'ArrowRight', 'ArrowDown', 'ArrowLeft', 'ArrowUp'],
    detail: ['ArrowDown', 'ArrowDown', 'ArrowDown', 'ArrowRight', 'ArrowUp', 'ArrowUp'],
  };
  const totals = [];
  for (const tv of [false, true]) {
    await s.device({ tvMode: tv });
    try {
      for (const [name, steps] of Object.entries(walks)) {
        if (name === 'home') await freshHome();
        if (name === 'grid') await s.goto('#/movies', '#view .sparse-grid .card-link', 1500);
        if (name === 'detail') {
          const href = await page.evaluate(() => document.querySelector('#view .card-link[href^="#/movie/"]')?.getAttribute('href'));
          await s.goto(href, '#view .btn-primary', 1500);
        }
        const rings = [];
        await s.sampler.start();
        for (const key of steps) {
          await s.tap(key, 320);
          const ring = await s.ring();
          if (ring?.ring) rings.push(ring);
        }
        const frames = await s.sampler.stop();
        const row = { config: tv ? 'tv' : 'desktop', path: name, steps: steps.length, frames: frames.frames, twoLit: frames.twoLit, rings: rings.length, body: frames.body, ringOn: rings.slice(0, 2) };
        totals.push(row);
        t.diagnostic(JSON.stringify(row));
      }
    } finally {
      await s.device({ tvMode: false });
    }
  }
  assert.deepEqual(totals.filter((row) => row.twoLit || row.rings || row.body), [], 'every walk: 0 two lit, 0 rings, 0 frames on <body>');
});

// ---- Show pages, motion, Settings, colours, takeovers, track carry -----------------------------------------------------
//   show page returns · reduced motion swaps · Settings leaves nothing behind
//   · forced-colour switches · paused takeover · the stopped card's Resume · track carry.
//   The stall cap needs a shaped link: tests/renderer/player-stall.test.mjs covers its decisions; its wiring is not
//   run by this suite.

const playerNow = () => page.evaluate(async () => {
  const m = await import('/js/player/player.js');
  const p = m.hasPlayer() ? m.getPlayer().s : null;
  const v = document.querySelector('video.player-video');
  return {
    open: document.documentElement.hasAttribute('data-player-open'), itemId: p?.session?.itemId ?? null, sessionId: p?.session?.sessionId ?? null,
    firstFrame: p?.firstFrame ?? null, phase: p?.phase ?? null, t: v ? v.currentTime : null, playing: Boolean(v && !v.paused && v.readyState >= 3),
    message: p?.message ? { kind: p.message.kind, title: p.message.title ?? '', actions: (p.message.actions ?? []).map((a) => a?.label ?? '') } : null,
  };
});
async function untilPlaying(ms, not = null) {
  for (const end = Date.now() + ms; Date.now() < end; await sleep(400)) {
    const st = await playerNow();
    if (st.open && st.itemId && String(st.itemId) !== String(not) && st.firstFrame && st.t > 0.3) return st;
  }
  return null;
}
async function untilClosed(ms = 10_000) {
  for (const end = Date.now() + ms; Date.now() < end; await sleep(250)) if (!(await playerNow()).open) return true;
  return false;
}
const seekNearEnd = () => page.evaluate(() => {
  const v = document.querySelector('video.player-video');
  if (v && Number.isFinite(v.duration) && v.duration) v.currentTime = Math.max(0, v.duration - 3);
});
const closePlayerNow = () => page.evaluate(() => import('/js/player/index.js').then((m) => m.close())).catch(() => {});
const playNow = (itemId, startPositionSeconds) => page.evaluate(([id, at]) => import('/js/player/index.js').then((m) => m.play({ itemId: id, startPositionSeconds: at })), [itemId, startPositionSeconds]);
/** The playback requests the page sends from now on: POST /playback/sessions bodies, DELETE and progress paths. */
function recordPlayback() {
  const rows = [];
  const on = (request) => {
    const url = request.url();
    if (!/\/api\/media\/v1\/playback\/sessions/.test(url)) return;
    let body = null;
    try { body = JSON.parse(request.postData() ?? 'null'); } catch { body = null; }
    rows.push({ at: Date.now(), method: request.method(), path: url.replace(/^.*\/api\/media\/v1/, ''), body });
  };
  page.on('request', on);
  return { rows, stop: () => page.off('request', on) };
}
/** A second device of the same account (Node, the server's own API): what another player does. */
async function otherDevice(name) {
  const res = await fetch(`${config.server}/api/media/v1/auth/login`, { method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username: config.user, password: config.password, deviceName: name, platform: 'linux' }) });
  const login = await res.json();
  if (!res.ok) throw new Error(`second device sign-in: ${res.status}`);
  const call = async (method, p, body) => {
    const r = await fetch(`${config.server}/api/media/v1${p}`, { method, headers: { Authorization: `Bearer ${login.accessToken}`, ...(body ? { 'Content-Type': 'application/json' } : {}) }, body: body ? JSON.stringify(body) : undefined });
    const text = await r.text();
    let data = null;
    try { data = text ? JSON.parse(text) : null; } catch { data = text; }
    return { status: r.status, data };
  };
  return { call, close: () => call('POST', '/auth/logout', { refreshToken: login.refreshToken }).catch(() => {}) };
}
const STEREO_PROFILE = { directPlay: { containers: ['mp4'], videoCodecs: ['h264'], audioCodecs: ['aac'] }, mse: { videoCodecs: [{ codec: 'h264', maxLevel: 52 }], audioCodecs: ['aac'] }, hdr: [], maxWidth: 1920, maxHeight: 1080, maxAudioChannels: 2, audioTrackSwitching: false };
/** A movie at least `min` seconds long (the takeover cases need room for two devices' positions). */
async function longMovie(min = 1200) {
  const items = (await s.api('/items?type=movie&take=100')).body?.items ?? [];
  for (const item of items) {
    const detail = (await s.api(`/items/${item.id}`)).body;
    if ((detail?.durationSeconds ?? 0) >= min && detail.versions?.[0]?.playable !== false) return detail;
  }
  return null;
}

test('show page returns: a menu or the player closed with the mouse over a cut row moves nothing; by Escape the episode watched is lit', LONG, async (t) => {
  let found = null;
  for (const show of (await s.api('/items?type=show&take=50')).body?.items ?? []) {
    const detail = (await s.api(`/items/${show.id}`)).body;
    for (const season of detail?.seasons ?? []) {
      const episodes = (await s.api(`/items/${season.id}`)).body?.episodes ?? [];
      if (episodes.length >= 3) { found = { show: detail, season, episodes }; break; }
    }
    if (found) break;
  }
  if (!found) return t.skip('no season with three episodes on this server');
  const [, e2, e3] = found.episodes;
  const rowOf = (id) => `#view [data-focus-key="item-${id}"]`;
  await s.goto('#/settings', '#view .settings-nav', 400);
  await s.goto(`#/show/${found.show.id}?season=${found.season.index}`, rowOf(e3.id), 2000);
  await page.mouse.move(960, 300, { steps: 3 });
  // E3's row cut by the window's bottom edge: 35 px of it showing.
  const cut = async () => {
    const y = await page.evaluate((sel) => {
      const b = document.querySelector(sel).getBoundingClientRect();
      window.scrollBy({ top: b.top - (innerHeight - 35), behavior: 'instant' });
      return Math.round(scrollY);
    }, rowOf(e3.id));
    await sleep(400);
    return y;
  };
  const settleScroll = async () => { await sleep(900); return (await s.snap()).scrollY; };

  // 1. The cut row's menu (right-click), dismissed by a click outside it.
  let y0 = await cut();
  await page.mouse.move(700, 1080 - 15, { steps: 3 });
  await page.mouse.click(700, 1080 - 15, { button: 'right' });
  await sleep(600);
  const menu = await page.evaluate(() => Boolean(document.querySelector('[role="menu"]')));
  await page.mouse.move(150, 400, { steps: 2 });
  await page.mouse.click(150, 400);
  const afterMenu = await settleScroll();
  assert.equal(menu, true, 'the row\'s menu opened');
  assert.equal(afterMenu, y0, `menu dismissed with the mouse: no scroll (${y0} → ${afterMenu})`);

  // 2. E2 played with the mouse, autoplay to E3, the player closed with its Back button.
  y0 = await cut();
  const e2At = await page.evaluate((sel) => { const b = document.querySelector(sel).getBoundingClientRect(); return Math.round((b.top + b.bottom) / 2); }, rowOf(e2.id));
  await page.mouse.move(700, e2At, { steps: 3 });
  await sleep(250);
  await page.mouse.click(700, e2At);
  const first = await untilPlaying(90_000);
  assert.ok(first, 'E2 plays');
  await seekNearEnd();
  const next = await untilPlaying(150_000, first.itemId);
  assert.ok(next, 'autoplay started the next episode');
  await sleep(4000);
  await page.mouse.move(400, 300, { steps: 4 });
  await sleep(600);
  const back = await page.evaluate(() => { const b = document.querySelector('.player-back')?.getBoundingClientRect(); return b ? { x: Math.round(b.left + b.width / 2), y: Math.round(b.top + b.height / 2) } : null; });
  assert.ok(back, 'the player\'s Back button');
  await s.sampler.start();
  await page.mouse.move(back.x, back.y, { steps: 3 });
  await page.mouse.click(back.x, back.y);
  assert.equal(await untilClosed(), true, 'closed');
  const afterMouse = await settleScroll();
  let frames = await s.sampler.stop();
  let snap = await s.snap();
  t.diagnostic(`mouse close: scroll ${y0} → ${afterMouse}, focus ${snap.active?.key ?? snap.active}, <body> frames ${frames.body}`);
  assert.equal(afterMouse, y0, `the player closed with the mouse: no scroll toward the cut row (${y0} → ${afterMouse})`);
  assert.ok(String(snap.active?.key ?? '').endsWith(`-${next.itemId}`), `focus is back on the episode watched (${next.itemId}), got ${JSON.stringify(snap.active)}`);
  assert.equal(frames.body, 0, 'no frame with focus on <body>');

  // 3. The same by keyboard: Enter on E2, autoplay, Escape → E3's row is focused, lit and on screen (the page may follow).
  await cut();
  assert.equal(await page.evaluate(async (sel) => {
    const { focusElement } = await import('/js/core/focus.js');
    const el = document.querySelector(sel);
    return focusElement(el.matches('a,button') ? el : el.querySelector('a,button'), { source: 'key' });
  }, rowOf(e2.id)), true);
  await s.tap('Enter', 0);
  const again = await untilPlaying(90_000);
  assert.ok(again, 'E2 plays again');
  await seekNearEnd();
  const next2 = await untilPlaying(150_000, again.itemId);
  assert.ok(next2, 'autoplay again');
  await sleep(4000);
  await s.sampler.start();
  await s.tap('Escape', 0);
  assert.equal(await untilClosed(), true, 'closed by Escape');
  await sleep(1500);
  frames = await s.sampler.stop();
  snap = await s.snap();
  t.diagnostic(`Escape: focus ${snap.active?.key ?? snap.active}, lit ${snap.activeIsLit}, on screen ${snap.current?.onScreen}`);
  assert.ok(String(snap.active?.key ?? '').endsWith(`-${next2.itemId}`), `Escape: focus on the episode watched (${next2.itemId}), got ${JSON.stringify(snap.active)}`);
  assert.equal(snap.activeIsLit, true, 'and lit');
  assert.equal(snap.current?.onScreen, true, 'and on screen');
  assert.equal(frames.body, 0, 'no frame with focus on <body>');
});

test('reduced motion: an uncached title or person page swaps in with its content — no skeleton, no blank frame', LONG, async (t) => {
  const movies = (await s.api('/items?type=movie&take=20')).body?.items ?? [];
  const opens = [];
  for (const movie of movies.slice(0, 3)) opens.push({ hash: `#/movie/${movie.id}`, resource: `/items/${movie.id}`, skeleton: '#view .detail-hero--loading' });
  for (const movie of movies) {
    if (opens.length >= 6) break;
    const person = (await s.api(`/items/${movie.id}`)).body?.cast?.find((p) => typeof p.personId === 'number');
    if (person && !opens.some((o) => o.resource === `/people/${person.personId}`)) opens.push({ hash: `#/person/${person.personId}`, resource: `/people/${person.personId}`, skeleton: '#view .person-portrait.skeleton' });
  }
  if (opens.length < 4) return t.skip('fewer than four titles and people to open');
  await s.device({ reduceMotion: true });
  const results = [];
  try {
    for (const open of opens) {
      await s.goto('#/home', '[data-home="stage"] .tile', 800);
      await page.evaluate(() => import('/js/core/store.js').then(({ store }) => store.clear())); // uncached
      await page.evaluate(({ resource, skeleton }) => {
        const state = { rows: [], fetchMs: null, on: true };
        window.__rm = state;
        const original = window.fetch.bind(window);
        window.__rmFetch = original;
        window.fetch = async (input, init) => {
          const url = new URL(typeof input === 'string' ? input : input.url, location.href);
          const t0 = performance.now();
          const response = await original(input, init);
          if (url.pathname === `/api/media/v1${resource}` && state.fetchMs === null) state.fetchMs = performance.now() - t0;
          return response;
        };
        const tick = () => {
          if (!state.on) return;
          const view = document.querySelector('#view > .view');
          state.rows.push({ route: location.hash.split('?')[0], skeleton: Boolean(document.querySelector(skeleton)), opacity: view ? Number(getComputedStyle(view).opacity) : 1 });
          requestAnimationFrame(tick);
        };
        requestAnimationFrame(tick);
      }, open);
      await page.evaluate((hash) => { location.hash = hash; }, open.hash);
      await sleep(1500);
      const rec = await page.evaluate(() => {
        window.__rm.on = false;
        window.fetch = window.__rmFetch;
        delete window.__rmFetch;
        return window.__rm;
      });
      const there = rec.rows.filter((row) => !row.route.startsWith('#/home'));
      results.push({ hash: open.hash, fetchMs: rec.fetchMs === null ? null : Math.round(rec.fetchMs), frames: there.length, skeleton: there.filter((row) => row.skeleton).length, blank: there.filter((row) => row.opacity < 0.05).length });
    }
  } finally {
    await s.device({ reduceMotion: false });
  }
  t.diagnostic(JSON.stringify(results));
  assert.ok(results.every((r) => r.frames > 10), 'every page was sampled');
  assert.deepEqual(results.filter((r) => r.blank > 0), [], 'no blank (opacity 0) frame: reduced motion has no fade-in');
  // The hold waits for the page's data up to 100 ms (main.js DETAIL_HOLD_MS): a skeleton may only show past that.
  assert.deepEqual(results.filter((r) => r.skeleton > 0 && !(r.fetchMs > 100)), [], 'no skeleton frame unless the page\'s data took over 100 ms');
});

test('Settings leaves nothing behind: Home → Settings → Home keeps nodes, listeners and platter observers flat', LONG, async (t) => {
  const gc = async () => {
    await s.cdp.send('HeapProfiler.enable').catch(() => {});
    for (let i = 0; i < 3; i++) { await s.cdp.send('HeapProfiler.collectGarbage'); await sleep(200); }
  };
  const metrics = async () => {
    await s.cdp.send('Performance.enable').catch(() => {});
    const { metrics: m } = await s.cdp.send('Performance.getMetrics');
    const o = Object.fromEntries(m.map((x) => [x.name, x.value]));
    return { nodes: o.Nodes, listeners: o.JSEventListeners, platterRO: await page.evaluate(() => window.__liveRO?.()) };
  };
  await freshHome();
  await page.evaluate(() => {
    if (window.__liveRO) return;
    const Base = window.ResizeObserver;
    const live = [];
    window.ResizeObserver = class extends Base {
      constructor(...a) { super(...a); this.__n = 0; this.__platter = /core\/platter\.js/.test(new Error().stack); live.push(new WeakRef(this)); }
      observe(...a) { this.__n += 1; return super.observe(...a); }
      disconnect() { this.__n = 0; return super.disconnect(); }
    };
    window.__liveRO = () => live.reduce((n, w) => { const o = w.deref(); return n + (o && o.__platter && o.__n > 0 ? 1 : 0); }, 0);
  });
  // Within a visit too: every section switch replaces the segmented controls, whose platters must go with them.
  const sections = async () => {
    const ids = await page.evaluate(() => [...document.querySelectorAll('#view .settings-nav-item')].map((b) => b.dataset.section));
    const counts = [];
    for (const id of [...ids, ...ids]) {
      await page.click(`#view .settings-nav-item[data-section="${id}"]`);
      await sleep(250);
      counts.push(await page.evaluate(() => window.__liveRO?.()));
    }
    return counts;
  };
  const inVisit = [];
  const cycle = async () => {
    await s.goto('#/settings', '#view .settings-nav', 900);
    for (let k = 0; k < 3; k++) await s.tap('ArrowDown', 150);
    inVisit.push(await sections());
    await s.goto('#/home', '[data-home="stage"] .tile', 1500);
    await gc();
    return metrics();
  };
  const first = await cycle();
  const rows = [first];
  for (let i = 0; i < 3; i++) rows.push(await cycle());
  const last = rows.at(-1);
  t.diagnostic(`after each visit ${JSON.stringify(rows)}; platter ROs while switching sections ${JSON.stringify(inVisit)}`);
  const perVisit = inVisit.map((counts) => counts.at(-1) - counts[Math.floor(counts.length / 2) - 1]);
  assert.ok(perVisit.every((delta) => delta <= 0), `switching every section twice keeps the live platter observers flat (second pass − first: ${perVisit.join(', ')})`);
  assert.ok(last.platterRO <= first.platterRO, `live platter ResizeObservers flat: ${rows.map((r) => r.platterRO).join(' → ')}`);
  assert.ok(last.nodes - first.nodes < 300, `DOM nodes flat: ${rows.map((r) => r.nodes).join(' → ')} (the leak this guards: +698 per visit)`);
  assert.ok(last.listeners - first.listeners < 12, `listeners flat: ${rows.map((r) => r.listeners).join(' → ')} (the leak: +24 per visit)`);
});

test('forced colours: a Settings switch looks different on and off', LONG, async () => {
  await s.goto('#/settings', '#view .settings-content .switch', 1000);
  await page.mouse.move(5, 1075);
  try {
    await page.emulateMedia({ forcedColors: 'active' });
    await sleep(500);
    const box = await page.evaluate(() => {
      const e = document.querySelector('#view .settings-content .switch');
      e.scrollIntoView({ block: 'center' });
      const r = e.getBoundingClientRect();
      return { x: r.left, y: r.top, width: r.width, height: r.height, checked: e.getAttribute('aria-checked') };
    });
    await sleep(300);
    const clip = { x: box.x - 2, y: box.y - 2, width: box.width + 4, height: box.height + 4 };
    const as = await page.screenshot({ clip, animations: 'disabled' });
    await page.evaluate((v) => document.querySelector('#view .settings-content .switch').setAttribute('aria-checked', v === 'true' ? 'false' : 'true'), box.checked);
    await sleep(600);
    const flipped = await page.screenshot({ clip, animations: 'disabled' });
    await page.evaluate((v) => document.querySelector('#view .settings-content .switch').setAttribute('aria-checked', v), box.checked);
    // Not "any pixel": an erased switch still differs by the 1 px its knob overlaps the ring at either end. The state shows
    // when a good share of the switch changes (the track fills with Highlight, the knob moves).
    const share = await page.evaluate(async ([a, b]) => {
      const pixels = async (b64) => {
        // Decoded from bytes (the app's CSP refuses a data: fetch).
        const bitmap = await createImageBitmap(new Blob([Uint8Array.from(atob(b64), (c) => c.charCodeAt(0))], { type: 'image/png' }));
        const canvas = new OffscreenCanvas(bitmap.width, bitmap.height);
        const g = canvas.getContext('2d');
        g.drawImage(bitmap, 0, 0);
        return g.getImageData(0, 0, bitmap.width, bitmap.height).data;
      };
      const [x, y] = [await pixels(a), await pixels(b)];
      let changed = 0;
      for (let i = 0; i < x.length; i += 4) if (Math.abs(x[i] - y[i]) + Math.abs(x[i + 1] - y[i + 1]) + Math.abs(x[i + 2] - y[i + 2]) > 60) changed += 1;
      return changed / (x.length / 4);
    }, [as.toString('base64'), flipped.toString('base64')]);
    assert.ok(share > 0.2, `on and off differ under forced colours over ${Math.round(share * 100)} % of the switch (an erased one: ≈ 2 %)`);
  } finally {
    await page.emulateMedia({ forcedColors: 'none' });
  }
});

test('paused takeover: a paused player lets go when another device watches on, and never writes its stale position back', LONG, async (t) => {
  const movie = await longMovie(1200);
  if (!movie) return t.skip('no movie of 20 minutes or more');
  const d = movie.durationSeconds;
  const [aAt, bAt, bStop] = [Math.round(d * 0.3), Math.round(d * 0.5), Math.round(d * 0.6)];
  const net = recordPlayback();
  const other = await otherDevice('Live suite device B');
  try {
    await playNow(movie.id, aAt);
    const a = await untilPlaying(90_000);
    assert.ok(a, 'A plays');
    await sleep(3000);
    await page.evaluate(async () => (await import('/js/player/player.js')).getPlayer().h.toggle()); // pause, stay open
    await sleep(2500);
    const tB = Date.now();
    const created = await other.call('POST', '/playback/sessions', { itemId: movie.id, startPositionSeconds: bAt, quality: 'auto', profile: STEREO_PROFILE });
    assert.equal(created.status, 200, 'B starts');
    for (const pos of [bAt + 10, bAt + 20]) { await other.call('POST', `/playback/sessions/${created.data.sessionId}/progress`, { positionSeconds: pos, state: 'playing' }); await sleep(3000); }
    const tDel = Date.now();
    assert.equal((await other.call('DELETE', `/playback/sessions/${created.data.sessionId}?positionSeconds=${bStop}`)).status, 204, 'B stops at its position');
    const stored = [];
    for (const end = Date.now() + 22_000; Date.now() < end; await sleep(2000)) stored.push((await other.call('GET', `/items/${movie.id}`)).data?.userState?.positionSeconds ?? null);
    // A lets go as soon as B's progress shows another device watching on (not only at B's stop): from B's start on.
    const aSince = net.rows.filter((row) => row.at >= tB && row.path.includes(a.sessionId));
    const deletes = aSince.filter((row) => row.method === 'DELETE');
    const released = deletes[0]?.at ?? Infinity;
    t.diagnostic(`A at ${aAt}, B ${bAt}→${bStop}; stored after B: ${stored.join(', ')}; A's requests since B started: ${aSince.map((r) => `+${r.at - tB} ms ${r.method} ${r.path.replace(a.sessionId, 'A')}`).join(' | ')}`);
    assert.ok(stored.every((pos) => Math.abs((pos ?? 0) - bStop) < 30), `the stored position stays B's ${bStop} while A sits paused and awake (${stored.join(', ')})`);
    assert.ok(deletes.length >= 1 && deletes.every((row) => !/positionSeconds/.test(row.path)), `A let its session go without a position (${deletes.map((r) => r.path.replace(a.sessionId, 'A')).join(', ') || 'no DELETE'})`);
    assert.equal(aSince.filter((row) => /\/progress$/.test(row.path) && row.at > released).length, 0, 'and reported no progress after that');
    assert.equal(net.rows.filter((row) => row.at >= tDel && /\/progress$/.test(row.path)).length, 0, 'A reports no progress at all after B stopped');
  } finally {
    net.stop();
    await closePlayerNow();
    await other.close();
    await sleep(1000);
  }
});

test('the stopped card\'s Resume: after another device stopped this one and watched on, Resume starts where that device stopped', LONG, async (t) => {
  const movie = await longMovie(1200);
  if (!movie) return t.skip('no movie of 20 minutes or more');
  const d = movie.durationSeconds;
  const [aAt, bAt, bStop] = [Math.round(d * 0.25), Math.round(d * 0.4), Math.round(d * 0.5)];
  const net = recordPlayback();
  const other = await otherDevice('Live suite device B');
  try {
    await playNow(movie.id, aAt);
    const a = await untilPlaying(90_000);
    assert.ok(a, 'A plays');
    await sleep(3000);
    await page.evaluate(async () => (await import('/js/player/player.js')).getPlayer().h.toggle());
    await sleep(2500);
    const list = await other.call('GET', '/me/sessions');
    const items = list.data?.items ?? list.data?.sessions ?? (Array.isArray(list.data) ? list.data : []);
    const mine = items.find((x) => (x.sessionId ?? x.id) === a.sessionId);
    assert.ok(mine, 'B sees A\'s session');
    assert.equal((await other.call('DELETE', `/me/sessions/${mine.sessionId ?? mine.id}`)).status, 204, 'B stops A ("Stop one to watch here")');
    const created = await other.call('POST', '/playback/sessions', { itemId: movie.id, startPositionSeconds: bAt, quality: 'auto', profile: STEREO_PROFILE });
    for (const pos of [bAt + 10, bAt + 20]) { await other.call('POST', `/playback/sessions/${created.data.sessionId}/progress`, { positionSeconds: pos, state: 'playing' }); await sleep(800); }
    await other.call('DELETE', `/playback/sessions/${created.data.sessionId}?positionSeconds=${bStop}`);
    let card = null;
    for (const end = Date.now() + 15_000; Date.now() < end && !card; await sleep(250)) { const st = await playerNow(); if (st.message?.kind === 'ended') card = st.message; }
    assert.ok(card, 'A shows the stopped card');
    const pressed = Date.now();
    await page.evaluate(async () => { const p = (await import('/js/player/player.js')).getPlayer(); p.s.message?.actions?.[0]?.onSelect?.(); });
    let post = null;
    for (const end = Date.now() + 15_000; Date.now() < end && !post; await sleep(250)) post = net.rows.find((row) => row.at >= pressed && row.method === 'POST' && /\/sessions$/.test(row.path)) ?? null;
    t.diagnostic(`card ${JSON.stringify(card)}; A at ${aAt}, B stopped at ${bStop}; Resume POST start ${post?.body?.startPositionSeconds}`);
    assert.ok(post, 'Resume creates a session');
    assert.ok(Math.abs(post.body.startPositionSeconds - bStop) < 30, `Resume starts at B's newer ${bStop}, not A's ${aAt} (got ${post.body.startPositionSeconds})`);
  } finally {
    net.stop();
    await closePlayerNow();
    await other.close();
    await sleep(1000);
  }
});

test('track carry: the audio and subtitles chosen in the player carry into the next title\'s session', LONG, async (t) => {
  // Two movies with the same track layout: a second audio language and a full (not forced) subtitle language in both.
  const layouts = [];
  for (const item of (await s.api('/items?type=movie&take=100')).body?.items ?? []) {
    const v = (await s.api(`/items/${item.id}`)).body?.versions?.[0];
    const audio = (v?.audio ?? []).map((a) => a.language);
    const subs = (v?.subtitles ?? []).filter((x) => !x.forced).map((x) => x.language);
    if (audio.length >= 2 && subs.length && v.playable !== false) layouts.push({ id: item.id, item, audio, subs, key: `${audio.join('+')}|${[...new Set(subs)].join('+')}` });
  }
  const pair = layouts.flatMap((a, i) => layouts.slice(i + 1).filter((b) => b.key === a.key).map((b) => [a, b]))[0];
  if (!pair) return t.skip('no two movies with the same multi-language track layout');
  const [first, second] = pair;
  const audioLang = first.audio[1];
  const subLang = first.subs[0];
  const net = recordPlayback();
  try {
    await playNow(first.id, 30);
    assert.ok(await untilPlaying(90_000), 'the first title plays');
    await page.evaluate(async () => { const p = (await import('/js/player/player.js')).getPlayer(); p.h.openTracks(document.querySelector('.player-bottom button[aria-label="Audio and subtitles"]') ?? document.body); });
    await sleep(800);
    const pick = (section, lang) => page.evaluate(async ({ section, lang }) => {
      const names = new Intl.DisplayNames(['en'], { type: 'language' });
      const label = names.of(lang);
      const option = [...document.querySelectorAll(`section[aria-label="${section}"] .player-option`)].find((x) => x.textContent.replace(/\s+/g, ' ').trim().startsWith(label) && !/forced/i.test(x.textContent));
      option?.click();
      return option ? option.textContent.replace(/\s+/g, ' ').trim() : null;
    }, { section, lang });
    const audioPicked = await pick('Audio', audioLang);
    assert.ok(audioPicked, `the ${audioLang} audio option`);
    for (const end = Date.now() + 30_000; Date.now() < end; await sleep(300)) {
      const ok = await page.evaluate(async (lang) => { const p = (await import('/js/player/player.js')).getPlayer(); const a = p.s.session?.audioTracks?.find((x) => x.index === p.s.audioIndex); return Boolean(a && a.language === lang && p.s.phase === 'playing' && !p.s.buffering); }, audioLang);
      if (ok) break;
    }
    await sleep(800);
    const subPicked = await pick('Subtitles', subLang);
    assert.ok(subPicked, `the ${subLang} subtitle option`);
    await sleep(2500);
    await s.tap('Escape', 800);
    const boundary = Date.now();
    // The episode boundary, simulated with two movies of one layout: the session's next, then autoplay.
    await page.evaluate(async (nextItem) => { const p = (await import('/js/player/player.js')).getPlayer(); p.s.session.next = nextItem; p.playNext({ auto: true }); }, second.item);
    let post = null;
    for (const end = Date.now() + 30_000; Date.now() < end && !post; await sleep(250)) post = net.rows.find((row) => row.at >= boundary && row.method === 'POST' && /\/sessions$/.test(row.path) && row.body?.itemId === second.id) ?? null;
    assert.ok(post, 'the next title\'s session');
    const next = await untilPlaying(60_000, first.id);
    const tracks = await page.evaluate(async () => { const p = (await import('/js/player/player.js')).getPlayer(); const a = p.s.session?.audioTracks?.find((x) => x.index === p.s.audioIndex); return { audio: a?.language ?? null, subtitle: p.s.subtitle?.language ?? null }; });
    t.diagnostic(`picked ${audioPicked} + ${subPicked}; next POST audioIndex ${post.body.audioIndex}, subtitleId ${post.body.subtitleId}; plays with ${JSON.stringify(tracks)} (${next ? 'playing' : 'not playing'})`);
    assert.ok(post.body.audioIndex !== null && post.body.audioIndex !== undefined, 'the create carries the chosen audio');
    assert.ok(post.body.subtitleId && post.body.subtitleId !== 'off', 'and the chosen subtitles');
    assert.deepEqual(tracks, { audio: audioLang, subtitle: subLang }, 'the next title plays with them');
  } finally {
    net.stop();
    await closePlayerNow();
    await sleep(1000);
  }
});

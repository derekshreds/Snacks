// The focus engine in real Electron, with no server: core/focus.js, core/keys.js (move scheduler)
// and core/router.js over the static views of electron/smoke/focus-fixture.mjs, driven by trusted key and pointer events
// (Playwright / CDP). Real layout and the engine's MutationObserver: what the node tests (tests/renderer/focus.test.mjs on
// mini-dom) cannot see. Its own app instance and temporary profile (tests/ui/launch.mjs), so it runs beside the other
// real-Electron suites.
//   One current item that is the focused one · roving Tab stops · Tab wrap · in-place data-focus-skip / disabled / hidden
//   toggles followed by the next arrow · held-key caps · a fresh visit vs Back · the off-screen caret
//   · a caret left 60 % on screen by a scroll is lit in place, no window scroll · a layer's return target
//   re-rendered away · a pointer close over a cut opener scrolls nothing
//   · the wheel after keys gives the keyboard look up at once · hover lights but never moves the keyboard's caret
//   · never two lit, never <body>, over the whole run.
import test, { before, after } from 'node:test';
import assert from 'node:assert/strict';
import { launch } from './ui/launch.mjs';
import { CAPS, RAMP_MS } from '../renderer/js/core/move-scheduler.js';

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
let session;
let page;
let cdp;

const state = () => page.evaluate(() => window.fx.state());
const frames = (n = 2) => page.evaluate((count) => new Promise((resolve) => {
  let left = count;
  const tick = () => (--left <= 0 ? resolve() : requestAnimationFrame(tick));
  requestAnimationFrame(tick);
}), n);
/** A key press (trusted, through CDP), then two frames: the move has committed and painted. */
async function press(key, times = 1) {
  for (let i = 0; i < times; i++) {
    await page.keyboard.press(key);
    await frames(2);
  }
  return state();
}
const go = (hash) => page.evaluate((h) => window.fx.go(h), hash);
/** A fresh visit of #/a from wherever the last test left off (#/b first when already there). */
async function freshA() {
  if ((await state()).hash === '#/a') await go('#/b');
  return go('#/a');
}
const back = () => page.evaluate(() => window.fx.back());
const call = (name, ...args) => page.evaluate(([n, a]) => window.fx[n](...a), [name, args]);
const index = (key) => Number(String(key).split(':').pop());

/** The engine's invariant after every step: exactly one item lit, and it is the focused one. */
function oneLit(s, label) {
  assert.equal(s.lit.length, 1, `${label}: one item lit (${JSON.stringify(s.lit)})`);
  assert.equal(s.activeIsLit, true, `${label}: the lit item is the focused one (active ${s.active}, lit ${s.lit})`);
}

before(async () => {
  session = await launch({ smoke: true, size: { width: 1280, height: 800 } });
  page = session.page;
  await page.waitForFunction(() => window.smoke && window.smoke.ready, null, { timeout: 15_000 });
  await page.evaluate(() => window.smoke.focusFixture());
  cdp = await page.context().newCDPSession(page);
  await page.evaluate(() => window.fx.sampler.start());
});

after(async () => {
  if (session) await session.close();
});

test('one current item, always the focused one; the first arrow after pointer use shows the caret without moving', async () => {
  let s = await state();
  assert.equal(s.hash, '#/a');
  assert.equal(s.input, 'pointer', 'a desktop window starts in pointer modality');
  assert.equal(s.active, 'top:0', 'the router\'s initial focus: the first zone\'s first item');
  assert.deepEqual(s.lit, [], 'nothing lit before a key');
  s = await press('ArrowRight');
  assert.equal(s.input, 'keyboard');
  assert.equal(s.active, 'top:0', 'the first arrow reveals the caret, it does not move');
  oneLit(s, 'caret');
  s = await press('ArrowRight');
  assert.equal(s.active, 'top:1');
  oneLit(s, 'right');
  s = await press('ArrowDown');
  assert.equal(s.active, 'one:1', 'entered below by the goal x');
  oneLit(s, 'down');
  s = await press('ArrowLeft');
  assert.equal(s.active, 'one:0');
  s = await press('ArrowLeft');
  assert.equal(s.active, 'one:0', 'nothing that way: the move fails quietly');
  oneLit(s, 'edge');
});

test('a roving Tab stop: arrows cross tabindex=-1 items; Tab leaves the row in one press, Shift+Tab returns to its stop', async () => {
  let s = await press('ArrowRight', 3);
  assert.equal(s.active, 'one:3', 'three tabindex=-1 links crossed by arrows');
  assert.deepEqual(s.tabStops, ['one:3'], 'the row keeps one Tab stop, on its focused item');
  s = await press('Tab');
  assert.equal(s.active, 'two:0', 'Tab leaves the row in one press');
  oneLit(s, 'tab');
  s = await press('Shift+Tab');
  assert.equal(s.active, 'one:3', 'Shift+Tab comes back to the stop');
  oneLit(s, 'shift-tab');
  s = await press('ArrowRight');
  assert.equal(s.active, 'one:4', 'the arrows still move after the stop moved (no stale zone list)');
});

test('Tab past either end of the page wraps to the other end in the key\'s own task', async () => {
  assert.equal(await call('focusKey', 'bottom:3'), true);
  let s = await press('Tab');
  assert.equal(s.active, 'top:0', 'past the last tab stop: the first');
  oneLit(s, 'wrap forward');
  s = await press('Shift+Tab');
  assert.equal(s.active, 'bottom:3', 'before the first: the last');
  oneLit(s, 'wrap backward');
  await page.evaluate(() => scrollTo(0, 0));
});

test('a letter skipped in place (tabindex -1 + data-focus-skip, as the alphabet rail does) is passed over by the next arrow', async () => {
  assert.equal(await call('focusKey', 'letter:A'), true);
  let s = await press('ArrowDown');
  assert.equal(s.active, 'letter:B', 'the column\'s item list is built (and cached) by this move');
  await call('toggle', 'letter:C', 'skip', true);
  s = await press('ArrowDown');
  assert.equal(s.active, 'letter:D', 'C was skipped in place: the next arrow passes it, never lands on C');
  oneLit(s, 'skip');
  await call('toggle', 'letter:C', 'skip', false);
  s = await press('ArrowUp');
  assert.equal(s.active, 'letter:C', 'enabled again in place: the next arrow reaches it');
});

test('disabled and hidden toggled in place, and back, are followed by the next arrow', async () => {
  let s = await press('ArrowDown');
  assert.equal(s.active, 'letter:D');
  await call('toggle', 'letter:E', 'disabled', true);
  s = await press('ArrowDown');
  assert.equal(s.active, 'letter:F', 'a disabled item is passed over');
  await call('toggle', 'letter:G', 'hidden', true);
  s = await press('ArrowDown');
  assert.equal(s.active, 'letter:H', 'a hidden item is passed over');
  oneLit(s, 'hidden');
  await call('toggle', 'letter:G', 'hidden', false);
  s = await press('ArrowUp');
  assert.equal(s.active, 'letter:G', 'shown again');
  s = await press('ArrowUp');
  assert.equal(s.active, 'letter:F');
  await call('toggle', 'letter:E', 'disabled', false);
  s = await press('ArrowUp');
  assert.equal(s.active, 'letter:E', 'enabled again');
  oneLit(s, 'enabled');
});

test('a held arrow is capped (move-scheduler CAPS.row) and nothing moves after key-up', async (t) => {
  assert.equal(await go('#/hold'), '#/hold');
  let s = await state();
  assert.equal(s.active, 'hold:0');
  oneLit(s, 'arrival');
  const key = (type, autoRepeat = false) => cdp.send('Input.dispatchKeyEvent', {
    type, key: 'ArrowRight', code: 'ArrowRight', windowsVirtualKeyCode: 39, nativeVirtualKeyCode: 39, autoRepeat,
  });
  // A 30 Hz auto-repeat (a fast keyboard) for 1.5 s.
  const holdMs = 1500;
  const started = Date.now();
  await key('rawKeyDown');
  while (Date.now() - started < holdMs) {
    await sleep(33);
    await key('rawKeyDown', true);
  }
  const held = Date.now() - started;
  await key('keyUp');
  await frames(1);
  const atRelease = index((await state()).active);
  await sleep(300);
  await frames(2);
  s = await state();
  const [early, late] = CAPS.row;
  const most = 1 + Math.ceil((early * RAMP_MS) / 1000) + Math.ceil((late * Math.max(0, held - RAMP_MS)) / 1000) + 2;
  t.diagnostic(`${atRelease} moves in ${held} ms held (bound ${most})`);
  assert.ok(atRelease >= 5, `the repeats were processed (${atRelease} moves in ${held} ms)`);
  assert.ok(atRelease <= most, `${atRelease} moves in ${held} ms: at most ${most} under the cap ${early}/${late} per second`);
  assert.equal(index(s.active), atRelease, 'no move after key-up (a pending move is dropped)');
  oneLit(s, 'after hold');
});

test('a fresh visit forgets the view\'s zone memory, Back restores it (the router begins a visit on every mount)', async () => {
  assert.equal(await freshA(), '#/a');
  let s = await press('ArrowDown');
  assert.equal(s.active, 'one:0');
  s = await press('ArrowRight', 4);
  assert.equal(s.active, 'one:4', 'row:one remembers item 4 for this visit');
  s = await press('ArrowUp');
  s = await press('ArrowDown');
  assert.equal(s.active, 'one:4', 'same visit: the row is re-entered at its memory');
  await go('#/b');
  assert.equal(await go('#/a'), '#/a', 'a link to the same view: a new visit, not Back');
  s = await state();
  assert.equal(s.active, 'top:0');
  s = await press('ArrowDown');
  assert.equal(s.active, 'one:0', 'a fresh visit enters by the goal x, not the last visit\'s item 4');
  oneLit(s, 'fresh');
  s = await press('ArrowRight', 4);
  assert.equal(s.active, 'one:4');
  await go('#/b');
  assert.equal(await back(), '#/a');
  s = await state();
  assert.equal(s.active, 'one:4', 'Back lands on the item it left');
  oneLit(s, 'back');
  await press('ArrowUp');
  s = await press('ArrowDown');
  assert.equal(s.active, 'one:4', 'Back re-seeded the row\'s memory from the route snapshot');
});

test('the first arrow after the page was scrolled away from the caret lights an item on screen and does not scroll', async () => {
  assert.equal(await freshA(), '#/a');
  assert.equal(await call('focusKey', 'two:2'), true); // the keys' caret
  const box = await page.evaluate(() => {
    const r = document.querySelector('[data-focus-key="two:4"]').getBoundingClientRect();
    return { x: r.left + r.width / 2, y: r.top + r.height / 2 };
  });
  await page.mouse.move(box.x - 30, box.y, { steps: 3 });
  await page.mouse.move(box.x, box.y, { steps: 3 });
  await frames(2);
  let s = await state();
  assert.equal(s.input, 'pointer');
  assert.deepEqual(s.lit, ['two:4'], 'hovered: current');
  assert.equal(s.active, 'two:2', 'hover lights, it does not move the keyboard\'s caret');
  await page.mouse.move(box.x, 640, { steps: 4 }); // straight down into the blank spacer: over nothing focusable
  await frames(2);
  s = await state();
  assert.deepEqual(s.lit, [], 'over nothing: nothing lit');
  assert.equal(s.active, 'two:2', 'the caret stays where the keys left it');
  await page.evaluate(() => {
    const r = document.querySelector('[data-focus-zone-key="row:bottom"]').getBoundingClientRect();
    scrollTo(0, Math.round(r.top + scrollY - innerHeight / 2));
  });
  await frames(2);
  const scrolled = (await state()).scrollY;
  assert.ok(scrolled > 1000, 'the page was scrolled away from the caret');
  s = await press('ArrowDown');
  oneLit(s, 'first key');
  assert.equal(s.litBox.onScreen, true, `the lit item is on screen (${s.lit} at ${JSON.stringify(s.litBox)})`);
  assert.match(s.active, /^bottom:/, 'the item in the zone nearest the window\'s middle takes over');
  assert.equal(s.scrollY, scrolled, 'no page scroll on the first key');
  s = await press('ArrowLeft');
  assert.equal(s.scrollY, scrolled, 'the next key moves on screen, no jump back to the old caret');
  oneLit(s, 'second key');
  await page.evaluate(() => scrollTo(0, 0));
});

test('the first arrow after a scroll that left the caret 60 % on screen lights it in place: the window does not move', async () => {
  assert.equal(await freshA(), '#/a');
  assert.equal(await call('focusKey', 'bottom:1'), true); // the keys' caret
  await sleep(450); // its reveal glide is over
  // Scroll so the bottom row shows only its top 60 % at the window's bottom edge, then hover the caret.
  const cut = await page.evaluate(() => {
    const r = document.querySelector('[data-focus-key="bottom:1"]').getBoundingClientRect();
    scrollTo(0, Math.round(r.top + scrollY - innerHeight + 0.6 * r.height));
    const a = document.querySelector('[data-focus-key="bottom:1"]').getBoundingClientRect();
    return { x: Math.round(a.left + a.width / 2), y: Math.round(a.top + 10), share: (innerHeight - a.top) / a.height };
  });
  assert.ok(cut.share >= 0.5 && cut.share < 0.75, `bottom:1 is 50–75 % on screen (${cut.share.toFixed(2)})`);
  await page.mouse.move(cut.x - 40, cut.y, { steps: 2 });
  await page.mouse.move(cut.x, cut.y, { steps: 3 });
  await frames(2);
  let s = await state();
  assert.equal(s.active, 'bottom:1', 'the caret');
  await page.mouse.move(cut.x, cut.y - 120, { steps: 4 }); // straight up into the blank spacer: over nothing focusable
  await frames(2);
  s = await state();
  assert.deepEqual(s.lit, [], 'over nothing: nothing lit');
  assert.equal(s.active, 'bottom:1', 'the caret stays where it was');
  const scrolled = s.scrollY;
  const settle = async () => { await frames(2); await sleep(450); await frames(2); return state(); }; // a reveal glide would be over
  await page.keyboard.press('ArrowDown');
  s = await settle();
  oneLit(s, 'first key');
  assert.equal(s.active, 'bottom:1', 'the caret is lit where it is (not handed over, not moved from)');
  assert.equal(s.scrollY, scrolled, `no window scroll on the press that shows the caret (${scrolled} → ${s.scrollY})`);
  s = await press('ArrowRight');
  s = await settle();
  oneLit(s, 'second key');
  assert.equal(s.active, 'bottom:2', 'the next press moves');
  await page.evaluate(() => scrollTo(0, 0));
});

test('a layer closing over an opener that was re-rendered away returns by focus key, then by zone + index, never <body>', async () => {
  const peek = () => page.evaluate(() => window.fx.sampler.peek());
  assert.equal(await freshA(), '#/a');
  await press('ArrowDown', 2);
  assert.equal(await call('focusKey', 'two:3'), true);
  let opened = await call('openLayer');
  assert.deepEqual(opened.opener, { focusKey: 'two:3', zoneKey: 'row:two', index: 3 });
  assert.equal((await state()).active, 'dialog:ok');
  await call('rerender', 'row:two'); // the opener's element is gone; a new one carries its key
  let before = await peek();
  let s = await press('Escape');
  await frames(3);
  let after = await peek();
  assert.equal(s.active, 'two:3', 'the opener\'s key, re-queried');
  oneLit(s, 'returned by key');
  assert.equal(after.body - before.body, 0, 'no frame with focus on <body>');

  opened = await call('openLayer');
  assert.equal(opened.opener.focusKey, 'two:3');
  await call('rerender', 'row:two', { rekey: true }); // re-keyed (autoplay re-keys the Continue tile): two:10…two:15
  before = await peek();
  s = await press('Escape');
  await frames(3);
  after = await peek();
  assert.equal(s.active, 'two:13', 'nothing by that key: the item now at the opener\'s zone + index');
  oneLit(s, 'returned by zone + index');
  assert.equal(after.body - before.body, 0, 'no frame with focus on <body>');
});

test('a layer closed with the pointer over an opener cut by the window\'s edge: focus returns, the page does not move', async () => {
  assert.equal(await freshA(), '#/a');
  // Scroll so the bottom row shows only its top 30 px at the window's bottom edge, then click its second item (the opener).
  const cut = await page.evaluate(() => {
    const r = document.querySelector('[data-focus-key="bottom:1"]').getBoundingClientRect();
    scrollTo(0, Math.round(r.top + scrollY - innerHeight + 30));
    const a = document.querySelector('[data-focus-key="bottom:1"]').getBoundingClientRect();
    return { x: Math.round(a.left + a.width / 2), y: Math.round(innerHeight - 12), top: Math.round(a.top), bottom: Math.round(a.bottom), innerHeight };
  });
  assert.ok(cut.bottom > cut.innerHeight && cut.top < cut.innerHeight, `bottom:1 is cut by the edge (${cut.top}–${cut.bottom})`);
  await page.mouse.move(cut.x - 40, cut.y, { steps: 2 });
  await page.mouse.move(cut.x, cut.y, { steps: 3 });
  await page.mouse.down();
  await page.mouse.up();
  await frames(2);
  let s = await state();
  assert.equal(s.input, 'pointer');
  assert.equal(s.active, 'bottom:1', 'the clicked opener has DOM focus');
  const scrolled = s.scrollY;
  const settle = async () => { await frames(2); await sleep(450); await frames(2); return state(); }; // a reveal glide would be over
  // Closed by the pointer (no key: an Escape keydown would switch to keyboard modality). Opener still there.
  let opened = await call('openLayer');
  assert.equal(opened.opener.focusKey, 'bottom:1');
  await call('closeLayer');
  s = await settle();
  assert.equal(s.active, 'bottom:1', 'focus is back on the opener');
  assert.equal(s.scrollY, scrolled, 'the page stays where the user put it (no glide toward the cut opener)');
  // The opener re-keyed while the layer was up (autoplay): the zone + index step, same rule.
  opened = await call('openLayer');
  await call('rerender', 'row:bottom', { rekey: true });
  await call('closeLayer');
  s = await settle();
  assert.equal(s.active, 'bottom:11', 'the item now at the opener\'s zone + index');
  assert.equal(s.scrollY, scrolled, 'zone + index in pointer modality: no scroll either');
  // Control: the same close by keyboard (Escape) lights the opener and reveals it whole.
  opened = await call('openLayer');
  s = await press('Escape');
  s = await settle();
  assert.equal(s.input, 'keyboard');
  assert.equal(s.active, 'bottom:11');
  oneLit(s, 'keyboard return');
  assert.ok(s.scrollY > scrolled, `keyboard: revealed (scrollY ${scrolled} → ${s.scrollY})`);
  assert.equal(s.litBox.onScreen, true, 'and whole on screen');
  await call('rerender', 'row:bottom');
  await page.evaluate(() => scrollTo(0, 0));
});

test('the wheel after keys is pointer use: the key\'s item and its dimmed row give way at once, nothing scrolls by itself', async () => {
  assert.equal(await freshA(), '#/a');
  await page.evaluate(() => scrollTo(0, 0));
  await page.mouse.move(5, 5);
  await press('ArrowRight'); // keyboard modality (the first arrow shows the caret)
  await page.evaluate(() => window.fx.focusKey('one:2'));
  await frames(2);
  let s = await state();
  assert.equal(s.input, 'keyboard');
  assert.equal(s.active, 'one:2');
  oneLit(s, 'keys');
  assert.ok(await page.evaluate(() => document.querySelectorAll('[data-recede]').length) > 0, 'keys: the current row dims the rest');
  const over = await page.evaluate(() => {
    const r = document.querySelector('[data-focus-key="two:3"]').getBoundingClientRect();
    return { x: r.left + r.width / 2, y: r.top + r.height / 2 };
  });
  // Only the wheel: no pointer move since the key.
  await page.evaluate(({ x, y }) => {
    document.elementFromPoint(x, y).dispatchEvent(new WheelEvent('wheel', { deltaY: 1, clientX: x, clientY: y, bubbles: true, cancelable: true }));
  }, over);
  await frames(2);
  s = await state();
  assert.equal(s.input, 'pointer', 'the wheel switched to pointer modality');
  assert.equal(await page.evaluate(() => document.querySelectorAll('[data-recede]').length), 0, 'nothing dimmed any more');
  assert.deepEqual(s.lit, ['two:3'], 'what is under the wheel is current');
  assert.equal(s.scrollY, 0, 'the switch itself scrolls nothing');
});

test('hover lights, it never moves the keyboard\'s caret: the next keys go on from where the keys left it', async () => {
  assert.equal(await freshA(), '#/a');
  await page.evaluate(() => scrollTo(0, 0));
  await page.mouse.move(5, 5);
  await press('ArrowRight'); // keyboard modality (the first arrow shows the caret)
  let s = await press('ArrowDown');
  assert.equal(s.active, 'one:0');
  const over = await page.evaluate(() => {
    const r = document.querySelector('[data-focus-key="top:3"]').getBoundingClientRect();
    return { x: r.left + r.width / 2, y: r.top + r.height / 2 };
  });
  await page.mouse.move(over.x - 30, over.y, { steps: 3 });
  await page.mouse.move(over.x, over.y, { steps: 3 });
  await frames(2);
  s = await state();
  assert.equal(s.input, 'pointer');
  assert.deepEqual(s.lit, ['top:3'], 'the hovered item is lit');
  assert.equal(s.active, 'one:0', 'the caret stays where the keys left it');
  // Enter while the pointer lights another item only shows the caret: nothing unseen is activated.
  const clicks = await page.evaluate(() => {
    window.__fxClicks = [];
    document.addEventListener('click', (e) => window.__fxClicks.push(e.target.closest('[data-focus-key]')?.dataset.focusKey), { capture: true });
    return true;
  });
  assert.equal(clicks, true);
  s = await press('Enter');
  assert.equal(s.active, 'one:0');
  oneLit(s, 'Enter shows the caret');
  assert.deepEqual(await page.evaluate(() => window.__fxClicks), [], 'and activates nothing');
  // Back to the pointer over top:3, then an arrow: the caret is shown where it is, never moved from the pointer's item.
  await page.mouse.move(over.x - 20, over.y, { steps: 3 });
  await page.mouse.move(over.x, over.y, { steps: 3 });
  await frames(2);
  s = await press('ArrowRight');
  assert.equal(s.active, 'one:0', 'the first arrow shows the caret, not a move from the hovered item');
  oneLit(s, 'first arrow');
  s = await press('ArrowRight');
  assert.equal(s.active, 'one:1', 'the next arrow moves from the caret');
  oneLit(s, 'second arrow');
  await page.evaluate(() => { window.__fxClicks = null; });
});

test('typing a space or moving the caret in a text field is not keyboard use: the pointer\'s look stays', async () => {
  assert.equal(await freshA(), '#/a');
  await page.evaluate(() => {
    const input = document.createElement('input');
    input.id = 'fx-typing';
    input.style.cssText = 'position:fixed;left:10px;bottom:10px;width:200px';
    document.body.append(input);
  });
  const box = await page.locator('#fx-typing').boundingBox();
  await page.mouse.click(box.x + 20, box.y + box.height / 2);
  await frames(2);
  assert.equal((await state()).input, 'pointer');
  await page.keyboard.type('the bear');
  await page.keyboard.press('ArrowLeft');
  await page.keyboard.press('ArrowRight');
  await frames(2);
  assert.equal((await state()).input, 'pointer', 'typing kept the pointer look');
  assert.equal(await page.evaluate(() => document.getElementById('fx-typing').value), 'the bear');
  await page.evaluate(() => document.getElementById('fx-typing').remove());
});

test('over the whole run: never two items lit in one frame, never a frame with focus on <body>', async () => {
  const run = await page.evaluate(() => window.fx.sampler.stop());
  assert.ok(run.frames > 60, `the sampler ran (${run.frames} frames)`);
  assert.equal(run.twoLit, 0, 'frames with two lit');
  assert.equal(run.body, 0, 'frames with focus on <body>');
});

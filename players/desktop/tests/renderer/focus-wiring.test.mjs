// core/focus-wiring.js: the focus engine's adapters for keys.configure and the router, shared by main.js and
// the engine test's fixture. Here: every step of a layer's return order follows the modality rule — DOM focus
// only in pointer modality (no highlight, no page scroll), lit and revealed with the keyboard.
import test from 'node:test';
import assert from 'node:assert/strict';
import { createDom } from './fixtures/mini-dom.mjs';
import { setCurrent, currentElement, beginVisit } from '../../renderer/js/core/focus.js';
import { keysFocusEnv, routerFocus, ACTIVATABLE } from '../../renderer/js/core/focus-wiring.js';

function page(input) {
  const dom = createDom({ width: 1920, height: 1080 });
  dom.install();
  globalThis.requestAnimationFrame = () => 0;
  globalThis.cancelAnimationFrame = () => {};
  globalThis.ResizeObserver = class { observe() {} disconnect() {} unobserve() {} };
  dom.document.documentElement.setAttribute('data-input', input);
  setCurrent(null);
  dom.document.activeElement = dom.document.body;
  beginVisit();
  // #view (the outlet) holding an episode column whose first row sits below the window.
  const view = dom.el('main', { id: 'view', tabindex: '-1' });
  const column = dom.el('div', { 'data-focus-zone': 'column', 'data-focus-zone-key': 'episodes' });
  const rows = [0, 1].map((index) => dom.layout(dom.el('a', { href: `#/e${index}`, 'data-focus-key': `item-${index}` }), { left: 96, top: 1200 + index * 150, width: 900, height: 140 }));
  column.append(...rows);
  dom.layout(column, { left: 96, top: 1200, width: 900, height: 300 });
  view.append(column);
  dom.layout(view, { left: 0, top: 0, width: 1920, height: 1600 });
  dom.root.append(view);
  return { dom, rows };
}

test('the wiring\'s return steps in pointer modality: focus by element, by zone + index and the view\'s first item, none scrolls or lights', () => {
  const env = keysFocusEnv();
  const { dom, rows } = page('pointer');
  assert.equal(env.focusElement(rows[1]), true);
  assert.equal(dom.document.activeElement, rows[1]);
  dom.document.activeElement = dom.document.body;
  assert.equal(env.focusZoneIndex('episodes', 1, dom.root), true);
  assert.equal(dom.document.activeElement, rows[1]);
  dom.document.activeElement = dom.document.body;
  assert.equal(env.focusFirst(dom.root), true, 'the last step lands on the view\'s first item');
  assert.equal(dom.document.activeElement, rows[0]);
  assert.equal(currentElement(), null, 'nothing lit');
  assert.deepEqual(dom.scrolls, [], 'nothing scrolled');
});

test('the same steps by keyboard light the item and reveal it', () => {
  const env = keysFocusEnv();
  const { dom, rows } = page('keyboard');
  assert.equal(env.focusFirst(dom.root), true);
  assert.equal(currentElement(), rows[0], 'lit');
  assert.equal(dom.scrolls.length, 1, 'revealed');
});

test('routerFocus: capture and beginVisit are the engine\'s; restore and initial are the caller\'s; OK activates links and buttons', () => {
  const restore = () => 'r';
  const initial = () => 'i';
  const adapter = routerFocus({ restore, initial });
  assert.equal(adapter.restore, restore);
  assert.equal(adapter.initial, initial);
  assert.equal(typeof adapter.capture, 'function');
  assert.equal(typeof adapter.beginVisit, 'function');
  assert.match(ACTIVATABLE, /a\[href\]/);
  assert.match(ACTIVATABLE, /\[role="switch"\]/);
});

// core/dom-move.js: repeat()'s reorders move connected nodes with moveBefore() (focus and motion kept), and fall
// back to insertBefore for new nodes, detached trees and refused moves.
import test from 'node:test';
import assert from 'node:assert/strict';
import { moveOrInsert } from '../../renderer/js/core/dom-move.js';

function fakeContainer({ connected = true, moveBefore = true, refuse = false } = {}) {
  const calls = [];
  const container = {
    isConnected: connected,
    calls,
    insert(node, ref) { calls.push(['insert', node.name, ref?.name ?? null]); node.parentNode = this; return node; },
  };
  if (moveBefore) {
    container.moveBefore = (node, ref) => {
      if (refuse) throw new Error('HierarchyRequestError');
      calls.push(['move', node.name, ref?.name ?? null]);
    };
  }
  return container;
}

test('a node already in a connected container moves with moveBefore', () => {
  const container = fakeContainer();
  const node = { name: 'tile-3', parentNode: container };
  const ref = { name: 'tile-1', parentNode: container };
  assert.equal(moveOrInsert(container, node, ref, container.insert), node);
  assert.deepEqual(container.calls, [['move', 'tile-3', 'tile-1']]);
  moveOrInsert(container, node, undefined, container.insert);
  assert.deepEqual(container.calls.at(-1), ['move', 'tile-3', null], 'no ref: to the end');
});

test('new nodes, detached containers, engines without moveBefore and refused moves insert as before', () => {
  const fresh = fakeContainer();
  moveOrInsert(fresh, { name: 'marker', parentNode: null }, null, fresh.insert);
  assert.deepEqual(fresh.calls, [['insert', 'marker', null]]);
  const detached = fakeContainer({ connected: false });
  moveOrInsert(detached, { name: 'a', parentNode: detached }, null, detached.insert);
  assert.deepEqual(detached.calls, [['insert', 'a', null]]);
  const old = fakeContainer({ moveBefore: false });
  moveOrInsert(old, { name: 'b', parentNode: old }, null, old.insert);
  assert.deepEqual(old.calls, [['insert', 'b', null]]);
  const refusing = fakeContainer({ refuse: true });
  moveOrInsert(refusing, { name: 'c', parentNode: refusing }, null, refusing.insert);
  assert.deepEqual(refusing.calls, [['insert', 'c', null]]);
});

// render.js MovingRepeatDirective (the shim itself). render.js loads lit-html,
// which needs a few DOM globals at import; the keyed diff itself (lit's) is replaced by a stub that reorders through
// the container, so the test sees exactly what the directive adds: the own insertBefore during update(), and only then.
async function movingRepeat() {
  globalThis.document ??= { createTreeWalker: () => ({}), createComment: () => ({}), createElement: () => ({}) };
  globalThis.HTMLElement ??= class {};
  globalThis.customElements ??= { define() {}, get() {} };
  globalThis.Node ??= class { insertBefore(node) { this.native = (this.native ?? 0) + 1; return node; } };
  const { repeat } = await import('../../renderer/js/core/render.js');
  const Moving = repeat([], (item) => item, () => '')._$litDirective$;
  const Lit = Object.getPrototypeOf(Moving.prototype);
  return { Moving, Lit };
}

function container() {
  const calls = [];
  const element = Object.create(globalThis.Node.prototype);
  Object.assign(element, { isConnected: true, calls, moveBefore(node, ref) { calls.push(['move', node.name, ref?.name ?? null]); } });
  return element;
}

test('repeat(): the container inserts through moveOrInsert only while the keyed diff runs, then the override is gone', async () => {
  const { Moving, Lit } = await movingRepeat();
  const original = Lit.update;
  const box = container();
  const seen = [];
  Lit.update = function update(part) {
    const host = part.parentNode;
    seen.push(Object.hasOwn(host, 'insertBefore'));
    const moved = { name: 'tile-3', parentNode: host };
    host.insertBefore(moved, { name: 'tile-1' }); // a reorder: an item already in the list
    host.insertBefore({ name: 'tile-9', parentNode: null }, null); // a new item
    return 'done';
  };
  try {
    const directive = new Moving({ type: 2 });
    assert.equal(directive.update({ parentNode: box }, [[], (item) => item, () => '']), 'done');
    assert.deepEqual(seen, [true], 'own insertBefore during the update');
    assert.deepEqual(box.calls, [['move', 'tile-3', 'tile-1']], 'the reorder moved with moveBefore (focus and motion kept)');
    assert.equal(box.native, 1, 'the new item went through the native insertBefore');
    assert.equal(Object.hasOwn(box, 'insertBefore'), false, 'removed afterwards');
  } finally {
    Lit.update = original;
  }
});

test('repeat(): the override is removed even when the diff throws, and never set without moveBefore', async () => {
  const { Moving, Lit } = await movingRepeat();
  const original = Lit.update;
  const box = container();
  Lit.update = () => { throw new Error('diff failed'); };
  try {
    const directive = new Moving({ type: 2 });
    assert.throws(() => directive.update({ parentNode: box }, [[], (item) => item, () => '']), /diff failed/);
    assert.equal(Object.hasOwn(box, 'insertBefore'), false, 'finally removed it');
    const old = Object.create(globalThis.Node.prototype); // a container without moveBefore (older engines)
    let own = null;
    Lit.update = (part) => { own = Object.hasOwn(part.parentNode, 'insertBefore'); };
    directive.update({ parentNode: old }, [[], (item) => item, () => '']);
    assert.equal(own, false, 'no shim at all without moveBefore');
  } finally {
    Lit.update = original;
  }
});

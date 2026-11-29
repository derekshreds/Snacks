// Toast stack rules (components/toast-model.js): durations, the visible cap, and the transform offsets of the
// stack (a toast arriving or leaving slides the others; nothing moves in layout).
import test from 'node:test';
import assert from 'node:assert/strict';
import { durationFor, overflow, stackOffsets, MAX_VISIBLE, actionTarget, reachDirection } from '../../renderer/js/components/toast-model.js';

test('durations: info, error, with an action, and an explicit one (0 = until dismissed)', () => {
  assert.equal(durationFor({ kind: 'info' }), 3800);
  assert.equal(durationFor({ kind: 'success' }), 3800);
  assert.equal(durationFor({ kind: 'error' }), 6000);
  assert.equal(durationFor({ kind: 'info', action: { label: 'Retry' } }), 7000);
  assert.equal(durationFor({ kind: 'error', duration: 0 }), 0);
  assert.equal(durationFor({ duration: 1500, action: { label: 'Undo' } }), 1500);
  assert.equal(durationFor({ duration: -1 }), 3800, 'a nonsense duration falls back');
  assert.equal(durationFor(), 3800);
});

test('the oldest visible toasts beyond the cap leave first; leaving ones do not count', () => {
  const list = ['a', 'b', 'c', 'd', 'e'].map((id) => ({ id, leaving: false }));
  assert.deepEqual(overflow(list, MAX_VISIBLE), ['a', 'b']);
  list[0].leaving = true;
  assert.deepEqual(overflow(list, MAX_VISIBLE), ['b']);
  assert.deepEqual(overflow(list.slice(0, 2)), []);
});

test('stack offsets: newest at the bottom edge, each older one lifted by the heights and gaps below it', () => {
  assert.deepEqual(stackOffsets([48, 64, 48], 8), [128, 56, 0]);
  assert.deepEqual(stackOffsets([50], 8), [0]);
  assert.deepEqual(stackOffsets([], 8), []);
  assert.deepEqual(stackOffsets([47.6, 48.2], 8.5), [57, 0], 'whole px');
  assert.deepEqual(stackOffsets([48, undefined, 48], 8), [64, 56, 0], 'an unmeasured toast counts as 0 high');
});

test('actionTarget / reachDirection: a remote reaches the newest notice with an action, by a failed vertical move', () => {
  assert.equal(actionTarget([]), null);
  assert.equal(actionTarget([{ id: 'a' }, { id: 'b' }]), null, 'no action: nothing to reach');
  assert.equal(actionTarget([{ id: 'a', action: {} }, { id: 'b' }, { id: 'c', action: {}, leaving: true }]), 'a', 'a leaving one is skipped');
  assert.equal(actionTarget([{ id: 'a', action: {} }, { id: 'b', action: {} }]), 'b', 'the newest');
  assert.equal(reachDirection('down'), true);
  assert.equal(reachDirection('up'), true);
  assert.equal(reachDirection('left'), false, 'a row end is common and accidental: never enters the notice');
  assert.equal(reachDirection('down', { repeat: false }), true, 'a fresh press past the last row');
});

test('reachDirection: a held arrow running into the edge never enters the notice', () => {
  assert.equal(reachDirection('down', { repeat: true }), false, 'holding Down to the end of a grid stops there');
  assert.equal(reachDirection('up', { repeat: true }), false);
  assert.equal(reachDirection('down', {}), true, 'no flag = a fresh press');
});

// core/ui-prefs.js: Home previews and High-visibility focus are shell device prefs, read synchronously from
// the shell's cached copy; values kept in localStorage are moved into the shell once.
import test from 'node:test';
import assert from 'node:assert/strict';

const stored = { device: { tvMode: false, homePreviews: 'on', highVisibilityFocus: false } };
const writes = [];
globalThis.snacks = {
  shell: {
    prefs: {
      get: async () => structuredClone(stored),
      set: async (partial) => {
        writes.push(partial);
        Object.assign(stored.device, partial.device ?? {});
        return structuredClone(stored);
      },
    },
  },
};
const memory = new Map([['snacks.ui.highVisibilityFocus', 'true'], ['snacks.ui.homePreviews', '"loud"']]);
globalThis.localStorage = {
  getItem: (key) => (memory.has(key) ? memory.get(key) : null),
  setItem: (key, value) => memory.set(key, String(value)),
  removeItem: (key) => memory.delete(key),
};

const { shell } = await import('../../renderer/js/core/shell.js');
const { uiPrefs, migrateUiPrefs, isTv } = await import('../../renderer/js/core/ui-prefs.js');

test('defaults come from the shell copy; a localStorage value moves into the shell once', async () => {
  await shell.prefs.load();
  assert.equal(uiPrefs.get('homePreviews'), 'on');
  assert.equal(uiPrefs.get('highVisibilityFocus'), false);
  await migrateUiPrefs();
  assert.deepEqual(writes.at(-1), { device: { highVisibilityFocus: true } }, 'only valid values that differ from the default');
  assert.equal(uiPrefs.get('highVisibilityFocus'), true);
  assert.equal(memory.size, 0, 'the legacy keys are forgotten');
  const before = writes.length;
  await migrateUiPrefs();
  assert.equal(writes.length, before, 'nothing left to migrate');
});

test('set validates, updates the synchronous read at once, persists through the shell and notifies', async () => {
  const seen = [];
  const off = uiPrefs.subscribe((prefs) => seen.push(prefs));
  assert.equal(uiPrefs.set('homePreviews', 'muted'), false);
  assert.equal(uiPrefs.set('highVisibilityFocus', 'yes'), false);
  assert.equal(uiPrefs.set('homePreviews', 'off'), true);
  assert.equal(uiPrefs.get('homePreviews'), 'off', 'synchronous');
  await new Promise((resolve) => setImmediate(resolve));
  assert.equal(stored.device.homePreviews, 'off', 'written to the shell');
  assert.deepEqual(seen.at(-1), { homePreviews: 'off', highVisibilityFocus: true, navigationSounds: true });
  assert.equal(uiPrefs.set('navigationSounds', 'off'), false);
  assert.equal(uiPrefs.set('navigationSounds', false), true);
  assert.equal(uiPrefs.get('navigationSounds'), false, 'the cursor\'s tick turned off');
  assert.deepEqual(seen.at(-1), { homePreviews: 'off', highVisibilityFocus: true, navigationSounds: false });
  const count = seen.length;
  await shell.prefs.set({ device: { tvMode: true } });
  assert.equal(seen.length, count, 'other device prefs do not notify UI listeners');
  off();
  assert.equal(uiPrefs.get('unknown'), undefined);
});

test('isTv() reads html[data-tv] at call time; false without a document (the one definition)', () => {
  const saved = Object.getOwnPropertyDescriptor(globalThis, 'document');
  try {
    delete globalThis.document;
    assert.equal(isTv(), false, 'no document (node, a worker)');
    const attributes = new Set();
    globalThis.document = { documentElement: { hasAttribute: (name) => attributes.has(name) } };
    assert.equal(isTv(), false);
    attributes.add('data-tv');
    assert.equal(isTv(), true, 'switched on in Settings: the next call sees it');
    attributes.delete('data-tv');
    assert.equal(isTv(), false);
    globalThis.document = { documentElement: null };
    assert.equal(isTv(), false);
  } finally {
    if (saved) Object.defineProperty(globalThis, 'document', saved);
    else delete globalThis.document;
  }
});

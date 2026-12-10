// Now Playing's visualizer rules (renderer/js/music/visuals/model.js): Fluid by default, a stored choice kept only when it
// is a style or Off, the Visualizer menu (the styles the engine draws, then Off, the current one checked), and the
// analyser's decibel shift for the volume.
import test from 'node:test';
import assert from 'node:assert/strict';
import {
  DEFAULT_VISUAL, VISUAL_OFF, VISUAL_PREF, VISUAL_STYLES, levelDb, rememberVisual, rememberedVisual, visualFrom, visualMenu,
} from '../../renderer/js/music/visuals/model.js';
import { VISUAL_ENGINE_STYLES } from '../../renderer/js/music/visuals/engine.js';

function memoryStorage(initial = {}) {
  const values = new Map(Object.entries(initial));
  return { getItem: (key) => (values.has(key) ? values.get(key) : null), setItem: (key, value) => values.set(key, String(value)), values };
}

test('Fluid is the default; a stored style or Off is kept, anything else is Fluid', () => {
  assert.equal(DEFAULT_VISUAL, 'fluid');
  assert.equal(visualFrom(null), 'fluid');
  assert.equal(visualFrom(undefined), 'fluid');
  assert.equal(visualFrom('liquid'), 'fluid', 'a name the menu no longer has');
  assert.equal(visualFrom('silk'), 'silk');
  assert.equal(visualFrom('ambient'), 'ambient');
  assert.equal(visualFrom(VISUAL_OFF), 'off');
});

test('the menu lists the styles the engine draws, in its order, then Off; the current one checked, a pick passed on', () => {
  assert.deepEqual(VISUAL_STYLES.map((style) => style.id), VISUAL_ENGINE_STYLES, 'the menu and the engine name the same styles');
  const picked = [];
  const items = visualMenu('dust', (id) => picked.push(id));
  assert.deepEqual(items.map((item) => item.label ?? item.kind), ['Fluid', 'Cover dust', 'Silk', 'Ambient cover', 'separator', 'Off']);
  assert.deepEqual(items.filter((item) => item.checked).map((item) => item.label), ['Cover dust']);
  items[2].onSelect();
  items[5].onSelect();
  assert.deepEqual(picked, ['silk', 'off']);
  assert.deepEqual(visualMenu('nonsense', () => {}).filter((item) => item.checked).map((item) => item.label), ['Fluid'], 'an unknown choice shows Fluid checked');
});

test('the analyser is shifted by the volume in dB: 0 at full volume, -12 dB at a quarter, never below -50; muted or silent: no shift', () => {
  assert.equal(levelDb(1, false), 0);
  assert.ok(Math.abs(levelDb(0.25, false) - -12.04) < 0.01);
  assert.equal(levelDb(0.001, false), -50);
  assert.equal(levelDb(0.5, true), 0);
  assert.equal(levelDb(0, false), 0);
  assert.equal(levelDb(3, false), 0, 'clamped to full volume');
});

test('the choice is remembered per device; storage that throws or holds nonsense gives Fluid', () => {
  const storage = memoryStorage();
  assert.equal(rememberedVisual(storage), 'fluid');
  rememberVisual('silk', storage);
  assert.equal(storage.values.get(VISUAL_PREF), 'silk');
  assert.equal(rememberedVisual(storage), 'silk');
  rememberVisual('off', storage);
  assert.equal(rememberedVisual(storage), 'off');
  assert.equal(rememberedVisual(memoryStorage({ [VISUAL_PREF]: 'nonsense' })), 'fluid');
  const broken = { getItem: () => { throw new Error('denied'); }, setItem: () => { throw new Error('denied'); } };
  assert.equal(rememberedVisual(broken), 'fluid');
  assert.doesNotThrow(() => rememberVisual('dust', broken));
});

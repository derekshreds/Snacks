'use strict';
// Device and per-profile preferences (shell.prefs).
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');
const { createPrefs } = require('../electron/prefs.cjs');

const KEY_A = 'p' + 'a'.repeat(32);
const KEY_B = 'p' + 'b'.repeat(32);

async function withDir(fn) {
  const dir = await fs.mkdtemp(path.join(os.tmpdir(), 'snacks-prefs-test-'));
  try { await fn(dir); } finally { await fs.rm(dir, { recursive: true, force: true }); }
}

test('defaults, device and per-profile values persist across reloads', () => withDir(async dir => {
  const prefs = createPrefs({ dataDir: dir });
  await prefs.load();
  assert.deepEqual(prefs.get(null), {
    device: { tvMode: false, reduceMotion: false, volume: 1, muted: false, dynamicRange: 'auto', homePreviews: 'on', highVisibilityFocus: false, navigationSounds: true, updateCheck: true, autoUpdate: false, sandboxNoteSeen: false },
    profile: { quality: 'auto', maxBitrate: null, subtitleSize: 'medium', subtitleBackground: 'shadow' },
  });
  await prefs.set({ device: { tvMode: true, volume: 0.25, dynamicRange: 'sdr' } }, null);
  const result = await prefs.set({ profile: { quality: '1080', maxBitrate: 8_000_000 } }, KEY_A);
  assert.equal(result.profile.quality, '1080');
  assert.equal(result.device.volume, 0.25);
  const reloaded = createPrefs({ dataDir: dir });
  await reloaded.load();
  assert.deepEqual(reloaded.get(KEY_A).profile, { quality: '1080', maxBitrate: 8_000_000, subtitleSize: 'medium', subtitleBackground: 'shadow' });
  assert.equal(reloaded.get(KEY_B).profile.quality, 'auto', 'profiles are isolated');
  assert.equal(reloaded.get(KEY_B).device.tvMode, true, 'device prefs are shared');
  assert.equal(reloaded.get(KEY_B).device.dynamicRange, 'sdr', 'the SDR override is a device setting');
  const files = await fs.readdir(dir);
  assert.deepEqual(files, ['preferences.json']);
}));

test('unknown keys, invalid values and oversized payloads are rejected without writing', () => withDir(async dir => {
  const prefs = createPrefs({ dataDir: dir });
  await prefs.load();
  for (const partial of [
    { device: { volume: 2 } }, { device: { tvMode: 'yes' } }, { device: { dynamicRange: 'hdr' } }, { device: { theme: 'x' } }, { profile: { quality: '4k' } },
    { device: { homePreviews: true } }, { device: { homePreviews: 'muted' } }, { device: { highVisibilityFocus: 'on' } }, { device: { navigationSounds: 'off' } },
    { profile: { maxBitrate: 5 } }, { other: {} }, null, [], { device: [] },
  ]) await assert.rejects(prefs.set(partial, KEY_A), { code: 'bad_request' }, JSON.stringify(partial));
  await assert.rejects(prefs.set({ profile: { quality: '720' } }, null), { code: 'needs_auth' });
  assert.deepEqual(await fs.readdir(dir), []);
}));

test('updates: the check is on and automatic updates are off on a fresh device; both are device settings', () => withDir(async dir => {
  const prefs = createPrefs({ dataDir: dir });
  await prefs.load();
  assert.equal(prefs.get(null).device.updateCheck, true);
  assert.equal(prefs.get(null).device.autoUpdate, false);
  await assert.rejects(prefs.set({ device: { autoUpdate: 'yes' } }, null), { code: 'bad_request' });
  await prefs.set({ device: { autoUpdate: true } }, KEY_A);
  const reloaded = createPrefs({ dataDir: dir });
  await reloaded.load();
  assert.equal(reloaded.get(KEY_B).device.autoUpdate, true, 'one switch for the whole device, not per profile');
}));

test('legacy host preferences are migrated; forgotten profiles lose their prefs', () => withDir(async dir => {
  await fs.writeFile(path.join(dir, 'preferences.json'), JSON.stringify({ 'snacks.tvMode': true, 'snacks.volume': 0.5, 'snacks.muted': 'nope' }));
  const prefs = createPrefs({ dataDir: dir });
  await prefs.load();
  assert.deepEqual(prefs.get(null).device, { tvMode: true, reduceMotion: false, volume: 0.5, muted: false, dynamicRange: 'auto', homePreviews: 'on', highVisibilityFocus: false, navigationSounds: true, updateCheck: true, autoUpdate: false, sandboxNoteSeen: false });
  await prefs.set({ profile: { subtitleSize: 'large' } }, KEY_A);
  await prefs.removeProfile(KEY_A);
  const reloaded = createPrefs({ dataDir: dir });
  await reloaded.load();
  assert.equal(reloaded.get(KEY_A).profile.subtitleSize, 'medium');
  await fs.writeFile(path.join(dir, 'preferences.json'), '{broken');
  const broken = createPrefs({ dataDir: dir });
  await broken.load();
  assert.equal(broken.get(null).device.volume, 1);
}));

test('UI preferences: previews on Home and High-visibility focus are device settings', () => withDir(async dir => {
  const prefs = createPrefs({ dataDir: dir });
  await prefs.load();
  assert.equal(prefs.get(null).device.homePreviews, 'on');
  assert.equal(prefs.get(null).device.highVisibilityFocus, false);
  await prefs.set({ device: { homePreviews: 'off', highVisibilityFocus: true } }, null);
  const reloaded = createPrefs({ dataDir: dir });
  await reloaded.load();
  assert.equal(reloaded.get(KEY_A).device.homePreviews, 'off', 'shared by every profile on this device');
  assert.equal(reloaded.get(KEY_B).device.highVisibilityFocus, true);
  // A stored value that is no longer valid falls back to the default on load (never trusted blindly).
  await fs.writeFile(path.join(dir, 'preferences.json'), JSON.stringify({ version: 1, device: { homePreviews: 'loud', highVisibilityFocus: 1 }, profiles: {} }));
  const odd = createPrefs({ dataDir: dir });
  await odd.load();
  assert.equal(odd.get(null).device.homePreviews, 'on');
  assert.equal(odd.get(null).device.highVisibilityFocus, false);
}));

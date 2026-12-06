// Player controls logic: keyboard/remote map (desktop and TV), accelerating scrub that
// commits once, quality mapping (level lock / PATCH), Up Next / Skip / still-watching rules,
// trickplay geometry and the stats overlay rows.
import test from 'node:test';
import assert from 'node:assert/strict';
import { playerAction } from '../../renderer/js/player/keymap.js';
import { createScrub, scrubStep, holdSpeed, HOLD_START_SPEED, HOLD_STEP_MAX_MS, STREAK_MS } from '../../renderer/js/player/scrub.js';
import {
  variantForQuality, qualityForVariant, qualityOptions, autoLabel, qualityMenu, requestableRungs, sourceHeightOf,
  classOfSize, variantClass, sourceAspect, sourceClassOf, withLevelWidths, variantLabel,
} from '../../renderer/js/player/quality.js';
import {
  upNextStart, skipIntroTarget, endOverlay, createAutoplayGate, createCountdown, COUNTDOWN_SECONDS,
} from '../../renderer/js/player/up-next.js';
import { normalizeManifest, tileAt, preloadSheet } from '../../renderer/js/player/trickplay.js';
import { statsRows } from '../../renderer/js/player/stats.js';
import { setLocale } from '../../renderer/js/core/format.js';

setLocale('en-US');

const key = (k, extra = {}) => ({ key: k, metaKey: false, ctrlKey: false, altKey: false, ...extra });
const desktop = (focus = 'stage', extra = {}) => ({ tv: false, controlsVisible: true, blocking: false, focus, ...extra });
const tv = (focus = 'stage', extra = {}) => ({ tv: true, controlsVisible: false, blocking: false, focus, ...extra });

// ---- Keymap --------------------------------------------------------------------------------

test('keymap: Space/K toggle even with a button focused (never activates it)', () => {
  for (const focus of ['stage', 'control', 'scrubber', 'card', 'pill']) {
    assert.equal(playerAction(key(' '), desktop(focus)), 'toggle', focus);
    assert.equal(playerAction(key('k'), desktop(focus)), 'toggle', focus);
    assert.equal(playerAction(key('K'), desktop(focus)), 'toggle', focus);
  }
});

test('keymap: Enter activates a focused button, otherwise toggles; TV OK on hidden controls shows them', () => {
  for (const focus of ['control', 'card', 'pill', 'dialog']) assert.equal(playerAction(key('Enter'), desktop(focus)), null, focus);
  assert.equal(playerAction(key('Enter'), desktop('stage')), 'toggle');
  assert.equal(playerAction(key('Enter'), desktop('scrubber')), 'toggle');
  assert.equal(playerAction(key('Enter'), tv('stage')), 'showControls');
  assert.equal(playerAction(key('Enter'), tv('stage', { controlsVisible: true })), 'toggle');
  assert.equal(playerAction(key('Enter'), tv('control', { controlsVisible: true })), null);
});

test('keymap: desktop arrows always seek/volume, whatever is focused', () => {
  for (const focus of ['stage', 'control', 'scrubber', 'card', 'pill']) {
    assert.equal(playerAction(key('ArrowLeft'), desktop(focus)), 'scrub:-1', focus);
    assert.equal(playerAction(key('ArrowRight'), desktop(focus)), 'scrub:1', focus);
    assert.equal(playerAction(key('ArrowUp'), desktop(focus)), 'volume:1', focus);
    assert.equal(playerAction(key('ArrowDown'), desktop(focus)), 'volume:-1', focus);
  }
  assert.equal(playerAction(key('ArrowLeft'), desktop('volume')), 'volume:-1');
  assert.equal(playerAction(key('ArrowRight'), desktop('volume')), 'volume:1');
});

test('keymap: TV remote — hidden UI: ←/→ scrub, ↑ tracks, ↓ controls; visible: arrows navigate', () => {
  assert.equal(playerAction(key('ArrowLeft'), tv('stage')), 'scrub:-1');
  assert.equal(playerAction(key('ArrowRight'), tv('stage')), 'scrub:1');
  assert.equal(playerAction(key('ArrowUp'), tv('stage')), 'tracks');
  assert.equal(playerAction(key('ArrowDown'), tv('stage')), 'showControls');
  const visible = (focus) => tv(focus, { controlsVisible: true });
  assert.equal(playerAction(key('ArrowLeft'), visible('control')), null);
  assert.equal(playerAction(key('ArrowUp'), visible('control')), null);
  assert.equal(playerAction(key('ArrowRight'), visible('scrubber')), 'scrub:1', 'the focused scrubber scrubs');
  assert.equal(playerAction(key('ArrowRight'), visible('stage')), 'scrub:1');
  // Up Next card: arrows move between its buttons; a single Skip pill lets ←/→ scrub.
  assert.equal(playerAction(key('ArrowRight'), tv('card')), null);
  assert.equal(playerAction(key('ArrowUp'), tv('card')), null);
  assert.equal(playerAction(key('ArrowRight'), tv('pill')), 'scrub:1');
  assert.equal(playerAction(key('ArrowUp'), tv('pill')), 'tracks');
});

test('keymap: letter shortcuts, percent jumps, speed, modifiers pass through', () => {
  const cases = { j: 'seek:-10', l: 'seek:10', m: 'mute', f: 'fullscreen', c: 'subtitles', n: 'next', i: 'stats', '<': 'speed:-1', '>': 'speed:1' };
  for (const [k, action] of Object.entries(cases)) assert.equal(playerAction(key(k), desktop()), action, k);
  assert.equal(playerAction(key('M'), desktop()), 'mute');
  assert.equal(playerAction(key('0'), desktop()), 'percent:0');
  assert.equal(playerAction(key('5'), desktop()), 'percent:50');
  assert.equal(playerAction(key('9'), desktop()), 'percent:90');
  assert.equal(playerAction(key('f', { metaKey: true }), desktop()), null);
  assert.equal(playerAction(key('k', { ctrlKey: true }), desktop()), null, 'Ctrl/⌘K stays search');
  assert.equal(playerAction(key('Tab'), desktop()), null);
  assert.equal(playerAction(key('x'), desktop()), null);
});

test('keymap: a blocking card owns the keys except F and I', () => {
  const blocking = (focus) => desktop(focus, { blocking: true });
  for (const k of [' ', 'Enter', 'ArrowLeft', 'ArrowUp', 'k', 'm', 'n', '5']) {
    assert.equal(playerAction(key(k), blocking('dialog')), null, k);
    assert.equal(playerAction(key(k), blocking('stage')), null, k);
  }
  assert.equal(playerAction(key('f'), blocking('dialog')), 'fullscreen');
  assert.equal(playerAction(key('i'), blocking('stage')), 'stats');
});

// ---- Scrub ---------------------------------------------------------------------------------

test('scrub steps accelerate and are capped for short titles', () => {
  assert.deepEqual([1, 3, 4, 8, 9, 15, 16, 25, 26].map((n) => scrubStep(n, 7200)), [10, 10, 20, 20, 30, 30, 60, 60, 120]);
  assert.equal(scrubStep(30, 180), 10, 'a 3-minute short never jumps more than ~1/25');
  assert.equal(scrubStep(30, 1800), 72);
  assert.equal(scrubStep(30, 0), 120);
});

test('scrub: one gesture moves a preview and commits once; reversal restarts acceleration', () => {
  const scrub = createScrub({ tapGraceMs: 400 });
  assert.equal(scrub.active, false);
  assert.equal(scrub.commit(), null);
  assert.equal(scrub.press(1, { position: 100, duration: 3600 }), 110);
  assert.equal(scrub.press(1, { position: 999, duration: 3600, repeat: true }), 120, 'position is read only at gesture start');
  scrub.press(1, { duration: 3600, repeat: true });
  assert.equal(scrub.press(1, { duration: 3600, repeat: true }), 150, '4th move steps 20 s');
  assert.equal(scrub.press(-1, { duration: 3600 }), 140, 'reversal restarts at 10 s');
  assert.equal(scrub.release(), 0, 'a held key commits on release');
  assert.equal(scrub.commit(), 140);
  assert.equal(scrub.active, false);

  scrub.press(-1, { position: 5, duration: 3600 });
  assert.equal(scrub.preview, 0, 'clamped at 0');
  assert.equal(scrub.release(), 400, 'a TV tap waits for more taps');
  assert.equal(scrub.release(0), 0);
  scrub.cancel();
  assert.equal(scrub.commit(), null);

  scrub.press(1, { position: 3595, duration: 3600 });
  assert.equal(scrub.preview, 3599, 'never past the last second');
});

/** Taps `count` times, `every` ms apart, each committed on its release (desktop): the step of each tap. */
function tapSteps(scrub, { count, every, dir = 1, position = 3000, duration = 7200, from = 0 }) {
  const steps = [];
  for (let i = 0; i < count; i += 1) {
    const preview = scrub.press(dir, { position, duration, now: from + i * every });
    steps.push(Math.abs(preview - position));
    assert.equal(scrub.release(0), 0, 'a desktop tap commits at once');
    position = scrub.commit();
  }
  return steps;
}

test('scrub: quick taps carry on the run across commits; a lone tap and slow taps are unchanged', () => {
  assert.deepEqual(tapSteps(createScrub(), { count: 10, every: 200 }), [10, 10, 10, 20, 20, 20, 20, 20, 30, 30]);
  assert.deepEqual(tapSteps(createScrub(), { count: 1, every: 200 }), [10], 'a lone tap');
  assert.deepEqual(tapSteps(createScrub(), { count: 6, every: STREAK_MS + 1 }), [10, 10, 10, 10, 10, 10], 'taps further apart than the streak');

  const scrub = createScrub();
  tapSteps(scrub, { count: 5, every: 200 });
  assert.deepEqual(tapSteps(scrub, { count: 2, every: 200, from: 1000, dir: -1 }), [10, 10], 'reversing restarts the run');
  // A TV remote's taps, the gesture still open (not committed between them): a slower tap still starts again at 10 s.
  const remote = createScrub({ tapGraceMs: 400 });
  const previews = [0, 300, 1000, 1300, 1600].map((at) => remote.press(1, { position: 0, duration: 7200, now: at }));
  assert.deepEqual(previews, [10, 20, 30, 40, 50], 'no climb: the third tap came 700 ms after the second');
  tapSteps(scrub, { count: 5, every: 200, from: 2000 });
  scrub.press(1, { position: 3000, duration: 7200, now: 3000 });
  scrub.cancel();
  assert.deepEqual(tapSteps(scrub, { count: 1, every: 200, from: 3100 }), [10], 'Back (cancel) ends the run');
});

/** A hold from `position`: key-down at 0, the first repeat after `delay` ms, then every `every` ms. The preview after each press. */
function hold(scrub, { presses, every, delay = 400, position = 0, duration = 7200, clock = true }) {
  const at = (i) => (clock ? (i === 0 ? 0 : delay + (i - 1) * every) : null);
  const previews = [scrub.press(1, { position, duration, now: at(0) })];
  for (let i = 1; i < presses; i += 1) previews.push(scrub.press(1, { duration, repeat: true, now: at(i) }));
  return previews;
}

test('scrub: a held key is never slower than the ladder alone, and faster on a slow key repeat', () => {
  for (const every of [30, 50, 90]) {
    const ladder = hold(createScrub(), { presses: 120, every, clock: false });
    const timed = hold(createScrub(), { presses: 120, every });
    timed.forEach((preview, i) => assert.ok(preview >= ladder[i], `${every} ms repeat, press ${i + 1}: ${preview} < ${ladder[i]}`));
  }
  // A 2-hour film on a 90 ms repeat: an hour ahead within 3.5 s of holding (the ladder alone took 4.5 s).
  const previews = hold(createScrub(), { presses: 200, every: 90, delay: 375 });
  const press = previews.findIndex((preview) => preview >= 3600);
  assert.ok(press > 0 && 375 + (press - 1) * 90 <= 3500, `an hour ahead at press ${press + 1}`);
  assert.equal(holdSpeed(0, 7200), HOLD_START_SPEED);
  assert.equal(holdSpeed(10_000, 7200), 1800, 'a quarter of the title a second, at most 30 minutes a second');
  assert.equal(holdSpeed(10_000, 1320), 330);
  assert.equal(holdSpeed(10_000, 0), 300);
});

test('scrub: a gesture begun by a repeat (its key-down acted elsewhere) starts at the first step, whatever ran before', () => {
  const scrub = createScrub();
  hold(scrub, { presses: 70, every: 50 });
  scrub.commit();
  const first = scrub.press(1, { position: 1000, duration: 7200, repeat: true, now: 24_500 });
  assert.equal(first, 1010, 'the first step, not the earlier run\'s');
  assert.ok(scrub.press(1, { duration: 7200, repeat: true, now: 24_550 }) - first <= 20, 'and no leap after it');
});

test('scrub: a late or bunched repeat moves no more than HOLD_STEP_MAX_MS of travel', () => {
  const scrub = createScrub();
  scrub.press(1, { position: 0, duration: 7200, now: 0 });
  for (let at = 400; at <= 3000; at += 90) scrub.press(1, { duration: 7200, repeat: true, now: at });
  const before = scrub.preview;
  const after = scrub.press(1, { duration: 7200, repeat: true, now: 8000 });
  assert.ok(after - before <= Math.max(scrubStep(99, 7200), (1800 * HOLD_STEP_MAX_MS) / 1000), `${after - before} s in one late repeat`);
  assert.equal(scrub.release(), 0, 'a held key commits on release');
});

// ---- Quality -------------------------------------------------------------------------------

const ladder = [
  { id: '480', label: '480p', height: 480, bitrate: 1.2e6 },
  { id: 'orig', label: 'Original · 1080p', height: 1080, bitrate: 8e6 },
  { id: '720', label: '720p', height: 720, bitrate: 3e6 },
];

test('quality: preference → locked rung (null = Auto)', () => {
  assert.equal(variantForQuality(ladder, 'auto'), null);
  assert.equal(variantForQuality(ladder, null), null);
  assert.equal(variantForQuality(ladder, 'original'), 'orig');
  assert.equal(variantForQuality(ladder, '720'), '720');
  assert.equal(variantForQuality(ladder, '1080'), 'orig', 'a 1080p source has no separate 1080 rung');
  assert.equal(variantForQuality(ladder, '2160'), 'orig');
  assert.equal(variantForQuality(ladder, '480'), '480');
  assert.equal(variantForQuality(ladder.filter((v) => v.id !== 'orig'), 'original'), null);
  assert.equal(variantForQuality([{ id: '720', height: 720 }], '480'), null);
  assert.equal(variantForQuality(undefined, '720'), null);
});

test('quality: locked rung → quality to send when recreating the session', () => {
  assert.equal(qualityForVariant(ladder, null), 'auto');
  assert.equal(qualityForVariant(ladder, 'orig'), 'original');
  assert.equal(qualityForVariant(ladder, '720'), '720');
  assert.equal(qualityForVariant([{ id: 'v1', height: 1600 }], 'v1'), '2160', 'a 1600-line rung only fits the 2160 box');
  assert.equal(qualityForVariant([{ id: 'v2', height: 360 }], 'v2'), '480');
  assert.equal(qualityForVariant(ladder, 'gone'), 'auto');
});

test('quality: menu lists Original first, then rungs by height; Auto label names the playing rung', () => {
  assert.deepEqual(qualityOptions(ladder).map((o) => o.id), ['orig', '720', '480']);
  assert.equal(qualityOptions(ladder)[0].original, true);
  assert.deepEqual(qualityOptions(null), []);
  assert.equal(autoLabel(ladder, '720'), 'Auto · 720p');
  assert.equal(autoLabel(ladder, 'orig'), 'Auto · Original');
  assert.equal(autoLabel(ladder, null), 'Auto');
});

test('quality menu: Direct Stream with a short ladder offers the lower rungs through the server', () => {
  // A 1080p Original at 3.5 Mb/s gets no 1080 rung, so the master has the Original alone.
  const session = { method: 'directStream', versionId: 7, variants: [{ id: 'orig', label: 'Original · 1080p', height: 1080, bitrate: 3.5e6 }] };
  const rows = qualityMenu({ session, quality: { auto: true }, playing: 'orig' });
  assert.deepEqual(rows.map((row) => [row.key, row.action?.type, row.action?.value]), [
    ['q-auto', 'auto', 'auto'], ['q-orig', 'lock', 'orig'], ['q-get-720', 'patch', '720'], ['q-get-480', 'patch', '480'],
  ]);
  assert.equal(rows[0].label, 'Auto · Original');
  assert.equal(rows[0].checked, true);
  assert.equal(rows[2].hint, 'Transcoded');
});

test('quality menu: a full ladder is all client-side locks; nothing is requested twice (N rungs)', () => {
  const session = { method: 'directStream', variants: [
    { id: 'orig', label: 'Original · 4K', height: 2160, bitrate: 40e6 }, { id: '1080', label: '1080p', height: 1080, bitrate: 8e6 },
    { id: '720', label: '720p', height: 720, bitrate: 4e6 }, { id: '480', label: '480p', height: 480, bitrate: 1.5e6 },
  ] };
  const rows = qualityMenu({ session, quality: { auto: false, locked: '720' } });
  assert.deepEqual(rows.map((row) => row.key), ['q-auto', 'q-orig', 'q-1080', 'q-720', 'q-480']);
  assert.ok(rows.every((row) => row.action.type !== 'patch'));
  assert.deepEqual(rows.filter((row) => row.checked).map((row) => row.key), ['q-720']);
  assert.deepEqual(requestableRungs(session.variants, 2160), []);
});

test('quality menu: a capped transcode (created/patched at 720) goes back to the server for Auto and Original', () => {
  const session = { method: 'transcode', versionId: 7, variants: [{ id: '720', label: '720p', height: 720, bitrate: 4e6 }] };
  const item = { versions: [{ id: 7, video: { height: 1080 } }] };
  const rows = qualityMenu({ session, sourceHeight: sourceHeightOf(session, item), quality: { auto: false, locked: '720', requested: '720' } });
  assert.deepEqual(rows.map((row) => [row.key, row.action.type, row.action.value, row.checked]), [
    ['q-auto', 'patch', 'auto', false], ['q-original', 'patch', 'original', false], ['q-720', 'lock', '720', true], ['q-get-480', 'patch', '480', false],
  ]);
  // Asked for the source's own height: nothing was capped, Auto stays client-side.
  assert.equal(qualityMenu({ session: { method: 'directStream', variants: [{ id: 'orig', height: 1080 }] }, quality: { auto: true, requested: '1080' } })[0].action.type, 'auto');
});

test('quality menu: Direct Play is the Original; lower rungs need a transcode', () => {
  const session = { method: 'directPlay', variants: [{ id: 'orig', label: 'Original · 720p', height: 720, bitrate: 2e6 }] };
  const rows = qualityMenu({ session, quality: { auto: true } });
  assert.deepEqual(rows.map((row) => [row.key, row.checked, row.action?.value ?? null]), [['q-orig', true, null], ['q-get-480', false, '480']]);
  assert.equal(sourceHeightOf(session, null), 720);
  assert.equal(sourceHeightOf(null, null), 0);
});

// Ladders: a rung's id is its actual height, each rung the source's shape fitted into its 16:9 box.
const rung = (id, height, bitrate, width) => ({ id, label: `${height}p`, height, bitrate, codec: 'h264', hdr: null, ...(width ? { width } : {}) });
const scopeItem = { versions: [{ id: 7, video: { width: 1920, height: 804 } }] };

test('ladder classes: the smallest 16:9 box that holds the rung, from its width or the source aspect', () => {
  assert.equal(classOfSize(1920, 804), 1080);
  assert.equal(classOfSize(1280, 536), 720);
  assert.equal(classOfSize(854, 358), 480);
  assert.equal(classOfSize(1440, 1080), 1080, '4:3');
  assert.equal(classOfSize(960, 720), 720);
  assert.equal(classOfSize(1776, 1000), 1080, 'a top rung at the source\'s own size');
  assert.equal(classOfSize(640, 360), 480);
  assert.equal(classOfSize(1920, 696), 1080, '2.76:1 — by height alone this would be 720');
  assert.equal(classOfSize(1280, 464), 720, '2.76:1 — by height alone this would be 480');
  assert.equal(classOfSize(3840, 1600), 2160);
  assert.equal(classOfSize(0, 0), null);
  // Without a width the source's aspect rebuilds it (rounding is absorbed).
  const aspect = 1920 / 804;
  assert.deepEqual(['804', '536', '358'].map((id) => variantClass(rung(id, Number(id)), aspect)), [1080, 720, 480]);
  assert.deepEqual([rung('696', 696), rung('464', 464), rung('310', 310)].map((v) => variantClass(v, 2.76)), [1080, 720, 480]);
  assert.equal(variantClass(rung('536', 536), 16 / 9), 720, 'no aspect known: the smallest ladder height at or above');
  assert.equal(sourceAspect([rung('orig', 804)], scopeItem, 7).toFixed(3), (1920 / 804).toFixed(3), 'the played version');
  assert.equal(sourceAspect(withLevelWidths([rung('orig', 804), rung('536', 536)], [{ variantId: '536', width: 1280 }])).toFixed(3), (1280 / 536).toFixed(3), 'a rung from the master wins');
  assert.equal(sourceAspect([], null, null), 16 / 9);
  assert.equal(sourceClassOf({ versionId: 7, variants: [rung('orig', 804)] }, scopeItem), 1080);
  assert.equal(variantLabel(rung('804', 804), aspect), '1080p');
  assert.equal(variantLabel({ id: 'orig', height: 804 }, aspect), 'Original');
});

test('quality menu: Direct Stream of a 2.39:1 film (orig + 536 + 358) — one row per class, nothing requested twice', () => {
  const session = { method: 'directStream', versionId: 7, variants: [{ id: 'orig', label: 'Original · 1080p', height: 804, bitrate: 8e6 }, rung('536', 536, 2.6e6), rung('358', 358, 1e6)] };
  const rows = qualityMenu({ session, item: scopeItem, quality: { auto: true }, playing: '536' });
  assert.deepEqual(rows.map((row) => [row.label, row.action.type, row.action.value]), [
    ['Auto · 720p', 'auto', 'auto'], ['Original · 1080p', 'lock', 'orig'], ['720p', 'lock', '536'], ['480p', 'lock', '358'],
  ]);
  // The same without the version's size: the master's RESOLUTION (hls.js levels) gives the shape.
  const levels = [{ variantId: 'orig', width: 1920 }, { variantId: '536', width: 1280 }, { variantId: '358', width: 854 }];
  assert.deepEqual(qualityMenu({ session, levels, quality: { auto: true } }).map((row) => row.label), ['Auto', 'Original · 1080p', '720p', '480p']);
  // Recreates ask for the class, not a class lower (Resume, Restart, lease expiry, Direct Play fallback).
  const aspect = 1920 / 804;
  assert.equal(qualityForVariant(session.variants, '536', aspect), '720');
  assert.equal(qualityForVariant(session.variants, '358', aspect), '480');
  assert.equal(qualityForVariant([rung('804', 804)], '804', aspect), '1080');
  assert.equal(variantForQuality(session.variants, '720', aspect), '536');
  assert.equal(variantForQuality(session.variants, '1080', aspect), 'orig');
});

test('quality menu: transcode-only 2.39:1 ladder (804/536/358) and a 1.85:1 one (1038/692/462)', () => {
  const scope = { method: 'transcode', versionId: 7, variants: [rung('804', 804, 7e6), rung('536', 536, 2.6e6), rung('358', 358, 1e6)] };
  const rows = qualityMenu({ session: scope, item: scopeItem, quality: { auto: false, locked: '536', requested: 'auto' } });
  assert.deepEqual(rows.map((row) => [row.label, row.action.type, row.action.value, row.checked]), [
    ['Auto', 'auto', 'auto', false], ['Original', 'patch', 'original', false],
    ['1080p', 'lock', '804', false], ['720p', 'lock', '536', true], ['480p', 'lock', '358', false],
  ]);
  const flat = { method: 'transcode', versionId: 8, variants: [rung('1038', 1038, 7.7e6), rung('692', 692, 3.8e6), rung('462', 462, 1.4e6)] };
  const flatItem = { versions: [{ id: 8, video: { width: 1998, height: 1080 } }] };
  const aspect = 1998 / 1080;
  assert.deepEqual(qualityMenu({ session: flat, item: flatItem, quality: { auto: true } }).map((row) => row.label), ['Auto', 'Original', '1080p', '720p', '480p']);
  assert.deepEqual(['1038', '692', '462'].map((id) => qualityForVariant(flat.variants, id, aspect)), ['1080', '720', '480']);
  assert.equal(variantForQuality(flat.variants, '720', aspect), '692');
  assert.deepEqual(requestableRungs(flat.variants, 1080, aspect), []);
  // 2.76:1 (1920×696): by height alone 696 would pass for a 720 rung.
  const wide = [rung('696', 696, 6e6), rung('464', 464, 3e6)];
  assert.equal(variantForQuality(wide, '720', 2.76), '464');
  assert.deepEqual(requestableRungs(wide, 1080, 2.76), ['480']);
});

test('quality menu: Direct Stream of a 2.39:1 film with the Original alone offers the lower classes once', () => {
  const session = { method: 'directStream', versionId: 7, variants: [{ id: 'orig', label: 'Original · 1080p', height: 804, bitrate: 8e6 }] };
  const rows = qualityMenu({ session, item: scopeItem, quality: { auto: true } });
  assert.deepEqual(rows.map((row) => [row.key, row.label, row.action.type, row.action.value]), [
    ['q-auto', 'Auto', 'auto', 'auto'], ['q-orig', 'Original · 1080p', 'lock', 'orig'], ['q-get-720', '720p', 'patch', '720'], ['q-get-480', '480p', 'patch', '480'],
  ]);
  // Capped at 720 (the PATCH answered with a 536 rung): Auto and Original go back to the server.
  const capped = { method: 'transcode', versionId: 7, variants: [rung('536', 536, 2.6e6), rung('358', 358, 1e6)] };
  const cappedRows = qualityMenu({ session: capped, item: scopeItem, quality: { auto: false, locked: '536', requested: '720' } });
  assert.deepEqual(cappedRows.map((row) => [row.label, row.action.type, row.checked]), [
    ['Auto', 'patch', false], ['Original', 'patch', false], ['720p', 'lock', true], ['480p', 'lock', false],
  ]);
});

test('ladder classes: the server\'s boxes up to 2160, 4320 above; from the 1080 box up a wider picture stays in its box (the server\'s QualityClass)', () => {
  assert.equal(classOfSize(1998, 1080), 1080, '1.85:1 flat');
  assert.equal(classOfSize(2048, 858), 1080, 'DCI scope');
  assert.equal(classOfSize(2560, 1080), 1080, '21:9');
  assert.equal(classOfSize(3840, 2160), 2160, '4K stays above a 1080 preference');
  assert.equal(classOfSize(4096, 1716), 2160, 'DCI 4K scope');
  assert.equal(classOfSize(4096, 2160), 2160, 'DCI 4K flat');
  assert.equal(classOfSize(7680, 4320), 4320, '8K is above every box');
  assert.equal(classOfSize(3840, 2162), 4320, 'one line of slack, not two');
  // More sizes: the box rule, never the height alone.
  assert.equal(classOfSize(1920, 696), 1080, '1920×696 → 1080');
  assert.equal(classOfSize(1024, 436), 720, '1024×436 → 720');
  assert.equal(classOfSize(2560, 1440), 2160, '2560×1440 → 2160');
  // The Original goes by the same rule as a rung: its width from the master or the version, else 16:9.
  assert.equal(variantClass({ id: 'orig', height: 1080, width: 1998 }), 1080);
  assert.equal(variantClass({ id: 'orig', height: 696, width: 1920 }), 1080, 'a 1920×696 Original is 1080p (the server drops it for a 720 quality)');
  assert.equal(variantClass({ id: 'orig', height: 436, width: 1024 }), 720);
  assert.equal(variantClass({ id: 'orig', height: 1440, width: 2560 }), 2160);
  assert.equal(variantClass({ id: 'orig', height: 696 }, 1920 / 696), 1080, 'no width: the source aspect rebuilds it');
  assert.equal(variantClass({ id: 'orig', height: 696, quality: 'original' }), 720, 'nothing known about the shape: 16:9');
  assert.equal(variantClass(rung('696', 696, 6e6, 1920)), 1080, 'a 1920×696 rung is the 1080 box');
  // The server's class (variants[].quality) wins over what the shape suggests.
  assert.equal(variantClass({ ...rung('696', 696, 6e6), quality: '1080' }), 1080, 'no width, no aspect: 16:9 would say 720');
});

test('quality: Default quality 1080p on wide 1080-line sources locks the Original', () => {
  // Lima Flat on a server snapshot: 1998×1080 H.264 4.9 Mb/s + AC-3 → Direct Stream orig + 1038 (HEVC 7.7 Mb/s) + 692 + 462.
  const limaItem = { versions: [{ id: 9, video: { width: 1998, height: 1080 } }] };
  const lima = { method: 'directStream', versionId: 9, variants: [
    { id: 'orig', label: 'Original · 1080p', height: 1080, bitrate: 4894753, codec: 'h264', hdr: null },
    { ...rung('1038', 1038, 7689000), codec: 'hevc' }, rung('692', 692, 3844000), rung('462', 462, 1444000),
  ] };
  const aspect = sourceAspect(lima.variants, limaItem, 9);
  // At session start (no master yet: shapes from the version) and once hls.js has the master's RESOLUTION.
  assert.equal(variantForQuality(lima.variants, '1080', aspect), 'orig');
  const levels = [{ variantId: 'orig', width: 1998 }, { variantId: '1038', width: 1920 }, { variantId: '692', width: 1280 }, { variantId: '462', width: 854 }];
  assert.equal(variantForQuality(withLevelWidths(lima.variants, levels), '1080', aspect), 'orig');
  assert.equal(variantForQuality(lima.variants, '720', aspect), '692');
  assert.equal(variantForQuality(lima.variants, '2160', aspect), 'orig');
  assert.equal(sourceClassOf(lima, limaItem, levels), 1080);
  const rows = qualityMenu({ session: lima, item: limaItem, levels, quality: { auto: false, locked: 'orig', requested: '1080' }, playing: 'orig' });
  assert.deepEqual(rows.map((row) => [row.key, row.label, row.hint ?? null, row.action.type, row.checked]), [
    ['q-auto', 'Auto · Original', 'Adjusts to your network', 'auto', false],
    ['q-orig', 'Original · 1080p', null, 'lock', true],
    ['q-1038', '1080p', null, 'lock', false], ['q-692', '720p', null, 'lock', false], ['q-462', '480p', null, 'lock', false],
  ]);
  // The same preference on the other wide shapes the server ladders (fitted into 1920×1080).
  const dci = { method: 'directStream', versionId: 1, variants: [{ id: 'orig', height: 858, bitrate: 6e6 }, rung('804', 804, 5.96e6), rung('536', 536, 2.98e6), rung('358', 358, 1.12e6)] };
  const dciItem = { versions: [{ id: 1, video: { width: 2048, height: 858 } }] };
  assert.equal(variantForQuality(dci.variants, '1080', sourceAspect(dci.variants, dciItem, 1)), 'orig');
  const ultra = { method: 'directStream', versionId: 2, variants: [{ id: 'orig', height: 1080, bitrate: 9e6 }, rung('810', 810, 6e6), rung('540', 540, 3e6), rung('360', 360, 1.1e6)] };
  const ultraItem = { versions: [{ id: 2, video: { width: 2560, height: 1080 } }] };
  assert.equal(variantForQuality(ultra.variants, '1080', sourceAspect(ultra.variants, ultraItem, 2)), 'orig');
  assert.equal(qualityMenu({ session: ultra, item: ultraItem, quality: { auto: true, requested: '1080' } })[0].action.type, 'auto', 'not capped');
  // 4K: a 1080 preference is below the Original, so the 1080 rung.
  const uhd = { method: 'directStream', versionId: 3, variants: [{ id: 'orig', height: 2160, bitrate: 40e6 }, rung('1080', 1080, 8e6), rung('720', 720, 4e6), rung('480', 480, 1.5e6)] };
  const uhdItem = { versions: [{ id: 3, video: { width: 3840, height: 2160 } }] };
  assert.equal(variantForQuality(uhd.variants, '1080', sourceAspect(uhd.variants, uhdItem, 3)), '1080');
  assert.equal(sourceClassOf(uhd, uhdItem), 2160);
});

test('quality: a 2.76:1 1920×696 source — the Original and a transcode both by their box', () => {
  const item = { versions: [{ id: 4, video: { width: 1920, height: 696 } }] };
  // Direct Stream at Auto: the Original is the 1080 class, so a 1080 preference locks it and a 720 one
  // takes the 720 rung (the server drops the Original for a 720 quality).
  const ds = { method: 'directStream', versionId: 4, variants: [{ id: 'orig', height: 696, bitrate: 5e6 }, rung('464', 464, 2.6e6), rung('310', 310, 1e6)] };
  const aspect = sourceAspect(ds.variants, item, 4);
  assert.equal(variantForQuality(ds.variants, '1080', aspect), 'orig');
  assert.equal(variantForQuality(ds.variants, '720', aspect), '464');
  assert.equal(qualityForVariant(ds.variants, 'orig', aspect), 'original');
  assert.equal(sourceClassOf(ds, item), 1080);
  // Hls.js knows the Original's RESOLUTION: the same class from the master alone.
  const levels = [{ variantId: 'orig', width: 1920 }, { variantId: '464', width: 1280 }, { variantId: '310', width: 854 }];
  assert.equal(sourceClassOf({ ...ds, versionId: null }, null, levels), 1080, 'width from the master');
  assert.equal(variantForQuality(withLevelWidths(ds.variants, levels), '720'), '464');
  // Direct Play: 720 and 480 make the server transcode (it honours a 720 quality on a 1920×696 file now).
  const dp = { method: 'directPlay', versionId: 4, variants: [{ id: 'orig', height: 696, bitrate: 5e6 }] };
  assert.deepEqual(qualityMenu({ session: dp, item, quality: { auto: true } }).map((row) => [row.key, row.label, row.hint ?? null]),
    [['q-orig', 'Original', 'The file as it is'], ['q-get-720', '720p', 'Transcoded'], ['q-get-480', '480p', 'Transcoded']]);
  // A transcode capped at 720 (box 1280×720 → 1280×464): Auto and Original go back to the server.
  const capped = { method: 'transcode', versionId: 4, variants: [rung('464', 464, 2.6e6), rung('310', 310, 1e6)] };
  const rows = qualityMenu({ session: capped, item, quality: { auto: false, locked: '464', requested: '720' } });
  assert.deepEqual(rows.map((row) => [row.key, row.action.type]), [['q-auto', 'patch'], ['q-original', 'patch'], ['q-464', 'lock'], ['q-310', 'lock']]);
  // Lima at Default quality 720 (a capped transcode 692 + 462): nothing above the source is offered.
  const limaItem = { versions: [{ id: 9, video: { width: 1998, height: 1080 } }] };
  const lima720 = { method: 'transcode', versionId: 9, variants: [rung('692', 692, 3844000), rung('462', 462, 1444000)] };
  assert.deepEqual(qualityMenu({ session: lima720, item: limaItem, quality: { auto: false, locked: '692', requested: '720' } }).map((row) => row.key),
    ['q-auto', 'q-original', 'q-692', 'q-462'], 'no "1080p · Transcoded" row for a 1080-line source');
});

test('quality: 1024×436, 2560×1440 and 8K Originals; lower rungs are offered only up to 1080', () => {
  const narrow = { method: 'directPlay', versionId: 1, variants: [{ id: 'orig', height: 436, bitrate: 2e6 }] };
  const narrowItem = { versions: [{ id: 1, video: { width: 1024, height: 436 } }] };
  assert.equal(sourceClassOf(narrow, narrowItem), 720);
  assert.deepEqual(qualityMenu({ session: narrow, item: narrowItem, quality: { auto: true } }).map((row) => row.key), ['q-orig', 'q-get-480']);
  const qhd = { method: 'directStream', versionId: 2, variants: [{ id: 'orig', height: 1440, bitrate: 16e6 }, rung('1080', 1080, 8e6), rung('720', 720, 4e6), rung('480', 480, 1.5e6)] };
  const qhdItem = { versions: [{ id: 2, video: { width: 2560, height: 1440 } }] };
  assert.equal(sourceClassOf(qhd, qhdItem), 2160);
  assert.equal(variantForQuality(qhd.variants, '1080', sourceAspect(qhd.variants, qhdItem, 2)), '1080', 'a 1080 preference is below a 2160-class Original');
  assert.equal(variantForQuality(qhd.variants, '2160', sourceAspect(qhd.variants, qhdItem, 2)), 'orig');
  const uhd8 = { method: 'directPlay', versionId: 3, variants: [{ id: 'orig', height: 4320, bitrate: 80e6 }] };
  const uhd8Item = { versions: [{ id: 3, video: { width: 7680, height: 4320 } }] };
  assert.equal(sourceClassOf(uhd8, uhd8Item), 4320);
  assert.deepEqual(requestableRungs(uhd8.variants, 4320), ['1080', '720', '480'], 'no "2160p · Transcoded": no rung is taller than 1080');
  assert.deepEqual(qualityMenu({ session: uhd8, item: uhd8Item, quality: { auto: true } }).map((row) => row.key), ['q-orig', 'q-get-1080', 'q-get-720', 'q-get-480']);
  assert.equal(variantForQuality(uhd8.variants, '2160'), null, 'the server drops an 8K Original for a 2160 quality');
});

// ---- Up Next / skip / still watching ---------------------------------------------------------

test('Up Next starts at the credits marker, else 30 s before the end', () => {
  assert.equal(upNextStart({ creditsStartSeconds: 3000 }, 3120), 3000);
  assert.equal(upNextStart({ creditsStartSeconds: null }, 3120), 3090);
  assert.equal(upNextStart({ creditsStartSeconds: 9999 }, 3120), 3090, 'a marker past the end is ignored');
  assert.equal(upNextStart(null, 20), 0);
  assert.equal(upNextStart(null, 0), null);
});

test('Skip Intro shows inside the intro (≥ 5 s) and seeks to its end', () => {
  const markers = { introStartSeconds: 10, introEndSeconds: 92.5 };
  assert.equal(skipIntroTarget(markers, 9.9), null);
  assert.equal(skipIntroTarget(markers, 10), 92.5);
  assert.equal(skipIntroTarget(markers, 91), 92.5);
  assert.equal(skipIntroTarget(markers, 91.6), null, 'hidden in the last second');
  assert.equal(skipIntroTarget({ introStartSeconds: 0, introEndSeconds: 3 }, 1), null, 'too short to offer');
  assert.equal(skipIntroTarget({}, 5), null);
});

test('end overlay: Up Next for episodes with a next one, Skip Credits otherwise, none when dismissed', () => {
  const base = { duration: 3120, markers: { creditsStartSeconds: 3000 } };
  assert.equal(endOverlay({ ...base, t: 2999, hasNext: true }), 'none');
  assert.equal(endOverlay({ ...base, t: 3000, hasNext: true }), 'up-next');
  assert.equal(endOverlay({ ...base, t: 3000, hasNext: true, dismissed: true }), 'none');
  assert.equal(endOverlay({ ...base, t: 3010, hasNext: false }), 'skip-credits');
  assert.equal(endOverlay({ ...base, t: 3010, hasNext: false, dismissed: true }), 'none');
  assert.equal(endOverlay({ duration: 3120, markers: {}, t: 3100, hasNext: false }), 'none', 'no credits marker → nothing to skip');
  assert.equal(endOverlay({ duration: 3120, markers: {}, t: 3100, hasNext: true }), 'up-next');
});

test('autoplay gate asks "Are you still watching?" after 3 autoplays without input', () => {
  const gate = createAutoplayGate();
  for (let i = 0; i < 3; i += 1) {
    assert.equal(gate.shouldAsk(), false);
    gate.recordAutoplay();
  }
  assert.equal(gate.shouldAsk(), true);
  gate.recordInteraction();
  assert.equal(gate.shouldAsk(), false);
  assert.equal(gate.streak, 0);
});

test('countdown ticks only by elapsed time and finishes once', () => {
  const countdown = createCountdown();
  assert.equal(countdown.remaining, COUNTDOWN_SECONDS);
  assert.equal(countdown.fraction, 0);
  assert.equal(countdown.tick(4_200), false);
  assert.equal(countdown.remaining, 6);
  assert.ok(Math.abs(countdown.fraction - 0.42) < 1e-9);
  assert.equal(countdown.tick(-50), false, 'negative steps are ignored');
  assert.equal(countdown.tick(5_800), true);
  assert.equal(countdown.finished, true);
  assert.equal(countdown.tick(1000), false);
  assert.equal(countdown.remaining, 0);
});

// ---- Trickplay -----------------------------------------------------------------------------

const SHEET = (n) => `/api/media/v1/trickplay/${String(n).repeat(64).slice(0, 64)}.jpg`;
const manifest = { intervalSeconds: 10, tileWidth: 320, tileHeight: 180, columns: 10, rows: 10, sheets: [SHEET('a'), SHEET('b')] };

test('trickplay manifest: validated, sheet URLs must be content-addressed API paths', () => {
  assert.deepEqual(normalizeManifest(manifest), manifest);
  assert.equal(normalizeManifest({ ...manifest, sheets: ['https://evil.example/x.jpg'] }), null);
  assert.equal(normalizeManifest({ ...manifest, sheets: [SHEET('a'), '/api/media/v1/trickplay/../auth.jpg'] }), null, 'one bad URL rejects all');
  assert.equal(normalizeManifest({ ...manifest, sheets: [] }), null);
  assert.equal(normalizeManifest({ ...manifest, columns: 0 }), null);
  assert.equal(normalizeManifest({ ...manifest, intervalSeconds: -1 }), null);
  assert.equal(normalizeManifest(null), null);
});

test('trickplay tiles: sheet, column and row for a time; clamped to the last tile', () => {
  assert.deepEqual(
    (({ sheet, index, column, row }) => ({ sheet, index, column, row }))(tileAt(manifest, 0)),
    { sheet: 0, index: 0, column: 0, row: 0 },
  );
  const t125 = tileAt(manifest, 125);
  assert.equal(t125.index, 12);
  assert.equal(t125.column, 2);
  assert.equal(t125.row, 1);
  assert.equal(t125.url, SHEET('a'));
  const t1005 = tileAt(manifest, 1005);
  assert.equal(t1005.sheet, 1);
  assert.equal(t1005.url, SHEET('b'));
  assert.equal(t1005.column, 0);
  assert.equal(tileAt(manifest, 1e6).index, 199);
  assert.equal(tileAt(manifest, -5).index, 0);
  assert.ok(Math.abs(t125.aspect - 16 / 9) < 1e-9);
  assert.equal(tileAt(null, 5), null);
  assert.equal(tileAt(manifest, Number.NaN), null);
});

test('trickplay preload refuses anything but sheet URLs (and is inert without Image)', async () => {
  assert.equal(await preloadSheet('https://evil.example/x.jpg'), false);
  assert.equal(await preloadSheet(SHEET('a')), false);
});

// ---- Stats ---------------------------------------------------------------------------------

test('stats rows: method + reason, quality lock, audio, subtitles, buffer, frames, node', () => {
  const session = {
    sessionId: 'ps_0123456789abcdefghij', method: 'transcode',
    transcode: { reason: 'audio codec eac3 not supported', nodes: [{ name: 'studio-mac' }, 'nas'] },
  };
  const rows = statsRows({
    session,
    engine: 'hls.js 1.7.3',
    width: 1280,
    height: 720,
    levelCodecs: 'avc1.64001f, mp4a.40.2',
    variant: { label: '720p', bitrate: 3e6 },
    auto: false,
    audio: { label: 'English', codec: 'eac3', channels: 6 },
    subtitle: { label: 'English (PGS)', imageBased: true },
    bandwidth: 85e6,
    bufferAhead: 31.25,
    dropped: 2,
    decoded: 4000,
    position: 3725,
    duration: 7200,
    rate: 1.5,
  });
  const map = Object.fromEntries(rows.map((row) => [row.label, row.value]));
  assert.equal(map.Playback, 'Transcode · audio codec eac3 not supported');
  assert.equal(map.Session, 'ps_0123456789a…');
  assert.equal(map.Video, '1280×720 · avc1.64001f, mp4a.40.2');
  assert.equal(map.Quality, '720p · 3.0 Mbps · Locked');
  assert.equal(map.Audio, 'English · EAC3 · 5.1');
  assert.equal(map.Subtitles, 'English (PGS) (burned in)');
  assert.equal(map.Bandwidth, '85 Mbps');
  assert.equal(map.Buffer, '31.3 s ahead');
  assert.equal(map['Dropped frames'], '2 of 4000');
  assert.equal(map.Position, '1:02:05 / 2:00:00');
  assert.equal(map.Speed, '1.5×');
  assert.equal(map.Machines, 'studio-mac, nas (at start)');

  const labelled = Object.fromEntries(statsRows({ session, audio: { label: 'English · EAC3 5.1', codec: 'eac3', channels: 6 } }).map((row) => [row.label, row.value]));
  assert.equal(labelled.Audio, 'English · EAC3 5.1', 'no codec/layout repeated from the label');

  const direct = Object.fromEntries(statsRows({ session: { method: 'directPlay' }, engine: 'Native <video>', subtitle: null }).map((row) => [row.label, row.value]));
  assert.equal(direct.Playback, 'Direct Play');
  assert.equal(direct.Subtitles, 'Off');
  assert.equal(direct['Encoding on'], undefined);
  assert.ok(statsRows(null).length >= 1);
});

test('quality menu: a rung a no_encoder answer removed has no row, and its class is not offered as a PATCH', () => {
  const session = { method: 'transcode', variants: [
    { id: '1080', label: '1080p', height: 1080, bitrate: 8e6 }, { id: '720', label: '720p', height: 720, bitrate: 4e6 }, { id: '480', label: '480p', height: 480, bitrate: 1.5e6 },
  ] };
  const keys = (removed) => qualityMenu({ session, quality: { auto: true }, playing: '720', removed }).map((row) => row.key);
  assert.deepEqual(keys([]), ['q-auto', 'q-original', 'q-1080', 'q-720', 'q-480']);
  assert.deepEqual(keys(['1080']), ['q-auto', 'q-original', 'q-720', 'q-480']);
});

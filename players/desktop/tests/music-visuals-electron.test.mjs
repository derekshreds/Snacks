// Now Playing's visualizer in real Electron (the app's own WebGL 2, Web Audio and CSP) against the in-process fake of the
// media API. The fake has no music, so a track is queued that cannot load, and the music's own analyser
// (music/player.js musicAnalyser) is fed test tones instead of the song.
//   Fluid by default, drawn under the controls in place of the blurred cover · the Visualizer button's menu lists the four
//   styles and Off, the current one checked · a pick is drawn at once and remembered on this device · Off shows the
//   blurred cover again and stays off when Now Playing opens again · each style draws a picture that moves · leaving Now
//   Playing releases the canvas.
// Needs ffmpeg for the synthetic media (the fake's own).
import test, { before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { openApp, until, sleep } from './shell-fixtures/player-wiring.mjs';

const require = createRequire(import.meta.url);
const { createMediaApi } = require('./shell-fixtures/media-api.cjs');
const { findFfmpeg } = require('./shell-fixtures/media.cjs');
const { spawnSync } = require('node:child_process');

/** A cover with something in it (testsrc2's colour bars and shapes): blurred and rippled, a flat one stays flat. */
function coverPicture() {
  const ffmpeg = findFfmpeg();
  if (!ffmpeg) return null;
  const result = spawnSync(ffmpeg, ['-v', 'error', '-f', 'lavfi', '-i', 'testsrc2=size=512x512', '-frames:v', '1', '-f', 'mjpeg', 'pipe:1'], { maxBuffer: 8 << 20 });
  return result.status === 0 ? result.stdout : null;
}

const api = createMediaApi({ picture: coverPicture() });
const skip = api ? false : 'ffmpeg is needed to generate the synthetic test media';
let app;
let page;

before(async () => {
  if (skip) return;
  await api.start();
  app = await openApp(api);
  page = app.page;
});

after(async () => {
  if (app) await app.close();
  if (api) await api.stop();
});

const COVER = `/api/media/v1/artwork/${'c'.repeat(64)}`;
const TRACK = {
  id: 990001, type: 'track', title: 'Visual Song', artistName: 'Visual Band', durationSeconds: 120,
  artwork: { poster: COVER, thumb: COVER }, parent: { id: 990002, type: 'album', title: 'Visual Album', artwork: { poster: COVER, thumb: COVER } },
};

/** A track without a cover: the album's own colours only. */
const BARE = { id: 990003, type: 'track', title: 'Bare Song', artistName: 'Visual Band', durationSeconds: 120, artwork: { colors: { background: '#c0182c', accent: '#e08a20' } } };

async function openNowPlaying(track = TRACK) {
  await page.evaluate((one) => import('/js/music/player.js').then((m) => m.music.playTracks([one])), track);
  await page.evaluate(() => { location.hash = '#/now-playing'; });
  await page.waitForSelector('snacks-now-playing .np-header .np-visual-toggle', { timeout: 10_000 });
}

/** The backdrop as drawn: the canvas, the attribute that hides the blurred cover, the stored choice. */
const backdrop = () => page.evaluate(() => {
  const back = document.querySelector('.np-backdrop');
  const art = back?.querySelector('.art');
  return {
    canvas: Boolean(back?.querySelector('canvas.np-visual')),
    visual: back?.hasAttribute('data-visual') ?? null,
    artShown: art ? getComputedStyle(art).visibility !== 'hidden' : null,
    stored: localStorage.getItem('snacks.music.visualizer'),
  };
});

/** The Visualizer menu's rows (opens it, reads it, leaves it open). */
async function menuRows() {
  await page.click('.np-visual-toggle');
  await page.waitForSelector('.menu-root [role=menu][aria-label="Visualizer"]');
  return page.evaluate(() => [...document.querySelectorAll('.menu-root .menu-item')]
    .map((item) => ({ label: item.querySelector('.menu-item-label')?.textContent.trim(), checked: item.getAttribute('aria-checked') === 'true' })));
}

async function pick(label) {
  await menuRows();
  await page.evaluate((text) => [...document.querySelectorAll('.menu-root .menu-item')].find((item) => item.textContent.trim() === text).click(), label);
  await until(() => page.evaluate(() => !document.querySelector('.menu-root [role=menu]')), { timeout: 3000, label: 'the menu closed' });
}

/** Mean and spread of the canvas's luminance (0–255), read right after the engine's own frame. */
const picture = () => page.evaluate(() => new Promise((resolve) => {
  requestAnimationFrame(() => requestAnimationFrame(() => {
    const canvas = document.querySelector('canvas.np-visual');
    if (!canvas) { resolve(null); return; }
    const small = document.createElement('canvas');
    small.width = 64;
    small.height = 36;
    const context = small.getContext('2d');
    context.drawImage(canvas, 0, 0, 64, 36);
    const data = context.getImageData(0, 0, 64, 36).data;
    let sum = 0;
    let squares = 0;
    for (let i = 0; i < data.length; i += 4) {
      const luminance = (data[i] + data[i + 1] + data[i + 2]) / 3;
      sum += luminance;
      squares += luminance * luminance;
    }
    const n = data.length / 4;
    const mean = sum / n;
    let red = 0;
    let blue = 0;
    for (let i = 0; i < data.length; i += 4) { red += data[i]; blue += data[i + 2]; }
    resolve({ mean, spread: Math.sqrt(Math.max(0, squares / n - mean * mean)), sample: [...data.slice(0, 64)], red: red / n, blue: blue / n });
  }));
}));

/** Test tones into the music's analyser: a pulsing bass and a high voice (the song would play there). */
const feedTones = () => page.evaluate(async () => {
  const { musicAnalyser } = await import('/js/music/player.js');
  const analyser = musicAnalyser();
  const context = analyser.context;
  const bass = context.createOscillator();
  bass.frequency.value = 70;
  const pulse = context.createGain();
  const lfo = context.createOscillator();
  lfo.frequency.value = 2;
  const depth = context.createGain();
  depth.gain.value = 0.5;
  pulse.gain.value = 0.5;
  lfo.connect(depth).connect(pulse.gain);
  bass.connect(pulse).connect(analyser);
  const high = context.createOscillator();
  high.frequency.value = 2500;
  const quiet = context.createGain();
  quiet.gain.value = 0.2;
  high.connect(quiet).connect(analyser);
  for (const node of [bass, lfo, high]) node.start();
  return context.state;
});

test('Fluid by default under the controls; the Visualizer menu lists the styles and Off; a pick is drawn and remembered; Off brings back the blurred cover and stays off', { skip, timeout: 90_000 }, async () => {
  await page.evaluate(() => localStorage.removeItem('snacks.music.visualizer'));
  await openNowPlaying();
  const first = await until(async () => { const b = await backdrop(); return b.canvas ? b : null; }, { timeout: 5000, label: 'the visualizer canvas' });
  assert.equal(first.visual, true, 'drawn in place of the blurred cover (data-visual hides it)');
  assert.notEqual(first.artShown, true, 'no blurred cover shows under it');
  assert.equal(await feedTones(), 'running', 'the music\'s Web Audio context runs');

  const rows = await menuRows();
  assert.deepEqual(rows.map((row) => row.label), ['Fluid', 'Cover dust', 'Silk', 'Ambient cover', 'Off']);
  assert.deepEqual(rows.filter((row) => row.checked).map((row) => row.label), ['Fluid'], 'Fluid, the default');
  await page.keyboard.press('Escape');

  // Every style draws a picture, and it moves.
  const seen = {};
  for (const label of ['Fluid', 'Cover dust', 'Silk', 'Ambient cover']) {
    await pick(label);
    await sleep(1500);
    const a = await picture();
    await sleep(700);
    const b = await picture();
    assert.ok(a && b, `${label}: drawn`);
    const moved = a.sample.some((value, i) => Math.abs(value - b.sample[i]) > 2);
    seen[label] = { mean: Math.round(a.mean), spread: Math.round(a.spread), moved };
    assert.ok(a.mean > 2 && a.spread > 1.5, `${label}: a picture, not a flat field (${JSON.stringify(seen[label])})`);
    assert.ok(moved, `${label}: it moves (${JSON.stringify(seen[label])})`);
  }
  console.log('# pictures', JSON.stringify(seen));
  assert.equal((await backdrop()).stored, 'ambient', 'the last pick is remembered on this device');
  assert.deepEqual((await menuRows()).filter((row) => row.checked).map((row) => row.label), ['Ambient cover']);
  await page.keyboard.press('Escape');

  // Off: the blurred cover again, and still off when Now Playing opens again.
  await pick('Off');
  const off = await backdrop();
  assert.deepEqual({ canvas: off.canvas, visual: off.visual, stored: off.stored }, { canvas: false, visual: false, stored: 'off' }, 'the blurred cover again');
  await page.evaluate(() => { location.hash = '#/home'; });
  await until(() => page.evaluate(() => !document.querySelector('snacks-now-playing')), { timeout: 5000, label: 'Now Playing closed' });
  await openNowPlaying();
  assert.deepEqual((await backdrop()).canvas, false, 'Off is remembered');
  await pick('Silk');
  await until(async () => (await backdrop()).canvas, { timeout: 3000, label: 'Silk drawn again' });
});

test('a track without a cover after one with a cover: the visuals take its own colours, never the earlier art, and Ambient cover is not a dark field', { skip, timeout: 60_000 }, async () => {
  await page.evaluate(() => localStorage.setItem('snacks.music.visualizer', 'ambient'));
  await page.evaluate(() => { location.hash = '#/home'; });
  await openNowPlaying(TRACK);
  await until(async () => (await backdrop()).canvas, { timeout: 5000, label: 'Ambient cover drawn' });
  await sleep(1500);
  const covered = await picture();
  await openNowPlaying(BARE);
  await sleep(1500);
  const bare = await picture();
  assert.ok(bare.spread > 1.5 && bare.mean > 6, `a picture, not a dark field (${Math.round(bare.mean)}, ${Math.round(bare.spread)})`);
  assert.ok(bare.red > bare.blue * 1.3, `its colours are the album's own, red and orange (red ${Math.round(bare.red)}, blue ${Math.round(bare.blue)})`);
  assert.ok(Math.abs(bare.mean - covered.mean) > 3 || Math.abs(bare.red - covered.red) > 6, `not the earlier cover (${Math.round(covered.mean)}/${Math.round(covered.red)} vs ${Math.round(bare.mean)}/${Math.round(bare.red)})`);
});

test('the Visualizer button in the remote\'s and keyboard\'s focus: Up from Play reaches the header, Visualizer is one of its stops, Enter opens its menu on the checked style, Escape returns to the button', { skip, timeout: 60_000 }, async () => {
  await page.evaluate(() => localStorage.setItem('snacks.music.visualizer', 'silk'));
  await page.evaluate(() => { location.hash = '#/home'; });
  await openNowPlaying(TRACK);
  const focused = () => page.evaluate(() => document.activeElement?.dataset?.focusKey ?? null);
  // (The focus engine moves on its own schedule: a beat after each key, as a hand on the remote.)
  const press = async (key) => { await page.keyboard.press(key); await sleep(250); };
  await until(async () => (await focused()) === 'np:play', { timeout: 5000, label: 'Play focused first' });
  for (let i = 0; i < 8 && (await focused()) !== 'np:visual'; i++) await press('ArrowUp');
  assert.equal(await focused(), 'np:visual', 'Up from Play through the scrubber and the byline lands on Visualizer');
  await press('ArrowRight');
  assert.equal(await focused(), 'np:queue-toggle', 'Queue to its right');
  await press('ArrowLeft');
  assert.equal(await focused(), 'np:visual');
  await page.keyboard.press('Enter');
  await page.waitForSelector('.menu-root [role=menu][aria-label="Visualizer"]');
  await until(() => page.evaluate(() => document.activeElement?.getAttribute('aria-checked') === 'true' && document.activeElement.textContent.trim() === 'Silk'), { timeout: 3000, label: 'focus on Silk, the checked row' });
  await page.keyboard.press('Escape');
  await until(async () => (await focused()) === 'np:visual', { timeout: 3000, label: 'focus back on the Visualizer button' });
});

test('leaving Now Playing releases the visualizer: its canvas goes with the screen and its GL context is lost', { skip, timeout: 60_000 }, async () => {
  await openNowPlaying();
  await page.evaluate(() => {
    const canvas = document.querySelector('canvas.np-visual');
    window.__visualCanvas = canvas;
    window.__visualLost = false;
    canvas?.addEventListener('webglcontextlost', () => { window.__visualLost = true; });
  });
  await page.evaluate(() => { location.hash = '#/home'; });
  await until(() => page.evaluate(() => !document.querySelector('canvas.np-visual')), { timeout: 5000, label: 'the canvas gone' });
  await until(() => page.evaluate(() => window.__visualLost), { timeout: 5000, label: 'its GL context released' });
  await page.evaluate(() => { delete window.__visualCanvas; });
});

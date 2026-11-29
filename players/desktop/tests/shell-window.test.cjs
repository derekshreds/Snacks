'use strict';
// The main window's webPreferences (electron/window.cjs): hardened, and only an unpackaged build (DevTools on) tells its
// preload so — the renderer's player debug view exists for test drivers of unpackaged builds only.
const test = require('node:test');
const assert = require('node:assert/strict');
const { webPreferencesFor, UNPACKAGED_FLAG } = require('../electron/window.cjs');

test('webPreferences: sandboxed and isolated; the unpackaged flag only with DevTools (never in a packaged build)', () => {
  const packaged = webPreferencesFor({ session: null, devTools: false });
  assert.equal(packaged.sandbox, true);
  assert.equal(packaged.contextIsolation, true);
  assert.equal(packaged.nodeIntegration, false);
  assert.equal(packaged.devTools, false);
  assert.deepEqual(packaged.additionalArguments, [], 'a packaged build: no debug view');
  const unpackaged = webPreferencesFor({ session: null, devTools: true });
  assert.deepEqual(unpackaged.additionalArguments, [UNPACKAGED_FLAG]);
  assert.equal(UNPACKAGED_FLAG, '--snacks-unpackaged');
});

test('the preload exposes `unpackaged` from that flag alone, and the player defines its debug view only then', () => {
  const fs = require('node:fs');
  const path = require('node:path');
  const preload = fs.readFileSync(path.join(__dirname, '../electron/preload.cjs'), 'utf8');
  assert.match(preload, /process\.argv\.includes\('--snacks-unpackaged'\)/);
  const player = fs.readFileSync(path.join(__dirname, '../renderer/js/player/player.js'), 'utf8');
  const lines = player.split('\n').filter((line) => line.includes("'snacksPlayerDebug'"));
  assert.ok(lines.length === 1 && /globalThis\.snacks\?\.unpackaged === true/.test(lines[0]), lines.join('\n'));
});

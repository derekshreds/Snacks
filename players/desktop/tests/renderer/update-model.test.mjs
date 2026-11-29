// Self-update wording (core/update-model.js): the boot toast once per version, the Settings → Updates lines.
import test from 'node:test';
import assert from 'node:assert/strict';
import { noticeFor, updateStatusText, autoUpdateText } from '../../renderer/js/core/update-model.js';

const state = (patch) => ({ status: 'idle', version: null, percent: null, selfUpdate: true, reason: null, ...patch });

test('a downloaded update offers Restart; a newer version elsewhere offers Download; nothing else toasts', () => {
  assert.deepEqual(noticeFor(state({ status: 'ready', version: '1.1.0' })),
    { key: 'ready:1.1.0', message: 'Update ready — Snacks Player 1.1.0', action: 'restart' });
  assert.deepEqual(noticeFor(state({ status: 'available', version: '1.1.0', selfUpdate: false })),
    { key: 'available:1.1.0', message: 'Snacks Player 1.1.0 is available', action: 'download' });
  assert.equal(noticeFor(state({ status: 'ready', version: '1.1.0', selfUpdate: false })), null, 'never Restart on a build that cannot install');
  for (const status of ['idle', 'checking', 'downloading', 'error']) assert.equal(noticeFor(state({ status, version: '1.1.0' })), null, status);
  assert.equal(noticeFor(null), null);
  assert.equal(noticeFor(state({ status: 'available', version: '' })), null);
});

test('Settings → Updates says where the update stands', () => {
  assert.equal(updateStatusText(state({}), { updateCheck: false }), 'Update checks are off.');
  assert.equal(updateStatusText(null, {}), '');
  assert.equal(updateStatusText(state({}), {}), 'Up to date.');
  assert.equal(updateStatusText(state({ selfUpdate: false, reason: 'development run' }), {}), 'Updates are not checked in a development run.');
  assert.equal(updateStatusText(state({ status: 'checking' }), {}), 'Checking for updates…');
  assert.equal(updateStatusText(state({ status: 'available', version: '1.1.0' }), {}), 'Version 1.1.0 is available.');
  assert.equal(updateStatusText(state({ status: 'downloading', version: '1.1.0', percent: 42 }), {}), 'Downloading version 1.1.0… 42%');
  assert.equal(updateStatusText(state({ status: 'ready', version: '1.1.0' }), {}), 'Version 1.1.0 is ready. Restart to finish installing it.');
  assert.match(updateStatusText(state({ status: 'error' }), {}), /try again later/);
});

test('automatic updates are offered only where the build can replace itself', () => {
  assert.match(autoUpdateText(state({ selfUpdate: true })), /in the background/);
  assert.equal(autoUpdateText(state({ selfUpdate: false, reason: 'Linux tar.gz build' })),
    'This build can’t update itself (Linux tar.gz build). New versions show a notice with a download link.');
});

test('a refused administrator prompt (all-users Windows install) says what the update needs', () => {
  assert.equal(updateStatusText(state({ status: 'ready', version: '1.1.0', error: "Windows did not get an administrator's OK to install the update — click Restart to try again" })),
    'Version 1.1.0 is ready. Windows needs an administrator’s OK to install it: restart and approve the prompt.');
  assert.equal(updateStatusText(state({ status: 'ready', version: '1.1.0' })), 'Version 1.1.0 is ready. Restart to finish installing it.');
});

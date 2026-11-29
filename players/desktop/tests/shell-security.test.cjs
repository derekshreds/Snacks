'use strict';
// snacks://app origin checks, navigation rules, server URL validation and launch configuration.
const test = require('node:test');
const assert = require('node:assert/strict');
const { isAppUrl, isAppDocumentUrl, trustedSender, normalizeServerUrl, isLoopbackServer } = require('../electron/security.cjs');
const { readConfig } = require('../electron/config.cjs');

test('the application origin is exactly snacks://app', () => {
  for (const value of ['snacks://app/', 'snacks://app/index.html', 'snacks://app/js/main.js#x']) assert.equal(isAppUrl(value), true, value);
  for (const value of ['snacks://evil/', 'snacks://app.evil/', 'snacks://user@app/', 'https://app/', 'http://127.0.0.1:1/', 'file:///index.html',
    'javascript:alert(1)', 'about:blank', '', null]) assert.equal(isAppUrl(value), false, String(value));
});

test('only the app document may be a top-level page', () => {
  for (const value of ['snacks://app/', 'snacks://app/index.html', 'snacks://app/movies', 'snacks://app/#/movie/42', 'snacks://app/settings?x=1']) {
    assert.equal(isAppDocumentUrl(value), true, value);
  }
  for (const value of ['snacks://app/api/media/v1/home', 'snacks://app/api', 'snacks://app/js/main.js', 'snacks://app/vendor/hls.js/hls.min.mjs',
    'snacks://app/.env', 'https://example.com/', 'snacks://other/']) assert.equal(isAppDocumentUrl(value), false, value);
});

test('IPC is accepted only from the main frame of the app window on snacks://app', () => {
  const mainFrame = { url: 'snacks://app/' };
  const webContents = { mainFrame };
  const window = { webContents, isDestroyed: () => false };
  assert.equal(trustedSender({ sender: webContents, senderFrame: mainFrame }, window), true);
  assert.equal(trustedSender({ sender: webContents, senderFrame: { url: 'snacks://app/' } }, window), false, 'subframe');
  assert.equal(trustedSender({ sender: {}, senderFrame: mainFrame }, window), false, 'other window');
  assert.equal(trustedSender({ sender: webContents, senderFrame: mainFrame }, null), false);
  assert.equal(trustedSender({ sender: webContents, senderFrame: mainFrame }, { ...window, isDestroyed: () => true }), false);
  mainFrame.url = 'https://example.com/';
  assert.equal(trustedSender({ sender: webContents, senderFrame: mainFrame }, window), false);
});

test('server addresses: http(s), host required, no credentials/query/fragment, at most 2048 characters', () => {
  assert.equal(normalizeServerUrl(' http://192.168.1.5:6767 '), 'http://192.168.1.5:6767/');
  assert.equal(normalizeServerUrl('https://media.example.com/snacks/'), 'https://media.example.com/snacks/');
  assert.equal(normalizeServerUrl('HTTP://Host.Example:80'), 'http://host.example/');
  for (const bad of ['ftp://host', 'http://', 'http://u:p@host', 'http://u@host', 'http://host/?', 'http://host/?a=1', 'http://host/#x', 'http://host/#',
    'host:6767', 'http://host/a/../b', 'http://host/a%2fb', `http://h/${'a'.repeat(2050)}`, 'http://ho st/', 'http:\\\\host', 42, null]) {
    assert.throws(() => normalizeServerUrl(bad), { code: 'bad_request' }, String(bad));
  }
  assert.equal(isLoopbackServer('http://127.0.0.1:17700'), true);
  assert.equal(isLoopbackServer('http://[::1]:1'), true);
  assert.equal(isLoopbackServer('http://localhost:1'), true);
  assert.equal(isLoopbackServer('http://192.168.1.2:1'), false);
  assert.equal(isLoopbackServer('http://127.0.0.1.evil.test/'), false);
});

test('launch configuration: isolated absolute profile dir, loopback-only demo sign-in, smoke only unpackaged', () => {
  assert.deepEqual(readConfig({}), { dataDir: null, demo: null, windowMode: 'shown', smoke: false });
  const config = readConfig({
    SNACKS_PLAYER_DATA_DIR: '/tmp/snacks-x', SNACKS_PLAYER_DEMO_SERVER_URL: 'http://127.0.0.1:17700',
    SNACKS_PLAYER_DEMO_USERNAME: 'family', SNACKS_PLAYER_DEMO_PASSWORD: 'pw', SNACKS_PLAYER_WINDOW: 'hidden', SNACKS_PLAYER_SMOKE: '1',
  });
  assert.deepEqual(config, { dataDir: '/tmp/snacks-x', demo: { serverUrl: 'http://127.0.0.1:17700', username: 'family', password: 'pw' }, windowMode: 'hidden', smoke: true });
  assert.equal(readConfig({ SNACKS_PLAYER_DEMO_DATA_DIR: '/tmp/legacy' }).dataDir, '/tmp/legacy');
  assert.equal(readConfig({ SNACKS_PLAYER_DEMO_SERVER_URL: 'http://localhost:1', SNACKS_PLAYER_DATA_DIR: '/tmp/x' }).demo.username, 'demo');
  assert.equal(readConfig({ SNACKS_PLAYER_SMOKE: '1' }, { isPackaged: true }).smoke, false);
  assert.equal(readConfig({ SNACKS_PLAYER_WINDOW: 'bogus' }).windowMode, 'shown');
  assert.throws(() => readConfig({ SNACKS_PLAYER_DATA_DIR: 'relative/dir' }));
  assert.throws(() => readConfig({ SNACKS_PLAYER_DEMO_SERVER_URL: 'http://192.168.1.4:6767', SNACKS_PLAYER_DATA_DIR: '/tmp/x' }));
  assert.throws(() => readConfig({ SNACKS_PLAYER_DEMO_SERVER_URL: 'http://127.0.0.1:1' }), /isolated profile/);
});

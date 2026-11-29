const test = require('node:test');
const assert = require('node:assert/strict');
const { isAppUrl, trustedSender, trailerUrl } = require('../electron/security.cjs');

test('navigation stays within snacks://app; the retired loopback host origin is refused', () => {
  assert.equal(isAppUrl('snacks://app/?view=library'), true);
  for (const value of ['https://example.com', 'snacks://evil/', 'snacks://app.evil/', 'http://127.0.0.1:53123/', 'file:///tmp/x', 'javascript:alert(1)'])
    assert.equal(isAppUrl(value), false, value);
  // Even when a caller names the old Host origin, an http URL is never the app.
  const legacy = 'http://127.0.0.1:53123';
  assert.equal(isAppUrl(legacy + '/?view=library', legacy), false);
});

test('fullscreen IPC only accepts the application main frame', () => {
  const mainFrame = { url: 'snacks://app/' };
  const webContents = { mainFrame };
  const window = { webContents, isDestroyed: () => false };
  assert.equal(trustedSender({sender: webContents, senderFrame: mainFrame}, window), true);
  assert.equal(trustedSender({sender: webContents, senderFrame: {url: 'snacks://app/'}}, window), false);
  assert.equal(trustedSender({sender: {}, senderFrame: mainFrame}, window), false);
  mainFrame.url = 'https://example.com';
  assert.equal(trustedSender({sender: webContents, senderFrame: mainFrame}, window), false);
  mainFrame.url = 'http://127.0.0.1:53123/';
  assert.equal(trustedSender({sender: webContents, senderFrame: mainFrame}, window, 'http://127.0.0.1:53123'), false, 'the retired Host origin');
});

test('trailers open only a YouTube watch URL built from an eleven-character video ID', () => {
  assert.equal(trailerUrl('Abc123_-xyz'), 'https://www.youtube.com/watch?v=Abc123_-xyz');
  for (const invalid of ['https://evil.test', '../malicious', 'Abc123_-xyz&evil=true', '', 123]) assert.throws(() => trailerUrl(invalid));
});

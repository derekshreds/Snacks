'use strict';
// Server connect, sign-in, households, PINs and safeStorage-encrypted refresh tokens.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const { createHarness, memoryCredentials } = require('./shell-fixtures/harness.cjs');
const { createCredentialStore, createAccounts, parseRenewalRule, BUILTIN_RENEWAL_RULE, sanitizeUser } = require('../electron/auth.cjs');
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
const last = (upstream, predicate = () => true) => upstream.requests.filter(predicate).at(-1);

// Reversible stand-in for Electron's safeStorage (marker + XOR), with a selectable Linux backend.
function fakeSafeStorage({ available = true, backend = 'gnome_libsecret' } = {}) {
  const marker = Buffer.from('ENC1');
  return {
    isEncryptionAvailable: () => available,
    getSelectedStorageBackend: () => backend,
    encryptString: text => Buffer.concat([marker, Buffer.from(text, 'utf8').map(byte => byte ^ 0x5a)]),
    decryptString: bytes => {
      if (!bytes.subarray(0, 4).equals(marker)) throw new Error('bad ciphertext');
      return Buffer.from(bytes.subarray(4).map(byte => byte ^ 0x5a)).toString('utf8');
    },
  };
}

async function realStoreHarness(options = {}) {
  const { mkdtemp } = require('node:fs/promises');
  const os = require('node:os');
  const dataDir = await mkdtemp(path.join(os.tmpdir(), 'snacks-accounts-test-'));
  const credentials = createCredentialStore({ directory: path.join(dataDir, 'credentials'), safeStorage: fakeSafeStorage(options), platform: options.platform || 'darwin' });
  const h = await createHarness({ credentials, dataDir });
  return { ...h, async close() { await h.close(); await fs.rm(dataDir, { recursive: true, force: true }); } };
}

async function filesUnder(directory) {
  const out = [];
  for (const entry of await fs.readdir(directory, { withFileTypes: true, recursive: true })) {
    if (entry.isFile()) out.push(path.join(entry.parentPath ?? entry.path, entry.name));
  }
  return out;
}

test('connect validates the address before any network access and probes GET /server', async () => {
  const h = await createHarness();
  try {
    for (const bad of ['ftp://x', 'http://user:pass@host', 'http://host/?q=1', 'http://host/#f', 'not a url', '', 'http://' + 'a'.repeat(2050)]) {
      await assert.rejects(h.accounts.connect(bad), { code: 'bad_request' }, bad);
    }
    assert.equal(h.upstream.requests.length, 0);
    const info = await h.accounts.connect(h.upstream.url + '/');
    assert.deepEqual(info, { url: h.upstream.url, name: 'Fake Snacks', version: '9.9.9-test', mediaServer: { accountsConfigured: true } });
    assert.deepEqual(h.accounts.getState().server, { url: h.upstream.url, name: 'Fake Snacks', version: '9.9.9-test' });
    assert.equal(h.upstream.requests[0].authorization, null);
  } finally { await h.close(); }
});

test('connect reports not_snacks, server_disabled and unreachable distinctly', async () => {
  const h = await createHarness();
  try {
    h.upstream.options.override = (_req, res) => { res.writeHead(200, { 'Content-Type': 'text/html' }); res.end('<html>router</html>'); return true; };
    await assert.rejects(h.accounts.connect(h.upstream.url), { code: 'not_snacks' });
    h.upstream.options.override = (_req, res) => { res.writeHead(404, { 'Content-Type': 'application/json' }); res.end('{"error":"server_disabled","message":"off"}'); return true; };
    await assert.rejects(h.accounts.connect(h.upstream.url), { code: 'server_disabled' });
    h.upstream.options.override = (_req, res) => { res.writeHead(301, { Location: 'https://elsewhere.test/' }); res.end(); return true; };
    await assert.rejects(h.accounts.connect(h.upstream.url), { code: 'unreachable' });
    await assert.rejects(h.accounts.connect('http://127.0.0.1:9'), { code: 'unreachable' });
  } finally { await h.close(); }
});

test('remembered sign-in stores only an encrypted, bound refresh token (0600) and no password', async () => {
  const h = await realStoreHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    const profile = await h.accounts.signIn({ username: 'alice', password: 'alice-password', remember: true });
    assert.deepEqual(profile, { key: profile.key, userId: 1, displayName: 'Alice', avatar: { color: '#d9a25b', initials: 'A' }, hasPin: false, pinLength: null, restricted: false, remembered: true, sessionOnly: false, loginGroup: profile.loginGroup });
    assert.equal(typeof profile.loginGroup, 'string'); // (the opaque login group; its own case is below)
    assert.match(profile.key, /^p[0-9a-f]{32}$/);
    assert.equal(h.accounts.getState().activeProfileKey, profile.key);
    assert.deepEqual(h.upstream.counters.loginPlatforms, [{ deviceName: 'Test device', platform: 'darwin' }]);

    const files = await filesUnder(h.dataDir);
    const tokenFiles = files.filter(file => file.endsWith('.bin'));
    assert.equal(tokenFiles.length, 1);
    assert.equal(files.some(file => file.endsWith('.tmp')), false);
    if (process.platform !== 'win32') {
      assert.equal((await fs.stat(tokenFiles[0])).mode & 0o777, 0o600);
      assert.equal((await fs.stat(path.join(h.dataDir, 'accounts.json'))).mode & 0o777, 0o600);
    }
    for (const file of files) {
      const text = (await fs.readFile(file)).toString('latin1');
      for (const token of h.upstream.issued) assert.equal(text.includes(token), false, `${path.basename(file)} leaks a token`);
      assert.equal(text.includes('alice-password'), false);
    }
    const state = JSON.stringify(h.accounts.getState());
    for (const token of h.upstream.issued) assert.equal(state.includes(token), false);
  } finally { await h.close(); }
});

test('after a restart a remembered profile activates without a password; access tokens are not persisted', async () => {
  const h = await realStoreHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    const profile = await h.accounts.signIn({ username: 'alice', password: 'alice-password', remember: true });
    const restarted = createAccounts({ dataDir: h.dataDir, fetch, credentials: createCredentialStore({ directory: path.join(h.dataDir, 'credentials'), safeStorage: fakeSafeStorage() }) });
    await restarted.init();
    const state = restarted.getState();
    assert.equal(state.activeProfileKey, null);
    assert.equal(state.profiles[0].remembered, true);
    assert.equal(restarted.context().accessToken, null);
    const user = await restarted.activate(profile.key);
    assert.equal(user.username, 'alice');
    assert.ok(h.upstream.accessTokens.has(restarted.context().accessToken));
  } finally { await h.close(); }
});

test('a token file copied to another account is rejected and deleted', async () => {
  const h = await realStoreHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'alice', password: 'alice-password', remember: true });
    const store = createCredentialStore({ directory: path.join(h.dataDir, 'credentials'), safeStorage: fakeSafeStorage() });
    const [file] = (await filesUnder(h.dataDir)).filter(name => name.endsWith('.bin'));
    const forged = path.join(path.dirname(file), 'lforged.bin');
    await fs.copyFile(file, forged);
    assert.equal(await store.load('lforged', { serverUrl: `${h.upstream.url}/`, userId: 99 }), null);
    await assert.rejects(fs.stat(forged));
    await fs.writeFile(forged, 'garbage');
    assert.equal(await store.load('lforged', { serverUrl: `${h.upstream.url}/`, userId: 1 }), null);
  } finally { await h.close(); }
});

test('a PIN length reaches the renderer only for a PIN profile and only as a whole 4–8', () => {
  const user = (fields) => sanitizeUser({ id: 5, username: 'kid', hasPin: true, ...fields }).pinLength;
  assert.equal(user({ pinLength: 4 }), 4);
  assert.equal(user({ pinLength: 8 }), 8);
  for (const bad of [3, 9, 4.5, '6', null, undefined, -4]) assert.equal(user({ pinLength: bad }), null, String(bad));
  assert.equal(user({ hasPin: false, pinLength: 4 }), null, 'no PIN: no length');
});

test('household sign-in lists every profile; PINs are required, checked by the server and never stored', async () => {
  const h = await realStoreHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    const parent = await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const { profiles, activeProfileKey } = h.accounts.getState();
    assert.deepEqual(profiles.map(p => [p.displayName, p.hasPin, p.restricted, p.remembered]), [['Parent', false, false, true], ['Kid', true, true, true]]);
    // The PIN's length, when the server sends it, reaches the picker (its pad unlocks at the last digit); none without a PIN.
    assert.deepEqual(profiles.map(p => p.pinLength), [null, 4]);
    assert.equal(activeProfileKey, parent.key);
    const kid = profiles.find(p => p.displayName === 'Kid');

    await assert.rejects(h.accounts.activate(kid.key), { code: 'pin_required' });
    // The server names a wait only while a PIN lock runs: none after one wrong PIN.
    await assert.rejects(h.accounts.activate(kid.key, '0000'), error => error.code === 'pin_invalid' && error.retryAfterSeconds === undefined);
    await assert.rejects(h.accounts.activate(kid.key, '12a4'), { code: 'bad_request' });
    const parentToken = h.accounts.context().accessToken;
    const kidUser = await h.accounts.activate(kid.key, '1234');
    assert.deepEqual(kidUser, { id: 11, username: 'kid', displayName: 'Kid', hasPin: true, pinLength: 4, restricted: true, avatar: { color: '#22c55e', initials: 'K' } });
    assert.notEqual(h.accounts.context().accessToken, parentToken);

    // Switching back and forth never reuses a PIN profile's token without its PIN.
    await h.accounts.activate(parent.key);
    await assert.rejects(h.accounts.activate(kid.key), { code: 'pin_required' });

    const pinBodies = h.fetchLog.filter(entry => String(entry.init.body || '').includes('1234'));
    assert.ok(pinBodies.length >= 1);
    assert.ok(pinBodies.every(entry => entry.url.endsWith('/api/media/v1/auth/token')));
    for (const file of await filesUnder(h.dataDir)) {
      const text = (await fs.readFile(file)).toString('latin1').replace(/[0-9a-f]{32,}/g, '');
      assert.equal(text.includes('1234'), false, path.basename(file));
      assert.equal(/"pin"/.test(text), false);
    }
  } finally { await h.close(); }
});

// ("Shares the login" is a FACT. Every Profile the shell hands the renderer
// carries `loginGroup`, an opaque id equal exactly for the profiles of one sign-in on this device — never the stored login id (the
// credentials-file key), never stored, stable for the run. The renderer only compares it.)
test('every profile carries an opaque loginGroup — equal within one sign-in, different across sign-ins, never the stored login id, stable within the run', async () => {
  const h = await realStoreHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    const alice = await h.accounts.signIn({ username: 'alice', password: 'alice-password', remember: true });
    const parent = await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const byName = () => Object.fromEntries(h.accounts.getState().profiles.map(p => [p.displayName, p.loginGroup]));
    const groups = byName();
    assert.deepEqual(Object.keys(groups).sort(), ['Alice', 'Kid', 'Parent']);
    for (const [name, group] of Object.entries(groups)) assert.ok(typeof group === 'string' && group.length > 0, `${name}'s loginGroup is a non-empty string: ${group}`);
    assert.equal(groups.Kid, groups.Parent, 'one sign-in (family): one group');
    assert.notEqual(groups.Alice, groups.Parent, 'another sign-in (alice): another group');
    assert.equal(parent.loginGroup, groups.Parent, "signIn's own Profile carries its group");
    assert.equal(alice.loginGroup, groups.Alice, "signIn's own Profile carries its group");
    const stored = (await filesUnder(h.dataDir)).filter(file => file.endsWith('.bin')).map(file => path.basename(file, '.bin'));
    assert.equal(stored.length, 2, 'two sign-ins stored');
    for (const group of Object.values(groups)) {
      assert.doesNotMatch(group, /^l[0-9a-f]{32}$/, 'not a stored login id');
      assert.equal(stored.includes(group), false, 'not a credentials-file key');
    }
    const accountsFile = (await fs.readFile(path.join(h.dataDir, 'accounts.json'))).toString('utf8');
    for (const group of Object.values(groups)) assert.equal(accountsFile.includes(group), false, 'never stored');
    assert.deepEqual(byName(), groups, 'stable across getState calls');
    await h.accounts.activate(alice.key);
    assert.deepEqual(byName(), groups, 'stable across an activation');
  } finally { await h.close(); }
});

test('activating the active PIN profile again with its PIN mints a new access token (auth.revoked {profile})', async () => {
  const h = await createHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const kid = h.accounts.getState().profiles.find(p => p.displayName === 'Kid');
    await h.accounts.activate(kid.key, '1234');
    const minted = () => h.upstream.requests.filter(r => r.path.endsWith('/auth/token')).length;
    const before = minted();
    await h.accounts.activate(kid.key);
    assert.equal(minted(), before, 'no PIN: already active, nothing to do');
    h.upstream.expireAccessTokens();
    await h.accounts.activate(kid.key, '1234');
    assert.equal(minted(), before + 1, 'with the PIN: a new token');
    assert.equal((await h.call('/api/media/v1/home')).status, 200);
    await assert.rejects(h.accounts.activate(kid.key, '9999'), { code: 'pin_invalid' });
  } finally { await h.close(); }
});

test('sign-out revokes the device and forgets its token; profiles stay listed', async () => {
  const h = await realStoreHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    const profile = await h.accounts.signIn({ username: 'alice', password: 'alice-password', remember: true });
    const [device] = [...h.upstream.refreshTokens.values()];
    await h.accounts.signOut(profile.key);
    assert.equal(device.revoked, true);
    assert.equal((await filesUnder(h.dataDir)).filter(file => file.endsWith('.bin')).length, 0);
    const state = h.accounts.getState();
    assert.equal(state.activeProfileKey, null);
    assert.equal(state.profiles[0].remembered, false);
    await assert.rejects(h.accounts.activate(profile.key), { code: 'needs_auth' });
  } finally { await h.close(); }
});

test('signInHint: the user name of a signed-out profile only; getState never lists user names', async () => {
  const h = await createHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    const parent = await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const kid = h.accounts.getState().profiles.find(p => p.displayName === 'Kid');
    assert.equal(h.accounts.signInHint(parent.key), null, 'signed in: nothing to prefill');
    assert.equal(h.accounts.signInHint(kid.key), null);
    await h.accounts.signOut(parent.key);
    assert.deepEqual(h.accounts.signInHint(parent.key), { username: 'family' });
    assert.deepEqual(h.accounts.signInHint(kid.key), { username: 'kid' }, 'each profile its own name');
    assert.equal(JSON.stringify(h.accounts.getState()).includes('"username"'), false, 'no user names in the state');
    assert.equal(h.accounts.signInHint('p' + 'f'.repeat(32)), null, 'unknown profile');
    assert.equal(h.accounts.signInHint(42), null);
    // Signed in again: no hint.
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    assert.equal(h.accounts.signInHint(parent.key), null);
  } finally { await h.close(); }
});

test('forget removes one household profile; forgetting the last one signs the device out', async () => {
  const h = await createHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const [parent, kid] = h.accounts.getState().profiles;
    const [device] = [...h.upstream.refreshTokens.values()];
    await h.accounts.forget(kid.key);
    assert.deepEqual(h.accounts.getState().profiles.map(p => p.displayName), ['Parent']);
    assert.equal(device.revoked, false);
    assert.equal(h.accounts.getState().activeProfileKey, parent.key);
    await h.accounts.forget(parent.key);
    assert.equal(device.revoked, true);
    assert.deepEqual(h.accounts.getState(), { ...h.accounts.getState(), profiles: [], activeProfileKey: null });
  } finally { await h.close(); }
});

test('secure storage modes: Linux basic_text needs the explicit opt-in; unavailable never persists', async () => {
  const linux = createCredentialStore({ directory: '/nonexistent', safeStorage: fakeSafeStorage({ backend: 'basic_text' }), platform: 'linux' });
  assert.equal(linux.mode(), 'basic_text');
  assert.equal(createCredentialStore({ directory: '/x', safeStorage: fakeSafeStorage({ backend: 'unknown' }), platform: 'linux' }).mode(), 'basic_text');
  assert.equal(createCredentialStore({ directory: '/x', safeStorage: fakeSafeStorage({ backend: 'gnome_libsecret' }), platform: 'linux' }).mode(), 'keychain');
  assert.equal(createCredentialStore({ directory: '/x', safeStorage: fakeSafeStorage({ available: false }), platform: 'darwin' }).mode(), 'unavailable');

  const h = await realStoreHarness({ backend: 'basic_text', platform: 'linux' });
  try {
    assert.equal(h.accounts.secureStorageMode(), 'basic_text');
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'alice', password: 'alice-password', remember: false });
    assert.equal((await filesUnder(h.dataDir)).filter(file => file.endsWith('.bin')).length, 0);
    assert.equal(h.accounts.getState().profiles[0].remembered, true, 'usable for this session');
    assert.equal(h.accounts.getState().profiles[0].sessionOnly, true, 'and ends at quit (the renderer clears its data then)');
    await h.accounts.signIn({ username: 'alice', password: 'alice-password', remember: true });
    assert.equal(h.accounts.getState().profiles[0].sessionOnly, false, 'remembered: kept past quit');
    assert.equal((await filesUnder(h.dataDir)).filter(file => file.endsWith('.bin')).length, 1);
  } finally { await h.close(); }

  const none = await createHarness({ credentials: memoryCredentials('unavailable') });
  try {
    await none.accounts.connect(none.upstream.url);
    await none.accounts.signIn({ username: 'alice', password: 'alice-password', remember: true });
    assert.equal(none.credentials.files.size, 0);
  } finally { await none.close(); }
});

test('session-only devices are revoked at quit; remembered ones are kept', async () => {
  const h = await createHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'alice', password: 'alice-password', remember: false });
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const flags = () => h.accounts.getState().profiles.map(p => [p.displayName, p.remembered, p.sessionOnly]);
    assert.deepEqual(flags().filter(([name]) => name === 'Alice'), [['Alice', true, true]], 'the session-only sign-in');
    assert.ok(flags().filter(([name]) => name !== 'Alice').every(([, remembered, sessionOnly]) => remembered && !sessionOnly), JSON.stringify(flags()));
    await h.accounts.shutdown(2000);
    const devices = [...h.upstream.refreshTokens.values()];
    assert.deepEqual(devices.map(device => [device.userId, device.revoked]), [[1, true], [10, false]]);
    assert.ok(flags().every(([, remembered, sessionOnly]) => !remembered && !sessionOnly), `after quit nothing is signed in in memory: ${JSON.stringify(flags())}`);
  } finally { await h.close(); }
});

test('sign-in errors carry the server code, never its text', async () => {
  const h = await createHarness();
  try {
    await assert.rejects(h.accounts.signIn({ username: 'alice', password: 'x', remember: false }), { code: 'needs_auth' });
    await h.accounts.connect(h.upstream.url);
    await assert.rejects(h.accounts.signIn({ username: 'alice', password: 'wrong', remember: false }), error => error.code === 'unauthorized' && !error.message.includes('Wrong'));
    h.upstream.options.override = (req, res, url) => {
      if (!url.pathname.endsWith('/auth/login')) return false;
      res.writeHead(409, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ error: 'device_limit', message: 'internal detail /srv/x', devices: [] }));
      return true;
    };
    await assert.rejects(h.accounts.signIn({ username: 'alice', password: 'alice-password', remember: false }), error => error.code === 'device_limit' && !error.message.includes('/srv'));
    await assert.rejects(h.accounts.signIn({ username: '', password: 'p', remember: false }), { code: 'bad_request' });
    await assert.rejects(h.accounts.signIn({ username: 'a', password: 'p'.repeat(1025), remember: false }), { code: 'bad_request' });
  } finally { await h.close(); }
});

// ---- A PIN profile's token renewed while a playback session is live ---------------------------------------------------------

async function pinProfilePlaying(h, { live = true } = {}) {
  await h.accounts.connect(h.upstream.url);
  await h.accounts.signIn({ username: 'family', password: 'family-password', remember: false });
  const kid = h.accounts.getState().profiles.find(p => p.displayName === 'Kid');
  await h.accounts.activate(kid.key, '1234');
  if (live) await startPlaying(h);
  return kid;
}

/** The kid's film starts: the renderer's create through the proxy, then two advancing reports. */
async function startPlaying(h) {
  {
    // The renderer's create: the proxy remembers the session until it is DELETEd, and that is what "live" means here.
    h.upstream.options.override = (req, res, url) => {
      if (url.pathname !== '/api/media/v1/playback/sessions' || req.method !== 'POST') return false;
      // Its start position, as every create answer names it (the server's renewal rule counts the first report from it).
      h.upstream.playback.opened('ps_abcdefgh1234', { userId: 11, startPosition: 0 });
      res.writeHead(200, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ sessionId: 'ps_abcdefgh1234', heartbeatSeconds: 10, startPositionSeconds: 0 }));
      return true;
    };
    const created = await h.call('/api/media/v1/playback/sessions', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"itemId":1}' });
    assert.equal(created.status, 200);
    assert.deepEqual(h.proxy.trackedSessions(), ['ps_abcdefgh1234']);
    // And it plays: two reports, the second past the first (the shell renews only while the film plays — the owner's decision).
    await report(h, 'playing', 10);
    await report(h, 'playing', 12);
    assert.equal(h.proxy.playing(), true);
  }
}

/** A progress report of the kid's session through the proxy (what the renderer's reporter sends). */
async function report(h, state, positionSeconds) {
  const answer = await h.call('/api/media/v1/playback/sessions/ps_abcdefgh1234/progress', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ state, positionSeconds }) });
  assert.equal(answer.status, 200);
}

test('a PIN profile\'s token is renewed without its PIN at expiresAt − 60 s while a playback session is live', async () => {
  const h = await createHarness();
  try {
    h.upstream.options.pinRenewal = true;
    h.upstream.options.liveSession = (userId) => userId === 11;
    h.upstream.options.accessTtlMs = 30_000; // already inside the renewal window
    await pinProfilePlaying(h, { live: false });
    const before = h.accounts.context();
    await startPlaying(h); // its first report advances past the start: inside the window, the renewal is asked at once
    await h.quiet();
    const response = await h.call('/api/media/v1/me');
    assert.equal(response.status, 200);
    assert.equal(h.upstream.counters.renewals, 1, 'renewed once');
    const after = h.accounts.context();
    assert.notEqual(after.accessToken, before.accessToken);
    assert.ok(after.expiresAt > before.expiresAt);
    const me = last(h.upstream, r => r.path.endsWith('/me'));
    assert.equal(me.authorization, `Bearer ${after.accessToken}`, 'the request went out with the renewed token');
    const renewal = h.fetchLog.find(entry => entry.url.endsWith('/auth/token') && String(entry.init.body).includes('"renew":true'));
    assert.ok(renewal, 'renew: true');
    // (Read as JSON: the refresh token is random hex, which can hold "1234" by chance.)
    const sent = JSON.parse(String(renewal.init.body));
    assert.equal('pin' in sent, false, 'never the PIN');
    assert.equal(Object.values(sent).includes('1234'), false, 'never the PIN, under any name');
    assert.equal(renewal.init.headers.Authorization, `Bearer ${before.accessToken}`, 'the still-valid token is the proof');
    assert.deepEqual(h.events.filter(e => e.type === 'auth-required'), []);
    // The renewal timer: a token that has a minute and a half left is renewed 60 s before it ends, by itself.
    h.upstream.options.accessTtlMs = 61_200;
    await h.accounts.activate(h.accounts.getState().profiles.find(p => p.displayName === 'Kid').key, '1234');
    await sleep(1600);
    assert.equal(h.upstream.counters.renewals, 2, 'renewed by its timer, no request needed');
  } finally { await h.close(); }
});

test('without a live playback session, or on a server that does not renew, a PIN profile\'s token lapses and its 401 asks for the PIN as before', async () => {
  const idle = await createHarness();
  try {
    idle.upstream.options.pinRenewal = true;
    idle.upstream.options.liveSession = () => true;
    idle.upstream.options.accessTtlMs = 1_000;
    await pinProfilePlaying(idle, { live: false });
    await idle.call('/api/media/v1/me');
    assert.equal(idle.upstream.counters.renewals + idle.upstream.counters.renewalsRefused, 0, 'nothing playing: not even asked');
    await sleep(1100);
    assert.equal((await idle.call('/api/media/v1/me')).status, 401);
    assert.equal(idle.events.filter(e => e.type === 'auth-required').length, 1, 'the PIN pad, as before');
  } finally { await idle.close(); }
  const old = await createHarness();
  try {
    old.upstream.options.pinRenewal = false; // an older server: renew is unknown → pin_required
    old.upstream.options.accessTtlMs = 1_500;
    await pinProfilePlaying(old);
    await old.call('/api/media/v1/me');
    await old.call('/api/media/v1/me');
    assert.equal(old.upstream.counters.renewalsRefused, 1, 'asked once for this token, then not again');
    await sleep(1600);
    assert.equal((await old.call('/api/media/v1/me')).status, 401);
    assert.equal(old.events.filter(e => e.type === 'auth-required').length, 1);
  } finally { await old.close(); }
});

// ---- The renewal on the server's clock, and the sessions the server ended -----------------------------------------------------

/**
 * The device's clocks and timers, under the case's hand, and the fake server's clock beside them. `pass(ms)`: time passes
 * (both clocks; the device's timers fire in order); `sleep(ms)`: the device sleeps (its wall clock and the server's move, its
 * monotonic clock and timers stand still); `jump(ms)`: the device's wall clock is set by hand (no time passes). After each
 * timer, `pass` waits until every upstream request it started is answered and read (the harness's quiet(): state, never a
 * fixed sleep: a real sleep(20) per answer fails under load).
 * Both clocks count from one fixed `base` (the moment the clocks were made, unless the case names one): real time never
 * enters them (`Date.now() + passed` would let a loaded machine's real seconds into the 2 s tolerances: the horizon case
 * failed that way under load).
 */
function deviceClocks({ behindMs = 0, base = null } = {}) {
  let passed = 0;
  const start = base ?? Date.now();
  const realNow = () => start;
  let mono = 0;
  let jumps = 0;
  const timers = new Set();
  const settle = async () => { for (let i = 0; i < 3; i++) await new Promise(resolve => setImmediate(resolve)); };
  return {
    quiet: null, // clockedHarness: the harness's quiet()
    serverNow: () => realNow() + passed,
    accounts: {
      now: () => realNow() + passed - behindMs + jumps,
      monotonic: () => mono,
      setTimer: (fn, ms) => { const timer = { fn, at: mono + Math.max(0, Number(ms) || 0) }; timers.add(timer); return timer; },
      clearTimer: timer => { timers.delete(timer); },
    },
    async pass(ms) {
      const end = mono + ms;
      for (;;) {
        const next = [...timers].filter(timer => timer.at <= end).sort((a, b) => a.at - b.at)[0];
        if (!next) break;
        timers.delete(next);
        passed += next.at - mono;
        mono = next.at;
        next.fn();
        await settle();
        await this.quiet(); // what the timer started (a renewal, a clock re-read) answered and read
      }
      passed += end - mono;
      mono = end;
    },
    sleep(ms) { passed += ms; },
    jump(ms) { jumps += ms; },
    get passed() { return passed; },
  };
}

test('the cases\' fake clocks hold still in real time: only pass / sleep / jump move them (real seconds of a loaded machine never leak into the 2 s tolerances)', async () => {
  const clocks = deviceClocks({ behindMs: 90_000 });
  const before = [clocks.serverNow(), clocks.accounts.now(), clocks.accounts.monotonic()];
  await sleep(60);
  assert.deepEqual([clocks.serverNow(), clocks.accounts.now(), clocks.accounts.monotonic()], before, 'no real time in them');
  clocks.sleep(1000);
  assert.deepEqual([clocks.serverNow() - before[0], clocks.accounts.now() - before[1], clocks.accounts.monotonic() - before[2]], [1000, 1000, 0], 'sleep: the wall clocks only');
});

async function clockedHarness(clocks, ttlMs) {
  const h = await createHarness({ accountsOptions: clocks.accounts });
  clocks.quiet = () => h.quiet();
  h.upstream.options.serverNow = clocks.serverNow;
  h.upstream.options.pinRenewal = true;
  h.upstream.options.liveSession = () => true; // a server that would renew: the shell decides whether to ask
  h.upstream.options.accessTtlMs = ttlMs;
  return h;
}

const renewals = h => h.upstream.counters.renewals + h.upstream.counters.renewalsRefused;

test('the renewal on the server\'s clock: a device 90 s behind renews at expiresAt − 60 s of the server (not 90 s after it would lapse); with no live session nothing is asked, though the token has minutes left and the server would renew', async () => {
  const clocks = deviceClocks({ behindMs: 90_000 });
  const h = await clockedHarness(clocks, 150_000);
  try {
    await pinProfilePlaying(h);
    await clocks.pass(85_000);
    assert.equal(renewals(h), 0, '85 s after the PIN: the token has 65 s left on the server');
    await clocks.pass(7_000);
    assert.equal(h.upstream.counters.renewals, 1, 'renewed by 92 s: due at 90 s on the server\'s clock (the device\'s own clock says 180 s)');
    const renewed = h.accounts.context();
    assert.ok(renewed.expiresAt - clocks.serverNow() > 140_000, 'a fresh token');
  } finally { await h.close(); }

  const idle = deviceClocks();
  const n = await clockedHarness(idle, 150_000);
  try {
    await pinProfilePlaying(n, { live: false });
    assert.ok(n.accounts.context().expiresAt - idle.serverNow() > 61_000, 'more than 61 s left: no race with the token\'s end');
    await idle.pass(89_000);
    assert.equal(renewals(n), 0);
    await idle.pass(2_000);
    assert.equal(renewals(n), 0, 'the timer came at expiresAt − 60 s and asked nothing: no playback session is live');
    await idle.pass(60_000);
    assert.equal(renewals(n), 0, 'nor later');
    assert.equal((await n.call('/api/media/v1/me')).status, 401);
    assert.equal(n.events.filter(e => e.type === 'auth-required').length, 1, 'the token lapsed: the PIN pad, as before');
  } finally { await n.close(); }
});

test('the renewal after a sleep or a clock jump: a device that wakes inside the window renews at once; a wall clock set back 200 s re-reads the server\'s clock and still renews on time', async () => {
  const slept = deviceClocks();
  const h = await clockedHarness(slept, 150_000);
  try {
    await pinProfilePlaying(h);
    await slept.pass(30_000);
    slept.sleep(100_000); // 130 s after the PIN: 20 s left on the server, the timer stood still
    assert.equal(renewals(h), 0);
    await h.accounts.resumed(); // main.cjs: powerMonitor 'resume'
    await until(() => h.upstream.counters.renewals === 1, 'the renewal at once on waking');
    assert.equal((await h.call('/api/media/v1/me')).status, 200, 'no PIN pad');
  } finally { await h.close(); }

  const jumped = deviceClocks();
  const j = await clockedHarness(jumped, 150_000);
  try {
    await pinProfilePlaying(j);
    await jumped.pass(10_000);
    jumped.jump(-200_000); // the device's clock set back: read alone it puts the renewal 200 s late
    await jumped.pass(75_000);
    assert.equal(renewals(j), 0, '85 s after the PIN: not due yet');
    await jumped.pass(7_000);
    assert.equal(j.upstream.counters.renewals, 1, 'renewed by 92 s on the server\'s clock');
  } finally { await j.close(); }
});

test('the renewal on waking reads the window on the SERVER\'s clock: a device 90 s behind the server wakes with 20 s left on the token there (110 s by its own clock) — renewed at once, not left to lapse', async () => {
  const clocks = deviceClocks({ behindMs: 90_000 });
  const h = await clockedHarness(clocks, 150_000);
  try {
    await pinProfilePlaying(h);
    await clocks.pass(30_000);
    clocks.sleep(100_000); // 130 s after the PIN on the server: 20 s left there; the device's clock says 110 s are left
    assert.equal(renewals(h), 0, 'asleep: nothing asked');
    await h.accounts.resumed(); // main.cjs: powerMonitor 'resume'
    await h.quiet();
    assert.equal(h.upstream.counters.renewals, 1, 'renewed at once on waking: inside the server\'s 60 s window');
    assert.equal((await h.call('/api/media/v1/me')).status, 200, 'no PIN pad');
  } finally { await h.close(); }
});

test('the proxy forgets a playback session the server ended: a 410 from its routes, a 404 from its PATCH or progress, its session.ended on the event stream — so no renewal is asked for it; a 404 of one of its files is no end', async () => {
  const h = await createHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'alice', password: 'alice-password', remember: false });
    let next = 0;
    const ids = ['ps_endedby410aa', 'ps_endedby404bb', 'ps_endedbyevent', 'ps_stillliveccc'];
    let stream = null;
    h.upstream.options.override = (req, res, url) => {
      const path = url.pathname;
      if (path === '/api/media/v1/playback/sessions' && req.method === 'POST') {
        res.writeHead(200, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ sessionId: ids[next++], heartbeatSeconds: 10, serverTime: new Date().toISOString() }));
        return true;
      }
      if (path.endsWith(`/${ids[0]}/progress`)) {
        res.writeHead(410, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ error: 'session_expired', message: 'Ended.', reason: 'expired' }));
        return true;
      }
      if (path.endsWith(`/${ids[1]}`) && req.method === 'PATCH') {
        res.writeHead(404, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ error: 'not_found', message: 'No such session.' }));
        return true;
      }
      if (/\/ps_stillliveccc\/subtitles\/x\.vtt$/.test(path)) {
        res.writeHead(404, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ error: 'not_found', message: 'No such subtitle.' }));
        return true;
      }
      if (path === '/api/media/v1/events') {
        res.writeHead(200, { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-store' });
        stream = res;
        res.write(': ping\r\n\r\n');
        return true;
      }
      return false;
    };
    const create = () => h.call('/api/media/v1/playback/sessions', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"itemId":1}' });
    for (let i = 0; i < 4; i++) assert.equal((await create()).status, 200);
    assert.deepEqual(h.proxy.trackedSessions().sort(), [...ids].sort());
    const events = await h.call('/api/media/v1/events');
    const reader = events.body.getReader();
    const drain = (async () => { for (;;) { const { done } = await reader.read(); if (done) return; } })().catch(() => {});
    await until(() => stream, 'the event stream open');

    assert.equal((await h.call(`/api/media/v1/playback/sessions/${ids[0]}/progress`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"positionSeconds":12,"state":"playing"}' })).status, 410);
    assert.equal(h.proxy.trackedSessions().includes(ids[0]), false, 'ended (410): forgotten');
    assert.equal((await h.call(`/api/media/v1/playback/sessions/${ids[1]}`, { method: 'PATCH', headers: { 'Content-Type': 'application/json' }, body: '{"positionSeconds":12}' })).status, 404);
    assert.equal(h.proxy.trackedSessions().includes(ids[1]), false, 'unknown to the server (404 on its PATCH): forgotten');
    assert.equal((await h.call(`/api/media/v1/playback/sessions/${ids[3]}/subtitles/x.vtt`)).status, 404);
    assert.equal(h.proxy.trackedSessions().includes(ids[3]), true, 'a missing subtitle file is not an end');
    // The event, split across writes (and a CRLF across two of them), after another session's end the device never had.
    stream.write('event: session.ended\r\ndata: {"sessionId":"ps_notmineatall0","reason":"admin"}\r\n\r\nevent: sess');
    await sleep(30);
    stream.write('ion.ended\r');
    await sleep(30);
    stream.write(`\ndata: {"sessionId":"${ids[2]}",`);
    await sleep(30);
    stream.write('"reason":"expired"}\r\n\r\n');
    await until(() => !h.proxy.trackedSessions().includes(ids[2]), 'session.ended read off the stream');
    assert.deepEqual(h.proxy.trackedSessions(), [ids[3]], 'only the session that still lives');
    stream.end();
    await drain;
  } finally { await h.close(); }
});

async function until(probe, label, timeout = 3000) {
  const end = Date.now() + timeout;
  for (;;) {
    if (await probe()) return;
    if (Date.now() > end) throw new Error(`timed out waiting for ${label}`);
    await sleep(20);
  }
}

test('the renewal and the device\'s token budget (every /auth/token call spends one): a renewal answered 429 is asked again after its Retry-After — not taken for a refusal, no PIN pad', async () => {
  const clocks = deviceClocks();
  const h = await clockedHarness(clocks, 150_000);
  try {
    await pinProfilePlaying(h);
    let spent = 0;
    h.upstream.options.override = (req, res, url) => {
      if (url.pathname !== '/api/media/v1/auth/token' || spent > 0) return false;
      spent += 1;
      res.writeHead(429, { 'Content-Type': 'application/json', 'Retry-After': '4' });
      res.end(JSON.stringify({ error: 'too_many_attempts', message: 'Too many profile token requests from this device. Wait a moment and try again.', retryAfterSeconds: 4 }));
      return true;
    };
    await clocks.pass(91_000);
    assert.equal(spent, 1, 'the renewal at expiresAt − 60 s met the budget');
    assert.equal(h.upstream.counters.renewals, 0);
    await clocks.pass(5_000);
    assert.equal(h.upstream.counters.renewals, 1, 'asked again 4 s later: renewed');
    await clocks.pass(60_000);
    assert.equal((await h.call('/api/media/v1/me')).status, 200, 'past the old token\'s end: no PIN pad');
    assert.deepEqual(h.events.filter(e => e.type === 'auth-required'), []);
  } finally { await h.close(); }
});

test('the renewal at the 24 h horizon (every renewal there answers 200 with the same expiresAt): a renewal that does not move the token\'s end is the last — nothing asked again before every request of the last minute, no 429, and the PIN pad comes at the token\'s end', async () => {
  const clocks = deviceClocks();
  const h = await clockedHarness(clocks, 150_000);
  h.upstream.options.pinHorizonMs = 260_000; // the chain's horizon: 260 s after the PIN (24 h on the server)
  h.upstream.options.minRenewGainMs = 0; // an older server without the least gain (the current one refuses it: the next case)
  try {
    await pinProfilePlaying(h);
    let asked = 0;
    const live = h.upstream.options.override;
    h.upstream.options.override = (req, res, url) => {
      if (url.pathname === '/api/media/v1/auth/token') asked += 1;
      return live(req, res, url);
    };
    await clocks.pass(91_000);
    assert.equal(h.upstream.counters.renewals, 1, 'renewed at 90 s: to the horizon, 110 s later than before');
    assert.ok(Math.abs(h.accounts.context().expiresAt - (clocks.serverNow() - 91_000 + 260_000)) < 2000, 'the new end is the horizon');
    await clocks.pass(110_000); // 201 s: the renewed token's window — renewed again, to the same end
    assert.equal(h.upstream.counters.renewals, 2, 'asked once at expiresAt − 60 s: 200, the same expiresAt');
    for (let i = 0; i < 6; i += 1) {
      assert.equal((await h.call('/api/media/v1/me')).status, 200);
      await clocks.pass(8_000);
    }
    assert.equal(asked, 2, 'never asked again in the last minute — not before each request (ensureFresh)');
    assert.equal(h.upstream.counters.budgetRefused, 0, 'no 429');
    await clocks.pass(15_000); // 264 s: past the horizon
    assert.equal((await h.call('/api/media/v1/me')).status, 401);
    assert.equal(h.events.filter(e => e.type === 'auth-required').length, 1, 'the token lapsed: the PIN pad, as before');
    assert.equal(asked, 2);
  } finally { await h.close(); }
});

test('the renewal at the 24 h horizon on a server that refuses a renewal that would not move the token\'s end by 1 min (403 pin_required): renewed once to the horizon, refused at the next window and never asked again while it lasts, the PIN pad at its end', async () => {
  const clocks = deviceClocks();
  const h = await clockedHarness(clocks, 150_000);
  h.upstream.options.pinHorizonMs = 260_000;
  h.upstream.options.renewWhilePlaying = true; // the server's renewal rule, the least gain with it (minRenewGainMs follows: 60 s)
  try {
    await pinProfilePlaying(h);
    let asked = 0;
    const live = h.upstream.options.override;
    h.upstream.options.override = (req, res, url) => {
      if (url.pathname === '/api/media/v1/auth/token') asked += 1;
      return live(req, res, url);
    };
    let position = 12;
    const play = async (ms) => { for (let left = ms; left > 0; left -= 10_000) { position += 10; await report(h, 'playing', position); await clocks.pass(Math.min(10_000, left)); } };
    await play(91_000);
    assert.equal(h.upstream.counters.renewals, 1, 'renewed at 90 s: to the horizon, 110 s later than before');
    await play(110_000); // 201 s: the renewed token's window — a renewal there would end where it ends: refused
    assert.deepEqual([h.upstream.counters.renewals, h.upstream.counters.renewalsRefused, asked], [1, 1, 2], 'asked once more: 403');
    for (let i = 0; i < 6; i += 1) {
      assert.equal((await h.call('/api/media/v1/me')).status, 200);
      position += 8; await report(h, 'playing', position);
      await clocks.pass(8_000);
    }
    assert.equal(asked, 2, 'a refusal for that token: not asked again while it lasts');
    await clocks.pass(15_000); // 264 s: past the horizon
    assert.equal((await h.call('/api/media/v1/me')).status, 401);
    assert.equal(h.events.filter(e => e.type === 'auth-required').length, 1, 'the token lapsed: the PIN pad');
  } finally { await h.close(); }
});

test('a renewal that fails for now — a 500, then the server unreachable — is asked again after a backoff while the token lasts (not taken for a refusal); the requests between ask nothing', async () => {
  const clocks = deviceClocks();
  const h = await clockedHarness(clocks, 150_000);
  try {
    await pinProfilePlaying(h);
    const live = h.upstream.options.override;
    let asked = 0;
    h.upstream.options.override = (req, res, url) => {
      if (url.pathname !== '/api/media/v1/auth/token') return live(req, res, url);
      asked += 1;
      if (asked === 1) {
        res.writeHead(500, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ error: 'internal', message: 'Something went wrong.' }));
        return true;
      }
      if (asked === 2) { req.socket.destroy(); return true; }
      return false;
    };
    await clocks.pass(91_000);
    assert.equal(asked, 1, 'the renewal at expiresAt − 60 s met a 500');
    for (let i = 0; i < 3; i += 1) assert.equal((await h.call('/api/media/v1/me')).status, 200);
    assert.equal(asked, 1, 'the requests meanwhile ask nothing (the backoff runs)');
    await clocks.pass(5_500);
    assert.equal(asked, 2, 'asked again 5 s later: the server unreachable');
    await clocks.pass(10_500);
    assert.equal(asked, 3, 'and 10 s after that');
    assert.equal(h.upstream.counters.renewals, 1, 'renewed');
    await clocks.pass(60_000);
    assert.equal((await h.call('/api/media/v1/me')).status, 200, 'past the old token\'s end: no PIN pad');
    assert.deepEqual(h.events.filter(e => e.type === 'auth-required'), []);
  } finally { await h.close(); }
});

test('a renewal answered 401 (the device\'s sign-in ended) forgets the device\'s refresh token as any 401 does — the PIN alone can no longer unlock the profile, sign in again', async () => {
  const clocks = deviceClocks();
  const h = await clockedHarness(clocks, 150_000);
  try {
    const kid = await pinProfilePlaying(h);
    const live = h.upstream.options.override;
    h.upstream.options.override = (req, res, url) => {
      if (url.pathname !== '/api/media/v1/auth/token') return live(req, res, url);
      res.writeHead(401, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ error: 'unauthorized', message: 'Device revoked.' }));
      return true;
    };
    await clocks.pass(91_000);
    assert.equal(h.events.filter(e => e.type === 'auth-required').length, 1, 'auth-required at once');
    assert.equal(h.accounts.context().accessToken ?? null, null, 'the profile is no longer active');
    h.upstream.options.override = live;
    await assert.rejects(h.accounts.activate(kid.key, '1234'), 'the refresh token was forgotten: the PIN alone does not unlock');
  } finally { await h.close(); }
});

test('the renewal only while the film plays (the owner\'s decision): paused at the renewal time, nothing is asked — the token ends and its 401 brings the PIN pad; played on before it ends, the renewal is asked at once', async () => {
  const clocks = deviceClocks();
  const h = await clockedHarness(clocks, 150_000);
  try {
    await pinProfilePlaying(h);
    await report(h, 'paused', 12.4);
    assert.equal(h.proxy.playing(), false, 'paused');
    await clocks.pass(91_000);
    assert.equal(renewals(h), 0, 'due at 90 s, paused: nothing asked (no budget spent on a refusal)');
    for (let i = 0; i < 3; i += 1) assert.equal((await h.call('/api/media/v1/me')).status, 200);
    assert.equal(renewals(h), 0, 'nor before the requests of the last minute');
    await report(h, 'playing', 12.4);
    assert.equal(renewals(h), 0, 'a play at the paused place does not advance');
    await report(h, 'playing', 14);
    await h.quiet(); // the renewal it started answered
    assert.equal(h.upstream.counters.renewals, 1, 'it advanced again before the token ended: renewed at once');
    // Paused again until the renewed token ends: the PIN pad at its end.
    await report(h, 'paused', 14.2);
    await clocks.pass(31 * 60_000);
    assert.equal(h.upstream.counters.renewals, 1, 'paused through the renewed token: nothing asked');
    assert.equal((await h.call('/api/media/v1/me')).status, 401);
    assert.equal(h.events.filter(e => e.type === 'auth-required').length, 1, 'the PIN pad, at the next request after its end');
  } finally { await h.close(); }
});

test('a renewal refused while the film had stopped (the server\'s rule: 403 when the server saw no advancing playing report in its window) is not final — asked again once it plays again; while it plays on without a stop, a refusal is not asked again (no storm)', async () => {
  const clocks = deviceClocks();
  const h = await clockedHarness(clocks, 8 * 60_000); // an 8-minute token
  h.upstream.options.renewWhilePlaying = true;
  // The owner set the server's window to 5 minutes (PinRenewalPlayingWindowMinutes; the shell counts the default 10): the
  // shell still sees an advancing report inside its window when the server no longer does — a refusal it cannot foresee
  // (a device that slept past the server's 10 minutes is seen by the shell itself).
  h.upstream.options.playingWindowMs = 5 * 60_000;
  try {
    await pinProfilePlaying(h);
    let asked = 0;
    const live = h.upstream.options.override;
    h.upstream.options.override = (req, res, url) => { if (url.pathname === '/api/media/v1/auth/token') asked += 1; return live(req, res, url); };
    // The device slept 7 min 10 s (its timers stood still): the token's last minute, its last advancing report 7 min old.
    const tokenEnd = h.accounts.context().expiresAt;
    clocks.sleep(tokenEnd - clocks.serverNow() - 50_000);
    assert.equal(h.proxy.playing(), true, 'the shell\'s own count: an advancing report within 10 minutes, not paused');
    // Inside the window by a request: asked, refused 403.
    assert.equal((await h.call('/api/media/v1/me')).status, 200);
    assert.equal(asked, 1, 'asked once');
    assert.equal(h.upstream.counters.renewalsRefused, 1, 'refused: no advancing playing report in the server\'s 5 minutes');
    for (let i = 0; i < 3; i += 1) assert.equal((await h.call('/api/media/v1/me')).status, 200);
    await report(h, 'playing', 13);
    await h.quiet(); // a renewal it started would have been answered
    assert.equal(asked, 1, 'playing on without a stop: not asked again (a server that never renews gets no storm)');
    // A stop, then it plays again: asked again, and the server (which saw that advancing report) renews.
    await report(h, 'buffering', 13.2);
    await report(h, 'playing', 15);
    await h.quiet();
    assert.equal(asked, 2, 'asked again when it played again');
    assert.equal(h.upstream.counters.renewals, 1, 'renewed');
    assert.deepEqual(h.events.filter(e => e.type === 'auth-required'), []);
  } finally { await h.close(); }
});

test('a film that plays on for longer than several token lives never meets the PIN pad (controlled clocks, the server renewing only while it plays)', async () => {
  const clocks = deviceClocks();
  const h = await clockedHarness(clocks, 150_000);
  h.upstream.options.renewWhilePlaying = true;
  h.upstream.options.renewTtlMs = 150_000; // each renewed token lives 150 s too: many renewals in 10 minutes
  try {
    await pinProfilePlaying(h);
    let position = 12;
    for (let t = 0; t < 10 * 60_000; t += 10_000) {
      position += 10;
      await report(h, 'playing', position); // the heartbeat, every 10 s of playing
      await clocks.pass(10_000);
      assert.equal((await h.call('/api/media/v1/me')).status, 200, `still unlocked at ${(t + 10_000) / 1000} s`);
    }
    assert.ok(h.upstream.counters.renewals >= 5, `renewed every token life (${h.upstream.counters.renewals})`);
    assert.equal(h.upstream.counters.renewalsRefused, 0);
    assert.deepEqual(h.events.filter(e => e.type === 'auth-required'), [], 'never the PIN pad');
  } finally { await h.close(); }
});

test('the Date header\'s whole seconds never blur a clock that is right — device and server agree to the ms (900 ms into a second), the renewal comes at expiresAt − 60 s exactly', async () => {
  const clocks = deviceClocks({ base: 1_794_300_000_900 });
  const h = await clockedHarness(clocks, 150_000);
  try {
    await pinProfilePlaying(h);
    await clocks.pass(89_950);
    assert.equal(renewals(h), 0, '50 ms before it is due');
    await clocks.pass(100);
    assert.equal(h.upstream.counters.renewals, 1, 'due at 90.000 s: renewed');
  } finally { await h.close(); }
});

// ---- What the shell reads the server's clock from, what "playing" means — the server's own renewal rule — a 429's Retry-After,
// and an advance counted as the server counts it ----

/** An answer the case scripts for one route (the rest go to the harness's own fake). */
function scriptRoute(h, match, answer) {
  const live = h.upstream.options.override;
  h.upstream.options.override = (req, res, url) => (match(req, url) ? (answer(req, res, url), true) : live ? live(req, res, url) : false);
}

test('the renewal\'s server clock is read only from answers the server made just now: a cached artwork answer replaying a Date two days old moves nothing (the renewal still comes at expiresAt − 60 s); a lone no-store answer with a stale Date is not taken either; a server whose clock really moved says so twice and is followed', async () => {
  // (1) A cached image (Chromium replays its ORIGINAL headers): read as a clock it would set the estimate two days back, and the
  // renewal due at 90 s would never come — the token would lapse while the film played.
  const clocks = deviceClocks();
  const h = await clockedHarness(clocks, 150_000);
  try {
    await pinProfilePlaying(h);
    scriptRoute(h, (req, url) => url.pathname.startsWith('/api/media/v1/artwork/'), (req, res) => {
      res.writeHead(200, { 'Content-Type': 'image/jpeg', 'Cache-Control': 'private, max-age=31536000, immutable', Date: new Date(clocks.serverNow() - 2 * 86400_000).toUTCString(), 'Content-Length': '3' });
      res.end(Buffer.from([0xff, 0xd8, 0xff]));
    });
    // Two of them (Home loads a grid of images cached the same day: their replayed Dates agree with each other).
    for (const key of ['a', 'b']) {
      const art = await h.call(`/api/media/v1/artwork/${key.repeat(64)}`);
      assert.equal(art.status, 200);
      await art.arrayBuffer();
    }
    assert.ok(Math.abs(h.accounts.serverNow() - clocks.serverNow()) < 2000, 'the estimate did not move');
    await clocks.pass(85_000);
    assert.equal(renewals(h), 0);
    await clocks.pass(7_000);
    assert.equal(h.upstream.counters.renewals, 1, 'renewed by 92 s');
    await clocks.pass(60_000);
    assert.equal((await h.call('/api/media/v1/me')).status, 200, 'past the old token\'s end: still unlocked');
  } finally { await h.close(); }

  // (2) One no-store answer whose Date is two days old (a replaying proxy): one reading that jumps a server-set estimate is
  // not taken alone; the next fresh answer agrees with the estimate and drops it.
  const lone = deviceClocks();
  const l = await clockedHarness(lone, 150_000);
  try {
    await pinProfilePlaying(l);
    let stale = 1;
    scriptRoute(l, (req, url) => url.pathname === '/api/media/v1/home' && stale > 0, (req, res) => {
      stale -= 1;
      res.writeHead(200, { 'Content-Type': 'application/json', Date: new Date(lone.serverNow() - 2 * 86400_000).toUTCString() });
      res.end('{"rows":[]}');
    });
    assert.equal((await l.call('/api/media/v1/home')).status, 200);
    assert.ok(Math.abs(l.accounts.serverNow() - lone.serverNow()) < 2000, 'a lone stale reading is held back');
    assert.equal((await l.call('/api/media/v1/me')).status, 200);
    await lone.pass(85_000);
    assert.equal(renewals(l), 0);
    await lone.pass(7_000);
    assert.equal(l.upstream.counters.renewals, 1, 'renewed by 92 s on the right clock');
  } finally { await l.close(); }

  // (3) The server's clock steps 30 s ahead (its own time service): every answer says so — the second one is followed, and the
  // renewal comes 30 s earlier by the device's clock, at expiresAt − 60 s of the server's. With one reading it would not move.
  for (const readings of [1, 2]) {
    const moved = deviceClocks();
    const m = await clockedHarness(moved, 150_000);
    try {
      await pinProfilePlaying(m);
      m.upstream.options.serverNow = () => moved.serverNow() + 30_000;
      for (let i = 0; i < readings; i += 1) assert.equal((await m.call('/api/media/v1/me')).status, 200);
      m.upstream.options.serverNow = moved.serverNow; // (the fake's other answers: its tokens keep their own clock)
      await moved.pass(61_000);
      if (readings === 2) assert.equal(m.upstream.counters.renewals, 1, 'two agreeing readings: the estimate moved 30 s, the renewal came at 60 s');
      else assert.equal(renewals(m), 0, 'one reading: not taken, nothing due yet at 61 s');
    } finally { await m.close(); }
  }
});

test('the renewal\'s clock takes a jump only when a second, independent reading AGREES with it: two stale no-store answers two days and one day old (disagreeing with each other and with the estimate) move nothing', async () => {
  const clocks = deviceClocks();
  const h = await clockedHarness(clocks, 150_000);
  try {
    await pinProfilePlaying(h);
    const ages = [2 * 86400_000, 86400_000];
    scriptRoute(h, (req, url) => url.pathname === '/api/media/v1/home' && ages.length > 0, (req, res) => {
      res.writeHead(200, { 'Content-Type': 'application/json', Date: new Date(clocks.serverNow() - ages.shift()).toUTCString() });
      res.end('{"rows":[]}');
    });
    assert.equal((await h.call('/api/media/v1/home')).status, 200);
    assert.equal((await h.call('/api/media/v1/home')).status, 200);
    assert.equal(ages.length, 0, 'both stale answers read (the precondition)');
    const off = h.accounts.serverNow() - clocks.serverNow();
    assert.ok(Math.abs(off) < 2000, `two disagreeing stale readings are not taken (off by ${Math.round(off / 1000)} s)`);
  } finally { await h.close(); }
});

test('the renewal\'s clock forgets a pending stale reading once a fresh one agrees with the estimate: stale, fresh, then the same stale offset again — never paired across the fresh one', async () => {
  const clocks = deviceClocks();
  const h = await clockedHarness(clocks, 150_000);
  try {
    await pinProfilePlaying(h);
    let stale = 0;
    scriptRoute(h, (req, url) => url.pathname === '/api/media/v1/home', (req, res) => {
      stale += 1;
      res.writeHead(200, { 'Content-Type': 'application/json', Date: new Date(clocks.serverNow() - 2 * 86400_000).toUTCString() });
      res.end('{"rows":[]}');
    });
    assert.equal((await h.call('/api/media/v1/home')).status, 200); // stale
    assert.equal((await h.call('/api/media/v1/me')).status, 200); // fresh: agrees with the estimate
    assert.equal((await h.call('/api/media/v1/home')).status, 200); // stale again, the same offset
    assert.equal(stale, 2, 'two stale answers (the precondition)');
    const off = h.accounts.serverNow() - clocks.serverNow();
    assert.ok(Math.abs(off) < 2000, `stale readings with a fresh one between are not paired (off by ${Math.round(off / 1000)} s)`);
  } finally { await h.close(); }
});

test('the renewal\'s clock does not trust an account call\'s Date at once: GET /server on connect answering with a Date two days old is one reading, held back like any other (only the wake\'s re-read is trusted)', async () => {
  const clocks = deviceClocks();
  const h = await clockedHarness(clocks, 150_000);
  try {
    await pinProfilePlaying(h);
    h.upstream.options.serverNow = () => clocks.serverNow() - 2 * 86400_000;
    await h.accounts.connect(h.upstream.url);
    h.upstream.options.serverNow = clocks.serverNow;
    const off = h.accounts.serverNow() - clocks.serverNow();
    assert.ok(Math.abs(off) < 2000, `a lone stale account-call reading is held back (off by ${Math.round(off / 1000)} s)`);
  } finally { await h.close(); }
});

test('a picture that waits — `buffering` after the film advanced (a seek, a stall, a preparing wait), not paused — is renewed as the server renews it; a wait longer than the server\'s 10-minute window is not (the server would refuse), and the film playing again renews at once', async () => {
  const clocks = deviceClocks();
  const h = await clockedHarness(clocks, 150_000);
  h.upstream.options.renewWhilePlaying = true;
  try {
    await pinProfilePlaying(h); // playing 10, 12
    await report(h, 'buffering', 12.4); // the picture waits: the viewer did not pause
    assert.equal(h.proxy.playing(), true, 'still being watched');
    await clocks.pass(92_000);
    assert.equal(h.upstream.counters.renewals, 1, 'renewed at 90 s while the picture waited');
    assert.equal(h.upstream.counters.renewalsRefused, 0, 'the server agreed: an advancing report within its 10 minutes');
    await clocks.pass(60_000);
    assert.equal((await h.call('/api/media/v1/me')).status, 200, 'no PIN pad over a film that waits');
    assert.deepEqual(h.events.filter(e => e.type === 'auth-required'), []);
  } finally { await h.close(); }

  const longWait = deviceClocks();
  const w = await clockedHarness(longWait, 15 * 60_000);
  w.upstream.options.renewWhilePlaying = true;
  try {
    await pinProfilePlaying(w);
    await report(w, 'buffering', 12.4);
    await longWait.pass(14 * 60_000 + 10_000); // the timer came at 14 min: the last advancing report was 14 min old
    assert.equal(w.proxy.playing(), false, 'a wait past the server\'s window: not counted');
    assert.equal(renewals(w), 0, 'nothing asked (the server would refuse)');
    await report(w, 'playing', 13); // the picture comes back: it advances again
    await w.quiet();
    assert.equal(w.upstream.counters.renewals, 1, 'renewed at once');
  } finally { await w.close(); }
});

test('the renewal\'s 10-minute window counts from when the advancing report LEFT (the server stamps it on arrival, so the shell\'s window ends first): a report whose answer came 1.5 s late on the server\'s clock does not stretch it — 600.3 s after it was sent the film no longer counts as playing', async () => {
  const clocks = deviceClocks();
  const h = await clockedHarness(clocks, 3600_000); // an hour's token: no renewal falls inside the case
  h.upstream.options.renewWhilePlaying = true;
  try {
    await pinProfilePlaying(h); // playing 10, 12 (advancing)
    let late = 0;
    scriptRoute(h, (req, url) => /\/progress$/.test(url.pathname), (req, res) => {
      if (late++ === 0) clocks.sleep(1500); // the first one's answer leaves the server 1.5 s after the report arrived
      res.writeHead(200, { 'Content-Type': 'application/json' });
      res.end('{}');
    });
    const sentAt = clocks.serverNow();
    await report(h, 'playing', 20); // advancing; answered 1.5 s later
    assert.equal(clocks.serverNow() - sentAt, 1500, 'the answer came 1.5 s after the report left (the precondition)');
    await report(h, 'buffering', 20.2); // the picture waits from now on: never paused
    clocks.sleep(600_000 - 1500 - 300);
    assert.equal(h.proxy.playing(), true, '599.7 s after the report left: inside the window');
    clocks.sleep(600);
    assert.equal(h.proxy.playing(), false, '600.3 s after it left: past the server\'s 10 minutes — the server would refuse, the shell asks nothing');
  } finally { await h.close(); }
});

test('the renewal counts an advance exactly as the server does: a play report 0.3 s past the paused place is no advance (paused 11.6 min, then played on inside the token\'s last minute: renewed at the next heartbeat, never refused and blocked)', async () => {
  const clocks = deviceClocks();
  const h = await clockedHarness(clocks, 750_000); // a 12.5-minute token
  h.upstream.options.renewWhilePlaying = true;
  try {
    await pinProfilePlaying(h); // playing 10, 12
    await report(h, 'paused', 12);
    await clocks.pass(696_000); // paused 11.6 min: the timer came at 11.5 min and asked nothing
    assert.equal(renewals(h), 0);
    await report(h, 'playing', 12.3); // played on: its first report is 0.3 s past the paused place
    await h.quiet();
    assert.equal(renewals(h), 0, '0.3 s is no advance (the server\'s 0.5 s margin): nothing asked, so nothing refused');
    await clocks.pass(10_000);
    await report(h, 'playing', 22.3); // the heartbeat
    await h.quiet();
    assert.equal(h.upstream.counters.renewals, 1, 'renewed at the heartbeat');
    assert.equal(h.upstream.counters.renewalsRefused, 0);
    await clocks.pass(45_000); // past the old token's end
    assert.equal((await h.call('/api/media/v1/me')).status, 200, 'playing: never the PIN pad');
  } finally { await h.close(); }
});

test('a renewal answered 429 waits the server\'s Retry-After (8 s), not the shell\'s own backoff (5 s)', async () => {
  const clocks = deviceClocks();
  const h = await clockedHarness(clocks, 150_000);
  try {
    await pinProfilePlaying(h);
    let asked = 0;
    scriptRoute(h, (req, url) => url.pathname === '/api/media/v1/auth/token' && asked++ === 0, (req, res) => {
      res.writeHead(429, { 'Content-Type': 'application/json', 'Retry-After': '8' });
      res.end(JSON.stringify({ error: 'too_many_attempts', message: 'Too many profile token requests from this device. Wait a moment and try again.', retryAfterSeconds: 8 }));
    });
    await clocks.pass(91_000);
    assert.equal(asked, 1, 'the renewal at expiresAt − 60 s met the budget');
    await clocks.pass(5_500);
    assert.equal(asked, 1, '5.5 s later: still waiting out the server\'s 8 s');
    await clocks.pass(3_000);
    assert.equal(asked, 2, 'asked again after 8 s');
    assert.equal(h.upstream.counters.renewals, 1, 'renewed');
  } finally { await h.close(); }
});

test('the renewal takes its marks as the server records them: the first report counts from the create\'s start position, a PATCH\'s position is a mark, and only live sessions count — another session still live keeps counting until it ends', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    const advanced = [];
    const own = h.accounts.playbackAdvanced;
    h.accounts.playbackAdvanced = (detail) => { advanced.push(detail); return own(detail); };
    let next = 0;
    const plan = [['ps_startsat100aa', 100], ['ps_patchedsess01', 0], ['ps_firstsession', 0], ['ps_secondsessio', 0], ['ps_oldserverxx01', undefined]];
    scriptRoute(h, (req, url) => url.pathname === '/api/media/v1/playback/sessions' && req.method === 'POST', (req, res) => {
      const [sessionId, start] = plan[next++];
      res.writeHead(200, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ sessionId, heartbeatSeconds: 10, ...(start === undefined ? {} : { startPositionSeconds: start }) }));
    });
    scriptRoute(h, (req, url) => url.pathname === '/api/media/v1/playback/sessions/ps_firstsession/progress' && next >= 4, (req, res) => {
      res.writeHead(410, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ error: 'session_expired', message: 'Ended.', reason: 'expired' }));
    });
    const create = async () => assert.equal((await h.call('/api/media/v1/playback/sessions', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"itemId":1}' })).status, 200);
    const progress = (id, state, positionSeconds) => h.call(`/api/media/v1/playback/sessions/${id}/progress`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ state, positionSeconds }) });

    // The create starts at 100 (a resume): its first report counts from there.
    await create();
    await progress('ps_startsat100aa', 'playing', 100.3);
    assert.equal(h.proxy.playing(), false, '0.3 s past the start: no advance');
    await progress('ps_startsat100aa', 'playing', 101);
    assert.equal(h.proxy.playing(), true, '0.7 s past its previous report: an advance');
    assert.equal(advanced.length, 1);
    assert.equal((await h.call('/api/media/v1/playback/sessions/ps_startsat100aa', { method: 'DELETE' })).status, 204);
    assert.equal(h.proxy.playing(), false, 'DELETEd: its reports count no more');

    // A PATCH carries a position (a seek with a change): the next report counts from it.
    await create();
    await progress('ps_patchedsess01', 'paused', 40);
    assert.equal((await h.call('/api/media/v1/playback/sessions/ps_patchedsess01', { method: 'PATCH', headers: { 'Content-Type': 'application/json' }, body: '{"positionSeconds":300}' })).status, 200);
    await progress('ps_patchedsess01', 'playing', 300.3);
    assert.equal(advanced.length, 1, '0.3 s past the PATCH\'s position: no advance');
    await progress('ps_patchedsess01', 'playing', 301);
    assert.equal(advanced.length, 2, 'past it: an advance');
    assert.equal((await h.call('/api/media/v1/playback/sessions/ps_patchedsess01', { method: 'DELETE' })).status, 204);

    // Two live sessions (a replacement made before the old one ended): the old one's advance counts while it lives.
    await create();
    await progress('ps_firstsession', 'playing', 5);
    assert.equal(h.proxy.playing(), true);
    await create();
    assert.equal(h.proxy.playing(), true, 'the first session is still live: its advance still counts (the server counts it too)');
    assert.equal((await progress('ps_firstsession', 'playing', 15)).status, 410);
    assert.equal(h.proxy.playing(), false, 'it ended (410): nothing of it counts');
    await progress('ps_secondsessio', 'playing', 3);
    assert.equal(h.proxy.playing(), true, 'the second one\'s first report: 3 s past its start');

    // A create answer without startPositionSeconds (not this contract): its first report advances nothing — the stricter side.
    await create();
    await progress('ps_oldserverxx01', 'paused', 9);
    assert.equal(h.proxy.playing(), false, 'the latest report is a pause');
    const before = advanced.length;
    await progress('ps_oldserverxx01', 'playing', 9.4);
    assert.equal(advanced.length, before, 'no advance within 0.5 s of the paused report');
  } finally { await h.close(); }
});

test('the renewal follows a session a PATCH renamed (the contract lets a PATCH answer name the session under a new id; the renderer then reports under it): tracked under the new id, its marks carried over, its reports count — the film is still playing; its DELETE ends it', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    const advanced = [];
    const own = h.accounts.playbackAdvanced;
    h.accounts.playbackAdvanced = (detail) => { advanced.push(detail); return own(detail); };
    const json = (res, status, body) => { res.writeHead(status, { 'Content-Type': 'application/json' }); res.end(JSON.stringify(body)); };
    scriptRoute(h, (req, url) => url.pathname === '/api/media/v1/playback/sessions' && req.method === 'POST', (req, res) => json(res, 200, { sessionId: 'ps_beforepatch01', heartbeatSeconds: 10, startPositionSeconds: 0 }));
    scriptRoute(h, (req, url) => url.pathname === '/api/media/v1/playback/sessions/ps_beforepatch01' && req.method === 'PATCH', (req, res) => json(res, 200, { sessionId: 'ps_afterpatch001', startPositionSeconds: 40, serverTime: new Date().toISOString() }));
    const progress = (id, state, positionSeconds) => h.call(`/api/media/v1/playback/sessions/${id}/progress`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ state, positionSeconds }) });
    assert.equal((await h.call('/api/media/v1/playback/sessions', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"itemId":1}' })).status, 200);
    await progress('ps_beforepatch01', 'playing', 5);
    assert.equal(h.proxy.playing(), true);
    const patched = await h.call('/api/media/v1/playback/sessions/ps_beforepatch01', { method: 'PATCH', headers: { 'Content-Type': 'application/json' }, body: '{"positionSeconds":40}' });
    assert.equal(patched.status, 200);
    assert.equal((await patched.json()).sessionId, 'ps_afterpatch001', 'the answer passes through whole');
    assert.deepEqual(h.proxy.trackedSessions(), ['ps_afterpatch001'], 'tracked under the new id');
    assert.equal(h.proxy.playing(), true, 'its advance carried over: still playing');
    await progress('ps_afterpatch001', 'playing', 40.3);
    assert.equal(advanced.length, 1, '0.3 s past the PATCH\'s position: no advance (the mark carried over)');
    await progress('ps_afterpatch001', 'playing', 41);
    assert.equal(advanced.length, 2, 'its reports count under the new id');
    assert.equal(h.proxy.playing(), true);
    assert.equal((await h.call('/api/media/v1/playback/sessions/ps_afterpatch001', { method: 'DELETE' })).status, 204);
    assert.deepEqual(h.proxy.trackedSessions(), []);
    assert.equal(h.proxy.playing(), false, 'DELETEd: nothing plays');
  } finally { await h.close(); }
});

// ---- The server's renewal rule (`features.pinRenewal`) and the last try before the token's end ----

/** A clocked harness whose server says its rule in GET /server (`features.pinRenewal`), with `rule` set on the fake first. */
async function ruledHarness(clocks, ttlMs, rule = {}) {
  const h = await clockedHarness(clocks, ttlMs);
  Object.assign(h.upstream.options, { advertiseRule: true, renewWhilePlaying: true }, rule);
  return h;
}

test('the renewal rule is read member by member (feature detection): absent → the built-in rule exactly (playing, 10 min, 0.5 s, 60 s); present → every member; a malformed member → the built-in value (unknown where there is none), never the whole object', () => {
  assert.deepEqual(parseRenewalRule(undefined), BUILTIN_RENEWAL_RULE);
  assert.deepEqual(parseRenewalRule({ accessEndReason: true }), BUILTIN_RENEWAL_RULE, 'an older server without `features.pinRenewal`');
  assert.deepEqual(parseRenewalRule({ pinRenewal: 'yes' }), BUILTIN_RENEWAL_RULE, 'not an object');
  assert.deepEqual(parseRenewalRule({ pinRenewal: [1] }), BUILTIN_RENEWAL_RULE, 'an array');
  assert.deepEqual(BUILTIN_RENEWAL_RULE, { advertised: false, requiresPlaying: true, playingWindowMinutes: 10, advanceSeconds: 0.5, renewedLifetimeMinutes: null, horizonHours: null, minimumExtensionSeconds: 60, capToRuntime: false, runtimeSlackMinutes: null });
  const rule = { requiresPlaying: false, playingWindowMinutes: 2, advanceSeconds: 1, renewedLifetimeMinutes: 30, horizonHours: 24, minimumExtensionSeconds: 90, capToRuntime: true, runtimeSlackMinutes: 15 };
  assert.deepEqual(parseRenewalRule({ pinRenewal: rule }), { advertised: true, ...rule });
  const bad = parseRenewalRule({ pinRenewal: { requiresPlaying: 'false', playingWindowMinutes: -2, advanceSeconds: '0.5', renewedLifetimeMinutes: Infinity, horizonHours: 0, minimumExtensionSeconds: null, capToRuntime: 1, runtimeSlackMinutes: NaN } });
  assert.deepEqual(bad, { advertised: true, requiresPlaying: true, playingWindowMinutes: 10, advanceSeconds: 0.5, renewedLifetimeMinutes: null, horizonHours: null, minimumExtensionSeconds: 60, capToRuntime: false, runtimeSlackMinutes: null });
});

test('the shell follows the server\'s rule — read at connect and from every GET /server the renderer makes (the player asks at each create); absent on an older server → the built-in rule; a changed setting shows on the next read', async () => {
  const h = await createHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    assert.deepEqual(h.accounts.renewalRule(), BUILTIN_RENEWAL_RULE, 'an older server: the built-in rule');
    h.upstream.options.advertiseRule = true;
    h.upstream.options.playingWindowMs = 2 * 60_000;
    assert.equal((await h.call('/api/media/v1/server')).status, 200, 'the renderer\'s GET /server through the proxy');
    assert.equal(h.accounts.renewalRule().playingWindowMinutes, 2, 'its rule, handed to accounts');
    h.upstream.options.serverFeatures = { pinRenewal: { requiresPlaying: 'no' } };
    await h.call('/api/media/v1/server');
    assert.equal(h.accounts.renewalRule().requiresPlaying, true, 'a malformed member: the built-in value');
  } finally { await h.close(); }
});

test('the renewal rule\'s `requiresPlaying: false` (the admin\'s switch): a PAUSED film\'s token is renewed at expiresAt − 60 s as the server renews it; with the rule on (the default) nothing is asked while paused', async () => {
  for (const requiresPlaying of [false, true]) {
    const clocks = deviceClocks();
    const h = await ruledHarness(clocks, 150_000, { renewWhilePlaying: requiresPlaying });
    try {
      await pinProfilePlaying(h);
      assert.equal(h.accounts.renewalRule().requiresPlaying, requiresPlaying, 'the rule read at connect');
      await report(h, 'paused', 12.4);
      assert.equal(h.proxy.playing(), !requiresPlaying, requiresPlaying ? 'paused: not playing' : 'paused, but the rule renews any live session');
      await clocks.pass(91_000);
      if (requiresPlaying) assert.equal(renewals(h), 0, 'the owner\'s rule: nothing asked while paused');
      else assert.deepEqual([h.upstream.counters.renewals, h.upstream.counters.renewalsRefused], [1, 0], 'renewed while paused');
    } finally { await h.close(); }
  }
});

test('the renewal rule\'s changed window (2 min): a film stalled for 3 min at the renewal time is not asked for (the server would refuse it: no advancing report in ITS window); played on, it is renewed at once', async () => {
  const clocks = deviceClocks();
  const h = await ruledHarness(clocks, 300_000, { playingWindowMs: 2 * 60_000 });
  try {
    await pinProfilePlaying(h); // advancing reports now
    assert.equal(h.accounts.renewalRule().playingWindowMinutes, 2);
    await clocks.pass(30_000);
    await report(h, 'buffering', 12); // a stall: the picture waits, nothing advances
    await clocks.pass(212_000); // the renewal is due at 240 s: the last advance 242 s ago (the built-in 10 min would ask)
    assert.equal(renewals(h), 0, 'outside the server\'s 2-minute window: nothing asked (no refusal spent)');
    await report(h, 'playing', 14);
    await h.quiet();
    assert.deepEqual([h.upstream.counters.renewals, h.upstream.counters.renewalsRefused], [1, 0], 'played on: renewed at once');
  } finally { await h.close(); }
});

test('the renewal rule\'s `minimumExtensionSeconds` timing: with 3-minute renewals and a 150 s least gain the server can grant only in the token\'s last 30 s — asked then, never at expiresAt − 60 s (a certain 403)', async () => {
  const clocks = deviceClocks();
  const h = await ruledHarness(clocks, 150_000, { renewTtlMs: 180_000, minRenewGainMs: 150_000 });
  try {
    await pinProfilePlaying(h);
    assert.equal(h.accounts.renewalRule().minimumExtensionSeconds, 150);
    for (let at = 30; at < 120; at += 30) { await clocks.pass(30_000); await report(h, 'playing', 12 + at); }
    await clocks.pass(121_000 - clocks.passed);
    assert.equal(renewals(h), 0, '29 s before its end: not yet (the built-in rule asked at 60 s: refused)');
    await report(h, 'playing', 140);
    await clocks.pass(3_000);
    await h.quiet();
    assert.deepEqual([h.upstream.counters.renewals, h.upstream.counters.renewalsRefused], [1, 0], 'asked inside the last 30 s: granted');
  } finally { await h.close(); }
});

test('the renewal rule\'s horizon: a chain whose horizon (PIN entry + horizonHours) leaves less than the least gain asks nothing more — the PIN pad at the token\'s end, no refused renewal', async () => {
  const clocks = deviceClocks();
  const h = await ruledHarness(clocks, 150_000, { renewTtlMs: 180_000, pinHorizonMs: 240_000 });
  try {
    await pinProfilePlaying(h);
    for (let at = 0; at < 230; at += 20) { await report(h, 'playing', 12 + at); await clocks.pass(20_000); }
    assert.deepEqual([h.upstream.counters.renewals, h.upstream.counters.renewalsRefused], [1, 0], 'renewed once, to the horizon (240 s); then nothing asked');
    await clocks.pass(15_000);
    assert.equal((await h.call('/api/media/v1/me')).status, 401, 'the token ended at the horizon');
    assert.equal(h.events.filter(e => e.type === 'auth-required').length, 1, 'the PIN pad');
    assert.equal(h.upstream.counters.renewalsRefused, 0, 'no renewal it knew would fail');
  } finally { await h.close(); }
});

test('the renewal rule\'s capToRuntime: a title whose straight-through end (plus the slack) is before the token\'s end + the least gain asks nothing; with the slack it is asked and granted', async () => {
  for (const slackMs of [0, 30 * 60_000]) {
    const clocks = deviceClocks();
    const h = await ruledHarness(clocks, 150_000, { capToRuntime: true, runtimeSlackMs: slackMs });
    try {
      await h.accounts.connect(h.upstream.url);
      await h.accounts.signIn({ username: 'family', password: 'family-password', remember: false });
      const kid = h.accounts.getState().profiles.find(p => p.displayName === 'Kid');
      await h.accounts.activate(kid.key, '1234');
      h.upstream.options.override = (req, res, url) => {
        if (url.pathname !== '/api/media/v1/playback/sessions' || req.method !== 'POST') return false;
        h.upstream.playback.opened('ps_abcdefgh1234', { userId: 11, startPosition: 0, endsAt: clocks.serverNow() + 30_000 });
        res.writeHead(200, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ sessionId: 'ps_abcdefgh1234', heartbeatSeconds: 10, startPositionSeconds: 0, durationSeconds: 30, serverTime: new Date(clocks.serverNow()).toISOString() }));
        return true;
      };
      assert.equal((await h.call('/api/media/v1/playback/sessions', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"itemId":1}' })).status, 200);
      await report(h, 'playing', 1);
      await report(h, 'playing', 3);
      await clocks.pass(91_000);
      if (slackMs === 0) assert.equal(renewals(h), 0, 'capped at the 30 s title\'s end: nothing asked');
      else assert.deepEqual([h.upstream.counters.renewals, h.upstream.counters.renewalsRefused], [1, 0], 'with 30 min of slack: renewed');
    } finally { await h.close(); }
  }
});

test('a renewal answered 429 whose Retry-After reaches past the token\'s end is asked once more just before that end (not given up: the PIN pad while PLAYING); a second failure there gives up — the pad at the end', async () => {
  for (const lastAnswer of [200, 429]) {
    const clocks = deviceClocks();
    const h = await clockedHarness(clocks, 150_000);
    try {
      await pinProfilePlaying(h);
      let asked = 0;
      scriptRoute(h, (req, url) => url.pathname === '/api/media/v1/auth/token' && (asked++ === 0 || lastAnswer === 429), (req, res) => {
        res.writeHead(429, { 'Content-Type': 'application/json', 'Retry-After': '120' });
        res.end(JSON.stringify({ error: 'too_many_attempts', message: 'Too many profile token requests from this device. Wait a moment and try again.', retryAfterSeconds: 120 }));
      });
      await clocks.pass(91_000);
      assert.equal(asked, 1, 'the renewal at expiresAt − 60 s met a 120 s wait (past the token\'s end)');
      await clocks.pass(55_000);
      assert.equal(asked, 1, 'not before the last try');
      await clocks.pass(2_000);
      assert.equal(asked, 2, 'asked once more, just before the end (147 s)');
      await clocks.pass(10_000);
      if (lastAnswer === 200) {
        assert.equal(h.upstream.counters.renewals, 1, 'renewed: the film plays on');
        assert.equal((await h.call('/api/media/v1/me')).status, 200, 'past the old end: still valid');
        assert.equal(h.events.filter(e => e.type === 'auth-required').length, 0, 'no PIN pad');
      } else {
        assert.equal(asked, 2, 'no third ask');
        assert.equal((await h.call('/api/media/v1/me')).status, 401, 'given up: the token ended');
      }
    } finally { await h.close(); }
  }
});

test('reauthenticate (`pinRequired: false`): the active profile\'s revoked token is minted again silently at once — one POST /auth/token, no request bound to meet a 401 first; a profile with a CACHED PIN is asked for too (the renderer asks only when it holds the profile PIN-less) and, when the server still wants the PIN (403 pin_required), gets auth-required with its PIN learnt again; a device whose sign-in this shell no longer holds gets auth-required with NO request', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    const before = h.accounts.context().accessToken;
    h.upstream.accessTokens.clear(); // the server revoked it (an access change of the profile)
    const from = h.upstream.requests.length;
    assert.deepEqual(await h.accounts.reauthenticate(), { ok: true });
    const sent = h.upstream.requests.slice(from).map(r => `${r.method} ${r.path}`);
    assert.deepEqual(sent, ['POST /api/media/v1/auth/token'], 'one silent mint, nothing before it');
    assert.notEqual(h.accounts.context().accessToken, before, 'a new token');
    assert.equal((await h.call('/api/media/v1/me')).status, 200);
    // A PIN set on her since (the server's 403 pin_required): the PIN pad, through auth-required.
    h.upstream.setPin(1, '4321');
    h.upstream.accessTokens.clear();
    assert.deepEqual(await h.accounts.reauthenticate(), { ok: false });
    assert.equal(h.events.filter(e => e.type === 'auth-required').length, 1, 'auth-required: the PIN pad');
    assert.equal(h.accounts.getState().profiles.find(p => p.displayName === 'Alice').hasPin, true, 'her PIN learnt');
    // A profile with a cached PIN (her PIN in again, the shell knows it), the PIN still wanted by the server: the mint is asked
    // (the renderer holds her PIN-less) and refused — auth-required again, her PIN learnt again; never a token.
    const alice = h.accounts.getState().profiles.find(p => p.displayName === 'Alice');
    await h.accounts.activate(alice.key, '4321');
    assert.equal(h.accounts.getState().profiles.find(p => p.key === alice.key).hasPin, true, 'a cached PIN');
    h.upstream.accessTokens.clear();
    const cachedFrom = h.upstream.requests.length;
    assert.deepEqual(await h.accounts.reauthenticate(), { ok: false });
    assert.deepEqual(h.upstream.requests.slice(cachedFrom).map(r => `${r.method} ${r.path} ${r.status ?? ''}`.trim()).filter(r => r.includes('auth/token')).length, 1, 'one mint asked, refused');
    assert.equal(h.events.filter(e => e.type === 'auth-required').length, 2, 'auth-required: the PIN pad');
    assert.equal(h.accounts.getState().profiles.find(p => p.key === alice.key).hasPin, true, 'the 403 sets the cached PIN back');
  } finally { await h.close(); }
  // The active profile gone from this shell's list (a new sign-in of its household that no longer lists it — the kid taken
  // out of the household) while its access is still in place: reauthenticate asks nothing and says auth-required — never `ok`
  // with the dead token it still holds. (A 401 of the active sign-in ends its access with it, so a refresh token gone under a
  // live access is not reached that way; this is the path that still turns on reauthenticate's `after401`.)
  const g = await createHarness();
  try {
    await g.accounts.connect(g.upstream.url);
    await g.accounts.signIn({ username: 'family', password: 'family-password', remember: false });
    const kid = g.accounts.getState().profiles.find(p => p.displayName === 'Kid');
    await g.accounts.activate(kid.key, '1234');
    g.upstream.setPin(10, '4321'); // the family's own profile has a PIN: its sign-in mints no token (the kid's access stays)
    scriptRoute(g, (req, url) => url.pathname === '/api/media/v1/profiles', (req, res) => {
      res.writeHead(200, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ items: [{ id: 10, username: 'family', displayName: 'Parent', hasPin: true, restricted: false, avatar: { color: '#3366aa', initials: 'P' } }] }));
    });
    await g.accounts.signIn({ username: 'family', password: 'family-password', remember: false });
    assert.equal(g.accounts.getState().profiles.some(p => p.displayName === 'Kid'), false, 'the kid no longer listed');
    assert.equal(g.accounts.getState().activeProfileKey, kid.key, 'its access still in place');
    g.upstream.accessTokens.clear();
    const from = g.upstream.requests.length;
    const before = g.events.filter(e => e.type === 'auth-required').length;
    assert.deepEqual(await g.accounts.reauthenticate(), { ok: false }, 'no token in place');
    assert.deepEqual(g.upstream.requests.slice(from).map(r => `${r.method} ${r.path}`), [], 'nothing asked');
    assert.equal(g.events.filter(e => e.type === 'auth-required').length - before, 1, 'auth-required');
  } finally { await g.close(); }
});
test('the renewal rule, when to re-read it: a renewal the rule said would be granted and the server refused (403) reads GET /server again at once — an admin\'s change made since (here: a 20 s playing window) is followed from then on', async () => {
  const clocks = deviceClocks();
  const h = await ruledHarness(clocks, 300_000);
  try {
    await pinProfilePlaying(h);
    await clocks.pass(30_000);
    h.upstream.options.playingWindowMs = 20_000; // the admin narrows the window; the shell still has 10 minutes
    const from = h.upstream.requests.length;
    await clocks.pass(212_000); // due at 240 s: the shell asks (its window), the server refuses (its window)
    assert.equal(h.upstream.counters.renewalsRefused, 1, 'refused: no advancing report in the server\'s 20 s');
    await h.quiet();
    const reads = h.upstream.requests.slice(from).filter(r => r.method === 'GET' && r.path === '/api/media/v1/server');
    assert.equal(reads.length, 1, 'the rule read again after the refusal');
    assert.ok(Math.abs(h.accounts.renewalRule().playingWindowMinutes - 1 / 3) < 1e-9, 'its new window followed');
  } finally { await h.close(); }
});

test('the renewal rule\'s `minimumExtensionSeconds` as the least gain: with 100 s renewals and a 30 s least gain, each renewal adds 40 s — the server\'s chain goes on, so the shell renews on (a built-in 60 s gain would take the first for the chain\'s last: the PIN pad while playing)', async () => {
  const clocks = deviceClocks();
  const h = await ruledHarness(clocks, 100_000, { renewTtlMs: 100_000, minRenewGainMs: 30_000 });
  try {
    await pinProfilePlaying(h);
    for (let at = 0; at < 300; at += 10) { await report(h, 'playing', 12 + at); await clocks.pass(10_000); }
    assert.ok(h.upstream.counters.renewals >= 5, `renewed on (${h.upstream.counters.renewals})`);
    assert.equal(h.upstream.counters.renewalsRefused, 0);
    assert.equal((await h.call('/api/media/v1/me')).status, 200, 'still valid after 300 s of a 100 s token');
    assert.equal(h.events.filter(e => e.type === 'auth-required').length, 0, 'no PIN pad');
  } finally { await h.close(); }
});

test('a `session.ended` on the event stream saying `tokenRevoked: true, pinRequired: true` tells the shell the profile has a PIN now — a request that then meets the dead token\'s 401 asks for the PIN at once (auth-required), with no silent POST /auth/token bound to be refused first; `pinRequired: false` changes nothing', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    let stream = null;
    h.upstream.options.override = (req, res, url) => {
      if (url.pathname !== '/api/media/v1/events') return false;
      res.writeHead(200, { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-store' });
      stream = res;
      res.write(': ping\n\n');
      return true;
    };
    const events = await h.call('/api/media/v1/events');
    const reader = events.body.getReader();
    const drain = (async () => { for (;;) { const { done } = await reader.read(); if (done) return; } })().catch(() => {});
    await until(() => stream, 'the event stream open');
    stream.write('event: session.ended\ndata: {"sessionId":"ps_notthisone0001","reason":"access","tokenRevoked":true,"pinRequired":false}\n\n');
    await sleep(50);
    assert.equal(h.accounts.getState().profiles.find(p => p.displayName === 'Alice').hasPin, false, 'pinRequired false: no PIN');
    h.upstream.setPin(1, '4321');
    h.upstream.accessTokens.clear(); // the server's own order: the end, then the tokens
    stream.write('event: session.ended\ndata: {"sessionId":"ps_alicesession01","reason":"access","tokenRevoked":true,"pinRequired":true}\n\n');
    const learnt = await until(() => h.accounts.getState().profiles.find(p => p.displayName === 'Alice').hasPin, 'the PIN learnt off the stream').then(() => true, () => false);
    assert.ok(learnt, 'the PIN learnt off the stream');
    const from = h.upstream.requests.length;
    assert.equal((await h.call('/api/media/v1/me')).status, 401);
    assert.deepEqual(h.upstream.requests.slice(from).map(r => `${r.method} ${r.path}`), ['GET /api/media/v1/me'], 'no silent refresh after the 401');
    assert.equal(h.events.filter(e => e.type === 'auth-required').length, 1, 'auth-required: the PIN pad');
    stream.end();
    await drain;
  } finally { await h.close(); }
});

// ---- What the shell learns as an end of access passes the proxy (`pinRequired`, `signedOut`), and the renewal's remaining edge cases ----

/** An event stream through the proxy whose bytes the case writes (`write`); `end()` ends it. */
async function scriptedEvents(h) {
  let stream = null;
  scriptRoute(h, (req, url) => url.pathname === '/api/media/v1/events', (req, res) => {
    res.writeHead(200, { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-store' });
    stream = res;
    res.write(': ping\n\n');
  });
  const events = await h.call('/api/media/v1/events');
  const reader = events.body.getReader();
  const drained = (async () => { for (;;) { const { done } = await reader.read(); if (done) return; } })().catch(() => {});
  await until(() => stream, 'the event stream open');
  return { write: (name, data) => stream.write(`event: ${name}\ndata: ${JSON.stringify(data)}\n\n`), end: async () => { stream.end(); await drained; } };
}

/** A playback session the renderer creates through the proxy (so the proxy knows it as this device's). */
async function createSession(h, sessionId, { userId = 1, endsInMs = null, now = Date.now } = {}) {
  scriptRoute(h, (req, url) => url.pathname === '/api/media/v1/playback/sessions' && req.method === 'POST', (req, res) => {
    // Bound to the creating device (its bearer's refresh token), as the server's create binds it.
    h.upstream.playback.opened(sessionId, { userId, device: h.upstream.deviceOf(req), startPosition: 0, ...(endsInMs !== null ? { endsAt: now() + endsInMs } : {}) });
    res.writeHead(200, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify({ sessionId, heartbeatSeconds: 10, startPositionSeconds: 0, ...(endsInMs !== null ? { durationSeconds: endsInMs / 1000, serverTime: new Date(now()).toISOString() } : {}) }));
  });
  const created = await h.call('/api/media/v1/playback/sessions', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"itemId":1}' });
  assert.equal(created.status, 200);
}

const tokenAsks = (h, from) => h.upstream.requests.slice(from).filter(r => r.path === '/api/media/v1/auth/token').length;
const authRequired = h => h.events.filter(e => e.type === 'auth-required');

test('`signedOut: "device"` read off the event stream: the end of THIS device\'s session forgets the device\'s sign-in and ends the access at once — auth-required says `signedOut: "device"` (sign-in, never a PIN pad), and the next request asks nothing upstream (no silent POST /auth/token bound to meet a 401); the same member on ANOTHER device\'s session end (a session this proxy never made) says nothing of this device', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    await createSession(h, 'ps_alicesession01');
    const events = await scriptedEvents(h);
    const alice = () => h.accounts.getState().profiles.find(p => p.displayName === 'Alice');
    // Another device's session of hers (her password changed there: that device signed out — not this one).
    events.write('session.ended', { sessionId: 'ps_otherdevice0001', reason: 'revoked', tokenRevoked: true, signedOut: 'device' });
    await sleep(50);
    assert.equal(h.accounts.getState().activeProfileKey, alice().key, 'another device\'s end: still active');
    assert.equal(alice().remembered, true, 'still signed in');
    assert.equal(authRequired(h).length, 0);
    // This device's own session.
    h.upstream.revokeAll();
    h.upstream.accessTokens.clear();
    events.write('session.ended', { sessionId: 'ps_alicesession01', reason: 'revoked', tokenRevoked: true, signedOut: 'device' });
    await until(() => authRequired(h).length === 1, 'auth-required');
    assert.deepEqual(authRequired(h)[0], { type: 'auth-required', profileKey: alice().key, signedOut: 'device' });
    assert.equal(alice().remembered, false, 'the device\'s sign-in forgotten (its refresh token is revoked)');
    assert.equal(h.accounts.getState().activeProfileKey, null, 'the access ended');
    const from = h.upstream.requests.length;
    assert.equal((await h.call('/api/media/v1/me')).status, 401);
    assert.equal(tokenAsks(h, from), 0, 'no silent refresh, nothing upstream');
    assert.deepEqual(h.upstream.requests.slice(from), [], 'nothing at all upstream');
    await events.end();
  } finally { await h.close(); }
});

test('a session\'s 410 is read as it passes, before the renderer has it — `pinRequired: true` makes a PIN-less profile a PIN profile at once (the dead token\'s next 401 asks for the PIN: no silent POST /auth/token refused beside the pad); `pinRequired: false` clears a cached PIN (the next 401 mints silently: no PIN pad); `signedOut: "profile"` ends the access and says so (the picker), the device staying signed in; a 410 of a token the shell has since replaced says nothing', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    const alice = () => h.accounts.getState().profiles.find(p => p.displayName === 'Alice');
    const gone = (body) => scriptRoute(h, (req, url) => url.pathname === '/api/media/v1/playback/sessions/ps_alicesession01/progress', (req, res) => {
      res.writeHead(410, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ error: 'session_expired', message: 'This playback session has ended. Start playback again.', ...body }));
    });
    const progress = () => h.call('/api/media/v1/playback/sessions/ps_alicesession01/progress', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"positionSeconds":20,"state":"playing"}' });
    // pinRequired: true first (a held report's 410, the stream not heard yet).
    gone({ reason: 'access', tokenRevoked: true, pinRequired: true });
    h.upstream.setPin(1, '4321');
    h.upstream.accessTokens.clear();
    const answer = await progress();
    assert.equal(answer.status, 410);
    assert.equal((await answer.json()).pinRequired, true, 'the envelope passed on as it came');
    assert.equal(alice().hasPin, true, 'the PIN learnt from the 410');
    let from = h.upstream.requests.length;
    assert.equal((await h.call('/api/media/v1/me')).status, 401);
    assert.equal(tokenAsks(h, from), 0, 'no silent POST /auth/token beside the pad');
    assert.equal(authRequired(h).length, 1, 'auth-required: the PIN pad');
    // pinRequired: false (the PIN removed): a cached PIN cleared — the next 401 mints silently.
    await h.accounts.activate(alice().key, '4321');
    gone({ reason: 'access', tokenRevoked: true, pinRequired: false });
    h.upstream.setPin(1, null);
    h.upstream.accessTokens.clear();
    await (await progress()).arrayBuffer();
    assert.equal(alice().hasPin, false, 'no PIN now');
    from = h.upstream.requests.length;
    assert.equal((await h.call('/api/media/v1/me')).status, 200, 'minted silently, the request retried');
    assert.equal(tokenAsks(h, from), 1);
    assert.equal(authRequired(h).length, 1, 'no PIN pad');
    // signedOut: "profile" (her profile disabled while it played on this household device: the device stays signed in).
    gone({ reason: 'access', tokenRevoked: true, signedOut: 'profile' });
    await (await progress()).arrayBuffer();
    await until(() => authRequired(h).length === 2, 'auth-required');
    assert.equal(authRequired(h)[1].signedOut, 'profile');
    assert.equal(h.accounts.getState().activeProfileKey, null, 'the access ended');
    assert.equal(alice().remembered, true, 'the device stays signed in');
    // A 410 answered after the profile was activated again (a new generation of access) says nothing of the new token — the
    // change of access aborts every request of the old one (deactivate → proxy.abortAll), and noteAccessEnd itself takes no
    // context of an older generation (pinned directly below).
    await h.accounts.activate(alice().key);
    let answerHeld;
    const asked = new Promise(resolve => {
      scriptRoute(h, (req, url) => url.pathname === '/api/media/v1/playback/sessions/ps_alicesession01/progress', (req, res) => { answerHeld = () => { res.writeHead(410, { 'Content-Type': 'application/json' }); res.end(JSON.stringify({ error: 'session_expired', reason: 'revoked', tokenRevoked: true, signedOut: 'device' })); }; resolve(); });
    });
    const held = progress();
    await asked;
    await h.accounts.signOut(alice().key).catch(() => {});
    await h.signInAlice();
    await h.accounts.activate(alice().key).catch(() => {});
    const now = h.accounts.getState();
    answerHeld();
    await (await held).arrayBuffer().catch(() => {});
    await sleep(30);
    assert.equal(h.accounts.getState().activeProfileKey, now.activeProfileKey, 'the new access untouched');
    assert.equal(alice().remembered, true, 'the new sign-in untouched');
    const current = h.accounts.context();
    h.accounts.noteAccessEnd({ ...current, generation: current.generation - 1 }, { tokenRevoked: true, signedOut: 'device' }, { own: true });
    h.accounts.noteAccessEnd({ ...current, profileKey: 'p' + '0'.repeat(32) }, { tokenRevoked: true, signedOut: 'device' }, { own: true });
    assert.equal(h.accounts.getState().activeProfileKey, now.activeProfileKey, 'an older generation\'s (or another profile\'s) end: nothing');
    assert.equal(alice().remembered, true);
    h.accounts.noteAccessEnd(current, { tokenRevoked: true, signedOut: 'device' }, { own: true });
    assert.equal(h.accounts.getState().activeProfileKey, null, 'the current one\'s: taken');
  } finally { await h.close(); }
});

test('the admin removes the PIN of the active PIN profile (`pinRequired: false`): reauthenticate mints silently — one POST /auth/token, no auth-required (no PIN pad for a profile without a PIN, which any digits unlocked)', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    h.upstream.setPin(1, '4321');
    const key = h.accounts.getState().profiles.find(p => p.displayName === 'Alice').key;
    await h.accounts.activate(key, '4321');
    assert.equal(h.accounts.getState().profiles.find(p => p.key === key).hasPin, true, 'precondition: hasPin cached');
    h.upstream.setPin(1, null);
    h.upstream.accessTokens.clear();
    const from = h.upstream.requests.length;
    const before = authRequired(h).length;
    assert.deepEqual(await h.accounts.reauthenticate(), { ok: true }, 'a silent mint (`pinRequired: false`)');
    assert.deepEqual(h.upstream.requests.slice(from).map(r => `${r.method} ${r.path}`), ['POST /api/media/v1/auth/token']);
    assert.equal(authRequired(h).length - before, 0, 'no auth-required');
    assert.equal(h.accounts.getState().profiles.find(p => p.key === key).hasPin, false);
  } finally { await h.close(); }
});

test('a renewal refusal the RULE predicted is lifted when the rule changes (the admin raises the horizon: asked again and granted) or when what plays changes (capToRuntime: a new, longer title) — the server\'s own refusals stay as they were', async () => {
  {
    const clocks = deviceClocks();
    const h = await ruledHarness(clocks, 150_000, { renewTtlMs: 180_000, pinHorizonMs: 100_000 });
    try {
      await pinProfilePlaying(h);
      for (let at = 0; at < 100; at += 20) { await report(h, 'playing', 12 + at); await clocks.pass(20_000); }
      assert.equal(renewals(h), 0, 'past the horizon: predicted, not asked');
      h.upstream.options.pinHorizonMs = 24 * 3600_000; // the admin raises it
      assert.equal((await h.call('/api/media/v1/server')).status, 200); // the renderer's next GET /server
      for (let at = 100; at < 140; at += 10) { await report(h, 'playing', 12 + at); await clocks.pass(10_000); }
      assert.deepEqual([h.upstream.counters.renewals, h.upstream.counters.renewalsRefused], [1, 0], 'asked again and granted');
    } finally { await h.close(); }
  }
  {
    const clocks = deviceClocks();
    const h = await ruledHarness(clocks, 150_000, { capToRuntime: true, runtimeSlackMs: 0 });
    try {
      await h.accounts.connect(h.upstream.url);
      await h.accounts.signIn({ username: 'family', password: 'family-password', remember: false });
      const kid = h.accounts.getState().profiles.find(p => p.displayName === 'Kid');
      await h.accounts.activate(kid.key, '1234');
      await createSession(h, 'ps_abcdefgh1234', { userId: 11, endsInMs: 30_000, now: clocks.serverNow });
      await report(h, 'playing', 1);
      await report(h, 'playing', 3);
      await clocks.pass(91_000);
      assert.equal(renewals(h), 0, 'capped at the 30 s title\'s end: predicted, not asked');
      await createSession(h, 'ps_abcdefgh5678', { userId: 11, endsInMs: 7_200_000, now: clocks.serverNow }); // a 2-hour title next
      for (const position of [1, 3, 5]) { await h.call('/api/media/v1/playback/sessions/ps_abcdefgh5678/progress', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ state: 'playing', positionSeconds: position }) }); }
      await clocks.pass(10_000);
      assert.deepEqual([h.upstream.counters.renewals, h.upstream.counters.renewalsRefused], [1, 0], 'judged again for the new title: granted');
    } finally { await h.close(); }
  }
});

test('a renewed lifetime no longer than the least extension (1 min, 60 s) leaves no grant window — nothing is ever asked (a certain 403), the PIN at the token\'s end', async () => {
  const clocks = deviceClocks();
  const h = await ruledHarness(clocks, 150_000, { renewTtlMs: 60_000, minRenewGainMs: 60_000 });
  try {
    await pinProfilePlaying(h);
    for (let at = 0; at < 150; at += 10) { await report(h, 'playing', 12 + at); await clocks.pass(10_000); }
    assert.equal(renewals(h), 0, 'never asked');
    assert.equal((await h.call('/api/media/v1/me')).status, 401, 'the token ended');
  } finally { await h.close(); }
});

test('the server\'s `advanceSeconds` decides what "advancing" is — with 2 s, reports 1 s apart are not playing (nothing asked: the server would refuse), 3 s apart are (asked and granted)', async () => {
  const clocks = deviceClocks();
  const h = await ruledHarness(clocks, 150_000, { advanceSeconds: 2 });
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: false });
    const kid = h.accounts.getState().profiles.find(p => p.displayName === 'Kid');
    await h.accounts.activate(kid.key, '1234');
    assert.equal(h.accounts.renewalRule().advanceSeconds, 2);
    await createSession(h, 'ps_abcdefgh1234', { userId: 11 });
    for (const position of [1, 2, 3, 4]) await report(h, 'playing', position); // from its start (0): 1 s steps
    assert.equal(h.proxy.playing(), false, '1 s steps: not advancing by the server\'s 2 s');
    await clocks.pass(91_000);
    assert.equal(renewals(h), 0, 'nothing asked');
    await report(h, 'playing', 7);
    await h.quiet();
    assert.equal(h.proxy.playing(), true, '3 s on: advancing');
    await clocks.pass(1_000);
    assert.deepEqual([h.upstream.counters.renewals, h.upstream.counters.renewalsRefused], [1, 0], 'asked and granted');
  } finally { await h.close(); }
});

test('a renewal the server refused (403) while the film was paused is asked again when the admin turns `requiresPlaying` off — the changed rule lifts the refusal and re-times the renewal (granted while still paused)', async () => {
  const clocks = deviceClocks();
  const h = await ruledHarness(clocks, 150_000);
  try {
    await pinProfilePlaying(h);
    let refuse = true;
    scriptRoute(h, (req, url) => url.pathname === '/api/media/v1/auth/token' && refuse, (req, res) => {
      refuse = false;
      res.writeHead(403, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ error: 'pin_required', message: 'PIN required.' }));
    });
    await clocks.pass(91_000);
    assert.equal(refuse, false, 'asked at expiresAt − 60 s and refused');
    await report(h, 'paused', 12.4);
    await h.quiet();
    const before = h.upstream.counters.renewals;
    h.upstream.options.renewWhilePlaying = false; // the admin: renew any live session
    assert.equal((await h.call('/api/media/v1/server')).status, 200);
    await clocks.pass(30_000);
    assert.equal(h.upstream.counters.renewals - before, 1, 'asked again while paused: granted');
    assert.equal((await h.call('/api/media/v1/me')).status, 200, 'past the old end: still valid');
  } finally { await h.close(); }
});

test('a renewal retry (a 429\'s wait) is not asked once the session has ended meanwhile (no live session: the token lapses as it would)', async () => {
  const clocks = deviceClocks();
  const h = await clockedHarness(clocks, 150_000);
  try {
    await pinProfilePlaying(h);
    let asked = 0;
    scriptRoute(h, (req, url) => url.pathname === '/api/media/v1/auth/token', (req, res) => {
      asked++;
      res.writeHead(429, { 'Content-Type': 'application/json', 'Retry-After': '10' });
      res.end(JSON.stringify({ error: 'too_many_attempts', message: 'Too many profile token requests from this device. Wait a moment and try again.', retryAfterSeconds: 10 }));
    });
    await clocks.pass(91_000);
    assert.equal(asked, 1, 'the renewal met a 10 s wait');
    scriptRoute(h, (req, url) => url.pathname === '/api/media/v1/playback/sessions/ps_abcdefgh1234' && req.method === 'DELETE', (req, res) => { res.writeHead(204); res.end(); });
    assert.equal((await h.call('/api/media/v1/playback/sessions/ps_abcdefgh1234', { method: 'DELETE' })).status, 204);
    assert.deepEqual(h.proxy.trackedSessions(), [], 'the session ended');
    await clocks.pass(15_000);
    assert.equal(asked, 1, 'the retry not asked: nothing plays');
  } finally { await h.close(); }
});

test('the last try before a token\'s end is per window — a window whose last try renewed the token gives the NEXT window its own last try (a second 429 past the end is asked once more, not given up)', async () => {
  const clocks = deviceClocks();
  const h = await clockedHarness(clocks, 150_000);
  h.upstream.options.renewTtlMs = 150_000;
  try {
    await pinProfilePlaying(h);
    const answers = [429, 200, 429, 200]; // each renewal ask in turn: a 120 s wait, or the fake's own answer
    let asked = 0;
    scriptRoute(h, (req, url) => url.pathname === '/api/media/v1/auth/token' && (asked++, answers.shift() === 429), (req, res) => {
      res.writeHead(429, { 'Content-Type': 'application/json', 'Retry-After': '120' });
      res.end(JSON.stringify({ error: 'too_many_attempts', message: 'Too many profile token requests from this device. Wait a moment and try again.', retryAfterSeconds: 120 }));
    });
    const before = h.upstream.counters.renewals;
    const play = async (until) => { while (clocks.passed < until) { await report(h, 'playing', 20 + clocks.passed / 1000); await clocks.pass(Math.min(10_000, until - clocks.passed)); } };
    await play(91_000);
    assert.equal(asked, 1, 'window 1: the renewal at 90 s met a wait past the token\'s end');
    await play(148_000);
    assert.deepEqual([asked, h.upstream.counters.renewals - before], [2, 1], 'window 1: renewed at its last try (147 s)');
    // Window 2: the token now ends at 297 s; due at 237 s — a 429 again, its wait past the end: asked once more at 294 s.
    await play(238_000);
    assert.equal(asked, 3, 'window 2: its renewal met a wait past the end');
    await play(296_000);
    assert.deepEqual([asked, h.upstream.counters.renewals - before], [4, 2], 'window 2: its own last try, renewed');
    assert.equal((await h.call('/api/media/v1/me')).status, 200, 'still valid past 297 s');
  } finally { await h.close(); }
});

test('the 401-first order: a request meets the dead token\'s 401 before any word of the end — the shell\'s one POST /auth/token is the discovery request and its answer routes the renderer: 403 forbidden → auth-required with `signedOut: "profile"` (the picker, the device still signed in); 401 → auth-required with the device\'s sign-in forgotten (sign-in); 403 pin_required → auth-required with the PIN learnt (the pad)', async () => {
  for (const kind of ['forbidden', 'device', 'pin']) {
    const h = await createHarness();
    try {
      // 'forbidden' is a household profile's answer: the Kid, PIN-less here, taken out of the household (an
      // excluded OWN profile — the Parent here — ends the device itself on the real server, 401; the stub says so too).
      if (kind === 'forbidden') h.upstream.setPin(11, null);
      await h.accounts.connect(h.upstream.url);
      await h.accounts.signIn({ username: 'family', password: 'family-password', remember: false });
      const parent = h.accounts.getState().profiles.find(p => p.displayName === (kind === 'forbidden' ? 'Kid' : 'Parent'));
      await h.accounts.activate(parent.key);
      if (kind === 'forbidden') h.upstream.excludeProfile(11);
      if (kind === 'device') h.upstream.revokeAll();
      if (kind === 'pin') h.upstream.setPin(10, '4321');
      h.upstream.accessTokens.clear();
      const from = h.upstream.requests.length;
      assert.equal((await h.call('/api/media/v1/me')).status, 401, kind);
      assert.equal(h.upstream.requests.slice(from).filter(r => r.path === '/api/media/v1/auth/token').length, 1, `${kind}: one discovery mint`);
      const required = authRequired(h);
      assert.equal(required.length, 1, kind);
      if (kind === 'forbidden') await until(() => !h.accounts.getState().profiles.some(p => p.key === parent.key), 'forbidden: the Kid dropped (the re-list no longer names it)');
      const after = h.accounts.getState().profiles.find(p => p.key === parent.key);
      if (kind === 'forbidden') {
        assert.equal(required[0].signedOut, 'profile', 'forbidden: the picker');
        assert.equal(h.accounts.getState().profiles.find(p => p.displayName === 'Parent')?.remembered, true, 'the device still signed in');
      } else if (kind === 'device') {
        assert.equal(required[0].signedOut, undefined);
        assert.equal(after.remembered, false, '401: the sign-in forgotten (the renderer goes to sign-in)');
      } else {
        assert.equal(required[0].signedOut, undefined);
        assert.equal(after.hasPin, true, 'pin_required: the PIN learnt (the pad)');
      }
    } finally { await h.close(); }
  }
});

test('this device\'s own event stream saying auth.revoked {device} (an older server without `signedOut` says the sign-out only there) — the shell learns it as it passes: the sign-in forgotten, the access ended, auth-required `signedOut: "device"`, nothing more upstream with the dead token; {profile} or no reason: nothing here; a PIN\'s 401 for the active sign-in ends its access too', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    const alice = () => h.accounts.getState().profiles.find(p => p.displayName === 'Alice');
    const events = await scriptedEvents(h);
    events.write('auth.revoked', { reason: 'profile' });
    events.write('auth.revoked', {});
    await sleep(50);
    assert.equal(h.accounts.getState().activeProfileKey, alice().key, '{profile} / no reason: still active');
    assert.equal(alice().remembered, true);
    h.upstream.revokeAll();
    h.upstream.accessTokens.clear();
    events.write('auth.revoked', { reason: 'device' });
    await until(() => authRequired(h).length === 1, 'auth-required');
    assert.equal(authRequired(h)[0].signedOut, 'device');
    assert.equal(alice().remembered, false, 'the sign-in forgotten');
    assert.equal(h.accounts.getState().activeProfileKey, null, 'the access ended');
    const from = h.upstream.requests.length;
    assert.equal((await h.call('/api/media/v1/home')).status, 401);
    assert.deepEqual(h.upstream.requests.slice(from), [], 'nothing upstream');
    await events.end();
  } finally { await h.close(); }
  const g = await createHarness();
  try {
    await g.accounts.connect(g.upstream.url);
    await g.accounts.signIn({ username: 'family', password: 'family-password', remember: false });
    const kid = g.accounts.getState().profiles.find(p => p.displayName === 'Kid');
    await g.accounts.activate(kid.key, '1234');
    g.upstream.revokeAll();
    await assert.rejects(g.accounts.activate(kid.key, '1234'), { code: 'needs_auth' }); // the PIN pad's mint meets the 401
    assert.equal(g.accounts.getState().activeProfileKey, null, 'the access of that sign-in ended with it');
    const from = g.upstream.requests.length;
    assert.equal((await g.call('/api/media/v1/home')).status, 401);
    assert.deepEqual(g.upstream.requests.slice(from), [], 'nothing upstream with its dead token');
  } finally { await g.close(); }
});

// ── A profile's end re-reads the device's list; one mint per end under load; the rule read again at the renewal time ──────
const profilesAsked = (h, from) => h.upstream.requests.slice(from).filter(r => r.method === 'GET' && r.path === '/api/media/v1/profiles').length;
/** The family's device signed in (Parent, and the household Kid with its PIN), the Kid active. */
async function familyKid(h) {
  await h.accounts.connect(h.upstream.url);
  await h.accounts.signIn({ username: 'family', password: 'family-password', remember: false });
  const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
  await h.accounts.activate(find('Kid').key, '1234');
  return { kid: () => find('Kid'), parent: () => find('Parent') };
}
/** A session's progress report through the proxy; `answer` scripts its 410 envelope (null: as the fake answers). */
function progressOf(h, sessionId, envelope = null) {
  const path = `/api/media/v1/playback/sessions/${sessionId}/progress`;
  if (envelope) {
    scriptRoute(h, (req, url) => url.pathname === path, (req, res) => {
      res.writeHead(410, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ error: 'session_expired', message: 'This playback session has ended. Start playback again.', ...envelope }));
    });
  }
  return () => h.call(path, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"positionSeconds":20,"state":"playing"}' });
}

test('a `signedOut: "profile"` end of this device\'s session (the household kid taken out of the household while it plays on the family\'s device) reads the device\'s profiles again — GET /profiles with its refresh token — and the profile the server no longer lists is DROPPED from this device: never left on the picker for a PIN pad no PIN can unlock; its access ended, nothing minted, the device still signed in (Parent kept)', async () => {
  const h = await createHarness();
  try {
    const { kid, parent } = await familyKid(h);
    await createSession(h, 'ps_kidsession0001', { userId: 11 });
    h.upstream.excludeProfile(11); // the server's change: its mint here answers 403 forbidden, its list no longer names it
    const progress = progressOf(h, 'ps_kidsession0001', { reason: 'access', tokenRevoked: true, signedOut: 'profile' });
    const from = h.upstream.requests.length;
    assert.equal((await progress()).status, 410);
    await until(() => !kid(), 'the Kid dropped from this device (never kept for a dead pad)');
    assert.equal(h.accounts.getState().activeProfileKey, null, 'its access ended');
    assert.equal(authRequired(h).at(-1).signedOut, 'profile', 'the renderer told: the picker');
    assert.equal(parent()?.remembered, true, 'the device still signed in, Parent kept');
    assert.equal(profilesAsked(h, from), 1, 'the list read once');
    assert.equal(tokenAsks(h, from), 0, 'nothing minted');
    assert.equal(h.accounts.lastProfileKey, null, 'not the profile the next start picks');
    // Persisted: the device's next start (the same data) does not list it either.
    await h.accounts.profilesSettled?.();
    const reread = createAccounts({ dataDir: h.dataDir, fetch: async () => { throw new Error('offline'); }, credentials: h.credentials });
    await reread.init();
    await h.accounts.connect(h.upstream.url);
    assert.deepEqual(reread.getState().profiles.map(p => p.displayName), ['Parent'], 'stored without the Kid');
  } finally { await h.close(); }
});

test('the household kid BROWSING with no session has nothing to carry `signedOut` (a server gap handled on the player\'s side) — its PIN pad\'s PIN is answered 403 forbidden: by the time activate() answers `forbidden`, the device\'s list has been read again and the Kid is gone from it and its access ended, so the pad closes onto a picker without it (never a pad that stays)', async () => {
  const h = await createHarness();
  try {
    const { kid, parent } = await familyKid(h);
    h.upstream.excludeProfile(11);
    h.upstream.accessTokens.clear(); // (its token deleted with the change: the next request's 401 brings the pad)
    const key = kid().key;
    const from = h.upstream.requests.length;
    await assert.rejects(h.accounts.activate(key, '1234'), { code: 'forbidden' });
    assert.equal(kid(), undefined, 'gone from the device as the answer is given (not still listed)');
    assert.equal(h.accounts.getState().activeProfileKey, null, 'its access ended');
    assert.equal(parent()?.remembered, true, 'the device still signed in');
    assert.equal(profilesAsked(h, from), 1);
    await assert.rejects(h.accounts.activate(key, '1234'), { code: 'not_found' }, 'choosing it again: nothing to ask the server');
  } finally { await h.close(); }
});

test('what the re-list says decides — a profile the server STILL lists stays (usable: its pad can succeed; the facts it gives are kept); no answer (503) drops the ended profile but never the sign-in\'s own; a 401 is the device\'s sign-in ended (forgotten: the picker says signed out, choosing it is sign-in); an unknown `signedOut` value is "device" (sign-in)', async () => {
  // Still listed (nothing changed on the server: re-enabled since, or the end raced a change back).
  {
    const h = await createHarness();
    try {
      const { kid } = await familyKid(h);
      await createSession(h, 'ps_kidsession0002', { userId: 11 });
      const progress = progressOf(h, 'ps_kidsession0002', { reason: 'access', tokenRevoked: true, signedOut: 'profile' });
      const from = h.upstream.requests.length;
      await (await progress()).arrayBuffer();
      await until(() => profilesAsked(h, from) === 1, 'the list read');
      await h.accounts.profilesSettled?.();
      assert.equal(kid()?.hasPin, true, 'still listed: kept, with its PIN');
      assert.equal(kid()?.remembered, true);
      assert.equal(h.accounts.getState().activeProfileKey, null, 'its access ended all the same (the token is dead)');
    } finally { await h.close(); }
  }
  // No answer: the ended profile dropped — the sign-in's own profile never.
  {
    const h = await createHarness();
    try {
      const { kid, parent } = await familyKid(h);
      scriptRoute(h, (req, url) => url.pathname === '/api/media/v1/profiles', (req, res) => { res.writeHead(503, { 'Content-Type': 'application/json' }); res.end('{"error":"capacity","message":"busy"}'); });
      const kidCtx = h.accounts.context();
      h.accounts.noteAccessEnd(kidCtx, { tokenRevoked: true, signedOut: 'profile' }, { own: true });
      await h.accounts.profilesSettled?.();
      await until(() => !kid(), 'the ended Kid dropped (no list to say otherwise)');
      await h.accounts.activate(parent().key);
      h.accounts.noteAccessEnd(h.accounts.context(), { tokenRevoked: true, signedOut: 'profile' }, { own: true });
      await h.accounts.profilesSettled?.();
      await sleep(50);
      assert.equal(parent()?.remembered, true, 'the sign-in\'s own profile kept on a failed read');
    } finally { await h.close(); }
  }
  // 401: the device's sign-in ended.
  {
    const h = await createHarness();
    try {
      const { kid } = await familyKid(h);
      h.upstream.revokeAll();
      h.accounts.noteAccessEnd(h.accounts.context(), { tokenRevoked: true, signedOut: 'profile' }, { own: true });
      await until(() => kid()?.remembered === false, 'the sign-in forgotten');
    } finally { await h.close(); }
  }
  // An unknown value (a later server's) is "device": the sign-in forgotten, auth-required says "device".
  {
    const h = await createHarness();
    try {
      const { kid } = await familyKid(h);
      h.accounts.noteAccessEnd(h.accounts.context(), { tokenRevoked: true, signedOut: 'household-left' }, { own: true });
      assert.equal(authRequired(h).at(-1).signedOut, 'device');
      assert.equal(h.accounts.getState().activeProfileKey, null);
      await until(() => kid()?.remembered === false, 'the sign-in forgotten (sign-in, the destination that always works)');
      assert.equal(profilesAsked(h, 0), 1, 'only the sign-in\'s own listing, no re-list for a device end');
    } finally { await h.close(); }
  }
});

test('no double silent re-authentication under load: an end found once is minted for ONCE, whichever word comes later — (a) two reports of one ended session in flight with the dead token: the first 410 (`pinRequired: false`) re-authenticated for, the second 410 after that mint asks again: nothing more minted; (b) the 401-first order seen under load (a request meets the dead token\'s 401: the shell mints and retries; the session\'s end word arrives after that and the renderer asks): nothing more minted; (c) an end 8 s later is its own: minted for again; never a second POST /auth/token in (a) and (b)', async () => {
  let mono = 0;
  const h = await createHarness({ accountsOptions: { monotonic: () => mono } });
  try {
    await h.signInAlice();
    await createSession(h, 'ps_alicesession01');
    const held = [];
    scriptRoute(h, (req, url) => url.pathname === '/api/media/v1/playback/sessions/ps_alicesession01/progress', (req, res) => {
      held.push(() => {
        res.writeHead(410, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ error: 'session_expired', message: 'This playback session has ended. Start playback again.', reason: 'access', tokenRevoked: true, pinRequired: false }));
      });
    });
    const progress = progressOf(h, 'ps_alicesession01');
    const first = progress();
    const second = progress(); // (the reporter's and the probe's — both sent with the token the end took)
    await until(() => held.length === 2, 'both reports held');
    h.upstream.accessTokens.clear(); // the end deleted the profile's tokens
    const from = h.upstream.requests.length;
    held[0]();
    assert.equal((await first).status, 410);
    assert.equal((await h.accounts.reauthenticate()).ok, true, '(a) the end re-authenticated for');
    assert.equal(tokenAsks(h, from), 1);
    mono += 1500; // the second report's 410 a moment after the mint (the injected delay)
    held[1]();
    assert.equal((await second).status, 410);
    assert.equal((await h.accounts.reauthenticate()).ok, true, '(a) the second word of the same end: handled');
    assert.equal(tokenAsks(h, from), 1, '(a) ONE silent mint for one end (never 2)');
    assert.equal((await h.call('/api/media/v1/me')).status, 200, 'the token in use works');
    // (b) A new end found by its own session's request meeting the dead token's 401 first: the shell mints and retries; the end's
    // word arrives after that (its event) and the renderer asks — the order seen under load.
    mono += 9000;
    await createSession(h, 'ps_alicesession02');
    h.upstream.accessTokens.clear();
    await (await progressOf(h, 'ps_alicesession02')()).arrayBuffer();
    assert.equal(tokenAsks(h, from), 2, '(b) the 401: minted and retried');
    mono += 2000;
    const word = (id) => h.accounts.noteAccessEnd(h.accounts.context(), { tokenRevoked: true, pinRequired: false }, { own: true, stream: true, sessionId: id });
    word('ps_alicesession02');
    assert.equal((await h.accounts.reauthenticate()).ok, true, '(b) the end word behind the 401: handled');
    assert.equal(tokenAsks(h, from), 2, '(b) nothing more minted (never 3)');
    // (b2) A 401 of no session's request first (a page's), then the end's word moments later: covered too.
    mono += 9000;
    h.upstream.accessTokens.clear();
    assert.equal((await h.call('/api/media/v1/me')).status, 200, '(b2) the 401: minted and retried');
    assert.equal(tokenAsks(h, from), 3);
    mono += 1000;
    word('ps_alicesession03');
    assert.equal((await h.accounts.reauthenticate()).ok, true);
    assert.equal(tokenAsks(h, from), 3, '(b2) nothing more minted');
    // (c) Another end, past the window: its own mint.
    mono += 9000;
    h.upstream.accessTokens.clear();
    word('ps_alicesession04');
    assert.equal((await h.accounts.reauthenticate()).ok, true);
    assert.equal(tokenAsks(h, from), 4, '(c) a later end: one more mint');
    assert.equal((await h.call('/api/media/v1/me')).status, 200);
  } finally { await h.close(); }
});

test('the admin turns `requiresPlaying` off while the film is PAUSED and nothing was asked yet — at the renewal time the shell reads the rule again ONCE (GET /server; no event says so), learns it and renews while still paused (no PIN pad at the token\'s end); the same rule read again changes nothing (the pad at the end, as the owner\'s default rule wants) and is not read twice for one token', async () => {
  for (const turnedOff of [true, false]) {
    const clocks = deviceClocks();
    const h = await ruledHarness(clocks, 150_000);
    try {
      await pinProfilePlaying(h);
      await report(h, 'paused', 12.4); // paused well before the renewal time: under the ON rule nothing is asked
      await h.quiet();
      const from = h.upstream.requests.length;
      const before = h.upstream.counters.renewals;
      if (turnedOff) h.upstream.options.renewWhilePlaying = false; // the admin's save
      await clocks.pass(91_000); // expiresAt − 60 s
      await h.quiet();
      await clocks.pass(31_000);
      await h.quiet();
      const reads = h.upstream.requests.slice(from).filter(r => r.method === 'GET' && r.path === '/api/media/v1/server').length;
      assert.equal(reads, 1, `${turnedOff ? 'OFF' : 'unchanged'}: the rule read once at the renewal time`);
      assert.equal(h.upstream.counters.renewals - before, turnedOff ? 1 : 0, turnedOff ? 'renewed while paused' : 'nothing asked: the PIN at the end');
      if (turnedOff) assert.equal(h.accounts.renewalRule().requiresPlaying, false);
      await clocks.pass(20_000);
      await h.quiet();
      assert.equal(h.upstream.requests.slice(from).filter(r => r.method === 'GET' && r.path === '/api/media/v1/server').length, 1, 'not read twice for one token');
    } finally { await h.close(); }
  }
});

test('a 410 of ANY of the session\'s routes is read as it passes — a segment\'s, a playlist\'s, the PATCH\'s — not the progress report\'s alone: `pinRequired: true` on a playlist\'s 410 and on a PATCH\'s 410 teaches the shell the PIN at once', async () => {
  for (const [label, path, init] of [
    ['a playlist', '/api/media/v1/playback/sessions/ps_alicesession01/master.m3u8', {}],
    ['the PATCH', '/api/media/v1/playback/sessions/ps_alicesession01', { method: 'PATCH', headers: { 'Content-Type': 'application/json' }, body: '{"audioStreamIndex":1}' }],
  ]) {
    const h = await createHarness();
    try {
      await h.signInAlice();
      const alice = () => h.accounts.getState().profiles.find(p => p.displayName === 'Alice');
      scriptRoute(h, (req, url) => url.pathname === path, (req, res) => {
        res.writeHead(410, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ error: 'session_expired', message: 'This playback session has ended. Start playback again.', reason: 'access', tokenRevoked: true, pinRequired: true }));
      });
      const answer = await h.call(path, init);
      assert.equal(answer.status, 410, label);
      await answer.arrayBuffer();
      assert.equal(alice().hasPin, true, `${label}: the PIN learnt from its 410`);
    } finally { await h.close(); }
  }
});

test('reauthenticate answers ok only for the access it was asked for: another profile activated while its mint was out — the mint\'s answer speaks for an access that ended: not ok (the renderer must not take it for renewed)', async () => {
  const h = await createHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: false });
    const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
    await h.accounts.activate(find('Parent').key);
    let release;
    const held = new Promise(resolve => { release = resolve; });
    let asked = false;
    scriptRoute(h, (req, url) => url.pathname === '/api/media/v1/auth/token' && !asked, (req, res) => {
      asked = true;
      held.then(() => {
        res.writeHead(200, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ accessToken: 'at_' + 'b'.repeat(40), expiresAt: new Date(Date.now() + 3600_000).toISOString(), user: { id: 10, username: 'family', displayName: 'Parent', hasPin: false, restricted: false, avatar: { color: '#5b8dd9', initials: 'P' } } }));
      });
    });
    const renewing = h.accounts.reauthenticate();
    await until(() => asked, 'the mint out');
    await h.accounts.activate(find('Kid').key, '1234'); // a switch meanwhile
    release();
    const answer = await renewing;
    assert.equal(answer.ok, false, 'the old access\'s mint is not the new access renewed');
    assert.equal(h.accounts.getState().activeProfileKey, find('Kid').key, 'the Kid stays active');
  } finally { await h.close(); }
});

test('the last try is the LAST: a last try that fails while the device\'s clock was set back 1.5 s (its estimate of the server\'s time moved earlier as the answer came) gives renewal up — the room that leaves before the end is never taken for a second "last" try', async () => {
  const clocks = deviceClocks();
  const h = await clockedHarness(clocks, 150_000);
  try {
    await pinProfilePlaying(h);
    let asked = 0;
    scriptRoute(h, (req, url) => url.pathname === '/api/media/v1/auth/token', (req, res) => {
      asked += 1;
      if (asked === 2) clocks.jump(-1500); // the device's clock set back while the last try is out
      res.writeHead(429, { 'Content-Type': 'application/json', 'Retry-After': '120' });
      res.end(JSON.stringify({ error: 'too_many_attempts', message: 'Too many profile token requests from this device. Wait a moment and try again.', retryAfterSeconds: 120 }));
    });
    await clocks.pass(91_000);
    assert.equal(asked, 1, 'the renewal met a wait past the token\'s end');
    await clocks.pass(57_000);
    assert.equal(asked, 2, 'the last try, just before the end');
    await clocks.pass(10_000);
    assert.equal(asked, 2, 'given up: no further "last" try');
  } finally { await h.close(); }
});

test('a renewal the RULE predicts refused (here: the chain\'s horizon) reads the rule again once at that time — an admin who raised the limit since (no event says so) is learnt there, and the renewal is asked and granted before the token ends; with no playback session at all (browsing) nothing is read (the PIN at the token\'s end, as before)', async () => {
  {
    const clocks = deviceClocks();
    const h = await ruledHarness(clocks, 150_000, { renewTtlMs: 180_000, pinHorizonMs: 100_000 });
    try {
      await pinProfilePlaying(h);
      h.upstream.options.pinHorizonMs = 24 * 3600_000; // the admin raises it; the renderer asks nothing meanwhile
      const from = h.upstream.requests.length;
      for (let at = 0; at < 140; at += 10) { await report(h, 'playing', 12 + at); await clocks.pass(10_000); }
      const reads = h.upstream.requests.slice(from).filter(r => r.method === 'GET' && r.path === '/api/media/v1/server').length;
      assert.equal(reads, 1, 'the rule read once at the predicted refusal');
      assert.deepEqual([h.upstream.counters.renewals, h.upstream.counters.renewalsRefused], [1, 0], 'the raised horizon learnt: asked and granted');
    } finally { await h.close(); }
  }
  {
    const clocks = deviceClocks();
    const h = await ruledHarness(clocks, 150_000);
    try {
      await pinProfilePlaying(h, { live: false }); // the kid browses: no playback session
      const from = h.upstream.requests.length;
      await clocks.pass(91_000);
      await clocks.pass(31_000);
      assert.equal(h.upstream.requests.slice(from).filter(r => r.method === 'GET' && r.path === '/api/media/v1/server').length, 0, 'browsing: nothing read');
      assert.equal(renewals(h), 0);
    } finally { await h.close(); }
  }
});

test('a mint answered 403 forbidden while the server still lists the profile (an admin\'s change racing the list) — the profile stays on the device (listed: its PIN can work once the server allows it again), but the access that answer refused ends at once: no profile is left active on a token the server just refused', async () => {
  const h = await createHarness();
  try {
    const { kid } = await familyKid(h);
    let refused = false;
    scriptRoute(h, (req, url) => url.pathname === '/api/media/v1/auth/token' && !refused, (req, res) => {
      refused = true;
      res.writeHead(403, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ error: 'forbidden', message: 'This device cannot use that profile.' }));
    });
    await assert.rejects(h.accounts.activate(kid().key, '1234'), { code: 'forbidden' });
    assert.equal(kid()?.remembered, true, 'still listed: kept');
    assert.equal(h.accounts.getState().activeProfileKey, null, 'the refused access ended (not left active)');
  } finally { await h.close(); }
});

// ── One silent mint per end (the cover window), the rule read once per token, the re-list's bound, a sign-in's last profile ──
/** Holds the next POST /auth/token (a mint out on a slow server) until release(); then the fake answers it as usual. */
function holdNextMint(h) {
  let release;
  const held = new Promise(resolve => { release = resolve; });
  let armed = true;
  const live = h.upstream.options.override;
  h.upstream.options.override = (req, res, url) => {
    if (armed && url.pathname === '/api/media/v1/auth/token' && req.method === 'POST') { armed = false; return held.then(() => false); }
    return live ? live(req, res, url) : false;
  };
  return { release: () => release() };
}
/** Counts the proxy's 401 hand-overs that name a session (a session's request meeting the dead token). */
function countSessionUnauthorized(h) {
  const seen = [];
  const real = h.accounts.handleUnauthorized;
  h.accounts.handleUnauthorized = (ctx, options = {}) => {
    if (typeof options?.sessionId === 'string') seen.push(options.sessionId);
    return real(ctx, options);
  };
  return seen;
}
/** A session's end word as the proxy reads it off the event stream (session.ended, `pinRequired: false`). */
const endWord = (h, sessionId) => h.accounts.noteAccessEnd(h.accounts.context(), { tokenRevoked: true, pinRequired: false }, { own: true, stream: true, sessionId });
const mePath = '/api/media/v1/me';
const progressPath = id => `/api/media/v1/playback/sessions/${id}/progress`;

test('one silent mint per end in EVERY order of a page request\'s 401, a session request\'s 401 and its session.ended — page-then-session (the page\'s mint out and held, the session\'s 401 joining it, then the word: never two mints), session-then-page, page-done-then-word and word-first each mint ONCE; the token in place works, and a dead token the shell heard nothing of still mints on its next request (the cover window never strands the user on a dead token)', async () => {
  const orders = ['page-then-session', 'session-then-page', 'page-done-then-word', 'word-first'];
  for (const order of orders) {
    let mono = 0;
    const h = await createHarness({ accountsOptions: { monotonic: () => mono } });
    try {
      await h.signInAlice();
      const sid = 'ps_order000000001';
      await createSession(h, sid);
      const joined = countSessionUnauthorized(h);
      const from = h.upstream.requests.length;
      if (order === 'page-then-session' || order === 'session-then-page') {
        const hold = holdNextMint(h);
        h.upstream.accessTokens.clear(); // the end deleted the profile's tokens
        const firstCall = order === 'page-then-session' ? () => h.call(mePath) : () => progressOf(h, sid)();
        const secondCall = order === 'page-then-session' ? () => progressOf(h, sid)() : () => h.call(mePath);
        const first = firstCall();
        await until(() => tokenAsks(h, from) === 1, `${order}: the first 401's mint out (held)`);
        const second = secondCall();
        const secondPath = order === 'page-then-session' ? progressPath(sid) : mePath;
        await until(() => h.upstream.requests.slice(from).some(r => r.path === secondPath && r.done), `${order}: the second request met the 401`);
        await until(() => joined.length === 1, `${order}: the session\'s 401 handed to the shell while the mint is out`);
        await sleep(20);
        hold.release();
        await (await first).arrayBuffer();
        await (await second).arrayBuffer();
        assert.equal(tokenAsks(h, from), 1, `${order}: the joined 401s share one mint`);
        mono += 1500;
        endWord(h, sid); // its session.ended, behind the mint
        assert.equal((await h.accounts.reauthenticate()).ok, true, `${order}: the renderer\'s ask answered`);
      } else if (order === 'page-done-then-word') {
        h.upstream.accessTokens.clear();
        assert.equal((await h.call(mePath)).status, 200, `${order}: the page\'s 401 minted and retried`);
        mono += 1000;
        endWord(h, sid);
        assert.equal((await h.accounts.reauthenticate()).ok, true);
      } else {
        const ctx0 = h.accounts.context(); // what the ended session's requests still on their way were sent with
        h.upstream.accessTokens.clear();
        endWord(h, sid);
        assert.equal((await h.accounts.reauthenticate()).ok, true, `${order}: the word first: minted for`);
        mono += 500;
        await h.accounts.handleUnauthorized(ctx0, { sessionId: sid }); // a held segment of the session meets the old token's 401
        h.accounts.noteAccessEnd(ctx0, { tokenRevoked: true, pinRequired: false }, { own: true, sessionId: sid }); // its report's 410
        assert.equal((await h.accounts.reauthenticate()).ok, true);
      }
      assert.equal(tokenAsks(h, from), 1, `${order}: ONE silent mint for the one end`);
      assert.equal((await h.call(mePath)).status, 200, `${order}: the token in place works`);
      assert.equal(tokenAsks(h, from), 1);
      // A genuinely new end inside the cover window is never swallowed: a second end (a new session T) 1 s later.
      const tid = 'ps_orderT00000001';
      await createSession(h, tid);
      mono += 1000;
      h.upstream.accessTokens.clear();
      endWord(h, tid);
      assert.equal((await h.accounts.reauthenticate()).ok, true);
      assert.equal(tokenAsks(h, from), 2, `${order}: the NEW end inside the window minted for (the cover was used up)`);
      assert.equal((await h.call(mePath)).status, 200);
      // The window cannot strand the user on a dead token: the token in place dies with no word the shell sees, inside the window.
      mono += 1000;
      h.upstream.accessTokens.clear();
      assert.equal((await h.call(mePath)).status, 200, `${order}: a dead token the shell heard nothing of: its next request\'s 401 mints`);
      assert.equal(tokenAsks(h, from), 3, `${order}: one more mint, at the request`);
      assert.equal(authRequired(h).length, 0, `${order}: no pad, no sign-in`);
    } finally { await h.close(); }
  }
});

test('a genuinely NEW end inside the 8 s cover window is never swallowed — a page\'s 401 mints (the cover), its session\'s word is covered (no mint), then a second end (a new session T, the new token killed) 2 s later: minted for (2 mints, one per end); the token in place works', async () => {
  let mono = 0;
  const h = await createHarness({ accountsOptions: { monotonic: () => mono } });
  try {
    await h.signInAlice();
    await createSession(h, 'ps_sessionS000001');
    const from = h.upstream.requests.length;
    h.upstream.accessTokens.clear();
    assert.equal((await h.call(mePath)).status, 200, 'the page\'s 401: minted and retried');
    mono += 1000;
    endWord(h, 'ps_sessionS000001');
    assert.equal((await h.accounts.reauthenticate()).ok, true);
    assert.equal(tokenAsks(h, from), 1, 'the first end\'s word covered: nothing more minted');
    await createSession(h, 'ps_sessionT000001');
    mono += 1000; // a second end, 2 s after the mint: inside the window
    h.upstream.accessTokens.clear();
    endWord(h, 'ps_sessionT000001');
    assert.equal((await h.accounts.reauthenticate()).ok, true);
    assert.equal(tokenAsks(h, from), 2, 'the NEW end minted for (the cover was used up by the first end\'s word)');
    assert.equal((await h.call(mePath)).status, 200, 'the token in place works');
    assert.equal(tokenAsks(h, from), 2);
  } finally { await h.close(); }
});

test('a session request\'s 401 names its session to the shell — the mint it makes is for THAT end only: a genuinely new end (another session\'s word, before any word of the first) 2 s later is minted for at once, never taken as covered (a 401 naming no session would leave a cover that swallows it: ok with a dead token until a later request)', async () => {
  let mono = 0;
  const h = await createHarness({ accountsOptions: { monotonic: () => mono } });
  try {
    await h.signInAlice();
    const sid = 'ps_heldsession001';
    await createSession(h, sid);
    const joined = countSessionUnauthorized(h);
    const from = h.upstream.requests.length;
    h.upstream.accessTokens.clear();
    await (await progressOf(h, sid)()).arrayBuffer(); // the session's request meets the dead token: 401 → minted, retried
    assert.deepEqual(joined, [sid], 'the proxy named the session');
    assert.equal(tokenAsks(h, from), 1);
    await createSession(h, 'ps_heldsessionT01');
    mono += 2000;
    h.upstream.accessTokens.clear(); // a NEW end
    endWord(h, 'ps_heldsessionT01');
    assert.equal((await h.accounts.reauthenticate()).ok, true);
    assert.equal(tokenAsks(h, from), 2, 'the new end minted for at once (not swallowed)');
    assert.equal((await h.call(mePath)).status, 200);
    assert.equal(tokenAsks(h, from), 2);
  } finally { await h.close(); }
});

test('a progress report\'s 410 (through the proxy, naming its session) before that session\'s session.ended — the 410 re-authenticated for, the event\'s word of the same session afterwards asks nothing more: ONE mint (a 410 whose word names no session would mint twice)', async () => {
  let mono = 0;
  const h = await createHarness({ accountsOptions: { monotonic: () => mono } });
  try {
    await h.signInAlice();
    const sid = 'ps_endsession0001';
    await createSession(h, sid);
    const from = h.upstream.requests.length;
    h.upstream.accessTokens.clear();
    const progress = progressOf(h, sid, { reason: 'access', tokenRevoked: true, pinRequired: false });
    assert.equal((await progress()).status, 410, 'the report\'s 410 first');
    assert.equal((await h.accounts.reauthenticate()).ok, true, 'the renderer asks on the 410');
    assert.equal(tokenAsks(h, from), 1);
    mono += 1500;
    endWord(h, sid); // its session.ended after
    assert.equal((await h.accounts.reauthenticate()).ok, true);
    assert.equal(tokenAsks(h, from), 1, 'ONE mint for the one end');
    assert.equal((await h.call(mePath)).status, 200);
  } finally { await h.close(); }
});

test('the cover window\'s upper bound — a page\'s 401 mint covers only the end word that follows it within 8 s: an end of another session 9 s after that mint (no word came between) is its own end, minted for', async () => {
  let mono = 0;
  const h = await createHarness({ accountsOptions: { monotonic: () => mono } });
  try {
    await h.signInAlice();
    await createSession(h, 'ps_askedsession01');
    const from = h.upstream.requests.length;
    h.upstream.accessTokens.clear();
    assert.equal((await h.call(mePath)).status, 200, 'the page\'s 401: minted and retried');
    assert.equal(tokenAsks(h, from), 1);
    mono += 9000; // past the 8 s window
    h.upstream.accessTokens.clear();
    endWord(h, 'ps_askedsession01');
    assert.equal((await h.accounts.reauthenticate()).ok, true);
    assert.equal(tokenAsks(h, from), 2, 'an end 9 s after the mint: minted for (an 80 s window would swallow it)');
    assert.equal((await h.call(mePath)).status, 200);
  } finally { await h.close(); }
});

test('a renewal the RULE predicts refused reads the rule ONCE per token — a new playback session (what plays changed: the prediction judged again, still refused) reads nothing more for the same token', async () => {
  const clocks = deviceClocks();
  const h = await ruledHarness(clocks, 150_000, { renewTtlMs: 180_000, pinHorizonMs: 100_000 });
  try {
    await pinProfilePlaying(h);
    const from = h.upstream.requests.length;
    const reads = () => h.upstream.requests.slice(from).filter(r => r.method === 'GET' && r.path === '/api/media/v1/server').length;
    for (let at = 0; at < 100; at += 10) { await report(h, 'playing', 12 + at); await clocks.pass(10_000); }
    await h.quiet();
    assert.equal(reads(), 1, 'the rule read once at the predicted refusal');
    for (let round = 0; round < 2; round++) {
      await startPlaying(h); // a new title or place: the prediction lifted and judged again
      await clocks.pass(1000);
      await report(h, 'playing', 200 + round * 10);
      await clocks.pass(1000);
      await h.quiet();
    }
    assert.equal(reads(), 1, 'still once for this token (every judgement again would read GET /server again)');
    assert.equal(renewals(h), 0, 'nothing asked: the horizon still refuses');
  } finally { await h.close(); }
});

test('the re-list\'s wait is bounded — with GET /profiles held unanswered, the renderer\'s next read of the profiles (profilesSettled) waits at most the 4 s bound (RELIST_TIMEOUT_MS), and two \'profile\' ends in a row chain (each re-list waits for the one before) at most 2 × 4 s ≈ 8 s: never a hang', async () => {
  const h = await createHarness();
  try {
    const { parent } = await familyKid(h);
    scriptRoute(h, (req, url) => url.pathname === '/api/media/v1/profiles', () => { /* held: never answered */ });
    const settledIn = (promise, ms) => Promise.race([promise.then(() => true), sleep(ms).then(() => false)]);
    const t0 = Date.now();
    h.accounts.noteAccessEnd(h.accounts.context(), { tokenRevoked: true, signedOut: 'profile' }, { own: true });
    const first = h.accounts.profilesSettled();
    await h.accounts.activate(parent().key);
    h.accounts.noteAccessEnd(h.accounts.context(), { tokenRevoked: true, signedOut: 'profile' }, { own: true });
    const second = h.accounts.profilesSettled();
    assert.equal(await settledIn(first, 5500), true, 'one re-list: settled within the 4 s bound (+ slack)');
    const firstMs = Date.now() - t0;
    assert.ok(firstMs >= 3500, `one re-list waited its bound (${firstMs} ms)`);
    assert.equal(await settledIn(second, 10_500 - (Date.now() - t0)), true, 'two chained re-lists: settled within 2 × 4 s (+ slack)');
    const secondMs = Date.now() - t0;
    assert.ok(secondMs >= 7000 && secondMs < 10_500, `the chained bound ≈ 8 s (${secondMs} ms)`);
  } finally { await h.close(); }
});

test('the stub as the real server — the sign-in\'s OWN profile disabled or deleted (excludeProfile of the device\'s user) ends the DEVICE: its mint and its list answer 401 (the sign-in forgotten: sign-in), never 403 forbidden with the device still signed in; a household profile excluded still answers 403 forbidden there', async () => {
  const h = await createHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: false });
    const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
    h.upstream.excludeProfile(11);
    await assert.rejects(h.accounts.activate(find('Kid').key, '1234'), { code: 'forbidden' }, 'a household profile: 403 forbidden');
    await h.accounts.profilesSettled();
    h.upstream.excludeProfile(10); // the family\'s own user disabled
    const parent = find('Parent');
    h.upstream.accessTokens.clear();
    assert.equal((await h.call('/api/media/v1/me')).status, 401);
    await until(() => find('Parent')?.remembered === false, 'the device\'s sign-in forgotten (401: sign-in)');
    assert.equal(authRequired(h).at(-1)?.signedOut ?? null, null, 'auth-required with no "profile" (not the picker)');
    assert.ok(parent);
  } finally { await h.close(); }
});

test('a re-list that drops a sign-in\'s LAST profile revokes that sign-in and removes it, its credentials file included, as forget() does — no refresh token is kept for a sign-in no tile can sign out (the server\'s device list shrinks)', async () => {
  const h = await createHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
    const [device] = [...h.upstream.refreshTokens.values()];
    await h.accounts.forget(find('Parent').key); // one household PIN profile left on the family sign-in
    assert.equal(device.revoked, false, 'the Kid still holds the sign-in');
    assert.equal(h.credentials.files.size, 1, 'remembered: its credentials file');
    await h.accounts.activate(find('Kid').key, '1234');
    h.upstream.excludeProfile(11); // the Kid taken out of the household
    const from = h.upstream.requests.length;
    h.accounts.noteAccessEnd(h.accounts.context(), { tokenRevoked: true, signedOut: 'profile' }, { own: true });
    await h.accounts.profilesSettled();
    await until(() => !find('Kid'), 'the Kid dropped (the list no longer names it)');
    await until(() => h.upstream.requests.slice(from).some(r => r.method === 'POST' && r.path === '/api/media/v1/auth/logout'), 'the sign-in revoked');
    await h.quiet();
    assert.equal(device.revoked, true, 'the device\'s sign-in revoked on the server (its device list shrinks)');
    assert.equal(h.credentials.files.size, 0, 'its credentials file removed');
    const stored = JSON.parse(await fs.readFile(path.join(h.dataDir, 'accounts.json'), 'utf8'));
    assert.equal((stored.logins || []).length, 0, 'no sign-in left in the state file');
    assert.deepEqual(h.accounts.getState().profiles, []);
  } finally { await h.close(); }
});

// ── The worst-case POST /auth/token count of a pick ──────────────────────────────────────────────────────────────────────────
test('the mint count: POST /auth/token per profile pick as the renderer asks (WITHOUT the PIN first — views/profiles.js, core/session.js boot — then with it on pin_required): a PIN-less profile 1; a PIN profile 2, the worst case with no wrong PIN (403 pin_required, no token; then the PIN: 200); each wrong PIN typed +1 (403 pin_invalid); nothing asked again by itself; a PIN removed 1; a PIN profile\'s end with no hint (reauthenticate) 1 refused + the PIN 1 — ten asks, exactly the device\'s burst (API-CONTRACT.md: 10, then 1 per 6 s; and the PIN throttle); the eleventh quick ask is refused 429 too_many_attempts: nothing minted, the active access intact', async () => {
  const h = await createHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: false }); // (POST /auth/login: no token ask)
    const frozen = Date.now();
    h.upstream.options.serverNow = () => frozen; // the budget's clock held: no refill while the case runs (deterministic)
    const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
    const asked = () => h.upstream.requests.filter(r => r.method === 'POST' && r.path === '/api/media/v1/auth/token').length;
    const active = () => h.accounts.getState().activeProfileKey;
    const codeOf = p => p.then(() => 'ok', e => e.code);
    /** A pick as the renderer makes it: the PIN-less ask, then each PIN the user types (on pin_required), in order. */
    const pick = async (name, pins = []) => {
      const from = asked();
      const outcomes = [await codeOf(h.accounts.activate(find(name).key))];
      for (const pin of pins) outcomes.push(await codeOf(h.accounts.activate(find(name).key, pin)));
      return { asks: asked() - from, outcomes };
    };
    assert.equal(asked(), 0);
    assert.deepEqual(await pick('Kid', ['1234']), { asks: 2, outcomes: ['pin_required', 'ok'] }, 'a PIN profile: 2 asks (the refused PIN-less one, then the PIN), 1 token');
    assert.equal(active(), find('Kid').key);
    assert.deepEqual(await pick('Parent'), { asks: 1, outcomes: ['ok'] }, 'a PIN-less profile: 1 ask — the mint itself');
    // The PIN-less ask of a PIN profile alone (the pad then up): refused, nothing minted, the access in place, nothing re-asked.
    assert.deepEqual(await pick('Kid'), { asks: 1, outcomes: ['pin_required'] });
    assert.equal(active(), find('Parent').key, 'the refused ask leaves the access in place (the pad comes)');
    await sleep(300);
    assert.equal(asked(), 4, 'nothing asked again by itself (no retry in the shell; the pad submits once per PIN)');
    const typed = [];
    for (const pin of ['0000', '1234']) typed.push(await codeOf(h.accounts.activate(find('Kid').key, pin)));
    assert.deepEqual(typed, ['pin_invalid', 'ok']);
    assert.equal(asked(), 6, 'each PIN typed is one ask: a pick with one wrong PIN costs 3');
    // A PIN profile's end that says nothing of a PIN (auth.revoked {profile} with no hint: main.js renewAccess → reauthenticate):
    // one PIN-less ask, refused (never a renewal: no token kept), then the PIN.
    assert.equal((await h.accounts.reauthenticate()).ok, false, 'no silent token for a profile that has a PIN');
    assert.equal(asked(), 7, 'the end\'s one refused ask');
    assert.equal(active(), null, 'no token kept');
    assert.equal(await codeOf(h.accounts.activate(find('Kid').key, '1234')), 'ok');
    assert.equal(asked(), 8, 'the end costs 2 asks, 1 token');
    // A PIN removed: the PIN-less ask is the pick's one mint.
    h.upstream.setPin(11, null);
    assert.deepEqual(await pick('Parent'), { asks: 1, outcomes: ['ok'] });
    assert.deepEqual(await pick('Kid'), { asks: 1, outcomes: ['ok'] }, 'a PIN removed: 1 ask');
    h.upstream.setPin(11, '1234');
    assert.equal(asked(), 10, 'ten asks: the device\'s whole burst');
    assert.equal(h.upstream.counters.budgetRefused, 0, 'none refused');
    // The eleventh quick ask (a 6th PIN pick inside the burst would be it): 429, nothing minted, the Kid's access intact.
    const kidKey = active();
    const over = await h.accounts.activate(find('Parent').key).then(() => null, e => e);
    assert.equal(over?.code, 'too_many_attempts', 'refused by the budget');
    assert.ok(over?.retryAfterSeconds >= 1, 'with the wait the server named (the picker shows the shell\'s message: wait and try again)');
    assert.equal(h.upstream.counters.budgetRefused, 1);
    assert.equal(active(), kidKey, 'the active access untouched');
    assert.equal((await h.call('/api/media/v1/me')).status, 200, 'and still working');
  } finally { await h.close(); }
});

// ── Manage profiles → Remove's PIN question from the server ──────────────────────────────────────────────────────────────────
test('readProfile: one profile\'s facts as the server lists them NOW — one GET /profiles with the device\'s refresh token, NOTHING minted (0 × POST /auth/token) and the active profile\'s access untouched (the same token, still answered) — for a PIN removed, a PIN set, a profile no longer listed, the sign-in ended (401: forgotten, no access ended here) and no answer (null: the caller keeps what it knew)', async () => {
  const h = await createHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
    await h.accounts.activate(find('Parent').key);
    const kidKey = find('Kid').key;
    const token = h.accounts.context().accessToken;
    const untouched = async (label) => {
      assert.equal(h.accounts.getState().activeProfileKey, find('Parent').key, `${label}: the active profile kept`);
      assert.equal(h.accounts.context().accessToken, token, `${label}: the same access token`);
      assert.equal((await h.call('/api/media/v1/me')).status, 200, `${label}: the active profile\'s next request still answered`);
    };
    const asked = (from) => ({
      profiles: h.upstream.requests.slice(from).filter(r => r.method === 'GET' && r.path === '/api/media/v1/profiles').length,
      mints: h.upstream.requests.slice(from).filter(r => r.path === '/api/media/v1/auth/token').length,
    });

    // (1) The admin removed the Kid's PIN (nothing told the device): hasPin false, stored (the label follows).
    h.upstream.setPin(11, null);
    let from = h.upstream.requests.length;
    const removed = await h.accounts.readProfile(kidKey);
    assert.equal(removed?.hasPin, false, 'the PIN is gone');
    assert.equal(removed?.listed, undefined);
    assert.equal(find('Kid').hasPin, false, 'stored: the picker\'s label follows');
    assert.deepEqual(asked(from), { profiles: 1, mints: 0 }, 'one read; nothing minted');
    await untouched('PIN removed');

    // (2) A PIN set since: hasPin true.
    h.upstream.setPin(11, '1234');
    from = h.upstream.requests.length;
    assert.equal((await h.accounts.readProfile(kidKey))?.hasPin, true, 'a PIN set since');
    assert.deepEqual(asked(from), { profiles: 1, mints: 0 });
    await untouched('PIN set');

    // (3) No usable answer (the list read fails): null, nothing changed.
    let failing = true;
    scriptRoute(h, (req, url) => failing && url.pathname === '/api/media/v1/profiles', (req, res) => { res.writeHead(500, { 'Content-Type': 'application/json' }); res.end('{"error":"internal"}'); });
    assert.equal(await h.accounts.readProfile(kidKey), null, 'the server could not say');
    assert.equal(find('Kid').hasPin, true, 'what the device knew is kept');
    failing = false;
    await untouched('no answer');

    // (4) The Kid no longer listed for this device (out of the household): listed false — and NOT dropped here.
    h.upstream.excludeProfile(11);
    from = h.upstream.requests.length;
    const gone = await h.accounts.readProfile(kidKey);
    assert.equal(gone?.listed, false, 'the server no longer lists it');
    assert.ok(find('Kid'), 'the read drops nothing (the caller decides)');
    assert.deepEqual(asked(from), { profiles: 1, mints: 0 });
    await untouched('unlisted');

    // (5) The device's sign-in ended (GET /profiles → 401): forgotten (remembered false), as every 401 of it is; the access is
    // not ended by the read (the server refuses that sign-in's tokens by itself).
    h.upstream.revokeAll();
    from = h.upstream.requests.length;
    const ended = await h.accounts.readProfile(kidKey);
    assert.equal(ended?.remembered, false, 'signed out: nothing to check a PIN with');
    assert.equal(find('Kid')?.remembered, false);
    assert.deepEqual(asked(from), { profiles: 1, mints: 0 });
    assert.equal(h.accounts.getState().activeProfileKey, find('Parent').key, 'no access ended by the read');
    assert.equal(h.accounts.context().accessToken, token, 'the access token not dropped by the read');

    // (6) A profile this device does not hold, or no sign-in left to ask with: null, no request.
    from = h.upstream.requests.length;
    assert.equal(await h.accounts.readProfile(kidKey), null, 'no refresh token: nothing to ask with');
    assert.equal(await h.accounts.readProfile('missing'), null);
    assert.deepEqual(asked(from), { profiles: 0, mints: 0 });
  } finally { await h.close(); }
});

test('what a LATE answer leaves in the shell for a renderer that stopped waiting at its design wait (1 s; core/answer-wait.js) — a PIN-less ask answered after 1.2 s with 200 (the PIN removed) leaves the profile active: that late answer IS the one mint (ONE POST /auth/token; the pad over it is dismissed, its PIN never sent); answered 403 pin_required, nothing is active from it and no token is kept (the pad stays); a fresh read (GET /profiles) answered after 1.2 s still stores its facts (the label follows) and mints nothing', async () => {
  const h = await createHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
    const mints = () => h.upstream.requests.filter(r => r.path === '/api/media/v1/auth/token').length;
    await h.accounts.activate(find('Parent').key);
    const parentToken = h.accounts.context().accessToken;

    // (1) The Kid's PIN removed (the label still says PIN): the PIN-less ask held 1.2 s, then 200 — in, one mint.
    h.upstream.setPin(11, null);
    let from = mints();
    const slow = holdNextMint(h);
    const t0 = Date.now();
    const asked = h.accounts.activate(find('Kid').key);
    await sleep(1200);
    slow.release();
    await asked;
    assert.ok(Date.now() - t0 >= 1200, 'answered after the renderer\'s design wait');
    assert.equal(h.accounts.getState().activeProfileKey, find('Kid').key, 'the late 200: the profile is in');
    assert.equal(mints() - from, 1, 'ONE POST /auth/token: the late answer is the mint');

    // (2) The PIN kept: held 1.2 s, then 403 pin_required — nothing active from it, no token kept (the Parent's access untouched).
    await h.accounts.activate(find('Parent').key);
    const parentAgain = h.accounts.context().accessToken;
    h.upstream.setPin(11, '1234');
    from = mints();
    const slow2 = holdNextMint(h);
    const asked2 = h.accounts.activate(find('Kid').key).then(() => 'in', error => error?.code);
    await sleep(1200);
    slow2.release();
    assert.equal(await asked2, 'pin_required');
    assert.equal(mints() - from, 1);
    assert.equal(h.accounts.getState().activeProfileKey, find('Parent').key, 'nothing active from the refused ask');
    assert.equal(h.accounts.context().accessToken, parentAgain, 'the active access untouched');
    assert.notEqual(parentAgain, parentToken);

    // (3) A fresh read held 1.2 s, then answered (the Kid's PIN removed meanwhile): its facts stored; nothing minted.
    h.upstream.setPin(11, null);
    let armed = true;
    const live = h.upstream.options.override;
    h.upstream.options.override = (req, res, url) => {
      if (armed && url.pathname === '/api/media/v1/profiles') { armed = false; return sleep(1200).then(() => false); }
      return live ? live(req, res, url) : false;
    };
    from = mints();
    const facts = await h.accounts.readProfile(find('Kid').key);
    h.upstream.options.override = live;
    assert.equal(facts?.hasPin, false, 'the late read says the PIN is gone');
    assert.equal(find('Kid').hasPin, false, 'stored: the label follows');
    assert.equal(mints() - from, 0, 'nothing minted by the read');
  } finally { await h.close(); }
});

// ── A LATE 200 after the user moved on ─────────────────────────────────────────────────────────────────────────────────────────────
// The user's latest action wins: an answer that lands after the user chose something else never installs an access. Two halves:
// the shell refuses an older activation's 200 once a later choice began (activate / sign-in / connect / forget / sign-out: `superseded`),
// and an ask (activate with `hold`) never installs by itself — its 200 is PARKED until the renderer settles it (settleAsk: take or drop).
test('a LATE 200 never replaces the user\'s LATER choice — (1) the Kid\'s PIN-less ask held (its PIN removed: it answers 200), the Parent activated meanwhile (200 at once), then the Kid\'s 200 lands: the Parent stays active (its token in place, the same access generation: nothing of it ended), the late call rejects `superseded`; (2) the Kid\'s ask held, the device connected to ANOTHER server meanwhile, then the 200: nothing of the old server installed (nobody active, the last profile unchanged); (3) the Kid\'s ask held, the Kid removed from the device meanwhile, then the 200: nothing active for a profile the device no longer has', async () => {
  const { createFakeUpstream } = require('./shell-fixtures/upstream.cjs');
  const h = await createHarness();
  const other = createFakeUpstream();
  await other.start();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
    const parent = find('Parent').key;
    const kid = find('Kid').key;
    const mints = () => h.upstream.requests.filter(r => r.path === '/api/media/v1/auth/token').length;
    const arrived = async (count) => { for (let i = 0; i < 400 && mints() < count; i++) await sleep(5); assert.ok(mints() >= count, 'the held ask reached the server'); };
    h.upstream.setPin(11, null); // the Kid's PIN removed: its PIN-less ask answers 200
    await h.accounts.signIn({ username: 'alice', password: 'alice-password', remember: true }); // Alice active: the Parent needs a mint
    assert.equal(h.accounts.getState().activeProfileKey, find('Alice').key);

    // (1) A later choice: the Parent (its own mint, answered at once, while the Kid's is held).
    let from = mints();
    const slow = holdNextMint(h);
    const asked = h.accounts.activate(kid).then(() => 'in', error => error?.code ?? 'error');
    await arrived(from + 1);
    await h.accounts.activate(parent);
    const chosen = h.accounts.context();
    slow.release();
    const outcome = await asked;
    assert.equal(h.accounts.getState().activeProfileKey, parent, '(1) the user\'s later choice stays active: the Kid\'s late 200 installs nothing (the Kid never becomes active, the Parent\'s access never ends)');
    assert.equal(h.accounts.context().accessToken, chosen.accessToken, '(1) the Parent\'s token in place');
    assert.equal(h.accounts.context().generation, chosen.generation, '(1) the same access: nothing of the Parent ended (no abortAll of its requests)');
    assert.equal(outcome, 'superseded', '(1) the late call rejects superseded (the renderer moves nothing)');
    assert.equal(mints() - from, 2, '(1) one POST each');

    // (2) A later choice: another server.
    from = mints();
    const slow2 = holdNextMint(h);
    const asked2 = h.accounts.activate(kid).then(() => 'in', error => error?.code ?? 'error');
    await arrived(from + 1);
    await h.accounts.connect(other.url);
    slow2.release();
    const outcome2 = await asked2;
    assert.equal(h.accounts.lastProfileKey, parent, '(2) the old server\'s late 200 installs nothing (never the device\'s last profile: an access of a server the user left)');
    assert.equal(h.accounts.getState().activeProfileKey, null, '(2) nobody active on the new server');
    assert.equal(h.accounts.context()?.accessToken ?? null, null, '(2) no access for the new server\'s requests');
    assert.equal(outcome2, 'superseded', '(2) the late call rejects superseded');

    // (3) A later choice: the Kid removed from this device.
    await h.accounts.connect(h.upstream.url);
    await h.accounts.activate(parent);
    from = mints();
    const slow3 = holdNextMint(h);
    const asked3 = h.accounts.activate(kid).then(() => 'in', error => error?.code ?? 'error');
    await arrived(from + 1);
    await h.accounts.forget(kid);
    slow3.release();
    const outcome3 = await asked3;
    assert.equal(h.accounts.getState().activeProfileKey === kid, false, '(3) no access for a profile the device no longer has');
    assert.equal(h.accounts.getState().profiles.some(p => p.key === kid), false, '(3) the Kid stays removed');
    assert.equal(outcome3, 'superseded', '(3) the late call rejects superseded');
  } finally {
    await other.stop();
    await h.close();
  }
});

test('a LATE 200 never replaces a LATER choice — coverage: an ASK (activate with `hold`, the renderer\'s PIN-less ask) never installs by itself — its 200 is PARKED (the Parent\'s access untouched, the same generation) until settleAsk(key, true) installs it; settleAsk(key, false) drops it (nothing installed; its one POST spent); a park is dropped by any later choice (activate, connect); settling a key with nothing parked rejects `superseded`; an ask for the profile already active answers at once and settles as a no-op', async () => {
  const h = await createHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
    const parent = find('Parent').key;
    const kid = find('Kid').key;
    const mints = () => h.upstream.requests.filter(r => r.path === '/api/media/v1/auth/token').length;
    h.upstream.setPin(11, null);
    await h.accounts.activate(parent);
    const before = h.accounts.context();

    // Parked, then dropped FIRST (the Kid still labelled PIN): nothing installed, but the server's facts stand — the label follows.
    assert.equal(find('Kid').hasPin, true, 'labelled PIN at the sign-in');
    await h.accounts.activate(kid, undefined, { hold: true });
    await h.accounts.settleAsk(kid, false);
    assert.equal(h.accounts.getState().activeProfileKey, parent, 'dropped: the Parent still active');
    assert.equal(find('Kid').hasPin, false, 'the dropped answer\'s facts stored: no "PIN protected" label once it has none');

    // Parked, then taken.
    let from = mints();
    const user = await h.accounts.activate(kid, undefined, { hold: true });
    assert.equal(user?.displayName, 'Kid', 'the ask answers the profile');
    assert.equal(h.accounts.getState().activeProfileKey, parent, 'parked: the Parent still active');
    assert.equal(h.accounts.context().generation, before.generation, 'parked: nothing of the Parent ended');
    await h.accounts.settleAsk(kid, true);
    assert.equal(h.accounts.getState().activeProfileKey, kid, 'taken: the Kid in');
    assert.equal(mints() - from, 1, 'ONE POST: the parked answer is the mint');

    // Parked, then dropped.
    await h.accounts.activate(parent);
    const parentCtx = h.accounts.context();
    from = mints();
    await h.accounts.activate(kid, undefined, { hold: true });
    await h.accounts.settleAsk(kid, false);
    assert.equal(h.accounts.getState().activeProfileKey, parent, 'dropped: the Parent still active');
    assert.equal(h.accounts.context().accessToken, parentCtx.accessToken, 'dropped: the Parent\'s token in place');
    assert.equal(mints() - from, 1, 'dropped: its one POST spent, nothing more');
    await assert.rejects(h.accounts.settleAsk(kid, true), error => error?.code === 'superseded', 'nothing parked any more: superseded');

    // A park dropped by a later choice.
    await h.accounts.activate(kid, undefined, { hold: true });
    await h.accounts.activate(parent); // the Parent again (already active: no POST) — a later choice all the same
    await assert.rejects(h.accounts.settleAsk(kid, true), error => error?.code === 'superseded', 'a later activate drops the park');
    assert.equal(h.accounts.getState().activeProfileKey, parent);
    await h.accounts.activate(kid, undefined, { hold: true });
    await h.accounts.connect(h.upstream.url);
    await assert.rejects(h.accounts.settleAsk(kid, true), error => error?.code === 'superseded', 'a connect drops the park');

    // The profile already active: no POST, a no-op settle.
    await h.accounts.activate(parent);
    from = mints();
    await h.accounts.activate(parent, undefined, { hold: true });
    await h.accounts.settleAsk(parent, true);
    assert.equal(h.accounts.getState().activeProfileKey, parent);
    assert.equal(mints() - from, 0);
  } finally { await h.close(); }
});

// A reauthenticate that cleared the cached `hasPin` and stored it BEFORE its PIN-less mint (so refreshActive would send it) would, on a
// mint that THREW — no answer, 429, 5xx — leave the profile labelled and stored WITHOUT its PIN until a 403 taught it again. A thrown
// mint teaches nothing: the cached PIN stands. A mint that answers still decides (403 pin_required: the PIN learnt — auth-required; 200: in, the PIN gone), and a
// word of the server on the PIN while the mint was out (an end's `pinRequired: false`) is never undone by its throw.
test('a renewal\'s PIN-less mint for a profile with a CACHED PIN that fails for now (a 503, then a 429) throws and keeps the cached PIN — in the shell\'s state AND its stored file; an end saying `pinRequired: false` while the mint was out is kept; a 200 still takes the profile in without its PIN', async () => {
  // (The 429's Retry-After holds every automatic re-mint — the case's monotonic clock is its own, moved past that wait before the
  // later legs.)
  let mono = 1_000_000;
  const h = await createHarness({ accountsOptions: { monotonic: () => mono } });
  const stored = () => JSON.parse(require('node:fs').readFileSync(path.join(h.dataDir, 'accounts.json'), 'utf8')).profiles.find(p => p.displayName === 'Alice')?.hasPin;
  const hasPin = () => h.accounts.getState().profiles.find(p => p.displayName === 'Alice').hasPin;
  try {
    await h.signInAlice();
    h.upstream.setPin(1, '4321');
    const alice = h.accounts.getState().profiles.find(p => p.displayName === 'Alice');
    h.upstream.accessTokens.clear();
    assert.deepEqual(await h.accounts.reauthenticate(), { ok: false }, 'the PIN learnt (403 pin_required)');
    await h.accounts.activate(alice.key, '4321');
    await h.quiet();
    assert.equal(hasPin(), true, 'a cached PIN');
    for (const status of [503, 429]) {
      h.upstream.accessTokens.clear();
      const live = h.upstream.options.override;
      let asked = 0;
      h.upstream.options.override = (req, res, url) => {
        if (req.method === 'POST' && url.pathname === '/api/media/v1/auth/token') {
          asked += 1;
          res.writeHead(status, { 'Content-Type': 'application/json', ...(status === 429 ? { 'Retry-After': '6' } : {}) });
          res.end(JSON.stringify({ error: status === 429 ? 'too_many_attempts' : 'unavailable', message: 'not now' }));
          return true;
        }
        return live ? live(req, res, url) : false;
      };
      try {
        await assert.rejects(h.accounts.reauthenticate(), undefined, `${status}: the mint throws`);
      } finally { h.upstream.options.override = live; }
      await h.quiet();
      await new Promise(resolve => setTimeout(resolve, 50)); // (the stored file: written through the persist queue)
      assert.equal(asked, 1, `${status}: one PIN-less ask`);
      assert.equal(hasPin(), true, `${status}: a thrown mint taught nothing — the cached PIN stands (not false until a 403)`);
      assert.equal(stored(), true, `${status}: and is stored so`);
    }
    mono += 6_000; // the 429's Retry-After (6 s) has passed — the next automatic re-mint may ask again
    // A word of the server on the PIN while the mint is out (an end's `pinRequired: false`): the throw never puts the PIN back.
    h.upstream.accessTokens.clear();
    const live = h.upstream.options.override;
    let release;
    const held = new Promise(resolve => { release = resolve; });
    h.upstream.options.override = (req, res, url) => {
      if (req.method === 'POST' && url.pathname === '/api/media/v1/auth/token') {
        held.then(() => { res.writeHead(503, { 'Content-Type': 'application/json' }); res.end('{"error":"unavailable","message":"not now"}'); });
        return true;
      }
      return live ? live(req, res, url) : false;
    };
    try {
      const renewing = h.accounts.reauthenticate();
      await new Promise(resolve => setTimeout(resolve, 30));
      h.accounts.noteAccessEnd(h.accounts.context(), { tokenRevoked: true, pinRequired: false }, { own: true });
      release();
      await assert.rejects(renewing);
    } finally { h.upstream.options.override = live; }
    await h.quiet();
    assert.equal(hasPin(), false, 'the server said no PIN while the mint was out: kept');
    // A 200: in without the PIN (its PIN removed on the server).
    h.upstream.setPin(1, null);
    h.upstream.accessTokens.clear();
    assert.deepEqual(await h.accounts.reauthenticate(), { ok: true }, 'in');
    assert.equal(hasPin(), false);
  } finally { await h.close(); }
});

// A settleAsk keyed only by the profile would let a LEFT ask's late drop discard a re-pick's park of the same profile — the re-pick
// would then end silently, its POST spent. The park's identity travels with the answer and back with settleAsk.
test('settleAsk settles only ITS park — the Kid asked (ask 1, its 200 parked), left, asked again (ask 2, parked): ask 1\'s late DROP leaves ask 2\'s park, and ask 2\'s take installs it; a stale id takes nothing', async () => {
  const h = await createHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
    const parent = find('Parent').key;
    const kid = find('Kid').key;
    h.upstream.setPin(11, null);
    await h.accounts.activate(parent);
    const first = await h.accounts.activate(kid, undefined, { hold: true }); // ask 1: parked
    const second = await h.accounts.activate(kid, undefined, { hold: true }); // the user left ask 1 and picked the Kid again: ask 2
    await h.accounts.settleAsk(kid, false, first?.parked ?? null); // ask 1's late drop (the renderer read it as left)
    let installed = null;
    try { installed = await h.accounts.settleAsk(kid, true, second?.parked ?? null); } catch (error) { installed = error?.code ?? 'error'; }
    assert.equal(installed?.displayName ?? installed, 'Kid', 'the re-pick\'s 200 installed (ask 1\'s drop never discards it)');
    assert.equal(h.accounts.getState().activeProfileKey, kid);
    assert.equal(typeof first?.parked, 'number', 'an ask\'s answer names its park');
    assert.notEqual(first.parked, second.parked);
    // A stale id takes nothing (and drops nothing of another park).
    await h.accounts.activate(parent);
    const third = await h.accounts.activate(kid, undefined, { hold: true });
    await assert.rejects(h.accounts.settleAsk(kid, true, first.parked), error => error?.code === 'superseded', 'a stale id: superseded');
    assert.equal(h.accounts.getState().activeProfileKey, parent, 'nothing installed');
    assert.equal((await h.accounts.settleAsk(kid, true, third.parked))?.displayName, 'Kid', 'its own park still there');
  } finally { await h.close(); }
});

// The park keeps the Parent's access — dead on the server, whose mint of the Kid ended it. A 401 of it sent to refreshActive would be
// a POST for the Parent that ends the parked Kid's token, and a PIN Parent would get deactivate + auth-required, its pad flashing over
// the switch.
test('while another profile\'s 200 is PARKED, a 401 of the profile being left is part of the switch — no re-mint of it and no auth-required; taken: ONE POST for the switch (the left request refused locally); dropped: the Parent\'s own 401 path then (its request answered)', async () => {
  const h = await createHarness();
  const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
    const parent = find('Parent').key;
    const kid = find('Kid').key;
    const mints = () => h.upstream.requests.filter(r => r.path === '/api/media/v1/auth/token').length;
    const authRequired = () => h.events.filter(e => e.type === 'auth-required').length;
    h.upstream.setPin(11, null);
    await h.accounts.activate(parent);
    // Taken.
    let from = mints();
    let asked = authRequired();
    const parked = await h.accounts.activate(kid, undefined, { hold: true });
    h.upstream.accessTokens.delete(h.accounts.context().accessToken); // the server's mint of the Kid ended the Parent's token
    const left = h.call('/api/media/v1/me'); // the Parent's request meets its 401 inside the park
    await sleep(80);
    assert.equal(mints() - from, 1, 'no re-mint of the Parent while the Kid\'s 200 is parked (not 2 — the Parent\'s would end the Kid\'s)');
    await h.accounts.settleAsk(kid, true, parked?.parked ?? null);
    const answered = await left;
    assert.equal(h.accounts.getState().activeProfileKey, kid, 'the Kid in');
    assert.equal(mints() - from, 1, 'ONE POST for the switch');
    assert.notEqual(answered.status, 200, `the left profile's request never goes out under the Kid (${answered.status})`);
    assert.equal(authRequired() - asked, 0, 'no auth-required');
    // Dropped: the Parent stays the user's — its own 401 path after the park.
    await h.accounts.activate(parent);
    from = mints();
    asked = authRequired();
    const again = await h.accounts.activate(kid, undefined, { hold: true });
    h.upstream.accessTokens.delete(h.accounts.context().accessToken);
    const stays = h.call('/api/media/v1/me');
    await sleep(80);
    assert.equal(mints() - from, 1, 'parked: no re-mint yet');
    await h.accounts.settleAsk(kid, false, again?.parked ?? null);
    assert.equal((await stays).status, 200, 'dropped: the Parent re-minted by its own path, its request answered');
    assert.equal(mints() - from, 2, 'the Kid\'s spent POST + the Parent\'s own re-mint (a dropped ask costs one more)');
    assert.equal(h.accounts.getState().activeProfileKey, parent);
    // A PIN Parent: no auth-required (its pad) inside the park — the switch's past.
    h.upstream.setPin(10, '4321');
    await h.accounts.activate(parent, '4321');
    asked = authRequired();
    const pinPark = await h.accounts.activate(kid, undefined, { hold: true });
    h.upstream.accessTokens.delete(h.accounts.context().accessToken);
    const pinLeft = h.call('/api/media/v1/me');
    await sleep(80);
    assert.equal(authRequired() - asked, 0, 'no auth-required for the PIN Parent while the Kid\'s 200 is parked (no pad over the switch)');
    await h.accounts.settleAsk(kid, true, pinPark?.parked ?? null);
    await pinLeft;
    assert.equal(h.accounts.getState().activeProfileKey, kid);
    assert.equal(authRequired() - asked, 0, 'none after the switch either');
  } finally { await h.close(); }
});

// A reauthenticate that cleared the cached `hasPin` and stored it BEFORE the mint would let a lock taken meanwhile (the pad cancelled
// at the design wait) commit the profile without its PIN badge, and a mint whose answer was skipped (another profile installed first:
// the generation check) would leave it so. The PIN-less ask is CALL-SCOPED (refreshActive's `reauth`) and the cache is written only
// from the server's answer — a 200: no PIN; a 403 pin_required: the PIN.
test('a PIN-labelled profile\'s PIN-less re-mint never writes its cached label before the server answers — (1) the label (state and stored file) stands while the mint is out and after its 403; (2) a 200 (the PIN removed with no word) takes it in and clears the label from that answer; (3) a mint skipped because another profile was installed first leaves the label as it was', async () => {
  const h = await createHarness();
  const stored = key => JSON.parse(require('node:fs').readFileSync(path.join(h.dataDir, 'accounts.json'), 'utf8')).profiles.find(p => p.key === key)?.hasPin;
  const settle = async () => { await h.quiet(); await sleep(50); }; // (the stored file: written through the persist queue)
  const hold = () => {
    const gate = { asked: 0, release: null, answer: null };
    scriptRoute(h, (req, url) => req.method === 'POST' && url.pathname === '/api/media/v1/auth/token' && gate.asked === 0, (req, res) => {
      gate.asked += 1;
      new Promise(resolve => { gate.release = resolve; }).then(([status, body]) => {
        res.writeHead(status, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify(body));
      });
    });
    return gate;
  };
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
    const kid = find('Kid').key;
    const parent = find('Parent').key;
    await h.accounts.activate(kid, '1234');
    await settle();
    assert.equal(find('Kid').hasPin, true, 'a cached PIN');
    // (1) The PIN-less mint held (a slow server): the label stands meanwhile, and its 403 keeps it.
    h.upstream.accessTokens.clear();
    let gate = hold();
    let renewing = h.accounts.reauthenticate();
    renewing.catch(() => {}); // (awaited below; never an unhandled rejection if a check fails first)
    await until(() => gate.asked === 1 && gate.release, 'the PIN-less mint out');
    await sleep(80); // (the persist queue; quiet() would wait for the held mint)
    assert.equal(find('Kid').hasPin, true, '(1) the cached PIN stands WHILE its PIN-less mint is out (not cleared and stored before the mint)');
    assert.equal(stored(kid), true, '(1) and stays stored so');
    gate.release([403, { error: 'pin_required', message: 'PIN required.' }]);
    assert.deepEqual(await renewing, { ok: false }, '(1) refused: no token');
    await settle();
    assert.equal(find('Kid').hasPin, true, '(1) after the 403: the PIN');
    assert.equal(stored(kid), true);
    // (2) The PIN removed on the server with no word: the PIN-less mint answers 200 — in, and the label follows THAT answer.
    await h.accounts.activate(kid, '1234');
    h.upstream.setPin(11, null);
    h.upstream.accessTokens.clear();
    const posts = h.upstream.requests.filter(r => r.path === '/api/media/v1/auth/token').length;
    assert.deepEqual(await h.accounts.reauthenticate(), { ok: true }, '(2) the PIN-less mint asked whatever the label (call-scoped) — in');
    assert.equal(h.upstream.requests.filter(r => r.path === '/api/media/v1/auth/token').length - posts, 1, '(2) ONE POST');
    await settle();
    assert.equal(find('Kid').hasPin, false, '(2) the 200 said no PIN: the label follows');
    assert.equal(stored(kid), false, '(2) stored so');
    // (3) A re-mint whose answer is SKIPPED (another profile installed first — the user took over): its 403 teaches nothing and
    // the label it never wrote stands (it is never cleared before the mint).
    h.upstream.setPin(11, '1234');
    await h.accounts.activate(kid, '1234');
    await settle();
    assert.equal(find('Kid').hasPin, true);
    h.upstream.accessTokens.clear();
    gate = hold();
    renewing = h.accounts.reauthenticate();
    renewing.catch(() => {});
    await until(() => gate.asked === 1 && gate.release, 'the PIN-less mint out');
    await h.accounts.activate(parent); // the user picked the Parent meanwhile: installed
    gate.release([403, { error: 'pin_required', message: 'PIN required.' }]);
    assert.equal((await renewing).ok, false, '(3) not ok: the access it was asked for ended');
    await settle();
    assert.equal(h.accounts.getState().activeProfileKey, parent);
    assert.equal(find('Kid').hasPin, true, '(3) the left profile\'s PIN label stands (not left cleared)');
    assert.equal(stored(kid), true, '(3) stored so');
  } finally { await h.close(); }
});

// A refreshActive bound to the access's generation only would miss an ask — a choice — which does not move it until it is taken: the
// left re-mint's 200 would be installed and answered ok, and the renderer's unlock would commit the left profile into the app. A re-mint
// is CHOICE-bound, as an ask's park — begun under an older choice of the user's, its 200 installs nothing and it rejects `superseded`.
// Both orders: (a) the late 200 before the other profile's commit; (b) after it (the generation check: not ok). A re-mint with no later
// choice installs as before.
test('a re-mint the user LEFT installs nothing — (a) its 200 lands while another profile\'s ask is parked: rejected `superseded`, the token in place unchanged, the other profile then taken; (b) its 200 lands after the other profile was taken: not ok, that profile stays; (c) no later choice: installed as before', async () => {
  const h = await createHarness();
  const hold = () => {
    const gate = { asked: 0, release: null };
    scriptRoute(h, (req, url) => req.method === 'POST' && url.pathname === '/api/media/v1/auth/token' && gate.asked === 0, (req, res) => {
      gate.asked += 1;
      new Promise(resolve => { gate.release = resolve; }).then(() => {
        res.writeHead(200, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ accessToken: 'at_' + 'k'.repeat(40), expiresAt: new Date(Date.now() + 3600_000).toISOString(), user: { id: 11, username: 'family', displayName: 'Kid', hasPin: false, restricted: false, avatar: { color: '#5b8dd9', initials: 'K' } } }));
      });
    });
    return gate;
  };
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
    const kid = find('Kid').key;
    const parent = find('Parent').key;
    h.upstream.setPin(11, null);
    for (const order of ['a', 'b']) {
      await h.accounts.activate(kid);
      const before = h.accounts.context().accessToken;
      h.upstream.accessTokens.clear(); // the Kid's token ended (its pad cancelled: locked)
      const gate = hold();
      const renewing = h.accounts.reauthenticate(); // the locked Kid picked again: its re-mint
      renewing.catch(() => {});
      await until(() => gate.asked === 1 && gate.release, 'the re-mint out');
      const parked = await h.accounts.activate(parent, undefined, { hold: true }); // the user took over: the Parent's ask, parked
      if (order === 'b') await h.accounts.settleAsk(parent, true, parked?.parked ?? null); // the Parent taken first
      gate.release();
      let answer = null;
      try { answer = await renewing; } catch (error) { answer = error?.code ?? 'error'; }
      if (order === 'a') {
        assert.equal(answer, 'superseded', '(a) the late 200 BEFORE the other profile\'s commit: superseded (never installed and answered ok)');
        assert.equal(h.accounts.getState().activeProfileKey, kid, '(a) the access in place left as it was');
        assert.equal(h.accounts.context().accessToken, before, '(a) the left re-mint\'s token NOT installed');
        assert.equal((await h.accounts.settleAsk(parent, true, parked?.parked ?? null))?.displayName, 'Parent', '(a) the Parent then taken');
      } else {
        assert.deepEqual(answer, { ok: false }, '(b) the late 200 AFTER the other profile\'s commit: not ok');
      }
      assert.equal(h.accounts.getState().activeProfileKey, parent, `(${order}) the Parent in`);
      assert.notEqual(h.accounts.context().accessToken, 'at_' + 'k'.repeat(40), `(${order}) the Kid's re-mint never installed`);
    }
    // (c) No later choice: the re-mint installs as before.
    await h.accounts.activate(kid);
    h.upstream.accessTokens.clear();
    assert.deepEqual(await h.accounts.reauthenticate(), { ok: true }, '(c) in');
    assert.equal(h.accounts.getState().activeProfileKey, kid);
  } finally { await h.close(); }
});

// The OTHER order of "a LATE 200 never replaces the user's LATER choice … (1)" (every held-answer case runs in BOTH orders) — there
// the Kid's late 200 lands
// AFTER the later choice was installed; here BEFORE its commit, while the Parent's activation is still out: the later choice already
// began, so the Kid's 200 installs nothing (`superseded`) and the access in place stays as it was until the Parent's own answer.
test('a LATE 200 never replaces a LATER choice — the other order: the Kid\'s late 200 lands while the Parent\'s activation (the later choice) is still OUT — superseded, nothing installed (Alice\'s access as it was); then the Parent in', async () => {
  const h = await createHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
    const parent = find('Parent').key;
    const kid = find('Kid').key;
    const mints = () => h.upstream.requests.filter(r => r.path === '/api/media/v1/auth/token').length;
    const arrived = async (count) => { for (let i = 0; i < 400 && mints() < count; i++) await sleep(5); assert.ok(mints() >= count, 'the held mint reached the server'); };
    h.upstream.setPin(11, null);
    await h.accounts.signIn({ username: 'alice', password: 'alice-password', remember: true });
    const alice = find('Alice').key;
    const before = h.accounts.context();
    const from = mints();
    const slowKid = holdNextMint(h);
    const asked = h.accounts.activate(kid).then(() => 'in', error => error?.code ?? 'error');
    await arrived(from + 1);
    const slowParent = holdNextMint(h);
    const chosen = h.accounts.activate(parent).then(() => 'in', error => error?.code ?? 'error');
    await arrived(from + 2);
    slowKid.release(); // the Kid's 200 BEFORE the Parent's commit
    assert.equal(await asked, 'superseded', 'the Kid\'s late 200 before the later choice\'s commit: superseded');
    assert.equal(h.accounts.getState().activeProfileKey, alice, 'nothing installed: the access in place as it was');
    assert.equal(h.accounts.context().accessToken, before.accessToken);
    slowParent.release();
    assert.equal(await chosen, 'in');
    assert.equal(h.accounts.getState().activeProfileKey, parent, 'then the Parent in');
  } finally { await h.close(); }
});

// A RENEWAL's re-mint (renewAccess → reauthenticate) is choice-bound too (the user's latest choice wins for reauthenticate as a whole). Its 200 under a later choice — the user picked
// the Kid while it was out — installs nothing (`superseded`); the profile in use keeps its dead token, and its next request's 401 (the
// renderer resumes its stream on that rejection) re-mints it by its own path outside a park. POSTs counted here (the fake revokes no token
// at a mint): the renewal + the Kid's ask + the Parent's own re-mint = 3; on the real server a 4th follows when the Parent's re-mint
// lands after the Kid's server mint (it ends the Kid's token: the Kid's own re-mint) — the worst case.
test('a renewal\'s re-mint under a later choice — superseded, nothing installed; the Parent\'s next request re-mints it (outside a park); then the Kid\'s ask is taken — 3 POSTs counted (renewal, ask, the Parent\'s own re-mint)', async () => {
  const h = await createHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
    const parent = find('Parent').key;
    const kid = find('Kid').key;
    h.upstream.setPin(11, null);
    await h.accounts.activate(parent);
    const mints = () => h.upstream.requests.filter(r => r.path === '/api/media/v1/auth/token').length;
    const arrived = async (count) => { for (let i = 0; i < 400 && mints() < count; i++) await sleep(5); assert.ok(mints() >= count, 'the held mint reached the server'); };
    h.upstream.accessTokens.clear(); // the Parent's token ended (an end that said nothing of a PIN)
    const from = mints();
    const slowRenewal = holdNextMint(h);
    const renewing = h.accounts.reauthenticate().then(v => v, e => e?.code ?? 'error');
    await arrived(from + 1);
    const slowAsk = holdNextMint(h);
    const asking = h.accounts.activate(kid, undefined, { hold: true }).then(v => v, e => e?.code ?? 'error');
    await arrived(from + 2);
    slowRenewal.release();
    assert.equal(await renewing, 'superseded', 'the renewal\'s 200 under the later choice: superseded');
    assert.equal(h.accounts.getState().activeProfileKey, parent, 'nothing installed: the Parent still in use (its token dead)');
    const me = await h.call('/api/media/v1/me'); // the renderer resumed the Parent's stream: its next request meets the dead token
    assert.equal(me.status, 200, 'the Parent re-minted by its own 401 path (no park yet: the Kid\'s ask is still out)');
    assert.equal(mints() - from, 3, 'renewal + ask + the Parent\'s own re-mint');
    slowAsk.release();
    const parked = await asking;
    assert.equal((await h.accounts.settleAsk(kid, true, parked?.parked ?? null))?.displayName, 'Kid', 'the Kid then taken');
    assert.equal(mints() - from, 3, 'no more in the fake (it revokes no token at a mint; the real server\'s 4th is the Kid\'s own re-mint)');
  } finally { await h.close(); }
});

// ---- Shell facts: activate's 403 pin_required writes the label, `pinSaid` (the server's own word kept on the access object) and
// `mintNotBefore` (no automatic re-mint during a 429's wait).

test('a PIN-less ask answered 403 pin_required writes the label — the profile\'s hasPin becomes true and is persisted (a restart reads it), so the next pick pads at ASK_WAIT_MS instead of a 15 s spinner; nothing is installed and the access in use stays', async () => {
  const h = await realStoreHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const kid = h.accounts.getState().profiles.find(p => p.displayName === 'Kid');
    const parent = h.accounts.getState().profiles.find(p => p.displayName === 'Parent');
    await h.accounts.activate(kid.key, '1234');
    assert.equal(h.accounts.getState().profiles.find(p => p.key === parent.key).hasPin, false, 'the label says no PIN');
    h.upstream.setPin(10, '5555'); // an admin sets the Parent's PIN (the label not told)
    const kidToken = h.accounts.context().accessToken;
    await assert.rejects(h.accounts.activate(parent.key, null, { hold: true }), { code: 'pin_required' });
    assert.equal(h.accounts.getState().profiles.find(p => p.key === parent.key).hasPin, true, 'the answer wrote the label');
    assert.equal(h.accounts.getState().activeProfileKey, kid.key, 'nothing installed: the Kid still in use');
    assert.equal(h.accounts.context().accessToken, kidToken);
    await h.quiet();
    await h.accounts.shutdown(2000); // (the label's write is not awaited by activate; a quit flushes the queue, auth.cjs shutdown)
    const restarted = createAccounts({ dataDir: h.dataDir, fetch, credentials: createCredentialStore({ directory: path.join(h.dataDir, 'credentials'), safeStorage: fakeSafeStorage() }) });
    await restarted.init();
    assert.equal(restarted.getState().profiles.find(p => p.key === parent.key).hasPin, true, 'persisted');
  } finally { await h.close(); }
});

test('pinSaid: the server\'s own `pinRequired: true` reaching a profile whose label ALREADY says PIN (notePinRequired\'s early return) — the dead token\'s next 401 asks for the PIN with 0 POST /auth/token and one auth-required', async () => {
  const h = await createHarness();
  try {
    await h.signInAlice();
    const alice = h.accounts.getState().profiles.find(p => p.displayName === 'Alice');
    h.upstream.setPin(1, '4321');
    h.upstream.expireAccessTokens();
    await h.accounts.activate(alice.key, '4321'); // the PIN take: the label says PIN from the server's answer
    assert.equal(h.accounts.getState().profiles.find(p => p.key === alice.key).hasPin, true, 'the label says PIN');
    const events = await scriptedEvents(h);
    h.upstream.setPin(1, '9876'); // the PIN changed: the server ends the profile's tokens and says pinRequired: true
    h.upstream.accessTokens.clear();
    events.write('session.ended', { sessionId: 'ps_alicesession02', reason: 'access', tokenRevoked: true, pinRequired: true });
    await sleep(50);
    const from = h.upstream.requests.length;
    assert.equal((await h.call('/api/media/v1/me')).status, 401);
    assert.equal(tokenAsks(h, from), 0, 'no PIN-less POST /auth/token bound to be refused (== 0)');
    assert.equal(authRequired(h).length, 1, 'one auth-required: the PIN pad');
    await events.end();
  } finally { await h.close(); }
});

test('an AUTOMATIC re-mint answered 429 (retryAfterSeconds 30) holds every automatic re-mint until the wait ends — a later 401 or a reauthenticate inside it sends 0 POST /auth/token (refused locally, too_many_attempts with the time left); after it, exactly 1', async () => {
  let mono = 1_000_000;
  const h = await createHarness({ accountsOptions: { monotonic: () => mono } });
  try {
    await h.signInAlice();
    const alice = h.accounts.getState().profiles.find(p => p.displayName === 'Alice');
    let refuse = 1;
    scriptRoute(h, (req, url) => url.pathname === '/api/media/v1/auth/token' && req.method === 'POST' && refuse > 0, (req, res) => {
      refuse -= 1;
      res.writeHead(429, { 'Content-Type': 'application/json', 'Retry-After': '30', 'Cache-Control': 'no-store' });
      res.end(JSON.stringify({ error: 'too_many_attempts', message: 'Too many profile token requests from this device.', retryAfterSeconds: 30 }));
    });
    h.upstream.accessTokens.clear(); // the token ends (server)
    const from = h.upstream.requests.length;
    assert.notEqual((await h.call('/api/media/v1/me')).status, 200, 'the re-mint answered 429');
    assert.equal(tokenAsks(h, from), 1, 'the first automatic re-mint: 1 POST (== 1)');
    mono += 10_000; // 10 s into the 30 s wait
    const inWait = h.upstream.requests.length;
    const waitStatus = (await h.call('/api/media/v1/me')).status;
    const reauth = await h.accounts.reauthenticate().then(() => 'resolved', error => error.code);
    assert.equal(tokenAsks(h, inWait), 0, '0 POST /auth/token during the wait (== 0)');
    assert.notEqual(waitStatus, 200, 'no token inside the wait');
    assert.equal(reauth, 'too_many_attempts', 'reauthenticate refused locally with the time left');
    mono += 21_000; // the wait is over
    const after = h.upstream.requests.length;
    assert.equal((await h.call('/api/media/v1/me')).status, 200, 'after the wait: re-minted, the request answered');
    assert.equal(tokenAsks(h, after), 1, 'after the wait: exactly 1 POST (== 1)');
    assert.equal(h.accounts.getState().activeProfileKey, alice.key);
  } finally { await h.close(); }
});

// ---- A LEFT activation's 401 keeps the in-use access; `latest` and the leave (a new choice) in settleAsk; the access identity (an
// answer for a replaced access object changes nothing).

/** Holds the next POST /auth/token until answer(status, body) — the server's answer the case decides — or answer(null): the fake's
 *  own answer. */
function holdNextMintFor(h) {
  let decide;
  const decided = new Promise(resolve => { decide = resolve; });
  let armed = true;
  const live = h.upstream.options.override;
  h.upstream.options.override = (req, res, url) => {
    if (armed && url.pathname === '/api/media/v1/auth/token' && req.method === 'POST') {
      armed = false;
      return decided.then(answer => {
        if (!answer) return false;
        res.writeHead(answer.status, { 'Content-Type': 'application/json', 'Cache-Control': 'no-store' });
        res.end(JSON.stringify(answer.body));
        return true;
      });
    }
    return live ? live(req, res, url) : false;
  };
  return { answer: (status, body = {}) => decide(status === null ? null : { status, body }) };
}

test('a LEFT activation\'s 401 keeps the in-use access of the same sign-in — the sign-in\'s facts stand (forgotten), nothing emitted, its token still served; a CURRENT activation\'s 401 still ends it (the activation\'s own needs_auth is the landing)', async () => {
  const h = await createHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
    const parent = find('Parent').key;
    const kid = find('Kid').key;
    h.upstream.setPin(11, null); // the Kid asks PIN-less
    await h.accounts.activate(parent);
    // LEFT: the Kid asked (its POST out), the user left it (the renderer's drop: Back), then the device's sign-in ended → its 401.
    let from = h.upstream.requests.length;
    let slow = holdNextMintFor(h);
    let asking = h.accounts.activate(kid, null, { hold: true });
    await until(() => tokenAsks(h, from) === 1, 'the Kid\'s POST out');
    await h.accounts.settleAsk(kid, false, null);
    let required = authRequired(h).length;
    slow.answer(401, { error: 'unauthorized', message: 'Sign in again.' });
    await assert.rejects(asking, { code: 'needs_auth' });
    await h.quiet();
    assert.equal(h.accounts.getState().activeProfileKey, parent, 'a LEFT activation\'s 401 keeps the in-use access');
    assert.ok(h.accounts.context().accessToken, 'its token still served (its own next 401 meets the end)');
    assert.equal(authRequired(h).length, required, 'nothing emitted for it');
    assert.equal(find('Kid').remembered, false, 'the facts stand: the sign-in forgotten');
    // CURRENT: signed in again; the Kid asked and NOT left; the device's sign-in ended → its 401 ends the same-login access.
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    await h.accounts.activate(parent);
    from = h.upstream.requests.length;
    slow = holdNextMintFor(h);
    asking = h.accounts.activate(kid, null, { hold: true });
    await until(() => tokenAsks(h, from) === 1, 'the Kid\'s POST out (current)');
    slow.answer(401, { error: 'unauthorized', message: 'Sign in again.' });
    await assert.rejects(asking, { code: 'needs_auth' });
    await h.quiet();
    assert.equal(h.accounts.getState().activeProfileKey, null, 'a CURRENT activation\'s 401 ends the same-login access');
  } finally { await h.close(); }
});

test('the renderer\'s drop of the LATEST ask (settleAsk(K, false, null), a leave) is a new choice of the user\'s — that ask\'s late 200 installs and parks nothing (superseded) and the in-use access stays; a LEFT ask\'s named-park drop that lands after a re-pick\'s activate never bumps the re-pick', async () => {
  const h = await createHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
    const parent = find('Parent').key;
    const kid = find('Kid').key;
    h.upstream.setPin(11, null);
    await h.accounts.activate(parent);
    const from = h.upstream.requests.length;
    const slow = holdNextMintFor(h);
    const asking = h.accounts.activate(kid, null, { hold: true });
    await until(() => tokenAsks(h, from) === 1, 'the Kid\'s POST out');
    await h.accounts.settleAsk(kid, false, null); // the leave reaches the shell: a new choice
    slow.answer(null); // the server mints the Kid: 200
    const late = await asking.then(value => value, error => error);
    assert.equal(late?.code, 'superseded', 'the left ask\'s late 200 is no longer the user\'s choice (nothing parked)');
    await assert.rejects(h.accounts.settleAsk(kid, true, late?.parked ?? null), { code: 'superseded' }, 'and nothing can take it');
    assert.equal(h.accounts.getState().activeProfileKey, parent, 'the in-use access stays');
    // The park's identity with the leave: ask 1 parked, the re-pick (ask 2) parked, ask 1's late named drop → ask 2 still takes.
    const first = await h.accounts.activate(kid, undefined, { hold: true });
    const second = await h.accounts.activate(kid, undefined, { hold: true });
    await h.accounts.settleAsk(kid, false, first?.parked ?? null);
    assert.equal((await h.accounts.settleAsk(kid, true, second?.parked ?? null))?.displayName, 'Kid', 'the re-pick taken (the leave\'s park guard)');
  } finally { await h.close(); }
});

test('an in-flight PIN-less re-mint\'s answer for a REPLACED access object changes nothing — a same-profile PIN take (a new object, the generation kept) lands while the re-mint is out, then the re-mint answers 403 pin_required: the PIN-verified access stays, no auth-required; the other order (the 403 first) ends the access it was asked for, and the PIN take then installs', async () => {
  for (const order of ['take-first', '403-first']) {
    const h = await createHarness();
    try {
      await h.signInAlice();
      const alice = h.accounts.getState().profiles.find(p => p.displayName === 'Alice').key;
      h.upstream.setPin(1, '4321');
      h.upstream.accessTokens.clear(); // the PIN set: the server ends the profile's tokens (the label not told)
      const from = h.upstream.requests.length;
      const slow = holdNextMintFor(h);
      const request = h.call('/api/media/v1/me'); // meets 401 → the PIN-less re-mint (the label says no PIN)
      await until(() => tokenAsks(h, from) === 1, 'the re-mint out');
      const required = authRequired(h).length;
      if (order === 'take-first') {
        await h.accounts.activate(alice, '4321'); // the user's PIN: 200 → a new access object, same generation
        const token = h.accounts.context().accessToken;
        slow.answer(403, { error: 'pin_required', message: 'Enter the PIN for this profile.' });
        await request;
        await h.quiet();
        assert.equal(h.accounts.getState().activeProfileKey, alice, `${order}: the stale answer ended nothing`);
        assert.equal(h.accounts.context().accessToken, token, `${order}: the PIN-verified token stays`);
        assert.equal(authRequired(h).length, required, `${order}: no auth-required`);
        assert.equal((await h.call('/api/media/v1/me')).status, 200, `${order}: the access works`);
      } else {
        slow.answer(403, { error: 'pin_required', message: 'Enter the PIN for this profile.' });
        await request;
        await h.quiet();
        assert.equal(h.accounts.getState().activeProfileKey, null, `${order}: the re-mint's own access ended`);
        assert.equal(authRequired(h).length, required + 1, `${order}: one auth-required (the PIN pad)`);
        await h.accounts.activate(alice, '4321');
        assert.equal(h.accounts.getState().activeProfileKey, alice, `${order}: the PIN take installs`);
        assert.equal((await h.call('/api/media/v1/me')).status, 200, `${order}: the access works`);
      }
    } finally { await h.close(); }
  }
});

// ---- leaveSwitch() (closes nothing yet) and rendererReset() (a new choice, and the park dropped; no window yet).

test('leaveSwitch closes nothing yet — with an access it answers { key: the in-use profile, held: true, outcome: \'none\' }, with none { key: null, held: false, outcome: \'none\' }; it ends nothing, emits nothing and moves no choice (an ask out stays the user\'s: its 200 still parks and can be taken)', async () => {
  const h = await createHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
    const parent = find('Parent').key;
    const kid = find('Kid').key;
    h.upstream.setPin(11, null);
    await h.accounts.activate(parent);
    const required = authRequired(h).length;
    assert.deepEqual(await h.accounts.leaveSwitch(), { key: parent, held: true, outcome: 'none' });
    const from = h.upstream.requests.length;
    const slow = holdNextMintFor(h);
    const asking = h.accounts.activate(kid, null, { hold: true });
    await until(() => tokenAsks(h, from) === 1, 'the Kid\'s POST out');
    assert.deepEqual(await h.accounts.leaveSwitch(), { key: parent, held: true, outcome: 'none' }, 'nothing closed: the Parent still held');
    slow.answer(null);
    const parked = await asking;
    assert.equal(typeof parked?.parked, 'number', 'no choice moved: the ask\'s 200 still parks');
    assert.equal((await h.accounts.settleAsk(kid, true, parked.parked))?.displayName, 'Kid', 'and is taken');
    assert.equal(authRequired(h).length, required, 'nothing emitted');
    await h.accounts.signOut(kid);
    assert.deepEqual(await h.accounts.leaveSwitch(), { key: null, held: false, outcome: 'none' }, 'no access');
  } finally { await h.close(); }
});

test('rendererReset: a renderer reset is a leave of everything — a parked 200 is dropped (nothing can take it); an activation out across the reset (at the start and again at the commit) is no longer the user\'s: its 200 installs and parks nothing (superseded) and its 401 keeps the in-use access; nothing is emitted', async () => {
  const h = await createHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
    const parent = find('Parent').key;
    const kid = find('Kid').key;
    h.upstream.setPin(11, null);
    await h.accounts.activate(parent);
    const required = authRequired(h).length;
    // (a) a park: the page that asked is gone.
    const parked = await h.accounts.activate(kid, null, { hold: true });
    h.accounts.rendererReset(); // did-start-navigation
    await assert.rejects(h.accounts.settleAsk(kid, true, parked?.parked ?? null), { code: 'superseded' }, 'the park dropped');
    assert.equal(h.accounts.getState().activeProfileKey, parent);
    // (b) an activation out across the start and the commit: its 200.
    let from = h.upstream.requests.length;
    let slow = holdNextMintFor(h);
    let asking = h.accounts.activate(kid, null, { hold: true });
    await until(() => tokenAsks(h, from) === 1, 'the old page\'s ask out');
    h.accounts.rendererReset(); // did-start-navigation
    h.accounts.rendererReset(); // did-navigate (the commit)
    slow.answer(null);
    await assert.rejects(asking, { code: 'superseded' }, 'its 200 installs and parks nothing');
    assert.equal(h.accounts.getState().activeProfileKey, parent);
    // (c) the old page's ask meets the device's end: its 401 keeps the in-use access (a dead page's 401 never deactivates it).
    from = h.upstream.requests.length;
    slow = holdNextMintFor(h);
    asking = h.accounts.activate(kid, null, { hold: true });
    await until(() => tokenAsks(h, from) === 1, 'the old page\'s ask out (b)');
    h.accounts.rendererReset();
    slow.answer(401, { error: 'unauthorized', message: 'Sign in again.' });
    await assert.rejects(asking, { code: 'needs_auth' });
    await h.quiet();
    assert.equal(h.accounts.getState().activeProfileKey, parent, 'a dead page\'s 401 keeps the in-use access');
    assert.equal(authRequired(h).length, required, 'nothing emitted');
  } finally { await h.close(); }
});

// ---- The 429 wait never gates the user's asks or PINs; the access identity's join guard; the label written for a LEFT activation;
// a 429 sets the wait whatever the access object or generation; the label's persist failure never replaces the 403 pin_required.

test('the 429 wait never gates the user (automatic re-mints only, refreshActive; never the user\'s asks or PINs): inside an automatic re-mint\'s 429 wait, a PIN-less ask sends exactly 1 POST /auth/token (parked) and a PIN activate of a PIN profile sends exactly 1 and installs — a PIN pad is never a dead end for the Retry-After', async () => {
  let mono = 1_000_000;
  const h = await createHarness({ accountsOptions: { monotonic: () => mono } });
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    await h.accounts.signIn({ username: 'alice', password: 'alice-password', remember: true });
    const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
    const parent = find('Parent').key;
    const alice = find('Alice').key;
    const kid = find('Kid').key;
    await h.accounts.activate(parent);
    let refuse = 1;
    scriptRoute(h, (req, url) => url.pathname === '/api/media/v1/auth/token' && req.method === 'POST' && refuse > 0, (req, res) => {
      refuse -= 1;
      res.writeHead(429, { 'Content-Type': 'application/json', 'Retry-After': '30', 'Cache-Control': 'no-store' });
      res.end(JSON.stringify({ error: 'too_many_attempts', message: 'Too many profile token requests from this device.', retryAfterSeconds: 30 }));
    });
    h.upstream.accessTokens.clear(); // the Parent's token ends (server)
    let from = h.upstream.requests.length;
    assert.notEqual((await h.call('/api/media/v1/me')).status, 200, 'the automatic re-mint answered 429');
    assert.equal(tokenAsks(h, from), 1, 'the automatic re-mint: 1 POST (== 1)');
    mono += 10_000; // 10 s into the 30 s wait
    from = h.upstream.requests.length;
    const asked = await h.accounts.activate(alice, null, { hold: true });
    assert.equal(tokenAsks(h, from), 1, 'a PIN-less ask inside the wait sends exactly 1 POST (== 1)');
    assert.equal(typeof asked?.parked, 'number', 'its 200 parked');
    await h.accounts.settleAsk(alice, false, asked.parked);
    from = h.upstream.requests.length;
    await h.accounts.activate(kid, '1234');
    assert.equal(tokenAsks(h, from), 1, 'a PIN activate inside the wait sends exactly 1 POST (== 1)');
    assert.equal(h.accounts.getState().activeProfileKey, kid, 'the PIN take installs');
    assert.equal((await h.call('/api/media/v1/me')).status, 200, 'the PIN-verified access works');
  } finally { await h.close(); }
});

test('the access identity\'s join guard (auth.cjs refreshActive\'s first line): a request of the NEW access object while the replaced object\'s re-mint is still out never joins that flight — the new object\'s own re-mint (reauthenticate after the PIN was removed) sends exactly 1 POST /auth/token at once and installs; the stale flight\'s later answer changes nothing', async () => {
  const h = await createHarness();
  let slow = null;
  try {
    await h.signInAlice();
    const alice = h.accounts.getState().profiles.find(p => p.displayName === 'Alice').key;
    h.upstream.setPin(1, '4321');
    h.upstream.accessTokens.clear(); // the PIN set: the server ends the profile's tokens (the label not told)
    let from = h.upstream.requests.length;
    slow = holdNextMintFor(h);
    const stale = h.call('/api/media/v1/me'); // meets 401 → the PIN-less re-mint of the FIRST object (held)
    await until(() => tokenAsks(h, from) === 1, 'the first object\'s re-mint out');
    await h.accounts.activate(alice, '4321'); // the user's PIN: a new access object, the generation kept
    h.upstream.setPin(1, null); // an admin removes the PIN; the new object's token ends (server)
    h.upstream.accessTokens.clear();
    from = h.upstream.requests.length;
    const renewing = h.accounts.reauthenticate().then(value => ({ value }), error => ({ code: error.code }));
    await until(() => tokenAsks(h, from) >= 1, 'the new object\'s own re-mint', 1000).catch(() => {});
    assert.equal(tokenAsks(h, from), 1, 'the new object\'s re-mint is its own POST (== 1), never a join of the replaced object\'s flight');
    const renewed = await renewing;
    assert.equal(renewed.value?.ok, true, 'the new object\'s re-mint installs');
    assert.equal((await h.call('/api/media/v1/me')).status, 200, 'the access works');
    const token = h.accounts.context().accessToken;
    slow.answer(403, { error: 'pin_required', message: 'Enter the PIN for this profile.' });
    slow = null;
    await stale;
    await h.quiet();
    assert.equal(h.accounts.getState().activeProfileKey, alice, 'the stale answer ended nothing');
    assert.equal(h.accounts.context().accessToken, token, 'and replaced nothing');
  } finally { if (slow) slow.answer(null); await h.close(); }
});

test('the label is written for a LEFT activation too: an ask the user left (the drop) answered 403 pin_required still writes the label and persists it — the next pick pads at ASK_WAIT_MS', async () => {
  const h = await realStoreHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
    const parent = find('Parent').key;
    const kid = find('Kid').key;
    await h.accounts.activate(kid, '1234');
    h.upstream.setPin(10, '5555'); // an admin sets the Parent's PIN (the label not told)
    const from = h.upstream.requests.length;
    const slow = holdNextMintFor(h);
    const asking = h.accounts.activate(parent, null, { hold: true });
    await until(() => tokenAsks(h, from) === 1, 'the Parent\'s POST out');
    await h.accounts.settleAsk(parent, false, null); // the user left it (a new choice)
    slow.answer(null); // the server: 403 pin_required
    await assert.rejects(asking, { code: 'pin_required' });
    assert.equal(find('Parent').hasPin, true, 'the LEFT ask\'s answer wrote the label');
    assert.equal(h.accounts.getState().activeProfileKey, kid, 'nothing installed');
    await h.quiet();
    await h.accounts.shutdown(2000); // (the label's write is not awaited by activate; a quit flushes the queue)
    const restarted = createAccounts({ dataDir: h.dataDir, fetch, credentials: createCredentialStore({ directory: path.join(h.dataDir, 'credentials'), safeStorage: fakeSafeStorage() }) });
    await restarted.init();
    assert.equal(restarted.getState().profiles.find(p => p.key === parent).hasPin, true, 'persisted');
  } finally { await h.close(); }
});

// (The wait is PER LOGIN — the server's bucket is one PlayerDevice row per sign-in (PlayerAccountService) — so the family's stale 429
// holds nothing of Alice's sign-in; the same-login leg is the case "the 429 wait is per login, SAME sign-in" below.)
test('the 429 wait is per login, cross-login leg (the server\'s bucket is one device row per sign-in, PlayerAccountService): the family sign-in\'s automatic re-mint answered 429 AFTER the user chose Alice (another sign-in) sets the FAMILY\'s wait only — Alice\'s automatic re-mint inside it sends exactly 1 POST /auth/token (her own bucket)', async () => {
  let mono = 1_000_000;
  const h = await createHarness({ accountsOptions: { monotonic: () => mono } });
  let slow = null;
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    await h.accounts.signIn({ username: 'alice', password: 'alice-password', remember: true });
    const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
    const parent = find('Parent').key;
    const alice = find('Alice').key;
    await h.accounts.activate(parent);
    h.upstream.accessTokens.clear(); // the Parent's token ends (server)
    let from = h.upstream.requests.length;
    slow = holdNextMintFor(h);
    const stale = h.call('/api/media/v1/me'); // the Parent's automatic re-mint (held)
    await until(() => tokenAsks(h, from) === 1, 'the Parent\'s re-mint out');
    await h.accounts.activate(alice); // the user chooses Alice: a new generation
    assert.equal(h.accounts.getState().activeProfileKey, alice);
    slow.answer(429, { error: 'too_many_attempts', message: 'Too many profile token requests from this device.', retryAfterSeconds: 30 });
    slow = null;
    await stale;
    await h.quiet();
    mono += 10_000; // inside the FAMILY's wait
    h.upstream.accessTokens.clear(); // Alice's token ends (server)
    from = h.upstream.requests.length;
    assert.equal((await h.call('/api/media/v1/me')).status, 200, 'Alice re-minted inside the family\'s wait (her own sign-in\'s bucket)');
    assert.equal(tokenAsks(h, from), 1, 'the family\'s 429 holds nothing of Alice\'s sign-in — exactly 1 POST (== 1)');
  } finally { if (slow) slow.answer(null); await h.close(); }
});

test('the label\'s persist failure never replaces the answer (its write is not awaited; the awaited writers are the label writer cases below): a PIN-less ask answered 403 pin_required while the state file cannot be written still rejects pin_required (the pick opens the PIN pad, not "Couldn\'t switch"), and the label is set in memory', async () => {
  const h = await realStoreHarness();
  const stateFile = path.join(h.dataDir, 'accounts.json');
  let blocked = false;
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
    const parent = find('Parent').key;
    const kid = find('Kid').key;
    await h.accounts.activate(kid, '1234');
    h.upstream.setPin(10, '5555'); // an admin sets the Parent's PIN (the label not told)
    await h.quiet();
    // The disk refuses the write: the state file's path is a non-empty directory, so the atomic rename fails.
    await fs.rm(stateFile, { force: true });
    await fs.mkdir(path.join(stateFile, 'blocked'), { recursive: true });
    blocked = true;
    const answer = await h.accounts.activate(parent, null, { hold: true }).then(() => null, error => error);
    assert.equal(answer?.code, 'pin_required', `the server's 403 pin_required is the answer (got ${answer?.code ?? answer})`);
    assert.equal(find('Parent').hasPin, true, 'the label is set in memory');
    assert.equal(h.accounts.getState().activeProfileKey, kid, 'nothing installed');
    await h.quiet();
  } finally {
    if (blocked) await fs.rm(stateFile, { recursive: true, force: true });
    await h.close();
  }
});

// ---- The 429 wait is PER LOGIN: set by ANY 429 from POST /auth/token on that login — refreshActive, renewPin, activate — it never
// shrinks (max(old, now + Retry-After, or a default when absent)) and gates ONLY automatic re-mints. And no label writer's failed
// write replaces a server answer or is an unhandled rejection.

const TOO_MANY = { error: 'too_many_attempts', message: 'Too many profile token requests from this device. Wait a moment and try again.' };

async function familyPinLess(mono) {
  const h = await createHarness({ accountsOptions: { monotonic: () => mono.now } });
  await h.accounts.connect(h.upstream.url);
  h.upstream.setPin(11, null); // the Kid PIN-less: its automatic re-mint POSTs (a PIN-labelled profile's sends 0 anyway — never a vacuous 0)
  await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
  const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
  assert.equal(find('Kid').hasPin, false, 'the Kid is PIN-less');
  return { h, parent: find('Parent').key, kid: find('Kid').key };
}

/** The in-use profile's token ends (server) and its next request meets the 401: the automatic re-mint's POSTs counted. */
async function inUseRemint(h) {
  h.upstream.accessTokens.clear();
  const from = h.upstream.requests.length;
  const status = (await h.call('/api/media/v1/me')).status;
  return { status, posts: tokenAsks(h, from) };
}

test('the 429 wait is per login, SAME sign-in (a stale 429): the Parent\'s automatic re-mint answered 429 (retryAfterSeconds 30) AFTER the user chose the Kid of the SAME family sign-in sets that sign-in\'s wait — the Kid\'s automatic re-mint inside it sends 0 POST /auth/token; after it, exactly 1', async () => {
  const mono = { now: 1_000_000 };
  const { h, parent, kid } = await familyPinLess(mono);
  let slow = null;
  try {
    await h.accounts.activate(parent);
    h.upstream.accessTokens.clear(); // the Parent's token ends (server)
    const from = h.upstream.requests.length;
    slow = holdNextMintFor(h);
    const stale = h.call('/api/media/v1/me'); // the Parent's automatic re-mint (held)
    await until(() => tokenAsks(h, from) === 1, 'the Parent\'s re-mint out');
    await h.accounts.activate(kid); // the user chooses the Kid: the same sign-in, a new generation
    slow.answer(429, { ...TOO_MANY, retryAfterSeconds: 30 });
    slow = null;
    await stale;
    await h.quiet();
    mono.now += 10_000;
    const inside = await inUseRemint(h);
    assert.notEqual(inside.status, 200, 'no token inside the wait');
    assert.equal(inside.posts, 0, 'the family sign-in\'s wait holds the Kid\'s automatic re-mint (== 0)');
    mono.now += 21_000;
    const after = await inUseRemint(h);
    assert.equal(after.status, 200, 'after the wait: re-minted');
    assert.equal(after.posts, 1, 'after the wait: exactly 1 POST (== 1)');
  } finally { if (slow) slow.answer(null); await h.close(); }
});

test('a user\'s ask answered 429 sets its sign-in\'s wait, and the user is never gated (ANY 429 from POST /auth/token on that login sets it, activate\'s too; it never gates the user\'s asks or PINs): the Kid\'s ask answered 429 (30 s) — the Parent\'s automatic re-mint inside it sends 0 POST; a second ask inside it sends exactly 1; after the wait the re-mint sends 1', async () => {
  const mono = { now: 1_000_000 };
  const { h, parent, kid } = await familyPinLess(mono);
  let slow = null;
  try {
    await h.accounts.activate(parent);
    let from = h.upstream.requests.length;
    slow = holdNextMintFor(h);
    const asking = h.accounts.activate(kid, null, { hold: true });
    await until(() => tokenAsks(h, from) === 1, 'the Kid\'s ask out');
    slow.answer(429, { ...TOO_MANY, retryAfterSeconds: 30 });
    slow = null;
    await assert.rejects(asking, { code: 'too_many_attempts' });
    assert.equal(h.accounts.getState().activeProfileKey, parent, 'nothing installed');
    mono.now += 10_000;
    const inside = await inUseRemint(h);
    assert.notEqual(inside.status, 200, 'no token inside the wait');
    assert.equal(inside.posts, 0, 'the ask\'s 429 set the family sign-in\'s wait — the Parent\'s automatic re-mint sends 0 (== 0)');
    from = h.upstream.requests.length;
    const again = await h.accounts.activate(kid, null, { hold: true });
    assert.equal(tokenAsks(h, from), 1, 'the user\'s ask inside the wait is never gated (== 1)');
    assert.equal(typeof again.parked, 'number', 'the ask parked');
    await h.accounts.settleAsk(kid, false, again.parked);
    mono.now += 21_000;
    from = h.upstream.requests.length;
    assert.equal((await h.call('/api/media/v1/me')).status, 200, 'after the wait: re-minted');
    assert.equal(tokenAsks(h, from), 1, 'after the wait: exactly 1 POST (== 1)');
  } finally { if (slow) slow.answer(null); await h.close(); }
});

test('a renewal answered 429 sets its sign-in\'s wait (refreshActive, renewPin and activate alike): the playing Kid\'s renewal answered 429 (30 s), the user then picks the Parent of the same sign-in (exactly 1 POST: never gated) — the Parent\'s automatic re-mint inside the wait sends 0 POST; after it, exactly 1', async () => {
  const clocks = deviceClocks();
  const h = await clockedHarness(clocks, 150_000);
  try {
    await pinProfilePlaying(h); // the family sign-in; the Kid (PIN) playing
    let spent = 0;
    scriptRoute(h, (req, url) => url.pathname === '/api/media/v1/auth/token' && req.method === 'POST' && spent === 0, (req, res) => {
      spent += 1;
      res.writeHead(429, { 'Content-Type': 'application/json', 'Retry-After': '30' });
      res.end(JSON.stringify({ ...TOO_MANY, retryAfterSeconds: 30 }));
    });
    await clocks.pass(91_000);
    assert.equal(spent, 1, 'the renewal at expiresAt − 60 s met the budget (429, 30 s)');
    const parent = h.accounts.getState().profiles.find(p => p.displayName === 'Parent').key;
    let from = h.upstream.requests.length;
    await h.accounts.activate(parent); // the user's pick inside the wait
    assert.equal(tokenAsks(h, from), 1, 'the user\'s pick is never gated (== 1)');
    await clocks.pass(10_000);
    h.upstream.accessTokens.clear(); // the Parent's token ends (server)
    from = h.upstream.requests.length;
    assert.notEqual((await h.call('/api/media/v1/me')).status, 200, 'no token inside the wait');
    assert.equal(tokenAsks(h, from), 0, 'the renewal\'s 429 set the family sign-in\'s wait — the Parent\'s automatic re-mint sends 0 (== 0)');
    await clocks.pass(21_000);
    from = h.upstream.requests.length;
    assert.equal((await h.call('/api/media/v1/me')).status, 200, 'after the wait: re-minted');
    assert.equal(tokenAsks(h, from), 1, 'after the wait: exactly 1 POST (== 1)');
  } finally { await h.close(); }
});

test('the 429 wait never shrinks, both orders (the new wait is max(old, now + Retry-After, or a default when absent)): the Kid\'s automatic re-mint answered 429 (30 s) and the Parent\'s STALE one answered 429 with no Retry-After, in either order — 10 s later (past the default, inside the 30 s) the Kid\'s automatic re-mint sends 0 POST; after the 30 s, exactly 1', async () => {
  for (const order of ['long-first', 'short-first']) {
    const mono = { now: 1_000_000 };
    const { h, parent, kid } = await familyPinLess(mono);
    const held = [];
    try {
      await h.accounts.activate(parent);
      h.upstream.accessTokens.clear();
      const from = h.upstream.requests.length;
      const slowA = holdNextMintFor(h); held.push(slowA);
      const a = h.call('/api/media/v1/me'); // the Parent's automatic re-mint (flight A, held)
      await until(() => tokenAsks(h, from) === 1, `${order}: flight A out`);
      await h.accounts.activate(kid); // the user picks the Kid (the same sign-in): its own POST, not held
      h.upstream.accessTokens.clear();
      const slowB = holdNextMintFor(h); held.push(slowB);
      const b = h.call('/api/media/v1/me'); // the Kid's automatic re-mint (flight B, held)
      await until(() => tokenAsks(h, from) === 3, `${order}: flight B out`);
      if (order === 'long-first') {
        slowB.answer(429, { ...TOO_MANY, retryAfterSeconds: 30 }); await b;
        slowA.answer(429, { ...TOO_MANY }); await a; // no Retry-After (a reverse proxy's 429): the default — never shorter than the wait set
      } else {
        slowA.answer(429, { ...TOO_MANY }); await a;
        slowB.answer(429, { ...TOO_MANY, retryAfterSeconds: 30 }); await b;
      }
      held.length = 0;
      await h.quiet();
      mono.now += 10_000;
      const inside = await inUseRemint(h);
      assert.notEqual(inside.status, 200, `${order}: no token inside the wait`);
      assert.equal(inside.posts, 0, `${order}: the 30 s wait never shrinks to the stale 429's default — 0 POST at +10 s (== 0)`);
      mono.now += 21_000;
      const after = await inUseRemint(h);
      assert.equal(after.status, 200, `${order}: after the wait: re-minted`);
      assert.equal(after.posts, 1, `${order}: after the wait: exactly 1 POST (== 1)`);
    } finally { for (const s of held) s.answer(null); await h.close(); }
  }
});

test('a 429 with no Retry-After still sets a wait — the default: the Parent\'s automatic re-mint answered 429 with neither retryAfterSeconds nor a Retry-After header — 2 s later its next automatic re-mint sends 0 POST; 6 s later, exactly 1', async () => {
  const mono = { now: 1_000_000 };
  const { h, parent } = await familyPinLess(mono);
  let slow = null;
  try {
    await h.accounts.activate(parent);
    h.upstream.accessTokens.clear();
    const from = h.upstream.requests.length;
    slow = holdNextMintFor(h);
    const first = h.call('/api/media/v1/me');
    await until(() => tokenAsks(h, from) === 1, 'the re-mint out');
    slow.answer(429, { ...TOO_MANY });
    slow = null;
    await first;
    await h.quiet();
    mono.now += 2_000;
    const inside = await inUseRemint(h);
    assert.notEqual(inside.status, 200, 'no token inside the default wait');
    assert.equal(inside.posts, 0, 'a 429 with no Retry-After sets the default wait — 0 POST 2 s later (== 0)');
    mono.now += 4_000;
    const after = await inUseRemint(h);
    assert.equal(after.status, 200, 'after the default wait: re-minted');
    assert.equal(after.posts, 1, 'after the default wait: exactly 1 POST (== 1)');
  } finally { if (slow) slow.answer(null); await h.close(); }
});

/** The state file cannot be written: its path is a non-empty directory, so the atomic rename fails. */
async function blockStateFile(h) {
  const stateFile = path.join(h.dataDir, 'accounts.json');
  await fs.rm(stateFile, { force: true });
  await fs.mkdir(path.join(stateFile, 'blocked'), { recursive: true });
  return async () => { await fs.rm(stateFile, { recursive: true, force: true }); };
}

test('a label writer\'s failed write never replaces the server\'s answer: an ask\'s parked 200: the PIN-less ask answered 200 while the state file cannot be written still resolves `parked` — its write error is not the answer', async () => {
  const h = await realStoreHarness();
  let unblock = null;
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    const find = name => h.accounts.getState().profiles.find(p => p.displayName === name);
    const parent = find('Parent').key;
    const kid = find('Kid').key;
    await h.accounts.activate(kid, '1234');
    await h.quiet();
    unblock = await blockStateFile(h);
    const answer = await h.accounts.activate(parent, null, { hold: true }).then(value => value, error => error);
    assert.equal(typeof answer?.parked, 'number', `the ask's 200 is the answer — parked (got ${answer?.code ?? JSON.stringify(answer)})`);
    assert.equal(h.accounts.getState().activeProfileKey, kid, 'nothing installed');
    await h.accounts.settleAsk(parent, false, answer.parked);
    await h.quiet();
  } finally {
    if (unblock) await unblock();
    await h.close();
  }
});

test('a label writer\'s failed write never replaces the server\'s answer: the re-mint\'s 403 pin_required: the in-use profile\'s PIN-less re-mint answered 403 pin_required while the state file cannot be written still ends in the PIN pad (auth-required once, the label learnt) — reauthenticate answers { ok: false }, not the write error', async () => {
  const h = await realStoreHarness();
  let unblock = null;
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'alice', password: 'alice-password', remember: true });
    const alice = h.accounts.getState().profiles.find(p => p.displayName === 'Alice');
    await h.accounts.activate(alice.key);
    await h.quiet();
    h.upstream.setPin(1, '4321'); // a PIN set on her since (the label not told)
    h.upstream.accessTokens.clear();
    unblock = await blockStateFile(h);
    const answer = await h.accounts.reauthenticate().then(value => value, error => error);
    assert.deepEqual(answer, { ok: false }, `the server's 403 pin_required is the answer (got ${answer?.code ?? JSON.stringify(answer)})`);
    assert.equal(h.events.filter(e => e.type === 'auth-required').length, 1, 'auth-required once: the PIN pad');
    assert.equal(h.accounts.getState().profiles.find(p => p.key === alice.key).hasPin, true, 'the label learnt (in memory)');
    await h.quiet();
  } finally {
    if (unblock) await unblock();
    await h.close();
  }
});

test('a label writer\'s failed write is never an unhandled rejection: a PIN-labelled in-use profile whose PIN was removed re-minted PIN-less (the label cleared, its write not awaited) while the state file cannot be written — reauthenticate answers { ok: true } and no unhandled rejection is raised', async () => {
  const h = await realStoreHarness();
  let unblock = null;
  const rejections = [];
  const onRejection = reason => { rejections.push(reason?.code ?? String(reason)); };
  process.on('unhandledRejection', onRejection);
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'alice', password: 'alice-password', remember: true });
    const alice = h.accounts.getState().profiles.find(p => p.displayName === 'Alice');
    h.upstream.setPin(1, '4321');
    await h.accounts.activate(alice.key, '4321');
    assert.equal(h.accounts.getState().profiles.find(p => p.key === alice.key).hasPin, true, 'a cached PIN');
    await h.quiet();
    h.upstream.setPin(1, null); // an admin removes her PIN (no word)
    h.upstream.accessTokens.clear();
    unblock = await blockStateFile(h);
    assert.deepEqual(await h.accounts.reauthenticate(), { ok: true }, 'the PIN-less re-mint installs');
    assert.equal(h.accounts.getState().profiles.find(p => p.key === alice.key).hasPin, false, 'the label cleared (in memory)');
    await h.quiet();
    await sleep(50); // a macrotask: an unhandled rejection is reported after the microtasks drain
    assert.deepEqual(rejections, [], 'no label writer\'s failed write is an unhandled rejection');
  } finally {
    process.off('unhandledRejection', onRejection);
    if (unblock) await unblock();
    await h.close();
  }
});

// ---- The per-login 429 wait: a successful sign-in of a login CLEARS that login's wait, since the server makes a new device row
// (PlayerAccountService: the bucket is one PlayerDevice row per sign-in). The wait is CAPPED at 5 minutes; a larger Retry-After is
// clamped ----
test('the 429 wait is cleared by a successful sign-in of that login: the Parent\'s automatic re-mint answered 429 (retryAfterSeconds 30); the user signs the same family login in again (a new device row) — 5 s later the automatic re-mint sends exactly 1 POST and installs', async () => {
  const mono = { now: 1_000_000 };
  const { h, parent } = await familyPinLess(mono);
  let slow = null;
  try {
    await h.accounts.activate(parent);
    h.upstream.accessTokens.clear();
    const from = h.upstream.requests.length;
    slow = holdNextMintFor(h);
    const first = h.call('/api/media/v1/me');
    await until(() => tokenAsks(h, from) === 1, 'the re-mint out');
    slow.answer(429, { ...TOO_MANY, retryAfterSeconds: 30 });
    slow = null;
    await first;
    await h.quiet();
    mono.now += 2_000;
    const inside = await inUseRemint(h);
    assert.equal(inside.posts, 0, 'the wait is set (== 0 POST 2 s after the 429): the case is not vacuous');
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
    await h.accounts.activate(parent);
    await h.quiet();
    mono.now += 3_000;
    const after = await inUseRemint(h);
    assert.equal(after.status, 200, 'the new sign-in cleared its login\'s wait — re-minted');
    assert.equal(after.posts, 1, 'exactly 1 POST after the new sign-in, inside the old 30 s wait (== 1)');
  } finally { if (slow) slow.answer(null); await h.close(); }
});

test('the 429 wait is capped at 5 minutes: a 429 with retryAfterSeconds 3600 (a misconfigured proxy) — 4 min later the automatic re-mint sends 0 POST; 5 min + 1 s later, exactly 1', async () => {
  const mono = { now: 1_000_000 };
  const { h, parent } = await familyPinLess(mono);
  let slow = null;
  try {
    await h.accounts.activate(parent);
    h.upstream.accessTokens.clear();
    const from = h.upstream.requests.length;
    slow = holdNextMintFor(h);
    const first = h.call('/api/media/v1/me');
    await until(() => tokenAsks(h, from) === 1, 'the re-mint out');
    slow.answer(429, { ...TOO_MANY, retryAfterSeconds: 3600 });
    slow = null;
    await first;
    await h.quiet();
    mono.now += 240_000;
    const inside = await inUseRemint(h);
    assert.notEqual(inside.status, 200, 'no token inside the capped wait');
    assert.equal(inside.posts, 0, '4 min after the 429, still inside the (capped) wait — 0 POST (== 0)');
    mono.now += 61_000;
    const after = await inUseRemint(h);
    assert.equal(after.status, 200, 'past 5 min the wait is over (clamped from 3600 s) — re-minted');
    assert.equal(after.posts, 1, 'exactly 1 POST past the 5-minute cap (== 1)');
  } finally { if (slow) slow.answer(null); await h.close(); }
});

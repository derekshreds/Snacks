'use strict';
// Wires the real accounts + proxy modules to a fake upstream using Node's fetch, so proxy and
// auth behaviour can be tested without Electron.

const { mkdtemp, rm } = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');
const { createFakeUpstream } = require('./upstream.cjs');
const { createAccounts } = require('../../electron/auth.cjs');
const { createProxy } = require('../../electron/proxy.cjs');

// In-memory stand-in for the safeStorage credential store.
function memoryCredentials(mode = 'keychain') {
  const files = new Map();
  return {
    files,
    mode: () => mode,
    async save(id, payload) { files.set(id, { ...payload }); },
    async load(id) { return files.get(id)?.refreshToken ?? null; },
    async remove(id) { files.delete(id); },
  };
}

async function createHarness({ limits, credentials = memoryCredentials(), media = null, dataDir, accountsOptions = {} } = {}) {
  const upstream = createFakeUpstream({ media });
  await upstream.start();
  const ownsDir = !dataDir;
  const directory = dataDir || await mkdtemp(path.join(os.tmpdir(), 'snacks-shell-test-'));
  const events = [];
  const fetchLog = [];
  let proxy = null;
  // Upstream requests not yet over (sent, or answered with a body still being read): quiet() waits for none — the state a
  // case's controlled clock needs before it moves on (never a guess at how long an answer takes).
  const pending = new Set();
  const settle = async () => { for (let i = 0; i < 3; i++) await new Promise(resolve => setImmediate(resolve)); };
  const loggingFetch = (url, init) => {
    fetchLog.push({ url, init });
    const entry = {};
    pending.add(entry);
    const done = () => pending.delete(entry);
    return fetch(url, init).then(response => {
      // No body, or an event stream (open for as long as the app runs): nothing more to wait for.
      if (!response.body || /^text\/event-stream/i.test(response.headers.get('content-type') || '')) { done(); return response; }
      // The body is over when it is read to its end, cancelled or fails.
      const reader = response.body.getReader();
      const body = new ReadableStream({
        async pull(controller) {
          try {
            const { done: end, value } = await reader.read();
            if (end) { done(); controller.close(); return; }
            controller.enqueue(value);
          } catch (error) { done(); controller.error(error); }
        },
        cancel(reason) { done(); return reader.cancel(reason); },
      });
      return new Response(body, { status: response.status, statusText: response.statusText, headers: response.headers });
    }, error => { done(); throw error; });
  };
  /** Resolves once no upstream request of the shell is in flight and what their answers started has run. */
  async function quiet(timeoutMs = 10_000) {
    const end = Date.now() + timeoutMs;
    for (;;) {
      await settle();
      if (pending.size === 0) {
        await settle();
        if (pending.size === 0) return;
      }
      if (Date.now() > end) throw new Error(`still ${pending.size} upstream request(s) in flight`);
      await new Promise(resolve => setTimeout(resolve, 2));
    }
  }
  const accounts = createAccounts({
    dataDir: directory,
    fetch: loggingFetch,
    credentials,
    emit: event => events.push(event),
    onDeactivate: reason => proxy && proxy.abortAll(reason),
    appVersion: '0.0.0-test',
    deviceName: 'Test device',
    platform: 'darwin',
    // A live session whose film is being watched (as main.cjs: the owner's decision — renew only while it
    // plays, a stall or another wait of the picture counting as playing; paused, the token ends and the PIN pad comes):
    // proxy.playing().
    hasLiveSession: () => Boolean(proxy && proxy.trackedSessions().length > 0) && proxy.playing(),
    hasSession: () => Boolean(proxy && proxy.trackedSessions().length > 0), // as main.cjs
    playbackEndsAt: () => (proxy ? proxy.endsAt() : null), // as main.cjs (capToRuntime)
    ...accountsOptions, // the device's clocks and timers (the PIN renewal cases)
  });
  proxy = createProxy({ fetch: loggingFetch, session: accounts, limits });
  await accounts.init();

  const call = (pathname, init = {}) => proxy.handle(new Request(`snacks://app${pathname}`, init));
  async function signInAlice() {
    await accounts.connect(upstream.url);
    return accounts.signIn({ username: 'alice', password: 'alice-password', remember: true });
  }
  return {
    upstream, accounts, proxy, call, events, fetchLog, credentials, dataDir: directory, signInAlice, quiet,
    get inFlight() { return pending.size; },
    async close() {
      // The state file's saves drained first (shutdown ends with the save queue), and once more after the directory is gone: a
      // save still on its way (a fire-and-forget persist — forgetToken after a 401 or an end, a re-list) recreated it in $TMPDIR
      // (that would leak a snacks-shell-test-* folder with an accounts.json past the shell tier).
      await accounts.shutdown(100).catch(() => {});
      await upstream.stop();
      if (ownsDir) {
        await rm(directory, { recursive: true, force: true });
        await new Promise((resolve) => setTimeout(resolve, 50));
        await rm(directory, { recursive: true, force: true });
      }
    },
  };
}

module.exports = { createHarness, memoryCredentials };

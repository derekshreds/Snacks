// Profile access hand-off (core/access.js), the activation-in-flight marker and the locked profile
// (core/session.js).
import test from 'node:test';
import assert from 'node:assert/strict';
import { createAccess } from '../../renderer/js/core/access.js';
import { session, phaseFor } from '../../renderer/js/core/session.js';

test('access: hold → restore / drop, a PIN hold stays a PIN hold until it ends', () => {
  const access = createAccess();
  const seen = [];
  access.on('hold', (pending) => seen.push(['hold', pending.pin]));
  access.on('restore', () => seen.push(['restore']));
  access.on('drop', () => seen.push(['drop']));
  assert.equal(access.pending, null);
  access.restore();
  // Restore is a broadcast the player alone decides on (player.js) — with nothing pending it still reaches the player (its
  // own `auth` hold, a pending the viewer's Resume cleared); pending stays null.
  assert.deepEqual(seen, [['restore']], 'a restore with nothing pending still emits restore, once');
  assert.equal(access.pending, null);
  seen.length = 0;
  access.hold({ pin: false });
  access.hold({ pin: true }); // the silent refresh met pin_required: the PIN pad took over
  access.hold({ pin: false });
  assert.deepEqual(access.pending, { pin: true });
  access.restore();
  assert.equal(access.pending, null);
  access.hold();
  access.drop();
  assert.equal(access.pending, null);
  assert.deepEqual(seen, [['hold', false], ['hold', true], ['hold', true], ['restore'], ['hold', false], ['drop']]);
});

test('session.activating names the profile an activate() in flight switches to', async () => {
  let release;
  const state = { server: { url: 'http://s', name: 'S' }, profiles: [{ key: 'p1', displayName: 'A' }, { key: 'p2', displayName: 'B', hasPin: true }], activeProfileKey: 'p1', platform: 'darwin', appVersion: 't' };
  globalThis.snacks = { shell: {
    getState: async () => structuredClone(state),
    activate: (key) => new Promise((resolve, reject) => {
      release = (ok) => {
        if (!ok) return reject(Object.assign(new Error('pin'), { code: 'pin_invalid' }));
        state.activeProfileKey = key;
        return resolve({ id: 2 });
      };
    }),
  } };
  try {
    await session.refresh();
    assert.equal(session.activating, null);
    const first = session.activate('p2', '0000');
    assert.equal(session.activating, 'p2');
    release(false);
    await assert.rejects(first);
    assert.equal(session.activating, null, 'cleared on failure');
    const second = session.activate('p2', '2468');
    assert.equal(session.activating, 'p2');
    release(true);
    await second;
    assert.equal(session.activating, null);
    assert.equal(session.current.activeProfileKey, 'p2');
  } finally {
    delete globalThis.snacks;
  }
});

test('access.clear: a renewal of the previous profile ends silently on a profile switch', () => {
  const access = createAccess();
  const seen = [];
  for (const type of ['hold', 'restore', 'drop']) access.on(type, () => seen.push(type));
  access.hold({ pin: false });
  access.clear();
  assert.equal(access.pending, null);
  // (Restore is a broadcast the player alone decides on — the previous profile's playback closed already (enterApp's
  // media.stopAll), so nothing acts on it. The silent end of that profile's late renewal answer is enterApp's session.leaveRenewal:
  // it leaves its entry and the answer moves nothing — renewAccess calls no restore for it.)
  access.restore();
  assert.deepEqual(seen, ['hold', 'restore'], 'the restore is told (the player decides); no drop');
  assert.equal(access.pending, null);
  access.hold({ pin: true });
  assert.deepEqual(access.pending, { pin: true }, 'a new hold starts afresh');
});

test('session.lock: the app stays closed for a locked profile until its PIN is given again', async () => {
  const server = { url: 'http://s', name: 'S' };
  const profiles = [{ key: 'p1', displayName: 'Adult', hasPin: false }, { key: 'p2', displayName: 'Kid', hasPin: true }];
  assert.equal(phaseFor({ server, profiles, activeProfileKey: 'p2', locked: 'p2' }), 'profiles');
  assert.equal(phaseFor({ server, profiles, activeProfileKey: 'p2', locked: null }), 'app');
  const state = { server, profiles, activeProfileKey: 'p2', platform: 'darwin', appVersion: 't' };
  const minted = [];
  globalThis.snacks = { shell: {
    getState: async () => structuredClone(state),
    // Like electron/auth.cjs: the profile already active without a PIN returns early (no new token).
    activate: async (key, pin) => {
      if (state.activeProfileKey === key && !pin) return { id: 2 };
      minted.push(key);
      state.activeProfileKey = key;
      return { id: key === 'p1' ? 1 : 2 };
    },
  } };
  try {
    await session.refresh();
    assert.equal(session.current.phase, 'app');
    session.lock('p2', await globalThis.snacks.shell.getState());
    assert.deepEqual([session.current.phase, session.current.locked, session.current.activeProfileKey], ['profiles', 'p2', 'p2']);
    await session.refresh();
    assert.equal(session.current.locked, 'p2', 'kept while the shell still reports the profile active');
    await session.activate('p2');
    assert.deepEqual([session.current.phase, session.current.locked], ['profiles', 'p2'], 'no PIN, no new token: still locked');
    await session.activate('p2', '2468');
    assert.deepEqual([session.current.phase, session.current.locked, minted], ['app', null, ['p2']]);
    // Choosing another profile ends the lock.
    session.lock('p2');
    await session.activate('p1');
    assert.deepEqual([session.current.phase, session.current.locked, session.current.activeProfileKey], ['app', null, 'p1']);
    // The shell drops the locked profile (a 401 deactivated it): the lock goes with it.
    session.lock('p1');
    state.activeProfileKey = null;
    await session.refresh();
    assert.deepEqual([session.current.phase, session.current.locked], ['profiles', null]);
  } finally {
    delete globalThis.snacks;
  }
});

test('access: the end\'s facts — endFacts reads `tokenRevoked` and `pinRequired` by presence (pinRequired only beside tokenRevoked: true); noteEnd keeps a revoked end\'s pinRequired for the auth.revoked behind it (taken once, within HINT_MS); require asks main.js to renew access', async () => {
  const { createAccess, endFacts, HINT_MS } = await import('../../renderer/js/core/access.js');
  assert.deepEqual(endFacts({ reason: 'access', tokenRevoked: true, pinRequired: true }), { tokenRevoked: true, pinRequired: true, signedOut: null });
  assert.deepEqual(endFacts({ reason: 'access', tokenRevoked: true, pinRequired: false }), { tokenRevoked: true, pinRequired: false, signedOut: null });
  assert.deepEqual(endFacts({ reason: 'access', tokenRevoked: false, pinRequired: true }), { tokenRevoked: false, pinRequired: null, signedOut: null }, 'beside a live token it means nothing');
  assert.deepEqual(endFacts({ reason: 'access', tokenRevoked: 'true', pinRequired: 'yes' }), { tokenRevoked: null, pinRequired: null, signedOut: null }, 'malformed: unknown');
  assert.deepEqual(endFacts(null), { tokenRevoked: null, pinRequired: null, signedOut: null });
  let clock = 1000;
  const a = createAccess({ now: () => clock });
  a.noteEnd({ tokenRevoked: true, pinRequired: true });
  assert.equal(a.takeHint(), true);
  assert.equal(a.takeHint(), null, 'taken once');
  a.noteEnd({ tokenRevoked: false, pinRequired: true });
  assert.equal(a.takeHint(), null, 'a live token leaves no hint');
  a.noteEnd({ tokenRevoked: true, pinRequired: false });
  clock += HINT_MS + 1;
  assert.equal(a.takeHint(), null, 'too old: an end long before speaks for no auth.revoked');
  a.noteEnd({ tokenRevoked: true });
  assert.equal(a.takeHint(), null, 'revoked without saying: the cached hasPin decides');
  const asked = [];
  a.on('require', (facts) => asked.push(facts));
  a.require({ pinRequired: true });
  a.require({});
  assert.deepEqual(asked, [{ pinRequired: true, signedOut: null }, { pinRequired: null, signedOut: null }]);
});

test('access: `signedOut` — taken only beside `tokenRevoked: true`; "profile" is the picker, "device" and any other value sign-in (a later server\'s value: the destination that always works); not a string or empty: ignored (malformed); a `pinRequired` beside it is never taken (no PIN can help); require carries it; the hint for auth.revoked never does (another device\'s end must not sign this one out)', async () => {
  const { createAccess, endFacts, signedOutOf } = await import('../../renderer/js/core/access.js');
  assert.deepEqual(endFacts({ reason: 'revoked', tokenRevoked: true, signedOut: 'device' }), { tokenRevoked: true, pinRequired: null, signedOut: 'device' });
  assert.deepEqual(endFacts({ reason: 'access', tokenRevoked: true, signedOut: 'profile' }), { tokenRevoked: true, pinRequired: null, signedOut: 'profile' });
  assert.deepEqual(endFacts({ reason: 'revoked', tokenRevoked: true, signedOut: 'household' }), { tokenRevoked: true, pinRequired: null, signedOut: 'device' }, 'an unknown value: sign-in');
  assert.deepEqual(endFacts({ reason: 'revoked', tokenRevoked: true, signedOut: 'device', pinRequired: true }), { tokenRevoked: true, pinRequired: null, signedOut: 'device' }, 'pinRequired beside it: not taken');
  assert.deepEqual(endFacts({ reason: 'revoked', tokenRevoked: false, signedOut: 'device' }), { tokenRevoked: false, pinRequired: null, signedOut: null }, 'beside a live token: not taken');
  assert.deepEqual(endFacts({ reason: 'revoked', signedOut: 'device' }), { tokenRevoked: null, pinRequired: null, signedOut: null }, 'without tokenRevoked: not taken');
  for (const malformed of [true, 1, '', null, {}, ['device']]) {
    assert.deepEqual(endFacts({ reason: 'revoked', tokenRevoked: true, pinRequired: true, signedOut: malformed }), { tokenRevoked: true, pinRequired: true, signedOut: null }, `malformed ${JSON.stringify(malformed)}: ignored`);
  }
  assert.equal(signedOutOf('profile'), 'profile');
  assert.equal(signedOutOf('device'), 'device');
  assert.equal(signedOutOf('Profile'), 'device', 'exactly "profile"');
  const a = createAccess();
  a.noteEnd(endFacts({ tokenRevoked: true, signedOut: 'device' }));
  assert.equal(a.takeHint(), null, 'the hint never carries a sign-out (nor a pinRequired the sign-out voids)');
  const asked = [];
  a.on('require', (facts) => asked.push(facts));
  a.require({ signedOut: 'profile' });
  a.require({ signedOut: 'gone', pinRequired: true });
  a.require({ signedOut: 7, pinRequired: false });
  assert.deepEqual(asked, [{ pinRequired: null, signedOut: 'profile' }, { pinRequired: null, signedOut: 'device' }, { pinRequired: false, signedOut: null }]);
});

test('a switch to ANOTHER profile runs the registered save (the open video\'s, under the left profile\'s token) BEFORE the shell mints, waiting at most SWITCH_SAVE_MS for it; the same profile again (a PIN re-mint) and a task with nothing to save do not delay it', async (t) => {
  // The bound on the mock clock (t.mock.timers), as the other design-wait cases — never a real-time ceiling that a loaded
  // machine can break.
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const flush = async () => { for (let i = 0; i < 30; i++) await new Promise((resolve) => setImmediate(resolve)); };
  const { SWITCH_SAVE_MS } = await import('../../renderer/js/core/session.js');
  const order = [];
  const state = { server: { url: 'http://s', name: 'S' }, profiles: [{ key: 'p1', displayName: 'A' }, { key: 'p2', displayName: 'B' }], activeProfileKey: 'p1', platform: 'darwin', appVersion: 't' };
  globalThis.snacks = { shell: {
    getState: async () => structuredClone(state),
    activate: async (key) => { order.push(`mint ${key}`); state.activeProfileKey = key; return { id: 2 }; },
  } };
  let saveFor = null;
  const unregister = session.beforeSwitch(() => saveFor?.());
  try {
    await session.refresh();
    saveFor = () => new Promise((resolve) => setTimeout(() => { order.push('saved'); resolve(); }, 50));
    const first = session.activate('p2');
    await flush();
    assert.deepEqual(order, [], 'no mint while the save is out');
    t.mock.timers.tick(50);
    await first;
    assert.deepEqual(order, ['saved', 'mint p2'], 'the save first, then the mint');
    order.length = 0;
    saveFor = () => new Promise((resolve) => setTimeout(() => { order.push('saved late'); resolve(); }, SWITCH_SAVE_MS + 400));
    const second = session.activate('p1');
    await flush();
    t.mock.timers.tick(SWITCH_SAVE_MS - 1);
    await flush();
    assert.deepEqual(order, [], 'held until the bound (not a millisecond less)');
    t.mock.timers.tick(1);
    await second;
    assert.deepEqual(order, ['mint p1'], 'a save slower than the bound does not hold the switch: the mint at SWITCH_SAVE_MS');
    t.mock.timers.tick(400); // (the late save ends)
    order.length = 0;
    saveFor = () => { order.push('asked'); return null; };
    await session.activate('p1', '1234');
    assert.deepEqual(order, ['mint p1'], 'the same profile (a PIN re-mint): nothing saved');
  } finally {
    unregister();
    delete globalThis.snacks;
  }
});

// main.js's word dispatcher holds the player when it OWEs or FOLDs a renew or PIN word (holdOwed) — by renewAccess's own rule
// (`pin` only when the server said nothing AND the profile is labelled), so a `pinRequired: false` word holds `pin: false`; a
// PIN word holds `pin: true`. The rule is core/access.js's (pure).
// (renewAccess's rule is READ from main.js — its one `access.hold({ pin: … })` line — never a hand copy: a change to that
// rule that holdOwed does not follow fails here.)
test('holdOwed\'s rule equals renewAccess\'s for a renew word — read from main.js\'s own line — and a PIN word always holds pin', async () => {
  const { ownedHoldPin } = await import('../../renderer/js/core/access.js');
  const { readFileSync } = await import('node:fs');
  const main = readFileSync(new URL('../../renderer/js/main.js', import.meta.url), 'utf8');
  const start = main.indexOf('function renewAccess(');
  const body = main.slice(start, start + 1 + main.slice(start + 1).search(/\n(?:async )?function /)); // (renewAccess alone: up to the next top-level function)
  const holds = [...body.matchAll(/access\.hold\(\{ pin: ([^\n]*?) \}\);/g)].map((m) => m[1]);
  assert.ok(start >= 0 && holds.length === 1, `precondition: renewAccess holds the player once — ${holds.length} hold(s)`);
  const renewRule = new Function('pinRequired', 'session', `return ${holds[0]};`); // (renewAccess's own expression, as main.js runs it)
  assert.equal(typeof ownedHoldPin, 'function', 'core/access.js exports the owed hold\'s rule (main.js\'s holdOwed reads it)');
  for (const pinRequired of [null, false]) {
    for (const labelled of [true, false]) {
      const renewExpected = renewRule(pinRequired, { activeProfile: { hasPin: labelled } }); // main.js's renewAccess rule, read from its line
      assert.equal(ownedHoldPin('renew', pinRequired, labelled), renewExpected, `renew: pinRequired ${pinRequired}, labelled ${labelled}`);
      assert.equal(ownedHoldPin('pin', pinRequired, labelled), true, `pin: pinRequired ${pinRequired}, labelled ${labelled}`);
    }
  }
});

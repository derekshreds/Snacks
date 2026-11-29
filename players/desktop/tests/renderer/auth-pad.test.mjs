// core/auth-pad.js — the ONE opener of every auth pad. The REAL auth-pad over the REAL session
// registry (core/session.js) and a fake shell bridge (window.snacks.shell); components/pin-pad.js is a recorder, resolved for
// auth-pad's own import only (a module resolve hook), so no DOM node is ever made here: a pad "exists" only as a recorded mount.
//   Refusal: an entry that is not live gets null and NOTHING is mounted; its own open pad is returned (idempotent, one mount); another
//       live entry's open pad refuses the requester, which is LEFT (a renewal-slot entry with its need owed).
//   Layer: #layer-modal at PRIORITY.MODAL; the caller's submit wrapped with `pad.submitting`.
//   Close: unlocked → taken (no leave, no chain end); left / claimed / ending / ended → nothing; otherwise leave()
//       FIRST (before the awaiting caller resumes: HAR's — main.js handleAuthRequired's — landing for a renewal-slot entry, the
//       chain's end for a user entry).
//   An entry that OWNS a pad is kept on 429 / 5xx / timeout.
import test from 'node:test';
import assert from 'node:assert/strict';
import * as nodeModule from 'node:module';

globalThis.document ??= { createTreeWalker: () => ({}), createComment: () => ({}), createElement: () => ({}) };
globalThis.document.getElementById ??= (id) => ({ id });
globalThis.HTMLElement ??= class {};
globalThis.customElements ??= { define() {}, get() {} };
globalThis.Node ??= class {};

const ui = { pads: [] };
globalThis.__authPadTest = ui;
const AUTH_PAD = '/renderer/js/core/auth-pad.js';
const PIN_PAD_STUB = 'export const openPinPad = (options) => globalThis.__authPadTest.pad(options);';
nodeModule.registerHooks({
  resolve(specifier, context, nextResolve) {
    if (context.parentURL?.endsWith(AUTH_PAD) && specifier === '../components/pin-pad.js') {
      return { url: `data:text/javascript,${encodeURIComponent(PIN_PAD_STUB)}`, shortCircuit: true };
    }
    return nextResolve(specifier, context);
  },
});

const { openAuthPad } = await import('../../renderer/js/core/auth-pad.js');
const { session } = await import('../../renderer/js/core/session.js');
const { PRIORITY } = await import('../../renderer/js/core/keys.js');

const flushAll = async () => { for (let i = 0; i < 30; i++) await new Promise((resolve) => setImmediate(resolve)); };
const profile = (key, hasPin = false) => ({ key, displayName: key, hasPin, remembered: true });
const S = { url: 'http://s', name: 'S' };

/** The pin pad as a recorder: `cancel()` = Escape (closed → false); `type(pin)` = digits + Enter (pin-pad.js confirm(): the submit
 *  awaited; resolved → closed unlocked; rejected → leave(error) true → closed false, else it stays). */
function recorder() {
  ui.pads.length = 0;
  ui.pad = (options) => {
    let resolveClosed = null;
    const closed = new Promise((resolve) => { resolveClosed = resolve; });
    const pad = { options, open: true, submitting: [] };
    const finish = (unlocked) => {
      if (!pad.open) return;
      pad.open = false;
      resolveClosed(unlocked);
    };
    pad.cancel = () => finish(false);
    pad.type = async (pin) => {
      try {
        await options.submit(pin);
        finish(true);
      } catch (error) {
        if (pad.open && options.leave?.(error) === true) finish(false);
      }
    };
    ui.pads.push(pad);
    return { closed, close: () => finish(false) };
  };
}

/** A fake bridge as auth.cjs answers: an ask's 200 is PARKED until settleAsk; `gate`: the next answer waits for release(). */
function fakeShell(initial, { pins = {}, fail = {} } = {}) {
  const state = { server: S, profiles: [], activeProfileKey: null, platform: 'darwin', appVersion: 't', ...initial };
  let gate = null;
  const shell = {
    state,
    posts: [],
    settles: [],
    switchLeaves: [],
    hold() {
      let release = null;
      gate = new Promise((resolve) => { release = resolve; });
      return () => release();
    },
    getState: async () => structuredClone({ ...state, profiles: state.profiles.map((p) => ({ ...p, loginGroup: p.loginGroup ?? p.login ?? p.key })) }), // (as auth.cjs: one loginGroup for the profiles of one sign-in)
    activate: async (key, pin, options) => {
      shell.posts.push(pin ? `${key}:pin` : key);
      if (gate) await gate;
      if (fail[key]) throw { code: fail[key], message: 'x' };
      if (pins[key] && !pin) throw { code: 'pin_required', message: 'Enter the PIN for this profile.' };
      if (pins[key] && pins[key] !== pin) throw { code: 'pin_invalid', message: 'That PIN isn’t right.' };
      if (options?.hold) return { id: 1, parked: 1 };
      state.activeProfileKey = key;
      return { id: 1 };
    },
    settleAsk: async (key, take) => {
      shell.settles.push([key, take]);
      if (take) state.activeProfileKey = key;
      return take ? { id: 1 } : null;
    },
    leaveSwitch: async () => {
      shell.switchLeaves.push(state.activeProfileKey);
      return { key: state.activeProfileKey, held: Boolean(state.activeProfileKey), outcome: 'none' };
    },
  };
  globalThis.snacks = { shell };
  return shell;
}
const clean = async () => {
  session.leaveAll();
  await flushAll();
  delete globalThis.snacks;
};
const asked = (key) => session.ask(key).then(() => 'in', (error) => error?.code ?? 'error');

test('auth-pad: an entry that is NOT live gets null and NOTHING is mounted — never registered, left, or ended', async () => {
  recorder();
  const shell = fakeShell({ profiles: [profile('k', true), profile('p')], activeProfileKey: 'p' }, { pins: { k: '1111' } });
  try {
    await session.refresh();
    assert.equal(openAuthPad({ key: 'k', profile: profile('k', true) }, { submit: async () => {} }), null, 'an object the registry never made');
    const release = shell.hold();
    const answer = asked('k');
    await flushAll();
    const entry = session.asking('k');
    session.leave(entry); // (Back: the user left the pick)
    assert.equal(openAuthPad(entry, { profile: entry.profile, submit: async () => {} }), null, 'a LEFT entry');
    release();
    assert.equal(await answer, 'superseded');
    assert.equal(ui.pads.length, 0, 'refused BEFORE any mount: no pad was drawn (no flash)');
  } finally {
    await clean();
  }
});

// The case above names "never registered, left, or ENDED" — the ended legs, asserted.
test('auth-pad: an ENDED entry gets null and NOTHING is mounted — a user entry concluded by its own answer, and a renewal-slot entry concluded', async () => {
  recorder();
  const shell = fakeShell({ profiles: [profile('k', true), profile('p', true)], activeProfileKey: 'p' }, { pins: { k: '1111' } });
  try {
    await session.refresh();
    assert.equal(await asked('k'), 'pin_required');
    const entry = session.asking('k');
    assert.ok(entry && !entry.abandoned, 'precondition: K\'s kept pad-stage entry, live');
    session.conclude(entry, { code: 'forbidden' }); // (its answer said no PIN can help: the entry ENDS, never left)
    assert.equal(entry.ended, true, 'precondition: ended');
    assert.equal(entry.abandoned, false, 'precondition: never left');
    assert.equal(openAuthPad(entry, { profile: entry.profile, submit: async () => {} }), null, 'an ENDED user entry');
    session.leaveAll();
    await flushAll();
    const renewal = session.renew('p', { padWanted: true });
    session.conclude(renewal, 'in'); // (its re-mint's 200: the renewal entry ENDS)
    assert.equal(renewal.ended, true, 'precondition: the renewal entry ended');
    assert.equal(renewal.abandoned, false, 'precondition: never left');
    assert.equal(openAuthPad(renewal, { profile: renewal.profile, submit: async () => {} }), null, 'an ENDED renewal-slot entry');
    assert.equal(ui.pads.length, 0, 'refused BEFORE any mount: no pad was drawn (no flash)');
    assert.equal(shell.posts.filter((x) => x.endsWith(':pin')).length, 0, 'no PIN sent');
  } finally {
    await clean();
  }
});

test('auth-pad: idempotent per entry — a second request for the same entry returns ITS open pad, one mount', async () => {
  recorder();
  fakeShell({ profiles: [profile('k', true), profile('p')], activeProfileKey: 'p' }, { pins: { k: '1111' } });
  try {
    await session.refresh();
    assert.equal(await asked('k'), 'pin_required');
    const entry = session.asking('k');
    assert.ok(entry, 'the pad stage keeps the entry');
    const first = openAuthPad(entry, { profile: entry.profile, submit: (pin) => session.activate('k', pin) });
    const second = openAuthPad(entry, { profile: entry.profile, submit: (pin) => session.activate('k', pin) });
    assert.ok(first, 'mounted');
    assert.equal(second, first, 'the same pad');
    assert.equal(ui.pads.length, 1, 'one mount for one entry');
  } finally {
    await clean();
  }
});

test('auth-pad: another live entry\'s pad is up — a renewal-slot requester is refused (null, no mount) and LEFT with its PIN need owed', async () => {
  recorder();
  fakeShell({ profiles: [profile('k', true), profile('p', true)], activeProfileKey: 'p' }, { pins: { k: '1111', p: '2222' } });
  try {
    await session.refresh();
    assert.equal(await asked('k'), 'pin_required');
    const user = session.asking('k');
    const pad = openAuthPad(user, { profile: user.profile, submit: (pin) => session.activate('k', pin) });
    assert.ok(pad, 'K\'s pad up');
    // (Unreachable once the dispatcher owes every in-use word while a user entry is live; forced here.)
    const renewal = session.renew('p', { padWanted: true });
    assert.equal(openAuthPad(renewal, { profile: renewal.profile, submit: (pin) => session.activate('p', pin) }), null, 'refused');
    assert.equal(ui.pads.length, 1, 'no second pad');
    assert.equal(renewal.abandoned, true, 'the requester is left');
    assert.deepEqual(session.owed, { key: 'p', pin: true, end: null }, 'its PIN need is owed (never dropped, never a renew)');
  } finally {
    await clean();
  }
});

test('auth-pad: #layer-modal at PRIORITY.MODAL; `submitting` is true exactly while the caller\'s submit runs', async () => {
  recorder();
  fakeShell({ profiles: [profile('k', true), profile('p')], activeProfileKey: 'p' }, { pins: { k: '1111' } });
  try {
    await session.refresh();
    assert.equal(await asked('k'), 'pin_required');
    const entry = session.asking('k');
    let during = null;
    let release = null;
    const pad = openAuthPad(entry, {
      profile: entry.profile,
      submit: async (pin) => {
        during = pad.submitting;
        await new Promise((resolve) => { release = resolve; });
        return session.activate('k', pin);
      },
    });
    const [mount] = ui.pads;
    assert.equal(mount.options.container?.id, 'layer-modal', 'the one layer of auth pads (never #layer-overlay)');
    assert.equal(mount.options.priority, PRIORITY.MODAL, 'MODAL: above the player and every dialog');
    assert.equal(pad.submitting, false, 'nothing submitted yet');
    const typed = mount.type('1111');
    await flushAll();
    assert.equal(during, true, 'the wrapper marks the submit');
    release();
    await typed;
    assert.equal(pad.submitting, false, 'cleared when the submit settles');
  } finally {
    await clean();
  }
});

test('auth-pad close: the pad CANCELLED — leave() runs FIRST (before the awaiter resumes): the entry out of its slot, its chain ended once', async () => {
  recorder();
  const shell = fakeShell({ profiles: [profile('k', true), profile('p')], activeProfileKey: 'p' }, { pins: { k: '1111' } });
  try {
    await session.refresh();
    assert.equal(await asked('k'), 'pin_required');
    const entry = session.asking('k');
    const pad = openAuthPad(entry, { profile: entry.profile, submit: (pin) => session.activate('k', pin) });
    assert.equal(shell.switchLeaves.length, 0, 'the pad stage is no chain end');
    ui.pads[0].cancel();
    const seen = await pad.closed.then((unlocked) => ({ unlocked, abandoned: entry.abandoned, live: session.asking('k') === entry, leaves: shell.switchLeaves.length }));
    assert.deepEqual(seen, { unlocked: false, abandoned: true, live: false, leaves: 1 }, 'left before the awaiter resumes; one close (afterUser)');
    await flushAll();
    assert.equal(shell.switchLeaves.length, 1, 'exactly one');
  } finally {
    await clean();
  }
});

test('auth-pad close: a RENEWAL-slot entry\'s pad cancelled — leave() runs FIRST: the entry is out of its slot (left, owing nothing) before the awaiter resumes (the left entry handleAuthRequired\'s landing reads — main.js is not loaded here)', async () => {
  recorder();
  fakeShell({ profiles: [profile('p', true)], activeProfileKey: 'p' }, { pins: { p: '2222' } });
  try {
    await session.refresh();
    const renewal = session.renew('p', { padWanted: true });
    const pad = openAuthPad(renewal, { profile: renewal.profile, submit: (pin) => session.activate('p', pin) });
    assert.ok(pad);
    ui.pads[0].cancel();
    const seen = await pad.closed.then((unlocked) => ({ unlocked, abandoned: renewal.abandoned, slot: session.renewalOf('p') }));
    assert.deepEqual(seen, { unlocked: false, abandoned: true, slot: null }, 'left (out of the renewal slot) before handleAuthRequired\'s landing runs');
    assert.equal(session.owed, null, 'a cancel owes nothing');
  } finally {
    await clean();
  }
});

test('auth-pad close: the pad UNLOCKED — taken: no leave, no chain end; the entry out of its slot (the PIN take ends the KEPT entry)', async () => {
  recorder();
  const shell = fakeShell({ profiles: [profile('k', true), profile('p')], activeProfileKey: 'p' }, { pins: { k: '1111' } });
  try {
    await session.refresh();
    assert.equal(await asked('k'), 'pin_required');
    const entry = session.asking('k');
    const pad = openAuthPad(entry, { profile: entry.profile, submit: (pin) => session.activate('k', pin) });
    await ui.pads[0].type('1111');
    assert.equal(await pad.closed, true);
    await flushAll();
    assert.equal(session.current.activeProfileKey, 'k', 'K taken');
    assert.equal(entry.abandoned, false, 'never left');
    assert.equal(session.asking('k'), null, 'out of the slot');
    assert.deepEqual(shell.switchLeaves, [], 'a take is no un-taken chain end');
  } finally {
    await clean();
  }
});

test('auth-pad close: a pad closed by its OWN answer (the PIN met 401 needs_auth: the caller\'s leave → true) — the entry ends with that end (afterUser device, once); no second leave', async () => {
  recorder();
  const shell = fakeShell({ profiles: [profile('k', true), profile('p')], activeProfileKey: 'p' }, { pins: { k: '1111' } });
  try {
    await session.refresh();
    assert.equal(await asked('k'), 'pin_required');
    const entry = session.asking('k');
    const landings = [];
    const pad = openAuthPad(entry, {
      profile: entry.profile,
      submit: (pin) => session.activate('k', pin),
      leave: (error) => { landings.push(error?.code); return error?.code === 'needs_auth'; },
    });
    shell.activate = async () => { throw { code: 'needs_auth', message: 'Sign in again to use this profile.' }; };
    await ui.pads[0].type('1111');
    assert.equal(await pad.closed, false);
    await flushAll();
    assert.deepEqual(landings, ['needs_auth'], 'the caller\'s own landing, once');
    assert.equal(session.asking('k'), null, 'the entry ended');
    assert.equal(entry.abandoned, false, 'ended by its answer, never LEFT by the close');
    assert.equal(shell.switchLeaves.length, 1, 'one chain end');
  } finally {
    await clean();
  }
});

test('auth-pad close: a pad whose entry was LEFT elsewhere (a take-over, leaveAll) closes with it — nothing more (no second chain end)', async () => {
  recorder();
  const shell = fakeShell({ profiles: [profile('k', true), profile('p')], activeProfileKey: 'p' }, { pins: { k: '1111' } });
  try {
    await session.refresh();
    assert.equal(await asked('k'), 'pin_required');
    const entry = session.asking('k');
    const pad = openAuthPad(entry, { profile: entry.profile, submit: (pin) => session.activate('k', pin) });
    session.leave(entry); // (the entry left: its pad closes with it — leave())
    assert.equal(await pad.closed, false);
    await flushAll();
    assert.equal(ui.pads[0].open, false, 'the leave closed the pad');
    assert.equal(shell.switchLeaves.length, 1, 'the leave\'s own chain end, and no second one from the close');
  } finally {
    await clean();
  }
});

// The case above names "a take-over, leaveAll" — each leg, asserted: the pad
// closes with the leave, and its close adds nothing (no chain end: a take-over registers its successor first; a user op's leaveAll runs no afterUser).
for (const leg of ['a take-over', 'leaveAll']) test(`auth-pad close: a pad whose entry was LEFT by ${leg} closes with it — nothing more (no chain end)`, async () => {
  recorder();
  const shell = fakeShell({ profiles: [profile('k', true), profile('j'), profile('p')], activeProfileKey: 'p' }, { pins: { k: '1111' } });
  let release = null;
  try {
    await session.refresh();
    assert.equal(await asked('k'), 'pin_required');
    const entry = session.asking('k');
    const pad = openAuthPad(entry, { profile: entry.profile, submit: (pin) => session.activate('k', pin) });
    assert.ok(pad && ui.pads.length === 1 && ui.pads[0].open, 'precondition: K\'s pad up');
    let other = null;
    if (leg === 'a take-over') {
      release = shell.hold();
      other = asked('j'); // (another profile pressed: the take-over registers J FIRST, then leaves K)
    } else session.leaveAll();
    await flushAll();
    assert.equal(entry.abandoned, true, `${leg}: K left`);
    assert.equal(ui.pads[0].open, false, `${leg}: the leave closed K's pad`);
    assert.equal(shell.switchLeaves.length, 0, `${leg}: no chain end (the close adds none)`);
    assert.equal(session.asking('k'), null, `${leg}: K out of its slot`);
    if (other) {
      assert.ok(session.asking('j'), 'the take-over: J\'s pick is the live entry');
      release();
      release = null;
      await other;
    }
  } finally {
    release?.();
    await clean();
  }
});

// K's held pad is up over its ask still out; the ask then fails with no PIN
// verdict (429, 5xx, timeout) — the pad stays (askVerdict 'pin', fails closed) and the entry that OWNS it is KEPT: no chain end while
// its pad is up; it ends only through its pad's close (one chain end) or its PIN's take (none). Without a pad, the same failure ends the chain at once.
test('an entry that OWNS a pad is KEPT on 429 / 5xx / timeout (no chain end under its pad); it ends through its pad\'s close or its take; without a pad the failure ends the chain', async () => {
  for (const [label, code] of [['429', 'too_many_attempts'], ['5xx', 'internal'], ['timeout', 'unreachable']]) {
    for (const how of ['cancel', 'take', 'no pad']) {
      recorder();
      const shell = fakeShell({ profiles: [profile('k', true), profile('p')], activeProfileKey: 'p' }, { pins: { k: '1111' }, fail: { k: code } });
      try {
        await session.refresh();
        const release = shell.hold();
        const answer = asked('k');
        await flushAll();
        const entry = session.asking('k');
        const pad = how === 'no pad' ? null : openAuthPad(entry, { profile: entry.profile, submit: (pin) => session.activate('k', pin) });
        release();
        assert.equal(await answer, code, `${label} / ${how}`);
        await flushAll();
        if (how === 'no pad') {
          assert.equal(shell.switchLeaves.length, 1, `${label}: no pad — the failure is the chain's end (afterUser failed)`);
          continue;
        }
        assert.equal(shell.switchLeaves.length, 0, `${label} / ${how}: no chain end while its pad is up`);
        assert.equal(session.asking('k'), entry, `${label} / ${how}: the entry is kept (its pad stage)`);
        assert.equal(session.inUseNeed('p', 'pin'), 'owe', `${label} / ${how}: a user entry is live — the in-use word is OWED, never padded over K`);
        if (how === 'cancel') {
          ui.pads[0].cancel();
          await pad.closed;
          await flushAll();
          assert.equal(shell.switchLeaves.length, 1, `${label}: the cancel ends the chain once`);
        } else {
          shell.activate = async (key, pin) => { shell.posts.push(`${key}:pin`); shell.state.activeProfileKey = key; return { id: 1 }; };
          await ui.pads[0].type('1111');
          assert.equal(await pad.closed, true);
          await flushAll();
          assert.equal(session.current.activeProfileKey, 'k', `${label}: the PIN's take`);
          assert.deepEqual(shell.switchLeaves, [], `${label}: taken — no chain end`);
          assert.equal(session.owed, null, `${label}: the owed need is moot at the take`);
          assert.equal(session.asking('k'), null, `${label}: the kept entry ended by its take`);
        }
      } finally {
        await clean();
      }
    }
  }
});

// ---- Held pads, claimed takes, the Remove pad and discharges ------------------------------------------------------------------------
const { padOverPending, outcomeOf, askVerdict, ASK_WAIT_MS } = await import('../../renderer/js/core/answer-wait.js');
const { removeProfile } = await import('../../renderer/js/views/profiles-model.js');
const openPads = () => ui.pads.filter((pad) => pad.open).length;
/** HAR's model for the `har` port (main.js handleAuthRequired: the pad through openAuthPad, its PIN the in-use profile's). */
const harModel = (asked) => (entry) => {
  asked.push(entry.kind);
  openAuthPad(entry, { profile: entry.profile, submit: (pin) => session.activate(entry.key, pin) });
};

// A refused take ends its entry failed (afterUser('failed'), then the discharge), with or without a pad; an entry that owns a pad is
// kept only on 429 / 5xx / timeout. K's held pick pad is up over its ask; the ask's 200 lands
// (parked, CLAIMED) and its take is refused (`superseded`: another choice reached the shell first). askVerdict reads that as 'gone' —
// no PIN can reach that take — so the entry must END (one chain end, the slot empty) and its pad close with it; P's PIN, owed while K
// was live, lands at the discharge as ONE pad. Both orders of Escape.
test('a held pick pad up, the ask\'s 200 CLAIMED, its take refused — never kept: one chain end at the refusal, the slot empty, its pad closed, one pad at most when P\'s comes; Escape sends nothing more (both orders)', async () => {
  for (const order of ['refusal, then Escape', 'Escape, then refusal']) {
    recorder();
    // (K is LABELLED with a PIN — its held pad comes at the design wait — while the server answers its ask 200: the PIN removed.)
    const shell = fakeShell({ profiles: [profile('k', true), profile('p', true)], activeProfileKey: 'p' }, { pins: { p: '2222' } });
    const harAsked = [];
    session.configure({ har: harModel(harAsked) });
    try {
      await session.refresh();
      let refuse = null;
      shell.settleAsk = async (key, take) => {
        shell.settles.push([key, take]);
        if (!take) return null;
        if (order === 'Escape, then refusal') await new Promise((resolve) => { refuse = resolve; });
        throw { code: 'superseded', message: 'Another choice was made meanwhile.' };
      };
      const release = shell.hold();
      const answer = asked('k');
      await flushAll();
      const entry = session.asking('k');
      const held = padOverPending(outcomeOf(entry.promise), { decide: askVerdict, send: (pin) => session.activate('k', pin) });
      const pad = openAuthPad(entry, { profile: entry.profile, submit: held.submit, held });
      held.follow({ dismiss: pad.close, close: pad.close, leave: () => true });
      assert.equal(session.inUseNeed('p', 'pin'), 'owe', `${order}: P's PIN word is owed while K's pick is live`);
      release(); // the ask answers 200: parked, CLAIMED (send), its take sent
      await flushAll();
      if (order === 'Escape, then refusal') {
        ui.pads[0].cancel(); // Escape while the take is out: the close sees a claimed entry — nothing
        await flushAll();
        assert.equal(shell.switchLeaves.length, 0, `${order}: no chain end while the take is out`);
        refuse();
      }
      // (The take's `superseded` for a CURRENT entry is a refused take: K listed and signed in → `switch_failed`.)
      assert.equal(await answer, 'switch_failed', `${order}: the take was refused (a plain failure)`);
      await flushAll();
      assert.equal(session.asking('k'), null, `${order}: never kept — a claimed entry's refused take is no pad stage (the slot empty, no zombie)`);
      assert.equal(shell.switchLeaves.length, 1, `${order}: one chain end, at the refusal (afterUser failed)`);
      assert.equal(ui.pads[0].open, false, `${order}: K's pad closed with its entry (no PIN can reach the refused take)`);
      assert.ok(openPads() <= 1, `${order}: one pad at most`);
      assert.deepEqual(harAsked, ['discharge'], `${order}: P's owed PIN lands at the discharge (one pad for P)`);
      assert.equal(openPads(), 1, `${order}: P's pad is the one up`);
      if (order === 'refusal, then Escape') ui.pads[0].cancel();
      await flushAll();
      assert.equal(shell.switchLeaves.length, 1, `${order}: Escape sends nothing more`);
    } finally {
      session.configure({ har: undefined });
      await clean();
    }
  }
});

// The activate path of the case above: the PIN take of a KEPT entry claims it before the commit's getState; a rejection there must not
// leave it claimed in the slot forever (the pad's close, abandonAsks and a take-over all skip a claimed entry: every later word would be
// owed for good).
test('the PIN take (session.activate) of a KEPT entry whose commit read REJECTS after the mint — the entry is concluded (taken), never left claimed in the user slot', async () => {
  recorder();
  const shell = fakeShell({ profiles: [profile('k', true), profile('p')], activeProfileKey: 'p' }, { pins: { k: '1111' } });
  try {
    await session.refresh();
    assert.equal(await asked('k'), 'pin_required');
    const entry = session.asking('k');
    const getState = shell.getState;
    shell.getState = async () => { throw { code: 'internal', message: 'x' }; };
    const minted = await session.activate('k', '1111').then(() => 'in', (error) => error?.code);
    shell.getState = getState;
    assert.equal(minted, 'internal', 'the commit read failed after the mint');
    assert.equal(session.asking('k'), null, 'the kept entry ended by its take (the mint answered 200: taken) — no claimed zombie in the slot');
    assert.equal(entry.ended, true, 'concluded');
    assert.equal(session.inUseNeed('p', 'pin'), 'act', 'nothing live in the user slot: a later word is acted, never owed for good');
    assert.deepEqual(shell.switchLeaves, [], 'a take: no un-taken chain end');
  } finally {
    await clean();
  }
});

// The Remove pad is TYPED into over a late read that then says K needs NO PIN — admit removes K with no mint, so P stays in
// use. P's PIN, owed meanwhile (auth-pad refused P's renewal pad while the Remove pad was up), must land: the Remove's chain
// ends UN-taken (afterUser: one leaveSwitch, D(P)) BEFORE the removal's commit — whose shell state reports nobody active (P's
// 403 deactivated it in the shell) — so P is kept (the film kept) and P's pad comes at the discharge, never over the Remove
// pad (≤ 1 pad). The PIN leg (the check's mint switched the shell: a take, the owed need moot) is unchanged: no leaveSwitch,
// owed cleared.
test('the Remove pad typed into, the late read says NO PIN — admit (no mint) ends the Remove chain UN-taken before the removal\'s commit: one leaveSwitch, P kept, P\'s owed PIN at the discharge (one pad, never over the Remove pad), "removed"; the PIN leg is a take (the owed need moot)', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  for (const leg of ['admit (no PIN needed)', 'the PIN checked']) {
    recorder();
    const shell = fakeShell({ profiles: [profile('k', true), profile('p', true)], activeProfileKey: 'p' }, { pins: { k: '1111', p: '2222' } });
    const harAsked = [];
    session.configure({ har: harModel(harAsked) });
    shell.forget = async (key) => {
      shell.state.profiles = shell.state.profiles.filter((candidate) => candidate.key !== key);
      if (shell.state.activeProfileKey === key) shell.state.activeProfileKey = null;
    };
    const maxPads = [];
    try {
      await session.refresh();
      let read = null;
      const removing = removeProfile(profile('k', true), {
        current: () => session.current,
        confirm: async () => true,
        readProfile: () => new Promise((resolve) => { read = resolve; }), // the read still out at the design wait
        askPin: (target, submit, leave, dismissible) => {
          const pad = openAuthPad(session.intent('remove', target), { profile: target, prompt: 'Enter the PIN to remove this profile', submit, leave });
          if (!pad) return Promise.resolve(false);
          dismissible?.(pad.close);
          return pad.closed;
        },
        forget: async (key, options) => {
          const next = await session.forget(key, options);
          maxPads.push(openPads()); // (inside the submit: the Remove pad is still up)
          return next;
        },
      });
      await flushAll();
      t.mock.timers.tick(ASK_WAIT_MS);
      await flushAll();
      assert.equal(openPads(), 1, `${leg}: the Remove pad is up over the read`);
      // P's access ends meanwhile: its renewal pad is refused by auth-pad (the Remove pad is up) — its PIN need owed — and the shell
      // has deactivated P (its 403).
      const renewal = session.renew('p', { padWanted: true });
      assert.equal(openAuthPad(renewal, { profile: renewal.profile, submit: async () => {} }), null, `${leg}: auth-pad refuses P's pad`);
      assert.deepEqual(session.owed, { key: 'p', pin: true, end: null }, `${leg}: P's PIN owed`);
      shell.state.activeProfileKey = null;
      const typed = ui.pads[0].type('1111'); // digits typed before the read lands
      await flushAll();
      read(leg === 'admit (no PIN needed)' ? { hasPin: false } : { hasPin: true });
      await typed;
      await flushAll();
      assert.equal(await removing, 'removed', `${leg}: removed (the "Removed" toast)`);
      assert.equal(shell.state.profiles.some((candidate) => candidate.key === 'k'), false, `${leg}: K gone`);
      if (leg === 'admit (no PIN needed)') {
        assert.equal(shell.switchLeaves.length, 1, `${leg}: the Remove chain ends UN-taken — one leaveSwitch (none would read as a take and drop P's owed PIN)`);
        assert.equal(session.current.activeProfileKey, 'p', `${leg}: P kept through the removal's commit (its discharge wants a pad) — the film kept`);
        assert.deepEqual(harAsked, ['discharge'], `${leg}: P's owed PIN lands at the discharge (one pad for P)`);
        assert.ok(Math.max(...maxPads) <= 1, `${leg}: P's pad never over the Remove pad — ${maxPads}`);
        assert.equal(openPads(), 1, `${leg}: P's pad is the one up`);
        assert.equal(session.owed, null, `${leg}: owed read at the reply`);
      } else {
        assert.deepEqual(shell.switchLeaves, [], `${leg}: the check's mint switched the shell — a take, no chain end`);
        assert.equal(session.owed, null, `${leg}: P's need moot at the take`);
        assert.deepEqual(harAsked, [], `${leg}: no pad for P`);
      }
    } finally {
      session.configure({ har: undefined });
      await clean();
    }
  }
});

// One outcome per entry (once its pad is asked for, every later reply is ignored): HAR takes the live discharge (`renewalOf`) and
// mounts P's pad on it while its leaveSwitch reply is still out; the reply then lands 'none'. The pad is the outcome — no restore
// under P's own pad, the entry not ended under it (P kept while it is up).
test('a pad asked for on a discharge whose reply is still out — the reply (none) settles nothing new: no restore under the pad, the entry stays its owner', async () => {
  recorder();
  const shell = fakeShell({ profiles: [profile('k', true), profile('p', true)], activeProfileKey: 'p' }, { pins: { k: '1111', p: '2222' } });
  const seen = [];
  session.configure({ restore: () => seen.push('restore'), renew: () => seen.push('renew') });
  try {
    await session.refresh();
    let answer = null;
    shell.leaveSwitch = async () => {
      shell.switchLeaves.push(shell.state.activeProfileKey);
      await new Promise((resolve) => { answer = resolve; });
      return { key: 'p', held: true, outcome: 'none' };
    };
    assert.equal(await asked('k'), 'pin_required');
    session.leave(session.asking('k')); // K's pad cancelled: the chain ends — D(P), its reply held
    await flushAll();
    const discharge = session.renewalOf('p');
    assert.equal(discharge?.kind, 'discharge');
    const pad = openAuthPad(discharge, { profile: discharge.profile, submit: (pin) => session.activate('p', pin) }); // HAR's mount
    assert.ok(pad, 'P\'s pad up on the discharge');
    answer();
    await flushAll();
    assert.deepEqual(seen, [], 'the reply settles nothing new under P\'s pad (no restore on a dead token, no PIN-less re-mint)');
    assert.equal(session.renewalOf('p'), discharge, 'the pad\'s entry stays its owner (P kept while it is up)');
    assert.equal(session.padOwner(), discharge, 'its pad is still the live one');
  } finally {
    session.configure({ restore: undefined, renew: undefined });
    await clean();
  }
});

// A renewal entry R(P) made and P's pad mounted over a PENDING pick (forced here: the dispatcher owes that word while a user entry is
// live). The pick then ends un-taken: the chain's end must not orphan R — a new discharge written over the renewal slot would leave R's
// pad up with no live owner (padOwner blind, session.keeps resting on nothing). R stays the slot's entry and its pad's owner; the chain
// still sends its own leaveSwitch; the registry never closes R's pad (that close would run handleAuthRequired's landing: drop, stopAll, lock).
test('R(P)\'s pad up over a pending pick that then ends un-taken — R stays in its slot and owns its pad (never orphaned by a new discharge): one leaveSwitch, padOwner === R, P kept, its pad never closed by the registry', async () => {
  recorder();
  const shell = fakeShell({ profiles: [profile('k'), profile('p', true)], activeProfileKey: 'p' }, { pins: { p: '2222' }, fail: { k: 'internal' } });
  try {
    await session.refresh();
    const release = shell.hold();
    const answer = asked('k');
    await flushAll();
    const renewal = session.renew('p', { padWanted: true }); // P's renewal entry, made beside K's live pick (forced: see above)
    const pad = openAuthPad(renewal, { profile: renewal.profile, submit: (pin) => session.activate('p', pin) });
    assert.ok(pad, 'P\'s pad up (K has none)');
    release();
    assert.equal(await answer, 'internal', 'K\'s pick ends un-taken (no pad: no keep)');
    await flushAll();
    assert.equal(shell.switchLeaves.length, 1, 'the chain\'s own leaveSwitch');
    assert.equal(session.renewalOf('p'), renewal, 'R stays the renewal slot\'s entry (never overwritten by a discharge)');
    assert.equal(session.padOwner(), renewal, 'its pad has a live owner (auth-pad\'s refusal sees it)');
    assert.equal(session.keeps('p', shell.state), true, 'P kept while its pad is up');
    assert.equal(ui.pads[0].open, true, 'the registry never closed R\'s pad (no handleAuthRequired landing for nobody\'s cancel)');
  } finally {
    await clean();
  }
});

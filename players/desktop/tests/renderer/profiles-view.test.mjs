// Manage profiles → Remove (views/profiles-model.js): a PIN profile leaves the device only with its PIN.
import test from 'node:test';
import assert from 'node:assert/strict';
import { removalNeedsPin, removeProfile } from '../../renderer/js/views/profiles-model.js';

const adult = { key: 'pa', displayName: 'Household Adult', hasPin: true, remembered: true };
const kid = { key: 'pk', displayName: 'Household Kid', hasPin: false, remembered: true };

test('removalNeedsPin: a PIN profile, unless it is the unlocked active one or signed out', () => {
  assert.equal(removalNeedsPin(adult, { activeProfileKey: 'pk', locked: null }), true, 'another profile is active (the child at the picker)');
  assert.equal(removalNeedsPin(adult, { activeProfileKey: null, locked: null }), true, 'nobody active');
  assert.equal(removalNeedsPin(adult, { activeProfileKey: 'pa', locked: 'pa' }), true, 'active but locked (its PIN pad was cancelled)');
  assert.equal(removalNeedsPin(adult, { activeProfileKey: 'pa', locked: null }), false, 'whoever is using it got past its PIN');
  assert.equal(removalNeedsPin(kid, { activeProfileKey: null }), false, 'no PIN');
  assert.equal(removalNeedsPin({ ...adult, remembered: false }, { activeProfileKey: null }), false, 'signed out: nothing to check a PIN with');
  assert.equal(removalNeedsPin(null), false);
});

function harness({ confirmed = true, pins = [], current = { activeProfileKey: 'pk', locked: null }, refuse = null } = {}) {
  const log = [];
  const deps = {
    current: () => current,
    confirm: async (profile) => { log.push(['confirm', profile.key]); return confirmed; },
    // The pad: submits each PIN in turn until one resolves (a wrong one rejects inside the pad, which stays open);
    // out of PINs = the user cancelled it. `leave` as components/pin-pad.js: true → the pad closes (closed → false).
    askPin: async (profile, submit, leave) => {
      log.push(['pin pad', profile.key]);
      for (const pin of pins) {
        try {
          await submit(pin);
          return true;
        } catch (error) {
          if (leave?.(error) === true) {
            log.push(['pad closes', error.code]);
            return false;
          }
          log.push(['pad shows', error.code]);
        }
      }
      return false;
    },
    forget: async (key, options) => {
      log.push(['forget', key, options?.pin ?? null]);
      if (options?.pin && refuse) throw { code: refuse };
      if (options?.pin && options.pin !== '2468') throw { code: 'pin_invalid' };
    },
  };
  return { log, deps };
}

test('Remove on a PIN profile: confirm, then its PIN pad; removed only once the right PIN is accepted', async () => {
  const { log, deps } = harness({ pins: ['1111', '2468'] });
  assert.equal(await removeProfile(adult, deps), 'removed');
  assert.deepEqual(log, [
    ['confirm', 'pa'], ['pin pad', 'pa'],
    ['forget', 'pa', '1111'], ['pad shows', 'pin_invalid'],
    ['forget', 'pa', '2468'],
  ]);
});

test('cancelling the confirm or the PIN pad removes nothing', async () => {
  const declined = harness({ confirmed: false });
  assert.equal(await removeProfile(adult, declined.deps), 'cancelled');
  assert.deepEqual(declined.log, [['confirm', 'pa']], 'no PIN pad, no forget');
  const cancelled = harness({ pins: ['1111'] });
  assert.equal(await removeProfile(adult, cancelled.deps), 'cancelled');
  assert.deepEqual(cancelled.log.filter(([what]) => what === 'forget'), [['forget', 'pa', '1111']], 'only the wrong attempt, which the shell refused');
});

test('Remove without a PIN check: a profile without one, or the unlocked active one', async () => {
  const plain = harness();
  assert.equal(await removeProfile(kid, plain.deps), 'removed');
  assert.deepEqual(plain.log, [['confirm', 'pk'], ['forget', 'pk', null]]);
  const own = harness({ current: { activeProfileKey: 'pa', locked: null } });
  assert.equal(await removeProfile(adult, own.deps), 'removed');
  assert.deepEqual(own.log, [['confirm', 'pa'], ['forget', 'pa', null]]);
});

// ── The cached `hasPin` at the removal ───────────────────────────────────────────────────────────────────────────────────
// The picker's label is what the device last heard. An admin may have removed the PIN (the label alone would bring a pad that
// any digits satisfy — the server ignores a PIN for a profile with none) or set one (the label alone would remove it without
// one) since. Removal asks the server's fresh list (deps.readProfile: GET /profiles with the device's refresh token — a read
// that mints nothing and leaves the active profile's access alone) and decides on its answer; the label decides only when the
// server cannot say.
function fresh(facts, reads) {
  return async (key) => {
    reads.push(key);
    if (facts instanceof Error) throw facts;
    return facts;
  };
}

test('Remove: the PIN removed by an admin since the picker was drawn (still labelled) — the server\'s fresh list decides: no pad, removed without a PIN; the label decides only when the server cannot say', async () => {
  // (1) the PIN removed: listed with hasPin false.
  const reads = [];
  const removed = harness();
  const result = await removeProfile(adult, { ...removed.deps, readProfile: fresh({ ...adult, hasPin: false }, reads) });
  assert.equal(removed.log.some(([what]) => what === 'pin pad'), false, 'no PIN pad for a profile whose PIN is gone (never the cached label → a pad any digits satisfy)');
  assert.equal(result, 'removed');
  assert.deepEqual(removed.log, [['confirm', 'pa'], ['forget', 'pa', null]], 'removed without a PIN check (no activate: nothing minted, the active profile kept)');
  assert.deepEqual(reads, ['pa'], 'one fresh read of the profile');

  // (2) the server no longer lists it for this device (it would refuse any PIN: forbidden) — nothing to check a PIN with.
  const gone = harness();
  const goneReads = [];
  assert.equal(await removeProfile(adult, { ...gone.deps, readProfile: fresh({ ...adult, listed: false }, goneReads) }), 'removed');
  assert.deepEqual(gone.log, [['confirm', 'pa'], ['forget', 'pa', null]], 'no pad that no PIN can unlock');

  // (3) the device's sign-in ended (the read's 401: signed out) — as a signed-out profile: nothing to check a PIN with.
  const out = harness();
  assert.equal(await removeProfile(adult, { ...out.deps, readProfile: fresh({ ...adult, remembered: false }, []) }), 'removed');
  assert.deepEqual(out.log, [['confirm', 'pa'], ['forget', 'pa', null]]);

  // (4) the server cannot say (unreachable, slow, malformed: null or a rejection) — the label decides: a PIN profile keeps its pad.
  for (const failed of [null, new Error('unreachable')]) {
    const closed = harness({ pins: ['2468'] });
    assert.equal(await removeProfile(adult, { ...closed.deps, readProfile: fresh(failed, []) }), 'removed');
    assert.deepEqual(closed.log, [['confirm', 'pa'], ['pin pad', 'pa'], ['forget', 'pa', '2468']], 'fails closed: the PIN asked');
  }
});

test('Remove: a PIN SET by an admin since the picker was drawn (labelled without one) — the pad, removed only with that PIN; nothing read where no PIN would be asked whatever the server says (the unlocked active profile, a signed-out one)', async () => {
  const reads = [];
  const set = harness({ pins: ['1111', '2468'], current: { activeProfileKey: 'pa', locked: null } }); // (the adult active: the Kid is not the unlocked active one)
  assert.equal(await removeProfile(kid, { ...set.deps, readProfile: fresh({ ...kid, hasPin: true }, reads) }), 'removed');
  assert.deepEqual(set.log, [
    ['confirm', 'pk'], ['pin pad', 'pk'],
    ['forget', 'pk', '1111'], ['pad shows', 'pin_invalid'],
    ['forget', 'pk', '2468'],
  ], 'the pad: a PIN set since the list was read (never removed without it)');
  assert.deepEqual(reads, ['pk']);

  const skipped = [];
  const own = harness({ current: { activeProfileKey: 'pa', locked: null } });
  assert.equal(await removeProfile(adult, { ...own.deps, readProfile: fresh({ ...adult, hasPin: true }, skipped) }), 'removed');
  assert.deepEqual(own.log, [['confirm', 'pa'], ['forget', 'pa', null]], 'the unlocked active profile: no PIN, as before');
  const signedOut = harness();
  assert.equal(await removeProfile({ ...adult, remembered: false }, { ...signedOut.deps, readProfile: fresh({ ...adult, hasPin: true }, skipped) }), 'removed');
  assert.deepEqual(skipped, [], 'no read where its answer cannot change the decision');

  // Declining the confirm removes nothing, whatever the read said (it may already be on its way: it runs beside the sheet).
  const declined = harness({ confirmed: false });
  assert.equal(await removeProfile(adult, { ...declined.deps, readProfile: fresh({ ...adult, hasPin: false }, []) }), 'cancelled');
  assert.deepEqual(declined.log, [['confirm', 'pa']], 'no pad, no forget');
});

test('Remove: the removal pad\'s PIN answered with a refusal no PIN can mend — 403 forbidden (this device may no longer use the profile) or 401 needs_auth (its sign-in ended) — the pad closes and the profile is removed without a PIN (none can be checked, none is needed: a PIN pad is never a dead end); a wrong PIN still stays on the pad', async () => {
  for (const code of ['forbidden', 'needs_auth']) {
    const h = harness({ pins: ['2468'], refuse: code });
    const result = await removeProfile(adult, h.deps);
    assert.equal(h.log.some(([what]) => what === 'pad closes'), true, `${code}: the pad closes (not the refusal shown on a pad that stays)`);
    // A 401 (a device end) lands where a pick's 401 lands — sign-in with the device-end word — once removed.
    assert.equal(result, code === 'needs_auth' ? 'removed-signed-out' : 'removed', `${code}: removed${code === 'needs_auth' ? ', then sign-in (not the picker)' : ''}`);
    assert.deepEqual(h.log, [['confirm', 'pa'], ['pin pad', 'pa'], ['forget', 'pa', '2468'], ['pad closes', code], ['forget', 'pa', null]], code);
  }
  const wrong = harness({ pins: ['1111'] });
  assert.equal(await removeProfile(adult, wrong.deps), 'cancelled');
  assert.deepEqual(wrong.log, [['confirm', 'pa'], ['pin pad', 'pa'], ['forget', 'pa', '1111'], ['pad shows', 'pin_invalid']], 'a wrong PIN: the pad stays, nothing removed');
});

// Remove's fresh read on a SILENT or SLOW server. The read (GET /profiles) waits up to its 4 s bound, plus 4 s per re-list in flight
// before it (auth.cjs readProfile awaits profilesSettled; measured 4,004 / 8,008 ms), and a removal that waited for it after the
// confirm would show only the tile's spinner. The removal waits at most the design wait (1 s) after the confirm; then the cached label decides (fails closed: a PIN profile
// gets its pad), and the read still out is followed: a pad nobody has typed into is dismissed when the read says no PIN is needed
// (removed without one — no PIN sent, nothing minted); a PIN typed meanwhile waits for the read before anything is sent.
// One controlled clock (mock timers) runs the confirm, the read and the design wait.
function slowHarness({ current = { activeProfileKey: 'pk', locked: null } } = {}) {
  const log = [];
  const pad = { submit: null, leave: null, close: null, settle: null };
  let answerRead = null;
  const deps = {
    current: () => current,
    confirm: async (profile) => { log.push(['confirm', profile.key]); return true; },
    readProfile: (key) => { log.push(['read', key]); return new Promise((resolve) => { answerRead = resolve; }); },
    // A pad the case drives: it stays up until the case submits, cancels, or the model closes it (`dismissible` hands the
    // model the pad's close, as views/profiles.js does with openPinPad's).
    askPin: (profile, submit, leave, dismissible) => {
      log.push(['pin pad', profile.key]);
      return new Promise((resolve) => {
        pad.submit = async (pin) => { try { await submit(pin); log.push(['pad unlocked']); resolve(true); } catch (error) { if (leave?.(error) === true) resolve(false); else log.push(['pad shows', error.code]); } };
        pad.close = () => { log.push(['pad dismissed']); resolve(false); };
        dismissible?.(pad.close);
      });
    },
    forget: async (key, options) => { log.push(['forget', key, options?.pin ?? null]); },
  };
  return { log, deps, pad, answer: (facts) => answerRead?.(facts) };
}

test('Remove: a SILENT read — by the design wait (1 s) after the confirm the cached label has decided: a PIN profile\'s pad is up, a profile without one is removed (never only at the read\'s 4 s bound)', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const flush = async () => { for (let i = 0; i < 30; i++) await new Promise((resolve) => setImmediate(resolve)); };
  const run = (profile, h) => { const out = { value: null }; removeProfile(profile, h.deps).then((value) => { out.value = value; }, (error) => { out.value = { error }; }); return out; };
  const a = slowHarness();
  run(adult, a);
  await flush();
  t.mock.timers.tick(1000);
  await flush();
  assert.equal(a.log.some(([what]) => what === 'pin pad'), true, 'the PIN profile\'s pad by the design wait after the confirm (not still waiting for the read)');
  assert.equal(a.log.some(([what]) => what === 'forget'), false, 'nothing removed without its PIN');
  const e = slowHarness({ current: { activeProfileKey: 'pa', locked: null } });
  const removed = run(kid, e);
  await flush();
  t.mock.timers.tick(1000);
  await flush();
  assert.equal(removed.value, 'removed', 'a profile without a PIN: removed by the design wait');
  assert.deepEqual(e.log.filter(([what]) => what === 'forget'), [['forget', 'pk', null]], 'without a PIN');
});

test('Remove — coverage: a silent server — the removal waits at most the design wait (1 s) after the confirm for the fresh read, then the cached label decides (a PIN profile: its pad; none: removed); a late "no PIN needed" dismisses a pad nobody typed into and removes without a PIN; a PIN typed meanwhile is never sent when the read says none is needed', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const flush = async () => { for (let i = 0; i < 30; i++) await new Promise((resolve) => setImmediate(resolve)); };
  const run = (profile, h) => { const out = { value: null }; removeProfile(profile, h.deps).then((value) => { out.value = value; }, (error) => { out.value = { error }; }); return out; };

  // (1) The label says PIN; the read is silent: the pad at 1 s after the confirm (not the spinner until the read's 4 s / 8 s).
  const a = slowHarness();
  const first = run(adult, a);
  await flush();
  t.mock.timers.tick(999);
  await flush();
  assert.equal(a.log.some(([what]) => what === 'pin pad'), false, 'no pad yet at 0.999 s');
  t.mock.timers.tick(1);
  await flush();
  assert.equal(a.log.some(([what]) => what === 'pin pad'), true, 'the pad at the design wait after the confirm (the cached label; fails closed) — not still waiting for the read');
  // The read lands late and says the PIN is gone: the untouched pad is dismissed, the profile removed WITHOUT a PIN.
  a.answer({ ...adult, hasPin: false });
  await flush();
  assert.equal(first.value, 'removed');
  assert.deepEqual(a.log, [['confirm', 'pa'], ['read', 'pa'], ['pin pad', 'pa'], ['pad dismissed'], ['forget', 'pa', null]], 'dismissed; no PIN sent, nothing minted');

  // (2) The same, but a PIN typed before the read lands: it waits for the read — "no PIN needed" → removed without sending it.
  const b = slowHarness();
  const second = run(adult, b);
  await flush();
  t.mock.timers.tick(1000);
  await flush();
  b.pad.submit('1111');
  await flush();
  assert.equal(b.log.some(([what]) => what === 'forget'), false, 'the PIN waits for the read still out');
  b.answer({ ...adult, listed: false });
  await flush();
  assert.equal(second.value, 'removed');
  assert.deepEqual(b.log, [['confirm', 'pa'], ['read', 'pa'], ['pin pad', 'pa'], ['forget', 'pa', null], ['pad unlocked']], 'the PIN never sent');

  // (3) A PIN typed before the read lands, and the read says the PIN is still there: the PIN is checked as before.
  const c = slowHarness();
  const third = run(adult, c);
  await flush();
  t.mock.timers.tick(1000);
  await flush();
  c.pad.submit('2468');
  await flush();
  c.answer({ ...adult, hasPin: true });
  await flush();
  assert.equal(third.value, 'removed');
  assert.deepEqual(c.log, [['confirm', 'pa'], ['read', 'pa'], ['pin pad', 'pa'], ['forget', 'pa', '2468'], ['pad unlocked']]);

  // (4) The read never answers usefully (null at its bound): the untouched pad stays — its PIN decides as before.
  const d = slowHarness();
  const fourth = run(adult, d);
  await flush();
  t.mock.timers.tick(1000);
  await flush();
  d.answer(null);
  await flush();
  assert.equal(fourth.value, null, 'the pad stays up (fails closed)');
  assert.equal(d.log.some(([what]) => what === 'pad dismissed'), false);
  d.pad.submit('2468');
  await flush();
  assert.equal(fourth.value, 'removed');
  assert.deepEqual(d.log.slice(-2), [['forget', 'pa', '2468'], ['pad unlocked']]);

  // (5) The label says NO PIN; the read is silent: removed at the design wait without a PIN (the cached label; the no-answer rule).
  const e = slowHarness({ current: { activeProfileKey: 'pa', locked: null } });
  const fifth = run(kid, e);
  await flush();
  t.mock.timers.tick(999);
  await flush();
  assert.equal(fifth.value, null, 'still waiting at 0.999 s');
  t.mock.timers.tick(1);
  await flush();
  assert.equal(fifth.value, 'removed', 'removed at the design wait (not after the read\'s 4 s / 8 s)');
  assert.deepEqual(e.log, [['confirm', 'pk'], ['read', 'pk'], ['forget', 'pk', null]]);

  // (6) The read answers inside the design wait (0.99 s after the confirm): it decides at once — no pad drawn for a PIN that is gone.
  const f = slowHarness();
  const sixth = run(adult, f);
  await flush();
  t.mock.timers.tick(990);
  f.answer({ ...adult, hasPin: false });
  await flush();
  assert.equal(sixth.value, 'removed');
  assert.deepEqual(f.log, [['confirm', 'pa'], ['read', 'pa'], ['forget', 'pa', null]], 'no pad at all');
});

// The removal pad's way out FAILS CLOSED. Only 403 `forbidden`
// and 401 `needs_auth` take it — keyed on the error CODE, not the bare status (a wrong PIN is a 403 too). A wrong PIN, a 429
// `too_many_attempts`, no answer (the shell call's timeout: `unreachable`) and a 5xx each keep the pad up with its message, and the
// profile stays on the device.
test('Remove: the removal pad\'s way out is keyed on the error CODE — forbidden / needs_auth leave (removed without a PIN); a wrong PIN (403), 429 too_many_attempts, no answer and a 5xx keep the pad up and the profile; a bare 403 / 401 with no code is no way out', async () => {
  const cases = [
    [{ code: 'forbidden', status: 403 }, 'leaves'],
    [{ code: 'needs_auth', status: 401 }, 'leaves'],
    [{ code: 'pin_invalid', status: 403 }, 'stays'],
    [{ code: 'too_many_attempts', status: 429, retryAfterSeconds: 6 }, 'stays'],
    [{ code: 'unreachable', message: 'The server did not answer.' }, 'stays'],
    [{ code: 'internal', status: 500 }, 'stays'],
    [{ status: 403 }, 'stays'],
    [{ status: 401 }, 'stays'],
  ];
  for (const [error, want] of cases) {
    const log = [];
    let present = true;
    const result = await removeProfile(adult, {
      current: () => ({ activeProfileKey: 'pk', locked: null }),
      confirm: async () => true,
      askPin: async (profile, submit, leave) => {
        try {
          await submit('2468');
          return true;
        } catch (failure) {
          if (leave?.(failure) === true) { log.push('pad closes'); return false; }
          log.push(`pad shows ${failure.code ?? failure.status}`);
          return false; // then the user cancels the pad
        }
      },
      forget: async (key, options) => {
        if (options?.pin) throw error;
        present = false;
        log.push('removed without a PIN');
      },
    });
    const label = JSON.stringify(error);
    if (want === 'leaves') {
      assert.deepEqual(log, ['pad closes', 'removed without a PIN'], `${label}: the way out`);
      assert.equal(result, error.code === 'needs_auth' ? 'removed-signed-out' : 'removed', label);
    } else {
      assert.deepEqual(log, [`pad shows ${error.code ?? error.status}`], `${label}: the pad stays with its message`);
      assert.equal(result, 'cancelled', label);
      assert.equal(present, true, `${label}: the profile stays on the device`);
    }
  }
});

// PIN pad state (components/pin-pad-model.js): keys stay focusable when they cannot act, misses, lockout countdown.
import test from 'node:test';
import assert from 'node:assert/strict';
import {
  createPinState, press, erase, canSubmit, complete, submitted, failed, tick, keyStates, lockSeconds, isLocked, PIN_MIN, PIN_MAX, PIN_MESSAGES,
} from '../../renderer/js/components/pin-pad-model.js';

const T = 1_000_000;
const typed = (digits, state = createPinState()) => [...digits].reduce((s, d) => press(s, d, T), state);

test('digits append up to the maximum; anything else is ignored', () => {
  let s = typed('1234');
  assert.equal(s.digits, '1234');
  s = press(s, 'x', T);
  assert.equal(s.digits, '1234');
  s = typed('99999999', s);
  assert.equal(s.digits.length, PIN_MAX);
  assert.equal(erase(s).digits.length, PIN_MAX - 1);
  assert.equal(erase(createPinState()).digits, '');
});

test('Unlock acts from the minimum length on, and never twice while a submit is in flight', () => {
  assert.equal(canSubmit(typed('123'), T), false);
  const ready = typed('1234');
  assert.equal(canSubmit(ready, T), true);
  const busy = submitted(ready);
  assert.equal(canSubmit(busy, T), false);
  assert.equal(press(busy, '5', T).digits, '1234', 'no digit taken while the PIN is being checked');
  assert.equal(erase(busy).digits, '1234');
});

test('keys that cannot act are dimmed but stay in the grid; a submit in flight only ignores them', () => {
  const fresh = keyStates(createPinState(), T);
  assert.deepEqual(fresh.erase, { dim: true, inactive: true }, 'nothing to delete yet');
  assert.deepEqual(fresh.submit, { dim: true, inactive: true }, `fewer than ${PIN_MIN} digits`);
  assert.deepEqual(fresh.digit, { dim: false, inactive: false });
  const busy = keyStates(submitted(typed('1234')), T);
  assert.deepEqual(busy.digit, { dim: false, inactive: true }, 'busy: ignored, not dimmed (no flicker)');
  assert.deepEqual(busy.submit, { dim: false, inactive: true });
  assert.equal(keyStates(typed('12345678'), T).digit.dim, true, 'a full pad dims the digits');
});

test('a wrong PIN clears the digits and says so; typing again clears the message', () => {
  const miss = failed(submitted(typed('1357')), { code: 'pin_invalid' }, T);
  assert.equal(miss.digits, '');
  assert.equal(miss.busy, false);
  assert.equal(miss.message, PIN_MESSAGES.wrong);
  assert.equal(press(miss, '2', T).message, '');
  assert.equal(failed(createPinState(), { code: 'pin_required' }, T).message, PIN_MESSAGES.wrong);
  assert.equal(failed(createPinState(), { message: 'Server unavailable' }, T).message, 'Server unavailable');
  assert.equal(failed(createPinState(), null, T).message, PIN_MESSAGES.failed);
});

test('a lockout locks the pad, counts down in whole seconds and comes back by itself', () => {
  const locked = failed(submitted(typed('1357')), { code: 'too_many_attempts', retryAfterSeconds: 30 }, T);
  assert.equal(isLocked(locked, T), true);
  assert.equal(locked.message, PIN_MESSAGES.locked);
  assert.equal(lockSeconds(locked, T), 30);
  assert.equal(lockSeconds(locked, T + 29_100), 1, 'rounds up: never shows 0 while still locked');
  const keys = keyStates(locked, T + 1000);
  assert.equal(keys.digit.dim, true);
  assert.equal(keys.submit.dim, true);
  assert.equal(press(locked, '1', T + 1000).digits, '', 'no digit taken while locked');
  assert.equal(tick(locked, T + 10_000), locked, 'still locked: unchanged');
  const open = tick(locked, T + 30_000);
  assert.equal(isLocked(open, T + 30_000), false);
  assert.equal(open.message, '');
  assert.equal(lockSeconds(open, T + 30_000), 0);
  assert.equal(keyStates(open, T + 30_000).digit.dim, false);
});

test('a PIN of known length takes that many digits and is complete at its last one', () => {
  const six = typed('1234567', createPinState({ length: 6 }));
  assert.equal(six.digits, '123456', 'no digit past its length');
  assert.equal(complete(six), true);
  assert.equal(canSubmit(six, T), true);
  assert.equal(keyStates(six, T).digit.dim, true, 'digits dim once the PIN is whole');
  const short = typed('12345', createPinState({ length: 6 }));
  assert.equal(complete(short), false);
  assert.equal(canSubmit(short, T), false, 'never submitted short of its length');
  assert.equal(failed(submitted(six), { code: 'pin_invalid' }, T).length, 6, 'a miss keeps the length');
});

test('without a trusted length the pad keeps its explicit Unlock', () => {
  for (const length of [null, undefined, 3, 9, 4.5, '6']) {
    const state = typed('1234', createPinState({ length }));
    assert.equal(state.length, null);
    assert.equal(complete(state), false);
    assert.equal(canSubmit(state, T), true);
  }
});

test('two misses in a row at a known length give the pad back its Unlock (the PIN may have changed length)', () => {
  const miss = (state) => failed(submitted(typed('1234', state)), { code: 'pin_invalid' }, T);
  const once = miss(createPinState({ length: 4 }));
  assert.equal(once.length, 4, 'one typo: still unlocks at the last digit');
  const twice = miss(once);
  assert.equal(twice.length, null);
  const six = typed('123456', twice);
  assert.equal(six.digits, '123456', 'any 4–8 digits again');
  assert.equal(complete(six), false);
  assert.equal(canSubmit(six, T), true, 'Unlock sends them');
});

// PIN pad state (components/pin-pad-model.js): keys stay focusable when they cannot act, misses, lockout countdown.
import test from 'node:test';
import assert from 'node:assert/strict';
import {
  createPinState, press, erase, canSubmit, submitted, failed, tick, keyStates, lockSeconds, isLocked, PIN_MIN, PIN_MAX, PIN_MESSAGES,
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

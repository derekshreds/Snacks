// Gamepad → remote key mapping (renderer/js/core/gamepad.js, pure part).
import test from 'node:test';
import assert from 'node:assert/strict';
import { pressedKey, repeatInterval, FIRST_REPEAT_MS } from '../../renderer/js/core/gamepad.js';

const pad = ({ pressed = [], axes = [0, 0] } = {}) => ({
  buttons: Array.from({ length: 17 }, (_, index) => ({ pressed: pressed.includes(index) })),
  axes,
});

test('D-pad and face buttons map to remote keys', () => {
  assert.equal(pressedKey(pad({ pressed: [12] })), 'ArrowUp');
  assert.equal(pressedKey(pad({ pressed: [13] })), 'ArrowDown');
  assert.equal(pressedKey(pad({ pressed: [14] })), 'ArrowLeft');
  assert.equal(pressedKey(pad({ pressed: [15] })), 'ArrowRight');
  assert.equal(pressedKey(pad({ pressed: [0] })), 'Enter');
  assert.equal(pressedKey(pad({ pressed: [1] })), 'Escape');
  assert.equal(pressedKey(pad({ pressed: [9] })), 'MediaPlayPause');
});

test('nothing pressed and a resting stick give no key', () => {
  assert.equal(pressedKey(pad()), null);
  assert.equal(pressedKey(pad({ axes: [0.3, -0.4] })), null);
});

test('the left stick moves along its dominant axis', () => {
  assert.equal(pressedKey(pad({ axes: [0.9, 0.2] })), 'ArrowRight');
  assert.equal(pressedKey(pad({ axes: [-0.8, 0.5] })), 'ArrowLeft');
  assert.equal(pressedKey(pad({ axes: [0.1, 0.95] })), 'ArrowDown');
  assert.equal(pressedKey(pad({ axes: [0.2, -0.7] })), 'ArrowUp');
});

test('buttons win over the stick (D-pad while the stick drifts)', () => {
  assert.equal(pressedKey(pad({ pressed: [12], axes: [0.9, 0] })), 'ArrowUp');
});

test('held direction: first repeat at 300 ms, 120 ms until 1 s, then accelerating to 70 ms at 2 s', () => {
  assert.equal(FIRST_REPEAT_MS, 300);
  assert.equal(repeatInterval(400), 120);
  assert.equal(repeatInterval(1000), 120);
  assert.equal(repeatInterval(1500), 95);
  assert.equal(repeatInterval(2000), 70);
  assert.equal(repeatInterval(5000), 70);
  for (let t = 1000; t < 2000; t += 100) assert.ok(repeatInterval(t + 100) <= repeatInterval(t), 'never slows down');
});

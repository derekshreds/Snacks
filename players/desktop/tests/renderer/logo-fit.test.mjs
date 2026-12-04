// Title logos are contained in their box (core/images.js logoFit, shared by Home's panel and the detail header), as on
// the TV: a title that has a logo always shows it.
import test from 'node:test';
import assert from 'node:assert/strict';
import { logoFit } from '../../renderer/js/core/images.js';

// The detail header's logo slot at 1920×1080: 512 × 152 CSS px.
const BOX = { boxW: 512, boxH: 152 };

test('a 500 px fixture logo at 1920@2 shows, contained in its box (as on the TV)', () => {
  assert.deepEqual(logoFit({ ...BOX, fileW: 500, fileH: 150, dpr: 2 }), { width: 507, height: 152 });
});

test('a tiny logo still shows, contained in its box: a title with a logo never falls back to text', () => {
  assert.deepEqual(logoFit({ ...BOX, fileW: 200, fileH: 60, dpr: 1 }), { width: 507, height: 152 });
});

test('the same logo at 3840@1 (box ×2) is contained in the larger box (never shown as text)', () => {
  const fit = logoFit({ boxW: 1024, boxH: 304, fileW: 780, fileH: 234, dpr: 1 });
  assert.deepEqual(fit, { width: 1013, height: 304 });
});

test('a large enough logo is contained in its box, drawn at ≤ 1 file px per device px', () => {
  const fit = logoFit({ ...BOX, fileW: 1920, fileH: 576, dpr: 2 });
  assert.deepEqual(fit, { width: 507, height: 152 });
  assert.ok(fit.width * 2 <= 1920);
});

test('missing or broken sizes never draw a logo', () => {
  assert.equal(logoFit({ ...BOX, fileW: 0, fileH: 0, dpr: 2 }), null);
  assert.equal(logoFit({ boxW: 0, boxH: 0, fileW: 500, fileH: 150 }), null);
});

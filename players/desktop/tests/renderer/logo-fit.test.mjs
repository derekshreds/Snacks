// Title logos are never upscaled (core/images.js logoFit, shared by Home's panel and the detail header).
import test from 'node:test';
import assert from 'node:assert/strict';
import { logoFit, LOGO_MIN_SHARE } from '../../renderer/js/core/images.js';

// The detail header's logo slot at 1920×1080: 512 × 152 CSS px.
const BOX = { boxW: 512, boxH: 152 };

test('a 500 px fixture logo at 1920@2 would be upscaled 2×: the display-type title shows instead', () => {
  // 500×150 file → contained at 507×152 CSS px = 1013 device px from a 500 px file.
  assert.equal(logoFit({ ...BOX, fileW: 500, fileH: 150, dpr: 2 }), null);
});

test('the same logo at 3840@1 (box ×2) is capped at its file width when that still fills ≥ 60 %', () => {
  const fit = logoFit({ boxW: 1024, boxH: 304, fileW: 780, fileH: 234, dpr: 1 });
  assert.deepEqual(fit, { width: 780, height: 234 });
  assert.ok(fit.width >= 1013 * LOGO_MIN_SHARE);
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

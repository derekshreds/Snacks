// The Home preview's fades (components/preview-model.js): the poster rise, the dissolve of the video
// over its own frame 0 (no brightness step from the compositor), the curtain at the clip's end, the 160 ms stop, every
// one ≤ 120 ms under reduced motion, and a fade cut short going back from where it is.
import test from 'node:test';
import assert from 'node:assert/strict';
import { previewFade, fadeOutFrom, PREVIEW_FADES, REDUCED_FADE_MS } from '../../renderer/js/components/preview-model.js';

test('preview fades: rise 600, handover 250 (a dissolve, not a cut), curtain 600, stop 160', () => {
  assert.equal(previewFade('rise'), 600);
  assert.equal(previewFade('handover'), 250);
  assert.ok(previewFade('handover') >= 200 && previewFade('handover') <= 300, 'the handover takes 200–300 ms');
  assert.equal(previewFade('in'), 600);
  assert.equal(previewFade('out'), 160);
  assert.equal(previewFade('return'), 300, 'a pointer stop fades with the stage\'s eased return');
  assert.equal(previewFade('curtain'), 600, 'the clip fades to the decoded still');
  assert.throws(() => previewFade('nope'), RangeError);
});

test('reduced motion: every preview fade is at most 120 ms', () => {
  for (const kind of Object.keys(PREVIEW_FADES)) assert.ok(previewFade(kind, { reduced: true }) <= REDUCED_FADE_MS, kind);
  assert.equal(previewFade('rise', { reduced: true }), 120, 'Play preview: the poster hand-over still happens, quickly');
});

test('a fade cut short goes back from where it is, never from full strength', () => {
  assert.deepEqual(fadeOutFrom(1), { from: 1, ms: 160 });
  assert.deepEqual(fadeOutFrom(0.5), { from: 0.5, ms: 80 });
  assert.deepEqual(fadeOutFrom(0.2), { from: 0.2, ms: 60 }, 'never shorter than 60 ms');
  assert.equal(fadeOutFrom(0), null, 'nothing up: nothing to fade');
  assert.deepEqual(fadeOutFrom(undefined), { from: 1, ms: 160 }, 'no timing: fully up');
  assert.deepEqual(fadeOutFrom(1, { duration: previewFade('curtain') }), { from: 1, ms: 600 });
});

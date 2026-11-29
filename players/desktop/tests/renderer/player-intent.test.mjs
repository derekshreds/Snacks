// Play intent and the resume guard: a recovery that leaves the element paused
// never reads as the viewer's pause, and playback resumes once the media is ready.
import test from 'node:test';
import assert from 'node:assert/strict';
import { shouldResume, pauseKind, RESUME_RETRY_MS } from '../../renderer/js/player/intent-model.js';

const ready = { intent: 'play', held: false, paused: true, ended: false, readyState: 4, bufferAhead: 30, pending: false, sinceAttempt: Infinity };

test('resume guard: the viewer wants playback, the element is paused with media ready → play()', () => {
  assert.equal(shouldResume(ready), true);
  assert.equal(shouldResume({ ...ready, readyState: 3, bufferAhead: 0 }), true, 'HAVE_FUTURE_DATA');
  assert.equal(shouldResume({ ...ready, readyState: 2, bufferAhead: 0.6 }), true, 'current data with a little buffered ahead');
});

test('resume guard: never against the viewer, a card or a stopped session, and not before the media is ready', () => {
  assert.equal(shouldResume({ ...ready, intent: 'pause' }), false, 'the viewer paused');
  assert.equal(shouldResume({ ...ready, held: true }), false, 'a card, still watching, an ended or held session');
  assert.equal(shouldResume({ ...ready, paused: false }), false, 'already playing');
  assert.equal(shouldResume({ ...ready, ended: true }), false, 'the title finished');
  assert.equal(shouldResume({ ...ready, readyState: 2, bufferAhead: 0.2 }), false, 'nothing ahead yet');
  assert.equal(shouldResume({ ...ready, readyState: 0, bufferAhead: 0 }), false, 'just re-attached (emptied)');
  assert.equal(shouldResume({ ...ready, pending: true }), false, 'one play() at a time');
  assert.equal(shouldResume({ ...ready, sinceAttempt: RESUME_RETRY_MS - 1 }), false, 'rate-limited');
  assert.equal(shouldResume({ ...ready, sinceAttempt: RESUME_RETRY_MS }), true);
});

test('pause events: the media pausing itself while the viewer wants playback is not a pause', () => {
  assert.equal(pauseKind({ intent: 'play', mediaBusy: true }), 'media', 'decode error, reset, reload: show buffering, resume');
  assert.equal(pauseKind({ intent: 'pause', mediaBusy: true }), 'viewer');
  assert.equal(pauseKind({ intent: 'play', held: true, mediaBusy: true }), 'viewer', 'a card or a stopped session shows paused');
  assert.equal(pauseKind({ intent: 'play', ended: true }), 'ended');
  assert.equal(pauseKind({ intent: 'play' }), 'viewer', 'nothing of ours in flight: the viewer paused (the PiP window\'s close)');
});

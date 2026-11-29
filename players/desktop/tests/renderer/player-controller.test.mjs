// The player controller's decisions (renderer/js/player/controller-model.js): the paused takeover, the
// "stopped from another device" card and the released Play's offer, the slow-link cap (with a scripted
// stall on fake clocks through the real stall model and growth meter), and the carried track choice in the next title's
// create. These are the rules player.js wires, covered here without the opt-in live suite (tests/ui/live.test.mjs).
// Run: node --test tests/renderer/
import test from 'node:test';
import assert from 'node:assert/strict';
import {
  deviceChoice, userStateAction, releasePlan, stoppedCard, releasedPlay, offerCard, stallExcused, linkThroughput, stallStep, carrying, carriedCreate,
  SEEK_WAIT_MS, BUSY_WAIT_MS,
} from '../../renderer/js/player/controller-model.js';
import { createStallModel, createGrowthMeter, stallCap, STALL_WAIT_MS } from '../../renderer/js/player/stall-model.js';
import { describeAudio, describeSubtitle } from '../../renderer/js/player/track-carry.js';

const T0 = Date.parse('2026-11-06T10:00:00Z'); // this device's session started
const iso = (ms) => new Date(ms).toISOString();
/** What another device stored at `seconds`, `after` ms after this session started. */
const elsewhere = (seconds, after = 60_000, extra = {}) => ({ positionSeconds: seconds, lastPlayedAt: iso(T0 + after), completed: false, ...extra });

/** Lazy inputs that count their reads (the playhead must not be read for another title's change). */
function lazy(values) {
  const reads = { stored: 0, local: 0, own: 0 };
  return {
    reads,
    stored: () => { reads.stored += 1; return values.stored; },
    local: () => { reads.local += 1; return values.local; },
    own: () => { reads.own += 1; return values.own ?? []; },
  };
}

const watching = { reporting: true, released: false, paused: true, intent: 'pause', ended: false, busy: false };
const base = (overrides = {}) => {
  const inputs = lazy({ stored: elsewhere(3000), local: 1804, own: [1800] });
  return { inputs, args: { open: true, itemId: 26, changed: new Set([26]), stoppedBy: null, watch: { ...watching }, since: T0, duration: 3300, creditsStart: 3200, ...inputs, ...overrides } };
};

// ---- The paused takeover -------------------------------------------------------------------------------------------

test('userStateAction: a paused title another device played on is released; every guard keeps the session', () => {
  let { args } = base();
  assert.equal(userStateAction(args), 'release', 'paused by the viewer, another device stored 50:00 after this session started');
  const kept = {
    'the player is closed': { open: false },
    'another title changed': { changed: new Set([99]) },
    'no item': { itemId: null },
    'no reporter (nothing to let go)': { watch: { ...watching, reporting: false } },
    'already released': { watch: { ...watching, released: true } },
    'playing': { watch: { ...watching, paused: false } },
    'paused by the media, not the viewer (a load or recovery)': { watch: { ...watching, intent: 'play' } },
    'the title ended here': { watch: { ...watching, ended: true } },
    'a stop, recreate, bridge or reconnect is going on': { watch: { ...watching, busy: true } },
  };
  for (const [why, change] of Object.entries(kept)) {
    ({ args } = base(change));
    assert.equal(userStateAction(args), null, why);
  }
});

test('userStateAction: this device\'s own echo, an older write or a small move is no takeover; a finish elsewhere is', () => {
  const at = (stored, own = [1800], local = 1804) => {
    const inputs = lazy({ stored, local, own });
    return userStateAction({ ...base().args, ...inputs });
  };
  assert.equal(at(elsewhere(1801)), null, 'its own save coming back (±2 s)');
  assert.equal(at(elsewhere(3000, -5_000)), null, 'written before this session started');
  assert.equal(at(elsewhere(1812)), null, 'within 10 s of the playhead');
  assert.equal(at(elsewhere(3000), [3000]), null, 'a position this device stored itself');
  assert.equal(at(elsewhere(3300, 60_000, { completed: true })), 'release', 'finished on another device');
  assert.equal(at(elsewhere(3300, 60_000, { completed: true }), [1800], 3290), null, 'finished, and this device is at the end itself');
  assert.equal(at(null), null, 'nothing stored');
});

test('userStateAction: the stopped card follows the other device\'s writes; the playhead is read only when needed', () => {
  let { args, inputs } = base({ stoppedBy: 'revoked' });
  assert.equal(userStateAction(args), 'refresh-card');
  ({ args, inputs } = base({ stoppedBy: 'admin', watch: { ...watching, reporting: false } }));
  assert.equal(userStateAction(args), 'refresh-card', 'stopped by the server: the same card');
  assert.deepEqual(inputs.reads, { stored: 0, local: 0, own: 0 });
  ({ args } = base({ stoppedBy: 'source_changed' }));
  assert.equal(userStateAction(args), 'release', 'another card is not the stopped card: the takeover rule applies');
  ({ args, inputs } = base({ changed: new Set([99]) }));
  userStateAction(args);
  assert.deepEqual(inputs.reads, { stored: 0, local: 0, own: 0 }, 'another title: nothing read');
  ({ args, inputs } = base({ watch: { ...watching, paused: false } }));
  userStateAction(args);
  assert.equal(inputs.reads.local, 0, 'playing: the playhead is not read');
});

test('releasePlan: the DELETE carries no position, and the released record keeps this device\'s', () => {
  let reads = 0;
  const position = () => { reads += 1; return 1804.2; };
  const ok = { open: true, hasSession: true, reporting: true, released: false, busy: false, reason: 'takeover', position };
  assert.deepEqual(releasePlan(ok), { endPosition: null, released: { reason: 'takeover', position: 1804.2 } });
  assert.equal(reads, 1);
  for (const [why, change] of Object.entries({ closed: { open: false }, 'no session': { hasSession: false }, 'no reporter': { reporting: false }, 'already released': { released: true }, busy: { busy: true } })) {
    assert.equal(releasePlan({ ...ok, ...change }), null, why);
  }
  assert.equal(reads, 1, 'nothing to let go: the playhead is not read');
  assert.deepEqual(releasePlan({ ...ok, reason: 'idle' }).released.reason, 'idle');
});

// ---- The stopped card, the released Play ---------------------------------------------------------------------------

const inputs = { saved: { positionSeconds: 1800, at: T0 + 30_000 }, since: T0, duration: 3300, creditsStart: 3200 };

test('stoppedCard: another device watched on — "Resume from 50:00" first, this device\'s position second', () => {
  const card = stoppedCard({ reason: 'revoked', position: 1803.5, stored: elsewhere(3000), ...inputs, hasNext: true });
  assert.equal(card.kind, 'ended');
  assert.equal(card.title, 'Playback was stopped from another device');
  assert.equal(card.choice, 'elsewhere');
  assert.equal(card.text, 'It was watched to 50:00 there.');
  assert.deepEqual(card.actions, [
    { label: 'Resume from 50:00', primary: true, icon: 'play', act: 'resume', position: 3000 },
    { label: 'Resume from 30:03', icon: 'play', act: 'resume', position: 1803.5 },
    { label: 'Back', act: 'back' },
  ]);
  assert.equal(stoppedCard({ reason: 'admin', position: 1803.5, stored: elsewhere(3000), ...inputs }).title, 'Playback was stopped by the server');
});

test('stoppedCard: nothing newer elsewhere — Resume here; finished elsewhere — the next episode first, if any', () => {
  const local = stoppedCard({ reason: 'revoked', position: 1803.5, stored: elsewhere(1801, 60_000), ...inputs });
  assert.equal(local.choice, 'local', 'the stored position is this device\'s own save');
  assert.deepEqual(local.actions, [{ label: 'Resume', primary: true, icon: 'play', act: 'resume' }, { label: 'Back', act: 'back' }]);
  assert.equal(stoppedCard({ reason: 'revoked', position: 1803.5, stored: null, ...inputs }).choice, 'local', 'nothing known yet');
  const done = elsewhere(3300, 60_000, { completed: true });
  assert.deepEqual(stoppedCard({ reason: 'revoked', position: 1803.5, stored: done, ...inputs, hasNext: true }).actions.map((a) => [a.label, a.act, Boolean(a.primary)]),
    [['Play next episode', 'next', true], ['Resume from 30:03', 'resume', false], ['Back', 'back', false]]);
  assert.deepEqual(stoppedCard({ reason: 'revoked', position: 1803.5, stored: done, ...inputs, hasNext: false }).actions.map((a) => [a.label, Boolean(a.primary)]),
    [['Resume from 30:03', true], ['Back', false]], 'no next episode: Resume here is the primary');
  assert.equal(stoppedCard({ reason: 'revoked', position: 3290, stored: done, ...inputs }).choice, 'local', 'this device was at the end too');
});

test('releasedPlay and offerCard: Play on a released session resumes here or offers the newer position', () => {
  const local = deviceChoice({ local: 1804, stored: elsewhere(1801), ...inputs });
  assert.equal(local.kind, 'local');
  assert.equal(releasedPlay(local), 'resume');
  const there = deviceChoice({ local: 1804, stored: elsewhere(3000), ...inputs });
  assert.deepEqual(there, { kind: 'elsewhere', position: 3000, local: 1804 });
  assert.equal(releasedPlay(there), 'offer');
  const card = offerCard({ choice: there });
  assert.equal(card.kind, 'resume');
  assert.equal(card.title, 'Watched on another device');
  assert.equal(card.text, 'It was left at 50:00 there.');
  assert.deepEqual(card.actions, [
    { label: 'Resume from 50:00', primary: true, icon: 'play', act: 'resume', position: 3000 },
    { label: 'Resume here from 30:04', act: 'resume', position: 1804 },
    { label: 'Back', act: 'back' },
  ]);
  const finished = deviceChoice({ local: 1804, stored: elsewhere(3300, 60_000, { completed: true }), ...inputs });
  assert.equal(finished.kind, 'finished');
  assert.equal(releasedPlay(finished), 'offer');
  assert.deepEqual(offerCard({ choice: finished, hasNext: true }).actions.map((a) => [a.label, a.act, a.position ?? null, Boolean(a.primary)]),
    [['Play next episode', 'next', null, true], ['Watch from 30:04', 'resume', 1804, false], ['Back', 'back', null, false]]);
  assert.equal(offerCard({ choice: finished }).actions[0].label, 'Watch from 30:04', 'no next episode: watch from here first');
  assert.equal(deviceChoice({ local: 1804, stored: elsewhere(3000, -1000), ...inputs }).kind, 'local', 'written before this device\'s last save');
});

// ---- A link slower than a single-variant video ---------------------------------------------------------------------

const directPlay = { method: 'directPlay', variants: [{ bitrate: 2_330_000 }] };
const hdr = { method: 'directStream', variants: [{ bitrate: 478_000 }] };
const ladder = { method: 'transcode', variants: [{ bitrate: 994_000 }, { bitrate: 2_500_000 }] };

test('stallExcused: a start, a seek, a load in flight or a busy server explains a wait; otherwise it is the link\'s', () => {
  const ok = { firstFrame: true, seeking: false, sinceSeekMs: 10_000, mediaBusy: false, sinceBusyMs: null };
  assert.equal(stallExcused(ok), false);
  assert.equal(stallExcused({ ...ok, firstFrame: false }), true, 'before the first frame');
  assert.equal(stallExcused({ ...ok, seeking: true }), true, 'during a seek');
  assert.equal(stallExcused({ ...ok, sinceSeekMs: SEEK_WAIT_MS - 1 }), true, 'just after a seek');
  assert.equal(stallExcused({ ...ok, sinceSeekMs: SEEK_WAIT_MS }), false);
  assert.equal(stallExcused({ ...ok, mediaBusy: true }), true, 'a load or recovery the player started');
  assert.equal(stallExcused({ ...ok, sinceBusyMs: BUSY_WAIT_MS - 1 }), true, 'a fresh 503 / 502 / 504');
  assert.equal(stallExcused({ ...ok, sinceBusyMs: BUSY_WAIT_MS }), false, 'an old one');
});

test('stallExcused: an audio rendition answered busy with Retry-After 10 — a wait that starts 9 s after that answer, before the next one, is the server\'s (the loader excuses only main-video holds)', () => {
  const ok = { firstFrame: true, seeking: false, sinceSeekMs: 60_000, mediaBusy: false };
  // The audio segment's 503 came 9 s ago and its retry is due at 10 s: no answer, no main-segment hold, in between.
  assert.equal(stallExcused({ ...ok, sinceBusyMs: 9_000 }), true, 'between two answers of a long Retry-After: the server\'s wait');
  assert.equal(stallExcused({ ...ok, sinceBusyMs: 30_000 }), true, 'three Retry-Afters of 10 s on: still the busy spell');
  assert.equal(stallExcused({ ...ok, sinceBusyMs: 60_000 }), false, 'a minute after the last answer: the link\'s again');
});

test('linkThroughput: HLS uses the engine\'s estimate, Direct Play the buffered end\'s growth × the bitrate', () => {
  assert.equal(linkThroughput({ kind: 'hls', measuredBandwidth: 900_000, growthRate: 5, bitrate: 1 }), 900_000);
  assert.ok(Number.isNaN(linkThroughput({ kind: 'hls', measuredBandwidth: null })));
  assert.equal(linkThroughput({ kind: 'native', measuredBandwidth: 900_000, growthRate: 0.5, bitrate: 2_000_000 }), 1_000_000);
  assert.ok(Number.isNaN(linkThroughput({ kind: 'native', growthRate: null, bitrate: 2_000_000 })), 'not measured yet');
});

test('stallStep: one variant, a slow link and a stall → the cap; every guard holds it back', () => {
  let measured = 0;
  let asked = 0;
  const step = (change = {}) => stallStep({
    session: directPlay, disarmed: false, released: false, asked: false, blocked: false,
    measure: () => { measured += 1; return 1_000_000; }, stalled: () => { asked += 1; return true; }, ...change,
  });
  assert.deepEqual(step(), { slow: true, cap: stallCap(1_000_000) });
  assert.equal(stallCap(1_000_000), 800_000);
  assert.deepEqual(step({ session: hdr, measure: () => 233_463 / 0.8 }), { slow: true, cap: stallCap(233_463 / 0.8) }, 'HDR passthrough: one variant too');
  measured = 0;
  asked = 0;
  assert.deepEqual(step({ session: ladder }), { slow: false, cap: null }, 'a ladder: hls.js steps down by itself');
  assert.deepEqual(step({ disarmed: true }), { slow: false, cap: null }, 'the viewer lifted the cap for this title');
  assert.deepEqual(step({ released: true }), { slow: false, cap: null }, 'released: nothing plays');
  assert.equal(measured, 0, 'not measured when no cap could follow');
  assert.deepEqual(step({ measure: () => 2_330_000 * 1.2 }), { slow: false, cap: null }, 'the link carries the video');
  assert.deepEqual(step({ measure: () => NaN }), { slow: false, cap: null }, 'not measured yet');
  assert.equal(asked, 0, 'stalled() is read only for a slow link');
  assert.deepEqual(step({ asked: true }), { slow: true, cap: null }, 'once per title');
  assert.deepEqual(step({ blocked: true }), { slow: true, cap: null }, 'a card, a quality change or a server wait');
  assert.deepEqual(step({ stalled: () => false }), { slow: true, cap: null }, 'slow, but the waits are no stall yet');
});

/**
 * The player's slow-link cap wiring on fake clocks (player.js #stallWait / #stallTick / #applyStallCap): 'waiting' starts a wait
 * (excused or not; a counting one with none other in the window starts a new spell), a tick every second samples the
 * buffered end with the counting wait's age and asks stallStep; a cap asks once. The media: the link brings `link` b/s
 * every second, waiting or playing; the pipeline sees it at once, except `held` — { at: second, seconds } of link time the
 * receiving side held while the renderer was starved, landing in the pipeline in one burst at that second.
 */
function stallRun({ session, link, kind = 'native', excuse = {}, seconds = 12, waits = [[0, seconds]], measuredBandwidth = null, held = [] }) {
  let clock = 0;
  const now = () => clock;
  const stall = createStallModel({ now });
  const growth = createGrowthMeter({ now });
  const bitrate = session.variants[0].bitrate;
  const perSecond = link / bitrate; // media seconds the link brings in a wall-clock second
  let received = 30; // the buffered end the link has delivered
  let backlog = 0; // delivered, not yet in the pipeline
  let asked = false;
  const caps = [];
  const slow = [];
  for (let t = 0; t <= seconds; t += 1) {
    clock = t * 1000;
    for (const h of held) if (h.from === t) backlog += h.seconds * perSecond; // held back from here …
    for (const h of held) if (h.at === t) backlog = 0; // … and landing in one burst here
    const visible = received - backlog;
    const wait = waits.find(([from, to]) => t >= from && t < to);
    if (wait && !stall.waiting) {
      const fresh = stall.tally().ms === 0;
      const excused = stallExcused({ firstFrame: true, seeking: false, sinceSeekMs: Infinity, mediaBusy: false, sinceBusyMs: null, ...excuse });
      stall.waitStart({ excused });
      if (fresh && !excused) growth.reset();
    } else if (!wait && stall.waiting) {
      stall.waitEnd();
    }
    if (stall.waiting) {
      const step = stallStep({
        session, disarmed: false, released: false, asked, blocked: false,
        measure: () => {
          if (kind === 'native') growth.sample(visible, { waitingMs: stall.waitAge() });
          return linkThroughput({ kind, measuredBandwidth, growthRate: growth.rate(), bitrate });
        },
        stalled: () => stall.stalled(),
      });
      slow.push(step.slow);
      if (step.cap !== null) {
        asked = true;
        caps.push({ at: t, cap: step.cap });
      }
    }
    received += perSecond;
  }
  return { caps, slow };
}

test('the slow-link cap end to end: Direct Play 2.33 Mb/s on a 1 Mb/s link asks for one cap once the waits make a stall; excused waits and a fast link ask for none', () => {
  const slowDp = stallRun({ session: directPlay, link: 1_000_000 });
  assert.equal(slowDp.caps.length, 1, `one PATCH per title (${JSON.stringify(slowDp.caps)})`);
  assert.equal(slowDp.caps[0].at, STALL_WAIT_MS / 1000, 'at 6 s of waiting (one long wait)');
  assert.ok(Math.abs(slowDp.caps[0].cap - 800_000) <= 1, `≈ 0.8 × the measured 1 Mb/s (${slowDp.caps[0].cap})`);
  assert.deepEqual(slowDp.slow.slice(0, 4), [false, false, false, false], 'no reading yet: the spell starts a second into the wait and spans 3 s');
  assert.ok(slowDp.slow.slice(4).every(Boolean), 'then measured slow on every tick');
  // Two waits of ≥ 1 s within the window: a stall at the second one, before 6 s of waiting add up; the reading spans the
  // playing between them.
  const twice = stallRun({ session: directPlay, link: 1_000_000, seconds: 8, waits: [[0, 2], [4, 7]] });
  assert.deepEqual(twice.caps.map((c) => c.at), [5], 'at the second wait\'s first tick after a second of it');
  assert.ok(Math.abs(twice.caps[0].cap - 800_000) <= 1, `the spell's rate, the playing included (${twice.caps[0].cap})`);
  // Controls: no cap.
  assert.deepEqual(stallRun({ session: directPlay, link: 1_000_000, excuse: { sinceSeekMs: 500 } }).caps, [], 'a seek\'s wait');
  assert.deepEqual(stallRun({ session: directPlay, link: 1_000_000, excuse: { firstFrame: false } }).caps, [], 'the start');
  assert.deepEqual(stallRun({ session: directPlay, link: 3_000_000 }).caps, [], 'a link that carries it');
  assert.deepEqual(stallRun({ session: ladder, link: 300_000, kind: 'hls', measuredBandwidth: 300_000 }).caps, [], 'a ladder (ABR steps down)');
  // HLS with one variant (HDR10 passthrough at 0.5 Mb/s): the engine's estimate.
  const hls = stallRun({ session: hdr, link: 291_829, kind: 'hls', measuredBandwidth: 291_829 });
  assert.deepEqual(hls.caps, [{ at: 6, cap: stallCap(291_829) }]);
});

test('the slow-link cap on a busy machine: bytes held on the receiving side and landing in a burst as a wait begins do not inflate the cap', () => {
  const link = 1_000_000;
  const within = (cap) => cap >= 0.6 * link && cap <= 0.95 * link;
  // One long wait whose first moment drains 1.5 s of held link time (the renderer was starved while it played).
  const one = stallRun({ session: directPlay, link, held: [{ from: 0, at: 0, seconds: 0 }, { from: 0, at: 1, seconds: 1.5 }] });
  assert.equal(one.caps.length, 1);
  assert.ok(within(one.caps[0].cap), `0.6–0.95 × the link (${one.caps[0].cap}): the spell starts after the burst`);
  // Two waits; 2 s of link time held while the picture played, landing at the second wait's start: inside the spell.
  const two = stallRun({ session: directPlay, link, seconds: 9, waits: [[0, 2], [5, 9]], held: [{ from: 3, at: 5, seconds: 2 }] });
  assert.equal(two.caps.length, 1);
  assert.ok(within(two.caps[0].cap), `0.6–0.95 × the link (${two.caps[0].cap}): a burst inside the spell only moves bytes in time`);
  // A burst in each wait's first moment, three waits: still the link's rate.
  const three = stallRun({ session: directPlay, link, seconds: 12, waits: [[0, 2], [4, 6], [8, 12]], held: [{ from: 2, at: 4, seconds: 1.2 }, { from: 6, at: 8, seconds: 1.2 }] });
  assert.ok(three.caps.length === 1 && within(three.caps[0].cap), `${JSON.stringify(three.caps)}`);
});

// ---- The viewer's track choice into the next title's create --------------------------------------------------------

const nextDetail = {
  id: 56,
  versions: [{
    id: 41,
    audio: [
      { index: 1, codec: 'aac', channels: 2, language: 'eng', title: 'English', default: true },
      { index: 2, codec: 'ac3', channels: 6, language: 'spa', title: 'Spanish 5.1', default: false },
    ],
    subtitles: [
      { id: 'e3', codec: 'subrip', language: 'eng', title: 'English', forced: false, imageBased: false },
      { id: 's9', codec: 'subrip', language: 'spa', title: 'Spanish (Forced)', forced: true, imageBased: false },
    ],
  }],
};
const request = { itemId: 56, versionId: null, startPositionSeconds: null };
const chosen = { audio: describeAudio({ language: 'spa', channels: 6, codec: 'ac3' }), subtitle: describeSubtitle({ language: 'eng', label: 'English' }) };

test('carriedCreate: one version — the POST carries its audio index and subtitle id', () => {
  assert.deepEqual(carriedCreate({ request, carry: chosen, detail: nextDetail, playingLanguage: 'spa' }), {
    request: { itemId: 56, versionId: 41, startPositionSeconds: null, audioIndex: 2, subtitleId: 'e3', soleVersion: true },
    pending: null,
  });
  assert.deepEqual(carriedCreate({ request, carry: { audio: null, subtitle: 'off' }, detail: nextDetail, playingLanguage: 'spa' }).request,
    { ...request, versionId: 41, audioIndex: null, subtitleId: 's9', soleVersion: true }, 'off keeps forced subtitles in the language playing');
  assert.deepEqual(carriedCreate({ request, carry: { audio: describeAudio({ language: 'fra', channels: 2 }), subtitle: null }, detail: nextDetail }),
    { request, pending: null }, 'nothing matches: the profile\'s preferences (the request as it was)');
});

test('carriedCreate: several versions or no detail — the match waits for the session; carrying() gates the read', () => {
  const two = { ...nextDetail, versions: [nextDetail.versions[0], { ...nextDetail.versions[0], id: 42 }] };
  assert.deepEqual(carriedCreate({ request, carry: chosen, detail: two, playingLanguage: 'eng' }), { request, pending: { playingLanguage: 'eng' } });
  assert.deepEqual(carriedCreate({ request, carry: chosen, detail: null, playingLanguage: 'eng' }), { request, pending: { playingLanguage: 'eng' } }, 'the read timed out');
  assert.equal(carrying(chosen), true);
  assert.equal(carrying({ audio: null, subtitle: 'off' }), true, 'subtitles turned off is a choice too');
  assert.equal(carrying({ audio: null, subtitle: null }), false, 'a title started from the app: nothing to read');
  assert.equal(carrying(null), false);
});

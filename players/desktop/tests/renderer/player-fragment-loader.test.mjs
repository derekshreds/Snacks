// The fragment loader: every `503 capacity` answer of a segment or init is asked again inside the loader
// after the server's Retry-After and never reaches hls.js (whose error controller would hold one such error against the
// rung for the rest of the session: hls.js 1.7.3 error-controller.ts 324–326, abr-controller.ts 985–989); its reason and
// estimate are read from the body and headers; a 2xx after the polls goes on to hls.js as usual, with its producer.
import test from 'node:test';
import assert from 'node:assert/strict';
import {
  createFragmentLoader, readCapacityAnswer, pollDelayMs, producerOf, decodeBody, POLL_MIN_MS, POLL_MAX_MS, POLL_DEFAULT_MS, POLL_CAP_MS,
} from '../../renderer/js/player/fragment-loader.js';
import { FakeXhrLoader, fragmentContext } from './fixtures/fake-xhr-loader.mjs';

const SEG = 'snacks://app/api/media/v1/playback/sessions/ps_a/video/1080/p1/300.m4s';
const INIT = 'snacks://app/api/media/v1/playback/sessions/ps_a/video/1080/p1/init/300.mp4';
const preparing = (readyInSeconds) => ({ error: 'capacity', message: 'This part of the video is being prepared…', retryAfterSeconds: 4, reason: 'preparing', ...(readyInSeconds === undefined ? {} : { readyInSeconds }) });

function run(t, { onAnswer = () => {}, onLoaded = () => {} } = {}) {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  let clock = 1000;
  t.mock.method(performance, 'now', () => clock);
  const answers = [];
  const loaded = [];
  const Loader = createFragmentLoader(FakeXhrLoader, {
    onAnswer: (answer) => { answers.push(answer); onAnswer(answer); },
    onLoaded: (info) => { loaded.push(info); onLoaded(info); },
  });
  const outcomes = [];
  const callbacks = {
    onSuccess: (response) => outcomes.push(['success', response.url]),
    onError: (error) => outcomes.push(['error', error.code]),
    onAbort: () => outcomes.push(['abort']),
  };
  const advance = (ms) => {
    clock += ms;
    t.mock.timers.tick(ms);
  };
  return { Loader, answers, loaded, outcomes, callbacks, advance, now: () => clock };
}

test('capacity answers: reason and estimate from the body, the estimate header first, Retry-After from the header, else the body', () => {
  const header = (values) => (name) => values[name] ?? null;
  assert.deepEqual(readCapacityAnswer({ status: 503, body: preparing(42), header: header({ 'retry-after': '5', 'x-snacks-ready-in': '40' }) }),
    { reason: 'preparing', retryAfterSeconds: 5, readyInSeconds: 40 });
  assert.deepEqual(readCapacityAnswer({ status: 503, body: preparing(42) }), { reason: 'preparing', retryAfterSeconds: 4, readyInSeconds: 42 });
  assert.deepEqual(readCapacityAnswer({ status: 503, body: preparing() }), { reason: 'preparing', retryAfterSeconds: 4, readyInSeconds: null },
    'no estimate while the decode is not advancing: none is made up');
  assert.deepEqual(readCapacityAnswer({ status: 503, body: { error: 'capacity', retryAfterSeconds: 2, reason: 'no_encoder', readyInSeconds: 9 } }),
    { reason: 'no_encoder', retryAfterSeconds: 2, readyInSeconds: null }, 'an estimate belongs to preparing only');
  assert.deepEqual(readCapacityAnswer({ status: 503, body: { error: 'capacity', retryAfterSeconds: 10 } }), { reason: null, retryAfterSeconds: 10, readyInSeconds: null },
    'a production failure: no reason');
  assert.equal(readCapacityAnswer({ status: 503, body: 'Service Unavailable' }), null, 'not an envelope: not a capacity answer');
  assert.equal(readCapacityAnswer({ status: 503, body: { error: 'server_error' } }), null);
  assert.equal(readCapacityAnswer({ status: 500, body: preparing(3) }), null);
  assert.equal(decodeBody(new TextEncoder().encode('{"error":"capacity"}').buffer).error, 'capacity', 'an ArrayBuffer body (fragment and init loads)');
  assert.equal(decodeBody(new ArrayBuffer(70 * 1024)), null, 'never parses a large body');
});

test('poll delay: the Retry-After, bounded to 0.25–30 s, the estimate when sooner (preparing only); 2 s without one; producer labels as the server writes them', () => {
  assert.equal(pollDelayMs({ retryAfterSeconds: 4 }), 4000);
  assert.equal(pollDelayMs({ reason: 'preparing', retryAfterSeconds: 2, readyInSeconds: 1 }), 1000, 'ready in 1 s: asked at 1 s, not at the 2 s floor of Retry-After');
  assert.equal(pollDelayMs({ reason: 'preparing', retryAfterSeconds: 10, readyInSeconds: 37 }), 10_000, 'a later estimate: Retry-After');
  assert.equal(pollDelayMs({ reason: 'busy', retryAfterSeconds: 2, readyInSeconds: 0 }), 2000, 'an estimate belongs to preparing');
  assert.equal(pollDelayMs({ retryAfterSeconds: 0 }), POLL_MIN_MS);
  assert.equal(pollDelayMs({ retryAfterSeconds: 3600 }), POLL_MAX_MS);
  assert.equal(pollDelayMs({ retryAfterSeconds: null }), POLL_DEFAULT_MS);
  assert.equal(producerOf(() => 'local'), 'local');
  assert.equal(producerOf(() => 'node-1a2b3c4d'), 'node-1a2b3c4d');
  assert.equal(producerOf(() => 'mac-mini.local'), null, 'never a host name');
  assert.equal(producerOf(() => null), null);
});

test('a preparing segment is asked again after Retry-After inside the loader: hls.js sees one load that succeeds, never an error', (t) => {
  const { Loader, answers, loaded, outcomes, callbacks, advance } = run(t);
  const loader = new Loader({});
  const context = fragmentContext(SEG, { level: 3, sn: 300 });
  loader.load(context, {}, callbacks);
  advance(5000);
  loader.respond(503, { headers: { 'Retry-After': '6', 'X-Snacks-Ready-In': '37' }, body: preparing(37), headersOnly: true });
  assert.equal(loader.stats.loading.first, 0, 'the 503\'s headers are not the segment\'s first byte');
  loader.loader.readyState = 4;
  loader.loader.response = new TextEncoder().encode(JSON.stringify(preparing(37))).buffer;
  loader.loader.onreadystatechange();
  assert.deepEqual(outcomes, [], 'nothing reached hls.js');
  assert.equal(loader.results.length, 0);
  assert.deepEqual(answers.map(({ url, reason, readyInSeconds, retryAfterSeconds, polls }) => ({ url, reason, readyInSeconds, retryAfterSeconds, polls })),
    [{ url: SEG, reason: 'preparing', readyInSeconds: 37, retryAfterSeconds: 6, polls: 1 }]);
  assert.equal(answers[0].frag, context.frag);
  assert.equal(loader.sent.length, 1);
  advance(5999);
  assert.equal(loader.sent.length, 1, 'not before Retry-After');
  advance(1);
  assert.equal(loader.sent.length, 2, 'the same request again at Retry-After');
  assert.equal(loader.sent[1].url, SEG);
  assert.equal(loader.stats.loading.start, loader.sent[1].at, 'its own time to first byte');
  assert.equal(loader.stats.retry, 0, 'not counted as a failed attempt');
  advance(5000);
  loader.respond(503, { headers: { 'Retry-After': '2' }, body: preparing() });
  advance(2000);
  assert.equal(loader.sent.length, 3);
  loader.respond(200, { headers: { 'X-Snacks-Producer': 'node-9f8e7d6c' }, body: new ArrayBuffer(16) });
  assert.deepEqual(outcomes, [['success', SEG]], 'one load, one success');
  assert.equal(context.frag.snacksProducer, 'node-9f8e7d6c', 'the producer travels with the fragment (Playback info)');
  assert.equal(loaded.length, 1);
  assert.equal(loaded[0].polls, 2);
  assert.equal(loaded[0].sinceMs, 13000, 'polled from the first answer (6 + 5 + 2 s)');
});

test('every capacity reason is polled the same way (the engine decides a step-down); other errors reach hls.js unchanged', (t) => {
  const { Loader, answers, outcomes, callbacks, advance } = run(t);
  for (const reason of ['busy', 'no_encoder', null]) {
    const loader = new Loader({});
    loader.load(fragmentContext(INIT, { sn: 'initSegment' }), {}, callbacks);
    loader.respond(503, { headers: { 'Retry-After': '2' }, body: { error: 'capacity', retryAfterSeconds: 2, ...(reason ? { reason } : {}) } });
    advance(2000);
    assert.equal(loader.sent.length, 2, `${reason} is asked again`);
  }
  assert.deepEqual(answers.map((answer) => answer.reason), ['busy', 'no_encoder', null]);
  assert.deepEqual(outcomes, []);
  const plain = new Loader({});
  plain.load(fragmentContext(SEG), {}, callbacks);
  plain.respond(503, { body: 'Service Unavailable' });
  const missing = new Loader({});
  missing.load(fragmentContext(SEG), {}, callbacks);
  missing.respond(404, { body: { error: 'not_found' } });
  assert.deepEqual(outcomes, [['error', 503], ['error', 404]], 'a 503 that is no capacity answer, and a 404, are hls.js\'s as before');
});

test('aborted while it waits (a seek, a switch, the engine stepping down inside onAnswer): no further request', (t) => {
  let abortInAnswer = false;
  let current = null;
  const { Loader, outcomes, callbacks, advance } = run(t, { onAnswer: () => { if (abortInAnswer) current.abort(); } });
  const waiting = new Loader({});
  current = waiting;
  waiting.load(fragmentContext(SEG), {}, callbacks);
  waiting.respond(503, { headers: { 'Retry-After': '5' }, body: preparing(30) });
  waiting.abort();
  advance(10_000);
  assert.equal(waiting.sent.length, 1, 'the poll ends with the load');
  abortInAnswer = true;
  const stepped = new Loader({});
  current = stepped;
  stepped.load(fragmentContext(SEG), {}, callbacks);
  stepped.respond(503, { headers: { 'Retry-After': '2' }, body: { error: 'capacity', retryAfterSeconds: 2, reason: 'busy' } });
  stepped.destroy();
  advance(10_000);
  assert.equal(stepped.sent.length, 1, 'aborted inside onAnswer: nothing is scheduled');
  assert.deepEqual(outcomes, [['abort'], ['abort']]);
});

test('createFragmentLoader without a loader class to build on gives none (a stand-in hls.js keeps its own)', () => {
  assert.equal(createFragmentLoader(undefined), null);
});

test('a request polled for 15 minutes goes to hls.js after all (its error path and the player\'s recovery take over)', (t) => {
  const { Loader, outcomes, callbacks, advance } = run(t);
  const loader = new Loader({});
  loader.load(fragmentContext(SEG), {}, callbacks);
  let elapsed = 0;
  while (elapsed < POLL_CAP_MS) {
    loader.respond(503, { headers: { 'Retry-After': '10' }, body: preparing() });
    advance(10_000);
    elapsed += 10_000;
  }
  assert.deepEqual(outcomes, [], 'fifteen minutes of polls: nothing reached hls.js');
  loader.respond(503, { headers: { 'Retry-After': '10' }, body: preparing() });
  assert.deepEqual(outcomes, [['error', 503]], 'then the answer is hls.js\'s');
});

// SSE client: incremental parsing, reconnect with backoff, reconnect → revalidate signal, fatal codes.
import test from 'node:test';
import assert from 'node:assert/strict';
import { createSseParser, createEventStream, CUT_GRACE_MS } from '../../renderer/js/core/events.js';

test('parser handles chunk boundaries, comments, multi-line data and CRLF', () => {
  const parser = createSseParser();
  assert.deepEqual(parser.push(':ping\n\nevent: library.chan'), []);
  assert.deepEqual(parser.push('ged\ndata: {"libraryId":1,'), []);
  assert.deepEqual(parser.push('"revision":2}\n\n'), [{ event: 'library.changed', data: '{"libraryId":1,"revision":2}', id: null }]);
  assert.deepEqual(parser.push('data: a\r\ndata: b\r\n\r\n'), [{ event: 'message', data: 'a\nb', id: null }]);
  assert.deepEqual(parser.push('event: x\n\n'), [], 'events without data are not dispatched');
});

function streamResponse(chunks, { status = 200, hold = false } = {}) {
  const encoder = new TextEncoder();
  let controller;
  const body = new ReadableStream({
    start(c) {
      controller = c;
      for (const chunk of chunks) c.enqueue(encoder.encode(chunk));
      if (!hold) c.close();
    },
  });
  return { response: new Response(body, { status, headers: { 'Content-Type': 'text/event-stream' } }), close: () => controller.close() };
}

test('delivers parsed JSON events, reconnects after the stream ends and reports the reconnect', async () => {
  const opened = [];
  const received = [];
  const timers = [];
  let connections = 0;
  const stream = createEventStream({
    fetch: async (url, init) => {
      connections += 1;
      assert.equal(url, '/api/media/v1/events');
      assert.equal(init.headers.Accept, 'text/event-stream');
      return streamResponse([`event: userState.changed\ndata: {"changed":[{"id":${connections}}]}\n\n`]).response;
    },
    onEvent: (name, data) => received.push([name, data.changed[0].id]),
    onOpen: (info) => opened.push(info.reconnected),
    setTimer: (fn, ms) => { timers.push({ fn, ms }); return timers.length; },
    clearTimer: () => {},
    random: () => 0.5,
  });
  stream.start();
  await new Promise((resolve) => setTimeout(resolve, 10));
  assert.deepEqual(received, [['userState.changed', 1]]);
  assert.deepEqual(opened, [false]);
  assert.equal(stream.state, 'reconnecting', 'an open stream that ended reconnects quietly first (CUT_GRACE_MS)');
  assert.equal(timers[0].ms, 1000, 'first retry after ~1 s');
  timers[0].fn();
  await new Promise((resolve) => setTimeout(resolve, 10));
  assert.deepEqual(received, [['userState.changed', 1], ['userState.changed', 2]]);
  assert.deepEqual(opened, [false, true], 'second open is a reconnect → caller revalidates');
  stream.stop();
  assert.equal(stream.state, 'idle');
});

test('a stream cut reports "waiting" (the Reconnecting… banner) only when it is not back within CUT_GRACE_MS, or at once when a reconnect fails', async () => {
  const run = async (answers) => {
    const timers = [];
    const statuses = [];
    let connections = 0;
    const stream = createEventStream({
      fetch: async () => {
        const answer = answers[connections++];
        if (answer === 'down') throw new TypeError('Failed to fetch');
        if (answer === 'hold') return new Promise(() => {});
        return streamResponse([':ok\n\n'], { hold: answer === 'open' }).response;
      },
      onStatus: (state) => statuses.push(state),
      setTimer: (fn, ms) => { timers.push({ fn, ms }); return timers.length; },
      clearTimer: (id) => { if (timers[id - 1]) timers[id - 1].cleared = true; },
      random: () => 0.5,
    });
    stream.start();
    await new Promise((resolve) => setTimeout(resolve, 5));
    return { stream, timers, statuses };
  };
  assert.equal(CUT_GRACE_MS, 5000);
  // Cut, back at the first retry: never "waiting".
  let r = await run(['cut', 'open']);
  assert.deepEqual(r.timers.map((timer) => timer.ms), [1000, 5000], 'the retry, then the grace');
  r.timers[0].fn();
  await new Promise((resolve) => setTimeout(resolve, 5));
  assert.equal(r.stream.state, 'open');
  assert.equal(r.timers[1].cleared, true, 'the grace ends when the stream is back');
  assert.equal(r.statuses.includes('waiting'), false, `quiet (${r.statuses})`);
  r.stream.stop();
  // Cut, and the server does not answer: "waiting" at the first failed retry (~1 s), not after the grace.
  r = await run(['cut', 'down']);
  r.timers[0].fn();
  await new Promise((resolve) => setTimeout(resolve, 5));
  assert.equal(r.stream.state, 'waiting');
  assert.equal(r.timers[1].cleared, true);
  r.stream.stop();
  // Cut, and the reconnect hangs: "waiting" when the grace runs out.
  r = await run(['cut', 'hold']);
  r.timers[0].fn();
  await new Promise((resolve) => setTimeout(resolve, 5));
  assert.equal(r.stream.state, 'connecting');
  assert.equal(r.statuses.includes('waiting'), false);
  r.timers[1].fn();
  assert.equal(r.stream.state, 'waiting', 'still not back after CUT_GRACE_MS');
  r.stream.stop();
});

test('backoff grows on repeated failures and 401 is reported as fatal', async () => {
  const timers = [];
  const fatal = [];
  let mode = 'down';
  const stream = createEventStream({
    fetch: async () => {
      if (mode === 'down') throw new TypeError('Failed to fetch');
      return new Response(JSON.stringify({ error: 'unauthorized' }), { status: 401, headers: { 'Content-Type': 'application/json' } });
    },
    onFatal: (code) => fatal.push(code),
    setTimer: (fn, ms) => { timers.push({ fn, ms }); return timers.length; },
    clearTimer: () => {},
    random: () => 0.5,
  });
  stream.start();
  await new Promise((resolve) => setTimeout(resolve, 5));
  timers.at(-1).fn();
  await new Promise((resolve) => setTimeout(resolve, 5));
  timers.at(-1).fn();
  await new Promise((resolve) => setTimeout(resolve, 5));
  assert.deepEqual(timers.map((timer) => timer.ms), [1000, 2000, 5000]);
  mode = 'unauthorized';
  timers.at(-1).fn();
  await new Promise((resolve) => setTimeout(resolve, 5));
  assert.deepEqual(fatal, ['unauthorized']);
  assert.equal(timers.at(-1).ms, 60000, 'fatal errors retry slowly');
  stream.stop();
});

test('stop() aborts an open stream without scheduling a reconnect', async () => {
  const timers = [];
  let signal;
  const held = streamResponse([':ping\n\n'], { hold: true });
  const stream = createEventStream({
    fetch: async (_url, init) => {
      signal = init.signal;
      return held.response;
    },
    setTimer: (fn, ms) => { timers.push(ms); return 1; },
    clearTimer: () => {},
  });
  stream.start();
  await new Promise((resolve) => setTimeout(resolve, 5));
  assert.equal(stream.state, 'open');
  stream.stop();
  assert.equal(signal.aborted, true);
  await new Promise((resolve) => setTimeout(resolve, 5));
  assert.deepEqual(timers, []);
});

test('each connection hands its tag (the profile it was opened for) to every event; a stopped one delivers nothing more', async () => {
  let key = 'p-adult';
  const received = [];
  const stream = createEventStream({
    fetch: async () => streamResponse(['event: auth.revoked\ndata: {"reason":"profile"}\n\nevent: items.changed\ndata: {"all":true}\n\n']).response,
    tag: () => key,
    onEvent: (name, data, meta) => {
      received.push([name, meta.tag]);
      key = 'p-kid'; // the renderer switched profiles meanwhile: this connection still speaks for the adult
      if (name === 'auth.revoked') stream.stop(); // e.g. enterApp() restarting the stream on the switch
    },
    setTimer: () => 1,
    clearTimer: () => {},
  });
  stream.start();
  await new Promise((resolve) => setTimeout(resolve, 10));
  assert.deepEqual(received, [['auth.revoked', 'p-adult']], 'tagged at connect; the chunk\'s next event is dropped after stop()');
});

test('stop({ drain: true }): nothing is asked any more — no reconnect, state idle — but the open connection hands over what the server already sent, in the same chunk and in later ones, until it ends: the auth.revoked {device} written right behind a session end is never lost to the stop its end caused; a plain stop() still drops the rest', async () => {
  const timers = [];
  const received = [];
  let fetches = 0;
  const held = streamResponse(['event: session.ended\ndata: {"sessionId":"ps_a"}\n\nevent: auth.revoked\ndata: {"reason":"device"}\n\n'], { hold: true });
  const body = held.response.body;
  const stream = createEventStream({
    fetch: async () => { fetches += 1; return new Response(body, { status: 200 }); },
    onEvent: (name, data) => {
      received.push(name === 'auth.revoked' ? `${name}:${data.reason}` : name);
      if (name === 'session.ended') stream.stop({ drain: true }); // renewAccess before the PIN pad
    },
    setTimer: (fn, ms) => { timers.push(ms); return timers.length; },
    clearTimer: () => {},
  });
  stream.start();
  await new Promise((resolve) => setTimeout(resolve, 10));
  assert.deepEqual(received, ['session.ended', 'auth.revoked:device'], 'the same chunk\'s next event still delivered');
  assert.equal(stream.state, 'idle');
  held.close(); // the server ends the stream (it cut the dead token's stream)
  await new Promise((resolve) => setTimeout(resolve, 10));
  assert.deepEqual(timers, [], 'its end schedules no reconnect (nothing is asked any more)');
  assert.equal(fetches, 1);
  assert.equal(stream.state, 'idle');
});

test('stop({ drain: true }) hands over a LATER chunk of the draining connection; start() (enterApp after the PIN) ends it first — never two connections at once, so no event reaches the store twice', async () => {
  const encoder = new TextEncoder();
  const controllers = [];
  const signals = [];
  const received = [];
  const stream = createEventStream({
    fetch: async (_url, init) => {
      signals.push(init.signal);
      const body = new ReadableStream({ start(c) { controllers.push(c); } });
      return new Response(body, { status: 200 });
    },
    onEvent: (name, _data, meta) => received.push(`${name}#${meta.tag}`),
    tag: () => signals.length + 1, // read as the connection opens (before its fetch): 1, 2, …
    setTimer: () => 1,
    clearTimer: () => {},
  });
  stream.start();
  await new Promise((resolve) => setTimeout(resolve, 5));
  assert.equal(stream.state, 'open');
  stream.stop({ drain: true });
  controllers[0].enqueue(encoder.encode('event: auth.revoked\ndata: {"reason":"device"}\n\n'));
  await new Promise((resolve) => setTimeout(resolve, 5));
  assert.deepEqual(received, ['auth.revoked#1'], 'a later chunk of the drained connection: delivered');
  assert.equal(signals[0].aborted, false, 'still reading');
  stream.start();
  await new Promise((resolve) => setTimeout(resolve, 5));
  assert.equal(signals[0].aborted, true, 'start() ended the draining connection first');
  controllers[0].enqueue(encoder.encode('event: items.changed\ndata: {"all":true}\n\n'));
  controllers[1].enqueue(encoder.encode('event: items.changed\ndata: {"all":true}\n\n'));
  await new Promise((resolve) => setTimeout(resolve, 5));
  assert.deepEqual(received, ['auth.revoked#1', 'items.changed#2'], 'only the new connection speaks');
  // A plain stop() of a draining one cuts it too; a drain of a connection that is not open yet is a plain stop.
  stream.stop({ drain: true });
  stream.stop();
  assert.equal(signals[1].aborted, true, 'stop() cuts a draining connection');
  stream.start();
  stream.stop({ drain: true }); // still connecting (the fetch has not answered): cut
  await new Promise((resolve) => setTimeout(resolve, 5));
  assert.equal(signals[2].aborted, true, 'a connection that was not open is not drained');
});

test('a second stop({ drain: true }) — renewAccess drains, then handleAuthRequired drains again before the pad, after an IPC round trip — keeps the connection draining: a LATER chunk (the auth.revoked {device} a live server writes in its second phase) is still handed over; only a plain stop() cuts it', async () => {
  const encoder = new TextEncoder();
  const controllers = [];
  const signals = [];
  const received = [];
  const stream = createEventStream({
    fetch: async (_url, init) => {
      signals.push(init.signal);
      return new Response(new ReadableStream({ start(c) { controllers.push(c); } }), { status: 200 });
    },
    onEvent: (name, data) => received.push(`${name}:${data?.reason ?? ''}`),
    setTimer: () => 1,
    clearTimer: () => {},
  });
  stream.start();
  await new Promise((resolve) => setTimeout(resolve, 5));
  controllers[0].enqueue(encoder.encode('event: session.ended\ndata: {"sessionId":"ps_a"}\n\n'));
  await new Promise((resolve) => setTimeout(resolve, 5));
  stream.stop({ drain: true }); // renewAccess
  await new Promise((resolve) => setTimeout(resolve, 5)); // the IPC round trip of handleAuthRequired
  stream.stop({ drain: true }); // handleAuthRequired, before the pad
  assert.equal(signals[0].aborted, false, 'still draining after the second drain');
  controllers[0].enqueue(encoder.encode('event: auth.revoked\ndata: {"reason":"device"}\n\n'));
  await new Promise((resolve) => setTimeout(resolve, 5));
  assert.deepEqual(received, ['session.ended:', 'auth.revoked:device'], 'the later chunk handed over');
  stream.stop();
  assert.equal(signals[0].aborted, true, 'a plain stop() cuts it');
});

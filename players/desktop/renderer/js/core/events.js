// Server-sent events client for GET /api/media/v1/events. DOM-free.
//
// Uses fetch + a streaming reader instead of EventSource: it works on the custom snacks://
// scheme, exposes the HTTP status (401 / server_disabled), and can be aborted cleanly.
// The stream will be cut (proxy timeouts, sleep, network); we reconnect with backoff and
// tell the caller via onOpen({ reconnected: true }) so it can revalidate everything (the
// contract has no Last-Event-ID replay).

import { apiUrl } from './api.js';

/**
 * Incremental SSE parser. Feed text chunks; returns completed events [{ event, data, id }].
 * Comment lines (":ping") are ignored; multi-line data is joined with "\n".
 */
export function createSseParser() {
  let buffer = '';
  let eventName = '';
  let dataLines = [];
  let lastId = null;

  function dispatch(out) {
    if (dataLines.length) out.push({ event: eventName || 'message', data: dataLines.join('\n'), id: lastId });
    eventName = '';
    dataLines = [];
  }

  return {
    push(chunk) {
      const out = [];
      buffer += chunk;
      // Normalize CRLF / CR line endings.
      buffer = buffer.replace(/\r\n?/g, '\n');
      let newline;
      while ((newline = buffer.indexOf('\n')) !== -1) {
        const line = buffer.slice(0, newline);
        buffer = buffer.slice(newline + 1);
        if (line === '') {
          dispatch(out);
          continue;
        }
        if (line.startsWith(':')) continue;
        const colon = line.indexOf(':');
        const field = colon === -1 ? line : line.slice(0, colon);
        let value = colon === -1 ? '' : line.slice(colon + 1);
        if (value.startsWith(' ')) value = value.slice(1);
        if (field === 'event') eventName = value;
        else if (field === 'data') dataLines.push(value);
        else if (field === 'id') lastId = value;
        // "retry" and unknown fields are ignored.
      }
      return out;
    },
  };
}

const BACKOFF_MS = [1000, 2000, 5000, 10000, 20000, 30000];
/**
 * An open stream that ends is reconnected quietly for this long before the stream reports 'waiting' (main.js: the
 * "Reconnecting…" banner). A stream the server or the proxy cycles, or one a busy machine read late, reopens at the first
 * retry (0.8–1.2 s); a server that does not answer shows at once — its first failed reconnect reports 'waiting' — so only
 * a stream cut and slow to come back waits for this (a banner at the first stream end, 0 ms, was a false
 * "Reconnecting…" on a loaded but healthy connection).
 */
export const CUT_GRACE_MS = 5000;

/**
 * createEventStream({ onEvent(name, data, { tag }), onOpen({ reconnected }), onStatus(status), onFatal(code), tag })
 *   start() / stop() / get state ('idle' | 'connecting' | 'open' | 'reconnecting' | 'waiting'): 'reconnecting' is a cut
 *   stream's quiet first CUT_GRACE_MS; 'waiting' a stream that is down (a failed attempt, or still not back after that)
 * onFatal('unauthorized' | 'server_disabled') is called and retries slow down; the shell's
 * auth-required flow (or a Retry) restarts the stream.
 * `tag()` is read when a connection opens and handed to onEvent with each of its events (main.js tags
 * a connection with the profile it was opened for). Events of a stopped connection are dropped — except with
 * stop({ drain: true }): nothing is asked any more (no reconnect, state 'idle'), but an OPEN connection goes on handing
 * over what the server already sent until it ends — the auth.revoked written right behind a session end is never lost to
 * the stop its end caused. start() / stop() end a draining connection.
 */
export function createEventStream({
  path = '/events',
  fetch: fetchImpl = (...args) => globalThis.fetch(...args),
  onEvent = () => {},
  onOpen = () => {},
  onStatus = () => {},
  onFatal = () => {},
  tag = () => null,
  setTimer = (fn, ms) => setTimeout(fn, ms),
  clearTimer = (id) => clearTimeout(id),
  random = Math.random,
  graceMs = CUT_GRACE_MS,
} = {}) {
  let controller = null;
  let draining = null; // the controller of a stopped connection still handing over what it reads (stop({ drain: true }))
  let timer = null;
  let graceTimer = null; // a cut stream's quiet reconnect (CUT_GRACE_MS)
  let attempt = 0;
  let everOpened = false;
  let state = 'idle';
  let running = false;

  function setState(next) {
    if (state === next) return;
    state = next;
    onStatus(next);
  }

  function clearGrace() {
    if (graceTimer) clearTimer(graceTimer);
    graceTimer = null;
  }

  /** `cut`: an open stream ended (reconnect quietly for graceMs); else a connection attempt failed (report it now). */
  function scheduleReconnect(fatal = false, { cut = false } = {}) {
    if (!running) return;
    const base = fatal ? 60000 : BACKOFF_MS[Math.min(attempt, BACKOFF_MS.length - 1)];
    attempt += 1;
    const delay = Math.round(base * (0.8 + random() * 0.4));
    timer = setTimer(connect, delay);
    if (cut && !fatal) {
      setState('reconnecting');
      clearGrace();
      graceTimer = setTimer(() => {
        graceTimer = null;
        if (running && state !== 'open') setState('waiting');
      }, graceMs);
      return;
    }
    clearGrace();
    setState('waiting');
  }

  async function connect() {
    timer = null;
    if (!running) return;
    controller = new AbortController();
    const own = controller;
    const { signal } = controller;
    const meta = { tag: tag() };
    setState('connecting');
    let response;
    try {
      response = await fetchImpl(apiUrl(path), {
        headers: { Accept: 'text/event-stream' },
        cache: 'no-store',
        credentials: 'same-origin',
        signal,
      });
    } catch {
      if (signal.aborted) return;
      scheduleReconnect();
      return;
    }

    if (!response.ok || !response.body) {
      let code = null;
      try {
        code = (await response.json())?.error ?? null;
      } catch {
        /* no body */
      }
      if (signal.aborted) return;
      if (response.status === 401 || code === 'unauthorized') {
        onFatal('unauthorized');
        scheduleReconnect(true);
      } else if (code === 'server_disabled') {
        onFatal('server_disabled');
        scheduleReconnect(true);
      } else {
        scheduleReconnect();
      }
      return;
    }

    const reconnected = everOpened;
    everOpened = true;
    attempt = 0;
    clearGrace();
    setState('open');
    onOpen({ reconnected });

    const parser = createSseParser();
    const decoder = new TextDecoder();
    const reader = response.body.getReader();
    try {
      for (;;) {
        const { value, done } = await reader.read();
        if (done) break;
        for (const message of parser.push(decoder.decode(value, { stream: true }))) {
          if (signal.aborted) return; // stopped (e.g. a profile switch) while this chunk was dispatching
          let data = null;
          try {
            data = message.data ? JSON.parse(message.data) : null;
          } catch {
            data = message.data;
          }
          try {
            onEvent(message.event, data, meta);
          } catch (error) {
            if (typeof globalThis.reportError === 'function') globalThis.reportError(error);
          }
        }
      }
    } catch {
      /* stream cut — fall through to reconnect */
    }
    if (draining === own) draining = null; // a drained connection's end: nothing more to ask (not running)
    if (signal.aborted) return;
    scheduleReconnect(false, { cut: true });
  }

  return {
    start() {
      if (running) return;
      draining?.abort(); // never two connections at once
      draining = null;
      running = true;
      attempt = 0;
      connect();
    },
    /** `drain`: an open connection keeps handing over what it reads until it ends (above); else it is cut now. */
    stop({ drain = false } = {}) {
      running = false;
      if (timer) clearTimer(timer);
      timer = null;
      clearGrace();
      if (drain && controller && state === 'open') {
        draining?.abort();
        draining = controller;
      } else {
        controller?.abort();
        // A second drain (renewAccess, then handleAuthRequired before the pad) keeps the one already draining.
        if (!drain) {
          draining?.abort();
          draining = null;
        }
      }
      controller = null;
      everOpened = false;
      setState('idle');
    },
    /** Reconnects immediately (e.g. after the user unlocks a PIN profile). */
    restart() {
      this.stop();
      this.start();
    },
    get state() {
      return state;
    },
  };
}

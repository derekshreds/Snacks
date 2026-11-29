// The fragment loader (hls.js `fLoader`): every `503 capacity` answer of a segment or init is asked again
// HERE, inside the loader, and never reaches hls.js's error controller. DOM-light (the XHR comes from hls.js's own
// loader); unit-tested with a fake one.
//
// Why inside the loader (hls.js 1.7.3, read in node_modules/hls.js/src): fragment and init loads run with
// `getLoaderConfigWithoutReties` (fragment-loader.ts 89–91, 234–236), so a bad status goes straight to `onError` →
// FRAG_LOAD_ERROR (xhr-loader.ts 216–226) → the error controller adds one to the rung's `fragmentError`
// (error-controller.ts 324–326). Auto then never picks that rung again in the session: `findBestLevel` takes a rung only
// when it is the one last loaded, has no load or fragment errors, or its penalty expired (abr-controller.ts 985–989),
// and the expiry looks at `loadError` alone and needs `errorPenaltyExpireMs` > 0 (error-helper.ts 98–108; default 0,
// config.ts 541); `fragmentError` goes back to 0 only when a fragment of that very rung buffers (base-stream-controller.ts
// 892–898). One `preparing` answer at the start (a film with keyframes minutes apart) or one busy answer in a climb would
// shut the rung for the rest of the film. So the answer is read here and the same request is asked again after the
// server's Retry-After (`preparing`: the segment comes without anything else changing — the server keeps the rung's
// decode going while the client polls within Retry-After + ~1 s), and `onAnswer` tells the engine, which
// decides a step-down itself (busy, no_encoder: engine.js) — by aborting this load, which ends the poll.
//
// The answer, as the Player API defines it: `503` with `{ error: "capacity", reason?: "busy" | "no_encoder" |
// "preparing", readyInSeconds?, retryAfterSeconds? }`, `Retry-After`, and for `preparing` `X-Snacks-Ready-In` (the proxy
// passes it; the header first, else the body). A 503 that is no capacity answer goes to hls.js as before.
//
//   const Loader = createFragmentLoader(Hls.DefaultConfig.loader, { onAnswer, onLoaded });
//   onAnswer({ url, frag, reason, retryAfterSeconds, readyInSeconds, polls, sinceMs }) — before the next poll is set; the
//                                                                                       engine may abort the load in it
//   onLoaded({ url, frag, producer, polls, sinceMs }) — a 2xx after it (producer: X-Snacks-Producer or null)

/** Bounds on the wait between two polls (a nonsense Retry-After is neither a hammer nor a hang). */
export const POLL_MIN_MS = 250;
export const POLL_MAX_MS = 30_000;
/** Without a Retry-After (an older server, a proxy's own 503 envelope), the server's usual 2 s. */
export const POLL_DEFAULT_MS = 2_000;
/** A request polled this long goes to hls.js after all (its error path and the player's recovery take over). Longer than
 *  the player's own 10 min card for a `preparing` wait (status-model.js PREPARING_CARD_MS), which halts the session first. */
export const POLL_CAP_MS = 900_000;

const READY_IN_HEADER = 'x-snacks-ready-in';
const PRODUCER_HEADER = 'x-snacks-producer';
const PRODUCER_VALUE = /^(?:local|node-[A-Za-z0-9-]{1,64})$/;

const number = (value) => {
  if (value === null || value === undefined || value === '') return null;
  const parsed = Number(value);
  return Number.isFinite(parsed) && parsed >= 0 ? parsed : null;
};

function header(xhr, name) {
  try {
    return xhr.getResponseHeader?.(name) ?? null;
  } catch {
    return null;
  }
}

/** The body of a 503 as JSON (an ArrayBuffer for fragment and init loads, text otherwise), or null. */
export function decodeBody(response) {
  try {
    if (!response) return null;
    if (typeof response === 'string') return JSON.parse(response);
    if (response instanceof ArrayBuffer || ArrayBuffer.isView(response)) {
      if (response.byteLength > 64 * 1024) return null;
      return JSON.parse(new TextDecoder().decode(response));
    }
    if (typeof response === 'object') return response;
  } catch {
    /* not JSON: not a capacity answer */
  }
  return null;
}

/**
 * A `503 capacity` answer read from the response: { reason, retryAfterSeconds, readyInSeconds } (null members unknown),
 * or null when the 503 is no capacity answer (no JSON envelope with `error: "capacity"`).
 */
export function readCapacityAnswer({ status, body, header: get = () => null }) {
  if (Number(status) !== 503) return null;
  const json = decodeBody(body);
  if (!json || json.error !== 'capacity') return null;
  const reason = typeof json.reason === 'string' && json.reason ? json.reason : null;
  const retryAfterSeconds = number(get('retry-after')) ?? number(json.retryAfterSeconds);
  const readyInSeconds = reason === 'preparing' ? number(get(READY_IN_HEADER)) ?? number(json.readyInSeconds) : null;
  return { reason, retryAfterSeconds, readyInSeconds };
}

/**
 * How long to wait before asking again: the answer's Retry-After (bounded), else 2 s — and, for `preparing`, the server's
 * estimate when it is sooner (Retry-After is the estimate rounded up — the server sends as little as 1 s, and POLL_MIN_MS
 * (250 ms) is the floor here; a request inside the poll window is that answer's retry, and one made when the segment is
 * about ready is held until it is: no player-side wait is added to the server's, a rule that keeps start time down).
 */
export function pollDelayMs(answer) {
  const seconds = answer?.retryAfterSeconds;
  const ready = answer?.reason === 'preparing' && Number.isFinite(answer?.readyInSeconds) ? answer.readyInSeconds : null;
  const wait = ready !== null && (!Number.isFinite(seconds) || ready < seconds) ? ready : seconds;
  if (!Number.isFinite(wait)) return POLL_DEFAULT_MS;
  return Math.min(POLL_MAX_MS, Math.max(POLL_MIN_MS, Math.round(wait * 1000)));
}

/** X-Snacks-Producer of a 2xx answer (`local` or an opaque `node-…` label), or null. */
export function producerOf(get) {
  const value = String(get(PRODUCER_HEADER) ?? '').trim();
  return PRODUCER_VALUE.test(value) ? value : null;
}

/**
 * The loader class for hls.js's `fLoader`: `Base` is `Hls.DefaultConfig.loader` (the XhrLoader). Only its documented
 * members are used — `loader` (the XHR), `context`, `stats`, `requestTimeout`, `retryTimeout`, `loadInternal()`,
 * `resetInternalLoader()` (base-loader.ts, xhr-loader.ts; the names survive in the vendored hls.min.js) — and
 * `readystatechange()` is the method hls.js binds for every request it sends.
 */
export function createFragmentLoader(Base, { onAnswer = null, onLoaded = null, now = () => globalThis.performance?.now?.() ?? Date.now() } = {}) {
  if (typeof Base !== 'function') return null; // no loader class to build on (a stand-in hls.js): hls.js's own is used
  return class SnacksFragmentLoader extends Base {
    snacksPolls = 0;
    snacksSince = 0;

    readystatechange() {
      const xhr = this.loader;
      if (xhr && this.context && !this.stats?.aborted && xhr.readyState >= 2 && xhr.status === 503) {
        // Headers are in and the body is on its way: hls.js would mark the first byte now (the ABR's TTFB, the engine's
        // wait check) and re-arm its timer for the whole load; neither belongs to an answer that will be asked again.
        if (xhr.readyState !== 4) return;
        const answer = readCapacityAnswer({ status: xhr.status, body: xhr.response, header: (name) => header(xhr, name) });
        // Past POLL_CAP_MS of polls the answer goes to hls.js after all (its error path, the player's recovery).
        if (answer && !(this.snacksPolls && now() - this.snacksSince >= POLL_CAP_MS)) {
          this.#poll(xhr, answer);
          return;
        }
      }
      if (xhr && this.context && xhr.readyState === 4 && xhr.status >= 200 && xhr.status < 300) {
        const producer = producerOf((name) => header(xhr, name));
        const frag = this.context.frag ?? null;
        if (frag && producer) frag.snacksProducer = producer;
        if (this.snacksPolls) onLoaded?.({ url: this.context.url, frag, producer, polls: this.snacksPolls, sinceMs: now() - this.snacksSince });
      }
      super.readystatechange();
    }

    #poll(xhr, answer) {
      // What BaseLoader.retry does for a retryable status, without counting it as a failure (stats.retry) or growing the
      // delay: let the answered request go, then load the same URL again after the server's Retry-After.
      globalThis.clearTimeout(this.requestTimeout);
      xhr.onreadystatechange = null;
      xhr.onprogress = null;
      this.resetInternalLoader();
      if (!this.snacksPolls) this.snacksSince = now();
      this.snacksPolls += 1;
      const context = this.context;
      onAnswer?.({ url: context.url, frag: context.frag ?? null, ...answer, polls: this.snacksPolls, sinceMs: now() - this.snacksSince });
      // The engine stepped down (or hls.js moved on) inside onAnswer: this load is over.
      if (this.context !== context || !this.stats || this.stats.aborted) return;
      globalThis.clearTimeout(this.retryTimeout);
      this.retryTimeout = globalThis.setTimeout(() => {
        if (this.context !== context || !this.stats || this.stats.aborted) return;
        // A fresh request: its own time to first byte (hls.js's ABR and the 30 s / 120 s timers count from here).
        this.stats.loading.start = now();
        this.loadInternal();
      }, pollDelayMs(answer));
    }
  };
}

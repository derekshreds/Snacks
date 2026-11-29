// A stand-in for hls.js 1.7.3's XhrLoader (src/utils/xhr-loader.ts + base-loader.ts) with the members the player's
// fragment loader uses — `loader` (the XHR), `context`, `stats`, `requestTimeout`, `retryTimeout`, `loadInternal()`,
// `resetInternalLoader()`, `abortInternal()`, `readystatechange()` — and hls.js's behaviour for them: every request is a
// new XHR (`loadInternal`), the first byte is marked at HEADERS_RECEIVED, a 2xx calls onSuccess and anything else onError
// (fragment loads run without retries in 1.7.3: getLoaderConfigWithoutReties). `respond()` answers the request in flight.

const encode = (value) => (value === null || value === undefined ? null
  : value instanceof ArrayBuffer ? value : new TextEncoder().encode(typeof value === 'string' ? value : JSON.stringify(value)).buffer);

export class FakeXhrLoader {
  constructor(config) {
    this.hlsConfig = config;
    this.loader = null;
    this.context = null;
    this.config = null;
    this.callbacks = null;
    this.requestTimeout = undefined;
    this.retryTimeout = undefined;
    this.stats = { aborted: false, retry: 0, loaded: 0, loading: { start: 0, first: 0, end: 0 } };
    this.sent = []; // every request this loader sent: { at, url }
    this.results = []; // what reached hls.js: { kind: 'success' | 'error' | 'abort', status }
  }

  load(context, config, callbacks) {
    if (this.stats.loading.start) throw new Error('Loader can only be used once.');
    this.stats.loading.start = performance.now();
    this.context = context;
    this.config = config;
    this.callbacks = callbacks;
    this.loadInternal();
  }

  loadInternal() {
    if (!this.context) return;
    const xhr = {
      readyState: 1,
      status: 0,
      response: null,
      headers: {},
      onreadystatechange: null,
      onprogress: null,
      getResponseHeader: (name) => xhr.headers[String(name).toLowerCase()] ?? null,
    };
    this.loader = xhr;
    this.stats.loading.first = 0;
    this.stats.loaded = 0;
    this.stats.aborted = false;
    xhr.onreadystatechange = this.readystatechange.bind(this);
    clearTimeout(this.requestTimeout);
    this.requestTimeout = setTimeout(() => {}, 30_000);
    this.sent.push({ at: performance.now(), url: this.context.url });
  }

  resetInternalLoader() {
    this.loader = null;
  }

  abortInternal() {
    clearTimeout(this.requestTimeout);
    clearTimeout(this.retryTimeout);
    const xhr = this.loader;
    if (xhr) {
      xhr.onreadystatechange = null;
      if (xhr.readyState !== 4) this.stats.aborted = true;
    }
  }

  abort() {
    this.abortInternal();
    this.results.push({ kind: 'abort' });
    this.callbacks?.onAbort?.(this.stats, this.context, this.loader);
  }

  destroy() {
    this.callbacks = this.context = this.config = null;
    this.abortInternal();
  }

  readystatechange() {
    const xhr = this.loader;
    const context = this.context;
    if (!xhr || !context || this.stats.aborted) return;
    if (xhr.readyState >= 2 && this.stats.loading.first === 0) this.stats.loading.first = Math.max(performance.now(), this.stats.loading.start);
    if (xhr.readyState !== 4) return;
    clearTimeout(this.requestTimeout);
    xhr.onreadystatechange = null;
    if (xhr.status >= 200 && xhr.status < 300) {
      this.stats.loading.end = performance.now();
      this.results.push({ kind: 'success', status: xhr.status });
      this.callbacks?.onSuccess?.({ url: context.url, data: xhr.response }, this.stats, context, xhr);
    } else {
      this.results.push({ kind: 'error', status: xhr.status });
      this.callbacks?.onError?.({ code: xhr.status }, context, xhr, this.stats);
    }
  }

  /** Answers the request in flight: headers first (readyState 2), then the body (4) unless `headersOnly`. */
  respond(status, { body = null, headers = {}, headersOnly = false } = {}) {
    const xhr = this.loader;
    if (!xhr) throw new Error('no request in flight');
    xhr.status = status;
    xhr.headers = Object.fromEntries(Object.entries(headers).map(([name, value]) => [name.toLowerCase(), String(value)]));
    xhr.readyState = 2;
    xhr.onreadystatechange?.();
    if (headersOnly) return;
    xhr.readyState = 4;
    xhr.response = encode(body);
    xhr.onreadystatechange?.();
  }
}

/** A loader context for a fragment of `level` (`sn` 'initSegment' for an init) at `url`. */
export function fragmentContext(url, { level = 0, sn = 1, type = 'main' } = {}) {
  return { url, frag: { level, sn, type, stats: null } };
}

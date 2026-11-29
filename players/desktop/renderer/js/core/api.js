// Fetch wrapper for the Snacks server's Player API (/api/media/v1). DOM-free.
//
// - Requests go to same-origin `/api/media/v1/…`; the shell injects the bearer token. This module
//   never sees tokens and never calls /auth (the shell proxy rejects it anyway).
// - Non-2xx responses become a typed ApiError from the contract's error envelope.
// - Aborts propagate as the platform AbortError (check with isAbortError) and are never reported.

export const API_ROOT = '/api/media/v1';
const API_PATH = /^\/api\/media\/v1\/[A-Za-z0-9_\-./]*$/;

/** Error codes the contract defines, plus transport codes. */
export const ErrorCode = Object.freeze({
  badRequest: 'bad_request',
  unauthorized: 'unauthorized',
  pinRequired: 'pin_required',
  pinInvalid: 'pin_invalid',
  forbidden: 'forbidden',
  notFound: 'not_found',
  serverDisabled: 'server_disabled',
  deviceLimit: 'device_limit',
  mediaUnavailable: 'media_unavailable',
  sourceChanged: 'source_changed',
  streamLimit: 'stream_limit',
  capacity: 'capacity',
  sessionExpired: 'session_expired',
  dvUnsupported: 'dolby_vision_p5_unsupported',
  unreachable: 'unreachable',
  serverError: 'server_error',
});

export class ApiError extends Error {
  constructor({ status = 0, code = ErrorCode.serverError, message, retryAfterSeconds = null, body = null, path = '' }) {
    super(message || defaultMessage(code, status));
    this.name = 'ApiError';
    this.status = status;
    this.code = code;
    this.retryAfterSeconds = retryAfterSeconds;
    this.body = body;
    this.path = path;
  }
}

function defaultMessage(code, status) {
  switch (code) {
    case ErrorCode.unreachable: return "Can't reach your Snacks server.";
    case ErrorCode.serverDisabled: return 'The media server is turned off on this Snacks server.';
    case ErrorCode.unauthorized: return 'Your session has ended. Sign in again.';
    case ErrorCode.notFound: return "That title isn't available anymore.";
    case ErrorCode.capacity: return 'The server is busy. Trying again shortly.';
    case ErrorCode.streamLimit: return 'Too many streams are playing on your account.';
    default: return status ? `Request failed (${status}).` : 'Something went wrong.';
  }
}

const STATUS_CODES = {
  400: ErrorCode.badRequest,
  401: ErrorCode.unauthorized,
  403: ErrorCode.forbidden,
  404: ErrorCode.notFound,
  409: ErrorCode.mediaUnavailable,
  410: ErrorCode.sessionExpired,
  429: ErrorCode.streamLimit,
  503: ErrorCode.capacity,
};

export function isAbortError(error) {
  return error?.name === 'AbortError';
}

/**
 * Normalizes `path` (either "/items/42" relative to the API root, or a server-returned
 * "/api/media/v1/…" URL) and appends `query` (null/undefined/'' values are skipped,
 * arrays become comma lists). Throws for anything that is not an API path.
 */
export function apiUrl(path, query) {
  if (typeof path !== 'string' || !path.startsWith('/')) throw new TypeError(`Not an API path: ${path}`);
  let [pathname, search = ''] = path.split('?');
  if (!pathname.startsWith(API_ROOT + '/')) pathname = API_ROOT + pathname;
  if (!API_PATH.test(pathname) || pathname.includes('..') || pathname.includes('//')) {
    throw new TypeError(`Not an API path: ${path}`);
  }
  const params = new URLSearchParams(search);
  if (query) {
    for (const [key, value] of Object.entries(query)) {
      if (value === null || value === undefined || value === '') continue;
      params.set(key, Array.isArray(value) ? value.join(',') : String(value));
    }
  }
  const qs = params.toString();
  return qs ? `${pathname}?${qs}` : pathname;
}

/** Parses Retry-After (seconds) from a header or the envelope. */
function retryAfter(response, body) {
  if (body && typeof body.retryAfterSeconds === 'number') return body.retryAfterSeconds;
  const header = response.headers?.get?.('Retry-After');
  const seconds = header ? Number(header) : NaN;
  return Number.isFinite(seconds) ? seconds : null;
}

async function readBody(response) {
  if (response.status === 204 || response.status === 304) return null;
  const type = response.headers?.get?.('Content-Type') || '';
  if (type.includes('json')) {
    try {
      return await response.json();
    } catch {
      return null;
    }
  }
  try {
    const text = await response.text();
    return text ? { text } : null;
  } catch {
    return null;
  }
}

/**
 * createApi({ fetch }) — factory so tests can inject a fake fetch.
 * request() resolves { status, data, etag, notModified, headers } for 2xx/304 and throws ApiError otherwise.
 */
export function createApi({ fetch: fetchImpl = (...args) => globalThis.fetch(...args) } = {}) {
  const errorListeners = new Set();

  function onError(fn) {
    errorListeners.add(fn);
    return () => errorListeners.delete(fn);
  }

  function report(error) {
    for (const fn of errorListeners) {
      try {
        fn(error);
      } catch {
        /* listeners must not break requests */
      }
    }
  }

  async function request(method, path, { query, body, signal, etag, headers: extraHeaders } = {}) {
    const url = apiUrl(path, query);
    const headers = { Accept: 'application/json', ...extraHeaders };
    if (etag) headers['If-None-Match'] = etag;
    const init = {
      method,
      headers,
      signal,
      credentials: 'same-origin',
      // We own conditional requests (If-None-Match) so the HTTP cache can't turn a 304 into a 200.
      cache: 'no-store',
    };
    if (body !== undefined) {
      headers['Content-Type'] = 'application/json';
      init.body = JSON.stringify(body);
    }

    let response;
    try {
      response = await fetchImpl(url, init);
    } catch (error) {
      if (isAbortError(error) || signal?.aborted) throw abortError(signal);
      const failure = new ApiError({ status: 0, code: ErrorCode.unreachable, path: url });
      report(failure);
      throw failure;
    }

    if (response.status === 304) {
      return { status: 304, data: null, etag: etag ?? response.headers?.get?.('ETag') ?? null, notModified: true, headers: response.headers };
    }

    const data = await readBody(response);
    if (signal?.aborted) throw abortError(signal);
    if (response.ok) {
      return { status: response.status, data, etag: response.headers?.get?.('ETag') ?? null, notModified: false, headers: response.headers };
    }

    const code = (data && typeof data.error === 'string' && data.error) || STATUS_CODES[response.status]
      || (response.status >= 500 ? ErrorCode.serverError : ErrorCode.badRequest);
    const failure = new ApiError({
      status: response.status,
      code,
      message: data && typeof data.message === 'string' ? data.message : undefined,
      retryAfterSeconds: retryAfter(response, data),
      body: data,
      path: url,
    });
    report(failure);
    throw failure;
  }

  const unwrap = (promise) => promise.then((result) => result.data);

  return {
    request,
    onError,
    get: (path, options) => unwrap(request('GET', path, options)),
    put: (path, body, options) => unwrap(request('PUT', path, { ...options, body })),
    post: (path, body, options) => unwrap(request('POST', path, { ...options, body })),
    patch: (path, body, options) => unwrap(request('PATCH', path, { ...options, body })),
    del: (path, options) => unwrap(request('DELETE', path, options)),
    url: apiUrl,
  };
}

function abortError(signal) {
  if (signal?.reason instanceof Error && signal.reason.name === 'AbortError') return signal.reason;
  const error = new Error('The operation was aborted.');
  error.name = 'AbortError';
  return error;
}

/** Default instance used by the app. */
export const api = createApi();

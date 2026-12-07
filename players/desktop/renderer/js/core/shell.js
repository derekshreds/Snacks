// Thin wrapper over the preload bridge `window.snacks.shell` (electron/preload.cjs). DOM-free.
//
// Every method returns a Promise and rejects with ShellError { code, message, retryAfterSeconds }.
// Codes: the API error codes plus unreachable | not_snacks | tls | server_disabled | needs_auth.
// Errors that cross Electron's contextBridge lose custom fields, so the code is also recovered
// from the message when needed.

import { createEmitter } from './emitter.js';

const KNOWN_CODES = [
  'pin_required', 'pin_invalid', 'unauthorized', 'forbidden', 'device_limit', 'server_disabled',
  'unreachable', 'not_snacks', 'tls', 'needs_auth', 'bad_request', 'not_found', 'capacity', 'too_many_attempts',
];

export class ShellError extends Error {
  constructor({ code = 'unknown', message, retryAfterSeconds = null, details = null }) {
    super(message || 'Something went wrong.');
    this.name = 'ShellError';
    this.code = code;
    this.retryAfterSeconds = retryAfterSeconds;
    this.details = details;
  }
}

/** Converts whatever the bridge rejected with into a ShellError. Exported for tests. */
export function toShellError(error) {
  if (error instanceof ShellError) return error;
  const raw = error ?? {};
  let code = typeof raw.code === 'string' ? raw.code : null;
  let message = typeof raw.message === 'string' ? raw.message : String(raw);
  let retryAfterSeconds = typeof raw.retryAfterSeconds === 'number' ? raw.retryAfterSeconds : null;

  if (!code && message) {
    // e.g. "Error invoking remote method 'shell:activate': Error: {"code":"pin_invalid",...}"
    const json = message.match(/\{.*\}/s);
    if (json) {
      try {
        const parsed = JSON.parse(json[0]);
        code = parsed.code ?? parsed.error ?? null;
        if (typeof parsed.message === 'string') message = parsed.message;
        if (typeof parsed.retryAfterSeconds === 'number') retryAfterSeconds = parsed.retryAfterSeconds;
      } catch {
        /* not JSON */
      }
    }
    code ??= KNOWN_CODES.find((known) => message.includes(known)) ?? null;
  }
  if (message.startsWith('Error invoking remote method')) message = message.replace(/^Error invoking remote method '[^']*': (Error: )?/, '');
  return new ShellError({ code: code ?? 'unknown', message, retryAfterSeconds, details: raw.details ?? null });
}

function bridge() {
  return globalThis.snacks?.shell ?? null;
}

async function call(name, ...args) {
  const target = bridge();
  if (!target) throw new ShellError({ code: 'no_shell', message: 'Snacks needs its desktop app to run.' });
  const parts = name.split('.');
  const fn = parts.reduce((object, key) => object?.[key], target);
  if (typeof fn !== 'function') throw new ShellError({ code: 'no_shell', message: `Shell method ${name} is unavailable.` });
  try {
    return await fn(...args);
  } catch (error) {
    throw toShellError(error);
  }
}

// ---- Shell events: one bridge listener, fanned out locally ---------------------

const events = createEmitter();
let bridgeListening = false;

function ensureBridgeListener() {
  if (bridgeListening) return;
  const target = bridge();
  if (!target?.onEvent) return;
  bridgeListening = true;
  target.onEvent((event) => {
    if (event && typeof event.type === 'string') events.emit(event.type, event);
  });
}

// ---- Preferences: cached copy so reads are synchronous after boot ------------

const prefsState = {
  device: { tvMode: false, reduceMotion: false, volume: 1, muted: false, dynamicRange: 'auto', homePreviews: 'on', highVisibilityFocus: false, updateCheck: true, autoUpdate: false, sandboxNoteSeen: false },
  profile: {},
};
const prefsEvents = createEmitter();

function mergePrefs(partial) {
  if (partial?.device) Object.assign(prefsState.device, partial.device);
  if (partial?.profile) Object.assign(prefsState.profile, partial.profile);
}

export const shell = {
  get available() {
    return Boolean(bridge());
  },

  getState: () => call('getState'),
  connect: (url) => call('connect', url),
  signIn: (credentials) => call('signIn', credentials),
  activate: (profileKey, pin) => (pin === undefined ? call('activate', profileKey) : call('activate', profileKey, pin)),
  /** The renderer's PIN-less ask: the shell PARKS a 200 until settleAsk —
   *  take: installed (unless the user chose something else since: `superseded`); drop: nothing installed. */
  ask: (profileKey) => call('activate', profileKey, null, { hold: true }),
  settleAsk: (profileKey, take, park = null) => call('settleAsk', profileKey, take === true, park),
  /** The switch chain ended (no arguments) → { key, held, outcome }; it closes nothing, so `outcome` is always 'none'. */
  leaveSwitch: () => call('leaveSwitch'),
  /** The active profile's token was revoked and it has no PIN: a new one, minted silently → { ok }. */
  reauthenticate: () => call('reauthenticate'),
  signOut: (profileKey) => call('signOut', profileKey),
  forget: (profileKey) => call('forget', profileKey),
  /** { username } to prefill when a signed-out profile signs in again, else null. */
  signInHint: (profileKey) => call('signInHint', profileKey),
  /** One profile's facts as the server lists them now (GET /profiles; nothing minted), or null. */
  readProfile: (profileKey) => call('readProfile', profileKey),
  /** The household profiles the server lists now, read again (the picker's mount) → the shell state after it. */
  refreshProfiles: () => call('refreshProfiles'),
  flushDone: () => call('flushDone'),
  setFullscreen: (value) => call('setFullscreen', Boolean(value)),
  /** Without `stage`: the system browser. With a stage rect (CSS px): in-app over that rect. */
  openTrailer: (youtubeKey, stage) => (stage ? call('openTrailer', youtubeKey, stage) : call('openTrailer', youtubeKey)),
  /** A music credit's source page (Wikipedia article, Commons file page, fanart.tv artist page) in the system browser. */
  openCredit: (url) => call('openCredit', url),
  setTrailerBounds: (stage) => call('setTrailerBounds', stage),
  closeTrailer: () => call('closeTrailer'),
  secureStorageMode: () => call('secureStorageMode'),
  /** Self-update: state { status, version, percent, selfUpdate, reason, releaseUrl } (or null), "Restart" into a downloaded
   *  update, and the releases page in the browser (a build that cannot update itself). */
  updates: {
    getState: () => call('updates.getState'),
    restart: () => call('updates.restart'),
    download: () => call('updates.download'),
  },

  /**
   * Subscribes to shell events by type ('auth-required', 'auth-asking', 'flush-request', 'fullscreen', 'trailer', 'update') or '*'.
   * Returns an unsubscribe function.
   */
  on(type, fn) {
    ensureBridgeListener();
    return events.on(type, fn);
  },

  prefs: {
    /** Loads prefs from the shell (call once at boot) and returns the cached copy. */
    async load() {
      try {
        mergePrefs(await call('prefs.get'));
      } catch {
        /* keep defaults; the UI still works without persisted prefs */
      }
      return prefsState;
    },
    /** Synchronous cached read. */
    get: () => prefsState,
    /** Persists a partial `{ device?: {...}, profile?: {...} }` and notifies subscribers. */
    async set(partial) {
      mergePrefs(partial);
      prefsEvents.emit('change', prefsState);
      await call('prefs.set', partial);
      return prefsState;
    },
    subscribe: (fn) => prefsEvents.on('change', fn),
    /** Replaces the profile half (after a profile switch). */
    resetProfile(profilePrefs = {}) {
      prefsState.profile = { ...profilePrefs };
      prefsEvents.emit('change', prefsState);
    },
  },
};

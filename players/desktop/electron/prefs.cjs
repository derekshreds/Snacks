'use strict';
// Device-global and per-profile preferences (shell.prefs in the Shell contract), stored in
// userData/preferences.json. Contains no credentials. Server-owned preferences (languages,
// subtitle mode, autoplay) live on the server under /me/preferences.

const path = require('node:path');
const { ShellError } = require('./errors.cjs');
const { writeFileAtomic, readJsonFile, createQueue } = require('./files.cjs');

const FILE = 'preferences.json';
const MAX_BYTES = 64 * 1024;

const isBool = value => typeof value === 'boolean';
const oneOf = (...values) => value => values.includes(value);

const DEVICE = Object.freeze({
  tvMode: { default: false, valid: isBool },
  reduceMotion: { default: false, valid: isBool },
  volume: { default: 1, valid: value => typeof value === 'number' && Number.isFinite(value) && value >= 0 && value <= 1 },
  muted: { default: false, valid: isBool },
  // 'sdr' asks the server for SDR even on an HDR display (it tone-maps); 'auto' follows the display.
  dynamicRange: { default: 'auto', valid: oneOf('auto', 'sdr') },
  // UI conveniences (moved here from the renderer's localStorage): muted previews on Home, and the white
  // "frame" focus look kept as an accessibility option (Settings › Interface).
  homePreviews: { default: 'on', valid: oneOf('on', 'off') },
  highVisibilityFocus: { default: false, valid: isBool },
  navigationSounds: { default: true, valid: isBool },
  // Updates (electron/updater.cjs): look for a new Snacks Player release (on by default; the request carries nothing
  // identifying), and download and install it by itself (opt-in, off by default).
  updateCheck: { default: true, valid: isBool },
  autoUpdate: { default: false, valid: isBool },
  // The one-time note that the AppImage runs without Chromium's sandbox (linux-sandbox.cjs) was shown.
  sandboxNoteSeen: { default: false, valid: isBool },
});
const PROFILE = Object.freeze({
  quality: { default: 'auto', valid: oneOf('auto', 'original', '2160', '1080', '720', '480') },
  // Bits per second, or null for no cap.
  maxBitrate: { default: null, valid: value => value === null || (Number.isSafeInteger(value) && value >= 250_000 && value <= 1_000_000_000) },
  subtitleSize: { default: 'medium', valid: oneOf('small', 'medium', 'large', 'xlarge') },
  subtitleBackground: { default: 'shadow', valid: oneOf('none', 'shadow', 'box') },
});

const defaults = schema => Object.fromEntries(Object.entries(schema).map(([key, spec]) => [key, spec.default]));

// Keeps only valid known keys; with `strict`, an unknown key or invalid value throws.
function pick(schema, input, strict) {
  const out = {};
  if (input === undefined) return out;
  if (!input || typeof input !== 'object' || Array.isArray(input)) {
    if (strict) throw new ShellError('bad_request', 'Preferences must be an object.');
    return out;
  }
  for (const [key, value] of Object.entries(input)) {
    const spec = Object.hasOwn(schema, key) ? schema[key] : null;
    if (spec && spec.valid(value)) out[key] = value;
    else if (strict) throw new ShellError('bad_request', `Invalid preference "${String(key).slice(0, 40)}".`);
  }
  return out;
}

// Reads the legacy .NET host format ({"snacks.tvMode", "snacks.muted", "snacks.volume"}).
function migrateLegacy(raw) {
  return pick(DEVICE, { tvMode: raw['snacks.tvMode'], muted: raw['snacks.muted'], volume: raw['snacks.volume'] }, false);
}

function createPrefs({ dataDir }) {
  const file = path.join(dataDir, FILE);
  const queue = createQueue();
  let data = { version: 1, device: {}, profiles: {} };

  async function load() {
    const raw = await readJsonFile(file, MAX_BYTES);
    if (!raw || typeof raw !== 'object') return;
    if (raw.version !== 1) { data = { version: 1, device: migrateLegacy(raw), profiles: {} }; return; }
    const profiles = {};
    for (const [key, value] of Object.entries(raw.profiles && typeof raw.profiles === 'object' ? raw.profiles : {})) {
      if (/^p[0-9a-f]{32}$/.test(key)) profiles[key] = pick(PROFILE, value, false);
    }
    data = { version: 1, device: pick(DEVICE, raw.device, false), profiles };
  }

  function get(profileKey) {
    return {
      device: { ...defaults(DEVICE), ...data.device },
      profile: { ...defaults(PROFILE), ...(profileKey && data.profiles[profileKey] || {}) },
    };
  }

  // partial = { device?: {...}, profile?: {...} }; profile changes apply to the active profile.
  async function set(partial, profileKey) {
    if (!partial || typeof partial !== 'object' || Array.isArray(partial)) throw new ShellError('bad_request', 'Preferences must be an object.');
    for (const key of Object.keys(partial)) if (key !== 'device' && key !== 'profile') throw new ShellError('bad_request', `Invalid preference group "${String(key).slice(0, 40)}".`);
    const device = pick(DEVICE, partial.device, true);
    const profile = pick(PROFILE, partial.profile, true);
    if (Object.keys(profile).length && !profileKey) throw new ShellError('needs_auth', 'Choose a profile first.');
    const next = {
      version: 1,
      device: { ...data.device, ...device },
      profiles: profileKey && Object.keys(profile).length ? { ...data.profiles, [profileKey]: { ...data.profiles[profileKey], ...profile } } : data.profiles,
    };
    const bytes = JSON.stringify(next);
    if (Buffer.byteLength(bytes) > MAX_BYTES) throw new ShellError('bad_request', 'These preferences exceed the device storage limit.');
    data = next;
    try {
      await queue(() => writeFileAtomic(file, bytes, 0o600));
    } catch {
      throw new ShellError('storage', "Snacks Player couldn't save your preferences. Check your device storage.");
    }
    return get(profileKey);
  }

  async function removeProfile(profileKey) {
    if (!data.profiles[profileKey]) return;
    const { [profileKey]: _removed, ...rest } = data.profiles;
    data = { ...data, profiles: rest };
    const bytes = JSON.stringify(data);
    await queue(() => writeFileAtomic(file, bytes, 0o600)).catch(() => {});
  }

  return { load, get, set, removeProfile };
}

module.exports = { createPrefs, DEVICE, PROFILE };

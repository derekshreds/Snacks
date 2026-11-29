// Formatting helpers shared by every view. Pure functions, no DOM.
// Locale defaults to the system locale; tests pin it with setLocale('en-US').

let locale;
const cache = new Map();

export function setLocale(value) {
  locale = value;
  cache.clear();
}

const byOptions = new WeakMap(); // options object → its cache key (the hot callers pass module constants)

function formatter(kind, options) {
  let optionsKey = byOptions.get(options);
  if (optionsKey === undefined) {
    optionsKey = JSON.stringify(options);
    byOptions.set(options, optionsKey);
  }
  const key = `${kind}|${optionsKey}`;
  let instance = cache.get(key);
  if (!instance) {
    if (kind === 'date') instance = new Intl.DateTimeFormat(locale, options);
    else if (kind === 'number') instance = new Intl.NumberFormat(locale, options);
    else if (kind === 'language') instance = new Intl.DisplayNames(locale, { type: 'language', ...options });
    else if (kind === 'list') instance = new Intl.ListFormat(locale, options);
    cache.set(key, instance);
  }
  return instance;
}

const isNum = (value) => typeof value === 'number' && Number.isFinite(value);
const CLOCK = Object.freeze({ hour: 'numeric', minute: '2-digit' });
const PLAIN = Object.freeze({});

// ---- Durations & times -------------------------------------------------------

/** 10020 → "2h 47m", 2820 → "47m", 30 → "1m", 0/invalid → "". Rounds to the nearest minute. */
export function formatDuration(seconds) {
  if (!isNum(seconds) || seconds <= 0) return '';
  const totalMinutes = Math.max(1, Math.round(seconds / 60));
  const hours = Math.floor(totalMinutes / 60);
  const minutes = totalMinutes % 60;
  if (hours && minutes) return `${hours}h ${minutes}m`;
  if (hours) return `${hours}h`;
  return `${minutes}m`;
}

/** A wait before trying again (Retry-After): 9 → "9 s", 75 → "2 min", 900 → "15 min". Rounds up. */
export function formatWait(seconds) {
  const value = Math.max(1, Math.ceil(isNum(seconds) ? seconds : 1));
  return value < 60 ? `${value} s` : `${Math.ceil(value / 60)} min`;
}

/** Runtime given in minutes (ItemSummary.runtimeMinutes). */
export function formatRuntime(minutes) {
  return isNum(minutes) ? formatDuration(minutes * 60) : '';
}

/** Player clock: 3723 → "1:02:03", 83 → "1:23", -5 → "-0:05". */
export function formatClock(seconds) {
  if (!isNum(seconds)) return '0:00';
  const sign = seconds < 0 ? '-' : '';
  let rest = Math.floor(Math.abs(seconds));
  const hours = Math.floor(rest / 3600);
  rest -= hours * 3600;
  const minutes = Math.floor(rest / 60);
  const secs = rest - minutes * 60;
  const ss = String(secs).padStart(2, '0');
  if (hours) return `${sign}${hours}:${String(minutes).padStart(2, '0')}:${ss}`;
  return `${sign}${minutes}:${ss}`;
}

/** "23m left", "1h 5m left", "Less than a minute left". Empty when unknown. */
export function formatRemaining(positionSeconds, durationSeconds) {
  if (!isNum(durationSeconds) || durationSeconds <= 0) return '';
  const remaining = durationSeconds - (isNum(positionSeconds) ? positionSeconds : 0);
  if (remaining <= 0) return '';
  if (remaining < 60) return 'Less than a minute left';
  return `${formatDuration(remaining)} left`;
}

/** Fraction 0..1 of a leaf item that has been watched, or 0. */
export function progressFraction(positionSeconds, durationSeconds) {
  if (!isNum(positionSeconds) || !isNum(durationSeconds) || durationSeconds <= 0) return 0;
  return Math.min(1, Math.max(0, positionSeconds / durationSeconds));
}

/** "Ends at 11:42 PM" for a remaining time from `now`. */
export function endsAt(remainingSeconds, now = new Date()) {
  if (!isNum(remainingSeconds) || remainingSeconds < 0) return '';
  const end = new Date(now.getTime() + remainingSeconds * 1000);
  return `Ends at ${formatter('date', CLOCK).format(end)}`;
}

/** Wall-clock time of a Date in the OS 12/24 h style: "10:42 PM" / "22:42". */
export function formatTimeOfDay(date) {
  const value = date instanceof Date ? date : new Date(date);
  if (Number.isNaN(value.getTime())) return '';
  return formatter('date', CLOCK).format(value);
}

/** Month (and year when not the current one) of a date: "March" / "March 2023". */
export function formatMonth(value, now = new Date()) {
  const date = value instanceof Date ? value : new Date(value);
  if (Number.isNaN(date.getTime())) return '';
  const options = date.getFullYear() === now.getFullYear() ? { month: 'long' } : { month: 'long', year: 'numeric' };
  return formatter('date', options).format(date);
}

/** Weekday of a date: "Tuesday". */
export function formatWeekday(value) {
  const date = value instanceof Date ? value : new Date(value);
  if (Number.isNaN(date.getTime())) return '';
  return formatter('date', { weekday: 'long' }).format(date);
}

// ---- Episodes ----------------------------------------------------------------

/** episodeCode(2, 4) → "S2 · E4"; season 0 → "Special · E4"; no season → "E4". */
export function episodeCode(season, episode, { separator = ' · ' } = {}) {
  const parts = [];
  if (season === 0) parts.push('Special');
  else if (isNum(season)) parts.push(`S${season}`);
  if (isNum(episode)) parts.push(`E${episode}`);
  return parts.join(separator);
}

/** Season label for tabs: 0 → "Specials", 3 → "Season 3". */
export function seasonLabel(index, title) {
  if (index === 0) return 'Specials';
  if (isNum(index)) return `Season ${index}`;
  return title || 'Season';
}

// ---- Dates -------------------------------------------------------------------

const DAY_MS = 86_400_000;

function startOfDay(date) {
  return new Date(date.getFullYear(), date.getMonth(), date.getDate()).getTime();
}

/** Today / Yesterday / Tomorrow / "3 days ago" / "Mar 4" / "Mar 4, 2023". */
export function relativeDate(value, now = new Date()) {
  const date = value instanceof Date ? value : new Date(value);
  if (Number.isNaN(date.getTime())) return '';
  const days = Math.round((startOfDay(date) - startOfDay(now)) / DAY_MS);
  if (days === 0) return 'Today';
  if (days === -1) return 'Yesterday';
  if (days === 1) return 'Tomorrow';
  if (days < 0 && days > -7) return `${-days} days ago`;
  return formatDate(date, now);
}

/** "Mar 4" in the current year, otherwise "Mar 4, 2023". */
export function formatDate(value, now = new Date()) {
  const date = value instanceof Date ? value : new Date(value);
  if (Number.isNaN(date.getTime())) return '';
  const options = date.getFullYear() === now.getFullYear()
    ? { month: 'short', day: 'numeric' }
    : { month: 'short', day: 'numeric', year: 'numeric' };
  return formatter('date', options).format(date);
}

// ---- Numbers & sizes ---------------------------------------------------------

export function formatNumber(value) {
  return isNum(value) ? formatter('number', PLAIN).format(value) : '';
}

/** formatCount(1, 'episode') → "1 episode"; formatCount(1234, 'title') → "1,234 titles". */
export function formatCount(count, singular, plural = `${singular}s`) {
  const n = isNum(count) ? count : 0;
  return `${formatNumber(n)} ${n === 1 ? singular : plural}`;
}

export function formatBytes(bytes) {
  if (!isNum(bytes) || bytes < 0) return '';
  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  let value = bytes;
  let unit = 0;
  while (value >= 1000 && unit < units.length - 1) {
    value /= 1000;
    unit += 1;
  }
  const digits = value >= 100 || unit === 0 ? 0 : 1;
  return `${value.toFixed(digits)} ${units[unit]}`;
}

export function formatBitrate(bitsPerSecond) {
  if (!isNum(bitsPerSecond) || bitsPerSecond <= 0) return '';
  if (bitsPerSecond >= 1_000_000) return `${(bitsPerSecond / 1_000_000).toFixed(bitsPerSecond >= 10_000_000 ? 0 : 1)} Mbps`;
  return `${Math.round(bitsPerSecond / 1000)} kbps`;
}

/** 1 → "Mono", 2 → "Stereo", 6 → "5.1", 8 → "7.1". */
export function channelLayout(channels) {
  if (!isNum(channels)) return '';
  if (channels === 1) return 'Mono';
  if (channels === 2) return 'Stereo';
  if (channels === 6) return '5.1';
  if (channels === 7) return '6.1';
  if (channels === 8) return '7.1';
  return `${channels} ch`;
}

/** Rating like 8.23 → "8.2". */
export function formatRating(value) {
  return isNum(value) && value > 0 ? value.toFixed(1) : '';
}

// ---- Languages ---------------------------------------------------------------

// ISO 639-2 (what ffprobe reports) → 639-1 for Intl.DisplayNames.
const ISO639_2 = {
  eng: 'en', spa: 'es', fre: 'fr', fra: 'fr', ger: 'de', deu: 'de', ita: 'it', por: 'pt', rus: 'ru', jpn: 'ja',
  kor: 'ko', chi: 'zh', zho: 'zh', ara: 'ar', hin: 'hi', dut: 'nl', nld: 'nl', swe: 'sv', nor: 'no', nob: 'nb',
  dan: 'da', fin: 'fi', pol: 'pl', tur: 'tr', gre: 'el', ell: 'el', heb: 'he', hun: 'hu', cze: 'cs', ces: 'cs',
  tha: 'th', vie: 'vi', ind: 'id', may: 'ms', msa: 'ms', ukr: 'uk', rum: 'ro', ron: 'ro', bul: 'bg', hrv: 'hr',
  srp: 'sr', slv: 'sl', slo: 'sk', slk: 'sk', cat: 'ca', ice: 'is', isl: 'is', per: 'fa', fas: 'fa', tam: 'ta',
  tel: 'te', ben: 'bn', fil: 'fil', tgl: 'tl', est: 'et', lav: 'lv', lit: 'lt',
};

/** "eng" → "English", "pt-BR" → "Brazilian Portuguese", unknown/"und" → "Unknown". */
export function languageName(code) {
  if (!code || code === 'und' || code === 'zxx' || code === 'mis') return 'Unknown';
  const normalized = ISO639_2[code.toLowerCase()] ?? code;
  try {
    return formatter('language', {}).of(normalized) ?? code;
  } catch {
    return code;
  }
}

// ---- Badges, meta lines, labels ---------------------------------------------

const BADGE_ORDER = ['4K', 'HD', 'SD', 'DV', 'HDR10+', 'HDR10', 'HLG', 'Atmos', '7.1', '5.1'];

/** Canonical badge order, unknown badges last, duplicates removed. */
export function sortBadges(badges) {
  if (!Array.isArray(badges)) return [];
  const rank = (badge) => {
    const index = BADGE_ORDER.indexOf(badge);
    return index === -1 ? BADGE_ORDER.length : index;
  };
  return [...new Set(badges)].sort((a, b) => rank(a) - rank(b));
}

/** Joins truthy parts with " · ". */
export function joinMeta(parts, separator = ' · ') {
  return parts.filter((part) => part !== null && part !== undefined && part !== false && part !== '').join(separator);
}

/** Initials for avatars: "Derek Morris" → "DM", "anna" → "A". */
export function initials(name) {
  if (!name) return '?';
  const words = String(name).trim().split(/\s+/).filter(Boolean);
  if (!words.length) return '?';
  const letters = words.length === 1 ? [words[0][0]] : [words[0][0], words[words.length - 1][0]];
  return letters.join('').toUpperCase();
}

/**
 * One-line card subtitle for an ItemSummary:
 * episode → "S2 · E4 · Pilot", season → "10 episodes", track → artist, album → "Artist · 2019", else year.
 */
export function itemSubtitle(item) {
  if (!item) return '';
  switch (item.type) {
    case 'episode':
      return joinMeta([episodeCode(item.parentIndex, item.index), item.title !== item.grandparent?.title ? item.title : null]);
    case 'season':
      return item.userState?.leafCount ? formatCount(item.userState.leafCount, 'episode') : '';
    case 'track':
      return item.artistName || item.grandparent?.title || '';
    case 'album':
      return joinMeta([item.parent?.title, item.year]);
    case 'artist':
      return '';
    case 'show':
      return joinMeta([item.year, item.userState?.leafCount ? formatCount(item.userState.leafCount, 'episode') : null]);
    default:
      return item.year ? String(item.year) : '';
  }
}

/** Display title for cards: episodes show their series title. */
export function itemTitle(item) {
  if (!item) return '';
  if (item.type === 'episode') return item.grandparent?.title || item.title;
  if (item.type === 'season') return item.parent?.title ? `${item.parent.title}` : item.title;
  return item.title;
}

const LIST = Object.freeze({
  conjunction: Object.freeze({ style: 'long', type: 'conjunction' }),
  disjunction: Object.freeze({ style: 'long', type: 'disjunction' }),
  unit: Object.freeze({ style: 'long', type: 'unit' }),
});

/** Human list: ["a","b","c"] → "a, b and c". The formatter is made once per type (Home words a people line per key). */
export function formatList(values, type = 'conjunction') {
  const list = (values || []).filter(Boolean);
  if (!list.length) return '';
  try {
    return formatter('list', LIST[type] ?? { style: 'long', type }).format(list);
  } catch {
    return list.join(', ');
  }
}

// ---- Key names in hints -------------------------------------------------------------------------

const MAC_KEYS = Object.freeze({ enter: 'Return', space: 'Space', alt: '⌥', delete: '⌫', menu: '⌃Return' });
const PC_KEYS = Object.freeze({ enter: 'Enter', space: 'Space', alt: 'Alt', delete: 'Del', menu: '⇧F10' });

/**
 * The keyboard's own names for the keys a hint mentions (⇧F10 needs fn on a Mac keyboard, and Mac keys read
 * Return, ⌥, ⌫). `platform` is the shell's process.platform ('darwin' | 'win32' | 'linux').
 * menu: the item menu's key — ⌃Return on a Mac (Control-click is its right-click), Shift+F10 elsewhere (keys.js
 * accepts both, and the menu key, everywhere).
 */
export function keyNames(platform) {
  return platform === 'darwin' ? MAC_KEYS : PC_KEYS;
}

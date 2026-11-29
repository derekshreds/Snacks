// Home decision information: the facts line, the time cost ("ends 10:42 PM"), the one
// reason line per title, and the title's light colour. DOM-free (tests/renderer/home-reasons.test.mjs).
//
//   factsParts(item, { state, evidence, now })      → [{ kind, text }]   genres · year · length · ends · rating · ★ · badges
//   fitFacts(parts, maxWidth, measure)              → parts that fit on one line (in the drop order below)
//   reasonFor(item, { row, state, now })            → { kind, text } | null   rules a–g (see reasonFor)
//   lengthOf(item, { state, evidence })             → "1h 56m" | "3 seasons" | "4h 50m left" | ""
//   reasonHolds(kind, item, state)                  → is the server's reason still true under this profile's state
//   chapterTicks(item, duration)                    → chapter starts as fractions of the timeline (Continue)
//   titleColors(colors)                             → { field, accent, glow, light }   OKLCH-clamped accent
//   hueColors(hue)                                  → the same for a title with no artwork colours (from its tile hue)
//   titleHue(title)                                 → a stable hue for typographic tiles
//
// Copy voice: sentence case, short, concrete, positive; never filler ("In your library"), never "N/A".
// Household privacy: nothing here ever looks at another profile's viewing (rules read this profile's state only).
// Server evidence (the /home item's decision facts, read through views/home-model.js resolveHome): exact time left for a started show
// (`remainingSeconds`), `seasonCount` / `status` / `endYear`, `ratings[]`, Continue `chapters`, and one `reason` per
// card whose text is used only while its kind still holds under the profile's current state (a local change can make
// it stale before /home revalidates).

import {
  episodeCode, formatClock, formatCount, formatDate, formatDuration, formatMonth, formatRating, formatRuntime, formatTimeOfDay, formatWeekday, sortBadges,
} from '../core/format.js';

const isNum = (value) => typeof value === 'number' && Number.isFinite(value);
const DAY_MS = 86_400_000;
const REASON_MAX = 60;

// ---- Time cost ----------------------------------------------------------------------------------

/** Seconds a leaf runs: durationSeconds, else runtimeMinutes. */
export function leafSeconds(item) {
  if (isNum(item?.durationSeconds) && item.durationSeconds > 0) return item.durationSeconds;
  if (isNum(item?.runtimeMinutes) && item.runtimeMinutes > 0) return item.runtimeMinutes * 60;
  return null;
}

/** In progress for this profile: a position and not finished. */
export function inProgress(state) {
  return Boolean(state && !state.completed && isNum(state.positionSeconds) && state.positionSeconds > 0);
}

/**
 * Seconds the played version runs while the title is in progress: the server's `userState.durationSeconds` (the version the
 * position was saved in; absent on older servers), else the leaf's own (leafSeconds).
 */
export function playedSeconds(item, state) {
  if (inProgress(state) && isNum(state.durationSeconds) && state.durationSeconds > 0) return state.durationSeconds;
  return leafSeconds(item);
}

/** "34 min left" (under an hour) / "1h 12m left" / "Less than a minute left". */
export function remainingText(seconds) {
  if (!isNum(seconds) || seconds <= 0) return '';
  if (seconds < 60) return 'Less than a minute left';
  if (seconds < 3600) return `${Math.max(1, Math.round(seconds / 60))} min left`;
  return `${formatDuration(seconds)} left`;
}

/** "ends 10:42 PM" for `remaining` seconds from `now` (OS 12/24 h). */
export function endsText(remaining, now = new Date()) {
  if (!isNum(remaining) || remaining <= 0) return '';
  return `ends ${formatTimeOfDay(new Date(now.getTime() + remaining * 1000))}`;
}

/** Remaining seconds of a leaf for this profile (the whole runtime when not started). */
export function remainingSeconds(item, state) {
  const total = playedSeconds(item, state);
  if (!total) return null;
  return inProgress(state) ? Math.max(0, total - state.positionSeconds) : total;
}

/**
 * Length shown in the facts line:
 *   movie / episode  "1h 56m" (runtimeMinutes, else durationSeconds)
 *   show, started    "4h 50m left": the server's exact `remainingSeconds` over the unwatched episodes (it is
 *                    null until the profile starts the show). An older server without it: "about …" = unwatched
 *                    leaves × typical episode runtime ("about" is mandatory then).
 *   show, not started  "3 seasons" (`seasonCount`, else the detail's seasons), else "8 episodes"
 *   album  "48 min" (evidence totalDurationSeconds)
 */
export function lengthOf(item, { state = item?.userState, evidence = null } = {}) {
  if (!item) return '';
  if (item.type === 'movie' || item.type === 'episode') {
    return formatRuntime(item.runtimeMinutes) || formatDuration(item.durationSeconds);
  }
  if (item.type === 'show') {
    const leaves = state?.leafCount;
    const watched = state?.watchedLeafCount ?? 0;
    const finished = isNum(leaves) && leaves > 0 && watched >= leaves;
    if ('remainingSeconds' in item) {
      if (!finished && isNum(item.remainingSeconds) && item.remainingSeconds > 0) return remainingText(item.remainingSeconds);
    } else if (isNum(leaves) && watched > 0 && watched < leaves && isNum(item.runtimeMinutes) && item.runtimeMinutes > 0) {
      return `about ${formatDuration((leaves - watched) * item.runtimeMinutes * 60)} left`;
    }
    const seasons = isNum(item.seasonCount) ? item.seasonCount : (evidence?.seasons ?? []).filter((season) => season.index !== 0).length;
    if (seasons > 1) return formatCount(seasons, 'season');
    if (isNum(leaves) && leaves > 0) return formatCount(leaves, 'episode');
    return '';
  }
  if (item.type === 'album') return formatDuration(evidence?.totalDurationSeconds);
  return '';
}

// ---- Facts line -----------------------------------------------------------------------------------

/**
 * Facts in order: genres (≤ 2) · year · length · ends HH:MM · content rating (chip) · ★ rating · ≤ 2 badges.
 * In-progress leaves show the full length without "ends" (the reason line carries "… left · ends …").
 * Albums: artist · year · N tracks · length. Missing parts are omitted, never "N/A".
 */
export function factsParts(item, { state = item?.userState, evidence = null, now = new Date() } = {}) {
  if (!item) return [];
  const parts = [];
  const push = (kind, text) => {
    if (text !== null && text !== undefined && text !== '') parts.push({ kind, text: String(text) });
  };
  if (item.type === 'album') {
    push('artist', item.parent?.title ?? item.artistName ?? evidence?.artist?.title);
    push('year', item.year);
    const tracks = state?.leafCount ?? evidence?.tracks?.length;
    if (isNum(tracks) && tracks > 0) push('tracks', formatCount(tracks, 'track'));
    push('length', lengthOf(item, { state, evidence }));
    return parts;
  }
  const genres = item.genres?.length ? item.genres : item.grandparent?.genres ?? [];
  for (const genre of genres.slice(0, 2)) push('genre', shortGenre(genre));
  push('year', item.type === 'show' ? showYears(item, evidence) : item.year);
  push('length', lengthOf(item, { state, evidence }));
  if ((item.type === 'movie' || item.type === 'episode') && !inProgress(state)) push('ends', endsText(leafSeconds(item), now));
  push('rating', item.contentRating);
  const stars = formatRating(starRating(item));
  if (stars) push('stars', `★ ${stars}`);
  for (const badge of sortBadges(item.badges).slice(0, 2)) push('badge', badge);
  return parts;
}

/** A show's years: "2016–2022" once it ended (`endYear`), "2016–" while it runs, else its first year. */
function showYears(item, evidence) {
  if (!isNum(item.year)) return null;
  if (isNum(item.endYear) && item.endYear > item.year) return `${item.year}–${item.endYear}`;
  if (isNum(item.endYear)) return item.year;
  return /return|production|continu|planned/i.test(item.status ?? evidence?.status ?? '') ? `${item.year}–` : item.year;
}

/** The ★ value on a 10-point scale: the server's `ratings[]` (TMDB) first, else `communityRating`. */
function starRating(item) {
  const rated = (Array.isArray(item.ratings) ? item.ratings : []).find((entry) => isNum(entry?.value) && (entry.scale ?? 10) > 0);
  if (rated) return (rated.value * 10) / (rated.scale ?? 10);
  return item.communityRating;
}

/** TMDB's compound TV genres read long on one line: "Sci-Fi & Fantasy" → "Sci-Fi", "Action & Adventure" → "Action". */
function shortGenre(genre) {
  const text = String(genre ?? '');
  const amp = text.indexOf(' & ');
  return amp > 0 ? text.slice(0, amp) : text;
}

// Drop order when the line overflows; length and "ends" are never dropped.
const DROP_ORDER = [
  (parts) => nth(parts, 'genre', 1),
  (parts) => nth(parts, 'badge', 1),
  (parts) => nth(parts, 'badge', 0),
  (parts) => nth(parts, 'stars', 0),
  (parts) => nth(parts, 'rating', 0),
  (parts) => nth(parts, 'genre', 0),
];

function nth(parts, kind, index) {
  let seen = -1;
  return parts.findIndex((part) => part.kind === kind && ++seen === index);
}

/** The parts that fit on one line of `maxWidth` px; `measure(parts)` returns the line's width (canvas, no layout). */
export function fitFacts(parts, maxWidth, measure) {
  let list = [...parts];
  if (!measure || !(maxWidth > 0)) return list;
  for (const pick of DROP_ORDER) {
    if (measure(list) <= maxWidth) return list;
    // Drop from the end of a kind first (second genre before the first …).
    const index = pick(list);
    if (index >= 0) list = list.filter((_, i) => i !== index);
  }
  return list;
}

// ---- Reason line --------------------------------------------------------------------------------------

/** Server reason text (`reason.text` on a /home card), verbatim, truncated with an ellipsis at 60 characters. */
export function clipReason(text) {
  const value = String(text ?? '').replace(/\s+/g, ' ').trim();
  if (value.length <= REASON_MAX) return value;
  return `${value.slice(0, REASON_MAX - 1).trimEnd()}…`;
}

const startOfDay = (date) => new Date(date.getFullYear(), date.getMonth(), date.getDate()).getTime();
const daysAgo = (value, now) => {
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return null;
  return Math.round((startOfDay(now) - startOfDay(date)) / DAY_MS);
};

function addedText(addedAt, now) {
  const days = daysAgo(addedAt, now);
  if (days === null || days < 0 || days > 14) return null;
  if (days === 0) return 'Added today';
  if (days === 1) return 'Added yesterday';
  if (days <= 6) return `Added ${formatWeekday(addedAt)}`;
  return `Added ${formatDate(addedAt, now)}`;
}

function watchedText(lastPlayedAt, now) {
  const days = daysAgo(lastPlayedAt, now);
  if (days === null || days < 0) return 'Watched';
  if (days === 0) return 'Watched today';
  if (days === 1) return 'Watched yesterday';
  if (days <= 6) return `Watched ${formatWeekday(lastPlayedAt)}`;
  if (days <= 13) return 'Watched last week';
  return `Watched in ${formatMonth(lastPlayedAt, now)}`;
}

// Server reason kinds the client words identically from the profile's state (rules c, d, f).
const LOCAL_KINDS = new Set(['newEpisode', 'episodesLeft', 'inMyList']);

/**
 * True while a server reason's kind is still true for this profile: a local change (My List,
 * watched, progress) can outdate the text before /home revalidates. Unknown kinds (future AI reasons) hold.
 */
export function reasonHolds(kind, item, state = item?.userState) {
  switch (kind) {
    case 'inMyList': return Boolean(state?.inMyList) && !watchedAll(item, state);
    case 'newEpisode': return isNum(state?.newLeafCount) && state.newLeafCount > 0;
    case 'episodesLeft': return isNum(state?.leafCount) && (state.watchedLeafCount ?? 0) > 0 && state.watchedLeafCount < state.leafCount;
    case 'watched': return watchedAll(item, state);
    case 'continue': return inProgress(state);
    case 'nextEpisode': return !state?.completed;
    default: return true;
  }
}

/** Chapter starts of a Continue title as fractions (0, 1) of its timeline: the stage timeline's ticks. */
export function chapterTicks(item, duration = leafSeconds(item)) {
  if (!Array.isArray(item?.chapters) || !(duration > 0)) return [];
  const ticks = item.chapters
    .map((chapter) => chapter?.startSeconds / duration)
    .filter((fraction) => isNum(fraction) && fraction > 0.005 && fraction < 0.995);
  return [...new Set(ticks.map((fraction) => Number(fraction.toFixed(4))))].sort((a, b) => a - b);
}

function watchedAll(item, state) {
  if (!state) return false;
  if (isNum(state.leafCount) && state.leafCount > 0) return (state.watchedLeafCount ?? 0) >= state.leafCount;
  return Boolean(state.completed);
}

/**
 * The one reason a title is here, first match wins:
 *   a  Continue row / in progress, movie     "1h 12m left · ends 11:20 PM"
 *   b  same, episode                         "S2 E4 · 34 min left · ends 10:42 PM"; NextUp at 0: "Next episode · S2 E5"
 *   s  server reason.text (replaces c–g)
 *   c  new episodes                           "2 new episodes" / "New episode"
 *   d  show part watched                      "6 episodes left"
 *   e  recent-* row, added ≤ 14 days ago      "Added today" / "Added Tuesday" / "Added Oct 18"
 *   f  on My List, not watched                "On your list"
 *   g  watched                                "Watched in March" / "Watched last week"
 *   —  nothing: null (the slot stays reserved and empty; no filler)
 * Returns { kind, text } | null.
 */
export function reasonFor(item, { row = null, state = item?.userState, now = new Date() } = {}) {
  if (!item) return null;
  const leaf = item.type === 'movie' || item.type === 'episode';
  const continueRow = row?.kind === 'continue';
  if (leaf && (continueRow || inProgress(state))) {
    const code = item.type === 'episode' ? episodeCode(item.parentIndex, item.index, { separator: ' ' }) : '';
    if (inProgress(state)) {
      const remaining = remainingSeconds(item, state);
      const text = [code, remainingText(remaining), endsText(remaining, now)].filter(Boolean).join(' · ');
      if (text) return { kind: 'continue', text };
    } else if (item.type === 'episode' && continueRow) {
      return { kind: 'nextEpisode', text: code ? `Next episode · ${code}` : 'Next episode' };
    }
  }
  // The server's reason (rule s), only while its kind still holds under this profile's state. Kinds the client words the
  // same way from that state (counts, My List) use the local rules below, so a count is never a response old.
  const kind = item.reason?.kind ?? 'server';
  const server = item.reason?.text && !LOCAL_KINDS.has(kind) && reasonHolds(kind, item, state) ? clipReason(item.reason.text) : '';
  if (server) return { kind, text: server };
  const fresh = state?.newLeafCount;
  if (isNum(fresh) && fresh > 0) return { kind: 'newEpisode', text: fresh === 1 ? 'New episode' : `${fresh} new episodes` };
  if (item.type === 'show' && isNum(state?.leafCount) && (state.watchedLeafCount ?? 0) > 0 && state.watchedLeafCount < state.leafCount) {
    const left = state.leafCount - state.watchedLeafCount;
    return { kind: 'episodesLeft', text: left === 1 ? '1 episode left' : `${left} episodes left` };
  }
  if (String(row?.id ?? '').startsWith('recent-') && item.addedAt) {
    const text = addedText(item.addedAt, now);
    if (text) return { kind: 'recentlyAdded', text };
  }
  const watched = watchedAll(item, state);
  if (state?.inMyList && !watched) return { kind: 'inMyList', text: 'On your list' };
  if (watched && (state?.lastPlayedAt || state?.completed)) return { kind: 'watched', text: watchedText(state.lastPlayedAt, now) };
  return null;
}

// ---- Colour (OKLCH) ----------------------------------------------------------------------------------

const HEX = /^#(?:[0-9a-f]{3}|[0-9a-f]{6})$/i;

function hexToRgb(hex) {
  let value = hex.slice(1);
  if (value.length === 3) value = [...value].map((c) => c + c).join('');
  const n = parseInt(value, 16);
  return [(n >> 16) & 255, (n >> 8) & 255, n & 255].map((c) => c / 255);
}

const toLinear = (c) => (c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4);
const toGamma = (c) => (c <= 0.0031308 ? 12.92 * c : 1.055 * c ** (1 / 2.4) - 0.055);

/** sRGB hex → OKLCH { l, c, h }. */
export function hexToOklch(hex) {
  const [r, g, b] = hexToRgb(hex).map(toLinear);
  const l = Math.cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b);
  const m = Math.cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b);
  const s = Math.cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b);
  const L = 0.2104542553 * l + 0.793617785 * m - 0.0040720468 * s;
  const A = 1.9779984951 * l - 2.428592205 * m + 0.4505937099 * s;
  const B = 0.0259040371 * l + 0.7827717662 * m - 0.808675766 * s;
  const hue = (Math.atan2(B, A) * 180) / Math.PI;
  return { l: L, c: Math.hypot(A, B), h: hue < 0 ? hue + 360 : hue };
}

function oklchToLinear({ l, c, h }) {
  const rad = (h * Math.PI) / 180;
  const A = c * Math.cos(rad);
  const B = c * Math.sin(rad);
  const l1 = (l + 0.3963377774 * A + 0.2158037573 * B) ** 3;
  const m1 = (l - 0.1055613458 * A - 0.0638541728 * B) ** 3;
  const s1 = (l - 0.0894841775 * A - 1.291485548 * B) ** 3;
  return [
    4.0767416621 * l1 - 3.3077115913 * m1 + 0.2309699292 * s1,
    -1.2684380046 * l1 + 2.6097574011 * m1 - 0.3413193965 * s1,
    -0.0041960863 * l1 - 0.7034186147 * m1 + 1.707614701 * s1,
  ];
}

const inGamut = (rgb) => rgb.every((v) => v >= -0.0005 && v <= 1.0005);

/** OKLCH → sRGB hex; out-of-gamut colours keep L and h and lose chroma until they fit. */
export function oklchToHex(color) {
  let candidate = { ...color };
  let rgb = oklchToLinear(candidate);
  if (!inGamut(rgb)) {
    let low = 0;
    let high = color.c;
    for (let i = 0; i < 24; i += 1) {
      const mid = (low + high) / 2;
      if (inGamut(oklchToLinear({ ...color, c: mid }))) low = mid;
      else high = mid;
    }
    candidate = { ...color, c: low };
    rgb = oklchToLinear(candidate);
  }
  return `#${rgb.map((v) => Math.round(Math.min(1, Math.max(0, toGamma(Math.min(1, Math.max(0, v))))) * 255).toString(16).padStart(2, '0')).join('')}`;
}

const clamp = (value, low, high) => Math.min(high, Math.max(low, value));

export const BRAND_FIELD = '#0d0b18'; // cool violet-black (the stage of a title with no colours)
export const BRAND_LIGHT = '#9a8cf0'; // brand violet at OKLCH C ≈ 0.12

export const WARM_LIGHT = '#f2e3cc'; // the footlight on near-grey art: warm white, OKLCH ≈ (0.92, 0.035, 75)
const NEUTRAL_CHROMA = 0.05; // below this the title's palette reads as grey: a tinted light would vanish
const GLOW_MIN_DL = 0.45; // the light stays at least this much lighter than the field it rises into

/**
 * The footlight's colour and strength for a palette (Home's signature light): the accent, made a light — at least OKLCH
 * C 0.1 and L 0.72 — or, on near-grey art (Arrival), a warm white, since a desaturated accent over a grey field
 * disappears whatever its alpha. Never closer than ΔL 0.45 to the field; alpha 0.45–0.6, stronger on darker fields.
 */
function glowFor(source, fieldL) {
  const neutral = source.c < NEUTRAL_CHROMA;
  const base = neutral ? hexToOklch(WARM_LIGHT) : { l: clamp(source.l, 0.72, 0.84), c: clamp(source.c, 0.1, 0.17), h: source.h };
  const glow = oklchToHex({ ...base, l: clamp(Math.max(base.l, fieldL + GLOW_MIN_DL), 0, 0.95) });
  const alpha = clamp(0.64 - 0.5 * fieldL, neutral ? 0.5 : 0.45, 0.6);
  return { glow, light: Number(alpha.toFixed(3)) };
}

/**
 * The stage colours for a title: `field` = artwork.colors.background (the server guarantees white text ≥ 7:1 on
 * it), `accent` = artwork.colors.accent clamped to OKLCH L 0.62–0.78, C 0.06–0.17 (no accent: the background
 * lifted; no colours: brand violet), `glow` + `light` = the footlight's colour and alpha (glowFor).
 */
export function titleColors(colors) {
  const known = colors && typeof colors === 'object' ? colorMemo.get(colors) : undefined;
  if (known) return known;
  const result = computeTitleColors(colors);
  if (colors && typeof colors === 'object') colorMemo.set(colors, result);
  return result;
}

// A title's colours are worked out once per artwork colours object (a /home response's own): Home asks for them on
// every key, and the OKLCH round trips were a few per cent of the key's task. Callers never
// change the result.
const colorMemo = new WeakMap();

function computeTitleColors(colors) {
  const bg = HEX.test(colors?.background ?? '') ? colors.background : null;
  const accentIn = HEX.test(colors?.accent ?? '') ? colors.accent : null;
  if (!bg && !accentIn) return { field: BRAND_FIELD, accent: BRAND_LIGHT, glow: BRAND_LIGHT, light: 0.5, brand: true };
  const source = hexToOklch(accentIn ?? bg);
  const accent = oklchToHex({ l: clamp(source.l, 0.62, 0.78), c: clamp(source.c, 0.06, 0.17), h: source.h });
  const field = bg ?? oklchToHex({ l: 0.2, c: clamp(source.c, 0, 0.05), h: source.h });
  const fieldL = hexToOklch(field).l;
  return { field, accent, ...glowFor(source, fieldL), brand: false };
}

/**
 * Stage colours for a title with no artwork colours at all: its own tile hue (titleHue), so the field and the
 * light carry the title the way its typographic tile does, never the anonymous brand field.
 */
export function hueColors(hue) {
  const h = ((Number(hue) % 360) + 360) % 360;
  const field = oklchToHex({ l: 0.26, c: 0.055, h }); // lit enough to read as the title's colour, deep enough for white text ≥ 7:1
  const accent = oklchToHex({ l: 0.72, c: 0.12, h });
  return { field, accent, ...glowFor({ l: 0.72, c: 0.12, h }, hexToOklch(field).l), brand: false, hue: h };
}

/** Relative luminance difference between two hex colours (OKLab L), for the photosensitivity cap. */
export function lightnessDelta(a, b) {
  if (!HEX.test(a ?? '') || !HEX.test(b ?? '')) return 0;
  return Math.abs(hexToOklch(a).l - hexToOklch(b).l);
}

const MUDDY_FROM = 80; // OKLCH hues 80–150 (yellow to yellow-green) read as olive at an avatar's low lightness
const MUDDY_SPAN = 70;

/**
 * A stable hue for a person's or an artist's initials circle: titleHue's hash, spread over the
 * circle minus the olive band, so the same name always gets the same, never muddy, tone.
 */
export function avatarHue(name) {
  const hue = titleHue(name) % (360 - MUDDY_SPAN);
  return hue >= MUDDY_FROM ? hue + MUDDY_SPAN : hue;
}

/** A stable hue (0–359) from a title, for typographic tiles: same title, same tone, everywhere. */
export function titleHue(title) {
  let hash = 2166136261;
  for (const char of String(title ?? '')) {
    hash ^= char.codePointAt(0);
    hash = Math.imul(hash, 16777619) >>> 0;
  }
  return hash % 360;
}

/**
 * The stage's "0:12:40 / 1:48:00" for a Continue card, or null: only while the title is in progress, and only when the
 * position lies within the duration the card names — the version Resume plays; a position past it (an older
 * server's default-version duration) shows no timeline rather than a time past the end.
 */
export function stageTimeline(item, state, rowKind) {
  if (rowKind !== 'continue' || !inProgress(state)) return null;
  const duration = playedSeconds(item, state);
  if (!isNum(duration) || duration <= 0 || state.positionSeconds > duration) return null;
  return `${formatClock(state.positionSeconds)} / ${formatClock(duration)}`;
}

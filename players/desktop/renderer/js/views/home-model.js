// Home: row presentation rules. DOM-free (unit-tested in node).

import { isArtPath } from '../core/images.js';
import { normalizeManifest, previouslyTiles } from '../player/trickplay.js';

/** "See all" destination for a row (null: no browse view matches it — e.g. "Recently played"). */
export function seeAllHref(row) {
  const id = String(row?.id ?? '');
  if (id === 'recent-movies') return '#/movies?sort=added';
  if (id === 'recent-shows') return '#/shows?sort=episodeAdded';
  if (id === 'mylist') return '#/list';
  if (id === 'recent-albums') return '#/music/albums';
  if (id.startsWith('genre:')) {
    const genre = id.slice('genre:'.length);
    if (!genre) return null;
    // Genre rows mix movies and shows: open the browse view that holds most of what the row shows.
    const items = row.items ?? [];
    const shows = items.filter((item) => item.type === 'show').length;
    const target = shows > items.length / 2 ? '#/shows' : '#/movies';
    return `${target}?genre=${encodeURIComponent(genre)}`;
  }
  return null;
}

/**
 * Rows to draw: empty rows dropped, and Continue cards the user just removed (optimistic `hidden`
 * ids, until /home confirms) filtered out. Unchanged rows keep their object identity, so keyed
 * shelves don't re-render.
 */
export function visibleRows(rows, hidden = new Set()) {
  return (rows ?? [])
    .map((row) => (row.kind === 'continue' && hidden.size ? { ...row, items: (row.items ?? []).filter((item) => !hidden.has(item.id)) } : row))
    .filter((row) => row.items?.length);
}

/** Optimistic hides the fresh Continue row already reflects (the server dropped them): forget them. */
export function settledHides(hidden, rows) {
  const continueRow = (rows ?? []).find((row) => row.kind === 'continue');
  const present = new Set((continueRow?.items ?? []).map((item) => item.id));
  return new Set([...hidden].filter((id) => present.has(id)));
}

// ---- /home evidence ----------------------------------------------------------------------------------------
// A title's evidence travels once per response, on its first card (featured first, then the rows in order). Every
// later card of the same title carries `evidenceFrom` and leaves those members out; it keeps its own reason, chapters
// and user state. resolveHome() completes such cards from the first card with the same id, so the rest of Home reads
// every card the same way.

/** The members a later card leaves out and takes from the first card of its id. */
export const EVIDENCE_FIELDS = Object.freeze([
  'overview', 'tagline', 'castPreview', 'directors', 'creators', 'hasTrailer', 'ratings', 'remainingSeconds',
  'nextEpisode', 'playTarget', 'seasonCount', 'status', 'endYear',
]);
/** Stage artwork (on the card's artwork and on its parent/grandparent refs). */
const STAGE_ART = ['backdrops', 'backdropTextless', 'logoTone', 'sizes'];

function withStageArt(own, source) {
  if (!source) return own;
  if (!own) return own ?? null;
  let out = own;
  for (const key of STAGE_ART) {
    if (!(key in own) && key in source) {
      if (out === own) out = { ...own };
      out[key] = source[key];
    }
  }
  return out;
}

function withRefArt(ref, source) {
  if (!ref?.artwork || !source?.artwork) return ref;
  const artwork = withStageArt(ref.artwork, source.artwork);
  return artwork === ref.artwork ? ref : { ...ref, artwork };
}

const resolvedHomes = new WeakMap(); // response → completed response (same rows keep their identity)

/**
 * The /home response with every `evidenceFrom` card completed from the first card of its id. Cards and rows that
 * need nothing keep their object identity, and the same response always resolves to the same object.
 */
export function resolveHome(data) {
  if (!data || typeof data !== 'object') return data;
  const cached = resolvedHomes.get(data);
  if (cached) return cached;
  const first = new Map();
  const remember = (card) => {
    if (card && typeof card.id === 'number' && !card.evidenceFrom && !first.has(card.id)) first.set(card.id, card);
  };
  for (const card of data.featured ?? []) remember(card);
  for (const row of data.rows ?? []) for (const card of row.items ?? []) remember(card);
  const complete = (card) => {
    const source = card?.evidenceFrom ? first.get(card.id) : null;
    if (!source) return card;
    const out = { ...card };
    for (const field of EVIDENCE_FIELDS) if (!(field in card) && field in source) out[field] = source[field];
    out.artwork = withStageArt(card.artwork, source.artwork);
    if (card.parent) out.parent = withRefArt(card.parent, source.parent);
    if (card.grandparent) out.grandparent = withRefArt(card.grandparent, source.grandparent);
    return out;
  };
  const rows = (data.rows ?? []).map((row) => {
    const items = (row.items ?? []).map(complete);
    return items.some((card, index) => card !== row.items[index]) ? { ...row, items } : row;
  });
  const result = rows.every((row, index) => row === data.rows?.[index]) ? data : { ...data, rows };
  resolvedHomes.set(data, result);
  return result;
}

/** True when a card carries the server's evidence (the /home item's decision facts); older servers' cards do not (fetch /items/{id}). */
export function hasEvidence(card) {
  return Boolean(card) && ('castPreview' in card || 'hasTrailer' in card);
}

/** The stage picture of a card (textless first: the panel already names the title), with its known size. */
export function stageBackdrop(card) {
  for (const art of [card?.artwork, card?.grandparent?.artwork, card?.parent?.artwork]) {
    if (!art) continue;
    // Only well-formed entries (a null or a bare string in `backdrops` must not throw; stageStoryboard filters alike).
    const list = Array.isArray(art.backdrops) ? art.backdrops.filter((entry) => typeof entry?.url === 'string') : [];
    const textless = art.backdropTextless ?? list[0]?.url ?? null;
    const path = textless ?? art.backdrop ?? null;
    if (!path) continue;
    const listed = list.find((entry) => entry.url === path);
    const size = listed ?? (path === art.backdrop ? art.sizes?.backdrop : null) ?? null;
    return { path, width: size?.width ?? null, height: size?.height ?? null };
  }
  return null;
}

/** Up to four stage stills for the living still's storyboard: the textless backdrops, best first. */
export function stageStoryboard(card) {
  for (const art of [card?.artwork, card?.grandparent?.artwork]) {
    const list = Array.isArray(art?.backdrops) ? art.backdrops.filter((entry) => typeof entry?.url === 'string') : [];
    if (list.length) return list.slice(0, 4);
  }
  return [];
}

/** The logo's ink tone when the server measured it: "light" | "dark" | null. A dark logo on the dark stage is unreadable. */
export function logoTone(card) {
  const own = card?.artwork?.logo ? card.artwork.logoTone : undefined;
  if (own) return own;
  if (card?.type === 'episode' || card?.type === 'season') return card.grandparent?.artwork?.logoTone ?? card.parent?.artwork?.logoTone ?? null;
  return null;
}

// ---- Continue: the pick-up stage -----------------------------------------------------------------------------------

/** A resume frame is at most this wide (the server makes it ≤ 1920): never ask for more. */
export const RESUME_FRAME_MAX = 1920;

/** A picture this much narrower than the box it fills (in device pixels) is soft on a 4K screen: the stage won't use it. */
export const STAGE_MIN_FILL = 0.75;

/**
 * The picture of a Continue title, in the ladder's order: the profile's resume frame (`userState.resumeFrame`, the
 * keyframe just before where Resume starts) → the episode's still → the stage backdrop (the show's for an episode) →
 * null (the caller's poster plate). `state` is `userState.of(card)`: the resume frame lives only in the per-profile
 * user-state store, which a profile switch clears. Returns { path, width, kind: 'resume' | 'still' | 'backdrop' }.
 * `boxWidth` (device px, the stage's): the resume frame (≤ RESUME_FRAME_MAX wide) is passed over when it would be
 * stretched beyond 1 / STAGE_MIN_FILL (a 1920 frame on a 3916 px stage is a 2× upscale): the stage then shows the
 * title's own picture, and the frame stays on the tile and as the last "Previously" frame.
 */
export function pickupPicture(card, state, { boxWidth = null } = {}) {
  const frame = state?.resumeFrame;
  const fills = !(boxWidth > 0) || RESUME_FRAME_MAX >= STAGE_MIN_FILL * boxWidth;
  if (isArtPath(frame) && fills) return { path: frame, width: RESUME_FRAME_MAX, kind: 'resume' };
  const still = card?.type === 'episode' ? card.artwork?.thumb : null;
  if (isArtPath(still)) return { path: still, width: card.artwork?.sizes?.thumb?.width ?? null, kind: 'still' };
  const backdrop = stageBackdrop(card);
  return backdrop ? { path: backdrop.path, width: backdrop.width, kind: 'backdrop' } : null;
}

/**
 * "Previously" on the pick-up stage: up to `count` thumbnails from the Continue card's trickplay reference (the
 * session manifest's shape + `timeOffsetSeconds`, only on ready sets), ending at the stored position. Null without a
 * reference, a started position or at least two frames (no placeholder then). Each tile carries `resumeAt`; the last
 * one is where you stopped (`stop`), drawn from the resume frame when there is one (`stopFrame`, its artwork path).
 */
export function pickupFilmstrip(card, state, { count = 5 } = {}) {
  const manifest = normalizeManifest(card?.trickplay);
  const position = Number(state?.positionSeconds);
  if (!manifest || !(position > 0)) return null;
  const tiles = previouslyTiles(manifest, position, { count });
  if (tiles.length < 2) return null;
  const frame = state?.resumeFrame;
  return { manifest, tiles, stopFrame: isArtPath(frame) ? frame : null };
}

// ---- Stage model memo ----

/**
 * The stage model's memo (kept apart from home.js so the rule is unit-tested): a card's model is reused while
 * every input is the very same object or value — the item, its row, its user state (a progress, watched or My List change
 * makes a new object), the /home evidence, the minute (time-relative facts such as "ends 10:42 PM"), the stage geometry,
 * the motion setting and the previews preference — and rebuilt as soon as one differs.
 */
export function modelInputs({ item, row, state, evidence, now = Date.now(), geometry, reducedMotion, previews }) {
  return [item, row, state, evidence, Math.floor(now / 60_000), geometry, reducedMotion, previews];
}

/** A keyed memo over modelInputs: get(key, inputs, build) returns the kept model or build()'s; clear() forgets all. */
export function createModelMemo() {
  const models = new Map(); // key → { inputs, model }
  return {
    get(key, inputs, build) {
      const kept = models.get(key);
      if (kept && kept.inputs.length === inputs.length && kept.inputs.every((value, index) => value === inputs[index])) return kept.model;
      const model = build();
      models.set(key, { inputs, model });
      return model;
    },
    clear: () => models.clear(),
    get size() {
      return models.size;
    },
  };
}

// ---- /home query (client delta 8) ----

const ZONE = /^[A-Za-z0-9_+\-/]{1,64}$/;

/** The /home query: the viewer's IANA time zone (day names in reasons), omitted when unknown or malformed. */
export function homeQuery(timeZone = safeTimeZone()) {
  return ZONE.test(timeZone ?? '') ? { tz: timeZone } : undefined;
}

function safeTimeZone() {
  try {
    return Intl.DateTimeFormat().resolvedOptions().timeZone;
  } catch {
    return null;
  }
}

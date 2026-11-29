// Detail pages (movie / show / episode / person): play-button model, season choice, versions, technical
// details, and the header's decision information (in the same language as the Home panel —
// title box, facts, one status line, people). DOM-free (unit-tested in node); views turn these into templates.

import {
  channelLayout, episodeCode, formatBitrate, formatBytes, formatCount, formatDuration, formatList, formatRemaining, languageName,
  progressFraction,
} from '../core/format.js';
import { artUrl, snapUp } from '../core/images.js';
import { endsText, inProgress, playedSeconds, reasonFor, remainingSeconds, remainingText } from './home-reasons.js';

const isNum = (value) => typeof value === 'number' && Number.isFinite(value);

/**
 * Date-only strings ("2024-03-01", releaseDate) are calendar days, not UTC instants: parse them as a
 * local date so they never show as the previous day west of UTC. Other values pass to Date. No value
 * (null — the server's "unknown") is no date: new Date(null) is the epoch, which showed every
 * undated episode as "Dec 31, 1969".
 */
export function localDay(value) {
  if (value === null || value === undefined || value === '') return null;
  if (typeof value === 'string') {
    const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(value);
    if (match) return new Date(Number(match[1]), Number(match[2]) - 1, Number(match[3]));
  }
  const date = value instanceof Date ? value : new Date(value);
  return Number.isNaN(date.getTime()) ? null : date;
}

/** Duration of a leaf item in seconds (durationSeconds, else runtimeMinutes). */
export function leafDuration(item) {
  if (isNum(item?.durationSeconds) && item.durationSeconds > 0) return item.durationSeconds;
  if (isNum(item?.runtimeMinutes) && item.runtimeMinutes > 0) return item.runtimeMinutes * 60;
  return null;
}

/**
 * Primary action for a movie or episode.
 * → { resumable, label: 'Play'|'Resume', fraction, remaining, positionSeconds }
 * Resume whenever the server keeps a position that is not completed: the server owns completion, per the version
 * played, so a position past the default version's duration (a longer cut was played) is still resumed — its
 * bar full and no time left shown, never "Play" from the start.
 */
export function leafPlayModel(item, state) {
  const duration = playedSeconds(item, state) ?? leafDuration(item); // the played version's while in progress
  const position = isNum(state?.positionSeconds) ? state.positionSeconds : 0;
  const resumable = Boolean(state && !state.completed && position > 0);
  return {
    resumable,
    label: resumable ? 'Resume' : 'Play',
    fraction: resumable ? progressFraction(position, duration) : 0,
    remaining: resumable ? formatRemaining(position, duration) : '',
    positionSeconds: resumable ? position : 0,
  };
}

/** Containers: every visible leaf watched. */
export function isCaughtUp(state) {
  return Boolean(state && isNum(state.leafCount) && state.leafCount > 0 && (state.watchedLeafCount ?? 0) >= state.leafCount);
}

/**
 * Primary action for a show, from the server's NextUp resolver (show.nextEpisode).
 * → { itemId | null, label, resumable, fraction, remaining, episode, needsFirstEpisode }
 *   needsFirstEpisode: no next episode (caught up / nothing resolved) — play the first episode.
 */
export function showPlayModel(nextEpisode, nextState, showState) {
  if (nextEpisode) {
    const code = episodeCode(nextEpisode.parentIndex, nextEpisode.index);
    const leaf = leafPlayModel(nextEpisode, nextState);
    return {
      itemId: nextEpisode.id,
      label: `${leaf.resumable ? 'Resume' : 'Play'}${code ? ` ${code}` : ''}`,
      resumable: leaf.resumable,
      fraction: leaf.fraction,
      remaining: leaf.remaining,
      episode: nextEpisode,
      needsFirstEpisode: false,
    };
  }
  return {
    itemId: null,
    label: isCaughtUp(showState) ? 'Watch again' : 'Play',
    resumable: false,
    fraction: 0,
    remaining: '',
    episode: null,
    needsFirstEpisode: true,
  };
}

/**
 * Season to show: ?season= when it exists, else the NextUp episode's season, else the first regular
 * season (specials last), else whatever there is. Returns a season index (number) or null.
 */
export function defaultSeasonIndex(seasons, { requested, nextEpisode } = {}) {
  const list = Array.isArray(seasons) ? seasons : [];
  if (!list.length) return null;
  const has = (index) => list.some((season) => season.index === index);
  const wanted = requested === undefined || requested === null || requested === '' ? NaN : Number(requested);
  if (Number.isInteger(wanted) && has(wanted)) return wanted;
  if (nextEpisode && Number.isInteger(nextEpisode.parentIndex) && has(nextEpisode.parentIndex)) return nextEpisode.parentIndex;
  const regular = list.filter((season) => isNum(season.index) && season.index > 0).sort((a, b) => a.index - b.index);
  if (regular.length) return regular[0].index;
  return list[0].index ?? null;
}

/** Seasons in display order: 1, 2, … then Specials (season 0) last. */
export function orderSeasons(seasons) {
  return [...(seasons ?? [])].sort((a, b) => {
    const ai = a.index === 0 ? Infinity : a.index ?? Infinity;
    const bi = b.index === 0 ? Infinity : b.index ?? Infinity;
    return ai - bi;
  });
}

/** Link that opens an episode on its show page (season selected, episode focused). */
export function episodeHref(item) {
  const showId = item?.grandparent?.id ?? item?.show?.id;
  if (!showId || !isNum(item?.id)) return null;
  const season = isNum(item.parentIndex) ? item.parentIndex : item.season?.index;
  const params = new URLSearchParams();
  if (isNum(season)) params.set('season', String(season));
  params.set('episode', String(item.id));
  return `#/show/${showId}?${params}`;
}

// ---- Versions ------------------------------------------------------------------------------

/** First playable version (the server lists the default version first), else the first one. */
export function defaultVersionId(versions) {
  const list = versions ?? [];
  return (list.find((version) => version.playable !== false) ?? list[0])?.id ?? null;
}

export function unplayableMessage(reason) {
  switch (reason) {
    case 'dolby_vision_p5_unsupported':
      return "This version uses Dolby Vision Profile 5, which this device can't play.";
    case 'hdr_tonemap_unavailable':
      return "This HDR version needs tone mapping for this display, and your server can't tone-map.";
    case 'transcode_unavailable':
      return "This version needs converting, and your server has no video encoder for it.";
    case 'no_video':
      return 'This version has no playable video.';
    case 'media_unavailable':
      return 'The file for this version is offline right now.';
    default:
      return "This version can't play on this device.";
  }
}

/** Version menu entries: [{ id, label, hint, playable }]. */
export function versionOptions(versions) {
  return (versions ?? []).map((version) => ({
    id: version.id,
    label: version.label || version.edition || `Version ${version.id}`,
    hint: [formatBytes(version.sizeBytes), formatBitrate(version.bitrate)].filter(Boolean).join(' · '),
    playable: version.playable !== false,
  }));
}

// ---- Technical details ---------------------------------------------------------------------

const VIDEO_CODECS = { h264: 'H.264', avc: 'H.264', hevc: 'HEVC', h265: 'HEVC', av1: 'AV1', vp9: 'VP9', vp8: 'VP8', mpeg2video: 'MPEG-2', mpeg4: 'MPEG-4', vc1: 'VC-1' };
const AUDIO_CODECS = {
  aac: 'AAC', ac3: 'Dolby Digital', eac3: 'Dolby Digital Plus', truehd: 'Dolby TrueHD', dts: 'DTS', 'dts-hd': 'DTS-HD',
  flac: 'FLAC', opus: 'Opus', mp3: 'MP3', vorbis: 'Vorbis', pcm: 'PCM', alac: 'ALAC',
};
const SUBTITLE_CODECS = {
  subrip: 'SRT', srt: 'SRT', ass: 'ASS', ssa: 'SSA', webvtt: 'WebVTT', mov_text: 'Timed text', hdmv_pgs_subtitle: 'PGS',
  pgs: 'PGS', dvd_subtitle: 'VobSub', dvb_subtitle: 'DVB',
};
const CONTAINERS = { matroska: 'MKV', mkv: 'MKV', mp4: 'MP4', mov: 'MOV', webm: 'WebM', avi: 'AVI', mpegts: 'MPEG-TS', m2ts: 'M2TS' };
const HDR = { hdr10: 'HDR10', hdr10plus: 'HDR10+', 'hdr10+': 'HDR10+', hlg: 'HLG', dv: 'Dolby Vision', dolbyvision: 'Dolby Vision', dovi: 'Dolby Vision' };

const named = (table, value) => (value ? table[String(value).toLowerCase()] ?? String(value).toUpperCase() : '');

/** "4K", "1080p", "720p", "SD" from frame dimensions (letterboxed 3840×1600 is still 4K). */
export function resolutionName(width, height) {
  if (!isNum(width) || !isNum(height)) return '';
  if (width >= 3200 || height >= 1800) return '4K';
  if (width >= 1700 || height >= 1000) return '1080p';
  if (width >= 1200 || height >= 700) return '720p';
  if (height >= 560) return '576p';
  return height >= 470 ? '480p' : 'SD';
}

function videoLine(video) {
  if (!video) return null;
  const parts = [];
  const res = resolutionName(video.width, video.height);
  if (isNum(video.width) && isNum(video.height)) parts.push(`${video.width} × ${video.height}${res ? ` (${res})` : ''}`);
  const codec = named(VIDEO_CODECS, video.codec);
  if (codec) parts.push(video.profile ? `${codec} ${video.profile}` : codec);
  if (isNum(video.bitDepth)) parts.push(`${video.bitDepth}-bit`);
  if (video.hdr) parts.push(named(HDR, video.hdr));
  if (isNum(video.frameRate)) parts.push(`${Number(video.frameRate.toFixed(3))} fps`);
  return parts.join(' · ');
}

// Track titles often just repeat the language/codec ("English 5.1", "Español · AAC 2.0"): only show
// a title that adds something (e.g. "Director's commentary").
const REDUNDANT_TITLE = /\b(aac|ac-?3|e-?ac-?3|dts|truehd|atmos|flac|opus|mp3|pcm|stereo|mono|surround|[257]\.[01]|srt|pgs|ass|vobsub|subrip)\b/i;

function informativeTitle(title, language) {
  if (!title) return null;
  const name = languageName(language).toLowerCase();
  const lower = title.toLowerCase();
  if (lower === name || lower.startsWith(name) || REDUNDANT_TITLE.test(title)) return null;
  return title;
}

function audioLine(track) {
  const parts = [languageName(track.language)];
  const codec = named(AUDIO_CODECS, track.codec);
  const layout = channelLayout(track.channels);
  parts.push([codec, layout].filter(Boolean).join(' '));
  const title = informativeTitle(track.title, track.language);
  if (title) parts.push(title);
  if (track.default) parts.push('Default');
  return parts.filter(Boolean).join(' · ');
}

function subtitleLine(track) {
  const parts = [languageName(track.language)];
  const title = informativeTitle(track.title, track.language);
  if (title) parts.push(title);
  parts.push(named(SUBTITLE_CODECS, track.codec));
  if (track.forced) parts.push('Forced');
  if (track.source === 'external' || track.source === 'sidecar') parts.push('External');
  return parts.filter(Boolean).join(' · ');
}

/**
 * Technical details for one version: [{ title, lines: [string] }], empty sections omitted.
 */
export function techSections(version) {
  if (!version) return [];
  const sections = [];
  const video = videoLine(version.video);
  if (video) sections.push({ title: 'Video', lines: [video] });
  const audio = (version.audio ?? []).map(audioLine);
  if (audio.length) sections.push({ title: audio.length === 1 ? 'Audio' : `Audio (${audio.length})`, lines: audio });
  const subtitles = (version.subtitles ?? []).map(subtitleLine);
  if (subtitles.length) sections.push({ title: subtitles.length === 1 ? 'Subtitles' : `Subtitles (${subtitles.length})`, lines: subtitles });
  const file = [
    named(CONTAINERS, version.container),
    formatDuration(version.durationSeconds),
    formatBytes(version.sizeBytes),
    formatBitrate(version.bitrate),
  ].filter(Boolean).join(' · ');
  if (file) sections.push({ title: 'File', lines: [file] });
  return sections;
}

/** Dedupes cast entries by person, joining their characters. Pure. */
export function castPeople(cast) {
  const people = new Map();
  for (const member of cast ?? []) {
    if (!member?.name) continue;
    const key = typeof member.personId === 'number' ? member.personId : `name:${member.name}`;
    const existing = people.get(key);
    if (existing) {
      if (member.character && !existing.characters.includes(member.character)) existing.characters.push(member.character);
      continue;
    }
    people.set(key, {
      id: key,
      personId: typeof member.personId === 'number' ? member.personId : null,
      name: member.name,
      profile: member.profile ?? null,
      characters: member.character ? [member.character] : [],
    });
  }
  return [...people.values()];
}

// ---- Credits & trailers -------------------------------------------------------------------

const WRITER_JOBS = new Set(['writer', 'screenplay', 'story', 'novel', 'teleplay', 'author', 'characters']);
const CREATOR_JOBS = new Set(['creator', 'created by', 'series creator']);

/**
 * crew → { directors, writers, creators }: [{ personId, name }] each, deduplicated by person.
 * Creators (shows) get their own "Created by" line instead of being listed as writers.
 */
export function creditGroups(crew) {
  const directors = new Map();
  const writers = new Map();
  const creators = new Map();
  for (const member of crew ?? []) {
    if (!member?.name) continue;
    const job = String(member.job ?? '').toLowerCase();
    const key = member.personId ?? member.name;
    if (job === 'director') directors.set(key, member);
    else if (CREATOR_JOBS.has(job)) creators.set(key, member);
    else if (WRITER_JOBS.has(job)) writers.set(key, member);
  }
  // Someone credited as creator and writer reads once, as the creator.
  for (const key of creators.keys()) writers.delete(key);
  return { directors: [...directors.values()], writers: [...writers.values()], creators: [...creators.values()] };
}

const YOUTUBE_KEY = /^[A-Za-z0-9_-]{11}$/;

/** The first playable YouTube trailer key (the shell validates it again), or null. */
export function trailerKey(trailers) {
  const trailer = (trailers ?? []).find((entry) => String(entry.site).toLowerCase() === 'youtube' && YOUTUBE_KEY.test(entry.key ?? ''));
  return trailer?.key ?? null;
}

// ---- Header: title box, picture, status, people ----------------------------------------------------------

/** Display-type size bucket for a title set in type (display-xl 64 / 52 / 44 px at 1920): 'xl' | 'l' | 'm'. */
export function titleSize(title) {
  const length = [...String(title ?? '')].length;
  if (length <= 14) return 'xl';
  if (length <= 24) return 'l';
  return 'm';
}

/**
 * The header picture: a textless backdrop first (the title box already names the title), then the first of
 * `backdrops[]`, then `backdrop`; an episode or season falls back to its show's. → { path, width, height } with the
 * original's size when the server knows it (`backdrops[].width` / `sizes.backdrop`), else null sizes.
 */
export function headerBackdrop(item) {
  for (const art of [item?.artwork, item?.grandparent?.artwork, item?.parent?.artwork]) {
    if (!art) continue;
    const list = Array.isArray(art.backdrops) ? art.backdrops.filter((entry) => typeof entry?.url === 'string') : [];
    const path = art.backdropTextless ?? list[0]?.url ?? art.backdrop ?? null;
    if (!path) continue;
    const size = list.find((entry) => entry.url === path) ?? (path === art.backdrop ? art.sizes?.backdrop : null) ?? null;
    return { path, width: isNum(size?.width) ? size.width : null, height: isNum(size?.height) ? size.height : null };
  }
  return null;
}

/**
 * One eager picture for a box `boxW` CSS px wide: `snapUp(boxW × dpr)`, never above 3840 and never above
 * the smallest enumerated width that holds the original (the server sends no more than the original).
 * → { url, width } where `width` is the file width the server will send (null when the original's size is unknown).
 */
export function pictureRequest(path, { boxW, dpr = 1, fileW = null } = {}) {
  const want = snapUp(Math.min(3840, Math.max(1, boxW) * (dpr || 1)));
  const asked = isNum(fileW) && fileW > 0 ? Math.min(want, snapUp(fileW)) : want;
  const url = artUrl(path, asked);
  if (!url) return null;
  return { url, width: isNum(fileW) && fileW > 0 ? Math.min(asked, fileW) : null };
}

/**
 * A show's years need `endYear`, which /items/{id} does not carry (only /home cards do): an ended or cancelled
 * show takes the year of its last season instead. Returns the item itself when nothing is added.
 */
export function withShowYears(item) {
  if (item?.type !== 'show' || isNum(item.endYear) || !/ended|cancel/i.test(item.status ?? '')) return item;
  const years = (item.seasons ?? []).map((season) => season.year).filter(isNum);
  return years.length ? { ...item, endYear: Math.max(...years) } : item;
}

/**
 * Server evidence the cached /home card holds and /items/{id} does not (`ratings[]`, `seasonCount`,
 * `endYear`, a started show's exact `remainingSeconds`). Catalog facts are taken as they are; the time left only
 * while the card's view of this profile's progress still matches the live state (a local change can make it stale
 * before /home revalidates). The detail item's own values always win.
 */
export function withHomeEvidence(item, card, state) {
  if (!item || !card || card.id !== item.id) return item;
  const extra = {};
  for (const key of ['ratings', 'seasonCount', 'endYear']) if (!(key in item) && card[key] !== undefined && card[key] !== null) extra[key] = card[key];
  const sameProgress = (card.userState?.watchedLeafCount ?? null) === (state?.watchedLeafCount ?? null)
    && (card.userState?.positionSeconds ?? 0) === (state?.positionSeconds ?? 0);
  if (item.type === 'show' && !('remainingSeconds' in item) && 'remainingSeconds' in card && sameProgress) extra.remainingSeconds = card.remainingSeconds;
  return Object.keys(extra).length ? { ...item, ...extra } : item;
}

/**
 * The header's one status line (the Home panel's reason slot, in the title's colour) → { kind, text } | null.
 *   movie / episode   in progress "1h 12m left · ends 11:20 PM"; watched "Watched in March"
 *   show              the next episode in progress "S2 E4 · 34 min left · ends 10:42 PM"; new episodes "2 new episodes";
 *                     started "Next episode · S1 E2 · Half Loop"; caught up "Watched in March"
 * "On your list" is never shown here: the My List button already says it. Nothing matched → null (no filler).
 */
export function statusLine(item, { state = item?.userState, next = null, nextState = next?.userState, now = new Date() } = {}) {
  if (!item) return null;
  if (item.type === 'show') {
    if (next && inProgress(nextState)) {
      const code = episodeCode(next.parentIndex, next.index, { separator: ' ' });
      const remaining = remainingSeconds(next, nextState);
      return { kind: 'continue', text: [code, remainingText(remaining), endsText(remaining, now)].filter(Boolean).join(' · ') };
    }
    const fresh = state?.newLeafCount;
    if (isNum(fresh) && fresh > 0) return { kind: 'newEpisode', text: fresh === 1 ? 'New episode' : `${fresh} new episodes` };
    if (next && (state?.watchedLeafCount ?? 0) > 0) {
      const code = episodeCode(next.parentIndex, next.index, { separator: ' ' });
      return { kind: 'nextEpisode', text: ['Next episode', code, next.title].filter(Boolean).join(' · ') };
    }
  }
  const reason = reasonFor(item, { state, now });
  if (!reason || reason.kind === 'inMyList' || reason.kind === 'recentlyAdded' || (item.type === 'show' && reason.kind === 'episodesLeft')) return null;
  return reason;
}

/** "Dir. Denis Villeneuve · With A, B and C" / "Created by Dan Erickson · With …" (the Home panel's people line). */
export function peopleLine(item) {
  const { directors, creators } = creditGroups(item?.crew);
  const cast = castPeople(item?.cast).map((person) => person.name);
  const lead = directors.length ? `Dir. ${directors[0].name}` : creators.length ? `Created by ${creators[0].name}` : '';
  const withLine = cast.length ? `With ${formatList(cast.slice(0, 3))}` : '';
  return [lead, withLine].filter(Boolean).join(' · ');
}

/**
 * Cast & crew circles: the cast (deduplicated, billing order), then the directors and creators who are not already
 * in it, each with their role ("Director", "Creator"). Same person shape as castPeople.
 */
export function castAndCrew(cast, crew) {
  const people = castPeople(cast);
  const seen = new Set(people.map((person) => person.id));
  const { directors, creators } = creditGroups(crew);
  for (const [list, role] of [[creators, 'Creator'], [directors, 'Director']]) {
    for (const member of list) {
      const id = typeof member.personId === 'number' ? member.personId : `name:${member.name}`;
      const known = people.find((person) => person.id === id);
      if (known) {
        if (!known.characters.includes(role)) known.characters.push(role);
        continue;
      }
      if (seen.has(id)) continue;
      seen.add(id);
      people.push({ id, personId: typeof member.personId === 'number' ? member.personId : null, name: member.name, profile: member.profile ?? null, characters: [role] });
    }
  }
  return people;
}

// ---- Person page ---------------------------------------------------------------------------------------

const PERSON_TYPES = { movie: 'Movie', show: 'TV show', season: 'TV show', episode: 'TV show' };

/**
 * A person's titles in this library (GET /people/{id} items; the server sends no roles):
 *   knownFor     the best-rated titles first (★, then newest), at most `known`
 *   filmography  every title by year, newest first, as rows [{ year, items }] — only when there is more than the
 *                known-for row already shows (a one-title person gets one row of art, not the same title twice)
 *   summary      "3 movies · 1 TV show in your library" / "Nothing in your library yet"
 */
export function personSections(items, { known = 8 } = {}) {
  const titles = (items ?? []).filter((item) => item && PERSON_TYPES[item.type]);
  const rating = (item) => (isNum(item.communityRating) ? item.communityRating : -1);
  const knownFor = [...titles].sort((a, b) => rating(b) - rating(a) || (b.year ?? 0) - (a.year ?? 0) || String(a.sortTitle ?? a.title).localeCompare(String(b.sortTitle ?? b.title))).slice(0, known);
  const byYear = new Map();
  for (const item of [...titles].sort((a, b) => (b.year ?? -1) - (a.year ?? -1) || String(a.sortTitle ?? a.title).localeCompare(String(b.sortTitle ?? b.title)))) {
    const year = isNum(item.year) ? item.year : null;
    if (!byYear.has(year)) byYear.set(year, []);
    byYear.get(year).push(item);
  }
  const filmography = titles.length > knownFor.length ? [...byYear].map(([year, list]) => ({ year, items: list })) : [];
  const movies = titles.filter((item) => item.type === 'movie').length;
  const shows = titles.length - movies;
  const counts = [movies ? formatCount(movies, 'movie') : null, shows ? formatCount(shows, 'TV show') : null].filter(Boolean);
  return {
    knownFor,
    filmography,
    summary: counts.length ? `${counts.join(' · ')} in your library` : 'Nothing in your library yet',
  };
}

/** "Movie" / "TV show" for a filmography row. */
export function personRowKind(item) {
  return PERSON_TYPES[item?.type] ?? '';
}

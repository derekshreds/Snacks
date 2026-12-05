// The viewer's audio and subtitle choice carried to the next title (Up Next, autoplay, N). DOM-free,
// unit-tested.
//
// The server picks a title's tracks from the request or the profile's preferences only (it keeps no per-show memory), so
// a choice made in the Audio & Subtitles panel is the player's to carry. It is matched onto the next title's tracks by
// what the viewer chose, never by id (stream ids and subtitle ids are per file):
//   audio      by language, then the nearest channel count (the same codec breaks a tie);
//   subtitles  by language, then forced and SDH as chosen, then text over image when text was chosen;
//   "off"      no full subtitles — but forced ones stay (the server's "off" drops them too): the next title's forced
//              track in the language of the audio it plays, else off.
// With forced tracks kept out of automatic picks (Settings › Auto-select forced subtitles off: autoForced false), "off"
// stays off and a carried regular or SDH choice never lands on a forced track; a forced track the viewer chose is still
// carried (their own pick).
// Matched ids go into POST /playback/sessions when the next title has one version (the server then picks the method
// once: a Spanish AC-3 track Direct Streams from the start instead of a PATCH restart); with several versions the
// player switches after the create (matchOnSession on the session's own lists).

const SDH = /\b(?:sdh|cc|hearing[ -]?impaired|hoh)\b/i;

/** A language code compared as written by the server (ISO 639-2, e.g. "eng"); "und" and empty are unknown. */
export function languageKey(language) {
  const key = String(language ?? '').trim().toLowerCase();
  return key && key !== 'und' ? key : null;
}

/** What the viewer chose in an audio track: { language, channels, codec }. */
export function describeAudio(track) {
  if (!track) return null;
  return { language: languageKey(track.language), channels: Number(track.channels) || 0, codec: track.codec ? String(track.codec).toLowerCase() : null };
}

/** What the viewer chose in a subtitle track: { language, forced, sdh, imageBased } (a session track or a version's). */
export function describeSubtitle(track) {
  if (!track) return null;
  const text = `${track.label ?? ''} ${track.title ?? ''}`;
  return {
    language: languageKey(track.language),
    forced: Boolean(track.forced),
    sdh: Boolean(track.hearingImpaired ?? track.sdh) || SDH.test(text),
    imageBased: Boolean(track.imageBased),
  };
}

/** The candidate audio track (`{ index, language, channels, codec }`) that best matches `wanted`, or null. */
export function matchAudio(wanted, candidates = []) {
  const language = wanted?.language ?? null;
  if (!language) return null;
  const same = (candidates ?? []).filter((track) => languageKey(track.language) === language);
  if (!same.length) return null;
  const channels = Number(wanted.channels) || 0;
  const rank = (track) => [
    channels ? Math.abs((Number(track.channels) || 0) - channels) : 0,
    wanted.codec && String(track.codec ?? '').toLowerCase() === wanted.codec ? 0 : 1,
    track.default ? 0 : 1,
  ];
  return [...same].sort((a, b) => compare(rank(a), rank(b)))[0];
}

/**
 * The candidate subtitle id that best matches `wanted`: a described track, or 'off'. `audioLanguage`: the language of
 * the audio the next title plays (for "off": its forced track). Returns an id, 'off', or null (no track in that
 * language: the server's preferences decide).
 */
export function matchSubtitle(wanted, candidates = [], { audioLanguage = null, readLanguage = null, autoForced = true } = {}) {
  const list = candidates ?? [];
  if (wanted === 'off') {
    if (!autoForced) return 'off';
    // Off keeps a forced track only in the language the viewer reads (their subtitle language, else their audio
    // language; with neither, the audio's): never a forced track in a foreign language.
    const audio = languageKey(audioLanguage);
    const read = languageKey(readLanguage) ?? audio;
    const forced = audio && read === audio ? list.find((track) => track.forced && languageKey(track.language) === audio) : null;
    return forced ? forced.id : 'off';
  }
  const language = wanted?.language ?? null;
  if (!language) return null;
  const same = list.filter((track) => languageKey(track.language) === language && (autoForced || wanted.forced || !track.forced));
  if (!same.length) return null;
  const rank = (track) => {
    const described = describeSubtitle(track);
    return [
      described.forced === Boolean(wanted.forced) ? 0 : 1,
      described.sdh === Boolean(wanted.sdh) ? 0 : 1,
      described.imageBased === Boolean(wanted.imageBased) ? 0 : 1,
      track.default ? 0 : 1,
    ];
  };
  return [...same].sort((a, b) => compare(rank(a), rank(b)))[0].id;
}

function compare(a, b) {
  for (let i = 0; i < a.length; i += 1) if (a[i] !== b[i]) return a[i] - b[i];
  return 0;
}

/**
 * The create's track ids for the next title's `version` (its `audio` and `subtitles` lists) from the viewer's carried
 * choice `{ audio: describeAudio(…) | null, subtitle: describeSubtitle(…) | 'off' | null }`. `playingLanguage`: the
 * language of the audio playing now (the forced-track language when no audio choice is carried). Nulls let the server
 * decide by the profile's preferences.
 */
export function carryTracks(carry, version, { playingLanguage = null, readLanguage = null, autoForced = true } = {}) {
  const audio = carry?.audio ? matchAudio(carry.audio, version?.audio) : null;
  const defaultAudio = (version?.audio ?? []).find((track) => track.default) ?? version?.audio?.[0] ?? null;
  const audioLanguage = audio?.language ?? (carry?.audio ? null : languageKey(playingLanguage)) ?? languageKey(defaultAudio?.language);
  const subtitleId = carry?.subtitle ? matchSubtitle(carry.subtitle, version?.subtitles, { audioLanguage, readLanguage, autoForced }) : null;
  return { audioIndex: audio ? audio.index : null, subtitleId };
}

/**
 * The same match on a session's own lists (`audioTracks`, `subtitleTracks`) after a create the version was not known for:
 * { audioIndex, subtitleId } to switch to, each null when what the server selected already matches (or nothing does).
 */
export function matchOnSession(carry, session, { playingLanguage = null, readLanguage = null, autoForced = true } = {}) {
  const audioTracks = session?.audioTracks ?? [];
  const subtitleTracks = session?.subtitleTracks ?? [];
  const selectedAudio = audioTracks.find((track) => track.selected) ?? audioTracks[0] ?? null;
  const audio = carry?.audio ? matchAudio(carry.audio, audioTracks) : null;
  const language = audio?.language ?? (carry?.audio ? null : languageKey(playingLanguage)) ?? selectedAudio?.language;
  const subtitle = carry?.subtitle ? matchSubtitle(carry.subtitle, subtitleTracks, { audioLanguage: language, readLanguage, autoForced }) : null;
  const selectedSubtitle = subtitleTracks.find((track) => track.selected)?.id ?? 'off';
  return {
    audioIndex: audio && audio.index !== selectedAudio?.index ? audio.index : null,
    subtitleId: subtitle !== null && subtitle !== selectedSubtitle ? subtitle : null,
  };
}

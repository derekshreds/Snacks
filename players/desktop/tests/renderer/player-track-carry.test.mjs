// The viewer's audio / subtitle choice carried to the next title: matching by language, channels, forced
// and SDH, "off" keeping forced subtitles, the create's ids for one version, and the match on a session's own lists.
// Run: node --test tests/renderer/
import test from 'node:test';
import assert from 'node:assert/strict';
import { describeAudio, describeSubtitle, matchAudio, matchSubtitle, carryTracks, matchOnSession, languageKey } from '../../renderer/js/player/track-carry.js';

// Two titles with the same layout as the harness's Dune / Alpha Irregular, but other stream ids.
const nextVersion = {
  id: 41,
  audio: [
    { index: 1, codec: 'aac', channels: 2, language: 'eng', title: 'English', default: true },
    { index: 2, codec: 'ac3', channels: 6, language: 'spa', title: 'Spanish 5.1', default: false },
    { index: 3, codec: 'aac', channels: 2, language: 'spa', title: 'Spanish', default: false },
  ],
  subtitles: [
    { id: 's7', codec: 'subrip', language: 'eng', title: 'English', forced: false, imageBased: false },
    { id: 's8', codec: 'subrip', language: 'eng', title: 'English SDH', forced: false, imageBased: false },
    { id: 's9', codec: 'subrip', language: 'spa', title: 'Spanish (Forced)', forced: true, imageBased: false },
    { id: 'e5', codec: 'hdmv_pgs_subtitle', language: 'eng', title: 'English', forced: false, imageBased: true },
  ],
};

test('audio: by language, then the nearest channel count (Spanish 5.1 stays 5.1)', () => {
  const spanish51 = describeAudio({ index: 2, language: 'spa', channels: 6, codec: 'ac3', label: 'Spanish · 5.1' });
  assert.deepEqual(spanish51, { language: 'spa', channels: 6, codec: 'ac3' });
  assert.equal(matchAudio(spanish51, nextVersion.audio).index, 2);
  assert.equal(matchAudio({ language: 'spa', channels: 2, codec: 'aac' }, nextVersion.audio).index, 3);
  assert.equal(matchAudio({ language: 'spa', channels: 6, codec: 'eac3' }, [...nextVersion.audio].reverse()).index, 2, 'channels decide before list order when no codec matches');
  assert.equal(matchAudio({ language: 'fra', channels: 2 }, nextVersion.audio), null, 'no French: the server decides');
  assert.equal(matchAudio(null, nextVersion.audio), null);
});

test('subtitles: by language, forced and SDH as chosen, text over image', () => {
  assert.equal(matchSubtitle(describeSubtitle({ id: 'e3', language: 'eng', label: 'English', forced: false, imageBased: false }), nextVersion.subtitles), 's7');
  assert.equal(matchSubtitle(describeSubtitle({ id: 'e4', language: 'eng', label: 'English SDH · SRT' }), nextVersion.subtitles), 's8', 'SDH');
  assert.equal(matchSubtitle(describeSubtitle({ id: 'e9', language: 'eng', label: 'English (PGS)', imageBased: true }), nextVersion.subtitles), 'e5', 'an image track for an image choice (it may go in the create)');
  assert.equal(matchSubtitle(describeSubtitle({ id: 'x', language: 'spa', forced: true }), nextVersion.subtitles), 's9');
  assert.equal(matchSubtitle(describeSubtitle({ id: 'x', language: 'jpn' }), nextVersion.subtitles), null);
  assert.equal(describeSubtitle({ label: 'English CC' }).sdh, true);
  assert.equal(languageKey('und'), null);
});

test('"off" keeps forced subtitles in the language of the audio the next title plays', () => {
  assert.equal(matchSubtitle('off', nextVersion.subtitles, { audioLanguage: 'spa' }), 's9');
  assert.equal(matchSubtitle('off', nextVersion.subtitles, { audioLanguage: 'eng' }), 'off');
  assert.equal(matchSubtitle('off', nextVersion.subtitles, {}), 'off');
});

test('"off" keeps a forced track only in the language the viewer reads: never a foreign one', () => {
  assert.equal(matchSubtitle('off', nextVersion.subtitles, { audioLanguage: 'spa', readLanguage: 'spa' }), 's9', 'reads Spanish: its forced track');
  assert.equal(matchSubtitle('off', nextVersion.subtitles, { audioLanguage: 'spa', readLanguage: 'eng' }), 'off', 'reads English: no Spanish forced track');
  assert.deepEqual(carryTracks({ audio: { language: 'spa', channels: 6, codec: 'ac3' }, subtitle: 'off' }, nextVersion, { readLanguage: 'eng' }),
    { audioIndex: 2, subtitleId: 'off' });
});

test('forced subtitles kept out of automatic picks: "off" stays off, a full choice never lands on a forced track, a chosen forced one carries', () => {
  const options = { audioLanguage: 'spa', readLanguage: 'spa', autoForced: false };
  assert.equal(matchSubtitle('off', nextVersion.subtitles, options), 'off', 'no forced Spanish track under Spanish audio');
  assert.equal(matchSubtitle('off', nextVersion.subtitles, { ...options, autoForced: true }), 's9', 'allowed: as before');
  assert.equal(matchSubtitle({ language: 'spa', forced: false, sdh: false, imageBased: false }, nextVersion.subtitles, options), null,
    'Spanish has only a forced track: none (the server decides, and it keeps forced out too)');
  assert.equal(matchSubtitle({ language: 'spa', forced: true, sdh: false, imageBased: false }, nextVersion.subtitles, options), 's9', 'the viewer\'s own forced pick');
  const carry = { audio: describeAudio({ language: 'spa', channels: 2, codec: 'aac' }), subtitle: 'off' };
  assert.equal(carryTracks(carry, nextVersion, { autoForced: false }).subtitleId, 'off');
  assert.equal(carryTracks(carry, nextVersion).subtitleId, 's9');
});

test('carryTracks: the create\'s audioIndex + subtitleId for the next title\'s one version', () => {
  const carry = { audio: { language: 'spa', channels: 6, codec: 'ac3' }, subtitle: describeSubtitle({ language: 'eng', label: 'English', forced: false }) };
  assert.deepEqual(carryTracks(carry, nextVersion), { audioIndex: 2, subtitleId: 's7' });
  assert.deepEqual(carryTracks({ audio: carry.audio, subtitle: 'off' }, nextVersion), { audioIndex: 2, subtitleId: 's9' }, 'Spanish audio, subtitles off: its forced Spanish track');
  assert.deepEqual(carryTracks({ audio: null, subtitle: 'off' }, nextVersion, { playingLanguage: 'eng' }), { audioIndex: null, subtitleId: 'off' });
  assert.deepEqual(carryTracks({ audio: null, subtitle: null }, nextVersion), { audioIndex: null, subtitleId: null }, 'nothing chosen: the profile\'s preferences');
});

test('matchOnSession: after a create without the version, only what differs from the server\'s selection', () => {
  const session = {
    audioTracks: [{ index: 1, language: 'eng', channels: 2, codec: 'aac', selected: true }, { index: 2, language: 'spa', channels: 6, codec: 'ac3', selected: false }],
    subtitleTracks: [{ id: 's7', language: 'eng', label: 'English', forced: false, imageBased: false, selected: false }],
  };
  const carry = { audio: { language: 'spa', channels: 6, codec: 'ac3' }, subtitle: describeSubtitle({ language: 'eng', label: 'English' }) };
  assert.deepEqual(matchOnSession(carry, session), { audioIndex: 2, subtitleId: 's7' });
  const already = { ...session, audioTracks: session.audioTracks.map((t) => ({ ...t, selected: t.index === 2 })), subtitleTracks: [{ ...session.subtitleTracks[0], selected: true }] };
  assert.deepEqual(matchOnSession(carry, already), { audioIndex: null, subtitleId: null });
  assert.deepEqual(matchOnSession({ audio: null, subtitle: 'off' }, already), { audioIndex: null, subtitleId: 'off' }, 'a carried off turns the server\'s pick off');
});

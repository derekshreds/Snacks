// format.js: durations, clocks, remaining time, episode codes, dates, sizes, languages, labels.
import test from 'node:test';
import assert from 'node:assert/strict';
import * as f from '../../renderer/js/core/format.js';

f.setLocale('en-US');

test('durations and runtimes', () => {
  assert.equal(f.formatWait(8.2), '9 s');
  assert.equal(f.formatWait(59), '59 s');
  assert.equal(f.formatWait(75), '2 min');
  assert.equal(f.formatWait(undefined), '1 s');
  assert.equal(f.formatDuration(10020.4), '2h 47m');
  assert.equal(f.formatDuration(2820), '47m');
  assert.equal(f.formatDuration(3600), '1h');
  assert.equal(f.formatDuration(20), '1m');
  assert.equal(f.formatDuration(0), '');
  assert.equal(f.formatDuration(null), '');
  assert.equal(f.formatRuntime(167), '2h 47m');
});

test('player clock', () => {
  assert.equal(f.formatClock(3723), '1:02:03');
  assert.equal(f.formatClock(83.9), '1:23');
  assert.equal(f.formatClock(5), '0:05');
  assert.equal(f.formatClock(-5), '-0:05');
  assert.equal(f.formatClock(NaN), '0:00');
});

test('remaining time and progress', () => {
  assert.equal(f.formatRemaining(812, 3120), '38m left');
  assert.equal(f.formatRemaining(0, 4500), '1h 15m left');
  assert.equal(f.formatRemaining(3100, 3120), 'Less than a minute left');
  assert.equal(f.formatRemaining(3200, 3120), '');
  assert.equal(f.progressFraction(30, 120), 0.25);
  assert.equal(f.progressFraction(500, 120), 1);
  assert.equal(f.progressFraction(null, 120), 0);
});

test('episode codes and season labels', () => {
  assert.equal(f.episodeCode(2, 4), 'S2 · E4');
  assert.equal(f.episodeCode(0, 3), 'Special · E3');
  assert.equal(f.episodeCode(null, 7), 'E7');
  assert.equal(f.episodeCode(1, 3, { separator: ':' }), 'S1:E3');
  assert.equal(f.seasonLabel(0), 'Specials');
  assert.equal(f.seasonLabel(3), 'Season 3');
});

test('relative and absolute dates', () => {
  const now = new Date(2026, 9, 27, 21, 0);
  assert.equal(f.relativeDate(new Date(2026, 9, 27, 8, 0), now), 'Today');
  assert.equal(f.relativeDate(new Date(2026, 9, 26, 23, 0), now), 'Yesterday');
  assert.equal(f.relativeDate(new Date(2026, 9, 28, 1, 0), now), 'Tomorrow');
  assert.equal(f.relativeDate(new Date(2026, 9, 24), now), '3 days ago');
  assert.equal(f.relativeDate(new Date(2026, 2, 4), now), 'Mar 4');
  assert.equal(f.relativeDate(new Date(2023, 2, 4), now), 'Mar 4, 2023');
  assert.equal(f.relativeDate('not a date', now), '');
  assert.match(f.endsAt(30 * 60, new Date(2026, 9, 27, 23, 12)), /^Ends at 11:42\sPM$/);
});

test('numbers, sizes, bitrates, channels, ratings', () => {
  assert.equal(f.formatCount(1, 'episode'), '1 episode');
  assert.equal(f.formatCount(1234, 'title'), '1,234 titles');
  assert.equal(f.formatCount(2, 'match', 'matches'), '2 matches');
  assert.equal(f.formatBytes(23_400_000_000), '23.4 GB');
  assert.equal(f.formatBytes(512), '512 B');
  assert.equal(f.formatBitrate(18_600_000), '19 Mbps');
  assert.equal(f.formatBitrate(4_500_000), '4.5 Mbps');
  assert.equal(f.formatBitrate(320_000), '320 kbps');
  assert.equal(f.channelLayout(6), '5.1');
  assert.equal(f.channelLayout(2), 'Stereo');
  assert.equal(f.formatRating(8.23), '8.2');
});

test('languages from ISO 639-2', () => {
  assert.equal(f.languageName('eng'), 'English');
  assert.equal(f.languageName('ger'), 'German');
  assert.equal(f.languageName('jpn'), 'Japanese');
  assert.equal(f.languageName('und'), 'Unknown');
  assert.equal(f.languageName(null), 'Unknown');
});

test('badges, meta, initials, titles and subtitles', () => {
  assert.deepEqual(f.sortBadges(['Atmos', '5.1', 'HDR10', '4K', 'Atmos', 'Weird']), ['4K', 'HDR10', 'Atmos', '5.1', 'Weird']);
  assert.equal(f.joinMeta([2024, null, 'PG-13', '', '2h 47m']), '2024 · PG-13 · 2h 47m');
  assert.equal(f.initials('Derek Morris'), 'DM');
  assert.equal(f.initials('anna'), 'A');
  assert.equal(f.initials(''), '?');
  const episode = { type: 'episode', title: 'Pilot', index: 4, parentIndex: 2, grandparent: { title: 'Severance' } };
  assert.equal(f.itemTitle(episode), 'Severance');
  assert.equal(f.itemSubtitle(episode), 'S2 · E4 · Pilot');
  assert.equal(f.itemSubtitle({ type: 'album', parent: { title: 'Daft Punk' }, year: 2013 }), 'Daft Punk · 2013');
  assert.equal(f.itemSubtitle({ type: 'movie', year: 2024 }), '2024');
  assert.equal(f.formatList(['a', 'b', 'c']), 'a, b, and c');
  // One formatter per type (and per locale), the words unchanged.
  assert.equal(f.formatList(['a', 'b', 'c']), 'a, b, and c');
  assert.equal(f.formatList(['a', 'b'], 'disjunction'), 'a or b');
  assert.equal(f.formatList(['a', 'b'], 'unit'), 'a, b');
  assert.equal(f.formatList(['a', null, '']), 'a');
  assert.equal(f.formatList([]), '');
});

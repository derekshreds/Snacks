// views/detail-model.js: play buttons, NextUp labels, season choice, versions, technical details.
import test from 'node:test';
import assert from 'node:assert/strict';
import { setLocale } from '../../renderer/js/core/format.js';
import * as m from '../../renderer/js/views/detail-model.js';

setLocale('en-US');

const movie = { id: 1, type: 'movie', durationSeconds: 10020, runtimeMinutes: 167 };

test('leaf play model: Play / Resume with progress and time left', () => {
  assert.deepEqual(m.leafPlayModel(movie, null), { resumable: false, label: 'Play', fraction: 0, remaining: '', positionSeconds: 0 });
  const resume = m.leafPlayModel(movie, { positionSeconds: 812, completed: false });
  assert.equal(resume.label, 'Resume');
  assert.equal(resume.resumable, true);
  assert.ok(Math.abs(resume.fraction - 812 / 10020) < 1e-9);
  assert.equal(resume.remaining, '2h 33m left');
  assert.equal(m.leafPlayModel(movie, { positionSeconds: 812, completed: true }).label, 'Play');
  assert.equal(m.leafPlayModel(movie, { positionSeconds: 0 }).label, 'Play');
  // Falls back to runtimeMinutes when there is no duration.
  assert.equal(m.leafPlayModel({ runtimeMinutes: 60 }, { positionSeconds: 1800 }).remaining, '30m left');
});

test('show play model from NextUp', () => {
  const next = { id: 9, type: 'episode', parentIndex: 1, index: 4, durationSeconds: 3744 };
  const resume = m.showPlayModel(next, { positionSeconds: 1498 }, {});
  assert.equal(resume.label, 'Resume S1 · E4');
  assert.equal(resume.itemId, 9);
  assert.equal(resume.needsFirstEpisode, false);
  assert.equal(m.showPlayModel(next, { positionSeconds: 0 }, {}).label, 'Play S1 · E4');
  assert.equal(m.showPlayModel({ ...next, parentIndex: 0, index: 2 }, null, {}).label, 'Play Special · E2');
  const caughtUp = m.showPlayModel(null, null, { leafCount: 20, watchedLeafCount: 20 });
  assert.equal(caughtUp.label, 'Watch again');
  assert.equal(caughtUp.needsFirstEpisode, true);
  assert.equal(m.showPlayModel(null, null, { leafCount: 20, watchedLeafCount: 3 }).label, 'Play');
});

test('default season: requested, NextUp, first regular, specials last', () => {
  const seasons = [{ index: 0 }, { index: 1 }, { index: 2 }];
  assert.equal(m.defaultSeasonIndex(seasons, { requested: '2' }), 2);
  assert.equal(m.defaultSeasonIndex(seasons, { requested: '7', nextEpisode: { parentIndex: 2 } }), 2);
  assert.equal(m.defaultSeasonIndex(seasons, { requested: '0' }), 0);
  assert.equal(m.defaultSeasonIndex(seasons, {}), 1);
  assert.equal(m.defaultSeasonIndex([{ index: 0 }], {}), 0);
  assert.equal(m.defaultSeasonIndex([], {}), null);
  assert.deepEqual(m.orderSeasons(seasons).map((season) => season.index), [1, 2, 0]);
});

test('episode links open the show page on the right season', () => {
  assert.equal(m.episodeHref({ id: 3206, type: 'episode', parentIndex: 1, grandparent: { id: 3201 } }), '#/show/3201?season=1&episode=3206');
  assert.equal(m.episodeHref({ id: 5, show: { id: 7 }, season: { index: 0 } }), '#/show/7?season=0&episode=5');
  assert.equal(m.episodeHref({ id: 5 }), null);
});

test('date-only release dates are calendar days (no off-by-one west of UTC)', () => {
  const day = m.localDay('2024-03-01');
  assert.equal(day.getFullYear(), 2024);
  assert.equal(day.getMonth(), 2);
  assert.equal(day.getDate(), 1);
  assert.equal(m.localDay('nope'), null);
});

test('an unknown release date (null) is no date, not the 1970 epoch', () => {
  assert.equal(m.localDay(null), null);
  assert.equal(m.localDay(undefined), null);
  assert.equal(m.localDay(''), null);
  assert.equal(m.localDay(new Date(2024, 0, 2)).getDate(), 2);
});

test('versions: default, labels, unplayable reasons', () => {
  const versions = [
    { id: 3, label: '4K DV', playable: false, unplayableReason: 'dolby_vision_p5_unsupported', sizeBytes: 5e10, bitrate: 4e7 },
    { id: 4, label: "Director's Cut · 4K HDR10", edition: "Director's Cut", playable: true },
  ];
  assert.equal(m.defaultVersionId(versions), 4);
  assert.equal(m.defaultVersionId([{ id: 9, playable: false }]), 9);
  assert.equal(m.defaultVersionId([]), null);
  const options = m.versionOptions(versions);
  assert.deepEqual(options.map((option) => [option.id, option.playable]), [[3, false], [4, true]]);
  assert.equal(options[0].hint, '50.0 GB · 40 Mbps');
  assert.match(m.unplayableMessage('dolby_vision_p5_unsupported'), /Dolby Vision Profile 5/);
  assert.match(m.unplayableMessage('hdr_tonemap_unavailable'), /tone/);
  assert.match(m.unplayableMessage('transcode_unavailable'), /encoder/);
  assert.match(m.unplayableMessage('no_video'), /no playable video/);
  assert.match(m.unplayableMessage('other'), /can't play/);
});

test('technical details', () => {
  const sections = m.techSections({
    container: 'matroska', durationSeconds: 10020, sizeBytes: 47115219855, bitrate: 37616942,
    video: { codec: 'hevc', profile: 'Main 10', width: 3840, height: 1600, bitDepth: 10, frameRate: 23.976, hdr: 'hdr10' },
    audio: [
      { codec: 'eac3', channels: 6, language: 'eng', title: 'English · EAC3 5.1', default: true },
      { codec: 'aac', channels: 2, language: 'eng', title: "Director's commentary", default: false },
    ],
    subtitles: [{ codec: 'hdmv_pgs_subtitle', language: 'eng', title: 'English (PGS)', forced: true }],
  });
  assert.deepEqual(sections.map((section) => section.title), ['Video', 'Audio (2)', 'Subtitles', 'File']);
  assert.equal(sections[0].lines[0], '3840 × 1600 (4K) · HEVC Main 10 · 10-bit · HDR10 · 23.976 fps');
  assert.equal(sections[1].lines[0], 'English · Dolby Digital Plus 5.1 · Default');
  assert.equal(sections[1].lines[1], "English · AAC Stereo · Director's commentary");
  assert.equal(sections[2].lines[0], 'English · PGS · Forced');
  assert.equal(sections[3].lines[0], 'MKV · 2h 47m · 47.1 GB · 38 Mbps');
  assert.deepEqual(m.techSections(null), []);
  assert.equal(m.resolutionName(1280, 720), '720p');
  assert.equal(m.resolutionName(1920, 800), '1080p');
});

test('credits, trailers, cast', () => {
  const { directors, writers } = m.creditGroups([
    { personId: 1, name: 'Denis', job: 'Director' },
    { personId: 2, name: 'Jon', job: 'Screenplay' },
    { personId: 2, name: 'Jon', job: 'Writer' },
    { personId: 3, name: 'Hans', job: 'Composer' },
  ]);
  assert.deepEqual(directors.map((person) => person.name), ['Denis']);
  assert.deepEqual(writers.map((person) => person.name), ['Jon']);
  const show = m.creditGroups([
    { personId: 5, name: 'Dan', job: 'Creator' },
    { personId: 5, name: 'Dan', job: 'Writer' },
    { personId: 6, name: 'Mark', job: 'Writer' },
    { personId: 7, job: 'Director' },
  ]);
  assert.deepEqual(show.creators.map((person) => person.name), ['Dan']);
  assert.deepEqual(show.writers.map((person) => person.name), ['Mark'], 'a creator is not repeated as a writer');
  assert.deepEqual(show.directors, [], 'nameless crew entries are skipped');
  assert.equal(m.trailerKey([{ site: 'Vimeo', key: 'x' }, { site: 'YouTube', key: 'U2Qp5pL3ovA' }]), 'U2Qp5pL3ovA');
  assert.equal(m.trailerKey([{ site: 'YouTube', key: 'bad key!' }]), null);
  const people = m.castPeople([
    { personId: 1, name: 'A', character: 'X', profile: null },
    { personId: 1, name: 'A', character: 'Y', profile: null },
    { personId: null, name: 'B', character: 'Z' },
    { name: '' },
  ]);
  assert.deepEqual(people.map((person) => [person.id, person.characters.join('/')]), [[1, 'X/Y'], ['name:B', 'Z']]);
});

// ---- The header's decision information, picture requests, cast & crew, the person page ----

const ART = (hash) => `/api/media/v1/artwork/${hash}`;

test('title size buckets for a title set in type (≤ 14 / ≤ 24 / longer)', () => {
  assert.equal(m.titleSize('Severance'), 'xl');
  assert.equal(m.titleSize('Fourteen chars'), 'xl');
  assert.equal(m.titleSize('The Grand Budapest Hotel'), 'l');
  assert.equal(m.titleSize('Everything Everywhere All at Once'), 'm');
  assert.equal(m.titleSize(''), 'xl');
});

test('header picture: textless first, then backdrops[0], then backdrop; the show stands in for an episode', () => {
  const textless = { artwork: { backdrop: ART('b'), backdropTextless: ART('t'), backdrops: [{ url: ART('t'), width: 3414, height: 1920 }], sizes: { backdrop: { width: 3840, height: 2160 } } } };
  assert.deepEqual(m.headerBackdrop(textless), { path: ART('t'), width: 3414, height: 1920 });
  const listed = { artwork: { backdrop: ART('b'), backdrops: [{ url: ART('x'), width: 1920, height: 800 }] } };
  assert.deepEqual(m.headerBackdrop(listed), { path: ART('x'), width: 1920, height: 800 });
  const plain = { artwork: { backdrop: ART('b'), sizes: { backdrop: { width: 1280, height: 720 } } } };
  assert.deepEqual(m.headerBackdrop(plain), { path: ART('b'), width: 1280, height: 720 });
  const older = { artwork: { backdrop: ART('b') } };
  assert.deepEqual(m.headerBackdrop(older), { path: ART('b'), width: null, height: null });
  const episode = { type: 'episode', artwork: { thumb: ART('s') }, grandparent: { artwork: { backdrop: ART('g') } } };
  assert.equal(m.headerBackdrop(episode).path, ART('g'));
  assert.equal(m.headerBackdrop({ artwork: {} }), null);
});

test('picture request: box × DPR snapped up, ≤ 3840, never above what the original holds', () => {
  // 1.02 × 1920 × 2 = 3917 → 3840 (the Home stage asks the same, so the decoded picture is reused).
  assert.deepEqual(m.pictureRequest(ART('a'), { boxW: 1.02 * 1920, dpr: 2, fileW: 3840 }), { url: `${ART('a')}?w=3840`, width: 3840 });
  // A 3414 px original: w=3840 is the smallest width that holds it; the server sends 3414.
  assert.deepEqual(m.pictureRequest(ART('a'), { boxW: 3916, dpr: 1, fileW: 3414 }), { url: `${ART('a')}?w=3840`, width: 3414 });
  // A 1280 px original on a 4K window: ask 1280, not 3840.
  assert.deepEqual(m.pictureRequest(ART('a'), { boxW: 1958, dpr: 2, fileW: 1280 }), { url: `${ART('a')}?w=1280`, width: 1280 });
  // 2560 × 1.5 → 3917 → 3840; unknown original size: no cap, width unknown.
  assert.deepEqual(m.pictureRequest(ART('a'), { boxW: 2611, dpr: 1.5 }), { url: `${ART('a')}?w=3840`, width: null });
  assert.deepEqual(m.pictureRequest(ART('a'), { boxW: 1306, dpr: 1 }), { url: `${ART('a')}?w=1920`, width: null });
  assert.equal(m.pictureRequest('https://elsewhere.example/x.jpg', { boxW: 100 }), null);
});

test('show years: an ended show takes its last season year when /items/{id} has no endYear', () => {
  const ended = { type: 'show', year: 2017, status: 'Ended', seasons: [{ index: 1, year: 2017 }, { index: 3, year: 2020 }, { index: 0, year: null }] };
  assert.equal(m.withShowYears(ended).endYear, 2020);
  assert.equal(m.withShowYears({ ...ended, status: 'Canceled' }).endYear, 2020);
  const running = { ...ended, status: 'Returning Series' };
  assert.equal(m.withShowYears(running), running);
  const known = { ...ended, endYear: 2019 };
  assert.equal(m.withShowYears(known), known);
  assert.equal(m.withShowYears({ type: 'movie', status: 'Ended' }).endYear, undefined);
});

test('home evidence: catalog facts always, a show\'s time left only while the progress matches', () => {
  const item = { id: 23, type: 'show', title: 'Synthetic Show', communityRating: 8.4 };
  const card = { id: 23, ratings: [{ source: 'tmdb', value: 8.4, scale: 10 }], seasonCount: 2, endYear: null, remainingSeconds: 4200, userState: { watchedLeafCount: 1, positionSeconds: 0 } };
  const merged = m.withHomeEvidence(item, card, { watchedLeafCount: 1, positionSeconds: 0 });
  assert.equal(merged.seasonCount, 2);
  assert.equal(merged.remainingSeconds, 4200);
  assert.deepEqual(merged.ratings, card.ratings);
  assert.equal('endYear' in merged, false); // null evidence is not copied
  // Watched another episode since /home was read: the time left is stale, the catalog facts are not.
  const stale = m.withHomeEvidence(item, card, { watchedLeafCount: 2, positionSeconds: 0 });
  assert.equal('remainingSeconds' in stale, false);
  assert.equal(stale.seasonCount, 2);
  assert.equal(m.withHomeEvidence(item, { ...card, id: 99 }, {}), item);
  assert.equal(m.withHomeEvidence(item, null, {}), item);
  // The detail's own values win.
  assert.equal(m.withHomeEvidence({ ...item, seasonCount: 3 }, card, {}).seasonCount, 3);
});

test('status line: time left and ends at, the next episode, new episodes; never "On your list"', () => {
  const now = new Date(2026, 9, 31, 20, 0, 0);
  const movie = { id: 1, type: 'movie', durationSeconds: 7200 };
  assert.deepEqual(m.statusLine(movie, { state: { positionSeconds: 2880, completed: false }, now }), { kind: 'continue', text: '1h 12m left · ends 9:12 PM' });
  assert.equal(m.statusLine(movie, { state: { positionSeconds: 0, inMyList: true }, now }), null);
  const show = { id: 2, type: 'show' };
  const next = { id: 3, type: 'episode', parentIndex: 2, index: 4, title: 'Synthetic Episode', durationSeconds: 3000 };
  assert.deepEqual(m.statusLine(show, { state: { watchedLeafCount: 3, leafCount: 8 }, next, nextState: { positionSeconds: 960 }, now }),
    { kind: 'continue', text: 'S2 E4 · 34 min left · ends 8:34 PM' });
  assert.deepEqual(m.statusLine(show, { state: { watchedLeafCount: 3, leafCount: 8 }, next, nextState: { positionSeconds: 0 }, now }),
    { kind: 'nextEpisode', text: 'Next episode · S2 E4 · Synthetic Episode' });
  assert.deepEqual(m.statusLine(show, { state: { watchedLeafCount: 3, leafCount: 9, newLeafCount: 2 }, next, nextState: null, now }),
    { kind: 'newEpisode', text: '2 new episodes' });
  // Not started, nothing new: no filler.
  assert.equal(m.statusLine(show, { state: { watchedLeafCount: 0, leafCount: 8, inMyList: true }, next, nextState: null, now }), null);
});

test('people line and cast & crew: the Home panel\'s wording; directors and creators join the circles once', () => {
  const item = {
    cast: [{ personId: 1, name: 'Ada Example', character: 'Lead' }, { personId: 2, name: 'Ben Example', character: 'Friend' },
      { personId: 3, name: 'Cy Example' }, { personId: 4, name: 'Dee Example' }],
    crew: [{ personId: 9, name: 'Eve Example', job: 'Director' }, { personId: 2, name: 'Ben Example', job: 'Creator' }],
  };
  assert.equal(m.peopleLine(item), 'Dir. Eve Example · With Ada Example, Ben Example, and Cy Example');
  assert.equal(m.peopleLine({ crew: [{ name: 'Fay Example', job: 'Creator' }] }), 'Created by Fay Example');
  assert.equal(m.peopleLine({}), '');
  const circles = m.castAndCrew(item.cast, item.crew);
  assert.deepEqual(circles.map((person) => [person.name, person.characters.join(' / ')]), [
    ['Ada Example', 'Lead'], ['Ben Example', 'Friend / Creator'], ['Cy Example', ''], ['Dee Example', ''], ['Eve Example', 'Director'],
  ]);
});

test('person page: known for by rating, filmography only when it adds titles, a plain summary', () => {
  const titles = Array.from({ length: 10 }, (_, k) => ({ id: k + 1, type: k % 3 ? 'movie' : 'show', title: `Synthetic ${k + 1}`, year: 2010 + k, communityRating: k === 4 ? 9.1 : 6 + k / 10 }));
  const sections = m.personSections(titles, { known: 4 });
  assert.deepEqual(sections.knownFor.map((item) => item.id), [5, 10, 9, 8]);
  assert.deepEqual(sections.filmography.map((group) => group.year), [2019, 2018, 2017, 2016, 2015, 2014, 2013, 2012, 2011, 2010]);
  assert.equal(sections.summary, '6 movies · 4 TV shows in your library');
  const one = m.personSections([{ id: 7, type: 'show', title: 'Synthetic Show', year: 2022 }]);
  assert.equal(one.knownFor.length, 1);
  assert.deepEqual(one.filmography, []);
  assert.equal(one.summary, '1 TV show in your library');
  assert.equal(m.personSections([]).summary, 'Nothing in your library yet');
  assert.equal(m.personRowKind({ type: 'episode' }), 'TV show');
  assert.equal(m.personRowKind({ type: 'movie' }), 'Movie');
});

test('Resume: a position past the default version\'s duration (a longer cut was played) is still resumed, its bar full, no time left', () => {
  const movie = { id: 9, type: 'movie', durationSeconds: 6480 };
  const model = m.leafPlayModel(movie, { positionSeconds: 6730, completed: false });
  assert.equal(model.label, 'Resume');
  assert.equal(model.resumable, true);
  assert.equal(model.positionSeconds, 6730);
  assert.equal(model.fraction, 1);
  assert.equal(model.remaining, '');
  assert.equal(m.leafPlayModel(movie, { positionSeconds: 6730, completed: true }).label, 'Play', 'completed: the server said so');
});

test('Resume: with the server\'s played-version duration (`userState.durationSeconds`) the bar and the time left are that version\'s', () => {
  const movie = { id: 9, type: 'movie', durationSeconds: 6480 };
  const model = m.leafPlayModel(movie, { positionSeconds: 6730, completed: false, durationSeconds: 7930 });
  assert.equal(model.label, 'Resume');
  assert.equal(model.fraction, 6730 / 7930);
  assert.equal(model.remaining, '20m left');
});

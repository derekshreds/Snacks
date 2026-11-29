// views/home-reasons.js: facts and overflow drop order, length / "about … left", ends-at with a fixed clock and
// locale, every reason rule, the OKLCH accent clamp.
import test from 'node:test';
import assert from 'node:assert/strict';
import { setLocale } from '../../renderer/js/core/format.js';
import {
  factsParts, fitFacts, reasonFor, lengthOf, remainingText, endsText, titleColors, hexToOklch, oklchToHex, titleHue, clipReason, lightnessDelta,
  hueColors, WARM_LIGHT, reasonHolds, chapterTicks, stageTimeline, playedSeconds, remainingSeconds,
} from '../../renderer/js/views/home-reasons.js';

setLocale('en-US');
const NOW = new Date(2026, 9, 30, 21, 0, 0); // Fri Oct 30 2026, 9:00 PM local
const texts = (parts) => parts.map((part) => part.text);

const movie = (extra = {}) => ({
  id: 1, type: 'movie', title: 'Arrival', year: 2016, runtimeMinutes: 116, durationSeconds: 6960, contentRating: 'PG-13',
  genres: ['Science Fiction', 'Drama', 'Mystery'], communityRating: 7.9, badges: ['HDR10', '4K', '5.1'],
  userState: { positionSeconds: 0, completed: false, inMyList: false }, ...extra,
});

test('facts: genres (≤ 2) · year · length · ends · rating · ★ · ≤ 2 badges, in that order', () => {
  assert.deepEqual(texts(factsParts(movie(), { now: NOW })), ['Science Fiction', 'Drama', '2016', '1h 56m', 'ends 10:56 PM', 'PG-13', '★ 7.9', '4K', 'HDR10']);
});

test('facts: an in-progress movie shows its full length without "ends" (the reason line has it)', () => {
  const item = movie({ userState: { positionSeconds: 2640, completed: false } });
  const parts = texts(factsParts(item, { now: NOW }));
  assert.ok(parts.includes('1h 56m'));
  assert.ok(!parts.some((text) => text.startsWith('ends')));
});

test('facts: missing parts are omitted, never N/A; compound TV genres are shortened', () => {
  const bare = { id: 2, type: 'movie', title: 'Charlie Direct', year: 2024, durationSeconds: 5520, userState: {} };
  assert.deepEqual(texts(factsParts(bare, { now: NOW })), ['2024', '1h 32m', 'ends 10:32 PM']);
  const show = { id: 3, type: 'show', title: 'Severance', year: 2022, genres: ['Drama', 'Sci-Fi & Fantasy'], userState: { leafCount: 3, watchedLeafCount: 0 } };
  assert.deepEqual(texts(factsParts(show, { now: NOW })), ['Drama', 'Sci-Fi', '2022', '3 episodes']);
});

test('facts: albums read artist · year · tracks · length', () => {
  const album = { id: 9, type: 'album', title: 'Blue Hours', year: 2019, parent: { title: 'The Nightingales' }, userState: { leafCount: 12 } };
  assert.deepEqual(texts(factsParts(album, { evidence: { totalDurationSeconds: 2880 }, now: NOW })), ['The Nightingales', '2019', '12 tracks', '48m']);
});

test('overflow drops: second genre → second badge → first badge → ★ → rating → first genre; never length or ends', () => {
  const parts = factsParts(movie(), { now: NOW });
  const widthOf = (list) => list.reduce((sum, part) => sum + part.text.length * 10 + 20, 0);
  const full = widthOf(parts);
  assert.equal(fitFacts(parts, full, widthOf).length, parts.length);
  const order = [];
  let budget = full;
  let prev = parts;
  while (budget > 0) {
    budget -= 30;
    const fit = fitFacts(parts, budget, widthOf);
    const dropped = prev.filter((part) => !fit.includes(part));
    for (const part of dropped) order.push(part.text);
    prev = fit;
    if (fit.every((part) => part.kind === 'year' || part.kind === 'length' || part.kind === 'ends')) break;
  }
  assert.deepEqual(order, ['Drama', 'HDR10', '4K', '★ 7.9', 'PG-13', 'Science Fiction']);
  const tiny = fitFacts(parts, 1, widthOf);
  assert.deepEqual(texts(tiny), ['2016', '1h 56m', 'ends 10:56 PM'], 'length and ends always stay');
});

test('length: shows not started, part watched ("about" is mandatory), seasons with evidence', () => {
  const show = (state) => ({ type: 'show', runtimeMinutes: 50, userState: state });
  assert.equal(lengthOf(show({ leafCount: 8, watchedLeafCount: 0 })), '8 episodes');
  assert.equal(lengthOf(show({ leafCount: 8, watchedLeafCount: 2 })), 'about 5h left');
  assert.equal(lengthOf(show({ leafCount: 30 }), { evidence: { seasons: [{ index: 0 }, { index: 1 }, { index: 2 }, { index: 3 }] } }), '3 seasons');
  assert.equal(lengthOf({ type: 'episode', durationSeconds: 1800 }), '30m');
});

test('ends-at uses the clock and the locale (12 h en-US; 24 h en-GB)', () => {
  assert.equal(endsText(42 * 60, NOW), 'ends 9:42 PM');
  setLocale('en-GB');
  assert.equal(endsText(42 * 60, NOW), 'ends 21:42');
  setLocale('en-US');
  assert.equal(remainingText(34 * 60), '34 min left');
  assert.equal(remainingText(72 * 60), '1h 12m left');
  assert.equal(remainingText(30), 'Less than a minute left');
});

test('reason a: an in-progress movie (any row) and a Continue movie', () => {
  const item = movie({ userState: { positionSeconds: 6960 - 72 * 60, completed: false } });
  assert.deepEqual(reasonFor(item, { row: { id: 'continue', kind: 'continue' }, now: NOW }), { kind: 'continue', text: '1h 12m left · ends 10:12 PM' });
  assert.equal(reasonFor(item, { row: { id: 'genre:Drama', kind: 'posters' }, now: NOW }).kind, 'continue');
});

test('reason b: a Continue episode, and the NextUp episode at position 0', () => {
  const episode = { type: 'episode', parentIndex: 2, index: 4, durationSeconds: 3000, userState: { positionSeconds: 3000 - 34 * 60 } };
  assert.equal(reasonFor(episode, { row: { kind: 'continue' }, now: NOW }).text, 'S2 E4 · 34 min left · ends 9:34 PM');
  const next = { type: 'episode', parentIndex: 2, index: 5, durationSeconds: 3000, userState: { positionSeconds: 0 } };
  assert.equal(reasonFor(next, { row: { kind: 'continue' }, now: NOW }).text, 'Next episode · S2 E5');
});

test('reason from the server: the server text replaces rules c–g, truncated at 60 with an ellipsis; a–b still win on Continue', () => {
  const long = 'Quiet science fiction about grief, if Arrival stayed with you long after';
  const item = movie({ reason: { kind: 'similar', text: long }, userState: { inMyList: true } });
  const reason = reasonFor(item, { now: NOW });
  assert.equal(reason.kind, 'similar');
  assert.equal(reason.text.length, 60);
  assert.ok(reason.text.endsWith('…'));
  assert.equal(clipReason('Because you watched Arrival'), 'Because you watched Arrival');
  const resumed = movie({ reason: { text: 'Because you watched Dune' }, userState: { positionSeconds: 60 } });
  assert.equal(reasonFor(resumed, { row: { kind: 'continue' }, now: NOW }).kind, 'continue');
});

test('reason c/d: new episodes, then episodes left', () => {
  const show = (state) => ({ type: 'show', userState: state });
  assert.equal(reasonFor(show({ newLeafCount: 2 }), { now: NOW }).text, '2 new episodes');
  assert.equal(reasonFor(show({ newLeafCount: 1 }), { now: NOW }).text, 'New episode');
  assert.equal(reasonFor(show({ leafCount: 9, watchedLeafCount: 3 }), { now: NOW }).text, '6 episodes left');
});

test('reason e: recently added (recent-* rows only, ≤ 14 days)', () => {
  const at = (days) => new Date(NOW.getTime() - days * 86_400_000).toISOString();
  const row = { id: 'recent-movies', kind: 'posters' };
  assert.equal(reasonFor(movie({ addedAt: at(0) }), { row, now: NOW }).text, 'Added today');
  assert.equal(reasonFor(movie({ addedAt: at(1) }), { row, now: NOW }).text, 'Added yesterday');
  assert.equal(reasonFor(movie({ addedAt: at(3) }), { row, now: NOW }).text, 'Added Tuesday');
  assert.equal(reasonFor(movie({ addedAt: at(12) }), { row, now: NOW }).text, 'Added Oct 18');
  assert.equal(reasonFor(movie({ addedAt: at(20) }), { row, now: NOW }), null);
  assert.equal(reasonFor(movie({ addedAt: at(0) }), { row: { id: 'genre:Drama' }, now: NOW }), null, 'not a recent row');
});

test('reason f/g: on your list, watched; nothing matched → null (no filler)', () => {
  assert.equal(reasonFor(movie({ userState: { inMyList: true } }), { now: NOW }).text, 'On your list');
  const watched = (days) => movie({ userState: { completed: true, lastPlayedAt: new Date(NOW.getTime() - days * 86_400_000).toISOString() } });
  assert.equal(reasonFor(watched(9), { now: NOW }).text, 'Watched last week');
  assert.equal(reasonFor(watched(2), { now: NOW }).text, 'Watched Wednesday');
  assert.equal(reasonFor(watched(220), { now: NOW }).text, 'Watched in March');
  assert.equal(reasonFor(movie(), { row: { id: 'genre:Drama', kind: 'posters' }, now: NOW }), null);
  assert.equal(reasonFor(movie(), { row: { id: 'spotlight', kind: 'spotlight' }, now: NOW }), null);
});

test('title colours: accent clamped to OKLCH L 0.62–0.78, C 0.06–0.17; fallbacks', () => {
  for (const accent of ['#ea1515', '#111111', '#ffffff', '#afb6c0', '#f4a630']) {
    const { accent: out } = titleColors({ background: '#151413', accent });
    const lch = hexToOklch(out);
    assert.ok(lch.l >= 0.615 && lch.l <= 0.785, `${accent} → L ${lch.l}`);
    assert.ok(lch.c <= 0.172, `${accent} → C ${lch.c}`);
  }
  const vivid = hexToOklch(titleColors({ background: '#151413', accent: '#ea1515' }).accent);
  assert.ok(vivid.c >= 0.059);
  assert.equal(titleColors(null).brand, true);
  assert.equal(titleColors({ background: '#435a7c', accent: null }).field, '#435a7c');
  assert.ok(titleColors({ background: '#030104', accent: '#f4a630' }).light > titleColors({ background: '#3a5d67', accent: '#81afc2' }).light, 'darker field, stronger light');
  assert.equal(oklchToHex(hexToOklch('#8f7bff')), '#8f7bff', 'round trip');
  assert.ok(lightnessDelta('#000000', '#ffffff') > 0.9);
});

test('title colours are worked out once per colours object, with the same result as a fresh one', () => {
  const colors = { background: '#151413', accent: '#ea1515' };
  const first = titleColors(colors);
  assert.equal(titleColors(colors), first, 'the same object for the same card\'s colours (Home asks on every key)');
  assert.deepEqual(titleColors({ ...colors }), first, 'an equal copy gives equal colours');
  assert.notEqual(titleColors({ background: '#435a7c', accent: null }).field, first.field);
  assert.equal(titleColors(undefined).brand, true);
});

test('typographic tile hue is stable per title', () => {
  assert.equal(titleHue('Charlie Direct'), titleHue('Charlie Direct'));
  assert.notEqual(titleHue('Charlie Direct'), titleHue('Delta Lead'));
  assert.ok(titleHue('x') >= 0 && titleHue('x') < 360);
});

test('the footlight never vanishes: neutral art gets a warm-white light, every light clears its field by ΔL 0.45', () => {
  // Arrival-like grey palette: a desaturated accent over a grey field would disappear whatever its alpha.
  const grey = titleColors({ background: '#2b2d30', accent: '#8d9399' });
  assert.equal(grey.glow, oklchToHex(hexToOklch(WARM_LIGHT)), 'warm white on near-grey art');
  assert.ok(grey.light >= 0.5);
  for (const colors of [{ background: '#2b2d30', accent: '#8d9399' }, { background: '#151413', accent: '#ea1515' },
    { background: '#435a7c', accent: null }, { background: '#3a5d67', accent: '#81afc2' }]) {
    const out = titleColors(colors);
    const glow = hexToOklch(out.glow);
    assert.ok(glow.l - hexToOklch(out.field).l >= 0.449, `${colors.accent}: glow L ${glow.l} vs field`);
    assert.ok(out.light >= 0.45 && out.light <= 0.6);
  }
  // A saturated accent stays the light's own colour (C ≥ 0.1).
  assert.ok(hexToOklch(titleColors({ background: '#151413', accent: '#ea1515' }).glow).c >= 0.099);
});

test('titles with no artwork colours light the stage in their own tile hue, not the brand field', () => {
  const hue = titleHue('Oscar Audio Only');
  const out = hueColors(hue);
  assert.equal(out.brand, false);
  assert.ok(Math.abs(hexToOklch(out.accent).h - hue) < 2 || Math.abs(hexToOklch(out.accent).h - hue) > 358);
  assert.ok(hexToOklch(out.field).l < 0.3, 'a deep field: white text stays ≥ 7:1');
  assert.deepEqual(hueColors(hue), out, 'stable per title');
});

// ---- The server's own facts and reasons ----

const show = (extra = {}) => ({
  id: 45, type: 'show', title: 'The Last of Us', year: 2023, runtimeMinutes: 60, genres: ['Drama'], contentRating: 'TV-MA',
  userState: { leafCount: 9, watchedLeafCount: 0, newLeafCount: 0 }, ...extra,
});

test('length: a started show reads the server\'s exact time left (no "about"); null → its seasons', () => {
  const started = show({ remainingSeconds: 1906, userState: { leafCount: 2, watchedLeafCount: 1 } });
  assert.equal(lengthOf(started), '32 min left');
  assert.equal(lengthOf(show({ remainingSeconds: 17_400, userState: { leafCount: 9, watchedLeafCount: 3 } })), '4h 50m left');
  assert.equal(lengthOf(show({ remainingSeconds: null, seasonCount: 3 })), '3 seasons', 'not started: the server sends null');
  assert.equal(lengthOf(show({ remainingSeconds: null, seasonCount: 1 })), '9 episodes', 'one season: its episodes');
  assert.equal(lengthOf(show({ remainingSeconds: 1906, seasonCount: 2, userState: { leafCount: 2, watchedLeafCount: 2 } })), '2 seasons', 'finished locally: no time left');
  assert.equal(lengthOf(show({ userState: { leafCount: 10, watchedLeafCount: 4 } })), 'about 6h left', 'an older server (no remainingSeconds): "about" stays');
});

test('facts: show years from endYear / status; ★ from ratings[] (TMDB) before communityRating', () => {
  const ended = show({ year: 2016, endYear: 2022, status: 'Ended', seasonCount: 4, ratings: [{ source: 'tmdb', value: 8.6, scale: 10 }], communityRating: 7 });
  assert.deepEqual(texts(factsParts(ended, { now: NOW })), ['Drama', '2016–2022', '4 seasons', 'TV-MA', '★ 8.6']);
  assert.ok(texts(factsParts(show({ status: 'Returning Series' }), { now: NOW })).includes('2023–'));
  assert.ok(texts(factsParts(show({ endYear: 2023, status: 'Ended' }), { now: NOW })).includes('2023'), 'one-year run: no range');
  assert.ok(texts(factsParts(movie({ ratings: [{ source: 'tmdb', value: 4.2, scale: 5 }] }), { now: NOW })).includes('★ 8.4'), 'scaled to 10');
  assert.ok(texts(factsParts(movie({ ratings: [] }), { now: NOW })).includes('★ 7.9'), 'no ratings: communityRating');
});

test('stale reasons: the server text only while its kind holds under the current state', () => {
  const listed = movie({ reason: { kind: 'inMyList', text: 'On your list' } });
  assert.equal(reasonFor(listed, { state: { inMyList: true }, now: NOW })?.text, 'On your list');
  assert.equal(reasonFor(listed, { state: { inMyList: false }, now: NOW }), null, 'removed from My List locally: no stale "On your list"');
  const fresh = show({ reason: { kind: 'newEpisode', text: '2 new episodes' } });
  assert.equal(reasonFor(fresh, { state: { newLeafCount: 1, leafCount: 9 }, now: NOW })?.text, 'New episode', 'counts are re-worded from the state');
  assert.equal(reasonFor(fresh, { state: { newLeafCount: 0, leafCount: 9 }, now: NOW }), null);
  const left = show({ reason: { kind: 'episodesLeft', text: '6 episodes left' } });
  assert.equal(reasonFor(left, { state: { leafCount: 9, watchedLeafCount: 4 }, now: NOW })?.text, '5 episodes left');
  const watched = movie({ reason: { kind: 'watched', text: 'Watched in March 2025' } });
  assert.equal(reasonFor(watched, { state: { completed: true, lastPlayedAt: '2025-03-03T20:00:00Z' }, now: NOW })?.text, 'Watched in March 2025');
  assert.equal(reasonFor(watched, { state: { completed: false }, now: NOW }), null, 'marked unwatched locally');
  const added = movie({ reason: { kind: 'recentlyAdded', text: 'Added today' } });
  assert.equal(reasonFor(added, { state: {}, now: NOW })?.text, 'Added today', 'recently added always holds (the hero too)');
  assert.equal(reasonFor(movie({ reason: { kind: 'becauseYouWatched', text: 'Because you watched Arrival' } }), { state: {}, now: NOW })?.text, 'Because you watched Arrival', 'unknown kinds hold');
  assert.equal(reasonHolds('continue', movie(), { positionSeconds: 0 }), false);
  assert.equal(reasonHolds('episodesLeft', show(), { leafCount: 9, watchedLeafCount: 9 }), false);
});

test('wording: the NextUp reason equals the server\'s ("Next episode · S1 E2")', () => {
  const episode = { id: 26, type: 'episode', title: 'Half Loop', parentIndex: 1, index: 2, durationSeconds: 3400, userState: { positionSeconds: 0 },
    reason: { kind: 'nextEpisode', text: 'Next episode · S1 E2' } };
  const ours = reasonFor(episode, { row: { kind: 'continue' }, state: { positionSeconds: 0 }, now: NOW });
  assert.deepEqual(ours, { kind: 'nextEpisode', text: episode.reason.text });
});

test('Continue timeline: chapter starts as fractions of the timeline (0 and the very end left out)', () => {
  const dune = { durationSeconds: 180, chapters: [{ startSeconds: 0, endSeconds: 30 }, { startSeconds: 30, endSeconds: 170 }, { startSeconds: 170, endSeconds: 180 }] };
  assert.deepEqual(chapterTicks(dune), [0.1667, 0.9444]);
  assert.deepEqual(chapterTicks({ durationSeconds: 100, chapters: null }), []);
  assert.deepEqual(chapterTicks({ chapters: [{ startSeconds: 5 }] }), [], 'no duration: no ticks');
});

test('avatarHue: stable per name and never on the olive band (initials circles)', async () => {
  const { avatarHue } = await import('../../renderer/js/views/home-reasons.js');
  assert.equal(avatarHue('Denis Villeneuve'), avatarHue('Denis Villeneuve'));
  for (const name of ['Denis Villeneuve', 'DV', 'Ada Synthetic', 'Bo Example', 'Quartet', 'Zed', '', 'Ψ']) {
    const hue = avatarHue(name);
    assert.ok(hue >= 0 && hue < 360 && !(hue >= 80 && hue < 150), `${name}: ${hue}`);
  }
});

test('stage timeline: the Continue card\'s own duration (the version Resume plays); a position past it shows none', () => {
  const card = { id: 1, type: 'movie', durationSeconds: 6480, runtimeMinutes: 108 };
  assert.equal(stageTimeline(card, { positionSeconds: 760, completed: false }, 'continue'), '12:40 / 1:48:00');
  assert.equal(stageTimeline({ ...card, durationSeconds: 7930 }, { positionSeconds: 6730, completed: false }, 'continue'), '1:52:10 / 2:12:10', 'the longer cut\'s duration');
  assert.equal(stageTimeline(card, { positionSeconds: 6730, completed: false }, 'continue'), null, 'past the duration named: no "1:52:10 / 1:48:00"');
  assert.equal(stageTimeline(card, { positionSeconds: 760, completed: false }, 'posters'), null, 'Continue only');
  assert.equal(stageTimeline(card, { positionSeconds: 0, completed: false }, 'continue'), null);
});

test('the played version\'s duration (`userState.durationSeconds`): the timeline, the time left and the bar use it while in progress; an older server (no field) keeps the item\'s', () => {
  const card = { id: 1, type: 'movie', durationSeconds: 6480, runtimeMinutes: 108 };
  const longer = { positionSeconds: 6730, completed: false, durationSeconds: 7930 };
  assert.equal(playedSeconds(card, longer), 7930);
  assert.equal(stageTimeline(card, longer, 'continue'), '1:52:10 / 2:12:10', 'the longer cut played: its own length, not none');
  assert.equal(remainingSeconds(card, longer), 1200);
  assert.equal(playedSeconds(card, { positionSeconds: 6730, completed: false }), 6480, 'no field: the item\'s');
  assert.equal(playedSeconds(card, { positionSeconds: 0, completed: false, durationSeconds: 7930 }), 6480, 'not in progress: the item\'s (the version a Play starts)');
  assert.equal(playedSeconds(card, { positionSeconds: 100, completed: true, durationSeconds: 7930 }), 6480, 'finished: the item\'s');
  assert.equal(playedSeconds(card, { positionSeconds: 100, completed: false, durationSeconds: 0 }), 6480, 'a zero is no duration');
  assert.equal(remainingSeconds(card, null), 6480);
});

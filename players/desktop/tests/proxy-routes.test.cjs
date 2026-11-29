'use strict';
// Route allow-list, path/query/header grammars and playlist validation (pure functions).
const test = require('node:test');
const assert = require('node:assert/strict');
const {
  ROUTES, KINDS, matchRoute, isBlockedPath, isPlainApiPath, validateQuery, isValidRange, isJsonContentType,
  isAllowedType, validatePlaylist,
} = require('../electron/routes.cjs');

const SID = 'ps_abcdefgh1234';
const SHA = 'a'.repeat(64);

test('every contract route template is allow-listed with the right methods', () => {
  const allowed = [
    ['GET', 'server'], ['GET', 'home'], ['GET', 'items'], ['GET', 'items/index'], ['GET', 'items/42'],
    ['GET', 'items/42/children'], ['GET', 'items/42/related'], ['PUT', 'items/42/state'], ['POST', 'items/42/watched'],
    ['DELETE', 'items/42/watched'], ['POST', 'items/42/played'], ['GET', 'items/42/stream'], ['HEAD', 'items/42/stream'],
    ['GET', 'people/7'], ['GET', 'search'], ['GET', 'libraries'], ['GET', 'me'], ['GET', 'me/preferences'], ['PUT', 'me/preferences'],
    ['GET', 'me/history'], ['GET', 'me/sessions'], ['DELETE', `me/sessions/${SID}`], ['DELETE', 'me/continue/42'],
    ['POST', 'playback/sessions'], ['PATCH', `playback/sessions/${SID}`], ['DELETE', `playback/sessions/${SID}`],
    ['POST', `playback/sessions/${SID}/progress`], ['GET', `playback/sessions/${SID}/master.m3u8`],
    ['GET', `playback/sessions/${SID}/video/orig/h1a2/index.m3u8`], ['GET', `playback/sessions/${SID}/video/1080/h1a2/init.mp4`],
    ['GET', `playback/sessions/${SID}/video/1080/h1a2/17.m4s`], ['GET', `playback/sessions/${SID}/audio/1/h1a2/index.m3u8`],
    ['GET', `playback/sessions/${SID}/audio/2/h1a2/init.mp4`], ['GET', `playback/sessions/${SID}/audio/2/h1a2/0.m4s`],
    ['GET', `playback/sessions/${SID}/file`], ['HEAD', `playback/sessions/${SID}/file`], ['GET', `playback/sessions/${SID}/subtitles/e3.vtt`],
    ['GET', `playback/sessions/${SID}/subtitles/e3.ass`], ['GET', `playback/sessions/${SID}/fonts`], ['GET', `playback/sessions/${SID}/fonts/0`],
    ['GET', `playback/sessions/${SID}/trickplay.json`], ['GET', `trickplay/${SHA}.jpg`], ['GET', `artwork/${SHA}`],
    ['GET', `previews/${'k'.repeat(32)}.mp4`], ['GET', 'events'],
  ];
  for (const [method, path] of allowed) assert.ok(matchRoute(method, path).route, `${method} ${path}`);
});

test('per-segment init (contract v2.1): video init/{n}.mp4 is a session-bound segment route sharing the init loader', () => {
  const match = matchRoute('GET', `playback/sessions/${SID}/video/1080/h1a2/init/3.mp4`);
  assert.equal(match.route.name, 'playback.video.initN');
  assert.equal(match.route.kind, 'segment');
  assert.equal(match.route.session, true);
  assert.equal(match.route.supersede, 'video-init', 'hls.js loads it with the init-segment loader');
  assert.deepEqual(match.params, [SID, '1080', 'h1a2', '3.mp4']);
  assert.equal(matchRoute('HEAD', `playback/sessions/${SID}/video/1080/h1a2/init/3.mp4`).error, 'method_not_allowed');
  for (const path of [
    `playback/sessions/${SID}/audio/1/h1a2/init/3.mp4`, // the contract has no per-segment audio init
    `playback/sessions/${SID}/video/1080/h1a2/init/x.mp4`, `playback/sessions/${SID}/video/1080/h1a2/init/3.m4s`,
    `playback/sessions/${SID}/video/1080/h1a2/init/-1.mp4`, `playback/sessions/${SID}/video/1080/h1a2/init/1234567890.mp4`,
    `playback/sessions/${SID}/video/1080/h1a2/init`, `playback/sessions/short/video/1080/h1a2/init/3.mp4`,
  ]) assert.equal(matchRoute('GET', path).error, 'not_found', path);
});

test('styled subtitles: the .ass script, the font list and each font are session routes of their own kinds', () => {
  const ass = matchRoute('GET', `playback/sessions/${SID}/subtitles/e3.ass`);
  assert.equal(ass.route.name, 'playback.subtitles.ass');
  assert.equal(ass.route.kind, 'ass');
  assert.equal(ass.route.session, true);
  assert.deepEqual(ass.params, [SID, 'e3.ass']);
  assert.equal(matchRoute('GET', `playback/sessions/${SID}/subtitles/e3.vtt`).route.kind, 'vtt', 'the WebVTT keeps its own kind');
  const list = matchRoute('GET', `playback/sessions/${SID}/fonts`);
  assert.equal(list.route.name, 'playback.fonts');
  assert.equal(list.route.kind, 'json');
  assert.equal(list.route.session, true);
  for (const ordinal of ['0', '7', '63', '999']) {
    const font = matchRoute('GET', `playback/sessions/${SID}/fonts/${ordinal}`);
    assert.equal(font.route.name, 'playback.font', ordinal);
    assert.equal(font.route.kind, 'font');
    assert.equal(font.route.session, true);
    assert.deepEqual(font.params, [SID, ordinal]);
  }
  for (const path of [
    `playback/sessions/${SID}/subtitles/e3.ssa`, `playback/sessions/${SID}/subtitles/e3.ASS`, `playback/sessions/${SID}/subtitles/.ass`,
    `playback/sessions/${SID}/subtitles/e3.ass.vtt`, `playback/sessions/${SID}/subtitles/e.3.ass`, `playback/sessions/${SID}/subtitles/${'a'.repeat(65)}.ass`,
    `playback/sessions/${SID}/subtitles/e3`, `playback/sessions/short/subtitles/e3.ass`,
    `playback/sessions/${SID}/fonts/01`, `playback/sessions/${SID}/fonts/-1`, `playback/sessions/${SID}/fonts/1.ttf`, `playback/sessions/${SID}/fonts/1000`,
    `playback/sessions/${SID}/fonts/x`, `playback/sessions/${SID}/fonts/0/data`, `playback/sessions/${SID}/font/0`, `playback/sessions/${SID}/fonts.json`,
    `playback/sessions/short/fonts`, `playback/sessions/short/fonts/0`, 'fonts', 'fonts/0',
  ]) assert.equal(matchRoute('GET', path).error, 'not_found', path);
  for (const [method, path] of [['HEAD', `playback/sessions/${SID}/fonts/0`], ['POST', `playback/sessions/${SID}/fonts`], ['DELETE', `playback/sessions/${SID}/subtitles/e3.ass`]]) {
    assert.equal(matchRoute(method, path).error, 'method_not_allowed', `${method} ${path}`);
  }
  assert.equal(isAllowedType('ass', 'text/x-ssa; charset=utf-8'), true);
  for (const type of ['text/plain', 'text/vtt', 'text/html', 'application/octet-stream']) assert.equal(isAllowedType('ass', type), false, type);
  for (const type of ['font/ttf', 'font/otf', 'font/collection', 'font/woff', 'font/woff2']) assert.equal(isAllowedType('font', type), true, type);
  for (const type of ['text/html', 'application/octet-stream', 'font/sfnt', 'image/svg+xml', 'application/json']) assert.equal(isAllowedType('font', type), false, type);
  for (const kind of ['ass', 'font']) {
    assert.equal(KINDS[kind].maxBytes, 32 * 1024 * 1024, `${kind}: bounded like the server's caps`);
    assert.equal(KINDS[kind].cache, 'no-store', kind);
    assert.ok(!KINDS[kind].passCacheControl, `${kind}: the shell answers no-store whatever the server says`);
  }
});

test('unknown routes, wrong methods and malformed parameters are refused', () => {
  for (const [method, path, error] of [
    ['GET', 'admin/users', 'not_found'], ['GET', 'items/0', 'not_found'], ['GET', 'items/-1', 'not_found'], ['GET', 'items/abc', 'not_found'],
    ['POST', 'home', 'method_not_allowed'], ['DELETE', 'items/42', 'method_not_allowed'], ['GET', `artwork/${'a'.repeat(63)}`, 'not_found'],
    ['GET', `artwork/${'g'.repeat(64)}`, 'not_found'], ['GET', 'playback/sessions/short/file', 'not_found'],
    ['GET', `playback/sessions/${SID}/video/v/p/x.ts`, 'not_found'], ['GET', `playback/sessions/${SID}/video/v/p/1.2.m4s`, 'not_found'],
    ['GET', `previews/short.mp4`, 'not_found'], ['GET', `trickplay/${SHA}.png`, 'not_found'], ['GET', `playback/sessions/${SID}/subtitles/e3.srt`, 'not_found'],
  ]) assert.equal(matchRoute(method, path).error, error, `${method} ${path}`);
});

test('sign-in and profile routes are blocked for the renderer', () => {
  for (const path of ['auth', 'auth/login', 'auth/token', 'auth/logout', 'profiles', 'profiles/3']) assert.equal(isBlockedPath(path), true, path);
  for (const path of ['authors', 'home', 'me']) assert.equal(isBlockedPath(path), false, path);
  assert.equal(ROUTES.some(route => route.path[0] === 'auth' || route.path[0] === 'profiles'), false);
});

test('request paths must be plain: no escapes, backslashes, dot or empty segments', () => {
  assert.equal(isPlainApiPath('/api/media/v1/items/42'), true);
  for (const path of ['/api/media/v1/', '/api/media/v1/items/%2e%2e/x', '/api/media/v1/items%2F42', '/api/media/v1/items\\42',
    '/api/media/v1/items/../me', '/api/media/v1/items//42', '/api/media/v1/items/./42', '/api/other/v1/home', '/api/media/v1/a\0b',
    '/api/media/v1/' + 'a/'.repeat(600)]) assert.equal(isPlainApiPath(path), false, path);
});

test('query keys are typed per route; unknown, repeated and invalid values are rejected', () => {
  const items = matchRoute('GET', 'items').route;
  assert.equal(validateQuery(items, new URLSearchParams('type=movie,show&sort=random&seed=4&take=200&skip=0&hdr=true&watched=inProgress')).query,
    'type=movie%2Cshow&sort=random&seed=4&take=200&skip=0&hdr=true&watched=inProgress');
  for (const query of ['take=201', 'take=0', 'skip=-1', 'type=movie,movie', 'type=film', 'admin=true', 'take=1&take=2', 'hdr=yes',
    'sort=;drop', 'genre=' + 'x'.repeat(101), 'genre=a%0Ab', 'libraryId=1.5', 'decade=99999']) {
    assert.ok(validateQuery(items, new URLSearchParams(query)).error, query);
  }
  const artwork = matchRoute('GET', `artwork/${SHA}`).route;
  const home = matchRoute('GET', 'home').route;
  assert.equal(validateQuery(home, new URLSearchParams('tz=America/Chicago')).query, 'tz=America%2FChicago', 'the viewer\'s zone (?tz=)');
  assert.equal(validateQuery(home, new URLSearchParams('tz=Etc%2FGMT%2B5')).query, 'tz=Etc%2FGMT%2B5', 'a + arrives encoded');
  for (const query of ['tz=', 'tz=Bad Zone', 'tz=a;b', `tz=${'x'.repeat(65)}`, 'tz=UTC&tz=UTC', 'zone=UTC']) assert.ok(validateQuery(home, new URLSearchParams(query)).error, query);
  assert.equal(validateQuery(artwork, new URLSearchParams('w=342')).query, 'w=342');
  assert.ok(validateQuery(artwork, new URLSearchParams('w=343')).error);
  const del = matchRoute('DELETE', `playback/sessions/${SID}`).route;
  assert.equal(validateQuery(del, new URLSearchParams('positionSeconds=812.5')).query, 'positionSeconds=812.5');
  assert.ok(validateQuery(del, new URLSearchParams('positionSeconds=NaN')).error);
  const stream = matchRoute('GET', 'items/9/stream').route;
  assert.equal(validateQuery(stream, new URLSearchParams('codecs=aac,mp3,opus,flac')).error, undefined);
  assert.ok(validateQuery(stream, new URLSearchParams('codecs=AAC;x')).error);
});

test('only one plain bytes range is accepted', () => {
  for (const value of ['bytes=0-', 'bytes=0-499', 'bytes=-500', 'bytes=1000-1000']) assert.equal(isValidRange(value), true, value);
  for (const value of ['bytes=0-1,5-9', 'bytes=10-5', 'items=0-1', 'bytes=-', 'bytes= 0-1', 'bytes=0x10-']) assert.equal(isValidRange(value), false, value);
});

test('JSON content types and per-kind response MIME allow-lists', () => {
  assert.equal(isJsonContentType('application/json'), true);
  assert.equal(isJsonContentType('application/json; charset=utf-8'), true);
  assert.equal(isJsonContentType('text/plain'), false);
  assert.equal(isJsonContentType('application/json-patch+json'), false);
  assert.equal(isAllowedType('image', 'image/jpeg'), true);
  assert.equal(isAllowedType('image', 'image/svg+xml'), false);
  assert.equal(isAllowedType('json', 'text/html'), false);
  assert.equal(isAllowedType('media', 'video/x-matroska'), true);
  assert.equal(isAllowedType('media', 'text/html'), false);
  assert.equal(isAllowedType('segment', 'video/iso.segment'), true);
  assert.equal(isAllowedType('playlist', 'application/vnd.apple.mpegurl; charset=utf-8'), true);
  assert.equal(isAllowedType('preview', 'video/webm'), false);
});

test('playlist URIs must stay relative and resolve to the same session', () => {
  const master = `/api/media/v1/playback/sessions/${SID}/master.m3u8`;
  const media = `/api/media/v1/playback/sessions/${SID}/video/1080/h1/index.m3u8`;
  const good = '#EXTM3U\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aud",NAME="English",URI="audio/1/h1/index.m3u8"\n#EXT-X-STREAM-INF:BANDWIDTH=1\nvideo/1080/h1/index.m3u8\n';
  assert.equal(validatePlaylist(good, master, SID), null);
  assert.equal(validatePlaylist('#EXTM3U\n#EXT-X-MAP:URI="init.mp4"\n#EXTINF:5,\n0.m4s\n#EXT-X-ENDLIST\n', media, SID), null);
  // A rung mixing encoders names each segment's producer init.
  assert.equal(validatePlaylist('#EXTM3U\n#EXT-X-MAP:URI="init/0.mp4"\n#EXTINF:5,\n0.m4s\n#EXT-X-MAP:URI="init/1.mp4"\n#EXTINF:5,\n1.m4s\n#EXT-X-ENDLIST\n', media, SID), null);
  for (const bad of [
    '#EXTM3U\nhttps://evil.test/x.m4s\n',
    '#EXTM3U\n/api/media/v1/home\n',
    '#EXTM3U\n../../../../home\n',
    '#EXTM3U\n#EXT-X-MAP:URI="//evil.test/init.mp4"\n',
    '#EXTM3U\n#EXT-X-MAP:URI=init.mp4\n',
    '#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI="key.bin"\n',
    '#EXTM3U\nvideo/1080/h1/0.ts\n',
    '#EXTM3U\n#EXT-X-MAP:URI="init/../../other/init.mp4"\n',
    '#EXTM3U\n#EXT-X-MAP:URI="init/x.mp4"\n',
    'not a playlist\n0.m4s\n',
  ]) assert.ok(validatePlaylist(bad, media, SID), bad);
  // URIs must point back into the same playback session.
  assert.ok(validatePlaylist('#EXTM3U\n../../../ps_otherSession99/file\n', media, SID));
});

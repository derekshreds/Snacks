// Music support modules (all DOM-free): layout helpers used by the queue panel and track list, the
// album/artist/track resolver, per-profile queue storage and codec detection.
import test from 'node:test';
import assert from 'node:assert/strict';
import { visibleRange, dragSlot, discGroups } from '../../renderer/js/music/layout.js';
import { createResolver } from '../../renderer/js/music/resolve.js';
import { createQueueStorage } from '../../renderer/js/music/storage.js';
import { supportedCodecs } from '../../renderer/js/music/codecs.js';

// ---- layout ---------------------------------------------------------------------------------

test('visibleRange windows fixed-height rows with overscan and clamps to the list', () => {
  // 60 px rows, a 600 px viewport scrolled to row 100 → rows 94…116 with overscan 6.
  assert.deepEqual(visibleRange(6000, 600, 60, 1000), [94, 116]);
  assert.deepEqual(visibleRange(0, 600, 60, 1000), [0, 16]);
  assert.deepEqual(visibleRange(59_000, 600, 60, 1000), [977, 1000], 'clamped at the end');
  assert.deepEqual(visibleRange(0, 600, 60, 5), [0, 5], 'short lists render whole');
  assert.deepEqual(visibleRange(0, 0, 0, 40), [0, 12], 'before measuring: a small first window');
  assert.deepEqual(visibleRange(0, 600, 60, 0), [0, 0]);
});

test('dragSlot opens a gap where the dragged row will land', () => {
  // Dragging row 1 down over slot 3: rows 2 and 3 move up one; others stay.
  assert.deepEqual([0, 1, 2, 3, 4].map((p) => dragSlot(p, 1, 3)), [0, 1, 1, 2, 4]);
  // Dragging row 3 up over slot 0: rows 0–2 move down one.
  assert.deepEqual([0, 1, 2, 3, 4].map((p) => dragSlot(p, 3, 0)), [1, 2, 3, 3, 4]);
  assert.equal(dragSlot(2, null, null), 2, 'no drag: identity');
});

test('discGroups groups by disc in disc order and keeps the original index', () => {
  const tracks = [
    { id: 1, parentIndex: 2 }, { id: 2, parentIndex: 1 }, { id: 3, parentIndex: 2 }, { id: 4 }, { id: 5, parentIndex: 0 },
  ];
  const groups = discGroups(tracks);
  assert.deepEqual(groups.map((g) => g.disc), [1, 2]);
  assert.deepEqual(groups[0].rows.map((r) => [r.track.id, r.index]), [[2, 1], [4, 3], [5, 4]], 'missing/0 disc counts as disc 1');
  assert.deepEqual(groups[1].rows.map((r) => [r.track.id, r.index]), [[1, 0], [3, 2]]);
  assert.deepEqual(discGroups([]), []);
  assert.deepEqual(discGroups(undefined), []);
});

// ---- resolver ---------------------------------------------------------------------------------

function catalog() {
  const t = (id, album) => ({ id, type: 'track', title: `T${id}`, parent: { id: album, type: 'album', title: `A${album}` } });
  const items = {
    10: { id: 10, type: 'album', title: 'A10', tracks: [t(101, 10), t(102, 10), t(103, 10)] },
    11: { id: 11, type: 'album', title: 'A11', tracks: [t(111, 11), t(112, 11)] },
    20: { id: 20, type: 'artist', title: 'Artist', albums: [{ id: 10 }, { id: 11 }], topTracks: [t(102, 10), t(901, 90)] },
    21: { id: 21, type: 'artist', title: 'Guest', albums: [], topTracks: [t(901, 90)] },
    22: { id: 22, type: 'artist', title: 'Nothing', albums: [], topTracks: [] },
  };
  const calls = [];
  const loadItem = async (id, signal) => {
    calls.push(id);
    if (signal?.aborted) throw Object.assign(new Error('aborted'), { name: 'AbortError' });
    if (!items[id]) throw Object.assign(new Error('not found'), { status: 404 });
    return items[id];
  };
  return { resolver: createResolver({ loadItem }), calls };
}

test('queueing a song keeps just that song, and albums and top songs keep their order', async () => {
  const { resolver, calls } = catalog();
  const song = { id: 102, type: 'track', parent: { id: 10, title: 'Album' } };
  assert.deepEqual(await resolver.forQueue(song), [song]);
  assert.deepEqual(await resolver.forQueue({ ...song, available: false }), []);
  const tracks = [song, { ...song, id: 103, available: false }, { ...song, id: 104 }];
  assert.deepEqual(await resolver.forQueue({ type: 'album', id: 10, tracks }), [song, tracks[2]]);
  assert.deepEqual(await resolver.forQueue({ type: 'artist', id: 20, topTracks: [], albums: [{ id: 10 }] }), []);
  assert.deepEqual(calls, [], 'a loaded selection needs no extra request');
  assert.deepEqual((await resolver.forQueue({ id: 10, type: 'album' })).map(t => t.id), [101, 102, 103]);
  assert.deepEqual((await resolver.forQueue({ id: 20, type: 'artist' })).map(t => t.id), [102, 901]);
});

test('a track resolves to its album, starting at that track', async () => {
  const { resolver } = catalog();
  const result = await resolver.forItem({ id: 102, type: 'track', parent: { id: 10 } });
  assert.deepEqual(result.tracks.map((x) => x.id), [101, 102, 103]);
  assert.equal(result.startIndex, 1);
  assert.deepEqual(result.context, { type: 'album', id: 10, title: 'A10' });
});

test('a track whose album fails or lacks it plays alone', async () => {
  const { resolver } = catalog();
  const missing = await resolver.forItem({ id: 5, type: 'track', parent: { id: 999 } });
  assert.deepEqual(missing.tracks.map((x) => x.id), [5]);
  const stray = await resolver.forItem({ id: 7, type: 'track', parent: { id: 10 } });
  assert.deepEqual(stray.tracks.map((x) => x.id), [7]);
  const orphan = await resolver.forItem({ id: 8, type: 'track', parent: null });
  assert.deepEqual(orphan.tracks.map((x) => x.id), [8]);
});

test('an album resolves to its tracks in album order', async () => {
  const { resolver } = catalog();
  const result = await resolver.forItem({ id: 11, type: 'album' });
  assert.deepEqual(result.tracks.map((x) => x.id), [111, 112]);
  assert.equal(result.startIndex, 0);
  assert.equal(result.context.type, 'album');
});

test('artist Play = top songs; Shuffle (all) = every album track plus appearances, once each', async () => {
  const { resolver } = catalog();
  const play = await resolver.forItem({ id: 20, type: 'artist' });
  assert.deepEqual(play.tracks.map((x) => x.id), [102, 901]);
  assert.deepEqual(play.context, { type: 'artist', id: 20, title: 'Artist' });
  const all = await resolver.forItem({ id: 20, type: 'artist' }, { all: true });
  assert.deepEqual(all.tracks.map((x) => x.id), [101, 102, 103, 111, 112, 901], '102 is not duplicated; 901 (an appearance) is included');
  const guest = await resolver.forItem({ id: 21, type: 'artist' }, { all: true });
  assert.deepEqual(guest.tracks.map((x) => x.id), [901], 'no albums of their own: top songs');
  const empty = await resolver.forItem({ id: 22, type: 'artist' }, { all: true });
  assert.deepEqual(empty.tracks, []);
});

test('aborts propagate; unknown types and junk resolve to nothing', async () => {
  const { resolver } = catalog();
  const controller = new AbortController();
  controller.abort();
  await assert.rejects(resolver.forItem({ id: 102, type: 'track', parent: { id: 10 } }, { signal: controller.signal }), { name: 'AbortError' });
  await assert.rejects(resolver.forItem({ id: 20, type: 'artist' }, { signal: controller.signal, all: true }), { name: 'AbortError' });
  assert.deepEqual((await resolver.forItem({ id: 1, type: 'movie' })).tracks, []);
  assert.deepEqual((await resolver.forItem(null)).tracks, []);
  assert.deepEqual((await resolver.forItem({ id: '3', type: 'album' })).tracks, []);
});

// ---- storage --------------------------------------------------------------------------------------

function memoryBackend() {
  const map = new Map();
  return {
    map,
    getItem: (key) => (map.has(key) ? map.get(key) : null),
    setItem: (key, value) => map.set(key, String(value)),
    removeItem: (key) => map.delete(key),
  };
}

test('queue storage round-trips per profile and keeps profiles apart', () => {
  const backend = memoryBackend();
  const storage = createQueueStorage(backend);
  storage.save('alex', { v: 1, tracks: [{ id: 1 }] });
  storage.save('sam', { v: 1, tracks: [{ id: 2 }] });
  assert.deepEqual(storage.load('alex'), { v: 1, tracks: [{ id: 1 }] });
  assert.deepEqual(storage.load('sam'), { v: 1, tracks: [{ id: 2 }] });
  storage.remove('alex');
  assert.equal(storage.load('alex'), null);
  assert.deepEqual(storage.load('sam').tracks, [{ id: 2 }]);
});

test('queue storage never throws: quota, disabled storage, corrupt data, oversized queues', () => {
  const throwing = { getItem() { throw new Error('denied'); }, setItem() { throw new Error('quota'); }, removeItem() { throw new Error('denied'); } };
  const broken = createQueueStorage(throwing);
  assert.doesNotThrow(() => broken.save('alex', { v: 1 }));
  assert.equal(broken.load('alex'), null);
  assert.doesNotThrow(() => broken.remove('alex'));
  assert.equal(createQueueStorage(null).load('alex'), null);

  const backend = memoryBackend();
  backend.setItem('snacks.music.queue.v1:alex', '{not json');
  assert.equal(createQueueStorage(backend).load('alex'), null);

  const huge = { v: 1, tracks: Array.from({ length: 1 }, () => ({ id: 1, title: 'x'.repeat(2_100_000) })) };
  createQueueStorage(backend).save('big', huge);
  assert.equal(backend.map.has('snacks.music.queue.v1:big'), false, 'oversized queues are not written');
});

// ---- codecs ------------------------------------------------------------------------------------------

test('supportedCodecs asks the element and never claims what it cannot play', () => {
  const chromium = { canPlayType: (type) => (/mp4a|audio\/mpeg|flac|opus/.test(type) ? 'probably' : '') };
  assert.deepEqual(supportedCodecs(chromium), ['aac', 'mp3', 'opus', 'flac']);
  const throwing = { canPlayType: (type) => { if (type.includes('ogg')) throw new Error('x'); return type.includes('mpeg') ? 'maybe' : ''; } };
  assert.deepEqual(supportedCodecs(throwing), ['mp3']);
  assert.deepEqual(supportedCodecs({ canPlayType: () => '' }), ['aac', 'mp3'], 'nothing reported: the safe default');
  assert.deepEqual(supportedCodecs(null), ['aac', 'mp3']);
});

// Music queue model (renderer/js/music/queue.js): order, shuffle/un-shuffle, repeat, reorder,
// removal and persistence. Ports the intent of tests/music-player.test.mjs's queue cases.
import test from 'node:test';
import assert from 'node:assert/strict';
import { createQueue, shuffled, slimTrack } from '../../renderer/js/music/queue.js';

const track = (id, extra = {}) => ({ id, type: 'track', title: `Track ${id}`, durationSeconds: 120, parent: { id: 900, type: 'album', title: 'Album', artwork: { poster: '/api/media/v1/artwork/a', colors: null } }, ...extra });
const tracks = (...ids) => ids.map((id) => track(id));
const ids = (entries) => entries.map((entry) => entry.track.id);

// Deterministic "random": cycles through the given values.
function sequence(...values) {
  let i = 0;
  return () => values[i++ % values.length];
}

test('replace starts at the requested track and keeps album order', () => {
  const queue = createQueue();
  const entry = queue.replace(tracks(1, 2, 3, 4), { startIndex: 2, context: { type: 'album', id: 900, title: 'Album' } });
  assert.equal(entry.track.id, 3);
  assert.equal(queue.index, 2);
  assert.deepEqual(ids(queue.upcoming), [4]);
  assert.deepEqual(queue.context, { type: 'album', id: 900, title: 'Album' });
});

test('the same track twice gets two distinct entries', () => {
  const queue = createQueue();
  queue.replace([track(1), track(1)]);
  assert.equal(queue.length, 2);
  assert.notEqual(queue.entries[0].key, queue.entries[1].key);
});

test('shuffle keeps the current track and shuffles only what comes next', () => {
  const queue = createQueue({ random: sequence(0.1, 0.9, 0.5, 0.3) });
  queue.replace(tracks(1, 2, 3, 4, 5, 6), { startIndex: 1 });
  queue.toggleShuffle();
  assert.equal(queue.current.track.id, 2);
  assert.equal(queue.index, 1);
  assert.deepEqual(ids(queue.entries.slice(0, 2)), [1, 2], 'history is untouched');
  assert.deepEqual(new Set(ids(queue.upcoming)), new Set([3, 4, 5, 6]));
});

test('un-shuffle restores the original order around the current track', () => {
  const queue = createQueue({ random: sequence(0.99, 0.01, 0.6, 0.2) });
  queue.replace(tracks(1, 2, 3, 4, 5));
  queue.toggleShuffle();
  queue.advance();
  queue.advance();
  const playing = queue.current.track.id;
  queue.toggleShuffle();
  assert.deepEqual(ids(queue.entries), [1, 2, 3, 4, 5]);
  assert.equal(queue.current.track.id, playing, 'still on the same track');
  assert.equal(queue.index, playing - 1, 'continues from its original position');
});

test('replace with shuffle on plays the chosen track first, then the rest shuffled', () => {
  const queue = createQueue({ random: sequence(0.3, 0.7) });
  queue.setShuffle(true);
  queue.replace(tracks(1, 2, 3, 4), { startIndex: 2 });
  assert.equal(queue.index, 0);
  assert.equal(queue.current.track.id, 3);
  assert.deepEqual(new Set(ids(queue.upcoming)), new Set([1, 2, 4]));
});

test('album Shuffle picks a random first track and turns shuffle on', () => {
  const queue = createQueue({ random: () => 0.75 });
  queue.replace(tracks(1, 2, 3, 4), { shuffle: true, randomStart: true });
  assert.equal(queue.shuffle, true);
  assert.equal(queue.current.track.id, 4);
  assert.equal(queue.upcoming.length, 3);
});

test('repeat cycles off → all → one → off', () => {
  const queue = createQueue();
  assert.equal(queue.repeat, 'off');
  assert.equal(queue.cycleRepeat(), 'all');
  assert.equal(queue.cycleRepeat(), 'one');
  assert.equal(queue.cycleRepeat(), 'off');
});

test('advance stops at the end unless repeat-all wraps', () => {
  const queue = createQueue();
  queue.replace(tracks(1, 2));
  assert.equal(queue.advance({ auto: true }).track.id, 2);
  assert.equal(queue.advance({ auto: true }), null, 'end of queue');
  assert.equal(queue.current.track.id, 2, 'stays on the last track');
  queue.setRepeat('all');
  assert.equal(queue.advance({ auto: true }).track.id, 1, 'wraps');
});

test('repeat-one replays on automatic advance but Next still moves', () => {
  const queue = createQueue();
  queue.replace(tracks(1, 2));
  queue.setRepeat('one');
  assert.deepEqual(queue.peekNext({ auto: true }), { entry: queue.current, repeat: true });
  assert.equal(queue.advance({ auto: true }).track.id, 1);
  assert.equal(queue.advance({ auto: false }).track.id, 2);
});

test('retreat goes back, wraps with repeat-all, and stops at the start otherwise', () => {
  const queue = createQueue();
  queue.replace(tracks(1, 2, 3), { startIndex: 1 });
  assert.equal(queue.retreat().track.id, 1);
  assert.equal(queue.retreat(), null);
  queue.setRepeat('all');
  assert.equal(queue.retreat().track.id, 3);
});

test('peekNext reports what plays next without changing anything', () => {
  const queue = createQueue();
  queue.replace(tracks(1, 2));
  const version = queue.version;
  assert.equal(queue.peekNext().entry.track.id, 2);
  assert.equal(queue.version, version);
  queue.advance();
  assert.equal(queue.peekNext(), null);
});

test('insertNext plays right after the current track; append goes last', () => {
  const queue = createQueue();
  queue.replace(tracks(1, 2, 3));
  queue.append(tracks(9));
  queue.insertNext(tracks(7, 8));
  assert.deepEqual(ids(queue.entries), [1, 7, 8, 2, 3, 9]);
  queue.toggleShuffle();
  queue.toggleShuffle();
  assert.deepEqual(ids(queue.entries), [1, 7, 8, 2, 3, 9], 'original order includes inserted tracks');
});

test('adding to an empty queue makes the first added track current', () => {
  const queue = createQueue();
  queue.append(tracks(5, 6));
  assert.equal(queue.current.track.id, 5);
  const other = createQueue();
  other.insertNext(tracks(8));
  assert.equal(other.current.track.id, 8);
});

test('remove drops upcoming or past entries, never the current one', () => {
  const queue = createQueue();
  queue.replace(tracks(1, 2, 3, 4), { startIndex: 1 });
  const [first, current, third] = queue.entries;
  assert.equal(queue.remove(current.key), false);
  assert.equal(queue.remove(third.key), true);
  assert.equal(queue.remove(first.key), true);
  assert.equal(queue.current.track.id, 2);
  assert.equal(queue.index, 0);
  assert.deepEqual(ids(queue.entries), [2, 4]);
});

test('move reorders upcoming entries only', () => {
  const queue = createQueue();
  queue.replace(tracks(1, 2, 3, 4, 5), { startIndex: 1 });
  const five = queue.entries[4];
  assert.equal(queue.move(five.key, 0), true);
  assert.deepEqual(ids(queue.entries), [1, 2, 5, 3, 4]);
  assert.equal(queue.move(queue.entries[0].key, 2), false, 'history entries do not move');
  assert.equal(queue.move(queue.current.key, 2), false, 'the current entry does not move');
  assert.equal(queue.move(five.key, 99), true, 'clamped to the end');
  assert.deepEqual(ids(queue.entries), [1, 2, 3, 4, 5]);
});

test('moving while shuffled keeps the original order for un-shuffle', () => {
  const queue = createQueue({ random: sequence(0.2, 0.8, 0.4) });
  queue.replace(tracks(1, 2, 3, 4));
  queue.toggleShuffle();
  const last = queue.entries.at(-1);
  queue.move(last.key, 0);
  assert.equal(queue.upcoming[0].key, last.key);
  queue.toggleShuffle();
  assert.deepEqual(ids(queue.entries), [1, 2, 3, 4]);
});

test('jump makes an entry current and clearUpcoming keeps history + current', () => {
  const queue = createQueue();
  queue.replace(tracks(1, 2, 3, 4, 5));
  queue.jump(queue.entries[3].key);
  assert.equal(queue.current.track.id, 4);
  queue.clearUpcoming();
  assert.deepEqual(ids(queue.entries), [1, 2, 3, 4]);
  assert.equal(queue.peekNext(), null);
});

test('serialize/restore round-trips order, shuffle, repeat and the original order', () => {
  const queue = createQueue({ random: sequence(0.9, 0.1, 0.5) });
  queue.replace(tracks(1, 2, 3, 4), { startIndex: 1, context: { type: 'album', id: 900, title: 'Album' } });
  queue.toggleShuffle();
  queue.setRepeat('all');
  const saved = JSON.parse(JSON.stringify(queue.serialize()));
  const restored = createQueue();
  assert.equal(restored.restore(saved), true);
  assert.deepEqual(ids(restored.entries), ids(queue.entries));
  assert.equal(restored.index, queue.index);
  assert.equal(restored.shuffle, true);
  assert.equal(restored.repeat, 'all');
  assert.deepEqual(restored.context, { type: 'album', id: 900, title: 'Album' });
  restored.toggleShuffle();
  assert.deepEqual(ids(restored.entries), [1, 2, 3, 4], 'un-shuffle after restore uses the saved original order');
  assert.equal(restored.current.track.id, 2);
});

test('each occurrence keeps its source across queue edits and restore', () => {
  const queue = createQueue();
  const artist = { type: 'artist', id: 700, title: 'Artist' };
  const album = { type: 'album', id: 900, title: 'Album' };
  queue.replace(tracks(1, 2), { context: artist });
  queue.insertNext(tracks(1, 2), { ...album, tracks: tracks(1, 2) });
  queue.append(tracks(1));
  queue.move(queue.entries.at(-1).key, 1);
  const restored = createQueue();
  assert.ok(restored.restore(JSON.parse(JSON.stringify(queue.serialize()))));
  for (const source of [artist, album, null, album, artist]) {
    assert.deepEqual(restored.context, source);
    restored.advance();
  }
});

test('restore rejects malformed data and keeps nothing', () => {
  const queue = createQueue();
  assert.equal(queue.restore(null), false);
  assert.equal(queue.restore({ v: 2, tracks: [] }), false);
  assert.equal(queue.restore({ v: 1, tracks: [{ id: 'x' }] }), false);
  assert.equal(queue.length, 0);
  assert.equal(queue.current, null);
});

test('slimTrack keeps only what rows and streaming need', () => {
  const slim = slimTrack({ ...track(5), overview: 'long text', genres: ['a'], userState: { playCount: 3 } });
  assert.deepEqual(Object.keys(slim).sort(), ['artistName', 'artwork', 'durationSeconds', 'grandparent', 'id', 'index', 'parent', 'parentIndex', 'title', 'type']);
  assert.equal(slim.parent.artwork.poster, '/api/media/v1/artwork/a');
  assert.equal(slimTrack({ id: 'nope' }), null);
});

test('shuffled is a permutation', () => {
  const list = [1, 2, 3, 4, 5, 6, 7];
  assert.deepEqual([...shuffled(list)].sort(), list);
});

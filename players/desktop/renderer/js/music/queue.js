// Music queue model (pure, DOM-free; unit-tested in tests/renderer/music-queue.test.mjs).
//
// Entries are { key, track, context } in play order. Keys are unique per entry (the same track may appear
// twice), so every operation addresses entries by key, never by track id.
//
//   index        the current entry (-1 when empty)
//   original     entry keys in the order they were added (what "un-shuffle" restores)
//   shuffle      upcoming entries are in a random order; the current entry never moves
//   repeat       'off' | 'all' | 'one'
//   context      where the current entry came from ({ type, id, title }) for "Playing from …"
//
// Semantics (ported from the retired .NET host's tested music-player.mjs and extended):
//   - Shuffling keeps the current track and shuffles only what comes next.
//   - Un-shuffling restores the original order and continues from the current track's original place.
//   - Repeat cycles off → all → one → off. "one" only affects automatic advance (track ended);
//     Next/Previous still move.
//   - Reordering and removing apply to upcoming entries; the current entry is fixed.

export const REPEAT_MODES = Object.freeze(['off', 'all', 'one']);

/** Fisher–Yates shuffle of a copy (random() injectable for tests). */
export function shuffled(list, random = Math.random) {
  const copy = [...list];
  for (let i = copy.length - 1; i > 0; i -= 1) {
    const j = Math.floor(random() * (i + 1));
    [copy[i], copy[j]] = [copy[j], copy[i]];
  }
  return copy;
}

/** The track fields kept when the queue is persisted (enough to render rows and stream). */
export function slimTrack(track) {
  if (!track || typeof track.id !== 'number') return null;
  const ref = (value) => (value && typeof value.id === 'number'
    ? {
      id: value.id,
      type: value.type ?? null,
      title: value.title ?? '',
      artwork: value.artwork ? { poster: value.artwork.poster ?? null, thumb: value.artwork.thumb ?? null, colors: value.artwork.colors ?? null } : null,
    }
    : null);
  return {
    id: track.id,
    type: 'track',
    title: track.title ?? '',
    artistName: track.artistName ?? null,
    durationSeconds: typeof track.durationSeconds === 'number' ? track.durationSeconds : null,
    index: track.index ?? null,
    parentIndex: track.parentIndex ?? null,
    parent: ref(track.parent),
    grandparent: ref(track.grandparent),
    artwork: track.artwork?.poster || track.artwork?.thumb
      ? { poster: track.artwork.poster ?? null, thumb: track.artwork.thumb ?? null, colors: track.artwork.colors ?? null }
      : null,
  };
}

function sourceOf(item) {
  return item && typeof item === 'object' ? { type: item.type ?? null, id: item.id ?? null, title: item.title ?? null } : null;
}

export function createQueue({ random = Math.random } = {}) {
  let entries = [];
  let index = -1;
  let original = [];
  let shuffle = false;
  let repeat = 'off';
  let sequence = 0;
  let version = 0;

  function newEntries(tracks, source) {
    const context = sourceOf(source);
    return (tracks ?? []).filter((track) => track && typeof track.id === 'number').map((track) => ({ key: ++sequence, track, context }));
  }
  const changed = () => {
    version += 1;
  };
  const positionOf = (key) => entries.findIndex((entry) => entry.key === key);

  /** Keeps `original` in step when the play order is the original order. */
  function syncOriginal() {
    if (!shuffle) original = entries.map((entry) => entry.key);
  }

  function current() {
    return entries[index] ?? null;
  }

  /**
   * Replaces the queue. With shuffle on (already, or requested), the start track plays first and the
   * rest follow in random order. `randomStart` picks the start track at random (album "Shuffle").
   */
  function replace(tracks, { startIndex = 0, shuffle: wantShuffle, randomStart = false, context = null } = {}) {
    if (typeof wantShuffle === 'boolean') shuffle = wantShuffle;
    entries = newEntries(tracks, context);
    original = entries.map((entry) => entry.key);
    if (!entries.length) {
      index = -1;
      changed();
      return null;
    }
    let start = Math.max(0, Math.min(entries.length - 1, Number(startIndex) || 0));
    if (randomStart) start = Math.floor(random() * entries.length);
    if (shuffle) {
      const first = entries[start];
      entries = [first, ...shuffled(entries.filter((entry) => entry !== first), random)];
      index = 0;
    } else {
      index = start;
    }
    changed();
    return current();
  }

  /** Inserts right after the current entry (in the given order). Empty queue → becomes the queue. */
  function insertNext(tracks, context = null) {
    const added = newEntries(tracks, context);
    if (!added.length) return [];
    if (index < 0) {
      entries = [...entries, ...added];
      index = entries.length - added.length;
      original = [...original, ...added.map((entry) => entry.key)];
    } else {
      entries.splice(index + 1, 0, ...added);
      // In the original order, the new entries follow the current one too.
      const at = original.indexOf(entries[index].key);
      original.splice(at + 1, 0, ...added.map((entry) => entry.key));
    }
    changed();
    return added;
  }

  /** Appends to the end. Empty queue → the first added entry becomes current. */
  function append(tracks, context = null) {
    const added = newEntries(tracks, context);
    if (!added.length) return [];
    entries = [...entries, ...added];
    original = [...original, ...added.map((entry) => entry.key)];
    if (index < 0) index = entries.length - added.length;
    changed();
    return added;
  }

  /** Removes an entry that isn't the current one. Returns true when removed. */
  function remove(key) {
    const at = positionOf(key);
    if (at < 0 || at === index) return false;
    entries.splice(at, 1);
    if (at < index) index -= 1;
    original = original.filter((candidate) => candidate !== key);
    changed();
    return true;
  }

  /**
   * Moves an upcoming entry to `upcomingPosition` (0 = plays next). Returns true when it moved.
   * In shuffle mode only the play order changes; the original order is kept for un-shuffling.
   */
  function move(key, upcomingPosition) {
    const from = positionOf(key);
    if (from <= index) return false;
    const upcomingCount = entries.length - index - 1;
    const target = index + 1 + Math.max(0, Math.min(upcomingCount - 1, Math.trunc(upcomingPosition)));
    if (target === from) return false;
    const [entry] = entries.splice(from, 1);
    entries.splice(target, 0, entry);
    syncOriginal();
    changed();
    return true;
  }

  /** Makes `key` current (skipped entries become history). Returns the entry or null. */
  function jump(key) {
    const at = positionOf(key);
    if (at < 0) return null;
    index = at;
    changed();
    return current();
  }

  /**
   * What advance() would return, without changing anything (preloading the next track).
   * Repeat-one on an automatic advance replays the current entry: returns { entry, repeat: true }.
   */
  function peekNext({ auto = true } = {}) {
    if (index < 0) return null;
    if (auto && repeat === 'one') return { entry: current(), repeat: true };
    if (index + 1 < entries.length) return { entry: entries[index + 1], repeat: false };
    if (repeat === 'all' && entries.length) return { entry: entries[0], repeat: false, wrapped: true };
    return null;
  }

  /** Moves to the next entry (auto = the track ended). Returns the new current entry or null at the end. */
  function advance({ auto = false } = {}) {
    const next = peekNext({ auto });
    if (!next) return null;
    if (!next.repeat) {
      index = next.wrapped ? 0 : index + 1;
      changed();
    }
    return current();
  }

  /** Moves to the previous entry (wraps with repeat-all). Returns it, or null at the start. */
  function retreat() {
    if (index > 0) {
      index -= 1;
    } else if (repeat === 'all' && entries.length > 1) {
      index = entries.length - 1;
    } else {
      return null;
    }
    changed();
    return current();
  }

  function setShuffle(on) {
    const next = Boolean(on);
    if (next === shuffle) return;
    shuffle = next;
    const playing = current();
    if (shuffle) {
      if (index >= 0) entries = [...entries.slice(0, index + 1), ...shuffled(entries.slice(index + 1), random)];
    } else {
      const byKey = new Map(entries.map((entry) => [entry.key, entry]));
      entries = original.map((key) => byKey.get(key)).filter(Boolean);
      index = playing ? positionOf(playing.key) : -1;
    }
    changed();
  }

  function setRepeat(mode) {
    if (!REPEAT_MODES.includes(mode) || mode === repeat) return;
    repeat = mode;
    changed();
  }

  function cycleRepeat() {
    setRepeat(repeat === 'off' ? 'all' : repeat === 'all' ? 'one' : 'off');
    return repeat;
  }

  function clearUpcoming() {
    if (index < 0 || index === entries.length - 1) return;
    const kept = new Set(entries.slice(0, index + 1).map((entry) => entry.key));
    entries = entries.slice(0, index + 1);
    original = original.filter((key) => kept.has(key));
    changed();
  }

  /** Empties the queue (shuffle and repeat are preferences and stay). */
  function clear() {
    entries = [];
    original = [];
    index = -1;
    changed();
  }

  /** Plain JSON for persistence (tracks slimmed; the original order as positions). */
  function serialize() {
    const position = new Map(entries.map((entry, at) => [entry.key, at]));
    const context = current()?.context ?? null;
    return {
      v: 1,
      tracks: entries.map((entry) => slimTrack(entry.track)),
      index,
      original: original.map((key) => position.get(key)).filter((at) => at !== undefined),
      shuffle,
      repeat,
      context,
      // A single album or artist still needs only one source in storage.
      ...(entries.some((entry) => entry.context !== context) ? { contexts: entries.map((entry) => entry.context) } : {}),
    };
  }

  /** Restores serialize() output. Invalid data leaves an empty queue. Returns true when restored. */
  function restore(data) {
    if (!data || data.v !== 1 || !Array.isArray(data.tracks)) return false;
    const tracks = data.tracks.filter((track) => track && typeof track.id === 'number');
    if (tracks.length !== data.tracks.length || !tracks.length) return false;
    entries = newEntries(tracks, data.context);
    if (Array.isArray(data.contexts) && data.contexts.length === entries.length) {
      entries.forEach((entry, at) => { entry.context = sourceOf(data.contexts[at]); });
    }
    index = Number.isInteger(data.index) && data.index >= 0 && data.index < entries.length ? data.index : 0;
    const positions = Array.isArray(data.original) ? data.original : [];
    const valid = positions.length === entries.length && new Set(positions).size === entries.length
      && positions.every((at) => Number.isInteger(at) && at >= 0 && at < entries.length);
    original = valid ? positions.map((at) => entries[at].key) : entries.map((entry) => entry.key);
    shuffle = Boolean(data.shuffle);
    repeat = REPEAT_MODES.includes(data.repeat) ? data.repeat : 'off';
    changed();
    return true;
  }

  return {
    replace,
    insertNext,
    append,
    remove,
    move,
    jump,
    peekNext,
    advance,
    retreat,
    setShuffle,
    toggleShuffle: () => setShuffle(!shuffle),
    setRepeat,
    cycleRepeat,
    clearUpcoming,
    clear,
    serialize,
    restore,
    get current() {
      return current();
    },
    get entries() {
      return entries;
    },
    get upcoming() {
      return index < 0 ? entries : entries.slice(index + 1);
    },
    get index() {
      return index;
    },
    get length() {
      return entries.length;
    },
    get shuffle() {
      return shuffle;
    },
    get repeat() {
      return repeat;
    },
    get context() {
      return current()?.context ?? null;
    },
    /** Increments on every change (cheap change detection for the UI). */
    get version() {
      return version;
    },
  };
}

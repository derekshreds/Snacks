// Per-profile queue persistence in localStorage (the shell's prefs only accept an allow-list of keys).
// snacks://app is a standard, secure scheme, so localStorage persists in the app's partition.
// Every access is guarded: storage can be full, disabled or throw in odd environments, and the
// queue must keep working for the session regardless.

const PREFIX = 'snacks.music.queue.v1:';
const MAX_CHARS = 2_000_000; // ~4 MB of UTF-16; leaves room for everything else on the origin

export function createQueueStorage(backend = globalThis.localStorage) {
  const key = (profileKey) => `${PREFIX}${profileKey}`;
  return {
    load(profileKey) {
      try {
        const raw = backend?.getItem(key(profileKey));
        return raw ? JSON.parse(raw) : null;
      } catch {
        return null;
      }
    },
    save(profileKey, data) {
      try {
        const raw = JSON.stringify(data);
        if (raw.length > MAX_CHARS) return;
        backend?.setItem(key(profileKey), raw);
      } catch {
        /* quota or disabled storage */
      }
    },
    remove(profileKey) {
      try {
        backend?.removeItem(key(profileKey));
      } catch {
        /* ignore */
      }
    },
  };
}

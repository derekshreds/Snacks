// Minimal event emitter and observable value. DOM-free (unit-testable in node).

/**
 * createEmitter() → { on(type, fn) → off, once(type, fn) → off, emit(type, payload), clear() }
 * Listener errors are isolated so one broken subscriber never breaks the rest.
 */
export function createEmitter() {
  const listeners = new Map();

  function on(type, fn) {
    let set = listeners.get(type);
    if (!set) listeners.set(type, (set = new Set()));
    set.add(fn);
    return () => set.delete(fn);
  }

  function once(type, fn) {
    const off = on(type, (payload) => {
      off();
      fn(payload);
    });
    return off;
  }

  function emit(type, payload) {
    const set = listeners.get(type);
    if (!set) return;
    for (const fn of [...set]) {
      try {
        fn(payload);
      } catch (error) {
        reportError(error);
      }
    }
  }

  return { on, once, emit, clear: () => listeners.clear() };
}

/**
 * observable(initial) → { get(), set(value), update(fn), subscribe(fn) → unsubscribe }
 * subscribe() does not call fn immediately; read get() for the current value.
 */
export function observable(initial) {
  let value = initial;
  const subscribers = new Set();
  return {
    get: () => value,
    set(next) {
      if (Object.is(next, value)) return;
      value = next;
      for (const fn of [...subscribers]) {
        try {
          fn(value);
        } catch (error) {
          reportError(error);
        }
      }
    },
    update(fn) {
      this.set(fn(value));
    },
    subscribe(fn) {
      subscribers.add(fn);
      return () => subscribers.delete(fn);
    },
  };
}

function reportError(error) {
  // Surface the error without breaking the emitting call stack.
  if (typeof globalThis.reportError === 'function') globalThis.reportError(error);
  else queueMicrotask(() => { throw error; });
}

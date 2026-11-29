// Media ownership: exactly one active engine (video player or music queue) and the single owner of
// the Media Session API (OS now-playing + hardware keys). DOM-light (navigator is optional).
//
// Engine contract (the video player and the music queue both implement it):
//   {
//     kind: 'video' | 'music',
//     play(), pause(), toggle(),            // required
//     stop?(),                              // release resources (video closes its session)
//     seekBy?(seconds), seekTo?(seconds),
//     next?(), previous?(),
//     flush?() → Promise                    // final saves on quit (session DELETE, pending progress)
//     reclaim?() → boolean                  // called (already active) when the engine that interrupted
//                                           // it lets go: republish metadata + state without playing;
//                                           // false = nothing to show (the card is cleared)
//   }
// Usage:
//   const handle = media.register(engine);  // once
//   handle.activate();                      // when it starts playing: pauses the other engine
//   handle.setMetadata({ title, artist, album, artwork: [{ src, sizes, type }] });
//   handle.setPlaybackState('playing' | 'paused' | 'none');
//   handle.setPosition({ duration, position, playbackRate });
//   handle.deactivate();                    // when it stops: hands the OS card back to the engine it
//                                           // interrupted (paused music after a video), else clears it

const ACTIONS = ['play', 'pause', 'stop', 'seekbackward', 'seekforward', 'seekto', 'previoustrack', 'nexttrack'];

export function createMediaHub({ mediaSession = globalThis.navigator?.mediaSession ?? null, MediaMetadataCtor = globalThis.MediaMetadata } = {}) {
  const engines = new Set();
  const flushers = new Set();
  let active = null;
  let interrupted = null; // the engine the active one paused when it took over (video over music)

  function session(fn) {
    if (!mediaSession) return;
    try {
      fn(mediaSession);
    } catch {
      /* Media Session is best-effort */
    }
  }

  function bindActions() {
    session((ms) => {
      const call = (method, ...args) => active?.[method]?.(...args);
      const handlers = {
        play: () => call('play'),
        pause: () => call('pause'),
        stop: () => call('stop') ?? call('pause'),
        seekbackward: (details) => call('seekBy', -(details?.seekOffset ?? 10)),
        seekforward: (details) => call('seekBy', details?.seekOffset ?? 10),
        seekto: (details) => (typeof details?.seekTime === 'number' ? call('seekTo', details.seekTime) : undefined),
        previoustrack: () => call('previous'),
        nexttrack: () => call('next'),
      };
      for (const action of ACTIONS) {
        const supported = active && (action === 'play' || action === 'pause' || action === 'stop'
          || (action === 'seekbackward' || action === 'seekforward' ? active.seekBy
            : action === 'seekto' ? active.seekTo
              : action === 'previoustrack' ? active.previous : active.next));
        try {
          ms.setActionHandler(action, supported ? handlers[action] : null);
        } catch {
          /* action unsupported by this platform */
        }
      }
    });
  }

  function clearSession() {
    session((ms) => {
      ms.metadata = null;
      ms.playbackState = 'none';
      for (const action of ACTIONS) {
        try {
          ms.setActionHandler(action, null);
        } catch {
          /* ignore */
        }
      }
    });
  }

  /**
   * Gives the OS card back to an engine that was interrupted (so music paused by a video stays on the
   * now-playing card and on the hardware Play key once the video closes). It becomes active first:
   * setMetadata/setPlaybackState only apply for the active engine. Nothing starts playing.
   */
  function reclaimBy(engine) {
    if (typeof engine.reclaim !== 'function') return false;
    active = engine;
    bindActions();
    let kept = false;
    try {
      kept = engine.reclaim() !== false;
    } catch {
      kept = false;
    }
    if (!kept) active = null;
    return kept;
  }

  function register(engine) {
    engines.add(engine);
    if (engine.flush) flushers.add(engine);
    return {
      /** Makes this the active engine; the previous one is paused (video starting pauses music). */
      activate() {
        if (active !== engine) {
          if (active) {
            try {
              active.pause();
            } catch {
              /* ignore */
            }
          }
          interrupted = active;
        }
        active = engine;
        bindActions();
      },
      deactivate() {
        if (active !== engine) return;
        active = null;
        const previous = interrupted;
        interrupted = null;
        if (previous && previous !== engine && engines.has(previous) && reclaimBy(previous)) return;
        clearSession();
      },
      setMetadata(meta) {
        if (active !== engine) return;
        session((ms) => {
          ms.metadata = meta && MediaMetadataCtor ? new MediaMetadataCtor(meta) : null;
        });
      },
      setPlaybackState(state) {
        if (active !== engine) return;
        session((ms) => {
          ms.playbackState = state;
        });
      },
      setPosition(position) {
        if (active !== engine) return;
        session((ms) => {
          if (position && Number.isFinite(position.duration) && position.duration > 0) {
            ms.setPositionState({
              duration: position.duration,
              position: Math.min(Math.max(0, position.position ?? 0), position.duration),
              playbackRate: position.playbackRate ?? 1,
            });
          } else {
            ms.setPositionState?.();
          }
        });
      },
      get isActive() {
        return active === engine;
      },
      unregister() {
        if (interrupted === engine) interrupted = null;
        if (active === engine) this.deactivate();
        engines.delete(engine);
        flushers.delete(engine);
      },
    };
  }

  /** Hardware/keyboard media keys routed from keys.js. Returns true when an engine took it. */
  function handleKey(key) {
    if (!active) return false;
    switch (key) {
      case 'MediaPlayPause':
      case 'PlayPause':
        active.toggle();
        return true;
      case 'MediaPlay':
        active.play();
        return true;
      case 'MediaPause':
        active.pause();
        return true;
      case 'MediaStop':
        (active.stop ?? active.pause).call(active);
        return true;
      case 'MediaTrackNext':
        if (active.next) active.next();
        else active.seekBy?.(30);
        return true;
      case 'MediaTrackPrevious':
        if (active.previous) active.previous();
        else active.seekBy?.(-10);
        return true;
      case 'MediaFastForward':
        active.seekBy?.(10);
        return true;
      case 'MediaRewind':
        active.seekBy?.(-10);
        return true;
      default:
        return false;
    }
  }

  /**
   * Runs every engine's flush() in parallel, bounded by `budgetMs` (the shell's quit budget is 3 s).
   * Resolves when all finished or the budget elapsed; never rejects.
   */
  async function flushAll(budgetMs = 2500) {
    const work = [...flushers].map((engine) => Promise.resolve().then(() => engine.flush()).catch(() => {}));
    let timer;
    const deadline = new Promise((resolve) => {
      timer = setTimeout(resolve, budgetMs);
    });
    await Promise.race([Promise.all(work), deadline]);
    clearTimeout(timer);
  }

  /** Registers any other quit-time work (e.g. a pending preference save). Returns unregister. */
  function onFlush(fn) {
    const task = { flush: fn };
    flushers.add(task);
    return () => flushers.delete(task);
  }

  /** Pauses and stops everything (sign out / profile switch). */
  function stopAll() {
    for (const engine of engines) {
      try {
        (engine.stop ?? engine.pause).call(engine);
      } catch {
        /* ignore */
      }
    }
    active = null;
    interrupted = null;
    clearSession();
  }

  return {
    register,
    handleKey,
    flushAll,
    onFlush,
    stopAll,
    get active() {
      return active;
    },
  };
}

export const media = createMediaHub();

// Shared by the player wiring tests (tests/player-*-electron.test.mjs): the real app in real Electron
// (tests/ui/launch.mjs, its own temporary profile, hidden window) signed in to the in-process fake media API
// (media-api.cjs), and the few page calls the tests drive the player with — the same entry points the live suite uses
// (player/index.js play / close, the player's handlers and its read-only debug view, globalThis.snacksPlayerDebug), the
// Audio & Subtitles panel's options as a click picks them, and the Media Session actions the OS controls call (the PiP
// window's play button, media keys, Now Playing). Nothing here relaxes a shell setting: the app runs with its own
// sandbox, isolation, CSP and proxy allow-list, and reaches the fake only through them.

import { launch } from '../ui/launch.mjs';

export const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

/** Polls `probe` until it returns a truthy value (returned), or fails after `timeout` ms with `label` and the last value. */
export async function until(probe, { timeout = 15_000, interval = 100, label = 'condition' } = {}) {
  const end = Date.now() + timeout;
  let last;
  for (;;) {
    last = await probe();
    if (last) return last;
    if (Date.now() > end) throw new Error(`timed out after ${timeout} ms waiting for ${label}; last: ${JSON.stringify(last)}`);
    await sleep(interval);
  }
}

/** Launches the app signed in to `api` (the shell's loopback demo sign-in) and waits for Home. */
export async function openApp(api, { size = { width: 1280, height: 720 }, deviceScaleFactor = undefined } = {}) {
  const app = await launch({ serverUrl: api.url, username: 'alice', password: 'alice-password', size, deviceScaleFactor, timeout: 60_000 });
  await app.page.waitForFunction(() => location.hash.startsWith('#/home'), null, { timeout: 60_000 });
  return app;
}

/** The page calls, bound to one page. */
export function playerPage(page) {
  const call = (fn, arg) => page.evaluate(fn, arg);
  return {
    play: (itemId, startPositionSeconds) => call(([id, at]) => import('/js/player/index.js').then((m) => m.play({ itemId: id, startPositionSeconds: at })), [itemId, startPositionSeconds]),
    close: () => call(() => import('/js/player/index.js').then((m) => m.close())).catch(() => {}),
    /** The player as the viewer and the server would see it, plus its debug view (stall, released, bridge). */
    state: () => call(async () => {
      const m = await import('/js/player/player.js');
      if (!m.hasPlayer()) return { open: false };
      const p = m.getPlayer();
      const d = globalThis.snacksPlayerDebug;
      const s = p.s;
      const v = document.querySelector('video.player-video');
      const ahead = v && v.buffered.length ? v.buffered.end(v.buffered.length - 1) - v.currentTime : 0;
      return {
        open: s.open, itemId: s.session?.itemId ?? null, sessionId: s.session?.sessionId ?? null, method: s.session?.method ?? null,
        phase: s.phase, paused: s.paused, firstFrame: s.firstFrame, t: v ? v.currentTime : null, ahead,
        elementPlaying: Boolean(v && !v.paused && v.readyState >= 3),
        /** The element wants to play but has no data ahead: the picture waits. */
        elementWaiting: Boolean(v && !v.paused && v.readyState < 3),
        message: s.message ? { kind: s.message.kind, choice: s.message.choice ?? null, title: s.message.title ?? '', actions: (s.message.actions ?? []).map((a) => a?.label ?? '') } : null,
        audioIndex: s.audioIndex, audioLanguage: s.session?.audioTracks?.find((track) => track.index === s.audioIndex)?.language ?? null,
        subtitleLanguage: s.subtitle?.language ?? null,
        released: d?.released ?? null, stall: d?.stall ?? null, bridge: d?.bridge ?? null, reporter: d?.reporter?.sessionId ?? null,
        playbackUrl: s.session?.playbackUrl ?? null, cap: s.quality?.cap ?? null, subtitleId: s.subtitle?.id ?? null, endOverlay: s.endOverlay,
        versionId: s.session?.versionId ?? null, carry: d?.carry ?? null,
        quality: { auto: s.quality?.auto ?? null, locked: s.quality?.locked ?? null, playing: s.quality?.playing ?? null },
        loadingText: s.loadingText ? (typeof s.loadingText === 'string' ? { title: s.loadingText, text: null } : { title: s.loadingText.title ?? '', text: s.loadingText.text ?? null }) : null,
        levels: (s.levels ?? []).map((level) => level.variantId), removedRungs: [...(s.removedRungs ?? [])],
        steps: d?.steps ?? [], answers: d?.answers ?? [], videoHeight: v ? v.videoHeight : 0,
      };
    }),
    /** The profile's user state for a title as the app holds it (the Map events and reads feed). */
    stored: (itemId) => call((id) => import('/js/core/store.js').then((m) => m.userState.get(id) ?? null), itemId),
    toggle: () => call(() => import('/js/player/player.js').then((m) => m.getPlayer().h.toggle())),
    seekTo: (seconds) => call((at) => import('/js/player/player.js').then((m) => m.getPlayer().h.seekTo(at)), seconds),
    playNext: () => call(() => import('/js/player/player.js').then((m) => m.getPlayer().playNext({ auto: true }))),
    /** The card's action `index`, as a press on it does. */
    pressAction: (index) => call((i) => import('/js/player/player.js').then((m) => m.getPlayer().s.message?.actions?.[i]?.onSelect?.()), index),
    /**
     * Records the Media Session action handlers the app sets from now on (core/media.js binds them when the player
     * activates): call before play(). The OS routes the PiP window's play / pause buttons, media keys and Now Playing to
     * them.
     */
    hookMediaSession: () => call(() => {
      const ms = navigator.mediaSession;
      if (!ms || globalThis.__msHandlers) return Boolean(globalThis.__msHandlers);
      globalThis.__msHandlers = {};
      const set = ms.setActionHandler.bind(ms);
      ms.setActionHandler = (action, handler) => {
        globalThis.__msHandlers[action] = handler;
        return set(action, handler);
      };
      return true;
    }),
    /** A Media Session action, as the OS calls it (true when the app had a handler for it). */
    mediaSession: (action) => call((name) => {
      const handler = globalThis.__msHandlers?.[name];
      if (typeof handler !== 'function') return false;
      handler({ action: name });
      return true;
    }, action),
    /** Picks `label` in the Audio & Subtitles panel's `section` ('Audio' | 'Subtitles'), as a click does; then closes it. */
    pickTrack: async (section, label) => {
      await call(() => import('/js/player/player.js').then((m) => m.getPlayer().h.openTracks(document.querySelector('.player-bottom button[aria-label="Audio and subtitles"]') ?? document.body)));
      const picked = await until(() => call(({ section: name, label: text }) => {
        const option = [...document.querySelectorAll(`section[aria-label="${name}"] .player-option`)].find((x) => x.textContent.replace(/\s+/g, ' ').trim().startsWith(text));
        option?.click();
        return option ? option.textContent.replace(/\s+/g, ' ').trim() : null;
      }, { section, label }), { timeout: 5000, label: `the ${section} option ${label}` });
      await call(() => import('/js/player/ui/popover.js').then((m) => m.closePlayerPopover()));
      return picked;
    },
    /** Picks the subtitle track `id` ('off' for Off) in the Audio & Subtitles panel by its row (the session's order, after
     *  Off), as a click does — whatever the server labels it (it labels by language); then closes it. */
    pickSubtitleId: async (id) => {
      await call(() => import('/js/player/player.js').then((m) => m.getPlayer().h.openTracks(document.querySelector('.player-bottom button[aria-label="Audio and subtitles"]') ?? document.body)));
      const picked = await until(() => call(async (wanted) => {
        const m = await import('/js/player/player.js');
        const tracks = m.getPlayer().s.session?.subtitleTracks ?? [];
        const index = wanted === 'off' ? 0 : tracks.findIndex((track) => track.id === wanted) + 1;
        if (index < 0 || (wanted !== 'off' && index === 0)) return null;
        const options = [...document.querySelectorAll('section[aria-label="Subtitles"] .player-option')].filter((o) => !o.closest('[data-closing], [inert]'));
        const option = options.length === tracks.length + 1 ? options[index] : null;
        option?.click();
        return option ? option.textContent.replace(/\s+/g, ' ').trim() : null;
      }, id), { timeout: 5000, label: `the subtitle row of ${id}` });
      await call(() => import('/js/player/ui/popover.js').then((m) => m.closePlayerPopover()));
      return picked;
    },
    /** Picks the Quality panel's row `label` (e.g. 'Original'), as a click does; then closes it. */
    pickQuality: async (label) => {
      await call(() => import('/js/player/player.js').then((m) => m.getPlayer().h.openQuality(document.querySelector('.player-bottom button[aria-label="Quality"]') ?? document.body)));
      const picked = await until(() => call((text) => {
        const option = [...document.querySelectorAll('.player-option')].find((x) => x.textContent.replace(/\s+/g, ' ').trim().startsWith(text));
        option?.click();
        return option ? option.textContent.replace(/\s+/g, ' ').trim() : null;
      }, label), { timeout: 5000, label: `the Quality option ${label}` });
      await call(() => import('/js/player/ui/popover.js').then((m) => m.closePlayerPopover()));
      return picked;
    },
    /**
     * The page's clocks under the test's hand (install once, before play()): `Date.now` (the wall clock) and
     * `performance.now` (the monotonic one) move on by `advance`, as when that much time passes; timers of a minute or
     * more (the idle release) are recorded and run by `fireLong` at their due time — the clock jumps there first — so a
     * case reaches a 20-minute timer through the player's own arming, without waiting for it.
     */
    installClocks: () => call(() => {
      if (globalThis.__clocks) return true;
      const realNow = Date.now.bind(Date);
      const realPerf = performance.now.bind(performance);
      const realSet = globalThis.setTimeout.bind(globalThis);
      const realClear = globalThis.clearTimeout.bind(globalThis);
      const clocks = { wall: 0, mono: 0, long: new Map(), realClear };
      globalThis.__clocks = clocks;
      Date.now = () => realNow() + clocks.wall;
      performance.now = () => realPerf() + clocks.mono;
      globalThis.setTimeout = (fn, ms, ...rest) => {
        const id = realSet(fn, ms, ...rest);
        if (typeof fn === 'function' && Number(ms) >= 60_000) clocks.long.set(id, { fn, ms: Number(ms), due: Date.now() + Number(ms), rest });
        return id;
      };
      globalThis.clearTimeout = (id) => {
        clocks.long.delete(id);
        return realClear(id);
      };
      return true;
    }),
    /** Both or either of the page's clocks move on by `ms` (wall: Date.now, mono: performance.now). */
    advance: ({ wall = 0, mono = 0 } = {}) => call(({ w, m }) => {
      globalThis.__clocks.wall += w;
      globalThis.__clocks.mono += m;
    }, { w: wall, m: mono }),
    /** The long timers armed now ({ ms, dueIn }), soonest first. */
    longTimers: () => call(() => [...globalThis.__clocks.long.values()].map((t) => ({ ms: t.ms, dueIn: t.due - Date.now() })).sort((a, b) => a.dueIn - b.dueIn)),
    /** Runs the soonest long timer: the wall clock jumps to its due time first (time passed). False when none is armed. */
    fireLong: () => call(() => {
      const clocks = globalThis.__clocks;
      const [id, timer] = [...clocks.long.entries()].sort((a, b) => a[1].due - b[1].due)[0] ?? [];
      if (!timer) return false;
      clocks.long.delete(id);
      clocks.realClear(id);
      const ahead = timer.due - Date.now();
      if (ahead > 0) clocks.wall += ahead;
      timer.fn(...timer.rest);
      return true;
    }),
    /** The page's clock jumps `ms` ahead for a moment and the window says it is visible again: the idle timer re-arms and
     *  finds its release due (resume-point.js createIdleRelease), through the player's own visibility path. */
    idleDue: (ms = 21 * 60_000) => call(async (shift) => {
      const real = Date.now;
      Date.now = () => real.call(Date) + shift;
      try {
        document.dispatchEvent(new Event('visibilitychange'));
        await new Promise((resolve) => setTimeout(resolve, 60));
      } finally {
        Date.now = real;
      }
    }, ms),
  };
}

/** Until `predicate(state)` holds for the player's state (returned); on a timeout the error names the last state seen. */
export async function untilState(player, predicate, { timeout = 15_000, interval = 100, label = 'state' } = {}) {
  let seen = null;
  try {
    return await until(async () => {
      seen = await player.state();
      return predicate(seen) ? seen : null;
    }, { timeout, interval, label });
  } catch (error) {
    const brief = seen && { sessionId: seen.sessionId, method: seen.method, phase: seen.phase, paused: seen.paused, t: seen.t, playing: seen.elementPlaying, waiting: seen.elementWaiting, message: seen.message, released: seen.released, stall: seen.stall };
    error.message += ` — last state ${JSON.stringify(brief)}`;
    throw error;
  }
}

/** Until the player shows the first frame of `itemId` and the playhead is past `after` s. */
export function untilPlaying(player, itemId, after = 0, timeout = 20_000) {
  return until(async () => {
    const st = await player.state();
    return st.open && st.itemId === itemId && st.firstFrame && st.elementPlaying && st.t > after ? st : null;
  }, { timeout, label: `item ${itemId} playing past ${after} s` });
}

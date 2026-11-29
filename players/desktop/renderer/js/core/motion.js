// Motion: the one system behind JS-driven movement.
//
//   spring({ from, to, velocity, tau })   critically damped spring, analytic position/velocity at any time
//   reachTime(curve, value)                ms until a spring first reaches `value` (0 if it is there; Infinity never)
//   dueThisFrame(elapsed, at, interval)    a change written in this frame first shows at or after `at` ms
//   reachSpring({ from, to, reach, … })    a spring from rest-or-moving that reaches `reach` within a deadline
//   linearEasing(curve)                    the curve as a CSS linear() easing (WAAPI keyframe timing)
//   createTrackDriver(element, { axis })   owned transform track (rows, Home rail): retargetable, velocity carry
//   createElementScrollTween(element)      rAF spring on one element's scrollTop (the music queue)
//   createPageTween(win)                   rAF spring on the page's scroll position; the user's wheel/touch wins
//   installMotionFlag(win)                 html[data-motion="reduced"] from the OS or the app setting, live
//   alignToDeviceGrid(element)             a box whose place text or centring sets, moved onto whole device px
//   reducedMotion()                        the flag, for JS
//
// The top half is DOM-free (tests/renderer/motion.test.mjs). Springs never overshoot their target and never
// snap: a retarget starts from the analytically computed position and velocity, so a held key's run of steps
// reads as one glide that stops exactly on the committed item. Reduced motion jumps (no transform motion).

// Time constants (ms). Duration to 98 % ≈ 5.83 τ.
export const TAU = Object.freeze({
  row: 46, // one row step (~270 ms)
  rowRepeat: 30, // steps under key repeat (~175 ms)
  page: 72, // paging arrows / wheel page (~420 ms)
  rail: 52, // Home rail
  scroll: 50, // page tween (~290 ms)
  scrollRepeat: 30, // page tween under key repeat (~175 ms): keeps up with a held arrow
  wheel: 46, // wheel settle to the nearest boundary
});

// ---- Spring maths (pure) ---------------------------------------------------------------------

/**
 * Critically damped spring from `from` (with `velocity`, units/ms) to `to`, time constant `tau` ms:
 *   x(t) = to + (C1 + C2·t)·e^(−t/τ),  C1 = from − to,  C2 = v0 + C1/τ
 *   v(t) = (C2 − (C1 + C2·t)/τ)·e^(−t/τ)
 * A velocity toward the target large enough to overshoot is clamped to the largest one that does not
 * (C2 keeps C1's sign), so the motion is always forward onto the target. `epsilon` (units) sets the
 * duration: the time after which the remaining distance stays below it (default half a CSS px).
 * Returns { from, to, velocity, tau, duration, at(t) → { x, v }, done(t) }.
 */
export function spring({ from, to, velocity = 0, tau = TAU.row, epsilon = 0.5 } = {}) {
  const c1 = from - to;
  let v0 = Number.isFinite(velocity) ? velocity : 0;
  // Overshoot happens when C1 and C2 have opposite signs (x − to crosses zero at t = −C1/C2 > 0).
  if (c1 !== 0) {
    const c2 = v0 + c1 / tau;
    if (Math.sign(c2) !== 0 && Math.sign(c2) !== Math.sign(c1)) v0 = -c1 / tau;
  }
  const c2 = v0 + c1 / tau;
  const at = (t) => {
    const time = Math.max(0, t);
    const decay = Math.exp(-time / tau);
    return { x: to + (c1 + c2 * time) * decay, v: (c2 - (c1 + c2 * time) / tau) * decay };
  };
  const duration = settleTime(c1, c2, tau, epsilon);
  return { from, to, velocity: v0, tau, duration, at, done: (t) => t >= duration };
}

/** Time after which |C1 + C2·t|·e^(−t/τ) stays below epsilon (it is unimodal: rises to one peak, then falls). */
function settleTime(c1, c2, tau, epsilon) {
  const remaining = (t) => Math.abs(c1 + c2 * t) * Math.exp(-t / tau);
  if (remaining(0) < epsilon && Math.abs(c2) * tau < epsilon) return 0;
  const peak = c2 !== 0 ? Math.max(0, tau - c1 / c2) : 0;
  let low = peak;
  let high = Math.max(peak, tau) * 2;
  while (remaining(high) >= epsilon && high < tau * 60) high *= 1.5;
  for (let i = 0; i < 40; i += 1) {
    const mid = (low + high) / 2;
    if (remaining(mid) >= epsilon) low = mid;
    else high = mid;
  }
  return Math.ceil(high);
}

/**
 * Time (ms) after which `curve` first reaches `value` on its way to the target: 0 when it starts there or beyond
 * (on the target's side), Infinity when the value is past the target. Scanned at 1 ms, then bisected; no DOM.
 */
export function reachTime(curve, value) {
  const sign = Math.sign(curve.to - curve.from) || 1;
  const past = (x) => (x - value) * sign >= 0;
  if (past(curve.from)) return 0;
  if ((value - curve.to) * sign > 0) return Infinity;
  let low = 0;
  let high = 0;
  for (let t = 1; t <= curve.duration + 1; t += 1) {
    if (past(curve.at(t).x)) {
      high = t;
      break;
    }
    low = t;
  }
  if (!high) return curve.duration;
  for (let i = 0; i < 12; i += 1) {
    const mid = (low + high) / 2;
    if (past(curve.at(mid).x)) high = mid;
    else low = mid;
  }
  return high;
}

/**
 * The frame clock for a change that must not show before `at` ms into a motion (e.g. the Home roll's arriving tile
 * lifts and lights in the frame it clears the window). A change written in a frame's callbacks starts
 * its own transition there and first moves on screen in the next frame, so it is due once this frame's `elapsed`
 * (its time since the motion started on the frame clock) plus one `interval` reaches `at`. A timer from the key
 * instead fired 20–30 ms late under load and never knew when the motion's first frame was.
 */
export function dueThisFrame(elapsed, at, interval = 1000 / 60) {
  return elapsed + interval >= at;
}

/**
 * A fresh (not trailing) page move that must show its new current item soon, with no lurch on a single press: one
 * continuous spring from where the page is, never a jump. With `tau` from rest the item can stay out of
 * the window for 5–6 frames, so the spring starts with the forward velocity that brings `reach` (the nearest scroll
 * position showing the item) by `deadline` ms; if even the largest velocity that cannot overshoot is too slow, the
 * step's τ shortens. The curve stays critically damped (fast start, ease-out, no overshoot) and its velocity only
 * falls, so its frame-to-frame deltas only shrink. Returns a spring() result.
 */
export function reachSpring({ from, to, reach, tau = TAU.scroll, deadline = 33, epsilon = 0.5 }) {
  const distance = to - from;
  // The share of the move that must be done by the deadline (an item whose first full view is the destination
  // itself is treated as 98 % of the way: the spring's last 2 % are under a few px).
  const need = Math.min(0.98, distance ? (reach - from) / distance : 0);
  if (!(need > 0) || !(deadline > 0)) return spring({ from, to, tau, epsilon });
  // Remaining share r(t) = (1 + k·t)·e^(−t/τ), k = C2/C1 ∈ [0, 1/τ] (1/τ = from rest, 0 = the fastest start).
  const restShare = (1 + deadline / tau) * Math.exp(-deadline / tau);
  if (restShare <= 1 - need) return spring({ from, to, tau, epsilon }); // from rest is soon enough
  // k ≤ 1/(2τ): the velocity then only falls from the first frame (its peak, at 2τ − 1/k, is at or before t = 0), so a
  // started move never speeds up after its first step (a smaller k only reaches `reach` sooner).
  const k = Math.min(1 / (2 * tau), ((1 - need) * Math.exp(deadline / tau) - 1) / deadline);
  if (k >= 0) return spring({ from, to, velocity: distance * (1 / tau - k), tau, epsilon });
  const shorter = Math.max(8, -deadline / Math.log(1 - need));
  return spring({ from, to, velocity: distance / shorter, tau: shorter, epsilon });
}

/**
 * The spring's normalised progress as a CSS linear() easing, sampled at `points` evenly spaced times.
 * Progress can start below 0 (velocity away from the target) but never passes 1 (no overshoot).
 */
export function linearEasing(curve, points = 24) {
  const span = curve.to - curve.from;
  if (!span || !curve.duration) return 'linear';
  const stops = [];
  for (let i = 0; i <= points; i += 1) {
    const t = (curve.duration * i) / points;
    const progress = i === points ? 1 : (curve.at(t).x - curve.from) / span;
    stops.push(round(progress, 4));
  }
  return `linear(${stops.join(', ')})`;
}

const round = (value, digits) => {
  const scale = 10 ** digits;
  return Math.round(value * scale) / scale;
};

/** Rounds a CSS px value to the device pixel grid (whole device px at DPR 1, 1.5, 2). */
export function snapToDevice(value, dpr = 1) {
  const ratio = dpr > 0 ? dpr : 1;
  return Math.round(value * ratio) / ratio;
}

// ---- Reduced motion (DOM) ------------------------------------------------------------------

const doc = () => globalThis.document;

/** True when html[data-motion="reduced"] (OS preference or the app's Reduce motion setting). */
export function reducedMotion() {
  const root = doc()?.documentElement;
  if (!root) return false;
  if (root.dataset.motion) return root.dataset.motion === 'reduced';
  // Before installMotionFlag ran (early boot): read the sources directly.
  return root.hasAttribute('data-reduce-motion') || Boolean(globalThis.matchMedia?.('(prefers-reduced-motion: reduce)').matches);
}

/**
 * Keeps html[data-motion] = "reduced" | "full" in sync with the OS preference and the app setting
 * (html[data-reduce-motion], set by main.js from shell prefs). Returns a disposer.
 */
export function installMotionFlag(win = globalThis.window) {
  const root = win.document.documentElement;
  const query = win.matchMedia('(prefers-reduced-motion: reduce)');
  const apply = () => {
    const next = query.matches || root.hasAttribute('data-reduce-motion') ? 'reduced' : 'full';
    if (root.dataset.motion !== next) root.dataset.motion = next;
  };
  apply();
  query.addEventListener('change', apply);
  const observer = new win.MutationObserver(apply);
  observer.observe(root, { attributes: true, attributeFilter: ['data-reduce-motion'] });
  return () => {
    query.removeEventListener('change', apply);
    observer.disconnect();
  };
}

// ---- Device-pixel alignment (DOM) -------------------------------------------------------------

/**
 * Moves `element` by its `translate` property (never its transform, which entrance animations own) so that its
 * laid-out box starts on the device pixel grid. For boxes whose place depends on text or on centring in a
 * free space (the onboarding panel, the Up Next card), which tokens alone can't make whole. Reads layout once; call it
 * in a frame after the box is laid out.
 */
export function alignToDeviceGrid(element, win = globalThis.window) {
  if (!element?.isConnected || !win) return;
  element.style.translate = '';
  const transform = win.getComputedStyle(element).transform;
  const moved = transform && transform !== 'none' ? new win.DOMMatrixReadOnly(transform) : { m41: 0, m42: 0 };
  const rect = element.getBoundingClientRect();
  const dpr = win.devicePixelRatio || 1;
  const left = rect.left - moved.m41;
  const top = rect.top - moved.m42;
  const dx = snapToDevice(left, dpr) - left;
  const dy = snapToDevice(top, dpr) - top;
  if (Math.abs(dx) > 0.01 || Math.abs(dy) > 0.01) element.style.translate = `${dx.toFixed(3)}px ${dy.toFixed(3)}px`;
}

// ---- Track driver (DOM, WAAPI) -----------------------------------------------------------------

const WILL_CHANGE_LINGER_MS = 300; // will-change only while moving, so Chromium re-rasters crisp at rest

/**
 * Moves `element` along one axis by transform only. Positions are offsets (px): the element is translated
 * by −offset. `set(offset, { tau, instant })` retargets from the analytic current position and velocity.
 */
export function createTrackDriver(element, { axis = 'x' } = {}) {
  let rest = 0; // the offset the element sits at when no animation runs
  let curve = null; // running spring
  let startedAt = 0;
  let animation = null;
  let reusable = null; // the driver's one Animation (cancelled at rest, replayed by set)
  let lingerTimer = 0;

  const transformOf = (offset) => (axis === 'x' ? `translate3d(${-offset}px, 0, 0)` : `translate3d(0, ${-offset}px, 0)`);
  // At rest a 2D translate (whole px): no forced compositing layer, so the text in the track keeps the page's
  // own text rendering (LCD anti-aliasing on Windows) once the motion is over.
  const restOf = (offset) => (axis === 'x' ? `translate(${-offset}px, 0)` : `translate(0, ${-offset}px)`);
  const now = () => globalThis.performance?.now?.() ?? Date.now();

  function state() {
    if (!curve) return { x: rest, v: 0 };
    const t = now() - startedAt;
    if (t >= curve.duration) return { x: curve.to, v: 0 };
    return curve.at(t);
  }

  function finish() {
    animation = null;
    curve = null;
    clearTimeout(lingerTimer);
    lingerTimer = setTimeout(() => {
      if (!animation) element.style.willChange = '';
    }, WILL_CHANGE_LINGER_MS);
  }

  /** `from` / `velocity` (optional) start the motion from a given state instead of this driver's own: a second
   *  element riding another driver's spring (rail.js: the footlight follows the drum) passes the drum's. */
  function set(offset, { tau = TAU.row, instant = false, from = null, velocity = null } = {}) {
    const target = Number(offset) || 0;
    const own = state();
    const x = Number.isFinite(from) ? from : own.x;
    const v = Number.isFinite(velocity) ? velocity : own.v;
    animation?.cancel();
    animation = null;
    rest = target;
    element.style.transform = restOf(target);
    if (instant || reducedMotion() || Math.abs(target - x) < 0.25 || typeof element.animate !== 'function') {
      curve = null;
      element.style.willChange = '';
      return;
    }
    curve = spring({ from: x, to: target, velocity: v, tau, epsilon: 0.25 });
    startedAt = now();
    clearTimeout(lingerTimer);
    element.style.willChange = 'transform';
    const keyframes = [{ transform: transformOf(x) }, { transform: transformOf(target) }];
    const timing = { duration: curve.duration, easing: linearEasing(curve) };
    // One Animation per driver, re-aimed and replayed from its start (not a new Element.animate() on every Home key);
    // a fresh one only when the engine cannot re-aim it.
    if (reusable?.effect?.setKeyframes && reusable.effect.updateTiming) {
      reusable.effect.setKeyframes(keyframes);
      reusable.effect.updateTiming(timing);
      reusable.play();
      animation = reusable;
      return;
    }
    const running = element.animate(keyframes, timing);
    animation = running;
    reusable = running;
    running.onfinish = () => {
      if (animation === running) finish();
    };
  }

  return {
    set,
    /** The offset the element is heading to (or resting at). */
    get target() {
      return rest;
    },
    /** The analytic offset right now (no style reads). */
    get position() {
      return state().x;
    },
    /** The analytic velocity right now (offset px per ms). */
    get velocity() {
      return state().v;
    },
    /** The running spring (null at rest): its parameters and timing, for analytic look-ahead. */
    get curve() {
      return curve ? { ...curve, startedAt } : null;
    },
    /** When the running animation started on the document timeline (the frame clock of rAF callbacks), once the
     *  compositor has started it; null at rest or while it is pending (its first frame). */
    get startTime() {
      const value = animation?.startTime;
      return typeof value === 'number' ? value : value?.value ?? null;
    },
    get moving() {
      return Boolean(curve) && now() - startedAt < curve.duration;
    },
    cancel() {
      animation?.cancel();
      animation = null;
      curve = null;
      element.style.transform = restOf(rest);
    },
  };
}

// ---- Element scroll tween (DOM, rAF) ---------------------------------------------------------------

/**
 * A retargetable spring on one element's scrollTop (a scrolling panel: the music queue), the element's own
 * counterpart of the page tween below; the user's wheel or a pointer press stops it. to(top, { tau, instant }).
 */
export function createElementScrollTween(scroller) {
  let curve = null;
  let startedAt = 0;
  let frame = 0;
  const now = () => performance.now();
  const stop = () => {
    cancelAnimationFrame(frame);
    frame = 0;
    curve = null;
  };
  const tick = () => {
    frame = 0;
    if (!curve) return;
    const t = now() - startedAt;
    if (t >= curve.duration) {
      scroller.scrollTop = curve.to;
      curve = null;
      return;
    }
    scroller.scrollTop = curve.at(t).x;
    frame = requestAnimationFrame(tick);
  };
  scroller.addEventListener('wheel', stop, { passive: true });
  scroller.addEventListener('pointerdown', stop, { passive: true });
  return {
    element: scroller,
    to(top, { tau = TAU.scroll, instant = false } = {}) {
      // Retarget from the analytic position and velocity (scrollTop is a frame old and whole-pixel rounded).
      const state = curve ? curve.at(now() - startedAt) : { x: scroller.scrollTop, v: 0 };
      const from = state.x;
      const velocity = state.v;
      if (instant || reducedMotion() || Math.abs(top - from) < 1) {
        stop();
        if (Math.abs(top - from) >= 1) scroller.scrollTop = top;
        return;
      }
      curve = spring({ from, to: top, velocity, tau, epsilon: 0.5 });
      startedAt = now();
      if (!frame) frame = requestAnimationFrame(tick);
    },
    /** Where the list is heading (the target while moving, else where it is). */
    get target() {
      return curve ? curve.to : scroller.scrollTop;
    },
    stop,
  };
}

// ---- Page tween (DOM, rAF) ---------------------------------------------------------------------

/**
 * Keyboard-driven page scrolling: a retargetable spring on the window's scroll position (never native
 * smooth scrolling). Any wheel, touch, pointer drag or page key from the user cancels it at once.
 */
const FRAME_MS = 1000 / 60;
const REACH_FRAMES = 2; // a fresh press shows its new current item within two frames

export function createPageTween(win = globalThis.window, { tau = TAU.scroll } = {}) {
  let curve = null;
  let startedAt = 0;
  let frame = 0;
  let echo = null; // the offset this tween wrote last, while it is moving (the scroll event that follows is its echo)
  const now = () => win.performance.now();

  function stop() {
    if (frame) win.cancelAnimationFrame(frame);
    frame = 0;
    curve = null;
    echo = null;
  }

  /** One instant write; `moving` = the tween goes on after it (its scroll event is then an echo of this value). */
  function write(top, moving) {
    win.scrollTo({ top, behavior: 'instant' });
    echo = moving ? top : null;
  }

  function tick() {
    frame = 0;
    if (!curve) return;
    const t = now() - startedAt;
    if (t >= curve.duration) {
      write(curve.to, false);
      curve = null;
      return;
    }
    write(curve.at(t).x, true);
    frame = win.requestAnimationFrame(tick);
  }

  function maxScroll() {
    const element = win.document.scrollingElement ?? win.document.documentElement;
    return Math.max(0, element.scrollHeight - win.innerHeight);
  }

  /**
   * Scrolls to `top` (clamped to the document); instant under reduced motion or when asked. Optional `within` =
   * [low, high]: the scroll positions at which a keyboard move's new current item is wholly in the window (focus.js).
   *   - trailing (`hold`: a held key's run of steps, or a tween already running): the page may lag its destination but
   *     never that far, so it jumps to the nearest edge of the range first, then glides on with its velocity;
   *   - fresh (a single press from rest): one continuous spring, never a jump (a jump reads as a lurch); it
   *     starts fast enough to bring the item into the window within two frames (reachSpring), then eases out.
   * Without `within` nothing changes.
   * `max` / `from`: the document's scroll range and the window's position, read by the caller before its own writes
   * (focus.js reads them with the reveal plan): with them the tween reads no layout (scrollHeight and scrollY after a
   * move's writes forced its restyle into the key). Without them it reads both itself.
   */
  function to(top, { instant = false, tau: stepTau = tau, within = null, hold = false, max = null, from: start = null } = {}) {
    const limit = Number.isFinite(max) ? Math.max(0, max) : maxScroll();
    const target = Math.round(Math.min(Math.max(0, top), limit));
    let from = Number.isFinite(start) ? start : win.scrollY;
    const trailing = hold || Boolean(curve);
    if (within && trailing && !instant && !reducedMotion()) {
      const kept = Math.round(Math.min(Math.max(from, within[0]), within[1], limit));
      if (Math.abs(kept - from) >= 1) {
        write(kept, true);
        from = kept;
      }
    }
    let velocity = 0;
    if (curve) velocity = curve.at(now() - startedAt).v;
    if (instant || reducedMotion() || Math.abs(target - from) < 1) {
      stop();
      if (Math.abs(target - from) >= 1) write(target, false);
      return;
    }
    if (within && !trailing) {
      const reach = Math.min(Math.max(from, within[0]), within[1]);
      curve = reachSpring({ from, to: target, reach, tau: stepTau, deadline: REACH_FRAMES * FRAME_MS });
    } else {
      curve = spring({ from, to: target, velocity, tau: stepTau, epsilon: 0.5 });
    }
    startedAt = now();
    if (!frame) frame = win.requestAnimationFrame(tick);
  }

  const cancelOnUser = () => stop();
  const cancelOnKey = (event) => {
    if (['PageUp', 'PageDown', 'Home', 'End', ' '].includes(event.key) && !event.defaultPrevented) stop();
  };
  win.addEventListener('wheel', cancelOnUser, { passive: true, capture: true });
  win.addEventListener('touchstart', cancelOnUser, { passive: true, capture: true });
  win.addEventListener('pointerdown', cancelOnUser, { passive: true, capture: true });
  win.addEventListener('keydown', cancelOnKey, true);

  return {
    to,
    stop,
    /** Where the page is heading (the target while moving, else the current position). */
    get target() {
      return curve ? curve.to : win.scrollY;
    },
    get moving() {
      return Boolean(curve);
    },
    /** The offset written last while the tween is moving (its next scroll event reports it), else null. */
    get echo() {
      return curve ? echo : null;
    },
  };
}

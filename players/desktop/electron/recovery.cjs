'use strict';
// Renderer crash and hang recovery. Pure: Electron, timers and the dialog are injected, so the
// rules are unit-tested (tests/shell-recovery.test.cjs) and main.cjs only wires them.
//
// - A renderer that dies (any reason but 'clean-exit') while the app is not quitting is reloaded after `delayMs`
//   (250 ms), at most `limit` (3) times in `windowMs` (60 s). Past that, a crash loop is not reloaded blindly: the
//   prompt asks (main shows a native "Snacks stopped unexpectedly" · Reload · Quit box). Reload reloads once; the
//   recent crashes stay counted, so the next crash inside the window asks again.
// - A renderer that stays unresponsive for `hangMs` (10 s) gets the same prompt. 'responsive' before then cancels
//   it, and also closes a prompt that is already up (its answer is then ignored). Reload on a hung page kills the
//   renderer first (a hung page cannot reload itself); the crash that follows reloads it without being counted.
// The orphaned playback session is released by main through the proxy (proxy.releaseSessions) on every crash.

const DEFAULTS = Object.freeze({ limit: 3, windowMs: 60_000, delayMs: 250, hangMs: 10_000 });

/**
 * @param {object} deps
 * @param {() => void} deps.reload                 webContents.reload()
 * @param {() => void} deps.crashRenderer          webContents.forcefullyCrashRenderer()
 * @param {() => boolean} deps.isCrashed           webContents.isCrashed()
 * @param {(info: { cause: 'crash'|'hang', signal: AbortSignal }) => Promise<'reload'|'quit'>} deps.prompt
 * @param {() => void} deps.quit
 * @param {() => boolean} deps.isQuitting          true once the quit sequence started (or the window is gone)
 * @param {() => number} [deps.now]
 * @param {(fn: Function, ms: number) => any} [deps.setTimer]
 * @param {(id: any) => void} [deps.clearTimer]
 * @param {object} [deps.options]                  { limit, windowMs, delayMs, hangMs }
 */
function createCrashRecovery({
  reload, crashRenderer, isCrashed, prompt, quit, isQuitting,
  now = Date.now, setTimer = (fn, ms) => setTimeout(fn, ms), clearTimer = id => clearTimeout(id), options = {},
}) {
  const { limit, windowMs, delayMs, hangMs } = { ...DEFAULTS, ...options };
  let recent = []; // times of the automatic reloads inside the window
  let reloadTimer = null;
  let hangTimer = null;
  let asking = null; // { controller } while a prompt is up
  let killedForReload = false; // the next 'gone' is the kill a Reload on a hung page asked for
  const stats = { crashes: 0, reloads: 0, prompts: 0, released: 0 };

  function clearHang() {
    if (hangTimer !== null) clearTimer(hangTimer);
    hangTimer = null;
  }

  function reloadSoon() {
    if (reloadTimer !== null) clearTimer(reloadTimer);
    reloadTimer = setTimer(() => {
      reloadTimer = null;
      if (isQuitting()) return;
      stats.reloads++;
      reload();
    }, delayMs);
  }

  async function ask(cause) {
    if (asking) return;
    const controller = new AbortController();
    asking = { controller, cause };
    stats.prompts++;
    let choice = null;
    try {
      choice = await prompt({ cause, signal: controller.signal });
    } catch {
      choice = null;
    } finally {
      if (asking && asking.controller === controller) asking = null;
    }
    // Closed because the page answered again, or the app is going away: the answer means nothing now.
    if (controller.signal.aborted || isQuitting()) return;
    if (choice === 'quit') {
      quit();
      return;
    }
    if (choice !== 'reload') return;
    if (cause === 'hang' && !isCrashed()) {
      killedForReload = true;
      crashRenderer(); // its 'gone' reloads (uncounted)
      return;
    }
    stats.reloads++;
    reload();
  }

  /** render-process-gone. Returns what it did: 'ignored' | 'reload' | 'prompt'. */
  function gone(reason) {
    clearHang();
    // A hang prompt is moot once the page is gone: the crash rules below take over.
    if (asking && asking.cause === 'hang') {
      asking.controller.abort();
      asking = null;
    }
    if (isQuitting() || reason === 'clean-exit') return 'ignored';
    stats.crashes++;
    if (killedForReload) {
      killedForReload = false;
      reloadSoon();
      return 'reload';
    }
    const at = now();
    recent = recent.filter(time => at - time < windowMs);
    if (recent.length >= limit) {
      void ask('crash');
      return 'prompt';
    }
    recent.push(at);
    reloadSoon();
    return 'reload';
  }

  /** 'unresponsive': ask after hangMs unless the page answers first. */
  function unresponsive() {
    if (hangTimer !== null || asking || isQuitting()) return;
    hangTimer = setTimer(() => {
      hangTimer = null;
      if (!isQuitting()) void ask('hang');
    }, hangMs);
  }

  /** 'responsive': the page answered; a pending or open hang prompt goes away. */
  function responsive() {
    clearHang();
    if (asking && asking.cause === 'hang') asking.controller.abort();
  }

  /** Stops every timer (window closed). */
  function dispose() {
    clearHang();
    if (reloadTimer !== null) clearTimer(reloadTimer);
    reloadTimer = null;
    if (asking) asking.controller.abort();
  }

  return {
    gone, unresponsive, responsive, dispose,
    noteReleased(count) { stats.released += count; },
    stats: () => ({ ...stats, recent: recent.length, asking: Boolean(asking) }),
  };
}

module.exports = { createCrashRecovery, RECOVERY_DEFAULTS: DEFAULTS };

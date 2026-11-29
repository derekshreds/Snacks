// Stopping the demo runner's child processes (scripts/demo.mjs), per platform. Separate so the Windows path can be
// tested on any machine with a mocked platform (tests/demo-process.test.mjs).
//
//   POSIX    a child runs in its own process group (`detached`): the signal goes to the group, so everything it started
//            (the playback matrix generator's ffmpeg, the server's playback ffmpeg) stops with it; SIGKILL after a grace.
//   Windows  there are no signals: Node's child.kill() is TerminateProcess on the child alone, which orphans its
//            children (a generator's ffmpeg, the server's). The tree is ended with `taskkill /PID <pid> /T /F` instead,
//            right away (a graceful stop of the server happens before, through its admin API: endSessions()).
import { execFileSync as nodeExecFileSync } from 'node:child_process';
import { once } from 'node:events';

/**
 * @param {object} [options]
 * @param {string} [options.platform]  process.platform
 * @param {Function} [options.execFileSync]  child_process.execFileSync (taskkill)
 * @param {Function} [options.kill]  process.kill (POSIX groups)
 * @param {(ms: number) => Promise<void>} [options.grace]  a timer that never keeps the runner alive on its own
 */
export function createStopper({
  platform = process.platform,
  execFileSync = nodeExecFileSync,
  kill = (pid, name) => process.kill(pid, name),
  grace = (ms) => new Promise((resolve) => setTimeout(resolve, ms).unref()),
} = {}) {
  const posix = platform !== 'win32';
  const alive = (child) => child.exitCode === null && child.signalCode === null;

  /** Ends `pid` and every process below it (Windows); never throws (a tree that is already gone is fine). */
  function killTree(pid) {
    try {
      execFileSync('taskkill', ['/PID', String(pid), '/T', '/F'], { stdio: 'ignore', windowsHide: true });
    } catch { /* gone */ }
  }

  /** Signals `child` (its whole process group when it has one); never throws. */
  function signal(child, name) {
    try {
      if (child.ownGroup) kill(-child.pid, name);
      else child.kill(name);
    } catch { /* already gone */ }
  }

  /** Stops `child` and what it started: `name` first (POSIX), SIGKILL after 15 s; on Windows the whole tree at once. */
  async function stop(child, name) {
    if (!child?.pid) return;
    if (alive(child)) {
      const exited = once(child, 'exit').catch(() => {});
      if (!posix) {
        killTree(child.pid);
        await Promise.race([exited, grace(5000)]);
        return;
      }
      signal(child, name);
      await Promise.race([exited, grace(15000)]);
      if (alive(child)) {
        signal(child, 'SIGKILL');
        await Promise.race([exited, grace(2000)]);
      }
    }
    // What the group still holds once its leader is gone (a generator's running ffmpeg after its shell died).
    if (child.ownGroup) {
      try { kill(-child.pid, 'SIGKILL'); } catch { /* the group is empty */ }
    }
  }

  return { posix, signal, stop, killTree };
}

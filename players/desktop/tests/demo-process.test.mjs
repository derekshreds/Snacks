// The demo runner's process stop (scripts/demo-process.mjs), on a mocked platform: on Windows the whole tree goes with
// `taskkill /PID <pid> /T /F` at once — never child.kill(), which there is TerminateProcess on the child alone and would
// orphan the server's playback ffmpeg or a generator's ffmpeg; on POSIX the signal goes to the child's process group,
// SIGKILL follows after the grace, and what the group still holds is killed. No real process is started.
import test from 'node:test';
import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import { createStopper } from '../scripts/demo-process.mjs';

/** A child process stand-in: exits when `exitOn(signal)` says so (or when taskkill ends its tree). */
function fakeChild({ pid = 4321, ownGroup = false, exitOn = () => true } = {}) {
  const child = new EventEmitter();
  Object.assign(child, { pid, ownGroup, exitCode: null, signalCode: null, kills: [] });
  child.exit = (code = null, signal = 'SIGTERM') => {
    if (child.exitCode !== null || child.signalCode !== null) return;
    child.exitCode = code;
    child.signalCode = code === null ? signal : null;
    queueMicrotask(() => child.emit('exit', code, child.signalCode));
  };
  child.kill = (name) => {
    child.kills.push(name);
    if (exitOn(name)) child.exit(null, name);
  };
  return child;
}

function rig(platform, { children = [], taskkillThrows = false } = {}) {
  const execs = [];
  const groupKills = [];
  const stopper = createStopper({
    platform,
    execFileSync: (command, args) => {
      execs.push([command, ...args]);
      if (taskkillThrows) throw Object.assign(Error('not found'), { status: 128 });
      const pid = Number(args[1]);
      for (const child of children) if (child.pid === pid) child.exit(1);
    },
    kill: (pid, name) => {
      groupKills.push([pid, name]);
      const child = children.find((entry) => entry.pid === -pid);
      if (!child) throw Object.assign(Error('ESRCH'), { code: 'ESRCH' });
      child.exit(null, name); // a group member stops on its signal
    },
    grace: () => new Promise((resolve) => setTimeout(resolve, 5)),
  });
  return { stopper, execs, groupKills };
}

test('Windows: the server\'s whole tree goes with taskkill /T /F at once; child.kill() is never used', async () => {
  const server = fakeChild({ pid: 9001 });
  const { stopper, execs } = rig('win32', { children: [server] });
  assert.equal(stopper.posix, false);
  await stopper.stop(server, 'SIGINT');
  assert.deepEqual(execs, [['taskkill', '/PID', '9001', '/T', '/F']]);
  assert.deepEqual(server.kills, [], 'TerminateProcess on the child alone would orphan its ffmpeg');
  assert.equal(server.exitCode, 1);
});

test('Windows: a helper (the media generator) is ended with its tree too; an exited child and a gone tree are fine', async () => {
  const helper = fakeChild({ pid: 77 });
  const { stopper, execs } = rig('win32', { children: [helper] });
  await stopper.stop(helper, 'SIGTERM');
  assert.deepEqual(execs, [['taskkill', '/PID', '77', '/T', '/F']]);
  await stopper.stop(helper, 'SIGTERM');
  assert.equal(execs.length, 1, 'already exited: nothing more to end');

  const vanished = fakeChild({ pid: 78 });
  const gone = rig('win32', { children: [], taskkillThrows: true });
  await assert.doesNotReject(gone.stopper.stop(vanished, 'SIGTERM'), 'taskkill failing (the tree is gone) never throws');
  await assert.doesNotReject(gone.stopper.stop(null, 'SIGTERM'));
  await assert.doesNotReject(gone.stopper.stop({ pid: undefined }, 'SIGTERM'));
});

test('POSIX: the signal goes to the child\'s process group, then the group is swept', async () => {
  const server = fakeChild({ pid: 500, ownGroup: true });
  const { stopper, execs, groupKills } = rig('darwin', { children: [server] });
  assert.equal(stopper.posix, true);
  await stopper.stop(server, 'SIGINT');
  assert.deepEqual(groupKills, [[-500, 'SIGINT'], [-500, 'SIGKILL']], 'SIGINT to the group, then whatever the group still holds');
  assert.deepEqual(execs, [], 'no taskkill on POSIX');
});

test('POSIX: a child that ignores the signal is killed after the grace', async () => {
  const stubborn = fakeChild({ pid: 600, exitOn: (name) => name === 'SIGKILL' });
  const { stopper } = rig('linux', { children: [] });
  await stopper.stop(stubborn, 'SIGTERM');
  assert.deepEqual(stubborn.kills, ['SIGTERM', 'SIGKILL']);
  assert.equal(stubborn.signalCode, 'SIGKILL');
});

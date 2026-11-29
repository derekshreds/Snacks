'use strict';
// The shell's account state against a hint racing a save: the state file's
// atomic write is held open by the case, so a word that arrives WHILE the state is being saved meets exactly what the shell holds
// then. (Its own file: the write is wrapped before auth.cjs reads it.)
const test = require('node:test');
const assert = require('node:assert/strict');
const files = require('../electron/files.cjs');

const write = files.writeFileAtomic;
let gate = null;
const gated = [];
files.writeFileAtomic = async (...args) => {
  if (gate) {
    gated.push(args[0]);
    await gate;
  }
  return write(...args);
};
const { createHarness } = require('./shell-fixtures/harness.cjs');

const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
async function until(probe, label, timeout = 3000) {
  const end = Date.now() + timeout;
  for (;;) {
    if (await probe()) return;
    if (Date.now() > end) throw new Error(`timed out waiting for ${label}`);
    await sleep(10);
  }
}

test('a PIN learnt from the discovery mint\'s 403 pin_required ends the access in the SAME step as it is learnt — a session end\'s hint still on its way (`pinRequired: false`, from before the PIN was set) that passes while the state is being saved cannot undo it (the dead token\'s next 401 asks for the PIN, never a silent mint)', async () => {
  const h = await createHarness();
  try {
    await h.accounts.connect(h.upstream.url);
    await h.accounts.signIn({ username: 'family', password: 'family-password', remember: false });
    const parent = () => h.accounts.getState().profiles.find(p => p.displayName === 'Parent');
    await h.accounts.activate(parent().key);
    const before = h.accounts.context();
    h.upstream.setPin(10, '4321'); // the admin sets a PIN: its tokens deleted, nothing said yet
    h.upstream.accessTokens.clear();
    let release;
    gate = new Promise(resolve => { release = resolve; });
    gated.length = 0;
    const asked = h.call('/api/media/v1/me'); // the 401 → the one discovery mint → 403 pin_required → the PIN learnt, saved
    await until(() => gated.length > 0, 'the learnt PIN being saved');
    h.accounts.noteAccessEnd(before, { tokenRevoked: true, pinRequired: false }, { own: true }); // the late hint passes now
    gate = null;
    release();
    assert.equal((await asked).status, 401);
    assert.equal(parent().hasPin, true, 'the PIN the 403 taught stays (the hint spoke for an access that had ended)');
    const events = h.events.filter(e => e.type === 'auth-required');
    assert.equal(events.length, 1, 'the PIN pad asked once');
  } finally {
    gate = null;
    await h.close();
  }
});

// The demo player's first preferences (scripts/demo-prefs.mjs): a new demo profile starts with "Previews on Home" off
// (the demo's clips are synthetic colour fields); a profile that already has preferences is never touched.
import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, readFile, writeFile, stat, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { seedPlayerPrefs, PREVIEWS_NOTE } from '../scripts/demo-prefs.mjs';

test('a new demo profile starts with previews off (0600); an existing one keeps its own choice', async () => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'snacks-demo-prefs-'));
  try {
    assert.equal(await seedPlayerPrefs(dir), true);
    const file = path.join(dir, 'preferences.json');
    assert.deepEqual(JSON.parse(await readFile(file, 'utf8')), { version: 1, device: { homePreviews: 'off' }, profiles: {} });
    if (process.platform !== 'win32') assert.equal((await stat(file)).mode & 0o777, 0o600);
    await writeFile(file, JSON.stringify({ version: 1, device: { homePreviews: 'on', tvMode: true }, profiles: {} }));
    assert.equal(await seedPlayerPrefs(dir), false, 'already has preferences');
    assert.equal(JSON.parse(await readFile(file, 'utf8')).device.homePreviews, 'on', 'the owner\'s choice stays');
    assert.match(PREVIEWS_NOTE, /Settings › Interface › Previews on Home/);
  } finally {
    await rm(dir, { recursive: true, force: true });
  }
});

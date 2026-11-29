// The demo player's first preferences (scripts/demo.mjs, demo-only).
//
// Every demo film is a synthetic picture (generated colour fields, never footage: demo/media-plan.json), so the server's
// motion previews of them are abstract clips that have nothing to do with the title: at Taste the real key art would
// dissolve into a colour field while the panel steps back, taking decision information away. A new demo profile
// therefore starts with "Previews on Home" off; Settings › Interface turns them on to see the motion. A profile that
// already exists keeps whatever its owner chose.
import { writeFile, chmod } from 'node:fs/promises';
import path from 'node:path';

export const PREVIEWS_NOTE = 'Previews on Home start off in the demo: its clips are synthetic colour fields, not the titles\' pictures. Settings › Interface › Previews on Home turns them on.';

/** Writes `playerDir/preferences.json` with previews off unless the player profile already has preferences. */
export async function seedPlayerPrefs(playerDir) {
  const file = path.join(playerDir, 'preferences.json');
  const body = JSON.stringify({ version: 1, device: { homePreviews: 'off' }, profiles: {} });
  try {
    await writeFile(file, body, { mode: 0o600, flag: 'wx' }); // never over an existing file
  } catch (error) {
    if (error?.code === 'EEXIST') return false;
    throw error;
  }
  await chmod(file, 0o600);
  return true;
}

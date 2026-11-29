// The test tiers. Both are required before a merge:
//   npm run check          fast: the unit and shell tests, and the real-Electron app-shell, focus-engine and home-stage files
//   npm run check:player   the player's real-Electron files against the in-process fake of the media API
//   npm test               both
// Files run longest first (a long file started last decides the wall time), as many at once as free memory allows (each
// real-Electron file runs one app: its peak, measured with every file run alone, is 0.62–1.16 GB — so a lane is counted
// at the largest peak plus a margin: scripts/test-lanes.mjs, LANE_GB, at least one lane);
// SNACKS_TEST_CONCURRENCY overrides. No case is trimmed for time here.
import { spawnSync } from 'node:child_process';
import { readdirSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { LANE_GB, freeGiB, lanesFor } from './test-lanes.mjs';

const root = fileURLToPath(new URL('..', import.meta.url));
const tier = process.argv[2] ?? 'all';

// Seconds each file took alone (on the development Mac at load 1.2–2.5: every player file and home-stage; the other
// fast-tier Electron files from an earlier run; master, signout, kid and subtitles re-measured later: 90.3, 81.5, 36.5
// and 31.6 s); unknown files count as 30 s. Only the order uses it.
const WEIGHT = {
  'tests/player-capacity-electron.test.mjs': 79, 'tests/player-stall-electron.test.mjs': 70, 'tests/player-preparing-electron.test.mjs': 64,
  'tests/player-ended-electron.test.mjs': 64, 'tests/player-cap-electron.test.mjs': 64, 'tests/player-contract-electron.test.mjs': 61,
  'tests/player-meter-electron.test.mjs': 56, 'tests/player-noencoder-electron.test.mjs': 53, 'tests/player-wiring-electron.test.mjs': 53,
  'tests/player-saves-electron.test.mjs': 50, 'tests/player-holes-electron.test.mjs': 47, 'tests/player-session-electron.test.mjs': 45,
  'tests/player-master-electron.test.mjs': 90, 'tests/player-recreate-electron.test.mjs': 31, 'tests/player-subtitles-electron.test.mjs': 32,
  'tests/player-kid-electron.test.mjs': 37, 'tests/player-access-electron.test.mjs': 30, 'tests/player-signout-electron.test.mjs': 82,
  'tests/app-shell-electron.test.mjs': 35, 'tests/focus-engine-electron.test.mjs': 25,
  'tests/home-stage-electron.test.mjs': 32, 'tests/banner-electron.test.mjs': 30, 'tests/shell-trailer.test.cjs': 10, 'tests/proxy-upstream.test.cjs': 8,
};

const list = (dir, test) => readdirSync(path.join(root, dir)).filter(test).map((name) => `${dir}/${name}`);
const player = list('tests', (name) => /^player-.*-electron\.test\.mjs$/.test(name));
const fast = [
  ...list('tests', (name) => /\.test\.(cjs|mjs)$/.test(name) && !player.includes(`tests/${name}`)),
  ...list('tests/renderer', (name) => /\.test\.mjs$/.test(name)),
  ...list('tests/ui', (name) => /\.test\.mjs$/.test(name)), // the live UI suite: skipped unless SNACKS_TEST_SERVER is set
];
const files = { fast, player, all: [...fast, ...player] }[tier];
if (!files) {
  console.error(`unknown tier ${tier} (fast | player | all)`);
  process.exit(2);
}
files.sort((a, b) => (WEIGHT[b] ?? (b.includes('-electron') ? 30 : 1)) - (WEIGHT[a] ?? (a.includes('-electron') ? 30 : 1)));

// Free memory, not cores, bounds the real-Electron files that can run at once: scripts/test-lanes.mjs (at least one lane, at
// most the cores less one; a lane is the largest measured peak plus 10 %: a floor of two lanes would start two ~1.1 GB
// apps below 2.24 GB free, and a 1.12 GB lane would sit under the 1,157 MB peak measured).
const freeGb = freeGiB();
const cores = Math.max(2, (os.availableParallelism?.() ?? os.cpus().length) - 1);
const concurrency = lanesFor({ freeGb, cores, override: process.env.SNACKS_TEST_CONCURRENCY });
console.log(`tests: ${tier}, ${files.length} files, --test-concurrency=${concurrency} (free memory ${freeGb.toFixed(1)} GB, ${LANE_GB} GB a lane)`);
const result = spawnSync(process.execPath, ['--test', `--test-concurrency=${concurrency}`, ...files], { cwd: root, stdio: 'inherit' });
process.exit(result.status ?? 1);

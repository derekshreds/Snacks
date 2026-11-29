// How many real-Electron test files run at once (scripts/test-tier.mjs).
// Free memory, not cores, bounds them: each real-Electron file runs one app, and a lane is counted at the largest peak
// measured for one file alone — 1,157 MB (the subtitles file; 21 files measured alone: 615–1,157 MB, mean 971)
// — plus a 10 % margin, rounded up: 1.25 GB. At most the cores less one; at least ONE (two ~1.1 GB apps with less than
// 2.5 GB free drove an 8 GB Mac into swap — the old floor of two started them below 2.24 GB). SNACKS_TEST_CONCURRENCY
// overrides. The rule and the memory reading take their inputs, so tests/test-lanes.test.mjs runs them as the tier does.
import { spawnSync } from 'node:child_process';
import os from 'node:os';

export const LANE_GB = 1.25;

/** Free memory in GiB. macOS counts reclaimable memory as used in os.freemem(): its own free percentage (memory_pressure)
 *  says what is free. */
export function freeGiB({
  platform = process.platform,
  memoryPressure = () => spawnSync('memory_pressure', ['-Q'], { encoding: 'utf8' }).stdout ?? '',
  totalmem = () => os.totalmem(),
  freemem = () => os.freemem(),
} = {}) {
  if (platform === 'darwin') {
    const percent = Number(/free percentage:\s*(\d+)%/.exec(memoryPressure())?.[1]);
    if (Number.isFinite(percent)) return (totalmem() * percent) / 100 / 1024 ** 3;
  }
  return freemem() / 1024 ** 3;
}

/** `freeGb`: free memory (GiB); `cores`: the cores less one (at least 2, as test-tier counts them); `override`: the env value. */
export function lanesFor({ freeGb, cores, override = undefined } = {}) {
  return Number(override) || Math.max(1, Math.min(cores, Math.floor(freeGb / LANE_GB)));
}

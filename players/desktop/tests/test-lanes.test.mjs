// The test tiers' lane rule (scripts/test-lanes.mjs).
import test from 'node:test';
import assert from 'node:assert/strict';
import { LANE_GB, freeGiB, lanesFor } from '../scripts/test-lanes.mjs';

test('the lane rule: a lane is the largest measured peak (1,157 MB) plus a margin; free memory decides, never fewer than ONE lane (two ~1.1 GB apps below 2.5 GB free swap an 8 GB Mac), never more than the cores less one; SNACKS_TEST_CONCURRENCY overrides', () => {
  assert.ok(LANE_GB * 1024 >= 1157 * 1.1 - 1e-9, `a lane (${LANE_GB} GB) is at least the 1,157 MB peak + 10 %`);
  assert.equal(lanesFor({ freeGb: 0.6, cores: 7 }), 1, 'little free memory: one lane, not two');
  assert.equal(lanesFor({ freeGb: 2.2, cores: 7 }), 1, 'below two lanes\' worth: one');
  assert.equal(lanesFor({ freeGb: 2.5, cores: 7 }), 2);
  assert.equal(lanesFor({ freeGb: 4.6, cores: 7 }), 3, '4.6 GB free (this Mac at 56 %): three 1.25 GB lanes');
  assert.equal(lanesFor({ freeGb: 5.0, cores: 7 }), 4);
  assert.equal(lanesFor({ freeGb: 64, cores: 7 }), 7, 'at most the cores less one');
  assert.equal(lanesFor({ freeGb: 0.6, cores: 7, override: '3' }), 3, 'the override wins');
  assert.equal(lanesFor({ freeGb: 4.6, cores: 7, override: '' }), 3, 'an empty override: the rule');
});

test('free memory as the tier reads it: macOS\'s own free percentage (memory_pressure) of the total, in GiB — not os.freemem(), which counts reclaimable memory as used; elsewhere os.freemem()', () => {
  const GiB = 1024 ** 3;
  const mac = (percent) => freeGiB({ platform: 'darwin', memoryPressure: () => `System-wide memory free percentage: ${percent}%\n`, totalmem: () => 8 * GiB, freemem: () => 0.3 * GiB });
  assert.equal(mac(50), 4, '50 % of 8 GiB');
  assert.equal(lanesFor({ freeGb: mac(50), cores: 7 }), 3);
  assert.equal(lanesFor({ freeGb: mac(20), cores: 7 }), 1, '20 % of 8 GiB (1.6 GiB): one lane');
  assert.equal(freeGiB({ platform: 'darwin', memoryPressure: () => 'no such line', totalmem: () => 8 * GiB, freemem: () => 2 * GiB }), 2, 'unreadable: os.freemem()');
  assert.equal(freeGiB({ platform: 'linux', memoryPressure: () => { throw new Error('not here'); }, totalmem: () => 8 * GiB, freemem: () => 3 * GiB }), 3);
});

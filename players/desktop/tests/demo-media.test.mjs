// The demo media generator (scripts/demo-media.mjs, demo-only) never deletes through a link: a linked .demo, .demo/media,
// .demo/cache or .demo/cache/matrix is refused before anything is read, written or deleted there — on its own
// (`node scripts/demo-media.mjs --force`) as under scripts/demo.mjs. Temporary folders only; no ffmpeg runs.
// The plan (demo/media-plan.json) gives every film and episode a moving 1080p-or-larger picture of at least 60 s (a motion
// preview needs one), through a recipe the generator knows; the ffmpeg arguments are checked without running them.
import test, { after } from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, readdir, rm, symlink, writeFile, access } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { prepareMedia, motionSpec, motionSteps, motionVideo, RECIPES } from '../scripts/demo-media.mjs';
import { readFile } from 'node:fs/promises';

const root = fileURLToPath(new URL('..', import.meta.url));      // reads demo/media-plan.json and demo/fixtures/music.json only
const scratch = await mkdtemp(path.join(os.tmpdir(), 'snacks-demo-media-'));
after(() => rm(scratch, { recursive: true, force: true }));

const exists = file => access(file).then(() => true, () => false);
let serial = 0;

/** A decoy folder holding media/Movies/keep.txt and cache/matrix/keep.txt, and a fresh place for a .demo. */
async function layout() {
  const base = path.join(scratch, `case-${++serial}`);
  const decoy = path.join(base, 'decoy');
  for (const folder of ['media/Movies', 'cache/matrix']) {
    await mkdir(path.join(decoy, folder), { recursive: true });
    await writeFile(path.join(decoy, folder, 'keep.txt'), 'not the demo\'s\n');
  }
  return { base, decoy, demo: path.join(base, '.demo') };
}

/** Runs prepareMedia with --force semantics and returns the error it ends with (nothing can be generated here). */
const run = demo => prepareMedia({
  root, demo, force: true, env: {}, log: () => {},
  ffmpeg: path.join(scratch, 'no-ffmpeg'), snacksRepo: path.join(scratch, 'no-snacks'),
}).then(() => assert.fail('prepareMedia cannot finish without a generator'), error => error);

async function assertDecoyIntact(decoy) {
  assert.equal(await exists(path.join(decoy, 'media', 'Movies', 'keep.txt')), true, 'the decoy media survives');
  assert.equal(await exists(path.join(decoy, 'cache', 'matrix', 'keep.txt')), true, 'the decoy matrix survives');
}

test('a linked .demo is refused and its target is left alone', async () => {
  const { decoy, demo } = await layout();
  await symlink(decoy, demo, 'dir');
  const error = await run(demo);
  await assertDecoyIntact(decoy);
  assert.match(error.message, /must be a real folder, not a link/);
  assert.deepEqual((await readdir(decoy)).sort(), ['cache', 'media'], 'nothing was written into it either');
});

for (const linked of [['media'], ['cache'], ['cache', 'matrix']]) {
  test(`a linked .demo/${linked.join('/')} is refused and its target is left alone`, async () => {
    const { decoy, demo } = await layout();
    await mkdir(path.join(demo, ...linked.slice(0, -1)), { recursive: true });
    await symlink(path.join(decoy, ...linked), path.join(demo, ...linked), 'dir');
    const error = await run(demo);
    await assertDecoyIntact(decoy);
    assert.match(error.message, new RegExp(`\\.demo/${linked.join('/')} must be a real folder inside \\.demo, not a link`));
  });
}

test('real folders pass the check: --force clears the demo\'s own media and its whole cache (matrix and motion)', async () => {
  const { decoy, demo } = await layout();
  for (const folder of ['media/Movies', 'cache/matrix', 'cache/motion']) {
    await mkdir(path.join(demo, folder), { recursive: true });
    await writeFile(path.join(demo, folder, 'stale.txt'), 'an older plan\n');
  }
  // Past the guard it deletes both, then stops where the playback matrix generator would run (there is none here).
  assert.match((await run(demo)).message, /playback media generator is missing/);
  assert.equal(await exists(path.join(demo, 'media', 'Movies', 'stale.txt')), false);
  assert.equal(await exists(path.join(demo, 'cache', 'matrix', 'stale.txt')), false);
  assert.equal(await exists(path.join(demo, 'cache', 'motion', 'stale.txt')), false, 'an interrupted older plan\'s intermediates go too');
  await assertDecoyIntact(decoy);
});

const plan = JSON.parse(await readFile(path.join(root, 'demo', 'media-plan.json'), 'utf8'));
const MIN_HEIGHT = { 'hdr10-2160p': 2160 };

test('every film and episode has a moving picture of at least 60 s (version 3 of the plan)', () => {
  assert.ok(plan.version >= 3, 'the version moved, so an older .demo/media is made again');
  for (const entry of [...plan.movies, ...plan.episodes]) {
    const spec = motionSpec(entry, plan.looks);
    const name = entry.title ?? entry.path;
    assert.ok(spec.seconds >= 60, `${name}: ${spec.seconds} s`);
    assert.ok(Object.hasOwn(RECIPES, spec.recipe), `${name}: ${spec.recipe}`);
    // Every recipe draws the 1920×1080 field (the HDR one scales it to 2160p, the anamorphic one to 1440×1080 at 4:3).
    const steps = motionSteps({ entry, target: '/out/x.mkv', title: name, looks: plan.looks, matrix: '/matrix', cache: '/cache' });
    const args = steps.flatMap((step) => step.args).join(' ');
    assert.match(args, /gradients=s=960x540/, `${name}: generated colour fields`);
    assert.match(args, /scale=1920:1080/, `${name}: drawn at 1080p`);
    if (MIN_HEIGHT[spec.recipe]) assert.match(args, /scale=3840:2160/);
    assert.doesNotMatch(args, /testsrc|http|https/, `${name}: no test pattern, nothing downloaded`);
  }
  const long = plan.movies.find((entry) => entry.title === 'Spirited Away');
  assert.equal(motionSpec(long, plan.looks).seconds, 125 * 60, 'a full-length film keeps its realistic "ends at"');
});

test('recipes keep each film\'s playback case', () => {
  const steps = (title) => {
    const entry = plan.movies.find((movie) => movie.title === title);
    return motionSteps({ entry, target: `/out/${title}.mkv`, title, looks: plan.looks, matrix: '/matrix', cache: '/cache' }).map((step) => step.args.join(' '));
  };
  assert.match(steps('Dune: Part Two').at(-1), /-map 0:v -map 1 -map -1:v -map_chapters 1 -c copy/, 'the matrix file\'s audio, subtitles and chapters stay');
  assert.match(steps('Dune: Part Two')[0], /-force_key_frames 5\.078,/, 'Alpha\'s irregular keyframes');
  assert.match(steps('Blade Runner 2049').join(' '), /smpte2084.*main10.*eac3/s, 'HDR10 + E-AC-3');
  assert.match(steps('Mad Max: Fury Road')[0], /r=120000\/1001/);
  assert.match(steps('Arrival').at(-1), /-output_ts_offset 1\.4/);
  assert.match(steps('The Grand Budapest Hotel')[0], /setsar=4\/3.*-c:a ac3/s);
  assert.match(steps('Everything Everywhere All at Once')[0], /fps=30.*-fps_mode vfr/s);
  assert.match(steps('Spider-Man: Across the Spider-Verse')[0], /libx265/);
  assert.match(steps('Spirited Away').at(-1), /-stream_loop -1 .* -c copy -t 7500/);
});

test('motionVideo: palette, shape and length come from the look; a bad look is refused', () => {
  const { inputs, graph } = motionVideo({ look: { palette: ['#112233', '#445566', '#778899', '#AABBCC'], gradient: 'spiral' }, seed: 5, seconds: 61 });
  assert.match(inputs.join(' '), /c0=0x112233:c1=0x445566:c2=0x778899:c3=0xAABBCC:type=spiral/);
  assert.match(graph, /trim=duration=61/);
  assert.throws(() => motionSpec({ title: 'X', motion: { look: 'none', seconds: 90 } }, plan.looks), /unknown look/);
  assert.throws(() => motionSpec({ title: 'X', motion: { look: 'dune', seconds: 30 } }, plan.looks), /at least 60 s/);
  assert.throws(() => motionSpec({ title: 'X', motion: { look: 'dune', seconds: 90, recipe: 'vhs' } }, plan.looks), /unknown recipe/);
  assert.throws(() => motionSpec({ title: 'X' }, plan.looks), /needs a "motion" picture/);
});

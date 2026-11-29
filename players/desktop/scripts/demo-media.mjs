// Generates the demo's synthetic media into .demo/media from demo/media-plan.json. Nothing is downloaded and no film,
// episode or recording is used:
//
//   Movies/, TV/   a moving 1080p (or larger) picture for every film and episode, made from generated colour fields in
//                  the title's own "look" (two drifting gradients and soft cellular light, see motionVideo()), at least
//                  60 s long so the server can cut a motion preview from it. Each film's `recipe` gives it the playback
//                  case it exercises (Direct Play, HEVC open GOP, HDR10, VFR, 119.88 fps, an edit list, anamorphic, and
//                  two re-muxes of the Snacks playback matrix — Snacks/e2e/generate-playback-media.sh — whose audio,
//                  subtitles and chapters are kept under the moving picture); a few run as long as the real title
//                  (`minutes`, a repeated clip), so "ends at" and time left read like a real film or episode
//   Music/         three quiet generated tones per fixture album, tagged, with the album's cover embedded
//
// `node scripts/demo-media.mjs [--force]` runs it on its own; scripts/demo.mjs calls prepareMedia(). Outputs are written
// to `.partial` files and renamed; a set is recorded in .demo/media/.demo-media.json (marked complete at the end) and
// reused until media-plan.json's version, the plan or the album list changes. Then — and with `--force` /
// `--refresh-media` — the whole folder is generated again from scratch (files of an older plan are never kept). An
// interrupted run of the same plan resumes where it stopped. The matrix and the intermediate clips are made in
// .demo/cache and deleted once the fixture-named files exist. ffmpeg runs at low priority (nice 10), each helper in its
// own process group. Nothing is deleted through a link: .demo, .demo/media, .demo/cache and .demo/cache/matrix must be
// real folders inside .demo (checked before every delete, whether run on its own or by demo.mjs).
import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { access, copyFile, lstat, mkdir, readFile, readdir, realpath, rename, rm, stat, utimes, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const MARKER = '.demo-media.json';
const BACKDATE = new Date('2024-01-01T00:00:00Z');    // the scanner holds back files modified in the last 30 minutes
const SAFE_NAME = /[/\\:?*"<>|]/g;

const exists = file => access(file).then(() => true, () => false);

/**
 * Refuses to work through a link: `demo` (the .demo folder) must be a real folder whose last component is not a link, and
 * each of .demo/media, .demo/cache and .demo/cache/matrix that exists must be a real folder resolving inside it — a linked
 * one would have its target's files deleted. Missing folders are fine (they are created as plain folders).
 * @param {string} demo  the isolated .demo folder
 */
export async function assertDemoMediaFolders(demo) {
  const info = await lstat(demo).catch(() => null);
  if (!info) return;
  if (info.isSymbolicLink() || !info.isDirectory()) throw Error(`${demo} must be a real folder, not a link. Remove it and run again.`);
  const real = await realpath(demo);
  for (const parts of [['media'], ['cache'], ['cache', 'matrix']]) {
    const folder = path.join(demo, ...parts);
    const entry = await lstat(folder).catch(() => null);
    if (!entry) continue;
    if (entry.isSymbolicLink() || !entry.isDirectory()) throw Error(`.demo/${parts.join('/')} must be a real folder inside .demo, not a link. Remove it and run again.`);
    if (!(await realpath(folder)).startsWith(real + path.sep)) throw Error(`.demo/${parts.join('/')} resolves outside .demo.`);
  }
}

/** Deletes .demo/`parts` after checking that neither .demo nor anything on the way is a link. */
async function removeInDemo(demo, ...parts) {
  await assertDemoMediaFolders(demo);
  await rm(path.join(demo, ...parts), { recursive: true, force: true });
}

/**
 * Prepares .demo/media (idempotent).
 * @param {object} options
 * @param {string} options.root         the SnacksPlayer folder
 * @param {string} options.demo         the isolated .demo folder
 * @param {string} options.ffmpeg       ffmpeg with libx264, libx265, aac, ac3, eac3 and flac
 * @param {string} options.snacksRepo   the Snacks checkout (its e2e/generate-playback-media.sh makes the matrix)
 * @param {Record<string,string>} options.env   environment for child processes
 * @param {(child: import('node:child_process').ChildProcess) => () => void} [options.track]  registers a child for shutdown
 * @param {boolean} [options.force]     regenerate even when the marker matches
 * @param {(line: string) => void} [options.log]
 * @returns {Promise<{movies: number, episodes: number, tracks: number, reused: boolean}>}
 */
export async function prepareMedia({ root, demo, ffmpeg, snacksRepo, env, track = () => () => {}, force = false, log = console.log }) {
  await assertDemoMediaFolders(demo);    // before anything is read, written or deleted there (and again before each delete)
  const plan = JSON.parse(await readFile(path.join(root, 'demo', 'media-plan.json'), 'utf8'));
  const albums = JSON.parse(await readFile(path.join(root, 'demo', 'fixtures', 'music.json'), 'utf8'));
  const media = path.join(demo, 'media');
  const matrix = path.join(demo, 'cache', 'matrix');
  const tracks = albums.flatMap((album, albumIndex) => album.tracks.slice(0, plan.albumTracksPerAlbum)
    .map(trackInfo => ({ album, albumIndex, track: trackInfo })));
  const planHash = createHash('sha256').update(JSON.stringify({ plan, tracks: tracks.map(t => [t.album.releaseGroupId, t.track.title]) })).digest('hex');
  const expected = [
    ...plan.movies.map(movie => path.join(media, 'Movies', movie.path)),
    ...plan.episodes.map(episode => path.join(media, 'TV', episode.path)),
    ...tracks.map(entry => musicPath(media, entry)),
  ];

  const marker = path.join(media, MARKER);
  const previous = await readFile(marker, 'utf8').then(JSON.parse, () => null);
  const samePlan = previous?.version === plan.version && previous?.planHash === planHash;
  if (!force && samePlan && previous?.complete !== false && (await Promise.all(expected.map(exists))).every(Boolean)) {
    return { movies: plan.movies.length, episodes: plan.episodes.length, tracks: tracks.length, reused: true };
  }
  // A new plan (version, plan or albums changed), media made before markers existed, or --force: nothing old is reused —
  // `output()` skips every target that exists, so stale files would otherwise survive any change of the plan. That holds
  // for the whole cache too: an interrupted run of an older plan leaves its intermediates in cache/motion (loop, video,
  // pass 1, base), which the new plan would otherwise pick up with the old look, seed or length.
  if (force || !samePlan) {
    if (await exists(media)) log(force ? 'Regenerating the synthetic demo media.' : 'The demo media plan changed: generating the media again.');
    await removeInDemo(demo, 'media');
    await removeInDemo(demo, 'cache');
  }
  await mkdir(media, { recursive: true });
  // In progress: an interrupted run of this plan resumes (finished outputs are whole: written as .partial, then renamed).
  await writeFile(marker, JSON.stringify({ version: plan.version, planHash, complete: false }, null, 1) + '\n');
  log(`Generating synthetic demo media in ${path.relative(root, media)} (a few minutes the first time).`);

  const runFfmpeg = args => run(lowPriority([ffmpeg, '-hide_banner', '-nostdin', '-loglevel', 'error', '-y', ...args]), env, track);
  const output = async (target, args) => {
    if (await exists(target)) return;
    await mkdir(path.dirname(target), { recursive: true });
    const partial = target.replace(/(\.[^.]+)$/, '.partial$1');
    await rm(partial, { force: true });
    try {
      await runFfmpeg([...args, partial]);
      await rename(partial, target);
    } finally {
      await rm(partial, { force: true });
    }
  };

  // 1. The playback matrix (only when a fixture file still has to be made from it: the `replace-video` films keep its
  //    audio, subtitles and chapters).
  const fromMatrix = [...plan.movies, ...plan.episodes].filter(entry => entry.from);
  const missingFromMatrix = [];
  for (const entry of fromMatrix) {
    const target = path.join(media, entry.episode ? 'TV' : 'Movies', entry.path);
    if (!(await exists(target))) missingFromMatrix.push(entry);
  }
  if (missingFromMatrix.length) {
    const generator = path.join(snacksRepo, 'e2e', 'generate-playback-media.sh');
    if (!(await exists(generator))) throw Error(`The playback media generator is missing: ${generator}. Set SNACKS_SERVER_PROJECT to your Snacks checkout.`);
    log('Playback matrix (Snacks/e2e/generate-playback-media.sh) …');
    await run(lowPriority(['bash', generator, matrix]), { ...env, FFMPEG: ffmpeg, ONLY: plan.matrixGroups.join(' ') }, track);
  }

  // 2. Films and episodes: the moving picture in the title's look, through its recipe (intermediate clips in .demo/cache).
  const clips = path.join(demo, 'cache', 'motion');
  const make = async (entry, target, title) => {
    if (await exists(target)) return;
    for (const step of motionSteps({ entry, target, title, looks: plan.looks, matrix, cache: clips })) await output(step.target, step.args);
  };
  for (const entry of plan.movies) {
    await make(entry, path.join(media, 'Movies', entry.path), entry.title);
    for (const [from, to] of Object.entries(entry.sidecars || {})) {
      const sidecar = path.join(media, 'Movies', to);
      if (!(await exists(sidecar))) await copyFile(path.join(matrix, from), sidecar);
    }
    log(`  movie   ${entry.title}`);
  }
  for (const entry of plan.episodes) {
    const title = `${entry.show} S${String(entry.season).padStart(2, '0')}E${String(entry.episode).padStart(2, '0')}`;
    await make(entry, path.join(media, 'TV', entry.path), title);
    log(`  episode ${title}`);
  }

  // 3. Albums: quiet two-tone chords (20 s), fixture tags, the fixture cover as attached picture.
  for (const entry of tracks) {
    const { album, albumIndex, track: info } = entry;
    const frequency = (130.81 * 2 ** (((albumIndex * 3 + info.trackNumber) % 12) / 12)).toFixed(2);
    await output(musicPath(media, entry), [
      '-f', 'lavfi', '-i', `aevalsrc=0.05*sin(2*PI*${frequency}*t)+0.03*sin(2*PI*${frequency}*1.5*t):s=44100:d=20`,
      '-i', path.join(root, 'demo', album.coverFile),
      '-map', '0:a', '-map', '1:v', '-af', 'afade=t=in:st=0:d=1,afade=t=out:st=18:d=2',
      '-c:a', 'flac', '-c:v', 'mjpeg', '-disposition:v', 'attached_pic',
      '-metadata', `title=${info.title}`, '-metadata', `artist=${album.artist}`, '-metadata', `album_artist=${album.artist}`,
      '-metadata', `album=${album.album}`, '-metadata', `date=${album.year}`,
      '-metadata', `track=${info.trackNumber}/${plan.albumTracksPerAlbum}`, '-metadata', `disc=${info.discNumber || 1}`,
      '-metadata', `genre=${album.genres?.[0] || 'Demo'}`,
      '-metadata', 'comment=Synthetic demo audio; not the named recording.',
    ]);
  }
  log(`  music   ${albums.length} albums, ${tracks.length} tracks`);

  // 4. Backdate (the scanner defers files modified in the last 30 minutes), drop the matrix, record the set.
  for (const file of expected) await utimes(file, BACKDATE, BACKDATE);
  for (const entry of plan.movies) {
    for (const to of Object.values(entry.sidecars || {})) await utimes(path.join(media, 'Movies', to), BACKDATE, BACKDATE);
  }
  await removeInDemo(demo, 'cache');
  await writeFile(marker, JSON.stringify({ version: plan.version, planHash, complete: true, createdAt: new Date().toISOString() }, null, 1) + '\n');
  const bytes = await folderBytes(media);
  log(`Demo media ready: ${plan.movies.length} movies, ${plan.episodes.length} episodes, ${tracks.length} tracks (${(bytes / 1e6).toFixed(0)} MB).`);
  return { movies: plan.movies.length, episodes: plan.episodes.length, tracks: tracks.length, reused: false };
}

// ── Moving pictures ───────────────────────────────────────────────────────────────────────────────────────────────

/** What each recipe makes (the playback case a film exercises). Episodes use `h264-mkv` unless they name one. */
export const RECIPES = Object.freeze({
  'h264-mkv': '1080p H.264 + AAC in Matroska',
  'h264-mp4': '1080p H.264 + AAC in MP4 with the index first (Direct Play)',
  'replace-video': "the playback matrix file's audio, subtitles and chapters under a 1080p H.264 moving picture",
  'hevc-open-gop': "1080p HEVC 8-bit with x265's default open GOP + AAC",
  'hdr10-2160p': '2160p HEVC Main10 HDR10 (PQ, BT.2020, mastering display + MaxCLL in the container) + E-AC-3 5.1',
  vfr: '1080p H.264 at 24 → 30 → 24 fps (variable frame rate) + AAC',
  hfr: '1080p H.264 at 119.88 fps + AAC in MP4',
  'edit-list': '1080p H.264 with B-frames in MP4, video starting at 1.4 s (an edit list)',
  anamorphic: '1440×1080 H.264, sample aspect 4:3 (displayed 16:9) + AC-3 stereo',
});

const GRADIENTS = new Set(['linear', 'radial', 'circular', 'spiral', 'square']);
const HEX = /^#[0-9A-Fa-f]{6}$/;
const FILM = '24000/1001';
const HDR10 = 'hdr10=1:repeat-headers=1:colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc:'
  + 'master-display=G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)L(10000000,1):max-cll=1000,400:log-level=error';
const X264 = ['-c:v', 'libx264', '-preset', 'veryfast', '-crf', '21', '-profile:v', 'high', '-pix_fmt', 'yuv420p', '-threads', '4'];
const COMMENT = ['-metadata', 'comment=Synthetic demo picture (generated colour fields); not footage from the named title.'];

/** A plan entry's motion settings with its look resolved; throws on anything the generator cannot make. */
export function motionSpec(entry, looks) {
  const motion = entry?.motion;
  const name = entry?.title ?? entry?.path;
  if (!motion) throw Error(`${name}: every film and episode needs a "motion" picture`);
  const look = looks?.[motion.look];
  if (!look) throw Error(`${name}: unknown look "${motion.look}"`);
  if (!Array.isArray(look.palette) || look.palette.length !== 4 || !look.palette.every(color => HEX.test(color))) throw Error(`${motion.look}: a look needs four #RRGGBB colours`);
  if (!GRADIENTS.has(look.gradient)) throw Error(`${motion.look}: unknown gradient "${look.gradient}"`);
  const recipe = motion.recipe ?? 'h264-mkv';
  if (!Object.hasOwn(RECIPES, recipe)) throw Error(`${name}: unknown recipe "${recipe}"`);
  if (recipe === 'replace-video' && !entry.from) throw Error(`${name}: "replace-video" needs a matrix file ("from")`);
  const long = motion.minutes !== undefined;
  if (long && !(Number.isInteger(motion.minutes) && motion.minutes >= 2 && motion.minutes <= 300)) throw Error(`${name}: minutes must be 2–300`);
  if (long && !(recipe === 'h264-mkv' || recipe === 'h264-mp4')) throw Error(`${name}: a full-length title uses h264-mkv or h264-mp4`);
  const seconds = long ? motion.minutes * 60 : motion.seconds;
  if (!(Number.isFinite(seconds) && seconds >= 60 && seconds <= 600 * 30)) throw Error(`${name}: a moving picture is at least 60 s (a motion preview needs one)`);
  const loopSeconds = long ? motion.loopSeconds ?? 180 : null;
  if (long && !(Number.isInteger(loopSeconds) && loopSeconds >= 60 && loopSeconds <= seconds)) throw Error(`${name}: loopSeconds must be 60 s or more`);
  const seed = Number.isInteger(motion.seed) ? motion.seed : 1;
  return { look, recipe, seconds, loopSeconds, seed, keyframes: motion.keyframes ?? null };
}

/**
 * lavfi inputs and a filter graph for the moving picture, labelled [v]: two gradients in the look's palette (one in its
 * own shape, one linear wash), each turning slowly, overlaid, then a soft light of blurred cellular automata drifting over
 * them — generated at 960×540 and scaled up (the picture is soft by nature), BT.709 limited range, square pixels, exactly
 * `seconds` long. `speed` scales the turning per frame (a 119.88 fps picture turns at the 24 fps rate). `calm`: slower
 * and softer (a full-length title: a third of the bits per minute, ≈ 0.5 Mb/s instead of ≈ 3).
 */
export function motionVideo({ look, seed = 1, seconds, rate = FILM, width = 1920, height = 1080, speed = 1, calm = false }) {
  const color = hex => `0x${hex.slice(1).toUpperCase()}`;
  const [c0, c1, c2, c3] = look.palette.map(color);
  const turn = value => (value * speed * (calm ? 0.4 : 1)).toFixed(5);
  const inputs = [
    '-f', 'lavfi', '-i', `gradients=s=960x540:r=${rate}:d=${seconds}:n=4:c0=${c0}:c1=${c1}:c2=${c2}:c3=${c3}:type=${look.gradient}:speed=${turn(0.012)}:seed=${seed}`,
    '-f', 'lavfi', '-i', `gradients=s=960x540:r=${rate}:d=${seconds}:n=2:c0=${c2}:c1=${c3}:type=linear:speed=${turn(0.03)}:seed=${seed + 1}`,
    '-f', 'lavfi', '-i', `life=s=160x90:r=${FILM}:ratio=0.22:mold=20:life_color=0xFFFFFF:death_color=0x000000:mold_color=0x404040:seed=${seed + 2}`,
  ];
  const graph = `[0:v]format=gbrp[base];[1:v]format=gbrp[wash];[2:v]scale=960:540:flags=bicubic,gblur=sigma=${calm ? 30 : 10},format=gbrp[light];`
    + '[base][wash]blend=all_mode=overlay:all_opacity=0.55:shortest=1[field];'
    + `[field][light]blend=all_mode=softlight:all_opacity=0.65:shortest=1,trim=duration=${seconds},`
    + `scale=${width}:${height}:flags=bicubic:out_color_matrix=bt709:out_range=tv,format=yuv420p,setsar=1,`
    + 'setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709:range=tv[v]';
  return { inputs, graph };
}

/** A quiet three-note pad (lavfi), faded in and out, `seconds` long; the notes follow the seed. */
export function motionAudio(seconds, seed = 1) {
  const root = 110 * 2 ** ((seed % 12) / 12);
  const note = ratio => (root * ratio).toFixed(2);
  return `aevalsrc=0.035*sin(2*PI*${note(1)}*t)+0.022*sin(2*PI*${note(1.5)}*t)+0.014*sin(2*PI*${note(2.5)}*t):s=48000:d=${seconds},`
    + `afade=t=in:st=0:d=2,afade=t=out:st=${Math.max(0, seconds - 3)}:d=3`;
}

/**
 * The ffmpeg runs that make one film or episode (each { target, args } without the output path, run in order; an
 * existing target is skipped, so an interrupted run resumes). Intermediate clips go to `cache`.
 * @param {{ entry: object, target: string, title: string, looks: object, matrix: string, cache: string }} options
 */
export function motionSteps({ entry, target, title, looks, matrix, cache }) {
  const spec = motionSpec(entry, looks);
  const { look, recipe, seed } = spec;
  const named = ['-metadata', `title=${title}`, ...COMMENT];
  const clip = suffix => path.join(cache, `${path.basename(target).replace(/\.[^.]+$/, '')}.${suffix}`);
  const audio = seconds => ['-f', 'lavfi', '-i', motionAudio(seconds, seed)];
  const aac = ['-c:a', 'aac', '-b:a', '128k', '-ac', '2'];
  const mp4 = ['-movflags', '+faststart'];
  const gop = (rate = 24) => ['-g', String(rate * 2), '-keyint_min', String(rate)];

  /** Picture + pad with the given encoder arguments (inputs 0–2 the picture, 3 the pad). */
  const picture = (seconds, video, { rate, width, height, speed, calm, filter = '', audioArgs = aac } = {}) => {
    const { inputs, graph } = motionVideo({ look, seed, seconds, rate, width, height, speed, calm });
    return [...inputs, ...audio(seconds), '-filter_complex', filter ? graph.replace(/\[v\]$/, `,${filter}[v]`) : graph,
      '-map', '[v]', '-map', '3:a', '-t', String(seconds), ...video, ...audioArgs];
  };

  if (spec.loopSeconds) {
    // A full-length title: one calm clip of loopSeconds (a third of the bits: a 2 h film stays near 0.5 GB), repeated
    // without re-encoding (whole GOPs, the pad faded at each seam).
    const loop = clip(recipe === 'h264-mp4' ? 'loop.mp4' : 'loop.mkv');
    const lean = [...X264, '-preset', 'medium', '-crf', '28'];
    return [
      { target: loop, args: [...picture(spec.loopSeconds, [...lean, ...gop()], { calm: true }), ...(recipe === 'h264-mp4' ? mp4 : [])] },
      { target, args: ['-stream_loop', '-1', '-i', loop, '-map', '0', '-c', 'copy', '-t', String(spec.seconds), ...named, ...(recipe === 'h264-mp4' ? mp4 : [])] },
    ];
  }
  const seconds = spec.seconds;
  switch (recipe) {
    case 'h264-mkv':
      return [{ target, args: [...picture(seconds, [...X264, ...gop()]), ...named] }];
    case 'h264-mp4':
      return [{ target, args: [...picture(seconds, [...X264, ...gop()]), ...named, ...mp4] }];
    case 'replace-video': {
      // The matrix file's own keyframe plan when it has one (Alpha's irregular GOPs drive the segment planner's cases).
      const keyframes = spec.keyframes ? ['-force_key_frames', spec.keyframes, '-x264-params', 'keyint=250:min-keyint=24:scenecut=40'] : gop();
      const { inputs, graph } = motionVideo({ look, seed, seconds });
      const video = clip('video.mkv');
      return [
        { target: video, args: [...inputs, '-filter_complex', graph, '-map', '[v]', '-t', String(seconds), ...X264, ...keyframes, '-f', 'matroska'] },
        { target, args: ['-i', video, '-i', path.join(matrix, entry.from), '-map', '0:v', '-map', '1', '-map', '-1:v', '-map_chapters', '1',
          '-c', 'copy', ...named] },
      ];
    }
    case 'hevc-open-gop':
      return [{ target, args: [...picture(seconds, ['-c:v', 'libx265', '-preset', 'superfast', '-crf', '24', '-pix_fmt', 'yuv420p',
        '-x265-params', 'keyint=96:min-keyint=24:log-level=error', '-threads', '4']), '-metadata:s:a:0', 'language=eng', ...named] }];
    case 'hdr10-2160p': {
      // Two passes like the matrix's HDR10 file, so Matroska carries the mastering display and MaxCLL like a real remux.
      // SDR white lands at 203 nits (BT.2408 reference white) in PQ.
      const pass1 = clip('pass1.mkv');
      const pq = 'scale=3840:2160:flags=lanczos,zscale=tin=709:min=709:pin=709:rin=limited:t=smpte2084:m=2020_ncl:p=2020:r=limited:npl=203,'
        + 'format=yuv420p10le,setparams=color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc:range=tv';
      const { inputs, graph } = motionVideo({ look, seed, seconds });
      return [
        { target: pass1, args: [...inputs, '-filter_complex', graph.replace(/\[v\]$/, `,${pq}[v]`), '-map', '[v]', '-t', String(seconds),
          '-c:v', 'libx265', '-preset', 'ultrafast', '-x265-params', `${HDR10}:keyint=24`, '-f', 'matroska'] },
        { target, args: ['-i', pass1, ...audio(seconds), '-filter_complex', '[1]pan=5.1|FL=c0|FR=c0|FC=c0|LFE=c0|BL=c0|BR=c0[a]',
          '-map', '0:v', '-map', '[a]', '-c:v', 'libx265', '-preset', 'ultrafast', '-profile:v', 'main10', '-x265-params', `${HDR10}:keyint=120:min-keyint=24`,
          '-c:a', 'eac3', '-b:a', '448k', '-metadata:s:a:0', 'language=eng', ...named] },
      ];
    }
    case 'vfr': {
      // Thirds at 24, 30 and 24 fps in one stream (Matroska keeps each frame's own duration).
      const third = seconds / 3;
      const sections = `split=3[p1][p2][p3];[p1]trim=0:${third},setpts=PTS-STARTPTS[s1];[p2]trim=${third}:${2 * third},setpts=PTS-STARTPTS,fps=30[s2];`
        + `[p3]trim=${2 * third}:${seconds},setpts=PTS-STARTPTS[s3];[s1][s2][s3]concat=n=3:v=1:a=0`;
      return [{ target, args: [...picture(seconds, [...X264, '-g', '48', '-fps_mode', 'vfr'], { filter: sections }), ...named] }];
    }
    case 'hfr':
      return [{ target, args: [...picture(seconds, [...X264, '-g', '240'], { rate: '120000/1001', speed: 0.2 }), ...named, ...mp4] }];
    case 'edit-list': {
      const base = clip('base.mp4');
      return [
        { target: base, args: picture(seconds, [...X264, '-g', '30', '-bf', '2'], { rate: '30000/1001' }) },
        { target, args: ['-i', base, '-map', '0', '-c', 'copy', '-output_ts_offset', '1.4', ...named, ...mp4] },
      ];
    }
    case 'anamorphic':
      return [{ target, args: [...picture(seconds, [...X264, ...gop(30)], { rate: '30000/1001', filter: 'scale=1440:1080:flags=bicubic,setsar=4/3',
        audioArgs: ['-c:a', 'ac3', '-b:a', '192k', '-ac', '2'] }), '-metadata:s:a:0', 'language=eng', ...named] }];
    default:
      throw Error(`${title}: unknown recipe "${recipe}"`);
  }
}

function musicPath(media, { album, track: info }) {
  const safe = value => String(value).replace(SAFE_NAME, '_');
  return path.join(media, 'Music', safe(album.artist), `${safe(album.album)} (${album.year})`,
                   `${String(info.trackNumber).padStart(2, '0')} - ${safe(info.title)}.flac`);
}

function lowPriority(command) {
  return process.platform === 'win32' ? command : ['nice', '-n', '10', ...command];
}

async function folderBytes(folder) {
  let total = 0;
  for (const entry of await readdir(folder, { withFileTypes: true, recursive: true })) {
    if (entry.isFile()) total += (await stat(path.join(entry.parentPath ?? entry.path, entry.name))).size;
  }
  return total;
}

function run([command, ...args], env, track) {
  return new Promise((resolve, reject) => {
    // Its own process group on POSIX: a runner that is stopped ends the helper and what it started (the matrix generator's
    // running ffmpeg) by the group, not only the shell.
    const detached = process.platform !== 'win32';
    const child = spawn(command, args, { stdio: ['ignore', 'inherit', 'inherit'], env, shell: false, detached });
    child.ownGroup = detached;
    const release = track(child);
    const name = path.basename(command === 'nice' ? args[2] : command);
    child.once('error', error => { release(); reject(error); });
    child.once('exit', (code, signal) => { release(); code === 0 ? resolve() : reject(Error(`${name} exited ${code ?? signal}`)); });
  });
}

/**
 * The tools and environment the demo uses (no SNACKS_* or ELECTRON_RUN_AS_NODE variables reach a child).
 * ffmpeg: SNACKS_DEMO_FFMPEG, else the Snacks checkout's bundled electron-app/ffmpeg/ffmpeg, else FFMPEG_PATH, else PATH;
 * ffprobe: the one next to that ffmpeg, else FFPROBE_PATH, else PATH.
 * @param {string} root  the SnacksPlayer folder
 */
export async function resolveTools(root) {
  const serverProject = path.resolve(process.env.SNACKS_SERVER_PROJECT || path.join(root, '..', '..', 'Snacks', 'Snacks.csproj'));
  const snacksRepo = path.dirname(path.dirname(serverProject));
  const executable = name => process.platform === 'win32' ? `${name}.exe` : name;
  const bundled = path.join(snacksRepo, 'electron-app', 'ffmpeg', executable('ffmpeg'));
  const ffmpeg = process.env.SNACKS_DEMO_FFMPEG || (await exists(bundled) ? bundled : process.env.FFMPEG_PATH || 'ffmpeg');
  const sibling = path.join(path.dirname(ffmpeg), executable('ffprobe'));
  const ffprobe = path.isAbsolute(ffmpeg) && await exists(sibling) ? sibling : process.env.FFPROBE_PATH || 'ffprobe';
  const env = Object.fromEntries(Object.entries(process.env)
    .filter(([name]) => !name.startsWith('SNACKS_') && name !== 'ELECTRON_RUN_AS_NODE'));
  return { serverProject, snacksRepo, ffmpeg, ffprobe, env };
}

// ── standalone ────────────────────────────────────────────────────────────────────────────────────────────────────
if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const root = fileURLToPath(new URL('..', import.meta.url));
  const tools = await resolveTools(root);
  // Helpers run in their own process groups: on Ctrl-C (or a stop) end them and what they started.
  const children = new Set();
  const track = child => { children.add(child); return () => children.delete(child); };
  for (const name of ['SIGINT', 'SIGTERM', 'SIGHUP']) {
    process.once(name, () => {
      for (const child of children) { try { process.kill(child.ownGroup ? -child.pid : child.pid, 'SIGKILL'); } catch { /* gone */ } }
      process.exit(130);
    });
  }
  await prepareMedia({ root, demo: path.join(root, '.demo'), ffmpeg: tools.ffmpeg, snacksRepo: tools.snacksRepo,
                       env: tools.env, track, force: process.argv.includes('--force') });
}

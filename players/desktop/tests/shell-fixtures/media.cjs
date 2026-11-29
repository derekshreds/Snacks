'use strict';
// Synthetic media for the real-Electron shell tests, generated once with ffmpeg and cached in a
// temp directory (never committed): a ≥ 100 MB moov-at-end MP4 for Direct Play seek storms and a
// 60 s fMP4 HLS rendition (init.mp4 + {n}.m4s) for hls.js; ensureLadderMedia() adds a ladder of three 180 s renditions
// of one picture with one segmentation (640×360, 426×240, 256×144; 2 s segments, a key frame at each) for the media API
// fake's ladder titles (a session whose rungs are really different renditions, long enough
// that hls.js keeps loading — its buffer goal is 60 s — so Auto can change rungs while it plays).

const { spawnSync } = require('node:child_process');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');

const CACHE = process.env.SNACKS_PLAYER_TEST_MEDIA_DIR || path.join(os.tmpdir(), 'snacks-player-test-media-v1');

function findFfmpeg() {
  for (const candidate of [process.env.FFMPEG, 'ffmpeg', '/opt/homebrew/bin/ffmpeg', '/usr/local/bin/ffmpeg', '/usr/bin/ffmpeg']) {
    if (!candidate) continue;
    const probe = spawnSync(candidate, ['-version'], { stdio: 'ignore' });
    if (probe.status === 0) return candidate;
  }
  return null;
}

function run(ffmpeg, args) {
  const result = spawnSync(ffmpeg, ['-v', 'error', '-y', ...args], { stdio: ['ignore', 'ignore', 'pipe'] });
  if (result.status !== 0) throw new Error(`ffmpeg failed: ${String(result.stderr).slice(0, 400)}`);
}

// Returns { bigMp4, hlsDir } or null when ffmpeg is unavailable.
function ensureTestMedia() {
  const bigOverride = process.env.SNACKS_PLAYER_TEST_BIG_MP4;
  const bigMp4 = bigOverride || path.join(CACHE, 'big.mp4');
  const hlsDir = path.join(CACHE, 'hls');
  const haveBig = fs.existsSync(bigMp4) && fs.statSync(bigMp4).size >= 100 * 1024 * 1024;
  const haveHls = fs.existsSync(path.join(hlsDir, 'index.m3u8')) && fs.existsSync(path.join(hlsDir, 'init.mp4'));
  if (haveBig && haveHls) return { bigMp4, hlsDir };
  const ffmpeg = findFfmpeg();
  if (!ffmpeg) return null;
  fs.mkdirSync(hlsDir, { recursive: true });
  if (!haveBig) {
    // Noise keeps the bitrate high: 60 s ≈ 120 MB. The default mp4 muxer writes moov at the end.
    const temporary = `${bigMp4}.${process.pid}.tmp.mp4`;
    run(ffmpeg, ['-f', 'lavfi', '-i', 'testsrc2=size=1280x720:rate=30', '-f', 'lavfi', '-i', 'sine=frequency=440:sample_rate=48000',
      '-t', '60', '-vf', 'noise=alls=40:allf=t', '-c:v', 'libx264', '-preset', 'ultrafast', '-b:v', '16M', '-maxrate', '16M',
      '-bufsize', '32M', '-g', '60', '-pix_fmt', 'yuv420p', '-c:a', 'aac', '-b:a', '128k', temporary]);
    fs.renameSync(temporary, bigMp4);
  }
  if (!haveHls) {
    run(ffmpeg, ['-f', 'lavfi', '-i', 'testsrc2=size=640x360:rate=30', '-f', 'lavfi', '-i', 'sine=frequency=330:sample_rate=48000',
      '-t', '60', '-c:v', 'libx264', '-preset', 'veryfast', '-b:v', '1500k', '-g', '60', '-keyint_min', '60', '-sc_threshold', '0',
      '-pix_fmt', 'yuv420p', '-c:a', 'aac', '-b:a', '96k', '-f', 'hls', '-hls_time', '2', '-hls_playlist_type', 'vod',
      '-hls_segment_type', 'fmp4', '-hls_fmp4_init_filename', 'init.mp4', '-hls_segment_filename', path.join(hlsDir, '%d.m4s'),
      path.join(hlsDir, 'index.m3u8')]);
  }
  return { bigMp4, hlsDir };
}

const LADDER = [['ladder-360', '640x360', '1500k'], ['ladder-240', '426x240', '600k'], ['ladder-144', '256x144', '250k']];
const LADDER_SECONDS = 180;

/** { '360': dir, '240': dir, '144': dir } (one segmentation), or null without ffmpeg. */
function ensureLadderMedia() {
  const dirs = {};
  for (const [name, size, rate] of LADDER) {
    const dir = path.join(CACHE, name);
    dirs[size.split('x')[1]] = dir;
    if (fs.existsSync(path.join(dir, 'index.m3u8')) && fs.existsSync(path.join(dir, 'init.mp4'))) continue;
    const ffmpeg = findFfmpeg();
    if (!ffmpeg) return null;
    const temporary = `${dir}.${process.pid}.tmp`;
    fs.rmSync(temporary, { recursive: true, force: true });
    fs.mkdirSync(temporary, { recursive: true });
    run(ffmpeg, ['-f', 'lavfi', '-i', `testsrc2=size=${size}:rate=30`, '-f', 'lavfi', '-i', 'sine=frequency=330:sample_rate=48000',
      '-t', String(LADDER_SECONDS), '-c:v', 'libx264', '-preset', 'veryfast', '-b:v', rate, '-g', '60', '-keyint_min', '60', '-sc_threshold', '0',
      '-pix_fmt', 'yuv420p', '-c:a', 'aac', '-b:a', '96k', '-f', 'hls', '-hls_time', '2', '-hls_playlist_type', 'vod',
      '-hls_segment_type', 'fmp4', '-hls_fmp4_init_filename', 'init.mp4', '-hls_segment_filename', path.join(temporary, '%d.m4s'),
      path.join(temporary, 'index.m3u8')]);
    fs.rmSync(dir, { recursive: true, force: true });
    fs.renameSync(temporary, dir);
  }
  return dirs;
}

module.exports = { ensureTestMedia, ensureLadderMedia, findFfmpeg };

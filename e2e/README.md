# Snacks E2E Harness

Synthetic end-to-end tests that exercise the real pipeline — real ffprobe, real
ffmpeg encodes, real cluster transfers — without needing a real media library
or days of manual testing. Two tricks make it fast:

1. **Generated media.** ffmpeg's `lavfi` test sources produce genuine,
   probe-able, encode-able clips (8s of `testsrc2` + sine audio, ~1 MB each)
   in milliseconds. Encodes finish in seconds.
2. **Hardlink fan-out.** Six unique seed files are hardlinked to as many
   distinct paths as you want — a 100,000-file library costs a few hundred MB
   of disk and a minute to create, and every path is a real file the scanner,
   prober, and encoder handle identically to production media.

## Requirements

- macOS/Linux, bash, `jq`, `curl` (`brew install jq`)
- `ffmpeg` with `libx264` + `libx265` on PATH (or set `FFMPEG_PATH`)
- .NET SDK (the harness publishes the app once into `e2e/.build`)
- Per scenario (each checks its own tools and stops with `FATAL: '<tool>' is required`): `sqlite3` for 03; `node`,
  `openssl` and, for the default browser player, `playwright-core` plus a Chromium for 06 (see
  [the player of scenario 06](#the-player-of-scenario-06-hls-playermjs)). FFmpeg encoders: `libx264`, `aac` and `ac3`
  for 05 (not checked up front: a missing one fails the scenario where it is used); for 07 `libx264`, `libx265`, `aac` and
  the `zscale` filter (libzimg), which tone-maps the HDR title's preview — 07 checks them up front. Homebrew's `ffmpeg@8`
  (8.1.3) has no `zscale`: run 07 with `FFMPEG_PATH`/`FFPROBE_PATH` pointing at the desktop app's build
  (`electron-app/ffmpeg/`, see `docs/BUILDING.md`)

## Running them all (`run-all.sh`)

```bash
./e2e/run-all.sh                                  # 02 03 04 05 07 06, a summary table, exit 1 if any failed
SNACKS_E2E_REBUILD=1 ./e2e/run-all.sh             # publish afresh once (after changing app code)
SCENARIOS="05 07" ./e2e/run-all.sh                # a subset; 01 runs only when named
MPORT_06=7101 HWPORT_06=7102 SWPORT_06=7103 ./e2e/run-all.sh   # move a scenario's ports
```

Every scenario runs even after one failed, so the table always lists all of them (`STOP_ON_FAIL=1` stops at the
first failure). Each row has the result, the wall time, the 1-minute load before and after, and the scenario's last
`PASS`/`FAIL` line. The logs and `summary.txt` go to `e2e/.runs/run-all-<timestamp>/`; each scenario keeps its own run
folder as well. A scenario's port variables (`PORT_05`, `MPORT_06` …) reach that scenario only, under the names its
script reads; everything else (`COUNT`, `DURATION`, `MODES`, `E2E_PLAYER`, `FFMPEG_PATH` …) passes through.

| Scenario | Ports (defaults; variable for `run-all.sh`) | Needs besides the basics | Runtime (Apple A18 Pro, measured, after the publish) |
|---|---|---|---|
| 01 sweep memory | 6791 (`PORT_01`) | — | ≈ 2–4 min at `COUNT=5000` (not in the default run) |
| 02 cluster dispatch | 6801–6803 (`MPORT_02`, `N1PORT_02`, `N2PORT_02`) | — | 1 m 40 s |
| 03 restart resume | 6811 (`PORT_03`) | `sqlite3` | 30 s |
| 04 priority | 6821 (`PORT_04`) | — | 25 s |
| 05 streaming | 6931 (`PORT_05`) | ffmpeg with `libx264`, `aac`, `ac3` | 15 s |
| 06 cluster playback | 6851–6853 (`MPORT_06`, `HWPORT_06`, `SWPORT_06`) | `node`, `openssl`, Chromium + `playwright-core` (or `E2E_PLAYER=fetch`) | 8 m 50 s (three 150 s plays) |
| 07 media extras | 6971 (`PORT_07`) | ffmpeg with `libx264`, `libx265`, `aac` and the `zscale` filter (checked up front) | 1 m 50 s |

With `SNACKS_E2E_REBUILD=1` the runner publishes the app once before the first scenario (about 15 s more here; longer
on a cold restore) and stops with exit 1 if the publish fails; without it the first scenario that starts an instance
publishes only when `e2e/.build` is missing. Every scenario refuses a port that is already in use (any listener, HTTP or
not). The whole default run took 13 m 33 s at a 1-minute load of 1.5–3.9. Run the
scenarios directly (below) to pass a port as the script's own variable (`PORT=7031 ./scenarios/05-streaming.sh`).

## Control panel browser check

Run `node e2e/control-panel.mjs http://127.0.0.1:6767` against a standalone test instance with control panel
sign-in off. The script uses the desktop player's `playwright-core` and Playwright Chromium. Set
`E2E_PLAYWRIGHT_CORE` to a different package path or `E2E_CHROMIUM` to a browser executable if needed.

It visits each available page at desktop and phone widths, opens the settings sections, checks keyboard and touch
search, and simulates worker visibility in the browser. Queue fixtures check the transition from a pending file
to an active job, progress changes, and filtering 120 active jobs by worker. It blocks API writes and fails if
navigation tries to save.
Run with the media server off to cover lazy loading and with it on to include all nine server pages.

## Scenarios

| Script | What it proves | Default scale |
|---|---|---|
| `scenarios/01-sweep-memory.sh` | First sweep at scale: peak RSS under a ceiling, queue counts match the manifest, skip-eligible files excluded, encodes start after unpause. Writes a `memory.csv` timeline. | `COUNT=5000`, `MAX_RSS_MB=700` |
| `scenarios/02-cluster-dispatch.sh` | Master + 2 worker nodes on one machine (manual node list, no UDP). Full remote path: dispatch → upload → encode → download → placement. Asserts every file completes and **both** nodes did work. | `COUNT=20` |
| `scenarios/03-restart-resume.sh` | The DB-first queue's restart guarantee: pending survives a clean restart exactly, restart-to-healthy is seconds, and a `kill -9` mid-encode requeues the interrupted row. | `COUNT=300` |
| `scenarios/04-priority.sh` | Move-to-front changes *real* dispatch order, not just the listing — a deep-queue item is bumped and must be the first to start encoding. | `COUNT=120` |
| `scenarios/05-streaming.sh` | The optional media server over the player API v1. Module off → `404 server_disabled` and no `mediaserver.db`/`mediaserver.json` written; enabled at runtime → video + music libraries scanned and probed, control-panel sign-in, a household viewer and a PIN-protected restricted profile; login, `/auth/token`, PIN switch; `/server`, `/libraries`, `/items`, `/search`, `/home` (+ ETag → 304); Direct Play (Range), Direct Stream (master → video and AAC audio playlists, init + first segment decode cleanly) and a 480p transcode; progress, a second device resumes from the server's position, My List, parental restrictions (404 on the item and a session; the restricted profile's `/home` and `/search` hold no restricted title or id), music Range stream; no ffmpeg left; disabled again → 404; restart with `SNACKS_MEDIA_Enabled=true` keeps libraries and progress. Synthetic media and accounts, loopback only; secrets never on a command line (curl config on stdin, request bodies from 0600 files in the run folder). The caller's `SNACKS_*` variables are cleared except the harness's `SNACKS_E2E_*`. Uses `FFMPEG_PATH`/`FFPROBE_PATH` when set. | `PORT=6931` |
| `scenarios/06-cluster-playback.sh` | Cluster playback for the media server. A master (media server on, `PlaybackLocalEncodingEnabled=false`, so every playback transcode chunk is a node's) and two nodes with **Accept playback chunks** on — one `auto` (VideoToolbox on a Mac, libx264 elsewhere), one `playbackEncoder: software` — on a manual node list. Runs three times on fresh instances: shared storage off (nodes read the source over HTTP with media-source tokens), on, and off again with the node **frozen** (`kill -STOP`: a black hole that answers and resets nothing, like a powered-off machine). Each run plays a synthetic 1080p MPEG-2 movie through hls.js from start to end, switches down one quality and `kill -9`s (or freezes) one node while it runs a chunk of the session. Asserts: no `playbackSlots` in the cluster status while the module is off; both nodes ready; `transcode.nodes` lists two opaque `node-…` labels and no host name while the admin view names both hosts; the whole movie plays with no stall, no fatal hls.js error and no 410, and the session is never ended; both nodes produced segments (`producers` in `GET /api/media-server/sessions`), one rung the player decoded mixed two producers' inits, and the master ran no video encoder; afterwards no playback slot, media-source token or reservation is left, no ffmpeg below the master or the surviving node, no chunk on the surviving node, no `mediaserver.db` on a node, and neither the cluster secret nor a token appears in any log. Uses `FFMPEG_PATH`/`FFPROBE_PATH` when set; secrets only in 0600 files. A passing run deletes its movie, transcode caches and chunk folders and keeps logs and JSON (a failed run keeps everything). | `MPORT=6851 HWPORT=6852 SWPORT=6853`, `DURATION=150`, `MODES="token shared freeze"`, `E2E_PLAYER=browser` (a gate fails without Chromium; `fetch` opts into the fetcher) |
| `scenarios/07-media-extras.sh` | The media server's background extras on a real published app with the real ffmpeg. Module off → no `mediaserver.db`, no metadata folder, the jobs API `404 server_disabled` and the four playback pages `404`. A small generated library: a 150 s colour-per-second 640×360 Matroska (1 s keyframes) whose timestamps start 3 s in, the same remuxed to MPEG-TS starting ≈ 603 s in, a 75 s 1920×1080 H.264 MP4 with AAC and a 75 s 1280×720 HEVC Main10 PQ (HDR10) Matroska, plus a second library with one clip for a restricted profile and two late 1080p arrivals moved in at the end. Asserts: each session's `trickplay.json` (503 + `Retry-After` retried here) has positive geometry and sheet URLs matching the player's `/api/media/v1/trickplay/<64 hex>.jpg` rule; a sheet is columns×tileWidth by rows×tileHeight, served immutable and private with an ETag, `401` without a token, `404` for an upper-case key; both sets have two sheets and tiles 1, 3, 6, 10 and 26 equal the source frame read by absolute PTS at the session time — the MKV's source-PTS timeline (PTS n·interval, not the zero-based PTS 3 + n·interval) and the TS's zero-based one (not one interval later); while a preview encode runs, a new session's `trickplay.json` fetched once with no retry (as the shipped player does) answers `200` and the encode's preemption is counted; a session ended at session time 33.4 s → `userState.resumeFrame` within a minute, the colour of the keyframe at PTS 33; the Continue card's session-free `trickplay`; `/home` row cards of the 1080p and the HDR title get `previewUrl` (player rule `/api/media/v1/previews/<16–128 base64url>.mp4`) and `previewPoster`: ≤ 12 MiB, one H.264 yuv420p video stream, no audio, ≥ 1920 wide for the 1080p source, BT.709 (the PQ source tone-mapped), `moov` first, immutable; every extras ffmpeg sampled meanwhile runs at nice 19 (at least one sample required); the restricted profile's `/home`, `/items` and `/search` hold none of the adult's thumbnail, preview, poster or resume-frame keys and the title answers `404`; the pages answer `200`, Now playing names the profile, the jobs API counts the work, `deferred` and the disk per kind with the default caps, History lists both sessions with profile, device, method and stored positions, pause/resume saves `mediaJobsPaused`; with sign-in off History answers `400 admin_auth_required`; module off while a late arrival's preview encodes and another waits → no ffmpeg left, no thumbnail or preview file added, `/home` and the pages `404`. Synthetic media and accounts, loopback only, secrets in 0600 files or curl's stdin. A passing run deletes its media, thumbnails, previews and transcode cache and keeps logs and JSON. Uses `FFMPEG_PATH`/`FFPROBE_PATH` when set (needs libx264, libx265, aac and the zscale filter, which tone-maps the HDR title's preview; checked up front). | `PORT=6971`, `PREVIEW_WAIT=420` |

## Usage

```bash
cd e2e
./scenarios/01-sweep-memory.sh                    # quick (≈2–4 min)
COUNT=100000 MAX_RSS_MB=700 ./scenarios/01-sweep-memory.sh   # the full soak
./scenarios/02-cluster-dispatch.sh
./scenarios/03-restart-resume.sh
./scenarios/04-priority.sh
./scenarios/05-streaming.sh                       # ≈20 s after the publish; needs ffmpeg with libx264, aac and ac3
./scenarios/06-cluster-playback.sh                # ≈9 min (three 150 s plays); needs node and Chromium (the browser player)
MODES=shared DURATION=90 ./scenarios/06-cluster-playback.sh   # one quicker run
E2E_PLAYER=fetch ./scenarios/06-cluster-playback.sh           # no browser: the real-time HLS fetcher
./scenarios/07-media-extras.sh                    # ≈2 min after the publish (thumbnails, previews, resume frames, admin pages)
```

### The player of scenario 06 (`hls-player.mjs`)

`e2e/hls-player.mjs <baseUrl> <session.json> <out.json> [hls.min.js]` plays one playback session to the end and writes
what a viewer would have seen to `<out.json>` (stalls, hls.js errors, 410s, progress answers, fragments, per-segment
inits). The scenario copies the desktop player's (`players/desktop`) vendored `renderer/vendor/hls.min.js` into the run folder (read-only) and
hands it the session's token in a 0600 file. Both modes hash every per-segment producer init they load and report them
per rung (`initsByRung`, `maxInitsInOneRung`). Two modes, `E2E_PLAYER=browser|fetch|auto` (default `auto`; scenario 06
sets `browser` unless told otherwise):

- **browser** — headless Chromium runs that hls.js in a page served at the server's own origin (from memory: nothing is
  added to the server), at 1×, switching one quality down at `SWITCH_AT` seconds (20) and reporting progress every 5 s.
  It needs `playwright-core` (looked up in `E2E_PLAYWRIGHT_CORE`, then `SNACKS_PLAYER_DIR/node_modules/playwright-core`,
  default this repo's `players/desktop`) and a Chromium (`E2E_CHROMIUM`, then the Playwright browser
  cache, then a system Chrome/Chromium).
- **fetch** — without a browser: a real-time HLS fetcher with a 60 s buffer. It checks that every segment of a
  per-segment-init rung has its own `EXT-X-MAP`, downloads each init and segment before its playback deadline (a late
  one is a stall), and checks that the decode timeline (`mdhd` timescale, `tfdt`/`trun`) is contiguous across segments,
  producers and the quality switch (`CONTIGUITY_TOLERANCE`, 0.02 s: measured gaps are 0).

The output line says which mode ran.

Each run gets its own directory under `e2e/.runs/<scenario>-<timestamp>/`
containing the synthetic library, every instance's isolated work dir
(`config/`, `snacks.db`, logs), `app.log` per instance, and `memory.csv`
where applicable. Failed runs leave everything in place for inspection;
instances are killed on exit either way.

Set `SNACKS_E2E_REBUILD=1` to force a fresh publish after changing app code.

## Playback test media (`generate-playback-media.sh`)

The optional media server's playback engine is exercised against a synthetic **media matrix**
laid out as a library you can point a media-server library at:

```bash
./e2e/generate-playback-media.sh /tmp/snacks-playback-media          # everything (~440 MB, ~2 min)
ONLY="A C music" ./e2e/generate-playback-media.sh /tmp/snacks-media  # selected groups only
FFMPEG=/path/to/ffmpeg ./e2e/generate-playback-media.sh <out-dir>    # a specific build
```

It uses `$FFMPEG`, else `$FFMPEG_PATH`, else `ffmpeg` on PATH (needs libx264, libx265, aac, ac3, eac3,
flac, alac, libmp3lame, libopus). Every output is written to a `.partial` file and renamed on
success, existing outputs are skipped (re-running resumes or does nothing), and intermediates
are kept in `<out>/.work` (delete it to reclaim ~140 MB). Library files are backdated so the
scanner's "recently modified" rule does not hold them back. All content is lavfi test patterns,
sine tones and made-up titles.

| Group | File | What it exercises |
|---|---|---|
| A | `Movies/Alpha Irregular (2024)/…mkv` | 3 min 1080p H.264 with irregular GOPs (scene cuts, keyint 250, forced keyframes), AAC 2.0 eng + AC-3 5.1 spa, SRT + ASS, chapters Intro/Main/Credits, a `.spa.forced.srt` sidecar — Direct Stream, AAC renditions, transcode rung, subtitles, markers |
| B | `Movies/Bravo HDR (2024)/…mkv` | 30 s 2160p HEVC Main10 HDR10 (container mastering metadata), x265 open GOP, E-AC-3 5.1 — HDR passthrough, tone map, open-GOP plans |
| C | `Movies/Charlie Direct (2024)/…mp4` | 1 min 720p H.264/AAC faststart — Direct Play |
| D | `Movies/Delta Offset (2024)/…mp4` | MP4 with B-frames and an edit list starting at t = 1.4 s — the timeline gate (t = source PTS) |
| E | `Movies/Echo Open GOP (2024)/…mkv` | 1080p HEVC 8-bit SDR, x265 open GOP — Original + rung in one ladder |
| F | `Movies/Foxtrot Variable (2024)/…mkv` | variable frame rate (24 → 30 → 24 fps) |
| G | `Movies/Golf High Rate (2024)/…mp4` | 119.88 fps 1080p — the > 60 fps cap |
| H | `Movies/Hotel Anamorphic (2024)/…mkv` | 720×480 SAR 32:27 + AC-3 — square-pixel rung |
| I | `Movies/India Image Subtitles (2024)/…mkv` | a PGS (image) subtitle track (events 2–5, 8–12, 15–18, 24–27 s) + SRT — burn-in; the `.sup` is embedded in the script (ffmpeg cannot render text to bitmaps). Muxed with `-copyts`: files made earlier have every event 2 s early |
| J | `Movies/Juliet Patches HDR (2024)/…mkv` | 1080p HEVC Main10 HDR10: a PQ grey ramp (10 → 1000 nits) over two flat patches (≈ 10 nits, ≈ 203 nits reference white) — tone-map luminance check |
| K | `Movies/Kilo HLG (2024)/…mkv` | 1080p HEVC Main10 HLG (ARIB STD-B67) — HLG passthrough / tone map |
| tv | `TV/Matrix Show One` and `Two` | 2 shows × 2 seasons × 3 episodes (20 s each), incl. `S01E01-E02` |
| music | `Music/…` | FLAC, ALAC, MP3, AAC, Opus, AIFF and a Various Artists compilation |

The module's automated tests (`Snacks.Tests/MediaServer/Playback`) do not use this matrix: they
generate seconds-long variants into a temp directory at test time and skip cleanly without ffmpeg.
The matrix is for real-app and real-player runs.

## How isolation works

Each instance is a real published copy of the app with its own environment:

- `SNACKS_WORK_DIR` — private config, database, uploads, and logs
- `ASPNETCORE_URLS=http://${E2E_BIND_HOST:-0.0.0.0}:<port>` — private port
- `SNACKS_ALLOW_ALL_PATHS=true` — lets tests point at the synthetic library
- `E2E_BIND_HOST` — the address instances listen on (default `0.0.0.0` for the cluster scenarios; 05 and 07 use `127.0.0.1`)

Cluster scenarios use the manual-node list with `autoDiscovery=false`, so
multiple instances on one host never fight over the UDP discovery port.

## Reading memory.csv

`epoch,rss_kb,pending,processing,completed` sampled every 2s. Quick peak:

```bash
awk -F, 'NR>1 && $2>m {m=$2} END {print m/1024 " MB peak"}' .runs/01-sweep-*/memory.csv
```

Plot it against `pending` to see whether memory tracks queue depth (it must
not — that's the regression these tests exist to catch).

## Notes and limitations

- The seed mix is ~70% encodable h264, ~20% skip-eligible low-bitrate hevc,
  ~10% music — recorded per-run in the library's `.manifest`, which scenario
  assertions read. Seed mtimes are backdated because the scanner ignores
  files modified in the last 30 minutes.
- Scenario 02 measures distribution, not throughput — 8-second clips spend
  more time in transfer overhead than encoding, which is exactly what makes
  the cluster bookkeeping race-prone and worth testing.
- These complement, not replace, a final check against a handful of real
  files (HDR, PGS subtitles, odd containers) — synthetic clips are uniform
  by design.

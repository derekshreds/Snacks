'use strict';
// An in-process fake of the Snacks media API for the real-Electron player and Home tests (tests/player-*-electron.test.mjs,
// tests/home-stage-electron.test.mjs): the real renderer signs in, opens and plays against it through the real shell and
// proxy. Its shapes and rules come from the server contract and the server's code (Snacks/MediaServer:
// PlaybackSessionService, PlaybackDecider, PlaybackSession(Manager), UserStateService, ResumeFrames, PlaybackController,
// PlaybackScheduler, PlaybackEngineOptions, MediaStreamController), not from what the player expects — the server AS BUILT.
// Modelled:
//   - the create: numeric strings accepted; one 400 for bad fields (itemId / versionId ≤ 0, a negative start, an unknown
//     quality, maxBitrate ≤ 0, a malformed subtitleId, no profile); 429 stream_limit past MAX_STREAMS live sessions with
//     `activeSessions`; a show or season → 400, an unknown title or version → 404 not_found; an unknown audio index or
//     subtitle id → 400; `versionId` null = the profile's last played version, else the first; `audioIndex` null = the
//     first track in the preferences' audioLanguage, else the default; `subtitleId` null = SubtitleDefaults' choice from
//     the preferences (never / always / forced / foreign); a start at or past the timeline's last second → 0;
//     `expiresAt` = registration + the 60 s lease;
//   - the method (PlaybackDecider): Direct Play when the profile direct-plays the container, the video codec and the
//     SELECTED audio track (its codec, never AC-3 / E-AC-3 / DTS / TrueHD / MLP / ALAC; a non-default track only with
//     audioTrackSwitching) and no maxBitrate is below the file's bitrate; else Direct Stream when the profile's MSE takes
//     the video codec and no cap is below the copy rate (the copied video's average + the selected audio rendition:
//     its AAC bitrate when copied, 160 kb/s when encoded; measured from the keyframe index, here declared per version);
//     else a transcode. Variants as the server plans them for a 640×360 source: Direct Play
//     `orig` "Original · 480p" at the file's bitrate; Direct Stream `orig` at the copied video's average plus the `360`
//     rung "480p" when its target (min(843 000, max(300 000, min(cap, copy) − audio))) is under that average; a
//     transcode that one `360` rung under the cap (TranscodeRungPlanner). `transcode` = { reason, nodes: [],
//     limitedBy: null } on Direct Stream and transcode. The quality rule (PlaybackDecider, QualityClass):
//     a numeric quality below the file's class blocks Direct Play and the copy ("quality 720p requested", "a lower
//     quality was requested") — never for a 640×360 file (the 480 class); for the one 1080p-declared title (160, a
//     1920×804 scope film; its bytes the same 640×360 file) a transcode of its shape fitted into that quality's box and
//     the standard boxes below (TranscodeRungPlanner: 720 → 1280×536 "536" at 2.978 Mb/s and 854×358 "358" at 1.119 Mb/s;
//     with a cap it is not modelled and throws). A session keeps its quality across PATCHes that name none;
//   - PATCH: the body validated like the server (non-numbers refused; positionSeconds null or < 0, a bad
//     quality, maxBitrate ≤ 0 or a fraction, versionId ≤ 0, a malformed subtitleId → one 400); an unknown audioIndex →
//     the file's default track (200), an unknown subtitleId → 400, an unknown versionId → 404; decided again
//     with the session's profile — a cap below the file turns Direct Play into Direct Stream or a transcode, a lifted cap
//     back; the same renditions keep their URLs, new ones replace them under the same sessionId and the old ones
//     answer 5 s more, then 404 (ReplacedRenditionGrace); the answer starts at the PATCH's position, else the last
//     reported one (session.Position), clamped to the timeline; a PATCH never renews the lease;
//   - the lease: LEASE_MS (60 s, `options.leaseMs`) from the create, renewed only by progress; a sweeper every 2 s
//     (`options.sweepMs`, or `sweep()` at once) ends a lapsed session with `session.ended {expired}`. `expiresAt` is
//     always the renewal + the lease the answers name (60 s, or `leaseEcho`), also when a case shortens the lease to make
//     it lapse sooner. A server that names its lease (setContract leaseEcho) adds `leaseSeconds` and `serverTime` to the
//     create's and every PATCH's answer — a PATCH renews nothing, so there expiresAt − leaseSeconds is not the server's clock;
//   - progress: validated (a non-number or negative position, an unknown state → 400), the lease renewed
//     first, then saved the way ShouldSaveProgress does (the first report, a changed state, or ≥ 2 s after the last DUE
//     report — the timer restarts even when nothing is written); a save writes nothing — no change, no event — within
//     1 s (< 1.0) of where the session last wrote or started, nor a position under MinimumResumeSeconds
//     (10 s) unless it completes; the mark moves only on a real write; completion at ≥ 90 % of the version's
//     duration or ≥ its credits marker (PlaybackRules): position 0, a play counted once per session and only
//     when the title was not completed already; the answer is `{ expiresAt }`, and on a server that echoes its save
//     (setContract progressEcho) `{ expiresAt, serverTime, stored, lastPlayedAt? }` — lastPlayedAt omitted, not null, when
//     not stored;
//   - DELETE (PlaybackController): positionSeconds validated before the lookup (empty = absent); a live
//     session saves it under the same rules (no 2 s gate) and ends; an ended session answers 204 and saves the late
//     position only when nothing else played the title after that session's last write, counting no play (SaveEndedAsync),
//     with one late resume frame after 3 s; an id the server no longer knows (after restart()) → 404;
//   - user state (StateChange): every write is echoed as `userState.changed` — the item, its season and show with
//     their container counts (leafCount, watchedLeafCount, lastPlayedAt), and an episode's `nextEpisode` (next-up by
//     recency: the episode in progress played last, else the one after the last completed); `lastFileId` stays
//     server-side; lastPlayedAt = the server's clock at the write; on a server that names the writer (setContract
//     writerEcho) a playback session's write names it — `writer: { sessionId }` on every entry of that write, absent on any
//     other write (writeState(…, { session: false })); `durationSeconds` of the version last played while in progress;
//     a resume frame follows a session's end after `options.resumeFrameMs` (never for revoked, disabled,
//     shutdown or access) as a change of the item alone with `nextEpisode: null` and no writer, is left out of
//     the state once the title is completed or at 0, and is served `private, no-store` (other artwork
//     immutable);
//   - events: GET /events is a held text/event-stream; `session.ended` with expired | revoked | source_changed | admin
//     and, on a server that sends the `access` end reason (setContract accessReason), access — then the profile's access
//     tokens deleted and `auth.revoked {profile}` (BumpUserAsync, endSession; the save-refused `access` end keeps them:
//     endSession's tokenRevoked false); on a server whose ends report `tokenRevoked` (setContract tokenRevoked) `access` /
//     `revoked` ends and their 410s carry `tokenRevoked`; `DELETE /me/sessions/{id}` → 204 and that session's
//     `session.ended {revoked}`, an ended id → 204 with nothing, an unknown id → 404; session ids are `ps_` + 22 base62;
//   - the server's clock: `setSkew(ms)` moves every timestamp the server sends (lastPlayedAt, expiresAt, startedAt) by
//     `ms` against this machine's clock — `now()` / `iso()` read it, for another device's writes.
// Deliberately not modelled (each with why):
//   - the media bytes. Every HLS session plays the shell tests' one muxed 60 s, 1.6 Mb/s rendition (each listed
//     variant points at it; no separate AUDIO group, no `firstFrameSeconds`), whatever its method, cap or the title's
//     duration — the fake cannot encode; its segments go through the scripted link only when a case asks
//     (setLink({ hls: true })). Copy rates are declared per version (`copyVideo`), not measured. Real ladders, audio-group
//     switching and segment timing are the opt-in live suite's (tests/ui/live.test.mjs, against the real server);
//   - the 6 h tombstone lifetime and the 10 000-tombstone cap: no case outlives them (a restart is `restart()`);
//   - the rate limits on creates (429 too_many_attempts) and creations in flight in the stream count: no case creates
//     that fast (the shell's /auth/token budget is upstream.cjs's);
//   - chapters, trickplay on sessions, the resume frame's picture (its path only), music, hidden-from-Continue, the PUT
//     /items/{id}/state route, TimelineShift (an HLS plan's origin; StoreOffset is modelled as the file's start time).
// The renewal rule's record (upstream.cjs `playback`): fed with every create's start position, PATCH / DELETE positions,
// progress reports and every session's end (finish()). The fake also has liveSessions() (the ids the server holds live),
// busySegments({ count }) (only that many answered so) and titles 191–194.
// Also modelled (each where it is built): image subtitles and burn-in (title 171), StoreOffset (title 170), styled ASS +
// fonts (title 172; labels by language with the clash suffix; `styled` only once extracted; `.ass` 503 Retry-After 10),
// capacity answers (setCapacity: preparing / busy / no_encoder / index / failed, the 6 s need-now bound and 20 s
// buffer-ahead hold, Retry-After = estimate − 2 s), init/{n}, a master held and answered busy (masterBusy), the create's
// admission 503s (setAdmission) and the separate audio rendition's own `preparing` answers (setAudioRendition `preparing`).
// The HLS-only titles are MPEG-TS recordings with MPEG-2 video (not a Matroska file the server would Direct Play), which
// no profile direct-plays or copies, so the fake never claims Direct Play bytes it cannot serve.
// Each checked against the server's code: Direct Stream under a cap, PATCH / DELETE validation, container counts, no
// lastFileId on the wire, next-up by recency, frame echoes, play counts, the rung id, label and bitrate with its 300 kb/s
// floor, replaced renditions (5 s, then 404), restart() forgetting every session (404, no late save; within the 6 h an
// ended id answers 410 and takes late saves, as the server does), setSkew, `ps_` + 22 base62 ids, the create's gaps
// (numeric strings accepted on create, refused on PATCH).
// Scripted by the test: another device's write (writeState) and session (openSession), the server ending a session
// (endSession, with or without its event), lost events (dropEvents), a server restart (restart), a replaced file version
// (replaceVersion), a busy encoder (busySegments: segments held, as the server holds them, then 503 capacity busy,
// Retry-After 2), the profile's preferences (setPreferences), one-shot answers (failNext: create / progress / patch),
// a delay before a route answers (delays.create / patch / item; delays.progressAnswer: stored on arrival, answered late),
// a device whose reports reach nothing for a while (holdProgress / releaseProgress), the link Direct Play files (and HLS
// segments, `hls`) arrive over — a rate in bit/s after a free burst (setLink) — and a per-request shape for requests that
// start past byte 0 (setSeekShape). Everything the app sends is recorded in order: `log` ({ at, kind: 'create' |
// 'progress' | 'patch' | 'delete' | 'file' | 'hls' | 'item' | 'event', sessionId, … }). Auth, /server and /me are the
// shell tests' fake upstream (upstream.cjs); /home is too unless the test sets one (setHome); artwork and trickplay sheets
// answer a small JPEG that decodes. Listens on 127.0.0.1 only.

const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const crypto = require('node:crypto');
const { spawnSync } = require('node:child_process');
const { createFakeUpstream } = require('./upstream.cjs');
const { ensureTestMedia, ensureLadderMedia, findFfmpeg } = require('./media.cjs');

const API = '/api/media/v1/';
const CACHE = process.env.SNACKS_PLAYER_TEST_MEDIA_DIR || path.join(os.tmpdir(), 'snacks-player-test-media-v1');
const MOVIE_SECONDS = 120;
/** PlaybackSession.ProgressSaveInterval. */
const SAVE_INTERVAL_MS = 2000;
/** A report (or a DELETE's position) less than this from where the session last wrote or started writes nothing. */
const UNCHANGED_SECONDS = 1;
/** PlaybackSessionOptions.MinimumResumeSeconds: no position under this is stored unless it completes. */
const MIN_RESUME_SECONDS = 10;
const COMPLETION = 0.9;
/** The lease (PlaybackSession.cs), the sweeper's period (SweepInterval), MaxSessionsPerAccount's default. */
const LEASE_MS = 60_000;
const SWEEP_MS = 2000;
const MAX_STREAMS = 3;
/** ReplacedRenditionGrace: replaced renditions answer this long after a PATCH. */
const REPLACED_GRACE_MS = 5000;
/** ResumeFrames.LateFrameQuiet: a late save's frame comes after this much quiet. */
const LATE_FRAME_MS = 3000;
const QUALITIES = new Set(['auto', 'original', '2160', '1080', '720', '480']);
/** The segment wait for a buffer-ahead request (SegmentWaitTimeout: held up to 20 s, then `503 capacity` `busy`,
 *  Retry-After 2); a request the session needs now is answered within NEED_NOW_HOLD_MS. */
const SEGMENT_HOLD_MS = 20_000;
/** PreparingAnswerAfter: the early mark — a segment being prepared is answered `preparing` here unless its
 *  estimate fits what is left of its hold. */
const PREPARING_ANSWER_MS = 5_000;
/** NeedNowHoldBound: a request the session needs now (its segment starts < NeedNowSeconds, 10, past the playhead; an
 *  init the session has asked nothing past its playhead with) is answered within 6 s; a buffer-ahead one keeps the 20 s
 *  hold (SEGMENT_HOLD_MS). */
const NEED_NOW_HOLD_MS = 6_000;
const NEED_NOW_SECONDS = 10;
/** The fake's HLS renditions: 2 s segments (media.cjs, -hls_time 2). */
const SEGMENT_SECONDS = 2;
/** RetryAfter: `busy`, `no_encoder` and a failed production answer Retry-After 2. */
const BUSY_RETRY_AFTER = 2;
/** PreparingRetryAfter: the estimate less RetryLeadSeconds (2), 2–10 s; 5 s without an estimate or while the keyframe
 *  index is read (IndexRetryAfter). The retry is itself held. */
const preparingRetryAfter = (left) => (Number.isFinite(left) ? Math.min(10, Math.max(2, Math.ceil(left) - 2)) : 5);
/** A capacity answer's poll window: its Retry-After plus one scheduler tick (250 ms) plus 1 s. */
const POLL_SLACK_MS = 1_250;
/** The standard SDR ladder of a 16:9 1080p source (TranscodeRungPlanner StandardRungs; RungVariant ids = heights). */
const LADDER_RUNGS = [[1080, 1920, 8_000_000], [720, 1280, 4_000_000], [480, 854, 1_500_000]];
/** PlaybackDecider: never Direct Played, whatever the profile says. */
const NEVER_DIRECT_AUDIO = new Set(['ac3', 'eac3', 'dts', 'truehd', 'mlp', 'alac']);
/** PlaybackDecider: an AAC encode of a track that cannot be copied. */
const AUDIO_ENCODE_BITS = 160_000;
/** TranscodeRungPlanner: the 480 class's bitrate at 640×360 (BitrateFor) and the floor of a capped target. */
const RUNG_BITS = 843_000;
const RUNG_FLOOR = 300_000;
/** QualityClass.Boxes: a picture's class is the height of the smallest 16:9 box
 *  that holds it (1 line, 1 % of the width of slack; from the 1080 box up a wider picture stays in its box). */
const QUALITY_BOXES = [[480, 854], [720, 1280], [1080, 1920], [2160, 3840]];
const classOf = (width, height) => QUALITY_BOXES.find(([boxHeight, boxWidth]) => height <= boxHeight + 1 && (width <= boxWidth * 1.01 || boxHeight >= 1080))?.[0] ?? 4320;
/** TranscodeRungPlanner.StandardRungs: class, bitrate at 16:9, the 16:9 width. */
const STANDARD_RUNGS = [[1080, 8_000_000, 1920], [720, 4_000_000, 1280], [480, 1_500_000, 854]];
/** TranscodeRungPlanner.Even (MidpointRounding.AwayFromZero: Math.round on these positive values). */
const even = (value) => Math.round(value / 2) * 2;
/** TranscodeRungPlanner.Size: the source's shape fitted into a box, both even, never upscaled. */
function fitBox(width, height, boxWidth, boxHeight) {
  const aspect = width / height;
  let h = Math.min(height, boxHeight);
  let w = even(h * aspect);
  if (w > boxWidth) {
    w = even(boxWidth);
    h = even(w / aspect);
  }
  return [Math.max(2, w), Math.max(2, even(h))];
}
/** TranscodeRungPlanner.BitrateFor: the rung's class's 16:9 bitrate scaled by its pixels, in whole kb/s, at least the
 *  floor (the server rounds a half to even — no rung of this catalog lands on one). */
function rungBitrate(width, height) {
  const rungClass = Math.min(1080, classOf(width, height));
  const [refHeight, refBits, refWidth] = [...STANDARD_RUNGS].reverse().find(([h]) => h >= rungClass) ?? STANDARD_RUNGS[0];
  return Math.max(RUNG_FLOOR, Math.round((refBits * width * height) / (refWidth * refHeight) / 1000) * 1000);
}
const SUBTITLE_ID = /^[A-Za-z0-9_-]{1,64}$/;
const BASE62 = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789';
const END_REASONS = new Set(['expired', 'revoked', 'source_changed', 'admin']);
/** The `access` end reason (an access change): published only when the case turns that contract on. */
const ACCESS_REASON = 'access';
// The server shapes the fake answers in (setContract): the current server (every contract member on), a server without
// `signedOut` (`pinRequired` may ride beside a device sign-out) and an older server without these members.
const NEW_SERVER = Object.freeze({ writerEcho: true, progressEcho: true, leaseEcho: 60, accessReason: true, accessEndReason: true, tokenRevoked: true, perBearer: true, pinRequired: true, pinRenewal: true, signedOut: true });
const NO_SIGNED_OUT_SERVER = Object.freeze({ ...NEW_SERVER, signedOut: false });
const OLD_SERVER = Object.freeze({ writerEcho: false, progressEcho: false, leaseEcho: false, accessReason: false, accessEndReason: false, tokenRevoked: false, perBearer: false, pinRequired: false, pinRenewal: false, signedOut: false });
/** The image formats the server burns in (PGS, VobSub, DVB); any other (XSUB) answers 422 when asked for. */
const BURNS = new Set(['hdmv_pgs_subtitle', 'dvd_subtitle', 'dvb_subtitle']);
const IMAGE_LABEL = { hdmv_pgs_subtitle: ' (PGS)', dvd_subtitle: ' (VobSub)', dvb_subtitle: ' (DVB)', xsub: ' (XSUB)' };
/** PlaybackNames.LanguageName for the fake's languages; SubtitleFormat. */
const LANGUAGE_NAMES = { eng: 'English', fre: 'French', ger: 'German', spa: 'Spanish', jpn: 'Japanese' };
const SUBTITLE_FORMAT = { subrip: 'SRT', srt: 'SRT', ass: 'ASS', ssa: 'ASS', webvtt: 'WebVTT', vtt: 'WebVTT', mov_text: 'MP4 text' };
/**
 * A session's subtitle labels as the server writes them (SubtitleLabel, and its clash rule):
 * the language's name (else the title, else "Subtitles"), " (Forced)" or " (SDH)", an image track's format; then, in
 * order, a text track whose label another one still has gets " · " + its format — the list changes inside that loop, so the
 * last track of a clash keeps the bare label (two English ASS tracks: "English · ASS", "English").
 */
function subtitleLabels(tracks) {
  const labels = tracks.map((track) => {
    let label = LANGUAGE_NAMES[track.language] ?? (track.title?.trim() || 'Subtitles');
    if (track.forced) label += ' (Forced)';
    else if (track.sdh) label += ' (SDH)';
    if (track.imageBased) label += IMAGE_LABEL[track.codec] ?? ` (${String(track.codec ?? '').toUpperCase()})`;
    return label;
  });
  for (let i = 0; i < labels.length; i += 1) {
    if (labels.filter((label) => label === labels[i]).length > 1 && !tracks[i].imageBased) labels[i] += ` · ${SUBTITLE_FORMAT[tracks[i].codec] ?? String(tracks[i].codec ?? '').toUpperCase()}`;
  }
  return labels;
}
/** ResumeFrames.OnFinished makes no resume frame for these. */
const NO_FRAME = new Set(['revoked', 'disabled', 'shutdown', 'access']);
const LANGUAGES = { en: 'eng', fr: 'fre', fra: 'fre' };
const language = (value) => (value ? LANGUAGES[String(value).toLowerCase()] ?? String(value).toLowerCase() : null);

/** The styled ASS script the fake serves for every ASS track (the live probe title's script, trimmed). */
const ASS_SCRIPT = `[Script Info]
ScriptType: v4.00+
PlayResX: 1280
PlayResY: 720
ScaledBorderAndShadow: yes

[V4+ Styles]
Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
Style: Default,Liberation Sans,46,&H00FFFFFF,&H000000FF,&H00101010,&H80000000,0,0,0,0,100,100,0,0,1,3,1,2,40,40,36,1
Style: Sign,Liberation Sans,64,&H0000D7FF,&H000000FF,&H00402000,&H00000000,0,0,0,0,100,100,2,0,1,4,0,8,40,40,40,1

[Events]
Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
Dialogue: 0,0:00:00.00,0:02:00.00,Sign,,0,0,0,,SNACKS STYLED SIGN
Dialogue: 0,0:00:00.00,0:02:00.00,Default,,0,0,0,,{\\pos(980,300)\\frz12\\c&H6464FF&}Rotated red note
`;
/** A second styled script (track ass3): its own sign at the middle left, nothing at the top (an ASS → ASS switch shows
 *  which script libass draws). */
const ASS_SCRIPT_2 = ASS_SCRIPT.replace(/\[Events\][\s\S]*$/, `[Events]
Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
Dialogue: 0,0:00:00.00,0:02:00.00,Sign,,0,0,0,,{\\an4\\c&HFFFF00&}SECOND SCRIPT
`);
/** One font for the fonts list (a TrueType file of this machine when there is one; none otherwise — libass falls back). */
const FONTS = (() => {
  for (const file of ['/System/Library/Fonts/Supplemental/Trebuchet MS.ttf', '/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf']) {
    try { return [{ name: path.basename(file), bytes: fs.readFileSync(file) }]; } catch { /* not on this machine */ }
  }
  return [];
})();

/** A small JPEG that decodes (64×36 grey, made once by ffmpeg beside the media) for artwork and trickplay sheets: what
 *  it shows is not under test, that it decodes is (the stage and the strip swap only decoded pictures). */
function ensurePicture() {
  const file = path.join(CACHE, 'wiring-picture-64x36.jpg');
  if (!fs.existsSync(file)) {
    const ffmpeg = findFfmpeg();
    if (!ffmpeg) return null;
    const temporary = `${file}.${process.pid}.tmp.jpg`;
    const result = spawnSync(ffmpeg, ['-v', 'error', '-y', '-f', 'lavfi', '-i', 'color=c=0x505860:s=64x36', '-frames:v', '1', temporary], { stdio: ['ignore', 'ignore', 'pipe'] });
    if (result.status !== 0) throw new Error(`ffmpeg failed: ${String(result.stderr).slice(0, 400)}`);
    fs.renameSync(temporary, file);
  }
  return fs.readFileSync(file);
}

/**
 * A 120 s faststart MP4 (640×360 H.264 with noise, ≈ 2.4 Mb/s; two AAC tracks, English and French; a key frame every
 * 2 s) for Direct Play, made once with ffmpeg and cached beside the shell tests' media. Null without ffmpeg.
 */
function ensureWiringMedia() {
  const file = path.join(CACHE, 'wiring-2a-120s.mp4');
  const hls = ensureTestMedia();
  if (!hls) return null;
  if (!fs.existsSync(file)) {
    const ffmpeg = findFfmpeg();
    if (!ffmpeg) return null;
    fs.mkdirSync(CACHE, { recursive: true });
    const temporary = `${file}.${process.pid}.tmp.mp4`;
    const result = spawnSync(ffmpeg, ['-v', 'error', '-y',
      '-f', 'lavfi', '-i', `testsrc2=size=640x360:rate=30:duration=${MOVIE_SECONDS}`,
      '-f', 'lavfi', '-i', `sine=frequency=440:sample_rate=48000:duration=${MOVIE_SECONDS}`,
      '-f', 'lavfi', '-i', `sine=frequency=660:sample_rate=48000:duration=${MOVIE_SECONDS}`,
      '-map', '0:v', '-map', '1:a', '-map', '2:a', '-vf', 'noise=alls=24:allf=t',
      '-c:v', 'libx264', '-preset', 'ultrafast', '-b:v', '2200k', '-maxrate', '2300k', '-bufsize', '1100k',
      '-g', '60', '-keyint_min', '60', '-sc_threshold', '0', '-pix_fmt', 'yuv420p',
      '-c:a', 'aac', '-b:a', '64k', '-metadata:s:a:0', 'language=eng', '-metadata:s:a:1', 'language=fre',
      '-movflags', '+faststart', temporary], { stdio: ['ignore', 'ignore', 'pipe'] });
    if (result.status !== 0) throw new Error(`ffmpeg failed: ${String(result.stderr).slice(0, 400)}`);
    fs.renameSync(temporary, file);
  }
  const sizeBytes = fs.statSync(file).size;
  const ladder = ensureLadderMedia();
  if (!ladder) return null;
  return { file, sizeBytes, durationSeconds: MOVIE_SECONDS, bitrate: Math.round((sizeBytes * 8) / MOVIE_SECONDS), hlsDir: hls.hlsDir, ladder };
}

/**
 * The separate audio rendition: the 60 s HLS picture without its sound (`video/`) and its sound alone (`audio/`), each 2 s fMP4 segments on the same boundaries — what a demuxed session of
 * the server serves (a video variant plus `#EXT-X-MEDIA TYPE=AUDIO`). Made once with ffmpeg on first use (setAudioRendition),
 * never at createMediaApi; null without ffmpeg. → { video, audio } directories.
 */
function ensureDemuxedMedia() {
  const root = path.join(CACHE, 'demuxed-60s');
  const video = path.join(root, 'video');
  const audio = path.join(root, 'audio');
  const ready = (dir) => fs.existsSync(path.join(dir, 'index.m3u8')) && fs.existsSync(path.join(dir, 'init.mp4'));
  if (ready(video) && ready(audio)) return { video, audio };
  const ffmpeg = findFfmpeg();
  if (!ffmpeg) return null;
  const temporary = `${root}.${process.pid}.tmp`;
  fs.rmSync(temporary, { recursive: true, force: true });
  for (const [dir, map, codec] of [['video', '0:v', ['-c:v', 'libx264', '-preset', 'veryfast', '-b:v', '1500k', '-g', '60', '-keyint_min', '60', '-sc_threshold', '0', '-pix_fmt', 'yuv420p']],
    ['audio', '1:a', ['-c:a', 'aac', '-b:a', '96k']]]) {
    const out = path.join(temporary, dir);
    fs.mkdirSync(out, { recursive: true });
    const result = spawnSync(ffmpeg, ['-v', 'error', '-y', '-f', 'lavfi', '-i', 'testsrc2=size=640x360:rate=30', '-f', 'lavfi', '-i', 'sine=frequency=330:sample_rate=48000',
      '-t', '60', '-map', map, ...codec, '-f', 'hls', '-hls_time', '2', '-hls_playlist_type', 'vod', '-hls_segment_type', 'fmp4',
      '-hls_fmp4_init_filename', 'init.mp4', '-hls_segment_filename', path.join(out, '%d.m4s'), path.join(out, 'index.m3u8')], { stdio: ['ignore', 'ignore', 'pipe'] });
    if (result.status !== 0) throw new Error(`ffmpeg failed: ${String(result.stderr).slice(0, 400)}`);
  }
  fs.rmSync(root, { recursive: true, force: true });
  fs.renameSync(temporary, root);
  return { video, audio };
}

// ---- The catalog (ItemSummary / Version, the item detail) -------------------------------------------------------

/** What the server knows of a version but does not send: the copied video's average (its copy rate's video part), the
 *  credits marker (a chapter titled Credits), whether the fake has Direct Play bytes for it, its tracks' bitrates. */
const FACTS = new Map();

function buildCatalog(media) {
  const audio = [
    { index: 1, codec: 'aac', channels: 2, language: 'eng', title: 'English', default: true },
    { index: 2, codec: 'aac', channels: 2, language: 'fre', title: 'French', default: false },
  ];
  const subtitles = [
    { id: 'en1', source: 'external', codec: 'webvtt', language: 'eng', title: 'English', forced: false, default: false, imageBased: false },
    { id: 'fr1', source: 'external', codec: 'webvtt', language: 'fre', title: 'French', forced: false, default: false, imageBased: false },
  ];
  // The two AAC tracks are 64 kb/s each; the copied video averages the rest of the file.
  const copyVideo = Math.max(RUNG_BITS + 1, media.bitrate - 2 * 64_000);
  const version = (id, { label = '360p · H.264 · AAC Stereo', tracks = audio, credits = null, copy = copyVideo, width = 640, height = 360 } = {}) => {
    FACTS.set(id, { copyVideo: copy, credits, bytes: 'file', audioBits: 64_000 });
    return {
      id, label, edition: null, container: 'mp4', durationSeconds: media.durationSeconds, sizeBytes: media.sizeBytes, bitrate: media.bitrate,
      video: { codec: 'h264', profile: 'High', width, height, bitDepth: 8, frameRate: 30, hdr: null },
      audio: tracks, subtitles, episodes: null, playable: true, unplayableReason: null,
    };
  };
  // A recording the server can only transcode (MPEG-2 in MPEG-TS): one 360 rung, played from the fake's HLS rendition.
  const recording = (id) => {
    FACTS.set(id, { copyVideo: null, credits: null, bytes: 'hls', audioBits: 96_000 });
    return {
      id, label: '360p · MPEG-2 · AAC Stereo (recording)', edition: null, container: 'mpegts', durationSeconds: 60, sizeBytes: Math.round((60 * 1_600_000) / 8), bitrate: 1_600_000,
      video: { codec: 'mpeg2video', profile: 'Main', width: 640, height: 360, bitDepth: 8, frameRate: 30, hdr: null },
      audio: [audio[0]], subtitles: [], episodes: null, playable: true, unplayableReason: null,
    };
  };
  // A 1080p film whose keyframes are minutes apart, with an AC-3 track: no profile direct-plays AC-3 and the server
  // refuses the copy ("keyframes are up to N s apart"), so it is a transcode of the standard ladder, each rung a real
  // 180 s rendition of its own (1080 → 640×360 bytes, 720 → 426×240, 480 → 256×144; declared sizes in the master as the
  // server writes them, the bytes smaller). Its segments can be scripted `preparing` / `busy` /
  // `no_encoder` per rung (setCapacity), as a decode from a far keyframe or a cluster without the rung's encoder answers.
  const ladderFilm = (id) => {
    FACTS.set(id, { copyVideo: null, credits: null, bytes: 'ladder', audioBits: AUDIO_ENCODE_BITS, keyframesApart: 1000 });
    return {
      id, label: '1080p · H.264 · AC-3 Stereo', edition: null, container: 'matroska', durationSeconds: 180, sizeBytes: Math.round((180 * 6_000_000) / 8), bitrate: 6_000_000,
      video: { codec: 'h264', profile: 'High', width: 1920, height: 1080, bitDepth: 8, frameRate: 30, hdr: null },
      audio: [{ index: 1, codec: 'ac3', channels: 2, language: 'eng', title: 'English', default: true }], subtitles: [], episodes: null, playable: true, unplayableReason: null,
    };
  };
  const items = new Map();
  const add = (item) => items.set(item.id, item);
  const movie = (id, title, extra = {}) => add({
    id, type: 'movie', title, sortTitle: title.toLowerCase(), year: 2026, parent: null, grandparent: null, index: null, parentIndex: null,
    artistName: null, contentRating: 'PG', runtimeMinutes: 2, durationSeconds: media.durationSeconds, genres: ['Test'], communityRating: null,
    artwork: { poster: null, backdrop: null, logo: null, thumb: null, colors: null }, badges: ['SD'], addedAt: '2026-11-01T00:00:00Z', available: true,
    overview: `${title}: a synthetic test title.`, tagline: null, releaseDate: '2026-11-01', studio: null, versions: [version(id * 10 + 1)],
    cast: [], crew: [], trailers: [], related: [], chapters: [], ...extra,
  });
  // Movies 101–199: one per case (a title's cap is asked once; each case owns its title's state).
  const names = {
    101: 'Takeover', 102: 'Stopped', 103: 'Own Save', 104: 'Slow Link', 105: 'Seeks', 106: 'Card', 108: 'Lease', 109: 'Lapse',
    110: 'Idle', 111: 'Patch', 112: 'Events', 113: 'Reports', 114: 'Recreate Cap', 115: 'Lost Patch', 116: 'Release Offer', 120: 'Home',
  };
  const recordings = { 107: 'Bridge', 117: 'HLS Card', 118: 'HLS Recreate', 119: 'HLS Patch', 156: 'HLS Busy', 157: 'Recording 157', 158: 'Recording 158', 159: 'Recording 159' };
  for (let id = 101; id <= 160; id += 1) {
    if (recordings[id]) movie(id, `Wiring ${recordings[id]}`, { durationSeconds: 60, versions: [recording(id * 10 + 1)] });
    else movie(id, `Wiring ${names[id] ?? `Case ${id}`}`);
  }
  // Titles 161–169: the far-keyframe 1080p film above, one per case.
  // (movie() builds its default version — and its FACTS — after the extras are evaluated: the film's facts go in last.)
  for (let id = 161; id <= 169; id += 1) {
    movie(id, `Wiring Far Key ${id}`, { durationSeconds: 180, runtimeMinutes: 3, badges: ['HD'], versions: [] });
    items.get(id).versions = [ladderFilm(id * 10 + 1)];
  }
  // 191–194: the same film for the no_encoder recovery's and the busy card's cases, one per case;
  // 198, 199: the same for the slow-link cases (the line, the seeded first rung).
  for (const id of [191, 192, 193, 194, 198, 199]) {
    movie(id, `Wiring Far Key ${id}`, { durationSeconds: 180, runtimeMinutes: 3, badges: ['HD'], versions: [] });
    items.get(id).versions = [ladderFilm(id * 10 + 1)];
  }
  // 170: a file whose container starts at 1.5 s (StoreOffset: the server stores `position − start_time` and starts a session at `stored + start_time`; positions of the playback stay source PTS).
  movie(170, 'Wiring Offset');
  movie(171, 'Wiring Image Subs');
  movie(172, 'Wiring Styled Subs');
  FACTS.get(1701).storeOffset = 1.5;
  // 171: image subtitles: PGS, VobSub and DVB are burned in (a transcode, "image subtitles are burned in"); XSUB the
  // server cannot burn (422 subtitle_burnin_unavailable when asked for).
  items.get(171).versions[0].subtitles = [
    { id: 'pgs1', source: 'embedded', codec: 'hdmv_pgs_subtitle', language: 'eng', title: 'English', forced: false, default: false, imageBased: true },
    { id: 'vob1', source: 'embedded', codec: 'dvd_subtitle', language: 'eng', title: 'English', forced: false, default: false, imageBased: true },
    { id: 'dvb1', source: 'embedded', codec: 'dvb_subtitle', language: 'fre', title: 'French', forced: false, default: false, imageBased: true },
    { id: 'xsub1', source: 'embedded', codec: 'xsub', language: 'ger', title: 'German', forced: false, default: false, imageBased: true },
    { id: 'en1', source: 'external', codec: 'webvtt', language: 'eng', title: 'English (text)', forced: false, default: false, imageBased: false },
  ];
  // 172: a styled ASS track: `assUrl` + `styled`, the session's `subtitleFontsUrl`; its WebVTT stays `url`.
  items.get(172).versions[0].subtitles = [
    { id: 'ass1', source: 'embedded', codec: 'ass', language: 'eng', title: 'Signs', forced: false, default: false, imageBased: false, styled: true },
    { id: 'ass2', source: 'embedded', codec: 'ass', language: 'eng', title: 'Plain', forced: false, default: false, imageBased: false, styled: false },
    { id: 'ass3', source: 'embedded', codec: 'ass', language: 'eng', title: 'Second', forced: false, default: false, imageBased: false, styled: true },
  ];
  items.get(120).durationSeconds = 3600;
  items.get(120).runtimeMinutes = 60;
  // A file whose other tracks carry most of its bytes: its copied video averages 0.6 Mb/s of the 2.4 Mb/s, so a cap
  // between that copy and the file is a Direct Stream. (Declared: 0.5 Mb/s.)
  items.get(121).versions = [version(1211, { copy: 500_000 })];
  // A second audio track no device direct-plays (AC-3): choosing it is a PATCH, which the server answers with HLS.
  const ac3 = [audio[0], { ...audio[1], codec: 'ac3', channels: 6, title: 'French' }];
  for (const id of [122, 123, 124, 125, 145, 146]) items.get(id).versions = [version(id * 10 + 1, { tracks: ac3 })];
  // 195: the same for the case of a master answered `preparing` for its Original's init.
  movie(195, 'Wiring Master Preparing');
  items.get(195).versions = [version(1951, { tracks: ac3 })];
  // 173–179: one title per case, each its own; AC-3 French (a PATCH to switch on Direct Play).
  // 196, 197: the same for the cases of the picture's wait across the audio rendition's fragment.
  for (const id of [173, 174, 175, 176, 177, 178, 179, 196, 197]) {
    movie(id, `Wiring Hole ${id}`);
    items.get(id).versions = [version(id * 10 + 1, { tracks: ac3 })];
  }
  // 181, 182: recordings (HLS only); 183, 184: 1080p scope films like 160 (numeric qualities are PATCHes).
  for (const id of [181, 182]) {
    movie(id, `Wiring Recording ${id}`, { durationSeconds: 60 });
    items.get(id).versions = [recording(id * 10 + 1)];
  }
  // 180: a recording whose one rung's bytes are thin (the 256×144 ladder rendition, ~0.35 Mb/s, under its declared 843 kb/s):
  // a link between the two carries the picture without waits while reading slow against the rung.
  movie(180, 'Wiring Thin Recording', { durationSeconds: 180 });
  // 190: an HDR10 file the profile cannot take as it is (HEVC Main 10, PQ, in Matroska, no copy here): under a maxBitrate
  // cap the server transcodes it to the HDR rungs that fit (PlaybackDecider), for a profile that lists hdr10 and takes 10-bit HEVC
  // in MSE; tone-mapped SDR otherwise (its bytes are the fake's SDR file: the shapes are what is modelled).
  movie(190, 'Wiring HDR');
  Object.assign(items.get(190).versions[0], { container: 'mkv', video: { ...items.get(190).versions[0].video, codec: 'hevc', profile: 'Main 10', bitDepth: 10, hdr: 'hdr10' } });
  FACTS.get(1901).copyVideo = null;
  items.get(180).versions = [{ ...recording(1801), durationSeconds: 180 }];
  FACTS.get(1801).thin = true;
  // 185–189: the contract additions' cases (setContract).
  for (let id = 185; id <= 189; id += 1) movie(id, `Wiring Contract ${id}`);
  for (const id of [183, 184]) {
    movie(id, `Wiring Scope ${id}`, { badges: ['HD'] });
    items.get(id).versions = [version(id * 10 + 1, { label: '1080p · H.264 · AAC Stereo', width: 1920, height: 804 })];
  }
  // A credits marker (a chapter titled Credits at 100 s of 120): completion there, Up Next there.
  for (const id of [126, 127]) items.get(id).versions = [version(id * 10 + 1, { credits: 100 })];
  // A 1080p scope film (declared 1920×804, 2.39:1; the bytes are the same 640×360 MP4): a numeric quality below its
  // class is a transcode — its 720p rung is 1280×536, id "536" — so the Quality panel of its Direct Play session offers
  // 720p and 480p as PATCH rows.
  items.get(160).versions = [version(1601, { label: '1080p · H.264 · AAC Stereo', width: 1920, height: 804 })];
  items.get(160).badges = ['HD'];
  const showRef = { id: 200, type: 'show', title: 'Wiring Show', index: null, artwork: { poster: null, backdrop: null, logo: null, thumb: null, colors: null } };
  const seasonRef = { id: 201, type: 'season', title: 'Season 1', index: 1, artwork: showRef.artwork };
  const episode = (id, index, versions) => add({
    ...items.get(101), id, type: 'episode', title: `Episode ${index}`, sortTitle: `episode ${index}`, parent: seasonRef, grandparent: showRef,
    index, parentIndex: 1, show: showRef, season: seasonRef, versions, previousEpisode: null, nextEpisode: null,
  });
  episode(211, 1, [version(2111)]);
  // Two versions: a create cannot name tracks by index for the version the server will pick (track-carry.js); credits at
  // 100 s (Up Next and completion there).
  episode(212, 2, [version(2121, { credits: 100 }), version(2122, { label: '360p · H.264 · AAC Stereo (Director\'s cut)', credits: 100 })]);
  episode(213, 3, [version(2131)]);
  episode(214, 4, [version(2141)]);
  items.get(211).nextEpisode = summary(items.get(212));
  items.get(212).nextEpisode = summary(items.get(213));
  items.get(213).nextEpisode = summary(items.get(214));
  add({ ...showRef, sortTitle: 'wiring show', year: 2026, parent: null, grandparent: null, parentIndex: null, artistName: null, contentRating: 'PG', runtimeMinutes: null, durationSeconds: null, genres: ['Test'], communityRating: null, badges: [], addedAt: '2026-11-01T00:00:00Z', available: true, overview: 'A synthetic show.', tagline: null, status: 'ended', seasons: [], nextEpisode: null, cast: [], crew: [], trailers: [], related: [] });
  add({ ...seasonRef, sortTitle: 'season 1', year: 2026, parent: showRef, grandparent: null, parentIndex: null, artistName: null, contentRating: 'PG', runtimeMinutes: null, durationSeconds: null, genres: [], communityRating: null, badges: [], addedAt: '2026-11-01T00:00:00Z', available: true });
  // The show page (the banner case): its one season and that season's four episodes.
  items.get(200).seasons = [{ ...seasonRef, year: 2026, episodeCount: 4 }];
  items.get(201).episodes = [211, 212, 213, 214].map((id) => summary(items.get(id)));
  return items;
}

const DETAIL_ONLY = ['overview', 'tagline', 'releaseDate', 'studio', 'versions', 'cast', 'crew', 'trailers', 'related', 'chapters', 'show', 'season', 'previousEpisode', 'nextEpisode', 'status', 'seasons'];
function summary(item) {
  const out = { ...item };
  for (const key of DETAIL_ONLY) delete out[key];
  return out;
}

// ---- The stub --------------------------------------------------------------------------------------------------------

function createMediaApi({ heartbeatSeconds = 10, leaseMs = LEASE_MS, sweepMs = SWEEP_MS, resumeFrameMs = 1500, picture: ownPicture = null } = {}) {
  const media = ensureWiringMedia();
  if (!media) return null;
  // Every artwork answer: a flat 64×36 picture, or the case's own (`picture`, a JPEG Buffer).
  const picture = ownPicture ?? ensurePicture();
  const upstream = createFakeUpstream({ media: null });
  const items = buildCatalog(media);
  const options = { heartbeatSeconds, leaseMs, sweepMs, resumeFrameMs, patchNewSession: false };
  // The server's second clock read after the lease renewal's (ShouldSaveProgress(_manager.Now)): measured ≤ 2 ms on the
  // real server; a case can make it longer.
  let dueDelayMs = 1;
  // The contract members (setContract); each off = an older server without it.
  // leaseEcho: false, or the lease in seconds the answers name (`leaseSeconds`) and their expiresAt is renewal + it.
  // tokenRevoked: `session.ended` {access | revoked} and that session's 410 say whether the change that ended it revoked
  // this device's token (absent on a server without it).
  // The fake is the CURRENT server by default (NEW_SERVER) — every member on; setContract(OLD_SERVER) (or any member off)
  // is an older server without these members, so the fallback paths stay tested.
  //   perBearer: an `access` / `revoked` 410 says `tokenRevoked` of the token the REQUEST carries — true only when the
  //     end revoked a token and this bearer no longer validates (a request that passed the auth gate before the end: held or
  //     in flight), false while it validates (a token minted after the re-authentication); off = the end's own.
  //   pinRequired: beside `tokenRevoked: true` on `session.ended` and the 410, when the end changed the session's own
  //     profile (endSession's `pinRequired`; setPin) — true: the profile has a PIN now; false: it has none.
  //   pinRenewal: GET /server's `features.pinRenewal`, the renewal rule this fake renews by (upstream.cjs advertiseRule).
  // NO_SIGNED_OUT_SERVER is a server without `signedOut`, where `pinRequired` may ride beside a device sign-out.
  //   signedOut: beside `tokenRevoked: true` on `session.ended` and the 410 when the end signed this device out
  //     ("device") or took the profile off it ("profile") — never with `pinRequired`; GET /server's
  //     `features.accessEndSignedOut: true`. endSession's `signedOut` is sent as given (a case may send an unknown value).
  const contract = { ...NEW_SERVER };
  const demuxedTitles = new Map(); // itemId → { delayMs }: titles whose HLS sessions serve a separate audio rendition (setAudioRendition)
  /** The `tokenRevoked` member an end of `reason` carries on this contract ({} when it carries none: absent, never null). */
  const saidRevoked = (reason, tokenRevoked) => (contract.tokenRevoked && (reason === 'access' || reason === 'revoked') && typeof tokenRevoked === 'boolean' ? { tokenRevoked } : {});
  /** The `pinRequired` member beside a `tokenRevoked: true` ({} otherwise: absent, never null). */
  const saidPin = (tokenRevoked, pinRequired) => (contract.pinRequired && tokenRevoked === true && typeof pinRequired === 'boolean' ? { pinRequired } : {});
  /** `signedOut` beside a `tokenRevoked: true` — and then no `pinRequired` (no PIN can help); {} otherwise. */
  const saidEnd = (tokenRevoked, pinRequired, signedOut) => (contract.signedOut && tokenRevoked === true && signedOut !== null && signedOut !== undefined
    ? { signedOut } : saidPin(tokenRevoked, pinRequired));
  const echoLease = () => (Number(contract.leaseEcho) > 0 ? Number(contract.leaseEcho) * 1000 : LEASE_MS);
  const states = new Map(); // itemId → userState (server side)
  const lastFile = new Map(); // itemId → the version last played (server side only)
  const sessions = new Map(); // sessionId → session record (tombstones included, until restart())
  const streams = new Set(); // open /events responses
  const log = [];
  const once = []; // [{ kind, match(info), status, body }]
  // ms before the answers of that route (progress: the save is made on arrival, the answer comes late — a slow return path)
  const delays = { create: 0, patch: 0, item: 0, progressAnswer: 0, events: 0, token: 0 }; // token: each POST /auth/token (a slow mint)
  // Progress reports wait unanswered until `until` (a device asleep, a link down), or until released.
  let progressHold = { until: 0, release: () => {}, released: Promise.resolve() };
  // Direct Play files (and HLS media segments when `hls`): unlimited, or `bps` after `freeBytes` — one link, whatever the
  // session (the replacement of a session gets no second free burst); `at` paces it.
  const link = { bps: null, freeBytes: 0, sent: 0, at: 0, hls: false };
  let seekShape = null; // { fastBytes, holdMs, slowBytes, slowBps } for a request that starts past byte 0
  let home = null;
  let skew = 0; // the server's clock − this machine's (ms)
  // HLS media segments answer 503 capacity (no encoder free), after holding the request `holdMs` as the server does
  // (the contract: "Segment GETs may block up to ~20 s, then 503 capacity"); null: as usual.
  let busy = null;
  // itemId → { [variantId]: rule, producers?: { [variantId]: label } } (setCapacity; capacityAnswer above).
  const capacityRules = new Map();
  const dropped = new Set(); // event names the app never receives (a lost event)
  const preferences = { audioLanguage: null, subtitleLanguage: null, subtitleMode: 'foreign', autoForcedSubtitles: true, autoplayNext: true };
  let sweeper = null;
  const timers = new Set();

  const now = () => Date.now();
  /** The server's clock (this machine's, moved by `skew`) as ms and as its JSON form (milliseconds, Z). */
  const serverMs = (ms = now()) => ms + skew;
  const iso = (ms = now()) => new Date(serverMs(ms)).toISOString();
  const later = (ms, fn) => {
    const timer = setTimeout(() => {
      timers.delete(timer);
      fn();
    }, ms);
    timers.add(timer);
  };
  const record = (entry) => {
    const row = { at: now(), ...entry };
    log.push(row);
    return row;
  };
  const send = (res, status, body, headers = {}) => {
    const text = body === undefined ? '' : JSON.stringify(body);
    res.writeHead(status, { 'Content-Type': 'application/json; charset=utf-8', 'Content-Length': Buffer.byteLength(text), 'Cache-Control': 'private, no-store', ...headers });
    res.end(text);
    return true;
  };
  const error = (res, status, code, message, extra = {}) => send(res, status, { error: code, message, ...extra });
  /** `503 capacity` as the server writes it (MediaApiError): body `{ error, message, retryAfterSeconds,
   *  reason?, readyInSeconds? }` and the `Retry-After` header with the same seconds (no-store). */
  const capacityError = (res, retryAfter, extra = {}, message = 'This part of the video is still being prepared. Try again shortly.', headers = {}) =>
    send(res, 503, { error: 'capacity', message, retryAfterSeconds: retryAfter, ...extra }, { 'Retry-After': String(retryAfter), 'Cache-Control': 'no-store', ...headers });
  const masterHolds = new Map(); // itemId → { count, holdMs } (masterBusy)
  let answerGate = null; // holdAnswers(): progress answers wait for the case's release
  const frameKeys = new Set(); // `artwork/{key}` of every resume frame the fake made or was given (private, no-store)
  let admission = null; // the create's scripted 503 (setAdmission)
  const assScripts = new Map(); // track id → the script served for it instead of the fixture's (setAssScript)
  const extracted = new Set(); // `${versionId}:${trackId}` of every ASS script the fake has extracted (served once)
  let assUnavailable = 0; // the next .ass requests answered 503 capacity, Retry-After 10 (failAss)
  const readBody = (req) => new Promise((resolve) => {
    let text = '';
    req.on('data', (chunk) => { text += chunk; });
    req.on('end', () => { try { resolve(text ? JSON.parse(text) : {}); } catch { resolve(undefined); } });
  });
  const wait = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
  const authorized = (req) => {
    const entry = upstream.accessTokens.get((req.headers.authorization || '').replace(/^Bearer /, ''));
    return Boolean(entry && entry.expiresAt > now());
  };
  const takeOnce = (kind, info) => {
    const index = once.findIndex((entry) => entry.kind === kind && (!entry.match || entry.match(info)));
    return index >= 0 ? once.splice(index, 1)[0] : null;
  };
  const versionOf = (session) => items.get(session.itemId)?.versions?.find((v) => v.id === session.versionId) ?? null;
  const factsOf = (version) => FACTS.get(version?.id) ?? { copyVideo: null, credits: null, bytes: 'file', audioBits: 64_000 };
  const episodesOf = (showId) => [...items.values()].filter((entry) => entry.type === 'episode' && entry.show?.id === showId).sort((a, b) => a.index - b.index);
  const playedAt = (state) => (state?.lastPlayedAt ? Date.parse(state.lastPlayedAt) : -Infinity);

  /** A title's user state as the server sends it: a container's counts; a resume frame only while in progress. */
  function stateOf(id) {
    const item = items.get(id);
    if (item?.type === 'show' || item?.type === 'season') {
      const leaves = episodesOf(item.type === 'show' ? id : item.parent?.id ?? 200).filter((entry) => item.type === 'show' || entry.season?.id === id);
      const watched = leaves.filter((entry) => states.get(entry.id)?.completed).length;
      const last = leaves.map((entry) => states.get(entry.id)?.lastPlayedAt).filter(Boolean).sort().at(-1) ?? null;
      return { positionSeconds: 0, completed: leaves.length > 0 && watched === leaves.length, inMyList: false, playCount: 0, lastPlayedAt: last, leafCount: leaves.length, watchedLeafCount: watched, newLeafCount: 0 };
    }
    const state = { positionSeconds: 0, completed: false, inMyList: false, playCount: 0, lastPlayedAt: null, leafCount: null, watchedLeafCount: null, newLeafCount: null, ...(states.get(id) ?? {}) };
    if (state.completed || !(state.positionSeconds > 0)) delete state.resumeFrame;
    // The duration of the version the position was saved in — the one played last — while
    // the title is in progress; omitted otherwise (not completed, a position, a known version).
    delete state.durationSeconds;
    const played = items.get(id)?.versions?.find((version) => version.id === lastFile.get(id));
    if (!state.completed && state.positionSeconds > 0 && Number(played?.durationSeconds) > 0) state.durationSeconds = Math.round(played.durationSeconds * 1000) / 1000;
    return state;
  }
  const withState = (item) => ({ ...item, userState: stateOf(item.id) });

  function push(name, data) {
    const text = `event: ${name}\ndata: ${JSON.stringify(data)}\n\n`;
    const lost = dropped.has(name);
    // delays.events: user-state events reach the app this much later (a slow event stream), in order.
    const late = name === 'userState.changed' ? delays.events : 0;
    if (!lost && late > 0) {
      const timer = setTimeout(() => {
        timers.delete(timer);
        for (const res of streams) res.write(text);
      }, late);
      timers.add(timer);
    } else if (!lost) for (const res of streams) res.write(text);
    record({ kind: 'event', name, data, lost, late });
  }

  /** An episode's show's next-up (NextUpResolver): the episode in progress played last, else the first later
   *  episode not completed after the one completed last, else (nothing played) the first. */
  function nextUp(item) {
    if (item?.type !== 'episode') return null;
    const episodes = episodesOf(item.show?.id);
    const going = episodes.filter((entry) => !states.get(entry.id)?.completed && states.get(entry.id)?.positionSeconds > 0)
      .sort((a, b) => playedAt(states.get(b.id)) - playedAt(states.get(a.id)))[0];
    if (going) return summary(withState(going));
    const done = episodes.filter((entry) => states.get(entry.id)?.completed).sort((a, b) => playedAt(states.get(b.id)) - playedAt(states.get(a.id)))[0];
    const next = done ? episodes.find((entry) => entry.index > done.index && !states.get(entry.id)?.completed) : episodes[0];
    return next ? summary(withState(next)) : null;
  }

  /** The change as the server announces it: the item, its ancestors, and an episode's next-up (StateChange); a resume
   *  frame's change is the item alone (ResumeFrames). */
  function announce(itemId, { frame = false, writer = null } = {}) {
    const item = items.get(itemId);
    // writerEcho: a write a playback session's progress or DELETE made names that session on EVERY entry it touched —
    // the title and its ancestors (UserStateService); any other write leaves `writer` out (absent, never null:
    // [JsonIgnore(WhenWritingNull)]).
    const named = contract.writerEcho && writer ? { writer: { sessionId: writer } } : {};
    const changed = [{ id: itemId, userState: stateOf(itemId), ...named }];
    if (!frame) for (const ancestor of [item?.parent, item?.grandparent]) if (ancestor?.id) changed.push({ id: ancestor.id, userState: stateOf(ancestor.id), ...named });
    push('userState.changed', { changed, truncated: false, nextEpisode: frame ? null : nextUp(item) });
  }

  /** Another device's write to the title (its own session's save): stored, then announced (StateChange). A play is
   *  counted when it completes a title not completed before (as that session would). */
  function writeState(itemId, change, { writerOf = null, session = true } = {}) {
    const item = items.get(itemId);
    const before = states.get(itemId) ?? {};
    const next = { ...stateOf(itemId), ...before, lastPlayedAt: iso(), ...change };
    if (typeof change.resumeFrame === 'string' && change.resumeFrame.startsWith(API)) frameKeys.add(change.resumeFrame.slice(API.length));
    if (item && Number.isFinite(next.positionSeconds) && !change.completed && next.positionSeconds >= COMPLETION * (item.durationSeconds ?? Infinity)) {
      next.completed = true;
      next.positionSeconds = 0;
    }
    if (next.completed && !before.completed && change.playCount === undefined) next.playCount = (before.playCount ?? 0) + 1;
    for (const key of ['leafCount', 'watchedLeafCount', 'newLeafCount']) delete next[key];
    states.set(itemId, next);
    // Another device's session wrote it (writerEcho names that session when the case gives one, else an id of its own); `session:
    // false` — a write no playback session made (PUT /items/{id}/state, a watched toggle: no `writer`).
    announce(itemId, { writer: session ? writerOf ?? 'ps_anotherDevice0000000001' : null });
    return stateOf(itemId);
  }

  // ---- Decisions (PlaybackDecider) ----

  const has = (list, value) => (list ?? []).some((entry) => (entry?.codec ?? entry) === value);

  /** The selected audio track: the asked index, else the preferences' language, else the default. */
  function selectedAudio(version, audioIndex) {
    if (Number.isInteger(audioIndex)) return version.audio.find((track) => track.index === audioIndex) ?? null;
    const wanted = language(preferences.audioLanguage);
    return (wanted && [...version.audio].sort((a, b) => Number(b.default) - Number(a.default)).find((track) => language(track.language) === wanted))
      || version.audio.find((track) => track.default) || version.audio[0] || null;
  }

  /** SubtitleDefaults.Choose over the version's text tracks (no forced one when autoForcedSubtitles is off). */
  function defaultSubtitle(version, audio) {
    const tracks = version.subtitles.filter((track) => !track.imageBased && (preferences.autoForcedSubtitles !== false || !track.forced));
    const wanted = language(preferences.subtitleLanguage ?? preferences.audioLanguage);
    const spoken = language(audio?.language);
    const full = (lang) => tracks.find((track) => !track.forced && language(track.language) === lang) ?? null;
    const forced = (lang) => tracks.find((track) => track.forced && language(track.language) === lang) ?? null;
    switch (preferences.subtitleMode ?? 'foreign') {
      case 'never':
        return null;
      case 'always':
        return (wanted ? full(wanted) : tracks.find((track) => !track.forced && track.default) ?? null) ?? (wanted ? forced(wanted) : null);
      case 'forced':
        return forced(wanted ?? spoken) ?? forced(spoken);
      default: // 'foreign'
        if (wanted && spoken && wanted !== spoken) return full(wanted) ?? forced(wanted);
        return forced(wanted ?? spoken);
    }
  }

  /**
   * PlaybackDecider for this catalog: Direct Play, else Direct Stream, else a transcode under the cap, with the variants
   * the server lists (and TranscodeRungPlanner's rungs).
   */
  function decide(version, profile, { maxBitrate = null, audioIndex = null, quality = 'auto', burn = null } = {}) {
    const facts = factsOf(version);
    // An image subtitle burned in (burn-in blocks Direct Play and the copy): the one 360 rung, transcoded with it.
    if (burn) {
      const cap = Number(maxBitrate) > 0 ? Number(maxBitrate) : null;
      const track = selectedAudio(version, audioIndex);
      const rung = { id: '360', label: '480p', height: 360, bitrate: Math.min(RUNG_BITS, Math.max(RUNG_FLOOR, (cap ?? Infinity) - AUDIO_ENCODE_BITS)), codec: 'h264', hdr: null, quality: '480' };
      return { method: 'transcode', audioIndex: track?.index ?? null, variants: [rung], burn, transcode: { reason: 'image subtitles are burned in', nodes: [], limitedBy: null } };
    }
    const cap = Number(maxBitrate) > 0 ? Number(maxBitrate) : null;
    const track = selectedAudio(version, audioIndex);
    const dp = profile.directPlay ?? {};
    // A numeric quality keeps the Original only when its class is not above it (QualityClass.Keeps); every 640×360
    // file is of the 480 class, which every quality keeps.
    const sourceClass = classOf(version.video.width, version.video.height);
    const asked = /^\d+$/.test(String(quality)) ? Number(quality) : null;
    const wantsLower = asked !== null && sourceClass > asked;
    const dpBlock = !(dp.containers ?? []).includes(version.container) ? `container ${version.container} not supported`
      : !has(dp.videoCodecs, version.video.codec) ? `video codec ${version.video.codec} not supported`
        : wantsLower ? `quality ${asked}p requested`
          : cap !== null && version.bitrate > cap ? 'bitrate above the requested cap'
            : track && (NEVER_DIRECT_AUDIO.has(track.codec) || !(dp.audioCodecs ?? []).includes(track.codec)) ? `audio codec ${track.codec} not supported`
              : track && !track.default && !profile.audioTrackSwitching ? 'audio track switching not supported' : null;
    const originalLabel = `Original · ${sourceClass}p`;
    if (facts.bytes === 'ladder') {
      // No copy (CopyBlocker: keyframes too far apart); the standard ladder under the asked quality and the
      // cap (TranscodeRungPlanner: the copy-free 16:9 ladder; a cap keeps the rungs whose bitrate plus the encoded audio fit, else the
      // bottom one, as BitrateFor's floor would).
      const audioBits = AUDIO_ENCODE_BITS;
      let rungs = LADDER_RUNGS.filter(([h]) => asked === null || h <= asked)
        .filter(([, , bits]) => cap === null || bits + audioBits <= cap)
        .map(([h, w, bits]) => ({ id: String(h), label: `${h}p`, height: h, width: w, bitrate: bits, codec: 'h264', hdr: null, quality: String(h) }));
      if (!rungs.length) rungs = [{ id: '480', label: '480p', height: 480, width: 854, bitrate: Math.max(RUNG_FLOOR, (cap ?? 1_500_000) - audioBits), codec: 'h264', hdr: null, quality: '480' }];
      return { method: 'transcode', audioIndex: track?.index ?? null, variants: rungs.map(({ width, ...variant }) => variant),
        transcode: { reason: `keyframes are up to ${facts.keyframesApart} s apart`, nodes: [], limitedBy: null } };
    }
    if (!dpBlock) {
      if (facts.bytes !== 'file') throw new Error(`the fake has no Direct Play bytes for version ${version.id}`);
      return { method: 'directPlay', audioIndex: track?.index ?? null, variants: [{ id: 'orig', label: originalLabel, height: version.video.height, bitrate: version.bitrate, codec: 'h264', hdr: null, quality: 'original' }], transcode: null };
    }
    if (sourceClass > 480) {
      // Only what the cases ask of the 1080p file is modelled: a lower quality without a cap — no copy (CopyBlocker:
      // "a lower quality was requested"), the SDR ladder fitted into the asked box: the top rung, then each
      // standard rung clearly below it, cheaper and smaller (TranscodeRungPlanner; RungVariant:
      // id = height, label and quality = class).
      if (!wantsLower || cap !== null) throw new Error(`the fake does not plan version ${version.id} this way (quality ${quality}, cap ${cap})`);
      const { width, height } = version.video;
      const maxWidth = Math.min(1920, even((asked * 16) / 9));
      const maxHeight = Math.min(1080, asked);
      const ladder = [fitBox(width, height, maxWidth, maxHeight)];
      for (const [boxHeight, , boxWidth] of STANDARD_RUNGS) {
        if (boxWidth > maxWidth || boxHeight > maxHeight) continue;
        const [w, h] = fitBox(width, height, boxWidth, boxHeight);
        const last = ladder.at(-1);
        if (h > ladder[0][1] - 40 || rungBitrate(w, h) >= rungBitrate(...last) || h >= last[1]) continue;
        ladder.push([w, h]);
      }
      const rungs = ladder.map(([w, h]) => ({ id: String(h), label: `${classOf(w, h)}p`, height: h, bitrate: rungBitrate(w, h), codec: 'h264', hdr: null, quality: String(classOf(w, h)) }));
      return { method: 'transcode', audioIndex: track?.index ?? null, variants: rungs, transcode: { reason: 'a lower quality was requested', nodes: [], limitedBy: null } };
    }
    // Under a cap, an HDR source for a profile that lists its kind and takes
    // 10-bit HEVC in MSE gets HDR rungs (HEVC Main 10, the source's range) — each rung clamped to the cap, not filtered;
    // its label "<class>p HDR10". Otherwise the SDR transcode below (tone-mapped).
    const hdrKind = version.video.hdr;
    const hevc10 = (profile.mse?.videoCodecs ?? []).some((codec) => (codec?.codec ?? codec) === 'hevc' && Number(codec?.maxBitDepth ?? 0) >= 10);
    if (hdrKind && cap !== null && !wantsLower && (profile.hdr ?? []).includes(hdrKind) && hevc10 && facts.copyVideo === null) {
      const bits = Math.min(RUNG_BITS, Math.max(RUNG_FLOOR, cap - AUDIO_ENCODE_BITS));
      const variants = [{ id: '360', label: `480p ${hdrKind === 'hlg' ? 'HLG' : 'HDR10'}`, height: 360, bitrate: bits, codec: 'hevc', hdr: hdrKind, quality: '480' }];
      return { method: 'transcode', audioIndex: track?.index ?? null, variants, transcode: { reason: 'bitrate above the requested cap', nodes: [], limitedBy: null } };
    }
    // An AAC-LC track is copied when the profile's MSE takes AAC; anything else is encoded.
    const copiedAudio = track && track.codec === 'aac' && (profile.mse?.audioCodecs ?? []).includes('aac');
    const audioBits = !track ? 0 : copiedAudio ? facts.audioBits : AUDIO_ENCODE_BITS;
    const copyable = facts.copyVideo !== null && has(profile.mse?.videoCodecs, version.video.codec);
    const copyRate = copyable ? facts.copyVideo + audioBits : Infinity;
    const rung = (limit) => ({ id: '360', label: '480p', height: 360, bitrate: Math.min(RUNG_BITS, Math.max(RUNG_FLOOR, limit - audioBits)), codec: 'h264', hdr: null, quality: '480' });
    if (copyable && (cap === null || copyRate <= cap)) {
      const copyCap = facts.copyVideo + audioBits;
      const lower = rung(Math.min(cap ?? Infinity, copyCap));
      const variants = [{ id: 'orig', label: 'Original · 480p', height: 360, bitrate: facts.copyVideo, codec: 'h264', hdr: null, quality: 'original' }];
      if (lower.bitrate < facts.copyVideo) variants.push(lower);
      return { method: 'directStream', audioIndex: track?.index ?? null, variants, transcode: { reason: dpBlock, nodes: [], limitedBy: null } };
    }
    const reason = copyable ? 'bitrate above the requested cap' : `video codec ${version.video.codec} not supported`;
    return { method: 'transcode', audioIndex: track?.index ?? null, variants: [rung(cap ?? Infinity)], transcode: { reason, nodes: [], limitedBy: null } };
  }

  /** The renditions a decision serves (PlaybackSessionService SameRenditions): unchanged → the same URLs and plan. Direct Play
   *  serves one audio track; HLS lists every track in its audio group, so only its video variants count there. */
  const renditionKey = (decision) => JSON.stringify([decision.method, decision.method === 'directPlay' ? decision.audioIndex : decision.variants.map((v) => [v.id, v.bitrate]), decision.burn ?? null]);
  /** The image track a subtitle id burns in (null for none / a text track); `refused`: one the server cannot burn (XSUB). */
  const burnOf = (version, subtitleId) => {
    const track = subtitleId ? version.subtitles.find((entry) => entry.id === subtitleId && entry.imageBased) : null;
    return track ? { id: track.id, refused: !BURNS.has(track.codec) } : null;
  };
  const BURN_REFUSED = { error: 'subtitle_burnin_unavailable', message: 'This image subtitle cannot be burned in on this server; choose a text subtitle or none.' };
  /** StoreOffset: a position of the playback ↔ the stored resume position (the file's start time less TimelineShift,
   *  which the fake's plans keep at 0). */
  const offsetOf = (version) => Number(factsOf(version).storeOffset) || 0;

  function sessionView(record, startPositionSeconds = record.startPositionSeconds) {
    const item = items.get(record.itemId);
    const version = versionOf(record);
    const id = record.sessionId;
    const direct = record.method === 'directPlay';
    const profile = record.profile ?? {};
    const switches = Boolean(profile.audioTrackSwitching);
    return {
      sessionId: id, itemId: item.id, versionId: version.id, method: record.method,
      playbackUrl: direct ? `${API}playback/sessions/${id}/file` : `${API}playback/sessions/${id}/master.m3u8`,
      mimeType: direct ? 'video/mp4' : 'application/vnd.apple.mpegurl',
      durationSeconds: version.durationSeconds, startPositionSeconds,
      variants: record.variants.map((variant) => ({ ...variant })),
      audioTracks: version.audio.map((track) => ({
        index: track.index, label: `${track.title} · ${track.channels >= 6 ? '5.1' : 'Stereo'}`, language: track.language, codec: track.codec, channels: track.channels,
        selected: track.index === record.audioIndex,
        inPlaylist: direct ? switches && (profile.directPlay?.audioCodecs ?? []).includes(track.codec) && !NEVER_DIRECT_AUDIO.has(track.codec) : true,
      })),
      subtitleTracks: subtitleLabels(version.subtitles).map((label, i) => {
        const track = version.subtitles[i];
        return {
          id: track.id, label, language: track.language, forced: track.forced, imageBased: track.imageBased,
          selected: track.id === record.subtitleId, url: track.imageBased ? null : `${API}playback/sessions/${id}/subtitles/${track.id}.vtt`,
          // `styled` only once the script was extracted for this file (extraction is the .ass route's, or the selected
          // track's prewarm after the create's answer): absent, not null, until then.
          ...(track.codec === 'ass' ? { assUrl: `${API}playback/sessions/${id}/subtitles/${track.id}.ass`, ...(extracted.has(`${version.id}:${track.id}`) ? { styled: track.styled } : {}) } : {}),
          ...(track.codec ? { codec: track.codec } : {}),
        };
      }),
      ...(version.subtitles.some((track) => track.codec === 'ass') ? { subtitleFontsUrl: `${API}playback/sessions/${id}/fonts` } : {}),
      chapters: [],
      markers: { introStartSeconds: null, introEndSeconds: null, creditsStartSeconds: factsOf(version).credits },
      trickplayUrl: null,
      next: item.nextEpisode ? withState(item.nextEpisode) : null,
      heartbeatSeconds: options.heartbeatSeconds, expiresAt: iso(record.renewedAt + echoLease()),
      transcode: record.transcode,
      // leaseEcho: the lease and the server's clock on the answer.
      ...(contract.leaseEcho ? { leaseSeconds: echoLease() / 1000, serverTime: iso() } : {}),
    };
  }

  const live = () => [...sessions.values()].filter((s) => !s.ended);
  const activeSessions = () => live().map((s) => ({ sessionId: s.sessionId, deviceName: 'Wiring test', item: summary(withState(items.get(s.itemId))), startedAt: iso(s.createdAt), method: s.method }));
  const newId = () => `ps_${[...crypto.randomBytes(22)].map((byte) => BASE62[byte % 62]).join('')}`;

  /** Adopts a decision as the session's playback: the same renditions keep their plan, new ones retire the old. */
  function play(session, decision) {
    const key = renditionKey(decision);
    if (session.renditions !== key) {
      if (session.renditions) session.retired.push({ plan: session.plan, method: session.method, until: now() + REPLACED_GRACE_MS });
      session.plan += 1;
      session.renditions = key;
    }
    Object.assign(session, { method: decision.method, variants: decision.variants, transcode: decision.transcode, audioIndex: decision.audioIndex });
  }

  // Create's body fields accept numeric strings (the Web JSON defaults, PlayerJson).
  const numberish = (value) => (typeof value === 'string' && value.trim() !== '' && Number.isFinite(Number(value)) ? Number(value) : value);

  function create(raw) {
    if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return { status: 400, body: { error: 'bad_request', message: 'A JSON body is required.' } };
    const body = { ...raw };
    for (const key of ['itemId', 'versionId', 'startPositionSeconds', 'audioIndex', 'maxBitrate']) body[key] = numberish(body[key]);
    const problems = [];
    if (!(Number.isInteger(body.itemId) && body.itemId > 0)) problems.push('itemId must be a positive id');
    if (body.versionId !== null && body.versionId !== undefined && !(Number.isInteger(body.versionId) && body.versionId > 0)) problems.push('versionId must be a positive id');
    if (body.startPositionSeconds !== null && body.startPositionSeconds !== undefined && !(Number.isFinite(body.startPositionSeconds) && body.startPositionSeconds >= 0)) problems.push('startPositionSeconds must be ≥ 0');
    if (body.quality !== undefined && body.quality !== null && !QUALITIES.has(body.quality)) problems.push('quality must be one of auto, original, 2160, 1080, 720, 480');
    if (body.maxBitrate !== undefined && body.maxBitrate !== null && !(Number.isInteger(body.maxBitrate) && body.maxBitrate > 0)) problems.push('maxBitrate must be a positive integer');
    if (body.subtitleId !== undefined && body.subtitleId !== null && !(typeof body.subtitleId === 'string' && SUBTITLE_ID.test(body.subtitleId))) problems.push('subtitleId must be a subtitle id, "off" or null');
    if (!body.profile || typeof body.profile !== 'object') problems.push('profile is required');
    if (problems.length) return { status: 400, body: { error: 'bad_request', message: `${problems.join('; ')}.` } };
    if (live().length >= MAX_STREAMS) return { status: 429, body: { error: 'stream_limit', message: 'Too many streams.', activeSessions: activeSessions() } };
    const item = items.get(body.itemId);
    if (!item) return { status: 404, body: { error: 'not_found', message: 'Item not found.' } };
    if (!item.versions) return { status: 400, body: { error: 'bad_request', message: 'Only a movie or an episode can be played.' } };
    let version;
    if (body.versionId === null || body.versionId === undefined) version = item.versions.find((v) => v.id === lastFile.get(item.id)) ?? item.versions[0];
    else version = item.versions.find((v) => v.id === body.versionId);
    if (!version) return { status: 404, body: { error: 'not_found', message: 'No such version of this title.' } };
    if (Number.isInteger(body.audioIndex) && !version.audio.some((track) => track.index === body.audioIndex)) {
      return { status: 400, body: { error: 'bad_request', message: 'audioIndex is not an audio stream of this version.' } };
    }
    if (typeof body.subtitleId === 'string' && body.subtitleId !== 'off' && !version.subtitles.some((track) => track.id === body.subtitleId)) {
      return { status: 400, body: { error: 'bad_request', message: 'subtitleId is not a subtitle track of this version.' } };
    }
    const profile = body.profile;
    const quality = body.quality ?? 'auto';
    const asked = typeof body.subtitleId === 'string' && body.subtitleId !== 'off' ? burnOf(version, body.subtitleId) : null;
    if (asked?.refused) return { status: 422, body: BURN_REFUSED };
    const preferred = typeof body.subtitleId === 'string' ? null : defaultSubtitle(version, selectedAudio(version, body.audioIndex));
    // A default image track the server cannot burn is dropped and the session decided without it.
    const fallback = preferred && burnOf(version, preferred.id)?.refused ? null : preferred;
    const subtitleId = typeof body.subtitleId === 'string' ? (body.subtitleId === 'off' ? null : body.subtitleId) : fallback?.id ?? null;
    const burn = burnOf(version, subtitleId)?.id ?? null;
    const decision = decide(version, profile, { maxBitrate: body.maxBitrate, audioIndex: body.audioIndex, quality, burn });
    // Admission (PlaybackSessionService): scripted with setAdmission — a transcode no encoder can take
    // (`no_encoder`, Retry-After 5: "No playback encoder is online right now."), every encoder busy (`busy`, 5), the copy
    // runs or a budget full (`busy`, 10); the answer is the server's 503 envelope with its Retry-After header.
    if (admission && (admission.methods ?? ['transcode']).includes(decision.method)) {
      const retryAfter = admission.retryAfter ?? 5;
      return { status: 503, headers: { 'Retry-After': String(retryAfter) }, body: { error: 'capacity', message: admission.message ?? 'No playback encoder is online right now. Try again in a moment.', retryAfterSeconds: retryAfter, ...(admission.reason ? { reason: admission.reason } : {}) } };
    }
    const stored = stateOf(item.id);
    const offset = offsetOf(version);
    let start = body.startPositionSeconds ?? (stored.completed ? 0 : (stored.positionSeconds ?? 0) > 0 ? stored.positionSeconds + offset : 0);
    if (start >= version.durationSeconds - 1) start = 0;
    const at = now();
    const entry = {
      sessionId: newId(), itemId: item.id, versionId: version.id, profile, startPositionSeconds: start, position: start, subtitleId,
      maxBitrate: body.maxBitrate ?? null, quality, renditions: null, plan: 0, retired: [], leads: {},
      lastDueAt: null, lastDueState: null, mark: Math.max(0, start - offset), markAt: at, counted: false, ended: null, createdAt: at, renewedAt: at, leaseUntil: at + options.leaseMs, lateFrame: false,
      offset,
    };
    play(entry, decision);
    sessions.set(entry.sessionId, entry);
    const view = sessionView(entry);
    // The selected track's prewarm runs after the answer: an ASS script it extracts is `styled` from the
    // next answer on, never in this one.
    const selected = version.subtitles.find((track) => track.id === subtitleId);
    if (selected?.codec === 'ass') setImmediate(() => extracted.add(`${version.id}:${selected.id}`));
    return { status: 200, body: view, session: entry };
  }

  /** The session's resume frame (ResumeFrames): the title's state with a new frame, announced as the item's own change. */
  function frame(itemId) {
    const state = states.get(itemId);
    if (!state || state.completed || !(state.positionSeconds > 0)) return;
    const key = `artwork/${crypto.randomBytes(32).toString('hex')}`;
    frameKeys.add(key);
    states.set(itemId, { ...state, resumeFrame: `${API}${key}` });
    announce(itemId, { frame: true });
  }

  /** The session ends (server side): later requests answer 410 with the reason; its resume frame follows. */
  function finish(session, reason, tokenRevoked = null, pinRequired = null, signedOut = null) {
    if (session.ended) return;
    session.ended = reason;
    session.endTokenRevoked = tokenRevoked; // its 410's `tokenRevoked` (saidRevoked; per bearer with perBearer)
    session.endPinRequired = pinRequired; // its 410's `pinRequired` (saidPin)
    session.endSignedOut = signedOut; // its 410's `signedOut` (saidEnd)
    upstream.playback.ended(session.sessionId); // its reports no longer renew a token (renewWhilePlaying: live sessions only)
    session.endedAt = now();
    if (options.resumeFrameMs >= 0 && !NO_FRAME.has(reason)) later(options.resumeFrameMs, () => frame(session.itemId));
  }

  /**
   * The server ends a session (session.ended): later requests on it answer 410 with the reason. `tokenRevoked` (on the
   * wire only with setContract({ tokenRevoked: true })): whether the change revoked the profile's
   * tokens — an `access` end is a credential change by default (true: the tokens deleted, then auth.revoked {profile}); false
   * is the save-refused path (PlaybackSessionService: a progress save found the title out of the profile's view,
   * nothing about the profile changed — its tokens live, no auth.revoked). A `revoked` end is another device's stop by default
   * (DELETE /me/sessions/{id}: false). A `revoked` end with
   * `tokenRevoked: true` (a password change, sign out everywhere, a disabled profile) deletes the tokens and sends
   * `auth.revoked` too, as the server does — `scope` 'device' (the device's sign-in ended: its refresh tokens revoked too) or
   * 'profile'; `pinRequired` rides beside `tokenRevoked: true` when the change was to the session's own profile.
   * `signedOut` 'device' (the device's sign-in ended: its refresh tokens revoked,
   * `auth.revoked {device}`) or 'profile' (the device stays signed in but may no longer mint that profile — `userId`, else the
   * active token's — POST /auth/token answers it 403 forbidden; `auth.revoked {profile}`); on the wire only on a contract with
   * `signedOut` (then without `pinRequired`). Any other value is sent as given and revokes the device (a client takes it as
   * 'device'). `scope` follows `signedOut` unless given.
   */
  function endSession(sessionId, reason, { silent = false, tokenRevoked = reason === ACCESS_REASON, pinRequired = null, signedOut = null, userId = null,
    scope = signedOut === null ? 'profile' : signedOut === 'profile' ? 'profile' : 'device' } = {}) {
    if (!END_REASONS.has(reason) && !(reason === ACCESS_REASON && contract.accessReason)) throw new Error(`session.ended is not published for ${reason}`);
    const session = sessions.get(sessionId);
    if (session) finish(session, reason, tokenRevoked, pinRequired, signedOut);
    if (!silent) push('session.ended', { sessionId, reason, ...saidRevoked(reason, tokenRevoked), ...saidEnd(saidRevoked(reason, tokenRevoked).tokenRevoked, pinRequired, signedOut) });
    if ((reason === ACCESS_REASON || reason === 'revoked') && tokenRevoked === true) {
      if (signedOut === 'profile') upstream.excludeProfile(userId ?? [...upstream.accessTokens.values()][0]?.userId ?? null);
      revokeTokens(scope);
    }
  }

  /** The credential change's second half (BumpUserAsync): the profile's access tokens deleted (this fake's harness has
   *  one active profile: its tokens are all of them; `device`: the device's sign-in too), then `auth.revoked`. */
  function revokeTokens(scope = 'profile', userId = null) {
    // An access change as the server makes it: the profile's limits / household flag / PIN change (PlayerAdminService)
    // bumps the profile and DELETES every access token it holds (PlayerRevocations.BumpUserAsync); its sessions end
    // `access` (PlaybackSessionManager), written AHEAD of `auth.revoked {profile}` (the API contract; the live server
    // sends exactly that order).
    // (`userId`: that profile's tokens only — setPin, which may change a profile other than the one playing.)
    if (userId === null) upstream.accessTokens.clear();
    else for (const [value, entry] of upstream.accessTokens) if (entry.userId === userId) upstream.accessTokens.delete(value);
    if (scope === 'device') upstream.revokeAll();
    push('auth.revoked', { reason: scope });
  }

  /** The sweeper: a session whose lease lapsed ends `expired`, and its owner hears it. */
  function sweep() {
    const at = now();
    for (const session of sessions.values()) {
      if (!session.ended && session.leaseUntil <= at) endSession(session.sessionId, 'expired');
    }
  }

  /** PlaybackRules.IsComplete: ≥ 90 % of the played version, or at / past its credits. */
  function completes(session, positionSeconds, { credits = true } = {}) {
    const version = versionOf(session);
    const duration = version?.durationSeconds ?? items.get(session.itemId).durationSeconds;
    const marker = credits ? factsOf(version).credits : null;
    return (duration > 0 && positionSeconds >= COMPLETION * duration) || (marker > 0 && positionSeconds >= marker);
  }

  /**
   * A position this session reports or leaves with (SaveAsync / SaveProgressAsync): nothing within 1 s of where it last
   * wrote or started, nothing under the 10 s minimum unless it completes; a write moves the session's mark. `late`: an
   * ended session's (SaveEndedAsync: no credits, no play counted).
   */
  function save(session, reported, { at = now(), late = false } = {}) {
    // StoreOffset: the stored position is the playback's less the container's start.
    const positionSeconds = Number.isFinite(reported) ? Math.max(0, reported - (session.offset ?? 0)) : reported;
    if (!Number.isFinite(positionSeconds) || Math.abs(positionSeconds - session.mark) < UNCHANGED_SECONDS) return false;
    const completed = completes(session, positionSeconds, { credits: !late });
    if (!completed && positionSeconds < MIN_RESUME_SECONDS) return false;
    session.mark = positionSeconds;
    session.markAt = at;
    const before = states.get(session.itemId) ?? {};
    const countPlay = !late && !session.counted;
    const playCount = (before.playCount ?? 0) + (completed && !before.completed && countPlay ? 1 : 0);
    if (completed && countPlay) session.counted = true;
    lastFile.set(session.itemId, session.versionId);
    states.set(session.itemId, { ...before, positionSeconds: completed ? 0 : positionSeconds, completed, lastPlayedAt: iso(at), playCount });
    announce(session.itemId, { writer: session.sessionId });
    return true;
  }

  /** SaveEndedAsync: a late final position, written only when nothing else played the title after this session's last
   *  write (and it is more than 1 s from that write); one late frame per ended session, after 3 s. */
  function saveEnded(session, positionSeconds) {
    if (Math.abs(positionSeconds - (session.offset ?? 0) - session.mark) < UNCHANGED_SECONDS) return false;
    const stored = states.get(session.itemId);
    if (stored?.lastPlayedAt && Date.parse(stored.lastPlayedAt) > serverMs(session.markAt)) return false;
    const wrote = save(session, positionSeconds, { late: true });
    if (wrote && !session.lateFrame) {
      session.lateFrame = true;
      later(LATE_FRAME_MS, () => frame(session.itemId));
    }
    return wrote;
  }

  // ---- Direct Play files: Range, through the scripted link ----

  async function sendFile(req, res, session) {
    const size = media.sizeBytes;
    const match = /^bytes=(\d*)-(\d*)$/.exec(req.headers.range || '');
    let start = 0;
    let end = size - 1;
    let status = 200;
    const headers = { 'Content-Type': 'video/mp4', 'Accept-Ranges': 'bytes' };
    if (match) {
      start = match[1] === '' ? size - Number(match[2]) : Number(match[1]);
      end = match[1] !== '' && match[2] !== '' ? Math.min(Number(match[2]), size - 1) : size - 1;
      if (start >= size || start > end) {
        res.writeHead(416, { 'Content-Range': `bytes */${size}` });
        res.end();
        return true;
      }
      status = 206;
      headers['Content-Range'] = `bytes ${start}-${end}/${size}`;
    }
    headers['Content-Length'] = end - start + 1;
    const row = record({ kind: 'file', sessionId: session.sessionId, start, end, bytes: 0 });
    res.writeHead(status, headers);
    if (req.method === 'HEAD') {
      res.end();
      return true;
    }
    const shape = start > 0 && seekShape ? { ...seekShape } : null;
    const handle = await fs.promises.open(media.file, 'r');
    let closed = false;
    res.on('close', () => { closed = true; });
    try {
      let offset = start;
      let sentHere = 0;
      const buffer = Buffer.alloc(16 * 1024);
      while (!closed && offset <= end) {
        const length = Math.min(buffer.length, end - offset + 1);
        const { bytesRead } = await handle.read(buffer, 0, length, offset);
        if (!bytesRead) break;
        // The pace of this chunk: a seek's shape (fast, a hold, slow, then free), else the link.
        let bps = null;
        if (shape) {
          if (sentHere >= shape.fastBytes && shape.holdMs > 0) {
            await wait(shape.holdMs);
            shape.holdMs = 0;
          }
          if (sentHere >= shape.fastBytes && sentHere < shape.fastBytes + shape.slowBytes) bps = shape.slowBps;
        } else if (link.bps && link.sent >= link.freeBytes) bps = link.bps;
        if (bps) {
          const slot = Math.max(now(), link.at);
          link.at = slot + (bytesRead * 8 * 1000) / bps;
          if (slot > now()) await wait(slot - now());
          if (closed) break;
        }
        const chunk = Buffer.from(buffer.subarray(0, bytesRead));
        offset += bytesRead;
        sentHere += bytesRead;
        link.sent += bytesRead;
        row.bytes += bytesRead;
        if (!res.write(chunk) && !closed) await new Promise((resolve) => { res.once('drain', resolve); res.once('close', resolve); });
      }
    } finally {
      await handle.close();
    }
    if (!closed) res.end();
    return true;
  }

  /** Writes `bytes` through the link (paced after its free burst), in 16 kB chunks; resolves when sent or closed. */
  async function paced(res, bytes) {
    let closed = false;
    res.on('close', () => { closed = true; });
    for (let offset = 0; offset < bytes.length && !closed; offset += 16 * 1024) {
      const chunk = bytes.subarray(offset, Math.min(bytes.length, offset + 16 * 1024));
      if (link.bps && link.sent >= link.freeBytes) {
        const slot = Math.max(now(), link.at);
        link.at = slot + (chunk.length * 8 * 1000) / link.bps;
        if (slot > now()) await wait(slot - now());
        if (closed) break;
      }
      link.sent += chunk.length;
      if (!res.write(chunk) && !closed) await new Promise((resolve) => { res.once('drain', resolve); res.once('close', resolve); });
    }
    if (!closed) res.end();
    return true;
  }

  /** Whether `plan` / `method` is the session's current playback, or a replaced one still in its grace. */
  function serves(session, { plan = session.plan, method }) {
    if (plan === session.plan && (method === undefined || method === session.method)) return true;
    return session.retired.some((old) => old.plan === plan && (method === undefined || old.method === method) && old.until > now());
  }

  /** The bytes of a variant: a ladder film's rung its own rendition, every other session the one 360 rendition. */
  function renditionDir(session, variantId) {
    if (factsOf(versionOf(session)).thin) return media.ladder['144'];
    if (factsOf(versionOf(session)).bytes !== 'ladder') return demuxedTitles.has(session.itemId) ? ensureDemuxedMedia().video : media.hlsDir;
    return { 1080: media.ladder['360'], 720: media.ladder['240'], 480: media.ladder['144'] }[variantId] ?? null;
  }

  const LADDER_WIDTH = Object.fromEntries(LADDER_RUNGS.map(([h, w]) => [h, w]));

  /**
   * A scripted capacity answer for this request, as the server gives it (PlaybackController Serve / Outcome,
   * PlaybackScheduler.Requests): null = serve it. The hold: 6 s for a request the session needs now,
   * 20 s for a buffer-ahead one (needsNow; `holdMs` overrides). Rules per rung (setCapacity): `preparing` — the rung's
   * producer decodes a lead of `leadMs` from the first request for it; a request is held until it is ready when that is
   * within its hold, else answered at the early mark (`answerAfterMs`, PreparingAnswerAfter 5 s) with `Retry-After` = the
   * estimate less 2 s, 2–10 s (5 s without one), and `X-Snacks-Ready-In` / `readyInSeconds` unless `estimate`
   * is false (a decode that is not advancing); every answer opens a poll window (Retry-After + 1.25 s): the lead
   * goes on while its client polls inside it, and is lost — the decode starts over — when a request comes after it, or
   * when a fresh request (outside its own window) for another rung switches the client (the others stop). `index` — the
   * file's keyframe index is being read: held to the early mark, then `preparing` with no estimate, Retry-After 5.
   * `busy` — held to the end of its hold, then `503 busy`, Retry-After 2. `no_encoder` — after the
   * 1 s no-producer grace, Retry-After 2. `failed` — the producing job failed for the third time:
   * answered then (`answerAfterMs`, at once by default) with no reason, Retry-After 2.
   * `kinds`: 'init' / 'segment' (both by default); `untilMs`: the rule ends at that time; `fromSegment`: only segments
   * from that index on.
   */
  async function capacityAnswer(res, session, variantId, kind, rest) {
    const rules = capacityRules.get(session.itemId);
    const rule = rules?.[variantId];
    // `fromSegment`: only segments from that index on are answered so (the ones before, and inits, are served).
    const index = Number(/\/([0-9]+)\.m4s$/.exec(rest)?.[1]);
    const before = Number.isInteger(rule?.fromSegment) && (kind !== 'segment' || index < rule.fromSegment);
    if (!rule || before || !(rule.kinds ?? ['init', 'segment']).includes(kind) || (rule.untilMs && now() >= rule.untilMs)) {
      if (rules) switchTo(session, variantId);
      return null;
    }
    const leads = session.leads;
    const lead = leads[variantId] ??= { startAt: null, window: 0, inflight: 0, restarts: 0 };
    switchTo(session, variantId);
    // The server's messages (PlaybackController).
    const MESSAGES = {
      preparing: 'This part of the video is being prepared from the nearest keyframe. Keep this quality and try again shortly.',
      no_encoder: 'No encoder that can make this quality is online right now. Choose a lower quality or try again shortly.',
    };
    const answer = async (reason, retryAfter, extra = {}, headers = {}) => {
      lead.window = now() + retryAfter * 1000 + POLL_SLACK_MS;
      const row = record({ kind: 'capacity', sessionId: session.sessionId, variant: variantId, path: rest, reason, retryAfter, readyIn: extra.readyInSeconds ?? null });
      row.answeredAt = now();
      capacityError(res, retryAfter, { ...(reason ? { reason } : {}), ...extra }, MESSAGES[reason] ?? 'This part of the video is still being prepared. Try again shortly.', headers);
      return true;
    };
    const hold = rule.holdMs ?? (needsNow(session, rest) ? NEED_NOW_HOLD_MS : SEGMENT_HOLD_MS);
    if (rule.reason === 'no_encoder') {
      await wait(rule.answerAfterMs ?? 200);
      return answer('no_encoder', BUSY_RETRY_AFTER);
    }
    if (rule.reason === 'failed') {
      await wait(rule.answerAfterMs ?? 0);
      return answer(null, BUSY_RETRY_AFTER);
    }
    if (rule.reason === 'index') {
      await wait(Math.min(hold, rule.answerAfterMs ?? PREPARING_ANSWER_MS));
      return answer('preparing', 5);
    }
    if (rule.reason === 'busy' || rule.reason === null) {
      lead.inflight += 1;
      try {
        await wait(hold);
      } finally {
        lead.inflight -= 1;
      }
      return answer('busy', rule.retryAfter ?? BUSY_RETRY_AFTER);
    }
    // preparing: the lead goes on while its client polls inside its window; one left is decoded again from the start. A lead
    // already decoded is the rendition's running output: a request after its last answer's window (the next segment, asked
    // once the first was served) is a fresh request of the same rendition, not a switch, so nothing restarts.
    const decoded = lead.startAt !== null && now() >= lead.startAt + rule.leadMs;
    if (lead.startAt === null || (!decoded && !lead.inflight && lead.window && now() > lead.window)) {
      if (lead.startAt !== null) lead.restarts += 1;
      lead.startAt = now();
    }
    const readyAt = lead.startAt + rule.leadMs;
    lead.inflight += 1;
    try {
      if (readyAt - now() <= hold) {
        if (readyAt > now()) await wait(readyAt - now());
        return null; // ready within the hold: served now
      }
      await wait(rule.answerAfterMs ?? PREPARING_ANSWER_MS);
    } finally {
      lead.inflight -= 1;
    }
    const left = Math.max(0, readyAt - now()) / 1000;
    if (left <= 0) return null;
    const estimate = rule.estimate !== false;
    const retryAfter = preparingRetryAfter(estimate ? left : NaN);
    return answer('preparing', retryAfter, estimate ? { readyInSeconds: Math.ceil(left) } : {}, estimate ? { 'X-Snacks-Ready-In': String(Math.ceil(left)) } : {});
  }

  /** The switch rule: a fresh request for one rung (outside its own window) ends the others' windows and leads. */
  function switchTo(session, variantId) {
    const own = session.leads[variantId];
    if (own && own.window && now() <= own.window) return;
    for (const [other, lead] of Object.entries(session.leads)) {
      if (other === variantId || lead.inflight) continue;
      lead.window = 0;
      if (lead.startAt !== null) {
        lead.startAt = null;
        lead.restarts += 1;
      }
    }
  }

  /** The number of segments in a rendition directory (its playlist's). */
  function segmentCount(dir) {
    try { return (fs.readFileSync(path.join(dir, 'index.m3u8'), 'utf8').match(/^[0-9]+\.m4s$/gm) ?? []).length; } catch { return 0; }
  }

  /** Whether the session needs `rest` now: its segment starts less than NEED_NOW_SECONDS past the playhead
   *  (the start or a seek until a report, then the reported place); an init always (nothing asked past the playhead yet).
   *  A segment asked far from the playhead — behind it, or past hls.js's 60 s buffer goal — is a seek the server learns of
   *  from the request itself (the first request after a seek moves the playhead there; an implicit seek,
   *  ImplicitSeekLocked): the playhead moves to its start. */
  function needsNow(session, rest) {
    const n = Number(/\/([0-9]+)\.m4s$/.exec(rest)?.[1]);
    if (!Number.isInteger(n)) return true;
    const start = n * SEGMENT_SECONDS;
    const playhead = Number(session.position) || 0;
    if (start < playhead - SEGMENT_SECONDS || start > playhead + 60) session.position = start;
    return start - (Number(session.position) || 0) < NEED_NOW_SECONDS;
  }

  async function sendHls(res, session, rest) {
    record({ kind: 'hls', sessionId: session.sessionId, path: rest });
    if (rest === '/master.m3u8') {
      if (session.method === 'directPlay') return error(res, 404, 'not_found', 'This session plays the file directly.');
      // A ladder with an Original waits for that copy's init (MasterInitTimeout — an init request the
      // session needs now, so the 6 s need-now bound caps it) and answers what that wait answered with no reason
      // but its outcome: `503 capacity` `busy`, Retry-After 2, even while the init is
      // `preparing`. Scripted: masterBusy(itemId, { count, holdMs }) — the next `count` masters of the title wait `holdMs`
      // (the bound: 6 s) and answer so.
      const held = masterHolds.get(session.itemId);
      if (held && held.count > 0 && session.variants.some((variant) => variant.id === 'orig')) {
        held.count -= 1;
        const row = record({ kind: 'masterBusy', sessionId: session.sessionId, path: rest });
        if (held.holdMs > 0) await wait(held.holdMs);
        row.answeredAt = now();
        row.reason = held.reason ?? null;
        if (held.reason === 'preparing') {
          // PlaybackController (Outcome, preparing, and the header): the estimate when known, its Retry-After
          // PreparingRetryAfter's.
          const known = Number.isFinite(held.readyIn);
          return capacityError(res, preparingRetryAfter(known ? held.readyIn : NaN), known ? { reason: 'preparing', readyInSeconds: Math.ceil(held.readyIn) } : { reason: 'preparing' },
            'This part of the video is being prepared. Keep this quality and try again shortly.', known ? { 'X-Snacks-Ready-In': String(Math.ceil(held.readyIn)) } : {});
        }
        if (held.reason === 'no_encoder') return capacityError(res, 2, { reason: 'no_encoder' }, 'No encoder that can make this quality is online right now. Choose a lower quality or try again shortly.');
        return capacityError(res, 2, held.reason ? { reason: held.reason } : {}, 'This part of the video is still being prepared. Try again shortly.');
      }
      res.writeHead(200, { 'Content-Type': 'application/vnd.apple.mpegurl', 'Cache-Control': 'no-store' });
      const ladder = factsOf(versionOf(session)).bytes === 'ladder';
      // A separate audio rendition (setAudioRendition): one `#EXT-X-MEDIA TYPE=AUDIO` per audio track of the version (each
      // over the one audio-only rendition), the selected one DEFAULT, and every variant names that group.
      const demuxed = !ladder && demuxedTitles.has(session.itemId);
      const group = demuxed ? ',AUDIO="aud"' : '';
      const renditions = demuxed ? (versionOf(session)?.audio ?? []).map((track) => {
        const chosen = track.index === session.audioIndex;
        return `#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aud",NAME="${track.title ?? track.language ?? track.index}",LANGUAGE="${track.language ?? 'und'}",DEFAULT=${chosen ? 'YES' : 'NO'},AUTOSELECT=${chosen ? 'YES' : 'NO'},CHANNELS="2",URI="audio/${track.index}/plan${session.plan}/index.m3u8"`;
      }) : [];
      const lines = session.variants.map((variant) => {
        const size = ladder ? `${LADDER_WIDTH[variant.height] ?? 854}x${variant.height}` : '640x360';
        const codecs = ladder ? (variant.height >= 1080 ? 'avc1.640028' : 'avc1.64001f') : 'avc1.64001e';
        return `#EXT-X-STREAM-INF:BANDWIDTH=${Math.round(variant.bitrate * 1.12)},AVERAGE-BANDWIDTH=${variant.bitrate},CODECS="${codecs},mp4a.40.2",RESOLUTION=${size}${group}\nvideo/${variant.id}/plan${session.plan}/index.m3u8`;
      });
      res.end(`#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-INDEPENDENT-SEGMENTS\n${[...renditions, ...lines].join('\n')}\n`);
      return true;
    }
    // The audio rendition of a demuxed session (setAudioRendition): its playlist, init and segments, served as they are.
    const audio = /^\/audio\/([0-9]{1,4})\/plan([0-9]+)\/(index\.m3u8|init\.mp4|[0-9]+\.m4s)$/.exec(rest);
    if (audio) {
      if (!demuxedTitles.has(session.itemId) || !serves(session, { plan: Number(audio[2]) }) || !(versionOf(session)?.audio ?? []).some((track) => track.index === Number(audio[1]))) return error(res, 404, 'not_found', 'No such rendition in this session.');
      const file = path.join(ensureDemuxedMedia().audio, audio[3]);
      if (!fs.existsSync(file)) return error(res, 404, 'not_found', 'No such segment.');
      const kind = audio[3] === 'index.m3u8' ? 'application/vnd.apple.mpegurl' : 'audio/mp4';
      const row = record({ kind: 'audio', sessionId: session.sessionId, path: rest });
      const demuxed = demuxedTitles.get(session.itemId);
      const late = demuxed?.delayMs ?? 0;
      if (late > 0 && /\.m4s$/.test(audio[3])) await wait(late);
      row.answeredAt = now();
      // setAudioRendition `preparing`: the next `count` audio segments from `fromSegment` on are
      // answered `503 capacity preparing` with `readyIn` (readyInSeconds + X-Snacks-Ready-In, Retry-After as the server's).
      const prep = demuxed?.preparing;
      if (prep && prep.count > 0 && /\.m4s$/.test(audio[3]) && Number(/^([0-9]+)/.exec(audio[3])?.[1]) >= prep.fromSegment) {
        prep.count -= 1;
        row.reason = 'preparing';
        return capacityError(res, preparingRetryAfter(prep.readyIn), { reason: 'preparing', readyInSeconds: prep.readyIn },
          'This part of the video is being prepared from the nearest keyframe. Keep this quality and try again shortly.', { 'X-Snacks-Ready-In': String(prep.readyIn) });
      }
      const bytes = fs.readFileSync(file);
      res.writeHead(200, { 'Content-Type': kind, 'Content-Length': bytes.length, 'Cache-Control': 'no-store' });
      res.end(bytes);
      return true;
    }
    // init/{n}.mp4 (video only): segment n's producer's init — held and answered as segment n is (AnsweredAs), then
    // served with segment n's X-Snacks-Producer. Here every producer's init is the
    // rendition's one init.
    const initN = /^\/video\/([A-Za-z0-9]+)\/plan([0-9]+)\/init\/([0-9]{1,9})\.mp4$/.exec(rest);
    const m = initN ? [initN[0], initN[1], initN[2], 'init.mp4'] : /^\/video\/([A-Za-z0-9]+)\/plan([0-9]+)\/(index\.m3u8|init\.mp4|[0-9]+\.m4s)$/.exec(rest);
    if (!m || !serves(session, { plan: Number(m[2]) }) || session.method === 'directPlay' && Number(m[2]) === session.plan) return error(res, 404, 'not_found', 'No such rendition in this session.');
    const dir = renditionDir(session, m[1]);
    const file = dir && path.join(dir, m[3]);
    if (!file || !fs.existsSync(file)) return error(res, 404, 'not_found', 'No such segment.');
    let bytes = fs.readFileSync(file);
    const type = m[3] === 'index.m3u8' ? 'application/vnd.apple.mpegurl' : m[3] === 'init.mp4' ? 'video/mp4' : 'video/iso.segment';
    if (initN && Number(initN[3]) >= segmentCount(dir)) return error(res, 404, 'not_found', 'No such segment.');
    // A rung several producers made (setCapacity rules `initPerSegment`): its playlist names each segment's producer init
    // (EXT-X-MAP URI="init/{n}.mp4" before segment n), as the server writes a cluster rung's (PlaylistWriter).
    if (type === 'application/vnd.apple.mpegurl' && capacityRules.get(session.itemId)?.initPerSegment?.includes?.(m[1])) {
      const text = bytes.toString('utf8').replace(/^#EXT-X-MAP:.*$/m, '').replace(/^([0-9]+)\.m4s$/gm, (line, n) => `#EXT-X-MAP:URI="init/${n}.mp4"\n${line}`);
      bytes = Buffer.from(text.replace(/\n{2,}/g, '\n'));
    }
    if (busy && busy.count > 0 && type === 'video/iso.segment') {
      busy.count -= 1; // `count`: only that many segment requests are answered so, then they are served again
      const row = record({ kind: 'busy', sessionId: session.sessionId, path: rest });
      if (busy.holdMs > 0) await wait(busy.holdMs);
      row.answeredAt = now();
      if (busy.status !== 503) return error(res, busy.status, 'unavailable', 'The server is not answering.');
      // The server's busy answer (Retry-After 2 in the header and the body).
      return capacityError(res, BUSY_RETRY_AFTER, { reason: 'busy' });
    }
    if (type !== 'application/vnd.apple.mpegurl') {
      const kind = type === 'video/mp4' && !initN ? 'init' : 'segment';
      // An init/{n} is held and answered as its segment n.
      if (await capacityAnswer(res, session, m[1], kind, initN ? `/video/${m[1]}/plan${m[2]}/${initN[3]}.m4s` : rest)) return true;
      if (res.destroyed) return true;
      record({ kind: type === 'video/mp4' ? (initN ? 'initN' : 'init') : 'segment', sessionId: session.sessionId, variant: m[1], path: rest });
    }
    const headers = { 'Content-Type': type, 'Content-Length': bytes.length, 'Cache-Control': 'no-store' };
    // X-Snacks-Producer: every segment names its producer (`local` here, or a
    // rung's scripted node label), and so does an init/{n} (segment n's); `init.mp4` names none.
    if (type === 'video/iso.segment' || initN) headers['X-Snacks-Producer'] = capacityRules.get(session.itemId)?.producers?.[m[1]] ?? 'local';
    res.writeHead(200, headers);
    if (link.hls && type === 'video/iso.segment') return paced(res, bytes);
    res.end(bytes);
    return true;
  }

  // ---- PATCH (PlaybackSessionService) ----

  const isInt = (value) => typeof value === 'number' && Number.isInteger(value);

  function patch(session, body) {
    if (!body || typeof body !== 'object' || Array.isArray(body)) return { status: 400, body: { error: 'bad_request', message: 'A JSON object is required.' } };
    const problems = [];
    let position = session.position;
    if ('positionSeconds' in body) {
      if (typeof body.positionSeconds !== 'number' || !Number.isFinite(body.positionSeconds) || body.positionSeconds < 0) problems.push('positionSeconds must be ≥ 0');
      else position = body.positionSeconds;
    }
    let audioIndex = session.audioIndex;
    if ('audioIndex' in body) {
      if (body.audioIndex === null) audioIndex = null;
      else if (isInt(body.audioIndex)) audioIndex = body.audioIndex;
      else problems.push('audioIndex must be an integer or null');
    }
    if ('quality' in body && body.quality !== null && !QUALITIES.has(body.quality)) problems.push('quality must be one of auto, original, 2160, 1080, 720, 480');
    // The session's quality stays unless the PATCH names one (null = auto).
    const quality = 'quality' in body ? body.quality ?? 'auto' : session.quality ?? 'auto';
    let maxBitrate = session.maxBitrate;
    if ('maxBitrate' in body) {
      if (body.maxBitrate === null) maxBitrate = null;
      else if (isInt(body.maxBitrate) && body.maxBitrate > 0) maxBitrate = body.maxBitrate;
      else problems.push('maxBitrate must be a positive integer or null');
    }
    let versionId = session.versionId;
    if ('versionId' in body && body.versionId !== null) {
      if (isInt(body.versionId) && body.versionId > 0) versionId = body.versionId;
      else problems.push('versionId must be a positive id');
    }
    let subtitleId = session.subtitleId;
    if ('subtitleId' in body) {
      if (body.subtitleId === null || body.subtitleId === 'off') subtitleId = null;
      else if (typeof body.subtitleId === 'string' && SUBTITLE_ID.test(body.subtitleId)) subtitleId = body.subtitleId;
      else problems.push('subtitleId must be a subtitle id, "off" or null');
    }
    if (problems.length) return { status: 400, body: { error: 'bad_request', message: `${problems.join('; ')}.` } };
    const item = items.get(session.itemId);
    const version = item.versions.find((v) => v.id === versionId);
    if (!version) return { status: 404, body: { error: 'not_found', message: 'No such version of this title.' } };
    if (versionId !== session.versionId && !('subtitleId' in body)) subtitleId = null;
    // An unknown audio index is the file's default track; an unknown subtitle is refused.
    if (audioIndex !== null && !version.audio.some((track) => track.index === audioIndex)) audioIndex = null;
    if (subtitleId !== null && !version.subtitles.some((track) => track.id === subtitleId)) return { status: 400, body: { error: 'bad_request', message: 'subtitleId is not a subtitle track of this version.' } };
    const burn = burnOf(version, subtitleId);
    if (burn?.refused) return { status: 422, body: BURN_REFUSED }; // the session is unchanged
    const decision = decide(version, session.profile ?? {}, { maxBitrate, audioIndex, quality, burn: burn?.id ?? null });
    if (versionId !== session.versionId) {
      session.versionId = versionId;
      session.renditions = null;
      session.offset = offsetOf(version);
    }
    Object.assign(session, { maxBitrate, subtitleId, quality });
    play(session, decision);
    const at = Math.max(0, Math.min(position, version.durationSeconds - 1));
    session.position = at;
    return { status: 200, body: sessionView(session, Math.round(at * 1000) / 1000), decision };
  }

  // ---- Routes beyond the shell tests' fake (auth, /server, /me, artwork stay there) ----

  const POSITION = /^[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?$/;

  async function route(req, res, url) {
    if (!url.pathname.startsWith(API)) return false;
    const sub = url.pathname.slice(API.length);
    if (sub === 'home' && home && req.method === 'GET' && authorized(req)) return send(res, 200, typeof home === 'function' ? home() : home, { 'Cache-Control': 'private, no-cache' });
    // A scripted answer for the next profile-token request (failNext('token', …): a server error or an unreachable moment
    // for a silent mint); every other one goes to the auth fake.
    if (sub === 'auth/token' && req.method === 'POST') {
      if (delays.token > 0) await wait(delays.token); // then answered as below (a profile switch kept in flight)
      const scripted = takeOnce('token', {});
      if (scripted) {
        record({ kind: 'token', status: scripted.status, scripted: true });
        if (scripted.status === 0) { req.socket.destroy(); return true; } // unreachable: the connection dropped
        return send(res, scripted.status, scripted.body ?? { error: 'server_error', message: 'The server could not complete this request.' });
      }
    }
    if (['server', 'auth/login', 'auth/token', 'auth/logout', 'profiles', 'home', 'me'].includes(sub)) return false;
    if (!authorized(req)) return error(res, 401, 'unauthorized', 'Access token invalid or expired.');

    // Artwork and trickplay sheets: a picture that decodes, content-addressed and immutable
    // (MediaStreamController); a resume frame — a private token of the profile's — `private, no-store`.
    if ((/^artwork\/[0-9a-f]{64}$/.test(sub) || /^trickplay\/[0-9a-f]{64}\.jpg$/.test(sub)) && req.method === 'GET') {
      const frame = frameKeys.has(sub);
      record({ kind: frame ? 'frame' : 'artwork', path: sub });
      res.writeHead(200, { 'Content-Type': 'image/jpeg', 'Content-Length': picture.length, 'Cache-Control': frame ? 'private, no-store' : 'private, max-age=31536000, immutable' });
      res.end(picture);
      return true;
    }
    if (sub === 'events' && req.method === 'GET') {
      res.writeHead(200, { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-store', Connection: 'keep-alive' });
      res.write(':ok\n\n');
      streams.add(res);
      const ping = setInterval(() => res.write(':ping\n\n'), 25_000);
      res.on('close', () => {
        clearInterval(ping);
        streams.delete(res);
      });
      return true;
    }
    if (sub === 'me/preferences') {
      if (req.method === 'PUT') {
        const body = await readBody(req);
        for (const key of Object.keys(preferences)) if (body && key in body) preferences[key] = body[key];
      }
      return send(res, 200, { ...preferences });
    }
    if (sub === 'libraries') return send(res, 200, { items: [{ id: 1, name: 'Wiring', kind: 'movies', itemCounts: { movie: 60, show: 1, album: 0, artist: 0 }, scan: { state: 'idle', itemsFound: 61, itemsMatched: 61, startedAt: null } }] });
    if (sub === 'me/sessions' && req.method === 'GET') return send(res, 200, { items: activeSessions() });
    let m = /^me\/sessions\/([A-Za-z0-9_-]+)$/.exec(sub);
    if (m && req.method === 'DELETE') {
      const session = sessions.get(m[1]);
      if (!session) return error(res, 404, 'not_found', 'No such playback session.');
      if (!session.ended) endSession(session.sessionId, 'revoked'); // an ended one: 204, nothing more
      res.writeHead(204).end();
      return true;
    }
    if (sub === 'items' && req.method === 'GET') {
      const list = [...items.values()].filter((item) => item.type === 'movie' || item.type === 'show').map((item) => summary(withState(item)));
      return send(res, 200, { items: list, total: list.length });
    }
    m = /^items\/([0-9]+)$/.exec(sub);
    if (m && req.method === 'GET') {
      const row = record({ kind: 'item', itemId: Number(m[1]) });
      if (delays.item > 0) await wait(delays.item);
      row.answeredAt = now();
      const item = items.get(Number(m[1]));
      if (!item) return error(res, 404, 'not_found', 'Not found.');
      return send(res, 200, withState(item), { 'Cache-Control': 'private, no-cache' });
    }
    if (sub === 'playback/sessions' && req.method === 'POST') {
      const body = await readBody(req);
      const row = record({ kind: 'create', body });
      // The server's own time for the create, on every answer of the service (PlaybackController:
      // `Server-Timing: create;dur=<ms>`, one decimal), measured from the body read to the answer.
      const createStarted = performance.now();
      const createTiming = () => ({ 'Server-Timing': `create;dur=${(performance.now() - createStarted).toFixed(1)}` });
      if (delays.create > 0) await wait(delays.create);
      const scripted = takeOnce('create', { body });
      if (scripted) {
        row.status = scripted.status;
        return send(res, scripted.status, scripted.body, createTiming());
      }
      const result = create(body);
      if (result.session) {
        // The title's straight-through end from where the session starts (the renewal rule's capToRuntime), on the server's clock.
        const left = Math.max(0, (Number(result.body?.durationSeconds) || 0) - (Number(result.session.startPositionSeconds) || 0));
        upstream.playback.opened(result.session.sessionId, { userId: upstream.userOf(req)?.id ?? null, device: upstream.deviceOf(req), startPosition: result.session.startPositionSeconds,
          endsAt: upstream.options.serverNow() + left * 1000 });
      }
      row.sessionId = result.session?.sessionId ?? null;
      row.status = result.status;
      row.method = result.session?.method ?? null;
      row.reason = result.body?.reason ?? null;
      row.answeredAt = now();
      return send(res, result.status, result.body, { ...result.headers, ...createTiming() });
    }
    m = /^playback\/sessions\/([A-Za-z0-9_-]+)(\/.*)?$/.exec(sub);
    if (m) {
      const rest = m[2] || '';
      if (!rest && req.method === 'DELETE') {
        // positionSeconds is read before the session is looked up (PlaybackController): empty = absent.
        const raw = url.searchParams.get('positionSeconds');
        const absent = raw === null || raw === '';
        const position = absent ? null : POSITION.test(raw) ? Number(raw) : NaN;
        const session = sessions.get(m[1]);
        const row = record({ kind: 'delete', sessionId: m[1], positionSeconds: position, raw, ended: session?.ended ?? null });
        if (!absent && !(Number.isFinite(position) && position >= 0)) {
          row.status = 400;
          return error(res, 400, 'bad_request', 'positionSeconds must be a number ≥ 0.');
        }
        if (!session) {
          row.status = 404;
          return error(res, 404, 'not_found', 'No such playback session.');
        }
        row.status = 204;
        if (session.ended) {
          if (position !== null) row.saved = saveEnded(session, position);
          res.writeHead(204).end();
          return true;
        }
        if (position !== null) {
          session.position = position;
          upstream.playback.recorded(session.sessionId, position);
          row.saved = save(session, position);
        }
        finish(session, 'deleted');
        res.writeHead(204).end();
        return true;
      }
      const session = sessions.get(m[1]);
      if (!session) {
        // Logged too: a client that asks a session the server no longer knows (after restart()) is seen asking it.
        if (req.method === 'PATCH' || rest === '/progress') record({ kind: req.method === 'PATCH' ? 'patch' : 'progress', sessionId: m[1], status: 404, unknown: true, answeredAt: now() });
        return error(res, 404, 'not_found', 'No such playback session.');
      }
      // perBearer: `tokenRevoked` of the token THIS request carries — true only when the end revoked one and this bearer
      // no longer validates (it passed the auth gate before the end: held or in flight); `pinRequired` beside a true.
      const bearerRevoked = () => (contract.perBearer && session.endTokenRevoked === true ? !authorized(req) : session.endTokenRevoked);
      const gone = () => {
        const said = saidRevoked(session.ended, bearerRevoked());
        return error(res, 410, 'session_expired', 'This playback session has ended. Start playback again.', { reason: session.ended, ...said, ...saidEnd(said.tokenRevoked, session.endPinRequired, session.endSignedOut) });
      };
      if (!rest && req.method === 'PATCH') {
        const body = await readBody(req);
        const row = record({ kind: 'patch', sessionId: session.sessionId, body, method: session.method });
        if (delays.patch > 0) await wait(delays.patch);
        if (session.ended) {
          row.status = 410;
          return gone();
        }
        const scripted = takeOnce('patch', { session, body });
        if (scripted) {
          row.status = scripted.status;
          return send(res, scripted.status, scripted.body);
        }
        if (options.patchNewSession) {
          // A server that replaces a session on a PATCH (the contract allows it: the answer names the session from now on;
          // the Snacks server mints ids only at create) — test-only, one PATCH.
          options.patchNewSession = false;
          sessions.delete(session.sessionId);
          const before = session.sessionId;
          session.sessionId = newId();
          sessions.set(session.sessionId, session);
          upstream.playback.renamed(before, session.sessionId);
          row.newSessionId = session.sessionId;
        }
        const result = patch(session, body);
        if (result.status === 200 && typeof body?.positionSeconds === 'number') upstream.playback.recorded(session.sessionId, body.positionSeconds);
        row.status = result.status;
        row.answered = result.decision?.method ?? null;
        return send(res, result.status, result.body);
      }
      if (rest === '/progress' && req.method === 'POST') {
        const body = await readBody(req);
        const row = record({ kind: 'progress', sessionId: session.sessionId, body, saved: false });
        if (progressHold.until > now() && !progressHold.store) {
          row.held = true;
          // A report that never reaches the server (the link is down) fails at the client and is not stored.
          if (progressHold.fail) {
            await Promise.race([wait(progressHold.until - now()), progressHold.released]);
            row.failed = true;
            req.socket.destroy();
            return true;
          }
          await Promise.race([wait(progressHold.until - now()), progressHold.released]);
        }
        row.answeredAt = now();
        const scripted = takeOnce('progress', { session, body });
        if (scripted) {
          if (scripted.status === 410) finish(session, scripted.body?.reason ?? 'expired');
          row.status = scripted.status;
          return send(res, scripted.status, scripted.body);
        }
        if (!sessions.has(session.sessionId)) return error(res, 404, 'not_found', 'No such playback session.'); // restarted meanwhile
        if (session.ended) {
          row.status = 410;
          return gone();
        }
        const position = body?.positionSeconds;
        const state = body?.state ?? 'playing';
        if (typeof position !== 'number' || !Number.isFinite(position) || position < 0) return error(res, 400, 'bad_request', 'positionSeconds (≥ 0) is required.');
        if (!['playing', 'paused', 'buffering'].includes(state)) return error(res, 400, 'bad_request', 'state must be playing, paused or buffering.');
        const at = now();
        session.leaseUntil = at + options.leaseMs;
        session.renewedAt = at;
        // The owner's decision: an advancing `playing` report — more than 0.5 s past the position the session last
        // recorded (its previous report, a PATCH's or DELETE's position, or its start) — is what lets a PIN profile's token be
        // renewed (upstream.cjs renewWhilePlaying keeps that record; session.position is the need-now playhead, which an
        // implicit seek also moves).
        upstream.playback.reported(session.sessionId, state, position, { userId: upstream.userOf(req)?.id ?? null, device: upstream.deviceOf(req) });
        session.position = position;
        // ShouldSaveProgress: due when first, in a changed state, or ≥ 2 s after the last DUE report — on a
        // second clock read `dueDelayMs` after the stamp's.
        const dueAt = at + dueDelayMs;
        const due = session.lastDueAt === null || session.lastDueState !== state || dueAt - session.lastDueAt >= SAVE_INTERVAL_MS;
        row.due = due;
        if (due) {
          session.lastDueAt = dueAt;
          session.lastDueState = state;
          row.saved = save(session, position, { at: dueAt });
        }
        // The write's own lastPlayedAt, taken at the write: an answer held after it (holdAnswers, delays) must not
        // echo a later write of another device (as it would if read at the answer).
        row.lastPlayedAt = row.saved ? states.get(session.itemId)?.lastPlayedAt : undefined;
        row.expiresAt = iso(session.renewedAt + echoLease());
        // A report the server took (stored, announced) whose answer never reaches the device.
        if (progressHold.until > now() && progressHold.store) {
          row.held = true;
          row.answerLost = true;
          await Promise.race([wait(progressHold.until - now()), progressHold.released]);
          req.socket.destroy();
          return true;
        }
        if (delays.progressAnswer > 0) await wait(delays.progressAnswer);
        if (answerGate) await answerGate.promise; // holdAnswers(): stored on arrival, answered when the case releases it
        row.status = 200;
        row.answeredAt = now();
        // progressEcho: what the report wrote, with the write's lastPlayedAt and the server's clock.
        const echo = contract.progressEcho ? { serverTime: iso(at), stored: Boolean(row.saved), ...(row.saved ? { lastPlayedAt: row.lastPlayedAt } : {}) } : {};
        return send(res, 200, { expiresAt: row.expiresAt, ...echo });
      }
      if (session.ended) return gone();
      const vtt = /^\/subtitles\/([A-Za-z0-9_-]+)\.vtt$/.exec(rest);
      if (vtt && req.method === 'GET') {
        const words = vtt[1].startsWith('fr') ? 'Bonjour' : 'Hello';
        const text = `WEBVTT\n\n00:00:00.000 --> 00:59:00.000\n${words}\n`;
        res.writeHead(200, { 'Content-Type': 'text/vtt; charset=utf-8', 'Content-Length': Buffer.byteLength(text), 'Cache-Control': 'no-store' });
        res.end(text);
        return true;
      }
      // Styled ASS: the script on the WebVTT's clock, `X-Snacks-Subtitle-Styled`, no-store; the fonts list and
      // a font's bytes (font/ttf, private no-store; outside the list 404).
      const ass = /^\/subtitles\/([A-Za-z0-9_-]+)\.ass$/.exec(rest);
      if (ass && req.method === 'GET') {
        const track = versionOf(session).subtitles.find((entry) => entry.id === ass[1] && entry.codec === 'ass');
        if (!track) return error(res, 404, 'not_found', 'No such ASS subtitle.');
        // The extraction can be refused for now (SubtitleUnavailableException: more than 8 extractions pending, its slot
        // wait or its time out, the video being replaced): 503 capacity, no reason, Retry-After 10.
        // A held extraction is not modelled (it answers 200 at once here).
        if (assUnavailable > 0) {
          assUnavailable -= 1;
          record({ kind: 'ass', sessionId: session.sessionId, path: rest, status: 503 });
          return capacityError(res, 10, {}, 'The subtitles could not be extracted right now.');
        }
        extracted.add(`${versionOf(session).id}:${track.id}`);
        const text = assScripts.get(track.id) ?? (track.id === 'ass3' ? ASS_SCRIPT_2 : ASS_SCRIPT);
        res.writeHead(200, { 'Content-Type': 'text/x-ssa; charset=utf-8', 'Content-Length': Buffer.byteLength(text), 'Cache-Control': 'no-store', 'X-Snacks-Subtitle-Styled': track.styled ? 'true' : 'false' });
        res.end(text);
        record({ kind: 'ass', sessionId: session.sessionId, path: rest });
        return true;
      }
      if (rest === '/fonts' && req.method === 'GET') {
        const fonts = FONTS.map((font, ordinal) => ({ name: font.name, contentType: 'font/ttf', size: font.bytes.length, url: `${API}playback/sessions/${session.sessionId}/fonts/${ordinal}` }));
        return send(res, 200, { fonts });
      }
      const font = /^\/fonts\/([0-9]{1,3})$/.exec(rest);
      if (font && req.method === 'GET') {
        const entry = FONTS[Number(font[1])];
        if (!entry) return error(res, 404, 'not_found', 'No such font.');
        res.writeHead(200, { 'Content-Type': 'font/ttf', 'Content-Length': entry.bytes.length, 'Cache-Control': 'private, no-store' });
        res.end(entry.bytes);
        record({ kind: 'font', sessionId: session.sessionId, path: rest });
        return true;
      }
      if (rest === '/file') {
        // The file while the session plays it directly, or for 5 s after a PATCH replaced that.
        if (serves(session, { method: 'directPlay', plan: session.method === 'directPlay' ? session.plan : session.retired.findLast((old) => old.method === 'directPlay')?.plan ?? -1 })) return sendFile(req, res, session);
        return error(res, 404, 'not_found', 'This session plays through HLS.');
      }
      if (rest === '/master.m3u8' || rest.startsWith('/video/') || rest.startsWith('/audio/')) return sendHls(res, session, rest);
      return error(res, 404, 'not_found', 'Not found.');
    }
    return false; // the fake upstream's 404
  }

  upstream.options.override = route;
  // The current server by default (NEW_SERVER): its renewal on, by its rule — a live session of the profile on the renewing
  // device (the record: upstream.cjs `playback`), an advancing `playing` report in the window — and GET /server says the rule.
  Object.assign(upstream.options, { pinRenewal: true, renewWhilePlaying: true, liveSession: null });
  syncFeatures();

  /** GET /server's `features` as the contract says (accessEndReason, accessEndSignedOut; pinRenewal advertises the rule). */
  function syncFeatures() {
    upstream.options.serverFeatures = { ...(contract.accessEndReason ? { accessEndReason: true } : {}), ...(contract.signedOut ? { accessEndSignedOut: true } : {}) };
    upstream.options.advertiseRule = Boolean(contract.pinRenewal);
  }

  return {
    media,
    items,
    log,
    options,
    delays,
    preferences,
    get link() {
      return { bps: link.bps, freeBytes: link.freeBytes, sent: link.sent };
    },
    get url() {
      return upstream.url;
    },
    get requests() {
      return upstream.requests;
    },
    /** The fake upstream's auth switches and counters (pinRenewal, liveSession, accessTtlMs; renewals). */
    auth: upstream.options,
    authCounters: upstream.counters,
    get streams() {
      return streams.size;
    },
    async start() {
      await upstream.start();
      sweeper = setInterval(sweep, options.sweepMs);
    },
    async stop() {
      clearInterval(sweeper);
      for (const timer of timers) clearTimeout(timer);
      timers.clear();
      for (const res of streams) res.destroy();
      await upstream.stop();
    },
    push,
    writeState,
    stateOf,
    sweep,
    session: (id) => sessions.get(id) ?? null,
    /** The ids of the sessions the server holds live now (not ended, not lapsed), in creation order. */
    liveSessions: () => live().map((session) => session.sessionId),
    /** The server's clock (ms) and its JSON form: another device's writes are stamped with it. */
    now: () => serverMs(),
    iso: (ms = now()) => iso(ms),
    /** The server's clock runs `ms` ahead of this machine's (behind when negative): every timestamp it sends moves. */
    setSkew(ms) {
      skew = Number(ms) || 0;
    },
    /** HLS media segments answer `503 capacity` `busy` from now on, each after `holdMs` (the server holds them
     *  SEGMENT_HOLD_MS, 20 s: a case passes that to see the hold; 0 answers at once), or again as usual (false).
     *  `status` 502 / 504: a server that is away instead (a gateway's answer while it restarts). `count`: only the next
     *  that many segment requests, then they are served again. */
    busySegments(on = true, { holdMs = 0, status = 503, count = Infinity } = {}) {
      busy = on ? { holdMs, status, count } : null;
    },
    /** Scripted capacity answers for the sessions of `itemId`, per rung (capacityAnswer): `{ [variantId]: { reason:
     *  'preparing' | 'busy' | 'no_encoder' | null, leadMs, holdMs, answerAfterMs, estimate, kinds, untilMs, retryAfter },
     *  producers: { [variantId]: 'node-…' } }`; null clears them. */
    setCapacity(itemId, rules) {
      if (rules) capacityRules.set(itemId, rules);
      else capacityRules.delete(itemId);
    },
    /** A session's leads (preparing: { startAt, window, inflight, restarts } per rung), for assertions. */
    leadsOf: (sessionId) => sessions.get(sessionId)?.leads ?? null,
    SEGMENT_HOLD_MS,
    NEED_NOW_HOLD_MS,
    /** The app stops receiving these events (a lost event stream); [] delivers them again. */
    dropEvents(names = []) {
      dropped.clear();
      for (const name of names) dropped.add(name);
    },
    /** The profile's preferences (the create's audio and subtitle defaults; GET /me/preferences). */
    setPreferences(change) {
      Object.assign(preferences, change);
    },
    /** One scripted answer for the next request of `kind` ('create' | 'progress' | 'patch') that `match` accepts. */
    failNext(kind, status, body, match = null) {
      once.push({ kind, status, body, match });
    },
    /** The link Direct Play files (and HLS segments, `hls`) arrive over from now on: `bps` (null: unlimited) after
     *  `freeBytes` sent at once. */
    setLink({ bps = null, freeBytes = 0, hls = false } = {}) {
      Object.assign(link, { bps, freeBytes, sent: 0, at: 0, hls });
    },
    setSeekShape(shape) {
      seekShape = shape;
    },
    /** /home for this fake (an object or a function of nothing); null = the shell tests' minimal one. */
    setHome(data) {
      home = data;
    },
    endSession,
    /** Every device sign-in revoked server-side and nothing else (refresh tokens only: the access tokens live on, and no event
     *  is sent) — an older server's device revoke, found by the next mint. */
    revokeDevices() {
      upstream.revokeAll();
    },
    /** A profile taken off every device that lists it as a household profile (its mint there: 403 forbidden), nothing sent. */
    excludeProfile(userId) {
      upstream.excludeProfile(userId);
    },
    /** An admin disables a profile that is a sign-in's OWN profile, as the server does it (PlayerAdminService:
     *  RevokeUserDevicesAsync, then UserChanged): every device it signed in on is revoked with every access token minted on it
     *  (POST /auth/token and GET /profiles with those refresh tokens answer 401), household devices of other sign-ins no longer list
     *  it, and the revoked devices hear `auth.revoked {device}`. (excludeProfile alone is the unsaid half: refresh tokens only.) */
    disableOwnProfile(userId) {
      const devices = new Set([...upstream.refreshTokens].filter(([, entry]) => entry.userId === userId).map(([value]) => value));
      upstream.excludeProfile(userId);
      for (const [value, entry] of upstream.accessTokens) if (entry.userId === userId || devices.has(entry.device)) upstream.accessTokens.delete(value);
      push('auth.revoked', { reason: 'device' });
    },
    /** The server restarted: it knows no session any more (every old id → 404, and a DELETE saves nothing). */
    restart() {
      sessions.clear();
    },
    /** The next `count` masters of `itemId`'s Direct Stream sessions answer `503 capacity` after `holdMs` (the server's 6 s
     *  need-now bound by default): their Original's init was not ready. An older server answers `busy`, Retry-After
     *  2, whatever the init waited for; the current server (PlaybackController) names the init's
     *  answer: `reason` ('busy' | 'preparing' | 'no_encoder' | null for a failure) and, for `preparing`, `readyIn` (seconds:
     *  `readyInSeconds` + X-Snacks-Ready-In, Retry-After = estimate − 2 s clamped 2–10, 5 s without one). */
    masterBusy(itemId, { count = 1, holdMs = 6000, reason = 'busy', readyIn = null } = {}) {
      masterHolds.set(itemId, { count, holdMs, reason, readyIn });
    },
    /** From now on progress reports are stored on arrival as usual but answered only when the returned release() is called
     *  (a slow way back, for as long as the case needs — never a guess at how long a loaded machine takes). */
    holdAnswers() {
      let release;
      const promise = new Promise((resolve) => { release = resolve; });
      const gate = { promise };
      answerGate = gate;
      return () => {
        if (answerGate === gate) answerGate = null;
        release();
      };
    },
    /** Every extracted ASS script forgotten (a server whose subtitle cache is empty: the next session's tracks have no
     *  `styled` until extracted again). */
    clearExtracted() {
      extracted.clear();
    },
    /** The next `count` ASS script requests are refused for now: 503 capacity, no reason, Retry-After 10. */
    failAss(count = 1) {
      assUnavailable = count;
    },
    /** The ASS script served for subtitle track `trackId` from now on (null: the fixture's again). */
    setAssScript(trackId, text) {
      if (text === null || text === undefined) assScripts.delete(trackId);
      else assScripts.set(trackId, String(text));
    },
    /** The create answers `503 capacity` for sessions of these methods (default: transcodes) as the server's admission does:
     *  `{ reason: 'no_encoder' | 'busy' | null, retryAfter, message, methods }`; null admits again. */
    setAdmission(rule) {
      admission = rule ?? null;
    },
    /** Every open event stream ends now (the server or a proxy cut it): the app reconnects (core/events.js). */
    cutStreams() {
      const open = streams.size;
      for (const res of [...streams]) {
        try { res.end(); } catch { /* already gone */ }
      }
      return open;
    },
    /** The title's file was replaced under a new version id: the old id is unknown from now on (a create naming it → 404). */
    replaceVersion(itemId, oldId, newId) {
      const item = items.get(itemId);
      const index = item.versions.findIndex((v) => v.id === oldId);
      const fresh = { ...item.versions[index], id: newId };
      FACTS.set(newId, { ...factsOf(item.versions[index]) });
      item.versions = item.versions.map((v, i) => (i === index ? fresh : v));
      if (lastFile.get(itemId) === oldId) lastFile.delete(itemId);
      return fresh;
    },
    /** For `ms` from now progress reports reach nothing (held unanswered, then answered as the server is by then): the
     *  lease lapses as it does for a device that slept or lost its link. */
    holdProgress(ms, { fail = false, store = false } = {}) {
      progressHold.release();
      let release;
      const released = new Promise((resolve) => { release = resolve; });
      progressHold = { until: now() + ms, release, released, fail, store };
    },
    /** The contract members this fake server sends: { writerEcho, progressEcho,
     *  leaseEcho, accessReason, accessEndReason, tokenRevoked, perBearer, pinRequired, pinRenewal, signedOut } — NEW_SERVER by
     *  default (the current server: every member on); NO_SIGNED_OUT_SERVER: a server without `signedOut`; OLD_SERVER: an
     *  older server without these members. */
    setContract(change) {
      Object.assign(contract, change);
      syncFeatures();
    },
    /** The server shapes as constants: setContract(api.OLD_SERVER) is an older server without these members;
     *  setContract(api.NO_SIGNED_OUT_SERVER) is a server without `signedOut` (`pinRequired` may ride beside a device
     *  sign-out). */
    NEW_SERVER,
    NO_SIGNED_OUT_SERVER,
    OLD_SERVER,
    /** An admin sets (or clears, with null) a profile's PIN while it plays: the
     *  profile's `hasPin` follows; every live session ends `access` (`revoked` on a server without the `access` end reason) with `tokenRevoked: true`
     *  and `pinRequired` (the profile has a PIN now or not), then its tokens are deleted and `auth.revoked {profile}` follows. */
    setPin(userId, pin, { endSessions = true } = {}) {
      upstream.setPin(userId, pin);
      if (!endSessions) return; // a fixture reset between cases, not an admin's change: nothing is published
      const reason = contract.accessReason ? ACCESS_REASON : 'revoked';
      for (const session of live()) {
        finish(session, reason, true, Boolean(pin));
        push('session.ended', { sessionId: session.sessionId, reason, ...saidRevoked(reason, true), ...saidPin(saidRevoked(reason, true).tokenRevoked, Boolean(pin)) });
      }
      revokeTokens('profile', userId);
    },
    /** The title's HLS sessions serve a separate audio rendition (`#EXT-X-MEDIA TYPE=AUDIO`, one per audio track, over one
     *  audio-only rendition) beside video-only variants, as the server's demuxed sessions do; false: muxed again.
     *  Its media is made with ffmpeg on first use. `delayMs`: each audio segment is answered that much later (the audio
     *  rendition's own pace, so a case can order it after the picture's answers). `preparing: { count, fromSegment, readyIn }`:
     *  the next `count` audio segments from index `fromSegment` on are answered `503 capacity preparing` with that estimate
     *  (after `delayMs`, Retry-After = estimate − 2 s, 2–10), then served — the audio rendition being prepared too; its rows carry `reason: 'preparing'`. */
    setAudioRendition(itemId, on = true, { delayMs = 0, preparing = null } = {}) {
      if (on && !ensureDemuxedMedia()) throw new Error('ffmpeg is needed for the separate audio rendition');
      const prep = preparing ? { count: Math.max(0, Number(preparing.count) || 0), fromSegment: Math.max(0, Number(preparing.fromSegment) || 0), readyIn: Math.max(1, Math.round(Number(preparing.readyIn) || 5)) } : null;
      if (on) demuxedTitles.set(itemId, { delayMs: Math.max(0, Number(delayMs) || 0), preparing: prep });
      else demuxedTitles.delete(itemId);
    },
    /** The server's second clock read, in ms after the stamp's (ShouldSaveProgress: 1 ms by default). */
    setDueDelay(ms) {
      dueDelayMs = Math.max(0, Number(ms) || 0);
    },
    /** Ends a hold at once: the held reports are answered now (as the server is by then). */
    releaseProgress() {
      progressHold.release();
      progressHold = { until: 0, release: () => {}, released: Promise.resolve() };
    },
    /** Another device of this profile opens a session of `itemId` (its id, for its own session.ended). */
    openSession(itemId) {
      const result = create({ itemId, versionId: null, startPositionSeconds: 0, profile: { directPlay: { containers: ['mp4'], videoCodecs: ['h264'], audioCodecs: ['aac'] } } });
      if (result.status !== 200) throw new Error(`another device's session: ${result.status} ${JSON.stringify(result.body)}`);
      return result.session.sessionId;
    },
    rows: (kind, sessionId = null) => log.filter((row) => row.kind === kind && (sessionId === null || row.sessionId === sessionId)),
    clearState(itemId) {
      states.delete(itemId);
      lastFile.delete(itemId);
    },
  };
}

module.exports = { createMediaApi, ensureWiringMedia, NEW_SERVER, NO_SIGNED_OUT_SERVER, OLD_SERVER };

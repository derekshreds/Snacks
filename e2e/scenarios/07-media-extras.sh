#!/usr/bin/env bash
# Scenario 07 — the media server's background extras end to end, on a real published app with the real ffmpeg:
# seek thumbnails (trickplay), motion previews and resume frames, the admin pages that show them, and the transcoder-safety
# rules around them.
#
#   module off   → no mediaserver.db, no metadata folder, the admin jobs API answers 404 server_disabled and its page 404
#   library      → a small synthetic library: a 150 s colour-per-second 640×360 Matroska (1 s keyframes) whose timestamps
#                  start 3 s in (a source-PTS session timeline), the same as an MPEG-TS starting ≈ 603 s in (a searched
#                  container on a zero-based session timeline), a 75 s 1920×1080 H.264 MP4 with AAC, and a 75 s 1280×720
#                  HEVC Main10 PQ (HDR10) Matroska; plus a second library with one clip
#   trickplay    → a session's trickplay.json (503 + Retry-After is retried here; the single-fetch case is below):
#                  geometry > 0, every sheet URL matches the player's /api/media/v1/trickplay/<64 hex>.jpg rule, a sheet is
#                  columns×tileWidth by rows×tileHeight, served immutable (private) with its ETag, 401 without a token, 404
#                  for an upper-case key; two sheets each; tile n (n = 1, 3, 6, 10 and 26 on the second sheet) equals the
#                  source frame at session time n·interval read by absolute PTS — MKV: PTS n·interval, not the zero-based
#                  PTS 3 + n·interval; TS: start + n·interval, not one interval later
#   resume frame → a session ended in the middle (33.4 s) → userState.resumeFrame on /items/{id} within a minute; its
#                  colour is the source's at the keyframe at or before 33.4 s
#   one fetch    → while a preview encode runs, a new session's trickplay.json fetched ONCE (as the shipped player does,
#                  no retry) answers 200: the playing title's set stops the encode at once; the preemption
#                  is counted
#   previews     → /home's row cards of the 1080p and the HDR title get previewUrl (player rule
#                  /api/media/v1/previews/<16–128 base64url>.mp4) and previewPoster: ≤ 12 MiB, one H.264 video stream and
#                  no audio, ≥ 1920 wide for the 1080p source, SDR (BT.709, never PQ/HLG), moov before mdat
#   priority     → every ffmpeg the extras run is at nice 19 (sampled while previews are made and no playback session
#                  runs; at least one sample is required)
#   restricted   → a profile limited to the second library sees none of the first library's thumbnail, preview, poster or
#                  resume-frame keys anywhere in its /home, /items or /search, and 404 on the title
#   admin        → the Now playing / History / Encoders / Background jobs pages answer 200; the jobs API counts the work,
#                  disk per kind; history has the sessions with names and method
#   module off   → turned off while a preview encode runs and another waits (two late arrivals): no ffmpeg left, no file
#                  added to the thumbnail or preview folders afterwards, /home 404, pages 404
#
# All media is generated (lavfi test patterns and tones); accounts, passwords and the API key are synthetic and never
# printed. Secrets never reach a command line (curl config on stdin, bodies in 0600 files, jq reads them from its
# environment). Loopback only. A passing run deletes its media, thumbnails, previews and transcode cache and keeps logs
# and JSON; a failed run keeps everything.
set -euo pipefail
source "$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/lib.sh"

PORT="${PORT:-6971}"
BASE="http://127.0.0.1:$PORT"
FF="${FFMPEG_PATH:-ffmpeg}"
FP="${FFPROBE_PATH:-ffprobe}"
PREVIEW_WAIT="${PREVIEW_WAIT:-420}"
require jq curl awk od "$FF" "$FP" dotnet
# The app runs the same ffmpeg (FFMPEG_PATH, or ffmpeg on PATH): libx264, libx265 and aac for the generated media and the
# previews, and the zscale filter (libzimg) that tone-maps the HDR title's preview. Without zscale that preview is never
# requested and the scenario would wait PREVIEW_WAIT for nothing, so every one is checked up front.
FF_ENCODERS="$("$FF" -hide_banner -encoders 2>/dev/null || true)"
FF_FILTERS="$("$FF" -hide_banner -filters 2>/dev/null || true)"
for encoder in libx264 libx265 aac; do
    grep -q " $encoder " <<<"$FF_ENCODERS" \
        || { echo "FATAL: $FF has no $encoder encoder (set FFMPEG_PATH/FFPROBE_PATH to a full build, e.g. electron-app/ffmpeg/)"; exit 1; }
done
grep -q ' zscale ' <<<"$FF_FILTERS" \
    || { echo "FATAL: $FF has no zscale filter (libzimg), which the HDR preview needs (set FFMPEG_PATH/FFPROBE_PATH to a full build, e.g. electron-app/ffmpeg/)"; exit 1; }

while read -r name; do unset "$name"; done < <(compgen -e | grep '^SNACKS_' | grep -v '^SNACKS_E2E_' || true)
export E2E_BIND_HOST=127.0.0.1
require_free_ports "$PORT"
random_hex() { od -An -tx1 -N"$1" /dev/urandom | tr -d ' \n'; }
SNACKS_API_KEY="e2e-$(random_hex 20)"
export SNACKS_API_KEY
PASSWORD="e2e-synthetic-password-$(random_hex 4)"
ADMIN_PASSWORD="e2e-admin-password-$(random_hex 4)"

RUN="$(new_run_dir 07-media-extras)"
LIB="$RUN/library"
WORK="$RUN/work"
META="$WORK/config/media-metadata"
umask 077
echo "=== Scenario 07: media extras (trickplay, previews, resume frames, admin pages) ==="
echo "    run dir: $RUN"

# ---- helpers (05's patterns) -----------------------------------------------------------------------------------------
body_file() { local file; file="$(mktemp "$RUN/.body.XXXXXX")"; printf '%s' "$1" >"$file"; echo "$file"; }
aapi() {
    local body="${3:-}" file="" args=(-fsS -X "$1" "$BASE$2") status=0
    if [[ -n "$body" ]]; then file="$(body_file "$body")"; args+=(-H 'Content-Type: application/json' --data-binary "@$file"); fi
    printf 'header = "X-Api-Key: %s"\n' "$SNACKS_API_KEY" | curl -K - "${args[@]}" || status=$?
    [[ -z "$file" ]] || rm -f "$file"
    return "$status"
}
acode() { printf 'header = "X-Api-Key: %s"\n' "$SNACKS_API_KEY" | curl -K - -s -o "${2:-/dev/null}" -w '%{http_code}' "$BASE$1" || true; }
papi() {
    local token="$1" body="${4:-}" file="" args=(-fsS -X "$2" "$BASE$3") status=0
    if [[ -n "$body" ]]; then file="$(body_file "$body")"; args+=(-H 'Content-Type: application/json' --data-binary "@$file"); fi
    if [[ -n "$token" ]]; then printf 'header = "Authorization: Bearer %s"\n' "$token" | curl -K - "${args[@]}" || status=$?
    else curl "${args[@]}" || status=$?; fi
    [[ -z "$file" ]] || rm -f "$file"
    return "$status"
}
# pget TOKEN PATH OUT [HEADERS_OUT] — GET to a file; prints the status.
pget() {
    local args=(-s -o "$3" -w '%{http_code}' "$BASE$2")
    [[ -z "${4:-}" ]] || args+=(-D "$4")
    if [[ -n "$1" ]]; then printf 'header = "Authorization: Bearer %s"\n' "$1" | curl -K - "${args[@]}" || true
    else curl "${args[@]}" || true; fi
}
check() { local what="$1"; shift; "$@" >/dev/null || { echo "ASSERT FAILED: $what"; exit 1; }; echo "[assert] $what"; }
fail() { echo "ASSERT FAILED: $*"; exit 1; }
login_body() { P="$PASSWORD" jq -nc --arg u "$1" --arg d "$2" '{username:$u,password:env.P,deviceName:$d,platform:"linux"}'; }
descendants() { ps -axo pid=,ppid= | awk -v root="$1" '{ p[$1]=$2 } END { keep[root]=1; changed=1
    while (changed) { changed=0; for (c in p) if (!(c in keep) && (p[c] in keep)) { keep[c]=1; changed=1 } }
    for (c in keep) if (c != root) print c }'; }
ffmpeg_below() { local n=0 pid; for pid in $(descendants "$1"); do ps -o comm= -p "$pid" 2>/dev/null | grep -Eq 'ff(mpeg|probe)$' && n=$((n + 1)); done; echo "$n"; }
# nice_of_ffmpeg_below PID — "pid:nice" of every ffmpeg below PID.
nice_of_ffmpeg_below() { local pid; for pid in $(descendants "$1"); do
    ps -o comm= -p "$pid" 2>/dev/null | grep -Eq 'ffmpeg$' && echo "$pid:$(ps -o nice= -p "$pid" 2>/dev/null | tr -d ' ')"; done; true; }
# sample_nice — records the nice value of every ffmpeg below the instance. Called only while no playback session runs (an HLS
# session's own ffmpeg is not an extra), so every sampled ffmpeg is a background extra.
NICES=""
sample_nice() { [[ -n "$NICES" ]] && nice_of_ffmpeg_below "$PID" >>"$NICES"; true; }
# poll_fast DESCRIPTION TIMEOUT_S COMMAND... — poll_until in 0.25 s steps (lib.sh's poll_until counts whole seconds).
poll_fast() {
    local desc="$1" timeout="$2" tries=0; shift 2
    until "$@"; do
        sleep 0.25; tries=$((tries + 1))
        (( tries < timeout * 4 )) || { echo "FATAL: timed out (${timeout}s) waiting for: $desc"; exit 1; }
    done
    echo "[ok] $desc ($(awk -v t="$tries" 'BEGIN { printf "%.2f", t / 4 }')s)" >&2
}
# mean_rgb FILE [ffmpeg input options…] — the first picture's mean colour "R G B" (area scale to one pixel). VF crops first.
mean_rgb() {
    local file="$1"; shift
    "$FF" -hide_banner -loglevel error -nostdin "$@" -i "$file" -frames:v 1 \
        -vf "${VF:-null},scale=1:1:flags=area,format=rgb24" -f rawvideo - | od -An -tu1 | xargs
}
distance() { awk -v a="$1" -v b="$2" 'BEGIN { split(a, x, " "); split(b, y, " "); d = 0
    for (i = 1; i <= 3; i++) d += (x[i] > y[i] ? x[i] - y[i] : y[i] - x[i]); printf "%.1f", d / 3 }'; }
lt() { awk -v a="$1" -v b="$2" 'BEGIN { exit !(a < b) }'; }
PROFILE='{"directPlay":{"containers":["mp4","mov"],"videoCodecs":["h264"],"audioCodecs":["aac","mp3","flac"]},
          "mse":{"videoCodecs":[{"codec":"h264","maxLevel":52}],"audioCodecs":["aac","mp3","flac"]},
          "hdr":[],"maxWidth":1920,"maxHeight":1080,"maxAudioChannels":2,"audioTrackSwitching":true}'
session_body() { jq -nc --argjson item "$1" --argjson profile "$PROFILE" '{itemId:$item, quality:"auto", startPositionSeconds:0, subtitleId:"off", profile:$profile}'; }
wait_scans() {
    local id
    for id in "$@"; do
        done_scan() { aapi GET "/api/media-server/libraries/$id/status" | jq -e '.scan.state == "idle" and .scan.probePending == 0 and .scan.completedAt != null' >/dev/null; }
        poll_until "library $id scanned and probed" 240 1 done_scan
    done
}

# ---- media (synthetic; backdated so the scanner's "recently modified" rule does not defer it) -----------------------
mk() { local out="$1"; shift; mkdir -p "$(dirname "$out")"; "$FF" -hide_banner -loglevel error -nostdin -y "$@" "$out"; }
# Colour index c = ⌊t + 0.5⌋ + 1 changes at x.5 s, a keyframe on every whole second: the picture at a whole second t is c = t + 1.
COLOUR="color=c=black:s=320x180:r=24:d=150,format=gbrp,geq=r='mod((floor(T+0.5)+1)*53\,256)':g='mod((floor(T+0.5)+1)*101\,256)':b='mod((floor(T+0.5)+1)*197\,256)',scale=640:360,format=yuv420p"
COLOUR_MKV="$LIB/Movies/E2E Colour (2024)/E2E Colour (2024).mkv"
BROADCAST_TS="$LIB/Movies/E2E Broadcast (2024)/E2E Broadcast (2024).ts"
MOTION_MP4="$LIB/Movies/E2E Motion (2024)/E2E Motion (2024).mp4"
PQ_MKV="$LIB/Movies/E2E Highlight (2024)/E2E Highlight (2024).mkv"
# The Matroska's timestamps start 3 s in: its HLS session keeps source PTS (t = PTS), so tile n is PTS n·interval — not the
# zero-based PTS 3 + n·interval (a start-0 file could not tell the conventions apart).
mk "$COLOUR_MKV" -f lavfi -i "$COLOUR" -f lavfi -i "sine=f=440:r=48000:d=150" \
    -c:v libx264 -preset ultrafast -g 24 -keyint_min 24 -sc_threshold 0 -pix_fmt yuv420p -c:a aac -b:a 96k -ac 2 -output_ts_offset 3
mk "$BROADCAST_TS" -i "$COLOUR_MKV" -map 0 -c copy -output_ts_offset 600 -f mpegts
mk "$MOTION_MP4" -f lavfi -i "testsrc2=s=1920x1080:r=24:d=75" -f lavfi -i "sine=f=520:r=48000:d=75" \
    -c:v libx264 -preset veryfast -crf 23 -g 48 -pix_fmt yuv420p -c:a aac -b:a 128k -ac 2 -movflags +faststart
mk "$PQ_MKV" -f lavfi -i "testsrc2=s=1280x720:r=24:d=75,format=yuv420p10le,setparams=color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc:range=tv" \
    -f lavfi -i "sine=f=600:r=48000:d=75" -map 0:v -map 1:a \
    -c:v libx265 -preset ultrafast -x265-params "log-level=error:keyint=48:hdr10=1:colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc" \
    -pix_fmt yuv420p10le -tag:v hvc1 -c:a aac -b:a 96k -ac 2
mk "$LIB/Kids/E2E Kids Clip (2024)/E2E Kids Clip (2024).mp4" -f lavfi -i "testsrc2=s=640x360:r=24:d=20" -f lavfi -i "sine=f=330:r=48000:d=20" \
    -c:v libx264 -preset ultrafast -g 48 -pix_fmt yuv420p -c:a aac -b:a 64k -ac 2 -movflags +faststart
# Two late arrivals, moved into the library in section 8 (distinct pictures: byte-identical copies would share one file row).
LATE="$RUN/late"
mk "$LATE/E2E Late One (2024)/E2E Late One (2024).mp4" -f lavfi -i "testsrc2=s=1920x1080:r=24:d=90" -c:v libx264 -preset ultrafast -crf 26 -g 48 -pix_fmt yuv420p -movflags +faststart
mk "$LATE/E2E Late Two (2024)/E2E Late Two (2024).mp4" -f lavfi -i "testsrc=s=1920x1080:r=24:d=95" -c:v libx264 -preset ultrafast -crf 26 -g 48 -pix_fmt yuv420p -movflags +faststart
find "$LIB" "$LATE" -type f -exec touch -t 202401010000 {} +
echo "[media] $(find "$LIB" -type f | wc -l | tr -d ' ') synthetic files (+ 2 late arrivals)"

build_app
PID="$(start_instance media "$PORT" "$WORK")"

# ---- 1. module off: nothing of the extras exists ---------------------------------------------------------------------
[[ ! -e "$WORK/config/mediaserver.db" && ! -e "$META" ]] || fail "the module wrote files while off"
echo "[assert] no mediaserver.db and no metadata folder while off"
assert_eq "$(acode /api/media-server/jobs "$RUN/off-jobs.json")" 404 "jobs API while off"
assert_eq "$(jq -r .error "$RUN/off-jobs.json")" server_disabled "jobs API error code while off"
for page in now-playing history encoders jobs; do assert_eq "$(acode "/media-server/$page")" 404 "/media-server/$page while off"; done

# ---- 2. on, libraries, sign-in, profiles ----------------------------------------------------------------------------
aapi PUT /api/media-server/settings "$(aapi GET /api/media-server/settings | jq -c '.settings | .enabled = true')" >/dev/null
module_on() { aapi GET /api/media-server/status | jq -e '.state == "on"' >/dev/null; }
poll_until "media server on" 60 1 module_on
extras_lib="$(aapi POST /api/media-server/libraries "$(jq -nc --arg m "$LIB/Movies" '{name:"E2E Extras",kind:"video",folders:[$m]}')" | jq -er .library.id)"
kids_lib="$(aapi POST /api/media-server/libraries "$(jq -nc --arg m "$LIB/Kids" '{name:"E2E Kids",kind:"video",folders:[$m]}')" | jq -er .library.id)"
wait_scans "$extras_lib" "$kids_lib"
# The pages (before sign-in: the local network may open the control panel without a password, the default).
for page in now-playing history encoders jobs; do
    assert_eq "$(acode "/media-server/$page" "$RUN/page-$page.html")" 200 "/media-server/$page"
    grep -q "data-page=\"media-server-$page\"" "$RUN/page-$page.html" || fail "/media-server/$page does not name its page"
done
saved="$(aapi POST /api/auth/config "$(A="$ADMIN_PASSWORD" jq -nc '{enabled:true,username:"e2e-admin",password:env.A}')")"
assert_eq "$(jq -r .success <<<"$saved")" true "control-panel sign-in enabled (library restrictions need it)"
aapi POST /api/media-server/players "$(P="$PASSWORD" jq -nc '{username:"e2e-viewer",displayName:"E2E Viewer",password:env.P}')" >/dev/null
aapi POST /api/media-server/players "$(P="$PASSWORD" jq -nc --argjson lib "$kids_lib" '{username:"e2e-kid",displayName:"E2E Kid",password:env.P,allLibraries:false,libraryIds:[$lib]}')" >/dev/null
viewer="$(papi "" POST /api/media/v1/auth/login "$(login_body e2e-viewer "E2E viewer device")" | jq -er .accessToken)"
kid="$(papi "" POST /api/media/v1/auth/login "$(login_body e2e-kid "E2E kid device")" | jq -er .accessToken)"
movies="$(papi "$viewer" GET '/api/media/v1/items?type=movie&sort=title')"
id_of() { jq -er --arg t "$1" '.items[] | select(.title == $t) | .id' <<<"$movies"; }
colour_id="$(id_of "E2E Colour")"; broadcast_id="$(id_of "E2E Broadcast")"; motion_id="$(id_of "E2E Motion")"; pq_id="$(id_of "E2E Highlight")"
echo "[ok] library: colour $colour_id, broadcast $broadcast_id, motion $motion_id, HDR $pq_id"

# ---- 3. trickplay: manifest, sheets, tile times against ffmpeg grabs -------------------------------------------------
# manifest TOKEN SESSION_JSON OUT — the session's trickplay.json, retrying 503 (Retry-After) like the player will.
manifest() {
    local url code tries=0
    url="$(jq -er .trickplayUrl "$2")"
    while :; do
        code="$(pget "$1" "$url" "$3" "$3.headers")"
        [[ "$code" == 200 ]] && return 0
        [[ "$code" == 503 ]] || fail "trickplay.json answered $code"
        tries=$((tries + 1)); (( tries < 30 )) || fail "trickplay.json still 503 after $tries tries"
        sleep "$(awk 'tolower($1) == "retry-after:" { gsub(/\r/, "", $2); print $2 }' "$3.headers" | head -1 || echo 2)"
    done
}
# grab_pts FILE PTS — the mean colour of the first frame at or after absolute PTS (decoded from the start with the file's own
# timestamps: no seek, so neither a searched container nor the CLI's start-time handling can move the reference).
grab_pts() {
    "$FF" -hide_banner -loglevel error -nostdin -copyts -i "$1" -vf "select='gte(t\,$2)',scale=1:1:flags=area,format=rgb24" -frames:v 1 -f rawvideo - \
        | od -An -tu1 | xargs
}
check_tiles() {   # check_tiles NAME SOURCE MANIFEST ORIGIN OTHER — tile n == the frame at PTS ORIGIN + n·interval, not at OTHER + n·interval
    local name="$1" source="$2" m="$3" origin="$4" other="$5" interval tw th cols rows per n sheet cell x y tile at near far dn df
    interval="$(jq -er .intervalSeconds "$m")"; tw="$(jq -er .tileWidth "$m")"; th="$(jq -er .tileHeight "$m")"
    cols="$(jq -er .columns "$m")"; rows="$(jq -er .rows "$m")"; per=$((cols * rows))
    assert_ge "$(jq '.sheets | length' "$m")" 2 "$name has two sheets (tiles past the first sheet are checked)"
    for n in 1 3 6 10 26; do
        sheet=$((n / per)); cell=$((n % per)); x=$(( (cell % cols) * tw )); y=$(( (cell / cols) * th ))
        tile="$(VF="crop=$tw:$th:$x:$y" mean_rgb "$RUN/$name-sheet-$sheet.jpg")"
        at="$(awk -v o="$origin" -v n="$n" -v i="$interval" 'BEGIN { printf "%.3f", o + n * i }')"
        near="$(grab_pts "$source" "$at")"
        far="$(grab_pts "$source" "$(awk -v o="$other" -v n="$n" -v i="$interval" 'BEGIN { printf "%.3f", o + n * i }')")"
        dn="$(distance "$tile" "$near")"; df="$(distance "$tile" "$far")"
        lt "$dn" 12 && lt "$dn" "$df" || fail "$name tile $n ($tile, sheet $sheet) is not the frame at PTS $at ($near; the other reading $far)"
        echo "[assert] $name tile $n (sheet $sheet) = frame at PTS $at (Δ $dn; the other reading Δ $df)"
    done
}
trickplay_of() {   # trickplay_of NAME ITEM_ID SOURCE ORIGIN OTHER — a session's manifest and sheets, then the tiles
    local name="$1" item="$2" source="$3" origin="$4" other="$5" m sheets n=0 url code headers
    papi "$viewer" POST /api/media/v1/playback/sessions "$(session_body "$item")" >"$RUN/$name-session.json"
    m="$RUN/$name-trickplay.json"
    manifest "$viewer" "$RUN/$name-session.json" "$m"
    jq -e '(.intervalSeconds > 0) and (.tileWidth > 0) and (.tileHeight > 0) and (.columns > 0) and (.rows > 0) and (.sheets | length > 0)' "$m" >/dev/null \
        || fail "$name manifest geometry: $(jq -c 'del(.sheets)' "$m")"
    jq -e '[.sheets[] | test("^/api/media/v1/trickplay/[A-Fa-f0-9]{64}\\.jpg$")] | all' "$m" >/dev/null || fail "$name sheet URL fails the player's rule"
    sheets="$(jq -r '.sheets[]' "$m")"
    for url in $sheets; do
        headers="$RUN/$name-sheet-$n.headers"
        code="$(pget "$viewer" "$url" "$RUN/$name-sheet-$n.jpg" "$headers")"
        assert_eq "$code" 200 "$name sheet $n"
        grep -qi '^cache-control:.*immutable' "$headers" || fail "$name sheet $n is not served immutable"
        grep -qi '^cache-control:.*private' "$headers" || fail "$name sheet $n is not cached privately"
        grep -qi '^etag:' "$headers" || fail "$name sheet $n has no ETag"
        n=$((n + 1))
    done
    local dims; dims="$("$FP" -v error -show_entries stream=width,height -of csv=p=0 "$RUN/$name-sheet-0.jpg")"
    assert_eq "$dims" "$(jq -r '"\(.columns * .tileWidth),\(.rows * .tileHeight)"' "$m")" "$name sheet 0 is columns×tileWidth by rows×tileHeight"
    check_tiles "$name" "$source" "$m" "$origin" "$other"
}
NICES="$RUN/ffmpeg-nice.txt"; : >"$NICES"
ts_start="$("$FP" -v error -show_entries format=start_time -of csv=p=0 "$BROADCAST_TS")"
mkv_start="$("$FP" -v error -show_entries format=start_time -of csv=p=0 "$COLOUR_MKV")"
assert_eq "$(awk -v s="$mkv_start" 'BEGIN { printf "%.0f", s }')" 3 "the colour Matroska starts 3 s in"
# MKV: source PTS (t = PTS; the zero-based reading would be PTS 3 + t). TS: zero-based (t = PTS − start; one interval later is wrong).
trickplay_of colour "$colour_id" "$COLOUR_MKV" 0 "$mkv_start"
trickplay_of broadcast "$broadcast_id" "$BROADCAST_TS" "$ts_start" "$(awk -v s="$ts_start" 'BEGIN { print s + 5 }')"
first_sheet="$(jq -r '.sheets[0]' "$RUN/colour-trickplay.json")"
assert_eq "$(pget "" "$first_sheet" /dev/null)" 401 "a sheet without a token"
assert_eq "$(pget "$viewer" "$(tr 'a-f' 'A-F' <<<"${first_sheet%.jpg}").jpg" /dev/null)" 404 "an upper-case sheet key"
sessions_view="$(aapi GET /api/media-server/sessions)"
assert_eq "$(jq '.items | length' <<<"$sessions_view")" 2 "Now playing lists both sessions"
check "Now playing names the profile and carries the buffer figure" jq -e '.items | all(.profileName == "E2E Viewer" and has("readyAheadSeconds") and (.durationSeconds > 0))' <<<"$sessions_view"

# ---- 4. resume frame of a session ended in the middle ----------------------------------------------------------------
colour_sid="$(jq -er .sessionId "$RUN/colour-session.json")"; broadcast_sid="$(jq -er .sessionId "$RUN/broadcast-session.json")"
papi "$viewer" POST "/api/media/v1/playback/sessions/$colour_sid/progress" '{"positionSeconds":30,"state":"playing"}' >/dev/null
papi "$viewer" DELETE "/api/media/v1/playback/sessions/$colour_sid?positionSeconds=33.4" >/dev/null
papi "$viewer" POST "/api/media/v1/playback/sessions/$broadcast_sid/progress" '{"positionSeconds":5,"state":"playing"}' >/dev/null
papi "$viewer" DELETE "/api/media/v1/playback/sessions/$broadcast_sid" >/dev/null
frame_ready() { papi "$viewer" GET "/api/media/v1/items/$colour_id" | jq -e '.userState.resumeFrame | type == "string"' >/dev/null; }
poll_until "userState.resumeFrame after the session ended at 33.4 s" 60 1 frame_ready
frame="$(papi "$viewer" GET "/api/media/v1/items/$colour_id" | jq -er .userState.resumeFrame)"
[[ "$frame" =~ ^/api/media/v1/artwork/[0-9a-f]{64}$ ]] || fail "resumeFrame is not an artwork URL: $frame"
assert_eq "$(pget "$viewer" "$frame?w=342" "$RUN/resume-frame.jpg")" 200 "the resume frame is served"
# Session time 33.4 = PTS 33.4 (source-PTS timeline): the keyframe at or before it is PTS 33 (one a second, from PTS 3).
frame_rgb="$(mean_rgb "$RUN/resume-frame.jpg")"; at33="$(grab_pts "$COLOUR_MKV" 33.000)"; at34="$(grab_pts "$COLOUR_MKV" 34.000)"
lt "$(distance "$frame_rgb" "$at33")" 12 && lt "$(distance "$frame_rgb" "$at33")" "$(distance "$frame_rgb" "$at34")" \
    || fail "the resume frame ($frame_rgb) is not the keyframe at PTS 33 ($at33; PTS 34 $at34)"
echo "[assert] the resume frame is the keyframe at or before session time 33.4 s"
check "the Continue card carries the session-free trickplay reference" \
    jq -e --argjson id "$colour_id" '[.rows[] | select(.id == "continue") | .items[] | select(.id == $id) | .trickplay.sheets | length > 0] | any' \
    <<<"$(papi "$viewer" GET '/api/media/v1/home?tz=UTC')"

# ---- 5. one manifest fetch while a preview encodes, then motion previews ----------------------------------------------
# The first /home queues the page's previews. While one encodes, a new session (a title without a set) fetches its
# trickplay.json exactly once, as the shipped player does: the playing title's set must stop the encode and be ready within
# the route's 10 s wait (waiting for the whole encode and answering 503 would mean no thumbnails all session).
papi "$viewer" GET '/api/media/v1/home?tz=UTC' >/dev/null
preview_encoding() {
    sample_nice
    aapi GET /api/media-server/jobs >"$RUN/jobs-encoding.json"
    jq -e '[.active[] | select(.kind == "preview" and .progress >= 2)] | length > 0' "$RUN/jobs-encoding.json" >/dev/null
}
poll_fast "a preview encode is running" 180 preview_encoding
preempted_before="$(jq .preempted "$RUN/jobs-encoding.json")"
papi "$viewer" POST /api/media/v1/playback/sessions "$(session_body "$motion_id")" >"$RUN/once-session.json"
once_code="$(pget "$viewer" "$(jq -er .trickplayUrl "$RUN/once-session.json")" "$RUN/once-trickplay.json" "$RUN/once-trickplay.headers")"
assert_eq "$once_code" 200 "one trickplay.json fetch (no retry) while a preview encodes"
jq -e '(.sheets | length > 0) and ([.sheets[] | test("^/api/media/v1/trickplay/[A-Fa-f0-9]{64}\\.jpg$")] | all)' "$RUN/once-trickplay.json" >/dev/null \
    || fail "the single-fetch manifest is not usable: $(jq -c 'del(.sheets)' "$RUN/once-trickplay.json")"
assert_ge "$(aapi GET /api/media-server/jobs | jq .preempted)" "$((preempted_before + 1))" "the running preview encode was stopped for the playing title"
papi "$viewer" DELETE "/api/media/v1/playback/sessions/$(jq -er .sessionId "$RUN/once-session.json")" >/dev/null

previews_ready() {
    sample_nice
    papi "$viewer" GET '/api/media/v1/home?tz=UTC' >"$RUN/home.json"
    jq -e --argjson a "$motion_id" --argjson b "$pq_id" \
        '[.rows[] | select(.id != "continue") | .items[] | select((.id == $a or .id == $b) and (.previewUrl | type == "string")) | .id] | unique | length == 2' \
        "$RUN/home.json" >/dev/null
}
poll_until "previewUrl on the 1080p and the HDR title's cards" "$PREVIEW_WAIT" 3 previews_ready
check "row cards never carry a preview on Continue" jq -e '[.rows[] | select(.id == "continue") | .items[] | has("previewUrl")] | any | not' "$RUN/home.json"
for which in motion pq; do
    item="$motion_id"; [[ "$which" == pq ]] && item="$pq_id"
    url="$(jq -er --argjson id "$item" '[.rows[] | select(.id != "continue") | .items[] | select(.id == $id) | .previewUrl] | first' "$RUN/home.json")"
    poster="$(jq -er --argjson id "$item" '[.rows[] | select(.id != "continue") | .items[] | select(.id == $id) | .previewPoster] | first' "$RUN/home.json")"
    [[ "$url" =~ ^/api/media/v1/previews/[A-Za-z0-9_-]{16,128}\.mp4$ ]] || fail "$which previewUrl fails the player's rule: $url"
    [[ "$poster" =~ ^/api/media/v1/artwork/[0-9a-f]{64}$ ]] || fail "$which previewPoster is not an artwork URL"
    assert_eq "$(pget "$viewer" "$url" "$RUN/preview-$which.mp4" "$RUN/preview-$which.headers")" 200 "$which preview served"
    bytes="$(wc -c <"$RUN/preview-$which.mp4" | tr -d ' ')"
    assert_le "$bytes" 12582912 "$which preview bytes (the shell's 12 MiB cap)"
    grep -qi '^cache-control:.*immutable' "$RUN/preview-$which.headers" || fail "$which preview is not served immutable"
    "$FP" -v error -show_entries stream=codec_type,codec_name,width,height,pix_fmt,color_transfer -of json "$RUN/preview-$which.mp4" >"$RUN/preview-$which.probe.json"
    assert_eq "$(jq '[.streams[] | select(.codec_type == "audio")] | length' "$RUN/preview-$which.probe.json")" 0 "$which preview has no audio"
    assert_eq "$(jq -r '[.streams[] | .codec_type] | join(",")' "$RUN/preview-$which.probe.json")" video "$which preview is one video stream"
    assert_eq "$(jq -r '.streams[0].codec_name + "/" + .streams[0].pix_fmt' "$RUN/preview-$which.probe.json")" h264/yuv420p "$which preview codec"
    transfer="$(jq -r '.streams[0].color_transfer // "unknown"' "$RUN/preview-$which.probe.json")"
    [[ "$transfer" != smpte2084 && "$transfer" != arib-std-b67 ]] || fail "$which preview is HDR ($transfer)"
    echo "[assert] $which preview is SDR ($transfer)"
    # +faststart: the moov box comes before mdat.
    head -c 4096 "$RUN/preview-$which.mp4" | grep -aq moov || fail "$which preview is not faststart"
    assert_eq "$(pget "$viewer" "$poster?w=342" /dev/null)" 200 "$which preview poster served"
done
width="$(jq -r '.streams[0].width' "$RUN/preview-motion.probe.json")"
assert_ge "$width" 1920 "the 1080p source's preview width"
pq_transfer="$(jq -r '.streams[0].color_transfer // "unknown"' "$RUN/preview-pq.probe.json")"
assert_eq "$pq_transfer" bt709 "the HDR source's preview is tone-mapped to BT.709"
# At least one sample is required (zero samples must not turn this check into a note).
assert_ge "$(wc -l <"$NICES" | tr -d ' ')" 1 "nice samples of extras ffmpeg processes"
assert_eq "$(awk -F: '$2 != 19' "$NICES" | wc -l | tr -d ' ')" 0 "every extras ffmpeg ran at nice 19 ($(wc -l <"$NICES" | tr -d ' ') samples)"

# ---- 6. a restricted profile gets none of these keys -----------------------------------------------------------------
keys="$RUN/adult-keys.txt"
{
    jq -r '.sheets[]' "$RUN/colour-trickplay.json" "$RUN/broadcast-trickplay.json"
    jq -r '.. | objects | (.previewUrl?, .previewPoster?) | strings' "$RUN/home.json"
    jq -r '.. | objects | .trickplay? | objects | .sheets[]?' "$RUN/home.json"
    echo "$frame"
} | sed -E 's#.*/##; s#\.(jpg|mp4)$##' | grep -E '^[A-Za-z0-9_-]{16,}$' | sort -u >"$keys"
assert_ge "$(wc -l <"$keys" | tr -d ' ')" 6 "keys collected from the adult's responses"
kid_dump="$RUN/kid-responses.json"
{
    papi "$kid" GET '/api/media/v1/home?tz=UTC'
    papi "$kid" GET '/api/media/v1/items?type=movie,show'
    papi "$kid" GET '/api/media/v1/search?q=E2E&types=movie,show,episode'
} >"$kid_dump"
assert_eq "$(grep -cFf "$keys" "$kid_dump" || true)" 0 "none of the adult's thumbnail, preview, poster or frame keys in the kid's responses"
check "the kid's Home has no extras members for titles it cannot see" \
    jq -s -e --argjson a "$colour_id" --argjson b "$motion_id" --argjson c "$pq_id" --argjson d "$broadcast_id" \
    '[.[0] | .. | objects | select(.id? == $a or .id? == $b or .id? == $c or .id? == $d)] | length == 0' "$kid_dump"
assert_eq "$(pget "$kid" "/api/media/v1/items/$colour_id" /dev/null)" 404 "the hidden title is not found for the kid"

# ---- 7. admin: jobs and history ---------------------------------------------------------------------------------------
jobs="$(aapi GET /api/media-server/jobs)"
echo "$jobs" >"$RUN/jobs.json"
assert_ge "$(jq .completed <<<"$jobs")" 5 "jobs made since start (two thumbnail sets, two previews, one resume frame)"
check "disk per kind counts the thumbnails and previews" jq -e '[.disk[] | select(.kind == "trickplay" or .kind == "preview") | .bytes > 0] | all' <<<"$jobs"
check "deferrals are reported" jq -e 'has("deferred")' <<<"$jobs"
check "preview and thumbnail caps are the defaults" jq -e '(.disk[] | select(.kind == "preview") | .capBytes) == 10737418240 and (.disk[] | select(.kind == "trickplay") | .capBytes) == 21474836480' <<<"$jobs"
history="$(aapi GET /api/media-server/history)"
echo "$history" >"$RUN/history.json"
# History positions are stored positions (from the container start): session time 33.4 of a file starting at 3 s is 30.4.
check "history lists both sessions with the profile, device and each session's method" \
    jq -e --arg a "$(jq -r .method "$RUN/colour-session.json")" --arg b "$(jq -r .method "$RUN/broadcast-session.json")" \
    '([.items[] | select(.profileName == "E2E Viewer" and .deviceName == "E2E viewer device")] | length == 2)
     and ([.items[] | select(.title == "E2E Colour") | .method] == [$a]) and ([.items[] | select(.title == "E2E Broadcast") | .method] == [$b])
     and ([.items[] | select(.title == "E2E Colour") | .endPositionSeconds] == [30.4])' <<<"$history"
paused="$(aapi POST /api/media-server/jobs/pause '{}')"
assert_eq "$(jq -r '.paused and .pausedSetting' <<<"$paused")" true "pause saves the lasting switch"
assert_eq "$(aapi GET /api/media-server/settings | jq -r .settings.mediaJobsPaused)" true "the setting reads paused"
assert_eq "$(aapi POST /api/media-server/jobs/resume '{}' | jq -r .paused)" false "resume"

# ---- 8. module off while an encode runs and more waits: no extras work and no file afterwards -----------------------
# Sign-in off again first, so the pages answer this loopback client directly (with sign-in on they redirect to the login).
off="$(aapi POST /api/auth/config "$(A="$ADMIN_PASSWORD" jq -nc '{enabled:false,username:"e2e-admin",currentPassword:env.A}')")"
assert_eq "$(jq -r .success <<<"$off")" true "control-panel sign-in off again (needs the current password)"
assert_eq "$(acode /api/media-server/history "$RUN/history-off.json")" 400 "history while sign-in is off"
assert_eq "$(jq -r .error "$RUN/history-off.json")" admin_auth_required "history needs control-panel sign-in"
# Two late arrivals: Home queues their previews; the module goes off while one encodes and the other waits.
mv "$LATE"/* "$LIB/Movies/"
aapi POST "/api/media-server/libraries/$extras_lib/scan" '{}' >/dev/null
late_scanned() { jq -e '[.items[] | select(.title == "E2E Late One" or .title == "E2E Late Two")] | length == 2' \
    <<<"$(papi "$viewer" GET '/api/media/v1/items?type=movie&sort=title')" >/dev/null; }
poll_until "the late arrivals are in the library" 240 1 late_scanned
wait_scans "$extras_lib"
papi "$viewer" GET '/api/media/v1/home?tz=UTC' >/dev/null
late_encoding() {
    sample_nice
    aapi GET /api/media-server/jobs >"$RUN/jobs-late.json"
    jq -e '([.active[] | select(.kind == "preview" and .progress >= 2)] | length > 0) and (.queuedTotal >= 1)' "$RUN/jobs-late.json" >/dev/null
}
poll_fast "a late arrival's preview encodes while another waits" 240 late_encoding
echo "[ok] off with work in flight: $(jq -c '{active: [.active[] | {kind, priority, progress}], queuedTotal}' "$RUN/jobs-late.json")"
assert_eq "$(awk -F: '$2 != 19' "$NICES" | wc -l | tr -d ' ')" 0 "every extras ffmpeg sampled in any phase ran at nice 19 ($(wc -l <"$NICES" | tr -d ' ') samples)"
count_files() { find "$META/trickplay" "$META/previews" -type f 2>/dev/null | wc -l | tr -d ' '; }
aapi PUT /api/media-server/settings "$(aapi GET /api/media-server/settings | jq -c '.settings | .enabled = false')" >/dev/null
waited=0
until [[ "$(ffmpeg_below "$PID")" == 0 ]]; do sleep 1; waited=$((waited + 1)); (( waited < 15 )) || fail "ffmpeg still running below the instance"; done
echo "[assert] no ffmpeg left below the instance"
before="$(count_files)"; sleep 5
assert_eq "$(count_files)" "$before" "no thumbnail or preview file written after the module went off"
assert_eq "$(pget "$viewer" /api/media/v1/home /dev/null)" 404 "the player API is gone once the module is off"
assert_eq "$(acode /media-server/jobs)" 404 "the Background jobs page is gone once the module is off"
grep -E 'Media jobs.*(failed|error)' "$WORK/app.log" | head -5 || true

# ---- cleanup of a passing run: media, thumbnails, previews, transcode cache (logs and JSON stay) ---------------------
rm -rf "$LIB" "$META/trickplay" "$META/previews" "$WORK/transcode-cache" "$RUN"/*.mp4 "$RUN"/*.jpg
find "$WORK" -maxdepth 2 -type d -name '*cache*' -prune -exec rm -rf {} + 2>/dev/null || true
echo
echo "=== PASS — module off (no files), trickplay (player rules, two sheets, tiles = frame at session time on the MKV's source-PTS and the TS's zero-based timeline), one-fetch manifest during an encode (preempted), resume frame, previews (≤ 12 MiB, video only, ≥ 1920, SDR, nice 19 sampled), restricted profile sees no keys, admin pages, history behind sign-in, module off mid-encode ==="

#!/usr/bin/env bash
# Scenario 05 — the optional media server end to end, over the player API v1 (/api/media/v1) and the admin API
# (/api/media-server/*), on a real published app with real ffprobe/ffmpeg:
#
#   module off   → /api/media/v1 answers 404 server_disabled, no mediaserver.db or mediaserver.json is written,
#                  the transcoder answers as usual
#   enable       → libraries (video + music) scanned and probed, control-panel sign-in on, player accounts
#   accounts     → login (refresh + access token), /auth/token, a household PIN profile (pin_invalid, then the PIN)
#   browse       → /server, /libraries, /items, /items/{id}, /search, /home (+ ETag → 304); no library path leaks
#   playback     → Direct Play (Range on …/file), Direct Stream (master → video + AAC audio playlists → init +
#                  first segment decode cleanly), a 480p transcode (init + first segment decode), progress, DELETE
#   state        → the saved position and My List follow the account to a second device; the restricted profile
#                  sees nothing unrated (404 on the item and on a session)
#   music        → /items/{id}/stream with Range returns the original FLAC bytes
#   cleanup      → no ffmpeg left below the instance; disabling the module brings server_disabled back
#   restart      → SNACKS_MEDIA_Enabled=true from the environment (the Docker path): pinned on, libraries and
#                  progress survive the restart
#
# All media is generated (lavfi test patterns and tones); accounts, passwords and the API key are synthetic and
# never printed. Secrets never reach a command line: tokens and the API key travel to curl on stdin (-K -), request
# bodies (passwords, refresh tokens) in 0600 files inside the run folder, and jq reads secrets from its environment.
# Loopback only.
set -euo pipefail
source "$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/lib.sh"

PORT="${PORT:-6931}"
require_free_ports "$PORT"
BASE="http://127.0.0.1:$PORT"
FF="${FFMPEG_PATH:-ffmpeg}"
FP="${FFPROBE_PATH:-ffprobe}"
require jq curl "$FF" "$FP" dotnet

# A clean environment for the instance: none of the caller's SNACKS_* settings (a real install's pins) leak in. The
# harness's own switches (SNACKS_E2E_*, e.g. SNACKS_E2E_REBUILD=1) are kept: lib.sh reads them, the app never does.
while read -r name; do unset "$name"; done < <(compgen -e | grep '^SNACKS_' | grep -v '^SNACKS_E2E_' || true)
export E2E_BIND_HOST=127.0.0.1
random_hex() { od -An -tx1 -N"$1" /dev/urandom | tr -d ' \n'; }
SNACKS_API_KEY="e2e-$(random_hex 20)"
export SNACKS_API_KEY
PASSWORD="e2e-synthetic-password-$(random_hex 4)"
ADMIN_PASSWORD="e2e-admin-password-$(random_hex 4)"

RUN="$(new_run_dir 05-streaming)"
LIB="$RUN/library"
WORK="$RUN/work"
echo "=== Scenario 05: media server over the player API v1 ==="
echo "    run dir: $RUN"

# ---- helpers ---------------------------------------------------------------------------------------------------------
# body_file BODY — writes BODY to a new 0600 file in the run folder and prints its path: curl sends it from there, never
# from its command line (where `ps` shows it to every local user); the caller deletes it.
body_file() { local file; file="$(mktemp "$RUN/.body.XXXXXX")"; printf '%s' "$1" >"$file"; echo "$file"; }
# aapi METHOD PATH [BODY] — admin API with the instance's API key (fails the scenario on an HTTP error).
aapi() {
    local body="${3:-}" file="" args=(-fsS -X "$1" "$BASE$2") status=0
    if [[ -n "$body" ]]; then file="$(body_file "$body")"; args+=(-H 'Content-Type: application/json' --data-binary "@$file"); fi
    printf 'header = "X-Api-Key: %s"\n' "$SNACKS_API_KEY" | curl -K - "${args[@]}" || status=$?
    [[ -z "$file" ]] || rm -f "$file"
    return "$status"
}
# papi TOKEN METHOD PATH [BODY] — player API with a bearer token ("" = none); fails on an HTTP error.
papi() {
    local token="$1" body="${4:-}" file="" args=(-fsS -X "$2" "$BASE$3") status=0
    if [[ -n "$body" ]]; then file="$(body_file "$body")"; args+=(-H 'Content-Type: application/json' --data-binary "@$file"); fi
    if [[ -n "$token" ]]; then printf 'header = "Authorization: Bearer %s"\n' "$token" | curl -K - "${args[@]}" || status=$?
    else curl "${args[@]}" || status=$?; fi
    [[ -z "$file" ]] || rm -f "$file"
    return "$status"
}
# pcode TOKEN METHOD PATH [BODY] [OUT] — HTTP status only (body to OUT or /dev/null); never fails.
pcode() {
    local token="$1" body="${4:-}" file="" args=(-s -o "${5:-/dev/null}" -w '%{http_code}' -X "$2" "$BASE$3")
    if [[ -n "$body" ]]; then file="$(body_file "$body")"; args+=(-H 'Content-Type: application/json' --data-binary "@$file"); fi
    if [[ -n "$token" ]]; then printf 'header = "Authorization: Bearer %s"\n' "$token" | curl -K - "${args[@]}" || true
    else curl "${args[@]}" || true; fi
    [[ -z "$file" ]] || rm -f "$file"
}
# check DESCRIPTION COMMAND… — the command must succeed (an [assert] line), else the scenario fails.
check() { local what="$1"; shift; "$@" || { echo "ASSERT FAILED: $what"; exit 1; }; echo "[assert] $what"; }
# Secrets reach jq through its environment (P, A, R), never its arguments.
login_body() { P="$PASSWORD" jq -nc --arg u "$1" --arg d "$2" '{username:$u,password:env.P,deviceName:$d,platform:"linux"}'; }
refresh_body() { R="$1" jq -nc "${@:2}" '{refreshToken:env.R} + ($ARGS.named | if has("profileId") then .profileId |= tonumber else . end)'; }
# fetch TOKEN PATH OUT — a binary GET (segments, files).
# A cold segment may answer 503 capacity with Retry-After while it is encoded; curl retries those.
fetch() { printf 'header = "Authorization: Bearer %s"\n' "$1" | curl -K - -fsS --retry 5 --retry-delay 2 -o "$3" "$BASE$2"; }
# resolve BASE_PATH RELATIVE — a playlist URI relative to the playlist's own path.
resolve() { echo "${1%/*}/$2"; }
# ffmpeg_below PID — ffmpeg/ffprobe processes among PID's descendants.
ffmpeg_below() {
    ps -axo pid=,ppid=,comm= | awk -v root="$1" '
        { pid[NR]=$1; ppid[NR]=$2; comm[NR]=$3 }
        END { keep[root]=1; changed=1
              while (changed) { changed=0; for (i in pid) if (!(pid[i] in keep) && (ppid[i] in keep)) { keep[pid[i]]=1; changed=1 } }
              n=0; for (i in pid) if (pid[i] != root && (pid[i] in keep) && comm[i] ~ /ff(mpeg|probe)$/) n++; print n }'
}
assert_no_ffmpeg() {
    local waited=0
    until [[ "$(ffmpeg_below "$1")" == 0 ]]; do
        sleep 1; waited=$((waited + 1))
        (( waited < 15 )) || { echo "ASSERT FAILED: ffmpeg still running below the instance after ${waited}s"; exit 1; }
    done
    echo "[assert] no ffmpeg left below the instance"
}
# decode_pair INIT SEGMENT WHAT — init + first media segment must decode with no error output.
decode_pair() {
    cat "$1" "$2" >"$1.joined.mp4"
    "$FF" -hide_banner -v error -i "$1.joined.mp4" -f null - 2>"$1.decode.log"
    assert_eq "$(wc -c <"$1.decode.log" | tr -d ' ')" 0 "$3 decodes without errors"
}
# first_segment TOKEN MEDIA_PLAYLIST_PATH PREFIX — downloads the playlist's map (init) and its first segment.
first_segment() {
    local token="$1" playlist="$2" prefix="$3" body init seg
    body="$(papi "$token" GET "$playlist")"
    [[ "$body" == *'#EXT-X-ENDLIST'* ]] || { echo "ASSERT FAILED: $playlist is not a complete VOD playlist"; exit 1; }
    init="$(awk -F'URI="' '/^#EXT-X-MAP:/ { sub(/".*/, "", $2); print $2; exit }' <<<"$body")"
    seg="$(awk '!/^#/ && NF { print; exit }' <<<"$body")"
    fetch "$token" "$(resolve "$playlist" "$init")" "$prefix.init.mp4"
    fetch "$token" "$(resolve "$playlist" "$seg")" "$prefix.seg.m4s"
}
wait_scans() {
    local ids=("$@") id done
    for id in "${ids[@]}"; do
        done_scan() { aapi GET "/api/media-server/libraries/$id/status" | jq -e '.scan.state == "idle" and .scan.probePending == 0 and .scan.completedAt != null' >/dev/null; }
        poll_until "library $id scanned and probed" 180 1 done_scan
    done
}
PROFILE='{"directPlay":{"containers":["mp4","mov"],"videoCodecs":["h264"],"audioCodecs":["aac","mp3","flac"]},
          "mse":{"videoCodecs":[{"codec":"h264","maxLevel":52}],"audioCodecs":["aac","mp3","flac"]},
          "hdr":[],"maxWidth":1920,"maxHeight":1080,"maxAudioChannels":2,"audioTrackSwitching":true}'
session_body() { jq -nc --argjson item "$1" --arg quality "$2" --argjson profile "$PROFILE" --argjson start "${3:-0}" \
    '{itemId:$item, quality:$quality, startPositionSeconds:$start, profile:$profile}'; }

# ---- media (synthetic, backdated so the scanner's "recently modified" rule does not defer it) -----------------------
mk() { local out="$1"; shift; mkdir -p "$(dirname "$out")"; "$FF" -hide_banner -loglevel error -nostdin -y "$@" "$out"; }
mk "$LIB/Movies/E2E Direct (2024)/E2E Direct (2024).mp4" -f lavfi -i "testsrc2=s=640x360:r=24:d=30" -f lavfi -i "sine=f=440:r=48000:d=30" \
    -c:v libx264 -preset veryfast -g 48 -pix_fmt yuv420p -c:a aac -b:a 96k -movflags +faststart
mk "$LIB/Movies/E2E Surround (2024)/E2E Surround (2024).mkv" -f lavfi -i "testsrc2=s=1280x720:r=24:d=30" -f lavfi -i "sine=f=520:r=48000:d=30" \
    -c:v libx264 -preset veryfast -g 48 -pix_fmt yuv420p -c:a ac3 -b:a 192k -ac 2 -metadata:s:a:0 language=eng
for e in 1 2; do
    mk "$LIB/TV/E2E Show/Season 01/E2E Show - S01E0$e.mkv" -f lavfi -i "testsrc2=s=640x360:r=24:d=10" -f lavfi -i "sine=f=6${e}0:r=48000:d=10" \
        -c:v libx264 -preset veryfast -g 48 -pix_fmt yuv420p -c:a aac -b:a 96k
done
mk "$LIB/Music/E2E Artist/E2E Album (2024)/01 - E2E Track.flac" -f lavfi -i "sine=f=330:r=48000:d=10" -c:a flac \
    -metadata title="E2E Track" -metadata artist="E2E Artist" -metadata album_artist="E2E Artist" \
    -metadata album="E2E Album" -metadata track=1 -metadata date=2024 -metadata genre=Test
find "$LIB" -type f -exec touch -t 202401010000 {} +
echo "[media] $(find "$LIB" -type f | wc -l | tr -d ' ') synthetic files"

build_app
PID="$(start_instance media "$PORT" "$WORK")"

# ---- 1. module off: the transcoder is untouched -------------------------------------------------------------------
code="$(pcode "" GET /api/media/v1/server "" "$RUN/off.json")"
assert_eq "$code" 404 "player API while the module is off"
assert_eq "$(jq -r .error "$RUN/off.json")" server_disabled "error code while off"
assert_eq "$(aapi GET /api/media-server/status | jq -r .state)" off "media server state"
[[ ! -e "$WORK/config/mediaserver.db" && ! -e "$WORK/config/mediaserver.json" ]] \
    || { echo "ASSERT FAILED: the module wrote files while off"; exit 1; }
echo "[assert] no mediaserver.db / mediaserver.json while off"
transcoder_answers() { stats "$PORT" | jq -e 'has("pending")' >/dev/null; }
check "transcoder queue stats answer while the module is off" transcoder_answers

# ---- 2. enable at runtime, libraries, control-panel sign-in, players ---------------------------------------------
settings="$(aapi GET /api/media-server/settings | jq -c '.settings | .enabled = true')"
aapi PUT /api/media-server/settings "$settings" >/dev/null
module_on() { aapi GET /api/media-server/status | jq -e '.state == "on"' >/dev/null; }
poll_until "media server on" 60 1 module_on
check "mediaserver.db created on enable" test -f "$WORK/config/mediaserver.db"

video_lib="$(aapi POST /api/media-server/libraries "$(jq -nc --arg m "$LIB/Movies" --arg t "$LIB/TV" '{name:"E2E Video",kind:"video",folders:[$m,$t]}')" | jq -er .library.id)"
music_lib="$(aapi POST /api/media-server/libraries "$(jq -nc --arg m "$LIB/Music" '{name:"E2E Music",kind:"music",folders:[$m]}')" | jq -er .library.id)"
wait_scans "$video_lib" "$music_lib"

saved="$(aapi POST /api/auth/config "$(A="$ADMIN_PASSWORD" jq -nc '{enabled:true,username:"e2e-admin",password:env.A}')")"
assert_eq "$(jq -r .success <<<"$saved")" true "control-panel sign-in enabled (parental controls need it)"
aapi POST /api/media-server/players "$(P="$PASSWORD" jq -nc '{username:"e2e-viewer",displayName:"E2E Viewer",password:env.P,isHouseholdProfile:true}')" >/dev/null
kid_id="$(aapi POST /api/media-server/players "$(P="$PASSWORD" jq -nc '{username:"e2e-kid",displayName:"E2E Kid",password:env.P,isHouseholdProfile:true,pin:"2468",maxMovieRank:"PG",maxTvRank:"TV-PG",allowUnrated:false}')" | jq -er .player.id)"
echo "[ok] players e2e-viewer (household) and e2e-kid (household, PIN, PG / TV-PG, unrated hidden)"

# ---- 3. accounts and tokens ------------------------------------------------------------------------------------------
server="$(papi "" GET /api/media/v1/server)"
assert_eq "$(jq -r .apiVersion <<<"$server")" 1 "player API version"
assert_eq "$(jq -r .mediaServer.accountsConfigured <<<"$server")" true "accounts configured"
login="$(papi "" POST /api/media/v1/auth/login "$(login_body e2e-viewer "E2E device one")")"
refresh="$(jq -er .refreshToken <<<"$login")"; viewer="$(jq -er .accessToken <<<"$login")"
assert_eq "$(jq -r .householdScoped <<<"$login")" true "household device"
assert_eq "$(papi "$refresh" GET /api/media/v1/profiles | jq '[.items[].username] | sort | join(",")' -r)" "e2e-kid,e2e-viewer" "household profiles listed"
viewer="$(papi "" POST /api/media/v1/auth/token "$(refresh_body "$refresh")" | jq -er .accessToken)"
assert_eq "$(papi "$viewer" GET /api/media/v1/me | jq -r .username)" e2e-viewer "a refreshed access token works"
# The kid's profile on a second household device ("who's watching?"): a PIN guards the switch.
tv_login="$(papi "" POST /api/media/v1/auth/login "$(login_body e2e-viewer "E2E living room")")"
tv_refresh="$(jq -er .refreshToken <<<"$tv_login")"; tv_viewer="$(jq -er .accessToken <<<"$tv_login")"
code="$(pcode "" POST /api/media/v1/auth/token "$(refresh_body "$tv_refresh" --arg profileId "$kid_id")" "$RUN/pin.json")"
assert_eq "$code:$(jq -r .error "$RUN/pin.json")" "403:pin_required" "switching to the PIN profile asks for the PIN"
code="$(pcode "" POST /api/media/v1/auth/token "$(refresh_body "$tv_refresh" --arg profileId "$kid_id" --arg pin 0000)" "$RUN/pin.json")"
assert_eq "$code:$(jq -r .error "$RUN/pin.json")" "403:pin_invalid" "a wrong PIN is refused"
kid="$(papi "" POST /api/media/v1/auth/token "$(refresh_body "$tv_refresh" --arg profileId "$kid_id" --arg pin 2468)" | jq -er .accessToken)"
assert_eq "$(papi "$kid" GET /api/media/v1/me | jq -r .username)" e2e-kid "the PIN switches that device to the kid's profile"
assert_eq "$(pcode "$tv_viewer" GET /api/media/v1/me)" 401 "the profile it switched from is signed out of that device"
code="$(pcode "$viewer" GET /api/media-server/players)"
assert_eq "$code" 403 "a player token cannot reach the admin API"

# ---- 4. browse -------------------------------------------------------------------------------------------------------
libraries="$(papi "$viewer" GET /api/media/v1/libraries)"
assert_eq "$(jq '.items | length' <<<"$libraries")" 2 "libraries visible to the viewer"
movies="$(papi "$viewer" GET '/api/media/v1/items?type=movie&sort=title')"
assert_eq "$(jq .total <<<"$movies")" 2 "movies"
direct_id="$(jq -er '.items[] | select(.title == "E2E Direct") | .id' <<<"$movies")"
surround_id="$(jq -er '.items[] | select(.title == "E2E Surround") | .id' <<<"$movies")"
show_id="$(papi "$viewer" GET '/api/media/v1/items?type=show' | jq -er '.items[0].id')"
detail="$(papi "$viewer" GET "/api/media/v1/items/$surround_id")"
assert_eq "$(jq -r '.versions[0].audio[0].codec' <<<"$detail")" ac3 "probed audio codec on the version"
[[ "$detail$movies$libraries" != *"$LIB"* ]] || { echo "ASSERT FAILED: the player API discloses a library path"; exit 1; }
echo "[assert] no library path in player responses"
assert_eq "$(papi "$viewer" GET '/api/media/v1/search?q=surround&types=movie' | jq -r '.groups[0].items[0].id')" "$surround_id" "search"
season_id="$(papi "$viewer" GET "/api/media/v1/items/$show_id" | jq -er '.seasons[0].id')"
assert_eq "$(papi "$viewer" GET "/api/media/v1/items/$season_id" | jq '.episodes | length')" 2 "episodes in season 1"
home_headers="$RUN/home.headers"
printf 'header = "Authorization: Bearer %s"\n' "$viewer" | curl -K - -fsS -D "$home_headers" -o "$RUN/home.json" "$BASE/api/media/v1/home"
check "/home has the recently added movies row" jq -e '.rows | map(.id) | index("recent-movies") != null' "$RUN/home.json"
etag="$(grep -i '^etag:' "$home_headers" | tr -d '\r' | cut -d' ' -f2-)"
code="$(printf 'header = "Authorization: Bearer %s"\n' "$viewer" | curl -K - -H "If-None-Match: $etag" -s -o /dev/null -w '%{http_code}' "$BASE/api/media/v1/home")"
assert_eq "$code" 304 "/home revalidates with its ETag"

# ---- 5. playback -----------------------------------------------------------------------------------------------------
# Direct Play: the original MP4 over Range.
direct="$(papi "$viewer" POST /api/media/v1/playback/sessions "$(session_body "$direct_id" auto)")"
assert_eq "$(jq -r .method <<<"$direct")" directPlay "MP4 H.264/AAC plays directly"
direct_sid="$(jq -er .sessionId <<<"$direct")"
code="$(printf 'header = "Authorization: Bearer %s"\nheader = "Range: bytes=0-1023"\n' "$viewer" | curl -K - -s -o "$RUN/direct.bin" -w '%{http_code}' "$BASE$(jq -er .playbackUrl <<<"$direct")")"
assert_eq "$code" 206 "Direct Play answers a Range request"
assert_eq "$(head -c 8 "$RUN/direct.bin" | tail -c 4)" ftyp "the original MP4 bytes"
papi "$viewer" POST "/api/media/v1/playback/sessions/$direct_sid/progress" '{"positionSeconds":12.5,"state":"paused"}' | jq -e .expiresAt >/dev/null
papi "$viewer" DELETE "/api/media/v1/playback/sessions/$direct_sid?positionSeconds=12.5" >/dev/null
echo "[ok] progress reported, session ended at 12.5 s"

# Direct Stream: AC-3 audio is not in the profile → video copied into HLS, audio as AAC.
stream="$(papi "$viewer" POST /api/media/v1/playback/sessions "$(session_body "$surround_id" auto)")"
assert_eq "$(jq -r .method <<<"$stream")" directStream "MKV H.264 + AC-3 streams over HLS"
stream_sid="$(jq -er .sessionId <<<"$stream")"
master_path="$(jq -er .playbackUrl <<<"$stream")"
master="$(papi "$viewer" GET "$master_path")"
[[ "$master" == *'#EXT-X-STREAM-INF'* && "$master" == *'TYPE=AUDIO'* ]] || { echo "ASSERT FAILED: master playlist lacks variants or audio"; exit 1; }
video_playlist="$(resolve "$master_path" "$(awk '/^video\// { print; exit }' <<<"$master")")"
audio_playlist="$(resolve "$master_path" "$(awk -F'URI="' '/TYPE=AUDIO/ && NF > 1 { sub(/".*/, "", $2); print $2; exit }' <<<"$master")")"
first_segment "$viewer" "$video_playlist" "$RUN/ds-video"
decode_pair "$RUN/ds-video.init.mp4" "$RUN/ds-video.seg.m4s" "Direct Stream video (init + segment 0)"
assert_eq "$("$FP" -v error -select_streams v:0 -show_entries stream=codec_name -of csv=p=0 "$RUN/ds-video.init.mp4.joined.mp4")" h264 "copied video codec"
first_segment "$viewer" "$audio_playlist" "$RUN/ds-audio"
decode_pair "$RUN/ds-audio.init.mp4" "$RUN/ds-audio.seg.m4s" "AAC audio rendition (init + segment 0)"
papi "$viewer" DELETE "/api/media/v1/playback/sessions/$stream_sid" >/dev/null

# Transcode: a lower quality than the 720p source.
tx="$(papi "$viewer" POST /api/media/v1/playback/sessions "$(session_body "$surround_id" 480 4)")"
assert_eq "$(jq -r .method <<<"$tx")" transcode "quality 480 transcodes"
tx_sid="$(jq -er .sessionId <<<"$tx")"
tx_master_path="$(jq -er .playbackUrl <<<"$tx")"
tx_master="$(papi "$viewer" GET "$tx_master_path")"
first_segment "$viewer" "$(resolve "$tx_master_path" "$(awk '/^video\// { print; exit }' <<<"$tx_master")")" "$RUN/tx-video"
decode_pair "$RUN/tx-video.init.mp4" "$RUN/tx-video.seg.m4s" "transcoded video (init + first segment)"
assert_eq "$("$FP" -v error -select_streams v:0 -show_entries stream=height -of csv=p=0 "$RUN/tx-video.init.mp4.joined.mp4")" 480 "transcoded height"
papi "$viewer" POST "/api/media/v1/playback/sessions/$tx_sid/progress" '{"positionSeconds":6,"state":"playing","variantId":"480"}' | jq -e .expiresAt >/dev/null
papi "$viewer" DELETE "/api/media/v1/playback/sessions/$tx_sid" >/dev/null
assert_no_ffmpeg "$PID"

# ---- 6. state follows the account; restrictions hold ------------------------------------------------------------------
papi "$viewer" PUT "/api/media/v1/items/$surround_id/state" '{"inMyList":true}' | jq -e '.changed[0].userState.inMyList == true' >/dev/null
second="$(papi "" POST /api/media/v1/auth/login "$(login_body e2e-viewer "E2E device two")" | jq -er .accessToken)"
assert_eq "$(papi "$second" GET "/api/media/v1/items/$direct_id" | jq -r .userState.positionSeconds)" 12.5 "a second device resumes from the server's position"
assert_eq "$(papi "$second" GET '/api/media/v1/items?inMyList=true&type=movie,show' | jq -r '.items[0].id')" "$surround_id" "My List follows the account"
assert_eq "$(papi "$kid" GET '/api/media/v1/items?type=movie' | jq .total)" 0 "the restricted profile sees no unrated movie"
assert_eq "$(pcode "$kid" GET "/api/media/v1/items/$direct_id")" 404 "an unrated title is not found for the restricted profile"
assert_eq "$(pcode "$kid" POST /api/media/v1/playback/sessions "$(session_body "$direct_id" auto)")" 404 "nor can it be played"
# Every e2e video title is unrated (music is never rated): the kid's Home and search hold none of them, anywhere (cards,
# refs, next episodes, play targets).
kid_home="$(papi "$kid" GET '/api/media/v1/home?tz=UTC')"
assert_eq "$(jq '[.featured[], .rows[].items[] | select(.type != "album" and .type != "artist" and .type != "track")] | length' <<<"$kid_home")" 0 "the restricted profile's Home shows no unrated video title"
assert_eq "$(jq --argjson a "$direct_id" --argjson b "$surround_id" --argjson c "$show_id" '[.. | objects | (.id?, .itemId?, .anchorItemId?) | select(. == $a or . == $b or . == $c)] | length' <<<"$kid_home")" 0 "no restricted id anywhere in the kid's Home"
kid_search="$(papi "$kid" GET '/api/media/v1/search?q=E2E&types=movie,show,episode')"
assert_eq "$(jq '[.groups[].items[]] | length' <<<"$kid_search")" 0 "nor in the kid's search"
assert_eq "$(papi "$viewer" GET '/api/media/v1/search?q=E2E&types=movie,show,episode' | jq '[.groups[].items[]] | length > 0')" true "(the viewer finds them)"

# ---- 7. music --------------------------------------------------------------------------------------------------------
track_id="$(papi "$viewer" GET '/api/media/v1/items?type=track' | jq -er '.items[0].id')"
code="$(printf 'header = "Authorization: Bearer %s"\nheader = "Range: bytes=0-63"\n' "$viewer" | curl -K - -s -o "$RUN/track.bin" -w '%{http_code}' "$BASE/api/media/v1/items/$track_id/stream?codecs=aac,mp3,opus,flac")"
assert_eq "$code" 206 "music streams with Range"
assert_eq "$(head -c 4 "$RUN/track.bin")" fLaC "the original FLAC bytes"

# ---- 8. disable at runtime -----------------------------------------------------------------------------------------
aapi PUT /api/media-server/settings "$(aapi GET /api/media-server/settings | jq -c '.settings | .enabled = false')" >/dev/null
assert_eq "$(pcode "$viewer" GET /api/media/v1/home)" 404 "the player API is gone once the module is off again"
assert_no_ffmpeg "$PID"

# ---- 9. restart with SNACKS_MEDIA_Enabled=true (how Docker/Unraid pin it) ---------------------------------------------
kill "$PID"
for _ in $(seq 1 60); do kill -0 "$PID" 2>/dev/null || break; sleep 0.5; done
if kill -0 "$PID" 2>/dev/null; then echo "[warn] the instance did not stop within 30 s; killing it"; kill -9 "$PID" 2>/dev/null || true; sleep 1; fi
export SNACKS_MEDIA_Enabled=true
PID="$(start_instance media "$PORT" "$WORK")"
poll_until "media server on from the environment" 60 1 module_on
pinned() { aapi GET /api/media-server/settings | jq -e '.envLocked | index("enabled") != null' >/dev/null; }
check "enabled is pinned by SNACKS_MEDIA_Enabled" pinned
third="$(papi "" POST /api/media/v1/auth/login "$(login_body e2e-viewer "E2E device three")" | jq -er .accessToken)"
assert_eq "$(papi "$third" GET "/api/media/v1/items/$direct_id" | jq -r .userState.positionSeconds)" 12.5 "progress survives a restart"
assert_eq "$(papi "$third" GET '/api/media/v1/libraries' | jq '.items | length')" 2 "libraries survive a restart"

echo
echo "=== PASS — module off/on, accounts, PIN, browse, Direct Play / Direct Stream / transcode, state, music, restart ==="

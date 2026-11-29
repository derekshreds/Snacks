#!/usr/bin/env bash
# Scenario 06 — cluster playback: the media server's transcode chunks made by Snacks cluster nodes, on one machine.
#
# A master (media server on, PlaybackLocalEncodingEnabled=false, so every playback transcode chunk is a node's) and two
# nodes that accept playback chunks — one with the default encoder choice (VideoToolbox on a Mac; libx264 elsewhere) and
# one software-only (playbackEncoder: software) — on a manual node list (no UDP discovery). It runs twice, on fresh
# instances: shared storage off (nodes read the source over HTTP with media-source tokens) and on (nodes read the file
# themselves), and a third time with shared storage off where the node is frozen (kill -STOP: a black hole — a powered-off
# or unplugged machine, a hung process — that answers nothing and resets nothing). Each run plays one synthetic 1080p MPEG-2
# movie (always transcoded) through hls.js from the start to the end, switches down one quality, and kills (or freezes) one
# node while it runs a chunk. It asserts:
#   • the transcoder's cluster status carries no playback member while the media server is off
#   • both nodes advertise ready playback chunks; the session's open rungs name both (transcode.nodes: two opaque labels,
#     no host name; the admin view names both hosts)
#   • the whole movie plays: no stall, no fatal hls.js error, no 410, every progress report answered; the session is never
#     ended by the node loss
#   • both nodes produced segments of the session (the admin node mix), and one rung the player decoded mixed two producers'
#     inits (per-segment init); the master ran no video encoder
#   • after the session: no playback slot booked, no media-source token live, no reservation, no ffmpeg below the master or
#     the surviving node, no chunk left on the surviving node; the cluster secret and every token are absent from the logs;
#     no node created mediaserver.db
#
# The player is a headless Chromium running a read-only copy of SnacksPlayer's vendored hls.js (e2e/hls-player.mjs; set
# SNACKS_PLAYER_DIR, E2E_PLAYWRIGHT_CORE or E2E_CHROMIUM if they are elsewhere). As a gate the scenario needs it: a missing
# browser fails the run. E2E_PLAYER=fetch opts into the real-time HLS fetcher instead (no decode; it checks playlists,
# per-segment inits, decode-timeline contiguity and segment deadlines) for machines without Chromium.
#
# Secrets never reach a command line: the cluster secret, the player's password and tokens live in 0600 files in the run
# folder, curl reads them from stdin (-K -) or a body file, and jq from its environment. Instances bind 0.0.0.0 like
# scenario 02 (nodes register by address); every URL the scenario uses is loopback.
set -euo pipefail
source "$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/lib.sh"

MPORT="${MPORT:-6851}"; HWPORT="${HWPORT:-6852}"; SWPORT="${SWPORT:-6853}"
DURATION="${DURATION:-150}"
MODES="${MODES:-token shared freeze}"
FF="${FFMPEG_PATH:-ffmpeg}"
FP="${FFPROBE_PATH:-ffprobe}"
require jq curl node openssl "$FF" "$FP" dotnet

# A clean environment for the instances: none of the caller's SNACKS_* settings leak in (the harness's own SNACKS_E2E_*
# switches stay). FFMPEG_PATH/FFPROBE_PATH, when set, reach every instance.
while read -r name; do unset "$name"; done < <(compgen -e | grep '^SNACKS_' | grep -v '^SNACKS_E2E_' || true)
require_free_ports "$MPORT" "$HWPORT" "$SWPORT"

RUN="$(new_run_dir 06-cluster-playback)"
LIB="$RUN/library"
umask 077
echo "=== Scenario 06: cluster playback (modes: $MODES; ${DURATION}s movie) ==="
echo "    run dir: $RUN"

# ---- helpers ---------------------------------------------------------------------------------------------------------
random_hex() { od -An -tx1 -N"$1" /dev/urandom | tr -d ' \n'; }
body_file() { local file; file="$(mktemp "$RUN/.body.XXXXXX")"; printf '%s' "$1" >"$file"; echo "$file"; }
# capi PORT METHOD PATH [BODY] — admin/cluster API; a body travels in a 0600 file. Fails the scenario on an HTTP error.
capi() {
    local body="${4:-}" file="" args=(-fsS -X "$2" "http://127.0.0.1:$1$3") status=0
    if [[ -n "$body" ]]; then file="$(body_file "$body")"; args+=(-H 'Content-Type: application/json' --data-binary "@$file"); fi
    curl "${args[@]}" || status=$?
    [[ -z "$file" ]] || rm -f "$file"
    return "$status"
}
# papi TOKEN_FILE METHOD PATH [BODY] — player API with the bearer token from a 0600 file.
papi() {
    local body="${4:-}" file="" args=(-fsS -X "$2" "http://127.0.0.1:$MPORT$3") status=0
    if [[ -n "$body" ]]; then file="$(body_file "$body")"; args+=(-H 'Content-Type: application/json' --data-binary "@$file"); fi
    printf 'header = "Authorization: Bearer %s"\n' "$(cat "$1")" | curl -K - "${args[@]}" || status=$?
    [[ -z "$file" ]] || rm -f "$file"
    return "$status"
}
check() { local what="$1"; shift; "$@" >/dev/null || { echo "ASSERT FAILED: $what"; exit 1; }; echo "[assert] $what"; }
descendants() { ps -axo pid=,ppid= | awk -v root="$1" '{ p[$1]=$2 } END { keep[root]=1; changed=1
    while (changed) { changed=0; for (c in p) if (!(c in keep) && (p[c] in keep)) { keep[c]=1; changed=1 } }
    for (c in keep) if (c != root) print c }'; }
ffmpeg_below() { local n=0 pid; for pid in $(descendants "$1"); do ps -o comm= -p "$pid" 2>/dev/null | grep -Eq 'ff(mpeg|probe)$' && n=$((n + 1)); done; echo "$n"; }
cpu_seconds() { ps -o time= -p "$1" 2>/dev/null | awk -F: '{ if (NF == 3) print $1 * 3600 + $2 * 60 + $3; else print $1 * 60 + $2 }'; }
stop_instance() {
    local pid="$1"
    kill "$pid" 2>/dev/null || true
    for _ in $(seq 1 60); do kill -0 "$pid" 2>/dev/null || return 0; sleep 0.5; done
    kill -9 "$pid" 2>/dev/null || true
}

# ---- media: one synthetic 1080p MPEG-2 movie (not playable in a browser, so every session transcodes) ------------------
MOVIE="$LIB/Movies/E2E Cluster (2024)/E2E Cluster (2024).mkv"
mkdir -p "$(dirname "$MOVIE")"
"$FF" -hide_banner -loglevel error -nostdin -y -f lavfi -i "testsrc2=s=1920x1080:r=24:d=$DURATION" -f lavfi -i "sine=f=440:r=48000:d=$DURATION" \
    -c:v mpeg2video -q:v 7 -g 48 -bf 2 -pix_fmt yuv420p -c:a aac -b:a 128k -ac 2 "$MOVIE"
touch -t 202401010000 "$MOVIE"
echo "[media] $(du -h "$MOVIE" | cut -f1) synthetic movie"
HW_ENCODER=auto
"$FF" -hide_banner -encoders 2>/dev/null | grep -q h264_videotoolbox || echo "[media] no VideoToolbox here: the 'auto' node encodes with libx264 too"

build_app
HLS="$RUN/hls.min.js"
PLAYER_DIR="${SNACKS_PLAYER_DIR:-$REPO_ROOT/players/desktop}"
if [[ -f "$PLAYER_DIR/renderer/vendor/hls.min.js" ]]; then cp "$PLAYER_DIR/renderer/vendor/hls.min.js" "$HLS"; chmod 0444 "$HLS"; fi

PROFILE='{"directPlay":{"containers":["mp4"],"videoCodecs":["h264"],"audioCodecs":["aac"]},
          "mse":{"videoCodecs":[{"codec":"h264","maxLevel":52}],"audioCodecs":["aac"]},
          "hdr":[],"maxWidth":1920,"maxHeight":1080,"maxAudioChannels":2,"audioTrackSwitching":true}'

# A gate needs the real decoder: fail rather than fall back to the fetcher (E2E_PLAYER=fetch opts in explicitly).
export E2E_PLAYER="${E2E_PLAYER:-browser}"

# ---- one run -----------------------------------------------------------------------------------------------------------
# run_mode token|shared|freeze VICTIM(hw|sw) SIGNAL(KILL|STOP)
run_mode() {
    local mode="$1" victim="$2" signal="${3:-KILL}" dir="$RUN/$1"
    mkdir -p "$dir"
    local secret_file="$dir/secret" token_file="$dir/access-token"
    openssl rand -hex 24 | tr -d '\n' >"$secret_file"
    local shared=false; [[ "$mode" == shared ]] && shared=true
    echo; echo "=== $mode: shared storage $([[ $shared == true ]] && echo on || echo off); $([[ $signal == STOP ]] && echo freeze || echo kill) the $victim node mid-session ==="

    local HWPID SWPID MPID
    HWPID="$(start_instance node-hw "$HWPORT" "$dir/node-hw")"
    SWPID="$(start_instance node-sw "$SWPORT" "$dir/node-sw")"
    MPID="$(start_instance master "$MPORT" "$dir/master")"

    # Transcoder safety: with the media server off the cluster status has no playback member at all.
    check "no playbackSlots in the cluster status while the media server is off" \
        bash -c "curl -fsS http://127.0.0.1:$MPORT/api/cluster-admin/status | jq -e 'has(\"playbackSlots\") | not' >/dev/null"

    node_config() { # port name encoder
        local body
        body="$(S="$(cat "$secret_file")" jq -nc --arg name "$2" --arg master "http://127.0.0.1:$MPORT" --arg enc "$3" --argjson shared "$shared" --arg lib "$LIB" \
            '{enabled:true, role:"node", nodeName:$name, sharedSecret:env.S, autoDiscovery:false, masterUrl:$master, acceptPlaybackChunks:true}
             + (if $enc == "software" then {playbackEncoder:"software"} else {} end)
             + (if $shared then {sharedStorageEnabled:true, sharedStorageInputPaths:[$lib]} else {} end)')"
        capi "$1" POST /api/cluster-admin/config "$body" | jq -e '.success == true' >/dev/null
    }
    node_config "$HWPORT" e2e-play-hw "$HW_ENCODER"
    node_config "$SWPORT" e2e-play-sw software

    local settings
    settings="$(capi "$MPORT" GET /api/media-server/settings | jq -c '.settings | .enabled = true | .playbackLocalEncodingEnabled = false | .transcodeCacheMaxGb = 2')"
    capi "$MPORT" PUT /api/media-server/settings "$settings" >/dev/null
    module_on() { capi "$MPORT" GET /api/media-server/status | jq -e '.state == "on"' >/dev/null; }
    poll_until "media server on (local playback encoding off)" 60 1 module_on
    local master_body
    master_body="$(S="$(cat "$secret_file")" jq -nc --argjson shared "$shared" --arg lib "$LIB" --arg hw "http://127.0.0.1:$HWPORT" --arg sw "http://127.0.0.1:$SWPORT" \
        '{enabled:true, role:"master", nodeName:"e2e-play-master", sharedSecret:env.S, autoDiscovery:false,
          manualNodes:[{name:"e2e-play-hw", url:$hw}, {name:"e2e-play-sw", url:$sw}]}
         + (if $shared then {sharedStorageEnabled:true, sharedStorageInputPaths:[$lib]} else {} end)')"
    capi "$MPORT" POST /api/cluster-admin/config "$master_body" | jq -e '.success == true' >/dev/null

    nodes_ready() { [[ "$(capi "$MPORT" GET /api/cluster-admin/status | jq '[.nodes[]? | select(.capabilities.playback.state == "ready")] | length')" -ge 2 ]]; }
    poll_until "both nodes advertise ready playback chunks" 180 2 nodes_ready
    local status hw_id sw_id
    status="$(capi "$MPORT" GET /api/cluster-admin/status)"
    hw_id="$(jq -er '.nodes[] | select(.hostname == "e2e-play-hw") | .nodeId' <<<"$status")"
    sw_id="$(jq -er '.nodes[] | select(.hostname == "e2e-play-sw") | .nodeId' <<<"$status")"
    jq -r '.nodes[] | select(.capabilities.playback != null) | "[nodes] \(.hostname): " + ([(.capabilities.playback.encoders // [])[] | select(.usable) | .encoder] | join(", "))' <<<"$status"
    dashboard_lists_nodes() {
        capi "$MPORT" GET /api/cluster-admin/status | jq -e --arg hw "$hw_id" --arg sw "$sw_id" \
            '[.playbackSlots[]? | select(.state == "ready" and .capacity > 0) | .nodeId] | sort == ([$hw, $sw] | sort)' >/dev/null
    }
    poll_until "the dashboard lists both nodes' playback slots, none on the master (local encoding is off)" 60 2 dashboard_lists_nodes

    local library
    library="$(capi "$MPORT" POST /api/media-server/libraries "$(jq -nc --arg m "$LIB/Movies" '{name:"E2E Cluster", kind:"video", folders:[$m]}')" | jq -er .library.id)"
    scanned() { capi "$MPORT" GET "/api/media-server/libraries/$library/status" | jq -e '.scan.state == "idle" and .scan.probePending == 0 and .scan.completedAt != null' >/dev/null; }
    poll_until "library scanned and probed" 180 1 scanned

    local password login item session session_id victim_id victim_name victim_pid survivor_pid survivor_dir
    password="e2e-play-$(random_hex 6)"
    capi "$MPORT" POST /api/media-server/players "$(P="$password" jq -nc '{username:"e2e-play-viewer", displayName:"E2E Viewer", password:env.P}')" >/dev/null
    login="$(capi "$MPORT" POST /api/media/v1/auth/login "$(P="$password" jq -nc '{username:"e2e-play-viewer", password:env.P, deviceName:"E2E cluster", platform:"linux"}')")"
    jq -er .accessToken <<<"$login" | tr -d '\n' >"$token_file"
    item="$(papi "$token_file" GET '/api/media/v1/items?type=movie' | jq -er '.items[0].id')"
    session="$(papi "$token_file" POST /api/media/v1/playback/sessions "$(jq -nc --argjson item "$item" --argjson profile "$PROFILE" '{itemId:$item, quality:"auto", startPositionSeconds:0, profile:$profile}')")"
    session_id="$(jq -er .sessionId <<<"$session")"
    assert_eq "$(jq -r .method <<<"$session")" transcode "an MPEG-2 movie transcodes"
    check "transcode.nodes lists both nodes as opaque labels, never a host name" \
        jq -e '.transcode.nodes | length == 2 and all(test("^node-[0-9a-f]{8}$")) and (map(test("e2e-play")) | any | not)' <<<"$session"
    capi "$MPORT" GET /api/media-server/sessions >"$dir/admin-at-create.json"
    check "the admin view names both nodes' hosts" \
        jq -e --arg sid "$session_id" '[.items[] | select(.sessionId == $sid) | .transcodeNodes] | first | sort == ["e2e-play-hw", "e2e-play-sw"]' "$dir/admin-at-create.json"
    T="$(cat "$token_file")" jq -nc --arg id "$session_id" '{sessionId:$id, accessToken:env.T}' >"$dir/session.json"

    if [[ "$victim" == hw ]]; then victim_id="$hw_id"; victim_name=e2e-play-hw; victim_pid="$HWPID"; survivor_pid="$SWPID"; survivor_dir="$dir/node-sw"
    else victim_id="$sw_id"; victim_name=e2e-play-sw; victim_pid="$SWPID"; survivor_pid="$HWPID"; survivor_dir="$dir/node-hw"; fi

    # What the master runs while the movie plays: never a video encoder (every transcode chunk is a node's).
    ( while kill -0 "$MPID" 2>/dev/null; do
        for pid in $(descendants "$MPID"); do ps -o command= -p "$pid" 2>/dev/null; done | grep -E 'ffmpeg' | grep -E -- '-c:v (libx264|h264_videotoolbox|hevc_videotoolbox)' >>"$dir/master-encoders.txt" || true
        sleep 1; done ) &
    local sampler=$!

    local cpu_start; cpu_start="$(cpu_seconds "$MPID")"
    node "$E2E_ROOT/hls-player.mjs" "http://127.0.0.1:$MPORT" "$dir/session.json" "$dir/play.json" "$HLS" >"$dir/player.log" 2>&1 &
    local player=$!
    switched() { grep -q '"phase":"switched"' "$dir/play.json.events" 2>/dev/null || ! kill -0 "$player" 2>/dev/null; }
    poll_until "the player switched quality" 180 1 switched

    # Kill the victim while it runs a chunk of this session, once it wrote at least one of its segments. A frozen node is noticed
    # only after one long-poll + its margin (≈ 8 s), so in freeze mode the victim's chunk must be one the player needs at least
    # 15 s later — the case the 0-stall assertion is about (a node frozen on the very chunk a viewer waits for, right after a
    # start, seek or switch, costs that viewer those seconds once; docs §10).
    local mid=false ahead=0 avg=0
    if [[ "$signal" == STOP ]]; then
        ahead=15
        local variant_uri
        variant_uri="$(papi "$token_file" GET "/api/media/v1/playback/sessions/$session_id/master.m3u8" | grep -m1 '^video/' | tr -d '\r')"
        avg="$(papi "$token_file" GET "/api/media/v1/playback/sessions/$session_id/$variant_uri" | awk -F'[:,]' '/^#EXTINF:/ { t += $2; n++ } END { if (n) printf "%.3f", t / n; else print 0 }')"
        echo "[fault] freeze mode: waiting for a victim chunk ≥ ${ahead} s ahead of the playhead (segments ≈ ${avg} s)"
    fi
    victim_busy() {
        capi "$MPORT" GET /api/media-server/sessions | jq -e --arg id "$victim_id" --arg sid "$session_id" --argjson avg "$avg" --argjson ahead "$ahead" '
            ([.items[] | select(.sessionId == $sid) | .playhead] | first // 0) as $ph
            | ([.engine.jobs[] | select(.nodeId == $id and .status == "running" and ($ahead == 0 or (.next * $avg - $ph) >= $ahead))] | length > 0)
            and ([.items[] | select(.sessionId == $sid) | .producers[] | select(.nodeId == $id and .segments > 0)] | length > 0)' >/dev/null
    }
    for _ in $(seq 1 120); do
        if victim_busy; then mid=true; break; fi
        kill -0 "$player" 2>/dev/null || break
        sleep 0.5
    done
    capi "$MPORT" GET /api/media-server/sessions >"$dir/admin-before-kill.json"
    kill -"$signal" "$victim_pid"
    echo "[fault] kill -$signal $victim_name (pid $victim_pid) $([[ $mid == true ]] && echo 'while it ran a chunk' || echo 'between its chunks')"

    local player_status=0
    wait "$player" || player_status=$?
    # A frozen node is thawed only after the movie ended (then stopped like the others below).
    [[ "$signal" == STOP ]] && kill -CONT "$victim_pid" 2>/dev/null || true
    kill "$sampler" 2>/dev/null || true
    wait "$sampler" 2>/dev/null || true
    local cpu_end; cpu_end="$(cpu_seconds "$MPID")"
    sed 's/^/    /' "$dir/player.log" | tail -n 12
    capi "$MPORT" GET /api/media-server/sessions >"$dir/admin-after-play.json"
    capi "$MPORT" GET /api/cluster-admin/status >"$dir/status-after-play.json"

    check "the player reached the end with no stall, no fatal error and no 410 ($(jq -r .mode "$dir/play.json") mode)" test "$player_status" -eq 0
    jq -e '.ended == true and (.stalls | length) == 0 and (.fatalErrors // 0) == 0 and (.status410 // 0) == 0 and (.progressFailures // 0) == 0' "$dir/play.json" >/dev/null \
        || { echo "ASSERT FAILED: play.json"; jq -c '{ended, stalls, errors, status410, progressFailures, marks}' "$dir/play.json"; exit 1; }
    check "the session is still live after the node loss (never ended)" \
        jq -e --arg sid "$session_id" '[.items[] | select(.sessionId == $sid)] | length == 1' "$dir/admin-after-play.json"
    check "both nodes produced segments of the session (admin node mix)" \
        jq -e --arg sid "$session_id" --arg hw "$hw_id" --arg sw "$sw_id" \
           '[.items[] | select(.sessionId == $sid) | .producers[] | select(.segments > 0) | .nodeId] | (index($hw) != null and index($sw) != null)' "$dir/admin-after-play.json"
    check "one rung the player decoded mixed two producers' inits ($(jq -r '.maxInitsInOneRung // 0' "$dir/play.json") in one rung)" \
        jq -e '(.maxInitsInOneRung // 0) >= 2' "$dir/play.json"
    check "the master produced none of them (local playback encoding is off)" \
        jq -e --arg sid "$session_id" '[.items[] | select(.sessionId == $sid) | .producers[] | select(.nodeId == null and .segments > 0)] | length == 0' "$dir/admin-after-play.json"
    jq -r --arg sid "$session_id" '.items[] | select(.sessionId == $sid) | .producers[] | "[mix] \(.producer) \(.device) \(.encoder): \(.segments) segments (\(.share * 100 | floor) %)"' "$dir/admin-after-play.json"
    echo "[info] chunks re-queued after the node loss: $(jq '.engine.counters.chunksRequeued' "$dir/admin-after-play.json"); segment failures: $(jq '.engine.counters.jobsFailed' "$dir/admin-after-play.json")"
    local served; served="$(jq --arg sid "$session_id" '[.items[] | select(.sessionId == $sid) | .producers[].segments] | add // 0' "$dir/admin-after-play.json")"
    awk -v a="$cpu_start" -v b="$cpu_end" -v n="$served" -v load="$(uptime | sed 's/.*load averages*: //')" \
        'BEGIN { if (n > 0) printf "[info] master CPU while playing: %.1f s for %d transcoded segments = %.0f ms per segment (all master work: serving, ingest, source reads, audio; load %s)\n", b - a, n, (b - a) * 1000 / n, load }'
    assert_eq "$(cat "$dir/master-encoders.txt" 2>/dev/null | wc -l | tr -d ' ')" 0 "video encoders the master ran"

    # ---- after the session: nothing left behind ------------------------------------------------------------------------
    papi "$token_file" DELETE "/api/media/v1/playback/sessions/$session_id" >/dev/null
    settled() {
        capi "$MPORT" GET /api/media-server/sessions | jq -e '.engine.runningTranscodeJobs == 0 and .cluster.playbackRows == 0
            and .cluster.mediaSourceTokens == 0 and .cluster.localRunning == 0 and .admission.reserved.sessions == 0 and (.items | length) == 0' >/dev/null
    }
    poll_until "no playback slot, media-source token or reservation left" 60 1 settled
    check "the dashboard's playback slots are all free" \
        bash -c "curl -fsS http://127.0.0.1:$MPORT/api/cluster-admin/status | jq -e '[.playbackSlots[]?.used] | add // 0 | . == 0' >/dev/null"
    no_ffmpeg() { [[ "$(ffmpeg_below "$MPID")" == 0 && "$(ffmpeg_below "$survivor_pid")" == 0 ]]; }
    poll_until "no ffmpeg below the master or the surviving node" 30 1 no_ffmpeg
    no_chunks() { [[ "$(find "$survivor_dir/playback-chunks" -mindepth 1 -maxdepth 1 -name 'mc_*' 2>/dev/null | wc -l | tr -d ' ')" == 0 ]]; }
    poll_until "no chunk left on the surviving node" 30 1 no_chunks
    assert_eq "$(find "$dir/node-hw" "$dir/node-sw" -name 'mediaserver.db*' | wc -l | tr -d ' ')" 0 "mediaserver.db files on the nodes"
    assert_eq "$(cat "$dir"/*/app.log | grep -F -c -f "$secret_file" || true)" 0 "cluster secret occurrences in the logs"
    assert_eq "$(cat "$dir"/*/app.log | grep -E -c 'media-source/[A-Za-z0-9_-]{43}' || true)" 0 "unredacted media-source tokens in the logs"
    assert_eq "$(cat "$dir"/*/app.log | grep -F -c -f "$token_file" || true)" 0 "player access-token occurrences in the logs"

    stop_instance "$MPID"; stop_instance "$SWPID"; stop_instance "$HWPID"
    rm -f "$secret_file" "$token_file" "$dir/session.json"
    echo "[ok] $mode run passed"
}

for mode in $MODES; do
    case "$mode" in
        token)  run_mode token hw ;;
        shared) run_mode shared sw ;;
        freeze) run_mode freeze sw STOP ;;
        *) echo "FATAL: unknown mode '$mode' (token, shared, freeze)"; exit 1 ;;
    esac
done

# A passing run keeps its logs and JSON only: the movie, the transcode caches and any node chunk folders go (hundreds of MB).
# A failed run exits before this line and keeps everything for inspection, like every scenario.
rm -rf "$LIB" "$HLS"
find "$RUN" -type d \( -name transcode-cache -o -name playback-chunks -o -name uploads \) -prune -exec rm -rf {} +

echo
echo "=== PASS — cluster playback across two nodes ($MODES): played to the end through a node loss, nothing left behind ==="
echo "    kept: logs and JSON in $RUN ($(du -sh "$RUN" | cut -f1))"

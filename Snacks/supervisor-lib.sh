# shellcheck shell=bash
# Snacks container supervisor: the decisions, as functions (sourced by entrypoint.sh; tested by Snacks.Tests).
#
# The image's own app is /app. The in-container updater (Snacks' ContainerUpdateService) unpacks newer releases into
# the persisted /app/work/app/<version>/ and marks one "pending" before it exits with code 75. The supervisor runs the
# newest of the image's app and the usable downloads, keeps a pending version once it answers /api/health ("good"),
# and marks it "bad" (going back to the previous one) when it does not. A newer image always wins over an older download.
#
# Markers in a version folder: staged (downloaded, not installed yet: never run), pending (installed, not yet healthy),
# good, bad.

SNACKS_RESTART_CODE=75

# semver_valid <x.y.z>
semver_valid() { [[ "${1:-}" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; }

# semver_gt <a> <b>: true when a is newer than b (plain x.y.z only).
semver_gt() {
    local a b i
    IFS=. read -r -a a <<< "$1"
    IFS=. read -r -a b <<< "$2"
    for i in 0 1 2; do
        if (( 10#${a[i]:-0} > 10#${b[i]:-0} )); then return 0; fi
        if (( 10#${a[i]:-0} < 10#${b[i]:-0} )); then return 1; fi
    done
    return 1
}

# manifest_version <app-dir>: the "version" its manifest.json names (empty when none).
manifest_version() {
    sed -n 's/^[[:space:]]*"version"[[:space:]]*:[[:space:]]*"\([0-9][0-9.]*\)".*/\1/p' "$1/manifest.json" 2>/dev/null | head -n 1
}

# usable_download <dir>: a download the supervisor may run: named x.y.z, its manifest says so, the app is there, it is
# installed (pending or good) and not bad.
usable_download() {
    local dir="$1" ver
    ver="$(basename "$dir")"
    semver_valid "$ver" || return 1
    [[ -f "$dir/Snacks.dll" && ! -e "$dir/bad" ]] || return 1
    [[ -e "$dir/pending" || -e "$dir/good" ]] || return 1
    [[ "$(manifest_version "$dir")" == "$ver" ]]
}

# choose_app <image-dir> <app-root> [ignore-downloads]: prints "<dir> <version> <image|download>" for the newest usable
# app. On a tie the image's own app wins.
choose_app() {
    local image_dir="$1" root="$2" ignore="${3:-0}" best_dir best_ver kind="image" dir ver
    best_dir="$image_dir"
    best_ver="$(manifest_version "$image_dir")"
    [[ -n "$best_ver" ]] || best_ver="0.0.0"
    if [[ "$ignore" != "1" && -d "$root" ]]; then
        for dir in "$root"/*; do
            [[ -d "$dir" ]] || continue
            usable_download "$dir" || continue
            ver="$(basename "$dir")"
            if semver_gt "$ver" "$best_ver"; then best_dir="$dir"; best_ver="$ver"; kind="download"; fi
        done
    fi
    printf '%s\n%s\n%s\n' "$best_dir" "$best_ver" "$kind"
}

# cleanup_downloads <app-root> <image-version> <running-version>: removes downloads the image already covers (its version
# or older), staged ones the running app is newer than, and every good one but the running version and the newest good
# one below it (current and previous). A bad version keeps only its marker, so it is never downloaded again.
cleanup_downloads() {
    local root="$1" image_ver="$2" running="$3" dir ver previous=""
    [[ -d "$root" ]] || return 0
    for dir in "$root"/*; do
        [[ -d "$dir" ]] || continue
        ver="$(basename "$dir")"
        semver_valid "$ver" || continue
        if ! semver_gt "$ver" "$image_ver"; then rm -rf "${dir:?}"; continue; fi
        if [[ -e "$dir/bad" ]]; then
            find "$dir" -mindepth 1 ! -name bad -exec rm -rf {} + 2>/dev/null
            continue
        fi
        if [[ -e "$dir/staged" ]] && ! semver_gt "$ver" "$running"; then rm -rf "${dir:?}"; continue; fi
        if [[ -e "$dir/good" && "$ver" != "$running" ]] && semver_gt "$running" "$ver"; then
            if [[ -z "$previous" ]] || semver_gt "$ver" "$previous"; then previous="$ver"; fi
        fi
    done
    for dir in "$root"/*; do
        [[ -d "$dir" && -e "$dir/good" ]] || continue
        ver="$(basename "$dir")"
        [[ "$ver" == "$running" || "$ver" == "$previous" ]] && continue
        rm -rf "${dir:?}"
    done
}

# rollback_decision <health-result>: what to do with a pending version. 0 = it answered /api/health (keep it, "good");
# anything else (timed out, or the app exited first) = mark it bad and go back.
rollback_decision() {
    if [[ "$1" == "0" ]]; then echo good; else echo bad; fi
}

# health_url [ASPNETCORE_URLS]: the loopback /api/health address of the port the app listens on (6767 by default).
health_url() {
    local urls="${1:-http://+:6767}" first port
    first="${urls%%;*}"
    port="${first##*:}"
    port="${port%%/*}"
    [[ "$port" =~ ^[0-9]+$ ]] || port=6767
    echo "http://127.0.0.1:${port}/api/health"
}

# health_wait <url> <pid> <seconds>: 0 once the app answers, 1 on a timeout, 2 when it exited first.
health_wait() {
    local url="$1" pid="$2" seconds="$3" waited=0
    while (( waited < seconds )); do
        kill -0 "$pid" 2>/dev/null || return 2
        if curl -fsS -m 5 "$url" >/dev/null 2>&1; then return 0; fi
        sleep 2
        waited=$(( waited + 2 ))
    done
    return 1
}

# write_state <app-root> <event> <running> <from-or-failed>: what the last start did, for the app's notice.
write_state() {
    local root="$1" event="$2" running="$3" other="$4" key="from"
    [[ "$event" == "rolled-back" ]] && key="failed"
    printf '{\n  "event": "%s",\n  "running": "%s",\n  "%s": "%s"\n}\n' "$event" "$running" "$key" "$other" > "$root/state.json.tmp" \
        && mv -f "$root/state.json.tmp" "$root/state.json"
}

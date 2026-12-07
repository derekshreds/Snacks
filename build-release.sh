#!/usr/bin/env bash
# Snacks - every release package a Mac can build, in one run, collected flat into release-out/<version>/: only files that
# belong on the GitHub release (the TV APKs, Snacks-FireTV-<versionName>.apk and Snacks-AndroidTV-<versionName>.apk,
# included), with SHA256SUMS-mac-linux.txt.
#
#   ./build-release.sh                       everything below, in this order
#   ./build-release.sh --only <step>         one step again: mac | linux | docker | tarballs | firetv
#   ./build-release.sh --skip-firetv         everything but the Fire TV and Android TV APKs
#   ./build-release.sh --push                the Docker step also PUSHES the image (owner only; asks first)
#   ./build-release.sh --publish             afterwards, applies scripts/release-draft.sh: creates the DRAFT v<version>
#                                            if missing, refreshes its notes, uploads with --clobber (owner only; never
#                                            tags or publishes)
#
# It orchestrates the existing scripts and adds nothing of its own to the packages:
#   mac       build-mac.sh (Snacks, arm64 DMG + zip) and the Player's `npm run package -- mac arm64`
#   linux     build-linux.sh all all (both apps, x64 + arm64: tar.gz, .deb, AppImage)
#   docker    build-and-export.sh: the multi-arch image, cache only (with --push: published)
#   tarballs  build-server-tarballs.sh all (the in-container updater's releases; signed when the release key is set)
#   firetv    players/android ./gradlew assembleFiretvRelease, then assembleAndroidtvRelease (one flavor per run), headless
#             (signed only through ~/.snacks-firetv-signing.properties)
# Each step's artifacts are moved into release-out/<version>/ as soon as it finishes, and its intermediates are deleted.
# Windows is built on Windows with build-release.bat (its own folder; the summary lists its files).

set -euo pipefail
cd "$(dirname "$0")"
ROOT="$(pwd)"
unset ELECTRON_RUN_AS_NODE

ONLY=""; SKIP_FIRETV=0; PUSH=0; PUBLISH=0
while [[ $# -gt 0 ]]; do
    case "$1" in
        --only)        ONLY="${2:-}"; shift 2 ;;
        --skip-firetv) SKIP_FIRETV=1; shift ;;
        --push)        PUSH=1; shift ;;
        --publish)     PUBLISH=1; shift ;;
        -h|--help)     sed -n '2,21p' "$0"; exit 0 ;;
        *) echo "Unknown option: $1 (see --help)" >&2; exit 2 ;;
    esac
done
case "$ONLY" in ""|mac|linux|docker|tarballs|firetv) ;; *) echo "--only takes mac, linux, docker, tarballs or firetv" >&2; exit 2 ;; esac

STEPS=(mac linux docker tarballs firetv)
[[ -n "$ONLY" ]] && STEPS=("$ONLY")
if (( SKIP_FIRETV )); then
    kept=(); for s in "${STEPS[@]}"; do [[ "$s" == firetv ]] || kept+=("$s"); done
    STEPS=(${kept[@]+"${kept[@]}"})
fi
wants() { local s; for s in "${STEPS[@]:-}"; do [[ "$s" == "$1" ]] && return 0; done; return 1; }

VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Snacks/Snacks.csproj | head -n1)"
PLAYER_VERSION="$(node -p "require('./players/desktop/package.json').version" 2>/dev/null || echo "?")"
FIRETV_VERSION="$(sed -n 's/.*versionName *= *"\([^"]*\)".*/\1/p' players/android/app/build.gradle.kts 2>/dev/null | head -n1)"
OUT="$ROOT/release-out/$VERSION"

# Peak disk use per step, measured on a 2026 arm64 Mac (GB, rounded up). The Mac and Fire TV steps sign with the owner's
# identities and were not run in that measurement; this run prints their figures. docker is a lower bound: the arm64
# image alone left 5.7 GB of build cache (8.9 GB peak when also loaded into Docker; Docker Desktop's disk image grows a
# GB or two after the build has written), and the step builds amd64 too, so a two-arch Docker build on a Mac needs at
# least about 10 GB free.
need_gb() {
    case "$1" in
        linux) echo 8 ;; docker) echo 8 ;; tarballs) echo 2 ;;
        *) echo 0 ;;
    esac
}

# Free space in whole GB. `df -Pk` (POSIX, 1024-byte blocks) works with both macOS's df and GNU coreutils' df, which
# Homebrew can put first on PATH and which has no -g; prints nothing if df cannot be read.
free_gb() { df -Pk "$ROOT" 2>/dev/null | awk 'NR==2 {printf "%d", $4 / 1048576}'; }
UNSIGNED=()
NOTES=()

# ---------------------------------------------------------------------------
# Preflight
# ---------------------------------------------------------------------------
echo
echo "  ======================================================="
echo "   Snacks release $VERSION  (Player $PLAYER_VERSION, Fire TV and Android TV ${FIRETV_VERSION:-?})"
echo "   Steps: ${STEPS[*]:-none}"
echo "  ======================================================="
problems=0
need() { command -v "$1" >/dev/null 2>&1 || { echo "  MISSING: $1 ($2)"; problems=$((problems + 1)); }; }
need node "Node.js 22+"
if command -v node >/dev/null 2>&1 && (( $(node -p 'process.versions.node.split(".")[0]') < 22 )); then echo "  Node.js 22+ is required"; problems=$((problems + 1)); fi
if wants mac || wants linux || wants tarballs; then
    need dotnet ".NET 10 SDK"
    if command -v dotnet >/dev/null 2>&1 && ! dotnet --list-sdks | grep -q '^10\.'; then echo "  The .NET 10 SDK is required"; problems=$((problems + 1)); fi
fi
if wants linux || wants docker; then
    need docker "Docker Desktop"
    if command -v docker >/dev/null 2>&1 && ! docker info >/dev/null 2>&1; then echo "  Docker is not running"; problems=$((problems + 1)); fi
fi
wants tarballs && need openssl "OpenSSL (signs the server tarballs)"
if wants firetv; then
    # The Fire TV build uses JDK 17. It need not be the `java` on PATH (macOS's /usr/bin/java is only a stub when no JDK
    # is registered): JAVA_HOME if it is a 17, else a registered 17 (java_home -v 17), else Homebrew's openjdk@17.
    JDK17=""
    for candidate in "${JAVA_HOME:-}" "$(/usr/libexec/java_home -v 17 2>/dev/null || true)" \
                     /opt/homebrew/opt/openjdk@17/libexec/openjdk.jdk/Contents/Home /usr/local/opt/openjdk@17/libexec/openjdk.jdk/Contents/Home; do
        if [[ -n "$candidate" && -x "$candidate/bin/java" ]] && "$candidate/bin/java" -version 2>&1 | grep -q 'version "17'; then
            JDK17="$candidate"; break
        fi
    done
    if [[ -n "$JDK17" ]]; then echo "  JDK 17: $JDK17"
    else echo "  JDK 17 is required for the Fire TV build (set JAVA_HOME to it, or: brew install openjdk@17)"; problems=$((problems + 1)); fi
    if [[ -z "${ANDROID_HOME:-${ANDROID_SDK_ROOT:-}}" ]] && ! grep -q '^sdk.dir=' players/android/local.properties 2>/dev/null; then
        echo "  The Android SDK is required (ANDROID_HOME, or sdk.dir in players/android/local.properties)"; problems=$((problems + 1))
    fi
fi
(( PUBLISH )) && need gh "GitHub CLI (--publish)"

total_need=0; unmeasured=()
for s in "${STEPS[@]:-}"; do
    n="$(need_gb "$s")"; total_need=$(( n > total_need ? n : total_need ))
    (( n == 0 )) && unmeasured+=("$s")
done
free="$(free_gb)"
if [[ -z "$free" ]]; then
    echo "  ERROR: could not read the free disk space (df -Pk \"$ROOT\" gave nothing)."; problems=$((problems + 1)); free=0
fi
disk_ok=OK; (( free < total_need + 2 )) && disk_ok="NOT ENOUGH"
echo "  Disk: ${free} GB free, ${disk_ok} (the largest measured step needs ${total_need} GB plus 2 GB of margin${unmeasured:+; not measured yet: ${unmeasured[*]}})."
if wants docker; then
    docker_ok=OK; (( free < 10 )) && docker_ok="LOW: free some space first"
    echo "  Docker step (amd64 + arm64): about 10 GB free needed on a Mac, ${docker_ok}."
fi
if (( free < total_need + 2 )); then
    echo "  Not enough disk: need $(( total_need + 2 )) GB free (the largest step plus 2 GB of margin), have ${free} GB."
    problems=$((problems + 1))
fi

# Signing material: presence only, never its contents.
if wants mac; then
    mac_env=no; [[ -f electron-app/.env.mac.local ]] && mac_env=yes
    mac_notarize="$( (set +u; [[ -f electron-app/.env.mac.local ]] && source electron-app/.env.mac.local >/dev/null 2>&1
                     [[ -n "${APPLE_ID:-}" && -n "${APPLE_APP_SPECIFIC_PASSWORD:-}" && -n "${APPLE_TEAM_ID:-}" ]] && echo yes || echo no) )"
    echo "  Mac signing: .env.mac.local $mac_env, notarization variables $mac_notarize."
    if [[ "$mac_notarize" != yes ]]; then
        UNSIGNED+=("macOS apps: NOT NOTARIZED (APPLE_ID / APPLE_APP_SPECIFIC_PASSWORD / APPLE_TEAM_ID missing): they cannot update themselves and Gatekeeper warns")
    fi
fi
if wants tarballs; then
    # The owner's release key lives in ~/.snacks-release/ (docs/BUILDING.md): used when no variable names another.
    if [[ -z "${SNACKS_RELEASE_SIGNING_KEY:-}" && -z "${SNACKS_RELEASE_SIGNING_KEY_FILE:-}" && -f "$HOME/.snacks-release/snacks-release.key" ]]; then
        export SNACKS_RELEASE_SIGNING_KEY_FILE="$HOME/.snacks-release/snacks-release.key"
        echo "  Release key: ~/.snacks-release/snacks-release.key"
    elif [[ -n "${SNACKS_RELEASE_SIGNING_KEY:-}" || -n "${SNACKS_RELEASE_SIGNING_KEY_FILE:-}" ]]; then
        echo "  Release key: present."
    else
        echo "  Release key: MISSING (SNACKS_RELEASE_SIGNING_KEY or SNACKS_RELEASE_SIGNING_KEY_FILE)."
        UNSIGNED+=("server tarballs: UNSIGNED (no release key): containers will not install them")
    fi
    [[ -s Snacks/release-signing.pub ]] || NOTES+=("Snacks/release-signing.pub is empty: images built now pin no key, so containers only show the update notice")
fi
if wants firetv; then
    if [[ -f "$HOME/.snacks-firetv-signing.properties" ]]; then echo "  Fire TV signing properties: present."
    else echo "  Fire TV signing properties: MISSING."; UNSIGNED+=("Fire TV and Android TV APKs: UNSIGNED (no ~/.snacks-firetv-signing.properties)"); fi
fi
if (( problems )); then echo; echo "  Preflight failed ($problems problem(s)); nothing was built."; exit 1; fi

mkdir -p "$OUT"

# ---------------------------------------------------------------------------
# Steps (time and peak disk are measured and printed for each)
# ---------------------------------------------------------------------------
REPORT=()
SAMPLER=""
LOWFILE=""
trap '[[ -n "$SAMPLER" ]] && kill "$SAMPLER" 2>/dev/null; [[ -n "$LOWFILE" ]] && rm -f "$LOWFILE"; true' EXIT
run_step() { # run_step <name> <function>
    local name="$1" fn="$2" start before low sampler
    echo; echo "  ----- $name -----"
    start=$(date +%s); before="$(free_gb)"
    low="$(mktemp "${TMPDIR:-/tmp}/snacks-release-low.XXXXXX")"; LOWFILE="$low"; echo "$before" > "$low"
    ( while sleep 10; do f="$(free_gb)"; (( f < $(cat "$low") )) && echo "$f" > "$low"; done ) &
    sampler=$!; SAMPLER=$sampler
    "$fn"
    kill "$sampler" 2>/dev/null; wait "$sampler" 2>/dev/null || true; SAMPLER=""
    REPORT+=("$(printf '%-9s %6ss   peak disk use %s GB' "$name" "$(( $(date +%s) - start ))" "$(( before - $(cat "$low") ))")")
    rm -f "$low"; LOWFILE=""
}

move_out() { # move_out <file>... : into release-out/<version>/
    local f
    for f in "$@"; do [[ -f "$f" ]] && mv -f "$f" "$OUT/"; done
}

step_mac() {
    ./build-mac.sh
    move_out electron-app/dist/*.dmg electron-app/dist/*.zip electron-app/dist/*.blockmap electron-app/dist/latest-mac.yml
    rm -rf electron-app/dist/mac-arm64 electron-app/backend
    ( cd players/desktop && npm ci && npm run package -- mac arm64 )
    move_out players/desktop/dist/*.dmg players/desktop/dist/*.zip players/desktop/dist/*.blockmap players/desktop/dist/player-mac.yml
    rm -rf players/desktop/dist/mac-arm64
}

step_linux() {
    ./build-linux.sh all all
    move_out electron-app/dist/*-linux-* electron-app/dist/latest-linux*.yml \
             players/desktop/dist/*-linux-* players/desktop/dist/player-linux*.yml
    rm -rf electron-app/dist/linux-unpacked electron-app/dist/linux-arm64-unpacked \
           players/desktop/dist/linux-unpacked players/desktop/dist/linux-arm64-unpacked
}

step_docker() {
    if (( PUSH )); then ./build-and-export.sh push; else ./build-and-export.sh; fi
}

step_tarballs() {
    ./build-server-tarballs.sh all
    move_out dist-server/*
    rmdir dist-server 2>/dev/null || true
}

step_firetv() {
    # The TV APKs go onto the release as Snacks-FireTV-<versionName>.apk and Snacks-AndroidTV-<versionName>.apk (one
    # version for both flavors of players/android, 1.x; they are sideloaded, no updater reads them). Only a signed build
    # is collected: an unsigned APK cannot be installed.
    local opts="-Djava.awt.headless=true -Dapple.awt.UIElement=true"
    local version="${FIRETV_VERSION:?no versionName in players/android/app/build.gradle.kts}"
    local entry flavor name task apk
    for entry in firetv:FireTV:assembleFiretvRelease androidtv:AndroidTV:assembleAndroidtvRelease; do
        IFS=: read -r flavor name task <<< "$entry"
        # One flavor per Gradle run: gradle.properties gives the Kotlin daemon 1 GB (this Mac has 8 GB), enough for one
        # flavor's compile; one assembleRelease compiles both flavors at once in that daemon and runs out of memory.
        ( cd players/android && JAVA_HOME="$JDK17" GRADLE_OPTS="$opts" JAVA_TOOL_OPTIONS="$opts" ./gradlew --no-daemon "$task" )
        apk="players/android/app/build/outputs/apk/$flavor/release/app-$flavor-release.apk"
        if [[ -f "$apk" ]]; then
            cp -f "$apk" "$OUT/Snacks-$name-$version.apk"
        else
            NOTES+=("Snacks-$name APK not collected: the build is unsigned (no ~/.snacks-firetv-signing.properties).")
        fi
    done
}

for s in "${STEPS[@]:-}"; do run_step "$s" "step_$s"; done

# ---------------------------------------------------------------------------
# Checksums and the checklist
# ---------------------------------------------------------------------------
# The folder is flat and holds only what goes on the release; its checksum file is named for this machine, so the
# Windows folder (SHA256SUMS-windows.txt) can be uploaded beside it without either replacing the other.
SUMS="SHA256SUMS-mac-linux.txt"
( cd "$OUT" && rm -f "$SUMS" && find . -maxdepth 1 -type f ! -name "$SUMS" -exec basename {} \; | LC_ALL=C sort \
    | while read -r f; do shasum -a 256 "$f"; done > "$SUMS" )

echo
echo "  ======================================================="
echo "   release-out/$VERSION/  ($(find "$OUT" -maxdepth 1 -type f | wc -l | tr -d ' ') files, $(du -sh "$OUT" | cut -f1))"
echo "  ======================================================="
ls -1 "$OUT" | sed 's/^/    /'
echo
echo "  Time and disk per step:"
printf '    %s\n' "${REPORT[@]:-none}"
if (( ${#UNSIGNED[@]} )); then
    echo
    echo "  !!! NOT SIGNED !!!"
    printf '    - %s\n' "${UNSIGNED[@]}"
fi
if (( ${#NOTES[@]} )); then echo; printf '  Note: %s\n' "${NOTES[@]}"; fi
echo
for TV in "Fire TV:FireTV" "Android TV:AndroidTV"; do
    TV_APK="Snacks-${TV#*:}-${FIRETV_VERSION:-?}.apk"
    if [[ -f "$OUT/$TV_APK" ]]; then
        echo "  ${TV%%:*}: $TV_APK is in this folder (and in $SUMS); it goes on the release with the rest."
    else
        echo "  ${TV%%:*}: $TV_APK is NOT in this folder yet (--skip-firetv, or an unsigned build); the release needs it."
    fi
done
echo "  Windows comes from build-release.bat on the Windows PC (its own release-out\\$VERSION\\ folder):"
echo "    Snacks-Setup-$VERSION.exe, Snacks-Setup-$VERSION.exe.blockmap, latest.yml,"
echo "    Snacks-Player-$PLAYER_VERSION-win-x64.exe, Snacks-Player-$PLAYER_VERSION-win-x64.exe.blockmap, player.yml,"
echo "    SHA256SUMS-windows.txt"
echo "  Every release carries both apps' update files for every platform: latest.yml, latest-mac.yml, latest-linux.yml,"
echo "  latest-linux-arm64.yml and player.yml, player-mac.yml, player-linux.yml, player-linux-arm64.yml (the Player's"
echo "  even when it did not change)."
echo
echo "  Upload every file in $OUT to the v$VERSION release, names unchanged. Paste release-notes/v$VERSION.md as the"
echo "  description (or use --publish). Push Docker separately: ./build-release.sh --only docker --push."

if (( PUBLISH )); then
    echo
    echo "  Publishing to the draft release v$VERSION (scripts/release-draft.sh)..."
    scripts/release-draft.sh "$OUT"/*
fi

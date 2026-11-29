#!/usr/bin/env bash
# Snacks - Linux desktop packages (tar.gz, deb, AppImage) for x64 and arm64.
#
#   ./build-linux.sh [snacks|player|all] [x64|arm64|all]        defaults: all all
#
# snacks  The Snacks server app (electron-app/): a self-contained .NET publish for linux-<arch>, the Linux
#         FFmpeg for <arch>, then electron-builder with electron-app/electron-builder.linux.cjs. Output: electron-app/dist/.
#         The FFmpeg is the Docker image's: jellyfin-ffmpeg 7.1.4-3, Jellyfin's portable GPL build for linux64 /
#         linuxarm64. When electron-app/ffmpeg-linux/<arch>/ holds no ffmpeg + ffprobe, this script fetches it with
#         electron-app/scripts/fetch-ffmpeg-linux.sh (pinned version and SHA-256), packs it, and deletes it again
#         along with the staging folder; an FFmpeg you staged there yourself is used and left in place.
# player  Snacks Player (players/desktop/): its own `npm run package -- linux <arch>`. Output: players/desktop/dist/.
#
# Where it runs:
#   - On a Linux host (x64 or arm64) everything runs directly. Needs Node.js 22+ and the .NET 10 SDK (electron-builder
#     brings its own fpm for the .deb, for x64 and arm64 hosts alike).
#   - On macOS (or with SNACKS_LINUX_IN_DOCKER=1) the .NET publish runs on the host (dotnet cross-publishes for
#     linux-x64 and linux-arm64 from any OS) and the packaging runs in the electronuserland/builder:22 container,
#     on a copy of the app so the host's node_modules are never replaced. Docker is required.
#
# Nothing is ever published: electron-builder always runs with --publish never. The update metadata
# (latest-linux.yml, latest-linux-arm64.yml; player-linux*.yml for the Player) is written next to the packages.
#
# EVERY Snacks release carries both apps: attach the server app's latest*.yml AND the Player's player*.yml (player.yml,
# player-mac.yml, player-linux.yml, player-linux-arm64.yml), even when the Player did not change. The Player's updater reads
# GitHub's latest release, so a release without its player*.yml stops Player updates until one that has them.
#
# SNACKS_LINUX_FFMPEG=none packages the server app without FFmpeg (pipeline tests only: such a build cannot encode).

set -euo pipefail
cd "$(dirname "$0")"
ROOT="$(pwd)"
unset ELECTRON_RUN_AS_NODE

WHAT="${1:-all}"
ARCHES="${2:-all}"
[[ "$ARCHES" == "all" ]] && ARCHES="x64 arm64"
case "$WHAT" in snacks|player|all) ;; *) echo "Usage: $0 [snacks|player|all] [x64|arm64|all]" >&2; exit 2 ;; esac
for a in $ARCHES; do
    case "$a" in x64|arm64) ;; *) echo "Unknown architecture '$a' (x64 or arm64)" >&2; exit 2 ;; esac
done

BUILDER_IMAGE="${SNACKS_LINUX_BUILDER_IMAGE:-electronuserland/builder:22}"
IN_DOCKER=0
if [[ "$(uname -s)" != "Linux" || "${SNACKS_LINUX_IN_DOCKER:-}" == "1" ]]; then IN_DOCKER=1; fi
FFMPEG_MODE="${SNACKS_LINUX_FFMPEG:-bundled}"

VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Snacks/Snacks.csproj | head -n1)"

echo
echo "  ======================================================="
echo "   Snacks - Linux packages v$VERSION ($WHAT; $ARCHES)"
echo "  ======================================================="
echo

triplet() { [[ "$1" == "arm64" ]] && echo aarch64-linux-gnu || echo x86_64-linux-gnu; }

# ---------------------------------------------------------------------------
# Snacks server app: stage backend + FFmpeg for one architecture
# ---------------------------------------------------------------------------
stage_snacks() {
    local arch="$1"
    local stage="electron-app/stage/linux-$arch"
    rm -rf "${stage:?}"
    mkdir -p "$stage/backend" "$stage/ffmpeg"

    echo "[snacks/$arch] Publishing the backend (self-contained, linux-$arch)..."
    dotnet publish Snacks/Snacks.csproj -c Release -r "linux-$arch" --self-contained -o "$stage/backend" -nologo -v q
    chmod +x "$stage/backend/Snacks"

    # OCR: the TesseractOCR loader dlopens <app>/x64/libleptonica-1.85.0.dll.so and libtesseract55.dll.so (it picks
    # "x64/" for every 64-bit process) and P/Invokes the bare "libdl". Point them at the distribution's own libraries,
    # as Snacks/Dockerfile does; the .deb recommends libtesseract5. Without those libraries only subtitle OCR is off.
    local lib="/usr/lib/$(triplet "$arch")"
    mkdir -p "$stage/backend/x64"
    ln -sfn "$lib/liblept.so.5"      "$stage/backend/x64/libleptonica-1.85.0.dll.so"
    ln -sfn "$lib/libtesseract.so.5" "$stage/backend/x64/libtesseract55.dll.so"
    ln -sfn "$lib/libdl.so.2"        "$stage/backend/libdl.so"

    if [[ "$FFMPEG_MODE" == "none" ]]; then
        echo "[snacks/$arch] WARNING: SNACKS_LINUX_FFMPEG=none — packaging WITHOUT FFmpeg (pipeline test build only)."
        printf 'This test build carries no FFmpeg.\n' > "$stage/ffmpeg/README.txt"
        return
    fi
    local src="electron-app/ffmpeg-linux/$arch"
    if [[ ! -f "$src/ffmpeg" || ! -f "$src/ffprobe" ]]; then
        electron-app/scripts/fetch-ffmpeg-linux.sh "$arch"
        FETCHED_FFMPEG+=("$src")
    fi
    cp "$src/ffmpeg" "$src/ffprobe" "$stage/ffmpeg/"
    # The GPL notice and source pointer that travel with the binaries, the GPL-3.0 text (from a folder staged before
    # fetch-ffmpeg-linux.sh wrote LICENSE.txt: the repo's copy, which is what it writes), and shared libraries shipped
    # beside them (a dynamically linked build), if any.
    [[ -f "$src/SOURCE.txt" ]] && cp "$src/SOURCE.txt" "$stage/ffmpeg/"
    if [[ -f "$src/LICENSE.txt" ]]; then cp "$src/LICENSE.txt" "$stage/ffmpeg/"; else cp electron-app/licenses/GPL-3.0.txt "$stage/ffmpeg/LICENSE.txt"; fi
    find "$src" -maxdepth 1 -name '*.so*' -exec cp -P {} "$stage/ffmpeg/" \;
    chmod +x "$stage/ffmpeg/ffmpeg" "$stage/ffmpeg/ffprobe"
}

# The staging folder (backend publish + FFmpeg) and an FFmpeg this run fetched are deleted once the packages exist, and
# also when the build fails part-way (the EXIT trap), so a failed run leaves no copies behind.
FETCHED_FFMPEG=()
cleanup_snacks_stage() {
    local arch="$1"
    local stage="electron-app/stage/linux-$arch"
    rm -rf "${stage:?}"
    local fetched
    for fetched in "${FETCHED_FFMPEG[@]:-}"; do
        if [[ "$fetched" == "electron-app/ffmpeg-linux/$arch" ]]; then rm -rf "${fetched:?}"; fi
    done
    rmdir electron-app/stage electron-app/ffmpeg-linux 2>/dev/null || true
}
cleanup_snacks_on_exit() {
    local arch
    for arch in $ARCHES; do cleanup_snacks_stage "$arch"; done
}

# The checks build-mac.sh runs, executed in electron-app/ where the Linux binary can run (natively, or in a container),
# plus VAAPI: the x64 FFmpeg must list the vaapi hwaccel. Jellyfin builds VAAPI for amd64 only (its arm64 builds, the
# Docker image's included, have none), so on arm64 it is only reported.
validate_ffmpeg_cmds() {
    local arch="$1"
    local ff="stage/linux-$arch/ffmpeg/ffmpeg"
    local vaapi
    if [[ "$arch" == "x64" ]]; then
        vaapi="{ $ff -hide_banner -hwaccels | grep -x vaapi >/dev/null && echo 'FFmpeg lists the vaapi hwaccel.' || { echo 'ERROR: this x64 FFmpeg lists no vaapi hwaccel.' >&2; exit 1; }; }"
    else
        vaapi="echo \"FFmpeg hwaccels: \$($ff -hide_banner -hwaccels | tail -n +2 | tr -s '\n' ' ')(no vaapi on arm64, as in the Docker image)\""
    fi
    echo "node ../scripts/validate-ffmpeg-version.mjs $ff && node ../scripts/validate-ffmpeg-inventory.mjs $ff && $vaapi"
}

HOST_ARCH="$(uname -m | sed 's/x86_64/x64/; s/aarch64/arm64/')"

package_snacks_native() {
    local arch="$1"
    (
        cd electron-app
        if [[ "$FFMPEG_MODE" != "none" && "$arch" == "$HOST_ARCH" ]]; then
            bash -euo pipefail -c "$(validate_ffmpeg_cmds "$arch")"
        elif [[ "$FFMPEG_MODE" != "none" ]]; then
            echo "[snacks/$arch] NOTE: the $arch FFmpeg cannot run on this $HOST_ARCH host; it is checked on a native $arch build."
        fi
        npm ci
        SNACKS_LINUX_ARCH="$arch" npx electron-builder --config electron-builder.linux.cjs --linux "--$arch" --publish never
    )
}

# Checks the staged FFmpeg in a container of its own architecture: the amd64 builder image for x64, and for arm64 a
# Node image on an arm64 host (Apple silicon). Elsewhere the arm64 FFmpeg is checked on a native arm64 build.
validate_ffmpeg_docker() {
    local arch="$1"
    [[ "$FFMPEG_MODE" == "none" ]] && return
    local platform image
    if [[ "$arch" == "x64" ]]; then
        platform=linux/amd64; image="$BUILDER_IMAGE"
    elif [[ "$HOST_ARCH" == "arm64" ]]; then
        platform=linux/arm64; image="${SNACKS_LINUX_ARM64_CHECK_IMAGE:-node:22-bookworm-slim}"
    else
        echo "[snacks/$arch] NOTE: the arm64 FFmpeg is not run on this $HOST_ARCH host; it is checked on a native arm64 build."
        return
    fi
    echo "[snacks/$arch] Checking the staged FFmpeg in $image ($platform)..."
    docker run --rm --platform "$platform" -v "$ROOT:/repo:ro" -w /repo/electron-app "$image" \
        bash -euo pipefail -c "$(validate_ffmpeg_cmds "$arch")"
}

package_snacks_docker() {
    local arch="$1"
    validate_ffmpeg_docker "$arch"
    echo "[snacks/$arch] Packaging in $BUILDER_IMAGE..."
    # The container works on a copy (no host node_modules, backend/, ffmpeg/ or dist/) and copies only the
    # finished packages and their update metadata back into electron-app/dist/.
    docker run --rm --platform linux/amd64 \
        -e SNACKS_LINUX_ARCH="$arch" \
        -e ELECTRON_SKIP_BINARY_DOWNLOAD=1 \
        -e HOST_UID="$(id -u)" -e HOST_GID="$(id -g)" \
        -v "$ROOT/electron-app:/src:ro" \
        -v "$ROOT/scripts:/scripts:ro" \
        -v "$ROOT/electron-app/dist:/out" \
        "$BUILDER_IMAGE" \
        bash -euo pipefail -c '
            mkdir -p /work && cd /work
            tar -C /src --exclude=./node_modules --exclude=./backend --exclude=./ffmpeg --exclude=./ffmpeg-linux \
                --exclude=./dist --exclude=./stage -cf - . | tar -xf -
            mkdir -p stage && cp -a "/src/stage/linux-$SNACKS_LINUX_ARCH" stage/
            npm ci --no-audit --no-fund
            npx electron-builder --config electron-builder.linux.cjs --linux "--$SNACKS_LINUX_ARCH" --publish never
            find dist -maxdepth 1 -type f \( -name "*.AppImage" -o -name "*.deb" -o -name "*.tar.gz" -o -name "*.yml" -o -name "*.blockmap" \) \
                ! -name "builder-*.yml" -exec cp {} /out/ \;
            chown -R "$HOST_UID:$HOST_GID" /out 2>/dev/null || true
        '
}

build_snacks() {
    trap cleanup_snacks_on_exit EXIT
    mkdir -p electron-app/dist
    for arch in $ARCHES; do
        stage_snacks "$arch"
        if [[ "$IN_DOCKER" == "1" ]]; then package_snacks_docker "$arch"; else package_snacks_native "$arch"; fi
        cleanup_snacks_stage "$arch"
    done
}

# ---------------------------------------------------------------------------
# Snacks Player
# ---------------------------------------------------------------------------
build_player() {
    local dir="players/desktop"
    if [[ ! -f "$dir/package.json" ]]; then
        echo "[player] $dir not found — skipped."
        return
    fi
    for arch in $ARCHES; do
        echo "[player/$arch] Packaging..."
        if [[ "$IN_DOCKER" == "1" ]]; then
            mkdir -p "$dir/dist"
            docker run --rm --platform linux/amd64 \
                -e PLAYER_ARCH="$arch" \
                -e ELECTRON_SKIP_BINARY_DOWNLOAD=1 \
                -e HOST_UID="$(id -u)" -e HOST_GID="$(id -g)" \
                -v "$ROOT/$dir:/src:ro" \
                -v "$ROOT/$dir/dist:/out" \
                "$BUILDER_IMAGE" \
                bash -euo pipefail -c '
                    mkdir -p /work && cd /work
                    tar -C /src --exclude=./node_modules --exclude=./dist -cf - . | tar -xf -
                    npm ci --no-audit --no-fund
                    npm run package -- linux "$PLAYER_ARCH"
                    find dist -maxdepth 1 -type f \( -name "*.AppImage" -o -name "*.deb" -o -name "*.tar.gz" -o -name "*.yml" -o -name "*.blockmap" \) \
                        ! -name "builder-*.yml" -exec cp {} /out/ \;
                    chown -R "$HOST_UID:$HOST_GID" /out 2>/dev/null || true
                '
        else
            ( cd "$dir" && npm ci && npm run package -- linux "$arch" )
        fi
    done
}

[[ "$WHAT" == "snacks" || "$WHAT" == "all" ]] && build_snacks
[[ "$WHAT" == "player" || "$WHAT" == "all" ]] && build_player

echo
echo "  Done. Packages and update metadata:"
ls -1 electron-app/dist/*linux* electron-app/dist/latest-linux*.yml 2>/dev/null | sed 's/^/    /' || true
ls -1 players/desktop/dist/*linux* players/desktop/dist/player-linux*.yml 2>/dev/null | sed 's/^/    /' || true
echo
echo "  Every Snacks release must carry both apps' update files: latest*.yml (Snacks) and player*.yml (Snacks Player)."
echo

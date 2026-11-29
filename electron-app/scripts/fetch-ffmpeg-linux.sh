#!/usr/bin/env bash
# Stages the Linux FFmpeg of the Snacks server app in electron-app/ffmpeg-linux/<arch>/ (ffmpeg, ffprobe, SOURCE.txt,
# LICENSE.txt): Jellyfin's portable GPL build of jellyfin-ffmpeg, the same FFmpeg the Docker image installs and CI tests
# against. LICENSE.txt is the GPL-3.0 text, electron-app/licenses/GPL-3.0.txt (gnu.org's copy, checked against its
# pinned SHA-256 below before anything is downloaded); SOURCE.txt says where the corresponding source is.
#
# THE THREE PINS MOVE TOGETHER: this script's JELLYFIN_FFMPEG_VERSION, Snacks/Dockerfile's `jellyfin-ffmpeg7=7.1.4-3*`
# and .github/workflows/ci.yml's `jellyfin-ffmpeg7=7.1.4-3*`. Changing the version here also means new SHA-256 values
# below, taken from Jellyfin's published checksums: the mirror's `<file>?sha256` and the `digest` of the asset on
# https://github.com/jellyfin/jellyfin-ffmpeg/releases (both are checked to agree before a value is pinned here).
#
# Usage: electron-app/scripts/fetch-ffmpeg-linux.sh <x64|arm64>
#
# Every download goes into its own new, empty temporary directory, is verified against the pinned SHA-256, and is
# deleted once ffmpeg and ffprobe are copied out. Nothing from the download is executed here (build-linux.sh and CI
# check the version and filters where the binary can run).

set -euo pipefail

JELLYFIN_FFMPEG_VERSION="7.1.4-3"
SHA256_LINUX64="cab9ff40a47e4232d231e4eb7e4e85fabfeec56c6905266bc94291fc0881f83f"
SHA256_LINUXARM64="77e4b5d044ab73e1f26c9aadaa5d6014d1782500bf2c29afb3ab81f5bea98b1f"

arch="${1:-}"
case "$arch" in
    x64)   flavor=linux64;    folder=amd64; expected="$SHA256_LINUX64" ;;
    arm64) flavor=linuxarm64; folder=arm64; expected="$SHA256_LINUXARM64" ;;
    *) echo "Usage: $0 <x64|arm64>" >&2; exit 2 ;;
esac

root="$(cd "$(dirname "$0")/../.." && pwd)"
dest="$root/electron-app/ffmpeg-linux/$arch"
file="jellyfin-ffmpeg_${JELLYFIN_FFMPEG_VERSION}_portable_${flavor}-gpl.tar.xz"
url="https://repo.jellyfin.org/files/ffmpeg/linux/${JELLYFIN_FFMPEG_VERSION%%.*}.x/${JELLYFIN_FFMPEG_VERSION}/${folder}/${file}"

sha256() {
    if command -v sha256sum >/dev/null 2>&1; then sha256sum "$1" | awk '{print $1}'; else shasum -a 256 "$1" | awk '{print $1}'; fi
}

# The GPL-3.0 text that travels with the binaries: https://www.gnu.org/licenses/gpl-3.0.txt, unchanged.
GPL3_TEXT="$root/electron-app/licenses/GPL-3.0.txt"
GPL3_SHA256="3972dc9744f6499f0f9b2dbf76696f2ae7ad8af9b23dde66d6af86c9dfb36986"
if [[ ! -f "$GPL3_TEXT" || "$(sha256 "$GPL3_TEXT")" != "$GPL3_SHA256" ]]; then
    echo "ERROR: $GPL3_TEXT is missing or is not gnu.org's GPL-3.0 text (SHA-256 $GPL3_SHA256)." >&2
    exit 1
fi

work="$(mktemp -d "${TMPDIR:-/tmp}/snacks-jellyfin-ffmpeg.XXXXXX")"
trap 'rm -rf "${work:?}"' EXIT

echo "[ffmpeg/$arch] Downloading $file (jellyfin-ffmpeg $JELLYFIN_FFMPEG_VERSION, Jellyfin's portable GPL build)..."
curl -fL --retry 3 --proto '=https' --tlsv1.2 -o "$work/$file" "$url"

actual="$(sha256 "$work/$file")"
if [[ "$actual" != "$expected" ]]; then
    echo "ERROR: $file has SHA-256 $actual, expected $expected (the pinned value). Not using it." >&2
    exit 1
fi
echo "[ffmpeg/$arch] SHA-256 verified: $actual"

mkdir "$work/x"
tar -xJf "$work/$file" -C "$work/x" --no-same-owner
for bin in ffmpeg ffprobe; do
    if [[ ! -f "$work/x/$bin" || -L "$work/x/$bin" ]]; then
        echo "ERROR: $file does not hold a regular $bin file at its top level." >&2
        exit 1
    fi
done

rm -rf "${dest:?}"
mkdir -p "$dest"
cp "$work/x/ffmpeg" "$work/x/ffprobe" "$dest/"
chmod 755 "$dest/ffmpeg" "$dest/ffprobe"
{
    echo "FFmpeg in this folder: jellyfin-ffmpeg $JELLYFIN_FFMPEG_VERSION, Jellyfin's portable build for $flavor (GPL edition)."
    echo "It is licensed under the GNU General Public License, version 3 or later (the licence text is LICENSE.txt beside"
    echo "this file). Its complete corresponding source code is"
    echo "available at https://github.com/jellyfin/jellyfin-ffmpeg/releases/tag/v$JELLYFIN_FFMPEG_VERSION"
    echo "(and https://github.com/jellyfin/jellyfin-ffmpeg/tree/v$JELLYFIN_FFMPEG_VERSION)."
    echo "Downloaded from $url"
    echo "SHA-256 of the downloaded archive: $expected"
} > "$dest/SOURCE.txt"
cp "$GPL3_TEXT" "$dest/LICENSE.txt"
echo "[ffmpeg/$arch] Staged in electron-app/ffmpeg-linux/$arch/ (download deleted)."

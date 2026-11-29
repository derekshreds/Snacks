#!/usr/bin/env bash
# Snacks - server release tarballs for the Docker image's in-container updater.
#
#   ./build-server-tarballs.sh [x64|arm64|all]        default: all
#
# Builds the same framework-dependent publish the image runs (dotnet publish, UseAppHost=false, plus manifest.json naming
# the version) and, per architecture, writes into dist-server/:
#   snacks-server-<version>-linux-<arch>.tar.gz             the app
#   snacks-server-<version>-linux-<arch>.manifest.json      version, arch, file, size, SHA-256 and what it needs from the
#                                                           image: imageLevel and jellyfin-ffmpeg (Snacks/Dockerfile's
#                                                           SNACKS_IMAGE_LEVEL and JELLYFIN_FFMPEG_VERSION), .NET major
#   snacks-server-<version>-linux-<arch>.manifest.json.sig  ECDSA P-256 / SHA-256 signature of the manifest
#
# The signature needs the owner's release key: its PEM in SNACKS_RELEASE_SIGNING_KEY, or a file named by
# SNACKS_RELEASE_SIGNING_KEY_FILE. Without one the tarballs are built unsigned, and containers refuse them. The key is
# only ever written to a private temporary file, used, and deleted; it is never printed. Containers trust the public key
# in Snacks/release-signing.pub (baked into the image); a key whose public half differs is reported loudly.
#
# Nothing is uploaded. Every Snacks release must carry these files next to the desktop packages.

set -euo pipefail
cd "$(dirname "$0")"
ROOT="$(pwd)"

ARCHES="${1:-all}"
[[ "$ARCHES" == "all" ]] && ARCHES="x64 arm64"
for a in $ARCHES; do
    case "$a" in x64|arm64) ;; *) echo "Usage: $0 [x64|arm64|all]" >&2; exit 2 ;; esac
done

VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Snacks/Snacks.csproj | head -n1)"
DOTNET_MAJOR="$(sed -n 's:.*<TargetFramework>net\([0-9]*\)\..*</TargetFramework>.*:\1:p' Snacks/Snacks.csproj | head -n1)"
IMAGE_LEVEL="$(sed -n 's/^ARG SNACKS_IMAGE_LEVEL=\([0-9]*\).*/\1/p' Snacks/Dockerfile | head -n1)"
JELLYFIN="$(sed -n 's/^ARG JELLYFIN_FFMPEG_VERSION=\(.*\)$/\1/p' Snacks/Dockerfile | head -n1)"
for v in VERSION DOTNET_MAJOR IMAGE_LEVEL JELLYFIN; do
    [[ -n "${!v}" ]] || { echo "ERROR: could not read $v from Snacks/Snacks.csproj or Snacks/Dockerfile" >&2; exit 1; }
done

OUT="$ROOT/dist-server"
WORK="$(mktemp -d "${TMPDIR:-/tmp}/snacks-server-tarballs.XXXXXX")"
trap 'rm -rf "${WORK:?}"' EXIT
mkdir -p "$OUT"

echo "[server] Publishing v$VERSION (framework-dependent, as the image does)..."
dotnet publish Snacks/Snacks.csproj -c Release -o "$WORK/app" -p:UseAppHost=false -nologo -v q
printf '{\n  "version": "%s"\n}\n' "$VERSION" > "$WORK/app/manifest.json"

# The signing key, if any, in a private file for the length of this script.
KEY=""
if [[ -n "${SNACKS_RELEASE_SIGNING_KEY:-}" ]]; then
    (umask 077; printf '%s\n' "$SNACKS_RELEASE_SIGNING_KEY" > "$WORK/release.key")
    KEY="$WORK/release.key"
elif [[ -n "${SNACKS_RELEASE_SIGNING_KEY_FILE:-}" ]]; then
    KEY="$SNACKS_RELEASE_SIGNING_KEY_FILE"
    [[ -r "$KEY" ]] || { echo "ERROR: SNACKS_RELEASE_SIGNING_KEY_FILE is not readable" >&2; exit 1; }
fi
if [[ -n "$KEY" ]]; then
    openssl ec -in "$KEY" -pubout -out "$WORK/release.pub" 2>/dev/null \
        || { echo "ERROR: the release signing key is not an EC private key (PEM)" >&2; exit 1; }
    if [[ -s Snacks/release-signing.pub ]] && ! cmp -s <(openssl ec -pubin -in Snacks/release-signing.pub -outform DER 2>/dev/null) \
                                                      <(openssl ec -pubin -in "$WORK/release.pub" -outform DER 2>/dev/null); then
        echo "WARNING: the signing key does not match Snacks/release-signing.pub: containers will refuse these tarballs." >&2
    fi
fi

sha256() { if command -v sha256sum >/dev/null 2>&1; then sha256sum "$1" | awk '{print $1}'; else shasum -a 256 "$1" | awk '{print $1}'; fi; }
filesize() { wc -c < "$1" | tr -d ' '; }

for arch in $ARCHES; do
    base="snacks-server-$VERSION-linux-$arch"
    echo "[server/$arch] $base.tar.gz"
    # Owner and group 0, no extended attributes: the same archive whoever builds it.
    tar -czf "$OUT/$base.tar.gz" --owner=0 --group=0 -C "$WORK/app" . 2>/dev/null \
        || COPYFILE_DISABLE=1 tar -czf "$OUT/$base.tar.gz" --uid 0 --gid 0 -C "$WORK/app" .
    printf '{\n  "version": "%s",\n  "arch": "%s",\n  "file": "%s",\n  "size": %s,\n  "sha256": "%s",\n  "requires": {\n    "imageLevel": %s,\n    "dotnetMajor": %s,\n    "jellyfinFfmpeg": "%s"\n  }\n}\n' \
        "$VERSION" "$arch" "$base.tar.gz" "$(filesize "$OUT/$base.tar.gz")" "$(sha256 "$OUT/$base.tar.gz")" \
        "$IMAGE_LEVEL" "$DOTNET_MAJOR" "$JELLYFIN" > "$OUT/$base.manifest.json"
    rm -f "$OUT/$base.manifest.json.sig"
    if [[ -n "$KEY" ]]; then
        openssl dgst -sha256 -sign "$KEY" -out "$OUT/$base.manifest.json.sig" "$OUT/$base.manifest.json"
        openssl dgst -sha256 -verify "$WORK/release.pub" -signature "$OUT/$base.manifest.json.sig" "$OUT/$base.manifest.json" >/dev/null \
            || { echo "ERROR: the signature does not verify" >&2; exit 1; }
        echo "[server/$arch] signed"
    else
        echo "[server/$arch] UNSIGNED (no SNACKS_RELEASE_SIGNING_KEY): containers will not install it"
    fi
done

echo
echo "  Done: dist-server/"
ls -1 "$OUT" | sed 's/^/    /'

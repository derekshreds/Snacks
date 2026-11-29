#!/usr/bin/env bash
# Snacks - build and push the DEV Docker tag only (Mac/Linux counterpart of build-and-export-dev.bat)
#
#   ./build-and-export-dev.sh            amd64 (what an x86 NAS runs, and what the .bat builds), pushed as :dev
#   ./build-and-export-dev.sh arm64      arm64 only
#   ./build-and-export-dev.sh all        amd64 + arm64 in one :dev tag
#
# Pushes ONLY derekshreds/snacks-docker:dev. Never touches :latest, :<version> or snacksweb tags
# (release images come from ./build-and-export.sh push). The build runs in the buildx builder "snacks-builder"
# (SNACKS_BUILDX_BUILDER overrides it), the same docker-container builder build-and-export.sh uses, and pushes
# straight from it, so no local image copy is made. Log in first with `docker login`.

set -euo pipefail
cd "$(dirname "$0")"

TAG="derekshreds/snacks-docker:dev"
BUILDER="${SNACKS_BUILDX_BUILDER:-snacks-builder}"
case "${1:-amd64}" in
    amd64) PLATFORMS="linux/amd64"; NEED_GB=6 ;;
    arm64) PLATFORMS="linux/arm64"; NEED_GB=6 ;;
    all)   PLATFORMS="linux/amd64,linux/arm64"; NEED_GB=10 ;;
    -h|--help) sed -n '2,12p' "$0"; exit 0 ;;
    *) echo "Usage: $0 [amd64|arm64|all]" >&2; exit 2 ;;
esac

echo
echo "  Snacks - Build and Push (DEV)"
echo "  ============================="
echo "  Tag:       $TAG"
echo "  Platforms: $PLATFORMS"
echo

# Docker Desktop's disk grows on the Mac a while after a build writes, so check the room before starting.
if [[ "$(uname -s)" == "Darwin" ]]; then
    # df -Pk works with both macOS's df and GNU coreutils' df (which has no -g).
    free_gb=$(df -Pk / 2>/dev/null | awk 'NR==2 {printf "%d", $4 / 1048576}')
    [[ -n "$free_gb" ]] || { echo "ERROR: could not read the free disk space." >&2; exit 1; }
    if (( free_gb < NEED_GB )); then
        echo "ERROR: only ${free_gb} GB free; building $PLATFORMS needs about ${NEED_GB} GB. Free some space first." >&2
        exit 1
    fi
fi

if ! docker buildx inspect "$BUILDER" >/dev/null 2>&1; then
    echo "Creating buildx builder '$BUILDER' (docker-container driver)..."
    docker buildx create --name "$BUILDER" --driver docker-container >/dev/null
fi
docker buildx inspect "$BUILDER" --bootstrap >/dev/null

echo "[1/1] Building and pushing $TAG ($PLATFORMS)..."
if ! docker buildx build --builder "$BUILDER" --platform "$PLATFORMS" \
        --tag "$TAG" --provenance=false --sbom=false \
        --push -f Snacks/Dockerfile .; then
    echo "ERROR: build or push failed. If it was the push, make sure you are logged in: docker login" >&2
    exit 1
fi

echo
echo "Done! To test on your NAS, update your compose to use:"
echo "  image: $TAG"
echo

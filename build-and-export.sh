#!/usr/bin/env bash
# Snacks - multi-arch Docker image (linux/amd64 + linux/arm64)
#
#   ./build-and-export.sh            Step 1: build both architectures (nothing is pushed).
#   ./build-and-export.sh load       Step 1 for this machine's architecture only, loaded as
#                                    derekshreds/snacks-docker:local (SNACKS_LOCAL_TAG) for a test run.
#   ./build-and-export.sh push       Step 2 (PUSHES): publish both architectures to Docker Hub as
#                                    derekshreds/snacks-docker and derekshreds/snacksweb, tags
#                                    :latest and :<version>. Asks for confirmation first.
#
# The build runs in the buildx builder "snacks-builder" (SNACKS_BUILDX_BUILDER overrides it), a
# docker-container builder as multi-platform builds need, created on first use. Step 2 reuses
# Step 1's cache, so it only uploads.
# Mirrors build-and-export.bat.

set -euo pipefail
cd "$(dirname "$0")"

VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Snacks/Snacks.csproj | head -n1)"
PLATFORMS="linux/amd64,linux/arm64"
BUILDER="${SNACKS_BUILDX_BUILDER:-snacks-builder}"
LOCAL_TAG="${SNACKS_LOCAL_TAG:-derekshreds/snacks-docker:local}"
REPOS=(derekshreds/snacks-docker derekshreds/snacksweb)
STEP="${1:-build}"

if [[ -z "$VERSION" ]]; then
    echo "ERROR: could not read <Version> from Snacks/Snacks.csproj" >&2
    exit 1
fi

tags=()
for repo in "${REPOS[@]}"; do
    tags+=(--tag "$repo:latest" --tag "$repo:$VERSION")
done

ensure_builder() {
    if ! docker buildx inspect "$BUILDER" >/dev/null 2>&1; then
        echo "Creating buildx builder '$BUILDER' (docker-container driver)..."
        docker buildx create --name "$BUILDER" --driver docker-container >/dev/null
    fi
    docker buildx inspect "$BUILDER" --bootstrap >/dev/null
}

echo
echo "  Snacks Docker image v$VERSION"
echo "  ==============================="
echo

case "$STEP" in
    build)
        ensure_builder
        echo "[Step 1] Building $PLATFORMS (cache only, nothing is pushed)..."
        docker buildx build --builder "$BUILDER" --platform "$PLATFORMS" \
            "${tags[@]}" --provenance=false --sbom=false \
            --output type=cacheonly -f Snacks/Dockerfile .
        echo
        echo "Build complete for $PLATFORMS."
        echo
        echo "  Step 2 (publishes to Docker Hub — run it yourself when ready):"
        echo "    ./build-and-export.sh push"
        echo
        ;;

    load)
        ensure_builder
        native="linux/$(docker version --format '{{.Server.Arch}}')"
        echo "[Step 1, local] Building $native and loading it as $LOCAL_TAG..."
        docker buildx build --builder "$BUILDER" --platform "$native" \
            --tag "$LOCAL_TAG" --provenance=false --sbom=false \
            --load -f Snacks/Dockerfile .
        echo
        echo "Loaded $LOCAL_TAG ($native)."
        echo
        ;;

    push)
        echo "  Step 2 PUSHES $PLATFORMS to Docker Hub with these tags:"
        for repo in "${REPOS[@]}"; do
            echo "    $repo:latest"
            echo "    $repo:$VERSION"
        done
        echo
        read -r -p "  Type PUSH to continue, anything else to abort: " confirm
        if [[ "$confirm" != "PUSH" ]]; then
            echo "Aborted."
            exit 1
        fi
        ensure_builder
        docker buildx build --builder "$BUILDER" --platform "$PLATFORMS" \
            "${tags[@]}" --provenance=false --sbom=false \
            --push -f Snacks/Dockerfile .
        echo
        echo "Pushed. Verify with: docker buildx imagetools inspect derekshreds/snacks-docker:$VERSION"
        echo
        ;;

    *)
        echo "Usage: $0 [build|load|push]" >&2
        exit 2
        ;;
esac

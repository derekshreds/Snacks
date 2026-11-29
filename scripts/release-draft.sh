#!/usr/bin/env bash
# The one draft-release rule, for build-release.sh --publish and the Release workflow (build-release.bat mirrors it):
#
#   scripts/release-draft.sh <file>...
#
#   - The version comes from Snacks/Snacks.csproj; the tag is v<version>; the notes are release-notes/v<version>.md.
#   - A published release for that tag: stop, change nothing.
#   - No release yet: create a DRAFT titled "Snacks <version>" with those notes (RELEASE_TARGET, if set, is the commit
#     the draft points at; the tag itself is made only when someone publishes the draft).
#   - A draft already: refresh its notes from the file.
#   - Then upload the files, replacing ones of the same name (--clobber).
# So the Mac, the Windows PC and the workflow can run in any order and leave one complete draft with current notes.
# It runs gh as whoever is signed in to gh: only the owner runs it.

set -euo pipefail
cd "$(dirname "$0")/.."

(( $# > 0 )) || { echo "Usage: $0 <file>..." >&2; exit 2; }
for f in "$@"; do [[ -f "$f" ]] || { echo "Not a file: $f" >&2; exit 2; }; done

VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Snacks/Snacks.csproj | head -n1)"
TAG="v$VERSION"
NOTES="release-notes/$TAG.md"

state="$(gh release view "$TAG" --json isDraft --jq '.isDraft' 2>/dev/null || echo none)"
case "$state" in
    false)
        echo "$TAG is already published: nothing was changed." >&2
        exit 1
        ;;
    none)
        args=(release create "$TAG" --draft --title "Snacks $VERSION")
        [[ -n "${RELEASE_TARGET:-}" ]] && args+=(--target "$RELEASE_TARGET")
        if [[ -f "$NOTES" ]]; then args+=(--notes-file "$NOTES"); else args+=(--notes ""); echo "warning: $NOTES is missing: the draft has no notes" >&2; fi
        gh "${args[@]}"
        echo "Created the draft $TAG."
        ;;
    true)
        if [[ -f "$NOTES" ]]; then gh release edit "$TAG" --notes-file "$NOTES"; echo "Refreshed the notes of the draft $TAG."
        else echo "warning: $NOTES is missing: the draft keeps its notes" >&2; fi
        ;;
    *)
        echo "Unexpected answer about $TAG: $state" >&2
        exit 1
        ;;
esac

gh release upload "$TAG" "$@" --clobber
echo "Uploaded $# file(s) to the draft $TAG (it stays a draft until you publish it on GitHub)."

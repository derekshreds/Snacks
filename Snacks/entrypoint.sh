#!/bin/bash
# Snacks container entrypoint: a small supervisor that stays PID 1.
#
# When PUID/PGID are set, the app runs as a non-root user owning /app/work at those IDs — this lets the container match
# the NAS owner so files written to a shared mount have the correct uid/gid (vital for SMB/NFS shares where Snacks isn't
# the only writer). When PUID is unset, the app runs as root — the original behavior, preserved so existing deployments
# don't change semantics on upgrade.
#
# It runs the newer of the image's own app (/app) and an update the app downloaded into /app/work/app/<version>/
# (supervisor-lib.sh). The app's exit code 75 means "an update is installed: start the newest version"; a freshly
# installed version that does not answer /api/health within SNACKS_UPDATE_HEALTH_TIMEOUT seconds (default 240), or exits
# first, is marked bad and the previous one runs. Any other exit ends the container as before. SIGTERM and SIGINT
# (docker stop) are passed to the app, which shuts down gracefully. SNACKS_CONTAINER_UPDATES=false runs the image's app
# only.

set -u
# shellcheck source=supervisor-lib.sh
source /usr/local/lib/snacks/supervisor-lib.sh

IMAGE_DIR=/app
APP_ROOT="${SNACKS_WORK_DIR:-/app/work}/app"
HEALTH_TIMEOUT="${SNACKS_UPDATE_HEALTH_TIMEOUT:-240}"
IGNORE_DOWNLOADS=0
case "${SNACKS_CONTAINER_UPDATES:-}" in false|FALSE|0|off|no) IGNORE_DOWNLOADS=1 ;; esac
# Tells the app that this supervisor runs it (its updater stays off under an older entrypoint).
export SNACKS_SUPERVISOR=1

RUN_AS=()
if [[ -n "${PUID:-}" ]]; then
    if ! id -u snacks >/dev/null 2>&1; then
        echo "snacks user is missing from the image; falling back to root"
    else
        usermod  -o -u "${PUID}" snacks
        if [[ -n "${PGID:-}" ]]; then
            groupmod -o -g "${PGID}" snacks
        fi

        # The render group's GID varies across NAS distributions (Synology,
        # QNAP, Unraid all assign different IDs). If /dev/dri is mounted in,
        # add the snacks user to whatever group actually owns each render node
        # so hardware acceleration keeps working without dropping back to root.
        # Walk every renderD* — on hybrid GPU laptops (e.g. Pop!_OS hybrid mode)
        # the iGPU and dGPU live on different nodes (renderD128, renderD129) and
        # may belong to different groups; the previous renderD128-only check
        # silently locked us out of the iGPU when it landed on renderD129.
        # Rockchip MPP (arm64) also needs its codec, RGA and DMA-heap nodes.
        if compgen -G "/dev/dri/renderD*" >/dev/null || [[ -e /dev/mpp_service ]]; then
            for node in /dev/dri/renderD* /dev/mpp_service /dev/rga /dev/dma_heap/*; do
                [[ -e "${node}" ]] || continue
                DRI_GID="$(stat -c '%g' "${node}")"
                [[ -z "${DRI_GID}" ]] && continue
                if ! id -G snacks | tr ' ' '\n' | grep -qx "${DRI_GID}"; then
                    if ! getent group "${DRI_GID}" >/dev/null 2>&1; then
                        # -o allows duplicate GIDs across nodes that share a group.
                        groupadd -g "${DRI_GID}" -o "snacks-render-${DRI_GID}" 2>/dev/null || true
                    fi
                    usermod -aG "${DRI_GID}" snacks
                fi
            done
        fi

        # Limit the chown to Snacks-managed paths under /app/work (the app folder included). The "uploads"
        # and "output" subdirs are documented bind-mount targets for user media
        # libraries (often NFS/SMB); recursing into a large external share hangs
        # startup or trips the OOM killer, and the NAS export already enforces
        # its own ownership. Set SNACKS_DISABLE_CHOWN=true to skip entirely.
        mkdir -p "${APP_ROOT}" 2>/dev/null || true
        if [[ "${SNACKS_DISABLE_CHOWN:-}" != "true" && "${SNACKS_DISABLE_CHOWN:-}" != "TRUE" && "${SNACKS_DISABLE_CHOWN:-}" != "1" ]]; then
            chown snacks:snacks /app/work 2>/dev/null || true
            shopt -s nullglob dotglob
            for entry in /app/work/*; do
                case "$(basename "${entry}")" in
                    uploads|output) continue ;;
                esac
                chown -R snacks:snacks "${entry}" 2>/dev/null || true
            done
            shopt -u nullglob dotglob
        fi
        RUN_AS=(gosu snacks)
    fi
fi
mkdir -p "${APP_ROOT}" 2>/dev/null || true

child=0
stopping=0
forward() {
    stopping=1
    if (( child > 0 )); then kill -"$1" "$child" 2>/dev/null; fi
}
trap 'forward TERM' TERM
trap 'forward INT' INT


# Waits for the app to exit, also across signals that interrupt `wait`; leaves its exit code in $code.
wait_child() {
    code=0
    while true; do
        wait "$child"; code=$?
        kill -0 "$child" 2>/dev/null || break
    done
    child=0
}

HEALTH_URL="$(health_url "${ASPNETCORE_URLS:-}")"
image_ver="$(manifest_version "$IMAGE_DIR")"
last_ver=""

while true; do
    { read -r dir; read -r ver; read -r kind; } < <(choose_app "$IMAGE_DIR" "$APP_ROOT" "$IGNORE_DOWNLOADS")
    [[ "$IGNORE_DOWNLOADS" == "1" ]] || cleanup_downloads "$APP_ROOT" "${image_ver:-0.0.0}" "$ver"
    pending=0
    [[ "$kind" == "download" && -e "$dir/pending" ]] && pending=1
    label="$kind"; (( pending )) && label="$kind, just installed"
    echo "Snacks supervisor: starting v${ver} (${label})"

    ( cd "$dir" && exec ${RUN_AS[@]+"${RUN_AS[@]}"} dotnet Snacks.dll ) &
    child=$!

    if (( pending )); then
        health_wait "$HEALTH_URL" "$child" "$HEALTH_TIMEOUT"; result=$?
        if (( stopping )); then
            # docker stop while it started: not its fault — it stays pending and is tried again next start.
            wait_child
            exit "$code"
        fi
        if [[ "$(rollback_decision "$result")" == "good" ]]; then
            rm -f "$dir/pending"; : > "$dir/good"
            [[ "$IGNORE_DOWNLOADS" == "1" ]] || cleanup_downloads "$APP_ROOT" "${image_ver:-0.0.0}" "$ver"
            write_state "$APP_ROOT" updated "$ver" "${last_ver:-$image_ver}"
            echo "Snacks supervisor: v${ver} is healthy and stays"
        else
            echo "Snacks supervisor: v${ver} did not become healthy — marking it bad and going back"
            kill -TERM "$child" 2>/dev/null
            for _ in $(seq 1 30); do kill -0 "$child" 2>/dev/null || break; sleep 1; done
            kill -KILL "$child" 2>/dev/null
            wait "$child" 2>/dev/null
            child=0
            rm -f "$dir/pending"; : > "$dir/bad"
            { read -r _; read -r back_ver; read -r _; } < <(choose_app "$IMAGE_DIR" "$APP_ROOT" "$IGNORE_DOWNLOADS")
            write_state "$APP_ROOT" rolled-back "$back_ver" "$ver"
            continue
        fi
    fi

    wait_child
    last_ver="$ver"
    (( stopping )) && exit "$code"
    if [[ "$code" == "$SNACKS_RESTART_CODE" ]]; then
        echo "Snacks supervisor: the app asked for a restart into its update"
        continue
    fi
    exit "$code"
done

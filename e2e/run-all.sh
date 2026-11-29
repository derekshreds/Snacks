#!/usr/bin/env bash
# Runs the end-to-end scenarios one after another (default 02, 03, 04, 05, 07, then 06, the longest), prints a summary
# table and exits non-zero when any scenario failed. Every scenario still runs after a failure, so the table always has
# a row for each; STOP_ON_FAIL=1 stops at the first one instead.
#
# Usage:  ./e2e/run-all.sh
#         SCENARIOS="05 07" ./e2e/run-all.sh            # a subset; 01 (the memory soak) runs only when named
#         SNACKS_E2E_REBUILD=1 ./e2e/run-all.sh         # publish afresh once, before any scenario runs
#         PORT_05=7031 PORT_07=7071 ./e2e/run-all.sh    # move a scenario's ports
#
# Ports (defaults are the scenarios' own; each scenario refuses a port that is already in use):
#   01 PORT_01 (6791) · 02 MPORT_02 N1PORT_02 N2PORT_02 (6801–6803) · 03 PORT_03 (6811) · 04 PORT_04 (6821)
#   05 PORT_05 (6931) · 06 MPORT_06 HWPORT_06 SWPORT_06 (6851–6853) · 07 PORT_07 (6971)
# Everything else a scenario reads (COUNT, DURATION, MODES, E2E_PLAYER, FFMPEG_PATH/FFPROBE_PATH, SNACKS_PLAYER_DIR …)
# passes through unchanged; a per-scenario port is given to its scenario only, never exported to the others.
#
# Output: e2e/.runs/run-all-<timestamp>/ holds one log per scenario and summary.txt (also printed). Each scenario keeps
# its own run folder under e2e/.runs/ as before.
set -uo pipefail

E2E_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$E2E_ROOT/.." && pwd)"
SCENARIOS="${SCENARIOS:-02 03 04 05 07 06}"
STOP_ON_FAIL="${STOP_ON_FAIL:-0}"
OUT="$E2E_ROOT/.runs/run-all-$(date +%Y%m%d-%H%M%S)"
mkdir -p "$OUT"
SUMMARY="$OUT/summary.txt"

load1() { uptime | sed -E 's/.*load averages?: *([0-9.,]+).*/\1/' | tr -d ','; }

# script_of NN — the scenario script for a number.
script_of() {
    local match=("$E2E_ROOT"/scenarios/"$1"-*.sh)
    [[ -f "${match[0]}" ]] && echo "${match[0]}"
}

# ports_of NN — VAR=value pairs for that scenario's own port variables (only those the caller set).
ports_of() {
    local pairs=() name value
    case "$1" in
        01|03|04|05|07) for name in PORT; do value="$(eval "echo \"\${${name}_$1:-}\"")"; [[ -n "$value" ]] && pairs+=("$name=$value"); done ;;
        02) for name in MPORT N1PORT N2PORT; do value="$(eval "echo \"\${${name}_02:-}\"")"; [[ -n "$value" ]] && pairs+=("$name=$value"); done ;;
        06) for name in MPORT HWPORT SWPORT; do value="$(eval "echo \"\${${name}_06:-}\"")"; [[ -n "$value" ]] && pairs+=("$name=$value"); done ;;
    esac
    echo "${pairs[*]:-}"
}

fmt_secs() { printf '%dm%02ds' $(($1 / 60)) $(($1 % 60)); }

# A publish asked for runs here, once, before any scenario: a scenario stops at its own checks (a busy port, a missing
# tool) before it publishes, and the scenarios after it would then pass against the previous e2e/.build. Without the
# switch the first scenario publishes only when e2e/.build is missing (lib.sh build_app), as when run alone.
if [[ "${SNACKS_E2E_REBUILD:-0}" == 1 ]]; then
    t0=$(date +%s)
    echo "[run-all] publishing Snacks → $E2E_ROOT/.build (log: $OUT/publish.log)"
    if ! dotnet publish "$REPO_ROOT/Snacks/Snacks.csproj" -c Release -o "$E2E_ROOT/.build" -v q >"$OUT/publish.log" 2>&1; then
        echo "[run-all] FAIL: the publish failed, no scenario ran (see $OUT/publish.log)" | tee "$SUMMARY"
        exit 1
    fi
    echo "[run-all] published in $(( $(date +%s) - t0 ))s" | tee "$SUMMARY"
fi

printf '%-4s %-26s %-6s %-8s %-15s %s\n' "#" "scenario" "result" "time" "load 1m" "last line" | tee -a "$SUMMARY"
failed=0
for n in $SCENARIOS; do
    script="$(script_of "$n")"
    if [[ -z "$script" ]]; then
        printf '%-4s %-26s %-6s\n' "$n" "(no such scenario)" "FAIL" | tee -a "$SUMMARY"
        failed=$((failed + 1)); continue
    fi
    name="$(basename "$script" .sh)"
    log="$OUT/$name.log"
    # Unset every per-scenario port variable for the child, then give it its own (as the names its script reads).
    env_args=(-u PORT -u MPORT -u N1PORT -u N2PORT -u HWPORT -u SWPORT SNACKS_E2E_REBUILD=0)    # published above (or by the first that needs it)
    for pair in $(ports_of "$n"); do env_args+=("$pair"); done
    l0="$(load1)"; t0=$(date +%s)
    echo "[run-all] $name started $(date +%H:%M:%S) (load $l0) → $log"
    env "${env_args[@]}" bash "$script" >"$log" 2>&1
    code=$?
    t1=$(date +%s); l1="$(load1)"
    result=PASS; (( code == 0 )) || { result=FAIL; failed=$((failed + 1)); }
    last="$(grep -E '^=== (PASS|FAIL)|^(FATAL|ASSERT FAILED)' "$log" | tail -1 | cut -c1-110)"
    [[ -n "$last" ]] || last="$(tail -1 "$log" | cut -c1-110)"
    printf '%-4s %-26s %-6s %-8s %-15s %s\n' "$n" "$name" "$result" "$(fmt_secs $((t1 - t0)))" "$l0 → $l1" "$last" | tee -a "$SUMMARY"
    if [[ "$result" == FAIL && "$STOP_ON_FAIL" == 1 ]]; then
        echo "[run-all] stopping after the first failure (STOP_ON_FAIL=1)" | tee -a "$SUMMARY"
        break
    fi
done

echo "[run-all] $failed failed; logs in $OUT" | tee -a "$SUMMARY"
(( failed == 0 ))

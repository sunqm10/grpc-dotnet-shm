#!/usr/bin/env bash
# Runs the full gRFC G3 matrix on this machine: ringbench, then the official
# harness, each over the default and equal arms, into
#   out/g3/<os>/{ringbench,official}/{default,equal}/results.json
# The same command works on Windows (Git Bash) and Linux. Every block resumes
# from its results file, so an interrupted run is continued by running the
# command again.
#
#   bash benchmark-shm/run_g3_matrix.sh [--dotnet PATH] [--os-label NAME] [--shm-profile NAME]
#                                       [--host-note TEXT] [--smoke]
#
# --shm-profile picks an SHM preset from benchmark-shm/shm_profiles.json:
#   default   library defaults: eventfd wake on Linux, named events on Windows,
#             no spin; the full matrix
#   futex     Linux only: the futex wake fallback (SHM_EVENTFD_WAKE=0),
#             c1/c10/c100 x 1 B-64 KiB, for comparison
#   spin      Linux only: futex wake + adaptive pre-wait spin, same cells, for
#             comparison (not comparable cell by cell with Go's spin preset)
#   frame16k  16 KiB DATA frames (outside the SHM/H2-1 profile), what-if
# The script sets exactly that preset's SHM_* variables, measures the cells it
# lists, and writes to
#   out/g3/<os>/profile-<name>/...   (default keeps out/g3/<os>/...)
# Every results file records the preset as shm_profile. Any SHM_* variable
# already set in the caller's environment is refused, as before. Presets are
# gated on the OS this script detects, not on --os-label (which only names
# the output directory).
#
# --dotnet is resolved to an absolute executable before anything else (a
# relative path would otherwise break the official suite, which starts the
# apps from their own directories); a non-executable path is refused.
#
# --host-note is free text about the host (e.g. "Azure Standard_D16as_v5,
# dedicated, nothing else running"), recorded as host_note by both suites.
#
# --smoke runs a few-minute check of the same path instead of the matrix: the
# preset's first payload, concurrency 1 and 10, 1 s warmup, 2 s, one
# repetition, into out/g3-smoke/<os>/... Not data.
#
# Host quiescence (benchmark-shm/g3_host.py has the rules). Before the first
# block of a preset and before every block, with none of our benchmark
# processes running, a 3 s idle baseline of machine CPU is taken; while the
# host is not quiet (more than 0.5 busy cores, more than 1 % steal, or a
# benchmark process running) the script waits, re-sampling, for at most
# 600 s (60 s with --smoke), then measures anyway and flags the block.
# Then the anchor cell (ringbench, equal arm, UDS unary 1 B c1 multiplexed,
# 2 s warmup + 10 s) runs; the preset's first successful anchor is the
# reference, and every block records its drift from it. Baseline, anchor and
# block files: <out>/blocks/. Each block's item is passed to the suite
# (--matrix-block-info / --block-info), which stores it in its file's
# blocks[] and flags every repetition measured in a drifting, timed-out or
# otherwise loaded block. A block whose cells are all already measured is
# skipped without baseline or anchor.
#
# The two arms ALTERNATE in blocks of one (model, workload, payload) group -
# four concurrency levels x two transports, about 15 minutes - instead of each
# arm running for hours on its own. Small-message SHM latency drifts with the
# time of day on a development machine; with arms hours apart that drift was
# mistaken for a difference between arms (identical SHM configurations came
# out 20-50 % apart). Alternating gives both arms the same machine. The order
# also flips every block so neither arm always goes first. The arms cannot
# share one client process: SocketsHttpHandler's flow-control settings are
# process-wide.
#
# The installed .NET runtimes are checked before every block; if they change
# (an update mid-run), the run stops instead of mixing runtimes in one file.
set -euo pipefail

DOTNET=dotnet
case "$(uname -s)" in
  Linux*) HOST_OS=linux ;;
  MINGW*|MSYS*|CYGWIN*) HOST_OS=windows ;;
  *) HOST_OS=other ;;
esac
OS_LABEL=$HOST_OS
PROFILE=default
SMOKE=0
HOST_NOTE=""
while [ $# -gt 0 ]; do
  case "$1" in
    --dotnet) DOTNET=$2; shift 2 ;;
    --os-label) OS_LABEL=$2; shift 2 ;;
    --shm-profile) PROFILE=$2; shift 2 ;;
    --host-note) HOST_NOTE=$2; shift 2 ;;
    --smoke) SMOKE=1; shift ;;
    *) echo "unknown argument $1" >&2; exit 2 ;;
  esac
done

# Resolve --dotnet to an absolute executable path BEFORE changing directory.
if [[ "$DOTNET" == */* || "$DOTNET" == *\\* ]]; then
  DOTNET_DIR=$(cd "$(dirname "$DOTNET")" 2>/dev/null && pwd) \
    || { echo "--dotnet $DOTNET: directory not found" >&2; exit 2; }
  DOTNET="$DOTNET_DIR/$(basename "$DOTNET")"
else
  DOTNET_ON_PATH=$(command -v "$DOTNET") || { echo "--dotnet: '$DOTNET' not found on PATH" >&2; exit 2; }
  DOTNET=$DOTNET_ON_PATH
fi
if [ ! -f "$DOTNET" ] && [ -f "$DOTNET.exe" ]; then DOTNET="$DOTNET.exe"; fi
[ -f "$DOTNET" ] && [ -x "$DOTNET" ] || { echo "--dotnet $DOTNET is not an executable file" >&2; exit 2; }

# python3 on Linux; on Windows "python3" may be the Store stub, so test it.
PY=python3
"$PY" -c "import sys" >/dev/null 2>&1 || PY=python

ROOT=$(cd "$(dirname "$0")/.." && pwd)
cd "$ROOT"
if [ -n "$(git status --porcelain --untracked-files=no)" ]; then
  echo "refusing to measure on a dirty tree" >&2; git status --short >&2; exit 2
fi
if env | grep -q '^SHM_'; then
  echo "refusing to measure with SHM_* variables set (use --shm-profile)" >&2; env | grep '^SHM_' >&2; exit 2
fi
# The preset: its environment, cells and OS (benchmark-shm/shm_profiles.json).
preset() {  # field -> shell words
  "$PY" -I - "$PROFILE" "$1" "$HOST_OS" <<'PYEOF'
import json, sys
name, field, host_os = sys.argv[1], sys.argv[2], sys.argv[3]
profiles = {k: v for k, v in json.load(open("benchmark-shm/shm_profiles.json")).items() if not k.startswith("_")}
if name not in profiles:
    sys.exit(f"unknown SHM profile '{name}' (known: {', '.join(profiles)})")
p = profiles[name]
if field == "env":
    print(" ".join(f"{k}={v}" for k, v in p["env"].items()))
elif field in ("concurrency", "payloads", "os"):
    print(" ".join(str(x) for x in p.get(field, [])))
elif field == "in_profile":
    print("yes" if p["in_shm_h2_profile"] else "no")
elif field == "wake":
    print((p.get("wake_mechanism") or {}).get(host_os, "unknown"))
PYEOF
}
PRESET_ENV=$(preset env) || exit 2
PRESET_OS=$(preset os)
# Gate on the OS detected above, never on the output label.
if [ -n "$PRESET_OS" ] && ! echo " $PRESET_OS " | grep -q " $HOST_OS "; then
  echo "SHM profile $PROFILE runs on $PRESET_OS only, not $HOST_OS" >&2; exit 2
fi
for kv in $PRESET_ENV; do export "${kv?}"; done
COMMIT=$(git rev-parse HEAD)
OUT=benchmark-shm/out/g3/$OS_LABEL
[ "$SMOKE" = 1 ] && OUT=benchmark-shm/out/g3-smoke/$OS_LABEL
[ "$PROFILE" = default ] || OUT=$OUT/profile-$PROFILE
BLK=$OUT/blocks
mkdir -p "$BLK"
echo "SHM profile $PROFILE: ${PRESET_ENV:-no SHM_* variables}; wake $(preset wake) on $HOST_OS"
[ "$(preset in_profile)" = yes ] || echo "NOTE: SHM profile $PROFILE is OUTSIDE the gRFC SHM/H2-1 profile"
RUNTIMES=$("$DOTNET" --list-runtimes)
echo "commit $COMMIT -> $OUT"
echo "dotnet $DOTNET; host kind $("$PY" -I benchmark-shm/g3_host.py host-kind); note: ${HOST_NOTE:-(none)}"
echo "$RUNTIMES" | grep -E "NETCore.App 10\.|AspNetCore.App 10\."

# Build, and prove the binaries are fresh: a build can exit 0 without
# producing them (seen when a targeting pack was missing).
STAMP=$(mktemp); sleep 1
for p in benchmark-shm/ringbench/RingBench.csproj \
         perf/benchmarkapps/GrpcAspNetCoreServer/GrpcAspNetCoreServer.csproj \
         perf/benchmarkapps/GrpcClient/GrpcClient.csproj; do
  "$DOTNET" build "$p" -c Release --no-restore --no-incremental -v q --nologo -p:NuGetAudit=false > "$STAMP.log" 2>&1 \
    || { echo "build failed: $p" >&2; cat "$STAMP.log" >&2; exit 1; }
  if grep -q " error " "$STAMP.log"; then echo "build reported errors: $p" >&2; grep " error " "$STAMP.log" >&2; exit 1; fi
done
for dll in benchmark-shm/ringbench/bin/Release/net10.0/RingBench.dll \
           perf/benchmarkapps/GrpcAspNetCoreServer/bin/Release/net10.0/GrpcAspNetCoreServer.dll \
           perf/benchmarkapps/GrpcClient/bin/Release/net10.0/GrpcClient.dll; do
  [ "$dll" -nt "$STAMP" ] || { echo "stale binary after build: $dll" >&2; exit 1; }
done

check_runtimes() {
  if [ "$("$DOTNET" --list-runtimes)" != "$RUNTIMES" ]; then
    echo "STOP: the installed .NET runtimes changed during the run ($(date -u +%FT%TZ))" >&2
    "$DOTNET" --list-runtimes >&2
    exit 4
  fi
}

RB=benchmark-shm/ringbench/bin/Release/net10.0/RingBench.dll
PAYLOADS=$(preset payloads); PAYLOADS=${PAYLOADS:-1 1024 16384 65536 262144 1048576 4194304}
CONCURRENCY=$(preset concurrency); CONCURRENCY=${CONCURRENCY:-1 10 100 1000}
RB_SHORT=(); OFF_SHORT=()
MAX_WAIT=600
ANCHOR_TIMES=(--matrix-warmup-s 2 --matrix-duration-s 10 --matrix-reps 1)
if [ "$SMOKE" = 1 ]; then
  PAYLOADS=${PAYLOADS%% *}; CONCURRENCY="1 10"
  RB_SHORT=(--matrix-warmup-s 1 --matrix-duration-s 2 --matrix-reps 1)
  OFF_SHORT=(--warmup 1 --duration 2 --reps 1)
  MAX_WAIT=60
  ANCHOR_TIMES=(--matrix-warmup-s 1 --matrix-duration-s 2 --matrix-reps 1)
fi
CONC_CSV=$(echo $CONCURRENCY | tr ' ' ',')
# A hard cap for one anchor run when coreutils timeout exists (ringbench
# bounds itself too: cell start retried once, 3 x (warmup + duration) + 120 s).
TIMEOUT=(); command -v timeout >/dev/null 2>&1 && TIMEOUT=(timeout 900)

# Quiet-host wait (bounded by MAX_WAIT) and a 3 s idle baseline into $1.
baseline() {
  "$PY" -I benchmark-shm/g3_host.py baseline --out "$1" --max-wait-s "$MAX_WAIT" \
    || echo "  baseline failed (recorded as null)"
}

# The anchor cell into $1 (a small ringbench results file).
anchor() {
  ${TIMEOUT[@]+"${TIMEOUT[@]}"} "$DOTNET" "$RB" --matrix --matrix-arm equal --shm-profile "$PROFILE" \
    --matrix-transports uds --matrix-models multiplexed --matrix-workloads unary \
    --matrix-payloads 1 --matrix-concurrency 1 "${ANCHOR_TIMES[@]}" \
    --host-note "$HOST_NOTE" --matrix-out "$1" < /dev/null >> "$BLK/anchor.log" 2>&1 \
    || echo "  anchor exited $? (see $BLK/anchor.log)"
}

# The preset's reference anchor: its first successful anchor (kept on resume).
if [ ! -f "$BLK/anchor-reference.json" ]; then
  echo "$(date -u +%FT%TZ) reference anchor"
  baseline "$BLK/baseline-reference.json"
  anchor "$BLK/anchor-reference-try.json"
  "$PY" -I - "$BLK" <<'PYEOF' || true
import json, shutil, sys
blk = sys.argv[1]
try:
    runs = json.load(open(f"{blk}/anchor-reference-try.json")).get("runs", [])
except (OSError, ValueError):
    runs = []
if runs:
    shutil.copyfile(f"{blk}/anchor-reference-try.json", f"{blk}/anchor-reference.json")
    print(f"  reference anchor p50 {runs[0]['latency_us']['p50']} us")
else:
    print("  reference anchor failed; the first successful block anchor becomes the reference")
PYEOF
fi

BLOCK_N=$( (ls "$BLK"/block-*.json 2>/dev/null || true) | wc -l)
BLOCK_N=$((BLOCK_N + 0))

run_block() {  # suite arm model workload payload
  local suite=$1 arm=$2 model=$3 workload=$4 payload=$5 dir="$OUT/$1/$2"
  mkdir -p "$dir"
  local todo=0
  "$PY" -I benchmark-shm/g3_host.py todo "$dir/results.json" --model "$model" --workload "$workload" \
    --payload "$payload" --concurrency "$CONC_CSV" || todo=$?
  [ "$todo" -eq 1 ] && return 0   # every cell of this block is already measured
  check_runtimes
  BLOCK_N=$((BLOCK_N + 1))
  local n=$BLOCK_N info="$BLK/block-$BLOCK_N.json"
  echo "$(date -u +%FT%TZ) block $n: $suite $arm $model $workload ${payload}B"
  baseline "$BLK/baseline-$n.json"
  anchor "$BLK/anchor-$n.json"
  "$PY" -I benchmark-shm/g3_host.py block --n "$n" --baseline "$BLK/baseline-$n.json" \
    --anchor "$BLK/anchor-$n.json" --reference "$BLK/anchor-reference.json" --out "$info" \
    || echo "  block info failed"
  if [ "$suite" = ringbench ]; then
    "$DOTNET" "$RB" --matrix --matrix-arm "$arm" --matrix-resume --shm-profile "$PROFILE" \
      --matrix-models "$model" --matrix-workloads "$workload" --matrix-payloads "$payload" \
      --matrix-concurrency "$CONC_CSV" ${RB_SHORT[@]+"${RB_SHORT[@]}"} \
      --host-note "$HOST_NOTE" --matrix-block-info "$info" \
      --matrix-out "$dir/results.json" < /dev/null >> "$dir/run.log" 2>&1 \
      || echo "  ringbench $arm exited $? (see $dir/run.log)"
  else
    (cd benchmark-shm && "$PY" -I run_official_harness.py --dotnet "$DOTNET" --arm "$arm" \
       --shm-profile "$PROFILE" --concurrency "$CONC_CSV" ${OFF_SHORT[@]+"${OFF_SHORT[@]}"} \
       --models "$model" --workloads "$workload" --payloads "$payload" \
       --host-note "$HOST_NOTE" --block-info "../$info" \
       --out "../$dir/results.json") < /dev/null >> "$dir/run.log" 2>&1 \
      || echo "  official $arm exited $? (see $dir/run.log)"
  fi
}

for suite in ringbench official; do
  echo "=== $suite  $(date -u +%FT%TZ)"
  flip=0
  for model in multiplexed clients; do
    for workload in unary streaming; do
      for payload in $PAYLOADS; do
        if [ $flip -eq 0 ]; then arms="default equal"; else arms="equal default"; fi
        flip=$((1 - flip))
        for arm in $arms; do run_block "$suite" "$arm" "$model" "$workload" "$payload"; done
      done
    done
  done
done

echo "=== done $(date -u +%FT%TZ)"
for suite in ringbench official; do
  echo "--- consistency: $suite"
  "$PY" -I benchmark-shm/check_consistency.py \
    "$OUT/$suite/default/results.json" "$OUT/$suite/equal/results.json" | tail -3 || true
done

#!/usr/bin/env bash
# Runs the full gRFC G3 matrix on this machine: ringbench, then the official
# harness, each over the default and equal arms, into
#   out/g3/<os>/{ringbench,official}/{default,equal}/results.json
# The same command works on Windows (Git Bash) and Linux. Every block resumes
# from its results file, so an interrupted run is continued by running the
# command again.
#
#   bash benchmark-shm/run_g3_matrix.sh [--dotnet PATH] [--os-label NAME]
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
OS_LABEL=$(uname -s | tr '[:upper:]' '[:lower:]' | sed 's/mingw.*/windows/;s/msys.*/windows/')
while [ $# -gt 0 ]; do
  case "$1" in
    --dotnet) DOTNET=$2; shift 2 ;;
    --os-label) OS_LABEL=$2; shift 2 ;;
    *) echo "unknown argument $1" >&2; exit 2 ;;
  esac
done

# python3 on Linux; on Windows "python3" may be the Store stub, so test it.
PY=python3
"$PY" -c "import sys" >/dev/null 2>&1 || PY=python

ROOT=$(cd "$(dirname "$0")/.." && pwd)
cd "$ROOT"
if [ -n "$(git status --porcelain --untracked-files=no)" ]; then
  echo "refusing to measure on a dirty tree" >&2; git status --short >&2; exit 2
fi
if env | grep -q '^SHM_'; then
  echo "refusing to measure with SHM_* variables set" >&2; env | grep '^SHM_' >&2; exit 2
fi
COMMIT=$(git rev-parse HEAD)
OUT=benchmark-shm/out/g3/$OS_LABEL
RUNTIMES=$("$DOTNET" --list-runtimes)
echo "commit $COMMIT -> $OUT"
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
PAYLOADS="1 1024 16384 65536 262144 1048576 4194304"

run_block() {  # suite arm model workload payload
  local suite=$1 arm=$2 model=$3 workload=$4 payload=$5 dir="$OUT/$1/$2"
  mkdir -p "$dir"
  check_runtimes
  echo "$(date -u +%FT%TZ) $suite $arm $model $workload ${payload}B"
  if [ "$suite" = ringbench ]; then
    "$DOTNET" "$RB" --matrix --matrix-arm "$arm" --matrix-resume \
      --matrix-models "$model" --matrix-workloads "$workload" --matrix-payloads "$payload" \
      --matrix-out "$dir/results.json" < /dev/null >> "$dir/run.log" 2>&1 \
      || echo "  ringbench $arm exited $?"
  else
    (cd benchmark-shm && "$PY" -I run_official_harness.py --dotnet "$DOTNET" --arm "$arm" \
       --models "$model" --workloads "$workload" --payloads "$payload" \
       --out "../$dir/results.json") < /dev/null >> "$dir/run.log" 2>&1 \
      || echo "  official $arm exited $?"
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
    "$OUT/$suite/default/results.json" "$OUT/$suite/equal/results.json" | tail -1 || true
done

#!/usr/bin/env bash
# Runs the full gRFC G3 matrix on this machine: ringbench then the official
# harness, each over the default and equal arms, into
#   out/g3/<os>/{ringbench,official}/{default,equal}/results.json
# The same command works on Windows (Git Bash) and Linux. Every step resumes
# from its results file if the script is interrupted and run again.
#
#   bash benchmark-shm/run_g3_matrix.sh [--dotnet PATH] [--os-label NAME]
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
echo "commit $COMMIT -> $OUT"

for p in benchmark-shm/ringbench/RingBench.csproj \
         perf/benchmarkapps/GrpcAspNetCoreServer/GrpcAspNetCoreServer.csproj \
         perf/benchmarkapps/GrpcClient/GrpcClient.csproj; do
  "$DOTNET" build "$p" -c Release --no-restore -v q --nologo -p:NuGetAudit=false >/dev/null \
    || { echo "build failed: $p" >&2; exit 1; }
done

RB=benchmark-shm/ringbench/bin/Release/net10.0/RingBench.dll
for arm in default equal; do
  mkdir -p "$OUT/ringbench/$arm"
  echo "=== ringbench $arm  $(date -u +%FT%TZ)"
  "$DOTNET" "$RB" --matrix --matrix-arm "$arm" --matrix-resume \
    --matrix-out "$OUT/ringbench/$arm/results.json" < /dev/null \
    > "$OUT/ringbench/$arm/run.log" 2>&1 || echo "ringbench $arm exited $?"
done

for arm in default equal; do
  mkdir -p "$OUT/official/$arm"
  echo "=== official $arm  $(date -u +%FT%TZ)"
  (cd benchmark-shm && "$PY" -I run_official_harness.py --dotnet "$DOTNET" --arm "$arm" \
     --out "../$OUT/official/$arm/results.json") < /dev/null \
    > "$OUT/official/$arm/run.log" 2>&1 || echo "official $arm exited $?"
done

echo "=== done $(date -u +%FT%TZ)"
for suite in ringbench official; do
  echo "--- consistency: $suite"
  "$PY" -I benchmark-shm/check_consistency.py \
    "$OUT/$suite/default/results.json" "$OUT/$suite/equal/results.json" | tail -1 || true
done

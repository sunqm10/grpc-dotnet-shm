#!/usr/bin/env bash
# Linux pre-flight monitor for the c100/c1000 checks before a full run.
# Samples once a second, for DURATION seconds (bounded), and writes one line
# per sample and process to OUT (tab-separated), then prints the maxima:
#
#   system-wide threads (from /proc/loadavg), and per matching process:
#   threads (/proc/<pid>/status), /proc/<pid>/maps lines, open fds,
#   anon_inode:[eventfd] fds; plus /dev/shm usage (df) and the number of
#   *.fds.sock files in /dev/shm.
#
#   bash benchmark-shm/preflight_monitor.sh DURATION_S OUT_FILE [PROCESS_REGEX]
#
# PROCESS_REGEX is matched against each process's command line (default:
# dotnet, which covers RingBench, GrpcClient and GrpcAspNetCoreServer; use
# 'dotnet|grfcbench|benchmain' to include the Go side). Start it, then start
# the pre-flight in another terminal, e.g.
#
#   bash benchmark-shm/preflight_monitor.sh 600 /tmp/pf/monitor.tsv &
#   dotnet benchmark-shm/ringbench/bin/Release/net10.0/RingBench.dll --matrix ...
#
# Each sample is cheap except the per-fd readlink scan, which is bounded by
# the processes' fd counts (a few thousand at c1000). Linux only.
set -uo pipefail

if [ $# -lt 2 ]; then
  sed -n '2,20p' "$0" >&2; exit 2
fi
DURATION=$1
OUT=$2
MATCH=${3:-dotnet}
case "$DURATION" in ''|*[!0-9]*) echo "DURATION_S must be a whole number of seconds" >&2; exit 2 ;; esac
[ -d /proc ] || { echo "Linux only (/proc missing)" >&2; exit 2; }
mkdir -p "$(dirname "$OUT")"

printf 'utc\tkind\tpid\tcmd\tthreads\tmaps_lines\tfds\teventfds\tshm_used_kb\tshm_avail_kb\tfds_socks\n' > "$OUT"

shm_df() {  # -> "used avail" in KiB, or "- -"
  df -Pk /dev/shm 2>/dev/null | awk 'NR==2 {print $3, $4; found=1} END {if (!found) print "- -"}'
}

end=$((SECONDS + DURATION))
while [ "$SECONDS" -lt "$end" ]; do
  t0=$SECONDS
  utc=$(date -u +%FT%TZ)
  sys_threads=$(awk '{split($4, a, "/"); print a[2]}' /proc/loadavg 2>/dev/null)
  read -r shm_used shm_avail < <(shm_df)
  socks=$(find /dev/shm -maxdepth 1 -name '*.fds.sock' 2>/dev/null | wc -l)
  printf '%s\tsystem\t-\t-\t%s\t-\t-\t-\t%s\t%s\t%s\n' "$utc" "${sys_threads:--}" "$shm_used" "$shm_avail" "$socks" >> "$OUT"
  for d in /proc/[0-9]*; do
    pid=${d#/proc/}
    cmd=$( { tr '\0' ' ' < "$d/cmdline"; } 2>/dev/null) || continue   # the process may be gone
    [ -n "$cmd" ] || continue
    echo "$cmd" | grep -Eq -- "$MATCH" || continue
    case "$cmd" in *preflight_monitor.sh*) continue ;; esac
    threads=$(awk '/^Threads:/ {print $2}' "$d/status" 2>/dev/null)
    maps=$(wc -l < "$d/maps" 2>/dev/null)
    fds=$(ls "$d/fd" 2>/dev/null | wc -l)
    efd=$(find "$d/fd" -maxdepth 1 -lname 'anon_inode:\[eventfd\]' 2>/dev/null | wc -l)
    short=$(echo "$cmd" | awk '{for (i = 1; i <= NF; i++) if ($i ~ /\.dll$|grfcbench|benchmain/) {n = split($i, p, "/"); print p[n]; exit} print $1}')
    case " $cmd " in *" --server "*|*" -role=server"*) short="$short(server)" ;; esac
    printf '%s\tproc\t%s\t%s\t%s\t%s\t%s\t%s\t-\t-\t-\n' "$utc" "$pid" "$short" "${threads:--}" "${maps:--}" "$fds" "$efd" >> "$OUT"
  done
  # One sample per second (a slow sample is not followed by a sleep).
  [ $((SECONDS - t0)) -lt 1 ] && sleep 1
done

echo "== maxima over ${DURATION}s ($OUT)"
awk -F'\t' '
  NR == 1 { next }
  $2 == "system" {
    if ($5 != "-" && $5 + 0 > st) st = $5 + 0
    if ($9 != "-" && $9 + 0 > su) su = $9 + 0
    if ($10 != "-" && (sa == "" || $10 + 0 < sa)) sa = $10 + 0
    if ($11 + 0 > sk) sk = $11 + 0
    next
  }
  $2 == "proc" {
    k = $4
    if ($5 + 0 > th[k]) th[k] = $5 + 0
    if ($6 + 0 > mp[k]) mp[k] = $6 + 0
    if ($7 + 0 > fd[k]) fd[k] = $7 + 0
    if ($8 + 0 > ef[k]) ef[k] = $8 + 0
    if ($5 + 0 > tmax) tmax = $5 + 0
    if ($6 + 0 > mmax) mmax = $6 + 0
  }
  END {
    printf "system threads (max)            %d\n", st
    printf "/dev/shm used (max)             %d KiB; smallest free %s KiB\n", su, (sa == "" ? "?" : sa)
    printf ".fds.sock files in /dev/shm     %d\n", sk
    printf "largest per-process threads     %d\n", tmax
    printf "largest /proc/<pid>/maps lines  %d\n", mmax
    for (k in th)
      printf "  %-28s threads %6d  maps %7d  fds %6d  eventfds %6d\n", k, th[k], mp[k], fd[k], ef[k]
  }' "$OUT"

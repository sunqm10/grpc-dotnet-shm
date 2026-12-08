# gRPC .NET Shared Memory Benchmarks

Benchmarks comparing gRPC .NET over **shared memory (SHM)** against **Unix domain
sockets (UDS)** and **TCP** loopback.

UDS is the baseline. It is the transport gRFC G3 is actually arguing against —
it is the fastest widely-deployed local IPC option for gRPC today, and it shares
the HTTP/2 framing and Kestrel server stack with the SHM path. TCP loopback is
reported as a supplementary series only.

## What is actually here

| Path | Status | What it is |
|---|---|---|
| `ringbench/` | **live** | The benchmark suite. `RingBench.cs` (legacy sweep) + `Matrix.cs` (gRFC G3 contract sweep). |
| `benchmark_runner.py` | **live** | Drives the matrix run and generates all plots. |
| `compare_results.py`, `analyze_speedup.py`, `compare_runs.py` | **live** | Post-hoc analysis over `results.json`. |
| `run_official_harness.py` | **live** | Drives the upstream gRPC perf harness (`../perf/benchmarkapps`) over SHM and UDS, in place of crank. |
| `check_consistency.py` | **live** | Flags cells measured while the machine was disturbed. Run it on every new tuned/fair pair. |
| `merge_results.py` | **live** | Folds a re-measured subset into a results file, stamping `measured_at_commit`. |
| `results/` | **live, committed** | The gRFC G3 results and their report, `results/README.md`. Start there. |
| `out/` | **live, git-ignored** | Scratch output and plots from local runs. |
| `client/`, `server/` | **dead** | A superseded two-project harness. Not built, not referenced, no test coverage. Do not revive. |
| `run_benchmarks.sh` | **dead** | Driver for the dead harness. |

The client and the server are always **separate OS processes**: `ringbench`
re-executes its own assembly with `--server` and talks to that child over the
transport under test.

Only `src/Grpc.Net.SharedMemory` is referenced. It provides both the client
(`ShmControlHandler`) and the standalone server (`ShmGrpcServer`). This is the
only SHM path with test and benchmark coverage.
`src/Grpc.AspNetCore.Server.SharedMemory` is **not** used here and currently
does not compile.

## Two ways to run

### 1. gRFC G3 contract matrix (use this for gRFC numbers)

Time-based, with latency percentiles, concurrency as a first-class axis, and a
cross-language JSON schema shared with the grpc-go side.

```bash
dotnet run --project ringbench/RingBench.csproj -c Release -- \
  --matrix \
  --matrix-transports shm,uds \
  --matrix-workloads unary,streaming \
  --matrix-payloads 1,1024,16384,65536,262144,1048576,4194304 \
  --matrix-concurrency 1,8,64 \
  --matrix-warmup-s 5 --matrix-duration-s 30 --matrix-reps 3 \
  --matrix-out out/grfc-g3/windows/tuned/results.json
```

Add `--fair` for the fair arm (see *Config arms* below). Every cell is run
`--matrix-reps` times and the **median** of each metric is reported.

| Flag | Meaning | Default |
|---|---|---|
| `--matrix` | Run the contract sweep instead of the legacy sweep | off |
| `--matrix-transports` | `shm`, `uds`, `tcp` (comma-separated) | `shm,uds` |
| `--matrix-workloads` | `unary`, `streaming` | both |
| `--matrix-payloads` | Payload sizes in bytes | 1 B … 4 MiB |
| `--matrix-concurrency` | In-flight calls (unary) / concurrent streams (streaming) | `1,8,64` |
| `--matrix-warmup-s` | Warmup seconds per cell, not recorded | 5 |
| `--matrix-duration-s` | Measured seconds per cell | 30 |
| `--matrix-reps` | Repetitions per cell | 3 |
| `--matrix-out` | Path of the `results.json` to write | `results.json` |
| `--matrix-commit` | Override the recorded commit SHA | from `git` |
| `--matrix-resume` | Keep cells already in the output file; measure only the rest | off |
| `--no-single-stream` | Turn off SHM single-stream mode (on by default in ringbench) | on |

Each cell runs in a **fresh client/server process pair** (long-lived processes
accumulate dead Large Object Heap buffers under Server GC and were OOM-killed),
and each cell's transports run **back to back** so the two halves of a ratio are
minutes apart. The file records `started_utc`. Results are written after every
cell, so an interrupted run loses nothing; resume it with `--matrix-resume`.

A cell that stalls is abandoned after `3 x (warmup + duration) + 120 s` and the
failure is recorded in the `skipped` array rather than killing the run.

### 2. Official gRPC perf harness

The upstream `perf/benchmarkapps` apps, driven over SHM and UDS with the same
contract matrix and output schema. This is the defaults-vs-defaults comparison.

```bash
python -I run_official_harness.py --out results/official/<os>/results.json
python -I run_official_harness.py --out <path> --shm-single-stream --concurrency 1
```

`--shm-single-stream` turns on SHM single-stream mode on both peers; the
library documents it as safe only at concurrency 1. The driver parses
`GrpcClient --latency` output verbatim and rejects any repetition with a failed
call inside the measurement window. It needs both apps built in Release first.

### 3. Legacy sweep

The original iteration-count sweep (`unary` / `streaming` / `--concurrent`).
Still useful for quick A/B work on a single transport; it has **no percentiles
and no time-based budget**, so it is not what gRFC numbers should come from.

```bash
dotnet run --project ringbench/RingBench.csproj -c Release -- --only shm --sizes 65536
```

## Output schema (`grfc-g3-bench-v1`)

```json
{"schema":"grfc-g3-bench-v1","lang":"dotnet",
 "commit":"<40-hex>","dirty":false,
 "toolchain":"...","os":"windows|linux|linux-wsl2","arch":"amd64",
 "cpu":"...","cores":16,"threads":16,
 "arm":"fair|tuned","process_model":"separate",
 "runs":[{"workload":"unary","transport":"shm","payload_bytes":1024,"concurrency":8,
          "warmup_s":5,"duration_s":30,"repetitions":3,
          "latency_us":{"p50":0,"p90":0,"p99":0,"mean":0},
          "throughput_mb_per_s":0,"throughput_counts_both_directions":false,
          "cpu_us_per_op":0,"rss_peak_mb":0,
          "ring_bytes":67108864,"stream_window_bytes":65535,"max_frame_bytes":16384}]}
```

Notes on fields that are easy to misread:

- **`throughput_mb_per_s` counts one direction**: `payload_bytes x ops / elapsed`.
  `throughput_counts_both_directions` is emitted as `false` to say so. The legacy
  sweep instead doubles the byte count (request + response); the two numbers
  differ by 2x by construction.
- **`cpu_us_per_op`** is client CPU **plus** server-process CPU, divided by ops.
- **`rss_peak_mb`** is the peak of (client RSS + server RSS) sampled at 250 ms
  during the measured phase. It is deliberately *not* `PeakWorkingSet64`, which
  is a process-lifetime peak and would leak the largest earlier cell into every
  later one.
- **`ring_bytes` / `stream_window_bytes` / `max_frame_bytes`** record the
  flow-control shape actually in effect, so a fair-arm cell can be told from a
  tuned-arm one without reverse-engineering the flags. `ring_bytes` is `null`
  for UDS/TCP, which have no ring.
- **`os`** reports `linux-wsl2` rather than `linux` when `/proc/version` shows
  WSL. WSL2 is not bare metal and must not be silently compared against a native
  Linux box.

## Config arms

Both arms are reported, because neither alone is honest on its own.

| | `tuned` (default) | `fair` (`--fair`) |
|---|---|---|
| SHM initial window | 32 MiB | 65535 B |
| SHM max frame payload | ring-bound (~21 MiB) | 16384 B |
| UDS/TCP initial window | Kestrel default | 65535 B |
| Pooled deserialization | on | off |
| SHM single-stream mode | **on** | **on** |

`fair` pins both sides to the HTTP/2 spec defaults (RFC 7540 §6.9.2) so the
comparison reflects wire and wake-up cost rather than SHM-only buffer tuning.
UDS/TCP frame size stays at the 16 KiB spec default in both arms because
grpc-dotnet exposes no knob for `SETTINGS_MAX_FRAME_SIZE`.

**Neither arm is "each side at its defaults".** Both run SHM in single-stream
mode, which is off by default in the library and documented as safe only for
one stream per connection; ringbench runs it at concurrency 8 and 64 too. For a
defaults-vs-defaults comparison use the official harness. Single-stream mode is
also what makes SHM's small messages fast: turning it off alone moves Windows
unary 1 B c1 from 65 to 136 us.

UDS used to run with a 128 MiB Kestrel window in the tuned arm. That is not a
Kestrel default, and on Windows it doubled small-message UDS latency; it was
removed in `f6730112`.

## Plots and analysis

```bash
python -I benchmark_runner.py --plot-only --results out/grfc-g3/windows/tuned/results.json
python -I analyze_speedup.py out/grfc-g3/windows/tuned/results.json
python -I compare_results.py OLD.json NEW.json
python -I compare_runs.py A.json B.json C.json
```

All ratios are relative to the UDS baseline: latency speedup is
`uds_latency / transport_latency` (>1 means the transport wins). A cell missing
from either side is **dropped, not substituted** — panels show `No data` or
`n/a` rather than a fabricated 1.0x.

## Requirements

- .NET 10 SDK (`global.json` pins 10.0.103+, `rollForward: latestFeature`)
- Python 3 with `matplotlib`

The SHM library picks its platform code path from the **build host OS**, not the
RID (`Grpc.Net.SharedMemory.csproj` `DefineConstants`). You must build on the OS
you intend to measure on, or the run throws `PlatformNotSupportedException`.

## Segment hygiene

Every SHM run must remove **both** `<name>` and `<name>_ctl`; forgetting the
control segment leaks it. `ringbench` sweeps `bench_shm_*` at startup and
removes both segments on environment teardown, but after a hard kill you may
need to clean up manually:

```bash
ls /dev/shm | grep bench_shm_     # Linux
```

On Windows, segments are backed by the pagefile and disappear when the last
handle closes, so a leak only survives as long as a stuck process does.

## Before trusting a run

- **Check it for disturbance.** On a shared development machine a whole
  segment of a run can be slowed while its repetitions still agree with each
  other. `python -I check_consistency.py <tuned.json> <fair.json>` compares
  cells that must match across the arms and flags the rest.
- **Do not mix measurement days in one comparison.** Small-message SHM latency
  drifted by up to 2x across days on the same machine while UDS barely moved.
- **Check for impossible numbers.** Throughput beyond the machine's memory
  bandwidth means calls were failing fast and being counted; that is how a
  4 MiB message-size-limit failure first showed up.

## Known issues

See `results/README.md` for the full list with evidence. In short:

- **Rare SHM stall on Linux, fair profile.** 2 of 23 repetitions of large unary
  at concurrency 8/64 timed out after the `a387c7da` fix; none of 24 on
  Windows. Not yet investigated.
- **Small window without a frame cap.** `SHM_INITIAL_WINDOW=65535` without
  `SHM_FAIR_MAX_FRAME` makes unary at concurrency 8 fail with "Unavailable:
  Error starting gRPC call". Not used by either arm.
- **UDS unary 256 KiB timeouts** recur in both suites on both platforms. SHM
  never failed in those cells.
- **`ENVIRONMENT_VARIABLES.md` is wrong** where it says no flow-control mismatch
  can deadlock; one could, until the chunk-to-window fix.
- **1000 concurrent streams abort on Linux** (`EXIT 134`). Not reproduced on the
  current branch, and the original failure was on an abandoned experimental
  commit. The contract matrix tops out at concurrency 64, which stays under the
  100-stream-per-connection limit and therefore never exercises the
  connection-pool expansion and segment-unmap path the abort is believed to
  involve. Investigate before raising concurrency past 100.
- `src/Grpc.AspNetCore.Server.SharedMemory` does not compile
  (`ShmConnectionListenerAdapter.cs` calls `ControlWire.EncodeConnectResponse`
  with one argument; the declaration takes two). The benchmarks do not use it.

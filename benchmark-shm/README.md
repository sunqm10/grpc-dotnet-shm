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
| `ringbench/` | **live** | The benchmark suite: `Matrix.cs` (gRFC G3 matrix), `Http2Parity.cs` (arms), `SystemCpu.cs`, `H2Diag.cs` (diagnostics), `RingBench.cs` (hosting + legacy sweep). |
| `benchmark_runner.py` | **live** | Drives the matrix run and generates all plots. |
| `compare_results.py`, `analyze_speedup.py`, `compare_runs.py` | **live** | Post-hoc analysis over `results.json`. |
| `run_official_harness.py` | **live** | Drives the upstream gRPC perf harness (`../perf/benchmarkapps`) over SHM and UDS, in place of crank. |
| `run_g3_matrix.sh` | **live** | Runs the full matrix, both suites and arms. Use this. |
| `check_consistency.py` | **live** | Flags cells measured while the machine was disturbed. Run on every default/equal pair (the script does). |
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

## Running the matrix

**Use the script.** It runs both suites over both arms on this machine, the same
command on Windows (Git Bash) and Linux:

```bash
bash benchmark-shm/run_g3_matrix.sh [--dotnet <path to dotnet>] [--os-label <name>]
```

It builds at HEAD and checks the binaries are fresh, refuses a dirty tree or any
`SHM_*` variable, alternates the two arms block by block (one model, workload
and payload group per block, the order flipping every block), resumes an
interrupted run, stops if the installed .NET runtimes change, and ends with the
consistency check. Output: `out/g3/<os>/{ringbench,official}/{default,equal}/`.
About 24 hours on a 16-thread Windows machine.

### Arms

| | `default` | `equal` |
|---|---|---|
| SHM | library defaults (profile: 32 MiB stream window, frames up to 2^24-1) | same |
| UDS server (Kestrel) | defaults | 32 MiB stream / 2^31-1 connection window, MaxFrameSize 2^24-1, 100 streams, HPACK table 0 |
| UDS client (SocketsHttpHandler) | defaults (64 KiB window growing to 16 MiB) | 32 MiB stream window, dynamic sizing off |

What cannot be made equal (UDS frames are always 16 KiB; the client's
connection window is fixed at 64 MiB) is recorded per run in `http2`. See
`ringbench/Http2Parity.cs` and `results/README.md`.

### Concurrency models

- `multiplexed`: one client, one connection, N concurrent calls; SHM
  single-stream mode off; SHM limited to one connection.
- `clients`: N clients in one process, each with its own connection and one
  call; SHM single-stream mode on; clients connect one at a time before the cell.

Concurrency 1, 10, 100, 1000; at 100 and above only payloads up to 64 KiB, and
the clients model uses a 1 MiB SHM ring. Single-stream mode with several calls
on one connection is refused by both suites.

### ringbench directly

```bash
dotnet ringbench/bin/Release/net10.0/RingBench.dll --matrix --matrix-arm equal \
  --matrix-out out/x/results.json [--matrix-models clients] [--matrix-workloads unary] \
  [--matrix-payloads 1,1024] [--matrix-concurrency 1,10] [--matrix-resume]
```

| Flag | Meaning | Default |
|---|---|---|
| `--matrix-arm` | `default` or `equal` (required) | — |
| `--matrix-models` | `multiplexed`, `clients` | both |
| `--matrix-transports` | `shm`, `uds` | both |
| `--matrix-workloads` | `unary`, `streaming` | both |
| `--matrix-payloads` | bytes | 1 B … 4 MiB |
| `--matrix-concurrency` | | `1,10,100,1000` |
| `--matrix-clients-ring-bytes` | SHM ring for the clients model at high concurrency | 1 MiB |
| `--matrix-warmup-s` / `-duration-s` / `-reps` | | 5 / 30 / 3 |
| `--matrix-resume` | keep measured cells; refuses a file from another runtime | off |

Each cell gets a fresh server process; within a cell the SHM and UDS runs are
back to back. A stalled repetition is abandoned after `3 x (warmup + duration) +
120 s`; a cell that cannot start is retried once. Every failure goes to
`skipped`. `RINGBENCH_H2DIAG_DIR=<dir>` writes an HTTP/2 frame trail and call
counters for both processes (diagnostics only).

### Official harness directly

```bash
python -I run_official_harness.py --arm equal --out <path> [--models clients] \
  [--workloads unary] [--payloads 1] [--concurrency 1,10] [--dotnet <path>]
```

Multiplexed is `GrpcClient -c 1 --streams N`, clients is `-c N --streams 1
--preconnect`. A fresh client runs per repetition; any failed call inside the
measurement window rejects the repetition. Machine CPU is sampled from the
client's "Finished warming up." line to the end of the duration.

### Legacy sweep

The original iteration-count sweep (`unary` / `streaming` / `--concurrent`),
for quick A/B work. No percentiles, no time budget: not for gRFC numbers.

```bash
dotnet run --project ringbench/RingBench.csproj -c Release -- --only shm --sizes 65536
```

## Output schema (`grfc-g3-bench-v1`)

The contract fields are unchanged:

```json
{"schema":"grfc-g3-bench-v1","lang":"dotnet","commit":"<40-hex>","dirty":false,
 "toolchain":"...","os":"windows|linux|linux-wsl2","arch":"amd64","cpu":"...",
 "cores":16,"threads":16,"arm":"default|equal","process_model":"separate",
 "runs":[{"workload":"unary","transport":"shm","payload_bytes":1024,"concurrency":10,
          "warmup_s":5,"duration_s":30,"repetitions":3,
          "latency_us":{"p50":0,"p90":0,"p99":0,"mean":0},
          "throughput_mb_per_s":0,"throughput_counts_both_directions":false,
          "cpu_us_per_op":0,"rss_peak_mb":0,
          "ring_bytes":67108864,"stream_window_bytes":33554432,"max_frame_bytes":16777215}]}
```

Added per run: `arm`, `concurrency_model`, `connections`, `shm_single_stream`,
`system_cpu_percent` (busy % of all logical CPUs over the measurement window),
`system_cpu_busy_cores`, and `http2`: stream window, connection window and
largest DATA frame for each direction, read back from the stack.
`stream_window_bytes` and `max_frame_bytes` are the client-to-server values.
Added per file: `spin`, `concurrency_models`, `blocks_started_utc`,
`remeasured`, `skipped`, `complete`.

- **`throughput_mb_per_s` counts one direction.**
- **`cpu_us_per_op`** is client plus server process CPU per call (ringbench
  only; `null` in the official harness).
- **`rss_peak_mb`** is the peak client+server RSS sampled every 250 ms during
  the measured phase (ringbench only).
- **`os`** is `linux-wsl2` under WSL. WSL2 is not Linux and must not be compared
  with a native Linux machine.

## Plots and analysis

```bash
python -I benchmark_runner.py --plot-only --results results/g3/windows/official/equal/results.json
python -I analyze_speedup.py results/g3/windows/official/equal/results.json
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

On Windows segments are **files in `%TEMP%`** (`grpc_shm_<name>*`), one per
connection plus the control segment, and they stay after the processes exit
unless removed. A 1000-client cell creates 1000 of them. Both suites now remove
them, retrying while a file is still mapped; check with
`Get-ChildItem $env:TEMP -Filter 'grpc_shm_*'`.

## Before trusting a run

- **Check it for disturbance.** On a shared development machine a whole
  segment of a run can be slowed while its repetitions still agree with each
  other. `python -I check_consistency.py <default.json> <equal.json>` compares
  cells that must match across the arms and flags the rest.
- **Do not mix measurement days in one comparison.** Small-message SHM latency
  drifted by up to 2x across days on the same machine while UDS barely moved.
- **Check for impossible numbers.** Throughput beyond the machine's memory
  bandwidth means calls were failing fast and being counted; that is how a
  4 MiB message-size-limit failure first showed up.

## Known issues

The full list, with evidence, is in `results/README.md` (Transport defects,
Gaps). In short:

- SHM calls fail with `max concurrent streams exceeded` at exactly 100 calls on
  one connection; there is no REFUSED_STREAM.
- Concurrent connection establishment from separate clients is unsafe (one SPSC
  control ring); both suites connect clients one at a time.
- Server close does not fail the client's in-flight calls.
- A small window without a frame cap hangs concurrent large unary calls.
- UDS unary 64 KiB-4 MiB occasionally stalls: Kestrel runs the handler and never
  sends the response.
- About 6 threads per SHM connection per process; after tearing down 1000 of
  them, a 1000-client UDS cell in the same process sometimes cannot start.
- The Linux futex wait spins with no switch.
- `src/Grpc.AspNetCore.Server.SharedMemory` does not compile
  (`ShmConnectionListenerAdapter.cs` calls `ControlWire.EncodeConnectResponse`
  with one argument; the declaration takes two). The benchmarks do not use it.

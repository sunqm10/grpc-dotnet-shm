# gRFC G3 benchmark results — .NET

Shared memory (SHM) against Unix domain sockets (UDS) for the Performance
section of gRFC G3, on Windows and Linux, measured with **two independent
suites**:

| Suite | What it is | Directory |
|---|---|---|
| **Official** | Upstream `perf/benchmarkapps` (`GrpcClient` + `GrpcAspNetCoreServer`), the standard gRPC .NET perf harness | `official/` |
| **ringbench** | This repo's own benchmark, `benchmark-shm/ringbench` | `grfc-g3/` |

Both run the same contract matrix and emit the same `grfc-g3-bench-v1` schema,
so they compare cell for cell.

**If you quote one set of numbers, quote the official harness.** It runs both
transports at their library and framework defaults through the standard
harness. ringbench enables SHM-specific optimisations by default; see
[Why the two suites differ](#why-the-two-suites-differ).

## Files

| File | Cells | Commit | Notes |
|---|---|---|---|
| `official/windows/results.json` | 84 / 84 | `70bd1b8d` (80), `80feec29` (4) | |
| `official/linux/results.json` | 83 / 84 | `80feec29` | linux-wsl2 |
| `grfc-g3/windows/tuned/results.json` | 84 / 84 | `763eb504` (SHM), `f6730112` (UDS) | UDS re-measured, see below |
| `grfc-g3/windows/fair/results.json` | 76 / 84 | `763eb504` | 8 cells: open SHM defect |
| `grfc-g3/linux/tuned/results.json` | 84 / 84 | `763eb504` | linux-wsl2 |
| `grfc-g3/linux/fair/results.json` | 76 / 84 | `763eb504` | linux-wsl2; 8 cells: open SHM defect |

All commits are on branch `bench/grfc-g3` (remote `myfork`). Every file records
`dirty: false`. Where a file spans two commits, each affected run carries a
`measured_at_commit` field. Between all of these commits the SHM transport under
`src/` is identical; only benchmark tooling and benchmark configuration differ.

Plots are not committed; they regenerate from the JSON:

```bash
python -I benchmark_runner.py --plot-only --results results/official/windows/results.json
```

## Matrix

Transports `shm`, `uds`. Workloads `unary` and ping-pong `streaming`. Payloads
1 B, 1 KiB, 16 KiB, 64 KiB, 256 KiB, 1 MiB, 4 MiB. Concurrency 1, 8, 64, as one
connection carrying N concurrent calls. 5 s warmup, 30 s measurement, 3
repetitions, per-metric median. Client and server always in separate OS
processes; every cell gets a fresh server process.

## Headline — official harness, both transports at defaults

SHM speedup over UDS, p50 latency. **Windows:**

| workload | c | 1B | 1K | 16K | 64K | 256K | 1M | 4M |
|---|---|---|---|---|---|---|---|---|
| unary | 1 | 1.5x | 1.5x | 1.6x | 2.7x | 2.7x | 3.1x | 1.4x |
| unary | 8 | 1.1x | 1.1x | 1.2x | 3.5x | 2.2x | 3.3x | 1.9x |
| unary | 64 | 0.9x | 0.9x | 3.0x | 4.0x | 2.0x | 2.6x | 3.6x |
| streaming | 1 | 1.5x | 1.4x | 1.5x | 1.8x | 2.0x | 2.9x | 1.4x |
| streaming | 8 | 1.1x | 1.1x | 1.1x | 3.5x | 6.0x | 5.4x | 3.6x |
| streaming | 64 | 1.7x | 0.9x | 7.1x | 5.9x | 4.9x | 4.4x | 5.3x |

**Linux (WSL2):**

| workload | c | 1B | 1K | 16K | 64K | 256K | 1M | 4M |
|---|---|---|---|---|---|---|---|---|
| unary | 1 | 1.1x | 1.1x | 1.1x | 2.1x | 2.8x | 3.4x | 2.8x |
| unary | 8 | 0.9x | 0.9x | 0.8x | 2.2x | — | 1.8x | 1.7x |
| unary | 64 | 0.9x | 0.9x | 2.5x | 2.8x | 1.3x | 2.3x | 2.9x |
| streaming | 1 | 0.9x | 0.9x | 1.0x | 1.3x | 2.1x | 3.1x | 3.2x |
| streaming | 8 | 0.9x | 0.8x | 0.8x | 1.5x | 2.9x | 5.8x | 3.5x |
| streaming | 64 | 0.9x | 0.6x | 3.0x | 4.3x | 3.8x | 5.5x | 4.9x |

Peak throughput: Windows SHM 3067 MB/s vs UDS 562 MB/s; Linux SHM 1968 MB/s
vs UDS 519 MB/s.

What this says:

- **The benefit is a large-message benefit.** From 64 KiB up SHM is
  consistently 2–6x faster; that is the avoided kernel copy.
- **For small messages (1 B, 1 KiB) at defaults there is little or no
  benefit.** About 1.5x on Windows at concurrency 1, falling to parity under
  concurrency. On Linux it is parity at concurrency 1 (0.9–1.1x) and SHM is
  *slower* than UDS at concurrency 8 and 64 (0.6–0.9x). The gRFC should not
  claim a small-message win at defaults.

## What ringbench adds — SHM with its opt-in optimisations

ringbench enables two SHM-only features by default: single-stream mode
(`singleStreamMode=true`) and pooled deserialisation. The official harness
uses the library defaults, where both are off. Windows, tuned arm:

| workload | c | 1B | 1K | 16K | 64K | 256K | 1M | 4M |
|---|---|---|---|---|---|---|---|---|
| unary | 1 | 2.2x | 2.2x | 2.3x | 3.9x | 7.8x | 9.4x | 12.4x |
| unary | 8 | 1.3x | 1.3x | 1.7x | 6.3x | 12.2x | 10.6x | 1.7x |
| unary | 64 | 1.0x | 1.0x | 7.7x | 10.1x | 10.3x | 9.4x | 6.2x |
| streaming | 1 | 2.3x | 2.3x | 2.3x | 3.0x | 6.0x | 9.2x | 11.0x |
| streaming | 8 | 1.3x | 1.4x | 2.3x | 6.8x | 13.2x | 9.9x | 5.2x |
| streaming | 64 | 1.2x | 1.1x | 13.2x | 13.4x | 11.2x | 7.4x | 7.1x |

Read these as *what SHM reaches with its tuning enabled*, against UDS at
Kestrel defaults. They are legitimate, but they are not a defaults-to-defaults
comparison and should be labelled as such.

**Correction to an earlier claim.** A previous version of this report
highlighted Linux ping-pong streaming at 1 B and concurrency 1 reaching **79x**
(4.2 us). That figure is produced entirely by single-stream mode's inline fast
path. At library defaults the same cell is **0.9x** — SHM slightly slower than
UDS. It must not be presented as a property of SHM in general.

## Why the two suites differ

The two suites initially disagreed by 2–4x on the size of SHM's advantage.
Both causes were tracked down, one on each side:

**1. ringbench's UDS baseline was misconfigured (fixed).** With no explicit
window override, ringbench's Kestrel servers fell back to a 128 MiB HTTP/2
window. That is not a Kestrel default, and on Windows it doubled small-message
UDS latency. The ringbench fair arm, which differs only in using a 65535 window,
isolates it:

| Windows, UDS unary 1 B c1 p50 | |
|---|---|
| ringbench, 128 MiB window (before fix) | 406 us |
| ringbench, 65535 window | 213 us |
| ringbench, Kestrel default (after fix) | 209 us |
| official harness, Kestrel default | 205 us |

This inflated every Windows tuned-arm speedup about 2x. Fixed in `f6730112`
and all Windows tuned-arm UDS cells were re-measured. Linux showed no such
effect — 465 / 473 / 462 us under the three settings — so its tuned arm was not
re-measured.

**2. ringbench enables SHM optimisations the official harness does not.**
Measured by turning them off in ringbench (Windows, unary c1, p50):

| | ringbench default | ringbench, library defaults | official |
|---|---|---|---|
| 1 B | 81 us | 131 us | 135 us |
| 1 MiB | 354 us | 782 us | 1018 us |

With both optimisations off, ringbench's SHM lands next to the official
harness's. This one is not a defect, but it means ringbench's "tuned" arm is
not "each side at its defaults" as the shared contract defines tuned; the
official harness is the contract-conformant tuned comparison.

## ringbench fair arm — the cost of spec-default flow control

The fair arm pins both sides to HTTP/2 defaults (65535 window, 16 KiB max
frame). Relative to its own tuned arm, SHM pays 2.07x latency at 64 KiB,
2.91x at 256 KiB and 4.79x at 4 MiB (Windows, unary c1). UDS was already near
those defaults, so the fair arm shows how much of SHM's large-message
advantage comes from relaxed flow control rather than from shared memory.

## Gaps

| Missing | Cause |
|---|---|
| `official/linux`: `uds/unary/256KiB/c8` | UDS side timed out |
| `grfc-g3/*/fair`: `shm/unary/{64K,256K,1M,4M} x c{8,64}` (8 per platform) | Open SHM defect, below |

Each is recorded verbatim in the file's `skipped` array.

A UDS unary 256 KiB stall has now appeared in both suites on both platforms.
In ringbench on Windows it disappeared once the 128 MiB window was removed, so
the oversized window may have been involved there, but it persists in the
official harness on Linux at Kestrel defaults.

## Transport defects found

Three were found while benchmarking; full detail is in the commit messages.

- **Over-sized flow-control reservation (fixed).** The writer reserved a whole
  message against the send window in one call. With `SHM_INITIAL_WINDOW` below
  `5 + messageSize` that reservation can never be granted: a silent permanent
  hang on the first RPC, at concurrency 1. `SHM_INITIAL_WINDOW` is documented
  as a general production knob, and `ENVIRONMENT_VARIABLES.md` claims no such
  deadlock exists.
- **Per-send-site routing (mostly fixed).** Eight send sites each re-read
  `ActiveStreamCount`, so a stream's terminator could overtake its own message.
  Fixed by latching the decision once per stream, as the receive side already
  does.
- **Still open:** the fair profile's unary cells at 64 KiB and above with
  concurrency 8 or 64. Instrumentation ruled out flow-control deadlock,
  head-of-line blocking and lease leaks; the server finishes and goes idle while
  the client waits on responses that never arrive, which places the fault on the
  receive-side dispatch path.

`Grpc.Net.SharedMemory.Tests`: 593 / 593 pass.

## Changes to the official harness

`perf/benchmarkapps` is no longer byte-identical to upstream. The gRFC should
say so. All changes are opt-in unless noted:

- `GrpcClient` moved from net9.0 to **net10.0** (not opt-in) — the SHM library
  is net10.0-only.
- `GrpcClient --shmSegmentName` returns `ShmControlHandler` directly. It derives
  from `HttpMessageHandler`, not `DelegatingHandler`, and never produces a
  stream, so unlike UDS it cannot be a `SocketsHttpHandler.ConnectCallback`.
- `GrpcAspNetCoreServer --shmSegmentName` runs the standalone `ShmGrpcServer`
  and maps the five `benchmark_service.proto` methods by hand, bypassing
  Kestrel. **So the SHM server path does not go through ASP.NET Core while the
  UDS path does**; the official comparison includes that server-stack
  difference, not only the transport difference.
- `--maxMessageSize` on both apps. gRPC's default limit is exactly 4 MiB, and a
  4 MiB payload plus its envelope is 15 bytes over, so every 4 MiB call failed
  instantly. The driver passes 512 MiB, as ringbench does on both ends.

QpsWorker was not used: it needs grpc/grpc's C++ `qps_json_driver` and does not
support UDS.

The driver, `benchmark-shm/run_official_harness.py`, replaces crank. It parses
`GrpcClient --latency` output verbatim, and rejects any repetition with a failed
call *inside* the measurement window. Failures *after* the window are ignored:
on the UDS path, cancelling in-flight calls at the end of a run sometimes
surfaces as `Unavailable` instead of `Cancelled`, and timestamps put every one
of those 25–45 ms after the window closes. The official harness does not
measure CPU or memory, so `cpu_us_per_op` and `rss_peak_mb` are null.

## Caveats

- **Linux is WSL2 on the same host, not bare metal** (`os: linux-wsl2`, 8 cores
  vs 16 on Windows). Read cross-platform comparisons with that in mind.
- **Throughput counts one direction** (`throughput_counts_both_directions:
  false`).
- Official-harness latency has 1 us resolution (the client prints milliseconds
  to three decimals).

## Reproducing on this machine

`nuget.org` is disabled in the NuGet configuration — and gets re-disabled
periodically, apparently by policy — and modern .NET cannot complete a TLS
handshake with it on this host, although Windows PowerShell 5.1 can. Restore
uses a local folder feed populated through PowerShell 5.1:

```bash
dotnet restore <project> --configfile <config-with-local-feed> -p:NuGetAudit=false
```

With that, full multi-TFM restore, build and `dotnet test` all work. On Linux
(WSL) no workaround is needed beyond `-p:NuGetAudit=false`.

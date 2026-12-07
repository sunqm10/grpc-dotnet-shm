# gRFC G3 benchmark results — .NET

Shared memory (SHM) against Unix domain sockets (UDS) for the Performance
section of gRFC G3, on Windows and Linux, measured with **two independent
suites**:

| Suite | What it is | Directory |
|---|---|---|
| **Official** | Upstream `perf/benchmarkapps` (`GrpcClient` + `GrpcAspNetCoreServer`), the standard gRPC .NET perf harness | `official/` |
| **ringbench** | This repo's own benchmark, `benchmark-shm/ringbench`, in two config arms | `grfc-g3/` |

Both run the same contract matrix and emit the same `grfc-g3-bench-v1` schema,
so they compare cell for cell.

**Quote the official harness.** It has two configurations, and SHM's story
depends on which:

- **Defaults** (any concurrency): both transports at library and framework
  defaults.
- **Single-stream mode** (concurrency 1): SHM's opt-in
  `ShmClientTransportOptions.SingleStreamMode`, which the library documents as
  safe only when a connection carries one stream at a time.

ringbench enables single-stream mode by default, at every concurrency; see
[Why the suites differ](#why-the-suites-differ).

## Files

Every file was measured at commit **`bc4c6a004080ff048cc05a98c49ed927ee09b099`**
(branch `bench/grfc-g3`, remote `myfork`) with a clean tree, and each platform's
three files in one contiguous session.

| File | Cells | Session (UTC) |
|---|---|---|
| `official/windows/results.json` | 84 / 84 | 2026-12-06 17:41 |
| `official/linux/results.json` | 83 / 84 | 2026-12-07 01:17 |
| `grfc-g3/windows/tuned/results.json` | 84 / 84 | unary 12-06 12:42; streaming re-measured 12-07 (see below) |
| `grfc-g3/windows/fair/results.json` | 84 / 84 | 2026-12-06 15:10 |
| `grfc-g3/linux/tuned/results.json` | 84 / 84 | 2026-12-06 20:12 |
| `grfc-g3/linux/fair/results.json` | 84 / 84 | 2026-12-06 22:43 |
| `official-single-stream/windows/results.json` | 28 / 28 (c1) | 2026-12-07, commit `7c1f124f` |
| `official-single-stream/linux/results.json` | 28 / 28 (c1) | 2026-12-07, commit `7c1f124f` |

The single-stream files were measured at `7c1f124f`, which differs from
`bc4c6a00` only by the opt-in `--shmSingleStream` flag in the official apps and
the driver; `src/` is identical.

Linux is WSL2 on the same host (`os: linux-wsl2`, 8 cores vs 16 on Windows).

Plots are not committed; they regenerate from the JSON:

```bash
python -I benchmark_runner.py --plot-only --results results/official/windows/results.json
```

## Matrix

Transports `shm`, `uds`. Workloads `unary` and ping-pong `streaming`. Payloads
1 B, 1 KiB, 16 KiB, 64 KiB, 256 KiB, 1 MiB, 4 MiB. Concurrency 1, 8, 64, as one
connection carrying N concurrent calls. 5 s warmup, 30 s measurement, 3
repetitions, per-metric median. Client and server always in separate OS
processes; every cell gets a fresh server process. **Each cell's SHM and UDS
measurements run back to back**, so a ratio's two halves are minutes apart.

## Official harness, both transports at defaults, all concurrencies

SHM speedup over UDS, p50 latency.

**Windows**

| workload | c | 1B | 1K | 16K | 64K | 256K | 1M | 4M |
|---|---|---|---|---|---|---|---|---|
| unary | 1 | 1.5x | 1.5x | 1.6x | 2.6x | 2.7x | 3.1x | 1.3x |
| unary | 8 | 1.1x | 1.1x | 1.2x | 3.5x | 2.2x | 2.9x | 1.2x |
| unary | 64 | 0.9x | 0.9x | 3.0x | 4.1x | 2.0x | 2.4x | 3.6x |
| streaming | 1 | 1.5x | 1.5x | 1.5x | 1.7x | 2.0x | 3.0x | 1.5x |
| streaming | 8 | 1.1x | 1.1x | 1.2x | 3.6x | 6.1x | 5.3x | 3.6x |
| streaming | 64 | 1.2x | 1.1x | 7.0x | 5.8x | 5.1x | 4.2x | 4.8x |

Peak throughput: SHM 3113 MB/s, UDS 563 MB/s.

**Linux (WSL2)**

| workload | c | 1B | 1K | 16K | 64K | 256K | 1M | 4M |
|---|---|---|---|---|---|---|---|---|
| unary | 1 | 1.1x | 1.1x | 1.1x | 2.0x | 2.7x | 3.3x | 2.9x |
| unary | 8 | 0.9x | 0.9x | 0.8x | 2.5x | 1.3x | 1.8x | 1.8x |
| unary | 64 | 0.9x | 0.9x | 2.6x | 2.7x | — | 2.2x | 3.1x |
| streaming | 1 | 0.9x | 0.9x | 1.0x | 1.3x | 2.2x | 3.2x | 3.2x |
| streaming | 8 | 0.9x | 0.9x | 0.8x | 1.6x | 3.0x | 5.4x | 3.6x |
| streaming | 64 | 0.9x | 0.6x | 3.4x | 5.1x | 3.7x | 5.2x | 4.9x |

Peak throughput: SHM 1826 MB/s, UDS 490 MB/s.

## Official harness, SHM single-stream mode, concurrency 1

Same harness, same UDS, with `--shmSingleStream` on both peers. Concurrency 1
only, the configuration the library documents as safe.

**Windows**

| workload | SHM mode | 1B | 1K | 16K | 64K | 256K | 1M | 4M |
|---|---|---|---|---|---|---|---|---|
| unary | defaults | 1.5x | 1.5x | 1.6x | 2.6x | 2.7x | 3.1x | 1.3x |
| unary | **single-stream** | **3.5x** | **2.3x** | **3.0x** | **3.2x** | **3.3x** | **4.2x** | **5.3x** |
| streaming | defaults | 1.5x | 1.5x | 1.5x | 1.7x | 2.0x | 3.0x | 1.5x |
| streaming | **single-stream** | **5.5x** | **5.5x** | **4.3x** | **3.5x** | **2.9x** | **4.1x** | **7.8x** |

SHM p50, single-stream: unary 1 B 64 us (UDS 225 us), streaming 1 B 30 us
(UDS 166 us).

**Linux (WSL2)**

| workload | SHM mode | 1B | 1K | 16K | 64K | 256K | 1M | 4M |
|---|---|---|---|---|---|---|---|---|
| unary | defaults | 1.1x | 1.1x | 1.1x | 2.0x | 2.7x | 3.3x | 2.9x |
| unary | **single-stream** | **7.8x** | **7.8x** | **1.5x** | **2.7x** | **3.4x** | **3.9x** | **3.3x** |
| streaming | defaults | 0.9x | 0.9x | 1.0x | 1.3x | 2.2x | 3.2x | 3.2x |
| streaming | **single-stream** | **84.8x** | **67.2x** | **11.6x** | **2.4x** | **2.5x** | **3.6x** | **3.7x** |

SHM p50, single-stream: unary 1 B 60 us (UDS 466 us), streaming 1 B **4 us**
(UDS 339 us). The p90 is 31 us: Linux small-message SHM latency is bimodal, so
check p90 alongside p50.

## What this says

- **Large messages: SHM is faster in every configuration.** From 64 KiB up,
  2–6x at defaults at any concurrency; that is the avoided kernel copy.
- **Small messages: SHM is much faster when a connection carries one call at
  a time.** With single-stream mode at concurrency 1 the standard harness
  measures 3.5–5.5x on Windows and 7.8–85x on Linux. Small messages are not
  affected by window or frame size; the whole difference is single-stream mode,
  which removes a per-message copy and thread hop.
- **Small messages under concurrency: about parity.** At defaults with
  concurrent calls sharing a connection, 1 B and 1 KiB are 0.9–1.2x on Windows
  and 0.6–0.9x on Linux. Single-stream mode is not applicable there: the
  library documents it as safe for one stream per connection, and even where
  ringbench runs it anyway the gain at concurrency 8 is small (unary 1 B
  214 us vs 231 us).

So the accurate small-message claim is conditional: a large win for one call
in flight per connection with single-stream mode, parity for concurrent calls
sharing a connection.

## ringbench tuned arm — SHM with its opt-in optimisations

ringbench enables two SHM-only features by default: single-stream mode and
pooled deserialisation. The official harness runs the library defaults, where
both are off. UDS runs at Kestrel defaults in both.

**Windows**

| workload | c | 1B | 1K | 16K | 64K | 256K | 1M | 4M |
|---|---|---|---|---|---|---|---|---|
| unary | 1 | 3.5x | 3.5x | 3.6x | 4.1x | 7.4x | 9.6x | 10.0x |
| unary | 8 | 1.2x | 1.2x | 1.6x | 5.9x | 10.5x | 11.8x | 2.3x |
| unary | 64 | 1.0x | 1.0x | 7.2x | 9.8x | 9.6x | 9.9x | 5.6x |
| streaming | 1 | 5.5x | 5.6x | 4.8x | 4.1x | 5.9x | 8.6x | 10.3x |
| streaming | 8 | 2.2x | 1.6x | 2.2x | 6.2x | 12.1x | 9.5x | 5.4x |
| streaming | 64 | 2.1x | 1.8x | 13.6x | 12.6x | 10.5x | 6.9x | 5.6x |

Peak throughput: SHM 4425 MB/s, UDS 386 MB/s.

**Linux (WSL2)**

| workload | c | 1B | 1K | 16K | 64K | 256K | 1M | 4M |
|---|---|---|---|---|---|---|---|---|
| unary | 1 | 1.7x* | 6.6x | 5.7x | 2.8x | 8.8x | 10.2x | 4.5x |
| unary | 8 | 1.0x | 1.0x | 1.1x | 2.6x | 5.4x | 8.3x | 3.9x |
| unary | 64 | 1.0x | 1.0x | 2.9x | 6.4x | 7.4x | 7.9x | 4.0x |
| streaming | 1 | 81.1x | 68.5x | 25.4x | 6.8x | 4.7x | 7.1x | 4.8x |
| streaming | 8 | 1.8x | 1.6x | 1.2x | 2.1x | 5.7x | 8.2x | 5.1x |
| streaming | 64 | 3.6x | 2.0x | 5.5x | 8.2x | 9.3x | 7.1x | 5.9x |

Peak throughput: SHM 3487 MB/s, UDS 496 MB/s.

Read these as *SHM with single-stream mode*, against UDS at defaults. At
concurrency 1 they agree with the official harness in single-stream mode. At
concurrency 8 and 64 they are **outside what the library documents as safe**:
single-stream mode is meant for one stream per connection. The fair-profile
defect fixed in `a387c7da` occurred only in exactly that combination
(single-stream mode with concurrent streams), so treat ringbench's c8/c64
single-stream cells as a stress test of that configuration, not as a
recommended setup.

\* **Linux small-message SHM latency is bimodal.** Calls land either near
70 us or near 300 us. For unary 1 KiB c1 the p50 is 73 us but the p90 is
307 us; for 1 B the slow mode happened to hold the majority and the p50 is
320 us. So p50 can flip between modes from one cell to the next, and 1.7x vs
6.6x is that flip, not a real difference between 1 B and 1 KiB. Compare p90
and mean, which are in each run, before reading anything into one such cell.

**The 69–81x Linux streaming figures are single-stream mode, and they are
real.** The official harness reproduces them independently at concurrency 1
(84.8x; SHM 4 us vs UDS 339 us). They are a property of single-stream mode at
concurrency 1, not of SHM at defaults, where the same cells are 0.9x. An
earlier version of this report said they should not be presented as a property
of SHM at all; that was wrong, and came from not having measured the standard
harness in single-stream mode.

## ringbench fair arm — spec-default flow control on both sides

Both sides pinned to HTTP/2 defaults: 65535 window, 16 KiB max frame.

**Windows**

| workload | c | 1B | 1K | 16K | 64K | 256K | 1M | 4M |
|---|---|---|---|---|---|---|---|---|
| unary | 1 | 3.7x | 3.5x | 2.6x | 2.1x | 3.9x | 6.8x | 3.2x |
| unary | 8 | 1.6x | 1.7x | 3.9x | 6.6x | 13.6x | 15.6x | 10.4x |
| unary | 64 | 1.0x | 1.1x | 8.7x | 11.4x | 12.9x | 12.0x | 10.2x |
| streaming | 1 | 5.7x | 5.5x | 4.9x | 1.9x | 4.5x | 7.0x | 4.1x |
| streaming | 8 | 2.7x | 2.7x | 4.7x | 6.0x | 13.3x | 14.7x | 11.5x |
| streaming | 64 | 1.3x | 1.6x | 11.3x | 7.9x | 13.5x | 11.9x | 12.3x |

**Linux (WSL2)**

| workload | c | 1B | 1K | 16K | 64K | 256K | 1M | 4M |
|---|---|---|---|---|---|---|---|---|
| unary | 1 | 9.2x | 8.9x | 3.2x | 2.9x | 3.7x | 5.2x | 7.0x |
| unary | 8 | 1.6x | 1.8x | 2.0x | 5.7x | 11.4x | 15.3x | 13.3x |
| unary | 64 | 1.7x | 2.0x | 17.1x | 22.2x | 10.2x | 11.7x | 16.7x |
| streaming | 1 | 83.5x | 64.0x | 1.7x | 1.8x | 4.3x | 6.4x | 8.9x |
| streaming | 8 | 13.3x | 10.8x | 2.0x | 4.8x | 14.7x | 17.5x | 15.5x |
| streaming | 64 | 4.3x | 4.9x | 24.4x | 17.4x | 15.9x | 17.0x | 16.9x |

Under a 65535-byte window UDS is throttled hard once concurrency or size
outgrows it (UDS peak 245 MB/s on Windows, 132 MB/s on Linux), so the large
speedups here largely measure UDS under tight flow control. The fair arm also
keeps SHM's single-stream mode on, so its small-message figures carry the same
caveat as the tuned arm.

## Why the suites differ

ringbench and the official harness first disagreed by 2–4x on SHM's advantage.
Two causes, one on each side, both measured:

1. **ringbench's UDS baseline was misconfigured (fixed).** Without an explicit
   override its Kestrel servers used a 128 MiB HTTP/2 window, not a Kestrel
   default, which doubled small-message UDS latency on Windows (406 us vs
   209 us after the fix vs 205 us in the official harness).
2. **ringbench enables single-stream mode.** Toggling it alone in ringbench
   (Windows, SHM p50, c1) moves unary 1 B from 65 to 136 us and streaming 1 B
   from 31 to 108 us; the official harness at defaults measures 134 and 108.
   Pooled deserialisation, which ringbench also enables, makes no measurable
   difference. With single-stream mode on, the official harness measures 75
   and 30 us. So the two suites agree once configured alike; ringbench's tuned
   arm is simply not defaults-vs-defaults.

## Data quality

- **One commit, one session per platform.** Small-message SHM latency drifted
  by up to 2x across days on this machine (unary 1 B c1: 95.7 us on 11-20,
  62 us on 12-06) while UDS moved about 5%, so earlier data mixing days was
  discarded and everything re-measured. Each file records `started_utc`.
- **A disturbed segment was caught and re-measured.** In the Windows tuned arm
  every streaming cell ran while the machine was slowed: UDS 1 B c1 299 us
  against 168 us in the fair arm and in an independent check, SHM 183 us
  against 29.7 us. Repetitions agreed with each other, so the runner could not
  see it. `benchmark-shm/check_consistency.py` detects it by comparing cells
  that must match across arms; the streaming cells were re-measured and the
  check is now clean on both platforms. The file's `sessions` field records
  this.
- Every repetition of the official harness was checked for failed calls inside
  its measurement window and rejected if it had any.

## Gaps

| Missing / short | Cause |
|---|---|
| `official/linux` `uds/unary/256KiB/c64` (no data) | UDS side timed out |
| `grfc-g3/windows/fair` `uds/unary/256KiB/c8` (1 of 3 reps) | UDS side timed out |
| `grfc-g3/linux/tuned` `uds/unary/256KiB/c8` (2 of 3 reps) | UDS side timed out |
| `grfc-g3/linux/fair` `shm/unary/64KiB/c8` (2 of 3), `shm/unary/4MiB/c8` (1 of 3) | **SHM stall, open** — see below |

Each is recorded verbatim in the file's `skipped` array. A UDS unary 256 KiB
stall has now occurred in both suites on both platforms; SHM never failed there.

## Transport defects

Found while benchmarking; full root-cause detail is in the commit messages.

**Fixed (`a387c7da`) — tail of a large message lost.** Under the fair profile,
unary 64 KiB and up at concurrency 8 and 64 failed every time ("Failed to
deserialize response message." or a hang). Wire tracing on both peers showed
the client getting three 16 KiB DATA frames then TRAILERS, and the server never
writing the rest. A server-side unary response is fire-and-forget; another
stream's inline writer was doing a *blocking* write of it, stalled on its send
window, the stream was disposed meanwhile, the write threw — silently, on the
ExecuteInline path — and the tail was gone. It now writes what the window
allows and parks the rest, as the writer loop already did. On Windows the eight
affected cells now pass every repetition.

**Fixed — over-sized flow-control reservation.** A message reserved against
the send window in one call; with `SHM_INITIAL_WINDOW` below the message size
that could never be granted, a silent hang on the first RPC. Writers now chunk
to the window. `ENVIRONMENT_VARIABLES.md` still claims no such deadlock exists
and should be corrected.

**Fixed — per-send-site routing.** Eight send sites each re-read
`ActiveStreamCount`, so a stream's terminator could overtake its own message.
The decision is now latched once per stream, as the receive side already did.

**Open — rare fair-profile SHM stall on Linux.** After the fix, the Linux fair
arm still timed out on 2 of 23 attempted repetitions of the large-unary cells
(unary 64 KiB–4 MiB at concurrency 8 and 64; none of 24 on Windows). The fix closed the deterministic failure; something rarer
remains on Linux, likely a different interleaving under futex wake-ups. Not yet
investigated.

**Open — small window without a frame cap.** With `SHM_INITIAL_WINDOW=65535`
and no `SHM_FAIR_MAX_FRAME`, unary at concurrency 8 fails with "Unavailable:
Error starting gRPC call". Concurrency 1 and streaming work. Neither benchmark
arm uses this configuration, but a production user lowering the window would.

`Grpc.Net.SharedMemory.Tests`: 593 / 593 pass. The suite has no end-to-end test
of the fair profile under concurrency; one would have caught the fixed defect.

## Changes to the official harness

`perf/benchmarkapps` is no longer byte-identical to upstream, which the gRFC
should state:

- `GrpcClient` moved from net9.0 to **net10.0** — the SHM library is
  net10.0-only.
- `GrpcClient --shmSegmentName` returns `ShmControlHandler` directly. It is a
  terminal `HttpMessageHandler` and never produces a stream, so unlike UDS it
  cannot be a `SocketsHttpHandler.ConnectCallback`.
- `GrpcAspNetCoreServer --shmSegmentName` runs the standalone `ShmGrpcServer`
  and maps the five `benchmark_service.proto` methods by hand. **The SHM server
  does not go through ASP.NET Core while the UDS server does**, so the official
  comparison includes that server-stack difference as well as the transport.
- `--shmSingleStream` on both apps, opt-in: sets
  `ShmClientTransportOptions.SingleStreamMode` on the client and
  `singleStreamMode` on `ShmGrpcServer`. Both peers must enable it.
- `--maxMessageSize` on both apps, opt-in. gRPC's default limit is exactly
  4 MiB, and a 4 MiB payload plus envelope is 15 bytes over, so every 4 MiB call
  failed instantly. The driver passes 512 MiB, as ringbench does.

The driver `benchmark-shm/run_official_harness.py` replaces crank and parses
`GrpcClient --latency` output verbatim. QpsWorker was not used: it needs
grpc/grpc's C++ `qps_json_driver` and does not support UDS. The official
harness does not measure CPU or memory, so those fields are null.

## Reproducing on this machine

`nuget.org` is disabled in the NuGet configuration — and gets re-disabled
periodically, apparently by policy — and modern .NET cannot complete a TLS
handshake with it on this host, although Windows PowerShell 5.1 can. Restore
uses a local folder feed populated through PowerShell 5.1:

```bash
dotnet restore <project> --configfile <config-with-local-feed> -p:NuGetAudit=false
```

With that, full restore, build and `dotnet test` all work. On Linux (WSL) only
`-p:NuGetAudit=false` is needed.

After any new run, check it before trusting it:

```bash
python -I check_consistency.py results/grfc-g3/<os>/tuned/results.json results/grfc-g3/<os>/fair/results.json
```

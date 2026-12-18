# gRFC G3 benchmark results — .NET

Shared memory (SHM) against Unix domain sockets (UDS), measured to the
maintainer's requirements:

1. **Equivalent HTTP settings on both transports** — the *equal* arm raises UDS
   to the SHM profile's flow-control settings, and every run records what is
   actually in effect in each direction, read back from the stack.
2. **Machine CPU during the runs** — busy percent of all logical CPUs over each
   measurement window, in every run of both suites.
3. **Scaling to 10, 100 and 1000** — as N concurrent calls on one connection
   (*multiplexed*) and as N independent clients with a connection each
   (*clients*).
4. **Spin** — the spin state is recorded in every file. See [Spin](#spin).

Two suites run the same matrix: the **official** gRPC .NET perf harness
(`perf/benchmarkapps`), which is the reference, and **ringbench**
(`benchmark-shm/ringbench`), which adds client and server CPU per call and
memory.

> **Preview.** The Windows data below was measured at commit `f8db88f2`.
> Several transport defects it shows have since been fixed (round 3: see
> [Transport defects and limitations](#transport-defects-and-limitations)),
> so the final data will be re-measured on the final commit, together with
> Linux. Quote these numbers only as a preview of `f8db88f2`.

**Platform status: Windows only.** Linux is the primary target and will be
measured on a dedicated Azure VM (native Linux, not WSL2) with the same command. Earlier Linux figures came from
WSL2 and are not Linux results; see [Historical data](#historical-data).

## Headline (official harness, equal arm, Windows)

SHM speedup over UDS, p50 latency. Higher is better for SHM; below 1.0x SHM is
slower.

**One call in flight per connection** (clients model, SHM single-stream mode):

| clients | 1 B | 1 KiB | 16 KiB | 64 KiB | 256 KiB | 1 MiB | 4 MiB |
|---|---|---|---|---|---|---|---|
| unary, 1 | 3.4x | 3.2x | 3.3x | 2.2x | 2.8x | 4.1x | 5.1x |
| unary, 10 | 1.1x | 1.4x | 2.5x | 2.2x | 2.5x | 3.4x | 2.7x |
| unary, 100 | 0.7x | 0.8x | 1.0x | 1.7x | · | · | · |
| unary, 1000 | 1.0x | 0.7x | 1.4x | 0.4x | · | · | · |
| streaming, 1 | 5.7x | 5.4x | 4.7x | 3.7x | 3.0x | 4.0x | 8.1x |
| streaming, 10 | 1.9x | 1.9x | 2.9x | 3.1x | 2.9x | 3.8x | 4.1x |
| streaming, 100 | 0.8x | 1.0x | 1.5x | 2.2x | · | · | · |
| streaming, 1000 | 0.6x | 0.8x | 1.6x | 0.7x | · | · | · |

**N calls sharing one connection** (multiplexed model, SHM single-stream off):

| calls | 1 B | 1 KiB | 16 KiB | 64 KiB | 256 KiB | 1 MiB | 4 MiB |
|---|---|---|---|---|---|---|---|
| unary, 1 | 1.5x | 1.5x | 1.6x | 1.7x | 2.1x | 2.6x | 1.6x |
| unary, 10 | 1.1x | 1.2x | 1.1x | 3.7x | 2.0x | 2.6x | 1.4x |
| unary, 100 | 0.8x | 0.8x | — | 3.1x | · | · | · |
| unary, 1000 | 0.3x | 0.3x | 1.8x | 3.5x | · | · | · |
| streaming, 1 | 1.5x | 1.5x | 1.6x | 1.8x | 2.1x | 2.6x | 1.5x |
| streaming, 10 | 1.1x | 1.1x | 1.5x | 4.6x | 6.0x | 4.3x | 3.1x |
| streaming, 100 | 1.8x | 1.6x | 7.8x | 4.2x | · | · | · |

`·` not in the matrix (at 100 and above only payloads up to 64 KiB run);
`—` no valid repetition (see [Gaps](#gaps)). Multiplexed streaming at 1000
cannot exist: one connection carries at most 100 streams on both transports.

What this says (at `f8db88f2`):

- **Large messages: SHM is faster at every concurrency up to 100**, 1.4-8.1x,
  with settings equalised.
- **Small messages depend on how connections are used.** One call in flight on
  few connections: SHM is much faster, 3.2-3.4x unary and 5.4-5.7x streaming at
  one client (SHM 62 µs vs UDS 209 µs, unary 1 B); ten clients 1.1-1.9x. At 100
  and 1000 clients SHM is at parity or slower (0.6-1.0x); many calls sharing one
  connection are about parity at 10, slower at 100 (0.8x) and much slower at
  1000 (0.3x, 13.4 ms vs 4.2 ms).

  These small-message results have two different kinds of cause:

  - **Protocol (holds for any implementation).** A ring transfer avoids the
    socket path's system calls and kernel copies, which is what wins at one
    call in flight. A wake still crosses processes through the OS (a named
    event on Windows, futex or eventfd on Linux), like a socket wake, so once
    the machine is CPU-bound by many connections (88-97 % busy from 10 clients
    on, both transports) the advantage per message shrinks. Each connection
    also maps its own pair of rings.
  - **Prototype implementation (fixable, partly fixed in round 3).** Queueing
    beyond the 100-stream limit woke every waiting call per freed slot: this
    is the 0.3x at 1000 calls on one connection, and is fixed (D5: 145 ms ->
    4.7 ms p50 at 1000 calls in ringbench, UDS 4.6 ms). Connection setup took
    110-210 ms, mostly writing the segment file, and dials were serialised
    (D6: 27 ms per dial; 1000 concurrent dials 16.3 s -> 4.9 s). Each
    connection still costs about 6 threads and 31 handles per process (a
    reader thread, a writer, four receive-striper threads); 1000 clients
    mean 6000 threads per process where UDS needs none. That cost, not the
    protocol, is the likely reason for parity at 100 and 1000 clients; the
    shared wait facilities that would remove it are designed, not built
    (see `../HANDOFF.md`, D6).
- **The equal arm changes little.** Raising UDS's windows moves UDS mainly at
  64 KiB and above, and by tens of percent (unary 64 KiB c1: UDS 458 µs at
  defaults, 299 µs equalised). Small-message results are the same in both arms.

## The two arms

| Setting | Direction | SHM (both arms) | UDS equal | UDS default | Equal? |
|---|---|---|---|---|---|
| Stream window | client→server | 32 MiB | 32 MiB | 768 KiB | yes |
| Stream window | server→client | 32 MiB | 32 MiB, fixed | 64 KiB growing to 16 MiB | yes |
| Connection window | client→server | 2³¹−1 (not enforced) | 2³¹−1 | 1 MiB | yes |
| Connection window | server→client | 2³¹−1 (not enforced) | **64 MiB** | 64 MiB | **no** |
| Largest DATA frame | both | 2²⁴−1 (ring ÷ 3 at the 1 MiB ring: 349,525) | **16 KiB** | 16 KiB | **no** |
| Max concurrent streams | per connection | 100 | 100 | 100 | yes |
| HPACK dynamic table | both | 0 | 0 | 4096 (responses) | yes |
| RTT / BDP pings | — | none | none | yes | yes |
| WINDOW_UPDATE cadence | — | window ÷ 4, plus credit per message | Kestrel ÷ 2, client ÷ 8 | same | **no** |

The two settings that cannot be equalised are fixed in .NET's client:
SocketsHttpHandler always sends 16 KiB DATA frames and advertises no
`SETTINGS_MAX_FRAME_SIZE` (so Kestrel may send only 16 KiB too, whatever its own
`MaxFrameSize`), and its connection receive window is a constant 64 MiB. Raising
the client's stream window to 32 MiB needs the process-wide maximum raised first
(`DOTNET_SYSTEM_NET_HTTP_SOCKETSHTTPHANDLER_FLOWCONTROL_MAXSTREAMWINDOWSIZE`); the
setter throws otherwise, so a run where it did not apply would fail rather than
pass silently. Every run's `http2` field records these values per direction:
Kestrel's are read back from the server, the client's from the configured
handler.

## Matrix

- Transports SHM and UDS. Workloads unary and ping-pong streaming.
- Payloads 1 B, 1 KiB, 16 KiB, 64 KiB, 256 KiB, 1 MiB, 4 MiB; at 100 and 1000
  only up to 64 KiB.
- Concurrency 1, 10, 100, 1000, in two models:
  - **multiplexed**: one client, one connection, N concurrent calls; SHM
    single-stream mode off; SHM restricted to one connection so calls beyond 100
    queue, as on SocketsHttpHandler.
  - **clients**: N clients in one client process, each with its own channel and
    connection and one call in flight; SHM single-stream mode on (its valid use).
    At 100 and 1000 the SHM ring is 1 MiB per direction (at the 64 MiB default,
    1000 clients would need 128 GiB). At `f8db88f2` clients connected one at a
    time before the cell; from round 3 they connect all at once and each cell
    records the connect timings (`connect`).
- Client and server in separate processes; a fresh server for every cell, and in
  the official harness a fresh client for every repetition.
- 5 s warmup, 30 s measurement, 3 repetitions, median.

## Files and provenance

All files: commit **`f8db88f2d5cc6ca68d300a25aba79deb23eb9046`**, clean tree,
**.NET runtime 10.0.16** throughout (SDK 10.0.405, a private install), Windows,
16 logical CPUs.

| File | Cells | Session (UTC) |
|---|---|---|
| `g3/windows/ringbench/default/results.json` | 167 | 2026-12-09 11:58 – 22:39, arms alternating |
| `g3/windows/ringbench/equal/results.json` | 167 | same session |
| `g3/windows/official/default/results.json` | 165 | 2026-12-09 22:39 – 2026-12-10 10:50, arms alternating |
| `g3/windows/official/equal/results.json` | 167 | same session |

Later blocks in `blocks_started_utc` (2026-12-10 10:52-12:20) are the
re-measurements listed below.

**The arms alternate.** Each suite runs in blocks of one (model, workload,
payload) group, about 15 minutes per arm, switching arm every block and flipping
which arm goes first. Each file lists its blocks in `blocks_started_utc`.
Small-message SHM latency drifts with the time of day on this machine; a first
run that measured each arm for hours on its own found identical SHM
configurations 20-50 % apart in 19 cells, and was discarded (also because a
Visual Studio update replaced the machine's .NET runtime mid-run). With the arms
alternating, the same check flags 2 of 83.

**Re-measured cells** are listed in each file's `remeasured` field:

- Official harness, clients unary 1 KiB and 16 KiB, both arms: between
  2026-12-10 04:12 and 05:17 UTC everything ran 1.5-3x slow, UDS as well as SHM
  (the machine was disturbed). Both arms of both groups were re-measured as
  adjacent blocks.
- ringbench, three UDS clients-c1000 cells that could not start (see
  [Gaps](#gaps)), measured afterwards in a fresh process.

Same commit and runtime in every case.

## Machine CPU

`system_cpu_percent` is busy percent of all 16 logical CPUs during the
measurement window, median over repetitions; `system_cpu_busy_cores` the same in
cores. ringbench also gives `cpu_us_per_op`, client plus server process CPU per
call.

Unary 1 B, equal arm, ringbench:

| model | c | SHM p50 | UDS p50 | SHM CPU/call | UDS CPU/call | machine busy SHM / UDS |
|---|---|---|---|---|---|---|
| clients | 1 | 62 µs | 217 µs | 308 µs | 625 µs | 31 % / 22 % |
| clients | 10 | 126 µs | 194 µs | 242 µs | 288 µs | 97 % / 88 % |
| clients | 100 | 1516 µs | 1090 µs | 255 µs | 160 µs | 98 % / 91 % |
| clients | 1000 | 15991 µs | 9306 µs | 255 µs | 141 µs | 99 % / 97 % |
| multiplexed | 1 | 136 µs | 217 µs | 410 µs | 628 µs | 23 % / 24 % |
| multiplexed | 100 | 498 µs | 403 µs | 87 µs | 68 µs | 77 % / 98 % |

At one call in flight SHM costs about half the CPU per call of UDS. From 100
connections up it costs more, and both transports keep the machine near
saturation from 10 clients on, so latency there reflects CPU cost as much as
transport.

**From round 4 on** (not in the preview files above) machine CPU excludes
hypervisor steal: on Linux `system_cpu_percent = 100 * (total - idle - iowait
- steal) / total` over `/proc/stat`, and steal is reported on its own as
`steal_pct` (null on Windows, which has no steal counter); the formula is in
each file's `system_cpu_method`. Each file also records host quiescence (rules
in `benchmark-shm/g3_host.py`, the same as Go's):

- `blocks[]`: per driver block, a 3 s idle baseline (`baseline_busy_cores`,
  `baseline_steal_pct`, `baseline_waited_s`; the driver waits up to 600 s for
  a quiet host: at most 0.5 busy cores, at most 1 % steal and no benchmark
  process, then measures anyway with `baseline_wait_timeout`) and the anchor
  cell (equal arm, UDS unary 1 B c1 multiplexed: `p50_us`,
  `reference_p50_us` = the preset's first anchor, `drift_pct`, `flagged` above
  10 %).
- Per repetition (`runs[].repetitions_detail[]`): `p50_us`, `p99_us`, `rps`,
  `utc`, `block`, `steal_pct`, `baseline_busy_cores`, `other_busy_cores`
  (machine busy cores minus the benchmark's own client + server process cores:
  `cpu_us_per_op * rps` in ringbench, process CPU sampled by the driver in the
  official suite), `anchor_drift_pct`, `flags` (`other_load` above 0.5 core,
  `anchor_drift`, `baseline_wait_timeout`), `client_threads` /
  `server_threads` (largest thread count sampled, Linux), `wake`
  (`configured` / `observed`, SHM only) and `refused_streams_sent` /
  `refused_streams_received`, and in ringbench `ring_lag_bytes` (the largest
  WriteIdx - ReadIdx left on any ring of the cell's SHM connections within
  1 s after the window's traffic stopped; anything but 0 is flagged
  `ring_lag`: consumed bytes that were never published). Runs carry the
  medians (`max` for refused streams), `rps`, `host_flags` and
  `host_flagged_reps`.
- UDS servers (ringbench, perf GrpcAspNetCoreServer) listen with an accept
  backlog of 4096 (capped by `net.core.somaxconn`, as Go listens): with
  Kestrel's default 512, 1000 clients dialing at once failed with EAGAIN.
- `wake.observed` (Linux SHM): eventfd descriptors of the client and server
  processes, against a baseline before the connections, plus the segment's
  `.fds.sock` files; at least 2 eventfds per connection in each process and
  one socket per connection is `eventfd`, otherwise `futex`. An eventfd preset
  fails a repetition that observed anything else (recorded in `err` and
  `skipped`). Windows is always `windows-named-event`.
- `host_kind` (`vm-hyperv`, `vm`, `wsl2`, `physical:<model>`, `unknown`) and
  `host_note` (the driver's `--host-note`), and `throughput_unit`:
  `throughput_mb_per_s` is MiB/s (2^20 B), one direction, in both suites.

## Spin

- **Windows, recorded in every file:** no spin. The ring's adaptive wait spin is
  off unless `SHM_WIN_ALLOW_SPIN=1`; the writer loop spins 0 iterations. Both runs
  refuse to start with any `SHM_*` variable set.
- **What remains**, no switch: one `Thread.Yield` per writer idle-to-blocked
  transition on single-stream connections (clients model); .NET's default
  `ManualResetEventSlim` spin (35) on some waits. At `f8db88f2` the writer also
  busy-waited while frames were parked for flow-control credit; fixed in round
  3 (D7). The full list of spin and polling sources is in
  `src/Grpc.Net.SharedMemory/ENVIRONMENT_VARIABLES.md`.
- **Linux spun by default at `f8db88f2`:** the futex path spun 2,000-10,000
  iterations before blocking. From the round-3 close-out it does not
  (`SHM_FUTEX_SPIN_ITERATIONS` unset = 0). From round 4 the Linux default wake
  is eventfd (never spins); `--shm-profile futex` measures the futex fallback
  (`SHM_EVENTFD_WAKE=0`) and `--shm-profile spin` the futex wait with the old
  adaptive spin (2,000-10,000 iterations, starting at 3,000, never below
  2,000), both as recorded presets for comparison with the default. The .NET
  and Go `spin` presets differ (Go: adaptive spin of at most 2,000 iterations
  on its eventfd wake): compare each with its own language's default, not
  with each other cell by cell.
- **ReceiveStriper:** off by default since round 4 (D9: it made multiplexed
  c100 2-3x slower than UDS); with `SHM_RECEIVE_STRIPER=1` its threads wait
  on a `Task` (`GetAwaiter().GetResult()`), which spins briefly before it
  parks. Every file's `spin.notes` lists the spin sources.

## Scaling costs measured along the way

- **Connection setup** (at `f8db88f2`): an SHM connection took about 110-130 ms
  to establish on Windows (1000 sequentially in 111-131 s), UDS about 1.3 ms.
  Round 3 (D6) brings one dial to ~27 ms, most of the rest being on-access
  antivirus scans of the two file opens.
- **Per-connection resources:** about 6 threads and 30 handles in each process.
  Tearing 1000 down takes about 10 s; in 3 of 16 cases a 1000-client UDS cell
  started right after one in the same ringbench process could not complete its
  dials, which is why those cells were re-measured. Cause not established beyond
  that.

## Data quality

`benchmark-shm/check_consistency.py` compares pairs that must agree: SHM in every
cell across the arms (identical configuration), UDS 1 B and 1 KiB at
concurrency 1 across the arms, and UDS multiplexed against clients at
concurrency 1 within each arm.

| Suite | SHM across arms | UDS small, across arms | UDS mux vs clients |
|---|---|---|---|
| official | 2 of 83 flagged (1.28x, 1.21x) | 0 of 8 | 0 of 28 |
| ringbench | 2 of 83 flagged | 0 of 8 | 2 of 28 |

Explained:

- **SHM unary 4 MiB c10 multiplexed is unstable in ringbench.** It measured
  56.6 ms in one arm and 22.7 ms in the other; in ten fresh processes afterwards
  it measured 25-28 ms every time. The official harness measures 49-57 ms
  consistently with its own application stack. Do not draw conclusions from
  this cell.
- **ringbench UDS 4 MiB c1, clients vs multiplexed** (19-21 vs 15 ms): ringbench
  measures UDS in the same client process right after the SHM cell, and this cell
  carries that over. The official harness, which uses a fresh client per
  repetition, shows 15.8 vs 15.3 ms. Use the official value.
- **Multiplexed c1000, SHM:** official 13.4 ms, ringbench 147 ms. Both are far
  behind UDS (4.2-4.8 ms); the size of the gap is suite-dependent. Use the
  official value.

## Gaps

Every failure is recorded verbatim in the file's `skipped` field. They are of
four kinds:

| Kind | Where | Cause |
|---|---|---|
| `max concurrent streams exceeded` | SHM, multiplexed, c100 and some c1000 | **Transport defect** (limitation 4): official unary 16 KiB c100 has no valid repetition in either arm |
| Timeout | UDS, unary 64 KiB-4 MiB, a few repetitions | **Kestrel**: the handler runs, the response is never sent (below) |
| Start failure | three ringbench UDS clients-c1000 cells | after an SHM 1000-client cell in the same process; re-measured |
| Not in matrix / not runnable | by design | high-concurrency payload rule; multiplexed streaming at 1000 |

### The UDS stall is Kestrel's

Unary 64 KiB-4 MiB over UDS occasionally never completes, in both suites, on
both platforms seen so far; TCP loopback through the identical stack never did
(0 of 40 against 3 of 28). Traced with HTTP/2 frame logging on both sides plus
call counters: for the stuck call the client sent the whole request (HEADERS,
16 DATA frames, END_STREAM), Kestrel logged receiving all of it, the gRPC handler
ran and returned, and **Kestrel never sent a single frame of the response** —
while answering every other stream on the connection normally. It is not the
harness and not the client. ringbench keeps the trace as an opt-in
(`RINGBENCH_H2DIAG_DIR=<dir>`).

## Transport defects and limitations

Round 3 fixed every open defect below (D1-D8 in `../HANDOFF.md`), plus a
ThreadPool starvation on connection teardown and two connection-setup costs.
The list is kept as it stood at `f8db88f2`, the commit the data above was
measured on.

Fixed in round 2, on `fix/shm-flow-control` (based on PR #22's head):

- **Writer shutdown raced inline writers** over the table of parked frames: an
  exception, a corrupted table, or a parked caller blocked forever.
- The **tail of a large message could be lost** (fair profile, concurrency 8+).
- A **reservation larger than the window hung** the first call.
- **Per-send-site routing** could let a stream's terminator overtake its message.

Open at `f8db88f2` (all fixed in round 3):

1. **Server close does not fail in-flight calls:** the client marks the
   connection closed but never completes its streams; calls wait for their
   deadline, or forever. Reproduced at default settings.
2. **A small window without a frame cap hangs** concurrent large unary calls
   (test and benchmark knobs only; the profile fixes these values).
3. **Concurrent connection establishment is unsafe:** the control segment is one
   single-producer ring pair shared by every dialer, so separate clients dialing
   at once corrupt it or consume each other's ACCEPT. Both harnesses connect
   clients one at a time to avoid it.
4. **The stream limit is not enforced cleanly:** at exactly 100 concurrent calls
   on one connection the client opens a stream before the server has released a
   finished one, and the call fails with `Unavailable`. There is no
   `REFUSED_STREAM` in the .NET server.
5. **Queueing beyond 100 calls on one connection is slow** (see headline).
6. **Per-connection cost:** about 6 threads per connection per process.
7. **Spin:** the Linux futex spin has no switch; the writer busy-waits while
   frames are parked for flow-control credit.

## Changes to the official harness

`perf/benchmarkapps` differs from upstream by opt-in flags only; without them
the behaviour is upstream's. `GrpcClient` targets net10.0 (the SHM library is
net10.0-only).

- `GrpcClient`: `--shmSegmentName`, `--shmSingleStream` (refused with more than
  one stream per connection), `--shmRingBytes`, `--shmMaxConnections`,
  `--maxMessageSize`, `--h2StreamWindow`, `--preconnect`.
- `GrpcAspNetCoreServer`: `--shmSegmentName`, `--shmSingleStream`,
  `--shmRingBytes`, `--maxMessageSize`, `--h2StreamWindow`,
  `--h2ConnectionWindow`, `--h2MaxFrameSize`, `--h2MaxStreams`,
  `--h2HeaderTableSize`. It logs the Kestrel HTTP/2 limits in effect.
- The SHM server path runs the standalone `ShmGrpcServer` and does not go through
  ASP.NET Core; the UDS path does.
- The official harness measures no process CPU or memory (`cpu_us_per_op` and
  `rss_peak_mb` are `null`); machine CPU, and from round 4 the client's and
  server's process CPU and thread counts, are sampled by the driver.
- For the driver, the SHM paths print `SHM eventfd fds before connect: N`
  (client, Linux), `SHM refused stream retries: N` (client, at the end) and
  `SHM refused streams sent: N` (server, on every change); the counters are
  internal to the transport and read by reflection (`n/a` when absent).

## Historical data

Kept in place, not to be quoted as current results:

- `grfc-g3/{windows,linux}/{tuned,fair}/`, `official/{windows,linux}/`,
  `official-single-stream/{windows,linux}/` — the previous round. Its ringbench
  arms ran SHM single-stream mode with several calls on one connection, which is
  not a valid configuration; its `max_frame_bytes` reported 22,369,621, above
  the HTTP/2 limit, a harness reporting error (the transport never sends more
  than 2²⁴−1). The single-stream (c1) results are superseded by the clients
  model at c1.
- **All `linux` directories are WSL2** (`os: linux-wsl2`), not Linux. Linux
  results are pending the run on the dedicated Azure VM.

## Reproducing

The same command on Windows (Git Bash) and Linux, from a clean tree:

```bash
bash benchmark-shm/run_g3_matrix.sh --dotnet <path to dotnet> [--shm-profile default|futex|spin|frame16k] \
  [--host-note "<host description>"] [--os-label <output label>] [--smoke]
```

**Build on the OS you measure.** The library compiles platform code with
`#if WINDOWS` / `#if LINUX` from the build machine's OS, so binaries built on
Windows fail on Linux (`PlatformNotSupportedException` in the readiness wait).
The script builds at HEAD on the machine it runs on.

`--shm-profile` selects a preset from `benchmark-shm/shm_profiles.json`; every
file records it as `shm_profile`, and non-default presets write to
`out/g3/<os>/profile-<name>/`. `futex` and `spin` run on Linux only (gated on
the detected OS; `--os-label` only names the output directory). `frame16k` is
outside the SHM/H2-1 profile, and besides capping DATA frames at 16 KiB it
turns off the inline-continuation fast path and the server's
HEADERS+DATA+trailers coalescing, so each stream frame costs one extra
thread-pool hop. `--host-note` is recorded as `host_note`. Before every block
the driver waits for a quiet host, takes the idle baseline and runs the
anchor cell (see [Machine CPU](#machine-cpu)); a block whose cells are all
measured is skipped. `--smoke` runs a few-minute check of the same path.

It builds at HEAD (and refuses stale binaries), refuses any `SHM_*` variable
other than the preset's,
alternates the arms, resumes an interrupted run, stops if the installed .NET
runtimes change, and ends with the consistency check. Results go to
`benchmark-shm/out/g3/<os>/`; about 24 hours on this machine.

On this Windows machine nuget.org is disabled by policy and modern .NET cannot
complete a TLS handshake with it; restore uses a local package folder fed via
Windows PowerShell 5.1. A Visual Studio update also removed the machine's .NET
10 SDK mid-run, so the run uses a private SDK in the user profile.

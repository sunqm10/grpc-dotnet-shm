# Grpc.Net.SharedMemory — environment-variable reference

This document enumerates the environment variables that influence the
shared-memory transport at runtime. **All variables are opt-in** and the
**production default behaviour does not require any of them to be set**.
The transport works out-of-the-box; these knobs exist for benchmarking,
diagnostics, and incremental rollout of new wake paths.

> ⚠️ These knobs are **read once at process load** (during static field
> initialization). Setting them after the library has touched
> `ShmConstants` / `Segment` etc. has no effect.

## Production wake / flow-control toggles

| Variable | Default | Purpose |
|---|---|---|
| `SHM_WIN_ALLOW_SPIN` | unset (=disable spin) | Legacy escape hatch on Windows. When set to `1`, restores the pre-2026 adaptive outer-spin behaviour in `ShmRing.WaitForData` / `WaitForSpace`. Costs ~5 % unary RT but recovers ~5.5× streaming-0B RT in pathological tight ping-pong cases. Production default is now no-spin (matches the Linux eventfd protocol). |
| `SHM_EVENTFD_WAKE` | unset (= eventfd on Linux) | Linux only. Data segments use the eventfd / SCM_RIGHTS wake (see `LinuxDataSegWaker`) by default, the gRFC G3 Linux mechanism and Go's default; `0` selects the futex fallback. Control segments always use the futex path and exchange no eventfds (gRFC G3). A creator without eventfds serves no `.fds.sock`, and its opener then uses futex too; a failed handoff with a creator that does serve one is retried within the dial's setup budget (`ConnectTimeout`). The mechanism a connection selected is reported as `ShmConnection.WakeMechanism` (`eventfd`, `futex`, `windows-named-event`). |
| `SHM_SAW_WRITERLOOP` | unset | Windows only. When set to `1`, enables the server WriterLoop's `SignalObjectAndWait` fast path: the deferred `SignalData` and the Phase 3 wait are combined into a single Win32 syscall, saving ~5–10 µs per RT under no-spin operation. |

## Diagnostic counters (zero overhead when unset)

| Variable | Effect |
|---|---|
| `SHM_WIN_DIAG=1` | Enables `WindowsRingSync.GetWinDiag()` counters: `SigData / SigSpace / SigContig / WaitData / WaitSpace / WaitContig`. |
| `SHM_DIAG_WRITERLOOP=1` | Enables `ShmFrameWriter.GetPhase3Waits()` count. Used to gauge the upside of `SHM_SAW_WRITERLOOP`. |
| `SHM_DIAG_HOPTIMING=1` | Enables `ShmGrpcStream.GetHopDiag()` measurement of reader-thread → user-thread channel hop latency. |
| `SHM_EVENTFD_DIAG=1` | Enables `LinuxDataSegWaker.GetDiag()` + `LinuxEventfdRingSync.GetSignalDiag()` + request-kind counts. Used to attribute time inside the Linux eventfd wake path. |

## Performance experiments (opt-in)

| Variable | Default | Effect |
|---|---|---|
| `SHM_CHANNEL_INLINE` | unset | When set to `1`, lets the `Channel<InboundFrame>` slow-path schedule its continuation **synchronously on the reader thread**, skipping the .NET `ThreadPool` dispatch (~10–15 µs/RT on Windows). Auto-disabled when strict-fair mode is active (multi-frame DATA + sync continuations + LazyChainRos sync-pull could self-deadlock the reader). |

## Internal tuning knobs (advanced)

These are read-once-at-load knobs that override otherwise-baked-in defaults. Setting them is normally not necessary; they exist for benchmark tuning or repro of niche regressions.

| Variable | Default | Effect |
|---|---|---|
| `SHM_INITIAL_WINDOW` | `33554432` (32 MiB) | **Test and benchmark knob, not a deployment setting** (see below). Initial per-stream HTTP/2 window (= per-stream `InFlow` limit and `WindowUpdateBatchThreshold` denominator). Capped to `int.MaxValue`. Both peers read it from their own environment, nothing is negotiated, so they must agree. |
| `SHM_WRITER_SPIN_ITERATIONS` | `0` (no spin; capped at `SpinIterationsMax=10000`) | Spin budget for the WriterLoop before falling through to a kernel wait. Positive values trade CPU for tighter ping-pong latency under low-contention bench workloads. Unrelated to the ring's adaptive wait spin (`SHM_FUTEX_SPIN_ITERATIONS`). |
| `SHM_FUTEX_SPIN_ITERATIONS` | unset (= `0`, no spin, on Linux) | The ring's pre-wait spin: before a ring reader or writer blocks for data or space it can poll the ring indices. Only wait primitives that do not opt out spin at all, which is the **Linux futex** wait (eventfd and Windows events never spin; `SHM_WIN_ALLOW_SPIN=1` re-enables it on Windows, where unset keeps that switch's adaptive spin). `0` or unset: no spin, block straight away. `adaptive`: the previous Linux default, adaptive between `SpinIterationsMin=2000` and `SpinIterationsMax=10000`, starting at 3,000. `N > 0`: a fixed spin of `N` iterations (capped at 10,000), no adaptation. Invalid or negative values mean unset. No spin is the default because the adaptive spin cost 2-3x the machine CPU at low concurrency and made latency 2-3x worse once cores were oversubscribed (measured on WSL2, round 3); it also matches Windows and the Go prototype. |
| `SHM_RECEIVE_STRIPER` | unset (= disabled) | **Opt-IN** knob since round 4. Set to `1` to enable the per-connection `ReceiveStriper` (4 stripe threads per connection that run the per-stream dispatch and allow inline continuations). Off by default: per received frame the reader thread had to wake a stripe thread, which made multiplexed unary 1 B c100 2-3x slower than UDS on Linux (ringbench, WSL2: 2.6-4.0 ms; off: 0.9-1.1 ms; UDS 1.4-1.6 ms) and cost 4 threads per connection. Without it consumers continue on the thread pool, so user code never runs on the reader thread. |
| `SHM_LPM_ASSERT_LOG` | unset | Path of a file to append `[SHM_LPM_ASSERT] ...` diagnostic lines to. When unset, the assertions still throw + log to stderr; setting a path adds file-based persistence for postmortem analysis. Used to catch the rare "declared=0, payload all-zero" framer corruption signature. |
| `SHM_DIAG_STRIPER=1` | Enables `ReceiveStriper.GetDiagCounters()` per-stripe enqueue + dispatch counters. Used to verify even fan-out across stripes when investigating tail-latency outliers. |

## Strict-fair benchmark mode (`--fair` in ringbench)

These together opt-into a benchmark-only mode where the SHM
transport mirrors TCP / UDS gRPC's HTTP/2 *wire-format* constraints, so
a reviewer can compare against TCP/UDS on equal terms.

| Variable | Set by `--fair` to | Effect |
|---|---|---|
| `SHM_FAIR_MAX_FRAME` | `16384` | Caps the per-DATA-frame payload at the HTTP/2 spec default `SETTINGS_MAX_FRAME_SIZE`. Large messages are split into multiple H2 DATA frames, the same way TCP/UDS gRPC would. Also gates off the `Channel<InboundFrame>` inline-continuation fast-path (`SHM_CHANNEL_INLINE`) and the server's HEADERS+DATA+Trailers coalescing so each frame is dispatched separately like TCP/UDS. |
| `SHM_DISABLE_POOLED_DESER` | `1` | Suppresses the `IPooledDeserializer` fast-path on the client so the client falls back to the stock `Grpc.Net.Client` buffered codec (which TCP/UDS use). Removes one allocation-pool advantage SHM has by default. |

> ⚠️ **These are test and benchmark knobs.** The gRFC's SHM/H2-1 profile
> fixes the flow-control parameters (32 MiB stream window, 2^31-1
> connection window, 2^24-1 maximum frame payload); deployments MUST NOT
> change them. `SHM_INITIAL_WINDOW` and `SHM_FAIR_MAX_FRAME` exist so tests
> and benchmarks can run the transport under HTTP/2 spec-default limits.
>
> **Mismatched or reduced settings have deadlocked.** Nothing is
> negotiated: each peer reads these variables from its own environment, so
> both must be set identically. Earlier versions of this note said no
> flow-control mismatch could deadlock; that was wrong. With
> `SHM_INITIAL_WINDOW` below the message size, a sender reserved the whole
> message against the window in one request that could never be granted
> and hung on the first call; and under `--fair`, unary responses larger
> than the remaining window lost their tail at concurrency 8 and above.
> Both are fixed and covered by `FlowControlProfileTests`. So is a third:
> `SHM_INITIAL_WINDOW=65535` **without** `SHM_FAIR_MAX_FRAME` let the writer
> send a DATA frame larger than the window (65,545 bytes), so 8 concurrent
> 64 KiB unary calls hung or failed with FLOW_CONTROL_ERROR; every DATA
> frame is now capped at the initial window as well
> (`FlowControlProfileTests.SmallWindowWithoutFrameCap_ConcurrentUnary`).
> Even so, set both peers identically.
>
> Connection-level FC remains elided in all modes (the ring's
> `WaitForSpace` provides connection-wide back-pressure).

## Production default summary

With no environment variables set, the transport runs:

- **No spin wait** on Windows: the ring's adaptive wait spin is off
  unless `SHM_WIN_ALLOW_SPIN=1`, and the WriterLoop spin is 0.
- **eventfd-based** wake on Linux data segments (futex fallback via
  `SHM_EVENTFD_WAKE=0`; control segments always futex). **No spin**
  before blocking on either path; `SHM_FUTEX_SPIN_ITERATIONS=adaptive`
  (or `N`) opts the futex path, and only it, into the ring's pre-wait
  spin.
- **Per-stream HTTP/2 flow control active** with a 32 MiB initial
  window (`InFlow` / `TrInFlow` + WU emission at limit/4). Connection-
  level FC remains elided — the ring's `WaitForSpace` provides
  connection-wide back-pressure.
- **No diagnostic instrumentation** in the hot path.
- **`ThreadPool`-dispatched** Channel continuations (cross-process
  fairness across many streams).
- **Pooled deserialization** on the client (peak GC reduction).
- **`ReceiveStriper` disabled** (opt-in via `SHM_RECEIVE_STRIPER=1`).

## Spin, yield and polling sources

Every place the transport spends CPU instead of blocking, with its switch.

| Where | When it runs | Amount | Switch |
|---|---|---|---|
| `ShmRing.WaitForDataAfter` / `WaitForSpace` pre-wait spin | Off by default. Linux futex only with `SHM_FUTEX_SPIN_ITERATIONS=adaptive` or `N`; Windows only with `SHM_WIN_ALLOW_SPIN=1`; never with eventfd | Adaptive 2,000-10,000 or fixed `N` `Thread.SpinWait(1)` | `SHM_FUTEX_SPIN_ITERATIONS` (unset/0 = off, `adaptive`, N = fixed) |
| `ShmFrameWriter` WriterLoop Phase 2 | Writer idle, before blocking | 0 by default | `SHM_WRITER_SPIN_ITERATIONS` |
| `ShmFrameWriter` WriterLoop Phase 2.5 | Writer idle, before blocking, single-stream connections only | One `Thread.Yield()` | none |
| `ManualResetEventSlim` waits (writer ready signal, per-stream send-quota wake) | Writer idle; a sender out of flow-control window | .NET default `SpinCount` (35) | none |
| `ReceiveStriper` stripe threads (only with `SHM_RECEIVE_STRIPER=1`) | A stripe idle, waiting for frames (`Task.Wait` on the channel's `WaitToReadAsync`) | The runtime's `Task.Wait` spin before it blocks | off by default |
| `ShmRing.Close` | Shutdown, while a waiter is inside the wait | `Thread.SpinWait(64)` until it leaves | none (shutdown only) |
| `ShmStream.Dispose` | Shutdown, while ring operations finish | `SpinWait.SpinOnce()` | none (shutdown only) |
| `ShmFrameWriter.TryCloseLease` | Shutdown, while an inline writer holds the lease | `Thread.Sleep(1)` polling, bounded | none (shutdown only) |
| Control exchange lock (`<control>.lock`) | Dial, while another client exchanges | 5 ms poll (gRFC behaviour) | none (connect only) |
| Control-ring handshake reads, segment readiness without a futex/event | Dial / accept | `Task.Delay(1)` polling | none (connect only) |
| Linux eventfd waker close, fd-pass socket connect | Teardown / connect | `Thread.Sleep(1)` / `Thread.Sleep(5)` | none (connect/teardown only) |

The writer no longer busy-waits while frames are parked for flow control: it
blocks until a WINDOW_UPDATE, a quota refund, a cancelled caller or a
removed stream can release one (`WriterParkedFrameTests`). Before, it spun a
core for as long as the peer withheld its window.

If a benchmark or smoke run misbehaves, the first thing to check is
whether any of the above variables are leaking in from the shell — many
of them visibly change steady-state behaviour.

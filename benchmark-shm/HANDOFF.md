# Handoff — gRFC G3 benchmarks, .NET, round 4 (freeze)

Review guide for the round-4 brief (N1-N12), the last round before the final
Linux measurement. Round 3's guide (D1-D8, H1-H5) follows below unchanged.
Results and their report: [`results/README.md`](results/README.md) (the
Windows data there is a preview of `f8db88f2`; only Linux is cited).

## Round 4

Every transport defect has a test that fails on the code before its fix; the
failures were run and are quoted. `src/` and `test/` are byte-identical on
both branches.

| Item | Finding(s) | Fix | Test (before -> after) |
|---|---|---|---|
| N1 | lifetimes-01/02/06, chainzc-anchor-leak-on-local-reset | Zero-copy publication rewritten: reader-local committed index; a hold is identified by its anchor and ended by CAS (late/duplicate ends are no-ops); publish `min(committed, hold base)`. Views nobody has read are copied out by the reader after 5 ms idle with a hold active (an abandoned response no longer pins the ring); the reader thread no longer touches message memory; a chain of a stream gone locally is dropped; the server streaming reader releases its request right after parsing. | `ZeroCopyLifetimeTests` (9): before, ReadIdx 1000 vs 1300 (x2), 753 KB of a 1 MiB ring lost after 3,000 messages, writer wedged (x2) |
| N2 | lifetimes-03, close-failure-zc-use-after-unmap | Segment unmapped only when no view is outstanding; ends of holds are no-ops after close | `SegmentDispose_WaitsForViewsInUse`: before, ObjectDisposedException |
| N3 | ordering-flow-03 | Server frees the slot when the client's END_STREAM arrives after its trailers or on the last message; a REFUSED retry queues at the front; the client frees its slot before delivering trailers | `StreamLimitTests` +3: before, 2 timed out (slot never freed) |
| N4 | linux-paths-01/02/04, conformance-control-segment-eventfd | eventfd is the Linux default (`SHM_EVENTFD_WAKE=0` = futex); control segments never use it; nonblocking eventfds, poll before read; fd handoff retried within the dial budget; fd-pass reply on its accept thread; readiness waits on dedicated threads; `ShmConnection.WakeMechanism`. **Lost wake** on the shared per-side eventfd (found via Go's gate): one poller per side, every drain broadcast. | `CrossProcessTests` (server in a child process: wake mechanism both ends, zero-length, shutdown, stream limit, small-window FC, control segment, 0600, lock file); `SharedWake_...NoLostWake`: before, a call stalled; `Eventfds_AreNonblocking...` |
| N5 | lifetimes-05, drain-dispose-on-reader-leaks-segment, client-never-publishes-closed | Dispose on the reader thread unmaps when the reader exits; drained pooled connection disposed off-thread; client publishes ring Closed then segment Closed; server completes its accept loop on peer loss | `ConnectionShutdownTests` +2: before, both failed |
| N6 | ordering-flow-01 | Every message parks behind its stream's deferred frames; a server stream disposed after fire-and-forget sends keeps its window (WINDOW_UPDATEs routed to it) until its trailers are written; a reset stream's parked frames are dropped | `SmallWindow_ServerStreamHandlerReturnsEarly`: before, "status OK after 131 of 200 messages" |
| N7 | ordering-flow-02 | Every send reserves min(frame, available credit) and sizes the frame to it | `SmallWindow_SmallThenLargeMessage`: before, hung |
| N8 | linux-paths-05/06 | Segment, control, .owner, .lock created 0600; listener creates .lock with raw open(2) | `SegmentFiles_AreOwnerOnly`, `ListenerStarts_WhileADialerHoldsTheExchangeLock` |
| new | (gate) | Listener dispose racing the first accept threw ThreadStateException | `ListenerDispose_RacingTheFirstAccept`: before, 3 of 3 failed |
| D9 | dotnet-ready-mux-c100-gap | ReceiveStriper off by default (see below) | ringbench A/B (below); suites pass with it off |
| test | (gate) | The scenario runner swept every `fcprofile_*` segment after a "dial" child, deleting another process's freshly accepted data segment | `ConcurrentDials_FromSeveralProcesses` (1 failure in the first gate, 0 of 15 reruns; cause found by reading the runner) |

Harness (N9/N10, with Go's field names): host quiescence (`steal_pct`
excluded from `system_cpu_percent`, `blocks[]` idle baseline, per-rep
`other_busy_cores` and `flags`, anchor cell and drift, `host_kind`,
`--host-note`), `wake {configured, observed}` read back per rep (an eventfd
preset fails a rep that fell back), per-process thread counts, refused
streams, `rps`, `repetitions_detail`, `throughput_unit`, `ring_lag_bytes`
after each window, official `max_frame` honours `SHM_FAIR_MAX_FRAME`,
absolute `--dotnet`, non-zero exit on unknown toolchain or empty blocks,
Kestrel UDS accept backlog 4096 (c1000 clients could not connect). Presets:
`default` (Linux eventfd), `futex`, `spin` (futex + adaptive spin), `frame16k`.

Decisions recorded: D2 the equal arm caps both transports at 100 streams per
connection (.NET already did); D3 eventfd default; D5 runtime 10.0.16 (no
10.0.x release contains dotnet/aspnetcore#70100 yet; the UDS default-arm
large-unary stalls stay, recorded as skipped repetitions); D6(b) per-connection
threads unchanged and recorded per process; D10 only Linux is cited; D11 the
server stacks differ (ShmGrpcServer vs Kestrel) and are documented, not
changed.

D9 (multiplexed unary 1 B c100 2-3x slower than UDS): profiled per thread on
Linux (WSL2). The client's frame-reader thread ran at ~90 % CPU because every
received frame woke one of four ReceiveStriper threads. The striper is now
off by default (`SHM_RECEIVE_STRIPER=1` restores it); consumers continue on
the thread pool. ringbench p50, striper on -> off (UDS): multiplexed unary
1 B c100 2.6-3.6 ms -> 0.9-1.1 ms (1.4-1.6 ms), c1000 24.4 -> 14.5 ms; it
also removes 4 threads per connection (clients c1000: ~6,200-7,200 -> ~2,200-
3,200 threads per process). One cell got worse: multiplexed streaming 64 KiB
c100, 3.1 -> 3.9 ms on WSL2 (and 2.4 -> 2.9 ms on a noisy Windows box). The
official harness agrees (equal arm, 3 s warmup, 10 s x 2, frozen code): c100
SHM 0.89 ms (eventfd) / 0.96 ms (futex) vs UDS 1.81 / 1.40 ms; c10 SHM 0.59 /
0.65 ms vs UDS 0.69 / 0.65 ms.

### Gate (N11), WSL2, SDK 10.0.405 / runtime 10.0.16, on the frozen code

| Check | Result |
|---|---|
| `dotnet test` (eventfd, the default) | 493 passed, 0 failed |
| `dotnet test` (`SHM_EVENTFD_WAKE=0`, futex) | 493 passed, 0 failed |
| Windows `dotnet test` | 691 passed, 0 failed |
| c100/c1000 pre-flight, ringbench + official, eventfd and futex | every cell runs (only the 4 multiplexed-streaming-c1000 cells the contract excludes are skipped); every SHM rep observed its configured mechanism; `ring_lag_bytes` 0 everywhere |
| `--smoke`, presets default / futex / spin / frame16k, both suites, both arms | 16 files, complete, 0 skipped, observed wake = configured, ring lag 0 |

Pre-flight peaks at c1000 (clients model): threads per process 3,228
(eventfd; 2,263 futex), system-wide 6,192; largest `/proc/<pid>/maps` 14,868
lines; fds per process 4,119 (eventfd) / 1,247 (futex); eventfds per process
2,002 and `.fds.sock` files 1,004 (2 eventfds and one socket per connection;
none for control segments); `/dev/shm` peak 1.5-2.0 GB. Connect time for 1000
SHM clients 1.6-2.8 s (UDS 0.2-0.5 s). Before the D9 change the same
pre-flight peaked at 7,248 threads per process and 31k maps lines.

Round-4 commits: `git log 765f8346..bench/grfc-g3` (bench) and
`git log 610b4d10..fix/shm-flow-control` (fix).

### Final Linux run

One command per preset, from a clean clone of `bench/grfc-g3` at the frozen
HEAD (repo at `$HOME/grpc-dotnet-shm`, SDK at `$HOME/.dotnet`):

```bash
cd $HOME/grpc-dotnet-shm
bash benchmark-shm/run_g3_matrix.sh --dotnet $HOME/.dotnet/dotnet --shm-profile default  --host-note "Azure Standard_D16as_v5, dedicated"
bash benchmark-shm/run_g3_matrix.sh --dotnet $HOME/.dotnet/dotnet --shm-profile futex    --host-note "Azure Standard_D16as_v5, dedicated"
bash benchmark-shm/run_g3_matrix.sh --dotnet $HOME/.dotnet/dotnet --shm-profile spin     --host-note "Azure Standard_D16as_v5, dedicated"
bash benchmark-shm/run_g3_matrix.sh --dotnet $HOME/.dotnet/dotnet --shm-profile frame16k --host-note "Azure Standard_D16as_v5, dedicated"
```

Prerequisites: x86-64; .NET SDK 10.0.405 (runtime 10.0.16) via
`dotnet-install.sh --version 10.0.405 --install-dir $HOME/.dotnet`; network
access to nuget.org for the first restore; git, python3 >= 3.9, procps;
`ulimit -n` >= 8192 (peak 4,119 fds per process), tasks/threads >= 20k for
the user (peak ~6.2k system-wide), `vm.max_map_count` >= 65530 (peak 15k),
`net.core.somaxconn` >= 4096 (UDS servers listen with backlog 4096),
`/dev/shm` with >= 4 GiB free and no `grpc_shm_*` leftovers. Run
`dotnet test test/Grpc.Net.SharedMemory.Tests -c Release` (expect 493 passed)
and each preset with `--smoke` first.

## Round 3 (reference)

### Branches (no PR opened)

| Branch | HEAD | Base | Contents |
|---|---|---|---|
| `fix/shm-flow-control` | `610b4d10` | `08954dc1` (PR #22 head) | `src/` and `test/` only: transport fixes and tests |
| `bench/grfc-g3` | see `git log` | `08954dc1` | the same transport commits plus benchmark tools, results, docs |

`src/` and `test/` are byte-identical between the two branches (checked after
every cherry-pick). Both are pushed to `myfork`.

Round-3 transport commits (bench / fix):

| Item | bench | fix |
|---|---|---|
| D8 | `8bcd323c` | `53e003d7` |
| D3 | `37ed1f07` | `e4d7e50b` |
| D6 (client-ready event) | `8330f812` | `1351f6e7` |
| D1 | `1933e6ec` | `daca862e` |
| D4 | `f0299d2f` | `fe7c3d77` |
| ThreadPool starvation (new) | `95d256ee` | `a41b2fb5` |
| D2 | `9227ae17` | `7c021692` |
| D7b | `e422e0c9` | `552bdb21` |
| D7a/c | `ad246fb4` | `9e3f8261` |
| D5 | `f061982e` | `b68fdf8d` |
| D6 (segment cost) | `b30f44bd` | `275b4043` |
| D6 (concurrent accept) | `df6dc14c` | `772ad102` |
| D6 (in-process lock hand-off) | `aca4d9f6` | `7bd18ad5` |
| Zero-length messages (close-out) | `201d763f` | `0af190cc` |
| No spin by default (close-out) | `d0fcc9cf` | `610b4d10` |

Harness: `5fa27995` (H1, H2), plus the docs commit.

Tests: **Windows 660 passed, 0 failed, 0 skipped; Linux (WSL2 build) 460
passed, 0 failed.** Every defect has a test that fails on the code before its
fix (shown below); the `[Ignore]`d tests from round 2 are all enabled.

## D1-D8

**D1 — in-flight calls when the server goes away. Fixed.** A peer that closes
its ring, or a GOAWAY, now ends every in-flight stream with
`ShmConnectionLostException` (an `IOException`, so Grpc.Net.Client reports
`Unavailable`). GOAWAY carries Last-Stream-ID (the server sends the highest
stream it accepted): streams above it are marked *unprocessed* (safe to
retry); without a GOAWAY the outcome is *unknown*. The server's own shutdown
status is `Unavailable` ("Server shutting down"), not `Cancelled`. Dial
failures against a vanishing server map to `ShmEndpointUnavailableException`.
Tests: `ConnectionShutdownTests` (3), `Http2CodecTests` GOAWAY round trip,
`ServerClose_InFlightCallsFailWithoutLocalDispose` (was `[Ignore]`d: calls
hung). No transport-level replay is added (gRFC).

**D2 — small window without a frame cap. Fixed.** With
`SHM_INITIAL_WINDOW=65535` and no frame cap the writer sent 65,545-byte DATA
frames, above the window: calls hung or failed with `FLOW_CONTROL_ERROR`.
`ShmConstants.MaxDataFramePayload` (min of 2^24-1, the frame cap, the initial
window) now bounds every DATA frame size. `SmallWindowWithoutFrameCap_ConcurrentUnary`
(both modes) un-ignored.

**D3 — control exchange lock. Implemented as the gRFC specifies.**
`<control path>.lock`; Linux `open(2)` + `flock(LOCK_EX|LOCK_NB)`, Windows
`LockFileEx` exclusive over offset 0, length 2^64-1, polled every 5 ms as in Go;
held from before CONNECT until the response is consumed (or cancel/deadline),
released before the data segment is opened. The listener creates and unlinks
`.lock` and never holds it. **`FileShare.None` on Linux:** verified on WSL
(`/proc/locks` shows `FLOCK ADVISORY WRITE` while the stream is open;
`flock -n -x` fails while held and succeeds after) — .NET implements
`FileShare` with `flock` held for the stream's lifetime, so a .NET stream on
the lock file would itself hold (or conflict with) the exchange lock. The
lock file is therefore opened with raw `open(2)` on Linux, and endpoint
ownership uses a separate `<control path>.owner` file (`FileShare.None` on
both OSes; Windows previously had no ownership check).
Tests: 32 concurrent clients in one process, 4 processes x 8 clients released
at the same instant, listener never holds the lock, exclusivity, second
listener refused. Both harnesses now connect concurrently (H2).

**D4 — REFUSED_STREAM. Fixed.** The server answers a stream beyond its limit
(or while draining) with RST_STREAM(REFUSED_STREAM); it frees a stream's slot
when it sends trailers, counting streams per RFC 7540 §5.1.2, not when the
stream object goes away; the client treats a refused stream as unprocessed
and retries unary calls (backoff 0/10/50 ms; streaming calls surface
`Unavailable`). Tests: `StreamLimitTests` (deterministic slot-timing test
timed out before the fix; refused-not-cancelled; refused unary retried).

**D5 — queueing beyond 100 calls on one connection. Fixed.** Every freed
stream slot woke every queued call; ~900 raced for one slot and all but one
threw and retried. Now FIFO, one wake per freed slot, no overtaking.

| ringbench, multiplexed unary 1 B, Windows | before | after | UDS |
|---|---|---|---|
| SHM c1000 p50 | 145-152 ms | 4.6-4.8 ms | 4.6-4.8 ms |
| SHM c1000 p99 | ~1 s | 27-33 ms | 9-10 ms |
| SHM c1000 calls in 10 s | 46-48 k | 1.34-1.59 M | 1.9-2.0 M |
| SHM c100 p50 | 745-786 µs | 774-791 µs | 400-420 µs |

Test `QueueBeyondTheStreamLimit_WakesOneWaiterPerFreedSlot`: 400 calls on one
100-slot connection, 5 s: before 192,160 slot races for 91,185 calls; after
0-1. (c100 is unchanged: no queueing there; its gap to UDS is a separate,
unexplained cost.)

**D6 — per-connection cost. Connection setup fixed; shared wait facilities
designed, not implemented.**

(a) Inventory and profile. Per connection, per process: **6 threads**
(frame-reader thread, WriterLoop, 4 ReceiveStriper threads) and **~31
handles** (file, section, 6 named events, cancellation wait handle, kernel
ready signal, thread handles). Measured: 50 connections in one process
(both sides) add 605 threads and 3,126 handles, 12.1 threads and 62.5 handles
per connection pair. Connect profile, one dial: the client-ready wait used
`WaitOnAddress`, which cannot be woken across processes (100 ms timeout
polls); the 2 x 64 MiB segment file made NTFS write zeros (~200 ms) and its
dispose flushed every touched page (~350 ms); the listener waited for each
client to map its segment before reading the next CONNECT; local dialers met
on the lock only via a 5 ms poll, i.e. one Windows timer tick (15.6 ms).

Fixed (each with a test that fails before): client-ready on a named event;
sparse + temporary segment file, no init flush, dispose without flush
(`SegmentCostTests`: create+open 190-240 ms -> < 60 ms, measured 2.4 ms;
dispose after touching both rings 300-360 ms -> 12 ms); concurrent accept
(`AcceptedClientThatNeverMapsItsSegment_DoesNotBlockTheNextDial`: next dial
timed out before); in-process lock hand-off (median 15.8 ms -> < 2 ms).

| ringbench, clients unary 1 B, SHM concurrent connect, Windows | before | after | UDS |
|---|---|---|---|
| 1 client | 105-115 ms | 36-44 ms | 6 ms |
| 10 | 2.0 s | 0.07 s | 0.007 s |
| 100 | 1.6-1.9 s | 0.38 s | 0.03 s |
| 1000 | 16.4-17.2 s | 4.9 s | 0.22 s |

One dial end to end (in-process, warm): 210 ms -> 27 ms; of the rest ~20 ms
is on-access antivirus scanning of the control- and data-file opens.

Call latency did not regress (clients unary 1 B p50, before -> after): c1
75-76 -> 72-85 µs, c10 114-136 -> 118-148 µs, c100 1.13-1.32 -> 1.11-1.37 ms,
c1000 15.3-16.1 -> 15.1-16.9 ms (UDS c1000 8.7-9.9 ms). Threads and handles
per connection are unchanged.

(b) Shared wait facilities — **stopped at design.** The c1 guardrail (≤10 %
p50 regression for clients c1 single-stream unary/streaming 1 B/1 KiB) is at
risk with every variant, because the c1 path's speed comes from a dedicated
reader thread blocked in the kernel wait; moving it to the pool adds a pool
hop per wake. Design for the next round:

- **RX pump on registered waits.** Windows: one `ThreadPool` registered wait
  (TP_WAIT) per connection on the ring's data event instead of a reader
  thread; Linux: one epoll thread per process over the connections' eventfds
  (futex has no multiplexed wait, so this needs eventfd wake, gRFC's primary
  Linux mechanism). The callback drains the ring until empty, re-arms, and
  re-checks the ring after arming (arm-before-deliver, or a wake is lost).
- **Writer drained on demand.** No WriterLoop thread: a sender that finds the
  lease free writes inline (as single-stream mode already does); queued frames
  are drained by the lease holder; a pool work item drains only when frames
  wait for flow-control credit.
- **Per-stream actors instead of four striper threads.** Each stream's inbound
  frames are processed in order by a pool work item scheduled when its queue
  goes non-empty (no fixed stripes, no head-of-line blocking across streams).
- **Keep a dedicated reader thread for single-stream connections** (the
  clients-c1 path) and switch to the shared pump from the second connection or
  stream, so c1 keeps its latency.
- Risks: `ShmReaderThreadContext.IsOnReaderThread` (TLS) guards against
  blocking sends from the reader, and would have to become a per-callback
  flag; unmapping a segment while a callback runs (needs the existing
  in-flight counter around every callback); synchronous flow-control waits
  must never run on the pool.
- Expected: threads per connection 6 -> 0 (pool and one epoll thread),
  handles roughly -40 % (thread handles, per-thread events).

**D7 — spin. Fixed / switch added.**
(a) `SHM_FUTEX_SPIN_ITERATIONS`: unset or `0` = no spin (**the default
since the close-out**; it was adaptive 2,000-10,000 before); `adaptive` = the
old adaptive spin; `N` = fixed N iterations, capped at 10,000. It tunes the
ring's pre-wait spin, which only the Linux futex wait uses (on Windows only
with `SHM_WIN_ALLOW_SPIN=1`, where unset keeps that switch's adaptive spin).
Data: see [D7 data](#d7-data-linux) below. Tests: `RingSpinPolicyTests`.
(b) The writer no longer busy-waits while frames are parked for credit: a
wake epoch is bumped by window updates, refunds, cancellation and stream
removal, and the loop blocks unless it changed. `WriterParkedFrameTests`:
before, 1,050,493 drain passes per second with one parked frame.
(c) `ENVIRONMENT_VARIABLES.md` documents the switch and lists every spin,
yield and polling source.

**D8 — best-effort release. Fixed.** `ReleaseUnwrittenBestEffort` catches
`Exception` (with the reason). No deterministic test: the failure needs a
collection torn by a concurrent writer; a disposed MRES's `Set` does not throw,
which was the only reproducible trigger tried.

### Found along the way

- **ThreadPool starvation on connection teardown. Fixed** (`95d256ee`).
  Disposing a connection joined its striper threads, whose wake needed a pool
  thread; with many connections closing at once the pool starved (server
  dispose of 32 clients: 24-26 s -> 30 ms). It also made the lock test flaky.
  Test: `DisposingManyConnections_DoesNotStarveTheThreadPool`.
- **Windows-built binaries do not run on Linux** (not a defect, a build
  rule): the library compiles `#if WINDOWS` / `#if LINUX` from the build OS.
  Build on the OS you measure.
- **Zero-length messages were dropped. Fixed in the close-out**
  (`201d763f`). A 0-byte message (`google.protobuf.Empty`,
  `Int32Value { Value = 0 }`) as a response failed a unary call with
  `Internal: Failed to deserialize response message` and vanished from
  streams (a duplex call waited until its deadline), in both modes. The
  client's response readers took an empty payload to mean "no message";
  they now track whether a frame completed a message (gRFC: "A zero-length
  message is not an end-of-stream indication"). A zero-length message that
  also carries END_STREAM is delivered first and the end reported on the
  next read. The server's request path was already correct.
  `ZeroLengthMessageTests` (14: unary empty request/response and zero length
  in either direction, duplex with interleaved empty messages, server
  streaming of only empty responses, client streaming of only empty
  requests; single-stream and multiplexed): 10 failed before, all pass.

## H1-H5

**H1 — presets.** `run_g3_matrix.sh --shm-profile <name>` with presets in
`benchmark-shm/shm_profiles.json`:

| Preset | Environment | Cells | In SHM/H2-1 profile |
|---|---|---|---|
| `default` | none | full matrix | yes |
| `spin` | `SHM_FUTEX_SPIN_ITERATIONS=adaptive` (the old adaptive spin, for comparison) | c1/c10/c100, 1 B-64 KiB | yes |
| `eventfd` | `SHM_EVENTFD_WAKE=1` (Linux only; refused elsewhere) | full matrix | yes |
| `frame16k` | `SHM_FAIR_MAX_FRAME=16384` | payloads >= 16 KiB, c1/c10, both models | **no** |

Each runner (ringbench client and every server process, official harness)
accepts exactly the preset's `SHM_*` variables and refuses any other or a
different value, writes `shm_profile {name, env, in_shm_h2_profile,
description}` into the file, and refuses to resume a file of another preset.
Non-default presets write to `out/g3/<os>/profile-<name>/`.
`check_consistency.py` refuses to compare files of different presets.
`--smoke` runs the same path briefly into `out/g3-smoke/`.

**H2 — concurrent connect.** Both harnesses open a cell's connections all at
once (after a probe connection warms the server) and record per cell
`connect {mode, connections, total_ms, p50_ms, p99_ms, max_ms}`, outside
`latency_us`. GrpcClient `--preconnect` is concurrent and prints the timings;
the official harness uses it in both models.

**H3 — Windows smoke.** See [Smoke](#smoke-h3).

**H4 — Kestrel UDS stall.** Repro outside the repo, official packages only:
`C:\Users\qimingsun\kestrel-uds-stall-repro\` (Kestrel + Grpc.AspNetCore over
UDS, unary 64 KiB-4 MiB). UDS + Server GC stalls 3 of 84 runs; workstation GC
0 of 45; TCP 0 of 45; the stuck connection's reflected output state is
`_isScheduled=True` with nothing written. This is the known
**dotnet/aspnetcore#53736** (duplicate #70124), fixed by #69690; the 10.0
backport #70100 merged 2026-11-16 but is not in runtime 10.0.16. No new issue
filed (as briefed); a comment on #53736/#70100 with the repro is optional. It
explains why stalls appear only in the `default` arm: there the client's
stream window is smaller than the response; giving the client a window larger
than the response (the `equal` arm) avoids the path.

**H5 — control protocol version.** Reported, not changed. .NET writes and
accepts control version **1** (`ShmConstants.ControlWireVersion`); Go's
prototype is v2; the gRFC specifies **v3** with no downgrade. The CONNECT
(28 B), ACCEPT (15 + NameLen) and REJECT (13 + MsgLen) payloads are already
byte-for-byte the v3 layouts; only the version byte differs. Behavioural gaps
to v3:

1. Version byte 1, not 3; an unsupported version should get a v3 REJECT with
   nonce 0.
2. Exact-length and field validation (v3: extra or missing bytes are
   invalid; NameLen 1-64; MsgLen 0-1024; nonzero nonce): .NET is lenient.
3. Atomic whole-frame publish/consume: .NET writes the frame header and
   payload in two ring writes.
4. Exchange lock: done (D3).
5. Stale responses: v3 keeps reading until its nonce or the deadline; .NET
   gives up after 3.
6. Data segment names: v3 wants >= 128 bits of OS randomness (e.g. `d_` + 32
   hex), exclusive creation, no reuse; .NET uses `<base>_conn_<N>` after
   deleting any stale file.
7. ACCEPT Flags: .NET always sends 0; the client enables single-stream mode
   on its own.
8. Framing errors vs payload errors are separate classes in v3; .NET maps
   both to skip/REJECT.

## New environment variables and switches

| Name | Where | Meaning |
|---|---|---|
| `SHM_FUTEX_SPIN_ITERATIONS` | library | ring pre-wait spin: unset/0 off (default), `adaptive`, N fixed (D7) |
| `--shm-profile <name>` | `run_g3_matrix.sh`, ringbench, `run_official_harness.py` | SHM preset from `shm_profiles.json` (H1) |
| `--smoke` | `run_g3_matrix.sh` | short check of the same path (H3) |
| `connect` | results files | concurrent connect timings per cell (H2) |
| `shm_profile` | results files | preset name, environment, profile membership (H1) |
| `<control path>.lock` | segment directory | exchange lock file (D3) |
| `<control path>.owner` | segment directory | listener ownership (D3) |
| `ShmConnectionLostException`, `ShmEndpointUnavailableException` | library | `IOException`s for lost connections (with `Unprocessed`) and absent endpoints (D1) |
| `GoAwayEventArgs.LastStreamId` | library | GOAWAY Last-Stream-ID (D1) |

## D7 data (Linux)

**WSL2, not the dedicated Azure VM** (`results/round3/d7-spin-wsl2/`): the only Linux
available here. ringbench at `aca4d9f6`, built on Linux, SHM presets
`default` (adaptive futex spin), `nospin` (`SHM_FUTEX_SPIN_ITERATIONS=0`) and
`eventfd`, unary and streaming, 1 B and 1 KiB, c1/c10/c100, 2 s warmup, 5 s,
two alternating rounds (values: round 1 / round 2), plus UDS once. p50 µs,
machine busy %:

| model, workload, size, c | default (spin) | nospin | eventfd | UDS |
|---|---|---|---|---|
| clients streaming 1 B c1 | 5 (43 %) / 283 | 259 (17 %) / 264 | 262 / 262 | 338 |
| clients streaming 1 B c10 | 13 (88 %) / 13 | 70 / 68 | 69 / 68 | 218 |
| clients streaming 1 B c100 | 73 / 39 | 383 / 379 | 373 / 385 | 725 |
| clients unary 1 B c1 | 322 (20 %) / 64 (31 %) | 319 (16 %) / 319 | 322 / 319 | 500 |
| clients unary 1 B c10 | 62 / 65 | 139 / 146 | 143 / 143 | 483 |
| clients unary 1 B c100 | **2458 / 1253** | **713 / 762** | 721 / 668 | 1393 |
| clients unary 1 KiB c100 | **2114 / 1491** | **770 / 733** | 750 / 786 | 1434 |
| multiplexed unary 1 B c1 | 451 / 440 | 451 / 438 | 440 / 442 | 506 |
| multiplexed unary 1 B c10 | 463 / 451 | 508 / 508 | 528 / 508 | 528 |
| multiplexed unary 1 B c100 | 1769 / 1540 | 1638 / 1630 | 1909 / 1802 | 733 |
| multiplexed streaming 1 B c10 | 328 (43 %) / 317 | 418 (32 %) / 416 | 410 / 399 | 379 |

What it shows:

- **No spin and eventfd are the same** in every cell (within noise): the
  futex wait itself is not slower than eventfd; the difference is the spin.
- **The spin wins latency where a waiter is about to be woken and a core is
  free**: clients streaming c1-c100, clients unary c10. WSL2 exaggerates
  this: a cross-process wake costs ~250 µs here (every no-spin c1 cell sits at
  260-320 µs, UDS too), versus tens of µs on a dedicated Azure VM.
- **The spin is unstable at c1 unary** (322 µs in one round, 64 µs in the
  other: the adaptive cutoff lands on either side of the server's response
  time) and **costs 2-3x machine CPU at c1** (43 % vs 17 % busy).
- **The spin loses badly once cores are oversubscribed**: clients unary c100
  1 B 1.3-2.5 ms with spin vs 0.7-0.8 ms without; it burns the cores the peers
  need.

**Decision: default 0 (no spin)** (adopted in the close-out), keeping
`SHM_FUTEX_SPIN_ITERATIONS=adaptive` or `N` as an opt-in for
latency-critical deployments with spare cores. Reasons: it is the configuration that never degrades under
load (c100 2-3x better here), it costs a third of the idle-ish CPU, it
matches Windows (no spin by default), the Go prototype's `shmSpinDefault = 0`
and the "no lock-spinning" request, and it makes futex and eventfd identical.
The latency it gives up at low concurrency is a wake-latency question that
must be measured on the dedicated Azure Linux VM, where wakes are an order of magnitude
cheaper than on WSL2; the `spin` preset measures exactly that in the final
run, against the no-spin default. (In the table above, which predates the
change, "default" is the adaptive spin and "nospin" today's default.)

## Smoke (H3)

Windows, `run_g3_matrix.sh --dotnet <private SDK> --shm-profile <p> --smoke`,
clean tree: for each preset both suites, both arms, both models, unary and
streaming, the preset's first payload, c1 and c10, 1 s warmup, 2 s, 1
repetition (not data). Output in `out/g3-smoke/windows/` (not committed).

Close-out, at `94941dab` (the final transport code):

| Preset | Files | Cells per file | Skipped | `shm_profile` | `connect` in every run | check_consistency |
|---|---|---|---|---|---|---|
| default | 4 | 16 | 0 | `default`, `{}`, in profile | yes | ringbench 0, official 0 flagged |
| spin | 4 | 16 | 0 | `spin`, `SHM_FUTEX_SPIN_ITERATIONS=adaptive`, in profile | yes | ringbench 0, official 0 (first attempt flagged 3 + 1 pairs at 0.73-1.26, including a UDS pair, in 2 s single runs; re-run clean. On Windows this preset runs the same code as default) |

Earlier, at `3cd89ed9` (before the close-out): default, the former nospin
and frame16k all complete with 0 skipped and 0 flagged (nospin after one
re-run); eventfd refused on Windows ("runs on linux only").

All files: `complete: true`, `dirty: false`, every run has workload,
transport, payload, concurrency, arm, model, connections, latency, machine
CPU, `http2` and `connect`. Refusals checked: a stray `SHM_*` variable under a
preset (ringbench), a preset variable with another value (ringbench), a
foreign variable plus a missing preset variable (official harness), and any
`SHM_*` variable in the caller's environment (`run_g3_matrix.sh`) are all
refused with the reason. The eventfd preset was exercised on Linux (WSL2)
by the D7 runs above, with `shm_profile` recorded.

## For the final run

See [Final Linux run](#final-linux-run) above (round 4 replaces the
`eventfd` preset with `futex`; eventfd is the default).

## Verification

```bash
dotnet test test/Grpc.Net.SharedMemory.Tests -c Release          # round 4: Windows 691 passed; Linux 493 passed (eventfd and futex)
git diff fix/shm-flow-control bench/grfc-g3 -- src test           # empty
bash benchmark-shm/run_g3_matrix.sh --dotnet <path> --shm-profile default --smoke
python -I benchmark-shm/check_consistency.py <default.json> <equal.json>
dotnet exec test/Grpc.Net.SharedMemory.Tests/bin/Release/net10.0/Grpc.Net.SharedMemory.Tests.dll \
  --shm-scenario concurrent-unary --concurrency 1 --payload 0 --seconds 1 --min-calls 1   # zero-length: OK since the close-out
```

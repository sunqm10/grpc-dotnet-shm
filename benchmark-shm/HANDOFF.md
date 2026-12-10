# Handoff — gRFC G3 benchmarks, .NET, round 2 (Windows)

Review guide for the round-2 brief (C1–C7, M1–M4, Windows measurement).
Results and their full report: [`results/README.md`](results/README.md).

## Branches (no PR opened)

| Branch | HEAD | Base | Contents |
|---|---|---|---|
| `fix/shm-flow-control` | `2324c6fb` | `08954dc1` (PR #22 head) | `src/` and `test/` only: the transport fixes and their tests, for the PR #22 branch |
| `bench/grfc-g3` | see `git log` | `08954dc1` | the same transport commits plus the benchmark tools, results and docs |

`fix/shm-fair-ordering` was deleted locally and on `myfork` after confirming it
is an ancestor of `bench/grfc-g3`. Both remaining branches are on `myfork`.

`src/` and `test/` are byte-identical between the two branches. The transport
branch's history is cleaned: the "WIP" subjects are gone, and an accidental
CRLF rewrite of three files plus its revert are folded out. Net change against
the base: 5 transport source files plus `ENVIRONMENT_VARIABLES.md` (+464/−145)
and 4 test files (+749).

## C1–C7

**C1 — writer shutdown raced inline writers. Fixed** (`a524a11e` on the fix
branch). The lease gains a terminal closed state. Shutdown cleanup in WriterLoop
and in Dispose takes and closes it, bounded at 1 s, before touching the ring or
`_deferred`. If the bound expires, it only sets completion signals,
best-effort. This also puts the exit-path FlushBatch under the lease, the
baseline race the brief mentions. With the lease closed, `ExecuteInline`'s slow
path would have waited forever on a writer that had exited; it now fails fast
with `ObjectDisposedException`, with a fenced handshake for an action published
in the instant the writer exits. Both stale "sole writer" comments are replaced.

**C2 — regression tests.** Each one fails on the code before its fix and passes
after:

| Test | Before the fix | After |
|---|---|---|
| `FairProfile_ConcurrentLargeUnary_AllResponsesIntact` | base: `Failed to deserialize response message.`; `1f10e861`: hang | pass |
| `WindowSmallerThanMessage_SingleUnary_Completes` | hang | pass |
| `ShmFrameWriterShutdownTests` (2 tests, C1) | "Shutdown cleanup touched `_deferred` while an inline writer held the lease"; inline writes accepted after shutdown | pass |

The fair-profile tests re-launch the test assembly as a child process with the
profile variables set, because they are read once into `static readonly`
fields; the child verifies the profile took effect. The black-box version of
test 3 (close mid-flight, 40 iterations) passes on the pre-C1 code as well: in
320 iterations the race window was never hit by timing. The deterministic
white-box tests are therefore the C1 regression guard, and the black-box test is
kept as an end-to-end guard. Three more tests reproduce open defects and are
`[Ignore]`d with the reason. Suite: **600 passed, 0 failed, 3 skipped** on both
branches.

**C3 — `max_frame_bytes = 22369621`.**
(a) It is ring ÷ 3 for the 64 MiB ring: `FrameProtocol`'s "three frames fit in
the ring" chunk budget. Our harness reported that budget and left out the HTTP/2
cap applied right after it.
(b) Measured on the wire by instrumenting the frame-header encoder: the largest
DATA payload was exactly **16,777,215** (single-stream mode off) and 8 MiB
(single-stream on).
(c) The implementation cannot exceed 2²⁴−1. Every DATA header goes through
`Http2FrameHeader.Encode` (two call sites), which throws above it, and the
chunkers apply the cap first.
**Compliant; the error was ours.** Reports now carry `min(ring ÷ 3, 2²⁴−1)` per
direction in an `http2` block.

**C4 — `ENVIRONMENT_VARIABLES.md` corrected.** It now describes the two
deadlocks that occurred, that nothing is negotiated (both peers must agree),
that `SHM_INITIAL_WINDOW` and `SHM_FAIR_MAX_FRAME` are test and benchmark knobs
which deployments must not change (the SHM/H2-1 profile fixes them), and the
case that is still open. Two more errors are fixed: `SHM_WRITER_SPIN_ITERATIONS`
defaults to 0, not 3000, and the Linux futex path does spin.

**C5 — dirty file in the main repo.** The diff was saved to
`C:\Users\qimingsun\grfc-g3-backup\abandoned-ShmGrpcStream.patch` (338 lines,
+46/−208; verified to re-apply), then the file was restored with
`git checkout`. Nothing else was touched; no stash was used.

**C6 — UDS unary 256 KiB timeouts: Kestrel, not the harness.** UDS stalled in 3
of 28 repetitions, TCP loopback through the identical stack in 0 of 40. HTTP/2
frame tracing on both sides plus call counters, for the stuck call: the client
sent the whole request, Kestrel logged receiving all of it, the gRPC handler ran
and returned, and Kestrel never sent one frame of the response while serving
every other stream. Not fixable in the harness. Stalls are bounded and recorded
as `skipped`; the trace stays available (`RINGBENCH_H2DIAG_DIR`).

**C7 — no `REFUSED_STREAM` in the .NET server.** Confirmed: none in the
repository, so the server does not enforce the negotiated stream limit the way
the gRFC requires (RST_STREAM(REFUSED_STREAM) for excess streams). It shows up
in the data: at exactly 100 concurrent calls on one connection, SHM calls
intermittently fail with `Unavailable: max concurrent streams exceeded` (open
defect 4 below). Not implemented this round, as briefed.

## M1–M4: what was built

- **Arms `default` and `equal`**, with per-direction read-back. **Aligned:**
  stream windows (32 MiB both directions), client→server connection window,
  100 streams, no HPACK table, no BDP pings. **Not aligned, fixed in .NET:** the
  DATA frame size (16 KiB on UDS in both directions, 2²⁴−1 on SHM), the
  server→client connection window (64 MiB on UDS), and the WINDOW_UPDATE
  cadence. Details: `results/README.md` → The two arms.
- **Models `multiplexed` and `clients`** at 1, 10, 100, 1000. Single-stream mode
  is used only in the clients model, and both suites refuse it with more than one
  call per connection.
- **Clients-model ring at 100 and 1000: 1 MiB per direction** (2 GiB of
  segments at 1000 clients).
- **Machine CPU** in every run of both suites. The spin state is in every file,
  and both suites refuse to run with any `SHM_*` variable set.
- **Both suites run the same matrix.** The consistency check covers the new
  pairs.

## Harness problems found and fixed (not transport)

- The official driver **leaked every SHM segment file on Windows**: one
  1000-client cell left 2 GB in `%TEMP%`. ringbench left a few per run. Both now
  clean up; 0 files remain after the full run.
- **Concurrent dials from separate clients race** (open defect 3), so both
  suites now connect clients one at a time before a cell; connection setup is not
  measured.
- **A cell that failed to start ended the whole ringbench arm.** It is now
  retried once, then recorded and skipped.
- **The first full run was discarded.** Its arms ran hours apart, and the
  time-of-day drift made identical SHM configurations differ by 20-50 % in 19
  cells. In the middle of it, a Visual Studio update replaced the machine's .NET.
  The script now alternates the arms block by block, stops if the installed
  runtimes change, and uses a private SDK. The data is kept in
  `out/g3-attempt1-610504b5/`.
- A `dotnet build` exited 0 without producing binaries (a missing targeting
  pack). The script now verifies that every binary is fresh.

## Skipped cells and why

Every one is listed verbatim in its file's `skipped` field:

- **SHM `max concurrent streams exceeded`**, multiplexed c100 (and occasionally
  c1000): 7–10 repetitions per file. In the official harness, unary 16 KiB c100
  has no valid repetition in either arm, so that cell is absent.
- **UDS Kestrel stall** (C6): 2–4 repetitions per file, unary 64 KiB–4 MiB.
- **ringbench UDS clients-c1000, 3 cells:** could not start after an SHM
  1000-client cell in the same process; re-measured in a fresh process
  (`remeasured`).
- **By design:** payloads above 64 KiB at concurrency 100 and 1000;
  multiplexed streaming at 1000, which cannot exist on one 100-stream connection.
- **Re-measured because the machine was disturbed:** official clients unary
  1 KiB and 16 KiB, both arms (`remeasured`).

## Open defects (reported, not fixed)

1. Server close does not fail the client's in-flight calls (reproduced at
   defaults; `[Ignore]`d test).
2. A small window without a frame cap hangs concurrent large unary calls
   (`[Ignore]`d test).
3. Concurrent connection establishment from separate clients is unsafe: one SPSC
   control ring pair shared by all dialers.
4. Stream-limit enforcement races at exactly 100 streams; there is no
   REFUSED_STREAM (C7).
5. Queueing beyond 100 calls on one connection is much slower than
   SocketsHttpHandler's.
6. About 6 threads and 30 handles per connection per process; 110–130 ms to
   establish a connection on Windows.
7. The Linux futex wait spins with no switch; the writer busy-waits while frames
   are parked for credit.

## For the Linux run

The same command: `bash benchmark-shm/run_g3_matrix.sh --dotnet <path>`, from a
clean tree, on bare metal. Doug's "remove the lock-spinning" request applies
there, because Windows already runs without spin by default. That means a second
SHM configuration with `SHM_EVENTFD_WAKE=1` on both peers against the futex
default. The scripts currently refuse any `SHM_*` variable, so this needs a
deliberate, recorded exception.

## Verification

```bash
cd benchmark-shm
python -I check_consistency.py results/g3/windows/official/default/results.json results/g3/windows/official/equal/results.json
python -I check_consistency.py results/g3/windows/ringbench/default/results.json results/g3/windows/ringbench/equal/results.json
python -I -c "import json,glob;[print(f, (d:=json.load(open(f)))['commit'][:8], d['dirty'], d['toolchain']) for f in glob.glob('results/g3/**/results.json',recursive=True)]"
git diff 08954dc130e179d3d86d660ec5949f5e31f95f2c fix/shm-flow-control --stat
dotnet test test/Grpc.Net.SharedMemory.Tests -c Release   # 600 passed, 3 skipped
```

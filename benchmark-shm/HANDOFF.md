# Handoff — gRFC G3 benchmarks, .NET side

For review by the session that issued the brief (T0–T6). Everything is on
branch **`bench/grfc-g3`** (remote `myfork`), worktree
`C:\src\grpc-dotnet-shm\.wt-bench`. The results and their full report are in
[`results/README.md`](results/README.md); this file is the review guide.

## Status against the brief

| Task | Status | Notes |
|---|---|---|
| T0 reproducibility | Done | Every result file records a 40-hex commit reachable on `myfork` and `dirty: false`. |
| T1 UDS as baseline | Done | All four Python scripts rewritten transport-generic, ratios UDS-relative. |
| T2 fabricated data | Done | The `x1.15` "bidirectional (est.)" panel is gone, no replacement. |
| T3 percentiles | Done | p50/p90/p99/mean via a log-linear histogram in `ringbench/Matrix.cs`. |
| T4 Windows matrix | Done | Both suites, contract matrix, 84/84 cells per file. |
| T5 Linux | Done on **WSL2**, not bare metal | User's decision; labelled `os: linux-wsl2`. 1000-stream SIGABRT investigated (hypothesis only, not reproduced; out of contract scope). |
| T6 official harness | Done | `perf/benchmarkapps` over SHM and UDS; QpsWorker excluded as briefed. |
| README rewrite | Done | `README.md` (harness guide) and `results/README.md` (results). |

## Results in one paragraph

Official gRPC harness, both transports at defaults: SHM is 2–6x faster than UDS
from 64 KiB up; small messages are at parity under concurrency. With SHM's
opt-in single-stream mode at concurrency 1 (the only concurrency the library
documents it as safe for), small messages are 3.5–5.5x faster on Windows and
7.8–85x on Linux (streaming 1 B: 4 us vs 339 us). ringbench agrees with the
official harness once configured alike. Details, tables and caveats:
`results/README.md`.

## Deviations from the brief — please confirm each

1. **The brief's SHA was mistyped.** `08954dc1301e79d3…` does not exist; the PR
   #22 head is `08954dc130e179d3…`. Work started from the latter.
2. **The dirty `ShmGrpcStream.cs` was neither committed nor stashed.** It
   matches no commit in history and removes the `FairMaxFramePayload` deadlock
   guard, so it was kept out of all measurements and left untouched in the main
   checkout (`C:\src\grpc-dotnet-shm`, branch `feat/shm-pipeline-chunk-opt-in`).
   Someone needs to decide what it is.
3. **`src/` was modified** — the brief said report, don't fix. The user
   overrode this mid-task to fix transport defects that blocked the fair arm.
   See [Transport changes](#transport-changes-to-review) — this is the part that
   most needs review.
4. **`perf/benchmarkapps` is no longer byte-identical to upstream.**
   `GrpcClient` net9.0 → net10.0 (user decision; the SHM library is
   net10.0-only), plus opt-in flags `--shmSegmentName`, `--shmSingleStream`,
   `--maxMessageSize`. Without the flags behaviour is upstream's.
5. **ringbench's "tuned" arm is not the contract's "each side at its
   defaults".** It runs SHM single-stream mode (off by default in the library)
   at every concurrency, including 8 and 64 where the library documents it as
   unsafe. The official harness supplies the true defaults-vs-defaults numbers.
   **Check this against how the Go session defines "tuned"** before comparing
   across languages.
6. **Schema has additive fields**: `started_utc`, `sessions`,
   `measured_at_commit`, `harness`, `shm_single_stream`, `max_message_bytes`,
   `rps`, `ops_total`, `concurrency_model`, `complete`, `skipped`. Required
   contract fields are unchanged.
7. **The official harness reports no CPU or RSS** (`null`); it does not measure
   them, and they were not estimated.

## Transport changes to review

Net change against the base `08954dc1`: **5 files, +254 / −17**, all in
`src/Grpc.Net.SharedMemory`. Line endings are byte-identical to the base
(an earlier commit had flipped three files to CRLF; restored).

```bash
git diff 08954dc130e179d3d86d660ec5949f5e31f95f2c -- src/
```

| Commit | Change | Why |
|---|---|---|
| `39726364`, `1f10e861` | `ShmGrpcStream.SoleStreamAtCreation`: latch the inline-vs-queued routing decision once per stream; all eight send-side gates read it instead of re-sampling `ActiveStreamCount`. | Two send sites could disagree about one stream, letting HALFCLOSE/TRAILERS overtake the MESSAGE. Mirrors `_bypassStriper` on the receive side. |
| same | Inline HALFCLOSE drains this stream's queued frames first. | Same ordering hole. |
| same | `ReserveSendQuotaOrBlock` throws on a reservation larger than the window instead of blocking forever. | Such a reservation can never be granted (silent hang). |
| `a387c7da` | `DrainAllQueued` writes another stream's queued message non-blocking and parks the remainder in `_deferred`, like `FlushBatch`. | **The fair-arm bug.** The blocking write stalled on quota, the fire-and-forget unary stream was disposed, `ThrowIfDisposed` threw (swallowed on the `ExecuteInline` path), and the message tail was lost. Found by wire tracing on both peers. |
| `a387c7da` | `TryParkBehindDeferredLocked`: inline HALFCLOSE/TRAILERS and `DrainAllQueued`'s frames queue behind a stream's parked frames. | Same invariant `FlushBatch` already enforced. |
| `a387c7da` | Both chunked writers chunk to the send window, not only the frame limit. | A chunk larger than the window could never be reserved. |

Verification: `Grpc.Net.SharedMemory.Tests` 593/593 on Windows (394/394 on
Linux). The fair-arm cells that never completed now pass every repetition on
Windows.

**What the review should look at hardest:**

- `a387c7da` touches the lease-protected `_deferred` structure from inline
  writers. The argument that this is safe: `_deferred` is only mutated while
  holding the `_inlineWriterActive` lease, and every new caller holds it.
  Please check that reasoning.
- **No regression tests were added.** The existing suite has no end-to-end
  test of the fair profile under concurrency, which is why the defect survived.
  Two are worth adding: fair profile + 8 concurrent 64 KiB unary; and
  `SHM_INITIAL_WINDOW` below the message size with one unary call.
- The routing latch changes behaviour for every SHM user in single-stream mode,
  not only benchmarks.

## Open items

- **Rare SHM stall on Linux, fair profile**: 2 of 23 repetitions of large unary
  at concurrency 8/64 still time out after the fix (0 of 24 on Windows). Not
  investigated. Note this is single-stream mode at concurrency > 1, i.e. outside
  its documented safe use.
- **`SHM_INITIAL_WINDOW=65535` without a frame cap**: unary at concurrency 8
  fails with "Unavailable: Error starting gRPC call". Not used by either arm;
  reachable in production.
- **UDS unary 256 KiB timeouts** recur in both suites on both platforms.
- **`ENVIRONMENT_VARIABLES.md`** still claims no flow-control mismatch can
  deadlock. Not corrected.
- **1000-stream SIGABRT on Linux**: hypothesis only (segment unmap racing
  futex waiters during connection-pool growth past 100 streams). Not reproduced.
- **Bare-metal Linux** numbers do not exist; WSL2 only.
- `fix/shm-fair-ordering` is fully merged into `bench/grfc-g3` and can be
  deleted. No PR has been opened.

## Environment notes

- On this Windows host `nuget.org` is disabled in the NuGet config and gets
  re-disabled periodically (apparently policy), and modern .NET fails the TLS
  handshake to it. Restore uses a local folder feed populated via Windows
  PowerShell 5.1; see `results/README.md` → Reproducing. WSL needs only
  `-p:NuGetAudit=false`.
- WSL home holds extracted source copies `~/grfc-official`,
  `~/grfc-official-80feec29-*`, `~/grfc-final-bc4c6a00`, `~/grfc-ss-7c1f124f`.
  Harmless; left for a human to delete.
- `C:\Users\qimingsun\grfc-g3-backup\` holds copies of every results file.

## How to verify quickly

```bash
cd benchmark-shm
python -I check_consistency.py results/grfc-g3/windows/tuned/results.json results/grfc-g3/windows/fair/results.json
python -I check_consistency.py results/grfc-g3/linux/tuned/results.json   results/grfc-g3/linux/fair/results.json
python -I analyze_speedup.py results/official/windows/results.json
python -I -c "import json,glob;[print(f, json.load(open(f))['commit'][:8], json.load(open(f))['dirty']) for f in glob.glob('results/**/results.json',recursive=True)]"
```

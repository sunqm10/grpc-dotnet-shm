# gRFC G3 benchmark results — .NET side

Measurements for the Performance section of gRFC G3 (shared memory transport),
comparing **SHM against Unix domain sockets** on Windows and Linux.

Everything here was measured at commit
**`763eb504b9d88ae5c9da07cb42f5c22e6bf839b5`** on branch `bench/grfc-g3`
(pushed to the `myfork` remote), with a clean tree. Each `results.json` records
its own `commit` and `dirty: false`.

## Contents

| File | Cells | Platform | Arm |
|---|---|---|---|
| `windows/tuned/results.json` | 83 / 84 | windows, 16 cores | tuned |
| `windows/fair/results.json` | 76 / 84 | windows, 16 cores | fair |
| `linux/tuned/results.json` | **84 / 84** | linux-wsl2, 8 cores | tuned |
| `linux/fair/results.json` | 76 / 84 | linux-wsl2, 8 cores | fair |

Plots are not committed because they regenerate from the JSON in seconds:

```bash
cd benchmark-shm
python -I benchmark_runner.py --plot-only --results results/grfc-g3/windows/tuned/results.json
python -I benchmark_runner.py --compare  results/grfc-g3/windows/tuned/results.json \
                                         results/grfc-g3/linux/tuned/results.json
python -I analyze_speedup.py results/grfc-g3/windows/tuned/results.json
```

## Matrix actually run

Transports `shm`, `uds`; workloads `unary`, `streaming` (ping-pong); payloads
1 B, 1 KiB, 16 KiB, 64 KiB, 256 KiB, 1 MiB, 4 MiB; concurrency 1, 8, 64;
warmup 5 s, duration 30 s, 3 repetitions, per-metric median; client and server
always in separate OS processes. Schema `grfc-g3-bench-v1`.

Concurrency 1000 was deliberately out of scope, as agreed in the shared
contract. TCP was not run; UDS is the baseline the gRFC argues against and the
only one needed for the comparison.

## Headline results

### tuned arm — SHM speedup over UDS (p50 latency)

Windows:

| Payload | unary c1 | unary c8 | unary c64 | stream c1 | stream c64 |
|---|---|---|---|---|---|
| 1 B | 4.2x | 2.1x | 1.9x | 4.2x | 2.7x |
| 64 KiB | 6.5x | 8.8x | 9.4x | 4.5x | 7.0x |
| 256 KiB | 13.4x | 11.8x | — | 4.3x | 5.7x |
| 4 MiB | 13.5x | 1.7x (see below) | 6.0x | 6.2x | 3.7x |

Peak throughput: SHM **4663 MB/s** vs UDS **722 MB/s**.

The shape is what the design predicts: small messages save wake-up cost
(2–4x), large messages additionally save kernel copies (9–13x).

### Two results that constrain the claim

**1. Linux streaming at low concurrency is dramatically better than Windows.**

```
streaming / 1 B / c1   Windows SHM 70.1 us    Linux SHM 4.2 us
                       vs UDS:   4.2x                  79.1x
```

futex wake-ups cost roughly an order of magnitude less than Windows named
events. This is a platform difference worth stating explicitly rather than
averaging away.

**2. On Linux, SHM's advantage for small unary messages disappears under
concurrency.**

```
unary / 1 B / c8     Linux 1.0x    (Windows 2.1x)
unary / 1 B / c64    Linux 0.9x    (Windows 1.9x)  <- SHM slower than UDS
```

Linux UDS scales well enough at concurrency to erase the gain. This bounds
where SHM is worth adopting and should not be omitted from the gRFC.

### fair arm — what spec-default flow control costs

The fair arm pins both sides to the HTTP/2 defaults (65535 window, 16 KiB max
frame). SHM's advantage narrows considerably:

| | Windows | Linux |
|---|---|---|
| unary c1, small | 2.3x (tuned: 4.2x) | 10.0x |
| streaming c1, small | 2.2x (tuned: 4.2x) | 78.7x |
| 1 MiB | 6.4x | 5.4x |

Cost to SHM itself, fair relative to tuned (Windows, unary c1): 0.97x at small
payloads, **2.07x** at 64 KiB, **2.91x** at 256 KiB, **4.79x** at 4 MiB.

A material part of the tuned arm's 13x therefore comes from the relaxed flow
control, not from shared memory as such. Both arms are reported for that
reason.

## Known gaps

| Gap | Cells | Cause |
|---|---|---|
| `uds/unary/262144B/c64` (windows tuned) | 1 | UDS side timed out at 225 s. A UDS limitation, not SHM. |
| `shm/unary/{64K,256K,1M,4M} x c{8,64}` (both fair arms) | 8 each | Open SHM transport defect, see below. |

Every gap is recorded in the `skipped` array of the corresponding
`results.json` with the verbatim error.

## Anomaly worth following up

`windows / unary / 4 MiB / c8` reports only **1.7x** where 1 MiB reports 10.9x:
SHM latency jumps from 1.9 ms to 50.6 ms for a 4x payload increase. The same
cell on Linux is 19.8 ms / 3.5x, so it is not purely a transport property. It
reproduces consistently and is not measurement noise.

## Transport defects found while benchmarking

Three, two of them in the transport and reachable from ordinary configuration.
Full root-cause detail is in the commit messages on `bench/grfc-g3` and
`fix/shm-fair-ordering`.

**B — over-sized flow-control reservation (fixed).** The writer reserved a
whole length-prefixed message in one call. When `SHM_INITIAL_WINDOW` is smaller
than `5 + messageSize` the reservation can never be granted — the peer only
grants credit after receiving bytes, and the sender blocks before sending any.
A silent permanent hang on the first RPC, at concurrency 1, with no exception
and no deadline. `SHM_INITIAL_WINDOW` is documented as a general production
knob, and `ENVIRONMENT_VARIABLES.md:59-62` currently claims "there is no FC
mismatch to deadlock on", which is incorrect as of this commit.

**C — per-send-site routing decisions (mostly fixed).** Eight separate sites
re-read `Connection.ActiveStreamCount` to choose between the inline ring write
and the writer queue. The count moves, so two sites could disagree about the
same stream: a MESSAGE went to the queue, the count dropped, and the following
HALFCLOSE or TRAILERS took the inline path and overtook it. The peer then saw a
stream terminate with no payload — reported as `No request message received`
(server) or `Failed to deserialize response message.` (client). Fixed by
latching the snapshot once per stream (`SoleStreamAtCreation`), mirroring what
`_bypassStriper` already does on the receive side.

**A — benchmark bug, not transport.** `PayloadCache` used a plain `Dictionary`
with unsynchronised inserts; the server handler hits it once per in-flight RPC.
Latent until the contract matrix added concurrency to the unary workload.

593/593 tests in `Grpc.Net.SharedMemory.Tests` pass with these fixes.

### Still open

The fair arm's unary cells at 64 KiB and above with concurrency 8 or 64 still
fail. Instrumented investigation **ruled out**:

- flow-control deadlock — nothing parked in `ReserveSendQuotaOrBlock`
- head-of-line blocking — `queue=0`, `deferred=0` on both peers
- inline-writer lease leak — `active=0`, pause and resume counts equal

Observed instead: the server finishes its work and goes idle while the client's
workers wait on responses that never arrive. That places the fault on the
**receive-side dispatch path**, not the send path the fixes above touch. Two
targeted attempts at the send side did not help, and one made matters worse and
was reverted.

Minimal repro (about 25 s):

```bash
SHM_FAIR_MAX_FRAME=16384 dotnet benchmark-shm/ringbench/bin/Release/net10.0/RingBench.dll \
  --matrix --matrix-transports shm --matrix-workloads unary \
  --matrix-payloads 65536 --matrix-concurrency 8 \
  --matrix-warmup-s 2 --matrix-duration-s 5 --matrix-reps 1 --matrix-out /tmp/r.json
```

There is no end-to-end test anywhere in the suite that sets the fair env vars
and drives two or more concurrent unary calls; such a test would have caught
this.

## Caveats a reader must know

- **Linux is WSL2, not bare metal.** Reported honestly as `os=linux-wsl2`. It
  runs on native ext4 under `$HOME`, never `/mnt/c`, but it is still a VM
  sharing the host CPU. Cross-platform numbers should be read with that in
  mind. The two platforms also differ in core count (16 vs 8).
- **`perf/benchmarkapps/GrpcClient` was moved from net9.0 to net10.0** so it can
  reference the net10.0-only SHM library. That directory is no longer
  byte-identical to upstream, which the gRFC should state.
- **Throughput counts one direction** (`payload_bytes x ops / elapsed`), flagged
  per run by `throughput_counts_both_directions: false`. The legacy ringbench
  sweep doubles the byte count; the two differ by 2x by construction.
- **`rss_peak_mb` is per cell**, sampled at 250 ms over client plus server. Each
  cell runs in a fresh process pair, so the figure is not contaminated by
  earlier cells.

## Not done

- **The official harness (`perf/benchmarkapps`) was wired up and compiles, but
  was never run.** Client `--shmSegmentName` returns `ShmControlHandler`
  directly (it is a terminal `HttpMessageHandler` and cannot be a
  `SocketsHttpHandler.ConnectCallback`); the server bypasses Kestrel entirely
  and maps all five `benchmark_service.proto` methods by hand. Both projects
  build clean. QpsWorker is out of scope — it needs grpc/grpc's C++
  `qps_json_driver` and does not support UDS either.
- The 4 MiB / c8 anomaly above has not been explained.
- The receive-side defect has not been fixed.

## Reproducing the build on this machine

`nuget.org` was **disabled** in the NuGet configuration, and modern .NET cannot
complete a TLS handshake with it on this host (Windows PowerShell 5.1 can,
pwsh 7 and `dotnet` cannot — a TLS 1.3 incompatibility with something in the
path). Both had to be worked around:

```bash
dotnet nuget enable source nuget.org
# then populate a local folder feed with the packages dotnet cannot fetch,
# downloaded via Windows PowerShell 5.1, and restore with:
dotnet restore <proj> --configfile <config-with-localfeed> -p:NuGetAudit=false
```

With that in place a normal full multi-TFM restore, build and `dotnet test` all
work; none of the TFM narrowing or analyzer suppression used earlier in this
effort is needed any more.

On Linux no workaround is needed at all — WSL reaches nuget.org normally and
only `-p:NuGetAudit=false` is required.

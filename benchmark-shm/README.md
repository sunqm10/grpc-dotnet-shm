# gRPC .NET shared memory benchmarks (gRFC G3)

Shared memory (SHM) against Unix domain sockets (UDS), two suites, one driver.
This page is only a pointer and a usage summary:

- **[`HANDOFF.md`](HANDOFF.md)**: the current review guide (what changed, why,
  how it was verified, the steps for the final run).
- **[`results/README.md`](results/README.md)**: the results, how they were
  measured, the output schema and known limitations. Start there for numbers.

## Running

One command, the same on Linux and Windows (Git Bash), from a clean tree; it
builds at HEAD, runs both suites (ringbench and the upstream perf harness in
`perf/benchmarkapps`) over both arms (`default`, `equal`), resumes an
interrupted run and ends with `check_consistency.py`:

```bash
bash benchmark-shm/run_g3_matrix.sh --dotnet <path to dotnet> \
  [--shm-profile default|futex|spin|frame16k] [--host-note "<host description>"] \
  [--os-label <output label>] [--smoke]
```

| Preset | SHM environment | Wake (Linux / Windows) | Cells | Notes |
|---|---|---|---|---|
| `default` | none | eventfd / named events | full matrix | library defaults, gRFC SHM/H2-1 profile, no spin |
| `futex` | `SHM_EVENTFD_WAKE=0` | futex / — | c1, c10, c100 x 1 B-64 KiB | Linux only; the futex fallback, for comparison |
| `spin` | `SHM_EVENTFD_WAKE=0`, `SHM_FUTEX_SPIN_ITERATIONS=adaptive` | futex / — | as `futex` | Linux only; adaptive pre-wait spin 2,000-10,000 (starts at 3,000, never below 2,000); not comparable cell by cell with Go's `spin` |
| `frame16k` | `SHM_FAIR_MAX_FRAME=16384` | eventfd / named events | c1, c10 x 16 KiB-4 MiB | outside the SHM/H2-1 profile; also turns off inline continuations and the server's HEADERS+DATA+trailers coalescing |

- `--dotnet` is resolved to an absolute executable first; anything else is
  refused. Presets are gated on the detected OS; `--os-label` only names the
  output directory (`benchmark-shm/out/g3/<label>/[profile-<name>/]`).
- `--host-note` is free text recorded as `host_note` in every results file
  (e.g. `"Azure Standard_D16as_v5, dedicated, nothing else running"`); the
  host kind (`vm-hyperv`, `vm`, `wsl2`, `physical:<model>`) is detected.
- Before every block the driver waits (at most 600 s) for a quiet host, takes
  a 3 s idle baseline and runs the anchor cell (UDS unary 1 B c1, equal arm);
  every repetition records steal, other load, anchor drift, thread counts,
  refused streams and, for SHM, the observed wake mechanism. An eventfd
  preset fails a repetition whose connections fell back to futex. Rules:
  [`g3_host.py`](g3_host.py).
- `--smoke` is a few-minute check of the same path (not data).
- Linux pre-flight (c100/c1000) resource peaks:
  `bash benchmark-shm/preflight_monitor.sh <seconds> <out.tsv>` in a second
  terminal while the pre-flight runs.

## Files

| Path | What it is |
|---|---|
| `run_g3_matrix.sh` | the driver (use this) |
| `ringbench/` | suite 1: `Matrix.cs` (matrix), `Http2Parity.cs` (arms), `HostProbe.cs` (quiescence, wake read-back), `SystemCpu.cs`, `ShmProfile.cs` |
| `run_official_harness.py` | suite 2: drives `perf/benchmarkapps` GrpcClient + GrpcAspNetCoreServer (in place of crank) |
| `g3_host.py` | baseline, anchor and block bookkeeping, host kind, shared rules |
| `shm_profiles.json` | the presets |
| `check_consistency.py` | flags cells measured while the machine was disturbed |
| `preflight_monitor.sh` | Linux resource monitor for the pre-flight |
| `merge_results.py`, `compare_*.py`, `analyze_speedup.py`, `benchmark_runner.py` | post-hoc tools |
| `results/` | committed results and their report |
| `client/`, `server/`, `run_benchmarks.sh` | dead (a superseded harness); do not use |

Build on the OS you measure: the transport compiles `#if WINDOWS` / `#if LINUX`
from the build machine's OS.

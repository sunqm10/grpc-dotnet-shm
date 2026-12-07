#!/usr/bin/env python3
"""Drive the standard gRPC .NET perf harness over SHM and UDS.

The "standard" benchmark is the upstream pair in perf/benchmarkapps:
GrpcClient (load generator) and GrpcAspNetCoreServer (BenchmarkService).
Upstream drives them through crank; we have no crank controller, so this
script plays that role. It does NOT change how either app measures - the
client's own `--latency` output (RPS, mean, p50/p90/p99) is parsed verbatim.

Output is the same `grfc-g3-bench-v1` schema as ringbench's --matrix mode, with
a top-level "harness" field, so the two suites can be compared cell-for-cell.

Methodology, chosen to match the shared gRFC G3 contract:

  * concurrency N  ->  `-c 1 --streams N`: one connection carrying N concurrent
    calls, the same model ringbench uses.
  * each cell gets a FRESH server process; each repetition a fresh client
    process. Long-lived processes accumulate dead Large Object Heap buffers
    under Server GC and skew later cells (see ringbench's Matrix.cs).
  * warmup and duration are the client's own -w / -d; repetitions are
    separate client runs, reported as the per-metric median.
  * throughput is single-direction: RPS x payload_bytes.

Fields the upstream harness does not measure (cpu_us_per_op, rss_peak_mb) are
emitted as null rather than estimated.

Usage (from benchmark-shm/):
    python -I run_official_harness.py --out results/official/windows/results.json
"""

import argparse
import json
import os
import platform
import re
import shutil
import statistics
import subprocess
import sys
import time
import uuid
from pathlib import Path

SCHEMA = "grfc-g3-bench-v1"
SCRIPT_DIR = Path(__file__).resolve().parent
REPO_ROOT = SCRIPT_DIR.parent
SERVER_DLL = REPO_ROOT / "perf/benchmarkapps/GrpcAspNetCoreServer/bin/Release/net10.0/GrpcAspNetCoreServer.dll"
CLIENT_DLL = REPO_ROOT / "perf/benchmarkapps/GrpcClient/bin/Release/net10.0/GrpcClient.dll"

# Contract workload name -> upstream GrpcClient scenario.
SCENARIOS = {"unary": "unary", "streaming": "pingpongstreaming"}

# Lines the client prints with --latency (see GrpcClient Program.cs).
RE_RPS = re.compile(r"RPS:\s*([\d,]+)")
RE_MEAN = re.compile(r"Mean latency:\s*([\d.]+)ms")
RE_PCT = re.compile(r"(\d+) percentile latency:\s*([\d.]+)ms")
# GrpcClient logs every failed call as "Error message: <exception>" and then
# keeps going - failures still count toward RPS and latency. A failure INSIDE
# the measurement window invalidates the repetition.
#
# Failures AFTER the window are a different thing. When the duration elapses
# the client cancels every in-flight call, and on the UDS path (Kestrel +
# SocketsHttpHandler) some of those cancellations surface as
# Unavailable/"Error reading next message" instead of Cancelled, which is the
# only status the client recognises as expected. Timestamps show every such
# error lands within tens of milliseconds after the window closes and never
# inside it, at most one per stream. They are shutdown noise, not failures.
RE_CALL_ERROR = re.compile(r"^\[(\d\d):(\d\d):(\d\d)\.(\d+)\][^\n]*?Error message:\s*(.+)$", re.MULTILINE)
RE_SCENARIO_START = re.compile(r"^\[(\d\d):(\d\d):(\d\d)\.(\d+)\] Starting \w+$", re.MULTILINE)
# Slack for the client's own timer starting a moment after its log line.
WINDOW_END_SLACK_S = 0.25


def _clock(h, m, s, frac):
    # GrpcClient logs with a 12-hour "hh" clock; callers only compare times
    # within one run, so fold onto a 12 h circle and handle the wrap.
    return (int(h) % 12) * 3600 + int(m) * 60 + int(s) + float("0." + frac)


def in_window_errors(out, warmup, duration):
    """Return the failed calls that happened inside the measurement window."""
    errors = RE_CALL_ERROR.findall(out)
    starts = RE_SCENARIO_START.findall(out)
    if not errors:
        return []
    if not starts:
        return [e[4] for e in errors]   # cannot tell when: be conservative
    t0 = _clock(*starts[0])
    end = warmup + duration - WINDOW_END_SLACK_S
    real = []
    for *hms, msg in errors:
        elapsed = (_clock(*hms) - t0) % (12 * 3600)
        if elapsed < end:
            real.append(msg)
    return real

# Raised on both client and server, matching ringbench. gRPC's default 4 MiB
# limit rejects a 4 MiB payload once the protobuf envelope is added
# (4194319 > 4194304), which would otherwise make every 4 MiB cell a
# fast-failing loop that looks like impossibly high throughput.
MAX_MESSAGE_BYTES = 512 * 1024 * 1024

# Server readiness markers.
READY_SHM = "SHM gRPC server listening on segment"
READY_UDS = ("Now listening on", "Application started", "Socket path:")


def log(msg):
    print(f"[{time.strftime('%H:%M:%S')}] {msg}", flush=True)


def os_label():
    if sys.platform.startswith("win"):
        return "windows"
    if sys.platform.startswith("linux"):
        try:
            v = Path("/proc/version").read_text(errors="ignore")
            if "microsoft" in v.lower() or "wsl" in v.lower():
                return "linux-wsl2"
        except OSError:
            pass
        return "linux"
    return sys.platform


def cpu_name():
    if sys.platform.startswith("linux"):
        try:
            for line in Path("/proc/cpuinfo").read_text().splitlines():
                if line.startswith("model name"):
                    return line.split(":", 1)[1].strip()
        except OSError:
            pass
    return os.environ.get("PROCESSOR_IDENTIFIER") or platform.processor() or "unknown"


def git(*args):
    try:
        return subprocess.run(["git", *args], cwd=REPO_ROOT, capture_output=True,
                              text=True, timeout=30).stdout.strip()
    except Exception:
        return ""


def dotnet_version(dotnet):
    try:
        return subprocess.run([dotnet, "--version"], capture_output=True, text=True,
                              timeout=60).stdout.strip()
    except Exception:
        return "unknown"


# ---------------------------------------------------------------------------
# Process management
# ---------------------------------------------------------------------------

def uds_path(name):
    # Must agree with ResolveUdsPath in both apps: Path.GetTempPath() + name.
    import tempfile
    return Path(tempfile.gettempdir()) / name


def cleanup_shm(segment):
    """Remove both the data segment and its _ctl companion.

    On Windows the segments are pagefile-backed and vanish with the last
    handle, so there is nothing to do once the server process is gone. On
    Linux they live in /dev/shm and leak unless removed explicitly.
    """
    if not sys.platform.startswith("linux"):
        return
    for f in Path("/dev/shm").glob(f"*{segment}*"):
        try:
            f.unlink()
        except OSError:
            pass


def start_server(dotnet, transport, endpoint, ready_timeout=60, shm_single_stream=False):
    limit = ["--maxMessageSize", str(MAX_MESSAGE_BYTES)]
    if transport == "shm":
        args = [dotnet, str(SERVER_DLL), "--shmSegmentName", endpoint] + limit
        if shm_single_stream:
            args.append("--shmSingleStream")
        markers = (READY_SHM,)
    elif transport == "uds":
        p = uds_path(endpoint)
        if p.exists():
            p.unlink()
        args = [dotnet, str(SERVER_DLL), "--protocol", "h2c", "--udsFileName", endpoint] + limit
        markers = READY_UDS
    else:
        raise ValueError(transport)

    proc = subprocess.Popen(args, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                            stdin=subprocess.DEVNULL, text=True, bufsize=1,
                            cwd=SERVER_DLL.parent)
    deadline = time.time() + ready_timeout
    seen = []
    while time.time() < deadline:
        line = proc.stdout.readline()
        if not line:
            if proc.poll() is not None:
                raise RuntimeError(f"server exited early ({proc.returncode}): {''.join(seen)[-800:]}")
            continue
        seen.append(line)
        if any(m in line for m in markers):
            break
    else:
        stop_server(proc)
        raise RuntimeError(f"server not ready after {ready_timeout}s: {''.join(seen)[-800:]}")

    # Kestrel prints "Socket path:" before it actually binds; give the
    # listener a moment so the first client connect does not race it.
    if transport == "uds":
        for _ in range(100):
            if uds_path(endpoint).exists():
                break
            time.sleep(0.05)
        time.sleep(0.5)

    # Keep draining server output so a full pipe can never block it.
    import threading
    threading.Thread(target=lambda: [None for _ in proc.stdout], daemon=True).start()
    return proc


def stop_server(proc):
    if proc.poll() is None:
        proc.terminate()
        try:
            proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait(timeout=10)


def run_client(dotnet, transport, endpoint, scenario, payload, conc, warmup, duration, shm_single_stream=False):
    args = [dotnet, str(CLIENT_DLL),
            "--url", "http://localhost:5000", "--protocol", "h2c",
            "--scenario", scenario, "-c", "1", "--streams", str(conc),
            "-w", str(warmup), "-d", str(duration), "--latency",
            "--requestSize", str(payload), "--responseSize", str(payload),
            "--maxMessageSize", str(MAX_MESSAGE_BYTES)]
    args += ["--shmSegmentName", endpoint] if transport == "shm" else ["--udsFileName", endpoint]
    if transport == "shm" and shm_single_stream:
        args.append("--shmSingleStream")

    budget = (warmup + duration) * 3 + 120
    r = subprocess.run(args, capture_output=True, text=True, timeout=budget,
                       stdin=subprocess.DEVNULL, cwd=CLIENT_DLL.parent)
    out = r.stdout + r.stderr

    errors = in_window_errors(out, warmup, duration)
    if errors:
        raise RuntimeError(f"{len(errors)} failed call(s) inside the measurement window; "
                           f"first: {errors[0].strip()[:200]}")

    rps = RE_RPS.findall(out)
    mean = RE_MEAN.findall(out)
    pct = {int(p): float(v) for p, v in RE_PCT.findall(out)}
    if r.returncode != 0 or not rps or not mean or 50 not in pct:
        tail = out.strip().splitlines()[-6:]
        raise RuntimeError(f"client exit {r.returncode}: " + " | ".join(tail))

    return {
        # The client reports milliseconds; the schema is microseconds.
        "p50": pct[50] * 1000.0,
        "p90": pct.get(90, float("nan")) * 1000.0,
        "p99": pct.get(99, float("nan")) * 1000.0,
        "mean": float(mean[-1]) * 1000.0,
        "rps": float(rps[-1].replace(",", "")),
    }


# ---------------------------------------------------------------------------
# Matrix
# ---------------------------------------------------------------------------

def shape(transport):
    """Flow-control shape in effect. The official apps run with the transport
    defaults - there is no fair/tuned arm here."""
    if transport == "shm":
        ring = 64 * 1024 * 1024          # ShmGrpcServer default ringCapacity
        return ring, 32 * 1024 * 1024, min(128 * 1024 * 1024, ring // 3)
    return None, None, 16384             # Kestrel defaults; frame size not tunable


def median(xs):
    return statistics.median(xs) if xs else None


def build_run(workload, transport, payload, conc, opt, samples):
    ring, window, frame = shape(transport)
    rps = median([s["rps"] for s in samples])
    return {
        "workload": workload, "transport": transport,
        "payload_bytes": payload, "concurrency": conc,
        "warmup_s": opt.warmup, "duration_s": opt.duration,
        "repetitions": len(samples),
        "latency_us": {k: round(median([s[k] for s in samples]), 3)
                       for k in ("p50", "p90", "p99", "mean")},
        "throughput_mb_per_s": round(rps * payload / (1024 * 1024), 3),
        "throughput_counts_both_directions": False,
        "rps": round(rps, 1),
        "cpu_us_per_op": None,   # not measured by the upstream harness
        "rss_peak_mb": None,     # not measured by the upstream harness
        "ring_bytes": ring, "stream_window_bytes": window, "max_frame_bytes": frame,
    }


def cell_key(r):
    return f"{r['transport']}/{r['workload']}/{r['payload_bytes']}B/c{r['concurrency']}"


def write(meta, path):
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(".json.tmp")
    tmp.write_text(json.dumps(meta, indent=2))
    os.replace(tmp, path)


def main():
    ap = argparse.ArgumentParser(description=__doc__,
                                 formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--out", required=True, type=Path)
    ap.add_argument("--dotnet", default="dotnet")
    ap.add_argument("--transports", default="shm,uds")
    ap.add_argument("--workloads", default="unary,streaming")
    ap.add_argument("--payloads", default="1,1024,16384,65536,262144,1048576,4194304")
    ap.add_argument("--concurrency", default="1,8,64")
    ap.add_argument("--warmup", type=int, default=5)
    ap.add_argument("--duration", type=int, default=30)
    ap.add_argument("--reps", type=int, default=3)
    ap.add_argument("--commit", help="override the recorded commit SHA")
    ap.add_argument("--no-resume", action="store_true")
    ap.add_argument("--shm-single-stream", action="store_true",
                    help="enable SHM single-stream mode on both peers (library documents it as safe only at concurrency 1)")
    opt = ap.parse_args()

    for dll in (SERVER_DLL, CLIENT_DLL):
        if not dll.exists():
            sys.exit(f"missing {dll} - build it first (Release)")

    sha = opt.commit or git("rev-parse", "HEAD")
    dirty = bool(git("status", "--porcelain", "--untracked-files=no")) and not opt.commit
    meta = {
        "schema": SCHEMA, "lang": "dotnet",
        "harness": "perf/benchmarkapps (upstream GrpcClient + GrpcAspNetCoreServer)",
        "commit": sha, "dirty": dirty,
        "toolchain": f".NET SDK {dotnet_version(opt.dotnet)}",
        "os": os_label(), "arch": "amd64" if platform.machine().lower() in ("amd64", "x86_64") else platform.machine().lower(),
        "cpu": cpu_name(), "cores": os.cpu_count(), "threads": os.cpu_count(),
        "arm": "tuned",   # upstream apps run transport defaults; no fair arm
        "process_model": "separate",
        "started_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "concurrency_model": "1 connection x N streams (GrpcClient -c 1 --streams N)",
        "max_message_bytes": MAX_MESSAGE_BYTES,
        "shm_single_stream": opt.shm_single_stream,
        "runs": [], "complete": False,
    }

    done = set()
    if not opt.no_resume and opt.out.exists():
        prev = json.loads(opt.out.read_text())
        meta["runs"] = prev.get("runs", [])
        if prev.get("skipped"):
            meta["skipped"] = prev["skipped"]
        # Cells carried over from a different commit keep their provenance,
        # so a resumed file never misrepresents which build measured what.
        prev_commit = prev.get("commit")
        if prev_commit and prev_commit != sha:
            for r in meta["runs"]:
                r.setdefault("measured_at_commit", prev_commit)
            log(f"resuming a file measured at {prev_commit[:12]}; carried cells are stamped")
        done = {cell_key(r) for r in meta["runs"]}
        log(f"resuming: {len(done)} cell(s) already measured")

    log(f"official harness  commit={sha[:12]} dirty={dirty} os={meta['os']}")
    transports = opt.transports.split(",")
    workloads = opt.workloads.split(",")
    payloads = [int(x) for x in opt.payloads.split(",")]
    concs = [int(x) for x in opt.concurrency.split(",")]

    # Cell-major, transport-minor, so each cell's SHM and UDS runs are
    # adjacent in time; see the matching note in ringbench's Matrix.cs.
    for workload in workloads:
        for payload in payloads:
            for conc in concs:
                for transport in transports:
                    key = f"{transport}/{workload}/{payload}B/c{conc}"
                    if key in done:
                        continue
                    endpoint = f"official_{transport}_{uuid.uuid4().hex[:12]}"
                    samples = []
                    server = None
                    try:
                        server = start_server(opt.dotnet, transport, endpoint,
                                              shm_single_stream=opt.shm_single_stream)
                        for rep in range(opt.reps):
                            try:
                                s = run_client(opt.dotnet, transport, endpoint,
                                               SCENARIOS[workload], payload, conc,
                                               opt.warmup, opt.duration,
                                               shm_single_stream=opt.shm_single_stream)
                                samples.append(s)
                                log(f"  {key} rep{rep + 1}: p50={s['p50']:.1f}us "
                                    f"p99={s['p99']:.1f}us rps={s['rps']:.0f}")
                            except Exception as e:
                                why = ("timed out" if isinstance(e, subprocess.TimeoutExpired)
                                       else str(e))[:300]
                                log(f"  {key} rep{rep + 1}: FAILED ({why})")
                                meta.setdefault("skipped", []).append(f"{key} rep{rep + 1}: {why}")
                                break
                    except Exception as e:
                        log(f"  {key}: server FAILED ({str(e)[:200]})")
                        meta.setdefault("skipped", []).append(f"{key}: server: {str(e)[:300]}")
                    finally:
                        if server is not None:
                            stop_server(server)
                        if transport == "shm":
                            cleanup_shm(endpoint)
                        else:
                            try:
                                uds_path(endpoint).unlink()
                            except OSError:
                                pass

                    if samples:
                        meta["runs"].append(build_run(workload, transport, payload, conc, opt, samples))
                    write(meta, opt.out)

    meta["complete"] = True
    write(meta, opt.out)
    log(f"wrote {len(meta['runs'])} cells to {opt.out} "
        f"({len(meta.get('skipped', []))} skipped entr(ies))")


if __name__ == "__main__":
    main()

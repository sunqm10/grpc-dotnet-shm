#!/usr/bin/env python3
"""Drive the standard gRPC .NET perf harness over SHM and UDS.

The "standard" benchmark is the upstream pair in perf/benchmarkapps:
GrpcClient (load generator) and GrpcAspNetCoreServer (BenchmarkService).
Upstream drives them through crank; we have no crank controller, so this
script plays that role. It does NOT change how either app measures - the
client's own `--latency` output (RPS, mean, p50/p90/p99) is parsed verbatim.

Output is the same `grfc-g3-bench-v1` schema as ringbench's --matrix mode, with
a top-level "harness" field, so the two suites can be compared cell-for-cell.

Methodology, chosen to match ringbench's --matrix mode:

  * two arms (--arm): "default" runs both transports at library and framework
    defaults; "equal" raises UDS's HTTP/2 settings to the SHM profile's
    (32 MiB stream window, 2^31-1 connection window, 2^24-1 max frame,
    100 streams, no HPACK table) where .NET allows it. Values actually in
    effect are read back from the apps' own log lines and recorded per run.
  * two concurrency models (--models): "multiplexed" is `-c 1 --streams N`,
    one connection carrying N concurrent calls, SHM single-stream mode off;
    "clients" is `-c N --streams 1`, N channels each with its own connection
    and one call in flight, SHM single-stream mode on.
  * machine-wide CPU utilisation is sampled during each repetition's
    measurement window (from the client's "Finished warming up." line to
    the end of the duration).
  * each cell gets a FRESH server process; each repetition a fresh client
    process. Long-lived processes accumulate dead Large Object Heap buffers
    under Server GC and skew later cells (see ringbench's Matrix.cs).
  * warmup and duration are the client's own -w / -d; repetitions are
    separate client runs, reported as the per-metric median.
  * throughput is single-direction: RPS x payload_bytes.

Fields the upstream harness does not measure (cpu_us_per_op, rss_peak_mb) are
emitted as null rather than estimated.

Usage (from benchmark-shm/), the same on Windows and Linux:
    python -I run_official_harness.py --arm equal --out results/official/<os>/equal/results.json
"""

import argparse
import ctypes
import json
import threading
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

PROFILES_FILE = SCRIPT_DIR / "shm_profiles.json"


def load_shm_profile(name):
    """The SHM preset NAME from shm_profiles.json; exits on an unknown name."""
    profiles = {k: v for k, v in json.loads(PROFILES_FILE.read_text()).items() if not k.startswith("_")}
    if name not in profiles:
        sys.exit(f"unknown SHM profile '{name}' (known: {', '.join(profiles)})")
    p = profiles[name]
    return {"name": name, "env": dict(p["env"]), "in_shm_h2_profile": p["in_shm_h2_profile"],
            "description": p["description"], "os": p.get("os")}


def shm_profile_violation(profile):
    """Why this environment may not run under PROFILE, or None: the SHM_*
    variables must be exactly the preset's, on an OS it allows."""
    actual = {k: v for k, v in os.environ.items() if k.startswith("SHM_")}
    problems = []
    for k in sorted(actual):
        if k not in profile["env"]:
            problems.append(f"{k}={actual[k]} is not part of SHM profile '{profile['name']}'")
        elif profile["env"][k] != actual[k]:
            problems.append(f"{k}={actual[k]}, but SHM profile '{profile['name']}' sets {profile['env'][k]}")
    for k, v in profile["env"].items():
        if k not in actual:
            problems.append(f"SHM profile '{profile['name']}' requires {k}={v}, which is not set")
    here = "windows" if sys.platform.startswith("win") else "linux" if sys.platform.startswith("linux") else "other"
    if profile["os"] and here not in profile["os"]:
        problems.append(f"SHM profile '{profile['name']}' runs on {'/'.join(profile['os'])} only, not {here}")
    return "; ".join(problems) or None


# Contract workload name -> upstream GrpcClient scenario.
SCENARIOS = {"unary": "unary", "streaming": "pingpongstreaming"}

# Lines the client prints with --latency (see GrpcClient Program.cs).
RE_RPS = re.compile(r"RPS:\s*([\d,]+)")
RE_MEAN = re.compile(r"Mean latency:\s*([\d.]+)ms")
RE_PCT = re.compile(r"(\d+) percentile latency:\s*([\d.]+)ms")
# GrpcClient --preconnect: the connections opened all at once before the scenario.
RE_CONNECT = re.compile(r"Connected (\d+) connection\(s\) concurrently: total ([\d.]+) ms, "
                        r"p50 ([\d.]+) ms, p99 ([\d.]+) ms, max ([\d.]+) ms")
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

RE_WARMED = re.compile(r"^\[(\d\d):(\d\d):(\d\d)\.(\d+)\] Finished warming up\.", re.MULTILINE)
RE_KESTREL_H2 = re.compile(r"Kestrel HTTP/2 limits: stream_window=(\d+) connection_window=(\d+) "
                           r"max_frame_size=(\d+) max_streams=(\d+) header_table_size=(\d+)")
RE_CLIENT_H2 = re.compile(r"SocketsHttpHandler HTTP/2: initial_stream_window=(\d+) dynamic_window_sizing=(\w+) "
                          r"max_stream_window=(\S+) multiple_connections=(\w+)")

# SHM/H2-1 profile values the equal arm raises UDS to (see ringbench Http2Parity.cs).
EQUAL_STREAM_WINDOW = 32 * 1024 * 1024
MAX_FRAME_24 = (1 << 24) - 1
MAX_STREAMS = 100
SOCKETS_CONNECTION_WINDOW = 64 * 1024 * 1024   # SocketsHttpHandler constant, no API
SOCKETS_MAX_FRAME = 16384                       # SocketsHttpHandler always sends 16 KiB
DEFAULT_RING = 64 * 1024 * 1024


class SystemCpu:
    """Machine-wide CPU: busy percent of all logical CPUs between snapshots.

    Windows: GetSystemTimes (kernel time includes idle). Linux: /proc/stat.
    Snapshots are taken every 0.25 s during a client run and the window is cut
    out afterwards, using the client's own log timestamps.
    """

    @staticmethod
    def snapshot():
        try:
            if sys.platform.startswith("win"):
                idle, kernel, user = (ctypes.c_ulonglong() for _ in range(3))
                if not ctypes.windll.kernel32.GetSystemTimes(ctypes.byref(idle), ctypes.byref(kernel), ctypes.byref(user)):
                    return None
                return idle.value, kernel.value + user.value
            with open("/proc/stat") as f:
                for line in f:
                    if line.startswith("cpu "):
                        v = [int(x) for x in line.split()[1:9]]
                        v += [0] * (8 - len(v))
                        return v[3] + v[4], sum(v)
        except Exception:
            return None
        return None

    def __init__(self):
        self.samples = []          # (local seconds-of-day mod 12 h, idle, total)
        self._stop = threading.Event()
        self._thread = threading.Thread(target=self._run, daemon=True)

    def _run(self):
        while not self._stop.is_set():
            snap = self.snapshot()
            if snap:
                t = time.time()
                lt = time.localtime(t)
                tod = (lt.tm_hour % 12) * 3600 + lt.tm_min * 60 + lt.tm_sec + (t % 1)
                self.samples.append((tod, *snap))
            self._stop.wait(0.25)

    def __enter__(self):
        self._thread.start()
        return self

    def __exit__(self, *exc):
        self._stop.set()
        self._thread.join(timeout=5)

    def busy_percent(self, start_tod, seconds):
        """Busy percent between the samples nearest start and start+seconds."""
        if len(self.samples) < 2:
            return None

        def nearest(target):
            return min(self.samples, key=lambda x: abs(((x[0] - target + 6 * 3600) % (12 * 3600)) - 6 * 3600))

        a, b = nearest(start_tod), nearest((start_tod + seconds) % (12 * 3600))
        dt = b[2] - a[2]
        if dt <= 0:
            return None
        return max(0.0, min(100.0, 100.0 * (1 - (b[1] - a[1]) / dt)))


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
    """SDK version and the newest .NET 10 runtime, which the net10.0 apps roll forward to."""
    try:
        sdk = subprocess.run([dotnet, "--version"], capture_output=True, text=True,
                             timeout=60, cwd=REPO_ROOT).stdout.strip()
        runtimes = subprocess.run([dotnet, "--list-runtimes"], capture_output=True, text=True,
                                  timeout=60).stdout.splitlines()
        rt = sorted((l.split()[1] for l in runtimes if l.startswith("Microsoft.NETCore.App 10.")),
                    key=lambda v: [int(x) for x in v.split(".")])
        return f".NET SDK {sdk}, runtime Microsoft.NETCore.App {rt[-1] if rt else 'unknown'}"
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
    """Remove the segment, its _ctl companion and every per-connection segment.

    Segments are files on both platforms: /dev/shm/grpc_shm_<name>* on Linux,
    %TEMP%/grpc_shm_<name>* on Windows. They outlive the processes unless
    removed, and a 1000-client cell leaves 1000 of them (2 GB at a 1 MiB
    ring). A file still mapped by an exiting process cannot be deleted on
    Windows, so retry briefly.
    """
    import tempfile
    root = Path("/dev/shm") if sys.platform.startswith("linux") else Path(tempfile.gettempdir())
    for attempt in range(20):
        left = 0
        for f in root.glob(f"grpc_shm_{segment}*"):
            try:
                f.unlink()
            except OSError:
                left += 1
        if not left:
            return
        time.sleep(0.25)


def kestrel_args(arm):
    if arm != "equal":
        return []
    return ["--h2StreamWindow", str(EQUAL_STREAM_WINDOW), "--h2ConnectionWindow", str(2**31 - 1),
            "--h2MaxFrameSize", str(MAX_FRAME_24), "--h2MaxStreams", str(MAX_STREAMS),
            "--h2HeaderTableSize", "0"]


def start_server(dotnet, transport, endpoint, cell, ready_timeout=120):
    """Returns (process, server log lines up to readiness)."""
    limit = ["--maxMessageSize", str(MAX_MESSAGE_BYTES)]
    if transport == "shm":
        args = [dotnet, str(SERVER_DLL), "--shmSegmentName", endpoint] + limit
        if cell["single_stream"]:
            args.append("--shmSingleStream")
        if cell["ring"] != DEFAULT_RING:
            args += ["--shmRingBytes", str(cell["ring"])]
        markers = (READY_SHM,)
    elif transport == "uds":
        p = uds_path(endpoint)
        if p.exists():
            p.unlink()
        args = ([dotnet, str(SERVER_DLL), "--protocol", "h2c", "--udsFileName", endpoint]
                + limit + kestrel_args(cell["arm"]))
        # The HTTP/2 limits line comes after "Socket path:"; read up to it so
        # the effective Kestrel settings are captured.
        markers = ("Kestrel HTTP/2 limits:",)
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
    threading.Thread(target=lambda: [None for _ in proc.stdout], daemon=True).start()
    return proc, "".join(seen)


def stop_server(proc):
    if proc.poll() is None:
        proc.terminate()
        try:
            proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait(timeout=10)


def client_env(arm):
    env = dict(os.environ)
    if arm == "equal":
        # SocketsHttpHandler reads both once per process; a 32 MiB stream
        # window needs the maximum raised, and a fixed window (no BDP growth,
        # no RTT pings) matches SHM.
        env["DOTNET_SYSTEM_NET_HTTP_SOCKETSHTTPHANDLER_FLOWCONTROL_MAXSTREAMWINDOWSIZE"] = str(EQUAL_STREAM_WINDOW)
        env["DOTNET_SYSTEM_NET_HTTP_SOCKETSHTTPHANDLER_HTTP2FLOWCONTROL_DISABLEDYNAMICWINDOWSIZING"] = "true"
    return env


def run_client(dotnet, transport, endpoint, scenario, payload, cell, warmup, duration):
    # --preconnect: open every connection, all at once, before the scenario
    # and report how long it took (recorded as "connect", not in latency).
    if cell["model"] == "clients":
        topology = ["-c", str(cell["conc"]), "--streams", "1", "--preconnect"]
    else:
        topology = ["-c", "1", "--streams", str(cell["conc"]), "--preconnect"]
    args = [dotnet, str(CLIENT_DLL),
            "--url", "http://localhost:5000", "--protocol", "h2c",
            "--scenario", scenario, *topology,
            "-w", str(warmup), "-d", str(duration), "--latency",
            "--requestSize", str(payload), "--responseSize", str(payload),
            "--maxMessageSize", str(MAX_MESSAGE_BYTES)]
    if transport == "shm":
        args += ["--shmSegmentName", endpoint, "--shmMaxConnections", "1"]
        if cell["single_stream"]:
            args.append("--shmSingleStream")
        if cell["ring"] != DEFAULT_RING:
            args += ["--shmRingBytes", str(cell["ring"])]
    else:
        args += ["--udsFileName", endpoint]
        if cell["arm"] == "equal":
            args += ["--h2StreamWindow", str(EQUAL_STREAM_WINDOW)]

    # Opening 1000 SHM connections takes most of a minute on Windows.
    budget = (warmup + duration) * 3 + 120 + (cell["conc"] * 0.25 if cell["model"] == "clients" else 0)
    with SystemCpu() as cpu:
        r = subprocess.run(args, capture_output=True, text=True, timeout=budget,
                           stdin=subprocess.DEVNULL, cwd=CLIENT_DLL.parent, env=client_env(cell["arm"]))
    out = r.stdout + r.stderr
    warmed = RE_WARMED.findall(out)
    sys_cpu = cpu.busy_percent(_clock(*warmed[0]), duration) if warmed else None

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

    h2 = RE_CLIENT_H2.search(out)
    conn = RE_CONNECT.search(out)
    return {
        "connect": {"connections": int(conn.group(1)), "total_ms": float(conn.group(2)),
                    "p50_ms": float(conn.group(3)), "p99_ms": float(conn.group(4)),
                    "max_ms": float(conn.group(5))} if conn else None,
        # The client reports milliseconds; the schema is microseconds.
        "p50": pct[50] * 1000.0,
        "p90": pct.get(90, float("nan")) * 1000.0,
        "p99": pct.get(99, float("nan")) * 1000.0,
        "mean": float(mean[-1]) * 1000.0,
        "rps": float(rps[-1].replace(",", "")),
        "system_cpu_percent": sys_cpu,
        "client_h2": h2.groups() if h2 else None,
    }


# ---------------------------------------------------------------------------
# Matrix
# ---------------------------------------------------------------------------

def http2_block(transport, cell, server_log, client_h2):
    """Effective HTTP/2 settings per direction, read back where possible."""
    if transport == "shm":
        frame = min(cell["ring"] // 3, MAX_FRAME_24)
        d = {"stream_window": EQUAL_STREAM_WINDOW, "connection_window": 2**31 - 1, "max_frame": frame}
        return {"client_to_server": d, "server_to_client": dict(d),
                "max_concurrent_streams_per_connection": MAX_STREAMS, "hpack_dynamic_table": 0,
                "notes": "SHM/H2-1 profile values (library constants); nothing is negotiated. "
                         "The connection window is not enforced (the ring provides back-pressure)."}
    k = RE_KESTREL_H2.search(server_log or "")
    kv = [int(x) for x in k.groups()] if k else [None] * 5
    c2s = {"stream_window": kv[0], "connection_window": kv[1], "max_frame": SOCKETS_MAX_FRAME}
    s2c = {"stream_window": None, "connection_window": SOCKETS_CONNECTION_WINDOW,
           "max_frame": SOCKETS_MAX_FRAME, "dynamic_window_sizing": None}
    if client_h2:
        window, dynamic, max_window, _multi = client_h2
        s2c["stream_window"] = int(window)
        s2c["dynamic_window_sizing"] = dynamic == "on"
        if dynamic == "on":
            s2c["stream_window_grows_to"] = 16 * 1024 * 1024 if max_window == "default" else int(max_window)
    return {"client_to_server": c2s, "server_to_client": s2c,
            "max_concurrent_streams_per_connection": kv[3], "hpack_dynamic_table": kv[4],
            "kestrel_max_frame_size_setting": kv[2],
            "notes": "Kestrel values read back from the server log; client stream window from the client log. "
                     "Not configurable in .NET: SocketsHttpHandler sends 16 KiB frames and advertises no "
                     "SETTINGS_MAX_FRAME_SIZE (so Kestrel sends 16 KiB too); its connection window is a fixed 64 MiB."}


def median(xs):
    return statistics.median(xs) if xs else None


def build_run(workload, transport, payload, cell, opt, samples, server_log):
    rps = median([x["rps"] for x in samples])
    h2 = http2_block(transport, cell, server_log, next((x["client_h2"] for x in samples if x["client_h2"]), None))
    cpu = [x["system_cpu_percent"] for x in samples if x["system_cpu_percent"] is not None]
    sys_cpu = round(median(cpu), 3) if cpu else None
    shm = transport == "shm"
    return {
        "workload": workload, "transport": transport,
        "payload_bytes": payload, "concurrency": cell["conc"],
        "arm": cell["arm"], "concurrency_model": cell["model"],
        "connections": cell["conc"] if cell["model"] == "clients" else 1,
        "shm_single_stream": cell["single_stream"] if shm else None,
        "warmup_s": opt.warmup, "duration_s": opt.duration,
        "repetitions": len(samples),
        "latency_us": {k: round(median([x[k] for x in samples]), 3)
                       for k in ("p50", "p90", "p99", "mean")},
        "throughput_mb_per_s": round(rps * payload / (1024 * 1024), 3),
        "throughput_counts_both_directions": False,
        "rps": round(rps, 1),
        "cpu_us_per_op": None,   # not measured by the upstream harness
        "rss_peak_mb": None,     # not measured by the upstream harness
        "system_cpu_percent": sys_cpu,
        "system_cpu_busy_cores": round(sys_cpu / 100 * os.cpu_count(), 3) if sys_cpu is not None else None,
        "ring_bytes": cell["ring"] if shm else None,
        "stream_window_bytes": h2["client_to_server"]["stream_window"],
        "max_frame_bytes": h2["client_to_server"]["max_frame"],
        "http2": h2,
        "connect": connect_block(samples),
    }


def connect_block(samples):
    """Opening the connections, all at once, before each repetition's client
    run; medians over repetitions. Not part of latency_us."""
    conns = [x["connect"] for x in samples if x.get("connect")]
    if not conns:
        return None
    return {"mode": "concurrent", "connections": conns[0]["connections"],
            **{k: round(median([c[k] for c in conns]), 3) for k in ("total_ms", "p50_ms", "p99_ms", "max_ms")},
            "repetitions": len(conns),
            "measures": "each connection's first call (empty request), all connections started at once, "
                        "after a probe connection warmed the server; median over repetitions"}


def cell_key(r):
    return (f"{r['transport']}/{r['workload']}/{r['payload_bytes']}B/c{r['concurrency']}/"
            f"{r.get('concurrency_model', 'multiplexed')}")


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
    ap.add_argument("--arm", required=True, choices=["default", "equal"])
    ap.add_argument("--models", default="multiplexed,clients")
    ap.add_argument("--concurrency", default="1,10,100,1000")
    ap.add_argument("--clients-ring-bytes", type=int, default=1024 * 1024,
                    help="SHM ring per direction for the clients model at --high-concurrency and above")
    ap.add_argument("--high-concurrency", type=int, default=100)
    ap.add_argument("--high-concurrency-max-payload", type=int, default=65536)
    ap.add_argument("--warmup", type=int, default=5)
    ap.add_argument("--duration", type=int, default=30)
    ap.add_argument("--reps", type=int, default=3)
    ap.add_argument("--commit", help="override the recorded commit SHA")
    ap.add_argument("--no-resume", action="store_true")
    ap.add_argument("--shm-profile", default="default",
                    help="SHM preset from shm_profiles.json; its SHM_* variables and no others must be set")
    opt = ap.parse_args()

    # Both arms run SHM under one named preset (default: library defaults).
    shm_profile = load_shm_profile(opt.shm_profile)
    violation = shm_profile_violation(shm_profile)
    if violation:
        sys.exit("refusing to run: " + violation)

    for dll in (SERVER_DLL, CLIENT_DLL):
        if not dll.exists():
            sys.exit(f"missing {dll} - build it first (Release)")

    sha = opt.commit or git("rev-parse", "HEAD")
    dirty = bool(git("status", "--porcelain", "--untracked-files=no")) and not opt.commit
    meta = {
        "schema": SCHEMA, "lang": "dotnet",
        "harness": "perf/benchmarkapps (upstream GrpcClient + GrpcAspNetCoreServer)",
        "commit": sha, "dirty": dirty,
        "toolchain": dotnet_version(opt.dotnet),
        "os": os_label(), "arch": "amd64" if platform.machine().lower() in ("amd64", "x86_64") else platform.machine().lower(),
        "cpu": cpu_name(), "cores": os.cpu_count(), "threads": os.cpu_count(),
        "arm": opt.arm,
        "process_model": "separate",
        "started_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "concurrency_models": {
            "multiplexed": "GrpcClient -c 1 --streams N: one connection, N concurrent calls; SHM single-stream "
                           "off; above 100 calls the excess queue for stream slots on both transports",
            "clients": "GrpcClient -c N --streams 1: N channels in one client process, each with its own "
                       "connection and one call in flight; SHM single-stream on",
        },
        "clients_ring_bytes_at_high_concurrency": opt.clients_ring_bytes,
        "high_concurrency_rule": f"concurrency >= {opt.high_concurrency} runs payloads up to "
                                 f"{opt.high_concurrency_max_payload} B only",
        "max_message_bytes": MAX_MESSAGE_BYTES,
        "shm_profile": {k: shm_profile[k] for k in ("name", "env", "in_shm_h2_profile", "description")},
        "spin": {k: os.environ.get(k) for k in ("SHM_WRITER_SPIN_ITERATIONS", "SHM_WIN_ALLOW_SPIN",
                                                 "SHM_EVENTFD_WAKE", "SHM_FUTEX_SPIN_ITERATIONS")}
                | {"note": "exactly the SHM_* variables of shm_profile (enforced); see ringbench results for detail"},
        "system_cpu_method": ("GetSystemTimes" if sys.platform.startswith("win") else "/proc/stat")
                             + ", busy percent of all logical CPUs over the measurement window",
        "runs": [], "complete": False,
    }

    done = set()
    if not opt.no_resume and opt.out.exists():
        prev = json.loads(opt.out.read_text())
        # One file, one runtime: refuse to append after the machine's .NET changed.
        prev_profile = (prev.get("shm_profile") or {}).get("name", "default")
        if prev_profile != shm_profile["name"]:
            sys.exit(f"refusing to resume {opt.out}: measured with SHM profile '{prev_profile}', "
                     f"this run uses '{shm_profile['name']}'")
        if prev.get("toolchain") and prev["toolchain"] != meta["toolchain"]:
            sys.exit(f"refusing to resume {opt.out}: measured on '{prev['toolchain']}', now '{meta['toolchain']}'")
        meta["started_utc"] = prev.get("started_utc", meta["started_utc"])
        meta["blocks_started_utc"] = prev.get("blocks_started_utc", [])
        # Provenance notes added between runs must survive a resume.
        if prev.get("remeasured"):
            meta["remeasured"] = prev["remeasured"]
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

    meta.setdefault("blocks_started_utc", []).append(time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()))
    log(f"official harness  commit={sha[:12]} dirty={dirty} os={meta['os']} {meta['toolchain']}")
    transports = opt.transports.split(",")
    workloads = opt.workloads.split(",")
    payloads = [int(x) for x in opt.payloads.split(",")]
    concs = [int(x) for x in opt.concurrency.split(",")]

    models = opt.models.split(",")
    skipped = meta.setdefault("skipped", [])

    # Cell-major, transport-minor, so each cell's SHM and UDS runs are
    # adjacent in time; see the matching note in ringbench's Matrix.cs.
    for model in models:
        for workload in workloads:
            for payload in payloads:
                for conc in concs:
                    for transport in transports:
                        key = f"{transport}/{workload}/{payload}B/c{conc}/{model}"
                        if key in done:
                            continue
                        not_run = None
                        if conc >= opt.high_concurrency and payload > opt.high_concurrency_max_payload:
                            not_run = (f"not in matrix: at concurrency >= {opt.high_concurrency} only payloads up to "
                                       f"{opt.high_concurrency_max_payload} B run (total run time; scaling shows in "
                                       "small messages)")
                        elif model == "multiplexed" and workload == "streaming" and conc > MAX_STREAMS:
                            not_run = (f"not runnable: one connection carries at most {MAX_STREAMS} concurrent "
                                       f"streams on both transports, so {conc} long-lived streaming calls cannot all "
                                       "be open on it (the rest would wait for slots that never free)")
                        if not_run:
                            if not any(x.startswith(key + ":") for x in skipped):
                                skipped.append(f"{key}: {not_run}")
                            continue

                        single_stream = model == "clients"
                        calls_per_connection = 1 if model == "clients" else conc
                        if single_stream and calls_per_connection > 1:
                            # Single-stream mode is MaxStreams 1: refuse to multiplex on it.
                            sys.exit(f"{key}: single-stream mode with {calls_per_connection} calls on one "
                                     "connection is not a valid configuration")
                        cell = {"arm": opt.arm, "model": model, "conc": conc, "single_stream": single_stream,
                                "ring": (opt.clients_ring_bytes if model == "clients" and conc >= opt.high_concurrency
                                         else DEFAULT_RING)}
                        endpoint = f"official_{transport}_{uuid.uuid4().hex[:12]}"
                        samples = []
                        server = None
                        server_log = ""
                        try:
                            server, server_log = start_server(opt.dotnet, transport, endpoint, cell)
                            for rep in range(opt.reps):
                                try:
                                    x = run_client(opt.dotnet, transport, endpoint, SCENARIOS[workload],
                                                   payload, cell, opt.warmup, opt.duration)
                                    samples.append(x)
                                    cpu = x["system_cpu_percent"]
                                    log(f"  {key} rep{rep + 1}: p50={x['p50']:.1f}us p99={x['p99']:.1f}us "
                                        f"rps={x['rps']:.0f} cpu={'n/a' if cpu is None else f'{cpu:.1f}%'}")
                                except Exception as e:
                                    why = ("timed out" if isinstance(e, subprocess.TimeoutExpired)
                                           else str(e))[:300]
                                    log(f"  {key} rep{rep + 1}: FAILED ({why})")
                                    skipped.append(f"{key} rep{rep + 1}: {why}")
                                    # A timeout may leave the server wedged: give
                                    # up on the cell. Any other failure is
                                    # recorded and the next repetition runs.
                                    if isinstance(e, subprocess.TimeoutExpired):
                                        break
                        except Exception as e:
                            log(f"  {key}: server FAILED ({str(e)[:200]})")
                            skipped.append(f"{key}: server: {str(e)[:300]}")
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
                            meta["runs"].append(build_run(workload, transport, payload, cell, opt, samples, server_log))
                        write(meta, opt.out)

    meta["complete"] = True
    write(meta, opt.out)
    log(f"wrote {len(meta['runs'])} cells to {opt.out} "
        f"({len(meta.get('skipped', []))} skipped entr(ies))")


if __name__ == "__main__":
    main()

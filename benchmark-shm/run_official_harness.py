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

Host quiescence and wake read-back (see g3_host.py for the rules, shared with
run_g3_matrix.sh and mirrored in ringbench/HostProbe.cs):

  * the driver samples machine CPU (steal excluded and reported as steal_pct),
    the client's and the server's process CPU (/proc/<pid>/stat; Windows:
    psutil if installed, else null) and thread counts (/proc/<pid>/status)
    every 0.25 s; other_busy_cores = machine busy cores - client and server
    process cores over the measurement window.
  * --block-info is the blocks[] item run_g3_matrix.sh wrote for this block
    (idle baseline and anchor); every repetition carries its block's values
    and flags.
  * SHM on Linux: eventfd descriptors of both processes and the segment's
    .fds.sock files are counted once in the middle of the window; an eventfd
    preset fails a repetition that observed anything else.
  * refused streams: the server prints ShmConnection.RefusedStreamsSent, the
    client ShmControlHandler.RefusedStreamRetries (read by reflection; null
    when the counter does not exist).

Usage (from benchmark-shm/), the same on Windows and Linux:
    python -I run_official_harness.py --arm equal --out results/official/<os>/equal/results.json
"""

import argparse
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
# Run with -I, which leaves the script's directory off sys.path; the shared
# host helpers live next to this script.
sys.path.insert(0, str(SCRIPT_DIR))
import g3_host as gh  # noqa: E402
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
            "description": p["description"], "os": p.get("os"),
            "wake_mechanism": dict(p.get("wake_mechanism") or {})}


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
    here = gh.current_os()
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
# Printed by the perf apps for this harness (perf/benchmarkapps/Shared/ShmCounters.cs).
RE_CLIENT_EVENTFD_BASE = re.compile(r"SHM eventfd fds before connect: (\d+)")
RE_CLIENT_REFUSED = re.compile(r"SHM refused stream retries: (\d+|n/a)")
RE_SERVER_REFUSED = re.compile(r"SHM refused streams sent: (\d+|n/a)")

# SHM/H2-1 profile values the equal arm raises UDS to (see ringbench Http2Parity.cs).
EQUAL_STREAM_WINDOW = 32 * 1024 * 1024
MAX_FRAME_24 = (1 << 24) - 1
MAX_STREAMS = 100
SOCKETS_CONNECTION_WINDOW = 64 * 1024 * 1024   # SocketsHttpHandler constant, no API
SOCKETS_MAX_FRAME = 16384                       # SocketsHttpHandler always sends 16 KiB
DEFAULT_RING = 64 * 1024 * 1024

# Every place the transport spins or yields instead of blocking (the same text
# as ringbench's spin.notes; src/Grpc.Net.SharedMemory/ENVIRONMENT_VARIABLES.md).
SPIN_NOTES = (
    "ring pre-wait spin: futex wait only, SHM_FUTEX_SPIN_ITERATIONS (unset/0 off; spin preset 'adaptive' = "
    "2000-10000 Thread.SpinWait(1) iterations, starting at 3000, never below 2000); eventfd and Windows named "
    "events never spin (Windows only with SHM_WIN_ALLOW_SPIN=1). Writer loop: SHM_WRITER_SPIN_ITERATIONS (0) "
    "plus one Thread.Yield per idle->block transition on single-stream connections. ManualResetEventSlim "
    "default SpinCount (35) on writer and flow-control waits. ReceiveStriper: off by default (SHM_RECEIVE_STRIPER=1 "
    "enables it); when on, each stripe thread blocks in Task.GetAwaiter().GetResult() on WaitToReadAsync().AsTask(), "
    "and .NET's blocking Task wait spins briefly (SpinWait) before it parks. Shutdown/connect-only spins and polls are listed in "
    "ENVIRONMENT_VARIABLES.md.")


HALF_DAY = 12 * 3600


def _tod_now():
    """Local seconds-of-day folded onto 12 h, the clock GrpcClient logs with."""
    t = time.time()
    lt = time.localtime(t)
    return (lt.tm_hour % 12) * 3600 + lt.tm_min * 60 + lt.tm_sec + (t % 1)


def _tod_offset(t, start):
    """Seconds from START to T on the 12 h circle, in [-6 h, 6 h)."""
    return ((t - start + HALF_DAY / 2) % HALF_DAY) - HALF_DAY / 2


class Sampler:
    """Samples, every 0.25 s during a client run: machine CPU (idle, total,
    steal), the client's and the server's process CPU seconds and thread
    counts. The measurement window is cut out afterwards using the client's
    own log timestamps. Once, in the middle of the window, it also counts both
    processes' eventfds and the segment's .fds.sock files (SHM wake read-back).
    """

    def __init__(self, client_pid, server_pid, duration, wake_scan_segment=None):
        self.client_pid, self.server_pid, self.duration = client_pid, server_pid, duration
        self.wake_scan_segment = wake_scan_segment
        self.samples = []          # dicts: tod, mono, cpu (idle,total,steal), ccpu, scpu, cthr, sthr
        self.warm_mono = None      # set by the client's output reader at "Finished warming up."
        self.wake_scan = None
        self._stop = threading.Event()
        self._thread = threading.Thread(target=self._run, daemon=True)

    def _run(self):
        while not self._stop.is_set():
            self.samples.append({
                "tod": _tod_now(), "mono": time.monotonic(), "cpu": gh.cpu_snapshot(),
                "ccpu": gh.proc_cpu_seconds(self.client_pid), "scpu": gh.proc_cpu_seconds(self.server_pid),
                "cthr": gh.proc_threads(self.client_pid), "sthr": gh.proc_threads(self.server_pid),
            })
            if (self.wake_scan_segment and self.wake_scan is None and self.warm_mono is not None
                    and time.monotonic() >= self.warm_mono + self.duration / 2):
                self.wake_scan = {"client": gh.count_eventfds(self.client_pid),
                                  "server": gh.count_eventfds(self.server_pid),
                                  "fds_socks": gh.count_fds_socks(self.wake_scan_segment)}
            self._stop.wait(0.25)

    def __enter__(self):
        self._thread.start()
        return self

    def __exit__(self, *exc):
        self._stop.set()
        self._thread.join(timeout=5)

    def window(self, start_tod, seconds):
        """Machine and process figures between the samples nearest start and
        start+seconds: dict with system_cpu_percent, steal_pct,
        process_cpu_cores, client_threads, server_threads (each may be None)."""
        out = {"system_cpu_percent": None, "steal_pct": None, "process_cpu_cores": None,
               "client_threads": None, "server_threads": None}
        if len(self.samples) < 2:
            return out

        def nearest(target):
            return min(self.samples, key=lambda x: abs(_tod_offset(x["tod"], target)))

        a, b = nearest(start_tod), nearest((start_tod + seconds) % HALF_DAY)
        w = gh.cpu_window(a["cpu"], b["cpu"])
        if w is not None:
            out["system_cpu_percent"] = w[0]
            out["steal_pct"] = w[1]
        dt = b["mono"] - a["mono"]
        if dt > 0 and None not in (a["ccpu"], b["ccpu"], a["scpu"], b["scpu"]):
            out["process_cpu_cores"] = ((b["ccpu"] - a["ccpu"]) + (b["scpu"] - a["scpu"])) / dt
        inside = [x for x in self.samples if 0 <= _tod_offset(x["tod"], start_tod) <= seconds]
        for key, name in (("cthr", "client_threads"), ("sthr", "server_threads")):
            xs = [x[key] for x in inside if x[key] is not None]
            out[name] = max(xs) if xs else None
        return out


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
    # Stricter WSL detection than a substring of /proc/version (g3_host.is_wsl).
    return gh.os_label()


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


class ServerOutput:
    """Drains the server's output after readiness so a full pipe can never
    block it, keeping the latest SHM refused-streams count it printed."""

    def __init__(self, proc):
        self.proc = proc
        self.refused_sent = None     # latest value, None if never printed or n/a
        self.counter_seen = False
        threading.Thread(target=self._drain, daemon=True).start()

    def _drain(self):
        try:
            for line in self.proc.stdout:
                m = RE_SERVER_REFUSED.search(line)
                if m:
                    self.counter_seen = True
                    self.refused_sent = None if m.group(1) == "n/a" else int(m.group(1))
        except (OSError, ValueError):
            pass


def start_server(dotnet, transport, endpoint, cell, ready_timeout=120):
    """Returns (process, server log lines up to readiness, ServerOutput)."""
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
                            encoding="utf-8", errors="replace", cwd=SERVER_DLL.parent)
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
    drain = ServerOutput(proc)
    for line in seen:
        m = RE_SERVER_REFUSED.search(line)
        if m and not drain.counter_seen:
            drain.refused_sent = None if m.group(1) == "n/a" else int(m.group(1))
    return proc, "".join(seen), drain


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


def run_client(dotnet, transport, endpoint, scenario, payload, cell, warmup, duration, server, wake_ctx):
    """One repetition: a fresh client process against SERVER ((process,
    ServerOutput)). WAKE_CTX: {"configured": the preset's wake on this OS or
    None for UDS, "server_eventfd_base": the server's eventfds before any
    connection}."""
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
    server_proc, server_out = server
    shm = transport == "shm"
    linux_wake = shm and wake_ctx.get("configured") in ("eventfd", "futex")
    refused_before = server_out.refused_sent if shm else None
    started_utc = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())
    proc = subprocess.Popen(args, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL,
                            text=True, bufsize=1, encoding="utf-8", errors="replace",
                            cwd=CLIENT_DLL.parent, env=client_env(cell["arm"]))
    lines = []
    warm_utc = []
    with Sampler(proc.pid, server_proc.pid, duration, endpoint if linux_wake else None) as sampler:
        def read():
            for line in proc.stdout:
                lines.append(line)
                if sampler.warm_mono is None and "Finished warming up." in line:
                    sampler.warm_mono = time.monotonic()
                    warm_utc.append(time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()))
        reader = threading.Thread(target=read, daemon=True)
        reader.start()
        try:
            returncode = proc.wait(timeout=budget)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait(timeout=10)
            raise
        finally:
            reader.join(timeout=10)
    out = "".join(lines)
    warmed = RE_WARMED.findall(out)
    win = (sampler.window(_clock(*warmed[0]), duration) if warmed else
           {"system_cpu_percent": None, "steal_pct": None, "process_cpu_cores": None,
            "client_threads": None, "server_threads": None})

    errors = in_window_errors(out, warmup, duration)
    if errors:
        raise RuntimeError(f"{len(errors)} failed call(s) inside the measurement window; "
                           f"first: {errors[0].strip()[:200]}")

    rps = RE_RPS.findall(out)
    mean = RE_MEAN.findall(out)
    pct = {int(p): float(v) for p, v in RE_PCT.findall(out)}
    if returncode != 0 or not rps or not mean or 50 not in pct:
        tail = out.strip().splitlines()[-6:]
        raise RuntimeError(f"client exit {returncode}: " + " | ".join(tail))

    # Refused streams: the client's own count (fresh process per repetition)
    # and the server's count over this repetition. The server prints changes
    # every 250 ms; give it time to print the last one.
    received = sent = None
    if shm:
        m = RE_CLIENT_REFUSED.search(out)
        received = int(m.group(1)) if m and m.group(1) != "n/a" else None
        time.sleep(0.6)
        after = server_out.refused_sent
        sent = after - refused_before if after is not None and refused_before is not None else None

    wake = None
    if shm:
        configured = wake_ctx.get("configured")
        if configured == "windows-named-event" or not linux_wake:
            wake = {"configured": configured, "observed": configured}
        else:
            scan = sampler.wake_scan or {}
            m = RE_CLIENT_EVENTFD_BASE.search(out)
            client_base = int(m.group(1)) if m else 0
            server_base = wake_ctx.get("server_eventfd_base")
            cd = scan["client"] - client_base if scan.get("client") is not None else None
            sd = (scan["server"] - server_base
                  if scan.get("server") is not None and server_base is not None else None)
            conns = cell["conc"] if cell["model"] == "clients" else 1
            wake = {"configured": configured,
                    "observed": gh.observe_wake(configured, conns, cd, sd, scan.get("fds_socks")),
                    "client_eventfd_fds_delta": cd, "server_eventfd_fds_delta": sd,
                    "fds_sock_files": scan.get("fds_socks"), "connections": conns,
                    "method": "eventfd fds in /proc/<pid>/fd (client baseline before connect, server baseline "
                              "after start) and .fds.sock files in /dev/shm, counted mid-window"}

    sys_cpu = win["system_cpu_percent"]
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
        "steal_pct": win["steal_pct"],
        "process_cpu_cores": win["process_cpu_cores"],
        "client_threads": win["client_threads"],
        "server_threads": win["server_threads"],
        "wake": wake,
        "refused_streams_sent": sent,
        "refused_streams_received": received,
        "utc": warm_utc[0] if warm_utc else started_utc,
        "client_h2": h2.groups() if h2 else None,
    }


# ---------------------------------------------------------------------------
# Matrix
# ---------------------------------------------------------------------------

def shm_fair_max_frame():
    """SHM_FAIR_MAX_FRAME as the library reads it (a positive integer), else None."""
    try:
        v = int(os.environ.get("SHM_FAIR_MAX_FRAME", ""))
        return v if v > 0 else None
    except ValueError:
        return None


def http2_block(transport, cell, server_log, client_h2):
    """Effective HTTP/2 settings per direction, read back where possible."""
    if transport == "shm":
        # Largest DATA payload the writer emits: min(ring/3, 2^24-1, SHM_FAIR_MAX_FRAME),
        # as ringbench's Http2Parity.Describe (ShmConstants.FairMaxFramePayload).
        frame = min(cell["ring"] // 3, MAX_FRAME_24)
        fair = shm_fair_max_frame()
        if fair is not None:
            frame = min(frame, fair)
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


def rep_detail(x, block, err=None):
    """One repetitions_detail item (Go field names) from a run_client sample."""
    sys_cpu = x["system_cpu_percent"]
    busy = round(sys_cpu / 100 * gh.logical_cpus(), 3) if sys_cpu is not None else None
    own = x.get("process_cpu_cores")
    other, flags = gh.rep_quiescence(busy, own, block)
    d = {
        "p50_us": round(x["p50"], 3), "p99_us": round(x["p99"], 3), "rps": round(x["rps"], 1),
        "utc": x["utc"], "block": block["block"] if block else None,
        "system_cpu_percent": round(sys_cpu, 3) if sys_cpu is not None else None,
        "system_cpu_busy_cores": busy,
        "steal_pct": round(x["steal_pct"], 3) if x.get("steal_pct") is not None else None,
        "process_cpu_cores": round(own, 3) if own is not None else None,
        "baseline_busy_cores": block.get("baseline_busy_cores") if block else None,
        "other_busy_cores": other,
        "anchor_drift_pct": (block.get("anchor") or {}).get("drift_pct") if block else None,
        "flags": flags,
        "client_threads": x.get("client_threads"), "server_threads": x.get("server_threads"),
        "wake": x.get("wake"),
        "refused_streams_sent": x.get("refused_streams_sent"),
        "refused_streams_received": x.get("refused_streams_received"),
    }
    if err:
        d["err"] = err
    return d


def build_run(workload, transport, payload, cell, opt, samples, server_log, details, wake_configured):
    """SAMPLES are the repetitions kept (medians); DETAILS every measured
    repetition including any rejected by the wake check (with err)."""
    rps = median([x["rps"] for x in samples])
    h2 = http2_block(transport, cell, server_log, next((x["client_h2"] for x in samples if x["client_h2"]), None))
    cpu = [x["system_cpu_percent"] for x in samples if x["system_cpu_percent"] is not None]
    sys_cpu = round(median(cpu), 3) if cpu else None
    shm = transport == "shm"
    kept = [d for d in details if not d.get("err")]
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
        # Round 4: host quiescence, wake read-back, refused streams (Go names).
        **gh.run_host_fields(kept),
        "wake": gh.run_wake(wake_configured if shm else None, kept) if shm else None,
        "repetitions_detail": details,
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
    ap.add_argument("--host-note", default="",
                    help="free text about the host recorded as host_note (e.g. the VM size)")
    ap.add_argument("--block-info", type=Path,
                    help="the blocks[] item run_g3_matrix.sh wrote for this block (baseline and anchor)")
    opt = ap.parse_args()

    # Both arms run SHM under one named preset (default: library defaults).
    shm_profile = load_shm_profile(opt.shm_profile)
    violation = shm_profile_violation(shm_profile)
    if violation:
        sys.exit("refusing to run: " + violation)

    for dll in (SERVER_DLL, CLIENT_DLL):
        if not dll.exists():
            sys.exit(f"missing {dll} - build it first (Release)")

    # The processes run with cwd = the app directories, so a relative dotnet
    # path would resolve against those and fail every cell: make it absolute.
    if os.sep in opt.dotnet or "/" in opt.dotnet:
        opt.dotnet = str(Path(opt.dotnet).resolve())
    else:
        opt.dotnet = shutil.which(opt.dotnet) or opt.dotnet
    toolchain = dotnet_version(opt.dotnet)
    if toolchain == "unknown":
        sys.exit(f"refusing to run: cannot run '{opt.dotnet}' (toolchain unknown)")

    block = gh.load_block(opt.block_info)
    if opt.block_info and block is None:
        log(f"WARNING: --block-info {opt.block_info} unreadable; repetitions carry no block")
    wake_configured = gh.configured_wake(shm_profile["wake_mechanism"], gh.current_os())

    sha = opt.commit or git("rev-parse", "HEAD")
    dirty = bool(git("status", "--porcelain", "--untracked-files=no")) and not opt.commit
    meta = {
        "schema": SCHEMA, "lang": "dotnet",
        "harness": "perf/benchmarkapps (upstream GrpcClient + GrpcAspNetCoreServer)",
        "commit": sha, "dirty": dirty,
        "toolchain": toolchain,
        "os": os_label(), "arch": "amd64" if platform.machine().lower() in ("amd64", "x86_64") else platform.machine().lower(),
        "cpu": cpu_name(), "cores": os.cpu_count(), "threads": os.cpu_count(),
        "host_kind": gh.host_kind(),
        "host_note": opt.host_note,
        "arm": opt.arm,
        "process_model": "separate",
        "started_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "throughput_unit": gh.THROUGHPUT_UNIT,
        "quiescence": dict(gh.QUIESCENCE),
        "baseline_quiet_rule": gh.BASELINE_QUIET_RULE,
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
                | {"wake_mechanism": wake_configured,
                   "note": "exactly the SHM_* variables of shm_profile (enforced); see ringbench results for detail",
                   "notes": SPIN_NOTES},
        "system_cpu_method": (gh.SYSTEM_CPU_METHOD_WINDOWS if sys.platform.startswith("win")
                              else gh.SYSTEM_CPU_METHOD_LINUX),
        "process_cpu_method": ("client and server process CPU (utime+stime from /proc/<pid>/stat; Windows: psutil "
                               "if installed, else null) sampled every 0.25 s by this driver over the measurement "
                               "window; other_busy_cores = system_cpu_busy_cores - process_cpu_cores"),
        "blocks": [],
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
        meta["blocks"] = prev.get("blocks", [])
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
    if block and not any(b.get("block") == block.get("block") for b in meta["blocks"]):
        meta["blocks"].append(block)
    log(f"official harness  commit={sha[:12]} dirty={dirty} os={meta['os']} host={meta['host_kind']} "
        f"{meta['toolchain']}")
    runs_added = 0
    server_failures = 0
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
                        details = []
                        server = None
                        server_log = ""
                        try:
                            server, server_log, server_out = start_server(opt.dotnet, transport, endpoint, cell)
                            wake_ctx = {"configured": wake_configured if transport == "shm" else None,
                                        "server_eventfd_base": (gh.count_eventfds(server.pid)
                                                                if transport == "shm" else None)}
                            for rep in range(opt.reps):
                                try:
                                    x = run_client(opt.dotnet, transport, endpoint, SCENARIOS[workload],
                                                   payload, cell, opt.warmup, opt.duration,
                                                   (server, server_out), wake_ctx)
                                    err = gh.wake_failure(x["wake"])
                                    d = rep_detail(x, block, err)
                                    details.append(d)
                                    cpu = x["system_cpu_percent"]
                                    log(f"  {key} rep{rep + 1}: p50={x['p50']:.1f}us p99={x['p99']:.1f}us "
                                        f"rps={x['rps']:.0f} cpu={'n/a' if cpu is None else f'{cpu:.1f}%'}"
                                        f"{' steal=%.1f%%' % x['steal_pct'] if x.get('steal_pct') is not None else ''}"
                                        f" other={d['other_busy_cores']}"
                                        f"{' wake=' + x['wake']['observed'] if x.get('wake') else ''}"
                                        f"{' flags=' + ','.join(d['flags']) if d['flags'] else ''}")
                                    if err:
                                        # The connections are the cell's: a
                                        # fallback will not heal on the next rep.
                                        log(f"  {key} rep{rep + 1}: FAILED ({err})")
                                        skipped.append(f"{key} rep{rep + 1}: {err}")
                                        break
                                    samples.append(x)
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
                            server_failures += 1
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
                            meta["runs"].append(build_run(workload, transport, payload, cell, opt, samples,
                                                          server_log, details, wake_configured))
                            runs_added += 1
                        write(meta, opt.out)

    meta["complete"] = True
    write(meta, opt.out)
    log(f"wrote {len(meta['runs'])} cells to {opt.out} "
        f"({len(meta.get('skipped', []))} skipped entr(ies))")
    if runs_added == 0 and server_failures:
        # Every attempted cell lost its server (e.g. a dotnet that cannot be
        # started): fail loudly instead of a silent, empty block.
        log(f"ERROR: this block produced 0 runs; {server_failures} server start(s) failed")
        sys.exit(3)


if __name__ == "__main__":
    main()

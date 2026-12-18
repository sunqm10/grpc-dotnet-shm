#!/usr/bin/env python3
"""Host quiescence, host kind and wake read-back for the gRFC G3 .NET suites.

Shared by run_g3_matrix.sh (subcommands below) and run_official_harness.py
(imported). ringbench implements the same rules in ringbench/HostProbe.cs;
keep the two in step. Field names follow the Go harness (grfcbench).

Rules (identical in both .NET suites and in Go):

* Machine CPU, Linux: /proc/stat aggregate "cpu" line, total = user + nice +
  system + idle + iowait + irq + softirq + steal (fields 1-8). busy % =
  100 * (total - idle - iowait - steal) / total; steal_pct = 100 * steal /
  total. Steal (hypervisor time given to other guests) is NOT counted as busy.
  Windows: GetSystemTimes, no steal counter (steal_pct null).
* Per-block idle baseline: before every block (one run_block of
  run_g3_matrix.sh), with none of our benchmark processes running, sample
  machine CPU for 3 s. The host counts as quiet when baseline busy cores
  <= 0.5 AND steal <= 1 % AND no benchmark process (ringbench, GrpcClient,
  GrpcAspNetCoreServer, Go grfcbench/benchmain) is running. While it is not
  quiet the driver waits (re-sampling, 10 s apart) up to 600 s, then measures
  anyway and flags the block "baseline_wait_timeout".
* other_busy_cores per repetition = system_cpu_busy_cores - the benchmark's
  own cores (client + server process CPU over the window); flag "other_load"
  above 0.5 core.
* Anchor: ringbench, equal arm, UDS unary 1 B c1 multiplexed, run at the start
  of each preset (the reference: the preset's first successful anchor) and at
  the start of every block. drift_pct = 100 * (p50 / reference - 1); flag
  "anchor_drift" when |drift| > 10 %.
* Wake read-back (Linux, SHM): count anon_inode:[eventfd] entries in
  /proc/<pid>/fd of the client and the server process against a baseline
  taken before the cell's connections were opened, and *.fds.sock files of the
  run's segment base name in /dev/shm. observed = "eventfd" when each process
  gained >= 2 eventfds per connection and there is >= 1 .fds.sock per
  connection, else "futex". Windows: "windows-named-event". UDS: null.

Subcommands (all bounded; none waits more than --max-wait-s plus one sample):

    g3_host.py baseline --out FILE [--window-s 3] [--max-wait-s 600]
    g3_host.py block --n N --baseline FILE --anchor RESULTS.json --reference RESULTS.json --out FILE
    g3_host.py todo RESULTS.json --model M --workload W --payload P --concurrency 1,10
    g3_host.py host-kind
"""

import argparse
import ctypes
import glob
import json
import os
import shutil
import statistics
import subprocess
import sys
import time
from pathlib import Path

# The quiescence block written into every results file (Go field names).
QUIESCENCE = {
    "other_busy_cores_threshold": 0.5,
    "anchor_drift_threshold_pct": 10,
    "anchor_cell": "uds/unary/1B/c1/multiplexed",
    "anchor_arm": "equal",
    "baseline_window_s": 3,
    "max_wait_s": 600,
}
# When the per-block baseline counts as quiet (documented in the file as
# baseline_quiet_rule; not part of Go's quiescence block).
QUIET_MAX_BUSY_CORES = 0.5
QUIET_MAX_STEAL_PCT = 1.0
QUIET_RETRY_S = 10
BASELINE_QUIET_RULE = (f"quiet when baseline busy cores <= {QUIET_MAX_BUSY_CORES}, steal <= {QUIET_MAX_STEAL_PCT} % "
                       "and no benchmark process (RingBench, GrpcClient, GrpcAspNetCoreServer, grfcbench, benchmain) "
                       f"is running; re-sampled every {QUIET_RETRY_S} s for up to max_wait_s, then measured anyway "
                       "and flagged baseline_wait_timeout")

SYSTEM_CPU_METHOD_LINUX = (
    "/proc/stat aggregate over all logical CPUs in the measurement window: total = user+nice+system+idle+"
    "iowait+irq+softirq+steal; system_cpu_percent = 100*(total-idle-iowait-steal)/total, i.e. hypervisor steal "
    "is EXCLUDED (reported separately as steal_pct = 100*steal/total); system_cpu_busy_cores = "
    "system_cpu_percent/100 * logical CPUs")
SYSTEM_CPU_METHOD_WINDOWS = (
    "GetSystemTimes, busy percent of all logical CPUs over the measurement window (no steal counter: "
    "steal_pct is null); system_cpu_busy_cores = system_cpu_percent/100 * logical CPUs")

THROUGHPUT_UNIT = "MiB/s (2^20 B), one direction"

BENCH_DLLS = ("ringbench.dll", "grpcclient.dll", "grpcaspnetcoreserver.dll")
BENCH_EXES = ("grfcbench", "benchmain", "grfcbench.exe", "benchmain.exe")


def current_os():
    """The OS used for preset gating: windows, linux or other (never a label)."""
    if sys.platform.startswith("win"):
        return "windows"
    if sys.platform.startswith("linux"):
        return "linux"
    return "other"


def is_wsl():
    """WSL, strictly: the WSLInterop binfmt entry or a microsoft-standard-WSL kernel."""
    if not sys.platform.startswith("linux"):
        return False
    if os.path.exists("/proc/sys/fs/binfmt_misc/WSLInterop") or os.path.exists("/run/WSL"):
        return True
    try:
        return "microsoft-standard-wsl" in Path("/proc/version").read_text(errors="ignore").lower()
    except OSError:
        return False


def os_label():
    if sys.platform.startswith("win"):
        return "windows"
    if sys.platform.startswith("linux"):
        return "linux-wsl2" if is_wsl() else "linux"
    return sys.platform


def host_kind():
    """Go's values: vm-hyperv (Linux on Hyper-V/Azure), vm, wsl2, physical:<model>, unknown."""
    if sys.platform.startswith("linux"):
        if is_wsl():
            return "wsl2"
        try:
            vendor = Path("/sys/class/dmi/id/sys_vendor").read_text(errors="ignore").strip()
        except OSError:
            vendor = ""
        if "Microsoft" in vendor:
            return "vm-hyperv"
        if any(v in vendor for v in ("VMware", "QEMU", "Xen", "Amazon", "Google")):
            return "vm"
        try:
            for line in Path("/proc/cpuinfo").read_text(errors="ignore").splitlines():
                if line.startswith("flags") and " hypervisor" in line:
                    return "vm"
        except OSError:
            pass
        return "unknown"
    if sys.platform.startswith("win"):
        try:
            model = subprocess.run(["powershell", "-NoProfile", "-Command",
                                    "(Get-CimInstance Win32_ComputerSystem).Model"],
                                   capture_output=True, text=True, timeout=30).stdout.strip()
        except Exception:
            model = ""
        if any(v in model for v in ("Virtual", "VMware", "KVM", "Xen")):
            return "vm"
        if model:
            return "physical:" + " ".join(model.split())
    return "unknown"


# ---------------------------------------------------------------------------
# Machine CPU
# ---------------------------------------------------------------------------

def parse_proc_stat_cpu(line):
    """(idle_incl_iowait, total, steal) from the aggregate 'cpu ' line of /proc/stat."""
    v = [int(x) for x in line.split()[1:9]]
    v += [0] * (8 - len(v))
    return v[3] + v[4], sum(v), v[7]


def cpu_snapshot():
    """(idle, total, steal or None) now, or None if unavailable."""
    try:
        if sys.platform.startswith("win"):
            idle, kernel, user = (ctypes.c_ulonglong() for _ in range(3))
            if not ctypes.windll.kernel32.GetSystemTimes(ctypes.byref(idle), ctypes.byref(kernel), ctypes.byref(user)):
                return None
            return idle.value, kernel.value + user.value, None
        with open("/proc/stat") as f:
            for line in f:
                if line.startswith("cpu "):
                    return parse_proc_stat_cpu(line)
    except Exception:
        return None
    return None


def cpu_window(a, b):
    """(busy %, steal % or None) between two snapshots; busy excludes steal. None if unusable."""
    if not a or not b:
        return None
    dt = b[1] - a[1]
    if dt <= 0:
        return None
    steal = None if a[2] is None or b[2] is None else max(0, b[2] - a[2])
    idle = b[0] - a[0]
    busy = 100.0 * (dt - idle - (steal or 0)) / dt
    return max(0.0, min(100.0, busy)), (None if steal is None else 100.0 * steal / dt)


def logical_cpus():
    return os.cpu_count() or 1


# ---------------------------------------------------------------------------
# Per-process probes (Linux /proc; Windows psutil when installed, else null)
# ---------------------------------------------------------------------------

try:
    _CLK_TCK = os.sysconf("SC_CLK_TCK")
except (AttributeError, ValueError, OSError):
    _CLK_TCK = 100


def proc_cpu_seconds(pid):
    """User + system CPU seconds of PID so far, or None."""
    if pid is None:
        return None
    if sys.platform.startswith("linux"):
        try:
            s = Path(f"/proc/{pid}/stat").read_text()
            f = s[s.rindex(")") + 2:].split()
            return (int(f[11]) + int(f[12])) / _CLK_TCK   # utime, stime (fields 14, 15)
        except (OSError, ValueError, IndexError):
            return None
    try:
        import psutil  # optional
        t = psutil.Process(pid).cpu_times()
        return t.user + t.system
    except Exception:
        return None


def proc_threads(pid):
    """Thread count of PID (Linux /proc/<pid>/status Threads), else None."""
    if pid is None or not sys.platform.startswith("linux"):
        return None
    try:
        for line in Path(f"/proc/{pid}/status").read_text().splitlines():
            if line.startswith("Threads:"):
                return int(line.split()[1])
    except (OSError, ValueError, IndexError):
        pass
    return None


def count_eventfds(pid):
    """anon_inode:[eventfd] entries in /proc/<pid>/fd (Linux), else None."""
    if pid is None or not sys.platform.startswith("linux"):
        return None
    n = 0
    try:
        for fd in os.listdir(f"/proc/{pid}/fd"):
            try:
                if os.readlink(f"/proc/{pid}/fd/{fd}") == "anon_inode:[eventfd]":
                    n += 1
            except OSError:
                pass
    except OSError:
        return None
    return n


def segment_dir():
    return "/dev/shm" if os.path.isdir("/dev/shm") else None


def count_fds_socks(segment_base):
    """*.fds.sock files of the run's segment base name in /dev/shm (Linux), else None."""
    d = segment_dir()
    if not sys.platform.startswith("linux") or d is None:
        return None
    return len(glob.glob(os.path.join(glob.escape(d), f"grpc_shm_{glob.escape(segment_base)}*.fds.sock")))


def configured_wake(profile_wake, os_name):
    """The preset's wake mechanism on OS_NAME (shm_profiles.json wake_mechanism), or None."""
    return (profile_wake or {}).get(os_name)


def observe_wake(configured, connections, client_delta, server_delta, fds_socks):
    """Observed SHM wake mechanism from the read-back counts (pure)."""
    if configured == "windows-named-event":
        return "windows-named-event"
    if client_delta is None or server_delta is None or fds_socks is None:
        return "unknown"
    need = 2 * max(1, connections)
    if client_delta >= need and server_delta >= need and fds_socks >= max(1, connections):
        return "eventfd"
    return "futex"


def wake_failure(wake):
    """Why a repetition with WAKE fails, or None: an eventfd preset that did not observe eventfd."""
    if wake and wake.get("configured") == "eventfd" and wake.get("observed") != "eventfd":
        return (f"wake: configured eventfd, observed {wake.get('observed')} "
                f"(client +{wake.get('client_eventfd_fds_delta')}, server +{wake.get('server_eventfd_fds_delta')} "
                f"eventfds, {wake.get('fds_sock_files')} .fds.sock, {wake.get('connections')} connection(s))")
    return None


# ---------------------------------------------------------------------------
# Quiescence: per-repetition values and flags (pure)
# ---------------------------------------------------------------------------

def rep_quiescence(system_busy_cores, own_cores, block):
    """(other_busy_cores, flags) for one repetition. BLOCK is a blocks[] item or None."""
    other = None
    if system_busy_cores is not None and own_cores is not None:
        other = round(system_busy_cores - own_cores, 3)
    flags = []
    if other is not None and other > QUIESCENCE["other_busy_cores_threshold"]:
        flags.append("other_load")
    if block:
        if (block.get("anchor") or {}).get("flagged"):
            flags.append("anchor_drift")
        if block.get("baseline_wait_timeout"):
            flags.append("baseline_wait_timeout")
    return other, flags


def run_host_fields(reps):
    """Run-level quiescence fields from the repetitions kept in the run (pure)."""
    def med(key):
        xs = [r[key] for r in reps if r.get(key) is not None]
        return round(statistics.median(xs), 3) if xs else None

    def mx(key):
        xs = [r[key] for r in reps if r.get(key) is not None]
        return max(xs) if xs else None

    flags = sorted({f for r in reps for f in r.get("flags", [])})
    return {
        "steal_pct": med("steal_pct"),
        "baseline_busy_cores": med("baseline_busy_cores"),
        "other_busy_cores": med("other_busy_cores"),
        "host_flags": flags,
        "host_flagged_reps": sum(1 for r in reps if r.get("flags")),
        "client_threads": med("client_threads"),
        "server_threads": med("server_threads"),
        "refused_streams_sent": mx("refused_streams_sent"),
        "refused_streams_received": mx("refused_streams_received"),
    }


def run_wake(configured, reps):
    """runs[].wake from the repetitions kept in the run, or None for UDS."""
    if configured is None and not any(r.get("wake") for r in reps):
        return None
    seen = [r["wake"]["observed"] for r in reps if r.get("wake")]
    observed = seen[0] if seen and all(x == seen[0] for x in seen) else ("mixed" if seen else None)
    return {"configured": configured, "observed": observed}


def load_block(path):
    """The blocks[] item run_g3_matrix.sh wrote for this block, or None."""
    if not path:
        return None
    try:
        return json.loads(Path(path).read_text())
    except (OSError, ValueError):
        return None


# ---------------------------------------------------------------------------
# Baseline, anchor and block bookkeeping (run_g3_matrix.sh)
# ---------------------------------------------------------------------------

def benchmark_processes():
    """Names of benchmark processes running now (Linux /proc scan; Windows psutil if installed)."""
    found = []
    me = os.getpid()
    if sys.platform.startswith("linux"):
        for pid in os.listdir("/proc"):
            if not pid.isdigit() or int(pid) == me:
                continue
            try:
                argv = Path(f"/proc/{pid}/cmdline").read_bytes().split(b"\0")
            except OSError:
                continue
            found += _bench_names([a.decode(errors="ignore") for a in argv if a])
        return sorted(set(found))
    try:
        import psutil  # optional
        for p in psutil.process_iter(["pid", "cmdline"]):
            if p.info["pid"] != me and p.info["cmdline"]:
                found += _bench_names(p.info["cmdline"])
    except Exception:
        pass
    return sorted(set(found))


def _bench_names(argv):
    names = []
    for i, a in enumerate(argv):
        base = os.path.basename(a.replace("\\", "/")).lower()
        if base in BENCH_DLLS or (i == 0 and base in BENCH_EXES):
            names.append(os.path.basename(a.replace("\\", "/")))
    return names


def is_quiet(busy_cores, steal_pct, procs):
    """Pure: does one baseline sample count as quiet."""
    if procs:
        return False
    if busy_cores is not None and busy_cores > QUIET_MAX_BUSY_CORES:
        return False
    if steal_pct is not None and steal_pct > QUIET_MAX_STEAL_PCT:
        return False
    return True


def take_baseline(window_s, max_wait_s):
    """Wait (bounded) for a quiet host, then return the baseline record."""
    start = time.monotonic()
    while True:
        utc = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())
        procs = benchmark_processes()
        a = cpu_snapshot()
        time.sleep(window_s)
        b = cpu_snapshot()
        w = cpu_window(a, b)
        busy_cores = None if w is None else round(w[0] / 100.0 * logical_cpus(), 3)
        steal = None if w is None or w[1] is None else round(w[1], 3)
        waited = time.monotonic() - start - window_s
        quiet = is_quiet(busy_cores, steal, procs)
        timeout = not quiet and waited + QUIET_RETRY_S > max_wait_s
        if quiet or timeout:
            rec = {"utc": utc, "baseline_busy_cores": busy_cores, "baseline_steal_pct": steal,
                   "baseline_window_s": window_s, "baseline_waited_s": round(max(0.0, waited), 1),
                   "baseline_wait_timeout": bool(timeout)}
            if procs:
                rec["benchmark_processes_seen"] = procs
            return rec
        print(f"  host not quiet (busy {busy_cores} cores, steal {steal} %, processes {procs or '-'}); "
              f"waited {waited:.0f}/{max_wait_s} s", flush=True)
        time.sleep(QUIET_RETRY_S)


def anchor_p50(path):
    """p50 µs of the anchor cell in a ringbench results file, or None."""
    try:
        doc = json.loads(Path(path).read_text())
        for r in doc.get("runs", []):
            if (r.get("transport"), r.get("workload"), r.get("payload_bytes"), r.get("concurrency")) == ("uds", "unary", 1, 1):
                return r["latency_us"]["p50"]
    except (OSError, ValueError, KeyError, TypeError):
        pass
    return None


def anchor_block(p50, reference_p50):
    """blocks[].anchor (pure)."""
    if p50 is None:
        return {"p50_us": None, "reference_p50_us": reference_p50, "drift_pct": None, "flagged": None,
                "error": "anchor cell produced no result"}
    if not reference_p50:
        return {"p50_us": p50, "reference_p50_us": None, "drift_pct": None, "flagged": None,
                "error": "no reference anchor"}
    drift = round(100.0 * (p50 / reference_p50 - 1.0), 3)
    return {"p50_us": p50, "reference_p50_us": reference_p50, "drift_pct": drift,
            "flagged": abs(drift) > QUIESCENCE["anchor_drift_threshold_pct"]}


def cells_to_do(results_path, transports, model, workload, payload, concs,
                high_conc=100, high_max_payload=65536, max_streams=100):
    """Cells of one block not yet in RESULTS_PATH's runs (the runners' not-run rules applied)."""
    done = set()
    try:
        for r in json.loads(Path(results_path).read_text()).get("runs", []):
            done.add((r["transport"], r["workload"], r["payload_bytes"], r["concurrency"],
                      r.get("concurrency_model", "multiplexed")))
    except (OSError, ValueError, KeyError):
        pass
    todo = []
    for c in concs:
        if c >= high_conc and payload > high_max_payload:
            continue
        if model == "multiplexed" and workload == "streaming" and c > max_streams:
            continue
        for t in transports:
            if (t, workload, payload, c, model) not in done:
                todo.append(f"{t}/{workload}/{payload}B/c{c}/{model}")
    return todo


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)
    b = sub.add_parser("baseline")
    b.add_argument("--out", required=True, type=Path)
    b.add_argument("--window-s", type=int, default=QUIESCENCE["baseline_window_s"])
    b.add_argument("--max-wait-s", type=int, default=QUIESCENCE["max_wait_s"])
    k = sub.add_parser("block")
    k.add_argument("--n", type=int, required=True)
    k.add_argument("--baseline", type=Path, required=True)
    k.add_argument("--anchor", type=Path, required=True)
    k.add_argument("--reference", type=Path, required=True)
    k.add_argument("--out", type=Path, required=True)
    t = sub.add_parser("todo")
    t.add_argument("results")
    t.add_argument("--transports", default="shm,uds")
    t.add_argument("--model", required=True)
    t.add_argument("--workload", required=True)
    t.add_argument("--payload", type=int, required=True)
    t.add_argument("--concurrency", required=True)
    sub.add_parser("host-kind")
    a = ap.parse_args()

    if a.cmd == "baseline":
        rec = take_baseline(a.window_s, a.max_wait_s)
        a.out.parent.mkdir(parents=True, exist_ok=True)
        a.out.write_text(json.dumps(rec, indent=2))
        print(f"  baseline {rec['baseline_busy_cores']} busy cores, steal {rec['baseline_steal_pct']} %, "
              f"waited {rec['baseline_waited_s']} s{' (TIMEOUT: measuring anyway)' if rec['baseline_wait_timeout'] else ''}")
    elif a.cmd == "block":
        try:
            base = json.loads(a.baseline.read_text())
        except (OSError, ValueError):
            base = {"utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()), "baseline_busy_cores": None,
                    "baseline_steal_pct": None, "baseline_window_s": QUIESCENCE["baseline_window_s"],
                    "baseline_waited_s": None, "baseline_wait_timeout": False}
        p50 = anchor_p50(a.anchor)
        ref = anchor_p50(a.reference)
        if ref is None and p50 is not None:
            # The preset's first successful anchor is the reference.
            shutil.copyfile(a.anchor, a.reference)
            ref = p50
        item = {"block": a.n, **base, "anchor": anchor_block(p50, ref)}
        a.out.parent.mkdir(parents=True, exist_ok=True)
        a.out.write_text(json.dumps(item, indent=2))
        an = item["anchor"]
        print(f"  block {a.n}: anchor p50 {an['p50_us']} us, reference {an['reference_p50_us']} us, "
              f"drift {an['drift_pct']} %{' FLAGGED' if an['flagged'] else ''}")
    elif a.cmd == "todo":
        todo = cells_to_do(a.results, a.transports.split(","), a.model, a.workload, a.payload,
                           [int(x) for x in a.concurrency.split(",")])
        sys.exit(0 if todo else 1)
    elif a.cmd == "host-kind":
        print(host_kind())


if __name__ == "__main__":
    main()

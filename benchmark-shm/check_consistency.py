#!/usr/bin/env python3
"""Flag benchmark cells that were measured while the machine was disturbed.

Long runs on a shared development machine can pass through periods where
everything is slower - a background job, a power-plan change. Repetitions
inside such a period agree with each other, so the runner cannot see it.
What exposes it is a cell that must come out the same in two arms but does not.

ringbench's tuned and fair arms configure UDS identically except for the HTTP/2
window. For 1 B and 1 KiB messages at concurrency 1 and 8 the window cannot
bind, so the two arms' UDS latency must agree. A disagreement beyond the
tolerance means one arm was measured while the machine was disturbed.

Concurrency 64 is excluded: 64 streams of 1 KiB already exceed the fair arm's
65535-byte connection window, so a fair-arm slowdown there is flow control
doing its job, not a disturbance.

Usage:
    python -I check_consistency.py TUNED.json FAIR.json [--tolerance 0.2]

Exit status is 1 if any cell is flagged.
"""

import argparse
import json
import sys


def index(path):
    with open(path, encoding="utf-8") as f:
        runs = json.load(f)["runs"]
    return {(r["workload"], r["transport"], r["payload_bytes"], r["concurrency"]): r
            for r in runs}


def main():
    ap = argparse.ArgumentParser(description=__doc__,
                                 formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("tuned")
    ap.add_argument("fair")
    ap.add_argument("--tolerance", type=float, default=0.2,
                    help="allowed relative difference (default 0.2 = 20%%)")
    args = ap.parse_args()

    tuned, fair = index(args.tuned), index(args.fair)
    flagged = 0
    print(f"{'cell':32}{'tuned us':>10}{'fair us':>10}{'ratio':>8}")
    for workload in ("unary", "streaming"):
        for conc in (1, 8):
            for payload in (1, 1024):
                key = (workload, "uds", payload, conc)
                if key not in tuned or key not in fair:
                    print(f"{workload}/uds/{payload}B/c{conc}: missing from one arm")
                    continue
                t = tuned[key]["latency_us"]["p50"]
                f = fair[key]["latency_us"]["p50"]
                ratio = t / f
                bad = abs(ratio - 1) > args.tolerance
                flagged += bad
                mark = "  <-- DISTURBED" if bad else ""
                print(f"{workload + '/uds/' + str(payload) + 'B/c' + str(conc):32}"
                      f"{t:>10.1f}{f:>10.1f}{ratio:>8.2f}{mark}")
    print(f"\n{flagged} cell(s) flagged")
    sys.exit(1 if flagged else 0)


if __name__ == "__main__":
    main()

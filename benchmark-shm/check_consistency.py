#!/usr/bin/env python3
"""Flag benchmark cells that were measured while the machine was disturbed.

Long runs on a shared development machine can pass through periods where
everything is slower - a background job, a power-plan change. Repetitions
inside such a period agree with each other, so the runner cannot see it.
What exposes it is a pair of cells that must come out the same but do not.

Pairs checked, for the default/equal arms of one suite (ringbench or the
official harness):

  1. SHM, every cell present in both arms. The arms configure SHM
     identically (its profile is fixed; only UDS changes), so SHM must agree
     everywhere.
  2. UDS 1 B and 1 KiB at concurrency 1 across the arms. The arms differ only
     in HTTP/2 windows, which cannot bind for one small message in flight.
  3. UDS concurrency 1, multiplexed vs clients, within each arm. Both are one
     connection with one call in flight on an identically configured UDS.

A ratio outside the tolerance means one side was measured while the machine
was disturbed; re-measure that stretch. Pass --legacy TUNED FAIR to run the
check used for the retired tuned/fair arms instead.

Files from round 4 on also record host quiescence per repetition (flags
other_load / anchor_drift / baseline_wait_timeout) and the observed SHM wake;
a short summary of those is printed after the pairs. It is informational and
does not change the exit status. Any preset (default, futex, spin, frame16k)
works, as long as both files use the same one.

Usage:
    python -I check_consistency.py DEFAULT.json EQUAL.json [--tolerance 0.2]

Exit status is 1 if any pair is flagged.
"""

import argparse
import json
import sys


def index(path):
    with open(path, encoding="utf-8") as f:
        runs = json.load(f)["runs"]
    return {(r["workload"], r["transport"], r["payload_bytes"], r["concurrency"],
             r.get("concurrency_model", "multiplexed")): r for r in runs}


def shm_profile(path):
    """The file's SHM preset name; files from before presets are "default"."""
    with open(path, encoding="utf-8") as f:
        return (json.load(f).get("shm_profile") or {}).get("name", "default")


def p50(run):
    return run["latency_us"]["p50"]


def host_summary(label, path):
    """Round-4 recording, informational (does not change the exit status):
    runs with host-flagged repetitions, SHM runs whose observed wake differs
    from the configured one, and the blocks' anchor drift. Files from before
    round 4 have none of these fields and print nothing."""
    with open(path, encoding="utf-8") as f:
        doc = json.load(f)
    runs = doc.get("runs", [])
    flagged = [r for r in runs if r.get("host_flagged_reps")]
    wake_off = [r for r in runs if (r.get("wake") or {}).get("configured")
                and r["wake"].get("observed") != r["wake"]["configured"]]
    drifts = [b["anchor"]["drift_pct"] for b in doc.get("blocks", [])
              if (b.get("anchor") or {}).get("drift_pct") is not None]
    if not (flagged or wake_off or drifts or "quiescence" in doc):
        return
    flags = sorted({x for r in flagged for x in r.get("host_flags", [])})
    print(f"  {label}: {len(flagged)} of {len(runs)} run(s) with host-flagged repetitions"
          f"{' (' + ', '.join(flags) + ')' if flags else ''}; {len(wake_off)} SHM run(s) with observed wake "
          f"!= configured; anchor drift over {len(drifts)} block(s): "
          f"{'%.1f..%.1f %%' % (min(drifts), max(drifts)) if drifts else 'n/a'}")


def compare(label_a, a, label_b, b, pairs, tolerance, title):
    print(f"\n{title}")
    print(f"{'cell':44}{label_a:>11}{label_b:>11}{'ratio':>8}")
    flagged = checked = 0
    for key in pairs:
        if key not in a or key not in b:
            continue
        x, y = p50(a[key]), p50(b[key])
        if not x or not y:
            continue
        ratio = x / y
        bad = abs(ratio - 1) > tolerance
        flagged += bad
        checked += 1
        name = f"{key[0]}/{key[1]}/{key[2]}B/c{key[3]}/{key[4]}"
        print(f"{name:44}{x:>11.1f}{y:>11.1f}{ratio:>8.2f}{'  <-- DISTURBED' if bad else ''}")
    print(f"  {checked} pair(s) checked, {flagged} flagged")
    return flagged


def legacy(args):
    tuned, fair = index(args.a), index(args.b)
    keys = [(w, "uds", p, c, "multiplexed") for w in ("unary", "streaming") for c in (1, 8) for p in (1, 1024)]
    return compare("tuned us", tuned, "fair us", fair, keys, args.tolerance,
                   "UDS small messages, tuned vs fair (retired arms)")


def main():
    ap = argparse.ArgumentParser(description=__doc__,
                                 formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("a", metavar="DEFAULT.json")
    ap.add_argument("b", metavar="EQUAL.json")
    ap.add_argument("--tolerance", type=float, default=0.2,
                    help="allowed relative difference (default 0.2 = 20%%)")
    ap.add_argument("--legacy", action="store_true", help="the two files are the retired tuned and fair arms")
    args = ap.parse_args()

    if args.legacy:
        flagged = legacy(args)
    else:
        pa, pb = shm_profile(args.a), shm_profile(args.b)
        if pa != pb:
            print(f"the two files use different SHM profiles ({pa} vs {pb}); they are not arms of one run")
            sys.exit(2)
        print(f"SHM profile: {pa}")
        d, e = index(args.a), index(args.b)
        shm = sorted(k for k in d if k[1] == "shm" and k in e)
        flagged = compare("default us", d, "equal us", e, shm, args.tolerance,
                          "1. SHM, default vs equal (identical SHM configuration)")
        uds_small = [(w, "uds", p, 1, m) for w in ("unary", "streaming") for p in (1, 1024)
                     for m in ("multiplexed", "clients")]
        flagged += compare("default us", d, "equal us", e, uds_small, args.tolerance,
                           "2. UDS 1 B / 1 KiB at concurrency 1, default vs equal")
        for name, arm in (("default", d), ("equal", e)):
            mux = {k[:4]: v for k, v in arm.items() if k[1] == "uds" and k[3] == 1 and k[4] == "multiplexed"}
            cli = {k[:4]: v for k, v in arm.items() if k[1] == "uds" and k[3] == 1 and k[4] == "clients"}
            keys = sorted(set(mux) & set(cli))
            a = {k + ("c1",): mux[k] for k in keys}
            b = {k + ("c1",): cli[k] for k in keys}
            flagged += compare("mux us", a, "clients us", b, [k + ("c1",) for k in keys], args.tolerance,
                               f"3. UDS concurrency 1, multiplexed vs clients ({name} arm)")
        print("\nHost quiescence and wake (informational)")
        host_summary("default", args.a)
        host_summary("equal", args.b)

    print(f"\n{flagged} pair(s) flagged")
    sys.exit(1 if flagged else 0)


if __name__ == "__main__":
    main()

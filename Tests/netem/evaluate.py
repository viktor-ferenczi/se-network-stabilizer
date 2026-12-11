#!/usr/bin/env python3
"""Compares the plain and stabilized RESULT lines of run-netem.sh."""

import sys


def load(path):
    runs = {}
    with open(path) as f:
        for line in f:
            if not line.startswith("RESULT "):
                continue
            _, name, mode, *pairs = line.split()
            values = dict(p.split("=", 1) for p in pairs)
            runs[(name, mode)] = {
                k: (v == "True" if v in ("True", "False") else float(v))
                for k, v in values.items()
            }
    return runs


CHECKS = {
    "perfect": lambda p, s: s["down_delivered"] == 1
    and s["up_delivered"] == 1
    and s["down_p99"] <= p["down_p99"] + 5,
    "jitter": lambda p, s: s["down_sd"] <= 0.35 * p["down_sd"]
    and s["up_sd"] <= 0.35 * p["up_sd"]
    and s["down_delivered"] >= 0.98
    and s["down_ooo"] == 0,
    "loss5": lambda p, s: s["down_delivered"] >= 0.993 and s["up_delivered"] >= 0.993,
    "loss20": lambda p, s: s["down_delivered"] >= 0.99 and s["up_delivered"] >= 0.97,
    "loss60": lambda p, s: s["down_delivered"] >= p["down_delivered"] + 0.25
    and s["up_delivered"] >= p["up_delivered"] + 0.25,
    "burst": lambda p, s: s["down_delivered"] >= p["down_delivered"] + 0.02,
    "reorder_dup": lambda p, s: s["down_ooo"] == 0
    and s["down_dup"] == 0
    and s["up_ooo"] == 0
    and s["up_dup"] == 0
    and p["down_ooo"] > 0,
}

FIELDS = ("delivered", "p50", "p99", "sd", "ooo", "dup")


def main():
    runs = load(sys.argv[1])
    failures = 0
    print()
    print(f"{'scenario':12} {'dir':4} " + " ".join(f"{f:>19}" for f in FIELDS))
    for name in dict.fromkeys(n for n, _ in runs):
        plain, stab = runs.get((name, "plain")), runs.get((name, "stabilized"))
        if not plain or not stab:
            print(f"FAIL: {name}: missing a run")
            failures += 1
            continue
        for d in ("down", "up"):
            cells = []
            for f in FIELDS:
                a, b = plain[f"{d}_{f}"], stab[f"{d}_{f}"]
                if f == "delivered":
                    cells.append(f"{a * 100:8.2f} ->{b * 100:7.2f}%")
                else:
                    cells.append(f"{a:8.1f} ->{b:8.1f}")
            print(f"{name:12} {d:4} " + " ".join(f"{c:>19}" for c in cells))
        check = CHECKS.get(name)
        ok = stab["confirmed"] and (check is None or check(plain, stab))
        print(f"{'PASS' if ok else 'FAIL'}: {name}")
        failures += not ok
    print("ALL PASSED" if failures == 0 else f"{failures} FAILED")
    sys.exit(failures)


if __name__ == "__main__":
    main()

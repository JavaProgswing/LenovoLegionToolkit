#!/usr/bin/env python3
"""
Offline fitter for the proactive Cool Mode thermal profile.

Pipeline (see docs/COOL_MODE_AND_FEATURES.md, Tier 2 - proactive):
  1. Run the in-app Calibrate (or collect rows another way) -> AppData/thermal_samples.csv
  2. Run this script on that CSV (off-device).
  3. Drop the produced thermal_profile.json into AppData. ThermalAwareCoolModePolicy picks it up
     automatically; the SAME safety clamps in the app still bound every output.

What it learns
--------------
For each die it fits, by least squares, the steady-state temperature plane

    T = c0 + c1*power% + c2*fanLevel + c3*util%

(so c1 > 0: hotter with power; c2 < 0: cooler with fan). The throttle temperature is the coolest
temperature at which that die was logged throttling; ambient is the coolest temperature seen. These
are exactly the fields ThermalModel reads to predict where temperature balances out and to invert the
plane for the most power (or least fan) that holds a target before throttling.

JSON shape (matches ThermalModel; coeff order = [bias, power, fan, util]):
  { "CpuTempCoeffs":[4], "GpuTempCoeffs":[4],
    "CpuThrottleTemperature":int, "GpuThrottleTemperature":int,
    "AmbientTemperature":int, "SampleCount":int }

Usage:
  python fit_thermal_profile.py thermal_samples.csv --out thermal_profile.json

Dependencies: numpy only.
"""
import argparse
import csv
import json
import sys

import numpy as np

DEFAULT_THROTTLE_C = 95
DEFAULT_AMBIENT_C = 22
MIN_SAMPLES = 6


def load(path):
    rows = []
    with open(path, newline="") as f:
        for r in csv.DictReader(f):
            try:
                rows.append({k: float(v) for k, v in r.items()})
            except (TypeError, ValueError):
                continue  # skip malformed lines
    return rows


def fit_plane(rows, power_key, util_key, temp_key):
    """Least-squares fit of T = c0 + c1*power + c2*fan + c3*util. Returns [c0,c1,c2,c3] or None."""
    X, y = [], []
    for r in rows:
        t = r.get(temp_key, -1)
        if t <= 0:
            continue
        X.append([1.0, r[power_key], r["fan"], r[util_key]])
        y.append(t)
    if len(X) < MIN_SAMPLES:
        return None
    coef, *_ = np.linalg.lstsq(np.asarray(X), np.asarray(y), rcond=None)
    return [float(c) for c in coef]


def throttle_temp(rows, flag_key, temp_key):
    hits = [r[temp_key] for r in rows if r.get(flag_key, 0) >= 0.5 and r.get(temp_key, -1) > 0]
    return int(round(min(hits))) if hits else DEFAULT_THROTTLE_C


def main():
    ap = argparse.ArgumentParser(description="Fit the proactive Cool Mode thermal profile from logged samples.")
    ap.add_argument("csv", help="thermal_samples.csv produced by the in-app Calibrate")
    ap.add_argument("--out", default="thermal_profile.json", help="output profile path")
    args = ap.parse_args()

    rows = load(args.csv)
    if len(rows) < MIN_SAMPLES:
        print(f"Need more data: only {len(rows)} usable rows (>={MIN_SAMPLES} required).", file=sys.stderr)
        return 1

    cpu = fit_plane(rows, "cpuPower", "cpuUtil", "cpuTemp")
    gpu = fit_plane(rows, "gpuPower", "gpuUtil", "gpuTemp")
    if cpu is None or gpu is None:
        print("Could not fit one or both planes (too few valid rows).", file=sys.stderr)
        return 1
    if cpu[1] <= 0 or gpu[1] <= 0 or cpu[2] >= 0 or gpu[2] >= 0:
        print("Warning: non-physical power/fan slope; the app will treat the profile as invalid and fall back.", file=sys.stderr)

    temps = [r[k] for r in rows for k in ("cpuTemp", "gpuTemp") if r.get(k, -1) > 0]
    ambient = int(round(min(DEFAULT_AMBIENT_C, min(temps)))) if temps else DEFAULT_AMBIENT_C

    model = {
        "CpuTempCoeffs": cpu,
        "GpuTempCoeffs": gpu,
        "CpuThrottleTemperature": throttle_temp(rows, "cpuThrottle", "cpuTemp"),
        "GpuThrottleTemperature": throttle_temp(rows, "gpuThrottle", "gpuTemp"),
        "AmbientTemperature": ambient,
        "SampleCount": len(rows),
    }

    with open(args.out, "w") as f:
        json.dump(model, f, indent=2)

    print(f"Rows: {len(rows)}")
    print(f"CPU plane T = {cpu[0]:.2f} + {cpu[1]:.3f}*pwr + {cpu[2]:.3f}*fan + {cpu[3]:.3f}*util  (throttle {model['CpuThrottleTemperature']}C)")
    print(f"GPU plane T = {gpu[0]:.2f} + {gpu[1]:.3f}*pwr + {gpu[2]:.3f}*fan + {gpu[3]:.3f}*util  (throttle {model['GpuThrottleTemperature']}C)")
    print(f"Wrote {args.out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

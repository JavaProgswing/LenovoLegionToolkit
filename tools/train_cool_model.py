#!/usr/bin/env python3
"""
Offline trainer for the Cool Mode learned policy.

Pipeline (see docs/COOL_MODE_AND_FEATURES.md, Tier 1):
  1. Run LLT with Cool Mode logging enabled -> AppData/cool_mode_log.csv
  2. Run this script on that CSV (off-device).
  3. Drop the produced cool_model.json into AppData. LearnedCoolModePolicy picks it up
     automatically; the SAME safety clamps in the app still bound every output.

What it learns
--------------
This is deliberately a *learned-gain proportional controller*, not a black box. From the logged
(state, action -> resulting temperature) rows it estimates, by least squares, how strongly the
resulting temperature responds to fan level and to power limits (the thermal sensitivities). It then
turns those sensitivities into proportional gains and writes them as the linear weights the app
expects. Low risk: tiny, interpretable, deterministic, and clamped by the app.

Model JSON shape (matches CoolModeModel; feature order = CoolModeMath.Features):
  features = [bias, cpuTemp, gpuTemp, cpuUtil, gpuUtil, fan, cpuPwr, gpuPwr]
  { "fanWeights":[8], "cpuWeights":[8], "gpuWeights":[8] }
  predicted delta = round(weights . features); app adds it to the current actuator, then clamps.

Usage:
  python train_cool_model.py cool_mode_log.csv --target 80 --out cool_model.json

Dependencies: numpy only.
"""
import argparse
import csv
import json
import sys

import numpy as np

FEATURE_COUNT = 8  # keep in sync with CoolModeMath.FeatureCount


def load(path):
    rows = []
    with open(path, newline="") as f:
        for r in csv.DictReader(f):
            try:
                rows.append({k: float(v) for k, v in r.items()})
            except (TypeError, ValueError):
                continue  # skip malformed lines
    return rows


def fit_sensitivities(rows):
    """
    Least-squares fit of the plant:
        result_hottest ~ b0 + b_fan*fan + b_cpuPwr*cpuPwr + b_gpuPwr*gpuPwr + b_util*util_max
    Returns the fan and power sensitivities (expected to be negative: more fan / less power -> cooler).
    """
    X, y = [], []
    for r in rows:
        util_max = max(r["cpuUtil"], r["gpuUtil"])
        X.append([1.0, r["fan"], r["cpuPwr"], r["gpuPwr"], util_max])
        y.append(max(r["resultCpuTemp"], r["resultGpuTemp"]))
    X, y = np.asarray(X), np.asarray(y)
    coef, *_ = np.linalg.lstsq(X, y, rcond=None)
    _, b_fan, b_cpu_pwr, b_gpu_pwr, _ = coef
    return b_fan, b_cpu_pwr, b_gpu_pwr


def gains(b_fan, b_cpu_pwr, b_gpu_pwr):
    """Convert sensitivities -> proportional gains. Falls back to safe defaults if data is degenerate."""
    eps = 1e-3
    # +1 to fan should remove ~|b_fan| degrees; to cancel an error of E degrees, fan += E/|b_fan|.
    kp_fan = 1.0 / max(abs(b_fan), eps)
    kp_cpu = 1.0 / max(abs(b_cpu_pwr), eps)
    # clamp gains to sane ranges so a noisy fit can't produce a hyper-aggressive controller.
    return float(np.clip(kp_fan, 0.05, 1.0)), float(np.clip(kp_cpu, 0.5, 5.0))


def build_model(kp_fan, kp_cpu, target):
    """
    Encode a GPU-priority proportional policy as linear weights over the 8-feature vector.
    error proxy = 0.5*cpuTemp + 0.5*gpuTemp - target.
      fanDelta  = +kp_fan * error      (hotter -> more fan)
      cpuDelta  = -kp_cpu * error      (hotter -> cut CPU power; GPU protected)
      gpuDelta  =  0                   (GPU keeps its watts; emergency branch handles extremes)
    """
    fan = [0.0] * FEATURE_COUNT
    cpu = [0.0] * FEATURE_COUNT
    gpu = [0.0] * FEATURE_COUNT

    fan[0] = -kp_fan * target  # bias
    fan[1] = 0.5 * kp_fan      # cpuTemp
    fan[2] = 0.5 * kp_fan      # gpuTemp

    cpu[0] = kp_cpu * target
    cpu[1] = -0.5 * kp_cpu
    cpu[2] = -0.5 * kp_cpu

    return {"fanWeights": fan, "cpuWeights": cpu, "gpuWeights": gpu}


def main():
    ap = argparse.ArgumentParser(description="Train the Cool Mode learned policy from logged data.")
    ap.add_argument("csv", help="cool_mode_log.csv produced by LLT")
    ap.add_argument("--target", type=float, default=80.0, help="target steady temperature (deg C)")
    ap.add_argument("--out", default="cool_model.json", help="output model path")
    args = ap.parse_args()

    rows = load(args.csv)
    if len(rows) < 50:
        print(f"Need more data: only {len(rows)} usable rows (>=50 recommended).", file=sys.stderr)
        return 1

    b_fan, b_cpu_pwr, b_gpu_pwr = fit_sensitivities(rows)
    kp_fan, kp_cpu = gains(b_fan, b_cpu_pwr, b_gpu_pwr)
    model = build_model(kp_fan, kp_cpu, args.target)

    with open(args.out, "w") as f:
        json.dump(model, f, indent=2)

    print(f"Rows: {len(rows)}")
    print(f"Sensitivities: dTemp/dFan={b_fan:.3f}, dTemp/dCpuPwr={b_cpu_pwr:.3f}, dTemp/dGpuPwr={b_gpu_pwr:.3f}")
    print(f"Gains: kp_fan={kp_fan:.3f}, kp_cpu={kp_cpu:.3f}")
    print(f"Wrote {args.out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

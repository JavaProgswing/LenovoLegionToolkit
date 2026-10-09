# Auto-OC, Cool Mode, Stats Overlay, Custom Keybinds

This document covers the features added on top of LLT, the safety model, what is
already wired, what still needs UI, and the AI exploration for Cool Mode.

## What was added

Pure, unit-tested cores (no hardware dependency — these are the tested "stable" part):

| Core | File | Tests |
|------|------|-------|
| Keyboard hook flag decode (Aula F75 fix) | `LenovoLegionToolkit.Lib.Macro/Utils/KeyboardHookFlags.cs` | `KeyboardHookFlagsTests` |
| Keybind matching | `LenovoLegionToolkit.Lib/Controllers/Keybind/Keybind.cs` | `KeybindMatcherTests` |
| Cool-mode control policy | `LenovoLegionToolkit.Lib/Controllers/Cooling/CoolMode.cs` | `CoolModePolicyTests` |
| Auto-OC tuner state machine | `LenovoLegionToolkit.Lib/Controllers/AutoOverclock/AutoOverclockTuner.cs` | `AutoOverclockTunerTests` |

Hardware/integration shells (compile against the solution; need a Legion laptop to validate at runtime):

- `Controllers/Cooling/CoolModeController.cs` — sensor → policy → GodMode loop, snapshot/restore.
- `Controllers/AutoOverclock/AutoOverclockController.cs` + `IGpuStabilityProbe.cs` — tuning loop, crash recovery.
- `LenovoLegionToolkit.Lib.Macro/KeybindController.cs` — global hook → `ActionTriggered`.
- `LenovoLegionToolkit.WPF/Windows/StatsOverlayWindow.cs` — click-through HUD.
- `App.xaml.cs` — startup wiring: keybind dispatch, OC crash recovery, overlay toggle.

Test project: `LenovoLegionToolkit.Tests` (xUnit, 33 tests). Run: `dotnet test`.

## The Aula F75 keybind bug

The macro hook used `kbStruct.flags == 0`. `flags` is a bitfield (`LLKHF_*`); the
`EXTENDED` bit (`0x01`) is set by many external keyboards (the Aula F75 included),
so every external-keyboard key was rejected while the built-in keyboard (flags 0)
worked. The fix masks the bits we actually care about — non-injected key-down —
and accepts extended keys. The same decode powers the new custom-keybind system,
which (unlike macros) binds arbitrary keys + modifiers, so it works on keyboards
with no numpad.

## Safety model (why bricking is not on the table)

Nothing here writes firmware. Everything is volatile and bounded; a reboot is the
hard floor for both safety-critical features.

**Auto-OC** — only NVAPI P-state *offsets* (core/mem MHz), the same path the
existing `GPUOverclockController` already uses, clamped to +500 core / +1500 mem.
No voltage, no VBIOS flash. Worst case is a driver TDR / black screen, cleared by
reboot. Guards:
- Small steps, settle to *last-stable − margin* on the first instability.
- State persisted **before** each probe with an `InProgress` flag; on next launch
  `RecoverIfNeededAsync()` treats an interrupted run as a crash and backs off.
- Cancellation / any exception rolls back to the last stable offset.

**Cool Mode** — only raises fans and *lowers* CPU/GPU power limits within the
machine's own GodMode range. Lowering power cannot overheat; the EC keeps its own
thermal failsafe regardless. Guards:
- Power never cut below a floor (`MinPowerPercent`).
- Deadband + slow fan ramp-down to avoid oscillation; emergency branch maxes fans.
- Previous GodMode preset is snapshotted on start and restored on stop/fault.

Both are opt-in (off by default) with a kill switch (`StopAsync` / unbind).

## Cool Mode control logic

`HeuristicCoolModePolicy.Decide(readings, current, config)` is a pure function:

1. Hottest die ≥ `CriticalTemperature` → max fans, cut both powers (safety first).
2. Over target + deadband → ramp fans up first; only once fans are maxed, cut
   power. GPU focus cuts **CPU power first**; CPU focus mirrors that tradeoff;
   Balanced trims whichever die is hotter.
3. Under target − deadband → restore performance, GPU watts first, then ease fans.
4. Within deadband → hold (no hardware write, no disk write).

Balanced/Cool adds a demand-aware ceiling: moderate CPU/GPU utilization keeps the configured
limit at the user-selected ceiling (85% by default), then opens it smoothly to 100% over the final
20 utilization points before the full-power threshold. This prevents spare thermal headroom from
being interpreted as a reason to request maximum PL1/cTGP during ordinary app use. Performance and
explicit CPU/GPU focus keep the full range available. Both values and the toggle are configurable.

The explicit CPU/GPU/Balanced focus is authoritative. The legacy `GpuPriority` field remains
serialized for compatibility but no longer turns an explicitly selected Balanced mode into GPU focus.

## AI for Cool Mode — feasible, low-risk options

The control problem is low-dimensional (a handful of sensors → a few actuators)
and safety-bounded, so a large on-device neural net is the wrong tool: high risk,
hard to validate, opaque failures. The `ICoolModePolicy` seam exists precisely so
smarter policies drop in **behind the same safety clamps**. Three tiers, lowest
risk first:

### Tier 0 — heuristic (shipped)
Deterministic, unit-tested, zero runtime risk. This is the default and the
permanent fallback.

### Tier 1 — offline-trained lightweight model (IMPLEMENTED)
Shipped as a learned-gain proportional controller. Enable:
1. Turn on logging: `CoolModeSettings.Store.LoggingEnabled = true` → writes
   `AppData/cool_mode_log.csv` (one row/tick, append-only, negligible cost).
2. Use the machine normally / run a benchmark to collect rows.
3. Train off-device: `python tools/train_cool_model.py cool_mode_log.csv --target 80
   --out cool_model.json` (numpy only).
4. Drop `cool_model.json` into AppData. `LearnedCoolModePolicy` (the registered
   `ICoolModePolicy`) loads it automatically; remove it to revert to the heuristic.

Files: `CoolModeDataLogger.cs`, `LearnedCoolModePolicy.cs` (+ `CoolModeModel`),
`CoolModeMath.cs` (shared clamp/features), `tools/train_cool_model.py`. Tests:
`LearnedCoolModePolicyTests`, `CoolModeCsvTests`. The learned policy reuses the
heuristic's exact `Clamp()` envelope and defers to the heuristic on critical temps
and on any missing/invalid model — so it can never exceed safe bounds.

#### Original design notes
1. **Log** each tick to CSV: `cpuTemp, gpuTemp, cpuUtil, gpuUtil, fan, cpuPwr,
   gpuPwr, nextCpuTemp, nextGpuTemp`. Costs nothing at runtime (append a line).
2. **Train offline** (Python, off-device) a small model that predicts the actuator
   set minimising fan noise subject to `hottest ≤ target`. Good fits for this size
   of data: a shallow **decision tree / gradient-boosted tree**, or a tiny **MLP
   (≤2 layers)**, or even a per-machine **lookup table**. All are a few KB.
3. **Export** weights/tree as JSON. Implement `LearnedCoolModePolicy :
   ICoolModePolicy` that loads the JSON and outputs actuators, then **reuses the
   exact `Clamp()` envelope** so a bad prediction can never exceed safe bounds.
4. **Validate** offline against logged data (does it hold target with less fan
   than the heuristic?) before enabling; ship behind a toggle that falls back to
   Tier 0 on any load/parse error.

Low risk because: trained off-device (no GPU/ML runtime shipped), tiny model,
deterministic at inference, and wrapped by the same clamps and emergency branch as
the heuristic. Worst case it is no better than Tier 0 and we keep Tier 0.

### Tier 2 — online self-tuning (optional, medium effort)
Auto-tune the controller per machine instead of learning a full model: a
relay/Ziegler–Nichols step to estimate thermal gain/lag and set PID gains, or
recursive-least-squares to track the temp-vs-fan/power response and adapt. No
training pipeline, adapts to dust/ambient/repaste over time. Still bounded by the
clamps. More moving parts than Tier 1, so it is a later option.

**Recommendation:** ship Tier 0, add the CSV logger now (cheap), build Tier 1
offline, keep the safety clamps as guardrails around whatever policy is active.
`.NET` ML option if you want it in-process later: `Microsoft.ML` (ONNX/FastTree),
but the offline-train + JSON-weights route keeps the app dependency-free.

## Lenovo LOQ 15 compatibility

LOQ is a separate line from Legion and may not expose the same EC/WMI. Behavior:
- **Keybinds, overlay, Aula F75 fix** — OS-level, hardware-agnostic → work regardless.
- **Auto-OC** — needs an NVIDIA dGPU + Lenovo `IsSupportGpuOCAsync() > 0`. If the LOQ
  reports unsupported (or has an AMD dGPU), `AutoOverclockController` no-ops safely.
- **Cool Mode** — needs GodMode (Custom mode) power-limit + fan-table WMI. If the LOQ
  lacks GodMode support, the GodMode controller path won't apply and Cool Mode should
  be left disabled. Sensors/overlay may still work via the V1/V2/V3 sensor controllers.

Net: nothing misbehaves on an unsupported machine — the safety-critical features gate on
`IsSupportedAsync`/GodMode support and become no-ops. Confirm actual support at runtime
once the LOQ 15 is attached (check `Compatibility.GetMachineInformationAsync` properties
and `GPUOverclockController.IsSupportedAsync`).

## Default keybind suggestions

`KeybindAction`: `CyclePowerMode`, `SetQuiet/Balance/Performance/GodMode`,
`ToggleCoolMode`, `ToggleOverlay`, `NextGodModePreset`. Suggested defaults (require
a modifier so they don't shadow normal typing): `Ctrl+Alt+1..4` for the modes,
`Ctrl+Alt+C` cool mode, `Ctrl+Alt+O` overlay. Bindings are stored in
`keybinds.json` as a flat list (`KeybindBinding`).

## UI (built)

- **Settings → Custom Keybinds** ([KeybindSettingsWindow](../LenovoLegionToolkit.WPF/Windows/Dashboard/KeybindSettingsWindow.xaml)):
  enable toggle, list/add/remove bindings, key capture (records key+modifiers via
  window focus), action picker. Opened from a card on the Settings page.
- **Settings → Cool Mode** ([CoolModeWindow](../LenovoLegionToolkit.WPF/Windows/Dashboard/CoolModeWindow.xaml)):
  tabbed Control / Model & calibration / Overlay configuration. It includes focus/profile, target,
  adaptive Balanced power ceilings, model details/reload/removal, calibration, opacity, text size,
  screen anchor, and individual overlay-field toggles.
- **Dashboard → Cool Mode**: live running/policy state, fan and power-limit tiles, enable switch,
  quick focus/profile selectors, last action, overlay toggle, and direct configuration shortcuts.
- **Overclock window → Auto-tune** button ([OverclockDiscreteGPUSettingsWindow](../LenovoLegionToolkit.WPF/Windows/Dashboard/OverclockDiscreteGPUSettingsWindow.xaml)):
  run/stop, live progress, writes the found offsets into the sliders for review. Note
  prompts the user to keep a GPU load running (the probe is load-aware).
- **Overlay**: window done + toggled via the `ToggleOverlay` keybind.

UI caveats (verify on-device):
- Strings are literal English (not yet in `Resources/Resource.resx`) - localization TODO.
- WPF rendering/behavior is unverified here (no desktop/hardware); compiles clean.
- Runtime WPF rendering and GodMode behavior still need verification on a supported Legion laptop.

## Thermal-aware modes, calibration, fan quantization, overlay power

This layer makes Cool Mode *proactive* (act before throttling) and adds the CPU/GPU/Balanced +
Cool/Performance modes, an intelligent quantized fan curve, and power limits in the overlay. All the
new control math is pure and unit-tested; the controllers reuse the same snapshot/restore + DryRun
safety pattern as Cool Mode and Auto-OC.

| Core | File | Tests |
|------|------|-------|
| Performance modes -> config mapping | `Controllers/Cooling/PerformanceMode.cs` | `PerformanceModeTests` |
| Learned thermal curve (fit/predict/invert) | `Controllers/Cooling/ThermalModel.cs` | `ThermalModelTests` |
| Discrete fan-RPM quantizer + curve builder | `Controllers/Cooling/FanQuantizer.cs` | `FanQuantizerTests` |
| Proactive policy | `Controllers/Cooling/ThermalAwareCoolModePolicy.cs` | `ThermalAwareCoolModePolicyTests` |
| CPU-focus heuristic branches | `Controllers/Cooling/CoolMode.cs` | `CoolModeFocusPolicyTests` |
| Characterization sweep (loop) | `Controllers/Cooling/ThermalCharacterizer.cs` | `ThermalCharacterizerTests` |

### Modes (CPU / GPU / Balanced x Cool / Performance)
`PerformanceMode = (ThermalFocus, ThermalProfile)`. The **focus** shifts thermal headroom between the
dies (CPU-focus lets the CPU ride hotter/keeps its watts and holds the GPU cooler; GPU-focus is the
mirror; Balanced is even). The **profile** sets the target: Cool holds the user's slider target;
Performance rides `learnedThrottle - margin`. `PerformanceModeMap.ToConfig` maps a mode to a
`CoolModeConfig` (and clamps the max fan to the real number of fan levels). `Focus` supersedes the old
`GpuPriority` bool; the field remains serialized for compatibility but explicit focus is authoritative. Selectable in
the Cool Mode window, by keybind (`SetCool*/SetPerformance*`), and persisted in `cool_mode.json`.

### Knowing the temp curve (`ThermalModel`)
For each die the steady-state temperature is modeled as a plane `T = c0 + c1*power% + c2*fan + c3*util%`,
fitted by least squares. From it the controller predicts where temperature *balances out*, knows the
*throttle onset* (coolest temperature a die was seen throttling at), and can invert the plane for the
highest power (or lowest fan) that holds a target. `ThermalAwareCoolModePolicy` uses this to ramp the
fan and trim only the hot die's power *before* it throttles, per-die-target-biased by the focus. In
Balanced/Cool it plans fan demand against the adaptive power ceiling instead of assuming both limits
are always 100%. With
no valid profile or on a critical temperature it defers to the learned->heuristic fallback chain, and
every output still passes the heuristic's `Clamp` envelope. A live reading hotter than predicted always
forces at least one fan step, so model error can't stall the loop. A profile is accepted only when its
fitted planes are physically sane (more power raises temperature and more fan lowers it).

### Calibration (`ThermalCharacterizer`)
Sweeps power x fan under a sustained load (`ICharacterizationLoad`; `CinebenchLoad` drives Cinebench
2024/2026 headless - CPU pass `g_cinebenchCpu1Test`, GPU pass `g_cinebenchGPUTest`), waits for each
operating point to settle, records the steady die temps + throttle flags, fits a `ThermalModel`, and
writes `AppData/thermal_profile.json` (+ raw `thermal_samples.csv`). Same safety as Cool Mode: it only
lowers power / raises fans, snapshots the preset on start, restores on stop/fault. Driven from the Cool
Mode window's **Calibrate** button; `DryRunAsync` runs the whole sweep headless for the tests.

Sweep points are interleaved so elapsed heat soak is not correlated with fan or power, every point has
a 30-second minimum settling window, and an available benchmark must actually cross the configured
utilization threshold for both target passes. Invalid/non-physical fits and missing workloads are shown
as explicit calibration failures in the UI. Cool Mode is paused for calibration and resumed only after
the original preset has been restored.

Offline alternative: `python tools/fit_thermal_profile.py thermal_samples.csv --out thermal_profile.json`
(numpy only). `tools/characterize.ps1` drives reproducible external Cinebench passes.

### Fan curve quantization
The fan controller only realizes discrete speeds (this chassis: 1400, 1700, 1900, 2200, 2500, 3100,
3500, 4800 RPM = 8 levels). `FanQuantizer` maps level<->RPM and builds the 10-point GodMode fan table as
a **monotonic, quantized curve** that ramps from a quiet floor to exactly the level the thermal model
needs - replacing the previous flat table. The cool-mode loop and the characterizer both write through
`GodModeActuatorIo`, so power scaling + the quantized curve are applied identically.

### Overlay power + throttle
The stats overlay now appends each die's **configured power limit** (CPU PL1 watts from
`CPULongTermPowerLimit`, GPU cTGP watts from `GPUConfigurableTGP`) and a `THR` marker when a die's clock
collapses under load. Live package watts are intentionally not used (no kernel sensor driver is shipped,
to keep the overlay overhead-free). The limits are read on a slow (~10s) cadence and cached; the
per-tick path stays sensor-only. The overlay is a structured CPU/GPU card rather than a monospaced text
blob. It supports configurable background opacity (text remains opaque), text size, four screen anchors,
and header/utilization/clock/fan/power/throttle/Cool Mode visibility. Saved appearance changes apply live
and persist in `DashboardSettings`.

## Headless self-check (dry run)

Both safety-critical controllers expose a hardware-free dry-run used by the tests and
usable for diagnostics:
- `CoolModeController.DryRunAsync(ticks)` - runs the sensor→policy→apply→restore loop
  against the injected sensors/GodMode with no timer wait; returns the actuator trace.
- `AutoOverclockController.DryRunAsync()` - runs the full tune loop to completion with
  the injected probe; returns the final tuner state.
- `ThermalCharacterizer.DryRunAsync(load?)` - runs the full power/fan sweep with no settle delays
  against the injected sensors/GodMode and a no-op (or supplied) load; returns the fitted model.
`IGodModeController` / `IGPUOverclockController` / `ISensorsController` / `IGpuStabilityProbe`
are the seams the tests fake. See `ControllerDryRunTests`.

## 2.31 rework: Modes, battery TDP cap, shared telemetry, overlay designer

### Modes (power profiles)
Six editable profile slots - **Performance, Balanced, Quiet, Cool, Longest battery life, Custom** - live in
`Lib/Controllers/Profiles`. A `PowerProfile` is a recipe: Lenovo power mode (+ optional GodMode preset), Windows
power mode overlay, energy saver, CPU turbo boost, GPU working mode (hybrid / iGPU-only / auto), refresh rate,
panel overdrive and Cool Mode (focus + intent). `PowerProfilePlanner` (pure, unit-tested) resolves a profile against
the machine and power source; `PowerProfileController` applies it step by step (a failing step becomes a note, the
rest still apply) and can auto-switch profiles on plug/unplug. Defaults have fixed ids so keybinds/actions survive a
reset. Windows tweaks go through `System/PowerCfg` (`powercfg`, active scheme only); the user's original values are
captured once (`SystemTweakBaseline`) so turning a tweak back off restores them.

Planner rules: Performance on battery -> Balance; Custom/Cool on battery -> allowed with the battery TDP cap (or Balance
if disabled); Cool Mode needs Custom; hybrid changes that need a reboot (to/from dGPU-only) are skipped with a note.

### Custom mode on battery = lower TDP only
`BatteryTdpGuard` sits in the GodMode apply path (`AbstractGodModeController.GetActivePresetForApplyAsync`). On
battery every power stepper (PL1, PL2, peak, cross-load, APU PPT, cTGP, GPU boost, TPP offset, dynamic boost) is
capped by `BatteryTdpLimiter` to `BatteryTdpCapPercent` (default 40%) of its range - only ever lowered, never raised;
temperature limits and fan table untouched; the stored preset is not modified. `PowerModeFeature` now allows GodMode
on battery when `AllowCustomOnBattery` is on, and `PowerStateListener` re-applies Custom on unplug so the cap engages
immediately. `--allow-all-power-modes-on-battery` bypasses the cap.

### Cool Mode improvements
- `CoolModeSignalFilter`: EMA + trend; a heating die is anticipated up to `LookaheadSeconds` ahead (max +4 °C). The
  effective temperature is never below the raw reading, so the emergency branch still fires on raw values.
- Fan ramp-down hysteresis (`FanDownHoldTicks`): fans step down only after several consecutive cool ticks.
- Battery-aware ceiling (`MaxPowerPercent`): on battery the policy plans against the battery cap.
- `ICoolModeEnvironment`: the loop waits (writes nothing) while not in Custom mode and re-syncs when Custom returns or
  the power source changes; restore only pushes to hardware while Custom is active.
- `CoolModeStatus` snapshot + `StatusChanged` event shared by the dashboard card, overlay and Stats page.
- Advanced tab in the Cool Mode window exposes anticipation, ramp-down hold, power floor and emergency temperature.

### Shared telemetry
`TelemetryService` is the single poller for live stats (EC sensors, battery, GodMode/firmware power limits, memory,
Cool Mode, active profile). Consumers subscribe with the sources + interval they need; one loop runs at the fastest
requested interval, slow sources are read every ~10 s, and it stops when nobody subscribes. `PowerHistory` keeps
15 min of battery watts for 1/5-minute averages, runtime-at-average and the battery sparkline.

### UI
- **Modes** page: profile tiles (click = apply), per-profile editor with a live "what happens right now" preview,
  charger/battery auto-switch, Custom-on-battery toggle and TDP cap slider with watt preview.
- **Stats & Overlay** page: grouped live cards with their source, overlay on/off/startup, 6 positions
  (top/bottom x left/middle/right) or free drag, panel/strip layout, size, opacity, refresh, labels, colour coding,
  ordered metric picker with presets (Minimal / Gaming / Battery / All).
- **Overlay**: non-activating, click-through tool window; subscribes only to the sources its metrics need and only
  touches text that changed.
- **Battery** page: big power-draw readout with averages, runtime and 10-minute sparkline, configured PL1/PL2/cTGP +
  cap state, tiles for health and session stats.
- Dashboard mode selector, Cool Mode card states (running/paused/stopped + "Switch to Custom"), Edit Dashboard toggles,
  tray "Mode" submenu + overlay toggle, `Apply mode profile` action step, profile keybinds, Settings shortcuts.

Tests: `PowerProfileTests.cs` (limiter, planner, filter, ceiling, hysteresis, power history, powercfg parsing).

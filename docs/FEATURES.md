# Features of this fork

What this fork adds to Lenovo Legion Toolkit, how it works, and what keeps it safe.

## Modes

Six editable profiles: Performance, Balanced, Quiet, Cool, Longest battery life and Custom. A profile combines the
Lenovo power mode (with an optional Custom preset), "Keep cool", CPU turbo boost, Windows power mode, energy saver,
GPU working mode, refresh rate and panel overdrive.

Code: `LenovoLegionToolkit.Lib/Controllers/Profiles`.

- `PowerProfilePlanner` (pure) resolves a profile against the machine and power source. Performance on battery becomes
  Balance; Custom on battery gets the battery power limit; GPU changes that need a restart are skipped with a note.
- `PowerProfileController` applies it step by step. A failing step is reported and the rest still apply.
- **"Don't change" means "as it was before".** `TweakMemory` remembers what a setting was before a profile changed it
  and puts it back. A value changed by hand in the meantime is left alone.

### Automatic switching

- **Plug in / unplug:** `FollowPowerSourceAsync` compares the source with the last one recorded in the settings, two
  seconds after the last power event.
- **Start of Windows:** plug events only fire on a change, so a laptop that boots on battery never raises one.
  `StartupProfileRule` decides instead:

  | Situation | Profile |
  |---|---|
  | Source changed while the app was not running | the one for the new source |
  | Sign-in, on battery | the battery profile |
  | Sign-in, on charger as before | the last active one, written again |
  | App restarted, same source | nothing, a manual pick is respected |

- Steps that fail at start-up or after waking are retried twice, 10 seconds apart.
- **After sleep:** if the firmware reset its mode, the active profile is applied again.
- **Low battery:** switches once per discharge (`LowBatteryRule`), re-armed by the charger.
- A manual Fn+Q change that doesn't fit the active profile deactivates that profile.

### Keep cool

`CoolingLimiter` tightens the Custom preset when it is written to the hardware. The firmware then holds the temperature
by itself; nothing polls and the saved preset is not changed.

| Level | Temperature limits | Power limits | Fans |
|---|---|---|---|
| Cool | lowest 25% of the range | 60% of the range | +1 step |
| Coolest | the lowest allowed | 30% of the range | +2 steps |

This replaces the adaptive Cool Mode loop and thermal calibration of 2.27 - 2.32. `LegacyCoolModeCleanup` runs once
after the update: it restores presets of an interrupted calibration, resets flat fan curves that calibration left
behind, and moves the old data files to `old-cool-mode` in the settings folder. Old shortcuts and profiles keep working.

### Measured battery life

While on battery, one reading per minute goes into `BatteryUsageLearner`, per profile. After 20 minutes in a mode its
tile on the Modes page shows the runtime on a full charge. It only observes. Editing what a mode does starts over.

### Custom mode on battery

`BatteryTdpGuard` sits where Custom presets are written, so it covers every way to activate one. On battery it limits
each power value to a percentage of its range. `--allow-all-power-modes-on-battery` turns that off.

## Stats and overlay

- `TelemetryService` is the only poller for live values. It reads what subscribers ask for, at the fastest requested
  interval, and stops when nobody is subscribed.
- The NVIDIA GPU is left alone on battery while nothing uses it (`AbstractSensorsController.ShouldReadGpu`), and its
  refresh loop ends within 20 seconds of the last sensor reading (`GPUController.KeepAlive`), so it can power itself off.
- `StatsOverlayView` draws the overlay, both in the real window and in the preview on the Stats page. Every value has a
  fixed width, so nothing moves when numbers change.
- `StatsOverlayWindow` hosts it: click-through, never takes focus, remembers whether it was on, stays on screen when
  the resolution or scaling changes.
- Visibility: always, dimmed when idle, or only for warnings (hot, battery low, mode changed).
- "Slowed by heat" needs load, a clock well below maximum **and** a temperature at the limit (`ThermalState`).
- The app normally runs at idle priority while minimized. It doesn't while the overlay is visible or shortcuts are
  active, because both would lag behind a game.

## Tray

Right-click: all modes, quick actions, overlay, settings, open, restart, exit. Hover: active mode, NVIDIA GPU state and
battery. `TrayHelper` builds the menu, `StatusWindow` the popup.

## Keyboard shortcuts

Settings > Keyboard shortcuts. They work on external keyboards too: the hook ignores the `EXTENDED` flag that keyboards
such as the Aula F75 set on every key. Keys needed for typing must be combined with Ctrl, Alt or Win. Actions are stored by name in `keybinds.json`; never remove members of
`KeybindAction`.

## GPU auto-overclock

Uses NVAPI clock offsets only (up to +500 MHz core, +1500 MHz memory). No voltage, no VBIOS. State is saved before each
step, so an interrupted run is treated as a crash and backed off at the next start. A reboot clears any offset.

## Safety

- Nothing writes firmware.
- Profiles and limits only use values the machine itself reports as valid. "Keep cool" and the battery limit only ever
  lower power and temperature limits, and only ever raise fan speeds.
- Unsupported features do nothing. Not every LOQ model offers Custom mode or GPU overclocking.

## When the app closes unexpectedly

- Known harmless Windows display faults are ignored, other UI errors are recovered, and background crashes restart the
  app (at most 3 times in 10 minutes).
- `log/lifecycle.log` records starts, exits, who asked for them, crashes, sleep and automatic mode switches.
  Settings > Troubleshooting explains how the last run ended.

## Updates

The app looks for updates in the releases of this fork. A release counts when its tag is a version (`2.34.0`, with or
without `v`) and it has a file ending in `Setup.exe`.

## Development

- Release: `make.bat 2.34.0` writes `build_installer\LenovoLegionToolkitSetup.exe`. Pushing the tag does the same on
  GitHub and creates a draft release, once Actions are enabled for the fork.
- Tests: `dotnet test LenovoLegionToolkit.Tests`
- `--ui-snapshot=<folder>` renders every page and the overlay to PNG with sample values, then exits. It runs next to an
  installed copy and changes no hardware. Set `LENOVO_LEGION_TOOLKIT_APPDATA` to a scratch folder to keep your settings
  out of it.

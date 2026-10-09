using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Controllers.GodMode;
using LenovoLegionToolkit.Lib.Controllers.Sensors;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.Lib.Utils;
using NeoSmart.AsyncLock;

namespace LenovoLegionToolkit.Lib.Controllers.Cooling;

/// <summary>
/// Closed-loop cool mode. Each tick it reads sensors, smooths and anticipates them
/// (<see cref="CoolModeSignalFilter"/>), asks the <see cref="ICoolModePolicy"/> for the next actuator
/// state, and - only when something actually changed - writes the active GodMode preset's CPU/GPU power
/// limits and fan table, then applies it.
///
/// Safety model: it only ever raises fans and lowers power limits within the machine's own
/// GodMode-configurable range; nothing is written to firmware. The previous preset is
/// snapshotted on <see cref="StartAsync"/> and restored on <see cref="StopAsync"/>, and any
/// fault in the loop stops the loop and restores that snapshot. Limits are only honored in Custom
/// (GodMode) power mode, so while another mode is active the loop waits and writes nothing. On battery
/// the policy's power ceiling drops to the battery TDP cap so it plans against real available power.
/// </summary>
public class CoolModeController(
    ISensorsController sensorsController,
    IGodModeController godModeController,
    CoolModeSettings settings,
    ICoolModePolicy policy,
    CoolModeDataLogger logger,
    FanQuantizer quantizer,
    ICoolModeEnvironment? environment = null)
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Minimum ticks to hold a fan level after changing it. Fans take several seconds to reach a new
    /// RPM and longer for that airflow to actually move the temperature, so retargeting every tick just
    /// overshoots and oscillates. Power limits still adjust every tick. ~2 ticks * 4s ≈ 8s of settle.
    /// </summary>
    private const int FanDwellTicks = 2;

    private readonly ICoolModeEnvironment _environment = environment ?? new StaticCoolModeEnvironment();
    private readonly AsyncLock _lock = new();
    private readonly CoolModeSignalFilter _filter = new();
    private readonly Stopwatch _sinceLastTick = new();

    private CancellationTokenSource? _cts;
    private Task? _loop;
    private GodModeState? _snapshot;
    private CoolModeActuators _current;
    private CoolModeConfig _effectiveConfig = new();
    private int _ticksSinceFanChange = FanDwellTicks;
    private int _coolTicks;
    private bool _waitingForCustom;
    private bool _onBattery;

    private CoolModeReadings? _pendingReadings;
    private CoolModeActuators _pendingActuators;

    private CoolModeStatus _status = CoolModeStatus.Off;

    public event EventHandler<CoolModeActuators>? Tick;

    /// <summary>Raised after every tick and state transition with an immutable snapshot.</summary>
    public event EventHandler<CoolModeStatus>? StatusChanged;

    public bool IsRunning => _loop is { IsCompleted: false };

    public CoolModeStatus Status => _status;

    public bool IsEnabled
    {
        get => settings.Store.Enabled;
        set
        {
            settings.Store.Enabled = value;
            settings.SynchronizeStore();
        }
    }

    /// <summary>The stored base config (target temp, steps...). The running loop uses <see cref="BuildEffectiveConfig"/>.</summary>
    public CoolModeConfig Config => settings.Store.Config;

    public PerformanceMode Mode => settings.Store.Mode;

    /// <summary>
    /// Resolve the base config through the active performance mode (CPU/GPU/Balanced + Cool/Performance),
    /// targeting just below the learned throttle point in Performance, and never asking for a fan level the
    /// hardware cannot actually realize. <paramref name="batteryCeiling"/> lowers the power ceiling on battery.
    /// </summary>
    private CoolModeConfig BuildEffectiveConfig(int? batteryCeiling = null)
    {
        int? throttle = (policy as IThermalProfileSource)?.Model is { IsValid: true } m
            ? Math.Min(m.CpuThrottleTemperature, m.GpuThrottleTemperature)
            : null;

        var cfg = PerformanceModeMap.ToConfig(settings.Store.Mode, settings.Store.Config, throttle);
        return cfg with
        {
            MaxFanLevel = Math.Min(cfg.MaxFanLevel, quantizer.LevelCount),
            MinFanLevel = Math.Clamp(cfg.MinFanLevel, 0, quantizer.LevelCount),
            MaxPowerPercent = batteryCeiling is { } cap ? Math.Min(cfg.MaxPowerPercent, cap) : cfg.MaxPowerPercent
        };
    }

    public async Task StartAsync()
    {
        using (await _lock.LockAsync().ConfigureAwait(false))
        {
            if (IsRunning)
                return;

            var ceiling = await _environment.GetBatteryPowerCeilingAsync().ConfigureAwait(false);
            _onBattery = ceiling.HasValue;
            _effectiveConfig = BuildEffectiveConfig(ceiling);
            _snapshot = await godModeController.GetStateAsync().ConfigureAwait(false);
            _current = CapToCeiling(ReadActuators(_snapshot.Value));
            ResetLoopState();

            _waitingForCustom = !await _environment.IsCustomModeActiveAsync().ConfigureAwait(false);

            // Apply immediately so the safe (backstopped) fan curve and the cooler temperature limit
            // land the moment Cool Mode is enabled, not only after the first actuator change.
            if (!_waitingForCustom)
                await ApplyActuatorsAsync(_current).ConfigureAwait(false);

            _cts = new CancellationTokenSource();
            _loop = Task.Run(() => LoopAsync(_cts.Token));

            PublishStatus(_waitingForCustom ? CoolModeState.WaitingForCustomMode : CoolModeState.Running,
                _waitingForCustom ? "Switch to Custom mode to let Cool Mode control fans and power." : string.Empty);

            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Cool mode started. [current={_current}, waitingForCustom={_waitingForCustom}, ceiling={_effectiveConfig.MaxPowerPercent}]");
        }
    }

    public async Task StopAsync()
    {
        Task? loop;
        using (await _lock.LockAsync().ConfigureAwait(false))
        {
            if (_cts is null)
                return;

            await _cts.CancelAsync().ConfigureAwait(false);
            loop = _loop;
        }

        if (loop is not null)
        {
            try { await loop.ConfigureAwait(false); } catch (OperationCanceledException) { /* expected */ }
        }

        using (await _lock.LockAsync().ConfigureAwait(false))
        {
            _cts?.Dispose();
            _cts = null;
            _loop = null;

            await RestoreSnapshotAsync().ConfigureAwait(false);

            PublishStatus(CoolModeState.Off, string.Empty);

            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Cool mode stopped.");
        }
    }

    /// <summary>Restart with the current settings (mode/target changed). No-op when not running.</summary>
    public async Task RestartIfRunningAsync()
    {
        if (!IsRunning)
            return;

        await StopAsync().ConfigureAwait(false);
        await StartAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Headless self-check: snapshots the preset, runs <paramref name="ticks"/> control ticks back to
    /// back (no timer wait), restores the snapshot, and returns the actuator trace. With a fake
    /// sensors/GodMode pair this validates the full sensor -> policy -> apply -> restore path with no
    /// hardware.
    /// </summary>
    public async Task<IReadOnlyList<CoolModeActuators>> DryRunAsync(int ticks)
    {
        var trace = new List<CoolModeActuators>();

        var ceiling = await _environment.GetBatteryPowerCeilingAsync().ConfigureAwait(false);
        _onBattery = ceiling.HasValue;
        _effectiveConfig = BuildEffectiveConfig(ceiling);
        _snapshot = await godModeController.GetStateAsync().ConfigureAwait(false);
        _current = CapToCeiling(ReadActuators(_snapshot.Value));
        ResetLoopState();
        _waitingForCustom = false;

        for (var i = 0; i < ticks; i++)
        {
            await TickOnceAsync(TickInterval.TotalSeconds).ConfigureAwait(false);
            trace.Add(_current);
        }

        await RestoreSnapshotAsync().ConfigureAwait(false);
        return trace;
    }

    private void ResetLoopState()
    {
        _pendingReadings = null;
        _ticksSinceFanChange = FanDwellTicks;
        _coolTicks = 0;
        _filter.Reset();
        _sinceLastTick.Restart();
    }

    private async Task LoopAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TickInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (!await EnsureEnvironmentAsync().ConfigureAwait(false))
                    continue;

                var dt = _sinceLastTick.Elapsed.TotalSeconds;
                _sinceLastTick.Restart();
                await TickOnceAsync(dt).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // expected on stop
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Cool mode loop faulted - restoring preset.", ex);

            try { await RestoreSnapshotAsync().ConfigureAwait(false); } catch { /* best effort */ }

            PublishStatus(CoolModeState.Faulted, ex.Message);
        }
    }

    /// <summary>
    /// Track Custom mode and the power source. Returns false while waiting for Custom mode (nothing is
    /// written then). On returning to Custom, or on a plug/unplug, re-reads the preset and re-applies.
    /// </summary>
    private async Task<bool> EnsureEnvironmentAsync()
    {
        var custom = await _environment.IsCustomModeActiveAsync().ConfigureAwait(false);
        if (!custom)
        {
            if (!_waitingForCustom)
            {
                _waitingForCustom = true;
                _filter.Reset();
                PublishStatus(CoolModeState.WaitingForCustomMode, "Paused - another power mode is active. Switch to Custom to resume.");

                if (Log.Instance.IsTraceEnabled)
                    Log.Instance.Trace($"Cool mode paused: not in Custom mode.");
            }
            return false;
        }

        var ceiling = await _environment.GetBatteryPowerCeilingAsync().ConfigureAwait(false);
        var onBattery = ceiling.HasValue;
        var resumed = _waitingForCustom;
        var sourceChanged = onBattery != _onBattery;

        if (resumed || sourceChanged)
        {
            _waitingForCustom = false;
            _onBattery = onBattery;
            _effectiveConfig = BuildEffectiveConfig(ceiling);

            var state = await godModeController.GetStateAsync().ConfigureAwait(false);
            _current = CapToCeiling(ReadActuators(state));
            ResetLoopState();
            await ApplyActuatorsAsync(_current).ConfigureAwait(false);

            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Cool mode re-synced. [resumed={resumed}, onBattery={onBattery}, ceiling={_effectiveConfig.MaxPowerPercent}]");
        }

        return true;
    }

    private async Task TickOnceAsync(double dtSeconds)
    {
        var data = await sensorsController.GetDataAsync().ConfigureAwait(false);

        var readings = new CoolModeReadings(
            data.CPU.Temperature,
            data.GPU.Temperature,
            data.CPU.Utilization,
            data.GPU.Utilization);

        // Ignore obviously invalid samples (sensors return -1 when unavailable).
        if (readings.CpuTemperature < 0 && readings.GpuTemperature < 0)
            return;

        // Complete the previous tick's training row with this tick's temperatures as its result.
        if (settings.Store.LoggingEnabled && _pendingReadings is { } pending)
            logger.Append(new CoolModeSample(pending, _pendingActuators, readings.CpuTemperature, readings.GpuTemperature));

        // The policy sees smoothed, trend-anticipated temperatures (never below the raw reading).
        var effective = _effectiveConfig.LookaheadSeconds > 0
            ? _filter.Update(readings, dtSeconds, _effectiveConfig.LookaheadSeconds)
            : readings;

        var previous = _current;
        var next = policy.Decide(effective, _current, _effectiveConfig);

        // Pace fan changes: hold a new fan level for a few ticks so RPM can ramp and the airflow can
        // actually start cooling before we move it again. Power limits are not paced.
        if (next.FanLevel != _current.FanLevel && _ticksSinceFanChange < FanDwellTicks)
            next = next with { FanLevel = _current.FanLevel };

        // Ramp-down hysteresis: only lower the fan after several consecutive ticks agree. Fans going
        // up stay immediate; this just stops the audible up/down hunting around the target.
        if (next.FanLevel < _current.FanLevel)
        {
            _coolTicks++;
            if (_coolTicks < Math.Max(1, _effectiveConfig.FanDownHoldTicks))
                next = next with { FanLevel = _current.FanLevel };
            else
                _coolTicks = 0;
        }
        else
        {
            _coolTicks = 0;
        }

        var fanChanged = next.FanLevel != _current.FanLevel;

        if (next != _current)
        {
            await ApplyActuatorsAsync(next).ConfigureAwait(false);
            _current = next;
        }

        _ticksSinceFanChange = fanChanged ? 0 : _ticksSinceFanChange + 1;
        _pendingReadings = readings;
        _pendingActuators = next;
        Tick?.Invoke(this, next);

        var changed = next != previous;
        _status = _status with
        {
            State = CoolModeState.Running,
            Reason = string.Empty,
            Mode = settings.Store.Mode,
            TargetTemperature = _effectiveConfig.TargetTemperature,
            Readings = readings,
            EffectiveReadings = effective,
            CpuTrend = _filter.CpuSlope,
            GpuTrend = _filter.GpuSlope,
            Actuators = next,
            PowerCeilingPercent = _effectiveConfig.MaxPowerPercent,
            OnBattery = _onBattery,
            LastChangeAt = changed ? DateTime.Now : _status.LastChangeAt,
            LastChange = changed ? CoolModeStatus.Describe(previous, next) : _status.LastChange
        };
        StatusChanged?.Invoke(this, _status);
    }

    private void PublishStatus(CoolModeState state, string reason)
    {
        _status = state == CoolModeState.Off
            ? CoolModeStatus.Off with { Mode = settings.Store.Mode }
            : _status with
            {
                State = state,
                Reason = reason,
                Mode = settings.Store.Mode,
                TargetTemperature = _effectiveConfig.TargetTemperature,
                PowerCeilingPercent = _effectiveConfig.MaxPowerPercent,
                OnBattery = _onBattery,
                Actuators = state == CoolModeState.Running ? _current : _status.Actuators
            };
        StatusChanged?.Invoke(this, _status);
    }

    private Task ApplyActuatorsAsync(CoolModeActuators actuators) =>
        GodModeActuatorIo.ApplyAsync(
            godModeController, quantizer, _effectiveConfig.MinFanLevel, actuators,
            _effectiveConfig.CpuTemperatureLimit, _effectiveConfig.GpuTemperatureLimit,
            _effectiveConfig.MaxSafeCpuTemperatureLimit, _effectiveConfig.MaxSafeGpuTemperatureLimit);

    private async Task RestoreSnapshotAsync()
    {
        if (_snapshot is not { } snapshot)
            return;

        await godModeController.SetStateAsync(snapshot).ConfigureAwait(false);

        // Only push to hardware while Custom mode is active; otherwise the stored preset is simply
        // restored and takes effect the next time Custom is selected.
        if (await _environment.IsCustomModeActiveAsync().ConfigureAwait(false))
            await godModeController.ApplyStateAsync().ConfigureAwait(false);

        _snapshot = null;
    }

    /// <summary>Lower (never raise) the preset's power to the active ceiling, e.g. the battery cap.</summary>
    private CoolModeActuators CapToCeiling(CoolModeActuators a)
    {
        var ceiling = CoolModeMath.PowerCeiling(_effectiveConfig);
        return a with
        {
            CpuPowerLimitPercent = Math.Min(a.CpuPowerLimitPercent, ceiling),
            GpuPowerLimitPercent = Math.Min(a.GpuPowerLimitPercent, ceiling)
        };
    }

    private CoolModeActuators ReadActuators(GodModeState state) =>
        GodModeActuatorIo.ReadActuators(state, _effectiveConfig.MinFanLevel, _effectiveConfig.MaxFanLevel);
}

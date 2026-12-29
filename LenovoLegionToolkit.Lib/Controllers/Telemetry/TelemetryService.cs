using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Controllers.GodMode;
using LenovoLegionToolkit.Lib.Controllers.Profiles;
using LenovoLegionToolkit.Lib.Controllers.Sensors;
using LenovoLegionToolkit.Lib.Features;
using LenovoLegionToolkit.Lib.System;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Lib.Controllers.Telemetry;

[Flags]
public enum TelemetrySources
{
    None = 0,
    Sensors = 1,
    Battery = 2,
    PowerLimits = 4,
    Memory = 8,
    All = Sensors | Battery | PowerLimits | Memory
}

/// <summary>One coherent sample of every stat source. Null members = source not polled or unavailable.</summary>
public sealed record TelemetrySnapshot
{
    public static readonly TelemetrySnapshot Empty = new();

    public DateTime Timestamp { get; init; }

    public SensorsData? Sensors { get; init; }
    public bool SensorsSupported { get; init; } = true;

    public BatteryInformation? Battery { get; init; }
    public PowerAdapterStatus? Adapter { get; init; }
    public bool OnBattery => Adapter == PowerAdapterStatus.Disconnected;

    /// <summary>Instant battery power in watts. Negative = discharging, positive = charging.</summary>
    public double? BatteryWatts { get; init; }
    public double? BatteryWattsAvg1Min { get; init; }
    public double? BatteryWattsAvg5Min { get; init; }

    /// <summary>Runtime left at the 1-minute average draw (more stable than Windows' instant estimate).</summary>
    public TimeSpan? RuntimeAtAverage { get; init; }

    public PowerModeState? PowerMode { get; init; }

    /// <summary>Configured CPU/GPU limits for the current mode (Custom preset or the firmware's mode defaults).</summary>
    public PowerLimitSummary Limits { get; init; } = PowerLimitSummary.Empty;

    /// <summary>True when the limits shown are the battery-capped Custom limits.</summary>
    public bool LimitsBatteryCapped { get; init; }

    public string? ProfileName { get; init; }

    public int? MemoryUsedPercent { get; init; }
    public double? MemoryUsedGb { get; init; }
    public double? MemoryTotalGb { get; init; }

    /// <summary>"Keep cool" level in effect. Off outside Custom mode, where it does nothing.</summary>
    public CoolingLevel Cooling { get; init; }
}

/// <summary>
/// The single poller behind every live stat in the app (dashboard, battery page, overlay). Consumers
/// subscribe with the sources they need and how often; the service runs one loop at the fastest
/// requested interval, polls only the requested sources, reads slow sources (power limits, mode) on a
/// ~10 s cadence, and stops completely when nobody is subscribed - so a hidden page or a closed overlay
/// costs nothing.
/// </summary>
public class TelemetryService(
    ISensorsController sensorsController,
    PowerModeFeature powerModeFeature,
    GodModeController godModeController,
    PowerProfileController powerProfileController,
    BatteryTdpGuard batteryTdpGuard)
{
    private static readonly TimeSpan SlowSourceInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MinInterval = TimeSpan.FromMilliseconds(500);

    private readonly object _sync = new();
    private readonly List<Subscription> _subscriptions = [];
    private readonly PowerHistory _batteryHistory = new(TimeSpan.FromMinutes(15));

    private CancellationTokenSource? _cts;
    private Task? _loop;
    private CancellationTokenSource _wake = new();
    private DateTime _lastSlowRead = DateTime.MinValue;
    private bool? _sensorsSupported;
    private bool _sensorsPrepared;
    private Dictionary<PowerModeState, GodModeDefaults>? _modeDefaults;
    private PowerModeState? _powerMode;
    private PowerLimitSummary _limits = PowerLimitSummary.Empty;
    private bool _limitsCapped;
    private bool _forceSlowRead = true;

    public TelemetrySnapshot Latest { get; private set; } = TelemetrySnapshot.Empty;

    public PowerHistory BatteryHistory => _batteryHistory;

    /// <summary>Replaces every hardware read. Used to render the UI with sample values.</summary>
    public Func<TelemetrySnapshot>? SampleOverride { get; set; }

    public event EventHandler<TelemetrySnapshot>? Updated;

    /// <summary>Start receiving <see cref="Updated"/> at roughly <paramref name="interval"/>. Dispose to stop.</summary>
    public IDisposable Subscribe(TimeSpan interval, TelemetrySources sources)
    {
        var subscription = new Subscription(this, interval < MinInterval ? MinInterval : interval, sources);
        lock (_sync)
        {
            _subscriptions.Add(subscription);
            _forceSlowRead = true;
            EnsureLoop();

            // A new (possibly faster) subscriber must not wait out a long sleep started for a slow one.
            _wake.Cancel();
        }
        return subscription;
    }

    /// <summary>Ask for the slow sources (limits, mode, profile) to be re-read on the next tick.</summary>
    public void InvalidateSlowSources() => _forceSlowRead = true;

    private void Unsubscribe(Subscription subscription)
    {
        lock (_sync)
        {
            _subscriptions.Remove(subscription);
            if (_subscriptions.Count == 0)
            {
                _cts?.Cancel();
                _cts = null;
                _loop = null;
            }
        }
    }

    private void EnsureLoop()
    {
        if (_loop is { IsCompleted: false })
            return;

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loop = Task.Run(() => LoopAsync(token), token);
    }

    private (TimeSpan interval, TelemetrySources sources) Demand()
    {
        lock (_sync)
        {
            if (_subscriptions.Count == 0)
                return (TimeSpan.FromSeconds(1), TelemetrySources.None);

            var interval = _subscriptions.Min(s => s.Interval);
            var sources = _subscriptions.Aggregate(TelemetrySources.None, (acc, s) => acc | s.Sources);
            return (interval, sources);
        }
    }

    private async Task LoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var (interval, sources) = Demand();
            if (sources == TelemetrySources.None)
                return;

            try
            {
                var snapshot = await SampleAsync(sources).ConfigureAwait(false);
                Latest = snapshot;
                Updated?.Invoke(this, snapshot);
            }
            catch (Exception ex)
            {
                if (Log.Instance.IsTraceEnabled)
                    Log.Instance.Trace($"Telemetry sample failed.", ex);
            }

            CancellationTokenSource wake;
            var woke = false;
            lock (_sync)
            {
                if (_wake.IsCancellationRequested)
                {
                    // Someone subscribed while we were sampling: sample again right away.
                    _wake.Dispose();
                    _wake = new CancellationTokenSource();
                    woke = true;
                }
                wake = _wake;
            }

            if (woke)
                continue;

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, wake.Token);
            try
            {
                await Task.Delay(interval, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                // Woken early by a new subscriber: sample again now with the new demand.
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task<TelemetrySnapshot> SampleAsync(TelemetrySources sources)
    {
        if (SampleOverride is { } sample)
            return sample();

        var now = DateTime.Now;
        var snapshot = new TelemetrySnapshot { Timestamp = now };

        if (sources.HasFlag(TelemetrySources.Sensors))
        {
            _sensorsSupported ??= await SafeAsync(sensorsController.IsSupportedAsync, false).ConfigureAwait(false);
            if (_sensorsSupported == true)
            {
                if (!_sensorsPrepared)
                {
                    await sensorsController.PrepareAsync().ConfigureAwait(false);
                    _sensorsPrepared = true;
                }

                snapshot = snapshot with { Sensors = await sensorsController.GetDataAsync().ConfigureAwait(false) };
            }
            else
            {
                snapshot = snapshot with { SensorsSupported = false };
            }
        }

        if (sources.HasFlag(TelemetrySources.Battery))
        {
            var battery = Battery.GetBatteryInformation();
            var adapter = await Power.IsPowerAdapterConnectedAsync().ConfigureAwait(false);
            var watts = battery.DischargeRate / 1000.0;
            _batteryHistory.Add(now, watts);

            var avg1 = _batteryHistory.Average(TimeSpan.FromMinutes(1), now);
            var avg5 = _batteryHistory.Average(TimeSpan.FromMinutes(5), now);
            var runtime = adapter == PowerAdapterStatus.Disconnected
                ? PowerHistory.EstimateRuntime(battery.EstimateChargeRemaining / 1000.0, avg1)
                : null;

            snapshot = snapshot with
            {
                Battery = battery,
                Adapter = adapter,
                BatteryWatts = watts,
                BatteryWattsAvg1Min = avg1,
                BatteryWattsAvg5Min = avg5,
                RuntimeAtAverage = runtime
            };
        }

        if (sources.HasFlag(TelemetrySources.PowerLimits))
        {
            if (_forceSlowRead || now - _lastSlowRead >= SlowSourceInterval)
            {
                _forceSlowRead = false;
                _lastSlowRead = now;
                await ReadSlowSourcesAsync().ConfigureAwait(false);
            }

            snapshot = snapshot with
            {
                PowerMode = _powerMode,
                Limits = _limits,
                LimitsBatteryCapped = _limitsCapped,
                Cooling = _powerMode == PowerModeState.GodMode ? batteryTdpGuard.Cooling : CoolingLevel.Off,
                ProfileName = powerProfileController.ActiveProfile?.Name
            };
        }

        if (sources.HasFlag(TelemetrySources.Memory) && ReadMemory() is { } memory)
        {
            snapshot = snapshot with
            {
                MemoryUsedPercent = memory.percent,
                MemoryUsedGb = memory.usedGb,
                MemoryTotalGb = memory.totalGb
            };
        }

        return snapshot;
    }

    private async Task ReadSlowSourcesAsync()
    {
        try
        {
            if (!await powerModeFeature.IsSupportedAsync().ConfigureAwait(false))
                return;

            _powerMode = await powerModeFeature.GetStateAsync().ConfigureAwait(false);

            if (_powerMode == PowerModeState.GodMode)
            {
                var state = await godModeController.GetStateAsync().ConfigureAwait(false);
                if (state.Presets.TryGetValue(state.ActivePresetId, out var preset))
                {
                    _limitsCapped = await batteryTdpGuard.ShouldCapAsync().ConfigureAwait(false);
                    _limits = BatteryTdpLimiter.Summarize(batteryTdpGuard.Preview(preset, _limitsCapped));
                }
            }
            else if (_powerMode is { } mode)
            {
                _limitsCapped = false;
                _modeDefaults ??= await godModeController.GetDefaultsInOtherPowerModesAsync().ConfigureAwait(false);
                _limits = _modeDefaults.TryGetValue(mode, out var defaults)
                    ? new PowerLimitSummary(defaults.CPULongTermPowerLimit, defaults.CPUShortTermPowerLimit, defaults.GPUConfigurableTGP, null, null)
                    : PowerLimitSummary.Empty;
            }
        }
        catch (Exception ex)
        {
            _limits = PowerLimitSummary.Empty;
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Telemetry power-limit read failed.", ex);
        }
    }

    private static async Task<T> SafeAsync<T>(Func<Task<T>> func, T fallback)
    {
        try
        {
            return await func().ConfigureAwait(false);
        }
        catch
        {
            return fallback;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    private static (int percent, double usedGb, double totalGb)? ReadMemory()
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref status) || status.ullTotalPhys == 0)
            return null;

        const double gb = 1024.0 * 1024 * 1024;
        var total = status.ullTotalPhys / gb;
        var used = (status.ullTotalPhys - status.ullAvailPhys) / gb;
        return ((int)status.dwMemoryLoad, used, total);
    }

    private sealed class Subscription(TelemetryService owner, TimeSpan interval, TelemetrySources sources) : IDisposable
    {
        private int _disposed;

        public TimeSpan Interval { get; } = interval;
        public TelemetrySources Sources { get; } = sources;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.Unsubscribe(this);
        }
    }
}

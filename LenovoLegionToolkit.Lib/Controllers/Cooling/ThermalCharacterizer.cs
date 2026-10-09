using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Controllers.GodMode;
using LenovoLegionToolkit.Lib.Controllers.Sensors;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.Lib.Utils;
using NeoSmart.AsyncLock;
using Newtonsoft.Json;

namespace LenovoLegionToolkit.Lib.Controllers.Cooling;

/// <summary>Knobs for a characterization sweep. Defaults trade ~10-15 min/pass for a solid fit.</summary>
public sealed record ThermalCharacterizationConfig
{
    /// <summary>Power-limit percentages swept at each fan level.</summary>
    public int[] PowerLevels { get; init; } = [100, 75, 55];

    /// <summary>Fan levels swept (clamped to the quantizer's real levels).</summary>
    public int[] FanLevels { get; init; } = [3, 5, 8];

    /// <summary>Quiet floor the fan curve starts from in each applied table.</summary>
    public int IdleFanLevel { get; init; } = 2;

    /// <summary>Power the non-target die is held at during a pass (anchors its idle plane).</summary>
    public int BaselinePower { get; init; } = 100;

    public TimeSpan SettleTime { get; init; } = TimeSpan.FromSeconds(45);
    public TimeSpan MinimumSettleTime { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan SampleInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Consecutive within-tolerance reads that count as thermally settled.</summary>
    public int StableReadings { get; init; } = 4;
    public int StableToleranceC { get; init; } = 2;

    public int LoadUtilizationThreshold { get; init; } = 30;
    public int ClockCollapseThresholdMhz { get; init; } = 200;

    /// <summary>How long to wait for the benchmark to finish init/scene-load and actually load the die
    /// before measuring the first point of a pass. Bounded so a load that never ramps still fails fast.</summary>
    public TimeSpan LoadWarmupTimeout { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>Core clock below this fraction of max while loaded counts as throttling.</summary>
    public int ThrottleClockDropPercent { get; init; } = 15;

    /// <summary>Total operating points in a full run (both CPU and GPU passes).</summary>
    public int EstimatePointCount()
    {
        var fans = FanLevels.Length == 0 ? 1 : new HashSet<int>(FanLevels).Count;
        var powers = Math.Max(1, PowerLevels.Length);
        return 2 * fans * powers;
    }

    /// <summary>Rough wall-clock estimate for a full run (settle dominates each point).</summary>
    public TimeSpan EstimateDuration() => EstimatePointCount() * SettleTime;
}

public readonly record struct ThermalCharacterizationProgress(
    int Completed,
    int Total,
    CharacterizationLoadTarget Target,
    int FanLevel,
    int FanLevelCount,
    int PowerPercent,
    int CpuTemperature,
    int GpuTemperature);

/// <summary>
/// Learns the machine's thermal curve by sweeping power-limit and fan-level settings under a sustained
/// load, waiting for each operating point to settle, and recording the steady die temperatures (and
/// whether the die throttled). It fits a <see cref="ThermalModel"/> from the samples and writes
/// <c>thermal_profile.json</c>, which the <see cref="ThermalAwareCoolModePolicy"/> then uses to keep the
/// machine just below throttling.
///
/// Safety mirrors cool mode: it only ever moves power within the GodMode-configurable range and raises
/// fans; the active preset is snapshotted on start and restored on stop/fault. Requires Custom (GodMode)
/// power mode for the writes to take effect.
/// </summary>
public class ThermalCharacterizer(
    ISensorsController sensorsController,
    IGodModeController godModeController,
    FanQuantizer quantizer,
    ThermalAwareCoolModePolicy policy,
    ThermalCharacterizationSettings settings)
{
    private readonly ThermalCharacterizationConfig _config = new();
    private readonly AsyncLock _lock = new();

    /// <summary>Where the fitted profile is written. Defaults to AppData; overridable for tests.</summary>
    public string ProfilePath { get; set; } = ThermalAwareCoolModePolicy.DefaultProfilePath;

    /// <summary>Raw sweep samples are dumped here on real runs for offline fitting/inspection.</summary>
    public string SamplesCsvPath { get; set; } = Path.Combine(Folders.AppData, "thermal_samples.csv");

    /// <summary>
    /// Durable copy of the pre-calibration GodMode state. It is removed only after the state has
    /// been successfully restored, allowing the next app launch to recover from a crash or reboot.
    /// </summary>
    public string RecoverySnapshotPath { get; set; } = Path.Combine(Folders.AppData, "thermal_characterization_snapshot.json");

    private CancellationTokenSource? _cts;
    private Task? _run;
    private volatile bool _running;
    private ICharacterizationLoad _load = new NoCharacterizationLoad();

    public event EventHandler<ThermalCharacterizationProgress>? Progress;
    public event EventHandler<ThermalModel>? Completed;
    public event EventHandler<string>? Failed;

    // Backed by an explicit flag (not the task's completion) so it is already false by the time the
    // Completed/Failed events fire from the end of the run - otherwise the UI sees "still running".
    public bool IsRunning => _running;

    /// <summary>Number of operating points a full run will sample (for progress/ETA UI).</summary>
    public int EstimatedPointCount => _config.EstimatePointCount();

    /// <summary>Rough wall-clock estimate of a full run (for showing "~N min" before starting).</summary>
    public TimeSpan EstimatedDuration => _config.EstimateDuration();

    /// <summary>Start a background sweep with the given sustained load (e.g. <see cref="CinebenchLoad"/>).</summary>
    public async Task StartAsync(ICharacterizationLoad load)
    {
        using (await _lock.LockAsync().ConfigureAwait(false))
        {
            if (IsRunning)
                return;

            _load = load;
            _cts = new CancellationTokenSource();
            _run = Task.Run(() => RunAsync(_cts.Token, fast: false, validateLoad: true));
        }
    }

    public async Task StopAsync()
    {
        Task? run;
        using (await _lock.LockAsync().ConfigureAwait(false))
        {
            if (_cts is null)
                return;
            await _cts.CancelAsync().ConfigureAwait(false);
            run = _run;
        }

        if (run is not null)
        {
            try { await run.ConfigureAwait(false); } catch (OperationCanceledException) { /* expected */ }
        }

        using (await _lock.LockAsync().ConfigureAwait(false))
        {
            _cts?.Dispose();
            _cts = null;
            _run = null;
        }
    }

    /// <summary>
    /// Headless self-check: runs the full sweep with no settle/sample delays against the injected
    /// fakes and the supplied (or no-op) load, then returns the fitted model. Used by the tests.
    /// </summary>
    public Task<ThermalModel> DryRunAsync(
        ICharacterizationLoad? load = null,
        CancellationToken token = default,
        bool validateLoad = false)
    {
        _load = load ?? new NoCharacterizationLoad();
        return RunAsync(token, fast: true, validateLoad);
    }

    /// <summary>Restores a calibration snapshot left by an interrupted process, if one exists.</summary>
    public async Task<bool> RecoverIfNeededAsync()
    {
        if (!File.Exists(RecoverySnapshotPath))
        {
            if (settings.Store.InProgress)
            {
                settings.Store.InProgress = false;
                settings.Store.LastRunUtc = DateTime.UtcNow;
                settings.Store.LastRunSucceeded = false;
                settings.Store.LastError = "Calibration was interrupted, but no recovery snapshot was available.";
                settings.SynchronizeStore();
            }
            return false;
        }

        try
        {
            var snapshot = JsonConvert.DeserializeObject<GodModeState>(File.ReadAllText(RecoverySnapshotPath));
            await godModeController.SetStateAsync(snapshot).ConfigureAwait(false);
            await godModeController.ApplyStateAsync().ConfigureAwait(false);
            File.Delete(RecoverySnapshotPath);

            settings.Store.InProgress = false;
            settings.Store.LastRunUtc = DateTime.UtcNow;
            settings.Store.LastRunSucceeded = false;
            settings.Store.LastError = "Calibration was interrupted; the original GodMode preset was restored on startup.";
            settings.SynchronizeStore();
            return true;
        }
        catch (Exception ex)
        {
            settings.Store.InProgress = true;
            settings.Store.LastRunSucceeded = false;
            settings.Store.LastError = $"Calibration recovery failed: {ex.Message}";
            settings.SynchronizeStore();
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Failed to recover interrupted thermal characterization.", ex);
            return false;
        }
    }

    private async Task<ThermalModel> RunAsync(CancellationToken token, bool fast, bool validateLoad)
    {
        _running = true;
        var fanLevels = ClampFanLevels(_config.FanLevels);
        var sweep = BuildSweep(fanLevels, _config.PowerLevels);
        var total = 2 * sweep.Count;
        var done = 0;

        var snapshot = await godModeController.GetStateAsync().ConfigureAwait(false);
        WriteRecoverySnapshot(snapshot);
        SetInProgress(true);
        settings.Store.LastRunUtc = DateTime.UtcNow;
        settings.Store.LastSampleCount = 0;
        settings.Store.LastRunSucceeded = false;
        settings.Store.LastError = null;
        settings.SynchronizeStore();
        var samples = new List<ThermalSample>(total);
        var model = new ThermalModel();
        var completedNormally = false;
        string? failure = null;

        try
        {
            foreach (var target in new[] { CharacterizationLoadTarget.Cpu, CharacterizationLoadTarget.Gpu })
            {
                await _load.StartAsync(target, token).ConfigureAwait(false);

                // Wait out the benchmark's warm-up / scene init so the first point is measured under real
                // load, not while the die is still idle. Bounded; the per-point util gate and validateLoad
                // check handle a load that never actually ramps.
                if (!fast && _load.IsAvailable)
                    await WaitForLoadAsync(target, token).ConfigureAwait(false);

                var peakTargetUtilization = 0;
                var consecutiveLowUtilizationPoints = 0;

                foreach (var (fan, power) in sweep)
                {
                    token.ThrowIfCancellationRequested();

                    var actuators = target == CharacterizationLoadTarget.Cpu
                        ? new CoolModeActuators(fan, power, _config.BaselinePower)
                        : new CoolModeActuators(fan, _config.BaselinePower, power);

                    // Flat measurement table (no safety escalation) so the swept fan level is realized at
                    // temperature; calibration is supervised and the EC temperature throttle still bounds it.
                    await GodModeActuatorIo.ApplyAsync(godModeController, quantizer, _config.IdleFanLevel, actuators,
                        fanSafetyBackstop: false).ConfigureAwait(false);

                    var sample = await SettleAndSampleAsync(actuators, target, fast, token).ConfigureAwait(false);
                    samples.Add(sample);
                    peakTargetUtilization = Math.Max(peakTargetUtilization,
                        target == CharacterizationLoadTarget.Cpu ? sample.CpuUtilization : sample.GpuUtilization);

                    done++;
                    if (!fast)
                    {
                        settings.Store.LastSampleCount = samples.Count;
                        settings.SynchronizeStore();
                    }
                    Progress?.Invoke(this, new ThermalCharacterizationProgress(
                        done, total, target, fan, quantizer.LevelCount, power, sample.CpuTemperature, sample.GpuTemperature));

                    // Give a real benchmark one warm-up point, then abort early if it still is not
                    // loading the selected die. This catches unsupported Cinebench GPU tests and bad
                    // command lines in about a minute instead of producing an entire bogus sweep.
                    if (validateLoad && _load.IsAvailable)
                    {
                        var utilization = target == CharacterizationLoadTarget.Cpu
                            ? sample.CpuUtilization
                            : sample.GpuUtilization;
                        consecutiveLowUtilizationPoints = utilization < _config.LoadUtilizationThreshold
                            ? consecutiveLowUtilizationPoints + 1
                            : 0;

                        if (consecutiveLowUtilizationPoints >= 2)
                        {
                            throw new InvalidOperationException(
                                $"The {target.ToString().ToUpperInvariant()} workload stayed below {_config.LoadUtilizationThreshold}% utilization " +
                                "for two settled points. The benchmark may not support this target on the current hardware.");
                        }
                    }
                }

                if (!fast && _load.IsAvailable && peakTargetUtilization < _config.LoadUtilizationThreshold)
                {
                    throw new InvalidOperationException(
                        $"The {target.ToString().ToUpperInvariant()} workload never reached {_config.LoadUtilizationThreshold}% utilization " +
                        $"(peak {peakTargetUtilization}%). Check the Cinebench command/path or provide a sustained load manually.");
                }

                RecordScore(target, _load.LastScore);
                await _load.StopAsync().ConfigureAwait(false);
            }

            if (!fast)
                WriteSamples(samples);

            model = ThermalModel.Fit(samples);
            if (model.IsValid)
            {
                WriteProfile(model);
                policy.Reload();
            }
            else if (Log.Instance.IsTraceEnabled)
            {
                Log.Instance.Trace($"Thermal characterization produced an unusable model ({samples.Count} samples).");
            }

            var invalidReason = model.IsValid
                ? null
                : CalibrationDiagnostics.Explain(samples)
                  ?? "The fitted temperature curve was not physically valid. Let each point settle and verify that the selected CPU/GPU workload stays active.";
            RecordRun(samples.Count, model.IsValid, invalidReason);
            completedNormally = true;
        }
        catch (OperationCanceledException)
        {
            model = ThermalModel.Fit(samples); // partial, returned for inspection; not persisted
        }
        catch (Exception ex)
        {
            failure = ex.Message;
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Thermal characterization faulted.", ex);
            model = new ThermalModel();
            RecordRun(samples.Count, succeeded: false, failure);
        }
        finally
        {
            try { await _load.StopAsync().ConfigureAwait(false); } catch { /* best effort */ }
            var restored = await RestoreAsync(snapshot).ConfigureAwait(false);
            if (restored)
            {
                TryDeleteRecoverySnapshot();
                SetInProgress(false);
            }
            _running = false;
        }

        // Consumers may safely resume Cool Mode here: the calibration preset has already been restored.
        if (completedNormally)
            Completed?.Invoke(this, model);
        else if (failure is not null)
            Failed?.Invoke(this, failure);
        return model;
    }

    /// <summary>
    /// Block until the benchmark has finished warming up / initializing and the target die is actually
    /// loaded, or the warm-up timeout elapses (so a load that never ramps still proceeds and is then
    /// caught by the utilization checks). Idle dips after this are handled per-point by the settle gate.
    /// </summary>
    private async Task WaitForLoadAsync(CharacterizationLoadTarget target, CancellationToken token)
    {
        var interval = _config.SampleInterval > TimeSpan.Zero ? _config.SampleInterval : TimeSpan.FromSeconds(2);
        var waited = TimeSpan.Zero;

        while (waited < _config.LoadWarmupTimeout)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var data = await sensorsController.GetDataAsync().ConfigureAwait(false);
                if (TargetUtilization(data, target) >= _config.LoadUtilizationThreshold)
                    return;
            }
            catch { /* keep waiting until the timeout */ }

            await Task.Delay(interval, token).ConfigureAwait(false);
            waited += interval;
        }
    }

    private static int TargetUtilization(SensorsData data, CharacterizationLoadTarget target) =>
        target == CharacterizationLoadTarget.Cpu ? data.CPU.Utilization : data.GPU.Utilization;

    private async Task<ThermalSample> SettleAndSampleAsync(CoolModeActuators actuators, CharacterizationLoadTarget target, bool fast, CancellationToken token)
    {
        var interval = fast ? TimeSpan.Zero : _config.SampleInterval;
        var maxReads = fast
            ? _config.StableReadings
            : Math.Max(_config.StableReadings, (int)(_config.SettleTime.TotalSeconds / Math.Max(1, interval.TotalSeconds)));
        var minReads = fast
            ? 0
            : Math.Min(maxReads, (int)Math.Ceiling(_config.MinimumSettleTime.TotalSeconds / Math.Max(1, interval.TotalSeconds)));

        // With a real benchmark, only count a reading toward "settled" while the die is actually loaded.
        // If utilization drops - the benchmark relaunched/finished, or a scene is re-initializing - reset
        // the stability counter so we never record a temperature taken during an idle dip.
        var gateOnLoad = _load.IsAvailable;

        var last = SensorsData.Empty;
        var prevHot = int.MinValue;
        var stable = 0;

        for (var i = 0; i < maxReads; i++)
        {
            if (interval > TimeSpan.Zero)
                await Task.Delay(interval, token).ConfigureAwait(false);

            last = await sensorsController.GetDataAsync().ConfigureAwait(false);
            var hot = Math.Max(last.CPU.Temperature, last.GPU.Temperature);
            var loaded = !gateOnLoad || TargetUtilization(last, target) >= _config.LoadUtilizationThreshold;

            if (loaded && Math.Abs(hot - prevHot) <= _config.StableToleranceC)
                stable++;
            else
                stable = 0;
            prevHot = hot;

            // Sensor values can repeat before the heatsink has reacted. Never treat those first few
            // repeats as steady state; require a real heat-soak window before the stability shortcut.
            if (i + 1 >= minReads && stable >= _config.StableReadings)
                break;
        }

        return new ThermalSample(
            actuators.CpuPowerLimitPercent,
            actuators.GpuPowerLimitPercent,
            actuators.FanLevel,
            last.CPU.Utilization,
            last.GPU.Utilization,
            last.CPU.Temperature,
            last.GPU.Temperature,
            IsThrottling(last.CPU),
            IsThrottling(last.GPU));
    }

    private bool IsThrottling(SensorData die)
    {
        if (die.Utilization < _config.LoadUtilizationThreshold || die.CoreClock <= 0)
            return false;
        if (die.CoreClock < _config.ClockCollapseThresholdMhz)
            return true;
        if (die.MaxCoreClock <= 0)
            return false;
        return die.CoreClock < die.MaxCoreClock * (100 - _config.ThrottleClockDropPercent) / 100;
    }

    private int[] ClampFanLevels(int[] levels)
    {
        var set = new SortedSet<int>();
        foreach (var l in levels)
            set.Add(Math.Clamp(l, 1, quantizer.LevelCount));
        return [.. set];
    }

    /// <summary>
    /// Interleave fan and power points so elapsed heat-soak time is not correlated with either input.
    /// For each power level every fan appears exactly once, but adjacent points move both controls.
    /// </summary>
    private static List<(int fan, int power)> BuildSweep(int[] fans, int[] powers)
    {
        var points = new List<(int fan, int power)>(fans.Length * powers.Length);
        for (var round = 0; round < fans.Length; round++)
        for (var powerIndex = 0; powerIndex < powers.Length; powerIndex++)
        {
            var fanIndex = (powerIndex + round) % fans.Length;
            points.Add((fans[fanIndex], powers[powerIndex]));
        }
        return points;
    }

    /// <summary>CSV header for the raw thermal samples (consumed by tools/fit_thermal_profile.py).</summary>
    public const string SamplesCsvHeader = "cpuPower,gpuPower,fan,cpuUtil,gpuUtil,cpuTemp,gpuTemp,cpuThrottle,gpuThrottle";

    private void WriteSamples(IReadOnlyList<ThermalSample> samples)
    {
        try
        {
            using var writer = new StreamWriter(SamplesCsvPath, append: false);
            writer.WriteLine(SamplesCsvHeader);
            foreach (var s in samples)
                writer.WriteLine($"{s.CpuPowerPercent},{s.GpuPowerPercent},{s.FanLevel},{s.CpuUtilization}," +
                                 $"{s.GpuUtilization},{s.CpuTemperature},{s.GpuTemperature}," +
                                 $"{(s.CpuThrottling ? 1 : 0)},{(s.GpuThrottling ? 1 : 0)}");
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Failed to write thermal samples CSV.", ex);
        }
    }

    private void WriteProfile(ThermalModel model)
    {
        try
        {
            File.WriteAllText(ProfilePath, JsonConvert.SerializeObject(model, Formatting.Indented));
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Failed to write thermal profile.", ex);
        }
    }

    private async Task<bool> RestoreAsync(GodModeState snapshot)
    {
        try
        {
            await godModeController.SetStateAsync(snapshot).ConfigureAwait(false);
            await godModeController.ApplyStateAsync().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Failed to restore preset after characterization.", ex);
            return false;
        }
    }

    private void WriteRecoverySnapshot(GodModeState snapshot)
    {
        var directory = Path.GetDirectoryName(RecoverySnapshotPath);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);
        File.WriteAllText(RecoverySnapshotPath, JsonConvert.SerializeObject(snapshot, Formatting.Indented));
    }

    private void TryDeleteRecoverySnapshot()
    {
        try
        {
            if (File.Exists(RecoverySnapshotPath))
                File.Delete(RecoverySnapshotPath);
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Failed to remove thermal characterization recovery snapshot.", ex);
        }
    }

    private void SetInProgress(bool inProgress)
    {
        settings.Store.InProgress = inProgress;
        settings.SynchronizeStore();
    }

    private void RecordScore(CharacterizationLoadTarget target, int? score)
    {
        if (score is not { } value || value <= 0)
            return;
        if (target == CharacterizationLoadTarget.Cpu)
            settings.Store.LastCpuScore = value;
        else
            settings.Store.LastGpuScore = value;
        settings.SynchronizeStore();
    }

    private void RecordRun(int sampleCount, bool succeeded, string? error)
    {
        settings.Store.LastRunUtc = DateTime.UtcNow;
        settings.Store.LastSampleCount = sampleCount;
        settings.Store.LastRunSucceeded = succeeded;
        settings.Store.LastError = error;
        settings.SynchronizeStore();
    }
}

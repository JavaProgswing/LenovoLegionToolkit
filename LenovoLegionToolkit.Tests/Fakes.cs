using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers;
using LenovoLegionToolkit.Lib.Controllers.AutoOverclock;
using LenovoLegionToolkit.Lib.Controllers.Cooling;
using LenovoLegionToolkit.Lib.Controllers.GodMode;
using LenovoLegionToolkit.Lib.Controllers.Sensors;

namespace LenovoLegionToolkit.Tests;

/// <summary>Returns a scripted sequence of sensor snapshots, repeating the last one.</summary>
internal sealed class FakeSensorsController(IReadOnlyList<SensorsData> sequence) : ISensorsController
{
    private int _index;

    public Task<bool> IsSupportedAsync() => Task.FromResult(true);
    public Task PrepareAsync() => Task.CompletedTask;

    public Task<SensorsData> GetDataAsync()
    {
        var data = sequence[Math.Min(_index, sequence.Count - 1)];
        _index++;
        return Task.FromResult(data);
    }

    public Task<(int cpuFanSpeed, int gpuFanSpeed)> GetFanSpeedsAsync() => Task.FromResult((0, 0));
}

/// <summary>In-memory GodMode controller; records how often state was applied.</summary>
internal sealed class FakeGodModeController : IGodModeController
{
    private GodModeState _state;

    public GodModeState State => _state;

    public int ApplyCount { get; private set; }
    public int SetStateCount { get; private set; }

    /// <summary>Every CPU/GPU temperature-limit value written, in order (for verifying only-lower behavior).</summary>
    public List<int?> AppliedCpuTempLimits { get; } = [];
    public List<int?> AppliedGpuTempLimits { get; } = [];

    public event EventHandler<Guid>? PresetChanged;

    public FakeGodModeController()
    {
        var id = Guid.NewGuid();
        var preset = new GodModePreset
        {
            Name = "Test",
            CPULongTermPowerLimit = new StepperValue(80, 40, 100, 5, [], null),
            GPUConfigurableTGP = new StepperValue(100, 60, 130, 5, [], null),
            CPUTemperatureLimit = new StepperValue(97, 70, 100, 1, [], null),
            GPUTemperatureLimit = new StepperValue(87, 70, 90, 1, [], null),
            FanTableInfo = new FanTableInfo([], new FanTable([1, 1, 2, 2, 3, 3, 4, 4, 5, 5])),
            FanFullSpeed = false
        };
        _state = new GodModeState
        {
            ActivePresetId = id,
            Presets = new ReadOnlyDictionary<Guid, GodModePreset>(new Dictionary<Guid, GodModePreset> { [id] = preset })
        };
    }

    public Task<bool> NeedsVantageDisabledAsync() => Task.FromResult(false);
    public Task<bool> NeedsLegionZoneDisabledAsync() => Task.FromResult(false);
    public Task<Guid> GetActivePresetIdAsync() => Task.FromResult(_state.ActivePresetId);
    public Task<string?> GetActivePresetNameAsync() => Task.FromResult<string?>("Test");
    public Task<GodModeState> GetStateAsync() => Task.FromResult(_state);

    public Task SetStateAsync(GodModeState state)
    {
        _state = state;
        SetStateCount++;
        if (state.Presets.TryGetValue(state.ActivePresetId, out var p))
        {
            AppliedCpuTempLimits.Add(p.CPUTemperatureLimit?.Value);
            AppliedGpuTempLimits.Add(p.GPUTemperatureLimit?.Value);
        }
        return Task.CompletedTask;
    }

    public Task ApplyStateAsync()
    {
        ApplyCount++;
        PresetChanged?.Invoke(this, _state.ActivePresetId);
        return Task.CompletedTask;
    }

    public Task<FanTable> GetDefaultFanTableAsync() => Task.FromResult(new FanTable([1, 2, 3, 4, 5, 6, 7, 8, 9, 10]));
    public Task<FanTable> GetMinimumFanTableAsync() => Task.FromResult(new FanTable([1, 1, 1, 1, 1, 1, 1, 1, 1, 1]));
    public Task<Dictionary<PowerModeState, GodModeDefaults>> GetDefaultsInOtherPowerModesAsync() => Task.FromResult(new Dictionary<PowerModeState, GodModeDefaults>());
    public Task RestoreDefaultsInOtherPowerModeAsync(PowerModeState state) => Task.CompletedTask;
}

internal sealed class FakeCharacterizationLoad(bool available = true) : ICharacterizationLoad
{
    public bool IsAvailable { get; } = available;
    public int? LastScore { get; set; }
    public int StartCount { get; private set; }
    public int StopCount { get; private set; }

    public Task StartAsync(CharacterizationLoadTarget target, CancellationToken token)
    {
        StartCount++;
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        StopCount++;
        return Task.CompletedTask;
    }
}

/// <summary>Records applied offsets; reports stability via a predicate.</summary>
internal sealed class FakeGpuOverclockController : IGPUOverclockController
{
    public List<GPUOverclockInfo> Applied { get; } = [];

    public Task<bool> IsSupportedAsync() => Task.FromResult(true);

    public void SaveState(bool enabled, GPUOverclockInfo info) => Applied.Add(info);

    public Task ApplyStateAsync(bool force = false) => Task.CompletedTask;
}

/// <summary>Probe that is stable while the just-applied offset stays at/under a true max.</summary>
internal sealed class FakeStabilityProbe(FakeGpuOverclockController gpu, int trueMaxCore, int trueMaxMemory) : IGpuStabilityProbe
{
    public Task<OcProbeResult> ProbeAsync(TimeSpan dwell, CancellationToken token)
    {
        var last = gpu.Applied.Count > 0 ? gpu.Applied[^1] : GPUOverclockInfo.Zero;
        var ok = last.CoreDeltaMhz <= trueMaxCore && last.MemoryDeltaMhz <= trueMaxMemory;
        return Task.FromResult(ok ? OcProbeResult.Stable : OcProbeResult.Unstable);
    }
}

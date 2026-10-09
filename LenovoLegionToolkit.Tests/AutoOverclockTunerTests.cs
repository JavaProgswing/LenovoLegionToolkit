using LenovoLegionToolkit.Lib.Controllers.AutoOverclock;
using Xunit;

namespace LenovoLegionToolkit.Tests;

public class AutoOverclockTunerTests
{
    private static readonly OcTunerConfig Config = new();

    /// <summary>
    /// Drives the tuner with a simulated "true max stable" offset for core and
    /// memory: a probe is Stable iff the proposed offset is at or below the true max.
    /// Asserts the tuner converges and never applies an offset above the true max.
    /// </summary>
    private static OcTunerState RunToCompletion(int trueMaxCore, int trueMaxMemory, OcTunerConfig config)
    {
        var state = AutoOverclockTuner.Initial();
        var guard = 0;

        while (state.Phase != OcPhase.Done && guard++ < 10_000)
        {
            var probe = state.Phase switch
            {
                OcPhase.Core => state.CoreDeltaMhz <= trueMaxCore ? OcProbeResult.Stable : OcProbeResult.Unstable,
                OcPhase.Memory => state.MemoryDeltaMhz <= trueMaxMemory ? OcProbeResult.Stable : OcProbeResult.Unstable,
                _ => OcProbeResult.Stable
            };

            // Never let the tuner propose an offset beyond the ceiling.
            Assert.InRange(state.CoreDeltaMhz, 0, config.MaxCoreDeltaMhz);
            Assert.InRange(state.MemoryDeltaMhz, 0, config.MaxMemoryDeltaMhz);

            state = AutoOverclockTuner.Advance(state, probe, config);
        }

        return state;
    }

    [Fact]
    public void Converges_BelowTrueMax_WithBackoffMargin()
    {
        var result = RunToCompletion(trueMaxCore: 180, trueMaxMemory: 300, Config);

        Assert.Equal(OcPhase.Done, result.Phase);
        // Last stable core was 180 (steps of 15 land on it), 195 unstable => 180 - 30 = 150.
        Assert.Equal(150, result.CoreDeltaMhz);
        // Last stable memory was 300 (steps of 25 land on it), 325 unstable => 300 - 30 = 270.
        Assert.Equal(270, result.MemoryDeltaMhz);
    }

    [Fact]
    public void FinalOffsets_NeverExceedTrueMax()
    {
        var result = RunToCompletion(trueMaxCore: 97, trueMaxMemory: 140, Config);

        Assert.Equal(OcPhase.Done, result.Phase);
        Assert.True(result.CoreDeltaMhz <= 97);
        Assert.True(result.MemoryDeltaMhz <= 140);
    }

    [Fact]
    public void StopsAtCeiling_WhenHardwareIsStableThroughout()
    {
        var result = RunToCompletion(trueMaxCore: 100_000, trueMaxMemory: 100_000, Config);

        Assert.Equal(OcPhase.Done, result.Phase);
        Assert.Equal(Config.MaxCoreDeltaMhz, result.CoreDeltaMhz);
        Assert.Equal(Config.MaxMemoryDeltaMhz, result.MemoryDeltaMhz);
    }

    [Fact]
    public void CrashAtFirstStep_SettlesToZero()
    {
        // Crash immediately in core phase: last stable is 0 => settled 0.
        var state = AutoOverclockTuner.Initial();
        state = AutoOverclockTuner.Advance(state, OcProbeResult.Crashed, Config);

        Assert.Equal(OcPhase.Memory, state.Phase);
        Assert.Equal(0, state.CoreDeltaMhz);
    }

    [Fact]
    public void CrashIsTreatedLikeInstability_BacksOff()
    {
        var state = AutoOverclockTuner.Initial();
        // One stable step to 15, record last stable 0; another stable to 30, last stable 15...
        state = AutoOverclockTuner.Advance(state, OcProbeResult.Stable, Config); // core 15, lastStable 0
        state = AutoOverclockTuner.Advance(state, OcProbeResult.Stable, Config); // core 30, lastStable 15
        state = AutoOverclockTuner.Advance(state, OcProbeResult.Stable, Config); // core 45, lastStable 30
        state = AutoOverclockTuner.Advance(state, OcProbeResult.Crashed, Config); // crash => 30 - 30 = 0

        Assert.Equal(OcPhase.Memory, state.Phase);
        Assert.Equal(0, state.CoreDeltaMhz);
    }

    [Fact]
    public void Done_IsTerminal()
    {
        var done = new OcTunerState(OcPhase.Done, 100, 200, 100, 200);
        var after = AutoOverclockTuner.Advance(done, OcProbeResult.Unstable, Config);
        Assert.Equal(done, after);
    }
}

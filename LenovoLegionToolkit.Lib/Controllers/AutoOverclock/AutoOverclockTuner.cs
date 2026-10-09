using System;

namespace LenovoLegionToolkit.Lib.Controllers.AutoOverclock;

/// <summary>Outcome of a single stability probe at the current offsets.</summary>
public enum OcProbeResult
{
    /// <summary>Probe held the offset for the full dwell with no artifacts/errors.</summary>
    Stable,
    /// <summary>Probe reported instability (artifacts, error counters, TDR recovered).</summary>
    Unstable,
    /// <summary>Probe did not report back (e.g. the machine crashed/black-screened).</summary>
    Crashed
}

public enum OcPhase
{
    Core,
    Memory,
    Done
}

/// <summary>
/// Fully serializable tuner state. Persisted before every probe so a crash mid-probe
/// is recoverable: on restart the controller resumes from this state and feeds a
/// <see cref="OcProbeResult.Crashed"/> result, which backs the offset off to safety.
/// </summary>
public readonly record struct OcTunerState(
    OcPhase Phase,
    int CoreDeltaMhz,
    int MemoryDeltaMhz,
    int LastStableCoreDeltaMhz,
    int LastStableMemoryDeltaMhz);

public sealed record OcTunerConfig
{
    public int CoreStepMhz { get; init; } = 15;
    public int MemoryStepMhz { get; init; } = 25;

    /// <summary>Hard ceiling - matches <c>GPUOverclockController.GetMaxCoreDeltaMhz()</c>.</summary>
    public int MaxCoreDeltaMhz { get; init; } = 500;
    public int MaxMemoryDeltaMhz { get; init; } = 1500;

    /// <summary>Safety margin subtracted from the last stable offset when settling.</summary>
    public int BackoffMhz { get; init; } = 30;
}

/// <summary>
/// Pure state machine that decides the next GPU overclock offset to probe. It only
/// ever proposes offsets in [0, max], steps up while stable, and on the first
/// instability/crash settles to (last stable - backoff) before moving to the next
/// phase. It never proposes an offset above a level already known to be unstable.
/// All hardware interaction (applying offsets, running the probe, persisting state)
/// lives in the controller; this class is deterministic and unit tested.
/// </summary>
public static class AutoOverclockTuner
{
    public static OcTunerState Initial() => new(OcPhase.Core, 0, 0, 0, 0);

    public static OcTunerState Advance(OcTunerState state, OcProbeResult result, OcTunerConfig config)
    {
        switch (state.Phase)
        {
            case OcPhase.Core:
                return AdvanceCore(state, result, config);
            case OcPhase.Memory:
                return AdvanceMemory(state, result, config);
            case OcPhase.Done:
            default:
                return state;
        }
    }

    private static OcTunerState AdvanceCore(OcTunerState state, OcProbeResult result, OcTunerConfig config)
    {
        if (result == OcProbeResult.Stable)
        {
            var lastStable = state.CoreDeltaMhz;

            if (state.CoreDeltaMhz >= config.MaxCoreDeltaMhz)
            {
                // Ceiling probed and stable - keep it and move on.
                return state with
                {
                    Phase = OcPhase.Memory,
                    CoreDeltaMhz = lastStable,
                    LastStableCoreDeltaMhz = lastStable
                };
            }

            // Clamp the next probe to the ceiling so the max offset itself is tested
            // rather than skipped when the step doesn't divide evenly into the ceiling.
            var next = Math.Min(state.CoreDeltaMhz + config.CoreStepMhz, config.MaxCoreDeltaMhz);
            return state with { CoreDeltaMhz = next, LastStableCoreDeltaMhz = lastStable };
        }

        // Unstable or crashed: settle to last stable minus the safety margin, move on.
        var settled = Math.Max(0, state.LastStableCoreDeltaMhz - config.BackoffMhz);
        return state with
        {
            Phase = OcPhase.Memory,
            CoreDeltaMhz = settled,
            LastStableCoreDeltaMhz = settled
        };
    }

    private static OcTunerState AdvanceMemory(OcTunerState state, OcProbeResult result, OcTunerConfig config)
    {
        if (result == OcProbeResult.Stable)
        {
            var lastStable = state.MemoryDeltaMhz;

            if (state.MemoryDeltaMhz >= config.MaxMemoryDeltaMhz)
            {
                return state with
                {
                    Phase = OcPhase.Done,
                    MemoryDeltaMhz = lastStable,
                    LastStableMemoryDeltaMhz = lastStable
                };
            }

            var next = Math.Min(state.MemoryDeltaMhz + config.MemoryStepMhz, config.MaxMemoryDeltaMhz);
            return state with { MemoryDeltaMhz = next, LastStableMemoryDeltaMhz = lastStable };
        }

        var settled = Math.Max(0, state.LastStableMemoryDeltaMhz - config.BackoffMhz);
        return state with
        {
            Phase = OcPhase.Done,
            MemoryDeltaMhz = settled,
            LastStableMemoryDeltaMhz = settled
        };
    }
}

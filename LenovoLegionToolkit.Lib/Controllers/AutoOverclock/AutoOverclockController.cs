using System;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.Lib.Utils;
using NeoSmart.AsyncLock;

namespace LenovoLegionToolkit.Lib.Controllers.AutoOverclock;

/// <summary>
/// Orchestrates automatic GPU overclock tuning around the pure <see cref="AutoOverclockTuner"/>.
///
/// Safety model:
/// - Only NVAPI P-state core/memory *offsets* are changed (no voltage, no VBIOS). Offsets are
///   volatile - a reboot clears everything, so the worst case is a recoverable driver reset.
/// - The tuner state is persisted to disk *before* each probe with an InProgress flag, so a crash
///   mid-probe is detected on next launch and the offset is backed off to the last known-stable
///   value minus a safety margin (<see cref="RecoverIfNeededAsync"/>).
/// - Aborting (cancellation) or any fault rolls back to the last stable offset.
/// </summary>
public class AutoOverclockController(
    IGPUOverclockController gpuOverclockController,
    AutoOverclockSettings settings,
    IGpuStabilityProbe probe)
{
    private static readonly TimeSpan ProbeDwell = TimeSpan.FromSeconds(20);

    private readonly OcTunerConfig _config = new();
    private readonly AsyncLock _lock = new();

    private CancellationTokenSource? _cts;
    private Task? _run;

    public event EventHandler<OcTunerState>? Progress;
    public event EventHandler<OcTunerState>? Completed;

    public bool IsRunning => _run is { IsCompleted: false };

    public Task<bool> IsSupportedAsync() => gpuOverclockController.IsSupportedAsync();

    /// <summary>
    /// Call once at startup. If the previous session crashed mid-probe, back the GPU offset off to
    /// the last known-stable value minus the safety margin and clear the in-progress flag.
    /// </summary>
    public async Task RecoverIfNeededAsync()
    {
        if (!settings.Store.InProgress)
            return;

        if (Log.Instance.IsTraceEnabled)
            Log.Instance.Trace($"Auto-OC was in progress at last shutdown - recovering to safe offsets.");

        var safeCore = Math.Max(0, settings.Store.LastStableCoreDeltaMhz - _config.BackoffMhz);
        var safeMemory = settings.Store.Phase == OcPhase.Core
            ? 0
            : Math.Max(0, settings.Store.LastStableMemoryDeltaMhz - _config.BackoffMhz);

        await ApplyOffsetsAsync(safeCore, safeMemory).ConfigureAwait(false);
        SetInProgress(false);
    }

    public async Task StartAsync()
    {
        using (await _lock.LockAsync().ConfigureAwait(false))
        {
            if (IsRunning)
                return;
            if (!await IsSupportedAsync().ConfigureAwait(false))
                return;

            _cts = new CancellationTokenSource();
            _run = Task.Run(() => TuneLoopAsync(_cts.Token));
        }
    }

    /// <summary>
    /// Headless self-check: runs the full tuning loop to completion synchronously (no Start/Stop
    /// plumbing). With a fake probe + fake GPU controller this validates apply ordering, persistence
    /// and settle behavior without any hardware. Returns the final tuner state.
    /// </summary>
    public Task<OcTunerState> DryRunAsync(CancellationToken token = default) => TuneLoopAsync(token);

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

    private async Task<OcTunerState> TuneLoopAsync(CancellationToken token)
    {
        var state = AutoOverclockTuner.Initial();

        try
        {
            while (state.Phase != OcPhase.Done)
            {
                token.ThrowIfCancellationRequested();

                // Apply this probe's offset, then persist BEFORE probing so a crash is recoverable.
                await ApplyOffsetsAsync(state.CoreDeltaMhz, state.MemoryDeltaMhz).ConfigureAwait(false);
                Save(state, inProgress: true);
                Progress?.Invoke(this, state);

                var result = await probe.ProbeAsync(ProbeDwell, token).ConfigureAwait(false);
                state = AutoOverclockTuner.Advance(state, result, _config);
            }

            // Settled - commit the final stable offsets and clear the flag.
            await ApplyOffsetsAsync(state.CoreDeltaMhz, state.MemoryDeltaMhz).ConfigureAwait(false);
            Save(state, inProgress: false);
            Completed?.Invoke(this, state);
        }
        catch (OperationCanceledException)
        {
            await AbortToSafeAsync(state).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Auto-OC faulted - rolling back to safe offsets.", ex);
            await AbortToSafeAsync(state).ConfigureAwait(false);
        }

        return state;
    }

    private async Task AbortToSafeAsync(OcTunerState state)
    {
        var safeCore = Math.Max(0, state.LastStableCoreDeltaMhz - _config.BackoffMhz);
        var safeMemory = state.Phase == OcPhase.Core
            ? 0
            : Math.Max(0, state.LastStableMemoryDeltaMhz - _config.BackoffMhz);

        try { await ApplyOffsetsAsync(safeCore, safeMemory).ConfigureAwait(false); }
        catch { /* best effort */ }

        SetInProgress(false);
    }

    private async Task ApplyOffsetsAsync(int coreDeltaMhz, int memoryDeltaMhz)
    {
        gpuOverclockController.SaveState(true, new GPUOverclockInfo(coreDeltaMhz, memoryDeltaMhz));
        await gpuOverclockController.ApplyStateAsync().ConfigureAwait(false);
    }

    private void Save(OcTunerState state, bool inProgress)
    {
        var store = settings.Store;
        store.InProgress = inProgress;
        store.Phase = state.Phase;
        store.CoreDeltaMhz = state.CoreDeltaMhz;
        store.MemoryDeltaMhz = state.MemoryDeltaMhz;
        store.LastStableCoreDeltaMhz = state.LastStableCoreDeltaMhz;
        store.LastStableMemoryDeltaMhz = state.LastStableMemoryDeltaMhz;
        settings.SynchronizeStore();
    }

    private void SetInProgress(bool inProgress)
    {
        settings.Store.InProgress = inProgress;
        settings.SynchronizeStore();
    }
}

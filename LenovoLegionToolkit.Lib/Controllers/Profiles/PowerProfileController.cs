using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Controllers.Cooling;
using LenovoLegionToolkit.Lib.Controllers.GodMode;
using LenovoLegionToolkit.Lib.Extensions;
using LenovoLegionToolkit.Lib.Features;
using LenovoLegionToolkit.Lib.Features.Hybrid;
using LenovoLegionToolkit.Lib.Features.OverDrive;
using LenovoLegionToolkit.Lib.Listeners;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.Lib.System;
using LenovoLegionToolkit.Lib.Utils;
using NeoSmart.AsyncLock;

namespace LenovoLegionToolkit.Lib.Controllers.Profiles;

public sealed record PowerProfileApplyResult(PowerProfile Profile, PowerProfilePlan Plan, IReadOnlyList<string> Applied, IReadOnlyList<string> Notes)
{
    public bool HasWarnings => Notes.Count > 0;
}

/// <summary>
/// Applies <see cref="PowerProfile"/>s: resolves them with <see cref="PowerProfilePlanner"/>, then drives
/// the Lenovo power mode, GodMode preset, Windows power mode/energy saver/CPU boost, GPU working mode,
/// refresh rate, overdrive and Cool Mode. Every step is isolated - an unsupported or failing step is
/// reported as a note and the rest still apply. Optionally switches profile on plug/unplug.
/// </summary>
public class PowerProfileController(
    PowerProfileSettings settings,
    PowerModeFeature powerModeFeature,
    GodModeController godModeController,
    WindowsPowerModeController windowsPowerModeController,
    HybridModeFeature hybridModeFeature,
    RefreshRateFeature refreshRateFeature,
    OverDriveFeature overDriveFeature,
    CoolModeController coolModeController,
    CoolModeSettings coolModeSettings,
    PowerStateListener powerStateListener,
    PowerModeListener powerModeListener,
    BatteryTdpGuard batteryTdpGuard)
{
    private readonly AsyncLock _lock = new();
    private bool _listening;
    private bool _applying;

    public event EventHandler<PowerProfileApplyResult>? ProfileApplied;

    /// <summary>Raised when profiles are edited, the active profile changes or auto-switch settings change.</summary>
    public event EventHandler? Changed;

    public PowerProfileApplyResult? LastResult { get; private set; }

    public IReadOnlyList<PowerProfile> Profiles
    {
        get
        {
            EnsureDefaults();
            return settings.Store.Profiles;
        }
    }

    public PowerProfile? ActiveProfile => settings.Store.ActiveProfileId is { } id ? Find(id) : null;

    public PowerProfileSettings.PowerProfileSettingsStore Settings => settings.Store;

    public PowerProfile? Find(Guid id) => Profiles.FirstOrDefault(p => p.Id == id);

    public PowerProfile? Find(PowerProfileKind kind) => Profiles.FirstOrDefault(p => p.Kind == kind);

    public void Save(PowerProfile profile)
    {
        var list = Profiles.ToList();
        var index = list.FindIndex(p => p.Id == profile.Id);
        if (index >= 0)
            list[index] = profile;
        else
            list.Add(profile);

        settings.Store.Profiles = list;
        settings.SynchronizeStore();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public PowerProfile Reset(PowerProfileKind kind)
    {
        var fresh = PowerProfileDefaults.For(kind);
        var existing = Find(kind);
        var profile = existing is null ? fresh : fresh with { Id = existing.Id };
        Save(profile);
        return profile;
    }

    public void SaveSettings()
    {
        settings.SynchronizeStore();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Begin listening for plug/unplug (auto-switch) and manual Fn+Q mode changes.</summary>
    public void Start()
    {
        if (_listening)
            return;

        _listening = true;
        powerStateListener.Changed += PowerStateListener_Changed;
        powerModeListener.Changed += PowerModeListener_Changed;
    }

    public async Task<PowerProfileApplyResult?> ApplyAsync(Guid id)
    {
        var profile = Find(id);
        return profile is null ? null : await ApplyAsync(profile).ConfigureAwait(false);
    }

    public Task<PowerProfileApplyResult?> ApplyAsync(PowerProfileKind kind)
    {
        var profile = Find(kind);
        return profile is null ? Task.FromResult<PowerProfileApplyResult?>(null) : ApplyAsync(profile.Id);
    }

    public async Task<PowerProfileApplyResult?> CycleAsync()
    {
        var list = Profiles;
        if (list.Count == 0)
            return null;

        var index = ActiveProfile is { } active ? list.ToList().FindIndex(p => p.Id == active.Id) : -1;
        return await ApplyAsync(list[(index + 1) % list.Count].Id).ConfigureAwait(false);
    }

    /// <summary>Resolve without applying - used by the UI to preview what a profile will do right now.</summary>
    public async Task<PowerProfilePlan> PreviewAsync(PowerProfile profile) =>
        PowerProfilePlanner.Plan(profile, await GetContextAsync().ConfigureAwait(false));

    public async Task<PowerProfileApplyResult> ApplyAsync(PowerProfile profile)
    {
        using (await _lock.LockAsync().ConfigureAwait(false))
        {
            _applying = true;
            try
            {
                return await ApplyLockedAsync(profile).ConfigureAwait(false);
            }
            finally
            {
                _applying = false;
            }
        }
    }

    private async Task<PowerProfileApplyResult> ApplyLockedAsync(PowerProfile profile)
    {
        var context = await GetContextAsync().ConfigureAwait(false);
        var plan = PowerProfilePlanner.Plan(profile, context);
        var applied = new List<string>();
        var notes = new List<string>(plan.Notes);

        if (Log.Instance.IsTraceEnabled)
            Log.Instance.Trace($"Applying profile {profile}... [mode={plan.PowerMode}, cap={plan.BatteryTdpCapPercent}, hybrid={plan.Hybrid}, cool={plan.CoolMode}]");

        // 1. Stop Cool Mode first (while still in Custom) so its snapshot restore lands cleanly.
        if (!plan.CoolMode && coolModeController.IsRunning)
        {
            await StepAsync("Cool Mode off", notes, applied, async () =>
            {
                coolModeController.IsEnabled = false;
                await coolModeController.StopAsync().ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        // 2. GodMode preset (only when the profile picks one).
        if (plan.PowerMode == PowerModeState.GodMode && profile.GodModePresetId is { } presetId)
        {
            await StepAsync("Custom preset", notes, applied, async () =>
            {
                var state = await godModeController.GetStateAsync().ConfigureAwait(false);
                if (!state.Presets.ContainsKey(presetId))
                    throw new InvalidOperationException("The selected Custom preset no longer exists - keeping the active one.");
                if (state.ActivePresetId != presetId)
                    await godModeController.SetStateAsync(state with { ActivePresetId = presetId }).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        // 3. Lenovo power mode (+ Windows plan mapping, + GodMode apply which the battery guard caps).
        await StepAsync($"Power mode {plan.PowerMode}", notes, applied, async () =>
        {
            if (!await powerModeFeature.IsSupportedAsync().ConfigureAwait(false))
                throw new NotSupportedException("Power modes are not supported on this machine.");

            if (await powerModeFeature.GetStateAsync().ConfigureAwait(false) != plan.PowerMode)
                await powerModeFeature.SetStateAsync(plan.PowerMode).ConfigureAwait(false);

            await powerModeFeature.EnsureCorrectWindowsPowerSettingsAreSetAsync().ConfigureAwait(false);
            await powerModeFeature.EnsureGodModeStateIsAppliedAsync().ConfigureAwait(false);
        }).ConfigureAwait(false);

        // 4. Windows power mode overlay (before energy saver: Windows ignores overlay changes while saver is on).
        if (profile.WindowsPowerMode != WindowsPowerModePreference.Leave)
        {
            var mode = profile.WindowsPowerMode switch
            {
                WindowsPowerModePreference.BestPowerEfficiency => WindowsPowerMode.BestPowerEfficiency,
                WindowsPowerModePreference.BestPerformance => WindowsPowerMode.BestPerformance,
                _ => WindowsPowerMode.Balanced
            };
            await StepAsync($"Windows power mode {mode}", notes, applied,
                () => windowsPowerModeController.SetWindowsPowerModeAsync(mode)).ConfigureAwait(false);
        }

        // 5. Processor boost.
        if (profile.CpuBoost != TweakSetting.Leave)
            await StepAsync($"CPU boost {(profile.CpuBoost == TweakSetting.On ? "on" : "off")}", notes, applied,
                () => ApplyCpuBoostAsync(profile.CpuBoost)).ConfigureAwait(false);

        // 6. Energy saver.
        if (profile.EnergySaver != TweakSetting.Leave)
            await StepAsync($"Energy saver {(profile.EnergySaver == TweakSetting.On ? "on battery" : "off")}", notes, applied,
                () => ApplyEnergySaverAsync(profile.EnergySaver)).ConfigureAwait(false);

        // 7. GPU working mode.
        if (plan.Hybrid is { } hybrid)
            await StepAsync($"GPU mode {hybrid}", notes, applied, () => hybridModeFeature.SetStateAsync(hybrid)).ConfigureAwait(false);

        // 8. Refresh rate.
        if (profile.RefreshRate != RefreshRatePreference.Leave)
        {
            await StepAsync($"Refresh rate {profile.RefreshRate.ToString().ToLowerInvariant()}", notes, applied, async () =>
            {
                var rates = await refreshRateFeature.GetAllStatesAsync().ConfigureAwait(false);
                if (rates.Length == 0)
                    throw new NotSupportedException("Built-in display not found.");

                var target = profile.RefreshRate == RefreshRatePreference.Lowest ? rates.MinBy(r => r.Frequency) : rates.MaxBy(r => r.Frequency);
                if (await refreshRateFeature.GetStateAsync().ConfigureAwait(false) != target)
                    await refreshRateFeature.SetStateAsync(target).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        // 9. Overdrive.
        if (profile.OverDrive != TweakSetting.Leave)
        {
            await StepAsync($"Overdrive {(profile.OverDrive == TweakSetting.On ? "on" : "off")}", notes, applied, async () =>
            {
                if (!await overDriveFeature.IsSupportedAsync().ConfigureAwait(false))
                    throw new NotSupportedException("Overdrive is not supported on this display.");
                await overDriveFeature.SetStateAsync(profile.OverDrive == TweakSetting.On ? OverDriveState.On : OverDriveState.Off).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        // 10. Cool Mode last, once Custom mode and the preset are in place.
        if (plan.CoolMode)
        {
            await StepAsync($"Cool Mode {plan.CoolModeMode}", notes, applied, async () =>
            {
                coolModeSettings.Store.Mode = plan.CoolModeMode;
                coolModeSettings.Store.Config = coolModeSettings.Store.Config with
                {
                    Focus = plan.CoolModeMode.Focus,
                    GpuPriority = plan.CoolModeMode.Focus == ThermalFocus.Gpu
                };
                coolModeSettings.Store.Enabled = true;
                coolModeSettings.SynchronizeStore();

                if (coolModeController.IsRunning)
                    await coolModeController.StopAsync().ConfigureAwait(false);
                await coolModeController.StartAsync().ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        settings.Store.ActiveProfileId = profile.Id;
        settings.SynchronizeStore();

        var result = new PowerProfileApplyResult(profile, plan, applied, notes);
        LastResult = result;

        if (Log.Instance.IsTraceEnabled)
            Log.Instance.Trace($"Profile {profile.Name} applied. [applied={string.Join(", ", applied)}, notes={string.Join(" | ", notes)}]");

        ProfileApplied?.Invoke(this, result);
        Changed?.Invoke(this, EventArgs.Empty);
        return result;
    }

    private async Task<PowerProfileContext> GetContextAsync()
    {
        var mi = await Compatibility.GetMachineInformationAsync().ConfigureAwait(false);
        var onBattery = await Power.IsPowerAdapterConnectedAsync().ConfigureAwait(false) == PowerAdapterStatus.Disconnected;

        var hybridSupported = false;
        HybridModeState? hybrid = null;
        try
        {
            hybridSupported = await hybridModeFeature.IsSupportedAsync().ConfigureAwait(false);
            if (hybridSupported)
                hybrid = await hybridModeFeature.GetStateAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Could not read hybrid mode.", ex);
        }

        return new PowerProfileContext(
            onBattery,
            mi.Properties.SupportsGodMode,
            powerModeFeature.AllowAllPowerModesOnBattery || batteryTdpGuard.Bypass,
            settings.Store.AllowCustomOnBattery,
            batteryTdpGuard.CapPercent,
            hybrid,
            hybridSupported);
    }

    private async Task ApplyCpuBoostAsync(TweakSetting setting)
    {
        var current = await PowerCfg.QueryAsync(PowerCfg.SubProcessor, PowerCfg.PerfBoostMode).ConfigureAwait(false)
                      ?? throw new NotSupportedException("Processor boost setting is not available.");

        var baseline = settings.Store.Baseline;
        if (baseline.CpuBoostModeAc is null || baseline.CpuBoostModeDc is null)
        {
            baseline.CpuBoostModeAc = current.Ac;
            baseline.CpuBoostModeDc = current.Dc;
            settings.SynchronizeStore();
        }

        int Enabled(int? original) => original is { } v && v != PowerCfg.BoostDisabled ? v : PowerCfg.BoostAggressive;

        var ac = setting == TweakSetting.On ? Enabled(baseline.CpuBoostModeAc) : PowerCfg.BoostDisabled;
        var dc = setting == TweakSetting.On ? Enabled(baseline.CpuBoostModeDc) : PowerCfg.BoostDisabled;

        if (current.Ac == ac && current.Dc == dc)
            return;

        if (!await PowerCfg.SetAsync(PowerCfg.SubProcessor, PowerCfg.PerfBoostMode, ac, dc).ConfigureAwait(false))
            throw new InvalidOperationException("powercfg rejected the processor boost change.");
    }

    private async Task ApplyEnergySaverAsync(TweakSetting setting)
    {
        var current = await PowerCfg.QueryAsync(PowerCfg.SubEnergySaver, PowerCfg.EnergySaverBatteryThreshold).ConfigureAwait(false)
                      ?? throw new NotSupportedException("Energy saver setting is not available.");

        var baseline = settings.Store.Baseline;
        if (baseline.EnergySaverThresholdDc is null)
        {
            baseline.EnergySaverThresholdDc = current.Dc;
            settings.SynchronizeStore();
        }

        // On = engage at any charge level while on battery. Off = restore the user's original threshold
        // (or Windows' 20% default when it was already forced to 100 by us).
        var original = baseline.EnergySaverThresholdDc is { } o && o < 100 ? o : 20;
        var threshold = setting == TweakSetting.On ? 100 : original;

        if (current.Dc == threshold)
            return;

        if (!await PowerCfg.SetAsync(PowerCfg.SubEnergySaver, PowerCfg.EnergySaverBatteryThreshold, null, threshold).ConfigureAwait(false))
            throw new InvalidOperationException("powercfg rejected the energy saver change.");
    }

    private static async Task StepAsync(string name, List<string> notes, List<string> applied, Func<Task> step)
    {
        try
        {
            await step().ConfigureAwait(false);
            applied.Add(name);
        }
        catch (PowerModeUnavailableWithoutACException ex)
        {
            notes.Add($"{name}: {ex.PowerMode} is unavailable on battery.");
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Profile step '{name}' failed.", ex);

            notes.Add($"{name}: {ex.Message}");
        }
    }

    private void EnsureDefaults()
    {
        var list = settings.Store.Profiles ?? [];
        var missing = Enum.GetValues<PowerProfileKind>().Where(k => list.All(p => p.Kind != k)).ToList();
        if (missing.Count == 0 && settings.Store.Profiles is not null)
            return;

        list = [.. list, .. missing.Select(PowerProfileDefaults.For)];
        settings.Store.Profiles = list.OrderBy(p => p.Kind).ToList();
        settings.SynchronizeStore();
    }

    private async void PowerStateListener_Changed(object? sender, PowerStateListener.ChangedEventArgs e)
    {
        try
        {
            if (!e.PowerAdapterStateChanged || !settings.Store.AutoSwitchEnabled)
                return;

            // Let the EC settle its own AC/DC transition before we push a profile on top.
            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);

            var onBattery = await Power.IsPowerAdapterConnectedAsync().ConfigureAwait(false) == PowerAdapterStatus.Disconnected;
            var id = onBattery ? settings.Store.BatteryProfileId : settings.Store.AcProfileId;
            if (id is { } profileId)
                await ApplyAsync(profileId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Auto profile switch failed.", ex);
        }
    }

    private void PowerModeListener_Changed(object? sender, PowerModeListener.ChangedEventArgs e)
    {
        // A manual Fn+Q change that no longer matches the active profile means the user left it.
        if (_applying || ActiveProfile is not { } active || LastResult?.Profile.Id != active.Id)
            return;

        if (e.State == LastResult.Plan.PowerMode)
            return;

        settings.Store.ActiveProfileId = null;
        settings.SynchronizeStore();
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

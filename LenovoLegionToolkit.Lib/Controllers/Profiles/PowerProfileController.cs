using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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

    /// <summary>Steps that failed for a reason that may pass (driver not ready yet), as opposed to "not supported here".</summary>
    public IReadOnlyList<string> Failures { get; init; } = [];
}

/// <summary>
/// Applies <see cref="PowerProfile"/>s: resolves them with <see cref="PowerProfilePlanner"/>, then drives
/// the Lenovo power mode, GodMode preset, Windows power mode/energy saver/CPU boost, GPU working mode,
/// refresh rate and overdrive. Every step is isolated - an unsupported or failing step is reported as a
/// note and the rest still apply. Optionally follows the power source: at start, on plug/unplug and after
/// sleep (see <see cref="StartupProfileRule"/>).
/// </summary>
public class PowerProfileController(
    PowerProfileSettings settings,
    PowerModeFeature powerModeFeature,
    GodModeController godModeController,
    WindowsPowerModeController windowsPowerModeController,
    HybridModeFeature hybridModeFeature,
    RefreshRateFeature refreshRateFeature,
    OverDriveFeature overDriveFeature,
    PowerStateListener powerStateListener,
    PowerModeListener powerModeListener,
    BatteryTdpGuard batteryTdpGuard)
{
    private readonly AsyncLock _lock = new();
    private readonly LowBatteryRule _lowBatteryRule = new();
    private readonly BatteryUsageLearner _usageLearner = new();
    private int _unsavedUsage;
    private bool _listening;
    private volatile bool _applying;
    private volatile bool _startupDone;
    private int _powerEvents;
    private int _resumed;

    // The profile a firmware mode change made us drop, in case it turns out to be the wake-up and not the user.
    private Guid? _droppedProfileId;
    private DateTime _droppedAt;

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
        {
            // What was measured describes the old settings, unless only the name changed.
            if (list[index] with { Name = profile.Name, Description = profile.Description } != profile)
                SetUsage(profile.Id, null);
            list[index] = profile;
        }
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

    /// <summary>
    /// Apply the profile for the current power source, then follow plug/unplug, sleep and manual Fn+Q changes.
    /// </summary>
    /// <param name="signIn">True when Windows started the app at sign-in.</param>
    public void Start(bool signIn)
    {
        if (_listening)
            return;

        _listening = true;
        powerStateListener.Changed += PowerStateListener_Changed;
        powerModeListener.Changed += PowerModeListener_Changed;
        _ = Task.Run(async () =>
        {
            await ApplyAtStartAsync(signIn).ConfigureAwait(false);
            await LowBatteryLoopAsync().ConfigureAwait(false);
        });
    }

    private async Task ApplyAtStartAsync(bool signIn)
    {
        try
        {
            // Right after boot the battery driver and the EC need a moment to report the real power source.
            if (signIn)
                await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

            var s = settings.Store;
            var onBattery = await IsOnBatteryAsync().ConfigureAwait(false);
            var id = StartupProfileRule.Choose(s.AutoSwitchEnabled, onBattery, s.LastOnBattery, signIn, s.ActiveProfileId, s.AcProfileId, s.BatteryProfileId);
            RememberSource(onBattery);

            if (id is not { } profileId || Find(profileId) is not { } profile)
                return;

            Log.Instance.Lifecycle($"Started on {(onBattery ? "battery" : "charger")} - applying \"{profile.Name}\".");
            await ApplyWithRetryAsync(profileId, onBattery).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Instance.Lifecycle($"Applying the start-up profile failed: {ex.Message}");
        }
        finally
        {
            _startupDone = true;
        }

        // The charger may have been plugged or removed while the profile above was being applied.
        await FollowPowerSourceAsync(false).ConfigureAwait(false);
    }

    /// <summary>
    /// Apply, and try again when a step failed: during sign-in or right after waking up the GPU and display
    /// drivers can refuse changes for some seconds. Gives up as soon as the user or the charger changes things.
    /// </summary>
    private async Task ApplyWithRetryAsync(Guid id, bool onBattery)
    {
        var result = await ApplyAsync(id).ConfigureAwait(false);
        for (var retry = 1; retry <= 2 && result is { Failures.Count: > 0 }; retry++)
        {
            Log.Instance.Lifecycle($"\"{result.Profile.Name}\" was only partly applied ({string.Join("; ", result.Failures)}) - retry {retry} of 2.");
            await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

            if (settings.Store.ActiveProfileId != id || await IsOnBatteryAsync().ConfigureAwait(false) != onBattery)
                return;

            result = await ApplyAsync(id).ConfigureAwait(false);
        }
    }

    private static async Task<bool> IsOnBatteryAsync() =>
        await Power.IsPowerAdapterConnectedAsync().ConfigureAwait(false) == PowerAdapterStatus.Disconnected;

    /// <returns>True when the source differs from the last known one.</returns>
    private bool RememberSource(bool onBattery)
    {
        if (settings.Store.LastOnBattery == onBattery)
            return false;

        settings.Store.LastOnBattery = onBattery;
        settings.SynchronizeStore();
        return true;
    }

    /// <summary>
    /// Change the "follow the power source" rule. When that changes which profile belongs to the current source, it is
    /// applied right away; editing the rule for the other source leaves a manual pick alone.
    /// </summary>
    public async Task<PowerProfileApplyResult?> SetAutoSwitchAsync(bool enabled, Guid? acId, Guid? batteryId)
    {
        var s = settings.Store;
        var onBattery = await IsOnBatteryAsync().ConfigureAwait(false);
        var before = s.AutoSwitchEnabled ? onBattery ? s.BatteryProfileId : s.AcProfileId : null;

        s.AutoSwitchEnabled = enabled;
        s.AcProfileId = acId;
        s.BatteryProfileId = batteryId;
        s.LastOnBattery = onBattery;
        SaveSettings();

        var after = enabled ? onBattery ? batteryId : acId : null;
        return after is { } id && after != before && id != s.ActiveProfileId
            ? await ApplyAsync(id).ConfigureAwait(false)
            : null;
    }

    /// <summary>Write the Custom preset again after a limit that shapes it (battery cap) was changed.</summary>
    public async Task ReapplyCustomLimitsAsync()
    {
        if (await powerModeFeature.IsSupportedAsync().ConfigureAwait(false)
            && await powerModeFeature.GetStateAsync().ConfigureAwait(false) == PowerModeState.GodMode)
            await godModeController.ApplyStateAsync().ConfigureAwait(false);
    }

    /// <summary>Raised when the low-battery rule switched profile (for a UI notice).</summary>
    public event EventHandler<PowerProfileApplyResult>? LowBatterySwitched;

    private async Task LowBatteryLoopAsync()
    {
        using var timer = new global::System.Threading.PeriodicTimer(TimeSpan.FromSeconds(60));
        do
        {
            try
            {
                await CheckLowBatteryAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (Log.Instance.IsTraceEnabled)
                    Log.Instance.Trace($"Low battery check failed.", ex);
            }
        } while (await timer.WaitForNextTickAsync().ConfigureAwait(false));
    }

    private async Task CheckLowBatteryAsync()
    {
        var s = settings.Store;
        var onBattery = await IsOnBatteryAsync().ConfigureAwait(false);
        BatteryInformation? battery = onBattery ? Battery.GetBatteryInformation() : null;
        var percent = battery?.BatteryPercentage ?? -1;
        LearnUsage(onBattery, (battery?.DischargeRate ?? 0) / 1000.0);

        if (!_lowBatteryRule.ShouldSwitch(s.LowBatterySwitchEnabled, onBattery, percent, s.LowBatteryThresholdPercent, s.ActiveProfileId, s.LowBatteryProfileId))
            return;

        if (s.LowBatteryProfileId is not { } id || Find(id) is null)
            return;

        Log.Instance.Lifecycle($"Battery at {percent}% - switching to low-battery profile.");
        var result = await ApplyAsync(id).ConfigureAwait(false);
        if (result is not null)
            LowBatterySwitched?.Invoke(this, result);
    }

    private void LearnUsage(bool onBattery, double batteryWatts)
    {
        var id = settings.Store.ActiveProfileId;
        var known = id is { } key ? settings.Store.BatteryUsage.GetValueOrDefault(key) : null;
        if (_usageLearner.Observe(id, onBattery, batteryWatts, DateTime.UtcNow, known) is { } usage && id is { } profileId)
        {
            SetUsage(profileId, usage);
            _unsavedUsage++;
        }

        // Writing the file every minute would wake the disk for nothing.
        if (_unsavedUsage >= 10 || (_unsavedUsage > 0 && !onBattery))
        {
            _unsavedUsage = 0;
            settings.SynchronizeStore();
        }
    }

    private void SetUsage(Guid id, BatteryUsage? usage)
    {
        var all = new Dictionary<Guid, BatteryUsage>(settings.Store.BatteryUsage);
        if (usage is null)
            all.Remove(id);
        else
            all[id] = usage;
        settings.Store.BatteryUsage = all;
    }

    /// <summary>Expected runtime of a profile on a full charge, from its measured draw. Null while unknown.</summary>
    public TimeSpan? FullChargeRuntime(Guid id, double fullChargeWattHours) =>
        BatteryUsageLearner.FullChargeRuntime(settings.Store.BatteryUsage.GetValueOrDefault(id), fullChargeWattHours);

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

    /// <summary>Switch to the Cool profile, or from it back to the profile that fits the power source.</summary>
    public async Task<PowerProfileApplyResult?> ToggleCoolAsync()
    {
        if (ActiveProfile?.Kind != PowerProfileKind.Cool)
            return await ApplyAsync(PowerProfileKind.Cool).ConfigureAwait(false);

        var s = settings.Store;
        var id = await IsOnBatteryAsync().ConfigureAwait(false) ? s.BatteryProfileId : s.AcProfileId;
        return id is { } target && Find(target) is { Kind: not PowerProfileKind.Cool }
            ? await ApplyAsync(target).ConfigureAwait(false)
            : await ApplyAsync(PowerProfileKind.Balanced).ConfigureAwait(false);
    }

    /// <summary>Resolve without applying - used by the UI to preview what a profile will do right now.</summary>
    public async Task<PowerProfilePlan> PreviewAsync(PowerProfile profile) =>
        PowerProfilePlanner.Plan(profile, await GetContextAsync().ConfigureAwait(false));

    /// <summary>Raised when a profile starts or stops being applied; null = done.</summary>
    public event EventHandler<PowerProfile?>? Applying;

    public async Task<PowerProfileApplyResult> ApplyAsync(PowerProfile profile)
    {
        using (await _lock.LockAsync().ConfigureAwait(false))
        {
            _applying = true;
            Applying?.Invoke(this, profile);
            try
            {
                return await ApplyLockedAsync(profile).ConfigureAwait(false);
            }
            finally
            {
                batteryTdpGuard.PendingCooling = null;
                _applying = false;
                Applying?.Invoke(this, null);
            }
        }
    }

    private async Task<PowerProfileApplyResult> ApplyLockedAsync(PowerProfile profile)
    {
        var context = await GetContextAsync().ConfigureAwait(false);
        var plan = PowerProfilePlanner.Plan(profile, context);
        var applied = new List<string>();
        var notes = new List<string>(plan.Notes);
        var failures = new List<string>();
        var baseline = settings.Store.Baseline;

        if (Log.Instance.IsTraceEnabled)
            Log.Instance.Trace($"Applying profile {profile}... [mode={plan.PowerMode}, cap={plan.BatteryTdpCapPercent}, hybrid={plan.Hybrid}, cooling={plan.Cooling}]");

        // 1. Every Custom-mode write from here on uses this profile's "Keep cool" level.
        batteryTdpGuard.PendingCooling = plan.Cooling;

        // 2. GodMode preset (only when the profile picks one).
        if (plan.PowerMode == PowerModeState.GodMode && profile.GodModePresetId is { } presetId)
        {
            await StepAsync("Custom preset", notes, failures, applied, async () =>
            {
                var state = await godModeController.GetStateAsync().ConfigureAwait(false);
                if (!state.Presets.ContainsKey(presetId))
                    throw new InvalidOperationException("The selected Custom preset no longer exists - keeping the active one.");
                if (state.ActivePresetId != presetId)
                    await godModeController.SetStateAsync(state with { ActivePresetId = presetId }).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        // 3. Lenovo power mode (+ Windows plan mapping, + GodMode apply which the battery guard caps).
        await StepAsync($"Power mode {plan.PowerMode}", notes, failures, applied, async () =>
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
            await StepAsync($"Windows power mode {mode}", notes, failures, applied,
                () => windowsPowerModeController.SetWindowsPowerModeAsync(mode)).ConfigureAwait(false);
        }

        // 5. Processor boost.
        if (profile.CpuBoost != TweakSetting.Leave || baseline.CpuBoostModeAc is not null)
            await StepAsync(profile.CpuBoost switch { TweakSetting.On => "CPU boost on", TweakSetting.Off => "CPU boost off", _ => "CPU boost as before" },
                notes, failures, applied, () => ApplyCpuBoostAsync(profile.CpuBoost)).ConfigureAwait(false);

        // 6. Energy saver.
        if (profile.EnergySaver != TweakSetting.Leave || baseline.EnergySaverThresholdDc is not null)
            await StepAsync(profile.EnergySaver switch { TweakSetting.On => "Energy saver on battery", TweakSetting.Off => "Energy saver off", _ => "Energy saver as before" },
                notes, failures, applied, () => ApplyEnergySaverAsync(profile.EnergySaver)).ConfigureAwait(false);

        // 7. GPU working mode. dGPU-only is never entered or left here: that needs a restart.
        if (context.HybridSupported && context.CurrentHybridMode is { } currentHybrid and not HybridModeState.Off)
        {
            var (hybrid, memory) = TweakMemory.Resolve(currentHybrid, PowerProfilePlanner.HybridTarget(profile.Hybrid), baseline.Hybrid);
            if (hybrid is { } target)
                await StepAsync($"GPU mode {target}", notes, failures, applied, async () =>
                {
                    await hybridModeFeature.SetStateAsync(target).ConfigureAwait(false);
                    baseline.Hybrid = memory;
                }).ConfigureAwait(false);
            else
                baseline.Hybrid = memory;
        }

        // 8. Refresh rate.
        if (profile.RefreshRate != RefreshRatePreference.Leave || baseline.RefreshRate is not null)
        {
            await StepAsync(profile.RefreshRate == RefreshRatePreference.Leave ? "Refresh rate as before" : $"Refresh rate {profile.RefreshRate.ToString().ToLowerInvariant()}", notes, failures, applied, async () =>
            {
                var rates = await refreshRateFeature.GetAllStatesAsync().ConfigureAwait(false);
                if (rates.Length == 0)
                    throw new InvalidOperationException("the built-in display is off or not ready.");

                int? wanted = profile.RefreshRate switch
                {
                    RefreshRatePreference.Lowest => rates.Min(r => r.Frequency),
                    RefreshRatePreference.Highest => rates.Max(r => r.Frequency),
                    _ => null
                };
                var current = await refreshRateFeature.GetStateAsync().ConfigureAwait(false);
                var (write, memory) = TweakMemory.Resolve(current.Frequency, wanted, baseline.RefreshRate);
                if (write is { } hz && rates.Any(r => r.Frequency == hz))
                    await refreshRateFeature.SetStateAsync(rates.First(r => r.Frequency == hz)).ConfigureAwait(false);
                baseline.RefreshRate = memory;
            }).ConfigureAwait(false);
        }

        // 9. Overdrive.
        if (profile.OverDrive != TweakSetting.Leave || baseline.OverDrive is not null)
        {
            await StepAsync(profile.OverDrive switch { TweakSetting.On => "Overdrive on", TweakSetting.Off => "Overdrive off", _ => "Overdrive as before" }, notes, failures, applied, async () =>
            {
                if (!await overDriveFeature.IsSupportedAsync().ConfigureAwait(false))
                    throw new NotSupportedException("Overdrive is not supported on this display.");

                OverDriveState? wanted = profile.OverDrive switch
                {
                    TweakSetting.On => OverDriveState.On,
                    TweakSetting.Off => OverDriveState.Off,
                    _ => null
                };
                var (write, memory) = TweakMemory.Resolve(await overDriveFeature.GetStateAsync().ConfigureAwait(false), wanted, baseline.OverDrive);
                if (write is { } state)
                    await overDriveFeature.SetStateAsync(state).ConfigureAwait(false);
                baseline.OverDrive = memory;
            }).ConfigureAwait(false);
        }

        settings.Store.ActiveProfileId = profile.Id;
        settings.SynchronizeStore();
        _droppedProfileId = null;

        var result = new PowerProfileApplyResult(profile, plan, applied, notes) { Failures = failures };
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
        var onBattery = await IsOnBatteryAsync().ConfigureAwait(false);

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
        if (setting == TweakSetting.Leave)
        {
            // Only undo our own "off"; anything else was chosen elsewhere.
            if (current is (PowerCfg.BoostDisabled, PowerCfg.BoostDisabled)
                && !await PowerCfg.SetAsync(PowerCfg.SubProcessor, PowerCfg.PerfBoostMode, baseline.CpuBoostModeAc, baseline.CpuBoostModeDc).ConfigureAwait(false))
                throw new InvalidOperationException("powercfg rejected the processor boost change.");
            return;
        }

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
        if (setting == TweakSetting.Leave && current.Dc != 100)
            return;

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

    private static async Task StepAsync(string name, List<string> notes, List<string> failures, List<string> applied, Func<Task> step)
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
        catch (NotSupportedException ex)
        {
            notes.Add($"{name}: {ex.Message}");
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Profile step '{name}' failed.", ex);

            notes.Add($"{name}: {ex.Message}");
            failures.Add($"{name}: {ex.Message}");
        }
    }

    private void EnsureDefaults()
    {
        var list = settings.Store.Profiles ?? [];
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].Description == PowerProfileDefaults.LegacyCoolDescription)
                list[i] = list[i] with { Description = PowerProfileDefaults.For(PowerProfileKind.Cool).Description };
        }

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
            if (e.PowerStateEvent == PowerStateEvent.Resume)
                Interlocked.Exchange(ref _resumed, 1);

            if (!_startupDone)
                return;

            // Let the EC settle its own AC/DC transition, and handle a burst of events (loose plug) only once.
            var ticket = Interlocked.Increment(ref _powerEvents);
            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            if (ticket != Volatile.Read(ref _powerEvents))
                return;

            await FollowPowerSourceAsync(Interlocked.Exchange(ref _resumed, 0) == 1).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Handling a power event failed.", ex);
        }
    }

    /// <summary>
    /// Switch profile when the laptop moved between charger and battery. Compared with our own record rather than
    /// the event's flag: that one also fires when a weak charger flips between normal and low wattage, which must
    /// not undo a profile the user picked.
    /// </summary>
    private async Task FollowPowerSourceAsync(bool resumed)
    {
        try
        {
            var s = settings.Store;
            var onBattery = await IsOnBatteryAsync().ConfigureAwait(false);
            var sourceChanged = RememberSource(onBattery);
            if (!s.AutoSwitchEnabled)
                return;

            if (sourceChanged)
            {
                if ((onBattery ? s.BatteryProfileId : s.AcProfileId) is not { } id || Find(id) is not { } profile)
                    return;

                Log.Instance.Lifecycle($"Now on {(onBattery ? "battery" : "charger")} - applying \"{profile.Name}\".");
                await ApplyWithRetryAsync(id, onBattery).ConfigureAwait(false);
            }
            else if (resumed)
            {
                await RestoreAfterResumeAsync(onBattery).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Log.Instance.Lifecycle($"Automatic profile switch failed: {ex.Message}");
        }
    }

    /// <summary>Waking from hibernation can reset the firmware's mode. Put the active profile back if it did.</summary>
    private async Task RestoreAfterResumeAsync(bool onBattery)
    {
        var id = settings.Store.ActiveProfileId
                 ?? (DateTime.UtcNow - _droppedAt < TimeSpan.FromSeconds(10) ? _droppedProfileId : null);
        if (id is not { } profileId || Find(profileId) is not { } profile)
            return;

        var expected = (await PreviewAsync(profile).ConfigureAwait(false)).PowerMode;
        if (await powerModeFeature.GetStateAsync().ConfigureAwait(false) == expected && settings.Store.ActiveProfileId == profileId)
            return;

        Log.Instance.Lifecycle($"Power mode was reset while asleep - applying \"{profile.Name}\" again.");
        await ApplyWithRetryAsync(profileId, onBattery).ConfigureAwait(false);
    }

    private async void PowerModeListener_Changed(object? sender, PowerModeListener.ChangedEventArgs e)
    {
        try
        {
            if (_applying || ActiveProfile is not { } active)
                return;

            // Judge the mode the laptop ends up in, not the event: events also arrive late from our own switches,
            // and the firmware changes mode by itself when the charger is removed.
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            var expected = (await PreviewAsync(active).ConfigureAwait(false)).PowerMode;
            var actual = await powerModeFeature.GetStateAsync().ConfigureAwait(false);
            if (actual == expected || _applying || settings.Store.ActiveProfileId != active.Id)
                return;

            // A manual Fn+Q change that no longer matches the active profile means the user left it.
            _droppedProfileId = active.Id;
            _droppedAt = DateTime.UtcNow;
            settings.Store.ActiveProfileId = null;
            settings.SynchronizeStore();
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            if (Log.Instance.IsTraceEnabled)
                Log.Instance.Trace($"Handling a power mode change failed.", ex);
        }
    }
}

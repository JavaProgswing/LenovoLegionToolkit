using System;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.Lib.System;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Lib.Controllers.Profiles;

/// <summary>
/// Sits in the GodMode apply path. Whenever the Custom preset is written while the laptop runs on
/// battery, every power limit is capped by <see cref="BatteryTdpLimiter"/> first - no matter whether
/// the apply came from a profile, the dashboard, a keybind, an automation or Cool Mode. The stored
/// preset is never modified, so plugging the charger back in restores the full limits on next apply.
/// </summary>
public class BatteryTdpGuard(PowerProfileSettings settings)
{
    /// <summary>Set from the --allow-all-power-modes-on-battery flag: power users opt out of the cap.</summary>
    public bool Bypass { get; set; }

    public int CapPercent => Math.Clamp(settings.Store.BatteryTdpCapPercent, BatteryTdpLimiter.MinCapPercent, BatteryTdpLimiter.MaxCapPercent);

    /// <summary>True when the last GodMode apply was capped (battery).</summary>
    public bool LastApplyCapped { get; private set; }

    public event EventHandler<bool>? Applied;

    public async Task<GodModeSettings.GodModeSettingsStore.Preset> FilterAsync(GodModeSettings.GodModeSettingsStore.Preset preset)
    {
        var onBattery = await IsOnBatteryAsync().ConfigureAwait(false);
        var capped = onBattery && !Bypass;

        LastApplyCapped = capped;
        Applied?.Invoke(this, capped);

        if (!capped)
            return preset;

        if (Log.Instance.IsTraceEnabled)
            Log.Instance.Trace($"On battery - capping Custom mode power limits to {CapPercent}% of range.");

        return BatteryTdpLimiter.Cap(preset, CapPercent);
    }

    public async Task<bool> ShouldCapAsync() => !Bypass && await IsOnBatteryAsync().ConfigureAwait(false);

    private static async Task<bool> IsOnBatteryAsync()
    {
        try
        {
            return await Power.IsPowerAdapterConnectedAsync().ConfigureAwait(false) == PowerAdapterStatus.Disconnected;
        }
        catch
        {
            return false;
        }
    }
}

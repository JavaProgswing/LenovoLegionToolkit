using System;
using System.Linq;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.Lib.System;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Lib.Controllers.Profiles;

/// <summary>
/// Sits in the GodMode apply path, so it covers every way Custom mode gets written (profile, dashboard,
/// keybind, automation). Tightens the preset for the active profile's "Keep cool" level, and on battery caps
/// every power limit with <see cref="BatteryTdpLimiter"/>. The stored preset is never modified, so the full
/// limits return on the next apply without either.
/// </summary>
public class BatteryTdpGuard(PowerProfileSettings settings)
{
    /// <summary>Set from the --allow-all-power-modes-on-battery flag: power users opt out of the battery cap.</summary>
    public bool Bypass { get; set; }

    public int CapPercent => Math.Clamp(settings.Store.BatteryTdpCapPercent, BatteryTdpLimiter.MinCapPercent, BatteryTdpLimiter.MaxCapPercent);

    /// <summary>Level of the profile that is being applied right now, before it becomes the active one.</summary>
    public CoolingLevel? PendingCooling { get; set; }

    public CoolingLevel Cooling =>
        PendingCooling
        ?? (settings.Store.ActiveProfileId is { } id ? settings.Store.Profiles?.FirstOrDefault(p => p.Id == id)?.Cooling : null)
        ?? CoolingLevel.Off;

    public async Task<GodModeSettings.GodModeSettingsStore.Preset> FilterAsync(GodModeSettings.GodModeSettingsStore.Preset preset)
    {
        var cooling = Cooling;
        var capped = await ShouldCapAsync().ConfigureAwait(false);

        if (Log.Instance.IsTraceEnabled)
            Log.Instance.Trace($"Custom mode limits: cooling={cooling}, batteryCap={(capped ? $"{CapPercent}%" : "off")}.");

        var result = CoolingLimiter.Apply(preset, cooling);
        return capped ? BatteryTdpLimiter.Cap(result, CapPercent) : result;
    }

    /// <summary>The same tightening for display purposes.</summary>
    public GodModePreset Preview(GodModePreset preset, bool batteryCapped)
    {
        var result = CoolingLimiter.Apply(preset, Cooling);
        return batteryCapped ? BatteryTdpLimiter.Cap(result, CapPercent) : result;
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

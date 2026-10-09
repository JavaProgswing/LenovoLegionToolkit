using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Controllers.Profiles;
using LenovoLegionToolkit.Lib.Features;

namespace LenovoLegionToolkit.Lib.Controllers.Cooling;

/// <summary>Live environment: reads the Lenovo power mode and the battery TDP cap.</summary>
public class CoolModeEnvironment(PowerModeFeature powerModeFeature, BatteryTdpGuard batteryTdpGuard) : ICoolModeEnvironment
{
    public async Task<bool> IsCustomModeActiveAsync()
    {
        try
        {
            return await powerModeFeature.GetStateAsync().ConfigureAwait(false) == PowerModeState.GodMode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<int?> GetBatteryPowerCeilingAsync() =>
        await batteryTdpGuard.ShouldCapAsync().ConfigureAwait(false) ? batteryTdpGuard.CapPercent : null;
}

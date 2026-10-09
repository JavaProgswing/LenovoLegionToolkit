using System.Threading.Tasks;

namespace LenovoLegionToolkit.Lib.Controllers;

/// <summary>
/// The slice of <see cref="GPUOverclockController"/> the auto-OC controller depends on. Extracted so
/// the tuning/recovery orchestration can be dry-run with a fake (no NVAPI / no dGPU).
/// </summary>
public interface IGPUOverclockController
{
    Task<bool> IsSupportedAsync();
    void SaveState(bool enabled, GPUOverclockInfo info);
    Task ApplyStateAsync(bool force = false);
}

using System;
using System.Linq;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Profiles;
using LenovoLegionToolkit.Lib.Utils;
using Wpf.Ui.Controls;

namespace LenovoLegionToolkit.WPF.Utils;

/// <summary>Applies a mode from the UI and reports the outcome the same way everywhere.</summary>
public static class ProfileSwitcher
{
    private static bool _busy;

    public static async Task ApplyAsync(PowerProfile profile)
    {
        // Ignore impatient double clicks; the button shows that a switch is under way.
        if (_busy)
            return;

        _busy = true;
        try
        {
            var controller = IoCContainer.Resolve<PowerProfileController>();
            await ReportAsync(await Task.Run(() => controller.ApplyAsync(profile)));
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to apply profile {profile.Name}.", ex);
            await SnackbarHelper.ShowAsync($"Couldn't switch to {profile.Name}", ex.Message, SnackbarType.Error);
        }
        finally
        {
            _busy = false;
        }
    }

    public static Task ReportAsync(PowerProfileApplyResult result) => result.HasWarnings
        ? SnackbarHelper.ShowAsync($"{result.Profile.Name}: not everything applied", string.Join(Environment.NewLine, result.Notes.Take(3)), SnackbarType.Warning)
        : SnackbarHelper.ShowAsync($"{result.Profile.Name} is on", ProfileVisuals.Summary(result.Profile));
}

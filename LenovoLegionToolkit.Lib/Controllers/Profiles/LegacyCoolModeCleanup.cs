using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Controllers.GodMode;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.Lib.Utils;
using Newtonsoft.Json;

namespace LenovoLegionToolkit.Lib.Controllers.Profiles;

/// <summary>
/// One-time clean-up after the adaptive Cool Mode loop and thermal calibration were removed (2.33). Undoes
/// what an interrupted calibration left in the Custom presets and moves the old data files out of the way.
/// </summary>
public class LegacyCoolModeCleanup(GodModeSettings godModeSettings, GodModeController godModeController)
{
    public const string ArchiveFolder = "old-cool-mode";
    private const string CalibrationFile = "thermal_characterization.json";
    private const string RecoveryFile = "thermal_characterization_snapshot.json";

    private static readonly string[] Files =
    [
        "cool_mode.json", "cool_mode_log.csv", "cool_model.json", CalibrationFile, RecoveryFile,
        "thermal_profile.json", "thermal_samples.csv"
    ];

    public async Task RunAsync()
    {
        var folder = Folders.AppData;
        if (!Files.Any(f => File.Exists(Path.Combine(folder, f))))
            return;

        await RestoreInterruptedCalibrationAsync(Path.Combine(folder, RecoveryFile)).ConfigureAwait(false);

        if (File.Exists(Path.Combine(folder, CalibrationFile)))
            RepairFanTables();

        Archive(folder);
    }

    /// <summary>
    /// Calibration measured with one fixed fan level (3, 5 or 8) at every temperature. A preset still holding
    /// such a table would never speed its fans up as the chip gets hotter.
    /// </summary>
    public static bool IsCalibrationFanTable(FanTable table)
    {
        var t = table.GetTable();
        return t[0] is 3 or 5 or 8 && t.Take(8).All(v => v == t[0]) && t[8] >= t[0] && t[9] < 10;
    }

    private async Task RestoreInterruptedCalibrationAsync(string path)
    {
        if (!File.Exists(path))
            return;

        try
        {
            var snapshot = JsonConvert.DeserializeObject<GodModeState>(await File.ReadAllTextAsync(path).ConfigureAwait(false));
            if (snapshot.Presets is { Count: > 0 })
                await godModeController.SetStateAsync(snapshot).ConfigureAwait(false);
            Log.Instance.Lifecycle("Restored the Custom presets saved before an interrupted calibration.");
        }
        catch (Exception ex)
        {
            Log.Instance.Lifecycle($"Could not restore the presets of an interrupted calibration: {ex.Message}");
        }
    }

    private void RepairFanTables()
    {
        var store = godModeSettings.Store;
        var damaged = store.Presets.Where(p => p.Value.FanTable is { } t && IsCalibrationFanTable(t)).Select(p => p.Key).ToList();
        if (damaged.Count == 0)
            return;

        foreach (var id in damaged)
        {
            store.Presets[id] = store.Presets[id] with { FanTable = new FanTable([1, 2, 3, 4, 5, 6, 7, 8, 9, 10]) };
            Log.Instance.Lifecycle($"Custom preset \"{store.Presets[id].Name}\" still had a flat calibration fan curve - reset it to the default curve.");
        }

        godModeSettings.SynchronizeStore();
    }

    private static void Archive(string folder)
    {
        try
        {
            var target = Path.Combine(folder, ArchiveFolder);
            Directory.CreateDirectory(target);
            foreach (var file in Files)
            {
                var source = Path.Combine(folder, file);
                if (File.Exists(source))
                    File.Move(source, Path.Combine(target, file), true);
            }
        }
        catch (Exception ex)
        {
            Log.Instance.Lifecycle($"Could not archive old Cool Mode files: {ex.Message}");
        }
    }
}

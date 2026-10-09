using System;

namespace LenovoLegionToolkit.Lib.Settings;

public class ThermalCharacterizationSettings()
    : AbstractSettings<ThermalCharacterizationSettings.ThermalCharacterizationSettingsStore>("thermal_characterization.json")
{
    public class ThermalCharacterizationSettingsStore
    {
        /// <summary>Set while a characterization sweep is running; lets the UI surface/abort an interrupted run.</summary>
        public bool InProgress { get; set; }

        /// <summary>Path to Cinebench.exe used as the sustained load (optional; empty => bring your own load).</summary>
        public string? CinebenchPath { get; set; }

        public DateTime? LastRunUtc { get; set; }

        public int LastSampleCount { get; set; }

        public bool LastRunSucceeded { get; set; }

        public string? LastError { get; set; }

        /// <summary>Cinebench score captured during the last CPU pass (pts), if the load reported one.</summary>
        public int? LastCpuScore { get; set; }

        /// <summary>Cinebench score captured during the last GPU pass (pts), if the load reported one.</summary>
        public int? LastGpuScore { get; set; }
    }
}

using LenovoLegionToolkit.Lib.Controllers.Cooling;

namespace LenovoLegionToolkit.Lib.Settings;

public class CoolModeSettings() : AbstractSettings<CoolModeSettings.CoolModeSettingsStore>("cool_mode.json")
{
    public class CoolModeSettingsStore
    {
        public bool Enabled { get; set; }

        /// <summary>When true, each tick is logged to cool_mode_log.csv for offline model training.</summary>
        public bool LoggingEnabled { get; set; }

        /// <summary>CPU/GPU/Balanced focus crossed with Cool/Performance intent.</summary>
        public PerformanceMode Mode { get; set; } = PerformanceMode.Default;

        public CoolModeConfig Config { get; set; } = new();
    }
}

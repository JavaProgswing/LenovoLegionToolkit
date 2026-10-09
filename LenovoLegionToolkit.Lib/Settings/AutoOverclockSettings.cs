using LenovoLegionToolkit.Lib.Controllers.AutoOverclock;

namespace LenovoLegionToolkit.Lib.Settings;

public class AutoOverclockSettings() : AbstractSettings<AutoOverclockSettings.AutoOverclockSettingsStore>("auto_oc.json")
{
    public class AutoOverclockSettingsStore
    {
        /// <summary>
        /// True while a probe is applied but not yet confirmed. If the app starts and finds this
        /// set, the previous run crashed mid-probe and the offsets are backed off to safety.
        /// </summary>
        public bool InProgress { get; set; }

        public OcPhase Phase { get; set; } = OcPhase.Core;
        public int CoreDeltaMhz { get; set; }
        public int MemoryDeltaMhz { get; set; }
        public int LastStableCoreDeltaMhz { get; set; }
        public int LastStableMemoryDeltaMhz { get; set; }
    }
}

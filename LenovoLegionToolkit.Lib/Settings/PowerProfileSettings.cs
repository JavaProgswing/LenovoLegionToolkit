using System;
using System.Collections.Generic;
using LenovoLegionToolkit.Lib.Controllers.Profiles;

namespace LenovoLegionToolkit.Lib.Settings;

public class PowerProfileSettings() : AbstractSettings<PowerProfileSettings.PowerProfileSettingsStore>("power_profiles.json")
{
    public class PowerProfileSettingsStore
    {
        public List<PowerProfile> Profiles { get; set; } = PowerProfileDefaults.All();

        public Guid? ActiveProfileId { get; set; }

        /// <summary>Switch profile automatically when the charger is plugged in or removed.</summary>
        public bool AutoSwitchEnabled { get; set; }

        /// <summary>Power source the last time the app looked. Tells a start whether the charger changed meanwhile.</summary>
        public bool? LastOnBattery { get; set; }

        public Guid? AcProfileId { get; set; } = PowerProfileDefaults.BalancedId;

        public Guid? BatteryProfileId { get; set; } = PowerProfileDefaults.BatterySaverId;

        /// <summary>Allow Custom (GodMode) on battery, with its power limits capped to <see cref="BatteryTdpCapPercent"/>.</summary>
        public bool AllowCustomOnBattery { get; set; } = true;

        /// <summary>Upper bound for every Custom-mode power limit on battery, as % of the configurable range.</summary>
        public int BatteryTdpCapPercent { get; set; } = BatteryTdpLimiter.DefaultCapPercent;

        /// <summary>On battery, switch to <see cref="LowBatteryProfileId"/> once the charge falls to <see cref="LowBatteryThresholdPercent"/>.</summary>
        public bool LowBatterySwitchEnabled { get; set; }

        public int LowBatteryThresholdPercent { get; set; } = 20;

        public Guid? LowBatteryProfileId { get; set; } = PowerProfileDefaults.BatterySaverId;

        /// <summary>Measured battery draw per profile id. Replaced as a whole, never changed in place.</summary>
        public Dictionary<Guid, BatteryUsage> BatteryUsage { get; set; } = [];

        /// <summary>Original Windows values captured before a profile first changed them, so "Leave" can restore them.</summary>
        public SystemTweakBaseline Baseline { get; set; } = new();
    }

    public class SystemTweakBaseline
    {
        public int? EnergySaverThresholdDc { get; set; }
        public int? CpuBoostModeAc { get; set; }
        public int? CpuBoostModeDc { get; set; }
        public TweakMemory<HybridModeState>? Hybrid { get; set; }

        /// <summary>Refresh rates in Hz.</summary>
        public TweakMemory<int>? RefreshRate { get; set; }
        public TweakMemory<OverDriveState>? OverDrive { get; set; }
    }

    protected override PowerProfileSettingsStore Default => new();
}

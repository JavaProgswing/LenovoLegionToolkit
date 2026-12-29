using System;
using System.Linq;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Keybind;
using LenovoLegionToolkit.Lib.Controllers.Profiles;
using LenovoLegionToolkit.Lib.Controllers.Telemetry;
using LenovoLegionToolkit.Lib.Settings;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Xunit;

namespace LenovoLegionToolkit.Tests;

public class StartupProfileRuleTests
{
    private static readonly Guid Active = Guid.NewGuid();
    private static readonly Guid Ac = Guid.NewGuid();
    private static readonly Guid Battery = Guid.NewGuid();

    private static Guid? Choose(bool onBattery, bool? last, bool signIn, bool auto = true) =>
        StartupProfileRule.Choose(auto, onBattery, last, signIn, Active, Ac, Battery);

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public void BootOnBattery_AlwaysUsesBatteryProfile(bool? last) => Assert.Equal(Battery, Choose(true, last, true));

    [Fact]
    public void BootOnCharger_AfterBattery_UsesChargerProfile() => Assert.Equal(Ac, Choose(false, true, true));

    [Fact]
    public void BootOnCharger_SameSource_KeepsLastPick() => Assert.Equal(Active, Choose(false, false, true));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AppRestart_SameSource_RespectsManualPick(bool onBattery) => Assert.Null(Choose(onBattery, onBattery, false));

    [Fact]
    public void UnpluggedWhileAppWasClosed_UsesBatteryProfile() => Assert.Equal(Battery, Choose(true, false, false));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AutoSwitchOff_NeverChanges(bool onBattery) => Assert.Null(Choose(onBattery, !onBattery, true, false));
}

public class CoolingLimiterTests
{
    private static GodModePreset Preset() => new()
    {
        Name = "Test",
        CPULongTermPowerLimit = new StepperValue(80, 40, 100, 5, [], null),
        CPUTemperatureLimit = new StepperValue(97, 70, 100, 1, [], null),
        GPUTemperatureLimit = new StepperValue(72, 70, 90, 1, [], null)
    };

    [Fact]
    public void Off_ChangesNothing()
    {
        var preset = Preset();
        Assert.Equal(preset, CoolingLimiter.Apply(preset, CoolingLevel.Off));
    }

    [Theory]
    [InlineData(CoolingLevel.Cool)]
    [InlineData(CoolingLevel.Coolest)]
    public void Limits_AreOnlyLowered_AndStayInRange(CoolingLevel level)
    {
        var before = Preset();
        var after = CoolingLimiter.Apply(before, level);
        Assert.InRange(after.CPULongTermPowerLimit!.Value.Value, 40, before.CPULongTermPowerLimit!.Value.Value);
        Assert.InRange(after.CPUTemperatureLimit!.Value.Value, 70, 96);
        Assert.InRange(after.GPUTemperatureLimit!.Value.Value, 70, 72);
    }

    [Fact]
    public void Coolest_IsAtLeastAsStrictAsCool()
    {
        var cool = CoolingLimiter.Apply(Preset(), CoolingLevel.Cool);
        var coolest = CoolingLimiter.Apply(Preset(), CoolingLevel.Coolest);
        Assert.True(coolest.CPUTemperatureLimit!.Value.Value < cool.CPUTemperatureLimit!.Value.Value);
        Assert.True(coolest.CPULongTermPowerLimit!.Value.Value <= cool.CPULongTermPowerLimit!.Value.Value);
    }

    [Fact]
    public void Fans_AreOnlyRaised_UpToTheMaximum()
    {
        ushort[] before = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
        var after = CoolingLimiter.RaiseFans(new FanTable(before), 2)!.Value.GetTable();
        Assert.All(before.Zip(after), p => Assert.InRange(p.Second, p.First, (ushort)10));
        Assert.Equal(3, after[0]);
    }
}

public class TweakMemoryTests
{
    [Fact]
    public void DontChange_RestoresWhatTheProfileReplaced()
    {
        var (write, memory) = TweakMemory.Resolve(HybridModeState.On, HybridModeState.OnIGPUOnly, null);
        Assert.Equal(HybridModeState.OnIGPUOnly, write);
        var (restore, after) = TweakMemory.Resolve<HybridModeState>(HybridModeState.OnIGPUOnly, null, memory);
        Assert.Equal(HybridModeState.On, restore);
        Assert.Null(after);
    }

    [Fact]
    public void ChangedByHand_IsNotUndone()
    {
        var memory = new TweakMemory<HybridModeState>(HybridModeState.On, HybridModeState.OnIGPUOnly);
        var (write, after) = TweakMemory.Resolve<HybridModeState>(HybridModeState.OnAuto, null, memory);
        Assert.Null(write);
        Assert.Null(after);
    }

    [Fact]
    public void SecondProfile_KeepsTheFirstOriginal()
    {
        var (_, first) = TweakMemory.Resolve(165, 60, (TweakMemory<int>?)null);
        var (_, second) = TweakMemory.Resolve(60, 120, first);
        Assert.Equal(165, second!.Original);
    }
}

public class ProfileMigrationTests
{
    private static readonly JsonSerializerSettings Json = new() { Converters = { new StringEnumConverter() } };

    [Fact]
    public void OldCoolMode_BecomesCooling_AndIsNotWrittenAgain()
    {
        var profile = JsonConvert.DeserializeObject<PowerProfile>("{\"Name\":\"Cool\",\"Kind\":\"Cool\",\"CoolMode\":true}", Json)!;
        Assert.Equal(CoolingLevel.Cool, profile.Cooling);

        var written = JsonConvert.SerializeObject(profile, Json);
        Assert.DoesNotContain("CoolMode", written);
        Assert.Equal(profile, JsonConvert.DeserializeObject<PowerProfile>(written, Json));
    }

    [Fact]
    public void OldKeybinds_StillLoad_AndMapToProfiles()
    {
        var action = JsonConvert.DeserializeObject<KeybindAction>("\"SetCoolCpu\"", Json);
        Assert.Equal(KeybindAction.SetProfileCool, KeybindActions.Current(action));
    }

    [Fact]
    public void EveryOfferedAction_HasAReadableName() =>
        Assert.All(KeybindActions.Selectable, a => Assert.NotEqual(a.ToString(), KeybindActions.DisplayName(a)));
}

public class CalibrationFanTableTests
{
    [Fact]
    public void FlatCalibrationTables_AreRecognised()
    {
        Assert.True(LegacyCoolModeCleanup.IsCalibrationFanTable(new FanTable([3, 3, 3, 3, 3, 3, 3, 3, 3, 5])));
        Assert.True(LegacyCoolModeCleanup.IsCalibrationFanTable(new FanTable([5, 5, 5, 5, 5, 5, 5, 5, 5, 5])));
    }

    [Fact]
    public void NormalCurves_AreLeftAlone()
    {
        Assert.False(LegacyCoolModeCleanup.IsCalibrationFanTable(new FanTable([1, 2, 3, 4, 5, 6, 7, 8, 9, 10])));
        Assert.False(LegacyCoolModeCleanup.IsCalibrationFanTable(new FanTable([1, 1, 1, 1, 1, 1, 3, 5, 7, 9])));
        Assert.False(LegacyCoolModeCleanup.IsCalibrationFanTable(new FanTable([3, 3, 3, 4, 5, 6, 7, 8, 9, 10])));
    }
}

public class ThermalStateTests
{
    private static SensorData Die(int load, int clock, int temperature) => new(load, 100, clock, 4800, -1, -1, temperature, 100, 3000, 5000);

    [Fact]
    public void LowClock_WhenCool_IsNotThrottling() => Assert.False(ThermalState.IsThrottling(Die(90, 2400, 65), null));

    [Fact]
    public void LowClock_AtTheLimit_IsThrottling()
    {
        Assert.True(ThermalState.IsThrottling(Die(90, 2400, 95), null));
        Assert.True(ThermalState.IsThrottling(Die(90, 2400, 80), 80));
    }

    [Fact]
    public void Idle_OrUnknown_IsNotThrottling()
    {
        Assert.False(ThermalState.IsThrottling(Die(10, 800, 95), null));
        Assert.False(ThermalState.IsThrottling(SensorData.Empty, null));
    }
}

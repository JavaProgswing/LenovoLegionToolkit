using System;
using LenovoLegionToolkit.Lib.Controllers.Profiles;
using Xunit;

namespace LenovoLegionToolkit.Tests;

public class LowBatteryRuleTests
{
    private static readonly Guid Saver = PowerProfileDefaults.BatterySaverId;
    private static readonly Guid Balanced = PowerProfileDefaults.BalancedId;

    [Fact]
    public void FiresOnce_AtThreshold_OnBattery()
    {
        var rule = new LowBatteryRule();
        Assert.False(rule.ShouldSwitch(true, true, 35, 20, Balanced, Saver));
        Assert.True(rule.ShouldSwitch(true, true, 20, 20, Balanced, Saver));
        // User picked Balanced again by hand: respected for the rest of this discharge.
        Assert.False(rule.ShouldSwitch(true, true, 15, 20, Balanced, Saver));
    }

    [Fact]
    public void Replug_ResetsLatch()
    {
        var rule = new LowBatteryRule();
        Assert.True(rule.ShouldSwitch(true, true, 10, 20, Balanced, Saver));
        Assert.False(rule.ShouldSwitch(true, false, 12, 20, Balanced, Saver));
        Assert.False(rule.Latched);
        Assert.True(rule.ShouldSwitch(true, true, 18, 20, Balanced, Saver));
    }

    [Fact]
    public void AlreadyOnTarget_DoesNotReapply_ButLatches()
    {
        var rule = new LowBatteryRule();
        Assert.False(rule.ShouldSwitch(true, true, 10, 20, Saver, Saver));
        Assert.True(rule.Latched);
    }

    [Fact]
    public void Disabled_OrNoTarget_OrOnAc_NeverFires()
    {
        var rule = new LowBatteryRule();
        Assert.False(rule.ShouldSwitch(false, true, 5, 20, Balanced, Saver));
        Assert.False(rule.ShouldSwitch(true, true, 5, 20, Balanced, null));
        Assert.False(rule.ShouldSwitch(true, false, 5, 20, Balanced, Saver));
    }

    [Fact]
    public void Threshold_IsClamped()
    {
        var rule = new LowBatteryRule();
        // 90% threshold clamps to 50%: 60% must not fire.
        Assert.False(rule.ShouldSwitch(true, true, 60, 90, Balanced, Saver));
        Assert.True(rule.ShouldSwitch(true, true, 50, 90, Balanced, Saver));
    }
}

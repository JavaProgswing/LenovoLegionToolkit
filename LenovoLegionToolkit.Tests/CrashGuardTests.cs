using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using LenovoLegionToolkit.Lib.Utils;
using Xunit;

namespace LenovoLegionToolkit.Tests;

public class CrashGuardTests
{
    [Fact]
    public void DwmCompositionDisabled_IsBenign() =>
        Assert.True(CrashGuard.IsBenignUiException(new COMException("Desktop composition is disabled", CrashGuard.DwmCompositionDisabled)));

    [Fact]
    public void WrappedDwmFault_IsBenign() =>
        Assert.True(CrashGuard.IsBenignUiException(new InvalidOperationException("outer", new COMException("x", CrashGuard.DwmCompositionDisabled))));

    [Fact]
    public void Cancellation_IsBenign()
    {
        Assert.True(CrashGuard.IsBenignUiException(new OperationCanceledException()));
        Assert.True(CrashGuard.IsBenignUiException(new AggregateException(new System.Threading.Tasks.TaskCanceledException())));
    }

    [Fact]
    public void PenimcDllMissing_IsBenign() =>
        Assert.True(CrashGuard.IsBenignUiException(new DllNotFoundException("Unable to load Penimc.dll")));

    [Fact]
    public void UnrelatedDllMissing_IsNotBenign() =>
        Assert.False(CrashGuard.IsBenignUiException(new DllNotFoundException("Unable to load nvapi64.dll")));

    [Fact]
    public void OrdinaryBugs_AreNotBenign()
    {
        Assert.False(CrashGuard.IsBenignUiException(new NullReferenceException()));
        Assert.False(CrashGuard.IsBenignUiException(new COMException("other", unchecked((int)0x80004005))));
        Assert.False(CrashGuard.IsBenignUiException(new Win32Exception(5)));
    }

    [Fact]
    public void ShouldRestart_AllowsThreeInTenMinutes()
    {
        var now = new DateTime(2026, 10, 16, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(CrashGuard.ShouldRestart([], now));
        Assert.True(CrashGuard.ShouldRestart([now.AddMinutes(-1), now.AddMinutes(-2)], now));
        Assert.False(CrashGuard.ShouldRestart([now.AddMinutes(-1), now.AddMinutes(-2), now.AddMinutes(-3)], now));
    }

    [Fact]
    public void ShouldRestart_IgnoresOldRestarts()
    {
        var now = new DateTime(2026, 10, 16, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(CrashGuard.ShouldRestart([now.AddMinutes(-11), now.AddMinutes(-20), now.AddMinutes(-30)], now));
    }

    [Fact]
    public void FaultBudget_TripsAfterFiveInWindow_AndRecovers()
    {
        var faults = new List<DateTime>();
        var t = new DateTime(2026, 10, 16, 12, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 5; i++)
            Assert.True(CrashGuard.WithinFaultBudget(faults, t.AddSeconds(i)));
        Assert.False(CrashGuard.WithinFaultBudget(faults, t.AddSeconds(6)));

        // Two minutes later the old faults have aged out.
        Assert.True(CrashGuard.WithinFaultBudget(faults, t.AddMinutes(3)));
    }
}

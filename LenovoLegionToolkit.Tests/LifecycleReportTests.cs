using LenovoLegionToolkit.Lib.Utils;
using Xunit;

namespace LenovoLegionToolkit.Tests;

public class LifecycleReportTests
{
    [Fact]
    public void Empty_IsNone() => Assert.Equal(PreviousExitKind.None, LifecycleReport.Analyze([]).Kind);

    [Fact]
    public void ShutdownWithExitZero_IsClean()
    {
        var r = LifecycleReport.Analyze([
            "2026-10-16 21:13:58.100 [pid 10] Start v2.31.0.0 args=[--minimized]",
            "2026-10-16 22:00:00.000 [pid 10] Shutdown requested by TrayHelper.InitializeStaticItems.",
            "2026-10-16 22:00:01.000 [pid 10] Exit (code 0)."
        ]);
        Assert.Equal(PreviousExitKind.Clean, r.Kind);
        Assert.Equal("closed from the tray menu", r.Detail);
        Assert.False(r.WasUnexpected);
    }

    [Fact]
    public void NoExitLine_IsUnexpected()
    {
        var r = LifecycleReport.Analyze([
            "2026-10-16 21:13:58.100 [pid 10] Start v2.31.0.0 args=[]",
            "2026-10-16 21:20:00.000 [pid 10] Display settings changed."
        ]);
        Assert.Equal(PreviousExitKind.Unexpected, r.Kind);
        Assert.True(r.WasUnexpected);
    }

    [Fact]
    public void EndedInSuspend_HintsBattery()
    {
        var r = LifecycleReport.Analyze([
            "2026-10-16 21:13:58.100 [pid 10] Start v2.31.0.0 args=[]",
            "2026-10-16 23:00:00.000 [pid 10] Power: Suspend."
        ]);
        Assert.Equal(PreviousExitKind.Unexpected, r.Kind);
        Assert.Contains("sleep", r.Detail);
    }

    [Fact]
    public void UnhandledException_IsCrashed_WithMessage()
    {
        var r = LifecycleReport.Analyze([
            "2026-10-16 21:13:58.100 [pid 10] Start v2.31.0.0 args=[]",
            "2026-10-16 21:30:00.000 [pid 10] AppDomain_UnhandledException: NullReferenceException: Object reference not set",
            "2026-10-16 21:30:00.100 [pid 10] Crashed - relaunched a new instance."
        ]);
        Assert.Equal(PreviousExitKind.Crashed, r.Kind);
        Assert.Contains("NullReferenceException", r.Detail);
        Assert.Contains("restarted automatically", r.Detail);
    }

    [Fact]
    public void RecoveredUiException_ThenCleanExit_IsClean()
    {
        var r = LifecycleReport.Analyze([
            "2026-10-16 21:13:58.100 [pid 10] Start v2.31.0.0 args=[]",
            "2026-10-16 21:30:00.000 [pid 10] Application_DispatcherUnhandledException: InvalidOperationException: x",
            "2026-10-16 21:30:00.010 [pid 10] Recovered from UI exception (1 in the last 2 min), kept running.",
            "2026-10-16 22:00:01.000 [pid 10] Exit (code 0)."
        ]);
        Assert.Equal(PreviousExitKind.Clean, r.Kind);
    }

    [Fact]
    public void NonZeroExitCode_IsCrashed()
    {
        var r = LifecycleReport.Analyze([
            "2026-10-16 21:13:58.100 [pid 10] Start v2.31.0.0 args=[]",
            "2026-10-16 21:14:30.000 [pid 10] Exit (code 201)."
        ]);
        Assert.Equal(PreviousExitKind.Crashed, r.Kind);
    }

    [Fact]
    public void HandoverInstance_DoesNotMaskRealRun()
    {
        var r = LifecycleReport.Analyze([
            "2026-10-16 21:13:58.100 [pid 10] Start v2.31.0.0 args=[--minimized]",
            "2026-10-16 21:40:00.000 [pid 22] Start v2.31.0.0 args=[]",
            "2026-10-16 21:40:00.050 [pid 22] Another instance is running - handing over to it and exiting.",
            "2026-10-16 21:40:00.100 [pid 22] Exit (code 0).",
            "2026-10-16 21:55:00.000 [pid 10] Display settings changed."
        ]);
        Assert.Equal(PreviousExitKind.Unexpected, r.Kind);
    }

    [Fact]
    public void SessionEnding_WithoutExit_IsClean()
    {
        var r = LifecycleReport.Analyze([
            "2026-10-16 21:13:58.100 [pid 10] Start v2.31.0.0 args=[]",
            "2026-10-16 23:59:00.000 [pid 10] Windows session ending (Shutdown)."
        ]);
        Assert.Equal(PreviousExitKind.Clean, r.Kind);
    }

    [Fact]
    public void UserRestart_BeforeExitWritten_IsClean()
    {
        var r = LifecycleReport.Analyze([
            "2026-10-16 21:13:58.100 [pid 10] Start v2.31.0.0 args=[]",
            "2026-10-16 21:20:00.000 [pid 10] Restart requested by user.",
            "2026-10-16 21:20:00.010 [pid 10] Shutdown requested by App.RestartAppAsync."
        ]);
        Assert.Equal(PreviousExitKind.Clean, r.Kind);
    }

    [Fact]
    public void GarbageLines_AreIgnored() =>
        Assert.Equal(PreviousExitKind.None, LifecycleReport.Analyze(["hello", "", "2026 bad line"]).Kind);
}

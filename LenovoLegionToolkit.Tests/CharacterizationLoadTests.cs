using System.Reflection;
using LenovoLegionToolkit.Lib.Controllers.Cooling;
using Xunit;

namespace LenovoLegionToolkit.Tests;

public class CharacterizationLoadTests
{
    [Fact]
    public void CpuArguments_RequestMultiCoreWorkload()
    {
        var method = typeof(CinebenchLoad).GetMethod("BuildArgs", BindingFlags.NonPublic | BindingFlags.Static);
        var args = (string)method!.Invoke(null, [CharacterizationLoadTarget.Cpu])!;

        Assert.Contains("g_cinebenchCpuXTest=true", args);
        Assert.DoesNotContain("g_cinebenchCpu1Test=true", args);
    }

    [Fact]
    public void GpuArguments_RequestGpuWorkload()
    {
        var method = typeof(CinebenchLoad).GetMethod("BuildArgs", BindingFlags.NonPublic | BindingFlags.Static);
        var args = (string)method!.Invoke(null, [CharacterizationLoadTarget.Gpu])!;

        Assert.Contains("g_cinebenchGPUTest=true", args);
    }
}

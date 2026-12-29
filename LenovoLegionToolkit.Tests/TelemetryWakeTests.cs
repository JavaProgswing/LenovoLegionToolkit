using System;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Controllers.Telemetry;
using Xunit;

namespace LenovoLegionToolkit.Tests;

public class TelemetryWakeTests
{
    [Fact]
    public async Task FastSubscriber_IsServed_EvenAfterSlowSubscriberStartedLongSleep()
    {
        // Only the Memory source: no hardware or other services are touched.
        var service = new TelemetryService(null!, null!, null!, null!, null!);
        using var slow = service.Subscribe(TimeSpan.FromMinutes(5), TelemetrySources.Memory);
        await Task.Delay(300);

        var samples = 0;
        service.Updated += (_, _) => Interlocked.Increment(ref samples);
        using var fast = service.Subscribe(TimeSpan.FromMilliseconds(500), TelemetrySources.Memory);

        await Task.Delay(1800);
        Assert.True(samples >= 2, $"expected the 500 ms subscriber to get samples, got {samples}");
    }
}

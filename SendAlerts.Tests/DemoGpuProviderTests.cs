using SendAlerts.Core.Interfaces;
using SendAlerts.Implementations;

namespace SendAlerts.Tests;

public class DemoGpuProviderTests
{
    [Fact]
    public void GetCurrentReading_ManyReadings_StayInRangeAndVary()
    {
        using var provider = new DemoGpuProvider();

        var readings = Enumerable.Range(0, 500).Select(_ => provider.GetCurrentReading()).ToList();

        Assert.All(readings, r =>
        {
            Assert.InRange(r.GpuUtilization, 35f, 65f);
            Assert.InRange(r.Temperature, 60f, 70f);
            Assert.InRange(r.PowerUsage, 125f, 175f);
            Assert.True(r.PowerUsage < provider.PowerLimit);
        });
        Assert.True(readings.Select(r => r.GpuUtilization).Distinct().Count() > 1);
        Assert.True(readings.Select(r => r.Temperature).Distinct().Count() > 1);
        Assert.True(readings.Select(r => r.PowerUsage).Distinct().Count() > 1);
    }

    [Fact]
    public void Provider_IsUsableAndRecognizableAsDemo()
    {
        using IGpuProvider provider = new DemoGpuProvider();

        Assert.True(provider.IsAvailable);
        Assert.Equal(HardwareMode.Gpu, provider.Mode);
        // Simulated values must never look like real ones
        Assert.Contains("Demo", provider.GetGpuName());
        Assert.Contains("Demo", provider.PrimaryMetricLabel);
        Assert.Contains("Demo", provider.TemperatureLabel);
        Assert.Contains("Demo", provider.SecondaryMetricLabel);
    }
}

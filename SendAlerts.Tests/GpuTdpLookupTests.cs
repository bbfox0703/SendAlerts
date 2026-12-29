using SendAlerts.Services;

namespace SendAlerts.Tests;

public class GpuTdpLookupTests
{
    [Theory]
    // Laptop and desktop variants of the same model
    [InlineData("NVIDIA GeForce RTX 4090", 450)]
    [InlineData("NVIDIA GeForce RTX 4090 Laptop GPU", 175)]
    [InlineData("NVIDIA GeForce RTX 3080 Ti", 350)]
    [InlineData("NVIDIA GeForce RTX 3080 Ti Laptop GPU", 150)]
    [InlineData("NVIDIA GeForce RTX 3060", 170)]
    [InlineData("NVIDIA GeForce RTX 3060 Laptop GPU", 130)]
    // The most specific entry wins
    [InlineData("NVIDIA GeForce RTX 3070", 220)]
    [InlineData("NVIDIA GeForce RTX 3070 Ti", 290)]
    [InlineData("NVIDIA GeForce RTX 4070 Ti SUPER", 285)]
    [InlineData("NVIDIA GeForce RTX 4070 SUPER", 220)]
    [InlineData("NVIDIA GeForce RTX 2060 SUPER", 175)]
    [InlineData("NVIDIA GeForce RTX 2060", 160)]
    [InlineData("NVIDIA GeForce RTX 2080 Super Laptop GPU", 150)]
    [InlineData("NVIDIA GeForce RTX 5090", 575)]
    [InlineData("NVIDIA GeForce RTX 5080", 360)]
    [InlineData("NVIDIA GeForce RTX 5060", 145)]
    [InlineData("NVIDIA GeForce RTX 4070", 200)]
    [InlineData("NVIDIA TITAN RTX", 280)]
    // The 10 series is named GTX, not RTX
    [InlineData("NVIDIA GeForce GTX 1080 Ti", 250)]
    [InlineData("NVIDIA GeForce GTX 1080", 180)]
    [InlineData("NVIDIA GeForce GTX 1070 Ti", 180)]
    [InlineData("NVIDIA GeForce GTX 1070", 150)]
    [InlineData("NVIDIA GeForce GTX 1060 6GB", 120)]
    [InlineData("NVIDIA GeForce GTX 1050 Ti", 75)]
    [InlineData("NVIDIA GeForce GTX 1050", 75)]
    public void FindTdp_KnownGpu_ReturnsTdpOfThatModel(string gpuName, int expected)
    {
        Assert.Equal(expected, GpuTdpLookup.FindTdp(gpuName));
    }

    [Fact]
    public void FindTdp_IgnoresCase()
    {
        Assert.Equal(175, GpuTdpLookup.FindTdp("nvidia geforce rtx 4090 laptop gpu"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("AMD Radeon RX 7900 XTX")]
    [InlineData("Demo GPU (No NVML)")]
    [InlineData("NVIDIA GeForce RTX")]
    [InlineData("NVIDIA T4090")]
    public void FindTdp_UnknownGpu_ReturnsNull(string? gpuName)
    {
        Assert.Null(GpuTdpLookup.FindTdp(gpuName!));
    }
}

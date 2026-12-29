using SendAlerts.Core.Interfaces;
using SendAlerts.Implementations;
using SendAlerts.Models;
using SendAlerts.Services;

namespace SendAlerts.Tests;

/// <summary>
/// The chart steps v2 -> v3 -> v4, which depend on ServiceLocator.GpuProvider
/// </summary>
[Collection(GlobalStateCollection.Name)]
public sealed class SettingsMigratorChartTests : IDisposable
{
    private readonly IGpuProvider? _originalProvider = ServiceLocator.GpuProvider;

    public SettingsMigratorChartTests() => ServiceLocator.GpuProvider = null;

    public void Dispose() => ServiceLocator.GpuProvider = _originalProvider;

    [Fact]
    public void Migrate_V2HwinfoChart_BecomesChartSource()
    {
        var settings = new AppSettings
        {
            SettingsVersion = 2, HwinfoChartEnabled = true, HwinfoSelectedSensor = "CPU", HwinfoSelectedEntry = "Tdie"
        };

        Assert.True(SettingsMigrator.Migrate(settings));

        Assert.Equal(ChartSourceType.HWiNFO, settings.ChartSource);
        Assert.Equal("CPU", settings.ChartSelectedSensor);
        Assert.Equal("Tdie", settings.ChartSelectedEntry);
    }

    [Fact]
    public void Migrate_V2WithChartSourceAlreadySet_KeepsIt()
    {
        var settings = new AppSettings
        {
            SettingsVersion = 2,
            HwinfoChartEnabled = true, HwinfoSelectedSensor = "old", HwinfoSelectedEntry = "old",
            ChartSource = ChartSourceType.LibreHardwareMonitor, ChartSelectedSensor = "GPU", ChartSelectedEntry = "Hot Spot"
        };

        SettingsMigrator.Migrate(settings);

        Assert.Equal(ChartSourceType.LibreHardwareMonitor, settings.ChartSource);
        Assert.Equal("GPU", settings.ChartSelectedSensor);
        Assert.Equal("Hot Spot", settings.ChartSelectedEntry);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, false)] // Nothing changed, so nothing has to be saved
    public void Migrate_NoProviderAndNoSlots_StopsAtV3(int version, bool expectedChanged)
    {
        var settings = new AppSettings { SettingsVersion = version };

        Assert.Equal(expectedChanged, SettingsMigrator.Migrate(settings));

        Assert.Equal(3, settings.SettingsVersion);
        Assert.Empty(settings.ChartSlots);
        Assert.True(SettingsMigrator.NeedsMigration(settings));
    }

    [Theory]
    [InlineData(HardwareMode.Gpu,
        BuiltInChartPreset.GpuCoreUtilization, BuiltInChartPreset.GpuTemperature, BuiltInChartPreset.GpuPowerUsage)]
    [InlineData(HardwareMode.CpuNetwork,
        BuiltInChartPreset.CpuUtilization, BuiltInChartPreset.MemoryUsage, BuiltInChartPreset.NetworkIO)]
    public void Migrate_DeferredV3WithProvider_CreatesSlotsForItsMode(
        HardwareMode mode, BuiltInChartPreset first, BuiltInChartPreset second, BuiltInChartPreset third)
    {
        var settings = new AppSettings { SettingsVersion = 3 };
        SettingsMigrator.Migrate(settings);
        ServiceLocator.GpuProvider = mode == HardwareMode.Gpu ? new DemoGpuProvider() : new CpuProvider();

        Assert.True(SettingsMigrator.Migrate(settings));

        Assert.Equal(4, settings.SettingsVersion);
        Assert.Equal(4, settings.ChartSlots.Count);
        Assert.All(settings.ChartSlots.Take(3), s => Assert.Equal(ChartSlotSourceType.BuiltIn, s.SourceType));
        Assert.Equal([first, second, third], settings.ChartSlots.Take(3).Select(s => s.BuiltInPreset));
        Assert.Equal(ChartSlotSourceType.Off, settings.ChartSlots[3].SourceType);
    }

    [Fact]
    public void Migrate_V2HwinfoChartWithProvider_BecomesFourthSlot()
    {
        ServiceLocator.GpuProvider = new DemoGpuProvider();
        var settings = new AppSettings
        {
            SettingsVersion = 2, HwinfoChartEnabled = true, HwinfoSelectedSensor = "CPU", HwinfoSelectedEntry = "Tdie"
        };

        SettingsMigrator.Migrate(settings);

        Assert.Equal(4, settings.ChartSlots.Count);
        var slot = settings.ChartSlots[3];
        Assert.Equal(ChartSlotSourceType.External, slot.SourceType);
        Assert.Equal(ChartSourceType.HWiNFO, slot.ExternalSource);
        Assert.Equal("CPU", slot.SensorName);
        Assert.Equal("Tdie", slot.SensorEntry);
    }

    [Theory]
    [InlineData(ChartSourceType.Off, "CPU", "Tdie")]
    [InlineData(ChartSourceType.HWiNFO, null, "Tdie")]
    [InlineData(ChartSourceType.HWiNFO, "CPU", "")]
    public void Migrate_V3IncompleteChartSelection_FourthSlotIsOff(ChartSourceType source, string? sensor, string? entry)
    {
        ServiceLocator.GpuProvider = new DemoGpuProvider();
        var settings = new AppSettings
        {
            SettingsVersion = 3, ChartSource = source, ChartSelectedSensor = sensor, ChartSelectedEntry = entry
        };

        SettingsMigrator.Migrate(settings);

        Assert.Equal(4, settings.ChartSlots.Count);
        Assert.Equal(ChartSlotSourceType.Off, settings.ChartSlots[3].SourceType);
    }

    [Fact]
    public void Migrate_V3WithSlots_KeepsThemWithoutProvider()
    {
        var slot = new ChartSlotConfig { SourceType = ChartSlotSourceType.BuiltIn, BuiltInPreset = BuiltInChartPreset.NetworkIO };
        var settings = new AppSettings { SettingsVersion = 3, ChartSlots = [slot] };

        Assert.True(SettingsMigrator.Migrate(settings));

        Assert.Equal(4, settings.SettingsVersion);
        Assert.Same(slot, Assert.Single(settings.ChartSlots));
    }

    [Fact]
    public void InitializeDefaultGroups_LegacyFieldsAlreadyMigrated_CreatesGroups()
    {
        // The legacy fields stay in the file after the v1 -> v2 step and must not block this
        var settings = new AppSettings { SettingsVersion = 4, CommandLineAlertEnabled = true, CommandLineAlertCommand = "echo" };

        Assert.True(SettingsMigrator.NeedsDefaultGroups(settings));
        Assert.True(SettingsMigrator.InitializeDefaultGroups(settings));
        Assert.Equal(4, settings.AlertGroups.Count);
    }

    private sealed class CpuProvider : IGpuProvider
    {
        public bool IsAvailable => true;
        public float PowerLimit => 0;
        public HardwareMode Mode => HardwareMode.CpuNetwork;
        public string PrimaryMetricLabel => "";
        public string TemperatureLabel => "";
        public string TemperatureUnit => "";
        public string SecondaryMetricLabel => "";
        public string SecondaryMetricUnit => "";
        public string GetGpuName() => "CPU";
        public GpuReading GetCurrentReading() => new(0, 0, 0, DateTime.UnixEpoch);
        public void Dispose() { }
    }
}

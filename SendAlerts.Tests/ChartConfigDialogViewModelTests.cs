using SendAlerts.Core.Interfaces;
using SendAlerts.Models;
using SendAlerts.Services;
using SendAlerts.ViewModels;

namespace SendAlerts.Tests;

[Collection(GlobalStateCollection.Name)]
public sealed class ChartConfigDialogViewModelTests : IDisposable
{
    private readonly ViewModelTestScope _scope = new();

    // Not initialized: no hardware is read and no timer runs
    private readonly MainViewModel _main = new(initialize: false);

    public void Dispose()
    {
        _main.Dispose();
        _scope.Dispose();
    }

    private static ChartSlotConfig BuiltIn(BuiltInChartPreset preset)
        => new() { SourceType = ChartSlotSourceType.BuiltIn, BuiltInPreset = preset };

    private static ChartSlotConfig External(ChartSourceType source, string sensor, string entry)
        => new() { SourceType = ChartSlotSourceType.External, ExternalSource = source, SensorName = sensor, SensorEntry = entry };

    private static FakeSensorProvider Sensors(string sensor)
    {
        var provider = new FakeSensorProvider();
        provider.Add(sensor, "Fan1", "Front Fan", "RPM", 900);
        provider.Add(sensor, "Temp1", "Water", "C", 30);
        return provider;
    }

    [Fact]
    public void Constructor_Presets_ShowUsedAndUnavailable()
    {
        ServiceLocator.ProvidersByMode[HardwareMode.CpuNetwork] = new FakeHardwareProvider(HardwareMode.CpuNetwork);
        _main.ApplySlotConfig(0, BuiltIn(BuiltInChartPreset.CpuUtilization), save: false);
        _main.ApplySlotConfig(1, BuiltIn(BuiltInChartPreset.MemoryUsage), save: false);

        var vm = new ChartConfigDialogViewModel(1, _main);

        PresetItem Preset(BuiltInChartPreset p) => vm.PresetItems.Single(i => i.Preset == p);
        Assert.DoesNotContain(vm.PresetItems, i => i.Preset == BuiltInChartPreset.None);
        Assert.False(Preset(BuiltInChartPreset.CpuUtilization).IsEnabled);
        Assert.Equal("CPU Utilization  (Chart 1)", Preset(BuiltInChartPreset.CpuUtilization).FullDisplay);
        Assert.False(Preset(BuiltInChartPreset.GpuTemperature).IsEnabled);
        Assert.Equal("GPU Temperature  (N/A)", Preset(BuiltInChartPreset.GpuTemperature).FullDisplay);
        // The preset of the slot itself stays selectable
        Assert.True(Preset(BuiltInChartPreset.MemoryUsage).IsEnabled);
        Assert.Equal("Memory Usage", Preset(BuiltInChartPreset.MemoryUsage).FullDisplay);
        Assert.Same(Preset(BuiltInChartPreset.MemoryUsage), vm.SelectedPreset);
        Assert.True(vm.IsBuiltInSelected);
    }

    [Fact]
    public void TryBuildResult_BuiltIn_RequiresEnabledPreset()
    {
        ServiceLocator.ProvidersByMode[HardwareMode.CpuNetwork] = new FakeHardwareProvider(HardwareMode.CpuNetwork);
        var vm = new ChartConfigDialogViewModel(0, _main) { IsOffSelected = false, IsBuiltInSelected = true };

        Assert.False(vm.TryBuildResult());
        vm.SelectedPreset = vm.PresetItems.Single(i => i.Preset == BuiltInChartPreset.GpuPowerUsage);
        Assert.False(vm.TryBuildResult());
        Assert.Null(vm.Result);

        vm.SelectedPreset = vm.PresetItems.Single(i => i.Preset == BuiltInChartPreset.NetworkIO);
        Assert.True(vm.TryBuildResult());
        Assert.Equal(ChartSlotSourceType.BuiltIn, vm.Result!.SourceType);
        Assert.Equal(BuiltInChartPreset.NetworkIO, vm.Result.BuiltInPreset);
    }

    [Fact]
    public void TryBuildResult_Off_ReturnsOffConfig()
    {
        var vm = new ChartConfigDialogViewModel(3, _main);
        Assert.True(vm.IsOffSelected);

        Assert.True(vm.TryBuildResult());
        Assert.Equal(ChartSlotSourceType.Off, vm.Result!.SourceType);
    }

    [Theory]
    [InlineData(0, ChartSourceType.HWiNFO, "Board")]
    [InlineData(1, ChartSourceType.LibreHardwareMonitor, "Chip")]
    public void TryBuildResult_External_UsesSensorOfSelectedSource(int sourceIndex, ChartSourceType source, string sensor)
    {
        ServiceLocator.HwinfoProvider = Sensors("Board");
        ServiceLocator.LhmSensorProvider = Sensors("Chip");
        var vm = new ChartConfigDialogViewModel(0, _main) { IsOffSelected = false, IsExternalSelected = true };

        vm.SelectedExternalSourceIndex = sourceIndex;
        Assert.False(vm.TryBuildResult());
        vm.SelectedSensor = vm.FilteredSensorItems[0];

        Assert.True(vm.TryBuildResult());
        Assert.Equal(ChartSlotSourceType.External, vm.Result!.SourceType);
        Assert.Equal(source, vm.Result.ExternalSource);
        Assert.Equal(sensor, vm.Result.SensorName);
        // The original label is stored: the display label can be renamed by the user
        Assert.Equal("Fan1", vm.Result.SensorEntry);
    }

    [Fact]
    public void Constructor_ExternalSlot_PreselectsSourceAndSensor()
    {
        ServiceLocator.LhmSensorProvider = Sensors("Chip");
        _main.ApplySlotConfig(2, External(ChartSourceType.LibreHardwareMonitor, "Chip", "Temp1"), save: false);

        var vm = new ChartConfigDialogViewModel(2, _main);

        Assert.True(vm.IsExternalSelected);
        Assert.Equal(1, vm.SelectedExternalSourceIndex);
        Assert.Equal("Temp1", vm.SelectedSensor?.LabelOrig);
    }

    [Theory]
    [InlineData("  WATER ", "Water")]
    [InlineData("rpm", "Front Fan")]
    [InlineData("nothing", null)]
    public void SensorFilterText_MatchesDisplayNameIgnoringCase(string filter, string? expected)
    {
        ServiceLocator.HwinfoProvider = Sensors("Board");
        var vm = new ChartConfigDialogViewModel(0, _main);

        vm.SensorFilterText = filter;
        Assert.Equal(expected == null ? [] : [expected], vm.FilteredSensorItems.Select(i => i.Label));

        vm.SensorFilterText = "";
        Assert.Equal(2, vm.FilteredSensorItems.Count);
    }

    [Fact]
    public void RefreshSensorList_FollowsProviderAvailability()
    {
        var provider = Sensors("Board");
        provider.IsAvailable = false;
        ServiceLocator.HwinfoProvider = provider;
        var vm = new ChartConfigDialogViewModel(0, _main);
        Assert.Empty(vm.FilteredSensorItems);

        provider.IsAvailable = true;
        vm.RefreshSensorListCommand.Execute(null);
        vm.RefreshSensorListCommand.Execute(null);

        Assert.Equal(2, vm.FilteredSensorItems.Count);
    }
}

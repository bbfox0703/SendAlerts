using System.Reflection;
using SendAlerts.Core.Interfaces;
using SendAlerts.Models;
using SendAlerts.Services;
using SendAlerts.ViewModels;

namespace SendAlerts.Tests;

internal sealed class FakeHardwareProvider(HardwareMode mode) : IGpuProvider
{
    public string Name { get; init; } = "Test Device";
    public float Utilization { get; set; }
    public float Temperature { get; set; }
    public float Power { get; set; }
    public Exception? ReadException { get; set; }
    public bool IsAvailable => true;
    public float PowerLimit { get; set; }
    public HardwareMode Mode => mode;
    public string PrimaryMetricLabel => "";
    public string TemperatureLabel => "";
    public string TemperatureUnit => "";
    public string SecondaryMetricLabel => "";
    public string SecondaryMetricUnit => "";

    public string GetGpuName() => Name;

    public GpuReading GetCurrentReading()
        => ReadException != null ? throw ReadException : new GpuReading(Utilization, Temperature, Power, DateTime.UnixEpoch);

    public void Dispose() { }
}

internal sealed class FakeSensorProvider : IHwinfoProvider
{
    private readonly Dictionary<(string Sensor, string LabelOrig), HwinfoSensorEntry> _entries = [];

    public string SourceName => "Fake";
    public bool IsAvailable { get; set; } = true;

    public void Add(string sensor, string labelOrig, string label, string unit, double value)
        => _entries[(sensor, labelOrig)] = new HwinfoSensorEntry(label, labelOrig, unit, value, value, value, value);

    public void Clear() => _entries.Clear();

    public List<HwinfoSensorGroup> GetSensorGroups(params string[] nameFilters)
        => _entries.GroupBy(e => e.Key.Sensor)
            .Select(g => new HwinfoSensorGroup(g.Key, g.Select(e => e.Value).ToList()))
            .ToList();

    public HwinfoSensorEntry? ReadEntry(string sensorName, string labelOrig)
        => _entries.GetValueOrDefault((sensorName, labelOrig));

    public void Dispose() { }
}

[Collection(GlobalStateCollection.Name)]
public sealed class MainViewModelTests : IDisposable
{
    private readonly FakeSettingsService _service = new();
    private readonly ViewModelTestScope _scope;
    private readonly FakeHardwareProvider _cpu = new(HardwareMode.CpuNetwork);

    public MainViewModelTests()
    {
        _scope = new ViewModelTestScope(_service);
        ServiceLocator.ProvidersByMode[HardwareMode.CpuNetwork] = _cpu;
    }

    public void Dispose() => _scope.Dispose();

    // No dispatcher loop runs in the tests, so the timer never fires by itself
    private static void Tick(MainViewModel vm)
        => typeof(MainViewModel).GetMethod("OnTimerTick", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(vm, [null, EventArgs.Empty]);

    private static ChartSlotConfig BuiltIn(BuiltInChartPreset preset)
        => new() { SourceType = ChartSlotSourceType.BuiltIn, BuiltInPreset = preset };

    private static ChartSlotConfig Off() => new() { SourceType = ChartSlotSourceType.Off };

    private static ChartSlotConfig External(string sensor, string entry)
        => new()
        {
            SourceType = ChartSlotSourceType.External,
            ExternalSource = ChartSourceType.LibreHardwareMonitor,
            SensorName = sensor,
            SensorEntry = entry
        };

    private MainViewModel CreateWithSlots(params ChartSlotConfig[] slots)
    {
        var settings = _service.Load();
        settings.ChartSlots = [.. slots.Concat(Enumerable.Repeat(Off(), 4)).Take(4)];
        _service.Save(settings);
        return new MainViewModel(initialize: true);
    }

    [Theory]
    [InlineData(double.NaN, "--")]
    [InlineData(0, "0")]
    [InlineData(42, "42")]
    [InlineData(45.2f, "45.2")]
    [InlineData(1.25, "1.25")]
    [InlineData(1.2345, "1.234")]
    [InlineData(-3.5, "-3.5")]
    public void FormatValue_UsesAsFewDecimalsAsNeeded(double value, string expected)
        => Assert.Equal(expected, MainViewModel.FormatValue(value));

    [Fact]
    public void Tick_FailedReading_ShowsDashesAndIsNotAveraged()
    {
        using var vm = CreateWithSlots(BuiltIn(BuiltInChartPreset.CpuUtilization), BuiltIn(BuiltInChartPreset.MemoryUsage));
        Assert.Equal("--", vm.Slot0ValueDisplay);

        _cpu.Utilization = 10;
        _cpu.Temperature = 50;
        Tick(vm);
        Assert.Equal("10", vm.Slot0ValueDisplay);
        _cpu.Utilization = float.NaN;
        Tick(vm);
        Assert.Equal("--", vm.Slot0ValueDisplay);
        Assert.Equal("50", vm.Slot1ValueDisplay);
        Assert.True(double.IsNaN(vm._slots[0].LastTickValue));
        _cpu.Utilization = 30;
        Tick(vm);

        Assert.Equal("30", vm.Slot0ValueDisplay);
        Assert.Equal("Avg: CPU: 20.0% | Mem: 50.0%", vm.AvgSummary);
    }

    [Fact]
    public void Tick_ProviderThrows_ShowsDashesAndStillNotifiesView()
    {
        using var vm = CreateWithSlots(BuiltIn(BuiltInChartPreset.CpuUtilization));
        _cpu.Utilization = 10;
        Tick(vm);
        var updates = 0;
        vm.ChartDataUpdated += () => updates++;

        _cpu.ReadException = new InvalidOperationException("driver");
        Tick(vm);

        Assert.Equal("--", vm.Slot0ValueDisplay);
        Assert.Equal("Avg: CPU: 10.0%", vm.AvgSummary);
        Assert.Equal(1, updates);
    }

    [Fact]
    public void Tick_NoReadableValue_HasNoAverage()
    {
        using var vm = CreateWithSlots(BuiltIn(BuiltInChartPreset.CpuUtilization), BuiltIn(BuiltInChartPreset.GpuTemperature));
        _cpu.Utilization = float.NaN;

        Tick(vm);

        Assert.Equal("", vm.AvgSummary);
        Assert.Equal("--", vm.Slot1ValueDisplay);
    }

    [Fact]
    public void Tick_GpuSlots_ReadMatchingValues()
    {
        ServiceLocator.ProvidersByMode[HardwareMode.Gpu] =
            new FakeHardwareProvider(HardwareMode.Gpu) { Utilization = 11, Temperature = 22, Power = 33 };
        using var vm = CreateWithSlots(BuiltIn(BuiltInChartPreset.GpuCoreUtilization),
            BuiltIn(BuiltInChartPreset.GpuTemperature), BuiltIn(BuiltInChartPreset.GpuPowerUsage));

        Tick(vm);

        Assert.Equal("Avg: GPU: 11.0% | Temp: 22.0\u00b0C | Power: 33.0W", vm.AvgSummary);
    }

    [Fact]
    public void WriteBuffer_FullBuffer_KeepsSumOfRemainingValidSamples()
    {
        var slot = new MainViewModel.ChartSlotState { Buffer = new double[3] };
        slot.ClearBuffer();

        foreach (var value in new[] { 1, double.NaN, 3, 5, 7 })
            slot.WriteBuffer(value, 3);

        Assert.Equal(3, slot.BufferCount);
        Assert.Equal(3, slot.ValidCount);
        Assert.Equal(15, slot.Sum);

        slot.WriteBuffer(double.NaN, 3); // drops 3
        Assert.Equal(2, slot.ValidCount);
        Assert.Equal(12, slot.Sum);
    }

    [Fact]
    public void Tick_FastNetwork_KeepsUnitMatchingTheValue()
    {
        using var vm = CreateWithSlots(BuiltIn(BuiltInChartPreset.NetworkIO));

        _cpu.Power = 5000;
        Tick(vm);
        Tick(vm);

        // The value is in KB/s, so unit and axis must be too, also above 1024
        Assert.Equal("5000", vm.Slot0ValueDisplay);
        Assert.Equal("KB/s", vm.Slot0Unit);
        Assert.Equal(7500, vm.Slot0YMax);
        Assert.Equal("Avg: Net: 5000.0KB/s", vm.AvgSummary);
    }

    [Theory]
    [InlineData(42, 50)]
    [InlineData(45, 100)]
    [InlineData(300, 450)]
    public void Tick_GpuPower_GrowsAxisIn50WattSteps(float watts, double expectedMax)
    {
        ServiceLocator.ProvidersByMode[HardwareMode.Gpu] = new FakeHardwareProvider(HardwareMode.Gpu) { Power = watts };
        using var vm = CreateWithSlots(BuiltIn(BuiltInChartPreset.GpuPowerUsage));

        Tick(vm);

        Assert.Equal(expectedMax, vm.Slot0YMax);
    }

    [Fact]
    public void Tick_ExternalSensor_ShowsValueAndDashesWhenItDisappears()
    {
        var sensors = new FakeSensorProvider();
        sensors.Add("Chip", "Fan1", "Front Fan", "RPM", 1000);
        ServiceLocator.LhmSensorProvider = sensors;
        using var vm = CreateWithSlots(External("Chip", "Fan1"));
        Assert.Equal("Front Fan", vm.Slot0Label);
        Assert.Equal("RPM", vm.Slot0Unit);

        Tick(vm);
        Assert.Equal("1000", vm.Slot0ValueDisplay);
        Assert.Equal(1100, vm.Slot0YMax, precision: 6);
        sensors.Clear();
        Tick(vm);

        Assert.Equal("--", vm.Slot0ValueDisplay);
        Assert.Equal("Avg: Front Fa: 1000.0RPM", vm.AvgSummary);

        sensors.Add("Chip", "Fan1", "Front Fan", "RPM", 500);
        Tick(vm);
        ServiceLocator.LhmSensorProvider = null;
        Tick(vm);
        Assert.Equal("--", vm.Slot0ValueDisplay);
    }

    [Fact]
    public void Tick_ExternalSensorAppearsLater_IsAppliedOnRetry()
    {
        var sensors = new FakeSensorProvider { IsAvailable = false };
        sensors.Add("Chip", "Fan1", "Front Fan", "RPM", 1000);
        ServiceLocator.LhmSensorProvider = sensors;
        using var vm = CreateWithSlots(External("Chip", "Fan1"));
        Tick(vm);
        Assert.Equal("Fan1", vm.Slot0Label);
        Assert.Equal("--", vm.Slot0ValueDisplay);

        sensors.IsAvailable = true;
        for (var i = 0; i < 5; i++) Tick(vm);

        Assert.Equal("Front Fan", vm.Slot0Label);
        Assert.Equal("1000", vm.Slot0ValueDisplay);
    }

    [Fact]
    public void ApplySlotConfig_Off_HidesSlotAndItCanBeReopened()
    {
        using var vm = CreateWithSlots(BuiltIn(BuiltInChartPreset.CpuUtilization), BuiltIn(BuiltInChartPreset.MemoryUsage));
        _cpu.Utilization = 80;
        Tick(vm);

        vm.ApplySlotConfig(0, Off());
        Assert.False(vm.Slot0IsVisible);
        Assert.Equal("", vm.Slot0ValueDisplay);
        Assert.True(vm.Slot1IsVisible);
        Assert.Equal(ChartSlotSourceType.Off, _service.Load().ChartSlots[0].SourceType);
        var requested = -1;
        vm.OpenChartConfigRequested += i => requested = i;
        vm.OpenSlotConfigCommand.Execute("0");
        Assert.Equal(0, requested);

        vm.ApplySlotConfig(0, BuiltIn(BuiltInChartPreset.CpuUtilization));
        Assert.True(vm.Slot0IsVisible);
        // The value from before the chart was hidden is gone
        Assert.Equal("--", vm.Slot0ValueDisplay);
        Assert.Equal(0, vm._slots[0].ValidCount);
        Assert.Equal(BuiltInChartPreset.CpuUtilization, _service.Load().ChartSlots[0].BuiltInPreset);
    }

    [Fact]
    public void AddChartLabels_AreNumberedFromOne()
    {
        using var vm = new MainViewModel(initialize: false);

        Assert.Equal(["+ Chart 1", "+ Chart 2", "+ Chart 3", "+ Chart 4"],
            [vm.Loc_AddChart0, vm.Loc_AddChart1, vm.Loc_AddChart2, vm.Loc_AddChart3]);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    public void ApplySlotConfig_InvalidIndex_IsIgnored(int index)
    {
        using var vm = CreateWithSlots();
        var saves = _service.SaveCount;

        vm.ApplySlotConfig(index, BuiltIn(BuiltInChartPreset.CpuUtilization));

        Assert.Equal(saves, _service.SaveCount);
        Assert.Equal(-1, vm.FindPresetUsedBySlot(BuiltInChartPreset.CpuUtilization, excludeSlot: -1));
    }

    [Fact]
    public void ApplySlotConfig_SaveFails_ShowsErrorAndKeepsChart()
    {
        using var vm = CreateWithSlots();
        _service.SaveException = new IOException("disk full");

        vm.ApplySlotConfig(0, BuiltIn(BuiltInChartPreset.CpuUtilization));

        Assert.Equal("Save failed: disk full", vm.StatusText);
        Assert.True(vm.Slot0IsVisible);
    }

    [Fact]
    public void ChartSlots_UnreadableSettingsFile_IsNeverOverwritten()
    {
        var fallback = new FallbackSettingsService();
        ServiceLocator.SettingsService = fallback;
        using var vm = new MainViewModel(initialize: true);
        Assert.True(vm.Slot0IsVisible);

        vm.ApplySlotConfig(0, Off());

        Assert.Equal(0, fallback.SaveCount);
        Assert.Equal("Settings file could not be read, so the change was not saved", vm.StatusText);
        Assert.False(vm.Slot0IsVisible);
    }

    [Theory]
    [InlineData(true, BuiltInChartPreset.GpuCoreUtilization, BuiltInChartPreset.GpuTemperature, BuiltInChartPreset.GpuPowerUsage)]
    [InlineData(false, BuiltInChartPreset.CpuUtilization, BuiltInChartPreset.MemoryUsage, BuiltInChartPreset.NetworkIO)]
    public void Constructor_NoStoredSlots_UsesAndSavesDefaults(bool hasGpu, params BuiltInChartPreset[] expected)
    {
        if (hasGpu) ServiceLocator.ProvidersByMode[HardwareMode.Gpu] = new FakeHardwareProvider(HardwareMode.Gpu);

        using var vm = new MainViewModel(initialize: true);

        Assert.Equal(expected, Enumerable.Range(0, 3).Select(i => vm.GetSlotConfig(i).BuiltInPreset));
        Assert.False(vm.Slot3IsVisible);
        var stored = _service.Load().ChartSlots;
        Assert.Equal(4, stored.Count);
        Assert.Equal(expected, stored.Take(3).Select(s => s.BuiltInPreset));
    }

    [Fact]
    public void Constructor_SavingDefaultsFails_StillShowsCharts()
    {
        _service.SaveException = new IOException("disk full");

        using var vm = new MainViewModel(initialize: true);

        Assert.True(vm.Slot0IsVisible);
        Assert.Equal("CPU Utilization", vm.Slot0Label);
    }

    [Theory]
    [InlineData("Unknown", 0, "GPU Detect Error", "(TDP: N/A)")]
    [InlineData("Some GPU", 350, "Some GPU", "(TDP: 350W)")]
    [InlineData("NVIDIA GeForce RTX 4090", 0, "NVIDIA GeForce RTX 4090", "(TDP: ~450W est.)")] // from the TDP table
    public void Constructor_GpuNameAndPowerLimit(string name, float limit, string expectedName, string expectedLimit)
    {
        ServiceLocator.ProvidersByMode[HardwareMode.Gpu] =
            new FakeHardwareProvider(HardwareMode.Gpu) { Name = name, PowerLimit = limit };

        using var vm = new MainViewModel(initialize: true);

        Assert.Equal(expectedName, vm.GpuName);
        Assert.Equal(expectedLimit, vm.PowerLimitDisplay);
    }

    [Fact]
    public void Tick_PowerLimitChanged_IsShownAfterTenMinutes()
    {
        var gpu = new FakeHardwareProvider(HardwareMode.Gpu) { PowerLimit = 350 };
        ServiceLocator.ProvidersByMode[HardwareMode.Gpu] = gpu;
        using var vm = CreateWithSlots();
        gpu.PowerLimit = 300;

        for (var second = 1; second < 600; second++) Tick(vm);
        Assert.Equal("(TDP: 350W)", vm.PowerLimitDisplay);
        Tick(vm);

        Assert.Equal("(TDP: 300W)", vm.PowerLimitDisplay);
    }

    [Fact]
    public void GlobalStatus_ChangedElsewhere_IsShownUntilDisposed()
    {
        using var ui = new UiThreadScope();
        var wasRunning = ServiceLocator.IsPipeServerRunning;
        try
        {
            ServiceLocator.IsPipeServerRunning = false;
            var vm = new MainViewModel(initialize: true);
            Assert.False(vm.IsPipeServerRunning);

            ServiceLocator.IsPipeServerRunning = true;
            ServiceLocator.AddAlertHistory("Ops", "first", success: true);
            ui.RunJobs();
            Assert.True(vm.IsPipeServerRunning);
            Assert.StartsWith("Alert Center Ready", vm.StatusText);
            Assert.Equal("first", vm.AlertHistoryItems[0].Message);

            vm.Dispose();
            ServiceLocator.IsPipeServerRunning = false;
            ServiceLocator.AddAlertHistory("Ops", "second", success: true);
            ui.RunJobs();
            Assert.True(vm.IsPipeServerRunning);
            Assert.Equal("first", vm.AlertHistoryItems[0].Message);
        }
        finally
        {
            ServiceLocator.IsPipeServerRunning = wasRunning;
        }
    }

    [Fact]
    public void UpdateSamplingInterval_Changed_ClearsHistoryAndClamps()
    {
        using var vm = CreateWithSlots(BuiltIn(BuiltInChartPreset.CpuUtilization));
        _cpu.Utilization = 10;
        Tick(vm);
        var intervals = new List<int>();
        var cleared = 0;
        vm.SamplingIntervalChanged += intervals.Add;
        vm.ChartDataCleared += () => cleared++;

        vm.UpdateSamplingInterval(1); // unchanged
        Assert.Equal(1, vm._slots[0].ValidCount);
        vm.UpdateSamplingInterval(100);

        Assert.Equal([AppConstants.SamplingIntervalMax], intervals);
        Assert.Equal(1, cleared);
        Assert.Equal(0, vm._slots[0].ValidCount);
        vm.UpdateSamplingInterval(AppConstants.SamplingIntervalMax); // the clamped value is now current
        Assert.Equal(1, cleared);
        _cpu.Utilization = 40;
        Tick(vm);
        Assert.Equal("Avg: CPU: 40.0%", vm.AvgSummary);
    }

    [Fact]
    public void Constructor_StoredSamplingInterval_IsUsed()
    {
        _service.Save(new AppSettings { SamplingIntervalSeconds = 7 });
        using var vm = new MainViewModel(initialize: true);
        var changes = new List<int>();
        vm.SamplingIntervalChanged += changes.Add;

        vm.UpdateSamplingInterval(7); // already current
        vm.UpdateSamplingInterval(8);

        Assert.Equal([8], changes);
    }

    [Fact]
    public void FindPresetUsedBySlot_ExcludesOwnSlot()
    {
        using var vm = CreateWithSlots(Off(), BuiltIn(BuiltInChartPreset.MemoryUsage));

        Assert.Equal(1, vm.FindPresetUsedBySlot(BuiltInChartPreset.MemoryUsage, excludeSlot: 0));
        Assert.Equal(-1, vm.FindPresetUsedBySlot(BuiltInChartPreset.MemoryUsage, excludeSlot: 1));
    }

    [Fact]
    public void GetSlotConfig_ReturnsCopy()
    {
        using var vm = CreateWithSlots(BuiltIn(BuiltInChartPreset.CpuUtilization));

        vm.GetSlotConfig(0).BuiltInPreset = BuiltInChartPreset.NetworkIO;

        Assert.Equal(BuiltInChartPreset.CpuUtilization, vm.GetSlotConfig(0).BuiltInPreset);
    }

    private sealed class FallbackSettingsService : ISettingsService
    {
        public int SaveCount { get; private set; }
        public AppSettings Load() => new() { IsLoadFallback = true };
        public void Save(AppSettings settings) => SaveCount++;
        public string GetSettingsFilePath() => "settings.json";
    }
}

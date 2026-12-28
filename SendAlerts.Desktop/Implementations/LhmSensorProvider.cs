using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using LibreHardwareMonitor.Hardware;
using SendAlerts.Core.Interfaces;
using SendAlerts.Models;
using Serilog;

namespace SendAlerts.Desktop.Implementations;

/// <summary>
/// LibreHardwareMonitor sensor data provider for the chart.
/// Exposes all hardware sensors via ISensorDataProvider interface.
/// </summary>
public class LhmSensorProvider : ISensorDataProvider
{
    private static readonly TimeSpan MinUpdateInterval = TimeSpan.FromMilliseconds(500);

    private readonly Computer _computer;
    private readonly Dictionary<IHardware, long> _lastUpdates = new();
    private bool _disposed;

    public string SourceName => "LibreHardwareMonitor";
    public bool IsAvailable { get; private set; }

    public LhmSensorProvider()
    {
        _computer = new Computer
        {
            IsGpuEnabled = true,
            IsCpuEnabled = true,
            IsMotherboardEnabled = true,
            // LHM's memory group probes the DIMMs and selects SPD pages, which are SMBus writes.
            // This app must never write to hardware, so keep it off.
            IsMemoryEnabled = false,
            IsStorageEnabled = true,
            IsNetworkEnabled = true
        };

        try
        {
            _computer.Open();
            IsAvailable = _computer.Hardware.Count > 0;
            Log.Information("[LHM] Provider initialized, hardware count: {Count}", _computer.Hardware.Count);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[LHM] Failed to initialize LibreHardwareMonitor");
            IsAvailable = false;
        }
    }

    public List<HwinfoSensorGroup> GetSensorGroups(params string[] nameFilters)
    {
        var groups = new List<HwinfoSensorGroup>();
        if (!IsAvailable) return groups;

        try
        {
            foreach (var (hardware, displayName) in EnumerateHardware())
            {
                UpdateIfStale(hardware);

                // Apply name filters
                if (nameFilters.Length > 0 &&
                    !nameFilters.Any(f => displayName.Contains(f, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                CollectHardware(hardware, displayName, groups);
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "[LHM] Failed to enumerate sensors");
        }

        return groups;
    }

    /// <summary>
    /// All hardware and sub-hardware in a fixed order. Repeated names get a " #2", " #3" suffix,
    /// because LHM names identical devices (e.g. two drives of one model) the same.
    /// </summary>
    private IEnumerable<(IHardware Hardware, string DisplayName)> EnumerateHardware()
    {
        var nameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var hardware in _computer.Hardware.SelectMany(WithSubHardware))
        {
            var count = nameCounts.GetValueOrDefault(hardware.Name) + 1;
            nameCounts[hardware.Name] = count;
            yield return (hardware, count == 1 ? hardware.Name : $"{hardware.Name} #{count}");
        }
    }

    private static IEnumerable<IHardware> WithSubHardware(IHardware hardware) =>
        hardware.SubHardware.SelectMany(WithSubHardware).Prepend(hardware);

    /// <summary>
    /// Several chart slots can read the same hardware in one tick. LHM computes rates over the time
    /// since the last Update(), so a second call a millisecond later would give wrong values.
    /// </summary>
    private void UpdateIfStale(IHardware hardware)
    {
        if (_lastUpdates.TryGetValue(hardware, out var last) &&
            Stopwatch.GetElapsedTime(last) < MinUpdateInterval)
        {
            return;
        }

        hardware.Update();
        _lastUpdates[hardware] = Stopwatch.GetTimestamp();
    }

    private static void CollectHardware(IHardware hardware, string displayName, List<HwinfoSensorGroup> groups)
    {
        var entries = new List<HwinfoSensorEntry>();
        foreach (var sensor in hardware.Sensors)
        {
            // Use "SensorType/Name" as LabelOrig to ensure uniqueness
            var labelOrig = $"{sensor.SensorType}/{sensor.Name}";
            var label = $"{sensor.Name} [{sensor.SensorType}]";
            var unit = SensorTypeToUnit(sensor.SensorType);
            var value = sensor.Value ?? 0;

            entries.Add(new HwinfoSensorEntry(
                label, labelOrig, unit,
                value,
                sensor.Min ?? 0,
                sensor.Max ?? 0,
                0)); // LHM doesn't track avg
        }

        if (entries.Count > 0)
        {
            groups.Add(new HwinfoSensorGroup(displayName, entries));
        }
    }

    public HwinfoSensorEntry? ReadEntry(string sensorName, string labelOrig)
    {
        if (!IsAvailable) return null;

        try
        {
            foreach (var (hardware, displayName) in EnumerateHardware())
            {
                if (string.Equals(displayName, sensorName, StringComparison.OrdinalIgnoreCase))
                {
                    return ReadHardwareEntry(hardware, labelOrig);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "[LHM] Failed to read sensor {Sensor}/{Label}", sensorName, labelOrig);
        }

        return null;
    }

    private HwinfoSensorEntry? ReadHardwareEntry(IHardware hardware, string labelOrig)
    {
        UpdateIfStale(hardware);
        foreach (var sensor in hardware.Sensors)
        {
            var sensorLabelOrig = $"{sensor.SensorType}/{sensor.Name}";
            if (string.Equals(sensorLabelOrig, labelOrig, StringComparison.OrdinalIgnoreCase) &&
                sensor.Value.HasValue)
            {
                var label = $"{sensor.Name} [{sensor.SensorType}]";
                var unit = SensorTypeToUnit(sensor.SensorType);
                return new HwinfoSensorEntry(
                    label, sensorLabelOrig, unit,
                    sensor.Value.Value,
                    sensor.Min ?? 0,
                    sensor.Max ?? 0,
                    0);
            }
        }

        return null;
    }

    private static string SensorTypeToUnit(SensorType type) => type switch
    {
        SensorType.Voltage => "V",
        SensorType.Current => "A",
        SensorType.Power => "W",
        SensorType.Clock => "MHz",
        SensorType.Temperature => "\u00b0C",
        SensorType.Load => "%",
        SensorType.Frequency => "Hz",
        SensorType.Fan => "RPM",
        SensorType.Flow => "L/h",
        SensorType.Control => "%",
        SensorType.Level => "%",
        SensorType.Factor => "",
        SensorType.Data => "GB",
        SensorType.SmallData => "MB",
        SensorType.Throughput => "B/s",
        SensorType.TimeSpan => "s",
        SensorType.Energy => "mWh",
        SensorType.Timing => "ns",
        SensorType.Conductivity => "\u00b5S/cm",
        SensorType.Noise => "dBA",
        SensorType.Humidity => "%",
        _ => ""
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            _computer.Close();
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "[LHM] Error closing Computer");
        }
    }
}

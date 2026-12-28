using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Threading;
using SendAlerts.Core.Interfaces;
using SendAlerts.Models;
using Serilog;

namespace SendAlerts.Desktop.Implementations;

/// <summary>
/// HWiNFO64 Shared Memory Reader
/// 透過 Memory Mapped File 讀取 HWiNFO64 的感測器資料
///
/// HWiNFO SHM Layout:
///   Header (HwinfoShmHeader)
///   → Sensor Sections (HwinfoShmSensor[])
///   → Reading Entries (HwinfoShmReading[])
/// </summary>
public class HwinfoSharedMemoryReader : IHwinfoProvider
{
    private const string ShmName = "Global\\HWiNFO_SENS_SM2";

    // HWiNFO Shared Memory 結構定義
    // Reference: https://www.hwinfo.com/forum/threads/shared-memory-layout.5049/

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct HwinfoShmHeader
    {
        public uint Signature;         // "HWiS" = 0x53695748
        public uint Version;           // SHM version
        public uint Revision;          // SHM revision
        public long PollTime;          // Polling time in ms (Int64)
        public uint OffsetOfSensorSection;
        public uint SizeOfSensorElement;
        public uint NumSensorElements;
        public uint OffsetOfReadingSection;
        public uint SizeOfReadingElement;
        public uint NumReadingElements;
    }

    private enum HwinfoReadingType : uint
    {
        None = 0,
        Temp = 1,
        Voltage = 2,
        Fan = 3,
        Current = 4,
        Power = 5,
        Clock = 6,
        Usage = 7,
        Other = 8
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1, CharSet = CharSet.Ansi)]
    private struct HwinfoShmSensor
    {
        public uint SensorId;
        public uint SensorInst;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string SensorNameOrig;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string SensorNameUser;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1, CharSet = CharSet.Ansi)]
    private struct HwinfoShmReading
    {
        public HwinfoReadingType ReadingType;
        public uint SensorIndex;
        public uint ReadingId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string LabelOrig;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string LabelUser;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 16)]
        public string Unit;
        public double Value;
        public double ValueMin;
        public double ValueMax;
        public double ValueAvg;
    }

    private const uint ExpectedSignature = 0x53695748; // "HWiS"

    public string SourceName => "HWiNFO";

    public bool IsAvailable
    {
        get
        {
            try
            {
                using var mmf = MemoryMappedFile.OpenExisting(ShmName, MemoryMappedFileRights.Read);
                using var accessor = mmf.CreateViewAccessor(0, Marshal.SizeOf<HwinfoShmHeader>(), MemoryMappedFileAccess.Read);
                accessor.Read(0, out HwinfoShmHeader header);
                return header.Signature == ExpectedSignature;
            }
            catch
            {
                return false;
            }
        }
    }

    public List<HwinfoSensorGroup> GetSensorGroups(params string[] nameFilters)
    {
        var groups = new List<HwinfoSensorGroup>();

        try
        {
            using var shmLock = SharedMemoryLock.Acquire();
            using var mmf = MemoryMappedFile.OpenExisting(ShmName, MemoryMappedFileRights.Read);
            using var accessor = mmf.CreateViewStream(0, 0, MemoryMappedFileAccess.Read);

            var header = ReadStruct<HwinfoShmHeader>(accessor, 0);

            if (!IsValidHeader(header, accessor.Length))
                return groups;

            // Read sensors
            var sensors = new HwinfoShmSensor[header.NumSensorElements];
            for (uint i = 0; i < header.NumSensorElements; i++)
            {
                sensors[i] = ReadStruct<HwinfoShmSensor>(
                    accessor, header.OffsetOfSensorSection + (long)i * header.SizeOfSensorElement);
            }

            // Read readings
            var readings = new HwinfoShmReading[header.NumReadingElements];
            for (uint i = 0; i < header.NumReadingElements; i++)
            {
                readings[i] = ReadStruct<HwinfoShmReading>(
                    accessor, header.OffsetOfReadingSection + (long)i * header.SizeOfReadingElement);
            }

            // Group readings by sensor
            var sensorMap = new Dictionary<uint, List<HwinfoSensorEntry>>();
            foreach (var reading in readings)
            {
                if (reading.ReadingType == HwinfoReadingType.None)
                    continue;

                if (!sensorMap.ContainsKey(reading.SensorIndex))
                    sensorMap[reading.SensorIndex] = new List<HwinfoSensorEntry>();

                var label = string.IsNullOrWhiteSpace(reading.LabelUser) ? reading.LabelOrig : reading.LabelUser;
                sensorMap[reading.SensorIndex].Add(new HwinfoSensorEntry(
                    label?.Trim() ?? "",
                    reading.LabelOrig?.Trim() ?? "",
                    reading.Unit?.Trim() ?? "",
                    reading.Value,
                    reading.ValueMin,
                    reading.ValueMax,
                    reading.ValueAvg));
            }

            // Build groups
            for (uint i = 0; i < header.NumSensorElements; i++)
            {
                var sensorName = string.IsNullOrWhiteSpace(sensors[i].SensorNameUser)
                    ? sensors[i].SensorNameOrig
                    : sensors[i].SensorNameUser;
                sensorName = sensorName?.Trim() ?? $"Sensor {i}";

                // Apply name filters
                if (nameFilters.Length > 0)
                {
                    var match = nameFilters.Any(f =>
                        sensorName.Contains(f, StringComparison.OrdinalIgnoreCase));
                    if (!match) continue;
                }

                if (sensorMap.TryGetValue(i, out var entries) && entries.Count > 0)
                {
                    groups.Add(new HwinfoSensorGroup(sensorName, entries));
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "[HWiNFO] Failed to read Shared Memory");
        }

        return groups;
    }

    public HwinfoSensorEntry? ReadEntry(string sensorName, string labelOrig)
    {
        try
        {
            using var shmLock = SharedMemoryLock.Acquire();
            using var mmf = MemoryMappedFile.OpenExisting(ShmName, MemoryMappedFileRights.Read);
            using var accessor = mmf.CreateViewStream(0, 0, MemoryMappedFileAccess.Read);

            var header = ReadStruct<HwinfoShmHeader>(accessor, 0);

            if (!IsValidHeader(header, accessor.Length))
                return null;

            // Find sensor index by name
            uint? targetSensorIndex = null;
            for (uint i = 0; i < header.NumSensorElements; i++)
            {
                var sensor = ReadStruct<HwinfoShmSensor>(
                    accessor, header.OffsetOfSensorSection + (long)i * header.SizeOfSensorElement);

                var name = string.IsNullOrWhiteSpace(sensor.SensorNameUser)
                    ? sensor.SensorNameOrig
                    : sensor.SensorNameUser;
                if (string.Equals(name?.Trim(), sensorName, StringComparison.OrdinalIgnoreCase))
                {
                    targetSensorIndex = i;
                    break;
                }
            }

            if (targetSensorIndex is null)
                return null;

            // Find reading
            for (uint i = 0; i < header.NumReadingElements; i++)
            {
                var reading = ReadStruct<HwinfoShmReading>(
                    accessor, header.OffsetOfReadingSection + (long)i * header.SizeOfReadingElement);

                if (reading.SensorIndex == targetSensorIndex.Value &&
                    string.Equals(reading.LabelOrig?.Trim(), labelOrig, StringComparison.OrdinalIgnoreCase))
                {
                    var label = string.IsNullOrWhiteSpace(reading.LabelUser) ? reading.LabelOrig : reading.LabelUser;
                    return new HwinfoSensorEntry(
                        label?.Trim() ?? "",
                        reading.LabelOrig?.Trim() ?? "",
                        reading.Unit?.Trim() ?? "",
                        reading.Value,
                        reading.ValueMin,
                        reading.ValueMax,
                        reading.ValueAvg);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "[HWiNFO] Failed to read sensor {Sensor}/{Label}", sensorName, labelOrig);
        }

        return null;
    }

    /// <summary>
    /// The header is written by another process: check that both sections use elements at least as
    /// large as our structs (newer versions append fields) and lie inside the mapped view.
    /// </summary>
    private static bool IsValidHeader(in HwinfoShmHeader header, long length) =>
        header.Signature == ExpectedSignature &&
        header.SizeOfSensorElement >= Marshal.SizeOf<HwinfoShmSensor>() &&
        header.SizeOfReadingElement >= Marshal.SizeOf<HwinfoShmReading>() &&
        SectionFits(header.OffsetOfSensorSection, header.NumSensorElements, header.SizeOfSensorElement, length) &&
        SectionFits(header.OffsetOfReadingSection, header.NumReadingElements, header.SizeOfReadingElement, length);

    // ulong holds offset + count * size for any uint values, so this cannot wrap
    private static bool SectionFits(uint offset, uint count, uint size, long length) =>
        offset + (ulong)count * size <= (ulong)length;

    private static T ReadStruct<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.NonPublicConstructors)] T>(MemoryMappedViewStream stream, long position) where T : struct
    {
        var bytes = new byte[Marshal.SizeOf<T>()];
        stream.Position = position;
        stream.ReadExactly(bytes);
        return BytesToStruct<T>(bytes);
    }

    private static T BytesToStruct<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.NonPublicConstructors)] T>(byte[] bytes) where T : struct
    {
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            return Marshal.PtrToStructure<T>(handle.AddrOfPinnedObject());
        }
        finally
        {
            handle.Free();
        }
    }

    public void Dispose()
    {
        // No persistent handles to dispose — each read opens/closes the MMF
    }

    /// <summary>
    /// Holds HWiNFO's own mutex while reading, so the layout cannot change mid-read.
    /// Falls back to an unlocked read when the mutex is missing, not accessible or busy.
    /// Must be disposed on the acquiring thread.
    /// </summary>
    private sealed class SharedMemoryLock : IDisposable
    {
        private const string MutexName = "Global\\HWiNFO_SM2_MUTEX";
        private const int WaitMilliseconds = 50;

        private readonly Mutex? _mutex;

        private SharedMemoryLock(Mutex? mutex) => _mutex = mutex;

        public static SharedMemoryLock Acquire()
        {
            Mutex? mutex;
            try
            {
                if (!Mutex.TryOpenExisting(MutexName, out mutex))
                    return new SharedMemoryLock(null);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                return new SharedMemoryLock(null);
            }

            bool acquired;
            try
            {
                acquired = mutex.WaitOne(WaitMilliseconds);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (acquired)
                return new SharedMemoryLock(mutex);

            mutex.Dispose();
            return new SharedMemoryLock(null);
        }

        public void Dispose()
        {
            if (_mutex == null) return;
            _mutex.ReleaseMutex();
            _mutex.Dispose();
        }
    }
}

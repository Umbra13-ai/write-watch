using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace WriteWatch.Core;

/// <summary>One physical disk: its number, model, type and the drive letters on it.</summary>
public sealed record DiskInfo(int Number, string Model, string Serial, string BusType, bool? IsSsd, IReadOnlyList<string> Letters)
{
    /// <summary>"Disk 0 (C:, D:)", as alerts and lists show it.</summary>
    public string Label => Letters.Count > 0 ? $"Disk {Number} ({string.Join(", ", Letters)})" : $"Disk {Number}";
}

/// <summary>The SSD's own lifetime counters from its NVMe health log.</summary>
public sealed record DriveHealth(
    int Disk, DateTime ReadUtc, long DataUnitsWrittenBytes, long DataUnitsReadBytes,
    int PercentUsed, long PowerOnHours, int AvailableSparePercent,
    int? TemperatureCelsius = null,
    int CriticalWarning = 0,
    int AvailableSpareThresholdPercent = 0,
    long HostWriteCommands = 0,
    long HostReadCommands = 0,
    long UnsafeShutdowns = 0,
    long MediaErrors = 0);

/// <summary>Reads the disks on this PC and their counters. All queries are read-only.</summary>
public static class Drives
{
    private const int MaxDisks = 32;

    /// <summary>Every physical disk Windows lists, with the drive letters on it.</summary>
    public static List<DiskInfo> ReadInventory()
    {
        var letters = LettersByDisk();
        var disks = new List<DiskInfo>();
        for (int n = 0; n < MaxDisks; n++)
        {
            using var h = OpenDisk(n);
            if (h is null) continue;
            var (model, serial, bus) = DeviceDescriptor(h);
            disks.Add(new DiskInfo(n, model, serial, bus, SeekPenalty(h) is bool seeks ? !seeks : null,
                letters.TryGetValue(n, out var l) ? l : new List<string>()));
        }
        return disks;
    }

    /// <summary>Total bytes written to each disk since the PC started (the disk's own counter), by disk number.</summary>
    public static Dictionary<int, long> ReadBytesWritten(IEnumerable<int> disks)
    {
        var result = new Dictionary<int, long>();
        foreach (int n in disks)
        {
            using var h = OpenDisk(n);
            if (h is null) continue;
            if (DiskPerformance(h) is long w) result[n] = w;
        }
        return result;
    }

    /// <summary>The NVMe health log of one disk, or null when the disk isn't NVMe or Windows refuses the query
    /// (it needs administrator rights on most PCs). <paramref name="error"/> says why.</summary>
    public static unsafe DriveHealth? ReadNvmeHealth(int disk, DateTime utcNow, out string? error)
    {
        error = null;
        using var h = OpenDisk(disk);
        if (h is null) { error = "the disk could not be opened"; return null; }
        const int specificSize = 40, queryHeader = 8, logSize = 512;
        int size = queryHeader + specificSize + logSize;
        var buffer = new byte[size];
        fixed (byte* b = buffer)
        {
            // STORAGE_PROPERTY_QUERY: PropertyId = StorageDeviceProtocolSpecificProperty (50), QueryType = standard.
            *(int*)(b + 0) = 50;
            *(int*)(b + 4) = 0;
            // STORAGE_PROTOCOL_SPECIFIC_DATA: NVMe, log page, health log (2), data after this 40-byte struct.
            int* p = (int*)(b + queryHeader);
            p[0] = 3;               // ProtocolTypeNvme
            p[1] = 2;               // NVMeDataTypeLogPage
            p[2] = 2;               // NVME_LOG_PAGE_HEALTH_INFO
            p[3] = 0;
            p[4] = specificSize;    // ProtocolDataOffset
            p[5] = logSize;         // ProtocolDataLength
            if (!Native.DeviceIoControl(h, Native.IOCTL_STORAGE_QUERY_PROPERTY, b, size, b, size, out int returned, IntPtr.Zero))
            {
                error = new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message;
                return null;
            }
            // STORAGE_PROTOCOL_DATA_DESCRIPTOR: Version, Size, then the protocol data struct again.
            int offset = *(int*)(b + 8 + 16), length = *(int*)(b + 8 + 20);
            if (offset < specificSize || length < logSize || 8 + offset + logSize > returned)
            {
                error = "the disk returned no NVMe health log";
                return null;
            }
            return NvmeHealthLog.Parse(disk, utcNow, buffer.AsSpan(8 + offset, logSize));
        }
    }

    private static SafeFileHandle? OpenDisk(int n)
    {
        // No read or write access is asked for: queries only. This works without administrator rights.
        var h = Native.CreateFileW($@"\\.\PhysicalDrive{n}", 0, Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
        if (h.IsInvalid) { h.Dispose(); return null; }
        return h;
    }

    private static Dictionary<int, List<string>> LettersByDisk()
    {
        var map = new Dictionary<int, List<string>>();
        foreach (var d in DriveInfo.GetDrives())
        {
            if (d.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
            string letter = d.Name.TrimEnd('\\');
            using var h = Native.CreateFileW($@"\\.\{letter}", 0, Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid) continue;
            foreach (int disk in VolumeDisks(h))
            {
                if (!map.TryGetValue(disk, out var list)) map[disk] = list = new List<string>();
                if (!list.Contains(letter)) list.Add(letter);
            }
        }
        return map;
    }

    private static unsafe List<int> VolumeDisks(SafeFileHandle volume)
    {
        // VOLUME_DISK_EXTENTS: count (4), pad (4), then 24-byte extents {DiskNumber (4), pad, offset (8), length (8)}.
        var buf = new byte[8 + 24 * 16];
        fixed (byte* b = buf)
        {
            if (!Native.DeviceIoControl(volume, Native.IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, null, 0, b, buf.Length, out _, IntPtr.Zero)) return new();
            int count = Math.Min(*(int*)b, 16);
            var disks = new List<int>();
            for (int i = 0; i < count; i++) disks.Add(*(int*)(b + 8 + 24 * i));
            return disks;
        }
    }

    private static unsafe (string Model, string Serial, string Bus) DeviceDescriptor(SafeFileHandle h)
    {
        var buf = new byte[1024];
        fixed (byte* b = buf)
        {
            var q = stackalloc int[3] { 0, 0, 0 }; // StorageDeviceProperty, standard query
            if (!Native.DeviceIoControl(h, Native.IOCTL_STORAGE_QUERY_PROPERTY, q, 12, b, buf.Length, out int got, IntPtr.Zero) || got < 40)
                return ("", "", "");
            return StorageDescriptor.Parse(buf.AsSpan(0, got));
        }
    }

    private static unsafe bool? SeekPenalty(SafeFileHandle h)
    {
        var q = stackalloc int[3] { 7, 0, 0 }; // StorageDeviceSeekPenaltyProperty
        var o = stackalloc byte[12];
        if (!Native.DeviceIoControl(h, Native.IOCTL_STORAGE_QUERY_PROPERTY, q, 12, o, 12, out int got, IntPtr.Zero) || got < 9) return null;
        return o[8] != 0;
    }

    private static unsafe long? DiskPerformance(SafeFileHandle h)
    {
        // DISK_PERFORMANCE: BytesRead (8), BytesWritten (8), ... 88 bytes in all on x64.
        var buf = stackalloc byte[128];
        if (!Native.DeviceIoControl(h, Native.IOCTL_DISK_PERFORMANCE, null, 0, buf, 128, out int got, IntPtr.Zero) || got < 16) return null;
        return *(long*)(buf + 8);
    }
}

/// <summary>Reads the fields Write Watch uses from an NVMe SMART / health information log page (512 bytes).</summary>
public static class NvmeHealthLog
{
    /// <summary>NVMe counts data in units of 1,000 512-byte blocks.</summary>
    public const long DataUnitBytes = 512_000;

    public static DriveHealth Parse(int disk, DateTime utcNow, ReadOnlySpan<byte> log)
    {
        if (log.Length < 512) throw new ArgumentException("An NVMe health log is 512 bytes.", nameof(log));
        ushort tempK = BinaryPrimitives.ReadUInt16LittleEndian(log.Slice(1, 2));
        int? tempC = tempK >= 100 && tempK <= 1000 ? tempK - 273 : null;
        return new DriveHealth(
            disk, utcNow,
            DataUnitsWrittenBytes: ToBytes(Read128(log, 48)),
            DataUnitsReadBytes: ToBytes(Read128(log, 32)),
            PercentUsed: log[5],
            PowerOnHours: Clamp(Read128(log, 128)),
            AvailableSparePercent: log[3],
            TemperatureCelsius: tempC,
            CriticalWarning: log[0],
            AvailableSpareThresholdPercent: log[4],
            HostWriteCommands: Clamp(Read128(log, 80)),
            HostReadCommands: Clamp(Read128(log, 64)),
            UnsafeShutdowns: Clamp(Read128(log, 144)),
            MediaErrors: Clamp(Read128(log, 160)));
    }

    /// <summary>Plain-language description of the NVMe Critical Warning bitmask (byte 0).</summary>
    public static string DescribeCriticalWarning(int flags)
    {
        if (flags == 0) return "None";
        var parts = new List<string>();
        if ((flags & 0x01) != 0) parts.Add("available spare below threshold");
        if ((flags & 0x02) != 0) parts.Add("temperature outside limit");
        if ((flags & 0x04) != 0) parts.Add("media reliability degraded");
        if ((flags & 0x08) != 0) parts.Add("media in read-only mode");
        if ((flags & 0x10) != 0) parts.Add("volatile memory backup failed");
        if ((flags & ~0x1F) != 0) parts.Add($"flag 0x{flags:X2}");
        return string.Join(", ", parts);
    }

    /// <summary>Projected bytes written over a year at the given daily rate.</summary>
    public static long ProjectedYearlyBytes(double avgDailyBytes) =>
        avgDailyBytes <= 0 ? 0 : (long)Math.Min(avgDailyBytes * 365.25, long.MaxValue);

    /// <summary>
    /// Estimated years until 100% of rated endurance is used, based on <see cref="DriveHealth.PercentUsed"/>,
    /// <see cref="DriveHealth.DataUnitsWrittenBytes"/>, and recent average daily writes. Null when not enough data.
    /// </summary>
    public static double? EstimatedYearsRemaining(DriveHealth health, double avgDailyBytes)
    {
        if (health.PercentUsed <= 0 || health.PercentUsed >= 100 || health.DataUnitsWrittenBytes <= 0 || avgDailyBytes <= 0)
            return null;
        double inferredRatedBytes = health.DataUnitsWrittenBytes / (health.PercentUsed / 100.0);
        double remainingBytes = inferredRatedBytes - health.DataUnitsWrittenBytes;
        if (remainingBytes <= 0) return 0;
        return remainingBytes / (avgDailyBytes * 365.25);
    }

    private static UInt128 Read128(ReadOnlySpan<byte> s, int offset) => BinaryPrimitives.ReadUInt128LittleEndian(s.Slice(offset, 16));
    private static long ToBytes(UInt128 units) => units > (UInt128)(long.MaxValue / DataUnitBytes) ? long.MaxValue : (long)units * DataUnitBytes;
    private static long Clamp(UInt128 v) => v > (UInt128)long.MaxValue ? long.MaxValue : (long)v;
}

/// <summary>Reads a STORAGE_DEVICE_DESCRIPTOR: vendor, product, serial and bus type.</summary>
public static class StorageDescriptor
{
    private static readonly string[] BusNames =
    {
        "Unknown", "SCSI", "ATAPI", "ATA", "1394", "SSA", "Fibre", "USB", "RAID", "iSCSI", "SAS", "SATA", "SD", "MMC",
        "Virtual", "File-backed virtual", "Storage Spaces", "NVMe", "SCM", "UFS",
    };

    public static (string Model, string Serial, string Bus) Parse(ReadOnlySpan<byte> d)
    {
        // Version (4), Size (4), DeviceType (1), Modifier (1), Removable (1), CommandQueueing (1),
        // VendorIdOffset (4) @12, ProductIdOffset (4) @16, ProductRevisionOffset (4) @20, SerialNumberOffset (4) @24, BusType (4) @28.
        if (d.Length < 32) return ("", "", "");
        string vendor = Str(d, BinaryPrimitives.ReadInt32LittleEndian(d[12..]));
        string product = Str(d, BinaryPrimitives.ReadInt32LittleEndian(d[16..]));
        string serial = Str(d, BinaryPrimitives.ReadInt32LittleEndian(d[24..]));
        int bus = BinaryPrimitives.ReadInt32LittleEndian(d[28..]);
        string model = vendor.Length == 0 || product.StartsWith(vendor, StringComparison.OrdinalIgnoreCase) ? product : vendor + " " + product;
        return (model.Trim(), serial,bus >= 0 && bus < BusNames.Length ? BusNames[bus] : "Other");
    }

    private static string Str(ReadOnlySpan<byte> d, int offset)
    {
        if (offset <= 0 || offset >= d.Length) return "";
        int end = d[offset..].IndexOf((byte)0);
        var bytes = end < 0 ? d[offset..] : d.Slice(offset, end);
        return Encoding.ASCII.GetString(bytes).Trim();
    }
}

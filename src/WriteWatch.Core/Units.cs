using System.Globalization;

namespace WriteWatch.Core;

/// <summary>
/// Byte sizes and time steps. Sizes use decimal units (1 GB = 1,000,000,000 bytes), the same units drive makers
/// use for capacity and TBW ratings.
/// </summary>
public static class Units
{
    public const long KB = 1_000, MB = 1_000_000, GB = 1_000_000_000, TB = 1_000_000_000_000;

    public static long GigabytesToBytes(double gb) => (long)Math.Round(gb * GB);
    public static long MegabytesToBytes(double mb) => (long)Math.Round(mb * MB);

    /// <summary>A short, readable size such as "740 MB", "12.4 GB" or "3.21 TB".</summary>
    public static string FormatBytes(long bytes)
    {
        var c = CultureInfo.InvariantCulture;
        double b = Math.Abs((double)bytes);
        string sign = bytes < 0 ? "-" : "";
        if (b >= TB) return sign + (b / TB).ToString(b >= 100 * TB ? "0" : b >= 10 * TB ? "0.0" : "0.00", c) + " TB";
        if (b >= GB) return sign + (b / GB).ToString(b >= 100 * GB ? "0" : "0.0", c) + " GB";
        if (b >= MB) return sign + (b / MB).ToString(b >= 100 * MB ? "0" : "0.0", c) + " MB";
        if (b >= KB) return sign + (b / KB).ToString("0", c) + " KB";
        return sign + ((long)b).ToString(c) + " B";
    }

    /// <summary>A rate such as "25.0 MB/s".</summary>
    public static string FormatRate(double bytesPerSecond)
    {
        var c = CultureInfo.InvariantCulture;
        if (bytesPerSecond >= GB) return (bytesPerSecond / GB).ToString("0.00", c) + " GB/s";
        if (bytesPerSecond >= MB) return (bytesPerSecond / MB).ToString("0.0", c) + " MB/s";
        return (bytesPerSecond / KB).ToString("0", c) + " KB/s";
    }

    /// <summary>A setting value written back plainly ("10", "2.5").</summary>
    public static string FormatNumber(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}

/// <summary>Whole UTC minutes since 1970, the time key for every stored amount.</summary>
public static class MinuteClock
{
    public static long ToMinute(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds() / 60;
    public static DateTime ToUtc(long minute) => DateTimeOffset.FromUnixTimeSeconds(minute * 60).UtcDateTime;
    public static long HourStart(long minute) => minute - Mod(minute, 60);
    private static long Mod(long a, long m) => ((a % m) + m) % m;

    /// <summary>The first UTC minute of a local calendar day, in the given time zone.</summary>
    public static long LocalDayStart(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        // A day can't start inside a skipped hour at midnight in most zones; if it does, move forward to a valid time.
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(30);
        return ToMinute(TimeZoneInfo.ConvertTimeToUtc(local, zone));
    }

    public static DateOnly LocalDay(long minute, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(ToUtc(minute), zone));
}

using System.Globalization;
using System.Text;

namespace WriteWatch.Core;

/// <summary>
/// One line of a history file: <c>A	time	disk	bytes	app</c> for an app, <c>D	time	disk	bytes</c> for a whole drive.
/// The time is a UTC minute number in minute and hour files, and a local date (yyyy-MM-dd) in day files.
/// </summary>
public readonly record struct HistoryRow(bool IsDrive, string Time, int Disk, long Bytes, string App)
{
    public string ToLine()
    {
        var c = CultureInfo.InvariantCulture;
        return IsDrive
            ? $"D\t{Time}\t{Disk.ToString(c)}\t{Bytes.ToString(c)}"
            : $"A\t{Time}\t{Disk.ToString(c)}\t{Bytes.ToString(c)}\t{Clean(App)}";
    }

    /// <summary>Reads a line; returns false for anything that isn't a valid row.</summary>
    public static bool TryParse(string line, out HistoryRow row)
    {
        row = default;
        var parts = line.Split('\t');
        var c = CultureInfo.InvariantCulture;
        if (parts.Length < 4 || parts[1].Length == 0) return false;
        if (!int.TryParse(parts[2], NumberStyles.AllowLeadingSign, c, out int disk)) return false;
        if (!long.TryParse(parts[3], NumberStyles.None, c, out long bytes) || bytes <= 0) return false;
        if (parts[0] == "D" && parts.Length == 4) { row = new HistoryRow(true, parts[1], disk, bytes, ""); return true; }
        if (parts[0] == "A" && parts.Length == 5 && parts[4].Length > 0) { row = new HistoryRow(false, parts[1], disk, bytes, parts[4]); return true; }
        return false;
    }

    public bool TryGetMinute(out long minute) => long.TryParse(Time, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out minute);

    /// <summary>App names come from file names and settings; tabs and line breaks would break the file, so they become spaces.</summary>
    public static string Clean(string app) => app.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
}

/// <summary>
/// The history files in the data folder:
/// <list type="bullet">
/// <item><c>minutes\yyyy-MM-dd.tsv</c>: per-minute amounts, one file per UTC day, kept a few days.</item>
/// <item><c>hours\yyyy-MM.tsv</c>: per-hour amounts, one file per UTC month.</item>
/// <item><c>days\yyyy.tsv</c>: per-day amounts by local date, one file per year.</item>
/// </list>
/// Files are only appended to, in batches, so the monitor itself writes little.
/// </summary>
public sealed class HistoryFiles
{
    public string MinutesDir { get; }
    public string HoursDir { get; }
    public string DaysDir { get; }

    /// <summary>Lines that could not be read the last time files were read.</summary>
    public int SkippedLines { get; private set; }

    public HistoryFiles(string dataDir)
    {
        MinutesDir = Path.Combine(dataDir, "minutes");
        HoursDir = Path.Combine(dataDir, "hours");
        DaysDir = Path.Combine(dataDir, "days");
    }

    public static string MinuteFileName(long minute) => MinuteClock.ToUtc(minute).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".tsv";
    public static string HourFileName(long hourMinute) => MinuteClock.ToUtc(hourMinute).ToString("yyyy-MM", CultureInfo.InvariantCulture) + ".tsv";
    public static string DayFileName(DateOnly day) => day.Year.ToString("0000", CultureInfo.InvariantCulture) + ".tsv";

    public void AppendMinutes(IEnumerable<HistoryRow> rows) => AppendGrouped(MinutesDir, rows, r => MinuteFileName(MinuteOf(r)));
    public void AppendHours(IEnumerable<HistoryRow> rows) => AppendGrouped(HoursDir, rows, r => HourFileName(MinuteOf(r)));
    public void AppendDays(IEnumerable<HistoryRow> rows) =>
        AppendGrouped(DaysDir, rows, r => DayFileName(DateOnly.ParseExact(r.Time, "yyyy-MM-dd", CultureInfo.InvariantCulture)));

    /// <summary>Minute rows from <paramref name="from"/> (inclusive) to <paramref name="to"/> (exclusive).</summary>
    public List<HistoryRow> ReadMinutes(long from, long to) => ReadRange(MinutesDir, FilesForMinutes(from, to, MinuteFileName, 1440), from, to);

    /// <summary>Hour rows whose hour starts from <paramref name="from"/> (inclusive) to <paramref name="to"/> (exclusive).</summary>
    public List<HistoryRow> ReadHours(long from, long to) => ReadRange(HoursDir, FilesForMinutes(from, to, HourFileName, 1440), from, to);

    /// <summary>Day rows for local dates from <paramref name="first"/> to <paramref name="last"/> (both inclusive).</summary>
    public List<HistoryRow> ReadDays(DateOnly first, DateOnly last)
    {
        var rows = new List<HistoryRow>();
        int skipped = 0;
        for (int year = first.Year; year <= last.Year; year++)
        {
            string path = Path.Combine(DaysDir, DayFileName(new DateOnly(year, 1, 1)));
            foreach (var r in ReadFile(path, ref skipped))
            {
                if (!DateOnly.TryParseExact(r.Time, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) { skipped++; continue; }
                if (d >= first && d <= last) rows.Add(r);
            }
        }
        SkippedLines = skipped;
        return rows;
    }

    /// <summary>Deletes whole files that hold only data older than the given limits.</summary>
    public void Prune(long nowMinute, DateOnly today, int minuteDays, int hourDays, int dayDays)
    {
        var nowUtc = MinuteClock.ToUtc(nowMinute).Date;
        DeleteWhere(MinutesDir, "yyyy-MM-dd", d => d < nowUtc.AddDays(-minuteDays));
        // A month file goes once the month's last day is past the limit.
        DeleteWhere(HoursDir, "yyyy-MM", d => d.AddMonths(1) <= nowUtc.AddDays(-hourDays));
        DeleteWhere(DaysDir, "yyyy", d => d.AddYears(1) <= today.ToDateTime(TimeOnly.MinValue).AddDays(-dayDays));
    }

    private static long MinuteOf(HistoryRow r) =>
        r.TryGetMinute(out long m) ? m : throw new ArgumentException($"Row time '{r.Time}' is not a minute number.");

    private static IEnumerable<string> FilesForMinutes(long from, long to, Func<long, string> name, long step)
    {
        var names = new List<string>();
        for (long m = from; m < to + step; m += step)
        {
            string n = name(Math.Min(m, to - 1));
            if (!names.Contains(n)) names.Add(n);
        }
        return names;
    }

    private List<HistoryRow> ReadRange(string dir, IEnumerable<string> files, long from, long to)
    {
        var rows = new List<HistoryRow>();
        int skipped = 0;
        foreach (var f in files)
            foreach (var r in ReadFile(Path.Combine(dir, f), ref skipped))
            {
                if (!r.TryGetMinute(out long m)) { skipped++; continue; }
                if (m >= from && m < to) rows.Add(r);
            }
        SkippedLines = skipped;
        return rows;
    }

    private static List<HistoryRow> ReadFile(string path, ref int skipped)
    {
        var rows = new List<HistoryRow>();
        if (!File.Exists(path)) return rows;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0) continue;
            if (HistoryRow.TryParse(line, out var r)) rows.Add(r); else skipped++;
        }
        return rows;
    }

    private static void AppendGrouped(string dir, IEnumerable<HistoryRow> rows, Func<HistoryRow, string> fileFor)
    {
        var groups = rows.GroupBy(fileFor).ToList();
        if (groups.Count == 0) return;
        Directory.CreateDirectory(dir);
        foreach (var g in groups)
        {
            var sb = new StringBuilder();
            foreach (var r in g) sb.Append(r.ToLine()).Append('\n');
            File.AppendAllText(Path.Combine(dir, g.Key), sb.ToString(), new UTF8Encoding(false));
        }
    }

    private static void DeleteWhere(string dir, string format, Func<DateTime, bool> tooOld)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var f in Directory.EnumerateFiles(dir, "*.tsv"))
        {
            if (DateTime.TryParseExact(Path.GetFileNameWithoutExtension(f), format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && tooOld(d))
                File.Delete(f);
        }
    }
}

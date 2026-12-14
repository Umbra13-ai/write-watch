using System.Globalization;
using System.Text.Json;

namespace WriteWatch.Core;

/// <summary>
/// All measured amounts: the last few days per minute in memory, older history per hour and per day in files.
/// Saves in batches and rolls minutes up into hours and days as they complete. Not thread-safe: the engine locks it.
/// </summary>
public sealed class UsageStore
{
    private sealed class State
    {
        public long LastMinuteSaved { get; set; }
        public long LastHourRolled { get; set; }
        public string LastDayRolled { get; set; } = "";
    }

    private readonly string _statePath;
    private readonly TimeZoneInfo _zone;
    private int _keepMinuteDays;
    private State _state = new();
    private bool _stateDirty;
    // Per-folder, extension, volume and parent-program amounts for the last 24 hours, by hour. Not saved.
    private readonly SortedDictionary<long, Dictionary<string, Dictionary<string, long>>> _folders = new();
    private readonly SortedDictionary<long, Dictionary<string, Dictionary<string, long>>> _extensions = new();
    private readonly SortedDictionary<long, Dictionary<string, Dictionary<string, long>>> _volumes = new();
    private readonly SortedDictionary<long, Dictionary<string, Dictionary<string, long>>> _parents = new();

    public MinuteBuckets<AppDisk> Apps { get; } = new();
    public MinuteBuckets<string> AppWriteOps { get; } = new();
    public MinuteBuckets<int> Drives { get; } = new();
    public HistoryFiles Files { get; }

    /// <summary>The first minute the in-memory tables hold complete data from (always the start of an hour).</summary>
    public long CoverageStart { get; private set; }

    /// <summary>Why the saved bookmarks couldn't be used at start, or null.</summary>
    public string? LoadProblem { get; private set; }

    public UsageStore(string dataDir, TimeZoneInfo zone, int keepMinuteDays)
    {
        _statePath = Path.Combine(dataDir, "state.json");
        _zone = zone;
        _keepMinuteDays = Math.Max(2, keepMinuteDays);
        Files = new HistoryFiles(dataDir);
    }

    /// <summary>Loads the saved minutes back into memory, so windows such as "the last 24 hours" survive a restart.</summary>
    public void Load(long nowMinute)
    {
        CoverageStart = MinuteClock.HourStart(nowMinute - _keepMinuteDays * 1440L);
        _state = ReadState() ?? new State
        {
            LastMinuteSaved = nowMinute - 1,
            LastHourRolled = MinuteClock.HourStart(nowMinute) - 60,
            LastDayRolled = MinuteClock.LocalDay(nowMinute, _zone).AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        };
        // A shutdown may leave a partial hour and local day in minute files. Load them before
        // pruning, even if the next start is later than the minute retention window.
        LoadMinutes(CoverageStart, nowMinute + 1);
        if (_state.LastMinuteSaved < CoverageStart && _state.LastMinuteSaved > 0)
        {
            var savedDay = MinuteClock.LocalDay(_state.LastMinuteSaved, _zone);
            long previous = MinuteClock.HourStart(MinuteClock.LocalDayStart(savedDay, _zone));
            LoadMinutes(previous, _state.LastMinuteSaved + 1);
            CoverageStart = previous;
        }
    }

    private void LoadMinutes(long from, long to)
    {
        foreach (var r in Files.ReadMinutes(from, to))
        {
            if (!r.TryGetMinute(out long m)) continue;
            if (r.IsDrive) Drives.Add(m, r.Disk, r.Bytes); else Apps.Add(m, new AppDisk(r.App, r.Disk), r.Bytes);
        }
    }

    /// <summary>
    /// Adds an amount. Amounts for minutes already saved (a late report) count toward the first unsaved minute, so
    /// totals stay right and nothing is saved twice.
    /// </summary>
    public void AddApp(long minute, string app, int disk, long bytes, long writeOps = 0)
    {
        long placed = Placed(minute);
        Apps.Add(placed, new AppDisk(app, disk), bytes);
        if (writeOps > 0) AppWriteOps.Add(placed, app, writeOps);
    }
    public void AddDrive(long minute, int disk, long bytes) => Drives.Add(Placed(minute), disk, bytes);

    public void AddFolder(long minute, string app, string folder, long bytes) => AddKeyed(_folders, minute, app, folder, bytes);
    public void AddExtension(long minute, string app, string ext, long bytes) => AddKeyed(_extensions, minute, app, ext, bytes);
    public void AddVolume(long minute, string app, string volume, long bytes) => AddKeyed(_volumes, minute, app, volume, bytes);
    public void AddParent(long minute, string app, string parent, long bytes) => AddKeyed(_parents, minute, app, parent, bytes);

    private static void AddKeyed(SortedDictionary<long, Dictionary<string, Dictionary<string, long>>> map, long minute, string app, string key, long bytes)
    {
        if (bytes <= 0 || key.Length == 0) return;
        long hour = MinuteClock.HourStart(minute);
        if (!map.TryGetValue(hour, out var byApp)) map[hour] = byApp = new(StringComparer.OrdinalIgnoreCase);
        if (!byApp.TryGetValue(app, out var byKey)) byApp[app] = byKey = new(StringComparer.OrdinalIgnoreCase);
        byKey[key] = byKey.GetValueOrDefault(key) + bytes;
    }

    private static List<(string Key, long Bytes)> TopKeyedFor(SortedDictionary<long, Dictionary<string, Dictionary<string, long>>> map, string app, int max)
    {
        var sum = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var byApp in map.Values)
            if (byApp.TryGetValue(app, out var byKey))
                foreach (var (k, b) in byKey) sum[k] = sum.GetValueOrDefault(k) + b;
        return sum.OrderByDescending(kv => kv.Value).Take(max).Select(kv => (kv.Key, kv.Value)).ToList();
    }

    /// <summary>The folder the app wrote most into over the last 24 hours (exact measurement only), or null.</summary>
    public string? TopFolderFor(string app) => TopFoldersFor(app, 1).FirstOrDefault().Folder;

    /// <summary>Top folders the app wrote into over the last 24 hours (exact measurement only).</summary>
    public List<(string Folder, long Bytes)> TopFoldersFor(string app, int max = 10) =>
        TopKeyedFor(_folders, app, max).Select(x => (x.Key, x.Bytes)).ToList();

    /// <summary>Top folders across all apps over the last 24 hours (exact measurement only), with the busiest app per folder.</summary>
    public List<(string Folder, long Bytes, string TopApp)> TopFoldersAll(int max = 100)
    {
        var totals = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var perFolderApp = new Dictionary<string, Dictionary<string, long>>(StringComparer.OrdinalIgnoreCase);
        foreach (var byApp in _folders.Values)
        {
            foreach (var (app, byFolder) in byApp)
            {
                foreach (var (folder, bytes) in byFolder)
                {
                    totals[folder] = totals.GetValueOrDefault(folder) + bytes;
                    if (!perFolderApp.TryGetValue(folder, out var apps)) perFolderApp[folder] = apps = new(StringComparer.OrdinalIgnoreCase);
                    apps[app] = apps.GetValueOrDefault(app) + bytes;
                }
            }
        }
        return totals.OrderByDescending(kv => kv.Value).Take(max)
            .Select(kv => (kv.Key, kv.Value, perFolderApp[kv.Key].MaxBy(a => a.Value).Key))
            .ToList();
    }

    /// <summary>Top file extensions the app wrote over the last 24 hours (exact measurement only).</summary>
    public List<(string Extension, long Bytes)> TopExtensionsFor(string app, int max = 8) =>
        TopKeyedFor(_extensions, app, max).Select(x => (x.Key, x.Bytes)).ToList();

    /// <summary>Drive letters (volumes such as C:, G:) the app wrote to over the last 24 hours (exact measurement only).</summary>
    public List<(string Volume, long Bytes)> VolumesFor(string app) =>
        TopKeyedFor(_volumes, app, 26).Select(x => (x.Key, x.Bytes)).ToList();

    /// <summary>Parent apps that spawned this app over the last 24 hours (exact measurement only).</summary>
    public List<(string Parent, long Bytes)> ParentsFor(string app, int max = 5) =>
        TopKeyedFor(_parents, app, max).Select(x => (x.Key, x.Bytes)).ToList();

    /// <summary>Write operation counts per app over a recent minute range (in-memory minutes).</summary>
    public Dictionary<string, long> AppWriteOpsTotals(long from, long to)
    {
        var raw = AppWriteOps.Sum(Math.Max(from, CoverageStart), to);
        var ci = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in raw) ci[k] = ci.GetValueOrDefault(k) + v;
        return ci;
    }

    private long Placed(long minute) => Math.Max(minute, _state.LastMinuteSaved + 1);

    /// <summary>
    /// Saves every complete minute not yet saved, writes the hours and local days that have completed, removes
    /// memory and files past their keep limits, and saves the bookmarks. Returns the number of rows written.
    /// </summary>
    public int Save(long nowMinute, int keepMinuteDays, int keepHourlyDays, int keepDailyDays)
    {
        _keepMinuteDays = Math.Max(2, keepMinuteDays);
        int written = 0;

        // Each bookmark moves only after its rows are written, and is saved straight away, so a failed write is
        // retried at the next save instead of leaving a gap.

        // 1. Complete minutes.
        var minuteRows = new List<HistoryRow>();
        foreach (var (m, byKey) in Apps.Range(_state.LastMinuteSaved + 1, nowMinute))
            foreach (var (k, b) in byKey) minuteRows.Add(new HistoryRow(false, Str(m), k.Disk, b, k.App));
        foreach (var (m, byDisk) in Drives.Range(_state.LastMinuteSaved + 1, nowMinute))
            foreach (var (d, b) in byDisk) minuteRows.Add(new HistoryRow(true, Str(m), d, b, ""));
        Files.AppendMinutes(minuteRows);
        written += minuteRows.Count;
        if (nowMinute - 1 > _state.LastMinuteSaved)
        {
            _state.LastMinuteSaved = nowMinute - 1;
            _stateDirty = true;
        }
        WriteState();

        // 2. Complete hours.
        var hourRows = new List<HistoryRow>();
        long lastHour = _state.LastHourRolled;
        for (long hour = Math.Max(lastHour + 60, CoverageStart); hour + 60 <= nowMinute; hour += 60)
        {
            hourRows.AddRange(RowsFor(hour, hour + 60, Str(hour)));
            lastHour = hour;
        }
        Files.AppendHours(hourRows);
        written += hourRows.Count;
        if (lastHour != _state.LastHourRolled)
        {
            _state.LastHourRolled = lastHour;
            _stateDirty = true;
            WriteState();
        }

        // 3. Complete local days.
        var dayRows = new List<HistoryRow>();
        var day = DateOnly.ParseExact(_state.LastDayRolled, "yyyy-MM-dd", CultureInfo.InvariantCulture).AddDays(1);
        string lastDay = _state.LastDayRolled;
        while (MinuteClock.LocalDayStart(day.AddDays(1), _zone) <= nowMinute)
        {
            long start = MinuteClock.LocalDayStart(day, _zone), end = MinuteClock.LocalDayStart(day.AddDays(1), _zone);
            if (end > CoverageStart) dayRows.AddRange(RowsFor(Math.Max(start, CoverageStart), end, Str(day)));
            lastDay = Str(day);
            day = day.AddDays(1);
        }
        Files.AppendDays(dayRows);
        written += dayRows.Count;
        if (lastDay != _state.LastDayRolled)
        {
            _state.LastDayRolled = lastDay;
            _stateDirty = true;
            WriteState();
        }

        // 4. Keep limits.
        long keepFrom = MinuteClock.HourStart(nowMinute - _keepMinuteDays * 1440L);
        if (keepFrom > CoverageStart)
        {
            Apps.PruneBefore(keepFrom);
            AppWriteOps.PruneBefore(keepFrom);
            Drives.PruneBefore(keepFrom);
            CoverageStart = keepFrom;
        }
        foreach (var map in new[] { _folders, _extensions, _volumes, _parents })
            foreach (var h in map.Keys.Where(h => h < nowMinute - 1440).ToList()) map.Remove(h);
        Files.Prune(nowMinute, MinuteClock.LocalDay(nowMinute, _zone), _keepMinuteDays, keepHourlyDays, keepDailyDays);

        return written;
    }

    private IEnumerable<HistoryRow> RowsFor(long from, long to, string time)
    {
        foreach (var (k, b) in Apps.Sum(from, to)) yield return new HistoryRow(false, time, k.Disk, b, k.App);
        foreach (var (d, b) in Drives.Sum(from, to)) yield return new HistoryRow(true, time, d, b, "");
    }

    // ---- Queries -------------------------------------------------------------------------------------------

    /// <summary>
    /// Bytes per app (and disk) from <paramref name="from"/> to <paramref name="to"/> (exclusive). Recent minutes come
    /// from memory; anything older comes from the hourly files, counted by whole hours.
    /// </summary>
    public Dictionary<string, AlertRules.AppTotal> AppTotals(long from, long to)
    {
        var sums = Apps.Sum(Math.Max(from, CoverageStart), to);
        if (from < CoverageStart)
        {
            // For windows past hourly retention, read daily files for older completed days; else hourly files.
            foreach (var r in Files.ReadHours(MinuteClock.HourStart(from), Math.Min(CoverageStart, to)))
                if (!r.IsDrive) { var k = new AppDisk(r.App, r.Disk); sums[k] = sums.GetValueOrDefault(k) + r.Bytes; }
        }
        return AlertRules.ByApp(sums);
    }

    /// <summary>Average bytes written per day per app over the 7 completed local days before today.</summary>
    public Dictionary<string, double> AppSevenDayDailyAverage(long nowMinute)
    {
        var today = MinuteClock.LocalDay(nowMinute, _zone);
        long end = MinuteClock.LocalDayStart(today, _zone);
        long start = MinuteClock.LocalDayStart(today.AddDays(-7), _zone);
        var totals = AppTotals(start, end);
        // Count how many of those 7 days actually have data (at least 1 day) so a fresh install doesn't divide 1 day by 7.
        int activeDays = 0;
        for (int i = 1; i <= 7; i++)
        {
            var d = today.AddDays(-i);
            long ds = MinuteClock.LocalDayStart(d, _zone), de = MinuteClock.LocalDayStart(d.AddDays(1), _zone);
            if (AppTotals(ds, de).Count > 0 || DriveTotals(ds, de).Count > 0) activeDays++;
        }
        if (activeDays == 0) return new(StringComparer.OrdinalIgnoreCase);
        var avg = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (app, t) in totals) avg[app] = (double)t.Bytes / activeDays;
        return avg;
    }

    /// <summary>Bytes per disk from the drives' own counters over a range, like <see cref="AppTotals"/>.</summary>
    public Dictionary<int, long> DriveTotals(long from, long to)
    {
        var sums = Drives.Sum(Math.Max(from, CoverageStart), to);
        if (from < CoverageStart)
            foreach (var r in Files.ReadHours(MinuteClock.HourStart(from), Math.Min(CoverageStart, to)))
                if (r.IsDrive) sums[r.Disk] = sums.GetValueOrDefault(r.Disk) + r.Bytes;
        return sums;
    }

    /// <summary>What a chart series counts: one app, every app, or one drive's own counter.</summary>
    public sealed record SeriesFilter(string? App, int? Disk)
    {
        public static SeriesFilter ForApp(string app) => new(app, null);
        public static SeriesFilter ForDrive(int disk) => new(null, disk);
        public bool Matches(HistoryRow r) => Disk is int d ? r.IsDrive && r.Disk == d : !r.IsDrive && string.Equals(r.App, App, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Bytes per minute for the last <paramref name="count"/> minutes ending with <paramref name="lastMinute"/>.</summary>
    public long[] MinuteSeries(SeriesFilter f, long lastMinute, int count)
    {
        var result = new long[count];
        long first = lastMinute - count + 1;
        if (f.Disk is int disk)
            foreach (var (m, byDisk) in Drives.Range(first, lastMinute + 1)) result[m - first] += byDisk.GetValueOrDefault(disk);
        else
            foreach (var (m, byKey) in Apps.Range(first, lastMinute + 1))
                foreach (var (k, b) in byKey) if (string.Equals(k.App, f.App, StringComparison.OrdinalIgnoreCase)) result[m - first] += b;
        return result;
    }

    /// <summary>Bytes per hour for <paramref name="count"/> hours starting at <paramref name="firstHour"/>.</summary>
    public long[] HourSeries(SeriesFilter f, long firstHour, int count)
    {
        var result = new long[count];
        long end = firstHour + count * 60L;
        foreach (var r in Files.ReadHours(firstHour, Math.Min(CoverageStart, end)))
            if (f.Matches(r) && r.TryGetMinute(out long h)) result[(h - firstHour) / 60] += r.Bytes;
        long start = Math.Max(firstHour, CoverageStart);
        if (f.Disk is int disk)
        {
            foreach (var (minute, amounts) in Drives.Range(start, end))
                result[(minute - firstHour) / 60] += amounts.GetValueOrDefault(disk);
        }
        else
        {
            foreach (var (minute, amounts) in Apps.Range(start, end))
                foreach (var (key, bytes) in amounts)
                    if (string.Equals(key.App, f.App, StringComparison.OrdinalIgnoreCase))
                        result[(minute - firstHour) / 60] += bytes;
        }
        return result;
    }

    /// <summary>Bytes per local day for <paramref name="count"/> days starting at <paramref name="firstDay"/>.</summary>
    public long[] DaySeries(SeriesFilter f, DateOnly firstDay, int count)
    {
        var result = new long[count];
        var lastDay = firstDay.AddDays(count - 1);
        foreach (var r in Files.ReadDays(firstDay, lastDay))
        {
            var d = DateOnly.ParseExact(r.Time, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (MinuteClock.LocalDayStart(d, _zone) >= CoverageStart || !f.Matches(r)) continue;
            result[d.DayNumber - firstDay.DayNumber] += r.Bytes;
        }
        for (int i = 0; i < count; i++)
        {
            var d = firstDay.AddDays(i);
            long start = MinuteClock.LocalDayStart(d, _zone), end = MinuteClock.LocalDayStart(d.AddDays(1), _zone);
            if (start < CoverageStart) continue;
            if (f.Disk is int disk) result[i] = Drives.Sum(start, end).GetValueOrDefault(disk);
            else result[i] = Apps.Sum(start, end).Where(kv => string.Equals(kv.Key.App, f.App, StringComparison.OrdinalIgnoreCase)).Sum(kv => kv.Value);
        }
        return result;
    }

    // ---- Bookmarks -----------------------------------------------------------------------------------------

    private State? ReadState()
    {
        if (!File.Exists(_statePath)) return null;
        try
        {
            var s = JsonSerializer.Deserialize<State>(File.ReadAllText(_statePath));
            if (s is null || s.LastMinuteSaved < 0 || s.LastMinuteSaved > MinuteClock.ToMinute(DateTime.MaxValue)
                || s.LastHourRolled < 0 || s.LastHourRolled > MinuteClock.ToMinute(DateTime.MaxValue)
                || !DateOnly.TryParseExact(s.LastDayRolled, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                || day == DateOnly.MaxValue)
            {
                LoadProblem = "state.json was incomplete; hourly and daily roll-ups restart from now.";
                return null;
            }
            return s;
        }
        catch (JsonException e)
        {
            // Rebuilt from "now": at worst the hour and day roll-ups restart from the current hour. The status line shows this.
            LoadProblem = $"state.json could not be read ({e.Message}); hourly and daily roll-ups restart from now.";
            return null;
        }
    }

    private void WriteState()
    {
        if (!_stateDirty) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
        string tmp = _statePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_state));
        File.Move(tmp, _statePath, overwrite: true);
        _stateDirty = false;
    }

    private static string Str(long minute) => minute.ToString(CultureInfo.InvariantCulture);
    private static string Str(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}

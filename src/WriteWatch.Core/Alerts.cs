using System.Text.Json;
using System.Text.Json.Serialization;

namespace WriteWatch.Core;

public enum AlertKind
{
    /// <summary>An app wrote more than its hourly limit in the last 60 minutes.</summary>
    AppHour,
    /// <summary>An app wrote more than its daily limit in the last 24 hours.</summary>
    AppDay,
    /// <summary>An app wrote faster than the sustained rate in every one of the last N minutes.</summary>
    AppSustained,
    /// <summary>A whole drive took more than its daily limit in the last 24 hours.</summary>
    DriveDay,
}

/// <summary>One alert, with everything needed to say why it fired.</summary>
public sealed record WriteAlert
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public DateTime TimeUtc { get; init; }
    [JsonConverter(typeof(JsonStringEnumConverter))] public AlertKind Kind { get; init; }
    /// <summary>The app name, or "disk N" for a drive alert.</summary>
    public string Subject { get; init; } = "";
    public string Title { get; init; } = "";
    /// <summary>The full reason: what wrote how much, over what time, against which limit, where, and how it was measured.</summary>
    public string Why { get; init; } = "";
    public long Bytes { get; init; }
    public int WindowMinutes { get; init; }
    /// <summary>The limit that was passed: bytes for amount rules, bytes per second for the sustained rule.</summary>
    public double Limit { get; init; }
    [JsonConverter(typeof(JsonStringEnumConverter))] public MeasurementMode Mode { get; init; }
    public List<string> Paths { get; init; } = new();
    public List<string> Drives { get; init; } = new();
    public string? TopFolder { get; init; }

    public string CooldownKey => CooldownTracker.Key(Kind, Subject);
}

/// <summary>Facts about apps and disks that alerts quote: program paths, drive names, busiest folder.</summary>
public interface IAlertContext
{
    IReadOnlyList<string> PathsFor(string app);
    string DiskLabel(int disk);
    string? TopFolderFor(string app);
}

/// <summary>Remembers when each (rule, subject) last alerted, so it alerts again only after the cooldown.</summary>
public sealed class CooldownTracker
{
    private readonly Dictionary<string, DateTime> _last = new(StringComparer.OrdinalIgnoreCase);

    public static string Key(AlertKind kind, string subject) => kind + "|" + subject;

    public bool IsCoolingDown(string key, DateTime nowUtc, TimeSpan cooldown) =>
        _last.TryGetValue(key, out var t) && nowUtc - t < cooldown;

    public void Record(string key, DateTime timeUtc)
    {
        if (!_last.TryGetValue(key, out var t) || timeUtc > t) _last[key] = timeUtc;
    }

    /// <summary>Restores the cooldowns from saved alerts, so a restart doesn't repeat recent alerts.</summary>
    public void Seed(IEnumerable<WriteAlert> history)
    {
        foreach (var a in history) Record(a.CooldownKey, a.TimeUtc);
    }
}

/// <summary>
/// Checks the alert rules against the per-minute tables. One authoritative place for every rule: the engine calls
/// it once a minute and the tests call it directly.
/// </summary>
public static class AlertRules
{
    public const int HourWindow = 60;
    public const int DayWindow = 24 * 60;

    /// <summary>The limits that apply to one app after its override, with 0 meaning off.</summary>
    public sealed record AppLimits(long HourBytes, long DayBytes, double SustainedBytesPerSecond, int SustainedMinutes);

    public static AppLimits LimitsFor(AppSettings s, string app)
    {
        var o = s.OverrideFor(app);
        return new AppLimits(
            Units.GigabytesToBytes(o?.HourLimitGB ?? s.AppHourLimitGB),
            Units.GigabytesToBytes(o?.DayLimitGB ?? s.AppDayLimitGB),
            (o?.SustainedRateMBps ?? s.SustainedRateMBps) * Units.MB,
            o?.SustainedMinutes ?? s.SustainedMinutes);
    }

    /// <summary>
    /// The alerts due at <paramref name="nowMinute"/> (the current, still-filling minute). Amount windows end with the
    /// current minute; the sustained rule looks only at complete minutes. Alerts in their cooldown are not returned,
    /// and the cooldown is recorded for those that are.
    /// </summary>
    public static List<WriteAlert> Evaluate(
        long nowMinute, DateTime nowUtc,
        MinuteBuckets<AppDisk> apps, MinuteBuckets<int> drives,
        AppSettings settings, MeasurementMode mode,
        IAlertContext context, CooldownTracker cooldowns)
    {
        var alerts = new List<WriteAlert>();
        var cooldown = TimeSpan.FromHours(settings.AlertCooldownHours);

        var hour = ByApp(apps.Sum(nowMinute - HourWindow + 1, nowMinute + 1));
        var day = ByApp(apps.Sum(nowMinute - DayWindow + 1, nowMinute + 1));

        foreach (var (app, total) in day.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (settings.IsIgnored(app)) continue;
            var lim = LimitsFor(settings, app);

            if (lim.HourBytes > 0 && hour.TryGetValue(app, out var h) && h.Bytes > lim.HourBytes)
                Add(alerts, cooldowns, cooldown, nowUtc, AppAlert(AlertKind.AppHour, app, h, HourWindow, lim.HourBytes, context, nowUtc));

            if (lim.DayBytes > 0 && total.Bytes > lim.DayBytes)
                Add(alerts, cooldowns, cooldown, nowUtc, AppAlert(AlertKind.AppDay, app, total, DayWindow, lim.DayBytes, context, nowUtc));

            if (lim.SustainedBytesPerSecond > 0 && lim.SustainedMinutes > 0)
            {
                var s = Sustained(apps, app, nowMinute, lim.SustainedMinutes, lim.SustainedBytesPerSecond);
                if (s is not null)
                    Add(alerts, cooldowns, cooldown, nowUtc, SustainedAlert(app, s, lim, context, nowUtc));
            }
        }

        long driveLimit = Units.GigabytesToBytes(settings.DriveDayLimitGB);
        if (driveLimit > 0)
        {
            foreach (var (disk, bytes) in drives.Sum(nowMinute - DayWindow + 1, nowMinute + 1).OrderBy(kv => kv.Key))
            {
                if (bytes <= driveLimit) continue;
                string label = context.DiskLabel(disk);
                Add(alerts, cooldowns, cooldown, nowUtc, new WriteAlert
                {
                    TimeUtc = nowUtc,
                    Kind = AlertKind.DriveDay,
                    Subject = "disk " + disk,
                    Title = $"{label} took {Units.FormatBytes(bytes)} of writes in 24 hours",
                    Why = $"{label} took {Units.FormatBytes(bytes)} of writes in the last 24 hours, over the daily drive limit of " +
                          $"{Units.FormatBytes(driveLimit)}. This counts every write the drive received, from all programs " +
                          "(the drive's own Windows counters).",
                    Bytes = bytes,
                    WindowMinutes = DayWindow,
                    Limit = driveLimit,
                    Mode = mode,
                    Drives = new List<string> { label },
                });
            }
        }
        return alerts;
    }

    /// <summary>An app's total over a window, and how it splits across disks.</summary>
    public sealed record AppTotal(long Bytes, Dictionary<int, long> PerDisk);

    public static Dictionary<string, AppTotal> ByApp(Dictionary<AppDisk, long> sums)
    {
        var result = new Dictionary<string, AppTotal>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, b) in sums)
        {
            if (!result.TryGetValue(k.App, out var t)) result[k.App] = t = new AppTotal(0, new Dictionary<int, long>());
            t.PerDisk[k.Disk] = t.PerDisk.GetValueOrDefault(k.Disk) + b;
            result[k.App] = t with { Bytes = t.Bytes + b };
        }
        return result;
    }

    private sealed record SustainedRun(long Bytes, double SlowestBytesPerSecond, Dictionary<int, long> PerDisk);

    /// <summary>The last <paramref name="minutes"/> complete minutes, if every one of them was at or above the rate.</summary>
    private static SustainedRun? Sustained(MinuteBuckets<AppDisk> apps, string app, long nowMinute, int minutes, double bytesPerSecond)
    {
        Dictionary<int, long>? perDisk = null;
        double slowest = double.MaxValue;
        long total = 0;
        for (int offset = 1; offset <= minutes; offset++)
        {
            if (apps.At(nowMinute - offset) is not { } amounts) return null;
            long bytes = 0;
            foreach (var (key, value) in amounts)
            {
                if (!string.Equals(key.App, app, StringComparison.OrdinalIgnoreCase)) continue;
                bytes += value;
                perDisk ??= new();
                perDisk[key.Disk] = perDisk.GetValueOrDefault(key.Disk) + value;
            }
            double rate = bytes / 60.0;
            if (rate < bytesPerSecond) return null;
            slowest = Math.Min(slowest, rate);
            total += bytes;
        }
        if (perDisk is null) return null;
        return new SustainedRun(total, slowest, perDisk);
    }

    private static WriteAlert AppAlert(AlertKind kind, string app, AppTotal t, int window, long limit, IAlertContext ctx, DateTime nowUtc)
    {
        string span = window == HourWindow ? "the last 60 minutes" : "the last 24 hours";
        string rule = window == HourWindow ? "per-hour" : "per-day";
        var mode = ModeFor(t.PerDisk);
        var drives = DriveLabels(t.PerDisk, ctx);
        var paths = ctx.PathsFor(app).ToList();
        string? folder = ctx.TopFolderFor(app);
        return new WriteAlert
        {
            TimeUtc = nowUtc,
            Kind = kind,
            Subject = app,
            Title = $"{app} wrote {Units.FormatBytes(t.Bytes)} in {(window == HourWindow ? "an hour" : "24 hours")}",
            Why = $"{app} wrote {Units.FormatBytes(t.Bytes)} in {span}, over its {rule} limit of {Units.FormatBytes(limit)}." +
                  Details(paths, drives, folder, mode, mode == MeasurementMode.Approximate && drives.Count > 1),
            Bytes = t.Bytes,
            WindowMinutes = window,
            Limit = limit,
            Mode = mode,
            Paths = paths,
            Drives = drives,
            TopFolder = folder,
        };
    }

    private static WriteAlert SustainedAlert(string app, SustainedRun s, AppLimits lim, IAlertContext ctx, DateTime nowUtc)
    {
        var mode = ModeFor(s.PerDisk);
        var drives = DriveLabels(s.PerDisk, ctx);
        var paths = ctx.PathsFor(app).ToList();
        string? folder = ctx.TopFolderFor(app);
        return new WriteAlert
        {
            TimeUtc = nowUtc,
            Kind = AlertKind.AppSustained,
            Subject = app,
            Title = $"{app} has written over {Units.FormatRate(lim.SustainedBytesPerSecond)} for {Minutes(lim.SustainedMinutes)}",
            Why = $"{app} wrote at least {Units.FormatRate(s.SlowestBytesPerSecond)} " +
                  (lim.SustainedMinutes == 1 ? "in the last complete minute" : $"in every one of the last {lim.SustainedMinutes} minutes") +
                  $" ({Units.FormatBytes(s.Bytes)} in all), over the sustained limit of {Units.FormatRate(lim.SustainedBytesPerSecond)} " +
                  $"for {Minutes(lim.SustainedMinutes)}." + Details(paths, drives, folder, mode, mode == MeasurementMode.Approximate && drives.Count > 1),
            Bytes = s.Bytes,
            WindowMinutes = lim.SustainedMinutes,
            Limit = lim.SustainedBytesPerSecond,
            Mode = mode,
            Paths = paths,
            Drives = drives,
            TopFolder = folder,
        };
    }

    private static string Minutes(int n) => n == 1 ? "1 minute" : $"{n} minutes";

    private static List<string> DriveLabels(Dictionary<int, long> perDisk, IAlertContext ctx) =>
        perDisk.OrderByDescending(kv => kv.Value).Select(kv => ctx.DiskLabel(kv.Key)).ToList();

    // -1 is the persisted process-counter marker, even if the sensor is active again now.
    private static MeasurementMode ModeFor(Dictionary<int, long> disks) =>
        disks.ContainsKey(-1) ? MeasurementMode.Approximate : MeasurementMode.Exact;

    private static string Details(List<string> paths, List<string> drives, string? folder, MeasurementMode mode, bool mixed)
    {
        var parts = new List<string>();
        if (paths.Count > 0) parts.Add((paths.Count == 1 ? " Program: " : " Programs: ") + string.Join("; ", paths) + ".");
        if (drives.Count > 0) parts.Add(" Drive: " + string.Join(", ", drives) + ".");
        if (folder is not null) parts.Add(" Busiest folder: " + folder + ".");
        parts.Add(mixed
            ? " This window combines kernel disk events and approximate process write counters."
            : mode == MeasurementMode.Exact
            ? " Measured from kernel disk events (bytes that reached the disk)."
            : " Measured with process write counters (approximate: includes writes to network shares and pipes, and data that never reached the disk).");
        return string.Concat(parts);
    }

    private static void Add(List<WriteAlert> alerts, CooldownTracker cooldowns, TimeSpan cooldown, DateTime nowUtc, WriteAlert alert)
    {
        if (cooldowns.IsCoolingDown(alert.CooldownKey, nowUtc, cooldown)) return;
        cooldowns.Record(alert.CooldownKey, nowUtc);
        alerts.Add(alert);
    }
}

/// <summary>Saved alert history: alerts.jsonl, one alert per line.</summary>
public sealed class AlertLog
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };
    public string FilePath { get; }
    public AlertLog(string dataDir) => FilePath = Path.Combine(dataDir, "alerts.jsonl");

    public void Append(IEnumerable<WriteAlert> alerts)
    {
        var lines = alerts.Select(a => JsonSerializer.Serialize(a, Options)).ToList();
        if (lines.Count == 0) return;
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.AppendAllLines(FilePath, lines);
    }

    /// <summary>Every readable saved alert, oldest first. Lines that aren't alerts are skipped and counted.</summary>
    public List<WriteAlert> ReadAll(out int skipped)
    {
        skipped = 0;
        var list = new List<WriteAlert>();
        if (!File.Exists(FilePath)) return list;
        foreach (var line in File.ReadLines(FilePath))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var a = JsonSerializer.Deserialize<WriteAlert>(line, Options);
                if (a is null || a.Subject.Length == 0) skipped++; else list.Add(a);
            }
            catch (JsonException) { skipped++; }
        }
        return list;
    }

    /// <summary>Drops alerts older than the cutoff, rewriting the file only when there is something to drop.</summary>
    public void PruneBefore(DateTime cutoffUtc)
    {
        var all = ReadAll(out int skipped);
        var keep = all.Where(a => a.TimeUtc >= cutoffUtc).ToList();
        if (keep.Count == all.Count && skipped == 0) return;
        string tmp = FilePath + ".tmp";
        File.WriteAllLines(tmp, keep.Select(a => JsonSerializer.Serialize(a, Options)));
        File.Move(tmp, FilePath, overwrite: true);
    }
}

/// <summary>Writes a short Markdown note per alert into a folder the user chose (off by default).</summary>
public static class AlertNotes
{
    /// <summary>Writes the note and returns its path. Throws if the folder is missing or can't be written.</summary>
    public static string Write(string folder, WriteAlert alert, TimeZoneInfo zone)
    {
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException($"The alert notes folder doesn't exist: {folder}");
        var local = TimeZoneInfo.ConvertTimeFromUtc(alert.TimeUtc, zone);
        string safeSubject = new string(alert.Subject.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' ? c : '-').ToArray()).Trim('-');
        string name = $"write-watch-alert-{local:yyyyMMdd-HHmmss}-{safeSubject}.md";
        string path = Path.Combine(folder, name);
        string text =
            $"# {Product.Name} alert: {alert.Title}\n\n" +
            $"- Time: {local:yyyy-MM-dd HH:mm} ({zone.StandardName})\n" +
            $"- Rule: {RuleName(alert.Kind)}\n" +
            $"- Amount: {Units.FormatBytes(alert.Bytes)}\n\n" +
            $"{alert.Why}\n\n" +
            $"Open {Product.Name} from the tray for the app's history.\n";
        File.WriteAllText(path, text);
        return path;
    }

    public static string RuleName(AlertKind kind) => kind switch
    {
        AlertKind.AppHour => "App writes per hour",
        AlertKind.AppDay => "App writes per day",
        AlertKind.AppSustained => "Sustained app write rate",
        AlertKind.DriveDay => "Drive writes per day",
        _ => kind.ToString(),
    };
}

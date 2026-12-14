using System.Diagnostics;
using WriteWatch.Core.Sensor;

namespace WriteWatch.Core;

/// <summary>Reads the disks; the real one asks Windows, tests supply their own.</summary>
public interface IDriveReader
{
    List<DiskInfo> Inventory();
    Dictionary<int, long> BytesWritten(IEnumerable<int> disks);
    DriveHealth? Health(int disk, DateTime utcNow, out string? error);
}

public sealed class SystemDriveReader : IDriveReader
{
    public List<DiskInfo> Inventory() => Drives.ReadInventory();
    public Dictionary<int, long> BytesWritten(IEnumerable<int> disks) => Drives.ReadBytesWritten(disks);
    public DriveHealth? Health(int disk, DateTime utcNow, out string? error) => Drives.ReadNvmeHealth(disk, utcNow, out error);
}

public sealed class EngineOptions
{
    public required string DataDir { get; init; }
    public Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;
    public TimeZoneInfo Zone { get; init; } = TimeZoneInfo.Local;
    public IDriveReader Drives { get; init; } = new SystemDriveReader();
    /// <summary>Tests: measure with this source only (no sensor, no counters).</summary>
    public IWriteSource? OnlySource { get; init; }
    /// <summary>Ask the Write Watch sensor for exact numbers when it is running.</summary>
    public bool UseSensor { get; init; }
    public string SensorPipeName { get; init; } = SensorPipe.Name;
    /// <summary>Who must own the sensor's pipe for its numbers to be trusted (SYSTEM for the real sensor).</summary>
    public string SensorOwnerSid { get; init; } = SensorPipe.SystemSid;
}

/// <summary>What the engine is doing, for the status line and the headless report.</summary>
public sealed record EngineStatus
{
    public MeasurementMode Mode { get; init; }
    public string Source { get; init; } = "";
    public string? SensorProblem { get; init; }
    public string? LastError { get; init; }
    public DateTime StartedUtc { get; init; }
    public long SelfWrittenBytes { get; init; }
    public int UnreadableProcesses { get; init; }
    public long EventsLost { get; init; }
    public IReadOnlyList<string> Problems { get; init; } = Array.Empty<string>();
    public DateTime? LastSaveUtc { get; init; }
    public int RowsSaved { get; init; }
}

/// <summary>
/// The monitor: measures every few seconds, keeps the tables, checks the alert rules once a minute, and saves in
/// batches. All public members are thread-safe.
/// </summary>
public sealed class WatchEngine : IDisposable, IAlertContext
{
    /// <summary>How often a missing sensor is looked for again. Looking costs a short wait, so not every sample.</summary>
    private static readonly TimeSpan SensorRetry = TimeSpan.FromSeconds(60);
    /// <summary>How often the list of disks and drive letters is read again (drives can be plugged in).</summary>
    private static readonly TimeSpan InventoryRefresh = TimeSpan.FromMinutes(10);

    private readonly object _sync = new();
    private readonly object _tickGate = new();
    private bool _disposed;
    private readonly EngineOptions _o;
    private readonly SettingsStore _settingsStore;
    private readonly UsageStore _store;
    private readonly AppCatalog _catalog;
    private readonly AlertLog _alertLog;
    private readonly HealthLog _healthLog;
    private readonly CooldownTracker _cooldowns = new();
    private readonly CounterSource? _counters;
    private readonly SensorSource? _sensor;
    private readonly List<WriteAlert> _recentAlerts = new();
    private readonly Dictionary<int, long> _lastDiskCounters = new();
    private readonly List<string> _loadProblems = new();

    private AppSettings _settings;
    private AppGrouper _grouper;
    private IWriteSource? _active;
    private DateTime _lastSensorTry = DateTime.MinValue;
    private DateTime _lastInventory = DateTime.MinValue;
    private DateTime _lastHealth = DateTime.MinValue;
    private DateTime _lastSave;
    private DateTime _lastDailyPrune = DateTime.MinValue;
    private long _lastEvaluatedMinute;
    private List<DiskInfo> _disks = new();
    private Dictionary<int, (DriveHealth Health, DiskInfo? Disk)> _health = new();
    private string? _healthProblem;
    private string? _sensorProblem;
    private string? _lastError;
    private string? _notesProblem;
    private string? _alertLogProblem;
    private DateTime _startedUtc;
    private DateTime? _lastSaveUtc;
    private int _rowsSaved;
    private Timer? _timer;

    /// <summary>Raised (on a worker thread) for each new alert.</summary>
    public event Action<WriteAlert>? AlertRaised;

    public WatchEngine(EngineOptions options)
    {
        _o = options;
        Directory.CreateDirectory(options.DataDir);
        _settingsStore = new SettingsStore(options.DataDir);
        _settings = _settingsStore.Load();
        _loadProblems.AddRange(_settingsStore.LoadProblems);
        _grouper = new AppGrouper(_settings.AppGroups);
        _store = new UsageStore(options.DataDir, options.Zone, _settings.KeepMinuteDetailDays);
        _catalog = new AppCatalog(options.DataDir);
        _alertLog = new AlertLog(options.DataDir);
        _healthLog = new HealthLog(options.DataDir);
        if (options.OnlySource is null)
        {
            _counters = new CounterSource(options.UtcNow());
            if (options.UseSensor) _sensor = new SensorSource(options.SensorPipeName, options.SensorOwnerSid);
        }
    }

    public string DataDir => _o.DataDir;

    /// <summary>Loads saved history and starts sampling on a timer.</summary>
    public void Start()
    {
        StartWithoutTimer();
        _timer = new Timer(_ => Tick(), null, TimeSpan.Zero, TimeSpan.FromSeconds(Settings.SampleSeconds));
    }

    /// <summary>Loads saved history without starting the timer (tests drive <see cref="Tick"/> themselves).</summary>
    public void StartWithoutTimer()
    {
        lock (_sync)
        {
            var now = _o.UtcNow();
            _startedUtc = now;
            _lastSave = now;
            long minute = MinuteClock.ToMinute(now);
            _store.Load(minute);
            _catalog.Load();
            if (_store.LoadProblem is { } sp) _loadProblems.Add(sp);
            if (_catalog.LoadProblem is { } cp) _loadProblems.Add(cp);
            var history = _alertLog.ReadAll(out int skipped);
            if (skipped > 0) _loadProblems.Add($"{skipped} line(s) of alerts.jsonl could not be read and are not shown.");
            _cooldowns.Seed(history);
            _recentAlerts.AddRange(history);
            _lastEvaluatedMinute = minute - 1;
        }
    }

    /// <summary>
    /// One sample: measure, add, and on a new minute check the rules; save when due. Measuring (process lists, disk
    /// queries, the sensor pipe) happens outside the data lock, so the window never waits on it.
    /// </summary>
    public void Tick()
    {
        if (!Monitor.TryEnter(_tickGate)) return; // the previous sample is still running
        var raised = new List<WriteAlert>();
        try
        {
            if (_disposed) return; // a timer callback already queued when Dispose stopped the timer
            AppSettings settings;
            lock (_sync) settings = _settings;
            var now = _o.UtcNow();
            long minute = MinuteClock.ToMinute(now);
            Measurement? m = null;
            string? error = null;
            try { m = Measure(now, minute); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                error = "Measuring failed: " + e.Message;
            }
            catch (Exception e)
            {
                // A monitor that stops silently is worse than one that reports a fault: keep sampling, and show the
                // fault in the status bar until a later sample succeeds.
                error = $"Unexpected error while measuring ({e.GetType().Name}): {e.Message}";
            }
            HealthReading? health = now - _lastHealth >= TimeSpan.FromMinutes(settings.HealthReadMinutes) ? ReadHealth(now) : null;

            lock (_sync)
            {
                _lastError = error;
                if (m is not null) Apply(m, now, minute);
                if (health is not null) ApplyHealth(health);
                if (minute > _lastEvaluatedMinute)
                {
                    raised = AlertRules.Evaluate(minute, now, _store.Apps, _store.Drives, _settings, CurrentMode, this, _cooldowns);
                    _lastEvaluatedMinute = minute;
                    if (raised.Count > 0) Deliver(raised);
                }
                if (now - _lastSave >= TimeSpan.FromMinutes(_settings.SaveEveryMinutes)) SaveLocked(now, final: false);
            }
        }
        finally { Monitor.Exit(_tickGate); }
        foreach (var a in raised) AlertRaised?.Invoke(a);
    }

    private sealed record Measurement(Dictionary<int, long> DriveDeltas, SourceBatch Batch);

    private MeasurementMode CurrentMode => _active?.Mode ?? MeasurementMode.None;

    /// <summary>Reads the disks and the active source. Runs on the tick thread only, without the data lock.</summary>
    private Measurement Measure(DateTime now, long minute)
    {
        if (now - _lastInventory >= InventoryRefresh || _disks.Count == 0)
        {
            _lastInventory = now;
            _disks = _o.Drives.Inventory();
        }
        var deltas = new Dictionary<int, long>();
        foreach (var (disk, total) in _o.Drives.BytesWritten(_disks.Select(d => d.Number)))
        {
            // The first reading, and any reading lower than the last (counter reset), only sets the starting point.
            if (_lastDiskCounters.TryGetValue(disk, out long last) && total >= last) deltas[disk] = total - last;
            _lastDiskCounters[disk] = total;
        }
        return new Measurement(deltas, CollectApps(now));
    }

    private SourceBatch CollectApps(DateTime now)
    {
        var pending = new List<WriteSample>();
        var source = ChooseSource(now, pending);
        if (source is null) return SourceBatch.Empty;
        SourceBatch batch;
        try { batch = source.Collect(now); }
        catch (SensorUnavailableException e)
        {
            // The sensor stopped: go back to the counters from this moment on.
            _sensorProblem = e.Message;
            _active = null;
            _lastSensorTry = now;
            source = ChooseSource(now, pending);
            if (source is null) return SourceBatch.Empty;
            batch = source.Collect(now);
        }
        if (pending.Count == 0) return batch;
        return new SourceBatch(pending.Concat(batch.Writes).ToList(), batch.Folders);
    }

    /// <param name="pending">Receives the counters' last reading when switching from them to the sensor, so nothing
    /// written just before the switch is lost.</param>
    private IWriteSource? ChooseSource(DateTime now, List<WriteSample> pending)
    {
        if (_o.OnlySource is not null) return _active = _o.OnlySource;
        if (_sensor is not null && _active != _sensor && now - _lastSensorTry >= SensorRetry)
        {
            _lastSensorTry = now;
            if (_sensor.IsAvailable(out string? problem))
            {
                try
                {
                    if (_active == _counters && _counters is not null) pending.AddRange(_counters.Collect(now).Writes);
                    // Throw away what the sensor counted before we switched to it; the counters already counted that time.
                    _sensor.Collect(now);
                    _sensorProblem = null;
                    _active = _sensor;
                    return _active;
                }
                catch (SensorUnavailableException e) { problem = e.Message; }
            }
            _sensorProblem = problem;
        }
        if (_active == _sensor && _sensor is not null) return _sensor;
        if (_counters is null) return null;
        if (_active != _counters) { _counters.Rebaseline(); _active = _counters; }
        return _active;
    }

    private void Apply(Measurement m, DateTime now, long minute)
    {
        foreach (var (disk, bytes) in m.DriveDeltas) _store.AddDrive(minute, disk, bytes);
        foreach (var w in m.Batch.Writes)
        {
            string app = _grouper.AppFor(w.Exe);
            _store.AddApp(w.Minute, app, w.Disk, w.Bytes, w.WriteOps);
            _catalog.Seen(app, w.Exe, now);
        }
        foreach (var f in m.Batch.Folders) _store.AddFolder(minute, _grouper.AppFor(f.Exe), f.Folder, f.Bytes);
        if (m.Batch.Extensions is { } exts)
            foreach (var x in exts) _store.AddExtension(minute, _grouper.AppFor(x.Exe), x.Key, x.Bytes);
        if (m.Batch.Volumes is { } vols)
            foreach (var v in vols) _store.AddVolume(minute, _grouper.AppFor(v.Exe), v.Key, v.Bytes);
        if (m.Batch.Parents is { } parents)
            foreach (var p in parents) _store.AddParent(minute, _grouper.AppFor(p.Exe), _grouper.AppFor(p.Key), p.Bytes);
    }

    private void Deliver(List<WriteAlert> alerts)
    {
        _recentAlerts.AddRange(alerts);
        // A failed save must not cost the notification: the alerts are still raised, and the problem is shown.
        try { _alertLog.Append(alerts); _alertLogProblem = null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _alertLogProblem = "An alert could not be saved to alerts.jsonl: " + e.Message;
        }
        if (!_settings.WriteAlertNotes) { _notesProblem = null; return; }
        foreach (var a in alerts)
        {
            try { AlertNotes.Write(_settings.AlertNotesFolder, a, _o.Zone); _notesProblem = null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _notesProblem = "An alert note could not be written: " + e.Message;
            }
        }
    }

    private sealed record HealthReading(List<DriveHealth> Readings, List<string> Errors, bool ViaSensor);

    /// <summary>Reads the SSDs' health logs (disk queries and maybe the sensor pipe), without the data lock.</summary>
    private HealthReading ReadHealth(DateTime now)
    {
        _lastHealth = now;
        var readings = new List<DriveHealth>();
        var errors = new List<string>();
        foreach (var d in _disks.Where(d => d.BusType == "NVMe"))
        {
            var h = _o.Drives.Health(d.Number, now, out string? err);
            if (h is not null) readings.Add(h); else errors.Add($"Disk {d.Number}: {err}");
        }
        bool viaSensor = _active == _sensor && _sensor is not null;
        // Reading the health log can need administrator rights; the sensor has them.
        if (readings.Count == 0 && errors.Count > 0 && viaSensor)
        {
            try
            {
                var (health, sensorErrors) = _sensor!.ReadHealth();
                readings = health;
                errors = sensorErrors;
            }
            catch (SensorUnavailableException e) { errors.Add("Sensor: " + e.Message); }
        }
        return new HealthReading(readings, errors, viaSensor);
    }

    private void ApplyHealth(HealthReading r)
    {
        _healthProblem = r.Errors.Count == 0 ? null
            : "SSD lifetime counters could not be read (" + string.Join("; ", r.Errors) + ")." +
              (r.ViaSensor ? "" : $" They need the {Product.Name} sensor, which has administrator rights.");
        var entries = r.Readings.Select(h => new HealthLog.Entry(h, DiskOf(h.Disk)?.Serial ?? "", DiskOf(h.Disk)?.Model ?? "")).ToList();
        foreach (var e in entries) _health[e.Health.Disk] = (e.Health, DiskOf(e.Health.Disk));
        try { _healthLog.AppendChanged(entries); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _healthProblem = "health.tsv could not be written: " + e.Message;
        }
    }

    private DiskInfo? DiskOf(int n) => _disks.FirstOrDefault(d => d.Number == n);

    /// <summary>Saves now, including the minute still filling (called when the app quits).</summary>
    public void Save()
    {
        lock (_sync) SaveLocked(_o.UtcNow(), final: true);
    }

    private void SaveLocked(DateTime now, bool final)
    {
        _lastSave = now;
        try
        {
            long minute = MinuteClock.ToMinute(now);
            _rowsSaved = _store.Save(final ? minute + 1 : minute, _settings.KeepMinuteDetailDays, _settings.KeepHourlyDays, _settings.KeepDailyDays);
            _catalog.SaveIfChanged();
            if (now - _lastDailyPrune >= TimeSpan.FromDays(1))
            {
                _lastDailyPrune = now;
                _alertLog.PruneBefore(now.AddDays(-_settings.KeepAlertDays));
                _healthLog.PruneBefore(now.AddDays(-_settings.KeepDailyDays));
                _recentAlerts.RemoveAll(a => a.TimeUtc < now.AddDays(-_settings.KeepAlertDays));
            }
            _lastSaveUtc = now;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _lastError = "Saving history failed: " + e.Message;
        }
    }

    // ---- Settings ------------------------------------------------------------------------------------------

    public AppSettings Settings { get { lock (_sync) return _settings.Clone(); } }

    /// <summary>Checks, saves and applies new settings. Returns the corrections made (empty when none).</summary>
    public List<string> ApplySettings(AppSettings settings)
    {
        lock (_sync)
        {
            var copy = settings.Clone();
            var problems = _settingsStore.Save(copy);
            int oldSample = _settings.SampleSeconds;
            _settings = copy;
            _grouper = new AppGrouper(copy.AppGroups);
            _loadProblems.RemoveAll(p => p.Contains("settings.json", StringComparison.Ordinal));
            if (_timer is not null && oldSample != copy.SampleSeconds) _timer.Change(TimeSpan.Zero, TimeSpan.FromSeconds(copy.SampleSeconds));
            return problems;
        }
    }

    // ---- Queries for the window and the report --------------------------------------------------------------

    public EngineStatus Status
    {
        get
        {
            lock (_sync)
            {
                using var self = Process.GetCurrentProcess();
                long selfWritten = Native.GetProcessIoCounters(self.SafeHandle, out var io) ? (long)io.WriteTransferCount : 0;
                var problems = new List<string>(_loadProblems);
                if (_healthProblem is not null) problems.Add(_healthProblem);
                if (_notesProblem is not null) problems.Add(_notesProblem);
                if (_alertLogProblem is not null) problems.Add(_alertLogProblem);
                if (_store.Files.SkippedLines > 0) problems.Add($"{_store.Files.SkippedLines} line(s) of a history file could not be read.");
                return new EngineStatus
                {
                    Mode = CurrentMode,
                    Source = _active?.Description ?? "Starting",
                    SensorProblem = _active == _sensor ? null : _sensorProblem,
                    LastError = _lastError,
                    StartedUtc = _startedUtc,
                    SelfWrittenBytes = selfWritten,
                    UnreadableProcesses = _active == _counters ? _counters?.Unreadable.Count ?? 0 : 0,
                    EventsLost = _active == _sensor ? _sensor?.EventsLost ?? 0 : 0,
                    Problems = problems,
                    LastSaveUtc = _lastSaveUtc,
                    RowsSaved = _rowsSaved,
                };
            }
        }
    }

    public long NowMinute => MinuteClock.ToMinute(_o.UtcNow());
    public TimeZoneInfo Zone => _o.Zone;

    public Dictionary<string, AlertRules.AppTotal> AppTotals(long from, long to)
    {
        lock (_sync) return MergeLegacyAppTotals(_store.AppTotals(from, to));
    }

    public Dictionary<string, long> AppWriteOpsTotals(long from, long to)
    {
        lock (_sync)
        {
            var raw = _store.AppWriteOpsTotals(from, to);
            var merged = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var (app, ops) in raw)
            {
                string key = CanonicalizeLegacyApp(app, null);
                merged[key] = merged.GetValueOrDefault(key) + ops;
            }
            return merged;
        }
    }

    public Dictionary<string, double> AppSevenDayDailyAverage(long nowMinute)
    {
        lock (_sync)
        {
            var raw = _store.AppSevenDayDailyAverage(nowMinute);
            var merged = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var (app, avg) in raw)
            {
                string key = CanonicalizeLegacyApp(app, null);
                merged[key] = merged.GetValueOrDefault(key) + avg;
            }
            return merged;
        }
    }

    public Dictionary<int, long> DriveTotals(long from, long to) { lock (_sync) return _store.DriveTotals(from, to); }

    public long[] MinuteSeries(UsageStore.SeriesFilter f, long last, int count)
    {
        lock (_sync)
        {
            var main = _store.MinuteSeries(f, last, count);
            if (LegacyStemFor(f) is { } stem)
            {
                var extra = _store.MinuteSeries(UsageStore.SeriesFilter.ForApp(stem), last, count);
                for (int i = 0; i < main.Length; i++) main[i] += extra[i];
            }
            return main;
        }
    }

    public long[] HourSeries(UsageStore.SeriesFilter f, long firstHour, int count)
    {
        lock (_sync)
        {
            var main = _store.HourSeries(f, firstHour, count);
            if (LegacyStemFor(f) is { } stem)
            {
                var extra = _store.HourSeries(UsageStore.SeriesFilter.ForApp(stem), firstHour, count);
                for (int i = 0; i < main.Length; i++) main[i] += extra[i];
            }
            return main;
        }
    }

    public long[] DaySeries(UsageStore.SeriesFilter f, DateOnly first, int count)
    {
        lock (_sync)
        {
            var main = _store.DaySeries(f, first, count);
            if (LegacyStemFor(f) is { } stem)
            {
                var extra = _store.DaySeries(UsageStore.SeriesFilter.ForApp(stem), first, count);
                for (int i = 0; i < main.Length; i++) main[i] += extra[i];
            }
            return main;
        }
    }

    /// <summary>
    /// Earlier versions recorded ETW app names without ".exe" (e.g. "postgres"). When the canonical ".exe" entry
    /// is known (in apps.json or the current totals), merge the legacy name into it so history and Program paths stay unified.
    /// </summary>
    private Dictionary<string, AlertRules.AppTotal> MergeLegacyAppTotals(Dictionary<string, AlertRules.AppTotal> raw)
    {
        var merged = new Dictionary<string, AlertRules.AppTotal>(StringComparer.OrdinalIgnoreCase);
        foreach (var (app, t) in raw)
        {
            string key = CanonicalizeLegacyApp(app, raw);
            if (!merged.TryGetValue(key, out var existing))
            {
                merged[key] = new AlertRules.AppTotal(t.Bytes, new Dictionary<int, long>(t.PerDisk));
            }
            else
            {
                var perDisk = new Dictionary<int, long>(existing.PerDisk);
                foreach (var (d, b) in t.PerDisk) perDisk[d] = perDisk.GetValueOrDefault(d) + b;
                merged[key] = new AlertRules.AppTotal(existing.Bytes + t.Bytes, perDisk);
            }
        }
        return merged;
    }

    private string CanonicalizeLegacyApp(string app, Dictionary<string, AlertRules.AppTotal>? currentTotals)
    {
        if (app.Contains('.') || IsBuiltInPseudoApp(app) || IsConfiguredGroup(app)) return app;
        string withExe = app + ".exe";
        if (_catalog.Get(withExe) is not null || (currentTotals is not null && currentTotals.ContainsKey(withExe)))
            return withExe;
        return app;
    }

    private string? LegacyStemFor(UsageStore.SeriesFilter f)
    {
        if (f.Disk is not null || f.App is null || !f.App.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        string stem = f.App[..^4];
        if (stem.Length == 0 || IsBuiltInPseudoApp(stem) || IsConfiguredGroup(stem)) return null;
        return stem;
    }

    private bool IsConfiguredGroup(string name) =>
        _settings.AppGroups.Any(g => string.Equals(g.Name.Trim(), name, StringComparison.OrdinalIgnoreCase));

    private static bool IsBuiltInPseudoApp(string app) =>
        string.Equals(app, "system", StringComparison.OrdinalIgnoreCase)
        || string.Equals(app, "registry", StringComparison.OrdinalIgnoreCase)
        || string.Equals(app, AppGrouper.UnknownApp, StringComparison.OrdinalIgnoreCase)
        || app.StartsWith("process ", StringComparison.OrdinalIgnoreCase);
    public List<DiskInfo> Disks { get { lock (_sync) return _disks.ToList(); } }
    public List<(DriveHealth Health, DiskInfo? Disk)> Health { get { lock (_sync) return _health.Values.ToList(); } }
    public List<HealthLog.Entry> HealthHistory() { lock (_sync) return _healthLog.ReadAll(); }
    public List<WriteAlert> Alerts { get { lock (_sync) return _recentAlerts.OrderByDescending(a => a.TimeUtc).ToList(); } }
    public AppInfo? AppInfo(string app) { lock (_sync) return _catalog.Get(app); }
    public List<(string Folder, long Bytes)> TopFoldersFor(string app, int max = 10) { lock (_sync) return _store.TopFoldersFor(app, max); }
    public List<(string Folder, long Bytes, string TopApp)> TopFoldersAll(int max = 100) { lock (_sync) return _store.TopFoldersAll(max); }
    public List<(string Extension, long Bytes)> TopExtensionsFor(string app, int max = 8) { lock (_sync) return _store.TopExtensionsFor(app, max); }
    public List<(string Volume, long Bytes)> VolumesFor(string app) { lock (_sync) return _store.VolumesFor(app); }
    public List<(string Parent, long Bytes)> ParentsFor(string app, int max = 5) { lock (_sync) return _store.ParentsFor(app, max); }

    // ---- IAlertContext (called with the lock held) -----------------------------------------------------------

    IReadOnlyList<string> IAlertContext.PathsFor(string app) => _catalog.PathsFor(app);
    string? IAlertContext.TopFolderFor(string app) => _store.TopFolderFor(app);
    public string DiskLabel(int disk) => disk < 0 ? "drive not known (approximate measurement)" : DiskOf(disk)?.Label ?? $"Disk {disk}";
    public string? TopFolderFor(string app) { lock (_sync) return _store.TopFolderFor(app); }

    public void Dispose()
    {
        lock (_tickGate)
        {
            if (_disposed) return;
            _disposed = true;
            lock (_sync)
            {
                _timer?.Dispose();
                _timer = null;
            }
            try { Save(); }
            finally
            {
                _counters?.Dispose();
                _sensor?.Dispose();
            }
        }
    }
}

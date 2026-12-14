using WriteWatch.Core;
using Xunit;

namespace WriteWatch.Tests;

public class EngineTests
{
    private static (WatchEngine Engine, FakeSource Source, FakeDrives Drives, FakeClock Clock) New(TempDir dir, Action<AppSettings>? configure = null)
    {
        if (configure is not null)
        {
            var s = new AppSettings();
            configure(s);
            new SettingsStore(dir.Path).Save(s);
        }
        var clock = new FakeClock();
        var source = new FakeSource();
        var drives = new FakeDrives();
        var engine = new WatchEngine(new EngineOptions { DataDir = dir.Path, UtcNow = () => clock.Now, Zone = TimeZoneInfo.Utc, Drives = drives, OnlySource = source });
        engine.StartWithoutTimer();
        return (engine, source, drives, clock);
    }

    private static SourceBatch Write(FakeClock c, string exe, long bytes, int disk = 0) =>
        new(new[] { new WriteSample(MinuteClock.ToMinute(c.Now), exe, disk, bytes) }, Array.Empty<FolderSample>());

    [Fact]
    public void AppOverItsHourlyLimit_RaisesOneAlert_SavesIt_AndSaysWhy()
    {
        using var dir = new TempDir();
        var (engine, source, _, clock) = New(dir, s => { s.AppHourLimitGB = 1; s.AppDayLimitGB = 0; s.SustainedRateMBps = 0; });
        var raised = new List<WriteAlert>();
        engine.AlertRaised += raised.Add;

        source.Batches.Enqueue(Write(clock, @"C:\Apps\Agent\agent.exe", 600 * Units.MB));
        engine.Tick();
        clock.Advance(TimeSpan.FromMinutes(1));
        source.Batches.Enqueue(Write(clock, @"C:\Apps\Agent\agent.exe", 600 * Units.MB));
        engine.Tick();
        clock.Advance(TimeSpan.FromMinutes(1));
        engine.Tick(); // a new minute: the rules are checked again, but the cooldown holds

        var a = Assert.Single(raised);
        Assert.Equal("agent.exe", a.Subject);
        Assert.Contains(@"C:\Apps\Agent\agent.exe", a.Why);
        Assert.Contains("1.2 GB in the last 60 minutes", a.Why);
        Assert.Contains("limit of 1.0 GB", a.Why);
        Assert.Contains("Disk 0 (C:)", a.Why);
        Assert.Single(new AlertLog(dir.Path).ReadAll(out _));
        engine.Dispose();

        // After a restart the saved alert keeps the cooldown.
        var (again, source2, _, clock2) = New(dir);
        clock2.Now = clock.Now.AddMinutes(5);
        var raised2 = new List<WriteAlert>();
        again.AlertRaised += raised2.Add;
        source2.Batches.Enqueue(Write(clock2, @"C:\Apps\Agent\agent.exe", 600 * Units.MB));
        again.Tick();
        clock2.Advance(TimeSpan.FromMinutes(1));
        again.Tick();
        Assert.Empty(raised2);
        Assert.Single(again.Alerts);
        again.Dispose();
    }

    [Fact]
    public void DriveTotals_ComeFromTheDrivesOwnCounter()
    {
        using var dir = new TempDir();
        var (engine, _, drives, clock) = New(dir, s => s.DriveDayLimitGB = 2);
        var raised = new List<WriteAlert>();
        engine.AlertRaised += raised.Add;
        drives.Counters[0] = 5_000 * Units.GB; // the first reading only sets the starting point
        engine.Tick();
        clock.Advance(TimeSpan.FromMinutes(1));
        drives.Counters[0] += 3 * Units.GB;
        engine.Tick();
        long now = engine.NowMinute;
        Assert.Equal(3 * Units.GB, engine.DriveTotals(now - 10, now + 1)[0]);
        Assert.Equal(AlertKind.DriveDay, Assert.Single(raised).Kind);

        drives.Counters[0] = 10; // the counter started over (restart): not a negative amount
        clock.Advance(TimeSpan.FromMinutes(1));
        engine.Tick();
        Assert.Equal(3 * Units.GB, engine.DriveTotals(now - 10, engine.NowMinute + 1)[0]);
        engine.Dispose();
    }

    [Fact]
    public void AppGroups_ApplyToNewWrites()
    {
        using var dir = new TempDir();
        var (engine, source, _, clock) = New(dir, s => s.AppGroups.Add(new AppGroup { Name = "Agent", Folder = @"C:\Apps\Agent" }));
        source.Batches.Enqueue(new SourceBatch(new[]
        {
            new WriteSample(MinuteClock.ToMinute(clock.Now), @"C:\Apps\Agent\agent.exe", 0, 100),
            new WriteSample(MinuteClock.ToMinute(clock.Now), @"C:\Apps\Agent\bin\language_server.exe", 0, 50),
        }, new[] { new FolderSample(@"C:\Apps\Agent\bin\language_server.exe", @"C:\Data\Agent", 50) }));
        engine.Tick();
        long now = engine.NowMinute;
        var totals = engine.AppTotals(now - 1, now + 1);
        Assert.Equal(150, Assert.Single(totals).Value.Bytes);
        Assert.Equal("Agent", totals.Keys.Single());
        Assert.Equal(@"C:\Data\Agent", engine.TopFolderFor("Agent"));
        engine.Dispose();
    }

    [Fact]
    public void AlertNotes_AreWrittenWhenTurnedOn()
    {
        using var dir = new TempDir();
        using var inbox = new TempDir();
        var (engine, source, _, clock) = New(dir, s =>
        {
            s.AppHourLimitGB = 1; s.AppDayLimitGB = 0; s.SustainedRateMBps = 0;
            s.WriteAlertNotes = true; s.AlertNotesFolder = inbox.Path;
        });
        source.Batches.Enqueue(Write(clock, @"C:\Apps\tool.exe", 2 * Units.GB));
        engine.Tick();
        var note = Assert.Single(Directory.GetFiles(inbox.Path, "*.md"));
        string text = File.ReadAllText(note);
        Assert.StartsWith("# Write Watch alert: tool.exe wrote 2.0 GB in an hour", text);
        Assert.Contains("over its per-hour limit of 1.0 GB", text);
        engine.Dispose();
    }

    [Fact]
    public void MissingNotesFolder_IsReported_NotHidden()
    {
        using var dir = new TempDir();
        var (engine, source, _, clock) = New(dir, s =>
        {
            s.AppHourLimitGB = 1; s.AppDayLimitGB = 0; s.SustainedRateMBps = 0;
            s.WriteAlertNotes = true; s.AlertNotesFolder = Path.Combine(dir.Path, "does-not-exist");
        });
        source.Batches.Enqueue(Write(clock, @"C:\Apps\tool.exe", 2 * Units.GB));
        engine.Tick();
        Assert.Contains(engine.Status.Problems, p => p.StartsWith("An alert note could not be written", StringComparison.Ordinal));
        engine.Dispose();
    }

    [Fact]
    public void History_IsSavedInBatches_AndTheEngineReportsItsOwnWrites()
    {
        using var dir = new TempDir();
        var (engine, source, _, clock) = New(dir, s => s.SaveEveryMinutes = 10);
        for (int i = 0; i < 9; i++)
        {
            source.Batches.Enqueue(Write(clock, @"C:\Apps\tool.exe", 1000));
            engine.Tick();
            clock.Advance(TimeSpan.FromMinutes(1));
        }
        Assert.False(Directory.Exists(Path.Combine(dir.Path, "minutes"))); // nothing saved before the interval
        clock.Advance(TimeSpan.FromMinutes(1));
        engine.Tick();
        Assert.Equal(9, Directory.GetFiles(Path.Combine(dir.Path, "minutes")).Sum(f => File.ReadAllLines(f).Length));
        Assert.True(engine.Status.SelfWrittenBytes > 0);
        engine.Dispose();
    }

    [Fact]
    public void NewSettings_AreSavedAndUsed()
    {
        using var dir = new TempDir();
        var (engine, _, _, _) = New(dir);
        var s = engine.Settings;
        s.AppHourLimitGB = 3;
        s.SampleSeconds = 999; // out of range: corrected and reported
        var corrections = engine.ApplySettings(s);
        Assert.Single(corrections);
        Assert.Equal(3, engine.Settings.AppHourLimitGB);
        Assert.Equal(5, engine.Settings.SampleSeconds);
        Assert.Equal(3, new SettingsStore(dir.Path).Load().AppHourLimitGB);
        engine.Dispose();
    }

    private sealed class BrokenSource : IWriteSource
    {
        public bool Fail { get; set; } = true;
        public MeasurementMode Mode => MeasurementMode.Approximate;
        public string Description => "broken";
        public SourceBatch Collect(DateTime utcNow) => Fail ? throw new NullReferenceException("boom") : SourceBatch.Empty;
        public void Dispose() { }
    }

    [Fact]
    public void AFaultWhileMeasuring_IsShown_AndSamplingCarriesOn()
    {
        using var dir = new TempDir();
        var clock = new FakeClock();
        var source = new BrokenSource();
        using var engine = new WatchEngine(new EngineOptions { DataDir = dir.Path, UtcNow = () => clock.Now, Zone = TimeZoneInfo.Utc, Drives = new FakeDrives(), OnlySource = source });
        engine.StartWithoutTimer();
        engine.Tick();
        Assert.Equal("Unexpected error while measuring (NullReferenceException): boom", engine.Status.LastError);
        source.Fail = false;
        engine.Tick();
        Assert.Null(engine.Status.LastError);
    }

    [Fact]
    public void LegacyExtensionlessHistory_UnifiesWithCanonicalExeApp()
    {
        using var dir = new TempDir();
        var clock = new FakeClock();
        long m0 = MinuteClock.ToMinute(clock.Now);

        // Seed legacy v1.0.0 history recorded without ".exe" (e.g. "postgres").
        var seedStore = new UsageStore(dir.Path, TimeZoneInfo.Utc, 2);
        seedStore.Load(m0 - 10);
        seedStore.AddApp(m0 - 5, "postgres", 0, 5_000_000);
        seedStore.Save(m0, 2, 90, 730);

        var source = new FakeSource();
        using var engine = new WatchEngine(new EngineOptions
        {
            DataDir = dir.Path,
            UtcNow = () => clock.Now,
            Zone = TimeZoneInfo.Utc,
            Drives = new FakeDrives(),
            OnlySource = source,
        });
        engine.StartWithoutTimer();
        source.Batches.Enqueue(new SourceBatch(
            new[] { new WriteSample(m0, @"C:\Program Files\DB\postgres.exe", 0, 1_000_000, 10) },
            Array.Empty<FolderSample>()));
        engine.Tick();

        var totals = engine.AppTotals(m0 - 10, m0 + 1);
        Assert.False(totals.ContainsKey("postgres"));
        Assert.Equal(6_000_000, totals["postgres.exe"].Bytes);
        Assert.Equal(@"C:\Program Files\DB\postgres.exe", engine.AppInfo("postgres.exe")?.Paths.FirstOrDefault());
        Assert.Equal(@"C:\Program Files\DB\postgres.exe", engine.AppInfo("postgres")?.Paths.FirstOrDefault());

        var series = engine.MinuteSeries(UsageStore.SeriesFilter.ForApp("postgres.exe"), m0, 10);
        Assert.Equal(6_000_000, series.Sum());
    }
}

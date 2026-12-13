using WriteWatch.Core;
using WriteWatch.Core.Sensor;
using Xunit;

namespace WriteWatch.Tests;

public class ReviewRegressionTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ExpiredOwnerIsNotChargedWhenThereWasNoInterveningFileEvent()
    {
        var a = new WriteAttributor(_ => "Ada.exe", TimeSpan.FromMinutes(1), 2);
        a.OnFileWrite(100, 10, Now);
        a.OnDiskWrite(4, 0, 10, 512, null, Now.AddMinutes(2));
        Assert.Equal(WriteAttributor.SystemName, Assert.Single(a.Drain().Writes).Exe);
    }

    [Fact]
    public void UpdatingOwnerRefreshesItsPositionInTheBoundedCache()
    {
        var a = new WriteAttributor(id => $"{id}.exe", TimeSpan.FromMinutes(1), 2);
        a.OnFileWrite(100, 1, Now);
        a.OnFileWrite(101, 2, Now.AddSeconds(1));
        a.OnFileWrite(102, 1, Now.AddSeconds(2));
        a.OnFileWrite(103, 3, Now.AddSeconds(3));
        a.OnDiskWrite(4, 0, 1, 512, null, Now.AddSeconds(4));
        Assert.Equal("102.exe", Assert.Single(a.Drain().Writes).Exe);
        Assert.Equal(2, a.OwnerCount);
    }

    [Fact]
    public void ARepeatedSaveWithinTheSameMinuteDoesNotRewriteTheBookmarks()
    {
        using var dir = new TempDir();
        var store = new UsageStore(dir.Path, TimeZoneInfo.Utc, 2);
        long m = MinuteClock.ToMinute(Now);
        store.Load(m);
        store.Save(m + 1, 2, 90, 730);
        var state = Path.Combine(dir.Path, "state.json");
        File.SetLastWriteTimeUtc(state, Now);
        store.Save(m + 1, 2, 90, 730);
        Assert.Equal(Now, File.GetLastWriteTimeUtc(state));
    }

    [Fact]
    public void RestartAfterLongGapStillRollsUpLastPartialHourAndDay()
    {
        using var dir = new TempDir();
        long m = MinuteClock.ToMinute(Now);
        var first = new UsageStore(dir.Path, TimeZoneInfo.Utc, 2);
        first.Load(m);
        first.AddDrive(m, 0, 42);
        first.Save(m + 1, 2, 90, 730);
        var next = new UsageStore(dir.Path, TimeZoneInfo.Utc, 2);
        next.Load(m + 5 * 1440);
        next.Save(m + 5 * 1440, 2, 90, 730);
        Assert.Equal(42, next.DriveTotals(m, m + 60).GetValueOrDefault(0));
        Assert.Equal(42, next.DaySeries(UsageStore.SeriesFilter.ForDrive(0), DateOnly.FromDateTime(Now), 1)[0]);
    }

    [Fact]
    public void InvalidListItemsAndExcessiveOverridesDoNotBreakSettings()
    {
        var s = new AppSettings { AppOverrides = [null!, new AppOverride { App = "Ada", HourLimitGB = 1e30, DayLimitGB = 0 }], AppGroups = [null!] };
        Assert.NotEmpty(SettingsRules.Normalize(s));
        Assert.Empty(s.AppGroups);
        var rule = Assert.Single(s.AppOverrides);
        Assert.Null(rule.HourLimitGB);
        Assert.Equal(0d, rule.DayLimitGB);
    }

    [Fact]
    public void HourlyChartBucketsKeepAppAndDriveTotalsSeparate()
    {
        using var dir = new TempDir();
        long m = MinuteClock.ToMinute(Now);
        var store = new UsageStore(dir.Path, TimeZoneInfo.Utc, 2);
        store.Load(m);
        store.AddApp(m + 59, "Ada", 1, 3);
        store.AddApp(m + 60, "ADA", 2, 7);
        store.AddApp(m + 60, "Bram", 1, 5);
        store.AddDrive(m + 60, 1, 12);
        Assert.Equal(new long[] { 3, 7 }, store.HourSeries(UsageStore.SeriesFilter.ForApp("Ada"), m, 2));
        Assert.Equal(new long[] { 0, 12 }, store.HourSeries(UsageStore.SeriesFilter.ForDrive(1), m, 2));
    }

    [Fact]
    public void AlertDescribesTheSamplesEvenWhenTheSourceHasChanged()
    {
        var apps = new MinuteBuckets<AppDisk>();
        long m = MinuteClock.ToMinute(Now);
        apps.Add(m - 1, new AppDisk("Ada", -1), 6 * Units.GB);
        apps.Add(m, new AppDisk("Ada", 0), 6 * Units.GB);
        var alert = Assert.Single(AlertRules.Evaluate(m, Now, apps, new MinuteBuckets<int>(),
            new AppSettings(), MeasurementMode.Exact, new FakeContext(), new CooldownTracker()));
        Assert.Equal(MeasurementMode.Approximate, alert.Mode);
        Assert.Contains("combines", alert.Why);
    }

    [Fact]
    public void NarrowRangesKeepBothBoundariesCorrectWithSparseHistory()
    {
        var buckets = new MinuteBuckets<int>();
        for (int m = 0; m < 1000; m += 2) buckets.Add(m, 0, 1);
        Assert.Equal(new long[] { 980, 982, 984 }, buckets.Range(980, 986).Select(p => p.Key));
        Assert.Empty(buckets.Range(982, 982));
    }

    [Fact]
    public void QueuedTickAfterShutdownDoesNotCollectAgain()
    {
        using var dir = new TempDir();
        var source = new FakeSource();
        var engine = new WatchEngine(new EngineOptions { DataDir = dir.Path, Drives = new FakeDrives(), OnlySource = source, UtcNow = () => Now });
        engine.StartWithoutTimer();
        engine.Dispose();
        source.Batches.Enqueue(SourceBatch.Empty);
        engine.Tick();
        Assert.Single(source.Batches);
    }

    [Fact]
    public void OutOfRangeBookmarksAreReportedAndIgnored()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "state.json"), """{"LastMinuteSaved":9223372036854775807,"LastDayRolled":"2026-12-01"}""");
        var store = new UsageStore(dir.Path, TimeZoneInfo.Utc, 2);
        store.Load(MinuteClock.ToMinute(Now));
        Assert.NotNull(store.LoadProblem);
    }

    [Fact]
    public void HealthLogWriteFailureDoesNotStopTheMonitor()
    {
        using var dir = new TempDir();
        Directory.CreateDirectory(new HealthLog(dir.Path).FilePath);
        var drives = new FakeDrives { NextHealth = new DriveHealth(0, Now, 1, 2, 3, 4, 5) };
        using var engine = new WatchEngine(new EngineOptions { DataDir = dir.Path, Drives = drives, OnlySource = new FakeSource(), UtcNow = () => Now });
        engine.StartWithoutTimer();
        engine.Tick();
        Assert.Contains(engine.Status.Problems, msg => msg.Contains("health.tsv"));
        Assert.Single(engine.Health);
    }
}

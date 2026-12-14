using System.Globalization;
using WriteWatch.Core;
using Xunit;

namespace WriteWatch.Tests;

public class HistoryRowTests
{
    [Theory]
    [InlineData("A\t29000000\t0\t1234\tchrome.exe", false, 0, 1234, "chrome.exe")]
    [InlineData("A\t2026-12-10\t-1\t5\tMy Group", false, -1, 5, "My Group")]
    [InlineData("D\t29000000\t2\t99", true, 2, 99, "")]
    public void ValidLines_Parse(string line, bool drive, int disk, long bytes, string app)
    {
        Assert.True(HistoryRow.TryParse(line, out var r));
        Assert.Equal(drive, r.IsDrive);
        Assert.Equal(disk, r.Disk);
        Assert.Equal(bytes, r.Bytes);
        Assert.Equal(app, r.App);
        Assert.Equal(line, r.ToLine());
    }

    [Theory]
    [InlineData("")]
    [InlineData("A\t1\t0\t10")]            // app missing
    [InlineData("A\t1\t0\t10\t")]          // empty app
    [InlineData("A\t1\tx\t10\tapp")]       // disk not a number
    [InlineData("A\t1\t0\t-5\tapp")]       // negative bytes
    [InlineData("A\t1\t0\t0\tapp")]        // zero bytes are never written
    [InlineData("D\t1\t0\t10\textra")]     // drive rows have four fields
    [InlineData("X\t1\t0\t10\tapp")]       // unknown kind
    [InlineData("A\t\t0\t10\tapp")]        // no time
    public void BadLines_AreRejected(string line) => Assert.False(HistoryRow.TryParse(line, out _));

    [Fact]
    public void TabsAndLineBreaksInNames_CannotBreakTheFile()
    {
        var row = new HistoryRow(false, "1", 0, 10, "bad\tname\r\nhere");
        Assert.True(HistoryRow.TryParse(row.ToLine(), out var back));
        Assert.Equal("bad name  here", back.App);
    }
}

public class UsageStoreTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;

    [Fact]
    public void Save_WritesCompleteMinutesOnce_AndRollsUpHours()
    {
        using var dir = new TempDir();
        long start = MinuteClock.ToMinute(new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc));
        var store = new UsageStore(dir.Path, Utc, 2);
        store.Load(start);
        store.AddApp(start, "a.exe", 0, 100);
        store.AddApp(start + 30, "a.exe", 0, 50);
        store.AddApp(start + 30, "b.exe", -1, 7);
        store.AddDrive(start + 30, 0, 1000);
        store.AddApp(start + 61, "a.exe", 0, 1); // in the minute that is still filling at save time

        store.Save(start + 61, 2, 90, 730);
        var minutes = store.Files.ReadMinutes(start, start + 120);
        Assert.Equal(4, minutes.Count); // a@0, a@30, b@30, drive@30; not the current minute
        var hours = store.Files.ReadHours(start, start + 60);
        Assert.Contains(hours, r => !r.IsDrive && r.App == "a.exe" && r.Bytes == 150);
        Assert.Contains(hours, r => !r.IsDrive && r.App == "b.exe" && r.Disk == -1 && r.Bytes == 7);
        Assert.Contains(hours, r => r.IsDrive && r.Bytes == 1000);

        store.Save(start + 62, 2, 90, 730); // nothing new is complete except minute 61
        Assert.Equal(5, store.Files.ReadMinutes(start, start + 120).Count);
        Assert.Equal(3, store.Files.ReadHours(start, start + 120).Count); // the second hour isn't complete yet
    }

    [Fact]
    public void LateAmounts_CountTowardTheFirstUnsavedMinute()
    {
        using var dir = new TempDir();
        long start = MinuteClock.ToMinute(new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc));
        var store = new UsageStore(dir.Path, Utc, 2);
        store.Load(start);
        store.Save(start + 10, 2, 90, 730);
        store.AddApp(start + 2, "late.exe", 0, 42); // that minute is already saved
        store.Save(start + 12, 2, 90, 730);
        var r = Assert.Single(store.Files.ReadMinutes(start, start + 20));
        Assert.Equal((start + 10).ToString(CultureInfo.InvariantCulture), r.Time);
        Assert.Equal(42, store.AppTotals(start, start + 20)["late.exe"].Bytes);
    }

    [Fact]
    public void Reload_RestoresTheMinutes_SoRollingWindowsSurviveARestart()
    {
        using var dir = new TempDir();
        long start = MinuteClock.ToMinute(new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc));
        var store = new UsageStore(dir.Path, Utc, 2);
        store.Load(start);
        store.AddApp(start + 5, "a.exe", 0, 500);
        store.Save(start + 10, 2, 90, 730);

        var again = new UsageStore(dir.Path, Utc, 2);
        again.Load(start + 20);
        Assert.Equal(500, again.AppTotals(start, start + 21)["a.exe"].Bytes);
        again.AddApp(start + 20, "a.exe", 0, 1);
        again.Save(start + 21, 2, 90, 730); // must not save minute 5 a second time
        Assert.Equal(2, again.Files.ReadMinutes(start, start + 30).Count);
    }

    [Fact]
    public void Days_RollUpByLocalDate()
    {
        using var dir = new TempDir();
        var eastern = TimeZoneInfo.CreateCustomTimeZone("Test-5", TimeSpan.FromHours(-5), "Test-5", "Test-5");
        // 2026-12-10 23:30 local = 2026-12-11 04:30 UTC.
        long start = MinuteClock.ToMinute(new DateTime(2026, 12, 10, 20, 0, 0, DateTimeKind.Utc)); // 15:00 local on the 10th
        var store = new UsageStore(dir.Path, eastern, 2);
        store.Load(start);
        store.AddApp(MinuteClock.ToMinute(new DateTime(2026, 12, 11, 4, 30, 0, DateTimeKind.Utc)), "a.exe", 0, 300); // 23:30 local, the 10th
        store.AddApp(MinuteClock.ToMinute(new DateTime(2026, 12, 11, 5, 30, 0, DateTimeKind.Utc)), "a.exe", 0, 7);   // 00:30 local, the 11th
        store.Save(MinuteClock.ToMinute(new DateTime(2026, 12, 11, 6, 0, 0, DateTimeKind.Utc)), 2, 90, 730);
        var days = store.Files.ReadDays(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31));
        var only = Assert.Single(days); // the 11th isn't over yet
        Assert.Equal("2026-12-10", only.Time);
        Assert.Equal(300, only.Bytes);
    }

    [Fact]
    public void Totals_CombineHourlyFilesWithMemory()
    {
        using var dir = new TempDir();
        long t0 = MinuteClock.ToMinute(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
        var store = new UsageStore(dir.Path, Utc, 2);
        store.Load(t0);
        store.AddApp(t0 + 10, "a.exe", 0, 1000);
        store.Save(t0 + 120, 2, 90, 730); // hour t0 rolled into hours

        // Five days later the minute detail is gone from memory, but the hour file remains.
        long later = t0 + 5 * 1440;
        var store2 = new UsageStore(dir.Path, Utc, 2);
        store2.Load(later);
        store2.AddApp(later, "a.exe", 0, 1);
        Assert.Equal(1001, store2.AppTotals(later - 7 * 1440, later + 1)["a.exe"].Bytes);
        var hours = store2.HourSeries(UsageStore.SeriesFilter.ForApp("a.exe"), t0, 2);
        Assert.Equal(new long[] { 1000, 0 }, hours);
    }

    [Fact]
    public void Prune_DeletesOnlyFilesPastTheirKeepLimit()
    {
        using var dir = new TempDir();
        var files = new HistoryFiles(dir.Path);
        Directory.CreateDirectory(files.MinutesDir);
        Directory.CreateDirectory(files.HoursDir);
        Directory.CreateDirectory(files.DaysDir);
        foreach (var n in new[] { "2026-12-01.tsv", "2026-12-08.tsv", "2026-12-09.tsv" }) File.WriteAllText(Path.Combine(files.MinutesDir, n), "");
        foreach (var n in new[] { "2026-08.tsv", "2026-09.tsv", "2026-12.tsv" }) File.WriteAllText(Path.Combine(files.HoursDir, n), "");
        foreach (var n in new[] { "2023.tsv", "2025.tsv", "2026.tsv" }) File.WriteAllText(Path.Combine(files.DaysDir, n), "");
        File.WriteAllText(Path.Combine(files.MinutesDir, "notes.tsv"), ""); // not a dated file: left alone

        long now = MinuteClock.ToMinute(new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc));
        files.Prune(now, new DateOnly(2026, 12, 10), minuteDays: 2, hourDays: 90, dayDays: 730);

        Assert.Equal(new[] { "2026-12-08.tsv", "2026-12-09.tsv", "notes.tsv" }, Names(files.MinutesDir));
        Assert.Equal(new[] { "2026-09.tsv", "2026-12.tsv" }, Names(files.HoursDir)); // August ended over 90 days ago
        Assert.Equal(new[] { "2025.tsv", "2026.tsv" }, Names(files.DaysDir));
    }

    [Fact]
    public void WriteOps_MetadataAndTopFolders_AggregateAndPruneAfter24Hours()
    {
        using var dir = new TempDir();
        long start = MinuteClock.ToMinute(new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc));
        var store = new UsageStore(dir.Path, Utc, 2);
        store.Load(start);

        store.AddApp(start, "db.exe", 0, 16_384, writeOps: 4);
        store.AddApp(start + 1, "db.exe", 0, 8_192, writeOps: 2);
        store.AddFolder(start, "db.exe", @"C:\data\wal", 16_384);
        store.AddFolder(start, "build.exe", @"G:\out\obj", 32_768);
        store.AddExtension(start, "db.exe", ".wal", 16_384);
        store.AddVolume(start, "db.exe", "C:", 24_576);
        store.AddParent(start, "db.exe", "services.exe", 24_576);

        Assert.Equal(6, store.AppWriteOpsTotals(start, start + 5)["db.exe"]);
        Assert.Equal((@"C:\data\wal", 16_384L), Assert.Single(store.TopFoldersFor("db.exe", 5)));
        var allFolders = store.TopFoldersAll(5);
        Assert.Equal(2, allFolders.Count);
        Assert.Equal(@"G:\out\obj", allFolders[0].Folder);
        Assert.Equal("build.exe", allFolders[0].TopApp);
        Assert.Equal((".wal", 16_384L), Assert.Single(store.TopExtensionsFor("db.exe", 5)));
        Assert.Equal(("C:", 24_576L), Assert.Single(store.VolumesFor("db.exe")));
        Assert.Equal(("services.exe", 24_576L), Assert.Single(store.ParentsFor("db.exe")));

        // After 25 hours, the 24-hour metadata maps are pruned.
        store.Save(start + 25 * 60, 2, 90, 730);
        Assert.Empty(store.TopFoldersFor("db.exe", 5));
        Assert.Empty(store.TopFoldersAll(5));
        Assert.Empty(store.TopExtensionsFor("db.exe", 5));
        Assert.Empty(store.VolumesFor("db.exe"));
        Assert.Empty(store.ParentsFor("db.exe"));
    }

    [Fact]
    public void SevenDayDailyAverage_ComputesPriorCompletedDays()
    {
        using var dir = new TempDir();
        long day1 = MinuteClock.ToMinute(new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc));
        long day2 = MinuteClock.ToMinute(new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc));
        long today = MinuteClock.ToMinute(new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc));
        var store = new UsageStore(dir.Path, Utc, 2);
        store.Load(day1);
        store.AddApp(day1, "db.exe", 0, 1000);
        store.Save(day2, 2, 90, 730);
        store.AddApp(day2, "db.exe", 0, 3000);
        store.Save(today, 2, 90, 730);

        var avgs = store.AppSevenDayDailyAverage(today);
        Assert.Equal(2000, avgs["db.exe"]);
    }

    private static string[] Names(string dir) => Directory.GetFiles(dir).Select(Path.GetFileName).OrderBy(n => n).ToArray()!;
}

public class GroupingTests
{
    [Fact]
    public void SameProgramName_IsOneApp_IgnoringCaseAndFolder()
    {
        var g = new AppGrouper(Array.Empty<AppGroup>());
        Assert.Equal("chrome.exe", g.AppFor(@"C:\Program Files\Google\Chrome\Application\Chrome.exe"));
        Assert.Equal("chrome.exe", g.AppFor(@"D:\Portable\chrome.exe"));
        Assert.Equal("system", g.AppFor("System"));
        Assert.Equal(AppGrouper.UnknownApp, g.AppFor("  "));
    }

    [Fact]
    public void Groups_CountEveryProgramUnderTheirFolder_LongestFolderWins()
    {
        var g = new AppGrouper(new[]
        {
            new AppGroup { Name = "Editor", Folder = @"C:\Users\Ada\AppData\Local\Programs\Editor" },
            new AppGroup { Name = "Editor tools", Folder = @"C:\Users\Ada\AppData\Local\Programs\Editor\resources\bin\" },
        });
        Assert.Equal("Editor", g.AppFor(@"C:\users\ada\appdata\local\programs\editor\Editor.exe"));
        Assert.Equal("Editor tools", g.AppFor(@"C:\Users\Ada\AppData\Local\Programs\Editor\resources\bin\language_server.exe"));
        // A sibling folder whose name starts the same is not inside the group.
        Assert.Equal("other.exe", g.AppFor(@"C:\Users\Ada\AppData\Local\Programs\Editor2\other.exe"));
        // A bare file name can't be placed in a folder.
        Assert.Equal("editor.exe", g.AppFor("Editor.exe"));
    }
}

using WriteWatch.Core;
using Xunit;

namespace WriteWatch.Tests;

public class AlertRuleTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 15, 0, 0, DateTimeKind.Utc);
    private static readonly long NowMinute = MinuteClock.ToMinute(Now);

    private static AppSettings Rules(double hourGB = 10, double dayGB = 50, double rateMBps = 25, int minutes = 5, double driveGB = 100) => new()
    {
        AppHourLimitGB = hourGB, AppDayLimitGB = dayGB, SustainedRateMBps = rateMBps, SustainedMinutes = minutes, DriveDayLimitGB = driveGB,
    };

    private static List<WriteAlert> Run(MinuteBuckets<AppDisk> apps, AppSettings s, CooldownTracker? cd = null, MinuteBuckets<int>? drives = null, FakeContext? ctx = null, DateTime? now = null) =>
        AlertRules.Evaluate(now is null ? NowMinute : MinuteClock.ToMinute(now.Value), now ?? Now, apps, drives ?? new MinuteBuckets<int>(), s,
            MeasurementMode.Exact, ctx ?? new FakeContext(), cd ?? new CooldownTracker());

    [Fact]
    public void HourLimit_FiresOnlyWhenPassed()
    {
        var apps = new MinuteBuckets<AppDisk>();
        apps.Add(NowMinute - 10, new AppDisk("tool.exe", 0), 10 * Units.GB); // exactly the limit
        Assert.Empty(Run(apps, Rules(dayGB: 0, rateMBps: 0)));

        apps.Add(NowMinute, new AppDisk("tool.exe", 0), 1); // one byte over, in the current minute
        var a = Assert.Single(Run(apps, Rules(dayGB: 0, rateMBps: 0)));
        Assert.Equal(AlertKind.AppHour, a.Kind);
        Assert.Equal("tool.exe", a.Subject);
        Assert.Equal(10 * Units.GB + 1, a.Bytes);
        Assert.Equal(60, a.WindowMinutes);
    }

    [Fact]
    public void HourWindow_IsTheLast60Minutes()
    {
        var apps = new MinuteBuckets<AppDisk>();
        apps.Add(NowMinute - 60, new AppDisk("tool.exe", 0), 11 * Units.GB); // 61 minutes ago counting the current one: outside
        Assert.DoesNotContain(Run(apps, Rules(dayGB: 0, rateMBps: 0)), a => a.Kind == AlertKind.AppHour);
        apps.Add(NowMinute - 59, new AppDisk("tool.exe", 0), 11 * Units.GB); // inside
        Assert.Contains(Run(apps, Rules(dayGB: 0, rateMBps: 0)), a => a.Kind == AlertKind.AppHour);
    }

    [Fact]
    public void DayLimit_CountsTheLast24HoursAcrossDisks()
    {
        var apps = new MinuteBuckets<AppDisk>();
        apps.Add(NowMinute - 1439, new AppDisk("tool.exe", 0), 30 * Units.GB);
        apps.Add(NowMinute - 600, new AppDisk("tool.exe", 1), 21 * Units.GB);
        apps.Add(NowMinute - 1440, new AppDisk("tool.exe", 0), 100 * Units.GB); // just outside the window
        var a = Assert.Single(Run(apps, Rules(hourGB: 0, rateMBps: 0)));
        Assert.Equal(AlertKind.AppDay, a.Kind);
        Assert.Equal(51 * Units.GB, a.Bytes);
        Assert.Equal(new[] { "Disk 0 (C:)", "Disk 1 (C:)" }, a.Drives); // busiest disk first
    }

    [Fact]
    public void Sustained_NeedsEveryCompleteMinuteAboveTheRate()
    {
        var s = Rules(hourGB: 0, dayGB: 0, rateMBps: 25, minutes: 5);
        long perMinute = 25 * Units.MB * 60;
        var apps = new MinuteBuckets<AppDisk>();
        for (int i = 1; i <= 5; i++) apps.Add(NowMinute - i, new AppDisk("tool.exe", 0), perMinute);
        var a = Assert.Single(Run(apps, s));
        Assert.Equal(AlertKind.AppSustained, a.Kind);
        Assert.Equal(5 * perMinute, a.Bytes);

        // One minute a byte short of the rate: no alert.
        var gap = new MinuteBuckets<AppDisk>();
        for (int i = 1; i <= 5; i++) gap.Add(NowMinute - i, new AppDisk("tool.exe", 0), i == 3 ? perMinute - 1 : perMinute);
        Assert.Empty(Run(gap, s));

        // The current minute is still filling and isn't one of the N: only 4 complete minutes is not enough.
        var partial = new MinuteBuckets<AppDisk>();
        for (int i = 0; i <= 3; i++) partial.Add(NowMinute - i, new AppDisk("tool.exe", 0), perMinute * 10);
        Assert.Empty(Run(partial, s));
    }

    [Fact]
    public void Sustained_OneMinute_IsWordedInTheSingular()
    {
        var apps = new MinuteBuckets<AppDisk>();
        apps.Add(NowMinute - 1, new AppDisk("tool.exe", 0), 30 * Units.MB * 60);
        var a = Assert.Single(Run(apps, Rules(hourGB: 0, dayGB: 0, rateMBps: 25, minutes: 1)));
        Assert.StartsWith("tool.exe wrote at least 30.0 MB/s in the last complete minute (1.8 GB in all), over the sustained limit of 25.0 MB/s for 1 minute.", a.Why);
        Assert.Equal("tool.exe has written over 25.0 MB/s for 1 minute", a.Title);
    }

    [Fact]
    public void Sustained_AddsUpAnAppsProcessesAndDisks()
    {
        var s = Rules(hourGB: 0, dayGB: 0, rateMBps: 10, minutes: 2);
        var apps = new MinuteBuckets<AppDisk>();
        for (int i = 1; i <= 2; i++)
        {
            apps.Add(NowMinute - i, new AppDisk("tool.exe", 0), 6 * Units.MB * 60);
            apps.Add(NowMinute - i, new AppDisk("tool.exe", 1), 4 * Units.MB * 60);
        }
        Assert.Single(Run(apps, s));
    }

    [Fact]
    public void DriveLimit_FiresPerDisk()
    {
        var drives = new MinuteBuckets<int>();
        drives.Add(NowMinute - 100, 0, 101 * Units.GB);
        drives.Add(NowMinute - 100, 1, 99 * Units.GB);
        var a = Assert.Single(Run(new MinuteBuckets<AppDisk>(), Rules(), drives: drives));
        Assert.Equal(AlertKind.DriveDay, a.Kind);
        Assert.Equal("disk 0", a.Subject);
        Assert.Contains("Disk 0 (C:)", a.Why);
    }

    [Fact]
    public void ZeroTurnsARuleOff()
    {
        var apps = new MinuteBuckets<AppDisk>();
        apps.Add(NowMinute, new AppDisk("tool.exe", 0), 1000 * Units.GB);
        var drives = new MinuteBuckets<int>();
        drives.Add(NowMinute, 0, 1000 * Units.GB);
        Assert.Empty(Run(apps, Rules(0, 0, 0, 5, 0), drives: drives));
    }

    [Fact]
    public void IgnoredApps_NeverAlert_ButDrivesStillDo()
    {
        var s = Rules();
        s.IgnoredApps.Add("Steam.EXE");
        var apps = new MinuteBuckets<AppDisk>();
        apps.Add(NowMinute, new AppDisk("steam.exe", 0), 500 * Units.GB);
        var drives = new MinuteBuckets<int>();
        drives.Add(NowMinute, 0, 500 * Units.GB);
        var a = Assert.Single(Run(apps, s, drives: drives));
        Assert.Equal(AlertKind.DriveDay, a.Kind);
    }

    [Fact]
    public void Overrides_ReplaceOnlyTheGivenLimits()
    {
        var s = Rules(hourGB: 10, dayGB: 50, rateMBps: 0);
        s.AppOverrides.Add(new AppOverride { App = "builder.exe", HourLimitGB = 40 });   // day limit stays 50
        s.AppOverrides.Add(new AppOverride { App = "backup.exe", HourLimitGB = 0, DayLimitGB = 0 }); // both off
        var apps = new MinuteBuckets<AppDisk>();
        apps.Add(NowMinute, new AppDisk("builder.exe", 0), 30 * Units.GB);
        apps.Add(NowMinute, new AppDisk("backup.exe", 0), 300 * Units.GB);
        Assert.Empty(Run(apps, s));

        apps.Add(NowMinute, new AppDisk("builder.exe", 0), 25 * Units.GB); // 55 GB: over 40/hour and 50/day
        var kinds = Run(apps, s).Select(a => (a.Subject, a.Kind)).OrderBy(x => x.Kind).ToList();
        Assert.Equal(new[] { ("builder.exe", AlertKind.AppHour), ("builder.exe", AlertKind.AppDay) }, kinds);
    }

    [Fact]
    public void Cooldown_StopsRepeatsUntilItEnds()
    {
        var s = Rules(dayGB: 0, rateMBps: 0);
        s.AlertCooldownHours = 6;
        var cd = new CooldownTracker();
        var apps = new MinuteBuckets<AppDisk>();
        apps.Add(NowMinute, new AppDisk("tool.exe", 0), 20 * Units.GB);
        Assert.Single(Run(apps, s, cd));

        var later = Now.AddHours(5).AddMinutes(59);
        apps.Add(MinuteClock.ToMinute(later), new AppDisk("tool.exe", 0), 20 * Units.GB);
        Assert.Empty(Run(apps, s, cd, now: later));

        var after = Now.AddHours(6);
        apps.Add(MinuteClock.ToMinute(after), new AppDisk("tool.exe", 0), 20 * Units.GB);
        Assert.Single(Run(apps, s, cd, now: after));
    }

    [Fact]
    public void Cooldown_IsPerAppAndRule_AndSurvivesARestart()
    {
        var s = Rules(rateMBps: 0);
        var apps = new MinuteBuckets<AppDisk>();
        apps.Add(NowMinute, new AppDisk("a.exe", 0), 60 * Units.GB);
        apps.Add(NowMinute, new AppDisk("b.exe", 0), 60 * Units.GB);
        var first = Run(apps, s);
        Assert.Equal(4, first.Count); // hour and day, for each app

        var restarted = new CooldownTracker();
        restarted.Seed(first.Where(a => a.Subject == "a.exe" && a.Kind == AlertKind.AppHour));
        var second = Run(apps, s, restarted, now: Now.AddMinutes(1));
        Assert.Equal(3, second.Count);
        Assert.DoesNotContain(second, a => a.Subject == "a.exe" && a.Kind == AlertKind.AppHour);
    }

    [Fact]
    public void Why_SaysWhatWhereHowMuchAndAgainstWhichLimit()
    {
        var ctx = new FakeContext();
        ctx.Paths["agent.exe"] = new List<string> { @"C:\Apps\Agent\agent.exe" };
        ctx.Folders["agent.exe"] = @"C:\Users\Ada\AppData\Local\Agent\cache";
        var apps = new MinuteBuckets<AppDisk>();
        apps.Add(NowMinute, new AppDisk("agent.exe", 0), 12_400 * Units.MB);
        var a = Assert.Single(Run(apps, Rules(dayGB: 0, rateMBps: 0), ctx: ctx));
        Assert.Equal("agent.exe wrote 12.4 GB in the last 60 minutes, over its per-hour limit of 10.0 GB. " +
                     @"Program: C:\Apps\Agent\agent.exe. Drive: Disk 0 (C:). Busiest folder: C:\Users\Ada\AppData\Local\Agent\cache. " +
                     "Measured from kernel disk events (bytes that reached the disk).", a.Why);
        Assert.Equal(10 * Units.GB, a.Limit);
    }

    [Fact]
    public void LimitsFor_UsesOverrideByNameIgnoringCase()
    {
        var s = Rules();
        s.AppOverrides.Add(new AppOverride { App = "Tool.exe", SustainedRateMBps = 100, SustainedMinutes = 2 });
        var lim = AlertRules.LimitsFor(s, "tool.exe");
        Assert.Equal(100 * Units.MB, lim.SustainedBytesPerSecond);
        Assert.Equal(2, lim.SustainedMinutes);
        Assert.Equal(10 * Units.GB, lim.HourBytes);
    }
}

using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using WriteWatch.Core;
using Xunit;

namespace WriteWatch.Tests;

public class NvmeAndDescriptorTests
{
    private static readonly DateTime T = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void HealthLog_ReadsDataUnitsWrittenAndTheOtherFields()
    {
        var log = new byte[512];
        log[3] = 100;  // available spare
        log[5] = 2;    // percentage used
        BinaryPrimitives.WriteUInt128LittleEndian(log.AsSpan(32), 25_000_000);  // data units read
        BinaryPrimitives.WriteUInt128LittleEndian(log.AsSpan(48), 19_375_000);  // data units written
        BinaryPrimitives.WriteUInt128LittleEndian(log.AsSpan(128), 823);        // power-on hours
        var h = NvmeHealthLog.Parse(0, T, log);
        Assert.Equal(19_375_000L * 512_000, h.DataUnitsWrittenBytes); // 9.92 TB
        Assert.Equal("9.92 TB", Units.FormatBytes(h.DataUnitsWrittenBytes));
        Assert.Equal(25_000_000L * 512_000, h.DataUnitsReadBytes);
        Assert.Equal(2, h.PercentUsed);
        Assert.Equal(823, h.PowerOnHours);
        Assert.Equal(100, h.AvailableSparePercent);
    }

    [Fact]
    public void HealthLog_UsesAll128Bits_AndClampsWhatDoesNotFit()
    {
        var log = new byte[512];
        BinaryPrimitives.WriteUInt128LittleEndian(log.AsSpan(48), UInt128.MaxValue);
        BinaryPrimitives.WriteUInt128LittleEndian(log.AsSpan(128), (UInt128)1 << 64);
        var h = NvmeHealthLog.Parse(0, T, log);
        Assert.Equal(long.MaxValue, h.DataUnitsWrittenBytes);
        Assert.Equal(long.MaxValue, h.PowerOnHours);
        Assert.Throws<ArgumentException>(() => NvmeHealthLog.Parse(0, T, new byte[100]));
    }

    [Fact]
    public void StorageDescriptor_ReadsModelSerialAndBus()
    {
        var d = new byte[200];
        void Str(int at, string s) => Encoding.ASCII.GetBytes(s).CopyTo(d, at);
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(12), 0);    // no vendor
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(16), 100);  // product
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(24), 150);  // serial
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(28), 17);   // NVMe
        Str(100, "Example SSD 1TB  ");
        Str(150, "  SN-1234");
        Assert.Equal(("Example SSD 1TB", "SN-1234", "NVMe"), StorageDescriptor.Parse(d));

        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(12), 80);
        Str(80, "Maker");
        Assert.Equal("Maker Example SSD 1TB", StorageDescriptor.Parse(d).Model);
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(28), 99);
        Assert.Equal("Other", StorageDescriptor.Parse(d).Bus);
    }

    [Fact]
    public void HealthTsv_RoundTrips_AndAddsLinesOnlyWhenTheCounterMoves()
    {
        using var dir = new TempDir();
        var log = new HealthLog(dir.Path);
        var e1 = new HealthLog.Entry(new DriveHealth(0, T, 1000 * NvmeHealthLog.DataUnitBytes, 5, 2, 800, 100), "SN1", "Example SSD");
        Assert.True(HealthLog.TryParse(HealthLog.ToLine(e1), out var back));
        Assert.Equal(e1, back);

        Assert.Equal(1, log.AppendChanged(new[] { e1 }));
        Assert.Equal(0, log.AppendChanged(new[] { e1 with { Health = e1.Health with { ReadUtc = T.AddHours(1), PowerOnHours = 801 } } }));
        Assert.Equal(1, log.AppendChanged(new[] { e1 with { Health = e1.Health with { ReadUtc = T.AddHours(2), DataUnitsWrittenBytes = 1001 * NvmeHealthLog.DataUnitBytes } } }));
        Assert.Equal(2, log.ReadAll().Count);
        Assert.False(HealthLog.TryParse("2026-12-10T12:00:00Z\t0\tSN\tmodel\tnot-a-number\t0\t0\t0\t0", out _));

        log.PruneBefore(T.AddHours(1));
        Assert.Single(log.ReadAll());
    }

    [Fact]
    public void HealthLog_ReadsExtendedNvmeFields_AndProjections()
    {
        var log = new byte[512];
        log[0] = 0x05; // spare below threshold + reliability degraded
        BinaryPrimitives.WriteUInt16LittleEndian(log.AsSpan(1), 315); // 42 C
        log[3] = 95;  // available spare
        log[4] = 10;  // available spare threshold
        log[5] = 4;   // percentage used
        BinaryPrimitives.WriteUInt128LittleEndian(log.AsSpan(32), 20_000_000);
        BinaryPrimitives.WriteUInt128LittleEndian(log.AsSpan(48), 10_000_000);
        BinaryPrimitives.WriteUInt128LittleEndian(log.AsSpan(64), 123_456);     // host read commands
        BinaryPrimitives.WriteUInt128LittleEndian(log.AsSpan(80), 654_321);     // host write commands
        BinaryPrimitives.WriteUInt128LittleEndian(log.AsSpan(128), 1000);       // power-on hours
        BinaryPrimitives.WriteUInt128LittleEndian(log.AsSpan(144), 3);          // unsafe shutdowns
        BinaryPrimitives.WriteUInt128LittleEndian(log.AsSpan(160), 1);          // media errors

        var h = NvmeHealthLog.Parse(0, T, log);
        Assert.Equal(42, h.TemperatureCelsius);
        Assert.Equal(0x05, h.CriticalWarning);
        Assert.Equal(10, h.AvailableSpareThresholdPercent);
        Assert.Equal(123_456, h.HostReadCommands);
        Assert.Equal(654_321, h.HostWriteCommands);
        Assert.Equal(3, h.UnsafeShutdowns);
        Assert.Equal(1, h.MediaErrors);
        Assert.Equal("available spare below threshold, media reliability degraded", NvmeHealthLog.DescribeCriticalWarning(h.CriticalWarning));
        Assert.Equal("None", NvmeHealthLog.DescribeCriticalWarning(0));

        // 200 GB/day => 73.05 TB/year; at 10% used on 600 TBW rated (60 TB written, 540 TB left):
        Assert.InRange(NvmeHealthLog.ProjectedYearlyBytes(200L * Units.GB), 73L * Units.TB, 73_200L * Units.GB);
        var h10 = h with { PercentUsed = 10, DataUnitsWrittenBytes = 60L * Units.TB };
        double? years = NvmeHealthLog.EstimatedYearsRemaining(h10, 200L * Units.GB);
        Assert.NotNull(years);
        Assert.InRange(years!.Value, 7.0, 7.6); // 540 TB remaining / 73.05 TB/yr = 7.39 yr
    }

    [Fact]
    public void HealthTsv_ReadsLegacyNineColumnLines_AndNewSixteenColumnLines()
    {
        string legacy = "2026-12-10T12:00:00Z\t0\tSN1\tExample SSD\t512000000\t256000000\t3\t800\t100";
        Assert.True(HealthLog.TryParse(legacy, out var oldEntry));
        Assert.NotNull(oldEntry);
        Assert.Equal(512_000_000, oldEntry!.Health.DataUnitsWrittenBytes);
        Assert.Equal(3, oldEntry.Health.PercentUsed);
        Assert.Null(oldEntry.Health.TemperatureCelsius);
        Assert.Equal(0, oldEntry.Health.MediaErrors);

        var full = new HealthLog.Entry(
            new DriveHealth(0, T, 512_000_000, 256_000_000, 3, 800, 100,
                TemperatureCelsius: 39, CriticalWarning: 0, AvailableSpareThresholdPercent: 10,
                HostWriteCommands: 5000, HostReadCommands: 2000, UnsafeShutdowns: 2, MediaErrors: 0),
            "SN1", "Example SSD");
        string line = HealthLog.ToLine(full);
        Assert.True(HealthLog.TryParse(line, out var parsed));
        Assert.Equal(full, parsed);
    }

    [Fact]
    public void Units_FormatDecimalSizes()
    {
        Assert.Equal("0 B", Units.FormatBytes(0));
        Assert.Equal("1 KB", Units.FormatBytes(1000));
        Assert.Equal("740 MB", Units.FormatBytes(740 * Units.MB));
        Assert.Equal("12.4 GB", Units.FormatBytes(12_400 * Units.MB));
        Assert.Equal("210 TB", Units.FormatBytes(210 * Units.TB));
        Assert.Equal("25.0 MB/s", Units.FormatRate(25 * Units.MB));
    }
}

public class SettingsTests
{
    [Fact]
    public void MissingFile_GivesTheDefaults()
    {
        using var dir = new TempDir();
        var s = new SettingsStore(dir.Path).Load();
        Assert.Equal(10, s.AppHourLimitGB);
        Assert.Equal(50, s.AppDayLimitGB);
        Assert.Equal(25, s.SustainedRateMBps);
        Assert.Equal(5, s.SustainedMinutes);
        Assert.Equal(100, s.DriveDayLimitGB);
        Assert.Equal(6, s.AlertCooldownHours);
        Assert.False(s.WriteAlertNotes);
        Assert.True(s.ShowNotifications);
    }

    [Fact]
    public void UnknownFields_SurviveLoadAndSave()
    {
        using var dir = new TempDir();
        var store = new SettingsStore(dir.Path);
        File.WriteAllText(store.FilePath, """{ "AppHourLimitGB": 3, "FutureSetting": { "x": 1 }, "AppOverrides": [ { "App": "a.exe", "HourLimitGB": 1, "Later": true } ] }""");
        var s = store.Load();
        Assert.Equal(3, s.AppHourLimitGB);
        store.Save(s);
        var json = JsonNode.Parse(File.ReadAllText(store.FilePath))!;
        Assert.Equal(1, (int)json["FutureSetting"]!["x"]!);
        Assert.True((bool)json["AppOverrides"]![0]!["Later"]!);
    }

    [Fact]
    public void OutOfRangeValues_GoBackToDefaults_WithAReason()
    {
        using var dir = new TempDir();
        var store = new SettingsStore(dir.Path);
        File.WriteAllText(store.FilePath, """{ "AppHourLimitGB": -1, "SampleSeconds": 0, "SustainedMinutes": 2.7, "AlertCooldownHours": 0, "AppOverrides": [ { "App": " ", "HourLimitGB": 1 }, { "App": "x.exe", "DayLimitGB": -3 } ] }""");
        var s = store.Load();
        Assert.Equal(10, s.AppHourLimitGB);
        Assert.Equal(5, s.SampleSeconds);
        Assert.Equal(2, s.SustainedMinutes); // whole-number settings are rounded down, not rejected
        Assert.Equal(6, s.AlertCooldownHours);
        var o = Assert.Single(s.AppOverrides);
        Assert.Null(o.DayLimitGB);
        Assert.Contains(store.LoadProblems, p => p.StartsWith("AppHourLimitGB was -1", StringComparison.Ordinal));
        Assert.Contains(store.LoadProblems, p => p.Contains("no app name"));
        Assert.Contains(store.LoadProblems, p => p.Contains("x.exe"));
    }

    [Fact]
    public void DamagedFile_GivesDefaults_AndIsLeftForTheUser()
    {
        using var dir = new TempDir();
        var store = new SettingsStore(dir.Path);
        File.WriteAllText(store.FilePath, "{ not json");
        var s = store.Load();
        Assert.Equal(10, s.AppHourLimitGB);
        Assert.Single(store.LoadProblems);
        Assert.Equal("{ not json", File.ReadAllText(store.FilePath));
    }

    [Fact]
    public void AlertNotes_NeedAFullFolderPath()
    {
        var s = new AppSettings { WriteAlertNotes = true, AlertNotesFolder = "relative\\folder" };
        var problems = SettingsRules.Normalize(s);
        Assert.False(s.WriteAlertNotes);
        Assert.Single(problems);
    }

    [Fact]
    public void Groups_WithoutAFullFolder_AreDropped()
    {
        var s = new AppSettings();
        s.AppGroups.Add(new AppGroup { Name = "Ok", Folder = @"C:\Apps\Ok" });
        s.AppGroups.Add(new AppGroup { Name = "Bad", Folder = "Apps" });
        s.AppGroups.Add(new AppGroup { Name = "", Folder = @"C:\Apps\NoName" });
        Assert.Equal(2, SettingsRules.Normalize(s).Count);
        Assert.Equal("Ok", Assert.Single(s.AppGroups).Name);
    }
}

using WriteWatch.Core;

namespace WriteWatch.Tests;

/// <summary>A data folder in the temp directory, deleted after the test. Each test gets its own.</summary>
public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "writewatch-tests", Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Path);
    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch (IOException) { } // a file still open by a failing test; the temp folder is cleaned by Windows later
    }
}

/// <summary>Alert context with fixed answers.</summary>
public sealed class FakeContext : IAlertContext
{
    public Dictionary<string, List<string>> Paths { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<string> PathsFor(string app) => Paths.TryGetValue(app, out var p) ? p : new List<string>();
    public string DiskLabel(int disk) => disk < 0 ? "drive not known" : $"Disk {disk} (C:)";
    public string? TopFolderFor(string app) => Folders.TryGetValue(app, out var f) ? f : null;
}

/// <summary>A source that returns whatever the test queued.</summary>
public sealed class FakeSource : IWriteSource
{
    public Queue<SourceBatch> Batches { get; } = new();
    public MeasurementMode Mode { get; set; } = MeasurementMode.Exact;
    public string Description => "test source";
    public SourceBatch Collect(DateTime utcNow) => Batches.Count > 0 ? Batches.Dequeue() : SourceBatch.Empty;
    public void Dispose() { }
}

/// <summary>Drives with counters the test sets.</summary>
public sealed class FakeDrives : IDriveReader
{
    public Dictionary<int, long> Counters { get; } = new() { [0] = 0 };
    public DriveHealth? NextHealth { get; set; }
    public List<DiskInfo> Inventory() => new() { new DiskInfo(0, "Test SSD", "SN1", "NVMe", true, new List<string> { "C:" }) };
    public Dictionary<int, long> BytesWritten(IEnumerable<int> disks) => new(Counters);
    public DriveHealth? Health(int disk, DateTime utcNow, out string? error)
    {
        error = NextHealth is null ? "not available in tests" : null;
        return NextHealth;
    }
}

public sealed class FakeClock
{
    public DateTime Now { get; set; } = new DateTime(2026, 12, 10, 15, 0, 0, DateTimeKind.Utc);
    public void Advance(TimeSpan t) => Now += t;
}

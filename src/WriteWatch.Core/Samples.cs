namespace WriteWatch.Core;

/// <summary>How the per-app numbers were measured.</summary>
public enum MeasurementMode
{
    /// <summary>Not measuring (starting up, or every source failed).</summary>
    None,
    /// <summary>Kernel disk events from the Write Watch sensor: bytes that reached a disk, per process and disk.</summary>
    Exact,
    /// <summary>Process write counters: all bytes each process wrote, including to network shares and pipes.</summary>
    Approximate,
}

/// <summary>Bytes one program wrote in one UTC minute, to one disk (-1 when the disk isn't known).</summary>
/// <param name="Exe">The program's full path when known, else its file name.</param>
public readonly record struct WriteSample(long Minute, string Exe, int Disk, long Bytes, long WriteOps = 0);

/// <summary>Bytes one program wrote into one folder (exact measurement only).</summary>
public readonly record struct FolderSample(string Exe, string Folder, long Bytes);

/// <summary>Bytes one program wrote to one file extension, drive volume or under one parent program (exact measurement).</summary>
public readonly record struct KeyedByteSample(string Exe, string Key, long Bytes);

/// <summary>What a source measured since it was last asked.</summary>
public sealed record SourceBatch(
    IReadOnlyList<WriteSample> Writes,
    IReadOnlyList<FolderSample> Folders,
    IReadOnlyList<KeyedByteSample>? Extensions = null,
    IReadOnlyList<KeyedByteSample>? Volumes = null,
    IReadOnlyList<KeyedByteSample>? Parents = null)
{
    public static readonly SourceBatch Empty = new(Array.Empty<WriteSample>(), Array.Empty<FolderSample>());
}

/// <summary>A source of per-program write amounts.</summary>
public interface IWriteSource : IDisposable
{
    MeasurementMode Mode { get; }
    /// <summary>Plain words for the status line, e.g. "Process write counters (approximate)".</summary>
    string Description { get; }
    /// <summary>Everything written since the last call. Throws when the source has stopped working.</summary>
    SourceBatch Collect(DateTime utcNow);
}

/// <summary>A key of the per-minute app table: one app on one disk.</summary>
public readonly record struct AppDisk(string App, int Disk);

/// <summary>
/// Byte counts per minute and key, kept in memory. Used for the app table (key <see cref="AppDisk"/>) and the
/// drive table (key = disk number).
/// </summary>
public sealed class MinuteBuckets<TKey> where TKey : notnull
{
    private readonly SortedDictionary<long, Dictionary<TKey, long>> _minutes = new();

    public void Add(long minute, TKey key, long bytes)
    {
        if (bytes <= 0) return;
        if (!_minutes.TryGetValue(minute, out var m)) _minutes[minute] = m = new Dictionary<TKey, long>();
        m[key] = m.GetValueOrDefault(key) + bytes;
    }

    /// <summary>Drops every minute before <paramref name="firstKept"/>.</summary>
    public void PruneBefore(long firstKept)
    {
        foreach (var k in _minutes.Keys.TakeWhile(k => k < firstKept).ToList()) _minutes.Remove(k);
    }

    /// <summary>The minutes from <paramref name="from"/> (inclusive) to <paramref name="to"/> (exclusive).</summary>
    public IEnumerable<KeyValuePair<long, Dictionary<TKey, long>>> Range(long from, long to)
    {
        if (to <= from || _minutes.Count == 0) yield break;
        // Small windows (especially the sustained rule) need only a few lookups, not a scan of days.
        if ((ulong)(to - from) <= (ulong)_minutes.Count / 16)
        {
            for (long minute = from; minute < to; minute++)
                if (_minutes.TryGetValue(minute, out var values)) yield return new(minute, values);
            yield break;
        }
        foreach (var pair in _minutes)
        {
            if (pair.Key >= to) yield break;
            if (pair.Key >= from) yield return pair;
        }
    }

    internal IReadOnlyDictionary<TKey, long>? At(long minute) => _minutes.GetValueOrDefault(minute);

    /// <summary>Bytes per key over a range of minutes.</summary>
    public Dictionary<TKey, long> Sum(long from, long to)
    {
        var sum = new Dictionary<TKey, long>();
        foreach (var (_, m) in Range(from, to))
            foreach (var (k, b) in m) sum[k] = sum.GetValueOrDefault(k) + b;
        return sum;
    }

    public long? FirstMinute => _minutes.Count == 0 ? null : _minutes.Keys.First();
    public int Count => _minutes.Count;
}

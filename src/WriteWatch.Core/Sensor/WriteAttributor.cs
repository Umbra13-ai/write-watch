namespace WriteWatch.Core.Sensor;

/// <summary>
/// Turns kernel disk and file events into bytes per program, disk and minute. This is the exact measurement's
/// counting rule, kept free of ETW types so it can be tested directly.
/// <para>
/// Only physical disk writes are counted (DiskIo Write events: bytes that reached a disk's driver). Each is charged to:
/// <list type="number">
/// <item>the process whose thread issued it, when that is an ordinary process; otherwise</item>
/// <item>for writes issued by the System process (the cache manager flushing data a program wrote earlier, or the
/// mapped-page writer), the process that last wrote to that same file, learned from FileIo Write events; otherwise</item>
/// <item>"System" (file system metadata, the page file, and files whose writer isn't known).</item>
/// </list>
/// File writes themselves (FileIo) are never counted, so cached data is counted once, when it reaches the disk, and
/// writes to network shares are never counted at all.
/// </para>
/// Thread-safe: the ETW thread adds events while the pipe thread drains.
/// </summary>
public sealed class WriteAttributor
{
    public const int SystemPid = 4;
    public const string SystemName = "System";

    private readonly object _lock = new();
    private readonly Func<int, string?> _resolvePath;
    private readonly TimeSpan _ownerLifetime;
    private readonly int _maxOwners;

    private readonly Dictionary<int, (string Exe, DateTime? ExitedUtc)> _processes = new();
    private readonly Dictionary<ulong, (string Exe, DateTime LastUtc, LinkedListNode<ulong> Node)> _owners = new();
    private readonly LinkedList<ulong> _recency = new();
    private readonly Dictionary<(long Minute, string Exe, int Disk), long> _pending = new();
    private readonly Dictionary<(string Exe, string Folder), long> _folders = new();
    private DateTime _lastSweepUtc = DateTime.MinValue;

    /// <param name="resolvePath">Finds a process's program path by id when no process event named it.</param>
    /// <param name="ownerLifetime">How long to remember which process last wrote a file.</param>
    /// <param name="maxOwners">The most files remembered at once; the oldest are forgotten first.</param>
    public WriteAttributor(Func<int, string?> resolvePath, TimeSpan ownerLifetime, int maxOwners)
    {
        _resolvePath = resolvePath;
        _ownerLifetime = ownerLifetime;
        _maxOwners = maxOwners;
    }

    /// <summary>The number of files whose last writer is remembered (for status and tests).</summary>
    public int OwnerCount { get { lock (_lock) return _owners.Count; } }

    public void OnProcessStart(int pid, string exe)
    {
        if (string.IsNullOrWhiteSpace(exe)) return;
        lock (_lock) _processes[pid] = (exe, null);
    }

    public void OnProcessStop(int pid, DateTime utc)
    {
        lock (_lock)
            if (_processes.TryGetValue(pid, out var p)) _processes[pid] = (p.Exe, utc);
    }

    /// <summary>A program wrote to a file (FileIo Write). Remembers it as that file's writer.</summary>
    public void OnFileWrite(int pid, ulong fileKey, DateTime utc)
    {
        if (!IsOrdinary(pid) || fileKey == 0) return;
        lock (_lock)
        {
            // The program is remembered, not the process id, so a reused id can't take the blame later.
            var exe = ExeOf(pid);
            if (_owners.TryGetValue(fileKey, out var old)) _recency.Remove(old.Node);
            var node = old.Node ?? new LinkedListNode<ulong>(fileKey);
            _recency.AddLast(node);
            _owners[fileKey] = (exe, utc, node);
            Sweep(utc);
        }
    }

    /// <summary>A write reached a disk (DiskIo Write). Charges it to the right program.</summary>
    public void OnDiskWrite(int issuingPid, int disk, ulong fileKey, long bytes, string? filePath, DateTime utc)
    {
        if (bytes <= 0) return;
        lock (_lock)
        {
            string exe = IsOrdinary(issuingPid) ? ExeOf(issuingPid)
                : fileKey != 0 && _owners.TryGetValue(fileKey, out var o)
                  && utc >= o.LastUtc && utc - o.LastUtc <= _ownerLifetime ? o.Exe
                : SystemName;
            var key = (MinuteClock.ToMinute(utc), exe, disk);
            _pending[key] = _pending.GetValueOrDefault(key) + bytes;
            if (!string.IsNullOrEmpty(filePath) && Path.GetDirectoryName(filePath) is { Length: > 0 } folder)
            {
                var fk = (exe, folder);
                _folders[fk] = _folders.GetValueOrDefault(fk) + bytes;
            }
        }
    }

    /// <summary>Everything counted since the last drain, and clears it.</summary>
    public SourceBatch Drain()
    {
        lock (_lock)
        {
            var writes = _pending.Select(kv => new WriteSample(kv.Key.Minute, kv.Key.Exe, kv.Key.Disk, kv.Value)).ToList();
            var folders = _folders.Select(kv => new FolderSample(kv.Key.Exe, kv.Key.Folder, kv.Value)).ToList();
            _pending.Clear();
            _folders.Clear();
            return new SourceBatch(writes, folders);
        }
    }

    private static bool IsOrdinary(int pid) => pid > SystemPid;

    private string ExeOf(int pid)
    {
        if (pid == SystemPid) return SystemName;
        if (_processes.TryGetValue(pid, out var p)) return p.Exe;
        string exe = _resolvePath(pid) ?? $"process {pid}";
        _processes[pid] = (exe, null);
        return exe;
    }

    private void Sweep(DateTime utc)
    {
        while (_recency.First is { } first &&
               (_owners.Count > _maxOwners || utc - _owners[first.Value].LastUtc > _ownerLifetime))
        {
            _owners.Remove(first.Value);
            _recency.RemoveFirst();
        }
        if (utc - _lastSweepUtc < TimeSpan.FromMinutes(1)) return;
        _lastSweepUtc = utc;
        var cutoff = utc - _ownerLifetime;
        // Exited processes are kept a while: the cache manager may still flush their data after they exit.
        foreach (var pid in _processes.Where(kv => kv.Value.ExitedUtc is DateTime e && e < cutoff).Select(kv => kv.Key).ToList()) _processes.Remove(pid);
    }
}

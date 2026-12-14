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
    private readonly Func<string, string> _normalizePath;
    private readonly TimeSpan _ownerLifetime;
    private readonly int _maxOwners;

    private readonly Dictionary<int, (string Exe, int ParentPid, DateTime? ExitedUtc)> _processes = new();
    private readonly Dictionary<ulong, (string Exe, string? ParentExe, string? FilePath, DateTime LastUtc, LinkedListNode<ulong> Node)> _owners = new();
    private readonly LinkedList<ulong> _recency = new();
    private readonly Dictionary<(long Minute, string Exe, int Disk), (long Bytes, long Ops)> _pending = new();
    private readonly Dictionary<(string Exe, string Folder), long> _folders = new();
    private readonly Dictionary<(string Exe, string Ext), long> _extensions = new();
    private readonly Dictionary<(string Exe, string Volume), long> _volumes = new();
    private readonly Dictionary<(string Exe, string Parent), long> _parents = new();
    private DateTime _lastSweepUtc = DateTime.MinValue;

    /// <param name="resolvePath">Finds a process's program path by id when no process event named it.</param>
    /// <param name="ownerLifetime">How long to remember which process last wrote a file.</param>
    /// <param name="maxOwners">The most files remembered at once; the oldest are forgotten first.</param>
    /// <param name="normalizePath">Translates NT device paths ("\Device\HarddiskVolume3\...") to DOS paths ("C:\...").</param>
    public WriteAttributor(Func<int, string?> resolvePath, TimeSpan ownerLifetime, int maxOwners, Func<string, string>? normalizePath = null)
    {
        _resolvePath = resolvePath;
        _normalizePath = normalizePath ?? (p => p);
        _ownerLifetime = ownerLifetime;
        _maxOwners = maxOwners;
    }

    /// <summary>The number of files whose last writer is remembered (for status and tests).</summary>
    public int OwnerCount { get { lock (_lock) return _owners.Count; } }

    public void OnProcessStart(int pid, string exe, int parentPid = 0)
    {
        // ETW ProcessStart/DCStart often supplies only a bare name ("postgres.exe") or NT device path rather than
        // a DOS path. Translate NT paths first, then resolve via QueryFullProcessImageNameW so AppCatalog (Program
        // column) and folder AppGroups work.
        string norm = string.IsNullOrWhiteSpace(exe) ? "" : _normalizePath(exe);
        string? full = IsDosPath(norm) ? norm : null;
        if (full is null && IsOrdinary(pid))
        {
            string? resolved = _resolvePath(pid);
            if (!string.IsNullOrWhiteSpace(resolved)) full = _normalizePath(resolved);
        }
        string chosen = !string.IsNullOrWhiteSpace(full) ? full! : norm;
        if (string.IsNullOrWhiteSpace(chosen)) return;
        lock (_lock)
        {
            // Never overwrite an already-known full DOS path for the same live PID with a bare fallback name.
            if (_processes.TryGetValue(pid, out var existing) && existing.ExitedUtc is null && IsDosPath(existing.Exe) && !IsDosPath(chosen))
                _processes[pid] = (existing.Exe, parentPid != 0 ? parentPid : existing.ParentPid, null);
            else
                _processes[pid] = (chosen, parentPid, null);
        }
    }

    public void OnProcessStop(int pid, DateTime utc)
    {
        lock (_lock)
            if (_processes.TryGetValue(pid, out var p)) _processes[pid] = (p.Exe, p.ParentPid, utc);
    }

    /// <summary>A program wrote to a file (FileIo Write). Remembers it as that file's writer.</summary>
    public void OnFileWrite(int pid, ulong fileKey, DateTime utc, string? filePath = null)
    {
        if (!IsOrdinary(pid) || fileKey == 0) return;
        string? normPath = string.IsNullOrWhiteSpace(filePath) ? null : _normalizePath(filePath);
        lock (_lock)
        {
            // The program is remembered, not the process id, so a reused id can't take the blame later.
            var (exe, parentExe) = ExeAndParentOf(pid);
            if (_owners.TryGetValue(fileKey, out var old)) _recency.Remove(old.Node);
            var node = old.Node ?? new LinkedListNode<ulong>(fileKey);
            _recency.AddLast(node);
            _owners[fileKey] = (exe, parentExe, normPath ?? old.FilePath, utc, node);
            Sweep(utc);
        }
    }

    /// <summary>A write reached a disk (DiskIo Write). Charges it to the right program.</summary>
    public void OnDiskWrite(int issuingPid, int disk, ulong fileKey, long bytes, string? filePath, DateTime utc)
    {
        if (bytes <= 0) return;
        string? normPath = string.IsNullOrWhiteSpace(filePath) ? null : _normalizePath(filePath);
        lock (_lock)
        {
            string exe;
            string? parentExe = null;
            string? resolvedPath = normPath;
            if (IsOrdinary(issuingPid))
            {
                (exe, parentExe) = ExeAndParentOf(issuingPid);
                if (resolvedPath is null && fileKey != 0 && _owners.TryGetValue(fileKey, out var oPath))
                    resolvedPath = oPath.FilePath;
            }
            else if (fileKey != 0 && _owners.TryGetValue(fileKey, out var o)
                     && utc >= o.LastUtc && utc - o.LastUtc <= _ownerLifetime)
            {
                exe = o.Exe;
                parentExe = o.ParentExe;
                resolvedPath ??= o.FilePath;
            }
            else
            {
                exe = SystemName;
            }
            var key = (MinuteClock.ToMinute(utc), exe, disk);
            var cur = _pending.GetValueOrDefault(key);
            _pending[key] = (cur.Bytes + bytes, cur.Ops + 1);
            if (!string.IsNullOrEmpty(resolvedPath))
            {
                if (Path.GetDirectoryName(resolvedPath) is { Length: > 0 } folder)
                {
                    var fk = (exe, folder);
                    _folders[fk] = _folders.GetValueOrDefault(fk) + bytes;
                }
                if (resolvedPath.Length >= 2 && resolvedPath[1] == ':' && char.IsAsciiLetter(resolvedPath[0]))
                {
                    string vol = char.ToUpperInvariant(resolvedPath[0]) + ":";
                    var vk = (exe, vol);
                    _volumes[vk] = _volumes.GetValueOrDefault(vk) + bytes;
                }
                string ext = Path.GetExtension(resolvedPath);
                if (!string.IsNullOrEmpty(ext) && ext.Length <= 16)
                {
                    var ek = (exe, ext.ToLowerInvariant());
                    _extensions[ek] = _extensions.GetValueOrDefault(ek) + bytes;
                }
            }
            if (!string.IsNullOrEmpty(parentExe) && !string.Equals(parentExe, exe, StringComparison.OrdinalIgnoreCase))
            {
                var pk = (exe, parentExe);
                _parents[pk] = _parents.GetValueOrDefault(pk) + bytes;
            }
        }
    }

    /// <summary>Everything counted since the last drain, and clears it.</summary>
    public SourceBatch Drain()
    {
        lock (_lock)
        {
            var writes = _pending.Select(kv => new WriteSample(kv.Key.Minute, kv.Key.Exe, kv.Key.Disk, kv.Value.Bytes, kv.Value.Ops)).ToList();
            var folders = _folders.Select(kv => new FolderSample(kv.Key.Exe, kv.Key.Folder, kv.Value)).ToList();
            var extensions = _extensions.Select(kv => new KeyedByteSample(kv.Key.Exe, kv.Key.Ext, kv.Value)).ToList();
            var volumes = _volumes.Select(kv => new KeyedByteSample(kv.Key.Exe, kv.Key.Volume, kv.Value)).ToList();
            var parents = _parents.Select(kv => new KeyedByteSample(kv.Key.Exe, kv.Key.Parent, kv.Value)).ToList();
            _pending.Clear();
            _folders.Clear();
            _extensions.Clear();
            _volumes.Clear();
            _parents.Clear();
            return new SourceBatch(writes, folders, extensions, volumes, parents);
        }
    }

    private static bool IsOrdinary(int pid) => pid > SystemPid;
    private static bool IsDosPath(string path) => path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/');

    private (string Exe, string? ParentExe) ExeAndParentOf(int pid)
    {
        if (pid == SystemPid) return (SystemName, null);
        if (_processes.TryGetValue(pid, out var p))
        {
            string? parentExe = null;
            if (IsOrdinary(p.ParentPid) && _processes.TryGetValue(p.ParentPid, out var parent))
                parentExe = parent.Exe;
            return (p.Exe, parentExe);
        }
        string exe = _resolvePath(pid) ?? $"process {pid}";
        _processes[pid] = (exe, 0, null);
        return (exe, null);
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

/// <summary>
/// Translates NT kernel device paths (e.g. "\Device\HarddiskVolume3\Program Files\app.exe") to Win32 DOS paths
/// ("C:\Program Files\app.exe"). Thread-safe; refreshes the drive map occasionally when an unmapped volume appears.
/// </summary>
public sealed class NtPathMapper
{
    private readonly object _lock = new();
    private readonly Func<Dictionary<string, string>> _loadMap;
    private List<(string Prefix, string Drive)> _entries = new();
    private DateTime _lastRefreshUtc = DateTime.MinValue;

    public NtPathMapper(Func<Dictionary<string, string>> loadMap)
    {
        _loadMap = loadMap;
        RefreshLocked(DateTime.UtcNow);
    }

    public string ToDosPath(string path)
    {
        if (string.IsNullOrEmpty(path) || !path.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
            return path;
        lock (_lock)
        {
            if (TryMapLocked(path, out string mapped)) return mapped;
            var now = DateTime.UtcNow;
            if (now - _lastRefreshUtc >= TimeSpan.FromSeconds(30))
            {
                RefreshLocked(now);
                if (TryMapLocked(path, out mapped)) return mapped;
            }
            return path;
        }
    }

    private bool TryMapLocked(string path, out string mapped)
    {
        foreach (var (prefix, drive) in _entries)
        {
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && (path.Length == prefix.Length || path[prefix.Length] == '\\'))
            {
                mapped = drive + path[prefix.Length..];
                return true;
            }
        }
        mapped = path;
        return false;
    }

    private void RefreshLocked(DateTime now)
    {
        _lastRefreshUtc = now;
        // Longest device prefix first so "\Device\HarddiskVolume10" matches before "\Device\HarddiskVolume1".
        _entries = _loadMap()
            .OrderByDescending(kv => kv.Key.Length)
            .Select(kv => (kv.Key.TrimEnd('\\'), kv.Value))
            .ToList();
    }
}

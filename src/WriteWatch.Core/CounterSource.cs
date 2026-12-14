using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace WriteWatch.Core;

/// <summary>
/// The fallback measurement, which needs no administrator rights: every process's own write counter
/// (GetProcessIoCounters, WriteTransferCount). It counts every byte a process asked Windows to write, which includes
/// writes to network shares, pipes and devices, and data that was later overwritten or deleted before it reached the
/// disk; it misses changes made through memory-mapped files. So it is approximate, and it can't tell which drive.
/// </summary>
public sealed class CounterSource : IWriteSource
{
    private sealed class Tracked : IDisposable
    {
        public required SafeProcessHandle Handle { get; init; }
        public required string Exe { get; init; }
        public ulong LastWrite { get; set; }
        public ulong LastWriteOps { get; set; }
        public void Dispose() => Handle.Dispose();
    }

    private readonly Dictionary<int, Tracked> _tracked = new();
    private readonly DateTime _startUtc;
    private bool _rebaseline = true;

    public CounterSource(DateTime startUtc) => _startUtc = startUtc;

    public MeasurementMode Mode => MeasurementMode.Approximate;
    public string Description => "Process write counters (approximate)";

    /// <summary>Processes that couldn't be opened at the last sample (usually protected system processes).</summary>
    public IReadOnlyList<string> Unreadable { get; private set; } = Array.Empty<string>();

    /// <summary>
    /// Makes the next sample count only what is written after it. Used after another source measured for a while, so
    /// its period isn't counted twice.
    /// </summary>
    public void Rebaseline() => _rebaseline = true;

    public SourceBatch Collect(DateTime utcNow)
    {
        long minute = MinuteClock.ToMinute(utcNow);
        bool baselineOnly = _rebaseline;
        _rebaseline = false;
        var writes = new Dictionary<string, (long Bytes, long Ops)>(StringComparer.OrdinalIgnoreCase);

        // 1. Processes already tracked: count what they wrote since the last sample, including their final writes if
        //    they have exited (the handle keeps the counters readable), and drop the ones that exited.
        foreach (var (pid, t) in _tracked)
        {
            // Only "limited information" access is asked for, which Windows grants for nearly every process, including
            // services; a process whose exit code is no longer STILL_ACTIVE has exited (a process that exits with code
            // 259 itself is read once more and then dropped, which loses nothing).
            bool exited = Native.GetExitCodeProcess(t.Handle, out uint code) && code != Native.STILL_ACTIVE;
            if (Native.GetProcessIoCounters(t.Handle, out var io))
            {
                if (!baselineOnly && io.WriteTransferCount > t.LastWrite)
                {
                    long ops = io.WriteOperationCount > t.LastWriteOps ? (long)(io.WriteOperationCount - t.LastWriteOps) : 0;
                    var cur = writes.GetValueOrDefault(t.Exe);
                    writes[t.Exe] = (cur.Bytes + (long)(io.WriteTransferCount - t.LastWrite), cur.Ops + ops);
                }
                t.LastWrite = io.WriteTransferCount;
                t.LastWriteOps = io.WriteOperationCount;
            }
            if (exited) { t.Dispose(); _tracked.Remove(pid); }
        }

        // 2. New processes. One started after we did is counted from its start; one already running when we started
        //    is counted from now.
        var unreadable = new List<string>();
        foreach (var (pid, exeName) in Snapshot())
        {
            if (pid == 0 || _tracked.ContainsKey(pid)) continue;
            var h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
            if (h.IsInvalid)
            {
                h.Dispose();
                unreadable.Add($"{exeName} ({pid})");
                continue;
            }
            if (!Native.GetProcessIoCounters(h, out var io))
            {
                h.Dispose();
                unreadable.Add($"{exeName} ({pid})");
                continue;
            }
            bool startedAfterUs = Native.GetProcessTimes(h, out long created, out _, out _, out _)
                                  && DateTime.FromFileTimeUtc(created) > _startUtc;
            string exe = Native.TryGetImagePath(h) ?? exeName;
            var t = new Tracked { Handle = h, Exe = exe, LastWrite = io.WriteTransferCount, LastWriteOps = io.WriteOperationCount };
            if (startedAfterUs && !baselineOnly && io.WriteTransferCount > 0)
            {
                var cur = writes.GetValueOrDefault(exe);
                writes[exe] = (cur.Bytes + (long)io.WriteTransferCount, cur.Ops + (long)io.WriteOperationCount);
            }
            _tracked[pid] = t;
        }
        Unreadable = unreadable;

        var samples = writes.Where(kv => kv.Value.Bytes > 0).Select(kv => new WriteSample(minute, kv.Key, -1, kv.Value.Bytes, kv.Value.Ops)).ToList();
        return new SourceBatch(samples, Array.Empty<FolderSample>());
    }

    /// <summary>Process ids and file names of every running process.</summary>
    private static List<(int Pid, string Exe)> Snapshot()
    {
        using var snap = Native.CreateToolhelp32Snapshot(Native.TH32CS_SNAPPROCESS, 0);
        if (snap.IsInvalid) throw Native.LastError("Could not list processes");
        var list = new List<(int, string)>();
        var e = new Native.PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<Native.PROCESSENTRY32W>() };
        if (!Native.Process32FirstW(snap, ref e))
        {
            int err = Marshal.GetLastWin32Error();
            if (err == Native.ERROR_NO_MORE_FILES) return list;
            throw new System.ComponentModel.Win32Exception(err, "Could not list processes");
        }
        do list.Add(((int)e.th32ProcessID, e.szExeFile)); while (Native.Process32NextW(snap, ref e));
        return list;
    }

    public void Dispose()
    {
        foreach (var t in _tracked.Values) t.Dispose();
        _tracked.Clear();
    }
}

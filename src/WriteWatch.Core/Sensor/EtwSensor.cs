using System.Security.Principal;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;

namespace WriteWatch.Core.Sensor;

/// <summary>
/// The exact measurement: a kernel event tracing (ETW) session that sees every physical disk write and every file
/// write, and hands them to <see cref="WriteAttributor"/>. Needs administrator rights. Runs in its own session
/// ("WriteWatch-Sensor"), so it doesn't disturb other tools that use the classic kernel logger.
/// </summary>
public sealed class EtwSensor : IDisposable
{
    public const string SessionName = "WriteWatch-Sensor";

    private readonly WriteAttributor _attributor;
    private TraceEventSession? _session;
    private Thread? _thread;

    public EtwSensor(WriteAttributor attributor) => _attributor = attributor;

    /// <summary>Set when event processing stopped with an error.</summary>
    public string? Error { get; private set; }
    public bool IsRunning => _thread is { IsAlive: true };
    public long EventsLost => _session?.EventsLost ?? 0;

    public static bool IsElevated()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>Starts the session and the thread that reads it. Throws if Windows refuses (no administrator rights).</summary>
    public void Start()
    {
        _session = new TraceEventSession(SessionName) { StopOnDispose = true, BufferSizeMB = 64 };
        _session.EnableKernelProvider(
            KernelTraceEventParser.Keywords.Process |      // program paths
            KernelTraceEventParser.Keywords.Thread |       // which process each disk write's thread belongs to
            KernelTraceEventParser.Keywords.DiskIO |       // physical disk writes: what is counted
            KernelTraceEventParser.Keywords.DiskFileIO |   // file names for disk writes
            KernelTraceEventParser.Keywords.FileIO |       // file name rundown & open mapping
            KernelTraceEventParser.Keywords.FileIOInit);   // file writes: who last wrote each file

        var k = _session.Source.Kernel;
        k.ProcessStart += d => _attributor.OnProcessStart(d.ProcessID, ExeOf(d.ImageFileName, d.CommandLine, d.ProcessName), d.ParentID);
        k.ProcessDCStart += d => _attributor.OnProcessStart(d.ProcessID, ExeOf(d.ImageFileName, d.CommandLine, d.ProcessName), d.ParentID);
        k.ProcessStop += d => _attributor.OnProcessStop(d.ProcessID, d.TimeStamp.ToUniversalTime());
        k.FileIOWrite += d => _attributor.OnFileWrite(d.ProcessID, d.FileKey, d.TimeStamp.ToUniversalTime(), d.FileName);
        k.DiskIOWrite += d => _attributor.OnDiskWrite(d.ProcessID, d.DiskNumber, d.FileKey, d.TransferSize, d.FileName, d.TimeStamp.ToUniversalTime());

        _thread = new Thread(() =>
        {
            try { _session.Source.Process(); }
            catch (Exception e) { Error = "Kernel event processing stopped: " + e.Message; }
        }) { IsBackground = true, Name = "ETW" };
        _thread.Start();
    }

    internal static string ExeOf(string? imagePath, string? commandLine, string? name)
    {
        if (!string.IsNullOrWhiteSpace(imagePath) && (IsDosOrNtPath(imagePath))) return imagePath;
        if (ExtractExeFromCommandLine(commandLine) is { } fromCmd) return fromCmd;
        if (!string.IsNullOrWhiteSpace(imagePath)) return imagePath;
        return name ?? "";
    }

    internal static string? ExtractExeFromCommandLine(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return null;
        string s = commandLine.TrimStart();
        string token;
        if (s.StartsWith('"'))
        {
            int end = s.IndexOf('"', 1);
            if (end <= 1) return null;
            token = s[1..end];
        }
        else
        {
            int exeIdx = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exeIdx > 0 && (exeIdx + 4 == s.Length || char.IsWhiteSpace(s[exeIdx + 4])))
                token = s[..(exeIdx + 4)];
            else
            {
                int sp = s.IndexOf(' ');
                token = sp > 0 ? s[..sp] : s;
            }
        }
        return IsDosOrNtPath(token) && token.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? token : null;
    }

    private static bool IsDosOrNtPath(string p) =>
        (p.Length >= 3 && char.IsAsciiLetter(p[0]) && p[1] == ':' && (p[2] == '\\' || p[2] == '/'))
        || p.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        _session?.Dispose();
        _thread?.Join(TimeSpan.FromSeconds(5));
    }
}

/// <summary>
/// The --sensor mode: runs the ETW session and answers the app over the pipe. No window, no files. It runs only as
/// SYSTEM (the "Write Watch Sensor" task), so no signed-in user's environment variables reach a process with full
/// rights, and the pipe it creates is owned by SYSTEM, which the app checks.
/// </summary>
public static class SensorHost
{
    public static bool IsSystem()
    {
        using var id = WindowsIdentity.GetCurrent();
        return id.User?.Value == SensorPipe.SystemSid;
    }

    public static int Run(CancellationToken ct, Action<string> log)
    {
        if (!IsSystem())
        {
            log($"The sensor runs only as SYSTEM. It is started by the \"{Product.SensorTaskName}\" task that setup creates.");
            return 2;
        }
        var started = DateTime.UtcNow;
        var pathMapper = new NtPathMapper(Native.ReadDeviceToDriveMap);
        var attributor = new WriteAttributor(Native.TryGetImagePath, TimeSpan.FromMinutes(60), 500_000, pathMapper.ToDosPath);
        foreach (var (pid, parentPid, exe) in Native.SnapshotRunningProcesses())
            attributor.OnProcessStart(pid, exe, parentPid);
        // Owner SYSTEM; signed-in users may ask.
        using var server = SensorPipe.CreateServer(SensorPipe.Name, SensorPipe.SecurityDescriptor(SensorPipe.SystemSid, "IU"));
        using var sensor = new EtwSensor(attributor);
        sensor.Start();

        SensorReply Handle(SensorRequest req)
        {
            if (!sensor.IsRunning) return new SensorReply { StartedUtc = started, Error = sensor.Error ?? "The kernel event session stopped." };
            switch (req.Command)
            {
                case "hello":
                    return new SensorReply { StartedUtc = started, EventsLost = sensor.EventsLost };
                case "drain":
                    var batch = attributor.Drain();
                    return new SensorReply
                    {
                        StartedUtc = started,
                        EventsLost = sensor.EventsLost,
                        Writes = batch.Writes.Select(w => new SensorWriteRow(w.Minute, w.Exe, w.Disk, w.Bytes, w.WriteOps)).ToList(),
                        Folders = batch.Folders.Select(f => new SensorFolderRow(f.Exe, f.Folder, f.Bytes)).ToList(),
                        Extensions = (batch.Extensions ?? Array.Empty<KeyedByteSample>()).Select(x => new SensorKeyedRow(x.Exe, x.Key, x.Bytes)).ToList(),
                        Volumes = (batch.Volumes ?? Array.Empty<KeyedByteSample>()).Select(x => new SensorKeyedRow(x.Exe, x.Key, x.Bytes)).ToList(),
                        Parents = (batch.Parents ?? Array.Empty<KeyedByteSample>()).Select(x => new SensorKeyedRow(x.Exe, x.Key, x.Bytes)).ToList(),
                    };
                case "health":
                    var health = new List<DriveHealth>();
                    var errors = new List<string>();
                    foreach (var disk in Drives.ReadInventory())
                    {
                        var h = Drives.ReadNvmeHealth(disk.Number, DateTime.UtcNow, out string? err);
                        if (h is not null) health.Add(h); else errors.Add($"Disk {disk.Number}: {err}");
                    }
                    return new SensorReply { StartedUtc = started, Health = health, HealthErrors = errors };
                default:
                    return new SensorReply { StartedUtc = started, Error = $"Unknown request \"{req.Command}\"." };
            }
        }

        // If the kernel session dies, stop with an error so Task Scheduler restarts the sensor (the task allows restarts).
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested && sensor.IsRunning) await Task.Delay(TimeSpan.FromSeconds(10), stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            stop.Cancel();
        });
        try { SensorPipe.ServeAsync(server, Handle, stop.Token, log).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        if (!sensor.IsRunning) log(sensor.Error ?? "The kernel event session stopped.");
        return ct.IsCancellationRequested ? 0 : 1;
    }
}

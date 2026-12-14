namespace WriteWatch.Core.Sensor;

/// <summary>The exact measurement as seen from the app: asks the SYSTEM sensor for what it counted.</summary>
public sealed class SensorSource : IWriteSource
{
    private readonly string _pipeName;
    private readonly string _expectedOwnerSid;
    private readonly int _timeoutMs;

    public SensorSource(string pipeName, string expectedOwnerSid, int timeoutMs = 500)
    {
        _pipeName = pipeName;
        _expectedOwnerSid = expectedOwnerSid;
        _timeoutMs = timeoutMs;
    }

    public MeasurementMode Mode => MeasurementMode.Exact;
    public string Description => $"Kernel disk events from the {Product.Name} sensor (exact)";

    /// <summary>Kernel events the sensor's session dropped since it started (0 when none were).</summary>
    public long EventsLost { get; private set; }

    /// <summary>True when a sensor answered the last question.</summary>
    public bool IsAvailable(out string? problem)
    {
        var reply = SensorPipe.Ask(_pipeName, new SensorRequest("hello"), _expectedOwnerSid, _timeoutMs, out problem);
        if (reply?.Error is not null) problem = reply.Error;
        return reply is not null && reply.Error is null;
    }

    public SourceBatch Collect(DateTime utcNow)
    {
        var reply = SensorPipe.Ask(_pipeName, new SensorRequest("drain"), _expectedOwnerSid, _timeoutMs, out string? problem)
                    ?? throw new SensorUnavailableException(problem ?? "The sensor did not answer.");
        if (reply.Error is not null) throw new SensorUnavailableException(reply.Error);
        EventsLost = reply.EventsLost;
        return new SourceBatch(
            reply.Writes.Select(w => new WriteSample(w.Minute, w.Exe, w.Disk, w.Bytes, w.WriteOps)).ToList(),
            reply.Folders.Select(f => new FolderSample(f.Exe, f.Folder, f.Bytes)).ToList(),
            reply.Extensions.Select(x => new KeyedByteSample(x.Exe, x.Key, x.Bytes)).ToList(),
            reply.Volumes.Select(x => new KeyedByteSample(x.Exe, x.Key, x.Bytes)).ToList(),
            reply.Parents.Select(x => new KeyedByteSample(x.Exe, x.Key, x.Bytes)).ToList());
    }

    /// <summary>The SSD health logs, read by the sensor (which has the rights to read them).</summary>
    public (List<DriveHealth> Health, List<string> Errors) ReadHealth()
    {
        var reply = SensorPipe.Ask(_pipeName, new SensorRequest("health"), _expectedOwnerSid, _timeoutMs, out string? problem)
                    ?? throw new SensorUnavailableException(problem ?? "The sensor did not answer.");
        if (reply.Error is not null) throw new SensorUnavailableException(reply.Error);
        return (reply.Health, reply.HealthErrors);
    }

    public void Dispose() { }
}

public sealed class SensorUnavailableException(string message) : Exception(message);

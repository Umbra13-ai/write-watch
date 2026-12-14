using System.Diagnostics;
using System.Security.Principal;
using WriteWatch.Core;
using WriteWatch.Core.Sensor;
using Xunit;

namespace WriteWatch.Tests;

public class WriteAttributorTests
{
    private static readonly DateTime T = new(2026, 12, 10, 12, 0, 30, DateTimeKind.Utc);
    private static readonly long M = MinuteClock.ToMinute(T);

    private static WriteAttributor New(Func<int, string?>? resolve = null) =>
        new(resolve ?? (pid => null), TimeSpan.FromMinutes(60), 1000);

    [Fact]
    public void DirectWrites_GoToTheIssuingProcess_PerDisk()
    {
        var a = New();
        a.OnProcessStart(100, @"C:\Apps\tool.exe");
        a.OnDiskWrite(100, 0, 0xAA, 4096, @"C:\data\x.bin", T);
        a.OnDiskWrite(100, 0, 0xAA, 4096, @"C:\data\x.bin", T);
        a.OnDiskWrite(100, 1, 0xBB, 100, @"D:\y.bin", T);
        var b = a.Drain();
        Assert.Contains(new WriteSample(M, @"C:\Apps\tool.exe", 0, 8192, 2), b.Writes);
        Assert.Contains(new WriteSample(M, @"C:\Apps\tool.exe", 1, 100, 1), b.Writes);
        Assert.Contains(new FolderSample(@"C:\Apps\tool.exe", @"C:\data", 8192), b.Folders);
    }

    [Fact]
    public void CacheFlushesBySystem_GoToTheProgramThatWroteTheFile()
    {
        var a = New();
        a.OnProcessStart(200, @"C:\Apps\agent.exe");
        a.OnFileWrite(200, 0xF1, T);                  // the program writes into the cache
        a.OnDiskWrite(4, 0, 0xF1, 1_000_000, null, T.AddSeconds(5));   // the System process flushes it later
        a.OnDiskWrite(4, 0, 0xF2, 500, null, T.AddSeconds(5));         // a file nobody was seen writing
        a.OnDiskWrite(-1, 0, 0xF1, 10, null, T.AddSeconds(5));         // issuer unknown: same rule as System
        var b = a.Drain();
        Assert.Contains(new WriteSample(M, @"C:\Apps\agent.exe", 0, 1_000_010, 2), b.Writes);
        Assert.Contains(new WriteSample(M, WriteAttributor.SystemName, 0, 500, 1), b.Writes);
    }

    [Fact]
    public void FileWrites_AreNeverCountedThemselves()
    {
        var a = New();
        a.OnProcessStart(200, @"C:\Apps\agent.exe");
        a.OnFileWrite(200, 0xF1, T); // cached write, or a write to a network share: nothing reached a local disk
        Assert.Empty(a.Drain().Writes);
    }

    [Fact]
    public void OwnerIsRememberedByProgram_SoAReusedProcessIdIsNotBlamed()
    {
        var a = New();
        a.OnProcessStart(300, @"C:\Apps\first.exe");
        a.OnFileWrite(300, 0xF1, T);
        a.OnProcessStop(300, T.AddSeconds(1));
        a.OnProcessStart(300, @"C:\Apps\second.exe");
        a.OnDiskWrite(4, 0, 0xF1, 64, null, T.AddSeconds(2));
        Assert.Equal(@"C:\Apps\first.exe", Assert.Single(a.Drain().Writes).Exe);
    }

    [Fact]
    public void OldOwners_AreForgotten()
    {
        var a = new WriteAttributor(_ => null, TimeSpan.FromMinutes(10), 1000);
        a.OnProcessStart(200, @"C:\Apps\agent.exe");
        a.OnFileWrite(200, 0xF1, T);
        a.OnFileWrite(200, 0xF2, T.AddMinutes(11)); // the next write after the lifetime sweeps the old entry
        Assert.Equal(1, a.OwnerCount);
        a.OnDiskWrite(4, 0, 0xF1, 64, null, T.AddMinutes(11));
        Assert.Equal(WriteAttributor.SystemName, Assert.Single(a.Drain().Writes).Exe);
    }

    [Fact]
    public void OwnerTable_IsBounded()
    {
        var a = new WriteAttributor(_ => null, TimeSpan.FromHours(1), 100);
        a.OnProcessStart(200, @"C:\Apps\agent.exe");
        for (ulong k = 1; k <= 500; k++) a.OnFileWrite(200, k, T.AddMilliseconds(k));
        Assert.True(a.OwnerCount <= 101, $"owners: {a.OwnerCount}");
    }

    [Fact]
    public void UnknownProcesses_AreLookedUp_ThenNamedById()
    {
        var a = New(pid => pid == 500 ? @"C:\Found\found.exe" : null);
        a.OnDiskWrite(500, 0, 0, 10, null, T);
        a.OnDiskWrite(501, 0, 0, 10, null, T);
        var exes = a.Drain().Writes.Select(w => w.Exe).OrderBy(x => x).ToList();
        Assert.Equal(new[] { @"C:\Found\found.exe", "process 501" }, exes);
    }

    [Fact]
    public void Drain_Clears()
    {
        var a = New();
        a.OnDiskWrite(100, 0, 0, 10, @"C:\x\y", T);
        Assert.NotEmpty(a.Drain().Writes);
        var again = a.Drain();
        Assert.Empty(again.Writes);
        Assert.Empty(again.Folders);
        Assert.Empty(again.Extensions ?? Array.Empty<KeyedByteSample>());
        Assert.Empty(again.Volumes ?? Array.Empty<KeyedByteSample>());
        Assert.Empty(again.Parents ?? Array.Empty<KeyedByteSample>());
    }

    [Fact]
    public void OnProcessStart_ResolvesBareImageName_ToFullDosPath()
    {
        var a = New(pid => pid switch
        {
            10 => @"C:\Program Files\ExampleDB\bin\db.exe",
            11 => null,
            _ => null,
        });
        a.OnProcessStart(10, "db.exe");
        a.OnProcessStart(11, "ephemeral.exe");
        a.OnDiskWrite(10, 0, 0, 4096, @"C:\data\main.wal", T);
        a.OnDiskWrite(11, 0, 0, 1024, @"C:\temp\a.tmp", T);
        var b = a.Drain();
        Assert.Contains(new WriteSample(M, @"C:\Program Files\ExampleDB\bin\db.exe", 0, 4096, 1), b.Writes);
        Assert.Contains(new WriteSample(M, "ephemeral.exe", 0, 1024, 1), b.Writes);
    }

    [Fact]
    public void TracksWriteOps_Extensions_Volumes_AndParents()
    {
        var a = New();
        a.OnProcessStart(100, @"C:\Apps\editor.exe");
        a.OnProcessStart(200, @"C:\Apps\compiler.exe", parentPid: 100);
        a.OnDiskWrite(200, 0, 0x1, 4096, @"C:\work\out\app.OBJ", T);
        a.OnDiskWrite(200, 0, 0x2, 2048, @"C:\work\out\app.obj", T);
        a.OnDiskWrite(200, 0, 0x3, 1024, @"G:\cache\state.wal", T);
        a.OnDiskWrite(200, 0, 0x4, 512, @"G:\cache\noext", T);

        var b = a.Drain();
        Assert.Contains(new WriteSample(M, @"C:\Apps\compiler.exe", 0, 7680, 4), b.Writes);
        Assert.Equal(2, b.Extensions!.Count);
        Assert.Contains(new KeyedByteSample(@"C:\Apps\compiler.exe", ".obj", 6144), b.Extensions!);
        Assert.Contains(new KeyedByteSample(@"C:\Apps\compiler.exe", ".wal", 1024), b.Extensions!);
        Assert.Contains(new KeyedByteSample(@"C:\Apps\compiler.exe", "C:", 6144), b.Volumes!);
        Assert.Contains(new KeyedByteSample(@"C:\Apps\compiler.exe", "G:", 1536), b.Volumes!);
        Assert.Contains(new KeyedByteSample(@"C:\Apps\compiler.exe", @"C:\Apps\editor.exe", 7680), b.Parents!);
    }

    [Fact]
    public void NtDevicePaths_TranslateToDosPaths_AndFileWritePathProvidesFallback()
    {
        var mapper = new NtPathMapper(() => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [@"\Device\HarddiskVolume1"] = "Z:",
            [@"\Device\HarddiskVolume10"] = "C:",
            [@"\Device\HarddiskVolume11"] = "G:",
        });
        Assert.Equal(@"C:\Program Files\App\app.exe", mapper.ToDosPath(@"\Device\HarddiskVolume10\Program Files\App\app.exe"));
        Assert.Equal(@"G:\cache\build.obj", mapper.ToDosPath(@"\Device\HarddiskVolume11\cache\build.obj"));
        Assert.Equal(@"C:\already\dos.txt", mapper.ToDosPath(@"C:\already\dos.txt"));

        var a = new WriteAttributor(_ => null, TimeSpan.FromMinutes(60), 1000, mapper.ToDosPath);
        a.OnProcessStart(100, @"\Device\HarddiskVolume10\Program Files\DB\db.exe");
        // Cache write gives NT path; System flush later has empty filePath -> should fall back to translated FileIOWrite path.
        a.OnFileWrite(100, 0xABC, T, @"\Device\HarddiskVolume11\data\main.wal");
        a.OnDiskWrite(4, 0, 0xABC, 8192, null, T.AddSeconds(2));

        var b = a.Drain();
        Assert.Contains(new WriteSample(M, @"C:\Program Files\DB\db.exe", 0, 8192, 1), b.Writes);
        Assert.Contains(new FolderSample(@"C:\Program Files\DB\db.exe", @"G:\data", 8192), b.Folders);
        Assert.Contains(new KeyedByteSample(@"C:\Program Files\DB\db.exe", "G:", 8192), b.Volumes!);
        Assert.Contains(new KeyedByteSample(@"C:\Program Files\DB\db.exe", ".wal", 8192), b.Extensions!);
    }

    [Fact]
    public void ExeOf_ExtractsFullPathFromCommandLine_WhenImageNameIsBare()
    {
        Assert.Equal(@"C:\Program Files\Git\cmd\git.exe",
            EtwSensor.ExeOf("git.exe", "\"C:\\Program Files\\Git\\cmd\\git.exe\" status --short", "git"));
        Assert.Equal(@"C:\Go\bin\go.exe",
            EtwSensor.ExeOf("go.exe", @"C:\Go\bin\go.exe build ./...", "go"));
        Assert.Equal("bare.exe",
            EtwSensor.ExeOf("bare.exe", "bare.exe --flag", "bare"));
    }
}

public class SensorPipeTests
{
    private static string UniquePipe() => "WriteWatch.Test." + Guid.NewGuid().ToString("N");
    private static string Sid => WindowsIdentity.GetCurrent().User!.Value;
    /// <summary>Tests can't create a SYSTEM-owned pipe, so the test server is owned by this user and the client expects that.</summary>
    private static string Sd => SensorPipe.SecurityDescriptor(null, Sid);

    [Fact]
    public async Task Client_GetsTheServersAnswer_WhenTheServerIsTheExpectedProgram()
    {
        string name = UniquePipe();
        using var server = SensorPipe.CreateServer(name, Sd);
        using var cts = new CancellationTokenSource();
        var serving = Task.Run(() => SensorPipe.ServeAsync(server, req => new SensorReply
        {
            Writes = req.Command == "drain" ? new List<SensorWriteRow> { new(1, @"C:\Apps\a.exe", 0, 42) } : new(),
        }, cts.Token));

        var reply = await Task.Run(() => SensorPipe.Ask(name, new SensorRequest("drain"), Sid, 2000, out _));
        Assert.NotNull(reply);
        Assert.Equal(new SensorWriteRow(1, @"C:\Apps\a.exe", 0, 42), Assert.Single(reply!.Writes));

        // The server answers one request per connection and keeps serving.
        var second = await Task.Run(() => SensorPipe.Ask(name, new SensorRequest("hello"), Sid, 2000, out _));
        Assert.NotNull(second);
        Assert.Empty(second!.Writes);

        await StopsCleanly(serving, cts);
    }

    [Fact]
    public async Task Client_RefusesAPipeNotOwnedByTheSensor()
    {
        string name = UniquePipe();
        using var server = SensorPipe.CreateServer(name, Sd);
        using var cts = new CancellationTokenSource();
        var serving = Task.Run(() => SensorPipe.ServeAsync(server, _ => new SensorReply(), cts.Token));
        string? problem = null;
        var reply = await Task.Run(() => SensorPipe.Ask(name, new SensorRequest("drain"), SensorPipe.SystemSid, 2000, out problem));
        Assert.Null(reply);
        Assert.StartsWith("The sensor pipe was not created by the Write Watch sensor (owner " + Sid, problem);
        await StopsCleanly(serving, cts);
    }

    /// <summary>Cancelling ends the server loop promptly, either by finishing or as cancelled, never with an error.</summary>
    private static async Task StopsCleanly(Task serving, CancellationTokenSource cts)
    {
        cts.Cancel();
        var done = await Task.WhenAny(serving, Task.Delay(5000));
        Assert.Same(serving, done);
        Assert.False(serving.IsFaulted, serving.Exception?.ToString());
    }

    [Fact]
    public void Client_SaysWhenNoSensorIsRunning()
    {
        var reply = SensorPipe.Ask(UniquePipe(), new SensorRequest("hello"), Sid, 200, out string? problem);
        Assert.Null(reply);
        Assert.Equal("The sensor is not running.", problem);
    }

    [Fact]
    public void SecondServerWithTheSameName_IsRefused()
    {
        string name = UniquePipe();
        using var first = SensorPipe.CreateServer(name, Sd);
        Assert.ThrowsAny<System.ComponentModel.Win32Exception>(() => SensorPipe.CreateServer(name, Sd));
    }

    [Fact]
    public void SecurityDescriptor_IsOwnedBySystem_AndOpenOnlyToSystemAdminsAndSignedInUsers()
    {
        Assert.Equal("O:S-1-5-18D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;IU)S:(ML;;NW;;;ME)", SensorPipe.SecurityDescriptor(SensorPipe.SystemSid, "IU"));
    }

    [Fact]
    public async Task ARequestBeyondTheFrameLimitIsRejectedBeforeDispatch()
    {
        string name = UniquePipe();
        using var server = SensorPipe.CreateServer(name, Sd);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        int calls = 0;
        var serving = SensorPipe.ServeAsync(server, _ => { Interlocked.Increment(ref calls); return new SensorReply(); }, cts.Token);
        var reply = await Task.Run(() => SensorPipe.Ask(name, new SensorRequest(new string('a', 4096)), Sid, 2000, out _));
        Assert.Null(reply);
        Assert.Equal(0, calls);
        Assert.NotNull(await Task.Run(() => SensorPipe.Ask(name, new SensorRequest("hello"), Sid, 2000, out _)));
        Assert.Equal(1, calls);
        await StopsCleanly(serving, cts);
    }

    [Fact]
    public async Task ASilentClient_IsDropped_AndTheNextOneIsServed()
    {
        string name = UniquePipe();
        using var server = SensorPipe.CreateServer(name, Sd);
        using var cts = new CancellationTokenSource();
        var errors = new List<string>();
        var serving = Task.Run(() => SensorPipe.ServeAsync(server, _ => new SensorReply(), cts.Token, e => { lock (errors) errors.Add(e); }));
        using (var silent = new System.IO.Pipes.NamedPipeClientStream(".", name, System.IO.Pipes.PipeDirection.InOut))
        {
            silent.Connect(2000); // connects and says nothing
            await Task.Delay(TimeSpan.FromSeconds(6));
        }
        var reply = await Task.Run(() => SensorPipe.Ask(name, new SensorRequest("hello"), Sid, 3000, out _));
        Assert.NotNull(reply);
        lock (errors) Assert.Contains("A client took too long and was dropped.", errors);
        await StopsCleanly(serving, cts);
    }

    [Fact]
    public async Task Reply_RoundTripsWriteOps_Extensions_Volumes_AndParents()
    {
        string name = UniquePipe();
        using var server = SensorPipe.CreateServer(name, Sd);
        using var cts = new CancellationTokenSource();
        var serving = Task.Run(() => SensorPipe.ServeAsync(server, _ => new SensorReply
        {
            Writes = new() { new(1, @"C:\Apps\a.exe", 0, 8192, 2) },
            Extensions = new() { new(@"C:\Apps\a.exe", ".wal", 8192) },
            Volumes = new() { new(@"C:\Apps\a.exe", "C:", 8192) },
            Parents = new() { new(@"C:\Apps\a.exe", "shell.exe", 8192) },
        }, cts.Token));

        var reply = await Task.Run(() => SensorPipe.Ask(name, new SensorRequest("drain"), Sid, 2000, out _));
        Assert.NotNull(reply);
        Assert.Equal(new SensorWriteRow(1, @"C:\Apps\a.exe", 0, 8192, 2), Assert.Single(reply!.Writes));
        Assert.Equal(new SensorKeyedRow(@"C:\Apps\a.exe", ".wal", 8192), Assert.Single(reply.Extensions!));
        Assert.Equal(new SensorKeyedRow(@"C:\Apps\a.exe", "C:", 8192), Assert.Single(reply.Volumes!));
        Assert.Equal(new SensorKeyedRow(@"C:\Apps\a.exe", "shell.exe", 8192), Assert.Single(reply.Parents!));
        await StopsCleanly(serving, cts);
    }
}

public class CounterSourceTests
{
    [Fact]
    public void CountsThisProcessesWrites_FromItsOwnCounter()
    {
        using var dir = new TempDir();
        using var source = new CounterSource(DateTime.UtcNow);
        source.Collect(DateTime.UtcNow); // starting point
        const int size = 32 * 1024 * 1024;
        var path = Path.Combine(dir.Path, "blob.bin");
        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.WriteThrough))
        {
            var chunk = new byte[1 << 20];
            for (int i = 0; i < size / chunk.Length; i++) fs.Write(chunk);
        }
        var batch = source.Collect(DateTime.UtcNow);
        string self = Process.GetCurrentProcess().MainModule!.FileName;
        var mine = batch.Writes.Where(w => string.Equals(w.Exe, self, StringComparison.OrdinalIgnoreCase)).Sum(w => w.Bytes);
        Assert.InRange(mine, size, size + 16L * 1024 * 1024);
        Assert.All(batch.Writes, w => Assert.Equal(-1, w.Disk)); // the counters can't say which drive
    }

    [Fact]
    public void Rebaseline_DropsWhatWasWrittenBefore()
    {
        using var dir = new TempDir();
        using var source = new CounterSource(DateTime.UtcNow);
        source.Collect(DateTime.UtcNow);
        File.WriteAllBytes(Path.Combine(dir.Path, "a.bin"), new byte[8 * 1024 * 1024]);
        source.Rebaseline();
        var batch = source.Collect(DateTime.UtcNow);
        string self = Process.GetCurrentProcess().MainModule!.FileName;
        Assert.DoesNotContain(batch.Writes, w => string.Equals(w.Exe, self, StringComparison.OrdinalIgnoreCase) && w.Bytes >= 8 * 1024 * 1024);
    }
}

public class EtwSensorTests
{
    /// <summary>
    /// Checks the kernel-session code up to the point Windows asks for administrator rights. Tests never run elevated
    /// on the owner's PC (project rule), so a real session is never started here.
    /// </summary>
    [Fact]
    public void WithoutAdministratorRights_WindowsRefusesTheKernelSession()
    {
        if (EtwSensor.IsElevated()) return; // never start a real kernel session from the tests
        using var sensor = new EtwSensor(new WriteAttributor(_ => null, TimeSpan.FromMinutes(1), 10));
        Assert.Throws<UnauthorizedAccessException>(() => sensor.Start());
        Assert.False(sensor.IsRunning);
    }

    [Fact]
    public void SensorMode_NotAsSystem_StopsWithAnExplanation()
    {
        if (SensorHost.IsSystem()) return;
        string? said = null;
        Assert.Equal(2, SensorHost.Run(CancellationToken.None, m => said = m));
        Assert.Contains("only as SYSTEM", said);
    }
}

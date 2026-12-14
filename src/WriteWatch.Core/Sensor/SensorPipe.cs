using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace WriteWatch.Core.Sensor;

/// <summary>A request to the sensor: "hello" (is it running), "drain" (the writes counted since the last drain) or "health" (SSD health logs).</summary>
public sealed record SensorRequest(string Command);

public sealed record SensorWriteRow(long Minute, string Exe, int Disk, long Bytes, long WriteOps = 0);
public sealed record SensorFolderRow(string Exe, string Folder, long Bytes);
public sealed record SensorKeyedRow(string Exe, string Key, long Bytes);

/// <summary>The sensor's answer. <see cref="Error"/> is set when the sensor is running but its measurement isn't.</summary>
public sealed record SensorReply
{
    public int Protocol { get; init; } = SensorPipe.ProtocolVersion;
    public string? Error { get; init; }
    public DateTime StartedUtc { get; init; }
    public long EventsLost { get; init; }
    public List<SensorWriteRow> Writes { get; init; } = new();
    public List<SensorFolderRow> Folders { get; init; } = new();
    public List<SensorKeyedRow> Extensions { get; init; } = new();
    public List<SensorKeyedRow> Volumes { get; init; } = new();
    public List<SensorKeyedRow> Parents { get; init; } = new();
    public List<DriveHealth> Health { get; init; } = new();
    public List<string> HealthErrors { get; init; } = new();
}

/// <summary>
/// The local pipe between the sensor (running as SYSTEM) and the app. The sensor only answers questions; it accepts
/// no commands that change anything. The pipe refuses other PCs, is open only to signed-in (interactive) users and to
/// SYSTEM and administrators, is owned by SYSTEM, and is labeled so ordinary (not elevated) apps can connect.
/// </summary>
public static class SensorPipe
{
    public const int ProtocolVersion = 1;
    /// <summary>The one sensor pipe on this PC.</summary>
    public const string Name = "WriteWatch.Sensor";
    /// <summary>The sensor runs as SYSTEM; the app expects this exact owner.</summary>
    public const string SystemSid = "S-1-5-18";
    private const int MaxRequestBytes = 4096;
    private const int MaxReplyBytes = 64 * 1024 * 1024;
    /// <summary>How long one client may take to send its request and take the answer, so no client can hold the pipe.</summary>
    private static readonly TimeSpan ConnectionLimit = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions Json = new();

    /// <summary>
    /// The pipe's security: full access for SYSTEM and administrators, read and write for <paramref name="clientSid"/>
    /// ("IU", signed-in users, for the real sensor), medium integrity label (no write-up), and the given owner.
    /// </summary>
    public static string SecurityDescriptor(string? ownerSid, string clientSid) =>
        (ownerSid is null ? "" : $"O:{ownerSid}") + $"D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;{clientSid})S:(ML;;NW;;;ME)";

    /// <summary>Creates the server end. Fails if a pipe of that name already exists (nobody can take its place first).</summary>
    public static NamedPipeServerStream CreateServer(string pipeName, string securityDescriptor)
    {
        if (!Native.ConvertStringSecurityDescriptorToSecurityDescriptorW(securityDescriptor, 1, out IntPtr sd, out _))
            throw Native.LastError("Could not build the sensor pipe's security descriptor");
        try
        {
            var sa = new Native.SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<Native.SECURITY_ATTRIBUTES>(), lpSecurityDescriptor = sd };
            var handle = Native.CreateNamedPipeW(@"\\.\pipe\" + pipeName,
                Native.PIPE_ACCESS_DUPLEX | Native.FILE_FLAG_FIRST_PIPE_INSTANCE | Native.FILE_FLAG_OVERLAPPED,
                Native.PIPE_TYPE_BYTE | Native.PIPE_READMODE_BYTE | Native.PIPE_WAIT | Native.PIPE_REJECT_REMOTE_CLIENTS,
                1, 65536, 65536, 0, ref sa);
            if (handle.IsInvalid) throw Native.LastError($"Could not create the sensor pipe {pipeName}");
            return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle);
        }
        finally { Native.LocalFree(sd); }
    }

    /// <summary>
    /// Answers one request per connection until cancelled. A client that is slow, silent or goes away is dropped after
    /// <see cref="ConnectionLimit"/> and the next one is served; <paramref name="onError"/> hears about it.
    /// </summary>
    public static async Task ServeAsync(NamedPipeServerStream server, Func<SensorRequest, SensorReply> handler, CancellationToken ct, Action<string>? onError = null)
    {
        while (!ct.IsCancellationRequested)
        {
            await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(ConnectionLimit);
            try
            {
                string? line = await ReadLineAsync(server, MaxRequestBytes, limit.Token).ConfigureAwait(false);
                if (line is null) continue; // the client closed without asking anything (the finally still resets the pipe)
                SensorRequest? req = null;
                try { req = JsonSerializer.Deserialize<SensorRequest>(line, Json); }
                catch (JsonException) { } // answered below as an unreadable request
                SensorReply reply = req is null ? new SensorReply { Error = "Unreadable request." } : handler(req);
                byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(reply, Json) + "\n");
                await server.WriteAsync(bytes, limit.Token).ConfigureAwait(false);
                await server.FlushAsync(limit.Token).ConfigureAwait(false);
                // The client reads the whole answer (it ends with a line break) before closing; waiting for it to close
                // means the answer was taken, and is bounded by the same limit.
                var one = new byte[1];
                await server.ReadAsync(one, limit.Token).ConfigureAwait(false);
            }
            catch (Exception) when (ct.IsCancellationRequested) { } // stopping: the loop ends below
            catch (OperationCanceledException) { onError?.Invoke("A client took too long and was dropped."); }
            catch (Exception e) { onError?.Invoke($"A request failed ({e.GetType().Name}): {e.Message}"); }
            finally
            {
                // Always reset the pipe for the next client, even when this one broke the connection.
                try { server.Disconnect(); } catch (InvalidOperationException) { } catch (IOException) { }
            }
        }
    }

    /// <summary>
    /// Asks the sensor one question. Returns null when no sensor is running, or when the pipe isn't owned by
    /// <paramref name="expectedOwnerSid"/> (so another program put it there); <paramref name="problem"/> then says which.
    /// </summary>
    public static SensorReply? Ask(string pipeName, SensorRequest request, string expectedOwnerSid, int timeoutMs, out string? problem)
    {
        problem = null;
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try { client.Connect(timeoutMs); }
        catch (TimeoutException) { problem = "The sensor is not running."; return null; }
        catch (IOException e) { problem = "The sensor could not be reached: " + e.Message; return null; }
        catch (UnauthorizedAccessException) { problem = "The sensor pipe refused this user."; return null; }

        string? owner;
        try { owner = client.GetAccessControl().GetOwner(typeof(SecurityIdentifier))?.Value; }
        catch (Exception e) when (e is UnauthorizedAccessException or InvalidOperationException or IOException) { owner = null; }
        bool trusted = owner is not null && owner == expectedOwnerSid;
        if (!trusted)
        {
            problem = $"The sensor pipe was not created by the {Product.Name} sensor (owner {owner ?? "unknown"}), so its numbers are not used.";
            return null;
        }

        try
        {
            // A sensor that stops answering must not hold up the app: the whole exchange has a time limit.
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(Math.Max(timeoutMs, 10_000)));
            byte[] req = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request, Json) + "\n");
            client.WriteAsync(req, cts.Token).AsTask().GetAwaiter().GetResult();
            client.FlushAsync(cts.Token).GetAwaiter().GetResult();
            string? line = ReadLineAsync(client, MaxReplyBytes, cts.Token).GetAwaiter().GetResult();
            if (line is null) { problem = "The sensor closed the connection without answering."; return null; }
            var reply = JsonSerializer.Deserialize<SensorReply>(line, Json);
            if (reply is null) { problem = "The sensor's answer was empty."; return null; }
            if (reply.Protocol != ProtocolVersion) { problem = $"The sensor speaks version {reply.Protocol}; this app needs {ProtocolVersion}. Run setup again so both are the same version."; return null; }
            return reply;
        }
        catch (Exception e) when (e is IOException or JsonException or OperationCanceledException or InvalidOperationException)
        {
            problem = "The sensor's answer could not be read: " + e.Message;
            return null;
        }
    }

    private static async Task<string?> ReadLineAsync(Stream s, int max, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var one = new byte[8192];
        while (true)
        {
            int n = await s.ReadAsync(one, ct).ConfigureAwait(false);
            if (n == 0) return buffer.Length == 0 ? null : throw new IOException("Incomplete message.");
            int nl = Array.IndexOf(one, (byte)'\n', 0, n);
            int length = nl >= 0 ? nl : n;
            if (buffer.Length + length > max) throw new IOException("Message too long.");
            buffer.Write(one, 0, length);
            if (nl >= 0) return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
    }
}

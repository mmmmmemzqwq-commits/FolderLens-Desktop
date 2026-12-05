using System.Buffers.Binary;
using FolderLens;

static void Check(bool value, string reason)
{
    if (!value) throw new Exception(reason);
}

static void Reject(Action action, string reason)
{
    try { action(); } catch (InvalidDataException) { return; }
    throw new Exception(reason);
}

var rows = new[] { new DesktopEtwCounter(42, 123, 0, ulong.MaxValue), new DesktopEtwCounter(76, 124, 19, 9) };
byte[] frame = DesktopEtwProtocol.Encode(new(DesktopEtwStatus.Ready, rows));
Check(frame.Length == 68, "fixed header and exactly 28 bytes per row");
using (var stream = new MemoryStream(frame))
{
    var read = await DesktopEtwProtocol.ReadAsync(stream, default);
    Check(read is not null && read.Status == DesktopEtwStatus.Ready && rows.SequenceEqual(read.Rows), "exact counter round trip");
    Check(await DesktopEtwProtocol.ReadAsync(stream, default) is null, "clean EOF");
}

static void RejectFrame(byte[] bytes, string reason)
{
    using var stream = new MemoryStream(bytes);
    Reject(() => DesktopEtwProtocol.ReadAsync(stream, default).AsTask().GetAwaiter().GetResult(), reason);
}

var bad = frame.ToArray();
bad[7] = 1;
RejectFrame(bad, "nonzero reserved field");
bad = frame.ToArray();
bad[6] = 255;
RejectFrame(bad, "unknown status");
bad = frame.ToArray();
bad[4] = 2;
RejectFrame(bad, "wrong version");
bad = frame.ToArray();
bad[6] = (byte)DesktopEtwStatus.Waiting;
RejectFrame(bad, "non-ready status with rows");
bad = frame.ToArray();
BinaryPrimitives.WriteInt32LittleEndian(bad.AsSpan(8), int.MaxValue);
RejectFrame(bad[..12], "oversized count failed before allocation or payload");
bad = frame.ToArray();
BinaryPrimitives.WriteInt32LittleEndian(bad.AsSpan(40), 42);
RejectFrame(bad, "duplicate PIDs");
bad = frame.ToArray();
BinaryPrimitives.WriteInt64LittleEndian(bad.AsSpan(16), 0);
RejectFrame(bad, "unknown start identity");
bad = frame.ToArray();
BinaryPrimitives.WriteInt32LittleEndian(bad.AsSpan(12), 4);
RejectFrame(bad, "kernel/system PID");
RejectFrame(frame[..11], "truncated header");
RejectFrame(frame[..^1], "truncated body");
Reject(() => DesktopEtwProtocol.Encode(new(DesktopEtwStatus.Ready, Enumerable.Repeat(rows[0], 2049).ToArray())), "writer oversized count");
Reject(() => DesktopEtwProtocol.Encode(new(DesktopEtwStatus.Cancelled, [])), "local-only status went on wire");
Reject(() => DesktopEtwProtocol.Encode(new(DesktopEtwStatus.UntrustedLocation, [])), "local-only preflight denial went on helper pipe");
Check(DesktopEtwProtocol.Encode(new(DesktopEtwStatus.Interrupted, [])).Length == 12, "continuity signal, no row");
Console.WriteLine("PASS bounded, versioned, fail-closed PID/start/up/down pipe framing (no privileges or live ETW).");

if (OperatingSystem.IsWindows())
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    string name = DesktopEtwPipe.PipeName(Guid.NewGuid());
    using var server = DesktopEtwPipe.CreateServer(name);
    try { using var duplicate = DesktopEtwPipe.CreateServer(name); throw new Exception("second pipe server accepted"); }
    catch (System.ComponentModel.Win32Exception) { }
    using var client = DesktopEtwPipe.CreateClient(name);
    var listener = server.WaitForConnectionAsync(timeout.Token);
    await client.ConnectAsync(timeout.Token);
    await listener;
    Check(DesktopEtwPipe.IsPeer(server.SafePipeHandle, Environment.ProcessId, serverSide: true), "actual client PID");
    Check(DesktopEtwPipe.IsPeer(client.SafePipeHandle, Environment.ProcessId, serverSide: false), "actual server PID");
    Check(!DesktopEtwPipe.IsPeer(client.SafePipeHandle, Environment.ProcessId + 1, serverSide: false), "wrong server PID rejected");
    Check(!server.CanWrite && !client.CanRead && DesktopEtwPipe.IsConnected(client.SafePipeHandle), "one-way pipe");
    await client.WriteAsync(frame, timeout.Token);
    Check((await DesktopEtwProtocol.ReadAsync(server, timeout.Token))?.Rows.Length == 2, "real one-way framing");
    server.Dispose();
    while (DesktopEtwPipe.IsConnected(client.SafePipeHandle)) await Task.Delay(10, timeout.Token);
    Console.WriteLine("PASS Windows current-user one-way pipe, first instance, actual peer PID, disconnected writer (no UAC or ETW).");
}

if (OperatingSystem.IsWindows())
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
    string name = DesktopEtwPipe.PipeName(Guid.NewGuid());
    using var server = DesktopEtwPipe.CreateServer(name);
    using var client = DesktopEtwPipe.CreateClient(name);
    var listener = server.WaitForConnectionAsync(timeout.Token);
    await client.ConnectAsync(timeout.Token);
    await listener;
    int samples = 0;
    var publisher = DesktopEtwPipe.PublishAsync(client, static () => true,
        _ => { Interlocked.Increment(ref samples); return new(DesktopEtwStatus.Waiting, []); }, TimeSpan.FromMinutes(1));
    Check((await DesktopEtwProtocol.ReadAsync(server, timeout.Token))?.Status == DesktopEtwStatus.Waiting,
        "publisher delivered its first sample");
    server.Dispose();
    await publisher.WaitAsync(TimeSpan.FromSeconds(2), timeout.Token);
    Check(samples == 1, "publisher exited on disconnect without waiting for its next one-minute sample");
    Console.WriteLine("PASS helper publication lifetime on pipe closure; no additional sample, UAC or ETW.");
}

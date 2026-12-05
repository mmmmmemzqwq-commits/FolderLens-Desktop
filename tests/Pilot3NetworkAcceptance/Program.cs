using System.Text.Json;
using FolderLens;

const string viewA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", viewB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
if (args is ["--machine-readonly"])
{
    using var live = new DesktopNetworkSession();
    var first = await Call(live, "start", new { viewId = viewA });
    await Task.Delay(1_050);
    var next = await Call(live, "sample", new { viewId = viewA });
    static string RateState(JsonElement value) => value.ValueKind == JsonValueKind.Null ? "unknown"
        : value.GetDouble() == 0 ? "zero" : "measured";
    Console.WriteLine($"machine only: first up={RateState(first.GetProperty("upBps"))}, down={RateState(first.GetProperty("downBps"))}; "
        + $"next up={RateState(next.GetProperty("upBps"))}, down={RateState(next.GetProperty("downBps"))}, "
        + $"process mode={next.GetProperty("mode").GetString()}");
    Assert((await Call(live, "stop", new { viewId = viewA })).GetProperty("stopped").GetBoolean(), "production feed stopped");
    return;
}

double clock = 0;
ulong up = 14, down = 20;
bool machineOk = true, appsOk = true, rowVisible = true, mayOpen = true;
long start = 123;
int made = 0, closed = 0, verified = 0, opened = 0;
string? copied = null;
var folder = new ContentsFolder(@"C:\synthetic-program-location", new(1, default));
using var session = new DesktopNetworkSession(
    () =>
    {
        Interlocked.Increment(ref made);
        var meter = new NetworkMeter(() => clock,
            _ => new(machineOk ? [new(7, up, down)] : [], "合成网卡样本", machineOk),
            _ => new AppTrafficReading(
                appsOk && rowVisible ? [new(137, start, "test-process.exe", 100, 20) { EstablishedTcpConnections = 3 }] : [],
                appsOk ? "合成 TCP 视图" : "无法完整读取 TCP 连接表（Windows 5）。", false)
            { Mode = appsOk ? AppNetworkMode.TcpConnections : AppNetworkMode.Unavailable });
        return new DesktopNetworkFeed(meter.Read, () => { meter.Dispose(); Interlocked.Increment(ref closed); });
    },
    (row, _) =>
    {
        Interlocked.Increment(ref verified);
        Assert(row.Pid == 137 && row.StartKey == start && row.Name == "test-process.exe", "backend uses verified row identity");
        if (!mayOpen) throw new UnauthorizedAccessException();
        return folder;
    },
    (target, _) => { Assert(target == folder, "opens only the checked folder"); Interlocked.Increment(ref opened); },
    (text, _) => copied = text);

var snapshot = await Call(session, "start", new { viewId = viewA });
Assert(snapshot.GetProperty("upBps").ValueKind == JsonValueKind.Null, "initial baseline not zero");
Assert(snapshot.GetProperty("mode").GetString() == "tcp", "TCP label");
var row = snapshot.GetProperty("rows")[0];
var id = row.GetProperty("id").GetString()!;
Assert(id.Length == 32 && !id.Contains("test-process"), "row id is opaque");
Assert(row.GetProperty("tcpConnections").GetInt32() == 3 && row.GetProperty("upBps").ValueKind == JsonValueKind.Null
    && row.GetProperty("downBps").ValueKind == JsonValueKind.Null, "TCP count never means speed");
Assert(row.GetProperty("trend").EnumerateArray().All(p => p.GetProperty("upBps").ValueKind == JsonValueKind.Null), "TCP cannot publish trends");

clock = 1;
snapshot = await Call(session, "sample", new { viewId = viewA });
Assert(snapshot.GetProperty("upBps").GetDouble() == 0 && snapshot.GetProperty("downBps").GetDouble() == 0, "zero remains known");
Assert(snapshot.GetProperty("rows")[0].GetProperty("id").GetString() == id, "live identity stable across samples");
clock = 2; machineOk = false; appsOk = false;
snapshot = await Call(session, "sample", new { viewId = viewA });
Assert(snapshot.GetProperty("mode").GetString() == "unavailable" &&
    snapshot.GetProperty("appsNote").GetString()!.Contains("Windows 5") && snapshot.GetProperty("rows").GetArrayLength() == 0,
    "list failure is not a successful empty list");
Assert(snapshot.GetProperty("machineTrend")[0].GetProperty("upBps").ValueKind == JsonValueKind.Null &&
    snapshot.GetProperty("machineTrend")[1].GetProperty("upBps").GetDouble() == 0 &&
    snapshot.GetProperty("machineTrend")[2].GetProperty("upBps").ValueKind == JsonValueKind.Null, "retain both isolated zero and gap");
await Reject<InvalidOperationException>(() => Call(session, "copy", new { viewId = viewA, id, field = "pid" }));

clock = 3; machineOk = appsOk = true;
snapshot = await Call(session, "sample", new { viewId = viewA });
Assert(snapshot.GetProperty("upBps").ValueKind == JsonValueKind.Null, "metric needs a new baseline after an outage");
var activeId = snapshot.GetProperty("rows")[0].GetProperty("id").GetString()!;
Assert(activeId != id, "disappeared row token is revoked rather than reused");
await Reject<ArgumentException>(() => Call(session, "inspect", new { viewId = viewA, id = activeId, pid = 137 }));
await Reject<ArgumentException>(() => Call(session, "openFolder", new { viewId = viewA, id = activeId, path = @"C:\untrusted" }));
await Reject<InvalidOperationException>(() => Call(session, "openFolder", new { viewId = viewA, id = activeId }));
Assert(verified == 0 && opened == 0, "unverified folders cannot launch");
mayOpen = false;
Assert(!(await Call(session, "inspect", new { viewId = viewA, id = activeId })).GetProperty("canOpen").GetBoolean(),
    "do not expose open for an inaccessible directory");
mayOpen = true;
Assert((await Call(session, "inspect", new { viewId = viewA, id = activeId })).GetProperty("canOpen").GetBoolean(),
    "verified folder enables action");
mayOpen = false;
Assert(!(await Call(session, "openFolder", new { viewId = viewA, id = activeId })).GetProperty("opened").GetBoolean() && opened == 0,
    "folder is reverified immediately before shell action; access may change");
mayOpen = true;
await Call(session, "inspect", new { viewId = viewA, id = activeId });
Assert((await Call(session, "openFolder", new { viewId = viewA, id = activeId })).GetProperty("opened").GetBoolean() && opened == 1,
    "explicit checked action reaches folder-only shell boundary");
foreach (var (field, value) in new[] { ("name", "test-process.exe"), ("pid", "137"),
    ("summary", "test-process.exe（PID 137） · 上传 未知 · 下载 未知 · 已建立 TCP 连接 3 个") })
{
    Assert((await Call(session, "copy", new { viewId = viewA, id = activeId, field })).GetProperty("copied").GetBoolean() &&
        copied == value, "copy receives the selected row field");
}

clock = 4; down += 128;
snapshot = await Call(session, "sample", new { viewId = viewA });
Assert(snapshot.GetProperty("downBps").GetDouble() == 128, "measured delta after two comparable readings");
clock = 70;
snapshot = await Call(session, "sample", new { viewId = viewA });
Assert(snapshot.GetProperty("machineTrend").GetArrayLength() == 1 && snapshot.GetProperty("downBps").ValueKind == JsonValueKind.Null,
    "does not interpolate long gaps or retain more than 60 seconds");

start++;
snapshot = await Call(session, "sample", new { viewId = viewA });
Assert(snapshot.GetProperty("rows")[0].GetProperty("id").GetString() != activeId, "reused PID with new start gets new token");
await Reject<InvalidOperationException>(() => Call(session, "copy", new { viewId = viewA, id = activeId, field = "pid" }));
rowVisible = false;
snapshot = await Call(session, "sample", new { viewId = viewA });
Assert(snapshot.GetProperty("mode").GetString() == "tcp" && snapshot.GetProperty("rows").GetArrayLength() == 0, "successful empty list remains TCP");

Assert((await Call(session, "stop", new { viewId = viewA })).GetProperty("stopped").GetBoolean() && closed == 1,
    "pause drains and releases sampling source");
await Reject<InvalidOperationException>(() => Call(session, "sample", new { viewId = viewA }));
rowVisible = true;
clock = 71;
snapshot = await Call(session, "start", new { viewId = viewB });
Assert(made == 2 && snapshot.GetProperty("downBps").ValueKind == JsonValueKind.Null &&
    snapshot.GetProperty("machineTrend").GetArrayLength() == 1, "resume is a new observation and shows no old rate");
Assert(!(await Call(session, "stop", new { viewId = viewA })).GetProperty("stopped").GetBoolean(),
    "old stop does not stop current view");
await Call(session, "sample", new { viewId = viewB });
session.InvalidateView();
await Reject<InvalidOperationException>(() => Call(session, "sample", new { viewId = viewB }));
await Until(() => closed == 2);

using var duringRead = new ManualResetEventSlim();
using var unblockRead = new ManualResetEventSlim();
int slowClosed = 0;
using var slow = new DesktopNetworkSession(
    () => new DesktopNetworkFeed(_ =>
    {
        duringRead.Set();
        Assert(unblockRead.Wait(TimeSpan.FromSeconds(10)), "fixture allows blocked worker to exit");
        return new(null, null, [], [], "合成", "合成");
    }, () => Interlocked.Increment(ref slowClosed)),
    (_, _) => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException(),
    (_, _) => throw new InvalidOperationException());
var slowStart = Call(slow, "start", new { viewId = viewA });
Assert(duringRead.Wait(TimeSpan.FromSeconds(5)), "worker is running");
var stop = Call(slow, "stop", new { viewId = viewA });
Assert(!stop.IsCompleted && slowClosed == 0, "do not close a source mid-read");
unblockRead.Set();
await Reject<OperationCanceledException>(() => slowStart);
Assert((await stop).GetProperty("stopped").GetBoolean() && slowClosed == 1, "departing view drops old completion and closes once");
using var insideCopy = new ManualResetEventSlim();
using var finishCopy = new ManualResetEventSlim();
using var copySession = new DesktopNetworkSession(
    () => new DesktopNetworkFeed(_ => new NetworkView(null, null, [],
        [new AppNetworkRow(137, 1, "test-process.exe", null, null, [])], "合成", "合成")
    { AppsMode = AppNetworkMode.TcpConnections }, () => { }),
    (_, _) => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException(),
    (_, _) =>
    {
        insideCopy.Set();
        Assert(finishCopy.Wait(TimeSpan.FromSeconds(10)), "fixture allows dispatched copy to settle");
    });
var copyFrame = await Call(copySession, "start", new { viewId = viewA });
var copyId = copyFrame.GetProperty("rows")[0].GetProperty("id").GetString()!;
var lateCopy = Call(copySession, "copy", new { viewId = viewA, id = copyId, field = "name" });
Assert(insideCopy.Wait(TimeSpan.FromSeconds(5)), "clipboard worker is running");
var stoppedCopy = Call(copySession, "stop", new { viewId = viewA });
finishCopy.Set();
await Reject<OperationCanceledException>(() => lateCopy);
Assert((await stoppedCopy).GetProperty("stopped").GetBoolean(), "leaving drops the old action result");

Console.WriteLine("PASS: network sampling, TCP-only, bounds, stale rows, action checks, pause/resume and in-flight cleanup.");

static async Task Until(Func<bool> predicate)
{
    for (int i = 0; i < 100 && !predicate(); i++) await Task.Delay(10);
    Assert(predicate(), "deferred cleanup completed");
}
static void Assert(bool condition, string failure)
{
    if (!condition) throw new Exception(failure);
}
static async Task Reject<T>(Func<Task<JsonElement>> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}");
}
static async Task<JsonElement> Call(DesktopNetworkSession session, string op, object args) =>
    JsonSerializer.SerializeToElement(await session.ExecuteAsync("network." + op, JsonSerializer.SerializeToElement(args), default),
        new JsonSerializerOptions(JsonSerializerDefaults.Web));

using System.Text.Json;
using FolderLens;

int samples = 0, opens = 0, closes = 0, checks = 0;
bool traffic = false, holdLaunch = false, untrustedLocation = false;
var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
using var session = new DesktopNetworkSession(() => new DesktopNetworkFeed(_ =>
{
    ++samples;
    return new(12, 14, [new(0, 12, 14)],
        [new AppNetworkRow(773, 19, "Fixture", 2, 6, []) {
            SessionUpBytes = 9007199254740993, SessionDownBytes = 1,
            ObservedSince = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)
        }], "合计", "夹具")
    {
        AppsMode = traffic ? AppNetworkMode.Traffic : AppNetworkMode.TcpConnections,
        CanRequestElevation = !traffic,
        Adapters = [new(10, "共享名", false, 4, 5, [new(0, 4, 5)]),
            new(11, "共享名", true, 8, 9, [new(0, 8, 9)])]
    };
}, () => ++closes)
{
    PreflightInstall = _ => { ++checks; return DesktopEtwStatus.Ready; },
    EnableRates = async token =>
    {
        ++opens;
        if (untrustedLocation)
            return new(NetworkRateState.UntrustedLocation, DesktopEtwHelper.StatusMessage(DesktopEtwStatus.UntrustedLocation));
        if (!holdLaunch) return new(NetworkRateState.Cancelled, "已取消测试确认。");
        entered.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
        throw new InvalidOperationException("Fixture wait was not cancelled.");
    }
}, (_, _) => default, (_, _) => { }, (_, _) => { });

string viewId = Guid.NewGuid().ToString("N");
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
var first = await Ask("start", new { viewId });
var adapters = first.GetProperty("adapters");
string a = adapters[0].GetProperty("id").GetString()!, b = adapters[1].GetProperty("id").GetString()!;
Check(first.GetProperty("canRequestElevation").GetBoolean() && !first.TryGetProperty("elevationReason", out _) &&
    a != b && checks == 1 && opens == 0, "start read-only check should neither elevate nor merge alias twins");
Check(first.GetProperty("rows")[0].GetProperty("sessionUpBytes").ValueKind == JsonValueKind.Null, "TCP cannot offer byte totals");
var item = first.GetProperty("rows")[0].GetProperty("id").GetString();
var switched = await Ask("adapter", new { viewId, adapterId = b });
Check(samples == 1 && checks == 1 && switched.GetProperty("upBps").GetDouble() == 8 &&
    switched.GetProperty("rows")[0].GetProperty("id").GetString() == item, "adapter is a projection of the same sample and row");
await Reject<ArgumentException>(() => Ask("adapter", new { viewId, adapterId = b, path = @"C:\ignored" }));
await Reject<InvalidOperationException>(() => Ask("adapter", new { viewId, adapterId = Guid.NewGuid().ToString("N") }));
var back = await Ask("adapter", new { viewId, adapterId = (string?)null });
Check(back.GetProperty("upBps").GetDouble() == 12, "all-adapter projection");

await Reject<ArgumentException>(() => Ask("prepareRates", new { viewId, executable = "ignored" }));
string auth = (await Ask("prepareRates", new { viewId })).GetProperty("token").GetString()!;
Check(opens == 0, "prepare does not elevate");
var launched = await Ask("enableRates", new { viewId, token = auth });
Check(opens == 1 && launched.GetProperty("state").GetString() == "cancelled", "cancellation must be honest");
var replay = await Ask("enableRates", new { viewId, token = auth });
Check(opens == 1 && replay.GetProperty("state").GetString() == "unavailable", "authorization is single-use");
Check(!replay.TryGetProperty("reason", out _) && !launched.TryGetProperty("reason", out _), "replay or cancellation falsely blamed install location");

untrustedLocation = true;
auth = (await Ask("prepareRates", new { viewId })).GetProperty("token").GetString()!;
Check(opens == 1 && checks == 1, "preparing again cannot launch or probe the helper independently");
var restricted = await Ask("enableRates", new { viewId, token = auth });
Check(opens == 2 && restricted.GetProperty("state").GetString() == "unavailable" &&
    restricted.GetProperty("reason").GetString() == "untrustedLocation" &&
    restricted.GetProperty("message").GetString()!.Contains("未请求管理员授权"), "location rejection must be typed and honest");
var restrictedSample = await Ask("sample", new { viewId });
Check(restrictedSample.GetProperty("mode").GetString() == "tcp" &&
    restrictedSample.GetProperty("elevationReason").GetString() == "untrustedLocation" &&
    !restrictedSample.GetProperty("canRequestElevation").GetBoolean() && checks == 1,
    "a later launch-time location refusal is sticky in TCP without another preflight");
Check((await Ask("prepareRates", new { viewId })).GetProperty("token").ValueKind == JsonValueKind.Null && opens == 2,
    "the later location refusal prevents new consent in this view");
untrustedLocation = false;

traffic = true;
var sample = await Ask("sample", new { viewId });
Check(sample.GetProperty("rows")[0].GetProperty("sessionUpBytes").GetString() == "9007199254740993" &&
    !sample.GetProperty("canRequestElevation").GetBoolean() && !sample.TryGetProperty("elevationReason", out _),
    "exact bytes and no privilege request or location reason while healthy");
traffic = false;
string retiredView = viewId;
viewId = Guid.NewGuid().ToString("N");
Check((await Ask("start", new { viewId })).GetProperty("canRequestElevation").GetBoolean() && checks == 2 && closes == 1,
    "the new view rechecks location independently and the former feed drains");
auth = (await Ask("prepareRates", new { viewId })).GetProperty("token").GetString()!;
holdLaunch = true;
var pending = Ask("enableRates", new { viewId, token = auth });
await entered.Task.WaitAsync(timeout.Token);
var stopped = Ask("stop", new { viewId });
await Reject<OperationCanceledException>(() => pending);
Check((await stopped).GetProperty("stopped").GetBoolean() && closes == 2, "retirement cancels the pending helper request and drains the feed");
await Reject<InvalidOperationException>(() => Ask("adapter", new { viewId, adapterId = a }));
await Reject<InvalidOperationException>(() => Ask("adapter", new { viewId = retiredView, adapterId = a }));
Console.WriteLine("PASS: opaque adapters; no resampling; exact totals; one-use consent; cancelled elevation; typed location fallback; immediate view cancellation and drained feed.");
await InstallPreflight.VerifyAsync(timeout.Token);

async Task<JsonElement> Ask(string op, object args) => JsonSerializer.SerializeToElement(
    await session.ExecuteAsync("network." + op, JsonSerializer.SerializeToElement(args), timeout.Token),
    new JsonSerializerOptions(JsonSerializerDefaults.Web));
static void Check(bool value, string message)
{
    if (!value) throw new InvalidOperationException(message);
}
static async Task Reject<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name);
}

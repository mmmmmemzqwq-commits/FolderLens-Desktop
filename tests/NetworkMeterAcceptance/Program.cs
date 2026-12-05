using FolderLens;

MachineFixtures();
ApplicationFixtures();
Filtering();
var live = NetworkMeterMachineSource.Read(default);
Check(live.Rows.Count <= NetworkMeter.MaxMachineInterfaces &&
    live.Rows.All(x => x.InterfaceKey != 0 && x.Name is { Length: > 0 and <= 120 }), "native rows out of bounds");
Console.WriteLine($"PASS: GetIfTable2Ex read-only smoke, available={live.Available}, active={live.Rows.Count}, virtual={live.Rows.Count(x => x.IsVirtual)}.");

static void MachineFixtures()
{
    double clock = 0;
    ulong high = ulong.MaxValue - 500;
    const ulong external = ulong.MaxValue - 9;
    var active = new MachineTrafficCounter(7, high, high) { Name = "Duplicate alias" };
    var virtualAdapter = new MachineTrafficCounter(external, high, high) { Name = "Duplicate alias", IsVirtual = true };
    bool tableAvailable = true;
    MachineTrafficCounter[] current = [active, virtualAdapter];
    int reads = 0;
    using var meter = new NetworkMeter(() => clock,
        _ => new(current, "synthetic table", tableAvailable),
        _ => { reads++; return new([], "synthetic TCP", false) { Mode = AppNetworkMode.TcpConnections }; });

    var first = meter.Read(default);
    Check(first.UpBps is null && first.Adapters.Count == 2 &&
        first.Adapters.Select(x => x.InterfaceKey).SequenceEqual([7UL, external]) &&
        first.Adapters.All(x => x.UpBps is null && x.Trend.Single().UpBps is null),
        "duplicate names are distinct LUIDs and independent cold chart points");
    clock = 1;
    active = active with { Uploaded = high + 9, Downloaded = high + 3 };
    virtualAdapter = virtualAdapter with { Uploaded = high + 10, Downloaded = high + 12 };
    current = [virtualAdapter, active];
    var next = meter.Read(default);
    Check(next is { UpBps: 19, DownBps: 15 } && Adapter(next, 7) is { UpBps: 9, DownBps: 3 } &&
        Adapter(next, external) is { UpBps: 10, DownBps: 12, IsVirtual: true } &&
        next.Adapters.All(x => x.Trend.Count == 2) && first.Adapters.All(x => x.Trend.Count == 1) && reads == 2,
        "exact unsigned deltas, parallel timelines and one unchanged app sample per call");
    // Removing one adapter cuts the aggregate but must not cut another adapter.
    clock = 2;
    virtualAdapter = virtualAdapter with { Downloaded = high + 77 };
    current = [virtualAdapter];
    var unplugged = meter.Read(default);
    Check(unplugged.UpBps is null && unplugged.DownBps is null && unplugged.Adapters.Count == 1 &&
        Adapter(unplugged, external) is { UpBps: 0, DownBps: 65 } && reads == 3,
        "active set cut affects aggregate only; a measured idle direction stays zero");
    clock = 3;
    virtualAdapter = virtualAdapter with { Uploaded = 1, Downloaded = high + 80, Name = "Renamed alias" };
    current = [virtualAdapter];
    var reset = meter.Read(default);
    Check(reset is { UpBps: null, DownBps: 3 } &&
        Adapter(reset, external) is { UpBps: null, DownBps: 3, Name: "Renamed alias" },
        "reset/rename does not confuse directions or stable adapter identity");

    clock = 4; tableAvailable = false;
    var unavailable = meter.Read(default); // Rows were deliberately populated but flagged unavailable.
    Check(unavailable.Adapters.Count == 0 && unavailable.UpBps is null &&
        unavailable.MachineTrend[^1] is { UpBps: null, DownBps: null },
        "an unavailable table does not publish old rows or padded totals");
    clock = 5; tableAvailable = true;
    var returned = meter.Read(default);
    Check(returned.UpBps is null && returned.DownBps is null &&
        Adapter(returned, external).Trend.TakeLast(2).All(x => x.UpBps is null && x.DownBps is null),
        "recovered source uses a new baseline and explicit chart gaps");
    clock = 6; current = [virtualAdapter, virtualAdapter with { Name = "Duplicate key not just alias" }];
    var invalid = meter.Read(default);
    Check(invalid.Adapters.Count == 0 && invalid.UpBps is null && invalid.MachineNote.Contains("重复"),
        "a duplicate kernel identifier is not summed");
    clock = 7; current = [];
    Check(meter.Read(default).Adapters.Count == 0, "a complete empty table retires adapter histories");
    clock = 8; current = [virtualAdapter];
    Check(Adapter(meter.Read(default), external).Trend.Count == 1, "reconnected LUID doesn't inherit retired history");
    clock = 80;
    var gap = meter.Read(default);
    Check(gap.MachineTrend.Count == 1 && Adapter(gap, external).Trend.Single().DownBps is null,
        "long gap isn't interpolated and ages out the ring");

    // The exact aggregate can exceed one 64-bit counter; do not wrap to a small integer.
    clock = 0;
    MachineTrafficCounter[] wide = [new(11, 0, null), new(12, 0, 0)];
    using var enormous = new NetworkMeter(() => clock, _ => new(wide, "wide", true),
        _ => new([], "TCP", false));
    _ = enormous.Read(default);
    clock = 1;
    wide = [new(11, ulong.MaxValue, null), new(12, ulong.MaxValue, 20)];
    Check(enormous.Read(default) is { UpBps: > (double)ulong.MaxValue, DownBps: null },
        "aggregate must sum wide unsigned deltas and reject an unknown direction");
    // A slow process source cannot make a 4-second-old interface sample look live.
    double delayedClock = 0;
    bool slowAppSource = false;
    ulong count = 10;
    using var delayed = new NetworkMeter(() => delayedClock,
        _ => new([new(5, count, count)], "stale probe", true),
        _ => { if (slowAppSource) delayedClock += 4; return new([], "TCP", false); });
    _ = delayed.Read(default);
    delayedClock = 1; count = 15; slowAppSource = true;
    var stale = delayed.Read(default);
    Check(stale.UpBps is null && stale.Adapters.Single() is { UpBps: null, DownBps: null } &&
        stale.Adapters.Single().Trend[^1] is { AgeSeconds: 4, UpBps: 5 },
        "a delayed process source makes current machine and adapter rates unknown, without changing observed graph points");
    Console.WriteLine("PASS: LUIDs/duplicate labels, independent selector timelines, exact active aggregate, real zeros, reset/unknown/long gaps and bounded unsigned sum.");
}

static void ApplicationFixtures()
{
    var origin = new DateTimeOffset(2026, 5, 1, 8, 0, 0, TimeSpan.FromHours(8));
    double clock = 0;
    ulong initial = 9_007_199_254_740_993;
    var counter = new AppTrafficCounter(138, 819, "fixture", initial, 25) { EstablishedTcpConnections = 3 };
    AppTrafficCounter[] rows = [counter];
    bool available = true, mayElevate = false;
    AppNetworkMode mode = AppNetworkMode.Traffic;
    var observer = AppTrafficObserverState.Ready;
    using var meter = new NetworkMeter(() => clock,
        _ => new([], "none in fixture", false),
        _ => new AppTrafficReading(rows, "fixture observation", available)
        { Mode = mode, ObserverState = observer, CanRequestElevation = mayElevate }, () => origin.AddSeconds(clock));
    NetworkView Sample(double at, params AppTrafficCounter[] next)
    {
        clock = at;
        if (next.Length > 0) rows = next;
        return meter.Read(default);
    }

    var first = Sample(0).Apps.Single();
    Check(first is { UpBps: null, DownBps: null, SessionUpBytes: null, SessionDownBytes: null,
        ObservedSince.Offset: { Ticks: 0 } } && first.ObservedSince == origin.ToUniversalTime(),
        "first sample establishes UTC origin without manufacturing zero from pre-baseline bytes");
    counter = counter with { Uploaded = initial + 11, Downloaded = 26 };
    var measured = Sample(1, counter).Apps.Single();
    Check(measured is { UpBps: 11, DownBps: 1, SessionUpBytes: 11, SessionDownBytes: 1,
        EstablishedTcpConnections: 3 } && measured.ObservedSince == first.ObservedSince,
        "counter precision and stable origin");
    counter = counter with { Uploaded = ulong.MaxValue - 2, Downloaded = 28 };
    var exact = Sample(2, counter).Apps.Single();
    Check(exact.SessionUpBytes == ulong.MaxValue - 2 - initial && exact.SessionDownBytes == 3 &&
        exact.ObservedSince == first.ObservedSince, "large cumulative value must be exactly ulong, not double");

    counter = counter with { Uploaded = 1, Downloaded = 37 };
    var reset = Sample(3, counter).Apps.Single();
    Check(reset is { UpBps: null, DownBps: 9, SessionUpBytes: null, SessionDownBytes: null } &&
        reset.ObservedSince == origin.AddSeconds(3), "counter reset cuts cumulative epoch, known other rate is still real");
    counter = counter with { Uploaded = 3, Downloaded = 39 };
    var measuredReset = Sample(4, counter).Apps.Single();
    Check(measuredReset.SessionUpBytes == 2 && measuredReset.SessionDownBytes == 2 &&
        measuredReset.ObservedSince == reset.ObservedSince, "next coherent frame starts a new cumulative interval");

    var replacement = counter with { StartKey = counter.StartKey + 100, Uploaded = 765, Downloaded = 873 };
    var reused = Sample(5, replacement).Apps.Single();
    Check(reused.StartKey != counter.StartKey && reused.UpBps is null && reused.SessionUpBytes is null &&
        reused.ObservedSince == origin.AddSeconds(5) && reused.Trend.Count == 1, "PID reuse crosses no identity/interval boundary");
    Check(Sample(6, counter, replacement).Apps.Count == 0, "duplicate concurrent PID observations are ambiguous");
    Check(Sample(7, replacement).Apps.Single().SessionUpBytes is null, "ambiguous frame cuts the old baseline");

    replacement = replacement with { Uploaded = 775, Downloaded = 875 };
    var beforeInterrupt = Sample(8, replacement).Apps.Single();
    Check(beforeInterrupt.SessionUpBytes == 10 && beforeInterrupt.ObservedSince == origin.AddSeconds(7), "fresh epoch measures packets");
    observer = AppTrafficObserverState.Interrupted;
    available = false; // ETW loss/helper EOF supplies no byte authority, even with a TCP owner's row.
    var lost = Sample(9, replacement with { Uploaded = 5678, Downloaded = 12 }).Apps.Single();
    Check(lost is { UpBps: null, DownBps: null, SessionUpBytes: null, SessionDownBytes: null, ObservedSince: null },
        "unavailable or interrupted helper cannot cross prior cumulative boundary");
    available = true; // Reject inconsistent framing: the named interruption state still invalidates counters.
    Check(Sample(10, replacement).Apps.Single().ObservedSince is null, "interruption wins over contradictory availability");
    observer = AppTrafficObserverState.Ready;
    replacement = replacement with { Uploaded = 9000, Downloaded = 8000 };
    Check(Sample(11, replacement).Apps.Single() is { SessionUpBytes: null, UpBps: null }, "post-interruption first sample is not a delta");

    mode = AppNetworkMode.TcpConnections; mayElevate = true;
    var fallback = Sample(12, replacement);
    Check(fallback.CanRequestElevation && fallback.Apps.Single() is { SessionUpBytes: null, SessionDownBytes: null, ObservedSince: null },
        "TCP fallback never uses non-null injected counters as rates/cumulative");
    mode = AppNetworkMode.Traffic;
    Check(!Sample(13, replacement).CanRequestElevation, "active traffic cannot request elevation again");
    mayElevate = false;
    replacement = replacement with { Uploaded = 9005, Downloaded = 8008 };
    var afterGap = Sample(25, replacement).Apps.Single();
    Check(afterGap.SessionUpBytes is null && afterGap.UpBps is null && afterGap.ObservedSince == origin.AddSeconds(25),
        "long discontinuity forces a fresh baseline even with monotonic raw counters");

    replacement = replacement with { Uploaded = null, Downloaded = 8011 };
    Check(Sample(26, replacement).Apps.Single().SessionDownBytes is null, "unknown direction transition resets shared epoch");
    replacement = replacement with { Downloaded = 8016 };
    var onlyDown = Sample(27, replacement).Apps.Single();
    Check(onlyDown.SessionUpBytes is null && onlyDown.SessionDownBytes == 5 && onlyDown.ObservedSince == origin.AddSeconds(26),
        "only actually known direction is accumulated");
    Check(Sample(16, replacement).Apps.Single().ObservedSince == origin.AddSeconds(16), "monotonic-clock rollback invalidates old baseline");
    var hugeFrame = Enumerable.Range(0, 2049).Select(i => new AppTrafficCounter(1_000 + i, 99, "bulk", 999, 999))
        .Prepend(replacement).ToArray();
    var overLimit = Sample(17, hugeFrame);
    Check(overLimit.Apps.Count <= 2048 &&
        overLimit.Apps.All(app => app.ObservedSince is null && app.SessionUpBytes is null && app.UpBps is null),
        "over-limit payload cannot lend authority to any byte observation or duplicate owner beyond the cap");
    Check(Sample(18, replacement).Apps.Single().SessionDownBytes is null, "over-limit frame cuts the previous interval");
    Console.WriteLine("PASS: exact process session bytes/UTC, PID reuse and ambiguity, one-direction unknown or reset, clock cut, helper interruption flags and genuine TCP fallback.");
}

static void Filtering()
{
    static bool Allowed(byte flags, uint oper = 1, uint admin = 1, uint media = 1, uint type = 6,
        uint tunnel = 0, uint kind = 0, uint access = 2) =>
        NetworkMeterMachineSource.IsActiveInterface(1, oper, admin, media, type, tunnel, kind, access, flags, out _);
    Check(NetworkMeterMachineSource.IsActiveInterface(1, 1, 1, 1, 6, 0, 0, 2, 1, out bool physical) && !physical,
        "connected hardware NIC");
    Check(NetworkMeterMachineSource.IsActiveInterface(1, 1, 1, 0, 131, 1, 15, 2, 0, out bool virtualNic) && virtualNic,
        "operational virtual tunnel with no physical cable state");
    Check(!Allowed(0, media: 2) && !Allowed(1, media: 0) &&
        !Allowed(1, oper: 2) && !Allowed(1, admin: 2) && !Allowed(1, type: 24) &&
        !Allowed(1, kind: 17) && !Allowed(1, access: 1) && !Allowed(2) && !Allowed(16) && !Allowed(32),
        "disconnected/down/loopback/filter/media-cut/paused NICs excluded");
    Check(NetworkMeterMachineSource.InterfaceName("Wi-Fi\u202E\n\0junk", 4, 100) == "Wi-Fi" &&
        NetworkMeterMachineSource.InterfaceName(new string('x', 257), 88, 100) == "网卡 88" &&
        NetworkMeterMachineSource.InterfaceName(new string('好', 221) + "\0", 0, 100).Length == 120,
        "NUL-bounded alias, name cap and control sanitization");
    Console.WriteLine("PASS: native interface flag/alias selection fixtures.");
}

static NetworkAdapterView Adapter(NetworkView view, ulong key) => view.Adapters.Single(x => x.InterfaceKey == key);
static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

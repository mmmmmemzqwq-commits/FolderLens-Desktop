using System.Collections.Concurrent;
using System.Text.Json;
using FolderLens;
using static FolderLens.InstalledAppsCatalog;

// This project links the production coordinator and injects only synchronous fake
// native seams. There is no registry, Settings, UAC, or process execution here.
var cases = new (string Name, Func<Task> Test)[]
{
    ("inventory includes unsupported rows and opaque, exact wire fields", InventoryRows),
    ("classic registration projects only canonical local display paths", RegisteredLocations),
    ("typed operations reject injected or duplicated arguments", ExactArguments),
    ("the host supplies a location warning without broadening submit arguments", AlternateLocationNotice),
    ("filter, reselect, and a late inspection cannot revive confirmation", FilterAndReselect),
    ("a list refresh revokes old identifiers before the read completes", RefreshRevokesImmediately),
    ("a newer list supersedes a blocked list and its eventual reply", LateRefreshCannotPublish),
    ("a single in-flight submission consumes confirmation by exact snapshot", SingleFlight),
    ("accepted receipts survive list refresh, not same-name or changed records", PreserveExactAttempt),
    ("a disappearing registration can be checked by its original handle", FourCheckOutcomes),
    ("residual location requires a verified removal, current view and matching local directory identity", ResidualLocation),
    ("definitive nonsends require a fresh verification and token", RetryAfterDefinitiveNonSend),
    ("a late submit is uncertain and never automatically retryable", TimeoutAfterSubmission),
    ("cancelled or disposed reads cannot authorize an action", CancelAndDisposeReads),
    ("cancelling a valid view change does not revive the previous consent", CancelledViewChangesRevokeConsent),
    ("caller cancellation after backend entry remains uncertain", CancelAfterSubmission),
    ("unready routes never grant a confirmation", NonReadyRoutes),
    ("modern removal binds exact broker identity, consumes consent and checks original package", ModernRemovalLifecycle)
};

int failures = 0;
foreach (var (name, run) in cases)
{
    try
    {
        await run().WaitAsync(TimeSpan.FromSeconds(12));
        Console.WriteLine($"PASS: {name}");
    }
    catch (Exception error)
    {
        failures++;
        Console.Error.WriteLine($"FAIL: {name}: {error}");
    }
}
Console.WriteLine($"{cases.Length - failures}/{cases.Length} coordinator acceptance cases passed.");
return failures == 0 ? 0 : 1;

static async Task InventoryRows()
{
    var registration = Registration("vendor-registry-key");
    var noUninstall = new InstalledApp("Without command", "Unknown", null, "fixture source")
    {
        RegistrationId = new(CatalogSource.CurrentUser, "no-command-registry-key")
    };
    var backend = new FakeBackend { Inventory = new([Row(registration, long.MaxValue), noUninstall], ["catalog note"]) };
    using var session = new DesktopUninstallSession(backend);
    JsonElement list = await Call(session, "apps.list");
    Keys(list, "rows", "notes");
    JsonElement[] rows = list.GetProperty("rows").EnumerateArray().ToArray();
    Equal(2, rows.Length, "unsupported record must still be listed");
    Keys(rows[0], "id", "name", "publisher", "source", "sizeBytes", "installLocation");
    Equal("9223372036854775807", Text(rows[0], "sizeBytes"), "exact size must be represented as a string");
    Equal(JsonValueKind.Null, rows[1].GetProperty("sizeBytes").ValueKind, "unknown size must be nullable");
    Equal("catalog note", list.GetProperty("notes")[0].GetString(), "inventory notes");
    string id = Id(rows[0]);
    string noCommandId = Id(rows[1]);
    Require(id != noCommandId, "inventory IDs must be distinct");
    Require(!list.GetRawText().Contains("registry-key", StringComparison.Ordinal) &&
        !list.GetRawText().Contains(registration.UninstallString!, StringComparison.Ordinal), "wire list leaked registration data");
    JsonElement blocked = await Call(session, "apps.inspect", new { id = noCommandId });
    Keys(blocked, "id", "state", "message", "path", "arguments", "mayPrompt", "token", "attempt");
    Equal("unsupported", State(blocked), "record without uninstall data");
    Require(!string.IsNullOrWhiteSpace(Text(blocked, "message")), "unsupported result needs a reason");
    Equal(null, Token(blocked), "unsupported result token");
    Equal(0, backend.Inspections.Count, "do not send unsupported records to the backend");
}

static async Task RegisteredLocations()
{
    string[] candidates = [@"C:\Example Apps\会议工具\", @"\\server\share\test", @"C:\Temp\..\Other",
        @"C:\Temp\name:stream", @"C:\Temp\NUL", @"C:\Temp\\Double", @"C:\Temp\name.",
        @"C:\Temp\%UserProfile%", "C:\\Temp\\foo\u202Eexe", @"C:\", @"C:\Temp\ ", @"\\?\C:\App"];
    var items = candidates.Select((candidate, i) =>
        Row(Registration($"placeholder-{i}") with { InstallLocation = candidate })).ToArray();
    var backend = new FakeBackend { Inventory = new(items, []) };
    using var session = new DesktopUninstallSession(backend);
    var rows = (await Call(session, "apps.list")).GetProperty("rows").EnumerateArray().ToArray();
    Equal(@"C:\Example Apps\会议工具", Text(rows[0], "installLocation"), "display canonical location");
    Require(rows.Skip(1).All(row => !row.TryGetProperty("installLocation", out _)), "unsafe raw values do not cross the wire");
    Equal(0, backend.Submissions.Count, "projecting a registration does not authorize writes");
    Equal(0, backend.Inspections.Count, "no independent target probe for each inventory row");
}

static async Task ExactArguments()
{
    var (session, backend, _) = Fixture();
    using (session)
    {
        string id = Id((await Call(session, "apps.list")).GetProperty("rows")[0]);
        string confirmed = await Ready(session, id);
        var malformed = new (string Op, string Body)[]
        {
            ("apps.list", "{\"source\":\"override\"}"),
            ("apps.clear", "{\"id\":\"override\"}"),
            ("apps.inspect", $$"""{"id":"{{id}}","path":"cmd.exe"}"""),
            ("apps.inspect", $$"""{"id":"{{id}}","id":"{{id}}"}"""),
            ("apps.inspect", $$"""{"Id":"{{id}}"}"""),
            ("apps.inspect", """{"id":101}"""),
            ("apps.inspect", "[]"),
            ("apps.submit", $$"""{"id":"{{id}}","token":"{{confirmed}}","arguments":["/quiet"]}"""),
            ("apps.submit", $$"""{"id":"{{id}}","token":"{{confirmed}}","token":"{{confirmed}}"}"""),
            ("apps.submit", $$"""{"id":"{{id}}","token":null}"""),
            ("apps.check", $$"""{"id":"{{id}}","registration":{} }"""),
            ("apps.location", $$"""{"id":"{{id}}","path":"C:\\Injected"}"""),
            ("apps.settings", "{}")
        };
        foreach (var (op, body) in malformed)
            await Throws<ArgumentException>(() => CallRaw(session, op, body));
        Equal(1, backend.Inspections.Count, "bad argument triggered an inspection");
        Equal(0, backend.Submissions.Count, "bad argument triggered a submit");
        Equal(0, backend.Checks.Count, "bad argument triggered an outcome check");
        Equal("started", State(await Call(session, "apps.submit", new { id, token = confirmed })), "malformed requests did not consume genuine confirmation");
    }
}

static async Task ModernRemovalLifecycle()
{
    var package = new ModernAppRegistration("Fixture.App_xxxxxxxxxxxxx", "Fixture.App_1.0.0.0_x64__xxxxxxxxxxxxx",
        @"C:\Program Files\WindowsApps\Fixture.App");
    var protectedPackage = package with { PackageFamilyName = "Protected_xxxxxxxxxxxxx" };
    var row = new InstalledApp("Store app", "Fixture", null, ModernAppCatalog.SourceLabel) { ModernRegistration = package };
    var backend = new FakeBackend { Inventory = new([row, row with { ModernRegistration = protectedPackage }], []) };
    using var session = new DesktopUninstallSession(backend);
    var rows = (await Call(session, "apps.list")).GetProperty("rows");
    string id = Id(rows[0]), denied = Id(rows[1]);
    Require(!rows.GetRawText().Contains(package.PackageFullName, StringComparison.Ordinal), "no package identity in WebView");
    Equal(null, Token(await Call(session, "apps.inspect", new { id = denied })), "protected package cannot prepare");
    var store = await Call(session, "apps.inspect", new { id });
    Equal("store", State(store), "Store removal route");
    string saved = Token(store) ?? throw new TestFailure("Store prepare needs one-use token");
    session.InvalidateView();
    RequireNotSubmitted(await Call(session, "apps.submit", new { id, token = saved }));
    string token = await Ready(session, id);
    var receipt = await Call(session, "apps.submit", new { id, token });
    Equal("requested", State(receipt), "invocation is not evidence of package removal");
    RequireNotSubmitted(await Call(session, "apps.submit", new { id, token }));
    Equal(package, backend.StoreSubmissions.Single(), "pass only the originally selected package");
    Equal("present", State(await Call(session, "apps.check", new { id })), "package still present");
    backend.StoreCheck = RegistrationRemovalStatus.RegistrationRemoved;
    var removed = await Call(session, "apps.check", new { id });
    Equal("removed", State(removed), "absence from targeted authoritative state");
    Require(!removed.TryGetProperty("canInspectLocation", out _), "Store packages never offer residual WindowsApps locations");
    Equal(null, Token(await Call(session, "apps.inspect", new { id })), "no retry after request");
}

static async Task AlternateLocationNotice()
{
    var (session, backend, _) = Fixture();
    using (session)
    {
        string id = Id((await Call(session, "apps.list")).GetProperty("rows")[0]);
        backend.OnInspect = (_, _) => Verified() with
        {
            Path = @"G:\Sample\Uninstall.exe",
            Signature = "Sample vendor",
            NonStandardDirectory = true
        };
        JsonElement info = await Call(session, "apps.inspect", new { id });
        Require(info.GetProperty("nonStandardDirectory").GetBoolean() && info.GetProperty("mayPrompt").GetBoolean(),
            "native warning and prompt projection");
        string token = Token(info) ?? throw new TestFailure("location warning still requires normal confirmation");
        await Throws<ArgumentException>(() => Call(session, "apps.submit", new { id, token, nonStandardDirectory = false }));
        Equal(0, backend.Submissions.Count, "client cannot override the descriptive field");
        Equal("started", State(await Call(session, "apps.submit", new { id, token })), "valid confirmation submits");
        Equal(true, backend.Submissions.Single().Decision.NonStandardDirectory, "use the confirmed host decision");
        RequireNotSubmitted(await Call(session, "apps.submit", new { id, token }));
        Equal(1, backend.Submissions.Count, "confirmed warning does not change one-use token semantics");
    }
}

static async Task ResidualLocation()
{
    var root = Directory.CreateTempSubdirectory("FolderLens-AppLocation-");
    try
    {
        var folder = root.CreateSubdirectory("original");
        var registration = Registration("location-fixture") with { InstallLocation = folder.FullName };
        var backend = new FakeBackend { Inventory = new([Row(registration)], []) };
        using var session = new DesktopUninstallSession(backend);
        string id = Id((await Call(session, "apps.list")).GetProperty("rows")[0]);
        await Call(session, "apps.submit", new { id, token = await Ready(session, id) });
        Equal(null, (await Call(session, "apps.location", new { id })).GetProperty("path").GetString(), "no location before verified removal");
        backend.OnCheck = (_, _) => RegistrationRemovalStatus.RegistrationRemoved;
        var removed = await Call(session, "apps.check", new { id });
        Equal(true, removed.GetProperty("canInspectLocation").GetBoolean(), "verified original folder must be offered");
        Equal(folder.FullName, (await Call(session, "apps.location", new { id })).GetProperty("path").GetString(), "root is a prefill, not a scan");
        Directory.Move(folder.FullName, Path.Join(root.FullName, "keep-original-id"));
        root.CreateSubdirectory("original");
        Equal(null, (await Call(session, "apps.location", new { id })).GetProperty("path").GetString(), "new directory at same path is not original witness");
        await Call(session, "apps.check", new { id });
        session.InvalidateView();
        Equal(null, (await Call(session, "apps.location", new { id })).GetProperty("path").GetString(), "departed view loses witness");
    }
    finally { root.Delete(recursive: true); }
}

static async Task FilterAndReselect()
{
    var (session, backend, a) = Fixture();
    using (session)
    using (var blocked = new BlockingCall())
    {
        var b = Registration("other-row");
        backend.Inventory = new([Row(a), Row(b)], []);
        JsonElement rows = (await Call(session, "apps.list")).GetProperty("rows");
        string aId = Id(rows[0]), bId = Id(rows[1]);
        string oldA = await Ready(session, aId);
        Equal(true, (await Call(session, "apps.clear")).GetProperty("cleared").GetBoolean(), "clear acknowledgement");
        RequireNotSubmitted(await Call(session, "apps.submit", new { id = aId, token = oldA }));

        int entries = 0;
        backend.OnInspect = (r, token) =>
        {
            if (r == a && Interlocked.Increment(ref entries) == 1) blocked.Hold(token);
            return Verified();
        };
        Task<JsonElement> late = Call(session, "apps.inspect", new { id = aId });
        await blocked.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Equal(true, (await Call(session, "apps.clear").WaitAsync(TimeSpan.FromSeconds(2))).GetProperty("cleared").GetBoolean(),
            "clear must not wait for a blocking inspection");
        await blocked.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        string oldB = await Ready(session, bId);
        string newA = await Ready(session, aId);
        Require(oldA != newA && oldB != newA, "A → B → A must create a new confirmation");
        blocked.Release();
        JsonElement stale = await late.WaitAsync(TimeSpan.FromSeconds(2));
        Equal("changed", State(stale), "superseded worker result");
        Equal(null, Token(stale), "late inspection may not confirm");
        RequireNotSubmitted(await Call(session, "apps.submit", new { id = aId, token = oldA }));
        RequireNotSubmitted(await Call(session, "apps.submit", new { id = bId, token = oldB }));
        Equal(0, backend.Submissions.Count, "a stale filter or selection submitted");
        Equal("started", State(await Call(session, "apps.submit", new { id = aId, token = newA })), "current confirmation");
    }
}

static async Task RefreshRevokesImmediately()
{
    var (session, backend, _) = Fixture();
    using (session)
    using (var blocked = new BlockingCall())
    {
        string oldId = Id((await Call(session, "apps.list")).GetProperty("rows")[0]);
        string oldToken = await Ready(session, oldId);
        backend.OnList = token =>
        {
            blocked.Hold(token);
            return backend.Inventory;
        };
        Task<JsonElement> pending = Call(session, "apps.list");
        await blocked.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        RequireNotSubmitted(await Call(session, "apps.submit", new { id = oldId, token = oldToken }).WaitAsync(TimeSpan.FromSeconds(2)));
        Equal("changed", State(await Call(session, "apps.inspect", new { id = oldId })), "old row is not selectable during refresh");
        blocked.Release();
        string current = Id((await pending).GetProperty("rows")[0]);
        Require(current != oldId, "refresh IDs must not be reused even for the identical record");
        string fresh = await Ready(session, current);
        session.InvalidateView();
        RequireNotSubmitted(await Call(session, "apps.submit", new { id = current, token = fresh }));
        Equal(0, backend.Submissions.Count, "refresh or navigation allowed a superseded confirmation");
    }
}

static async Task LateRefreshCannotPublish()
{
    var (session, backend, _) = Fixture();
    using (session)
    using (var blocked = new BlockingCall())
    {
        var old = backend.Inventory;
        int reads = 0;
        backend.OnList = caller =>
        {
            if (Interlocked.Increment(ref reads) > 1) return backend.Inventory;
            blocked.Hold(caller);
            return old;
        };
        Task<JsonElement> first = Call(session, "apps.list");
        await blocked.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var current = Registration("newer-snapshot") with { Name = "Current row" };
        backend.Inventory = new([Row(current)], []);
        var row = (await Call(session, "apps.list")).GetProperty("rows")[0];
        Equal("Current row", Text(row, "name"), "newer inventory");
        await blocked.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        blocked.Release();
        await Throws<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(2)));
        Require(await Ready(session, Id(row)) is not null, "the newer row must stay selectable");
        Equal(current, backend.Inspections.Single(), "late list cannot replace the current registration");
    }
}

static async Task SingleFlight()
{
    var (session, backend, a) = Fixture();
    using (session)
    using (var blocked = new BlockingCall())
    {
        var b = Registration("other");
        backend.Inventory = new([Row(a), Row(b)], []);
        var decision = Verified();
        backend.OnInspect = (_, _) => decision;
        backend.OnSubmit = (_, _, t, _) =>
        {
            blocked.Hold(t);
            return new("started", "process started", true);
        };
        JsonElement rows = (await Call(session, "apps.list")).GetProperty("rows");
        string id = Id(rows[0]), other = Id(rows[1]);
        JsonElement preview = await Call(session, "apps.inspect", new { id });
        string token = Token(preview) ?? throw new TestFailure("expected confirmation token");
        Equal(@"C:\Verified\Uninstall.exe", Text(preview, "path"), "verified display path");
        Equal("--interactive", preview.GetProperty("arguments")[0].GetString(), "verified display arguments");
        Require(!preview.GetRawText().Contains("internal-stamp", StringComparison.Ordinal), "host verification stamp leaked");
        decision.Arguments[0] = "--altered";
        Task<JsonElement> first = Call(session, "apps.submit", new { id, token }, owner: 42);
        await blocked.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        RequireNotSubmitted(await Call(session, "apps.submit", new { id, token }));
        Equal(null, Token(await Call(session, "apps.inspect", new { id = other })), "second row cannot confirm while a request is running");
        await Call(session, "apps.clear");
        blocked.Release();
        JsonElement receipt = await first;
        Keys(receipt, "id", "state", "message", "canCheck");
        Equal("started", State(receipt), "first submission");
        Equal(true, CanCheck(receipt), "started receipt can be checked");
        Equal(1, backend.Submissions.Count, "double click triggered additional backend submissions");
        var submission = backend.Submissions.Single();
        Equal(a, submission.Registration, "backend receives the host's original record");
        Equal((nint)42, submission.Owner, "native owner is host supplied");
        Equal("internal-stamp", submission.Decision.Stamp, "execution uses the verified stamp");
        Equal("--interactive", submission.Decision.Arguments[0], "execution uses the immutable confirmed arguments");
    }
}

static async Task PreserveExactAttempt()
{
    var (session, backend, a) = Fixture();
    using (session)
    {
        var sameName = Registration("same-name-other-view", CatalogSource.LocalMachine32);
        backend.Inventory = new([Row(a), Row(sameName)], []);
        backend.OnSubmit = (_, _, _, _) => new("requested", "Windows opened", true);
        string id = Id((await Call(session, "apps.list")).GetProperty("rows")[0]);
        string token = await Ready(session, id);
        Equal("requested", State(await Call(session, "apps.submit", new { id, token })), "Windows request");
        await Call(session, "apps.clear");
        Equal("requested", State((await Call(session, "apps.inspect", new { id })).GetProperty("attempt")), "filter must remember the receipt");

        backend.Inventory = new([Row(a with { Id = a.Id with { SubKey = a.Id.SubKey.ToUpperInvariant() } }), Row(sameName)], []);
        JsonElement rows = (await Call(session, "apps.list")).GetProperty("rows");
        string refreshed = Id(rows[0]), other = Id(rows[1]);
        JsonElement original = await Call(session, "apps.inspect", new { id = refreshed });
        Equal(null, Token(original), "accepted record must not confirm again");
        Equal("requested", State(original.GetProperty("attempt")), "refreshed list must remember exact same registration");
        JsonElement unrelated = await Call(session, "apps.inspect", new { id = other });
        Require(Token(unrelated) is not null, "same display name must not lock unrelated registrations");
        Equal(JsonValueKind.Null, unrelated.GetProperty("attempt").ValueKind, "another registry view must not inherit the attempt");

        backend.Inventory = new([Row(a with { DisplayVersion = "new fingerprint" })], []);
        string changed = Id((await Call(session, "apps.list")).GetProperty("rows")[0]);
        JsonElement replacement = await Call(session, "apps.inspect", new { id = changed });
        Equal(JsonValueKind.Null, replacement.GetProperty("attempt").ValueKind, "changed registration contents must not inherit an old attempt");
        Equal("unknown", State(await Call(session, "apps.check", new { id = refreshed })), "prior list's outcome handle is retired");
    }
}

static async Task FourCheckOutcomes()
{
    var (session, backend, a) = Fixture();
    using (session)
    {
        string id = Id((await Call(session, "apps.list")).GetProperty("rows")[0]);
        Equal("unknown", State(await Call(session, "apps.check", new { id })), "cannot check without an accepted attempt");
        Equal(0, backend.Checks.Count, "unattempted row reached outcome check");
        string token = await Ready(session, id);
        Equal("started", State(await Call(session, "apps.submit", new { id, token })), "fixture dispatch");
        backend.Inventory = new([Row(Registration("replacement-same-name"))], []);
        session.InvalidateView();
        foreach (var (result, expected) in new[]
        {
            (RegistrationRemovalStatus.StillRegistered, "present"),
            (RegistrationRemovalStatus.RegistrationRemoved, "removed"),
            (RegistrationRemovalStatus.Changed, "changed"),
            (RegistrationRemovalStatus.Unknown, "unknown")
        })
        {
            backend.OnCheck = (_, _) => result;
            JsonElement outcome = await Call(session, "apps.check", new { id });
            Keys(outcome, "id", "state", "message");
            Equal(expected, State(outcome), "wire mapping for " + result);
            Require(!string.IsNullOrWhiteSpace(Text(outcome, "message")), "outcome needs an explanation");
        }
        Equal(4, backend.Checks.Count, "original outcome remains checkable until refresh");
        Require(backend.Checks.All(r => r == a), "outcome must use the original exact registration snapshot");
        await Call(session, "apps.list");
        Equal("unknown", State(await Call(session, "apps.check", new { id })), "old scoped handle after refresh");
        Equal(4, backend.Checks.Count, "old scoped handle cannot inquire after refresh");
    }
}

static async Task RetryAfterDefinitiveNonSend()
{
    var (session, backend, _) = Fixture();
    using (session)
    {
        string id = Id((await Call(session, "apps.list")).GetProperty("rows")[0]);
        string token = await Ready(session, id);
        foreach (string state in new[] { "cancelled", "notSent" })
        {
            backend.OnSubmit = (_, _, _, _) => new(state, "definitive non-send", false);
            JsonElement result = await Call(session, "apps.submit", new { id, token });
            Equal(state, State(result), "definitive receipt state");
            Equal(false, CanCheck(result), "non-send cannot be checked");
            int count = backend.Submissions.Count;
            RequireNotSubmitted(await Call(session, "apps.submit", new { id, token }));
            Equal(count, backend.Submissions.Count, "consumed token retried automatically");
            Equal("unknown", State(await Call(session, "apps.check", new { id })), "non-send must not use outcome backend");
            JsonElement next = await Call(session, "apps.inspect", new { id });
            Equal(state, State(next.GetProperty("attempt")), "retain definitive receipt for re-selection");
            string fresh = Token(next) ?? throw new TestFailure("re-inspection did not make another explicit confirmation available");
            Require(fresh != token, "retry reused putative one-use token");
            token = fresh;
        }
        Equal(2, backend.Submissions.Count, "exactly two user-confirmed attempts");
        Equal(0, backend.Checks.Count, "checking non-sends should not reach the backend");
    }
}

static async Task TimeoutAfterSubmission()
{
    var (session, backend, a) = Fixture(TimeSpan.FromMilliseconds(600));
    using (session)
    using (var blocked = new BlockingCall())
    {
        var b = Registration("different");
        backend.Inventory = new([Row(a), Row(b)], []);
        backend.OnSubmit = (_, _, t, _) =>
        {
            blocked.Hold(t);
            return new("cancelled", "late lower-level result", false);
        };
        JsonElement rows = (await Call(session, "apps.list")).GetProperty("rows");
        string id = Id(rows[0]), other = Id(rows[1]);
        string token = await Ready(session, id);
        Task<JsonElement> submit = Call(session, "apps.submit", new { id, token });
        await blocked.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        JsonElement receipt = await submit.WaitAsync(TimeSpan.FromSeconds(3));
        Equal("uncertain", State(receipt), "dispatch may have happened before timeout");
        Equal(true, CanCheck(receipt), "uncertain receipt must allow exact outcome check");
        Equal("present", State(await Call(session, "apps.check", new { id })), "check while waiting for late worker");
        Equal(null, Token(await Call(session, "apps.inspect", new { id = other })), "timed-out native work remains single flight until it ends");
        await blocked.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        blocked.Release();
        await blocked.Exited.Task.WaitAsync(TimeSpan.FromSeconds(2));
        string refreshed = Id((await Call(session, "apps.list")).GetProperty("rows")[0]);
        JsonElement attempt = await Call(session, "apps.inspect", new { id = refreshed });
        Equal("uncertain", State(attempt.GetProperty("attempt")), "late worker cannot overwrite a published uncertain receipt");
        Equal(null, Token(attempt), "uncertain attempt isn't retryable after list refresh");
        Equal(1, backend.Submissions.Count, "uncertain workflow retried");
    }
}

static async Task CancelAndDisposeReads()
{
    var (session, backend, _) = Fixture();
    using (session)
    using (var caller = new CancellationTokenSource())
    using (var blocked = new BlockingCall())
    {
        string id = Id((await Call(session, "apps.list")).GetProperty("rows")[0]);
        string old = await Ready(session, id);
        backend.OnInspect = (_, t) =>
        {
            blocked.Hold(t);
            return Verified();
        };
        Task<JsonElement> pending = Call(session, "apps.inspect", new { id }, caller.Token);
        await blocked.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        caller.Cancel();
        await blocked.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Throws<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));
        RequireNotSubmitted(await Call(session, "apps.submit", new { id, token = old }));
        await Throws<OperationCanceledException>(() => Call(session, "apps.submit", new { id, token = old }, caller.Token));

        using var listBlocked = new BlockingCall();
        backend.OnList = t =>
        {
            listBlocked.Hold(t);
            return backend.Inventory;
        };
        Task<JsonElement> listing = Call(session, "apps.list");
        await listBlocked.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        session.Dispose();
        await listBlocked.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Throws<OperationCanceledException>(() => listing.WaitAsync(TimeSpan.FromSeconds(2)));
        await Throws<ObjectDisposedException>(() => Call(session, "apps.list"));
        Equal(0, backend.Submissions.Count, "precommit cancellation attempted execution");
    }
}

static async Task CancelledViewChangesRevokeConsent()
{
    var (session, backend, _) = Fixture();
    using (session)
    using (var cancelled = new CancellationTokenSource())
    {
        cancelled.Cancel();
        string id = Id((await Call(session, "apps.list")).GetProperty("rows")[0]);
        foreach (string op in new[] { "apps.clear", "apps.inspect", "apps.list" })
        {
            string previouslyConfirmed = await Ready(session, id);
            var args = op == "apps.inspect" ? new { id } : (object)new { };
            await Throws<OperationCanceledException>(() => Call(session, op, args, cancelled.Token));
            RequireNotSubmitted(await Call(session, "apps.submit", new { id, token = previouslyConfirmed }));
        }
        Equal("changed", State(await Call(session, "apps.inspect", new { id })), "cancelled refresh retires the former view");
        Equal(0, backend.Submissions.Count, "no stale consent survived a cancelled scope change");
        Equal(3, backend.Inspections.Count, "cancelled verification should not reach native code");
    }
}

static async Task CancelAfterSubmission()
{
    var (session, backend, _) = Fixture();
    using (session)
    using (var caller = new CancellationTokenSource())
    using (var blocked = new BlockingCall())
    {
        string id = Id((await Call(session, "apps.list")).GetProperty("rows")[0]);
        string token = await Ready(session, id);
        backend.OnSubmit = (_, _, t, _) =>
        {
            blocked.Hold(t);
            return new("started", "late success", true);
        };
        Task<JsonElement> submit = Call(session, "apps.submit", new { id, token }, caller.Token);
        await blocked.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        caller.Cancel();
        await blocked.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Equal("uncertain", State(await submit.WaitAsync(TimeSpan.FromSeconds(2))), "post-boundary cancelled wait must not claim no request was sent");
        RequireNotSubmitted(await Call(session, "apps.submit", new { id, token }));
        Equal(1, backend.Submissions.Count, "post-boundary cancellation must not retry");
    }
}

static async Task NonReadyRoutes()
{
    var (session, backend, _) = Fixture();
    using (session)
    {
        string id = Id((await Call(session, "apps.list")).GetProperty("rows")[0]);
        foreach (string state in new[] { "missing", "unverified", "unsupported", "changed" })
        {
            backend.OnInspect = (_, _) => new(state, $"not ready: {state}", null, [], false, "not-for-wire");
            JsonElement decision = await Call(session, "apps.inspect", new { id });
            Equal(state, State(decision), "inspection route state");
            Equal(null, Token(decision), "blocked route returned a confirmation token");
            Require(!decision.GetRawText().Contains("not-for-wire", StringComparison.Ordinal), "stamp should never leak");
        }
        backend.OnInspect = (_, _) => new("windows", "Windows confirmation", null, [], true, "windows-stamp");
        JsonElement windows = await Call(session, "apps.inspect", new { id });
        Equal("windows", State(windows), "verified Windows route");
        Require(Token(windows) is not null, "Windows confirmation requires verified opaque token");
    }
}

static (DesktopUninstallSession Session, FakeBackend Backend, InstalledAppUninstallRegistration Registration) Fixture(TimeSpan? timeout = null)
{
    var a = Registration("original");
    var backend = new FakeBackend { Inventory = new([Row(a)], []) };
    return (timeout is { } t ? new(backend, t) : new(backend), backend, a);
}

static InstalledAppUninstallRegistration Registration(string key, CatalogSource source = CatalogSource.LocalMachine64) =>
    new(new(source, key), "Sample application", "Sample vendor", "stored-registry-command-do-not-expose",
        @"C:\Verified", 0, 0, 0, null, null) { DisplayVersion = "1.2.3" };

static InstalledApp Row(InstalledAppUninstallRegistration registration, long? size = null) =>
    new(registration.Name, registration.Publisher!, size, "fixture source")
    {
        RegistrationId = registration.Id,
        UninstallRegistration = registration
    };

static PilotUninstallDecision Verified() => FakeBackend.Verified();

static async Task<string> Ready(DesktopUninstallSession session, string id) =>
    Token(await Call(session, "apps.inspect", new { id })) ?? throw new TestFailure("expected fresh confirmation");

static async Task<JsonElement> Call(DesktopUninstallSession session, string op, object? args = null, CancellationToken caller = default,
    nint owner = default) => JsonSerializer.SerializeToElement(await session.ExecuteAsync(op,
        JsonSerializer.SerializeToElement(args ?? new { }), owner, caller));

static async Task<JsonElement> CallRaw(DesktopUninstallSession session, string op, string args)
{
    using var document = JsonDocument.Parse(args);
    return JsonSerializer.SerializeToElement(await session.ExecuteAsync(op, document.RootElement, 0, default));
}

static string? Text(JsonElement x, string key) => x.GetProperty(key).GetString();
static string Id(JsonElement row) => Text(row, "id") is { Length: > 0 } id ? id : throw new TestFailure("nonempty opaque id required");
static string? Token(JsonElement x) => Text(x, "token");
static string? State(JsonElement x) => Text(x, "state");
static bool CanCheck(JsonElement x) => x.GetProperty("canCheck").GetBoolean();
static void RequireNotSubmitted(JsonElement x) => Require(State(x) is "changed" or "notSent" or "cancelled", "unexpected receipt: " + x);

static void Keys(JsonElement result, params string[] expected)
{
    string actual = string.Join(",", result.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
    Equal(string.Join(",", expected.Order(StringComparer.Ordinal)), actual, "exact wire keys");
}

static void Require(bool condition, string reason)
{
    if (!condition) throw new TestFailure(reason);
}

static void Equal<T>(T expected, T actual, string reason)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new TestFailure($"{reason}: expected [{expected}], received [{actual}]");
}

static async Task Throws<T>(Func<Task> run) where T : Exception
{
    try { await run(); }
    catch (T) { return; }
    throw new TestFailure($"expected {typeof(T).Name}");
}

file sealed class TestFailure(string message) : Exception(message);

file sealed class FakeBackend : IPilotUninstallBackend
{
    internal InstalledInventory Inventory { get; set; } = new([], []);
    internal Func<CancellationToken, InstalledInventory>? OnList { get; set; }
    internal Func<InstalledAppUninstallRegistration, CancellationToken, PilotUninstallDecision>? OnInspect { get; set; }
    internal Func<InstalledAppUninstallRegistration, PilotUninstallDecision, CancellationToken, nint, PilotUninstallReceipt>? OnSubmit { get; set; }
    internal Func<InstalledAppUninstallRegistration, CancellationToken, RegistrationRemovalStatus>? OnCheck { get; set; }
    internal ConcurrentQueue<InstalledAppUninstallRegistration> Inspections { get; } = new();
    internal ConcurrentQueue<(InstalledAppUninstallRegistration Registration, PilotUninstallDecision Decision, nint Owner)> Submissions { get; } = new();
    internal ConcurrentQueue<InstalledAppUninstallRegistration> Checks { get; } = new();
    internal ConcurrentQueue<ModernAppRegistration> StoreSubmissions { get; } = new();
    internal RegistrationRemovalStatus StoreCheck { get; set; } = RegistrationRemovalStatus.StillRegistered;

    internal static PilotUninstallDecision Verified() => new("vendor", "verified", @"C:\Verified\Uninstall.exe", ["--interactive"], true, "internal-stamp");

    public InstalledInventory List(CancellationToken token) => OnList?.Invoke(token) ?? Inventory;

    public PilotUninstallDecision Inspect(InstalledAppUninstallRegistration registration, CancellationToken token)
    {
        Inspections.Enqueue(registration);
        return OnInspect?.Invoke(registration, token) ?? Verified();
    }

    public PilotUninstallReceipt Submit(InstalledAppUninstallRegistration registration, PilotUninstallDecision expected, CancellationToken token,
        nint owner)
    {
        Submissions.Enqueue((registration, expected, owner));
        return OnSubmit?.Invoke(registration, expected, token, owner) ?? new("started", "process started", true);
    }

    public RegistrationRemovalStatus Check(InstalledAppUninstallRegistration registration, CancellationToken token)
    {
        Checks.Enqueue(registration);
        return OnCheck?.Invoke(registration, token) ?? RegistrationRemovalStatus.StillRegistered;
    }

    public PilotUninstallDecision InspectModern(ModernAppRegistration package, CancellationToken token) =>
        package.PackageFamilyName.StartsWith("Protected", StringComparison.Ordinal)
            ? new("unsupported", "protected", null, [], false, "")
            : new("store", "", package.InstallLocation, [], false, package.PackageFullName);

    public PilotUninstallReceipt SubmitModern(ModernAppRegistration package, PilotUninstallDecision decision, CancellationToken token)
    {
        StoreSubmissions.Enqueue(package);
        return new("requested", "requested", true);
    }

    public RegistrationRemovalStatus CheckModern(ModernAppRegistration package, CancellationToken token) => StoreCheck;
}

file sealed class BlockingCall : IDisposable
{
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void Hold(CancellationToken token)
    {
        using var registration = token.Register(() => Cancelled.TrySetResult());
        Entered.TrySetResult();
        try { _release.Task.WaitAsync(TimeSpan.FromSeconds(9)).GetAwaiter().GetResult(); }
        finally { Exited.TrySetResult(); }
    }

    internal void Release() => _release.TrySetResult();
    public void Dispose() => Release();
}

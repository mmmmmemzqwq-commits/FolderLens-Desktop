using System.Buffers.Binary;
using System.Text.Json;
using FolderLens;

internal static class Program
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(8);
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private static readonly StartupItem Dock = Item("Dock agent", StartupState.Enabled, "approval-A-1");
    private static readonly StartupItem Calendar = Item("Calendar helper", StartupState.Disabled, "approval-B-7");

    private static async Task<int> Main()
    {
        (string Name, Func<Task> Test)[] tests =
        [
            ("read-only inventory keeps unknown and permission separate; no raw identity or snapshot crosses the bridge", ListOnly),
            ("only a freshly selected unavailable row can open fixed Windows settings", FixedFallback),
            ("confirmed single item is re-read and old ID/token cannot replay", Verified),
            ("the exact approval snapshot and entry fingerprint must both still match", ExactSnapshot),
            ("new permission denial reports the real known state and prevents the writer", PermissionChanged),
            ("a writer's affirmative return cannot turn unchanged or unknown readback into success", WriterIsNotEvidence),
            ("a negative writer result cannot be promoted by an observed external change", FailedWriter),
            ("readback failure cannot retain a mutable row or infer the requested state", UnreadableAfterWrite),
            ("cancel, row switch, native invalidation and page clear each revoke authorization", RevokeAuthorizations),
            ("a live reader from an invalidated view cannot publish stale rows", StaleList),
            ("switching rows while revalidating aborts before writing and defeats a simultaneous repeat click", PreWriteSelection),
            ("leaving an already dispatched write still reads back without publishing a stale result", PostWriteNavigation),
            ("unexpected paths, raw names, duplicate properties and non-startup requests are rejected", WireBoundary),
            ("classic Run can first-disable an absent value in an existing approved bucket", ClassicFirstDisable),
            ("first disable never guesses permission, policy, missing state, or post-write results", ClassicMissingGuards),
        ];
        int passed = 0;
        foreach (var (name, test) in tests)
        {
            try
            {
                await test();
                Console.WriteLine("PASS " + name);
                passed++;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"FAIL {name}: {error}");
            }
        }
        Console.WriteLine($"{passed}/{tests.Length} startup session cases passed (in-memory only)");
        return passed == tests.Length ? 0 : 1;
    }

    private static async Task ClassicFirstDisable()
    {
        const string explicitDefault = "已开启（默认，尚未写入批准记录）";
        foreach (StartupSourceKind source in new[] { StartupSourceKind.UserRun, StartupSourceKind.MachineRun64, StartupSourceKind.MachineRun32 })
        {
            var target = Dock.Target! with { Source = source };
            var fixture = new ApprovalFixture();
            StartupFlag flag = fixture.Inspect(target);
            Eq(StartupState.Enabled, flag.State);
            Check(flag.CanChange && flag.Reason.Contains(explicitDefault) && !string.IsNullOrWhiteSpace(flag.Snapshot),
                "missing value became actionable without a distinguishable, proven default");
            Eq(0, fixture.Writes.Count);
            Check(fixture.Pins > 0 && fixture.ReaderCount > 0 && fixture.WriterCount > 0,
                "default eligibility did not require a classic pin and existing readable/writable approval key");

            long earliest = DateTime.UtcNow.ToFileTimeUtc();
            var change = fixture.Apply(target, flag, StartupState.Disabled);
            long latest = DateTime.UtcNow.ToFileTimeUtc();
            Check(change.Success, "first write did not independently verify both approval reads and the live entrance");
            var written = fixture.Writes.Single();
            Check(written.Length == 12 && written.AsSpan(0, 4).SequenceEqual(new byte[] { 3, 0, 0, 0 }),
                "first write was not the previously recognized disabled binary layout");
            long utc = BinaryPrimitives.ReadInt64LittleEndian(written.AsSpan(4));
            Check(utc >= earliest && utc <= latest, "first binary tail is not the UTC FILETIME of the confirmed write");
            Check(fixture.PostWriteReads.SequenceEqual([true, false]), "first write did not verify via writable and fresh read-only handles");
            var actual = fixture.Inspect(target);
            Eq(StartupState.Disabled, actual.State);
            Check(actual.Snapshot != flag.Snapshot, "an explicit disabled record did not replace the missing-state proof");

            var item = Dock with { Target = target, Switch = flag, Evidence = explicitDefault };
            using var session = new Simulation(item).Open();
            var inventory = await Call(session, "startup.list");
            var row = Find(inventory, item.Name);
            Eq("enabled", Str(row, "status"));
            Eq(explicitDefault, Str(row, "evidence"));
            Check(row.GetProperty("canChange").GetBoolean() && !inventory.GetRawText().Contains(flag.Snapshot!),
                "existing wire should show the meaning, not the missing-record witness");
        }
    }

    private static Task ClassicMissingGuards()
    {
        var valid = Dock.Target! with { Source = StartupSourceKind.UserRun };
        var flag = new ApprovalFixture().Inspect(valid);
        Check(flag.CanChange, "guard fixture needs a valid absent-approval witness");
        foreach (var fixture in new[]
        {
            new ApprovalFixture { BucketExists = false },
            new ApprovalFixture { WriterDenied = true },
            new ApprovalFixture { ReaderDenied = true },
            new ApprovalFixture { TargetPresent = false },
            new ApprovalFixture { Restricted = true },
            new ApprovalFixture { Value = new(StartupApprovalReadKind.Unsupported) },
            new ApprovalFixture { Value = new(StartupApprovalReadKind.Binary, [0xff]) },
            new ApprovalFixture { BeforeRead = (state, writable) => { if (writable) state.Value = new(StartupApprovalReadKind.Unsupported); } },
        })
        {
            var seen = fixture.Inspect(valid);
            Check(seen.State == StartupState.Unknown && !seen.CanChange && seen.Snapshot is null && fixture.Writes.Count == 0,
                "an unsupported or unproved missing value acquired a writer");
        }

        foreach (var folder in new[] { StartupSourceKind.UserFolder, StartupSourceKind.CommonFolder })
        {
            var fixture = new ApprovalFixture();
            var item = valid with { Source = folder };
            Check(fixture.Inspect(item).State == StartupState.Unknown && fixture.WriterCount == 0,
                "first-disable was enabled for a Startup folder");
            Check(!fixture.Apply(item, flag, StartupState.Disabled).Success && fixture.Writes.Count == 0,
                "classic missing witness was accepted outside the Run scopes");
        }

        foreach (var fixture in new[]
        {
            new ApprovalFixture { TargetPresent = false },
            new ApprovalFixture { Restricted = true },
            new ApprovalFixture { BucketExists = false },
            new ApprovalFixture { WriterDenied = true },
            new ApprovalFixture { BeforeRead = (state, _) => state.TargetPresent = false },
            new ApprovalFixture { BeforeRead = (state, _) => state.Restricted = true },
            new ApprovalFixture { Value = new(StartupApprovalReadKind.Binary, [2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]) },
            new ApprovalFixture { BeforeRead = (state, writable) =>
            {
                if (writable && state.Reads == 3) state.Value = new(StartupApprovalReadKind.Unsupported);
            } },
        })
            Check(!fixture.Apply(valid, flag, StartupState.Disabled).Success && fixture.Writes.Count == 0,
                "a disappeared entrance, appearing value or changed policy was overwritten");

        var noEnable = new ApprovalFixture();
        Check(!noEnable.Apply(valid, flag with { State = StartupState.Disabled }, StartupState.Enabled).Success &&
            noEnable.Writes.Count == 0, "an absent value was created to enable rather than first-disable");

        var lostReadback = new ApprovalFixture { BeforeRead = (state, writable) =>
        {
            if (!writable && state.Writes.Count != 0) state.Value = new(StartupApprovalReadKind.Missing);
        } };
        Check(!lostReadback.Apply(valid, flag, StartupState.Disabled).Success && lostReadback.Writes.Count == 1,
            "unverified post-write state was accepted or the writer retried");
        return Task.CompletedTask;
    }

    private sealed class ApprovalFixture
    {
        internal bool BucketExists = true, TargetPresent = true, Restricted, ReaderDenied, WriterDenied;
        internal StartupApprovalValue Value = new(StartupApprovalReadKind.Missing);
        internal int Pins, Reads, ReaderCount, WriterCount;
        internal List<byte[]> Writes = [];
        internal List<bool> PostWriteReads = [];
        internal Action<ApprovalFixture, bool>? BeforeRead;

        internal StartupFlag Inspect(StartupTarget target) =>
            StartupSwitches.InspectCore(target, Open, Policy, default, Pin);

        internal StartupChangeResult Apply(StartupTarget target, StartupFlag flag, StartupState desired) =>
            StartupSwitches.ApplyCore(target, flag, desired, Pin, Open, Policy, default);

        private string? Policy(StartupTarget _, CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            return Restricted ? "simulated policy" : null;
        }

        private IDisposable? Pin(StartupTarget _, CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            Pins++;
            return TargetPresent ? new FixturePin() : null;
        }

        private IStartupApprovalAccess? Open(StartupTarget _, bool writable)
        {
            if (!BucketExists) return null;
            if (writable ? WriterDenied : ReaderDenied) throw new UnauthorizedAccessException();
            if (writable) WriterCount++; else ReaderCount++;
            return new Handle(this, writable);
        }

        private sealed class FixturePin : IDisposable { public void Dispose() { } }

        private sealed class Handle(ApprovalFixture fixture, bool writable) : IStartupApprovalAccess
        {
            public StartupApprovalValue Read()
            {
                fixture.Reads++;
                fixture.BeforeRead?.Invoke(fixture, writable);
                if (fixture.Writes.Count != 0) fixture.PostWriteReads.Add(writable);
                return fixture.Value;
            }

            public void Write(byte[] bytes)
            {
                if (!writable) throw new UnauthorizedAccessException();
                fixture.Writes.Add(bytes.ToArray());
                fixture.Value = new(StartupApprovalReadKind.Binary, bytes.ToArray());
            }

            public void Dispose() { }
        }
    }

    private static async Task ListOnly()
    {
        var locked = Calendar with { Switch = Calendar.Switch with { CanChange = false, Reason = "样本：当前账户没有写入权限。" } };
        var unknown = Item("Unresolved item", StartupState.Unknown, "malformed") with
        {
            Attribution = new(StartupAttributionSource.Unresolved, null, null),
            Evidence = "仅列出文件名；目标未核实。",
            Switch = new(StartupState.Unknown, true, "没有现有的批准记录。", "not-usable"),
        };
        var simulated = new Simulation(Dock, locked, unknown);
        using var session = simulated.Open();
        var data = await Call(session, "startup.list");
        Eq(1, simulated.ReadCalls);
        Eq(0, simulated.WriteCalls);
        Eq(0, simulated.Settings.Count);
        Eq("样本：有一个来源读取不完整。", data.GetProperty("notes")[0].GetString());
        var row = Find(data, Dock.Name);
        Id(row);
        Eq("inferred", Str(row, "attribution"));
        Eq("已读到 EXE 版本信息；签名未验证。", Str(row, "evidence"));
        Eq("enabled", Str(row, "status"));
        Check(row.GetProperty("canChange").GetBoolean(), "explicit known/eligible state is available");
        var lockedRow = Find(data, Calendar.Name);
        Eq("disabled", Str(lockedRow, "status"));
        Eq("样本：当前账户没有写入权限。", Str(lockedRow, "reason"));
        Check(!lockedRow.GetProperty("canChange").GetBoolean(), "permissions are meaningful");
        var unresolved = Find(data, unknown.Name);
        Eq("unknown", Str(unresolved, "status"));
        Eq("unverified", Str(unresolved, "attribution"));
        Eq("没有现有的批准记录。", Str(unresolved, "reason"));
        Check(!unresolved.GetProperty("canChange").GetBoolean(), "unknown is never actionable");
        Check(!data.GetRawText().Contains(Dock.Target!.Fingerprint, StringComparison.Ordinal), "no fingerprint on the wire");
        Check(!data.GetRawText().Contains(Dock.Target.RawName, StringComparison.Ordinal), "no raw locator on the wire");
        Check(!data.GetRawText().Contains(Dock.Switch.Snapshot!, StringComparison.Ordinal), "no approval snapshot on the wire");
        string olderId = Id(row);
        var refreshed = await Call(session, "startup.list");
        Check(Id(Find(refreshed, Dock.Name)) != olderId, "new list revokes row IDs");
        Check(!await Select(session, olderId), "old ID cannot reselect");
    }

    private static async Task FixedFallback()
    {
        var locked = Calendar with
        {
            Switch = new(StartupState.Unknown, false, "格式不兼容。", null)
        };
        var simulated = new Simulation(Dock, locked);
        using var session = simulated.Open();
        var inventory = await Call(session, "startup.list");
        string knownId = Id(Find(inventory, Dock.Name)), lockedId = Id(Find(inventory, locked.Name));
        Check(!(await Call(session, "startup.settings", new { id = lockedId })).GetProperty("opened").GetBoolean(),
            "must explicitly select");
        Check(await Select(session, knownId), "known selection");
        Check(!(await Call(session, "startup.settings", new { id = knownId })).GetProperty("opened").GetBoolean(),
            "settings supplies the unavailable-item fallback, not an alternative mutation");
        Check(await Select(session, lockedId), "unknown can be inspected");
        var preparation = await Call(session, "startup.prepare", new { id = lockedId });
        Eq("blocked", Str(preparation, "state"));
        Eq("格式不兼容。", Str(preparation, "message"));
        Check(preparation.GetProperty("confirmation").ValueKind == JsonValueKind.Null, "no token for unknown state");
        Check((await Call(session, "startup.settings", new { id = lockedId })).GetProperty("opened").GetBoolean(),
            "explicit setting fallback can be opened");
        Check(simulated.Settings.SequenceEqual(["ms-settings:startupapps"]), "only fixed startup URI is possible");
        Eq(0, simulated.WriteCalls);
    }

    private static async Task Verified()
    {
        var simulated = new Simulation(Dock, Calendar);
        using var session = simulated.Open();
        var (id, token, details) = await Arm(session);
        Eq(Dock.Name, Str(details, "name"));
        Eq(Dock.Source, Str(details, "source"));
        Eq(Dock.Impact, Str(details, "impact"));
        Eq("enabled", Str(details, "before"));
        Eq("disabled", Str(details, "after"));
        Eq(0, simulated.WriteCalls);
        var result = await Submit(session, id, token);
        Eq("verified", Str(result, "state"));
        Eq("disabled", Str(result, "observed"));
        var updated = Find(result.GetProperty("inventory"), Dock.Name);
        Eq("disabled", Str(updated, "status"));
        Eq(Id(updated), Str(result, "selectedId"));
        Check(Id(updated) != id, "row IDs rotate after readback");
        Eq("stale", Str(await Submit(session, id, token), "state"));
        Eq(1, simulated.WriteCalls);
        Eq(3, simulated.ReadCalls); // initial list, exact preflight, independent post-operation read
        Eq(Dock.Target, simulated.AppliedTarget);
        Eq(Dock.Switch.Snapshot, simulated.AppliedSnapshot);
        Eq(StartupState.Disabled, simulated.AppliedState);
    }

    private static async Task ExactSnapshot()
    {
        foreach (var replacement in new[]
        {
            Dock with { Switch = Dock.Switch with { Snapshot = "approval-A-2" } },
            Dock with { Target = Dock.Target! with { Fingerprint = new string('B', 64) } },
            Dock with { Impact = "交互期间变化的影响说明。" },
        })
        {
            var simulated = new Simulation(Dock);
            using var session = simulated.Open();
            var (id, token, _) = await Arm(session);
            simulated.Items = [replacement];
            var result = await Submit(session, id, token);
            Eq("stale", Str(result, "state"));
            Eq(0, simulated.WriteCalls);
            Eq(2, simulated.ReadCalls);
            Eq("enabled", Str(Find(result.GetProperty("inventory"), Dock.Name), "status"));
            if (replacement.Target != Dock.Target)
            {
                Check(Str(result, "selectedId") is null, "same display name cannot authorize a new underlying target");
                Eq("unknown", Str(result, "observed"));
            }
        }
    }

    private static async Task PermissionChanged()
    {
        const string denied = "样本：当前账户无本项写入权限，不提升权限。";
        var simulated = new Simulation(Dock);
        using var session = simulated.Open();
        var (id, token, _) = await Arm(session);
        simulated.Items = [Dock with { Switch = Dock.Switch with { CanChange = false, Reason = denied } }];
        var result = await Submit(session, id, token);
        Eq("blocked", Str(result, "state"));
        Eq("enabled", Str(result, "observed"));
        Eq(denied, Str(result, "message"));
        var row = Find(result.GetProperty("inventory"), Dock.Name);
        Eq(denied, Str(row, "reason"));
        Check(!row.GetProperty("canChange").GetBoolean(), "no permission escalation or retry button");
        Eq(0, simulated.WriteCalls);
    }

    private static async Task WriterIsNotEvidence()
    {
        foreach (var (items, observed) in new (StartupItem[], string)[]
        {
            ([Dock], "enabled"),
            ([Dock with { Switch = new(StartupState.Unknown, false, "格式未识别。", null) }], "unknown"),
            ([], "unknown"),
            ([Dock, Dock], "unknown"),
        })
        {
            var simulated = new Simulation(Dock) { AfterApply = self => { self.Items = items; return new(true, "writer said yes"); } };
            using var session = simulated.Open();
            var (id, token, _) = await Arm(session);
            var result = await Submit(session, id, token);
            Eq("notVerified", Str(result, "state"));
            Eq(observed, Str(result, "observed"));
            Eq(1, simulated.WriteCalls);
            Eq(3, simulated.ReadCalls);
            if (items.Length == 1 && observed == "unknown")
            {
                string readId = Id(Find(result.GetProperty("inventory"), Dock.Name));
                Eq("blocked", Str(await Call(session, "startup.prepare", new { id = readId }), "state"));
            }
        }
    }

    private static async Task FailedWriter()
    {
        const string writerReason = "样本：写入错误，随后存在外部变化。";
        var simulated = new Simulation(Dock)
        {
            AfterApply = self =>
            {
                self.Items = [Dock with { Switch = new(StartupState.Disabled, true, "", "external-change") }];
                return new(false, writerReason);
            }
        };
        using var session = simulated.Open();
        var (id, token, _) = await Arm(session);
        var result = await Submit(session, id, token);
        Eq("notVerified", Str(result, "state"));
        Eq("disabled", Str(result, "observed"));
        Eq(writerReason, Str(result, "message"));
        Eq(3, simulated.ReadCalls);
    }

    private static async Task UnreadableAfterWrite()
    {
        var simulated = new Simulation(Dock) { OnRead = at => { if (at == 3) throw new UnauthorizedAccessException("local details"); } };
        using var session = simulated.Open();
        var (id, token, _) = await Arm(session);
        var result = await Submit(session, id, token);
        Eq("notVerified", Str(result, "state"));
        Eq("unknown", Str(result, "observed"));
        Eq(JsonValueKind.Null, result.GetProperty("inventory").ValueKind);
        Check(!await Select(session, id), "pre-write row cannot be reused");
        Eq(1, simulated.WriteCalls);
        Eq(3, simulated.ReadCalls);
    }

    private static async Task RevokeAuthorizations()
    {
        foreach (string action in new[] { "cancel", "different row", "native navigation", "page clear" })
        {
            var simulated = new Simulation(Dock, Calendar);
            using var session = simulated.Open();
            var list = await Call(session, "startup.list");
            var (id, token, _) = await Arm(session, list);
            if (action == "cancel") Check(await Select(session, id), "reselect this row to cancel consent");
            if (action == "different row") Check(await Select(session, Id(Find(list, Calendar.Name))), "switch to unrelated row");
            if (action == "native navigation") session.InvalidateView();
            if (action == "page clear") Check((await Call(session, "startup.clear")).GetProperty("cleared").GetBoolean(), "clear acknowledgement");
            Eq("stale", Str(await Submit(session, id, token), "state"));
            Eq(0, simulated.WriteCalls);
            if (action is "native navigation" or "page clear")
                Check(!await Select(session, id), "page invalidation revokes rows as well as consent");
        }
    }

    private static async Task StaleList()
    {
        var simulated = new Simulation(Dock);
        using var session = simulated.Open();
        using var gate = new Gate();
        simulated.OnRead = at => { if (at == 1) gate.Wait(); };
        var stale = Call(session, "startup.list");
        try
        {
            await gate.Entered.Task.WaitAsync(Deadline);
            session.InvalidateView();
            simulated.Items = [Calendar];
            var active = await Call(session, "startup.list");
            Check(await Select(session, Id(Find(active, Calendar.Name))), "current list can be selected");
        }
        finally { gate.Release(); }
        await Throws<OperationCanceledException>(() => stale);
        Eq(0, simulated.WriteCalls);
    }

    private static async Task PreWriteSelection()
    {
        var simulated = new Simulation(Dock, Calendar);
        using var session = simulated.Open();
        using var gate = new Gate();
        simulated.OnRead = at => { if (at == 2) gate.Wait(); };
        var list = await Call(session, "startup.list");
        var (id, token, _) = await Arm(session, list);
        var inFlight = Submit(session, id, token);
        try
        {
            await gate.Entered.Task.WaitAsync(Deadline);
            Check(Str(await Submit(session, id, token), "state") != "verified", "repeat click cannot join the first submission");
            string other = Id(Find(list, Calendar.Name));
            Check(await Select(session, other), "switch rows while old confirmation is pending");
            Check((await Call(session, "startup.prepare", new { id = other })).GetProperty("confirmation").ValueKind == JsonValueKind.Null,
                "a new confirmation cannot overlap the unresolved writer");
        }
        finally { gate.Release(); }
        var result = await inFlight.WaitAsync(Deadline);
        Eq("stale", Str(result, "state"));
        Eq(JsonValueKind.Null, result.GetProperty("inventory").ValueKind);
        Eq(0, simulated.WriteCalls);
    }

    private static async Task PostWriteNavigation()
    {
        using var gate = new Gate();
        var permissionToReconcile = new CancellationTokenSource();
        var simulated = new Simulation(Dock)
        {
            AfterApply = self =>
            {
                gate.Wait();
                self.Items = [Dock with { Switch = new(StartupState.Disabled, true, "", "after-write") }];
                return new(true, "");
            }
        };
        using (permissionToReconcile)
        using (var session = simulated.Open())
        {
            var (id, token, _) = await Arm(session);
            var inFlight = Call(session, "startup.submit", new { id, token }, permissionToReconcile.Token);
            try
            {
                await gate.Entered.Task.WaitAsync(Deadline);
                session.InvalidateView();
                permissionToReconcile.Cancel();
            }
            finally { gate.Release(); }
            var result = await inFlight.WaitAsync(Deadline);
            Eq("stale", Str(result, "state"));
            Eq(JsonValueKind.Null, result.GetProperty("inventory").ValueKind);
            Eq(1, simulated.WriteCalls);
            Eq(3, simulated.ReadCalls);
            Eq("disabled", Str(Find(await Call(session, "startup.list"), Dock.Name), "status"));
        }
    }

    private static async Task WireBoundary()
    {
        var simulated = new Simulation(Dock);
        using var session = simulated.Open();
        var (id, token, _) = await Arm(session);
        await Throws<ArgumentException>(() => Call(session, "startup.submit", new { id, token, desired = "disabled" }));
        await Throws<ArgumentException>(() => Call(session, "startup.submit", new { id, token, registry = @"HKCU\Test" }));
        await Throws<ArgumentException>(() => Call(session, "startup.settings", new { id, uri = "ms-settings:about" }));
        await Throws<ArgumentException>(() => Call(session, "startup.settings", new { id = "C:\\not-an-id" }));
        await Throws<ArgumentException>(() => Call(session, "native.open", new { module = "startup" }));
        using var duplicates = JsonDocument.Parse("""{"id":"11111111111111111111111111111111","id":"11111111111111111111111111111111"}""");
        await Throws<ArgumentException>(() => session.ExecuteAsync("startup.select", duplicates.RootElement, CancellationToken.None));
        Eq("stale", Str(await Submit(session, new string('0', 32), token), "state"));
        Eq("stale", Str(await Submit(session, id, new string('0', 32)), "state"));
        Eq(0, simulated.WriteCalls);
        Eq(0, simulated.Settings.Count);
    }

    private static StartupItem Item(string name, StartupState state, string snapshot) =>
        new(name, new(StartupAttributionSource.SelfReportedVersion, "测试软件", "测试厂商"), "当前用户 · 样本 Run", "只影响下次登录此入口。", "已读到 EXE 版本信息；签名未验证。")
        {
            Target = new(StartupSourceKind.UserRun, "private fixture " + name, new string('A', 64)),
            Switch = new(state, true, "", snapshot)
        };

    private sealed class Simulation(params StartupItem[] items)
    {
        internal volatile StartupItem[] Items = items;
        internal List<string> Settings { get; } = [];
        internal Action<int>? OnRead { get; set; }
        internal Func<Simulation, StartupChangeResult>? AfterApply { get; init; }
        internal int ReadCalls, WriteCalls;
        internal StartupTarget? AppliedTarget;
        internal string? AppliedSnapshot;
        internal StartupState AppliedState;

        internal DesktopStartupSession Open() => new(Read, Apply, Settings.Add);

        private StartupInventory Read(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            int at = Interlocked.Increment(ref ReadCalls);
            OnRead?.Invoke(at);
            return new(Items, ["样本：有一个来源读取不完整。"]);
        }

        private StartupChangeResult Apply(StartupItem item, StartupState desired, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref WriteCalls);
            AppliedTarget = item.Target;
            AppliedSnapshot = item.Switch.Snapshot;
            AppliedState = desired;
            if (AfterApply is not null) return AfterApply(this);
            Items = Items.Select(x => x.Target == item.Target
                ? x with { Switch = new(desired, true, "", "approval-after") }
                : x).ToArray();
            return new(true, "fixture return is not terminal evidence");
        }
    }

    private sealed class Gate : IDisposable
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _released = new(false);

        internal void Wait()
        {
            Entered.TrySetResult();
            if (!_released.Wait(Deadline)) throw new TimeoutException("in-memory gate was not released");
        }

        internal void Release() => _released.Set();
        public void Dispose() => _released.Dispose();
    }

    private static async Task<(string Id, string Token, JsonElement Details)> Arm(DesktopStartupSession session, JsonElement? list = null)
    {
        var rows = list ?? await Call(session, "startup.list");
        string id = Id(Find(rows, Dock.Name));
        Check(await Select(session, id), "row must be selected");
        var prepared = await Call(session, "startup.prepare", new { id });
        Eq("ready", Str(prepared, "state"));
        var confirmation = prepared.GetProperty("confirmation");
        string token = Str(confirmation, "token") ?? throw new InvalidOperationException("missing token");
        Check(IsOpaque(token), "token must be opaque");
        return (id, token, confirmation);
    }

    private static async Task<bool> Select(DesktopStartupSession session, string id) =>
        (await Call(session, "startup.select", new { id })).GetProperty("selected").GetBoolean();

    private static Task<JsonElement> Submit(DesktopStartupSession session, string id, string token) =>
        Call(session, "startup.submit", new { id, token });

    private static async Task<JsonElement> Call(DesktopStartupSession session, string op, object? args = null,
        CancellationToken token = default) =>
        JsonSerializer.SerializeToElement(await session.ExecuteAsync(op, JsonSerializer.SerializeToElement(args ?? new { }), token), Wire);

    private static JsonElement Find(JsonElement reply, string name) => reply.GetProperty("rows").EnumerateArray()
        .Single(row => Str(row, "name") == name);
    private static string? Str(JsonElement obj, string property) => obj.GetProperty(property).GetString();
    private static bool IsOpaque(string text) => text.Length == 32 && text.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');
    private static string Id(JsonElement row)
    {
        string id = Str(row, "id") ?? throw new InvalidOperationException("missing row ID");
        Check(IsOpaque(id), "row ID is opaque");
        return id;
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }

    private static void Eq<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"expected {expected ?? (object)"null"}, got {actual ?? (object)"null"}");
    }

    private static async Task Throws<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"expected {typeof(T).Name}");
    }
}

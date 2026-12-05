using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Security;

namespace FolderLens;

internal enum StartupSourceKind { UserRun, MachineRun64, MachineRun32, UserFolder, CommonFolder, ManagedService, ManagedTask }
internal enum StartupState { Unknown, Enabled, Disabled }

internal sealed record StartupTarget(StartupSourceKind Source, string RawName, string Fingerprint);
internal sealed record StartupFlag(StartupState State, bool CanChange, string Reason, string? Snapshot);
internal sealed record StartupChangeResult(bool Success, string Message);

internal enum StartupApprovalReadKind { Missing, Unsupported, Binary }
internal sealed record StartupApprovalValue(StartupApprovalReadKind Kind, byte[]? Bytes = null);

internal interface IStartupApprovalAccess : IDisposable
{
    StartupApprovalValue Read();
    void Write(byte[] bytes);
}

internal static partial class StartupSwitches
{
    private const string StaleTarget = "启动入口已变化或无法重新核对；未更改，请刷新后确认。";
    private const string StaleApproval = "启动批准记录已变化或无法重新核对；未更改，请刷新后确认。";
    private const string NoPermission = "当前账户没有写入此范围的启动批准记录所需的权限；不会提升权限。";
    private const string Unverified = "未能确认写入结果或原入口仍一致；未尝试覆盖或回退。请刷新核查。";
    // This native-only witness is deliberately not a hex-encoded approval value.
    private const string DefaultRunSnapshot = "missing:classic-run-v1";
    private const string DefaultRunReason = "已开启（默认，尚未写入批准记录）。";

    internal static StartupFlag Inspect(StartupTarget target, CancellationToken token) =>
        InspectCore(target, OpenApproval, PolicyReason, token, StartupCatalog.PinTarget);

    internal static StartupChangeResult Apply(StartupItem item, StartupState desired, CancellationToken token,
        ManagedServiceRestoreStore restores) =>
        item.Target is { } target && item.Switch is { } expected
            ? IsManaged(target.Source) ? ApplyManaged(item, desired, token, restores) :
                ApplyCore(target, expected, desired, StartupCatalog.PinTarget, OpenApproval, PolicyReason, token)
            : new(false, "此入口没有可核对的状态；未更改。");

    internal static StartupFlag InspectCore(StartupTarget target,
        Func<StartupTarget, bool, IStartupApprovalAccess?> openApproval,
        Func<StartupTarget, CancellationToken, string?> policyReason, CancellationToken token,
        Func<StartupTarget, CancellationToken, IDisposable?>? pinTarget = null)
    {
        token.ThrowIfCancellationRequested();
        if (!IsSupportedTarget(target)) return Unknown("不是可核对的经典启动入口。");
        StartupFlag flag;
        try
        {
            if (policyReason(target, token) is { } restricted) return Unknown(restricted);
            token.ThrowIfCancellationRequested();
            using var read = openApproval(target, false);
            if (read is null) return Unknown("找不到已存在的启动批准位置，无法确认默认状态。");
            var observed = read.Read();
            if (IsMissing(observed) && IsClassicRun(target) && pinTarget is not null)
                return InspectDefaultRun(target, read, openApproval, pinTarget, token);
            flag = Decode(observed);
        }
        catch (Exception ex) when (IsAccessFailure(ex))
        {
            return Unknown(IsDenied(ex) ? "当前账户没有读取启动批准记录所需的权限。" : "无法安全读取启动批准记录。");
        }

        if (flag.Snapshot is null) return flag;
        try
        {
            token.ThrowIfCancellationRequested();
            using var write = openApproval(target, true);
            if (write is null || Decode(write.Read()).Snapshot != flag.Snapshot)
                return Unknown("启动批准记录在检查时发生变化，请刷新。");
            return flag with { CanChange = true };
        }
        catch (Exception ex) when (IsAccessFailure(ex))
        {
            return flag with { Reason = IsDenied(ex) ? NoPermission : "无法安全取得启动批准记录的写入权限。" };
        }
    }

    private static StartupFlag InspectDefaultRun(StartupTarget target, IStartupApprovalAccess read,
        Func<StartupTarget, bool, IStartupApprovalAccess?> openApproval,
        Func<StartupTarget, CancellationToken, IDisposable?> pinTarget, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            using var pinned = pinTarget(target, token);
            if (pinned is null) return Unknown(StaleTarget);
            // The existing read handle only proves absence of this value, not absence
            // of the key. Probe the same fixed ordinary key with query + set rights.
            using var write = openApproval(target, true);
            if (write is null || !IsMissing(write.Read()) || !IsMissing(read.Read()))
                return Unknown("无法核对现有启动批准位置或未记录状态，请刷新。");
            token.ThrowIfCancellationRequested();
            return new(StartupState.Enabled, true, DefaultRunReason, DefaultRunSnapshot);
        }
        catch (Exception ex) when (IsAccessFailure(ex))
        {
            return Unknown(IsDenied(ex) ? NoPermission : "无法安全核对当前启动批准记录。");
        }
    }

    internal static bool IsDefaultRun(StartupFlag flag) =>
        flag.State == StartupState.Enabled && flag.Snapshot == DefaultRunSnapshot;

    internal static StartupChangeResult ApplyCore(StartupTarget target, StartupFlag expected, StartupState desired,
        Func<StartupTarget, CancellationToken, IDisposable?> pinTarget,
        Func<StartupTarget, bool, IStartupApprovalAccess?> openApproval,
        Func<StartupTarget, CancellationToken, string?> policyReason, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsSupportedTarget(target) || !expected.CanChange || expected.Snapshot is null ||
            expected.State is not (StartupState.Enabled or StartupState.Disabled) ||
            desired is not (StartupState.Enabled or StartupState.Disabled) || desired == expected.State ||
            (expected.Snapshot == DefaultRunSnapshot && (!IsClassicRun(target) || !IsDefaultRun(expected) ||
                desired != StartupState.Disabled)))
            return new(false, "此入口或请求的状态无法安全更改；未更改。");

        // A machine-wide mutex serializes FolderLens instances (including different sessions).
        // Other tools don't take this lock; Win32 has no registry value compare-and-set operation.
        // Never retry a write or overwrite a third-party change on post-write failure.
        bool attemptedWrite = false;
        try
        {
            using var gate = new Mutex(false, @"Global\FolderLens.ClassicStartupApproval.v1");
            if (!WaitForGate(gate, token)) return new(false, "另一个 FolderLens 正在更改启动设置；请稍后刷新。");
            try
            {
                token.ThrowIfCancellationRequested();
                if (policyReason(target, token) is { } restricted) return new(false, restricted);
                using var pinned = pinTarget(target, token);
                if (pinned is null) return new(false, StaleTarget);
                using var write = openApproval(target, true);
                if (write is null || !Matches(write.Read(), expected)) return new(false, StaleApproval);

                // This is the app's existing recognized Explorer record format, not
                // a public Windows ABI. The only new-value operation is first disable.
                byte[] replacement = new byte[12];
                replacement[0] = desired == StartupState.Enabled ? (byte)2 : (byte)3;
                if (desired == StartupState.Disabled)
                    BinaryPrimitives.WriteInt64LittleEndian(replacement.AsSpan(4), DateTime.UtcNow.ToFileTimeUtc());

                if (policyReason(target, token) is { } newlyRestricted) return new(false, newlyRestricted);
                using var repinned = pinTarget(target, token);
                if (repinned is null) return new(false, StaleTarget);
                using var visibleBefore = openApproval(target, false);
                if (visibleBefore is null || !Matches(visibleBefore.Read(), expected)) return new(false, StaleApproval);
                token.ThrowIfCancellationRequested();
                if (!Matches(write.Read(), expected)) return new(false, StaleApproval);
                attemptedWrite = true;
                write.Write(replacement.ToArray());

                // Once a write has been attempted, verify even if the view was closed/cancelled.
                using var verifiedTarget = pinTarget(target, CancellationToken.None);
                using var visible = openApproval(target, false);
                if (verifiedTarget is null || visible is null ||
                    !HasExactBytes(write.Read(), replacement) || !HasExactBytes(visible.Read(), replacement))
                    return new(false, Unverified);

                return new(true, desired == StartupState.Enabled ? "已启用此启动批准记录。" : "已禁用此启动批准记录。");
            }
            finally { gate.ReleaseMutex(); }
        }
        catch (Exception ex) when (IsAccessFailure(ex) || (attemptedWrite && ex is OperationCanceledException))
        {
            return new(false, attemptedWrite ? Unverified :
                IsDenied(ex) ? NoPermission : "无法安全访问或锁定启动批准记录；未更改。");
        }
    }

    private static bool WaitForGate(Mutex gate, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            token.ThrowIfCancellationRequested();
            try { if (gate.WaitOne(50)) return true; }
            catch (AbandonedMutexException) { return true; } // Lock acquired; all state is rechecked below.
        } while (timer.ElapsedMilliseconds < 2000);
        return false;
    }

    private static bool Matches(StartupApprovalValue read, StartupFlag expected)
    {
        if (IsDefaultRun(expected)) return IsMissing(read);
        var current = Decode(read);
        return current.State == expected.State && current.Snapshot is not null &&
            StringComparer.Ordinal.Equals(current.Snapshot, expected.Snapshot);
    }

    private static bool IsMissing(StartupApprovalValue read) =>
        read.Kind == StartupApprovalReadKind.Missing && read.Bytes is null;

    private static bool IsClassicRun(StartupTarget target) =>
        target.Source is StartupSourceKind.UserRun or StartupSourceKind.MachineRun64 or StartupSourceKind.MachineRun32;

    private static bool HasExactBytes(StartupApprovalValue read, byte[] expected) =>
        read.Kind == StartupApprovalReadKind.Binary && read.Bytes is { } actual && actual.AsSpan().SequenceEqual(expected);

    private static StartupFlag Decode(StartupApprovalValue value)
    {
        if (value.Kind == StartupApprovalReadKind.Missing)
            return Unknown("没有现有的启动批准记录，无法确认默认状态。");
        if (value.Kind != StartupApprovalReadKind.Binary || value.Bytes is not { Length: 12 } bytes ||
            bytes[1] != 0 || bytes[2] != 0 || bytes[3] != 0)
            return Unknown("启动批准记录的格式未识别，仅可查看入口。");

        long tail = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(4));
        StartupState state = bytes[0] switch
        {
            2 when tail == 0 => StartupState.Enabled,
            3 when tail > 0 && tail <= DateTime.MaxValue.ToFileTimeUtc() => StartupState.Disabled,
            _ => StartupState.Unknown
        };
        return state == StartupState.Unknown
            ? Unknown("启动批准状态未识别、由系统特殊处理或格式不兼容，仅可查看入口。")
            : new(state, false, "已核对现有的 Windows 启动批准记录；不代表程序当前运行状态。", Convert.ToHexString(bytes));
    }

    private static StartupFlag Unknown(string reason) => new(StartupState.Unknown, false, reason, null);

    private static bool IsSupportedTarget(StartupTarget target) =>
        target.Source is StartupSourceKind.UserRun or StartupSourceKind.MachineRun64 or StartupSourceKind.MachineRun32
            or StartupSourceKind.UserFolder or StartupSourceKind.CommonFolder &&
        target.RawName is { Length: > 0 and <= 240 } && !target.RawName.Contains('\0') &&
        !target.RawName.Contains('\\') && !target.RawName.Contains('/') &&
        target.Fingerprint is { Length: 64 } && target.Fingerprint.All(char.IsAsciiHexDigit);

    private static bool IsDenied(Exception ex) =>
        ex is UnauthorizedAccessException or SecurityException or Win32Exception { NativeErrorCode: 5 };

    private static bool IsAccessFailure(Exception ex) =>
        ex is Win32Exception or IOException or UnauthorizedAccessException or SecurityException or
            NotSupportedException or EntryPointNotFoundException or DllNotFoundException or WaitHandleCannotBeOpenedException;
}

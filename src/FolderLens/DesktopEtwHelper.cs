using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal sealed record DesktopEtwStart(DesktopEtwLease? Lease, DesktopEtwStatus Status);

internal static class DesktopEtwHelper
{
    internal const string Mode = "--network-observer";
    private const int ErrorCancelled = 1223;
    private static readonly TimeSpan HandshakeTime = TimeSpan.FromSeconds(9);
    private static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(750);

    internal static string StatusMessage(DesktopEtwStatus status) => status switch
    {
        DesktopEtwStatus.Ready => "只读辅助采集已连接。",
        DesktopEtwStatus.Waiting => "只读辅助采集已连接，等待可识别的事件；进程速率暂未知。",
        DesktopEtwStatus.Interrupted => "只读辅助采集有事件丢失或采样中断；本段速率未知。",
        DesktopEtwStatus.PermissionDenied => "系统未允许只读辅助进程开启网络 ETW；保留 TCP 连接视图。",
        DesktopEtwStatus.Unavailable => "只读辅助采集未连接或已停止；保留 TCP 连接视图。",
        DesktopEtwStatus.Unsupported => "此 Windows 版本不支持所需的网络 ETW 接口；保留 TCP 连接视图。",
        DesktopEtwStatus.Cancelled => "未确认管理员授权；保留 TCP 连接视图。",
        DesktopEtwStatus.UntrustedLocation => "当前安装位置或运行环境未通过保护校验，未请求管理员授权，继续显示 TCP 连接数。",
        _ => "只读辅助采集不可用；保留 TCP 连接视图。"
    };

    // A read-only UI hint; no handle or authorization survives this check.
    internal static DesktopEtwStatus PreflightInstall(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
            return DesktopEtwStatus.Unsupported;
        using var install = DesktopEtwInstall.TryPin(token);
        token.ThrowIfCancellationRequested();
        return install is null ? DesktopEtwStatus.UntrustedLocation : DesktopEtwStatus.Ready;
    }

    // Called only by the host after an observed permission denial, explicit user
    // confirmation and page/epoch validation. Neither startup nor Read can elevate.
    internal static async Task<DesktopEtwStart> TryStartAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
            return new(null, DesktopEtwStatus.Unsupported);
        DesktopEtwInstall? install = await Task.Run(() => DesktopEtwInstall.TryPin(token), token).ConfigureAwait(false);
        if (install is null) return new(null, DesktopEtwStatus.UntrustedLocation);

        NamedPipeServerStream? server = null;
        Process? helper = null;
        try
        {
            Guid nonce = Guid.NewGuid();
            server = DesktopEtwPipe.CreateServer(DesktopEtwPipe.PipeName(nonce));
            using var leavePage = token.Register(static state => ((NamedPipeServerStream)state!).Dispose(), server);
            using var parent = OpenExactProcess(Environment.ProcessId, install.Exe, out long created);
            if (parent is null) return new(null, DesktopEtwStatus.Unavailable);

            var info = new ProcessStartInfo(install.Exe)
            {
                WorkingDirectory = install.Directory,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            info.ArgumentList.Add(Mode);
            info.ArgumentList.Add(nonce.ToString("N"));
            info.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            info.ArgumentList.Add(created.ToString(CultureInfo.InvariantCulture));
            Task<Process?> launch = Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                return Process.Start(info);
            });
            try { helper = await launch.WaitAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // The system consent dialog is not ours to dismiss. The retirement
                // already closes the only pipe; retain proof handles until ShellExecute
                // returns, without delaying the page or allowing a late child to collect.
                DesktopEtwInstall retained = install;
                install = null;
                _ = ReleaseLateLaunchAsync(launch, retained);
                throw;
            }
            token.ThrowIfCancellationRequested();
            if (helper is null || helper.HasExited) return new(null, DesktopEtwStatus.Unavailable);

            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
            handshake.CancelAfter(HandshakeTime);
            await server.WaitForConnectionAsync(handshake.Token).ConfigureAwait(false);
            if (!DesktopEtwPipe.IsPeer(server.SafePipeHandle, helper.Id, serverSide: true) || helper.HasExited)
                return new(null, DesktopEtwStatus.Unavailable);
            DesktopEtwFrame? first = await DesktopEtwProtocol.ReadAsync(server, handshake.Token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (first is null) return new(null, DesktopEtwStatus.Unavailable);
            if (first.Status is not (DesktopEtwStatus.Ready or DesktopEtwStatus.Waiting))
                return new(null, first.Status);

            // Once the page gets the lease, closing it synchronously closes the
            // pipe. On leave during this handoff the token still closes the pipe.
            var lease = new DesktopEtwLease(server, helper, first);
            server = null;
            helper = null;
            return new(lease, first.Status);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            token.ThrowIfCancellationRequested();
            return new(null, DesktopEtwStatus.Cancelled);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidDataException or UnauthorizedAccessException or
            InvalidOperationException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            return new(null, DesktopEtwStatus.Unavailable);
        }
        finally
        {
            server?.Dispose();
            // Do not terminate processes as a cleanup fallback. The child owns its
            // ETW and exits after its local pipe endpoint or verified parent closes.
            helper?.Dispose();
            install?.Dispose();
        }
    }

    private static async Task ReleaseLateLaunchAsync(Task<Process?> launch, DesktopEtwInstall install)
    {
        using (install)
        {
            try { using var process = await launch.ConfigureAwait(false); }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or OperationCanceledException)
            { } // consent declined, executable unavailable, or retired before launch
        }
    }

    internal static int RunChild(string[] args)
    {
        if (args is not [Mode, var n, var p, var c] ||
            !Guid.TryParseExact(n, "N", out var nonce) || nonce == Guid.Empty || n != nonce.ToString("N") ||
            !int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid <= 4 ||
            !long.TryParse(c, NumberStyles.None, CultureInfo.InvariantCulture, out long created) || created <= 0 ||
            !IsElevated() || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
            return 2;
        try { return RunChildAsync(nonce, pid, created).GetAwaiter().GetResult(); }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or
            OperationCanceledException or InvalidOperationException) { return 3; }
    }

    private static async Task<int> RunChildAsync(Guid nonce, int pid, long created)
    {
        using var handshake = new CancellationTokenSource(HandshakeTime);
        using var install = DesktopEtwInstall.TryPin(handshake.Token);
        if (install is null) return 2;
        using var parent = OpenExactProcess(pid, install.Exe, out long actualStart);
        if (parent is null || actualStart != created || !SameAccount(parent)) return 2;
        using var pipe = DesktopEtwPipe.CreateClient(DesktopEtwPipe.PipeName(nonce));
        await pipe.ConnectAsync(handshake.Token).ConfigureAwait(false);
        if (!DesktopEtwPipe.IsPeer(pipe.SafePipeHandle, pid, serverSide: false) ||
            !DesktopEtwPipe.IsConnected(pipe.SafePipeHandle) || !Alive(parent))
            return 2;

        // All launch and peer checks precede any call into ETW. The child has no
        // product/UI host and no inbound pipe capability or instruction parser.
        using var source = new AppTrafficSource();
        await DesktopEtwPipe.PublishAsync(pipe, () => Alive(parent),
            token => ToFrame(source.ReadObserver(token)), SampleInterval).ConfigureAwait(false);
        return 0;
    }

    private static DesktopEtwFrame ToFrame(AppTrafficReading reading)
    {
        DesktopEtwStatus status = reading.ObserverState switch
        {
            AppTrafficObserverState.Ready => DesktopEtwStatus.Ready,
            AppTrafficObserverState.Waiting => DesktopEtwStatus.Waiting,
            AppTrafficObserverState.Interrupted => DesktopEtwStatus.Interrupted,
            AppTrafficObserverState.PermissionDenied => DesktopEtwStatus.PermissionDenied,
            AppTrafficObserverState.Unsupported => DesktopEtwStatus.Unsupported,
            _ => DesktopEtwStatus.Unavailable
        };
        DesktopEtwCounter[] rows = status == DesktopEtwStatus.Ready
            ? reading.Rows.Where(row => row.Uploaded.HasValue && row.Downloaded.HasValue)
                .Select(row => new DesktopEtwCounter(row.Pid, row.StartKey, row.Uploaded!.Value, row.Downloaded!.Value)).ToArray()
            : [];
        return new(status, rows);
    }

    internal static SafeProcessHandle? OpenExactProcess(int pid, string path, out long created)
    {
        created = 0;
        const uint queryAndWait = 0x00101000;
        var handle = OpenProcess(queryAndWait, false, pid);
        if (!handle.IsInvalid && Alive(handle) && GetProcessTimes(handle, out long start, out _, out _, out _))
        {
            var buffer = new char[32768];
            int count = buffer.Length;
            if (start > 0 && QueryFullProcessImageNameW(handle, 0, buffer, ref count) &&
                buffer.AsSpan(0, count).Equals(path.AsSpan(), StringComparison.OrdinalIgnoreCase) && Alive(handle))
            {
                created = start;
                return handle;
            }
        }
        handle.Dispose();
        return null;
    }

    internal static bool Alive(SafeProcessHandle process) => WaitForSingleObject(process, 0) == 0x102;

    internal static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        return GetTokenInformation(identity.AccessToken, 20 /* TokenElevation */, out int elevated, 4, out uint length) &&
            length == 4 && elevated == 1;
    }

    internal static bool SameAccount(SafeProcessHandle process)
    {
        if (!OpenProcessToken(process, 8 /* TOKEN_QUERY */, out var token)) return false;
        using (token)
        using (var parent = new WindowsIdentity(token.DangerousGetHandle()))
        using (var child = WindowsIdentity.GetCurrent(TokenAccessLevels.Query))
            return parent.User is { } expected && child.User is { } current && expected.Equals(current);
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle handle, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle handle, int flags, [Out] char[] image, ref int length);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle handle, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out int data, uint size, out uint returned);
}

using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text;

namespace FolderLens;

// An isolated one-shot capture lane; it is not an elevated desktop host.
// The child only writes a receipt. The pipe never accepts a command or argument.
internal static class SystemMaintenanceDismHelper
{
    internal const string Mode = "--maintenance-dism-analyze";
    private const uint Magic = 0x31414D46; // FMA1, dedicated frame not shared with network ETW
    private const int HeaderBytes = 13, ErrorCancelled = 1223;
    private static readonly TimeSpan HandshakeTime = TimeSpan.FromSeconds(9);
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static string PipeName(Guid nonce) => "FolderLens.Maintenance.DismAnalyze." + nonce.ToString("N");

    internal static async Task<MaintenanceProcessResult> RunParentAsync(Func<bool> authorizeLaunch, Action<string> progress)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return new("unavailable", null);
        Process? helper = null;
        NamedPipeServerStream? pipe = null;
        bool helperExited = false, settled = false;
        try
        {
            using var preflight = new CancellationTokenSource(HandshakeTime);
            // Refuse portable/current-user layouts. The native startup loader runs
            // before Main, so pin the EXE and all runtime inputs, not only the EXE.
            using var install = DesktopEtwInstall.TryPin(preflight.Token);
            if (install is null) return new("untrustedLocation", null);
            using var parent = DesktopEtwHelper.OpenExactProcess(Environment.ProcessId, install.Exe, out long created);
            if (parent is null) return new("unavailable", null);
            Guid nonce = Guid.NewGuid();
            pipe = DesktopEtwPipe.CreateServer(PipeName(nonce));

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
            progress("正在等待 Windows 管理员授权，仅分析组件存储…");
            if (!authorizeLaunch()) return new("notStarted", null);
            helper = Process.Start(info);
            if (helper is null) return new("unavailable", null);

            using var handshake = new CancellationTokenSource(HandshakeTime);
            await pipe.WaitForConnectionAsync(handshake.Token).ConfigureAwait(false);
            if (!DesktopEtwPipe.IsPeer(pipe.SafePipeHandle, helper.Id, serverSide: true))
                return new("unavailable", null);
            using var peer = DesktopEtwHelper.OpenExactProcess(helper.Id, install.Exe, out _);
            if (peer is null) return new("unavailable", null);

            progress("正在读取 WinSxS 组件存储报告；取消等待不会停止已经开始的分析。");
            var result = await ReadAsync(pipe, CancellationToken.None).ConfigureAwait(false);
            await helper.WaitForExitAsync().ConfigureAwait(false);
            helperExited = true;
            if (helper.ExitCode != 0 || result is null) return new("unavailable", null);
            settled = result.Status != "failed";
            return result;
        }
        catch (Win32Exception error) when (helper is null && error.NativeErrorCode == ErrorCancelled)
        { return new("denied", null); }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or
            InvalidOperationException or OperationCanceledException or ArgumentException)
        { return new("unavailable", null); }
        finally
        {
            pipe?.Dispose();
            // A retired UI or disconnection cannot spawn a second maintenance
            // process while this one might still be running. No code kills DISM.
            if (helper is not null)
            {
                try
                {
                    if (!helperExited) await helper.WaitForExitAsync().ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or Win32Exception or InvalidOperationException)
                { settled = false; }
                finally
                {
                    // When the channel disappears or a child cannot verify
                    // native process completion, do not submit another operation.
                    if (!settled) SystemMaintenanceProcessRunner.LockAfterUncertainLaunch();
                    helper.Dispose();
                }
            }
        }
    }

    internal static bool TryReadArguments(string[] args, out Guid nonce, out int parentPid, out long created)
    {
        nonce = default;
        parentPid = default;
        created = default;
        return args is [Mode, var n, var p, var c] &&
            Guid.TryParseExact(n, "N", out nonce) && nonce != Guid.Empty && n == nonce.ToString("N") &&
            int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out parentPid) && parentPid > 4 &&
            p == parentPid.ToString(CultureInfo.InvariantCulture) &&
            long.TryParse(c, NumberStyles.None, CultureInfo.InvariantCulture, out created) && created > 0 &&
            c == created.ToString(CultureInfo.InvariantCulture);
    }

    internal static int RunChild(string[] args)
    {
        if (!TryReadArguments(args, out var nonce, out int parentPid, out long created) ||
            !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            return 2;
        try
        {
            return DesktopEtwHelper.IsElevated()
                ? RunChildAsync(nonce, parentPid, created).GetAwaiter().GetResult()
                : 2;
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or
            InvalidOperationException or OperationCanceledException or ArgumentException)
        { return 3; }
    }

    private static async Task<int> RunChildAsync(Guid nonce, int parentPid, long created)
    {
        using var handshake = new CancellationTokenSource(HandshakeTime);
        using var install = DesktopEtwInstall.TryPin(handshake.Token);
        if (install is null) return 2;
        using var parent = DesktopEtwHelper.OpenExactProcess(parentPid, install.Exe, out long actualCreated);
        if (parent is null || actualCreated != created || !DesktopEtwHelper.SameAccount(parent)) return 2;
        using var pipe = DesktopEtwPipe.CreateClient(PipeName(nonce));
        await pipe.ConnectAsync(handshake.Token).ConfigureAwait(false);
        if (!AuthorizedPeer()) return 2;

        MaintenanceProcessResult result = await SystemMaintenanceProcessRunner.CaptureElevatedAnalysisAsync(AuthorizedPeer)
            .ConfigureAwait(false);
        using var write = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await pipe.WriteAsync(Encode(result), write.Token).ConfigureAwait(false);
        return 0;

        bool AuthorizedPeer() => !handshake.IsCancellationRequested && DesktopEtwHelper.Alive(parent) &&
            DesktopEtwPipe.IsPeer(pipe.SafePipeHandle, parentPid, serverSide: false) &&
            DesktopEtwPipe.IsConnected(pipe.SafePipeHandle);
    }

    internal static byte[] Encode(MaintenanceProcessResult result)
    {
        bool exited = result is { Status: "exited", ExitCode: not null };
        string text = exited && result is { ExitCode: 0, Output: { Length: <= SystemMaintenanceProcessRunner.OutputLimit } output }
            && Utf8.GetByteCount(output) <= SystemMaintenanceProcessRunner.OutputLimit ? output : "";
        int length = Utf8.GetByteCount(text);
        byte[] frame = new byte[HeaderBytes + length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, Magic);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), length);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(8), exited ? result.ExitCode!.Value : 0);
        frame[12] = exited ? (byte)1 : result.Status == "failed" ? (byte)2 : (byte)0;
        Utf8.GetBytes(text, frame.AsSpan(HeaderBytes));
        return frame;
    }

    // Reads a whole bounded frame, including EOF. A partial body, extra bytes,
    // nonzero-exit report or invalid UTF-8 must not become a parsed observation.
    internal static async Task<MaintenanceProcessResult?> ReadAsync(Stream pipe, CancellationToken token)
    {
        try
        {
            byte[] header = new byte[HeaderBytes];
            await pipe.ReadExactlyAsync(header, token).ConfigureAwait(false);
            int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
            int exit = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
            bool exited = header[12] == 1;
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic || header[12] > 2 ||
                length is < 0 or > SystemMaintenanceProcessRunner.OutputLimit ||
                (!exited && exit != 0) || ((!exited || exit != 0) && length != 0)) return null;
            byte[] bytes = new byte[length];
            await pipe.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            if (await pipe.ReadAsync(header.AsMemory(0, 1), token).ConfigureAwait(false) != 0) return null;
            return exited ? new("exited", exit, length == 0 ? null : Utf8.GetString(bytes))
                : new(header[12] == 2 ? "failed" : "unavailable", null);
        }
        catch (Exception error) when (error is IOException or DecoderFallbackException)
        { return null; }
    }
}

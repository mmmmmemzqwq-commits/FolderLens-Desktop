using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal static class DesktopEtwPipe
{
    internal static string PipeName(Guid nonce) => "FolderLens.Network.Observer." + nonce.ToString("N");

    internal static NamedPipeServerStream CreateServer(string name)
    {
        using var user = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        string sid = user.User?.Value ?? throw new UnauthorizedAccessException();
        // Grant the same Windows account only write-data/access-attributes/synchronize.
        // In particular no FILE_CREATE_PIPE_INSTANCE or impersonation-capable connection.
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW("D:P(A;;0x00100082;;;" + sid + ")", 1,
            out nint descriptor, 0))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            var attributes = new SecurityAttributes
            {
                Size = (uint)Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor
            };
            const uint accessInbound = 1, firstInstance = 0x00080000, overlapped = 0x40000000, rejectRemote = 8;
            var handle = CreateNamedPipeW(@"\\.\pipe\" + name, accessInbound | firstInstance | overlapped,
                rejectRemote, 1, 0, 64 * 1024, 0, ref attributes);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastPInvokeError();
                handle.Dispose();
                throw new Win32Exception(error);
            }
            try { return new NamedPipeServerStream(PipeDirection.In, isAsync: true, isConnected: false, handle); }
            catch { handle.Dispose(); throw; }
        }
        finally { LocalFree(descriptor); }
    }

    internal static NamedPipeClientStream CreateClient(string name) =>
        new(".", name, PipeAccessRights.WriteData | PipeAccessRights.ReadAttributes | PipeAccessRights.Synchronize,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);

    internal static bool IsPeer(SafePipeHandle pipe, int expectedPid, bool serverSide)
    {
        uint pid;
        bool available = serverSide ? GetNamedPipeClientProcessId(pipe, out pid) : GetNamedPipeServerProcessId(pipe, out pid);
        return available && pid == expectedPid;
    }

    internal static bool IsConnected(SafePipeHandle pipe)
    {
        const uint pipeLocalInformation = 24;
        // The NPFS local endpoint state is a local synchronous metadata query, even on
        // an overlapped handle; no read, write, command or remote message is involved.
        int status = NtQueryInformationFile(pipe, out _, out var data, 40, pipeLocalInformation);
        return status == 0 && data.Configuration == 0 /* inbound only */ &&
            data.State == 3 /* connected */ && data.End == 0 /* client end */;
    }

    internal static async Task PublishAsync(NamedPipeClientStream pipe, Func<bool> parentAlive,
        Func<CancellationToken, DesktopEtwFrame> sample, TimeSpan interval)
    {
        using var shutdown = new CancellationTokenSource();
        Task watch = WatchAsync();
        try
        {
            while (!shutdown.IsCancellationRequested)
            {
                DesktopEtwFrame frame = sample(shutdown.Token);
                using var writeBudget = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
                writeBudget.CancelAfter(TimeSpan.FromSeconds(3));
                await pipe.WriteAsync(DesktopEtwProtocol.Encode(frame), writeBudget.Token).ConfigureAwait(false);
                if (frame.Status is DesktopEtwStatus.PermissionDenied or DesktopEtwStatus.Unavailable or DesktopEtwStatus.Unsupported)
                    return;
                await Task.Delay(interval, shutdown.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        finally
        {
            await shutdown.CancelAsync().ConfigureAwait(false);
            await watch.ConfigureAwait(false);
        }

        async Task WatchAsync()
        {
            try
            {
                while (parentAlive() && IsConnected(pipe.SafePipeHandle))
                    await Task.Delay(100, shutdown.Token).ConfigureAwait(false);
                await shutdown.CancelAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { internal uint Size; internal nint Descriptor; internal int Inherit; }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatus { internal nint Status; internal nuint Information; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PipeLocalInformation
    {
        internal uint Type, Configuration, MaxInstances, CurrentInstances, InboundQuota, DataAvailable,
            OutboundQuota, WriteAvailable, State, End;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision,
        out nint descriptor, nint size);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern nint LocalFree(nint memory);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipeW(string name, uint mode, uint pipeMode, uint maxInstances,
        uint outbound, uint inbound, uint timeout, ref SecurityAttributes attributes);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtQueryInformationFile(SafePipeHandle pipe, out IoStatus io, out PipeLocalInformation information,
        uint length, uint informationClass);
}

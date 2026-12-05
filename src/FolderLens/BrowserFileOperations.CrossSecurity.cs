using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal static partial class BrowserFileOperations
{
    private const uint DaclInformation = 4;

    private static byte[] ReadMoveDacl(SafeFileHandle item)
    {
        _ = GetMoveSecurity(item, DaclInformation, null, 0, out uint length);
        if (length is 0 or > 131072)
            throw NativeFailure("无法读取副本权限", Marshal.GetLastPInvokeError());
        byte[] bytes = new byte[length];
        if (!GetMoveSecurity(item, DaclInformation, bytes, length, out _))
            throw NativeFailure("无法读取副本权限", Marshal.GetLastPInvokeError());
        return bytes;
    }

    private static byte[] DenyMoveChanges(byte[] original)
    {
        var descriptor = new RawSecurityDescriptor(original, 0);
        var dacl = descriptor.DiscretionaryAcl ??
            throw new IOException("此目标没有可临时收紧和还原的访问权限。");
        // Prepend a non-inheriting deny ACE. This preserves existing read rights
        // without allowing new byte, stream, name, or metadata writes. A new
        // child/alternate stream is also an ordinary write to the base object.
        uint deny = WriteData | AppendData | WriteEa | WriteAttributes | DeleteAccess | 0x40u;
        dacl.InsertAce(0, new CommonAce(AceFlags.None, AceQualifier.AccessDenied,
            (int)deny, new SecurityIdentifier(WellKnownSidType.WorldSid, null), false, null));
        byte[] restricted = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(restricted, 0);
        return restricted;
    }

    private static void ApplyMoveDacl(SafeFileHandle item, byte[] descriptor)
    {
        // Set the DACL on exactly this opened object (no propagation to other
        // objects); its original inherited entries and protection are retained.
        if (!SetMoveSecurity(item, DaclInformation, descriptor))
            throw NativeFailure("无法设置或还原副本权限", Marshal.GetLastPInvokeError());
        if (!ReadMoveDacl(item).AsSpan().SequenceEqual(descriptor))
            throw new IOException("未能确认副本权限已经设置或还原。");
    }

    [DllImport("advapi32.dll", EntryPoint = "GetKernelObjectSecurity", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMoveSecurity(SafeFileHandle item, uint securityInformation, [Out] byte[]? descriptor,
        uint length, out uint needed);

    [DllImport("advapi32.dll", EntryPoint = "SetKernelObjectSecurity", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetMoveSecurity(SafeFileHandle item, uint securityInformation, byte[] descriptor);
}

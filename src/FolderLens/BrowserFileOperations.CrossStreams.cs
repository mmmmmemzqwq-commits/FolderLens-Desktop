using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal static partial class BrowserFileOperations
{
    private sealed record MoveStream(string Name, long Length, string Digest);

    private static unsafe MoveStream[] ReadMoveStreams(SafeFileHandle from, bool directory,
        CancellationToken token, SafeFileHandle? to = null)
    {
        const int headerSize = 20, bufferSize = 128 * 1024, maxStreams = 1024;
        using var bufferOwner = MemoryPool<byte>.Shared.Rent(bufferSize);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> header = stackalloc byte[headerSize];
        var streams = new Dictionary<string, MoveStream>(StringComparer.OrdinalIgnoreCase);
        var buffer = bufferOwner.Memory.Span;
        if (!GetStandard(from, 1, out var standard, 24) || standard.EndOfFile < 0)
            throw new IOException("无法核验文件数据的逻辑长度。");
        nint read = 0, write = 0;
        int offset = 0, bytes = 0;
        try
        {
            while (ReadExact(buffer, header, allowEof: true))
            {
                uint type = BinaryPrimitives.ReadUInt32LittleEndian(header);
                uint attributes = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
                long length = BinaryPrimitives.ReadInt64LittleEndian(header[8..]);
                int nameSize = BinaryPrimitives.ReadInt32LittleEndian(header[16..]);
                if (attributes != 0 || length < 0 || nameSize < 0 || nameSize > 65_536 || (nameSize & 1) != 0 ||
                    streams.Count >= maxStreams || type is not (1 or 4) ||
                    (type == 1 && (directory || nameSize != 0 || length != standard.EndOfFile)) ||
                    (type == 4 && nameSize < 14))
                    throw new IOException($"包含无法验证和完整迁移的数据流（类型 {type}、标记 0x{attributes:X}）。");
                byte[] descriptor = new byte[headerSize + nameSize];
                header.CopyTo(descriptor);
                _ = ReadExact(buffer, descriptor.AsSpan(headerSize), allowEof: false);
                string name = new(MemoryMarshal.Cast<byte, char>(descriptor.AsSpan(headerSize)));
                if (type == 4 && (!name.StartsWith(':') || !name.EndsWith(":$DATA", StringComparison.Ordinal) ||
                    name.AsSpan(1, name.Length - 7).ContainsAny("\\/:*?\"<>|") ||
                    name.AsSpan(1, name.Length - 7).ContainsAnyInRange('\0', '\u001f')))
                    throw new IOException("包含无法安全识别的备用数据流名称。");
                if (streams.ContainsKey(name))
                    throw new IOException("无法唯一识别备用数据流。");
                WriteBytes(descriptor);
                for (long remaining = length; remaining > 0;)
                {
                    if (!Fill(buffer))
                        throw new IOException("数据流在读回时提前结束。");
                    int take = (int)Math.Min(remaining, bytes - offset);
                    var segment = buffer.Slice(offset, take);
                    hash.AppendData(segment);
                    WriteBytes(segment);
                    offset += take;
                    remaining -= take;
                }
                streams.Add(name, new(name, length, Convert.ToHexString(hash.GetHashAndReset())));
            }
            if (!directory && standard.EndOfFile != 0 && !streams.ContainsKey(""))
                throw new IOException("没有读到文件的主数据流。");
            RequireCompleteMoveStreams(from, directory, standard.EndOfFile, streams);
            return streams.Values.OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
        }
        finally
        {
            if (write != 0)
                _ = BackupWrite(to!, null, 0, out _, true, false, ref write);
            if (read != 0)
                _ = BackupRead(from, null, 0, out _, true, false, ref read);
        }

        bool ReadExact(Span<byte> storage, Span<byte> destination, bool allowEof)
        {
            for (int done = 0; done < destination.Length;)
            {
                if (!Fill(storage))
                {
                    if (allowEof && done == 0)
                        return false;
                    throw new IOException("数据流标头在读回时不完整。");
                }
                int take = Math.Min(destination.Length - done, bytes - offset);
                storage.Slice(offset, take).CopyTo(destination[done..]);
                offset += take;
                done += take;
            }
            return true;
        }

        bool Fill(Span<byte> storage)
        {
            token.ThrowIfCancellationRequested();
            if (offset < bytes)
                return true;
            fixed (byte* data = storage)
            {
                if (!BackupRead(from, data, (uint)storage.Length, out uint count, false, false, ref read))
                    throw NativeFailure("无法读回待核验数据流", Marshal.GetLastPInvokeError());
                bytes = checked((int)count);
                offset = 0;
                return bytes > 0;
            }
        }

        void WriteBytes(ReadOnlySpan<byte> data)
        {
            if (to is null)
                return;
            fixed (byte* pointer = data)
            {
                if (!BackupWrite(to, pointer, (uint)data.Length, out uint count, false, false, ref write))
                    throw NativeFailure("无法复制待核验数据流", Marshal.GetLastPInvokeError());
                if (count != data.Length)
                    throw new IOException("没有完整复制数据流。");
            }
        }
    }

    private static unsafe void RequireCompleteMoveStreams(SafeFileHandle file, bool directory, long defaultLength,
        Dictionary<string, MoveStream> read)
    {
        // Independent filesystem enumeration makes it a failure, not success, if
        // BackupRead ever omits a named data stream (including an empty stream).
        const int streamInfo = 7, header = 24, maxSize = 4 * 1024 * 1024;
        for (int length = 4 * 1024; length <= maxSize; length *= 2)
        {
            using var owner = MemoryPool<byte>.Shared.Rent(length);
            Span<byte> bytes = owner.Memory.Span[..length];
            bytes.Clear();
            fixed (byte* buffer = bytes)
            {
                if (!GetMoveStreamList(file, streamInfo, buffer, (uint)length))
                {
                    int error = Marshal.GetLastPInvokeError();
                    if (error is 122 or 234)
                        continue;
                    if (error == 38 && directory && read.Count == 0)
                        return; // A directory may have no $DATA streams.
                    throw NativeFailure("无法枚举全部待核验数据流", error);
                }
            }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int offset = 0; ;)
            {
                Span<byte> entry = bytes[offset..];
                if (entry.Length < header)
                    throw new IOException("文件系统返回的数据流清单不完整。");
                int next = BinaryPrimitives.ReadInt32LittleEndian(entry);
                int nameLength = BinaryPrimitives.ReadInt32LittleEndian(entry[4..]);
                long dataLength = BinaryPrimitives.ReadInt64LittleEndian(entry[8..]);
                int available = next == 0 ? entry.Length : next;
                if (available < header || available > entry.Length || nameLength < 0 ||
                    (nameLength & 1) != 0 || nameLength > available - header || dataLength < 0)
                    throw new IOException("文件系统返回的数据流清单不完整。");
                if (nameLength == 0 && next == 0 && offset == 0 && directory && read.Count == 0)
                    return;
                string name = new(MemoryMarshal.Cast<byte, char>(entry.Slice(header, nameLength)));
                if (name == "::$DATA" && !directory && dataLength == defaultLength)
                    name = "";
                if (!seen.Add(name) ||
                    (!read.TryGetValue(name, out var stream) ? name.Length != 0 || dataLength != 0 : stream.Length != dataLength))
                    throw new IOException("文件系统报告的数据流与读回内容不一致。");
                if (next == 0)
                    break;
                offset += next;
            }
            if (read.Keys.Any(name => !seen.Contains(name)))
                throw new IOException("已读数据流与文件系统清单不一致。");
            return;
        }
        throw new IOException("文件系统的数据流清单过大，无法完整核验。");
    }

    private static void RequireMoveStreams(MoveStream[] expected, MoveStream[] actual)
    {
        if (!expected.AsSpan().SequenceEqual(actual))
            throw new IOException("数据流名称、长度或读回内容与完整复制时不同。");
    }

    private static SafeFileHandle LockMoveStream(string path, string name, DirectoryIdentity identity, uint sharing)
    {
        var stream = OpenMoveStream(@"\\?\" + path + name, ReadMoveData, sharing, 0, 3,
            0x02000000 | 0x00200000 | 0x00100000, 0);
        if (stream.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            stream.Dispose();
            throw NativeFailure("无法锁定备用数据流", error);
        }
        if (LocalDirectory.GetIdentity(stream) != identity)
        {
            stream.Dispose();
            throw new IOException("备用数据流已在同名位置被替换。");
        }
        return stream;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true,
        SetLastError = true)]
    private static extern SafeFileHandle OpenMoveStream(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool GetMoveStreamList(SafeFileHandle file, int information, byte* buffer, uint length);
}

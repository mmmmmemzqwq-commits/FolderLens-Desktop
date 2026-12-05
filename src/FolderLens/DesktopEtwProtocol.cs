using System.Buffers.Binary;

namespace FolderLens;

internal enum DesktopEtwStatus : byte
{
    Ready = 1, Waiting = 2, Interrupted = 3, PermissionDenied = 4, Unavailable = 5, Unsupported = 6,
    Cancelled = 7, UntrustedLocation = 8 // local launch results only
}

internal readonly record struct DesktopEtwCounter(int Pid, long StartKey, ulong Uploaded, ulong Downloaded);
internal sealed record DesktopEtwFrame(DesktopEtwStatus Status, DesktopEtwCounter[] Rows);

internal static class DesktopEtwProtocol
{
    private const uint Magic = 0x57455446; // FTEW
    private const ushort Version = 1;
    private const int HeaderSize = 12;
    private const int RowSize = 28;
    private const int MaxRows = 2048;

    internal static byte[] Encode(DesktopEtwFrame frame)
    {
        ValidateHeader(frame.Status, frame.Rows.Length);
        var bytes = new byte[HeaderSize + frame.Rows.Length * RowSize];
        var span = bytes.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span, Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..], Version);
        span[6] = (byte)frame.Status;
        BinaryPrimitives.WriteInt32LittleEndian(span[8..], frame.Rows.Length);
        var pids = new HashSet<int>();
        for (int index = 0; index < frame.Rows.Length; index++)
        {
            var row = frame.Rows[index];
            ValidateRow(row.Pid, row.StartKey, pids);
            var dst = span[(HeaderSize + index * RowSize)..];
            BinaryPrimitives.WriteInt32LittleEndian(dst, row.Pid);
            BinaryPrimitives.WriteInt64LittleEndian(dst[4..], row.StartKey);
            BinaryPrimitives.WriteUInt64LittleEndian(dst[12..], row.Uploaded);
            BinaryPrimitives.WriteUInt64LittleEndian(dst[20..], row.Downloaded);
        }
        return bytes;
    }

    internal static async ValueTask<DesktopEtwFrame?> ReadAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[HeaderSize];
        int first = await stream.ReadAsync(header, token).ConfigureAwait(false);
        if (first == 0) return null;
        try
        {
            await stream.ReadExactlyAsync(header.AsMemory(first), token).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic ||
                BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(4)) != Version || header[7] != 0)
                throw Invalid();
            var status = (DesktopEtwStatus)header[6];
            int count = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
            ValidateHeader(status, count); // before allocation or waiting for a body
            if (count == 0) return new(status, []);
            var body = new byte[count * RowSize];
            await stream.ReadExactlyAsync(body, token).ConfigureAwait(false);
            return new(status, DecodeRows(body, count));
        }
        catch (EndOfStreamException) { throw Invalid(); }
    }

    private static DesktopEtwCounter[] DecodeRows(byte[] body, int count)
    {
        var rows = new DesktopEtwCounter[count];
        var pids = new HashSet<int>();
        for (int index = 0; index < rows.Length; index++)
        {
            var data = body.AsSpan(index * RowSize, RowSize);
            int pid = BinaryPrimitives.ReadInt32LittleEndian(data);
            long start = BinaryPrimitives.ReadInt64LittleEndian(data[4..]);
            ValidateRow(pid, start, pids);
            rows[index] = new(pid, start, BinaryPrimitives.ReadUInt64LittleEndian(data[12..]),
                BinaryPrimitives.ReadUInt64LittleEndian(data[20..]));
        }
        return rows;
    }

    private static void ValidateHeader(DesktopEtwStatus status, int count)
    {
        if (count is < 0 or > MaxRows || (status != DesktopEtwStatus.Ready && count != 0) ||
            status is < DesktopEtwStatus.Ready or > DesktopEtwStatus.Unsupported)
            throw Invalid();
    }

    private static void ValidateRow(int pid, long start, HashSet<int> pids)
    {
        if (pid <= 4 || start <= 0 || !pids.Add(pid)) throw Invalid();
    }

    private static InvalidDataException Invalid() => new("Invalid network observer frame.");
}

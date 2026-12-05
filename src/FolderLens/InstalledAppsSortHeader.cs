using System.Runtime.InteropServices;

namespace FolderLens;

internal sealed class InstalledAppsSortHeader : NativeWindow
{
    private const int ListGetHeader = 0x101f, HeaderGetItem = 0x120b, HeaderSetItem = 0x120c, HeaderHitTest = 0x1206;
    private const uint ItemFormatMask = 4, OnHeader = 2;
    private const int SortDown = 0x0200, SortUp = 0x0400;
    private const int LeftDown = 0x0201, LeftUp = 0x0202, LeftDoubleClick = 0x0203, CancelMode = 0x001f;
    private bool _suppressPress;

    internal static void Attach(ListView list)
    {
        var attachment = new InstalledAppsSortHeader();
        list.HandleCreated += (_, _) =>
        {
            nint header = GetHeader(list.Handle);
            if (header != nint.Zero)
                attachment.AssignHandle(header);
        };
        list.HandleDestroyed += (_, _) =>
        {
            if (attachment.Handle != nint.Zero) attachment.ReleaseHandle();
            attachment._suppressPress = false;
        };
    }

    protected override unsafe void WndProc(ref Message m)
    {
        if (m.Msg is LeftDown or LeftDoubleClick)
        {
            var hit = new HeaderHitInfo
            {
                X = unchecked((short)(long)m.LParam),
                Y = unchecked((short)((long)m.LParam >> 16))
            };
            _ = SendMessageW(Handle, HeaderHitTest, 0, (nint)(&hit));
            _suppressPress = hit.Flags == OnHeader && hit.Item is not (0 or 2);
            if (_suppressPress)
            {
                m.Result = nint.Zero;
                return;
            }
        }
        if (m.Msg == LeftUp && _suppressPress)
        {
            _suppressPress = false;
            m.Result = nint.Zero;
            return;
        }
        if (m.Msg == CancelMode) _suppressPress = false;
        base.WndProc(ref m);
    }

    internal static unsafe void SetDescending(nint list, int columns, int? descending)
    {
        nint header = GetHeader(list);
        if (header == nint.Zero) return;
        for (int i = 0; i < columns; ++i)
        {
            var item = new HeaderItem { Mask = ItemFormatMask };
            if (SendMessageW(header, HeaderGetItem, i, (nint)(&item)) == nint.Zero) continue;
            int updated = (item.Format & ~(SortUp | SortDown)) | (descending == i ? SortDown : 0);
            if (item.Format == updated) continue;
            item.Format = updated;
            _ = SendMessageW(header, HeaderSetItem, i, (nint)(&item));
        }
    }

    private static nint GetHeader(nint list) => SendMessageW(list, ListGetHeader, 0, 0);

    [StructLayout(LayoutKind.Sequential)]
    private struct HeaderItem
    {
        internal uint Mask;
        internal int Width;
        internal nint Text, Bitmap;
        internal int TextCapacity, Format;
        internal nint Value;
        internal int Image, Order;
        internal uint FilterType;
        internal nint Filter;
        internal uint State;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HeaderHitInfo
    {
        internal int X, Y;
        internal uint Flags;
        internal int Item;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageW(nint window, int message, nint wParam, nint lParam);
}

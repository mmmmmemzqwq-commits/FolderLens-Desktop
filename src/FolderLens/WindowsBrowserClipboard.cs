using System.ComponentModel;
using System.Runtime.InteropServices;

namespace FolderLens;

internal sealed partial class WindowsBrowserClipboard(WindowsBrowserClipboard.Channel channel) : IBrowserClipboard
{
    private const uint FileDrop = 15, Copy = 1, Move = 2, Link = 4;
    private static readonly Channel SystemClipboard = new NativeChannel();

    internal WindowsBrowserClipboard() : this(SystemClipboard) { }

    public bool HasFiles() => Read().Items.Count != 0;

    public void Put(BrowserFileItem item, bool move)
    {
        if (item.Identity is null || item.IsDirectory is null || !TryLocalPath(item.FullPath, out string path))
            throw new InvalidOperationException("只能复制或剪切身份已核验的普通本机文件或文件夹。");

        uint preferred = channel.PreferredDropEffect;
        if (preferred == 0)
            throw Failure("无法注册文件剪贴板格式");

        // Allocate both records before taking the clipboard lock and discarding old data.
        using var paths = new ClipboardMemory(EncodeDropList(path));
        using var operation = new ClipboardMemory(EncodeEffect(move ? Move : Copy));
        using var opened = channel.TryOpen(write: true);
        if (opened is null)
            throw Failure("剪贴板正被占用，未更改现有内容");
        if (!opened.Clear())
            throw Failure("无法更新剪贴板");
        channel.Local = null;
        // Set the effect first: a failed transfer cannot accidentally publish a file as COPY.
        operation.Publish(opened, preferred);
        paths.Publish(opened, FileDrop);
        uint sequence = opened.Sequence;
        if (sequence != 0)
            channel.Local = new(sequence, move, Array.AsReadOnly(new[] { item with { FullPath = path } }));
    }

    public BrowserClipboardSnapshot Read()
    {
        using var opened = channel.TryOpen(write: false);
        if (opened is null)
            return EmptySnapshot();
        var current = ReadOpenClipboard(opened);
        if (channel.Local is { } local && opened.Sequence == local.Sequence)
            return Matches(local, current) ? local : EmptySnapshot(); // Do not downgrade a local identity after a failed read.
        channel.Local = null;
        return current;
    }

    public void FinishMove(BrowserClipboardSnapshot snapshot)
    {
        if (!snapshot.IsMove || snapshot.Sequence == 0 || snapshot.Items.Count == 0)
            return;
        using var opened = channel.TryOpen(write: false);
        // Keep checking and clearing under ONE native open. A new clipboard cannot
        // race the sequence comparison; if it's busy we leave it untouched.
        if (opened is not null && opened.Sequence == snapshot.Sequence &&
            Matches(snapshot, ReadOpenClipboard(opened)) && opened.Clear())
            channel.Local = null;
    }

    private BrowserClipboardSnapshot ReadOpenClipboard(ITransaction opened)
    {
        uint preferred = channel.PreferredDropEffect;
        if (preferred == 0 || !opened.HasFormat(FileDrop))
            return EmptySnapshot();

        // GetClipboardData may first ask an Explorer owner to render either record, so
        // sample the sequence only after both are present, while still holding the lock.
        string[]? paths = ReadDropList(opened.Get(FileDrop));
        if (paths is null || !TryReadEffect(opened, preferred, out bool move))
            return EmptySnapshot();
        uint sequence = opened.Sequence;
        if (sequence == 0)
            return EmptySnapshot();
        var items = Array.ConvertAll(paths, path => new BrowserFileItem(path, null, null));
        return new(sequence, move, Array.AsReadOnly(items));
    }

    private static unsafe bool TryReadEffect(ITransaction opened, uint format, out bool move)
    {
        move = false;
        if (!opened.HasFormat(format))
            return true; // A generic CF_HDROP producer without an effect is copy-only.

        nint memory = opened.Get(format);
        if (memory == 0 || GlobalSize(memory) is < sizeof(uint) or > 4096)
            return false;
        nint data = GlobalLock(memory);
        if (data == 0)
            return false;
        try
        {
            uint effect = *(uint*)data;
            move = effect == Move;
            // Some Shell providers offer COPY|LINK; don't honor a link or an ambiguous move.
            return move || effect == Copy || effect == (Copy | Link);
        }
        finally { GlobalUnlock(memory); }
    }

    private static bool Matches(BrowserClipboardSnapshot expected, BrowserClipboardSnapshot current)
    {
        if (expected.Sequence == 0 || expected.Sequence != current.Sequence || expected.IsMove != current.IsMove ||
            expected.Items.Count != current.Items.Count)
            return false;
        for (int i = 0; i < expected.Items.Count; ++i)
            if (!string.Equals(expected.Items[i].FullPath, current.Items[i].FullPath, StringComparison.Ordinal))
                return false;
        return true;
    }

    private static BrowserClipboardSnapshot EmptySnapshot() => new(0, false, []);

    private static InvalidOperationException Failure(string message) =>
        new(message + "。", new Win32Exception(Marshal.GetLastPInvokeError()));

    internal abstract class Channel
    {
        internal abstract uint PreferredDropEffect { get; }
        internal abstract ITransaction? TryOpen(bool write);
        // Shared across tool windows. Read/write only within an open transaction.
        internal BrowserClipboardSnapshot? Local;
    }

    internal interface ITransaction : IDisposable
    {
        uint Sequence { get; }
        bool HasFormat(uint format);
        nint Get(uint format);
        bool Clear();
        // A successful transfer moves ownership of the HGLOBAL to the clipboard.
        bool Set(uint format, nint memory);
    }

    private sealed class NativeChannel : Channel
    {
        internal override uint PreferredDropEffect => RegisterClipboardFormatW("Preferred DropEffect");

        internal override ITransaction? TryOpen(bool write)
        {
            var owner = write ? new ClipboardOwner() : null;
            if (OpenClipboard(owner?.Handle ?? 0))
                return new NativeTransaction(owner);
            int error = Marshal.GetLastPInvokeError();
            owner?.Dispose();
            Marshal.SetLastPInvokeError(error);
            return null;
        }
    }

    private sealed class NativeTransaction(ClipboardOwner? owner) : ITransaction
    {
        public uint Sequence => GetClipboardSequenceNumber();
        public bool HasFormat(uint format) => IsClipboardFormatAvailable(format);
        public nint Get(uint format) => GetClipboardData(format);
        public bool Clear() => EmptyClipboard();
        public bool Set(uint format, nint memory) => SetClipboardData(format, memory) != 0;

        public void Dispose()
        {
            CloseClipboard();
            owner?.Dispose();
        }
    }

    private sealed class ClipboardOwner : NativeWindow, IDisposable
    {
        internal ClipboardOwner() => CreateHandle(new CreateParams { Parent = new nint(-3) }); // HWND_MESSAGE
        public void Dispose() => DestroyHandle();
    }

    private sealed class ClipboardMemory : IDisposable
    {
        private nint _handle;

        internal ClipboardMemory(byte[] bytes)
        {
            const uint moveableZeroInitialized = 0x42;
            _handle = GlobalAlloc(moveableZeroInitialized, (nuint)bytes.Length);
            if (_handle == 0)
                throw Failure("无法为文件剪贴板分配内存");
            nint address = GlobalLock(_handle);
            if (address == 0)
            {
                var failure = Failure("无法准备文件剪贴板");
                Dispose();
                throw failure;
            }
            try { Marshal.Copy(bytes, 0, address, bytes.Length); }
            finally { GlobalUnlock(_handle); }
        }

        internal void Publish(ITransaction opened, uint format)
        {
            if (!opened.Set(format, _handle))
                throw Failure("无法写入文件剪贴板");
            _handle = 0; // The OS owns the successful transfer.
        }

        public void Dispose()
        {
            if (_handle != 0)
                GlobalFree(_handle);
            _handle = 0;
        }
    }

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(nint owner);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetClipboardData(uint format);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint SetClipboardData(uint format, nint memory);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormatW(string name);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint GlobalAlloc(uint flags, nuint size);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint GlobalLock(nint memory);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(nint memory);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nuint GlobalSize(nint memory);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GlobalFree(nint memory);
}

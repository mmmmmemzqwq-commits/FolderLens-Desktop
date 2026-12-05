using System.Runtime.InteropServices;
using System.Text;

namespace FolderLens;

internal sealed class RegisteredUninstallNativeMenu : IRegisteredUninstallMenu
{
    private static readonly Guid ShellFolderId = new("000214E6-0000-0000-C000-000000000046");
    private static readonly Guid ContextMenuId = new("000214E4-0000-0000-C000-000000000046");
    private const uint FirstCommand = 0x401, LastCommand = 0x601, ByPosition = 0x400;
    private const uint MenuNotEnabled = 3, Separator = 0x800, OwnerDraw = 0x100, MenuPopup = 0x10;
    private const uint CanonicalUnicode = 4, CanonicalAnsi = 0;
    private const int MaxMenuItems = 128, MaxMenuText = 512;
    private nint contextMenu;
    private nint popup;

    public IReadOnlyList<RegisteredUninstallAction> Actions { get; }

    private RegisteredUninstallNativeMenu(nint contextMenu, nint popup, IReadOnlyList<RegisteredUninstallAction> actions)
    {
        this.contextMenu = contextMenu;
        this.popup = popup;
        Actions = actions;
    }

    internal static RegisteredUninstallNativeMenu? Read(WindowsHandoffPidl pidl, nint owner, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        nint parent = 0, menu = 0, popup = 0;
        try
        {
            Guid folderInterface = ShellFolderId;
            if (Native.SHBindToParent(pidl, ref folderInterface, out parent, out nint relative) < 0 ||
                parent == 0 || relative == 0)
                return null;
            Guid menuInterface = ContextMenuId;
            // IShellFolder::GetUIObjectOf, one child only. No default/open/explore operation.
            if (!IsSystemAppwiz(Slot(parent, 10))) return null;
            var getUiObject = Function<Native.GetUiObject>(parent, 10);
            if (getUiObject(parent, owner, 1, [relative], ref menuInterface, 0, out menu) < 0 ||
                menu == 0 || !IsNativeControlPanelMenu(menu))
                return null;
            token.ThrowIfCancellationRequested();

            popup = Native.CreatePopupMenu();
            if (popup == 0) return null;
            // Query into a private HMENU. Do not display it, open the Windows folder, or change selection.
            var query = Function<Native.QueryContextMenu>(menu, 3);
            if (query(menu, popup, 0, FirstCommand, LastCommand, 0) < 0) return null;
            int count = Native.GetMenuItemCount(popup);
            if (count is < 0 or > MaxMenuItems) return null;

            var canonical = Function<Native.GetCommandString>(menu, 5);
            var actions = new List<RegisteredUninstallAction>(count);
            for (uint position = 0; position < count; position++)
            {
                token.ThrowIfCancellationRequested();
                uint state = Native.GetMenuState(popup, position, ByPosition);
                if (state == uint.MaxValue) return null;
                if ((state & (Separator | MenuPopup)) != 0) continue;
                uint id = Native.GetMenuItemID(popup, (int)position);
                if (id < FirstCommand || id >= LastCommand) return null;
                var caption = new StringBuilder(MaxMenuText);
                int chars = Native.GetMenuStringW(popup, position, caption, caption.Capacity, ByPosition);
                bool enabled = (state & (MenuNotEnabled | OwnerDraw)) == 0 && chars is > 0 and < MaxMenuText - 1;
                uint offset = id - FirstCommand;
                var name = ReadCanonical(menu, canonical, offset);
                actions.Add(new(offset, name, caption.ToString(), enabled));
            }

            var resolved = new RegisteredUninstallNativeMenu(menu, popup, actions.AsReadOnly());
            menu = popup = 0; // Ownership transferred.
            return resolved;
        }
        finally
        {
            if (popup != 0) _ = Native.DestroyMenu(popup);
            if (menu != 0) _ = Marshal.Release(menu);
            if (parent != 0) _ = Marshal.Release(parent);
            GC.KeepAlive(pidl); // The child pointer belongs to this absolute parent+child PIDL.
        }
    }

    private static unsafe string? ReadCanonical(nint menu, Native.GetCommandString get, uint offset)
    {
        Span<char> unicode = stackalloc char[MaxMenuText];
        Span<byte> ansi = stackalloc byte[MaxMenuText];
        unicode.Clear();
        ansi.Clear();

        int wideStatus, ansiStatus;
        fixed (char* wide = unicode)
        fixed (byte* narrow = ansi)
        {
            wideStatus = get(menu, offset, CanonicalUnicode, 0, (nint)wide, MaxMenuText);
            ansiStatus = get(menu, offset, CanonicalAnsi, 0, (nint)narrow, MaxMenuText);
        }
        int wideLength = unicode.IndexOf('\0'), ansiLength = ansi.IndexOf((byte)0);
        string? w = wideStatus == 0 && wideLength > 0 ? new string(unicode[..wideLength]) : null;
        string? a = ansiStatus == 0 && ansiLength > 0 ? Encoding.ASCII.GetString(ansi[..ansiLength]) : null;
        if (w is not null && a is not null && !string.Equals(w, a, StringComparison.OrdinalIgnoreCase)) return null;
        return w ?? a;
    }

    private static bool IsNativeControlPanelMenu(nint menu) =>
        IsSystemAppwiz(Slot(menu, 3)) && IsSystemAppwiz(Slot(menu, 4)) && IsSystemAppwiz(Slot(menu, 5));

    private static bool IsSystemAppwiz(nint address)
    {
        const uint unchangedFromAddress = 0x6;
        if (address == 0 || !Native.GetModuleHandleExW(unchangedFromAddress, address, out nint module)) return false;
        var path = new StringBuilder(1024);
        uint read = Native.GetModuleFileNameW(module, path, path.Capacity);
        return read > 0 && read < path.Capacity &&
            string.Equals(path.ToString(), Path.Combine(Environment.SystemDirectory, "appwiz.cpl"),
                StringComparison.OrdinalIgnoreCase);
    }

    internal RegisteredUninstallResult Submit(RegisteredUninstallAction action, nint owner, uint ownerThread, CancellationToken token)
    {
        if (token.IsCancellationRequested) return RegisteredUninstallResult.Cancelled;
        if (!InstalledAppsRegisteredUninstall.IsStandardInteractiveHost()) return RegisteredUninstallResult.NonstandardHost;
        if (contextMenu == 0 || !IsNativeControlPanelMenu(contextMenu) || !Actions.Contains(action))
            return RegisteredUninstallResult.NotSubmitted;
        return InvokePreparedCommand(contextMenu, action, owner, token,
            () => InstalledAppsRegisteredUninstall.IsCurrentOwner(owner, ownerThread));
    }

    // Accepts the same queried interface, not a Shell path or command line. An unmanaged inert
    // vtable fixture exercises this marshalling boundary without creating a live Shell item.
    internal static unsafe RegisteredUninstallResult InvokePreparedCommand(nint sameQueriedMenu, RegisteredUninstallAction action,
        nint owner, CancellationToken token, Func<bool>? isCurrentOwner = null)
    {
        if (token.IsCancellationRequested) return RegisteredUninstallResult.Cancelled;
        if (sameQueriedMenu == 0 || !action.Enabled || action.Offset >= LastCommand - FirstCommand ||
            !string.Equals(action.CanonicalName, "remove", StringComparison.OrdinalIgnoreCase))
            return RegisteredUninstallResult.NotSubmitted;

        var call = Function<Native.InvokeCommand>(sameQueriedMenu, 4);
        var data = new InvokeCommandInfo
        {
            Size = (uint)Marshal.SizeOf<InvokeCommandInfo>(),
            // CMIC_MASK_NOASYNC: let the native handler complete its own dispatch before releasing it.
            // Do not set NO_UI, NOZONECHECKS, or supply replacement parameters, paths or command strings.
            Mask = 0x100,
            Owner = owner,
            Show = 1 // SW_SHOWNORMAL; native prompts remain visible.
        };
        int result;
        // A zero offset must never be sent as a null/default verb. In that case only,
        // pass the exact documented ANSI canonical name to this same queried handler.
        fixed (byte* canonicalRemove = "remove\0"u8)
        {
            data.Verb = action.Offset == 0 ? (nint)canonicalRemove : (nint)action.Offset;
            if (owner == 0 || (isCurrentOwner is not null && !isCurrentOwner()))
                return RegisteredUninstallResult.NotSubmitted;
            if (token.IsCancellationRequested) return RegisteredUninstallResult.Cancelled;
            result = call(sameQueriedMenu, ref data);
        }
        // Once entered, a cancellation token cannot recall the Windows request.
        return result switch
        {
            0 => RegisteredUninstallResult.Submitted,
            unchecked((int)0x800704C7) => RegisteredUninstallResult.Cancelled, // ERROR_CANCELLED
            _ => RegisteredUninstallResult.Indeterminate
        };
    }

    private static nint Slot(nint obj, int index) => Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), index * nint.Size);
    private static T Function<T>(nint obj, int index) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Slot(obj, index));

    public void Dispose()
    {
        if (popup != 0) _ = Native.DestroyMenu(popup);
        if (contextMenu != 0) _ = Marshal.Release(contextMenu);
        contextMenu = popup = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InvokeCommandInfo
    {
        internal uint Size, Mask;
        internal nint Owner, Verb, Parameters, Directory;
        internal int Show;
        internal uint HotKey;
        internal nint Icon;
    }

    private static class Native
    {
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate int GetUiObject(nint self, nint owner, uint count,
            [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] nint[] children, ref Guid iid, nint reserved,
            out nint result);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate int QueryContextMenu(nint self, nint menu, uint index, uint first, uint last, uint flags);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate int GetCommandString(nint self, nuint offset, uint type, nint reserved, nint text, uint chars);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate int InvokeCommand(nint self, ref InvokeCommandInfo command);

        [DllImport("shell32.dll", ExactSpelling = true)]
        internal static extern int SHBindToParent(WindowsHandoffPidl pidl, ref Guid iid, out nint parent, out nint child);

        [DllImport("user32.dll", ExactSpelling = true)]
        internal static extern nint CreatePopupMenu();

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DestroyMenu(nint menu);

        [DllImport("user32.dll", ExactSpelling = true)]
        internal static extern int GetMenuItemCount(nint menu);

        [DllImport("user32.dll", ExactSpelling = true)]
        internal static extern uint GetMenuItemID(nint menu, int position);

        [DllImport("user32.dll", ExactSpelling = true)]
        internal static extern uint GetMenuState(nint menu, uint item, uint flags);

        [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        internal static extern int GetMenuStringW(nint menu, uint item, StringBuilder caption, int length, uint flags);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetModuleHandleExW(uint flags, nint address, out nint module);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        internal static extern uint GetModuleFileNameW(nint module, StringBuilder path, int length);
    }
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.CSharp.RuntimeBinder;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal sealed record WindowsHandoffRow(string Name, string? Publisher, string? Version, string? InstallLocation,
    WindowsHandoffPidl? Pidl);
internal readonly record struct WindowsHandoffView(nint Window, string? SelectedName, bool ExactSelection);

internal sealed class WindowsHandoffShell : IDisposable
{
    private static readonly Guid ShellApplication = new("13709620-C279-11CE-A49E-444553540000");
    private const int MaxRows = 8192;
    private readonly object shell;
    private readonly object folder;
    private readonly WindowsHandoffPidl folderPidl;
    private readonly List<WindowsHandoffPidl> rowPidls = [];

    internal string ParsingName { get; }

    internal WindowsHandoffShell(string folderName)
    {
        shell = Activator.CreateInstance(Type.GetTypeFromCLSID(ShellApplication, throwOnError: true)!)
            ?? throw new COMException("Windows Shell automation unavailable.");
        object? openedFolder = null;
        WindowsHandoffPidl? openedPidl = null;
        object? self = null;
        try
        {
            openedFolder = ((dynamic)shell).NameSpace(folderName);
            if (openedFolder is null) throw new COMException("Windows folder unavailable.");
            self = ((dynamic)openedFolder).Self;
            if (self is null) throw new COMException("Windows folder has no Shell item.");
            openedPidl = WindowsHandoffPidl.Read(self) ?? throw new COMException("Windows folder has no PIDL.");
            ParsingName = ((dynamic)self).Path as string ?? throw new COMException("Windows folder has no parsing name.");
            if (folderName == InstalledAppsWindowsHandoff.ProgramsAndFeatures &&
                !ParsingName.EndsWith(@"::{7B81BE6A-CE2B-4676-A29E-EB907A5126C5}", StringComparison.OrdinalIgnoreCase))
                throw new COMException("The Shell did not resolve Programs and Features.");

            folder = openedFolder;
            folderPidl = openedPidl;
        }
        catch
        {
            openedPidl?.Dispose();
            Release(openedFolder);
            Release(shell);
            throw;
        }
        finally { Release(self); }
    }

    internal IReadOnlyList<WindowsHandoffRow> ReadRows(string name) => ReadRows(name, CancellationToken.None) ?? [];

    internal IReadOnlyList<WindowsHandoffRow>? ReadRows(string name, CancellationToken token)
    {
        object? items = null;
        try
        {
            token.ThrowIfCancellationRequested();
            items = ((dynamic)folder).Items();
            if (items is null) return null;
            int count = ((dynamic)items).Count;
            if (count < 0 || count > MaxRows) return null;
            var matching = new List<WindowsHandoffRow>();
            for (int i = 0; i < count; ++i)
            {
                token.ThrowIfCancellationRequested();
                object? item = null;
                try
                {
                    item = ((dynamic)items).Item(i);
                    if (item is null || ((dynamic)item).Name is not string label) return null;
                    if (!InstalledAppsWindowsHandoff.SameName(label, name)) continue;
                    if (matching.Count >= InstalledAppsWindowsHandoff.MaxSameNameRows) return null; // Never use a partial inventory.
                    WindowsHandoffPidl? pidl = WindowsHandoffPidl.Read(item);
                    if (pidl is not null) rowPidls.Add(pidl);
                    matching.Add(new(label, Property(item, "System.Software.Publisher"),
                        Property(item, "System.Software.ProductVersion"),
                        Property(item, "System.Software.InstallLocation"), pidl));
                }
                finally { Release(item); }
            }
            return matching;
        }
        catch (Exception ex) when (IsShellFailure(ex)) { return null; }
        finally { Release(items); }
    }

    internal bool IsExactChild(WindowsHandoffRow row) =>
        row.Pidl is { IsInvalid: false } pidl && Native.ILIsParent(folderPidl, pidl, immediate: true);

    internal static bool SameNativeItem(WindowsHandoffRow left, WindowsHandoffRow right) =>
        left.Pidl is { IsInvalid: false } leftPidl && right.Pidl is { IsInvalid: false } rightPidl &&
        Native.ILIsEqual(leftPidl, rightPidl);

    internal bool TryOpenSelected(WindowsHandoffRow row)
    {
        if (row.Pidl is not { IsInvalid: false } pidl || !Native.ILIsParent(folderPidl, pidl, immediate: true))
            return false;
        nint child = Native.ILFindLastID(pidl);
        // Never pass a zero item count: that would treat the containing folder as the item to select.
        int result = child == 0 ? -1 : Native.SHOpenFolderAndSelectItems(folderPidl, 1, [child], 0);
        GC.KeepAlive(pidl); // The child pointer belongs to the absolute item PIDL.
        return result == 0;
    }

    internal bool TryOpenList()
    {
        try
        {
            ((dynamic)shell).Explore(ParsingName);
            return WaitForView(null).Window != 0;
        }
        catch (Exception ex) when (IsShellFailure(ex)) { return false; }
    }

    internal WindowsHandoffView WaitForView(WindowsHandoffPidl? expected)
    {
        var timer = Stopwatch.StartNew();
        WindowsHandoffView result;
        do
        {
            result = ReadVisibleView(expected);
            if (result.ExactSelection || (expected is null && result.Window != 0)) break;
            if (timer.ElapsedMilliseconds >= 1250) break;
            Thread.Sleep(60);
        } while (true);
        return result;
    }

    private WindowsHandoffView ReadVisibleView(WindowsHandoffPidl? expected)
    {
        object? windows = null;
        var fallback = default(WindowsHandoffView);
        try
        {
            windows = ((dynamic)shell).Windows();
            if (windows is null) return default;
            int count = Math.Min((int)((dynamic)windows).Count, 1024);
            for (int i = 0; i < count; ++i)
            {
                object? window = null, document = null, currentFolder = null, self = null, selection = null, item = null;
                try
                {
                    window = ((dynamic)windows).Item(i);
                    if (window is null) continue;
                    nint hwnd = (nint)(long)((dynamic)window).HWND;
                    if (hwnd == 0 || !Native.IsWindowVisible(hwnd) || Native.IsIconic(hwnd)) continue;
                    document = ((dynamic)window).Document;
                    if (document is null) continue;
                    currentFolder = ((dynamic)document).Folder;
                    if (currentFolder is null) continue;
                    self = ((dynamic)currentFolder).Self;
                    if (self is null) continue;
                    using var currentPidl = WindowsHandoffPidl.Read(self);
                    if (currentPidl is null || !Native.ILIsEqual(folderPidl, currentPidl)) continue;

                    if (expected is null) return new(hwnd, null, false);
                    if (fallback.Window == 0) fallback = new(hwnd, null, false);
                    selection = ((dynamic)document).SelectedItems();
                    if (selection is null || ((dynamic)selection).Count != 1) continue;
                    item = ((dynamic)selection!).Item(0);
                    if (item is null) continue;
                    string? selectedName = ((dynamic)item).Name as string;
                    using var selectedPidl = WindowsHandoffPidl.Read(item);
                    if (selectedPidl is not null && Native.ILIsEqual(expected, selectedPidl))
                        return new(hwnd, selectedName, true);
                    if (fallback.Window == hwnd) fallback = new(hwnd, selectedName, false);
                }
                catch (Exception ex) when (IsShellFailure(ex)) { /* Another Shell window may be closing or use a different view. */ }
                finally
                {
                    Release(item); Release(selection); Release(self); Release(currentFolder); Release(document); Release(window);
                }
            }
        }
        catch (Exception ex) when (IsShellFailure(ex)) { }
        finally { Release(windows); }
        return fallback;
    }

    private static string? Property(object item, string name)
    {
        try { return ((dynamic)item).ExtendedProperty(name) as string; }
        catch (Exception ex) when (IsShellFailure(ex)) { return null; }
    }

    internal static bool IsShellFailure(Exception ex) =>
        ex is COMException or InvalidComObjectException or RuntimeBinderException or InvalidCastException or TypeLoadException;

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
    }

    public void Dispose()
    {
        foreach (var pidl in rowPidls) pidl.Dispose();
        folderPidl.Dispose();
        Release(folder);
        Release(shell);
    }

    private static class Native
    {
        [DllImport("shell32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool ILIsParent(WindowsHandoffPidl parent, WindowsHandoffPidl child,
            [MarshalAs(UnmanagedType.Bool)] bool immediate);

        [DllImport("shell32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool ILIsEqual(WindowsHandoffPidl left, WindowsHandoffPidl right);

        [DllImport("shell32.dll", ExactSpelling = true)]
        internal static extern nint ILFindLastID(WindowsHandoffPidl idList);

        [DllImport("shell32.dll", ExactSpelling = true)]
        internal static extern int SHOpenFolderAndSelectItems(WindowsHandoffPidl folder, uint count,
            [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] nint[] childItems, uint flags);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool IsWindowVisible(nint hwnd);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool IsIconic(nint hwnd);
    }
}

internal sealed class WindowsHandoffPidl : SafeHandleZeroOrMinusOneIsInvalid
{
    private WindowsHandoffPidl(nint value) : base(ownsHandle: true) => SetHandle(value);

    internal static WindowsHandoffPidl? Read(object item)
    {
        int result = SHGetIDListFromObject(item, out nint pointer);
        var value = new WindowsHandoffPidl(pointer);
        if (result == 0 && !value.IsInvalid) return value;
        value.Dispose();
        return null;
    }

    protected override bool ReleaseHandle()
    {
        Marshal.FreeCoTaskMem(handle);
        return true;
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetIDListFromObject([MarshalAs(UnmanagedType.IUnknown)] object item, out nint pidl);
}

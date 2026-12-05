using System.Runtime.InteropServices;

namespace FolderLens;

internal sealed record RowAction(string Name, string Text, Action<ListViewItem> Run, Func<ListViewItem, bool>? Allowed = null);

internal static class RowActions
{
    internal static void Attach(ListView list, params RowAction[] actions) => _ = new RowMenu(list, actions);

    internal static void CopyText(Control owner, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        try
        {
            var data = new DataObject();
            data.SetText(text, TextDataFormat.UnicodeText);
            Clipboard.SetDataObject(data, copy: true, retryTimes: 3, retryDelay: 50);
        }
        catch (ExternalException)
        {
            MessageBox.Show(owner, "暂时无法使用剪贴板，请稍后重试。", "复制", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    private sealed class RowMenu : NativeWindow
    {
        private const int WmContextMenu = 0x007B;
        private const int WmCancelMode = 0x001F;
        private const int WmKeyDown = 0x0100, WmKeyUp = 0x0101;
        private const int WmSysKeyDown = 0x0104, WmSysKeyUp = 0x0105;
        private const int WmRightDown = 0x0204, WmRightUp = 0x0205, WmRightDoubleClick = 0x0206;
        private const int LvmDeleteItem = 0x1008, LvmDeleteAllItems = 0x1009;
        private readonly ListView _list;
        private readonly ContextMenuStrip _menu;
        private ListViewItem? _target;
        private bool _rightDown;

        internal RowMenu(ListView list, RowAction[] actions)
        {
            _list = list;
            _menu = new ContextMenuStrip { Name = list.Name + "RowMenu" };
            var choices = new List<(ToolStripMenuItem Item, RowAction Action)>(actions.Length);
            foreach (RowAction action in actions)
            {
                var choice = new ToolStripMenuItem(action.Text) { Name = action.Name };
                choice.Click += (_, _) =>
                {
                    // The current selection and row index may both have changed while the menu was open.
                    ListViewItem? row = _target;
                    _target = null;
                    if (row is not null && IsAvailable(action, row))
                        action.Run(row);
                };
                choices.Add((choice, action));
                _menu.Items.Add(choice);
            }

            _menu.Opening += (_, e) =>
            {
                bool any = false;
                foreach (var (choice, action) in choices)
                {
                    choice.Enabled = _target is { } row && IsAvailable(action, row);
                    any |= choice.Enabled;
                }
                e.Cancel = !any;
            };
            _menu.Closed += (_, e) =>
            {
                // WinForms closes the popup for an item click before raising that item's Click event.
                if (e.CloseReason != ToolStripDropDownCloseReason.ItemClicked)
                    _target = null;
            };
            list.ContextMenuStrip = _menu;
            list.PreviewKeyDown += (_, e) =>
            {
                if (IsContextKey(e.KeyCode, e.Modifiers))
                    e.IsInputKey = true;
            };
            list.HandleCreated += (_, _) => AssignHandle(list.Handle);
            list.HandleDestroyed += (_, _) =>
            {
                if (Handle != nint.Zero)
                    ReleaseHandle();
                _rightDown = false;
                _target = null;
                if (_menu.Visible)
                    _menu.Close();
            };
            list.Disposed += (_, _) => _menu.Dispose();
            if (list.IsHandleCreated)
                AssignHandle(list.Handle);
        }

        private bool IsAttached(ListViewItem row) => !_list.IsDisposed && !_list.Disposing &&
            _list.Enabled && _list.Visible && row.ListView == _list;

        private bool IsAvailable(RowAction action, ListViewItem row) =>
            IsAttached(row) && (action.Allowed?.Invoke(row) ?? true);

        private static bool IsContextKey(Keys key, Keys modifiers) =>
            key == Keys.Apps || (key == Keys.F10 && modifiers == Keys.Shift);

        private static Point MessagePoint(nint lParam) =>
            new(unchecked((short)(long)lParam), unchecked((short)((long)lParam >> 16)));

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                // Own the right button so it cannot reach checkbox or existing double-click behavior.
                case WmRightDown:
                case WmRightDoubleClick:
                    _rightDown = true;
                    break;
                case WmRightUp:
                    if (_rightDown)
                    {
                        _rightDown = false;
                        ShowAtMouse(MessagePoint(m.LParam));
                    }
                    break;
                case WmKeyDown:
                case WmSysKeyDown:
                    if (IsContextKey((Keys)(long)m.WParam, Control.ModifierKeys))
                    {
                        if (((long)m.LParam & (1L << 30)) == 0)
                            ShowAtSelection();
                        break;
                    }
                    goto default;
                case WmKeyUp:
                case WmSysKeyUp:
                    if (IsContextKey((Keys)(long)m.WParam, Control.ModifierKeys))
                        break;
                    goto default;
                case WmContextMenu:
                    // Win32 context-menu requests may also arrive directly, with screen coordinates or (-1,-1).
                    if (m.WParam == Handle || m.WParam == nint.Zero)
                    {
                        Point screen = MessagePoint(m.LParam);
                        if (screen is { X: -1, Y: -1 })
                            ShowAtSelection();
                        else
                            ShowAtMouse(_list.PointToClient(screen));
                    }
                    break;
                case WmCancelMode:
                    _rightDown = false;
                    goto default;
                case LvmDeleteItem:
                case LvmDeleteAllItems:
                    // WinForms detaches items before deleting them natively. Do not revive a popup
                    // target if a caller detaches and reuses that same object during a refresh.
                    if (_target is { } row && row.ListView != _list)
                        _target = null;
                    goto default;
                default:
                    base.WndProc(ref m);
                    return;
            }

            m.Result = nint.Zero;
        }

        private void ShowAtSelection()
        {
            if (_menu.Visible || _list.SelectedItems.Count != 1)
                return;
            ListViewItem row = _list.SelectedItems[0];
            Rectangle visible = Rectangle.Intersect(_list.ClientRectangle, row.Bounds);
            ShowMenu(row, visible.IsEmpty ? Point.Empty : new Point(visible.Left, visible.Bottom));
        }

        private void ShowAtMouse(Point point)
        {
            if (_menu.Visible || !_list.ClientRectangle.Contains(point))
                return;
            ListViewItem? row = _list.HitTest(point).Item;
            if (row is null || !row.Bounds.Contains(point) || !IsAttached(row))
                return;

            _list.Focus();
            if (!IsAttached(row))
                return;
            row.Selected = true;
            row.Focused = true;
            ShowMenu(row, point);
        }

        private void ShowMenu(ListViewItem row, Point point)
        {
            if (!IsAttached(row))
                return;
            _target = row; // Preserve item identity, not Tag; a live row may receive an updated Tag.
            _menu.Show(_list, point);
            if (!_menu.Visible)
                _target = null;
        }
    }
}

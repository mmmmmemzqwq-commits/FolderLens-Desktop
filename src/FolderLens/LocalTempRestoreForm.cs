namespace FolderLens;

// A recovery-only entry for the current data directory; no scanning, staging, purge or legacy migration.
internal sealed class LocalTempRestoreForm : Form
{
    private readonly TempRecoveryService _recovery;
    private readonly ListView _items = new()
    {
        Name = "CurrentVersionRecoveryList", AccessibleName = "本版本可还原的暂存文件", Dock = DockStyle.Fill,
        View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false, TabIndex = 0
    };
    private readonly Label _status = new() { Name = "CurrentVersionRecoveryStatus", AutoSize = true, AccessibleName = "还原状态" };
    private readonly Button _restore = new() { Text = "还原所选…", Name = "RestoreSelectedCopy", AutoSize = true, Enabled = false, TabIndex = 1 };
    private bool _working;

    internal LocalTempRestoreForm(TempRecoveryService recovery)
    {
        _recovery = recovery;
        Text = "还原本版本暂存文件 · FolderLens";
        AccessibleName = Text;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new(660, 330);
        MinimumSize = new(510, 290);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new(12), ColumnCount = 1, RowCount = 3 };
        layout.RowStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        var close = new Button { Text = "关闭", Name = "CloseRestore", DialogResult = DialogResult.Cancel, AutoSize = true, TabIndex = 2 };
        close.Click += (_, _) => Close();
        actions.Controls.AddRange([_restore, close]);
        _items.Columns.Add("名称", 180);
        _items.Columns.Add("原位置", 315);
        _items.Columns.Add("逻辑大小（字节）", 115);
        layout.Controls.Add(_items, 0, 0);
        layout.Controls.Add(_status, 0, 1);
        layout.Controls.Add(actions, 0, 2);
        Controls.Add(layout);
        CancelButton = close;
        _items.SelectedIndexChanged += (_, _) => UpdateButtons();
        _restore.Click += async (_, _) => await RestoreAsync();
        Shown += async (_, _) => await LoadAsync();
        FormClosing += (_, e) => e.Cancel = _working;
    }

    private async Task LoadAsync(string? outcome = null)
    {
        _working = true;
        UpdateButtons();
        SetStatus(outcome ?? "正在核验本版本的暂存文件…");
        try
        {
            var result = await Task.Run(_recovery.List);
            if (IsDisposed) return;
            _items.BeginUpdate();
            try
            {
                _items.Items.Clear();
                foreach (var item in result.Items)
                    _items.Items.Add(new ListViewItem([item.Name, item.OriginalPath, item.Bytes.ToString("N0")]) { Tag = item });
            }
            finally { _items.EndUpdate(); }
            SetStatus(outcome ?? (result.Failure is not null ? "无法完整读取暂存清单；未核验的副本未列出。" :
                result.Items.Count == 0 ? "本版本没有可还原的暂存文件。" : "选择一项还原。原位置的同名文件不会被覆盖。"));
        }
        finally { _working = false; if (!IsDisposed) UpdateButtons(); }
    }

    private async Task RestoreAsync()
    {
        if (_working || _items.SelectedItems.Count != 1 || _items.SelectedItems[0].Tag is not TempRecoveryItem item)
            return;
        if (MessageBox.Show(this, $"还原“{item.Name}”到原位置？\n\n{item.OriginalPath}\n\n不会覆盖同名文件。",
            "确认还原", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        _working = true;
        UpdateButtons();
        SetStatus("正在核验并还原所选文件…");
        try
        {
            var result = await Task.Run(() => _recovery.Restore(item));
            if (!IsDisposed)
                await LoadAsync(result.Success ? "已还原到原位置。" : "未还原。请核对原位置或文件占用情况后重试。");
        }
        finally { _working = false; if (!IsDisposed) UpdateButtons(); }
    }

    private void UpdateButtons() => _restore.Enabled = !_working && _items.SelectedItems.Count == 1;

    private void SetStatus(string text)
    {
        _status.Text = text;
        _status.AccessibleName = text;
        if (_status.IsHandleCreated) _status.AccessibilityObject.RaiseLiveRegionChanged();
    }
}

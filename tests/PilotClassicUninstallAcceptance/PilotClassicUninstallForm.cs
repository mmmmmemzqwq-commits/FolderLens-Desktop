using System.Globalization;
using System.Text.Json;

namespace FolderLens;

// The classic presentation uses the same scoped host session as the desktop page.
internal sealed class PilotClassicUninstallForm : Form
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });
    private readonly DesktopUninstallSession _session;
    private readonly Action _openSettings;
    private readonly CancellationTokenSource _closing = new();

    private readonly TextBox _filter = new() { Name = "PilotUninstallFilter", Dock = DockStyle.Fill, PlaceholderText = "按名称或发布者筛选", AccessibleName = "筛选软件" };
    private readonly Button _refresh = new() { Name = "PilotUninstallRefresh", Text = "刷新列表", AutoSize = true };
    private readonly ListView _rows = new() { Name = "PilotUninstallRows", Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false, AccessibleName = "已安装软件" };
    private readonly Label _count = new() { AutoSize = true, AccessibleName = "列表条数" };
    private readonly Label _status = new() { Name = "PilotUninstallStatus", AutoSize = true, UseMnemonic = false, AccessibleName = "卸载状态" };
    private readonly TextBox _details = TextOutput("PilotUninstallDetails", "所选软件的卸载目标和参数", 90);
    private readonly TextBox _notes = TextOutput("PilotUninstallNotes", "清单读取提示", 50);
    private readonly Button _uninstall = new() { Name = "PilotUninstallAction", Text = "卸载选中软件…", AutoSize = true, Visible = false };
    private readonly Button _check = new() { Name = "PilotUninstallCheck", Text = "检查卸载结果", AutoSize = true, Visible = false };
    private readonly Button _settings = new() { Name = "PilotUninstallSettings", Text = "打开 Windows 应用列表", AutoSize = true };

    private Row[] _inventory = [];
    private Inspection? _decision;
    private Form? _confirmation;
    private long _generation;
    private bool _closed, _loading, _rebuilding, _submitting, _checking, _canCheck;

    private sealed record Row(string Id, string Name, string Publisher, string Source, string? SizeBytes);
    private sealed record Inventory(Row[] Rows, string[] Notes);
    private sealed record Attempt(string State, string Message, bool CanCheck);
    private sealed record Inspection(string Id, string State, string Message, string? Path, string[] Arguments,
        bool MayPrompt, string? Token, Attempt? Attempt)
    {
        internal bool Available => State is ("vendor" or "windows") && !string.IsNullOrEmpty(Token) && !string.IsNullOrEmpty(Path);
    }
    private sealed record Receipt(string Id, string State, string Message, bool CanCheck);
    private sealed record Outcome(string Id, string State, string Message);

    internal PilotClassicUninstallForm(DesktopUninstallSession session, Action openSettings)
    {
        _session = session;
        _openSettings = openSettings;
        Name = "PilotClassicUninstall";
        Text = "软件卸载";
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new(840, 550);
        MinimumSize = new(520, 415);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new(12), ColumnCount = 1, RowCount = 7 };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        foreach (int i in Enumerable.Range(0, layout.RowCount))
            layout.RowStyles.Add(i == 2 ? new(SizeType.Percent, 100) : new(SizeType.AutoSize));
        var toolbar = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2 };
        toolbar.ColumnStyles.Add(new(SizeType.Percent, 100));
        toolbar.ColumnStyles.Add(new(SizeType.AutoSize));
        _filter.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        toolbar.Controls.Add(_filter, 0, 0);
        toolbar.Controls.Add(_refresh, 1, 0);
        layout.Controls.Add(toolbar, 0, 0);
        layout.Controls.Add(_count, 0, 1);
        _rows.Columns.Add("名称", 270);
        _rows.Columns.Add("发布者", 175);
        _rows.Columns.Add("登记大小（估算）", 130, HorizontalAlignment.Right);
        _rows.Columns.Add("来源", 220);
        layout.Controls.Add(_rows, 0, 2);
        layout.Controls.Add(_status, 0, 3);
        layout.Controls.Add(_details, 0, 4);
        layout.Controls.Add(_notes, 0, 5);

        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
        actions.Controls.AddRange([_uninstall, _check, _settings]);
        layout.Controls.Add(actions, 0, 6);
        Controls.Add(layout);
        SizeChanged += (_, _) => _status.MaximumSize = new(Math.Max(50, ClientSize.Width - 30), 0);

        Shown += async (_, _) => await LoadListAsync();
        _refresh.Click += async (_, _) => await LoadListAsync();
        _filter.TextChanged += async (_, _) =>
        {
            if (_closed) return;
            ResetSelection();
            RenderRows();
            await ClearAsync();
        };
        _rows.SelectedIndexChanged += async (_, _) =>
        {
            if (!_rebuilding && !_loading && !_closed) await InspectSelectionAsync();
        };
        _uninstall.Click += async (_, _) => await ConfirmAndSubmitAsync();
        _check.Click += async (_, _) => await CheckAsync();
        _settings.Click += (_, _) =>
        {
            if (_closed) return;
            try { _openSettings(); }
            catch (Exception) { _status.Text = "未能打开 Windows 应用列表。"; }
        };
    }

    private static TextBox TextOutput(string name, string accessibleName, int height) => new()
    {
        Name = name, AccessibleName = accessibleName, Visible = false, ReadOnly = true,
        Multiline = true, ScrollBars = ScrollBars.Vertical, WordWrap = true, Dock = DockStyle.Fill,
        Height = height
    };

    private async Task<T> RunAsync<T>(string op, JsonElement args) where T : class
    {
        object result = await _session.ExecuteAsync(op, args, Handle, _closing.Token);
        return JsonSerializer.SerializeToElement(result, Wire).Deserialize<T>(Wire) ??
            throw new InvalidOperationException("没有收到操作结果。");
    }

    private async Task ClearAsync()
    {
        if (_closed) return;
        try { await _session.ExecuteAsync("apps.clear", Empty, Handle, _closing.Token); }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
    }

    private async Task LoadListAsync()
    {
        if (_loading || _closed) return;
        _loading = true;
        _refresh.Enabled = false;
        ResetSelection();
        _inventory = [];
        _rows.Items.Clear();
        _count.Text = "正在读取已安装软件…";
        _notes.Visible = false;
        try
        {
            Inventory list = await RunAsync<Inventory>("apps.list", Empty);
            if (_closed) return;
            _inventory = list.Rows;
            _notes.Text = string.Join(Environment.NewLine, list.Notes);
            _notes.Visible = list.Notes.Length != 0;
            RenderRows();
        }
        catch (Exception)
        {
            if (!_closed) _count.Text = "未能读取已安装软件，请刷新重试。";
        }
        finally
        {
            _loading = false;
            if (!_closed) _refresh.Enabled = true;
        }
    }

    private void RenderRows()
    {
        _rebuilding = true;
        _rows.BeginUpdate();
        try
        {
            string filter = _filter.Text.Trim();
            _rows.Items.Clear();
            foreach (var row in _inventory.Where(r => r.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                r.Publisher.Contains(filter, StringComparison.OrdinalIgnoreCase)))
            {
                string size = long.TryParse(row.SizeBytes, NumberStyles.None, CultureInfo.InvariantCulture, out long bytes)
                    ? $"{bytes:N0} B" : "未知";
                _rows.Items.Add(new ListViewItem([row.Name, row.Publisher, size, row.Source]) { Tag = row });
            }
            _count.Text = _rows.Items.Count == 0 ? "没有匹配的安装登记。" : $"显示 {_rows.Items.Count} 条安装登记";
        }
        finally { _rows.EndUpdate(); _rebuilding = false; }
    }

    private Row? Selected => _rows.SelectedItems.Count == 1 ? _rows.SelectedItems[0].Tag as Row : null;
    private bool IsCurrent(long generation, string id) => !_closed && !_loading && _generation == generation && Selected?.Id == id;

    private void ResetSelection()
    {
        ++_generation;
        // Do not defer host invalidation to an async continuation or the modal message loop.
        _session.InvalidateView();
        if (_confirmation is { IsDisposed: false } pending) pending.DialogResult = DialogResult.Cancel;
        _decision = null;
        _canCheck = false;
        _details.Clear();
        _details.Visible = false;
        _status.Text = "";
        UpdateActions();
    }

    private async Task InspectSelectionAsync(string? note = null)
    {
        ResetSelection();
        var generation = _generation;
        var row = Selected;
        await ClearAsync();
        if (row is null || !IsCurrent(generation, row.Id)) return;
        if (_submitting)
        {
            _status.Text = "正在处理卸载请求…";
            return;
        }
        _status.Text = "正在核实卸载方式…";
        try
        {
            var result = await RunAsync<Inspection>("apps.inspect", JsonSerializer.SerializeToElement(new { id = row.Id }));
            if (!IsCurrent(generation, row.Id) || result.Id != row.Id) return;
            _decision = result;
            _canCheck = result.Attempt?.CanCheck == true;
            if (result.Path is not null)
            {
                _details.Text = DescribeTarget(result);
                _details.Visible = true;
            }
            _status.Text = note ?? result.Attempt?.Message ?? (result.State == "missing"
                ? "找不到卸载文件。可先修复或重装软件，再卸载。"
                : result.Message.Length != 0 ? result.Message
                : result.Available ? "已核实卸载方式。" : "未能核实卸载方式。");
        }
        catch (Exception)
        {
            if (IsCurrent(generation, row.Id)) _status.Text = "未能核实卸载方式。";
        }
        finally { if (IsCurrent(generation, row.Id)) UpdateActions(); }
    }

    private async Task ConfirmAndSubmitAsync()
    {
        if (_closed || _loading || _submitting || _checking || Selected is not { } row ||
            _decision is not { Available: true } choice || choice.Id != row.Id) return;
        long generation = _generation;
        _submitting = true;
        UpdateActions();
        bool cancelledHere = false;
        bool sentToSession = false;
        try
        {
            bool confirmed = ShowConfirmation(row, choice);
            if (IsCurrent(generation, row.Id) && ReferenceEquals(choice, _decision))
            {
                if (!confirmed) cancelledHere = true;
                else
                {
                    _decision = null; // Local re-entry guard in addition to the session's one-use token.
                    _canCheck = false;
                    _status.Text = "正在处理卸载请求…";
                    sentToSession = true;
                    var receipt = await RunAsync<Receipt>("apps.submit",
                        JsonSerializer.SerializeToElement(new { id = row.Id, token = choice.Token }));
                    if (IsCurrent(generation, row.Id) && receipt.Id == row.Id)
                    {
                        _status.Text = receipt.Message;
                        _canCheck = receipt.CanCheck;
                    }
                }
            }
        }
        catch (Exception)
        {
            if (IsCurrent(generation, row.Id))
            {
                _status.Text = sentToSession ? "未能确认卸载请求，请刷新后核对原安装登记。" : "未能打开卸载确认。";
                if (sentToSession) _decision = null;
            }
        }
        finally
        {
            _submitting = false;
            if (!_closed) UpdateActions();
        }
        if (!_closed && !_loading)
        {
            if (cancelledHere) await InspectSelectionAsync("已取消，未发出卸载请求。");
            else if (!IsCurrent(generation, row.Id) && Selected is not null) await InspectSelectionAsync();
        }
    }

    private bool ShowConfirmation(Row row, Inspection choice)
    {
        using var dialog = new Form
        {
            Name = "PilotUninstallConfirm", Text = "确认卸载", StartPosition = FormStartPosition.CenterParent,
            AutoScaleMode = AutoScaleMode.Dpi, ClientSize = new(590, 276), MinimumSize = new(380, 220),
            ShowInTaskbar = false, MinimizeBox = false, MaximizeBox = false
        };
        using var details = TextOutput("PilotUninstallConfirmDetails", "卸载确认内容", 150);
        details.Text = row.Name + "  ·  " + row.Publisher + Environment.NewLine + Environment.NewLine + DescribeTarget(choice);
        details.Visible = true;
        var ok = new Button { Name = "PilotUninstallConfirmOK", Text = "卸载", AutoSize = true, DialogResult = DialogResult.OK };
        var cancel = new Button { Name = "PilotUninstallConfirmCancel", Text = "取消", AutoSize = true, DialogResult = DialogResult.Cancel };
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        buttons.Controls.AddRange([cancel, ok]);
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new(12), ColumnCount = 1, RowCount = 2 };
        panel.ColumnStyles.Add(new(SizeType.Percent, 100));
        panel.RowStyles.Add(new(SizeType.Percent, 100));
        panel.RowStyles.Add(new(SizeType.AutoSize));
        panel.Controls.Add(details, 0, 0);
        panel.Controls.Add(buttons, 0, 1);
        dialog.Controls.Add(panel);
        dialog.AcceptButton = cancel; // Enter defaults to cancel; only the explicit 卸载 button authorizes.
        dialog.CancelButton = cancel;
        dialog.Shown += (_, _) => cancel.Focus();
        _confirmation = dialog;
        try { return dialog.ShowDialog(this) == DialogResult.OK; }
        finally { _confirmation = null; }
    }

    private static string DescribeTarget(Inspection value)
    {
        string label = value.State == "windows" ? "Windows 目标" : "卸载文件";
        var details = new List<string> { label + "：" + value.Path };
        if (value.Arguments.Length != 0)
        {
            string arguments = string.Join("  ", value.Arguments);
            details.Add(value.Arguments.SequenceEqual(["/allusers"])
                ? "卸载范围：这台电脑的所有用户（/allusers）" : "参数：" + arguments);
        }
        if (value.MayPrompt) details.Add("Windows 可能请求管理员确认。");
        return string.Join(Environment.NewLine, details);
    }

    private async Task CheckAsync()
    {
        if (_closed || _loading || _submitting || _checking || !_canCheck || Selected is not { } row) return;
        long generation = _generation;
        _checking = true;
        _status.Text = "正在核对原安装登记…";
        UpdateActions();
        try
        {
            var outcome = await RunAsync<Outcome>("apps.check", JsonSerializer.SerializeToElement(new { id = row.Id }));
            if (IsCurrent(generation, row.Id) && outcome.Id == row.Id) _status.Text = outcome.Message;
        }
        catch (Exception)
        {
            if (IsCurrent(generation, row.Id)) _status.Text = "未能核对原安装登记。";
        }
        finally
        {
            _checking = false;
            if (!_closed) UpdateActions();
        }
    }

    private void UpdateActions()
    {
        _uninstall.Visible = _decision?.Available == true;
        _uninstall.Enabled = _uninstall.Visible && !_loading && !_submitting && !_checking;
        _check.Visible = _canCheck;
        _check.Enabled = _canCheck && !_loading && !_submitting && !_checking;
    }

    private void Stop()
    {
        if (_closed) return;
        _closed = true;
        ++_generation;
        _session.InvalidateView();
        if (_confirmation is { IsDisposed: false } pending) pending.DialogResult = DialogResult.Cancel;
        _closing.Cancel();
        _closing.Dispose();
    }

    protected override void OnFormClosed(FormClosedEventArgs e) { Stop(); base.OnFormClosed(e); }
    protected override void Dispose(bool disposing) { if (disposing) Stop(); base.Dispose(disposing); }
}

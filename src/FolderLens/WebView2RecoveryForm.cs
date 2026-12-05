using System.Runtime.InteropServices;

namespace FolderLens;

internal sealed class WebView2RecoveryForm : Form
{
    private readonly Label _status = new()
    {
        Name = "RecoveryStatus", AutoSize = true, MaximumSize = new(475, 0), Margin = new(0, 12, 0, 0)
    };

    internal WebView2RecoveryForm(WebViewDiagnostic diagnostic, Action openData, Func<TempRecoveryService>? recovery)
    {
        Name = "FolderLensWebViewRecovery";
        Text = ProductCaption.VersionedName + " · 界面恢复";
        AccessibleName = "FolderLens 界面恢复";
        AutoScaleMode = AutoScaleMode.Font;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ClientSize = new(535, 315);
        FolderLensIcon.Apply(this);
        var layout = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoScroll = true, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Padding = new(24, 20, 24, 18)
        };
        Label Heading(string text, string name) => new()
        {
            Name = name, Text = text, AccessibleName = text, AutoSize = true, MaximumSize = new(475, 0),
            Margin = new(0, 0, 0, 8)
        };
        layout.Controls.Add(Heading(diagnostic.Reason, "RecoveryReason"));
        layout.Controls.Add(Heading(diagnostic.Next, "RecoveryNext"));
        var help = RecoveryButton("打开微软官方 WebView2 下载说明", "RecoveryHelp", 0);
        var copy = RecoveryButton("复制诊断信息", "RecoveryCopy", 1);
        var data = RecoveryButton("打开数据目录", "RecoveryData", 2);
        var restore = RecoveryButton("还原本版本暂存文件…", "RecoveryRestore", 3);
        var close = RecoveryButton("关闭", "RecoveryClose", 4);
        close.DialogResult = DialogResult.Cancel;
        close.Click += (_, _) => Close();
        help.Click += (_, _) => TryAction(WindowsTools.OpenWebViewDownload, "未能打开微软官方页面。");
        copy.Click += (_, _) => TryAction(() =>
        {
            Clipboard.SetText(diagnostic.ClipboardText);
            ShowStatus("已复制诊断信息。");
        }, "未能访问剪贴板，请重试。");
        data.Click += async (_, _) =>
        {
            data.Enabled = false;
            try { await Task.Run(openData); ShowStatus("已打开数据目录。"); }
            catch (Exception ex) when (IsExpected(ex)) { ShowStatus("数据目录不存在、不可访问或无法安全打开。"); }
            finally { if (!IsDisposed) data.Enabled = true; }
        };
        restore.Enabled = recovery is not null;
        if (recovery is not null) restore.Click += (_, _) =>
        {
            using var form = new LocalTempRestoreForm(recovery());
            form.ShowDialog(this);
        };
        layout.Controls.AddRange([help, copy, data, restore, close, _status]);
        Controls.Add(layout);
        CancelButton = close;
        ActiveControl = copy;
    }

    private static Button RecoveryButton(string text, string name, int tab) => new()
    {
        Name = name, AccessibleName = text, Text = text, AutoSize = true,
        Margin = new(0, 0, 0, 5), TabIndex = tab, TabStop = true, UseVisualStyleBackColor = true
    };

    private void TryAction(Action action, string failure)
    {
        try { action(); }
        catch (Exception ex) when (IsExpected(ex)) { ShowStatus(failure); }
    }

    private void ShowStatus(string message)
    {
        if (IsDisposed || Disposing) return;
        _status.Text = message;
        _status.AccessibleName = message;
        if (_status.IsHandleCreated) _status.AccessibilityObject.RaiseLiveRegionChanged();
    }

    private static bool IsExpected(Exception ex) => ex is IOException or UnauthorizedAccessException or
        ArgumentException or InvalidOperationException or ExternalException or System.Security.SecurityException;
}

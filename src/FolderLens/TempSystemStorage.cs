using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal sealed record TempSystemGroup(string Category, string? SourcePath, string? Bytes, string Quality, string? Reason);

// L2 is deliberately separate from recovery: results contain no file IDs and can never authorize mutation.
internal sealed class TempSystemStorage(string windowsDirectory, Func<CancellationToken, TempSystemGroup> readRecycle,
    Action openSettings)
{
    private const int EntryLimit = 12_000;
    private const int DepthLimit = 8;
    private const string SettingsUri = "ms-settings:storagesense";
    private static readonly string[] DeliveryPath =
        ["ServiceProfiles", "NetworkService", "AppData", "Local", "Microsoft", "Windows", "DeliveryOptimization", "Cache"];
    private static readonly string[] UpdatePath = ["SoftwareDistribution", "Download"];

    internal TempSystemStorage() : this(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        ReadRecycleBins, StartSettings) { }

    internal TempSystemGroup[] Read(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return [readRecycle(token), ReadCache("deliveryOptimization", DeliveryPath, token),
            ReadCache("windowsUpdate", UpdatePath, token)];
    }

    internal void OpenSettings() => openSettings();

    private static void StartSettings()
    {
        try
        {
            using var launch = Process.Start(new ProcessStartInfo(SettingsUri) { UseShellExecute = true });
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            throw new InvalidOperationException("无法打开 Windows 设置，请从“系统 → 存储”进入。", error);
        }
    }

    private TempSystemGroup ReadCache(string category, string[] segments, CancellationToken token)
    {
        string? source = null;
        var retained = new List<SafeFileHandle>();
        try
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(windowsDirectory)) return Unknown(category, null, "无法核验 Windows 固定目录。");
            source = LocalDirectory.NormalizePath(Path.Join(windowsDirectory, Path.Join(segments)));
            if (!LocalDirectory.IsFixedDrive(source)) return Unknown(category, source, "不是受支持的本地磁盘。");
            using var root = LocalDirectory.OpenPath(source, true, token, out var rootIssue, retained);
            if (root is null) return Unknown(category, source, rootIssue switch
            {
                ScanIssue.AccessDenied => "需系统权限，未提升权限。",
                ScanIssue.Disappeared => "未能核验默认缓存位置；未查询其他位置。",
                _ => "固定目录不可读或无法安全核验。"
            });
            if (LocalDirectory.GetIdentity(root) is not { } rootId)
                return Unknown(category, source, "无法核验固定目录身份。");

            decimal bytes = 0;
            int remaining = EntryLimit, known = 0;
            bool limited = false;
            ScanIssue issue = ScanIssue.None;
            Walk(root, 0);
            if (LocalDirectory.GetIdentity(root) != rootId)
                return Unknown(category, source, "扫描期间目录身份已变化。");
            string? reason = (issue & ScanIssue.AccessDenied) != 0 ? "部分内容需系统权限，未提升权限。" :
                limited ? "达到只读统计上限。" : issue != ScanIssue.None ?
                "已跳过不可读、离线、链接或已变化的项目。" : null;
            return reason is null ? new(category, source, Exact(bytes), "complete", null) :
                known > 0 ? new(category, source, Exact(bytes), "partial", reason) : Unknown(category, source, reason);

            void Walk(SafeFileHandle parent, int depth)
            {
                if (remaining == 0) { limited = true; return; }
                var children = new List<LocalDirectory.Entry>();
                var result = LocalDirectory.ReadContents(parent, children, (length, problem) =>
                {
                    --remaining;
                    if (problem != ScanIssue.None) issue |= problem;
                    else
                    {
                        bytes += length; // Kernel directory metadata only; never opens the file contents.
                        ++known;
                    }
                }, token, captureIds: true, maxEntries: remaining);
                remaining -= children.Count;
                issue |= result;
                if (result == ScanIssue.IoError && remaining == 0) limited = true;
                foreach (var entry in children)
                {
                    token.ThrowIfCancellationRequested();
                    if (remaining == 0 || depth == DepthLimit) { limited = true; break; }
                    if (entry.Issue != ScanIssue.None) { issue |= entry.Issue; continue; }
                    using var child = LocalDirectory.OpenChild(parent, entry.Name, list: true, out var childIssue, holdName: true);
                    if (child is null) { issue |= childIssue; continue; }
                    if (LocalDirectory.GetIdentity(child) != new DirectoryIdentity(rootId.VolumeSerial, entry.Id))
                    {
                        issue |= ScanIssue.Changed;
                        continue;
                    }
                    Walk(child, depth + 1);
                }
            }
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            return Unknown(category, source, error is UnauthorizedAccessException ?
                "需系统权限，未提升权限。" : "无法读取或核验固定缓存位置。");
        }
        finally
        {
            foreach (var handle in retained) handle.Dispose();
        }
    }

    private static TempSystemGroup ReadRecycleBins(CancellationToken token)
    {
        const string category = "recycle";
        decimal bytes = 0;
        int known = 0, unknown = 0;
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                token.ThrowIfCancellationRequested();
                if (drive.DriveType != DriveType.Fixed) continue;
                var info = new RecycleBinInfo { Size = (uint)Marshal.SizeOf<RecycleBinInfo>() };
                if (SHQueryRecycleBinW(drive.Name, ref info) == 0 && info.Bytes >= 0 && info.Count >= 0)
                {
                    bytes += info.Bytes;
                    ++known;
                }
                else ++unknown;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or EntryPointNotFoundException)
        {
            ++unknown;
        }
        return known == 0 ? Unknown(category, null, "Windows 未返回可核验的本地磁盘回收站大小。") :
            unknown > 0 ? new(category, null, Exact(bytes), "partial", "部分本地磁盘的回收站不可读。") :
            new(category, null, Exact(bytes), "complete", null);
    }

    private static TempSystemGroup Unknown(string category, string? source, string reason) =>
        new(category, source, null, "unknown", reason);
    private static string Exact(decimal value) => value.ToString(CultureInfo.InvariantCulture);

    [StructLayout(LayoutKind.Sequential)]
    private struct RecycleBinInfo
    {
        internal uint Size;
        internal long Bytes;
        internal long Count;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHQueryRecycleBinW(string rootPath, ref RecycleBinInfo info);
}

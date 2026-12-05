using System.ComponentModel;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal sealed partial class TempRecoveryService
{
    private static string DescribeFileLock(RecoveryNative.FileLockException failure, SafeFileHandle parent,
        string name, string target, Action<SafeFileHandle> verifyWitness, string manualRetry, string? scopeNote = null)
    {
        string description;
        bool verified = false;
        try
        {
            // The exclusive operation has ended. No retry, content access or delete access:
            // reopen only metadata below the still-pinned, verified parent, sharing all access.
            using var file = RecoveryNative.OpenFile(parent, name, forRename: false);
            verifyWitness(file);
            if (LocalHandlePath.GetCanonicalPath(parent) is not string parentPath ||
                LocalHandlePath.GetCanonicalPath(file) is not string path ||
                !string.Equals(path, Path.Join(parentPath, name), StringComparison.Ordinal))
                throw new IOException("无法确认当前文件仍位于固定目录并保有原文件名。");

            verified = true;
            description = FileLockLookup.Describe(file, path);
        }
        catch (Exception ex) when (IsOperationalFailure(ex) || ex is Win32Exception or DllNotFoundException)
        {
            description = (verified ? "系统占用查询未完成：" : "未能重新核验文件，未查询占用程序：") + ex.Message;
        }

        string mapped = failure.IsMappedFile ? "\n系统报告有打开的内存映射，查询不一定能识别映射进程。" : "";
        string scope = scopeNote is null ? "" : "\n" + scopeNote;
        return $"{target}：{description}\n跳过原因：{failure.Message}{mapped}{scope}\n{manualRetry}";
    }
}

namespace FolderLens;

internal sealed partial class AppTrafficSource
{
    // This is only called by the explicit row action. Sampling retains the basename, not the path.
    internal static unsafe ContentsFolder VerifyNetworkProcessFolder(int pid, long expectedStart, string expectedName,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        const string identityFailure = "进程已退出、身份已变化或当前权限不足。";
        if (pid <= 4 || expectedStart <= 0 || string.IsNullOrWhiteSpace(expectedName) || expectedName == NameUnknown)
            throw new InvalidOperationException(identityFailure);

        using var process = ProcessNative.OpenProcess(QueryIdentityAccess, 0, pid);
        if (!TryReadLiveStart(process, out long start) || start != expectedStart)
            throw new InvalidOperationException(identityFailure);

        var path = new char[32768];
        uint count = (uint)path.Length;
        fixed (char* buffer = path)
            if (ProcessNative.QueryFullProcessImageNameW(process, 0, buffer, ref count) == 0 ||
                count == 0 || count >= (uint)path.Length)
                throw new InvalidOperationException("无法从进程句柄读取程序路径。");

        string image = new(path, 0, (int)count);
        if (!Path.GetFileName(image).Equals(expectedName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(identityFailure);

        // Refuse UNC, device, alternate or noncanonical paths. OpenPath also rejects
        // mapped drives, SUBST, and any reparse-point ancestor without traversing it.
        string normalized = LocalDirectory.NormalizePath(image);
        if (!image.Equals(normalized, StringComparison.OrdinalIgnoreCase) ||
            Path.GetDirectoryName(normalized) is not { } parent)
            throw new InvalidOperationException("程序路径不是可核实的本机文件系统路径。");

        using var directory = LocalDirectory.OpenPath(parent, list: false, token, out var issue);
        if (directory is null)
            throw new InvalidOperationException(FolderScanner.Describe(issue));
        if (LocalDirectory.GetIdentity(directory) is not { } identity)
            throw new InvalidOperationException("无法核实程序所在目录的身份。");

        token.ThrowIfCancellationRequested();
        if (!IsProcessRunning(process))
            throw new InvalidOperationException(identityFailure);
        return new(parent, identity);
    }
}

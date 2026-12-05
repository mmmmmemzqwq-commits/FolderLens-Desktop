namespace FolderLens;

internal readonly record struct ContentsFolder(string Path, DirectoryIdentity Identity);

internal sealed record BrowserFileItem(string FullPath, bool? IsDirectory, DirectoryIdentity? Identity);

internal sealed record BrowserClipboardSnapshot(uint Sequence, bool IsMove, IReadOnlyList<BrowserFileItem> Items);

internal sealed record BrowserFileResult(int Succeeded, int Skipped, string Message);

internal interface IBrowserClipboard
{
    bool HasFiles();
    void Put(BrowserFileItem item, bool move);
    BrowserClipboardSnapshot Read();
    void FinishMove(BrowserClipboardSnapshot snapshot);
}

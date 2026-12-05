namespace FolderLens;

// Value contract shared by the Explorer boundary; the classic ContentsForm UI is not linked here.
internal readonly record struct ContentsFolder(string Path, DirectoryIdentity Identity);

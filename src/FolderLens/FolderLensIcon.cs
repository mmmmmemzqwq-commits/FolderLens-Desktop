namespace FolderLens;

internal static class FolderLensIcon
{
    internal static Icon Load()
    {
        using Stream source = typeof(FolderLensIcon).Assembly.GetManifestResourceStream("FolderLens.AppIcon.ico")
            ?? throw new InvalidOperationException("Application icon resource is missing.");
        using var icon = new Icon(source);
        return (Icon)icon.Clone();
    }

    internal static void Apply(Form form)
    {
        Icon icon = Load();
        form.Icon = icon;
        form.Disposed += (_, _) => icon.Dispose();
    }
}

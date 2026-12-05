using System.Text.Json.Serialization;

namespace FolderLens;

internal readonly record struct DesktopWindowState(Rectangle Bounds, bool Maximized);

internal sealed class DesktopWindowPlacement(string anchor, params string[] segments)
{
    internal static readonly Size Minimum = new(570, 400);
    private static readonly Size Preferred = new(1296, 839);
    private readonly ProfileJson<Placement> _file = new(anchor, segments, "window-placement.json");

    private sealed record Placement(
        [property: JsonRequired] int Version, [property: JsonRequired] int X, [property: JsonRequired] int Y,
        [property: JsonRequired] int Width, [property: JsonRequired] int Height,
        [property: JsonRequired] bool Maximized);

    internal DesktopWindowState? Read()
    {
        if (_file.Read() is not { Version: 1 } saved) return null;
        var bounds = new Rectangle(saved.X, saved.Y, saved.Width, saved.Height);
        return Valid(bounds) ? new DesktopWindowState(bounds, saved.Maximized) : null;
    }

    internal void Save(Rectangle bounds, bool maximized)
    {
        if (Valid(bounds)) _file.TryWrite(new(1, bounds.X, bounds.Y, bounds.Width, bounds.Height, maximized));
    }

    internal static bool Valid(Rectangle bounds) =>
        bounds.X is >= -1_000_000 and <= 1_000_000 && bounds.Y is >= -1_000_000 and <= 1_000_000 &&
        bounds.Width is >= 64 and <= 32768 && bounds.Height is >= 64 and <= 32768;

    internal static Rectangle Fit(Rectangle? saved, IReadOnlyList<Rectangle> workingAreas, Rectangle fallback) =>
        Fit(saved, workingAreas, fallback, out _);

    internal static Rectangle Fit(Rectangle? saved, IReadOnlyList<Rectangle> workingAreas, Rectangle fallback, out bool restored)
    {
        restored = false;
        Rectangle area = fallback;
        if (saved is not Rectangle desired || !Valid(desired) ||
            !TryFindArea(desired, workingAreas, out area))
        {
            int width = Math.Clamp(fallback.Width - 64, Math.Min(Minimum.Width, fallback.Width), Math.Min(Preferred.Width, fallback.Width));
            int height = Math.Clamp(fallback.Height - 64, Math.Min(Minimum.Height, fallback.Height), Math.Min(Preferred.Height, fallback.Height));
            return new Rectangle(fallback.X + (fallback.Width - width) / 2,
                fallback.Y + (fallback.Height - height) / 2, width, height);
        }
        restored = true;
        int fitWidth = Math.Clamp(desired.Width, Math.Min(Minimum.Width, area.Width), area.Width);
        int fitHeight = Math.Clamp(desired.Height, Math.Min(Minimum.Height, area.Height), area.Height);
        return new Rectangle(Math.Clamp(desired.X, area.Left, area.Right - fitWidth),
            Math.Clamp(desired.Y, area.Top, area.Bottom - fitHeight), fitWidth, fitHeight);
    }

    private static bool TryFindArea(Rectangle desired, IReadOnlyList<Rectangle> workingAreas, out Rectangle area)
    {
        area = Rectangle.Empty;
        long best = 0;
        foreach (Rectangle candidate in workingAreas)
        {
            Rectangle overlap = Rectangle.Intersect(desired, candidate);
            // An isolated strip isn't enough to identify the previous monitor.
            if (overlap.Width < Math.Min(100, candidate.Width) || overlap.Height < Math.Min(50, candidate.Height))
                continue;
            long pixels = (long)overlap.Width * overlap.Height;
            if (pixels <= best) continue;
            best = pixels;
            area = candidate;
        }
        return best > 0;
    }
}

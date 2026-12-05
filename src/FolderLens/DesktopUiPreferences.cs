using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal sealed class DesktopUiPreferences(string anchor, params string[] segments)
{
    private const string DefaultTheme = "system";
    private const string DefaultSizeUnit = "binary";
    private readonly ProfileJson<Preference> _file = new(anchor, segments, "ui-prefs.json");

    private sealed record Preference([property: JsonRequired] int Version, [property: JsonRequired] string Theme,
        string SizeUnit = DefaultSizeUnit);
    internal sealed record Presentation(string Theme, string SizeUnit);

    internal Presentation Dispatch(string operation, JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("外观参数有误。");
        if (operation == "desktop.prefs.get" && !args.EnumerateObject().Any())
            return Read();
        if (operation != "desktop.prefs.set") throw new ArgumentException("外观参数有误。");

        string? theme = null, sizeUnit = null;
        foreach (var field in args.EnumerateObject())
        {
            string? value = field.Value.ValueKind == JsonValueKind.String ? field.Value.GetString() : null;
            if (field.NameEquals("theme") && theme is null && IsTheme(value)) theme = value;
            else if (field.NameEquals("sizeUnit") && sizeUnit is null && IsSizeUnit(value)) sizeUnit = value;
            else throw new ArgumentException("外观参数有误。");
        }
        if (theme is null && sizeUnit is null)
            throw new ArgumentException("外观参数有误。");
        var saved = Read();
        var next = new Presentation(theme ?? saved.Theme, sizeUnit ?? saved.SizeUnit);
        if (!_file.TryWrite(new(1, next.Theme, next.SizeUnit)))
            throw new InvalidOperationException("外观设置未能保存，请重试。");
        return next;
    }

    private Presentation Read() => _file.Read() is { Version: 1 } saved && IsTheme(saved.Theme) && IsSizeUnit(saved.SizeUnit)
        ? new(saved.Theme, saved.SizeUnit) : new(DefaultTheme, DefaultSizeUnit);

    private static bool IsTheme(string? theme) => theme is "system" or "light" or "dark";
    private static bool IsSizeUnit(string? unit) => unit is "binary" or "decimal";
}

// Only the desktop host supplies the LocalAppData anchor and fixed profile segments.
// Relative opens and held ancestor names keep the operation on the verified local volume.
internal sealed class ProfileJson<T>(string anchor, string[] segments, string name) where T : class
{
    private const int MaxBytes = 4096;
    private const uint ReadData = 1, WriteData = 2, Delete = 0x10000, ShareAll = 7, NonDirectory = 0x40;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) {
        MaxDepth = 4, PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict, AllowDuplicateProperties = false,
    };

    internal T? Read()
    {
        try
        {
            using var pins = new ProfilePins();
            var parent = pins.Open(anchor, segments, create: false);
            if (parent is null) return null;
            using var file = OpenFile(parent, name, ReadData);
            if (file is null || RecoveryNative.Snapshot(file).Length is < 2 or > MaxBytes) return null;
            // Bound the read even if another local process modifies the size.
            using var stream = new FileStream(file, FileAccess.Read);
            Span<byte> bytes = stackalloc byte[MaxBytes + 1];
            int count = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            return count <= MaxBytes ? JsonSerializer.Deserialize<T>(bytes[..count], Json) : null;
        }
        catch (Exception e) when (IsStorageFailure(e) || e is JsonException) { return null; }
    }

    internal bool TryWrite(T value)
    {
        try
        {
            using var pins = new ProfilePins();
            var parent = pins.Open(anchor, segments, create: true);
            if (parent is null) return false;

            byte[] data = JsonSerializer.SerializeToUtf8Bytes(value, Json);
            if (data.Length > MaxBytes) return false;
            string tempName = name + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using var temp = LocalDirectory.OpenRelative(parent, tempName, LocalDirectory.FileReadAttributes | WriteData | Delete,
                0, RecoveryNative.CreateNew, NonDirectory, out _, refuseReparse: true);
            if (temp is null) return false;
            bool committed = false;
            try
            {
                var tempId = RecoveryNative.Snapshot(temp).Identity;
                if (LocalDirectory.GetIdentity(parent) is not { } parentId || parentId.VolumeSerial != tempId.VolumeSerial)
                    return false;
                RandomAccess.Write(temp, data, 0);
                RandomAccess.FlushToDisk(temp);

                // Validate an existing entry without following it. The final rename changes
                // only this directory entry, never opens or writes the previous target.
                bool replace;
                using (var target = OpenFile(parent, name, 0))
                {
                    replace = target is not null;
                    if (target is not null && RecoveryNative.Snapshot(target).Identity.VolumeSerial != parentId.VolumeSerial)
                        return false;
                }
                // NTFS requires the previous entry to be closed for replacement. Even if it
                // changes now, both names are resolved under the same held directory handle.
                RecoveryNative.PublishProfileFile(temp, parent, name, replaceExisting: replace);
                committed = true;
                return true;
            }
            finally
            {
                if (!committed)
                {
                    try { RecoveryNative.MarkForDeletion(temp); }
                    catch (IOException) { /* Never clean up through an unverified path. */ }
                }
            }
        }
        catch (Exception e) when (IsStorageFailure(e)) { return false; }
    }

    private static SafeFileHandle? OpenFile(SafeFileHandle parent, string name, uint access)
    {
        var file = LocalDirectory.OpenRelative(parent, name, access | LocalDirectory.FileReadAttributes, ShareAll,
            RecoveryNative.Open, NonDirectory, out int error, refuseReparse: true);
        if (file is null && error is not (2 or 3))
            throw new IOException("无法安全打开应用配置文件。");
        return file;
    }

    private static bool IsStorageFailure(Exception e) =>
        e is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException;

    private sealed class ProfilePins : IDisposable
    {
        private readonly List<SafeFileHandle> _parents = [];

        internal SafeFileHandle? Open(string path, string[] children, bool create)
        {
            string localPath = LocalDirectory.NormalizePath(path);
            if (!LocalDirectory.IsFixedDrive(localPath)) return null;
            var current = LocalDirectory.OpenPath(localPath, list: false, default, out _, _parents);
            if (current is null) return null;
            _parents.Add(current);
            RecoveryNative.RequireNtfs(current);
            foreach (string child in children)
            {
                var next = RecoveryNative.OpenDirectory(current, child,
                    create ? RecoveryNative.OpenOrCreate : RecoveryNative.Open, list: false);
                if (next is null) return null;
                _parents.Add(next);
                current = next;
            }
            return current;
        }

        public void Dispose()
        {
            for (int i = _parents.Count - 1; i >= 0; --i) _parents[i].Dispose();
        }
    }
}

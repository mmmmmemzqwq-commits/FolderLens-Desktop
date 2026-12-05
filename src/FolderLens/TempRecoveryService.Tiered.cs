using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal sealed partial class TempRecoveryService
{
    private const string TierPrefix = "r2-";
    private const string TierPayload = "payload.bin";
    private const string TierManifest = "record.v2.bin";
    private const uint TierMagic = 0x32524C46; // FLR2
    private const int MaxManifestBytes = 16 * 1024;
    private const int RecreatedLimit = 2048;
    private readonly object _recreatedGate = new();
    private readonly Dictionary<RecreatedParent, DirectoryIdentity> _recreated = [];

    // Authority for a newly created directory lasts only in this window. A different
    // existing ID after restart must not be treated as the same original directory.
    private sealed record RecreatedParent(TempSourceRule Rule, DirectoryIdentity Root, string Prefix, DirectoryIdentity Previous);

    private sealed record TierRecord(TempPreviewWitness Witness, string Name, DirectoryIdentity AppData,
        DirectoryIdentity Store, FileId File, long Bytes, long Created, long Written,
        DateTimeOffset StagedUtc, FileAttributes Attributes);

    private TempActionResult StageTier(TempPreviewRow row, TempPreviewWitness witness, Action<Action>? commit)
    {
        try
        {
            VerifyTierWitness(witness, row.Name);
            witness = witness with { RelativeRoot = [.. witness.RelativeRoot],
                RelativeParent = [.. witness.RelativeParent], AncestorIds = [.. witness.AncestorIds] };
            VerifyTierWitness(witness, row.Name);
            if (row.Identity is not { } observed || observed.File == default || row.Bytes < 0)
                throw new IOException("未能核验预览条目的来源或文件身份，请重新预览。");
            preview.CheckStageAllowed(witness);

            using var pins = new DirectoryPins();
            using var appData = preview.OpenAppDataForRecovery(pins.Parents);
            RecoveryNative.RequireNtfs(appData);
            var appId = RequireIdentity(appData);
            string originalPath = TierPath(appData, witness, row.Name);
            if (!string.Equals(originalPath, row.FullPath, StringComparison.Ordinal))
                throw new IOException("预览条目不在已核验的分类来源下，请重新预览。");

            var parent = OpenTierParent(appData, witness, pins, recreate: false);
            if (RequireIdentity(parent) != observed.Source)
                throw new IOException("原目录身份已变，请重新预览。");
            using var file = RecoveryNative.OpenFile(parent, row.Name, forRename: true);
            var snapshot = RecoveryNative.Snapshot(file);
            var now = preview.UtcNow;
            if (!HasExactName(file, row.Name) || snapshot.Identity != new DirectoryIdentity(observed.Source.VolumeSerial, observed.File) ||
                snapshot.Length != row.Bytes || snapshot.Created != observed.CreationFileTime ||
                snapshot.Written != row.LastWriteUtc.ToFileTime() || snapshot.Changed != observed.ChangeFileTime ||
                snapshot.Attributes != observed.Attributes || !TempPreviewService.IsOldEnough(snapshot.Written, now, witness.AgeDays))
                throw new IOException("文件已变化、被替换或不再符合年龄与属性条件，请重新预览。");

            using var store = OpenStore(appData, pins, create: true, list: false)!;
            var storeId = RequireIdentity(store);
            RequireSameVolume(observed.Source, storeId);
            var record = new TierRecord(witness, row.Name, appId, storeId, snapshot.Identity.File,
                snapshot.Length, snapshot.Created, snapshot.Written, now, snapshot.Attributes);
            byte[] manifest = EncodeTier(record);
            string key = TierKey(manifest);
            using var entry = RecoveryNative.OpenDirectory(store, key, RecoveryNative.CreateNew, list: true)!;
            RequireSameVolume(storeId, RequireIdentity(entry));
            if (!HasExactName(entry, key) || ReadTierEntries(entry) != (false, false))
                throw new IOException("无法核验新暂存记录目录为空。");

            // The manifest is durable first. With no payload, the record is an interrupted
            // attempt, not a staged item. The single no-replace rename is the commit.
            using (var meta = RecoveryNative.OpenTierManifest(entry, create: true))
            {
                RandomAccess.Write(meta, manifest, 0);
                RandomAccess.FlushToDisk(meta);
            }
            pins.Verify(appData, store, entry);
            if (RecoveryNative.Snapshot(file) != snapshot || !HasExactName(file, row.Name))
                throw new IOException("文件在暂存前发生变化，请重新预览。");
            VerifyTierAnchor(appData, witness, pins);
            CommitWrite(commit, () =>
            {
                preview.CheckStageAllowed(witness); // Exclusive file handle and current view.
                RecoveryNative.RenameTierPayload(file, entry, TierPayload);
            });
            return new(row.Name, true, "已移入可恢复暂存区，未永久删除。", snapshot.Length);
        }
        catch (Exception ex) when (IsOperationalFailure(ex))
        {
            return new(row.Name, false, ex.Message, 0);
        }
    }

    private TempActionResult RestoreTier(TempRecoveryItem item, Action<Action>? commit)
    {
        int createdParents = 0;
        try
        {
            using var pins = new DirectoryPins();
            using var appData = preview.OpenAppDataForRecovery(pins.Parents);
            RecoveryNative.RequireNtfs(appData);
            using var store = OpenStore(appData, pins, create: false, list: false)
                ?? throw new IOException("可恢复暂存区不存在。");
            var storeId = RequireIdentity(store);
            using var entry = OpenRecord(store, storeId, item.Key);
            var record = ReadTier(entry, appData, storeId, item.Key)
                ?? throw new IOException("暂存文件已还原或丢失，请刷新清单。");
            if (MakeTierItem(appData, item.Key, record) != item)
                throw new IOException("待还原条目与固定分类记录不符，请刷新清单。");
            using var file = RecoveryNative.OpenFile(entry, TierPayload, forRename: true);
            var snapshot = VerifyTierPayload(record, file);

            preview.CheckStageAllowed(record.Witness);
            var parent = OpenTierParent(appData, record.Witness, pins, recreate: true, commit,
                () => ++createdParents);
            pins.Verify(appData, store, entry);
            if (VerifyTierPayload(record, file) != snapshot)
                throw new IOException("暂存文件在还原前发生变化。");
            VerifyTierAnchor(appData, record.Witness, pins);
            CommitWrite(commit, () =>
            {
                preview.CheckStageAllowed(record.Witness);
                RecoveryNative.RenameTierPayload(file, parent, record.Name);
            });
            return new(item.Name, true, "已还原至原来的位置。", record.Bytes);
        }
        catch (Exception ex) when (IsOperationalFailure(ex))
        {
            string detail = createdParents == 0 ? ex.Message :
                ex.Message + $" 已重建 {createdParents} 个父目录；暂存副本未移回。";
            return new(item.Name, false, detail, 0);
        }
    }

    private void VerifyTierAnchor(SafeFileHandle appData, TempPreviewWitness witness, DirectoryPins pins)
    {
        using var current = preview.OpenTierRoot(appData, witness.Rule, witness.RelativeRoot, pins.Parents,
            expectedChromiumProfile: witness.ChromiumProfileIdentity, expectedRoamingAnchor: witness.RoamingAnchorIdentity);
        if (RequireIdentity(current) != witness.RootIdentity)
            throw new IOException("固定来源目录的身份已变化，未处理。");
    }

    private SafeFileHandle OpenTierParent(SafeFileHandle appData, TempPreviewWitness witness, DirectoryPins pins,
        bool recreate, Action<Action>? commit = null, Action? created = null)
    {
        var parent = preview.OpenTierRoot(appData, witness.Rule, witness.RelativeRoot, pins.Parents,
            expectedChromiumProfile: witness.ChromiumProfileIdentity, expectedRoamingAnchor: witness.RoamingAnchorIdentity);
        pins.Parents.Add(parent);
        if (RequireIdentity(parent) != witness.RootIdentity)
            throw new IOException("固定来源目录的身份已变化，未处理。");

        string path = "";
        for (int i = 0; i < witness.RelativeParent.Length; i++)
        {
            string name = witness.RelativeParent[i];
            path = path.Length == 0 ? name : path + "\\" + name;
            var key = new RecreatedParent(witness.Rule, witness.RootIdentity, path, witness.AncestorIds[i]);
            var next = RecoveryNative.OpenDirectory(parent, name, RecoveryNative.Open, list: false);
            if (next is null && !recreate) throw new IOException("预览的原父目录已不存在，请重新预览。");
            bool made = next is null;
            if (made) CommitWrite(commit, () =>
            {
                preview.CheckStageAllowed(witness);
                next = RecoveryNative.OpenDirectory(parent, name, RecoveryNative.CreateNew, list: false);
                if (next is not null) created?.Invoke();
            });
            var opened = next ?? throw new IOException("无法核验待还原父目录。");
            pins.Parents.Add(opened);
            var actual = RequireIdentity(opened);
            RequireSameVolume(witness.RootIdentity, actual);
            if (!HasExactName(opened, name))
                throw new IOException("目录名称已经变化，未处理。");
            lock (_recreatedGate)
            {
                if (made)
                {
                    if (_recreated.Count < RecreatedLimit || _recreated.ContainsKey(key))
                        _recreated[key] = actual;
                }
                else if (actual != key.Previous && (!recreate || _recreated.GetValueOrDefault(key) != actual))
                    throw new IOException("原父目录已被不同目录替换，未还原。");
            }
            parent = opened;
        }
        return parent;
    }

    private TempRecoveryItem MakeTierItem(SafeFileHandle appData, string key, TierRecord record)
    {
        var w = record.Witness;
        var relative = JoinTierPath(w.RelativeParent, record.Name);
        return new(key, record.Name, TierPath(appData, w, record.Name), record.Bytes, record.StagedUtc)
            { Rule = w.Rule, RelativePath = relative };
    }

    private string TierPath(SafeFileHandle appData, TempPreviewWitness w, string name)
    {
        string? source = w.RoamingAnchorIdentity.HasValue ? preview.TierAnchorPath(w.Rule, w.RelativeRoot) :
            LocalHandlePath.GetCanonicalPath(appData);
        string anchor = source ?? throw new IOException("无法核验固定应用数据目录的路径。");
        return Path.Join(anchor, JoinTierPath(w.RelativeRoot.Concat(w.RelativeParent), name));
    }

    private static string JoinTierPath(IEnumerable<string> parts, string name) => string.Join('\\', parts.Append(name));

    private static void VerifyTierWitness(TempPreviewWitness w, string name, bool allowLegacyChromium = false,
        bool allowHistoricalUserTemp = false)
    {
        if (w.RelativeRoot is not { Length: >= 1 and <= 12 } || w.RelativeParent is not { Length: <= 8 } ||
            w.AncestorIds is null || w.AncestorIds.Length != w.RelativeParent.Length ||
            w.RootIdentity.File == default || !TempPreviewService.IsTierRelativePath(w.Rule, w.RelativeRoot,
                w.RelativeParent, name, w.AgeDays, allowHistoricalUserTemp) ||
            w.AncestorIds.Any(x => x.File == default || x.VolumeSerial != w.RootIdentity.VolumeSerial))
            throw new IOException("暂存记录的分类、相对路径或父目录身份无效。");
        bool chromium = TempPreviewService.ChromiumRule(w.Rule);
        if (w.ChromiumProfileIdentity is { } profile)
        {
            if (!chromium || profile.File == default || profile.VolumeSerial != w.RootIdentity.VolumeSerial)
                throw new IOException("浏览器配置目录身份无效。");
        }
        else if (chromium && !(allowLegacyChromium &&
            string.Equals(w.RelativeRoot[3], "Default", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("无法核验浏览器配置目录身份。");
        bool roaming = TempPreviewService.IsRoamingTierRoot(w.Rule, w.RelativeRoot);
        if (roaming != w.RoamingAnchorIdentity.HasValue || (w.RoamingAnchorIdentity is { } anchor &&
            (anchor.File == default || anchor.VolumeSerial != w.RootIdentity.VolumeSerial)))
            throw new IOException("无法核验固定漫游应用数据来源的身份。");
    }

    private static RecoveryNative.FileSnapshot VerifyTierPayload(TierRecord record, SafeFileHandle file)
    {
        var snapshot = RecoveryNative.Snapshot(file);
        var expectedAttrs = (record.Attributes & ~FileAttributes.Normal) | FileAttributes.Archive;
        if (!HasExactName(file, TierPayload) ||
            snapshot.Identity != new DirectoryIdentity(record.Witness.RootIdentity.VolumeSerial, record.File) ||
            snapshot.Length != record.Bytes || snapshot.Created != record.Created || snapshot.Written != record.Written ||
            snapshot.Attributes != expectedAttrs ||
            !TempPreviewService.IsOldEnough(snapshot.Written, record.StagedUtc, record.Witness.AgeDays))
            throw new IOException("暂存文件或分类记录指纹不匹配，未处理该条目。");
        return snapshot;
    }

    private static bool IsTierKey(string? key) => key is { Length: 67 } &&
        key.StartsWith(TierPrefix, StringComparison.Ordinal) &&
        !key.AsSpan(TierPrefix.Length).ContainsAnyExcept("0123456789ABCDEF");

    private static string TierKey(ReadOnlySpan<byte> manifest) =>
        TierPrefix + Convert.ToHexString(SHA256.HashData(manifest));

    private static (bool Manifest, bool Payload) ReadTierEntries(SafeFileHandle entry)
    {
        var dirs = new List<LocalDirectory.Entry>(1);
        bool manifest = false, payload = false, invalid = false;
        var issue = LocalDirectory.ReadContents(entry, dirs, file: null, default, maxEntries: 2,
            metadata: (name, _, _, _, _, _, flags, _) =>
            {
                if (flags != ScanIssue.None) invalid = true;
                else if (name.SequenceEqual(TierManifest) && !manifest) manifest = true;
                else if (name.SequenceEqual(TierPayload) && !payload) payload = true;
                else invalid = true;
            });
        if (issue != ScanIssue.None || invalid || dirs.Count != 0 || (payload && !manifest))
            throw new IOException("暂存记录含额外条目、链接或缺失的分类清单。");
        return (manifest, payload);
    }

    private static TierRecord? ReadTier(SafeFileHandle entry, SafeFileHandle appData, DirectoryIdentity store, string key)
    {
        if (!IsTierKey(key)) throw new IOException("找不到有效分类暂存记录。");
        if (!ReadTierEntries(entry).Payload) return null;
        using var meta = RecoveryNative.OpenTierManifest(entry, create: false);
        if (!HasExactName(meta, TierManifest))
            throw new IOException("分类清单名称已变化。");
        long length = RecoveryNative.Snapshot(meta).Length;
        if (length is <= 0 or > MaxManifestBytes)
            throw new IOException("分类清单大小无效。");
        byte[] bytes = new byte[checked((int)length)];
        using var readerStream = new FileStream(meta, FileAccess.Read);
        readerStream.ReadExactly(bytes);
        if (readerStream.ReadByte() != -1 || TierKey(bytes) != key)
            throw new IOException("分类清单的内容已变化。");

        using var reader = new BinaryReader(new MemoryStream(bytes, writable: false));
        uint magic = reader.ReadUInt32(), version = reader.ReadUInt32();
        if (magic != TierMagic || version is not (2 or 3 or 4) || reader.ReadBytes(16).Length != 16)
            throw new IOException("分类清单的版本不兼容。");
        var sourceRule = (TempSourceRule)reader.ReadByte();
        int ageDays = reader.ReadByte();
        var savedApp = ReadTierIdentity(reader);
        var savedStore = ReadTierIdentity(reader);
        var root = ReadTierIdentity(reader);
        DirectoryIdentity? profile = version == 3 ? ReadTierIdentity(reader) : null;
        DirectoryIdentity? roaming = version == 4 ? ReadTierIdentity(reader) : null;
        string[] rootNames = ReadTierNames(reader, 12);
        string[] parentNames = ReadTierNames(reader, 8);
        var ancestors = new DirectoryIdentity[parentNames.Length];
        for (int i = 0; i < ancestors.Length; i++) ancestors[i] = ReadTierIdentity(reader);
        string fileName = ReadTierName(reader);
        FileId file = new(reader.ReadUInt64(), reader.ReadUInt64());
        long size = reader.ReadInt64(), created = reader.ReadInt64(), written = reader.ReadInt64(), ticks = reader.ReadInt64();
        var attrs = (FileAttributes)reader.ReadUInt32();
        if (reader.BaseStream.Position != bytes.Length || savedApp != RequireIdentity(appData) || savedStore != store ||
            savedApp.VolumeSerial != root.VolumeSerial || store.VolumeSerial != root.VolumeSerial ||
            ticks is <= 0 || ticks > DateTimeOffset.MaxValue.UtcTicks || size < 0 || file == default ||
            !TempPreviewService.HasCandidateAttributes(attrs))
            throw new IOException("分类清单的来源或文件属性无效。");
        TempPreviewWitness w = new(sourceRule, rootNames, root, parentNames, ancestors, ageDays)
            { ChromiumProfileIdentity = profile, RoamingAnchorIdentity = roaming };
        // Existing v2 Default records retain their original root-identity guard.
        VerifyTierWitness(w, fileName, allowLegacyChromium: version == 2, allowHistoricalUserTemp: true);
        return new(w, fileName, savedApp, savedStore, file, size, created, written, new DateTimeOffset(ticks, TimeSpan.Zero), attrs);
    }

    private static byte[] EncodeTier(TierRecord record)
    {
        var w = record.Witness;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(TierMagic);
        writer.Write(w.RoamingAnchorIdentity.HasValue ? 4u : w.ChromiumProfileIdentity.HasValue ? 3u : 2u);
        writer.Write(Guid.NewGuid().ToByteArray());
        writer.Write((byte)w.Rule);
        writer.Write((byte)w.AgeDays);
        WriteTierIdentity(writer, record.AppData);
        WriteTierIdentity(writer, record.Store);
        WriteTierIdentity(writer, w.RootIdentity);
        if (w.ChromiumProfileIdentity is { } profile) WriteTierIdentity(writer, profile);
        if (w.RoamingAnchorIdentity is { } roaming) WriteTierIdentity(writer, roaming);
        WriteTierNames(writer, w.RelativeRoot);
        WriteTierNames(writer, w.RelativeParent);
        foreach (var ancestor in w.AncestorIds) WriteTierIdentity(writer, ancestor);
        WriteTierName(writer, record.Name);
        writer.Write(record.File.Low);
        writer.Write(record.File.High);
        writer.Write(record.Bytes);
        writer.Write(record.Created);
        writer.Write(record.Written);
        writer.Write(record.StagedUtc.UtcTicks);
        writer.Write((uint)record.Attributes);
        if (stream.Length > MaxManifestBytes)
            throw new IOException("分类清单超过保存上限。");
        return stream.ToArray();
    }

    private static void WriteTierIdentity(BinaryWriter writer, DirectoryIdentity id)
    {
        writer.Write(id.VolumeSerial);
        writer.Write(id.File.Low);
        writer.Write(id.File.High);
    }

    private static DirectoryIdentity ReadTierIdentity(BinaryReader reader) =>
        new(reader.ReadUInt64(), new(reader.ReadUInt64(), reader.ReadUInt64()));

    private static void WriteTierNames(BinaryWriter writer, string[] names)
    {
        writer.Write((byte)names.Length);
        foreach (string name in names) WriteTierName(writer, name);
    }

    private static void WriteTierName(BinaryWriter writer, string name)
    {
        if (name.Length is < 1 or > 255) throw new IOException("分类清单含无效文件名。");
        writer.Write((ushort)name.Length);
        writer.Write(MemoryMarshal.AsBytes(name.AsSpan()));
    }

    private static string[] ReadTierNames(BinaryReader reader, int limit)
    {
        int count = reader.ReadByte();
        if (count > limit) throw new IOException("分类清单路径深度无效。");
        var names = new string[count];
        for (int i = 0; i < names.Length; i++) names[i] = ReadTierName(reader);
        return names;
    }

    private static string ReadTierName(BinaryReader reader)
    {
        int length = reader.ReadUInt16();
        if (length is < 1 or > 255) throw new IOException("分类清单含无效文件名。");
        return string.Create(length, reader, static (destination, input) =>
            input.BaseStream.ReadExactly(MemoryMarshal.AsBytes(destination)));
    }
}

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FolderLens;

internal sealed partial class AiProvider
{
    private const int MaxStoreBytes = 64 * 1024;
    private static readonly byte[] StoreEntropy = Encoding.UTF8.GetBytes("FolderLens:ai-provider:settings:v1");

    private static string MutexName(string path) =>
        @"Local\FolderLens-AiProvider-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));

    private T WithStore<T>(Func<T> action)
    {
        bool acquired = false;
        try
        {
            try { acquired = settingsMutex.WaitOne(TimeSpan.FromSeconds(3)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
                throw Fail("settings_busy", "API 设置正在其他窗口保存，请稍后重试。");
            return action();
        }
        finally { if (acquired) settingsMutex.ReleaseMutex(); }
    }

    private StoredSettings ReadRecord()
    {
        static StoredSettings Empty(string revision) => new(1, revision, "", "", null);

        byte[] bytes;
        try
        {
            using var file = new FileStream(configPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            bytes = new byte[(int)Math.Min(file.Length, MaxStoreBytes + 1L)];
            file.ReadExactly(bytes);
        }
        catch (FileNotFoundException) { return Empty(EmptyRevision); }
        catch (DirectoryNotFoundException) { return Empty(EmptyRevision); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // The getter never surfaces an OS path or a decryption exception. Save/Clear can still attempt a repair.
            return Empty("unavailable");
        }

        string CorruptRevision() => "invalid-" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (bytes.Length == 0 || bytes.Length > MaxStoreBytes)
            return Empty(CorruptRevision());
        byte[]? cleartext = null;
        try
        {
            cleartext = TransformDpapi(bytes, protect: false);
            var record = JsonSerializer.Deserialize<StoredSettings>(cleartext);
            if (record is null || record.FormatVersion != 1 ||
                !Guid.TryParseExact(record.Revision, "N", out _) ||
                record.BaseUrl is null || record.Model is null || !ValidToolProtocol(record.Protocol) ||
                (record.Key is not null && !IsValidKey(record.Key)))
                return Empty(CorruptRevision());
            if (record.BaseUrl.Length == 0 && record.Model.Length == 0 && record.Key is null)
                return Empty(record.Revision);
            // DPAPI v1 predates these optional fields. Never surface an unredacted privacy mode.
            if (!record.AutoDiagnose && !record.RedactLocalNames) record = record with { RedactLocalNames = true };
            return string.Equals(record.BaseUrl, NormalizeBaseUrl(record.BaseUrl), StringComparison.Ordinal) &&
                string.Equals(record.Model, NormalizeModel(record.Model), StringComparison.Ordinal)
                ? record : Empty(CorruptRevision());
        }
        catch (Exception ex) when (ex is AiProviderException or CryptographicException or JsonException)
        {
            return Empty(CorruptRevision());
        }
        finally { if (cleartext is not null) CryptographicOperations.ZeroMemory(cleartext); }
    }

    private StoredSettings WriteRecord(StoredSettings record)
    {
        byte[]? cleartext = null;
        string? pendingPath = null;
        try
        {
            cleartext = JsonSerializer.SerializeToUtf8Bytes(record);
            byte[] encrypted = TransformDpapi(cleartext, protect: true);
            if (encrypted.Length > MaxStoreBytes)
                throw Fail("settings_unavailable", "API 设置过大，未写入。");
            string directory = Path.GetDirectoryName(configPath)!;
            Directory.CreateDirectory(directory);
            pendingPath = Path.Join(directory, ".folderlens-ai-" + Guid.NewGuid().ToString("N") + ".tmp");
            using (var file = new FileStream(pendingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(encrypted);
                file.Flush(flushToDisk: true);
            }
            File.Move(pendingPath, configPath, overwrite: true);
            return record;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or System.Security.SecurityException)
        {
            throw Fail("settings_unavailable", "无法安全写入 API 设置，请检查 Windows 用户配置后重试。");
        }
        finally
        {
            if (cleartext is not null) CryptographicOperations.ZeroMemory(cleartext);
            if (pendingPath is not null)
            {
                try { File.Delete(pendingPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            }
        }
    }

    private const int CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        internal int Size;
        internal IntPtr Data;
    }

    private static byte[] TransformDpapi(byte[] source, bool protect)
    {
        GCHandle pinnedSource = default;
        GCHandle pinnedEntropy = default;
        DataBlob output = default;
        try
        {
            pinnedSource = GCHandle.Alloc(source, GCHandleType.Pinned);
            pinnedEntropy = GCHandle.Alloc(StoreEntropy, GCHandleType.Pinned);
            var input = new DataBlob { Size = source.Length, Data = pinnedSource.AddrOfPinnedObject() };
            var entropy = new DataBlob { Size = StoreEntropy.Length, Data = pinnedEntropy.AddrOfPinnedObject() };
            // Omitting CRYPTPROTECT_LOCAL_MACHINE scopes encryption to the current Windows user.
            bool success = protect
                ? CryptProtectData(ref input, null, ref entropy, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output);
            if (!success || output.Size <= 0 || output.Size > MaxStoreBytes || output.Data == IntPtr.Zero)
                throw new CryptographicException();
            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, output.Size);
            return result;
        }
        finally
        {
            if (output.Data != IntPtr.Zero)
            {
                if (!protect && output.Size is > 0 and <= MaxStoreBytes)
                {
                    // DPAPI allocates the native buffer. Erase decrypted material before releasing it.
                    byte[] zeros = new byte[output.Size];
                    Marshal.Copy(zeros, 0, output.Data, zeros.Length);
                }
                LocalFree(output.Data);
            }
            if (pinnedEntropy.IsAllocated) pinnedEntropy.Free();
            if (pinnedSource.IsAllocated) pinnedSource.Free();
        }
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, ref DataBlob optionalEntropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("crypt32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, ref DataBlob optionalEntropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr allocation);
}

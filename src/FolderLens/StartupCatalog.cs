using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace FolderLens;

internal enum StartupAttributionSource { Unresolved, Filename, StaticShortcut, SelfReportedVersion, SignedImage, PackageRegistration }

internal sealed record StartupAttribution(StartupAttributionSource Source, string? Product, string? Publisher)
{
    internal string Level => Source switch
    {
        StartupAttributionSource.SignedImage => "verified",
        StartupAttributionSource.Filename or StartupAttributionSource.StaticShortcut or
            StartupAttributionSource.SelfReportedVersion or StartupAttributionSource.PackageRegistration => "inferred",
        _ => "unverified",
    };
    internal string Label => Source switch
    {
        StartupAttributionSource.SignedImage => "已核实",
        StartupAttributionSource.PackageRegistration => "包登记",
        StartupAttributionSource.Filename or StartupAttributionSource.StaticShortcut or
            StartupAttributionSource.SelfReportedVersion => "推测",
        _ => "未核实",
    };
}

internal sealed record StartupItem(string Name, StartupAttribution Attribution, string Source, string Impact, string Evidence)
{
    public StartupTarget? Target { get; init; }
    public StartupModernInfo? Modern { get; init; }
    public StartupFlag Switch { get; init; } = new(StartupState.Unknown, false,
        "没有可核对的启动项身份。", null);
}
internal sealed record StartupInventory(IReadOnlyList<StartupItem> Items, IReadOnlyList<string> Notes);
internal sealed record StartupFileMetadata(string? ProductName, string? CompanyName);
internal sealed record StartupExecutableProbe(StartupFileMetadata? Version, string? VerifiedPublisher,
    string? OriginalFileName = null, string? InternalName = null);

internal static partial class StartupCatalog
{
    private const int MaxEntriesPerSource = 512, MaxCommandChars = 4096, MaxPathChars = 1024;
    private static readonly string[] RunKey = ["SOFTWARE", "Microsoft", "Windows", "CurrentVersion", "Run"];
    private const string NormalImpact = "如果该入口原本生效，关闭后下次登录不再由此入口自动启动；不拦截手动启动，也不改变其他启动入口。";
    private const string UnknownImpact = "无法确认此项会启动什么或是否会启动。关闭一个原本生效的入口只影响下次登录时从该入口自动启动，不拦截手动启动。";
    private static readonly Guid UserStartup = new("B97D20BB-F46A-4C97-BA10-5E3608430854");
    private static readonly Guid CommonStartup = new("82A5EA35-D9CD-47C5-9629-E15D2F714E6E");
    private static readonly string[] ReservedDeviceNames = ["CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$"];

    // A host's version strings identify the host, not the configured program, script or component.
    private static readonly HashSet<string> Hosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "powershell_ise", "pwsh", "wscript", "cscript", "mshta", "rundll32", "regsvr32",
        "dllhost", "msiexec", "explorer", "conhost", "wt", "windowsterminal", "openconsole", "runas", "forfiles",
        "taskeng", "taskhostw", "svchost", "wsl", "bash", "sh", "busybox", "ubuntu", "dotnet", "java", "javaw",
        "python", "pythonw", "python3", "py", "pyw", "node", "nodejs", "npx", "ruby", "perl", "php", "electron"
    };

    internal static StartupInventory Read(CancellationToken token, ManagedServiceRestoreStore? restoreStore = null)
    {
        var items = new List<StartupItem>();
        var notes = new List<string>();
        var inspection = new FileInspection(token);
        bool hasWowViews = Environment.Is64BitOperatingSystem;
        // HKCU\Software (outside selected class subkeys) is shared, while HKLM\Software\…\Run is redirected.
        ReadRun(StartupSourceKind.UserRun, "当前用户 · HKCU Run（共享视图）", items, notes, inspection);
        ReadRun(StartupSourceKind.MachineRun64,
            hasWowViews ? "所有用户 · HKLM Run（64 位视图）" : "所有用户 · HKLM Run", items, notes, inspection);
        if (hasWowViews)
            ReadRun(StartupSourceKind.MachineRun32, "所有用户 · HKLM Run（32 位视图）", items, notes, inspection);
        EnumerateKnownFolder(StartupSourceKind.UserFolder, "当前用户 · Startup 文件夹", items, notes, inspection);
        EnumerateKnownFolder(StartupSourceKind.CommonFolder, "所有用户 · 公共 Startup 文件夹", items, notes, inspection);
        inspection.AppendLimitNote(notes);
        LoadSwitches(items, token);
        AddModernStartup(items, notes, token, restoreStore);
        return Finish(items, notes);
    }

    internal static StartupInventory ReadStartupDirectory(string path, string source, CancellationToken token)
    {
        var items = new List<StartupItem>();
        var notes = new List<string>();
        var inspection = new FileInspection(token);
        // A caller-supplied path/label is never a trusted Startup source.
        ReadDirectory(path, source, items, notes, inspection, kind: null);
        inspection.AppendLimitNote(notes);
        token.ThrowIfCancellationRequested();
        return Finish(items, notes);
    }

    internal static StartupItem DescribeRunValue(string name, string source, object? value, RegistryValueKind kind,
        CancellationToken token) => DescribeRunValue(name, source, value, kind, new FileInspection(token).ReadDirectImage);

    internal static StartupItem DescribeRunValue(string name, string source, object? value, RegistryValueKind kind,
        Func<string, StartupExecutableProbe?> inspect)
    {
        string displayName = Display(name, MaxTargetNameChars, "（默认值或无可显示名称）");
        if (kind is not (RegistryValueKind.String or RegistryValueKind.ExpandString) || value is not string command)
            return Unknown(displayName, source, "只观察到注册表值；数据类型不受支持或未读取。", UnknownImpact);
        if (!TryGetRunExecutable(command, out string path))
            return Unknown(displayName, source, "只观察到注册表配置；无法从值中确认明确的本地 EXE 路径。不解析参数、脚本或环境变量。", UnknownImpact);

        return DescribeExecutable(displayName, source, path, "Run 值中的明确绝对盘符 EXE 路径（未执行命令）", inspect);
    }

    internal static StartupItem DescribeStaticShortcut(string name, string source, string path,
        Func<string, StartupExecutableProbe?> inspect) =>
        DescribeExecutable(name, source, path, "快捷方式 LinkInfo 记录的 EXE 路径（静态线索，未通过系统解析）",
            inspect, isStaticShortcut: true);

    private static StartupInventory Finish(List<StartupItem> items, List<string> notes) => new(
        Array.AsReadOnly(items.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Source, StringComparer.Ordinal).ThenBy(x => x.Name, StringComparer.Ordinal).ToArray()),
        Array.AsReadOnly(notes.ToArray()));

    private static void ReadRun(StartupSourceKind kind, string source, List<StartupItem> items,
        List<string> notes, FileInspection inspection)
    {
        inspection.Token.ThrowIfCancellationRequested();
        if (!TryGetRunLocation(kind, out nint hive, out uint view)) return;
        int opened = OpenRunKey(hive, view, inspection.Token, out var key);
        using (key)
        {
            if (opened is 2 or 3) return; // A standard Run key does not need to exist.
            if (opened != 0 || key is null)
            {
                notes.Add($"{source}：未读取（{(opened switch { 5 => "没有读取权限", 4395 => "未跟随注册表链接", _ => "注册表访问失败" })}）。");
                return;
            }

            // Bound allocations even for oversized values; a string need not be NUL terminated.
            var nameBuffer = new char[MaxRegistryNameChars];
            var dataBuffer = new byte[MaxRawRunBytes];
            int unread = 0;
            int start = items.Count;
            try
            {
                for (uint i = 0; i <= MaxEntriesPerSource; i++)
                {
                    inspection.Token.ThrowIfCancellationRequested();
                    int enumerated = ReadRunNameAt(key, i, nameBuffer, out string name);
                    if (enumerated == 259) break; // ERROR_NO_MORE_ITEMS
                    if (i == MaxEntriesPerSource || enumerated != 0)
                    {
                        notes.Add($"{source}：只显示部分结果（达到条目上限或读取中断）。");
                        ForgetTargets(items, start);
                        break;
                    }

                    bool queried = ReadRunDataAt(key, i, name, nameBuffer, dataBuffer, out uint type, out int length);
                    ReadOnlySpan<byte> raw = dataBuffer.AsSpan(0, length);
                    string? value = null;
                    if (queried && type is 1 or 2 && (length & 1) == 0)
                        value = Encoding.Unicode.GetString(raw).TrimEnd('\0');
                    if (!queried || (type is 1 or 2 && value is null)) ++unread;
                    var item = DescribeRunValue(name, source, value, (RegistryValueKind)type, inspection.ReadDirectImage);
                    if (value is not null && IsUsableRunData(type, raw) && IsSelectableName(name))
                        item = item with { Target = new(kind, name, RunFingerprint(kind, name, type, raw)) };
                    items.Add(item);
                }
            }
            finally { CryptographicOperations.ZeroMemory(dataBuffer); }
            if (unread != 0) notes.Add($"{source}：{unread} 个值读取失败、格式异常或超过长度上限，仅列出名称。");
        }
    }

    private static unsafe int OpenRunKey(nint hive, uint view, CancellationToken token, out SafeRegistryHandle? key)
    {
        const uint openLink = 8, queryValue = 1, regLink = 6;
        key = null;
        SafeRegistryHandle? parent = null;
        try
        {
            // Open one component at a time; a registry symbolic link must not expand our scope.
            foreach (string component in RunKey)
            {
                token.ThrowIfCancellationRequested();
                int opened = RegOpenKeyExW(parent?.DangerousGetHandle() ?? hive, component, openLink, queryValue | view, out var child);
                GC.KeepAlive(parent);
                if (opened != 0)
                {
                    child?.Dispose();
                    return opened;
                }
                parent?.Dispose();
                parent = child;
                uint ignored = 0;
                int queried = RegQueryValueExW(child, "SymbolicLinkValue", 0, out uint type, null, ref ignored);
                if (queried == 0 && type == regLink) return 4395;
                if (queried is not (0 or 2)) return queried;
            }
            key = parent;
            parent = null;
            return 0;
        }
        finally { parent?.Dispose(); }
    }

    private static void EnumerateKnownFolder(StartupSourceKind kind, string source, List<StartupItem> items, List<string> notes,
        FileInspection inspection)
    {
        inspection.Token.ThrowIfCancellationRequested();
        if (GetStartupFolder(kind) is not { Length: > 0 } path)
            notes.Add($"{source}：未获得系统目录位置。");
        else
            ReadDirectory(path, source, items, notes, inspection, kind);
    }

    private static void ReadDirectory(string path, string source, List<StartupItem> items, List<string> notes,
        FileInspection inspection, StartupSourceKind? kind)
    {
        int start = items.Count;
        List<SafeFileHandle>? retainedParents = kind.HasValue ? [] : null;
        try
        {
            using var guarded = retainedParents is null ? null :
                OpenLocalDirectory(path, list: true, inspection.Token, out _, retainedParents);
            // If the known location cannot be pinned, retain the original read-only view.
            bool targetable = guarded is not null;
            if (!targetable && retainedParents is not null) DisposeRetained(retainedParents);
            ScanIssue issue = ScanIssue.None;
            using var fallback = targetable ? null : OpenLocalDirectory(path, list: true, inspection.Token, out issue);
            var directory = guarded ?? fallback;
            if (directory is null)
            {
                notes.Add($"{source}：{ExplainDirectoryIssue(issue)}。");
                return;
            }

            issue = LocalDirectory.ReadContents(directory, null, null, inspection.Token, captureIds: targetable, metadata:
                (name, length, attributes, created, written, changed, fileIssue, id) =>
                {
                    if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) return;
                    string file = name.ToString();
                    string displayName = Display(file, MaxTargetNameChars, "（无可显示名称）");
                    if (fileIssue != ScanIssue.None || ((uint)attributes & UnsafeFileAttributes) != 0 || !IsSafeComponent(file))
                    {
                        items.Add(Unknown(displayName, source, "仅列出目录名称；未打开链接、脱机/云文件或属性不明的条目。", UnknownImpact));
                        return;
                    }

                    // Keep the receipt open while collecting metadata about this name.
                    SafeFileHandle? receipt = null;
                    StartupTarget? targetIdentity = null;
                    if (targetable && kind is { } realKind && IsSelectableName(file) &&
                        CaptureFolderFingerprint(directory, realKind, file,
                            new(length, attributes, created, written, changed, id), out receipt) is { } fingerprint)
                        targetIdentity = new(realKind, file, fingerprint);
                    using (receipt)
                    {
                        StartupItem item;
                        if (file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                        {
                            string? target = inspection.ReadLink(directory, file, length);
                            item = target is not null
                                ? DescribeStaticShortcut(displayName, source, target, inspection.ReadShortcutImage)
                                : Unknown(displayName, source, "快捷方式的目标未核实；仅列出快捷方式文件名，未调用系统解析。", UnknownImpact);
                        }
                        else if (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        {
                            string filePath = path.EndsWith('\\') ? path + file : path + "\\" + file;
                            item = DescribeExecutable(displayName, source, filePath, "Startup 目录中的直属 EXE 文件",
                                _ => inspection.ReadDirectoryImage(directory, file, filePath, targetIdentity is not null));
                        }
                        else
                            item = Unknown(displayName, source, targetIdentity is null
                                ? "仅列出直属文件名；未打开文件或验证其启动行为。"
                                : "仅核对直属文件身份；未读取文件内容或验证其启动行为。", UnknownImpact);
                        items.Add(item with { Target = targetIdentity });
                    }
                }, maxEntries: MaxEntriesPerSource);

            if (issue != ScanIssue.None)
            {
                notes.Add($"{source}：只显示部分结果（达到条目上限或读取中断）。");
                ForgetTargets(items, start);
            }
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            notes.Add($"{source}：目录不可读，或读取中断。");
            ForgetTargets(items, start);
        }
        finally { if (retainedParents is not null) DisposeRetained(retainedParents); }
    }

    private static string ExplainDirectoryIssue(ScanIssue issue) => issue switch
    {
        ScanIssue.Disappeared => "目录不存在或已移除",
        ScanIssue.AccessDenied => "没有读取权限",
        ScanIssue.Offline or ScanIssue.SkippedLink => "未访问网络、链接、脱机或云文件夹",
        _ => "目录不符合安全读取条件或不可读"
    };

    private static StartupItem DescribeExecutable(string name, string source, string target, string evidence,
        Func<string, StartupExecutableProbe?> inspect, bool isStaticShortcut = false)
    {
        if (!IsExplicitExePath(target))
            return Unknown(name, source, evidence + "；没有明确的本地 EXE 目标。", UnknownImpact);
        string file = target[(target.LastIndexOf('\\') + 1)..];
        string stem = file[..^4];
        if (IsHostName(stem))
            return Unknown(name, source, evidence + "；可识别到宿主程序，不能据此确认所属软件。", UnknownImpact);

        StartupExecutableProbe? probe = inspect(target);
        if (probe?.VerifiedPublisher is not null && (IsHostName(probe.OriginalFileName) || IsHostName(probe.InternalName)))
            return Unknown(name, source, evidence + "；签名文件的内嵌名称指向宿主程序，不能据此确认所属软件。", UnknownImpact);
        StartupFileMetadata? metadata = probe?.Version;
        string rawProduct = metadata?.ProductName?.Trim() ?? "";
        string rawCompany = metadata?.CompanyName?.Trim() ?? "";
        string product = Display(rawProduct, 120, "");
        string company = Display(rawCompany, 120, "");
        string? signer = probe?.VerifiedPublisher;
        bool verified = !isStaticShortcut && product.Length != 0 && company.Length != 0 &&
            rawProduct == product && rawCompany == company &&
            string.Equals(signer, rawCompany, StringComparison.Ordinal);
        var attribution = new StartupAttribution(
            verified ? StartupAttributionSource.SignedImage :
            isStaticShortcut ? StartupAttributionSource.StaticShortcut :
            product.Length != 0 ? StartupAttributionSource.SelfReportedVersion : StartupAttributionSource.Filename,
            product.Length == 0 ? Display(stem, 120, "未核实") : product,
            company.Length == 0 ? null : company);
        string impact = NormalImpact;
        if ((stem.Equals("OneDrive", StringComparison.OrdinalIgnoreCase) &&
                product.Equals("Microsoft OneDrive", StringComparison.OrdinalIgnoreCase) &&
                company.Equals("Microsoft Corporation", StringComparison.OrdinalIgnoreCase)) ||
            (stem.Equals("Dropbox", StringComparison.OrdinalIgnoreCase) &&
                product.Equals("Dropbox", StringComparison.OrdinalIgnoreCase) &&
                (company.Equals("Dropbox, Inc.", StringComparison.OrdinalIgnoreCase) || company.Equals("Dropbox, Inc", StringComparison.OrdinalIgnoreCase))))
            impact = "从文件名和产品信息判断，这可能是同步客户端。若只由此入口自动启动，关闭后下次登录可能要手动启动它才会开始同步；仍可手动启动。";
        else
            impact += " 未核实此项的具体功能。";

        string basis = verified
            ? $"。离线核对通过：签名者组织「{company}」与文件内公司名一致，产品名来自同一已签名文件。只核对该 EXE，不证明安装或实际启动。"
            : product.Length == 0
                ? "；未取得可用的产品名，按文件名推测。"
                : (company.Length == 0 ? "；产品名" : $"；产品名与公司名「{company}」") +
                    "来自 EXE 内嵌版本信息，仅为文件自报，未证实归属。";
        return new(name, attribution, source, impact, evidence + basis);
    }

    private static StartupItem Unknown(string name, string source, string evidence, string impact) =>
        new(name, new(StartupAttributionSource.Unresolved, null, null), source, impact, evidence);

    private static bool IsHostName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        name = name.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (Hosts.Contains(name)) return true;
        // Version-suffixed interpreter binaries are hosts too.
        const string python3 = "python3.";
        return name.StartsWith(python3, StringComparison.OrdinalIgnoreCase) &&
            name.Length > python3.Length && name[python3.Length..].All(char.IsAsciiDigit);
    }

    private static bool TryGetRunExecutable(string command, out string path)
    {
        path = "";
        if (command.Length == 0 || command.Length > MaxCommandChars || command.Contains('\0')) return false;
        ReadOnlySpan<char> input = command.AsSpan().TrimStart(" \t");
        if (input.IsEmpty) return false;
        ReadOnlySpan<char> candidate;
        if (input[0] == '"')
        {
            int quote = input[1..].IndexOf('"') + 1;
            if (quote <= 1 || (quote + 1 < input.Length && input[quote + 1] is not (' ' or '\t'))) return false;
            candidate = input[1..quote];
        }
        else
        {
            int end = input.IndexOfAny(' ', '\t');
            candidate = end < 0 ? input : input[..end];
        }
        if (!IsExplicitExePath(candidate)) return false;
        path = candidate.ToString();
        return true;
    }

    private static bool IsExplicitExePath(ReadOnlySpan<char> path) =>
        path.Length >= 8 && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && IsLocalPath(path);

    private static bool IsLocalPath(ReadOnlySpan<char> path)
    {
        if (path.Length is < 3 or > MaxPathChars || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
            return false;
        var remaining = path[3..];
        for (int i = 0; !remaining.IsEmpty; ++i)
        {
            if (i == 48) return false;
            int slash = remaining.IndexOf('\\');
            if (slash < 0) return IsSafeComponent(remaining);
            if (!IsSafeComponent(remaining[..slash]) || slash + 1 == remaining.Length) return false;
            remaining = remaining[(slash + 1)..];
        }
        return true;
    }

    private static bool IsSafeComponent(ReadOnlySpan<char> component)
    {
        if (component.Length is < 1 or > 255 || component[0] == ' ' || component[^1] is ' ' or '.' ||
            component.ContainsAny("\"<>|:?*/\\%")) return false;
        foreach (Rune rune in component.EnumerateRunes())
            if (rune == Rune.ReplacementChar || Rune.IsControl(rune) || Rune.GetUnicodeCategory(rune) is
                UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) return false;
        int dot = component.IndexOf('.');
        ReadOnlySpan<char> baseName = (dot < 0 ? component : component[..dot]).TrimEnd(' ');
        foreach (var reserved in ReservedDeviceNames)
            if (baseName.Equals(reserved, StringComparison.OrdinalIgnoreCase)) return false;
        return !(baseName.Length == 4 && "123456789¹²³".Contains(baseName[3]) &&
            (baseName[..3].Equals("COM", StringComparison.OrdinalIgnoreCase) || baseName[..3].Equals("LPT", StringComparison.OrdinalIgnoreCase)));
    }

    private static string Display(string? input, int maxLength, string fallback)
    {
        if (string.IsNullOrEmpty(input)) return fallback;
        var builder = new StringBuilder(Math.Min(input.Length, maxLength));
        bool truncated = false;
        foreach (Rune r in input.EnumerateRunes())
        {
            if (builder.Length + r.Utf16SequenceLength > maxLength) { truncated = true; break; }
            if (Rune.IsControl(r) || Rune.GetUnicodeCategory(r) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                builder.Append(' ');
            else
                builder.Append(r.ToString());
        }
        string displayed = builder.ToString().Trim();
        return displayed.Length == 0 ? fallback : truncated ? displayed + "…" : displayed;
    }

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(nint key, string subKey, uint options, uint requested, out SafeRegistryHandle result);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern unsafe int RegEnumValueW(SafeRegistryHandle key, uint index, char* name, ref uint nameLength,
        nint reserved, uint* type, byte* data, uint* dataLength);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern unsafe int RegQueryValueExW(SafeRegistryHandle key, string name, nint reserved, out uint type,
        byte* data, ref uint dataLength);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid id, uint flags, nint token, out nint path);
}

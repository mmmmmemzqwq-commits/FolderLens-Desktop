using System.Runtime.InteropServices;
using System.Xml;
using System.Xml.Linq;

namespace FolderLens;

internal static partial class StartupCatalog
{
    private const int TaskFolderLimit = 96, TaskFolderDepth = 6, TaskDetailLimit = 48;

    private static ModernRead<ScheduledStartupObservation> ReadLocalScheduledTasks(CancellationToken token)
    {
        // Fixed local COM class. Only curated candidates have their definition and
        // ACL inspected, and these fields are never sent across the bridge.
        var type = Type.GetTypeFromCLSID(new Guid("0f87369f-a4e5-4cfc-bd3e-73e6154572dd"), throwOnError: false);
        if (type is null || Activator.CreateInstance(type) is not { } service)
            return new([], "本机任务计划程序接口不可用。");
        var results = new List<ScheduledStartupObservation>();
        int visitedFolders = 0, visitedTasks = 0;
        bool incomplete = false;
        try
        {
            token.ThrowIfCancellationRequested();
            ((dynamic)service).Connect();
            object root = ((dynamic)service).GetFolder(@"\");
            try { Walk(root, 0); }
            finally { ReleaseTaskCom(root); }
        }
        catch (Exception error) when (ModernReadFailure(error))
        {
            token.ThrowIfCancellationRequested();
            incomplete = true;
        }
        finally { ReleaseTaskCom(service); }
        return new(results, incomplete ? "部分任务目录或任务无法读取，或达到只读枚举上限。" : null);

        void Walk(object folder, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (++visitedFolders > TaskFolderLimit || visitedTasks >= MaxModernRows)
            { incomplete = true; return; }
            object? tasks = null, folders = null;
            try
            {
                string path = (string)((dynamic)folder).Path;
                if (IsWindowsTaskPath(path)) return;
                // GetTasks flag 1 includes hidden registered tasks, still respecting ACL.
                tasks = ((dynamic)folder).GetTasks(1);
                int count = (int)((dynamic)tasks).Count;
                for (int i = 1; i <= count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (++visitedTasks > MaxModernRows) { incomplete = true; return; }
                    object? task = null;
                    try
                    {
                        task = ((dynamic)tasks).Item(i);
                        var row = ObserveTask(task, service, token, ref incomplete);
                        if (row is not null) results.Add(row);
                    }
                    catch (Exception error) when (ModernReadFailure(error))
                    { incomplete = true; }
                    finally { ReleaseTaskCom(task); }
                }

                folders = ((dynamic)folder).GetFolders(0);
                int branches = (int)((dynamic)folders).Count;
                if (depth >= TaskFolderDepth) { incomplete |= branches > 0; return; }
                for (int i = 1; i <= branches; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (visitedFolders >= TaskFolderLimit || visitedTasks >= MaxModernRows)
                    { incomplete = true; return; }
                    object? child = null;
                    try { child = ((dynamic)folders).Item(i); Walk(child, depth + 1); }
                    catch (Exception error) when (ModernReadFailure(error)) { incomplete = true; }
                    finally { ReleaseTaskCom(child); }
                }
            }
            catch (Exception error) when (ModernReadFailure(error))
            {
                token.ThrowIfCancellationRequested();
                incomplete = true;
            }
            finally { ReleaseTaskCom(folders); ReleaseTaskCom(tasks); }
        }
    }

    internal static StartupItem? ReadManagedTask(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsKnownManagedUtility(StartupSourceKind.ManagedTask, path)) return null;
        var type = Type.GetTypeFromCLSID(new Guid("0f87369f-a4e5-4cfc-bd3e-73e6154572dd"), throwOnError: false);
        if (type is null || Activator.CreateInstance(type) is not { } service) return null;
        object? folder = null, task = null;
        try
        {
            ((dynamic)service).Connect();
            int split = path.LastIndexOf('\\');
            folder = ((dynamic)service).GetFolder(split > 0 ? path[..split] : @"\");
            task = ((dynamic)folder).GetTask(path[(split + 1)..]);
            string observed = (string)((dynamic)task).Path;
            if (!observed.Equals(path, StringComparison.Ordinal)) return null;
            bool incomplete = false;
            return ObserveTask(task, service, token, ref incomplete) is { } observation && !incomplete
                ? DescribeScheduledStartup(observation, new FileInspection(token).ReadDirectImage, WindowsPath(),
                    program => GetManagedImageWitness(program, token)) : null;
        }
        catch (Exception error) when (ModernReadFailure(error)) { token.ThrowIfCancellationRequested(); return null; }
        finally { ReleaseTaskCom(task); ReleaseTaskCom(folder); ReleaseTaskCom(service); }
    }

    private static ScheduledStartupObservation? ObserveTask(object task, object service, CancellationToken token, ref bool incomplete)
    {
        string path = (string)((dynamic)task).Path;
        if (path.Length is < 2 or > MaxPathChars || IsWindowsTaskPath(path)) return null;
        string name = (string)((dynamic)task).Name;
        bool? enabled;
        try { enabled = (bool)((dynamic)task).Enabled; }
        catch (Exception error) when (ModernReadFailure(error)) { enabled = null; incomplete = true; }
        object? definition = null, triggers = null, actions = null;
        bool? boot = null, logon = null;
        bool triggerPartial = false, nonStartupTrigger = false;
        string? program = null;
        bool otherActions = false;
        try
        {
            definition = ((dynamic)task).Definition;
            triggers = ((dynamic)definition).Triggers;
            int triggerCount = (int)((dynamic)triggers).Count;
            triggerPartial = triggerCount > TaskDetailLimit;
            for (int i = 1; i <= Math.Min(triggerCount, TaskDetailLimit); i++)
            {
                token.ThrowIfCancellationRequested();
                object? trigger = null;
                try
                {
                    trigger = ((dynamic)triggers).Item(i);
                    int kind = (int)((dynamic)trigger).Type;
                    if (kind is 8 or 9) // TASK_TRIGGER_BOOT and TASK_TRIGGER_LOGON.
                    {
                        bool on = (bool)((dynamic)trigger).Enabled;
                        if (kind == 8) boot = on || boot == true;
                        else logon = on || logon == true;
                    }
                    else nonStartupTrigger = true;
                }
                catch (Exception error) when (ModernReadFailure(error)) { triggerPartial = true; }
                finally { ReleaseTaskCom(trigger); }
            }
            incomplete |= triggerPartial;
            if (boot is null && logon is null) return null;
            if (triggerPartial && boot != true && logon != true && enabled == true) enabled = null;
            try
            {
                actions = ((dynamic)definition).Actions;
                int count = (int)((dynamic)actions).Count;
                otherActions = count > 1;
                for (int i = 1; i <= Math.Min(count, TaskDetailLimit); i++)
                {
                    token.ThrowIfCancellationRequested();
                    object? action = null;
                    try
                    {
                        action = ((dynamic)actions).Item(i);
                        if ((int)((dynamic)action).Type != 0) continue; // TASK_ACTION_EXEC
                        object value = ((dynamic)action).Path;
                        if (value is string text && text.Length <= MaxCommandChars) program = text;
                        else otherActions = true;
                        break;
                    }
                    catch (Exception error) when (ModernReadFailure(error)) { otherActions = true; }
                    finally { ReleaseTaskCom(action); }
                }
            }
            catch (Exception error) when (ModernReadFailure(error)) { otherActions = true; }
            string? witness = !triggerPartial && !nonStartupTrigger && enabled is not null && !otherActions && program is not null &&
                IsKnownManagedUtility(StartupSourceKind.ManagedTask, path) && (boot == true || logon == true)
                ? TryReadProtectedTaskDefinition(task, service, definition, path, token) : null;
            return new(path, name, enabled, boot, logon, program, otherActions, witness, nonStartupTrigger);
        }
        finally { ReleaseTaskCom(actions); ReleaseTaskCom(triggers); ReleaseTaskCom(definition); }
    }

    private static string? TryReadProtectedTaskDefinition(object task, object service, object definition, string path,
        CancellationToken token)
    {
        object? settings = null, principal = null, actions = null, action = null;
        try
        {
            settings = ((dynamic)definition).Settings;
            principal = ((dynamic)definition).Principal;
            // No hidden task, elevated principal, supplied passwords, SYSTEM or
            // another account. This feature never edits actions or principals.
            if ((bool)((dynamic)settings).Hidden || (int)((dynamic)principal).RunLevel != 0 ||
                (int)((dynamic)principal).LogonType != 3 /* InteractiveToken */ ||
                !IsCurrentTaskAccount((string?)((dynamic)principal).UserId))
                return null;
            actions = ((dynamic)definition).Actions;
            if ((int)((dynamic)actions).Count != 1) return null;
            action = ((dynamic)actions).Item(1);
            if ((int)((dynamic)action).Type != 0 ||
                !string.IsNullOrEmpty((string?)((dynamic)action).Arguments) ||
                (string?)((dynamic)action).Path is not { } image || !IsExplicitExePath(image))
                return null;
            string? working = (string?)((dynamic)action).WorkingDirectory;
            if (!string.IsNullOrEmpty(working) && !working.Equals(Path.GetDirectoryName(image), StringComparison.OrdinalIgnoreCase))
                return null;

            const int registrationMutation = 0x000D0156;
            var descriptor = (string)((dynamic)task).GetSecurityDescriptor(5 /* OWNER | DACL */);
            if (!ProtectedRegistrationAcl(descriptor, registrationMutation)) return null;
            var descriptors = new List<string> { descriptor };
            string folderPath = path;
            do
            {
                token.ThrowIfCancellationRequested();
                int split = folderPath.LastIndexOf('\\');
                folderPath = split <= 0 ? @"\" : folderPath[..split];
                object folder = ((dynamic)service).GetFolder(folderPath);
                try
                {
                    descriptor = (string)((dynamic)folder).GetSecurityDescriptor(5);
                    if (!ProtectedRegistrationAcl(descriptor, registrationMutation)) return null;
                    descriptors.Add(descriptor);
                }
                finally { ReleaseTaskCom(folder); }
            } while (folderPath.Length > 1);

            string xml = (string)((dynamic)task).Xml;
            if (xml.Length is < 1 or > 65536) return null;
            using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
                { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 65536 });
            var document = XDocument.Load(reader);
            XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
            if (document.Root?.Name != ns + "Task" || document.Root.Element(ns + "Settings") is not { } rootSettings)
                return null;
            // No other XML field changes when /Change toggles Enabled; read-back
            // must match the remainder of the exact registration.
            var enabled = rootSettings.Elements(ns + "Enabled").Take(2).ToArray();
            if (enabled.Length > 1) return null;
            enabled.SingleOrDefault()?.Remove();
            return Digest(System.Text.Json.JsonSerializer.Serialize(new { definition = document.ToString(), descriptors }));
        }
        catch (Exception error) when (ModernReadFailure(error) || error is XmlException)
        { token.ThrowIfCancellationRequested(); return null; }
        finally { ReleaseTaskCom(action); ReleaseTaskCom(actions); ReleaseTaskCom(principal); ReleaseTaskCom(settings); }
    }

    private static void ReleaseTaskCom(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
            _ = Marshal.ReleaseComObject(value);
    }
}

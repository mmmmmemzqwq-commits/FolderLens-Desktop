namespace FolderLens;

internal enum RegisteredUninstallResult
{
    Available, Submitted, Cancelled, Changed, Ambiguous, NoUninstallAction, Unavailable, NotSubmitted, Indeterminate,
    NonstandardHost
}

internal sealed record RegisteredUninstallAction(uint Offset, string? CanonicalName, string Caption, bool Enabled);
internal sealed record RegisteredUninstallProbe(RegisteredUninstallResult Result, IReadOnlyList<RegisteredUninstallAction> Actions)
{
    internal string? ItemStamp { get; init; }
    internal string? TargetStamp { get; init; }
    internal string? TargetPath { get; init; }
    internal string[] Arguments { get; init; } = [];
    internal string? Signature { get; init; }
}

// All native-dispatch evidence is tied to the held file and ancestor handles.
internal sealed class RegisteredUninstallTarget(string path, string[] arguments, string? signature,
    string stamp, IDisposable? lease = null) : IDisposable
{
    internal string Path { get; } = path;
    internal string[] Arguments { get; } = arguments;
    internal string? Signature { get; } = signature;
    internal string Stamp { get; } = stamp;
    public void Dispose() => lease?.Dispose();
}

internal interface IRegisteredUninstallMenu : IDisposable
{
    IReadOnlyList<RegisteredUninstallAction> Actions { get; }
}

internal interface IRegisteredUninstallResolver
{
    bool IsStandardHost();
    InstalledAppUninstallRegistration? ReadRegistration(InstalledAppRegistrationId id, CancellationToken token);
    bool IsTrustedRegistration(InstalledAppUninstallRegistration registration, CancellationToken token);
    RegisteredUninstallTarget? PinTarget(InstalledAppUninstallRegistration registration, CancellationToken token);
    IReadOnlyList<InstalledAppRegistrationId>? ReadRegistrations(string name, CancellationToken token);
    IReadOnlyList<WindowsHandoffRow>? ReadShellRows(string name, CancellationToken token);
    bool IsSameShellItem(WindowsHandoffRow oldRow, WindowsHandoffRow newRow);
    IRegisteredUninstallMenu? ReadMenu(WindowsHandoffRow row, CancellationToken token);
}

internal static partial class InstalledAppsRegisteredUninstall
{
    internal static RegisteredUninstallProbe ProbeBound(InstalledAppUninstallRegistration registration, CancellationToken token) =>
        OnSta(registration, false, token, 0);

    internal static RegisteredUninstallResult SubmitBound(InstalledAppUninstallRegistration registration,
        RegisteredUninstallProbe expected, CancellationToken token, nint owner, Func<CancellationToken, bool> confirmTarget) =>
        OnSta(registration, true, token, owner, expected, confirmTarget).Result;

    internal static RegisteredUninstallProbe RunCore(InstalledAppUninstallRegistration registration,
        IRegisteredUninstallResolver resolver, bool confirmed,
        Func<IRegisteredUninstallMenu, RegisteredUninstallAction, CancellationToken, RegisteredUninstallResult> submit,
        CancellationToken token, Func<WindowsHandoffRow, string?>? readStableIdentity = null,
        RegisteredUninstallProbe? expected = null, Func<CancellationToken, bool>? confirmTarget = null)
    {
        IReadOnlyList<RegisteredUninstallAction> lastActions = [];
        string? itemStamp = null;
        RegisteredUninstallTarget? target = null;
        bool enteringSink = false;
        RegisteredUninstallProbe Done(RegisteredUninstallResult result) => new(result, lastActions)
        {
            ItemStamp = itemStamp, TargetStamp = target?.Stamp, TargetPath = target?.Path,
            Arguments = target?.Arguments ?? [], Signature = target?.Signature
        };
        try
        {
            token.ThrowIfCancellationRequested();
            if (!resolver.IsStandardHost()) return Done(RegisteredUninstallResult.NonstandardHost);
            if (confirmed && (expected is null || confirmTarget is null || readStableIdentity is null))
                return Done(RegisteredUninstallResult.NotSubmitted);
            var initialRegistry = ValidateRegistry(out _);
            if (initialRegistry != RegisteredUninstallResult.Available) return Done(initialRegistry);
            using var pinned = resolver.PinTarget(registration, token);
            if (pinned is null || string.IsNullOrEmpty(pinned.Stamp)) return Done(RegisteredUninstallResult.Unavailable);
            target = pinned;
            if (expected is not null && (expected.Result != RegisteredUninstallResult.Available ||
                expected.TargetStamp != target.Stamp || expected.TargetPath != target.Path ||
                expected.Signature != target.Signature || !expected.Arguments.SequenceEqual(target.Arguments, StringComparer.Ordinal)))
                return Done(RegisteredUninstallResult.Changed);
            var firstResult = Resolve(out var firstRow, out var firstMenu, out var firstAction);
            using (firstMenu)
            {
                if (firstResult != RegisteredUninstallResult.Available) return Done(firstResult);
                if (confirmed && confirmTarget is not null && !confirmTarget(token))
                    return Done(RegisteredUninstallResult.Changed);

                // The file check can take time. Resolve again afterwards so a new
                // competing Shell row cannot be ignored during the final selection.
                var freshResult = Resolve(out var freshRow, out var freshMenu, out var freshAction);
                using (freshMenu)
                {
                    if (freshResult != RegisteredUninstallResult.Available) return Done(freshResult);
                    if (firstAction != freshAction || !resolver.IsSameShellItem(firstRow!, freshRow!))
                        return Done(RegisteredUninstallResult.Changed);
                    if (readStableIdentity is not null)
                    {
                        string? initialStamp = readStableIdentity(firstRow!);
                        itemStamp = readStableIdentity(freshRow!);
                        if (string.IsNullOrEmpty(initialStamp) || string.IsNullOrEmpty(itemStamp))
                            return Done(RegisteredUninstallResult.Unavailable);
                        if (initialStamp != itemStamp) return Done(RegisteredUninstallResult.Changed);
                    }
                    if (expected is not null &&
                        (expected.ItemStamp != itemStamp || FindRemoveAction(expected.Actions) != freshAction))
                        return Done(RegisteredUninstallResult.Changed);
                    // Recheck the exact registration and uniqueness after the (potentially
                    // slower) image/authenticity check, not just during Shell discovery.
                    var finalRegistry = ValidateRegistry(out var competitors);
                    if (finalRegistry != RegisteredUninstallResult.Available) return Done(finalRegistry);
                    var binding = InstalledAppsWindowsHandoff.CheckBoundMetadata(registration, competitors, freshRow!,
                        competitors.Count != 0);
                    if (binding != RegisteredUninstallResult.Available) return Done(binding);
                    if (!resolver.IsStandardHost()) return Done(RegisteredUninstallResult.NonstandardHost);
                    token.ThrowIfCancellationRequested();
                    if (!confirmed) return Done(RegisteredUninstallResult.Available);
                    enteringSink = true;
                    // The sink is reached once. A failure after entering it must never trigger an automatic retry.
                    return Done(submit(freshMenu!, freshAction!, token));
                }
            }
        }
        catch (OperationCanceledException) when (!enteringSink && token.IsCancellationRequested)
        {
            return Done(RegisteredUninstallResult.Cancelled);
        }
        catch (Exception)
        {
            return Done(enteringSink ? RegisteredUninstallResult.Indeterminate : RegisteredUninstallResult.Unavailable);
        }

        RegisteredUninstallResult ValidateRegistry(out IReadOnlyList<InstalledAppUninstallRegistration> competitors)
        {
            competitors = [];
            token.ThrowIfCancellationRequested();
            if (resolver.ReadRegistration(registration.Id, token) != registration)
                return RegisteredUninstallResult.Changed;

            var names = resolver.ReadRegistrations(registration.Name, token);
            token.ThrowIfCancellationRequested();
            var binding = InstalledAppsWindowsHandoff.ReadNameCompetitors(registration, names,
                id => resolver.ReadRegistration(id, token), out competitors);
            if (binding != RegisteredUninstallResult.Available) return binding;
            return resolver.IsTrustedRegistration(registration, token)
                ? RegisteredUninstallResult.Available : RegisteredUninstallResult.Unavailable;
        }

        RegisteredUninstallResult Resolve(out WindowsHandoffRow? row, out IRegisteredUninstallMenu? menu,
            out RegisteredUninstallAction? action)
        {
            row = null;
            menu = null;
            action = null;
            var registry = ValidateRegistry(out var competitors);
            if (registry != RegisteredUninstallResult.Available) return registry;

            var rows = resolver.ReadShellRows(registration.Name, token);
            token.ThrowIfCancellationRequested();
            if (rows is null) return RegisteredUninstallResult.Unavailable;
            var binding = InstalledAppsWindowsHandoff.FindBoundRow(registration, competitors, rows, out row);
            if (binding != RegisteredUninstallResult.Available) return binding;
            var acquired = resolver.ReadMenu(row!, token);
            if (acquired is null) return RegisteredUninstallResult.Unavailable;

            // Acquire owns the native menu until a successful transfer to the caller's using block.
            try
            {
                token.ThrowIfCancellationRequested();
                lastActions = acquired.Actions.ToArray();
                action = FindRemoveAction(lastActions, out var result);
                if (action is null) return result;
                menu = acquired;
                return RegisteredUninstallResult.Available;
            }
            finally
            {
                if (menu is null) acquired.Dispose();
            }
        }
    }

    internal static RegisteredUninstallAction? FindRemoveAction(IReadOnlyList<RegisteredUninstallAction> actions) =>
        FindRemoveAction(actions, out _);

    private static RegisteredUninstallAction? FindRemoveAction(IReadOnlyList<RegisteredUninstallAction> actions,
        out RegisteredUninstallResult result)
    {
        var candidates = actions.Where(candidate =>
            string.Equals(candidate.CanonicalName, "remove", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (candidates.Length > 1 || actions.Select(candidate => candidate.Offset).Distinct().Count() != actions.Count)
        {
            result = RegisteredUninstallResult.Ambiguous;
            return null;
        }
        if (candidates.Length != 1 || !candidates[0].Enabled || string.IsNullOrWhiteSpace(candidates[0].Caption))
        {
            result = RegisteredUninstallResult.NoUninstallAction;
            return null;
        }
        result = RegisteredUninstallResult.Available;
        return candidates[0];
    }
}

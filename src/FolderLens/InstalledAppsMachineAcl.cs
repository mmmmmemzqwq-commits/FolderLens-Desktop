using System.Security.AccessControl;
using System.Security.Principal;

namespace FolderLens;

internal static class InstalledAppsMachineAcl
{
    internal static bool IsProtectedVendorRegistration(ObjectSecurity security, bool leaf, bool mayIgnoreLegacyTerminalGrant,
        bool isUninstallRoot = false)
    {
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        if (!TrustedPrincipal(descriptor.Owner) || descriptor.DiscretionaryAcl is not { } acl)
            return false;

        // Setting an ancestor's own values cannot change the no-link path to an existing key.
        const int genericAll = 0x10000000, genericWrite = 0x40000000;
        int mutation = (int)(RegistryRights.Delete | RegistryRights.ChangePermissions |
            RegistryRights.TakeOwnership) | genericAll;
        if (leaf) mutation |= (int)RegistryRights.SetValue | genericWrite;
        foreach (GenericAce entry in acl)
        {
            if (entry is not QualifiedAce rule) return false;
            if (rule.AceQualifier != AceQualifier.AccessAllowed || (rule.AceFlags & AceFlags.InheritOnly) != 0 ||
                (rule.AccessMask & mutation) == 0 || TrustedPrincipal(rule.SecurityIdentifier) ||
                rule.SecurityIdentifier.IsWellKnown(WellKnownSidType.CreatorOwnerSid))
                continue;

            // Only the known Windows legacy grant, which is explicit on the fixed
            // Uninstall container and inherited on its children. Do not excuse grants
            // to the current token or write grants on arbitrary registry ancestors.
            if (mayIgnoreLegacyTerminalGrant &&
                ((leaf && rule.AceFlags == AceFlags.Inherited) ||
                 (isUninstallRoot && rule.AceFlags == AceFlags.None)) &&
                rule.SecurityIdentifier.IsWellKnown(WellKnownSidType.TerminalServerSid) && rule.AccessMask == 0x3001F)
                continue;
            return false;
        }
        return true;
    }

    internal static bool IsProtected(ObjectSecurity security, int mutation)
    {
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        if (!TrustedPrincipal(descriptor.Owner) || descriptor.DiscretionaryAcl is not { } acl)
            return false;
        mutation |= 0x50000000; // GENERIC_WRITE and GENERIC_ALL
        foreach (GenericAce entry in acl)
        {
            if (entry is not QualifiedAce rule) return false;
            if (rule.AceQualifier == AceQualifier.AccessAllowed && (rule.AceFlags & AceFlags.InheritOnly) == 0 &&
                (rule.AccessMask & mutation) != 0 &&
                !TrustedPrincipal(rule.SecurityIdentifier))
            {
                // CREATOR OWNER is an inheritance placeholder, not an identity in a logon token.
                // Each concrete directory, file and registration key is checked independently.
                if (rule.SecurityIdentifier.IsWellKnown(WellKnownSidType.CreatorOwnerSid))
                    continue;
                return false;
            }
        }
        return true;
    }

    private static bool TrustedPrincipal(SecurityIdentifier? sid) =>
        sid is not null && (sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
            sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
            sid.Value == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"); // TrustedInstaller
}

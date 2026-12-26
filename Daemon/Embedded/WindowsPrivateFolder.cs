using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;

/// <summary>
/// A folder on Windows that only Jellyfin's account, SYSTEM and Administrators may open: owned by the current
/// account, with a protected ACL (nothing inherited from the parent) that its files and folders inherit.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsPrivateFolder
{
    private const InheritanceFlags Inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

    public static void Ensure(string path)
    {
        var allowed = AllowedSids();
        var info = new DirectoryInfo(path);
        if (!info.Exists)
        {
            var parent = info.Parent;
            if (parent != null && !parent.Exists)
            {
                parent.Create();
            }

            var security = new DirectorySecurity();
            security.SetOwner(allowed[0]);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var sid in allowed)
            {
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, Inherit, PropagationFlags.None, AccessControlType.Allow));
            }

            info.Create(security);
            return;
        }

        var problem = Check(info.GetAccessControl(), allowed);
        if (problem != null)
        {
            throw new UnauthorizedAccessException(
                $"The engine folder '{path}' {problem}. It holds the WireGuard key, the API token and tracker passkeys: restrict it to Jellyfin's account, SYSTEM and Administrators (no inherited permissions), or remove it so the plugin creates it anew.");
        }
    }

    /// <summary>Why an existing folder is not private, or null when it is.</summary>
    internal static string? Check(DirectorySecurity security, SecurityIdentifier[] allowed)
    {
        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || Array.IndexOf(allowed, owner) < 0)
        {
            return "belongs to another account";
        }

        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow &&
                (rule.IdentityReference is not SecurityIdentifier sid || Array.IndexOf(allowed, sid) < 0))
            {
                return "can be opened by other accounts (" + rule.IdentityReference.Value + ")";
            }
        }

        return null;
    }

    /// <summary>The current account first, then SYSTEM and Administrators.</summary>
    internal static SecurityIdentifier[] AllowedSids()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new[]
        {
            identity.User ?? throw new UnauthorizedAccessException("The current Windows account has no SID."),
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
        };
    }
}

using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace ReelBolt.Engine.Local;

/// <summary>
/// Creates folders that only the current Windows user, SYSTEM and Administrators can use. The folder is created with a protected DACL
/// granting those three, owned by the user or, for an elevated administrator, by the Administrators group Windows assigns. An existing
/// folder is accepted only when that owner holds it and no other principal may write, delete or take it over; it is never re-ACLed.
/// </summary>
public static class PrivateDirectory
{
    private const string SystemSid = "S-1-5-18";
    private const string AdministratorsSid = "S-1-5-32-544";
    private const string CreatorOwnerSid = "S-1-3-0";
    private const string OwnerRightsSid = "S-1-3-4";

    [SupportedOSPlatform("windows")]
    public static void CreateOwnerOnly(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new IOException("the current user has no security identifier");
        var tokenOwner = identity.Owner ?? user;
        var full = Path.GetFullPath(path);
        if (Path.GetDirectoryName(full) is { } parent)
        {
            Directory.CreateDirectory(parent);
        }

        var info = new DirectoryInfo(full);
        if (!info.Exists)
        {
            info.Create(PrivateSecurity(user));
        }

        RequirePrivateAndOwned(info, user, tokenOwner);
    }

    /// <summary>The single-entry form the scratch root claim creates: owned by the user, protected, one full-control entry for the user alone.</summary>
    [SupportedOSPlatform("windows")]
    public static DirectorySecurity OwnerOnlySecurity(SecurityIdentifier user)
    {
        var security = new DirectorySecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            user,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        return security;
    }

    [SupportedOSPlatform("windows")]
    public static DirectorySecurity PrivateSecurity(SecurityIdentifier user)
    {
        var security = new DirectorySecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var principal in new[] { user, new SecurityIdentifier(SystemSid), new SecurityIdentifier(AdministratorsSid) })
        {
            security.AddAccessRule(new FileSystemAccessRule(
                principal,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }

        return security;
    }

    /// <summary>
    /// True when the DACL is protected, the owner is the user or the token's default owner, and every Allow entry is for the user, the token owner,
    /// SYSTEM or Administrators, whatever its rights. CREATOR OWNER counts only as an inherit-only entry and OWNER RIGHTS only when it grants no more than read-control.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static bool IsPrivate(FileSystemSecurity security, SecurityIdentifier user, SecurityIdentifier tokenOwner)
    {
        if (!security.AreAccessRulesProtected
            || security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner
            || (owner != user && owner != tokenOwner))
        {
            return false;
        }

        var trusted = new HashSet<SecurityIdentifier> { user, tokenOwner, new(SystemSid), new(AdministratorsSid) };
        var creatorOwner = new SecurityIdentifier(CreatorOwnerSid);
        var ownerRights = new SecurityIdentifier(OwnerRightsSid);
        return security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .All(rule => rule.AccessControlType != AccessControlType.Allow
                || (rule.IdentityReference is SecurityIdentifier sid
                    && (trusted.Contains(sid)
                        || (sid == creatorOwner && rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly))
                        || (sid == ownerRights && (rule.FileSystemRights & ~FileSystemRights.ReadPermissions) == 0))));
    }

    [SupportedOSPlatform("windows")]
    private static void RequirePrivateAndOwned(DirectoryInfo info, SecurityIdentifier user, SecurityIdentifier tokenOwner)
    {
        info.Refresh();
        if (IsLink(info))
        {
            throw new IOException("the private folder is a link");
        }

        if (!IsPrivate(info.GetAccessControl(), user, tokenOwner))
        {
            throw new IOException("the private folder is not owned by the current user and restricted to them");
        }

        info.Refresh();
        if (IsLink(info))
        {
            throw new IOException("the private folder is a link");
        }
    }

    private static bool IsLink(DirectoryInfo info) =>
        !info.Exists || info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint);
}

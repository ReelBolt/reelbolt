using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace ReelBolt.Engine.Local;

/// <summary>Creates folders only the current Windows user can use: the user owns it, the DACL is protected from inheritance and grants that user alone.</summary>
public static class PrivateDirectory
{
    [SupportedOSPlatform("windows")]
    public static void CreateOwnerOnly(string path)
    {
        var user = WindowsIdentity.GetCurrent().User ?? throw new IOException("the current user has no security identifier");
        var full = Path.GetFullPath(path);
        if (Path.GetDirectoryName(full) is { } parent)
        {
            Directory.CreateDirectory(parent);
        }

        var info = new DirectoryInfo(full);
        if (info.Exists && (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint)))
        {
            throw new IOException("the private folder is a link");
        }

        var security = OwnerOnlySecurity(user);
        if (info.Exists)
        {
            info.SetAccessControl(security);
        }
        else
        {
            info.Create(security);
        }

        if (!IsOwnerOnly(info.GetAccessControl(), user))
        {
            throw new IOException("the private folder is not restricted to the current user");
        }
    }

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

    /// <summary>True when the user owns the folder, the DACL is protected, and every entry in it allows that user and nobody else.</summary>
    [SupportedOSPlatform("windows")]
    public static bool IsOwnerOnly(FileSystemSecurity security, SecurityIdentifier user)
    {
        if (!security.AreAccessRulesProtected || security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier != user)
        {
            return false;
        }

        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        return rules.Count > 0
            && rules.Cast<FileSystemAccessRule>().All(rule => rule.AccessControlType == AccessControlType.Allow && rule.IdentityReference as SecurityIdentifier == user);
    }
}

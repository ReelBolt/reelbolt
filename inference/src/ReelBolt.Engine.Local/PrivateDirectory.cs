using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace ReelBolt.Engine.Local;

/// <summary>
/// Creates folders that only the current Windows user, SYSTEM and Administrators can use. The folder is created with a protected DACL
/// granting those three, owned by the user or, for an elevated administrator, by the Administrators group Windows assigns. An existing
/// folder is accepted only when that owner holds it, its access list is protected and no other principal has any access; it is never re-ACLed. Missing parent folders are created the same way, so none inherits its access list. Creation is atomic, so a folder or junction that appears first is refused, not adopted.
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
        if (Path.GetDirectoryName(full) is { } parent && !Directory.Exists(parent))
        {
            CreateOwnerOnly(parent);
        }

        var info = new DirectoryInfo(full);
        CreateAtomically(full, PrivateSecurity(user).GetSecurityDescriptorBinaryForm());
        RequirePrivateAndOwned(info, user, tokenOwner);
    }

    [SupportedOSPlatform("windows")]
    private static unsafe void CreateAtomically(string path, byte[] descriptor)
    {
        fixed (byte* pinned = descriptor)
        {
            var attributes = new SecurityAttributes { Length = sizeof(SecurityAttributes), Descriptor = (nint)pinned, InheritHandle = 0 };
            if (CreateDirectoryW(path, ref attributes))
            {
                return;
            }
        }

        var error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
        if (error != ErrorAlreadyExists)
        {
            throw new IOException($"could not create the private folder (error {error})");
        }
    }

    private const int ErrorAlreadyExists = 183;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public nint Descriptor;
        public int InheritHandle;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, ref SecurityAttributes attributes);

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
                        || (sid == ownerRights && (rule.FileSystemRights & ~(FileSystemRights.ReadPermissions | FileSystemRights.Synchronize)) == 0))));
    }

    [SupportedOSPlatform("windows")]
    public static string Describe(FileSystemSecurity security, SecurityIdentifier user, SecurityIdentifier tokenOwner)
    {
        var owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        var entries = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Select(rule => $"{rule.IdentityReference.Value} {(rule.AccessControlType == AccessControlType.Allow ? "allow" : "deny")} 0x{(uint)rule.FileSystemRights:X} inherited={rule.IsInherited} inheritOnly={rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)}");
        return $"owner={owner?.Value ?? "none"} tokenOwner={tokenOwner.Value} user={user.Value} protected={security.AreAccessRulesProtected} entries=[{string.Join("; ", entries)}]";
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
            throw new IOException("the private folder is not owned by the current user and restricted to them: " + Describe(info.GetAccessControl(), user, tokenOwner));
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

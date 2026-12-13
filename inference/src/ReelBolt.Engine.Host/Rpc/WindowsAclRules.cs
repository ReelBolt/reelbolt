namespace ReelBolt.Engine.Host.Rpc;

internal sealed record AclEntry(string Sid, bool Allow, uint Mask, bool InheritOnly, bool Inherited);

internal sealed record AclSnapshot(string? OwnerSid, IReadOnlyList<AclEntry>? Entries, bool Protected);

internal sealed record WindowsPrincipals(string UserSid, string TokenOwnerSid);

internal static class WindowsAclRules
{
    public const uint AddFile = 0x2;
    public const uint AddSubdirectory = 0x4;
    public const uint WriteExtendedAttributes = 0x10;
    public const uint DeleteChild = 0x40;
    public const uint WriteAttributes = 0x100;
    public const uint Delete = 0x10000;
    public const uint ReadControl = 0x20000;
    public const uint Synchronize = 0x100000;
    public const uint WriteDac = 0x40000;
    public const uint WriteOwner = 0x80000;
    public const uint GenericAll = 0x10000000;
    public const uint GenericWrite = 0x40000000;
    public const uint FileAllAccess = 0x1F01FF;

    private const string SystemSid = "S-1-5-18";
    private const string AdministratorsSid = "S-1-5-32-544";
    private const string CreatorOwnerSid = "S-1-3-0";
    private const string OwnerRightsSid = "S-1-3-4";

    private const uint CommonWriteRights = AddFile | AddSubdirectory | WriteExtendedAttributes | WriteAttributes | Delete | WriteDac | WriteOwner | GenericAll | GenericWrite;
    private const uint CreateOnlyRights = AddFile | AddSubdirectory;

    private static readonly HashSet<string> SystemPrincipals = new(StringComparer.OrdinalIgnoreCase)
    {
        "S-1-5-18",
        "S-1-5-32-544",
        "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464",
        "S-1-3-0",
        "S-1-3-4",
    };

    public static uint WriteRights(bool directory) => directory ? CommonWriteRights | DeleteChild : CommonWriteRights;

    public static bool IsTrusted(string sid, WindowsPrincipals principals) =>
        SystemPrincipals.Contains(sid)
        || string.Equals(sid, principals.UserSid, StringComparison.OrdinalIgnoreCase)
        || string.Equals(sid, principals.TokenOwnerSid, StringComparison.OrdinalIgnoreCase);

    public static bool IsUser(string? sid, WindowsPrincipals principals) =>
        sid is not null
        && (string.Equals(sid, principals.UserSid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(sid, principals.TokenOwnerSid, StringComparison.OrdinalIgnoreCase));

    public static string? AncestorRefusal(AclSnapshot snapshot, WindowsPrincipals principals)
    {
        if (snapshot.OwnerSid is null || !IsTrusted(snapshot.OwnerSid, principals))
        {
            return "is owned by neither the user running the engine, Administrators nor SYSTEM";
        }

        return WriteRefusal(snapshot, principals, directory: true, allowCreateOnly: true);
    }

    public static string? TrustedObjectRefusal(AclSnapshot snapshot, WindowsPrincipals principals, bool directory)
    {
        if (snapshot.OwnerSid is null || !IsTrusted(snapshot.OwnerSid, principals))
        {
            return "must be owned by Administrators, SYSTEM or the user running the engine";
        }

        return WriteRefusal(snapshot, principals, directory, allowCreateOnly: false, considerInheritOnly: directory) is { } reason
            ? $"must not be writable by other users ({reason})"
            : null;
    }

    public static string? PrivateRefusal(AclSnapshot snapshot, WindowsPrincipals principals)
    {
        if (!snapshot.Protected)
        {
            return "does not have a protected access list, so it inherits permissions from its parent";
        }

        if (snapshot.Entries is null)
        {
            return "has no access list, so anyone can use it";
        }

        foreach (var entry in snapshot.Entries)
        {
            if (!entry.Allow || IsPrivatePrincipal(entry, principals))
            {
                continue;
            }

            return $"{entry.Sid} is allowed access (0x{entry.Mask:X})";
        }

        return null;
    }

    public static string Describe(AclSnapshot snapshot, WindowsPrincipals principals)
    {
        var entries = snapshot.Entries is null
            ? "none"
            : string.Join("; ", snapshot.Entries.Select(e => $"{e.Sid} {(e.Allow ? "allow" : "deny")} 0x{e.Mask:X} inherited={e.Inherited} inheritOnly={e.InheritOnly}"));
        return $"owner={snapshot.OwnerSid ?? "none"} tokenOwner={principals.TokenOwnerSid} user={principals.UserSid} protected={snapshot.Protected} entries=[{entries}]";
    }

    private static bool IsPrivatePrincipal(AclEntry entry, WindowsPrincipals principals) =>
        IsUser(entry.Sid, principals)
        || string.Equals(entry.Sid, SystemSid, StringComparison.OrdinalIgnoreCase)
        || string.Equals(entry.Sid, AdministratorsSid, StringComparison.OrdinalIgnoreCase)
        || (string.Equals(entry.Sid, CreatorOwnerSid, StringComparison.OrdinalIgnoreCase) && entry.InheritOnly)
        || (string.Equals(entry.Sid, OwnerRightsSid, StringComparison.OrdinalIgnoreCase) && (entry.Mask & ~(ReadControl | Synchronize)) == 0);

    public static string? RootRefusal(AclSnapshot snapshot, WindowsPrincipals principals, bool created)
    {
        if (!IsUser(snapshot.OwnerSid, principals))
        {
            return $"must be owned by the user running the engine ({Describe(snapshot, principals)})";
        }

        if (created)
        {
            return IsOwnerOnly(snapshot, principals) ? null : $"was created with unexpected permissions ({Describe(snapshot, principals)})";
        }

        return PrivateRefusal(snapshot, principals) is { } why
            ? $"must be private to the user running the engine ({why}; {Describe(snapshot, principals)})"
            : null;
    }

    public static bool IsOwnerOnly(AclSnapshot snapshot, WindowsPrincipals principals) =>
        snapshot is { Protected: true, Entries: { Count: 1 } entries }
        && IsUser(snapshot.OwnerSid, principals)
        && entries[0] is { Allow: true, InheritOnly: false, Inherited: false } entry
        && string.Equals(entry.Sid, principals.UserSid, StringComparison.OrdinalIgnoreCase)
        && (entry.Mask & FileAllAccess) == FileAllAccess;

    public static string? WriteRefusal(AclSnapshot snapshot, WindowsPrincipals principals, bool directory, bool allowCreateOnly, bool considerInheritOnly = false)
    {
        if (snapshot.Entries is null)
        {
            return "has no access list, so anyone can write to it";
        }

        var writeRights = WriteRights(directory);
        foreach (var entry in snapshot.Entries)
        {
            if (!entry.Allow || (entry.InheritOnly && !considerInheritOnly) || IsTrusted(entry.Sid, principals))
            {
                continue;
            }

            var granted = entry.Mask & writeRights;
            if (granted == 0)
            {
                continue;
            }

            if (allowCreateOnly && directory && !entry.InheritOnly && (granted & ~CreateOnlyRights) == 0)
            {
                continue;
            }

            return $"{entry.Sid} is allowed write access (0x{granted:X})";
        }

        return null;
    }
}

using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace ReelBolt.Engine.Host.Rpc;

[SupportedOSPlatform("windows")]
internal static class WindowsAclSnapshots
{
    private const byte InheritOnlyFlag = 0x08;
    private const byte InheritedFlag = 0x10;

    public static AclSnapshot From(RawSecurityDescriptor descriptor)
    {
        var protectedDacl = (descriptor.ControlFlags & ControlFlags.DiscretionaryAclProtected) != 0;
        if (descriptor.DiscretionaryAcl is null)
        {
            return new AclSnapshot(descriptor.Owner?.Value, null, protectedDacl);
        }

        var entries = new List<AclEntry>();
        foreach (var ace in descriptor.DiscretionaryAcl)
        {
            if (ace is QualifiedAce qualified)
            {
                var flags = (byte)qualified.AceFlags;
                entries.Add(new AclEntry(
                    qualified.SecurityIdentifier.Value,
                    qualified.AceQualifier == AceQualifier.AccessAllowed,
                    (uint)qualified.AccessMask,
                    (flags & InheritOnlyFlag) != 0,
                    (flags & InheritedFlag) != 0));
            }
            else
            {
                entries.Add(new AclEntry(new SecurityIdentifier(WellKnownSidType.WorldSid, null).Value, true, uint.MaxValue, false, false));
            }
        }

        return new AclSnapshot(descriptor.Owner?.Value, entries, protectedDacl);
    }

    public static AclSnapshot From(byte[] binaryForm) => From(new RawSecurityDescriptor(binaryForm, 0));
}

using AwesomeAssertions;
using ReelBolt.Engine.Host.Rpc;
using Xunit;

namespace ReelBolt.Engine.Host.Tests.Rpc;

public sealed class WindowsAclRulesTests
{
    private const string User = "S-1-5-21-1000-2000-3000-1001";
    private const string TokenOwner = "S-1-5-32-544";
    private const string Stranger = "S-1-5-21-1000-2000-3000-1002";
    private const string Everyone = "S-1-1-0";
    private const string AuthenticatedUsers = "S-1-5-11";
    private const string Users = "S-1-5-32-545";
    private const string System = "S-1-5-18";
    private const string Administrators = "S-1-5-32-544";
    private const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private const uint Full = 0x1F01FF;
    private const uint ReadExecute = 0x1200A9;
    private const uint Modify = 0x1301BF;
    private const uint AddSubdirectory = 0x4;
    private const uint AddFile = 0x2;
    private const uint DeleteChild = 0x40;
    private const uint WriteDac = 0x40000;
    private const uint WriteOwner = 0x80000;
    private const uint GenericAll = 0x10000000;

    private static readonly WindowsPrincipals Me = new(User, User);
    private static readonly WindowsPrincipals ElevatedMe = new(User, TokenOwner);

    private static AclEntry Allow(string sid, uint mask, bool inheritOnly = false, bool inherited = false) => new(sid, true, mask, inheritOnly, inherited);

    private static AclSnapshot Folder(string owner, params AclEntry[] entries) => new(owner, entries, Protected: false);

    [Fact]
    public void A_typical_drive_root_is_trusted_even_though_authenticated_users_may_add_folders()
    {
        var driveRoot = Folder(
            TrustedInstaller,
            Allow(Administrators, Full),
            Allow(System, Full),
            Allow(Users, ReadExecute),
            Allow(AuthenticatedUsers, Modify, inheritOnly: true),
            Allow(AuthenticatedUsers, AddSubdirectory));

        WindowsAclRules.AncestorRefusal(driveRoot, Me).Should().BeNull();
    }

    [Fact]
    public void A_typical_profile_folder_is_trusted()
    {
        var profile = Folder(User, Allow(User, Full), Allow(System, Full), Allow(Administrators, Full));

        WindowsAclRules.AncestorRefusal(profile, Me).Should().BeNull();
    }

    [Theory]
    [InlineData(Everyone)]
    [InlineData(AuthenticatedUsers)]
    [InlineData(Users)]
    [InlineData(Stranger)]
    public void A_folder_others_can_modify_is_refused(string principal)
    {
        var open = Folder(User, Allow(User, Full), Allow(principal, Modify));

        WindowsAclRules.AncestorRefusal(open, Me).Should().Contain(principal);
    }

    [Fact]
    public void Create_only_access_for_others_is_the_sticky_equivalent_and_is_allowed_on_an_ancestor()
    {
        var sticky = Folder(User, Allow(User, Full), Allow(Everyone, AddFile | AddSubdirectory));

        WindowsAclRules.AncestorRefusal(sticky, Me).Should().BeNull();
    }

    [Theory]
    [InlineData(DeleteChild)]
    [InlineData(WriteDac)]
    [InlineData(WriteOwner)]
    [InlineData(GenericAll)]
    [InlineData(0x10000u)]
    [InlineData(0x100u)]
    [InlineData(0x10u)]
    [InlineData(0x40000000u)]
    public void Any_right_beyond_creating_entries_is_refused_even_next_to_create_access(uint extra)
    {
        var open = Folder(User, Allow(User, Full), Allow(Everyone, AddFile | AddSubdirectory | extra));

        WindowsAclRules.AncestorRefusal(open, Me).Should().NotBeNull();
    }

    [Fact]
    public void An_entry_that_only_applies_to_children_is_not_a_grant_on_the_folder_itself()
    {
        var inheritOnly = Folder(User, Allow(User, Full), Allow(Everyone, Full, inheritOnly: true));

        WindowsAclRules.AncestorRefusal(inheritOnly, Me).Should().BeNull();
    }

    [Fact]
    public void A_deny_entry_never_makes_an_allow_entry_acceptable()
    {
        var denied = Folder(User, Allow(User, Full), new AclEntry(Everyone, false, Full, false, false), Allow(Everyone, Modify));

        WindowsAclRules.AncestorRefusal(denied, Me).Should().Contain(Everyone);
    }

    [Fact]
    public void A_folder_without_an_access_list_is_refused()
    {
        var empty = new AclSnapshot(User, null, Protected: false);

        WindowsAclRules.AncestorRefusal(empty, Me).Should().Contain("no access list");
        WindowsAclRules.RootRefusal(empty, Me, created: false).Should().NotBeNull();
        WindowsAclRules.TrustedObjectRefusal(empty, Me, directory: true).Should().NotBeNull();
    }

    [Fact]
    public void A_folder_with_an_empty_access_list_is_trusted_because_nobody_can_write()
    {
        WindowsAclRules.AncestorRefusal(Folder(User), Me).Should().BeNull();
    }

    [Theory]
    [InlineData(Stranger)]
    [InlineData(Everyone)]
    [InlineData(Users)]
    [InlineData(null)]
    public void A_folder_owned_by_anyone_else_is_refused(string? owner)
    {
        var folder = new AclSnapshot(owner, [Allow(User, Full)], Protected: false);

        WindowsAclRules.AncestorRefusal(folder, Me).Should().Contain("owned by neither");
    }

    [Theory]
    [InlineData(User)]
    [InlineData(Administrators)]
    [InlineData(System)]
    [InlineData(TrustedInstaller)]
    public void A_folder_owned_by_the_user_administrators_system_or_trusted_installer_is_accepted(string owner)
    {
        WindowsAclRules.AncestorRefusal(Folder(owner, Allow(User, Full)), Me).Should().BeNull();
    }

    [Fact]
    public void The_owner_of_an_elevated_token_counts_as_the_user()
    {
        var snapshot = Folder(TokenOwner, Allow(User, Full));

        WindowsAclRules.IsUser(snapshot.OwnerSid, ElevatedMe).Should().BeTrue();
        WindowsAclRules.IsUser(snapshot.OwnerSid, Me).Should().BeFalse();
        WindowsAclRules.IsUser(Stranger, ElevatedMe).Should().BeFalse();
    }

    [Fact]
    public void Another_users_sid_is_not_trusted_as_the_current_user()
    {
        var other = new WindowsPrincipals(Stranger, Stranger);

        WindowsAclRules.AncestorRefusal(Folder(User, Allow(User, Full)), other).Should().NotBeNull();
        WindowsAclRules.RootRefusal(Folder(User, Allow(User, Full)), other, created: false).Should().Contain("owned by the user");
    }

    [Fact]
    public void A_created_root_must_be_protected_owner_only_with_no_inherited_entries()
    {
        var exact = new AclSnapshot(User, [Allow(User, Full)], Protected: true);
        var inheriting = new AclSnapshot(User, [Allow(User, Full)], Protected: false);
        var inheritedEntry = new AclSnapshot(User, [Allow(User, Full, inherited: true)], Protected: true);
        var extraEntry = new AclSnapshot(User, [Allow(User, Full), Allow(System, Full)], Protected: true);
        var otherUser = new AclSnapshot(User, [Allow(Stranger, Full)], Protected: true);
        var weaker = new AclSnapshot(User, [Allow(User, ReadExecute)], Protected: true);

        WindowsAclRules.RootRefusal(exact, Me, created: true).Should().BeNull();
        WindowsAclRules.RootRefusal(inheriting, Me, created: true).Should().Contain("unexpected permissions");
        WindowsAclRules.RootRefusal(inheritedEntry, Me, created: true).Should().Contain("unexpected permissions");
        WindowsAclRules.RootRefusal(extraEntry, Me, created: true).Should().Contain("unexpected permissions");
        WindowsAclRules.RootRefusal(otherUser, Me, created: true).Should().Contain("unexpected permissions");
        WindowsAclRules.RootRefusal(weaker, Me, created: true).Should().Contain("unexpected permissions");
    }

    [Fact]
    public void An_adopted_root_is_refused_when_it_is_readable_or_creatable_by_others_or_inherits_its_access_list()
    {
        var readable = new AclSnapshot(User, [Allow(User, Full), Allow(Users, ReadExecute)], Protected: true);
        var createOnly = new AclSnapshot(User, [Allow(User, Full), Allow(Everyone, AddFile)], Protected: true);
        var writable = new AclSnapshot(User, [Allow(User, Full), Allow(Users, Modify)], Protected: true);
        var unprotected = new AclSnapshot(User, [Allow(User, Full)], Protected: false);
        var notMine = new AclSnapshot(Stranger, [Allow(User, Full)], Protected: true);

        WindowsAclRules.RootRefusal(readable, Me, created: false).Should().Contain("private");
        WindowsAclRules.RootRefusal(createOnly, Me, created: false).Should().Contain("private");
        WindowsAclRules.RootRefusal(writable, Me, created: false).Should().Contain("private");
        WindowsAclRules.RootRefusal(unprotected, Me, created: false).Should().Contain("private");
        WindowsAclRules.RootRefusal(notMine, Me, created: false).Should().Contain("owned by the user");
    }

    [Theory]
    [InlineData(Everyone)]
    [InlineData(Users)]
    [InlineData(AuthenticatedUsers)]
    [InlineData(Stranger)]
    [InlineData(TrustedInstaller)]
    public void A_private_root_refuses_a_read_only_grant_to_anyone_else(string principal)
    {
        var root = new AclSnapshot(User, [Allow(User, Full), Allow(principal, ReadExecute)], Protected: true);
        var inheritOnly = new AclSnapshot(User, [Allow(User, Full), Allow(principal, ReadExecute, inheritOnly: true)], Protected: true);

        WindowsAclRules.PrivateRefusal(root, Me).Should().Contain(principal);
        WindowsAclRules.PrivateRefusal(inheritOnly, Me).Should().Contain(principal);
        WindowsAclRules.RootRefusal(root, Me, created: false).Should().Contain("private");
    }

    [Fact]
    public void A_private_root_needs_a_protected_access_list()
    {
        var unprotected = new AclSnapshot(User, [Allow(User, Full), Allow(System, Full)], Protected: false);
        var missing = new AclSnapshot(User, null, Protected: true);

        WindowsAclRules.PrivateRefusal(unprotected, Me).Should().Contain("protected");
        WindowsAclRules.PrivateRefusal(missing, Me).Should().NotBeNull();
    }

    [Fact]
    public void A_private_root_accepts_only_the_user_the_token_owner_system_and_administrators()
    {
        var trusted = new AclSnapshot(User, [Allow(User, Full), Allow(TokenOwner, Full), Allow(System, Full), Allow(Administrators, Full)], Protected: true);
        var ownerRightsRead = new AclSnapshot(User, [Allow(User, Full), Allow("S-1-3-4", 0x20000)], Protected: true);
        var ownerRightsWrite = new AclSnapshot(User, [Allow(User, Full), Allow("S-1-3-4", Modify)], Protected: true);
        var creatorOwnerApplying = new AclSnapshot(User, [Allow(User, Full), Allow("S-1-3-0", Full)], Protected: true);

        WindowsAclRules.PrivateRefusal(trusted, ElevatedMe).Should().BeNull();
        WindowsAclRules.PrivateRefusal(ownerRightsRead, Me).Should().BeNull();
        WindowsAclRules.PrivateRefusal(ownerRightsWrite, Me).Should().NotBeNull();
        WindowsAclRules.PrivateRefusal(creatorOwnerApplying, Me).Should().NotBeNull();
    }

    [Fact]
    public void An_owner_rights_entry_with_read_control_and_synchronize_is_accepted_because_windows_adds_synchronize_to_every_allow_entry()
    {
        var root = new AclSnapshot(User, [Allow(User, Full), Allow("S-1-3-4", 0x20000 | 0x100000)], Protected: true);

        WindowsAclRules.PrivateRefusal(root, Me).Should().BeNull();
    }

    [Fact]
    public void A_refusal_names_the_owner_the_token_owner_the_user_the_protected_flag_and_every_entry()
    {
        var root = new AclSnapshot(Stranger, [Allow(User, Full), Allow(Users, ReadExecute, inheritOnly: true)], Protected: false);

        var reason = WindowsAclRules.RootRefusal(root, Me, created: false)!;

        reason.Should().Contain($"owner={Stranger}").And.Contain($"tokenOwner={User}").And.Contain($"user={User}").And.Contain("protected=False");
        WindowsAclRules.RootRefusal(new AclSnapshot(User, root.Entries, true), Me, created: false)!.Should().Contain($"{Users} allow 0x{ReadExecute:X} inherited=False inheritOnly=True");
    }

    [Fact]
    public void An_elevated_administrator_whose_token_owner_is_administrators_gets_an_accepted_root()
    {
        var ownedByAdministrators = new AclSnapshot(Administrators, [Allow(User, Full)], Protected: true);
        var ownedByUser = new AclSnapshot(User, [Allow(User, Full)], Protected: true);

        WindowsAclRules.RootRefusal(ownedByAdministrators, ElevatedMe, created: true).Should().BeNull();
        WindowsAclRules.RootRefusal(ownedByUser, ElevatedMe, created: true).Should().BeNull();
        WindowsAclRules.RootRefusal(ownedByAdministrators, ElevatedMe, created: false).Should().BeNull();
        WindowsAclRules.RootRefusal(ownedByAdministrators, Me, created: true).Should().Contain("owned by the user");
    }

    [Fact]
    public void An_elevated_created_root_still_needs_exactly_one_protected_entry_for_the_user()
    {
        var extra = new AclSnapshot(Administrators, [Allow(User, Full), Allow(Administrators, Full)], Protected: true);
        var unprotected = new AclSnapshot(Administrators, [Allow(User, Full)], Protected: false);

        WindowsAclRules.RootRefusal(extra, ElevatedMe, created: true).Should().Contain("unexpected permissions");
        WindowsAclRules.RootRefusal(unprotected, ElevatedMe, created: true).Should().Contain("unexpected permissions");
    }

    [Fact]
    public void A_create_only_grant_is_accepted_on_a_parent_folder_and_refused_on_the_root()
    {
        var folder = new AclSnapshot(User, [Allow(User, Full), Allow(Users, AddFile | AddSubdirectory)], Protected: true);

        WindowsAclRules.AncestorRefusal(folder, Me).Should().BeNull();
        WindowsAclRules.RootRefusal(folder, Me, created: false).Should().Contain("private");
        WindowsAclRules.PrivateRefusal(folder, Me).Should().NotBeNull();
    }

    [WindowsOnlyFact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void A_descriptor_that_lets_everyone_read_is_refused_as_a_private_root()
    {
        var descriptor = new System.Security.AccessControl.RawSecurityDescriptor("O:" + User + "D:P(A;OICI;FA;;;" + User + ")(A;OICI;FR;;;WD)");
        var open = new System.Security.AccessControl.RawSecurityDescriptor("O:" + User + "D:(A;OICI;FA;;;" + User + ")");

        WindowsAclRules.PrivateRefusal(WindowsAclSnapshots.From(descriptor.GetBinaryForm_()), Me).Should().Contain(Everyone);
        WindowsAclRules.PrivateRefusal(WindowsAclSnapshots.From(open.GetBinaryForm_()), Me).Should().Contain("protected");
    }

    [Fact]
    public void An_adopted_root_that_administrators_and_system_can_write_is_accepted()
    {
        var root = new AclSnapshot(User, [Allow(User, Full), Allow(Administrators, Full), Allow(System, Full)], Protected: true);

        WindowsAclRules.RootRefusal(root, Me, created: false).Should().BeNull();
    }

    [Fact]
    public void A_tool_or_font_file_is_trusted_unless_others_can_write_it()
    {
        var plain = Folder(Administrators, Allow(Administrators, Full), Allow(Users, ReadExecute));
        var writable = Folder(Administrators, Allow(Administrators, Full), Allow(Users, Modify));
        var executeOnly = Folder(Administrators, Allow(Administrators, Full), Allow(Users, 0x1200A0 | DeleteChild));

        WindowsAclRules.TrustedObjectRefusal(plain, Me, directory: false).Should().BeNull();
        WindowsAclRules.TrustedObjectRefusal(writable, Me, directory: false).Should().Contain("must not be writable");
        WindowsAclRules.TrustedObjectRefusal(executeOnly, Me, directory: false).Should().BeNull();
        WindowsAclRules.TrustedObjectRefusal(executeOnly, Me, directory: true).Should().Contain("must not be writable");
    }

    [Fact]
    public void A_file_gets_no_create_only_exception()
    {
        var file = Folder(User, Allow(User, Full), Allow(Everyone, AddFile));

        WindowsAclRules.TrustedObjectRefusal(file, Me, directory: false).Should().Contain("must not be writable");
    }

    [Fact]
    public void A_folder_holding_a_tool_or_a_font_never_gets_the_create_only_exception()
    {
        var folder = Folder(User, Allow(User, Full), Allow(Everyone, AddFile | AddSubdirectory));

        WindowsAclRules.TrustedObjectRefusal(folder, Me, directory: true).Should().Contain("must not be writable");
        WindowsAclRules.AncestorRefusal(folder, Me).Should().BeNull();
    }

    [Theory]
    [InlineData(Everyone)]
    [InlineData(Users)]
    [InlineData(AuthenticatedUsers)]
    public void A_private_root_refuses_an_inheritable_write_grant_to_others_even_when_it_is_inherit_only(string principal)
    {
        var root = new AclSnapshot(User, [Allow(User, Full), Allow(principal, Modify, inheritOnly: true)], Protected: true);

        WindowsAclRules.RootRefusal(root, Me, created: false).Should().Contain("private");
        WindowsAclRules.TrustedObjectRefusal(new AclSnapshot(Administrators, root.Entries, true), Me, directory: true).Should().Contain("must not be writable");
    }

    [Fact]
    public void An_ancestor_still_ignores_entries_that_only_apply_to_children()
    {
        var ancestor = Folder(User, Allow(User, Full), Allow(Users, Modify, inheritOnly: true));

        WindowsAclRules.AncestorRefusal(ancestor, Me).Should().BeNull();
    }

    [Fact]
    public void An_inherit_only_creator_owner_entry_does_not_refuse_a_private_root()
    {
        var root = new AclSnapshot(User, [Allow(User, Full), Allow("S-1-3-0", Full, inheritOnly: true)], Protected: true);

        WindowsAclRules.RootRefusal(root, Me, created: false).Should().BeNull();
    }

    [Fact]
    public void A_generic_write_or_all_grant_is_a_write_grant_without_mapping()
    {
        foreach (var mask in new[] { 0x40000000u, 0x10000000u })
        {
            WindowsAclRules.WriteRefusal(Folder(User, Allow(Users, mask)), Me, directory: false, allowCreateOnly: false).Should().NotBeNull();
        }
    }

    [Fact]
    public void A_tool_owned_by_a_stranger_is_refused()
    {
        WindowsAclRules.TrustedObjectRefusal(Folder(Stranger, Allow(User, Full)), Me, directory: false).Should().Contain("must be owned by");
    }

    [Fact]
    public void The_write_rights_of_a_folder_include_deleting_children_and_a_file_does_not()
    {
        (WindowsAclRules.WriteRights(directory: true) & DeleteChild).Should().Be(DeleteChild);
        (WindowsAclRules.WriteRights(directory: false) & DeleteChild).Should().Be(0);
    }

    [WindowsOnlyFact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void A_security_descriptor_in_binary_form_reads_back_as_the_same_entries()
    {
        var sid = new System.Security.Principal.SecurityIdentifier(User);
        var descriptor = new System.Security.AccessControl.RawSecurityDescriptor("O:" + User + "D:P(A;OICI;FA;;;" + User + ")(A;OICIIO;FA;;;WD)(D;;FA;;;S-1-5-11)");

        var snapshot = WindowsAclSnapshots.From(descriptor.GetBinaryForm_());

        snapshot.OwnerSid.Should().Be(sid.Value);
        snapshot.Protected.Should().BeTrue();
        snapshot.Entries.Should().HaveCount(3);
        snapshot.Entries![0].Should().Be(new AclEntry(User, true, Full, false, false));
        snapshot.Entries[1].Should().Be(new AclEntry(Everyone, true, Full, true, false));
        snapshot.Entries[2].Allow.Should().BeFalse();
    }
}

internal static class RawDescriptorExtensions
{
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static byte[] GetBinaryForm_(this System.Security.AccessControl.RawSecurityDescriptor descriptor)
    {
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        return bytes;
    }
}

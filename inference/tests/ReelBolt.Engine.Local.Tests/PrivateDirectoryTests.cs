using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using AwesomeAssertions;
using ReelBolt.Engine.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

[SupportedOSPlatform("windows")]
public sealed class PrivateDirectoryTests : IDisposable
{
    private static readonly SecurityIdentifier Administrators = new("S-1-5-32-544");
    private static readonly SecurityIdentifier SystemAccount = new("S-1-5-18");
    private static readonly SecurityIdentifier Everyone = new("S-1-1-0");
    private static readonly SecurityIdentifier Users = new("S-1-5-32-545");
    private static readonly SecurityIdentifier AuthenticatedUsers = new("S-1-5-11");
    private static readonly SecurityIdentifier Stranger = new("S-1-5-21-1-2-3-1001");

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "reelbolt-private-" + Guid.NewGuid().ToString("N"));

    public PrivateDirectoryTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        foreach (var entry in Directory.EnumerateDirectories(_directory).Where(d => new DirectoryInfo(d).LinkTarget is not null))
        {
            Directory.Delete(entry);
        }

        Directory.Delete(_directory, recursive: true);
    }

    [WindowsOnlyFact]
    public void A_created_folder_is_accepted_again_and_is_private_to_the_user_system_and_administrators()
    {
        var folder = Path.Combine(_directory, "private", "work");

        PrivateDirectory.CreateOwnerOnly(folder);
        PrivateDirectory.CreateOwnerOnly(folder);

        var (user, tokenOwner) = Principals();
        PrivateDirectory.IsPrivate(new DirectoryInfo(folder).GetAccessControl(), user, tokenOwner).Should().BeTrue();
    }

    [WindowsOnlyFact]
    public void A_missing_folder_is_created_private_and_a_pre_existing_private_folder_is_adopted()
    {
        var folder = Path.Combine(_directory, "fresh");
        PrivateDirectory.CreateOwnerOnly(folder);
        var before = new DirectoryInfo(folder).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access | AccessControlSections.Owner);

        PrivateDirectory.CreateOwnerOnly(folder);

        var (user, tokenOwner) = Principals();
        PrivateDirectory.IsPrivate(new DirectoryInfo(folder).GetAccessControl(), user, tokenOwner).Should().BeTrue();
        new DirectoryInfo(folder).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access | AccessControlSections.Owner).Should().Be(before);
    }

    [WindowsOnlyFact]
    public void A_pre_existing_folder_that_is_not_private_is_refused_and_its_access_list_is_left_unchanged()
    {
        var folder = Path.Combine(_directory, "foreign");
        var open = new DirectorySecurity();
        open.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(folder).Create(open);
        var before = new DirectoryInfo(folder).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);

        var create = () => PrivateDirectory.CreateOwnerOnly(folder);

        create.Should().Throw<IOException>().WithMessage("*not owned by the current user and restricted to them*");
        new DirectoryInfo(folder).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access).Should().Be(before);
    }

    [WindowsOnlyFact]
    public void A_junction_at_the_path_is_refused()
    {
        var target = Path.Combine(_directory, "target");
        PrivateDirectory.CreateOwnerOnly(target);
        var junction = Path.Combine(_directory, "junction");
        FixturePaths.RunTool("cmd.exe", $"/c mklink /J \"{junction}\" \"{target}\"").Should().Be(0);

        var create = () => PrivateDirectory.CreateOwnerOnly(junction);

        create.Should().Throw<IOException>();
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void The_creation_descriptor_is_a_protected_access_list_for_the_user_system_and_administrators_only()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var user = new SecurityIdentifier("S-1-5-21-1-2-3-1001");
        var descriptor = new RawSecurityDescriptor(PrivateDirectory.PrivateSecurity(user).GetSecurityDescriptorBinaryForm(), 0);

        descriptor.ControlFlags.Should().HaveFlag(ControlFlags.DiscretionaryAclPresent).And.HaveFlag(ControlFlags.DiscretionaryAclProtected);
        descriptor.DiscretionaryAcl.Cast<CommonAce>().Select(a => a.SecurityIdentifier.Value).Should().BeEquivalentTo([user.Value, SystemAccount.Value, Administrators.Value]);
    }

    [WindowsOnlyFact]
    public void A_created_folder_under_a_parent_with_inheritable_users_entries_gets_none_of_them_and_is_protected()
    {
        var parent = Path.Combine(_directory, "shared");
        var open = new DirectorySecurity();
        foreach (var principal in new[] { AuthenticatedUsers, Users })
        {
            open.AddAccessRule(new FileSystemAccessRule(principal, FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }

        new DirectoryInfo(parent).Create(open);
        var child = Path.Combine(parent, "child");

        PrivateDirectory.CreateOwnerOnly(child);

        var security = new DirectoryInfo(child).GetAccessControl();
        var (user, tokenOwner) = Principals();
        security.AreAccessRulesProtected.Should().BeTrue();
        security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Select(r => r.IdentityReference.Value)
            .Should().NotContain([AuthenticatedUsers.Value, Users.Value]);
        PrivateDirectory.IsPrivate(security, user, tokenOwner).Should().BeTrue();
    }

    [WindowsOnlyFact]
    public void A_missing_parent_between_the_existing_folder_and_the_target_is_created_private_too()
    {
        var middle = Path.Combine(_directory, "state");

        PrivateDirectory.CreateOwnerOnly(Path.Combine(middle, "scratch"));

        var (user, tokenOwner) = Principals();
        PrivateDirectory.IsPrivate(new DirectoryInfo(middle).GetAccessControl(), user, tokenOwner).Should().BeTrue();
        PrivateDirectory.CreateOwnerOnly(middle);
    }

    [WindowsOnlyFact]
    public void A_non_elevated_user_owning_the_folder_is_accepted()
    {
        var (user, _) = Principals();

        PrivateDirectory.IsPrivate(Security(user, user, SystemAccount, Administrators), user, user).Should().BeTrue();
    }

    [WindowsOnlyFact]
    public void An_elevated_administrator_owning_through_the_administrators_group_is_accepted()
    {
        var (user, _) = Principals();

        PrivateDirectory.IsPrivate(Security(Administrators, user, SystemAccount, Administrators), user, Administrators).Should().BeTrue();
        PrivateDirectory.IsPrivate(Security(Administrators, user, SystemAccount, Administrators), user, user).Should().BeFalse();
    }

    [WindowsOnlyFact]
    public void A_folder_owned_by_another_user_is_refused()
    {
        var (user, tokenOwner) = Principals();

        PrivateDirectory.IsPrivate(Security(Stranger, user, SystemAccount, Administrators), user, tokenOwner).Should().BeFalse();
    }

    [WindowsOnlyFact]
    public void An_existing_folder_that_others_can_write_is_refused_and_its_access_list_is_left_untouched()
    {
        var (user, _) = Principals();
        foreach (var principal in new[] { Everyone, Users, AuthenticatedUsers, Stranger })
        {
            var folder = Path.Combine(_directory, "open-" + principal.Value);
            Directory.CreateDirectory(folder);
            var info = new DirectoryInfo(folder);
            var security = info.GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(principal, FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            info.SetAccessControl(security);
            var before = info.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);

            var create = () => PrivateDirectory.CreateOwnerOnly(folder);

            create.Should().Throw<IOException>().WithMessage("the private folder is not owned by the current user and restricted to them*");
            new DirectoryInfo(folder).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access).Should().Be(before);
            PrivateDirectory.IsPrivate(Security(user, user, principal), user, user).Should().BeFalse();
        }
    }

    [WindowsOnlyFact]
    public void Read_only_access_for_another_principal_makes_a_folder_unprivate()
    {
        var (user, tokenOwner) = Principals();
        foreach (var principal in new[] { Everyone, Users, AuthenticatedUsers })
        {
            var security = Security(user, user, SystemAccount, Administrators);
            security.AddAccessRule(new FileSystemAccessRule(principal, FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));

            PrivateDirectory.IsPrivate(security, user, tokenOwner).Should().BeFalse();
        }
    }

    [WindowsOnlyFact]
    public void An_unprotected_access_list_is_refused()
    {
        var (user, tokenOwner) = Principals();
        var security = Security(user, user, SystemAccount, Administrators);
        security.SetAccessRuleProtection(isProtected: false, preserveInheritance: true);

        PrivateDirectory.IsPrivate(security, user, tokenOwner).Should().BeFalse();
    }

    [WindowsOnlyFact]
    public void Creator_owner_counts_only_when_inherit_only_and_owner_rights_only_when_it_grants_read_control()
    {
        var (user, tokenOwner) = Principals();
        var creator = new SecurityIdentifier("S-1-3-0");
        var ownerRights = new SecurityIdentifier("S-1-3-4");
        var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

        var inheritOnly = Security(user, user, SystemAccount, Administrators);
        inheritOnly.AddAccessRule(new FileSystemAccessRule(creator, FileSystemRights.FullControl, inherit, PropagationFlags.InheritOnly, AccessControlType.Allow));
        var applying = Security(user, user, SystemAccount, Administrators);
        applying.AddAccessRule(new FileSystemAccessRule(creator, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        var readControl = Security(user, user, SystemAccount, Administrators);
        readControl.AddAccessRule(new FileSystemAccessRule(ownerRights, FileSystemRights.ReadPermissions, inherit, PropagationFlags.None, AccessControlType.Allow));
        var writeRights = Security(user, user, SystemAccount, Administrators);
        writeRights.AddAccessRule(new FileSystemAccessRule(ownerRights, FileSystemRights.Modify, inherit, PropagationFlags.None, AccessControlType.Allow));

        PrivateDirectory.IsPrivate(inheritOnly, user, tokenOwner).Should().BeTrue();
        PrivateDirectory.IsPrivate(applying, user, tokenOwner).Should().BeFalse();
        PrivateDirectory.IsPrivate(readControl, user, tokenOwner).Should().BeTrue();
        PrivateDirectory.IsPrivate(writeRights, user, tokenOwner).Should().BeFalse();
    }

    private static (SecurityIdentifier User, SecurityIdentifier TokenOwner) Principals()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User!;
        return (user, identity.Owner ?? user);
    }

    private static DirectorySecurity Security(SecurityIdentifier owner, params SecurityIdentifier[] grantees)
    {
        var security = new DirectorySecurity();
        security.SetOwner(owner);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var grantee in grantees)
        {
            security.AddAccessRule(new FileSystemAccessRule(grantee, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }

        return security;
    }
}

using System.Runtime.InteropServices;
using AwesomeAssertions;
using ReelBolt.Engine.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class WindowsPathsTests
{
    [Theory]
    [InlineData(@"\\?\C:\Users\a", @"C:\Users\a")]
    [InlineData(@"\??\C:\Users\a", @"C:\Users\a")]
    [InlineData(@"//?/C:/Users/a", @"C:\Users\a")]
    [InlineData(@"\\?\UNC\server\share\f", @"\\server\share\f")]
    [InlineData(@"\??\unc\server\share", @"\\server\share")]
    [InlineData(@"C:\Users\a", @"C:\Users\a")]
    [InlineData(@"C:/Users/a", @"C:\Users\a")]
    [InlineData(@"\\?\Volume{1234}\a", @"\\?\Volume{1234}\a")]
    public void Extended_and_nt_prefixes_are_stripped_to_the_plain_form(string input, string expected)
    {
        WindowsPaths.StripExtendedPrefix(input).Should().Be(expected);
    }

    [Theory]
    [InlineData(@"C:\a", WindowsPathKind.DriveAbsolute)]
    [InlineData(@"c:/a", WindowsPathKind.DriveAbsolute)]
    [InlineData(@"\\?\C:\a", WindowsPathKind.DriveAbsolute)]
    [InlineData(@"\??\C:\a", WindowsPathKind.DriveAbsolute)]
    [InlineData(@"C:a", WindowsPathKind.DriveRelative)]
    [InlineData(@"C:", WindowsPathKind.DriveRelative)]
    [InlineData(@"\a\b", WindowsPathKind.RootRelative)]
    [InlineData(@"\\server\share\a", WindowsPathKind.Unc)]
    [InlineData(@"\\?\UNC\server\share\a", WindowsPathKind.Unc)]
    [InlineData(@"\\.\COM1", WindowsPathKind.Device)]
    [InlineData(@"\\.\pipe\x", WindowsPathKind.Device)]
    [InlineData(@"\\?\Volume{1234}\a", WindowsPathKind.Device)]
    [InlineData(@"\\?\GLOBALROOT\Device\x", WindowsPathKind.Device)]
    [InlineData(@"a\b", WindowsPathKind.Relative)]
    public void Paths_are_classified_by_how_they_are_anchored(string path, WindowsPathKind expected)
    {
        WindowsPaths.Classify(path).Should().Be(expected);
    }

    [Theory]
    [InlineData(@"C:\work\clip.mp4")]
    [InlineData(@"c:/work/clip.mp4")]
    [InlineData(@"\\?\C:\work\clip.mp4")]
    [InlineData(@"\??\C:\work\clip.mp4")]
    [InlineData(@"C:\work\a b\c~1.mp4")]
    [InlineData(@"C:\work\..\clip.mp4")]
    [InlineData(@"C:\")]
    public void A_plain_drive_path_has_no_refusal(string path)
    {
        WindowsPaths.Refusal(path).Should().BeNull();
    }

    [Theory]
    [InlineData(@"\\server\share\a.mp4", WindowsPaths.UncUnsupported)]
    [InlineData(@"\\?\UNC\server\share\a.mp4", WindowsPaths.UncUnsupported)]
    [InlineData(@"\??\UNC\server\share\a.mp4", WindowsPaths.UncUnsupported)]
    [InlineData(@"\\.\pipe\x", WindowsPaths.DeviceUnsupported)]
    [InlineData(@"\\.\C:\a", WindowsPaths.DeviceUnsupported)]
    [InlineData(@"\\?\Volume{1234}\a", WindowsPaths.DeviceUnsupported)]
    [InlineData(@"C:clip.mp4", WindowsPaths.DriveRelativeUnsupported)]
    [InlineData(@"C:", WindowsPaths.DriveRelativeUnsupported)]
    [InlineData(@"\clip.mp4", WindowsPaths.RootRelativeUnsupported)]
    [InlineData(@"clip.mp4", WindowsPaths.NotAbsolute)]
    [InlineData(@"C:\a\clip.mp4:stream", WindowsPaths.StreamUnsupported)]
    [InlineData(@"C:\a\clip.mp4:stream:$DATA", WindowsPaths.StreamUnsupported)]
    [InlineData(@"C:\a\clip.", WindowsPaths.TrailingDotOrSpace)]
    [InlineData(@"C:\a\clip ", WindowsPaths.TrailingDotOrSpace)]
    [InlineData(@"C:\a. \b", WindowsPaths.TrailingDotOrSpace)]
    [InlineData(@"C:\a\NUL", WindowsPaths.ReservedName)]
    [InlineData(@"C:\a\con.txt", WindowsPaths.ReservedName)]
    [InlineData(@"C:\a\Lpt1.mkv", WindowsPaths.ReservedName)]
    [InlineData(@"C:\a\COM¹", WindowsPaths.ReservedName)]
    [InlineData(@"C:\a\b*c", WindowsPaths.InvalidCharacter)]
    [InlineData(@"C:\a\b?c", WindowsPaths.InvalidCharacter)]
    [InlineData(@"C:\a\b|c", WindowsPaths.InvalidCharacter)]
    [InlineData("C:\\a\\b\u0001c", WindowsPaths.InvalidCharacter)]
    [InlineData(@"\\?\C:\a\..\b", WindowsPaths.DotSegmentInExtendedPath)]
    [InlineData(@"\??\C:\a\.\b", WindowsPaths.DotSegmentInExtendedPath)]
    [InlineData("", WindowsPaths.Invalid)]
    [InlineData("C:\\a\0b", WindowsPaths.Invalid)]
    public void An_unsupported_path_is_refused_with_a_named_code(string path, string code)
    {
        WindowsPaths.Refusal(path).Should().Be(code);
    }

    [Fact]
    public void A_null_path_is_refused()
    {
        WindowsPaths.Refusal(null).Should().Be(WindowsPaths.Invalid);
    }

    [Fact]
    public void The_host_refusal_is_inactive_where_a_colon_is_an_ordinary_name_character()
    {
        var refusal = WindowsPaths.HostRefusal("/tmp/a:b/NUL.");

        if (OperatingSystem.IsWindows())
        {
            refusal.Should().NotBeNull();
        }
        else
        {
            refusal.Should().BeNull();
        }
    }

    [Fact]
    public void A_short_path_keeps_its_form_and_a_long_one_gets_the_extended_prefix()
    {
        var shortPath = @"C:\work\clip.mp4";
        var longPath = @"C:\" + string.Join('\\', Enumerable.Repeat(new string('a', 30), 9)) + @"\clip.mp4";

        WindowsPaths.ToExtendedForm(shortPath).Should().Be(shortPath);
        WindowsPaths.ToExtendedForm(longPath).Should().Be(@"\\?\" + longPath);
        WindowsPaths.ToExtendedForm(@"\\?\" + longPath).Should().Be(@"\\?\" + longPath);
    }

    [Fact]
    public void Containment_needs_a_separator_after_the_root_so_a_sibling_prefix_is_not_inside()
    {
        var sep = Path.DirectorySeparatorChar;
        var root = $"{sep}data{sep}root";

        WindowsPaths.IsUnder(root, $"{root}{sep}a", StringComparison.Ordinal).Should().BeTrue();
        WindowsPaths.IsUnder(root + sep, $"{root}{sep}a", StringComparison.Ordinal).Should().BeTrue();
        WindowsPaths.IsUnder(root, $"{root}-other{sep}a", StringComparison.Ordinal).Should().BeFalse();
        WindowsPaths.IsUnder(root, root, StringComparison.Ordinal).Should().BeFalse();
        WindowsPaths.IsUnderOrSame(root, root + sep, StringComparison.Ordinal).Should().BeTrue();
    }

    [Fact]
    public void Containment_folds_case_only_when_asked_to()
    {
        var sep = Path.DirectorySeparatorChar;
        var root = $"{sep}Data{sep}Root";
        var candidate = $"{sep}data{sep}ROOT{sep}A.mp4";

        WindowsPaths.IsUnder(root, candidate, StringComparison.OrdinalIgnoreCase).Should().BeTrue();
        WindowsPaths.IsUnder(root, candidate, StringComparison.Ordinal).Should().BeFalse();
        WindowsPaths.IsSame(root, root.ToUpperInvariant(), StringComparison.OrdinalIgnoreCase).Should().BeTrue();
        WindowsPaths.IsSame(root, root.ToUpperInvariant(), StringComparison.Ordinal).Should().BeFalse();
    }

    [Fact]
    public void The_host_comparison_folds_case_on_windows_only()
    {
        WindowsPaths.HostComparison.Should().Be(OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        WindowsPaths.HostComparer.Equals("A", "a").Should().Be(OperatingSystem.IsWindows());
    }

    [Theory]
    [InlineData("..", true)]
    [InlineData("../x", true)]
    [InlineData("a/../../x", true)]
    [InlineData("a/..", true)]
    [InlineData("..hidden", false)]
    [InlineData("..hidden/x", false)]
    [InlineData("a/..b", false)]
    [InlineData("a/b.c..d", false)]
    [InlineData("a/b", false)]
    [InlineData(".", false)]
    public void Only_a_real_parent_segment_leaves_the_root(string relative, bool leaves)
    {
        WindowsPaths.LeavesRoot(relative).Should().Be(leaves);
    }

    [Fact]
    public void A_rooted_relative_path_leaves_the_root()
    {
        WindowsPaths.LeavesRoot(Path.GetFullPath(Path.GetTempPath())).Should().BeTrue();
    }

    [Fact]
    public void A_file_time_becomes_nanoseconds_since_1970_without_overflow()
    {
        WindowsPaths.FileTimeToUnixNanoseconds(116_444_736_000_000_000L).Should().Be(0);
        WindowsPaths.FileTimeToUnixNanoseconds(116_444_736_000_000_000L + 10_000_000L).Should().Be(1_000_000_000L);
        WindowsPaths.FileTimeToUnixNanoseconds(134_000_000_000_000_000L).Should().BeGreaterThan(0);
    }

    [Theory]
    [InlineData(0x80u, 1u, true)]
    [InlineData(0x20u, 1u, true)]
    [InlineData(0x10u, 1u, false)]
    [InlineData(0x400u, 1u, false)]
    [InlineData(0x420u, 1u, false)]
    [InlineData(0x40u, 1u, false)]
    [InlineData(0x80u, 3u, false)]
    [InlineData(0x80u, 2u, false)]
    [InlineData(0x80u, 0u, false)]
    public void Only_a_plain_disk_file_is_a_regular_file_on_windows(uint attributes, uint fileType, bool plain)
    {
        RegularFile.IsPlainDiskFile(attributes, fileType).Should().Be(plain);
    }

    [Fact]
    public void The_windows_identity_is_read_from_volume_index_size_and_times()
    {
        var information = new byte[64];
        BitConverter.GetBytes(116_444_736_000_000_000L + 5L).CopyTo(information, 20);
        BitConverter.GetBytes(0xAABBCCDDu).CopyTo(information, 28);
        BitConverter.GetBytes(2u).CopyTo(information, 32);
        BitConverter.GetBytes(7u).CopyTo(information, 36);
        BitConverter.GetBytes(0x11u).CopyTo(information, 44);
        BitConverter.GetBytes(0x22u).CopyTo(information, 48);
        var basic = new byte[40];
        BitConverter.GetBytes(116_444_736_000_000_000L + 9L).CopyTo(basic, 24);

        var identity = RegularFile.WindowsIdentityFrom(information, basic);

        identity.Device.Should().Be(0xAABBCCDDu);
        identity.Inode.Should().Be((0x11UL << 32) | 0x22);
        identity.Size.Should().Be((2L << 32) | 7);
        identity.MtimeNanoseconds.Should().Be(500);
        identity.CtimeNanoseconds.Should().Be(900);
    }

    [Fact]
    public void Every_name_in_a_group_that_differs_only_in_case_is_found()
    {
        var duplicates = ProjectScanner.CaseDuplicates(["A.mp4", "a.mp4", "b.mp4", "B.MP4", "c.mp4"]);

        duplicates.Should().BeEquivalentTo(["A.mp4", "a.mp4", "b.mp4", "B.MP4"]);
    }
}

public sealed class CaseInsensitiveScanTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "reelbolt-case-" + Guid.NewGuid().ToString("N"));

    public CaseInsensitiveScanTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [LinuxOnlyFact]
    public void A_case_duplicate_is_refused_with_a_named_reason_on_a_case_insensitive_host_and_kept_otherwise()
    {
        File.WriteAllText(Path.Combine(_directory, "Clip.mp4"), "one");
        File.WriteAllText(Path.Combine(_directory, "clip.mp4"), "two");
        File.WriteAllText(Path.Combine(_directory, "other.mp4"), "three");

        var folded = Scan(caseInsensitive: true);
        var exact = Scan(caseInsensitive: false);

        folded.Discovered.Should().BeEquivalentTo(["other.mp4"]);
        folded.Refused.Should().BeEquivalentTo([new RefusedPath("Clip.mp4", LocalErrorCodes.PathCaseDuplicate), new RefusedPath("clip.mp4", LocalErrorCodes.PathCaseDuplicate)]);
        exact.Discovered.Should().BeEquivalentTo(["Clip.mp4", "clip.mp4", "other.mp4"]);
        exact.Refused.Should().BeEmpty();
    }

    private (List<string> Discovered, List<RefusedPath> Refused) Scan(bool caseInsensitive)
    {
        var refused = new List<RefusedPath>();
        var discovered = new List<string>();
        ProjectScanner.Enumerate(_directory, _directory, refused, discovered, caseInsensitive);
        return (discovered, refused);
    }
}

public sealed class WindowsRegularFileTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "reelbolt-winfile-" + Guid.NewGuid().ToString("N"));

    public WindowsRegularFileTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        foreach (var junction in Directory.EnumerateDirectories(_directory).Where(d => new DirectoryInfo(d).LinkTarget is not null))
        {
            Directory.Delete(junction);
        }

        Directory.Delete(_directory, recursive: true);
    }

    [WindowsOnlyFact]
    public void A_plain_file_opens_and_has_a_stable_identity_that_changes_with_its_content()
    {
        var path = Path.Combine(_directory, "a.bin");
        File.WriteAllText(path, "one");

        using var first = RegularFile.OpenRead(path);
        first.Should().NotBeNull();
        var before = RegularFile.IdentityOf(first!);
        before.Should().NotBeNull();
        before!.Value.Size.Should().Be(3);
        RegularFile.LinkCount(first!).Should().Be(1);
        first!.Dispose();

        File.WriteAllText(path, "three");
        using var second = RegularFile.OpenRead(path);
        RegularFile.IdentityOf(second!).Should().NotBe(before);
    }

    [WindowsOnlyFact]
    public void A_directory_a_missing_file_and_a_device_are_not_regular_files()
    {
        RegularFile.Is(_directory).Should().BeFalse();
        RegularFile.OpenRead(_directory).Should().BeNull();
        RegularFile.Is(Path.Combine(_directory, "missing.bin")).Should().BeFalse();
        RegularFile.Is(@"\\.\NUL").Should().BeFalse();
        RegularFile.OpenRead(@"\\.\pipe\reelbolt-none").Should().BeNull();
        RegularFile.Is(Path.Combine(_directory, "NUL")).Should().BeFalse();
    }

    [WindowsSymlinkFact]
    public void A_file_symbolic_link_is_followed_by_the_type_check_and_refused_by_the_open()
    {
        var target = Path.Combine(_directory, "target.bin");
        File.WriteAllText(target, "x");
        var link = Path.Combine(_directory, "link.bin");
        File.CreateSymbolicLink(link, target);

        RegularFile.Is(link).Should().BeTrue();
        RegularFile.OpenRead(link).Should().BeNull();

        var dangling = Path.Combine(_directory, "dangling.bin");
        File.CreateSymbolicLink(dangling, Path.Combine(_directory, "missing.bin"));
        RegularFile.Is(dangling).Should().BeFalse();
        RegularFile.OpenRead(dangling).Should().BeNull();
    }

    [WindowsOnlyFact]
    public void A_file_reached_through_a_junction_resolves_to_its_real_place_and_is_found_inside_only_its_own_folder()
    {
        var real = Path.Combine(_directory, "real");
        Directory.CreateDirectory(real);
        File.WriteAllText(Path.Combine(real, "a.bin"), "x");
        var junction = Path.Combine(_directory, "junction");
        MakeJunction(junction, real).Should().BeTrue();

        ResolvedPath.TryOf(Path.Combine(junction, "a.bin")).Should().BeEquivalentTo(Path.Combine(ResolvedPath.TryOf(real)!, "a.bin"));
        ResolvedPath.IsInside(real, Path.Combine(junction, "a.bin")).Should().BeTrue();
        ResolvedPath.IsInside(Path.Combine(_directory, "other"), Path.Combine(junction, "a.bin")).Should().BeFalse();
        ResolvedPath.IsLink(junction).Should().BeTrue();
    }

    [WindowsOnlyFact]
    public void The_anchor_check_accepts_a_file_in_the_folder_in_any_case_and_refuses_one_outside()
    {
        var inside = Path.Combine(_directory, "in");
        var outside = Path.Combine(_directory, "out");
        Directory.CreateDirectory(inside);
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(inside, "a.bin"), "x");
        File.WriteAllText(Path.Combine(outside, "b.bin"), "x");

        RegularFile.ResolveFolder(inside.ToUpperInvariant()).Should().NotBeNull();
        var anchor = RegularFile.ResolveFolder(inside)!;
        using var ok = RegularFile.OpenRead(Path.Combine(inside, "a.bin"));
        RegularFile.IsInside(anchor, ok!, Path.Combine(inside, "a.bin")).Should().BeTrue();
        using var other = RegularFile.OpenRead(Path.Combine(outside, "b.bin"));
        RegularFile.IsInside(anchor, other!, Path.Combine(outside, "b.bin")).Should().BeFalse();
        RegularFile.ResolveFolder(Path.Combine(_directory, "missing")).Should().BeNull();
        RegularFile.ResolveFolder(@"\\server\share").Should().BeNull();
    }

    [WindowsOnlyFact]
    public void A_scratch_source_is_placed_as_a_plain_file_that_names_the_same_bytes()
    {
        var source = Path.Combine(_directory, "source.bin");
        File.WriteAllText(source, "payload");
        var destination = Path.Combine(_directory, "placed.bin");

        var placement = ScratchSource.Place(source, destination);

        placement.Should().BeOneOf(ScratchPlacement.Symlink, ScratchPlacement.Copy);
        new FileInfo(source).Attributes.HasFlag(FileAttributes.ReparsePoint).Should().BeFalse();
        File.ReadAllText(destination).Should().Be("payload");
        RegularFile.Is(destination).Should().BeTrue();
        File.Exists(Path.Combine(_directory, "missing.bin")).Should().BeFalse();
        var refuse = () => ScratchSource.Place(_directory, Path.Combine(_directory, "dir-link"));
        refuse.Should().Throw<IOException>();
    }

    [WindowsOnlyFact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void A_private_folder_is_owned_by_the_user_and_granted_to_the_user_alone()
    {
        var folder = Path.Combine(_directory, "private", "work");

        PrivateDirectory.CreateOwnerOnly(folder);
        PrivateDirectory.CreateOwnerOnly(folder);

        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        PrivateDirectory.IsOwnerOnly(new DirectoryInfo(folder).GetAccessControl(), user).Should().BeTrue();
    }

    [WindowsOnlyFact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void A_folder_that_already_exists_with_an_open_access_list_is_refused_and_left_untouched()
    {
        var folder = Path.Combine(_directory, "planted");
        Directory.CreateDirectory(folder);
        var before = new DirectoryInfo(folder).GetAccessControl().GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access);

        var create = () => PrivateDirectory.CreateOwnerOnly(folder);

        create.Should().Throw<IOException>();
        new DirectoryInfo(folder).GetAccessControl().GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access).Should().Be(before);
    }

    [WindowsOnlyFact]
    public void A_scratch_source_never_replaces_or_deletes_a_file_already_at_the_destination()
    {
        var source = Path.Combine(_directory, "source.bin");
        File.WriteAllText(source, "payload");
        var destination = Path.Combine(_directory, "taken.bin");
        File.WriteAllText(destination, "someone else's file");

        var place = () => ScratchSource.Place(source, destination);

        place.Should().Throw<IOException>();
        File.ReadAllText(destination).Should().Be("someone else's file");
    }

    [LinuxOnlyFact]
    public void Unix_hosts_place_a_scratch_source_as_a_symbolic_link()
    {
        var source = Path.Combine(_directory, "source.bin");
        File.WriteAllText(source, "payload");
        var destination = Path.Combine(_directory, "placed.bin");

        ScratchSource.Place(source, destination).Should().Be(ScratchPlacement.Symlink);
        new FileInfo(destination).LinkTarget.Should().Be(source);
    }

    private static bool MakeJunction(string link, string target)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        process.WaitForExit();
        return process.ExitCode == 0;
    }
}

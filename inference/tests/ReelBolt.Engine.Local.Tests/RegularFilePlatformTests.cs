using System.Runtime.InteropServices;
using AwesomeAssertions;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class RegularFilePlatformTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "reelbolt-platform-" + Guid.NewGuid().ToString("N"));

    public RegularFilePlatformTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData(Architecture.X86, 0x20000, 0x800)]
    [InlineData(Architecture.X64, 0x20000, 0x800)]
    [InlineData(Architecture.Arm, 0x8000, 0x800)]
    [InlineData(Architecture.Armv6, 0x8000, 0x800)]
    [InlineData(Architecture.Arm64, 0x8000, 0x800)]
    [InlineData(Architecture.Ppc64le, 0x8000, 0x800)]
    [InlineData(Architecture.RiscV64, 0x20000, 0x800)]
    [InlineData(Architecture.S390x, 0x20000, 0x800)]
    [InlineData(Architecture.LoongArch64, 0x20000, 0x800)]
    public void The_linux_open_flags_follow_each_architectures_own_values(Architecture architecture, int noFollow, int nonBlock)
    {
        RegularFile.LinuxOpenFlags(architecture).Should().Be(noFollow | nonBlock | 0x80000);
    }

    [Theory]
    [InlineData(Architecture.Wasm)]
    [InlineData((Architecture)99)]
    public void An_unknown_architecture_has_no_open_flags(Architecture architecture)
    {
        RegularFile.LinuxOpenFlags(architecture).Should().BeNull();
    }

    [Fact]
    public void A_regular_file_is_not_opened_when_the_architecture_is_unknown()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var path = Path.Combine(_directory, "a.bin");
        File.WriteAllText(path, "x");

        using (var known = RegularFile.OpenRead(path, RuntimeInformation.ProcessArchitecture))
        {
            known.Should().NotBeNull();
        }

        RegularFile.OpenRead(path, (Architecture)99).Should().BeNull();
    }

    [Fact]
    public void A_change_of_fifty_nanoseconds_is_visible_in_the_identity()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var path = Path.Combine(_directory, "t.bin");
        File.WriteAllText(path, "x");
        SetTimes(path, 1_700_000_000, 100);
        FileIdentity? before;
        using (var stream = RegularFile.OpenRead(path)!)
        {
            before = RegularFile.IdentityOf(stream);
        }

        SetTimes(path, 1_700_000_000, 150);
        FileIdentity? after;
        using (var stream = RegularFile.OpenRead(path)!)
        {
            after = RegularFile.IdentityOf(stream);
        }

        after!.Value.MtimeNanoseconds.Should().Be(before!.Value.MtimeNanoseconds + 50);
        after.Value.Should().NotBe(before.Value);
    }

    [Fact]
    public void A_folder_anchor_carries_an_identity_on_every_platform()
    {
        var anchor = RegularFile.ResolveFolder(_directory);

        anchor.Should().NotBeNull();
        anchor!.Identity.Should().NotBeNull();
    }

    private static void SetTimes(string path, long seconds, long nanoseconds)
    {
        long[] times = [seconds, 0, seconds, nanoseconds];
        UtimeNs(-100, path, times, 0).Should().Be(0);
    }

    [DllImport("libc", EntryPoint = "utimensat")]
    private static extern int UtimeNs(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, long[] times, int flags);
}

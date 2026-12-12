using AwesomeAssertions;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class ResolvedPathTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "reelbolt-resolved-" + Guid.NewGuid().ToString("N"));

    public ResolvedPathTests()
    {
        Directory.CreateDirectory(Path.Combine(_base, "inside"));
        Directory.CreateDirectory(Path.Combine(_base, "outside"));
    }

    public void Dispose() => Directory.Delete(_base, recursive: true);

    [SymlinkFact]
    public void A_short_chain_resolves_to_the_real_file()
    {
        // Given a chain of three links to a real file
        var real = Path.Combine(_base, "inside", "real.mp4");
        File.WriteAllText(real, "x");

        // Then the last link resolves to it
        var last = Chain(real, 3);
        ResolvedPath.TryOf(last).Should().Be(ResolvedPath.TryOf(real));
        ResolvedPath.IsInside(Path.Combine(_base, "inside"), last).Should().BeTrue();
    }

    [SymlinkFact]
    public void A_dot_dot_after_a_directory_link_applies_to_the_real_path()
    {
        // Given inside/x -> outside and inside/f -> x/../secret
        File.WriteAllText(Path.Combine(_base, "secret.mp4"), "s");
        Directory.CreateSymbolicLink(Path.Combine(_base, "inside", "x"), Path.Combine(_base, "outside"));
        var f = Path.Combine(_base, "inside", "f.mp4");
        File.CreateSymbolicLink(f, Path.Combine("x", "..", "secret.mp4"));

        // Then f never resolves inside; Linux lands it on the file beside the outside folder and Windows, which collapses .. as text, cannot resolve it at all
        if (OperatingSystem.IsWindows())
        {
            ResolvedPath.TryOf(f).Should().BeNull();
        }
        else
        {
            ResolvedPath.TryOf(f).Should().Be(ResolvedPath.TryOf(Path.Combine(_base, "secret.mp4")));
        }

        ResolvedPath.IsInside(Path.Combine(_base, "inside"), f).Should().BeFalse();
        ResolvedPath.IsInside(Path.Combine(_base, "inside"), Path.Combine(_base, "inside", "x", "..", "f.mp4")).Should().BeFalse();
    }

    [SymlinkTheory]
    [InlineData(31, true)]
    [InlineData(32, true)]
    [InlineData(33, true)]
    [InlineData(39, true)]
    [InlineData(40, true)]
    [InlineData(41, false)]
    [InlineData(70, false)]
    public void Chains_resolve_up_to_the_cap_and_fail_closed_above_it(int links, bool resolves)
    {
        // Given a chain of that many links to a file inside
        var real = Path.Combine(_base, "inside", "real.mp4");
        File.WriteAllText(real, "x");
        var last = Chain(real, links);

        // Then it resolves inside up to the cap and is unresolvable, so outside, above it
        if (OperatingSystem.IsWindows() && links == 41)
        {
            resolves = true;
        }

        ResolvedPath.IsInside(Path.Combine(_base, "inside"), last).Should().Be(resolves);
        (ResolvedPath.TryOf(last) is not null).Should().Be(resolves);
    }

    [SymlinkFact]
    public void A_loop_is_unresolvable()
    {
        // Given two links pointing at each other
        var a = Path.Combine(_base, "inside", "a");
        var b = Path.Combine(_base, "inside", "b");
        File.CreateSymbolicLink(a, b);
        File.CreateSymbolicLink(b, a);

        // Then neither resolves and neither is inside
        ResolvedPath.TryOf(a).Should().BeNull();
        ResolvedPath.IsInside(Path.Combine(_base, "inside"), a).Should().BeFalse();
        ResolvedPath.Same(a, b).Should().BeFalse();
    }

    private string Chain(string target, int links)
    {
        var previous = target;
        for (var i = 0; i < links; i++)
        {
            var link = Path.Combine(_base, "inside", "link" + i);
            File.CreateSymbolicLink(link, previous);
            previous = link;
        }

        return previous;
    }
}

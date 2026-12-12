using System.Reflection;
using AwesomeAssertions;
using ReelBolt.Engine.Host.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class OverlapPlatformTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "reelbolt-overlap-" + Guid.NewGuid().ToString("N"));
    private readonly Type _editor = typeof(LocalEngineServer).Assembly.GetType("ReelBolt.Engine.Host.Local.StaticEditor")!;

    public OverlapPlatformTests()
    {
        Directory.CreateDirectory(Path.Combine(_base, "Root", ".reelbolt"));
    }

    public void Dispose() => Directory.Delete(_base, recursive: true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_four_argument_overload_follows_the_platform_it_is_given_for_a_root_in_another_letter_case(bool caseInsensitiveOperatingSystem)
    {
        // Given a ui folder that names the engine root in another letter case
        var refuse = _editor.GetMethod("RefuseOverlap", [typeof(string), typeof(string), typeof(string), typeof(bool)])!;
        var root = Path.Combine(_base, "Root");

        // When the overload runs with the platform given
        var call = () => refuse.Invoke(null, [Path.Combine(_base, "ROOT"), root, Path.Combine(root, ".reelbolt"), caseInsensitiveOperatingSystem]);

        // Then a case-insensitive platform refuses and a case-sensitive one passes
        if (caseInsensitiveOperatingSystem || OperatingSystem.IsWindows())
        {
            call.Should().Throw<TargetInvocationException>().WithInnerException<UiDirectoryOverlapsEngineException>();
        }
        else
        {
            call.Should().NotThrow();
        }
    }

    [Fact]
    public void The_three_argument_wrapper_uses_the_comparison_of_the_operating_system_it_runs_on()
    {
        // Given a ui folder that names the engine root in another letter case
        var wrapper = _editor.GetMethod("RefuseOverlap", [typeof(string), typeof(string), typeof(string)])!;
        var host = (bool)_editor.GetProperty("HostIsCaseInsensitive")!.GetValue(null)!;
        var root = Path.Combine(_base, "Root");

        // When the production wrapper runs
        var call = () => wrapper.Invoke(null, [Path.Combine(_base, "ROOT"), root, Path.Combine(root, ".reelbolt")]);

        // Then it refuses exactly on macOS and Windows and the host flag says the same
        host.Should().Be(OperatingSystem.IsMacOS() || OperatingSystem.IsWindows());
        if (host)
        {
            call.Should().Throw<TargetInvocationException>().WithInnerException<UiDirectoryOverlapsEngineException>();
        }
        else
        {
            call.Should().NotThrow();
        }
    }
}

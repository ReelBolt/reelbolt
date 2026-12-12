using System.Diagnostics;
using AwesomeAssertions;
using ReelBolt.Engine.Host.Local;
using Xunit;

namespace ReelBolt.Engine.Host.Tests;

public sealed class EngineVersionTests
{
    [Theory]
    [InlineData("0.7.0", "0.7.0")]
    [InlineData("0.7.0-rc.1", "0.7.0-rc.1")]
    [InlineData("0.7.0+3f2a9c1d", "0.7.0")]
    [InlineData("0.7.0-rc.1+3f2a9c1d", "0.7.0-rc.1")]
    [InlineData("  1.2.3  ", "1.2.3")]
    public void A_stamped_informational_version_loses_the_build_metadata(string stamped, string expected)
    {
        EngineVersion.Normalize(stamped).Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("+3f2a9c1d")]
    public void An_unstamped_version_is_the_dev_value(string? stamped)
    {
        EngineVersion.Normalize(stamped).Should().Be("0.0.0-dev");
    }

    [Fact]
    public void An_unstamped_build_reports_the_dev_version_and_never_1_0_0_0()
    {
        EngineVersion.Current.Should().Be("0.0.0-dev");
    }

    [Fact]
    public async Task The_version_command_prints_the_current_version()
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true };
        info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "reelbolt-engine.dll"));
        info.ArgumentList.Add("version");
        using var process = Process.Start(info)!;
        var printed = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();

        printed.Trim().Should().Be(EngineVersion.Current);
    }
}

using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Engine.Host.Rpc;
using Xunit;

namespace ReelBolt.Engine.Host.Tests.Rpc;

public sealed class PackagedToolsTests : IDisposable
{
    private readonly string _install = Directory.CreateTempSubdirectory("packaged-").FullName;
    private readonly string _elsewhere = Directory.CreateTempSubdirectory("on-path-").FullName;

    public void Dispose()
    {
        Directory.Delete(_install, recursive: true);
        Directory.Delete(_elsewhere, recursive: true);
    }

    private static string FileName(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    private static string Put(string directory, string name)
    {
        var path = Path.Combine(directory, FileName(name));
        File.WriteAllText(path, "#!/bin/sh\necho " + name + " version test\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }

    private PackagedTools Tools() => new(_install, _elsewhere);

    [Theory]
    [InlineData("reelbolt-runner-desktop")]
    [InlineData("reelbolt-runner")]
    public void A_packaged_install_uses_its_own_tool_even_when_the_path_has_one(string program)
    {
        Put(_install, program);
        var packaged = Put(_install, "ffmpeg");
        Put(_elsewhere, "ffmpeg");

        Tools().Locate("ffmpeg").Should().Be(packaged);
        Tools().Bundled("ffmpeg").Should().Be(packaged);
    }

    [Theory]
    [InlineData("ffmpeg", "PACKAGED_FFMPEG_MISSING")]
    [InlineData("ffprobe", "PACKAGED_FFPROBE_MISSING")]
    public void A_packaged_install_without_its_tool_is_refused_by_name_never_taken_from_the_path(string name, string code)
    {
        Put(_install, "reelbolt-runner-desktop");
        File.WriteAllText(Path.Combine(_install, "THIRD_PARTY_NOTICES.md"), "");
        Put(_elsewhere, name);

        var locate = () => Tools().Locate(name);

        locate.Should().Throw<PackagedToolMissingException>().Which.Code.Should().Be(code);
    }

    [Fact]
    public void Outside_a_packaged_install_the_path_is_used_and_nothing_is_bundled()
    {
        var onPath = Put(_elsewhere, "ffmpeg");
        Put(_install, "ffmpeg");

        Tools().Bundled("ffmpeg").Should().BeNull();
        Tools().Locate("ffmpeg").Should().Be(onPath);
    }

    [Fact]
    public void A_runner_with_no_media_tools_or_notice_is_not_a_packaged_install()
    {
        Put(_install, "reelbolt-runner-desktop");

        Tools().Bundled("ffmpeg").Should().BeNull();
    }

    [Fact]
    public async Task Doctor_reports_a_missing_packaged_tool_by_its_code()
    {
        Put(_install, "reelbolt-runner-desktop");
        File.WriteAllText(Path.Combine(_install, "THIRD_PARTY_NOTICES.md"), "");
        Put(_elsewhere, "ffmpeg");
        Put(_elsewhere, "ffprobe");
        var output = new StringWriter();

        var exit = await DoctorCommand.RunAsync([], output, CancellationToken.None, tools: Tools());

        exit.Should().Be(1);
        var report = JsonNode.Parse(output.ToString())!;
        report["ffmpeg"]!["found"]!.GetValue<bool>().Should().BeFalse();
        report["ffmpeg"]!["error"]!.GetValue<string>().Should().Be("PACKAGED_FFMPEG_MISSING");
        report["ffprobe"]!["error"]!.GetValue<string>().Should().Be("PACKAGED_FFPROBE_MISSING");
    }

    [Fact]
    public async Task Doctor_uses_an_explicit_path_in_a_packaged_install()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Put(_install, "reelbolt-runner-desktop");
        var chosen = Put(_elsewhere, "ffmpeg");
        var output = new StringWriter();

        var exit = await DoctorCommand.RunAsync(["--ffmpeg", chosen, "--ffprobe", chosen], output, CancellationToken.None, tools: Tools());

        exit.Should().Be(0);
        JsonNode.Parse(output.ToString())!["ffmpeg"]!["path"]!.GetValue<string>().Should().Be(chosen);
    }

    [Theory]
    [InlineData(" .SC zscale            V->V       Apply resizing.\n .S. tonemap           V->V       Conversion.\n")]
    [InlineData(" .S zscale            V->V       Apply resizing.\n .S tonemap           V->V       Conversion.\n")]
    public void Both_listing_formats_name_their_filters(string rows)
    {
        var listing = "Filters:\n  T.. = Timeline support\n  | = Source or sink filter\n" + rows;

        DoctorCommand.FilterNames(listing).Should().BeEquivalentTo(["zscale", "tonemap"]);
    }
}

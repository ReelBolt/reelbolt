using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Analysis;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public sealed class OnScreenTextArgvTests
{
    private static readonly TextSheetCell Cell = new(1, 0, 10, 0, 0, 100, 40, 100, 40, 0, 0);

    public static TheoryData<string, string[]> CustomerInputArgv => new()
    {
        { "coarse", TextFfmpegArgs.CoarseSamples("in.mp4", "out.raw", 5, 64, 36, 1000, 2) },
        { "windows", TextFfmpegArgs.Windows("in.mp4", "out.raw", "between(n,0,9)", 64, 36, 10, 2) },
        { "crop", TextFfmpegArgs.Crop("in.mp4", "out.raw", 1.5, Cell, 2) },
    };

    [Fact]
    public void The_jpeg_encode_of_the_engines_own_raw_crop_is_file_only_and_names_the_raw_format()
    {
        string[] argv = TextFfmpegArgs.Jpeg("in.raw", "out.jpg", 100, 40);

        argv.Should().ContainInConsecutiveOrder("-protocol_whitelist", "file");
        argv.Should().ContainInConsecutiveOrder("-format_whitelist", "rawvideo");
    }

    [Theory]
    [MemberData(nameof(CustomerInputArgv))]
    public void Every_ffmpeg_call_on_a_customer_file_carries_the_protocol_and_format_whitelists_before_its_input(string name, string[] argv)
    {
        int input = System.Array.IndexOf(argv, "-i");
        int protocol = System.Array.IndexOf(argv, "-protocol_whitelist");
        int format = System.Array.IndexOf(argv, "-format_whitelist");

        input.Should().BeGreaterThan(0, name);
        protocol.Should().BeInRange(0, input - 1, name);
        argv[protocol + 1].Should().Be("file", name);
        format.Should().BeInRange(0, input - 1, name);
        argv[format + 1].Should().NotBeNullOrWhiteSpace(name);
        argv.Count(a => a == "-i").Should().Be(1, name);
    }
}

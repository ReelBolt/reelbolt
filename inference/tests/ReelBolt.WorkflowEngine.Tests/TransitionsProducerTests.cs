using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class TransitionsProducerTests
{
    private static TransitionsScreeningProducer Producer() =>
        new(new FfmpegVideoToolRunner(new VideoEditingOptions(), NullLogger<FfmpegVideoToolRunner>.Instance), Options.Create(new VideoEditingOptions()));

    [Fact]
    public void The_producer_serves_the_transitions_kind()
    {
        Producer().Kind.Should().Be(MediaAnalysisKinds.Transitions);
    }

    [Fact]
    public async Task A_file_with_no_picture_is_not_applicable_by_name()
    {
        MediaAnalysisKindOutcome outcome = await Producer().RunAsync(
            new ScreeningRun("/none.m4a", new MediaProbeResult(10, 0, 1, 0, 0, null, "aac", 48000)), CancellationToken.None);

        outcome.Should().Match<MediaAnalysisKindOutcome>(o => !o.Ok && o.NotApplicable && o.Reason == TransitionsFormat.NoPicture);
    }

    [Fact]
    public async Task A_source_longer_than_the_frame_budget_is_refused_by_name_before_any_decode()
    {
        MediaProbeResult tooLong = new(3 * 3600, 30, 1, 1920, 1080, "h264", null, null);

        MediaAnalysisKindOutcome outcome = await Producer().RunAsync(new ScreeningRun("/none.mp4", tooLong), CancellationToken.None);

        outcome.Should().Match<MediaAnalysisKindOutcome>(o => !o.Ok && !o.NotApplicable && o.Reason == TransitionsFormat.SourceTooLong);
    }

    [Fact]
    public async Task A_source_without_a_frame_rate_is_refused_by_name()
    {
        MediaAnalysisKindOutcome outcome = await Producer().RunAsync(
            new ScreeningRun("/none.mp4", new MediaProbeResult(10, 0, 0, 320, 180, "h264", null, null)), CancellationToken.None);

        outcome.Reason.Should().Be(TransitionsFormat.NoFrameRate);
    }

    [Fact]
    public async Task The_probe_and_decode_invocations_both_carry_the_protocol_and_format_whitelists()
    {
        var probeArgs = new List<string[]>();
        var runner = new Mock<IVideoToolRunner>();
        runner
            .Setup(r => r.RunFfprobeAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<string> args, TimeSpan _, CancellationToken _) => probeArgs.Add(args.ToArray()))
            .ReturnsAsync(new VideoToolResult(0, "0.0", "", false));
        runner
            .Setup(r => r.RunFfmpegAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VideoToolResult(1, "", "boom", false));
        TransitionsScreeningProducer producer = new(runner.Object, Options.Create(new VideoEditingOptions()));

        await producer.RunAsync(
            new ScreeningRun("/none.mp4", new MediaProbeResult(10, 25, 1, 320, 180, "h264", null, null)), CancellationToken.None);

        AssertWhitelisted(TransitionsScreeningProducer.BuildArgs("/none.mp4", 4, "/scratch.gray"));
        probeArgs.Should().ContainSingle("the start-time probe runs before the decode");
        AssertWhitelisted(probeArgs[0]);
    }

    private static void AssertWhitelisted(string[] args)
    {
        args.Should().ContainInOrder("-protocol_whitelist", "file")
            .And.ContainInOrder("-format_whitelist", UserMediaInputFormats.Whitelist);
    }

    [FfmpegToolsFact]
    public async Task A_file_ffmpeg_cannot_decode_is_a_named_failure_and_leaves_no_scratch_file()
    {
        string root = Path.Combine(Path.GetTempPath(), "transitions-bad", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string bad = Path.Combine(root, "bad.mp4");
        await File.WriteAllTextAsync(bad, "not a video");
        VideoEditingOptions options = new() { ScratchPath = Path.Combine(root, "scratch") };
        TransitionsScreeningProducer producer = new(new FfmpegVideoToolRunner(options, NullLogger<FfmpegVideoToolRunner>.Instance), Options.Create(options));

        MediaAnalysisKindOutcome outcome = await producer.RunAsync(new ScreeningRun(bad, new MediaProbeResult(10, 25, 1, 320, 180, "h264", null, null)), CancellationToken.None);

        outcome.Reason.Should().Be(TransitionsFormat.DecodeFailed);
        Directory.GetFiles(Path.Combine(root, "scratch")).Should().BeEmpty();
        Directory.Delete(root, true);
    }
}

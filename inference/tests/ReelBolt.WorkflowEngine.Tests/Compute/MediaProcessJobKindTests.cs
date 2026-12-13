using System;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.WorkflowEngine.Services.Compute;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Compute;

public class MediaProcessJobKindTests
{
    [Fact]
    public void Wire_name_of_the_media_job_is_media_process()
    {
        ComputeJobTypes.ToWire(RunnerJobType.MediaProcess).Should().Be("media.process");
        ComputeJobTypes.All.Should().NotContain("video.compile");
    }

    [Theory]
    [InlineData("media.process")]
    [InlineData("video.compile")]
    public void Both_wire_names_parse_to_the_media_job(string wire)
    {
        ComputeJobTypes.TryParseWire(wire).Should().Be(RunnerJobType.MediaProcess);
    }

    [Fact]
    public void Legacy_name_is_advertised_as_the_current_one()
    {
        ComputeJobTypes.Canonical("video.compile").Should().Be("media.process");
        ComputeJobTypes.Canonical(" video.analyze.extract ").Should().Be("video.analyze.extract");
    }

    [Fact]
    public void Pool_allowlist_reads_the_legacy_name_as_the_current_one()
    {
        var options = new ComputeOptions { CloudPoolJobTypes = "video.compile, video.analyze.extract" };

        options.CloudPoolJobTypeList().Should().Equal("media.process", "video.analyze.extract");
    }

    [Theory]
    [InlineData("VideoCompile")]
    [InlineData("MediaProcess")]
    public void Stored_names_of_the_media_job_are_both_readable(string stored)
    {
        RunnerJobTypeStorage.FromStored(stored).Should().Be(RunnerJobType.MediaProcess);
    }

    [Fact]
    public void Media_job_is_written_under_its_original_stored_name()
    {
        RunnerJobTypeStorage.ToStored(RunnerJobType.MediaProcess).Should().Be("VideoCompile");
        RunnerJobTypeStorage.FromStored(RunnerJobTypeStorage.ToStored(RunnerJobType.VideoAnalyzeExtract))
            .Should().Be(RunnerJobType.VideoAnalyzeExtract);
    }
}

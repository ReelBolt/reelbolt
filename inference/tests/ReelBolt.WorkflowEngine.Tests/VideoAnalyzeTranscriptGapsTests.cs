#nullable enable
using System.Collections.Generic;
using AwesomeAssertions;
using ReelBolt.Shared.Inference;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class VideoAnalyzeStepExecutorTests
{
    [Fact]
    public void Chunk_gaps_are_concatenated_and_shifted_to_absolute_time()
    {
        List<TranscriptGap>? merged = null;

        merged = VideoAnalyzeStepExecutor.AddChunkGaps(merged, [new TranscriptGap(1.0, 1.5)], 0);
        merged = VideoAnalyzeStepExecutor.AddChunkGaps(merged, [new TranscriptGap(2.0, 2.25)], 8);

        merged.Should().Equal(new TranscriptGap(1.0, 1.5), new TranscriptGap(10.0, 10.25));
        merged![1].DurationSec.Should().BeApproximately(0.25, 1e-9);
    }

    [Fact]
    public void A_chunk_that_reports_no_gaps_does_not_erase_the_gaps_another_chunk_reported()
    {
        List<TranscriptGap>? merged = null;

        merged = VideoAnalyzeStepExecutor.AddChunkGaps(merged, [new TranscriptGap(0.5, 0.75)], 0);
        merged = VideoAnalyzeStepExecutor.AddChunkGaps(merged, null, 8);

        merged.Should().ContainSingle().Which.Should().Be(new TranscriptGap(0.5, 0.75));
    }

    [Fact]
    public void Merged_gaps_stay_null_only_while_every_chunk_reports_null()
    {
        VideoAnalyzeStepExecutor.AddChunkGaps(null, null, 0).Should().BeNull();
        VideoAnalyzeStepExecutor.AddChunkGaps(null, [], 0).Should().NotBeNull().And.BeEmpty();
        VideoAnalyzeStepExecutor.AddChunkGaps([], null, 8).Should().NotBeNull().And.BeEmpty();
    }
}

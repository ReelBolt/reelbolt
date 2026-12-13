#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// A container whose duration runs a little past its last whole video frame (an AAC tail is enough) must never make the cut claim a frame
/// the source does not have. The span end is snapped UP onto a fraction of a frame, while the run timeline's duration table floors the file:
/// the snapped end is clamped to the last whole frame the source has, on both the resolve path and the authored-plan path.
/// </summary>
public partial class RunTimelinePlannerTests
{
    private const string FrameOverrunDecision =
        """{"keep":[{"fromId":"s0","toId":"s0"}],"order":"source","editRationale":"overrun","suggestedTitle":"Overrun"}""";

    private static VideoAnalysisArtifact FrameOverrunArtifact((string Id, double Start, double End)[] shots, double seconds, int fpsNum = 24)
    {
        VideoAnalysisMedia media = new(seconds, fpsNum, 1, MultiSourceFilmMedia.Width, MultiSourceFilmMedia.Height, "h264", "aac");
        return BuildArtifact(shots, offeredIds: [.. shots.Select(s => s.Id)], durationSec: seconds, fpsNum: fpsNum) with
        {
            Media = media,
            Sources = [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: MultiSourceFilmFile)]
        };
    }

    [Fact]
    public async Task A_source_that_runs_past_its_last_whole_frame_resolves_143_frames_and_writes_its_cut()
    {
        VideoAnalysisArtifact artifact = FrameOverrunArtifact([("s0", 0.0, 5.97)], 5.97);

        ResolveCutResolved resolve = await ResolveCutResolveAsync(FrameOverrunDecision, artifact);

        resolve.Result.Status.Should().Be(StepStatus.Completed, resolve.Result.ErrorDetails ?? resolve.Result.Output);
        resolve.Actions.Should().Contain(a => a.Kind == TimelineActionKind.KeepSpans);
        JsonNode.Parse(resolve.Result.Output)!.AsObject().ContainsKey("timelineDrops").Should().BeFalse("nothing of the cut was dropped");
        AnchorResolvedSpan span = resolve.Spans.Should().ContainSingle().Subject;
        span.SourceStartSec.Should().Be(0.0);
        span.SourceEndSec.Should().BeApproximately(
            143 / 24.0, 1e-9,
            "frame 143 is the last whole frame a 5.97 s 24 fps source has; frame 144 would claim a frame the file does not have");
    }

    [Fact]
    public async Task A_span_that_ends_inside_the_source_keeps_its_own_whole_frame()
    {
        VideoAnalysisArtifact artifact = FrameOverrunArtifact([("s0", 0.0, 5.0), ("s1", 5.0, 5.97)], 5.97);

        ResolveCutResolved resolve = await ResolveCutResolveAsync(FrameOverrunDecision, artifact);

        resolve.Result.Status.Should().Be(StepStatus.Completed, resolve.Result.ErrorDetails ?? resolve.Result.Output);
        resolve.Spans.Should().ContainSingle().Which.SourceEndSec.Should().Be(5.0);
    }

    [Fact]
    public async Task A_source_that_is_an_exact_number_of_frames_resolves_the_same_frames_as_before()
    {
        VideoAnalysisArtifact artifact = FrameOverrunArtifact([("s0", 0.0, 6.0)], 6.0);

        ResolveCutResolved resolve = await ResolveCutResolveAsync(FrameOverrunDecision, artifact);

        resolve.Result.Status.Should().Be(StepStatus.Completed, resolve.Result.ErrorDetails ?? resolve.Result.Output);
        resolve.Spans.Should().ContainSingle().Which.SourceEndSec.Should().Be(6.0);
    }

    [FfmpegToolsFact]
    public async Task The_authored_plan_stops_on_the_sources_last_whole_frame_too()
    {
        VideoAnalysisArtifact artifact = FrameOverrunArtifact([("s0", 0.0, 5.97)], 5.97);

        PlanToRenderRun run = await ResolveCutPlanAsync(artifact, FrameOverrunDecision);

        IReadOnlyList<AnchorResolvedSpan> planned = ResolveCutPlanned(run);
        planned.Should().ContainSingle().Which.SourceEndSec.Should().BeApproximately(143 / 24.0, 1e-9);
    }
}

#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The compile itself, on the new engine, with two decision keeps the compile coalesces into one span and a blend into the next: the run timeline it
/// commits holds one clip per resolved span and the seam on the edge of the two adjacent clips, and a fold from the stored artifact plus the compile's
/// stored output (a resume, a change, a replay) gives the same document. Taking the kept spans out of the compile's own fold or out of the refold
/// is seen: the first fails the step, the second leaves the cut unplaced.
/// </summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class VideoCompileResolvedSpansShadowTests
{
    private static readonly Guid SourceFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");

    private static VideoAnalysisArtifact Artifact() => ReelCompileFixture.ShotsArtifact(5, 5, 5, 5) with
    {
        Sources = [new VideoAnalysisSourceInfo(0, "k", new VideoAnalysisMedia(20, 30, 1, 1920, 1080, "h264", "aac"), ProjectFileId: SourceFile)]
    };

    private static string Decision() => JsonSerializer.Serialize(new
    {
        keep = new object[]
        {
            new { fromId = "s0", toId = "s0", reason = "a" },
            new { fromId = "s1", toId = "s1", reason = "b", transition = "Fade", transitionSpeed = "Normal" },
            new { fromId = "s3", toId = "s3", reason = "c", transition = "Fade", transitionSpeed = "Normal" }
        },
        editRationale = "test",
        suggestedTitle = "Test"
    });

    private static async Task<(StepExecutionResult Result, VideoCompileMediaOverlayShadowTests.FoldingWriter Writer, ReelCompileFixture Fixture)> RunAsync(bool shadowOnly = true)
    {
        ShadowAnchorsRegistry registry = new();
        VideoCompileMediaOverlayShadowTests.FoldingWriter writer = new(registry);
        ReelCompileFixture fixture = new(Artifact()) { TimelineWriter = writer, AnchorsRegistry = registry };
        fixture.OtherSteps.Add(new WorkflowStep
        {
            Id = Guid.NewGuid(),
            StepOrder = 9,
            StepType = StepType.TimelineRender,
            TimelineRenderConfigJson = $"{{\"{RunTimelineConfigKeys.UseRunTimeline}\":true}}"
        });
        fixture.Config = c => c with
        {
            PrePaddingMs = 0,
            PostPaddingMs = 0,
            ShadowTimeline = true,
            ShadowOnly = shadowOnly,
            TransitionPolicy = VideoTransitionPolicy.Editor
        };
        StepExecutionResult result = await fixture.RunAsync(Decision());
        return (result, writer, fixture);
    }

    private static string Json(EditTimeline document) => JsonSerializer.Serialize(document, EditTimelineJson.Options);

    private static TimelineFoldResult Refold(VideoCompileMediaOverlayShadowTests.FoldingWriter writer, FootageAnchors anchors)
    {
        EditTimeline seed = JsonSerializer.Deserialize<EditTimeline>(writer.SeedJson!, EditTimelineJson.Options)!;
        TimelineBatch batch = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, null, null, null, null, TimelineBatchMode.Replace, 0, 1, 1, 0, writer.Actions);
        return new TimelineFold(new TimelinePrimitives(), anchors).Fold(seed, [batch]);
    }

    private static FootageAnchors Stored(JsonObject output, bool keepSpans = true)
    {
        string json = output.ToJsonString();
        FootageAnchors stored = new(Artifact());
        FootageAnchorsPart.ApplyKept(stored, null, null, RunTimelineProgramPlan.Read(json), null, keepSpans ? RunTimelineResolvedSpans.Read(json) : null);
        return stored;
    }

    [Fact]
    public async Task The_compiles_own_timeline_holds_one_clip_per_resolved_span_with_the_blend_on_the_edge_of_the_two_clips_and_a_refold_matches()
    {
        (StepExecutionResult result, VideoCompileMediaOverlayShadowTests.FoldingWriter writer, ReelCompileFixture fixture) = await RunAsync();

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        writer.Folded.Should().NotBeNull("the compile committed its run timeline");
        Track video = writer.Folded!.Tracks.Single(t => t.Kind == TrackKind.Video);
        MediaClip[] clips = [.. video.Items.OfType<MediaClip>().OrderBy(c => c.RecordIn)];
        clips.Should().HaveCount(2, "the compile resolved two spans: s0 and s1 coalesced, then s3");
        video.Items.OfType<Transition>().Should().ContainSingle("the one blend of the compile");
        writer.Actions.Where(a => a.Kind == TimelineActionKind.KeepSpans).Select(a => a.Ids[0]).Should().Equal("rs0", "rs1");

        JsonObject output = fixture.Output!;
        IReadOnlyList<AnchorResolvedSpan>? kept = RunTimelineResolvedSpans.Read(output.ToJsonString());
        kept.Should().NotBeNull("the compile keeps its resolved spans in its output");
        kept!.Select(s => (s.Id, s.Kind, s.SourceStartSec, s.SourceEndSec)).Should().Equal(("rs0", "footage", 0.0, 10.0), ("rs1", "footage", 15.0, 20.0));
        kept[0].OriginIds.Should().Equal("s0", "s1");

        TimelineFoldResult refold = Refold(writer, Stored(output));
        refold.Dropped.Should().BeEmpty();
        Json(refold.Document).Should().Be(Json(writer.Folded));
    }

    [Fact]
    public async Task A_refold_without_the_kept_spans_cannot_place_the_cut_and_says_so()
    {
        (_, VideoCompileMediaOverlayShadowTests.FoldingWriter writer, ReelCompileFixture fixture) = await RunAsync();

        TimelineFoldResult refold = Refold(writer, Stored(fixture.Output!, keepSpans: false));
        refold.Dropped.Should().NotBeEmpty("the spans the cut is laid from are not handed over");
        refold.Dropped.Select(d => d.Reason).Should().OnlyContain(r => r == TimelineDropReason.AnchorCutAway);
    }

    [Fact]
    public async Task A_compile_that_is_not_on_the_new_engine_keeps_no_spans_and_lays_the_decisions_own_keeps()
    {
        (StepExecutionResult result, VideoCompileMediaOverlayShadowTests.FoldingWriter writer, ReelCompileFixture fixture) = await RunAsync(shadowOnly: false);

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        fixture.Output!.ContainsKey(RunTimelineResolvedSpans.Member).Should().BeFalse();
        writer.Actions.Where(a => a.Kind == TimelineActionKind.KeepSpans).Select(a => a.Ids[0]).Should().Equal("s0", "s1", "s3");
    }
}

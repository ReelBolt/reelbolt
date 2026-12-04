#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.Caching;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The compile itself, run on the new engine with pictures and videos over the film: the run timeline it commits holds a clip for each
/// overlay (none dropped, so the step does not fail), and a fold from the stored artifact plus the compile's stored output (a resume, a
/// change request, a replay) gives the same document as the compile's own in-memory fold.
/// </summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class VideoCompileMediaOverlayShadowTests
{
    private static readonly Guid ProjectId = VideoCompileReelFeatureTests.ProjectId;
    private static readonly Guid SourceFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");

    /// <summary>A writer that folds the committed actions over the seed with the compile's registered anchors, as the stored fold does.</summary>
    internal sealed class FoldingWriter(ShadowAnchorsRegistry registry) : IRunTimelineWriter
    {
        public string? SeedJson { get; private set; }
        public List<TimelineAction> Actions { get; } = [];
        public EditTimeline? Folded { get; private set; }

        public Task<RunTimelineHead?> EnsureAsync(Guid executionId, string seedDocumentJson, CancellationToken ct)
        {
            SeedJson = seedDocumentJson;
            return Task.FromResult<RunTimelineHead?>(new RunTimelineHead(executionId, ProjectId, 0, 1, seedDocumentJson));
        }

        Task<RunTimelineHead> IRunTimelineWriter.EnsureAsync(Guid executionId, string seedDocumentJson, CancellationToken ct)
        {
            SeedJson = seedDocumentJson;
            return Task.FromResult(new RunTimelineHead(executionId, ProjectId, 0, 1, seedDocumentJson));
        }

        public Task<TimelineCommitResult> CommitAsync(TimelineCommitRequest request, CancellationToken ct)
        {
            Actions.AddRange(request.Actions);
            EditTimeline seed = JsonSerializer.Deserialize<EditTimeline>(SeedJson!, EditTimelineJson.Options)!;
            ITimelineAnchors anchors = registry.Get(request.ExecutionId) ?? new NoTimelineAnchors();
            TimelineBatch batch = new(Guid.NewGuid(), request.ExecutionId, request.StepResultId, null, null, null, null, null,
                TimelineBatchMode.Replace, 0, 1, 1, 0, request.Actions);
            TimelineFoldResult folded = new TimelineFold(new TimelinePrimitives(), anchors).Fold(seed, [batch]);
            Folded = folded.Document;
            return Task.FromResult(new TimelineCommitResult(true, TimelineItemKeys.KeysFor(request.Actions), folded.Dropped, 1));
        }

        public Task<TimelineSupersedeResult> SupersedeAsync(Guid executionId, Guid stepResultId, CancellationToken ct) =>
            Task.FromResult(new TimelineSupersedeResult(TimelineSupersedeOutcome.NothingToSupersede, 0, 0));
    }

    private static ProjectWorkspaceFile ProjectFile(Guid id, string name, string mime) => new(
        id, ProjectId, name, null, "userFiles",
        $"projects/{ProjectId}/userFiles/{id:D}{Path.GetExtension(name)}", mime, 1024, DateTime.UnixEpoch, null);

    private static VideoMediaOverlay Configured(Guid fileId, MediaOverlayForm form, double start, double end, MediaOverlayAnchor anchor = MediaOverlayAnchor.BottomRight,
        MediaOverlayBorder border = MediaOverlayBorder.None, MediaOverlayCardAudio cardAudio = MediaOverlayCardAudio.Keep) => new(
        new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: fileId), Form: form, Anchor: anchor, Size: MediaOverlaySize.Medium,
        Border: border, StartSec: start, EndSec: end, CardAudio: cardAudio);

    private static VideoAnalysisArtifact Artifact() => ReelCompileFixture.SingleSourceArtifact(10.0) with
    {
        Sources = [new VideoAnalysisSourceInfo(0, "k", new VideoAnalysisMedia(10, 30, 1, 1920, 1080, "h264", "aac"), ProjectFileId: SourceFile)]
    };

    private static string Json(EditTimeline document) => JsonSerializer.Serialize(document, EditTimelineJson.Options);

    private static async Task<(StepExecutionResult Result, FoldingWriter Writer, ReelCompileFixture Fixture)> RunAsync(Func<VideoCompileStepConfig, VideoCompileStepConfig> config, bool still, params Guid[] files)
    {
        ShadowAnchorsRegistry registry = new();
        FoldingWriter writer = new(registry);
        ReelCompileFixture fixture = new(Artifact()) { TimelineWriter = writer, AnchorsRegistry = registry };
        foreach (Guid file in files) fixture.ProjectFiles.Add(ProjectFile(file, still ? "picture.png" : "clip.mp4", still ? "image/png" : "video/mp4"));
        fixture.OtherSteps.Add(new WorkflowStep
        {
            Id = Guid.NewGuid(),
            StepOrder = 9,
            StepType = StepType.TimelineRender,
            TimelineRenderConfigJson = $"{{\"{RunTimelineConfigKeys.UseRunTimeline}\":true}}"
        });
        fixture.ProbeHook = path => Path.GetFileName(path).StartsWith("media-overlay-", StringComparison.Ordinal) ? (still ? new MediaProbeResult(0, 0, 0, 800, 450, "png", null, null) : new MediaProbeResult(10, 30, 1, 800, 450, "h264", null, null)) : null;
        fixture.Config = c => config(c with { PrePaddingMs = 0, PostPaddingMs = 0, ShadowTimeline = true, ShadowOnly = true });
        StepExecutionResult result = await fixture.RunAsync(ReelCompileFixture.DecisionJson("s0"));
        return (result, writer, fixture);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_engine_compile_with_a_card_and_an_inset_puts_both_on_the_run_timeline_and_a_refold_matches(bool still)
    {
        Guid cardFile = Guid.NewGuid(), insetFile = Guid.NewGuid();
        (StepExecutionResult result, FoldingWriter writer, ReelCompileFixture fixture) = await RunAsync(c => c with
        {
            MediaOverlays =
            [
                Configured(cardFile, MediaOverlayForm.Card, 1, 3, cardAudio: MediaOverlayCardAudio.Mute),
                Configured(insetFile, MediaOverlayForm.PictureInPicture, 4, 8, MediaOverlayAnchor.TopLeft, MediaOverlayBorder.Light)
            ]
        }, still, cardFile, insetFile);

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        writer.Folded.Should().NotBeNull("the compile committed its run timeline");
        MediaClip[] clips = [.. writer.Folded!.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Where(c => c.Overlay is not null).OrderBy(c => c.RecordIn)];
        clips.Select(c => c.Overlay!.Form).Should().Equal("card", "pictureInPicture");
        clips[0].AssetRef.ProjectFileId.Should().Be(cardFile);
        clips[1].AssetRef.ProjectFileId.Should().Be(insetFile);
        (clips[0].RecordIn, clips[0].RecordOut).Should().Be((30L, 90L));
        (clips[1].RecordIn, clips[1].RecordOut).Should().Be((120L, 240L));
        clips[1].Border.Should().NotBeNull("the inset's border is carried");
        clips[1].Overlay!.SafeMargin.Should().Be(0.04);
        clips.Select(c => c.Hold).Should().AllBeEquivalentTo(still);

        // The stored refold: only the stored artifact and the compile's own stored output.
        JsonObject output = fixture.Output!;
        output[RunTimelineMediaOverlays.Member].Should().NotBeNull();
        RunTimelineMediaOverlays.IsMissing(output.ToJsonString()).Should().BeFalse();
        FootageAnchors stored = new(Artifact());
        FootageAnchorsPart.ApplyKept(stored, null, RunTimelineMediaOverlays.Read(output.ToJsonString()), null, null, RunTimelineResolvedSpans.Read(output.ToJsonString()));
        EditTimeline seed = JsonSerializer.Deserialize<EditTimeline>(writer.SeedJson!, EditTimelineJson.Options)!;
        TimelineBatch batch = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, null, null, null, null, TimelineBatchMode.Replace, 0, 1, 1, 0, writer.Actions);
        TimelineFoldResult refold = new TimelineFold(new TimelinePrimitives(), stored).Fold(seed, [batch]);
        refold.Dropped.Should().BeEmpty();
        Json(refold.Document).Should().Be(Json(writer.Folded));
    }

    [Fact]
    public async Task A_compile_that_is_not_on_the_new_engine_writes_nothing_new_to_its_output()
    {
        Guid file = Guid.NewGuid();
        ReelCompileFixture fixture = new(Artifact());
        fixture.ProjectFiles.Add(ProjectFile(file, "picture.png", "image/png"));
        fixture.ProbeHook = path => Path.GetFileName(path).StartsWith("media-overlay-", StringComparison.Ordinal) ? new MediaProbeResult(0, 0, 0, 800, 450, "png", null, null) : null;
        fixture.Config = c => c with { PrePaddingMs = 0, PostPaddingMs = 0, MediaOverlays = [Configured(file, MediaOverlayForm.Card, 1, 3)] };
        StepExecutionResult result = await fixture.RunAsync(ReelCompileFixture.DecisionJson("s0"));
        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        fixture.Output!.ContainsKey(RunTimelineMediaOverlays.Member).Should().BeFalse("only a timeline-edition compile keeps the placements");
    }
}

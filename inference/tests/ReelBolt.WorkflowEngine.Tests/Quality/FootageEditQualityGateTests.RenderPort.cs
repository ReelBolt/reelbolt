#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.VideoEvents;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Tests.Quality;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The footage-edit quality gate scored on what the plan commits and the render plays: the kept source spans are the run timeline's
/// picture clips and the sound-effect cues are its Sfx clips, both rendered through <see cref="PlanToRenderHarness"/>.
/// </summary>
public partial class RunTimelinePlannerTests
{
    private static VideoAnalysisArtifact GateRenderArtifact(SyntheticTalkingHead head, bool offerEvents)
    {
        VideoAnalysisArtifact artifact = WithSfxCandidates(BuildTalkingHeadArtifact(head)) with
        {
            Sources = [new VideoAnalysisSourceInfo(0, "k", new VideoAnalysisMedia(head.DurationSec, 30, 1, 1920, 1080, "h264", "aac"), ProjectFileId: Guid.NewGuid())],
            Events = head.Events,
            SfxEventsOnly = true
        };
        if (offerEvents)
            artifact = artifact with { OfferedEventIds = GateOfferedEvents(head).Select(e => e.Id).ToList() };
        return artifact;
    }

    private static double FramesPerSecond(EditTimeline document) => (double)document.Settings.Rate.Num / document.Settings.Rate.Den;

    private static List<(double Start, double End)> RenderedSourceSpans(EditTimeline document)
    {
        double fps = FramesPerSecond(document);
        Track picture = document.Tracks.First(t => t.Kind == TrackKind.Video);
        return [.. picture.Items.OfType<MediaClip>().OrderBy(c => c.RecordIn)
            .Select(c => (c.SourceIn / fps, (c.SourceIn + (c.RecordOut - c.RecordIn) * c.PlaybackRate) / fps))];
    }

    private static List<double> RenderedSfxCueSecs(EditTimeline document)
    {
        double fps = FramesPerSecond(document);
        return [.. document.Tracks.Where(t => t.Kind == TrackKind.Audio && t.Name.StartsWith("Sfx", StringComparison.Ordinal))
            .SelectMany(t => t.Items.OfType<MediaClip>()).Select(c => c.RecordIn / fps).OrderBy(s => s)];
    }

    private static void StoreSfxClipInTheProject(StepExecutionContext context, Mock<IProjectFileWorkspace> workspace)
    {
        Guid projectId = context.Execution.ProjectId;
        string projectKey = $"projects/{projectId:D}/userFiles/whoosh.wav";
        IProjectFileWorkspace fixture = workspace.Object;
        workspace.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), projectKey, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((Guid project, string _, string destination, CancellationToken ct) => fixture.DownloadStorageKeyToFileAsync(project, SfxClipStorageKey, destination, ct));
        workspace.Setup(w => w.ListFilesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProjectWorkspaceFile> { new(SfxProjectFileId, projectId, "whoosh.wav", null, "userFiles", projectKey, "audio/wav", 2048, DateTime.UtcNow, null) });
    }

    private static async Task<PlanToRenderRun> RenderCompilePlanAsync(
        VideoAnalysisArtifact artifact, StepExecutionContext context, Mock<IProjectFileWorkspace> workspace)
    {
        using PlanToRenderHarness harness = new();
        return await harness.RunAsync(artifact, context, workspace, scopes => CreateExecutor(workspace, scopeFactory: scopes));
    }

    private static void ShouldHaveRendered(PlanToRenderRun run)
    {
        run.Plan.Status.Should().Be(StepStatus.Completed, (run.Plan.ErrorDetails ?? run.Plan.Output) + " " + run.Diagnostics);
        run.Document.Should().NotBeNull(run.Diagnostics);
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
    }

    [Fact]
    public async Task Gate_keep_everything_plan_drops_almost_no_speech_and_cuts_no_word_on_the_render()
    {
        // Given a decision keeping every shot, cuts snapped to speech
        var head = new SyntheticTalkingHead();
        string everything = BuildDecisionJson(("s0", $"s{SyntheticTalkingHead.ShotCount - 1}", "keep"));
        VideoAnalysisArtifact artifact = GateRenderArtifact(head, offerEvents: true);
        StepExecutionContext context = CreateContext(artifact, everything, out Mock<IProjectFileWorkspace> workspace,
            configOverride: c => c with { SnapCutsToSpeech = true, PrePaddingMs = 0, PostPaddingMs = 0 });

        // When it is planned and rendered
        PlanToRenderRun run = await RenderCompilePlanAsync(artifact, context, workspace);

        // Then the rendered spans drop almost no speech and cut no word
        ShouldHaveRendered(run);
        List<(double Start, double End)> spans = RenderedSourceSpans(run.Document!);
        List<(double, double)> words = [.. head.Words.Select(w => (w.Start, w.End))];
        FootageEditQuality.DroppedSpeechPct(spans, words).Should().BeLessThan(GateKeepEverythingDroppedSpeechMaxPct);
        JsonNode.Parse(run.Plan.Output)!["speechCoverage"]!["droppedSpeechPct"]!.GetValue<double>().Should().BeLessThan(GateKeepEverythingDroppedSpeechMaxPct);
        FootageEditQuality.CutsInsideWords(spans, words).Should().Be(0);
    }

    [Fact]
    public async Task Gate_ten_range_plan_with_event_anchored_cues_scores_clean_on_the_render()
    {
        // Given cues on every worthy event
        var head = new SyntheticTalkingHead();
        VideoAnalysisArtifact artifact = GateRenderArtifact(head, offerEvents: true);
        string[] anchors = head.WorthyEventIds.ToArray();
        string sfxPlanJson = BuildSfxPlanJson(anchors.Select(a => ("x0", a, "OnCut", "Normal")).ToArray());
        StepExecutionContext context = CreateSfxContext(
            artifact, BuildTalkingHeadDecision(head), sfxPlanJson, out Mock<IProjectFileWorkspace> workspace,
            configOverride: c => c with { SnapCutsToSpeech = true, PrePaddingMs = 0, PostPaddingMs = 0 });

        StoreSfxClipInTheProject(context, workspace);

        // When it is planned and rendered
        PlanToRenderRun run = await RenderCompilePlanAsync(artifact, context, workspace);

        // Then the cues land on their events
        ShouldHaveRendered(run);
        JsonObject output = JsonNode.Parse(run.Plan.Output)!.AsObject();
        List<(double Start, double End)> spans = RenderedSourceSpans(run.Document!);
        List<(double, double)> words = [.. head.Words.Select(w => (w.Start, w.End))];
        List<double> cues = RenderedSfxCueSecs(run.Document!);
        List<double> eventOutputSecs = [.. anchors.Select(a => SourceToOutput(head.Events.First(e => e.Id == a).ContentSec, spans))];
        cues.Count.Should().Be(anchors.Length, run.Diagnostics);
        FootageEditQuality.CutsInsideWords(spans, words).Should().Be(0, string.Join(" ", spans.SelectMany(s => new[] { s.Start, s.End }).SelectMany(e => words.Where(w => w.Item1 + 0.001 < e && e < w.Item2 - 0.001).Select(w => $"{e:0.0000} in [{w.Item1}-{w.Item2}]"))) + " planSays " + output["speechSafeCuts"]?.ToJsonString());
        output["speechSafeCuts"]!["cutsInsideWords"]!.GetValue<int>().Should().Be(0);
        FootageEditQuality.SfxOnEventPrecision(cues, eventOutputSecs).Should().Be(1.0);
        FootageEditQuality.SfxOverSpeechCount(
            [.. cues.Select(c => OutputToSource(c, spans))],
            [.. head.Words.Select(w => new VideoAnalysisSegment(w.Id, null, w.Start, w.End, "w"))]).Should().Be(0);
        output["speechCoverage"]!["sfx"]!["overSpeech"]!.GetValue<int>().Should().Be(0);
        output["speechCoverage"]!["sfx"]!["onEvent"]!.GetValue<int>().Should().Be(anchors.Length);
        output["speechCoverage"]!["droppedSpeechPct"]!.GetValue<double>().Should().BeApproximately(FootageEditQuality.DroppedSpeechPct(spans, words), 2.0);
        output["speechCoverage"]!["lastSpeechSourceSec"]!.GetValue<double>().Should().BeGreaterThan(head.DurationSec * 0.9);
    }

    [Fact]
    public async Task Gate_compile_rejects_an_event_id_that_does_not_exist_in_the_artifact_on_the_render()
    {
        // Given a cue on an unknown event id
        var head = new SyntheticTalkingHead();
        VideoAnalysisArtifact artifact = GateRenderArtifact(head, offerEvents: true);
        artifact = artifact with { OfferedEventIds = artifact.OfferedEventIds!.Append("e9999").ToList() };
        StepExecutionContext context = CreateSfxContext(
            artifact, BuildTalkingHeadDecision(head), BuildSfxPlanJson(("x0", "e9999", "OnCut", "Normal")), out Mock<IProjectFileWorkspace> workspace,
            configOverride: c => c with { PrePaddingMs = 0, PostPaddingMs = 0 });

        StoreSfxClipInTheProject(context, workspace);

        // When it is planned and rendered
        PlanToRenderRun run = await RenderCompilePlanAsync(artifact, context, workspace);

        // Then the film renders with no sound effect
        ShouldHaveRendered(run);
        RenderedSfxCueSecs(run.Document!).Should().BeEmpty();
    }

    [Fact]
    public async Task Gate_a_keep_span_naming_a_missing_id_still_fails_unknown_id_on_the_render()
    {
        // Given a keep span ending on a shot id that does not exist
        var head = new SyntheticTalkingHead();
        VideoAnalysisArtifact artifact = GateRenderArtifact(head, offerEvents: true);
        StepExecutionContext context = CreateContext(artifact, BuildDecisionJson(("s1", "s99999", "keep")), out Mock<IProjectFileWorkspace> workspace);

        // When it is planned
        PlanToRenderRun run = await RenderCompilePlanAsync(artifact, context, workspace);

        // Then the plan fails with UNKNOWN_ID and nothing renders
        run.Plan.Status.Should().Be(StepStatus.Failed);
        ErrorCode(run.Plan).Should().Be("UNKNOWN_ID");
        run.Render.Should().BeNull();
    }
}

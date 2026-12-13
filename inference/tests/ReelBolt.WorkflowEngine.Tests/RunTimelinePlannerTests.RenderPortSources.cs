#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Services.Storage;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    [Fact]
    public async Task Render_port_cut_rationales_follow_each_cuts_own_keep_span_through_padding_and_coalescing()
    {
        // Given four kept spans where the first two coalesce under padding and the third is shorter than MinSegmentMs
        VideoAnalysisArtifact artifact = BuildArtifact(
            shots: [("s0", 0.0, 1.0), ("s1", 1.5, 9.0), ("s2", 20.0, 21.0), ("s3", 40.0, 50.0)], offeredIds: ["s0", "s1", "s2", "s3"]);
        string decisionJson = BuildDecisionJson(("s0", "s0", "OPENING-REASON"), ("s1", "s1", "COALESCED-SECOND-REASON"), ("s2", "s2", "DROPPED-REASON"), ("s3", "s3", "PAYOFF-REASON"));

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await PlanAndRenderPortAsync(artifact, decisionJson, cfg => cfg with { PrePaddingMs = 500, PostPaddingMs = 0, MinSegmentMs = 5000 });

        // Then each rendered clip carries the reason of its own keep span: the first origin's for the coalesced cut, never the dropped span's
        AssertRendered(run);
        var clips = VideoClips(run);
        clips.Should().HaveCount(2);
        clips[0].Intent!.Text.Should().Be("OPENING-REASON");
        clips[1].Intent!.Text.Should().Be("PAYOFF-REASON");
        clips[1].Intent!.Text.Should().NotBe("COALESCED-SECOND-REASON");
        JsonSerializer.Serialize(run.Document).Should().NotContain("DROPPED-REASON");
    }

    [Fact]
    public async Task Render_port_fifty_segments_at_a_non_integer_frame_rate_render_frame_exact_clips()
    {
        // Given fifty 1 s shots two seconds apart at 30000/1001 fps, all kept with no padding
        var shots = Enumerable.Range(0, 50).Select(i => ($"s{i}", 3.0 * i, 3.0 * i + 1.0)).ToArray();
        VideoAnalysisArtifact artifact = BuildArtifact(
            durationSec: 3.0 * shots.Length + 2.0, shots: shots, offeredIds: shots.Select(s => s.Item1).ToArray(), fpsNum: 30000, fpsDen: 1001);

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await PlanAndRenderPortAsync(
            artifact, BuildDecisionJson(shots.Select(s => (s.Item1, s.Item1, "keep")).ToArray()), cfg => cfg with { PrePaddingMs = 0, PostPaddingMs = 0, MinSegmentMs = 0 });

        // Then the render completes with fifty clips of 30 frames each and no clip overlaps the next
        AssertRendered(run);
        var clips = VideoClips(run);
        clips.Should().HaveCount(50);
        clips.Select(c => c.RecordOut - c.RecordIn).Should().AllSatisfy(len => len.Should().BeInRange(29, 31));
        for (int i = 1; i < clips.Count; i++) clips[i].RecordIn.Should().BeGreaterThanOrEqualTo(clips[i - 1].RecordOut);
    }

    [Fact]
    public async Task Render_port_explicit_step_order_decision_reference_resolves_to_the_latest_entry_when_history_has_a_duplicate_StepOrder()
    {
        // Given a history holding a stale iteration-1 decision at StepOrder 2 followed by the fresh iteration-2 one, and a config naming step 2
        VideoAnalysisArtifact artifact = WithSourceFile(BuildArtifact(shots: [("s0", 0.0, 10.0), ("s1", 10.0, 20.0)], offeredIds: ["s0", "s1"]));
        string staleDecisionJson = BuildDecisionJson(("s0", "s0", "stale iteration 1 decision"));
        string freshDecisionJson = BuildDecisionJson(("s0", "s1", "fresh iteration 2 decision"));
        StepExecutionContext context = CreateContext(
            artifact, freshDecisionJson, out Mock<IProjectFileWorkspace> workspace,
            cfg => cfg with { Decision = new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2), PrePaddingMs = 0, PostPaddingMs = 0 });
        List<StepOutputHistoryEntry> history = (List<StepOutputHistoryEntry>)context.StepOutputHistory;
        history.Insert(history.FindIndex(h => h.StepOrder == 2), new StepOutputHistoryEntry(2, "StoryEditor", staleDecisionJson, OutputStorageKey: null, ArtifactStorageKey: null));

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderPortAsync(artifact, context, workspace);

        // Then the render plays the fresh decision's single span [0,20), never the stale [0,10)
        AssertRendered(run);
        var clips = VideoClips(run);
        clips.Should().HaveCount(1);
        (clips[0].RecordOut - clips[0].RecordIn).Should().Be(600);
    }

    [Fact]
    public async Task Render_port_a_ProjectFile_source_resolves_with_no_prior_step_output_at_all()
    {
        // Given an analysis whose source is a project file and a history in which no step produced an output file
        VideoAnalysisArtifact artifact = WithSourceFile(BuildArtifact(shots: [("s0", 0.0, 10.0), ("s1", 10.0, 20.0)], offeredIds: ["s0", "s1"]));
        StepExecutionContext context = CreateContext(artifact, BuildDecisionJson(("s0", "s1", "keep the whole thing")), out Mock<IProjectFileWorkspace> workspace);
        Guid fileId = artifact.Sources![0].ProjectFileId!.Value;
        WorkflowStep analyze = context.AllSteps.First(s => s.StepType == StepType.VideoAnalyze);
        analyze.VideoAnalyzeConfigJson = JsonSerializer.Serialize(
            new VideoAnalyzeStepConfig(Version: 1, Source: new VideoSourceRef(VideoSourceKind.ProjectFile, ProjectFileId: fileId)), ConfigOptions());
        List<StepOutputHistoryEntry> history = (List<StepOutputHistoryEntry>)context.StepOutputHistory;
        history[0] = history[0] with { OutputStorageKey = null };

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderPortAsync(artifact, context, workspace);

        // Then the plan and the render complete on the project file alone
        AssertRendered(run);
        VideoClips(run).Should().ContainSingle();
    }
}

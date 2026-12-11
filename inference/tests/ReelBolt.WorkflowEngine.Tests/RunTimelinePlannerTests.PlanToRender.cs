#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Services.Storage;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    private static async Task<PlanToRenderRun> PlanAndRenderAsync(
        VideoAnalysisArtifact artifact, string decisionJson, Func<RunTimelineStepConfig, RunTimelineStepConfig>? configOverride = null)
    {
        artifact = WithSourceFile(artifact);
        StepExecutionContext context = CreateContext(artifact, decisionJson, out Mock<IProjectFileWorkspace> workspace, configOverride);
        return await RenderPlanAsync(artifact, context, workspace);
    }

    private static VideoAnalysisArtifact WithSourceFile(VideoAnalysisArtifact artifact) =>
        artifact.Sources is { Count: > 0 }
            ? artifact
            : artifact with { Sources = [new VideoAnalysisSourceInfo(0, "k", artifact.Media, ProjectFileId: Guid.NewGuid())] };

    private static async Task<PlanToRenderRun> RenderPlanAsync(
        VideoAnalysisArtifact artifact, StepExecutionContext context, Mock<IProjectFileWorkspace> workspace)
    {
        using PlanToRenderHarness harness = new();
        return await harness.RunAsync(artifact, context, workspace, scopes => CreateExecutor(workspace, scopeFactory: scopes));
    }

    [Fact]
    public async Task Plan_to_render_two_kept_shots_render_as_two_trims_of_the_source_joined_in_order()
    {
        // Given two shots with a gap between them, both kept
        VideoAnalysisArtifact artifact = BuildArtifact(shots: [("s0", 0.0, 4.0), ("s1", 6.0, 10.0)], offeredIds: ["s0", "s1"]);

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await PlanAndRenderAsync(
            artifact, BuildDecisionJson(("s0", "s0", "keep"), ("s1", "s1", "keep")),
            cfg => cfg with { PrePaddingMs = 0, PostPaddingMs = 0 });

        // Then the render completes and its graph trims both spans
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + " " + run.Diagnostics);
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
        run.FilterGraph.Should().Contain("trim");
    }

    [Fact]
    public async Task Plan_to_render_three_shots_with_the_middle_one_dropped_render_the_outer_two()
    {
        // Given three shots, the middle one not kept
        VideoAnalysisArtifact artifact = BuildArtifact(shots: [("s0", 0.0, 3.0), ("s1", 3.0, 6.0), ("s2", 6.0, 10.0)], offeredIds: ["s0", "s1", "s2"]);

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await PlanAndRenderAsync(
            artifact, BuildDecisionJson(("s0", "s0", "keep"), ("s2", "s2", "keep")),
            cfg => cfg with { PrePaddingMs = 0, PostPaddingMs = 0 });

        // Then the render completes with two trims
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + " " + run.Diagnostics);
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
        run.FilterGraph.Split("trim=").Length.Should().BeGreaterThanOrEqualTo(3);
    }

    [Fact]
    public async Task Plan_to_render_a_keep_with_padding_renders()
    {
        // Given two shots with a gap, kept with padding either side
        VideoAnalysisArtifact artifact = BuildArtifact(shots: [("s0", 1.0, 4.0), ("s1", 6.0, 9.0)], offeredIds: ["s0", "s1"], durationSec: 10.0);

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await PlanAndRenderAsync(
            artifact, BuildDecisionJson(("s0", "s0", "keep"), ("s1", "s1", "keep")),
            cfg => cfg with { PrePaddingMs = 250, PostPaddingMs = 250 });

        // Then the render completes
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + " " + run.Diagnostics);
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
        run.FilterGraph.Should().Contain("trim");
    }

    [Fact]
    public async Task Plan_to_render_a_keep_with_music_on_the_kept_footage_renders()
    {
        // Given two kept shots and a music bed
        VideoAnalysisArtifact artifact = WithSourceFile(BuildArtifact(shots: [("s0", 0.0, 4.0), ("s1", 6.0, 10.0)], offeredIds: ["s0", "s1"]));
        StepExecutionContext context = CreateMusicContext(
            artifact, BuildDecisionJson(("s0", "s0", "keep"), ("s1", "s1", "keep")), out Mock<IProjectFileWorkspace> workspace,
            cfg => cfg with { PrePaddingMs = 0, PostPaddingMs = 0 });

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderPlanAsync(artifact, context, workspace);

        // Then the plan and the render complete
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + " " + run.Diagnostics);
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
    }

    [Fact]
    public async Task Plan_to_render_a_sound_cue_on_cut_away_footage_is_never_placed()
    {
        // Given a sound cue anchored on a shot the decision does not keep
        VideoAnalysisArtifact artifact = WithSourceFile(WithSfxCandidates(BuildArtifact(
            shots: [("s0", 0.0, 3.0), ("s1", 3.0, 6.0), ("s2", 6.0, 10.0)], offeredIds: ["s0", "s1", "s2"])));
        StepExecutionContext context = CreateSfxContext(
            artifact, BuildDecisionJson(("s0", "s0", "keep"), ("s2", "s2", "keep")),
            BuildSfxPlanJson(("x0", "s1", "OnCut", "Normal")), out Mock<IProjectFileWorkspace> workspace,
            cfg => cfg with { PrePaddingMs = 0, PostPaddingMs = 0 });

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderPlanAsync(artifact, context, workspace);

        // Then the cue is reported as cut away, never moved onto kept footage, and the film still renders
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + " " + run.Diagnostics);
        run.PlanOutput.GetProperty("sfx").GetProperty("appliedCueCount").GetInt32().Should().Be(0);
        run.PlanOutput.GetProperty("sfx").GetProperty("dropped")[0].GetProperty("reason").GetString().Should().Be("anchor_cut_away");
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
    }

    [Fact]
    public async Task Plan_to_render_a_keep_on_footage_the_run_cannot_reach_fails_unplaceable()
    {
        // Given kept shots on a source that names no project file and no step result
        VideoAnalysisArtifact analysed = BuildArtifact(shots: [("s0", 0.0, 4.0), ("s1", 6.0, 10.0)], offeredIds: ["s0", "s1"]);
        VideoAnalysisArtifact artifact = analysed with { Sources = [new VideoAnalysisSourceInfo(0, "k", analysed.Media)] };
        StepExecutionContext context = CreateContext(
            artifact, BuildDecisionJson(("s0", "s0", "keep"), ("s1", "s1", "keep")), out Mock<IProjectFileWorkspace> workspace,
            cfg => cfg with { PrePaddingMs = 0, PostPaddingMs = 0 });

        // When the plan runs on the new engine
        PlanToRenderRun run = await RenderPlanAsync(artifact, context, workspace);

        // Then the commit drops the spans as cut away and the plan fails as an unplaceable part
        run.Plan.Status.Should().Be(StepStatus.Failed, run.Plan.Output + " " + run.Diagnostics);
        run.Plan.Output.Should().Contain("RENDER_PART_UNPLACEABLE");
        run.Diagnostics.Should().Contain("AnchorCutAway");
    }

    public static TheoryData<string> CompletingShapes => ["two_shot", "three_shot_dropped_middle", "padding", "music", "cue_on_cut_shot"];

    private static Task<PlanToRenderRun> RunShapeAsync(string shape)
    {
        Func<RunTimelineStepConfig, RunTimelineStepConfig> noPadding = cfg => cfg with { PrePaddingMs = 0, PostPaddingMs = 0 };
        VideoAnalysisArtifact twoShots = BuildArtifact(shots: [("s0", 0.0, 4.0), ("s1", 6.0, 10.0)], offeredIds: ["s0", "s1"]);
        VideoAnalysisArtifact threeShots = BuildArtifact(shots: [("s0", 0.0, 3.0), ("s1", 3.0, 6.0), ("s2", 6.0, 10.0)], offeredIds: ["s0", "s1", "s2"]);
        string keepBoth = BuildDecisionJson(("s0", "s0", "keep"), ("s1", "s1", "keep"));
        string keepOuter = BuildDecisionJson(("s0", "s0", "keep"), ("s2", "s2", "keep"));
        switch (shape)
        {
            case "two_shot":
                return PlanAndRenderAsync(twoShots, keepBoth, noPadding);
            case "three_shot_dropped_middle":
                return PlanAndRenderAsync(threeShots, keepOuter, noPadding);
            case "padding":
                return PlanAndRenderAsync(
                    BuildArtifact(shots: [("s0", 1.0, 4.0), ("s1", 6.0, 9.0)], offeredIds: ["s0", "s1"], durationSec: 10.0), keepBoth,
                    cfg => cfg with { PrePaddingMs = 250, PostPaddingMs = 250 });
            case "music":
                {
                    VideoAnalysisArtifact artifact = WithSourceFile(twoShots);
                    StepExecutionContext context = CreateMusicContext(artifact, keepBoth, out Mock<IProjectFileWorkspace> workspace, noPadding);
                    return RenderPlanAsync(artifact, context, workspace);
                }
            default:
                {
                    VideoAnalysisArtifact artifact = WithSourceFile(WithSfxCandidates(threeShots));
                    StepExecutionContext context = CreateSfxContext(
                        artifact, keepOuter, BuildSfxPlanJson(("x0", "s1", "OnCut", "Normal")), out Mock<IProjectFileWorkspace> workspace, noPadding);
                    return RenderPlanAsync(artifact, context, workspace);
                }
        }
    }

    [Theory]
    [MemberData(nameof(CompletingShapes))]
    public async Task Plan_to_render_the_stored_run_rebuilds_the_anchors_the_planner_committed_with(string shape)
    {
        // Given a plan that completed and is stored
        PlanToRenderRun run = await RunShapeAsync(shape);
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + " " + run.Diagnostics);

        // When the run's resolver rebuilds its anchors, as every later refold and scoped view does
        // Then they are the same facts the planner committed with
        run.PlannedAnchors.Should().NotBeNull();
        run.StoredAnchors.Should().NotBeNull();
        AnchorFacts(run.StoredAnchors!).Should().Be(AnchorFacts(run.PlannedAnchors!));
    }

    private static string AnchorFacts(ITimelineAnchors anchors)
    {
        IReadOnlyList<AnchorResolvedSpan> spans = anchors.ResolvedSpans ?? [];
        string[] ids = [.. spans.Select(s => s.Id).Concat(["s0", "s1", "s2", "x0", "m0"]).Distinct()];
        var facts = new
        {
            anchors.Settings,
            ResolvedSpans = spans,
            Resolved = ids.ToDictionary(id => id, id => anchors.Resolve(id)),
            Assets = ids.ToDictionary(id => id, id => anchors.Asset(id)),
            Sources = Enumerable.Range(0, 3).Select(anchors.SourceAsset).ToArray(),
            KnownAssets = anchors.KnownAssets.Select(a => System.Text.Json.JsonSerializer.Serialize(a)).Order().ToArray(),
            anchors.ProgramPlan,
            anchors.VoiceMix,
            anchors.SoundMix,
            CaptionLook = anchors.CaptionLook(),
            anchors.RegionEffects,
            anchors.Reframes,
            anchors.CanvasFit,
            anchors.SilenceMuteWindows
        };
        return System.Text.Json.JsonSerializer.Serialize(facts, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }
}

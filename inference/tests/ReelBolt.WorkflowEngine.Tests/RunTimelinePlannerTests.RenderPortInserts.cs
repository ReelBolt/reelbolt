#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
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
    private static VideoAnalysisArtifact WithInsertContentRegistered(VideoAnalysisArtifact artifact, Guid contentFileId)
    {
        artifact = WithSourceFile(artifact);
        return artifact with { Sources = [.. artifact.Sources!, new VideoAnalysisSourceInfo(artifact.Sources!.Count, "insert-content-key", artifact.Media, ProjectFileId: contentFileId)] };
    }

    private static async Task<PlanToRenderRun> RenderInsertAsync(
        VideoInsertRegionTrack track, Func<RunTimelineStepConfig, RunTimelineStepConfig>? configure = null, bool planNamesFileId = true)
    {
        Guid fileId = Guid.NewGuid();
        VideoAnalysisArtifact artifact = BuildArtifact(shots: [("s0", 0.0, 10.0)], offeredIds: ["s0"]);
        artifact = WithInsertContentRegistered(artifact with { InsertRegions = [track], OfferedInsertRegionIds = ["r0"] }, fileId);
        ProjectWorkspaceFile file = ContentFile(fileId);
        string assetKey = file.StorageKey;
        StepExecutionContext context = CreateGraphicsContext(
            artifact, BuildDecisionJson(("s0", "s0", "keep")), BuildInsertsPlanJson("r0", planNamesFileId ? fileId.ToString() : assetKey),
            out Mock<IProjectFileWorkspace> workspace,
            cfg => (configure?.Invoke(cfg) ?? cfg) with { EnableGraphics = false, EnableInserts = true, PrePaddingMs = 0, PostPaddingMs = 0 });
        workspace.Setup(w => w.ListFilesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([file]);
        MockAssetDownload(workspace, assetKey);
        MockAssetDownload(workspace, file.StorageKey);
        return await RenderPortAsync(artifact, context, workspace);
    }

    private static IReadOnlyList<string> InsertRenderCall(PlanToRenderRun run) =>
        run.FfmpegCalls.First(call => call.Contains("-filter_complex") && call[call.ToList().IndexOf("-filter_complex") + 1].Contains("perspective"));

    private static string GraphOf(IReadOnlyList<string> call)
    {
        int at = call.ToList().IndexOf("-filter_complex");
        if (at >= 0) return call[at + 1];
        int script = call.ToList().IndexOf("-filter_complex_script");
        return script >= 0 && System.IO.File.Exists(call[script + 1]) ? System.IO.File.ReadAllText(call[script + 1]) : string.Empty;
    }

    [Fact]
    public async Task Render_port_applied_insert_adds_its_own_input_and_an_animated_perspective_alphamerge_filtergraph()
    {
        // Given a tracked plate and an insert asset
        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderInsertAsync(BuildInsertTrack());

        // Then the plan applies one insert and the render corner-pins it through an animated perspective warp on an alpha layer from its own input
        AssertRendered(run);
        var inserts = run.PlanOutput.GetProperty("inserts");
        inserts.GetProperty("applied").GetBoolean().Should().BeTrue();
        inserts.GetProperty("appliedInsertCount").GetInt32().Should().Be(1);
        inserts.GetProperty("droppedInserts").GetArrayLength().Should().Be(0);
        run.Document!.Tracks.SelectMany(t => t.Items).OfType<InsertClip>().Should().ContainSingle();
        IReadOnlyList<string> call = InsertRenderCall(run);
        string graph = GraphOf(call);
        graph.Should().Contain("perspective=");
        graph.Should().Contain("sense=destination:eval=frame");
        graph.Should().Contain("format=rgba", "the warped layer carries alpha so the outside of the quad stays transparent");
        graph.Should().MatchRegex(@"\[l1\]overlay=eof_action=pass|\[v0\]\[l1\]overlay=eof_action=pass");
        call.Count(a => a == "-i").Should().Be(2, "the main source video AND the insert asset must each be their own -i input");
    }

    [Fact]
    public async Task Render_port_a_one_keyframe_insert_track_under_a_reframe_still_animates_its_perspective_corners()
    {
        // Given a one-keyframe insert track under a reframe that zooms from 2 to 1
        IReadOnlyList<VideoReframe> reframes = VideoReframe.Validate(
            [new VideoReframe(0, 0, 10, [new ReframeKeyframe(0, 2), new ReframeKeyframe(4, 1)])]).Normalized;
        VideoInsertRegionTrack track = BuildInsertTrack() with { Keyframes = [new VideoInsertQuadKeyframe(2.0, 0.30, 0.20, 0.60, 0.22, 0.31, 0.70, 0.61, 0.72)] };

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderInsertAsync(track, cfg => cfg with { Reframes = reframes });

        // Then the render samples the reframe's knots into the perspective corners, so the insert is not one constant quad under a moving picture
        AssertRendered(run);
        string graph = GraphOf(InsertRenderCall(run));
        int start = graph.IndexOf("perspective=", StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0);
        string perspective = graph[start..graph.IndexOf(":sense=destination", start, StringComparison.Ordinal)];
        perspective.Should().Contain("clip(", "the reframe's own knot must be a perspective keyframe, or the insert is a fixed quad under a moving picture");

        PlanToRenderRun still = await RenderInsertAsync(track);
        AssertRendered(still);
        string stillGraph = GraphOf(InsertRenderCall(still));
        stillGraph[stillGraph.IndexOf("perspective=", StringComparison.Ordinal)..stillGraph.IndexOf(":sense=destination", StringComparison.Ordinal)]
            .Should().NotContain("clip(", "without the reframe the single keyframe is one constant quad");
    }

    [Fact]
    public async Task Render_port_InsertContentProjectFileId_composites_a_project_video_with_no_plan_at_all()
    {
        // Given a tracked plate and a project video named by config, with no graphics plan
        Guid fileId = Guid.NewGuid();
        VideoAnalysisArtifact artifact = WithInsertContentRegistered(
            BuildArtifact(shots: [("s0", 0.0, 10.0)], offeredIds: ["s0"]) with { InsertRegions = [BuildInsertTrack()], OfferedInsertRegionIds = ["r0"] }, fileId);
        ProjectWorkspaceFile file = ContentFile(fileId);
        StepExecutionContext context = CreateGraphicsContext(
            artifact, BuildDecisionJson(("s0", "s0", "keep")), BuildInsertsPlanJson("r0", InsertAssetKey()), out Mock<IProjectFileWorkspace> workspace,
            cfg => cfg with { GraphicsPlan = null, EnableGraphics = false, EnableInserts = true, InsertContentProjectFileId = fileId, PrePaddingMs = 0, PostPaddingMs = 0 });
        workspace.Setup(w => w.ListFilesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([file]);
        MockAssetDownload(workspace, file.StorageKey);

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderPortAsync(artifact, context, workspace);

        // Then the plan names the config origin and file, and the render reads the source plus the project video
        AssertRendered(run);
        var applied = run.PlanOutput.GetProperty("inserts").GetProperty("appliedInserts")[0];
        applied.GetProperty("regionId").GetString().Should().Be("r0");
        applied.GetProperty("contentOrigin").GetString().Should().Be("config");
        applied.GetProperty("contentProjectFileId").GetString().Should().Be(fileId.ToString());
        InsertRenderCall(run).Count(a => a == "-i").Should().Be(2, "the source and the project video");
    }

    [Fact]
    public async Task Render_port_a_planned_insert_may_name_a_project_file_by_id()
    {
        // Given a plan that names the insert's project file by id
        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderInsertAsync(BuildInsertTrack());

        // Then the plan reports the plan origin and file, and the insert is on the run timeline
        AssertRendered(run);
        var applied = run.PlanOutput.GetProperty("inserts").GetProperty("appliedInserts")[0];
        applied.GetProperty("contentOrigin").GetString().Should().Be("plan");
        applied.GetProperty("contentProjectFileId").GetString().Should().NotBeNullOrEmpty();
        run.Document!.Tracks.SelectMany(t => t.Items).OfType<InsertClip>().Should().ContainSingle();
    }

    [Fact]
    public async Task Render_port_a_curved_plate_composites_through_a_mesh_and_says_so()
    {
        // Given a curved plate
        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderInsertAsync(BuildCurvedInsertTrack());

        // Then the plan reports a mesh surface and the render splits the asset into per-cell crops from one extra input
        AssertRendered(run);
        var applied = run.PlanOutput.GetProperty("inserts").GetProperty("appliedInserts")[0];
        applied.GetProperty("surface").GetString().Should().Be("mesh");
        applied.GetProperty("meshCols").GetInt32().Should().BeGreaterThan(1);
        IReadOnlyList<string> call = run.FfmpegCalls.First(c => GraphOf(c).Contains("split="));
        string graph = GraphOf(call);
        graph.Should().Contain("crop=w='floor(iw*", "each cell takes its own sub-rectangle of the asset");
        graph.Should().NotContain("overlay=x=0:y=0", "a mesh cell overlays at its own canvas origin, never at the frame origin like the flat path");
        call.Count(a => a == "-i").Should().Be(2, "a mesh insert is still ONE extra input, however many cells it has");
    }

    [Fact]
    public async Task Render_port_a_FLAT_plate_still_composites_through_the_original_single_perspective_path()
    {
        // Given a flat plate
        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderInsertAsync(BuildInsertTrack());

        // Then the plan reports a planar surface and the render warps it through the single perspective path with no cell split
        AssertRendered(run);
        run.PlanOutput.GetProperty("inserts").GetProperty("appliedInserts")[0].GetProperty("surface").GetString().Should().Be("planar");
        string graph = GraphOf(InsertRenderCall(run));
        graph.Should().Contain("perspective=");
        graph.Should().NotContain("crop=w='floor(iw*");
        System.Text.RegularExpressions.Regex.Matches(graph, "split=").Count.Should().Be(1, "the only split is the content mask of a matte-less insert");
        graph.Should().Contain("split=2").And.Contain("alphaextract").And.Contain("alphamerge");
    }
}

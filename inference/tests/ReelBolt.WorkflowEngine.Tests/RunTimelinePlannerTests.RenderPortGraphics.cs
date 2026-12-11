#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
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
    private static RunTimelineStepConfig NoPaddingConfig(RunTimelineStepConfig cfg) => cfg with { PrePaddingMs = 0, PostPaddingMs = 0 };

    private static List<TitleClip> TitleClips(PlanToRenderRun run) =>
        [.. run.Document!.Tracks.SelectMany(t => t.Items).OfType<TitleClip>().OrderBy(c => c.RecordIn)];

    private static async Task<PlanToRenderRun> RenderOverlayWindowAsync(params (VideoAnalysisPlacement Placement, string Kind, string Text, string Duration)[] overlays)
    {
        VideoAnalysisArtifact artifact = WithSourceFile(BuildOverlayWindowArtifact([.. overlays.Select(o => o.Placement)]));
        string graphicsPlanJson = JsonSerializer.Serialize(new
        {
            overlays = overlays.Select(o => new { placementId = o.Placement.Id, kind = o.Kind, text = o.Text, subtext = "", duration = o.Duration, emphasis = "Normal", reason = "test" }).ToArray(),
            planRationale = "test"
        });
        StepExecutionContext context = CreateGraphicsContext(artifact, OverlayWindowDecisionJson(), graphicsPlanJson, out Mock<IProjectFileWorkspace> workspace, NoPaddingConfig);
        return await RenderPortAsync(artifact, context, workspace);
    }

    private static void AssertRendered(PlanToRenderRun run)
    {
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + " " + run.Diagnostics);
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
    }

    [Fact]
    public async Task Render_port_overlay_whose_full_window_overlaps_a_kept_span_survives_even_when_its_first_duration_seconds_are_cut()
    {
        // Given a placement starting in the cut region and running into a kept span, and one wholly inside the cut region
        var survives = new VideoAnalysisPlacement("p6", "s2", "LowerThird", new VideoAnalysisRect(0.1, 0.8, 0.6, 0.15), "ShotStart", 20.0, 22.0, 0.8, "Light");
        var legitimatelyCutAway = new VideoAnalysisPlacement("p3", "s1", "LowerThird", new VideoAnalysisRect(0.1, 0.8, 0.6, 0.15), "ShotMiddle", 12.0, 14.0, 0.8, "Light");

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderOverlayWindowAsync((survives, "LowerThird", "Jane Doe", "Medium"), (legitimatelyCutAway, "Tag", "Cut away", "Medium"));

        // Then only the overlapping one survives, the wholly-cut one is dropped as cut away, and the title plays where the kept intersection begins
        AssertRendered(run);
        var graphics = run.PlanOutput.GetProperty("graphics");
        graphics.GetProperty("applied").GetBoolean().Should().BeTrue();
        graphics.GetProperty("appliedOverlayCount").GetInt32().Should().Be(1, "the placement whose FULL window overlaps a kept span must survive");
        graphics.GetProperty("appliedOverlays")[0].GetProperty("placementId").GetString().Should().Be("p6");
        var dropped = graphics.GetProperty("droppedOverlays");
        dropped.GetArrayLength().Should().Be(1, "only the wholly-cut-away placement may be dropped");
        dropped[0].GetProperty("placementId").GetString().Should().Be("p3");
        dropped[0].GetProperty("reason").GetString().Should().Be("cut_away");
        var titles = TitleClips(run);
        titles.Should().HaveCount(1);
        FrameSec(run, titles[0].RecordIn).Should().BeApproximately(5.0, 1e-6);
        FrameSec(run, titles[0].RecordOut).Should().BeApproximately(8.0, 1e-6);
    }

    [Fact]
    public async Task Render_port_overlay_already_starting_inside_a_kept_span_keeps_its_previous_window_unchanged()
    {
        // Given a placement starting at source 31 s, inside the kept span [30,60]
        var placement = new VideoAnalysisPlacement("p1", "s2", "LowerThird", new VideoAnalysisRect(0.1, 0.8, 0.6, 0.15), "ShotMiddle", 31.0, 33.0, 0.8, "Light");

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderOverlayWindowAsync((placement, "LowerThird", "Jane Doe", "Medium"));

        // Then the title plays from output 6 s for its Medium 3 s
        AssertRendered(run);
        var graphics = run.PlanOutput.GetProperty("graphics");
        graphics.GetProperty("appliedOverlayCount").GetInt32().Should().Be(1);
        graphics.GetProperty("droppedOverlays").GetArrayLength().Should().Be(0);
        var titles = TitleClips(run);
        titles.Should().HaveCount(1);
        FrameSec(run, titles[0].RecordIn).Should().BeApproximately(6.0, 1e-6);
        FrameSec(run, titles[0].RecordOut).Should().BeApproximately(9.0, 1e-6);
    }

    [Fact]
    public async Task Render_port_overlay_window_is_clamped_to_the_kept_intersection_when_that_is_shorter_than_its_duration()
    {
        // Given a Hold (6 s) overlay on shot s0 whose kept intersection is only [0,5)
        var placement = new VideoAnalysisPlacement("p0", "s0", "LowerThird", new VideoAnalysisRect(0.1, 0.8, 0.6, 0.15), "ShotStart", 0.0, 2.0, 0.8, "Light");

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderOverlayWindowAsync((placement, "Title", "Hold me", "Hold"));

        // Then the title ends at 5 s and never outlives the kept portion
        AssertRendered(run);
        var titles = TitleClips(run);
        titles.Should().HaveCount(1);
        FrameSec(run, titles[0].RecordIn).Should().BeApproximately(0.0, 1e-6);
        FrameSec(run, titles[0].RecordOut).Should().BeApproximately(5.0, 1e-6, "the overlay must never outlive the kept portion it was mapped into");
    }

    private static async Task<PlanToRenderRun> RenderAssetOverlayAsync(string assetFileName, params (string Id, string Kind, string Text, string AssetKey)[] overlays)
    {
        var textPlacement = new VideoAnalysisPlacement("p0", "s0", "LowerThird", new VideoAnalysisRect(0.1, 0.8, 0.6, 0.15), "ShotMiddle", 4.0, 6.0, 0.8, "Light");
        var assetPlacement = new VideoAnalysisPlacement("p1", "s0", "UpperThird", new VideoAnalysisRect(0.1, 0.05, 0.6, 0.15), "ShotMiddle", 4.0, 6.0, 0.8, "Light");
        VideoAnalysisArtifact artifact = WithSourceFile(BuildArtifact(
            shots: [("s0", 0.0, 10.0)], offeredIds: ["s0"],
            placements: overlays.Select(o => o.Id == "p0" ? textPlacement : assetPlacement).ToArray()));
        string graphicsPlanJson = JsonSerializer.Serialize(new
        {
            overlays = overlays.Select(o => new { placementId = o.Id, kind = o.Kind, text = o.Text, subtext = "", duration = "Short", emphasis = "Normal", renderedAssetStorageKey = o.AssetKey, reason = "test" }).ToArray(),
            planRationale = "test"
        });
        StepExecutionContext context = CreateGraphicsContext(artifact, BuildDecisionJson(("s0", "s0", "keep")), graphicsPlanJson, out Mock<IProjectFileWorkspace> workspace);
        foreach (var o in overlays.Where(o => o.AssetKey.Length > 0))
            workspace.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), o.AssetKey, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns<Guid, string, string, CancellationToken>((_, _, destPath, _) =>
                {
                    System.IO.File.WriteAllBytes(destPath, [0x00, 0x01, 0x02]);
                    return Task.CompletedTask;
                });
        return await RenderPortAsync(artifact, context, workspace);
    }

    private static string OverlayAssetKey(string fileName) => $"projects/{ProjectId}/outputFiles/{GraphicsExecutionId:D}/{fileName}";

    [Fact]
    public async Task Render_port_valid_rendered_asset_overlay_is_composited_as_a_media_overlay_not_drawn_as_text()
    {
        // Given a designed graphic rendered to the execution's own output prefix
        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderAssetOverlayAsync("overlay.webm", ("p1", "LowerThird", "", OverlayAssetKey("overlay.webm")));

        // Then the plan applies it, the run timeline plays it as an overlay clip rather than a title, and the render reads it as its own input
        AssertRendered(run);
        var graphics = run.PlanOutput.GetProperty("graphics");
        graphics.GetProperty("applied").GetBoolean().Should().BeTrue();
        graphics.GetProperty("appliedOverlayCount").GetInt32().Should().Be(1);
        graphics.GetProperty("droppedOverlays").GetArrayLength().Should().Be(0);
        TitleClips(run).Should().BeEmpty("a pure asset overlay must never fall through to the title path");
        run.Document!.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Should().Contain(c => c.Overlay != null || c.Purpose == "overlay");
        run.FfmpegCalls.SelectMany(a => a).Should().NotContain(a => a.Contains("drawtext="));
    }

    [Fact]
    public async Task Render_port_plain_text_overlay_and_rendered_asset_overlay_can_coexist_in_the_same_film()
    {
        // Given a plain-text overlay and a rendered-asset overlay on the same shot
        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderAssetOverlayAsync(
            "overlay.webm", ("p0", "Tag", "Live", string.Empty), ("p1", "Title", string.Empty, OverlayAssetKey("overlay.webm")));

        // Then both are applied: the text as a title and the asset as an overlay clip
        AssertRendered(run);
        run.PlanOutput.GetProperty("graphics").GetProperty("appliedOverlayCount").GetInt32().Should().Be(2);
        TitleClips(run).Should().ContainSingle(t => t.Text == "Live");
        run.Document!.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Should().Contain(c => c.Overlay != null || c.Purpose == "overlay");
    }
}

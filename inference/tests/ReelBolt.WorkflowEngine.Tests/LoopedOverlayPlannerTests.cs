#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class LoopedOverlayPlannerTests
{
    private static readonly Guid ProjectId = Guid.Parse("55555555-5555-4555-8555-555555555555");
    private static readonly EditTimelineSettings Settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);
    private static readonly AssetRef Program = new(AssetRefKind.ProjectFile, Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"));
    private static readonly AssetRef Inset = new(AssetRefKind.ProjectFile, Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"));
    private static readonly AssetRef Other = new(AssetRefKind.ProjectFile, Guid.Parse("cccccccc-cccc-4ccc-8ccc-cccccccccccc"));
    private static readonly MediaOverlay Look = new("pictureInPicture", "bottomRight", 0.3, 1, "mute", 0.04);

    private static readonly Dictionary<AssetRef, LocalAsset> Assets = new()
    {
        [Program] = new LocalAsset("/tmp/a.mp4", "a|1", new MediaProbeResult(10, 30, 1, 320, 180, "h264", "aac", 48000)),
        [Inset] = new LocalAsset("/tmp/b.mp4", "b|1", new MediaProbeResult(2, 30, 1, 320, 180, "h264", null, null)),
        [Other] = new LocalAsset("/tmp/c.mp4", "c|1", new MediaProbeResult(2, 30, 1, 320, 180, "h264", null, null)),
    };

    private static MediaClip Cycle(string name, long recordIn, long recordOut, AssetRef asset) =>
        new(Guid.NewGuid(), name, recordIn, recordOut, asset, Overlay: Look);

    private static EditTimeline Document(params Item[] overlays) => new(
        2, Guid.NewGuid(), ProjectId, "doc", Settings,
        [
            new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [new MediaClip(Guid.NewGuid(), "film", 0, 300, Program)]),
            new Track(Guid.NewGuid(), TrackKind.Video, "O1", null, 64, false, true, false, false, null, overlays)
        ],
        [], null, null);

    private static IReadOnlyList<string> RegionArgs(EditTimeline document)
    {
        RenderPlan plan = SegmentPlanner.Plan(document, null, Assets);
        ResolvedRenderTarget target = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), Settings);
        return plan.Regions
            .Select(r => RegionFilterGraphBuilder.Build(r, target, Assets, "/scratch/r.mp4", "/fonts/f.ttf", n => $"/scratch/t-{n}.txt", 1).Args)
            .First(a => a.Contains("/tmp/b.mp4"));
    }

    [Fact]
    public void Back_to_back_cycles_of_one_looped_overlay_are_one_looping_input()
    {
        EditTimeline document = Document(Cycle("c0", 60, 120, Inset), Cycle("c1", 120, 180, Inset));

        RenderPlan plan = SegmentPlanner.Plan(document, null, Assets);

        plan.Regions.Select(r => (r.StartFrame, r.EndFrame)).Should().Equal((0L, 60L), (60L, 180L), (180L, 300L));
        string args = string.Join(" ", RegionArgs(document));
        args.Should().Contain("-stream_loop -1 -ss 0 -t 4.5 -i /tmp/b.mp4");
    }

    [Fact]
    public void An_overlay_that_fits_its_content_is_read_once()
    {
        EditTimeline document = Document(Cycle("once", 60, 120, Inset));

        string.Join(" ", RegionArgs(document)).Should().NotContain("-stream_loop");
    }

    [Fact]
    public void Back_to_back_overlays_of_different_assets_stay_separate()
    {
        EditTimeline document = Document(Cycle("first", 60, 120, Inset), Cycle("second", 120, 180, Other));

        RenderPlan plan = SegmentPlanner.Plan(document, null, Assets);

        plan.Regions.Select(r => (r.StartFrame, r.EndFrame)).Should().Equal((0L, 60L), (60L, 120L), (120L, 180L), (180L, 300L));
        string.Join(" ", RegionArgs(document)).Should().NotContain("-stream_loop");
    }
}

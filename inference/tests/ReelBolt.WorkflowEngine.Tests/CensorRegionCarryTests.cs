#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The compile's resolved censor targets are carried to the run timeline as labelled regions (their label, style, padding, hold, window and tracked
/// boxes), the guard clears the head with them and blanks nothing, and a plan the head cannot map keeps the whole window blank.
/// </summary>
public class CensorRegionCarryTests
{
    private static readonly Guid ProjectId = Guid.Parse("14141414-1414-4414-8414-141414141414");
    private static readonly Guid SourceA = Guid.Parse("15151515-1515-4515-8515-151515151515");
    private static readonly AssetRef Asset = new(AssetRefKind.ProjectFile, SourceA);

    private static EditTimelineSettings Settings => new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);

    private static WorkflowStep Compile(string config = """{"version":1,"censorLabels":["plate"],"censorStyle":"Fill","censorPadding":0.25,"censorHoldSec":1}""") =>
        new() { Id = Guid.NewGuid(), StepOrder = 3, StepType = StepType.VideoCompile, VideoCompileConfigJson = config };

    private static readonly CensorPlacement[] Placements = [new(0, 0, 4, 0, 4, 1, Asset)];

    private static EditTimeline Head() =>
        new(Guid.NewGuid(), ProjectId, "run", Settings,
            [new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 1, false, true, false, false, null,
                [new MediaClip(Guid.NewGuid(), "a", 0, 120, Asset, SourceIn: 0)])],
            [], null, null);

    private static AnchorCensorRegion Region(double start = 1.0, double end = 3.0, double dx = 0) =>
        new("censor:r1:0", "plate", "Fill", 0.25, 1, 0, start, end, 30, 1,
            [.. Enumerable.Range(0, (int)Math.Round((end - start) * 30)).Select(i =>
                new AnchorCensorBox(i, 100 + dx, 50, 160 + dx, 50, 160 + dx, 90, 100 + dx, 90))]);

    private static string Output(AnchorCensorPlan? plan, params (int Source, double Start, double End)[] windows)
    {
        CensorPlacement[] list = Placements;
        (int, double, double)[] w = windows.Length > 0 ? windows : [(0, 1.0, 3.0)];
        JsonObject output = new()
        {
            ["censorRegions"] = w.Length,
            ["censorWindows"] = new JsonArray([.. w.Select(x => (JsonNode)new JsonObject { ["sourceIndex"] = x.Item1, ["startSec"] = x.Item2, ["endSec"] = x.Item3 })]),
            ["censorPlacements"] = RunTimelineCensorGuard.PlacementsNode(list),
            ["censorPlacementsSha256"] = RunTimelineCensorGuard.PlacementsSha(list),
            ["censorFps"] = 30.0,
            ["censorTimelineComplete"] = true
        };
        if (plan is not null)
            RunTimelineCensorRegions.Write(output, plan);
        return output.ToJsonString();
    }

    private static CensorDecision Decide(WorkflowStep compile, string output) =>
        RunTimelineCensorGuard.Decide(
            [compile], _ => output, Head(), 7,
            [new TimelineBatch(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, null, null, null, null,
                TimelineBatchMode.Replace, 0, 5, 1, 0,
                [new TimelineAction(TimelineActionKind.KeepSpans, TimelineLane.Cut, ["s1"], new Dictionary<string, string>(), "", "", "VideoCompile", compile.Id)])],
            new Dictionary<long, EditTimeline> { [5] = Head() });

    [Fact]
    public void A_carried_plan_clears_the_head_with_its_labelled_regions_and_no_blank_window()
    {
        CensorDecision decision = Decide(Compile(), Output(new AnchorCensorPlan(320, 180, [Region()])));

        decision.Refused.Should().BeFalse();
        decision.Clearance!.Regions.Should().ContainSingle();
        CensorRegion region = decision.Clearance.Regions[0];
        region.Style.Should().Be("Fill");
        region.Padding.Should().Be(0.25);
        region.StartSec.Should().Be(1.0);
        region.EndSec.Should().Be(3.0);
        region.Boxes.Should().HaveCount(60, "one tracked box per frame of the window");
        region.Boxes[0].X0.Should().Be(100);
        decision.Clearance.Windows.Should().BeEmpty("the carried region covers the whole window");
        decision.Clearance.Censored.Should().BeTrue();
        decision.Clearance.CanvasWidth.Should().Be(320);
        decision.Clearance.CanvasHeight.Should().Be(180);
    }

    [Fact]
    public void A_carried_region_follows_the_object_to_the_head_frame_grid()
    {
        CensorDecision decision = Decide(Compile(), Output(new AnchorCensorPlan(320, 180, [Region()])));

        CensorBox last = decision.Clearance!.Regions[0].Boxes[^1];
        last.TimeSec.Should().BeApproximately(2 + 29 / 30.0, 1e-9);
    }

    [Fact]
    public void A_plan_the_head_cannot_map_keeps_the_whole_window_blank()
    {
        AnchorCensorPlan elsewhere = new(320, 180, [Region() with { OutputStartSec = 9.0, OutputEndSec = 11.0 }]);

        CensorDecision decision = Decide(Compile(), Output(elsewhere));

        decision.Refused.Should().BeFalse();
        decision.Clearance!.Regions.Should().BeEmpty("a box outside the placements cannot be tied to the head");
        decision.Clearance.Windows.Should().ContainSingle("the window stays blank, so no footage is unblanked");
        decision.Clearance.Censored.Should().BeTrue();
    }

    [Fact]
    public void A_same_file_picture_in_picture_overlay_cannot_consume_the_region()
    {
        MediaClip overlay = new(Guid.NewGuid(), "pip", 0, 90, Asset, SourceIn: 0, Overlay: new MediaOverlay("inset"));
        MediaClip footage = new(Guid.NewGuid(), "film", 60, 180, Asset, SourceIn: 0);
        EditTimeline head = new(Guid.NewGuid(), ProjectId, "run", Settings,
            [
                new Track(Guid.NewGuid(), TrackKind.Video, "V2", null, 1, false, true, false, false, null, [overlay]),
                new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 1, false, true, false, false, null, [footage])
            ], [], null, null);
        CensorPlacement placement = new(0, 0, 4, 2, 6, 1, Asset);
        AnchorCensorPlan plan = new(320, 180, [Region(start: 3.0, end: 4.0)]);

        IReadOnlyList<CensorRegion>? mapped = RunTimelineCensorGuard.RegionsFromHead(
            head, new CensorCompile(Guid.NewGuid(), [new CensorWindow(0, 3.0, 4.0)], [placement], 30, plan), plan);

        mapped.Should().ContainSingle();
        mapped![0].StartSec.Should().Be(3.0, "the region binds to the footage that plays the placement, never to an overlay of the same file");
        mapped[0].Boxes[0].TimeSec.Should().Be(3.0);
    }

    [Fact]
    public void A_repeated_source_binds_only_to_the_occurrence_that_plays_the_placement()
    {
        MediaClip first = new(Guid.NewGuid(), "first", 0, 120, Asset, SourceIn: 0);
        MediaClip second = new(Guid.NewGuid(), "second", 120, 240, Asset, SourceIn: 0);
        EditTimeline head = new(Guid.NewGuid(), ProjectId, "run", Settings,
            [new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 1, false, true, false, false, null, [first, second])], [], null, null);
        CensorPlacement placement = new(0, 0, 4, 4, 8, 1, Asset);
        AnchorCensorPlan plan = new(320, 180, [Region(start: 5.0, end: 6.0)]);

        IReadOnlyList<CensorRegion>? mapped = RunTimelineCensorGuard.RegionsFromHead(
            head, new CensorCompile(Guid.NewGuid(), [new CensorWindow(0, 5.0, 6.0)], [placement], 30, plan), plan);

        mapped.Should().ContainSingle();
        mapped![0].StartSec.Should().Be(5.0, "the second occurrence plays the placement; the first must not consume the region");
        mapped[0].Boxes[0].TimeSec.Should().Be(5.0);
    }

    [Fact]
    public void A_region_that_covers_only_part_of_a_window_keeps_the_whole_window_blank()
    {
        CensorDecision decision = Decide(Compile(), Output(new AnchorCensorPlan(320, 180, [Region(start: 1.0, end: 2.0)])));

        decision.Clearance!.Regions.Should().ContainSingle();
        decision.Clearance.Windows.Should().ContainSingle("the region does not span the whole 1..3 s window, so the window keeps its blank");
    }

    [Fact]
    public void A_ranged_preview_blanks_a_carried_region_whole_and_leaves_an_uncensored_range_alone()
    {
        CensorDecision decision = Decide(Compile(), Output(new AnchorCensorPlan(320, 180, [Region()])));
        decision.Clearance!.Regions.Should().ContainSingle();

        IReadOnlyList<CensorWindow> preview = TimelineRenderer.WithheldWindows(decision.Clearance, new TimelineRenderRange(15, 75), 30);

        preview.Should().ContainSingle();
        preview[0].StartSec.Should().BeApproximately(0.5, 1e-9, "the 1..3 s window moves onto the preview clock that starts at frame 15");
        preview[0].EndSec.Should().BeApproximately(2.5, 1e-9);

        TimelineRenderer.WithheldWindows(StoredClearance.For(Head()), new TimelineRenderRange(15, 75), 30).Should().BeEmpty("an uncensored range blanks nothing");

        CensorDecision mixed = Decide(Compile(), Output(new AnchorCensorPlan(320, 180, [Region(start: 1.0, end: 2.0)])));
        mixed.Clearance!.Regions.Should().ContainSingle();
        mixed.Clearance.Windows.Should().ContainSingle("the region covers only part of the window, so the window stays blank");

        IReadOnlyList<CensorWindow> mixedPreview = TimelineRenderer.WithheldWindows(mixed.Clearance, new TimelineRenderRange(15, 75), 30);
        mixedPreview.Should().HaveCount(2, "a mixed clearance blanks the uncovered window AND the carried region's window in a preview");
        mixedPreview.Should().OnlyContain(w => w.StartSec >= 0 && w.EndSec <= 2.5 + 1e-9);
    }

    [Fact]
    public void A_plan_that_does_not_state_one_region_per_window_is_not_trusted()
    {
        CensorDecision decision = Decide(Compile(), Output(new AnchorCensorPlan(320, 180, [Region(), Region()])));

        decision.Clearance!.Regions.Should().BeEmpty();
        decision.Clearance.Windows.Should().ContainSingle();
    }

    [Fact]
    public void An_output_without_a_plan_keeps_the_whole_window_blank_as_before()
    {
        CensorDecision decision = Decide(Compile(), Output(null));

        decision.Clearance!.Regions.Should().BeEmpty();
        decision.Clearance.Windows.Should().ContainSingle();
    }

    [Fact]
    public void The_compile_keeps_every_censor_target_as_a_labelled_region_with_its_boxes()
    {
        VideoCompileStepConfig config = new(1, new ExtractInputRef(ExtractInputSource.Previous), 1)
        {
            CensorLabels = ["plate"],
            CensorStyle = CensorStyle.Fill,
            CensorPadding = 0.25,
            CensorHoldSec = 1
        };
        ResolvedCensorRegion resolved = new(
            "r1", "plate", 1.0, 3.0,
            [new InsertQuadFrame(0, 100, 50, 160, 50, 160, 90, 100, 90), new InsertQuadFrame(30, 110, 50, 170, 50, 170, 90, 110, 90)],
            30, 1, 0.25, 0);

        AnchorCensorPlan plan = VideoCompileStepExecutor.BuildCensorPlan(config, [resolved], 320, 180);

        plan.CanvasWidth.Should().Be(320);
        plan.CanvasHeight.Should().Be(180);
        AnchorCensorRegion region = plan.Regions.Should().ContainSingle().Subject;
        region.Key.Should().Be("censor:r1:0");
        region.Label.Should().Be("plate");
        region.Style.Should().Be("Fill");
        region.Padding.Should().Be(0.25);
        region.HoldSec.Should().Be(1);
        region.OutputStartSec.Should().Be(1.0);
        region.OutputEndSec.Should().Be(3.0);
        region.Boxes.Should().HaveCount(2);
        region.Boxes[1].FrameIndex.Should().Be(30);
        region.Boxes[1].X0.Should().Be(110);
    }

    [Fact]
    public void The_kept_member_round_trips_through_the_compile_output()
    {
        JsonObject output = [];
        RunTimelineCensorRegions.Write(output, new AnchorCensorPlan(320, 180, [Region()]));

        AnchorCensorPlan? read = RunTimelineCensorRegions.Read(output.ToJsonString());

        read.Should().NotBeNull();
        read!.Regions.Should().ContainSingle().Which.Boxes.Should().HaveCount(60);
    }

    [Fact]
    public void The_four_censor_members_are_at_parity_and_the_inventory_names_the_carry()
    {
        foreach (string member in new[] { "CensorLabels", "CensorStyle", "CensorPadding", "CensorHoldSec" })
        {
            ParityInventoryEntry entry = VideoCompileParityInventory.Entries[member];
            entry.Status.Should().Be(ParityStatus.Parity, member);
            entry.Reason.Should().Contain("CensorRegionCarryTests", member);
        }
    }
}

using AwesomeAssertions;
using ReelBolt.Engine.Agentic;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Workflows.RunTimeline;
using Xunit;
using static ReelBolt.Engine.Core.Tests.Agentic.TimelineActionTestKit;

namespace ReelBolt.Engine.Core.Tests.Agentic;

public class TimelineActionCompileTests
{
    private static readonly Guid AnchorId = Guid.NewGuid();
    private static readonly Guid AnalysisId = Guid.NewGuid();

    private static TimelineBatch Batch(params TimelineAction[] actions) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, null, null, null, null,
            TimelineBatchMode.Amend, 0, 1, TimelineCompilerRevision.Current, 1, actions);

    private static (EditTimeline Document, EditProposalView View) Scene() =>
        (Timeline(Clip(AnchorId, 30, 300)), View(items: new() { ["c1"] = AnchorId }));

    [Fact]
    public void A_camera_move_compiles_to_its_keyframe_group()
    {
        (EditTimeline document, EditProposalView view) = Scene();

        (List<TimelineProposalGroup> groups, List<string> rejected) = TimelineActionCompile.Compile(
            [Batch(Worded(TimelineActionKind.AddMove, new(), "c1"))], document, view, 30);

        rejected.Should().BeEmpty();
        groups.Should().ContainSingle();
        groups[0].Label.Should().Be("camera punch-in over c1");
        groups[0].TouchedItemIds.Should().Equal(AnchorId);
        groups[0].Ops.EnumerateArray().Should().OnlyContain(op => op.GetProperty("type").GetString() == "setKeyframe");
    }

    [Fact]
    public void A_speed_ramp_compiles_to_the_two_property_ops()
    {
        (EditTimeline document, EditProposalView view) = Scene();

        (List<TimelineProposalGroup> groups, _) = TimelineActionCompile.Compile(
            [Batch(Worded(TimelineActionKind.AddRamp, new() { ["ramp"] = "slowmo" }, "c1"))], document, view, 30);

        groups.Should().ContainSingle();
        groups[0].Label.Should().Be("Speed ramp slowmo over c1");
        groups[0].Ops.EnumerateArray().Select(op => op.GetProperty("key").GetString())
            .Should().Equal("playbackRate", "speedRamp");
    }

    [Fact]
    public void A_flash_compiles_to_a_flash_track_and_clip()
    {
        (EditTimeline document, EditProposalView view) = Scene();

        (List<TimelineProposalGroup> groups, _) = TimelineActionCompile.Compile(
            [Batch(Worded(TimelineActionKind.AddFlash, new() { ["length"] = "medium" }, "c1"))], document, view, 30);

        groups.Should().ContainSingle();
        groups[0].Label.Should().Be("Flash over c1");
        groups[0].Ops.EnumerateArray().Select(op => op.GetProperty("type").GetString())
            .Should().Equal("addTrack", "placeOnTop");
        groups[0].TouchedItemIds.Should().HaveCount(2);
    }

    [Fact]
    public void A_region_effect_compiles_to_the_region_effects_property()
    {
        (EditTimeline document, EditProposalView view) = Scene();

        (List<TimelineProposalGroup> groups, List<string> rejected) = TimelineActionCompile.Compile(
            [Batch(Worded(TimelineActionKind.ApplyRegionEffect, new() { ["effect"] = "blur" }, "r1", "c1", AnalysisId.ToString()))],
            document, view, 30);

        rejected.Should().BeEmpty();
        groups.Should().ContainSingle();
        groups[0].Label.Should().Be("Apply blur to r1 over c1");
        groups[0].Ops.EnumerateArray().Single().GetProperty("key").GetString().Should().Be("regionEffects");
    }

    [Fact]
    public void An_unknown_anchor_is_rejected_with_the_hosted_sentence()
    {
        (EditTimeline document, EditProposalView view) = Scene();

        (List<TimelineProposalGroup> groups, List<string> rejected) = TimelineActionCompile.Compile(
            [Batch(Worded(TimelineActionKind.AddMove, new(), "zz"))], document, view, 30);

        groups.Should().BeEmpty();
        rejected.Should().Equal("AddMove: 'zz' is not an offered item");
    }

    [Fact]
    public void The_hosted_fallback_runs_in_its_action_position()
    {
        (EditTimeline document, EditProposalView view) = Scene();
        TimelineAction follow = Worded(TimelineActionKind.FollowSubject, new(), "g1", "c1", AnalysisId.ToString());

        (List<TimelineProposalGroup> groups, List<string> rejected) = TimelineActionCompile.Compile(
            [Batch(Worded(TimelineActionKind.AddMove, new(), "c1"), follow, Worded(TimelineActionKind.AddRamp, new() { ["ramp"] = "speedup" }, "c1"))],
            document, view, 30,
            action => action.Kind == TimelineActionKind.FollowSubject
                ? (new EditProposalGroup("follow the subject", [], [AnchorId], false, null), null)
                : null);

        groups.Select(g => g.Label).Should().Equal("camera punch-in over c1", "follow the subject", "Speed ramp speedup over c1");
        rejected.Should().BeEmpty();
    }

    [Fact]
    public void Rejections_keep_the_action_order_and_the_fallback_reason()
    {
        (EditTimeline document, EditProposalView view) = Scene();
        TimelineAction follow = Worded(TimelineActionKind.FollowSubject, new(), "g1", "zz", AnalysisId.ToString());

        (List<TimelineProposalGroup> groups, List<string> rejected) = TimelineActionCompile.Compile(
            [Batch(Worded(TimelineActionKind.AddMove, new(), "aa"), follow, Worded(TimelineActionKind.AddRamp, new(), "bb"))],
            document, view, 30,
            action => action.Kind == TimelineActionKind.FollowSubject
                ? (null, "FollowSubject: no video analysis was resolved for this subject")
                : null);

        groups.Should().BeEmpty();
        rejected.Should().Equal(
            "AddMove: 'aa' is not an offered item",
            "FollowSubject: no video analysis was resolved for this subject",
            "AddRamp: 'bb' is not an offered item");
    }
}

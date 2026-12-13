using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Engine.Agentic;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Workflows.RunTimeline;
using Xunit;
using static ReelBolt.Engine.Core.Tests.Agentic.TimelineActionTestKit;

namespace ReelBolt.Engine.Core.Tests.Agentic;

public class TimelineCompileKitTests
{
    [Fact]
    public void A_word_is_the_value_or_null_when_missing_or_empty()
    {
        TimelineAction action = Worded(TimelineActionKind.AddFlash, new() { ["a"] = "x", ["b"] = "" });

        TimelineCompileKit.WordOf(action, "a").Should().Be("x");
        TimelineCompileKit.WordOf(action, "b").Should().BeNull();
        TimelineCompileKit.WordOf(action, "c").Should().BeNull();
    }

    [Fact]
    public void An_item_is_located_by_id_and_a_missing_id_is_not_found()
    {
        Guid id = Guid.NewGuid();
        EditTimeline document = Timeline(Clip(id, 0, 90));

        TimelineCompileKit.TryLocate(document, id, out Item found).Should().BeTrue();
        found.Id.Should().Be(id);
        TimelineCompileKit.TryLocate(document, Guid.NewGuid(), out _).Should().BeFalse();
    }

    [Fact]
    public void An_anchor_resolves_an_item_alias_or_a_moment_alias_to_its_clip()
    {
        Guid id = Guid.NewGuid();
        EditTimeline document = Timeline(Clip(id, 0, 90));
        EditProposalView view = View(
            items: new() { ["c1"] = id },
            moments: new() { ["e1"] = new ViewMoment("e1", id, "c1", 45, "beat", null) });

        TimelineCompileKit.TryAnchor("c1", view, document, out Item item, out ViewMoment? none).Should().BeTrue();
        item.Id.Should().Be(id);
        none.Should().BeNull();
        TimelineCompileKit.TryAnchor("e1", view, document, out _, out ViewMoment? moment).Should().BeTrue();
        moment!.Frame.Should().Be(45);
        TimelineCompileKit.TryAnchor("zz", view, document, out _, out _).Should().BeFalse();
    }

    [Fact]
    public void The_program_end_is_the_last_record_out_and_zero_for_an_empty_timeline()
    {
        TimelineCompileKit.ProgramEnd(Timeline(Clip(Guid.NewGuid(), 0, 90), Clip(Guid.NewGuid(), 90, 240))).Should().Be(240);
        TimelineCompileKit.ProgramEnd(Timeline()).Should().Be(0);
    }

    [Fact]
    public void The_track_and_place_ops_carry_their_type_and_the_new_track_id()
    {
        EditTimeline document = Timeline();

        JsonObject add = TimelineCompileKit.TrackOp(document, TrackKind.Audio, "Music", out Guid trackId);
        JsonObject place = TimelineCompileKit.PlaceOp(trackId, Clip(Guid.NewGuid(), 0, 30));

        add["type"]!.GetValue<string>().Should().Be("addTrack");
        add["index"]!.GetValue<int>().Should().Be(1);
        add["track"]!["name"]!.GetValue<string>().Should().Be("Music");
        place["type"]!.GetValue<string>().Should().Be("placeOnTop");
        place["trackId"]!.GetValue<Guid>().Should().Be(trackId);
    }

    [Fact]
    public void The_staged_provenance_is_generated_by_the_author_agent_and_a_blank_reason_is_no_rationale()
    {
        TimelineAction action = Action(TimelineActionKind.AddFlash);

        Provenance withReason = TimelineCompileKit.StagedBy(action);
        Provenance blank = TimelineCompileKit.StagedBy(action with { Reason = "  " });

        withReason.Origin.Should().Be(ProvenanceOrigin.Generated);
        withReason.AgentName.Should().Be("Editor");
        withReason.Rationale.Should().Be("reason");
        blank.Rationale.Should().BeNull();
    }

    [Fact]
    public void A_staged_group_sanitises_and_bounds_its_label_and_drops_a_blank_reason()
    {
        EditProposalGroup group = TimelineCompileKit.StagedGroup(new string('x', 400), [], [], true, " ");

        group.Label.Length.Should().BeLessThanOrEqualTo(160);
        group.Reason.Should().BeNull();
        group.TouchesUserOwned.Should().BeTrue();
        TimelineCompileKit.StagedGroup("l", [], [], false, "why").Reason.Should().Be("why");
    }
}

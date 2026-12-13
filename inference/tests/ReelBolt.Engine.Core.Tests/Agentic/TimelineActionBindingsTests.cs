using AwesomeAssertions;
using ReelBolt.Engine.Agentic;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Workflows.RunTimeline;
using Xunit;
using static ReelBolt.Engine.Core.Tests.Agentic.TimelineActionTestKit;

namespace ReelBolt.Engine.Core.Tests.Agentic;

public class TimelineActionBindingsTests
{
    private static readonly Guid ClipId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid FileId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    [Fact]
    public void Each_alias_kind_binds_to_what_it_points_at_and_unknown_ids_bind_to_null()
    {
        EditProposalView view = View(
            items: new() { ["c1"] = ClipId },
            files: new() { ["f1"] = FileId },
            lines: new() { ["l1"] = new ProposalLineRef("l1", "c1", 1.5, 2.25) },
            moments: new() { ["e1"] = new ViewMoment("e1", ClipId, "c1", 42, "beat", null) });

        string?[] bound = TimelineActionBindings.BindingsFor(Action(TimelineActionKind.KeepSpans, "c1", "f1", "l1", "e1", "zz"), view);

        bound.Should().Equal($"i:{ClipId}", $"f:{FileId}", $"l:{ClipId}:1.5:2.25", $"e:{ClipId}:42", null);
    }

    [Fact]
    public void A_line_whose_clip_alias_is_gone_has_no_binding()
    {
        EditProposalView view = View(lines: new() { ["l1"] = new ProposalLineRef("l1", "c9", 1, 2) });

        TimelineActionBindings.BindingsFor(Action(TimelineActionKind.KeepSpans, "l1"), view).Should().Equal([null]);
    }

    [Fact]
    public void Rebind_follows_the_binding_when_the_alias_numbers_move()
    {
        EditProposalView before = View(items: new() { ["c1"] = ClipId });
        TimelineAction action = Action(TimelineActionKind.RemoveItem, "c1");
        string?[][] bound = [TimelineActionBindings.BindingsFor(action, before)];
        EditProposalView after = View(items: new() { ["c4"] = ClipId });

        (List<TimelineAction> actions, List<string> dropped, List<int> kept) = TimelineActionBindings.Rebind([action], bound, after);

        actions.Single().Ids.Should().Equal("c4");
        dropped.Should().BeEmpty();
        kept.Should().Equal(0);
    }

    [Fact]
    public void Rebind_drops_an_action_whose_target_is_gone_and_reports_it()
    {
        TimelineAction gone = Action(TimelineActionKind.RemoveItem, "c1");
        TimelineAction stays = Action(TimelineActionKind.RemoveItem, "c2");
        string?[][] bound = [[$"i:{ClipId}"], [null]];

        (List<TimelineAction> actions, List<string> dropped, List<int> kept) = TimelineActionBindings.Rebind([gone, stays], bound, View());

        actions.Should().ContainSingle().Which.Ids.Should().Equal("c2");
        dropped.Should().Equal("RemoveItem: 'c1' is no longer in the timeline, so this change was dropped");
        kept.Should().Equal(1);
    }

    [Fact]
    public void Rebind_keeps_an_action_unchanged_when_it_has_no_usable_binding_record()
    {
        TimelineAction action = Action(TimelineActionKind.RemoveItem, "c1");

        TimelineActionBindings.Rebind([action], null, View()).Actions.Should().Equal(action);
        TimelineActionBindings.Rebind([action], [], View()).Kept.Should().Equal(0);
        TimelineActionBindings.Rebind([action], [null], View()).Kept.Should().Equal(0);
        TimelineActionBindings.Rebind([action], [["i:x", "i:y"]], View()).Kept.Should().Equal(0);
    }

    [Fact]
    public void Rebind_resolves_line_and_moment_bindings_by_their_source_span_and_frame()
    {
        EditProposalView view = View(
            items: new() { ["c7"] = ClipId },
            lines: new() { ["l9"] = new ProposalLineRef("l9", "c7", 1.5, 2.25) },
            moments: new() { ["e3"] = new ViewMoment("e3", ClipId, "c7", 42, "beat", null) });
        TimelineAction action = Action(TimelineActionKind.KeepSpans, "l1", "e1");
        string?[][] bound = [[$"l:{ClipId}:1.5:2.25", $"e:{ClipId}:42"]];

        TimelineActionBindings.Rebind([action], bound, view).Actions.Single().Ids.Should().Equal("l9", "e3");
    }

    [Fact]
    public void A_malformed_binding_resolves_to_nothing()
    {
        TimelineAction action = Action(TimelineActionKind.RemoveItem, "c1");

        TimelineActionBindings.Rebind([action], [["l:only:three"]], View()).Dropped.Should().ContainSingle();
        TimelineActionBindings.Rebind([action], [["q:1"]], View()).Dropped.Should().ContainSingle();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"mcpBound\":5}")]
    public void ReadBound_answers_null_for_a_missing_or_unreadable_record(string? json) =>
        TimelineActionBindings.ReadBound(json).Should().BeNull();

    [Fact]
    public void ReadBound_reads_arrays_with_null_slots_and_non_array_entries()
    {
        List<string?[]?>? bound = TimelineActionBindings.ReadBound("{\"mcpBound\":[[\"i:a\",null],null,[]]}");

        bound.Should().NotBeNull();
        bound![0].Should().Equal("i:a", null);
        bound[1].Should().BeNull();
        bound[2].Should().BeEmpty();
    }
}

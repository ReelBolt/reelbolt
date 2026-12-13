using AwesomeAssertions;
using ReelBolt.Engine.Agentic;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Workflows.RunTimeline;
using Xunit;
using static ReelBolt.Engine.Core.Tests.Agentic.TimelineActionTestKit;

namespace ReelBolt.Engine.Core.Tests.Agentic;

public class TimelineActionMapperTests
{
    private static TimelineBatch Batch(params TimelineAction[] a) =>
        new(Guid.NewGuid(), Guid.Empty, Guid.Empty, null, null, null, null, null, TimelineBatchMode.Amend, 0, 1, TimelineCompilerRevision.Current, 1, a);

    private static TimelineAction Act(TimelineActionKind k, TimelineLane l, string[] ids, Dictionary<string, string>? words = null, string text = "") =>
        new(k, l, ids, words ?? [], text, "why", "Agent", Guid.Empty);

    [Fact]
    public void Staged_actions_map_to_proposal_actions_with_the_same_ids_and_words()
    {
        (List<EditProposalAction> actions, int unsupported) = TimelineActionMapper.Map([Batch(
            Act(TimelineActionKind.AddTitle, TimelineLane.Captions, ["e2"], new() { ["kind"] = "lowerthird" }, "Hello"),
            Act(TimelineActionKind.PlaceSound, TimelineLane.Sound, ["x1", "e3"], new() { ["volume"] = "strong" }),
            Act(TimelineActionKind.SetLook, TimelineLane.Grade, ["i1"], new() { ["look"] = "warm", ["strength"] = "subtle", ["shadowtone"] = "lifted" }),
            Act(TimelineActionKind.AddNote, TimelineLane.Notes, [], text: "Too slow"),
            Act(TimelineActionKind.RemoveSpan, TimelineLane.Cut, ["c1"]),
            Act(TimelineActionKind.AddRamp, TimelineLane.Cut, ["p1"]))]);

        unsupported.Should().Be(1);
        actions.Select(a => (a.Kind, a.ItemId, a.Word, a.Text, a.Reason)).Should().Equal(
            ("addTitle", "e2", "lowerThird", "Hello", "why"),
            ("addSfx", "e3", "Strong", "x1", "why"),
            ("setLook", "i1", "Warm", "Subtle Lifted", "why"),
            ("note", "", "info", "Too slow", "why"),
            ("remove", "c1", "", "", "why"));
    }

    [Theory]
    [InlineData("callout", "card")]
    [InlineData("tag", "boxed")]
    [InlineData("other", "plain")]
    public void A_title_kind_word_maps_to_its_template(string word, string template)
    {
        (List<EditProposalAction> actions, _) = TimelineActionMapper.Map([Batch(
            Act(TimelineActionKind.AddTitle, TimelineLane.Captions, ["e2"], new() { ["kind"] = word }, "Hi"))]);

        actions.Single().Word.Should().Be(template);
    }

    [Fact]
    public void A_sound_with_no_volume_word_is_normal_and_a_look_of_none_is_unsupported()
    {
        (List<EditProposalAction> actions, int unsupported) = TimelineActionMapper.Map([Batch(
            Act(TimelineActionKind.PlaceSound, TimelineLane.Sound, ["x1", "e3"]),
            Act(TimelineActionKind.SetLook, TimelineLane.Grade, ["i1"], new() { ["look"] = "none" }),
            Act(TimelineActionKind.SetLook, TimelineLane.Grade, ["i1"], new() { ["look"] = "cool", ["strength"] = "neutral" }))]);

        actions.Select(a => (a.Kind, a.Word, a.Text)).Should().Equal(("addSfx", "Normal", "x1"), ("setLook", "Cool", ""));
        unsupported.Should().Be(1);
    }

    [Fact]
    public void A_removed_staged_item_is_not_proposed_and_a_revise_is_folded_away()
    {
        TimelineAction title = Act(TimelineActionKind.AddTitle, TimelineLane.Captions, ["e2"], text: "Hi");
        string key = TimelineItemKeys.KeysFor([title])[0];

        (List<EditProposalAction> actions, int unsupported) = TimelineActionMapper.Map([
            Batch(title),
            Batch(Act(TimelineActionKind.RemoveItem, TimelineLane.Captions, [key]), Act(TimelineActionKind.ReviseItem, TimelineLane.Captions, [key]))]);

        actions.Should().BeEmpty();
        unsupported.Should().Be(0);
    }

    [Fact]
    public void Keep_lines_group_the_offered_lines_by_clip_and_reject_the_rest_with_their_reason()
    {
        EditProposalView view = View(lines: new()
        {
            ["l1"] = new ProposalLineRef("l1", "c1", 0, 1),
            ["l2"] = new ProposalLineRef("l2", "c2", 0, 1),
            ["l3"] = new ProposalLineRef("l3", "c1", 1, 2)
        });

        (List<EditProposalAction> actions, List<string> rejected) = TimelineActionMapper.KeepLines([Batch(
            Act(TimelineActionKind.KeepSpans, TimelineLane.Cut, ["l1", "l2", "l9", "l3"]),
            Act(TimelineActionKind.RemoveSpan, TimelineLane.Cut, ["c1"]))], view);

        actions.Select(a => (a.Kind, a.ItemId, a.Text, a.Reason)).Should().Equal(("keepLines", "c1", "l1 l3", "why"), ("keepLines", "c2", "l2", "why"));
        rejected.Should().Equal("KeepSpans: 'l9' is not an offered line");
    }

    [Fact]
    public void Keep_lines_with_no_offered_line_adds_no_action()
    {
        (List<EditProposalAction> actions, List<string> rejected) = TimelineActionMapper.KeepLines(
            [Batch(Act(TimelineActionKind.KeepSpans, TimelineLane.Cut, ["l1"]))], View());

        actions.Should().BeEmpty();
        rejected.Should().ContainSingle();
    }
}

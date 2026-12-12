using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Engine.Agentic;
using ReelBolt.Shared.Editing;
using Xunit;

namespace ReelBolt.Engine.Core.Tests.Agentic;

public class TimelineApplyAnswersTests
{
    private static readonly Guid SetId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void A_stale_base_names_both_revisions_and_asks_for_a_re_read()
    {
        JsonObject o = Parse(TimelineApplyAnswers.StaleAnswer(SetId, 7, 5, setBehind: false));

        (o["ok"]!.GetValue<bool>(), o["error"]!.GetValue<string>(), o["status"]!.GetValue<int>(), o["code"]!.GetValue<string>()).Should().Be((false, "conflict", 409, "STALE_BASE"));
        o["changeSetId"]!.GetValue<string>().Should().Be(SetId.ToString());
        (o["currentRevision"]!.GetValue<int>(), o["baseRevision"]!.GetValue<int>()).Should().Be((7, 5));
        o["message"]!.GetValue<string>().Should().Be($"The timeline is at revision 7, not 5. Re-read the timeline and change set {SetId}, then apply against revision 7.");
    }

    [Fact]
    public void A_set_staged_behind_the_timeline_says_which_revision_it_was_staged_against()
    {
        JsonObject o = Parse(TimelineApplyAnswers.StaleAnswer(SetId, 7, 5, setBehind: true));

        o["code"]!.GetValue<string>().Should().Be("CHANGE_SET_STALE");
        o["message"]!.GetValue<string>().Should().Be($"Change set {SetId} was staged against revision 5 but the timeline is at revision 7. Re-read the timeline and the set, then apply again.");
    }

    [Fact]
    public void A_dropped_set_lists_each_dropped_change_fenced()
    {
        JsonObject o = Parse(TimelineApplyAnswers.DroppedAnswer(SetId, 9, ["RemoveItem: 'c1' gone", "AddNote: 'c2' gone"]));

        (o["error"]!.GetValue<string>(), o["code"]!.GetValue<string>(), o["currentRevision"]!.GetValue<int>()).Should().Be(("change_set_dropped", "CHANGE_SET_DROPPED", 9));
        o["dropped"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Equal(
            "<untrusted>RemoveItem c1 gone</untrusted>", "<untrusted>AddNote c2 gone</untrusted>");
        o["message"]!.GetValue<string>().Should().Contain("revision 9");
    }

    [Fact]
    public void An_invalid_document_lists_each_violation_path_with_its_fenced_message()
    {
        JsonObject o = Parse(TimelineApplyAnswers.InvalidAnswer(SetId, 4, [("tracks[0]", "overlap"), ("id", "wrong id")]));

        (o["error"]!.GetValue<string>(), o["code"]!.GetValue<string>(), o["revision"]!.GetValue<int>()).Should().Be(("invalid_document", "DOCUMENT_INVALID", 4));
        JsonArray violations = o["violations"]!.AsArray();
        violations.Select(v => v!["path"]!.GetValue<string>()).Should().Equal("tracks[0]", "id");
        violations[0]!["message"]!.GetValue<string>().Should().Be("<untrusted>overlap</untrusted>");
    }

    [Fact]
    public void A_compile_refusal_fences_the_reason()
    {
        JsonObject o = Parse(TimelineApplyAnswers.CompileRefusedAnswer(SetId, "PlaceMusic no room"));

        (o["error"]!.GetValue<string>(), o["code"]!.GetValue<string>(), o["detail"]!.GetValue<string>()).Should().Be(("not_applicable", "COMPILE_REFUSED", "<untrusted>PlaceMusic no room</untrusted>"));
    }

    [Fact]
    public void An_op_refusal_names_the_op_and_its_lower_cased_reason()
    {
        JsonObject o = Parse(TimelineApplyAnswers.OpRefusedAnswer(SetId, new PrimitiveRefusal(PrimitiveRefusalReason.UnknownItem, "no such item", "trim")));

        (o["code"]!.GetValue<string>(), o["path"]!.GetValue<string>(), o["reason"]!.GetValue<string>(), o["detail"]!.GetValue<string>())
            .Should().Be(("OP_REFUSED", "trim", "unknownitem", "<untrusted>no such item</untrusted>"));
    }

    [Fact]
    public void An_applied_answer_counts_what_landed_and_fences_what_was_dropped()
    {
        Guid timeline = Guid.NewGuid();

        JsonObject o = Parse(TimelineApplyAnswers.AppliedAnswer(timeline, SetId, 8, 3, ["x"]));

        o["ok"]!.GetValue<bool>().Should().BeTrue();
        (o["editTimelineId"]!.GetValue<string>(), o["changeSetId"]!.GetValue<string>(), o["revision"]!.GetValue<int>(), o["applied"]!.GetValue<int>())
            .Should().Be((timeline.ToString(), SetId.ToString(), 8, 3));
        o["dropped"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Equal("<untrusted>x</untrusted>");
        Parse(TimelineApplyAnswers.AppliedAnswer(timeline, SetId, 8, 0, []))["dropped"]!.AsArray().Should().BeEmpty();
    }
}

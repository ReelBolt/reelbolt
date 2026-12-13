using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Engine.Agentic;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Silence;
using Xunit;
using static ReelBolt.Engine.Core.Tests.Agentic.TimelineActionTestKit;

namespace ReelBolt.Engine.Core.Tests.Agentic;

public class TimelineSilenceTrimShapesTests
{
    [Fact]
    public void A_scope_reference_is_trimmed_and_a_file_alias_becomes_a_file_ref()
    {
        Guid file = Guid.NewGuid();
        ReelBolt.Shared.Editing.Proposals.EditProposalView view = View(files: new() { ["f1"] = file });

        TimelineSilenceTrimShapes.ScopeRef("  f1 ", view).Should().Be($"file:{file:D}");
        TimelineSilenceTrimShapes.ScopeRef(" file:abc ", view).Should().Be("file:abc");
        TimelineSilenceTrimShapes.ScopeRef("f9", view).Should().Be("f9");
    }

    [Fact]
    public void The_refusal_answer_carries_the_unprocessable_status_limit_and_count()
    {
        JsonObject o = JsonNode.Parse(TimelineSilenceTrimShapes.RefusalAnswer("too_many_gaps", "TOO_MANY_GAPS", 20000, 25000, "too big"))!.AsObject();

        o["ok"]!.GetValue<bool>().Should().BeFalse();
        o["error"]!.GetValue<string>().Should().Be("too_many_gaps");
        o["status"]!.GetValue<int>().Should().Be(422);
        o["code"]!.GetValue<string>().Should().Be("TOO_MANY_GAPS");
        o["limit"]!.GetValue<int>().Should().Be(20000);
        o["count"]!.GetValue<int>().Should().Be(25000);
        o["message"]!.GetValue<string>().Should().Be("too big");
    }

    [Fact]
    public void The_report_names_the_source_the_totals_and_each_gap_left_alone_with_its_reason()
    {
        SilenceTrimReport report = new(SilenceGapSource.ScribeSpacing, 5, 3, 1.5, 0.25,
            [new SilenceGapLeftAlone(1.0, 1.1, SilenceGapLeftAloneReason.BelowMinSilence)]);

        JsonObject o = TimelineSilenceTrimShapes.ReportJson(report);

        o["source"]!.GetValue<string>().Should().Be("ScribeSpacing");
        o["gapsConsidered"]!.GetValue<int>().Should().Be(5);
        o["gapsTouched"]!.GetValue<int>().Should().Be(3);
        o["secondsRemoved"]!.GetValue<double>().Should().Be(1.5);
        o["secondsMuted"]!.GetValue<double>().Should().Be(0.25);
        JsonObject gap = o["leftAlone"]!.AsArray().Single()!.AsObject();
        (gap["startSec"]!.GetValue<double>(), gap["endSec"]!.GetValue<double>(), gap["reason"]!.GetValue<string>()).Should().Be((1.0, 1.1, "BelowMinSilence"));
    }

    [Fact]
    public void A_report_with_nothing_left_alone_has_an_empty_array()
    {
        TimelineSilenceTrimShapes.ReportJson(new SilenceTrimReport(SilenceGapSource.None, 0, 0, 0, 0, []))["leftAlone"]!.AsArray().Should().BeEmpty();
    }

    [Fact]
    public void A_trim_that_changes_nothing_has_no_ops()
    {
        EditTimeline document = Timeline(Clip(Guid.NewGuid(), 0, 90));

        TimelineSilenceTrimShapes.TrimOps(document, document).Should().BeEmpty();
    }

    [Fact]
    public void A_changed_track_is_removed_and_re_added_whole_at_its_own_index()
    {
        Guid keep = Guid.NewGuid();
        EditTimeline before = Timeline(Clip(keep, 0, 90));
        Track changed = before.Tracks[0] with { Items = [Clip(keep, 0, 60)] };
        EditTimeline after = before with { Tracks = [changed] };

        List<JsonObject> ops = TimelineSilenceTrimShapes.TrimOps(before, after);

        ops.Select(o => o["type"]!.GetValue<string>()).Should().Equal("removeTrack", "addTrack");
        ops[0]["trackId"]!.GetValue<string>().Should().Be(before.Tracks[0].Id.ToString("D"));
        ops[1]["index"]!.GetValue<int>().Should().Be(0);
        ops[1]["track"]!["items"]!.AsArray().Single()!["recordOut"]!.GetValue<long>().Should().Be(60);
    }

    [Fact]
    public void Only_tracks_present_in_both_documents_are_compared()
    {
        EditTimeline before = Timeline(Clip(Guid.NewGuid(), 0, 90));
        EditTimeline after = before with { Tracks = [] };

        TimelineSilenceTrimShapes.TrimOps(before, after).Should().BeEmpty();
    }
}

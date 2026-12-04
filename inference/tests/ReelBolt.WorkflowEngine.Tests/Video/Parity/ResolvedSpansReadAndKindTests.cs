#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The kept resolved spans as the cut reads them: the cut lays footage only and skips any other kind (the generated family owns those), and a
/// stored member that is not whole is read as no spans at all, so a later fold cannot lay part of the compile's stretches.
/// </summary>
public class ResolvedSpansReadAndKindTests
{
    private static readonly VideoEditDecisionOutput Decision = new()
    {
        Keep = [new() { FromId = "k1", ToId = "k1" }, new() { FromId = "k2", ToId = "k2" }]
    };

    private static AnchorResolvedSpan Footage(int index, double start, double end, params string[] origins) =>
        new(RunTimelineResolvedSpans.IdOf(index), AnchorResolvedSpanKinds.Footage, 0, start, end, start, 1, origins);

    [Theory]
    [InlineData("generated")]
    [InlineData("seamBridge")]
    [InlineData("coldOpen")]
    [InlineData("endCard")]
    [InlineData("screenContent")]
    public void The_cut_skips_a_non_footage_resolved_span_and_keeps_the_footage_around_it(string kind)
    {
        // Given three resolved spans, the middle one of a kind that is not footage
        AnchorResolvedSpan[] spans = [Footage(0, 0, 1, "k1"), new("rs1", kind, 0, 1, 2, 1, 1, []), Footage(2, 2, 3, "k2")];

        // When the cut is translated from them
        TranslationResult result = CutTranslator.Translate(new TranslatorAuthor(Guid.NewGuid()), Decision, null, spans);

        // Then only the two footage spans become clips
        result.Actions.Where(a => a.Kind == TimelineActionKind.KeepSpans).Select(a => a.Ids[0]).Should().Equal("rs0", "rs2");
        result.Dropped.Should().BeEmpty();
    }

    [Fact]
    public void The_kept_spans_round_trip_through_the_compile_output()
    {
        // Given a compile output with two kept spans
        JsonObject output = [];
        AnchorResolvedSpan[] spans = [Footage(0, 0, 2, "k1", "k2"), Footage(1, 3, 4, "k3")];
        RunTimelineResolvedSpans.Write(output, spans);

        // When it is read back
        IReadOnlyList<AnchorResolvedSpan>? read = RunTimelineResolvedSpans.Read(output.ToJsonString());

        // Then the same spans come back, in play order
        read.Should().NotBeNull();
        read!.Select(s => (s.Id, s.Kind, s.SourceStartSec, s.SourceEndSec, s.OutputStartSec)).Should().Equal(("rs0", "footage", 0.0, 2.0, 0.0), ("rs1", "footage", 3.0, 4.0, 3.0));
        read[0].OriginIds.Should().Equal("k1", "k2");
    }

    [Fact]
    public void No_spans_write_no_member()
    {
        JsonObject output = [];
        RunTimelineResolvedSpans.Write(output, []);
        output.ContainsKey(RunTimelineResolvedSpans.Member).Should().BeFalse();
        RunTimelineResolvedSpans.Read(output.ToJsonString()).Should().BeNull();
    }

    public static IEnumerable<object[]> Unsound() =>
    [
        ["an empty source range", new AnchorResolvedSpan("rs1", "footage", 0, 3, 3, 1, 1, [])],
        ["a reversed source range", new AnchorResolvedSpan("rs1", "footage", 0, 4, 3, 1, 1, [])],
        ["a negative source start", new AnchorResolvedSpan("rs1", "footage", 0, -1, 3, 1, 1, [])],
        ["a negative program start", new AnchorResolvedSpan("rs1", "footage", 0, 2, 3, -1, 1, [])],
        ["no speed", new AnchorResolvedSpan("rs1", "footage", 0, 2, 3, 1, 0, [])],
        ["a negative source", new AnchorResolvedSpan("rs1", "footage", -1, 2, 3, 1, 1, [])],
        ["no kind", new AnchorResolvedSpan("rs1", "", 0, 2, 3, 1, 1, [])],
        ["no id", new AnchorResolvedSpan("", "footage", 0, 2, 3, 1, 1, [])],
        ["a repeated id", new AnchorResolvedSpan("rs0", "footage", 0, 2, 3, 1, 1, [])],
    ];

    [Theory]
    [MemberData(nameof(Unsound))]
    public void A_member_with_one_unsound_span_is_read_as_no_spans_at_all(string what, AnchorResolvedSpan bad)
    {
        // Given a compile output whose second kept span is unsound
        JsonObject output = [];
        RunTimelineResolvedSpans.Write(output, [Footage(0, 0, 1, "k1"), bad]);

        // When it is read back
        IReadOnlyList<AnchorResolvedSpan>? read = RunTimelineResolvedSpans.Read(output.ToJsonString());

        // Then no span is handed to the fold
        read.Should().BeNull(what);
    }

    [Theory]
    [InlineData("""{"resolvedSpans":"not a list"}""")]
    [InlineData("""{"resolvedSpans":[{"id":"rs0","kind":"footage","sourceStartSec":"x"}]}""")]
    [InlineData("""{"resolvedSpans":[]}""")]
    [InlineData("not json")]
    public void A_member_that_cannot_be_read_is_no_spans(string json)
    {
        RunTimelineResolvedSpans.Read(json).Should().BeNull();
    }
}

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>CutOnEvents: a Keep span may begin or end on an offered event; off = unchanged; a real 3 s render cuts on the event frame.</summary>
public partial class RunTimelineFormatTests
{
    private static string EventSpanJson(string fromId, string toId) => JsonSerializer.Serialize(new
    {
        keep = new[] { new { fromId, toId, reason = "keep" } },
        editRationale = "test",
        suggestedTitle = "Test"
    });

    private static PlanFixture EventCutFixture(VideoAnalysisArtifact artifact, bool cutOnEvents = true) =>
        new(artifact) { Config = c => c with { PrePaddingMs = 0, PostPaddingMs = 0, MinSegmentMs = 0, CutOnEvents = cutOnEvents } };

    [Fact]
    public async Task Event_cut_off_changes_nothing_and_an_event_in_a_keep_is_still_unknown()
    {
        VideoAnalysisArtifact artifact = WithEvents(SingleSourceArtifact(10.0), ("e0", 4.0));

        var off = EventCutFixture(artifact, cutOnEvents: false);
        StepExecutionResult refused = await off.RunAsync(EventSpanJson("e0", "s0"));
        refused.Status.Should().Be(StepStatus.Failed);
        ErrorCode(refused).Should().Be("UNKNOWN_ID");

        var withEvents = EventCutFixture(artifact, cutOnEvents: false);
        (await withEvents.RunAsync(BuildDecisionJson("s0"))).Status.Should().Be(StepStatus.Completed);
        var plain = EventCutFixture(SingleSourceArtifact(10.0), cutOnEvents: false);
        (await plain.RunAsync(BuildDecisionJson("s0"))).Status.Should().Be(StepStatus.Completed);
        withEvents.Output!["segments"]!.ToJsonString().Should().Be(plain.Output!["segments"]!.ToJsonString());
        withEvents.Output!["outputDurationSec"]!.ToJsonString().Should().Be(plain.Output!["outputDurationSec"]!.ToJsonString());
        withEvents.Output!.ContainsKey("eventCuts").Should().BeFalse();
        JsonSerializer.Serialize(new RunTimelineStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 1)).Should().NotContain("CutOnEvents");
    }

    [Fact]
    public async Task Event_cut_on_an_unoffered_event_fails_unknown_id()
    {
        VideoAnalysisArtifact artifact = WithEvents(SingleSourceArtifact(10.0), ("e0", 4.0));
        var fixture = EventCutFixture(artifact);

        StepExecutionResult result = await fixture.RunAsync(EventSpanJson("e5", "s0"));

        result.Status.Should().Be(StepStatus.Failed);
        ErrorCode(result).Should().Be("UNKNOWN_ID");
        ErrorCode(await EventCutFixture(artifact).RunAsync(EventSpanJson("s0", "e9"))).Should().Be("UNKNOWN_ID");
    }

    [Fact]
    public async Task Event_cut_backwards_is_an_invalid_span_and_stream_copy_is_a_config_error()
    {
        VideoAnalysisArtifact artifact = WithEvents(SingleSourceArtifact(10.0), ("e0", 4.0), ("e1", 2.0));

        ErrorCode(await EventCutFixture(artifact).RunAsync(EventSpanJson("e0", "e1"))).Should().Be("INVALID_SPAN");

        var copy = new PlanFixture(artifact)
        {
            Config = c => c with { Mode = RunTimelineMode.StreamCopy, AllowKeyframeSnapping = true, CutOnEvents = true }
        };
        ErrorCode(await copy.RunAsync(EventSpanJson("e0", "s0"))).Should().Be("EVENT_CUT_REQUIRE_REENCODE");
    }

    [Fact]
    public void Event_boundary_snaps_to_a_frame_and_prefers_a_silence_gap_only_where_speech_covers_the_event()
    {
        VideoAnalysisArtifact baseArtifact = WithEvents(SingleSourceArtifact(10.0), ("e0", 4.013), ("e1", 8.0));
        VideoAnalysisArtifact spoken = baseArtifact with
        {
            Segments = [new VideoAnalysisSegment("t0", "s0", 3.0, 5.0, "hello there")],
            SilenceSpans = [new VideoAnalysisSilenceSpan("g0", 4.1, 4.3, "s0"), new VideoAnalysisSilenceSpan("g1", 6.0, 6.5, "s0")]
        };

        EventCutBoundaries.TryBoundary(baseArtifact, "e0", _ => 30, out var plain, out _).Should().BeTrue();
        plain.Sec.Should().BeApproximately(4.0, 1e-9, "4.013 s snaps to frame 120");
        plain.Via.Should().Be("event");

        EventCutBoundaries.TryBoundary(spoken, "e0", _ => 30, out var snapped, out _).Should().BeTrue();
        snapped.Sec.Should().BeApproximately(4.2, 1e-9, "speech covers e0, so the cut moves to the middle of the gap 0.087 s away");
        snapped.Via.Should().Be("silence_gap");

        EventCutBoundaries.TryBoundary(spoken, "e1", _ => 30, out var free, out _).Should().BeTrue();
        free.Via.Should().Be("event", "no speech covers e1");

        VideoAnalysisArtifact far = spoken with { SilenceSpans = [new VideoAnalysisSilenceSpan("g0", 4.6, 4.8, "s0")] };
        EventCutBoundaries.TryBoundary(far, "e0", _ => 30, out var tooFar, out _);
        tooFar.Via.Should().Be("event", "a gap further than 0.3 s is not preferred");
    }

}

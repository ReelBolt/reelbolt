#nullable enable
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    [Fact]
    public async Task Render_port_out_of_order_keep_spans_are_sorted_and_reported()
    {
        // Given spans decided later-first
        VideoAnalysisArtifact artifact = BuildArtifact(
            shots: [("s0", 0.0, 10.0), ("s1", 10.0, 20.0), ("s2", 20.0, 30.0)], offeredIds: ["s0", "s1", "s2"]);

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await PlanAndRenderPortAsync(artifact, BuildDecisionJson(("s2", "s2", "later"), ("s0", "s0", "earlier")), cfg => cfg with { MinSegmentMs = 0 });

        // Then the render plays two clips in source order and the plan reports the reorder
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + " " + run.Diagnostics);
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
        var clips = VideoClips(run);
        clips.Should().HaveCount(2);
        clips[0].SourceIn.Should().BeLessThan(clips[1].SourceIn);
        var norm = run.PlanOutput.GetProperty("spanNormalization");
        norm.GetProperty("reordered").GetInt32().Should().BeGreaterThan(0);
        norm.GetProperty("merged").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task Render_port_overlapping_keep_spans_are_merged_and_reported()
    {
        // Given a span [0,20) and a span [15,25) that overlaps it
        VideoAnalysisArtifact artifact = BuildArtifact(
            shots: [("s0", 0.0, 10.0), ("s1", 10.0, 20.0), ("s2", 15.0, 25.0)], offeredIds: ["s0", "s1", "s2"]);

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await PlanAndRenderPortAsync(artifact, BuildDecisionJson(("s0", "s1", "first"), ("s2", "s2", "second")), cfg => cfg with { MinSegmentMs = 0 });

        // Then the render plays one merged clip and the plan reports one merge
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + " " + run.Diagnostics);
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
        VideoClips(run).Should().HaveCount(1);
        run.PlanOutput.GetProperty("spanNormalization").GetProperty("merged").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task Render_port_padding_is_clamped_at_media_boundaries_and_does_not_go_negative_or_past_duration()
    {
        // Given spans touching t=0 and t=duration with 500 ms padding either side
        VideoAnalysisArtifact artifact = BuildArtifact(durationSec: 50.0, shots: [("s0", 0.0, 2.0), ("s1", 48.0, 50.0)], offeredIds: ["s0", "s1"]);

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await PlanAndRenderPortAsync(
            artifact, BuildDecisionJson(("s0", "s0", "start"), ("s1", "s1", "end")),
            cfg => cfg with { PrePaddingMs = 500, PostPaddingMs = 500, MinSegmentMs = 0 });

        // Then no clip starts before the source or reads past its end
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + " " + run.Diagnostics);
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
        var clips = VideoClips(run);
        clips.Should().HaveCount(2);
        clips[0].SourceIn.Should().BeGreaterThanOrEqualTo(0);
        FrameSec(run, clips[^1].SourceIn + clips[^1].RecordOut - clips[^1].RecordIn).Should().BeLessThanOrEqualTo(50.0 + 1e-6);
    }

    [Fact]
    public async Task Render_port_spans_shorter_than_MinSegmentMs_are_dropped()
    {
        // Given a 100 ms span and a 20 s span with MinSegmentMs 250
        VideoAnalysisArtifact artifact = BuildArtifact(durationSec: 100.0, shots: [("s0", 0.0, 0.1), ("s1", 20.0, 40.0)], offeredIds: ["s0", "s1"]);

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await PlanAndRenderPortAsync(
            artifact, BuildDecisionJson(("s0", "s0", "tiny"), ("s1", "s1", "real")),
            cfg => cfg with { MinSegmentMs = 250, PrePaddingMs = 0, PostPaddingMs = 0 });

        // Then the render plays only the long span
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + " " + run.Diagnostics);
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
        VideoClips(run).Should().HaveCount(1);
    }

    [Fact]
    public async Task Render_port_MaxSegments_caps_the_number_of_rendered_segments()
    {
        // Given ten separate 5 s shots all kept and MaxSegments 3
        var shots = Enumerable.Range(0, 10).Select(i => ($"s{i}", (double)i * 10, (double)(i * 10 + 5))).ToArray();
        VideoAnalysisArtifact artifact = BuildArtifact(durationSec: 100.0, shots: shots, offeredIds: shots.Select(s => s.Item1).ToArray());

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await PlanAndRenderPortAsync(
            artifact, BuildDecisionJson(shots.Select(s => (s.Item1, s.Item1, "keep")).ToArray()),
            cfg => cfg with { MaxSegments = 3, PrePaddingMs = 0, PostPaddingMs = 0, MinSegmentMs = 0 });

        // Then the render plays three clips and the plan reports seven dropped over the cap
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + " " + run.Diagnostics);
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
        VideoClips(run).Should().HaveCount(3);
        run.PlanOutput.GetProperty("droppedSegmentsOverCap").GetInt32().Should().Be(7);
    }

    [Fact]
    public async Task Render_port_each_kept_span_is_exactly_its_own_length_with_no_extra_frame()
    {
        // Given ten 1 s shots two seconds apart, all kept with no padding
        var shots = Enumerable.Range(0, 10).Select(i => ($"s{i}", 3.0 * i, 3.0 * i + 1.0)).ToArray();
        VideoAnalysisArtifact artifact = BuildArtifact(durationSec: 3.0 * shots.Length + 2.0, shots: shots, offeredIds: shots.Select(s => s.Item1).ToArray());

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await PlanAndRenderPortAsync(
            artifact, BuildDecisionJson(shots.Select(s => (s.Item1, s.Item1, "keep")).ToArray()),
            cfg => cfg with { PrePaddingMs = 0, PostPaddingMs = 0, MinSegmentMs = 0 });

        // Then every clip is exactly 30 frames, so the cut cannot drift by a frame per span, and the graph never uses the inclusive between()
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + " " + run.Diagnostics);
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
        var clips = VideoClips(run);
        clips.Should().HaveCount(10);
        clips.Select(c => c.RecordOut - c.RecordIn).Should().AllSatisfy(len => len.Should().Be(30));
        run.FilterGraph.Should().NotContain("between(t,");
    }

    [Fact]
    public async Task Render_port_source_with_no_audio_stream_renders_without_an_audio_graph_and_reports_why()
    {
        // Given a source with no audio stream
        VideoAnalysisArtifact artifact = BuildArtifact(shots: [("s0", 0.0, 10.0)], offeredIds: ["s0"]);

        // When the plan is rendered from its run timeline
        using PlanToRenderHarness harness = new() { ArgvProbe = SilentSourceProbe };
        PlanToRenderRun run = await PlanAndRenderPortAsync(
            artifact, BuildDecisionJson(("s0", "s0", "keep")), configureMediaProbe: ProbeSilentSource, harness: harness);

        // Then the render completes, reads no source audio, and the plan reports the audio as not applied
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + " " + run.Diagnostics);
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
        run.FfmpegCalls.SelectMany(a => a).Should().NotContain(a => a.Contains("[0:a]"));
        var audio = run.PlanOutput.GetProperty("audio");
        audio.GetProperty("applied").GetBoolean().Should().BeFalse();
        audio.GetProperty("reason").GetString().Should().Be("no_audio_stream_in_source");
    }

    [Fact]
    public async Task Render_port_source_with_audio_reports_audio_applied()
    {
        // Given a normal source with an audio stream
        VideoAnalysisArtifact artifact = BuildArtifact(shots: [("s0", 0.0, 10.0)], offeredIds: ["s0"]);

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await PlanAndRenderPortAsync(artifact, BuildDecisionJson(("s0", "s0", "keep")));

        // Then the plan reports audio applied
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + " " + run.Diagnostics);
        run.PlanOutput.GetProperty("audio").GetProperty("applied").GetBoolean().Should().BeTrue();
    }
}

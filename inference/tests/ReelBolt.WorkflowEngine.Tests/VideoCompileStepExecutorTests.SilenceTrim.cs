using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing.Silence;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>Run integration of the shared silence planner in the compile's cut planning (docs/video-editing.md "Silence trimming in a run").</summary>
public partial class VideoCompileStepExecutorTests
{
    private static VideoAnalysisArtifact SpeechArtifact(
        (string Id, double Start, double End)[] silences,
        (string Id, double Start, double End)[]? words = null) =>
        BuildArtifact(
            shots: [("s0", 0.0, 10.0)],
            silences: silences,
            words: words ?? [("w0", 0.5, 3.5), ("w1", 6.5, 9.5)],
            offeredIds: ["s0", .. silences.Select(s => s.Id)]);

    private static async Task<(JsonObject Output, List<(double Start, double End)> Spans, IReadOnlyList<string>? Args)> CompileWithSilenceTrimAsync(
        VideoAnalysisArtifact artifact,
        SilencePolicy? policy,
        string? decisionJson = null)
    {
        string decision = decisionJson ?? BuildDecisionJson(("s0", "s0", "keep"));
        StepExecutionContext context = CreateContext(
            artifact, decision, out Mock<IProjectFileWorkspace> workspace,
            configOverride: c => c with
            {
                SnapCutsToSpeech = false,
                PrePaddingMs = 0,
                PostPaddingMs = 0,
                SilenceTrim = policy
            });
        JsonElement edl = default;
        IReadOnlyList<string>? capturedArgs = null;
        StepExecutionResult result = await CreateExecutor(
            workspace,
            edlCaptured: e => edl = e,
            ffmpegArgsCaptured: a => capturedArgs ??= a).ExecuteAsync(context);
        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);

        List<(double Start, double End)> spans = edl.GetProperty("segments").EnumerateArray()
            .Select(s => (s.GetProperty("requestedStartSec").GetDouble(), s.GetProperty("requestedEndSec").GetDouble()))
            .ToList();
        return (JsonNode.Parse(result.Output)!.AsObject(), spans, capturedArgs);
    }

    private static void ShouldSpan(List<(double Start, double End)> spans, double start, double end)
    {
        spans.Should().Contain(s => Math.Abs(s.Start - start) < 0.001 && Math.Abs(s.End - end) < 0.001,
            because: $"expected a kept span [{start}, {end}] in [{string.Join(", ", spans.Select(s => $"({s.Start}, {s.End})"))}]");
    }

    [Fact]
    public async Task Remove_trims_the_whole_gap_out_of_the_kept_span()
    {
        VideoAnalysisArtifact artifact = SpeechArtifact([("g0", 4.0, 6.0)]);

        (JsonObject output, List<(double Start, double End)> spans, _) = await CompileWithSilenceTrimAsync(
            artifact, new SilencePolicy(SilenceTrimMode.Remove));

        spans.Should().HaveCount(2);
        ShouldSpan(spans, 0.0, 4.0);
        ShouldSpan(spans, 6.0, 10.0);
        JsonNode trim = output["silenceTrim"]!;
        trim["applied"]!.GetValue<bool>().Should().BeTrue();
        trim["mode"]!.GetValue<string>().Should().Be("Remove");
        trim["gapsTouched"]!.GetValue<int>().Should().Be(1);
        trim["secondsRemoved"]!.GetValue<double>().Should().Be(2.0);
        trim["sources"]![0]!["source"]!.GetValue<string>().Should().Be("AnalysisFallback");
    }

    [Fact]
    public async Task Cap_keeps_the_max_gap_split_evenly_mid_silence()
    {
        VideoAnalysisArtifact artifact = SpeechArtifact(
            [("g0", 4.0, 8.0)], words: [("w0", 0.5, 3.5), ("w1", 8.5, 9.5)]);

        (JsonObject output, List<(double Start, double End)> spans, _) = await CompileWithSilenceTrimAsync(
            artifact, new SilencePolicy(SilenceTrimMode.Cap, MaxGapMs: 2000));

        spans.Should().HaveCount(3);
        ShouldSpan(spans, 0.0, 4.0);
        ShouldSpan(spans, 5.0, 7.0);
        ShouldSpan(spans, 8.0, 10.0);
        output["silenceTrim"]!["secondsRemoved"]!.GetValue<double>().Should().Be(2.0);
    }

    [Fact]
    public async Task Pad_keeps_the_pad_either_side_of_the_speech()
    {
        VideoAnalysisArtifact artifact = SpeechArtifact(
            [("g0", 4.0, 8.0)], words: [("w0", 0.5, 3.5), ("w1", 8.5, 9.5)]);

        (_, List<(double Start, double End)> spans, _) = await CompileWithSilenceTrimAsync(
            artifact, new SilencePolicy(SilenceTrimMode.Pad, PadMs: 500));

        spans.Should().HaveCount(2);
        ShouldSpan(spans, 0.0, 4.5);
        ShouldSpan(spans, 7.5, 10.0);
    }

    [Fact]
    public async Task Mute_leaves_the_picture_alone_and_silences_the_compiled_output()
    {
        VideoAnalysisArtifact artifact = SpeechArtifact([("g0", 4.0, 6.0)]);

        (JsonObject output, List<(double Start, double End)> spans, IReadOnlyList<string>? args) =
            await CompileWithSilenceTrimAsync(artifact, new SilencePolicy(SilenceTrimMode.Mute));

        spans.Should().ContainSingle();
        ShouldSpan(spans, 0.0, 10.0);
        JsonNode trim = output["silenceTrim"]!;
        trim["mode"]!.GetValue<string>().Should().Be("Mute");
        trim["secondsMuted"]!.GetValue<double>().Should().Be(2.0);
        trim["secondsRemoved"]!.GetValue<double>().Should().Be(0.0);
        trim["muteSpans"]![0]!["startSec"]!.GetValue<double>().Should().Be(4.0);
        trim["muteSpans"]![0]!["endSec"]!.GetValue<double>().Should().Be(6.0);
        args.Should().NotBeNull();
        args!.Should().Contain(a => a.Contains("volume=eval=frame:volume=", StringComparison.Ordinal),
            because: "Mute is an audio-only stage on the cut dialogue");
    }

    [Theory]
    [InlineData(SilenceSides.Before, 1.0, 10.0)]
    [InlineData(SilenceSides.After, 0.0, 8.0)]
    public async Task Sides_select_only_the_gap_on_that_side_of_the_speech(
        SilenceSides sides, double keptStart, double keptEnd)
    {
        VideoAnalysisArtifact artifact = SpeechArtifact(
            [("g0", 0.0, 1.0), ("g1", 8.0, 10.0)],
            words: [("w0", 1.5, 7.5)]);

        (JsonObject output, List<(double Start, double End)> spans, _) = await CompileWithSilenceTrimAsync(
            artifact, new SilencePolicy(SilenceTrimMode.Remove, Sides: sides));

        spans.Should().ContainSingle();
        ShouldSpan(spans, keptStart, keptEnd);
        output["silenceTrim"]!["gapsTouched"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public async Task A_gap_that_would_clip_speech_is_left_alone_and_reported()
    {
        VideoAnalysisArtifact artifact = SpeechArtifact(
            [("g0", 3.5, 4.5)],
            words: [("w0", 3.8, 4.2)]);

        (JsonObject output, List<(double Start, double End)> spans, _) = await CompileWithSilenceTrimAsync(
            artifact, new SilencePolicy(SilenceTrimMode.Remove));

        spans.Should().ContainSingle();
        ShouldSpan(spans, 0.0, 10.0);
        JsonNode trim = output["silenceTrim"]!;
        trim["applied"]!.GetValue<bool>().Should().BeFalse();
        trim["wouldClipSpeechGaps"]!.GetValue<int>().Should().Be(1);
        trim["sources"]![0]!["leftAlone"]![0]!["reason"]!.GetValue<string>().Should().Be("WouldClipSpeech");
        output["warnings"]!.AsArray().Should().Contain(w => w!["code"]!.GetValue<string>() == "silence_trim_would_clip_speech");
    }

    [Fact]
    public async Task Switch_off_adds_no_stage_and_no_report_key()
    {
        VideoAnalysisArtifact artifact = SpeechArtifact([("g0", 4.0, 6.0)]);

        (JsonObject output, List<(double Start, double End)> spans, IReadOnlyList<string>? args) =
            await CompileWithSilenceTrimAsync(artifact, policy: null);

        spans.Should().ContainSingle();
        ShouldSpan(spans, 0.0, 10.0);
        output.ContainsKey("silenceTrim").Should().BeFalse();
        args.Should().NotBeNull();
        args!.Should().NotContain(a => a.Contains("volume=eval=frame:volume=", StringComparison.Ordinal),
            because: "the silence-trim stage must not exist when the policy is off");
    }

    [Fact]
    public async Task A_run_never_rewrites_the_stored_decision_or_the_analysis()
    {
        VideoAnalysisArtifact artifact = SpeechArtifact([("g0", 4.0, 6.0)]);
        string decision = BuildDecisionJson(("s0", "s0", "keep"));
        StepExecutionContext context = CreateContext(
            artifact, decision, out Mock<IProjectFileWorkspace> workspace,
            configOverride: c => c with
            {
                SnapCutsToSpeech = false,
                PrePaddingMs = 0,
                PostPaddingMs = 0,
                SilenceTrim = new SilencePolicy(SilenceTrimMode.Remove)
            });
        JsonElement edl = default;

        StepExecutionResult result = await CreateExecutor(workspace, edlCaptured: e => edl = e).ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        edl.GetProperty("segments").GetArrayLength().Should().Be(2);
        artifact.SilenceSpans.Should().ContainSingle(s => s.Id == "g0" && s.StartSec == 4.0 && s.EndSec == 6.0);
        JsonNode.Parse(decision)!["keep"]!.AsArray().Should().ContainSingle();

        string[] writeMethods =
        [
            nameof(IProjectFileWorkspace.UploadArtifactAsync),
            nameof(IProjectFileWorkspace.UploadBinaryFileAsync),
            nameof(IProjectFileWorkspace.WriteTextFileAsync),
            nameof(IProjectFileWorkspace.RegisterStoredObjectAsync),
            nameof(IProjectFileWorkspace.DeleteArtifactAsync)
        ];
        List<string> written = workspace.Invocations
            .Where(i => writeMethods.Contains(i.Method.Name))
            .SelectMany(i => i.Arguments)
            .Select(a => a?.ToString() ?? string.Empty)
            .ToList();

        written.Should().NotBeEmpty("the compile writes its own artifacts, so this check inspects real calls");
        written.Should().NotContain(a => a.Contains(AnalysisKey, StringComparison.Ordinal),
            because: "the analysis artifact is this run's input and is never rewritten");
        written.Should().NotContain(
            a => a.StartsWith("projects/", StringComparison.Ordinal)
                 && a.EndsWith("timeline.json", StringComparison.OrdinalIgnoreCase),
            because: "the run integration shortens this run's cut list and never writes the stored project document");
    }

    [Fact]
    public async Task Mute_splits_a_range_that_crosses_a_kept_cut_across_both_output_windows()
    {
        VideoAnalysisArtifact artifact = BuildArtifact(
            shots: [("s0", 0.0, 4.5), ("s1", 5.5, 10.0)],
            silences: [("g0", 4.0, 6.0)],
            words: [("w0", 0.5, 3.5), ("w1", 6.5, 9.5)],
            offeredIds: ["s0", "s1", "g0"]);
        string decision = BuildDecisionJson(("s0", "s0", "keep"), ("s1", "s1", "keep"));

        (JsonObject output, _, _) = await CompileWithSilenceTrimAsync(
            artifact, new SilencePolicy(SilenceTrimMode.Mute), decision);

        JsonArray muteSpans = output["silenceTrim"]!["muteSpans"]!.AsArray();
        muteSpans.Should().HaveCount(2);
        muteSpans.Sum(m => m!["endSec"]!.GetValue<double>() - m!["startSec"]!.GetValue<double>())
            .Should().BeApproximately(1.0, 0.01,
                because: "the 4.0-6.0 gap keeps 0.5 s in each of the two kept windows");
    }

    private static Task<StepExecutionResult> CompileExpectingSilenceTrimRefusalAsync(
        VideoAnalysisArtifact artifact,
        SilencePolicy policy,
        VideoCompileMode mode)
    {
        StepExecutionContext context = CreateContext(
            artifact, BuildDecisionJson(("s0", "s0", "keep")), out Mock<IProjectFileWorkspace> workspace,
            configOverride: c => c with
            {
                SnapCutsToSpeech = false,
                PrePaddingMs = 0,
                PostPaddingMs = 0,
                SilenceTrim = policy,
                Mode = mode,
                AllowKeyframeSnapping = true
            });
        return CreateExecutor(workspace).ExecuteAsync(context);
    }

    [Fact]
    public async Task Mute_on_a_pure_stream_copy_is_refused_by_name()
    {
        VideoAnalysisArtifact artifact = SpeechArtifact([("g0", 4.0, 6.0)]);

        StepExecutionResult result = await CompileExpectingSilenceTrimRefusalAsync(
            artifact, new SilencePolicy(SilenceTrimMode.Mute), VideoCompileMode.StreamCopy);

        result.Status.Should().Be(StepStatus.Failed);
        ErrorCode(result).Should().Be("CONFIG_INVALID");
        result.ErrorDetails.Should().Contain("stream copy",
            because: "the refusal names the encode that cannot carry the Mute stage");
    }

    [Fact]
    public async Task Mute_on_a_stream_copy_of_more_than_one_span_reencodes_and_mutes()
    {
        VideoAnalysisArtifact artifact = BuildArtifact(
            shots: [("s0", 0.0, 10.0), ("s1", 12.0, 20.0)],
            silences: [("g0", 4.0, 6.0)],
            offeredIds: ["s0", "s1", "g0"]);
        string decision = BuildDecisionJson(("s0", "s0", "keep"), ("s1", "s1", "keep"));
        StepExecutionContext context = CreateContext(
            artifact, decision, out Mock<IProjectFileWorkspace> workspace,
            configOverride: c => c with
            {
                SnapCutsToSpeech = false,
                PrePaddingMs = 0,
                PostPaddingMs = 0,
                SilenceTrim = new SilencePolicy(SilenceTrimMode.Mute),
                Mode = VideoCompileMode.StreamCopy,
                AllowKeyframeSnapping = true
            });
        IReadOnlyList<string>? capturedArgs = null;

        StepExecutionResult result = await CreateExecutor(
            workspace, ffmpegArgsCaptured: a => capturedArgs ??= a).ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        capturedArgs!.Should().Contain(a => a.Contains("volume=eval=frame:volume=", StringComparison.Ordinal),
            because: "a multi-span StreamCopy is re-encoded and can carry the audio-only Mute");
    }

    [Fact]
    public async Task An_oversized_gap_catalogue_is_refused_as_config_invalid_not_unexpected_error()
    {
        var gaps = Enumerable.Range(0, SilenceTrimmer.MaxGapsPerSource + 1)
            .Select(i => ($"g{i}", i * 0.5, i * 0.5 + 0.4))
            .ToArray();
        VideoAnalysisArtifact artifact = BuildArtifact(
            shots: [("s0", 0.0, 20000.0)],
            silences: gaps,
            offeredIds: ["s0", .. gaps.Select(g => g.Item1)]);

        StepExecutionResult result = await CompileExpectingSilenceTrimRefusalAsync(
            artifact, new SilencePolicy(SilenceTrimMode.Remove), VideoCompileMode.Reencode);

        result.Status.Should().Be(StepStatus.Failed);
        ErrorCode(result).Should().Be("CONFIG_INVALID");
        result.ErrorDetails.Should().Contain(SilenceTrimmer.MaxGapsPerSource.ToString());
    }

    [Fact]
    public void The_run_wide_Mute_range_limit_refuses_a_too_large_aggregate()
    {
        VideoCompileStepExecutor.SilenceTrimMuteRangesExceedRunLimit(VideoCompileStepExecutor.MaxSilenceMuteRanges)
            .Should().BeFalse();
        VideoCompileStepExecutor.SilenceTrimMuteRangesExceedRunLimit(VideoCompileStepExecutor.MaxSilenceMuteRanges + 1)
            .Should().BeTrue();
    }
}

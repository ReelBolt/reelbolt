#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Services.Storage;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    private const double FitShot0StartSec = 0.0;
    private const double FitShot0EndSec = 10.0;
    private const double FitShot1StartSec = 12.0;
    private const double FitShot1EndSec = 20.0;
    private const double FitOutputProgramEndSec = (FitShot0EndSec - FitShot0StartSec) + (FitShot1EndSec - FitShot1StartSec);
    private const double FitLineInShot0StartSec = 2.0;
    private const double FitLineInShot0DurationSec = 3.0;
    private const double FitLineInShot1StartSec = 14.0;
    private const double FitLineInShot1DurationSec = 5.0;
    private const double FitOverflowingLineStartSec = 8.0;
    private const double FitOverflowingLineDurationSec = 5.0;
    private const double FitStartThatRoundsUpToShot0EndSec = 9.9999;

    private static IEnumerable<string> InputsOf(PlanToRenderRun run) =>
        run.EncodeArgv.Select((a, i) => (a, i)).Where(p => p.a == "-i").Select(p => run.EncodeArgv[p.i + 1]);

    private static VideoAnalysisArtifact FitTwoShotArtifact() =>
        BuildArtifact(shots: [("s0", FitShot0StartSec, FitShot0EndSec), ("s1", FitShot1StartSec, FitShot1EndSec)], offeredIds: ["s0", "s1"]);

    private static string FitTwoShotDecision() => BuildDecisionJson(("s0", "s0", "keep"), ("s1", "s1", "keep"));

    [Fact]
    public async Task Voice_fit_a_narration_line_that_runs_into_the_next_lines_shot_reports_a_positive_overflowSec_and_fits_false()
    {
        // Given a line that starts 8s into the first shot and speaks for 5s, and a second line that fits in the second shot
        FitOutputProgramEndSec.Should().BeGreaterThan(FitOverflowingLineStartSec + FitOverflowingLineDurationSec,
            "the line stops inside the kept programme, so measuring to the next line or to the end would call it a fit");
        string voiceover = VoiceFamilyOutputJson(
            VoiceLine("vo1", FitOverflowingLineStartSec, FitOverflowingLineDurationSec, VoiceFamilyLineKeyA),
            VoiceLine("vo2", FitLineInShot1StartSec, 2.0, VoiceFamilyLineKeyB));

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RunVoiceFamilyAsync(FitTwoShotArtifact(), FitTwoShotDecision(), voiceover);

        // Then the render completes and the plan facts the render reads measure the line against the shot it starts in
        VoiceFamilyRenderCompleted(run);
        JsonElement line = VoiceFamilyLines(run).Single(l => l.GetProperty("lineId").GetString() == "vo1");
        JsonElement fit = VoiceFamilyFit(run);
        double expectedOverflowSec = FitOverflowingLineDurationSec - (FitShot0EndSec - FitOverflowingLineStartSec);

        line.GetProperty("outputStartSec").GetDouble().Should().BeApproximately(FitOverflowingLineStartSec, 1e-9);
        line.GetProperty("playDurationSec").GetDouble().Should().BeApproximately(FitOverflowingLineDurationSec, 1e-9);
        line.GetProperty("windowStartSec").GetDouble().Should().BeApproximately(FitShot0StartSec, 1e-9);
        line.GetProperty("windowEndSec").GetDouble().Should().BeApproximately(FitShot0EndSec, 1e-9, "the window ends where the shot the line starts in ends, not at the next line");
        line.GetProperty("windowSec").GetDouble().Should().BeApproximately(FitShot0EndSec - FitOverflowingLineStartSec, 1e-9);
        line.GetProperty("overflowSec").GetDouble().Should().BeApproximately(expectedOverflowSec, 1e-9);
        expectedOverflowSec.Should().BeGreaterThan(0);
        line.GetProperty("fits").GetBoolean().Should().BeFalse();
        line.GetProperty("fitSource").GetString().Should().Be("compile_measured");
        line.TryGetProperty("fit-source", out _).Should().BeFalse("the hyphenated key was removed and must not reappear");

        fit.GetProperty("applicable").GetBoolean().Should().BeTrue();
        fit.GetProperty("measuredLineCount").GetInt32().Should().Be(2);
        fit.GetProperty("overflowLineCount").GetInt32().Should().BeGreaterThanOrEqualTo(1);
        fit.GetProperty("overflowTotalSec").GetDouble().Should().BeApproximately(expectedOverflowSec, 1e-9);
        fit.GetProperty("maxOverflowSec").GetDouble().Should().BeApproximately(expectedOverflowSec, 1e-9);
        fit.GetProperty("unknownWindowLineIds").EnumerateArray().Should().BeEmpty();
    }

    [Fact]
    public async Task Voice_fit_a_narration_line_carries_over_a_cut_into_a_following_shot_with_no_line_of_its_own()
    {
        // Given the only line runs 3s past the cut at 10s into a shot that starts no line of its own
        string voiceover = VoiceFamilyOutputJson(VoiceLine("vo1", FitOverflowingLineStartSec, FitOverflowingLineDurationSec, VoiceFamilyLineKeyA));

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RunVoiceFamilyAsync(FitTwoShotArtifact(), FitTwoShotDecision(), voiceover);

        // Then the window carries over the cut to the end of the line-free shot and the line fits
        VoiceFamilyRenderCompleted(run);
        JsonElement line = VoiceFamilySingleLine(run);
        line.GetProperty("windowStartSec").GetDouble().Should().BeApproximately(FitShot0StartSec, 1e-9);
        line.GetProperty("windowEndSec").GetDouble().Should().BeApproximately(FitOutputProgramEndSec, 1e-9);
        line.GetProperty("carriedShots").GetInt32().Should().Be(1);
        line.GetProperty("overflowSec").GetDouble().Should().Be(0);
        line.GetProperty("fits").GetBoolean().Should().BeTrue();
        VoiceFamilyFit(run).GetProperty("overflowLineCount").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task Voice_fit_narration_lines_that_fit_their_containing_shots_report_overflowSec_zero_and_leave_overflowLineCount_at_zero()
    {
        // Given two lines that each fit the shot they start in
        string voiceover = VoiceFamilyOutputJson(
            VoiceLine("vo1", FitLineInShot0StartSec, FitLineInShot0DurationSec, VoiceFamilyLineKeyA),
            VoiceLine("vo2", FitLineInShot1StartSec, FitLineInShot1DurationSec, VoiceFamilyLineKeyB));
        double expectedWindowSecInShot0 = FitShot0EndSec - FitLineInShot0StartSec;
        double expectedWindowSecInShot1 = FitShot1EndSec - FitLineInShot1StartSec;
        expectedWindowSecInShot0.Should().BeGreaterThan(FitLineInShot0DurationSec);
        expectedWindowSecInShot1.Should().BeGreaterThan(FitLineInShot1DurationSec);

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RunVoiceFamilyAsync(FitTwoShotArtifact(), FitTwoShotDecision(), voiceover);

        // Then both lines measure as fits and nothing overflows
        VoiceFamilyRenderCompleted(run);
        List<JsonElement> lines = VoiceFamilyLines(run).ToList();
        lines.Should().HaveCount(2);
        JsonElement first = lines.Single(l => l.GetProperty("lineId").GetString() == "vo1");
        JsonElement second = lines.Single(l => l.GetProperty("lineId").GetString() == "vo2");
        first.GetProperty("windowSec").GetDouble().Should().BeApproximately(expectedWindowSecInShot0, 1e-9);
        first.GetProperty("overflowSec").GetDouble().Should().Be(0.0);
        first.GetProperty("fits").GetBoolean().Should().BeTrue();
        second.GetProperty("windowSec").GetDouble().Should().BeApproximately(expectedWindowSecInShot1, 1e-9);
        second.GetProperty("overflowSec").GetDouble().Should().Be(0.0);
        second.GetProperty("fits").GetBoolean().Should().BeTrue();

        JsonElement fit = VoiceFamilyFit(run);
        fit.GetProperty("applicable").GetBoolean().Should().BeTrue();
        fit.GetProperty("measuredLineCount").GetInt32().Should().Be(2);
        fit.GetProperty("overflowLineCount").GetInt32().Should().Be(0);
        fit.GetProperty("overflowTotalSec").GetDouble().Should().Be(0.0);
        fit.GetProperty("maxOverflowSec").GetDouble().Should().Be(0.0);
        fit.GetProperty("unknownWindowLineIds").EnumerateArray().Should().BeEmpty();
    }

    [Fact]
    public async Task Voice_fit_a_narration_line_whose_start_rounds_onto_its_shots_end_is_measured_in_that_shot_rather_than_dropped_as_window_not_found()
    {
        // Given a single kept shot and a line whose start rounds, at three decimals, onto the shot's exclusive end
        VideoAnalysisArtifact artifact = BuildArtifact(shots: [("s0", FitShot0StartSec, FitShot0EndSec)], offeredIds: ["s0"]);
        Math.Round(FitStartThatRoundsUpToShot0EndSec, 3).Should().Be(FitShot0EndSec);
        FitStartThatRoundsUpToShot0EndSec.Should().BeLessThan(FitShot0EndSec);
        string voiceover = VoiceFamilyOutputJson(VoiceLine("vo1", FitStartThatRoundsUpToShot0EndSec, 0.5, VoiceFamilyLineKeyA));

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RunVoiceFamilyAsync(artifact, BuildDecisionJson(("s0", "s0", "keep")), voiceover);

        // Then the line is measured in the shot it starts in: an empty window, a full overflow, and the applicable roll-up shape
        VoiceFamilyRenderCompleted(run);
        JsonElement voiceoverNode = VoiceFamilyNode(run);
        voiceoverNode.GetProperty("applied").GetBoolean().Should().BeTrue();
        voiceoverNode.GetProperty("appliedLineCount").GetInt32().Should().Be(1);
        voiceoverNode.GetProperty("lineCount").GetInt32().Should().Be(1);
        JsonElement line = VoiceFamilySingleLine(run);
        line.GetProperty("lineId").GetString().Should().Be("vo1");
        line.GetProperty("windowStartSec").GetDouble().Should().BeApproximately(FitShot0StartSec, 1e-9);
        line.GetProperty("windowEndSec").GetDouble().Should().BeApproximately(FitShot0EndSec, 1e-9);
        line.GetProperty("windowSec").GetDouble().Should().BeApproximately(0.0, 1e-9);
        line.GetProperty("overflowSec").GetDouble().Should().BeApproximately(0.5, 1e-9);
        line.GetProperty("fits").GetBoolean().Should().BeFalse();

        JsonElement fit = VoiceFamilyFit(run);
        fit.GetProperty("applicable").GetBoolean().Should().BeTrue();
        fit.GetProperty("measuredLineCount").GetInt32().Should().Be(1);
        fit.GetProperty("overflowLineCount").GetInt32().Should().Be(1);
        fit.GetProperty("overflowTotalSec").GetDouble().Should().BeApproximately(0.5, 1e-9);
        fit.GetProperty("maxOverflowSec").GetDouble().Should().BeApproximately(0.5, 1e-9);
        fit.GetProperty("unknownWindowLineIds").EnumerateArray().Should().BeEmpty();
        fit.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
            ["applicable", "measuredLineCount", "overflowLineCount", "overflowTotalSec", "maxOverflowSec", "unknownWindowLineIds"]);
        fit.TryGetProperty("reason", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Voice_fit_no_resolved_narration_lines_records_no_resolved_lines_as_the_fit_reason_and_the_film_still_renders()
    {
        // Given three declared lines whose audio is not in storage
        string voiceover = VoiceFamilyOutputJson(
            VoiceLine("vo1", FitLineInShot0StartSec, FitLineInShot0DurationSec, VoiceFamilyLineKeyA),
            VoiceLine("vo2", FitLineInShot1StartSec, FitLineInShot1DurationSec, VoiceFamilyLineKeyB),
            VoiceLine("vo3", FitLineInShot1StartSec, FitLineInShot1DurationSec, VoiceFamilyLineKeyC));

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RunVoiceFamilyAsync(FitTwoShotArtifact(), FitTwoShotDecision(), voiceover, linesAvailable: false);

        // Then the film renders without narration, and the node says declared-and-none-resolved
        VoiceFamilyRenderCompleted(run);
        JsonElement voiceoverNode = VoiceFamilyNode(run);
        voiceoverNode.GetProperty("applied").GetBoolean().Should().BeFalse();
        voiceoverNode.GetProperty("appliedLineCount").GetInt32().Should().Be(0);
        voiceoverNode.GetProperty("lineCount").GetInt32().Should().Be(3);
        voiceoverNode.GetProperty("reason").GetString().Should().Be("all_lines_unavailable");
        JsonElement fit = VoiceFamilyFit(run);
        fit.GetProperty("applicable").GetBoolean().Should().BeFalse();
        fit.GetProperty("reason").GetString().Should().Be("no_resolved_lines");
        fit.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["applicable", "reason"]);
    }

    [Fact]
    public async Task Voice_fit_an_empty_narration_plan_reports_zero_declared_lines_and_leaves_the_all_lines_unavailable_arm_inert()
    {
        // Given a well-formed narration plan with no lines
        string voiceover = VoiceFamilyOutputJson();

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RunVoiceFamilyAsync(FitTwoShotArtifact(), FitTwoShotDecision(), voiceover);

        // Then it is a success that narrates nothing, with its own reason
        VoiceFamilyRenderCompleted(run);
        JsonElement voiceoverNode = VoiceFamilyNode(run);
        voiceoverNode.GetProperty("applied").GetBoolean().Should().BeFalse();
        voiceoverNode.GetProperty("appliedLineCount").GetInt32().Should().Be(0);
        voiceoverNode.GetProperty("lineCount").GetInt32().Should().Be(0);
        voiceoverNode.GetProperty("reason").GetString().Should().Be("no_valid_voiceover_lines");
        voiceoverNode.GetProperty("reason").GetString().Should().NotBe("all_lines_unavailable");
    }

    [Fact]
    public async Task Voice_fit_partially_applied_narration_reports_the_declared_line_count_and_leaves_the_all_lines_unavailable_arm_inert()
    {
        // Given one usable line and one declared line that produced nothing (duration 0, no storage key)
        string voiceover = VoiceFamilyOutputJson(
            VoiceLine("vo1", FitLineInShot0StartSec, FitLineInShot0DurationSec, VoiceFamilyLineKeyA),
            VoiceLine("vo2", FitLineInShot1StartSec, 0.0, null));

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RunVoiceFamilyAsync(FitTwoShotArtifact(), FitTwoShotDecision(), voiceover);

        // Then the declared count includes the unusable line, only the usable one is applied, and no reason is carried
        VoiceFamilyRenderCompleted(run);
        JsonElement voiceoverNode = VoiceFamilyNode(run);
        voiceoverNode.GetProperty("lineCount").GetInt32().Should().Be(2);
        voiceoverNode.GetProperty("appliedLineCount").GetInt32().Should().Be(1);
        voiceoverNode.GetProperty("applied").GetBoolean().Should().BeTrue();
        voiceoverNode.TryGetProperty("reason", out _).Should().BeFalse();
        VoiceFamilySingleLine(run).GetProperty("lineId").GetString().Should().Be("vo1");
    }

    [Fact]
    public async Task Voice_fit_EnableVoiceover_false_emits_no_voiceover_node_and_a_render_graph_untouched_by_the_fit_facts()
    {
        // Given a Voiceover step that is configured but switched off, and the same plan with no Voiceover step at all
        string voiceover = VoiceFamilyOutputJson(VoiceLine("vo1", FitOverflowingLineStartSec, FitOverflowingLineDurationSec, VoiceFamilyLineKeyA));
        PlanToRenderRun baseline = await RunVoiceFamilyAsync(
            FitTwoShotArtifact(), FitTwoShotDecision(), voiceover, cfg => cfg with { EnableVoiceover = false, VoiceoverStepOrder = null });
        List<string> downloaded = [];

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RunVoiceFamilyAsync(
            FitTwoShotArtifact(), FitTwoShotDecision(), voiceover, cfg => cfg with { EnableVoiceover = false },
            configureWorkspace: w => w.Setup(x => x.DownloadStorageKeyToFileAsync(
                    It.IsAny<Guid>(), It.Is<string>(k => k.Contains("/agentFiles/voiceover/", StringComparison.Ordinal)), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback<Guid, string, string, CancellationToken>((_, key, _, _) => downloaded.Add(key))
                .Returns(Task.CompletedTask));

        // Then there is no voiceover node, the render graph is the baseline's, no narration was fetched and no line reached ffmpeg
        VoiceFamilyRenderCompleted(run);
        VoiceFamilyRenderCompleted(baseline);
        run.Plan.Output.Should().NotContain("voiceover");
        run.FilterGraph.Should().Be(baseline.FilterGraph, "EnableVoiceover=false must be the untouched path");
        run.EncodeArgv.Count(a => a == "-i").Should().Be(baseline.EncodeArgv.Count(a => a == "-i"));
        InputsOf(run).Distinct().Should().ContainSingle("the single source clip is the only input file");
        downloaded.Should().BeEmpty("EnableVoiceover=false never resolves a line, so no line is downloaded");
        run.FfmpegCalls.SelectMany(a => a).Select(Path.GetFileName).Should().NotContain(n => n!.StartsWith("voiceover-", StringComparison.Ordinal));
    }
}

#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using AwesomeAssertions;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>What the compile keeps of the whole program (the music level, the fades, each seam) and how the seam family treats it.</summary>
public class ProgramPlanBuildTests
{
    private static VideoCompileStepConfig Config(string json) =>
        JsonSerializer.Deserialize<VideoCompileStepConfig>(json, ReelBolt.Shared.Editing.VideoCompileParityInventory.ConfigJson)!;

    private static readonly VideoCompileStepExecutor.ResolvedSpan[] Spans =
    [
        new(0, 1, 0, 1, 0, 30, OriginKeepFromIds: ["k1"]),
        new(2, 3, 2, 3, 60, 90, OriginKeepFromIds: ["k2"]),
        new(4, 5, 4, 5, 120, 150, OriginKeepFromIds: ["k3", "k3b"])
    ];

    private static readonly VideoEditDecisionOutput Decision = new()
    {
        Keep = [new() { FromId = "k1", ToId = "k1" }, new() { FromId = "k2", ToId = "k2" }, new() { FromId = "k3", ToId = "k3" }]
    };

    private static ResolvedMusic Bed() => new("t", Guid.NewGuid(), "t", "p", 10, 10, 10, false, 0.1, 0.05, 0.3, 0, 0, []);

    [Fact]
    public void Nothing_resolved_keeps_no_plan()
    {
        VideoCompileStepExecutor.BuildProgramPlan(Config("{}"), null, null, [new SeamPlan(0, SeamTreatment.HardCut, 0, 0, "", 0, "off"), new SeamPlan(1, SeamTreatment.HardCut, 0, 0, "", 0, "off")], Spans)
            .Should().BeNull();
    }

    [Fact]
    public void The_music_level_is_kept_only_with_music_and_only_when_it_was_set()
    {
        VideoCompileStepExecutor.BuildProgramPlan(Config("{\"musicGainDb\":-9.5}"), Bed(), null, [], Spans)!.MusicGainDb.Should().Be(-9.5);
        VideoCompileStepExecutor.BuildProgramPlan(Config("{\"musicGainDb\":-9.5}"), null, null, [], Spans).Should().BeNull();
        VideoCompileStepExecutor.BuildProgramPlan(Config("{}"), Bed(), null, [], Spans).Should().BeNull();
    }

    [Fact]
    public void The_fades_are_kept_as_the_compile_resolved_them()
    {
        AnchorProgramPlan plan = VideoCompileStepExecutor.BuildProgramPlan(
            Config("{}"), null, new ProgramFadeResolved(0.5, 1.25, 0.25, 0.75, "white"), [], Spans)!;
        plan.Fade.Should().Be(new AnchorProgramFade(0.5, 1.25, 0.25, 0.75, "white"));
    }

    [Fact]
    public void A_seam_is_kept_against_the_resolved_span_it_leads_into_and_a_cut_is_not_kept()
    {
        AnchorProgramPlan plan = VideoCompileStepExecutor.BuildProgramPlan(
            Config("{}"), null, null,
            [new SeamPlan(0, SeamTreatment.Dissolve, 0.4, 0.4, "fadeblack", 0, "r"), new SeamPlan(1, SeamTreatment.AudioOnly, 0.24, 0, "", 0, "r")], Spans)!;
        plan.Seams.Should().Equal(new AnchorSeam("rs1", "blend", 0.4, 0.4, "fadeblack"), new AnchorSeam("rs2", "audioOnly", 0.24, 0, ""));
        VideoCompileStepExecutor.BuildProgramPlan(Config("{}"), null, null, [new SeamPlan(0, SeamTreatment.HardCut, 0, 0, "", 0, "r")], Spans).Should().BeNull();
    }

    [Fact]
    public void A_seam_that_leads_into_no_resolved_span_is_dropped_by_name_never_left_a_cut()
    {
        TranslationResult result = TransitionParityTranslator.Translate(
            new TranslatorAuthor(Guid.NewGuid()), Decision, Config("{\"transitionPolicy\":\"Auto\",\"shadowOnly\":true}"),
            [new SeamPlan(1, SeamTreatment.Dissolve, 0.4, 0.4, "fade", 0, "r")], [["k1"], ["k2"]]);
        result.Dropped.Should().ContainSingle().Which.Reason.Should().Be(TimelineDropReason.SeamNotPlaced);
        result.Actions.Should().BeEmpty();
    }

    [Fact]
    public void A_seam_into_a_span_no_decision_span_made_is_placed_because_every_resolved_span_is_laid()
    {
        TranslationResult result = TransitionParityTranslator.Translate(
            new TranslatorAuthor(Guid.NewGuid()), Decision, Config("{\"transitionPolicy\":\"Auto\",\"shadowOnly\":true}"),
            [new SeamPlan(0, SeamTreatment.Dissolve, 0.4, 0.4, "fade", 0, "r")], [["k1"], null]);
        result.Dropped.Should().BeEmpty();
        result.Actions.Should().BeEmpty();
    }

    [Fact]
    public void A_matched_seam_is_laid_by_the_cut_itself_and_needs_no_action_of_its_own()
    {
        TranslationResult result = TransitionParityTranslator.Translate(
            new TranslatorAuthor(Guid.NewGuid()), Decision, Config("{\"transitionPolicy\":\"Auto\",\"shadowOnly\":true}"),
            [new SeamPlan(0, SeamTreatment.Dissolve, 0.4, 0.4, "fade", 0, "r")], [["k1"], ["k2"]]);
        result.Dropped.Should().BeEmpty();
        result.Actions.Should().BeEmpty();
    }

    private static IReadOnlyList<SeamPlan> AudioOnly(int count) =>
        [.. Enumerable.Range(0, count).Select(i => new SeamPlan(i, SeamTreatment.AudioOnly, 0.24, 0, "", 0, "r7"))];

    private static VideoCompileStepExecutor.ResolvedSpan[] SpansOf(int count) =>
        [.. Enumerable.Range(0, count).Select(i => new VideoCompileStepExecutor.ResolvedSpan(i * 2.0, i * 2.0 + 1, i * 2.0, i * 2.0 + 1, i * 60, i * 60 + 30, OriginKeepFromIds: [$"k{i}"]))];

    [Theory]
    [InlineData(64, false)]
    [InlineData(65, true)]
    public void The_single_pass_encoder_writes_no_sound_ramp_above_the_cap_and_the_plan_says_so(int seams, bool skipped)
    {
        IReadOnlyList<SeamPlan> plans = AudioOnly(seams);
        VideoCompileStepExecutor.AudioRampSkipped(segmentedEncode: false, plans).Should().Be(skipped);
        AnchorProgramPlan plan = VideoCompileStepExecutor.BuildProgramPlan(Config("{}"), null, null, plans, SpansOf(seams + 1), audioRampSkipped: VideoCompileStepExecutor.AudioRampSkipped(false, plans))!;
        plan.Seams.Count.Should().Be(skipped ? 0 : seams, skipped ? "the compile laid no ramp: plain audio cuts" : "every ramp is laid");
    }

    [Fact]
    public void The_segmented_encoder_ramps_every_span_so_the_cap_does_not_apply_to_it()
    {
        VideoCompileStepExecutor.AudioRampSkipped(segmentedEncode: true, AudioOnly(80)).Should().BeFalse();
    }

    [Fact]
    public void A_cut_of_more_than_eighty_spans_with_the_default_settings_is_capped_to_audio_only_and_lays_no_ramp()
    {
        VideoCompileStepConfig config = Config("{\"transitionPolicy\":\"Auto\"}");
        IReadOnlyList<SeamPlan> plans = SeamTransitionPlanner.Plan([], SpansOf(90), config, true, out bool overCap);
        overCap.Should().BeTrue("the density cap fired");
        plans.Where(p => p.Treatment != SeamTreatment.HardCut).Should().OnlyContain(p => p.Treatment == SeamTreatment.AudioOnly);
        plans.Count(p => p.Treatment == SeamTreatment.AudioOnly).Should().BeGreaterThan(64);
        bool skipped = VideoCompileStepExecutor.AudioRampSkipped(false, plans);
        skipped.Should().BeTrue();
        AnchorProgramPlan plan = VideoCompileStepExecutor.BuildProgramPlan(config, null, null, plans, SpansOf(90), audioRampSkipped: skipped)!;
        plan.Seams.Should().BeEmpty("the compile wrote no ramp, so the timeline lays plain audio cuts");
    }
}

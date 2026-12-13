#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>S14: seam transitions, the voice-over mix and the loudness word through the translators and the fold.</summary>
public class ShadowParityTests
{
    private static readonly TranslatorAuthor Author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly Guid SourceFile = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");

    private static RunTimelineStepConfig Config() => new(1, new ExtractInputRef(ExtractInputSource.Previous), 0);

    private static FootageAnchors Anchors()
    {
        VideoAnalysisMedia media = new(60, 30, 1, 1920, 1080, "h264", "aac");
        VideoAnalysisArtifact artifact = new(
            2, media,
            [new("s1", 0, 10), new("s2", 10, 20), new("s3", 20, 30), new("s4", 30, 40)],
            [], [new VideoAnalysisSegment("t1", null, 1, 4, "hello there")], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: SourceFile)]);
        FootageAnchors anchors = new(artifact, new Dictionary<string, (double, double)> { ["vo0"] = (1, 3), ["p1"] = (2, 4) });
        anchors.AddAsset("p1", new AnchorAsset(new AssetRef(AssetRefKind.ProjectFile, Guid.Parse("aaaaaaaa-0000-0000-0000-000000000004")), 2));
        return anchors;
    }

    private static TimelineAction Act(TimelineActionKind kind, string[] ids, params (string K, string V)[] words) =>
        new(kind, TimelineActionKinds.DefaultLane(kind)!.Value, ids, words.ToDictionary(w => w.K, w => w.V), "", "test", "agent", Author.Step);

    private static TimelineFoldResult Fold(params TimelineAction[] actions)
    {
        FootageAnchors anchors = Anchors();
        ShadowTimelineTarget target = new(Guid.NewGuid(), Guid.NewGuid(), Author.Step, Guid.NewGuid());
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, actions);
        TimelineFoldResult r = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings), [batch]);
        EditTimelineValidator.Validate(
            r.Document,
            new EditTimelineValidationContext(
                target.ProjectId, ShadowTimelineWriter.AssetDurations(r.Document, anchors),
                ShadowTimelineWriter.Owners(anchors, AssetRefKind.ProjectFile, target.ProjectId),
                ShadowTimelineWriter.Owners(anchors, AssetRefKind.StepResult, target.ProjectId))).Violations.Should().BeEmpty();
        return r;
    }

    private static readonly TimelineAction Keep1 = Act(TimelineActionKind.KeepSpans, ["s1", "s2"]);
    private static readonly TimelineAction Keep2 = Act(TimelineActionKind.KeepSpans, ["s4", "s4"]);

    [Fact]
    public void The_new_kinds_are_appended_after_the_existing_ones()
    {
        ((int)TimelineActionKind.SetProgramLoudness).Should().Be((int)TimelineActionKind.DirectScene + 1);
        ((int)TimelineActionKind.SetSeam).Should().Be((int)TimelineActionKind.DirectScene + 3);
        TimelineActionKinds.DefaultLane(TimelineActionKind.SetSeam).Should().Be(TimelineLane.Cut);
        TimelineActionKinds.DefaultLane(TimelineActionKind.SetVoiceoverMix).Should().Be(TimelineLane.Sound);
    }

    [Fact]
    public void Fold_loudness_word_lands_in_the_program_settings_and_an_unknown_word_drops()
    {
        TimelineFoldResult ok = Fold(Act(TimelineActionKind.SetProgramLoudness, [], ("word", "social")));
        ok.Document.Settings.Program!.Loudness.Should().Be("social");
        TimelineFoldResult bad = Fold(Act(TimelineActionKind.SetProgramLoudness, [], ("word", "loud")));
        bad.Dropped.Should().ContainSingle().Which.Reason.Should().Be(TimelineDropReason.SettingRejected);
    }

    [Fact]
    public void Fold_voiceover_mix_sets_the_program_words_and_leaves_the_duck_to_render_time()
    {
        TimelineFoldResult r = Fold(Keep1, Act(TimelineActionKind.PlaceVoiceLine, ["p1"]),
            Act(TimelineActionKind.SetVoiceoverMix, [], ("mode", "duckDialogue"), ("depth", "deep"), ("ramp", "fast")));
        r.Dropped.Should().BeEmpty();
        ProgramIntent program = r.Document.Settings.Program!;
        (program.VoiceOverMode, program.DuckDepth, program.DuckRamp).Should().Be(("duckDialogue", "deep", "fast"));
        r.Document.Tracks.Single(t => t.Name == "A1").Duck.Should().BeNull("the renderer derives the keys from the current voice clips");
    }

    [Fact]
    public void Fold_voiceover_over_music_sets_the_words_and_no_duck()
    {
        TimelineFoldResult r = Fold(Keep1, Act(TimelineActionKind.SetVoiceoverMix, [], ("mode", "overMusic")));
        r.Document.Tracks.Single(t => t.Name == "A1").Duck.Should().BeNull();
    }

    [Fact]
    public void Fold_seam_becomes_a_transition_between_the_two_cut_clips_with_an_audio_seam()
    {
        TimelineFoldResult r = Fold(Keep1, Keep2, Act(TimelineActionKind.SetSeam, ["s4"], ("transition", "dissolve"), ("length", "short")));
        r.Dropped.Should().BeEmpty();
        Transition video = r.Document.Tracks.Single(t => t.Name == "V1").Items.OfType<Transition>().Single();
        video.TransitionType.Should().Be("dissolve");
        (video.RecordOut - video.RecordIn).Should().Be(6);
        r.Document.Tracks.Single(t => t.Name == "A1").Items.OfType<Transition>().Single().AudioRamp.Should().Be("crossfade");
    }

    [Fact]
    public void Fold_seam_on_an_unknown_span_or_word_drops()
    {
        Fold(Keep1, Act(TimelineActionKind.SetSeam, ["s9"], ("transition", "dissolve"))).Dropped.Should().ContainSingle()
            .Which.Reason.Should().Be(TimelineDropReason.AnchorCutAway);
        Fold(Keep1, Keep2, Act(TimelineActionKind.SetSeam, ["s4"], ("transition", "boom"))).Dropped.Should().ContainSingle()
            .Which.Reason.Should().Be(TimelineDropReason.SettingRejected);
    }

    [Fact]
    public void Audio_translator_snaps_numbers_to_words()
    {
        RunTimelineStepConfig config = Config() with { LoudnessTarget = ProgramLoudness.Broadcast, VoiceoverMode = VoiceoverMode.DuckDialogue, VoiceoverDuckDb = -10, VoiceoverDuckRampMs = 300 };
        TranslationResult r = AudioParityTranslator.Translate(Author, config, null);
        r.Actions.Select(a => a.Kind).Should().Equal(TimelineActionKind.SetProgramLoudness, TimelineActionKind.SetVoiceoverMix);
        r.Actions[0].Words["word"].Should().Be("broadcast");
        r.Actions[1].Words.Should().Contain([new KeyValuePair<string, string>("mode", "duckDialogue"), new("depth", "medium"), new("ramp", "medium")]);
        AudioParityTranslator.Translate(Author, Config(), null).Actions.Should().BeEmpty();
    }

    [Fact]
    public void Transition_translator_carries_editor_words_and_drops_what_it_cannot()
    {
        VideoEditDecisionOutput decision = new()
        {
            Keep =
            [
                new VideoEditKeepSpan { FromId = "s1", ToId = "s2" },
                new VideoEditKeepSpan { FromId = "s4", ToId = "s4", Transition = "Crossfade", TransitionSpeed = "fast" },
                new VideoEditKeepSpan { FromId = "s3", ToId = "s3" }
            ]
        };
        TranslationResult off = TransitionParityTranslator.Translate(Author, decision, Config());
        off.Actions.Should().BeEmpty();
        off.Dropped.Should().BeEmpty();

        TranslationResult editor = TransitionParityTranslator.Translate(Author, decision, Config() with { TransitionPolicy = VideoTransitionPolicy.Editor, ProgramFadeInMs = 500 });
        editor.Actions.Should().ContainSingle().Which.Words.Should().Contain([new KeyValuePair<string, string>("transition", "dissolve"), new("length", "short")]);
        editor.Dropped.Should().HaveCount(2).And.OnlyContain(d => d.Reason == TimelineDropReason.PartMissing);
    }

    private static VideoEditDecisionOutput FourSpans() => new()
    {
        Keep =
        [
            new VideoEditKeepSpan { FromId = "s1", ToId = "s1" },
            new VideoEditKeepSpan { FromId = "s2", ToId = "s2" },
            new VideoEditKeepSpan { FromId = "s3", ToId = "s3" },
            new VideoEditKeepSpan { FromId = "s4", ToId = "s4" }
        ]
    };

    private static readonly IReadOnlyList<string>?[] OneToOne = [["s1"], ["s2"], ["s3"], ["s4"]];

    [Fact]
    public void Transition_translator_ports_the_resolved_seam_plans_by_origin_id()
    {
        SeamPlan[] seams =
        [
            new(0, SeamTreatment.SoftCut, 0.3, 0.3, "fade", 0, "R7:default"),
            new(1, SeamTreatment.HardCut, 0, 0, "", 0, "R7:default"),
            new(2, SeamTreatment.WhipBlur, 0.5, 0.5, "hblur", 0, "R5b:panWhip")
        ];
        TranslationResult r = TransitionParityTranslator.Translate(Author, FourSpans(), Config() with { TransitionPolicy = VideoTransitionPolicy.Auto }, seams, OneToOne);
        r.Actions.Select(a => a.Ids[0]).Should().Equal("s2", "s4");
        r.Actions[0].Words.Should().Contain([new KeyValuePair<string, string>("transition", "fade"), new("length", "short")]);
        r.Actions[1].Words.Should().Contain([new KeyValuePair<string, string>("transition", "hblur"), new("length", "medium")]);
        r.Dropped.Should().BeEmpty();
    }

    [Fact]
    public void Transition_translator_never_lets_a_dip_cut_or_an_audio_only_seam_vanish()
    {
        SeamPlan[] seams =
        [
            new(0, SeamTreatment.DipCut, 0.2, 0, "fadeblack", 0, "R4:sectionBreak"),
            new(1, SeamTreatment.AudioOnly, 0.05, 0, "", 0, "policy:audioOnly"),
            new(2, SeamTreatment.HardCut, 0, 0, "", 0, "R7:default")
        ];
        TranslationResult r = TransitionParityTranslator.Translate(Author, FourSpans(), Config() with { TransitionPolicy = VideoTransitionPolicy.Auto }, seams, OneToOne);
        r.Actions.Should().BeEmpty();
        r.Dropped.Should().HaveCount(2).And.OnlyContain(d => d.Reason == TimelineDropReason.PartMissing);
    }

    [Fact]
    public void Transition_translator_matches_by_origin_even_when_the_span_counts_agree_but_the_spans_differ()
    {
        // The compile dropped the too-short s2 and kept s1, s3, s4: three resolved spans, four decision spans.
        IReadOnlyList<string>?[] origins = [["s1"], ["s3"], ["s4"]];
        SeamPlan[] seams = [new(0, SeamTreatment.SoftCut, 0.3, 0.3, "fade", 0, "R7"), new(1, SeamTreatment.Dissolve, 0.5, 0.5, "dissolve", 0, "R7")];
        TranslationResult r = TransitionParityTranslator.Translate(Author, FourSpans(), Config() with { TransitionPolicy = VideoTransitionPolicy.Auto }, seams, origins);
        r.Actions.Select(a => a.Ids[0]).Should().Equal("s3", "s4");

        // Same count of seams as the decision has joins, but a resolved span whose origin the decision does not know: dropped, not misplaced.
        IReadOnlyList<string>?[] unknown = [["s1"], ["s9"], ["s3"], ["s4"]];
        SeamPlan[] three = [seams[0], seams[1], new(2, SeamTreatment.Dissolve, 0.5, 0.5, "dissolve", 0, "R7")];
        TranslationResult u = TransitionParityTranslator.Translate(Author, FourSpans(), Config() with { TransitionPolicy = VideoTransitionPolicy.Auto }, three, unknown);
        u.Actions.Select(a => a.Ids[0]).Should().Equal("s3", "s4");
        u.Dropped.Should().ContainSingle().Which.Reason.Should().Be(TimelineDropReason.PartMissing);

        // Without origins nothing is guessed under Auto.
        TransitionParityTranslator.Translate(Author, FourSpans(), Config() with { TransitionPolicy = VideoTransitionPolicy.Auto }, seams)
            .Dropped.Should().HaveCount(3).And.OnlyContain(d => d.Reason == TimelineDropReason.PartMissing);
    }
}

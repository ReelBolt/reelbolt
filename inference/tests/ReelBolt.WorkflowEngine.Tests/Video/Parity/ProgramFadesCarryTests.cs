#nullable enable
using System;
using System.Linq;
using System.Text.Json;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The program fades from the compile's kept plan to the document's settings, through the translator and the fold (the real-ffmpeg comparison
/// starts from the settings, so this is the link that carries the compile's values there): each length lands in its own field, the colour is
/// kept, a later program word keeps them, and without a kept plan the action is dropped, never guessed.
/// </summary>
public class ProgramFadesCarryTests
{
    private static readonly TranslatorAuthor Author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly Guid SourceFile = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");

    private static RunTimelineStepConfig Config(string json) =>
        JsonSerializer.Deserialize<RunTimelineStepConfig>(json, ReelBolt.Shared.Editing.StoredCompileConfigReader.ConfigJson)!;

    private static FootageAnchors Anchors(AnchorProgramPlan? plan)
    {
        VideoAnalysisMedia media = new(20, 30, 1, 320, 180, "h264", "aac");
        VideoAnalysisArtifact artifact = new(
            2, media, [new("s1", 0, 10), new("s2", 10, 20)], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: SourceFile)]);
        FootageAnchors anchors = new(artifact);
        if (plan is not null) anchors.SetProgramPlan(plan);
        return anchors;
    }

    private static TimelineFoldResult Fold(FootageAnchors anchors, params TimelineAction[] actions)
    {
        ShadowTimelineTarget target = new(Guid.NewGuid(), Guid.NewGuid(), Author.Step, Guid.NewGuid());
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, actions);
        return new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings), [batch]);
    }

    private static readonly AnchorProgramPlan Plan = new(null, new AnchorProgramFade(0.5, 1.25, 0.3, 0.75, "white"), []);

    [Fact]
    public void A_timeline_edition_compile_with_fades_asks_for_them_and_any_other_compile_drops_them_by_name()
    {
        VideoEditDecisionOutput decision = new() { Keep = [new() { FromId = "s1", ToId = "s1" }] };
        TranslationResult edition = TransitionParityTranslator.Translate(Author, decision, Config("""{"shadowOnly":true,"programFadeInMs":500}"""));
        edition.Actions.Should().ContainSingle(a => a.Kind == TimelineActionKind.SetProgramFades);
        edition.Dropped.Should().BeEmpty();

        TranslationResult other = TransitionParityTranslator.Translate(Author, decision, Config("""{"programAudioFadeOutMs":500}"""));
        other.Actions.Should().NotContain(a => a.Kind == TimelineActionKind.SetProgramFades);
        other.Dropped.Should().ContainSingle(d => d.Reason == TimelineDropReason.PartMissing);

        TranslationResult none = TransitionParityTranslator.Translate(Author, decision, Config("""{"shadowOnly":true}"""));
        none.Actions.Should().NotContain(a => a.Kind == TimelineActionKind.SetProgramFades);
    }

    [Fact]
    public void The_fold_writes_each_kept_length_in_its_own_field_and_the_colour()
    {
        TimelineAction fades = TranslatorSupport.Make(Author, TimelineActionKind.SetProgramFades, []);
        TimelineFoldResult r = Fold(Anchors(Plan), fades);
        r.Dropped.Should().BeEmpty();
        r.Document.Settings.Program!.Fades.Should().Be(new ProgramFades(500, 1250, 300, 750, "white"));
    }

    [Fact]
    public void A_later_program_word_keeps_the_fades()
    {
        TimelineFoldResult r = Fold(Anchors(Plan),
            TranslatorSupport.Make(Author, TimelineActionKind.SetProgramFades, []),
            TranslatorSupport.Make(Author, TimelineActionKind.SetProgramLoudness, [], TranslatorSupport.WordsOf(("word", "social"))));
        r.Document.Settings.Program!.Loudness.Should().Be("social");
        r.Document.Settings.Program.Fades.Should().Be(new ProgramFades(500, 1250, 300, 750, "white"));
    }

    [Fact]
    public void Without_a_kept_plan_the_fades_are_dropped_not_guessed()
    {
        TimelineFoldResult r = Fold(Anchors(null), TranslatorSupport.Make(Author, TimelineActionKind.SetProgramFades, []));
        r.Dropped.Should().ContainSingle().Which.Reason.Should().Be(TimelineDropReason.FadeMissing);
        r.Document.Settings.Program?.Fades.Should().BeNull();
    }

    [Fact]
    public void A_refold_from_the_compile_output_lays_the_kept_seam_fades_and_music_level_again()
    {
        AnchorProgramPlan kept = new(-9.5, new AnchorProgramFade(0.5, 1.25, 0.3, 0.75, "white"), [new AnchorSeam("s2", "blend", 0.5, 0.5, "wipeleft")]);
        System.Text.Json.Nodes.JsonObject output = [];
        RunTimelineProgramPlan.Write(output, kept);

        FootageAnchors stored = Anchors(null);
        FootageAnchorsPart.ApplyKept(stored, null, null, RunTimelineProgramPlan.Read(output.ToJsonString()));
        stored.ProgramPlan.Should().NotBeNull("a refold reads the plan the compile kept");

        TimelineFoldResult r = Fold(stored,
            TranslatorSupport.Make(Author, TimelineActionKind.KeepSpans, ["s1", "s1"]),
            TranslatorSupport.Make(Author, TimelineActionKind.KeepSpans, ["s2", "s2"]),
            TranslatorSupport.Make(Author, TimelineActionKind.SetProgramFades, []));
        r.Dropped.Should().BeEmpty();
        r.Document.Settings.Program!.Fades.Should().Be(new ProgramFades(500, 1250, 300, 750, "white"));
        JsonSerializer.Serialize(r.Document, EditTimelineJson.Options).Should().Contain("\"wipeleft\"", "the kept blend is laid with its word");
    }
}

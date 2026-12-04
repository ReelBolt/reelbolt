#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>Phase 2 footage shadow: the translators turn decision outputs into id-and-word actions; the writer is advisory.</summary>
public class ShadowTimelineTests
{
    internal static readonly TranslatorAuthor Author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));

    private sealed class FakeWriter : IRunTimelineWriter
    {
        public List<TimelineCommitRequest> Commits { get; } = [];
        public bool Throw { get; init; }
        public bool Refuse { get; init; }

        public Task<RunTimelineHead> EnsureAsync(Guid executionId, string seedDocumentJson, CancellationToken ct) =>
            Throw ? throw new InvalidOperationException("db down") : Task.FromResult(new RunTimelineHead(executionId, Guid.Empty, 0, 1, seedDocumentJson));

        public Task<TimelineCommitResult> CommitAsync(TimelineCommitRequest request, CancellationToken ct)
        {
            Commits.Add(request);
            return Task.FromResult(Refuse
                ? TimelineCommitResult.Refused(TimelineRefusalReason.ValidatorRefused, request.BaseRevision)
                : new TimelineCommitResult(true, TimelineItemKeys.KeysFor(request.Actions), [], request.BaseRevision + 1));
        }

        public Task<TimelineSupersedeResult> SupersedeAsync(Guid executionId, Guid stepResultId, CancellationToken ct) =>
            Task.FromResult(new TimelineSupersedeResult(TimelineSupersedeOutcome.NothingToSupersede, 0, 0));
    }

    private static VideoCompileStepConfig Config(IReadOnlyList<EventMoveRequest>? moves = null, IReadOnlyList<FlashCueRequest>? flashes = null) =>
        new(1, new ExtractInputRef(ExtractInputSource.Previous), 0) { EventMoves = moves, FlashCues = flashes };

    private static ShadowTimelineTarget Target() => new(Guid.NewGuid(), Guid.NewGuid(), Author.Step, Guid.NewGuid());

    private static bool IsNumber(string w) => double.TryParse(w, out _);

    private static void StringsOnly(IEnumerable<TimelineAction> actions)
    {
        foreach (TimelineAction a in actions)
        {
            a.Lane.Should().Be(TimelineActionKinds.DefaultLane(a.Kind));
            a.Words.Values.Where(IsNumber).Should().BeEmpty();
        }
    }

    [Fact]
    public void Cut_keeps_spans_by_id_and_drops_dynamics_as_no_parity()
    {
        VideoEditDecisionOutput decision = new()
        {
            Keep = [new VideoEditKeepSpan { FromId = "s1", ToId = "s3", Reason = "intro", Transition = "Crossfade" }],
            Dynamics = [new DynamicsEntryOutput { Effect = "PunchIn", AnchorId = "e2" }]
        };

        TranslationResult r = CutTranslator.Translate(Author, decision, [new SpeedRampRequest("e4")]);

        r.Actions.Select(a => a.Kind).Should().Equal(TimelineActionKind.KeepSpans, TimelineActionKind.AddRamp);
        r.Actions[0].Ids.Should().Equal("s1", "s3");
        r.Actions[0].Words["transition"].Should().Be("crossfade");
        r.Dropped.Should().ContainSingle().Which.Reason.Should().Be(TimelineDropReason.NoParity);
        StringsOnly(r.Actions);
    }

    [Fact]
    public void Cut_keeps_the_compiles_spans_and_drops_no_dynamics_entry_they_carry()
    {
        VideoEditDecisionOutput decision = new()
        {
            Keep = [new VideoEditKeepSpan { FromId = "s1", ToId = "s3", Reason = "intro" }],
            Dynamics = [new DynamicsEntryOutput { Effect = "WhipOnBar", AnchorId = "e2" }]
        };
        IReadOnlyList<AnchorResolvedSpan> spans = [new("rs0", AnchorResolvedSpanKinds.Footage, 0, 0, 2, 0, 1, ["s1"])];

        TranslationResult r = CutTranslator.Translate(Author, decision, [], spans);

        r.Actions.Should().ContainSingle().Which.Kind.Should().Be(TimelineActionKind.KeepSpans);
        r.Dropped.Should().BeEmpty("the compile's resolved spans already lay the dynamics speed, strobe and whip");
    }

    [Fact]
    public void Grade_motion_audio_captions_graphics_inserts_translate_to_their_kinds()
    {
        GradeTranslator.Translate(Author, new ColorGradePlanOutput { Look = "Warm", Strength = "Subtle" })
            .Actions.Should().ContainSingle().Which.Words["look"].Should().Be("warm");
        GradeTranslator.Translate(Author, null).Actions.Should().BeEmpty();

        MotionTranslator.Translate(Author, [new EventMoveRequest("e1")], [new FlashCueRequest("e2")])
            .Actions.Select(a => a.Kind).Should().Equal(TimelineActionKind.AddMove, TimelineActionKind.AddFlash);

        ResolvedSfxCue sfx = new("s1", "a1", Guid.NewGuid(), "w", "/tmp/w", 1.0, 0.5, 1, 0.1, "OnBeat");
        TranslationResult audio = AudioTranslator.Translate(Author, null, [sfx]);
        audio.Actions.Should().ContainSingle().Which.Words["timing"].Should().Be("onbeat");

        TranslationResult caps = CaptionsTranslator.Translate(Author, [new ResolvedCaptionCue("vo0", 1, "world", 1, 2), new ResolvedCaptionCue("vo0", 0, "hello", 0, 1)]);
        caps.Actions.Should().ContainSingle().Which.Text.Should().Be("hello world");
    }

    [Fact]
    public async Task Writer_commits_one_batch_per_compile_keyed_to_the_step()
    {
        FakeWriter fake = new();
        ShadowTimelineWriter writer = new(fake, NullLogger.Instance);
        VideoEditDecisionOutput decision = new() { Keep = [new VideoEditKeepSpan { FromId = "s1", ToId = "s2" }] };
        ShadowTimelineInputs inputs = new(decision, Config([new EventMoveRequest("e1")]), new ColorGradePlanOutput { Look = "Cool" }, null, null, null, null, null);

        ShadowTimelineOutcome? outcome = await writer.WriteAsync(Target(), inputs, CancellationToken.None);

        outcome!.Applied.Should().Be(3);
        TimelineCommitRequest commit = fake.Commits.Should().ContainSingle().Subject;
        commit.BaseRevision.Should().Be(0);
        commit.Actions.Should().HaveCount(3);
        commit.WorkflowStepId.Should().Be(Author.Step);
        outcome.Revision.Should().Be(1);
    }

    [Fact]
    public async Task Writer_swallows_failures_and_refusals()
    {
        ShadowTimelineInputs inputs = new(
            new VideoEditDecisionOutput { Keep = [new VideoEditKeepSpan { FromId = "s1", ToId = "s2" }] }, Config(), null, null, null, null, null, null);

        (await new ShadowTimelineWriter(new FakeWriter { Throw = true }, NullLogger.Instance).WriteAsync(Target(), inputs, CancellationToken.None)).Should().BeNull();

        ShadowTimelineOutcome? refused = await new ShadowTimelineWriter(new FakeWriter { Refuse = true }, NullLogger.Instance).WriteAsync(Target(), inputs, CancellationToken.None);
        refused!.Applied.Should().Be(0);
        refused.Refusals.Should().ContainSingle();
    }

    [Fact]
    public async Task Writer_with_nothing_to_translate_never_touches_the_store()
    {
        FakeWriter fake = new() { Throw = true };
        ShadowTimelineOutcome? outcome = await new ShadowTimelineWriter(fake, NullLogger.Instance)
            .WriteAsync(Target(), new ShadowTimelineInputs(null, Config(), null, null, null, null, null, null), CancellationToken.None);
        outcome.Should().BeNull();
        fake.Commits.Should().BeEmpty();
    }

    [Fact]
    public void ShadowTimeline_off_is_omitted_from_the_config_json()
    {
        System.Text.Json.JsonSerializer.Serialize(Config()).Should().NotContain("hadowTimeline");
        System.Text.Json.JsonSerializer.Serialize(Config() with { ShadowTimeline = true }).Should().Contain("\"ShadowTimeline\":true");
    }

    internal static readonly Guid SourceFile = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    internal static readonly Guid MusicFile = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly Guid SfxFile = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000003");

    /// <summary>A recorded-shaped edit-my-video artifact: one 60 s source, shots, speech segments, events, a music track and a sound clip.</summary>
    internal static FootageAnchors EditMyVideoAnchors()
    {
        VideoAnalysisArtifact artifact = EditMyVideoArtifact();
        FootageAnchors anchors = new(artifact, new Dictionary<string, (double, double)> { ["vo0"] = (1, 3), ["p1"] = (2, 4) });
        anchors.AddSpan("r1", new AnchorSpan(AnchorDomain.Source, 12, 16));
        anchors.AddInsert(new AnchorInsert("r1", 12, 16, Guid.Parse("aaaaaaaa-0000-0000-0000-000000000005"),
            [new AnchorInsertCorner(0, 100, 100, 500, 100, 100, 400, 500, 400)]));
        anchors.AddAsset("p1", new AnchorAsset(new AssetRef(AssetRefKind.ProjectFile, Guid.Parse("aaaaaaaa-0000-0000-0000-000000000004")), 2));
        return anchors;
    }

    internal static VideoAnalysisArtifact EditMyVideoArtifact()
    {
        VideoAnalysisMedia media = new(60, 30, 1, 1920, 1080, "h264", "aac");
        VideoAnalysisArtifact artifact = new(
            2, media,
            [new("s1", 0, 10), new("s2", 10, 20), new("s3", 20, 30), new("s4", 30, 40)],
            [], [new VideoAnalysisSegment("t1", null, 1, 4, "hello there")], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: SourceFile)],
            MusicCandidates: [new VideoAnalysisMusicCandidate("m1", MusicFile, "bed.mp3", "audio/mpeg", 1, new VideoAnalysisMusicBeat(120, 0.5, 2, 0, 0, 40, null, null, 1, "mid"))],
            SfxCandidates: [new VideoAnalysisSfxCandidate("x1", SfxFile, "whoosh.wav", "audio/wav", 1)],
            Events: [new VideoAnalysisRenderEvent("e1", "hit", "hit", 150, 5, SourceIndex: 0), new VideoAnalysisRenderEvent("e2", "hit", "hit", 450, 15, SourceIndex: 0)]);
        return artifact;
    }

    private static TimelineAction Act(TimelineActionKind kind, string[] ids, params (string K, string V)[] words) =>
        new(kind, TimelineActionKinds.DefaultLane(kind) ?? TimelineLane.Notes, ids, words.ToDictionary(w => w.K, w => w.V), "", "test", "agent", Author.Step);

    /// <summary>The salt the fold gives a Replace batch with no slot (what <see cref="Fold"/> builds), so keys here are the ones it emits.</summary>
    private static readonly string FoldSalt = TimelineItemKeys.SaltFor(new TimelineBatch(
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, null, null, null, null, TimelineBatchMode.Replace, 0, 1, 1, 0, []));

    internal static TimelineFoldResult Fold(FootageAnchors anchors, params TimelineAction[] actions)
    {
        ShadowTimelineTarget target = Target();
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, actions);
        TimelineFoldResult r = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings), [batch]);
        ValidationResult v = EditTimelineValidator.Validate(
            r.Document,
            new EditTimelineValidationContext(
                target.ProjectId, ShadowTimelineWriter.AssetDurations(r.Document, anchors),
                ShadowTimelineWriter.Owners(anchors, AssetRefKind.ProjectFile, target.ProjectId),
                ShadowTimelineWriter.Owners(anchors, AssetRefKind.StepResult, target.ProjectId)));
        v.Violations.Should().BeEmpty();
        return r;
    }

    private static readonly TimelineAction Keep1 = Act(TimelineActionKind.KeepSpans, ["s1", "s2"], ("transition", "crossfade"));
    private static readonly TimelineAction Keep2 = Act(TimelineActionKind.KeepSpans, ["s4", "s4"]);

    [Fact]
    public void Fold_cut_builds_clips_with_linked_sound_from_the_artifact()
    {
        TimelineFoldResult r = Fold(EditMyVideoAnchors(), Keep1, Keep2);
        r.Dropped.Should().BeEmpty();
        Track v1 = r.Document.Tracks.Single(t => t.Name == "V1");
        v1.Items.Cast<MediaClip>().Select(c => (c.RecordIn, c.RecordOut, c.SourceIn)).Should().Equal((0L, 600L, 0L), (600L, 900L, 900L));
        r.Document.Tracks.Single(t => t.Name == "A1").Items.Should().HaveCount(2);
        v1.Items.Select(c => c.Intent!.AnchorId).Should().Equal("s1", "s4");
    }

    [Fact]
    public void Fold_every_family_lands_on_the_cut_and_the_document_validates()
    {
        TimelineFoldResult r = Fold(
            EditMyVideoAnchors(), Keep1, Keep2,
            Act(TimelineActionKind.AddRamp, ["e1"], ("ramp", "slowmo"), ("strength", "normal"), ("span", "medium")),
            Act(TimelineActionKind.PlaceMusic, ["m1"]),
            Act(TimelineActionKind.PlaceSound, ["x1", "e2"], ("timing", "lead")),
            Act(TimelineActionKind.SetLook, [], ("look", "warm"), ("strength", "subtle"), ("shadows", "lifted")),
            Act(TimelineActionKind.AddMove, ["e1"], ("move", "punchin"), ("intensity", "normal"), ("hold", "medium"), ("easing", "easeinout")),
            Act(TimelineActionKind.AddFlash, ["e1"], ("colour", "warm"), ("strength", "normal"), ("length", "short")),
            Act(TimelineActionKind.PinScreen, ["r1"], ("surface", "flat")),
            Act(TimelineActionKind.AddGraphicAsset, ["p1"], ("kind", "title")),
            new TimelineAction(TimelineActionKind.AddTitle, TimelineLane.Captions, ["vo0"], new Dictionary<string, string> { ["role"] = "caption" }, "hello", "", "a", Author.Step),
            new TimelineAction(TimelineActionKind.AddTitle, TimelineLane.Captions, ["p1"], new Dictionary<string, string> { ["kind"] = "title" }, "Big", "", "a", Author.Step));

        r.Dropped.Should().BeEmpty();
        r.Applied.Should().HaveCount(12);
        string[] tracks = r.Document.Tracks.Select(t => t.Name).ToArray();
        tracks.Should().Contain(["V1", "A1", "Music", "Sfx", "Flash", "Inserts", "Graphics", "Captions", "Titles"]);
        // S13: the ramp retimes the program (a 1 s window at half speed adds 1 s), as constant-rate clips.
        List<MediaClip> v1Clips = r.Document.Tracks.Single(t => t.Name == "V1").Items.Cast<MediaClip>().ToList();
        v1Clips.Should().Contain(c => Math.Abs(c.PlaybackRate - 0.5) < 1e-6);
        v1Clips[^1].RecordOut.Should().Be(930);
        r.Document.Settings.Program!.Grade.Should().Be(new ProgramGrade("warm", "subtle", "lifted", "neutral"));
        tracks.Should().NotContain("Grade");
    }

    [Fact]
    public void Fold_drops_what_the_cut_removed_and_kinds_without_parity()
    {
        TimelineFoldResult r = Fold(
            EditMyVideoAnchors(), Keep2,
            Act(TimelineActionKind.AddFlash, ["e2"], ("colour", "white")),
            Act(TimelineActionKind.AddMove, ["unknown9"]),
            Act(TimelineActionKind.FitToLength, []),
            Act(TimelineActionKind.ApplyRegionEffect, ["e1"], ("effect", "blur")));
        r.Dropped.Select(d => d.Reason).Should().Equal(
            TimelineDropReason.AnchorCutAway, TimelineDropReason.AnchorCutAway, TimelineDropReason.NoParity, TimelineDropReason.NoParity);
    }

    [Fact]
    public void Fold_item_ids_are_the_content_keys_and_stable_across_refolds()
    {
        FootageAnchors anchors = EditMyVideoAnchors();
        TimelineFoldResult first = Fold(anchors, Keep1, Keep2);
        TimelineFoldResult second = Fold(anchors, Keep1, Keep2);

        IReadOnlyList<string> keys = TimelineItemKeys.KeysFor([Keep1, Keep2], FoldSalt);
        Item[] clips = [.. first.Document.Tracks.Single(t => t.Name == "V1").Items];
        clips.Select(c => TimelineFold.KeyOf(c.Id)).Should().Equal(keys);
        clips.Select(c => c.Id).Should().Equal(second.Document.Tracks.Single(t => t.Name == "V1").Items.Select(c => c.Id));
        first.Applied.Should().Equal(keys);
    }

    [Fact]
    public void A_program_setting_written_after_the_look_keeps_the_grade_words()
    {
        TimelineFoldResult r = Fold(EditMyVideoAnchors(), Keep1, Keep2,
            Act(TimelineActionKind.SetLook, [], ("look", "warm"), ("strength", "subtle")),
            Act(TimelineActionKind.SetProgramLoudness, [], ("word", "social")));

        r.Document.Settings.Program!.Loudness.Should().Be("social");
        r.Document.Settings.Program!.Grade.Should().NotBeNull().And.Be(new ProgramGrade("warm", "subtle", "neutral", "neutral"));
    }

    [Fact]
    public void Fold_remove_of_a_missing_item_is_target_gone_and_remove_unlinks_the_sound()
    {
        FootageAnchors anchors = EditMyVideoAnchors();
        string key = TimelineItemKeys.KeysFor([Keep1], FoldSalt)[0];
        TimelineFoldResult r = Fold(anchors, Keep1, Keep2,
            Act(TimelineActionKind.RemoveItem, [Guid.NewGuid().ToString()]),
            Act(TimelineActionKind.RemoveItem, [TimelineFold.ItemIdOf(key).ToString()]));
        r.Dropped.Should().ContainSingle().Which.Reason.Should().Be(TimelineDropReason.TargetGone);
        r.Document.Tracks.Single(t => t.Name == "V1").Items.Should().ContainSingle();
        r.Document.Tracks.Single(t => t.Name == "A1").Items.Should().ContainSingle();
    }

    [Fact]
    public void TimelineItemIds_round_trip_the_key_and_the_companion()
    {
        string key = TimelineItemKeys.Key(Author.Step, TimelineActionKind.KeepSpans, ["s1", "s2"], 0);
        Guid id = TimelineItemIds.ItemIdOf(key, 3);
        TimelineItemIds.KeyOf(id).Should().Be(key);
        TimelineItemIds.CompanionOf(id).Should().Be(3);
        TimelineItemIds.ItemIdOf(key).Should().Be(TimelineItemIds.ItemIdOf(key));
    }

    [Fact]
    public void Fold_cleans_control_and_bidi_text_so_the_document_validates()
    {
        TimelineAction title = new(TimelineActionKind.AddTitle, TimelineLane.Captions, ["p1"], new Dictionary<string, string>(),
            "Big\u0007 \u202Etitle\u2066 ok", "", "a", Author.Step);
        TimelineFoldResult r = Fold(EditMyVideoAnchors(), title);
        r.Dropped.Should().BeEmpty();
        ((TitleClip)r.Document.Tracks.Single(t => t.Name == "Titles").Items.Single()).Text.Should().Be("Big title ok");
    }

    [Fact]
    public void Fold_drops_an_unknown_word_as_one_typed_action_and_keeps_the_rest()
    {
        TimelineFoldResult r = Fold(
            EditMyVideoAnchors(), Keep1,
            Act(TimelineActionKind.AddMove, ["e1"], ("move", "teleport")),
            Act(TimelineActionKind.AddFlash, ["e1"], ("colour", "warm")),
            Act(TimelineActionKind.SetLook, [], ("look", "sepia-from-the-future")));
        r.Dropped.Select(d => d.Reason).Should().Equal(TimelineDropReason.ValidatorRefused, TimelineDropReason.ValidatorRefused);
        r.Applied.Should().HaveCount(2);
    }

    [Fact]
    public void Fold_a_none_look_is_a_noop_and_does_not_mask_a_real_drop_elsewhere()
    {
        TimelineAction noneLook = Act(TimelineActionKind.SetLook, [], ("look", "none"), ("strength", "subtle"));
        TimelineAction brokenCaption = new(
            TimelineActionKind.AddTitle, TimelineLane.Captions, ["s404"],
            new Dictionary<string, string> { ["role"] = "caption" }, "hello", "test", "agent", Author.Step);

        TimelineFoldResult r = Fold(EditMyVideoAnchors(), Keep1, noneLook, brokenCaption);

        r.Dropped.Should().ContainSingle().Which.Reason.Should().Be(TimelineDropReason.AnchorCutAway,
            "the genuine cut-away drop still counts; only the None look stopped dropping");
        r.Document.Settings.Program.Should().BeNull("a None look writes no grade at all");
        WorkflowStep compile = new() { StepType = StepType.VideoCompile };
        WorkflowStep render = new() { StepType = StepType.TimelineRender, TimelineRenderConfigJson = """{"version":1,"useRunTimeline":true}""" };
        ReelBolt.WorkflowEngine.Execution.StepExecutors.VideoCompileStepExecutor.ShadowMustFail([compile, render], new ShadowTimelineOutcome(1, r.Dropped, 1, [])).Should().BeTrue();
    }

    [Fact]
    public void FootageAnchors_survives_duplicate_shot_ids_and_a_null_id_never_throws_from_TryCreate()
    {
        VideoAnalysisArtifact good = EditMyVideoArtifact();
        VideoAnalysisArtifact dup = good with { Shots = [.. good.Shots, new VideoAnalysisShot("s1", 40, 50)] };
        FootageAnchors.TryCreate(dup, null).Should().NotBeNull();
        VideoAnalysisArtifact bad = good with { Shots = [.. good.Shots, new VideoAnalysisShot(null!, 40, 50)] };
        Action create = () => FootageAnchors.TryCreate(bad, null);
        create.Should().NotThrow();
    }

    [Fact]
    public async Task A_seam_into_a_stretch_no_resolved_span_lays_is_refused_by_name()
    {
        VideoCompileStepConfig config = System.Text.Json.JsonSerializer.Deserialize<VideoCompileStepConfig>(
            """{"transitionPolicy":"Auto","shadowOnly":true,"shadowTimeline":true}""", VideoCompileParityInventory.ConfigJson)!;
        VideoEditDecisionOutput decision = new() { Keep = [new VideoEditKeepSpan { FromId = "s1", ToId = "s1" }] };
        ShadowTimelineInputs inputs = new(decision, config, null, null, null, null, null, null,
            Seams: [new SeamPlan(0, SeamTreatment.Dissolve, 0.4, 0.4, "fade", 0, "r")], SpanOrigins: [["s1"]]);

        ShadowTimelineOutcome? outcome = await new ShadowTimelineWriter(new FakeWriter(), NullLogger.Instance).WriteAsync(Target(), inputs, CancellationToken.None);

        outcome!.Dropped.Should().ContainSingle(d => d.Reason == TimelineDropReason.SeamNotPlaced);
        WorkflowStep compile = new() { StepType = StepType.VideoCompile };
        WorkflowStep render = new() { StepType = StepType.TimelineRender, TimelineRenderConfigJson = """{"version":1,"useRunTimeline":true}""" };
        ReelBolt.WorkflowEngine.Execution.StepExecutors.VideoCompileStepExecutor.ShadowMustFail([compile, render], outcome).Should().BeTrue("the new engine does not render a seam as a plain cut");
        ReelBolt.WorkflowEngine.Execution.StepExecutors.VideoCompileStepExecutor.ShadowFailureCode(outcome).Should().Be("RENDER_PART_UNSUPPORTED");
        ReelBolt.WorkflowEngine.Execution.StepExecutors.VideoCompileStepExecutor.ShadowMustFail([compile], outcome).Should().BeFalse("off the new engine the shadow stays advisory");
        ReelBolt.WorkflowEngine.Execution.StepExecutors.VideoCompileStepExecutor.ShadowFailureCode(new ShadowTimelineOutcome(1, [], 1, ["refused"])).Should().Be("RENDER_NOT_WRITTEN");
    }
}


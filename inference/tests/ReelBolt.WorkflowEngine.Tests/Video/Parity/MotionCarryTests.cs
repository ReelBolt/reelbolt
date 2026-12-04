#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The carry of the compile's resolved motion into the run timeline: every reframe the compile resolved is an action named by
/// its id, and the fold lays its own keys (zoom, centre, easing) on the cut clip under its window. Dropping the carry (the
/// action or its anchors) leaves the clip untransformed, so each test fails when the carry is dropped.
/// </summary>
public class MotionCarryTests
{
    private static readonly TranslatorAuthor Author = ShadowTimelineTests.Author;
    private static readonly Guid SourceFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000011");

    private static VideoAnalysisArtifact Artifact()
    {
        VideoAnalysisMedia media = new(2, 30, 1, 320, 180, "h264", "aac");
        return new VideoAnalysisArtifact(
            2, media, [new("s1", 0, 2)], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: SourceFile)]);
    }

    private static FootageAnchors AnchorsWith(IReadOnlyList<AnchorReframe> reframes)
    {
        FootageAnchors anchors = new(Artifact());
        anchors.SetReframes(reframes);
        return anchors;
    }

    private static VideoReframe PunchIn() => new(
        0, 1.0, 1.5,
        [
            new ReframeKeyframe(0, 1.0, 0.5, 0.5, ReframeEasing.EaseInOut),
            new ReframeKeyframe(0.12, 1.25, 0.5, 0.5, ReframeEasing.Hold),
            new ReframeKeyframe(0.4, 1.0, 0.5, 0.5, ReframeEasing.Linear)
        ]);

    private static AnchorReframe Resolved(VideoReframe reframe) => AnchorReframe.From(VideoReframe.Validate([reframe]).Normalized).Single();

    private static TimelineAction Act(TimelineActionKind kind, params string[] ids) =>
        new(kind, TimelineActionKinds.DefaultLane(kind) ?? TimelineLane.Notes, ids, new Dictionary<string, string>(), "", "test", "agent", Author.Step);

    [Fact]
    public void A_resolved_reframe_is_one_apply_action_named_by_its_id_and_the_raw_move_has_none()
    {
        AnchorReframe reframe = Resolved(PunchIn());
        TranslationResult carried = MotionTranslator.Translate(Author, [new EventMoveRequest("e1")], null, [reframe]);
        carried.Actions.Should().ContainSingle().Which.Kind.Should().Be(TimelineActionKind.ApplyReframe);
        carried.Actions[0].Ids.Should().Equal(reframe.Id);
        carried.Actions[0].Words.Should().BeEmpty();

        MotionTranslator.Translate(Author, [new EventMoveRequest("e1")], null, null)
            .Actions.Should().ContainSingle().Which.Kind.Should().Be(TimelineActionKind.AddMove);
    }

    [Fact]
    public void The_fold_lays_the_compile_reframe_as_transform_keys_on_the_cut_clip()
    {
        AnchorReframe reframe = Resolved(PunchIn());
        TimelineFoldResult folded = ShadowTimelineTests.Fold(
            AnchorsWith([reframe]), Act(TimelineActionKind.KeepSpans, "s1", "s1"), Act(TimelineActionKind.ApplyReframe, reframe.Id));

        folded.Dropped.Should().BeEmpty(because: string.Join(",", folded.Dropped.Select(d => d.Reason)));
        MediaClip clip = folded.Document.Tracks.Single(t => t.Name == "V1").Items.Should().ContainSingle().Which.Should().BeOfType<MediaClip>().Subject;

        clip.Transform.Should().NotBeNull();
        clip.Transform!.Scale!.Keys!.Select(k => k.Frame).Should().Equal(30L, 34L, 42L);
        clip.Transform.Scale.Keys.Select(k => k.Value).Should().Equal(1.0, 1.25, 1.0);
        clip.Transform.Scale.Keys[0].Interp.Should().Be(InterpKind.Smoothstep);
        clip.Transform.Scale.Keys[1].Interp.Should().Be(InterpKind.Step);
        clip.Transform.Scale.Keys[2].Interp.Should().Be(InterpKind.Linear);
        clip.Transform.PositionX.Should().BeNull();
        clip.Transform.PositionY.Should().BeNull();
        clip.ReframeZoompan.Should().NotBeNull("the render lays the compile's own key times, not the whole-frame transform keys");
        clip.ReframeZoompan!.StartSec.Should().BeApproximately(1.0, 1e-9);
        clip.ReframeZoompan.Keys.Select(k => Math.Round(k.AtSec, 6)).Should().Equal(0.0, 0.12, 0.4);
    }

    [Fact]
    public void The_reframe_centre_becomes_the_layer_offset_that_puts_it_on_the_canvas_middle()
    {
        VideoReframe offCentre = new(
            0, 1.0, 1.6,
            [
                new ReframeKeyframe(0, 1.0, 0.5, 0.5, ReframeEasing.Linear),
                new ReframeKeyframe(0.5, 2.0, 0.25, 0.5, ReframeEasing.Linear)
            ]);
        AnchorReframe reframe = Resolved(offCentre);
        TimelineFoldResult folded = ShadowTimelineTests.Fold(
            AnchorsWith([reframe]), Act(TimelineActionKind.KeepSpans, "s1", "s1"), Act(TimelineActionKind.ApplyReframe, reframe.Id));

        MediaClip clip = folded.Document.Tracks.Single(t => t.Name == "V1").Items.OfType<MediaClip>().Single();
        clip.Transform!.PositionX!.Keys!.Single(k => k.Frame == 45).Value.Should().BeApproximately(2.0 * (0.5 - 0.25), 1e-9);
    }

    [Fact]
    public void Dropping_the_reframe_carry_leaves_the_cut_clip_untransformed()
    {
        AnchorReframe reframe = Resolved(PunchIn());
        TimelineFoldResult folded = ShadowTimelineTests.Fold(AnchorsWith([reframe]), Act(TimelineActionKind.KeepSpans, "s1", "s1"));
        folded.Document.Tracks.Single(t => t.Name == "V1").Items.OfType<MediaClip>().Single().Transform.Should().BeNull();
    }

    [Fact]
    public void A_reframe_whose_window_the_cut_does_not_keep_drops_by_name()
    {
        AnchorReframe outside = Resolved(PunchIn()) with { StartSec = 5.0, EndSec = 5.5 };
        TimelineFoldResult folded = ShadowTimelineTests.Fold(
            AnchorsWith([outside]), Act(TimelineActionKind.KeepSpans, "s1", "s1"), Act(TimelineActionKind.ApplyReframe, outside.Id));
        folded.Dropped.Should().ContainSingle().Which.Reason.Should().Be(TimelineDropReason.AnchorCutAway);
    }

    [Fact]
    public async Task A_new_engine_compile_commits_its_resolved_reframe_and_the_fold_lays_its_keys()
    {
        ShadowAnchorsRegistry registry = new();
        VideoCompileMediaOverlayShadowTests.FoldingWriter writer = new(registry);
        VideoAnalysisArtifact artifact = ReelCompileFixture.SingleSourceArtifact(10.0) with
        {
            Sources = [new VideoAnalysisSourceInfo(0, "k", new VideoAnalysisMedia(10, 30, 1, 1920, 1080, "h264", "aac"), ProjectFileId: SourceFile)]
        };
        ReelCompileFixture fixture = new(artifact) { TimelineWriter = writer, AnchorsRegistry = registry };
        fixture.OtherSteps.Add(new WorkflowStep
        {
            Id = Guid.NewGuid(),
            StepOrder = 9,
            StepType = StepType.TimelineRender,
            TimelineRenderConfigJson = $"{{\"{RunTimelineConfigKeys.UseRunTimeline}\":true}}"
        });
        fixture.Config = c => c with
        {
            PrePaddingMs = 0,
            PostPaddingMs = 0,
            ShadowTimeline = true,
            ShadowOnly = true,
            Reframes = [PunchIn()]
        };

        StepExecutionResult result = await fixture.RunAsync(ReelCompileFixture.DecisionJson("s0"));

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        writer.Actions.Should().Contain(a => a.Kind == TimelineActionKind.ApplyReframe);
        writer.Folded.Should().NotBeNull();
        MediaClip clip = writer.Folded!.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().First(c => c.Transform is not null);
        clip.Transform!.Scale!.Keys!.Select(k => k.Frame).Should().Equal(30L, 34L, 42L);
        clip.ReframeZoompan.Should().NotBeNull();
        clip.ReframeZoompan!.Keys.Select(k => Math.Round(k.AtSec, 6)).Should().Equal(0.0, 0.12, 0.4);
    }

    [Fact]
    public async Task With_the_shadow_off_a_motion_compile_writes_no_run_timeline_and_keeps_its_own_path()
    {
        ShadowAnchorsRegistry registry = new();
        VideoCompileMediaOverlayShadowTests.FoldingWriter writer = new(registry);
        VideoAnalysisArtifact artifact = ReelCompileFixture.SingleSourceArtifact(10.0) with
        {
            Sources = [new VideoAnalysisSourceInfo(0, "k", new VideoAnalysisMedia(10, 30, 1, 1920, 1080, "h264", "aac"), ProjectFileId: SourceFile)]
        };
        ReelCompileFixture fixture = new(artifact) { TimelineWriter = writer, AnchorsRegistry = registry };
        fixture.Config = c => c with { PrePaddingMs = 0, PostPaddingMs = 0, Reframes = [PunchIn()] };

        StepExecutionResult result = await fixture.RunAsync(ReelCompileFixture.DecisionJson("s0"));

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        writer.Actions.Should().BeEmpty("the shadow, and so the motion carry, runs only with shadowTimeline on");
        writer.Folded.Should().BeNull();
        result.Output.Should().NotContain("reframeZoompan");
    }

    [Fact]
    public void A_default_compile_config_is_not_a_new_engine_step_so_the_switch_off_leaves_it_alone()
    {
        VideoCompileStepConfig defaults = System.Text.Json.JsonSerializer.Deserialize<VideoCompileStepConfig>(
            "{}", VideoCompileParityInventory.ConfigJson)!;
        defaults.ShadowTimeline.Should().BeFalse();
        defaults.ShadowOnly.Should().BeFalse();
        ReelBolt.Shared.Workflows.Apps.NewEngine.UsesNewEngineConfig(StepType.VideoCompile, null, """{"version":1,"reframes":[{"sourceIndex":0}]}""")
            .Should().BeFalse();
    }

    [Fact]
    public void A_marked_clip_keeps_its_reframe_track_through_a_censor_trim()
    {
        ReframeZoompanTrack track = new(
            1.0, 1.5,
            [new ReframeZoompanKey(0, 1.0, 0.5, 0.5, "EaseInOut"), new ReframeZoompanKey(0.4, 1.25, 0.5, 0.5, "Hold")]);
        MediaClip clip = new(
            Guid.NewGuid(), "clip", 30, 90, new AssetRef(AssetRefKind.ProjectFile, SourceFile), ReframeZoompan: track);

        MediaClip trimmed = TimelineFold.Rebuilt(clip, clip.Id, 40, 80, 40, 0, 0, null);

        trimmed.ReframeZoompan.Should().Be(track, "a rebuilt clip carries every property of the clip it came from");
    }

    [Fact]
    public void An_open_ended_reframe_runs_to_the_end_of_the_cut_clip()
    {
        VideoReframe open = new(
            0, 1.0, null,
            [new ReframeKeyframe(0, 1.0, 0.5, 0.5, ReframeEasing.EaseInOut), new ReframeKeyframe(0.2, 1.25, 0.5, 0.5, ReframeEasing.Hold)]);
        AnchorReframe reframe = Resolved(open);
        reframe.OpenEnded.Should().BeTrue();

        TimelineFoldResult folded = ShadowTimelineTests.Fold(
            AnchorsWith([reframe]), Act(TimelineActionKind.KeepSpans, "s1", "s1"), Act(TimelineActionKind.ApplyReframe, reframe.Id));

        MediaClip clip = folded.Document.Tracks.Single(t => t.Name == "V1").Items.OfType<MediaClip>().Single();
        clip.ReframeZoompan.Should().NotBeNull();
        clip.ReframeZoompan!.EndSec.Should().BeApproximately(2.0, 1e-6, "the compile holds the last framing to the end of the span");
        clip.ReframeZoompan.Keys.Select(k => Math.Round(k.AtSec, 6)).Should().Equal(0.0, 0.2);
    }

    [Fact]
    public void A_reframe_track_survives_a_ramp_ripple_split_rebased_to_each_piece()
    {
        ReframeZoompanTrack track = new(
            1.0, 1.6,
            [new ReframeZoompanKey(0, 1.0, 0.5, 0.5, "EaseInOut"), new ReframeZoompanKey(0.4, 1.25, 0.5, 0.5, "Hold")]);
        MediaClip clip = new(Guid.NewGuid(), "clip", 0, 300, new AssetRef(AssetRefKind.ProjectFile, SourceFile), ReframeZoompan: track);
        EditTimeline document = new(
            Guid.NewGuid(), Guid.NewGuid(), "doc",
            new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            [new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [clip])], []);

        EditTimeline rippled = RampRipple.Apply(document, RampTimeline.Build(10, [new RampWindow(2, 4, 0.5)]));
        List<MediaClip> pieces = [.. rippled.Tracks.SelectMany(t => t.Items).OfType<MediaClip>()];

        pieces.Should().HaveCountGreaterThan(1, "the ramp blades the clip");
        List<MediaClip> carrying = [.. pieces.Where(p => p.ReframeZoompan is not null)];
        carrying.Should().NotBeEmpty("the pieces under the reframe window keep it");
        foreach (MediaClip piece in carrying)
        {
            ReframeZoompanTrack sliced = piece.ReframeZoompan!;
            sliced.Keys.Should().NotBeEmpty("the ripple must not empty the key list");
            sliced.StartSec.Should().BeGreaterThanOrEqualTo(0, "a piece's window never starts before the piece");
            sliced.EndSec.Should().BeGreaterThan(sliced.StartSec);
            sliced.Keys.Should().OnlyContain(k => k.AtSec >= 0);
        }
    }

    [Fact]
    public void A_reframed_clip_split_by_a_ramp_folds_and_passes_the_validator()
    {
        MediaClip clip = new(Guid.NewGuid(), "clip", 0, 300, new AssetRef(AssetRefKind.ProjectFile, SourceFile), ReframeZoompan: Track(1.0, 1.6));
        EditTimeline rippled = RampRipple.Apply(Document(clip), RampTimeline.Build(10, [new RampWindow(2, 4, 0.5)]));

        ValidationResult result = ValidateDocument(rippled);

        result.IsValid.Should().BeTrue("a reframed clip split by a ramp validates: " + string.Join("; ", result.Violations.Select(v => $"{v.Path}: {v.Message}")));
    }

    private static ReframeZoompanTrack Track(double start, double end) => new(
        start, end,
        [new ReframeZoompanKey(0, 1.0, 0.5, 0.5, "EaseInOut"), new ReframeZoompanKey(0.4, 1.25, 0.5, 0.5, "Hold")]);

    private static EditTimeline Document(MediaClip clip)
    {
        Guid trackId = Guid.NewGuid();
        return new EditTimeline(
            Guid.NewGuid(), Guid.NewGuid(), "doc",
            new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            [new Track(trackId, TrackKind.Video, "V1", null, 64, false, true, false, false, null, [clip])], []);
    }

    private static ValidationResult ValidateDocument(EditTimeline document)
    {
        AssetRef asset = new(AssetRefKind.ProjectFile, SourceFile);
        return EditTimelineValidator.Validate(
            document,
            new EditTimelineValidationContext(
                document.ProjectId,
                new Dictionary<AssetRef, long> { [asset] = 600 },
                new Dictionary<Guid, Guid> { [SourceFile] = document.ProjectId },
                new Dictionary<Guid, Guid>()));
    }

    [Fact]
    public void Two_different_reframes_never_share_a_cached_region()
    {
        AssetRef asset = new(AssetRefKind.ProjectFile, SourceFile);
        MediaClip First() => new(Guid.NewGuid(), "c", 0, 90, asset, ReframeZoompan: Track(1.0, 1.6));
        MediaClip Other() => new(Guid.NewGuid(), "c", 0, 90, asset, ReframeZoompan: Track(1.1, 1.7));
        MediaClip Same() => new(Guid.NewGuid(), "c", 0, 90, asset, ReframeZoompan: Track(1.0, 1.6));
        Dictionary<AssetRef, LocalAsset> assets = new()
        {
            [asset] = new LocalAsset("/tmp/source.mp4", "k", new MediaProbeResult(3, 30, 1, 320, 180, "h264", null, null))
        };
        ResolvedRenderTarget target = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master),
            Document(First()).Settings);
        string HashOf(MediaClip clip) =>
            RegionRecipeHasher.Hash(SegmentPlanner.Plan(Document(clip), null).Regions[0], target, assets, "f");

        HashOf(First()).Should().Be(HashOf(Same()), "one reframe hashes the same every time");
        HashOf(First()).Should().NotBe(HashOf(Other()), "a different reframe window cannot share a mezzanine");
    }

    [Fact]
    public void A_carried_reframe_with_a_crop_border_or_source_rotation_is_refused_by_name()
    {
        MediaClip clip = new(Guid.NewGuid(), "c", 0, 90, new AssetRef(AssetRefKind.ProjectFile, SourceFile),
            SourceRotation: 90, ReframeZoompan: Track(1.0, 1.6));

        ValidationResult result = ValidateDocument(Document(clip));

        result.IsValid.Should().BeFalse();
        result.Violations.Should().Contain(v => v.Path.Contains("reframeZoompan") && v.Message.Contains("cannot be combined"));
    }

    [Theory]
    [InlineData(0.0, 2.0, double.NaN, true)]
    [InlineData(1.0, 2.0, 100.0, true)]
    [InlineData(1.0, 2.0, 1.25, false)]
    public void A_carried_reframe_is_server_validated(double start, double end, double zoom, bool invalid)
    {
        ReframeZoompanTrack track = new(
            start, end,
            [new ReframeZoompanKey(0, zoom, 0.5, 0.5, "EaseInOut"), new ReframeZoompanKey(0.3, zoom, 0.5, 0.5, "Linear")]);
        MediaClip clip = new(Guid.NewGuid(), "c", 0, 90, new AssetRef(AssetRefKind.ProjectFile, SourceFile), ReframeZoompan: track);

        ValidateDocument(Document(clip)).IsValid.Should().Be(!invalid);
    }

    [Fact]
    public void A_carried_reframe_with_null_keys_or_unordered_times_is_refused_not_thrown()
    {
        MediaClip noKeys = new(Guid.NewGuid(), "c", 0, 90, new AssetRef(AssetRefKind.ProjectFile, SourceFile),
            ReframeZoompan: new ReframeZoompanTrack(1.0, 2.0, null!));
        MediaClip unordered = new(Guid.NewGuid(), "c", 0, 90, new AssetRef(AssetRefKind.ProjectFile, SourceFile),
            ReframeZoompan: new ReframeZoompanTrack(1.0, 2.0,
                [new ReframeZoompanKey(0.3, 1.2, 0.5, 0.5, "Linear"), new ReframeZoompanKey(0.1, 1.2, 0.5, 0.5, "Linear")]));

        ValidateDocument(Document(noKeys)).IsValid.Should().BeFalse();
        ValidateDocument(Document(unordered)).IsValid.Should().BeFalse();
    }

    [Fact]
    public void The_smoothstep_the_compile_eases_with_is_the_timeline_s_own_curve()
    {
        KeyframeExpressionBuilder.Ease(InterpKind.Smoothstep, "u").Should().Be("((u)*(u)*(3-2*(u)))");
    }
}

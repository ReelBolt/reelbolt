#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The compile's resolved region effects are carried to the run timeline (effect, strength, feather, opacity, target tracks and window) and the
/// fold lays them on the cut clips its masks follow; with the carry dropped the action drops instead of guessing a mask. The blur branch therefore
/// renders on the new engine.
/// </summary>
public class RegionEffectsCarryTests
{
    private static readonly Guid ProjectId = Guid.Parse("12121212-1212-4212-8212-121212121212");
    private static readonly Guid Analysis = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly AssetRef Asset = new(AssetRefKind.ProjectFile, Guid.Parse("aaaaaaaa-0000-4000-8000-000000000012"), null);

    private sealed class CarryAnchors(AssetRef? asset, IReadOnlyList<AnchorRegionEffect>? effects, int validSource = 0) : ITimelineAnchors
    {
        public EditTimelineSettings? Settings => null;
        public AnchorSpan? Resolve(string id) => id == "w0" ? new AnchorSpan(AnchorDomain.Program, 0.5, 1.0) : null;
        public AnchorAsset? SourceAsset(int sourceIndex) => asset is null || sourceIndex != validSource ? null : new AnchorAsset(asset, 10);
        public AnchorAsset? Asset(string id) => null;
        public IReadOnlyList<AnchorAsset> KnownAssets => [];
        public IReadOnlyList<AnchorRegionEffect>? RegionEffects => effects;
        public bool RegionEffectsTrusted => true;
    }

    private static Guid TrackId(string name) => new(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes("track:" + name)));

    private static EditTimeline Seed(AssetRef asset)
    {
        EditTimelineSettings settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);
        MediaClip clip = new(Guid.NewGuid(), "clip", 0, 30, asset, 0, 1.0, true);
        return new EditTimeline(Guid.NewGuid(), ProjectId, "doc", settings,
            [new Track(TrackId("V1"), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [clip])], [], null, null, null);
    }

    private static TimelineAction RegionAction() =>
        new(TimelineActionKind.ApplyRegionEffect, TimelineLane.Effects, ["re0"],
            new Dictionary<string, string> { ["effect"] = "blur" }, "", "", nameof(ReelBolt.Shared.Data.Models.StepType.VideoCompile), Guid.NewGuid());

    private static TimelineFoldResult Fold(EditTimeline seed, ITimelineAnchors anchors, params TimelineAction[] actions)
    {
        TimelineBatch batch = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, actions);
        return new TimelineFold(new TimelinePrimitives(), anchors).Fold(seed, [batch]);
    }

    private static AnchorRegionEffect BlurCarried() =>
        new("re0", "blur", false, 0.6, 6, 0.75, Analysis.ToString(),
            [new AnchorRegionTrack(0, ["g1"], [new AnchorWindow(0, 1)])], 0.2, 0.8);

    [Fact]
    public void A_carried_effect_folds_onto_the_cut_clip_with_its_feather_opacity_tracks_and_window()
    {
        TimelineFoldResult folded = Fold(Seed(Asset), new CarryAnchors(Asset, [BlurCarried()]), RegionAction());

        folded.Dropped.Should().BeEmpty("the carry lays the effect, so the run on the new engine is whole");
        MediaClip clip = folded.Document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Single();
        RegionClipEffect effect = clip.RegionEffects.Should().ContainSingle().Subject;
        effect.Effect.Should().Be("blur");
        effect.Strength.Should().Be(0.6);
        effect.Opacity.Should().Be(0.75);
        effect.Mask.FeatherPx.Should().Be(6);
        effect.Mask.TrackIds.Should().Equal("g1");
        effect.Mask.AnalysisStepResultId.Should().Be(Analysis);
        effect.FromId.Should().NotBeNull();
        effect.ToId.Should().NotBeNull();
        folded.Document.Markers.Select(m => m.Name).Should().BeEquivalentTo("re0from", "re0to");
        folded.Document.Markers.First(m => m.Name == "re0from").Frame.Should().Be(6);
        folded.Document.Markers.First(m => m.Name == "re0to").Frame.Should().Be(24);
    }

    [Fact]
    public void Without_the_carry_the_action_drops_instead_of_guessing_a_mask()
    {
        TimelineFoldResult folded = Fold(Seed(Asset), new CarryAnchors(Asset, null), RegionAction());

        folded.Dropped.Should().ContainSingle().Which.Reason.Should().Be(TimelineDropReason.PartMissing);
        folded.Document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Single().RegionEffects.Should().BeNull();
    }

    [Fact]
    public void A_held_off_effect_is_laid_with_a_name_no_marker_carries_so_the_renderer_holds_it_off()
    {
        AnchorRegionEffect held = BlurCarried() with { FromSec = null, ToSec = null, Never = true };
        TimelineFoldResult folded = Fold(Seed(Asset), new CarryAnchors(Asset, [held]), RegionAction());

        folded.Dropped.Should().BeEmpty();
        RegionClipEffect effect = folded.Document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Single().RegionEffects!.Single();
        folded.Document.Markers.Should().NotContain(m => m.Name == effect.FromId);
    }

    [Fact]
    public void The_compile_kept_effects_carry_every_number_the_fold_needs()
    {
        RunTimelinePlanner.ResolvedRegionMask mask = new(
            "g1", "cat", 0, null, [new RegionMaskWindow(0.2, 0.8, 0.2, 0.8, 0.2, null)],
            "/tmp/mask.mkv", "projects/p/agentFiles/segmentation-g1.mkv", "abc", 0.5, 0, 0, 5, 20, 30, 30.0);
        ResolvedRegionEffect effect = new(
            "cat", [0], RegionEffect.Blur, true, 1.5, 6, 0.75, new RegionEffectWindow(0.2, 0.8));

        IReadOnlyList<AnchorRegionEffect> kept = RunTimelinePlanner.BuildAnchorRegionEffects([effect], [mask], Analysis);

        AnchorRegionEffect entry = kept.Should().ContainSingle().Subject;
        entry.Key.Should().Be("re0");
        entry.Effect.Should().Be("blur");
        entry.Invert.Should().BeTrue();
        entry.Strength.Should().Be(1.5);
        entry.FeatherPx.Should().Be(6);
        entry.Opacity.Should().Be(0.75);
        entry.AnalysisStepResultId.Should().Be(Analysis.ToString());
        entry.Tracks.Should().ContainSingle();
        entry.Tracks[0].SourceIndex.Should().Be(0);
        entry.Tracks[0].TrackIds.Should().Equal("g1");
        entry.Tracks[0].Windows.Should().ContainSingle().Which.StartSec.Should().Be(0.2);
        entry.FromSec.Should().Be(0.2);
        entry.ToSec.Should().Be(0.8);
        entry.Never.Should().BeFalse();
    }

    [Fact]
    public void The_translator_emits_one_action_per_kept_effect_and_none_without_a_carry()
    {
        TranslationResult carried = RegionEffectTranslator.Translate(new TranslatorAuthor(Guid.NewGuid()), [BlurCarried()]);
        carried.Actions.Should().ContainSingle().Which.Kind.Should().Be(TimelineActionKind.ApplyRegionEffect);
        carried.Actions[0].Ids.Should().Equal("re0");

        RegionEffectTranslator.Translate(new TranslatorAuthor(Guid.NewGuid()), null).Actions.Should().BeEmpty();
    }

    [Fact]
    public void The_kept_member_round_trips_and_the_compile_output_reads_it_back()
    {
        System.Text.Json.Nodes.JsonObject output = [];
        RunTimelineRegionEffects.Write(output, [BlurCarried()]);

        IReadOnlyList<AnchorRegionEffect>? read = RunTimelineRegionEffects.Read(output.ToJsonString());

        read.Should().ContainSingle();
        read![0].Effect.Should().Be("blur");
        read[0].Opacity.Should().Be(0.75);
        read[0].Tracks[0].TrackIds.Should().Equal("g1");
    }

    private static ValidationResult Validate(EditTimeline document, IEnumerable<string> tracks) =>
        EditTimelineValidator.Validate(document, new EditTimelineValidationContext(
            ProjectId,
            new Dictionary<AssetRef, long> { [Asset] = 30 },
            new Dictionary<Guid, Guid> { [Asset.ProjectFileId!.Value] = ProjectId },
            new Dictionary<Guid, Guid>(),
            SegmentationTrackIds: new Dictionary<Guid, IReadOnlySet<string>> { [Analysis] = tracks.ToHashSet(StringComparer.Ordinal) }));

    [Fact]
    public void A_carried_effect_with_strength_over_one_folds_unchanged_and_validates()
    {
        AnchorRegionEffect carried = BlurCarried() with { Strength = 1.5 };
        TimelineFoldResult folded = Fold(Seed(Asset), new CarryAnchors(Asset, [carried]), RegionAction());

        folded.Dropped.Should().BeEmpty();
        RegionClipEffect effect = folded.Document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Single().RegionEffects!.Single();
        effect.Strength.Should().Be(1.5, "the compile clamps at 2, so the timeline must not clamp 1.5 to 1");
        Validate(folded.Document, ["g1"]).IsValid.Should().BeTrue();
    }

    [Fact]
    public void A_carried_effect_with_sixteen_tracks_folds_them_all_and_validates()
    {
        string[] tracks = [.. Enumerable.Range(1, 16).Select(i => "g" + i)];
        AnchorRegionEffect carried = BlurCarried() with { Tracks = [new AnchorRegionTrack(0, tracks, [new AnchorWindow(0, 1)])] };
        TimelineFoldResult folded = Fold(Seed(Asset), new CarryAnchors(Asset, [carried]), RegionAction());

        folded.Dropped.Should().BeEmpty();
        RegionClipEffect effect = folded.Document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Single().RegionEffects!.Single();
        effect.Mask.TrackIds.Should().Equal(tracks, "a dropped track would leave an object un-anonymised");
        Validate(folded.Document, tracks).IsValid.Should().BeTrue();
    }

    [Fact]
    public void The_censor_window_still_withholds_the_picture_a_carried_effect_would_cover()
    {
        TimelineAction withhold = new(TimelineActionKind.WithholdPicture, TimelineLane.Effects, ["w0"],
            new Dictionary<string, string>(), "", "", nameof(ReelBolt.Shared.Data.Models.StepType.VideoCompile), Guid.NewGuid());

        TimelineFoldResult folded = Fold(Seed(Asset), new CarryAnchors(Asset, [BlurCarried()]), RegionAction(), withhold);

        folded.Dropped.Should().BeEmpty();
        List<MediaClip> clips = [.. folded.Document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>()];
        clips.Should().NotBeEmpty().And.OnlyContain(c => c.RecordOut <= 15, "no original picture plays inside the withheld window");
        clips.Should().OnlyContain(c => c.RegionEffects != null && c.RegionEffects.Count == 1, "the carried effect stays on the picture that remains");
    }

    [Fact]
    public void A_carried_effect_with_a_track_the_cut_cannot_place_fails_rather_than_skipping_it()
    {
        AnchorRegionEffect partial = BlurCarried() with
        {
            Tracks =
            [
                new AnchorRegionTrack(0, ["g1"], [new AnchorWindow(0, 1)]),
                new AnchorRegionTrack(9, ["g9"], [new AnchorWindow(0, 1)])
            ]
        };

        TimelineFoldResult folded = Fold(Seed(Asset), new CarryAnchors(Asset, [partial]), RegionAction());

        folded.Dropped.Should().ContainSingle().Which.Reason.Should().Be(TimelineDropReason.AnchorCutAway, "no anonymised group may be left unplaced by a partial carry");
    }

    [Fact]
    public void A_carried_effect_naming_a_track_the_analysis_does_not_hold_is_refused()
    {
        VideoAnalysisMedia media = new(10, 30, 1, 320, 180, "h264", null);
        VideoAnalysisArtifact artifact = new(
            2, media, [new("s0", 0, 10)], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: Asset.ProjectFileId)],
            SegmentationTracks: [new VideoSegmentationTrack("g1", 0, "the plate", 0, 10, 300, 30, 1, 0.9, "masks/g1.mask", "hash", "model")]);
        FootageAnchors anchors = new(artifact);
        anchors.SetReframes([]);
        anchors.SetRegionEffects([BlurCarried() with { Tracks = [new AnchorRegionTrack(0, ["g9"], [new AnchorWindow(0, 1)])] }]);

        anchors.RegionEffectsTrusted.Should().BeFalse("g9 is not one of the analysis's tracks");
        TimelineFoldResult folded = Fold(Seed(Asset), anchors, RegionAction());
        folded.Dropped.Should().ContainSingle().Which.Reason.Should().Be(TimelineDropReason.PartMissing);
    }

    private sealed class UntrustedAnchors(AssetRef asset, IReadOnlyList<AnchorRegionEffect> effects) : ITimelineAnchors
    {
        public EditTimelineSettings? Settings => null;
        public AnchorSpan? Resolve(string id) => null;
        public AnchorAsset? SourceAsset(int sourceIndex) => new(asset, 10);
        public AnchorAsset? Asset(string id) => null;
        public IReadOnlyList<AnchorAsset> KnownAssets => [];
        public IReadOnlyList<AnchorRegionEffect>? RegionEffects => effects;
    }

    [Fact]
    public void Region_effect_trust_fails_closed_and_an_unchecked_carry_is_refused()
    {
        ((ITimelineAnchors)new NoTimelineAnchors()).RegionEffectsTrusted.Should().BeFalse("an implementation that did no artifact check is not trusted");

        TimelineFoldResult folded = Fold(Seed(Asset), new UntrustedAnchors(Asset, [BlurCarried()]), RegionAction());
        folded.Dropped.Should().ContainSingle().Which.Reason.Should().Be(TimelineDropReason.PartMissing, "an unchecked carry may not lay an anonymising mask");
    }

    [Fact]
    public void A_carried_effect_must_bind_to_the_verified_analysis_and_each_tracks_source()
    {
        VideoAnalysisMedia media = new(10, 30, 1, 320, 180, "h264", null);
        VideoAnalysisArtifact artifact = new(
            2, media, [new("s0", 0, 10)], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: Asset.ProjectFileId)],
            SegmentationTracks: [new VideoSegmentationTrack("g1", 0, "the plate", 0, 10, 300, 30, 1, 0.9, "masks/g1.mask", "hash", "model")]);

        FootageAnchors wrongAnalysis = new(artifact);
        wrongAnalysis.SetRegionEffects([BlurCarried()], Guid.NewGuid());
        wrongAnalysis.RegionEffectsTrusted.Should().BeFalse("the verified analysis is not the one the effect names");

        FootageAnchors wrongSource = new(artifact);
        wrongSource.SetRegionEffects([BlurCarried() with { Tracks = [new AnchorRegionTrack(1, ["g1"], [new AnchorWindow(0, 1)])] }]);
        wrongSource.RegionEffectsTrusted.Should().BeFalse("g1 lives on source 0, not 1");

        FootageAnchors bound = new(artifact);
        bound.SetRegionEffects([BlurCarried()], Analysis);
        bound.RegionEffectsTrusted.Should().BeTrue("the id and the track's source both bind to the artifact");
    }

    [Fact]
    public void A_refolded_effect_moves_its_window_markers_instead_of_keeping_a_stale_one()
    {
        TimelineFoldResult once = Fold(Seed(Asset), new CarryAnchors(Asset, [BlurCarried()]), RegionAction());
        once.Dropped.Should().BeEmpty();
        Marker first = once.Document.Markers.Single(m => m.Name.EndsWith("from", StringComparison.Ordinal));
        first.Frame.Should().Be(6, "0.2 s on the 30 fps grid");

        TimelineFoldResult again = Fold(once.Document, new CarryAnchors(Asset, [BlurCarried() with { FromSec = 0.5 }]), RegionAction());
        again.Dropped.Should().BeEmpty();
        Marker moved = again.Document.Markers.Single(m => m.Name.EndsWith("from", StringComparison.Ordinal));
        moved.Frame.Should().Be(15, "the refold moves the compile-owned marker to the new window");
    }

    [Fact]
    public void The_kept_plan_is_a_member_of_its_own_so_the_compiles_edl_regionEffects_node_is_kept()
    {
        System.Text.Json.Nodes.JsonObject output = new()
        {
            ["regionEffects"] = new System.Text.Json.Nodes.JsonObject { ["enabled"] = true, ["applied"] = true }
        };
        RunTimelineRegionEffects.Write(output, [BlurCarried()]);

        output["regionEffects"]!["enabled"]!.GetValue<bool>().Should().BeTrue("the compile's own EDL node is untouched");
        RunTimelineRegionEffects.Read(output.ToJsonString()).Should().ContainSingle();
    }
}

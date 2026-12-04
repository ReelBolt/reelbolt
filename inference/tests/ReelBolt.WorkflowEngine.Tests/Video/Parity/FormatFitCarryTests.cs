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
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The run timeline starts on the compile's canvas and lays every cut clip through the compile's own fit plan:
/// a fixed format's platform size, each source's Crop/Subject crop or Pad, the SourceFits overrides, the blurred
/// fill under a padded clip and the muted source sound. Removing the carry leaves the document on the source's
/// own size with no fit, which the tests below also check.
/// </summary>
public class FormatFitCarryTests
{
    private static readonly Guid ProjectId = Guid.Parse("44444444-4444-4444-8444-444444444444");
    private static readonly Guid FirstFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000010");
    private static readonly Guid SecondFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000011");

    private static readonly VideoAnalysisMedia Landscape = new(4, 30, 1, 320, 180, "h264", "aac");
    private static readonly VideoAnalysisMedia Portrait = new(4, 30, 1, 180, 320, "h264", "aac");

    private static VideoAnalysisArtifact Artifact(VideoAnalysisRect? subject = null)
    {
        VideoAnalysisShot first = new("s0", 0, 2);
        if (subject is { } located) first = first with { Subject = located };
        return new(
        2, Landscape,
        [first, new("s1", 0, 2)], [], [], [], [],
        new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
        Sources:
        [
            new VideoAnalysisSourceInfo(0, "a", Landscape, ProjectFileId: FirstFile),
            new VideoAnalysisSourceInfo(1, "b", Portrait, ProjectFileId: SecondFile)
        ]);
    }

    private static VideoEditDecisionOutput Decision() => new()
    {
        Keep = [new VideoEditKeepSpan { FromId = "s0", ToId = "s0" }, new VideoEditKeepSpan { FromId = "s1", ToId = "s1" }]
    };

    private static (EditTimeline Document, FootageAnchors Anchors) Fold(VideoCompileStepConfig config, bool carry, VideoAnalysisRect? subject = null)
    {
        VideoAnalysisArtifact artifact = Artifact(subject);
        FootageAnchors anchors = new(artifact);
        IReadOnlyList<AnchorResolvedSpan> kept =
        [
            new("rs0", AnchorResolvedSpanKinds.Footage, 0, 0, 2, 0, 1, ["s0"]),
            new("rs1", AnchorResolvedSpanKinds.Footage, 1, 0, 2, 2, 1, ["s1"])
        ];
        anchors.SetResolvedSpans(kept);
        if (carry)
        {
            AnchorCanvasFit? fit = RunTimelineCanvasFit.Build(config, artifact, kept, null, null, out string? error);
            error.Should().BeNull();
            anchors.SetCanvasFit(fit!);
        }

        TranslatorAuthor author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
        ShadowTimelineTarget target = new(Guid.NewGuid(), ProjectId, author.Step, Guid.NewGuid());
        TranslationResult cut = CutTranslator.Translate(author, Decision(), null, kept);
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, cut.Actions);
        TimelineFoldResult fold = new TimelineFold(new TimelinePrimitives(), anchors)
            .Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings), [batch]);
        fold.Dropped.Should().BeEmpty();
        return (fold.Document, anchors);
    }

    private static IReadOnlyList<MediaClip> CutClips(EditTimeline document) =>
        [.. document.Tracks.Where(t => t.Name == TimelineFold.VideoTrack).SelectMany(t => t.Items).OfType<MediaClip>().OrderBy(c => c.RecordIn)];

    [Fact]
    public void A_vertical_format_starts_the_document_on_the_compiles_canvas_and_crops_a_landscape_clip()
    {
        VideoCompileStepConfig config = new VideoCompileStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 1) with
        {
            OutputFormat = VideoOutputFormat.Vertical,
            OutputFit = VideoOutputFit.Crop
        };

        (EditTimeline carried, _) = Fold(config, carry: true);
        carried.Settings.Width.Should().Be(1080);
        carried.Settings.Height.Should().Be(1920);

        MediaClip landscape = CutClips(carried)[0];
        landscape.Transform.Should().NotBeNull("a 16:9 clip covers a 9:16 canvas by scaling up and centring");
        landscape.Transform!.Scale!.Value.Should().BeApproximately(1920.0 / 180.0 / (1080.0 / 320.0), 0.001);
        landscape.Transform!.PositionX!.Value.Should().Be(0);
        landscape.Transform!.PositionY!.Value.Should().Be(0);

        MediaClip portrait = CutClips(carried)[1];
        portrait.Transform.Should().BeNull("a clip already in the canvas's shape is not refitted");

        (EditTimeline dropped, _) = Fold(config, carry: false);
        dropped.Settings.Width.Should().Be(320, "without the carry the document keeps the first source's size");
        CutClips(dropped).Should().OnlyContain(c => c.Transform == null);
    }

    [Fact]
    public void Source_fits_override_the_format_per_clip_and_a_padded_clip_is_padded()
    {
        VideoCompileStepConfig config = new VideoCompileStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 1) with
        {
            OutputFormat = VideoOutputFormat.Vertical,
            OutputFit = VideoOutputFit.Crop,
            SourceFits = new Dictionary<int, VideoOutputFit> { [1] = VideoOutputFit.Pad }
        };

        (EditTimeline document, _) = Fold(config, carry: true);
        document.Settings.Width.Should().Be(1080);
        MediaClip covered = CutClips(document)[0], padded = CutClips(document)[1];
        covered.Transform.Should().NotBeNull("the first source keeps the format's centre cover");
        padded.Crop.Should().BeNull("the second source's own Pad keeps the whole picture");
        padded.Transform.Should().BeNull();
        document.Tracks.Should().NotContain(t => t.Name == "V0", "a black-filled pad needs no layer under it");
    }

    [Fact]
    public void A_blur_fill_lays_a_blurred_cover_of_the_same_picture_under_a_padded_clip()
    {
        VideoCompileStepConfig config = new VideoCompileStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 1) with
        {
            OutputFormat = VideoOutputFormat.Vertical,
            OutputFit = VideoOutputFit.Pad,
            CanvasFill = VideoCanvasFill.Blur
        };

        (EditTimeline document, _) = Fold(config, carry: true);
        Track fill = document.Tracks.Single(t => t.Name == "V0");
        document.Tracks.ToList().IndexOf(fill).Should().BeLessThan(document.Tracks.ToList().FindIndex(t => t.Name == TimelineFold.VideoTrack));
        MediaClip[] fills = [.. fill.Items.OfType<MediaClip>()];
        fills.Should().HaveCount(1, "only the 16:9 source has bars to fill");
        fills.Should().OnlyContain(c => c.Effects != null && c.Effects.Any(e => e.Type == "blur" && e.Amount == 2.0));
        fills[0].Crop.Should().NotBeNull("the fill shows the same picture's cover window, cropped once");
        MediaClip landscape = CutClips(document)[0], portrait = CutClips(document)[1];
        landscape.Transform.Should().NotBeNull();
        landscape.Transform!.Scale!.Value.Should().Be(1.0, "the padded picture takes the no-pad path so the blurred fill shows beside it");
        portrait.Transform.Should().BeNull("a clip already in the canvas's shape is not padded");
    }

    [Fact]
    public void A_subject_fit_places_the_crop_on_the_located_subject_as_the_compile_does()
    {
        VideoCompileStepConfig config = new VideoCompileStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 1) with
        {
            OutputFormat = VideoOutputFormat.Vertical,
            OutputFit = VideoOutputFit.Subject
        };

        (EditTimeline document, _) = Fold(config, carry: true, subject: new VideoAnalysisRect(0.2, 0.3, 0.2, 0.4));
        MediaClip landscape = CutClips(document)[0];
        landscape.Transform.Should().NotBeNull();
        landscape.Transform!.PositionX!.Value.Should().BeApproximately(0.632, 0.002, "the 0.3 subject centre sets where the cover window sits");
        landscape.Transform!.PositionY!.Value.Should().Be(0);
    }

    [Fact]
    public void A_follow_subject_track_the_analysis_does_not_have_is_refused_by_name()
    {
        VideoCompileStepConfig config = new VideoCompileStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 1) with
        {
            OutputFormat = VideoOutputFormat.Vertical,
            OutputFit = VideoOutputFit.Subject,
            FollowSubject = [new FollowSubjectRequest("r9")]
        };

        AnchorCanvasFit? fit = RunTimelineCanvasFit.Build(config, Artifact(), [new("rs0", AnchorResolvedSpanKinds.Footage, 0, 0, 2, 0, 1, ["s0"])], null, null, out string? error);
        fit.Should().BeNull();
        error.Should().Contain("r9");
    }

    [Fact]
    public void A_named_camera_profile_is_the_clips_input_profile()
    {
        string profile = ReelBolt.Shared.Editing.Color.CameraProfiles.Ids[0];
        VideoCompileStepConfig config = new VideoCompileStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 1) with
        {
            OutputFormat = VideoOutputFormat.Vertical,
            SourceInputProfiles = new Dictionary<int, string> { [0] = profile }
        };

        (EditTimeline document, _) = Fold(config, carry: true);
        CutClips(document)[0].InputProfile.Should().Be(profile);
    }

    [Fact]
    public void A_source_fit_that_names_a_source_the_analysis_does_not_have_is_refused_by_name()
    {
        VideoCompileStepConfig config = new VideoCompileStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 1) with
        {
            OutputFormat = VideoOutputFormat.Vertical,
            SourceFits = new Dictionary<int, VideoOutputFit> { [9] = VideoOutputFit.Crop }
        };

        AnchorCanvasFit? fit = RunTimelineCanvasFit.Build(config, Artifact(), [new("rs0", AnchorResolvedSpanKinds.Footage, 0, 0, 2, 0, 1, ["s0"])], null, null, out string? error);
        fit.Should().BeNull();
        error.Should().Contain("source 9");
    }

    [Fact]
    public void An_automatic_camera_profile_is_refused_by_name_before_the_compile()
    {
        VideoCompileStepConfig config = new VideoCompileStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 1) with
        {
            OutputFormat = VideoOutputFormat.Vertical,
            SourceInputProfiles = new Dictionary<int, string> { [0] = "auto" }
        };

        AnchorCanvasFit? fit = RunTimelineCanvasFit.Build(config, Artifact(), [new("rs0", AnchorResolvedSpanKinds.Footage, 0, 0, 2, 0, 1, ["s0"])], null, null, out string? error);
        fit.Should().BeNull();
        error.Should().Contain("source 0").And.Contain("automatic");
    }

    [Fact]
    public void Muted_source_sound_lays_no_sound_clip_for_the_cut()
    {
        VideoCompileStepConfig config = new VideoCompileStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 1) with
        {
            OutputFormat = VideoOutputFormat.Vertical,
            MuteSourceAudio = true
        };

        (EditTimeline document, _) = Fold(config, carry: true);
        document.Tracks.Where(t => t.Kind == TrackKind.Audio).SelectMany(t => t.Items).Should().BeEmpty();
        (EditTimeline unmuted, _) = Fold(config with { MuteSourceAudio = false }, carry: true);
        unmuted.Tracks.Where(t => t.Kind == TrackKind.Audio).SelectMany(t => t.Items).OfType<MediaClip>().Should().HaveCount(2);
    }
}

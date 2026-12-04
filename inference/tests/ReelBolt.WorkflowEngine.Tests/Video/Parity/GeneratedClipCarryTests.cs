#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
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
/// The generated family on the run timeline: each kind the resolver carried is laid at its frame (a cold open before the body, the body
/// moved by it, a cutaway over its anchor window, an end card after the body), the cut family never mistakes one for footage, and a kind
/// that is not laid is dropped rather than guessed.
/// </summary>
public class GeneratedClipCarryTests
{
    private static readonly Guid ProjectId = Guid.Parse("77777777-7777-4777-8777-777777777777");
    private static readonly Guid FilmFile = Guid.Parse("cccccccc-0000-4000-8000-0000000000f1");
    private static readonly Guid ColdOpenFile = Guid.Parse("cccccccc-0000-4000-8000-0000000000c1");
    private static readonly Guid CutawayFile = Guid.Parse("cccccccc-0000-4000-8000-0000000000c2");
    private static readonly Guid EndCardFile = Guid.Parse("cccccccc-0000-4000-8000-0000000000c3");

    private static VideoAnalysisArtifact Artifact() => new(
        Version: 2,
        Media: new VideoAnalysisMedia(15, 30, 1, 320, 180, "h264", "aac"),
        Shots: [new("s0", 0, 5), new("s1", 10, 15)],
        SilenceSpans: [],
        Segments: [],
        Words: [],
        OfferedIds: ["s0", "s1"],
        Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
        Sources: [new VideoAnalysisSourceInfo(0, "k", new VideoAnalysisMedia(15, 30, 1, 320, 180, "h264", "aac"), ProjectFileId: FilmFile)]);

    private static AnchorResolvedSpan[] Spans() =>
    [
        new("rs0", AnchorResolvedSpanKinds.Footage, 0, 0, 5, 0, 1, ["s0"]),
        new("rs1", AnchorResolvedSpanKinds.Footage, 0, 10, 15, 5, 1, ["s1"]),
        new("gc1", AnchorResolvedSpanKinds.ColdOpen, 0, 0, 2, 0, 1, ["v1"], ColdOpenFile, 2, true, "coldopen"),
        new("gc2", AnchorResolvedSpanKinds.Cutaway, 0, 0, 2, 2, 1, ["v2"], CutawayFile, 4, true, "cutaway", "s0"),
        new("gc3", AnchorResolvedSpanKinds.EndCard, 0, 0, 2, 12, 1, ["v3"], EndCardFile, 14, true, "endcard")
    ];

    private static EditTimeline Fold(FootageAnchors anchors, IReadOnlyList<TimelineAction> actions)
    {
        ShadowTimelineTarget target = new(Guid.NewGuid(), ProjectId, Guid.Parse("11111111-1111-1111-1111-111111111111"), Guid.NewGuid());
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, actions);
        TimelineFoldResult result = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings), [batch]);
        result.Dropped.Should().BeEmpty(because: string.Join(",", result.Dropped.Select(d => d.Reason)));
        return result.Document;
    }

    private static IReadOnlyList<TimelineAction> Actions(AnchorResolvedSpan[] spans)
    {
        TranslatorAuthor author = new(Guid.NewGuid());
        VideoEditDecisionOutput decision = new() { Keep = [new() { FromId = "s0", ToId = "s0" }, new() { FromId = "s1", ToId = "s1" }] };
        TranslationResult cut = CutTranslator.Translate(author, decision, null, spans);
        TranslationResult generated = GeneratedTranslator.Translate(author, spans, null);
        generated.Dropped.Should().BeEmpty();
        return [.. cut.Actions, .. generated.Actions];
    }

    [Fact]
    public void A_run_with_a_cold_open_a_cutaway_and_an_end_card_lays_each_at_its_frame()
    {
        FootageAnchors anchors = new(Artifact());
        AnchorResolvedSpan[] spans = Spans();
        anchors.SetResolvedSpans(spans);

        EditTimeline document = Fold(anchors, Actions(spans));

        List<MediaClip> top = [.. document.Tracks.First(t => t.Name == TimelineFold.VideoTrack).Items.OfType<MediaClip>().OrderBy(c => c.RecordIn)];
        top.Select(c => (c.RecordIn, c.RecordOut, c.Purpose)).Should().Equal(
            (0L, 60L, AnchorResolvedSpanKinds.ColdOpen),
            (60L, 210L, (string?)null),
            (210L, 360L, (string?)null),
            (360L, 420L, AnchorResolvedSpanKinds.EndCard));

        top[0].AssetRef.Should().Be(new AssetRef(AssetRefKind.ProjectFile, ColdOpenFile));
        top[^1].AssetRef.Should().Be(new AssetRef(AssetRefKind.ProjectFile, EndCardFile));

        MediaClip cutaway = document.Tracks.Single(t => t.Name == TimelineFold.GeneratedCutawayTrack).Items.OfType<MediaClip>().Single();
        (cutaway.RecordIn, cutaway.RecordOut, cutaway.Purpose).Should().Be((60L, 120L, AnchorResolvedSpanKinds.Cutaway));
        cutaway.AssetRef.Should().Be(new AssetRef(AssetRefKind.ProjectFile, CutawayFile));
        document.Tracks.Where(t => t.Kind == TrackKind.Audio).SelectMany(t => t.Items).OfType<MediaClip>()
            .Should().NotContain(c => c.AssetRef == cutaway.AssetRef, "a cutaway leaves the film's own sound alone");
    }

    [Fact]
    public void The_generated_clip_audio_setting_is_parity() =>
        VideoCompileParityInventory.Entries["GeneratedClipAudio"].Status.Should().Be(ParityStatus.Parity);

    [Fact]
    public void A_cold_opens_own_sound_is_laid_on_an_audio_track_and_a_cutaways_sound_never_is()
    {
        FootageAnchors anchors = new(Artifact());
        AnchorResolvedSpan[] spans =
        [
            new("rs0", AnchorResolvedSpanKinds.Footage, 0, 0, 5, 0, 1, ["s0"]),
            new("gc1", AnchorResolvedSpanKinds.ColdOpen, 0, 0, 2, 0, 1, ["v1"], ColdOpenFile, 2, true, "coldopen"),
            new("gc2", AnchorResolvedSpanKinds.Cutaway, 0, 0, 2, 2, 1, ["v2"], CutawayFile, 4, true, "cutaway", "s0")
        ];
        anchors.SetResolvedSpans(spans);

        EditTimeline document = Fold(anchors, Actions(spans));

        List<MediaClip> sound = [.. document.Tracks.Where(t => t.Kind == TrackKind.Audio).SelectMany(t => t.Items).OfType<MediaClip>()];
        sound.Should().Contain(s => s.AssetRef == new AssetRef(AssetRefKind.ProjectFile, ColdOpenFile),
            "a cold open plays its own sound as the compile includes it");
        sound.Should().NotContain(s => s.AssetRef == new AssetRef(AssetRefKind.ProjectFile, CutawayFile),
            "a cutaway is picture only, so the film's own sound is left alone");
    }

    [Fact]
    public void A_screen_content_span_is_refused_by_name_and_never_laid()
    {
        AnchorResolvedSpan screen = new("gc9", AnchorResolvedSpanKinds.ScreenContent, 0, 0, 2, 2, 1, ["v9"], Guid.NewGuid(), 4, true, "screencontent", "s0");

        TranslationResult result = GeneratedTranslator.Translate(new TranslatorAuthor(Guid.NewGuid()), [screen], null);

        result.Actions.Should().BeEmpty();
        result.Dropped.Should().ContainSingle().Which.Reason.Should().Be(TimelineDropReason.NoParity);
    }

    [Fact]
    public void A_generated_span_with_no_file_is_not_guessed()
    {
        AnchorResolvedSpan noFile = new("gc8", AnchorResolvedSpanKinds.Cutaway, 0, 0, 2, 2, 1, ["v8"], Guid.Empty, 4, true, "cutaway", "s0");

        GeneratedTranslator.Translate(new TranslatorAuthor(Guid.NewGuid()), [noFile], null).Dropped
            .Should().ContainSingle().Which.Reason.Should().Be(TimelineDropReason.NoParity);
    }

    [Fact]
    public void Without_the_carrier_the_generated_clips_cannot_be_placed()
    {
        FootageAnchors anchors = new(Artifact());
        AnchorResolvedSpan[] spans = Spans();
        TimelineBatch batch = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, Actions(spans));
        TimelineFoldResult mutant = new TimelineFold(new TimelinePrimitives(), anchors)
            .Fold(ShadowTimelineWriter.SeedTimeline(new ShadowTimelineTarget(Guid.NewGuid(), ProjectId, Guid.NewGuid(), Guid.NewGuid()), anchors.Settings), [batch]);

        mutant.Dropped.Should().NotBeEmpty("the cut and the generated clips are laid from the resolved spans");
    }

    [Fact]
    public void A_seam_bridge_inside_a_kept_span_is_refused_rather_than_guessed()
    {
        FootageAnchors anchors = new(Artifact());
        AnchorResolvedSpan[] spans =
        [
            new("rs0", AnchorResolvedSpanKinds.Footage, 0, 0, 5, 0, 1, ["s0"]),
            new("rs1", AnchorResolvedSpanKinds.Footage, 0, 10, 15, 5, 1, ["s1"]),
            new("gc1", AnchorResolvedSpanKinds.SeamBridge, 0, 0, 1, 2, 1, ["v1"], CutawayFile, 3, false, "seambridge", "s0")
        ];
        anchors.SetResolvedSpans(spans);
        TimelineBatch batch = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, Actions(spans));
        TimelineFoldResult folded = new TimelineFold(new TimelinePrimitives(), anchors)
            .Fold(ShadowTimelineWriter.SeedTimeline(new ShadowTimelineTarget(Guid.NewGuid(), ProjectId, Guid.NewGuid(), Guid.NewGuid()), anchors.Settings), [batch]);

        folded.Dropped.Should().ContainSingle().Which.Reason.Should().Be(TimelineDropReason.AnchorCutAway);
    }

    [Fact]
    public void A_footage_span_is_byte_identical_to_the_pre_generated_carrier()
    {
        JsonObject output = [];
        RunTimelineResolvedSpans.Write(output, [new("rs0", AnchorResolvedSpanKinds.Footage, 0, 0, 2, 0, 1, ["s0"])]);

        string json = output.ToJsonString();
        json.Should().NotContain("fileId").And.NotContain("outputEndSec").And.NotContain("audio").And.NotContain("purpose");
    }

    [Fact]
    public void The_carrier_round_trips_through_the_compile_output()
    {
        JsonObject output = [];
        RunTimelineResolvedSpans.Write(output, Spans());

        IReadOnlyList<AnchorResolvedSpan>? read = RunTimelineResolvedSpans.Read(output.ToJsonString());

        read.Should().NotBeNull();
        AnchorResolvedSpan cold = read!.Single(s => s.Kind == AnchorResolvedSpanKinds.ColdOpen);
        (cold.Id, cold.FileId, cold.OutputStartSec, cold.OutputEndSec, cold.Audio, cold.Purpose)
            .Should().Be(("gc1", ColdOpenFile, 0.0, 2.0, true, "coldopen"));
    }
}

#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// A timeline-edition compile keeps the pictures and videos it placed in its own output, so a fold from the stored analysis artifact plus
/// that output (a resume, a change, a replay) gives the same document as the compile's in-memory fold. An output that placed them but
/// did not keep them (written before they were kept) is detected and its film refused by name. The cap on how many are placed
/// (<c>MaxMediaOverlays</c>) applies when the compile resolves them, so the fold places exactly as many as it was given.
/// </summary>
public class MediaOverlayRefoldFromOutputTests
{
    private static readonly TranslatorAuthor Author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly Guid SourceFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");

    private static AnchorMediaOverlay Overlay(int i, string form = "pictureInPicture", double start = 1, double end = 3, bool video = true, double? duration = 10, bool playOnce = false) =>
        new($"mo{i}", start, end, Guid.Parse($"bbbbbbbb-0000-4000-8000-00000000000{i % 10}"), video, duration, form, "topRight", 0.36, 0.8, "none", 0.04, "mute", -6, false, playOnce, 1920, 1080);

    private static FootageAnchors ArtifactOnly()
    {
        VideoAnalysisMedia media = new(60, 30, 1, 1920, 1080, "h264", "aac");
        VideoAnalysisArtifact artifact = new(
            2, media, [new("s1", 0, 10), new("s2", 10, 20)], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: SourceFile)]);
        return new FootageAnchors(artifact);
    }

    private static TimelineFoldResult Fold(FootageAnchors anchors, IReadOnlyList<AnchorMediaOverlay> overlays)
    {
        ShadowTimelineTarget target = new(Guid.Parse("22222222-0000-4000-8000-000000000001"), Guid.Parse("22222222-0000-4000-8000-000000000002"), Author.Step, Guid.Parse("22222222-0000-4000-8000-000000000003"));
        List<TimelineAction> actions = [new(TimelineActionKind.KeepSpans, TimelineLane.Cut, ["s1", "s2"], new Dictionary<string, string>(), "", "test", "agent", Author.Step)];
        actions.AddRange(MediaOverlayTranslator.Translate(Author, overlays).Actions);
        TimelineBatch batch = new(Guid.Parse("22222222-0000-4000-8000-000000000004"), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, actions);
        return new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings), [batch]);
    }

    private static string Json(TimelineFoldResult r) => JsonSerializer.Serialize(r.Document, EditTimelineJson.Options);

    private static string CompileOutput(IEnumerable<AnchorMediaOverlay> overlays)
    {
        List<AnchorMediaOverlay> list = [.. overlays];
        JsonObject output = new() { ["mediaOverlays"] = new JsonObject { ["applied"] = true, ["appliedCount"] = list.Count } };
        RunTimelineMediaOverlays.Write(output, list);
        return output.ToJsonString();
    }

    private static FootageAnchors WithOverlays(IEnumerable<AnchorMediaOverlay> overlays)
    {
        FootageAnchors anchors = ArtifactOnly();
        foreach (AnchorMediaOverlay overlay in overlays) anchors.AddMediaOverlay(overlay);
        return anchors;
    }

    [Fact]
    public void A_fold_from_the_stored_artifact_and_the_compile_output_matches_the_compiles_own_fold()
    {
        AnchorMediaOverlay[] overlays = [Overlay(0), Overlay(1, "card", 5, 8), Overlay(2, video: false, duration: null, start: 12, end: 14)];
        FootageAnchors stored = ArtifactOnly();
        FootageAnchorsPart.ApplyKept(stored, null, RunTimelineMediaOverlays.Read(CompileOutput(overlays)));

        string expected = Json(Fold(WithOverlays(overlays), overlays));
        Json(Fold(stored, overlays)).Should().Be(expected);
        expected.Should().Contain("\"overlay\"").And.Contain("\"card\"");
        TimelineFoldResult without = Fold(ArtifactOnly(), overlays);
        without.Dropped.Should().HaveCount(3, "without the kept output every overlay drops, which the render refuses by name");
        Json(without).Should().NotContain("\"overlay\"");
    }

    [Fact]
    public void The_kept_output_round_trips_every_member()
    {
        AnchorMediaOverlay[] overlays = [Overlay(0), Overlay(1, "card", playOnce: true) with { Audio = "keep", GainDb = -12, CardMute = true, Border = "dark", SafeMargin = 0.1 }];
        RunTimelineMediaOverlays.Read(CompileOutput(overlays)).Should().BeEquivalentTo(overlays, o => o.WithStrictOrdering());
    }

    [Fact]
    public void An_output_with_media_overlays_but_no_kept_record_is_missing_it()
    {
        RunTimelineMediaOverlays.IsMissing("""{"mediaOverlays":{"enabled":true,"applied":true,"appliedCount":2}}""").Should().BeTrue();
        RunTimelineMediaOverlays.IsMissing(CompileOutput([Overlay(0)])).Should().BeFalse();
        RunTimelineMediaOverlays.IsMissing("""{"mediaOverlays":{"enabled":true,"applied":false,"appliedCount":0}}""").Should().BeFalse("nothing was placed, nothing to keep");
        RunTimelineMediaOverlays.IsMissing("""{"cuts":3}""").Should().BeFalse();
        RunTimelineMediaOverlays.IsMissing(null).Should().BeFalse();
        RunTimelineMediaOverlays.Read("""{"mediaOverlays":{}}""").Should().BeNull();
        RunTimelineMediaOverlays.MissingMessage.Should().Contain("pictures and videos");
        ReelBolt.WorkflowEngine.Services.Billing.CreditGate.IsRefundable(
            ReelBolt.WorkflowEngine.Services.Billing.FailureClassifier.ForCode(RunTimelineGraphics.MissingCode)).Should().BeTrue();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(8)]
    [InlineData(16)]
    public void The_fold_places_as_many_overlays_as_the_compile_resolved(int count)
    {
        // The cap (MaxMediaOverlays, 1..16) is applied in ResolveMediaOverlaysAsync; what it let through is what is folded, nothing added or lost.
        AnchorMediaOverlay[] overlays = [.. Enumerable.Range(0, count).Select(i => Overlay(i, start: 1 + i, end: 1.5 + i, duration: 5))];
        TimelineFoldResult r = Fold(WithOverlays(overlays), overlays);
        r.Dropped.Should().BeEmpty();
        r.Document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Count(c => c.Overlay is not null).Should().Be(count);
        MediaOverlayTranslator.Translate(Author, overlays).Actions.Should().HaveCount(count);
    }

    [Fact]
    public void A_looping_video_shorter_than_its_window_is_laid_end_to_end_and_a_play_once_video_stops()
    {
        AnchorMediaOverlay looping = Overlay(0, start: 2, end: 4, duration: 0.5);
        MediaClip[] cycles = [.. Fold(WithOverlays([looping]), [looping]).Document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Where(c => c.Overlay is not null).OrderBy(c => c.RecordIn)];
        cycles.Should().HaveCount(4);
        cycles.All(c => c.SourceIn == 0).Should().BeTrue("each cycle plays the content from its start");
        cycles[0].RecordIn.Should().Be(60);
        cycles[^1].RecordOut.Should().Be(120);
        cycles.Zip(cycles.Skip(1)).All(p => p.First.RecordOut == p.Second.RecordIn).Should().BeTrue();

        AnchorMediaOverlay once = Overlay(0, start: 2, end: 4, duration: 0.5, playOnce: true);
        MediaClip only = Fold(WithOverlays([once]), [once]).Document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Single(c => c.Overlay is not null);
        (only.RecordIn, only.RecordOut).Should().Be((60L, 75L), "the film shows through after the content ends");
    }

    [Fact]
    public void Overlays_that_overlap_in_time_stay_in_draw_order_on_separate_tracks()
    {
        AnchorMediaOverlay[] overlays = [Overlay(0, start: 1, end: 4, duration: 10), Overlay(1, start: 2, end: 5, duration: 10)];
        TimelineFoldResult r = Fold(WithOverlays(overlays), overlays);
        r.Dropped.Should().BeEmpty();
        Track[] tracks = [.. r.Document.Tracks.Where(t => t.Items.OfType<MediaClip>().Any(c => c.Overlay is not null))];
        tracks.Should().HaveCount(2);
        tracks[0].Items.OfType<MediaClip>().Single().Name.Should().Be("mo0");
        tracks[1].Items.OfType<MediaClip>().Single().Name.Should().Be("mo1", "later overlays sit on top");
    }

    [Fact]
    public void An_overlay_the_anchors_do_not_know_drops_with_a_named_reason()
    {
        TimelineFoldResult r = Fold(ArtifactOnly(), [Overlay(0)]);
        r.Dropped.Should().ContainSingle().Which.Reason.Should().Be(TimelineDropReason.PartMissing);
    }

    [Fact]
    public void A_card_that_mutes_puts_the_mute_on_the_program_audio_only_and_other_overlays_leave_it_alone()
    {
        AnchorMediaOverlay card = Overlay(0, "card", 5, 8) with { CardMute = true };
        AnchorMediaOverlay talking = Overlay(1, start: 12, end: 14) with { Audio = "keep", GainDb = -6 };
        AnchorMediaOverlay[] overlays = [card, talking];
        TimelineFoldResult r = Fold(WithOverlays(overlays), overlays);
        r.Dropped.Should().BeEmpty();
        Track[] program = [.. r.Document.Tracks.Where(t => t.Kind == TrackKind.Audio && !t.Name.StartsWith(TimelineFold.OverlaySoundTrack, StringComparison.Ordinal))];
        program.Should().NotBeEmpty();
        foreach (Track t in program)
        {
            t.GainDb!.Keys!.Select(k => (k.Frame, k.Value)).Should().Contain([(150L, 0.0)], "the fader is back at its level where the card starts")
                .And.Contain(k => k.Value == -60 && k.Frame > 150 && k.Frame < 240, "it is at the mute floor inside the card");
        }

        Track sound = r.Document.Tracks.Single(t => t.Name.StartsWith(TimelineFold.OverlaySoundTrack, StringComparison.Ordinal));
        sound.GainDb.Should().BeNull("the overlay's own sound is heard through a card's mute");
        sound.Items.OfType<MediaClip>().Single().GainDb!.Value.Should().Be(-6);
        MediaClip picture = r.Document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Single(c => c.Overlay is not null && c.Name == "mo1");
        picture.LinkId.Should().Be(sound.Items.OfType<MediaClip>().Single().LinkId);

        AnchorMediaOverlay[] plain = [Overlay(0, "card", 5, 8), talking];
        Fold(WithOverlays(plain), plain).Document.Tracks.Where(t => t.Kind == TrackKind.Audio).Should().OnlyContain(t => t.GainDb == null, "a card that keeps the film's sound writes nothing to the faders");
    }

    [Theory]
    [InlineData(5, 8, 8, 10)]
    [InlineData(5, 8, 7, 10)]
    [InlineData(5, 10, 6, 8)]
    [InlineData(5, 8, 12, 14)]
    public void Cards_that_mute_over_shared_overlapping_or_touching_windows_merge_their_mute(double aStart, double aEnd, double bStart, double bEnd)
    {
        AnchorMediaOverlay[] overlays =
        [
            Overlay(0, "card", aStart, aEnd) with { CardMute = true },
            Overlay(1, "card", bStart, bEnd) with { CardMute = true },
        ];
        TimelineFoldResult r = Fold(WithOverlays(overlays), overlays);
        r.Dropped.Should().BeEmpty("two muting cards never refuse each other");
        double from = Math.Min(aStart, bStart), to = Math.Max(aEnd, bEnd);
        bool separate = bStart > aEnd || aStart > bEnd;
        foreach (Track t in r.Document.Tracks.Where(t => t.Kind == TrackKind.Audio))
        {
            Keyframe<double>[] keys = [.. t.GainDb!.Keys!];
            keys.Select(k => k.Frame).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
            if (separate) keys.Should().HaveCount(8, "two windows, four keys each");
            else
            {
                keys.Should().HaveCount(4, "one merged window");
                (keys[0].Frame, keys[^1].Frame).Should().Be(((long)(from * 30), (long)(to * 30)));
            }
        }
    }

    [Theory]
    [InlineData(1.0167, 2.55, 31, 76, true)]
    [InlineData(1.0, 2.0, 30, 60, true)]
    [InlineData(0.99, 2.01, 30, 60, true)]
    [InlineData(1.0167, 2.55, 31, 76, false)]
    [InlineData(1.0, 2.0, 30, 60, false)]
    [InlineData(0.99, 2.01, 30, 60, false)]
    public void A_window_that_is_not_on_a_frame_boundary_shows_the_frames_the_compile_shows(double start, double end, long recordIn, long recordOut, bool video)
    {
        AnchorMediaOverlay overlay = Overlay(0, start: start, end: end, video: video, duration: video ? 10 : null);
        MediaClip clip = Fold(WithOverlays([overlay]), [overlay]).Document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Single(c => c.Overlay is not null);
        (clip.RecordIn, clip.RecordOut).Should().Be((recordIn, recordOut), "from the first frame at or after the start to the frame before the last frame at or before the end");
    }

    [Fact]
    public void The_loop_cycles_start_where_the_compiles_loop_starts_without_drifting_with_a_rounded_cycle()
    {
        // 14 frames at 25 fps is 16.8 film frames: loop k starts at round(k * 16.8) after the window's start, not at k * 17.
        AnchorMediaOverlay looping = Overlay(0, start: 0.2, end: 1.8, duration: 14 / 25.0);
        MediaClip[] cycles = [.. Fold(WithOverlays([looping]), [looping]).Document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Where(c => c.Overlay is not null).OrderBy(c => c.RecordIn)];
        cycles.Select(c => c.RecordIn - 6).Should().Equal(0, 17, 34);
        cycles[^1].RecordOut.Should().Be(54);

        // Over a longer window the starts keep following the content's clock (round(k * 16.8)), cycle after cycle.
        AnchorMediaOverlay longer = Overlay(0, start: 0, end: 4, duration: 14 / 25.0);
        Fold(WithOverlays([longer]), [longer]).Document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Where(c => c.Overlay is not null).OrderBy(c => c.RecordIn)
            .Select(c => c.RecordIn).Should().Equal(0, 17, 34, 50, 67, 84, 101, 118);
    }
}

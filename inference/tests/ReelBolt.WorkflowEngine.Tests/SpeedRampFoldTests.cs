using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>S13 review fixes: the ramp ripples the whole program like the render plan, flash keys its opacity from the compile's tables, windows anchor to the event.</summary>
public class SpeedRampFoldTests
{
    private static readonly ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators.TranslatorAuthor Author = ShadowTimelineTests.Author;

    private static TimelineAction Act(TimelineActionKind kind, string[] ids, params (string K, string V)[] words) =>
        new(kind, TimelineActionKinds.DefaultLane(kind) ?? TimelineLane.Notes, ids, words.ToDictionary(w => w.K, w => w.V), "", "test", "agent", Author.Step);

    private static TimelineFoldResult Fold(params TimelineAction[] actions) => FoldWith(true, actions);

    private static TimelineFoldResult FoldWith(bool validate, params TimelineAction[] actions)
    {
        FootageAnchors anchors = ShadowTimelineTests.EditMyVideoAnchors();
        ShadowTimelineTarget target = new(Guid.NewGuid(), Guid.NewGuid(), Author.Step, Guid.NewGuid());
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, actions);
        TimelineFoldResult r = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings), [batch]);
        ValidationResult v = EditTimelineValidator.Validate(
            r.Document,
            new EditTimelineValidationContext(
                target.ProjectId, ShadowTimelineWriter.AssetDurations(r.Document, anchors),
                ShadowTimelineWriter.Owners(anchors, AssetRefKind.ProjectFile, target.ProjectId),
                ShadowTimelineWriter.Owners(anchors, AssetRefKind.StepResult, target.ProjectId)));
        if (validate) v.Violations.Should().BeEmpty();
        return r;
    }

    private static readonly TimelineAction Keep = Act(TimelineActionKind.KeepSpans, ["s1", "s2"]);

    private static List<MediaClip> V1(TimelineFoldResult r) => r.Document.Tracks.Single(t => t.Name == "V1").Items.Cast<MediaClip>().ToList();

    [Fact]
    public void A_slowmo_ramp_ripples_the_program_and_the_sound_and_every_later_item_ride_along()
    {
        // e1 is at 5 s (frame 150) of a 0..600 frame clip. Medium slowmo normal = a 1 s window at rate 0.5: the program grows by 30 frames.
        TimelineFoldResult before = Fold(Keep, Act(TimelineActionKind.AddFlash, ["e2"], ("colour", "white")));
        TimelineFoldResult after = Fold(Keep, Act(TimelineActionKind.AddFlash, ["e2"], ("colour", "white")),
            Act(TimelineActionKind.AddRamp, ["e1"], ("ramp", "slowmo"), ("strength", "normal"), ("span", "medium")));

        List<MediaClip> clips = V1(after);
        clips.Select(c => (c.RecordIn, c.RecordOut)).Should().Equal((0L, 150L), (150L, 210L), (210L, 630L));
        clips.Select(c => c.PlaybackRate).Should().Equal(1.0, 0.5, 1.0);
        clips[1].SourceIn.Should().Be(150);
        clips[2].SourceIn.Should().Be(180, "the source continues where the window's 30 source frames end");

        // The linked sound is cut and retimed the same way, so picture and sound stay together.
        List<MediaClip> sound = after.Document.Tracks.Single(t => t.Name == "A1").Items.Cast<MediaClip>().ToList();
        sound.Select(c => (c.RecordIn, c.RecordOut)).Should().Equal(clips.Select(c => (c.RecordIn, c.RecordOut)));

        // A later flash (event e2 at 15 s, frame 450) moves by the 30 frames the ramp added.
        GeneratorClip flashBefore = before.Document.Tracks.SelectMany(t => t.Items).OfType<GeneratorClip>().Single();
        GeneratorClip flashAfter = after.Document.Tracks.SelectMany(t => t.Items).OfType<GeneratorClip>().Single();
        flashAfter.RecordIn.Should().Be(flashBefore.RecordIn + 30);
    }

    [Fact]
    public void A_ramp_over_a_still_card_retimes_the_film_and_the_card_holds_its_picture_across_the_whole_window()
    {
        Guid card = Guid.Parse("aaaaaaaa-0000-0000-0000-0000000000c1");
        FootageAnchors anchors = ShadowTimelineTests.EditMyVideoAnchors();
        anchors.AddAsset("mo0", new AnchorAsset(new AssetRef(AssetRefKind.ProjectFile, card), 1));
        anchors.AddMediaOverlay(new AnchorMediaOverlay("mo0", 4, 7, card, false, null, "card", "center", 1, 1, "none", 0, "mute", 0, false, false, 1920, 1080));
        ShadowTimelineTarget target = new(Guid.NewGuid(), Guid.NewGuid(), Author.Step, Guid.NewGuid());
        TimelineAction[] actions = [Keep, Act(TimelineActionKind.PlaceOverlay, ["mo0"]),
            Act(TimelineActionKind.AddRamp, ["e1"], ("ramp", "slowmo"), ("strength", "normal"), ("span", "medium"))];
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, actions);

        TimelineFoldResult r = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings), [batch]);

        List<MediaClip> film = V1(r);
        film.Select(c => c.PlaybackRate).Should().Contain(0.5, "the ramp is not dropped because a still card is on screen");
        List<MediaClip> cards = r.Document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Where(c => c.Overlay is not null).OrderBy(c => c.RecordIn).ToList();
        cards.Should().NotBeEmpty();
        cards.Should().OnlyContain(c => c.Hold && c.SourceIn == 0 && c.PlaybackRate == 1.0, "a held still keeps its one frame and plays at rate 1 through the ramp");
        cards[0].RecordIn.Should().Be(120);
        cards.Max(c => c.RecordOut).Should().Be(210 + 30, "the card's end moves with the 30 frames the ramp added");
        for (int i = 1; i < cards.Count; i++) cards[i].RecordIn.Should().Be(cards[i - 1].RecordOut, "the pieces tile the window with no gap");
    }

    [Fact]
    public void A_freeze_adds_a_held_frame_clip_and_the_staircase_is_four_steps()
    {
        List<MediaClip> frozen = V1(Fold(Keep, Act(TimelineActionKind.AddRamp, ["e1"], ("ramp", "freezehit"), ("span", "medium"))));
        MediaClip hold = frozen.Single(c => c.Hold);
        (hold.RecordOut - hold.RecordIn).Should().Be(18, "a medium freeze holds 0.6 s");
        frozen[^1].RecordOut.Should().Be(618);

        List<MediaClip> stairs = V1(Fold(Keep, Act(TimelineActionKind.AddRamp, ["e1"], ("ramp", "rampin"), ("strength", "normal"), ("span", "medium"))));
        stairs.Where(c => Math.Abs(c.PlaybackRate - 1.0) > 1e-6).Select(c => Math.Round(c.PlaybackRate, 4)).Should().Equal(0.875, 0.75, 0.625, 0.5);
    }

    [Fact]
    public void A_flash_keys_its_opacity_from_the_compiles_tables()
    {
        TimelineFoldResult r = Fold(Keep, Act(TimelineActionKind.AddFlash, ["e1"], ("colour", "white"), ("strength", "strong"), ("length", "long")));
        GeneratorClip flash = r.Document.Tracks.SelectMany(t => t.Items).OfType<GeneratorClip>().Single();
        (flash.RecordOut - flash.RecordIn).Should().Be(12, "0.40 s at 30 fps");
        flash.Opacity!.Keys!.Select(k => (k.Frame - flash.RecordIn, k.Value)).Should().Equal((0L, 0.85), (5L, 0.425));
    }

    [Fact]
    public void A_region_effect_window_is_anchored_to_event_markers()
    {
        // The analysis the mask names is not a real project analysis here, so the validator is not asked (the window ids are what this checks).
        TimelineFoldResult r = FoldWith(false, Keep, Act(TimelineActionKind.ApplyRegionEffect, ["e1", "g1", "33333333-3333-4333-8333-333333333333", "e1", "e2"], ("effect", "glow")));
        MediaClip clip = V1(r)[0];
        RegionClipEffect effect = clip.RegionEffects!.Single();
        (effect.Effect, effect.FromId, effect.ToId).Should().Be(("glow", "e1", "e2"));
        r.Document.Markers.Select(m => (m.Name, m.Frame)).Should().Equal(("e1", 150L), ("e2", 450L));
    }

    [Fact]
    public void Ramps_fold_last_so_music_flash_and_move_on_the_same_event_are_retimed_with_the_window()
    {
        TimelineAction music = Act(TimelineActionKind.PlaceMusic, ["m1"]);
        TimelineAction flash = Act(TimelineActionKind.AddFlash, ["e1"], ("colour", "white"), ("strength", "normal"), ("length", "short"));
        TimelineAction move = Act(TimelineActionKind.AddMove, ["e1"], ("move", "punchin"), ("intensity", "normal"), ("hold", "medium"), ("easing", "linear"));
        TimelineAction ramp = Act(TimelineActionKind.AddRamp, ["e1"], ("ramp", "slowmo"), ("strength", "normal"), ("span", "medium"));

        TimelineFoldResult plain = Fold(Keep, music, flash, move);
        TimelineFoldResult ramped = Fold(Keep, music, flash, move, ramp);

        // The flash is 3 frames at the event (frame 150); the slow-mo window [150, 180) at half speed doubles it.
        GeneratorClip flashPlain = plain.Document.Tracks.SelectMany(t => t.Items).OfType<GeneratorClip>().Single();
        GeneratorClip flashRamped = ramped.Document.Tracks.SelectMany(t => t.Items).OfType<GeneratorClip>().Single();
        flashRamped.RecordIn.Should().Be(flashPlain.RecordIn);
        (flashRamped.RecordOut - flashRamped.RecordIn).Should().Be(2 * (flashPlain.RecordOut - flashPlain.RecordIn));

        // The music bed plays at half speed through the window instead of at 1x.
        List<MediaClip> bed = ramped.Document.Tracks.Single(t => t.Name == "Music").Items.Cast<MediaClip>().ToList();
        bed.Should().Contain(c => Math.Abs(c.PlaybackRate - 0.5) < 1e-6);
        bed.Max(c => c.RecordOut).Should().Be(plain.Document.Tracks.Single(t => t.Name == "Music").Items.Max(i => i.RecordOut) + 30);

        // The move survives whole across the piece boundaries: the same keys in the same order, stretched by the window, ending back at rest.
        List<Keyframe<double>> keysPlain = V1(plain)[0].Transform!.Scale!.Keys!.ToList();
        List<MediaClip> pieces = V1(ramped);
        pieces.Count.Should().BeGreaterThan(1);
        List<Keyframe<double>> keysRamped = pieces[0].Transform!.Scale!.Keys!.ToList();
        keysRamped.Select(k => k.Value).Should().Equal(keysPlain.Select(k => k.Value));
        keysRamped.Zip(keysRamped.Skip(1)).All(p => p.Second.Frame > p.First.Frame).Should().BeTrue();
        keysRamped[^1].Frame.Should().BeGreaterThan(keysPlain[^1].Frame);
    }

    [Fact]
    public void A_freeze_at_frame_zero_keeps_the_picture_and_sound_link_pairing_and_the_held_frame_has_no_link()
    {
        // e0 would be at 0 s only in an artifact that has one; the shot s1 starts the cut at 0, so freeze its first event: use the ripple directly.
        EditTimeline doc = Fold(Keep).Document;
        RampTimeline timeline = RampTimeline.Build(doc.Tracks.SelectMany(t => t.Items).Max(i => i.RecordOut) / 30.0, [RampWindow.Freeze(0, 0.6)]);
        EditTimeline rippled = RampRipple.Apply(doc, timeline);

        List<MediaClip> video = rippled.Tracks.Single(t => t.Name == "V1").Items.Cast<MediaClip>().ToList();
        List<MediaClip> sound = rippled.Tracks.Single(t => t.Name == "A1").Items.Cast<MediaClip>().ToList();
        MediaClip hold = video.Single(c => c.Hold);
        hold.LinkId.Should().BeNull("a held frame has no sound partner");
        (hold.RecordIn, hold.RecordOut).Should().Be((0L, 18L));
        video.Where(c => !c.Hold).Select(c => c.LinkId).Should().Equal(sound.Select(c => c.LinkId));
    }

    [Fact]
    public void A_follow_subject_fold_without_the_track_in_the_analysis_drops_instead_of_inventing_a_path()
    {
        TimelineFoldResult r = FoldWith(false, Keep, Act(TimelineActionKind.FollowSubject, ["r9"], ("tightness", "medium"), ("smoothness", "normal"), ("onlost", "hold")));
        r.Dropped.Should().ContainSingle().Which.Reason.Should().Be(TimelineDropReason.PartMissing);
    }

    [Fact]
    public void A_window_end_the_cut_removed_drops_the_effect_instead_of_falling_back_to_a_clip_edge()
    {
        TimelineFoldResult r = FoldWith(false, Keep, Act(TimelineActionKind.ApplyRegionEffect, ["e1", "g1", "33333333-3333-4333-8333-333333333333", "e1", "nope9"], ("effect", "glow")));
        r.Dropped.Should().ContainSingle().Which.Reason.Should().Be(TimelineDropReason.AnchorCutAway);
    }

    // ---- Fold order, through the real family registration and translators (reverting to ramps-first must fail this). ----

    private static TimelineFoldResult FoldThroughFamilies(bool withRamp)
    {
        FootageAnchors anchors = ShadowTimelineTests.EditMyVideoAnchors();
        RunTimelineStepConfig config = new RunTimelineStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 0)
        {
            FlashCues = [new FlashCueRequest("e1")],
            SpeedRamps = withRamp ? [new SpeedRampRequest("e1")] : null
        };
        VideoEditDecisionOutput decision = new() { Keep = [new VideoEditKeepSpan { FromId = "s1", ToId = "s2" }] };
        ShadowTimelineInputs inputs = new(
            decision, config, null,
            new ResolvedMusic("m1", ShadowTimelineTests.MusicFile, "bed", "/tmp/b", 40, 30, 30, false, 1, 1, 0, 0, 0, []),
            null, null, null, null, anchors);
        TimelineAction[] actions = [.. ShadowTimelineFamilies.All.SelectMany(f => f.Translate(Author, inputs).Actions)];
        return FoldWith(false, actions);
    }

    [Fact]
    public void The_registered_families_retime_a_flash_and_music_inside_a_ramp_window()
    {
        TimelineFoldResult plain = FoldThroughFamilies(false);
        TimelineFoldResult ramped = FoldThroughFamilies(true);
        ramped.Dropped.Should().BeEmpty();

        GeneratorClip flashPlain = plain.Document.Tracks.SelectMany(t => t.Items).OfType<GeneratorClip>().Single();
        GeneratorClip flashRamped = ramped.Document.Tracks.SelectMany(t => t.Items).OfType<GeneratorClip>().Single();
        (flashRamped.RecordOut - flashRamped.RecordIn).Should().Be(2 * (flashPlain.RecordOut - flashPlain.RecordIn), "the flash sits inside the half-speed window");

        ramped.Document.Tracks.Single(t => t.Name == "Music").Items.Cast<MediaClip>()
            .Should().Contain(c => Math.Abs(c.PlaybackRate - 0.5) < 1e-6, "the music plays at half speed through the window");
    }

    // ---- RampRipple: track envelopes, key de-duplication, tiny clips, InOut, editor ramps. ----

    private static EditTimeline KeepDocument() => Fold(Keep).Document;

    private static EditTimeline WithTrack(EditTimeline d, Func<Track, Track> change, string name) =>
        d with { Tracks = [.. d.Tracks.Select(t => t.Name == name ? change(t) : t)] };

    [Fact]
    public void Track_level_gain_and_duck_envelopes_move_through_the_ramp()
    {
        Keyframed<double> envelope = new(0, [new Keyframe<double>(100, -6, InterpKind.Linear), new Keyframe<double>(200, 0, InterpKind.Linear)]);
        EditTimeline doc = WithTrack(KeepDocument(), t => t with { GainDb = envelope, Duck = envelope }, "A1");

        EditTimeline rippled = RampRipple.Apply(doc, RampTimeline.Build(20, [new RampWindow(5, 6, 0.5)]));

        Track a1 = rippled.Tracks.Single(t => t.Name == "A1");
        a1.GainDb!.Keys!.Select(k => k.Frame).Should().Equal(100L, 230L);
        a1.Duck!.Keys!.Select(k => k.Frame).Should().Equal(100L, 230L);
    }

    [Fact]
    public void Dense_keys_inside_a_fast_window_collapse_to_the_last_value_and_stay_strictly_increasing()
    {
        Keyframe<double>[] dense = [.. Enumerable.Range(90, 31).Select(f => new Keyframe<double>(f, f - 90, InterpKind.Linear))];
        EditTimeline doc = WithTrack(KeepDocument(), t => t with { GainDb = new Keyframed<double>(0, dense) }, "A1");

        EditTimeline rippled = RampRipple.Apply(doc, RampTimeline.Build(20, [new RampWindow(3, 4, 3.0)]));

        List<Keyframe<double>> keys = rippled.Tracks.Single(t => t.Name == "A1").GainDb!.Keys!.ToList();
        keys.Zip(keys.Skip(1)).All(p => p.Second.Frame > p.First.Frame).Should().BeTrue();
        keys.Count.Should().BeLessThanOrEqualTo(11, "31 keys over 1 s become 10 frames at 3x");
        keys[^1].Value.Should().Be(30);
    }

    [Fact]
    public void A_one_or_two_frame_clip_inside_a_fast_window_keeps_a_frame()
    {
        EditTimeline doc = KeepDocument();
        MediaClip tiny = new(Guid.NewGuid(), "tiny", 100, 102, ((MediaClip)doc.Tracks.Single(t => t.Name == "V1").Items[0]).AssetRef);
        doc = doc with { Tracks = [.. doc.Tracks, new Track(Guid.NewGuid(), TrackKind.Video, "V9", null, 64, false, true, false, false, null, [tiny])] };

        EditTimeline rippled = RampRipple.Apply(doc, RampTimeline.Build(20, [new RampWindow(3, 4, 3.0)]));

        Item kept = rippled.Tracks.Single(t => t.Name == "V9").Items.Single();
        (kept.RecordOut - kept.RecordIn).Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public void The_in_and_out_points_move_through_the_ramp()
    {
        EditTimeline doc = KeepDocument() with { InOut = new EditRange(100, 200) };

        EditTimeline rippled = RampRipple.Apply(doc, RampTimeline.Build(20, [new RampWindow(5, 6, 0.5)]));

        rippled.InOut.Should().Be(new EditRange(100, 230));
    }

    [Fact]
    public void An_editor_speed_ramp_is_bladed_before_the_split_so_no_piece_keeps_it()
    {
        EditTimeline doc = KeepDocument();
        MediaClip source = (MediaClip)doc.Tracks.Single(t => t.Name == "V1").Items[0];
        MediaClip ramped = new(Guid.NewGuid(), "editor-ramp", 0, 60, source.AssetRef, 0, 2.0, SpeedRamp: new SpeedRamp(1, 3));
        doc = doc with { Tracks = [.. doc.Tracks, new Track(Guid.NewGuid(), TrackKind.Video, "V8", null, 64, false, true, false, false, null, [ramped])] };

        EditTimeline rippled = RampRipple.Apply(doc, RampTimeline.Build(20, [new RampWindow(1, 1.5, 0.5)]));

        rippled.Tracks.Single(t => t.Name == "V8").Items.Cast<MediaClip>().All(c => c.SpeedRamp is null).Should().BeTrue();
    }

    private static EditTimeline WithClips(EditTimeline d, string track, params MediaClip[] clips) =>
        d with { Tracks = [.. d.Tracks, new Track(Guid.NewGuid(), TrackKind.Video, track, null, 64, false, true, false, false, null, clips)] };

    [Fact]
    public void A_clip_cut_one_frame_into_a_fast_window_never_overlaps_the_next_clip_on_its_track()
    {
        EditTimeline doc = KeepDocument();
        AssetRef asset = ((MediaClip)doc.Tracks.Single(t => t.Name == "V1").Items[0]).AssetRef;
        doc = WithClips(doc, "V7", new MediaClip(Guid.NewGuid(), "first", 0, 91, asset), new MediaClip(Guid.NewGuid(), "second", 91, 200, asset, 91));
        List<Guid> dropped = [];

        EditTimeline rippled = RampRipple.Apply(doc, RampTimeline.Build(20, [new RampWindow(3, 4, 3.0)]), dropped);

        List<MediaClip> items = rippled.Tracks.Single(t => t.Name == "V7").Items.Cast<MediaClip>().ToList();
        items.Zip(items.Skip(1)).All(p => p.Second.RecordIn >= p.First.RecordOut).Should().BeTrue("no piece runs into the next clip");
        items.All(c => c.RecordOut > c.RecordIn).Should().BeTrue();
    }

    [Fact]
    public void Item_level_transform_keys_collapse_after_mapping_and_stay_strictly_increasing()
    {
        EditTimeline doc = KeepDocument();
        AssetRef asset = ((MediaClip)doc.Tracks.Single(t => t.Name == "V1").Items[0]).AssetRef;
        Keyframed<double> dense = new(1, [.. Enumerable.Range(90, 31).Select(f => new Keyframe<double>(f, 1 + (f - 90) / 100.0, InterpKind.Linear))]);
        doc = WithClips(doc, "V6", new MediaClip(Guid.NewGuid(), "keyed", 0, 200, asset, Transform: new ClipTransform(Scale: dense)));

        EditTimeline rippled = RampRipple.Apply(doc, RampTimeline.Build(20, [new RampWindow(3, 4, 3.0)]));

        foreach (MediaClip piece in rippled.Tracks.Single(t => t.Name == "V6").Items.Cast<MediaClip>())
        {
            List<Keyframe<double>> keys = piece.Transform!.Scale!.Keys!.ToList();
            keys.Zip(keys.Skip(1)).All(p => p.Second.Frame > p.First.Frame).Should().BeTrue();
            keys.Count.Should().BeLessThanOrEqualTo(11);
        }
    }

    [Fact]
    public void Only_editor_ramps_a_compile_window_touches_are_bladed()
    {
        EditTimeline doc = KeepDocument();
        AssetRef asset = ((MediaClip)doc.Tracks.Single(t => t.Name == "V1").Items[0]).AssetRef;
        MediaClip inside = new(Guid.NewGuid(), "inside", 60, 120, asset, 0, 2.0, SpeedRamp: new SpeedRamp(1, 3));
        MediaClip outside = new(Guid.NewGuid(), "outside", 300, 360, asset, 0, 2.0, SpeedRamp: new SpeedRamp(1, 3));
        doc = WithClips(doc, "V5", inside, outside);

        EditTimeline rippled = RampRipple.Apply(doc, RampTimeline.Build(20, [new RampWindow(3, 4, 0.5)]));

        List<MediaClip> items = rippled.Tracks.Single(t => t.Name == "V5").Items.Cast<MediaClip>().ToList();
        items.Where(c => c.Name == "inside").All(c => c.SpeedRamp is null).Should().BeTrue("the compile window touches this one");
        items.Single(c => c.Name == "outside").SpeedRamp.Should().NotBeNull("no window touches this one, so the renderer still owns its ramp");
    }

    [Fact]
    public void Two_clips_on_one_track_with_a_one_frame_tail_in_a_fast_window_pass_the_validator()
    {
        EditTimeline doc = KeepDocument();
        AssetRef asset = ((MediaClip)doc.Tracks.Single(t => t.Name == "V1").Items[0]).AssetRef;
        // The first clip ends one frame past the 3x window [90, 120); the second starts right after it.
        doc = WithClips(doc, "V7", new MediaClip(Guid.NewGuid(), "first", 0, 121, asset), new MediaClip(Guid.NewGuid(), "second", 121, 200, asset, 121));

        EditTimeline rippled = RampRipple.Apply(doc, RampTimeline.Build(20, [new RampWindow(3, 4, 3.0)]));

        FootageAnchors anchors = ShadowTimelineTests.EditMyVideoAnchors();
        ValidationResult result = EditTimelineValidator.Validate(
            rippled,
            new EditTimelineValidationContext(
                rippled.ProjectId, ShadowTimelineWriter.AssetDurations(rippled, anchors),
                ShadowTimelineWriter.Owners(anchors, AssetRefKind.ProjectFile, rippled.ProjectId),
                ShadowTimelineWriter.Owners(anchors, AssetRefKind.StepResult, rippled.ProjectId)));
        result.Violations.Should().BeEmpty();
    }

    private static TimelineFoldResult FoldAnchored(FootageAnchors anchors, params TimelineAction[] actions)
    {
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

    [Fact]
    public void A_slowmo_with_silence_trim_mute_maps_each_mute_span_to_its_output_frame()
    {
        FootageAnchors anchors = ShadowTimelineTests.EditMyVideoAnchors();
        anchors.SetSilenceMutes([new AnchorWindow(6.0, 7.0)]);

        TimelineFoldResult r = FoldAnchored(anchors, Keep, Act(TimelineActionKind.SetDialogueMutes, []),
            Act(TimelineActionKind.AddRamp, ["e1"], ("ramp", "slowmo"), ("strength", "normal"), ("span", "medium")));

        r.Document.Tracks.Single(t => t.Name == "A1").MutedSpans.Should().Equal(new MutedSpan(210, 240));
        V1(r).Select(c => c.PlaybackRate).Should().Contain(0.5);
    }

    [Fact]
    public void A_shortening_ramp_keeps_the_ramps_family_and_keeps_the_mute_inside_the_programme()
    {
        FootageAnchors anchors = ShadowTimelineTests.EditMyVideoAnchors();
        anchors.SetSilenceMutes([new AnchorWindow(19.0, 20.0)]);

        TimelineFoldResult r = FoldAnchored(anchors, Keep, Act(TimelineActionKind.SetDialogueMutes, []),
            Act(TimelineActionKind.AddRamp, ["e1"], ("ramp", "speedup"), ("strength", "normal"), ("span", "medium")));

        long programEnd = r.Document.Tracks.SelectMany(t => t.Items).Max(i => i.RecordOut);
        IReadOnlyList<MutedSpan> muteSpans = r.Document.Tracks.Single(t => t.Name == "A1").MutedSpans!;
        muteSpans.Should().NotBeEmpty();
        muteSpans.Should().OnlyContain(s => s.EndFrame <= programEnd, "the mute moves with the ramp instead of running past the shortened programme");
        V1(r).Select(c => c.PlaybackRate).Should().Contain(rate => Math.Abs(rate - 2.0) < 1e-9, "the speedup ramp is still laid");
    }
}

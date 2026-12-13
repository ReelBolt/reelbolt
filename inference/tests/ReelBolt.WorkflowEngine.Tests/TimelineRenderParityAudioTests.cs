#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>S14: audio parity - track duck keys in the mix and the program loudness word as a render target.</summary>
public class TimelineRenderParityAudioTests
{
    private static readonly AssetRef AssetA = new(AssetRefKind.ProjectFile, Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"), null);
    private static readonly EditTimelineSettings Settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);

    private static readonly Dictionary<AssetRef, LocalAsset> Assets = new()
    {
        [AssetA] = new LocalAsset("/tmp/a.mp4", "a|100", new MediaProbeResult(10, 30, 1, 320, 180, "h264", "aac", 48000)),
    };

    private static Track MusicTrack(Keyframed<double>? duck) =>
        new(Guid.Parse("11111111-0000-4000-8000-000000000001"), TrackKind.Audio, "Music", null, 48, false, true, false, false, null,
            [new MediaClip(Guid.Parse("33333333-3333-4333-8333-333333333333"), "m", 0, 60, AssetA, 0, 1.0, true, null, null)], Duck: duck);

    private static string MixGraph(Track track)
    {
        EditTimeline doc = new(Guid.Parse("22222222-2222-4222-8222-222222222222"), Guid.NewGuid(), "d", Settings, [track], []);
        ResolvedRenderTarget target = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), Settings);
        IReadOnlyList<string> args = AudioMixBuilder.BuildMixArgs(SegmentPlanner.Plan(doc, null), target, Assets, "/scratch/mix.wav", 1, doc.Tracks, doc.Buses);
        return args[args.ToList().IndexOf("-filter_complex") + 1];
    }

    [Fact]
    public void A_track_without_duck_keys_mixes_as_before()
    {
        Track plain = MusicTrack(null);
        AudioMixBuilder.HasProcessing(plain).Should().BeFalse();
        MixGraph(plain).Should().NotContain("volume=").And.EndWith("[a0]anull,apad=whole_dur=2,atrim=duration=2,asetpts=PTS-STARTPTS[aout]");
    }

    [Fact]
    public void Duck_keys_become_an_automated_volume_on_the_track_bus()
    {
        Track ducked = MusicTrack(new Keyframed<double>(0, [new Keyframe<double>(0, 0, InterpKind.Linear), new Keyframe<double>(15, -12, InterpKind.Linear), new Keyframe<double>(45, -12, InterpKind.Linear)]));
        AudioMixBuilder.HasProcessing(ducked).Should().BeTrue();
        string graph = MixGraph(ducked);
        graph.Should().Contain("[a0]anull,volume='").And.Contain(":eval=frame,apad=whole_dur=2");
        graph.Should().Contain("[bus0]");
    }

    [Theory]
    [InlineData("social", -14.0, -1.5, 11.0)]
    [InlineData("streaming", -16.0, -1.5, 11.0)]
    [InlineData("broadcast", -23.0, -2.0, 15.0)]
    public void The_program_loudness_word_maps_to_the_RenderPlan_target(string word, double lufs, double tp, double lra)
    {
        TimelineRenderLoudness? t = TimelineRenderPresets.LoudnessForWord(word);
        t.Should().Be(new TimelineRenderLoudness(lufs, tp, lra));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("off")]
    public void No_word_or_off_is_no_normalisation(string? word) => TimelineRenderPresets.LoudnessForWord(word).Should().BeNull();

    private static RenderPlan SeamPlan(string? audioRamp)
    {
        AssetRef assetB = new(AssetRefKind.ProjectFile, Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"), null);
        Track track = new(Guid.Parse("11111111-0000-4000-8000-000000000002"), TrackKind.Audio, "A", null, 48, false, true, false, false, null,
        [
            new MediaClip(Guid.Parse("33333333-3333-4333-8333-333333333331"), "o", 0, 60, AssetA, 0, 1.0, true, null, null),
            new Transition(Guid.Parse("44444444-4444-4444-8444-444444444444"), "x", 60, 90, "fade", AudioRamp: audioRamp),
            new MediaClip(Guid.Parse("33333333-3333-4333-8333-333333333332"), "i", 90, 150, assetB, 60, 1.0, true, null, null)
        ]);
        EditTimeline doc = new(Guid.Parse("22222222-2222-4222-8222-222222222222"), Guid.NewGuid(), "d", Settings, [track], []);
        return SegmentPlanner.Plan(doc, null);
    }

    [Fact]
    public void A_seam_without_an_audio_word_or_with_crossfade_blends_over_the_whole_transition()
    {
        foreach (string? word in new string?[] { null, "crossfade" })
        {
            RenderPlan plan = SeamPlan(word);
            plan.AudioClips[0].FadeOut.Should().Be(new AudioFade(60, 90));
            plan.AudioClips[1].FadeIn.Should().Be(new AudioFade(60, 90));
        }
    }

    [Fact]
    public void A_seam_with_audio_none_is_a_hard_cut()
    {
        RenderPlan plan = SeamPlan("none");
        plan.AudioClips.Select(a => (a.StartFrame, a.EndFrame)).Should().Equal((0L, 75L), (75L, 150L));
        plan.AudioClips[0].FadeOut.Should().BeNull();
        plan.AudioClips[1].FadeIn.Should().BeNull();
    }

    [Fact]
    public void A_seam_with_dipToSilence_fades_out_then_in_through_the_middle()
    {
        RenderPlan plan = SeamPlan("dipToSilence");
        plan.AudioClips[0].FadeOut.Should().Be(new AudioFade(60, 75));
        plan.AudioClips[1].FadeIn.Should().Be(new AudioFade(75, 90));
    }

    [Theory]
    [InlineData("light", -6.0)]
    [InlineData("medium", -12.0)]
    [InlineData("deep", -20.0)]
    [InlineData(null, -12.0)]
    public void Duck_depth_words_map_to_dB(string? word, double db) => DuckWords.DepthDb(word).Should().Be(db);

    [Theory]
    [InlineData("fast", 120)]
    [InlineData("medium", 400)]
    [InlineData("slow", 800)]
    [InlineData(null, 120)]
    public void Duck_ramp_words_map_to_ms(string? word, int ms) => DuckWords.RampMs(word).Should().Be(ms);

    private static EditTimeline SeamDoc(string? audioRamp, ProgramIntent? program)
    {
        AssetRef assetB = new(AssetRefKind.ProjectFile, Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"), null);
        Track track = new(Guid.Parse("11111111-0000-4000-8000-000000000002"), TrackKind.Audio, "A", null, 48, false, true, false, false, null,
        [
            new MediaClip(Guid.Parse("33333333-3333-4333-8333-333333333331"), "o", 0, 60, AssetA, 0, 1.0, true, null, null),
            new Transition(Guid.Parse("44444444-4444-4444-8444-444444444444"), "x", 60, 90, "fade", AudioRamp: audioRamp),
            new MediaClip(Guid.Parse("33333333-3333-4333-8333-333333333332"), "i", 90, 150, assetB, 60, 1.0, true, null, null)
        ]);
        EditTimelineSettings settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0, program);
        return new EditTimeline(Guid.Parse("22222222-2222-4222-8222-222222222222"), Guid.NewGuid(), "d", settings, [track], []);
    }

    [Fact]
    public void A_none_seam_hard_cuts_at_the_middle_of_the_transition_and_leaves_no_silence()
    {
        RenderPlan plan = SegmentPlanner.Plan(SeamDoc("none", null), null);
        plan.AudioClips.Select(a => (a.StartFrame, a.EndFrame)).Should().Equal((0L, 75L), (75L, 150L));
        plan.AudioClips[0].FadeOut.Should().BeNull();
        plan.AudioClips[1].FadeIn.Should().BeNull();
    }

    [Fact]
    public void A_transition_without_its_own_audio_word_takes_the_program_seam_audio()
    {
        RenderPlan dip = SegmentPlanner.Plan(SeamDoc(null, new ProgramIntent(SeamAudio: "dipToSilence")), null);
        dip.AudioClips[0].FadeOut.Should().Be(new AudioFade(60, 75));
        dip.AudioClips[1].FadeIn.Should().Be(new AudioFade(75, 90));
        RenderPlan own = SegmentPlanner.Plan(SeamDoc("crossfade", new ProgramIntent(SeamAudio: "none")), null);
        own.AudioClips[0].FadeOut.Should().Be(new AudioFade(60, 90));
    }

    private static Track VoiceTrack(long from, long to) =>
        new(Guid.Parse("11111111-0000-4000-8000-000000000003"), TrackKind.Audio, "Voice", null, 48, false, true, false, false, null,
            [new MediaClip(Guid.Parse("33333333-3333-4333-8333-333333333340"), "v", from, to, AssetA, 0, 1.0, true, null, null)]);

    private static EditTimeline VoiceDoc(string? mode, string? depth = null, string? ramp = null, Keyframed<double>? existing = null)
    {
        EditTimelineSettings settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0, new ProgramIntent(VoiceOverMode: mode, DuckDepth: depth, DuckRamp: ramp));
        return new EditTimeline(Guid.NewGuid(), Guid.NewGuid(), "d", settings, [MusicTrack(existing) with { Name = "A1" }, VoiceTrack(60, 120)], []);
    }

    private static double Gain(double db) => Math.Pow(10, db / 20);

    [Fact]
    public void The_duck_solver_puts_the_ramps_inside_the_voice_window_and_interpolates_in_linear_gain()
    {
        EditTimeline solved = DuckSolver.Apply(VoiceDoc("duckDialogue", "deep", "medium"));
        IReadOnlyList<Keyframe<double>> keys = solved.Tracks.Single(t => t.Name == "A1").Duck!.Keys!;
        solved.Tracks.Single(t => t.Name == "Voice").Duck.Should().BeNull();
        keys.Select(k => k.Frame).Should().BeInAscendingOrder().And.OnlyContain(f => f >= 60 && f <= 120, "the ramps sit inside the window");
        (keys[0].Frame, keys[0].Value).Should().Be((60L, 0.0));
        (keys[^1].Frame, keys[^1].Value).Should().Be((120L, 0.0));
        keys.Single(k => k.Frame == 72).Value.Should().Be(-20.0);
        keys.Single(k => k.Frame == 108).Value.Should().Be(-20.0);
        // Halfway down the 12-frame ramp the GAIN is halfway between 1 and the floor (not the dB).
        Gain(keys.Single(k => k.Frame == 66).Value).Should().BeApproximately((1 + Gain(-20)) / 2, 0.01);
    }

    [Fact]
    public void The_duck_solver_defaults_to_the_voiceover_ramp_and_mutes_for_replace_dialogue()
    {
        IReadOnlyList<Keyframe<double>> keys = DuckSolver.Apply(VoiceDoc("duckDialogue")).Tracks.Single(t => t.Name == "A1").Duck!.Keys!;
        keys.Single(k => k.Frame == 64).Value.Should().Be(-12.0, "the null ramp word is the render plan's 120 ms (4 frames) and the null depth is medium");
        IReadOnlyList<Keyframe<double>> replace = DuckSolver.Apply(VoiceDoc("replaceDialogue")).Tracks.Single(t => t.Name == "A1").Duck!.Keys!;
        replace.Single(k => k.Frame == 64).Value.Should().Be(DuckSolver.MuteDb);
        replace.Single(k => k.Frame == 116).Value.Should().Be(DuckSolver.MuteDb);
    }

    [Fact]
    public void The_duck_solver_merges_overlapping_and_abutting_voice_lines()
    {
        Track voice = VoiceTrack(60, 90);
        Track second = voice with
        {
            Id = Guid.Parse("11111111-0000-4000-8000-000000000005"),
            Items = [new MediaClip(Guid.Parse("33333333-3333-4333-8333-333333333341"), "v2", 90, 120, AssetA, 0, 1.0, true, null, null)]
        };
        EditTimeline doc = VoiceDoc("duckDialogue");
        doc = doc with { Tracks = [doc.Tracks[0], voice, second] };
        IReadOnlyList<Keyframe<double>> keys = DuckSolver.Apply(doc).Tracks.Single(t => t.Name == "A1").Duck!.Keys!;
        keys.Where(k => k.Frame is > 64 and < 116).Should().OnlyContain(k => k.Value == -12.0, "the dialogue does not come back up at the join");
    }

    [Fact]
    public void The_duck_solver_is_identity_without_a_mode_or_over_music()
    {
        EditTimeline none = VoiceDoc(null);
        DuckSolver.Apply(none).Should().BeSameAs(none);
        EditTimeline over = VoiceDoc("overMusic");
        DuckSolver.Apply(over).Should().BeSameAs(over);
    }

    [Fact]
    public void The_duck_solver_keeps_a_duck_the_editor_drew_and_only_fills_a_bare_dialogue_track()
    {
        Keyframed<double> authored = new(0, [new Keyframe<double>(0, -3, InterpKind.Linear), new Keyframe<double>(10, -3, InterpKind.Linear)]);
        DuckSolver.Apply(VoiceDoc("duckDialogue", existing: authored)).Tracks.Single(t => t.Name == "A1").Duck.Should().BeSameAs(authored);
        Keyframed<double> staticDuck = new(-8);
        DuckSolver.Apply(VoiceDoc("duckDialogue", existing: staticDuck)).Tracks.Single(t => t.Name == "A1").Duck.Should().BeSameAs(staticDuck);
        DuckSolver.Apply(VoiceDoc("duckDialogue")).Tracks.Single(t => t.Name == "A1").Duck!.Keys!.Min(k => k.Frame).Should().Be(60);
    }

    private static EditTimeline Dub(int lines)
    {
        List<Item> clips = [];
        for (int i = 0; i < lines; i++)
            clips.Add(new MediaClip(Guid.Parse($"33333333-3333-4333-8333-{i + 1000:D12}"), $"v{i}", i * 20, i * 20 + 10, AssetA, 0, 1.0, true, null, null));
        Track voice = VoiceTrack(0, 1) with { Items = clips };
        EditTimeline doc = VoiceDoc("duckDialogue", "medium", "fast");
        return doc with { Tracks = [doc.Tracks[0], voice] };
    }

    [Fact]
    public void A_400_line_dub_is_fully_ducked_with_coarser_ramps_under_the_key_cap()
    {
        DuckSolver.Solution solved = DuckSolver.Solve(Dub(400));
        solved.UncoveredWindows.Should().Be(0);
        IReadOnlyList<Keyframe<double>> keys = solved.Document.Tracks.Single(t => t.Name == "A1").Duck!.Keys!;
        keys.Count.Should().BeLessThanOrEqualTo(EditTimelineValidator.MaxDenseKeyframes);
        keys.Select(k => k.Frame).Should().BeInAscendingOrder();
        keys.Last(k => k.Value < 0).Frame.Should().BeGreaterThan(7900, "the last line is ducked too");
    }

    [Fact]
    public void Past_the_hard_cap_the_solver_counts_the_lines_it_left_unducked_and_the_render_says_so()
    {
        DuckSolver.Solution solved = DuckSolver.Solve(Dub(1500));
        solved.UncoveredWindows.Should().Be(1500 - EditTimelineValidator.MaxDenseKeyframes / 4);
        solved.Document.Tracks.Single(t => t.Name == "A1").Duck!.Keys!.Count.Should().BeLessThanOrEqualTo(EditTimelineValidator.MaxDenseKeyframes);
    }

    [Fact]
    public void A_static_duck_at_the_floor_is_silence_like_a_keyed_one()
    {
        MixGraph(MusicTrack(new Keyframed<double>(-60))).Should().Contain("volume=0,");
    }

    [Fact]
    public void A_duck_with_a_static_value_and_no_keys_is_applied_not_ignored()
    {
        Track ducked = MusicTrack(new Keyframed<double>(-9));
        AudioMixBuilder.HasProcessing(ducked).Should().BeTrue();
        MixGraph(ducked).Should().Contain("volume=-9dB");
    }

    [Fact]
    public void A_4096_key_duck_builds_and_the_graph_goes_to_a_script_file()
    {
        List<Keyframe<double>> keys = [];
        for (int i = 0; i < 4096; i++) keys.Add(new Keyframe<double>(i * 2, i % 2 == 0 ? 0 : -12, InterpKind.Linear));
        Track track = MusicTrack(new Keyframed<double>(0, keys));
        EditTimeline doc = new(Guid.NewGuid(), Guid.NewGuid(), "d", Settings, [track], []);
        ResolvedRenderTarget target = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), Settings);
        string output = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mix-" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            IReadOnlyList<string> args = AudioMixBuilder.BuildMixArgs(SegmentPlanner.Plan(doc, null), target, Assets, output, 1, doc.Tracks, doc.Buses);
            args.Should().NotContain("-filter_complex").And.Contain("-filter_complex_script");
            string script = args[args.ToList().IndexOf("-filter_complex_script") + 1];
            System.IO.File.ReadAllText(script).Length.Should().BeGreaterThan(AudioMixBuilder.MaxInlineGraphChars);
        }
        finally
        {
            try { System.IO.File.Delete(output + ".filtergraph"); } catch (System.IO.IOException) { }
        }
    }

    private static EditTimeline AdjacentClips(ProgramIntent? program, long secondSourceIn)
    {
        AssetRef assetB = new(AssetRefKind.ProjectFile, Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"), null);
        Track video = new(Guid.Parse("11111111-0000-4000-8000-000000000004"), TrackKind.Video, "V", null, 64, false, true, false, false, null,
        [
            new MediaClip(Guid.Parse("33333333-3333-4333-8333-333333333351"), "a", 0, 60, AssetA, 0, 1.0, true, null, null),
            new MediaClip(Guid.Parse("33333333-3333-4333-8333-333333333352"), "b", 60, 120, assetB, secondSourceIn, 1.0, true, null, null)
        ]);
        EditTimelineSettings settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0, program);
        return new EditTimeline(Guid.NewGuid(), Guid.NewGuid(), "d", settings, [video], []);
    }

    [Fact]
    public void The_program_transition_word_puts_a_transition_on_every_clean_cut_and_keeps_a_cut_without_a_handle()
    {
        ProgramIntent program = new(Transition: "dissolve", TransitionFrames: 10, SeamAudio: "dipToSilence");
        EditTimeline seamed = SeamPolicy.Apply(AdjacentClips(program, 30));
        Transition seam = seamed.Tracks[0].Items.OfType<Transition>().Single();
        (seam.RecordIn, seam.RecordOut, seam.TransitionType, seam.AudioRamp).Should().Be((55L, 65L, "dissolve", "dipToSilence"));
        SeamPolicy.Apply(AdjacentClips(program, 0)).Tracks[0].Items.OfType<Transition>().Should().BeEmpty();
        EditTimeline plain = AdjacentClips(null, 30);
        SeamPolicy.Apply(plain).Should().BeSameAs(plain);
    }

    [Fact]
    public void The_program_transition_never_touches_music_sound_effect_or_voice_tracks()
    {
        ProgramIntent program = new(Transition: "dissolve", TransitionFrames: 10);
        EditTimeline baseDoc = AdjacentClips(program, 30);
        foreach (string name in new[] { "Music", "Sfx", "Voice" })
        {
            Track audio = baseDoc.Tracks[0] with { Id = Guid.NewGuid(), Kind = TrackKind.Audio, Name = name };
            EditTimeline doc = baseDoc with { Tracks = [audio] };
            SeamPolicy.Apply(doc).Should().BeSameAs(doc, name);
        }

        Track dialogue = baseDoc.Tracks[0] with { Id = Guid.NewGuid(), Kind = TrackKind.Audio, Name = "A1" };
        SeamPolicy.Apply(baseDoc with { Tracks = [dialogue] }).Tracks[0].Items.OfType<Transition>().Should().ContainSingle();
    }

    /// <summary>
    /// The plan spans, fades and mix graph of an old document (crossfade transition, keyframed clip gain, track fader and pan, no parity
    /// fields), captured from the code at 68f5835bd BEFORE any S14 change. The parity stages are identity for such a document.
    /// </summary>
    [Fact]
    public void An_old_document_plans_and_mixes_exactly_as_it_did_before_the_parity_work()
    {
        const string Pinned = """
0:0-90@0;0:60-150@30;1:0-150@0
-/60-90;60-90/-;-/-
[0:a]atrim=duration=3,asetpts=PTS-STARTPTS,aresample=48000,aformat=channel_layouts=stereo,afade=t=out:st=2:d=1,adelay=0|0,apad=whole_dur=5[a0];[1:a]atrim=duration=3,asetpts=PTS-STARTPTS,aresample=48000,aformat=channel_layouts=stereo,volume='pow(10,(if(lt(t,-1),if(lt(t,-2),0,(0+(-6)*clip((t--2)/(-1--2),0,1))),-6))/20)':eval=frame,afade=t=in:st=0:d=1,adelay=2000|2000,apad=whole_dur=5[a1];[2:a]atrim=duration=5,asetpts=PTS-STARTPTS,aresample=48000,aformat=channel_layouts=stereo,adelay=0|0,apad=whole_dur=5[a2];[a0][a1]amix=inputs=2:normalize=0:duration=longest,apad=whole_dur=5,atrim=duration=5[bus0];[a2]anull,volume=-9dB,pan=stereo|c0=1.175876*c0|c1=0.785695*c1,apad=whole_dur=5,atrim=duration=5[bus1];[bus0][bus1]amix=inputs=2:normalize=0:duration=longest,atrim=duration=5,asetpts=PTS-STARTPTS[aout]
""";
        OldDocumentPinSource.Build().Should().Be(Pinned);
    }
}

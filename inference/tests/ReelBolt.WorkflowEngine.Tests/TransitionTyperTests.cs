using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Analysis;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>The boundary typer on synthetic thumbnails whose true frames are known by construction.</summary>
public class TransitionTyperTests
{
    private const int P = TransitionTyper.ThumbPixels;

    private static byte[] Texture(int seed, int low = 0, int high = 255)
    {
        Random random = new(seed);
        return Enumerable.Range(0, P).Select(_ => (byte)random.Next(low, high + 1)).ToArray();
    }

    private static byte[] Noisy(byte[] frame, int index)
    {
        Random random = new(10_000 + index);
        return frame.Select(v => (byte)Math.Clamp(v + random.Next(-1, 2), 0, 255)).ToArray();
    }

    private static byte[] Blend(byte[] a, byte[] b, double t) =>
        a.Zip(b, (x, y) => (byte)Math.Round(x + (y - x) * t)).ToArray();

    private static byte[] Flat(int level) => Enumerable.Repeat((byte)level, P).ToArray();

    private static byte[] Join(IEnumerable<byte[]> frames) => frames.SelectMany(f => f).ToArray();

    private static IEnumerable<byte[]> Hold(byte[] frame, int count, int offset = 0) =>
        Enumerable.Range(0, count).Select(i => Noisy(frame, offset + i));

    [Fact]
    public void A_cut_between_two_textures_is_the_last_outgoing_and_first_incoming_frame()
    {
        byte[] clip = Join(Hold(Texture(1), 30).Concat(Hold(Texture(2), 30, 100)));

        TransitionAnalysis analysis = TransitionTyper.Analyse(clip, 25);

        analysis.Boundaries.Should().ContainSingle().Which.Should().Match<TransitionCandidate>(
            b => b.Type == TransitionTypes.Cut && b.FirstFrame == 29 && b.LastFrame == 30);
        analysis.Shots.Should().Equal(new TransitionShotFrames(0, 29), new TransitionShotFrames(30, 59));
    }

    [Fact]
    public void A_static_shot_with_codec_noise_has_no_boundary_and_one_shot()
    {
        TransitionAnalysis analysis = TransitionTyper.Analyse(Join(Hold(Texture(3), 80)), 25);

        analysis.Boundaries.Should().BeEmpty();
        analysis.Shots.Should().Equal(new TransitionShotFrames(0, 79));
    }

    [Fact]
    public void A_diffuse_jump_cut_of_five_grey_levels_inside_a_static_shot_is_a_subtle_cut()
    {
        byte[] a = Texture(4, 40, 200);
        byte[] b = a.Select((v, i) => (byte)(v + (i % 2 == 0 ? 8 : -8))).ToArray();
        byte[] clip = Join(Hold(a, 40).Concat(Hold(b, 40, 100)));

        TransitionAnalysis analysis = TransitionTyper.Analyse(clip, 25);

        TransitionCandidate cut = analysis.Boundaries.Should().ContainSingle().Subject;
        (cut.Type, cut.FirstFrame, cut.LastFrame).Should().Be((TransitionTypes.Cut, 39, 40));
        cut.Evidence["subtle"].Should().Be(1);
    }

    [Fact]
    public void A_change_below_the_subtle_floor_is_noise_not_a_cut()
    {
        byte[] a = Texture(5, 40, 200);
        byte[] b = a.Select((v, i) => (byte)(v + (i % 2 == 0 ? 3 : -3))).ToArray();

        TransitionTyper.Analyse(Join(Hold(a, 40).Concat(Hold(b, 40, 100))), 25).Boundaries.Should().BeEmpty();
    }

    [Fact]
    public void A_twelve_step_linear_blend_is_a_dissolve_from_the_last_pure_frame_to_the_first_pure_frame()
    {
        byte[] a = Texture(6, 20, 120);
        byte[] b = Texture(7, 130, 240);
        List<byte[]> frames = Hold(a, 30).ToList();
        frames.AddRange(Enumerable.Range(1, 11).Select(k => Blend(a, b, k / 12.0)));
        frames.AddRange(Hold(b, 30, 200));

        TransitionAnalysis analysis = TransitionTyper.Analyse(Join(frames), 25);

        TransitionCandidate dissolve = analysis.Boundaries.Should().ContainSingle().Subject;
        (dissolve.Type, dissolve.FirstFrame, dissolve.LastFrame).Should().Be((TransitionTypes.Dissolve, 29, 41));
        analysis.Shots.Should().Equal(new TransitionShotFrames(0, 29), new TransitionShotFrames(41, 70));
    }

    [Fact]
    public void A_blend_longer_than_two_seconds_is_not_called_a_transition()
    {
        byte[] a = Texture(8, 20, 120);
        byte[] b = Texture(9, 130, 240);
        List<byte[]> frames = Hold(a, 30).ToList();
        frames.AddRange(Enumerable.Range(1, 74).Select(k => Blend(a, b, k / 75.0)));
        frames.AddRange(Hold(b, 30, 200));

        TransitionTyper.Analyse(Join(frames), 25).Boundaries.Should().BeEmpty();
    }

    [Fact]
    public void A_fade_in_from_black_at_the_start_trims_the_head_of_the_first_shot()
    {
        byte[] scene = Texture(10, 60, 220);
        List<byte[]> frames = Hold(Flat(2), 10).ToList();
        frames.AddRange(Enumerable.Range(1, 9).Select(k => Blend(Flat(2), scene, k / 10.0)));
        frames.AddRange(Hold(scene, 40, 300));

        TransitionAnalysis analysis = TransitionTyper.Analyse(Join(frames), 25);

        TransitionCandidate fade = analysis.Boundaries.Should().ContainSingle().Subject;
        (fade.Type, fade.FirstFrame, fade.LastFrame).Should().Be((TransitionTypes.FadeIn, 9, 19));
        analysis.Shots.Should().Equal(new TransitionShotFrames(19, 58));
    }

    [Fact]
    public void A_fade_out_to_black_at_the_end_trims_the_tail_of_the_last_shot()
    {
        byte[] scene = Texture(11, 60, 220);
        List<byte[]> frames = Hold(scene, 40).ToList();
        frames.AddRange(Enumerable.Range(1, 9).Select(k => Blend(scene, Flat(2), k / 10.0)));
        frames.AddRange(Hold(Flat(2), 10, 300));

        TransitionAnalysis analysis = TransitionTyper.Analyse(Join(frames), 25);

        TransitionCandidate fade = analysis.Boundaries.Should().ContainSingle().Subject;
        (fade.Type, fade.FirstFrame, fade.LastFrame).Should().Be((TransitionTypes.FadeOut, 39, 49));
        analysis.Shots.Should().Equal(new TransitionShotFrames(0, 39));
    }

    [Fact]
    public void A_dip_through_white_is_one_dip_to_white()
    {
        byte[] a = Texture(12, 40, 160);
        byte[] b = Texture(13, 40, 160);
        byte[] white = Flat(254);
        List<byte[]> frames = Hold(a, 30).ToList();
        frames.AddRange(Enumerable.Range(1, 7).Select(k => Blend(a, white, k / 8.0)));
        frames.AddRange(Hold(white, 6, 400));
        frames.AddRange(Enumerable.Range(1, 7).Select(k => Blend(white, b, k / 8.0)));
        frames.AddRange(Hold(b, 30, 500));

        TransitionCandidate dip = TransitionTyper.Analyse(Join(frames), 25).Boundaries.Should().ContainSingle().Subject;

        dip.Type.Should().Be(TransitionTypes.DipToWhite);
    }

    [Fact]
    public void A_two_frame_flash_that_gives_the_picture_back_is_one_flash_inside_one_shot()
    {
        byte[] scene = Texture(14, 30, 180);
        List<byte[]> frames = Hold(scene, 30).ToList();
        frames.AddRange(Hold(Flat(250), 2, 100));
        frames.AddRange(Hold(scene, 30, 200));

        TransitionAnalysis analysis = TransitionTyper.Analyse(Join(frames), 25);

        analysis.Boundaries.Should().ContainSingle().Which.Should().Match<TransitionCandidate>(
            b => b.Type == TransitionTypes.Flash && b.FirstFrame == 29 && b.LastFrame == 32 && b.Effect == TransitionEffect.None);
        analysis.Shots.Should().Equal(new TransitionShotFrames(0, 61));
    }

    [Fact]
    public void Two_changes_inside_the_minimum_shot_to_a_different_picture_are_one_whip_not_two_cuts()
    {
        List<byte[]> frames = Hold(Texture(15), 30).ToList();
        frames.AddRange(Hold(Texture(16), 2, 100));
        frames.AddRange(Hold(Texture(17), 30, 200));

        TransitionAnalysis analysis = TransitionTyper.Analyse(Join(frames), 25);

        analysis.Boundaries.Should().ContainSingle().Which.Should().Match<TransitionCandidate>(
            b => b.Type == TransitionTypes.Whip && b.FirstFrame == 29 && b.LastFrame == 32);
    }

    [Fact]
    public void The_minimum_shot_length_scales_with_the_frame_rate()
    {
        List<byte[]> frames = Hold(Texture(18), 60).ToList();
        frames.AddRange(Hold(Texture(19), 6, 100));
        frames.AddRange(Hold(Texture(20), 60, 200));

        TransitionTyper.Analyse(Join(frames), 25).Boundaries.Select(b => b.Type).Should().Equal(TransitionTypes.Cut, TransitionTypes.Cut);
        TransitionTyper.Analyse(Join(frames), 120).Boundaries.Select(b => b.Type).Should().Equal(TransitionTypes.Whip);
    }

    [Fact]
    public void An_empty_input_is_no_frames_and_one_frame_is_one_shot()
    {
        TransitionTyper.Analyse([], 25).Should().Match<TransitionAnalysis>(a => a.FrameCount == 0 && a.Shots.Count == 0);
        TransitionTyper.Analyse(Texture(21), 25).Shots.Should().Equal(new TransitionShotFrames(0, 0));
    }

    [Fact]
    public void Frame_times_come_from_the_frame_rate_and_the_stream_start_time()
    {
        List<byte[]> frames = Hold(Texture(22), 30).ToList();
        frames.AddRange(Hold(Texture(23), 30, 100));
        TransitionAnalysis analysis = TransitionTyper.Analyse(Join(frames), 30000.0 / 1001);

        TransitionsResult result = TransitionsResultBuilder.Build(analysis, 30000, 1001, 1.5, []);

        TransitionBoundaryItem cut = result.Boundaries.Should().ContainSingle().Subject;
        cut.StartSec.Should().BeApproximately(1.5 + 29 * 1001 / 30000.0, 1e-6);
        cut.EndSec.Should().BeApproximately(1.5 + 30 * 1001 / 30000.0, 1e-6);
        result.Shots[1].StartSec.Should().BeApproximately(1.5 + 30 * 1001 / 30000.0, 1e-6);
        result.Shots[1].EndSec.Should().BeApproximately(1.5 + 60 * 1001 / 30000.0, 1e-6);
    }
}

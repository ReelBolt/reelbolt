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

/// <summary>S12: grade words as nodes, title box / size policy / legibility floor, and the media-overlay border.</summary>
public class TimelineRenderParityTitleGradeTests
{
    private static readonly Guid ProjectId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly AssetRef AssetA = new(AssetRefKind.ProjectFile, Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"), null);
    private static readonly EditTimelineSettings Settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);

    private static readonly Dictionary<AssetRef, LocalAsset> Assets = new()
    {
        [AssetA] = new LocalAsset("/tmp/a.mp4", "a|100", new MediaProbeResult(10, 30, 1, 320, 180, "h264", "aac", 48000)),
    };

    private static MediaClip Clip(ClipBorder? border = null, string? purpose = null, MediaOverlay? overlay = null, ClipTransform? transform = null) =>
        new(Guid.NewGuid(), "clip", 0, 30, AssetA, 0, 1.0, true, null,
            null, transform, null, false, false, 0, 0, null, null, null, null, false, null, "frame", null, "stereo", null, null, null, null, Border: border, Purpose: purpose, Overlay: overlay);

    private static Track TrackOf(params Item[] items) =>
        new(Guid.NewGuid(), TrackKind.Video, "T", null, 64, false, true, false, false, null, items);

    private static TitleClip Title(string text, TitleBox? box = null, string? policy = null, double? floor = null, double size = 48) =>
        new(Guid.NewGuid(), "t", 0, 30, text, FontSize: size, Box: box, SizePolicy: policy, LegibilityFloor: floor);

    private static EditTimeline Doc(params Track[] tracks) => new(Guid.NewGuid(), ProjectId, "doc", Settings, tracks, []);

    private static ResolvedRenderTarget Target() => TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), Settings);

    private static string Graph(EditTimeline doc)
    {
        RegionFilterGraphBuilder.RegionArgv argv = RegionFilterGraphBuilder.Build(SegmentPlanner.Plan(doc, null).Regions[0], Target(), Assets, "/scratch/r.mp4", "/fonts/f.ttf", n => $"/scratch/t-{n}.txt", 2,
            lutFilePathFor: n => $"/scratch/lut-{n}.cube", stabilizePathFor: n => $"/scratch/stab-{n}.trf");
        return argv.Args[argv.Args.ToList().IndexOf("-filter_complex") + 1];
    }

    private static string Hash(EditTimeline doc) => RegionRecipeHasher.Hash(SegmentPlanner.Plan(doc, null).Regions[0], Target(), Assets, "f");

    [Fact]
    public void Plain_title_graph_is_the_pre_parity_graph_byte_for_byte()
    {
        // Pinned literal: the graph a plain title produced before S12 (no box, policy or floor), so an old document renders unchanged.
        Graph(Doc(TrackOf(Title("hello")))).Should().Be(
            "color=c=black:s=320x180:r=30/1:d=1[base];[base]drawtext=fontfile='/fonts/f.ttf':textfile='/scratch/t-0.txt':expansion=none:" +
            "fontsize=48:fontcolor=#FFFFFF:borderw=2:bordercolor=black@0.6:x=(w-text_w)/2:y=(h-text_h)/2[t0];[t0]format=yuv420p[vout]");
    }

    [Fact]
    public void Centred_title_box_is_the_compiles_drawbox_accent_plus_drawtext_pair()
    {
        // 320x180 centre anchor: 82 % wide (262), 16 % high (29), centred -> x=29, y=75 (the compile's ComputeAccentBoxPixels).
        string graph = Graph(Doc(TrackOf(Title("hello", box: new TitleBox("#112233", 2.0, 0.05)))));
        graph.Should().Contain("drawbox=x=29:y=75:w=262:h=29:color=#112233@1:t=fill,drawtext=")
            .And.Contain("x=29+(262-text_w)/2:y=75+(29-text_h)/2").And.Contain("expansion=none").And.NotContain("boxcolor");
        Hash(Doc(TrackOf(Title("hello", box: new TitleBox())))).Should().NotBe(Hash(Doc(TrackOf(Title("hello")))));
    }

    [Fact]
    public void Title_box_on_an_expression_position_stays_drawtext_box_and_is_reported_approximate()
    {
        TitleClip lowerThird = new(Guid.NewGuid(), "t", 0, 30, "hello", Template: "lowerThird", Box: new TitleBox("#112233", 0.5, 0.05));
        RegionFilterGraphBuilder.RegionArgv argv = RegionFilterGraphBuilder.Build(SegmentPlanner.Plan(Doc(TrackOf(lowerThird)), null).Regions[0], Target(), Assets, "/scratch/r.mp4", "/fonts/f.ttf", n => $"/scratch/t-{n}.txt", 2);
        string graph = argv.Args[argv.Args.ToList().IndexOf("-filter_complex") + 1];
        graph.Should().Contain("box=1:boxcolor=#112233@0.5:boxborderw=9").And.NotContain("drawbox");
        argv.Approximations.Should().ContainSingle().Which.Should().Contain("box drawn as drawtext box=1");
        // a centred title reports nothing
        RegionFilterGraphBuilder.Build(SegmentPlanner.Plan(Doc(TrackOf(Title("hello", box: new TitleBox()))), null).Regions[0], Target(), Assets, "/scratch/r.mp4", "/fonts/f.ttf", n => $"/scratch/t-{n}.txt", 2)
            .Approximations.Should().BeNull();
    }

    [Fact]
    public void Title_box_with_a_bad_colour_falls_back_to_black()
    {
        Graph(Doc(TrackOf(Title("hello", box: new TitleBox("red;x", 0.5, 0))))).Should().Contain("color=#000000@0.5:t=fill");
    }

    [Fact]
    public void AutoShrink_only_shrinks_and_fitWidth_fills()
    {
        // 320 wide: 0.9*320/(10*0.6) = 48 -> a 20 chars line shrinks a 48px title to 24, fitWidth of 5 chars grows to the 90 px cap (half the height).
        Graph(Doc(TrackOf(Title("aaaaaaaaaaaaaaaaaaaa", policy: "autoShrink")))).Should().Contain("fontsize=24:");
        Graph(Doc(TrackOf(Title("aa", policy: "autoShrink", size: 20)))).Should().Contain("fontsize=20:");
        Graph(Doc(TrackOf(Title("aaaaa", policy: "fitWidth")))).Should().Contain("fontsize=90:");
        Graph(Doc(TrackOf(Title("aaaaa", policy: "fixed")))).Should().Contain("fontsize=48:");
    }

    [Fact]
    public void Legibility_floor_is_a_cap_height_through_the_compiles_sizing()
    {
        // 0.1 -> 10% cap height of a 180 px canvas: the font whose capitals reach it is ceil(180*10/100/0.7) = 26 px.
        OverlayTextSizing.FontPxForCap(180, 10).Should().Be(26);
        Graph(Doc(TrackOf(Title("hi", size: 10, floor: 0.1)))).Should().Contain("fontsize=26:");
        Graph(Doc(TrackOf(Title("hi", size: 40, floor: 0.1)))).Should().Contain("fontsize=40:");
        // the compile's own clamp (12 %) applies to a larger floor
        Graph(Doc(TrackOf(Title("hi", size: 10, floor: 0.2)))).Should().Contain($"fontsize={OverlayTextSizing.FontPxForCap(180, 12)}:");
    }

    [Fact]
    public void Media_border_is_padded_around_the_fitted_picture_and_clamped()
    {
        Graph(Doc(TrackOf(Clip()))).Should().NotContain("pad=iw+");
        // 0.01 * 320 = 3 output px, as the pad colour, straight after the fit (no canvas pad: the picture keeps its own rectangle)
        Graph(Doc(TrackOf(Clip(new ClipBorder(0.01, "#FF0000"))))).Should().Contain("force_original_aspect_ratio=decrease,pad=iw+6:ih+6:3:3:color=0xFF0000,setsar=1");
        // clamp at the validator's 0.1 of the canvas width: 0.5 would be 160 px, the cap is 32
        Graph(Doc(TrackOf(Clip(new ClipBorder(0.5))))).Should().Contain("pad=iw+64:ih+64:32:32");
        Hash(Doc(TrackOf(Clip(new ClipBorder(0.01))))).Should().NotBe(Hash(Doc(TrackOf(Clip()))));
    }

    [Fact]
    public void Media_border_stays_its_output_width_on_a_scaled_inset()
    {
        // a picture-in-picture inset at scale 0.36: 3 output px needs round(3 / 0.36) = 8 px in the pre-scale picture
        ClipTransform inset = new(Scale: new Keyframed<double>(0.36));
        Graph(Doc(TrackOf(Clip(new ClipBorder(0.01), transform: inset)))).Should().Contain("pad=iw+16:ih+16:8:8:color=0xFFFFFF")
            .And.Contain("scale=w='trunc(iw*(0.36)/2)*2'");
        // an animated scale is not compensated
        ClipTransform animated = new(Scale: new Keyframed<double>(1, [new Keyframe<double>(0, 1, InterpKind.Linear), new Keyframe<double>(10, 0.5, InterpKind.Linear)]));
        Graph(Doc(TrackOf(Clip(new ClipBorder(0.01), transform: animated)))).Should().Contain("pad=iw+6:ih+6:3:3");
    }

    [Fact]
    public void Media_border_comes_after_the_grade_and_before_the_rotate_and_opacity()
    {
        EditTimelineSettings graded = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0, new ProgramIntent(Grade: new ProgramGrade("warm")));
        ClipTransform turned = new(Rotation: new Keyframed<double>(10), Opacity: new Keyframed<double>(0.5));
        EditTimeline doc = new(Guid.NewGuid(), ProjectId, "doc", graded, [TrackOf(Clip(new ClipBorder(0.01), transform: turned))], []);
        string graph = Graph(doc);
        int fit = graph.IndexOf("force_original_aspect_ratio=decrease", StringComparison.Ordinal);
        int grade = graph.IndexOf("colorbalance", StringComparison.Ordinal);
        int pad = graph.IndexOf("pad=iw+", StringComparison.Ordinal);
        int rotate = graph.IndexOf("rotate=", StringComparison.Ordinal);
        int opacity = graph.IndexOf("colorchannelmixer=aa=", StringComparison.Ordinal);
        fit.Should().BeLessThan(grade);
        grade.Should().BeLessThan(pad);
        pad.Should().BeLessThan(rotate);
        rotate.Should().BeLessThan(opacity);
    }

    [Fact]
    public void Rounded_border_draws_the_ring_through_an_alpha_geq_with_the_validators_radius_clamp()
    {
        string graph = Graph(Doc(TrackOf(Clip(new ClipBorder(0.01, "#00FF00", 0.05)))));
        graph.Should().Contain("format=rgba,pad=iw+6:ih+6:3:3:color=0x00000000,geq=").And.Contain("g(X,Y)*(1-").And.Contain("hypot(max(min(16,min(W,H)/2)-");
        // radius clamps at the validator's 0.5 of the canvas width (160); the filter then holds it to half the padded picture's short side
        Graph(Doc(TrackOf(Clip(new ClipBorder(0.01, "#00FF00", 0.9))))).Should().Contain("hypot(max(min(160,min(W,H)/2)-");
    }

    private static EditTimeline Graded(ProgramGrade grade, params Track[] tracks) =>
        new(Guid.NewGuid(), ProjectId, "doc", new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0, new ProgramIntent(Grade: grade)), tracks, []);

    [Theory]
    [InlineData("warm", "subtle")]
    [InlineData("warm", "normal")]
    [InlineData("cool", "strong")]
    [InlineData("filmic", "normal")]
    [InlineData("vibrant", "strong")]
    [InlineData("muted", "subtle")]
    [InlineData("mono", "normal")]
    public void Program_grade_is_the_compiles_own_chain_for_every_look_and_strength(string look, string strength)
    {
        string title = char.ToUpperInvariant(look[0]) + look[1..], str = char.ToUpperInvariant(strength[0]) + strength[1..];
        string chain = ColorGradeFilterBuilder.BuildFilterChain(title, str, "Lifted", "Softened")!;
        Graph(Graded(new ProgramGrade(look, strength, "lifted", "softened"), TrackOf(Clip()))).Should().Contain(chain);
    }

    [Fact]
    public void Program_grade_none_changes_nothing_and_a_real_grade_changes_the_hash()
    {
        EditTimeline plain = Doc(TrackOf(Clip()));
        Graph(Graded(new ProgramGrade("none"), TrackOf(Clip()))).Should().NotContain("colorbalance").And.NotContain("eq=");
        Hash(Graded(new ProgramGrade("warm"), TrackOf(Clip()))).Should().NotBe(Hash(plain));
        Hash(Graded(new ProgramGrade("warm", "strong"), TrackOf(Clip()))).Should().NotBe(Hash(Graded(new ProgramGrade("warm"), TrackOf(Clip()))));
    }

    [Fact]
    public void Program_grade_skips_overlay_coldOpen_endCard_and_title_intent_clips_and_titles_but_grades_cutaways_and_bridges()
    {
        string chain = ColorGradeFilterBuilder.BuildFilterChain("Warm", "Normal", "Neutral", "Neutral")!;
        Graph(Graded(new ProgramGrade("warm"), TrackOf(Clip(overlay: new MediaOverlay("card"))))).Should().NotContain(chain);
        Graph(Graded(new ProgramGrade("warm"), TrackOf(Clip(purpose: "coldOpen")))).Should().NotContain(chain);
        Graph(Graded(new ProgramGrade("warm"), TrackOf(Clip(purpose: "endCard")))).Should().NotContain(chain);
        // the compile paints cutaways before the grade and splices seam bridges into the cut: both are graded
        Graph(Graded(new ProgramGrade("warm"), TrackOf(Clip(purpose: "cutaway")))).Should().Contain(chain);
        Graph(Graded(new ProgramGrade("warm"), TrackOf(Clip(purpose: "seamBridge")))).Should().Contain(chain);
        MediaClip titled = Clip() with { Intent = new ItemIntent("title") };
        Graph(Graded(new ProgramGrade("warm"), TrackOf(titled))).Should().NotContain(chain);
        // footage under a title: the title's own drawtext carries no grade filters
        string graph = Graph(Graded(new ProgramGrade("warm"), TrackOf(Clip()), TrackOf(Title("hi"))));
        graph.Should().Contain(chain);
        graph[graph.IndexOf("drawtext", StringComparison.Ordinal)..].Should().NotContain("colorbalance");
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>S12: one real-ffmpeg compare: a program-graded timeline region against the compile's own grade chain on the same frames.</summary>
public sealed class TimelineRenderParityFfmpegTests
{
    private static readonly Guid ProjectId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly AssetRef AssetA = new(AssetRefKind.ProjectFile, Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"), null);

    private static void Run(IEnumerable<string> args, string? rawOut = null)
    {
        ProcessStartInfo psi = new("ffmpeg") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        System.Threading.Tasks.Task<string> stderr = p.StandardError.ReadToEndAsync();
        System.Threading.Tasks.Task<string> stdout = p.StandardOutput.ReadToEndAsync();
        if (!p.WaitForExit(120_000))
        {
            p.Kill(entireProcessTree: true);
            throw new TimeoutException("ffmpeg did not finish within 120 s");
        }

        p.ExitCode.Should().Be(0, stderr.GetAwaiter().GetResult());
    }

    [FfmpegFact]
    public void A_program_graded_region_matches_the_compiles_grade_chain_on_the_same_frames()
    {
        string dir = Path.Combine(Path.GetTempPath(), "s12-parity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string source = Path.Combine(dir, "src.mp4");
            Run(["-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=s=320x180:r=30:d=1", "-pix_fmt", "yuv420p", source]);

            EditTimelineSettings settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0,
                new ProgramIntent(Grade: new ProgramGrade("filmic", "strong", "lifted", "softened")));
            MediaClip clip = new(Guid.NewGuid(), "c", 0, 30, AssetA, 0, 1.0, true, null,
                null, null, null, false, false, 0, 0, null, null, null, null, false, null, "frame", null, "stereo", null, null, null, null);
            Track track = new(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null, [clip]);
            EditTimeline doc = new(Guid.NewGuid(), ProjectId, "doc", settings, [track], []);
            ResolvedRenderTarget target = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), settings);
            Dictionary<AssetRef, LocalAsset> assets = new() { [AssetA] = new LocalAsset(source, "a|1", new MediaProbeResult(1, 30, 1, 320, 180, "h264", "aac", 48000)) };

            string region = Path.Combine(dir, "region.mp4");
            RegionFilterGraphBuilder.RegionArgv argv = RegionFilterGraphBuilder.Build(SegmentPlanner.Plan(doc, null).Regions[0], target, assets, region, "/nonexistent.ttf", n => Path.Combine(dir, $"t{n}.txt"), 2,
                lutFilePathFor: n => Path.Combine(dir, $"l{n}.cube"), stabilizePathFor: n => Path.Combine(dir, $"s{n}.trf"));
            Run(argv.Args);

            string chain = ColorGradeFilterBuilder.BuildFilterChain("Filmic", "Strong", "Lifted", "Softened")!;
            string direct = Path.Combine(dir, "direct.mp4");
            Run(["-v", "error", "-y", "-i", source, "-vf", chain + ",format=yuv420p", direct]);

            byte[] a = Frame(region, dir, "a.raw"), b = Frame(direct, dir, "b.raw");
            a.Length.Should().Be(b.Length).And.BeGreaterThan(0);
            double mean = a.Zip(b, (x, y) => Math.Abs(x - y)).Average();
            mean.Should().BeLessThan(3.0, "the timeline stage runs the compile's own chain, so the frames match up to encoder rounding");

            // and the grade really did something: the ungraded source differs from the graded frame
            string plain = Path.Combine(dir, "plain.mp4");
            Run(["-v", "error", "-y", "-i", source, "-vf", "format=yuv420p", plain]);
            Frame(plain, dir, "p.raw").Zip(a, (x, y) => Math.Abs(x - y)).Average().Should().BeGreaterThan(mean);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [FfmpegFact]
    public void A_region_with_a_keyframed_shrinking_scale_and_a_grade_renders_without_aborting_ffmpeg()
    {
        string dir = Path.Combine(Path.GetTempPath(), "s12-shrink-grade-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string source = Path.Combine(dir, "src.mp4");
            Run(["-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=s=320x180:r=30:d=1", "-pix_fmt", "yuv420p", source]);

            EditTimelineSettings settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);
            MediaClip clip = new(Guid.NewGuid(), "c", 0, 30, AssetA, 0, 1.0, true, null,
                Transform: new ClipTransform(Scale: new Keyframed<double>(2,
                    [new Keyframe<double>(0, 2, InterpKind.Linear), new Keyframe<double>(20, 1.25, InterpKind.Linear)])),
                Grade: new GradeStack(true, [new GradeNode(Guid.NewGuid(), "Warm", true, new GradePrimaries(Exposure: 0.5))]));
            Track track = new(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null, [clip]);
            EditTimeline doc = new(Guid.NewGuid(), ProjectId, "doc", settings, [track], []);
            ResolvedRenderTarget target = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), settings);
            Dictionary<AssetRef, LocalAsset> assets = new() { [AssetA] = new LocalAsset(source, "a|1", new MediaProbeResult(1, 30, 1, 320, 180, "h264", "aac", 48000)) };

            string region = Path.Combine(dir, "region.mp4");
            RegionFilterGraphBuilder.RegionArgv argv = RegionFilterGraphBuilder.Build(SegmentPlanner.Plan(doc, null).Regions[0], target, assets, region, "/nonexistent.ttf", n => Path.Combine(dir, $"t{n}.txt"), 2,
                lutFilePathFor: n => Path.Combine(dir, $"l{n}.cube"), stabilizePathFor: n => Path.Combine(dir, $"s{n}.trf"));
            Run(argv.Args);

            new FileInfo(region).Length.Should().BeGreaterThan(0);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [FfmpegTheory]
    [InlineData(0.0, false)]
    [InlineData(0.05, false)]
    [InlineData(0.0, true)]
    public void A_bordered_inset_renders_the_border_around_the_picture_ungraded_with_rounded_corners_when_asked(double radius, bool warmGrade)
    {
        string dir = Path.Combine(Path.GetTempPath(), "s12-border-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string source = Path.Combine(dir, "src.mp4");
            Run(["-v", "error", "-y", "-f", "lavfi", "-i", "color=c=blue:s=320x180:r=30:d=1", "-pix_fmt", "yuv420p", source]);
            EditTimelineSettings settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0,
                warmGrade ? new ProgramIntent(Grade: new ProgramGrade("warm", "strong")) : null);
            // an inset at half scale: 160x90 picture, a 10 px border (0.03 of 320), so 20 px before the scale
            MediaClip clip = new(Guid.NewGuid(), "c", 0, 30, AssetA, 0, 1.0, true, null,
                null, new ClipTransform(Scale: new Keyframed<double>(0.5)), null, false, false, 0, 0, null, null, null, null, false, null, "frame", null, "stereo", null, null, null, null, Border: new ClipBorder(0.03, "#FF0000", radius));
            Track track = new(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null, [clip]);
            EditTimeline doc = new(Guid.NewGuid(), ProjectId, "doc", settings, [track], []);
            ResolvedRenderTarget target = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), settings);
            Dictionary<AssetRef, LocalAsset> assets = new() { [AssetA] = new LocalAsset(source, "a|1", new MediaProbeResult(1, 30, 1, 320, 180, "h264", "aac", 48000)) };
            string region = Path.Combine(dir, "region.mp4");
            RegionFilterGraphBuilder.RegionArgv argv = RegionFilterGraphBuilder.Build(SegmentPlanner.Plan(doc, null).Regions[0], target, assets, region, "/nonexistent.ttf", n => Path.Combine(dir, $"t{n}.txt"), 2,
                lutFilePathFor: n => Path.Combine(dir, $"l{n}.cube"), stabilizePathFor: n => Path.Combine(dir, $"s{n}.trf"));
            Run(argv.Args);

            // the padded picture is 180x110 centred on 320x180: x 70..250, y 35..145; the border band is 10 px wide
            byte[] rgb = Frame(region, dir, "f.raw");
            (int r, int g, int b) Pixel(int x, int y) => (rgb[((y * 320) + x) * 3], rgb[((y * 320) + x) * 3 + 1], rgb[((y * 320) + x) * 3 + 2]);
            (int r, int g, int b) edge = Pixel(75, 90), centre = Pixel(160, 90), corner = Pixel(71, 36), outside = Pixel(20, 90);
            edge.r.Should().BeGreaterThan(200, "the left border band");
            edge.g.Should().BeLessThan(40, "the border colour is not graded (a warm grade would move it)");
            edge.b.Should().BeLessThan(40);
            outside.r.Should().BeLessThan(40, "nothing is drawn outside the inset");
            if (!warmGrade) centre.b.Should().BeGreaterThan(120, "the picture is blue inside the border");
            if (radius > 0) corner.r.Should().BeLessThan(80, "a rounded corner is cut away, leaving the black base");
            else corner.r.Should().BeGreaterThan(200, "a square corner is border");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    private static byte[] Frame(string video, string dir, string name)
    {
        string raw = Path.Combine(dir, name);
        Run(["-v", "error", "-y", "-i", video, "-vf", "select=eq(n\\,10)", "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", raw]);
        return File.ReadAllBytes(raw);
    }
}

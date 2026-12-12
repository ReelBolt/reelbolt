#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// real ffmpeg on the region argv the renderer builds for a media overlay. A solid-red base with a solid-blue
/// overlay clip on the track above: a picture-in-picture shows blue only inside its anchored inset, a card fills the frame
/// (VideoCompile's card is full-frame at 0:0 and ignores size and anchor). Returns early where ffmpeg or libx264 is absent.
/// </summary>
public class OverlayRenderRealFfmpegTests
{
    private static readonly Guid ProjectId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly AssetRef Red = new(AssetRefKind.ProjectFile, Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"), null);
    private static readonly AssetRef Blue = new(AssetRefKind.ProjectFile, Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"), null);
    private static readonly EditTimelineSettings Settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);

    private static bool FfmpegWithX264()
    {
        try
        {
            ProcessStartInfo psi = new("ffmpeg") { RedirectStandardOutput = true };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-encoders");
            using Process p = Process.Start(psi)!;
            string o = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return o.Contains("libx264", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    private static byte[] Ffmpeg(IEnumerable<string> args, bool captureStdout = false)
    {
        ProcessStartInfo psi = new("ffmpeg") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in new[] { "-hide_banner", "-nostdin", "-loglevel", "error" }.Concat(args)) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        using MemoryStream stdout = new();
        Task copy = p.StandardOutput.BaseStream.CopyToAsync(stdout);
        string err = p.StandardError.ReadToEnd();
        copy.Wait();
        p.WaitForExit();
        p.ExitCode.Should().Be(0, err);
        return captureStdout ? stdout.ToArray() : [];
    }

    /// <summary>Materialises the graph script and text files the argv reads, then runs it.</summary>
    private static void RunRegion(RegionFilterGraphBuilder.RegionArgv argv)
    {
        foreach (RegionFilterGraphBuilder.TextFile file in argv.TextFiles.Concat(argv.GraphFile is null ? [] : [argv.GraphFile])) File.WriteAllText(file.Path, file.Contents);
        Ffmpeg(["-y", .. argv.Args]);
    }

    private static void Solid(string colour, string path) =>
        Ffmpeg(["-f", "lavfi", "-i", $"color=c={colour}:s=320x180:r=30:d=2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", path]);

    private static Track VideoTrack(string id, params Item[] items) =>
        new(Guid.Parse($"{id}{id}{id}{id}{id}{id}{id}{id}-0000-4000-8000-000000000000"), TrackKind.Video, $"V{id}", null, 64, false, true, false, false, null, items);

    private static MediaClip Clip(string id, AssetRef asset, MediaOverlay? overlay = null) =>
        new(Guid.Parse($"{id}{id}{id}{id}{id}{id}{id}{id}-{id}{id}{id}{id}-4{id}{id}{id}-8{id}{id}{id}-{id}{id}{id}{id}{id}{id}{id}{id}{id}{id}{id}{id}"), $"clip-{id}", 0, 30, asset, Overlay: overlay);

    /// <summary>Renders one region, returns the file path of the output and the frame bytes (32x18 rgb24) at 0.5 s.</summary>
    private static async Task<(string Output, byte[] Pixels, MeasuredFacts Facts)> RenderAsync(string dir, MediaOverlay overlay)
    {
        string red = Path.Combine(dir, "red.mp4"), blue = Path.Combine(dir, "blue.mp4"), output = Path.Combine(dir, "out.mp4");
        Solid("red", red);
        Solid("blue", blue);
        MediaProbeResult probe = new(2, 30, 1, 320, 180, "h264", null, null);
        Dictionary<AssetRef, LocalAsset> assets = new()
        {
            [Red] = new LocalAsset(red, "red|1", probe),
            [Blue] = new LocalAsset(blue, "blue|1", probe),
        };
        EditTimeline doc = new(Guid.NewGuid(), ProjectId, "doc", Settings, [VideoTrack("1", Clip("1", Red)), VideoTrack("2", Clip("2", Blue, overlay))], [], null, null, null);
        ResolvedRenderTarget target = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), Settings);
        RegionFilterGraphBuilder.RegionArgv argv = RegionFilterGraphBuilder.Build(
            SegmentPlanner.Plan(doc, null).Regions[0], target, assets, output, "/fonts/none.ttf", n => Path.Combine(dir, $"t-{n}.txt"), 2);
        RunRegion(argv);
        byte[] pixels = Ffmpeg(["-ss", "0.5", "-i", output, "-frames:v", "1", "-vf", "scale=32:18:flags=neighbor", "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1"], captureStdout: true);
        MeasuredFacts facts = MeasureFacts(output);
        return (output, pixels, facts);
    }

    private static (int R, int G, int B) At(byte[] rgb, int x, int y)
    {
        int i = ((y * 32) + x) * 3;
        return (rgb[i], rgb[i + 1], rgb[i + 2]);
    }

    [X264Fact]
    public async Task A_picture_in_picture_overlay_shows_blue_only_inside_its_anchored_inset()
    {
        string dir = Directory.CreateTempSubdirectory("s15-pip-").FullName;
        try
        {
            (_, byte[] pixels, MeasuredFacts facts) = await RenderAsync(dir, new MediaOverlay("pictureInPicture", "bottomRight", 0.25, 1));
            pixels.Length.Should().Be(32 * 18 * 3);
            (int r0, _, int b0) = At(pixels, 2, 2);
            (int r1, _, int b1) = At(pixels, 28, 15);
            r0.Should().BeGreaterThan(180);
            b0.Should().BeLessThan(80, "the top-left is still the red base");
            b1.Should().BeGreaterThan(180);
            r1.Should().BeLessThan(80, "the bottom-right inset shows the blue overlay");
            facts.DurationSec.Should().BeApproximately(1.0, 0.2);
            facts.FrameRate.Should().BeApproximately(30, 0.5);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [X264Fact]
    public async Task A_card_overlay_fills_the_frame_whatever_its_size_and_anchor()
    {
        string dir = Directory.CreateTempSubdirectory("s15-card-").FullName;
        try
        {
            (_, byte[] pixels, MeasuredFacts facts) = await RenderAsync(dir, new MediaOverlay("card", "bottomRight", 0.25, 1));
            foreach ((int x, int y) in new[] { (2, 2), (28, 15), (16, 9) })
            {
                (int r, _, int b) = At(pixels, x, y);
                b.Should().BeGreaterThan(180);
                r.Should().BeLessThan(80, $"pixel ({x},{y}) is the card's blue");
            }

            facts.DurationSec.Should().BeApproximately(1.0, 0.2);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>A base with a green plate on its left half and a red "occluder" on its right half, an insert (blue) pinned over the whole frame.</summary>
    private static async Task<byte[]> RenderMattedInsertAsync(string dir, ChromaKeyer matte)
    {
        string plate = Path.Combine(dir, "plate.mp4"), blue = Path.Combine(dir, "blue.mp4"), output = Path.Combine(dir, "out.mp4");
        Ffmpeg(["-f", "lavfi", "-i", "color=c=red:s=320x180:r=30:d=2,drawbox=x=0:y=0:w=160:h=180:color=0x00FF00:t=fill", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", plate]);
        Solid("blue", blue);
        MediaProbeResult probe = new(2, 30, 1, 320, 180, "h264", null, null);
        Dictionary<AssetRef, LocalAsset> assets = new()
        {
            [Red] = new LocalAsset(plate, "plate|1", probe),
            [Blue] = new LocalAsset(blue, "blue|1", probe),
        };
        Keyframed<QuadCorners> quad = new(new QuadCorners(new QuadPoint(0, 0), new QuadPoint(1, 0), new QuadPoint(1, 1), new QuadPoint(0, 1)));
        InsertClip insert = new(Guid.Parse("66666666-6666-4666-8666-666666666666"), "insert", 0, 30, Blue, quad, true, null, matte);
        EditTimeline doc = new(Guid.NewGuid(), ProjectId, "doc", Settings, [VideoTrack("1", Clip("1", Red)), VideoTrack("2", insert)], [], null, null, null);
        ResolvedRenderTarget target = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), Settings);
        RegionFilterGraphBuilder.RegionArgv argv = RegionFilterGraphBuilder.Build(
            SegmentPlanner.Plan(doc, null).Regions[0], target, assets, output, "/fonts/none.ttf", n => Path.Combine(dir, $"t-{n}.txt"), 2);
        RunRegion(argv);
        MeasuredFacts facts = MeasureFacts(output);
        facts.DurationSec.Should().BeApproximately(1.0, 0.2);
        return Ffmpeg(["-ss", "0.5", "-i", output, "-frames:v", "1", "-vf", "scale=32:18:flags=neighbor", "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1"], captureStdout: true);
    }

    [X264Theory]
    [InlineData(0.0)]
    [InlineData(0.8)]
    public async Task An_insert_matte_keys_the_base_plate_so_the_insert_shows_on_the_plate_and_the_occluder_stays_in_front(double spill)
    {
        string dir = Directory.CreateTempSubdirectory("s15-matte-").FullName;
        try
        {
            byte[] pixels = await RenderMattedInsertAsync(dir, new ChromaKeyer("#00FF00", 0.3, 0.1, spill));
            (int rp, _, int bp) = At(pixels, 4, 9);
            (int ro, _, int bo) = At(pixels, 28, 9);
            bp.Should().BeGreaterThan(180, "the insert's blue replaces the green plate");
            rp.Should().BeLessThan(80);
            ro.Should().BeGreaterThan(180, "the red occluder is not plate, so it stays over the insert");
            bo.Should().BeLessThan(80);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [X264Fact]
    public async Task A_densely_tracked_insert_of_4096_keys_renders_and_follows_its_quad()
    {
        string dir = Directory.CreateTempSubdirectory("s15-dense-").FullName;
        try
        {
            string plate = Path.Combine(dir, "plate.mp4"), blue = Path.Combine(dir, "blue.mp4"), output = Path.Combine(dir, "out.mp4");
            Solid("red", plate);
            Solid("blue", blue);
            MediaProbeResult probe = new(2, 30, 1, 320, 180, "h264", null, null);
            Dictionary<AssetRef, LocalAsset> assets = new() { [Red] = new LocalAsset(plate, "p|1", probe), [Blue] = new LocalAsset(blue, "b|1", probe) };
            QuadCorners q = new(new QuadPoint(0.5, 0), new QuadPoint(1, 0), new QuadPoint(1, 1), new QuadPoint(0.5, 1));
            List<Keyframe<QuadCorners>> keys = [.. Enumerable.Range(0, 4096).Select(i => new Keyframe<QuadCorners>(i, q, InterpKind.Linear))];
            InsertClip insert = new(Guid.Parse("77777777-7777-4777-8777-777777777777"), "dense", 0, 30, Blue, new Keyframed<QuadCorners>(q, keys));
            EditTimeline doc = new(Guid.NewGuid(), ProjectId, "doc", Settings, [VideoTrack("1", Clip("1", Red)), VideoTrack("2", insert)], [], null, null, null);
            ResolvedRenderTarget target = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), Settings);
            RunRegion(RegionFilterGraphBuilder.Build(SegmentPlanner.Plan(doc, null).Regions[0], target, assets, output, "/fonts/none.ttf", n => Path.Combine(dir, $"t-{n}.txt"), 2));
            byte[] pixels = Ffmpeg(["-ss", "0.5", "-i", output, "-frames:v", "1", "-vf", "scale=32:18:flags=neighbor", "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1"], captureStdout: true);
            (int rl, _, int bl) = At(pixels, 4, 9);
            (int rr, _, int br) = At(pixels, 28, 9);
            rl.Should().BeGreaterThan(180);
            bl.Should().BeLessThan(80);
            br.Should().BeGreaterThan(180);
            rr.Should().BeLessThan(80);
            MeasureFacts(output).DurationSec.Should().BeApproximately(1.0, 0.2);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private sealed record MeasuredFacts(double DurationSec, double FrameRate);

    private static MeasuredFacts MeasureFacts(string path)
    {
        ProcessStartInfo psi = new("ffprobe") { RedirectStandardOutput = true };
        foreach (string a in new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=avg_frame_rate:format=duration", "-of", "default=nw=1", path }) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        string text = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        string Value(string key) => text.Split('\n').First(l => l.StartsWith(key + "=", StringComparison.Ordinal))[(key.Length + 1)..].Trim();
        string[] rate = Value("avg_frame_rate").Split('/');
        return new MeasuredFacts(double.Parse(Value("duration"), System.Globalization.CultureInfo.InvariantCulture), double.Parse(rate[0], System.Globalization.CultureInfo.InvariantCulture) / double.Parse(rate[1], System.Globalization.CultureInfo.InvariantCulture));
    }
}

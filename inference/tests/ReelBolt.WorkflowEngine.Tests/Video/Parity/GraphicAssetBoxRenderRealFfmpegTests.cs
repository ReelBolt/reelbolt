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
/// A rendered graphic on the run timeline lands where the compile's own overlay stage put it: the same frame, pixel for pixel
/// within encoder noise, from a transparent WebM that is half opaque green and half clear.
/// </summary>
public class GraphicAssetBoxRenderRealFfmpegTests
{
    private const int Width = 640;
    private const int Height = 360;
    private static readonly Guid ProjectId = Guid.Parse("66666666-6666-4666-8666-666666666666");
    private static readonly AssetRef Film = new(AssetRefKind.ProjectFile, Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"), null);
    private static readonly AssetRef Graphic = new(AssetRefKind.ProjectFile, Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"), null);
    private static readonly EditTimelineSettings Settings = new(Width, Height, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);

    private static void Ffmpeg(IEnumerable<string> args) => Run(args, captureStdout: false);

    private static byte[] Run(IEnumerable<string> args, bool captureStdout)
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

    private static bool HasVp9()
    {
        try
        {
            ProcessStartInfo psi = new("ffmpeg") { RedirectStandardOutput = true };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-encoders");
            using Process p = Process.Start(psi)!;
            string o = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return o.Contains("libvpx-vp9", StringComparison.Ordinal) && o.Contains("libx264", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    private static byte[] Frame(string path) =>
        Run(["-ss", "0.5", "-i", path, "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1"], captureStdout: true);

    [Theory]
    [InlineData("LowerThird", 0.1, 0.8, 0.6, 0.15, "")]
    [InlineData("UpperThird", 0.1, 0.05, 0.6, 0.15, "")]
    [InlineData("CenterBand", 0.2, 0.4, 0.5, 0.2, "")]
    [InlineData("LowerThird", 0.1, 0.8, 0.6, 0.15, "Output")]
    public async Task The_overlay_clip_lands_in_the_frame_the_compile_composites(string region, double x, double y, double w, double h, string assetCanvas)
    {
        if (!HasVp9()) return;
        string dir = Directory.CreateTempSubdirectory("graphic-box-").FullName;
        try
        {
            string film = Path.Combine(dir, "film.mp4"), graphic = Path.Combine(dir, "graphic.webm");
            Ffmpeg(["-f", "lavfi", "-i", $"color=c=red:s={Width}x{Height}:r=30:d=2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", film]);
            int assetW = assetCanvas == "Output" ? Width : 400, assetH = assetCanvas == "Output" ? Height : 120;
            Ffmpeg(["-f", "lavfi", "-i", $"color=c=lime:s={assetW / 2}x{assetH}:r=30:d=2,format=rgba,pad={assetW}:{assetH}:0:0:color=0x00000000,format=yuva420p",
                "-c:v", "libvpx-vp9", "-pix_fmt", "yuva420p", "-auto-alt-ref", "0", "-y", graphic]);

            ResolvedOverlay overlay = new(
                "p1", "LowerThird", string.Empty, string.Empty, 1000, "Normal", 0, 1, new VideoAnalysisRect(x, y, w, h), "Light",
                graphic, PlacementRegion: region, RenderedAssetVideoCodec: "vp9", RenderedAssetWidth: assetW, RenderedAssetHeight: assetH, AssetCanvas: assetCanvas);

            string compiled = Path.Combine(dir, "compiled.mp4");
            string chain = OverlayAssetFilterBuilder.BuildFilterChain("[0:v]", [overlay], Width, Height, _ => 1);
            Ffmpeg(["-y", "-i", film, "-c:v", "libvpx-vp9", "-i", graphic, "-filter_complex", chain, "-map", "[vout]", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-t", "1", compiled]);

            (int bx, int by, int bw, int bh) = OverlayAssetFilterBuilder.ComputeBox(overlay, Width, Height);
            OverlayBox box = new(bx / (double)Width, by / (double)Height, bw / (double)Width, bh / (double)Height);
            string rendered = Path.Combine(dir, "rendered.mp4");
            MediaProbeResult filmProbe = new(2, 30, 1, Width, Height, "h264", null, null);
            MediaProbeResult graphicProbe = new(2, 30, 1, assetW, assetH, "vp9", null, null, "yuv420p", "1");
            Dictionary<AssetRef, LocalAsset> assets = new()
            {
                [Film] = new LocalAsset(film, "film|1", filmProbe),
                [Graphic] = new LocalAsset(graphic, "graphic|1", graphicProbe),
            };
            EditTimeline document = new(Guid.NewGuid(), ProjectId, "doc", Settings,
            [
                new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [new MediaClip(Guid.NewGuid(), "film", 0, 30, Film)]),
                new Track(Guid.NewGuid(), TrackKind.Video, "G1", null, 64, false, true, false, false, null,
                    [new MediaClip(Guid.NewGuid(), "graphic", 0, 30, Graphic, Overlay: new MediaOverlay("pictureInPicture", Box: box))])
            ], [], null, null, null);
            ResolvedRenderTarget target = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), Settings);
            RegionFilterGraphBuilder.RegionArgv argv = RegionFilterGraphBuilder.Build(
                SegmentPlanner.Plan(document, null).Regions[0], target, assets, rendered, "/fonts/none.ttf", n => Path.Combine(dir, $"t-{n}.txt"), 2);
            foreach (RegionFilterGraphBuilder.TextFile file in argv.TextFiles.Concat(argv.GraphFile is null ? [] : [argv.GraphFile])) File.WriteAllText(file.Path, file.Contents);
            Ffmpeg(["-y", .. argv.Args]);

            byte[] expected = Frame(compiled), actual = Frame(rendered);
            actual.Length.Should().Be(expected.Length);
            int differing = 0;
            for (int i = 0; i < expected.Length; i++)
                if (Math.Abs(expected[i] - actual[i]) > 24) differing++;
            (differing / (double)expected.Length).Should().BeLessThan(0.002, "the rendered graphic must sit where the compile draws it");
            ((double)expected.Length / 3 - Width * Height).Should().Be(0);
            int centre = ((by + (bh / 2)) * Width + bx + (bw / 4)) * 3;
            actual[centre + 1].Should().BeGreaterThan(150, "the opaque half of the graphic covers the film");
            int clear = ((by + (bh / 2)) * Width + bx + (bw * 3 / 4)) * 3;
            actual[clear].Should().BeGreaterThan(150, "the clear half shows the film through");
            actual[clear + 1].Should().BeLessThan(80);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

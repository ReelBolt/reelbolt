#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Parity;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// A band title after an edit, rendered with real ffmpeg: the accent box lands on the rectangle the editor's preview draws for the
/// edited band (the same rectangle the web's <c>bandAccentBox</c> computes; its test pins the same numbers). Returns early where
/// ffmpeg, libx264 or a font is absent.
/// </summary>
public class BandTitleEditRenderRealFfmpegTests
{
    private const int W = 320, H = 180;
    private static readonly Guid TitleId = Guid.Parse("30000000-0000-4000-8000-000000000001");
    private static readonly AssetRef Source = new(AssetRefKind.ProjectFile, Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001"), null);

    public static TheoryData<string, string, int, int, int, int> Edits => new()
    {
        { "position", "\"topLeft\"", 24, 18, 112, 36 },
        { "transform", "{\"positionX\":{\"value\":0.25,\"keys\":null},\"positionY\":{\"value\":0.1,\"keys\":null}}", 184, 126, 112, 36 },
        { "fontSize", "72", 85, 101, 149, 49 },
    };

    [Theory]
    [MemberData(nameof(Edits))]
    public async Task An_edited_band_title_renders_where_the_preview_draws_it(string key, string json, int x, int y, int w, int h)
    {
        string? font = Font();
        if (font is null || !FfmpegWithX264()) return;
        string dir = Path.Combine(Path.GetTempPath(), "band-edit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            EditTimeline before = Document();
            PrimitiveResult edited = new TimelinePrimitives().SetProperty(before, TitleId.ToString(), key, JsonNode.Parse(json));
            edited.Applied.Should().BeTrue(edited.Refusal?.Message);
            TitleClip title = edited.Edit!.Document.Tracks.SelectMany(t => t.Items).OfType<TitleClip>().Single();

            (int ex, int ey, int ew, int eh) = DrawtextFilterBuilder.ComputeAccentBoxPixels(
                new VideoAnalysisRect(title.Band!.X, title.Band.Y, title.Band.W, title.Band.H), "CenterBand", W, H, title.Box!.HeightPct ?? 16, title.Box.WidthPct ?? 82);
            (ex, ey, ew, eh).Should().Be((x, y, w, h), "the render's box is the rectangle the preview draws");

            (int left, int top, int right, int bottom) = await RenderedRedBoxAsync(dir, edited.Edit.Document, font);
            left.Should().BeCloseTo(x, 2);
            top.Should().BeCloseTo(y, 2);
            (right - left + 1).Should().BeCloseTo(w, 3);
            (bottom - top + 1).Should().BeCloseTo(h, 3);

            (int bx, int by, _, _) = DrawtextFilterBuilder.ComputeAccentBoxPixels(
                new VideoAnalysisRect(0.25, 0.5, 0.5, 0.4), "CenterBand", W, H, 20, 70);
            (left, top).Should().NotBe((bx, by), "the edit moved or resized the box away from where the unedited band draws it");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static EditTimeline Document()
    {
        EditTimelineSettings settings = new(W, H, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);
        MediaClip baseClip = new(Guid.Parse("10000000-0000-4000-8000-000000000001"), "base", 0, 60, Source);
        TitleClip title = new(TitleId, "T", 0, 60, "Hi", Box: new TitleBox("#FF0000", 1, 0.02, 70, 20), Band: new TitleBand(0.25, 0.5, 0.5, 0.4, "center", 0.05));
        List<Track> tracks =
        [
            new(Guid.Parse("20000000-0000-4000-8000-000000000001"), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [baseClip]),
            new(Guid.Parse("20000000-0000-4000-8000-000000000002"), TrackKind.Video, "V2", null, 64, false, true, false, false, null, [title]),
        ];
        return new EditTimeline(Guid.NewGuid(), Guid.NewGuid(), "doc", settings, tracks, [], null, null, null);
    }

    private static async Task<(int Left, int Top, int Right, int Bottom)> RenderedRedBoxAsync(string dir, EditTimeline doc, string font)
    {
        string source = Path.Combine(dir, "grey.mp4");
        Ffmpeg(["-f", "lavfi", "-i", $"color=c=0x404040:s={W}x{H}:r=30:d=2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", source]);
        MediaProbeResult probe = new(2, 30, 1, W, H, "h264", null, null);
        Dictionary<AssetRef, LocalAsset> assets = new() { [Source] = new LocalAsset(source, "grey|1", probe) };
        ResolvedRenderTarget target = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), doc.Settings);
        RenderRegion region = SegmentPlanner.Plan(doc, null).Regions.First();
        string output = Path.Combine(dir, "region.mp4");
        RegionFilterGraphBuilder.RegionArgv argv = RegionFilterGraphBuilder.Build(region, target, assets, output, font, k => Path.Combine(dir, $"t-{k}.txt"), 2);
        foreach (RegionFilterGraphBuilder.TextFile file in argv.TextFiles.Concat(argv.GraphFile is null ? [] : [argv.GraphFile])) File.WriteAllText(file.Path, file.Contents);
        Ffmpeg(["-y", .. argv.Args]);
        byte[] frame = Ffmpeg(["-ss", "0.5", "-i", output, "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1"], captureStdout: true);
        int left = W, top = H, right = -1, bottom = -1;
        for (int row = 0; row < H; row++)
        {
            for (int col = 0; col < W; col++)
            {
                int i = ((row * W) + col) * 3;
                if (frame[i] > 150 && frame[i + 1] < 90 && frame[i + 2] < 90)
                {
                    left = Math.Min(left, col);
                    right = Math.Max(right, col);
                    top = Math.Min(top, row);
                    bottom = Math.Max(bottom, row);
                }
            }
        }

        right.Should().BeGreaterThan(-1, "the box is drawn");
        await Task.CompletedTask;
        return (left, top, right, bottom);
    }

    private static string? Font() =>
        new[] { "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf", "/usr/share/fonts/TTF/DejaVuSans.ttf", "/usr/share/fonts/dejavu/DejaVuSans.ttf" }.FirstOrDefault(File.Exists);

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
}

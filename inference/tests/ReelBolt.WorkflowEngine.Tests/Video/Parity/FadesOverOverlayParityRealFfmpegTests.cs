#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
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
/// The start and end fades of the program over a picture shown over the film, against the real compile, with real ffmpeg. A green card covers the
/// film for the last three seconds and the program fades out through it. The compile is the real VideoCompile step; the timeline is the same
/// compile run as a ShadowOnly compile, folded by the compile itself and rendered. The picture (mean colour of frames before, inside and after
/// each fade) and the sound (level of windows) are compared; a timeline made without the fades must be seen as different.
/// </summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class FadesOverOverlayParityRealFfmpegTests
{
    private static readonly double[] PictureTimes = [0.05, 0.25, 0.45, 1.5, 2.9, 3.1, 4.0, 5.1, 5.4, 5.7, 5.95];
    private static readonly (double From, double To)[] SoundWindows = [(0.02, 0.1), (0.15, 0.25), (0.3, 0.38), (1.4, 1.6), (5.1, 5.2), (5.45, 5.55), (5.8, 5.9)];
    private const double PictureLimit = 1, SoundLimit = 0.5;

    private static VideoCompileStepConfig WithFades(VideoCompileStepConfig c, Guid card, bool fades) => c with
    {
        MediaOverlays =
        [
            new VideoMediaOverlay(new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: card), Form: MediaOverlayForm.Card, StartSec: 3, EndSec: 6, CardAudio: MediaOverlayCardAudio.Keep)
        ],
        ProgramFadeInMs = fades ? 500 : 0,
        ProgramFadeOutMs = fades ? 800 : 0,
        ProgramAudioFadeInMs = fades ? 400 : 0,
        ProgramAudioFadeOutMs = fades ? 600 : 0
    };

    private static readonly VideoAnalysisRenderEvent[] RampEvents = [new("e0", "event", "event", 45, 1.5, 0, null, "Flash", "local", 0.9, null)];

    private static VideoCompileStepConfig WithRamp(VideoCompileStepConfig c, bool ramp) => ramp ? c with { SpeedRamps = [new SpeedRampRequest("e0")] } : c;

    private sealed record Seen(double[][] Picture, double[] Sound);

    private static string Run(string exe, IEnumerable<string> args, bool stdout = false)
    {
        ProcessStartInfo psi = new(exe) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        string o = p.StandardOutput.ReadToEnd();
        string e = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return stdout ? o : e;
    }

    private static double[] Mean(string file, double t)
    {
        ProcessStartInfo psi = new("ffmpeg") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in new[] { "-hide_banner", "-nostdin", "-loglevel", "error", "-ss", t.ToString(CultureInfo.InvariantCulture), "-i", file, "-frames:v", "1", "-vf", "scale=1:1", "-f", "rawvideo", "-pix_fmt", "rgb24", "-" }) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        using MemoryStream bytes = new();
        p.StandardOutput.BaseStream.CopyTo(bytes);
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        byte[] b = bytes.ToArray();
        return b.Length == 3 ? [b[0], b[1], b[2]] : [0, 0, 0];
    }

    private static double Level(string file, double from, double to)
    {
        string err = Run("ffmpeg", ["-hide_banner", "-nostdin", "-loglevel", "info", "-ss", from.ToString(CultureInfo.InvariantCulture), "-t", (to - from).ToString(CultureInfo.InvariantCulture), "-i", file, "-vn", "-af", "volumedetect", "-f", "null", "-"]);
        Match m = Regex.Match(err, @"mean_volume:\s*(-?[\d.]+|-inf)\s*dB");
        return !m.Success || m.Groups[1].Value == "-inf" ? -91 : double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    private static Seen Look(string file) => new([.. PictureTimes.Select(t => Mean(file, t))], [.. SoundWindows.Select(w => Level(file, w.From, w.To))]);

    private static (double Picture, double Sound) Gap(Seen a, Seen b) =>
        (a.Picture.Zip(b.Picture, (x, y) => x.Zip(y, (p, q) => Math.Abs(p - q)).Max()).Max(), a.Sound.Zip(b.Sound, (x, y) => Math.Abs(x - y)).Max());

    private static async Task<(Seen Compile, Seen Timeline)> BothAsync(string work, bool timelineFades, bool still, bool compileRamp = false, bool timelineRamp = false)
    {
        string source = Path.Combine(work, "source.mp4");
        ChannelLayoutParityRealFfmpegTests.MakeSource(source, "stereo");
        Guid card = Guid.NewGuid();
        string cardPng = Path.Combine(work, still ? "card.png" : "card.mp4");
        MediaOverlayParityRealFfmpegTests.Ffmpeg(still
            ? ["-f", "lavfi", "-i", "color=c=0x20d020:s=640x360:d=1", "-frames:v", "1", "-y", cardPng]
            : ["-f", "lavfi", "-i", "color=c=0x20d020:s=640x360:r=30:d=6", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", cardPng]);
        (Guid, string, string, string)[] extra = [(card, still ? "card.png" : "card.mp4", still ? "image/png" : "video/mp4", cardPng)];

        string compiled = await ChannelLayoutParityRealFfmpegTests.CompileAsync(work, source, ProgramLoudness.Off, audioChannels: 2, configure: c => WithRamp(WithFades(c, card, true), compileRamp), extraFiles: extra, events: RampEvents);
        Seen compile = Look(compiled);

        ChannelLayoutParityRealFfmpegTests.FoldingWriter writer = new(new ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors.ShadowAnchorsRegistry());
        await ChannelLayoutParityRealFfmpegTests.CompileAsync(work, source, ProgramLoudness.Off, writer: writer, audioChannels: 2, configure: c => WithRamp(WithFades(c, card, timelineFades), timelineRamp), extraFiles: extra, events: RampEvents);
        int overlayClips = writer.Folded!.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Count(c => c.Overlay is not null);
        overlayClips.Should().Be(1, "the folded run timeline holds the card; compile output: " + System.Text.Json.Nodes.JsonNode.Parse(ChannelLayoutParityRealFfmpegTests.LastOutput)!["mediaOverlays"]?.ToJsonString() + " drops " + System.Text.Json.Nodes.JsonNode.Parse(ChannelLayoutParityRealFfmpegTests.LastOutput)!["timelineDrops"]?.ToJsonString());
        AssetRef cardRef = new(AssetRefKind.ProjectFile, card, null);
        Dictionary<AssetRef, LocalAsset> more = new() { [cardRef] = new LocalAsset(cardPng, "card|1", still ? new MediaProbeResult(0.04, 25, 1, 640, 360, "png", null, null) : new MediaProbeResult(6, 30, 1, 640, 360, "h264", null, null)) };
        string rendered = await ChannelLayoutParityRealFfmpegTests.RenderAsync(work, source, writer.Folded!, ChannelLayoutParityRealFfmpegTests.LastOutput, 2, extraAssets: more);
        return (compile, Look(rendered));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_program_fades_play_over_a_picture_shown_over_the_film_as_the_compile_plays_them(bool still)
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string work = Directory.CreateTempSubdirectory("fades-over-card-").FullName;
        try
        {
            (Seen compile, Seen timeline) = await BothAsync(work, true, still);
            (double picture, double sound) = Gap(compile, timeline);
            string numbers = $"picture gap {picture:0.0}, sound gap {sound:0.0}; compile {string.Join(" ", compile.Picture.Select(p => $"({string.Join(",", p)})"))}; timeline {string.Join(" ", timeline.Picture.Select(p => $"({string.Join(",", p)})"))}";
            picture.Should().BeLessThan(PictureLimit, numbers);
            sound.Should().BeLessThan(SoundLimit, numbers);
        }
        finally
        {
            Directory.Delete(work, true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_timeline_without_the_fades_is_seen_as_different(bool still)
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string work = Directory.CreateTempSubdirectory("fades-over-card-").FullName;
        try
        {
            (Seen compile, Seen timeline) = await BothAsync(work, false, still);
            (double picture, double sound) = Gap(compile, timeline);
            (picture > PictureLimit * 1.5 || sound > SoundLimit * 2).Should().BeTrue($"picture gap {picture:0.0}, sound gap {sound:0.0}");
        }
        finally
        {
            Directory.Delete(work, true);
        }
    }

    [Fact]
    public async Task A_speed_ramp_over_a_still_card_plays_as_the_compile_plays_it()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string work = Directory.CreateTempSubdirectory("fades-over-card-").FullName;
        try
        {
            (Seen compile, Seen timeline) = await BothAsync(work, true, true, compileRamp: true, timelineRamp: true);
            (double picture, double sound) = Gap(compile, timeline);
            string numbers = $"picture gap {picture:0.0}, sound gap {sound:0.0}; compile {string.Join(" ", compile.Picture.Select(p => $"({string.Join(",", p)})"))}; timeline {string.Join(" ", timeline.Picture.Select(p => $"({string.Join(",", p)})"))}";
            picture.Should().BeLessThan(PictureLimit, numbers);
            sound.Should().BeLessThan(SoundLimit, numbers);
        }
        finally
        {
            Directory.Delete(work, true);
        }
    }

    [Fact]
    public async Task A_timeline_without_the_speed_ramp_is_seen_as_different()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string work = Directory.CreateTempSubdirectory("fades-over-card-").FullName;
        try
        {
            (Seen compile, Seen timeline) = await BothAsync(work, true, true, compileRamp: true, timelineRamp: false);
            (double picture, double sound) = Gap(compile, timeline);
            (picture > PictureLimit * 1.5 || sound > SoundLimit * 2).Should().BeTrue($"picture gap {picture:0.0}, sound gap {sound:0.0}");
        }
        finally
        {
            Directory.Delete(work, true);
        }
    }
}

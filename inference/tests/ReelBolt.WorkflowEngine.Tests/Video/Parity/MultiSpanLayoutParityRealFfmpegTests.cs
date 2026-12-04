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
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// A film cut from more than one span keeps every channel where the real compile has it (each clip is delayed on all its channels, not only
/// the front pair), and the layout rule matches the compile for a video shown over the film: muted, it leaves the film's layout; mixed, the
/// program is stereo. The timeline is the same compile run as a ShadowOnly compile, folded by the compile itself and rendered.
/// </summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class MultiSpanLayoutParityRealFfmpegTests
{
    private static readonly VideoAnalysisShot[] Shots = [new("s0", 0, 1.2), new("s1", 1.5, 2.7)];
    private static readonly string[] Keep = ["s0", "s1"];
    private const double ChannelLimitDb = 1.0;

    private static double ChannelLevel(string file, int channel, double from, double to)
    {
        ProcessStartInfo psi = new("ffmpeg") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in new[] { "-hide_banner", "-nostdin", "-loglevel", "info", "-ss", from.ToString(CultureInfo.InvariantCulture), "-t", (to - from).ToString(CultureInfo.InvariantCulture),
            "-i", file, "-vn", "-af", $"pan=mono|c0=c{channel},volumedetect", "-f", "null", "-" }) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Match m = Regex.Match(err, @"mean_volume:\s*(-?[\d.]+|-inf)\s*dB");
        return !m.Success || m.Groups[1].Value == "-inf" ? -91 : double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    private static double Length(string file)
    {
        ProcessStartInfo psi = new("ffprobe") { RedirectStandardOutput = true };
        foreach (string a in new[] { "-v", "error", "-show_entries", "format=duration", "-of", "default=nw=1:nk=1", file }) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        string o = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return double.Parse(o.Trim(), CultureInfo.InvariantCulture);
    }

    [Theory]
    [InlineData("surround", 6, "")]
    [InlineData("surround", 6, "Fade")]
    [InlineData("mono", 1, "Fade")]
    [InlineData("mono", 1, "DipToBlack")]
    public async Task A_film_cut_from_two_spans_keeps_every_channel_where_the_compile_has_it(string kind, int channels, string seamWord)
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string work = Directory.CreateTempSubdirectory("two-spans-").FullName;
        try
        {
            string source = Path.Combine(work, "source.mp4");
            ChannelLayoutParityRealFfmpegTests.MakeSource(source, kind);
            string[]? words = seamWord.Length == 0 ? null : ["", seamWord];
            Func<VideoCompileStepConfig, VideoCompileStepConfig> configure = c => seamWord.Length == 0 ? c : c with { TransitionPolicy = VideoTransitionPolicy.Editor };

            string compiled = await ChannelLayoutParityRealFfmpegTests.CompileAsync(work, source, ProgramLoudness.Off, audioChannels: channels, shots: Shots, keepIds: Keep, configure: configure, transitions: words);
            ChannelLayoutParityRealFfmpegTests.FoldingWriter writer = new(new ShadowAnchorsRegistry());
            await ChannelLayoutParityRealFfmpegTests.CompileAsync(work, source, ProgramLoudness.Off, writer: writer, audioChannels: channels, shots: Shots, keepIds: Keep, configure: configure, transitions: words);
            string rendered = await ChannelLayoutParityRealFfmpegTests.RenderAsync(work, source, writer.Folded!, ChannelLayoutParityRealFfmpegTests.LastOutput, channels);

            ChannelLayoutParityRealFfmpegTests.Delivered c = ChannelLayoutParityRealFfmpegTests.Probe(compiled);
            ChannelLayoutParityRealFfmpegTests.Delivered t = ChannelLayoutParityRealFfmpegTests.Probe(rendered);
            t.Channels.Should().Be(c.Channels, $"{kind}: compile {c}; timeline {t}");

            double length = Math.Min(Length(compiled), Length(rendered));
            List<string> lines = [];
            double worst = 0;
            for (int channel = 0; channel < c.Channels; channel++)
            {
                foreach ((double from, double to) in new[] { (0.1, 0.5), (length - 0.5, length - 0.1) })
                {
                    double a = ChannelLevel(compiled, channel, from, to), b = ChannelLevel(rendered, channel, from, to);
                    worst = Math.Max(worst, Math.Abs(a - b));
                    lines.Add($"c{channel} [{from:0.00},{to:0.00}] compile {a:0.0} timeline {b:0.0}");
                }
            }

            worst.Should().BeLessThan(ChannelLimitDb, string.Join("; ", lines));
        }
        finally
        {
            Directory.Delete(work, true);
        }
    }

    [Theory]
    [InlineData(false, "mono", 1)]
    [InlineData(true, "stereo", 2)]
    public async Task A_video_over_the_film_leaves_the_layout_when_muted_and_makes_it_stereo_when_mixed_as_the_compile_does(bool mixed, string expectedLayout, int expectedChannels)
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string work = Directory.CreateTempSubdirectory("overlay-layout-").FullName;
        try
        {
            string source = Path.Combine(work, "source.mp4");
            ChannelLayoutParityRealFfmpegTests.MakeSource(source, "mono");
            Guid inset = Guid.NewGuid();
            string clip = Path.Combine(work, "inset.mp4");
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", "color=c=0x20d020:s=640x360:r=30:d=6", "-f", "lavfi", "-i", "sine=frequency=880:sample_rate=48000:duration=6",
                "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", "-y", clip]);
            (Guid, string, string, string)[] extra = [(inset, "inset.mp4", "video/mp4", clip)];
            Func<VideoCompileStepConfig, VideoCompileStepConfig> configure = c => c with
            {
                MediaOverlays =
                [
                    mixed
                        ? new VideoMediaOverlay(new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: inset), Form: MediaOverlayForm.PictureInPicture, StartSec: 1, EndSec: 4,
                            Audio: MediaOverlayAudio.Mixed, Volume: MediaOverlayVolume.Balanced)
                        : new VideoMediaOverlay(new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: inset), Form: MediaOverlayForm.PictureInPicture, StartSec: 1, EndSec: 4)
                ]
            };

            string compiled = await ChannelLayoutParityRealFfmpegTests.CompileAsync(work, source, ProgramLoudness.Off, audioChannels: 1, configure: configure, extraFiles: extra);
            ChannelLayoutParityRealFfmpegTests.FoldingWriter writer = new(new ShadowAnchorsRegistry());
            await ChannelLayoutParityRealFfmpegTests.CompileAsync(work, source, ProgramLoudness.Off, writer: writer, audioChannels: 1, configure: configure, extraFiles: extra);
            string kept = RunTimelineProgramPlan.Read(ChannelLayoutParityRealFfmpegTests.LastOutput)?.AudioLayout ?? "stereo";
            Dictionary<AssetRef, LocalAsset> more = new() { [new AssetRef(AssetRefKind.ProjectFile, inset, null)] = new LocalAsset(clip, "inset|1", new MediaProbeResult(6, 30, 1, 640, 360, "h264", "aac", 48000)) };
            string rendered = await ChannelLayoutParityRealFfmpegTests.RenderAsync(work, source, writer.Folded!, ChannelLayoutParityRealFfmpegTests.LastOutput, 1, extraAssets: more);

            ChannelLayoutParityRealFfmpegTests.Delivered c = ChannelLayoutParityRealFfmpegTests.Probe(compiled);
            ChannelLayoutParityRealFfmpegTests.Delivered t = ChannelLayoutParityRealFfmpegTests.Probe(rendered);
            string numbers = $"mixed {mixed}: kept layout {kept}; compile {c}; timeline {t}";
            c.Layout.Should().Be(expectedLayout, numbers);
            c.Channels.Should().Be(expectedChannels, numbers);
            kept.Should().Be(expectedLayout, numbers);
            t.Layout.Should().Be(c.Layout, numbers);
            t.Channels.Should().Be(c.Channels, numbers);
        }
        finally
        {
            Directory.Delete(work, true);
        }
    }
}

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
using ReelBolt.Shared.Workflows;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// Different seam kinds in one program, against the real compile, with real ffmpeg. One source holds four coloured stretches with four tones;
/// the editor words choose a crossfade, a dip through black and a hard cut between them. The compile is the real VideoCompile step; the timeline
/// is the same compile run as a ShadowOnly compile, folded by the compile itself and rendered. The picture (mean colour of frames every quarter
/// second), the sound (level of windows) and the length of the two programs are compared; a timeline made from other seam words must be
/// seen as different.
/// </summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class MixedSeamParityRealFfmpegTests
{
    private static readonly string[] Keep = ["s0", "s1", "s2", "s3"];
    private static readonly VideoAnalysisShot[] Shots = [new("s0", 0, 1.2), new("s1", 1.5, 2.7), new("s2", 3.0, 4.2), new("s3", 4.5, 5.7)];
    private const double PictureLimit = 3, SoundLimit = 1.5, LengthLimit = 0.05;

    private static string MakeSource(string path)
    {
        MediaOverlayParityRealFfmpegTests.Ffmpeg(
        [
            "-f", "lavfi", "-i", "color=c=0xd02020:s=320x180:r=30:d=1.5", "-f", "lavfi", "-i", "color=c=0x20d020:s=320x180:r=30:d=1.5",
            "-f", "lavfi", "-i", "color=c=0x2030d0:s=320x180:r=30:d=1.5", "-f", "lavfi", "-i", "color=c=0xd0d020:s=320x180:r=30:d=1.5",
            "-f", "lavfi", "-i", "sine=frequency=330:sample_rate=48000:duration=1.5", "-f", "lavfi", "-i", "sine=frequency=495:sample_rate=48000:duration=1.5",
            "-f", "lavfi", "-i", "sine=frequency=660:sample_rate=48000:duration=1.5", "-f", "lavfi", "-i", "sine=frequency=990:sample_rate=48000:duration=1.5",
            "-filter_complex", "[0:v][1:v][2:v][3:v]concat=n=4:v=1:a=0[v];[4:a][5:a][6:a][7:a]concat=n=4:v=0:a=1,aformat=channel_layouts=stereo[a]",
            "-map", "[v]", "-map", "[a]", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-g", "15", "-c:a", "aac", "-b:a", "192k", "-y", path
        ]);
        return path;
    }

    private static Func<VideoCompileStepConfig, VideoCompileStepConfig> Editor() => c => c with { TransitionPolicy = VideoTransitionPolicy.Editor };

    private sealed record Seen(double[][] Picture, double[] Sound, double Length);

    private static string Run(string exe, IEnumerable<string> args)
    {
        ProcessStartInfo psi = new(exe) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        string o = p.StandardOutput.ReadToEnd();
        string e = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return exe == "ffmpeg" ? e : o;
    }

    private static Seen Look(string file)
    {
        double length = double.Parse(Run("ffprobe", ["-v", "error", "-show_entries", "format=duration", "-of", "default=nw=1:nk=1", file]).Trim(), CultureInfo.InvariantCulture);
        List<double[]> picture = [];
        List<double> sound = [];
        for (double t = 0.1; t < length - 0.2; t += 0.25)
        {
            string tt = t.ToString(CultureInfo.InvariantCulture);
            picture.Add(FrameMean(file, tt));
            string err = Run("ffmpeg", ["-hide_banner", "-nostdin", "-loglevel", "info", "-ss", tt, "-t", "0.15", "-i", file, "-vn", "-af", "volumedetect", "-f", "null", "-"]);
            Match m = Regex.Match(err, @"mean_volume:\s*(-?[\d.]+|-inf)\s*dB");
            sound.Add(!m.Success || m.Groups[1].Value == "-inf" ? -91 : double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
        }

        return new Seen([.. picture], [.. sound], length);
    }

    private static double[] FrameMean(string file, string t)
    {
        ProcessStartInfo psi = new("ffmpeg") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in new[] { "-hide_banner", "-nostdin", "-loglevel", "error", "-ss", t, "-i", file, "-frames:v", "1", "-vf", "scale=1:1", "-f", "rawvideo", "-pix_fmt", "rgb24", "-" }) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        using MemoryStream bytes = new();
        p.StandardOutput.BaseStream.CopyTo(bytes);
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        byte[] b = bytes.ToArray();
        return b.Length == 3 ? [b[0], b[1], b[2]] : [0, 0, 0];
    }

    private static (double Picture, double Sound, double Length) Gap(Seen a, Seen b)
    {
        int n = Math.Min(a.Picture.Length, b.Picture.Length);
        double picture = Enumerable.Range(0, n).Max(i => a.Picture[i].Zip(b.Picture[i], (x, y) => Math.Abs(x - y)).Max());
        double sound = Enumerable.Range(0, Math.Min(a.Sound.Length, b.Sound.Length)).Max(i => Math.Abs(a.Sound[i] - b.Sound[i]));
        return (picture, sound, Math.Abs(a.Length - b.Length));
    }

    private static async Task<(Seen Compile, Seen Timeline)> BothAsync(string work, string[] compileWords, string[] timelineWords)
    {
        string source = MakeSource(Path.Combine(work, "source.mp4"));
        string compiled = await ChannelLayoutParityRealFfmpegTests.CompileAsync(work, source, ProgramLoudness.Off, audioChannels: 2,
            shots: Shots, keepIds: Keep, configure: Editor(), transitions: compileWords);
        Seen compile = Look(compiled);
        ChannelLayoutParityRealFfmpegTests.FoldingWriter writer = new(new ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors.ShadowAnchorsRegistry());
        await ChannelLayoutParityRealFfmpegTests.CompileAsync(work, source, ProgramLoudness.Off, writer: writer, audioChannels: 2,
            shots: Shots, keepIds: Keep, configure: Editor(), transitions: timelineWords);
        string rendered = await ChannelLayoutParityRealFfmpegTests.RenderAsync(work, source, writer.Folded!, ChannelLayoutParityRealFfmpegTests.LastOutput, 2);
        return (compile, Look(rendered));
    }

    private static readonly string[] Words = ["", "Fade", "DipToBlack", "Cut"];

    [Fact]
    public async Task Different_seam_kinds_in_one_program_play_as_the_compile_plays_them()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string work = Directory.CreateTempSubdirectory("mixed-seams-").FullName;
        try
        {
            (Seen compile, Seen timeline) = await BothAsync(work, Words, Words);
            (double picture, double sound, double length) = Gap(compile, timeline);
            string numbers = $"picture gap {picture:0.0}, sound gap {sound:0.0}, length gap {length:0.000} (compile {compile.Length:0.000} s, timeline {timeline.Length:0.000} s)";
            compile.Length.Should().BeLessThan(4.7, "the crossfade and the dip overlap, so the program is shorter than the source: " + numbers);
            picture.Should().BeLessThan(PictureLimit, numbers);
            sound.Should().BeLessThan(SoundLimit, numbers);
            length.Should().BeLessThan(LengthLimit, numbers);
        }
        finally
        {
            Directory.Delete(work, true);
        }
    }

    [Theory]
    [InlineData("Cut", "Cut", "Cut")]
    [InlineData("DipToBlack", "Fade", "Cut")]
    [InlineData("Fade", "Fade", "Fade")]
    public async Task A_timeline_made_from_other_seam_words_is_seen_as_different(string a, string b, string c)
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string work = Directory.CreateTempSubdirectory("mixed-seams-").FullName;
        try
        {
            (Seen compile, Seen timeline) = await BothAsync(work, Words, ["", a, b, c]);
            (double picture, double sound, double length) = Gap(compile, timeline);
            string numbers = $"picture gap {picture:0.0}, sound gap {sound:0.0}, length gap {length:0.000}";
            (picture > PictureLimit || sound > SoundLimit || length > LengthLimit).Should().BeTrue(numbers);
        }
        finally
        {
            Directory.Delete(work, true);
        }
    }
}

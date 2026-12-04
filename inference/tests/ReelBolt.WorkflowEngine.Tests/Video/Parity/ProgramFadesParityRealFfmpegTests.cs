#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The program fades against the compile, with real ffmpeg. The compile path is <see cref="ProgramEnvelopeFilterBuilder"/>'s picture and sound
/// stages over the source. The timeline path is the compile's kept plan through the fold's own action (the settings' fades) and the full
/// render. The picture (mean colour of a frame) and the sound (mean level of a window) are compared before, inside and after each fade; a
/// timeline with another length, another colour or no fade must be seen as different.
/// </summary>
public class ProgramFadesParityRealFfmpegTests : IDisposable
{
    private static readonly Guid ProjectId = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private const double Seconds = 3;
    private static readonly double[] PictureTimes = [0.05, 0.25, 0.45, 1.5, 2.15, 2.5, 2.8, 2.95];
    private static readonly (double From, double To)[] SoundWindows = [(0.02, 0.1), (0.15, 0.25), (0.3, 0.38), (1.4, 1.6), (2.45, 2.55), (2.65, 2.75), (2.85, 2.93)];
    private readonly string _work = Path.Combine(Path.GetTempPath(), "n3-fades-" + Guid.NewGuid().ToString("N"));

    public ProgramFadesParityRealFfmpegTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static double[] Mean(string file, double t)
    {
        ProcessStartInfo psi = new("ffmpeg") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in new[] { "-hide_banner", "-nostdin", "-loglevel", "error", "-ss", t.ToString(CultureInfo.InvariantCulture), "-i", file, "-frames:v", "1", "-vf", "scale=1:1", "-f", "rawvideo", "-pix_fmt", "rgb24", "-" })
            psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        using MemoryStream bytes = new();
        p.StandardOutput.BaseStream.CopyTo(bytes);
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        byte[] b = bytes.ToArray();
        b.Length.Should().Be(3);
        return [b[0], b[1], b[2]];
    }

    private static double Level(string file, double from, double to)
    {
        ProcessStartInfo psi = new("ffmpeg") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string a in new[] { "-hide_banner", "-nostdin", "-loglevel", "info", "-ss", from.ToString(CultureInfo.InvariantCulture), "-t", (to - from).ToString(CultureInfo.InvariantCulture), "-i", file, "-vn", "-af", "volumedetect", "-f", "null", "-" })
            psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Match m = Regex.Match(err, @"mean_volume:\s*(-?[\d.]+|-inf)\s*dB");
        m.Success.Should().BeTrue(err);
        return m.Groups[1].Value == "-inf" ? -91 : double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    private sealed record Seen(double[][] Picture, double[] Sound);

    private static Seen Look(string file) =>
        new([.. PictureTimes.Select(t => Mean(file, t))], [.. SoundWindows.Select(w => Level(file, w.From, w.To))]);

    private async Task<(Seen Compile, Seen Timeline)> BothAsync(ProgramFadeResolved compile, ProgramFades? timeline, string source, AssetRef asset, Dictionary<AssetRef, LocalAsset> assets)
    {
        string compiled = Path.Combine(_work, "compile-" + Guid.NewGuid().ToString("N") + ".mp4");
        string video = ProgramEnvelopeFilterBuilder.BuildVideoFadeSuffix(compile, Seconds).TrimStart(',');
        string sound = ProgramEnvelopeFilterBuilder.BuildAudioFadeSuffix(compile, Seconds).TrimStart(',');
        List<string> args = ["-hide_banner", "-loglevel", "error", "-y", "-i", source];
        if (video.Length > 0) args.AddRange(["-vf", video]);
        if (sound.Length > 0) args.AddRange(["-af", sound]);
        args.AddRange(["-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k", compiled]);
        MediaOverlayParityRealFfmpegTests.Ffmpeg(args.Skip(3).ToArray());

        return (Look(compiled), Look(await RenderAsync(timeline, asset, assets)));
    }

    private async Task<string> RenderAsync(ProgramFades? timeline, AssetRef asset, Dictionary<AssetRef, LocalAsset> assets)
    {
        EditTimelineSettings settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0, new ProgramIntent(Fades: timeline));
        Track film = new(Guid.NewGuid(), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [new MediaClip(Guid.NewGuid(), "film", 0, 90, asset)]);
        Track tone = new(Guid.NewGuid(), TrackKind.Audio, "A1", null, 48, false, true, false, false, null, [new MediaClip(Guid.NewGuid(), "film", 0, 90, asset)]);
        EditTimeline doc = new(Guid.NewGuid(), ProjectId, "doc", settings, [film, tone], []);
        FfmpegVideoToolRunner runner = new(Options.Create(new VideoEditingOptions { ScratchPath = Path.GetTempPath(), MaxConcurrentJobs = 2, CompileTimeoutSeconds = 120 }),
            NullLogger<FfmpegVideoToolRunner>.Instance);
        string scratch = Path.Combine(_work, "scratch-" + Guid.NewGuid().ToString("N"));
        string output = Path.Combine(_work, "out-" + Guid.NewGuid().ToString("N") + ".mp4");
        TimelineRenderEnvironment env = new(runner, scratch, "/fonts/missing.ttf", TimeSpan.FromMinutes(2), 2, NullRegionCache.Instance, ProjectId) { Clearance = StoredClearance.For(doc) };
        await new TimelineRenderer(NullLogger.Instance).RenderAsync(doc, new TimelineRenderStepConfig(doc.Id, Preset: TimelineRenderPreset.Master), assets, output, env, CancellationToken.None);
        return output;
    }

    private async Task<(Seen Compile, Seen Timeline)> RunAsync(ProgramFadeResolved compile, ProgramFades? timeline)
    {
        string source = Path.Combine(_work, "source.mp4");
        if (!File.Exists(source))
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", $"color=c=0xc03020:s=320x180:r=30:d={Seconds}", "-f", "lavfi", "-i", $"sine=frequency=440:sample_rate=48000:duration={Seconds}",
                "-c:v", "libx264", "-pix_fmt", "yuv420p", "-g", "15", "-c:a", "aac", "-ac", "2", "-b:a", "192k", "-shortest", "-y", source]);
        AssetRef asset = new(AssetRefKind.ProjectFile, Guid.NewGuid(), null);
        Dictionary<AssetRef, LocalAsset> assets = new() { [asset] = new LocalAsset(source, "src|1", new MediaProbeResult(Seconds, 30, 1, 320, 180, "h264", "aac", 48000)) };
        return await BothAsync(compile, timeline, source, asset, assets);
    }

    private static ProgramFades Same(ProgramFadeResolved r) => new(r.VideoInSec * 1000, r.VideoOutSec * 1000, r.AudioInSec * 1000, r.AudioOutSec * 1000, r.Color);

    private static (double Picture, double Sound) Gap(Seen a, Seen b) =>
        (a.Picture.Zip(b.Picture, (x, y) => x.Zip(y, (p, q) => Math.Abs(p - q)).Max()).Max(), a.Sound.Zip(b.Sound, (x, y) => Math.Abs(x - y)).Max());

    public static IEnumerable<object[]> Fades() =>
    [
        [0.5, 0.8, 0.4, 0.6, "black"],
        [0.5, 0.8, 0.4, 0.6, "white"],
        [0.0, 0.8, 0.0, 0.6, "black"],
        [0.5, 0.0, 0.4, 0.0, "black"],
        [0.9, 0.5, 0.0, 0.0, "white"]
    ];

    [Theory]
    [MemberData(nameof(Fades))]
    public async Task The_timeline_fades_as_the_compile_fades(double vin, double vout, double ain, double aout, string color)
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        ProgramFadeResolved c = new(vin, vout, ain, aout, color);
        (Seen compile, Seen timeline) = await RunAsync(c, Same(c));
        (double picture, double sound) = Gap(compile, timeline);
        picture.Should().BeLessThan(PictureLimit, $"the picture, measured gap {picture:0.00}");
        sound.Should().BeLessThan(SoundLimit, $"the sound, measured gap {sound:0.00}; compile [{string.Join(", ", compile.Sound.Select(v => v.ToString("0.0")))}] timeline [{string.Join(", ", timeline.Sound.Select(v => v.ToString("0.0")))}]");
    }

    private const double PictureLimit = 3, SoundLimit = 0.5;


    [Fact]
    public async Task A_timeline_with_another_length_colour_or_no_fade_is_seen_as_different()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        ProgramFadeResolved c = new(0.5, 0.8, 0.4, 0.6, "black");
        ProgramFades good = Same(c);
        foreach ((string what, ProgramFades? timeline, bool picture) in new (string, ProgramFades?, bool)[]
        {
            ("fade-in 0.2 s longer", new ProgramFades(700, 800, 400, 600, "black"), true),
            ("fade-in 0.2 s shorter", new ProgramFades(300, 800, 400, 600, "black"), true),
            ("fade-out 0.3 s longer", new ProgramFades(500, 1100, 400, 600, "black"), true),
            ("fade-out 0.3 s shorter", new ProgramFades(500, 500, 400, 600, "black"), true),
            ("white instead of black", new ProgramFades(500, 800, 400, 600, "white"), true),
            ("no picture fade", new ProgramFades(0, 0, 400, 600, "black"), true),
            ("sound fade-in 0.25 s longer", new ProgramFades(500, 800, 650, 600, "black"), false),
            ("sound fade-out 0.3 s longer", new ProgramFades(500, 800, 400, 900, "black"), false),
            ("no sound fade", new ProgramFades(500, 800, 0, 0, "black"), false),
            ("no fades at all", null, true),
        })
        {
            (Seen compile, Seen seen) = await RunAsync(c, timeline);
            (double p, double s) = Gap(compile, seen);
            if (picture) p.Should().BeGreaterThan(PictureLimit * 1.5, what);
            else s.Should().BeGreaterThan(SoundLimit * 2, what);
        }

        _ = good;
    }

    /// <summary>
    /// A mono source through the compile's encode and through the timeline, no fades: the overall level. The numbers are in the message so a
    /// difference in how the two upmix (the pan law) is read from the failure.
    /// </summary>
    [Fact]
    public async Task A_mono_source_plays_at_the_same_level_on_the_timeline_as_in_the_compile()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string mono = Path.Combine(_work, "mono.mp4");
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", $"color=c=0xc03020:s=320x180:r=30:d={Seconds}", "-f", "lavfi", "-i", $"sine=frequency=440:sample_rate=48000:duration={Seconds}",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-ac", "1", "-b:a", "192k", "-shortest", "-y", mono]);
        string compiled = Path.Combine(_work, "mono-compile.mp4");
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-i", mono, "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-ac", "2", "-b:a", "192k", "-y", compiled]);
        AssetRef asset = new(AssetRefKind.ProjectFile, Guid.NewGuid(), null);
        Dictionary<AssetRef, LocalAsset> assets = new() { [asset] = new LocalAsset(mono, "mono|1", new MediaProbeResult(Seconds, 30, 1, 320, 180, "h264", "aac", 48000)) };
        string output = await RenderAsync(null, asset, assets);
        double source = Level(mono, 0.5, 2.5), compile = Level(compiled, 0.5, 2.5), timeline = Level(output, 0.5, 2.5);
        Math.Abs(timeline - compile).Should().BeLessThan(0.3, $"mono source {source:0.00} dB, compile (-ac 2) {compile:0.00} dB, timeline {timeline:0.00} dB");
    }
}


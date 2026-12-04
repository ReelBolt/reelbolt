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
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The seams against the compile, with real ffmpeg. One source holds a red stretch with a low tone and a blue stretch with a high tone; two spans keep
/// one stretch each. The compile path is <see cref="TransitionFilterBuilder"/> over the two spans (the segmented xfade and acrossfade chain for a
/// blend, the dip and the sound ramp of the select path for the others). The timeline path is the compile's kept seam through the fold's own KeepSpans
/// and the full render. The picture (mean colour of a frame) and the sound (mean level of a window) are compared before, inside and after the seam; a
/// timeline with another word, another length or no seam must be seen as different.
/// </summary>
public class SeamParityRealFfmpegTests : IDisposable
{
    private static readonly Guid ProjectId = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid FilmFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly AssetRef Film = new(AssetRefKind.ProjectFile, FilmFile, null);
    private const double A0 = 0, A1 = 1.6, B0 = 2.0, B1 = 3.6;
    private readonly string _work = Path.Combine(Path.GetTempPath(), "n3-seams-" + Guid.NewGuid().ToString("N"));

    public SeamParityRealFfmpegTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Source()
    {
        string source = Path.Combine(_work, "source.mp4");
        if (File.Exists(source)) return source;
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", "color=c=0xd02020:s=320x180:r=30:d=2", "-f", "lavfi", "-i", "color=c=0x2030d0:s=320x180:r=30:d=2",
            "-f", "lavfi", "-i", "sine=frequency=330:sample_rate=48000:duration=2", "-f", "lavfi", "-i", "sine=frequency=990:sample_rate=48000:duration=2",
            "-filter_complex", "[0:v][1:v]concat=n=2:v=1:a=0[v];[2:a][3:a]concat=n=2:v=0:a=1,aformat=channel_layouts=stereo[a]", "-map", "[v]", "-map", "[a]",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-g", "15", "-c:a", "aac", "-b:a", "192k", "-y", source]);
        return source;
    }

    private static VideoCompileExecutorSpans Spans() => new();

    private sealed class VideoCompileExecutorSpans
    {
        public IReadOnlyList<VideoCompileStepExecutor.ResolvedSpan> Both { get; } =
        [
            new(A0, A1, A0, A1, 0, 48),
            new(B0, B1, B0, B1, 60, 108)
        ];
    }

    internal static double[] Mean(string file, double t)
    {
        ProcessStartInfo psi = new("ffmpeg") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in new[] { "-hide_banner", "-nostdin", "-loglevel", "error", "-ss", t.ToString(CultureInfo.InvariantCulture), "-i", file, "-frames:v", "1", "-vf", "scale=2:1", "-f", "rawvideo", "-pix_fmt", "rgb24", "-" })
            psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        using MemoryStream bytes = new();
        p.StandardOutput.BaseStream.CopyTo(bytes);
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        byte[] b = bytes.ToArray();
        if (b.Length == 0) return [-300, -300, -300, -300, -300, -300]; // the program is over: that is a difference
        b.Length.Should().Be(6, $"a frame at {t} s of {Path.GetFileName(file)}");
        return [b[0], b[1], b[2], b[3], b[4], b[5]];
    }

    internal static double Level(string file, double from, double to)
    {
        ProcessStartInfo psi = new("ffmpeg") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string a in new[] { "-hide_banner", "-nostdin", "-loglevel", "info", "-ss", from.ToString(CultureInfo.InvariantCulture), "-t", (to - from).ToString(CultureInfo.InvariantCulture), "-i", file, "-vn", "-af", "volumedetect", "-f", "null", "-" })
            psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Match m = Regex.Match(err, @"mean_volume:\s*(-?[\d.]+|-inf)\s*dB");
        return m.Success && m.Groups[1].Value != "-inf" ? double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : -91;
    }

    internal sealed record Seen(double[][] Picture, double[] Sound, double Seconds);

    internal static double Duration(string file)
    {
        ProcessStartInfo psi = new("ffprobe") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in new[] { "-v", "error", "-show_entries", "format=duration", "-of", "default=nw=1:nk=1", file }) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        string o = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return double.Parse(o.Trim(), CultureInfo.InvariantCulture);
    }

    internal static Seen Look(string file, double[] times) =>
        new([.. times.Select(t => Mean(file, t))], [.. times.Select(t => Level(file, Math.Max(0, t - 0.04), t + 0.04))], Duration(file));

    /// <summary>The seam's times (the picture and sound are looked at before, inside and after it).</summary>
    private static double[] Times(SeamPlan plan)
    {
        double cut = A1 - plan.OverlapSec;
        double window = Math.Max(plan.DurationSec, 0.2);
        double start = plan.OverlapSec > 0 ? cut : A1 - window / 2;
        return [0.3, start - 0.3, start - 0.05, start + window * 0.25, start + window * 0.5, start + window * 0.75, start + window + 0.05, start + window + 0.4, (A1 - plan.OverlapSec) + (B1 - B0) - 0.3];
    }

    private string CompileFile(SeamPlan plan)
    {
        string output = Path.Combine(_work, "compile-" + Guid.NewGuid().ToString("N") + ".mp4");
        IReadOnlyList<VideoCompileStepExecutor.ResolvedSpan> spans = Spans().Both;
        OutputTimeline timeline = OutputTimeline.Build(spans, [plan]);
        string prep =
            $"[0:v]trim={A0}:{A1},setpts=PTS-STARTPTS[v0];[0:a]atrim={A0}:{A1},asetpts=PTS-STARTPTS[a0];" +
            $"[0:v]trim={B0}:{B1},setpts=PTS-STARTPTS[v1];[0:a]atrim={B0}:{B1},asetpts=PTS-STARTPTS[a1];";
        string chain;
        if (plan.OverlapSec > 0)
        {
            chain = string.Join(';', TransitionFilterBuilder.BuildSegmentedTransitions(
                [plan], timeline, 2, true, i => $"[v{i}]", i => $"[a{i}]", "[vo]", "[ao]").FilterParts);
        }
        else
        {
            // The compile's per-span stage: each span fades its own head and tail (the whole-program select path chains a fade-out with a
            // fade-in, which leaves everything after the first dip black: not what a dip is, and not compared here).
            double d0 = A1 - A0, d1 = B1 - B0;
            string v0 = TransitionFilterBuilder.BuildSpanVideoFadeSuffix(d0, null, plan), v1 = TransitionFilterBuilder.BuildSpanVideoFadeSuffix(d1, plan, null);
            string a0 = TransitionFilterBuilder.BuildSpanAudioFadeSuffix(d0, null, plan), a1 = TransitionFilterBuilder.BuildSpanAudioFadeSuffix(d1, plan, null);
            prep = prep.Replace("[v0];", v0 + "[v0];").Replace("[a0];", a0 + "[a0];").Replace("[v1];", v1 + "[v1];").Replace("[a1];", a1 + "[a1];");
            chain = "[v0][a0][v1][a1]concat=n=2:v=1:a=1[vo][ao]";
        }

        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-i", Source(), "-filter_complex", prep + chain, "-map", "[vo]", "-map", "[ao]", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k", "-y", output]);
        return output;
    }

    private async Task<string> TimelineFile(SeamPlan? kept)
    {
        VideoAnalysisMedia media = new(3.6, 30, 1, 320, 180, "h264", "aac");
        VideoAnalysisArtifact artifact = new(
            2, media, [new("s1", A0, A1), new("s2", B0, B1)], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: FilmFile)]);
        FootageAnchors anchors = new(artifact);
        if (kept is not null)
        {
            string treatment = kept.Treatment switch { SeamTreatment.AudioOnly => "audioOnly", SeamTreatment.DipCut => "dipCut", _ => "blend" };
            anchors.SetProgramPlan(new AnchorProgramPlan(null, null, [new AnchorSeam("s2", treatment, kept.DurationSec, kept.OverlapSec, kept.XfadeTransition)]));
        }

        TranslatorAuthor author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
        ShadowTimelineTarget target = new(Guid.NewGuid(), ProjectId, author.Step, Guid.NewGuid());
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0,
            [TranslatorSupport.Make(author, TimelineActionKind.KeepSpans, ["s1", "s1"]), TranslatorSupport.Make(author, TimelineActionKind.KeepSpans, ["s2", "s2"])]);
        TimelineFoldResult fold = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings), [batch]);
        fold.Dropped.Should().BeEmpty();

        EditTimeline document = fold.Document with { Name = "seams" };
        string source = Source();
        Dictionary<AssetRef, LocalAsset> assets = new() { [Film] = new LocalAsset(source, "film|1", new MediaProbeResult(3.6, 30, 1, 320, 180, "h264", "aac", 48000)) };
        FfmpegVideoToolRunner runner = new(Options.Create(new VideoEditingOptions { ScratchPath = Path.GetTempPath(), MaxConcurrentJobs = 2, CompileTimeoutSeconds = 120 }),
            NullLogger<FfmpegVideoToolRunner>.Instance);
        string scratch = Path.Combine(_work, "scratch-" + Guid.NewGuid().ToString("N"));
        string output = Path.Combine(_work, "out-" + Guid.NewGuid().ToString("N") + ".mp4");
        TimelineRenderEnvironment env = new(runner, scratch, "/fonts/missing.ttf", TimeSpan.FromMinutes(2), 2, NullRegionCache.Instance, ProjectId) { Clearance = StoredClearance.For(document) };
        await new TimelineRenderer(NullLogger.Instance).RenderAsync(document, new TimelineRenderStepConfig(document.Id, Preset: TimelineRenderPreset.Master), assets, output, env, CancellationToken.None);
        return output;
    }

    private async Task<(Seen Compile, Seen Timeline)> BothAsync(SeamPlan compile, SeamPlan? timeline)
    {
        double[] times = Times(compile);
        string c = CompileFile(compile);
        string t = await TimelineFile(timeline);
        return (Look(c, times), Look(t, times));
    }

    internal static (double Picture, double Sound, double Length) Gap(Seen a, Seen b) =>
        (a.Picture.Zip(b.Picture, (x, y) => x.Zip(y, (p, q) => Math.Abs(p - q)).Max()).Max(), a.Sound.Zip(b.Sound, (x, y) => Math.Abs(x - y)).Max(), Math.Abs(a.Seconds - b.Seconds));

    internal static void Note(string what, (double Picture, double Sound, double Length) gap)
    {
        if (Environment.GetEnvironmentVariable("N3_BASELINE_FILE") is { Length: > 0 } file)
            File.AppendAllText(file, $"{what}: picture {gap.Picture:0.0} sound {gap.Sound:0.0} length {gap.Length:0.000}\n");
    }

    internal const double PictureLimit = 8, SoundLimit = 2.5, LengthLimit = 0.05;

    // A fade of the timeline is a whole number of frames and the compile's is in seconds: a dip or a ramp differs by at most half a frame (17 ms at 30 fps),
    // which is what the two limits above allow for (measured: picture 7, sound 2.2 on a 0.5 s dip and a 0.24 s ramp; a blend, which is placed on the frame grid too, is within 3 and 0.3).

    public static IEnumerable<object[]> Blends() => [["fade", 0.5], ["fadeblack", 0.4], ["wipeleft", 0.6], ["coverleft", 0.5], ["revealup", 0.5], ["hlwind", 0.5], ["slidedown", 0.3]];

    [Theory]
    [MemberData(nameof(Blends))]
    public async Task A_blend_overlaps_the_two_clips_as_the_compile_does(string word, double seconds)
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        SeamPlan plan = new(0, SeamTreatment.Dissolve, seconds, seconds, word, 0, "test");
        (Seen c, Seen t) = await BothAsync(plan, plan);
        (double picture, double sound, double length) = Gap(c, t);
        Note($"{word} {seconds}", (picture, sound, length));
        picture.Should().BeLessThan(PictureLimit, $"{word}: the picture, measured gap {picture:0.0}");
        sound.Should().BeLessThan(SoundLimit, $"{word}: the sound, measured gap {sound:0.0}");
        length.Should().BeLessThan(LengthLimit, $"{word}: the program is as long as the compile's");
    }

    [Theory]
    [InlineData(SeamTreatment.DipCut, 0.5)]
    [InlineData(SeamTreatment.AudioOnly, 0.48)]
    [InlineData(SeamTreatment.AudioOnly, 0.24)]
    public async Task A_dip_and_a_sound_ramp_keep_the_cut_and_fade_as_the_compile_does(SeamTreatment treatment, double seconds)
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        SeamPlan plan = new(0, treatment, seconds, 0, "", 0, "test");
        (Seen c, Seen t) = await BothAsync(plan, plan);
        (double picture, double sound, double length) = Gap(c, t);
        Note($"{treatment} {seconds}", (picture, sound, length));
        if (Environment.GetEnvironmentVariable("N3_BASELINE_FILE") is { Length: > 0 } nf)
            File.AppendAllText(nf, "  compile " + string.Join(" | ", c.Picture.Select(p => string.Join(",", p.Take(3)))) + "\n  timeline " + string.Join(" | ", t.Picture.Select(p => string.Join(",", p.Take(3)))) + "\n");
        picture.Should().BeLessThan(PictureLimit, $"{treatment}: the picture, measured gap {picture:0.0}");
        sound.Should().BeLessThan(SoundLimit, $"{treatment}: the sound, measured gap {sound:0.0}");
        length.Should().BeLessThan(LengthLimit, $"{treatment}: the program is as long as the compile's");
    }

    [Fact]
    public async Task A_timeline_with_another_word_length_or_no_seam_is_seen_as_different()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        SeamPlan compile = new(0, SeamTreatment.Dissolve, 0.6, 0.6, "wipeleft", 0, "test");
        foreach ((string what, SeamPlan? timeline) in new (string, SeamPlan?)[]
        {
            ("another word", compile with { XfadeTransition = "wiperight" }),
            ("0.3 s longer", compile with { DurationSec = 0.9, OverlapSec = 0.9 }),
            ("0.3 s shorter", compile with { DurationSec = 0.3, OverlapSec = 0.3 }),
            ("no seam", null),
            ("a dip instead", new SeamPlan(0, SeamTreatment.DipCut, 0.6, 0, "", 0, "test")),
        })
        {
            (Seen c, Seen t) = await BothAsync(compile, timeline);
            (double picture, double sound, double length) = Gap(c, t);
            Note("mutation " + what, (picture, sound, length));
            (picture > PictureLimit * 1.5 || length > LengthLimit * 2).Should().BeTrue($"{what}: picture gap {picture:0.0}, length gap {length:0.000}");
        }

        SeamPlan ramp = new(0, SeamTreatment.AudioOnly, 0.48, 0, "", 0, "test");
        foreach ((string what, SeamPlan? timeline) in new (string, SeamPlan?)[]
        {
            ("a ramp 0.7 s longer", ramp with { DurationSec = 1.18 }),
            ("no ramp", null),
        })
        {
            (Seen c, Seen t) = await BothAsync(ramp, timeline);
            (_, double soundGap, _) = Gap(c, t);
            Note("mutation " + what, (0, soundGap, 0));
            soundGap.Should().BeGreaterThan(SoundLimit * 1.4, what);
        }
    }

    /// <summary>
    /// The single-pass encoder's dip darkens only its own window: its picture matches the per-span fades of the compile's segmented path (the ones the
    /// timeline follows), and the frames away from the seam are not black.
    /// </summary>
    [Fact]
    public void The_compiles_single_pass_dip_path_darkens_only_its_window()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        SeamPlan plan = new(0, SeamTreatment.DipCut, 0.5, 0, "", 0, "test");
        OutputTimeline timeline = OutputTimeline.Build(Spans().Both, [plan]);
        string dip = TransitionFilterBuilder.BuildDipCutVideoFilterSuffix([plan], timeline)!;
        string output = Path.Combine(_work, "dip-select-path.mp4");
        string select = $"[0:v]select='between(t,{A0},{A1})+between(t,{B0},{B1})',setpts=N/FRAME_RATE/TB,{dip}[vo]";
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-i", Source(), "-filter_complex", select, "-map", "[vo]", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-an", "-y", output]);
        double[] times = Times(plan);

        double[][] singlePass = [.. times.Select(t => Mean(output, t))];
        double[][] perSpan = [.. times.Select(t => Mean(CompileFile(plan), t))];

        double gap = singlePass.Zip(perSpan, (x, y) => x.Zip(y, (p, q) => Math.Abs(p - q)).Max()).Max();
        gap.Should().BeLessThan(PictureLimit, "the single-pass dip matches the per-span fades");
        singlePass[0].Max().Should().BeGreaterThan(150, "the picture at the start is untouched");
        singlePass[1].Max().Should().BeGreaterThan(150, "the picture before the dip is untouched");
        singlePass[^1].Max().Should().BeGreaterThan(150, "the picture near the end is untouched");
    }
}

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The final loudness target against the compile, with real ffmpeg. The compile path is <see cref="LoudnessNormalizer"/> (measure, then apply
/// with the limiter) on the program mix; the timeline path is the word the fold writes (<c>SetProgramLoudness</c>), resolved to the
/// render's own target and run through <see cref="AudioMixBuilder"/>'s two passes. The integrated loudness of each result is measured with
/// the same measuring pass and compared; a timeline aimed one LU away must be seen as different.
/// </summary>
public class LoudnessTargetParityRealFfmpegTests
{
    private const string Mix = "aevalsrc='0.05*sin(2*PI*300*t)*(1+0.8*sin(2*PI*0.7*t))|0.05*sin(2*PI*300*t)*(1+0.8*sin(2*PI*0.7*t))':s=48000:d=12";

    /// <summary>The word the fold's own translator writes for a target: the mapping under test, never a table of the test's own.</summary>
    private static string WordFor(ProgramLoudness t) =>
        AudioParityTranslator.Translate(
                new TranslatorAuthor(Guid.NewGuid()),
                System.Text.Json.JsonSerializer.Deserialize<VideoCompileStepConfig>($"{{\"loudnessTarget\":\"{t}\"}}", VideoCompileParityInventory.ConfigJson)!, null)
            .Actions.Single(a => a.Kind == ReelBolt.Shared.Workflows.RunTimeline.TimelineActionKind.SetProgramLoudness).Words["word"];

    private static double Integrated(string file)
    {
        string err = RunFfmpegStderr(AudioMixBuilder.BuildMeasureArgs(file, new TimelineRenderLoudness()));
        return AudioMixBuilder.ParseLoudnorm(err)!.InputIntegratedLufs;
    }

    /// <summary>The builders' own flags without the harness's (it adds -hide_banner, -nostdin and the log level itself).</summary>
    private static string[] Clean(IReadOnlyList<string> args)
    {
        List<string> kept = [];
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i] is "-hide_banner" or "-nostdin") continue;
            if (args[i] == "-loglevel") { i++; continue; }
            kept.Add(args[i]);
        }

        return [.. kept];
    }

    private static string RunFfmpegStderr(IReadOnlyList<string> args)
    {
        System.Diagnostics.ProcessStartInfo psi = new("ffmpeg") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using System.Diagnostics.Process p = System.Diagnostics.Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.Should().Be(0, err);
        return err;
    }

    private static (double Compile, double Timeline) Render(string dir, ProgramLoudness compileTarget, TimelineRenderLoudness timelineTarget)
    {
        string mix = Path.Combine(dir, "mix.wav");
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", Mix, "-c:a", "pcm_s16le", "-y", mix]);

        (double Lufs, double TruePeak, double Range) target = LoudnessNormalizer.Target(compileTarget)!.Value;
        ReelBolt.WorkflowEngine.Services.Video.LoudnessMeasurement cm = LoudnessNormalizer.ParseMeasurement(RunFfmpegStderr(LoudnessNormalizer.MeasureArgs(mix, target)))!;
        string compile = Path.Combine(dir, "compile.m4a");
        MediaOverlayParityRealFfmpegTests.Ffmpeg(Clean(LoudnessNormalizer.ApplyArgs(mix, compile, target, cm)));

        TimelineRenderLoudness t = timelineTarget;
        ReelBolt.WorkflowEngine.Services.Video.TimelineRender.LoudnessMeasurement? tm = AudioMixBuilder.ParseLoudnorm(RunFfmpegStderr(AudioMixBuilder.BuildMeasureArgs(mix, t)));
        string timeline = Path.Combine(dir, "timeline.wav");
        MediaOverlayParityRealFfmpegTests.Ffmpeg(Clean(AudioMixBuilder.BuildNormalizeArgs(mix, timeline, t, tm!, 48000)));
        return (Integrated(compile), Integrated(timeline));
    }

    [Theory]
    [InlineData(ProgramLoudness.Social)]
    [InlineData(ProgramLoudness.Web)]
    [InlineData(ProgramLoudness.Broadcast)]
    public void The_word_the_fold_writes_aims_where_the_compile_aims(ProgramLoudness target)
    {
        (double Lufs, double TruePeak, double Range) compile = LoudnessNormalizer.Target(target)!.Value;
        TimelineRenderLoudness timeline = TimelineRenderPresets.LoudnessForWord(WordFor(target))!;
        timeline.TargetLufs.Should().Be(compile.Lufs);
        timeline.TruePeakDbtp.Should().Be(compile.TruePeak);
        timeline.LoudnessRange.Should().Be(compile.Range);
        EditTimelineValidator.LoudnessWords.Should().Contain(WordFor(target));
    }

    [Fact]
    public void The_render_applies_the_compile_limiter_after_loudnorm()
    {
        TimelineRenderLoudness t = new(TargetLufs: -16, TruePeakDbtp: -1.5, LoudnessRange: 11);
        ReelBolt.WorkflowEngine.Services.Video.TimelineRender.LoudnessMeasurement m =
            new(InputIntegratedLufs: -22.78, InputTruePeakDbtp: -3.76, InputLoudnessRange: 8.1, InputThreshold: -33.61, TargetOffset: 1.02);
        string args = string.Join(" ", AudioMixBuilder.BuildNormalizeArgs("/m/mix.wav", "/m/out.wav", t, m, 48000));
        string ceiling = LoudnessNormalizer.LimiterCeiling(t.TruePeakDbtp).ToString(System.Globalization.CultureInfo.InvariantCulture);
        args.Should().Contain("linear=true");
        args.Should().Contain($",alimiter=limit={ceiling}:level=false:latency=true");
    }

    [Theory]
    [InlineData(ProgramLoudness.Social)]
    [InlineData(ProgramLoudness.Web)]
    [InlineData(ProgramLoudness.Broadcast)]
    public void The_programs_land_at_the_same_loudness(ProgramLoudness target)
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string dir = Directory.CreateTempSubdirectory("n3-loud-").FullName;
        try
        {
            (double c, double t) = Render(dir, target, TimelineRenderPresets.LoudnessForWord(WordFor(target))!);
            c.Should().BeApproximately(LoudnessNormalizer.Target(target)!.Value.Lufs, 1.0, "the compile reaches its target");
            t.Should().BeApproximately(c, 0.5, "the timeline lands where the compile lands");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData(-1.0)]
    [InlineData(1.0)]
    public void A_timeline_aimed_one_unit_away_is_seen_as_different(double offset)
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string dir = Directory.CreateTempSubdirectory("n3-loud-").FullName;
        try
        {
            TimelineRenderLoudness good = TimelineRenderPresets.LoudnessForWord("social")!;
            (double c, double t) = Render(dir, ProgramLoudness.Social, good with { TargetLufs = good.TargetLufs + offset });
            Math.Abs(t - c).Should().BeGreaterThan(0.7, "one LU away is heard as a different target");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static ResolvedMusic Bed() => new("t", Guid.NewGuid(), "t", "p", 10, 10, 10, false, 0.1, 0.05, 0.3, 0, 0, []);

    [Fact]
    public void A_music_bed_with_no_target_is_brought_to_the_web_level_and_nothing_else_is_touched()
    {
        VideoCompileStepConfig off = System.Text.Json.JsonSerializer.Deserialize<VideoCompileStepConfig>("{}", new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        AudioParityTranslator.Translate(new TranslatorAuthor(Guid.NewGuid()), off, Bed()).Actions
            .Single(a => a.Kind == ReelBolt.Shared.Workflows.RunTimeline.TimelineActionKind.SetProgramLoudness).Words["word"].Should().Be("streaming");
        AudioParityTranslator.Translate(new TranslatorAuthor(Guid.NewGuid()), off, null).Actions
            .Should().NotContain(a => a.Kind == ReelBolt.Shared.Workflows.RunTimeline.TimelineActionKind.SetProgramLoudness);
    }
}

#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Parity;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// S14 on the real ffmpeg: the program loudness word lands where VideoCompile's <c>LoudnessNormalizer</c> would put it
/// (measured by S06's <see cref="ParityFactMeasurer"/>), and track duck keys lower the sound. Skipped, visibly, where no
/// ffmpeg is on PATH.
/// </summary>
public sealed class TimelineRenderParityRealFfmpegTests : IDisposable
{
    private static readonly Guid ProjectId = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private readonly string _work = Path.Combine(Path.GetTempPath(), "tl-parity-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<AssetRef, LocalAsset> _assets = [];

    public TimelineRenderParityRealFfmpegTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private AssetRef ToneSource(double seconds)
    {
        string path = Path.Combine(_work, "tone.mp4");
        Run("ffmpeg", ["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "color=c=red:s=320x180:r=30", "-f", "lavfi", "-i", "sine=f=440:sample_rate=48000",
            "-t", seconds.ToString(CultureInfo.InvariantCulture), "-pix_fmt", "yuv420p", "-c:v", "libx264", "-g", "15", "-c:a", "aac", "-ac", "2", path]);
        AssetRef reference = new(AssetRefKind.ProjectFile, Guid.NewGuid(), null);
        _assets[reference] = new LocalAsset(path, "tone|" + Guid.NewGuid().ToString("N"), new MediaProbeResult(seconds, 30, 1, 320, 180, "h264", "aac", 48000));
        return reference;
    }

    private string _lastScratch = "";

    /// <summary>A video-only source (no sound): placed on the voice-over track it marks WHEN the line speaks without adding sound of its own.</summary>
    private AssetRef SilentSource(double seconds)
    {
        string path = Path.Combine(_work, "silent.mp4");
        Run("ffmpeg", ["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "color=c=blue:s=320x180:r=30", "-t", seconds.ToString(CultureInfo.InvariantCulture),
            "-pix_fmt", "yuv420p", "-c:v", "libx264", "-g", "15", path]);
        AssetRef reference = new(AssetRefKind.ProjectFile, Guid.NewGuid(), null);
        _assets[reference] = new LocalAsset(path, "silent|" + Guid.NewGuid().ToString("N"), new MediaProbeResult(seconds, 30, 1, 320, 180, "h264", null, null));
        return reference;
    }

    private async Task<string> Render(EditTimeline doc)
    {
        FfmpegVideoToolRunner runner = new(Options.Create(new VideoEditingOptions { ScratchPath = Path.GetTempPath(), MaxConcurrentJobs = 2, CompileTimeoutSeconds = 120 }),
            NullLogger<FfmpegVideoToolRunner>.Instance);
        string scratch = Path.Combine(_work, "scratch-" + Guid.NewGuid().ToString("N"));
        _lastScratch = scratch;
        string output = Path.Combine(_work, "out-" + Guid.NewGuid().ToString("N") + ".mp4");
        TimelineRenderEnvironment env = new(runner, scratch, "/fonts/missing.ttf", TimeSpan.FromMinutes(2), 2, NullRegionCache.Instance, ProjectId) { Clearance = ReelBolt.WorkflowEngine.Tests.StoredClearance.For(doc) };
        await new TimelineRenderer(NullLogger.Instance).RenderAsync(doc, new TimelineRenderStepConfig(doc.Id, Preset: TimelineRenderPreset.Master), _assets, output, env, CancellationToken.None);
        return output;
    }

    private static EditTimeline Doc(AssetRef tone, long frames, ProgramIntent? program = null, Keyframed<double>? duck = null)
    {
        EditTimelineSettings settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0, program);
        MediaClip clip = new(Guid.NewGuid(), "tone", 0, frames, tone);
        Track video = new(Guid.NewGuid(), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [clip]);
        Track audio = new(Guid.NewGuid(), TrackKind.Audio, "A1", null, 48, false, true, false, false, null, [new MediaClip(Guid.NewGuid(), "tone", 0, frames, tone)], Duck: duck);
        return new EditTimeline(Guid.NewGuid(), ProjectId, "doc", settings, [video, audio], []);
    }

    [FfmpegFact]
    public async Task The_social_loudness_word_measures_near_the_VideoCompile_target()
    {
        AssetRef tone = ToneSource(8);
        string output = await Render(Doc(tone, 180, new ProgramIntent(Loudness: "social")));

        ParityFacts facts = await ParityFactMeasurer.CreateDefault().MeasureAsync(output);
        (double Lufs, double TruePeak, double Range)? target = LoudnessNormalizer.Target(ProgramLoudness.Social);
        facts.Loudness!.IntegratedLufs.Should().BeApproximately(target!.Value.Lufs, 2.5);
        facts.Loudness.TruePeakDbtp.Should().BeLessThanOrEqualTo(target.Value.TruePeak + 0.5);
    }

    [FfmpegFact]
    public async Task Duck_keys_lower_the_sound_between_the_keys()
    {
        AssetRef tone = ToneSource(4);
        Keyframed<double> duck = new(0, [new Keyframe<double>(0, 0, InterpKind.Linear), new Keyframe<double>(30, -20, InterpKind.Linear), new Keyframe<double>(60, -20, InterpKind.Linear), new Keyframe<double>(75, 0, InterpKind.Linear)]);
        string output = await Render(Doc(tone, 120, duck: duck));

        double ducked = RmsDb(output, 1.2, 0.6);
        double open = RmsDb(output, 3.0, 0.6);
        (open - ducked).Should().BeApproximately(20, 3);
    }

    private static EditTimeline VoiceOverDoc(AssetRef dialogue, AssetRef silent, long frames, long voiceFrom, long voiceTo, ProgramIntent program)
    {
        EditTimelineSettings settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0, program);
        Track video = new(Guid.NewGuid(), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [new MediaClip(Guid.NewGuid(), "cut", 0, frames, dialogue)]);
        Track dialogueTrack = new(Guid.NewGuid(), TrackKind.Audio, "A1", null, 48, false, true, false, false, null, [new MediaClip(Guid.NewGuid(), "cut", 0, frames, dialogue)]);
        Track voice = new(Guid.NewGuid(), TrackKind.Audio, "Voice", null, 48, false, true, false, false, null, [new MediaClip(Guid.NewGuid(), "line", voiceFrom, voiceTo, silent)]);
        return new EditTimeline(Guid.NewGuid(), ProjectId, "doc", settings, [video, dialogueTrack, voice], []);
    }

    [FfmpegFact]
    public async Task A_ducked_voiceover_matches_VideoCompiles_dialogue_gate_in_depth_and_loudness()
    {
        AssetRef tone = ToneSource(8);
        AssetRef silent = SilentSource(8);
        // VideoCompile's own gate for the same decision: duck to medium (-12 dB) under a line at 2 s..5 s, 120 ms ramps.
        DialogueGate gate = new([(2.0, 5.0)], [], Math.Pow(10, DuckWords.DepthDb("medium") / 20), DuckWords.RampMs("fast") / 1000.0, "DuckDialogue");
        string reference = Path.Combine(_work, "reference.mp4");
        Run("ffmpeg", ["-hide_banner", "-loglevel", "error", "-y", "-i", _assets[tone].LocalPath, "-af", gate.BuildVolumeFilter(), "-c:v", "copy", "-c:a", "aac", reference]);

        string output = await Render(VoiceOverDoc(tone, silent, 240, 60, 150, new ProgramIntent(VoiceOverMode: "duckDialogue", DuckDepth: "medium", DuckRamp: "fast")));

        foreach (double at in new[] { 1.0, 3.5, 6.5 })
            RmsDb(output, at, 0.4).Should().BeApproximately(RmsDb(reference, at, 0.4), 1.0, $"at {at} s");
        (RmsDb(output, 1.0, 0.4) - RmsDb(output, 3.5, 0.4)).Should().BeApproximately(12, 1.5, "the duck is 12 dB deep under the line");
        ParityFacts shadow = await ParityFactMeasurer.CreateDefault().MeasureAsync(output);
        ParityFacts compile = await ParityFactMeasurer.CreateDefault().MeasureAsync(reference);
        shadow.Loudness!.IntegratedLufs.Should().BeApproximately(compile.Loudness!.IntegratedLufs!.Value, 0.5);
    }

    [FfmpegFact]
    public async Task A_sample_inside_a_slow_ramp_matches_VideoCompiles_gate()
    {
        AssetRef tone = ToneSource(8);
        AssetRef silent = SilentSource(8);
        // A 0.8 s ramp at 2.0 s..2.8 s: halfway down (2.4 s) the GAIN, not the dB, is halfway to the floor.
        DialogueGate gate = new([(2.0, 5.0)], [], Math.Pow(10, DuckWords.DepthDb("medium") / 20), DuckWords.RampMs("slow") / 1000.0, "DuckDialogue");
        string reference = Path.Combine(_work, "reference-slow.mp4");
        Run("ffmpeg", ["-hide_banner", "-loglevel", "error", "-y", "-i", _assets[tone].LocalPath, "-af", gate.BuildVolumeFilter(), "-c:v", "copy", "-c:a", "aac", reference]);

        string output = await Render(VoiceOverDoc(tone, silent, 240, 60, 150, new ProgramIntent(VoiceOverMode: "duckDialogue", DuckDepth: "medium", DuckRamp: "slow")));

        RmsDb(output, 2.35, 0.1).Should().BeApproximately(RmsDb(reference, 2.35, 0.1), 1.5, "inside the ramp");
    }

    [FfmpegFact]
    public async Task A_replaced_dialogue_is_silent_under_the_line()
    {
        AssetRef tone = ToneSource(8);
        AssetRef silent = SilentSource(8);
        string output = await Render(VoiceOverDoc(tone, silent, 240, 60, 150, new ProgramIntent(VoiceOverMode: "replaceDialogue")));
        RmsDb(output, 3.5, 0.4).Should().BeLessThan(-90, "ReplaceDialogue mutes, it does not just attenuate");
        RmsDb(output, 1.0, 0.4).Should().BeGreaterThan(-40);
    }

    [FfmpegFact]
    public async Task A_dense_duck_curve_renders_through_a_script_file_that_is_cleaned_up()
    {
        AssetRef tone = ToneSource(40);
        List<Keyframe<double>> keys = [];
        for (int i = 0; i < 1100; i++) keys.Add(new Keyframe<double>(i, i % 2 == 0 ? 0 : -6, InterpKind.Linear));
        string output = await Render(Doc(tone, 1100, duck: new Keyframed<double>(0, keys)));

        File.Exists(output).Should().BeTrue();
        File.Exists(Path.Combine(_lastScratch, AudioMixBuilder.MixFileName + ".filtergraph")).Should().BeFalse("the script never outlives the mix pass");
    }

    private static double RmsDb(string video, double atSec, double lengthSec)
    {
        byte[] pcm = RunBytes("ffmpeg", ["-hide_banner", "-loglevel", "error", "-ss", atSec.ToString("R", CultureInfo.InvariantCulture), "-t", lengthSec.ToString("R", CultureInfo.InvariantCulture),
            "-i", video, "-vn", "-ac", "1", "-ar", "8000", "-f", "s16le", "-"]);
        double sum = 0;
        int n = pcm.Length / 2;
        for (int i = 0; i < n; i++)
        {
            double s = BitConverter.ToInt16(pcm, i * 2) / 32768.0;
            sum += s * s;
        }

        double rms = n == 0 ? 0 : Math.Sqrt(sum / n);
        return rms <= 0 ? -120 : 20 * Math.Log10(rms);
    }

    private static void Run(string tool, IEnumerable<string> args) => RunBytes(tool, args);

    private static byte[] RunBytes(string tool, IEnumerable<string> args)
    {
        ProcessStartInfo info = new(tool) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using Process process = Process.Start(info)!;
        using MemoryStream stdout = new();
        Task copy = process.StandardOutput.BaseStream.CopyToAsync(stdout);
        string stderr = process.StandardError.ReadToEnd();
        copy.Wait(60_000);
        process.WaitForExit(60_000);
        process.ExitCode.Should().Be(0, $"{tool} failed: {stderr}");
        return stdout.ToArray();
    }
}

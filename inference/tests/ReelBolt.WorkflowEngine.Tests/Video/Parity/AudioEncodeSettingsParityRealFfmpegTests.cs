#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// A compile's AudioCodec and EncodeStage carried onto the run timeline's render. The compile side of each comparison is the same input encoded
/// twice with the compile's own audio flags (a two-compile baseline); the timeline side is <see cref="TimelineRenderer"/> over a real ffmpeg, and
/// the delivered stream facts are read with ffprobe. The plan stage is proven by the delivered streams it leaves out.
/// </summary>
public sealed class AudioEncodeSettingsParityRealFfmpegTests : IDisposable
{
    private static readonly Guid ProjectId = Guid.Parse("39393939-3939-4939-8939-393939393939");
    private static readonly EditTimelineSettings Settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);

    private readonly string _work = Path.Combine(Path.GetTempPath(), "audio-encode-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<AssetRef, LocalAsset> _assets = [];

    public AudioEncodeSettingsParityRealFfmpegTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [FfmpegTheory]
    [InlineData("aac", TimelineRenderAudioCodec.Aac, "aac")]
    [InlineData("libmp3lame", TimelineRenderAudioCodec.Mp3, "mp3")]
    public async Task The_delivered_audio_codec_is_the_compiles_own_word(string compileWord, TimelineRenderAudioCodec codec, string probed)
    {
        string source = Source("tone", 3);
        string first = Compile(source, compileWord, "compile-1.mp4");
        string second = Compile(source, compileWord, "compile-2.mp4");
        AudioCodecOf(first).Should().Be(probed, "the compile's two runs agree on the codec");
        AudioCodecOf(second).Should().Be(probed, "two compiles of the same input are the baseline");

        string output = await RenderAsync(codec);

        AudioCodecOf(output).Should().Be(AudioCodecOf(first), $"the timeline delivers the compile's {compileWord} stream");
    }

    [FfmpegFact]
    public async Task An_absent_audio_codec_is_the_compiles_default_and_changes_nothing()
    {
        string source = Source("tone", 3);
        string compile = Compile(source, "aac", "compile.mp4");

        string output = await RenderAsync(null);

        AudioCodecOf(output).Should().Be(AudioCodecOf(compile), "absent stays the compile's default aac");
    }

    [Fact]
    public void An_absent_audio_codec_and_stage_resolve_to_the_same_encode_as_the_explicit_defaults()
    {
        MediaClip clip = new(Guid.NewGuid(), "clip", 0, 60, new AssetRef(AssetRefKind.ProjectFile, Guid.NewGuid(), null));
        EditTimeline doc = Doc(Video(clip));
        ResolvedRenderTarget absent = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(doc.Id, Preset: TimelineRenderPreset.Master), Settings);
        ResolvedRenderTarget explicitDefaults = TimelineRenderPresets.Resolve(
            new TimelineRenderStepConfig(doc.Id, Preset: TimelineRenderPreset.Master,
                Encode: new TimelineRenderEncodeSettings(AudioCodec: TimelineRenderAudioCodec.Aac, Stage: TimelineRenderEncodeStage.Final)),
            Settings);

        absent.AudioCodec.Should().Be(explicitDefaults.AudioCodec, "an absent audio codec is the explicit default");
        absent.AudioCodec.Should().Be("aac");
    }

    [FfmpegFact]
    public async Task The_final_stage_delivers_the_compiles_streams_and_the_plan_stage_delivers_no_file()
    {
        string source = Source("tone", 3);
        string compile = Compile(source, "aac", "compile.mp4");

        string output = await RenderAsync(TimelineRenderAudioCodec.Aac, TimelineRenderEncodeStage.Final);

        AudioCodecOf(output).Should().Be(AudioCodecOf(compile), "the one encode delivers the compile's sound");
        StreamTypes(output).Should().Equal(new[] { "audio", "video" }, "the Final stage delivers the picture and the sound");

        StoredTimelineRenderHarness harness = new();
        Guid file = harness.AddFile(VoiceLineStorage.SourceKind, StoredTimelineRenderHarness.LineKey(null));
        StepExecutionResult plan = await harness.RenderAsync(
            StoredTimelineRenderHarness.DocumentPlacing(file),
            new TimelineRenderEncodeSettings(Stage: TimelineRenderEncodeStage.Plan));

        plan.Status.Should().Be(StepStatus.Completed);
        plan.OutputStorageKey.Should().BeNull("the plan stage delivers no file, as the compile's Plan stage writes none");
        JsonDocument.Parse(plan.Output!).RootElement.GetProperty("planOnly").GetBoolean().Should().BeTrue();
        harness.Runner.Invocations.Should().BeEmpty("the plan stage runs no encode");
    }

    [FfmpegFact]
    public async Task An_audio_only_preset_ignores_mp3_with_a_warning_and_encodes_aac()
    {
        VideoCompileStepExecutor.SanitizeOutputFileName("film.m4a").Should().Be("film.mp4", "the compile's delivery is always the .mp4 container, which holds MP3");

        TimelineRenderStepConfig audioOnlyMp3 = new(Guid.NewGuid(), Preset: TimelineRenderPreset.AudioOnly,
            Encode: new TimelineRenderEncodeSettings(AudioCodec: TimelineRenderAudioCodec.Mp3));
        audioOnlyMp3.Validate().Should().BeEmpty("accepted, as the compile accepted the setting");

        (string output, TimelineRenderResult result, TimelineRenderStepConfig config) = await RenderWithResultAsync(TimelineRenderAudioCodec.Mp3, preset: TimelineRenderPreset.AudioOnly);
        AudioCodecOf(output).Should().Be("aac", "the audio-only .m4a container cannot carry MP3, so AAC is encoded");
        AssertReported(TimelineRenderPresets.AudioOnlyMp3IgnoredWarning, TimelineRenderPresets.AudioOnlyMp3IgnoredMessage, result, config, "audio-only MP3");

        (string film, TimelineRenderResult filmResult, TimelineRenderStepConfig filmConfig) = await RenderWithResultAsync(TimelineRenderAudioCodec.Mp3);
        AudioCodecOf(film).Should().Be("mp3", "a film's .mp4 container holds MP3");
        RenderMessages(filmResult).Should().NotContain(TimelineRenderPresets.AudioOnlyMp3IgnoredMessage)
            .And.NotContain(TimelineRenderPresets.AudioCodecCopyIgnoredMessage);
        ReportCodes(filmResult, filmConfig).Should().NotContain(TimelineRenderPresets.AudioOnlyMp3IgnoredWarning)
            .And.NotContain(TimelineRenderPresets.AudioCodecCopyIgnoredWarning, "MP3 in a film's .mp4 is not ignored");
    }

    [FfmpegFact]
    public async Task A_copy_audio_codec_is_ignored_with_a_warning_and_aac_is_encoded()
    {
        TimelineRenderStepConfig validate = new(Guid.NewGuid(), Preset: TimelineRenderPreset.Master,
            Encode: new TimelineRenderEncodeSettings(AudioCodec: TimelineRenderAudioCodec.Copy));
        validate.Validate().Should().BeEmpty("accepted, as the compile accepted the setting");

        (string output, TimelineRenderResult result, TimelineRenderStepConfig config) = await RenderWithResultAsync(TimelineRenderAudioCodec.Copy);

        AudioCodecOf(output).Should().Be("aac", "a mixed program is always re-encoded, so the default is used");
        AssertReported(TimelineRenderPresets.AudioCodecCopyIgnoredWarning, TimelineRenderPresets.AudioCodecCopyIgnoredMessage, result, config, "copy against a mixed program");
    }

    /// <summary>The step output the executor publishes: plain sentences and stable codes, not a log line.</summary>
    private static void AssertReported(string code, string message, TimelineRenderResult result, TimelineRenderStepConfig config, string why)
    {
        RenderMessages(result).Should().Contain(message, why);
        JsonObject report = TimelineRenderStepExecutor.BuildOutput(config, Guid.NewGuid(), 1, result.Target, result, "out-key", null, null, result.Target.Fps);
        report["warnings"]!.AsArray().Select(w => w!.GetValue<string>()).Should().Contain(message, why);
        report["warningCodes"]!.AsArray().Select(c => c!.GetValue<string>()).Should().Contain(code, why);
    }

    [Fact]
    public async Task The_plan_stage_reports_the_ignored_audio_codec_too()
    {
        StoredTimelineRenderHarness harness = new();
        Guid file = harness.AddFile(VoiceLineStorage.SourceKind, StoredTimelineRenderHarness.LineKey(null));
        StepExecutionResult plan = await harness.RenderAsync(
            StoredTimelineRenderHarness.DocumentPlacing(file),
            new TimelineRenderEncodeSettings(AudioCodec: TimelineRenderAudioCodec.Copy, Stage: TimelineRenderEncodeStage.Plan));

        plan.Status.Should().Be(StepStatus.Completed);
        JsonObject output = JsonNode.Parse(plan.Output!)!.AsObject();
        output["warnings"]!.AsArray().Select(w => w!.GetValue<string>()).Should().Contain(TimelineRenderPresets.AudioCodecCopyIgnoredMessage);
        output["warningCodes"]!.AsArray().Select(c => c!.GetValue<string>()).Should().Contain(TimelineRenderPresets.AudioCodecCopyIgnoredWarning);
    }

    private static string[] RenderMessages(TimelineRenderResult result) => [.. (result.Warnings ?? []).Select(w => w.Message)];

    private static string[] ReportCodes(TimelineRenderResult result, TimelineRenderStepConfig config)
    {
        JsonObject report = TimelineRenderStepExecutor.BuildOutput(config, Guid.NewGuid(), 1, result.Target, result, "out-key", null, null, result.Target.Fps);
        return [.. report["warningCodes"]!.AsArray().Select(c => c!.GetValue<string>())];
    }

    private async Task<string> RenderAsync(TimelineRenderAudioCodec? codec, TimelineRenderEncodeStage? stage = null, TimelineRenderPreset preset = TimelineRenderPreset.Master) =>
        (await RenderWithResultAsync(codec, stage, preset)).Output;

    private async Task<(string Output, TimelineRenderResult Result, TimelineRenderStepConfig Config)> RenderWithResultAsync(
        TimelineRenderAudioCodec? codec, TimelineRenderEncodeStage? stage = null, TimelineRenderPreset preset = TimelineRenderPreset.Master)
    {
        AssetRef source = new(AssetRefKind.ProjectFile, Guid.NewGuid(), null);
        string tone = Path.Combine(_work, "tone.mp4");
        if (!File.Exists(tone)) Source("tone", 3);
        _assets[source] = new LocalAsset(tone, "tone", new MediaProbeResult(3, 30, 1, 320, 180, "h264", "aac", 48000));
        MediaClip clip = new(Guid.NewGuid(), "clip", 0, 60, source);
        EditTimeline doc = Doc(Video(clip), Audio(clip));

        TimelineRenderEncodeSettings? encode = codec is { } c
            ? new TimelineRenderEncodeSettings(AudioCodec: c, Stage: stage ?? TimelineRenderEncodeStage.Final)
            : null;
        TimelineRenderStepConfig config = new(doc.Id, Preset: preset, Encode: encode);
        ResolvedRenderTarget target = TimelineRenderPresets.Resolve(config, doc.Settings);

        string scratch = Path.Combine(_work, "scratch-" + Guid.NewGuid().ToString("N"));
        string output = Path.Combine(_work, "out-" + Guid.NewGuid().ToString("N") + target.Extension);
        FfmpegVideoToolRunner runner = new(
            Options.Create(new VideoEditingOptions { ScratchPath = Path.GetTempPath(), MaxConcurrentJobs = 2, CompileTimeoutSeconds = 120 }),
            NullLogger<FfmpegVideoToolRunner>.Instance);
        TimelineRenderEnvironment env = new(runner, scratch, "/fonts/missing.ttf", TimeSpan.FromMinutes(2), 2, NullRegionCache.Instance, ProjectId)
        {
            Clearance = StoredClearance.For(doc)
        };

        TimelineRenderResult result = await new TimelineRenderer(NullLogger.Instance).RenderAsync(doc, config, _assets, output, env, CancellationToken.None);
        return (output, result, config);
    }

    private string Source(string name, double seconds)
    {
        string path = Path.Combine(_work, $"{name}.mp4");
        Run("ffmpeg", ["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "color=c=red:s=320x180:r=30",
            "-f", "lavfi", "-i", "sine=f=440:sample_rate=48000", "-t", seconds.ToString(CultureInfo.InvariantCulture),
            "-pix_fmt", "yuv420p", "-c:v", "libx264", "-g", "15", "-c:a", "aac", "-ac", "2", path]);
        return path;
    }

    private string Compile(string source, string audioCodec, string name)
    {
        string path = Path.Combine(_work, name);
        Run("ffmpeg", ["-hide_banner", "-loglevel", "error", "-y", "-i", source, "-c:v", "libx264", "-preset", "veryfast",
            "-pix_fmt", "yuv420p", "-c:a", audioCodec, "-movflags", "+faststart", path]);
        return path;
    }

    private static string AudioCodecOf(string file) =>
        Run("ffprobe", ["-v", "error", "-select_streams", "a:0", "-show_entries", "stream=codec_name", "-of", "default=nw=1:nk=1", file]).Trim();

    private static string[] StreamTypes(string file)
    {
        using JsonDocument probe = JsonDocument.Parse(
            Run("ffprobe", ["-v", "error", "-show_entries", "stream=codec_type", "-of", "json", file]));
        return [.. probe.RootElement.GetProperty("streams").EnumerateArray().Select(s => s.GetProperty("codec_type").GetString()!).Order()];
    }

    private static EditTimeline Doc(params Track[] tracks) => new(Guid.NewGuid(), ProjectId, "doc", Settings, tracks, [], null, null);

    private static Track Video(params Item[] items) => new(Guid.NewGuid(), TrackKind.Video, "V1", null, 64, false, true, false, false, null, items);

    private static Track Audio(params Item[] items) => new(Guid.NewGuid(), TrackKind.Audio, "A1", null, 48, false, true, false, false, null, items);

    private static string Run(string tool, IEnumerable<string> args)
    {
        ProcessStartInfo info = new(tool) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using Process process = Process.Start(info)!;
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        process.ExitCode.Should().Be(0, $"{tool} failed: {stderr}");
        return stdout.Result;
    }
}

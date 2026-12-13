#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>T-003: a SilenceTrim Mute compile's program-time mute spans reach the document and the render audio mix.</summary>
public sealed class TimelineSilenceMuteCarryTests : IDisposable
{
    private static readonly Guid ProjectId = Guid.Parse("55555555-5555-4555-8555-555555555555");
    private static readonly AssetRef AssetA = new(AssetRefKind.ProjectFile, Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"), null);
    private static readonly EditTimelineSettings Settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);

    private static readonly Dictionary<AssetRef, LocalAsset> Assets = new()
    {
        [AssetA] = new LocalAsset("/tmp/a.mp4", "a|100", new MediaProbeResult(2, 30, 1, 320, 180, "h264", "aac", 48000)),
    };

    private readonly string _work = Path.Combine(Path.GetTempPath(), "tl-mute-" + Guid.NewGuid().ToString("N"));

    public TimelineSilenceMuteCarryTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class MuteAnchors(IReadOnlyList<AnchorWindow>? windows) : ITimelineAnchors
    {
        public EditTimelineSettings? Settings => null;
        public AnchorSpan? Resolve(string id) => null;
        public AnchorAsset? SourceAsset(int sourceIndex) => null;
        public AnchorAsset? Asset(string id) => null;
        public IReadOnlyList<AnchorAsset> KnownAssets => [];
        public IReadOnlyList<AnchorWindow>? SilenceMuteWindows => windows;
    }

    private static EditTimeline Doc(IReadOnlyList<MutedSpan>? muted = null)
    {
        Track audio = new(Guid.NewGuid(), TrackKind.Audio, "A1", null, 48, false, true, false, false, null,
            [new MediaClip(Guid.NewGuid(), "sound", 0, 60, AssetA, 0)], MutedSpans: muted);
        return new EditTimeline(Guid.NewGuid(), ProjectId, "d", Settings, [audio], []);
    }

    private static TimelineFoldResult Fold(ITimelineAnchors anchors, params TimelineAction[] actions)
    {
        TimelineBatch batch = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, actions);
        Track video = new(Guid.NewGuid(), TrackKind.Video, "V1", null, 64, false, true, false, false, null,
            [new MediaClip(Guid.NewGuid(), "picture", 0, 60, AssetA, 0)]);
        EditTimeline seed = new(Guid.NewGuid(), ProjectId, "d", Settings, [video], []);
        return new TimelineFold(new TimelinePrimitives(), anchors).Fold(seed, [batch]);
    }

    private static TimelineAction MuteAction() =>
        new(TimelineActionKind.SetDialogueMutes, TimelineLane.Sound, [], new Dictionary<string, string>(), "", "", nameof(ReelBolt.Shared.Data.Models.StepType.VideoCompile), Guid.NewGuid());


    [Fact]
    public void The_fold_lays_the_compiles_mute_spans_on_the_dialogue_track()
    {
        TimelineFoldResult folded = Fold(new MuteAnchors([new AnchorWindow(0.5, 1.0)]), MuteAction());

        Track dialogue = folded.Document.Tracks.Single(t => t.Name == "A1");
        dialogue.MutedSpans.Should().Equal(new MutedSpan(15, 30));
    }

    [Fact]
    public void A_fold_without_silence_mutes_lays_none()
    {
        TimelineFoldResult folded = Fold(new MuteAnchors(null), MuteAction());

        folded.Document.Tracks.Where(t => t.MutedSpans is { Count: > 0 }).Should().BeEmpty();
    }

    [Fact]
    public void Muted_spans_are_absent_from_json_when_unset()
    {
        string json = System.Text.Json.JsonSerializer.Serialize(Doc(), EditTimelineJson.Options);

        json.Should().NotContain("mutedSpans", "a document that does not mute is byte-identical to before the field");
    }

    [Fact]
    public void Muted_spans_round_trip_through_json()
    {
        string json = System.Text.Json.JsonSerializer.Serialize(Doc([new MutedSpan(15, 30)]), EditTimelineJson.Options);
        EditTimeline back = System.Text.Json.JsonSerializer.Deserialize<EditTimeline>(json, EditTimelineJson.Options)!;

        back.Tracks.Single().MutedSpans.Should().Equal(new MutedSpan(15, 30));
    }

    [Fact]
    public void The_read_side_keeps_the_compiles_mute_spans()
    {
        const string output = """{"silenceTrim":{"applied":true,"muteSpansPlanned":true,"muteSpans":[{"startSec":1.0,"endSec":1.5}]}}""";

        IReadOnlyList<AnchorWindow>? windows = RunTimelineSilenceMute.Read(output);

        windows.Should().Equal(new AnchorWindow(1.0, 1.5));
        RunTimelineSilenceMute.Read("""{"silenceTrim":{"applied":false,"muteSpansPlanned":true,"muteSpans":[]}}""").Should().BeEmpty();
        RunTimelineSilenceMute.Read("""{"silenceTrim":{"applied":false}}""").Should().BeNull();
    }

    [Theory]
    [InlineData("[1,2,3]")]
    [InlineData("""{"silenceTrim":42}""")]
    [InlineData("""{"silenceTrim":{"muteSpansPlanned":true,"muteSpans":"nope"}}""")]
    [InlineData("""{"silenceTrim":{"muteSpansPlanned":true,"muteSpans":[{"startSec":"x","endSec":1}]}}""")]
    [InlineData("{not json")]
    public void Malformed_stored_json_returns_null_rather_than_throwing(string output)
    {
        RunTimelineSilenceMute.Read(output).Should().BeNull();
        RunTimelineSilenceMute.IsMissing(output).Should().BeTrue();
    }

    [Fact]
    public void A_mute_compile_whose_spans_are_unavailable_is_refused_by_name()
    {
        const string muteConfig = """{"silenceTrim":{"mode":"Mute"}}""";
        const string cutConfig = """{"silenceTrim":{"mode":"Remove"}}""";
        const string oldOutput = """{"status":"completed"}""";
        const string plannedEmpty = """{"silenceTrim":{"applied":false,"muteSpansPlanned":true,"muteSpans":[]}}""";

        (string Code, string Message) refusal = RunTimelineSilenceMute.RefusalFor(muteConfig, oldOutput)!.Value;
        refusal.Code.Should().Be("RENDER_OUTPUT_OUTDATED");
        refusal.Message.Should().Contain("silence trimming");

        RunTimelineSilenceMute.RefusalFor(muteConfig, plannedEmpty).Should().BeNull("a Mute that planned nothing is legitimate");
        RunTimelineSilenceMute.RefusalFor(cutConfig, oldOutput).Should().BeNull("only a Mute compile needs the mute plan");
    }

    [Fact]
    public void A_beat_locked_mute_plan_is_legitimate_and_not_refused()
    {
        const string muteConfig = """{"silenceTrim":{"mode":"Mute"}}""";
        const string beatLocked = """{"silenceTrim":{"applied":false,"reason":"skipped_beat_locked","mode":"Mute","muteSpansPlanned":true,"muteSpans":[]}}""";

        RunTimelineSilenceMute.RefusalFor(muteConfig, beatLocked).Should().BeNull("a beat-locked Mute planned nothing, which is legitimate");
        RunTimelineSilenceMute.Read(beatLocked).Should().BeEmpty();
    }

    [Fact]
    public void A_document_with_ten_thousand_muted_spans_is_refused_at_validation()
    {
        IReadOnlyList<MutedSpan> spans = [.. Enumerable.Range(0, 10_000).Select(i => new MutedSpan(i * 2, i * 2 + 1))];
        string json = System.Text.Json.JsonSerializer.Serialize(
            new EditTimeline(Guid.NewGuid(), ProjectId, "d", Settings,
                [new Track(Guid.NewGuid(), TrackKind.Audio, "A1", null, 48, false, true, false, false, null, [], MutedSpans: spans)], []),
            EditTimelineJson.Options);
        EditTimeline document = System.Text.Json.JsonSerializer.Deserialize<EditTimeline>(json, EditTimelineJson.Options)!;

        ValidationResult result = EditTimelineValidator.Validate(document,
            new EditTimelineValidationContext(ProjectId, new Dictionary<AssetRef, long>(), new Dictionary<Guid, Guid>(), new Dictionary<Guid, Guid>()));

        result.IsValid.Should().BeFalse();
        result.Violations.Should().Contain(v => v.Path.Contains("mutedSpans") && v.Message.Contains("at most 4096"));
    }

    private static string MixGraph(Track track)
    {
        EditTimeline doc = new(Guid.NewGuid(), ProjectId, "d", Settings, [track], []);
        ResolvedRenderTarget target = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), Settings);
        IReadOnlyList<string> args = AudioMixBuilder.BuildMixArgs(SegmentPlanner.Plan(doc, null), target, Assets, "/scratch/mix.wav", 1, doc.Tracks, doc.Buses);
        return args[args.ToList().IndexOf("-filter_complex") + 1];
    }

    [Fact]
    public void A_muted_track_is_a_processed_bus_and_the_graph_silences_the_compiles_spans()
    {
        Track audio = new(Guid.NewGuid(), TrackKind.Audio, "A1", null, 48, false, true, false, false, null,
            [new MediaClip(Guid.NewGuid(), "sound", 0, 60, AssetA, 0)], MutedSpans: [new MutedSpan(15, 30)]);

        AudioMixBuilder.HasProcessing(audio).Should().BeTrue();
        MixGraph(audio).Should().Contain(":eval=frame").And.Contain("lt(t,");
    }

    [FfmpegFact]
    public async System.Threading.Tasks.Task A_muted_span_renders_as_silence_next_to_an_audible_one()
    {
        string source = Path.Combine(_work, "tone.mp4");
        Run("ffmpeg", ["-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=2:sample_rate=48000",
            "-f", "lavfi", "-i", "color=c=black:s=320x180:r=30",
            "-map", "0:a", "-map", "1:v", "-t", "2", "-c:a", "aac", "-c:v", "libx264", "-shortest", source]);

        Dictionary<AssetRef, LocalAsset> assets = new() { [AssetA] = new LocalAsset(source, "tone", new MediaProbeResult(2, 30, 1, 320, 180, "h264", "aac", 48000)) };
        Track audio = new(Guid.NewGuid(), TrackKind.Audio, "A1", null, 48, false, true, false, false, null,
            [new MediaClip(Guid.NewGuid(), "sound", 0, 60, AssetA, 0)], MutedSpans: [new MutedSpan(30, 45)]);
        EditTimeline doc = new(Guid.NewGuid(), ProjectId, "d", Settings, [audio], []);
        ResolvedRenderTarget target = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), Settings);
        string mix = Path.Combine(_work, "mix.wav");
        IReadOnlyList<string> args = AudioMixBuilder.BuildMixArgs(SegmentPlanner.Plan(doc, null), target, assets, mix, 1, doc.Tracks, doc.Buses);
        Run("ffmpeg", args);

        (short[] samples, int channels, int rate) = ReadWav(mix);
        rate.Should().Be(48000);
        double audible = Rms(samples, channels, rate, 0.2, 0.8);
        double muted = Rms(samples, channels, rate, 1.1, 1.4);

        audible.Should().BeGreaterThan(1000, "the tone plays outside the mute span");
        muted.Should().BeLessThan(50, "the compile's mute span silences the sound");
    }

    [FfmpegFact]
    public async System.Threading.Tasks.Task A_mute_run_renders_the_quiet_gap_as_silence_end_to_end()
    {
        const string DejaVu = "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf";
        string source = Path.Combine(_work, "tone.mp4");
        Run("ffmpeg", ["-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=2:sample_rate=48000",
            "-f", "lavfi", "-i", "color=c=black:s=320x180:r=30",
            "-map", "0:a", "-map", "1:v", "-t", "2", "-c:a", "aac", "-c:v", "libx264", "-shortest", source]);

        AssetRef asset = new(AssetRefKind.ProjectFile, Guid.NewGuid(), null);
        Dictionary<AssetRef, LocalAsset> assets = new() { [asset] = new LocalAsset(source, "tone", new MediaProbeResult(2, 30, 1, 320, 180, "h264", "aac", 48000)) };
        Track video = new(Guid.NewGuid(), TrackKind.Video, "V1", null, 64, false, true, false, false, null,
            [new MediaClip(Guid.NewGuid(), "picture", 0, 60, asset, 0)]);
        Track audio = new(Guid.NewGuid(), TrackKind.Audio, "A1", null, 48, false, true, false, false, null,
            [new MediaClip(Guid.NewGuid(), "sound", 0, 60, asset, 0)], MutedSpans: [new MutedSpan(30, 45)]);
        EditTimeline doc = new(Guid.NewGuid(), ProjectId, "d", Settings, [video, audio], []);

        string output = Path.Combine(_work, "out.mp4");
        FfmpegVideoToolRunner runner = new(new VideoEditingOptions { ScratchPath = Path.Combine(_work, "scratch"), MaxConcurrentJobs = 2, CompileTimeoutSeconds = 120 }, NullLogger<FfmpegVideoToolRunner>.Instance);
        TimelineRenderEnvironment env = new(runner, Path.Combine(_work, "s-" + Guid.NewGuid().ToString("N")), DejaVu, TimeSpan.FromMinutes(2), 2, NullRegionCache.Instance, ProjectId)
        {
            Clearance = StoredClearance.For(doc)
        };
        await new TimelineRenderer(NullLogger.Instance).RenderAsync(
            doc, new TimelineRenderStepConfig(doc.Id, Preset: TimelineRenderPreset.Master), assets, output, env, System.Threading.CancellationToken.None);

        byte[] pcm = RunBytes("ffmpeg", ["-v", "error", "-i", output, "-vn", "-f", "s16le", "-ac", "1", "-ar", "48000", "-"]);
        short[] samples = new short[pcm.Length / 2];
        Buffer.BlockCopy(pcm, 0, samples, 0, samples.Length * 2);
        double audible = MonoRms(samples, 48000, 0.2, 0.8);
        double muted = MonoRms(samples, 48000, 1.1, 1.4);

        audible.Should().BeGreaterThan(1000, "the tone plays outside the mute span");
        muted.Should().BeLessThan(50, "the render flattens and mixes the document, and the mute span is silent");
    }

    private static double MonoRms(short[] samples, int rate, double fromSec, double toSec)
    {
        int from = (int)(fromSec * rate), to = Math.Min(samples.Length, (int)(toSec * rate));
        double sum = 0;
        for (int i = from; i < to; i++) sum += (double)samples[i] * samples[i];
        return to <= from ? 0 : Math.Sqrt(sum / (to - from));
    }

    private static byte[] RunBytes(string tool, IEnumerable<string> args)
    {
        System.Diagnostics.ProcessStartInfo info = new(tool) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using System.Diagnostics.Process process = System.Diagnostics.Process.Start(info)!;
        using MemoryStream stdout = new();
        System.Threading.Tasks.Task copy = process.StandardOutput.BaseStream.CopyToAsync(stdout);
        string stderr = process.StandardError.ReadToEnd();
        copy.Wait(120_000);
        process.WaitForExit(120_000);
        process.ExitCode.Should().Be(0, $"{tool} failed: {stderr}");
        return stdout.ToArray();
    }

    private static double Rms(short[] samples, int channels, int rate, double fromSec, double toSec)
    {
        int from = (int)(fromSec * rate) * channels, to = (int)(toSec * rate) * channels;
        double sum = 0;
        int count = 0;
        for (int i = from; i < to && i < samples.Length; i += channels)
        {
            double v = samples[i];
            sum += v * v;
            count++;
        }

        return count == 0 ? 0 : Math.Sqrt(sum / count);
    }

    private static (short[] Samples, int Channels, int Rate) ReadWav(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        int channels = BitConverter.ToInt16(bytes, 22);
        int rate = BitConverter.ToInt32(bytes, 24);
        int at = 12;
        while (at + 8 <= bytes.Length)
        {
            string id = System.Text.Encoding.ASCII.GetString(bytes, at, 4);
            int size = BitConverter.ToInt32(bytes, at + 4);
            if (id == "data")
            {
                short[] samples = new short[size / 2];
                Buffer.BlockCopy(bytes, at + 8, samples, 0, samples.Length * 2);
                return (samples, channels, rate);
            }

            at += 8 + size + (size & 1);
        }

        throw new InvalidOperationException("No data chunk in the mix WAV.");
    }

    private static void Run(string tool, IEnumerable<string> args)
    {
        System.Diagnostics.ProcessStartInfo info = new(tool) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using System.Diagnostics.Process process = System.Diagnostics.Process.Start(info)!;
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit(120_000);
        process.ExitCode.Should().Be(0, $"{tool} failed: {stderr}");
    }

    [Fact]
    public void The_mix_family_emits_the_dialogue_mute_action_when_the_anchors_keep_mute_spans()
    {
        RunTimelineStepConfig config = System.Text.Json.JsonSerializer.Deserialize<RunTimelineStepConfig>("{}", ReelBolt.Shared.Editing.StoredCompileConfigReader.ConfigJson)!;

        TranslationResult translated = AudioParityTranslator.Translate(new TranslatorAuthor(Guid.NewGuid()), config, null, new MuteAnchors([new AnchorWindow(1.0, 1.5)]));
        TranslationResult none = AudioParityTranslator.Translate(new TranslatorAuthor(Guid.NewGuid()), config, null, new MuteAnchors(null));

        translated.Actions.Select(a => a.Kind).Should().Contain(TimelineActionKind.SetDialogueMutes);
        none.Actions.Select(a => a.Kind).Should().NotContain(TimelineActionKind.SetDialogueMutes);
    }
}

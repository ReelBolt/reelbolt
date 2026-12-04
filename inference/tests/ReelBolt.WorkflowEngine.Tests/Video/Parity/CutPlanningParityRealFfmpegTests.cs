#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.Video.Parity.SeamParityRealFfmpegTests;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The cut-planning settings of the compile, one family per test, against the timeline of the same run with real ffmpeg. Each member is set away from
/// its own default in the compile's config (checked through <see cref="VideoCompileParityInventory.MembersSet"/>); the compile's film is one run with the
/// setting, the timeline is the fold of a second run of the same config, rendered by the timeline renderer. The kept stretches are the compile's own EDL
/// segments read back from the fold's footage clips, and the film is compared at sampled times within the seam tests' own limits (the two-compile
/// baseline: two runs of one config on this source differ by at most these). The film's length is the picture's own stream length: on this ffmpeg build
/// the compile's single-pass <c>aselect</c> does not trim audio, so the compile's container can carry source audio past its last picture; that trailing
/// audio is not part of the film compared here.
/// </summary>
public class CutPlanningParityRealFfmpegTests : IDisposable
{
    private static readonly Guid ProjectId = Guid.Parse("44444444-4444-4444-8444-444444444444");
    private const string AnalysisArtifactPath = "projects/p/agentFiles/video-analysis/e/step-1-analysis.json";
    private const double Seconds = 6;
    private const int Width = 320, Height = 180;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private readonly string _work = Path.Combine(Path.GetTempPath(), "cut-planning-parity-" + Guid.NewGuid().ToString("N"));

    public CutPlanningParityRealFfmpegTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string SourceKey() => $"projects/{ProjectId}/userFiles/{ChannelLayoutParityRealFfmpegTests.SourceFile:D}.mp4";

    private string Source()
    {
        string source = Path.Combine(_work, "source.mp4");
        if (File.Exists(source)) return source;
        string[] colours = ["0xd02020", "0x20d020", "0x2030d0"];
        List<string> args = [];
        foreach (string c in colours) args.AddRange(["-f", "lavfi", "-i", $"color=c={c}:s={Width}x{Height}:r=30:d=2"]);
        foreach (int hz in new[] { 330, 660, 990 }) args.AddRange(["-f", "lavfi", "-i", $"sine=frequency={hz}:sample_rate=48000:duration=2"]);
        args.AddRange(["-filter_complex", "[0:v][1:v][2:v]concat=n=3:v=1:a=0[v];[3:a][4:a][5:a]concat=n=3:v=0:a=1,aformat=channel_layouts=stereo[a]",
            "-map", "[v]", "-map", "[a]", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-g", "15", "-c:a", "aac", "-b:a", "192k", "-y", source]);
        MediaOverlayParityRealFfmpegTests.Ffmpeg(args.ToArray());
        return source;
    }

    private string Music()
    {
        string music = Path.Combine(_work, "music.wav");
        if (File.Exists(music)) return music;
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", "sine=frequency=880:sample_rate=48000:duration=10,volume=0.25,pan=stereo|c0=c0|c1=0.6*c0", "-c:a", "pcm_s16le", "-y", music]);
        return music;
    }

    private static VideoAnalysisShot[] Shots(bool shortMiddle = false) => shortMiddle
        ? [new("s0", 0.0, 2.0), new("s1", 2.5, 2.8), new("s2", 3.3, 6.0)]
        : [new("s0", 0.0, 2.0), new("s1", 2.5, 4.0), new("s2", 4.5, 6.0)];

    private static VideoAnalysisArtifact Artifact(
        VideoAnalysisShot[] shots, Guid musicId = default, bool musicBeats = false) => new(
        Version: 2,
        Media: new VideoAnalysisMedia(Seconds, 30, 1, Width, Height),
        Shots: shots,
        SilenceSpans: [],
        Segments: [],
        Words: [],
        OfferedIds: [.. shots.Select(s => s.Id)],
        Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
        Sources: [new VideoAnalysisSourceInfo(0, SourceKey(), new VideoAnalysisMedia(Seconds, 30, 1, Width, Height), ProjectFileId: ChannelLayoutParityRealFfmpegTests.SourceFile)],
        Music: musicBeats && musicId != Guid.Empty ? new VideoAnalysisMusicTrack(musicId, "music.wav", new VideoAnalysisMusicBeat(120, 0.5, 2.0, 0, 0, 10, null, null, 1, "medium")) : null);

    private static string DecisionJson(string[] keeps, string? order = null, string[]? transitions = null)
    {
        var json = new JsonObject
        {
            ["keep"] = new JsonArray([.. keeps.Select((id, i) => (JsonNode)new JsonObject
            {
                ["fromId"] = id,
                ["toId"] = id,
                ["reason"] = "keep",
                ["transition"] = transitions is { Length: > 0 } ? transitions[Math.Min(i, transitions.Length - 1)] : ""
            })]),
            ["editRationale"] = "test",
            ["suggestedTitle"] = "Test"
        };
        if (order is not null) json["order"] = order;
        return json.ToJsonString();
    }

    private sealed record Compiled(string Film, EditTimeline? Document, string Edl, JsonObject Output);

    private async Task<Compiled> CompileAsync(
        VideoCompileStepConfig config, string[] keeps, VideoAnalysisShot[] shots, string? order = null,
        string[]? transitions = null, Guid musicId = default, bool musicBeats = false,
        IReadOnlyList<StepOutputHistoryEntry>? extraHistory = null, WorkflowStep[]? extraSteps = null)
    {
        VideoCompileStepExecutor.ResetDrawtextAvailabilityCacheForTests();
        VideoCompileStepExecutor.ResetAmixNormalizeCacheForTests();
        ScreenInsertResolver.ResetPerspectiveAvailabilityCacheForTests();
        VideoCompileStepExecutor.ResetColorGradeFiltersCacheForTests();
        VideoCompileStepExecutor.ResetXfadeAvailabilityCacheForTests();

        IOptions<VideoEditingOptions> options = Options.Create(new VideoEditingOptions
        {
            ScratchPath = Path.Combine(_work, "scratch-" + Guid.NewGuid().ToString("N")),
            MaxConcurrentJobs = 1,
            AnalyzeTimeoutSeconds = 120,
            CompileTimeoutSeconds = 300
        });
        FfmpegVideoToolRunner real = new(options, NullLogger<FfmpegVideoToolRunner>.Instance);
        string preserved = Path.Combine(_work, "preserved-" + Guid.NewGuid().ToString("N"));
        PreservingRunner runner = new(real, preserved, Path.GetFileName(config.OutputFileName));

        string artifactJson = JsonSerializer.Serialize(Artifact(shots, musicId, musicBeats), JsonOptions);
        string decisionJson = DecisionJson(keeps, order, transitions);
        string source = Source();
        string sourceKey = SourceKey();
        string musicKey = musicId == Guid.Empty ? "" : $"projects/{ProjectId}/userFiles/{musicId:D}.wav";
        string music = musicId == Guid.Empty ? "" : Music();

        Mock<IProjectFileWorkspace> files = new();
        List<ProjectWorkspaceFile> listed = musicId == Guid.Empty ? []
            : [new ProjectWorkspaceFile(musicId, ProjectId, "music.wav", null, "userFiles", musicKey, "audio/wav", new FileInfo(music).Length, DateTime.UnixEpoch, null)];
        files.Setup(w => w.ListFilesAsync(ProjectId, It.IsAny<CancellationToken>())).ReturnsAsync(listed);
        string edl = "";
        string published = Path.Combine(_work, "published-" + Guid.NewGuid().ToString("N") + ".mp4");
        files.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, key, destination, _) =>
            {
                if (key == AnalysisArtifactPath) File.WriteAllText(destination, artifactJson);
                else if (musicId != Guid.Empty && key == musicKey) File.Copy(music, destination, overwrite: true);
                else File.Copy(source, destination, overwrite: true);
                return Task.CompletedTask;
            });
        files.Setup(w => w.UploadArtifactAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .Callback<Guid, string, string, string, CancellationToken, string>((_, path, fileName, _, _, _) =>
            {
                if (path.EndsWith("edl.json", StringComparison.Ordinal)) edl = File.ReadAllText(path);
                if (fileName.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) && File.Exists(path)) File.Copy(path, published, overwrite: true);
            })
            .ReturnsAsync((Guid pid, string _, string fileName, string _, CancellationToken _, string category) => $"projects/{pid}/{category}/{fileName}");

        FfprobeMediaProbe probe = new(real, options, NullLogger<FfprobeMediaProbe>.Instance);
        WorkflowStep compileStep = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 3,
            StepType = StepType.VideoCompile,
            VideoCompileConfigJson = JsonSerializer.Serialize(config, JsonOptions)
        };
        WorkflowStep analyze = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 1,
            StepType = StepType.VideoAnalyze,
            VideoAnalyzeConfigJson = JsonSerializer.Serialize(new VideoAnalyzeStepConfig(Version: 1, Source: new VideoSourceRef(VideoSourceKind.PreviousStepOutput)), JsonOptions)
        };
        WorkflowStep render = new() { Id = Guid.NewGuid(), StepOrder = 9, StepType = StepType.TimelineRender, TimelineRenderConfigJson = $"{{\"{RunTimelineConfigKeys.UseRunTimeline}\":true}}" };

        ShadowAnchorsRegistry registry = new();
        ChannelLayoutParityRealFfmpegTests.FoldingWriter writer = new(registry);
        Mock<IServiceProvider> provider = new();
        provider.Setup(p => p.GetService(typeof(IRunTimelineWriter))).Returns(writer);
        provider.Setup(p => p.GetService(typeof(ShadowAnchorsRegistry))).Returns(registry);
        Mock<IServiceScope> scope = new();
        scope.Setup(x => x.ServiceProvider).Returns(provider.Object);
        Mock<IServiceScopeFactory> factory = new();
        factory.Setup(f => f.CreateScope()).Returns(scope.Object);

        VideoCompileStepExecutor executor = new(runner, probe, files.Object, factory.Object, options, NullLogger<VideoCompileStepExecutor>.Instance);
        StepExecutionResult result = await executor.ExecuteAsync(new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = ProjectId },
            Step = compileStep,
            AllSteps = [analyze, compileStep, render, .. extraSteps ?? []],
            AccumulatedOutput = decisionJson,
            StepOutputHistory =
            [
                new StepOutputHistoryEntry(1, "Analyze", "{}", OutputStorageKey: null, ArtifactStorageKey: AnalysisArtifactPath),
                new StepOutputHistoryEntry(2, "StoryEditor", decisionJson),
                .. extraHistory ?? []
            ],
            CurrentStepIndex = 2,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        });
        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        if (config.ShadowTimeline)
            writer.Folded.Should().NotBeNull("the shadow of the compile committed its run timeline");
        JsonObject output = JsonNode.Parse(result.Output)!.AsObject();
        string film = File.Exists(published) ? published : Path.Combine(preserved, "last.mp4");
        return new Compiled(film, writer.Folded, edl, output);
    }

    private async Task<(Compiled Compile, Compiled Shadow, string Timeline)> BothAsync(
        VideoCompileStepConfig config, string[] keeps, VideoAnalysisShot[] shots, string? order = null,
        string[]? transitions = null, Guid musicId = default, bool musicBeats = false,
        IReadOnlyList<StepOutputHistoryEntry>? extraHistory = null, WorkflowStep[]? extraSteps = null)
    {
        Compiled compile = await CompileAsync(config, keeps, shots, order, transitions, musicId, musicBeats, extraHistory, extraSteps);
        VideoCompileStepConfig shadow = config with { ShadowOnly = true, ShadowTimeline = true };
        Compiled plan = await CompileAsync(shadow, keeps, shots, order, transitions, musicId, musicBeats, extraHistory, extraSteps);
        Dictionary<AssetRef, LocalAsset> assets = [];
        if (musicId != Guid.Empty)
            assets[new AssetRef(AssetRefKind.ProjectFile, musicId, null)] = new LocalAsset(Music(), "music|1", new MediaProbeResult(10, 30, 1, 0, 0, null, "pcm_s16le", 48000));
        string film = await ChannelLayoutParityRealFfmpegTests.RenderAsync(_work, Source(), plan.Document!, plan.Output.ToJsonString(), 2, extraAssets: assets);
        return (compile, plan, film);
    }

    private static double[] Times() => [0.25, 1.25, 1.9, 2.1, 2.75, 3.5, 4.5, 5.5];

    private static void StretchesMatch(string edl, EditTimeline document, double maxOverlapSec)
    {
        JsonArray segments = JsonNode.Parse(edl)!["segments"]!.AsArray();
        MediaClip[] clips = [.. document.Tracks.Where(t => t.Kind == TrackKind.Video).SelectMany(t => t.Items.OfType<MediaClip>()).OrderBy(c => c.RecordIn)];
        clips.Should().HaveCount(segments.Count, "one footage clip per kept stretch");
        for (int i = 0; i < segments.Count; i++)
        {
            double start = segments[i]!["snappedStartSec"]!.GetValue<double>();
            double end = segments[i]!["snappedEndSec"]!.GetValue<double>();
            long startFrame = (long)Math.Round(start * 30);
            long endFrame = (long)Math.Round(end * 30);
            (clips[i].SourceIn + (clips[i].RecordOut - clips[i].RecordIn)).Should().Be(endFrame, $"stretch {i} ends where the compile's does");
            clips[i].SourceIn.Should().BeInRange(startFrame - (long)Math.Ceiling(maxOverlapSec * 30), startFrame + 1, $"stretch {i} starts where the compile's does");
        }
    }

    private static double VideoSeconds(string file)
    {
        System.Diagnostics.ProcessStartInfo psi = new("ffprobe") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=duration", "-of", "default=nw=1:nk=1", file }) psi.ArgumentList.Add(a);
        using System.Diagnostics.Process p = System.Diagnostics.Process.Start(psi)!;
        string output = p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        return double.Parse(output.Trim(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void FilmMatches(Compiled compile, string timeline, double[] times, bool compareSound)
    {
        double compileSeconds = VideoSeconds(compile.Film), timelineSeconds = VideoSeconds(timeline);
        double limit = Math.Min(compileSeconds, timelineSeconds);
        double[] soundTimes = [.. times.Where(t => t < limit - 0.1)];
        double[][] compilePicture = [.. times.Select(t => Mean(compile.Film, t))];
        double[][] timelinePicture = [.. times.Select(t => Mean(timeline, t))];
        double[] compileSound = [.. soundTimes.Select(t => Level(compile.Film, Math.Max(0, t - 0.04), t + 0.04))];
        double[] timelineSound = [.. soundTimes.Select(t => Level(timeline, Math.Max(0, t - 0.04), t + 0.04))];
        (double picture, double sound, double length) = Gap(new Seen(compilePicture, compileSound, compileSeconds), new Seen(timelinePicture, timelineSound, timelineSeconds));
        picture.Should().BeLessThan(PictureLimit, $"the picture, measured gap {picture:0.0}");
        length.Should().BeLessThan(LengthLimit, $"the picture is as long as the compile's, {compileSeconds:0.000} s against {timelineSeconds:0.000} s");
        if (compareSound)
            sound.Should().BeLessThan(SoundLimit, $"the sound, measured gap {sound:0.0} dB");
    }

    private static VideoCompileStepConfig Base(ExtractInputRef? decision = null) => new VideoCompileStepConfig(
        Version: 1,
        Decision: decision ?? new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2),
        AnalysisStepOrder: 1) with
    {
        Mode = VideoCompileMode.Reencode,
        RegisterProjectFile = false,
        PrePaddingMs = 0,
        PostPaddingMs = 0
    };

    private static readonly Guid MusicId = Guid.Parse("cccccccc-cccc-4ccc-8ccc-cccccccccccc");

    public sealed record Case(
        string Member, VideoCompileStepConfig Config, string[] Keeps, VideoAnalysisShot[] Shots,
        string? Order = null, string[]? Transitions = null, Guid MusicId = default, bool MusicBeats = false,
        IReadOnlyList<StepOutputHistoryEntry>? ExtraHistory = null, WorkflowStep[]? ExtraSteps = null,
        double MaxOverlapSec = 0, bool CompareSound = true);

    private async Task RunAsync(Case c)
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        VideoCompileParityInventory.MembersSet(c.Config).Should().Contain(c.Member, $"{c.Member} must be set away from its default");
        (Compiled compile, Compiled plan, string timeline) = await BothAsync(c.Config, c.Keeps, c.Shots, c.Order, c.Transitions, c.MusicId, c.MusicBeats, c.ExtraHistory, c.ExtraSteps);
        StretchesMatch(compile.Edl, plan.Document!, c.MaxOverlapSec);
        FilmMatches(compile, timeline, Times(), c.CompareSound);
    }

    public static IEnumerable<object[]> LengthTargeting() =>
    [
        [new Case("TargetDurationSec", Base() with { TargetDurationSec = 4 }, ["s0", "s1", "s2"], Shots())],
        [new Case("TargetDurationMode", Base() with { TargetDurationSec = 4, TargetDurationMode = TargetDurationMode.WholeShots }, ["s0", "s1", "s2"], Shots())],
        [new Case("KeepWholeSources", Base() with { KeepWholeSources = true }, ["s0"], Shots())],
        [new Case("MinSegmentMs", Base() with { MinSegmentMs = 1000 }, ["s0", "s1", "s2"], Shots(shortMiddle: true))],
        [new Case("MaxSegments", Base() with { MaxSegments = 2 }, ["s0", "s1", "s2"], Shots())],
        [new Case("SnapCutsToSpeech", Base() with { SnapCutsToSpeech = false }, ["s0", "s1", "s2"], Shots())],
    ];

    [Theory]
    [MemberData(nameof(LengthTargeting))]
    public Task A_length_targeting_setting_keeps_the_timeline_on_the_compiles_stretches_and_film(Case c) => RunAsync(c);

    public static IEnumerable<object[]> Ordering() =>
    [
        [new Case("KeepOrder", Base() with { KeepOrder = VideoKeepOrder.AsListed }, ["s2", "s1", "s0"], Shots(), Order: VideoDecisionOrder.AsListed)],
        [new Case("AllowEditorOrder", Base() with { AllowEditorOrder = true }, ["s2", "s1", "s0"], Shots(), Order: VideoDecisionOrder.AsListed)],
        [new Case("ReorderPermitted", Base() with { AllowEditorOrder = true }, ["s2", "s0", "s1"], Shots())],
    ];

    [Theory]
    [MemberData(nameof(Ordering))]
    public Task An_ordering_setting_keeps_the_timeline_on_the_compiles_stretches_and_film(Case c) => RunAsync(c);

    public static IEnumerable<object[]> BeatSync() =>
    [
        [new Case("BeatSync", Base() with { BeatSync = VideoBeatSync.Beat, EnableMusic = true, MusicTrackProjectFileId = MusicId },
            ["s0", "s1", "s2"], Shots(), MusicId: MusicId, MusicBeats: true, CompareSound: false)],
    ];

    [Theory]
    [MemberData(nameof(BeatSync))]
    public Task A_beat_sync_setting_keeps_the_timeline_on_the_compiles_stretches_and_film(Case c) => RunAsync(c);

    public static IEnumerable<object[]> Takes() =>
    [
        [new Case("TakeSelection", Base() with { TakeSelection = new ExtractInputRef(ExtractInputSource.Step, StepOrder: 5) },
            ["s0", "s1", "s2"], Shots(),
            ExtraHistory: [new StepOutputHistoryEntry(5, "DailiesRoom", """{"selected":[{"shotId":"s0","takeId":"t0"}],"planRationale":"x"}""")],
            ExtraSteps: [new WorkflowStep { Id = Guid.NewGuid(), StepOrder = 5, StepType = StepType.DailiesRoom }])],
    ];

    [Theory]
    [MemberData(nameof(Takes))]
    public Task A_take_selection_setting_keeps_the_timeline_on_the_compiles_stretches_and_film(Case c) => RunAsync(c);

    public static IEnumerable<object[]> Snapping() =>
    [
        [new Case("AllowKeyframeSnapping", Base() with { AllowKeyframeSnapping = true }, ["s0", "s1", "s2"], Shots())],
        [new Case("SectionBreakGapMs", Base() with { SectionBreakGapMs = 1000, TransitionPolicy = VideoTransitionPolicy.Auto }, ["s0", "s2"], Shots(), MaxOverlapSec: 1.2)],
    ];

    [Theory]
    [MemberData(nameof(Snapping))]
    public Task A_snapping_setting_keeps_the_timeline_on_the_compiles_stretches_and_film(Case c) => RunAsync(c);

    public static IEnumerable<object[]> Seams() =>
    [
        [new Case("MaxSeamBridgeMs", Base() with { MaxSeamBridgeMs = 1000 }, ["s0", "s1", "s2"], Shots())],
    ];

    [Theory]
    [MemberData(nameof(Seams))]
    public Task A_seam_setting_keeps_the_timeline_on_the_compiles_stretches_and_film(Case c) => RunAsync(c);

    public static IEnumerable<object[]> Paddings() =>
    [
        [new Case("PrePaddingMs", Base() with { PrePaddingMs = 250 }, ["s0", "s1", "s2"], Shots(), MaxOverlapSec: 0.25)],
        [new Case("PostPaddingMs", Base() with { PostPaddingMs = 300 }, ["s0", "s1", "s2"], Shots(), MaxOverlapSec: 0.3)],
        [new Case("Expect", Base() with { Expect = new VideoCompileExpectation(MinRetainedRatio: 0.1) }, ["s0", "s1", "s2"], Shots())],
    ];

    [Theory]
    [MemberData(nameof(Paddings))]
    public Task A_padding_setting_keeps_the_timeline_on_the_compiles_stretches_and_film(Case c) => RunAsync(c);

    public static IEnumerable<object[]> AnalysisWiring() =>
    [
        [new Case("Version", Base() with { Version = 1 }, ["s0", "s1", "s2"], Shots())],
        [new Case("Decision", Base(new ExtractInputRef(ExtractInputSource.Previous)), ["s0", "s1", "s2"], Shots())],
        [new Case("AnalysisStepOrder", Base() with { AnalysisStepOrder = 1 }, ["s0", "s1", "s2"], Shots())],
        [new Case("Mode", Base() with { Mode = VideoCompileMode.StreamCopy, AllowKeyframeSnapping = true }, ["s0", "s1", "s2"], Shots())],
    ];

    [Theory]
    [MemberData(nameof(AnalysisWiring))]
    public Task An_analysis_wiring_setting_keeps_the_timeline_on_the_compiles_stretches_and_film(Case c) => RunAsync(c);

    public static IEnumerable<object[]> Grade() =>
    [
        [new Case("EnableColorGrade", Base() with
            {
                EnableColorGrade = true,
                ColorGradePlan = new ExtractInputRef(ExtractInputSource.Step, StepOrder: 4)
            },
            ["s0", "s1", "s2"], Shots(),
            ExtraHistory:
            [
                new StepOutputHistoryEntry(4, "Colorist",
                    """{"look":"Filmic","strength":"Strong","shadowTone":"Lifted","highlightTone":"Softened","reason":"test","planRationale":"test"}""")
            ],
            ExtraSteps: [new WorkflowStep { Id = Guid.NewGuid(), StepOrder = 4, StepType = StepType.ColorGradeRoom }])],
    ];

    [Theory]
    [MemberData(nameof(Grade))]
    public Task A_colour_grade_plan_makes_the_timeline_film_match_the_compiles_grade(Case c) => RunAsync(c);

    [Fact]
    public async Task Two_compiles_of_the_same_input_are_within_the_limits_every_family_above_uses()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        Compiled one = await CompileAsync(Base(), ["s0", "s1", "s2"], Shots());
        Compiled two = await CompileAsync(Base(), ["s0", "s1", "s2"], Shots());
        Seen a = Look(one.Film, Times()), b = Look(two.Film, Times());
        (double picture, double sound, double length) = Gap(a, b);
        picture.Should().BeLessThan(PictureLimit, $"two compiles of one input differ by {picture:0.0} in the picture");
        sound.Should().BeLessThan(SoundLimit, $"two compiles of one input differ by {sound:0.0} dB");
        length.Should().BeLessThan(LengthLimit);
    }

    [Fact]
    public async Task Dropping_the_compiles_resolved_spans_changes_the_stretches_the_timeline_lays()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        Case c = new("MaxSegments", Base() with { MaxSegments = 2, ShadowOnly = true, ShadowTimeline = true }, ["s0", "s1", "s2"], Shots());
        Compiled plan = await CompileAsync(c.Config, c.Keeps, c.Shots);
        MediaClip[] withSpans = [.. plan.Document!.Tracks.Where(t => t.Kind == TrackKind.Video).SelectMany(t => t.Items.OfType<MediaClip>())];

        ShadowTimelineTarget target = new(Guid.NewGuid(), ProjectId, Guid.NewGuid(), Guid.NewGuid());
        FootageAnchors anchors = new(Artifact(c.Shots));
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null, TimelineBatchMode.Replace, 0, 1, 1, 0,
            [.. c.Keeps.Select(id => new TimelineAction(TimelineActionKind.KeepSpans, TimelineLane.Cut, [id, id], new Dictionary<string, string>(), "", "test", "agent", target.StepId))]);
        TimelineFoldResult fold = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings), [batch]);
        MediaClip[] without = [.. fold.Document.Tracks.Where(t => t.Kind == TrackKind.Video).SelectMany(t => t.Items.OfType<MediaClip>())];

        withSpans.Sum(x => x.RecordOut - x.RecordIn).Should().NotBe(without.Sum(x => x.RecordOut - x.RecordIn),
            "the compile's kept spans are what makes the timeline the same length as the compile");
    }

    private sealed class PreservingRunner(IVideoToolRunner inner, string directory, string expectedName) : IVideoToolRunner
    {
        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, VideoToolPriority priority) => RunFfmpegAsync(args, timeout, ct);
        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine, VideoToolPriority priority) => RunFfmpegAsync(args, timeout, ct, onStdOutLine);
        public Task<VideoToolResult> RunFfprobeAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, VideoToolPriority priority) => RunFfprobeAsync(args, timeout, ct);

        public async Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
        {
            VideoToolResult result = await inner.RunFfmpegAsync(args, timeout, ct);
            Preserve(args, result);
            return result;
        }

        public async Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine)
        {
            VideoToolResult result = await inner.RunFfmpegAsync(args, timeout, ct, onStdOutLine);
            Preserve(args, result);
            return result;
        }

        private void Preserve(IReadOnlyList<string> args, VideoToolResult result)
        {
            if (!result.Succeeded || args.Count == 0) return;
            string produced = args[^1];
            if (!string.Equals(Path.GetFileName(produced), expectedName, StringComparison.OrdinalIgnoreCase) || !File.Exists(produced)) return;
            Directory.CreateDirectory(directory);
            File.Copy(produced, Path.Combine(directory, "last.mp4"), overwrite: true);
        }

        public Task<VideoToolResult> RunFfprobeAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) => inner.RunFfprobeAsync(args, timeout, ct);
        public Task<VideoToolResult> RunFfmpegAsync(IMediaWorkspace workspace, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) => workspace.RunFfmpegAsync(args, timeout, ct);
        public Task<VideoToolResult> RunFfmpegAsync(IMediaWorkspace workspace, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine) =>
            workspace.RunFfmpegAsync(args, timeout, ct, onStdOutLine);
    }
}

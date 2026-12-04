#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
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
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using ReelBolt.WorkflowEngine.Services.Voiceover;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The delivered channel layout, integrated loudness and true peak of a real VideoCompile against the timeline render of the same film, for
/// sources that are mono, stereo, dual-mono (two identical channels) and 5.1, with and without the final loudness pass. Sources are built
/// from lavfi generators only.
/// </summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class ChannelLayoutParityRealFfmpegTests
{
    private const double Seconds = 6;
    private const int Width = 320;
    private const int Height = 180;
    private static readonly Guid ProjectId = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private const string AnalysisArtifactPath = "projects/p/agentFiles/video-analysis/e/step-1-analysis.json";

    internal sealed record Delivered(int Channels, string Layout, double Lufs, double TruePeak);

    internal static string AudioSource(string kind) => kind switch
    {
        "mono" => "sine=frequency=300:sample_rate=48000:duration=6,volume=0.25,aformat=channel_layouts=mono",
        "stereo" => "sine=frequency=300:sample_rate=48000:duration=6,volume=0.25,pan=stereo|c0=c0|c1=0.5*c0",
        "dualmono" => "sine=frequency=300:sample_rate=48000:duration=6,volume=0.25,pan=stereo|c0=c0|c1=c0",
        "surround" => "sine=frequency=300:sample_rate=48000:duration=6,volume=0.25,pan=5.1|FL=c0|FR=0.5*c0|FC=0.7*c0|LFE=0*c0|BL=0.3*c0|BR=0.3*c0",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static void MakeSource(string path, string kind)
    {
        MediaOverlayParityRealFfmpegTests.Ffmpeg(
        [
            "-f", "lavfi", "-i", $"color=c=0xc03020:s={Width}x{Height}:r=30:d={Seconds.ToString(CultureInfo.InvariantCulture)}",
            "-f", "lavfi", "-i", AudioSource(kind),
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-g", "15", "-c:a", "aac", "-b:a", "256k", "-shortest", "-y", path
        ]);
    }

    private static JsonSerializerOptions JsonOptions() => new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    internal static Delivered Probe(string file)
    {
        string layout = Run("ffprobe", ["-v", "error", "-select_streams", "a:0", "-show_entries", "stream=channels,channel_layout", "-of", "csv=p=0", file]).Trim();
        string[] parts = layout.Split(',');
        string err = Run("ffmpeg", ["-hide_banner", "-nostdin", "-i", file, "-vn", "-af", "loudnorm=print_format=json", "-f", "null", "-"], stderr: true);
        ReelBolt.WorkflowEngine.Services.Video.TimelineRender.LoudnessMeasurement m = AudioMixBuilder.ParseLoudnorm(err)!;
        return new Delivered(int.Parse(parts[0], CultureInfo.InvariantCulture), parts.Length > 1 ? parts[1] : "", m.InputIntegratedLufs, m.InputTruePeakDbtp);
    }

    private static string Run(string exe, IEnumerable<string> args, bool stderr = false)
    {
        System.Diagnostics.ProcessStartInfo psi = new(exe) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using System.Diagnostics.Process p = System.Diagnostics.Process.Start(psi)!;
        string o = p.StandardOutput.ReadToEnd();
        string e = p.StandardError.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.Should().Be(0, e);
        return stderr ? e : o;
    }

    internal static string LastLoudnessNode = "";
    internal static string LastOutput = "";
    internal static StepExecutionResult? LastResult;

    internal static async Task<string> CompileAsync(string work, string source, ProgramLoudness target, string? music = null, FoldingWriter? writer = null, int? audioChannels = null,
        IReadOnlyList<VideoAnalysisShot>? shots = null, string[]? keepIds = null, Func<VideoCompileStepConfig, VideoCompileStepConfig>? configure = null, string[]? transitions = null,
        IReadOnlyList<(Guid Id, string Name, string Mime, string Path)>? extraFiles = null, bool expectCompleted = true, IReadOnlyList<VideoAnalysisRenderEvent>? events = null, string? voiceoverOutput = null)
    {
        VideoCompileStepExecutor.ResetDrawtextAvailabilityCacheForTests();
        VideoCompileStepExecutor.ResetAmixNormalizeCacheForTests();
        ScreenInsertResolver.ResetPerspectiveAvailabilityCacheForTests();
        VideoCompileStepExecutor.ResetColorGradeFiltersCacheForTests();

        IOptions<VideoEditingOptions> options = Options.Create(new VideoEditingOptions
        {
            ScratchPath = Path.Combine(work, "scratch"),
            MaxConcurrentJobs = 1,
            AnalyzeTimeoutSeconds = 120,
            CompileTimeoutSeconds = 300
        });
        FfmpegVideoToolRunner real = new(options, NullLogger<FfmpegVideoToolRunner>.Instance);
        string preserved = Path.Combine(work, "preserved-" + Guid.NewGuid().ToString("N"));
        PreservingRunner recorder = new(real, preserved);

        VideoAnalysisMedia artifactMedia = new(Seconds, 30, 1, Width, Height, "h264", "aac", AudioChannels: audioChannels);
        VideoAnalysisArtifact artifact = new(
            Version: 1, Media: artifactMedia, Shots: shots ?? [new VideoAnalysisShot("s0", 0.0, Seconds)],
            SilenceSpans: [], Segments: [], Words: [], OfferedIds: [.. (shots ?? [new VideoAnalysisShot("s0", 0.0, Seconds)]).Select(x => x.Id)], Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Placements: null, OfferedPlacementIds: null)
        {
            Events = events,
            OfferedEventIds = events?.Select(e => e.Id).ToList(),
            Sources = writer is null ? null : [new VideoAnalysisSourceInfo(0, $"projects/{ProjectId}/userFiles/{SourceFile:D}.mp4", artifactMedia, ProjectFileId: SourceFile)]
        };
        string artifactJson = JsonSerializer.Serialize(artifact, JsonOptions());
        string decisionJson = JsonSerializer.Serialize(
            new { keep = (keepIds ?? ["s0"]).Select((id, i) => new { fromId = id, toId = id, reason = "keep", transition = transitions?[i] ?? "", transitionSpeed = transitions is null ? "" : "Smooth" }).ToArray(), editRationale = "test", suggestedTitle = "Test" },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Mock<IProjectFileWorkspace> files = new();
        Guid musicId = Guid.NewGuid();
        string musicKey = $"projects/{ProjectId}/userFiles/{musicId:D}.wav";
        List<ProjectWorkspaceFile> listed = music is null ? [] :
            [new ProjectWorkspaceFile(musicId, ProjectId, "music.wav", null, "userFiles", musicKey, "audio/wav", new FileInfo(music).Length, DateTime.UnixEpoch, null)];
        Dictionary<string, string> extraByKey = [];
        foreach ((Guid id, string name, string mime, string path) in extraFiles ?? [])
        {
            string key = $"projects/{ProjectId}/userFiles/{id:D}{System.IO.Path.GetExtension(name)}";
            extraByKey[key] = path;
            listed.Add(new ProjectWorkspaceFile(id, ProjectId, name, null, "userFiles", key, mime, new FileInfo(path).Length, DateTime.UnixEpoch, null));
        }

        files.Setup(w => w.ListFilesAsync(ProjectId, It.IsAny<CancellationToken>())).ReturnsAsync(listed);
        void Download(string key, string destination)
        {
            if (key == AnalysisArtifactPath) File.WriteAllText(destination, artifactJson);
            else if (music is not null && key == musicKey) File.Copy(music, destination, overwrite: true);
            else if (extraByKey.TryGetValue(key, out string? extra)) File.Copy(extra, destination, overwrite: true);
            else File.Copy(source, destination, overwrite: true);
        }

        files.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, key, destination, _) => { Download(key, destination); return Task.CompletedTask; });
        files.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, long, CancellationToken>((_, key, destination, _, _) => { Download(key, destination); return Task.CompletedTask; });
        files.Setup(w => w.UploadArtifactAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync((Guid pid, string _, string fileName, string _, CancellationToken _, string category) => "projects/" + pid + "/" + category + "/" + fileName);

        FfprobeMediaProbe probe = new(real, options, NullLogger<FfprobeMediaProbe>.Instance);
        VideoCompileStepConfig config = new VideoCompileStepConfig(Version: 1, Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2), AnalysisStepOrder: 1) with
        {
            Mode = VideoCompileMode.Reencode,
            RegisterProjectFile = false,
            LoudnessTarget = target,
            PrePaddingMs = 0,
            PostPaddingMs = 0,
            ShadowOnly = writer is not null,
            ShadowTimeline = writer is not null,
            EnableMusic = music is not null,
            MusicTrackProjectFileId = music is null ? null : musicId
        };
        config = configure?.Invoke(config) ?? config;
        WorkflowStep step = new() { Id = Guid.NewGuid(), StepOrder = 3, StepType = StepType.VideoCompile, VideoCompileConfigJson = JsonSerializer.Serialize(config, JsonOptions()) };
        WorkflowStep analyze = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 1,
            StepType = StepType.VideoAnalyze,
            VideoAnalyzeConfigJson = JsonSerializer.Serialize(new VideoAnalyzeStepConfig(Version: 1, Source: new VideoSourceRef(VideoSourceKind.PreviousStepOutput)), JsonOptions())
        };
        StepExecutionContext context = new()
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = ProjectId },
            Step = step,
            AllSteps = [analyze, step, .. (writer is null ? Array.Empty<WorkflowStep>() : [new WorkflowStep { Id = Guid.NewGuid(), StepOrder = 9, StepType = StepType.TimelineRender, TimelineRenderConfigJson = $"{{\"{RunTimelineConfigKeys.UseRunTimeline}\":true}}" }])],
            AccumulatedOutput = decisionJson,
            StepOutputHistory =
            [
                new StepOutputHistoryEntry(0, "Render", "{}", OutputStorageKey: "projects/p/outputFiles/e/render.mp4", ArtifactStorageKey: null),
                new StepOutputHistoryEntry(1, "Analyze", "{}", OutputStorageKey: null, ArtifactStorageKey: AnalysisArtifactPath),
                new StepOutputHistoryEntry(2, "StoryEditor", decisionJson, OutputStorageKey: null, ArtifactStorageKey: null),
                .. (voiceoverOutput is null ? Array.Empty<StepOutputHistoryEntry>() : [new StepOutputHistoryEntry(VoiceoverStepOrder, "Voiceover", voiceoverOutput, OutputStorageKey: null, ArtifactStorageKey: null)])
            ],
            CurrentStepIndex = 2,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };
        IServiceScopeFactory scopeFactory = new Mock<IServiceScopeFactory>().Object;
        if (writer is not null)
        {
            Mock<IServiceProvider> provider = new();
            provider.Setup(p => p.GetService(typeof(IRunTimelineWriter))).Returns(writer);
            provider.Setup(p => p.GetService(typeof(ShadowAnchorsRegistry))).Returns(writer.Registry);
            provider.Setup(p => p.GetService(typeof(IVoiceLineFiles))).Returns(new RegisteredVoiceLineFiles());
            Mock<IServiceScope> scope = new();
            scope.Setup(x => x.ServiceProvider).Returns(provider.Object);
            Mock<IServiceScopeFactory> factory = new();
            factory.Setup(f => f.CreateScope()).Returns(scope.Object);
            scopeFactory = factory.Object;
        }

        VideoCompileStepExecutor executor = new(recorder, probe, files.Object, scopeFactory, options, NullLogger<VideoCompileStepExecutor>.Instance);
        try
        {
            StepExecutionResult result = await executor.ExecuteAsync(context);
            LastResult = result;
            if (!expectCompleted) return Path.Combine(preserved, "last.mp4");
            result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
            LastOutput = result.Output;
            LastLoudnessNode = result.Output.Length > 0 && System.Text.Json.Nodes.JsonNode.Parse(result.Output)!["loudness"] is { } l ? l.ToJsonString() : "none";
            return Path.Combine(preserved, "last.mp4");
        }
        finally
        {
            VideoCompileStepExecutor.ResetDrawtextAvailabilityCacheForTests();
            VideoCompileStepExecutor.ResetAmixNormalizeCacheForTests();
            ScreenInsertResolver.ResetPerspectiveAvailabilityCacheForTests();
            VideoCompileStepExecutor.ResetColorGradeFiltersCacheForTests();
        }
    }

    internal const int VoiceoverStepOrder = 4;
    internal static readonly Guid VoiceLineFile = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    private sealed class RegisteredVoiceLineFiles : IVoiceLineFiles
    {
        public Task<IReadOnlyDictionary<string, Guid>> RegisterAsync(Guid projectId, IReadOnlyList<VoiceLineToRegister> lines, CancellationToken ct, Guid? initiatedByUserId = null) =>
            Task.FromResult<IReadOnlyDictionary<string, Guid>>(lines.ToDictionary(l => l.LineId, _ => VoiceLineFile, StringComparer.Ordinal));

        public Task<IReadOnlyDictionary<string, VoiceLineRegistration>> RegisterWithVoicesAsync(Guid projectId, IReadOnlyList<VoiceLineToRegister> lines, CancellationToken ct, Guid? initiatedByUserId = null) =>
            Task.FromResult<IReadOnlyDictionary<string, VoiceLineRegistration>>(lines.ToDictionary(l => l.LineId, _ => new VoiceLineRegistration(VoiceLineFile, null), StringComparer.Ordinal));
    }

    internal static readonly Guid SourceFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");

    private static int ChannelsOf(string kind) => kind switch { "mono" => 1, "surround" => 6, _ => 2 };

    internal sealed class FoldingWriter(ShadowAnchorsRegistry registry) : IRunTimelineWriter
    {
        private string? _seed;

        public ShadowAnchorsRegistry Registry { get; } = registry;

        public EditTimeline? Folded { get; private set; }

        public Task<RunTimelineHead> EnsureAsync(Guid executionId, string seedDocumentJson, CancellationToken ct)
        {
            _seed = seedDocumentJson;
            return Task.FromResult(new RunTimelineHead(executionId, ProjectId, 0, 1, seedDocumentJson));
        }

        public Task<TimelineCommitResult> CommitAsync(TimelineCommitRequest request, CancellationToken ct)
        {
            EditTimeline seed = JsonSerializer.Deserialize<EditTimeline>(_seed!, EditTimelineJson.Options)!;
            ITimelineAnchors anchors = Registry.Get(request.ExecutionId) ?? new NoTimelineAnchors();
            TimelineBatch batch = new(Guid.NewGuid(), request.ExecutionId, request.StepResultId, null, null, null, null, null, TimelineBatchMode.Replace, 0, 1, 1, 0, request.Actions);
            TimelineFoldResult folded = new TimelineFold(new TimelinePrimitives(), anchors).Fold(seed, [batch]);
            Folded = folded.Document;
            return Task.FromResult(new TimelineCommitResult(true, TimelineItemKeys.KeysFor(request.Actions), folded.Dropped, 1));
        }

        public Task<TimelineSupersedeResult> SupersedeAsync(Guid executionId, Guid stepResultId, CancellationToken ct) =>
            Task.FromResult(new TimelineSupersedeResult(TimelineSupersedeOutcome.NothingToSupersede, 0, 0));
    }

    internal static async Task<string> RenderAsync(string work, string source, EditTimeline document, string compileOutput, int channels, string? forcedLayout = null, IReadOnlyDictionary<AssetRef, LocalAsset>? extraAssets = null)
    {
        EditTimeline doc = document;
        if (forcedLayout is not null)
            doc = doc with { Settings = new EditTimelineSettings(doc.Settings.Width, doc.Settings.Height, doc.Settings.Rate, doc.Settings.SampleRate, doc.Settings.PixelAspect, doc.Settings.AspectPolicy, doc.Settings.StartTimecodeFrames, new ProgramIntent(doc.Settings.Program?.Loudness, AudioLayout: forcedLayout)) };

        AssetRef asset = new(AssetRefKind.ProjectFile, SourceFile, null);
        Dictionary<AssetRef, LocalAsset> assets = new() { [asset] = new LocalAsset(source, "src|1", new MediaProbeResult(Seconds, 30, 1, Width, Height, "h264", "aac", 48000, AudioChannels: channels)) };
        WorkflowStep compileStep = new() { Id = Guid.NewGuid(), StepOrder = 3, StepType = StepType.VideoCompile, VideoCompileConfigJson = "{}" };
        CensorDecision decision = RunTimelineCensorGuard.Decide([compileStep], _ => compileOutput, doc, 1, [], new Dictionary<long, EditTimeline>());
        decision.Clearance.Should().NotBeNull(decision.Refusal);
        CensorClearance clearance = decision.Clearance!;
        foreach (KeyValuePair<AssetRef, LocalAsset> more in extraAssets ?? new Dictionary<AssetRef, LocalAsset>()) assets[more.Key] = more.Value;
        FfmpegVideoToolRunner runner = new(Options.Create(new VideoEditingOptions { ScratchPath = Path.GetTempPath(), MaxConcurrentJobs = 2, CompileTimeoutSeconds = 120 }),
            NullLogger<FfmpegVideoToolRunner>.Instance);
        string scratch = Path.Combine(work, "scratch-" + Guid.NewGuid().ToString("N"));
        string output = Path.Combine(work, "out-" + Guid.NewGuid().ToString("N") + ".mp4");
        TimelineRenderEnvironment env = new(runner, scratch, "/fonts/missing.ttf", TimeSpan.FromMinutes(2), 2, NullRegionCache.Instance, ProjectId) { Clearance = clearance };
        await new TimelineRenderer(NullLogger.Instance).RenderAsync(doc, new TimelineRenderStepConfig(doc.Id, Preset: TimelineRenderPreset.Master), assets, output, env, CancellationToken.None);
        return output;
    }

    private static async Task<(Delivered Compile, Delivered Timeline, string ShadowOutput)> BothAsync(string work, string kind, ProgramLoudness target, string? forcedLayout = null)
    {
        string source = Path.Combine(work, "source.mp4");
        if (!File.Exists(source)) MakeSource(source, kind);
        int channels = ChannelsOf(kind);
        Delivered compile = Probe(await CompileAsync(work, source, target, audioChannels: channels));
        FoldingWriter writer = new(new ShadowAnchorsRegistry());
        await CompileAsync(work, source, target, writer: writer, audioChannels: channels);
        string shadowOutput = LastOutput;
        writer.Folded.Should().NotBeNull("the ShadowOnly compile committed its run timeline");
        Delivered timeline = Probe(await RenderAsync(work, source, writer.Folded!, shadowOutput, channels, forcedLayout));
        return (compile, timeline, shadowOutput);
    }

    [Theory]
    [InlineData("mono", ProgramLoudness.Off, 0.5)]
    [InlineData("mono", ProgramLoudness.Social, 1.2)]
    [InlineData("stereo", ProgramLoudness.Off, 0.5)]
    [InlineData("stereo", ProgramLoudness.Social, 1.0)]
    [InlineData("dualmono", ProgramLoudness.Off, 0.5)]
    [InlineData("surround", ProgramLoudness.Off, 0.5)]
    [InlineData("surround", ProgramLoudness.Social, 2.3)]
    public async Task The_timeline_delivers_the_layout_loudness_and_true_peak_the_compile_delivers(string kind, ProgramLoudness target, double truePeakLimitDb)
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string work = Directory.CreateTempSubdirectory("layout-parity-").FullName;
        try
        {
            (Delivered compile, Delivered timeline, _) = await BothAsync(work, kind, target);
            string numbers = $"{kind}/{target}: compile {compile}; timeline {timeline}";
            timeline.Channels.Should().Be(compile.Channels, numbers);
            timeline.Layout.Should().Be(compile.Layout, numbers);
            timeline.Lufs.Should().BeApproximately(compile.Lufs, 0.5, numbers);
            timeline.TruePeak.Should().BeApproximately(compile.TruePeak, truePeakLimitDb, numbers);
        }
        finally
        {
            Directory.Delete(work, true);
        }
    }

    [Theory]
    [InlineData("mono", ProgramLoudness.Off)]
    [InlineData("surround", ProgramLoudness.Off)]
    public async Task A_timeline_forced_to_stereo_is_seen_as_different(string kind, ProgramLoudness target)
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string work = Directory.CreateTempSubdirectory("layout-parity-").FullName;
        try
        {
            (Delivered compile, Delivered timeline, _) = await BothAsync(work, kind, target, forcedLayout: ProgramAudioLayout.Stereo);
            (timeline.Channels != compile.Channels || timeline.Layout != compile.Layout).Should().BeTrue($"{kind}: compile {compile}; timeline {timeline}");
        }
        finally
        {
            Directory.Delete(work, true);
        }
    }

    [Fact]
    public async Task A_program_with_a_music_bed_mixed_in_is_stereo_on_both_paths()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string work = Directory.CreateTempSubdirectory("layout-parity-").FullName;
        try
        {
            string source = Path.Combine(work, "source.mp4");
            MakeSource(source, "mono");
            string music = Path.Combine(work, "music.wav");
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", "sine=frequency=880:sample_rate=48000:duration=10,volume=0.3,pan=stereo|c0=c0|c1=0.6*c0", "-c:a", "pcm_s16le", "-y", music]);
            Delivered compile = Probe(await CompileAsync(work, source, ProgramLoudness.Off, music, audioChannels: 1));
            compile.Layout.Should().Be("stereo");
            await CompileAsync(work, source, ProgramLoudness.Off, music, writer: new FoldingWriter(new ShadowAnchorsRegistry()), audioChannels: 1);
            RunTimelineProgramPlan.Read(LastOutput)?.AudioLayout.Should().BeNull("a bed mixed in is delivered as stereo, the default");
        }
        finally
        {
            Directory.Delete(work, true);
        }
    }

    [Fact]
    public async Task A_mono_film_with_one_voice_over_line_is_stereo_in_the_compile_the_plan_and_the_timeline()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string work = Directory.CreateTempSubdirectory("layout-parity-").FullName;
        try
        {
            string source = Path.Combine(work, "source.mp4");
            MakeSource(source, "mono");
            string voiceover = ReelCompileFixture.VoiceoverJson(("L1", 1.0, 1.5, null, "A line spoken over the film."));
            Func<VideoCompileStepConfig, VideoCompileStepConfig> configure = c => c with
            {
                EnableVoiceover = true,
                VoiceoverStepOrder = VoiceoverStepOrder,
                VoiceoverMode = VoiceoverMode.DuckDialogue,
                TransitionPolicy = VideoTransitionPolicy.Off
            };

            Delivered compile = Probe(await CompileAsync(work, source, ProgramLoudness.Off, audioChannels: 1, configure: configure, voiceoverOutput: voiceover));
            compile.Channels.Should().Be(2, $"compile {compile}");
            compile.Layout.Should().Be("stereo", $"compile {compile}");

            FoldingWriter writer = new(new ShadowAnchorsRegistry());
            await CompileAsync(work, source, ProgramLoudness.Off, writer: writer, audioChannels: 1, configure: configure, voiceoverOutput: voiceover);
            string shadowOutput = LastOutput;
            RunTimelineProgramPlan.Read(shadowOutput)?.AudioLayout.Should().BeNull("a spoken line mixed in is delivered as stereo, the default");
            writer.Folded.Should().NotBeNull("the ShadowOnly compile committed its run timeline");
            AssetRef voiceAsset = new(AssetRefKind.ProjectFile, VoiceLineFile, null);
            Dictionary<AssetRef, LocalAsset> extra = new() { [voiceAsset] = new LocalAsset(source, "voice|1", new MediaProbeResult(Seconds, 30, 1, Width, Height, "h264", "aac", 48000, AudioChannels: 1)) };
            Delivered timeline = Probe(await RenderAsync(work, source, writer.Folded!, shadowOutput, 1, extraAssets: extra));
            timeline.Channels.Should().Be(2, $"compile {compile}; timeline {timeline}");
            timeline.Layout.Should().Be("stereo", $"compile {compile}; timeline {timeline}");
        }
        finally
        {
            Directory.Delete(work, true);
        }
    }

    [Fact]
    public async Task A_mono_film_with_more_than_sixty_four_audio_only_seams_is_mono_on_both_paths()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string work = Directory.CreateTempSubdirectory("layout-parity-").FullName;
        try
        {
            string source = Path.Combine(work, "source.mp4");
            MakeSource(source, "mono");
            const int shotCount = 66;
            double step = Seconds / shotCount;
            VideoAnalysisShot[] shots = [.. Enumerable.Range(0, shotCount).Select(i => new VideoAnalysisShot($"s{i}", i * step, i * step + step / 2))];
            string[] keepIds = [.. shots.Select(x => x.Id)];
            Func<VideoCompileStepConfig, VideoCompileStepConfig> configure = c => c with { TransitionPolicy = VideoTransitionPolicy.AudioOnly, MaxTransitionSegments = 200, MinSegmentMs = 20 };

            Delivered compile = Probe(await CompileAsync(work, source, ProgramLoudness.Off, audioChannels: 1, shots: shots, keepIds: keepIds, configure: configure));
            string plainOutput = LastOutput;
            string numbers = $"compile {compile}";
            compile.Channels.Should().Be(1, numbers);
            compile.Layout.Should().Be("mono", numbers);
            plainOutput.Replace(" ", "").Should().Contain("\"audioRampSkipped\":true");

            FoldingWriter writer = new(new ShadowAnchorsRegistry());
            await CompileAsync(work, source, ProgramLoudness.Off, writer: writer, audioChannels: 1, shots: shots, keepIds: keepIds, configure: configure);
            string shadowOutput = LastOutput;
            AnchorProgramPlan? plan = RunTimelineProgramPlan.Read(shadowOutput);
            plan.Should().NotBeNull("the ShadowOnly compile recorded its program plan");
            plan!.AudioLayout.Should().Be(ProgramAudioLayout.Mono);
            writer.Folded.Should().NotBeNull("the ShadowOnly compile committed its run timeline");
            Delivered timeline = Probe(await RenderAsync(work, source, writer.Folded!, shadowOutput, 1));
            numbers = $"compile {compile}; timeline {timeline}";
            timeline.Channels.Should().Be(1, numbers);
            timeline.Layout.Should().Be("mono", numbers);
        }
        finally
        {
            Directory.Delete(work, true);
        }
    }

    [Theory]
    [InlineData("mono", VideoTransitionPolicy.AudioOnly, 1, "mono")]
    [InlineData("mono", VideoTransitionPolicy.Auto, 2, "stereo")]
    [InlineData("surround", VideoTransitionPolicy.AudioOnly, 6, "5.1")]
    public async Task A_film_with_seams_keeps_its_source_layout_in_the_compile_the_plan_and_the_timeline(string kind, VideoTransitionPolicy policy, int channels, string word)
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string work = Directory.CreateTempSubdirectory("layout-parity-").FullName;
        try
        {
            Func<VideoCompileStepConfig, VideoCompileStepConfig> configure = c => c with { TransitionPolicy = policy };
            (Delivered compile, Delivered timeline, string plan) = await SeamCaseAsync(work, kind, 10, configure);
            string numbers = $"compile {compile}; plan {plan}; timeline {timeline}";
            compile.Channels.Should().Be(channels, numbers);
            compile.Layout.Should().Be(word, numbers);
            plan.Should().Be(word, numbers);
            timeline.Channels.Should().Be(channels, numbers);
            timeline.Layout.Should().Be(word, numbers);
        }
        finally
        {
            Directory.Delete(work, true);
        }
    }

    [Fact]
    public async Task A_mono_film_forced_onto_the_segmented_path_with_hard_cuts_plans_what_the_compile_delivered()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string work = Directory.CreateTempSubdirectory("layout-parity-").FullName;
        try
        {
            (Delivered compile, Delivered timeline, string plan) = await SeamCaseAsync(
                work, "mono", 10, c => c with { TransitionPolicy = VideoTransitionPolicy.Off, OutputFormat = VideoOutputFormat.Vertical, OutputFit = VideoOutputFit.Pad, CanvasFill = VideoCanvasFill.Blur });
            string numbers = $"compile {compile}; plan {plan}; timeline {timeline}";
            plan.Should().Be(WordOf(compile.Channels), numbers);
            timeline.Channels.Should().Be(compile.Channels, numbers);
        }
        finally
        {
            Directory.Delete(work, true);
        }
    }

    private static string WordOf(int channels) => channels switch { 1 => "mono", 6 => "5.1", _ => "stereo" };

    private static async Task<(Delivered Compile, Delivered Timeline, string PlanLayout)> SeamCaseAsync(
        string work, string kind, int shotCount, Func<VideoCompileStepConfig, VideoCompileStepConfig> configure, string[]? transitions = null)
    {
        string source = Path.Combine(work, "source.mp4");
        MakeSource(source, kind);
        int channels = ChannelsOf(kind);
        double step = Seconds / shotCount;
        VideoAnalysisShot[] shots = [.. Enumerable.Range(0, shotCount).Select(i => new VideoAnalysisShot($"s{i}", i * step, i * step + step / 2))];
        string[] keepIds = [.. shots.Select(x => x.Id)];

        Delivered compile = Probe(await CompileAsync(work, source, ProgramLoudness.Off, audioChannels: channels, shots: shots, keepIds: keepIds, configure: configure, transitions: transitions));
        FoldingWriter writer = new(new ShadowAnchorsRegistry());
        await CompileAsync(work, source, ProgramLoudness.Off, writer: writer, audioChannels: channels, shots: shots, keepIds: keepIds, configure: configure, transitions: transitions);
        string shadowOutput = LastOutput;
        AnchorProgramPlan? plan = RunTimelineProgramPlan.Read(shadowOutput);
        if (compile.Channels != 2)
            plan.Should().NotBeNull("a compile that delivers a layout other than stereo writes its program plan");
        writer.Folded.Should().NotBeNull("the ShadowOnly compile committed its run timeline");
        Delivered timeline = Probe(await RenderAsync(work, source, writer.Folded!, shadowOutput, channels));
        return (compile, timeline, plan?.AudioLayout ?? ProgramAudioLayout.Stereo);
    }

    private sealed class PreservingRunner(IVideoToolRunner inner, string directory) : IVideoToolRunner
    {
        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, VideoToolPriority priority) => RunFfmpegAsync(args, timeout, ct);

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine, VideoToolPriority priority) =>
            RunFfmpegAsync(args, timeout, ct, onStdOutLine);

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
            if (!produced.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) || !File.Exists(produced)) return;
            Directory.CreateDirectory(directory);
            File.Copy(produced, Path.Combine(directory, "last.mp4"), overwrite: true);
        }

        public Task<VideoToolResult> RunFfprobeAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) => inner.RunFfprobeAsync(args, timeout, ct);

        public Task<VideoToolResult> RunFfmpegAsync(IMediaWorkspace workspace, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) => workspace.RunFfmpegAsync(args, timeout, ct);

        public Task<VideoToolResult> RunFfmpegAsync(IMediaWorkspace workspace, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine) =>
            workspace.RunFfmpegAsync(args, timeout, ct, onStdOutLine);
    }
}

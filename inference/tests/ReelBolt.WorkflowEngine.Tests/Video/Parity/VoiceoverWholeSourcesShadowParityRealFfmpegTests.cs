#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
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
using ReelBolt.WorkflowEngine.Services.Voiceover;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// A customer's own custom recipe on real ffmpeg: Voiceover → VideoAnalyze → VideoCompile with whole sources kept, the source sound muted and the
/// spoken lines laid on the run timeline. The compile's shadow fold lays every line at its own output second with the project file the compile
/// registered, and the film rendered from that fold is the old compile's film (same picture, length and sound envelope).
/// </summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class VoiceoverWholeSourcesShadowParityRealFfmpegTests : IDisposable
{
    private const double Seconds = 6;
    private const int Width = 320, Height = 180, Fps = 30;
    private const int VoiceoverStepOrder = 3;
    private const string OutputName = "ceo-film.mp4";
    private static readonly Guid ProjectId = Guid.Parse("66666666-6666-4666-8666-666666666666");
    private static readonly Guid SourceFile = ChannelLayoutParityRealFfmpegTests.SourceFile;
    private static readonly Guid Line1File = Guid.Parse("dddddddd-0000-4000-8000-000000000041");
    private static readonly Guid Line2File = Guid.Parse("dddddddd-0000-4000-8000-000000000042");

    private static readonly JsonSerializerOptions ConfigOptions = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static readonly (string Id, double StartSec, double DurationSec)[] Lines = [("vo0", 0.2, 4.45), ("vo1", 4.8, 0.8)];

    private readonly string _work = Path.Combine(Path.GetTempPath(), "voiceover-whole-sources-parity-" + Guid.NewGuid().ToString("N"));

    public VoiceoverWholeSourcesShadowParityRealFfmpegTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static Guid FileOf(string lineId) => lineId == "vo0" ? Line1File : Line2File;

    private sealed class Registrar : IVoiceLineFiles
    {
        public Task<IReadOnlyDictionary<string, Guid>> RegisterAsync(Guid projectId, IReadOnlyList<VoiceLineToRegister> lines, CancellationToken ct, Guid? initiatedByUserId = null) =>
            Task.FromResult<IReadOnlyDictionary<string, Guid>>(lines.ToDictionary(l => l.LineId, l => FileOf(l.LineId), StringComparer.Ordinal));

        public Task<IReadOnlyDictionary<string, VoiceLineRegistration>> RegisterWithVoicesAsync(Guid projectId, IReadOnlyList<VoiceLineToRegister> lines, CancellationToken ct, Guid? initiatedByUserId = null) =>
            Task.FromResult<IReadOnlyDictionary<string, VoiceLineRegistration>>(
                lines.ToDictionary(l => l.LineId, l => new VoiceLineRegistration(FileOf(l.LineId), null), StringComparer.Ordinal));
    }

    private string MakeSource()
    {
        string source = Path.Combine(_work, "source.mp4");
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", $"color=c=0x406080:s={Width}x{Height}:r=30:d={Seconds}",
            "-f", "lavfi", "-i", $"sine=frequency=300:sample_rate=48000:duration={Seconds},volume=0.25,pan=stereo|c0=c0|c1=0.6*c0",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k", "-y", source]);
        return source;
    }

    private string MakeLine(string name, int frequency, double seconds)
    {
        string line = Path.Combine(_work, name);
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", $"sine=frequency={frequency}:sample_rate=48000:duration={seconds.ToString(CultureInfo.InvariantCulture)},volume=12dB", "-c:a", "pcm_s16le", "-y", line]);
        return line;
    }

    private static string LineKey(string id) => "projects/p/agentFiles/voiceover/lines/" + id + ".wav";

    private static string VoiceoverJson() => new JsonObject
    {
        ["view"] = new JsonObject
        {
            ["lines"] = new JsonArray([.. Lines.Select(l => (JsonNode)new JsonObject
            {
                ["id"] = l.Id, ["startSec"] = l.StartSec, ["status"] = "ok", ["durationSec"] = l.DurationSec,
                ["storageKey"] = LineKey(l.Id), ["text"] = "line " + l.Id, ["voiceId"] = "vendor-1", ["voiceProject"] = "library"
            })])
        },
        ["meta"] = new JsonObject { ["voice"] = new JsonObject { ["remoteVoiceId"] = "vendor-1" } }
    }.ToJsonString();

    private static VideoAnalysisArtifact Artifact() => new(
        Version: 2,
        Media: new VideoAnalysisMedia(Seconds, Fps, 1, Width, Height, "h264", "aac"),
        Shots: [new("s0", 0, Seconds)],
        SilenceSpans: [], Segments: [], Words: [],
        OfferedIds: ["s0"],
        Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
        Sources: [new VideoAnalysisSourceInfo(0, "projects/" + ProjectId.ToString("D") + "/userFiles/" + SourceFile.ToString("D") + ".mp4",
            new VideoAnalysisMedia(Seconds, Fps, 1, Width, Height, "h264", "aac"), ProjectFileId: SourceFile)]);

    private static VideoCompileStepConfig Config(bool shadowTimeline, bool shadowOnly) => new VideoCompileStepConfig(
        Version: 1,
        Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2),
        AnalysisStepOrder: 1) with
    {
        KeepWholeSources = true,
        EnableVoiceover = true,
        VoiceoverStepOrder = VoiceoverStepOrder,
        MuteSourceAudio = true,
        Mode = VideoCompileMode.Reencode,
        RegisterProjectFile = false,
        PrePaddingMs = 0,
        PostPaddingMs = 0,
        OutputFileName = OutputName,
        ShadowTimeline = shadowTimeline,
        ShadowOnly = shadowOnly
    };

    private sealed record Compiled(StepExecutionResult Result, string? Film, EditTimeline? Folded, JsonObject Output);

    private async Task<Compiled> CompileAsync(bool shadowTimeline, bool shadowOnly, bool expectCompleted = true)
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
        PreservingRunner runner = new(real, preserved, OutputName);

        string artifactJson = JsonSerializer.Serialize(Artifact(), ConfigOptions);
        string source = MakeSource();
        string line1 = MakeLine("line1.wav", 880, Lines[0].DurationSec), line2 = MakeLine("line2.wav", 660, Lines[1].DurationSec);

        Mock<IProjectFileWorkspace> files = new();
        files.Setup(w => w.ListFilesAsync(ProjectId, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        files.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, key, destination, _) =>
            {
                if (key == VideoCompileReelFeatureTests.AnalysisKey) File.WriteAllText(destination, artifactJson);
                else if (key == LineKey("vo0")) File.Copy(line1, destination, overwrite: true);
                else if (key == LineKey("vo1")) File.Copy(line2, destination, overwrite: true);
                else File.Copy(source, destination, overwrite: true);
                return Task.CompletedTask;
            });
        files.Setup(w => w.UploadArtifactAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync((Guid pid, string _, string fileName, string _, CancellationToken _, string category) => "projects/" + pid.ToString("D") + "/" + category + "/" + fileName);
        files.Setup(w => w.UploadBinaryFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<SummaryStatus>(),
                It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(), It.IsAny<string>(), It.IsAny<string?>()))
            .ReturnsAsync((Guid pid, string localPath, string fileName, string mime, SummaryStatus _, FileIndexingStatus _, CancellationToken _, string category, string? _) =>
                new ProjectWorkspaceFile(Guid.NewGuid(), pid, fileName, null, category, "projects/" + pid.ToString("D") + "/" + category + "/" + Guid.NewGuid().ToString("D") + ".mp4", mime, 1024, DateTime.UnixEpoch, null));

        WorkflowStep compileStep = new() { Id = Guid.NewGuid(), StepOrder = 4, StepType = StepType.VideoCompile };
        WorkflowStep analyze = new() { Id = Guid.NewGuid(), StepOrder = 1, StepType = StepType.VideoAnalyze };
        WorkflowStep render = new() { Id = Guid.NewGuid(), StepOrder = 9, StepType = StepType.TimelineRender, TimelineRenderConfigJson = $"{{\"{RunTimelineConfigKeys.UseRunTimeline}\":true}}" };

        ShadowAnchorsRegistry registry = new();
        ChannelLayoutParityRealFfmpegTests.FoldingWriter writer = new(registry);
        Mock<IServiceProvider> provider = new();
        provider.Setup(p => p.GetService(typeof(IRunTimelineWriter))).Returns(writer);
        provider.Setup(p => p.GetService(typeof(ShadowAnchorsRegistry))).Returns(registry);
        provider.Setup(p => p.GetService(typeof(IVoiceLineFiles))).Returns(new Registrar());
        Mock<IServiceScope> scope = new();
        scope.Setup(x => x.ServiceProvider).Returns(provider.Object);
        Mock<IServiceScopeFactory> factory = new();
        factory.Setup(f => f.CreateScope()).Returns(scope.Object);

        VideoCompileStepConfig config = Config(shadowTimeline, shadowOnly);
        compileStep.VideoCompileConfigJson = JsonSerializer.Serialize(config, ConfigOptions);

        VideoCompileStepExecutor executor = new(runner, new FfprobeMediaProbe(real, options, NullLogger<FfprobeMediaProbe>.Instance), files.Object,
            factory.Object, options, NullLogger<VideoCompileStepExecutor>.Instance);

        StepExecutionResult result = await executor.ExecuteAsync(new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = ProjectId },
            Step = compileStep,
            AllSteps = [analyze, compileStep, render],
            AccumulatedOutput = "{}",
            StepOutputHistory =
            [
                new StepOutputHistoryEntry(1, "Analyze", "{}", OutputStorageKey: null, ArtifactStorageKey: VideoCompileReelFeatureTests.AnalysisKey),
                new StepOutputHistoryEntry(2, "StoryEditor", "{}"),
                new StepOutputHistoryEntry(VoiceoverStepOrder, "Voiceover", VoiceoverJson())
            ],
            CurrentStepIndex = 3,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        });
        if (expectCompleted)
            result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);

        JsonObject output = JsonNode.Parse(result.Output)!.AsObject();
        string preservedFilm = Path.Combine(preserved, "last.mp4");
        return new Compiled(result, File.Exists(preservedFilm) ? preservedFilm : null, writer.Folded, output);
    }

    private async Task<(Compiled Old, Compiled Timeline, string Film)> BothAsync(bool shadowOnly)
    {
        Compiled old = await CompileAsync(shadowTimeline: false, shadowOnly: false);
        old.Film.Should().NotBeNull("the old compile encodes its film");
        Compiled plan = await CompileAsync(shadowTimeline: true, shadowOnly: shadowOnly);
        plan.Folded.Should().NotBeNull("the compile committed its run timeline");
        Dictionary<AssetRef, LocalAsset> assets = new()
        {
            [new AssetRef(AssetRefKind.ProjectFile, Line1File, null)] = new LocalAsset(Path.Combine(_work, "line1.wav"), "line1|1", new MediaProbeResult(Lines[0].DurationSec, 0, 1, 0, 0, null, "pcm_s16le", 48000)),
            [new AssetRef(AssetRefKind.ProjectFile, Line2File, null)] = new LocalAsset(Path.Combine(_work, "line2.wav"), "line2|1", new MediaProbeResult(Lines[1].DurationSec, 0, 1, 0, 0, null, "pcm_s16le", 48000))
        };
        string film = await ChannelLayoutParityRealFfmpegTests.RenderAsync(_work, Path.Combine(_work, "source.mp4"), plan.Folded!, plan.Output.ToJsonString(), 2, extraAssets: assets);
        return (old, plan, film);
    }

    private static double VideoSeconds(string file)
    {
        System.Diagnostics.ProcessStartInfo psi = new("ffprobe") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=duration", "-of", "default=nw=1:nk=1", file }) psi.ArgumentList.Add(a);
        using System.Diagnostics.Process p = System.Diagnostics.Process.Start(psi)!;
        string output = p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        return double.Parse(output.Trim(), CultureInfo.InvariantCulture);
    }

    private static readonly double[] Times = [0.3, 2.0, 4.5, 5.2];

    private void FilmMatches(Compiled old, string timelineFilm)
    {
        SeamParityRealFfmpegTests.Seen compile = SeamParityRealFfmpegTests.Look(old.Film!, Times);
        SeamParityRealFfmpegTests.Seen timeline = SeamParityRealFfmpegTests.Look(timelineFilm, Times);
        (double picture, double sound, double _) = SeamParityRealFfmpegTests.Gap(compile, timeline);
        picture.Should().BeLessThan(SeamParityRealFfmpegTests.PictureLimit, $"the picture, measured gap {picture:0.0}");
        sound.Should().BeLessThan(SeamParityRealFfmpegTests.SoundLimit, $"the sound, measured gap {sound:0.0} dB");
        Math.Abs(VideoSeconds(old.Film!) - VideoSeconds(timelineFilm)).Should().BeLessThan(SeamParityRealFfmpegTests.LengthLimit,
            "the timeline film is as long as the compile's");
    }

    private static void LinesAtTheirSeconds(EditTimeline document)
    {
        MediaClip[] voice = [.. document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>()
            .Where(c => c.AssetRef.ProjectFileId is { } id && (id == Line1File || id == Line2File))
            .OrderBy(c => c.RecordIn)];
        voice.Should().HaveCount(Lines.Length, "every spoken line is on the run timeline");
        for (int i = 0; i < Lines.Length; i++)
        {
            voice[i].AssetRef.ProjectFileId.Should().Be(FileOf(Lines[i].Id), "the line plays the project file the compile registered for it");
            voice[i].RecordIn.Should().Be((long)Math.Round(Lines[i].StartSec * Fps), $"line {Lines[i].Id} starts at its own output second");
        }
    }

    [RealFfmpegFact]
    public async Task A_shadow_only_whole_sources_compile_lays_every_line_and_films_like_the_old_compile()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        (Compiled old, Compiled plan, string film) = await BothAsync(shadowOnly: true);
        LinesAtTheirSeconds(plan.Folded!);
        FilmMatches(old, film);
    }

    [RealFfmpegFact]
    public async Task A_whole_sources_compile_whose_lines_are_not_registered_refuses_by_name_and_places_no_empty_asset()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;

        Compiled run = await CompileAsync(shadowTimeline: true, shadowOnly: false, expectCompleted: false);
        StepExecutionResult result = run.Result;

        result.Status.Should().Be(StepStatus.Failed);
        result.FailureCode.Should().Be("NARRATION_LINE_NOT_PLACED");
        result.ErrorDetails.Should().Contain("our side", "the spoken lines' recording is our gap");
        result.ErrorDetails.Should().NotContain("Remove or change", "nothing the customer changed is at fault");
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

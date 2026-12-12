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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Compute;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// One compile run against mocks: builds the context, runs the executor and captures the encode's
/// filtergraph, the EDL and the output summary. Hooks let a test answer specific ffmpeg calls
/// (blackdetect, audio extraction), serve project files and decide what each download writes.
/// </summary>
internal sealed class ReelCompileFixture(VideoAnalysisArtifact artifact, bool sourcesHaveAudio = true)
{
    private static readonly JsonSerializerOptions ConfigOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public string? Voiceover { get; set; }
    public Func<RunTimelineStepConfig, RunTimelineStepConfig> Config { get; set; } = c => c with { PrePaddingMs = 0, PostPaddingMs = 0 };
    public List<ProjectWorkspaceFile> ProjectFiles { get; } = [];
    public List<StepOutputHistoryEntry> ExtraHistory { get; } = [];

    /// <summary>Answers one ffmpeg call (return null to fall through to the default success).</summary>
    public Func<IReadOnlyList<string>, VideoToolResult?>? FfmpegHook { get; set; }

    /// <summary>Writes a downloaded key's bytes (return false to fall through to the default two bytes).</summary>
    public Func<string, string, bool>? DownloadHook { get; set; }

    /// <summary>Overrides the probe of one local path (return null to fall through).</summary>
    public Func<string, MediaProbeResult?>? ProbeHook { get; set; }

    /// <summary>When set, the compile resolves this run-timeline writer (and the anchors registry) from its scope, as on the new engine.</summary>
    public ReelBolt.Shared.Workflows.RunTimeline.IRunTimelineWriter? TimelineWriter { get; set; }

    /// <summary>Other steps of the run (a timeline render that uses the run timeline puts the run on the new engine).</summary>
    public List<WorkflowStep> OtherSteps { get; } = [];

    public WorkflowEngineDbContext? Db { get; init; }
    public WorkflowExecution? Execution { get; init; }
    public WorkflowStep? Step { get; set; }

    public JsonObject? Output { get; private set; }
    public JsonObject? Edl { get; private set; }
    public List<string>? EncodeArgs { get; private set; }
    public string? FilterGraph { get; private set; }
    public bool Scripted { get; private set; }
    public List<List<string>> FfmpegCalls { get; } = [];
    public List<string> RegisteredFileNames { get; } = [];
    public List<string> Progress { get; } = [];

    /// <summary>
    /// Runs the compile on a remote-kind media session (<see cref="RemoteKindMediaWorkspace"/>): MaterializeAsync
    /// answers the session-relative name and the program is published through the session, as on Fabric.
    /// </summary>
    public bool RemoteSession { get; init; }

    /// <summary>Every media-session publish of the remote session: (virtual path, final key).</summary>
    public List<(string VirtualPath, string Key)> Published { get; } = [];

    /// <summary>Every RegisterStoredObjectAsync call, in order.</summary>
    public List<(string Key, string FileName, string Mime, long Size, SummaryStatus Summary, FileIndexingStatus Indexing, string Category)> Registrations { get; } = [];

    public async Task<StepExecutionResult> RunAsync(string decisionJson)
    {
        var workspace = new Mock<IProjectFileWorkspace>();
        string artifactJson = JsonSerializer.Serialize(artifact, ConfigOptions);
        workspace
            .Setup(w => w.ListFilesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ProjectFiles.ToList());
        workspace
            .Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, key, dest, _) =>
            {
                if (key == RunTimelineReelFeatureTests.AnalysisKey)
                    File.WriteAllText(dest, artifactJson);
                else if (DownloadHook?.Invoke(key, dest) != true)
                    File.WriteAllBytes(dest, [0x00, 0x01]);
                return Task.CompletedTask;
            });
        workspace
            .Setup(w => w.UploadArtifactAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .Callback<Guid, string, string, string, CancellationToken, string>((_, path, _, _, _, _) =>
            {
                if (path.EndsWith("edl.json", StringComparison.Ordinal))
                    Edl = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            })
            .ReturnsAsync("projects/p/agentFiles/video-analysis/e/step-4-edl.json");
        // A local session's publish of the registered render: the object store echoes the key it was asked for.
        workspace
            .Setup(w => w.UploadArtifactAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.Is<string>(n => !n.Contains('/')), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), "outputFiles"))
            .ReturnsAsync((Guid projectId, string _, string fileName, string _, CancellationToken _, string category) =>
                $"projects/{projectId}/{category}/{fileName}");
        workspace
            .Setup(w => w.UploadBinaryFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(), It.IsAny<string>(), It.IsAny<string?>()))
            .ReturnsAsync((Guid projectId, string localPath, string fileName, string mime, SummaryStatus _, FileIndexingStatus _,
                CancellationToken _, string category, string? _) =>
            {
                // The real upload reads a LOCAL file; a session-relative name is what broke remote renders.
                if (RemoteSession && !File.Exists(localPath))
                    throw new FileNotFoundException($"Local file '{localPath}' does not exist.", localPath);
                return Register(projectId, $"projects/{projectId}/{category}/{Guid.NewGuid():D}.mp4", fileName, mime, 1024, category);
            });
        workspace
            .Setup(w => w.RegisterStoredObjectAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<long>(), It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync((Guid projectId, string key, string fileName, string mime, long size, SummaryStatus summary, FileIndexingStatus indexing,
                CancellationToken _, string category) =>
            {
                Registrations.Add((key, fileName, mime, size, summary, indexing, category));
                return Register(projectId, key, fileName, mime, size, category);
            });

        ProjectWorkspaceFile Register(Guid projectId, string key, string fileName, string mime, long size, string category)
        {
            RegisteredFileNames.Add(fileName);
            var file = new ProjectWorkspaceFile(Guid.NewGuid(), projectId, fileName, null, category,
                key, mime, size, DateTime.UnixEpoch, null);
            if (Db is not null)
            {
                Db.ProjectFiles.Add(new ProjectFile
                {
                    Id = file.Id,
                    ProjectId = projectId,
                    OriginalFileName = fileName,
                    OriginalPath = fileName,
                    Category = category,
                    StorageKey = file.StorageKey,
                    StorageFileName = fileName,
                    StorageBucket = "b",
                    StoragePrefix = "p",
                    MimeType = mime,
                    SizeBytes = size,
                    UploadedAt = DateTime.UtcNow
                });
                Db.SaveChanges();
            }

            return file;
        }

        FilterListing.ResetAvailabilityCaches();

        var toolRunner = new Mock<IVideoToolRunner>();
        toolRunner
            .Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VideoToolResult(0, "... drawtext perspective alphamerge xfade acrossfade colorbalance colorlevels hue eq ...", string.Empty, false));
        toolRunner
            .Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => !a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>>()))
            .ReturnsAsync((IReadOnlyList<string> args, TimeSpan _, CancellationToken _, Action<string> _) => Answer(args));
        toolRunner
            .Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => !a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string> args, TimeSpan _, CancellationToken _) => Answer(args));
        toolRunner
            .Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => a.Contains("filter=amix")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VideoToolResult(0, "... normalize ...", string.Empty, false));

        var mediaProbe = new Mock<IMediaProbe>();
        mediaProbe
            .Setup(p => p.ProbeAsync(It.IsAny<IMediaWorkspace>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IMediaWorkspace _, string path, CancellationToken _) =>
                ProbeHook?.Invoke(path)
                ?? (!sourcesHaveAudio && Path.GetFileName(path).StartsWith("source-", StringComparison.Ordinal)
                    ? new MediaProbeResult(10, 30, 1, 1920, 1080, "h264", null, null)
                    : new MediaProbeResult(10, 30, 1, 1920, 1080, "h264", "aac", 48000)));

        IServiceScopeFactory scopeFactory = new Mock<IServiceScopeFactory>().Object;
        if (Db is not null)
        {
            var provider = new Mock<IServiceProvider>();
            provider.Setup(p => p.GetService(typeof(WorkflowEngineDbContext))).Returns(Db);
            var scope = new Mock<IServiceScope>();
            scope.Setup(s => s.ServiceProvider).Returns(provider.Object);
            var factory = new Mock<IServiceScopeFactory>();
            factory.Setup(f => f.CreateScope()).Returns(scope.Object);
            scopeFactory = factory.Object;
        }

        if (TimelineWriter is not null)
        {
            var provider = new Mock<IServiceProvider>();
            provider.Setup(p => p.GetService(typeof(ReelBolt.Shared.Workflows.RunTimeline.IRunTimelineWriter))).Returns(TimelineWriter);
            if (Db is not null) provider.Setup(p => p.GetService(typeof(WorkflowEngineDbContext))).Returns(Db);
            var scope = new Mock<IServiceScope>();
            scope.Setup(s => s.ServiceProvider).Returns(provider.Object);
            var factory = new Mock<IServiceScopeFactory>();
            factory.Setup(f => f.CreateScope()).Returns(scope.Object);
            scopeFactory = factory.Object;
        }

        IOptions<VideoEditingOptions> editingOptions = Options.Create(new VideoEditingOptions
        {
            ScratchPath = Path.Combine(Path.GetTempPath(), "video-compile-reel-feature-tests", Guid.NewGuid().ToString("N")),
            MaxConcurrentJobs = 1,
            AnalyzeTimeoutSeconds = 60,
            CompileTimeoutSeconds = 120
        });
        IMediaWorkspaceFactory? remoteFactory = RemoteSession
            ? new RemoteKindWorkspaceFactory(editingOptions.Value, toolRunner.Object, workspace.Object, Published)
            : null;
        var executor = new RunTimelinePlanner(
            toolRunner.Object, mediaProbe.Object, workspace.Object, scopeFactory, editingOptions,
            NullLogger<RunTimelinePlanner>.Instance, mediaWorkspaces: remoteFactory);

        RunTimelineStepConfig config = Config(new RunTimelineStepConfig(
            Version: 1,
            Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2),
            AnalysisStepOrder: 1));

        WorkflowStep step = Step ?? new WorkflowStep { Id = Guid.NewGuid(), StepOrder = 4, StepType = StepType.VideoCompile };
        step.PlanConfigJson = JsonSerializer.Serialize(config, ConfigOptions);

        List<StepOutputHistoryEntry> history =
        [
            new(1, "Analyze", "{}", OutputStorageKey: null, ArtifactStorageKey: RunTimelineReelFeatureTests.AnalysisKey),
            new(2, "StoryEditor", decisionJson)
        ];
        if (Voiceover is not null)
            history.Add(new StepOutputHistoryEntry(RunTimelineReelFeatureTests.VoiceoverStepOrder, "Voiceover", Voiceover));
        history.AddRange(ExtraHistory);

        var context = new StepExecutionContext
        {
            Execution = Execution ?? new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = RunTimelineReelFeatureTests.ProjectId },
            Step = step,
            AllSteps = [step, .. OtherSteps],
            AccumulatedOutput = decisionJson,
            StepOutputHistory = history,
            CurrentStepIndex = history.Count,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };
        context.ProgressReporter = (label, _, _, _, _, _) =>
        {
            Progress.Add(label);
            return Task.CompletedTask;
        };

        StepExecutionResult result = await executor.PlanAsync(context);

        if (result.Status == StepStatus.Completed)
            Output = JsonNode.Parse(result.Output)!.AsObject();
        return result;
    }

    private VideoToolResult Answer(IReadOnlyList<string> args)
    {
        FfmpegCalls.Add(args.ToList());
        VideoToolResult? hooked = FfmpegHook?.Invoke(args);
        if (hooked is not null)
            return hooked;
        if (args.Contains("-map") && (args.Contains("-filter_complex") || args.Contains("-filter_complex_script")))
        {
            EncodeArgs = args.ToList();
            int inline = EncodeArgs.IndexOf("-filter_complex");
            int script = EncodeArgs.IndexOf("-filter_complex_script");
            Scripted = script >= 0;
            // Read the script INSIDE the callback — the executor deletes its scratch space afterwards.
            FilterGraph = script >= 0 ? File.ReadAllText(EncodeArgs[script + 1]) : EncodeArgs[inline + 1];
        }

        return new VideoToolResult(0, string.Empty, string.Empty, false);
    }

    // ---- Artifacts / step outputs -------------------------------------------------------------

    public static VideoAnalysisArtifact SingleSourceArtifact(double durationSec, int width = 1920, int height = 1080) =>
        Artifact((0, new VideoAnalysisMedia(durationSec, 30, 1, width, height), "s0"));

    /// <summary>Clip 0: 4 s · clip 1: 3 s, both 1920x1080 — one whole-clip shot each.</summary>
    public static VideoAnalysisArtifact TwoSourceArtifact() => Artifact(
        (0, new VideoAnalysisMedia(4, 30, 1, 1920, 1080), "s0"),
        (1, new VideoAnalysisMedia(3, 30, 1, 1920, 1080), "s1"));

    public static VideoAnalysisArtifact Artifact(params (int Source, VideoAnalysisMedia Media, string ShotId)[] sources) => new(
        Version: 2,
        Media: sources[0].Media,
        Shots: sources.Select(s => new VideoAnalysisShot(s.ShotId, 0.0, s.Media.DurationSec, SourceIndex: s.Source)).ToList(),
        SilenceSpans: [],
        Segments: [],
        Words: [],
        OfferedIds: sources.Select(s => s.ShotId).ToList(),
        Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
        Sources: sources.Select(s => new VideoAnalysisSourceInfo(s.Source, SourceKey(s.Source), s.Media)).ToList());

    /// <summary>One source with consecutive shots of the given lengths (ids s0, s1, …).</summary>
    public static VideoAnalysisArtifact ShotsArtifact(params double[] shotLengths)
    {
        double total = shotLengths.Sum();
        var media = new VideoAnalysisMedia(total, 30, 1, 1920, 1080);
        var shots = new List<VideoAnalysisShot>();
        double t = 0;
        for (int i = 0; i < shotLengths.Length; i++)
        {
            shots.Add(new VideoAnalysisShot($"s{i}", t, t + shotLengths[i]));
            t += shotLengths[i];
        }

        return new VideoAnalysisArtifact(
            Version: 2, Media: media, Shots: shots, SilenceSpans: [], Segments: [], Words: [],
            OfferedIds: shots.Select(s => s.Id).ToList(),
            Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, SourceKey(0), media)]);
    }

    public static string SourceKey(int index) => $"projects/p/userFiles/clip-{index}.mp4";

    public static string DecisionJson(params string[] shotIds) => JsonSerializer.Serialize(new
    {
        keep = shotIds.Select(id => new { fromId = id, toId = id, reason = "keep" }),
        editRationale = "test",
        suggestedTitle = "Test"
    });

    public static string VoiceoverJson(params (string Id, double StartSec, double DurationSec, string? AnchorId, string Text)[] lines) =>
        JsonSerializer.Serialize(new
        {
            view = new
            {
                lines = lines.Select(l => new Dictionary<string, object?>
                {
                    ["id"] = l.Id,
                    ["startSec"] = l.StartSec,
                    ["status"] = "ok",
                    ["durationSec"] = l.DurationSec,
                    ["storageKey"] = $"projects/p/agentFiles/voiceover/lines/{l.Id}.wav",
                    ["text"] = l.Text,
                    ["anchorId"] = l.AnchorId
                }.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value))
            }
        });
}

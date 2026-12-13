#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// One plan-to-render run for the captions, overlays, titles, motion, camera-profile and generated-clip families: it builds the plan step's
/// context the way <see cref="ReelCompileFixture"/> does (analysis at step 1, decision at step 2, voiceover at step 3, the plan step at 4),
/// plans it with the real <see cref="RunTimelinePlanner"/> and renders the run timeline it committed through <see cref="PlanToRenderHarness"/>.
/// </summary>
internal sealed class FamilyRenderFixture(VideoAnalysisArtifact artifact) : IDisposable
{
    private PlanToRenderHarness? _harness;
    private IServiceScopeFactory? _scopes;

    public void Dispose() => _harness?.Dispose();

    private static readonly JsonSerializerOptions ConfigOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public string? Voiceover { get; set; }

    public Func<RunTimelineStepConfig, RunTimelineStepConfig> Config { get; set; } = c => c with { PrePaddingMs = 0, PostPaddingMs = 0 };

    public List<ProjectWorkspaceFile> ProjectFiles { get; } = [];

    public List<StepOutputHistoryEntry> ExtraHistory { get; } = [];

    public List<WorkflowStep> OtherSteps { get; } = [];

    public Func<string, string, bool>? DownloadHook { get; set; }

    public Func<IReadOnlyList<string>, VideoToolResult?>? FfmpegHook { get; set; }

    public Func<string, string>? RealSource { get; set; }

    public MediaProbeResult? ArgvProbe { get; set; }

    public Func<string, MediaProbeResult?>? ProbeHook { get; set; }

    public Func<string, MediaProbeResult?>? RenderProbeHook { get; set; }

    public string? CaptionFontsDir { get; set; }

    public string? FfprobeJson { get; set; }

    public string FfmpegFilters { get; set; } = "drawtext perspective alphamerge xfade acrossfade colorbalance colorlevels hue eq";

    public Guid ProjectId { get; init; } = RunTimelineReelFeatureTests.ProjectId;

    public Guid OrganizationId { get; init; }

    public OrganizationEntitlementSet? Entitlements { get; init; }

    public string WatermarkAssetPath { get; init; } = string.Empty;

    public PlanToRenderRun? Run { get; private set; }

    public List<string> PlannerLog { get; } = [];

    public Dictionary<string, string> Uploads { get; } = new(StringComparer.Ordinal);

    public async Task<PlanToRenderRun> RunAsync(string decisionJson)
    {
        VideoAnalysisArtifact withFiles = artifact.Sources is { Count: > 0 }
            ? artifact with { Sources = [.. artifact.Sources.Select(s => s.ProjectFileId is null ? s with { ProjectFileId = Guid.NewGuid() } : s)] }
            : artifact with { Sources = [new VideoAnalysisSourceInfo(0, "k", artifact.Media, ProjectFileId: Guid.NewGuid())] };
        string artifactJson = JsonSerializer.Serialize(withFiles, ConfigOptions);

        Mock<IProjectFileWorkspace> workspace = new();
        workspace.Setup(w => w.ListFilesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => ProjectFiles.ToList());
        workspace.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, key, dest, _) =>
            {
                if (key == RunTimelineReelFeatureTests.AnalysisKey) File.WriteAllText(dest, artifactJson);
                else if (DownloadHook?.Invoke(key, dest) != true) File.WriteAllBytes(dest, [0x00, 0x01]);
                return Task.CompletedTask;
            });
        workspace.Setup(w => w.UploadArtifactAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync((Guid pid, string local, string name, string mime, CancellationToken _, string category) =>
            {
                if (name.EndsWith(".srt", StringComparison.Ordinal) || name.EndsWith(".vtt", StringComparison.Ordinal)) Uploads[name + "|" + mime] = File.ReadAllText(local);
                return $"projects/{pid}/{category}/{name}";
            });
        workspace.Setup(w => w.RegisterStoredObjectAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync((Guid pid, string key, string name, string mime, long size, SummaryStatus _, FileIndexingStatus _, CancellationToken _, string category) =>
            {
                ProjectWorkspaceFile file = new(Guid.NewGuid(), pid, name, null, category, key, mime, size, DateTime.UnixEpoch, null);
                using IServiceScope scope = _scopes!.CreateScope();
                WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
                db.ProjectFiles.Add(new ProjectFile { Id = file.Id, ProjectId = pid, OriginalFileName = name, OriginalPath = name, Category = category, StorageKey = key, StorageFileName = name, StorageBucket = "b", StoragePrefix = "p", MimeType = mime, SizeBytes = size, UploadedAt = DateTime.UtcNow });
                db.SaveChanges();
                return file;
            });

        Mock<IVideoToolRunner> tools = new();
        VideoToolResult Answer(IReadOnlyList<string> args)
        {
            if (args.Contains("-filters")) return new VideoToolResult(0, FfmpegFilters, string.Empty, false);
            if (args.Contains("filter=amix")) return new VideoToolResult(0, "... normalize ...", string.Empty, false);
            return FfmpegHook?.Invoke(args) ?? new VideoToolResult(0, string.Empty, string.Empty, false);
        }

        tools.Setup(t => t.RunFfmpegAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>())).ReturnsAsync((IReadOnlyList<string> a, TimeSpan _, CancellationToken _) => Answer(a));
        tools.Setup(t => t.RunFfmpegAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>())).ReturnsAsync((IReadOnlyList<string> a, TimeSpan _, CancellationToken _, Action<string> _) => Answer(a));
        if (FfprobeJson is not null)
        {
            tools.Setup(t => t.RunFfprobeAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>())).ReturnsAsync(new VideoToolResult(0, FfprobeJson, string.Empty, false));
        }

        Mock<IMediaProbe> probe = new();
        probe.Setup(p => p.ProbeAsync(It.IsAny<IMediaWorkspace>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IMediaWorkspace _, string path, CancellationToken _) => ProbeHook?.Invoke(path) ?? new MediaProbeResult(10, 30, 1, 1920, 1080, "h264", "aac", 48000));

        FilterListing.ResetAvailabilityCaches();

        IOptions<VideoEditingOptions> options = Options.Create(new VideoEditingOptions
        {
            ScratchPath = Path.Combine(Path.GetTempPath(), "family-render-tests", Guid.NewGuid().ToString("N")),
            MaxConcurrentJobs = 1,
            AnalyzeTimeoutSeconds = 60,
            CompileTimeoutSeconds = 120,
            WatermarkAssetPath = WatermarkAssetPath,
            CaptionFontsDir = CaptionFontsDir ?? Path.Combine(Path.GetTempPath(), "no-caption-fonts-" + Guid.NewGuid().ToString("N"))
        });

        RunTimelineStepConfig config = Config(new RunTimelineStepConfig(Version: 1, Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2), AnalysisStepOrder: 1));
        WorkflowStep step = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 4,
            StepType = StepType.VideoCompile,
            PlanConfigJson = JsonSerializer.Serialize(config, ConfigOptions)
        };
        WorkflowStep analyze = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 1,
            StepType = StepType.VideoAnalyze,
            VideoAnalyzeConfigJson = JsonSerializer.Serialize(new VideoAnalyzeStepConfig(Version: 1, Source: new VideoSourceRef(VideoSourceKind.PreviousStepOutput)), ConfigOptions)
        };
        List<StepOutputHistoryEntry> history =
        [
            new(0, "Render", "{}", OutputStorageKey: "projects/p/outputFiles/e/render.mp4", ArtifactStorageKey: null),
            new(1, "Analyze", "{}", OutputStorageKey: null, ArtifactStorageKey: RunTimelineReelFeatureTests.AnalysisKey),
            new(2, "StoryEditor", decisionJson)
        ];
        if (Voiceover is not null) history.Add(new StepOutputHistoryEntry(RunTimelineReelFeatureTests.VoiceoverStepOrder, "Voiceover", Voiceover));
        history.AddRange(ExtraHistory);
        StepExecutionContext context = new()
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = ProjectId, OrganizationId = OrganizationId },
            Step = step,
            AllSteps = [analyze, step, .. OtherSteps],
            AccumulatedOutput = decisionJson,
            StepOutputHistory = history,
            CurrentStepIndex = history.Count,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };

        _harness = new PlanToRenderHarness { Entitlements = Entitlements ?? new OrganizationEntitlementSet { Tier = "test", MaxOutputHeight = 4320 }, WatermarkAssetPath = WatermarkAssetPath, CaptionFontsDir = CaptionFontsDir, RealSource = RealSource, ArgvProbeFor = RenderProbeHook, ArgvProbe = ArgvProbe ?? new MediaProbeResult(10, 30, 1, 1920, 1080, "h264", "aac", 48000) };
        PlanToRenderRun run = await _harness.RunAsync(withFiles, context, workspace,
            scopes => new RunTimelinePlanner(tools.Object, probe.Object, workspace.Object, SeedProjectFiles(_scopes = scopes), options, new CapturingLogger(PlannerLog)));
        Run = run;
        return run;
    }

    public static IReadOnlyList<string> Graphs(PlanToRenderRun run) =>
        [.. run.FfmpegCalls.Select(a =>
        {
            List<string> list = [.. a];
            int at = list.IndexOf("-filter_complex");
            if (at >= 0 && at + 1 < list.Count) return list[at + 1];
            int script = list.IndexOf("-filter_complex_script");
            return script >= 0 && script + 1 < list.Count && File.Exists(list[script + 1]) ? File.ReadAllText(list[script + 1]) : string.Empty;
        }).Where(g => g.Length > 0)];

    private sealed class CapturingLogger(List<string> sink) : Microsoft.Extensions.Logging.ILogger<RunTimelinePlanner>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => logLevel >= Microsoft.Extensions.Logging.LogLevel.Warning;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) sink.Add(formatter(state, exception) + " " + exception);
        }
    }

    private IServiceScopeFactory SeedProjectFiles(IServiceScopeFactory scopes)
    {
        if (ProjectFiles.Count == 0) return scopes;
        using IServiceScope scope = scopes.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        foreach (ProjectWorkspaceFile file in ProjectFiles.Where(f => !db.ProjectFiles.Any(x => x.Id == f.Id)))
            db.ProjectFiles.Add(new ProjectFile { Id = file.Id, ProjectId = file.ProjectId, OriginalFileName = file.OriginalFileName, OriginalPath = file.OriginalFileName, Category = file.Category, StorageKey = file.StorageKey, StorageFileName = file.OriginalFileName, StorageBucket = "b", StoragePrefix = "p", MimeType = file.MimeType, SizeBytes = file.SizeBytes, UploadedAt = DateTime.UtcNow });
        db.SaveChanges();
        return scopes;
    }
}

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>What one plan-to-render run produced: the plan step's result, the run timeline it committed, and the render of that timeline.</summary>
/// <param name="Plan">The planner's step result (its output is the plan facts the render reads).</param>
/// <param name="Document">The run timeline head the render played, or null when the planner committed nothing.</param>
/// <param name="Render">The TimelineRender step result, or null when the plan did not complete.</param>
/// <param name="FfmpegCalls">Every ffmpeg argv the render ran, in order (argv mode and real-ffmpeg mode alike).</param>
/// <param name="Delivered">The local copy of the delivered film (real-ffmpeg mode only).</param>
internal sealed record PlanToRenderRun(
    StepExecutionResult Plan,
    EditTimeline? Document,
    StepExecutionResult? Render,
    IReadOnlyList<IReadOnlyList<string>> FfmpegCalls,
    string? Delivered)
{
    /// <summary>What the store answered each commit (dropped keys and reasons) and which anchors the run's resolver returns, for failure messages.</summary>
    public string Diagnostics { get; init; } = string.Empty;

    /// <summary>The text of every <c>textfile=</c> the render's ffmpeg calls named, read when each call ran (the render's scratch is gone by the time the run returns), by path.</summary>
    public IReadOnlyDictionary<string, string> TextFiles { get; init; } = new Dictionary<string, string>();

    /// <summary>Every action the plan committed, in commit order.</summary>
    public IReadOnlyList<TimelineAction> CommittedActions { get; init; } = [];

    /// <summary>The anchors the plan's last commit folded with (what the planner built).</summary>
    public ITimelineAnchors? PlannedAnchors { get; init; }

    /// <summary>The anchors the run's resolver rebuilds once the plan step is stored (what later refolds and scoped views fold with).</summary>
    public ITimelineAnchors? StoredAnchors { get; init; }

    /// <summary>The render's encode argv: the ffmpeg call that writes the delivered film (the last call with a <c>-filter_complex</c>).</summary>
    public IReadOnlyList<string> EncodeArgv =>
        FfmpegCalls.LastOrDefault(a => a.Contains("-filter_complex")) ?? FfmpegCalls.LastOrDefault() ?? [];

    /// <summary>The filter graph of <see cref="EncodeArgv"/>, or empty when it has none.</summary>
    public string FilterGraph
    {
        get
        {
            IReadOnlyList<string> argv = EncodeArgv;
            int at = argv.ToList().IndexOf("-filter_complex");
            if (at >= 0 && at + 1 < argv.Count) return argv[at + 1];
            int script = argv.ToList().IndexOf("-filter_complex_script");
            return script >= 0 && script + 1 < argv.Count && File.Exists(argv[script + 1]) ? File.ReadAllText(argv[script + 1]) : string.Empty;
        }
    }

    /// <summary>The plan output as JSON.</summary>
    public JsonElement PlanOutput => JsonDocument.Parse(Plan.Output).RootElement.Clone();
}

/// <summary>
/// Production's footage path, end to end: the real <see cref="RunTimelinePlanner"/> plans a seeded analysis artifact and decision and commits its
/// run timeline through the real <see cref="ShadowTimelineWriter"/> into the real <see cref="RunTimelineService"/> (folded by the real
/// <see cref="TimelineFold"/> over the artifact's <see cref="FootageAnchors"/>, which is what the footage anchors part resolves while the plan is
/// committing); then the real <see cref="TimelineRenderStepExecutor"/> renders the run timeline head with the plan output in the run history.
/// In argv mode every ffmpeg call is captured and answered with an empty success (the output file is written so the render can deliver it);
/// in real-ffmpeg mode the render runs the real ffmpeg on the sources the test supplies.
/// </summary>
internal sealed class PlanToRenderHarness : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "plan-to-render-" + Guid.NewGuid().ToString("N"));

    /// <summary>Real-ffmpeg mode when set: the local file every source storage key downloads as, chosen by key.</summary>
    public Func<string, string>? RealSource { get; init; }

    /// <summary>The probe answer for every file the render probes in argv mode.</summary>
    public MediaProbeResult ArgvProbe { get; init; } = new(10, 30, 1, 1920, 1080, "h264", "aac", 48000);

    /// <summary>The probe answer of one file the render probes in argv mode, by local path; null falls through to <see cref="ArgvProbe"/>.</summary>
    public Func<string, MediaProbeResult?>? ArgvProbeFor { get; init; }

    /// <summary>Project files the run uses besides the artifact's sources (an overlaid clip, a second film), seeded as user files keyed by their id.</summary>
    public IReadOnlyList<Guid> ExtraProjectFiles { get; init; } = [];

    /// <summary>The render step's config; the default renders the run timeline at the master preset and registers no project file.</summary>
    public TimelineRenderStepConfig RenderConfig { get; init; } = new(Guid.Empty, UseRunTimeline: true, Preset: TimelineRenderPreset.Master, RegisterProjectFile: false);

    /// <summary>The plan the run's organization is on; the default caps nothing and marks nothing.</summary>
    public OrganizationEntitlementSet Entitlements { get; init; } = new() { Tier = "test", MaxOutputHeight = 4320 };

    /// <summary>The watermark raster the render is configured with (<see cref="VideoEditingOptions.WatermarkAssetPath"/>); empty configures none.</summary>
    public string WatermarkAssetPath { get; init; } = string.Empty;

    /// <summary>The bundled caption fonts directory the render is configured with; null configures a missing one.</summary>
    public string? CaptionFontsDir { get; init; }

    public PlanToRenderHarness() => Directory.CreateDirectory(_work);

    private CompositionRootHarness? _root;

    public void Dispose()
    {
        _root?.Dispose();
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Plans <paramref name="planContext"/> with the planner <paramref name="createPlanner"/> builds over the harness's scope factory, then renders.
    /// The plan step is switched to the new engine (shadow timeline on, shadow only) and a run-timeline render is appended after it, as the new
    /// engine runs a footage recipe. Every source of <paramref name="artifact"/> must name its project file.
    /// </summary>
    private string PlanSalt => $"{Entitlements.Tier}|{Entitlements.MaxOutputHeight}|{WatermarkAssetPath}|{CaptionFontsDir}|{ExtraProjectFiles.Count}";

    public async Task<PlanToRenderRun> RunAsync(
        VideoAnalysisArtifact artifact, StepExecutionContext planContext, Mock<IProjectFileWorkspace> planWorkspace,
        Func<IServiceScopeFactory, RunTimelinePlanner> createPlanner)
    {
        string equivalenceTest = PlanEquivalence.CurrentTest();
        FilterListing.ResetAvailabilityCaches();
        Guid projectId = planContext.Execution.ProjectId;
        Guid organizationId = planContext.Execution.OrganizationId;
        if (planContext.Execution.WorkflowDefinitionId == Guid.Empty) planContext.Execution.WorkflowDefinitionId = Guid.NewGuid();
        Guid workflowId = planContext.Execution.WorkflowDefinitionId;
        Guid executionId = planContext.Execution.Id;

        IProjectFileWorkspace planFiles = planWorkspace.Object;
        planWorkspace.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns((Guid project, string key, string dest, long _, CancellationToken token) => planFiles.DownloadStorageKeyToFileAsync(project, key, dest, token));

        List<TimelineAction> committed = [];
        List<TimelineCommitResult> commits = [];
        List<ITimelineAnchors> plannedAnchors = [];
        string dbName = Guid.NewGuid().ToString();
        Mock<IOrganizationEntitlements> entitlements = new();
        entitlements.Setup(e => e.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<OrganizationEntitlementSet>(Entitlements));
        _root = CompositionRootHarness.Build("plan-to-render", (services, configuration) =>
        {
            services.AddWorkflowEngineServices(configuration);
            services.RemoveAll<DbContextOptions<WorkflowEngineDbContext>>();
            services.RemoveAll<IDbContextFactory<WorkflowEngineDbContext>>();
            services.RemoveAll<WorkflowEngineDbContext>();
            services.RemoveAll<IDbContextOptionsConfiguration<WorkflowEngineDbContext>>();
            services.AddDbContextFactory<WorkflowEngineDbContext>(o => o.UseInMemoryDatabase(dbName)
                .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning)));
            services.Replace(ServiceDescriptor.Singleton(planWorkspace.Object));
            services.Replace(ServiceDescriptor.Singleton(entitlements.Object));
            services.Replace(ServiceDescriptor.Singleton<IRunTimelineWriter>(sp => new RecordingWriter(sp.GetRequiredService<RunTimelineService>(), commits, plannedAnchors, committed)));
        });
        IServiceProvider provider = _root.Services;
        IServiceScopeFactory scopes = provider.GetRequiredService<IServiceScopeFactory>();
        ExecutionLeaseService lease = provider.GetRequiredService<ExecutionLeaseService>();
        IRunTimelineStore timeline = provider.GetRequiredService<IRunTimelineStore>();

        System.Text.Json.Nodes.JsonObject planConfig0 = System.Text.Json.Nodes.JsonNode.Parse(planContext.Step.PlanConfigJson!)!.AsObject();
        planConfig0["shadowTimeline"] = true;
        planConfig0["shadowOnly"] = true;
        planContext.Step.PlanConfigJson = planConfig0.ToJsonString();
        WorkflowStep render = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = planContext.Step.StepOrder + 1,
            StepType = StepType.TimelineRender,
            TimelineRenderConfigJson = JsonSerializer.Serialize(RenderConfig, TimelineRenderStepExecutor.ConfigJsonOptions)
        };
        planContext.AllSteps.Add(render);

        using (IServiceScope scope = provider.CreateScope())
        {
            WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
            db.Projects.Add(new Project { Id = projectId });
            DateTime started = DateTime.UtcNow.AddMinutes(-5);
            db.WorkflowExecutions.Add(new WorkflowExecution
            {
                Id = executionId,
                WorkflowDefinitionId = workflowId,
                ProjectId = projectId,
                OrganizationId = organizationId,
                LeaseOwner = lease.InstanceId,
                FirstStartedAt = started,
                StartedAt = started
            });
            db.WorkflowDefinitions.Add(new WorkflowDefinition { Id = workflowId, ProjectId = projectId, Name = "w", Kind = WorkflowDefinitionKind.Standard, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            foreach (WorkflowStep step in planContext.AllSteps)
            {
                step.WorkflowDefinitionId = workflowId;
                db.WorkflowSteps.Add(step);
                if (step.StepType != StepType.VideoAnalyze) continue;
                StepOutputHistoryEntry? analyzed = planContext.StepOutputHistory.LastOrDefault(h => h.StepOrder == step.StepOrder && h.ArtifactStorageKey != null);
                if (analyzed is null) continue;
                db.WorkflowStepResults.Add(new WorkflowStepResult
                {
                    Id = Guid.NewGuid(),
                    WorkflowExecutionId = executionId,
                    WorkflowStepId = step.Id,
                    Status = StepStatus.Completed,
                    Output = analyzed.Output,
                    ArtifactStorageKey = analyzed.ArtifactStorageKey,
                    ExecutedAt = started.AddMinutes(1)
                });
            }

            IEnumerable<(int Index, Guid? FileId)> files = (artifact.Sources ?? []).Select(s => (s.SourceIndex, s.ProjectFileId))
                .Concat(ExtraProjectFiles.Select((id, i) => (1000 + i, (Guid?)id)));
            foreach ((int index, Guid? file) in files)
            {
                if (file is not Guid fileId || db.ProjectFiles.Local.Any(f => f.Id == fileId)) continue;
                db.ProjectFiles.Add(new ProjectFile
                {
                    Id = fileId,
                    ProjectId = projectId,
                    OriginalFileName = $"source-{index}.mp4",
                    StorageKey = ReelBolt.Shared.ProjectFilePath.BuildStorageKey(projectId, "userFiles", null, $"source-{index}-{fileId:N}.mp4"),
                    MimeType = "video/mp4",
                    SizeBytes = 100
                });
            }

            foreach (ProjectWorkspaceFile listed in await planFiles.ListFilesAsync(projectId, CancellationToken.None) ?? [])
            {
                if (db.ProjectFiles.Local.Any(f => f.Id == listed.Id) || await db.ProjectFiles.AnyAsync(f => f.Id == listed.Id)) continue;
                db.ProjectFiles.Add(new ProjectFile
                {
                    Id = listed.Id,
                    ProjectId = projectId,
                    OriginalFileName = listed.OriginalFileName,
                    Category = listed.Category,
                    StorageKey = listed.StorageKey.StartsWith($"projects/{projectId:D}/", StringComparison.Ordinal)
                        ? listed.StorageKey
                        : ReelBolt.Shared.ProjectFilePath.BuildStorageKey(projectId, listed.Category, null, $"{listed.Id:N}-{listed.OriginalFileName}"),
                    MimeType = listed.MimeType,
                    SizeBytes = listed.SizeBytes
                });
            }

            await db.SaveChangesAsync();
        }

        RunTimelinePlanner planner = createPlanner(scopes);
        planWorkspace.Setup(w => w.RegisterStoredObjectAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(),
                It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .Returns(async (Guid project, string key, string name, string mime, long size, SummaryStatus _, FileIndexingStatus _, CancellationToken _, string category) =>
            {
                using IServiceScope registerScope = scopes.CreateScope();
                WorkflowEngineDbContext registerDb = registerScope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
                ProjectFile row = new() { Id = Guid.NewGuid(), ProjectId = project, OriginalFileName = name, StorageKey = key, MimeType = mime, SizeBytes = Math.Max(size, 1), Category = category };
                registerDb.ProjectFiles.Add(row);
                await registerDb.SaveChangesAsync();
                return new ProjectWorkspaceFile(row.Id, project, name, null, category, key, mime, row.SizeBytes, DateTime.UtcNow, null);
            });
        StepExecutionResult plan = await planner.PlanAsync(planContext);
        if (plan.Status == StepStatus.Completed) await StorePlanResultAsync(provider, planContext, plan);
        List<IReadOnlyList<string>> calls = [];
        Dictionary<string, string> textFiles = [];
        ITimelineAnchors resolved = await provider.GetRequiredService<ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors.ITimelineAnchorsResolver>()
            .ForExecutionAsync(executionId, projectId, CancellationToken.None);
        string diagnostics = $"resolver anchors: {resolved.GetType().Name}; commits: " + string.Join(" | ", commits.Select(c =>
            $"ok={c.Ok} refusal={c.Refusal} applied={c.Applied.Count} dropped=[{string.Join(", ", c.Dropped.Select(d => d.Id + ":" + d.Reason))}] violations=[{string.Join("; ", c.Violations ?? [])}]"));
        PlanEquivalence.Verify(artifact, planContext, PlanSalt + PlanEquivalence.Listing(planWorkspace), equivalenceTest, plan, committed);
        if (plan.Status != StepStatus.Completed) return new PlanToRenderRun(plan, null, null, calls, null) { Diagnostics = diagnostics, PlannedAnchors = plannedAnchors.LastOrDefault(), StoredAnchors = resolved, CommittedActions = committed };

        RunTimelineHead? head = await timeline.GetHeadAsync(executionId, CancellationToken.None);
        EditTimeline? document = head is null ? null : JsonSerializer.Deserialize<EditTimeline>(head.DocumentJson, EditTimelineJson.Options);

        string? delivered = null;
        Mock<IProjectFileWorkspace> workspace = new();
        workspace.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((Guid _, string key, string dest, CancellationToken _) =>
            {
                if (RealSource is not null) File.Copy(RealSource(key), dest, overwrite: true);
                else File.WriteAllBytes(dest, [0x00, 0x01, 0x02]);
                return Task.CompletedTask;
            });
        workspace.Setup(w => w.UploadArtifactAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .Returns((Guid _, string local, string name, string _, CancellationToken _, string _) =>
            {
                if (name.EndsWith(".mp4", StringComparison.Ordinal) && File.Exists(local))
                {
                    delivered = Path.Combine(_work, "delivered.mp4");
                    File.Copy(local, delivered, overwrite: true);
                }

                return Task.FromResult($"projects/{projectId:D}/outputFiles/{name}");
            });

        VideoEditingOptions options = new() { ScratchPath = Path.Combine(_work, "scratch"), CompileTimeoutSeconds = 120, MaxConcurrentJobs = 2, WatermarkAssetPath = WatermarkAssetPath, CaptionFontsDir = CaptionFontsDir ?? Path.Combine(_work, "no-caption-fonts") };
        IVideoToolRunner runner;
        IMediaProbe probe;
        if (RealSource is not null)
        {
            FfmpegVideoToolRunner real = new(options, NullLogger<FfmpegVideoToolRunner>.Instance);
            runner = new CapturingToolRunner(real, calls, textFiles);
            probe = new FfprobeMediaProbe(real, options, NullLogger<FfprobeMediaProbe>.Instance);
        }
        else
        {
            runner = new CapturingToolRunner(null, calls, textFiles);
            Mock<IMediaProbe> fake = new();
            fake.Setup(p => p.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((string path, CancellationToken _) => ArgvProbeFor?.Invoke(path) ?? ArgvProbe);
            fake.Setup(p => p.ProbeAsync(It.IsAny<IMediaWorkspace>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((IMediaWorkspace _, string path, CancellationToken _) => ArgvProbeFor?.Invoke(path) ?? ArgvProbe);
            probe = fake.Object;
        }

        TimelineRenderStepExecutor executor = new(runner, probe, workspace.Object, Options.Create(options), scopes, NullLogger<TimelineRenderStepExecutor>.Instance);
        List<StepOutputHistoryEntry> history = [.. planContext.StepOutputHistory, new StepOutputHistoryEntry(planContext.Step.StepOrder, "plan", plan.Output)];
        StepExecutionResult rendered = await executor.ExecuteAsync(new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = executionId, WorkflowDefinitionId = workflowId, ProjectId = projectId, OrganizationId = organizationId },
            Step = render,
            AllSteps = planContext.AllSteps,
            AccumulatedOutput = plan.Output,
            StepOutputHistory = history,
            CurrentStepIndex = planContext.AllSteps.IndexOf(render),
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        });

        return new PlanToRenderRun(plan, document, rendered, calls, delivered) { TextFiles = textFiles, Diagnostics = diagnostics, PlannedAnchors = plannedAnchors.LastOrDefault(), StoredAnchors = resolved, CommittedActions = committed };
    }

    private static async Task StorePlanResultAsync(IServiceProvider provider, StepExecutionContext planContext, StepExecutionResult plan)
    {
        using IServiceScope scope = provider.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        db.WorkflowStepResults.Add(new WorkflowStepResult
        {
            Id = planContext.StepResultId == Guid.Empty ? Guid.NewGuid() : planContext.StepResultId,
            WorkflowExecutionId = planContext.Execution.Id,
            WorkflowStepId = planContext.Step.Id,
            Status = StepStatus.Completed,
            Output = plan.Output,
            OutputJson = plan.Output,
            ExecutedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
    }

    private sealed class RecordingWriter(IRunTimelineWriter inner, List<TimelineCommitResult> commits, List<ITimelineAnchors> anchors, List<TimelineAction> actions) : IRunTimelineWriter
    {
        public Task<RunTimelineHead?> EnsureAsync(Guid executionId, string seedDocumentJson, CancellationToken ct) => inner.EnsureAsync(executionId, seedDocumentJson, ct);

        public async Task<TimelineCommitResult> CommitAsync(TimelineCommitRequest request, CancellationToken ct)
        {
            lock (actions) actions.AddRange(request.Actions);
            if (request.Anchors is ITimelineAnchors inFlight) lock (anchors) anchors.Add(inFlight);
            TimelineCommitResult result = await inner.CommitAsync(request, ct);
            string salt = request.Mode == TimelineBatchMode.Amend ? string.Empty : $"r|t{request.TurnIndex}|l{request.LoopSlot}|s{request.StationStep:N}|u{request.StationUseIndex}";
            Dictionary<string, TimelineAction> byKey = TimelineItemKeys.KeysFor(request.Actions, salt)
                .Zip(request.Actions).GroupBy(p => p.First).ToDictionary(g => g.Key, g => g.First().Second);
            TimelineActionDrop[] named = [.. result.Dropped.Select(d => byKey.TryGetValue(d.Id, out TimelineAction? a)
                ? d with { Id = $"{d.Id}({a.Kind} {a.Lane} [{string.Join(",", a.Ids)}])" } : d)];
            string sent = string.Join("; ", request.Actions.Select(a => $"{a.Kind} {a.Lane} [{string.Join(",", a.Ids)}] {string.Join(",", a.Words.Select(kv => kv.Key + "=" + kv.Value))}"));
            lock (commits) commits.Add(result with { Dropped = named, Violations = [.. result.Violations ?? [], "sent: " + sent] });
            return result;
        }

        public Task<TimelineSupersedeResult> SupersedeAsync(Guid executionId, Guid stepResultId, CancellationToken ct) => inner.SupersedeAsync(executionId, stepResultId, ct);
    }

    private sealed class CapturingToolRunner(IVideoToolRunner? inner, List<IReadOnlyList<string>> calls, Dictionary<string, string> textFiles) : IVideoToolRunner
    {
        private Task<VideoToolResult> Ffmpeg(IReadOnlyList<string> args, Func<IVideoToolRunner, Task<VideoToolResult>> real)
        {
            lock (calls)
            {
                calls.Add([.. args]);
                foreach (string arg in args)
                    foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(arg, "textfile='([^']+)'"))
                        if (File.Exists(m.Groups[1].Value)) textFiles[m.Groups[1].Value] = File.ReadAllText(m.Groups[1].Value);
            }

            return inner is null ? Task.FromResult(Fake(args)) : real(inner);
        }

        private static VideoToolResult Fake(IReadOnlyList<string> args)
        {
            string last = args.Count > 0 ? args[^1] : string.Empty;
            if (Path.IsPathRooted(last) && Path.GetDirectoryName(last) is { } dir && Directory.Exists(dir) && !File.Exists(last))
                File.WriteAllBytes(last, [0x00, 0x01, 0x02]);
            string stdout = args.Contains("-filters") ? FilterListing.Full : string.Empty;
            return new VideoToolResult(0, stdout, string.Empty, false);
        }

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) =>
            Ffmpeg(args, r => r.RunFfmpegAsync(args, timeout, ct));

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine) =>
            Ffmpeg(args, r => r.RunFfmpegAsync(args, timeout, ct, onStdOutLine));

        public Task<VideoToolResult> RunFfmpegAsync(IMediaWorkspace workspace, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) =>
            Ffmpeg(args, r => r.RunFfmpegAsync(workspace, args, timeout, ct));

        public Task<VideoToolResult> RunFfmpegAsync(IMediaWorkspace workspace, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine) =>
            Ffmpeg(args, r => r.RunFfmpegAsync(workspace, args, timeout, ct, onStdOutLine));

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, VideoToolPriority priority) =>
            Ffmpeg(args, r => r.RunFfmpegAsync(args, timeout, ct, priority));

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine, VideoToolPriority priority) =>
            Ffmpeg(args, r => r.RunFfmpegAsync(args, timeout, ct, onStdOutLine, priority));

        public Task<VideoToolResult> RunFfprobeAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) =>
            inner?.RunFfprobeAsync(args, timeout, ct) ?? Task.FromResult(new VideoToolResult(0, string.Empty, string.Empty, false));

        public Task<VideoToolResult> RunFfprobeAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, VideoToolPriority priority) =>
            inner?.RunFfprobeAsync(args, timeout, ct, priority) ?? Task.FromResult(new VideoToolResult(0, string.Empty, string.Empty, false));
    }
}

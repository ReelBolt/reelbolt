#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Amazon.S3;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Voiceover;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    private const string VoiceFamilyLineKeyPrefix = "projects/p/agentFiles/voiceover/lines/";
    private const int VoiceFamilyVoiceoverStepOrder = 3;
    private const int VoiceFamilyCompileStepOrder = 4;

    private static readonly string VoiceFamilyLineKeyA = VoiceFamilyLineKeyPrefix + new string('1', 64) + ".wav";
    private static readonly string VoiceFamilyLineKeyB = VoiceFamilyLineKeyPrefix + new string('2', 64) + ".wav";
    private static readonly string VoiceFamilyLineKeyC = VoiceFamilyLineKeyPrefix + new string('3', 64) + ".wav";

    private sealed record VoiceFamilyLine(string Id, double StartSec, double DurationSec, string? StorageKey, string Text = "A line spoken over the film.", string? AnchorId = null);

    private static VoiceFamilyLine VoiceLine(string id, double startSec, double durationSec, string? storageKey, string text = "A line spoken over the film.", string? anchorId = null) =>
        new(id, startSec, durationSec, storageKey, text, anchorId);

    private static string VoiceFamilyOutputJson(params VoiceFamilyLine[] lines)
    {
        JsonObject root = new()
        {
            ["view"] = new JsonObject
            {
                ["lines"] = new JsonArray([.. lines.Select(l =>
                {
                    JsonObject node = new()
                    {
                        ["id"] = l.Id,
                        ["startSec"] = l.StartSec,
                        ["durationSec"] = l.DurationSec,
                        ["status"] = "ok",
                        ["text"] = l.Text,
                        ["voiceId"] = "vendor-voice-1",
                        ["voiceProject"] = "library"
                    };
                    if (l.StorageKey is not null) node["storageKey"] = l.StorageKey;
                    if (l.AnchorId is not null) node["anchorId"] = l.AnchorId;
                    return (JsonNode)node;
                })])
            },
            ["meta"] = new JsonObject { ["voice"] = new JsonObject { ["remoteVoiceId"] = "vendor-voice-1" } }
        };
        return root.ToJsonString();
    }

    private static string VoiceFamilyDigest(string storageKey) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(storageKey)))[..32].ToLowerInvariant();

    private static StepExecutionContext CreateVoiceFamilyContext(
        VideoAnalysisArtifact artifact,
        string decisionJson,
        string voiceoverJson,
        Func<RunTimelineStepConfig, RunTimelineStepConfig> configure,
        out Mock<IProjectFileWorkspace> workspace,
        bool linesAvailable = true,
        Func<string, byte[]>? lineBytes = null,
        int? voiceoverStepOrder = VoiceFamilyVoiceoverStepOrder,
        IReadOnlyList<StepOutputHistoryEntry>? extraHistory = null)
    {
        Mock<IProjectFileWorkspace> files = new();
        workspace = files;
        string artifactJson = JsonSerializer.Serialize(artifact, ArtifactOptions());

        files.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), AnalysisKey, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, _, destPath, _) =>
            {
                File.WriteAllText(destPath, artifactJson);
                return Task.CompletedTask;
            });
        files.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), SourceVideoKey, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, _, destPath, _) =>
            {
                File.WriteAllBytes(destPath, [0x00, 0x01, 0x02]);
                return Task.CompletedTask;
            });
        files.Setup(w => w.ListFilesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ProjectWorkspaceFile>());

        var lineDownload = files.Setup(w => w.DownloadStorageKeyToFileAsync(
            It.IsAny<Guid>(), It.Is<string>(k => k.Contains("/agentFiles/voiceover/", StringComparison.Ordinal)), It.IsAny<string>(), It.IsAny<CancellationToken>()));
        if (linesAvailable)
        {
            lineDownload.Returns<Guid, string, string, CancellationToken>((_, key, destPath, _) =>
            {
                File.WriteAllBytes(destPath, lineBytes?.Invoke(key) ?? TestToneWav());
                return Task.CompletedTask;
            });
        }
        else
        {
            lineDownload.ThrowsAsync(new AmazonS3Exception("NoSuchKey") { StatusCode = HttpStatusCode.NotFound, ErrorCode = "NoSuchKey" });
        }

        RunTimelineStepConfig config = new(
            Version: 1,
            Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2),
            AnalysisStepOrder: 1,
            EnableVoiceover: true,
            VoiceoverStepOrder: voiceoverStepOrder);
        config = configure(config);

        WorkflowStep step = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = VoiceFamilyCompileStepOrder,
            StepType = StepType.VideoCompile,
            PlanConfigJson = JsonSerializer.Serialize(config, ConfigOptions())
        };
        WorkflowStep analyzeStep = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 1,
            StepType = StepType.VideoAnalyze,
            VideoAnalyzeConfigJson = JsonSerializer.Serialize(new VideoAnalyzeStepConfig(Version: 1, Source: new VideoSourceRef(VideoSourceKind.PreviousStepOutput)), ConfigOptions())
        };
        List<StepOutputHistoryEntry> history =
        [
            new(0, "Render", "{}", OutputStorageKey: SourceVideoKey, ArtifactStorageKey: null),
            new(1, "Analyze", "{}", OutputStorageKey: null, ArtifactStorageKey: AnalysisKey),
            new(2, "StoryEditor", decisionJson, OutputStorageKey: null, ArtifactStorageKey: null),
            new(VoiceFamilyVoiceoverStepOrder, "Voiceover", voiceoverJson, OutputStorageKey: null, ArtifactStorageKey: null),
            .. extraHistory ?? []
        ];
        return new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = ProjectId },
            Step = step,
            AllSteps = [analyzeStep, step],
            AccumulatedOutput = decisionJson,
            StepOutputHistory = history,
            CurrentStepIndex = history.Count,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };
    }

    private static async Task<PlanToRenderRun> RunVoiceFamilyAsync(
        VideoAnalysisArtifact artifact,
        string decisionJson,
        string voiceoverJson,
        Func<RunTimelineStepConfig, RunTimelineStepConfig>? configure = null,
        bool linesAvailable = true,
        Func<string, string>? realSource = null,
        Func<string, byte[]>? lineBytes = null,
        TimelineRenderStepConfig? renderConfig = null,
        Action<Mock<IProjectFileWorkspace>>? configureWorkspace = null,
        MediaProbeResult? argvProbe = null,
        Action<WorkflowEngineDbContext, StepExecutionContext>? seedRunDatabase = null,
        IVoiceLineFiles? registrar = null,
        List<string>? uploadedLineNames = null,
        IReadOnlyList<StepOutputHistoryEntry>? extraHistory = null,
        Action<PlanToRenderRun>? inspect = null,
        bool xfadeAvailable = false)
    {
        artifact = WithSourceFile(artifact);
        StepExecutionContext context = CreateVoiceFamilyContext(
            artifact, decisionJson, voiceoverJson,
            cfg => (configure ?? (c => c))(cfg with { PrePaddingMs = 0, PostPaddingMs = 0 }),
            out Mock<IProjectFileWorkspace> workspace, linesAvailable, lineBytes, extraHistory: extraHistory);
        configureWorkspace?.Invoke(workspace);
        using PlanToRenderHarness harness = new()
        {
            RealSource = realSource,
            RenderConfig = renderConfig ?? new TimelineRenderStepConfig(Guid.Empty, UseRunTimeline: true, Preset: TimelineRenderPreset.Master, RegisterProjectFile: false),
            ArgvProbe = argvProbe ?? new MediaProbeResult(10, 30, 1, 1920, 1080, "h264", "aac", 48000)
        };
        PlanToRenderRun result = await harness.RunAsync(artifact, context, workspace, scopes =>
        {
            IServiceScopeFactory plannerScopes = registrar is null ? scopes : new VoiceFamilyScopeFactory(scopes, registrar);
            RunTimelinePlanner.ResetXfadeAvailabilityCacheForTests();
            RunTimelinePlanner planner = CreateExecutor(
                workspace, scopeFactory: plannerScopes,
                configureToolRunner: xfadeAvailable
                    ? tools => tools.Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                        .ReturnsAsync(new VideoToolResult(0, "... drawtext perspective alphamerge xfade acrossfade colorbalance colorlevels hue eq ...", string.Empty, false))
                    : null);
            RegisterVoiceLinesInTheRunDatabase(workspace, scopes, uploadedLineNames);
            if (seedRunDatabase is not null)
            {
                using IServiceScope seedScope = scopes.CreateScope();
                WorkflowEngineDbContext seedDb = seedScope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
                seedRunDatabase(seedDb, context);
                seedDb.SaveChanges();
            }

            return planner;
        });
        inspect?.Invoke(result);
        return result;
    }

    private sealed class VoiceFamilyScopeFactory(IServiceScopeFactory inner, IVoiceLineFiles registrar) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope(inner.CreateScope(), registrar);

        private sealed class Scope(IServiceScope inner, IVoiceLineFiles registrar) : IServiceScope
        {
            public IServiceProvider ServiceProvider { get; } = new Provider(inner.ServiceProvider, registrar);

            public void Dispose() => inner.Dispose();
        }

        private sealed class Provider(IServiceProvider inner, IVoiceLineFiles registrar) : IServiceProvider
        {
            public object? GetService(Type serviceType) => serviceType == typeof(IVoiceLineFiles) ? registrar : inner.GetService(serviceType);
        }
    }

    private sealed class VoiceFamilyRegistrar(Func<IReadOnlyList<VoiceLineToRegister>, IReadOnlyDictionary<string, VoiceLineRegistration>> register) : IVoiceLineFiles
    {
        public int Calls { get; private set; }

        public List<VoiceLineToRegister> Requested { get; } = [];

        public Task<IReadOnlyDictionary<string, Guid>> RegisterAsync(Guid projectId, IReadOnlyList<VoiceLineToRegister> lines, CancellationToken ct, Guid? initiatedByUserId = null) =>
            Task.FromResult<IReadOnlyDictionary<string, Guid>>(register(lines).ToDictionary(r => r.Key, r => r.Value.FileId, StringComparer.Ordinal));

        public Task<IReadOnlyDictionary<string, VoiceLineRegistration>> RegisterWithVoicesAsync(
            Guid projectId, IReadOnlyList<VoiceLineToRegister> lines, CancellationToken ct, Guid? initiatedByUserId = null)
        {
            Calls++;
            Requested.AddRange(lines);
            return Task.FromResult(register(lines));
        }
    }

    private static void RegisterVoiceLinesInTheRunDatabase(Mock<IProjectFileWorkspace> workspace, IServiceScopeFactory scopes, List<string>? uploadedLineNames)
    {
        workspace
            .Setup(w => w.UploadArtifactAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync((Guid projectId, string _, string name, string _, CancellationToken _, string category) =>
            {
                uploadedLineNames?.Add(name);
                return $"projects/{projectId:D}/{category}/{name}";
            });
        workspace
            .Setup(w => w.RegisterStoredObjectAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(),
                It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .Returns(async (Guid projectId, string key, string fileName, string mime, long size, SummaryStatus _, FileIndexingStatus _, CancellationToken ct, string category) =>
            {
                Guid id = Guid.NewGuid();
                using IServiceScope scope = scopes.CreateScope();
                WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
                db.ProjectFiles.Add(new ProjectFile { Id = id, ProjectId = projectId, OriginalFileName = fileName, StorageKey = key, MimeType = mime, SizeBytes = size });
                await db.SaveChangesAsync(ct);
                return new ProjectWorkspaceFile(id, projectId, fileName, null, category, key, mime, size, DateTime.UnixEpoch, null);
            });
    }

    private static JsonElement VoiceFamilyNode(PlanToRenderRun run)
    {
        run.PlanOutput.TryGetProperty("voiceover", out JsonElement voiceover).Should().BeTrue($"the plan output must carry a voiceover node: {run.Plan.Output} {run.Diagnostics}");
        return voiceover;
    }

    private static JsonElement VoiceFamilyFit(PlanToRenderRun run)
    {
        JsonElement voiceover = VoiceFamilyNode(run);
        voiceover.TryGetProperty("fit", out JsonElement fit).Should().BeTrue($"the voiceover node must carry its fit roll-up: {voiceover.GetRawText()}");
        return fit;
    }

    private static IEnumerable<JsonElement> VoiceFamilyLines(PlanToRenderRun run) => VoiceFamilyNode(run).GetProperty("lines").EnumerateArray();

    private static JsonElement VoiceFamilySingleLine(PlanToRenderRun run)
    {
        List<JsonElement> lines = VoiceFamilyLines(run).ToList();
        lines.Should().HaveCount(1, $"this fixture declares exactly one line: {VoiceFamilyNode(run).GetRawText()}");
        return lines[0];
    }

    private static void VoiceFamilyRenderCompleted(PlanToRenderRun run)
    {
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.ErrorDetails ?? run.Plan.Output + " " + run.Diagnostics);
        run.Render.Should().NotBeNull(run.Diagnostics);
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
    }
}

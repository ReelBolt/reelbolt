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
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.Shared.Workflows.RunTimeline.Tools;
using ReelBolt.WorkflowEngine.Agents;
using ReelBolt.WorkflowEngine.Agents.Tools;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The dailies room is a DECISION SOURCE, never a lane writer: its moderator's <c>TakeSelectionOutput</c> must reach the run
/// timeline exactly as the same decision from a solo <c>TakeSelector</c> does. The room's chat is never authoritative, and the
/// compile reads a room step's output by its shape, not by the step type that produced it. These tests compile and fold the
/// same decision twice (solo source vs room source) and compare the resolved result, and they cover the room's failure paths
/// so a room that renders identically cannot fail differently.
/// </summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class DailiesRoomDecisionParityTests
{
    private const int W = 320, H = 240;
    private const int CompileStepOrder = 6;
    private const int TakeSelectionStepOrder = 5;
    private const int ManifestStepOrder = 3;

    private static readonly Guid ProjectId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    private static readonly Guid ExecutionId = Guid.Parse("99999999-8888-7777-6666-555555555555");
    private static readonly Guid FilmFile = Guid.Parse("aaaaaaaa-0000-4000-8000-0000000000e9");

    private static string Key(params string[] parts) => string.Join("/", ["projects", "p", .. parts]);

    private static string AnalysisKey => Key("agentFiles", "video-analysis", "e", "step-1-analysis.json");
    private static string SourceVideoKey => Key("outputFiles", "e", "render.mp4");
    private static string ManifestKey => Key("agentFiles", "video-analysis", "e", "step-3-generated-clips.json");
    private static string EdlKey => Key("agentFiles", "video-analysis", "e", "step-6-edl.json");

    private static string ClipKey(string clipId) => $"projects/{ProjectId}/agentFiles/generated/e/step-3-{clipId}.mp4";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions ConfigJson = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private static readonly TranslatorAuthor Author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));

    private static string SelectionJson(params string[] takeIds) => JsonSerializer.Serialize(new
    {
        selected = takeIds.Select(id => new { takeId = id, reason = "test" }),
        planRationale = "test"
    }, Web);

    private static string ViewJson() => JsonSerializer.Serialize(new
    {
        view = new
        {
            sources = new object[]
            {
                new { src = 0, durationSec = 1.0, clipId = "v1t1", shots = new[] { new { id = "s0", startSec = 0.0, endSec = 1.0 } } },
                new { src = 1, durationSec = 1.0, clipId = "v1t2", shots = new[] { new { id = "s0", startSec = 0.0, endSec = 1.0 } } },
                new { src = 2, durationSec = 1.0, clipId = "v2t1", shots = new[] { new { id = "s1", startSec = 0.0, endSec = 1.0 } } },
                new { src = 3, durationSec = 1.0, clipId = "v2t2", shots = new[] { new { id = "s1", startSec = 0.0, endSec = 1.0 } } }
            }
        },
        meta = new { offeredIdCount = 4 }
    }, Web);

    private static string DecisionJson() => JsonSerializer.Serialize(new
    {
        keep = new[]
        {
            new { fromId = "s0", toId = "s0", reason = "keep" },
            new { fromId = "s1", toId = "s1", reason = "keep" }
        },
        editRationale = "test",
        suggestedTitle = "Test"
    }, Web);

    private static VideoAnalysisArtifact Artifact(bool withSources = false)
    {
        VideoAnalysisMedia media = new(2, 30, 1, W, H, "h264", "aac");
        return new VideoAnalysisArtifact(
            Version: 1,
            Media: media,
            Shots: [new VideoAnalysisShot("s0", 0.0, 1.0), new VideoAnalysisShot("s1", 1.0, 2.0)],
            SilenceSpans: [],
            Segments: [],
            Words: [],
            OfferedIds: ["s0", "s1"],
            Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: withSources ? [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: FilmFile)] : null);
    }

    private static JsonObject Take(string clipId, int shotIndex, int take, string anchor) => new()
    {
        ["clipId"] = clipId,
        ["shotIndex"] = shotIndex,
        ["take"] = take,
        ["purpose"] = "Cutaway",
        ["anchor"] = anchor,
        ["status"] = "succeeded",
        ["storageKey"] = ClipKey(clipId),
        ["durationSeconds"] = 1,
        ["duration"] = "Short"
    };

    private static string ManifestJson() => JsonSerializer.Serialize(new
    {
        version = 1,
        planStepOrder = ManifestStepOrder,
        analysisStepOrder = 1,
        takes = 2,
        clips = new object[]
        {
            Take("v1t1", 0, 1, "s0"),
            Take("v1t2", 0, 2, "s0"),
            Take("v2t1", 1, 1, "s1"),
            Take("v2t2", 1, 2, "s1")
        }
    }, Web);

    private static VideoCompileStepConfig CompileConfig(bool shadowOnly) => new VideoCompileStepConfig(
        Version: 1,
        Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2),
        AnalysisStepOrder: 1,
        EnableGeneratedClips: true,
        GeneratedClips: new ExtractInputRef(ExtractInputSource.Step, StepOrder: ManifestStepOrder),
        TakeSelection: new ExtractInputRef(ExtractInputSource.Step, StepOrder: TakeSelectionStepOrder),
        MaxGeneratedClips: 8) with
    {
        Mode = VideoCompileMode.Reencode,
        PrePaddingMs = 0,
        PostPaddingMs = 0,
        ShadowTimeline = shadowOnly,
        ShadowOnly = shadowOnly
    };

    private sealed record RoomRun(StepExecutionResult Result, string Output);

    private static async Task<RoomRun> RunRoomAsync(
        string selectionJson,
        DailiesRoomStepConfig config,
        Action<Mock<IAgentChatClientProvider>>? setupChatClients = null,
        Action<Mock<IReelBoltAgent>>? setupSolo = null,
        bool newEngine = false,
        Action<bool>? observedHost = null)
    {
        var chatClients = new Mock<IAgentChatClientProvider>();
        var toolProvider = new Mock<IAgentToolProvider>();
        toolProvider.Setup(t => t.GetTools(It.IsAny<AgentType>())).Returns(Array.Empty<AIFunction>());
        var agentRegistry = new Mock<IAgentRegistry>();
        var workspace = new Mock<IProjectFileWorkspace>();
        IWorkflowExecutionContextAccessor accessor = new WorkflowExecutionContextAccessor();

        var director = new Mock<IReelBoltAgent>();
        director.Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                observedHost?.Invoke(TimelineStepAmbient.Host is not null);
                return Task.FromResult(new AgentRunResult { Output = selectionJson, Success = true });
            });
        agentRegistry.Setup(r => r.GetByType(AgentType.DailiesDirector, It.IsAny<Guid?>())).Returns(director.Object);

        var solo = new Mock<IReelBoltAgent>();
        solo.Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentRunResult { Output = selectionJson, Success = true });
        setupSolo?.Invoke(solo);
        agentRegistry.Setup(r => r.GetByType(AgentType.TakeSelector, null)).Returns(solo.Object);

        setupChatClients?.Invoke(chatClients);
        if (setupChatClients is null)
        {
            chatClients.Setup(c => c.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CannedChatClient("v1t2 holds the warmer look across the cut."));
        }

        var step = new WorkflowStep
        {
            Id = Guid.NewGuid(),
            StepOrder = 4,
            StepType = StepType.DailiesRoom,
            DailiesRoomConfigJson = JsonSerializer.Serialize(config, ConfigJson)
        };
        var context = new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = ProjectId },
            Step = step,
            AllSteps = newEngine
                ? [step, new WorkflowStep
                    {
                        Id = Guid.NewGuid(),
                        StepOrder = 9,
                        StepType = StepType.TimelineRender,
                        TimelineRenderConfigJson = """{"version":1,"useRunTimeline":true}"""
                    }]
                : [step],
            AccumulatedOutput = ViewJson(),
            StepOutputHistory = [new StepOutputHistoryEntry(1, "Analyze", ViewJson())],
            CurrentStepIndex = 3,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };

        var executor = new DailiesRoomStepExecutor(
            chatClients.Object, toolProvider.Object, agentRegistry.Object, workspace.Object,
            accessor, NullLogger<DailiesRoomStepExecutor>.Instance, null!, null, null, null);
        StepExecutionResult result = await executor.ExecuteAsync(context);
        return new RoomRun(result, result.Output);
    }

    private static DailiesRoomStepConfig RoomConfig(bool fallbackToSolo = true) =>
        new(View: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 1), Rounds: 1, MaxTurns: 2,
            PersistTranscript: false, FallbackToSoloSelector: fallbackToSolo);

    private sealed record CompileRun(StepExecutionResult Result, string Output, string? Edl);

    private static async Task<CompileRun> CompileAsync(
        string takeSelectionJson, StepType sourceType, bool shadowOnly,
        IVideoToolRunner? realRunner = null, IMediaProbe? realProbe = null, IOptions<VideoEditingOptions>? realOptions = null,
        Func<string, string>? generatedClipSource = null, string? realSource = null, string? outputCopy = null)
    {
        VideoCompileStepExecutor.ResetDrawtextAvailabilityCacheForTests();
        VideoCompileStepExecutor.ResetAmixNormalizeCacheForTests();
        ScreenInsertResolver.ResetPerspectiveAvailabilityCacheForTests();
        VideoCompileStepExecutor.ResetColorGradeFiltersCacheForTests();
        VideoCompileStepExecutor.ResetXfadeAvailabilityCacheForTests();

        string artifactJson = JsonSerializer.Serialize(Artifact(), ConfigJson);
        string manifestJson = ManifestJson();

        var files = new Mock<IProjectFileWorkspace>();
        files.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), AnalysisKey, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, _, dest, _) => { File.WriteAllText(dest, artifactJson); return Task.CompletedTask; });
        files.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), SourceVideoKey, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, _, dest, _) =>
            {
                if (realSource is not null) File.Copy(realSource, dest, overwrite: true);
                else File.WriteAllBytes(dest, [0x00, 0x01, 0x02]);
                return Task.CompletedTask;
            });
        files.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), ManifestKey, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, _, dest, _) => { File.WriteAllText(dest, manifestJson); return Task.CompletedTask; });
        files.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.Is<string>(k => k.StartsWith($"projects/{ProjectId}/agentFiles/generated/", StringComparison.Ordinal)),
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, key, dest, _) =>
            {
                if (generatedClipSource is not null) File.Copy(generatedClipSource(key), dest, overwrite: true);
                else File.WriteAllBytes(dest, [0x0A, 0x0B, 0x0C]);
                return Task.CompletedTask;
            });
        files.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, long, CancellationToken>((_, key, dest, _, _) =>
            {
                if (key == AnalysisKey) File.WriteAllText(dest, artifactJson);
                else if (key == ManifestKey) File.WriteAllText(dest, manifestJson);
                else if (key == SourceVideoKey)
                {
                    if (realSource is not null) File.Copy(realSource, dest, overwrite: true);
                    else File.WriteAllBytes(dest, [0x00, 0x01, 0x02]);
                }
                else if (generatedClipSource is not null) File.Copy(generatedClipSource(key), dest, overwrite: true);
                else File.WriteAllBytes(dest, [0x0A, 0x0B, 0x0C]);
                return Task.CompletedTask;
            });

        string? edl = null;
        files.Setup(w => w.UploadArtifactAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .Callback<Guid, string, string, string, CancellationToken, string>((_, path, _, _, _, _) =>
            {
                if (path.EndsWith("edl.json", StringComparison.OrdinalIgnoreCase)) edl = File.ReadAllText(path);
            })
            .ReturnsAsync(EdlKey);
        files.SetupRegisteredRenderPublish(
            onPublishedLocalPath: outputCopy is null ? null : p => File.Copy(p, outputCopy, overwrite: true));

        IVideoToolRunner runner;
        IMediaProbe probe;
        if (realRunner is not null)
        {
            runner = realRunner;
            probe = realProbe!;
        }
        else
        {
            var tools = new Mock<IVideoToolRunner>();
            tools.Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VideoToolResult(0, "... drawtext perspective alphamerge colorbalance colorlevels hue eq ...", string.Empty, false));
            tools.Setup(t => t.RunFfprobeAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VideoToolResult(0, ProbeJson, string.Empty, false));
            tools.Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => !a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VideoToolResult(0, string.Empty, string.Empty, false));
            tools.Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => !a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
                .ReturnsAsync(new VideoToolResult(0, string.Empty, string.Empty, false));
            runner = tools.Object;

            var mediaProbe = new Mock<IMediaProbe>();
            mediaProbe.Setup(p => p.ProbeAsync(It.IsAny<IMediaWorkspace>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new MediaProbeResult(2, 30, 1, W, H, "h264", "aac", 48000));
            probe = mediaProbe.Object;
        }

        var options = realOptions ?? Options.Create(new VideoEditingOptions
        {
            ScratchPath = Path.Combine(Path.GetTempPath(), "dailiesroom-parity-" + Guid.NewGuid().ToString("N")),
            MaxConcurrentJobs = 1,
            AnalyzeTimeoutSeconds = 60,
            CompileTimeoutSeconds = 120
        });

        var compileStep = new WorkflowStep
        {
            Id = Guid.NewGuid(),
            StepOrder = CompileStepOrder,
            StepType = StepType.VideoCompile,
            VideoCompileConfigJson = JsonSerializer.Serialize(CompileConfig(shadowOnly), ConfigJson)
        };
        var analyzeStep = new WorkflowStep
        {
            Id = Guid.NewGuid(),
            StepOrder = 1,
            StepType = StepType.VideoAnalyze,
            VideoAnalyzeConfigJson = JsonSerializer.Serialize(
                new VideoAnalyzeStepConfig(Version: 1, Source: new VideoSourceRef(VideoSourceKind.PreviousStepOutput)), ConfigJson)
        };
        var sourceStep = new WorkflowStep
        {
            Id = Guid.NewGuid(),
            StepOrder = TakeSelectionStepOrder,
            StepType = sourceType,
            AgentDefinitionId = sourceType == StepType.Agent ? Guid.NewGuid() : Guid.Empty
        };

        List<StepOutputHistoryEntry> history =
        [
            new(0, "Render", "{}", OutputStorageKey: SourceVideoKey, ArtifactStorageKey: null),
            new(1, "Analyze", "{}", OutputStorageKey: null, ArtifactStorageKey: AnalysisKey),
            new(2, "StoryEditor", DecisionJson(), OutputStorageKey: null, ArtifactStorageKey: null),
            new(ManifestStepOrder, "VideoGenerate", "{}", OutputStorageKey: null, ArtifactStorageKey: ManifestKey),
            new(TakeSelectionStepOrder, sourceType == StepType.DailiesRoom ? "DailiesRoom" : "TakeSelector", takeSelectionJson,
                OutputStorageKey: null, ArtifactStorageKey: null)
        ];

        var executor = new VideoCompileStepExecutor(
            runner, probe, files.Object, new Mock<IServiceScopeFactory>().Object, options,
            NullLogger<VideoCompileStepExecutor>.Instance);

        StepExecutionResult result = await executor.ExecuteAsync(new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = ExecutionId, ProjectId = ProjectId },
            Step = compileStep,
            AllSteps = [analyzeStep, sourceStep, compileStep],
            AccumulatedOutput = takeSelectionJson,
            StepOutputHistory = history,
            CurrentStepIndex = history.Count,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        });
        return new CompileRun(result, result.Output, edl);
    }

    private const string ProbeJson = """
        { "streams": [ { "codec_type": "video", "codec_name": "h264", "width": 320, "height": 240,
          "r_frame_rate": "30/1", "duration": "2" } ], "format": { "duration": "2" } }
        """;

    private static JsonObject GeneratedClipsNode(string output) =>
        (JsonObject)((JsonObject)JsonNode.Parse(output)!)["generatedClips"]!;

    private static string[] SelectedTakeIds(string output) =>
        GeneratedClipsNode(output)["takeSelection"]!["selectedTakeIds"]!.AsArray()
            .Select(n => n!.GetValue<string>()).ToArray();

    private static string RoomDecisionBytes(string output)
    {
        JsonObject node = (JsonObject)JsonNode.Parse(output)!;
        node.Remove("room");
        return node.ToJsonString(Web);
    }

    private static Guid ClipFileId(string key) => key.Contains("v1t2", StringComparison.Ordinal)
        ? Guid.Parse("00000000-0000-4000-8000-000000000012")
        : key.Contains("v2t2", StringComparison.Ordinal)
            ? Guid.Parse("00000000-0000-4000-8000-000000000022")
            : Guid.Parse("00000000-0000-4000-8000-0000000000ff");

    private sealed record Resolved(StepExecutionResult Result, IReadOnlyList<AnchorResolvedSpan> Spans, IReadOnlyList<TimelineAction> Actions);

    private static async Task<Resolved> ResolveAsync(string takeSelectionJson)
    {
        var files = new Mock<IProjectFileWorkspace>();
        files.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, long, CancellationToken>((_, key, dest, _, _) =>
            {
                if (key == AnalysisKey) File.WriteAllText(dest, JsonSerializer.Serialize(Artifact(withSources: true), ConfigJson));
                else if (key == ManifestKey) File.WriteAllText(dest, ManifestJson());
                else File.WriteAllBytes(dest, [0x00, 0x01]);
                return Task.CompletedTask;
            });
        files.Setup(w => w.RegisterStoredObjectAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<long>(), It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync((Guid projectId, string key, string fileName, string mime, long size, SummaryStatus _,
                FileIndexingStatus _, CancellationToken _, string category) =>
                new ProjectWorkspaceFile(ClipFileId(key), projectId, fileName, null, category, key, mime, size, DateTime.UnixEpoch, null));

        var probe = new Mock<IMediaProbe>();
        probe.Setup(p => p.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaProbeResult(1, 30, 1, W, H, "h264", null, null));

        List<TimelineAction> actions = [];
        var writer = new Mock<IRunTimelineWriter>();
        writer.Setup(w => w.EnsureAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, CancellationToken>((execution, seed, _) => Task.FromResult(new RunTimelineHead(execution, ProjectId, 0, 1, seed)));
        writer.Setup(w => w.CommitAsync(It.IsAny<TimelineCommitRequest>(), It.IsAny<CancellationToken>()))
            .Returns<TimelineCommitRequest, CancellationToken>((request, _) =>
            {
                actions.AddRange(request.Actions);
                return Task.FromResult(new TimelineCommitResult(true, TimelineItemKeys.KeysFor(request.Actions), [], 1));
            });

        var provider = new Mock<IServiceProvider>();
        provider.Setup(p => p.GetService(typeof(IRunTimelineWriter))).Returns(writer.Object);
        provider.Setup(p => p.GetService(typeof(ShadowAnchorsRegistry))).Returns(new ShadowAnchorsRegistry());
        provider.Setup(p => p.GetService(typeof(IMediaProbe))).Returns(probe.Object);
        var scope = new Mock<IServiceScope>();
        scope.Setup(s => s.ServiceProvider).Returns(provider.Object);
        var factory = new Mock<IServiceScopeFactory>();
        factory.Setup(f => f.CreateScope()).Returns(scope.Object);

        var step = new WorkflowStep
        {
            Id = Guid.NewGuid(),
            StepOrder = CompileStepOrder,
            StepType = StepType.ResolveRunTimeline,
            VideoCompileConfigJson = JsonSerializer.Serialize(CompileConfig(shadowOnly: false), ConfigJson)
        };
        var context = new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = ProjectId },
            Step = step,
            AllSteps = [step],
            AccumulatedOutput = takeSelectionJson,
            StepOutputHistory =
            [
                new StepOutputHistoryEntry(1, "Analyze", "{}", OutputStorageKey: null, ArtifactStorageKey: AnalysisKey),
                new StepOutputHistoryEntry(2, "StoryEditor", DecisionJson()),
                new StepOutputHistoryEntry(ManifestStepOrder, "VideoGenerate", "{}", OutputStorageKey: null, ArtifactStorageKey: ManifestKey),
                new StepOutputHistoryEntry(TakeSelectionStepOrder, "TakeSelection", takeSelectionJson)
            ],
            CurrentStepIndex = 3,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };

        var executor = new ResolveRunTimelineStepExecutor(files.Object, factory.Object, NullLogger<ResolveRunTimelineStepExecutor>.Instance);
        StepExecutionResult result = await executor.ExecuteAsync(context);
        IReadOnlyList<AnchorResolvedSpan> spans = RunTimelineResolvedSpans.Read(result.Output) ?? [];
        return new Resolved(result, spans, actions);
    }

    private static string ActionsJson(IReadOnlyList<TimelineAction> actions) => JsonSerializer.Serialize(
        actions.Select(a => new
        {
            a.Kind,
            a.Lane,
            Ids = a.Ids.ToArray(),
            Words = a.Words.OrderBy(w => w.Key, StringComparer.Ordinal).Select(w => $"{w.Key}={w.Value}").ToArray(),
            a.Text,
            a.Reason,
            a.AuthorAgent
        }));

    private static string SpansJson(IReadOnlyList<AnchorResolvedSpan> spans) => JsonSerializer.Serialize(spans);

    private static string Fold(Resolved resolved)
    {
        FootageAnchors anchors = new(Artifact(withSources: true));
        anchors.SetResolvedSpans(resolved.Spans);
        var target = new ShadowTimelineTarget(
            Guid.Parse("22222222-0000-4000-8000-000000000001"),
            ProjectId,
            Author.Step,
            Guid.Parse("22222222-0000-4000-8000-000000000002"));
        TimelineBatch batch = new(
            Guid.Parse("22222222-0000-4000-8000-000000000003"),
            target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, resolved.Actions);
        TimelineFoldResult folded = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings), [batch]);
        folded.Dropped.Should().BeEmpty(because: string.Join(",", folded.Dropped.Select(d => d.Reason)));
        return JsonSerializer.Serialize(folded.Document with { Name = "parity" }, EditTimelineJson.Options);
    }

    private static string WithoutLinkIds(string document) =>
        System.Text.RegularExpressions.Regex.Replace(
            System.Text.RegularExpressions.Regex.Replace(
                document, "\"linkId\":\"[0-9a-f]{16}\"", "\"linkId\":\"link\""),
            "\"id\":\"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\"", "\"id\":\"id\"");

    [Fact]
    public async Task A_dailies_rooms_selection_resolves_through_the_same_anchors_and_fold_as_the_solo_take_selectors()
    {
        string decision = SelectionJson("v1t2", "v2t2");
        RoomRun room = await RunRoomAsync(decision, RoomConfig());
        room.Result.Status.Should().Be(StepStatus.Completed, because: room.Output);

        string soloDecisionBytes = JsonSerializer.Serialize(JsonSerializer.Deserialize<TakeSelectionOutput>(decision, Web), Web);
        RoomDecisionBytes(room.Output).Should().Be(soloDecisionBytes,
            "the room emits the same take selection bytes as the solo selector, before any fold or harness step");

        CompileRun solo = await CompileAsync(decision, StepType.Agent, shadowOnly: false);
        CompileRun fromRoom = await CompileAsync(room.Output, StepType.DailiesRoom, shadowOnly: false);
        solo.Result.Status.Should().Be(StepStatus.Completed, because: solo.Output);
        fromRoom.Result.Status.Should().Be(StepStatus.Completed, because: fromRoom.Output);

        GeneratedClipsNode(fromRoom.Output).ToJsonString()
            .Should().Be(GeneratedClipsNode(solo.Output).ToJsonString(), "the same decision places the same takes");
        SelectedTakeIds(fromRoom.Output).Should().Equal("v1t2", "v2t2");
        fromRoom.Edl.Should().Be(solo.Edl, "the resolved edit document is identical");

        Resolved resolvedRoom = await ResolveAsync(room.Output);
        Resolved resolvedSolo = await ResolveAsync(decision);
        resolvedRoom.Result.Status.Should().Be(StepStatus.Completed, because: resolvedRoom.Result.Output);
        resolvedSolo.Result.Status.Should().Be(StepStatus.Completed, because: resolvedSolo.Result.ErrorDetails ?? resolvedSolo.Result.Output);
        ActionsJson(resolvedRoom.Actions).Should().Be(ActionsJson(resolvedSolo.Actions), "the resolved run timeline is identical");
        SpansJson(resolvedRoom.Spans).Should().Be(SpansJson(resolvedSolo.Spans));
        WithoutLinkIds(Fold(resolvedRoom)).Should().Be(WithoutLinkIds(Fold(resolvedSolo)));
    }

    [Fact]
    public async Task An_empty_selection_is_valid_and_never_falls_back_to_the_solo_selector()
    {
        var soloCalls = 0;
        RoomRun room = await RunRoomAsync(
            SelectionJson(), RoomConfig(fallbackToSolo: true),
            setupSolo: solo =>
            {
                solo.Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                    .Callback(() => soloCalls++)
                    .ReturnsAsync(new AgentRunResult { Output = SelectionJson("v1t2"), Success = true });
            });

        room.Result.Status.Should().Be(StepStatus.Completed, because: room.Output);
        soloCalls.Should().Be(0, "an empty selection is a first-class outcome, never a degrade to the solo selector");
        using JsonDocument roomOutput = JsonDocument.Parse(room.Output);
        roomOutput.RootElement.GetProperty("selected").GetArrayLength().Should().Be(0);
        roomOutput.RootElement.GetProperty("room").GetProperty("degraded").GetBoolean().Should().BeFalse();
        roomOutput.RootElement.GetProperty("room").GetProperty("synthesisAttempts").GetInt32()
            .Should().Be(1, "an empty take selection is accepted on the first synthesis, never retried");

        CompileRun solo = await CompileAsync(SelectionJson(), StepType.Agent, shadowOnly: false);
        CompileRun fromRoom = await CompileAsync(room.Output, StepType.DailiesRoom, shadowOnly: false);
        GeneratedClipsNode(fromRoom.Output).ToJsonString().Should().Be(GeneratedClipsNode(solo.Output).ToJsonString());
        SelectedTakeIds(fromRoom.Output).Should().BeEmpty();
        fromRoom.Edl.Should().Be(solo.Edl);
    }

    [Fact]
    public async Task Unknown_take_ids_are_dropped_then_the_shot_keeps_its_first_delivered_take_like_the_solo_selectors()
    {
        RoomRun room = await RunRoomAsync(SelectionJson("v9t9"), RoomConfig());
        room.Result.Status.Should().Be(StepStatus.Completed, because: room.Output);

        using JsonDocument roomOutput = JsonDocument.Parse(room.Output);
        roomOutput.RootElement.GetProperty("selected").GetArrayLength().Should().Be(0, "an unknown take id is dropped");
        roomOutput.RootElement.GetProperty("room").GetProperty("droppedSpanCount").GetInt32().Should().Be(1);
        roomOutput.RootElement.GetProperty("room").GetProperty("degraded").GetBoolean()
            .Should().BeFalse("a dropped id is a deterministic clean-up, not a degrade");

        CompileRun solo = await CompileAsync(SelectionJson(), StepType.Agent, shadowOnly: false);
        CompileRun fromRoom = await CompileAsync(room.Output, StepType.DailiesRoom, shadowOnly: false);
        fromRoom.Result.Status.Should().Be(StepStatus.Completed, because: fromRoom.Output);
        GeneratedClipsNode(fromRoom.Output).ToJsonString().Should().Be(GeneratedClipsNode(solo.Output).ToJsonString());
        JsonArray dropped = GeneratedClipsNode(fromRoom.Output)["dropped"]!.AsArray();
        dropped.Select(d => d!["clipId"]!.GetValue<string>()).Should().BeEquivalentTo(
            new[] { "v1t2", "v2t2" },
            because: "with an empty selection every shot keeps its first delivered take and the later takes drop");
        fromRoom.Edl.Should().Be(solo.Edl);
    }

    [Fact]
    public async Task A_room_that_falls_back_to_the_solo_selector_resolves_like_a_solo_selectors_decision()
    {
        string decision = SelectionJson("v1t2", "v2t2");
        RoomRun room = await RunRoomAsync(
            decision, RoomConfig(fallbackToSolo: true),
            chatClients => chatClients
                .Setup(c => c.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("no chat-capable provider configured")));

        room.Result.Status.Should().Be(StepStatus.Completed, because: room.Output);
        using JsonDocument roomOutput = JsonDocument.Parse(room.Output);
        roomOutput.RootElement.GetProperty("room").GetProperty("degraded").GetBoolean().Should().BeTrue();

        CompileRun solo = await CompileAsync(decision, StepType.Agent, shadowOnly: false);
        CompileRun fromRoom = await CompileAsync(room.Output, StepType.DailiesRoom, shadowOnly: false);
        solo.Result.Status.Should().Be(StepStatus.Completed, because: solo.Output);
        fromRoom.Result.Status.Should().Be(StepStatus.Completed, because: fromRoom.Output);
        GeneratedClipsNode(fromRoom.Output).ToJsonString().Should().Be(GeneratedClipsNode(solo.Output).ToJsonString());
        SelectedTakeIds(fromRoom.Output).Should().Equal("v1t2", "v2t2");
        fromRoom.Edl.Should().Be(solo.Edl);
    }

    [Fact]
    public async Task A_failing_room_turn_does_not_kill_the_step_and_the_decision_still_resolves_like_the_solo_selectors()
    {
        string decision = SelectionJson("v1t2", "v2t2");
        RoomRun room = await RunRoomAsync(
            decision, RoomConfig(),
            chatClients => chatClients
                .Setup(c => c.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new FlakyChatClient("v1t2 holds the warmer look across the cut.", failFirstCalls: 1)));

        room.Result.Status.Should().Be(StepStatus.Completed, because: room.Output);
        using JsonDocument roomOutput = JsonDocument.Parse(room.Output);
        roomOutput.RootElement.GetProperty("room").GetProperty("degraded").GetBoolean()
            .Should().BeFalse("a lost seat turn is that seat's own fallback turn, not a room degrade");
        roomOutput.RootElement.GetProperty("selected").GetArrayLength().Should().Be(2);

        CompileRun solo = await CompileAsync(decision, StepType.Agent, shadowOnly: false);
        CompileRun fromRoom = await CompileAsync(room.Output, StepType.DailiesRoom, shadowOnly: false);
        fromRoom.Result.Status.Should().Be(StepStatus.Completed, because: fromRoom.Output);
        GeneratedClipsNode(fromRoom.Output).ToJsonString().Should().Be(GeneratedClipsNode(solo.Output).ToJsonString());
        fromRoom.Edl.Should().Be(solo.Edl);
    }

    [Fact]
    public async Task A_dailies_room_hands_its_selection_over_on_the_new_engine_and_writes_no_lane_itself()
    {
        string decision = SelectionJson("v1t2");
        bool? hostVisible = null;
        var host = new Mock<ITimelineHost>();
        host.Setup(h => h.StepId).Returns(Guid.NewGuid());
        host.Setup(h => h.CommitAsync(It.IsAny<IReadOnlyList<TimelineAction>>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TimelineCommitResult(true, [], [], 1));

        RoomRun room;
        using (TimelineStepAmbient.Enter(host.Object))
        {
            room = await RunRoomAsync(decision, RoomConfig(), newEngine: true,
                observedHost: visible => hostVisible = visible);
        }

        room.Result.Status.Should().Be(StepStatus.Completed, because: room.Output);
        hostVisible.Should().BeFalse("the host-hiding line keeps the room's synthesis run from writing a lane");
        host.Verify(h => h.CommitAsync(It.IsAny<IReadOnlyList<TimelineAction>>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never,
            "a room is a decision source, never a lane writer");

        string soloDecisionBytes = JsonSerializer.Serialize(JsonSerializer.Deserialize<TakeSelectionOutput>(decision, Web), Web);
        RoomDecisionBytes(room.Output).Should().Be(soloDecisionBytes,
            "the room hands over the same take selection bytes as the solo selector");

        CompileRun fromRoom = await CompileAsync(room.Output, StepType.DailiesRoom, shadowOnly: false);
        fromRoom.Result.Status.Should().Be(StepStatus.Completed, because: fromRoom.Output);
        SelectedTakeIds(fromRoom.Output).Should().Equal(["v1t2"], "the fold, not the room, writes the selected take");
    }

    [Fact]
    public async Task With_the_switch_off_the_rooms_decision_renders_the_same_film_as_the_solo_selectors()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;

        string work = Path.Combine(Path.GetTempPath(), "dailiesroom-parity-ffmpeg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            string source = ConcatenatedSource(work);
            Dictionary<string, string> takes = new()
            {
                ["v1t1"] = Clip(work, "v1t1", "0xff00ff"),
                ["v1t2"] = Clip(work, "v1t2", "0xff0000"),
                ["v2t1"] = Clip(work, "v2t1", "0x00ff00"),
                ["v2t2"] = Clip(work, "v2t2", "0x0000ff")
            };
            string TakePath(string key) => takes[Path.GetFileNameWithoutExtension(key).Split("step-3-").Last()];

            var options = Options.Create(new VideoEditingOptions
            {
                ScratchPath = Path.Combine(work, "scratch"),
                MaxConcurrentJobs = 1,
                AnalyzeTimeoutSeconds = 60,
                CompileTimeoutSeconds = 120
            });
            var runner = new FfmpegVideoToolRunner(options, NullLogger<FfmpegVideoToolRunner>.Instance);
            var probe = new FfprobeMediaProbe(runner, options, NullLogger<FfprobeMediaProbe>.Instance);
            string soloFile = Path.Combine(work, "solo.mp4"), roomFile = Path.Combine(work, "room.mp4");
            string firstFile = Path.Combine(work, "first.mp4");

            string decision = SelectionJson("v1t2", "v2t2");
            RoomRun room = await RunRoomAsync(decision, RoomConfig());
            room.Result.Status.Should().Be(StepStatus.Completed, because: room.Output);

            CompileRun solo = await CompileAsync(decision, StepType.Agent, shadowOnly: false,
                realRunner: runner, realProbe: probe, realOptions: options,
                generatedClipSource: TakePath, realSource: source, outputCopy: soloFile);
            CompileRun fromRoom = await CompileAsync(room.Output, StepType.DailiesRoom, shadowOnly: false,
                realRunner: runner, realProbe: probe, realOptions: options,
                generatedClipSource: TakePath, realSource: source, outputCopy: roomFile);
            solo.Result.Status.Should().Be(StepStatus.Completed, because: solo.Output);
            fromRoom.Result.Status.Should().Be(StepStatus.Completed, because: fromRoom.Output);

            CompileRun firstTake = await CompileAsync(SelectionJson(), StepType.Agent, shadowOnly: false,
                realRunner: runner, realProbe: probe, realOptions: options,
                generatedClipSource: TakePath, realSource: source, outputCopy: firstFile);
            firstTake.Result.Status.Should().Be(StepStatus.Completed, because: firstTake.Output);

            foreach (double t in new[] { 0.5, 1.5 })
            {
                byte[] a = GrayFrame(work, soloFile, t), b = GrayFrame(work, roomFile, t);
                a.Zip(b, (x, y) => Math.Abs(x - y)).Average().Should().BeLessThan(12,
                    $"the room's take selection draws the same picture as the solo selector's at {t} s");
            }

            GrayFrame(work, soloFile, 0.5).Zip(GrayFrame(work, firstFile, 0.5), (x, y) => Math.Abs(x - y)).Average()
                .Should().BeGreaterThan(12, "the selected take differs from the first delivered take, so the comparison is meaningful");
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch (IOException) { }
        }
    }

    private static string ConcatenatedSource(string work)
    {
        string path = Path.Combine(work, "source.mp4");
        RunFfmpeg("-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", $"color=c=0x202020:s={W}x{H}:r=30:d=1",
            "-f", "lavfi", "-i", $"color=c=0x404040:s={W}x{H}:r=30:d=1",
            "-f", "lavfi", "-i", "sine=frequency=330:sample_rate=48000:duration=2",
            "-filter_complex", "[0:v][1:v]concat=n=2:v=1:a=0[v]",
            "-map", "[v]", "-map", "2:a", "-pix_fmt", "yuv420p", "-c:v", "libx264", "-g", "15", "-c:a", "aac", "-ac", "2", path);
        return path;
    }

    private static string Clip(string work, string name, string colour)
    {
        string path = Path.Combine(work, name + ".mp4");
        RunFfmpeg("-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i",
            $"color=c={colour}:s={W}x{H}:r=30:d=1", "-an", "-pix_fmt", "yuv420p", "-c:v", "libx264", "-g", "15", path);
        return path;
    }

    private static byte[] GrayFrame(string work, string video, double atSec)
    {
        string raw = Path.Combine(work, "frame-" + Guid.NewGuid().ToString("N") + ".raw");
        RunFfmpeg("-hide_banner", "-loglevel", "error", "-y", "-ss",
            atSec.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture),
            "-i", video, "-frames:v", "1", "-pix_fmt", "gray", "-f", "rawvideo", raw);
        return File.ReadAllBytes(raw);
    }

    private static void RunFfmpeg(params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("ffmpeg")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using System.Diagnostics.Process p = System.Diagnostics.Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException(err);
    }

    private sealed class CannedChatClient(string text) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, text);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class FlakyChatClient(string text, int failFirstCalls) : IChatClient
    {
        private int _calls;

        private void MaybeFail()
        {
            if (Interlocked.Increment(ref _calls) <= failFirstCalls)
                throw new InvalidOperationException("the provider dropped this turn");
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            MaybeFail();
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            MaybeFail();
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, text);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}

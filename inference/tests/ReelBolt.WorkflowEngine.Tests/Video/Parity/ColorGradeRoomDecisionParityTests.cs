#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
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
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;
using Xunit.Abstractions;
using static ReelBolt.WorkflowEngine.Tests.Video.Parity.SeamParityRealFfmpegTests;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The color grade room as a decision source: the same <see cref="ColorGradePlanOutput"/> it hands over and the same decision a solo
/// <see cref="AgentType.Colorist"/> hands over resolve to the identical run timeline (and render to the identical film), and the room's
/// failure paths still land on a decision that folds exactly as the solo colorist's does. The sandbox runs with the switch off, which is
/// where the room's decision is produced; the fold, not any lane the room writes, is the authority these tests consume.
/// </summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class ColorGradeRoomDecisionParityTests : IDisposable
{
    private static readonly Guid ProjectId = Guid.Parse("55555555-5555-4555-8555-555555555555");
    private static readonly Guid FilmFile = Guid.Parse("aaaaaaaa-0000-4000-8000-0000000000e5");
    private static readonly AssetRef Film = new(AssetRefKind.ProjectFile, FilmFile, null);

    private static readonly JsonSerializerOptions ConfigJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    private readonly string _work = Path.Combine(Path.GetTempPath(), "colorgrade-parity-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _output;

    public ColorGradeRoomDecisionParityTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_work);
    }

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static VideoAnalysisArtifact Artifact()
    {
        VideoAnalysisMedia media = new(4, 30, 1, 320, 180, "h264", "aac");
        return new VideoAnalysisArtifact(
            Version: 2,
            Media: media,
            Shots: [new("s0", 0, 1), new("s1", 1, 2), new("s2", 2, 3), new("s3", 3, 4)],
            SilenceSpans: [],
            Segments: [],
            Words: [],
            OfferedIds: ["s0", "s1", "s2", "s3"],
            Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: FilmFile)]);
    }

    private const string TwoShotDecision = """{"keep":[{"fromId":"s0","toId":"s0","reason":"a"},{"fromId":"s2","toId":"s2","reason":"b"}],"editRationale":"parity","suggestedTitle":"Parity"}""";

    private static string ViewJson() => JsonSerializer.Serialize(new
    {
        view = new
        {
            shots = new object[]
            {
                new { id = "s0", startSec = 0.0, endSec = 1.0, durationSec = 1.0 },
                new { id = "s1", startSec = 1.0, endSec = 2.0, durationSec = 1.0 },
                new { id = "s2", startSec = 2.0, endSec = 3.0, durationSec = 1.0 },
                new { id = "s3", startSec = 3.0, endSec = 4.0, durationSec = 1.0 }
            },
            silences = Array.Empty<object>(),
            segments = Array.Empty<object>()
        },
        meta = new { offeredIdCount = 4 }
    });

    private static string PlanJson(string look = "Warm", string strength = "Subtle", string shadowTone = "Neutral", string highlightTone = "Neutral", string planRationale = "parity") =>
        JsonSerializer.Serialize(new
        {
            look,
            strength,
            shadowTone,
            highlightTone,
            reason = "test reason",
            planRationale
        });

    private static WorkflowStep RoomStep(string configJson) => new()
    {
        Id = Guid.NewGuid(),
        StepOrder = 2,
        StepType = StepType.ColorGradeRoom,
        ColorGradeRoomConfigJson = configJson
    };

    private static WorkflowStep NewEngineRender() => new()
    {
        Id = Guid.NewGuid(),
        StepOrder = 4,
        StepType = StepType.TimelineRender,
        TimelineRenderConfigJson = """{"version":1,"useRunTimeline":true}"""
    };

    private static StepExecutionContext Context(string configJson, IReadOnlyList<StepOutputHistoryEntry>? history = null, bool newEngine = false)
    {
        WorkflowStep step = RoomStep(configJson);
        return new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = ProjectId },
            Step = step,
            AllSteps = newEngine ? [step, NewEngineRender()] : [step],
            AccumulatedOutput = string.Empty,
            StepOutputHistory = history ?? [new StepOutputHistoryEntry(1, "Analyze", ViewJson())],
            CurrentStepIndex = 1,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };
    }

    private static ColorGradeRoomStepConfig RoomConfig(bool fallback = true, int attempts = 2) => new(
        View: new ExtractInputRef(ExtractInputSource.Previous),
        Seats: [new EditRoomSeat("Seat0", "first")],
        Rounds: 1,
        MaxTurns: 2,
        Termination: EditRoomTerminationMode.FixedTurns,
        RoomTimeoutSeconds: 20,
        PersistTranscript: false,
        FallbackToSoloColorist: fallback,
        MaxSynthesisAttempts: attempts);

    private static string ConfigText(ColorGradeRoomStepConfig config) => JsonSerializer.Serialize(config, ConfigJson);

    private sealed record RoomRun(ColorGradeRoomStepExecutor Executor, Mock<IAgentChatClientProvider> Chat, Mock<IAgentRegistry> Registry, Mock<ITimelineHost> Host, StepExecutionContext Context);

    private static RoomRun BuildRoom(string configJson, Func<string>? directorDecision = null, string prose = "s0 is cool; a warm lift suits it.", Func<Exception?>? chatFault = null, string? soloDecision = null, Func<IChatClient>? chat = null, bool newEngine = false, Action<bool>? observedHost = null)
    {
        var chatClients = new Mock<IAgentChatClientProvider>();
        var toolProvider = new Mock<IAgentToolProvider>();
        toolProvider.Setup(t => t.GetTools(It.IsAny<AgentType>())).Returns(Array.Empty<AIFunction>());
        var registry = new Mock<IAgentRegistry>();
        var workspace = new Mock<IProjectFileWorkspace>();
        var host = new Mock<ITimelineHost>();
        host.Setup(h => h.StepId).Returns(Guid.NewGuid());
        host.Setup(h => h.CommitAsync(It.IsAny<IReadOnlyList<TimelineAction>>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TimelineCommitResult(true, [], [], 1));
        host.Setup(h => h.ListBatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<TimelineBatch>());

        if (chatFault?.Invoke() is { } fault)
            chatClients.Setup(c => c.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>())).ThrowsAsync(fault);
        else if (chat is not null)
            chatClients.Setup(c => c.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>())).ReturnsAsync(chat());
        else
            chatClients.Setup(c => c.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ProseChatClient(prose));

        if (directorDecision is not null)
        {
            var director = new Mock<IReelBoltAgent>();
            director
                .Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .Returns(async (string _, Guid? _, CancellationToken ct) =>
                {
                    observedHost?.Invoke(TimelineStepAmbient.Host is not null);
                    if (TimelineStepAmbient.Host is { } visible)
                        await visible.CommitAsync([], 0, ct);
                    return new AgentRunResult { Output = directorDecision(), Success = true };
                });
            registry.Setup(r => r.GetByType(AgentType.ColorGradeDirector, null)).Returns(director.Object);
        }

        var solo = new Mock<IReelBoltAgent>();
        solo
            .Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new AgentRunResult { Output = soloDecision ?? PlanJson(), Success = true });
        registry.Setup(r => r.GetByType(AgentType.Colorist, null)).Returns(solo.Object);

        var executor = new ColorGradeRoomStepExecutor(
            chatClients.Object, toolProvider.Object, registry.Object, workspace.Object,
            new WorkflowExecutionContextAccessor(),
            NullLogger<ColorGradeRoomStepExecutor>.Instance,
            null!);
        return new RoomRun(executor, chatClients, registry, host, Context(configJson, newEngine: newEngine));
    }

    private static async Task<StepExecutionResult> RunRoom(RoomRun run)
    {
        using IDisposable scope = TimelineStepAmbient.Enter(run.Host.Object);
        return await run.Executor.ExecuteAsync(run.Context);
    }

    private sealed record Resolved(StepExecutionResult Result, IReadOnlyList<AnchorResolvedSpan> Spans, IReadOnlyList<TimelineAction> Actions);

    private static async Task<Resolved> ResolveAsync(string decisionOutput)
    {
        VideoAnalysisArtifact artifact = Artifact();
        var workspace = new Mock<IProjectFileWorkspace>();
        workspace
            .Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, long, CancellationToken>((_, _, dest, _, _) =>
            {
                File.WriteAllText(dest, JsonSerializer.Serialize(artifact, ConfigJson));
                return Task.CompletedTask;
            });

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
        var scope = new Mock<IServiceScope>();
        scope.Setup(s => s.ServiceProvider).Returns(provider.Object);
        var factory = new Mock<IServiceScopeFactory>();
        factory.Setup(f => f.CreateScope()).Returns(scope.Object);

        WorkflowStep step = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 3,
            StepType = StepType.ResolveRunTimeline,
            VideoCompileConfigJson = JsonSerializer.Serialize(
                new VideoCompileStepConfig(
                    Version: 1,
                    Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2),
                    AnalysisStepOrder: 1,
                    PrePaddingMs: 0,
                    PostPaddingMs: 0), ConfigJson)
        };
        var context = new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = ProjectId },
            Step = step,
            AllSteps = [step],
            AccumulatedOutput = decisionOutput,
            StepOutputHistory =
            [
                new StepOutputHistoryEntry(1, "Analyze", "{}", OutputStorageKey: null, ArtifactStorageKey: VideoCompileReelFeatureTests.AnalysisKey),
                new StepOutputHistoryEntry(2, "Decision", decisionOutput)
            ],
            CurrentStepIndex = 2,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };

        var executor = new ResolveRunTimelineStepExecutor(workspace.Object, factory.Object, NullLogger<ResolveRunTimelineStepExecutor>.Instance);
        StepExecutionResult result = await executor.ExecuteAsync(context);
        IReadOnlyList<AnchorResolvedSpan> spans = RunTimelineResolvedSpans.Read(result.Output) ?? [];
        return new Resolved(result, spans, actions);
    }

    private static ColorGradePlanOutput Plan(string output) =>
        JsonSerializer.Deserialize<ColorGradePlanOutput>(output, ConfigJson)!;

    private static IReadOnlyList<TimelineAction> GradeActions(ColorGradePlanOutput plan) =>
        GradeTranslator.Translate(new TranslatorAuthor(Guid.NewGuid()), plan).Actions;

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

    private static TimelineFoldResult FoldGrade(Resolved cut, ColorGradePlanOutput? plan, string name)
    {
        FootageAnchors anchors = new(Artifact());
        anchors.SetResolvedSpans(cut.Spans);
        TranslatorAuthor author = new(Guid.NewGuid());
        ShadowTimelineTarget target = new(Guid.NewGuid(), ProjectId, author.Step, Guid.NewGuid());
        IReadOnlyList<TimelineAction> grade = plan is null ? [] : GradeTranslator.Translate(author, plan).Actions;
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, [.. cut.Actions, .. grade]);
        TimelineFoldResult folded = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings), [batch]);
        return folded with { Document = folded.Document with { Name = name } };
    }

    private static string ProgramJson(EditTimeline document) => JsonSerializer.Serialize(document.Settings.Program, ConfigJson);

    private static void DecisionLettersByteEqual(string roomOutput, string soloDecision)
    {
        using JsonDocument room = JsonDocument.Parse(roomOutput);
        using JsonDocument solo = JsonDocument.Parse(soloDecision);
        foreach (string letter in new[] { "look", "strength", "shadowTone", "highlightTone", "reason", "planRationale" })
            room.RootElement.GetProperty(letter).GetRawText()
                .Should().Be(solo.RootElement.GetProperty(letter).GetRawText(),
                    $"the room's {letter} is byte-equal to the solo colorist's before any fold or harness step");
    }

    [Fact]
    public async Task The_same_decision_from_the_room_and_from_a_solo_colorist_folds_to_the_identical_run_timeline()
    {
        RoomRun room = BuildRoom(ConfigText(RoomConfig()), directorDecision: () => PlanJson());
        StepExecutionResult roomResult = await RunRoom(room);
        roomResult.Status.Should().Be(StepStatus.Completed, because: roomResult.ErrorDetails ?? roomResult.Output);

        ColorGradePlanOutput fromRoom = Plan(roomResult.Output);
        ColorGradePlanOutput fromSolo = Plan(PlanJson());

        using (JsonDocument decision = JsonDocument.Parse(roomResult.Output))
        {
            string[] members = decision.RootElement.EnumerateObject().Select(p => p.Name).Where(n => n != "room").OrderBy(n => n, StringComparer.Ordinal).ToArray();
            members.Should().Equal(new[] { "highlightTone", "look", "planRationale", "reason", "shadowTone", "strength" },
                "the decision carries words and prose only, never an id or a number");
            decision.RootElement.EnumerateObject().Where(p => p.Name != "room")
                .Should().OnlyContain(p => p.Value.ValueKind == JsonValueKind.String);
        }

        ColorGradeFilterBuilder.AllowedLooks.Should().Contain(fromRoom.Look, "an accepted room decision is one of the fixed look words");
        DecisionLettersByteEqual(roomResult.Output, PlanJson());
        fromRoom.Should().BeEquivalentTo(fromSolo, o => o.ExcludingMissingMembers());
        ActionsJson(GradeActions(fromRoom)).Should().Be(ActionsJson(GradeActions(fromSolo)),
            "the room's decision and the solo colorist's are the same timeline action");

        Resolved cut = await ResolveAsync(TwoShotDecision);
        TimelineFoldResult roomFold = FoldGrade(cut, fromRoom, "room");
        TimelineFoldResult soloFold = FoldGrade(cut, fromSolo, "solo");

        roomFold.Dropped.Should().BeEmpty(because: string.Join(",", roomFold.Dropped.Select(d => d.Reason)));
        ProgramJson(roomFold.Document).Should().Be(ProgramJson(soloFold.Document), "the room's grade and the solo colorist's fold to the same program intent");
        roomFold.Document.Settings.Program!.Grade!.Look.Should().Be("warm");
    }

    [Fact]
    public async Task A_room_that_falls_back_to_the_solo_colorist_folds_like_the_solo_colorist()
    {
        RoomRun room = BuildRoom(ConfigText(RoomConfig(fallback: true)),
            chatFault: () => new InvalidOperationException("no chat-capable provider configured"),
            soloDecision: PlanJson());
        StepExecutionResult result = await RunRoom(room);

        result.Status.Should().Be(StepStatus.Completed);
        using (JsonDocument doc = JsonDocument.Parse(result.Output))
            doc.RootElement.GetProperty("room").GetProperty("degraded").GetBoolean().Should().BeTrue();
        DecisionLettersByteEqual(result.Output, PlanJson());

        Resolved cut = await ResolveAsync(TwoShotDecision);
        ProgramJson(FoldGrade(cut, Plan(result.Output), "room").Document)
            .Should().Be(ProgramJson(FoldGrade(cut, Plan(PlanJson()), "solo").Document));
    }

    [Fact]
    public async Task An_empty_look_is_retried_then_deferred_to_the_solo_colorist_and_folds()
    {
        const string empty = """{"look":"","strength":"Normal","shadowTone":"Neutral","highlightTone":"Neutral","reason":"","planRationale":"nothing"}""";
        RoomRun room = BuildRoom(ConfigText(RoomConfig(fallback: true, attempts: 2)),
            directorDecision: () => empty, soloDecision: PlanJson());
        StepExecutionResult result = await RunRoom(room);

        result.Status.Should().Be(StepStatus.Completed);
        using (JsonDocument doc = JsonDocument.Parse(result.Output))
        {
            doc.RootElement.GetProperty("room").GetProperty("degraded").GetBoolean().Should().BeTrue();
            doc.RootElement.GetProperty("room").GetProperty("synthesisAttempts").GetInt32().Should().Be(2,
                "the empty Look is sent back once and deferred after the last attempt");
        }
        DecisionLettersByteEqual(result.Output, PlanJson());

        Resolved cut = await ResolveAsync(TwoShotDecision);
        ProgramJson(FoldGrade(cut, Plan(result.Output), "room").Document)
            .Should().Be(ProgramJson(FoldGrade(cut, Plan(PlanJson()), "solo").Document));
    }

    [Fact]
    public async Task An_unknown_look_is_retried_then_passed_through_exactly_as_the_solo_colorist()
    {
        const string unknown = """{"look":"Sepia","strength":"Subtle","shadowTone":"Neutral","highlightTone":"Neutral","reason":"invented","planRationale":"unknown"}""";
        RoomRun room = BuildRoom(ConfigText(RoomConfig(fallback: true, attempts: 2)),
            directorDecision: () => unknown, soloDecision: unknown);
        StepExecutionResult result = await RunRoom(room);

        result.Status.Should().Be(StepStatus.Completed);
        using (JsonDocument doc = JsonDocument.Parse(result.Output))
        {
            doc.RootElement.GetProperty("look").GetString().Should().Be("Sepia");
            doc.RootElement.GetProperty("room").GetProperty("synthesisAttempts").GetInt32().Should().Be(2,
                "the unrecognized word spends one retry");
            doc.RootElement.GetProperty("room").GetProperty("degraded").GetBoolean().Should().BeFalse();
        }
        DecisionLettersByteEqual(result.Output, unknown);

        Resolved cut = await ResolveAsync(TwoShotDecision);
        TimelineFoldResult fromRoom = FoldGrade(cut, Plan(result.Output), "room");
        TimelineFoldResult fromSolo = FoldGrade(cut, Plan(unknown), "solo");
        ProgramJson(fromRoom.Document).Should().Be(ProgramJson(fromSolo.Document));
        fromRoom.Dropped.Select(d => d.Reason).Should().Equal(fromSolo.Dropped.Select(d => d.Reason),
            "an unknown look word is deferred to the same deterministic degrade a solo colorist's would be");
    }

    [Fact]
    public async Task A_failing_room_turn_does_not_kill_the_step_and_still_folds()
    {
        RoomRun room = BuildRoom(ConfigText(RoomConfig(fallback: true)),
            chat: () => new FaultingChatClient(),
            soloDecision: PlanJson());
        StepExecutionResult result = await RunRoom(room);

        result.Status.Should().Be(StepStatus.Completed);
        using (JsonDocument doc = JsonDocument.Parse(result.Output))
            doc.RootElement.GetProperty("room").GetProperty("degraded").GetBoolean().Should().BeTrue();
        DecisionLettersByteEqual(result.Output, PlanJson());

        Resolved cut = await ResolveAsync(TwoShotDecision);
        ProgramJson(FoldGrade(cut, Plan(result.Output), "room").Document)
            .Should().Be(ProgramJson(FoldGrade(cut, Plan(PlanJson()), "solo").Document));
    }

    private string Source()
    {
        string source = Path.Combine(_work, "source.mp4");
        if (File.Exists(source)) return source;
        string[] colours = ["0xd02020", "0x20d020", "0x2030d0", "0xd0d020"];
        List<string> args = [];
        foreach (string c in colours) args.AddRange(["-f", "lavfi", "-i", $"color=c={c}:s=320x180:r=30:d=1"]);
        foreach (int hz in new[] { 330, 660, 990, 1320 }) args.AddRange(["-f", "lavfi", "-i", $"sine=frequency={hz}:sample_rate=48000:duration=1"]);
        args.AddRange(["-filter_complex", "[0:v][1:v][2:v][3:v]concat=n=4:v=1:a=0[v];[4:a][5:a][6:a][7:a]concat=n=4:v=0:a=1,aformat=channel_layouts=stereo[a]",
            "-map", "[v]", "-map", "[a]", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-g", "15", "-c:a", "aac", "-b:a", "192k", "-y", source]);
        MediaOverlayParityRealFfmpegTests.Ffmpeg(args.ToArray());
        return source;
    }

    private string CorpusExcerpt()
    {
        string source = Path.Combine(_work, "corpus.mp4");
        if (File.Exists(source)) return source;
        string clip = ParityTestMedia.CorpusClip()!;
        MediaOverlayParityRealFfmpegTests.Ffmpeg(
        [
            "-ss", "5", "-t", "4", "-i", clip,
            "-vf", "scale=320:180", "-r", "30",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k", "-y", source
        ]);
        return source;
    }

    private async Task<string> RenderFilm(EditTimeline document, string? sourcePath = null)
    {
        string source = sourcePath ?? Source();
        Dictionary<AssetRef, LocalAsset> assets = new() { [Film] = new LocalAsset(source, "film|1", new MediaProbeResult(4, 30, 1, 320, 180, "h264", "aac", 48000)) };
        FfmpegVideoToolRunner runner = new(Options.Create(new VideoEditingOptions { ScratchPath = Path.GetTempPath(), MaxConcurrentJobs = 2, CompileTimeoutSeconds = 120 }),
            NullLogger<FfmpegVideoToolRunner>.Instance);
        string scratch = Path.Combine(_work, "scratch-" + Guid.NewGuid().ToString("N"));
        string output = Path.Combine(_work, "out-" + Guid.NewGuid().ToString("N") + ".mp4");
        TimelineRenderEnvironment env = new(runner, scratch, "/fonts/missing.ttf", TimeSpan.FromMinutes(2), 2, NullRegionCache.Instance, ProjectId) { Clearance = StoredClearance.For(document) };
        await new TimelineRenderer(NullLogger.Instance).RenderAsync(document, new TimelineRenderStepConfig(document.Id, Preset: TimelineRenderPreset.Master), assets, output, env, CancellationToken.None);
        return output;
    }

    [Fact]
    public async Task The_room_proceeds_as_a_decision_source_on_the_new_engine_and_writes_no_lane_itself()
    {
        bool? hostVisible = null;
        RoomRun room = BuildRoom(ConfigText(RoomConfig()), directorDecision: () => PlanJson(),
            newEngine: true, observedHost: visible => hostVisible = visible);
        StepExecutionResult result = await RunRoom(room);

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        hostVisible.Should().BeFalse("the host-hiding line keeps the room's synthesis run from writing a lane");
        room.Host.Verify(h => h.CommitAsync(It.IsAny<IReadOnlyList<TimelineAction>>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never,
            "a room is a decision source, never a lane writer");

        Resolved cut = await ResolveAsync(TwoShotDecision);
        TimelineFoldResult folded = FoldGrade(cut, Plan(result.Output), "room");
        folded.Dropped.Should().BeEmpty(because: string.Join(",", folded.Dropped.Select(d => d.Reason)));
        folded.Document.Settings.Program!.Grade!.Look.Should().Be("warm", "the fold, not the room, writes the grade");
    }

    [Fact]
    public async Task With_the_switch_off_the_rooms_decision_renders_the_same_film_as_the_solo_colorists_where_the_picture_changes()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;

        RoomRun room = BuildRoom(ConfigText(RoomConfig()), directorDecision: () => PlanJson());
        StepExecutionResult roomResult = await RunRoom(room);
        roomResult.Status.Should().Be(StepStatus.Completed);

        ColorGradePlanOutput fromRoom = Plan(roomResult.Output);
        ColorGradePlanOutput fromSolo = Plan(PlanJson());
        Resolved cut = await ResolveAsync(TwoShotDecision);

        double[] times = [0.2, 0.6, 1.2, 1.6];
        string soloFilm = await RenderFilm(FoldGrade(cut, fromSolo, "solo").Document);
        string soloFilmAgain = await RenderFilm(FoldGrade(cut, fromSolo, "solo").Document);
        string roomFilm = await RenderFilm(FoldGrade(cut, fromRoom, "room").Document);
        string ungradedFilm = await RenderFilm(FoldGrade(cut, null, "ungraded").Document);

        Seen solo = Look(soloFilm, times), soloAgain = Look(soloFilmAgain, times), fromTheRoom = Look(roomFilm, times), ungraded = Look(ungradedFilm, times);
        (double basePicture, double baseSound, double baseLength) = Gap(solo, soloAgain);
        (double picture, double sound, double length) = Gap(fromTheRoom, solo);

        picture.Should().BeLessThanOrEqualTo(basePicture + 0.01, $"the two-compile baseline is {basePicture:0.0}; the room's film matches it");
        sound.Should().BeLessThanOrEqualTo(baseSound + 0.01, $"the two-compile baseline is {baseSound:0.0}");
        length.Should().BeLessThanOrEqualTo(baseLength + 0.01, "the room's film is as long as the solo colorist's");
        Gap(solo, ungraded).Picture.Should().BeGreaterThan(3, "the warm look changes the picture");
    }

    [ParityRealClipFact]
    public async Task The_edit_my_video_rooms_decision_renders_the_same_film_on_the_new_engine_as_the_old_engine_on_the_corpus_clip()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string source = CorpusExcerpt();

        bool? newHostVisible = null;
        RoomRun oldRoom = BuildRoom(ConfigText(RoomConfig()), directorDecision: () => PlanJson());
        RoomRun newRoom = BuildRoom(ConfigText(RoomConfig()), directorDecision: () => PlanJson(),
            newEngine: true, observedHost: visible => newHostVisible = visible);

        StepExecutionResult oldResult = await RunRoom(oldRoom);
        StepExecutionResult newResult = await RunRoom(newRoom);
        oldResult.Status.Should().Be(StepStatus.Completed, because: oldResult.ErrorDetails ?? oldResult.Output);
        newResult.Status.Should().Be(StepStatus.Completed, because: newResult.ErrorDetails ?? newResult.Output);
        newHostVisible.Should().BeFalse("the new engine's room synthesis run sees no timeline host");
        newRoom.Host.Verify(h => h.CommitAsync(It.IsAny<IReadOnlyList<TimelineAction>>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);

        DecisionLettersByteEqual(newResult.Output, oldResult.Output);

        Resolved cut = await ResolveAsync(TwoShotDecision);
        double[] times = [0.2, 0.6, 1.2, 1.6];
        string oldFilm = await RenderFilm(FoldGrade(cut, Plan(oldResult.Output), "old").Document, source);
        string oldFilmAgain = await RenderFilm(FoldGrade(cut, Plan(oldResult.Output), "old").Document, source);
        string newFilm = await RenderFilm(FoldGrade(cut, Plan(newResult.Output), "new").Document, source);
        string ungradedFilm = await RenderFilm(FoldGrade(cut, null, "ungraded").Document, source);

        Seen old = Look(oldFilm, times), oldAgain = Look(oldFilmAgain, times), fromNew = Look(newFilm, times), ungraded = Look(ungradedFilm, times);
        (double basePicture, double baseSound, double baseLength) = Gap(old, oldAgain);
        (double picture, double sound, double length) = Gap(fromNew, old);
        _output.WriteLine($"corpus film: picture={picture:0.00} sound={sound:0.00} length={length:0.00} baseline={basePicture:0.00}/{baseSound:0.00}/{baseLength:0.00}");

        picture.Should().BeLessThanOrEqualTo(basePicture + 0.01, $"the two-render baseline is {basePicture:0.0}; the new engine's film matches the old engine's");
        sound.Should().BeLessThanOrEqualTo(baseSound + 0.01, $"the two-render baseline is {baseSound:0.0}");
        length.Should().BeLessThanOrEqualTo(baseLength + 0.01, "the new engine's film is as long as the old engine's");
        Gap(old, ungraded).Picture.Should().BeGreaterThan(3, "the room's warm look still changes the picture on the corpus clip");
    }

    private sealed class ProseChatClient(string text) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, text);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private sealed class FaultingChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromException<ChatResponse>(new InvalidOperationException("the turn blew up"));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("the turn blew up");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}

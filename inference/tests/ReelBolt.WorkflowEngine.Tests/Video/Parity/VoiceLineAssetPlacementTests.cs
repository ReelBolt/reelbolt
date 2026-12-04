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
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using ReelBolt.WorkflowEngine.Services.Voiceover;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// A spoken line the compile lays on the run timeline is only ever placed with the project file the compile registered for it. When a line has
/// no such file the fold names it (voice_line_unregistered) instead of reporting an anonymous "item that could not be placed", and the compile
/// refuses the run by name with a sentence that does not ask the customer to change their edit.
/// </summary>
public class VoiceLineAssetPlacementTests
{
    private static readonly Guid ProjectId = Guid.Parse("77777777-7777-4777-8777-777777777777");
    private static readonly Guid SourceFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000051");
    private static readonly Guid RegisteredFile = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000051");
    private static readonly JsonSerializerOptions ConfigOptions = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private sealed class Registrar(params string[] missingLines) : IVoiceLineFiles
    {
        public Task<IReadOnlyDictionary<string, Guid>> RegisterAsync(Guid projectId, IReadOnlyList<VoiceLineToRegister> lines, CancellationToken ct, Guid? initiatedByUserId = null) =>
            Task.FromResult<IReadOnlyDictionary<string, Guid>>(lines
                .Where(l => !missingLines.Contains(l.LineId, StringComparer.Ordinal))
                .ToDictionary(l => l.LineId, _ => RegisteredFile, StringComparer.Ordinal));

        public Task<IReadOnlyDictionary<string, VoiceLineRegistration>> RegisterWithVoicesAsync(Guid projectId, IReadOnlyList<VoiceLineToRegister> lines, CancellationToken ct, Guid? initiatedByUserId = null) =>
            Task.FromResult<IReadOnlyDictionary<string, VoiceLineRegistration>>(lines
                .Where(l => !missingLines.Contains(l.LineId, StringComparer.Ordinal))
                .ToDictionary(l => l.LineId, _ => new VoiceLineRegistration(RegisteredFile, null), StringComparer.Ordinal));
    }

    private static VideoAnalysisArtifact Artifact() => new(
        Version: 2,
        Media: new VideoAnalysisMedia(10, 30, 1, 320, 180, "h264", "aac"),
        Shots: [new("s0", 0, 10)],
        SilenceSpans: [], Segments: [], Words: [],
        OfferedIds: ["s0"],
        Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
        Sources: [new VideoAnalysisSourceInfo(0, "k", new VideoAnalysisMedia(10, 30, 1, 320, 180, "h264", "aac"), ProjectFileId: SourceFile)]);

    private static string VoiceoverJson(string? vo0VoiceProject = null) => new JsonObject
    {
        ["view"] = new JsonObject
        {
            ["lines"] = new JsonArray(
                new JsonObject { ["id"] = "vo0", ["startSec"] = 1.0, ["status"] = "ok", ["durationSec"] = 2.0, ["storageKey"] = "projects/p/agentFiles/voiceover/lines/vo0.wav", ["text"] = "one", ["voiceId"] = "vendor-1", ["voiceProject"] = vo0VoiceProject ?? "library" },
                new JsonObject { ["id"] = "vo1", ["startSec"] = 4.0, ["status"] = "ok", ["durationSec"] = 2.0, ["storageKey"] = "projects/p/agentFiles/voiceover/lines/vo1.wav", ["text"] = "two", ["voiceId"] = "vendor-1", ["voiceProject"] = "library" })
        },
        ["meta"] = new JsonObject { ["voice"] = new JsonObject { ["remoteVoiceId"] = "vendor-1" } }
    }.ToJsonString();

    private static TimelineAction VoiceAction(string lineId, Guid step) =>
        new(TimelineActionKind.PlaceVoiceLine, TimelineLane.Voice, ["voice:" + lineId], new Dictionary<string, string>(), "", "", "agent", step);

    [Fact]
    public void A_line_with_no_project_file_drops_by_name_not_as_an_anonymous_item()
    {
        ShadowTimelineTarget target = new(Guid.NewGuid(), ProjectId, Guid.NewGuid(), Guid.NewGuid());
        FootageAnchors anchors = new(Artifact());
        anchors.AddSpan("voice:vo0", new AnchorSpan(AnchorDomain.Program, 1.0, 3.0));
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, [VoiceAction("vo0", target.StepId)]);

        TimelineFoldResult fold = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target), [batch]);

        fold.Dropped.Should().ContainSingle();
        fold.Dropped[0].Reason.Should().Be(TimelineDropReason.VoiceLineUnregistered, "the engine's own missing recording is a named reason, not an item that could not be placed");
        fold.Document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Should().BeEmpty("a clip is never placed with no file");
    }

    [Fact]
    public void A_narration_line_at_a_frame_boundary_never_runs_past_its_source()
    {
        VideoAnalysisMedia media = new(6, 30, 1, 320, 180, "h264", "aac");
        VideoAnalysisArtifact artifact = new(
            2, media, [new("s0", 0, 6)], [], [], [], ["s0"],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: SourceFile)]);
        Guid lineFile = Guid.Parse("cccccccc-0000-4000-8000-000000000051");
        FootageAnchors anchors = new(artifact);
        anchors.AddSpan("voice:vo0", new AnchorSpan(AnchorDomain.Program, 0.2, 4.65));
        anchors.AddAsset("voice:vo0", new AnchorAsset(new AssetRef(AssetRefKind.ProjectFile, lineFile), 4.45));
        ShadowTimelineTarget target = new(Guid.NewGuid(), ProjectId, Guid.NewGuid(), Guid.NewGuid());
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, [VoiceAction("vo0", target.StepId)]);

        TimelineFoldResult fold = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings), [batch]);
        fold.Dropped.Should().BeEmpty();
        MediaClip clip = fold.Document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Single();
        AssetRef reference = clip.AssetRef;
        long available = (long)Math.Floor(4.45 * 30);
        (clip.RecordOut - clip.RecordIn).Should().BeLessThanOrEqualTo(available, "a 4.45 s line at 30 fps is 133 whole frames, not 134");

        ValidationResult verdict = EditTimelineValidator.Validate(fold.Document, new EditTimelineValidationContext(
            ProjectId, new Dictionary<AssetRef, long> { [reference] = available },
            new Dictionary<Guid, Guid> { [lineFile] = ProjectId }, new Dictionary<Guid, Guid>()));
        verdict.IsValid.Should().BeTrue(string.Join("; ", verdict.Violations.Select(v => v.Message)));
    }

    [Fact]
    public void A_dropped_spoken_line_never_tells_the_customer_to_change_their_edit()
    {
        ShadowTimelineOutcome shadow = new(0, [new TimelineActionDrop("a", TimelineDropReason.VoiceLineUnregistered), new TimelineActionDrop("b", TimelineDropReason.VoiceLineUnregistered)], 0, []);

        string message = VideoCompileStepExecutor.ShadowFailureMessage(shadow);

        message.Should().Contain("2 narration lines of this edit could not be placed");
        message.Should().NotContain("part(s)", "a narration gap is not a part of the customer's edit");
        message.Should().NotContain("Remove or change", "the line's recording is our gap, not the customer's edit");
        message.Should().Contain("our side");
        VideoCompileStepExecutor.ShadowFailureCode(shadow).Should().Be("NARRATION_LINE_NOT_PLACED");
    }

    [Fact]
    public void A_narration_gap_beside_another_drop_is_not_counted_and_never_asks_for_an_edit()
    {
        ShadowTimelineOutcome shadow = new(0, [new TimelineActionDrop("a", TimelineDropReason.VoiceLineUnregistered), new TimelineActionDrop("b", TimelineDropReason.SeamNotPlaced)], 0, []);

        string message = VideoCompileStepExecutor.ShadowFailureMessage(shadow);

        message.Should().StartWith("1 part(s) of this edit", "the narration line is not counted among the customer's parts");
        message.Should().Contain("a transition between two clips that cannot be made yet");
        message.Should().Contain("1 narration line of this edit could not be placed");
        message.Should().Contain("is a gap on our side");
        message.Should().NotContain("Remove or change", "the narration gap must never be read as the customer's edit to fix");
    }

    [Fact]
    public async Task A_line_the_registrar_cannot_name_is_refused_by_name_with_a_plain_sentence()
    {
        StepExecutionResult result = (await CompileAsync(new Registrar("vo1"))).Result;

        result.Status.Should().Be(StepStatus.Failed);
        result.FailureCode.Should().Be("NARRATION_LINE_HAS_NO_FILE");
        result.ErrorDetails.Should().Contain("has no audio file in the project");
        result.ErrorDetails.Should().NotContain("Remove or change", "nothing the customer changed is at fault");
        result.ErrorDetails.Should().Contain("Nothing you changed needs fixing");
    }

    private sealed class RecordingRegistrar : IVoiceLineFiles
    {
        public List<string> Lines { get; } = [];

        public Task<IReadOnlyDictionary<string, Guid>> RegisterAsync(Guid projectId, IReadOnlyList<VoiceLineToRegister> lines, CancellationToken ct, Guid? initiatedByUserId = null)
        {
            Lines.AddRange(lines.Select(l => l.LineId));
            return Task.FromResult<IReadOnlyDictionary<string, Guid>>(lines.ToDictionary(l => l.LineId, _ => RegisteredFile, StringComparer.Ordinal));
        }

        public Task<IReadOnlyDictionary<string, VoiceLineRegistration>> RegisterWithVoicesAsync(Guid projectId, IReadOnlyList<VoiceLineToRegister> lines, CancellationToken ct, Guid? initiatedByUserId = null)
        {
            Lines.AddRange(lines.Select(l => l.LineId));
            return Task.FromResult<IReadOnlyDictionary<string, VoiceLineRegistration>>(
                lines.ToDictionary(l => l.LineId, _ => new VoiceLineRegistration(RegisteredFile, null), StringComparer.Ordinal));
        }
    }

    [Fact]
    public async Task A_line_whose_published_project_file_is_in_the_run_is_laid_from_it_and_is_not_registered_again()
    {
        Guid execution = Guid.NewGuid(), published = Guid.Parse("eeeeeeee-0000-4000-8000-000000000051");
        string fileName = execution.ToString("N") + "-vo0-vo0.wav";
        string storageKey = "projects/" + ProjectId.ToString("D") + "/outputFiles/voiceover/" + execution.ToString("D") + "/" + fileName;
        DbContextOptions<WorkflowEngineDbContext> options = new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using (WorkflowEngineDbContext seed = new(options))
        {
            seed.ProjectFiles.Add(new ProjectFile
            {
                Id = published,
                ProjectId = ProjectId,
                OriginalFileName = fileName,
                OriginalPath = "Voiceovers/" + fileName,
                StorageKey = storageKey,
                StorageFileName = fileName,
                StorageBucket = "b",
                StoragePrefix = "p",
                Category = "outputFiles",
                MimeType = "audio/wav"
            });
            seed.SaveChanges();
        }

        RecordingRegistrar registrar = new();
        using WorkflowEngineDbContext db = new(options);
        Run run = await CompileAsync(registrar, execution, db);

        run.Result.Status.Should().Be(StepStatus.Completed, because: run.Result.ErrorDetails ?? run.Result.Output);
        run.Folded!.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Should()
            .Contain(c => c.AssetRef.ProjectFileId == published, "the line plays the project file the Voiceover step published");
        registrar.Lines.Should().BeEquivalentTo(["vo1"], "only a line with no published file is registered again");
    }

    [Fact]
    public async Task A_published_line_keeps_the_project_voice_it_was_spoken_in()
    {
        Guid execution = Guid.NewGuid(), published = Guid.Parse("eeeeeeee-0000-4000-8000-000000000052"), voice = Guid.Parse("cccccccc-0000-4000-8000-000000000052");
        string fileName = execution.ToString("N") + "-vo0-vo0.wav";
        string storageKey = "projects/" + ProjectId.ToString("D") + "/outputFiles/voiceover/" + execution.ToString("D") + "/" + fileName;
        DbContextOptions<WorkflowEngineDbContext> options = new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using (WorkflowEngineDbContext seed = new(options))
        {
            seed.ProjectFiles.Add(new ProjectFile
            {
                Id = published,
                ProjectId = ProjectId,
                OriginalFileName = fileName,
                OriginalPath = "Voiceovers/" + fileName,
                StorageKey = storageKey,
                StorageFileName = fileName,
                StorageBucket = "b",
                StoragePrefix = "p",
                Category = "outputFiles",
                MimeType = "audio/wav"
            });
            seed.SaveChanges();
        }

        RecordingRegistrar registrar = new();
        using WorkflowEngineDbContext db = new(options);
        Run run = await CompileAsync(registrar, execution, db, VoiceoverJson(voice.ToString("D")));

        run.Result.Status.Should().Be(StepStatus.Completed, because: run.Result.ErrorDetails ?? run.Result.Output);
        AnchorVoiceMix mix = RunTimelineVoiceMix.Read(run.Result.Output)!;
        mix.Lines.Single(l => l.LineId == "vo0").Voice.Should().Be(voice.ToString("D"), "the published line still names the project voice it was spoken in");
        mix.Lines.Single(l => l.LineId == "vo1").Voice.Should().Be(RunTimelineVoiceMix.LibraryVoice);
    }

    private sealed record Run(StepExecutionResult Result, EditTimeline? Folded);

    private static async Task<Run> CompileAsync(IVoiceLineFiles registrar, Guid? executionId = null, WorkflowEngineDbContext? db = null, string? voiceover = null)
    {
        string artifactJson = JsonSerializer.Serialize(Artifact(), ConfigOptions);

        Mock<IProjectFileWorkspace> workspace = new();
        workspace.Setup(w => w.ListFilesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ProjectWorkspaceFile>());
        workspace.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, key, destination, _) =>
            {
                if (key == VideoCompileReelFeatureTests.AnalysisKey) File.WriteAllText(destination, artifactJson);
                else File.WriteAllBytes(destination, [0x00, 0x01]);
                return Task.CompletedTask;
            });
        workspace.Setup(w => w.UploadArtifactAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync("projects/p/agentFiles/video-analysis/e/step-2-analysis.json");

        VideoCompileStepExecutor.ResetDrawtextAvailabilityCacheForTests();
        VideoCompileStepExecutor.ResetAmixNormalizeCacheForTests();
        ScreenInsertResolver.ResetPerspectiveAvailabilityCacheForTests();
        VideoCompileStepExecutor.ResetColorGradeFiltersCacheForTests();
        VideoCompileStepExecutor.ResetXfadeAvailabilityCacheForTests();

        Mock<IVideoToolRunner> toolRunner = new();
        toolRunner.Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VideoToolResult(0, "... drawtext perspective alphamerge xfade acrossfade colorbalance colorlevels hue eq ...", string.Empty, false));
        toolRunner.Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => !a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
            .ReturnsAsync(new VideoToolResult(0, string.Empty, string.Empty, false));
        toolRunner.Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => !a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VideoToolResult(0, string.Empty, string.Empty, false));
        toolRunner.Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => a.Contains("filter=amix")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VideoToolResult(0, "... normalize ...", string.Empty, false));

        Mock<IMediaProbe> mediaProbe = new();
        mediaProbe.Setup(p => p.ProbeAsync(It.IsAny<IMediaWorkspace>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaProbeResult(2, 0, 1, 0, 0, null, "pcm_s16le", 48000));

        ShadowAnchorsRegistry registry = new();
        FoldingWriter writer = new(registry);
        Mock<IServiceProvider> provider = new();
        provider.Setup(p => p.GetService(typeof(IRunTimelineWriter))).Returns(writer);
        provider.Setup(p => p.GetService(typeof(ShadowAnchorsRegistry))).Returns(registry);
        provider.Setup(p => p.GetService(typeof(IVoiceLineFiles))).Returns(registrar);
        if (db is not null) provider.Setup(p => p.GetService(typeof(WorkflowEngineDbContext))).Returns(db);
        Mock<IServiceScope> scope = new();
        scope.Setup(s => s.ServiceProvider).Returns(provider.Object);
        Mock<IServiceScopeFactory> scopeFactory = new();
        scopeFactory.Setup(f => f.CreateScope()).Returns(scope.Object);

        IOptions<VideoEditingOptions> editingOptions = Options.Create(new VideoEditingOptions
        {
            ScratchPath = Path.Combine(Path.GetTempPath(), "voice-line-asset-tests-" + Guid.NewGuid().ToString("N")),
            MaxConcurrentJobs = 1,
            AnalyzeTimeoutSeconds = 60,
            CompileTimeoutSeconds = 120
        });
        VideoCompileStepExecutor executor = new(toolRunner.Object, mediaProbe.Object, workspace.Object, scopeFactory.Object, editingOptions,
            NullLogger<VideoCompileStepExecutor>.Instance);

        VideoCompileStepConfig config = new VideoCompileStepConfig(Version: 1, Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2), AnalysisStepOrder: 2) with
        {
            KeepWholeSources = true,
            EnableVoiceover = true,
            VoiceoverStepOrder = 1,
            VoiceoverMode = VoiceoverMode.ReplaceDialogue,
            MuteSourceAudio = true,
            PrePaddingMs = 0,
            PostPaddingMs = 0,
            ShadowTimeline = true,
            ShadowOnly = true
        };
        WorkflowStep step = new() { Id = Guid.NewGuid(), StepOrder = 3, StepType = StepType.VideoCompile, VideoCompileConfigJson = JsonSerializer.Serialize(config, ConfigOptions) };
        WorkflowStep analyze = new() { Id = Guid.NewGuid(), StepOrder = 2, StepType = StepType.VideoAnalyze };
        WorkflowStep render = new() { Id = Guid.NewGuid(), StepOrder = 9, StepType = StepType.TimelineRender, TimelineRenderConfigJson = $"{{\"{RunTimelineConfigKeys.UseRunTimeline}\":true}}" };
        StepExecutionContext context = new()
        {
            Execution = new WorkflowExecution { Id = executionId ?? Guid.NewGuid(), ProjectId = ProjectId },
            Step = step,
            AllSteps = [analyze, step, render],
            AccumulatedOutput = "{}",
            StepOutputHistory =
            [
                new(1, "Voiceover", voiceover ?? VoiceoverJson()),
                new(2, "Analyze", "{}", OutputStorageKey: null, ArtifactStorageKey: VideoCompileReelFeatureTests.AnalysisKey)
            ],
            CurrentStepIndex = 2,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };
        context.ProgressReporter = (_, _, _, _, _, _) => Task.CompletedTask;
        return new Run(await executor.ExecuteAsync(context), writer.Folded);
    }

    private sealed class FoldingWriter(ShadowAnchorsRegistry registry) : IRunTimelineWriter
    {
        public string? Seed { get; private set; }
        public EditTimeline? Folded { get; private set; }

        public Task<RunTimelineHead> EnsureAsync(Guid executionId, string seedDocumentJson, CancellationToken ct)
        {
            Seed = seedDocumentJson;
            return Task.FromResult(new RunTimelineHead(executionId, ProjectId, 0, 1, seedDocumentJson));
        }

        public Task<TimelineCommitResult> CommitAsync(TimelineCommitRequest request, CancellationToken ct)
        {
            EditTimeline seed = JsonSerializer.Deserialize<EditTimeline>(Seed!, EditTimelineJson.Options)!;
            ITimelineAnchors anchors = registry.Get(request.ExecutionId) ?? new NoTimelineAnchors();
            TimelineBatch batch = new(Guid.NewGuid(), request.ExecutionId, request.StepResultId, null, null, null, null, null,
                TimelineBatchMode.Replace, 0, 1, 1, 0, request.Actions);
            TimelineFoldResult folded = new TimelineFold(new TimelinePrimitives(), anchors).Fold(seed, [batch]);
            Folded = folded.Document;
            return Task.FromResult(new TimelineCommitResult(true, TimelineItemKeys.KeysFor(request.Actions), folded.Dropped, 1));
        }

        public Task<TimelineSupersedeResult> SupersedeAsync(Guid executionId, Guid stepResultId, CancellationToken ct) =>
            Task.FromResult(new TimelineSupersedeResult(TimelineSupersedeOutcome.NothingToSupersede, 0, 0));
    }
}

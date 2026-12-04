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
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.Caching;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using ReelBolt.WorkflowEngine.Services.Voiceover;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The compile itself, run on the new engine with a narration line: the kept voice mix (the lines, the dialogue gate, the hold of the last frame)
/// reaches the compile's own in-memory fold and a fold from the stored artifact plus the compile's stored output, and both give the same document.
/// The shared fixture builds a scope that offers no voice-line registrar, so this file runs the compile with its own small harness that does.
/// </summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class VideoCompileVoiceMixShadowTests
{
    private static readonly Guid ProjectId = VideoCompileReelFeatureTests.ProjectId;
    private static readonly Guid RegisteredLineFile = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000001");
    private static readonly JsonSerializerOptions ConfigOptions = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    /// <summary>A registrar that answers one fixed project file for every line, and counts its calls.</summary>
    private sealed class FakeVoiceLineFiles : IVoiceLineFiles
    {
        public int Calls { get; private set; }
        public List<VoiceLineToRegister> Registered { get; } = [];

        public Task<IReadOnlyDictionary<string, Guid>> RegisterAsync(Guid projectId, IReadOnlyList<VoiceLineToRegister> lines, CancellationToken ct, Guid? initiatedByUserId = null)
        {
            Calls++;
            Registered.AddRange(lines);
            return Task.FromResult<IReadOnlyDictionary<string, Guid>>(lines.ToDictionary(l => l.LineId, _ => RegisteredLineFile, StringComparer.Ordinal));
        }

        /// <summary>Files each line under the project voice the Voiceover output recorded on it (what a real registrar settles on), so the kept voice is that one.</summary>
        public Task<IReadOnlyDictionary<string, VoiceLineRegistration>> RegisterWithVoicesAsync(Guid projectId, IReadOnlyList<VoiceLineToRegister> lines, CancellationToken ct, Guid? initiatedByUserId = null)
        {
            Calls++;
            Registered.AddRange(lines);
            return Task.FromResult<IReadOnlyDictionary<string, VoiceLineRegistration>>(lines.ToDictionary(
                l => l.LineId, l => new VoiceLineRegistration(RegisteredLineFile, Guid.TryParse(l.VoiceProject, out Guid voice) ? voice : null), StringComparer.Ordinal));
        }
    }

    /// <summary>A writer that folds the committed actions over the seed with the compile's registered anchors, as the stored fold does.</summary>
    private sealed class FoldingWriter(ShadowAnchorsRegistry registry) : IRunTimelineWriter
    {
        public string? SeedJson { get; private set; }
        public List<TimelineAction> Actions { get; } = [];
        public EditTimeline? Folded { get; private set; }

        Task<RunTimelineHead> IRunTimelineWriter.EnsureAsync(Guid executionId, string seedDocumentJson, CancellationToken ct)
        {
            SeedJson = seedDocumentJson;
            return Task.FromResult(new RunTimelineHead(executionId, ProjectId, 0, 1, seedDocumentJson));
        }

        public Task<TimelineCommitResult> CommitAsync(TimelineCommitRequest request, CancellationToken ct)
        {
            Actions.AddRange(request.Actions);
            EditTimeline seed = JsonSerializer.Deserialize<EditTimeline>(SeedJson!, EditTimelineJson.Options)!;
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

    private static readonly Guid SourceFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");

    private static VideoAnalysisArtifact Artifact() => ReelCompileFixture.SingleSourceArtifact(10.0) with
    {
        Sources = [new VideoAnalysisSourceInfo(0, "k", new VideoAnalysisMedia(10, 30, 1, 1920, 1080, "h264", "aac"), ProjectFileId: SourceFile)]
    };

    private static string Json(EditTimeline document) => JsonSerializer.Serialize(document, EditTimelineJson.Options);

    /// <summary>The Voiceover step output with the line's voice named on the line and on the step.</summary>
    private static string Voiceover(double startSec, double durationSec, string? voiceProject = null)
    {
        JsonObject root = JsonNode.Parse(ReelCompileFixture.VoiceoverJson(("vo0", startSec, durationSec, null, "And that is the whole story.")))!.AsObject();
        root["view"]!["lines"]![0]!["voiceId"] = "vendor-voice-1";
        if (voiceProject is not null) root["view"]!["lines"]![0]!["voiceProject"] = voiceProject;
        root["meta"] = new JsonObject { ["voice"] = new JsonObject { ["remoteVoiceId"] = "vendor-voice-1" } };
        return root.ToJsonString();
    }

    private sealed record Run(StepExecutionResult Result, FoldingWriter Writer, FakeVoiceLineFiles Lines, JsonObject? Output);

    private static async Task<Run> RunAsync(string voiceover, Func<VideoCompileStepConfig, VideoCompileStepConfig> config)
    {
        ShadowAnchorsRegistry registry = new();
        FoldingWriter writer = new(registry);
        FakeVoiceLineFiles lines = new();
        string artifactJson = JsonSerializer.Serialize(Artifact(), ConfigOptions);

        Mock<IProjectFileWorkspace> workspace = new();
        workspace.Setup(w => w.ListFilesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ProjectWorkspaceFile>());
        workspace.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, key, dest, _) =>
            {
                if (key == VideoCompileReelFeatureTests.AnalysisKey) File.WriteAllText(dest, artifactJson);
                else File.WriteAllBytes(dest, [0x00, 0x01]);
                return Task.CompletedTask;
            });
        workspace.Setup(w => w.UploadArtifactAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync("projects/p/agentFiles/video-analysis/e/step-4-edl.json");
        workspace.Setup(w => w.UploadArtifactAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.Is<string>(n => !n.Contains('/')), It.IsAny<string>(), It.IsAny<CancellationToken>(), "outputFiles"))
            .ReturnsAsync((Guid projectId, string _, string fileName, string _, CancellationToken _, string category) => $"projects/{projectId}/{category}/{fileName}");
        workspace.Setup(w => w.UploadBinaryFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<SummaryStatus>(),
                It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(), It.IsAny<string>(), It.IsAny<string?>()))
            .ReturnsAsync((Guid projectId, string _, string fileName, string mime, SummaryStatus _, FileIndexingStatus _, CancellationToken _, string category, string? _) =>
                new ProjectWorkspaceFile(Guid.NewGuid(), projectId, fileName, null, category, $"projects/{projectId}/{category}/{Guid.NewGuid():D}.mp4", mime, 1024, DateTime.UnixEpoch, null));
        workspace.Setup(w => w.RegisterStoredObjectAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(),
                It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync((Guid projectId, string key, string fileName, string mime, long size, SummaryStatus _, FileIndexingStatus _, CancellationToken _, string category) =>
                new ProjectWorkspaceFile(Guid.NewGuid(), projectId, fileName, null, category, key, mime, size, DateTime.UnixEpoch, null));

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
            .ReturnsAsync(new MediaProbeResult(10, 30, 1, 1920, 1080, "h264", "aac", 48000));

        Mock<IServiceProvider> provider = new();
        provider.Setup(p => p.GetService(typeof(IRunTimelineWriter))).Returns(writer);
        provider.Setup(p => p.GetService(typeof(ShadowAnchorsRegistry))).Returns(registry);
        provider.Setup(p => p.GetService(typeof(IVoiceLineFiles))).Returns(lines);
        Mock<IServiceScope> scope = new();
        scope.Setup(s => s.ServiceProvider).Returns(provider.Object);
        Mock<IServiceScopeFactory> scopeFactory = new();
        scopeFactory.Setup(f => f.CreateScope()).Returns(scope.Object);

        IOptions<VideoEditingOptions> editingOptions = Options.Create(new VideoEditingOptions
        {
            ScratchPath = Path.Combine(Path.GetTempPath(), "video-compile-voicemix-shadow-tests", Guid.NewGuid().ToString("N")),
            MaxConcurrentJobs = 1,
            AnalyzeTimeoutSeconds = 60,
            CompileTimeoutSeconds = 120
        });
        VideoCompileStepExecutor executor = new(toolRunner.Object, mediaProbe.Object, workspace.Object, scopeFactory.Object, editingOptions,
            NullLogger<VideoCompileStepExecutor>.Instance);

        VideoCompileStepConfig cfg = config(new VideoCompileStepConfig(Version: 1, Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2), AnalysisStepOrder: 1));
        WorkflowStep step = new() { Id = Guid.NewGuid(), StepOrder = 4, StepType = StepType.VideoCompile, VideoCompileConfigJson = JsonSerializer.Serialize(cfg, ConfigOptions) };
        WorkflowStep render = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 9,
            StepType = StepType.TimelineRender,
            TimelineRenderConfigJson = $"{{\"{RunTimelineConfigKeys.UseRunTimeline}\":true}}"
        };
        string decisionJson = ReelCompileFixture.DecisionJson("s0");
        List<StepOutputHistoryEntry> history =
        [
            new(1, "Analyze", "{}", OutputStorageKey: null, ArtifactStorageKey: VideoCompileReelFeatureTests.AnalysisKey),
            new(2, "StoryEditor", decisionJson),
            new(VideoCompileReelFeatureTests.VoiceoverStepOrder, "Voiceover", voiceover)
        ];
        StepExecutionContext context = new()
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = ProjectId },
            Step = step,
            AllSteps = [step, render],
            AccumulatedOutput = decisionJson,
            StepOutputHistory = history,
            CurrentStepIndex = history.Count,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };
        context.ProgressReporter = (_, _, _, _, _, _) => Task.CompletedTask;

        StepExecutionResult result = await executor.ExecuteAsync(context);
        JsonObject? output = result.Status == StepStatus.Completed ? JsonNode.Parse(result.Output)!.AsObject() : null;
        return new Run(result, writer, lines, output);
    }

    private static Func<VideoCompileStepConfig, VideoCompileStepConfig> Config(bool shadowOnly, VoiceoverMode mode) => c => c with
    {
        EnableVoiceover = true,
        VoiceoverStepOrder = VideoCompileReelFeatureTests.VoiceoverStepOrder,
        VoiceoverMode = mode,
        VoiceoverDuckDb = -14,
        VoiceoverDuckRampMs = 250,
        PrePaddingMs = 0,
        PostPaddingMs = 0,
        ShadowTimeline = true,
        ShadowOnly = shadowOnly
    };

    private static EditTimeline Refold(Run run)
    {
        FootageAnchors stored = new(Artifact());
        FootageAnchorsPart.ApplyKept(stored, null, null, null, RunTimelineVoiceMix.Read(run.Output!.ToJsonString()), RunTimelineResolvedSpans.Read(run.Output!.ToJsonString()));
        EditTimeline seed = JsonSerializer.Deserialize<EditTimeline>(run.Writer.SeedJson!, EditTimelineJson.Options)!;
        TimelineBatch batch = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, null, null, null, null, TimelineBatchMode.Replace, 0, 1, 1, 0, run.Writer.Actions);
        TimelineFoldResult refold = new TimelineFold(new TimelinePrimitives(), stored).Fold(seed, [batch]);
        refold.Dropped.Should().BeEmpty();
        return refold.Document;
    }

    [Fact]
    public async Task A_duck_dialogue_compile_hands_its_line_and_gate_to_its_own_fold_and_a_refold_matches()
    {
        Run run = await RunAsync(Voiceover(2.0, 3.0), Config(true, VoiceoverMode.DuckDialogue));

        run.Result.Status.Should().Be(StepStatus.Completed, because: run.Result.ErrorDetails ?? run.Result.Output);
        run.Lines.Calls.Should().Be(1);
        run.Lines.Registered.Select(l => (l.LineId, l.RemoteVoiceId)).Should().Equal(("vo0", "vendor-voice-1"));
        run.Writer.Folded.Should().NotBeNull("the compile committed its run timeline");
        MediaClip[] voice = [.. run.Writer.Folded!.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Where(c => c.AssetRef.ProjectFileId == RegisteredLineFile)];
        voice.Should().HaveCount(1, "the line is on the cut as an audio clip of the registered file");
        run.Writer.Folded.Tracks.Single(t => t.Items.Contains(voice[0])).Kind.ToString().Should().Contain("Audio", because: "a line is sound");

        Track dialogue = run.Writer.Folded.Tracks.Single(t => t.Name == TimelineFold.DialogTrack);
        dialogue.Duck.Should().NotBeNull();
        dialogue.Duck!.Keys.Should().NotBeNullOrEmpty("the kept gate gave the dialogue its duck keys");
        dialogue.Duck.Keys!.Min(k => k.Value).Should().BeApproximately(-14, 0.5);

        run.Output!["voiceMix"].Should().NotBeNull();
        Json(Refold(run)).Should().Be(Json(run.Writer.Folded));
    }

    [Fact]
    public async Task A_line_running_past_the_last_picture_puts_a_hold_clip_after_it_and_a_refold_matches()
    {
        Run run = await RunAsync(Voiceover(8.0, 3.0), Config(true, VoiceoverMode.DuckDialogue));

        run.Result.Status.Should().Be(StepStatus.Completed, because: run.Result.ErrorDetails ?? run.Result.Output);
        run.Output!["voiceover"]!["extendedForNarrationSec"]!.GetValue<double>().Should().Be(1.25);
        run.Writer.Folded.Should().NotBeNull();
        Track video = run.Writer.Folded!.Tracks.Single(t => t.Name == TimelineFold.VideoTrack);
        MediaClip last = video.Items.OfType<MediaClip>().OrderBy(c => c.RecordOut).Last();
        last.Hold.Should().BeTrue("the last frame is held until the line is done");
        last.RecordOut.Should().BeGreaterThan(video.Items.OfType<MediaClip>().Where(c => !c.Hold).Max(c => c.RecordOut));
        Json(Refold(run)).Should().Be(Json(run.Writer.Folded));
    }

    [Fact]
    public async Task A_compile_that_is_not_a_timeline_edition_keeps_no_voice_mix_and_registers_no_lines()
    {
        Run run = await RunAsync(Voiceover(2.0, 3.0), Config(false, VoiceoverMode.DuckDialogue));

        run.Lines.Calls.Should().Be(0, "only a timeline edition registers the spoken lines as project files");
        run.Result.Status.Should().Be(StepStatus.Failed,
            "a run whose film is rendered from the run timeline cannot lay a spoken line it never registered, and a clip is never placed with no file");
        run.Result.FailureCode.Should().Be("NARRATION_LINE_NOT_PLACED");
        run.Result.ErrorDetails.Should().Contain("our side").And.NotContain("Remove or change");
    }

    [Fact]
    public async Task A_line_spoken_in_a_project_voice_is_registered_under_it_and_kept_with_that_voice()
    {
        Guid voiceX = Guid.Parse("cccccccc-0000-4000-8000-0000000000aa");
        Run run = await RunAsync(Voiceover(2.0, 3.0, voiceX.ToString("D")), Config(true, VoiceoverMode.DuckDialogue));

        run.Result.Status.Should().Be(StepStatus.Completed, because: run.Result.ErrorDetails ?? run.Result.Output);
        run.Lines.Registered.Should().ContainSingle().Which.VoiceProject.Should().Be(voiceX.ToString("D"), "the compile passes the line's recorded project voice to the registrar");
        run.Output!["voiceMix"]!["lines"]![0]!["voice"]!.GetValue<string>().Should().Be(voiceX.ToString("D"), "the kept line names the voice it was filed under, not the library");
    }
}

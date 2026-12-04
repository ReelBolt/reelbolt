#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The run-timeline resolver's generated-clip half: a delivered clip is registered as a stored object and carried in the output's resolved
/// spans with its kind, file and output window; the batch names each one with a PlaceGeneratedClip the generated family folds; a kind the
/// timeline does not lay (screen content) is refused by name rather than dropped, and a seam bridge is capped at the compile's length.
/// </summary>
public class RunTimelineGeneratedClipsExecutorTests
{
    private static readonly Guid ProjectId = Guid.Parse("99999999-9999-4999-8999-999999999999");
    private const string AnalysisKey = VideoCompileReelFeatureTests.AnalysisKey;
    private const string ManifestKey = "manifest-key";

    private static readonly JsonSerializerOptions ConfigJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    private static VideoAnalysisArtifact Artifact() => ReelCompileFixture.ShotsArtifact(5, 5, 5, 5) with
    {
        Sources = [new VideoAnalysisSourceInfo(0, "k", new VideoAnalysisMedia(20, 30, 1, 320, 180, "h264", "aac"), ProjectFileId: Guid.NewGuid())]
    };

    private static string Decision() => JsonSerializer.Serialize(new
    {
        keep = new object[] { new { fromId = "s0", toId = "s0", reason = "a" }, new { fromId = "s2", toId = "s2", reason = "b" } },
        editRationale = "test",
        suggestedTitle = "Test"
    });

    private static string ClipKey(int ordinal) => $"projects/{ProjectId}/agentFiles/generated/e/step-4-v{ordinal}.mp4";

    private static string Manifest(params (string ClipId, string Purpose, string Anchor, int Duration)[] clips) => JsonSerializer.Serialize(new
    {
        version = 1,
        clips = clips.Select((c, i) => new
        {
            clipId = c.ClipId,
            purpose = c.Purpose,
            anchor = c.Anchor,
            status = "succeeded",
            storageKey = ClipKey(i + 1),
            durationSeconds = c.Duration
        })
    });

    private sealed record Harness(ResolveRunTimelineStepExecutor Executor, List<TimelineCommitRequest> Commits, List<string> Registered);

    private static Harness Build(string manifest, bool withProbe = true, Action<string>? onClipDownload = null, double probeSeconds = 2.0, WorkflowEngineDbContext? db = null, bool clipHasAudio = false)
    {
        var files = new Mock<IProjectFileWorkspace>();
        files
            .Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, long, CancellationToken>((_, key, dest, _, _) =>
            {
                if (key == AnalysisKey) File.WriteAllText(dest, JsonSerializer.Serialize(Artifact(), ConfigJson));
                else if (key == ManifestKey) File.WriteAllText(dest, manifest);
                else
                {
                    onClipDownload?.Invoke(dest);
                    File.WriteAllBytes(dest, [0x00, 0x01]);
                }

                return Task.CompletedTask;
            });

        List<TimelineCommitRequest> commits = [];
        List<string> registered = [];
        Dictionary<string, Guid> filesByKey = [];
        files
            .Setup(w => w.RegisterStoredObjectAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<long>(), It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync((Guid projectId, string key, string fileName, string mime, long size, SummaryStatus summary,
                FileIndexingStatus indexing, CancellationToken _, string category) =>
            {
                registered.Add(category + ":" + key);
                if (!filesByKey.TryGetValue(key, out Guid id)) filesByKey[key] = id = Guid.NewGuid();
                return new ProjectWorkspaceFile(id, projectId, fileName, null, category, key, mime, size, DateTime.UnixEpoch, null);
            });

        var writer = new Mock<IRunTimelineWriter>();
        writer.Setup(w => w.EnsureAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, CancellationToken>((execution, seed, _) => Task.FromResult(new RunTimelineHead(execution, ProjectId, 0, 1, seed)));
        writer.Setup(w => w.CommitAsync(It.IsAny<TimelineCommitRequest>(), It.IsAny<CancellationToken>()))
            .Returns<TimelineCommitRequest, CancellationToken>((request, _) =>
            {
                commits.Add(request);
                return Task.FromResult(new TimelineCommitResult(true, TimelineItemKeys.KeysFor(request.Actions), [], 1));
            });

        var probe = new Mock<IMediaProbe>();
        probe.Setup(p => p.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string _, CancellationToken _) => Task.FromResult(new MediaProbeResult(
                probeSeconds, 30, 1, 320, 180, "h264", clipHasAudio ? "aac" : null, clipHasAudio ? 48000 : null)));

        var provider = new Mock<IServiceProvider>();
        provider.Setup(p => p.GetService(typeof(IRunTimelineWriter))).Returns(writer.Object);
        provider.Setup(p => p.GetService(typeof(ShadowAnchorsRegistry))).Returns(new ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors.ShadowAnchorsRegistry());
        if (withProbe) provider.Setup(p => p.GetService(typeof(IMediaProbe))).Returns(probe.Object);
        if (db is not null) provider.Setup(p => p.GetService(typeof(WorkflowEngineDbContext))).Returns(db);
        var scope = new Mock<IServiceScope>();
        scope.Setup(s => s.ServiceProvider).Returns(provider.Object);
        var factory = new Mock<IServiceScopeFactory>();
        factory.Setup(f => f.CreateScope()).Returns(scope.Object);

        var executor = new ResolveRunTimelineStepExecutor(files.Object, factory.Object, NullLogger<ResolveRunTimelineStepExecutor>.Instance);
        return new Harness(executor, commits, registered);
    }

    private static StepExecutionContext Context(int max = 8, GeneratedAudioMode? generatedAudio = null)
    {
        WorkflowStep step = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 5,
            StepType = StepType.ResolveRunTimeline,
            VideoCompileConfigJson = JsonSerializer.Serialize(new VideoCompileStepConfig(
                Version: 1,
                Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2),
                AnalysisStepOrder: 1,
                GeneratedClips: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 4),
                EnableGeneratedClips: true,
                MaxGeneratedClips: max,
                MaxSeamBridgeMs: 1000,
                PrePaddingMs: 0,
                PostPaddingMs: 0,
                GeneratedClipAudio: generatedAudio), ConfigJson)
        };
        return new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = ProjectId },
            Step = step,
            AllSteps = [step],
            AccumulatedOutput = Decision(),
            StepOutputHistory =
            [
                new StepOutputHistoryEntry(1, "Analyze", "{}", OutputStorageKey: null, ArtifactStorageKey: AnalysisKey),
                new StepOutputHistoryEntry(2, "StoryEditor", Decision()),
                new StepOutputHistoryEntry(4, "VideoGenerate", "{}", OutputStorageKey: null, ArtifactStorageKey: ManifestKey)
            ],
            CurrentStepIndex = 3,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };
    }

    [Fact]
    public async Task A_cutaway_a_cold_open_and_an_end_card_are_registered_and_carried_at_their_output_windows()
    {
        Harness harness = Build(Manifest(
            ("v1", "ColdOpen", "", 2),
            ("v2", "Cutaway", "s0", 2),
            ("v3", "EndCard", "", 2)));

        StepExecutionResult result = await harness.Executor.ExecuteAsync(Context());

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        harness.Registered.Should().HaveCount(3).And.OnlyContain(r => r.StartsWith("agentFiles:projects/" + ProjectId + "/agentFiles/generated/", StringComparison.Ordinal));

        IReadOnlyList<AnchorResolvedSpan> spans = RunTimelineResolvedSpans.Read(result.Output) ?? [];
        spans.Where(s => s.Kind == AnchorResolvedSpanKinds.Footage).Should().HaveCount(2);
        spans.Where(s => AnchorResolvedSpanKinds.IsGenerated(s.Kind)).Select(s => (s.Kind, s.OutputStartSec, s.OutputEndSec, s.FileId == Guid.Empty))
            .Should().Equal(
                (AnchorResolvedSpanKinds.ColdOpen, 0.0, 2.0, false),
                (AnchorResolvedSpanKinds.Cutaway, 2.0, 4.0, false),
                (AnchorResolvedSpanKinds.EndCard, 12.0, 14.0, false));

        harness.Commits.Should().ContainSingle();
        harness.Commits[0].Actions.Where(a => a.Kind == TimelineActionKind.PlaceGeneratedClip).Should().HaveCount(3);
        harness.Commits[0].Actions.Where(a => a.Kind == TimelineActionKind.KeepSpans).Should().HaveCount(2);
    }

    [Fact]
    public async Task MaxGeneratedClips_caps_the_applied_clips_and_drops_the_rest()
    {
        Harness harness = Build(Manifest(
            ("v1", "ColdOpen", "", 2),
            ("v2", "Cutaway", "s0", 2)));

        StepExecutionResult result = await harness.Executor.ExecuteAsync(Context(max: 1));

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        IReadOnlyList<AnchorResolvedSpan> spans = RunTimelineResolvedSpans.Read(result.Output)!;
        spans.Count(s => AnchorResolvedSpanKinds.IsGenerated(s.Kind)).Should().Be(1, "only the first clip fits the cap");
        harness.Registered.Should().HaveCount(1);
    }

    [Fact]
    public async Task Screen_content_is_laid_through_the_insert_path_and_never_carried_as_a_span()
    {
        Harness harness = Build(Manifest(("v1", "ScreenContent", "s0", 2)));

        StepExecutionResult result = await harness.Executor.ExecuteAsync(Context());

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        IReadOnlyList<AnchorResolvedSpan> spans = RunTimelineResolvedSpans.Read(result.Output)!;
        spans.Should().NotContain(s => s.Kind == AnchorResolvedSpanKinds.ScreenContent);
        harness.Registered.Should().BeEmpty("screen content is registered by the compile's insert path, not as a generated span");
    }

    [Theory]
    [InlineData(GeneratedAudioMode.Auto, true)]
    [InlineData(GeneratedAudioMode.Keep, true)]
    [InlineData(GeneratedAudioMode.Mute, false)]
    public async Task A_cold_open_carries_its_own_sound_unless_the_mode_mutes_it(GeneratedAudioMode mode, bool expected)
    {
        Harness harness = Build(Manifest(("v1", "ColdOpen", "", 2)), clipHasAudio: true);

        StepExecutionResult result = await harness.Executor.ExecuteAsync(Context(generatedAudio: mode));

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        AnchorResolvedSpan cold = RunTimelineResolvedSpans.Read(result.Output)!.Single(s => s.Kind == AnchorResolvedSpanKinds.ColdOpen);
        cold.Audio.Should().Be(expected, $"GeneratedClipAudio={mode} decides whether the cold open's own sound plays");
    }

    [Fact]
    public async Task A_cutaway_and_a_seam_bridge_are_picture_only_even_when_they_carry_sound()
    {
        Harness harness = Build(Manifest(
            ("v1", "Cutaway", "s0", 2),
            ("v2", "SeamBridge", "s0", 1)), clipHasAudio: true);

        StepExecutionResult result = await harness.Executor.ExecuteAsync(Context(generatedAudio: GeneratedAudioMode.Keep));

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        IReadOnlyList<AnchorResolvedSpan> spans = RunTimelineResolvedSpans.Read(result.Output)!
            .Where(s => AnchorResolvedSpanKinds.IsGenerated(s.Kind)).ToList();
        spans.Should().NotBeEmpty();
        spans.Should().OnlyContain(s => !s.Audio, "a cutaway leaves the film's sound alone and a seam bridge is picture only");
    }

    [Fact]
    public async Task An_end_card_carries_its_own_sound_unless_the_mode_mutes_it()
    {
        Harness harness = Build(Manifest(("v1", "EndCard", "", 2)), clipHasAudio: true);

        StepExecutionResult result = await harness.Executor.ExecuteAsync(Context(generatedAudio: GeneratedAudioMode.Mute));

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        RunTimelineResolvedSpans.Read(result.Output)!.Single(s => s.Kind == AnchorResolvedSpanKinds.EndCard).Audio.Should().BeFalse();
    }

    [Fact]
    public async Task A_seam_bridge_is_capped_at_the_compiles_length()
    {
        Harness harness = Build(Manifest(("v1", "SeamBridge", "s0", 5)));

        StepExecutionResult result = await harness.Executor.ExecuteAsync(Context());

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        AnchorResolvedSpan bridge = RunTimelineResolvedSpans.Read(result.Output)!.Single(s => s.Kind == AnchorResolvedSpanKinds.SeamBridge);
        (bridge.OutputEndSec - bridge.OutputStartSec).Should().BeApproximately(1.0, 1e-6, "MaxSeamBridgeMs caps it at one second");
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("[1,2,3]")]
    [InlineData("{\"version\":1}")]
    public async Task A_manifest_that_cannot_be_read_is_refused_by_name(string manifest)
    {
        Harness harness = Build(manifest);

        StepExecutionResult result = await harness.Executor.ExecuteAsync(Context());

        result.Status.Should().Be(StepStatus.Failed, "an unreadable manifest is not the same as one that names no clips");
        result.FailureCode.Should().Be("RENDER_SETTING_UNAVAILABLE");
        result.ErrorDetails.Should().Contain("manifest");
        harness.Commits.Should().BeEmpty();
    }

    [Fact]
    public async Task An_unknown_purpose_is_named_without_echoing_it()
    {
        string poison = new string('a', 5000) + "\u0007";
        Harness harness = Build(Manifest(("v1", poison, "s0", 2)));

        StepExecutionResult result = await harness.Executor.ExecuteAsync(Context());

        result.Status.Should().Be(StepStatus.Failed);
        result.FailureCode.Should().Be("RENDER_SETTING_UNAVAILABLE");
        result.ErrorDetails.Should().Contain("unknown purpose").And.NotContain("aaaa");
    }

    [Fact]
    public async Task A_probed_clip_is_downloaded_into_a_private_scratch_removed_after_the_probe()
    {
        string? directory = null;
        UnixFileMode? mode = null;
        Harness harness = Build(Manifest(("v1", "ColdOpen", "", 2)), onClipDownload: dest =>
        {
            directory = Path.GetDirectoryName(dest);
            if (!OperatingSystem.IsWindows()) mode = File.GetUnixFileMode(directory!);
        });

        StepExecutionResult result = await harness.Executor.ExecuteAsync(Context());

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        directory.Should().NotBeNull();
        Path.GetFileName(directory!).Should().StartWith("rt-generated-");
        Directory.Exists(directory!).Should().BeFalse("the scratch is removed after the probe");
        if (!OperatingSystem.IsWindows())
        {
            UnixFileMode others = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            (mode!.Value & others).Should().Be(UnixFileMode.None, "no other user may read the project's media");
        }
    }

    private static string ManifestAt(string storageKey, string purpose = "ColdOpen", string anchor = "") =>
        JsonSerializer.Serialize(new
        {
            version = 1,
            clips = new object[] { new { clipId = "v1", purpose, anchor, status = "succeeded", storageKey, durationSeconds = 2 } }
        });

    private static StepExecutionContext TakeSelectionContext(int takeStep = 6) => new()
    {
        Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = ProjectId },
        Step = new WorkflowStep
        {
            Id = Guid.NewGuid(),
            StepOrder = 5,
            StepType = StepType.ResolveRunTimeline,
            VideoCompileConfigJson = JsonSerializer.Serialize(new VideoCompileStepConfig(
                Version: 1,
                Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2),
                AnalysisStepOrder: 1,
                GeneratedClips: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 4),
                TakeSelection: new ExtractInputRef(ExtractInputSource.Step, StepOrder: takeStep),
                EnableGeneratedClips: true,
                PrePaddingMs: 0,
                PostPaddingMs: 0), ConfigJson)
        },
        AllSteps = [],
        AccumulatedOutput = Decision(),
        StepOutputHistory =
        [
            new StepOutputHistoryEntry(1, "Analyze", "{}", OutputStorageKey: null, ArtifactStorageKey: AnalysisKey),
            new StepOutputHistoryEntry(2, "StoryEditor", Decision()),
            new StepOutputHistoryEntry(4, "VideoGenerate", "{}", OutputStorageKey: null, ArtifactStorageKey: ManifestKey),
            new StepOutputHistoryEntry(6, "TakeSelection", "{\"selected\":[{\"takeId\":\"v1t2\"}],\"planRationale\":\"\"}")
        ],
        CurrentStepIndex = 3,
        IterationCount = 0,
        CorrelationId = "test",
        CancellationToken = CancellationToken.None
    };

    [Fact]
    public async Task A_key_outside_the_generated_prefix_is_refused_by_name()
    {
        Harness harness = Build(ManifestAt("projects/other/agentFiles/generated/x.mp4"));

        StepExecutionResult result = await harness.Executor.ExecuteAsync(Context());

        result.Status.Should().Be(StepStatus.Failed);
        result.FailureCode.Should().Be("RENDER_SETTING_UNAVAILABLE");
        result.ErrorDetails.Should().Contain("prefix");
        harness.Registered.Should().BeEmpty();
    }

    [Fact]
    public async Task A_cutaway_is_bounded_by_the_manifests_requested_length_not_the_probe()
    {
        Harness harness = Build(Manifest(("v1", "Cutaway", "s0", 1)), probeSeconds: 3.0);

        StepExecutionResult result = await harness.Executor.ExecuteAsync(Context());

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        AnchorResolvedSpan cutaway = RunTimelineResolvedSpans.Read(result.Output)!.Single(s => s.Kind == AnchorResolvedSpanKinds.Cutaway);
        (cutaway.OutputEndSec - cutaway.OutputStartSec).Should().BeApproximately(1.0, 1e-6, "the manifest asked for one second, whatever the probe says");
    }

    [Fact]
    public async Task A_cutaway_shorter_than_the_compile_minimum_is_not_carried()
    {
        Harness harness = Build(Manifest(("v1", "Cutaway", "s0", 0)), probeSeconds: 0.05);

        StepExecutionResult result = await harness.Executor.ExecuteAsync(Context());

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        RunTimelineResolvedSpans.Read(result.Output)!.Should().NotContain(s => s.Kind == AnchorResolvedSpanKinds.Cutaway);
    }

    [Fact]
    public async Task The_take_selection_drops_a_non_selected_take_before_it_is_carried()
    {
        Harness harness = Build(Manifest(("v1t1", "Cutaway", "s0", 2), ("v1t2", "Cutaway", "s0", 2)));

        StepExecutionResult result = await harness.Executor.ExecuteAsync(TakeSelectionContext());

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        IReadOnlyList<AnchorResolvedSpan> cutaways = [.. RunTimelineResolvedSpans.Read(result.Output)!.Where(s => s.Kind == AnchorResolvedSpanKinds.Cutaway)];
        cutaways.Should().ContainSingle().Which.OriginIds.Should().Equal("v1t2");
        harness.Registered.Should().ContainSingle();
    }

    [Fact]
    public async Task Without_a_take_selection_every_take_is_placed()
    {
        Harness harness = Build(Manifest(("v1t1", "Cutaway", "s0", 2), ("v1t2", "Cutaway", "s0", 2)));

        StepExecutionResult result = await harness.Executor.ExecuteAsync(Context());

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        RunTimelineResolvedSpans.Read(result.Output)!.Count(s => s.Kind == AnchorResolvedSpanKinds.Cutaway)
            .Should().Be(2, "with no selection the compile keeps every delivered take, as the run timeline must");
        harness.Registered.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_seam_bridge_on_a_selected_shot_is_kept_because_the_compile_never_filters_bridges()
    {
        Harness harness = Build(Manifest(
            ("v1t1", "Cutaway", "s0", 2),
            ("v1t2", "Cutaway", "s0", 2),
            ("v1t3", "SeamBridge", "s0", 1)));

        StepExecutionResult result = await harness.Executor.ExecuteAsync(TakeSelectionContext());

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        IReadOnlyList<AnchorResolvedSpan> spans = RunTimelineResolvedSpans.Read(result.Output)!;
        spans.Where(s => s.Kind == AnchorResolvedSpanKinds.Cutaway).Should().ContainSingle().Which.OriginIds.Should().Equal("v1t2");
        spans.Should().Contain(s => s.Kind == AnchorResolvedSpanKinds.SeamBridge);
    }

    [Fact]
    public async Task A_missing_take_selection_names_the_take_selection()
    {
        Harness harness = Build(Manifest(("v1", "Cutaway", "s0", 2)));

        StepExecutionResult result = await harness.Executor.ExecuteAsync(TakeSelectionContext(takeStep: 7));

        result.Status.Should().Be(StepStatus.Failed);
        result.FailureCode.Should().Be("RENDER_SETTING_UNAVAILABLE");
        result.ErrorDetails.Should().Contain("take selection");
    }

    [Fact]
    public async Task Registering_the_same_storage_key_twice_reuses_the_file_row()
    {
        string storageKey = ClipKey(1);
        Guid existing = Guid.NewGuid();
        WorkflowEngineDbContext db = new(new DbContextOptionsBuilder<WorkflowEngineDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.ProjectFiles.Add(new ProjectFile
        {
            Id = existing,
            ProjectId = ProjectId,
            OriginalFileName = "step-4-v1.mp4",
            Category = "agentFiles",
            StorageKey = storageKey,
            MimeType = "video/mp4",
            SizeBytes = 2
        });
        await db.SaveChangesAsync();

        Harness harness = Build(Manifest(("v1", "ColdOpen", "", 2)), db: db);

        StepExecutionResult result = await harness.Executor.ExecuteAsync(Context());

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        harness.Registered.Should().BeEmpty("the storage key already names a project file");
        RunTimelineResolvedSpans.Read(result.Output)!.Single(s => s.Kind == AnchorResolvedSpanKinds.ColdOpen).FileId.Should().Be(existing);
    }
}

#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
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
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Billing;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// Privacy, through the TimelineRender step itself: the executor reads the run timeline head, finds every censoring compile of the run (its
/// history, or its stored step results for a forked or linked run), asks the guard, and only a clearance reaches the renderer. A refusal makes no
/// frame (the renderer's tool runner is never touched, nothing is downloaded); a cleared run delivers a film whose censored window is blank.
/// </summary>
public sealed class TimelineRenderCensorExecutorTests : IDisposable
{
    private static readonly Guid ProjectId = Guid.Parse("c7c7c7c7-0000-4000-8000-0000000000c7");
    private static readonly Guid OrgId = Guid.Parse("0b0b0b0b-0000-4000-8000-00000000000b");
    private static readonly Guid RedFile = Guid.Parse("f3f3f3f3-0000-4000-8000-0000000000f3");
    private static readonly Guid BlueFile = Guid.Parse("f4f4f4f4-0000-4000-8000-0000000000f4");
    private static readonly EditTimelineSettings Settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);

    // The compile's program: red source 0..2 s, then blue source 0..2 s; its censored stretch is 1.0 s to 3.0 s.
    private static readonly CensorPlacement[] Placements = [new(0, 0, 2, 0, 2, 1, new AssetRef(AssetRefKind.ProjectFile, RedFile)), new(1, 0, 2, 2, 4, 1, new AssetRef(AssetRefKind.ProjectFile, BlueFile))];

    private readonly string _work = Path.Combine(Path.GetTempPath(), "tr-censor-exec-" + Guid.NewGuid().ToString("N"));

    public TimelineRenderCensorExecutorTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static EditTimeline Film(Action<List<Item>>? change = null, bool extraPicture = false)
    {
        List<Item> clips =
        [
            new MediaClip(Guid.NewGuid(), "red", 0, 60, new AssetRef(AssetRefKind.ProjectFile, RedFile)),
            new MediaClip(Guid.NewGuid(), "blue", 60, 120, new AssetRef(AssetRefKind.ProjectFile, BlueFile))
        ];
        change?.Invoke(clips);
        List<Track> tracks = [new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 64, false, true, false, false, null, clips)];
        if (extraPicture)
            tracks.Add(new Track(Guid.NewGuid(), TrackKind.Video, "V2", null, 64, false, true, false, false, null,
                [new MediaClip(Guid.NewGuid(), "back", 30, 90, new AssetRef(AssetRefKind.ProjectFile, RedFile))]));
        return new EditTimeline(Guid.NewGuid(), ProjectId, "run", Settings, tracks, [], null, null);
    }

    private static string CompileOutput(IEnumerable<CensorPlacement>? placements = null, bool complete = true, string? extra = null)
    {
        CensorPlacement[] list = [.. placements ?? Placements];
        JsonObject o = new()
        {
            ["censorRegions"] = 1,
            ["censorWindows"] = RunTimelineCensorGuard.WindowsNode([RunTimelineCensorGuard.Widen(0, 1.0, 3.0, 30, 1)]),
            ["censorPlacements"] = RunTimelineCensorGuard.PlacementsNode(list),
            ["censorPlacementsSha256"] = RunTimelineCensorGuard.PlacementsSha(list),
            ["censorFps"] = 30.0,
            ["censorTimelineComplete"] = complete
        };
        if (extra is not null)
            o["timelineDrops"] = JsonNode.Parse(extra);
        return o.ToJsonString();
    }

    private sealed record Rendered(StepExecutionResult Result, Mock<IVideoToolRunner>? Runner, Mock<IProjectFileWorkspace> Workspace, string? Delivered);

    /// <param name="history">The compile's output in the run's history (null: not there).</param>
    /// <param name="stored">The compile's output in the stored step results of the run (null: not there).</param>
    private async Task<Rendered> RunAsync(
        EditTimeline head, string? history, string? stored = null, bool real = false, IReadOnlyList<TimelineBatch>? batches = null,
        EditTimeline? committed = null, string compileConfig = """{"version":1,"censorLabels":["face"]}""", bool headMovesWhileRead = false,
        EditTimeline? scopedDocument = null, bool scopeToCompile = false, StepType compileType = StepType.VideoCompile)
    {
        WorkflowEngineDbContext db = new(new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        Guid executionId = Guid.NewGuid(), workflowId = Guid.NewGuid();
        string redPath = Path.Combine(_work, "red.mp4"), bluePath = Path.Combine(_work, "blue.mp4");
        if (real)
        {
            Ffmpeg("color=c=red:s=320x180:r=30", redPath);
            Ffmpeg("color=c=blue:s=320x180:r=30", bluePath);
        }

        foreach ((Guid id, string name) in new[] { (RedFile, "red.mp4"), (BlueFile, "blue.mp4") })
        {
            db.ProjectFiles.Add(new ProjectFile
            {
                Id = id,
                ProjectId = ProjectId,
                OriginalFileName = name,
                StorageKey = ReelBolt.Shared.ProjectFilePath.BuildStorageKey(ProjectId, "userFiles", null, name),
                MimeType = "video/mp4",
                SizeBytes = 100
            });
        }

        db.WorkflowDefinitions.Add(new WorkflowDefinition { Id = workflowId, ProjectId = ProjectId, Name = "w", Kind = WorkflowDefinitionKind.TimelineRender, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        WorkflowStep compile = new() { Id = Guid.NewGuid(), StepOrder = 1, StepType = StepType.ResolveRunTimeline, PlanConfigJson = PlanConfig.With(compileConfig) };
        WorkflowStep render = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 2,
            StepType = StepType.TimelineRender,
            TimelineRenderConfigJson = JsonSerializer.Serialize(
                new TimelineRenderStepConfig(Guid.Empty, UseRunTimeline: true, Preset: TimelineRenderPreset.Master, RegisterProjectFile: false,
                    ScopeStepIds: scopeToCompile ? [compile.Id] : null), TimelineRenderStepExecutor.ConfigJsonOptions)
        };
        if (stored is not null)
        {
            db.WorkflowStepResults.Add(new WorkflowStepResult
            {
                Id = Guid.NewGuid(),
                WorkflowExecutionId = executionId,
                WorkflowStepId = compile.Id,
                OutputJson = stored,
                Status = StepStatus.Completed,
                ExecutedAt = DateTime.UtcNow
            });
        }

        await db.SaveChangesAsync();

        Mock<IRunTimelineStore> store = new();
        RunTimelineHead headRow = new(executionId, ProjectId, 7, 1, JsonSerializer.Serialize(head, EditTimelineJson.Options));
        int headReads = 0;
        store.Setup(s => s.GetHeadAsync(executionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => headMovesWhileRead && ++headReads > 1 ? headRow with { Revision = headRow.Revision + 1 } : headRow);
        // The censoring compile's own batch committed at revision 5, when the run timeline was `committed` (default: the head itself).
        TimelineBatch own = new(Guid.NewGuid(), executionId, Guid.NewGuid(), null, null, null, null, null, TimelineBatchMode.Replace, 4, 5, 1, 0,
            [new TimelineAction(TimelineActionKind.KeepSpans, TimelineLane.Cut, ["s1"], new Dictionary<string, string>(), "", "", nameof(ReelBolt.Shared.Data.Models.StepType.VideoCompile), compile.Id)]);
        store.Setup(s => s.ListBatchesAsync(executionId, false, It.IsAny<CancellationToken>())).ReturnsAsync([own, .. batches ?? []]);
        store.Setup(s => s.GetSnapshotAsync(executionId, 5, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RunTimelineHead(executionId, ProjectId, 5, 1, JsonSerializer.Serialize(committed ?? head, EditTimelineJson.Options)));

        if (scopeToCompile && scopedDocument is not null)
        {
            RunTimelineScopedView view = new(
                headRow with { DocumentJson = JsonSerializer.Serialize(scopedDocument, EditTimelineJson.Options) },
                [own, .. batches ?? []],
                new Dictionary<long, EditTimeline> { [5] = committed ?? head });
            store.Setup(s => s.GetScopedAsync(executionId, It.IsAny<IReadOnlySet<Guid>>(), It.IsAny<CancellationToken>())).ReturnsAsync(view);
        }

        Mock<IServiceProvider> provider = new();
        provider.Setup(p => p.GetService(typeof(WorkflowEngineDbContext))).Returns(db);
        provider.Setup(p => p.GetService(typeof(IRunTimelineStore))).Returns(store.Object);
        Mock<IOrganizationEntitlements> entitlements = new();
        entitlements.Setup(e => e.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<OrganizationEntitlementSet>(new OrganizationEntitlementSet { Tier = "test", MaxOutputHeight = 4320 }));
        provider.Setup(p => p.GetService(typeof(IOrganizationEntitlements))).Returns(entitlements.Object);
        Mock<IServiceScope> scope = new();
        scope.Setup(s => s.ServiceProvider).Returns(provider.Object);
        Mock<IServiceScopeFactory> scopeFactory = new();
        scopeFactory.Setup(f => f.CreateScope()).Returns(scope.Object);

        string? delivered = null;
        Mock<IProjectFileWorkspace> workspace = new();
        workspace.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((Guid _, string key, string dest, CancellationToken _) =>
            {
                File.Copy(key.Contains("blue", StringComparison.Ordinal) ? bluePath : redPath, dest, overwrite: true);
                return Task.CompletedTask;
            });
        workspace.Setup(w => w.UploadArtifactAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .Returns((Guid _, string local, string name, string _, CancellationToken _, string _) =>
            {
                if (name.EndsWith(".mp4", StringComparison.Ordinal))
                {
                    delivered = Path.Combine(_work, "delivered.mp4");
                    File.Copy(local, delivered, overwrite: true);
                }

                return Task.FromResult($"projects/{ProjectId:D}/outputFiles/{name}");
            });

        VideoEditingOptions options = new() { ScratchPath = Path.Combine(_work, "scratch"), CompileTimeoutSeconds = 120, MaxConcurrentJobs = 2 };
        Mock<IVideoToolRunner>? mockRunner = real ? null : new Mock<IVideoToolRunner>();
        IVideoToolRunner runner = real
            ? new FfmpegVideoToolRunner(options, NullLogger<FfmpegVideoToolRunner>.Instance)
            : mockRunner!.Object;
        IMediaProbe probe = real
            ? new FfprobeMediaProbe(runner, options, NullLogger<FfprobeMediaProbe>.Instance)
            : new Mock<IMediaProbe>().Object;
        TimelineRenderStepExecutor executor = new(
            runner, probe, workspace.Object, Options.Create(options), scopeFactory.Object, NullLogger<TimelineRenderStepExecutor>.Instance);

        StepExecutionResult result = await executor.ExecuteAsync(new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = executionId, WorkflowDefinitionId = workflowId, ProjectId = ProjectId, OrganizationId = OrgId },
            Step = render,
            AllSteps = [compile, render],
            AccumulatedOutput = string.Empty,
            StepOutputHistory = history is null ? [] : [new StepOutputHistoryEntry(1, "compile", history)],
            CurrentStepIndex = 1,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        });
        return new Rendered(result, mockRunner, workspace, delivered);
    }

    private static void AssertRefusedWithNoFrame(Rendered run, string code = "CENSOR_NOT_CARRIED")
    {
        run.Result.Status.Should().Be(StepStatus.Failed);
        run.Result.ErrorDetails.Should().StartWith(code);
        run.Result.Retryable.Should().BeFalse("the same refusal comes back on every retry");
        run.Runner!.Invocations.Should().BeEmpty("no frame is produced for a refused run");
        run.Workspace.Verify(
            w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ---- refusals through the executor ----

    [Fact]
    public async Task A_censoring_compile_with_no_output_anywhere_refuses_and_nothing_is_touched() =>
        AssertRefusedWithNoFrame(await RunAsync(Film(), history: null));

    [Theory]
    [InlineData(StepType.VideoCompile)]
    [InlineData(StepType.ResolveRunTimeline)]
    public async Task A_censoring_compile_is_held_to_the_gate_whether_it_is_a_stored_compile_or_a_plan_step(StepType compileType)
    {
        string planConfig = """{"version":1,"shadowOnly":true,"censorLabels":["face"]}""";

        Rendered noOutput = await RunAsync(Film(), history: null, compileConfig: planConfig, compileType: compileType);
        Rendered partial = await RunAsync(Film(), CompileOutput(complete: false), compileConfig: planConfig, compileType: compileType);

        AssertRefusedWithNoFrame(noOutput);
        AssertRefusedWithNoFrame(partial);
    }

    [Fact]
    public async Task A_head_with_footage_put_back_over_the_window_refuses() =>
        AssertRefusedWithNoFrame(await RunAsync(Film(extraPicture: true), CompileOutput(), committed: Film()));

    [Fact]
    public async Task A_scoped_render_judges_the_scoped_document_and_not_the_head() =>
        AssertRefusedWithNoFrame(await RunAsync(Film(), CompileOutput(), committed: Film(), scopedDocument: Film(extraPicture: true), scopeToCompile: true));

    [Fact]
    public async Task A_scoped_render_whose_run_timeline_cannot_be_scoped_is_refused_by_name()
    {
        Rendered run = await RunAsync(Film(), CompileOutput(), scopeToCompile: true);

        run.Result.Status.Should().Be(StepStatus.Failed);
        run.Result.ErrorDetails.Should().StartWith("TIMELINE_NOT_FOUND");
    }

    [Fact]
    public async Task A_head_after_a_remove_item_ripple_refuses() =>
        AssertRefusedWithNoFrame(await RunAsync(Film(c => c.RemoveAt(0)), CompileOutput(), committed: Film()));

    [Fact]
    public async Task A_compile_whose_timeline_was_partial_refuses() =>
        AssertRefusedWithNoFrame(await RunAsync(Film(), CompileOutput(complete: false)));

    [Fact]
    public async Task A_compile_with_an_overlapping_seam_refuses() =>
        AssertRefusedWithNoFrame(await RunAsync(Film(), CompileOutput([new(0, 0, 2, 0, 2, 1, new AssetRef(AssetRefKind.ProjectFile, RedFile)), new(1, 0, 2, 1.5, 3.5, 1, new AssetRef(AssetRefKind.ProjectFile, BlueFile))])));

    [Fact]
    public async Task A_cut_written_by_another_step_refuses()
    {
        TimelineBatch foreign = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, null, null, null, null, TimelineBatchMode.Amend, 0, 1, 1, 0,
            [new TimelineAction(TimelineActionKind.KeepSpans, TimelineLane.Cut, ["s1"], new Dictionary<string, string>(), "", "", "agent", Guid.NewGuid())]);

        AssertRefusedWithNoFrame(await RunAsync(Film(), CompileOutput(), batches: [foreign]));
    }

    [Fact]
    public async Task A_compile_that_could_not_place_something_for_want_of_parity_refuses_with_its_own_code() =>
        AssertRefusedWithNoFrame(
            await RunAsync(Film(), CompileOutput(extra: """[{"item":"k","reason":"NoParity"}]""", complete: false), compileConfig: """{"version":1}"""),
            "RENDER_PART_UNPLACEABLE");

    [Theory]
    [InlineData("""{"musicGainDb":40,"seams":[]}""")]
    [InlineData("""{"musicGainDb":-80,"seams":[]}""")]
    [InlineData("""{"seams":[{"spanId":"s1","treatment":"blend","durationSec":99,"overlapSec":0.5,"xfade":"fade"}]}""")]
    [InlineData("""{"seams":[{"spanId":"s1","treatment":"blend","durationSec":1,"overlapSec":99,"xfade":"fade"}]}""")]
    [InlineData("""{"audioLayout":"7.1","seams":[]}""")]
    [InlineData("""{"seams":[{"spanId":"s1","treatment":"wipe","durationSec":1,"overlapSec":0.5,"xfade":"fade"}]}""")]
    public async Task A_kept_plan_that_cannot_be_read_back_refuses_the_film_with_a_plain_refunded_sentence(string plan)
    {
        JsonObject output = JsonNode.Parse(CompileOutput())!.AsObject();
        output["programPlan"] = JsonNode.Parse(plan);

        Rendered run = await RunAsync(Film(), output.ToJsonString(), compileConfig: """{"version":1,"shadowOnly":true,"shadowTimeline":true}""");

        AssertRefusedWithNoFrame(run, "RENDER_SAVED_OUTPUT_UNREADABLE");
        run.Result.FailureCode.Should().Be("RENDER_SAVED_OUTPUT_UNREADABLE");
        run.Result.FailureClass.Should().Be(FailureClass.PlatformInternal, "a plan the server wrote is a gap of ours: refunded");
        run.Result.Output.Should().NotContain("MusicGainDb").And.NotContain("DurationSec").And.NotContain("OverlapSec").And.NotContainEquivalentOf("audioLayout")
            .And.NotContainEquivalentOf("programPlan");
    }

    // ---- a compile that could not place something the film is to carry ----

    [Theory]
    [InlineData("NoParity")]
    [InlineData("SeamNotPlaced")]
    [InlineData("FadesNotKept")]
    [InlineData("AnchorCutAway")]
    [InlineData("TargetGone")]
    [InlineData("NoCompiler")]
    [InlineData("LaneNotWritable")]
    [InlineData("Overlap")]
    [InlineData("ValidatorRefused")]
    [InlineData("AReasonThisBuildDoesNotKnow")]
    public async Task A_compile_that_could_not_place_a_part_of_the_film_for_any_reason_refuses_the_render_by_name(string reason)
    {
        Rendered run = await RunAsync(Film(), CompileOutput(extra: "[{\"item\":\"k\",\"reason\":\"" + reason + "\"}]"), compileConfig: """{"version":1,"shadowTimeline":true,"shadowOnly":true}""");

        AssertRefusedWithNoFrame(run, "RENDER_PART_UNPLACEABLE");
        run.Result.FailureClass.Should().Be(FailureClass.PlatformInternal);
    }

    [Fact]
    public async Task A_voice_line_that_was_not_registered_is_a_failed_write_that_is_retried_not_a_part_the_render_cannot_make()
    {
        Rendered run = await RunAsync(Film(), CompileOutput(extra: """[{"item":"k","reason":"VoiceLineUnregistered"}]"""), compileConfig: """{"version":1,"shadowTimeline":true,"shadowOnly":true}""");

        run.Result.Status.Should().Be(StepStatus.Failed);
        run.Result.ErrorDetails.Should().StartWith("RENDER_NOT_WRITTEN");
        run.Result.FailureCode.Should().Be("RENDER_NOT_WRITTEN");
        run.Result.FailureClass.Should().Be(FailureClass.PlatformInternal);
        run.Result.Retryable.Should().BeTrue("a failed write comes back right the next time");
        run.Runner!.Invocations.Should().BeEmpty("no frame is produced for a run that was not written");
    }

    [Fact]
    public async Task A_deterministic_drop_next_to_a_voice_line_that_was_not_registered_is_still_not_retried()
    {
        Rendered run = await RunAsync(Film(), CompileOutput(extra: """[{"item":"a","reason":"VoiceLineUnregistered"},{"item":"b","reason":"SeamNotPlaced"}]"""), compileConfig: """{"version":1,"shadowTimeline":true,"shadowOnly":true}""");

        AssertRefusedWithNoFrame(run, "RENDER_PART_UNPLACEABLE");
    }

    // ---- a compile output written before the program plan existed ----

    private static string OldOutput(string json)
    {
        JsonObject o = JsonNode.Parse(CompileOutput())!.AsObject();
        foreach (KeyValuePair<string, JsonNode?> member in JsonNode.Parse(json)!.AsObject().ToList())
            o[member.Key] = member.Value?.DeepClone();
        return o.ToJsonString();
    }

    [Theory]
    [InlineData("""{"programFade":{"videoInSec":0.5,"color":"black"}}""")]
    [InlineData("""{"music":{"gain":{"source":"absolute","gainDb":-9}}}""")]
    [InlineData("""{"transitions":{"treatments":{"HardCut":2,"Dissolve":1}}}""")]
    [InlineData("""{"transitions":{"treatments":{"HardCut":2,"AudioOnly":1}}}""")]
    public async Task A_compile_output_that_used_the_fades_the_music_level_or_a_transition_without_a_kept_plan_is_refused_by_name(string used)
    {
        Rendered run = await RunAsync(Film(), OldOutput(used), compileConfig: """{"version":1,"shadowTimeline":true,"shadowOnly":true}""");

        AssertRefusedWithNoFrame(run, "RENDER_OUTPUT_OUTDATED");
        run.Result.FailureClass.Should().Be(FailureClass.PlatformInternal);
        run.Result.ErrorDetails.Should().Contain(RunTimelineProgramPlan.MissingMessage);
    }

    [Fact]
    public async Task The_same_output_with_its_kept_plan_is_not_refused_for_that()
    {
        string withPlan = OldOutput("""{"programFade":{"videoInSec":0.5,"color":"black"},"programPlan":{"fade":{"videoInSec":0.5,"videoOutSec":0,"audioInSec":0,"audioOutSec":0,"color":"black"},"seams":[]}}""");

        Rendered run = await RunAsync(Film(), withPlan, compileConfig: """{"version":1,"shadowTimeline":true,"shadowOnly":true}""");

        (run.Result.ErrorDetails ?? string.Empty).Should().NotContain(RunTimelineProgramPlan.MissingMessage);
    }

    [Fact]
    public async Task A_mute_compile_output_without_a_mute_plan_is_refused_by_name()
    {
        Rendered run = await RunAsync(Film(), """{"status":"completed"}""",
            compileConfig: """{"version":1,"shadowTimeline":true,"shadowOnly":true,"silenceTrim":{"mode":"Mute"}}""");

        run.Result.Status.Should().Be(StepStatus.Failed);
        run.Result.ErrorDetails.Should().StartWith(RunTimelineSilenceMute.MissingCode);
        run.Result.ErrorDetails.Should().Contain(RunTimelineSilenceMute.MissingMessage);
        run.Runner!.Invocations.Should().BeEmpty("a refused run produces no frame");
    }

    [Fact]
    public async Task A_mute_compile_output_that_planned_nothing_is_not_refused_for_that()
    {
        Rendered run = await RunAsync(Film(), """{"status":"completed","silenceTrim":{"applied":false,"mode":"Mute","muteSpansPlanned":true,"muteSpans":[]}}""",
            compileConfig: """{"version":1,"shadowTimeline":true,"shadowOnly":true,"silenceTrim":{"mode":"Mute"}}""");

        (run.Result.ErrorDetails ?? string.Empty).Should().NotContain(RunTimelineSilenceMute.MissingMessage);
    }

    // ---- a STORED editor timeline is cleared because it was loaded from an edit_timelines row, never on its name or id ----

    /// <summary>The document name and id the row's document carries, and what its row says; the run it was seeded from is censoring (or not).</summary>
    private async Task<Rendered> RunStoredAsync(string documentName = "My edit", bool documentIdIsAnExecutionId = false, bool seededFromACensoringRun = false)
    {
        WorkflowEngineDbContext db = new(new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        Guid timelineId = Guid.NewGuid(), workflowId = Guid.NewGuid(), seedExecutionId = Guid.NewGuid();
        Guid documentId = documentIdIsAnExecutionId ? seedExecutionId : timelineId;
        db.WorkflowDefinitions.Add(new WorkflowDefinition { Id = workflowId, ProjectId = ProjectId, Name = "w", Kind = WorkflowDefinitionKind.TimelineRender, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        db.WorkflowExecutions.Add(new WorkflowExecution { Id = seedExecutionId, WorkflowDefinitionId = workflowId, ProjectId = ProjectId });
        Guid? seed = null;
        if (seededFromACensoringRun)
        {
            WorkflowStep compile = new() { Id = Guid.NewGuid(), WorkflowDefinitionId = workflowId, StepOrder = 1, StepType = StepType.ResolveRunTimeline, PlanConfigJson = PlanConfig.With("""{"version":1,"censorLabels":["face"]}""") };
            db.WorkflowSteps.Add(compile);
            seed = Guid.NewGuid();
            db.WorkflowStepResults.Add(new WorkflowStepResult { Id = seed.Value, WorkflowExecutionId = seedExecutionId, WorkflowStepId = compile.Id, Status = StepStatus.Completed, ExecutedAt = DateTime.UtcNow, OutputJson = CompileOutput() });
        }

        EditTimeline document = Film() with { Id = documentId, Name = documentName };
        db.EditTimelines.Add(new EditTimelineEntity
        {
            Id = timelineId,
            ProjectId = ProjectId,
            Name = documentName,
            Revision = 1,
            DocumentJson = JsonSerializer.Serialize(document, EditTimelineJson.Options),
            SeedStepResultId = seed
        });
        await db.SaveChangesAsync();

        Mock<IServiceProvider> provider = new();
        provider.Setup(p => p.GetService(typeof(WorkflowEngineDbContext))).Returns(db);
        Mock<IOrganizationEntitlements> entitlements = new();
        entitlements.Setup(e => e.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<OrganizationEntitlementSet>(new OrganizationEntitlementSet { Tier = "test", MaxOutputHeight = 4320 }));
        provider.Setup(p => p.GetService(typeof(IOrganizationEntitlements))).Returns(entitlements.Object);
        Mock<IServiceScope> scope = new();
        scope.Setup(s => s.ServiceProvider).Returns(provider.Object);
        Mock<IServiceScopeFactory> scopeFactory = new();
        scopeFactory.Setup(f => f.CreateScope()).Returns(scope.Object);
        Mock<IProjectFileWorkspace> workspace = new();
        Mock<IVideoToolRunner> runner = new();
        TimelineRenderStepExecutor executor = new(
            runner.Object, new Mock<IMediaProbe>().Object, workspace.Object,
            Options.Create(new VideoEditingOptions { ScratchPath = Path.Combine(_work, "scratch") }), scopeFactory.Object, NullLogger<TimelineRenderStepExecutor>.Instance);
        WorkflowStep render = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 1,
            StepType = StepType.TimelineRender,
            TimelineRenderConfigJson = JsonSerializer.Serialize(
                new TimelineRenderStepConfig(timelineId, Preset: TimelineRenderPreset.Master, RegisterProjectFile: false), TimelineRenderStepExecutor.ConfigJsonOptions)
        };
        StepExecutionResult result = await executor.ExecuteAsync(new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), WorkflowDefinitionId = workflowId, ProjectId = ProjectId, OrganizationId = OrgId },
            Step = render,
            AllSteps = [render],
            AccumulatedOutput = string.Empty,
            StepOutputHistory = [],
            CurrentStepIndex = 0,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        });
        return new Rendered(result, runner, workspace, null);
    }

    // Past the guard means the render goes on to resolve the assets (their files are not in this database): a different, later refusal.
    private static void AssertGotPastTheCensorGuard(Rendered run)
    {
        run.Result.Status.Should().Be(StepStatus.Failed);
        run.Result.ErrorDetails.Should().NotStartWith("CENSOR_NOT_CARRIED").And.StartWith("ASSET_UNRESOLVED");
    }

    [Fact]
    public async Task A_run_timeline_that_moves_while_it_is_read_refuses_with_its_own_retryable_code_and_a_still_run_renders()
    {
        string output = CompileOutput();
        Rendered moved = await RunAsync(Film(), output, headMovesWhileRead: true);
        moved.Result.Status.Should().Be(StepStatus.Failed);
        moved.Result.ErrorDetails.Should().StartWith("CENSOR_REVISION_MOVED");
        moved.Result.Retryable.Should().BeTrue("a concurrent commit is transient, unlike CENSOR_NOT_CARRIED");
        Rendered still = await RunAsync(Film(), output);
        (still.Result.ErrorDetails ?? "").Should().NotStartWith("CENSOR_");
    }

    [Fact]
    public async Task A_stored_row_holding_a_run_timeline_document_or_another_rows_document_is_refused()
    {
        RunTimelineCensorGuard.RunTimelineDocumentName.Should().Be("Shadow timeline");
        Rendered refused = await RunStoredAsync(documentName: RunTimelineCensorGuard.RunTimelineDocumentName);
        refused.Result.Status.Should().Be(StepStatus.Failed);
        refused.Result.ErrorDetails.Should().StartWith("CENSOR_NOT_CARRIED");
        // A document whose id is not its row's (here a run's id) is not that row's document either.
        (await RunStoredAsync(documentIdIsAnExecutionId: true)).Result.ErrorDetails.Should().StartWith("CENSOR_NOT_CARRIED");
    }

    [Fact]
    public async Task A_stored_timeline_seeded_from_a_censoring_run_is_rendered_on_its_own_content_because_the_seeders_carried_the_censor()
    {
        // The editor's seeders (the lineage seeder's masked blur, PlainSeedCensorGuard, WithholdCensoredPicture) own censoring for a seeded timeline.
        AssertGotPastTheCensorGuard(await RunStoredAsync(seededFromACensoringRun: true));
    }

    [Fact]
    public async Task A_plain_user_timeline_gets_past_the_guard() => AssertGotPastTheCensorGuard(await RunStoredAsync());

    // ---- a cleared run, through the executor, with the real renderer ----

    [FfmpegFact]
    public async Task A_replayed_run_whose_compile_output_is_only_in_the_stored_results_still_blanks_the_window()
    {
        // The history does not hold the compile (a fork or link); its stored step result does. The head is the uncensored cut: a replay dropped every withhold.
        Rendered run = await RunAsync(Film(), history: null, stored: CompileOutput(), real: true);

        run.Result.Status.Should().Be(StepStatus.Completed, run.Result.ErrorDetails);
        run.Delivered.Should().NotBeNull();
        run.Result.TimelineStorageKey.Should().BeNull("no manifest is seeded from a head that still holds the footage the window blanks");
        JsonNode.Parse(run.Result.Output)!["seedWithheld"]!.GetValue<bool>().Should().BeTrue();
        Near(Pixel(run.Delivered!, 0.5), (255, 0, 0)).Should().BeTrue("before the window the film is the red source");
        Near(Pixel(run.Delivered!, 3.5), (0, 0, 255)).Should().BeTrue("after the window the film is the blue source");
        foreach (double t in new[] { 1.02, 1.5, 2.5, 3.0 + 0.5 / 30 })
        {
            (int r, int g, int b) = Pixel(run.Delivered!, t);
            (r < 60 && g < 60 && b < 60).Should().BeTrue($"the frame at {t} s is inside the window and must be blank, was ({r},{g},{b})");
        }
    }

    private void Ffmpeg(string source, string path) =>
        Run("ffmpeg", ["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", source, "-t", "3", "-pix_fmt", "yuv420p", "-c:v", "libx264", "-g", "15", path]);

    private static (int R, int G, int B) Pixel(string video, double atSec)
    {
        byte[] frame = Run("ffmpeg", ["-hide_banner", "-loglevel", "error", "-i", video, "-vf", $"select=eq(n\\,{(long)Math.Floor(atSec * 30 + 1e-6)})", "-fps_mode", "passthrough",
            "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", "-"]);
        frame.Length.Should().Be(320 * 180 * 3);
        int i = (90 * 320 + 160) * 3;
        return (frame[i], frame[i + 1], frame[i + 2]);
    }

    private static bool Near((int R, int G, int B) actual, (int R, int G, int B) expected) =>
        Math.Abs(actual.R - expected.R) <= 40 && Math.Abs(actual.G - expected.G) <= 40 && Math.Abs(actual.B - expected.B) <= 40;

    private static byte[] Run(string tool, IEnumerable<string> args)
    {
        ProcessStartInfo info = new(tool) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using Process process = Process.Start(info)!;
        using MemoryStream stdout = new();
        Task copy = process.StandardOutput.BaseStream.CopyToAsync(stdout);
        string stderr = process.StandardError.ReadToEnd();
        copy.Wait(60_000);
        process.WaitForExit(60_000);
        process.ExitCode.Should().Be(0, $"{tool} failed: {stderr}");
        return stdout.ToArray();
    }
}

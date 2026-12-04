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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services;
using ReelBolt.WorkflowEngine.Services.Billing;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The normal path, with the real code at every step: the compile's own output members (<c>AddCensorMembers</c>) and its shadow commit (the real
/// <see cref="ShadowTimelineWriter"/> through the real <see cref="RunTimelineService"/> and the real <see cref="TimelineFold"/>, which applies the
/// withholds and splits the clips), then the real <see cref="TimelineRenderStepExecutor"/> over the stored run timeline with the real ffmpeg. The
/// window must be black and the rest the source; the same run after a later cut edit must refuse.
/// </summary>
public sealed class TimelineRenderCensorEndToEndTests : IDisposable
{
    private static readonly Guid ProjectId = Guid.Parse("c8c8c8c8-0000-4000-8000-0000000000c8");
    private static readonly Guid OrgId = Guid.Parse("0b0b0b0b-0000-4000-8000-00000000000b");
    private static readonly Guid RedFile = Guid.Parse("f5f5f5f5-0000-4000-8000-0000000000f5");
    private static readonly Guid BlueFile = Guid.Parse("f6f6f6f6-0000-4000-8000-0000000000f6");

    private readonly string _work = Path.Combine(Path.GetTempPath(), "tr-censor-e2e-" + Guid.NewGuid().ToString("N"));

    public TimelineRenderCensorEndToEndTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>One compile to run: the document's rate, the shots and the spans it keeps, the censored regions and the second source's colour.</summary>
    private sealed record Scenario(
        int FpsNum, int FpsDen, VideoAnalysisShot[] Shots, VideoCompileStepExecutor.ResolvedSpan[] Spans, ResolvedCensorRegion[] Censors, string SecondColor = "blue", bool Numbered = false, int SourceNum = 30, int SourceDen = 1);

    private static Scenario Plain() => new(
        30, 1,
        [new("s1", 0, 2), new("s2", 0, 2, SourceIndex: 1)],
        [new(0, 2, 0, 2, 0, 60, SourceIndex: 0), new(0, 2, 0, 2, 0, 60, SourceIndex: 1)],
        [new("r1", "face", 1.0, 3.0, [], 30, 1, 0.1, 0)]);

    private static VideoAnalysisArtifact Artifact(Scenario s)
    {
        VideoAnalysisMedia media = new(3, s.FpsNum, s.FpsDen, 320, 180, "h264", "aac");
        return new VideoAnalysisArtifact(
            2, media,
            s.Shots,
            [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k0", media, ProjectFileId: RedFile), new VideoAnalysisSourceInfo(1, "k1", media, ProjectFileId: BlueFile)]);
    }

    private sealed record Run(StepExecutionResult Result, string? Delivered, Guid ExecutionId, RunTimelineService Timeline, string CompileJson, Func<string, Task<StepExecutionResult>> RenderWith);

    /// <summary>Compile output members, shadow commit and fold, then a render of the run timeline through the executor (and a way to render again).</summary>
    private async Task<Run> CompileCommitAndRenderAsync(Scenario? scenario = null, (IReadOnlyList<WorkflowStep> Steps, int CompileIndex)? recipe = null)
    {
        Scenario sc = scenario ?? Plain();
        string redPath = Path.Combine(_work, "red.mp4"), bluePath = Path.Combine(_work, "blue.mp4");
        Ffmpeg(sc.Numbered ? Numbered(0, sc.SourceNum, sc.SourceDen) : "color=c=red:s=320x180:r=30", redPath);
        Ffmpeg(sc.Numbered ? Numbered(128, sc.SourceNum, sc.SourceDen) : $"color=c={sc.SecondColor}:s=320x180:r=30", bluePath);

        string dbName = Guid.NewGuid().ToString();
        RunTimelineService? timeline = null;
        Mock<IOrganizationEntitlements> entitlements = new();
        entitlements.Setup(e => e.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<OrganizationEntitlementSet>(new OrganizationEntitlementSet { Tier = "test", MaxOutputHeight = 4320 }));
        ServiceCollection services = new();
        services.AddDbContext<WorkflowEngineDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddSingleton(entitlements.Object);
        services.AddSingleton<IRunTimelineStore>(_ => timeline!);
        ServiceProvider sp = services.BuildServiceProvider();
        IServiceScopeFactory scopes = sp.GetRequiredService<IServiceScopeFactory>();
        ExecutionLeaseService lease = new(scopes, new ConfigurationBuilder().Build(), NullLogger<ExecutionLeaseService>.Instance);

        Guid executionId = Guid.NewGuid(), workflowId = Guid.NewGuid();
        using (IServiceScope scope = sp.CreateScope())
        {
            WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
            db.Projects.Add(new Project { Id = ProjectId });
            db.WorkflowExecutions.Add(new WorkflowExecution { Id = executionId, WorkflowDefinitionId = workflowId, ProjectId = ProjectId, OrganizationId = OrgId, LeaseOwner = lease.InstanceId });
            foreach ((Guid id, string file) in new[] { (RedFile, "red.mp4"), (BlueFile, "blue.mp4") })
            {
                db.ProjectFiles.Add(new ProjectFile
                {
                    Id = id,
                    ProjectId = ProjectId,
                    OriginalFileName = file,
                    StorageKey = ReelBolt.Shared.ProjectFilePath.BuildStorageKey(ProjectId, "userFiles", null, file),
                    MimeType = "video/mp4",
                    SizeBytes = 100
                });
            }

            db.WorkflowDefinitions.Add(new WorkflowDefinition { Id = workflowId, ProjectId = ProjectId, Name = "w", Kind = WorkflowDefinitionKind.TimelineRender, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        // ---- the compile: its resolved spans, its censor region, its own output members ----
        VideoCompileStepExecutor.ResolvedSpan[] spans = sc.Spans;
        OutputTimeline cut = OutputTimeline.Build(spans, VideoCompileStepExecutor.BuildHardCutSeamsForFallback(spans.Length));
        VideoCompileStepConfig config = new(Version: 1, Decision: new ExtractInputRef(ExtractInputSource.Previous), AnalysisStepOrder: 1)
        {
            CensorLabels = ["face"],
            ShadowTimeline = true
        };
        ResolvedCensorRegion[] censors = sc.Censors;
        VideoAnalysisArtifact artifact = Artifact(sc);
        FootageAnchors anchors = FootageAnchors.TryCreate(artifact, null)!;
        foreach ((string windowId, CensorWindow window) in CensorTranslator.Windows(censors))
            anchors.AddSpan(windowId, new AnchorSpan(AnchorDomain.Program, window.StartSec, window.EndSec));

        // With a recipe the compile that runs is that recipe's own step and its render is the step right after it; every other step of the recipe never runs.
        WorkflowStep compileStep = recipe is { } r
            ? r.Steps[r.CompileIndex]
            : new()
            {
                Id = Guid.NewGuid(),
                StepOrder = 1,
                StepType = StepType.VideoCompile,
                VideoCompileConfigJson = """{"version":1,"censorLabels":["face"],"shadowTimeline":true}"""
            };

        // ---- the compile's shadow commit: translators -> real writer -> real fold (withholds and splits) -> stored run timeline ----
        TimelineFold fold = new(new TimelinePrimitives(), anchors);
        timeline = new RunTimelineService(scopes, fold, lease);
        VideoEditDecisionOutput decision = new()
        {
            Keep = [.. sc.Shots.Select(shot => new VideoEditKeepSpan { FromId = shot.Id, ToId = shot.Id })]
        };
        ShadowTimelineOutcome? outcome = await new ShadowTimelineWriter(timeline, NullLogger.Instance, fold, anchors).WriteAsync(
            new ShadowTimelineTarget(executionId, ProjectId, compileStep.Id, Guid.NewGuid()),
            new ShadowTimelineInputs(decision, config, null, null, null, null, null, null, anchors, null, Censors: censors), CancellationToken.None);
        outcome.Should().NotBeNull();
        outcome!.Dropped.Should().BeEmpty("the compile's own commit places every window: " + string.Join(", ", outcome.Dropped.Select(d => $"{d.Id} {d.Reason}")));
        outcome.Refusals.Should().BeEmpty();

        JsonObject compileOutput = [];
        VideoCompileStepExecutor.AddCensorMembers(compileOutput, config, censors, cut, spans, artifact.Media, artifact.Sources);
        compileOutput[RunTimelineCensorGuard.TimelineCompleteMember] = VideoCompileStepExecutor.TimelineWhole(outcome);
        string compileJson = compileOutput.ToJsonString();

        // ---- the render: the real executor over the stored run timeline ----
        async Task<StepExecutionResult> RenderWith(string output)
        {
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
            FfmpegVideoToolRunner runner = new(Options.Create(options), NullLogger<FfmpegVideoToolRunner>.Instance);
            TimelineRenderStepExecutor executor = new(
                runner, new FfprobeMediaProbe(runner, Options.Create(options), NullLogger<FfprobeMediaProbe>.Instance), workspace.Object,
                Options.Create(options), scopes, NullLogger<TimelineRenderStepExecutor>.Instance);
            WorkflowStep render = recipe is { } own
                ? own.Steps[own.CompileIndex + 1]
                : new()
                {
                    Id = Guid.NewGuid(),
                    StepOrder = 2,
                    StepType = StepType.TimelineRender,
                    TimelineRenderConfigJson = JsonSerializer.Serialize(
                        new TimelineRenderStepConfig(Guid.Empty, UseRunTimeline: true, Preset: TimelineRenderPreset.Master, RegisterProjectFile: false), TimelineRenderStepExecutor.ConfigJsonOptions)
                };
            StepExecutionResult result = await executor.ExecuteAsync(new StepExecutionContext
            {
                Execution = new WorkflowExecution { Id = executionId, WorkflowDefinitionId = workflowId, ProjectId = ProjectId, OrganizationId = OrgId },
                Step = render,
                AllSteps = recipe is { } all ? [.. all.Steps] : [compileStep, render],
                AccumulatedOutput = string.Empty,
                StepOutputHistory = [new StepOutputHistoryEntry(compileStep.StepOrder, "compile", output)],
                CurrentStepIndex = recipe is { } at ? at.CompileIndex + 1 : 1,
                IterationCount = 0,
                CorrelationId = "test",
                CancellationToken = CancellationToken.None
            });
            _delivered = delivered;
            return result;
        }

        StepExecutionResult first = await RenderWith(compileJson);
        return new Run(first, _delivered, executionId, timeline, compileJson, RenderWith);
    }

    private string? _delivered;

    [FfmpegFact]
    public async Task A_censored_run_renders_black_in_the_window_and_the_source_elsewhere_and_refuses_after_a_later_cut_edit()
    {
        Run run = await CompileCommitAndRenderAsync();

        run.Result.Status.Should().Be(StepStatus.Completed, run.Result.ErrorDetails);
        run.Delivered.Should().NotBeNull();
        Near(Pixel(run.Delivered!, 0.5), (255, 0, 0)).Should().BeTrue("before the window the film is the red source");
        Near(Pixel(run.Delivered!, 3.5), (0, 0, 255)).Should().BeTrue("after the window the film is the blue source");
        foreach (double t in new[] { 1.02, 1.5, 2.0, 2.5, 3.0 + 0.5 / 30 })
        {
            (int r, int g, int b) = Pixel(run.Delivered!, t);
            (r < 60 && g < 60 && b < 60).Should().BeTrue($"the frame at {t} s is inside the window and must be black, was ({r},{g},{b})");
        }

        // A later cut edit: another batch lays more footage into the cut (a KeepSpans by a step that is not the compile).
        Guid laterAuthor = Guid.NewGuid(); // the store refuses a batch whose actions name another step than the one it is keyed to
        TimelineAction later = new(TimelineActionKind.KeepSpans, TimelineLane.Cut, ["s1", "s1"], new Dictionary<string, string>(), "", "", "agent", laterAuthor);
        RunTimelineHead head = (await run.Timeline.GetHeadAsync(run.ExecutionId, default))!;
        TimelineCommitResult commit = await run.Timeline.CommitAsync(
            new TimelineCommitRequest(run.ExecutionId, laterAuthor, null, null, null, null, null, TimelineBatchMode.Amend, head.Revision, [later]), default);
        commit.Ok.Should().BeTrue("the later edit is a real commit on the real timeline");
        commit.Applied.Should().NotBeEmpty();

        StepExecutionResult refused = await run.RenderWith(run.CompileJson);
        refused.Status.Should().Be(StepStatus.Failed);
        refused.ErrorDetails.Should().StartWith("CENSOR_NOT_CARRIED");
        refused.Retryable.Should().BeFalse();
    }

    /// <summary>
    /// A recipe whose branches each end in a film (languages) as the new engine runs it: three compiles and three renders, each compile asking to censor.
    /// Only the branch taken runs, so the other two compiles have no output, and the render directly after the one that ran must still deliver its film.
    /// </summary>
    [FfmpegTheory]
    [InlineData("Burn in the subtitles")]
    [InlineData("Burn in the translated subtitles")]
    [InlineData("Compile the dubbed video")]
    public async Task Each_languages_branch_renders_its_own_film_while_the_compiles_of_the_other_branches_never_ran(string compileLabel)
    {
        List<WorkflowStep> steps = RecipeSteps.Of(ReelBolt.Shared.Workflows.Apps.VideoAppTemplates.LanguagesKey);
        ReelBolt.Shared.Workflows.Apps.NewEngine.Apply(
            ReelBolt.Shared.Workflows.Apps.NewEngine.Assess(ReelBolt.Shared.Workflows.Apps.VideoAppTemplates.LanguagesKey, steps), steps, Guid.NewGuid()).Should().BeTrue();
        foreach (WorkflowStep compile in steps.Where(x => x.StepType == StepType.VideoCompile))
        {
            JsonObject json = JsonNode.Parse(compile.VideoCompileConfigJson!)!.AsObject();
            json["censorLabels"] = new JsonArray("face");
            compile.VideoCompileConfigJson = json.ToJsonString();
        }

        // The harness has no project-file registry: the renders keep their shipped settings except that they register no file and keep the source size.
        foreach (WorkflowStep render in steps.Where(x => x.StepType == StepType.TimelineRender))
        {
            JsonObject json = JsonNode.Parse(render.TimelineRenderConfigJson!)!.AsObject();
            json["registerProjectFile"] = false;
            json["preset"] = "Master"; // the source size, so the pixel reads below line up
            render.TimelineRenderConfigJson = json.ToJsonString();
        }

        int index = steps.FindIndex(x => x.Label == compileLabel);
        steps[index + 1].StepType.Should().Be(StepType.TimelineRender, "the render of this branch's compile is the step right after it");
        steps.Count(x => x.StepType == StepType.VideoCompile).Should().Be(3);

        Run run = await CompileCommitAndRenderAsync(recipe: (steps, index));

        run.Result.Status.Should().Be(StepStatus.Completed, run.Result.ErrorDetails);
        run.Delivered.Should().NotBeNull($"the {compileLabel} branch delivers its film");
        Near(Pixel(run.Delivered!, 0.5), (255, 0, 0)).Should().BeTrue("before the window the film is the red source");
        Near(Pixel(run.Delivered!, 3.5), (0, 0, 255)).Should().BeTrue("after the window the film is the blue source");
        (int r, int g, int b) = Pixel(run.Delivered!, 2.0);
        (r < 60 && g < 60 && b < 60).Should().BeTrue($"the censored window is black, was ({r},{g},{b})");
    }

    [FfmpegFact]
    public async Task A_compile_that_ran_with_an_open_setting_is_refused_before_any_frame_by_name()
    {
        string key = ReelBolt.Shared.Workflows.Apps.VideoAppTemplates.LanguagesKey;
        List<WorkflowStep> steps = RecipeSteps.Of(key);
        ReelBolt.Shared.Workflows.Apps.NewEngine.Apply(ReelBolt.Shared.Workflows.Apps.NewEngine.Assess(key, steps), steps, Guid.NewGuid()).Should().BeTrue();
        foreach (WorkflowStep compile in steps.Where(x => x.StepType == StepType.VideoCompile))
        {
            JsonObject json = JsonNode.Parse(compile.VideoCompileConfigJson!)!.AsObject();
            json["censorLabels"] = new JsonArray("face");
            json["audioCodec"] = "opus";
            compile.VideoCompileConfigJson = json.ToJsonString();
        }

        foreach (WorkflowStep render in steps.Where(x => x.StepType == StepType.TimelineRender))
        {
            JsonObject json = JsonNode.Parse(render.TimelineRenderConfigJson!)!.AsObject();
            json["registerProjectFile"] = false;
            json["preset"] = "Master";
            render.TimelineRenderConfigJson = json.ToJsonString();
        }

        int index = steps.FindIndex(x => x.Label == "Burn in the subtitles");

        Run run = await CompileCommitAndRenderAsync(recipe: (steps, index));

        run.Result.Status.Should().Be(StepStatus.Failed);
        run.Result.ErrorDetails.Should().StartWith(ReelBolt.Shared.Workflows.Apps.NewEngine.OffCode);
        run.Result.ErrorDetails.Should().Contain(VideoCompileParityInventory.LabelOf("AudioCodec"));
        run.Result.Retryable.Should().BeFalse();
        run.Delivered.Should().BeNull("no frame was rendered");
    }

    /// <summary>
    /// Five kept spans over two files (several seams), a region in span <paramref name="host"/>, a document rate and a constant speed. The compile's program
    /// seconds are exact; the head's record times are a running sum of per-span roundings on the document grid, so they drift off them.
    /// </summary>
    private static (Scenario Scenario, int Host, double SourceLo, double SourceHi) Drift(int fpsNum, int fpsDen, double speed, int host)
    {
        (int Source, double From, double To)[] plan = [(0, 0.0, 0.73), (1, 0.0, 0.61), (0, 0.9, 1.73), (1, 0.7, 1.37), (0, 2.0, 2.9)];
        VideoAnalysisShot[] shots = [.. plan.Select((x, i) => new VideoAnalysisShot($"s{i + 1}", x.From, x.To, SourceIndex: x.Source))];
        VideoCompileStepExecutor.ResolvedSpan[] spans =
            [.. plan.Select(x => new VideoCompileStepExecutor.ResolvedSpan(x.From, x.To, x.From, x.To, 0, 0, SourceIndex: x.Source, Speed: speed))];
        double programStart = plan.Take(host).Sum(x => (x.To - x.From) / speed);
        // The region sits 0.1 to 0.5 s (source time) into the host span; the stored window is that, widened to whole frames of the 30 fps source.
        double start = programStart + 0.1 / speed, end = programStart + 0.5 / speed;
        CensorWindow widened = RunTimelineCensorGuard.Widen(plan[host].Source, start, end, 30, 1);
        double lo = plan[host].From + (widened.StartSec - programStart) * speed, hi = plan[host].From + (widened.EndSec - programStart) * speed;
        return (new Scenario(fpsNum, fpsDen, shots, spans, [new("r1", "face", start, end, [], 30, 1, 0.1, plan[host].Source)], "yellow"), host, lo, hi);
    }

    [FfmpegTheory]
    [InlineData(30000, 1001, 1.0, 4)]
    [InlineData(30, 1, 0.5, 2)]
    [InlineData(30, 1, 1.25, 4)]
    public async Task The_blank_follows_the_censored_source_frames_wherever_the_head_plays_them(int fpsNum, int fpsDen, double speed, int host)
    {
        (Scenario sc, _, double lo, double hi) = Drift(fpsNum, fpsDen, speed, host);
        Run run = await CompileCommitAndRenderAsync(sc);
        run.Result.Status.Should().Be(StepStatus.Completed, run.Result.ErrorDetails);
        run.Delivered.Should().NotBeNull();

        RunTimelineHead head = (await run.Timeline.GetHeadAsync(run.ExecutionId, default))!;
        EditTimeline document = JsonSerializer.Deserialize<EditTimeline>(head.DocumentJson, EditTimelineJson.Options)!;
        double fps = fpsNum / (double)fpsDen;
        long programFrames = document.Tracks.Where(t => t.Kind == TrackKind.Video).SelectMany(t => t.Items).Max(i => i.RecordOut);

        // The oracle: a document frame k of the red file shows source time [k/fps, (k+1)/fps); it is censored when that overlaps the censored source stretch.
        HashSet<long> expected = [];
        foreach (MediaClip clip in document.Tracks.Where(t => t.Kind == TrackKind.Video).SelectMany(t => t.Items).OfType<MediaClip>().Where(c => c.AssetRef.ProjectFileId == RedFile))
        {
            for (long f = clip.RecordIn; f < clip.RecordOut; f++)
            {
                double k = clip.SourceIn + (f - clip.RecordIn) * clip.PlaybackRate;
                if (k + 1 > lo * fps + 1e-6 && k < hi * fps - 1e-6)
                    expected.Add(f);
            }
        }

        expected.Should().NotBeEmpty();
        // The head's own withhold is display only and sits at the compile's program seconds, so it leaves a hole (no picture, black) that can drift off the
        // footage. A hole is allowed to be black; a censored source frame must be black wherever it plays.
        MediaClip[] picture = [.. document.Tracks.Where(t => t.Kind == TrackKind.Video).SelectMany(t => t.Items).OfType<MediaClip>()];
        HashSet<long> holes = [.. Enumerable.Range(0, (int)programFrames).Select(f => (long)f).Where(f => !picture.Any(c => c.RecordIn <= f && f < c.RecordOut))];
        byte[] gray = Exec("ffmpeg", ["-hide_banner", "-loglevel", "error", "-i", run.Delivered!, "-vf", "scale=1:1,format=gray", "-f", "rawvideo", "-"]);
        gray.Length.Should().BeGreaterThanOrEqualTo((int)programFrames);
        long first = expected.Min(), last = expected.Max();
        for (long f = 0; f < programFrames; f++)
        {
            bool black = gray[f] < 40;
            black.Should().Be(expected.Contains(f) || holes.Contains(f),
                $"frame {f} (censored frames are {first}..{last}; first and last must be black, the frames just outside must not, holes are {string.Join(',', holes.Take(8))}): luma {gray[f]}");
        }
    }

    /// <summary>A source whose every frame states its own number: eight blocks across, bit i of (frame + offset) is bright (on) or dim (off).</summary>
    private static string Numbered(int offset, int num, int den) =>
        $"color=c=gray:s=320x180:r={num}/{den},format=yuv420p,geq=lum='64+171*mod(floor((N+{offset})/pow(2,floor(X/40))),2)':cb=128:cr=128";

    /// <summary>Which source frame a delivered frame shows: null when it is black, else (file 0 or 1, frame number within it).</summary>
    private static (int File, int Frame)? Identity(byte[] gray, int f)
    {
        int row = f * 320 * 180 + 90 * 320, value = 0;
        bool dark = true;
        for (int i = 0; i < 8; i++)
        {
            byte b = gray[row + 20 + 40 * i];
            if (b > 150) value |= 1 << i;
            if (b >= 40) dark = false;
        }

        return dark ? null : (value >= 128 ? 1 : 0, value & 127);
    }

    [FfmpegTheory]
    [InlineData(30, 1, 30, 1)]
    [InlineData(30000, 1001, 30, 1)] // 29.97 document over 30 fps files
    [InlineData(30, 1, 30000, 1001)] // 30 fps document over 29.97 fps files
    [InlineData(30, 1, 25, 1)] // 30 fps document over 25 fps files
    public async Task Every_black_frame_is_a_censored_source_frame_and_every_censored_source_frame_is_black_across_a_seam(int fpsNum, int fpsDen, int srcNum, int srcDen)
    {
        // Three spans over two numbered files; the region (0.8 to 1.1 s of program) crosses the seam between span 1 (file 0, 0..0.9 s) and span 2 (file 1, 0.5..1.3 s).
        (int Source, double From, double To)[] plan = [(0, 0.0, 0.9), (1, 0.5, 1.3), (0, 1.5, 2.4)];
        Scenario sc = new(
            fpsNum, fpsDen,
            [.. plan.Select((x, i) => new VideoAnalysisShot($"s{i + 1}", x.From, x.To, SourceIndex: x.Source))],
            [.. plan.Select(x => new VideoCompileStepExecutor.ResolvedSpan(x.From, x.To, x.From, x.To, 0, 0, SourceIndex: x.Source))],
            [new("r1", "face", 0.8, 1.1, [], srcNum, srcDen, 0.1, 0)], Numbered: true, SourceNum: srcNum, SourceDen: srcDen);
        double srcFps = srcNum / (double)srcDen;
        Run run = await CompileCommitAndRenderAsync(sc);
        run.Result.Status.Should().Be(StepStatus.Completed, run.Result.ErrorDetails);

        // The censored source stretch of each file, exact seconds: the stored window (widened on the 30 fps source grid) through the placements.
        CensorWindow widened = RunTimelineCensorGuard.Widen(0, 0.8, 1.1, srcNum, srcDen);
        double[] lo = [0.0 + (widened.StartSec - 0.0), 0.5 + 0.0], hi = [0.9, 0.5 + (widened.EndSec - 0.9)];
        bool Censored(int file, int frame) => (frame + 1) / srcFps > lo[file] + 1e-6 && frame / srcFps < hi[file] - 1e-6;

        RunTimelineHead head = (await run.Timeline.GetHeadAsync(run.ExecutionId, default))!;
        EditTimeline document = JsonSerializer.Deserialize<EditTimeline>(head.DocumentJson, EditTimelineJson.Options)!;
        double fps = fpsNum / (double)fpsDen;
        MediaClip[] picture = [.. document.Tracks.Where(t => t.Kind == TrackKind.Video).SelectMany(t => t.Items).OfType<MediaClip>()];
        long programFrames = picture.Max(c => c.RecordOut);
        byte[] gray = Exec("ffmpeg", ["-hide_banner", "-loglevel", "error", "-i", run.Delivered!, "-vf", "format=gray", "-f", "rawvideo", "-"]);

        int blackFrames = 0, shown = 0;
        for (int f = 0; f < programFrames; f++)
        {
            MediaClip? clip = picture.FirstOrDefault(c => c.RecordIn <= f && f < c.RecordOut);
            (int File, int Frame)? seen = Identity(gray, f);
            if (seen is { } s)
            {
                shown++;
                Censored(s.File, s.Frame).Should().BeFalse($"program frame {f} shows source frame {s.Frame} of file {s.File}, which is censored: it must be black");
                continue;
            }

            blackFrames++;
            if (clip is null)
                continue; // a hole in the head (its display-only withhold): no picture plays there
            int file = clip.AssetRef.ProjectFileId == RedFile ? 0 : 1;
            int frame = (int)Math.Round((clip.SourceIn + (f - clip.RecordIn)) / fps * srcFps);
            // On the 30 fps grid a black frame is exactly a censored source frame. Off it (29.97 over 30 fps files) a document frame straddles two source
            // frames and the blank covers every frame it touches, so a black frame may sit one source frame beside a censored one (never further).
            int slack = fpsNum == srcNum && fpsDen == srcDen ? 0 : 1;
            Enumerable.Range(frame - slack, 2 * slack + 1).Any(m => Censored(file, m)).Should().BeTrue(
                $"program frame {f} is black but would have shown source frame {frame} of file {file}, which is not censored");
        }

        blackFrames.Should().BeGreaterThan(5, "the window is seen");
        shown.Should().BeGreaterThan(20);
        // The window really crosses the seam: both files lose frames.
        Enumerable.Range(0, (int)programFrames).Count(f => Identity(gray, f) is null).Should().BeGreaterThan(8);
    }

    private void Ffmpeg(string source, string path) =>
        Exec("ffmpeg", ["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", source, "-t", "3", "-pix_fmt", "yuv420p", "-c:v", "libx264", "-g", "15", path]);

    private static (int R, int G, int B) Pixel(string video, double atSec)
    {
        byte[] frame = Exec("ffmpeg", ["-hide_banner", "-loglevel", "error", "-i", video, "-vf", $"select=eq(n\\,{(long)Math.Floor(atSec * 30 + 1e-6)})", "-fps_mode", "passthrough",
            "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", "-"]);
        frame.Length.Should().Be(320 * 180 * 3);
        int i = (90 * 320 + 160) * 3;
        return (frame[i], frame[i + 1], frame[i + 2]);
    }

    private static bool Near((int R, int G, int B) actual, (int R, int G, int B) expected) =>
        Math.Abs(actual.R - expected.R) <= 40 && Math.Abs(actual.G - expected.G) <= 40 && Math.Abs(actual.B - expected.B) <= 40;

    private static byte[] Exec(string tool, IEnumerable<string> args)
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

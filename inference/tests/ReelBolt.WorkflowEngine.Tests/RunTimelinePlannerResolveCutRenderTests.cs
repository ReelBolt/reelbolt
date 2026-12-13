#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Tests.Video.Parity;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    private static readonly Guid ResolveCutMusic = Guid.Parse("aaaaaaaa-0000-4000-8000-0000000000d1");

    private static VideoAnalysisArtifact ResolveCutArtifact() =>
        MultiSourceArtifact([("s0", 0.0, 1.0), ("s1", 1.0, 2.0), ("s2", 2.0, 3.0), ("s3", 3.0, 4.0)], 4);

    private static VideoAnalysisArtifact ResolveCutMusicArtifact() => ResolveCutArtifact() with
    {
        Music = new VideoAnalysisMusicTrack(ResolveCutMusic, "music.wav", new VideoAnalysisMusicBeat(86, 0.7, 2.8, 0, 0, 10, null, null, 1, "medium"))
    };

    private static VideoAnalysisArtifact ResolveCutEventArtifact() => ResolveCutArtifact() with
    {
        OfferedEventIds = ["e1"],
        Events = [new VideoAnalysisRenderEvent("e1", "cut", "cut", 45, 1.5, SourceIndex: 0)]
    };

    private static string ResolveCutDecision(bool seam) => JsonSerializer.Serialize(new
    {
        keep = new object[]
        {
            new { fromId = "s0", toId = "s0", reason = "a" },
            seam
                ? new { fromId = "s2", toId = "s2", reason = "b", transition = "Fade", transitionSpeed = "Normal" }
                : new { fromId = "s2", toId = "s2", reason = "b" }
        },
        order = "source",
        editRationale = "parity",
        suggestedTitle = "Parity"
    });

    private const string ResolveCutManyKeeps = """{"keep":[{"fromId":"s0","toId":"s0"},{"fromId":"s2","toId":"s3"}],"order":"source","editRationale":"parity","suggestedTitle":"Parity"}""";

    private static RunTimelineStepConfig ResolveCutConfig(RunTimelineStepConfig c) =>
        c with { PrePaddingMs = 0, PostPaddingMs = 0, TransitionPolicy = VideoTransitionPolicy.Editor };

    private static async Task<PlanToRenderRun> ResolveCutPlanAsync(
        VideoAnalysisArtifact artifact, string decision, Func<RunTimelineStepConfig, RunTimelineStepConfig>? configure = null,
        bool withResolveStep = false, Func<string, string>? realSource = null, string? keepFilmAs = null)
    {
        StepExecutionContext context = CreateContext(artifact, decision, out Mock<IProjectFileWorkspace> workspace, c => (configure ?? (x => x))(ResolveCutConfig(c)));
        if (artifact.Music is { } music)
        {
            workspace.Setup(w => w.ListFilesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([
                new ProjectWorkspaceFile(music.ProjectFileId, context.Execution.ProjectId, "music.wav", null, "userFiles",
                    $"projects/{context.Execution.ProjectId:D}/userFiles/{music.ProjectFileId:N}.wav", "audio/wav", 1024, DateTime.UtcNow, null)]);
            workspace.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.Is<string>(k => k.Contains(music.ProjectFileId.ToString("N"))), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((Guid _, string _, string dest, CancellationToken _) =>
                {
                    File.WriteAllBytes(dest, [0x00, 0x01, 0x02]);
                    return Task.CompletedTask;
                });
        }

        if (withResolveStep)
            context.AllSteps.Add(new WorkflowStep { Id = Guid.NewGuid(), StepOrder = 2, StepType = StepType.ResolveRunTimeline });
        using PlanToRenderHarness harness = new()
        {
            RealSource = realSource,
            ArgvProbe = new(4, 30, 1, MultiSourceFilmMedia.Width, MultiSourceFilmMedia.Height, "h264", "aac", 48000)
        };
        PlanToRenderRun run = await harness.RunAsync(artifact, context, workspace, scopes =>
        {
            RunTimelinePlanner planner = CreateExecutor(workspace, scopeFactory: scopes, configureToolRunner: AnswerWithTheRealFilterList);
            RunTimelinePlanner.ResetXfadeAvailabilityCacheForTests();
            return planner;
        });
        if (keepFilmAs is not null && run.Delivered is not null) File.Copy(run.Delivered, keepFilmAs, overwrite: true);
        return run;
    }

    private sealed record ResolveCutResolved(StepExecutionResult Result, IReadOnlyList<AnchorResolvedSpan> Spans, IReadOnlyList<TimelineAction> Actions);

    private static async Task<ResolveCutResolved> ResolveCutResolveAsync(
        string decision, VideoAnalysisArtifact artifact, Func<RunTimelineStepConfig, RunTimelineStepConfig>? configure = null)
    {
        JsonSerializerOptions json = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
        Mock<IProjectFileWorkspace> workspace = new();
        workspace.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, long, CancellationToken>((_, _, dest, _, _) =>
            {
                File.WriteAllText(dest, JsonSerializer.Serialize(artifact, json));
                return Task.CompletedTask;
            });

        List<TimelineAction> actions = [];
        Mock<IRunTimelineWriter> writer = new();
        writer.Setup(w => w.EnsureAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, CancellationToken>((execution, seed, _) => Task.FromResult<RunTimelineHead?>(new RunTimelineHead(execution, Guid.Empty, 0, 1, seed)));
        writer.Setup(w => w.CommitAsync(It.IsAny<TimelineCommitRequest>(), It.IsAny<CancellationToken>()))
            .Returns<TimelineCommitRequest, CancellationToken>((request, _) =>
            {
                actions.AddRange(request.Actions);
                return Task.FromResult(new TimelineCommitResult(true, TimelineItemKeys.KeysFor(request.Actions), [], 1));
            });
        Mock<IServiceProvider> provider = new();
        provider.Setup(p => p.GetService(typeof(IRunTimelineWriter))).Returns(writer.Object);
        Mock<IServiceScope> scope = new();
        scope.Setup(s => s.ServiceProvider).Returns(provider.Object);
        Mock<IServiceScopeFactory> factory = new();
        factory.Setup(f => f.CreateScope()).Returns(scope.Object);

        RunTimelineStepConfig config = (configure ?? (x => x))(ResolveCutConfig(new RunTimelineStepConfig(1, new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2), 1)));
        WorkflowStep step = new() { Id = Guid.NewGuid(), StepOrder = 3, StepType = StepType.ResolveRunTimeline, PlanConfigJson = JsonSerializer.Serialize(config, json) };
        StepExecutionContext context = new()
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = Guid.NewGuid() },
            Step = step,
            AllSteps = [step],
            AccumulatedOutput = decision,
            StepOutputHistory =
            [
                new StepOutputHistoryEntry(1, "Analyze", "{}", OutputStorageKey: null, ArtifactStorageKey: AnalysisKey),
                new StepOutputHistoryEntry(2, "StoryEditor", decision)
            ],
            CurrentStepIndex = 2,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };
        StepExecutionResult result = await new ResolveRunTimelineStepExecutor(workspace.Object, factory.Object, NullLogger<ResolveRunTimelineStepExecutor>.Instance).ExecuteAsync(context);
        return new ResolveCutResolved(result, RunTimelineResolvedSpans.Read(result.Output) ?? [], actions);
    }

    private static IEnumerable<(string Id, string Kind, int Source, double Start, double End, string Origins)> ResolveCutShape(IEnumerable<AnchorResolvedSpan> spans) =>
        spans.Select(s => (s.Id, s.Kind, s.SourceIndex, s.SourceStartSec, s.SourceEndSec, string.Join(",", s.OriginIds)));

    private static IReadOnlyList<AnchorResolvedSpan> ResolveCutPlanned(PlanToRenderRun run)
    {
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + " " + run.Diagnostics);
        return RunTimelineResolvedSpans.Read(run.Plan.Output) ?? [];
    }

    private static FootageAnchors ResolveCutAnchors(IReadOnlyList<AnchorResolvedSpan>? spans, string planOutput)
    {
        FootageAnchors anchors = new(ResolveCutArtifact());
        if (spans is not null) anchors.SetResolvedSpans(spans);
        if (RunTimelineProgramPlan.Read(planOutput) is { } plan) anchors.SetProgramPlan(plan);
        return anchors;
    }

    private static TimelineFoldResult ResolveCutFold(EditTimeline committed, FootageAnchors anchors, params IReadOnlyList<TimelineAction>[] batches)
    {
        EditTimeline seed = committed with { Tracks = [.. committed.Tracks.Select(t => t with { Items = [] })] };
        TimelineBatch[] folded = [.. batches.Select((actions, i) => new TimelineBatch(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, null, null, null, null,
            TimelineBatchMode.Replace, i, i + 1, 1, i, actions))];
        return new TimelineFold(new TimelinePrimitives(), anchors).Fold(seed, folded);
    }

    private static IReadOnlyList<string> ResolveCutFilmShape(EditTimeline document)
    {
        List<string> shape = [];
        foreach (Track track in document.Tracks.OrderBy(t => t.Kind))
        {
            foreach (MediaClip clip in track.Items.OfType<MediaClip>().OrderBy(c => c.RecordIn))
                shape.Add($"{track.Kind}:clip:{clip.RecordIn}-{clip.RecordOut}:src{clip.SourceIn}:{clip.AssetRef.Kind}:{clip.AssetRef.ProjectFileId}");
            foreach (Transition transition in track.Items.OfType<Transition>().OrderBy(t => t.RecordIn))
                shape.Add($"{track.Kind}:transition:{transition.TransitionType}:{transition.RecordIn}-{transition.RecordOut}");
        }

        return shape;
    }

    [FfmpegToolsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Plan_to_render_the_resolver_cut_matches_the_plans_resolved_spans_on_the_same_input(bool seam)
    {
        // Given one decision, with or without a seam
        string decision = ResolveCutDecision(seam);

        // When the plan runs and the resolver runs
        IReadOnlyList<AnchorResolvedSpan> planned = ResolveCutPlanned(await ResolveCutPlanAsync(ResolveCutArtifact(), decision));
        ResolveCutResolved resolve = await ResolveCutResolveAsync(decision, ResolveCutArtifact());

        // Then both hold the same spans
        resolve.Result.Status.Should().Be(StepStatus.Completed, resolve.Result.ErrorDetails ?? resolve.Result.Output);
        ResolveCutShape(resolve.Spans).Should().Equal(ResolveCutShape(planned), "same ids, source ranges, lengths and origins as the plan");
    }

    [FfmpegToolsTheory]
    [InlineData(VideoBeatSync.Beat)]
    [InlineData(VideoBeatSync.Bar)]
    public async Task Plan_to_render_a_beat_synced_resolver_cut_matches_the_plans_kept_spans(VideoBeatSync mode)
    {
        // Given a beat-synced cut over a music track
        Func<RunTimelineStepConfig, RunTimelineStepConfig> configure = c => c with { BeatSync = mode, EnableMusic = true, MusicTrackProjectFileId = ResolveCutMusic, SnapCutsToSpeech = false };

        // When the plan and the resolver run
        IReadOnlyList<AnchorResolvedSpan> planned = ResolveCutPlanned(await ResolveCutPlanAsync(ResolveCutMusicArtifact(), ResolveCutManyKeeps, configure));
        ResolveCutResolved resolve = await ResolveCutResolveAsync(ResolveCutManyKeeps, ResolveCutMusicArtifact(), configure);
        ResolveCutResolved unsynced = await ResolveCutResolveAsync(ResolveCutManyKeeps, ResolveCutMusicArtifact(), c => c with { SnapCutsToSpeech = false });

        // Then the synced spans are the plan's and differ from unsynced
        resolve.Result.Status.Should().Be(StepStatus.Completed, resolve.Result.ErrorDetails ?? resolve.Result.Output);
        ResolveCutShape(resolve.Spans).Should().Equal(ResolveCutShape(planned), "the beat-synced spans are the plan's own");
        ResolveCutShape(resolve.Spans).Should().NotEqual(ResolveCutShape(unsynced.Spans), "the beat sync moved the cuts");
    }

    [FfmpegToolsFact]
    public async Task Plan_to_render_a_dynamic_resolver_cut_matches_the_plans_kept_spans()
    {
        // Given a dynamic edit over a music track
        Func<RunTimelineStepConfig, RunTimelineStepConfig> configure = c => c with
        {
            Dynamics = new VideoDynamicsConfig(true),
            EnableMusic = true,
            MusicTrackProjectFileId = ResolveCutMusic,
            SnapCutsToSpeech = false,
            TargetDurationSec = 3
        };

        // When the plan and the resolver run
        IReadOnlyList<AnchorResolvedSpan> planned = ResolveCutPlanned(await ResolveCutPlanAsync(ResolveCutMusicArtifact(), ResolveCutManyKeeps, configure));
        ResolveCutResolved resolve = await ResolveCutResolveAsync(ResolveCutManyKeeps, ResolveCutMusicArtifact(), configure);

        // Then spans, speeds, flashes and whips agree
        resolve.Result.Status.Should().Be(StepStatus.Completed, resolve.Result.ErrorDetails ?? resolve.Result.Output);
        ResolveCutShape(resolve.Spans).Should().Equal(ResolveCutShape(planned), "the dynamic edit's spans are the plan's own");
        resolve.Spans.Select(s => (s.Speed, s.Flashes?.Count ?? 0, s.Whips?.Count ?? 0)).Should().Equal(planned.Select(s => (s.Speed, s.Flashes?.Count ?? 0, s.Whips?.Count ?? 0)));
    }

    [Fact]
    public async Task Plan_to_render_a_resolver_cut_on_an_event_resolves_through_the_event_lookup()
    {
        // Given a keep that ends on an event
        string decision = """{"keep":[{"fromId":"s0","toId":"e1"}],"order":"source","editRationale":"cut on the hit","suggestedTitle":"Event cut"}""";

        // When the resolver runs with cuts on events
        ResolveCutResolved resolve = await ResolveCutResolveAsync(decision, ResolveCutEventArtifact(), c => c with { CutOnEvents = true });

        // Then the span ends on the event's frame
        resolve.Result.Status.Should().Be(StepStatus.Completed, resolve.Result.ErrorDetails ?? resolve.Result.Output);
        AnchorResolvedSpan span = resolve.Spans.Should().ContainSingle().Subject;
        span.SourceStartSec.Should().Be(0);
        span.SourceEndSec.Should().Be(1.5, "the event at frame 45 snaps the end of the span to its own whole frame");
    }

    [Fact]
    public async Task Plan_to_render_a_resolver_cut_on_an_event_inside_speech_moves_to_the_silence_gap()
    {
        // Given an event inside a spoken word next to a gap
        VideoAnalysisArtifact artifact = ResolveCutEventArtifact() with
        {
            Segments = [new VideoAnalysisSegment("t1", null, 1.4, 1.7, "spoken")],
            SilenceSpans = [new VideoAnalysisSilenceSpan("g1", 1.52, 1.60)]
        };
        string decision = """{"keep":[{"fromId":"s0","toId":"e1"}],"order":"source","editRationale":"cut on the hit","suggestedTitle":"Event cut"}""";

        // When the resolver runs
        ResolveCutResolved resolve = await ResolveCutResolveAsync(decision, artifact, c => c with { CutOnEvents = true, SnapCutsToSpeech = false });

        // Then the cut lands in the gap
        resolve.Result.Status.Should().Be(StepStatus.Completed, resolve.Result.ErrorDetails ?? resolve.Result.Output);
        AnchorResolvedSpan span = resolve.Spans.Should().ContainSingle().Subject;
        span.SourceEndSec.Should().NotBeApproximately(1.5, 1e-6, "the cut does not land inside the spoken word");
        span.SourceEndSec.Should().BeInRange(1.52, 1.60, "it moves to the middle of the nearest silence gap");
    }

    [FfmpegToolsFact]
    public async Task Plan_to_render_the_resolvers_batch_first_and_the_plans_suffix_second_fold_to_the_plans_film()
    {
        // Given a full plan, a suffix-only plan and the resolver
        string decision = ResolveCutDecision(seam: true);
        PlanToRenderRun full = await ResolveCutPlanAsync(ResolveCutArtifact(), decision);
        ResolveCutPlanned(full);
        PlanToRenderRun suffix = await ResolveCutPlanAsync(ResolveCutArtifact(), decision, withResolveStep: true);
        ResolveCutResolved resolve = await ResolveCutResolveAsync(decision, ResolveCutArtifact());

        // When both orders are folded
        suffix.CommittedActions.Should().NotContain(a => a.Kind == TimelineActionKind.KeepSpans, "the plan does not own the cut when a resolver is in the run");
        suffix.CommittedActions.Should().NotBeEmpty("the plan keeps writing its suffix");
        FootageAnchors anchors = ResolveCutAnchors(resolve.Spans, full.Plan.Output);
        TimelineFoldResult oneWriter = ResolveCutFold(full.Document!, anchors, full.CommittedActions);
        TimelineFoldResult twoWriters = ResolveCutFold(full.Document!, anchors, resolve.Actions, suffix.CommittedActions);

        // Then the film shapes agree with the committed head
        oneWriter.Dropped.Should().BeEmpty();
        twoWriters.Dropped.Should().BeEmpty();
        ResolveCutFilmShape(twoWriters.Document).Should().Equal(ResolveCutFilmShape(oneWriter.Document), "cut first, suffix second is the single writer's order");
        ResolveCutFilmShape(oneWriter.Document).Should().Equal(ResolveCutFilmShape(full.Document!), "the refold is the head the render played");
    }

    [FfmpegToolsFact]
    public async Task Plan_to_render_dropping_resolvedSpans_from_the_resolver_leaves_the_cut_unplaceable()
    {
        // Given the resolver's cut and the plan's program plan
        string decision = ResolveCutDecision(seam: true);
        PlanToRenderRun full = await ResolveCutPlanAsync(ResolveCutArtifact(), decision);
        ResolveCutPlanned(full);
        ResolveCutResolved resolve = await ResolveCutResolveAsync(decision, ResolveCutArtifact());

        // When the cut is folded without the spans
        TimelineFoldResult mutant = ResolveCutFold(full.Document!, ResolveCutAnchors(null, full.Plan.Output), resolve.Actions);

        // Then every cut action is dropped as cut away
        mutant.Dropped.Should().NotBeEmpty("the cut is laid from the resolved spans the resolver did not hand over");
        mutant.Dropped.Select(d => d.Reason).Should().OnlyContain(r => r == TimelineDropReason.AnchorCutAway);
    }

    [X264Fact]
    public async Task Plan_to_render_the_two_writers_film_is_the_rendered_plans_film_with_real_ffmpeg()
    {
        // Given a four-block source and a plan with a seam
        using MultiSourceFilmMedia.Work work = new();
        string source = MultiSourceFilmMedia.BlockFilm(work.File("source.mp4"), 4, 1.0);
        string decision = ResolveCutDecision(seam: true);
        string planFilm = work.File("plan.mp4");
        PlanToRenderRun full = await ResolveCutPlanAsync(ResolveCutArtifact(), decision, realSource: _ => source, keepFilmAs: planFilm);
        ResolveCutPlanned(full);
        File.Exists(planFilm).Should().BeTrue(full.Render?.ErrorDetails ?? full.Render?.Output);
        PlanToRenderRun suffix = await ResolveCutPlanAsync(ResolveCutArtifact(), decision, withResolveStep: true);
        ResolveCutResolved resolve = await ResolveCutResolveAsync(decision, ResolveCutArtifact());

        // When the two writers' fold is rendered
        TimelineFoldResult twoWriters = ResolveCutFold(full.Document!, ResolveCutAnchors(resolve.Spans, full.Plan.Output), resolve.Actions, suffix.CommittedActions);
        twoWriters.Dropped.Should().BeEmpty();
        string twoWritersFilm = await ResolvedSpansRenderRealFfmpegTests.RenderDocumentAsync(twoWriters.Document with { Name = "resolve-cut" }, source, work.Path);

        // Then picture, sound and length agree
        double[] times = [0.2, 0.4, 0.6, 0.8, 1.1];
        SeamParityRealFfmpegTests.Seen plan = SeamParityRealFfmpegTests.Look(planFilm, times);
        SeamParityRealFfmpegTests.Seen seen = SeamParityRealFfmpegTests.Look(twoWritersFilm, times);
        (double picture, double sound, double length) = SeamParityRealFfmpegTests.Gap(plan, seen);
        picture.Should().BeLessThan(SeamParityRealFfmpegTests.PictureLimit, $"the picture, measured gap {picture:0.0}");
        sound.Should().BeLessThan(SeamParityRealFfmpegTests.SoundLimit, $"the sound, measured gap {sound:0.0}");
        length.Should().BeLessThan(SeamParityRealFfmpegTests.LengthLimit, "the film is as long as the plan's");
    }
}

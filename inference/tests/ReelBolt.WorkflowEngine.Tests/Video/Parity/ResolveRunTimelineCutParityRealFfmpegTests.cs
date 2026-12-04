#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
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
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.Video.Parity.SeamParityRealFfmpegTests;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The first slice's parity: the run-timeline resolver's cut against the compile's own resolved spans on the same analysis artifact and decision.
/// The compile is the reference — same ids, same source ranges, same lengths, same origins. The fold-order case folds the resolver's cut batch first
/// and the compile's suffix second and compares the film to one writer's order; the mutant case leaves <c>resolvedSpans</c> out and the cut can no
/// longer be laid. The real-ffmpeg case renders both writers' films over one synthetic source and compares picture, sound and length.
/// </summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class ResolveRunTimelineCutParityRealFfmpegTests : IDisposable
{
    private static readonly Guid ProjectId = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly Guid FilmFile = Guid.Parse("aaaaaaaa-0000-4000-8000-0000000000c1");
    private static readonly AssetRef Film = new(AssetRefKind.ProjectFile, FilmFile, null);
    private readonly string _work = Path.Combine(Path.GetTempPath(), "resolve-cut-parity-" + Guid.NewGuid().ToString("N"));
    private readonly ShadowAnchorsRegistry _registry = new();

    public ResolveRunTimelineCutParityRealFfmpegTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static VideoAnalysisArtifact Artifact() => new(
        Version: 2,
        Media: new VideoAnalysisMedia(4, 30, 1, 320, 180, "h264", "aac"),
        Shots: [new("s0", 0, 1), new("s1", 1, 2), new("s2", 2, 3), new("s3", 3, 4)],
        SilenceSpans: [],
        Segments: [],
        Words: [],
        OfferedIds: ["s0", "s1", "s2", "s3"],
        Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
        Sources: [new VideoAnalysisSourceInfo(0, "k", new VideoAnalysisMedia(4, 30, 1, 320, 180, "h264", "aac"), ProjectFileId: FilmFile)]);

    private static VideoAnalysisArtifact ArtifactWithEvent() => Artifact() with
    {
        OfferedIds = ["s0", "s1", "s2", "s3"],
        OfferedEventIds = ["e1"],
        Events = [new VideoAnalysisRenderEvent("e1", "cut", "cut", 45, 1.5, SourceIndex: 0)]
    };

    private static string Decision(bool seam) => JsonSerializer.Serialize(new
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

    private static VideoCompileStepConfig Config() => new VideoCompileStepConfig(
        Version: 1,
        Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2),
        AnalysisStepOrder: 1) with
    {
        PrePaddingMs = 0,
        PostPaddingMs = 0,
        TransitionPolicy = VideoTransitionPolicy.Editor,
        ShadowTimeline = true,
        ShadowOnly = true
    };

    private async Task<ReelCompileFixture> CompileAsync(string decision, bool withResolveStep)
    {
        ReelCompileFixture fixture = new(Artifact()) { TimelineWriter = new VideoCompileMediaOverlayShadowTests.FoldingWriter(_registry), AnchorsRegistry = _registry };
        fixture.OtherSteps.Add(new WorkflowStep
        {
            Id = Guid.NewGuid(),
            StepOrder = 9,
            StepType = StepType.TimelineRender,
            TimelineRenderConfigJson = $"{{\"{RunTimelineConfigKeys.UseRunTimeline}\":true}}"
        });
        if (withResolveStep)
            fixture.OtherSteps.Add(new WorkflowStep { Id = Guid.NewGuid(), StepOrder = 3, StepType = StepType.ResolveRunTimeline });
        fixture.Config = _ => Config();
        StepExecutionResult result = await fixture.RunAsync(decision);
        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        return fixture;
    }

    private sealed record Resolved(StepExecutionResult Result, IReadOnlyList<AnchorResolvedSpan> Spans, IReadOnlyList<TimelineAction> Actions);

    private async Task<Resolved> ResolveAsync(string decision, VideoCompileStepConfig? config = null, VideoAnalysisArtifact? artifact = null)
    {
        config ??= Config();
        artifact ??= Artifact();
        var workspace = new Mock<IProjectFileWorkspace>();
        workspace
            .Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, long, CancellationToken>((_, _, dest, _, _) =>
            {
                File.WriteAllText(dest, JsonSerializer.Serialize(artifact, new JsonSerializerOptions(JsonSerializerDefaults.Web)
                {
                    Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
                }));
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
        provider.Setup(p => p.GetService(typeof(ShadowAnchorsRegistry))).Returns(_registry);
        var scope = new Mock<IServiceScope>();
        scope.Setup(s => s.ServiceProvider).Returns(provider.Object);
        var factory = new Mock<IServiceScopeFactory>();
        factory.Setup(f => f.CreateScope()).Returns(scope.Object);

        WorkflowStep step = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 3,
            StepType = StepType.ResolveRunTimeline,
            VideoCompileConfigJson = JsonSerializer.Serialize(config, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
            })
        };
        var context = new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = ProjectId },
            Step = step,
            AllSteps = [step],
            AccumulatedOutput = decision,
            StepOutputHistory =
            [
                new StepOutputHistoryEntry(1, "Analyze", "{}", OutputStorageKey: null, ArtifactStorageKey: VideoCompileReelFeatureTests.AnalysisKey),
                new StepOutputHistoryEntry(2, "StoryEditor", decision)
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

    private static IEnumerable<(string Id, string Kind, int Source, double Start, double End, string Origins)> Shape(IEnumerable<AnchorResolvedSpan> spans) =>
        spans.Select(s => (s.Id, s.Kind, s.SourceIndex, s.SourceStartSec, s.SourceEndSec, string.Join(",", s.OriginIds)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_resolver_cut_matches_the_compiles_resolved_spans_on_the_same_input(bool seam)
    {
        string decision = Decision(seam);
        ReelCompileFixture fixture = await CompileAsync(decision, withResolveStep: false);
        IReadOnlyList<AnchorResolvedSpan> compile = RunTimelineResolvedSpans.Read(fixture.Output!.ToJsonString())!;
        Resolved resolve = await ResolveAsync(decision);

        resolve.Result.Status.Should().Be(StepStatus.Completed, because: resolve.Result.ErrorDetails ?? resolve.Result.Output);
        Shape(resolve.Spans).Should().Equal(Shape(compile), "same ids, source ranges, lengths and origins as the compile");
    }

    [Fact]
    public async Task A_cut_on_an_event_resolves_through_the_compiles_event_lookup_instead_of_being_refused()
    {
        string decision = """{"keep":[{"fromId":"s0","toId":"e1"}],"order":"source","editRationale":"cut on the hit","suggestedTitle":"Event cut"}""";
        Resolved resolve = await ResolveAsync(decision, Config() with { CutOnEvents = true }, ArtifactWithEvent());

        resolve.Result.Status.Should().Be(StepStatus.Completed, because: resolve.Result.ErrorDetails ?? resolve.Result.Output);
        AnchorResolvedSpan span = resolve.Spans.Should().ContainSingle().Subject;
        span.SourceStartSec.Should().Be(0);
        span.SourceEndSec.Should().Be(1.5, "the event at frame 45 snaps the end of the span to its own whole frame");
    }

    [Fact]
    public async Task A_cut_on_an_event_inside_speech_moves_to_the_silence_gap_as_the_compile_does()
    {
        VideoAnalysisArtifact artifact = ArtifactWithEvent() with
        {
            Segments = [new VideoAnalysisSegment("t1", null, 1.4, 1.7, "spoken")],
            SilenceSpans = [new VideoAnalysisSilenceSpan("g1", 1.52, 1.60)]
        };
        string decision = """{"keep":[{"fromId":"s0","toId":"e1"}],"order":"source","editRationale":"cut on the hit","suggestedTitle":"Event cut"}""";
        Resolved resolve = await ResolveAsync(decision, Config() with { CutOnEvents = true, SnapCutsToSpeech = false }, artifact);

        resolve.Result.Status.Should().Be(StepStatus.Completed, because: resolve.Result.ErrorDetails ?? resolve.Result.Output);
        AnchorResolvedSpan span = resolve.Spans.Should().ContainSingle().Subject;
        span.SourceEndSec.Should().NotBeApproximately(1.5, 1e-6, "the cut does not land inside the spoken word");
        span.SourceEndSec.Should().BeInRange(1.52, 1.60, "it moves to the middle of the nearest silence gap");
    }

    [Fact]
    public async Task The_resolvers_batch_committed_first_and_the_compiles_suffix_second_fold_to_the_compiles_film()
    {
        string decision = Decision(seam: true);
        ReelCompileFixture full = await CompileAsync(decision, withResolveStep: false);
        ReelCompileFixture suffixOnly = await CompileAsync(decision, withResolveStep: true);
        Resolved resolve = await ResolveAsync(decision);

        var fullWriter = (VideoCompileMediaOverlayShadowTests.FoldingWriter)full.TimelineWriter!;
        var suffixWriter = (VideoCompileMediaOverlayShadowTests.FoldingWriter)suffixOnly.TimelineWriter!;
        suffixWriter.Actions.Should().NotContain(a => a.Kind == TimelineActionKind.KeepSpans, "the compile no longer owns the cut when a resolver is in the run");
        suffixWriter.Actions.Should().NotBeEmpty("the compile keeps writing its suffix");

        FootageAnchors anchors = Anchors(resolve.Spans, full.Output!);
        EditTimeline seed = JsonSerializer.Deserialize<EditTimeline>(fullWriter.SeedJson!, EditTimelineJson.Options)!;
        TimelineFoldResult oneWriter = Fold(seed, anchors, [Batch(fullWriter.Actions, 0)]);
        TimelineFoldResult twoWriters = Fold(seed, anchors, [Batch(resolve.Actions, 0), Batch(suffixWriter.Actions, 1)]);

        oneWriter.Dropped.Should().BeEmpty();
        twoWriters.Dropped.Should().BeEmpty();
        FilmShape(twoWriters.Document).Should().Equal(FilmShape(oneWriter.Document), "cut first, suffix second is the single writer's family order");
    }

    [Fact]
    public async Task Dropping_resolvedSpans_from_the_resolve_step_leaves_the_cut_unplaceable()
    {
        string decision = Decision(seam: true);
        ReelCompileFixture full = await CompileAsync(decision, withResolveStep: false);
        Resolved resolve = await ResolveAsync(decision);
        var fullWriter = (VideoCompileMediaOverlayShadowTests.FoldingWriter)full.TimelineWriter!;

        FootageAnchors anchors = Anchors(null, full.Output!);
        EditTimeline seed = JsonSerializer.Deserialize<EditTimeline>(fullWriter.SeedJson!, EditTimelineJson.Options)!;
        TimelineFoldResult mutant = Fold(seed, anchors, [Batch(resolve.Actions, 0)]);

        mutant.Dropped.Should().NotBeEmpty("the cut is laid from the resolved spans the resolver did not hand over");
        mutant.Dropped.Select(d => d.Reason).Should().OnlyContain(r => r == TimelineDropReason.AnchorCutAway);
    }

    private static FootageAnchors Anchors(IReadOnlyList<AnchorResolvedSpan>? spans, JsonObject compileOutput)
    {
        FootageAnchors anchors = new(Artifact());
        if (spans is not null) anchors.SetResolvedSpans(spans);
        if (RunTimelineProgramPlan.Read(compileOutput.ToJsonString()) is { } plan) anchors.SetProgramPlan(plan);
        return anchors;
    }

    private static TimelineBatch Batch(IReadOnlyList<TimelineAction> actions, long sequence) => new(
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, null, null, null, null,
        TimelineBatchMode.Replace, sequence, sequence + 1, 1, sequence, actions);

    private static TimelineFoldResult Fold(EditTimeline seed, FootageAnchors anchors, IReadOnlyList<TimelineBatch> batches) =>
        new TimelineFold(new TimelinePrimitives(), anchors).Fold(seed, batches);

    private static IReadOnlyList<string> FilmShape(EditTimeline document)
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

    private string CompileFilm(IReadOnlyList<AnchorResolvedSpan> spans, IReadOnlyList<SeamPlan> seams)
    {
        string output = Path.Combine(_work, "compile-" + Guid.NewGuid().ToString("N") + ".mp4");
        List<VideoCompileStepExecutor.ResolvedSpan> resolved = [.. spans.Select(s => new VideoCompileStepExecutor.ResolvedSpan(
            s.SourceStartSec, s.SourceEndSec, s.SourceStartSec, s.SourceEndSec,
            (long)Math.Round(s.SourceStartSec * 30), (long)Math.Round(s.SourceEndSec * 30), s.SourceIndex, s.OriginIds))];
        string prep = string.Concat(resolved.Select((s, i) =>
            $"[0:v]trim={s.SnappedStart:0.###}:{s.SnappedEnd:0.###},setpts=PTS-STARTPTS[v{i}];[0:a]atrim={s.SnappedStart:0.###}:{s.SnappedEnd:0.###},asetpts=PTS-STARTPTS[a{i}];"));
        string chain = seams.Count == 0
            ? $"concat=n={resolved.Count}:v=1:a=1[vo][ao]"
            : string.Join(';', TransitionFilterBuilder.BuildSegmentedTransitions(
                seams, OutputTimeline.Build(resolved, seams), resolved.Count, true, i => $"[v{i}]", i => $"[a{i}]", "[vo]", "[ao]").FilterParts);
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-i", Source(), "-filter_complex", prep + chain, "-map", "[vo]", "-map", "[ao]", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k", "-y", output]);
        return output;
    }

    private async Task<string> TimelineFilm(EditTimeline document)
    {
        string source = Source();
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
    public async Task The_two_writers_film_is_the_compiles_film_with_real_ffmpeg()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string decision = Decision(seam: true);
        ReelCompileFixture full = await CompileAsync(decision, withResolveStep: false);
        ReelCompileFixture suffixOnly = await CompileAsync(decision, withResolveStep: true);
        Resolved resolve = await ResolveAsync(decision);

        IReadOnlyList<AnchorResolvedSpan> compile = RunTimelineResolvedSpans.Read(full.Output!.ToJsonString())!;
        AnchorProgramPlan? plan = RunTimelineProgramPlan.Read(full.Output.ToJsonString());
        IReadOnlyList<SeamPlan> seams = [.. (plan?.Seams ?? []).Select((s, i) => new SeamPlan(i,
            s.Treatment switch { "dipCut" => SeamTreatment.DipCut, "audioOnly" => SeamTreatment.AudioOnly, "blend" => SeamTreatment.Dissolve, _ => SeamTreatment.HardCut },
            s.DurationSec, s.OverlapSec, string.IsNullOrWhiteSpace(s.Xfade) ? "fade" : s.Xfade, 0, string.Empty))];

        var fullWriter = (VideoCompileMediaOverlayShadowTests.FoldingWriter)full.TimelineWriter!;
        var suffixWriter = (VideoCompileMediaOverlayShadowTests.FoldingWriter)suffixOnly.TimelineWriter!;
        FootageAnchors anchors = Anchors(resolve.Spans, full.Output);
        EditTimeline seed = JsonSerializer.Deserialize<EditTimeline>(fullWriter.SeedJson!, EditTimelineJson.Options)!;
        TimelineFoldResult twoWriters = Fold(seed, anchors, [Batch(resolve.Actions, 0), Batch(suffixWriter.Actions, 1)]);
        twoWriters.Dropped.Should().BeEmpty();

        double[] times = [0.2, 0.4, 0.6, 0.8, 1.1];
        Seen compileSeen = Look(CompileFilm(compile, seams), times);
        Seen timelineSeen = Look(await TimelineFilm(twoWriters.Document with { Name = "resolve-cut" }), times);
        (double picture, double sound, double length) = Gap(compileSeen, timelineSeen);
        Note("resolve-cut two writers", (picture, sound, length));
        picture.Should().BeLessThan(PictureLimit, $"the picture, measured gap {picture:0.0}");
        sound.Should().BeLessThan(SoundLimit, $"the sound, measured gap {sound:0.0}");
        length.Should().BeLessThan(LengthLimit, "the film is as long as the compile's");
    }
}

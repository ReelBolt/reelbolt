#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Inference.Api.Services.EditTimelines;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// N41: an insert can be expressed as intent (which analysed screen takes which content) instead of geometry. The
/// validator accepts either, never both; the render stage resolves the intent through the engine's one screen-insert
/// resolver, and a curved plate must come out with exactly the compile's mesh, not a flat plate.
/// </summary>
public class InsertIntentTests
{
    private static readonly Guid ProjectId = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid ContentFile = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000001");
    private static readonly Guid ExecutionId = Guid.Parse("cccccccc-0000-4000-8000-000000000001");
    private static readonly AssetRef ContentRef = new(AssetRefKind.ProjectFile, ContentFile, null);
    private static readonly string MediaRef = $"ProjectFile:{ProjectId}";
    private const int W = 320, H = 180, Fps = 30;

    private static EditTimelineValidationContext Context() => new(
        ProjectId,
        new Dictionary<AssetRef, long>(),
        new Dictionary<Guid, Guid>(),
        new Dictionary<Guid, Guid>());

    private static Track VideoTrack(params Item[] items) => new(
        Guid.NewGuid(), TrackKind.Video, "V1", null, 100, false, true, false, false, null, items);

    private static EditTimeline Document(params Track[] tracks) => new(
        Guid.NewGuid(), ProjectId, "doc",
        new EditTimelineSettings(W, H, new Rational(Fps, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
        tracks, []);

    private static InsertClip IntentInsert(InsertIntent? intent, long recordIn = 0, long recordOut = 60) => new(
        Guid.NewGuid(), "insert", recordIn, recordOut, InsertIntent: intent);

    private static InsertIntent ValidIntent(string region = "r0") => new(
        MediaRef, region, new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: ContentFile));

    private static InsertIntent PartialIntent() => new(
        MediaRef, "", new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: ContentFile));

    private static InsertIntent UnknownWordsIntent() => new(
        MediaRef, "r0", new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: ContentFile),
        Surface: "curved", Matte: "maybe", Reflections: "sometimes", Fit: "squish");

    private static InsertIntent FlatIntent() => new(
        MediaRef, "r0", new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: ContentFile),
        Surface: "flat");

    [Fact]
    public void An_intent_alone_is_valid()
    {
        EditTimelineValidator.Validate(Document(VideoTrack(IntentInsert(ValidIntent()))), Context())
            .IsValid.Should().BeTrue();
    }

    [Fact]
    public void Intent_and_explicit_geometry_together_are_refused()
    {
        InsertClip both = new(
            Guid.NewGuid(), "insert", 0, 60,
            Quad: new Keyframed<QuadCorners>(new QuadCorners(
                new QuadPoint(0, 0), new QuadPoint(1, 0), new QuadPoint(1, 1), new QuadPoint(0, 1))),
            InsertIntent: ValidIntent());

        ValidationResult result = EditTimelineValidator.Validate(Document(VideoTrack(both)), Context());

        result.IsValid.Should().BeFalse();
        result.Violations.Should().Contain(v => v.Path.EndsWith(".insertIntent", StringComparison.Ordinal)
            && v.Message.Contains("never both", StringComparison.Ordinal));
    }

    [Fact]
    public void A_partial_intent_is_refused_by_name()
    {
        ValidationResult result = EditTimelineValidator.Validate(
            Document(VideoTrack(IntentInsert(PartialIntent()))), Context());

        result.IsValid.Should().BeFalse();
        result.Violations.Should().Contain(v => v.Path.EndsWith(".insertIntent.regionId", StringComparison.Ordinal));
    }

    [Fact]
    public void Unknown_intent_words_are_refused_by_name()
    {
        ValidationResult result = EditTimelineValidator.Validate(
            Document(VideoTrack(IntentInsert(UnknownWordsIntent()))), Context());

        result.IsValid.Should().BeFalse();
        result.Violations.Should().Contain(v => v.Path.EndsWith(".insertIntent.surface", StringComparison.Ordinal));
        result.Violations.Should().Contain(v => v.Path.EndsWith(".insertIntent.matte", StringComparison.Ordinal));
        result.Violations.Should().Contain(v => v.Path.EndsWith(".insertIntent.reflections", StringComparison.Ordinal));
        result.Violations.Should().Contain(v => v.Path.EndsWith(".insertIntent.fit", StringComparison.Ordinal));
    }

    [Fact]
    public void An_insert_without_an_intent_is_byte_identical()
    {
        InsertClip plain = new(Guid.NewGuid(), "insert", 0, 60, ContentRef,
            new Keyframed<QuadCorners>(new QuadCorners(
                new QuadPoint(10, 10), new QuadPoint(100, 10), new QuadPoint(100, 100), new QuadPoint(10, 100))));

        string json = JsonSerializer.Serialize(plain, EditTimelineJson.Options);

        json.Should().NotContain("insertIntent");
        EditTimeline document = Document(VideoTrack(plain));
        JsonSerializer.Serialize(document, EditTimelineJson.Options)
            .Should().Be(JsonSerializer.Serialize(
                JsonSerializer.Deserialize<EditTimeline>(JsonSerializer.Serialize(document, EditTimelineJson.Options), EditTimelineJson.Options)!,
                EditTimelineJson.Options));
    }

    private static VideoAnalysisArtifact CurvedArtifact()
    {
        VideoAnalysisMedia media = new(2, Fps, 1, W, H, "h264", null);
        VideoInsertEdgeBows bows = new(0.05, 0, 0, 0, 0, 0, 0, 0);
        VideoInsertSurfaceQuad surface = new(0.25, 0.22, 0.75, 0.22, 0.25, 0.78, 0.75, 0.78);
        VideoInsertRegionTrack track = new(
            "r0", "s1", 0.2, 1.8,
            [
                new VideoInsertQuadKeyframe(0.2, 0.25, 0.22, 0.75, 0.22, 0.25, 0.78, 0.75, 0.78,
                    bows, surface),
                new VideoInsertQuadKeyframe(1.8, 0.25, 0.22, 0.75, 0.22, 0.25, 0.78, 0.75, 0.78,
                    bows, surface)
            ],
            0.95, 0.2, 16.0 / 9.0, "Static", "green",
            SourceIndex: 0, MeanCurvature: 0.05,
            ChromaKey: new VideoInsertChromaKey(0, 255, 0, 0.3, 0.1, 0.9));
        return new VideoAnalysisArtifact(
            2, media, [], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            InsertRegions: [track],
            OfferedInsertRegionIds: ["r0"]);
    }

    private static VideoAnalysisArtifact MovingArtifact()
    {
        VideoAnalysisMedia media = new(2, Fps, 1, W, H, "h264", null);
        VideoInsertRegionTrack track = new(
            "r0", "s1", 0.2, 1.8,
            [
                new VideoInsertQuadKeyframe(0.2, 0.25, 0.22, 0.65, 0.22, 0.25, 0.78, 0.65, 0.78),
                new VideoInsertQuadKeyframe(1.0, 0.35, 0.22, 0.75, 0.22, 0.35, 0.78, 0.75, 0.78),
                new VideoInsertQuadKeyframe(1.8, 0.45, 0.22, 0.85, 0.22, 0.45, 0.78, 0.85, 0.78)
            ],
            0.95, 0.2, 16.0 / 9.0, "Moving", "green",
            SourceIndex: 0, MeanCurvature: 0,
            ChromaKey: new VideoInsertChromaKey(0, 255, 0, 0.3, 0.1, 0.9));
        return new VideoAnalysisArtifact(
            2, media, [], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            InsertRegions: [track],
            OfferedInsertRegionIds: ["r0"]);
    }

    private static MediaClip HeldClip(long sourceIn, bool hold, long recordIn = 0, long recordOut = 60) => new(
        Guid.NewGuid(), "screen footage", recordIn, recordOut,
        new AssetRef(AssetRefKind.ProjectFile, ProjectId), sourceIn, Hold: hold);

    private static async Task<InsertClip> StageOverClipAsync(
        InsertIntent intent, VideoAnalysisArtifact artifact, bool hold, long sourceIn)
    {
        EditTimeline document = Document(
            VideoTrack(HeldClip(sourceIn, hold)),
            VideoTrack(IntentInsert(intent, 6, 54)));
        InsertIntentStage.Outcome outcome = await InsertIntentStage.ApplyAsync(
            document, Resolver(), RenderContext(artifact), CancellationToken.None);
        return outcome.Document.Tracks.SelectMany(t => t.Items ?? []).OfType<InsertClip>().Single();
    }

    private static async Task<InsertClip> StageOverClipsAsync(
        InsertIntent intent, VideoAnalysisArtifact artifact, params MediaClip[] clips)
    {
        EditTimeline document = Document(
            [.. clips.Select(c => VideoTrack(c)), VideoTrack(IntentInsert(intent, 6, 54))]);
        InsertIntentStage.Outcome outcome = await InsertIntentStage.ApplyAsync(
            document, Resolver(), RenderContext(artifact), CancellationToken.None);
        return outcome.Document.Tracks.SelectMany(t => t.Items ?? []).OfType<InsertClip>().Single();
    }

    private static VideoAnalysisArtifact MultiSourceArtifact(bool includeSourceB = true)
    {
        VideoAnalysisMedia mediaA = new(2, Fps, 1, 1280, 720, "h264", null);
        VideoAnalysisMedia mediaB = new(2, Fps, 1, 640, 360, "h264", null);
        VideoInsertRegionTrack track = new(
            "r0", "s1", 0.2, 1.8,
            [
                new VideoInsertQuadKeyframe(0.2, 0.25, 0.22, 0.75, 0.22, 0.25, 0.78, 0.75, 0.78),
                new VideoInsertQuadKeyframe(1.8, 0.25, 0.22, 0.75, 0.22, 0.25, 0.78, 0.75, 0.78)
            ],
            0.95, 0.2, 16.0 / 9.0, "Static", "green",
            SourceIndex: 1);
        return new VideoAnalysisArtifact(
            2, mediaA, [], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: includeSourceB
                ? [new VideoAnalysisSourceInfo(0, "keyA", mediaA), new VideoAnalysisSourceInfo(1, "keyB", mediaB)]
                : [new VideoAnalysisSourceInfo(0, "keyA", mediaA)],
            InsertRegions: [track],
            OfferedInsertRegionIds: ["r0"]);
    }

    private static IMediaWorkspace Workspace()
    {
        Mock<IMediaWorkspace> workspace = new();
        workspace.Setup(w => w.StageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        workspace.Setup(w => w.MaterializeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string path, CancellationToken _) => path);
        return workspace.Object;
    }

    private static IProjectFileWorkspace ProjectFiles()
    {
        Mock<IProjectFileWorkspace> files = new();
        files.Setup(f => f.ListFilesAsync(ProjectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ProjectWorkspaceFile(
                    ContentFile, ProjectId, "content.mp4", null, "userFiles",
                    $"projects/{ProjectId:D}/userFiles/content.mp4", "video/mp4", 1024, DateTime.UnixEpoch, null)
            ]);
        return files.Object;
    }

    private static IMediaProbe Probe()
    {
        Mock<IMediaProbe> probe = new();
        probe.Setup(p => p.ProbeAsync(It.IsAny<IMediaWorkspace>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaProbeResult(2, Fps, 1, W, H, "h264", null, null));
        return probe.Object;
    }

    private static IVideoToolRunner Runner()
    {
        Mock<IVideoToolRunner> runner = new();
        runner.Setup(r => r.RunFfmpegAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VideoToolResult(0, " perspective alphamerge xfade acrossfade ", string.Empty, false));
        return runner.Object;
    }

    private static ScreenInsertResolver Resolver() => new(
        ProjectFiles(), new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
        Probe(), Runner(), Options.Create(new VideoEditingOptions()), NullLogger<ScreenInsertResolver>.Instance);

    private static InsertIntentRenderContext RenderContext(VideoAnalysisArtifact artifact) => new(
        new Dictionary<string, InsertIntentAnalysis> { [MediaRef] = new(artifact, artifact.Media) },
        Workspace(), ProjectId, ExecutionId, 1, [],
        new Dictionary<AssetRef, LocalAsset>
        {
            [ContentRef] = new("/content.mp4", "content|1", new MediaProbeResult(2, Fps, 1, W, H, "h264", null, null))
        });

    private static async Task<InsertIntentStage.Outcome> StageOutcomeAsync(InsertIntent intent, VideoAnalysisArtifact artifact)
    {
        EditTimeline document = Document(VideoTrack(IntentInsert(intent, 6, 54)));
        return await InsertIntentStage.ApplyAsync(document, Resolver(), RenderContext(artifact), CancellationToken.None);
    }

    private static async Task<InsertClip> StageAsync(InsertIntent intent, VideoAnalysisArtifact artifact)
    {
        InsertIntentStage.Outcome outcome = await StageOutcomeAsync(intent, artifact);
        InsertClip resolved = outcome.Document.Tracks.SelectMany(t => t.Items ?? []).OfType<InsertClip>().Single();
        resolved.InsertIntent.Should().BeNull("the resolved insert carries geometry, not intent");
        return resolved;
    }

    private static async Task<ResolvedScreenInsert> CompileResolveAsync(InsertIntent intent, VideoAnalysisArtifact artifact)
    {
        VideoInsertRegionTrack track = artifact.InsertRegions!.Single();
        ResolvedSpan span = new(
            track.StartSec, track.EndSec, track.StartSec, track.EndSec, 6, 54, track.SourceIndex);
        OutputTimeline timeline = OutputTimeline.Build([span], []);
        RunTimelineStepConfig config = new(1, new ExtractInputRef(ExtractInputSource.Previous), 0)
        {
            EnableInserts = true,
            MaxInserts = 1,
            MinInsertConfidence = intent.MinConfidence,
            InsertOverscan = intent.Overscan,
            InsertSurface = intent.Surface == "flat" ? InsertSurfaceMode.Planar : intent.Surface == "mesh" ? InsertSurfaceMode.Mesh : InsertSurfaceMode.Auto,
            MinInsertCurvature = intent.MinCurvature,
            InsertMeshTolerancePx = intent.MeshTolerancePx,
            MaxInsertMeshCells = intent.MaxMeshCells,
            EnableInsertMatte = intent.Matte != "none",
            InsertReflections = intent.Reflections != "none",
            InsertContents = [new VideoInsertContentAssignment(Guid.Empty, intent.SourceIndex, intent.RegionId, null, intent.Content)]
        };
        ScreenInsertResolution resolution = await Resolver().ResolveAsync(
            new ScreenInsertResolutionRequest(
                config, artifact, timeline, Workspace(), artifact.Media, ProjectId, ExecutionId, 1, [],
                null, null, ScreenInsertPlanOrigin.Plan, false),
            CancellationToken.None);
        return resolution.Inserts.Single();
    }

    private static async Task<ResolvedScreenInsert> CompileResolveHeldAsync(
        InsertIntent intent, VideoAnalysisArtifact artifact, double heldSourceSec)
    {
        VideoInsertRegionTrack track = artifact.InsertRegions!.Single();
        VideoAnalysisArtifact heldArtifact = artifact with
        {
            InsertRegions = [track with { Keyframes = [ScreenInsertGeometry.QuadAt(track, heldSourceSec)] }],
        };
        VideoInsertRegionTrack heldTrack = heldArtifact.InsertRegions!.Single();
        ResolvedSpan span = new(
            heldTrack.StartSec, heldTrack.EndSec, heldTrack.StartSec, heldTrack.EndSec, 6, 54, heldTrack.SourceIndex);
        OutputTimeline timeline = OutputTimeline.Build([span], []);
        RunTimelineStepConfig config = new(1, new ExtractInputRef(ExtractInputSource.Previous), 0)
        {
            EnableInserts = true,
            MaxInserts = 1,
            MinInsertConfidence = intent.MinConfidence,
            InsertOverscan = intent.Overscan,
            InsertSurface = intent.Surface == "flat" ? InsertSurfaceMode.Planar : intent.Surface == "mesh" ? InsertSurfaceMode.Mesh : InsertSurfaceMode.Auto,
            MinInsertCurvature = intent.MinCurvature,
            InsertMeshTolerancePx = intent.MeshTolerancePx,
            MaxInsertMeshCells = intent.MaxMeshCells,
            EnableInsertMatte = intent.Matte != "none",
            InsertReflections = intent.Reflections != "none",
            InsertContents = [new VideoInsertContentAssignment(Guid.Empty, intent.SourceIndex, intent.RegionId, null, intent.Content)]
        };
        ScreenInsertResolution resolution = await Resolver().ResolveAsync(
            new ScreenInsertResolutionRequest(
                config, heldArtifact, timeline, Workspace(), heldArtifact.Media, ProjectId, ExecutionId, 1, [],
                null, null, ScreenInsertPlanOrigin.Plan, false),
            CancellationToken.None);
        return resolution.Inserts.Single();
    }

    private static InsertSurface? ExpectedSurface(ResolvedScreenInsert compile, VideoAnalysisMedia media)
    {
        if (compile.Mesh is not { } mesh)
            return null;
        int columns = mesh.Cols + 1, rows = mesh.Rows + 1;
        List<QuadPoint>? first = null;
        List<InsertSurfaceFrame> frames = [];
        foreach (InsertMeshFrame frame in mesh.Keyframes)
        {
            List<QuadPoint> points = [.. frame.ControlPoints.SelectMany(row => row.Select(p =>
                new QuadPoint(Math.Clamp(p.X / media.Width, -1, 2), Math.Clamp(p.Y / media.Height, -1, 2))))];
            first ??= points;
            frames.Add(new InsertSurfaceFrame(frame.FrameIndex, points));
        }

        return new InsertSurface("mesh", columns, rows, first, frames.Count > 1 ? frames : null);
    }

    [Fact]
    public async Task A_curved_plate_expressed_as_intent_resolves_to_the_compiles_own_insert()
    {
        VideoAnalysisArtifact artifact = CurvedArtifact();
        InsertIntent intent = ValidIntent();

        InsertClip resolved = await StageAsync(intent, artifact);
        ResolvedScreenInsert compile = await CompileResolveAsync(intent, artifact);

        compile.Mesh.Should().NotBeNull("the tracked plate measures curved");
        resolved.Surface.Should().NotBeNull("an intent must not flatten a curved plate");
        resolved.Surface!.Columns.Should().Be(compile.Mesh!.Cols + 1);
        resolved.Surface.Rows.Should().Be(compile.Mesh.Rows + 1);
        resolved.Surface.Should().BeEquivalentTo(ExpectedSurface(compile, artifact.Media));

        resolved.Quad!.Keys!.Select(k => (k.Frame, k.Value)).Should().BeEquivalentTo(
            compile.Keyframes.Select(k => (6 + k.FrameIndex, new QuadCorners(
                new QuadPoint(k.X0, k.Y0), new QuadPoint(k.X1, k.Y1), new QuadPoint(k.X3, k.Y3), new QuadPoint(k.X2, k.Y2)))));

        resolved.Matte.Should().Be(new ChromaKeyer("#00FF00", compile.Matte!.Similarity, compile.Matte.Blend, 0, compile.Matte.PlateDominance));
        resolved.Reflections.Should().Be(new InsertReflections(1, 0));
        InsertContentFitShape? expectedFit = compile.ContentFit is { } compileFit
            ? new InsertContentFitShape(compileFit.TargetWidth, compileFit.TargetHeight, compileFit.Word.ToString().ToLowerInvariant(), compile.ContentOverscan)
            : compile.ContentOverscan > 0
                ? new InsertContentFitShape(0, 0, "stretch", compile.ContentOverscan)
                : null;
        resolved.ContentFit.Should().BeEquivalentTo(expectedFit);
    }

    [Fact]
    public async Task A_flat_only_intent_does_not_reproduce_a_curved_region()
    {
        VideoAnalysisArtifact artifact = CurvedArtifact();
        ResolvedScreenInsert compile = await CompileResolveAsync(ValidIntent(), artifact);
        InsertClip auto = await StageAsync(ValidIntent(), artifact);
        InsertClip flat = await StageAsync(FlatIntent(), artifact);

        compile.Mesh.Should().NotBeNull();
        auto.Surface.Should().NotBeNull("the automatic intent keeps the compile's curve");
        flat.Surface.Should().BeNull("a flat-only intent resolves flat; ignoring the word would make this fail");
        flat.Surface.Should().NotBe(auto.Surface, "a mutation that ignores the surface intent would resolve a mesh here");
    }

    [Fact]
    public async Task A_held_clip_resolves_one_quad_at_the_held_frames_source_time()
    {
        InsertClip unheld = await StageOverClipAsync(ValidIntent(), MovingArtifact(), hold: false, sourceIn: 30);
        InsertClip held = await StageOverClipAsync(ValidIntent(), MovingArtifact(), hold: true, sourceIn: 30);

        unheld.Quad!.Keys.Should().NotBeNull();
        unheld.Quad!.Keys!.Count.Should().BeGreaterThan(1);
        unheld.Quad!.Keys[0].Value.Should().NotBe(
            unheld.Quad!.Keys[^1].Value, "the tracked screen moves across the region");

        held.Quad!.Keys.Should().BeNull(
            "a held clip shows one frozen frame, so the insert holds one quad instead of sliding across a still picture");
        held.Quad!.Value.Should().Be(
            unheld.Quad!.Keys[^1].Value, "the single quad is the tracked screen at the held frame's source time");
        held.Quad!.Value.Should().NotBe(
            unheld.Quad!.Keys[0].Value, "taking the region's first key instead of the held frame's time would fail here");
    }

    [Fact]
    public async Task An_unheld_clip_still_resolves_the_keyframed_track()
    {
        InsertClip unheld = await StageOverClipAsync(ValidIntent(), MovingArtifact(), hold: false, sourceIn: 0);

        unheld.Quad!.Keys.Should().NotBeNull("an unheld clip plays the tracked movement, so its insert stays keyframed");
        unheld.Quad!.Keys!.Count.Should().BeGreaterThan(1);
        unheld.Quad!.Keys[0].Value.Should().NotBe(unheld.Quad!.Keys[^1].Value);
    }

    [Fact]
    public async Task A_held_curved_plate_keeps_one_static_mesh()
    {
        InsertClip held = await StageOverClipAsync(ValidIntent(), CurvedArtifact(), hold: true, sourceIn: 54);

        held.Surface.Should().NotBeNull("a curved plate stays curved");
        held.Surface!.Frames.Should().BeNull("a held span carries one static surface frame, never keyframed geometry");
        held.Surface.Points.Should().NotBeNullOrEmpty();
        held.Quad!.Keys.Should().BeNull();
    }

    [Fact]
    public async Task Two_covering_clips_that_disagree_on_hold_fail_by_name()
    {
        Func<Task> act = () => StageOverClipsAsync(
            ValidIntent(), MovingArtifact(),
            HeldClip(30, hold: true), HeldClip(30, hold: false));

        InsertIntentException failure = (await act.Should().ThrowAsync<InsertIntentException>()).Which;
        failure.Code.Should().Be(InsertIntentStage.CarrierAmbiguousCode);
        failure.Message.Should().Be(InsertIntentStage.CarrierAmbiguousMessage);
    }

    [Fact]
    public async Task Overlapping_clips_that_disagree_on_hold_fail_by_name()
    {
        Func<Task> act = () => StageOverClipsAsync(
            ValidIntent(), MovingArtifact(),
            HeldClip(30, hold: true, recordIn: 0, recordOut: 30),
            HeldClip(30, hold: false, recordIn: 30, recordOut: 60));

        InsertIntentException failure = (await act.Should().ThrowAsync<InsertIntentException>()).Which;
        failure.Code.Should().Be(InsertIntentStage.CarrierAmbiguousCode);
    }

    [Fact]
    public async Task A_covering_clip_wins_over_a_partial_one()
    {
        InsertClip resolved = await StageOverClipsAsync(
            ValidIntent(), MovingArtifact(),
            HeldClip(30, hold: false),
            HeldClip(30, hold: true, recordIn: 0, recordOut: 30));

        resolved.Quad!.Keys.Should().NotBeNull("the covering unheld clip carries the insert, so it keyframes");
        resolved.Quad!.Keys!.Count.Should().BeGreaterThan(1);
    }

    [Fact]
    public async Task Two_held_covering_clips_with_different_held_frames_fail_by_name()
    {
        Func<Task> act = () => StageOverClipsAsync(
            ValidIntent(), MovingArtifact(),
            HeldClip(6, hold: true), HeldClip(30, hold: true));

        (await act.Should().ThrowAsync<InsertIntentException>()).Which.Code
            .Should().Be(InsertIntentStage.CarrierAmbiguousCode);
    }

    [Fact]
    public async Task The_region_hash_follows_the_resolved_intent_not_the_intent_block()
    {
        VideoAnalysisArtifact artifact = CurvedArtifact();

        InsertIntentStage.Outcome first = await StageOutcomeAsync(ValidIntent(), artifact);
        InsertIntentStage.Outcome second = await StageOutcomeAsync(ValidIntent(), artifact);
        InsertIntentStage.Outcome changed = await StageOutcomeAsync(
            new InsertIntent(MediaRef, "r0", new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: ContentFile), MaxMeshCells: 1),
            artifact);

        first.Fingerprints.Values.Should().Equal(second.Fingerprints.Values, "the same intent resolves to the same geometry identity");
        changed.Fingerprints.Values.Should().NotEqual(first.Fingerprints.Values, "a different resolution is a different cache identity");

        Dictionary<AssetRef, LocalAsset> assets = new()
        {
            [ContentRef] = new("/content.mp4", "content|1", new MediaProbeResult(2, Fps, 1, W, H, "h264", null, null))
        };
        ResolvedRenderTarget target = TimelineRenderPresets.Resolve(
            new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), Document().Settings);
        string HashOf(EditTimeline doc, IReadOnlyDictionary<Guid, string> fingerprints) =>
            RegionRecipeHasher.Hash(
                SegmentPlanner.Plan(doc, null).Regions.SelectMany(r => new[] { r }).First(r => r.Layers.Any(l => l.Item is InsertClip)),
                target, assets, "font", insertIntentFingerprints: fingerprints);

        HashOf(first.Document, first.Fingerprints).Should().Be(HashOf(second.Document, second.Fingerprints));
        HashOf(changed.Document, changed.Fingerprints).Should().NotBe(HashOf(first.Document, first.Fingerprints));
    }

    [Fact]
    public void The_seeders_overlap_trim_carries_the_insert_intent()
    {
        InsertClip insert = IntentInsert(ValidIntent(), 10, 40);

        InsertClip trimmed = EditTimelineSeeder.TrimInsertStart(insert, 20);

        trimmed.RecordIn.Should().Be(20);
        trimmed.InsertIntent.Should().Be(ValidIntent(), "a trim re-bases the insert and must not drop its intent");
    }

    [Fact]
    public void The_silence_trim_respan_carries_the_insert_intent()
    {
        InsertClip insert = IntentInsert(ValidIntent(), 10, 40);

        Item respanned = SilenceTrimService.Respan(insert, insert.Id, 12, 38, 0, null);

        respanned.Should().BeOfType<InsertClip>();
        ((InsertClip)respanned).InsertIntent.Should().Be(ValidIntent(), "Respan moves the insert and must carry its intent");
    }

    [Fact]
    public async Task An_intent_without_its_analysis_fails_by_name()
    {
        InsertIntentRenderContext empty = RenderContext(CurvedArtifact()) with
        {
            Analyses = new Dictionary<string, InsertIntentAnalysis>()
        };

        Func<Task> act = () => InsertIntentStage.ApplyAsync(
            Document(VideoTrack(IntentInsert(ValidIntent(), 6, 54))), Resolver(), empty, CancellationToken.None);

        (await act.Should().ThrowAsync<InsertIntentException>()).Which.Code.Should().Be(InsertIntentStage.MissingAnalysisCode);
    }

    [Fact]
    public async Task A_pinned_source_index_resolves_with_that_sources_media()
    {
        VideoAnalysisArtifact artifact = MultiSourceArtifact();

        InsertClip resolved = await StageAsync(
            new InsertIntent(MediaRef, "r0", new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: ContentFile),
                Matte: "none", Overscan: 0, SourceIndex: 1),
            artifact);

        QuadCorners quad = resolved.Quad!.Keys![0].Value;
        quad.TopLeft.X.Should().BeApproximately(0.25 * 640, 1e-6, "source B's 640px width is the canvas, not source A's 1280px");
        quad.TopLeft.Y.Should().BeApproximately(0.22 * 360, 1e-6);
        quad.BottomRight.X.Should().BeApproximately(0.75 * 640, 1e-6);
    }

    [Fact]
    public async Task Source_index_absent_uses_the_largest_analysed_source()
    {
        VideoAnalysisArtifact artifact = MultiSourceArtifact();

        InsertClip resolved = await StageAsync(
            new InsertIntent(MediaRef, "r0", new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: ContentFile),
                Matte: "none", Overscan: 0),
            artifact);

        QuadCorners quad = resolved.Quad!.Keys![0].Value;
        quad.TopLeft.X.Should().BeApproximately(0.25 * 1280, 1e-6, "with no source pinned the largest analysed source is the canvas");
        quad.TopLeft.Y.Should().BeApproximately(0.22 * 720, 1e-6);
    }

    [Fact]
    public async Task An_unknown_source_index_fails_by_name()
    {
        VideoAnalysisArtifact artifact = MultiSourceArtifact(includeSourceB: false);
        InsertIntent intent = new(
            MediaRef, "r0", new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: ContentFile),
            Matte: "none", SourceIndex: 1);

        Func<Task> act = () => InsertIntentStage.ApplyAsync(
            Document(VideoTrack(IntentInsert(intent, 6, 54))), Resolver(), RenderContext(artifact), CancellationToken.None);

        (await act.Should().ThrowAsync<InsertIntentException>()).Which.Code.Should().Be(InsertIntentStage.SourceMissingCode);
    }

    [Fact]
    public async Task An_intent_naming_a_gone_region_fails_by_name()
    {
        Func<Task> act = () => InsertIntentStage.ApplyAsync(
            Document(VideoTrack(IntentInsert(ValidIntent("r9"), 6, 54))), Resolver(), RenderContext(CurvedArtifact()), CancellationToken.None);

        (await act.Should().ThrowAsync<InsertIntentException>()).Which.Code.Should().Be(InsertIntentStage.RegionGoneCode);
    }

    [Fact]
    public async Task An_intent_whose_content_cannot_be_read_fails_by_name()
    {
        InsertIntentRenderContext noAssets = RenderContext(CurvedArtifact()) with
        {
            Assets = new Dictionary<AssetRef, LocalAsset>()
        };

        Func<Task> act = () => InsertIntentStage.ApplyAsync(
            Document(VideoTrack(IntentInsert(ValidIntent(), 6, 54))), Resolver(), noAssets, CancellationToken.None);

        (await act.Should().ThrowAsync<InsertIntentException>()).Which.Code.Should().Be(InsertIntentStage.ContentUnreadableCode);
    }

    [Fact]
    public async Task A_step_content_ref_in_a_timeline_fails_by_its_own_name()
    {
        InsertIntent intent = new(
            MediaRef, "r0", new InsertContentRef(InsertContentRef.StepKind, StepOrder: 1));

        Func<Task> act = () => InsertIntentStage.ApplyAsync(
            Document(VideoTrack(IntentInsert(intent, 6, 54))), Resolver(), RenderContext(CurvedArtifact()), CancellationToken.None);

        InsertIntentException failure = (await act.Should().ThrowAsync<InsertIntentException>()).Which;
        failure.Code.Should().Be(InsertIntentStage.StepContentUnavailableCode);
        failure.Message.Should().Be(InsertIntentStage.StepContentUnavailableMessage);
        failure.Message.Should().Contain("timeline has no run");
        failure.Message.Should().Contain("project file or a step result");
    }

    [Fact]
    public async Task A_missing_project_file_content_still_fails_as_unreadable()
    {
        InsertIntentRenderContext noAssets = RenderContext(CurvedArtifact()) with
        {
            Assets = new Dictionary<AssetRef, LocalAsset>()
        };

        Func<Task> act = () => InsertIntentStage.ApplyAsync(
            Document(VideoTrack(IntentInsert(ValidIntent(), 6, 54))), Resolver(), noAssets, CancellationToken.None);

        InsertIntentException failure = (await act.Should().ThrowAsync<InsertIntentException>()).Which;
        failure.Code.Should().Be(InsertIntentStage.ContentUnreadableCode);
        failure.Message.Should().Be(InsertIntentStage.ContentUnreadableMessage);
    }

    [Fact]
    public void Insert_intent_messages_carry_no_paths_or_ids()
    {
        string[] messages =
        [
            InsertIntentStage.ContentUnreadableMessage,
            InsertIntentStage.StepContentUnavailableMessage,
            InsertIntentStage.CarrierAmbiguousMessage
        ];

        foreach (string message in messages)
        {
            message.Should().NotContain("/");
            message.Should().NotContain("\\");
            message.Should().NotContain(ProjectId.ToString());
            message.Should().NotContain(ContentFile.ToString());
            message.Should().NotContain(ExecutionId.ToString());
        }
    }

    [Fact]
    public async Task The_in_process_insert_cap_is_enforced()
    {
        InsertContentRef content = new(InsertContentRef.ProjectFileKind, ProjectFileId: ContentFile);
        var tracks = Enumerable.Range(0, 17)
            .Select(i => VideoTrack(new InsertClip(Guid.NewGuid(), $"insert-{i}", 0, 45,
                InsertIntent: new InsertIntent("m0", $"r{i}", content))))
            .ToList();
        EditTimeline document = Document([.. tracks]);

        Func<Task> act = () => InsertIntentStage.ApplyAsync(
            document, resolver: null, RenderContext(CurvedArtifact()), CancellationToken.None);

        InsertIntentException failure = (await act.Should().ThrowAsync<InsertIntentException>()).Which;
        failure.Code.Should().Be(InsertIntentStage.InvalidWireCode);
        failure.Field.Should().Be("insertResolutions");
    }

    [Fact]
    public async Task The_total_keyframe_cap_is_enforced()
    {
        InsertContentRef content = new(InsertContentRef.ProjectFileKind, ProjectFileId: ContentFile);
        var tracks = new List<Track>();
        var wires = new Dictionary<string, InsertResolutionWire>();
        for (int i = 0; i < 9; i++)
        {
            InsertIntent intent = new("m0", $"r{i}", content);
            InsertClip insert = new(Guid.NewGuid(), $"insert-{i}", 0, 200_000, InsertIntent: intent);
            tracks.Add(VideoTrack(insert));
            var corners = Enumerable.Range(0, 5000)
                .Select(f => new InsertQuadFrameWire(f, 10, 10, 20, 10, 10, 20, 20, 20))
                .ToList();
            var meshFrames = Enumerable.Range(0, 5000)
                .Select(f => new InsertMeshFrameWire(f, [[0, 0], [1, 0], [0, 1], [1, 1]]))
                .ToList();
            wires[InsertIntentKey.For(intent)] = new InsertResolutionWire(
                corners,
                new InsertMeshWire(1, 1, meshFrames),
                CanvasWidth: W,
                CanvasHeight: H);
        }

        EditTimeline document = Document([.. tracks]);
        InsertIntentRenderContext context = RenderContext(CurvedArtifact()) with { WireResolutions = wires };

        Func<Task> act = () => InsertIntentStage.ApplyAsync(document, resolver: null, context, CancellationToken.None);

        InsertIntentException failure = (await act.Should().ThrowAsync<InsertIntentException>()).Which;
        failure.Code.Should().Be(InsertIntentStage.InvalidWireCode);
        failure.Field.Should().Be("insertResolutions");
    }

    [Fact]
    public async Task A_wire_resolution_reproduces_the_hosted_insert()
    {
        VideoAnalysisArtifact artifact = CurvedArtifact();
        InsertIntent intent = ValidIntent();
        ResolvedScreenInsert compile = await CompileResolveAsync(intent, artifact);
        InsertResolutionWire wire = InsertResolutionWire.From(compile, W, H);

        InsertClip insert = IntentInsert(intent, 6, 54);
        EditTimeline document = Document(VideoTrack(HeldClip(0, false)), VideoTrack(insert));

        InsertIntentStage.Outcome hosted = await InsertIntentStage.ApplyAsync(
            document, Resolver(), RenderContext(artifact), CancellationToken.None);
        InsertIntentRenderContext wireContext = RenderContext(artifact) with
        {
            WireResolutions = new Dictionary<string, InsertResolutionWire> { [InsertIntentKey.For(intent)] = wire },
        };
        InsertIntentStage.Outcome wired = await InsertIntentStage.ApplyAsync(
            document, resolver: null, wireContext, CancellationToken.None);

        InsertClip hostedClip = hosted.Document.Tracks.SelectMany(t => t.Items ?? []).OfType<InsertClip>().Single();
        InsertClip wiredClip = wired.Document.Tracks.SelectMany(t => t.Items ?? []).OfType<InsertClip>().Single();

        wiredClip.InsertIntent.Should().BeNull();
        wiredClip.AssetRef.Should().Be(hostedClip.AssetRef);
        wiredClip.Quad.Should().BeEquivalentTo(hostedClip.Quad);
        wiredClip.Surface.Should().BeEquivalentTo(hostedClip.Surface);
        wiredClip.Matte.Should().Be(hostedClip.Matte);
        wiredClip.ContentFit.Should().Be(hostedClip.ContentFit);
        wired.Fingerprints[insert.Id].Should().Be(hosted.Fingerprints[insert.Id]);
    }

    [Fact]
    public async Task A_held_wire_resolution_matches_the_hosted_insert_at_a_later_source_in()
    {
        VideoAnalysisArtifact artifact = CurvedArtifact();
        InsertIntent intent = ValidIntent();
        const long sourceIn = 30;
        InsertResolutionWire wire = InsertResolutionWire.From(
            await CompileResolveHeldAsync(intent, artifact, sourceIn / (double)Fps), W, H);
        InsertClip insert = IntentInsert(intent, 6, 54);
        EditTimeline document = Document(VideoTrack(HeldClip(sourceIn, true)), VideoTrack(insert));

        InsertIntentStage.Outcome hosted = await InsertIntentStage.ApplyAsync(
            document, Resolver(), RenderContext(artifact), CancellationToken.None);
        InsertIntentRenderContext wireContext = RenderContext(artifact) with
        {
            WireResolutions = new Dictionary<string, InsertResolutionWire> { [InsertIntentKey.For(intent)] = wire },
        };
        InsertIntentStage.Outcome wired = await InsertIntentStage.ApplyAsync(
            document, resolver: null, wireContext, CancellationToken.None);

        InsertClip hostedClip = hosted.Document.Tracks.SelectMany(t => t.Items ?? []).OfType<InsertClip>().Single();
        InsertClip wiredClip = wired.Document.Tracks.SelectMany(t => t.Items ?? []).OfType<InsertClip>().Single();

        wiredClip.Quad.Should().BeEquivalentTo(hostedClip.Quad);
        wiredClip.Surface.Should().BeEquivalentTo(hostedClip.Surface);
        wiredClip.Matte.Should().Be(hostedClip.Matte);
        wired.Fingerprints[insert.Id].Should().Be(hosted.Fingerprints[insert.Id]);
    }

    [Fact]
    public async Task A_wire_resolution_can_come_from_the_lazy_callback()
    {
        VideoAnalysisArtifact artifact = CurvedArtifact();
        InsertIntent intent = ValidIntent();
        InsertResolutionWire wire = InsertResolutionWire.From(await CompileResolveAsync(intent, artifact), W, H);
        InsertClip insert = IntentInsert(intent, 6, 54);
        EditTimeline document = Document(VideoTrack(HeldClip(0, false)), VideoTrack(insert));
        InsertIntentRenderContext context = RenderContext(artifact) with
        {
            ResolveInsert = (asked, _) => Task.FromResult<InsertResolutionWire?>(asked == intent ? wire : null),
        };

        InsertIntentStage.Outcome wired = await InsertIntentStage.ApplyAsync(document, resolver: null, context, CancellationToken.None);

        wired.Document.Tracks.SelectMany(t => t.Items ?? []).OfType<InsertClip>().Single().InsertIntent.Should().BeNull();
    }

    [Fact]
    public async Task A_missing_wire_resolution_is_refused_by_name()
    {
        InsertIntent intent = ValidIntent();
        InsertClip insert = IntentInsert(intent, 6, 54);
        EditTimeline document = Document(VideoTrack(HeldClip(0, false)), VideoTrack(insert));

        Func<Task> act = () => InsertIntentStage.ApplyAsync(
            document, resolver: null, RenderContext(CurvedArtifact()), CancellationToken.None);

        InsertIntentException failure = (await act.Should().ThrowAsync<InsertIntentException>()).Which;
        failure.Code.Should().Be(InsertIntentStage.UnresolvedWireCode);
    }

    [Fact]
    public async Task An_out_of_bounds_wire_resolution_is_refused_by_name()
    {
        InsertIntent intent = ValidIntent();
        InsertClip insert = IntentInsert(intent, 6, 54);
        EditTimeline document = Document(VideoTrack(HeldClip(0, false)), VideoTrack(insert));
        var wire = new InsertResolutionWire(
            [new InsertQuadFrameWire(0, 1_000_000, 0, 1, 0, 0, 1, 1, 1)],
            CanvasWidth: W,
            CanvasHeight: H);
        InsertIntentRenderContext context = RenderContext(CurvedArtifact()) with
        {
            WireResolutions = new Dictionary<string, InsertResolutionWire> { [InsertIntentKey.For(intent)] = wire },
        };

        Func<Task> act = () => InsertIntentStage.ApplyAsync(document, resolver: null, context, CancellationToken.None);

        InsertIntentException failure = (await act.Should().ThrowAsync<InsertIntentException>()).Which;
        failure.Code.Should().Be(InsertIntentStage.InvalidWireCode);
    }

    [Fact]
    public async Task ResolveWire_produces_the_payload_the_hosted_resolve_builds()
    {
        VideoAnalysisArtifact artifact = CurvedArtifact();
        InsertIntent intent = ValidIntent();
        EditTimeline document = Document(VideoTrack(IntentInsert(intent, 6, 54)));

        IReadOnlyDictionary<string, InsertResolutionWire> wires = await InsertIntentStage.ResolveWireAsync(
            document, Resolver(), RenderContext(artifact), CancellationToken.None);

        wires.Should().ContainKey(InsertIntentKey.For(intent));
        wires[InsertIntentKey.For(intent)].Should().BeEquivalentTo(
            InsertResolutionWire.From(await CompileResolveAsync(intent, artifact), W, H));
    }
}

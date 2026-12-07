using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Agents;

/// <summary>
/// T-029a: PinScreen writes an insert as INTENT only. The engine resolves that intent through the one screen-insert
/// resolver, so a curved plate resolves to exactly the compile's own mesh, matte and reflections — never a flat
/// fallback — and a Step content reference is refused at write with its own sentence.
/// </summary>
public sealed class PinScreenToolTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private const int Fps = 30, W = 320, H = 180;

    internal sealed class FakeAccess(Guid project) : IProjectAccessService
    {
        public Task<ProjectAccessResult> GetAsync(Guid projectId, ProjectPermission permission, CancellationToken ct) =>
            Task.FromResult(projectId == project
                ? new ProjectAccessResult(ProjectAccessOutcome.Found, new Project { Id = projectId, OrganizationId = Guid.Empty })
                : new ProjectAccessResult(ProjectAccessOutcome.NotFound, null));

        public ProjectAccessResult Get(Guid projectId, ProjectPermission permission) => GetAsync(projectId, permission, default).Result;

        public ProjectAccessOutcome AuthorizeOrganization(ProjectPermission permission) => ProjectAccessOutcome.Found;
    }

    internal static InferenceApiDbContext Db() =>
        new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);

    internal sealed record Fixture(Guid Project, Guid VideoFile, Guid ContentFile, Guid ClipId, Guid TimelineId, VideoAnalysisArtifact Artifact);

    private static string ArtifactKey(Guid project) => $"projects/{project}/agentFiles/video-analysis/analysis.json";

    private static VideoAnalysisArtifact CurvedArtifact(Guid videoFile, Guid project, bool foreignRegion = false)
    {
        VideoAnalysisMedia media = new(6.0, Fps, 1, W, H, "h264", null);
        VideoInsertEdgeBows bows = new(0.05, 0, 0, 0, 0, 0, 0, 0);
        VideoInsertSurfaceQuad surface = new(0.25, 0.22, 0.75, 0.22, 0.25, 0.78, 0.75, 0.78);
        VideoInsertRegionTrack track = new(
            "r0", "s1", 0.2, 1.8,
            [
                new VideoInsertQuadKeyframe(0.2, 0.25, 0.22, 0.75, 0.22, 0.25, 0.78, 0.75, 0.78, bows, surface),
                new VideoInsertQuadKeyframe(1.8, 0.25, 0.22, 0.75, 0.22, 0.25, 0.78, 0.75, 0.78, bows, surface)
            ],
            0.95, 0.2, 16.0 / 9.0, "Static", "green",
            SourceIndex: 0, MeanCurvature: 0.05,
            ChromaKey: new VideoInsertChromaKey(0, 255, 0, 0.3, 0.1, 0.9));
        List<VideoInsertRegionTrack> tracks = [track];
        if (foreignRegion)
            tracks.Add(track with { Id = "r1", SourceIndex = 1 });
        return new VideoAnalysisArtifact(
            2, media, [], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, $"projects/{project}/screen.mp4", media, ProjectFileId: videoFile)],
            InsertRegions: tracks,
            OfferedInsertRegionIds: foreignRegion ? ["r0", "r1"] : ["r0"]);
    }

    internal static async Task<Fixture> SeedAsync(
        InferenceApiDbContext db, Guid project, bool analyse = true, bool reverse = false, bool hold = false, long sourceIn = 0,
        bool foreignRegion = false)
    {
        Project row = new() { Id = project, Name = "P", OrganizationId = Guid.Empty };
        db.Projects.Add(row);
        Guid videoFile = Guid.NewGuid(), contentFile = Guid.NewGuid(), timelineId = Guid.NewGuid(), clipId = Guid.NewGuid();
        VideoAnalysisArtifact artifact = CurvedArtifact(videoFile, project, foreignRegion);

        db.ProjectFiles.Add(new ProjectFile
        {
            Id = videoFile,
            ProjectId = project,
            Project = row,
            OriginalFileName = "screen.mp4",
            StorageKey = $"projects/{project}/screen.mp4",
            MimeType = "video/mp4",
            SizeBytes = 2048,
            UploadedAt = DateTime.UtcNow
        });
        db.ProjectFiles.Add(new ProjectFile
        {
            Id = contentFile,
            ProjectId = project,
            Project = row,
            OriginalFileName = "slide.mp4",
            StorageKey = $"projects/{project}/userFiles/slide.mp4",
            MimeType = "video/mp4",
            SizeBytes = 1024,
            UploadedAt = DateTime.UtcNow
        });

        MediaClip clip = new(clipId, "screen", 0, 180, new AssetRef(AssetRefKind.ProjectFile, videoFile),
            SourceIn: sourceIn, Reverse: reverse, Hold: hold);
        EditTimeline document = new(
            id: timelineId,
            projectId: project,
            name: "Cut",
            settings: new EditTimelineSettings(W, H, new Rational(Fps, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            tracks: [new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 100, false, true, false, false, null, [clip])],
            markers: Array.Empty<Marker>());
        db.EditTimelines.Add(new EditTimelineEntity
        {
            Id = timelineId,
            ProjectId = project,
            Name = "Cut",
            DocumentJson = JsonSerializer.Serialize(document, EditTimelineJson.Options),
            Revision = 1
        });

        if (analyse)
        {
            Guid executionId = Guid.NewGuid(), stepId = Guid.NewGuid(), resultId = Guid.NewGuid();
            db.WorkflowExecutions.Add(new WorkflowExecution
            {
                Id = executionId,
                ProjectId = project,
                WorkflowDefinitionId = Guid.NewGuid(),
                OrganizationId = Guid.Empty,
                Status = ExecutionStatus.Passed
            });
            db.WorkflowSteps.Add(new WorkflowStep
            {
                Id = stepId,
                WorkflowDefinitionId = Guid.NewGuid(),
                AgentDefinitionId = Guid.NewGuid(),
                StepOrder = 1,
                StepType = StepType.VideoAnalyze,
                VideoAnalyzeConfigJson = JsonSerializer.Serialize(new
                {
                    source = new { kind = "ProjectFile", projectFileId = videoFile },
                    detectInsertRegions = true
                })
            });
            db.WorkflowStepResults.Add(new WorkflowStepResult
            {
                Id = resultId,
                WorkflowExecutionId = executionId,
                WorkflowStepId = stepId,
                ArtifactStorageKey = ArtifactKey(project),
                ExecutedAt = DateTime.UtcNow,
                CompletedAt = DateTime.UtcNow
            });
        }

        await db.SaveChangesAsync();
        return new Fixture(project, videoFile, contentFile, clipId, timelineId, artifact);
    }

    internal static Mock<IFileStorageService> ArtifactStorage(Fixture fixture)
    {
        string json = JsonSerializer.Serialize(fixture.Artifact, Web);
        Mock<IFileStorageService> storage = new();
        storage.Setup(s => s.DownloadAsync(fixture.Project, ArtifactKey(fixture.Project), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => (Stream)new MemoryStream(Encoding.UTF8.GetBytes(json)));
        return storage;
    }

    internal static McpTimelineToolFactory Factory(InferenceApiDbContext db, Fixture fixture, IFileStorageService storage) =>
        new(db, new FakeAccess(fixture.Project), new McpTimelineSessions(), NullLogger<McpTimelineToolFactory>.Instance, storage);

    private static async Task<JsonObject> CallAsync(McpTimelineToolFactory factory, Guid user, Guid project, string tool, Dictionary<string, object?> args)
    {
        AIFunction fn = factory.Create(new AssistantToolContext(user, project, Initiator: ExecutionInitiator.Mcp)).Single(f => f.Name == tool);
        object? raw = await fn.InvokeAsync(new AIFunctionArguments(args));
        string text = raw switch { string s => s, JsonElement e => e.GetRawText(), _ => raw?.ToString() ?? "" };
        return JsonNode.Parse(text)!.AsObject();
    }

    private static async Task<EditTimeline> StageAndApplyAsync(
        InferenceApiDbContext db, McpTimelineToolFactory factory, Guid user, Guid project, Dictionary<string, object?> args)
    {
        JsonObject staged = await CallAsync(factory, user, project, McpTimelineCatalog.PinScreen, args);
        staged["ok"]!.GetValue<bool>().Should().BeTrue(staged.ToJsonString());
        JsonObject applied = await CallAsync(factory, user, project, McpTimelineCatalog.ApplyTimelineChanges, new() { ["baseRevision"] = 1 });
        applied["ok"]!.GetValue<bool>().Should().BeTrue(applied.ToJsonString());
        EditTimelineEntity row = await db.EditTimelines.AsNoTracking().SingleAsync();
        return JsonSerializer.Deserialize<EditTimeline>(row.DocumentJson, EditTimelineJson.Options)!;
    }

    private static Dictionary<string, object?> Args(Fixture fixture, string region = "r0", string? content = null) => new()
    {
        ["region"] = region,
        ["anchor"] = "i1",
        ["content"] = content ?? $"ProjectFile:{fixture.ContentFile}"
    };

    [Fact]
    public async Task PinScreen_writes_intent_only_and_never_geometry()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        Fixture fixture = await SeedAsync(db, project);

        EditTimeline document = await StageAndApplyAsync(db, Factory(db, fixture, ArtifactStorage(fixture).Object), user, project, Args(fixture));

        InsertClip insert = document.Tracks.SelectMany(t => t.Items).OfType<InsertClip>().Single();
        insert.InsertIntent.Should().NotBeNull();
        insert.Quad.Should().BeNull("an intent insert carries no explicit geometry");
        insert.Surface.Should().BeNull();
        insert.Plates.Should().BeNull("an intent insert carries no explicit plates");
        insert.AssetRef.Should().BeNull("the content is named by the intent, not by an asset ref");
        insert.RecordIn.Should().Be(6);
        insert.RecordOut.Should().Be(54);

        InsertIntent intent = insert.InsertIntent!;
        intent.MediaRef.Should().Be($"ProjectFile:{fixture.VideoFile}");
        intent.RegionId.Should().Be("r0");
        intent.Content.Kind.Should().Be(InsertContentRef.ProjectFileKind);
        intent.Content.ProjectFileId.Should().Be(fixture.ContentFile);
        intent.Surface.Should().Be("auto");
        intent.Matte.Should().Be("inherit");
        intent.Reflections.Should().Be("inherit");
    }

    [Fact]
    public async Task A_curved_plate_pinned_by_intent_resolves_to_the_compiles_own_surface_matte_and_reflections()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        Fixture fixture = await SeedAsync(db, project);

        EditTimeline document = await StageAndApplyAsync(db, Factory(db, fixture, ArtifactStorage(fixture).Object), user, project, Args(fixture));
        InsertClip staged = document.Tracks.SelectMany(t => t.Items).OfType<InsertClip>().Single();
        InsertIntent intent = staged.InsertIntent!;

        InsertIntentStage.Outcome outcome = await InsertIntentStage.ApplyAsync(
            document, Resolver(fixture), RenderContext(fixture, intent), CancellationToken.None);
        InsertClip resolved = outcome.Document.Tracks.SelectMany(t => t.Items).OfType<InsertClip>().Single();

        ResolvedScreenInsert compile = await CompileResolveAsync(intent, fixture);

        compile.Mesh.Should().NotBeNull("the tracked plate measures curved");
        resolved.Surface.Should().NotBeNull("a flat-only implementation would leave the curved plate flat and fail here");
        resolved.Surface!.Columns.Should().Be(compile.Mesh!.Cols + 1);
        resolved.Surface.Rows.Should().Be(compile.Mesh.Rows + 1);
        resolved.Surface.Should().BeEquivalentTo(ExpectedSurface(compile, fixture.Artifact.Media), "the intent must resolve to exactly the compile's mesh");

        compile.Matte.Should().NotBeNull("the plate has a keyed silhouette matte");
        resolved.Matte.Should().NotBeNull();
        resolved.Matte!.Color.Should().Be($"#{compile.Matte!.R:X2}{compile.Matte.G:X2}{compile.Matte.B:X2}");
        resolved.Matte.Similarity.Should().Be(compile.Matte.Similarity);
        resolved.Matte.Blend.Should().Be(compile.Matte.Blend);

        resolved.Reflections.Should().Be(new InsertReflections(1, 0), "the compile transfers reflections with strength 1 and blur 0");
    }

    [Fact]
    public async Task A_flat_plate_stays_flat()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        Fixture fixture = await SeedAsync(db, project);
        Dictionary<string, object?> args = Args(fixture);
        args["surface"] = "flat";

        EditTimeline document = await StageAndApplyAsync(db, Factory(db, fixture, ArtifactStorage(fixture).Object), user, project, args);
        InsertIntent intent = document.Tracks.SelectMany(t => t.Items).OfType<InsertClip>().Single().InsertIntent!;

        InsertIntentStage.Outcome outcome = await InsertIntentStage.ApplyAsync(
            document, Resolver(fixture), RenderContext(fixture, intent), CancellationToken.None);
        InsertClip resolved = outcome.Document.Tracks.SelectMany(t => t.Items).OfType<InsertClip>().Single();

        resolved.Surface.Should().BeNull("the caller asked for a flat plate");
        resolved.Quad.Should().NotBeNull();
    }

    [Fact]
    public async Task A_reversed_clip_pins_to_the_mirrored_record_window_and_still_resolves_the_curved_plate()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        Fixture fixture = await SeedAsync(db, project, reverse: true);

        EditTimeline document = await StageAndApplyAsync(db, Factory(db, fixture, ArtifactStorage(fixture).Object), user, project, Args(fixture));
        InsertClip staged = document.Tracks.SelectMany(t => t.Items).OfType<InsertClip>().Single();
        InsertIntent intent = staged.InsertIntent!;

        staged.RecordIn.Should().Be(126, "the reversed clip plays its 6 s window from the high edge, so 1.8 s in source is 4.2 s in");
        staged.RecordOut.Should().Be(174);

        InsertIntentStage.Outcome outcome = await InsertIntentStage.ApplyAsync(
            document, Resolver(fixture), RenderContext(fixture, intent), CancellationToken.None);
        InsertClip resolved = outcome.Document.Tracks.SelectMany(t => t.Items).OfType<InsertClip>().Single();
        ResolvedScreenInsert compile = await CompileResolveAsync(intent, fixture);

        compile.Mesh.Should().NotBeNull();
        resolved.Surface.Should().NotBeNull("a reversed clip must not flatten the curved plate");
        resolved.Surface.Should().BeEquivalentTo(ExpectedSurface(compile, fixture.Artifact.Media), "the intent resolves to exactly the compile's mesh");
    }

    [Fact]
    public async Task A_held_clip_pins_over_its_record_window_and_resolves_the_curved_plate()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        Fixture fixture = await SeedAsync(db, project, hold: true, sourceIn: 30);

        EditTimeline document = await StageAndApplyAsync(db, Factory(db, fixture, ArtifactStorage(fixture).Object), user, project, Args(fixture));
        InsertClip staged = document.Tracks.SelectMany(t => t.Items).OfType<InsertClip>().Single();
        InsertIntent intent = staged.InsertIntent!;

        staged.RecordIn.Should().Be(0, "a held clip repeats one frame for its own record window");
        staged.RecordOut.Should().Be(180);

        InsertIntentStage.Outcome outcome = await InsertIntentStage.ApplyAsync(
            document, Resolver(fixture), RenderContext(fixture, intent), CancellationToken.None);
        InsertClip resolved = outcome.Document.Tracks.SelectMany(t => t.Items).OfType<InsertClip>().Single();
        ResolvedScreenInsert compile = await CompileResolveAsync(intent, fixture);

        compile.Mesh.Should().NotBeNull();
        resolved.Surface.Should().NotBeNull("a held clip must not flatten the curved plate");
        resolved.Surface.Should().BeEquivalentTo(ExpectedSurface(compile, fixture.Artifact.Media), "the intent resolves to exactly the compile's mesh");
    }

    [Fact]
    public async Task A_held_clip_whose_frame_is_outside_the_region_is_refused_and_stages_nothing()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        Fixture fixture = await SeedAsync(db, project, hold: true, sourceIn: 60);

        JsonObject answer = await CallAsync(Factory(db, fixture, ArtifactStorage(fixture).Object), user, project,
            McpTimelineCatalog.PinScreen, Args(fixture));

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["error"]!.ToString().Should().Be("region_outside_clip");
        answer["message"]!.ToString().Should().Contain("held frame");
        (await db.EditTimelineChangeSets.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_step_content_reference_is_refused_at_write_with_its_own_sentence()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        Fixture fixture = await SeedAsync(db, project);

        JsonObject answer = await CallAsync(Factory(db, fixture, ArtifactStorage(fixture).Object), user, project,
            McpTimelineCatalog.PinScreen, Args(fixture, content: "Step:2"));

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["error"]!.ToString().Should().Be("step_content");
        string message = answer["message"]!.ToString();
        message.Should().Contain("Step:2", "the refusal names the step reference");
        message.Should().Contain("no run step history");
        message.Should().Contain("project file").And.Contain("step result");
        (await db.EditTimelineChangeSets.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task An_unknown_region_is_its_own_sentence_and_stages_nothing()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        Fixture fixture = await SeedAsync(db, project);

        JsonObject answer = await CallAsync(Factory(db, fixture, ArtifactStorage(fixture).Object), user, project,
            McpTimelineCatalog.PinScreen, Args(fixture, region: "r9"));

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["error"]!.ToString().Should().Be("unknown_region");
        answer["message"]!.ToString().Should().Contain("not in this clip's analysis");
        (await db.EditTimelineChangeSets.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_clip_with_no_analysis_is_its_own_sentence_and_stages_nothing()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        Fixture fixture = await SeedAsync(db, project, analyse: false);

        JsonObject answer = await CallAsync(Factory(db, fixture, ArtifactStorage(fixture).Object), user, project,
            McpTimelineCatalog.PinScreen, Args(fixture));

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["error"]!.ToString().Should().Be("no_analysis");
        answer["message"]!.ToString().Should().Contain("not been analysed for tracked screens");
        (await db.EditTimelineChangeSets.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_region_tracked_on_another_video_is_refused_and_stages_nothing()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        Fixture fixture = await SeedAsync(db, project, foreignRegion: true);

        JsonObject answer = await CallAsync(Factory(db, fixture, ArtifactStorage(fixture).Object), user, project,
            McpTimelineCatalog.PinScreen, Args(fixture, region: "r1"));

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["error"]!.ToString().Should().Be("unknown_region", "r1 is tracked on the artifact's other source, not this clip's video");
        answer["message"]!.ToString().Should().Contain("not in this clip's analysis");
        (await db.EditTimelineChangeSets.CountAsync()).Should().Be(0);
    }

    private sealed record StepFixture(
        Guid Project, Guid ContentFile, Guid MediaResult, Guid ClipId, Guid TimelineId, VideoAnalysisArtifact Artifact);

    private static string StepArtifactKey(Guid project) => ArtifactKey(project);

    private static VideoAnalysisArtifact StepArtifact(Guid mediaResult, string storageKey)
    {
        VideoAnalysisMedia media = new(6.0, Fps, 1, W, H, "h264", null);
        VideoInsertEdgeBows bows = new(0.05, 0, 0, 0, 0, 0, 0, 0);
        VideoInsertSurfaceQuad surface = new(0.25, 0.22, 0.75, 0.22, 0.25, 0.78, 0.75, 0.78);
        VideoInsertRegionTrack track = new(
            "r0", "s1", 0.2, 1.8,
            [
                new VideoInsertQuadKeyframe(0.2, 0.25, 0.22, 0.75, 0.22, 0.25, 0.78, 0.75, 0.78, bows, surface),
                new VideoInsertQuadKeyframe(1.8, 0.25, 0.22, 0.75, 0.22, 0.25, 0.78, 0.75, 0.78, bows, surface)
            ],
            0.95, 0.2, 16.0 / 9.0, "Static", "green",
            SourceIndex: 0, MeanCurvature: 0.0,
            ChromaKey: new VideoInsertChromaKey(0, 255, 0, 0.3, 0.1, 0.9));
        return new VideoAnalysisArtifact(
            2, media, [], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, storageKey, media, StepResultId: mediaResult)],
            InsertRegions: [track],
            OfferedInsertRegionIds: ["r0"]);
    }

    private static async Task<StepFixture> SeedStepResultAsync(
        InferenceApiDbContext db, Guid project, bool held = false, bool foreign = false)
    {
        Project row = new() { Id = project, Name = "P", OrganizationId = Guid.Empty };
        db.Projects.Add(row);
        Guid contentFile = Guid.NewGuid(), mediaResult = Guid.NewGuid(), analyseResult = Guid.NewGuid(),
            timelineId = Guid.NewGuid(), clipId = Guid.NewGuid(), executionId = Guid.NewGuid(), analyseStepId = Guid.NewGuid();
        string outputKey = $"projects/{project}/outputFiles/step.mp4";
        VideoAnalysisArtifact artifact = StepArtifact(mediaResult, outputKey);

        db.ProjectFiles.Add(new ProjectFile
        {
            Id = contentFile,
            ProjectId = project,
            Project = row,
            OriginalFileName = "slide.mp4",
            StorageKey = $"projects/{project}/userFiles/slide.mp4",
            MimeType = "video/mp4",
            SizeBytes = 1024,
            UploadedAt = DateTime.UtcNow
        });

        db.WorkflowExecutions.Add(new WorkflowExecution
        {
            Id = executionId,
            ProjectId = project,
            WorkflowDefinitionId = Guid.NewGuid(),
            OrganizationId = Guid.Empty,
            Status = ExecutionStatus.Passed
        });

        Guid mediaExecutionId = executionId;
        if (foreign)
        {
            Guid otherProject = Guid.NewGuid(), otherExecution = Guid.NewGuid();
            db.Projects.Add(new Project { Id = otherProject, Name = "Other", OrganizationId = Guid.Empty });
            db.WorkflowExecutions.Add(new WorkflowExecution
            {
                Id = otherExecution,
                ProjectId = otherProject,
                WorkflowDefinitionId = Guid.NewGuid(),
                OrganizationId = Guid.Empty,
                Status = ExecutionStatus.Passed
            });
            mediaExecutionId = otherExecution;
        }

        db.WorkflowSteps.Add(new WorkflowStep
        {
            Id = analyseStepId,
            WorkflowDefinitionId = Guid.NewGuid(),
            AgentDefinitionId = Guid.NewGuid(),
            StepOrder = 1,
            StepType = StepType.VideoAnalyze,
            VideoAnalyzeConfigJson = JsonSerializer.Serialize(new
            {
                source = new { kind = "StepResult", stepResultId = mediaResult },
                detectInsertRegions = true
            })
        });
        db.WorkflowStepResults.Add(new WorkflowStepResult
        {
            Id = mediaResult,
            WorkflowExecutionId = mediaExecutionId,
            WorkflowStepId = analyseStepId,
            Status = StepStatus.Completed,
            OutputStorageKey = outputKey,
            ExecutedAt = DateTime.UtcNow,
            CompletedAt = DateTime.UtcNow
        });
        db.WorkflowStepResults.Add(new WorkflowStepResult
        {
            Id = analyseResult,
            WorkflowExecutionId = executionId,
            WorkflowStepId = analyseStepId,
            ArtifactStorageKey = StepArtifactKey(project),
            ExecutedAt = DateTime.UtcNow,
            CompletedAt = DateTime.UtcNow
        });

        MediaClip clip = new(clipId, "screen", 0, 180, new AssetRef(AssetRefKind.StepResult, StepResultId: mediaResult));
        EditTimeline document = new(
            id: timelineId,
            projectId: project,
            name: "Cut",
            settings: new EditTimelineSettings(W, H, new Rational(Fps, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            tracks: [new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 100, false, true, false, false, null, [clip])],
            markers: Array.Empty<Marker>());
        db.EditTimelines.Add(new EditTimelineEntity
        {
            Id = timelineId,
            ProjectId = project,
            Name = "Cut",
            DocumentJson = JsonSerializer.Serialize(document, EditTimelineJson.Options),
            Revision = 1
        });

        if (held) row.CsamOutputHoldAt = DateTime.UtcNow.AddMinutes(1);

        await db.SaveChangesAsync();
        return new StepFixture(project, contentFile, mediaResult, clipId, timelineId, artifact);
    }

    private static Mock<IFileStorageService> StepArtifactStorage(StepFixture fixture)
    {
        string json = JsonSerializer.Serialize(fixture.Artifact, Web);
        Mock<IFileStorageService> storage = new();
        storage.Setup(s => s.DownloadAsync(fixture.Project, StepArtifactKey(fixture.Project), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => (Stream)new MemoryStream(Encoding.UTF8.GetBytes(json)));
        return storage;
    }

    private static McpTimelineToolFactory StepFactory(InferenceApiDbContext db, StepFixture fixture, IFileStorageService storage) =>
        new(db, new FakeAccess(fixture.Project), new McpTimelineSessions(), NullLogger<McpTimelineToolFactory>.Instance, storage);

    private static Dictionary<string, object?> StepArgs(StepFixture fixture) => new()
    {
        ["region"] = "r0",
        ["anchor"] = "i1",
        ["content"] = $"ProjectFile:{fixture.ContentFile}"
    };

    [Fact]
    public async Task A_step_result_source_reads_its_screens_and_pins_the_intent_to_that_result()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        StepFixture fixture = await SeedStepResultAsync(db, project);

        JsonObject staged = await CallAsync(StepFactory(db, fixture, StepArtifactStorage(fixture).Object), user, project,
            McpTimelineCatalog.PinScreen, StepArgs(fixture));
        staged["ok"]!.GetValue<bool>().Should().BeTrue(staged.ToJsonString());
        JsonObject applied = await CallAsync(StepFactory(db, fixture, StepArtifactStorage(fixture).Object), user, project,
            McpTimelineCatalog.ApplyTimelineChanges, new() { ["baseRevision"] = 1 });
        applied["ok"]!.GetValue<bool>().Should().BeTrue(applied.ToJsonString());

        EditTimelineEntity row = await db.EditTimelines.AsNoTracking().SingleAsync();
        EditTimeline document = JsonSerializer.Deserialize<EditTimeline>(row.DocumentJson, EditTimelineJson.Options)!;
        InsertIntent intent = document.Tracks.SelectMany(t => t.Items).OfType<InsertClip>().Single().InsertIntent!;

        intent.MediaRef.Should().Be($"StepResult:{fixture.MediaResult:D}", "the analysed media is a step result, named as such");
        intent.RegionId.Should().Be("r0");
        intent.Content.ProjectFileId.Should().Be(fixture.ContentFile);
    }

    [Fact]
    public async Task A_held_step_result_is_absent_to_PinScreen_and_stages_nothing()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        StepFixture fixture = await SeedStepResultAsync(db, project, held: true);

        JsonObject answer = await CallAsync(StepFactory(db, fixture, StepArtifactStorage(fixture).Object), user, project,
            McpTimelineCatalog.PinScreen, StepArgs(fixture));

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["error"]!.ToString().Should().Be("not_found", "the project content gate answers a held result as absent");
        (await db.EditTimelineChangeSets.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_step_result_of_another_project_is_refused_as_unknown_media_even_with_a_key_under_this_projects_prefix()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        StepFixture fixture = await SeedStepResultAsync(db, project, foreign: true);

        JsonObject answer = await CallAsync(StepFactory(db, fixture, StepArtifactStorage(fixture).Object), user, project,
            McpTimelineCatalog.PinScreen, StepArgs(fixture));

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["error"]!.ToString().Should().Be("unknown_media", "the result exists, but in another project, so the project scope refuses it");
        answer["message"]!.ToString().Should().Contain("not in this project");
        (await db.EditTimelineChangeSets.CountAsync()).Should().Be(0);
    }

    private static IMediaWorkspace Workspace()
    {
        Mock<IMediaWorkspace> workspace = new();
        workspace.Setup(w => w.StageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        workspace.Setup(w => w.MaterializeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string path, CancellationToken _) => path);
        return workspace.Object;
    }

    private static IProjectFileWorkspace ProjectFiles(Fixture fixture)
    {
        Mock<IProjectFileWorkspace> files = new();
        files.Setup(f => f.ListFilesAsync(fixture.Project, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ProjectWorkspaceFile(
                    fixture.ContentFile, fixture.Project, "slide.mp4", null, "userFiles",
                    $"projects/{fixture.Project}/userFiles/slide.mp4", "video/mp4", 1024, DateTime.UnixEpoch, null)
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
            .ReturnsAsync(new VideoToolResult(0, " perspective alphamerge ", string.Empty, false));
        return runner.Object;
    }

    private static ScreenInsertResolver Resolver(Fixture fixture) => new(
        ProjectFiles(fixture),
        new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
        Probe(), Runner(), Options.Create(new VideoEditingOptions()), NullLogger<ScreenInsertResolver>.Instance);

    private static InsertIntentRenderContext RenderContext(Fixture fixture, InsertIntent intent)
    {
        AssetRef contentRef = TimelineAssetReferences.IntentContentRef(intent.Content)!;
        return new InsertIntentRenderContext(
            new Dictionary<string, InsertIntentAnalysis> { [intent.MediaRef] = new(fixture.Artifact, fixture.Artifact.Media) },
            Workspace(), fixture.Project, Guid.NewGuid(), 1, [],
            new Dictionary<AssetRef, LocalAsset>
            {
                [contentRef] = new("/slide.mp4", "slide|1", new MediaProbeResult(2, Fps, 1, W, H, "h264", null, null))
            });
    }

    private static async Task<ResolvedScreenInsert> CompileResolveAsync(InsertIntent intent, Fixture fixture)
    {
        VideoInsertRegionTrack track = fixture.Artifact.InsertRegions!.Single();
        VideoCompileStepExecutor.ResolvedSpan span = new(
            track.StartSec, track.EndSec, track.StartSec, track.EndSec, 6, 54, track.SourceIndex);
        OutputTimeline timeline = OutputTimeline.Build([span], []);
        VideoCompileStepConfig config = new(1, new ExtractInputRef(ExtractInputSource.Previous), 0)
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
        ScreenInsertResolution resolution = await Resolver(fixture).ResolveAsync(
            new ScreenInsertResolutionRequest(
                config, fixture.Artifact, timeline, Workspace(), fixture.Artifact.Media, fixture.Project, Guid.NewGuid(), 1, [],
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
}

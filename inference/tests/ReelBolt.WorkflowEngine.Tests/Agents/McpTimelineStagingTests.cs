using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using Moq;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Agents;

/// <summary>T-006: every publishable timeline tool compiles to ops that change the document once its set is applied.</summary>
public sealed class McpTimelineStagingTests
{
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

    internal sealed record Fixture(Guid TimelineId, Guid VideoFile, Guid AudioFile, Guid ClipId);

    internal static async Task<Fixture> SeedAsync(InferenceApiDbContext db, Guid project)
    {
        Project row = new() { Id = project, Name = "P", OrganizationId = Guid.Empty };
        db.Projects.Add(row);
        Guid videoFile = Guid.NewGuid(), audioFile = Guid.NewGuid();
        db.ProjectFiles.Add(new ProjectFile
        {
            Id = videoFile,
            ProjectId = project,
            Project = row,
            OriginalFileName = "speech.mp4",
            StorageKey = $"projects/{project}/speech.mp4",
            MimeType = "video/mp4",
            SizeBytes = 1,
            UploadedAt = DateTime.UtcNow
        });
        db.ProjectFiles.Add(new ProjectFile
        {
            Id = audioFile,
            ProjectId = project,
            Project = row,
            OriginalFileName = "score.mp3",
            StorageKey = $"projects/{project}/score.mp3",
            MimeType = "audio/mpeg",
            SizeBytes = 1,
            UploadedAt = DateTime.UtcNow
        });
        Guid timelineId = Guid.NewGuid();
        Guid clipId = Guid.NewGuid();
        MediaClip clip = new(clipId, "speech", 0, 120, new AssetRef(AssetRefKind.ProjectFile, videoFile), 0, 1.0, true, null);
        EditTimeline document = new(
            id: timelineId,
            projectId: project,
            name: "Cut",
            settings: new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            tracks: [new Track(EditTimelineSeeder.TrackId("V1"), TrackKind.Video, "Video", null, 100, false, true, false, false, null, [clip])],
            markers: Array.Empty<Marker>());
        db.EditTimelines.Add(new EditTimelineEntity
        {
            Id = timelineId,
            ProjectId = project,
            Name = "Cut",
            DocumentJson = JsonSerializer.Serialize(document, EditTimelineJson.Options),
            Revision = 1
        });
        await db.SaveChangesAsync();
        return new Fixture(timelineId, videoFile, audioFile, clipId);
    }

    private static async Task<JsonObject> CallAsync(McpTimelineToolFactory factory, Guid user, Guid project, string tool, Dictionary<string, object?> args)
    {
        AIFunction fn = factory.Create(new AssistantToolContext(user, project, Initiator: ExecutionInitiator.Mcp)).Single(f => f.Name == tool);
        object? raw = await fn.InvokeAsync(new AIFunctionArguments(args));
        string text = raw switch { string s => s, JsonElement e when e.ValueKind == JsonValueKind.String => e.GetString()!, JsonElement e => e.GetRawText(), _ => raw?.ToString() ?? "" };
        return JsonNode.Parse(text)!.AsObject();
    }

    private static async Task<(EditTimeline Document, JsonObject Applied)> StageAndApplyAsync(
        InferenceApiDbContext db, Guid user, Guid project, string tool, Dictionary<string, object?> args)
    {
        McpTimelineToolFactory factory = new(
            db, new FakeAccess(project), new McpTimelineSessions(), NullLogger<McpTimelineToolFactory>.Instance,
            new Mock<IFileStorageService>().Object);
        return await StageAndApplyAsync(db, factory, user, project, tool, args);
    }

    private static async Task<(EditTimeline Document, JsonObject Applied)> StageAndApplyAsync(
        InferenceApiDbContext db, McpTimelineToolFactory factory, Guid user, Guid project, string tool, Dictionary<string, object?> args)
    {
        JsonObject staged = await CallAsync(factory, user, project, tool, args);
        staged["ok"]!.GetValue<bool>().Should().BeTrue(staged.ToJsonString());

        JsonObject applied = await CallAsync(factory, user, project, McpTimelineCatalog.ApplyTimelineChanges, new() { ["baseRevision"] = 1 });
        applied["ok"]!.GetValue<bool>().Should().BeTrue(applied.ToJsonString());
        applied["revision"]!.GetValue<int>().Should().Be(2);

        EditTimelineEntity row = await db.EditTimelines.AsNoTracking().SingleAsync();
        return (JsonSerializer.Deserialize<EditTimeline>(row.DocumentJson, EditTimelineJson.Options)!, applied);
    }

    private static string AnalysisKey(Guid project) => $"projects/{project}/agentFiles/video-analysis/analysis.json";

    internal static async Task<Guid> SeedAnalysisAsync(InferenceApiDbContext db, Guid project, Guid videoFile)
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
            StepType = StepType.VideoAnalyze
        });
        db.WorkflowStepResults.Add(new WorkflowStepResult
        {
            Id = resultId,
            WorkflowExecutionId = executionId,
            WorkflowStepId = stepId,
            ArtifactStorageKey = AnalysisKey(project),
            ExecutedAt = DateTime.UtcNow,
            CompletedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        return resultId;
    }

    internal static string ArtifactJson(Guid videoFile) =>
        JsonSerializer.Serialize(new
        {
            sources = new[]
            {
                new
                {
                    sourceIndex = 0,
                    storageKey = "source.mp4",
                    media = new { durationSec = 6.0, fpsNum = 30, fpsDen = 1, width = 3840, height = 2160 },
                    projectFileId = videoFile,
                    decodeGeometry = VideoAnalysisSourceInfo.UprightGeometry
                }
            },
            segmentationTracks = new[]
            {
                new
                {
                    id = "g1",
                    sourceIndex = 0,
                    prompt = "the car",
                    startSec = 0.0,
                    endSec = 5.0,
                    frameCount = 150,
                    fps = 30.0,
                    coverage = 0.5,
                    confidence = 0.9,
                    maskStorageKey = "masks/g1.mp4",
                    maskContentHash = "hash",
                    model = "test",
                    boxKeyframes = new[]
                    {
                        new { timeSec = 0.0, x = 0.1, y = 0.2, w = 0.3, h = 0.4 },
                        new { timeSec = 1.0, x = 0.2, y = 0.2, w = 0.3, h = 0.4 },
                        new { timeSec = 2.0, x = 0.3, y = 0.2, w = 0.3, h = 0.4 },
                        new { timeSec = 3.0, x = 0.4, y = 0.2, w = 0.3, h = 0.4 },
                        new { timeSec = 4.0, x = 0.5, y = 0.2, w = 0.3, h = 0.4 },
                        new { timeSec = 5.0, x = 0.6, y = 0.2, w = 0.3, h = 0.4 }
                    }
                }
            }
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    internal static Mock<IFileStorageService> ArtifactStorage(Guid project, string artifactJson)
    {
        Mock<IFileStorageService> storage = new();
        storage.Setup(s => s.DownloadAsync(project, AnalysisKey(project), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => (Stream)new MemoryStream(System.Text.Encoding.UTF8.GetBytes(artifactJson)));
        return storage;
    }

    [Fact]
    public async Task PlaceMusic_adds_a_music_clip_with_gain_keys()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        await SeedAsync(db, project);

        (EditTimeline document, _) = await StageAndApplyAsync(db, user, project, "PlaceMusic",
            new() { ["track"] = "x1", ["anchor"] = "i1", ["intensity"] = "Feature", ["ducking"] = "Normal", ["fit"] = "LoopToFit" });

        Track music = document.Tracks.Single(t => t.Name == "Music");
        MediaClip clip = music.Items.OfType<MediaClip>().Single();
        clip.AssetRef.ProjectFileId.Should().NotBeNull();
        clip.RecordOut.Should().Be(120);
        clip.GainDb.Should().NotBeNull();
        clip.GainDb!.Keys.Should().HaveCount(2).And.OnlyContain(k => k.Value < 0);
    }

    [Fact]
    public async Task AddGraphicAsset_adds_a_graphic_clip_from_a_project_file()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        Fixture fixture = await SeedAsync(db, project);

        (EditTimeline document, _) = await StageAndApplyAsync(db, user, project, "AddGraphicAsset",
            new() { ["asset"] = "i1", ["anchor"] = "i1", ["kind"] = "Callout" });

        Track graphics = document.Tracks.Single(t => t.Name == "Graphics");
        MediaClip clip = graphics.Items.OfType<MediaClip>().Single();
        clip.AssetRef.Kind.Should().Be(AssetRefKind.ProjectFile);
        clip.AssetRef.ProjectFileId.Should().Be(fixture.VideoFile);
        clip.Intent!.Kind.Should().Be("title");
    }

    [Fact]
    public async Task AddMove_writes_transform_keys_on_the_anchor_clip()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        Fixture fixture = await SeedAsync(db, project);

        (EditTimeline document, _) = await StageAndApplyAsync(db, user, project, "AddMove",
            new() { ["move"] = "PunchIn", ["anchor"] = "i1", ["intensity"] = "Strong", ["length"] = "Medium" });

        MediaClip clip = document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Single(c => c.Id == fixture.ClipId);
        clip.Transform.Should().NotBeNull();
        clip.Transform!.Scale.Should().NotBeNull();
        clip.Transform.Scale!.Keys.Should().HaveCount(4, "a punch-in is the engine's snap, hold and release keyframes");
        clip.Transform.Scale.Keys![^1].Value.Should().Be(1.0);
        clip.Transform.Scale.Keys[^2].Value.Should().Be(EventMoveKeyframes.PeakZoom(EventMoveIntensity.Strong));
    }

    private sealed class MoveAnchors(AssetRef asset) : ITimelineAnchors
    {
        public EditTimelineSettings? Settings => null;

        public AnchorSpan? Resolve(string id) => id == "e0" ? new AnchorSpan(AnchorDomain.Source, 0, 4, 0) : null;

        public AnchorAsset? SourceAsset(int sourceIndex) => sourceIndex == 0 ? new AnchorAsset(asset, 120) : null;

        public AnchorAsset? Asset(string id) => null;

        public IReadOnlyList<AnchorAsset> KnownAssets => [];
    }

    [Fact]
    public async Task AddMove_writes_the_same_transform_as_the_engine_fold()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        Guid timelineId = Guid.NewGuid(), clipId = Guid.NewGuid(), videoFile = Guid.NewGuid();
        AssetRef asset = new(AssetRefKind.ProjectFile, videoFile);
        Project row = new() { Id = project, Name = "P", OrganizationId = Guid.Empty };
        db.Projects.Add(row);
        db.ProjectFiles.Add(new ProjectFile
        {
            Id = videoFile,
            ProjectId = project,
            Project = row,
            OriginalFileName = "speech.mp4",
            StorageKey = $"projects/{project}/speech.mp4",
            MimeType = "video/mp4",
            SizeBytes = 1,
            UploadedAt = DateTime.UtcNow
        });
        EditTimelineSettings settings = new(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);
        MediaClip clip = new(clipId, "speech", 0, 120, asset, 0, 1.0, true, null);
        Guid trackId = new(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes("track:V1")));
        EditTimeline seed = new(timelineId, project, "Cut", settings,
            [new Track(trackId, TrackKind.Video, "V1", null, 100, false, true, false, false, null, [clip])], [], null, null, null);
        db.EditTimelines.Add(new EditTimelineEntity
        {
            Id = timelineId,
            ProjectId = project,
            Name = "Cut",
            DocumentJson = JsonSerializer.Serialize(seed, EditTimelineJson.Options),
            Revision = 1
        });
        await db.SaveChangesAsync();

        (EditTimeline line, _) = await StageAndApplyAsync(db, user, project, "AddMove",
            new() { ["move"] = "PunchIn", ["anchor"] = "i1", ["intensity"] = "Strong" });

        TimelineAction action = new(TimelineActionKind.AddMove, TimelineLane.Motion, ["e0"],
            new Dictionary<string, string> { ["move"] = "punchin", ["intensity"] = "strong" }, "", "", nameof(ReelBolt.Shared.Data.Models.StepType.VideoCompile), Guid.NewGuid());
        TimelineBatch batch = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, [action]);
        TimelineFoldResult folded = new TimelineFold(new TimelinePrimitives(), new MoveAnchors(asset)).Fold(seed, [batch]);

        MediaClip byApi = line.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Single();
        MediaClip byEngine = folded.Document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Single();
        folded.Dropped.Should().BeEmpty(folded.Refusal?.ToString());
        JsonNode.DeepEquals(
            JsonSerializer.SerializeToNode(byApi.Transform, EditTimelineJson.Options),
            JsonSerializer.SerializeToNode(byEngine.Transform, EditTimelineJson.Options))
            .Should().BeTrue("the MCP host reuses the engine fold's move keyframes");
    }

    [Fact]
    public async Task AddRamp_sets_the_speed_ramp_and_the_mean_rate()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        Fixture fixture = await SeedAsync(db, project);

        (EditTimeline document, _) = await StageAndApplyAsync(db, user, project, "AddRamp",
            new() { ["span"] = "i1", ["ramp"] = "SlowMo", ["intensity"] = "Normal", ["length"] = "Medium" });

        MediaClip clip = document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Single(c => c.Id == fixture.ClipId);
        clip.PlaybackRate.Should().BeApproximately(0.75, 0.001);
        clip.SpeedRamp.Should().NotBeNull();
        clip.SpeedRamp!.FromRate.Should().Be(0.5);
        clip.SpeedRamp.ToRate.Should().Be(1.0);
    }

    [Fact]
    public async Task AddFlash_adds_a_flash_generator_over_the_anchor()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        await SeedAsync(db, project);

        (EditTimeline document, _) = await StageAndApplyAsync(db, user, project, "AddFlash",
            new() { ["anchor"] = "i1", ["intensity"] = "Strong", ["length"] = "Short", ["colour"] = "Warm" });

        Track flashTrack = document.Tracks.Single(t => t.Name == "Flash");
        GeneratorClip flash = flashTrack.Items.OfType<GeneratorClip>().Single();
        flash.GeneratorType.Should().Be("flash");
        flash.RecordOut.Should().BeGreaterThan(flash.RecordIn);
        flash.Opacity.Should().NotBeNull();
        flash.Opacity!.Keys.Should().NotBeEmpty();
    }

    [Fact]
    public async Task FollowSubject_writes_the_follow_path_as_transform_keys()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        Fixture fixture = await SeedAsync(db, project);
        await SeedAnalysisAsync(db, project, fixture.VideoFile);
        McpTimelineToolFactory factory = new(
            db, new FakeAccess(project), new McpTimelineSessions(), NullLogger<McpTimelineToolFactory>.Instance,
            ArtifactStorage(project, ArtifactJson(fixture.VideoFile)).Object);

        (EditTimeline document, _) = await StageAndApplyAsync(db, factory, user, project, "FollowSubject",
            new() { ["subject"] = "g1", ["anchor"] = "i1" });

        MediaClip clip = document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Single(c => c.Id == fixture.ClipId);
        clip.Transform.Should().NotBeNull();
        Keyframed<double>? positionX = clip.Transform!.PositionX;
        positionX.Should().NotBeNull();
        positionX!.Keys.Should().NotBeNull();
        positionX.Keys!.Should().HaveCountGreaterThan(1);
        positionX.Keys.Select(k => k.Frame).Should().BeInAscendingOrder().And.OnlyContain(f => f >= clip.RecordIn && f < clip.RecordOut);
        positionX.Keys.Select(k => k.Value).Distinct().Should().HaveCountGreaterThan(1, "the tracked box moves, so the camera path cannot be a constant");
        clip.Transform.PositionY.Should().NotBeNull();
        clip.Transform.Scale.Should().NotBeNull();
        clip.Transform.Scale!.Keys.Should().OnlyContain(k => double.IsFinite(k.Value) && k.Value > 0);
    }

    [Fact]
    public async Task ApplyRegionEffect_writes_the_region_effect_with_the_analysis_mask_reference()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        Fixture fixture = await SeedAsync(db, project);
        Guid analysis = await SeedAnalysisAsync(db, project, fixture.VideoFile);
        McpTimelineToolFactory factory = new(
            db, new FakeAccess(project), new McpTimelineSessions(), NullLogger<McpTimelineToolFactory>.Instance,
            ArtifactStorage(project, ArtifactJson(fixture.VideoFile)).Object);

        (EditTimeline document, _) = await StageAndApplyAsync(db, factory, user, project, "ApplyRegionEffect",
            new() { ["region"] = "g1", ["anchor"] = "i1", ["effect"] = "blur" });

        MediaClip clip = document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Single(c => c.Id == fixture.ClipId);
        clip.RegionEffects.Should().NotBeNull();
        RegionClipEffect effect = clip.RegionEffects!.Should().ContainSingle().Subject;
        effect.Effect.Should().Be("blur");
        effect.Mask.Kind.Should().Be(ShapeMask.SegmentationKind);
        effect.Mask.AnalysisStepResultId.Should().Be(analysis);
        effect.Mask.TrackIds.Should().Equal("g1");
        effect.Strength.Should().Be(0.6);
        effect.Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task ApplyRegionEffect_on_an_unknown_effect_says_so_and_stages_nothing()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        Fixture fixture = await SeedAsync(db, project);
        await SeedAnalysisAsync(db, project, fixture.VideoFile);
        McpTimelineToolFactory factory = new(
            db, new FakeAccess(project), new McpTimelineSessions(), NullLogger<McpTimelineToolFactory>.Instance,
            ArtifactStorage(project, ArtifactJson(fixture.VideoFile)).Object);

        JsonObject answer = await CallAsync(factory, user, project, "ApplyRegionEffect",
            new() { ["region"] = "g1", ["anchor"] = "i1", ["effect"] = "smear" });

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["error"]!.ToString().Should().Be("unknown_effect");
        (await db.EditTimelineChangeSets.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task ApplyRegionEffect_on_a_region_not_in_the_analysis_says_so_and_stages_nothing()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        Fixture fixture = await SeedAsync(db, project);
        await SeedAnalysisAsync(db, project, fixture.VideoFile);
        McpTimelineToolFactory factory = new(
            db, new FakeAccess(project), new McpTimelineSessions(), NullLogger<McpTimelineToolFactory>.Instance,
            ArtifactStorage(project, ArtifactJson(fixture.VideoFile)).Object);

        JsonObject answer = await CallAsync(factory, user, project, "ApplyRegionEffect",
            new() { ["region"] = "g9", ["anchor"] = "i1", ["effect"] = "blur" });

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["error"]!.ToString().Should().Be("unknown_track");
        answer["message"]!.ToString().Should().Contain("not in this clip's analysis");
        (await db.EditTimelineChangeSets.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task FollowSubject_on_a_clip_with_no_analysis_says_so_and_stages_nothing()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        await SeedAsync(db, project);
        McpTimelineToolFactory factory = new(
            db, new FakeAccess(project), new McpTimelineSessions(), NullLogger<McpTimelineToolFactory>.Instance,
            new Mock<IFileStorageService>().Object);

        JsonObject answer = await CallAsync(factory, user, project, "FollowSubject", new() { ["subject"] = "g1", ["anchor"] = "i1" });

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["error"]!.ToString().Should().Be("no_analysis");
        answer["message"]!.ToString().Should().Contain("no video analysis");
        (await db.EditTimelineChangeSets.CountAsync()).Should().Be(0);
    }


    [Fact]
    public async Task A_move_on_an_unoffered_anchor_refuses_by_name_and_stages_nothing()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        await SeedAsync(db, project);
        McpTimelineToolFactory factory = new(
            db, new FakeAccess(project), new McpTimelineSessions(), NullLogger<McpTimelineToolFactory>.Instance,
            new Mock<IFileStorageService>().Object);

        JsonObject answer = await CallAsync(factory, user, project, "AddMove", new() { ["move"] = "PunchIn", ["anchor"] = "i9" });

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["error"]!.ToString().Should().Be("unknown_id");
        (await db.EditTimelineChangeSets.CountAsync()).Should().Be(0);
    }

    [Fact]
    public void PinScreen_is_published_in_the_catalogue_the_builder_map_and_the_classification_file()
    {
        McpTimelineCatalog.All.Should().HaveCount(31);
        McpTimelineCatalog.Contains("PinScreen").Should().BeTrue();
        McpTimelineCatalog.WriteTools.Should().Contain("PinScreen");
        McpTimelineCatalog.Annotation("PinScreen").Should().NotBeNull();

        string path = Path.Combine(AppContext.BaseDirectory, "McpListings", "mcp-tool-classification.json");
        if (!File.Exists(path))
            path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/ReelBolt.Inference.Api/Services/Assistant/McpListings/mcp-tool-classification.json"));
        JsonObject tools = JsonNode.Parse(File.ReadAllText(path))!.AsObject()["tools"]!.AsObject();
        tools.Select(t => t.Key).Should().Contain("PinScreen");

        using InferenceApiDbContext db = Db();
        McpTimelineToolFactory factory = new(
            db, new FakeAccess(Guid.NewGuid()), new McpTimelineSessions(), NullLogger<McpTimelineToolFactory>.Instance);
        IReadOnlyList<string> built = [.. factory.Create(new AssistantToolContext(Guid.NewGuid(), Guid.NewGuid(), Initiator: ExecutionInitiator.Mcp)).Select(t => t.Name)];
        built.Should().Contain(["PinScreen"]);
    }
}

using System;
using System.Collections.Generic;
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
using Moq;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Agents;

/// <summary>T-023: ApplyTimelineOps reaches the whole closed 34-op catalogue through the shared applier, validator and commit path.</summary>
public sealed class McpTimelineOpsTests
{
    private sealed class FakeAccess(Dictionary<Guid, ProjectPermission> grants) : IProjectAccessService
    {
        public Task<ProjectAccessResult> GetAsync(Guid projectId, ProjectPermission permission, CancellationToken ct)
        {
            bool ok = grants.TryGetValue(projectId, out ProjectPermission have) && (have == ProjectPermission.Edit || permission == ProjectPermission.View);
            return Task.FromResult(new ProjectAccessResult(ok ? ProjectAccessOutcome.Found : ProjectAccessOutcome.NotFound, ok ? new Project { Id = projectId } : null));
        }

        public ProjectAccessResult Get(Guid projectId, ProjectPermission permission) => GetAsync(projectId, permission, default).Result;

        public ProjectAccessOutcome AuthorizeOrganization(ProjectPermission permission) => ProjectAccessOutcome.Found;
    }

    private static readonly Guid ClipA = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid ClipB = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid TitleT = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly Guid Marker1 = Guid.Parse("44444444-4444-4444-8444-444444444444");
    private static readonly Guid TrackV2 = Guid.Parse("66666666-6666-4666-8666-666666666666");
    private static readonly Guid TrackA1 = Guid.Parse("77777777-7777-4777-8777-777777777777");
    private static readonly Guid NewTrack = Guid.Parse("88888888-8888-4888-8888-888888888888");
    private static readonly Guid NewClip = Guid.Parse("99999999-9999-4999-8999-999999999999");
    private static readonly Guid NewTransition = Guid.Parse("cccccccc-cccc-4ccc-8ccc-cccccccccccc");
    private static readonly Guid ColorGroupId = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
    private static readonly Guid SequenceId = Guid.Parse("dddddddd-dddd-4ddd-8ddd-dddddddddddd");
    private static readonly Guid BusId = Guid.Parse("eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee");

    private static InferenceApiDbContext Db() =>
        new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);

    private static McpTimelineToolFactory Factory(InferenceApiDbContext db, params Guid[] projects) =>
        new(db, new FakeAccess(projects.ToDictionary(p => p, _ => ProjectPermission.Edit)), new McpTimelineSessions(),
            NullLogger<McpTimelineToolFactory>.Instance, new Mock<IFileStorageService>().Object);

    private static async Task<(Guid TimelineId, string DocumentJson)> SeedAsync(InferenceApiDbContext db, Guid project)
    {
        Guid sourceFile = Guid.NewGuid();
        Project row = new() { Id = project, Name = "P", OrganizationId = Guid.Empty };
        db.Projects.Add(row);
        string storageKey = $"projects/{project}/shoot.mp4";
        db.ProjectFiles.Add(new ProjectFile
        {
            Id = sourceFile,
            ProjectId = project,
            Project = row,
            OriginalFileName = "shoot.mp4",
            StorageKey = storageKey,
            MimeType = "video/mp4",
            SizeBytes = 1,
            UploadedAt = DateTime.UtcNow,
        });

        MediaClip a = new(ClipA, "clip", 0, 100, new AssetRef(AssetRefKind.ProjectFile, sourceFile), SourceIn: 200, PlaybackRate: 1.0);
        MediaClip b = new(ClipB, "clip", 100, 200, new AssetRef(AssetRefKind.ProjectFile, sourceFile), SourceIn: 300, PlaybackRate: 1.0);
        TitleClip t = new(TitleT, "title", 300, 350, "T", FontSize: 40);
        EditTimeline document = new(
            id: Guid.NewGuid(),
            projectId: project,
            name: "Cut",
            settings: new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            tracks:
            [
                new Track(EditTimelineSeeder.TrackId("V1"), TrackKind.Video, "Video", null, 100, false, true, false, false, null, [a, b, t]),
                new Track(TrackV2, TrackKind.Video, "Video 2", null, 100, false, true, false, false, null, []),
                new Track(TrackA1, TrackKind.Audio, "Audio", null, 100, false, true, false, false, null, []),
            ],
            markers: [new Marker(Marker1, 10, "m", null, null, null)]);

        Guid timelineId = document.Id;
        string json = JsonSerializer.Serialize(document, EditTimelineJson.Options);
        db.EditTimelines.Add(new EditTimelineEntity { Id = timelineId, ProjectId = project, Name = "Cut", DocumentJson = json, Revision = 1 });
        await db.SaveChangesAsync();
        return (timelineId, json);
    }

    private static async Task<JsonObject> CallAsync(McpTimelineToolFactory factory, Guid user, Guid project, string tool, Dictionary<string, object?> args)
    {
        AIFunction fn = factory.Create(new AssistantToolContext(user, project, Initiator: ExecutionInitiator.Mcp))
            .Single(f => f.Name == tool);
        object? raw = await fn.InvokeAsync(new AIFunctionArguments(args));
        string text = raw switch
        {
            string s => s,
            JsonElement e when e.ValueKind == JsonValueKind.String => e.GetString()!,
            JsonElement e => e.GetRawText(),
            _ => raw?.ToString() ?? "",
        };
        return JsonNode.Parse(text)!.AsObject();
    }

    private static JsonObject ItemNode(Item item) => (JsonObject)JsonSerializer.SerializeToNode(item, EditTimelineJson.Options)!;

    private static JsonObject TrackNode(Guid id, TrackKind kind, string name, IReadOnlyList<Item>? items = null) =>
        (JsonObject)JsonSerializer.SerializeToNode(
            new Track(id, kind, name, null, 100, false, true, false, false, null, items ?? []), EditTimelineJson.Options)!;

    private static JsonArray OpsArray(IEnumerable<JsonObject> ops) => [.. ops.Select(o => (JsonNode)o.DeepClone())];

    private static JsonObject SetKeyframe(long frame, double value) => new()
    {
        ["type"] = "setKeyframe",
        ["target"] = new JsonObject { ["itemId"] = ClipA.ToString() },
        ["param"] = "gainDb",
        ["frame"] = frame,
        ["value"] = value,
        ["interp"] = "linear",
    };

    private static JsonObject AddTransitionOp() => new()
    {
        ["type"] = "addTransition",
        ["afterItemId"] = ClipA.ToString(),
        ["transition"] = new JsonObject
        {
            ["id"] = NewTransition.ToString(),
            ["name"] = "dissolve",
            ["transitionType"] = "dissolve",
            ["easing"] = "linear",
        },
        ["framesBefore"] = 5,
        ["framesAfter"] = 5,
    };

    private static List<JsonObject> OpsFor(string op)
    {
        JsonObject simple = new() { ["type"] = op };
        switch (op)
        {
            case "insert":
                simple["trackId"] = EditTimelineSeeder.TrackId("V1").ToString();
                simple["index"] = 3;
                simple["item"] = ItemNode(new TitleClip(NewClip, "inserted", 350, 400, "N", FontSize: 40));
                break;
            case "overwrite":
                simple["itemId"] = TitleT.ToString();
                simple["item"] = ItemNode(new TitleClip(TitleT, "title", 300, 360, "changed", FontSize: 40));
                break;
            case "lift":
            case "extract":
            case "join":
                simple["itemId"] = op == "join" ? ClipA.ToString() : TitleT.ToString();
                break;
            case "trim":
                simple["itemId"] = TitleT.ToString();
                simple["edge"] = "out";
                simple["mode"] = "ripple";
                simple["deltaFrames"] = 10;
                break;
            case "blade":
                simple["itemId"] = ClipA.ToString();
                simple["atFrame"] = 50;
                simple["newItemId"] = NewClip.ToString();
                break;
            case "deleteGap":
                simple["trackId"] = EditTimelineSeeder.TrackId("V1").ToString();
                simple["atFrame"] = 250;
                break;
            case "closeGaps":
                simple["trackId"] = EditTimelineSeeder.TrackId("V1").ToString();
                break;
            case "move":
                simple["itemId"] = TitleT.ToString();
                simple["toTrackId"] = TrackV2.ToString();
                simple["toRecordIn"] = 0;
                break;
            case "setProperty":
                simple["itemId"] = TitleT.ToString();
                simple["key"] = "name";
                simple["value"] = "renamed";
                break;
            case "addMarker":
                simple["marker"] = new JsonObject { ["id"] = NewClip.ToString(), ["frame"] = 20, ["name"] = "m2" };
                break;
            case "setMarker":
                simple["markerId"] = Marker1.ToString();
                simple["patch"] = new JsonObject { ["name"] = "renamed" };
                break;
            case "removeMarker":
                simple["markerId"] = Marker1.ToString();
                break;
            case "append":
                simple["trackId"] = TrackV2.ToString();
                simple["item"] = ItemNode(new TitleClip(NewClip, "appended", 900, 940, "A", FontSize: 40));
                break;
            case "replace":
                simple["itemId"] = TitleT.ToString();
                simple["item"] = ItemNode(new TitleClip(NewClip, "replacement", 900, 950, "R", FontSize: 40));
                break;
            case "fitToFill":
                simple["itemId"] = TitleT.ToString();
                simple["recordIn"] = 300;
                simple["recordOut"] = 400;
                break;
            case "placeOnTop":
                simple["trackId"] = TrackV2.ToString();
                simple["item"] = ItemNode(new TitleClip(NewClip, "on top", 0, 40, "P", FontSize: 40));
                break;
            case "nudge":
                simple["itemId"] = TitleT.ToString();
                simple["deltaFrames"] = 10;
                break;
            case "addTrack":
                simple["index"] = 3;
                simple["track"] = TrackNode(NewTrack, TrackKind.Video, "New");
                break;
            case "removeTrack":
                simple["trackId"] = TrackV2.ToString();
                break;
            case "moveTrack":
                simple["trackId"] = TrackV2.ToString();
                simple["toIndex"] = 0;
                break;
            case "setTrackProperty":
                simple["trackId"] = TrackV2.ToString();
                simple["key"] = "name";
                simple["value"] = "Renamed";
                break;
            case "setTimelineSettings":
                simple["patch"] = new JsonObject { ["width"] = 1280 };
                break;
            case "setInOut":
                simple["inOut"] = new JsonObject { ["inFrame"] = 0, ["outFrame"] = 50 };
                break;
            case "setKeyframe":
                return [SetKeyframe(10, -3)];
            case "removeKeyframe":
                return [SetKeyframe(10, -3), new JsonObject
                {
                    ["type"] = "removeKeyframe",
                    ["target"] = new JsonObject { ["itemId"] = ClipA.ToString() },
                    ["param"] = "gainDb",
                    ["frame"] = 10,
                }];
            case "moveKeyframe":
                return [SetKeyframe(10, -3), new JsonObject
                {
                    ["type"] = "moveKeyframe",
                    ["target"] = new JsonObject { ["itemId"] = ClipA.ToString() },
                    ["param"] = "gainDb",
                    ["frame"] = 10,
                    ["toFrame"] = 20,
                }];
            case "retime":
                simple["itemId"] = ClipA.ToString();
                simple["playbackRate"] = 2.0;
                simple["recordOut"] = 50;
                break;
            case "addTransition":
                return [AddTransitionOp()];
            case "removeTransition":
                return [AddTransitionOp(), new JsonObject
                {
                    ["type"] = "removeTransition",
                    ["transitionId"] = NewTransition.ToString(),
                    ["cutFrame"] = 98,
                }];
            case "setColorGroup":
                simple["groupId"] = ColorGroupId.ToString();
                simple["group"] = new JsonObject
                {
                    ["id"] = ColorGroupId.ToString(),
                    ["name"] = "Group",
                    ["clipIds"] = new JsonArray(JsonValue.Create(ClipA.ToString())),
                };
                break;
            case "setSequence":
                simple["sequenceId"] = SequenceId.ToString();
                simple["sequence"] = JsonSerializer.SerializeToNode(
                    new EditSequence(SequenceId, "S", [new Track(NewTrack, TrackKind.Video, "Seq", null, 100, false, true, false, false, null, [])]),
                    EditTimelineJson.Options)!.DeepClone();
                break;
            case "setBus":
                simple["busId"] = BusId.ToString();
                simple["bus"] = JsonSerializer.SerializeToNode(new AudioBus(BusId, "B"), EditTimelineJson.Options)!.DeepClone();
                break;
            default:
                throw new InvalidOperationException($"no op builder for {op}");
        }

        return [simple];
    }

    [Theory]
    [InlineData("insert")]
    [InlineData("overwrite")]
    [InlineData("lift")]
    [InlineData("extract")]
    [InlineData("trim")]
    [InlineData("blade")]
    [InlineData("deleteGap")]
    [InlineData("closeGaps")]
    [InlineData("move")]
    [InlineData("setProperty")]
    [InlineData("addMarker")]
    [InlineData("setMarker")]
    [InlineData("removeMarker")]
    [InlineData("append")]
    [InlineData("replace")]
    [InlineData("fitToFill")]
    [InlineData("placeOnTop")]
    [InlineData("join")]
    [InlineData("nudge")]
    [InlineData("addTrack")]
    [InlineData("removeTrack")]
    [InlineData("moveTrack")]
    [InlineData("setTrackProperty")]
    [InlineData("setTimelineSettings")]
    [InlineData("setInOut")]
    [InlineData("setKeyframe")]
    [InlineData("removeKeyframe")]
    [InlineData("moveKeyframe")]
    [InlineData("retime")]
    [InlineData("addTransition")]
    [InlineData("removeTransition")]
    [InlineData("setColorGroup")]
    [InlineData("setSequence")]
    [InlineData("setBus")]
    public async Task Op_applies_changes_the_document_validates_and_answers_an_exact_inverse(string op)
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        (Guid timelineId, string beforeJson) = await SeedAsync(db, project);
        List<JsonObject> ops = OpsFor(op);

        JsonObject staged = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineOps,
            new() { ["baseRevision"] = 1, ["ops"] = OpsArray(ops) });

        staged["ok"]!.GetValue<bool>().Should().BeTrue(staged.ToJsonString());
        staged["revision"]!.GetValue<int>().Should().Be(1, "staging never moves the document revision");
        staged["staged"]!.GetValue<int>().Should().Be(ops.Count);
        Guid changeSetId = Guid.Parse(staged["changeSetId"]!.GetValue<string>());

        EditTimelineEntity row = await db.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == timelineId);
        row.Revision.Should().Be(1);
        row.DocumentJson.Should().Be(beforeJson, "staging must not touch the document");

        EditTimelineChangeSet set = await db.EditTimelineChangeSets.AsNoTracking().SingleAsync(c => c.Id == changeSetId);
        List<JsonObject> undo = McpTimelineToolFactory.StagedUndoOf(set.OutcomeJson);
        undo.Should().NotBeEmpty($"{op}'s undo must be stored with the set");

        JsonObject applied = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineChanges,
            new() { ["baseRevision"] = 1 });
        applied["ok"]!.GetValue<bool>().Should().BeTrue(applied.ToJsonString());
        applied["revision"]!.GetValue<int>().Should().Be(2);
        applied["applied"]!.GetValue<int>().Should().Be(ops.Count);

        row = await db.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == timelineId);
        row.Revision.Should().Be(2);
        JsonNode before = JsonNode.Parse(beforeJson)!;
        JsonNode after = JsonNode.Parse(row.DocumentJson)!;
        JsonNode.DeepEquals(before, after).Should().BeFalse($"{op} must change the document");

        OpBatchResult undone = new EditTimelineOpsApplier().ApplyBatch(
            JsonSerializer.Deserialize<EditTimeline>(row.DocumentJson, EditTimelineJson.Options)!, undo);
        undone.Applied.Should().BeTrue($"{op}'s undo must apply");
        JsonNode.DeepEquals(before, JsonSerializer.SerializeToNode(undone.Document, EditTimelineJson.Options))
            .Should().BeTrue($"{op}'s returned inverse must restore the prior document exactly");
    }

    [Fact]
    public async Task An_MCP_placed_video_with_audio_gets_a_linked_companion_and_is_muted()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        (Guid timelineId, string beforeJson) = await SeedAsync(db, project);
        string mediaKey = $"projects/{project}/shoot.mp4";
        db.MediaDerivatives.Add(new MediaDerivative
        {
            Id = Guid.NewGuid(),
            ProjectId = project,
            SourceStorageKey = mediaKey,
            Kind = MediaDerivativeKind.Proxy,
            StorageKey = $"projects/{project}/proxy.mp4",
            CacheKey = "k",
            SourceProbeJson = new MediaSourceProbe(1000, 30, 1, 1920, 1080, "h264", "aac", "mp4", 2, 48000, null, true).ToJson(),
        });
        await db.SaveChangesAsync();
        AssetRef asset = JsonSerializer.Deserialize<EditTimeline>(beforeJson, EditTimelineJson.Options)!
            .Tracks.SelectMany(t => t.Items).OfType<MediaClip>().First().AssetRef;
        Guid placed = Guid.Parse("99999999-9999-4999-8999-999999999999");
        JsonObject op = new()
        {
            ["type"] = "insert",
            ["trackId"] = TrackV2.ToString(),
            ["index"] = 0,
            ["item"] = ItemNode(new MediaClip(placed, "placed", 400, 500, asset)),
        };

        JsonObject staged = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineOps,
            new() { ["baseRevision"] = 1, ["ops"] = OpsArray([op]) });
        staged["ok"]!.GetValue<bool>().Should().BeTrue(staged.ToJsonString());
        JsonObject applied = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineChanges,
            new() { ["baseRevision"] = 1 });
        applied["ok"]!.GetValue<bool>().Should().BeTrue(applied.ToJsonString());

        EditTimeline document = JsonSerializer.Deserialize<EditTimeline>(
            (await db.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == timelineId)).DocumentJson, EditTimelineJson.Options)!;
        MediaClip picture = document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Single(c => c.Id == placed);
        picture.Audio.Should().Be("muted");
        picture.LinkId.Should().NotBeNullOrEmpty();
        document.Tracks.Where(t => t.Kind == TrackKind.Audio).SelectMany(t => t.Items).OfType<MediaClip>()
            .Should().ContainSingle(c => c.LinkId == picture.LinkId && c.RecordIn == 400 && c.RecordOut == 500);
    }

    [Fact]
    public async Task A_batch_that_creates_a_track_and_adds_items_to_it_is_staged_and_applied()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        (Guid timelineId, _) = await SeedAsync(db, project);
        List<JsonObject> ops = OpsFor("addTrack");
        ops[0]["track"] = new JsonObject
        {
            ["id"] = NewTrack.ToString(),
            ["kind"] = "video",
            ["name"] = "New lane",
            ["height"] = 64,
            ["locked"] = false,
            ["enabled"] = true,
            ["mute"] = false,
            ["solo"] = false,
            ["items"] = new JsonArray(),
        };
        ops.Add(new JsonObject
        {
            ["type"] = "insert",
            ["trackId"] = NewTrack.ToString(),
            ["index"] = 0,
            ["item"] = ItemNode(new TitleClip(NewClip, "on the new track", 0, 40, "N", FontSize: 40)),
        });

        JsonObject staged = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineOps,
            new() { ["baseRevision"] = 1, ["ops"] = OpsArray(ops) });
        staged["ok"]!.GetValue<bool>().Should().BeTrue(staged.ToJsonString());
        staged["staged"]!.GetValue<int>().Should().Be(2);

        JsonObject applied = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineChanges,
            new() { ["baseRevision"] = 1 });
        applied["ok"]!.GetValue<bool>().Should().BeTrue(applied.ToJsonString());

        EditTimelineEntity row = await db.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == timelineId);
        JsonArray tracks = JsonNode.Parse(row.DocumentJson)!["tracks"]!.AsArray();
        JsonObject created = tracks.Select(t => t!.AsObject()).Single(t => t["id"]!.GetValue<string>() == NewTrack.ToString());
        created["items"]!.AsArray().Select(i => i!["id"]!.GetValue<string>()).Should().Contain(NewClip.ToString());
    }

    [Fact]
    public async Task An_add_items_op_naming_an_unknown_track_refuses_with_the_named_code_and_track()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        (Guid timelineId, string beforeJson) = await SeedAsync(db, project);
        Guid missing = Guid.NewGuid();
        List<JsonObject> ops = OpsFor("addTrack");
        ops.Add(new JsonObject
        {
            ["type"] = "insert",
            ["trackId"] = missing.ToString(),
            ["index"] = 0,
            ["item"] = ItemNode(new TitleClip(NewClip, "nowhere", 0, 40, "N", FontSize: 40)),
        });

        JsonObject answer = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineOps,
            new() { ["baseRevision"] = 1, ["ops"] = OpsArray(ops) });

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["code"]!.GetValue<string>().Should().Be("OP_REFUSED");
        answer["op"]!.GetValue<string>().Should().Be("insert");
        answer["reason"]!.GetValue<string>().Should().Be("unknowntrack");
        answer["detail"]!.GetValue<string>().Should().Contain(missing.ToString());
        EditTimelineEntity row = await db.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == timelineId);
        row.DocumentJson.Should().Be(beforeJson);
        (await db.EditTimelineChangeSets.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_mixed_batch_with_an_unknown_op_changes_nothing_and_refuses_the_whole_call()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        (Guid timelineId, string beforeJson) = await SeedAsync(db, project);

        JsonArray ops = OpsArray(OpsFor("lift"));
        ops.Add(new JsonObject { ["type"] = "explodeTimeline" });

        JsonObject answer = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineOps,
            new() { ["baseRevision"] = 1, ["ops"] = ops });

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["code"]!.GetValue<string>().Should().Be("UNKNOWN_OP");
        EditTimelineEntity row = await db.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == timelineId);
        row.Revision.Should().Be(1);
        row.DocumentJson.Should().Be(beforeJson);
        (await db.EditTimelineOps.CountAsync()).Should().Be(0, "nothing is written, not even the valid half");
        (await db.EditTimelineChangeSets.CountAsync()).Should().Be(0, "a refused batch stages nothing");
    }

    [Fact]
    public async Task A_stale_base_revision_answers_409_with_the_current_revision_and_writes_nothing()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        (Guid timelineId, string beforeJson) = await SeedAsync(db, project);
        EditTimelineEntity seeded = await db.EditTimelines.SingleAsync(t => t.Id == timelineId);
        seeded.Revision = 2;
        await db.SaveChangesAsync();

        JsonObject answer = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineOps,
            new() { ["baseRevision"] = 1, ["ops"] = OpsArray(OpsFor("lift")) });

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["status"]!.GetValue<int>().Should().Be(409);
        answer["code"]!.GetValue<string>().Should().Be("STALE_REVISION");
        answer["currentRevision"]!.GetValue<int>().Should().Be(2);
        EditTimelineEntity row = await db.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == timelineId);
        row.DocumentJson.Should().Be(beforeJson);
        (await db.EditTimelineOps.CountAsync()).Should().Be(0);
        (await db.EditTimelineChangeSets.CountAsync()).Should().Be(0, "a refused batch stages nothing");
    }

    [Fact]
    public async Task A_foreign_project_is_absent()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), granted = Guid.NewGuid(), foreign = Guid.NewGuid();
        await SeedAsync(db, granted);
        await SeedAsync(db, foreign);

        JsonObject answer = await CallAsync(Factory(db, granted), user, foreign, McpTimelineCatalog.ApplyTimelineOps,
            new() { ["baseRevision"] = 1, ["ops"] = OpsArray(OpsFor("lift")) });

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["error"]!.GetValue<string>().Should().Be("not_found");
        (await db.EditTimelineOps.CountAsync()).Should().Be(0);
        (await db.EditTimelineChangeSets.CountAsync()).Should().Be(0, "a refused batch stages nothing");
    }

    [Fact]
    public async Task An_unknown_op_is_a_typed_refusal()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        (Guid timelineId, string beforeJson) = await SeedAsync(db, project);

        JsonObject answer = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineOps,
            new() { ["baseRevision"] = 1, ["ops"] = new JsonArray(new JsonObject { ["type"] = "nope" }) });

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["error"]!.GetValue<string>().Should().Be("invalid_argument");
        answer["code"]!.GetValue<string>().Should().Be("UNKNOWN_OP");
        answer["path"]!.GetValue<string>().Should().Be("ops[0]");
        EditTimelineEntity row = await db.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == timelineId);
        row.DocumentJson.Should().Be(beforeJson);
    }

    [Fact]
    public async Task A_bad_argument_is_a_typed_refusal()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        await SeedAsync(db, project);

        JsonObject answer = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineOps,
            new() { ["baseRevision"] = 1, ["ops"] = "not an array" });

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["error"]!.GetValue<string>().Should().Be("invalid_argument");
        answer["code"]!.GetValue<string>().Should().Be("INVALID_ARGUMENT");
        (await db.EditTimelineOps.CountAsync()).Should().Be(0);
        (await db.EditTimelineChangeSets.CountAsync()).Should().Be(0, "a refused batch stages nothing");
    }

    [Fact]
    public async Task More_ops_than_the_action_budget_is_refused()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        (Guid timelineId, string beforeJson) = await SeedAsync(db, project);
        JsonArray ops = [];
        for (int i = 0; i <= McpTimelineToolFactory.MaxOpsPerCall; i++)
            ops.Add(new JsonObject { ["type"] = "lift", ["itemId"] = TitleT.ToString() });

        JsonObject answer = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineOps,
            new() { ["baseRevision"] = 1, ["ops"] = ops });

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["error"]!.GetValue<string>().Should().Be("action_cap");
        answer["code"]!.GetValue<string>().Should().Be("ACTION_CAP");
        EditTimelineEntity row = await db.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == timelineId);
        row.DocumentJson.Should().Be(beforeJson);
    }

    [Fact]
    public async Task A_validator_violation_refuses_the_whole_batch_and_answers_every_violation()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        (Guid timelineId, string beforeJson) = await SeedAsync(db, project);

        JsonObject sequence = new()
        {
            ["id"] = SequenceId.ToString(),
            ["name"] = "S",
            ["tracks"] = new JsonArray(TrackNode(NewTrack, TrackKind.Video, "Seq", [new TitleClip(NewClip, "title", 0, 40, "X", Template: "bogus")])),
        };
        JsonArray ops = OpsArray(OpsFor("lift"));
        ops.Add(new JsonObject { ["type"] = "setSequence", ["sequenceId"] = SequenceId.ToString(), ["sequence"] = sequence });

        JsonObject answer = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineOps,
            new() { ["baseRevision"] = 1, ["ops"] = ops });

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["code"]!.GetValue<string>().Should().Be("VALIDATOR_VIOLATION");
        answer["violations"]!.AsArray().Should().NotBeEmpty();
        EditTimelineEntity row = await db.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == timelineId);
        row.Revision.Should().Be(1);
        row.DocumentJson.Should().Be(beforeJson);
        (await db.EditTimelineOps.CountAsync()).Should().Be(0);
        (await db.EditTimelineChangeSets.CountAsync()).Should().Be(0, "a refused batch stages nothing");
    }

    [Fact]
    public async Task Undo_of_an_accepted_batch_restores_the_prior_document_and_advances_the_revision()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        (Guid timelineId, string beforeJson) = await SeedAsync(db, project);
        List<JsonObject> ops = OpsFor("retime");

        JsonObject staged = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineOps,
            new() { ["baseRevision"] = 1, ["ops"] = OpsArray(ops) });
        staged["ok"]!.GetValue<bool>().Should().BeTrue(staged.ToJsonString());
        Guid changeSetId = Guid.Parse(staged["changeSetId"]!.GetValue<string>());

        JsonObject accepted = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineChanges,
            new() { ["baseRevision"] = 1 });
        accepted["ok"]!.GetValue<bool>().Should().BeTrue(accepted.ToJsonString());
        accepted["revision"]!.GetValue<int>().Should().Be(2);

        EditTimelineChangeSet set = await db.EditTimelineChangeSets.AsNoTracking().SingleAsync(c => c.Id == changeSetId);
        int undoCount = McpTimelineToolFactory.StagedUndoOf(set.OutcomeJson).Count;
        undoCount.Should().BeGreaterThan(0);

        JsonObject undone = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineOps,
            new() { ["baseRevision"] = 2, ["changeSetId"] = changeSetId.ToString(), ["undo"] = true });

        undone["ok"]!.GetValue<bool>().Should().BeTrue(undone.ToJsonString());
        undone["revision"]!.GetValue<int>().Should().Be(3);
        undone["applied"]!.GetValue<int>().Should().Be(undoCount);

        EditTimelineEntity row = await db.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == timelineId);
        row.Revision.Should().Be(3);
        JsonNode.DeepEquals(JsonNode.Parse(beforeJson)!, JsonNode.Parse(row.DocumentJson)!)
            .Should().BeTrue("the applied undo restores the document the batch started from");
    }

    [Fact]
    public async Task Undo_of_a_pending_set_is_refused_and_writes_nothing()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        (Guid timelineId, string beforeJson) = await SeedAsync(db, project);

        JsonObject staged = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineOps,
            new() { ["baseRevision"] = 1, ["ops"] = OpsArray(OpsFor("lift")) });
        Guid changeSetId = Guid.Parse(staged["changeSetId"]!.GetValue<string>());

        JsonObject answer = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineOps,
            new() { ["baseRevision"] = 1, ["changeSetId"] = changeSetId.ToString(), ["undo"] = true });

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["code"]!.GetValue<string>().Should().Be("CHANGE_SET_NOT_APPLIED");
        EditTimelineEntity row = await db.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == timelineId);
        row.Revision.Should().Be(1);
        row.DocumentJson.Should().Be(beforeJson);
        (await db.EditTimelineOps.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_second_ops_batch_is_refused_into_a_set_that_already_holds_one()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        (Guid timelineId, string beforeJson) = await SeedAsync(db, project);

        JsonObject first = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineOps,
            new() { ["baseRevision"] = 1, ["ops"] = OpsArray(OpsFor("lift")) });
        first["ok"]!.GetValue<bool>().Should().BeTrue(first.ToJsonString());

        JsonObject second = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineOps,
            new() { ["baseRevision"] = 1, ["ops"] = OpsArray(OpsFor("nudge")) });

        second["ok"]!.GetValue<bool>().Should().BeFalse();
        second["code"]!.GetValue<string>().Should().Be("CHANGE_SET_HAS_OPS");
        second["detail"]!.GetValue<string>().Should().Contain("accept or reject");
        (await db.EditTimelineChangeSets.CountAsync(c => c.Status == EditChangeSetStatus.Pending)).Should().Be(1, "the batch is never merged or replaced");
        EditTimelineEntity row = await db.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == timelineId);
        row.Revision.Should().Be(1);
        row.DocumentJson.Should().Be(beforeJson);
    }

    private static JsonObject SetPlaybackRate(double rate) => new()
    {
        ["type"] = "setProperty",
        ["itemId"] = ClipA.ToString(),
        ["key"] = "playbackRate",
        ["value"] = rate,
    };

    [Fact]
    public async Task Ops_staged_before_actions_apply_before_them_in_the_recorded_order()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        (Guid timelineId, _) = await SeedAsync(db, project);

        JsonObject ops = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineOps,
            new() { ["baseRevision"] = 1, ["ops"] = OpsArray([SetPlaybackRate(1.5)]) });
        ops["ok"]!.GetValue<bool>().Should().BeTrue(ops.ToJsonString());

        JsonObject ramp = await CallAsync(Factory(db, project), user, project, "AddRamp",
            new() { ["span"] = "i1", ["ramp"] = "SlowMo", ["intensity"] = "Normal" });
        ramp["ok"]!.GetValue<bool>().Should().BeTrue(ramp.ToJsonString());

        JsonObject applied = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineChanges,
            new() { ["baseRevision"] = 1 });
        applied["ok"]!.GetValue<bool>().Should().BeTrue(applied.ToJsonString());

        EditTimelineEntity row = await db.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == timelineId);
        EditTimeline document = JsonSerializer.Deserialize<EditTimeline>(row.DocumentJson, EditTimelineJson.Options)!;
        MediaClip clip = document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Single(c => c.Id == ClipA);
        clip.PlaybackRate.Should().BeApproximately(0.75, 1e-9, "the ramp staged after the op applies after it");
    }

    [Fact]
    public async Task Appending_ops_to_an_open_set_refreshes_its_base_revision_to_the_document_it_was_staged_against()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        (Guid timelineId, _) = await SeedAsync(db, project);

        JsonObject look = await CallAsync(Factory(db, project), user, project, "SetLook",
            new() { ["look"] = "Warm", ["anchor"] = "i1" });
        look["ok"]!.GetValue<bool>().Should().BeTrue(look.ToJsonString());
        Guid changeSetId = (await db.EditTimelineChangeSets.AsNoTracking().SingleAsync(c => c.Status == EditChangeSetStatus.Pending)).Id;

        EditTimelineEntity seeded = await db.EditTimelines.SingleAsync(t => t.Id == timelineId);
        seeded.Revision = 2;
        await db.SaveChangesAsync();

        JsonObject appended = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineOps,
            new() { ["baseRevision"] = 2, ["ops"] = OpsArray([SetPlaybackRate(1.5)]) });
        appended["ok"]!.GetValue<bool>().Should().BeTrue(appended.ToJsonString());

        EditTimelineChangeSet set = await db.EditTimelineChangeSets.AsNoTracking().SingleAsync(c => c.Id == changeSetId);
        set.BaseRevision.Should().Be(2, "the set's base must be the revision it was staged against");

        JsonObject applied = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineChanges,
            new() { ["baseRevision"] = 2 });
        applied["ok"]!.GetValue<bool>().Should().BeTrue(applied.ToJsonString());
        applied["revision"]!.GetValue<int>().Should().Be(3);
    }

    [Fact]
    public async Task A_second_undo_of_the_same_set_is_refused()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        (Guid timelineId, string beforeJson) = await SeedAsync(db, project);

        JsonObject staged = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineOps,
            new() { ["baseRevision"] = 1, ["ops"] = OpsArray(OpsFor("retime")) });
        Guid changeSetId = Guid.Parse(staged["changeSetId"]!.GetValue<string>());
        JsonObject accepted = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineChanges,
            new() { ["baseRevision"] = 1 });
        accepted["ok"]!.GetValue<bool>().Should().BeTrue(accepted.ToJsonString());

        JsonObject undone = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineOps,
            new() { ["baseRevision"] = 2, ["changeSetId"] = changeSetId.ToString(), ["undo"] = true });
        undone["ok"]!.GetValue<bool>().Should().BeTrue(undone.ToJsonString());
        undone["revision"]!.GetValue<int>().Should().Be(3);

        JsonObject again = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineOps,
            new() { ["baseRevision"] = 3, ["changeSetId"] = changeSetId.ToString(), ["undo"] = true });

        again["ok"]!.GetValue<bool>().Should().BeFalse();
        again["code"]!.GetValue<string>().Should().Be("CHANGE_SET_ALREADY_UNDONE");
        again["detail"]!.GetValue<string>().Should().Contain(changeSetId.ToString());
        EditTimelineEntity row = await db.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == timelineId);
        row.Revision.Should().Be(3);
        JsonNode.DeepEquals(JsonNode.Parse(beforeJson)!, JsonNode.Parse(row.DocumentJson)!)
            .Should().BeTrue("a refused replay leaves the undone document untouched");
    }

    [Fact]
    public async Task Undo_of_a_set_that_also_holds_staged_actions_says_it_covers_only_the_ops()
    {
        using InferenceApiDbContext db = Db();
        Guid user = Guid.NewGuid(), project = Guid.NewGuid();
        (Guid timelineId, string beforeJson) = await SeedAsync(db, project);
        Guid changeSetId = Guid.NewGuid();
        db.EditTimelineChangeSets.Add(new EditTimelineChangeSet
        {
            Id = changeSetId,
            ProjectId = project,
            TimelineId = timelineId,
            UserId = user,
            Agent = McpTimelineToolFactory.McpAgent,
            Status = EditChangeSetStatus.Accepted,
            BaseRevision = 1,
            OutcomeJson = new JsonObject
            {
                ["mcpActions"] = new JsonArray(new JsonObject
                {
                    ["kind"] = "AddNote",
                    ["lane"] = "Notes",
                    ["ids"] = new JsonArray(),
                    ["words"] = new JsonObject(),
                    ["text"] = "note",
                    ["reason"] = "why",
                    ["authorAgent"] = "Claude",
                    ["authorStep"] = Guid.NewGuid().ToString(),
                }),
                ["mcpUndo"] = new JsonArray(),
                ["mcpOps"] = new JsonArray(new JsonArray()),
            }.ToJsonString(),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        JsonObject answer = await CallAsync(Factory(db, project), user, project, McpTimelineCatalog.ApplyTimelineOps,
            new() { ["baseRevision"] = 1, ["changeSetId"] = changeSetId.ToString(), ["undo"] = true });

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["code"]!.GetValue<string>().Should().Be("UNDO_COVERS_OPS_ONLY");
        string detail = answer["detail"]!.GetValue<string>();
        detail.Should().Contain("staged action");
        detail.Should().Contain("covers only the edit-op batch");
        EditTimelineEntity row = await db.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == timelineId);
        row.DocumentJson.Should().Be(beforeJson);
    }

    [Fact]
    public void The_tool_reaches_exactly_the_closed_34_op_catalogue()
    {
        McpTimelineToolFactory.OpTypes.Should().HaveCount(34);
        McpTimelineCatalog.Contains(McpTimelineCatalog.ApplyTimelineOps).Should().BeTrue();
        McpTimelineCatalog.WriteTools.Should().Contain(McpTimelineCatalog.ApplyTimelineOps);
    }
}

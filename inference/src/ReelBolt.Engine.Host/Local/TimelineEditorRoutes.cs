using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Engine.Local;
using ReelBolt.Shared.Editing;

namespace ReelBolt.Engine.Host.Local;

public static partial class TimelineRoutes
{
    private const string EditorBase = "/api/v1/projects/{projectId:guid}/edit-timelines";
    private const string PreferencesPath = "/api/v1/editor/preferences";
    private const int PreferencesBodyBytes = 512 * 1024;
    private const int DefaultHistoryLimit = 50;
    private const int MaxHistoryLimit = 200;

    public static IReadOnlyList<(string Method, string Path)> EditorMapped =>
    [
        ("GET", EditorBase),
        ("GET", EditorBase + "/{timelineId}"),
        ("PATCH", EditorBase + "/{timelineId}"),
        ("GET", EditorBase + "/{timelineId}/history"),
        ("GET", EditorBase + "/{timelineId}/versions"),
        ("POST", EditorBase + "/{timelineId}/render"),
        ("GET", EditorBase + "/{timelineId}/renders"),
        ("POST", EditorBase + "/{timelineId}/render/estimate"),
        ("GET", PreferencesPath),
        ("PUT", PreferencesPath),
        .. ManageMapped,
    ];

    public static void MapEditor(WebApplication app)
    {
        app.MapGet(EditorBase, EditorList);
        app.MapGet(EditorBase + "/{timelineId:guid}", EditorGet);
        app.MapPatch(EditorBase + "/{timelineId:guid}", EditorPatch);
        app.MapGet(EditorBase + "/{timelineId:guid}/history", EditorHistory);
        app.MapGet(EditorBase + "/{timelineId:guid}/versions", EditorVersions);
        app.MapPost(EditorBase + "/{timelineId:guid}/render", EditorQueueRender);
        app.MapGet(EditorBase + "/{timelineId:guid}/renders", EditorListRenders);
        app.MapPost(EditorBase + "/{timelineId:guid}/render/estimate", EditorRenderEstimate);
        app.MapGet(PreferencesPath, PreferencesGet);
        app.MapPut(PreferencesPath, PreferencesPut);
        MapManage(app);
    }

    private static IResult PublicList(LocalStore store, TimelineStore timelines, Guid projectId)
    {
        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound();
        }

        return Results.Json(new JsonObject
        {
            ["data"] = new JsonArray([.. timelines.List(projectId).Select(t => (JsonNode)new JsonObject
            {
                ["id"] = t.Id.ToString("D"),
                ["name"] = t.Name,
                ["revision"] = t.Revision,
                ["updatedAt"] = t.UpdatedAt.UtcDateTime,
            })]),
        });
    }

    private static IResult EditorList(HttpContext context, LocalStore store, TimelineStore timelines, Guid projectId)
    {
        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound(flat: true);
        }

        var deleted = string.Equals(context.Request.Query["state"].ToString(), "deleted", StringComparison.OrdinalIgnoreCase);
        var now = DateTimeOffset.UtcNow;
        var rows = deleted ? timelines.ListDeleted(projectId, now) : timelines.List(projectId);
        return Results.Json(new JsonArray([.. rows.Select(row =>
        {
            var summary = new JsonObject
            {
                ["id"] = row.Id.ToString("D"),
                ["name"] = row.Name,
                ["revision"] = row.Revision,
                ["seedStepResultId"] = null,
                ["createdAt"] = row.CreatedAt.UtcDateTime,
                ["updatedAt"] = row.UpdatedAt.UtcDateTime,
            };
            if (row.DeletedAt is { } deletedAt)
            {
                summary["deletedAt"] = deletedAt.UtcDateTime;
                summary["purgesAt"] = (deletedAt + TimelineStore.TrashWindow).UtcDateTime;
            }

            return (JsonNode)summary;
        })]));
    }

    private static IResult EditorGet(LocalStore store, TimelineStore timelines, Guid projectId, Guid timelineId)
    {
        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound(flat: true);
        }

        if (timelines.Find(projectId, timelineId) is not { } timeline)
        {
            return TimelineNotFound(flat: true);
        }

        if (!TryRead(timeline, out var document))
        {
            return ApiResults.Flat(StatusCodes.Status500InternalServerError, "internal", $"Timeline {timelineId} stores a document that cannot be parsed.");
        }

        return Results.Json(EditorResponse(timeline, document));
    }

    private static async Task<IResult> EditorPatch(
        HttpContext context, LocalStore store, TimelineStore timelines, ChangeSetStore changeSets, Guid projectId, Guid timelineId)
    {
        using var body = await ReadBodyAsync(context, flat: true);
        if (body.Failure is not null)
        {
            return body.Failure;
        }

        var outcome = Patch(body.Root, store, timelines, changeSets, projectId, timelineId, acceptChangeSet: true);
        if (outcome.Ok)
        {
            return Results.Json(EditorResponse(outcome.Timeline!, outcome.Document!));
        }

        return outcome.Failure switch
        {
            PatchFailure.ProjectNotFound => ProjectNotFound(flat: true),
            PatchFailure.TimelineNotFound => TimelineNotFound(flat: true),
            PatchFailure.InvalidRequest => InvalidRequest(outcome.Message!, flat: true),
            PatchFailure.DocumentTooLarge => DocumentTooLarge(flat: true),
            PatchFailure.OpsTooLarge => OpsTooLarge(flat: true),
            PatchFailure.SeenRequired => ApiResults.Flat(
                StatusCodes.Status400BadRequest,
                "CHANGE_SET_SEEN_REQUIRED",
                "This set was staged by an assistant; say how much of it you loaded (changeSetSeen)."),
            PatchFailure.SeenInvalid => InvalidRequest(outcome.Message!, flat: true),
            PatchFailure.Violations => Results.Json(
                new JsonArray([.. outcome.Violations!.Select(v => (JsonNode)new JsonObject { ["path"] = v.Path, ["message"] = v.Message })]),
                statusCode: StatusCodes.Status400BadRequest),
            _ => Stale(outcome.Revision, flat: true),
        };
    }

    private static IResult EditorHistory(HttpContext context, LocalStore store, TimelineStore timelines, Guid projectId, Guid timelineId)
    {
        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound(flat: true);
        }

        if (timelines.Find(projectId, timelineId) is not { } timeline)
        {
            return TimelineNotFound(flat: true);
        }

        var query = context.Request.Query;
        if (!TryWholeNumber(query["limit"].ToString(), out var limit) || !TryWholeNumber(query["before"].ToString(), out var before))
        {
            return InvalidRequest("limit and before must be whole numbers.", flat: true);
        }

        var pageSize = Math.Clamp(limit ?? DefaultHistoryLimit, 1, MaxHistoryLimit);
        var snapshots = timelines.SnapshotRows(timelineId).Select(s => s.Revision).Distinct().Order().ToList();
        var restorable = snapshots.Contains(timeline.Revision) ? snapshots : [.. snapshots, timeline.Revision];
        return Results.Json(new JsonObject
        {
            ["id"] = timeline.Id.ToString("D"),
            ["currentRevision"] = timeline.Revision,
            ["entries"] = new JsonArray([.. timelines.History(timelineId, pageSize, before).Select(entry => (JsonNode)new JsonObject
            {
                ["revision"] = entry.Revision,
                ["createdAt"] = entry.CreatedAt.UtcDateTime,
                ["ops"] = OpsOrEmpty(entry.OpsJson),
                ["hasSnapshot"] = entry.HasSnapshot,
            })]),
            ["restorableRevisions"] = new JsonArray([.. restorable.Select(revision => (JsonNode)JsonValue.Create(revision)!)]),
        });
    }

    private static IResult EditorVersions(LocalStore store, TimelineStore timelines, Guid projectId, Guid timelineId)
    {
        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound(flat: true);
        }

        if (timelines.Find(projectId, timelineId) is null)
        {
            return TimelineNotFound(flat: true);
        }

        return Results.Json(new JsonObject
        {
            ["versions"] = new JsonArray([.. timelines.SnapshotRows(timelineId).Select(row => (JsonNode)VersionView(row))]),
        });
    }

    private static IResult PreferencesGet(EditorPreferencesStore preferences) =>
        Results.Json(PreferencesBody(preferences.Read()));

    private static async Task<IResult> PreferencesPut(HttpContext context, EditorPreferencesStore preferences)
    {
        using var body = await ReadBodyAsync(context, flat: true, cap: PreferencesBodyBytes);
        if (body.Failure is not null)
        {
            return body.Failure;
        }

        var root = body.Root;
        var keymap = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("keymap", out var k) ? k : default;
        var layouts = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("layouts", out var l) ? l : default;
        var errors = EditorPreferencesValidator.Validate(keymap, layouts);
        if (errors.Count > 0)
        {
            return ApiResults.FlatWith(StatusCodes.Status400BadRequest, "invalid_request", "The preferences are not valid.", new { errors });
        }

        return Results.Json(PreferencesBody(preferences.Save(keymap.GetRawText(), layouts.GetRawText(), DateTimeOffset.UtcNow)));
    }

    private static JsonObject PreferencesBody(EditorPreferencesRecord? record) => new()
    {
        ["keymap"] = JsonNode.Parse(record?.KeymapJson ?? "{}"),
        ["layouts"] = JsonNode.Parse(record?.LayoutsJson ?? "[]"),
        ["updatedAt"] = record is null ? null : record.UpdatedAt.UtcDateTime,
    };

    private static JsonObject EditorResponse(TimelineRecord timeline, EditTimeline document)
    {
        var response = Response(timeline, document);
        response["seedStepResultId"] = null;
        response["canEdit"] = true;
        response["unplacedAnchors"] = new JsonArray();
        return response;
    }

    private static JsonNode OpsOrEmpty(string opsJson)
    {
        try
        {
            return JsonNode.Parse(opsJson) ?? new JsonArray();
        }
        catch (JsonException)
        {
            return new JsonArray();
        }
    }

    private static bool TryWholeNumber(string raw, out int? value)
    {
        value = null;
        if (raw.Length == 0)
        {
            return true;
        }

        if (!int.TryParse(raw, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
        {
            return false;
        }

        value = parsed;
        return true;
    }
}

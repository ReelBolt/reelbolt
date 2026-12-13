using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Engine.Local;
using ReelBolt.Shared.Editing;

namespace ReelBolt.Engine.Host.Local;

public static partial class TimelineRoutes
{
    private const string CopySuffix = " (copy)";
    private const int RenameAttempts = 3;
    private const string NamedVersionCapMessage = "This timeline already has 100 named versions. Remove a name to add another.";
    private const string NotAvailableMessage = "This operation is not available on the local engine.";

    private static IReadOnlyList<(string Method, string Path)> ManageMapped =>
    [
        ("POST", EditorBase),
        ("POST", EditorBase + "/import"),
        ("DELETE", EditorBase + "/{timelineId}"),
        ("POST", EditorBase + "/{timelineId}/duplicate"),
        ("PUT", EditorBase + "/{timelineId}/name"),
        ("POST", EditorBase + "/{timelineId}/restore"),
        ("GET", EditorBase + "/{timelineId}/revisions/{revision}"),
        ("POST", EditorBase + "/{timelineId}/versions"),
        ("PUT", EditorBase + "/{timelineId}/versions/{revision}/name"),
        ("DELETE", EditorBase + "/{timelineId}/versions/{revision}/name"),
        ("GET", EditorBase + "/{timelineId}/export-scope"),
        ("GET", EditorBase + "/{timelineId}/export"),
        ("GET", EditorBase + "/{timelineId}/handoff"),
    ];

    private static void MapManage(WebApplication app)
    {
        app.MapPost(EditorBase, EditorCreate);
        app.MapPost(EditorBase + "/import", NotAvailableHere);
        app.MapDelete(EditorBase + "/{timelineId:guid}", EditorDelete);
        app.MapPost(EditorBase + "/{timelineId:guid}/duplicate", EditorDuplicate);
        app.MapPut(EditorBase + "/{timelineId:guid}/name", EditorRename);
        app.MapPost(EditorBase + "/{timelineId:guid}/restore", EditorRestore);
        app.MapGet(EditorBase + "/{timelineId:guid}/revisions/{revision:int}", EditorRevision);
        app.MapPost(EditorBase + "/{timelineId:guid}/versions", EditorCreateVersion);
        app.MapPut(EditorBase + "/{timelineId:guid}/versions/{revision:int}/name", EditorNameVersion);
        app.MapDelete(EditorBase + "/{timelineId:guid}/versions/{revision:int}/name", EditorUnnameVersion);
        app.MapGet(EditorBase + "/{timelineId:guid}/export-scope", NotAvailableHere);
        app.MapGet(EditorBase + "/{timelineId:guid}/export", NotAvailableHere);
        app.MapGet(EditorBase + "/{timelineId:guid}/handoff", NotAvailableHere);
    }

    private static IResult NotAvailableHere() =>
        ApiResults.Flat(StatusCodes.Status404NotFound, ApiResults.NotAvailableLocally, NotAvailableMessage);

    private static async Task<IResult> EditorCreate(HttpContext context, LocalStore store, TimelineStore timelines, Guid projectId)
    {
        using var body = await ReadBodyAsync(context, flat: true);
        if (body.Failure is not null)
        {
            return body.Failure;
        }

        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound(flat: true);
        }

        var root = body.Root;
        if (HasUnreadableText(root, "name"))
        {
            return InvalidRequest(UnreadableNameMessage, flat: true);
        }

        var rawName = Text(root, "name");
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return InvalidRequest("name must not be null or whitespace-only", flat: true);
        }

        var name = rawName.Trim();
        if (TimelineDocuments.NameProblem(name) is { } nameProblem)
        {
            return InvalidRequest(nameProblem, flat: true);
        }

        if (Property(root, "seedStepResultId") is not null)
        {
            return TimelineNotFound(flat: true);
        }

        EditTimelineSettings? settings = null;
        if (Property(root, "settings") is { } chosen)
        {
            if (!TryBind<EditTimelineSettings>(chosen, out settings, out var settingsBind) || settings is null)
            {
                return InvalidRequest(settingsBind ?? "The settings could not be read.", flat: true);
            }

            if (TimelineDocuments.SettingsProblem(settings) is { } problem)
            {
                return InvalidRequest("The chosen format is not supported: " + problem, flat: true);
            }
        }

        var timelineId = Guid.NewGuid();
        var document = TimelineDocuments.Blank(projectId, timelineId, name, settings);
        var now = DateTimeOffset.UtcNow;
        if (timelines.TryInsert(new TimelineRecord(timelineId, projectId, name, JsonSerializer.Serialize(document, EditTimelineJson.Options), 1, now, now), TimelineLimits.MaxTimelinesPerProject) is not { } created)
        {
            return TimelineLimitRefusal(flat: true);
        }

        var response = Response(created, document);
        response["seedStepResultId"] = null;
        response["unplacedItems"] = new JsonArray();
        return Results.Json(response, statusCode: StatusCodes.Status201Created);
    }

    private static IResult EditorDelete(LocalStore store, TimelineStore timelines, Guid projectId, Guid timelineId)
    {
        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound(flat: true);
        }

        return timelines.Delete(projectId, timelineId, DateTimeOffset.UtcNow) ? Results.NoContent() : TimelineNotFound(flat: true);
    }

    private static async Task<IResult> EditorDuplicate(HttpContext context, LocalStore store, TimelineStore timelines, Guid projectId, Guid timelineId)
    {
        using var body = await ReadBodyAsync(context, flat: true);
        if (body.Failure is not null)
        {
            return body.Failure;
        }

        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound(flat: true);
        }

        if (timelines.Find(projectId, timelineId) is not { } source)
        {
            return TimelineNotFound(flat: true);
        }

        if (HasUnreadableText(body.Root, "name"))
        {
            return InvalidRequest(UnreadableNameMessage, flat: true);
        }

        if (!TryRead(source, out var sourceDocument))
        {
            return UnreadableDocument(timelineId);
        }

        var requested = Text(body.Root, "name");
        var name = string.IsNullOrWhiteSpace(requested)
            ? TimelineDocuments.CutAtGrapheme(source.Name, TimelineLimits.MaxNameLength - CopySuffix.Length) + CopySuffix
            : requested.Trim();
        if (TimelineDocuments.NameProblem(name) is { } problem)
        {
            return InvalidRequest(problem, flat: true);
        }

        var newId = Guid.NewGuid();
        var document = sourceDocument with { Id = newId, Name = name, ProjectId = projectId };
        var violations = TimelineDocuments.Violations(timelines, projectId, newId, document);
        if (violations.Count > 0)
        {
            var first = violations[0];
            return InvalidRequest($"The timeline no longer validates: {first.Path}: {first.Message}", flat: true);
        }

        var now = DateTimeOffset.UtcNow;
        if (timelines.TryInsert(
                new TimelineRecord(newId, projectId, name, JsonSerializer.Serialize(document, EditTimelineJson.Options), 1, now, now),
                TimelineLimits.MaxTimelinesPerProject,
                TimelineSnapshotCause.Duplicate) is not { } created)
        {
            return TimelineLimitRefusal(flat: true);
        }

        var response = Response(created, document);
        response["seedStepResultId"] = null;
        return Results.Json(response, statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> EditorRename(HttpContext context, LocalStore store, TimelineStore timelines, Guid projectId, Guid timelineId)
    {
        using var body = await ReadBodyAsync(context, flat: true);
        if (body.Failure is not null)
        {
            return body.Failure;
        }

        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound(flat: true);
        }

        if (HasUnreadableText(body.Root, "name"))
        {
            return Violation("name", UnreadableNameMessage);
        }

        var name = Text(body.Root, "name")?.Trim() ?? string.Empty;
        if (name.Length is 0 or > TimelineLimits.MaxNameLength)
        {
            return Violation("name", $"name must be 1 to {TimelineLimits.MaxNameLength} characters after trimming, found {name.Length}");
        }

        if (TimelineDocuments.HasForbiddenCharacter(name))
        {
            return Violation("name", TimelineLimits.NameHasControlCharacterMessage);
        }

        for (var attempt = 0; attempt < RenameAttempts; attempt++)
        {
            if (timelines.Find(projectId, timelineId) is not { } timeline)
            {
                return TimelineNotFound(flat: true);
            }

            if (!TryRead(timeline, out var document))
            {
                return UnreadableDocument(timelineId);
            }

            var renamed = document with { Name = name };
            var now = DateTimeOffset.UtcNow;
            if (timelines.Rename(projectId, timelineId, timeline.Revision, name, JsonSerializer.Serialize(renamed, EditTimelineJson.Options), now))
            {
                var response = Response(timeline with { Name = name, UpdatedAt = now }, renamed);
                response["seedStepResultId"] = null;
                return Results.Json(response);
            }
        }

        return timelines.Find(projectId, timelineId) is { } current ? Stale(current.Revision, flat: true) : TimelineNotFound(flat: true);
    }

    private static IResult EditorRestore(LocalStore store, TimelineStore timelines, Guid projectId, Guid timelineId)
    {
        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound(flat: true);
        }

        var outcome = timelines.RestoreWithin(projectId, timelineId, DateTimeOffset.UtcNow, TimelineLimits.MaxTimelinesPerProject);
        if (outcome.LimitReached)
        {
            return TimelineLimitRefusal(flat: true);
        }

        if (outcome.Summary is not { } restored)
        {
            return TimelineNotFound(flat: true);
        }

        return Results.Json(new JsonObject
        {
            ["id"] = restored.Id.ToString("D"),
            ["name"] = restored.Name,
            ["revision"] = restored.Revision,
            ["seedStepResultId"] = null,
            ["createdAt"] = restored.CreatedAt.UtcDateTime,
            ["updatedAt"] = restored.UpdatedAt.UtcDateTime,
        });
    }

    private static IResult EditorRevision(LocalStore store, TimelineStore timelines, Guid projectId, Guid timelineId, int revision)
    {
        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound(flat: true);
        }

        if (timelines.Find(projectId, timelineId) is not { } timeline || revision < 1 || revision > timeline.Revision)
        {
            return TimelineNotFound(flat: true);
        }

        var source = revision == timeline.Revision ? "current" : "snapshot";
        var json = revision == timeline.Revision ? timeline.DocumentJson : timelines.SnapshotDocument(timelineId, revision);
        if (json is null)
        {
            var restorable = timelines.SnapshotRows(timelineId).Select(row => row.Revision).Distinct().Order().ToList();
            if (!restorable.Contains(timeline.Revision))
            {
                restorable.Add(timeline.Revision);
            }

            return Results.Json(
                new JsonObject
                {
                    ["message"] = $"revision {revision} of timeline {timelineId} has no stored document: the server never replays ops, so only snapshotted revisions and the current one can be restored",
                    ["requestedRevision"] = revision,
                    ["restorableRevisions"] = new JsonArray([.. restorable.Select(r => (JsonNode)JsonValue.Create(r)!)]),
                },
                statusCode: StatusCodes.Status404NotFound);
        }

        EditTimeline? document;
        try
        {
            document = JsonSerializer.Deserialize<EditTimeline>(json, EditTimelineJson.Options);
        }
        catch (JsonException)
        {
            document = null;
        }

        if (document is null)
        {
            return ApiResults.Flat(StatusCodes.Status500InternalServerError, "internal", $"Revision {revision} of timeline {timelineId} stores a document that cannot be parsed.");
        }

        return Results.Json(new JsonObject
        {
            ["id"] = timeline.Id.ToString("D"),
            ["revision"] = revision,
            ["source"] = source,
            ["document"] = JsonSerializer.SerializeToNode(document, EditTimelineJson.Options),
        });
    }

    private static async Task<IResult> EditorCreateVersion(HttpContext context, LocalStore store, TimelineStore timelines, Guid projectId, Guid timelineId)
    {
        using var body = await ReadBodyAsync(context, flat: true);
        if (body.Failure is not null)
        {
            return body.Failure;
        }

        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound(flat: true);
        }

        var cause = Text(body.Root, "cause") is { } sent && !string.IsNullOrWhiteSpace(sent) ? sent.Trim() : TimelineSnapshotCause.Named;
        if (cause is not (TimelineSnapshotCause.Named or TimelineSnapshotCause.BeforeProposal))
        {
            return Violation("cause", "cause must be 'named' or 'beforeProposal'");
        }

        if (HasUnreadableText(body.Root, "name"))
        {
            return Violation("name", UnreadableNameMessage);
        }

        if (VersionNameProblem(Text(body.Root, "name"), cause == TimelineSnapshotCause.Named, out var name) is { } problem)
        {
            return problem;
        }

        var outcome = timelines.SaveVersion(projectId, timelineId, cause, cause == TimelineSnapshotCause.Named ? name : null, DateTimeOffset.UtcNow);
        return VersionOutcomeResult(outcome, StatusCodes.Status201Created);
    }

    private static async Task<IResult> EditorNameVersion(
        HttpContext context, LocalStore store, TimelineStore timelines, Guid projectId, Guid timelineId, int revision)
    {
        using var body = await ReadBodyAsync(context, flat: true);
        if (body.Failure is not null)
        {
            return body.Failure;
        }

        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound(flat: true);
        }

        if (HasUnreadableText(body.Root, "name"))
        {
            return Violation("name", UnreadableNameMessage);
        }

        if (VersionNameProblem(Text(body.Root, "name"), true, out var name) is { } problem)
        {
            return problem;
        }

        if (timelines.Find(projectId, timelineId) is null)
        {
            return TimelineNotFound(flat: true);
        }

        return VersionOutcomeResult(timelines.NameVersion(timelineId, revision, name!), StatusCodes.Status200OK);
    }

    private static IResult EditorUnnameVersion(LocalStore store, TimelineStore timelines, Guid projectId, Guid timelineId, int revision)
    {
        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound(flat: true);
        }

        if (timelines.Find(projectId, timelineId) is null)
        {
            return TimelineNotFound(flat: true);
        }

        return VersionOutcomeResult(timelines.UnnameVersion(timelineId, revision), StatusCodes.Status200OK);
    }

    private static IResult VersionOutcomeResult(TimelineVersionOutcome outcome, int status) => outcome.Status switch
    {
        TimelineVersionStatus.Done => Results.Json(VersionView(outcome.Row!), statusCode: status),
        TimelineVersionStatus.CapReached => InvalidRequest(NamedVersionCapMessage, flat: true),
        _ => TimelineNotFound(flat: true),
    };

    private static IResult? VersionNameProblem(string? raw, bool required, out string? name)
    {
        var trimmed = raw?.Trim() ?? string.Empty;
        name = trimmed.Length == 0 ? null : trimmed;
        if (name is null)
        {
            return required ? Violation("name", "Give the version a name (1 to 80 characters).") : null;
        }

        if (name.Length > TimelineLimits.MaxVersionNameLength)
        {
            return Violation("name", $"The name can be at most {TimelineLimits.MaxVersionNameLength} characters long.");
        }

        return TimelineDocuments.HasForbiddenCharacter(name) ? Violation("name", TimelineLimits.NameHasControlCharacterMessage) : null;
    }

    private static IResult Violation(string path, string message) =>
        Results.Json(
            new JsonArray(new JsonObject { ["path"] = path, ["message"] = message }),
            statusCode: StatusCodes.Status400BadRequest);

    private static IResult UnreadableDocument(Guid timelineId) =>
        ApiResults.Flat(StatusCodes.Status500InternalServerError, "internal", $"Timeline {timelineId} stores a document that cannot be parsed.");

    private static JsonObject VersionView(TimelineSnapshotRow row)
    {
        var version = new JsonObject { ["revision"] = row.Revision };
        if (row.Name is not null)
        {
            version["name"] = row.Name;
        }

        version["cause"] = row.Cause;
        version["createdAt"] = row.CreatedAt.UtcDateTime;
        return version;
    }
}

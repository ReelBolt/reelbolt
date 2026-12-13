using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;
using ReelBolt.Engine.Local;
using ReelBolt.Shared.Editing;

namespace ReelBolt.Engine.Host.Local;

public static partial class TimelineRoutes
{
    private const string Base = "/api/public/v1/projects/{projectId:guid}/timelines";
    private const string Author = "api";
    private const int OverflowAllowance = 1024 * 1024;
    private const string RebaseHint = "rebase onto it and retry";

    private static readonly (string Method, string Pattern, Delegate Handler)[] Routes =
    [
        ("POST", Base, Create),
        ("GET", Base + "/{timelineId:guid}", Get),
        ("PATCH", Base + "/{timelineId:guid}", Update),
        ("POST", Base + "/{timelineId:guid}/ops", ApplyOps),
        ("POST", Base + "/{timelineId:guid}/check", Check),
        ("GET", Base + "/{timelineId:guid}/items/{itemId}", GetItem),
        ("GET", Base + "/{timelineId:guid}/changes", ListChanges),
        ("POST", Base + "/{timelineId:guid}/changes/apply", ApplyChanges),
        ("POST", Base + "/{timelineId:guid}/changes/reject", RejectChanges),
        ("POST", Base + "/{timelineId:guid}/render", QueueRender),
        ("GET", Base + "/{timelineId:guid}/renders/{executionId:guid}", GetRender),
        ("POST", Base + "/{timelineId:guid}/renders/{executionId:guid}/output/link", RenderOutputLink),
    ];

    public static IReadOnlyList<(string Method, string Path)> Mapped { get; } =
        [.. Routes.Select(route => (route.Method, route.Pattern.Replace(":guid", string.Empty, StringComparison.Ordinal)))];

    public static void Map(WebApplication app)
    {
        foreach (var (method, pattern, handler) in Routes)
        {
            app.MapMethods(pattern, [method], handler);
        }

        app.MapGet(Base, PublicList);
    }

    private static async Task<IResult> Create(HttpContext context, LocalStore store, TimelineStore timelines, Guid projectId)
    {
        using var body = await ReadBodyAsync(context);
        if (body.Failure is not null)
        {
            return body.Failure;
        }

        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound();
        }

        var root = body.Root;
        if (HasUnreadableText(root, "name"))
        {
            return InvalidRequest(UnreadableNameMessage);
        }

        var rawName = Text(root, "name");
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return InvalidRequest("name must not be null or whitespace-only");
        }

        var name = rawName.Trim();
        if (TimelineDocuments.NameProblem(name) is { } nameProblem)
        {
            return InvalidRequest(nameProblem);
        }

        if (Property(root, "stepResultId") is not null)
        {
            return ApiResults.Error(StatusCodes.Status404NotFound, "not_found", "The step result was not found.");
        }

        var timelineId = Guid.NewGuid();
        var documentElement = Property(root, "document");
        var settingsElement = Property(root, "settings");
        if (documentElement is not null && settingsElement is not null)
        {
            return InvalidRequest("Send either settings or a document, not both.");
        }

        EditTimeline document;
        if (documentElement is { } supplied)
        {
            if (!TryBind<EditTimeline>(supplied, out var bound, out var bindProblem) || bound is null)
            {
                return InvalidRequest(bindProblem ?? "The document could not be read.");
            }

            document = bound with { Id = timelineId, ProjectId = projectId, Name = name };
        }
        else
        {
            EditTimelineSettings? settings = null;
            if (settingsElement is { } chosen)
            {
                if (!TryBind<EditTimelineSettings>(chosen, out settings, out var settingsBind) || settings is null)
                {
                    return InvalidRequest(settingsBind ?? "The settings could not be read.");
                }

                if (TimelineDocuments.SettingsProblem(settings) is { } problem)
                {
                    return InvalidRequest("The chosen format is not supported: " + problem);
                }
            }

            document = TimelineDocuments.Blank(projectId, timelineId, name, settings);
        }

        var documentJson = JsonSerializer.Serialize(document, EditTimelineJson.Options);
        if (Encoding.UTF8.GetByteCount(documentJson) > TimelineLimits.MaxDocumentBytes)
        {
            return DocumentTooLarge();
        }

        if (documentElement is not null)
        {
            var violations = TimelineDocuments.Violations(timelines, projectId, timelineId, document);
            if (violations.Count > 0)
            {
                return InvalidDocument(violations);
            }
        }

        var now = DateTimeOffset.UtcNow;
        if (timelines.TryInsert(new TimelineRecord(timelineId, projectId, name, documentJson, 1, now, now), TimelineLimits.MaxTimelinesPerProject) is not { } created)
        {
            return TimelineLimitRefusal(flat: false);
        }

        var response = Response(created, document);
        response["unplacedItems"] = new JsonArray();
        return Results.Json(response, statusCode: StatusCodes.Status201Created);
    }

    private static IResult Get(LocalStore store, TimelineStore timelines, Guid projectId, Guid timelineId)
    {
        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound();
        }

        if (timelines.Find(projectId, timelineId) is not { } timeline)
        {
            return TimelineNotFound();
        }

        if (!TryRead(timeline, out var document))
        {
            return ApiResults.Error(StatusCodes.Status500InternalServerError, "internal", $"Timeline {timelineId} stores a document that cannot be parsed.");
        }

        var response = Response(timeline, document);
        response["canEdit"] = true;
        response["unplacedAnchors"] = new JsonArray();
        return Results.Json(response);
    }

    private static async Task<IResult> Update(
        HttpContext context, LocalStore store, TimelineStore timelines, ChangeSetStore changeSets, Guid projectId, Guid timelineId)
    {
        using var body = await ReadBodyAsync(context);
        if (body.Failure is not null)
        {
            return body.Failure;
        }

        var outcome = Patch(body.Root, store, timelines, changeSets, projectId, timelineId, acceptChangeSet: false);
        if (!outcome.Ok)
        {
            return outcome.Failure switch
            {
                PatchFailure.ProjectNotFound => ProjectNotFound(),
                PatchFailure.TimelineNotFound => TimelineNotFound(),
                PatchFailure.InvalidRequest => InvalidRequest(outcome.Message!),
                PatchFailure.DocumentTooLarge => DocumentTooLarge(),
                PatchFailure.OpsTooLarge => OpsTooLarge(flat: false),
                PatchFailure.Violations => InvalidDocument(outcome.Violations!),
                _ => Stale(outcome.Revision),
            };
        }

        var response = Response(outcome.Timeline!, outcome.Document!);
        response["unplacedAnchors"] = new JsonArray();
        return Results.Json(response);
    }

    private enum PatchFailure
    {
        None,
        ProjectNotFound,
        TimelineNotFound,
        InvalidRequest,
        DocumentTooLarge,
        OpsTooLarge,
        Violations,
        Stale,
        SeenRequired,
        SeenInvalid,
    }

    private sealed record PatchOutcome(
        PatchFailure Failure,
        string? Message = null,
        int Revision = 0,
        IReadOnlyList<(string Path, string Message)>? Violations = null,
        TimelineRecord? Timeline = null,
        EditTimeline? Document = null)
    {
        public bool Ok => Failure == PatchFailure.None;
    }

    private static PatchOutcome Patch(
        JsonElement root, LocalStore store, TimelineStore timelines, ChangeSetStore changeSets, Guid projectId, Guid timelineId, bool acceptChangeSet)
    {
        if (!ProjectExists(store, projectId))
        {
            return new PatchOutcome(PatchFailure.ProjectNotFound);
        }

        if (timelines.Find(projectId, timelineId) is not { } timeline)
        {
            return new PatchOutcome(PatchFailure.TimelineNotFound);
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            return new PatchOutcome(PatchFailure.InvalidRequest, "The request body is required.");
        }

        Guid? changeSetId = null;
        if (Property(root, "changeSetId") is not null)
        {
            if (!acceptChangeSet)
            {
                return new PatchOutcome(PatchFailure.InvalidRequest, "changeSetId is not available on the public API; send the full document and its ops.");
            }

            if (!Guid.TryParse(Text(root, "changeSetId"), out var parsedSetId))
            {
                return new PatchOutcome(PatchFailure.InvalidRequest, "changeSetId must be a GUID.");
            }

            changeSetId = parsedSetId;
        }

        if (acceptChangeSet && Property(root, "changeSetSeen") is { } seen && !(seen.ValueKind == JsonValueKind.Number && seen.TryGetInt32(out _)))
        {
            return new PatchOutcome(PatchFailure.InvalidRequest, "changeSetSeen must be a whole number.");
        }

        var documentElement = Property(root, "document");
        EditTimeline? document = null;
        if (documentElement is { } supplied && !TryBind(supplied, out document, out var bindProblem))
        {
            return new PatchOutcome(PatchFailure.InvalidRequest, bindProblem ?? "The document could not be read.");
        }

        var opsElement = Property(root, "ops");
        var opsJson = opsElement is { } ops ? ops.GetRawText() : "[]";
        var documentJson = document is null ? null : JsonSerializer.Serialize(document, EditTimelineJson.Options);
        if (documentJson is not null && Encoding.UTF8.GetByteCount(documentJson) > TimelineLimits.MaxDocumentBytes)
        {
            return new PatchOutcome(PatchFailure.DocumentTooLarge);
        }

        if (Encoding.UTF8.GetByteCount(opsJson) > TimelineLimits.MaxOpsBytes)
        {
            return new PatchOutcome(PatchFailure.OpsTooLarge);
        }

        if (!TryInt(root, "baseRevision", out var baseRevision) || baseRevision < 1)
        {
            return new PatchOutcome(PatchFailure.Violations, Violations: [("baseRevision", "baseRevision is required: the revision this edit was made from (1 or more)")]);
        }

        if (timeline.Revision != baseRevision)
        {
            return new PatchOutcome(PatchFailure.Stale, Revision: timeline.Revision);
        }

        if (document is null)
        {
            return new PatchOutcome(PatchFailure.Violations, Violations: [("document", "document must not be null")]);
        }

        var violations = TimelineDocuments.Violations(timelines, projectId, timelineId, document);
        if (violations.Count > 0)
        {
            return new PatchOutcome(PatchFailure.Violations, Violations: violations);
        }

        for (var attempt = 0; ; attempt++)
        {
            if (document.Name != timeline.Name)
            {
                document = document with { Name = timeline.Name };
                documentJson = JsonSerializer.Serialize(document, EditTimelineJson.Options);
            }

            var now = DateTimeOffset.UtcNow;
            Func<Microsoft.Data.Sqlite.SqliteConnection, Microsoft.Data.Sqlite.SqliteTransaction, bool>? acceptSet = null;
            if (changeSetId is { } setId && changeSets.Find(timelineId, setId) is { } stagedSet)
            {
                if (!TryInt(root, "changeSetSeen", out var seenCount))
                {
                    return new PatchOutcome(PatchFailure.SeenRequired);
                }

                var staged = OpCount(stagedSet);
                if (seenCount < 0 || seenCount > staged)
                {
                    return new PatchOutcome(PatchFailure.SeenInvalid, $"changeSetSeen must be between 0 and {staged}, the number of actions in the set.");
                }

                acceptSet = changeSets.AcceptWithCommit(timelineId, setId, baseRevision, seenCount, Author, now, timeline.DocumentJson, documentJson!);
            }

            var commit = timelines.Commit(timelineId, baseRevision, documentJson!, opsJson, Author, HasRestoreMarker(opsElement), now, acceptSet, timeline.Name);
            if (commit.Status == TimelineCommitStatus.NameChanged && attempt < RenameRaceAttempts - 1 && timelines.Find(projectId, timelineId) is { } renamed && renamed.Revision == baseRevision)
            {
                timeline = renamed;
                continue;
            }

            return commit.Status switch
            {
                TimelineCommitStatus.Gone => new PatchOutcome(PatchFailure.TimelineNotFound),
                TimelineCommitStatus.Conflict or TimelineCommitStatus.NameChanged => new PatchOutcome(PatchFailure.Stale, Revision: commit.Revision),
                _ => new PatchOutcome(PatchFailure.None, Timeline: timeline with { Revision = commit.Revision, UpdatedAt = now }, Document: document),
            };
        }
    }

    private static async Task<IResult> ApplyOps(
        HttpContext context, LocalStore store, TimelineStore timelines, ChangeSetStore changeSets, Guid projectId, Guid timelineId)
    {
        using var body = await ReadBodyAsync(context);
        if (body.Failure is not null)
        {
            return body.Failure;
        }

        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound();
        }

        if (timelines.Find(projectId, timelineId) is not { } timeline)
        {
            return ToolNotFound();
        }

        var root = body.Root;
        if (!TryInt(root, "baseRevision", out var baseRevision) || baseRevision < 1)
        {
            return OpsRefusal(StatusCodes.Status400BadRequest, "BASE_REVISION_REQUIRED", "baseRevision is required: the revision this edit was made from (1 or more)");
        }

        if (Property(root, "undo") is { ValueKind: JsonValueKind.True })
        {
            if (Property(root, "changeSetId") is not null && !Guid.TryParse(Text(root, "changeSetId"), out _))
            {
                return InvalidRequest("changeSetId must be a GUID.");
            }

            if (!Guid.TryParse(Text(root, "changeSetId"), out var undoSetId))
            {
                return OpsRefusal(StatusCodes.Status400BadRequest, "CHANGE_SET_REQUIRED", "undo needs the changeSetId of the accepted set to reverse");
            }

            var undone = changeSets.Undo(timelineId, undoSetId, baseRevision, Author);
            return undone.Ok
                ? Results.Json(new JsonObject
                {
                    ["editTimelineId"] = timelineId.ToString("D"),
                    ["changeSetId"] = undoSetId.ToString("D"),
                    ["revision"] = undone.Revision,
                    ["applied"] = true,
                    ["appliedCount"] = undone.Count,
                })
                : UndoFailure(undone, undoSetId, baseRevision);
        }

        if (!TryReadOps(root, out var ops, out var opsFailure))
        {
            return opsFailure!;
        }

        if (ops.Count == 0)
        {
            return OpsRefusal(StatusCodes.Status400BadRequest, "NO_OPS", "ops must carry at least one edit op");
        }

        if (ops.Count > TimelineLimits.MaxOpsPerCall)
        {
            return OpsRefusal(StatusCodes.Status400BadRequest, "ACTION_CAP", $"at most {TimelineLimits.MaxOpsPerCall} edit ops may be applied in one call, found {ops.Count}");
        }

        for (var index = 0; index < ops.Count; index++)
        {
            var type = ops[index]["type"] is JsonValue value && value.TryGetValue(out string? word) ? word : null;
            if (string.IsNullOrEmpty(type))
            {
                return OpsRefusal(StatusCodes.Status400BadRequest, "INVALID_ARGUMENT", $"ops[{index}] must be an object with a string type", new { path = $"ops[{index}]" });
            }

            if (!TimelineLimits.OpTypes.Contains(type))
            {
                return OpsRefusal(StatusCodes.Status400BadRequest, "UNKNOWN_OP", $"'{type}' is not a member of the closed 34-op catalogue", new { path = $"ops[{index}]" });
            }
        }

        if (timeline.Revision != baseRevision)
        {
            return StaleOps(timeline.Revision, baseRevision);
        }

        var rationale = Text(root, "rationale");
        var staged = changeSets.Stage(timelineId, ops, Author, rationale, baseRevision);
        return staged.Ok ? StagedAnswer(timelineId, staged) : StageFailure(staged, baseRevision);
    }

    private static IResult Check(LocalStore store, TimelineStore timelines, Guid projectId, Guid timelineId)
    {
        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound();
        }

        if (timelines.Find(projectId, timelineId) is not { } timeline)
        {
            return ToolNotFound();
        }

        if (!TryRead(timeline, out var document))
        {
            return ApiResults.Error(StatusCodes.Status500InternalServerError, "TIMELINE_UNREADABLE", "The request was refused: timeline unreadable.");
        }

        var items = document.Tracks.Sum(track => track.Items.Count);
        var validation = EditTimelineValidator.Validate(document, TimelineDocuments.ContextFor(timelines, projectId, document));
        if (!validation.IsValid)
        {
            return ApiResults.Error(
                StatusCodes.Status422UnprocessableEntity,
                "DOCUMENT_INVALID",
                "The request was refused: invalid document.",
                new
                {
                    revision = timeline.Revision,
                    items,
                    stagedItems = 0,
                    documentItems = items,
                    violations = ViolationViews(validation.Violations),
                    unplacedAnchors = Array.Empty<object>(),
                });
        }

        return Results.Json(new JsonObject
        {
            ["revision"] = timeline.Revision,
            ["items"] = items,
            ["stagedItems"] = 0,
            ["lanes"] = new JsonObject(),
            ["writable"] = new JsonArray([.. TimelineLimits.Lanes.Select(lane => (JsonNode)JsonValue.Create(lane)!)]),
        });
    }

    private static IResult GetItem(LocalStore store, TimelineStore timelines, Guid projectId, Guid timelineId, string itemId)
    {
        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound();
        }

        if (timelines.Find(projectId, timelineId) is not { } timeline)
        {
            return ToolNotFound();
        }

        if (!TryRead(timeline, out var document))
        {
            return ApiResults.Error(StatusCodes.Status500InternalServerError, "TIMELINE_UNREADABLE", "The request was refused: timeline unreadable.");
        }

        var wanted = itemId.Trim();
        foreach (var track in document.Tracks)
        {
            var item = track.Items.FirstOrDefault(candidate => string.Equals(candidate.Id.ToString("D"), wanted, StringComparison.OrdinalIgnoreCase));
            if (item is null)
            {
                continue;
            }

            return Results.Json(new JsonObject
            {
                ["item"] = wanted,
                ["source"] = "document",
                ["kind"] = item.GetType().Name,
                ["track"] = track.Kind.ToString().ToLowerInvariant(),
                ["name"] = Fence(item.Name, 120),
            });
        }

        return ApiResults.Error(StatusCodes.Status400BadRequest, "UNKNOWN_ITEM", "The request was refused: unknown item.");
    }

    private sealed class RequestBody(JsonDocument? document, IResult? failure) : IDisposable
    {
        public JsonElement Root => document?.RootElement ?? default;

        public IResult? Failure => failure;

        public void Dispose() => document?.Dispose();
    }

    private static async Task<RequestBody> ReadBodyAsync(HttpContext context, bool flat = false, int cap = TimelineLimits.MaxRequestBodyBytes)
    {
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = cap + OverflowAllowance;
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > cap)
            {
                return new RequestBody(null, Refuse(
                    flat,
                    StatusCodes.Status413PayloadTooLarge,
                    "payload_too_large",
                    $"The request exceeds the {cap}-byte limit.",
                    new { maxRequestBodyBytes = cap }));
            }

            buffer.Write(chunk, 0, read);
        }

        if (buffer.Length == 0)
        {
            return new RequestBody(null, null);
        }

        try
        {
            return new RequestBody(JsonDocument.Parse(buffer.ToArray()), null);
        }
        catch (JsonException)
        {
            return new RequestBody(null, InvalidRequest("The request body is not valid JSON.", flat));
        }
    }

    private static JsonElement? Property(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(name, out var value)
        && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            ? value
            : null;

    private const int RenameRaceAttempts = 3;
    private const string UnreadableNameMessage = "name must be valid text.";

    private static string? Text(JsonElement root, string name)
    {
        if (Property(root, name) is not { ValueKind: JsonValueKind.String } value)
        {
            return null;
        }

        try
        {
            return value.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static bool HasUnreadableText(JsonElement root, string name)
    {
        if (Property(root, name) is not { ValueKind: JsonValueKind.String } value)
        {
            return false;
        }

        try
        {
            value.GetString();
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static IResult TimelineLimitRefusal(bool flat) =>
        Refuse(flat, StatusCodes.Status400BadRequest, TimelineLimits.TimelineLimitCode, TimelineLimits.TimelineLimitMessage);

    private static bool TryInt(JsonElement root, string name, out int value)
    {
        value = 0;
        return Property(root, name) is { ValueKind: JsonValueKind.Number } element && element.TryGetInt32(out value);
    }

    private static bool TryBind<T>(JsonElement element, out T? value, out string? problem)
    {
        try
        {
            value = element.Deserialize<T>(EditTimelineJson.BodyOptions);
            problem = null;
            return true;
        }
        catch (JsonException exception)
        {
            value = default;
            problem = $"The value at {exception.Path} could not be read.";
            return false;
        }
    }

    private static bool TryRead(TimelineRecord timeline, out EditTimeline document)
    {
        document = null!;
        try
        {
            var parsed = JsonSerializer.Deserialize<EditTimeline>(timeline.DocumentJson, EditTimelineJson.Options);
            if (parsed is null)
            {
                return false;
            }

            document = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadOps(JsonElement root, out List<JsonObject> ops, out IResult? failure)
    {
        ops = [];
        failure = null;
        if (Property(root, "ops") is not { } element)
        {
            failure = OpsRefusal(StatusCodes.Status400BadRequest, "INVALID_ARGUMENT", "ops is required: an array of edit ops");
            return false;
        }

        if (Encoding.UTF8.GetByteCount(element.GetRawText()) > TimelineLimits.MaxOpsBytes)
        {
            failure = OpsRefusal(
                StatusCodes.Status413PayloadTooLarge,
                "OPS_TOO_LARGE",
                $"the ops argument exceeds the {TimelineLimits.MaxOpsBytes}-byte limit",
                new { opsBytes = TimelineLimits.MaxOpsBytes });
            return false;
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            failure = OpsRefusal(StatusCodes.Status400BadRequest, "INVALID_ARGUMENT", "ops must be an array of edit ops");
            return false;
        }

        var index = 0;
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                failure = OpsRefusal(StatusCodes.Status400BadRequest, "INVALID_ARGUMENT", $"ops[{index}] must be an op object");
                return false;
            }

            ops.Add(JsonNode.Parse(item.GetRawText())!.AsObject());
            index++;
        }

        return true;
    }

    private static bool HasRestoreMarker(JsonElement? ops)
    {
        if (ops is not { ValueKind: JsonValueKind.Array } array)
        {
            return false;
        }

        return array.EnumerateArray().Any(op =>
            op.ValueKind == JsonValueKind.Object
            && op.TryGetProperty("type", out var type)
            && type.ValueKind == JsonValueKind.String
            && type.GetString() == "restore");
    }

    private static JsonObject Response(TimelineRecord timeline, EditTimeline document) => new()
    {
        ["id"] = timeline.Id.ToString("D"),
        ["projectId"] = timeline.ProjectId.ToString("D"),
        ["name"] = timeline.Name,
        ["revision"] = timeline.Revision,
        ["document"] = JsonSerializer.SerializeToNode(document, EditTimelineJson.Options),
        ["createdAt"] = timeline.CreatedAt.UtcDateTime,
        ["updatedAt"] = timeline.UpdatedAt.UtcDateTime,
    };

    private static IEnumerable<object> ViolationViews(IEnumerable<(string Path, string Message)> violations) =>
        violations.Select(v => (object)new { path = v.Path, message = v.Message });

    private static string Fence(string? text, int max) =>
        "<untrusted>" + OverlayTextSanitizer.Sanitize(text ?? string.Empty, max) + "</untrusted>";

    private static bool ProjectExists(LocalStore store, Guid projectId) => store.ListProjects().Any(p => p.Id == projectId);

    private static IResult Refuse(bool flat, int status, string code, string message, object? extras = null) =>
        flat ? ApiResults.FlatWith(status, code, message, extras) : ApiResults.Error(status, code, message, extras);

    private static IResult ProjectNotFound(bool flat = false) =>
        Refuse(flat, StatusCodes.Status404NotFound, "not_found", "The project was not found.");

    private static IResult TimelineNotFound(bool flat = false) =>
        Refuse(flat, StatusCodes.Status404NotFound, "not_found", "The timeline was not found.");

    private static IResult ToolNotFound() =>
        ApiResults.Error(StatusCodes.Status404NotFound, "NOT_FOUND", "The project, timeline or item was not found.");

    private static IResult InvalidRequest(string message, bool flat = false) =>
        Refuse(flat, StatusCodes.Status400BadRequest, "invalid_request", message);

    private static IResult InvalidDocument(IReadOnlyList<(string Path, string Message)> violations) =>
        ApiResults.Error(
            StatusCodes.Status400BadRequest,
            "invalid_document",
            "The timeline document is not valid.",
            new { violations = ViolationViews(violations) });

    private static IResult DocumentTooLarge(bool flat = false) =>
        Refuse(
            flat,
            StatusCodes.Status413PayloadTooLarge,
            "payload_too_large",
            $"The serialized document exceeds the {TimelineLimits.MaxDocumentBytes}-byte limit.",
            new { maxDocumentBytes = TimelineLimits.MaxDocumentBytes });

    private static IResult OpsTooLarge(bool flat) =>
        Refuse(
            flat,
            StatusCodes.Status413PayloadTooLarge,
            "payload_too_large",
            $"The serialized ops exceed the {TimelineLimits.MaxOpsBytes}-byte limit.",
            new { maxOpsBytes = TimelineLimits.MaxOpsBytes });

    private static IResult Stale(int currentRevision, bool flat = false) =>
        Refuse(
            flat,
            StatusCodes.Status409Conflict,
            "conflict",
            $"This timeline is at revision {currentRevision}; {RebaseHint}.",
            new { currentRevision });

    private static IResult StaleOps(int currentRevision, int baseRevision) =>
        ApiResults.Error(
            StatusCodes.Status409Conflict,
            "STALE_REVISION",
            $"The timeline is at revision {currentRevision}, not the {baseRevision} this edit was made from. Re-read it, then retry.",
            new { currentRevision, baseRevision });

    private static IResult OpsRefusal(int status, string code, string detail, object? extras = null) =>
        ApiResults.Error(status, code, Fence(detail, 300), extras);
}

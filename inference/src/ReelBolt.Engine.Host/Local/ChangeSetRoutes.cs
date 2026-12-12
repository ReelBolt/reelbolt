using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Engine.Local;

namespace ReelBolt.Engine.Host.Local;

public static partial class TimelineRoutes
{
    private const string DecidedBy = "api";

    private static IResult ListChanges(
        HttpContext context, LocalStore store, TimelineStore timelines, ChangeSetStore changeSets, Guid projectId, Guid timelineId)
    {
        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound();
        }

        if (timelines.Find(projectId, timelineId) is not { } timeline)
        {
            return ToolNotFound();
        }

        int? since = null;
        if (context.Request.Query.TryGetValue("sinceRevision", out var raw) && raw.Count > 0 && raw[0] is { Length: > 0 } text)
        {
            if (!int.TryParse(text, out var parsed))
            {
                return InvalidRequest("sinceRevision must be a whole number.");
            }

            since = parsed;
        }

        var pending = changeSets.Pending(timelineId);
        return Results.Json(new JsonObject
        {
            ["revision"] = timeline.Revision,
            ["changes"] = new JsonArray([.. timelines.RecentOps(timelineId, ChangeSetStore.MaxListed).Select(ChangeEntry)]),
            ["diff"] = PublicDiff(TimelineDiff.Between(timelines, timeline, since)),
            ["unplacedAnchors"] = new JsonArray(),
            ["pending"] = new JsonArray([.. pending.Select(set => (JsonNode)new JsonObject
            {
                ["change"] = Fence($"{OpCount(set)} edit op(s)", 160),
                ["items"] = new JsonArray(),
            })]),
            ["changeSets"] = new JsonArray([.. pending.Select(ChangeSetView)]),
        });
    }

    private static async Task<IResult> ApplyChanges(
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

        if (timelines.Find(projectId, timelineId) is null)
        {
            return ToolNotFound();
        }

        if (!TryChangeSetId(body.Root, out var changeSetId))
        {
            return InvalidRequest("changeSetId must be a GUID.");
        }

        int? baseRevision = TryInt(body.Root, "baseRevision", out var revision) ? revision : null;
        int? seen = TryInt(body.Root, "changeSetSeen", out var counted) ? counted : null;
        var outcome = changeSets.Accept(timelineId, changeSetId, baseRevision, seen, DecidedBy);
        if (!outcome.Ok)
        {
            return DecisionFailure(outcome, baseRevision ?? 0);
        }

        return Results.Json(new JsonObject
        {
            ["editTimelineId"] = timelineId.ToString("D"),
            ["changeSetId"] = outcome.ChangeSet!.Id.ToString("D"),
            ["revision"] = outcome.Revision,
            ["applied"] = true,
            ["appliedCount"] = outcome.Count,
            ["dropped"] = new JsonArray(),
        });
    }

    private static async Task<IResult> RejectChanges(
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

        if (timelines.Find(projectId, timelineId) is null)
        {
            return ToolNotFound();
        }

        if (!TryChangeSetId(body.Root, out var changeSetId))
        {
            return InvalidRequest("changeSetId must be a GUID.");
        }

        var outcome = changeSets.Reject(timelineId, changeSetId, DecidedBy);
        if (!outcome.Ok)
        {
            return DecisionFailure(outcome, 0);
        }

        return Results.Json(new JsonObject
        {
            ["changeSetId"] = outcome.ChangeSet!.Id.ToString("D"),
            ["state"] = ChangeSetStatus.Rejected,
            ["already"] = outcome.Already,
        });
    }

    private static JsonObject PublicDiff(JsonObject diff) =>
        diff["ok"] is JsonValue ? new JsonObject { ["fromRevision"] = 0, ["toRevision"] = 0 } : diff;

    private static bool TryChangeSetId(JsonElement root, out Guid? changeSetId)
    {
        changeSetId = null;
        if (Text(root, "changeSetId") is not { Length: > 0 } raw)
        {
            return Property(root, "changeSetId") is null;
        }

        if (!Guid.TryParse(raw, out var parsed))
        {
            return false;
        }

        changeSetId = parsed;
        return true;
    }

    private static IResult DecisionFailure(ChangeSetOutcome outcome, int baseRevision)
    {
        var setId = outcome.ChangeSet?.Id.ToString("D");
        return outcome.Failure switch
        {
            ChangeSetFailure.NotPending => ApiResults.Error(
                StatusCodes.Status409Conflict,
                "CHANGE_SET_NOT_PENDING",
                "The request was refused: change set not pending.",
                new { changeSetId = setId, state = outcome.State }),
            ChangeSetFailure.BaseRevisionRequired => OpsRefusal(
                StatusCodes.Status400BadRequest,
                "BASE_REVISION_REQUIRED",
                "baseRevision is required: the revision the caller staged against (1 or more)",
                new { changeSetId = setId }),
            ChangeSetFailure.Stale => ApiResults.Error(
                StatusCodes.Status409Conflict,
                "STALE_BASE",
                $"The timeline is at revision {outcome.Revision}, not {baseRevision}. Re-read the timeline and change set {setId}, then apply against revision {outcome.Revision}.",
                new { changeSetId = setId, currentRevision = outcome.Revision, baseRevision }),
            ChangeSetFailure.SetBehind => ApiResults.Error(
                StatusCodes.Status409Conflict,
                "CHANGE_SET_STALE",
                $"Change set {setId} was staged against revision {outcome.ChangeSet!.BaseRevision} but the timeline is at revision {outcome.Revision}. Re-read the timeline and the set, then apply again.",
                new { changeSetId = setId, currentRevision = outcome.Revision, baseRevision }),
            ChangeSetFailure.SeenMismatch => ApiResults.Error(
                StatusCodes.Status409Conflict,
                "CHANGE_SET_SEEN_MISMATCH",
                $"Change set {setId} holds {outcome.Count} staged actions, not the {outcome.Seen} you saw. Re-read the set, then apply the whole set.",
                new { changeSetId = setId, currentRevision = outcome.Revision, stagedActions = outcome.Count, changeSetSeen = outcome.Seen }),
            ChangeSetFailure.NotAccepted => ApiResults.Error(
                StatusCodes.Status409Conflict,
                "CHANGE_SET_NOT_ACCEPTED",
                $"Change set {setId} was not accepted: it changed, expired or was decided while this apply ran. Re-read it and the timeline at revision {outcome.Revision}.",
                new { changeSetId = setId, state = outcome.State, currentRevision = outcome.Revision }),
            ChangeSetFailure.OpRefused => OpsRefusal(
                StatusCodes.Status422UnprocessableEntity,
                "OP_REFUSED",
                outcome.OpRefusal!.Message,
                new { changeSetId = setId, path = outcome.OpRefusal.Op, reason = outcome.OpRefusal.Reason.ToString().ToLowerInvariant() }),
            ChangeSetFailure.Invalid => ApiResults.Error(
                StatusCodes.Status422UnprocessableEntity,
                "DOCUMENT_INVALID",
                "The request was refused: invalid document.",
                new
                {
                    changeSetId = setId,
                    revision = outcome.Revision,
                    violations = outcome.Violations!.Select(v => new { path = v.Path, message = Fence(v.Message, 300) }),
                }),
            ChangeSetFailure.DocumentTooLarge => DocumentTooLargeOps(),
            ChangeSetFailure.Unreadable => ApiResults.Error(StatusCodes.Status500InternalServerError, "TIMELINE_UNREADABLE", "The request was refused: timeline unreadable."),
            _ => ToolNotFound(),
        };
    }

    private static IResult DocumentTooLargeOps() =>
        OpsRefusal(
            StatusCodes.Status413PayloadTooLarge,
            "DOCUMENT_TOO_LARGE",
            $"the document this batch produces exceeds the {TimelineLimits.MaxDocumentBytes}-byte limit",
            new { maxDocumentBytes = TimelineLimits.MaxDocumentBytes });

    private static JsonNode ChangeEntry((int Revision, string OpsJson, string Author) entry) => new JsonObject
    {
        ["revision"] = entry.Revision,
        ["author"] = Fence(entry.Author, 120),
        ["actions"] = new JsonArray([.. OpTypes(entry.OpsJson).Select(type => (JsonNode?)JsonValue.Create(type))]),
    };

    private static IEnumerable<string> OpTypes(string opsJson)
    {
        try
        {
            return JsonNode.Parse(opsJson) is JsonArray array
                ? [.. array.Select(op => op is JsonObject o && o["type"] is JsonValue v && v.TryGetValue(out string? type) ? type : null).OfType<string>()]
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static JsonNode ChangeSetView(ChangeSetRecord set) => new JsonObject
    {
        ["id"] = set.Id.ToString("D"),
        ["status"] = set.Status,
        ["author"] = Fence(set.Author, 120),
        ["rationale"] = set.Rationale is null ? null : Fence(set.Rationale, 500),
        ["baseRevision"] = set.BaseRevision,
        ["opCount"] = OpCount(set),
        ["createdAt"] = set.CreatedAt.UtcDateTime,
        ["expiresAt"] = set.ExpiresAt.UtcDateTime,
    };

    private static int OpCount(ChangeSetRecord set) =>
        JsonNode.Parse(set.OpsJson) is JsonArray array ? array.Count : 0;

    private static IResult StagedAnswer(Guid timelineId, ChangeSetOutcome outcome)
    {
        var setId = outcome.ChangeSet!.Id.ToString("D");
        return Results.Json(new JsonObject
        {
            ["editTimelineId"] = timelineId.ToString("D"),
            ["changeSetId"] = setId,
            ["revision"] = outcome.Revision,
            ["staged"] = outcome.Count,
            ["applied"] = false,
            ["inverse"] = new JsonObject
            {
                ["stored"] = true,
                ["changeSetId"] = setId,
                ["ops"] = outcome.Count,
                ["note"] = "The undo program is stored with the change set and carries no document text here: reject the set before accept, or re-read the timeline.",
            },
        });
    }

    private static IResult StageFailure(ChangeSetOutcome outcome, int baseRevision) => outcome.Failure switch
    {
        ChangeSetFailure.Stale => StaleOps(outcome.Revision, baseRevision),
        ChangeSetFailure.OpRefused => OpsRefusal(
            StatusCodes.Status422UnprocessableEntity,
            "OP_REFUSED",
            outcome.OpRefusal!.Message,
            new { op = outcome.OpRefusal.Op, reason = outcome.OpRefusal.Reason.ToString().ToLowerInvariant() }),
        ChangeSetFailure.Invalid => ApiResults.Error(
            StatusCodes.Status422UnprocessableEntity,
            "VALIDATOR_VIOLATION",
            "The request was refused: invalid.",
            new { currentRevision = outcome.Revision, violations = ViolationViews(outcome.Violations!) }),
        ChangeSetFailure.DocumentTooLarge => DocumentTooLargeOps(),
        ChangeSetFailure.SetTooLarge => OpsRefusal(
            StatusCodes.Status413PayloadTooLarge,
            "CHANGE_SET_TOO_LARGE",
            $"the staged change set would exceed the {TimelineLimits.MaxRequestBodyBytes}-byte limit",
            new { maxRequestBodyBytes = TimelineLimits.MaxRequestBodyBytes }),
        ChangeSetFailure.HasOps => OpsRefusal(
            StatusCodes.Status400BadRequest,
            "CHANGE_SET_HAS_OPS",
            "this pending change set already holds an edit-op batch; accept or reject that set first, then stage this batch as its own set"),
        ChangeSetFailure.Busy => OpsRefusal(
            StatusCodes.Status409Conflict,
            "CHANGE_SET_BUSY",
            "another write staged a change set first; re-read it and retry"),
        ChangeSetFailure.Unreadable => ApiResults.Error(StatusCodes.Status500InternalServerError, "TIMELINE_UNREADABLE", "The request was refused: timeline unreadable."),
        _ => ToolNotFound(),
    };

    private static IResult UndoFailure(ChangeSetOutcome outcome, Guid changeSetId, int baseRevision) => outcome.Failure switch
    {
        ChangeSetFailure.NotApplied => OpsRefusal(
            StatusCodes.Status400BadRequest,
            "CHANGE_SET_NOT_APPLIED",
            $"change set {changeSetId} is {outcome.State}; only an accepted set has an undo to apply"),
        ChangeSetFailure.AlreadyUndone => OpsRefusal(
            StatusCodes.Status409Conflict,
            "CHANGE_SET_ALREADY_UNDONE",
            $"change set {changeSetId} was already undone; applying its reversal again would re-apply the edit to a document that no longer holds it"),
        ChangeSetFailure.UndoUnavailable => OpsRefusal(
            StatusCodes.Status400BadRequest,
            "UNDO_UNAVAILABLE",
            "this change set carries no stored undo program"),
        ChangeSetFailure.ActionCap => OpsRefusal(
            StatusCodes.Status400BadRequest,
            "ACTION_CAP",
            $"at most {TimelineLimits.MaxOpsPerCall} edit ops may be applied in one call, found {outcome.Count}"),
        ChangeSetFailure.Stale => StaleOps(outcome.Revision, baseRevision),
        ChangeSetFailure.OpRefused => StageFailure(outcome, baseRevision),
        ChangeSetFailure.Invalid => StageFailure(outcome, baseRevision),
        ChangeSetFailure.DocumentTooLarge => DocumentTooLargeOps(),
        ChangeSetFailure.Unreadable => StageFailure(outcome, baseRevision),
        _ => ToolNotFound(),
    };
}

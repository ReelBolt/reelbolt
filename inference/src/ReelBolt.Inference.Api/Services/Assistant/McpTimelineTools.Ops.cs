using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Assistant.McpListings;
using ReelBolt.Inference.Api.Services.EditTimelines;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ValidationResult = ReelBolt.Shared.Editing.ValidationResult;

namespace ReelBolt.Inference.Api.Services.Assistant;

/// <summary>
/// The closed 34-op edit surface of the timeline as one MCP tool. The op schema is the browser engine's own
/// catalogue (<c>web/lib/editing/engine/ops.ts</c>), applied by the shared <see cref="EditTimelineOpsApplier"/>,
/// validated by <see cref="EditTimelineValidator"/> and committed through <see cref="EditTimelineCommit"/> exactly
/// as <c>PATCH edit-timelines/{id}</c> writes. One tool, not thirty-four, because the op catalogue is closed and
/// already carries its own field validation: a typed per-op tool would duplicate that catalogue in the MCP schema,
/// drift from it on the next op, and turn one atomic edit into N separate calls that cannot share a revision.
/// </summary>
public sealed partial class McpTimelineToolFactory
{
    internal const int MaxOpsPerCall = McpTimelineHost.MaxActionsPerChangeSet;

    internal static readonly IReadOnlySet<string> OpTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "insert", "overwrite", "lift", "extract", "trim", "blade", "deleteGap", "closeGaps", "move", "setProperty",
        "addMarker", "setMarker", "removeMarker", "append", "replace", "fitToFill", "placeOnTop", "join", "nudge",
        "addTrack", "removeTrack", "moveTrack", "setTrackProperty", "setTimelineSettings", "setInOut", "setKeyframe",
        "removeKeyframe", "moveKeyframe", "retime", "addTransition", "removeTransition", "setColorGroup", "setSequence",
        "setBus",
    };

    private static string ApplyTimelineOpsShape(
        [Description("The ordered edit ops, each the browser engine's closed op object with a type: insert, overwrite, lift, extract, trim, blade, deleteGap, closeGaps, move, setProperty, addMarker, setMarker, removeMarker, append, replace, fitToFill, placeOnTop, join, nudge, addTrack, removeTrack, moveTrack, setTrackProperty, setTimelineSettings, setInOut, setKeyframe, removeKeyframe, moveKeyframe, retime, addTransition, removeTransition, setColorGroup, setSequence, setBus. At most 200 per call.")] JsonElement[] ops,
        [Description("The document revision the caller read (1 or more). A different revision is refused with the current one and nothing is written.")] int baseRevision,
        [Description("Undo instead of stage: true applies the stored undo program of the named change set as a new validated revision. Requires changeSetId and an accepted set.")] bool undo = false,
        [Description("With undo=true: the id of the accepted change set whose stored undo should be applied. Omit when staging.")] Guid? changeSetId = null) => string.Empty;

    public const string ApplyTimelineOpsDescription =
        "Applies one atomic batch of the editor's own edit ops to the timeline, through the same applier, validator and revision check " +
        "the editor's save uses. This is ONE tool rather than 34 typed ones because the op catalogue is closed (web/lib/editing/engine/ops.ts): " +
        "the ops already validate their own fields, so mirroring 34 argument structs here would duplicate that catalogue, drift from it when " +
        "a new op lands, and split one revision-checked edit into many calls. Pass { editTimelineId, baseRevision, ops: [...] }. The whole batch " +
        "is applied to a working copy, validated once and committed once: an unknown op, a malformed op or any validator violation refuses the " +
        "entire call and leaves the document, its revision and every open change set untouched. Staging returns { ok, editTimelineId, changeSetId, " +
        "revision, staged }; the whole batch waits in your pending change set for the person to accept or reject, and ApplyTimelineChanges accepts it. " +
        "The matching undo is stored with the set: call ApplyTimelineOps with { changeSetId, baseRevision, undo: true } after acceptance and it applies " +
        "that undo as a new validated revision (it never echoes document text). Needs the person's Edit permission; a foreign project, a " +
        "quarantine/output hold or a stale baseRevision (answered with currentRevision) writes nothing.";

    private async Task<string> ApplyTimelineOpsAsync(
        Guid projectId, EditTimelineEntity timeline, AIFunctionArguments arguments, Guid userId, Guid organizationId, string? clientLabel, DateTime now,
        CancellationToken ct)
    {
        if (!TryReadInt(arguments, "baseRevision", out int baseRevision) || baseRevision < 1)
            return OpsFail("invalid_argument", "BASE_REVISION_REQUIRED", "baseRevision is required: the revision this edit was made from (1 or more)");

        if (ReadFlag(arguments, "undo"))
        {
            if (!Guid.TryParse(ReadString(arguments, "changeSetId"), out Guid undoSetId))
                return OpsFail("invalid_argument", "CHANGE_SET_REQUIRED", "undo needs the changeSetId of the accepted set to reverse");
            return await UndoAsync(projectId, timeline, undoSetId, baseRevision, userId, organizationId, now, ct);
        }

        if (!TryReadOps(arguments, out List<JsonObject>? ops, out string? opsError, out bool opsTooLarge))
            return opsTooLarge
                ? OpsTooLarge("OPS_TOO_LARGE", $"the ops argument exceeds the {EditTimelinesController.MaxOpsBytes}-byte limit", "opsBytes", EditTimelinesController.MaxOpsBytes)
                : OpsFail("invalid_argument", "INVALID_ARGUMENT", opsError ?? "invalid ops");

        if (ops!.Count == 0)
            return OpsFail("invalid_argument", "NO_OPS", "ops must carry at least one edit op");

        if (ops.Count > MaxOpsPerCall)
            return OpsFail("action_cap", "ACTION_CAP", $"at most {MaxOpsPerCall} edit ops may be applied in one call, found {ops.Count}");

        for (int i = 0; i < ops.Count; i++)
        {
            string? type = ops[i]["type"] is JsonValue v && v.TryGetValue(out string? word) ? word : null;
            if (string.IsNullOrEmpty(type))
                return OpsFail("invalid_argument", "INVALID_ARGUMENT", $"ops[{i}] must be an object with a string type", $"ops[{i}]");
            if (!OpTypes.Contains(type))
                return OpsFail("invalid_argument", "UNKNOWN_OP", $"'{type}' is not a member of the closed 34-op catalogue", $"ops[{i}]");
        }

        if (timeline.Revision != baseRevision)
            return OpsStale(timeline.Revision, baseRevision);

        EditTimeline document;
        try
        {
            document = JsonSerializer.Deserialize<EditTimeline>(timeline.DocumentJson, EditTimelineJson.Options)
                ?? throw new JsonException();
        }
        catch (JsonException)
        {
            return Fail("timeline_unreadable");
        }

        OpBatchResult batch = new EditTimelineOpsApplier().ApplyBatch(document, ops);
        if (!batch.Applied)
        {
            PrimitiveRefusal refusal = batch.Refusal!;
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = "not_applicable",
                ["code"] = "OP_REFUSED",
                ["op"] = refusal.Op,
                ["reason"] = refusal.Reason.ToString().ToLowerInvariant(),
                ["detail"] = Fence(refusal.Message, 300),
            }.ToJsonString();
        }

        TimelineAudioCompanion.Result companions = await TimelineAnchorAttachment.ReconcileWithAudioAsync(
            db, projectId, batch.Document!, TimelineAudioCompanion.PlacedClipIds(ops), TimelineEditOrigin.Agent, ct);
        EditTimeline next = companions.Document;
        ops.AddRange(companions.Ops);
        if (Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(next, EditTimelineJson.Options)) > EditTimelinesController.MaxDocumentBytes)
            return OpsTooLarge("DOCUMENT_TOO_LARGE", $"the document this batch produces exceeds the {EditTimelinesController.MaxDocumentBytes}-byte limit", "maxDocumentBytes", EditTimelinesController.MaxDocumentBytes);

        EditTimelineValidationContext validationContext =
            await new EditTimelineValidationContextBuilder(db, storage!, logger).BuildAsync(projectId, next, ct);
        ValidationResult validation = EditTimelineValidator.Validate(next, validationContext);
        List<EditTimelineViolation> violations = [];
        if (next.Id != timeline.Id)
            violations.Add(new EditTimelineViolation("id", $"id must be this timeline's id {timeline.Id}, found {next.Id}"));
        if (next.ProjectId != projectId)
            violations.Add(new EditTimelineViolation("projectId", $"projectId must be this timeline's project {projectId}, found {next.ProjectId}"));
        violations.AddRange(validation.Violations.Select(v => new EditTimelineViolation(v.Path, v.Message)));
        if (violations.Count > 0)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = "invalid",
                ["code"] = "VALIDATOR_VIOLATION",
                ["currentRevision"] = timeline.Revision,
                ["violations"] = new JsonArray([.. violations.Select(v => (JsonNode)new JsonObject
                {
                    ["path"] = v.Path,
                    ["message"] = v.Message,
                })]),
            }.ToJsonString();
        }

        EditTimelineChangeSet? open = await db.EditTimelineChangeSets.AsNoTracking()
            .Where(c => c.ProjectId == projectId && c.TimelineId == timeline.Id && c.UserId == userId
                && c.Agent == McpAgent && c.Status == EditChangeSetStatus.Pending && (c.ExpiresAt == null || c.ExpiresAt > now))
            .OrderByDescending(c => c.CreatedAt)
            .FirstOrDefaultAsync(ct);

        JsonObject outcome = open?.OutcomeJson is { } existing
            ? JsonNode.Parse(existing)?.AsObject() ?? []
            : [];
        JsonArray groups = outcome["groups"] as JsonArray ?? [];
        JsonArray stagedOps = outcome[OpsKey] as JsonArray ?? [];
        if (stagedOps.Count > 0)
            return OpsFail("invalid_argument", "CHANGE_SET_HAS_OPS", "this pending change set already holds an edit-op batch; accept or reject that set first, then stage this batch as its own set");
        stagedOps.Add(new JsonArray([.. ops.Select(o => (JsonNode)o.DeepClone())]));
        groups.Add(new JsonObject
        {
            ["label"] = $"{ops.Count} edit op(s)",
            ["ops"] = new JsonArray([.. ops.Select(o => (JsonNode)o.DeepClone())]),
            ["touchedItemIds"] = new JsonArray(),
            ["touchesUserOwned"] = false,
            ["reason"] = null,
        });

        Guid changeSetId = open?.Id ?? Guid.NewGuid();
        outcome["proposalId"] = changeSetId.ToString();
        outcome["agent"] = McpAgent;
        outcome["groups"] = groups;
        outcome["rejected"] = outcome["rejected"] as JsonArray ?? new JsonArray();
        outcome[StagedKey] = outcome[StagedKey] as JsonArray ?? new JsonArray();
        outcome[OpsKey] = stagedOps;
        outcome[OpsAfterSeqKey] = StagedSeqOf(open?.OutcomeJson, StagedActionsOf(open?.OutcomeJson).Count).DefaultIfEmpty(0).Max();
        outcome[WritesKey] = JsonSerializer.SerializeToNode(
            WriteTimes(open?.OutcomeJson).Where(t => t > now.AddMinutes(-5)).Append(now).ToList(), StagedJson);
        outcome[RevisionKey] = StagedActionsOf(open?.OutcomeJson).Count + StagedOpsCount(stagedOps);
        outcome["summary"] = $"{groups.Count} change(s) to review.";
        outcome[UndoKey] = new JsonArray([.. companions.UndoProgram.Concat(batch.UndoProgram).Select(step => (JsonNode)step.DeepClone())]);
        string outcomeJson = outcome.ToJsonString();
        if (Encoding.UTF8.GetByteCount(outcomeJson) > EditTimelinesController.MaxRequestBodyBytes)
            return OpsTooLarge("CHANGE_SET_TOO_LARGE", $"the staged change set would exceed the {EditTimelinesController.MaxRequestBodyBytes}-byte limit", "maxRequestBodyBytes", EditTimelinesController.MaxRequestBodyBytes);

        if (!await TakeWriteSlotAsync(userId, projectId, organizationId, now, ledger: true, ct))
            return RateLimited;

        if (open is not null)
        {
            if (db.Database.IsRelational())
            {
                int changed = await db.EditTimelineChangeSets
                    .Where(c => c.Id == open.Id && c.Status == EditChangeSetStatus.Pending && c.UpdatedAt == open.UpdatedAt)
                    .ExecuteUpdateAsync(u => u
                        .SetProperty(c => c.OutcomeStatus, StatusCodes.Status200OK)
                        .SetProperty(c => c.OutcomeJson, outcomeJson)
                        .SetProperty(c => c.BaseRevision, timeline.Revision)
                        .SetProperty(c => c.UpdatedAt, now)
                        .SetProperty(c => c.ExpiresAt, now.AddHours(24)), ct);
                if (changed != 1)
                    return OpsFail("conflict", "CHANGE_SET_BUSY", "the open change set moved while this batch was staged; re-read it and retry");
            }
            else
            {
                DateTime? current = await db.EditTimelineChangeSets.AsNoTracking()
                    .Where(c => c.Id == open.Id && c.Status == EditChangeSetStatus.Pending).Select(c => (DateTime?)c.UpdatedAt).FirstOrDefaultAsync(ct);
                if (current != open.UpdatedAt)
                    return OpsFail("conflict", "CHANGE_SET_BUSY", "the open change set moved while this batch was staged; re-read it and retry");
                EditTimelineChangeSet tracked = await db.EditTimelineChangeSets.FirstAsync(c => c.Id == open.Id, ct);
                tracked.OutcomeStatus = StatusCodes.Status200OK;
                tracked.OutcomeJson = outcomeJson;
                tracked.BaseRevision = timeline.Revision;
                tracked.UpdatedAt = now;
                tracked.ExpiresAt = now.AddHours(24);
                await db.SaveChangesAsync(ct);
            }
        }
        else
        {
            if (await db.EditTimelineChangeSets.AsNoTracking().AnyAsync(
                    c => c.ProjectId == projectId && c.TimelineId == timeline.Id && c.UserId == userId && c.Agent == McpAgent
                        && c.Status == EditChangeSetStatus.Pending && c.ExpiresAt > now, ct))
                return OpsFail("conflict", "CHANGE_SET_BUSY", "another write staged a change set first; re-read it and retry");

            db.EditTimelineChangeSets.Add(new EditTimelineChangeSet
            {
                Id = changeSetId,
                ProjectId = projectId,
                TimelineId = timeline.Id,
                UserId = userId,
                OrganizationId = organizationId,
                Agent = McpAgent,
                ClientLabel = McpClientLabel.Sanitize(clientLabel) ?? McpClientLabel.Fallback,
                BaseRevision = timeline.Revision,
                OwnerInstance = EditChangeSets.InstanceId,
                CreatedAt = now,
                Status = EditChangeSetStatus.Pending,
                OutcomeStatus = StatusCodes.Status200OK,
                OutcomeJson = outcomeJson,
                UpdatedAt = now,
                ExpiresAt = now.AddHours(24),
            });
            await db.SaveChangesAsync(ct);
        }

        JsonObject answer = new()
        {
            ["ok"] = true,
            ["editTimelineId"] = timeline.Id.ToString(),
            ["changeSetId"] = changeSetId.ToString(),
            ["revision"] = timeline.Revision,
            ["staged"] = ops.Count,
            ["inverse"] = new JsonObject
            {
                ["stored"] = true,
                ["changeSetId"] = changeSetId.ToString(),
                ["ops"] = ops.Count,
                ["note"] = "The undo program is stored with the change set and carries no document text here: reject the set before accept, or re-read the timeline through ReadTimeline.",
            },
        };
        return answer.ToJsonString();
    }

    private static bool ReadFlag(AIFunctionArguments arguments, string key) =>
        arguments.TryGetValue(key, out object? raw) && raw switch
        {
            bool value => value,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            _ => false,
        };

    private async Task<string> UndoAsync(
        Guid projectId, EditTimelineEntity timeline, Guid changeSetId, int baseRevision, Guid userId, Guid organizationId, DateTime now, CancellationToken ct)
    {
        EditTimelineChangeSet? set = await db.EditTimelineChangeSets.AsNoTracking().FirstOrDefaultAsync(
            c => c.Id == changeSetId && c.ProjectId == projectId && c.TimelineId == timeline.Id && c.UserId == userId && c.Agent == McpAgent, ct);
        if (set is null) return Fail("not_found");
        if (set.Status != EditChangeSetStatus.Accepted)
            return OpsFail("invalid_argument", "CHANGE_SET_NOT_APPLIED", $"change set {changeSetId} is {StateWord(set.Status)}; only an accepted set has an undo to apply");
        if (WasUndone(set.OutcomeJson))
            return OpsFail("conflict", "CHANGE_SET_ALREADY_UNDONE", $"change set {changeSetId} was already undone; applying its reversal again would re-apply the edit to a document that no longer holds it");
        int actionCount = StagedActionsOf(set.OutcomeJson).Count;
        if (actionCount > 0)
            return OpsFail("invalid_argument", "UNDO_COVERS_OPS_ONLY", $"change set {changeSetId} also holds {actionCount} staged action(s); those must be reverted as their own change, and its stored undo covers only the edit-op batch");
        if (timeline.Revision != baseRevision) return OpsStale(timeline.Revision, baseRevision);

        List<JsonObject> undo = StagedUndoOf(set.OutcomeJson);
        if (undo.Count == 0) return OpsFail("invalid_argument", "UNDO_UNAVAILABLE", "this change set carries no stored undo program");
        if (undo.Count > MaxOpsPerCall)
            return OpsFail("action_cap", "ACTION_CAP", $"at most {MaxOpsPerCall} edit ops may be applied in one call, found {undo.Count}");

        EditTimeline document;
        try
        {
            document = JsonSerializer.Deserialize<EditTimeline>(timeline.DocumentJson, EditTimelineJson.Options)
                ?? throw new JsonException();
        }
        catch (JsonException)
        {
            return Fail("timeline_unreadable");
        }

        OpBatchResult batch = new EditTimelineOpsApplier().ApplyBatch(document, undo);
        if (!batch.Applied)
        {
            PrimitiveRefusal refusal = batch.Refusal!;
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = "not_applicable",
                ["code"] = "OP_REFUSED",
                ["op"] = refusal.Op,
                ["reason"] = refusal.Reason.ToString().ToLowerInvariant(),
                ["detail"] = Fence(refusal.Message, 300),
            }.ToJsonString();
        }

        EditTimeline next = await TimelineAnchorAttachment.ReconcileAsync(db, projectId, batch.Document!, ct);
        if (Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(next, EditTimelineJson.Options)) > EditTimelinesController.MaxDocumentBytes)
            return OpsTooLarge("DOCUMENT_TOO_LARGE", $"the undone document exceeds the {EditTimelinesController.MaxDocumentBytes}-byte limit", "maxDocumentBytes", EditTimelinesController.MaxDocumentBytes);

        EditTimelineValidationContext validationContext =
            await new EditTimelineValidationContextBuilder(db, storage!, logger).BuildAsync(projectId, next, ct);
        ValidationResult validation = EditTimelineValidator.Validate(next, validationContext);
        List<EditTimelineViolation> violations = [];
        if (next.Id != timeline.Id)
            violations.Add(new EditTimelineViolation("id", $"id must be this timeline's id {timeline.Id}, found {next.Id}"));
        if (next.ProjectId != projectId)
            violations.Add(new EditTimelineViolation("projectId", $"projectId must be this timeline's project {projectId}, found {next.ProjectId}"));
        violations.AddRange(validation.Violations.Select(v => new EditTimelineViolation(v.Path, v.Message)));
        if (violations.Count > 0)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = "invalid",
                ["code"] = "VALIDATOR_VIOLATION",
                ["currentRevision"] = timeline.Revision,
                ["violations"] = new JsonArray([.. violations.Select(v => (JsonNode)new JsonObject
                {
                    ["path"] = v.Path,
                    ["message"] = v.Message,
                })]),
            }.ToJsonString();
        }

        if (!await TakeWriteSlotAsync(userId, projectId, organizationId, now, ledger: true, ct))
            return RateLimited;

        EditTimelineEntity? tracked = await db.EditTimelines.FirstOrDefaultAsync(
            t => t.Id == timeline.Id && t.ProjectId == projectId && t.DeletedAt == null, ct);
        if (tracked is null) return Fail("not_found");

        EditCommitResult commit = await EditTimelineCommit.CommitAsync(
            db, tracked, baseRevision,
            JsonSerializer.Serialize(next, EditTimelineJson.Options),
            JsonSerializer.Serialize(undo, EditTimelineJson.Options),
            restore: false, now, userId,
            (retention?.CurrentValue ?? new EditingRetentionOptions()).AutoCheckpointWindow, ct,
            async token =>
            {
                EditTimelineChangeSet? trackedSet = await db.EditTimelineChangeSets.FirstOrDefaultAsync(c => c.Id == changeSetId, token)
                    ?? throw new InvalidOperationException($"change set {changeSetId} vanished during its undo");
                JsonObject body = JsonNode.Parse(trackedSet.OutcomeJson ?? "{}")!.AsObject();
                body[UndoneKey] = now.ToString("o");
                trackedSet.OutcomeJson = body.ToJsonString();
                trackedSet.UpdatedAt = now;
                await db.SaveChangesAsync(token);
            });

        if (commit.Status == EditCommitStatus.Gone) return Fail("not_found");
        if (commit.Status == EditCommitStatus.Conflict) return OpsStale(commit.Revision, baseRevision);

        return new JsonObject
        {
            ["ok"] = true,
            ["editTimelineId"] = timeline.Id.ToString(),
            ["changeSetId"] = changeSetId.ToString(),
            ["revision"] = commit.Revision,
            ["applied"] = undo.Count,
        }.ToJsonString();
    }

    internal const string OpsKey = "mcpOps";

    internal const string UndoKey = "mcpUndo";

    internal const string UndoneKey = "mcpUndoneAt";

    private static bool WasUndone(string? outcomeJson)
    {
        if (string.IsNullOrEmpty(outcomeJson)) return false;
        try
        {
            return JsonNode.Parse(outcomeJson) is JsonObject outcome && outcome[UndoneKey] is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static List<JsonObject> StagedUndoOf(string? outcomeJson)
    {
        if (string.IsNullOrEmpty(outcomeJson)) return [];
        try
        {
            return JsonNode.Parse(outcomeJson) is JsonObject outcome && outcome[UndoKey] is JsonArray undo
                ? [.. undo.Select(step => step!.AsObject())]
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static List<List<JsonObject>> StagedOpsOf(string? outcomeJson)
    {
        List<List<JsonObject>> batches = [];
        if (string.IsNullOrEmpty(outcomeJson)) return batches;
        try
        {
            if (JsonNode.Parse(outcomeJson) is not JsonObject outcome || outcome[OpsKey] is not JsonArray arrays) return batches;
            foreach (JsonNode? node in arrays)
            {
                if (node is not JsonArray batch) continue;
                batches.Add([.. batch.Select(op => op!.AsObject())]);
            }
        }
        catch (JsonException)
        {
        }

        return batches;
    }

    private static int StagedOpsCount(JsonArray stagedOps) => stagedOps.Sum(batch => batch?.AsArray().Count ?? 0);

    private static bool TryReadOps(AIFunctionArguments arguments, out List<JsonObject>? ops, out string? error, out bool tooLarge)
    {
        ops = null;
        error = null;
        tooLarge = false;
        if (!arguments.TryGetValue("ops", out object? raw) || raw is null)
        {
            error = "ops is required: an array of edit ops";
            return false;
        }

        JsonElement element = raw switch
        {
            JsonElement value => value,
            JsonNode node => JsonSerializer.SerializeToElement(node),
            _ => JsonSerializer.SerializeToElement(raw),
        };
        if (Encoding.UTF8.GetByteCount(element.GetRawText()) > EditTimelinesController.MaxOpsBytes)
        {
            tooLarge = true;
            return false;
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            error = "ops must be an array of edit ops";
            return false;
        }

        List<JsonObject> parsed = [];
        int index = 0;
        foreach (JsonElement item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                error = $"ops[{index}] must be an op object";
                return false;
            }

            parsed.Add(JsonNode.Parse(item.GetRawText())!.AsObject());
            index++;
        }

        ops = parsed;
        return true;
    }

    private static string OpsStale(int currentRevision, int baseRevision) => new JsonObject
    {
        ["ok"] = false,
        ["error"] = "conflict",
        ["status"] = StatusCodes.Status409Conflict,
        ["code"] = "STALE_REVISION",
        ["currentRevision"] = currentRevision,
        ["baseRevision"] = baseRevision,
        ["message"] = $"The timeline is at revision {currentRevision}, not the {baseRevision} this edit was made from. Re-read it, then retry.",
    }.ToJsonString();

    private static string OpsTooLarge(string code, string detail, string limitName, int limit) => new JsonObject
    {
        ["ok"] = false,
        ["error"] = "too_large",
        ["status"] = StatusCodes.Status413PayloadTooLarge,
        ["code"] = code,
        ["detail"] = Fence(detail, 300),
        [limitName] = limit,
    }.ToJsonString();

    private static string OpsFail(string error, string code, string detail, string? path = null)
    {
        JsonObject answer = new() { ["ok"] = false, ["error"] = error, ["code"] = code, ["detail"] = Fence(detail, 300) };
        if (path is not null) answer["path"] = path;
        return answer.ToJsonString();
    }
}

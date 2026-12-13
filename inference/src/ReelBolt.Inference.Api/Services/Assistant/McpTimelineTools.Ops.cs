using ReelBolt.Engine.Agentic;
using static ReelBolt.Engine.Agentic.TimelineAnswers;
using static ReelBolt.Engine.Agentic.TimelineOpsAnswers;
using static ReelBolt.Engine.Agentic.TimelineJson;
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
    internal const int MaxOpsPerCall = TimelineOpsArguments.MaxOpsPerCall;

    internal static readonly IReadOnlySet<string> OpTypes = TimelineOpsArguments.OpTypes;

    public const string ApplyTimelineOpsDescription = TimelineToolShapes.ApplyTimelineOpsDescription;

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

        if (!TimelineOpsArguments.TryReadOps(arguments.TryGetValue("ops", out object? rawOps) ? rawOps : null, EditTimelinesController.MaxOpsBytes, out List<JsonObject>? ops, out string? opsError, out bool opsTooLarge))
            return opsTooLarge
                ? OpsTooLarge("OPS_TOO_LARGE", $"the ops argument exceeds the {EditTimelinesController.MaxOpsBytes}-byte limit", "opsBytes", EditTimelinesController.MaxOpsBytes)
                : OpsFail("invalid_argument", "INVALID_ARGUMENT", opsError ?? "invalid ops");

        if (TimelineOpsArguments.Check(ops!) is { } opsRefusal)
            return OpsFail(opsRefusal);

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

        TimelineToolChangeSet? open = await _toolStore.FindOpenChangeSetAsync(projectId, timeline.Id, userId, McpAgent, now, ct);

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

        TimelineStageOutcome staged = await CreateRunner().StageOpsAsync(
            projectId, timeline.Id, userId, organizationId, McpAgent, clientLabel, timeline.Revision, now, outcomeJson, open,
            changeSetId, updateBaseRevision: true, ct);
        if (staged == TimelineStageOutcome.RateLimited)
            return RateLimited;
        if (staged == TimelineStageOutcome.Conflict)
            return OpsFail("conflict", "CHANGE_SET_BUSY", open is null
                ? "another write staged a change set first; re-read it and retry"
                : "the open change set moved while this batch was staged; re-read it and retry");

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

        if (!await _toolStore.TakeWriteSlotAsync(userId, projectId, organizationId, McpAgent, now, ledger: true, ct))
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

    internal const string OpsKey = TimelineStagedSet.OpsKey;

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

    internal static List<List<JsonObject>> StagedOpsOf(string? outcomeJson) => TimelineStagedSet.StagedOpsOf(outcomeJson);

    private static int StagedOpsCount(JsonArray stagedOps) => stagedOps.Sum(batch => batch?.AsArray().Count ?? 0);
}

using static ReelBolt.Engine.Agentic.TimelineAnswers;
using static ReelBolt.Engine.Agentic.TimelineSilenceTrimShapes;
using static ReelBolt.Engine.Agentic.TimelineOpsAnswers;
using static ReelBolt.Engine.Agentic.TimelineJson;
using ReelBolt.Engine.Agentic;
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Services.Assistant.McpListings;
using ReelBolt.Inference.Api.Services.EditTimelines;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Editing.Silence;

namespace ReelBolt.Inference.Api.Services.Assistant;

/// <summary>
/// The ApplySilenceTrim half of the MCP timeline host: the shared <see cref="SilenceTrimService"/> plans one silence
/// policy over the timeline's stored gaps, and the whole trim is staged as one pending change set built from the
/// closed op catalogue. Nothing is committed by the call: accept with ApplyTimelineChanges, whose stored undo is the
/// exact program that restores the document.
/// </summary>
public sealed partial class McpTimelineToolFactory
{
    public const string ApplySilenceTrimDescription = TimelineToolShapes.ApplySilenceTrimDescription;

    private async Task<string> RunApplySilenceTrimAsync(
        Guid projectId, EditTimelineEntity timeline, EditTimeline document, TimelineToolChangeSet? open, EditProposalView view,
        AIFunctionArguments arguments, Guid userId, Guid organizationId, string? clientLabel, DateTime now, CancellationToken ct)
    {
        if (!TryReadInt(arguments, "baseRevision", out int baseRevision) || baseRevision < 1)
            return OpsFail("invalid_argument", "BASE_REVISION_REQUIRED", "baseRevision is required: the revision this trim was made from (1 or more)");
        if (timeline.Revision != baseRevision)
            return OpsStale(timeline.Revision, baseRevision);

        if (ReadElement(arguments, "policy") is not { } policyJson || policyJson.ValueKind is not JsonValueKind.Object)
            return OpsFail("invalid_argument", "POLICY_REQUIRED", "policy is required: { mode, minSilenceMs, padMs, maxGapMs, sides }");

        SilenceTrimPolicyRequest? policyRequest;
        try
        {
            policyRequest = policyJson.Deserialize<SilenceTrimPolicyRequest>(EditTimelineJson.Options);
        }
        catch (JsonException)
        {
            return OpsFail("invalid_argument", "POLICY_INVALID", "policy must be an object of mode, minSilenceMs, padMs, maxGapMs and sides");
        }

        if (policyRequest is null)
            return OpsFail("invalid_argument", "POLICY_INVALID", "policy is required: { mode, minSilenceMs, padMs, maxGapMs, sides }");
        if (!policyRequest.TryToPolicy(out SilencePolicy policy, out string? policyField, out string? policyMessage))
            return OpsFail("invalid_argument", "POLICY_INVALID", policyMessage ?? "policy is required", policyField);

        IReadOnlyList<string>? mediaRefs = null;
        if (ReadElement(arguments, "scope") is { } scopeJson && scopeJson.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            if (scopeJson.ValueKind is not JsonValueKind.Object)
                return OpsFail("invalid_argument", "SCOPE_INVALID", "scope must be an object with an optional mediaRefs array");
            SilenceTrimScopeRequest? scopeRequest;
            try
            {
                scopeRequest = scopeJson.Deserialize<SilenceTrimScopeRequest>(EditTimelineJson.Options);
            }
            catch (JsonException)
            {
                return OpsFail("invalid_argument", "SCOPE_INVALID", "scope must be an object with an optional mediaRefs array");
            }

            if (scopeRequest?.MediaRefs is { Count: > 0 } references)
                mediaRefs = [.. references.Select(reference => ScopeRef(reference, view))];
        }

        SilenceTrimComputation computation = await new SilenceTrimService(db).ComputeAsync(document, policy, mediaRefs, ct);
        if (computation.Outcome == SilenceTrimOutcome.TooManyGaps)
            return RefusalAnswer("too_many_gaps", "TOO_MANY_GAPS", computation.Limit, computation.Count,
                $"The silence catalogue is too large to trim: {computation.Count} gaps, the limit is {computation.Limit}.");
        if (computation.Outcome == SilenceTrimOutcome.TooLarge)
            return RefusalAnswer("too_large", "SILENCE_TRIM_TOO_LARGE", computation.Limit, computation.Count,
                $"Trimming this many gaps would grow the timeline past {computation.Limit} bytes; trim a narrower scope.");

        JsonObject report = ReportJson(computation.Report);
        if (computation.Outcome == SilenceTrimOutcome.NoChange)
            return new JsonObject
            {
                ["ok"] = true,
                ["applied"] = false,
                ["revision"] = timeline.Revision,
                ["staged"] = 0,
                ["report"] = report
            }.ToJsonString();

        List<JsonObject> ops = TrimOps(document, computation.Document);
        if (ops.Count == 0)
            return new JsonObject
            {
                ["ok"] = true,
                ["applied"] = false,
                ["revision"] = timeline.Revision,
                ["staged"] = 0,
                ["report"] = report
            }.ToJsonString();

        OpBatchResult batch = new EditTimelineOpsApplier().ApplyBatch(document, ops);
        if (!batch.Applied)
            return OpsFail("not_applicable", "TRIM_REFUSED", batch.Refusal!.Message);

        int bytes = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(batch.Document, EditTimelineJson.Options));
        if (bytes > EditTimelinesController.MaxDocumentBytes)
            return RefusalAnswer("too_large", "SILENCE_TRIM_TOO_LARGE", EditTimelinesController.MaxDocumentBytes, bytes,
                $"Trimming this many gaps would grow the timeline past {EditTimelinesController.MaxDocumentBytes} bytes; trim a narrower scope.");

        if (open is not null && (open.Ops.Count > 0 || open.Actions.Count > 0))
            return OpsFail("invalid_argument", "CHANGE_SET_HAS_CHANGES",
                "this pending change set already holds staged changes; accept or reject that set first, then stage this trim as its own set");

        JsonObject outcome = open?.OutcomeJson is { } existing
            ? JsonNode.Parse(existing)?.AsObject() ?? []
            : [];
        JsonArray groups = outcome["groups"] as JsonArray ?? [];
        JsonArray stagedOps = outcome[OpsKey] as JsonArray ?? [];
        stagedOps.Add(new JsonArray([.. ops.Select(op => (JsonNode)op.DeepClone())]));
        groups.Add(new JsonObject
        {
            ["label"] = $"Silence trim ({policy.Mode})",
            ["ops"] = new JsonArray([.. ops.Select(op => (JsonNode)op.DeepClone())]),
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
        outcome[WritesKey] = JsonSerializer.SerializeToNode(
            WriteTimes(open?.OutcomeJson).Where(t => t > now.AddMinutes(-5)).Append(now).ToList(), StagedJson);
        outcome[RevisionKey] = StagedActionsOf(open?.OutcomeJson).Count + StagedOpsCount(stagedOps);
        outcome["summary"] = $"{groups.Count} change(s) to review.";
        outcome[UndoKey] = new JsonArray([.. batch.UndoProgram.Select(step => (JsonNode)step.DeepClone())]);
        string outcomeJson = outcome.ToJsonString();
        if (Encoding.UTF8.GetByteCount(outcomeJson) > EditTimelinesController.MaxRequestBodyBytes)
            return OpsTooLarge("CHANGE_SET_TOO_LARGE", $"the staged change set would exceed the {EditTimelinesController.MaxRequestBodyBytes}-byte limit", "maxRequestBodyBytes", EditTimelinesController.MaxRequestBodyBytes);

        TimelineStageOutcome staged = await CreateRunner().StageOpsAsync(
            projectId, timeline.Id, userId, organizationId, McpAgent, clientLabel, timeline.Revision, now, outcomeJson, open,
            changeSetId, updateBaseRevision: false, ct);
        if (staged == TimelineStageOutcome.RateLimited)
            return RateLimited;
        if (staged == TimelineStageOutcome.Conflict)
            return OpsFail("conflict", "CHANGE_SET_BUSY", open is null
                ? "another write staged a change set first; re-read it and retry"
                : "the open change set moved while this trim was staged; re-read it and retry");

        return new JsonObject
        {
            ["ok"] = true,
            ["applied"] = true,
            ["editTimelineId"] = timeline.Id.ToString(),
            ["changeSetId"] = changeSetId.ToString(),
            ["revision"] = timeline.Revision,
            ["landsAtRevision"] = timeline.Revision + 1,
            ["staged"] = ops.Count,
            ["report"] = report,
            ["inverse"] = new JsonObject
            {
                ["stored"] = true,
                ["changeSetId"] = changeSetId.ToString(),
                ["ops"] = batch.UndoProgram.Count,
                ["note"] = "The undo program is stored with the change set and carries no document text here: accept with ApplyTimelineChanges, or reject before accept.",
            },
        }.ToJsonString();
    }

    private static JsonElement? ReadElement(AIFunctionArguments arguments, string key)
    {
        if (!arguments.TryGetValue(key, out object? value) || value is null)
            return null;
        return value switch
        {
            JsonElement element => element,
            JsonNode node => JsonSerializer.SerializeToElement(node, EditTimelineJson.Options),
            _ => JsonSerializer.SerializeToElement(value, EditTimelineJson.Options)
        };
    }
}

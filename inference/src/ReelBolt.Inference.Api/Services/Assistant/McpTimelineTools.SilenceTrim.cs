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
    public const string ApplySilenceTrimDescription =
        "Trim silence out of this timeline with the same shared planner the editor's silence control uses: Remove ripples the " +
        "picture, Cap shortens a long gap to maxGapMs, Pad keeps padMs either side of speech, and Mute silences the sound in place. " +
        "Pass { editTimelineId, baseRevision, policy: { mode, minSilenceMs, padMs, maxGapMs, sides }, scope?: { mediaRefs } }. The whole " +
        "trim is staged as ONE pending change set for the person to accept or reject; the call never commits. The answer names the " +
        "gaps considered and touched, the seconds removed or muted, every gap left alone with its reason, and both revisions: revision is " +
        "the base the trim was staged against, landsAtRevision (revision + 1) is what ApplyTimelineChanges will land once accepted. The call " +
        "itself applies nothing. A stale baseRevision is refused with currentRevision. More than 20,000 gaps on one source or " +
        "50,000 across the request is refused before any work with the limit and the count, never truncated. Needs the person's Edit " +
        "permission; a foreign project writes nothing.";

    private static string ApplySilenceTrimShape(
        [Description("The document revision the caller read (1 or more). A different revision is refused with the current one and nothing is staged.")] int baseRevision,
        [Description("The shared silence policy: mode is Remove, Cap, Pad or Mute; minSilenceMs defaults to 300; padMs and maxGapMs default to 0; sides is Both, Before or After.")] JsonElement? policy = null,
        [Description("Optional scope narrowing the trim: { mediaRefs: [\"file:{guid}\" or a file alias like f1] }. Omit for every source the timeline uses.")] JsonElement? scope = null) => string.Empty;

    private async Task<string> RunApplySilenceTrimAsync(
        Guid projectId, EditTimelineEntity timeline, EditTimeline document, EditTimelineChangeSet? open, EditProposalView view,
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

        if (open is not null && (StagedOpsOf(open.OutcomeJson).Count > 0 || (ReadStaged(open)?.Count ?? 0) > 0))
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
                        .SetProperty(c => c.UpdatedAt, now)
                        .SetProperty(c => c.ExpiresAt, now.AddHours(24)), ct);
                if (changed != 1)
                    return OpsFail("conflict", "CHANGE_SET_BUSY", "the open change set moved while this trim was staged; re-read it and retry");
            }
            else
            {
                DateTime? current = await db.EditTimelineChangeSets.AsNoTracking()
                    .Where(c => c.Id == open.Id && c.Status == EditChangeSetStatus.Pending).Select(c => (DateTime?)c.UpdatedAt).FirstOrDefaultAsync(ct);
                if (current != open.UpdatedAt)
                    return OpsFail("conflict", "CHANGE_SET_BUSY", "the open change set moved while this trim was staged; re-read it and retry");
                EditTimelineChangeSet tracked = await db.EditTimelineChangeSets.FirstAsync(c => c.Id == open.Id, ct);
                tracked.OutcomeStatus = StatusCodes.Status200OK;
                tracked.OutcomeJson = outcomeJson;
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

    private static string ScopeRef(string reference, EditProposalView view)
    {
        string token = reference.Trim();
        return view.FileAliases.TryGetValue(token, out Guid file) ? $"file:{file:D}" : token;
    }

    private static string RefusalAnswer(string error, string code, int limit, int count, string message) => new JsonObject
    {
        ["ok"] = false,
        ["error"] = error,
        ["status"] = StatusCodes.Status422UnprocessableEntity,
        ["code"] = code,
        ["limit"] = limit,
        ["count"] = count,
        ["message"] = message
    }.ToJsonString();

    private static JsonObject ReportJson(SilenceTrimReport report) => new()
    {
        ["source"] = report.Source.ToString(),
        ["gapsConsidered"] = report.GapsConsidered,
        ["gapsTouched"] = report.GapsTouched,
        ["secondsRemoved"] = report.SecondsRemoved,
        ["secondsMuted"] = report.SecondsMuted,
        ["leftAlone"] = new JsonArray([.. report.LeftAlone.Select(gap => (JsonNode)new JsonObject
        {
            ["startSec"] = gap.StartSec,
            ["endSec"] = gap.EndSec,
            ["reason"] = gap.Reason.ToString()
        })])
    };

    /// <summary>
    /// The trim as the closed op catalogue expresses it: a changed track is removed and re-added whole at its own
    /// index, so any ripple or mute the service planned is written without a new op. Its inverse is the applier's own
    /// (remove the new track, add the old one back), so the stored undo restores the document exactly.
    /// </summary>
    private static List<JsonObject> TrimOps(EditTimeline before, EditTimeline after)
    {
        List<JsonObject> ops = [];
        int count = Math.Min(before.Tracks.Count, after.Tracks.Count);
        for (int index = 0; index < count; index++)
        {
            Track current = before.Tracks[index];
            Track updated = after.Tracks[index];
            if (JsonSerializer.Serialize(current, EditTimelineJson.Options) == JsonSerializer.Serialize(updated, EditTimelineJson.Options))
                continue;

            ops.Add(new JsonObject { ["type"] = "removeTrack", ["trackId"] = current.Id.ToString("D") });
            ops.Add(new JsonObject
            {
                ["type"] = "addTrack",
                ["index"] = index,
                ["track"] = JsonSerializer.SerializeToNode(updated, EditTimelineJson.Options)
            });
        }

        return ops;
    }
}

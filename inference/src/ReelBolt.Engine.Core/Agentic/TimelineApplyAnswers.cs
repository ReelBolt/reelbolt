using System.Text.Json.Nodes;
using ReelBolt.Shared.Editing;

namespace ReelBolt.Engine.Agentic;

/// <summary>The answers of ApplyTimelineChanges: applied, and each way an open set can fail to apply.</summary>
public static class TimelineApplyAnswers
{
    public static string StaleAnswer(Guid changeSetId, int currentRevision, int baseRevision, bool setBehind)
    {
        JsonObject answer = new()
        {
            ["ok"] = false,
            ["error"] = "conflict",
            ["status"] = TimelineOpsAnswers.ConflictStatus,
            ["code"] = setBehind ? "CHANGE_SET_STALE" : "STALE_BASE",
            ["changeSetId"] = changeSetId.ToString(),
            ["currentRevision"] = currentRevision,
            ["baseRevision"] = baseRevision,
            ["message"] = setBehind
                ? $"Change set {changeSetId} was staged against revision {baseRevision} but the timeline is at revision {currentRevision}. Re-read the timeline and the set, then apply again."
                : $"The timeline is at revision {currentRevision}, not {baseRevision}. Re-read the timeline and change set {changeSetId}, then apply against revision {currentRevision}."
        };
        return answer.ToJsonString();
    }

    public static string DroppedAnswer(Guid changeSetId, int currentRevision, List<string> dropped)
    {
        JsonObject answer = new()
        {
            ["ok"] = false,
            ["error"] = "change_set_dropped",
            ["code"] = "CHANGE_SET_DROPPED",
            ["changeSetId"] = changeSetId.ToString(),
            ["currentRevision"] = currentRevision,
            ["dropped"] = new JsonArray([.. dropped.Select(d => (JsonNode?)JsonValue.Create(TimelineAnswers.Fence(d, 200)))]),
            ["message"] = $"Change set {changeSetId} no longer applies as staged: re-read it and the timeline at revision {currentRevision}, then stage the dropped changes again."
        };
        return answer.ToJsonString();
    }

    public static string InvalidAnswer(Guid changeSetId, int revision, IEnumerable<(string Path, string Message)> violations)
    {
        JsonObject answer = new()
        {
            ["ok"] = false,
            ["error"] = "invalid_document",
            ["code"] = "DOCUMENT_INVALID",
            ["changeSetId"] = changeSetId.ToString(),
            ["revision"] = revision,
            ["violations"] = new JsonArray([.. violations.Select(v => (JsonNode?)new JsonObject
            {
                ["path"] = v.Path,
                ["message"] = TimelineAnswers.Fence(v.Message, 300)
            })])
        };
        return answer.ToJsonString();
    }

    public static string CompileRefusedAnswer(Guid changeSetId, string reason)
    {
        JsonObject answer = new()
        {
            ["ok"] = false,
            ["error"] = "not_applicable",
            ["code"] = "COMPILE_REFUSED",
            ["changeSetId"] = changeSetId.ToString(),
            ["detail"] = TimelineAnswers.Fence(reason, 300)
        };
        return answer.ToJsonString();
    }

    public static string OpRefusedAnswer(Guid changeSetId, PrimitiveRefusal refusal)
    {
        JsonObject answer = new()
        {
            ["ok"] = false,
            ["error"] = "not_applicable",
            ["code"] = "OP_REFUSED",
            ["changeSetId"] = changeSetId.ToString(),
            ["path"] = refusal.Op,
            ["reason"] = refusal.Reason.ToString().ToLowerInvariant(),
            ["detail"] = TimelineAnswers.Fence(refusal.Message, 300)
        };
        return answer.ToJsonString();
    }

    /// <summary>The apply lost the accept-on-commit race: the set changed, expired or was decided while this apply ran.</summary>
    public static string NotAcceptedAnswer(Guid changeSetId, string state, int currentRevision, int? stagedActions)
    {
        JsonObject answer = new()
        {
            ["ok"] = false,
            ["error"] = "conflict",
            ["status"] = TimelineOpsAnswers.ConflictStatus,
            ["code"] = "CHANGE_SET_NOT_ACCEPTED",
            ["changeSetId"] = changeSetId.ToString(),
            ["state"] = state,
            ["currentRevision"] = currentRevision,
            ["message"] = $"Change set {changeSetId} was not accepted: it changed, expired or was decided while this apply ran. Re-read it and the timeline at revision {currentRevision}."
        };
        if (stagedActions is { } count)
            answer["stagedActions"] = count;
        return answer.ToJsonString();
    }

    public static string AppliedAnswer(Guid timelineId, Guid changeSetId, int revision, int applied, IReadOnlyList<string> dropped)
    {
        JsonObject answer = new()
        {
            ["ok"] = true,
            ["editTimelineId"] = timelineId.ToString(),
            ["changeSetId"] = changeSetId.ToString(),
            ["revision"] = revision,
            ["applied"] = applied,
            ["dropped"] = new JsonArray([.. dropped.Select(d => (JsonNode?)JsonValue.Create(TimelineAnswers.Fence(d, 200)))])
        };
        return answer.ToJsonString();
    }
}

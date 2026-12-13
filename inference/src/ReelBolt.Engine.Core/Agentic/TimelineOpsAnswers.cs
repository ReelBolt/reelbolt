using System.Text.Json.Nodes;

namespace ReelBolt.Engine.Agentic;

/// <summary>The refusal answers of the edit-op tools: stale revision, too large and the coded invalid-argument family.</summary>
public static class TimelineOpsAnswers
{
    public const int ConflictStatus = 409;

    public const int PayloadTooLargeStatus = 413;

    public static string OpsStale(int currentRevision, int baseRevision) => new JsonObject
    {
        ["ok"] = false,
        ["error"] = "conflict",
        ["status"] = ConflictStatus,
        ["code"] = "STALE_REVISION",
        ["currentRevision"] = currentRevision,
        ["baseRevision"] = baseRevision,
        ["message"] = $"The timeline is at revision {currentRevision}, not the {baseRevision} this edit was made from. Re-read it, then retry.",
    }.ToJsonString();

    public static string OpsTooLarge(string code, string detail, string limitName, int limit) => new JsonObject
    {
        ["ok"] = false,
        ["error"] = "too_large",
        ["status"] = PayloadTooLargeStatus,
        ["code"] = code,
        ["detail"] = TimelineAnswers.Fence(detail, 300),
        [limitName] = limit,
    }.ToJsonString();

    public static string OpsFail(string error, string code, string detail, string? path = null)
    {
        JsonObject answer = new() { ["ok"] = false, ["error"] = error, ["code"] = code, ["detail"] = TimelineAnswers.Fence(detail, 300) };
        if (path is not null) answer["path"] = path;
        return answer.ToJsonString();
    }

    public static string OpsFail(TimelineOpsRefusal refusal) => OpsFail(refusal.Error, refusal.Code, refusal.Detail, refusal.Path);
}

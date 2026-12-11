using System.Text.Json.Nodes;
using ReelBolt.Shared.Editing;

namespace ReelBolt.Engine.Agentic;

/// <summary>The shapes of the answers a timeline tool gives back: refusals, fenced untrusted text and the reject confirmation.</summary>
public static class TimelineAnswers
{
    public static string Fail(string error) => new JsonObject { ["ok"] = false, ["error"] = error }.ToJsonString();

    public static string FailReason(string reason) => new JsonObject { ["ok"] = false, ["error"] = reason, ["reason"] = reason }.ToJsonString();

    public static string Fence(string? text, int max) =>
        "<untrusted>" + OverlayTextSanitizer.Sanitize(text ?? string.Empty, max) + "</untrusted>";

    public static string CreateFailure(string error, string? detail) =>
        new JsonObject
        {
            ["ok"] = false,
            ["error"] = error,
            ["detail"] = Fence(detail, 300)
        }.ToJsonString();

    public static string RejectAnswer(Guid changeSetId, string state, bool already) => new JsonObject
    {
        ["ok"] = true,
        ["changeSetId"] = changeSetId.ToString(),
        ["state"] = state,
        ["already"] = already
    }.ToJsonString();
}

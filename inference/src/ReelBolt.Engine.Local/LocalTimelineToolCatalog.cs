using System.Text.Json.Nodes;
using ReelBolt.Engine.Agentic;

namespace ReelBolt.Engine.Local;

/// <summary>
/// The timeline tools the local engine cannot serve in this cut. Their names are the hosted MCP catalog's own; the local tool
/// dispatcher answers <c>not_available_locally</c> for each, never a silent fallback.
/// </summary>
public static class LocalTimelineToolCatalog
{
    public const string NotAvailableLocally = "not_available_locally";

    /// <summary>Appended to the description of every published tool the local engine refuses, so the caller sees it in the list.</summary>
    public const string LocalUnavailableNote = "Not available in the local editor.";

    public const string AskSpecialist = "AskSpecialist";
    public const string CreateEditTimelineFromRun = "CreateEditTimelineFromRun";
    public const string RenderTimeline = "RenderTimeline";
    public const string GetTimelineRender = "GetTimelineRender";
    public const string FollowSubject = "FollowSubject";
    public const string ApplyRegionEffect = "ApplyRegionEffect";
    public const string PinScreen = "PinScreen";

    public static readonly IReadOnlySet<string> HostedOnly = new HashSet<string>(StringComparer.Ordinal)
    {
        AskSpecialist,
        CreateEditTimelineFromRun,
        RenderTimeline,
        GetTimelineRender,
        FollowSubject,
        ApplyRegionEffect,
        PinScreen
    };

    public static bool IsHostedOnly(string toolName) => HostedOnly.Contains(toolName);

    /// <summary>True for every published tool the local dispatcher answers <c>not_available_locally</c>: the hosted-only set plus <see cref="TimelineToolNames.ApplySilenceTrim"/>.</summary>
    public static bool RefusedLocally(string toolName) => HostedOnly.Contains(toolName) || toolName == TimelineToolNames.ApplySilenceTrim;

    public static string Unavailable(string toolName) => new JsonObject
    {
        ["ok"] = false,
        ["error"] = NotAvailableLocally,
        ["tool"] = toolName,
        ["message"] = $"'{toolName}' is not available on the local engine yet."
    }.ToJsonString();
}

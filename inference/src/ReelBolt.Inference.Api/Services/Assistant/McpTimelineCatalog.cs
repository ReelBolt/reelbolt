namespace ReelBolt.Inference.Api.Services.Assistant;

/// <summary>
/// The shared project engine's timeline tools as the MCP catalog publishes them (the MCP host of the shared tools,
/// docs/design/shared-project-engine.md "Write tools"). They are MCP-only: the in-app chat tool set is unchanged, so they are not
/// in <see cref="AssistantToolProvider"/> and the in-app drift tables do not list them; this class is their one classification
/// (annotations, cost class, directory-listing class). Every tool is exactly read-only or destructive.
/// </summary>
public static class McpTimelineCatalog
{
    /// <summary>The optional argument that picks one edit timeline of the call's project (a guid); stripped before the tool runs.</summary>
    public const string TimelineArgument = "editTimelineId";

    /// <summary>Creates a blank edit timeline in the call's project.</summary>
    public const string CreateEditTimeline = "CreateEditTimeline";

    /// <summary>Creates an edit timeline seeded from one workflow step result's timeline manifest.</summary>
    public const string CreateEditTimelineFromRun = "CreateEditTimelineFromRun";

    /// <summary>Applies the caller's own open staged change set to the document through the PATCH write core.</summary>
    public const string ApplyTimelineChanges = "ApplyTimelineChanges";

    /// <summary>Records the caller's decision to turn their own open staged change set down.</summary>
    public const string RejectTimelineChanges = "RejectTimelineChanges";

    /// <summary>Applies one atomic batch of the editor's closed 34-op catalogue through the PATCH write core.</summary>
    public const string ApplyTimelineOps = "ApplyTimelineOps";

    /// <summary>Follows one tracked subject of the clip under an anchor, writing the camera path as transform keys.</summary>
    public const string FollowSubject = "FollowSubject";

    /// <summary>Applies a region effect over one segmentation track of the clip under an anchor.</summary>
    public const string ApplyRegionEffect = "ApplyRegionEffect";

    /// <summary>Pins content into one tracked screen region of the clip under an anchor, as intent resolved at render.</summary>
    public const string PinScreen = "PinScreen";

    /// <summary>Trims silence from the timeline with the shared planner, staging the whole ripple as one change set.</summary>
    public const string ApplySilenceTrim = "ApplySilenceTrim";

    /// <summary>Starts a render of the timeline through the hidden <c>TimelineRender</c> workflow.</summary>
    public const string RenderTimeline = "RenderTimeline";

    /// <summary>Polls one render of the timeline and, when it is done, mints a short-lived download link.</summary>
    public const string GetTimelineRender = "GetTimelineRender";

    /// <summary>Reads one bounded window of one stored analysis kind of a project media file.</summary>
    public const string GetMediaAnalysis = "GetMediaAnalysis";

    /// <summary>Reads the stored transcript words of a project media file inside a required time window.</summary>
    public const string ReadProjectTranscript = "ReadProjectTranscript";

    /// <summary>True for the two tools that decide the caller's own open staged set instead of staging another change.</summary>
    public static bool DecidesChangeSet(string? name) => name is ApplyTimelineChanges or RejectTimelineChanges;

    /// <summary>The tools that read: free, read-only.</summary>
    public static readonly IReadOnlyList<string> ReadTools =
        ["ReadTimeline", "DescribeTimelineItem", "ListTimelineChanges", "CheckTimeline", GetTimelineRender,
            GetMediaAnalysis, ReadProjectTranscript];

    /// <summary>
    /// The tools that write: the two create tools write one new document; RenderTimeline queues one hidden run;
    /// every other one only stages into the open change set. All are published destructive.
    /// </summary>
    public static readonly IReadOnlyList<string> WriteTools =
    [
        CreateEditTimeline, CreateEditTimelineFromRun, ApplyTimelineChanges, RejectTimelineChanges, RenderTimeline,
        ApplyTimelineOps, "KeepSpans", "RemoveSpan", "PlaceMusic", "PlaceSound", "AddTitle", "AddGraphicAsset", "SetLook",
        "AddMove", "AddRamp", "AddFlash", FollowSubject, ApplyRegionEffect, PinScreen, ApplySilenceTrim, "ReviseItem", "RemoveItem", "AddNote"
    ];

    /// <summary>True for the tools that create a timeline instead of staging a change into an existing one.</summary>
    public static bool CreatesTimeline(string? name) => name is CreateEditTimeline or CreateEditTimelineFromRun;

    /// <summary>True for the one tool that queues a render: it starts a paid run through the workflow credit gate.</summary>
    public static bool StartsRender(string? name) => name is RenderTimeline;

    /// <summary>The one tool that runs a specialist agent turn: it stages like a write and spends credits, so it is published destructive and Platform-billed.</summary>
    public const string AskSpecialist = "AskSpecialist";

    /// <summary>Every timeline tool name, reads first.</summary>
    public static readonly IReadOnlyList<string> All = [.. ReadTools, .. WriteTools, AskSpecialist];

    private static readonly IReadOnlySet<string> Names = new HashSet<string>(All, StringComparer.Ordinal);
    private static readonly IReadOnlySet<string> Reads = new HashSet<string>(ReadTools, StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, string> Titles = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["ReadTimeline"] = "Read the timeline",
        ["DescribeTimelineItem"] = "Describe a timeline item",
        ["ListTimelineChanges"] = "List timeline changes",
        ["CheckTimeline"] = "Check the timeline",
        [CreateEditTimeline] = "Create a timeline",
        [CreateEditTimelineFromRun] = "Create a timeline from a run",
        [ApplyTimelineChanges] = "Apply my staged timeline changes",
        [RejectTimelineChanges] = "Reject my staged timeline changes",
        [RenderTimeline] = "Render the timeline",
        [ApplyTimelineOps] = "Apply edit ops",
        [GetTimelineRender] = "Get a timeline render",
        [GetMediaAnalysis] = "Get media analysis",
        [ReadProjectTranscript] = "Read the transcript",
        ["KeepSpans"] = "Keep spans",
        ["RemoveSpan"] = "Remove a span",
        ["PlaceMusic"] = "Place music",
        ["PlaceSound"] = "Place a sound",
        ["AddTitle"] = "Add a title",
        ["AddGraphicAsset"] = "Add a graphic",
        ["SetLook"] = "Set the look",
        ["AddMove"] = "Add a camera move",
        ["AddRamp"] = "Add a speed ramp",
        ["AddFlash"] = "Add a flash",
        [FollowSubject] = "Follow a subject",
        [ApplyRegionEffect] = "Apply a region effect",
        [PinScreen] = "Pin a screen",
        [ApplySilenceTrim] = "Trim silence",
        ["ReviseItem"] = "Revise an item",
        ["RemoveItem"] = "Remove an item",
        ["AddNote"] = "Add a note",
        [AskSpecialist] = "Ask a specialist"
    };

    public static bool Contains(string? name) => name is not null && Names.Contains(name);

    public static bool IsRead(string name) => Reads.Contains(name);

    /// <summary>The annotation of a timeline tool, or null for any other name.</summary>
    public static AssistantToolAnnotation? Annotation(string? name) =>
        !Contains(name)
            ? null
            : new AssistantToolAnnotation(Titles[name!], ReadOnlyHint: IsRead(name!), DestructiveHint: !IsRead(name!),
                IdempotentHint: IsRead(name!) || name == RejectTimelineChanges, OpenWorldHint: false);

    /// <summary>The cost class of a timeline tool: free (no model call; a write only stages), or null for any other name.</summary>
    public static AssistantToolCost? Cost(string? name) =>
        !Contains(name)
            ? null
            : name == AskSpecialist
                ? new AssistantToolCost(
                    AssistantToolCostKind.PlatformBilled,
                    [ReelBolt.Shared.Data.Models.InferenceProviderCapability.Chat],
                    "Runs one colour, sound or motion-graphics agent turn on a Platform chat model: estimate first, held, settled at the metered amount.")
            : new AssistantToolCost(
                AssistantToolCostKind.Free,
                [],
                IsRead(name!)
                    ? name is GetMediaAnalysis or ReadProjectTranscript
                        ? "Reads stored media analysis or transcript words inside one time window; no model call, no media leaves."
                        : "Reads the timeline and its pending change set; no model call."
                    : CreatesTimeline(name)
                        ? "Creates a new edit timeline; no model call."
                        : name == RenderTimeline
                            ? "Starts the hidden TimelineRender workflow; the run is charged by its workflow credit gate, not the turn."
                            : name == ApplyTimelineChanges
                                ? "Applies the caller's own open staged change set to the document through the PATCH write core; no model call."
                                : name == ApplyTimelineOps
                                    ? "Applies one atomic batch of the editor's closed op catalogue through the PATCH write core; no model call."
                                    : name == RejectTimelineChanges
                                        ? "Records that the caller turned its own open staged change set down; no model call."
                                        : "Stages one change into the open change set; no model call.");

    /// <summary>The per-directory classification rows (docs for the mcp-directory-listings initiative; mirrored in mcp-timeline-tools.classification.json).</summary>
    public static IReadOnlyList<(string Name, string Title, string Class, bool ReadOnly, bool Destructive, string Scope, string Writes)> Classification() =>
    [
        .. All.Select(n => (
            n,
            Titles[n],
            IsRead(n) ? "read" : n == AskSpecialist ? "specialist-spend" : StartsRender(n) ? "render-start" : "stage-write",
            IsRead(n),
            !IsRead(n),
            "tools",
            IsRead(n)
                ? "nothing"
                : CreatesTimeline(n)
                    ? "one new edit timeline (the document is created once and is not staged)"
                    : StartsRender(n)
                        ? "one hidden TimelineRender workflow and its execution (one run; the document is never touched)"
                        : n == ApplyTimelineChanges
                        ? "the open staged change set and the timeline document (one revision, the set accepted in the same transaction)"
                        : n == ApplyTimelineOps
                        ? "the timeline document (one revision; the whole op batch or nothing)"
                        : n == RejectTimelineChanges
                            ? "the decision on the open staged change set (the document is never touched)"
                            : "the open staged change set (the document is never touched; the person accepts it in the editor)"))
    ];
}

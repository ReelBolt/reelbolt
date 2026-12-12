namespace ReelBolt.Engine.Agentic;

/// <summary>
/// The names and read/write classification of the shared timeline tools. The hosted MCP catalog owns the annotations,
/// cost class and directory classification; this type is the one place a local host and the hosted catalog read the names from.
/// </summary>
public static class TimelineToolNames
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

    /// <summary>The one tool that runs a specialist agent turn: it stages like a write and spends credits.</summary>
    public const string AskSpecialist = "AskSpecialist";

    /// <summary>The tools that read: free, read-only.</summary>
    public static readonly IReadOnlyList<string> ReadTools =
    [
        "ReadTimeline", "DescribeTimelineItem", "ListTimelineChanges", "CheckTimeline", GetTimelineRender,
        GetMediaAnalysis, ReadProjectTranscript
    ];

    /// <summary>
    /// The tools that write: the two create tools write one new document; RenderTimeline queues one hidden run;
    /// every other one only stages into the open change set.
    /// </summary>
    public static readonly IReadOnlyList<string> WriteTools =
    [
        CreateEditTimeline, CreateEditTimelineFromRun, ApplyTimelineChanges, RejectTimelineChanges, RenderTimeline,
        ApplyTimelineOps, "KeepSpans", "RemoveSpan", "PlaceMusic", "PlaceSound", "AddTitle", "AddGraphicAsset", "SetLook",
        "AddMove", "AddRamp", "AddFlash", FollowSubject, ApplyRegionEffect, PinScreen, ApplySilenceTrim,
        "ReviseItem", "RemoveItem", "AddNote"
    ];

    /// <summary>Every timeline tool name, reads first.</summary>
    public static readonly IReadOnlyList<string> All = [.. ReadTools, .. WriteTools, AskSpecialist];

    /// <summary>The shown title of every timeline tool, keyed by name.</summary>
    public static readonly IReadOnlyDictionary<string, string> Titles = new Dictionary<string, string>(StringComparer.Ordinal)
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

    private static readonly IReadOnlySet<string> Names = new HashSet<string>(All, StringComparer.Ordinal);
    private static readonly IReadOnlySet<string> Reads = new HashSet<string>(ReadTools, StringComparer.Ordinal);

    /// <summary>True for the two tools that decide the caller's own open staged set instead of staging another change.</summary>
    public static bool DecidesChangeSet(string? name) => name is ApplyTimelineChanges or RejectTimelineChanges;

    /// <summary>True for the tools that create a timeline instead of staging a change into an existing one.</summary>
    public static bool CreatesTimeline(string? name) => name is CreateEditTimeline or CreateEditTimelineFromRun;

    /// <summary>True for the one tool that queues a render: it starts a paid run through the workflow credit gate.</summary>
    public static bool StartsRender(string? name) => name is RenderTimeline;

    public static bool Contains(string? name) => name is not null && Names.Contains(name);

    public static bool IsRead(string name) => Reads.Contains(name);
}

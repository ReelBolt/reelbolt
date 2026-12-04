namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>Why a write was refused. A typed answer the agent or the engine can act on, never an exception. Append-only.</summary>
public enum TimelineRefusalReason
{
    /// <summary>The batch's base revision is not the head: optimistic concurrency, the caller re-reads.</summary>
    StaleBase,

    /// <summary>The execution no longer names this instance as lease owner.</summary>
    LeaseLost,

    /// <summary>An action targets a lane the step does not declare in <c>writes</c>.</summary>
    LaneNotWritable,

    /// <summary>The folded document failed <c>EditTimelineValidator</c>.</summary>
    ValidatorRefused,

    /// <summary>More actions than the per-step cap.</summary>
    TooManyActions,

    /// <summary>No run timeline row for the execution.</summary>
    UnknownRun,

    /// <summary>The run predates the project's content quarantine marker: its timeline is not served.</summary>
    Quarantined,

    /// <summary>A batch with no action.</summary>
    EmptyBatch,

    /// <summary>No real fold is registered (the default RefusingTimelineFold): nothing can be compiled yet.</summary>
    FoldUnavailable,

    /// <summary>A refold needs a compiler revision the running fold does not carry.</summary>
    CompilerRevisionUnavailable,

    /// <summary>Stored JSON (document, seed or actions) could not be read.</summary>
    StoredDataUnreadable,

    /// <summary>An action's text or reason is over its cap.</summary>
    ActionTooLong,

    /// <summary>The run's timeline reached its cap on revisions or document size.</summary>
    RunTimelineFull,

    /// <summary>An action has a null field.</summary>
    InvalidAction,

    /// <summary>The store could not be reached or refused the write (a database error); try again later.</summary>
    StoreUnavailable
}

/// <summary>Closed, append-only drop reasons; the wire form is snake_case (<see cref="TimelineDropReasons.Word"/>).</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(TimelineDropReasonConverter))]
public enum TimelineDropReason
{
    AnchorCutAway,
    TargetGone,
    NoParity,
    NoCompiler,
    LaneNotWritable,
    Overlap,
    ValidatorRefused,

    /// <summary>A promo voice line whose file was not registered as a project file (a shadow-only run registers none).</summary>
    VoiceLineUnregistered,

    /// <summary>A transition between two clips the timeline cannot lay (the compile's seam into a stretch no kept span made, or one it cannot build).</summary>
    SeamNotPlaced,

    /// <summary>The fade at the start or end of the video, which the compile's kept plan does not carry.</summary>
    FadesNotKept
}

public static class TimelineDropReasons
{
    /// <summary>The wire word; a member without a word throws, so a new member fails the round-trip test instead of mapping to another reason.</summary>
    public static string Word(TimelineDropReason r) => r switch
    {
        TimelineDropReason.AnchorCutAway => "anchor_cut_away",
        TimelineDropReason.TargetGone => "target_gone",
        TimelineDropReason.NoParity => "no_parity",
        TimelineDropReason.NoCompiler => "no_compiler",
        TimelineDropReason.LaneNotWritable => "lane_not_writable",
        TimelineDropReason.Overlap => "overlap",
        TimelineDropReason.ValidatorRefused => "validator_refused",
        TimelineDropReason.VoiceLineUnregistered => "voice_line_unregistered",
        TimelineDropReason.SeamNotPlaced => "seam_not_placed",
        TimelineDropReason.FadesNotKept => "fades_not_kept",
        _ => throw new ArgumentOutOfRangeException(nameof(r), r, "drop reason has no wire word")
    };

    public static TimelineDropReason Parse(string word)
    {
        foreach (TimelineDropReason r in Enum.GetValues<TimelineDropReason>())
        {
            if (Word(r) == word)
            {
                return r;
            }
        }

        throw new FormatException($"unknown drop reason '{word}'");
    }
}

public sealed class TimelineDropReasonConverter : System.Text.Json.Serialization.JsonConverter<TimelineDropReason>
{
    public override TimelineDropReason Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options) =>
        TimelineDropReasons.Parse(reader.GetString() ?? string.Empty);

    public override void Write(System.Text.Json.Utf8JsonWriter writer, TimelineDropReason value, System.Text.Json.JsonSerializerOptions options) =>
        writer.WriteStringValue(TimelineDropReasons.Word(value));
}

/// <summary>An action that did not land: its content key and a closed reason.</summary>
public sealed record TimelineActionDrop(string Id, TimelineDropReason Reason);

/// <summary>The same shape as every write tool's answer: <c>{ok, applied, dropped, revision}</c>.</summary>
public sealed record TimelineCommitResult(
    bool Ok,
    IReadOnlyList<string> Applied,
    IReadOnlyList<TimelineActionDrop> Dropped,
    long Revision,
    TimelineRefusalReason? Refusal = null,
    IReadOnlyList<string>? Violations = null,
    Guid? BatchId = null)
{
    public static TimelineCommitResult Refused(TimelineRefusalReason reason, long revision, IReadOnlyList<string>? violations = null) =>
        new(false, [], [], revision, reason, violations);
}

/// <summary>One commit: the actions and the revision they started from.</summary>
/// <param name="WorkflowStepId">The workflow step writing; a Replace supersedes the live batch of the same step and slot (loop slot, station, turn). Guid.Empty falls back to the step-result id.</param>
/// <param name="WritableLanes">The step's <c>StepLaneDeclaration.WriteAuthority</c>: its declared <c>writes</c>, and empty for an undeclared step (authority fails closed). Null skips the lane check and is for engine-internal writers only, never for an agent step.</param>
public sealed record TimelineCommitRequest(
    Guid ExecutionId,
    Guid StepResultId,
    Guid? ContainerStepResultId,
    int? TurnIndex,
    int? LoopSlot,
    Guid? StationStep,
    int? StationUseIndex,
    TimelineBatchMode Mode,
    long BaseRevision,
    IReadOnlyList<TimelineAction> Actions,
    IReadOnlySet<TimelineLane>? WritableLanes = null,
    Guid WorkflowStepId = default)
{
    /// <summary>The per-step cap on accepted actions (bounds cost and damage, like <c>MaxSfxCues</c>).</summary>
    public const int MaxActionsPerBatch = 200;

    /// <summary>The cap on committed revisions per run (snapshot growth is bounded).</summary>
    public const int MaxRevisionsPerRun = 2000;

    /// <summary>Caps on one action's ids and words (count and length of each).</summary>
    public const int MaxIdsPerAction = 32;
    public const int MaxWordsPerAction = 16;
    public const int MaxTokenLength = 100;

    /// <summary>The per-run budget for stored snapshots, in characters of JSON (a nominal revision cap alone would not bound bytes).</summary>
    public const long MaxSnapshotCharsPerRun = 100_000_000;

    /// <summary>The cap on a materialized document, in characters of JSON.</summary>
    public const int MaxDocumentChars = 8_000_000;
}

/// <summary>The head of a run timeline.</summary>
public sealed record RunTimelineHead(Guid ExecutionId, Guid ProjectId, long Revision, int CompilerRevision, string DocumentJson);

namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>What a commit request carries as the anchors its step planned with; the engine's anchors implement it, so this assembly names no engine type.</summary>
public interface ITimelineAnchorsCarry;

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

    /// <summary>The action names something that is not in the run: an asset, a plan, a track or a window the compile did not keep.</summary>
    PartMissing,

    Overlap,

    /// <summary>The action's setting is not one the document accepts (an unknown word, or a result the validator refuses).</summary>
    SettingRejected,

    /// <summary>A promo voice line whose file was not registered as a project file (a shadow-only run registers none).</summary>
    VoiceLineUnregistered,

    /// <summary>A transition between two clips that does not fit them (it is longer than a clip, or has no clip before it).</summary>
    TransitionUnplaceable,

    /// <summary>The program fade at the start or end of the video names no fade the run kept.</summary>
    FadeMissing
}

public static class TimelineDropReasons
{
    /// <summary>The wire word; a member without a word throws, so a new member fails the round-trip test instead of mapping to another reason.</summary>
    public static string Word(TimelineDropReason r) => r switch
    {
        TimelineDropReason.AnchorCutAway => "anchor_cut_away",
        TimelineDropReason.TargetGone => "target_gone",
        TimelineDropReason.PartMissing => "part_missing",
        TimelineDropReason.Overlap => "overlap",
        TimelineDropReason.SettingRejected => "setting_rejected",
        TimelineDropReason.VoiceLineUnregistered => "voice_line_unregistered",
        TimelineDropReason.TransitionUnplaceable => "transition_unplaceable",
        TimelineDropReason.FadeMissing => "fade_missing",
        _ => throw new ArgumentOutOfRangeException(nameof(r), r, "drop reason has no wire word")
    };

    private static readonly IReadOnlyDictionary<string, TimelineDropReason> StoredWords = new Dictionary<string, TimelineDropReason>(StringComparer.Ordinal)
    {
        ["no_parity"] = TimelineDropReason.PartMissing,
        ["validator_refused"] = TimelineDropReason.SettingRejected,
        ["seam_not_placed"] = TimelineDropReason.TransitionUnplaceable,
        ["fades_not_kept"] = TimelineDropReason.FadeMissing
    };

    public static TimelineDropReason Parse(string word)
    {
        if (StoredWords.TryGetValue(word, out TimelineDropReason stored))
        {
            return stored;
        }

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

    /// <summary>
    /// The anchors the writing step planned with. When set, the commit folds with exactly these (the same facts the step
    /// checked its batch against); null resolves the run's stored anchors.
    /// </summary>
    public ITimelineAnchorsCarry? Anchors { get; init; }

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

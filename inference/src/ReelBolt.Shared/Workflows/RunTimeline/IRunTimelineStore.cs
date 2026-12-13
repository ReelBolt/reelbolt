using ReelBolt.Shared.Editing;

namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>Reads of a run timeline. Every read judges the run by <c>ContentQuarantineRule</c> first.</summary>
public interface IRunTimelineStore
{
    /// <summary>The head document, or null when the run has no timeline or is quarantined (see <see cref="IsQuarantinedAsync"/>).</summary>
    Task<RunTimelineHead?> GetHeadAsync(Guid executionId, CancellationToken ct);

    /// <summary>The materialized document committed at <paramref name="revision"/>, or null.</summary>
    Task<RunTimelineHead?> GetSnapshotAsync(Guid executionId, long revision, CancellationToken ct);

    /// <summary>Batches in dispatch order; superseded ones only when asked.</summary>
    Task<IReadOnlyList<TimelineBatch>> ListBatchesAsync(Guid executionId, bool includeSuperseded, CancellationToken ct);

    /// <summary>
    /// <see cref="ListBatchesAsync"/> plus the ids of stored batches that could not be read (bad stored JSON), so a reader can tell
    /// "no batches" from "batches I cannot read". The default answers no unreadable ids.
    /// </summary>
    async Task<TimelineBatchListing> ListBatchesWithFactsAsync(Guid executionId, bool includeSuperseded, CancellationToken ct) =>
        new(await ListBatchesAsync(executionId, includeSuperseded, ct), []);

    /// <summary>
    /// The run timeline as one compile's film sees it: the live batches of every step except <paramref name="leftOut"/> (the other compiles' own
    /// steps), folded onto the seed document. Null when the run has no timeline, is quarantined, or the store cannot fold; a refused fold is
    /// <see cref="RunTimelineScopedView.Refusal"/>. The default answers null.
    /// </summary>
    Task<RunTimelineScopedView?> GetScopedAsync(Guid executionId, IReadOnlySet<Guid> leftOut, CancellationToken ct) =>
        Task.FromResult<RunTimelineScopedView?>(null);

    /// <summary>True when the run is held: its first start predates the project's quarantine marker or its CSAM output hold, or the check itself failed (a failed read means held).</summary>
    Task<bool> IsQuarantinedAsync(Guid executionId, CancellationToken ct);
}

/// <summary>
/// A run timeline narrowed to one compile: <see cref="Head"/> carries the head's revision and the folded document of <see cref="Batches"/>;
/// <see cref="Committed"/> holds, for the result revision of each kept batch, the document as folded up to and including that batch.
/// </summary>
public sealed record RunTimelineScopedView(
    RunTimelineHead Head,
    IReadOnlyList<TimelineBatch> Batches,
    IReadOnlyDictionary<long, EditTimeline> Committed,
    TimelineRefusalReason? Refusal = null);

/// <summary>Writes of a run timeline. Each commit is one engine transaction that re-checks the lease.</summary>
public interface IRunTimelineWriter
{
    /// <summary>Creates the run timeline row with an empty document (idempotent: an existing row is returned). Null when the execution does not exist, the run is held, the lease is not this instance's, or the seed is over the size cap.</summary>
    Task<RunTimelineHead?> EnsureAsync(Guid executionId, string seedDocumentJson, CancellationToken ct);

    /// <summary>Folds, validates and stores one batch atomically. Refusal is a typed answer, never a throw.</summary>
    Task<TimelineCommitResult> CommitAsync(TimelineCommitRequest request, CancellationToken ct);

    /// <summary>
    /// Marks every live batch of the step result (Retry, review loop) superseded and rolls the head back to the
    /// snapshot before the earliest one; later live batches fold again. Matches a batch keyed to the id as its step result OR as its
    /// container (a retried container). Typed answer: superseded, nothing to supersede, or refused (never a throw).
    /// </summary>
    Task<TimelineSupersedeResult> SupersedeAsync(Guid executionId, Guid stepResultId, CancellationToken ct);
}

/// <summary>What a supersede did. Append-only.</summary>
public enum TimelineSupersedeOutcome
{
    Superseded,
    NothingToSupersede,
    Refused
}

/// <summary>The typed answer of a supersede: nothing to do is not the same as refused.</summary>
public sealed record TimelineSupersedeResult(
    TimelineSupersedeOutcome Outcome,
    int Count,
    long Revision,
    TimelineRefusalReason? Refusal = null,
    IReadOnlyList<string>? Violations = null,
    IReadOnlyList<TimelineActionDrop>? Dropped = null);

/// <summary>Batches in dispatch order and the ids of the stored rows that could not be read.</summary>
public sealed record TimelineBatchListing(IReadOnlyList<TimelineBatch> Batches, IReadOnlyList<Guid> UnreadableBatchIds);

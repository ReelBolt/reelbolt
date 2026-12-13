using System.Text.Json.Nodes;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.Engine.Agentic;

/// <summary>The lifecycle of a staged change set, store-neutral (the hosted store maps the persisted status onto it).</summary>
public enum TimelineSetStatus
{
    Running,
    Pending,
    Accepted,
    Rejected,
    Failed,
    Expired,
    Finished
}

/// <summary>How a conditional stage ended.</summary>
public enum TimelineStageOutcome
{
    Staged,
    Conflict,
    RateLimited
}

/// <summary>How a decide (accept or reject) ended.</summary>
public enum TimelineDecideOutcome
{
    Decided,
    NotFound,
    NotPending
}

/// <summary>How a document write with accept-on-commit ended.</summary>
public enum TimelineStoreCommitStatus
{
    Committed,
    Conflict,
    Gone,
    NotAccepted
}

/// <summary>A timeline as the runner's open step needs it: its id, head revision and stored document JSON.</summary>
public sealed record TimelineToolDocument(Guid Id, int Revision, string DocumentJson);

/// <summary>A servable project sound file the helpers may offer.</summary>
public sealed record TimelineAudioFile(Guid Id, string Name);

/// <summary>The stored analysis facts for a document view, or null when no storage is configured.</summary>
public sealed record TimelineProposalFacts(IReadOnlyDictionary<Guid, SourceFacts>? Facts, bool ReadFailed);

/// <summary>
/// One staged change set as a read returns it, with the stored data the runner needs already parsed: actions, bindings,
/// sequence numbers, next sequence, op batches and the set's own revision. The raw outcome JSON rides alongside.
/// </summary>
public sealed record TimelineToolChangeSet(
    Guid Id,
    Guid ProjectId,
    Guid TimelineId,
    Guid UserId,
    Guid OrganizationId,
    string Agent,
    string? ClientLabel,
    int BaseRevision,
    TimelineSetStatus Status,
    DateTime UpdatedAt,
    DateTime? ExpiresAt,
    string? OutcomeJson,
    IReadOnlyList<TimelineAction> Actions,
    IReadOnlyList<string?[]?>? Bound,
    IReadOnlyList<int> Seqs,
    int NextSeq,
    IReadOnlyList<IReadOnlyList<JsonObject>> Ops,
    int OpsAfterSeq,
    int Revision);

/// <summary>The conditional stage: replace the open row on its <see cref="TimelineToolChangeSet.UpdatedAt"/>, else insert if none, under the per user+project lock.</summary>
public sealed record TimelineStageRequest(
    Guid ChangeSetId,
    Guid ProjectId,
    Guid TimelineId,
    Guid UserId,
    Guid OrganizationId,
    string Agent,
    string? ClientLabel,
    int BaseRevision,
    DateTime Now,
    string OutcomeJson,
    TimelineToolChangeSet? Open,
    bool CheckWriteWindow,
    bool Ledger,
    bool UpdateBaseRevision);

/// <summary>A conditional accept/reject of a pending set, optionally pinned to the snapshot the caller read.</summary>
public sealed record TimelineDecideRequest(
    Guid ProjectId,
    Guid TimelineId,
    Guid UserId,
    Guid ChangeSetId,
    bool Accept,
    DateTime Now,
    DateTime? ExpectedUpdatedAt);

/// <summary>A document write that marks the staged set accepted in the same transaction.</summary>
public sealed record TimelineStoreCommitRequest(
    Guid ProjectId,
    Guid TimelineId,
    Guid UserId,
    Guid ChangeSetId,
    int BaseRevision,
    string DocumentJson,
    string OpsJson,
    DateTime Now,
    DateTime? ExpectedUpdatedAt);

/// <summary>What a document write with accept-on-commit left: the new revision, or why it wrote nothing.</summary>
public sealed record TimelineStoreCommitResult(TimelineStoreCommitStatus Status, int Revision);

/// <summary>
/// The persistence and concurrency port the timeline tools run on. The hosted implementation is EF over the change-set
/// table; the local implementation will be its own store. Reads return <see cref="TimelineToolChangeSet"/> so neither
/// store leaks a persistence entity into <c>ReelBolt.Engine.Core</c>.
/// </summary>
public interface ITimelineToolStore
{
    /// <summary>By id (project-scoped, not deleted) or the project's newest-updated timeline; null = not found.</summary>
    Task<TimelineToolDocument?> FindTimelineAsync(Guid projectId, Guid? timelineId, CancellationToken ct);

    /// <summary>The timeline's current revision, or null when it is gone.</summary>
    Task<int?> ReadHeadRevisionAsync(Guid projectId, Guid timelineId, CancellationToken ct);

    /// <summary>The caller's newest unexpired pending set of this timeline, made over MCP.</summary>
    Task<TimelineToolChangeSet?> FindOpenChangeSetAsync(Guid projectId, Guid timelineId, Guid userId, string agent, DateTime now, CancellationToken ct);

    /// <summary>One set matching project, timeline, caller and agent; a foreign id is null.</summary>
    Task<TimelineToolChangeSet?> FindChangeSetAsync(Guid projectId, Guid timelineId, Guid userId, string agent, Guid changeSetId, CancellationToken ct);

    /// <summary>One set by id alone (the owner's own closure only, never reachable from a request).</summary>
    Task<TimelineToolChangeSet?> FindChangeSetByIdAsync(Guid changeSetId, CancellationToken ct);

    /// <summary>True when this user already staged the most writes a minute allows in this project.</summary>
    Task<bool> WriteWindowFullAsync(Guid userId, Guid projectId, string agent, DateTime now, CancellationToken ct);

    /// <summary>Takes one slot of the rolling write window; <paramref name="ledger"/> also records the short-lived slot row.</summary>
    Task<bool> TakeWriteSlotAsync(Guid userId, Guid projectId, Guid organizationId, string agent, DateTime now, bool ledger, CancellationToken ct);

    /// <summary>Conditional stage: replace the open row on its <c>UpdatedAt</c>, else insert if no pending set exists.</summary>
    Task<TimelineStageOutcome> StageAsync(TimelineStageRequest request, CancellationToken ct);

    /// <summary>Conditional accept or reject of a pending set.</summary>
    Task<TimelineDecideOutcome> DecideAsync(TimelineDecideRequest request, CancellationToken ct);

    /// <summary>Commit the document and mark the set accepted in one transaction.</summary>
    Task<TimelineStoreCommitResult> CommitAsync(TimelineStoreCommitRequest request, CancellationToken ct);

    /// <summary>The sound files the helpers may offer.</summary>
    Task<IReadOnlyList<TimelineAudioFile>> OfferedAudioAsync(Guid projectId, CancellationToken ct);

    /// <summary>The stored analysis facts for the document's clips, or null when no storage is configured.</summary>
    Task<TimelineProposalFacts> LoadProposalFactsAsync(Guid projectId, EditTimeline document, CancellationToken ct);
}

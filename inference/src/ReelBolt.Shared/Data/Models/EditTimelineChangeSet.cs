namespace ReelBolt.Shared.Data.Models;

/// <summary>
/// Where one staged change set is in its life. Stored by name. Append-only: never reorder or remove a value.
/// </summary>
public enum EditChangeSetStatus
{
    /// <summary>The helper is still working (a background proposal job); nothing to apply yet.</summary>
    Running,

    /// <summary>The answer was delivered (and charged); the person has not decided yet.</summary>
    Pending,

    /// <summary>The client applied it through <c>applyProposal</c> and said so.</summary>
    Accepted,

    /// <summary>The person turned it down.</summary>
    Rejected,

    /// <summary>The run ended without a usable proposal (the stored outcome carries the status and body).</summary>
    Failed,

    /// <summary>Never collected, never decided in time, or its worker died: released, nothing charged.</summary>
    Expired,

    /// <summary>
    /// The helper finished and the answer is stored (outcome + settlement), but nobody has read it yet: the hold is still open.
    /// The first read from any replica claims it (to Pending or Failed) and settles the charge; an unread one is released.
    /// </summary>
    Finished
}

/// <summary>
/// One AI-assist proposal staged for the person to accept (table <c>edit_timeline_change_sets</c>, Inference-API-owned,
/// migration <c>AddEditTimelineChangeSets</c>). Nothing is written to the timeline here: the client applies the stored
/// proposal through <c>applyProposal</c> and records the decision. Carries the named <c>Tenant</c> query filter (it is fetched by a
/// caller-chosen id) and is also a project child (project FK, cascade: deleting a timeline must not reset the hourly cap); the routes match project, timeline and caller too
/// (<c>TenantBoundaryInventoryTests</c>). The row id is the background job id.
/// </summary>
public class EditTimelineChangeSet
{
    public Guid Id { get; set; }
    public Guid TimelineId { get; set; }

    /// <summary>Denormalized from the timeline; every query still matches it as a guard.</summary>
    public Guid ProjectId { get; set; }

    /// <summary>The person who asked; only they see and decide the change set.</summary>
    public Guid UserId { get; set; }

    /// <summary>Display only: the connected assistant's name for a change set staged over MCP (null on older rows and in-app ones). Never used for authority.</summary>
    public string? ClientLabel { get; set; }

    /// <summary>The project's organization (denormalized, set once): the named <c>Tenant</c> query filter reads it, so a row addressed by a caller-chosen id is invisible to another organization.</summary>
    public Guid OrganizationId { get; set; }

    /// <summary>The assist agent (recut, grade, review, graphics, sfx).</summary>
    public string Agent { get; set; } = string.Empty;

    /// <summary>The timeline revision the proposal was made against.</summary>
    public int BaseRevision { get; set; }

    public EditChangeSetStatus Status { get; set; } = EditChangeSetStatus.Running;

    /// <summary>The HTTP status the proposal request ended with (200 = a proposal); null while running.</summary>
    public int? OutcomeStatus { get; set; }

    /// <summary>The response body the synchronous route would have answered (jsonb); null while running.</summary>
    public string? OutcomeJson { get; set; }

    /// <summary>
    /// Where the touched clips and their surroundings sat in the client's document when the proposal was asked for (jsonb, an opaque object the
    /// client wrote and reads back). Review checks the saved proposal against its OWN launch placements, not against none. Null: asked before
    /// this existed, so the client must ask again.
    /// </summary>
    public string? LaunchJson { get; set; }

    /// <summary>The API process that runs the job (a worker dies with its process); lets another replica tell a live job from an orphan.</summary>
    public string OwnerInstance { get; set; } = string.Empty;

    /// <summary>The held charge and metered amount to settle (or release) when the finished answer is read (jsonb); null when nothing is pending.</summary>
    public string? SettlementJson { get; set; }

    /// <summary>
    /// While Running: when the worker is presumed lost (set at start from the job's own wall clock, so a long session is not expired
    /// by a short default). Null on rows from before the column existed: the sweep falls back to <see cref="UpdatedAt"/> plus the default window.
    /// </summary>
    public DateTime? DeadlineAt { get; set; }

    /// <summary>The last time any replica answered a poll for this job: the owner decides abandonment from this, not from its own local polls.</summary>
    public DateTime? LastPolledAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>When an undecided change set expires (set when it becomes Pending).</summary>
    public DateTime? ExpiresAt { get; set; }

    public DateTime? DecidedAt { get; set; }
}

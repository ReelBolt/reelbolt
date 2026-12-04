namespace ReelBolt.WorkflowEngine.Execution.RunTimeline;

/// <summary>
/// Engine-owned (table <c>run_timelines</c>): one row per execution, the materialized head document and its revision.
/// Reached only through an authorized execution, so it carries no <c>Tenant</c> filter.
/// </summary>
public class RunTimelineRow
{
    public Guid ExecutionId { get; set; }
    public Guid ProjectId { get; set; }

    /// <summary>Monotonic head revision; never decreases (a supersede produces a new revision). Concurrency token.</summary>
    public long Revision { get; set; }

    public int CompilerRevision { get; set; }
    public string DocumentJson { get; set; } = "{}";

    /// <summary>The document at revision 0, the start of every fold.</summary>
    public string SeedDocumentJson { get; set; } = "{}";

    /// <summary>The next dispatch sequence number.</summary>
    public long NextSequence { get; set; } = 1;

    /// <summary>The total characters of every snapshot stored for the run (the per-run budget).</summary>
    public long SnapshotChars { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Engine-owned (<c>run_timeline_batches</c>): one committed action batch with the keys later slices need.</summary>
public class RunTimelineBatchRow
{
    public Guid Id { get; set; }
    public Guid ExecutionId { get; set; }
    public Guid StepResultId { get; set; }

    /// <summary>The workflow step that wrote the batch; a Replace matches on it plus the slot keys (a Retry writes a new step-result row).</summary>
    public Guid WorkflowStepId { get; set; }

    public Guid? ContainerStepResultId { get; set; }
    public int? TurnIndex { get; set; }
    public int? LoopSlot { get; set; }
    public Guid? StationStep { get; set; }
    public int? StationUseIndex { get; set; }

    /// <summary>Persisted by name: Replace or Amend.</summary>
    public string Mode { get; set; } = "Replace";

    public long BaseRevision { get; set; }
    public long ResultRevision { get; set; }
    public int CompilerRevision { get; set; }
    public long Sequence { get; set; }
    public string ActionsJson { get; set; } = "[]";

    /// <summary>The content keys of the actions that landed (jsonb array), as the commit answered; null on a row from before.</summary>
    public string? AppliedKeysJson { get; set; }

    /// <summary>What the commit dropped from this batch (jsonb array of {id, reason}); null on a row from before.</summary>
    public string? DropsJson { get; set; }

    /// <summary>SHA-256 (hex) of the requested actions as serialized in C#, for the idempotent-commit match: <c>actions_json</c> is jsonb and comes back normalized, so the stored text cannot be compared. Null on a row from before.</summary>
    public string? ActionsHash { get; set; }

    /// <summary>The fold position a superseded row held before its sequence was renumbered, so history keeps its order; null while live.</summary>
    public long? OriginalSequence { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Null while live; a superseded batch is never part of the fold.</summary>
    public DateTime? SupersededAt { get; set; }
}

/// <summary>Engine-owned (<c>run_timeline_snapshots</c>): the materialized document per committed revision.</summary>
public class RunTimelineSnapshotRow
{
    public Guid ExecutionId { get; set; }
    public long Revision { get; set; }

    /// <summary>The batch that produced it; null for the seed (revision 0) and for a supersede refold.</summary>
    public Guid? BatchId { get; set; }

    public string DocumentJson { get; set; } = "{}";
    public int CompilerRevision { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? SupersededAt { get; set; }
}

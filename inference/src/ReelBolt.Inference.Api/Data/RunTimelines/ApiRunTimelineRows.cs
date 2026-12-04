namespace ReelBolt.Inference.Api.Data.RunTimelines;

/// <summary>
/// Read-only API view of the engine-owned <c>run_timelines</c> table (ExcludeFromMigrations: the WorkflowEngine
/// owns and migrates it; the API never writes or migrates it). Same columns as the engine's row.
/// </summary>
public class ApiRunTimelineRow
{
    public Guid ExecutionId { get; set; }
    public Guid ProjectId { get; set; }
    public long Revision { get; set; }
    public int CompilerRevision { get; set; }
    public string DocumentJson { get; set; } = "{}";
}

/// <summary>Read-only API view of <c>run_timeline_snapshots</c> (engine-owned).</summary>
public class ApiRunTimelineSnapshotRow
{
    public Guid ExecutionId { get; set; }
    public long Revision { get; set; }
    public string DocumentJson { get; set; } = "{}";
    public int CompilerRevision { get; set; }
}

/// <summary>Read-only API view of <c>run_timeline_batches</c> (engine-owned).</summary>
public class ApiRunTimelineBatchRow
{
    public Guid Id { get; set; }
    public Guid ExecutionId { get; set; }
    public Guid WorkflowStepId { get; set; }
    public Guid StepResultId { get; set; }
    public Guid? ContainerStepResultId { get; set; }
    public int? TurnIndex { get; set; }
    public int? LoopSlot { get; set; }
    public Guid? StationStep { get; set; }
    public int? StationUseIndex { get; set; }
    public string Mode { get; set; } = "Replace";
    public long BaseRevision { get; set; }
    public long ResultRevision { get; set; }
    public int CompilerRevision { get; set; }
    public long Sequence { get; set; }
    public string ActionsJson { get; set; } = "[]";
    public DateTime? SupersededAt { get; set; }
}

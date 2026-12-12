namespace ReelBolt.WorkflowEngine.Execution;

/// <summary>
/// <paramref name="OutputStorageKey"/>/<paramref name="ArtifactStorageKey"/> mirror the same
/// fields on <see cref="WorkflowStepResult"/> for the step that produced this history entry —
/// carried here so <c>VideoSourceKind.StepOutput</c>/<c>PreviousStepOutput</c> (a prior render or
/// render plan step) and cross-step artifact resolution (a prior VideoAnalyze step, referenced
/// by <c>RunTimelineStepConfig.AnalysisStepOrder</c>) can resolve within the same execution
/// without a DB round-trip. Both default to null so every pre-existing 3-arg call site
/// (Extract/Agent/etc. history entries, which never set either) keeps compiling unchanged.
/// </summary>
public record StepOutputHistoryEntry(
    int StepOrder,
    string StepLabel,
    string Output,
    string? OutputStorageKey = null,
    string? ArtifactStorageKey = null);

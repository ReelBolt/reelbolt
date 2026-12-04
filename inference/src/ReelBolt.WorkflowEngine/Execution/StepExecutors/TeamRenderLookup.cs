using Microsoft.EntityFrameworkCore;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Storage;
using ReelBolt.WorkflowEngine.Data;

namespace ReelBolt.WorkflowEngine.Execution.StepExecutors;

/// <summary>
/// Whether a run has a finished film a customer can be left with when they stop the team: a completed, not superseded step result of the
/// run whose <c>OutputStorageKey</c> is a playable output file of the project, and that the project's output hold does not cover (the same
/// <see cref="ProjectOutputHold"/> rule the Outputs API's gate applies: a held or unreadable project counts as no render). It needs a clean
/// revision to exist at all. Renders do not yet carry the timeline revision they were made from, so a render of the run counts for the best
/// clean revision (recorded as a follow-on with the preview render).
/// </summary>
public static class TeamRenderLookup
{
    public static async Task<bool> HasCleanRenderAsync(
        WorkflowEngineDbContext db, WorkflowExecution execution, long? cleanRevision, CancellationToken ct)
    {
        if (cleanRevision is null)
            return false;
        ProjectOutputHoldState hold = await ProjectOutputHold.ReadAsync(db, execution.ProjectId, ct);
        DateTime? runStart = ProjectOutputHold.RunStart(execution.FirstStartedAt, execution.StartedAt);
        var rows = await db.WorkflowStepResults.AsNoTracking()
            .Where(r => r.WorkflowExecutionId == execution.Id && r.Status == StepStatus.Completed && r.SupersededAt == null && r.OutputStorageKey != null)
            .Select(r => new { r.OutputStorageKey, r.ExecutedAt })
            .ToListAsync(ct);
        return rows.Any(r =>
            ProjectOutputKeys.IsDerivedOutputFile(execution.ProjectId, r.OutputStorageKey)
            && !(hold.IsActive && hold.HoldsOutput(r.ExecutedAt, runStart)));
    }
}

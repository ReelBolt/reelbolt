using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.Inference.Api.Services.EditTimelines;

/// <summary>
/// Privacy: whether a project has ever censored, for the one case where a timeline's own seed record is gone (a hard-deleted timeline
/// snapshotted before the seed was tracked). Fails closed: a check that cannot be read is <see cref="SeedRunVerdict.Unverifiable"/>.
/// </summary>
public static class SeedRunCensorCheck
{
    /// <summary>
    /// <see cref="SeedRunVerdict.Censored"/> when ANY compile result in ANY run of the project (every workflow definition, hidden or snapshot kinds
    /// included) names censor labels in its step config or wrote censor windows; <see cref="SeedRunVerdict.Unverifiable"/> when it cannot be read.
    /// </summary>
    public static async Task<SeedRunVerdict> ProjectCensoredAsync(InferenceApiDbContext db, Guid projectId, CancellationToken ct)
    {
        try
        {
            // A LEFT join: a result whose step row is gone is still a result of the project. Its config cannot be read, so it counts as censored
            // unless its output proves it is not a compile (a result with no step and no output at all is not counted: nothing was kept to judge).
            var results = await (
                from r in db.WorkflowStepResults.AsNoTracking()
                join e in db.WorkflowExecutions.AsNoTracking() on r.WorkflowExecutionId equals e.Id
                join s in db.WorkflowSteps.AsNoTracking() on r.WorkflowStepId equals s.Id into steps
                from s in steps.DefaultIfEmpty()
                where e.ProjectId == projectId && (s == null || s.StepType == StepType.VideoCompile || s.StepType == StepType.ResolveRunTimeline)
                select new { StepFound = s != null, Type = s == null ? StepType.Agent : s.StepType, Config = s == null ? null : s.PlanConfigJson, r.OutputJson }).ToListAsync(ct);
            return results.Where(c => !c.StepFound || NewEngine.IsStoredCompile(c.Type, c.Config)).Any(c => c.StepFound
                    ? RunTimelineCensorGuard.UsesCensor(c.Config) || RunTimelineCensorGuard.OutputHasWindows(c.OutputJson)
                    : !string.IsNullOrWhiteSpace(c.OutputJson))
                ? SeedRunVerdict.Censored
                : SeedRunVerdict.Clear;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return SeedRunVerdict.Unverifiable;
        }
    }
}

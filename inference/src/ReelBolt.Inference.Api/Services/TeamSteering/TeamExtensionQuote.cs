using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows.Team;

namespace ReelBolt.Inference.Api.Services.TeamSteering;

/// <summary>
/// The price of extending a run's session ceiling: the team's <c>ExtensionTurns</c> more turns, each at the dearest seat's own hold (the same
/// plan the run's hold comes from, so the figure and the engine's hold agree). Null when the run has no valid team step: the extension is then
/// refused. With billing off there is nothing to hold and the quote is 0.
/// </summary>
public sealed class TeamExtensionQuote(InferenceApiDbContext db, IWorkflowCostEstimator estimator) : ITeamExtensionQuote
{
    public async Task<long?> QuoteMillisAsync(Guid organizationId, Guid projectId, Guid executionId, CancellationToken ct)
    {
        var run = await db.WorkflowExecutions.AsNoTracking()
            .Where(e => e.Id == executionId && e.ProjectId == projectId && e.OrganizationId == organizationId)
            .Select(e => new { e.WorkflowDefinitionId, e.SnapshotDefinitionId })
            .FirstOrDefaultAsync(ct);
        Guid? definitionId = run?.SnapshotDefinitionId ?? run?.WorkflowDefinitionId;
        if (definitionId is null)
            return null;
        List<WorkflowStep> steps = await db.WorkflowSteps.AsNoTracking()
            .Where(s => s.WorkflowDefinitionId == definitionId).OrderBy(s => s.StepOrder).ToListAsync(ct);
        WorkflowStep? team = steps.FirstOrDefault(s => s.StepType == StepType.Team);
        if (team is null || TeamStepConfig.Parse(team.TeamConfigJson) is not { } cfg || cfg.Validate().Count > 0 || cfg.ExtensionTurns <= 0)
            return null;
        if (!estimator.BillingEnabled)
            return 0;
        WorkflowCostEstimate estimate = await estimator.EstimateAsync(organizationId, steps, ct);
        if (estimate.TeamTurnWorstMillis is not { } worst || !worst.TryGetValue(team.StepOrder, out long perTurn) || perTurn <= 0)
            return null;
        return perTurn * cfg.ExtensionTurns;
    }
}

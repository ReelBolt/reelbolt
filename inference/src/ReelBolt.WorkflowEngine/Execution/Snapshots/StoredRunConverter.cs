using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.Shared.Briefs;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Styles;

namespace ReelBolt.WorkflowEngine.Execution.Snapshots;

/// <summary>
/// Moves a run whose steps were stored before the new engine into the new-engine form (<see cref="NewEngine"/>), at the one
/// point every dispatch chooses its steps: <see cref="ExecutionSnapshotter.PrepareAsync"/>. It rewrites with
/// <see cref="NewEngine.Assess"/> and <see cref="NewEngine.Apply"/>, so it cannot disagree with a fresh snapshot, and persists
/// the rewrite on the run's own step rows. A run whose film step already ran has that result and everything after it superseded
/// so the fold runs again; completed upstream results are kept for the resume cursor.
/// <para>
/// A <see cref="WorkflowDefinitionKind.CompositionReplay"/> definition is never rewritten: its film is made by the
/// <see cref="StepType.Revise"/> step and its stored replay plan is keyed by the definition's step orders, so adding or
/// renumbering steps would invalidate the plan.
/// </para>
/// </summary>
internal static class StoredRunConverter
{
    /// <summary>The run's steps with the new-engine rewrite applied and saved, or the same list when nothing had to change.</summary>
    public static async Task<List<WorkflowStep>> ConvertAsync(
        WorkflowEngineDbContext db, WorkflowExecution execution, List<WorkflowStep> steps, CancellationToken ct)
    {
        if (execution.WorkflowDefinition.Kind == WorkflowDefinitionKind.CompositionReplay)
            return steps;
        if (steps.Count == 0 || NewEngine.IsConverted(steps))
            return steps;

        IReadOnlyDictionary<Guid, AgentType> agentTypes = await AgentTypesAsync(db, steps, ct);
        StoredRunBrief? brief = RunBriefJson.TryParse(execution.RunBriefJson);
        AppManifest? manifest = AppManifestJson.TryParse(execution.WorkflowDefinition.AppManifestJson);
        RunSettingContext context = RunSettingWriter.For(execution, brief) with
        {
            ReachableStepOrders = NewEngine.ReachableStepOrders(manifest, steps, brief)
        };

        AgentDefinition? renderAgent = await db.AgentDefinitions.AsNoTracking()
            .FirstOrDefaultAsync(a => a.IsBuiltIn && a.AgentType == AgentType.VideoTransform, ct);

        HashSet<Guid> originalIds = [.. steps.Select(s => s.Id)];
        string? runFileName = await VideoCompileStepExecutor.ResolveRunFileNameAsync(db, execution, iterationCount: 0, NullLogger.Instance, ct);
        NewEngine.StoredRunConversion conversion;
        try
        {
            conversion = NewEngine.ConvertStoredRun(
                execution.WorkflowDefinition.TemplateKey, steps, agentTypes, context, renderAgent?.Id ?? Guid.Empty, runFileName);
        }
        catch (NewEngineNotSupportedException)
        {
            return steps;
        }

        if (!conversion.Converted)
            return steps;
        if (renderAgent is null)
            throw new InvalidOperationException("The render agent is not available.");

        await PersistAsync(db, execution, steps, originalIds, renderAgent, ct);
        return steps;
    }

    private static async Task PersistAsync(
        WorkflowEngineDbContext db, WorkflowExecution execution, List<WorkflowStep> steps,
        HashSet<Guid> originalIds, AgentDefinition renderAgent, CancellationToken ct)
    {
        Guid[] existing = [.. steps.Where(s => originalIds.Contains(s.Id)).Select(s => s.Id)];
        Dictionary<Guid, WorkflowStep> rows = await db.WorkflowSteps
            .Where(s => existing.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, ct);
        foreach (WorkflowStep step in steps.Where(s => originalIds.Contains(s.Id)))
        {
            if (rows.TryGetValue(step.Id, out WorkflowStep? row))
                db.Entry(row).CurrentValues.SetValues(step);
        }

        foreach (WorkflowStep step in steps.Where(s => !originalIds.Contains(s.Id)))
            db.WorkflowSteps.Add(step);

        AgentSnapshot? agents = AgentSnapshot.Parse(execution.AgentSnapshotJson);
        if (agents is not null)
            execution.AgentSnapshotJson = agents.With([renderAgent]).Serialize();

        await SupersedeFromFirstFilmStepAsync(db, execution.Id, steps, ct);
        await db.SaveChangesAsync(ct);
    }

    private static async Task SupersedeFromFirstFilmStepAsync(
        WorkflowEngineDbContext db, Guid executionId, List<WorkflowStep> steps, CancellationToken ct)
    {
        HashSet<Guid> filmIds = [.. steps.Where(s => NewEngine.IsFilmStep(s.StepType)).Select(s => s.Id)];
        if (filmIds.Count == 0)
            return;
        List<WorkflowStepResult> results = await db.WorkflowStepResults
            .Where(r => r.WorkflowExecutionId == executionId && r.SupersededAt == null)
            .ToListAsync(ct);
        results = [.. results
            .OrderBy(r => r.ExecutedAt)
            .ThenBy(r => r.CompletedAt ?? DateTime.MaxValue)
            .ThenBy(r => r.Id)];
        int first = results.FindIndex(r => filmIds.Contains(r.WorkflowStepId));
        if (first < 0)
            return;
        DateTime now = DateTime.UtcNow;
        foreach (WorkflowStepResult row in results.Skip(first))
            row.SupersededAt = now;
    }

    private static async Task<IReadOnlyDictionary<Guid, AgentType>> AgentTypesAsync(
        WorkflowEngineDbContext db, IEnumerable<WorkflowStep> steps, CancellationToken ct)
    {
        Guid[] ids = [.. steps.Select(s => s.AgentDefinitionId).Distinct()];
        return await db.AgentDefinitions.AsNoTracking()
            .Where(a => ids.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, a => a.AgentType, ct);
    }
}

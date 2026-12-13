using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.Shared.Briefs;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Shared.Workflows.RunTimeline;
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
/// renumbering steps would invalidate the plan. A stored run that is already converted keeps its steps and orders as they are;
/// only a compile that plans becomes its plan-mode <see cref="StepType.ResolveRunTimeline"/> step in place, for a replay definition too.
/// </para>
/// </summary>
internal static class StoredRunConverter
{
    /// <summary>The run's steps with the new-engine rewrite applied and saved, or the same list when nothing had to change.</summary>
    public static async Task<List<WorkflowStep>> ConvertAsync(
        WorkflowEngineDbContext db, WorkflowExecution execution, List<WorkflowStep> steps, CancellationToken ct)
    {
        if (steps.Count == 0)
            return steps;
        if (execution.WorkflowDefinition.Kind == WorkflowDefinitionKind.CompositionReplay || NewEngine.IsConverted(steps))
        {
            await RetireConvertedCompilesAsync(db, steps, ct);
            return steps;
        }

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
        HashSet<Guid> filmIds = [.. steps.Where(s => NewEngine.IsFilmStep(s.StepType)).Select(s => s.Id)];
        string? runFileName = await RunTimelinePlanner.ResolveRunFileNameAsync(db, execution, iterationCount: 0, NullLogger.Instance, ct);
        NewEngine.StoredRunConversion conversion = NewEngine.ConvertStoredRun(
            execution.WorkflowDefinition.TemplateKey, steps, agentTypes, context, renderAgent?.Id ?? Guid.Empty, runFileName);

        if (!conversion.Converted)
            return steps;
        if (renderAgent is null)
            throw new InvalidOperationException("The render agent is not available.");

        await PersistAsync(db, execution, steps, originalIds, filmIds, renderAgent, ct);
        return steps;
    }

    private static async Task RetireConvertedCompilesAsync(WorkflowEngineDbContext db, List<WorkflowStep> steps, CancellationToken ct)
    {
        HashSet<Guid> compileIds = [.. steps.Where(s => s.StepType == StepType.VideoCompile).Select(s => s.Id)];
        if (compileIds.Count == 0 || !RenderPlanStep.Retire(steps))
            return;
        Guid[] retired = [.. steps.Where(s => compileIds.Contains(s.Id) && s.StepType != StepType.VideoCompile).Select(s => s.Id)];
        Dictionary<Guid, WorkflowStep> rows = await db.WorkflowSteps.Where(s => retired.Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);
        foreach (WorkflowStep row in rows.Values)
            row.StepType = StepType.ResolveRunTimeline;
        await db.SaveChangesAsync(ct);
    }

    private static async Task PersistAsync(
        WorkflowEngineDbContext db, WorkflowExecution execution, List<WorkflowStep> steps,
        HashSet<Guid> originalIds, HashSet<Guid> filmIds, AgentDefinition renderAgent, CancellationToken ct)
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

        await SupersedeFromFirstFilmStepAsync(db, execution.Id, filmIds, ct);
        await db.SaveChangesAsync(ct);
    }

    private static async Task SupersedeFromFirstFilmStepAsync(
        WorkflowEngineDbContext db, Guid executionId, HashSet<Guid> filmIds, CancellationToken ct)
    {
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

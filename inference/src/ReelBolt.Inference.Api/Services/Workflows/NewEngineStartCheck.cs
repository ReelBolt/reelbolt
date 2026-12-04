using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Styles;
using ReelBolt.Shared.Briefs;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Styles;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Shared.Workflows.Replay;

namespace ReelBolt.Inference.Api.Services.Workflows;

/// <summary>The new engine's start check for a stored workflow, judged on the steps as the run will have them: the run's app input values bound
/// in (with the organization's selectable models, as the snapshot binds them) and the run's style and brief applied. Used by every start
/// surface so they cannot drift; the engine's snapshot makes the same judgement on the steps it takes.
/// </summary>
public static class NewEngineStartCheck
{
    /// <summary>What a resume's conversion does: the run moves to the new engine, the film step from this order is made again, and the steps the estimate is priced on.</summary>
    public sealed record EngineConversionPreview(bool Converted, int? ReRanFromStepOrder, IReadOnlyList<WorkflowStep>? ConvertedSteps);

    /// <summary>The conversion a resume of <paramref name="execution"/> will do, or null when it needs none; read-only, the dispatch does the write.</summary>
    public static async Task<EngineConversionPreview?> PreviewResumeConversionAsync(
        InferenceApiDbContext db, WorkflowExecution execution, IReadOnlyList<WorkflowStep> snapshotSteps, bool enabled, CancellationToken ct)
    {
        if (!enabled || snapshotSteps.Count == 0 || NewEngine.IsConverted(snapshotSteps))
            return null;
        WorkflowDefinition? definition = await db.WorkflowDefinitions.AsNoTracking()
            .FirstOrDefaultAsync(w => w.Id == execution.WorkflowDefinitionId && w.ProjectId == execution.ProjectId, ct);
        if (definition?.Kind == WorkflowDefinitionKind.CompositionReplay)
            return null;
        Guid renderAgentId = await db.AgentDefinitions.AsNoTracking()
            .Where(a => a.IsBuiltIn && a.AgentType == AgentType.VideoTransform)
            .Select(a => a.Id).FirstOrDefaultAsync(ct);
        if (renderAgentId == Guid.Empty)
            return null;

        IReadOnlyDictionary<Guid, AgentType> agentTypes = await AgentTypesAsync(db, snapshotSteps, ct);
        List<WorkflowStep> steps = [.. snapshotSteps.Select(CopyWithSameId)];
        NewEngine.StoredRunConversion conversion;
        try
        {
            conversion = NewEngine.ConvertStoredRun(
                definition?.TemplateKey, steps, agentTypes,
                SettingContext(execution, AppManifestJson.TryParse(definition?.AppManifestJson), steps), renderAgentId, runFileName: null);
        }
        catch (NewEngineNotSupportedException)
        {
            return null;
        }
        if (!conversion.Converted)
            return null;

        HashSet<Guid> filmIds = [.. snapshotSteps.Where(s => NewEngine.IsFilmStep(s.StepType)).Select(s => s.Id)];
        int? reRanOrder = execution.StepResults
            .Where(r => r.SupersededAt == null && filmIds.Contains(r.WorkflowStepId))
            .OrderBy(r => r.ExecutedAt)
            .Select(r => (int?)snapshotSteps.First(s => s.Id == r.WorkflowStepId).StepOrder)
            .FirstOrDefault();
        int? movedOrder = reRanOrder is { } order && conversion.OrderMap.TryGetValue(order, out int moved) ? moved : reRanOrder;
        return new EngineConversionPreview(true, movedOrder, steps);
    }

    private static WorkflowStep CopyWithSameId(WorkflowStep source)
    {
        WorkflowStep copy = WorkflowStepCloner.Clone(source, source.WorkflowDefinitionId);
        copy.Id = source.Id;
        return copy;
    }

    /// <summary>The steps a Retry is priced on and the orders it charges: the converted steps when the run will convert, every order
    /// because a Retry re-runs from the start; the run's own steps when it will not.</summary>
    public static async Task<(IReadOnlyList<WorkflowStep> Steps, IReadOnlyCollection<int> ChargedStepOrders)> RetryPricingAsync(
        InferenceApiDbContext db, WorkflowExecution execution, IReadOnlyList<WorkflowStep> retrySteps, bool enabled, CancellationToken ct)
    {
        EngineConversionPreview? preview = await PreviewResumeConversionAsync(db, execution, retrySteps, enabled, ct);
        if (preview is null)
            return (retrySteps, [.. retrySteps.Select(s => s.StepOrder)]);
        return (preview.ConvertedSteps!,
            ResumeEstimateFrontier.ChargedStepOrders(preview.ConvertedSteps!, execution.StepResults, reRanFromStepOrder: 0));
    }

    private static RunSettingContext SettingContext(WorkflowExecution execution, AppManifest? manifest, IReadOnlyList<WorkflowStep> steps)
    {
        StoredRunBrief? brief = RunBriefJson.TryParse(execution.RunBriefJson);
        bool forces = execution.OutputFormatOverride is { } format && format != RunOutputFormat.Original || execution.OutputResolution is not null;
        return new RunSettingContext(
            StyleOf(execution.StyleConfigJson)?.Config,
            brief,
            forces,
            execution.OutputFormatOverride)
        {
            ReachableStepOrders = NewEngine.ReachableStepOrders(manifest, steps, brief)
        };
    }
    /// <summary>The run-start choices a start is judged with, resolved once by each surface and passed in unchanged.</summary>
    public sealed record StartSettings(StoredRunBrief? Brief, RunStyleSnapshot? Style, bool ForcesReencode, RunOutputFormat? OutputFormat)
    {
        /// <summary>A start that chose nothing.</summary>
        public static readonly StartSettings None = new(null, null, false, null);

        /// <summary>The settings of a run's resolved choices: the format or a resolution called for a re-encode.</summary>
        public static StartSettings From(RunChoices? choices) =>
            choices is null
                ? None
                : new(choices.Brief, choices.Style,
                    (choices.OutputFormat is not null && choices.OutputFormat != RunOutputFormat.Original) || choices.OutputResolution is not null,
                    choices.OutputFormat);

        /// <summary>The settings a stored run was started with, as Retry and Resume judge it.</summary>
        public static StartSettings Of(WorkflowExecution execution) =>
            new(RunBriefJson.TryParse(execution.RunBriefJson), StyleOf(execution.StyleConfigJson),
                (execution.OutputFormatOverride is { } format && format != RunOutputFormat.Original) || execution.OutputResolution is not null,
                execution.OutputFormatOverride);
    }

    /// <summary>
    /// The refusal of this start, or null when the run may start. <paramref name="settings"/> is the run's resolved choices; null is the
    /// unbound check a surface makes before those choices exist. Bound, the check also lays each compile's encoder settings onto the render
    /// that serves it (<see cref="NewEngine.CarryEncodeSettings"/>) and refuses a run whose compiles disagree, exactly as the snapshot does.
    /// </summary>
    public static async Task<NewEngine.StartRefusal?> CheckAsync(
        InferenceApiDbContext db, Guid? organizationId, bool enabled, bool hasSnapshot, WorkflowDefinition stored,
        StartSettings? settings, CancellationToken ct)
    {
        if (hasSnapshot)
            return null;
        if (!enabled)
            return NewEngine.CheckStart(false, false, stored.TemplateKey, [.. stored.Steps]);

        IReadOnlyDictionary<Guid, AgentType> agentTypes = await AgentTypesAsync(db, stored.Steps, ct);

        AppManifest? manifest = AppManifestJson.TryParse(stored.AppManifestJson);
        AppModelResolver? resolver = null;
        if (NeedsModels(manifest, settings?.Brief?.Inputs))
        {
            List<ModelCapabilityView> rows = await ModelCapabilityView.EnabledFor(db.ModelCapabilities.AsNoTracking(), organizationId)
                .Where(c => !c.IsSystem && c.Capability != InferenceProviderCapability.Compute)
                .ToListAsync(ct);
            List<AppModelCandidate> candidates = [.. rows.Select(r => new AppModelCandidate(
                r.Id, r.Capability.ToString(), r.Kind.ToString(), r.ModelName, r.Name, r.OrganizationId is null, r.IsDefault))];
            resolver = AppModelRules.Resolver(manifest!, candidates);
        }

        IReadOnlyList<WorkflowStep> bound = NewEngine.BoundCopy([.. stored.Steps], manifest, settings?.Brief, resolver);
        IReadOnlySet<int>? reachable = settings is null
            ? UnboundReachableStepOrders(manifest, bound)
            : NewEngine.ReachableStepOrders(manifest, bound, settings.Brief);
        NewEngine.Assessment assessment = NewEngine.Assess(stored.TemplateKey, bound, agentTypes);
        if (NewEngine.CheckStart(true, false, stored.TemplateKey, bound,
                new RunSettingContext(settings?.Style?.Config, settings?.Brief, settings?.ForcesReencode ?? false, settings?.OutputFormat)
                { ReachableStepOrders = reachable },
                agentTypes) is { } refusal)
            return refusal.Code == NewEngine.RefusalCode && NewEngine.FallsBackToPreviousRenderer(assessment) ? null : refusal;

        if (settings is null)
            return null;

        List<WorkflowStep> planned = [.. bound];
        NewEngine.Assessment plannedAssessment = NewEngine.Assess(stored.TemplateKey, planned, agentTypes);
        if (plannedAssessment.EditionKey is not null)
            NewEngine.Apply(plannedAssessment, planned, Guid.Empty);
        IReadOnlyList<string> uncarried = NewEngine.CarryEncodeSettings(planned, null);
        return uncarried.Count == 0
            ? null
            : new NewEngine.StartRefusal(NewEngine.OffCode, NewEngine.UnavailableMessage(uncarried));
    }

    /// <summary>The agent type of each agent the steps name, as the engine's snapshot reads them: the same input to the same check.</summary>
    public static async Task<IReadOnlyDictionary<Guid, AgentType>> AgentTypesAsync(
        InferenceApiDbContext db, IEnumerable<WorkflowStep> steps, CancellationToken ct, bool ignoreQueryFilters = false)
    {
        Guid[] ids = [.. steps.Select(s => s.AgentDefinitionId).Distinct()];
        IQueryable<AgentDefinition> query = ignoreQueryFilters
            ? db.AgentDefinitions.IgnoreQueryFilters().AsNoTracking()
            : db.AgentDefinitions.AsNoTracking();
        return await query.Where(a => ids.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.AgentType, ct);
    }

    /// <summary>The run's style as the engine reads it: none when it chose nothing.</summary>
    public static RunStyleSnapshot? StyleOf(string? styleConfigJson)
    {
        RunStyleSnapshot? style = StyleJson.TryParseSnapshot(styleConfigJson);
        return style is null || style.Config.IsEmpty ? null : style;
    }

    private static bool NeedsModels(AppManifest? manifest, IReadOnlyDictionary<string, System.Text.Json.JsonElement>? values) =>
        manifest is not null && values is { Count: > 0 }
        && (manifest.Inputs ?? []).Any(i => i.Kind == AppManifestVocabulary.KindInput && i.Id is not null && values.ContainsKey(i.Id)
            && AppInputTypes.TryParse(i.Type, out AppInputType type) && type == AppInputType.Model);

    /// <summary>
    /// The steps a start with no input values may be judged on: a Conditional decided by an app input is left to the bound pass, which
    /// judges the branch the run's values select; every other Conditional may take either branch. Null when no app manifest is stored,
    /// so every compile is judged as before.
    /// </summary>
    private static IReadOnlySet<int>? UnboundReachableStepOrders(AppManifest? manifest, IReadOnlyList<WorkflowStep> steps)
    {
        if (manifest is null)
            return null;
        IReadOnlyList<AppBindingStep> unbound = [.. steps.OrderBy(s => s.StepOrder).Select(AppBindingStep.From)
            .Select(step => step.StepType == StepType.Conditional
                && StaticBranchResolver.InputIds(step.ConditionExpression).Count > 0
                && !StaticBranchResolver.DecidesByModel(step.ConfigJson)
                ? step with { TrueBranchStepOrder = StaticBranchResolver.EndToken, FalseBranchStepOrder = StaticBranchResolver.EndToken }
                : step)];
        return StaticBranchResolver.ReachableStepOrders(unbound, null);
    }
}
